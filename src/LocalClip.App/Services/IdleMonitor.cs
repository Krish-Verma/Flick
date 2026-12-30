using System;
using System.Runtime.InteropServices;
using System.Threading;
using LocalClip.Core.Rules;

namespace LocalClip.App.Services;

/// <summary>
/// Spec 6.2 idle inputs, read on demand (no timer of its own): whether Flick owns the
/// foreground window, whether the foreground window covers its monitor, and how long
/// the user has been inactive. <see cref="IdleRules"/> makes the decision.
/// </summary>
public static class IdleMonitor
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo { public uint cbSize; public uint dwTime; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int cbSize; public Rect rcMonitor; public Rect rcWork; public uint dwFlags; }

    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInputInfo info);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();

    private const uint MonitorDefaultToNearest = 2;
    private static readonly int SelfProcessId = Environment.ProcessId;
    private static long _activeCaptureHwnd;
    private static int _activeCapturePid;

    /// <summary>
    /// Registers the active captured game/window identity so gamepad play in a windowed game
    /// is never mistaken for keyboard/mouse inactivity. Pass 0, 0 when capture is inactive.
    /// </summary>
    public static void SetActiveCaptureWindow(ulong hwnd, uint pid)
    {
        Volatile.Write(ref _activeCaptureHwnd, unchecked((long)hwnd));
        Volatile.Write(ref _activeCapturePid, unchecked((int)pid));
    }

    /// <summary>True when background work (share files, sprites) may run now.</summary>
    public static bool IsIdle(bool replayArmed) =>
        IsIdle(replayArmed, unchecked((ulong)Volatile.Read(ref _activeCaptureHwnd)),
            unchecked((uint)Volatile.Read(ref _activeCapturePid)));

    /// <summary>True when background work may run now, treating the active captured window/process as not idle.</summary>
    public static bool IsIdle(bool replayArmed, ulong activeCaptureHwnd, uint activeCapturePid = 0)
    {
        if (!replayArmed) return true; // Avoid native calls when the answer is already known.
        try
        {
            IntPtr foreground = GetForegroundWindow();
            bool flick = IsFlickWindow(foreground);
            if (!flick && IsActiveCaptureForeground(foreground, activeCaptureHwnd, activeCapturePid))
                return false;
            return IdleRules.IsIdle(replayArmed, flick, !flick && IsFullscreen(foreground), UserInactive());
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return false; // Unknown means "not idle": never compete with a game.
        }
    }

    private static bool IsActiveCaptureForeground(IntPtr foreground, ulong activeCaptureHwnd, uint activeCapturePid)
    {
        if (foreground == IntPtr.Zero) return false;
        if (activeCaptureHwnd != 0 && unchecked((ulong)foreground.ToInt64()) == activeCaptureHwnd)
            return true;
        if (activeCapturePid != 0)
        {
            GetWindowThreadProcessId(foreground, out uint pid);
            if (pid == activeCapturePid) return true;
        }
        return false;
    }

    public static TimeSpan UserInactive()
    {
        var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        uint idleMs = unchecked((uint)Environment.TickCount - info.dwTime);
        return TimeSpan.FromMilliseconds(idleMs);
    }

    private static bool IsFlickWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == SelfProcessId;
    }

    /// <summary>Flick (any of its windows: the shell, the quick panel, a toast) owns the foreground.</summary>
    public static bool IsFlickForeground()
    {
        try { return IsFlickWindow(GetForegroundWindow()); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    /// <summary>The foreground window covers its whole monitor and is not Flick, the desktop or the shell.</summary>
    public static bool IsForegroundFullscreen()
    {
        try
        {
            IntPtr foreground = GetForegroundWindow();
            return !IsFlickWindow(foreground) && IsFullscreen(foreground);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    private static bool IsFullscreen(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || hwnd == GetShellWindow() || hwnd == GetDesktopWindow()) return false;
        if (!GetWindowRect(hwnd, out var window)) return false;
        IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return false;
        return window.Left <= info.rcMonitor.Left && window.Top <= info.rcMonitor.Top &&
               window.Right >= info.rcMonitor.Right && window.Bottom >= info.rcMonitor.Bottom;
    }
}
