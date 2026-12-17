using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace LocalClip.Core.Sound;

/// <summary>
/// Windows Core Audio for the Sound module: endpoint lists, the default device, endpoint and
/// per-app volume, and Bluetooth connect/disconnect. Every call creates and releases its own
/// COM objects, so nothing is held while the module is idle, and every call fails soft with
/// a <see cref="SoundResult"/> (or an empty list) instead of throwing into the UI.
/// </summary>
/// <remarks>
/// <para>Setting the default device uses the undocumented but long-stable IPolicyConfig
/// interface (EarTrumpet, SoundSwitch). Bluetooth connect walks the endpoint's device topology
/// to its kernel-streaming filter and sends KSPROPSETID_BtAudio ONESHOT_RECONNECT/DISCONNECT,
/// the mechanism ToothTray uses. No driver, service or admin right is involved.</para>
/// <para>Call from a background (MTA) thread; Core Audio is free-threaded.</para>
/// </remarks>
public static class CoreAudio
{
    private const uint ClsctxAll = 0x17;
    private const uint StateMaskForLists = (uint)(SoundDeviceState.Active | SoundDeviceState.Unplugged);
    private const ushort VtLpWStr = 31;
    private const ushort VtClsid = 72;
    private const int MaximumEndpoints = 128;
    private const int MaximumSessions = 128;

