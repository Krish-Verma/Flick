using System.Runtime.InteropServices;
using System.Text;
using LocalClip.Core.Audio;
using LocalClip.Core.GameDetection;

namespace LocalClip.App.Services;

/// <summary>
/// Read-only process metadata, used only when an automatic game session starts
/// (one Toolhelp snapshot): which voice-chat app to put on the Voice track, and
/// whether a saved Voice identity is still the live process.
/// </summary>
public static class RunningProcessReader
{
    private const uint SnapshotProcesses = 0x2;
    private const uint QueryLimitedInformation = 0x1000;
    private const int MaximumProcesses = 4096;

    /// <summary>(exe name, pid, parent pid) for running processes; empty when unavailable.</summary>
    public static IReadOnlyList<(string exe, int pid, int parentPid)> Snapshot()
    {
        var processes = new List<(string, int, int)>();
        if (!OperatingSystem.IsWindows()) return processes;
        IntPtr snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return processes;
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (bool more = Process32FirstW(snapshot, ref entry); more && processes.Count < MaximumProcesses;
                 more = Process32NextW(snapshot, ref entry))
                processes.Add((entry.ExeFile ?? "", unchecked((int)entry.ProcessId), unchecked((int)entry.ParentProcessId)));
        }
        finally { CloseHandle(snapshot); }
        return processes;
    }

    /// <summary>The frozen identity of a running process, or null when it cannot be read exactly.</summary>
    public static AudioProcessIdentity? TryReadIdentity(int pid, string displayName)
    {
        if (!OperatingSystem.IsWindows() || pid <= 0) return null;
        IntPtr handle = OpenProcess(QueryLimitedInformation, false, (uint)pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            if (!GetProcessTimes(handle, out var birth, out _, out _, out _)) return null;
            ulong created = ((ulong)birth.High << 32) | birth.Low;
            var path = new StringBuilder(32768);
            uint size = (uint)path.Capacity;
            if (created == 0 || !QueryFullProcessImageNameW(handle, 0, path, ref size) ||
                !GameDetectionPolicy.TryNormalizePath(path.ToString(), out string normalized)) return null;
            var identity = new AudioProcessIdentity((uint)pid, created, normalized, displayName);
            return identity.IsComplete ? identity : null;
        }
        finally { CloseHandle(handle); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }
    [StructLayout(LayoutKind.Sequential)] private struct FileTime { public uint Low, High; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder path, ref uint size);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out FileTime creation, out FileTime exit, out FileTime kernel, out FileTime user);
}
