using System.Runtime.InteropServices;
using System.Text;
using LocalClip.Core.GameDetection;

namespace LocalClip.App.Services;

/// <summary>
/// Reads only the current foreground window: a handful of read-only Win32
/// calls per poll, replacing the full EnumWindows scan for automatic starts.
/// The exe path and elevation of each process instance are cached by PID and
/// validated by process creation time, so PID reuse cannot return a stale path.
/// Never opens capture or audio, changes focus or elevates.
/// </summary>
public sealed class ForegroundGameProbe
{
    private const uint QueryLimitedInformation = 0x1000;
    private const int ErrorAccessDenied = 5;
    private const uint MonitorDefaultToNearest = 2;
    private const int MaximumCachedProcesses = 64;
    private readonly object _gate = new();
    private readonly Dictionary<uint, CachedProcess> _processes = new();
    private readonly uint _selfPid = (uint)Environment.ProcessId;

    private sealed record CachedProcess(ulong CreationTime, string? ExecutablePath, bool Elevated, bool TokenAccessDenied);

    /// <summary>The foreground top-level window, or null for none, Flick itself or an unreadable process.</summary>
    public GameWindowObservation? Probe()
    {
        if (!OperatingSystem.IsWindows()) return null;
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return null;
        // Same top-level rule as WindowsGameWindowEnumerator, so Revalidate agrees.
        if (GetAncestor(hwnd, 2) != hwnd || GetWindow(hwnd, 4) != IntPtr.Zero) return null;
        if (GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid == 0 || pid == _selfPid) return null;
        if (ReadProcess(pid) is not { } process) return null;

        int titleLength = GetWindowTextLengthW(hwnd);
        if (titleLength < 0 || titleLength > 32768) return null;
        var title = new StringBuilder(titleLength + 1);
        GetWindowTextW(hwnd, title, title.Capacity);
        string windowTitle = title.ToString();
        var windowClass = new StringBuilder(256);
        if (GetClassNameW(hwnd, windowClass, windowClass.Capacity) == 0 || !GetWindowRect(hwnd, out var bounds)) return null;
        bool cloakKnown = DwmGetWindowAttribute(hwnd, 14, out int cloaked, sizeof(int)) == 0;
        // The window must still belong to the same process after the reads.
        if (GetWindowThreadProcessId(hwnd, out uint afterPid) == 0 || afterPid != pid || !IsWindow(hwnd)) return null;

        bool elevated = process.Elevated;
        // Kernel anti-cheats (NetEase/Marvel Rivals, Vanguard, EAC, BattlEye) strip TOKEN_QUERY
        // even on non-elevated games. Keep fail-closed elevation for non-game executables while
        // allowing recognized games to be detected (with monitor fallback if WGC rejects the HWND).
        if (elevated && process.TokenAccessDenied &&
            AutoGameRecognizer.Identify(process.Identity.ExecutablePath, windowTitle, approvedProfiles: null, includeAutomatic: true) != null)
        {
            elevated = false;
        }
        return new(process.Identity, unchecked((ulong)hwnd.ToInt64()), windowTitle, windowClass.ToString(),
            IsWindowVisible(hwnd), IsIconic(hwnd), cloaked != 0, (GetWindowLongPtrW(hwnd, -20).ToInt64() & 0x80) != 0,
            bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, cloakKnown, elevated, IsForeground: true);
    }

    public bool WasTokenAccessDenied(GameProcessIdentity process)
    {
        lock (_gate)
        {
            return _processes.TryGetValue(process.Pid, out var entry) &&
                   entry.CreationTime == process.CreationFileTime &&
                   entry.TokenAccessDenied;
        }
    }

    /// <summary>Resolves the Win32 display device name (e.g. \\.\DISPLAY1) containing <paramref name="hwnd"/>.</summary>
    public static bool TryGetMonitorDeviceForWindow(ulong hwnd, out string deviceName)
    {
        deviceName = "";
        if (!OperatingSystem.IsWindows() || hwnd == 0) return false;
        IntPtr window = new IntPtr(unchecked((long)hwnd));
        if (!IsWindow(window)) return false;
        IntPtr monitor = MonitorFromWindow(window, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return false;
        var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
        if (!GetMonitorInfoW(monitor, ref info) || string.IsNullOrWhiteSpace(info.DeviceName)) return false;
        deviceName = info.DeviceName;
        return true;
    }

    private (GameProcessIdentity Identity, bool Elevated, bool TokenAccessDenied)? ReadProcess(uint pid)
    {
        IntPtr handle = OpenProcess(QueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            if (!GetProcessTimes(handle, out var birth, out _, out _, out _)) return null;
            ulong created = ((ulong)birth.High << 32) | birth.Low;
            if (created == 0) return null;
            CachedProcess? entry;
            lock (_gate) _processes.TryGetValue(pid, out entry);
            if (entry == null || entry.CreationTime != created)
            {
                var (elevated, tokenDenied) = QueryElevation(handle);
                entry = new(created, QueryPath(handle), elevated, tokenDenied);
                lock (_gate)
                {
                    if (_processes.Count >= MaximumCachedProcesses) _processes.Clear();
                    _processes[pid] = entry;
                }
            }
            return entry.ExecutablePath is { } path
                ? (new GameProcessIdentity(path, pid, created), entry.Elevated, entry.TokenAccessDenied)
                : null;
        }
        finally { CloseHandle(handle); }
    }

    private static string? QueryPath(IntPtr handle)
    {
        for (int capacity = 512; capacity <= 32768; capacity *= 2)
        {
            var path = new StringBuilder(capacity);
            uint size = (uint)path.Capacity;
            if (QueryFullProcessImageNameW(handle, 0, path, ref size))
                return GameDetectionPolicy.TryNormalizePath(path.ToString(), out string normalized) ? normalized : null;
            if (Marshal.GetLastWin32Error() != 122) return null;
        }
        return null;
    }

    // Unknown elevation fails closed, while distinguishing ERROR_ACCESS_DENIED (5)
    // which kernel anti-cheats return when stripping TOKEN_QUERY on non-elevated games.
    private static (bool Elevated, bool TokenAccessDenied) QueryElevation(IntPtr handle)
    {
        if (!OpenProcessToken(handle, 8, out IntPtr token))
            return (true, Marshal.GetLastWin32Error() == ErrorAccessDenied);
        try { return (!GetTokenInformation(token, 20, out int elevation, sizeof(int), out _) || elevation != 0, false); }
        finally { CloseHandle(token); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct FileTime { public uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct Rectangle { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Rectangle Monitor;
        public Rectangle Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string? DeviceName;
    }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfoEx info);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLengthW(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder title, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hwnd, StringBuilder name, int size);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr hwnd, out Rectangle bounds);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint attribute, out int value, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder path, ref uint size);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out FileTime creation, out FileTime exit, out FileTime kernel, out FileTime user);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetTokenInformation(IntPtr token, int kind, out int value, int size, out int returned);
}