    private static readonly PropertyKey EndpointFriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    private static readonly PropertyKey DeviceInterfaceFriendlyName = new(new Guid("026E516E-B814-414B-83CD-856D6FEF4822"), 2);
    private static readonly PropertyKey DeviceContainerId = new(new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), 2);

    private static readonly Guid IidAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid IidAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid IidDeviceTopology = new("2A07407E-6497-4A18-9787-32F79BD0D98F");
    private static readonly Guid IidKsControl = new("28F54685-06FD-11D2-B27A-00A0C9223196");
    private static readonly Guid KsPropSetIdBtAudio = new("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
    private const uint KsPropertyOneShotReconnect = 0;
    private const uint KsPropertyOneShotDisconnect = 1;
    private const uint KsPropertyTypeGet = 0x1;

    // ERole: eConsole, eMultimedia, eCommunications.
    private static readonly int[] AllRoles = [0, 1, 2];

    // ---------------------------------------------------------------- endpoints

    /// <summary>Active and unplugged endpoints of both flows, with default flags and Bluetooth detection.</summary>
    public static IReadOnlyList<SoundEndpoint> ListEndpoints()
    {
        if (!OperatingSystem.IsWindows()) return Array.Empty<SoundEndpoint>();
        var results = new List<SoundEndpoint>();
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = CreateEnumerator();
            foreach (var flow in new[] { SoundFlow.Output, SoundFlow.Input })
            {
                int dataFlow = flow == SoundFlow.Output ? 0 : 1;
                string? defaultId = DefaultId(enumerator, dataFlow, role: 0);
                string? communicationsId = DefaultId(enumerator, dataFlow, role: 2);
                IMMDeviceCollection? collection = null;
                try
                {
                    enumerator.EnumAudioEndpoints(dataFlow, StateMaskForLists, out collection);
                    collection.GetCount(out uint count);
                    for (uint i = 0; i < Math.Min(count, (uint)MaximumEndpoints); i++)
                    {
                        IMMDevice? device = null;
                        try
                        {
                            collection.Item(i, out device);
                            var endpoint = Describe(enumerator, device, flow, defaultId, communicationsId);
                            if (endpoint != null) results.Add(endpoint);
                        }
                        catch (Exception error) when (IsInteropFailure(error)) { }
                        finally { Release(device); }
                    }
                }
                catch (Exception error) when (IsInteropFailure(error)) { }
                finally { Release(collection); }
            }
        }
        catch (Exception error) when (IsInteropFailure(error)) { }
        finally { Release(enumerator); }
        return results;
    }

    private static SoundEndpoint? Describe(IMMDeviceEnumerator enumerator, IMMDevice device, SoundFlow flow,
        string? defaultId, string? communicationsId)
    {
        string id = GetId(device);
        if (string.IsNullOrWhiteSpace(id)) return null;
        device.GetState(out uint state);
        string name = Clean(ReadString(device, EndpointFriendlyName)) ?? "Audio device";
        string deviceName = Clean(ReadString(device, DeviceInterfaceFriendlyName)) ?? SoundDeviceModel.StripRole(name);
        string container = ReadGuid(device, DeviceContainerId)?.ToString("D") ?? "";
        string? filter = FilterDeviceId(device);
        bool bluetooth = filter != null && filter.Contains("bth", StringComparison.OrdinalIgnoreCase);
        return new SoundEndpoint(id, name, deviceName, flow, (SoundDeviceState)state, bluetooth, container,
            string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase),
            string.Equals(id, communicationsId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Makes <paramref name="endpointId"/> the Windows default for every role (games, media and calls).</summary>
    public static SoundResult SetDefault(string endpointId)
    {
        if (!OperatingSystem.IsWindows()) return SoundResult.Fail("Only available on Windows.");
        if (string.IsNullOrWhiteSpace(endpointId)) return SoundResult.Fail("Choose a device.");
        IPolicyConfig? policy = null;
        try
        {
            policy = (IPolicyConfig)(object)new PolicyConfigClient();
            foreach (int role in AllRoles)
            {
                int hr = policy.SetDefaultEndpoint(endpointId, role);
                if (hr < 0) return SoundResult.Fail("Windows didn't switch to that device.");
            }
            return SoundResult.Ok();
        }
        catch (Exception error) when (IsInteropFailure(error))
        {
            return SoundResult.Fail("Windows didn't switch to that device.");
        }
        finally { Release(policy); }
    }

    // ---------------------------------------------------------------- endpoint volume

    /// <summary>Level of an endpoint, or the default of <paramref name="flow"/> when the ID is null.</summary>
    public static EndpointLevel? GetLevel(SoundFlow flow, string? endpointId = null)
    {
        EndpointLevel? level = null;
        WithEndpointVolume(flow, endpointId, volume =>
        {
            volume.GetMasterVolumeLevelScalar(out float scalar);
            volume.GetMute(out bool muted);
            level = new EndpointLevel(scalar, muted);
        });
        return level;
    }

    public static SoundResult SetVolume(SoundFlow flow, float level, string? endpointId = null) =>
        WithEndpointVolume(flow, endpointId, volume =>
        {
            var context = Guid.Empty;
            volume.SetMasterVolumeLevelScalar(Math.Clamp(level, 0f, 1f), ref context);
        }) ? SoundResult.Ok() : SoundResult.Fail("Couldn't change the volume.");

    public static SoundResult SetMute(SoundFlow flow, bool muted, string? endpointId = null) =>
        WithEndpointVolume(flow, endpointId, volume =>
        {
            var context = Guid.Empty;
            volume.SetMute(muted, ref context);
        }) ? SoundResult.Ok() : SoundResult.Fail(muted ? "Couldn't mute." : "Couldn't unmute.");

    /// <summary>
    /// "Mute microphone": mutes every active input (apps can each use a different mic), or
    /// unmutes them all when every one is muted already. Returns the new state, or null on failure.
    /// </summary>
    public static bool? ToggleMicrophoneMute()
    {
        var inputs = SoundDeviceModel.ActiveOf(ListEndpoints(), SoundFlow.Input);
        if (inputs.Count == 0) return null;
        var states = new List<bool>();
        foreach (var input in inputs) if (GetLevel(SoundFlow.Input, input.Id) is { } level) states.Add(level.Muted);
        bool target = SoundDeviceModel.MicMuteTarget(states);
        bool any = false;
        foreach (var input in inputs) any |= SetMute(SoundFlow.Input, target, input.Id).Succeeded;
        return any ? target : null;
    }

    private static bool WithEndpointVolume(SoundFlow flow, string? endpointId, Action<IAudioEndpointVolume> action)
    {
        if (!OperatingSystem.IsWindows()) return false;
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        object? activated = null;
        try
        {
            enumerator = CreateEnumerator();
            if (string.IsNullOrWhiteSpace(endpointId))
                // eConsole for both flows: the same default the Microphone row names.
                enumerator.GetDefaultAudioEndpoint(flow == SoundFlow.Output ? 0 : 1, 0, out device);
            else
                enumerator.GetDevice(endpointId, out device);
            var iid = IidAudioEndpointVolume;
            device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out activated);
            action((IAudioEndpointVolume)activated);
            return true;
        }
        catch (Exception error) when (IsInteropFailure(error)) { return false; }
        finally
        {
            Release(activated);
            Release(device);
            Release(enumerator);
        }
    }

    // ---------------------------------------------------------------- per-app volume

    /// <summary>Apps with an audio session on the default output, one row per process.</summary>
    public static IReadOnlyList<AudioAppSession> ListSessions()
    {
        var sessions = new List<AudioAppSession>();
        ForEachSession((control, _) =>
        {
            control.GetState(out int state);
            if (state == 2) return; // Expired.
            bool system = control.IsSystemSoundsSession() == 0;
            control.GetProcessId(out uint pid);
            if (!system && pid == 0) return;
            var simple = (ISimpleAudioVolume)control;
            simple.GetMasterVolume(out float volume);
            simple.GetMute(out bool muted);
            string name = system ? "System sounds" : AppName((int)pid, ReadDisplayName(control));
            sessions.Add(new AudioAppSession(system ? 0 : (int)pid, name, volume, muted, system));
        });
        return SoundDeviceModel.MergeSessions(sessions);
    }

    /// <summary>Sets every session of a process (or the system-sounds session) to a level and/or mute.</summary>
    public static SoundResult SetSession(int processId, bool systemSounds, float? volume, bool? muted)
    {
        bool touched = false;
        bool ok = ForEachSession((control, _) =>
        {
            control.GetState(out int state);
            if (state == 2) return;
            bool system = control.IsSystemSoundsSession() == 0;
            control.GetProcessId(out uint pid);
            if (systemSounds ? !system : system || pid != processId) return;
            var simple = (ISimpleAudioVolume)control;
            var context = Guid.Empty;
            if (volume is float level) simple.SetMasterVolume(Math.Clamp(level, 0f, 1f), ref context);
            if (muted is bool mute) simple.SetMute(mute, ref context);
            touched = true;
        });
        return ok && touched ? SoundResult.Ok() : SoundResult.Fail("That app isn't playing sound anymore.");
    }

    private static bool ForEachSession(Action<IAudioSessionControl2, int> visit)
    {
        if (!OperatingSystem.IsWindows()) return false;
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        object? activated = null;
        IAudioSessionEnumerator? sessions = null;
        try
        {
            enumerator = CreateEnumerator();
            enumerator.GetDefaultAudioEndpoint(0, 0, out device);
            var iid = IidAudioSessionManager2;
            device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out activated);
            ((IAudioSessionManager2)activated).GetSessionEnumerator(out sessions);
            sessions.GetCount(out int count);
            for (int i = 0; i < Math.Min(count, MaximumSessions); i++)
            {
                IAudioSessionControl2? control = null;
                try
                {
                    sessions.GetSession(i, out control);
                    visit(control, i);
                }
                catch (Exception error) when (IsInteropFailure(error)) { }
                finally { Release(control); }
            }
            return true;
        }
        catch (Exception error) when (IsInteropFailure(error)) { return false; }
        finally
        {
            Release(sessions);
            Release(activated);
            Release(device);
            Release(enumerator);
        }
    }

    private static string AppName(int processId, string? displayName)
    {
        // A session's own display name is often an indirect resource string ("@%SystemRoot%…").
        if (!string.IsNullOrWhiteSpace(displayName) && !displayName.StartsWith('@')) return displayName.Trim();
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            try
            {
                string? description = process.MainModule?.FileVersionInfo.FileDescription;
                if (!string.IsNullOrWhiteSpace(description)) return description.Trim();
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException
                or UnauthorizedAccessException or NotSupportedException) { }
            return process.ProcessName;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return "App"; }
    }

    private static string? ReadDisplayName(IAudioSessionControl2 control)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            control.GetDisplayName(out buffer);
            return buffer == IntPtr.Zero ? null : Marshal.PtrToStringUni(buffer);
        }
        catch (Exception error) when (IsInteropFailure(error)) { return null; }
        finally { if (buffer != IntPtr.Zero) Marshal.FreeCoTaskMem(buffer); }
    }

    // ---------------------------------------------------------------- Bluetooth connect

    /// <summary>
    /// Asks Windows' Bluetooth audio driver to connect (or disconnect) every endpoint of a paired
    /// device. The headset must already be paired in Windows Settings.
    /// </summary>
    public static SoundResult SetBluetoothConnection(IEnumerable<string> endpointIds, bool connect)
    {
        if (!OperatingSystem.IsWindows()) return SoundResult.Fail("Only available on Windows.");
        ArgumentNullException.ThrowIfNull(endpointIds);
        int sent = 0;
        var filters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = CreateEnumerator();
            foreach (string id in endpointIds)
            {
                IMMDevice? endpoint = null;
                try
                {
                    enumerator.GetDevice(id, out endpoint);
                    string? filter = FilterDeviceId(endpoint);
                    // Stereo and hands-free endpoints can share one filter; ask each filter once.
                    if (filter == null || !filters.Add(filter)) continue;
                    if (SendBluetoothProperty(enumerator, filter, connect)) sent++;
                }
                catch (Exception error) when (IsInteropFailure(error)) { }
                finally { Release(endpoint); }
            }
        }
        catch (Exception error) when (IsInteropFailure(error)) { }
        finally { Release(enumerator); }
        if (sent > 0) return SoundResult.Ok(connect ? "Connecting…" : "Disconnecting…");
        return SoundResult.Fail(connect
            ? "Couldn't reach it. Make sure it's on, nearby and not playing from another device."
            : "Couldn't disconnect it. Try again from Windows Settings.");
    }

    private static bool SendBluetoothProperty(IMMDeviceEnumerator enumerator, string filterId, bool connect)
    {
        IMMDevice? filter = null;
        object? activated = null;
        try
        {
            enumerator.GetDevice(filterId, out filter);
            var iid = IidKsControl;
            filter.Activate(ref iid, ClsctxAll, IntPtr.Zero, out activated);
            var property = new KsProperty
            {
                Set = KsPropSetIdBtAudio,
                Id = connect ? KsPropertyOneShotReconnect : KsPropertyOneShotDisconnect,
                Flags = KsPropertyTypeGet
            };
            int hr = ((IKsControl)activated).KsProperty(ref property, (uint)Marshal.SizeOf<KsProperty>(), IntPtr.Zero, 0, out _);
            return hr >= 0;
        }
        catch (Exception error) when (IsInteropFailure(error)) { return false; }
        finally
        {
            Release(activated);
            Release(filter);
        }
    }

    /// <summary>The kernel-streaming filter behind an endpoint ("{2}.\\?\bthenum#…" for Bluetooth), via its topology.</summary>
    private static string? FilterDeviceId(IMMDevice endpoint)
    {
        object? activated = null;
        IConnector? connector = null;
        try
        {
            var iid = IidDeviceTopology;
            endpoint.Activate(ref iid, ClsctxAll, IntPtr.Zero, out activated);
            var topology = (IDeviceTopology)activated;
            topology.GetConnectorCount(out uint count);
            if (count == 0) return null;
            topology.GetConnector(0, out connector);
            connector.GetDeviceIdConnectedTo(out IntPtr buffer);
            try { return buffer == IntPtr.Zero ? null : Marshal.PtrToStringUni(buffer); }
            finally { if (buffer != IntPtr.Zero) Marshal.FreeCoTaskMem(buffer); }
        }
        catch (Exception error) when (IsInteropFailure(error)) { return null; }
        finally
        {
            Release(connector);
            Release(activated);
        }
    }

    // ---------------------------------------------------------------- change notifications

    /// <summary>
    /// Raises <see cref="Changed"/> when devices are added, removed, connected or the default
    /// changes. Event-driven: Windows calls in, nothing polls. Dispose to stop.
    /// </summary>
    public sealed class Watcher : IDisposable
    {
        private IMMDeviceEnumerator? _enumerator;
        private NotificationClient? _client;

        public event Action? Changed;

        public Watcher()
        {
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                _enumerator = CreateEnumerator();
                _client = new NotificationClient(() => Changed?.Invoke());
                int hr = _enumerator.RegisterEndpointNotificationCallback(_client);
                if (hr < 0) { Release(_enumerator); _enumerator = null; _client = null; }
            }
            catch (Exception error) when (IsInteropFailure(error))
            {
                Release(_enumerator);
                _enumerator = null;
                _client = null;
            }
        }

        public bool IsWatching => _client != null;

        public void Dispose()
        {
            if (_enumerator != null && _client != null)
            {
                try { _enumerator.UnregisterEndpointNotificationCallback(_client); }
                catch (Exception error) when (IsInteropFailure(error)) { }
            }
            Release(_enumerator);
            _enumerator = null;
            _client = null;
            Changed = null;
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    internal sealed class NotificationClient : IMMNotificationClient
    {
        private readonly Action _changed;
        public NotificationClient(Action changed) => _changed = changed;
        // Windows calls these on its own threads; listeners must only queue work.
        public int OnDeviceStateChanged(string deviceId, uint newState) { Raise(); return 0; }
        public int OnDeviceAdded(string deviceId) { Raise(); return 0; }
        public int OnDeviceRemoved(string deviceId) { Raise(); return 0; }
        public int OnDefaultDeviceChanged(int flow, int role, string? defaultDeviceId) { Raise(); return 0; }
        public int OnPropertyValueChanged(string deviceId, PropertyKey key) => 0;
        private void Raise()
        {
            try { _changed(); }
            catch (Exception error) { Debug.WriteLine("Sound device change listener failed: " + error.Message); }
        }
    }

    // ---------------------------------------------------------------- helpers

    private static IMMDeviceEnumerator CreateEnumerator() => (IMMDeviceEnumerator)(object)new MmDeviceEnumeratorClass();

    private static string? DefaultId(IMMDeviceEnumerator enumerator, int flow, int role)
    {
        IMMDevice? device = null;
        try
        {
            enumerator.GetDefaultAudioEndpoint(flow, role, out device);
            return device == null ? null : GetId(device);
        }
        catch (Exception error) when (IsInteropFailure(error)) { return null; }
        finally { Release(device); }
    }

    private static string GetId(IMMDevice device)
    {
        device.GetId(out IntPtr buffer);
        try { return Marshal.PtrToStringUni(buffer) ?? ""; }
        finally { if (buffer != IntPtr.Zero) Marshal.FreeCoTaskMem(buffer); }
    }

    private static string? ReadString(IMMDevice device, PropertyKey key)
    {
        IPropertyStore? store = null;
        try
        {
            device.OpenPropertyStore(0, out store);
            store.GetValue(ref key, out PropVariant value);
            try { return value.Type == VtLpWStr && value.Pointer != IntPtr.Zero ? Marshal.PtrToStringUni(value.Pointer) : null; }
            finally { _ = PropVariantClear(ref value); }
        }
        catch (Exception error) when (IsInteropFailure(error)) { return null; }
        finally { Release(store); }
    }

    private static Guid? ReadGuid(IMMDevice device, PropertyKey key)
    {
        IPropertyStore? store = null;
        try
        {
            device.OpenPropertyStore(0, out store);
            store.GetValue(ref key, out PropVariant value);
            try { return value.Type == VtClsid && value.Pointer != IntPtr.Zero ? Marshal.PtrToStructure<Guid>(value.Pointer) : null; }
            finally { _ = PropVariantClear(ref value); }
        }
        catch (Exception error) when (IsInteropFailure(error)) { return null; }
        finally { Release(store); }
    }

    private static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length > 120 ? text[..120] + "…" : text;
    }

    private static bool IsInteropFailure(Exception error) =>
        error is COMException or InvalidCastException or InvalidComObjectException or UnauthorizedAccessException
            or ArgumentException or FileNotFoundException or DllNotFoundException or NotSupportedException
            or EntryPointNotFoundException or SEHException or MarshalDirectiveException;

    private static void Release(object? item)
    {
        if (item != null && Marshal.IsComObject(item))
        {
            try { _ = Marshal.ReleaseComObject(item); }
            catch (Exception error) when (error is ArgumentException or InvalidComObjectException) { }
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropVariant variant);

    // ---------------------------------------------------------------- COM declarations

    [StructLayout(LayoutKind.Sequential)]
    public readonly struct PropertyKey
    {
        public PropertyKey(Guid format, uint id) { Format = format; Id = id; }
        public readonly Guid Format;
        public readonly uint Id;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KsProperty
    {
        public Guid Set;
        public uint Id;
        public uint Flags;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private sealed class MmDeviceEnumeratorClass { }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private sealed class PolicyConfigClient { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection collection);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(ref Guid interfaceId, uint classContext, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        void OpenPropertyStore(uint access, out IPropertyStore properties);
        void GetId(out IntPtr id);
        void GetState(out uint state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    /// <summary>Windows calls this back on device changes; public so the runtime can expose it to COM.</summary>
    [ComImport, ComVisible(true), Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, uint newState);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? defaultDeviceId);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, PropertyKey key);
    }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int defaultFormat, IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, int defaultPeriod, IntPtr defaultValue, IntPtr minimum);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr period);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr key, IntPtr value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr key, IntPtr value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(IntPtr notify);
        void UnregisterControlChangeNotify(IntPtr notify);
        void GetChannelCount(out uint count);
        void SetMasterVolumeLevel(float levelDb, ref Guid context);
        void SetMasterVolumeLevelScalar(float level, ref Guid context);
        void GetMasterVolumeLevel(out float levelDb);
        void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel(uint channel, float levelDb, ref Guid context);
        void SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        void GetChannelVolumeLevel(uint channel, out float levelDb);
        void GetChannelVolumeLevelScalar(uint channel, out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        void GetVolumeStepInfo(out uint step, out uint stepCount);
        void VolumeStepUp(ref Guid context);
        void VolumeStepDown(ref Guid context);
        void QueryHardwareSupport(out uint mask);
        void GetVolumeRange(out float minimumDb, out float maximumDb, out float incrementDb);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        void GetAudioSessionControl(IntPtr sessionGuid, uint flags, out IntPtr control);
        void GetSimpleAudioVolume(IntPtr sessionGuid, uint flags, out IntPtr volume);
        void GetSessionEnumerator(out IAudioSessionEnumerator sessions);
        void RegisterSessionNotification(IntPtr notification);
        void UnregisterSessionNotification(IntPtr notification);
        void RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr notification);
        void UnregisterDuckNotification(IntPtr notification);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        void GetCount(out int count);
        void GetSession(int index, out IAudioSessionControl2 session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl
        void GetState(out int state);
        void GetDisplayName(out IntPtr name);
        void SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid context);
        void GetIconPath(out IntPtr path);
        void SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid context);
        void GetGroupingParam(out Guid grouping);
        void SetGroupingParam(ref Guid grouping, ref Guid context);
        void RegisterAudioSessionNotification(IntPtr notification);
        void UnregisterAudioSessionNotification(IntPtr notification);
        // IAudioSessionControl2
        void GetSessionIdentifier(out IntPtr id);
        void GetSessionInstanceIdentifier(out IntPtr id);
        void GetProcessId(out uint processId);
        [PreserveSig] int IsSystemSoundsSession();
        void SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        void SetMasterVolume(float level, ref Guid context);
        void GetMasterVolume(out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceTopology
    {
        void GetConnectorCount(out uint count);
        void GetConnector(uint index, out IConnector connector);
    }

    [ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IConnector
    {
        void GetType(out int type);
        void GetDataFlow(out int flow);
        void ConnectTo(IConnector other);
        void Disconnect();
        void IsConnected([MarshalAs(UnmanagedType.Bool)] out bool connected);
        void GetConnectedTo(out IConnector other);
        void GetConnectorIdConnectedTo(out IntPtr id);
        void GetDeviceIdConnectedTo(out IntPtr id);
    }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsControl
    {
        [PreserveSig] int KsProperty(ref KsProperty property, uint propertyLength, IntPtr propertyData, uint dataLength, out uint bytesReturned);
        [PreserveSig] int KsMethod(IntPtr method, uint methodLength, IntPtr methodData, uint dataLength, out uint bytesReturned);
        [PreserveSig] int KsEvent(IntPtr ksEvent, uint eventLength, IntPtr eventData, uint dataLength, out uint bytesReturned);
    }
}
