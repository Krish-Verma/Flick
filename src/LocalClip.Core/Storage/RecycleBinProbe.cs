using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace LocalClip.Core.Storage;

/// <summary>What the Recycle Bin of one volume does with a deleted file.</summary>
/// <param name="HasRecycleBin">A fixed drive whose Recycle Bin answers (network and removable drives have none).</param>
/// <param name="NukeOnDelete">"Don't move files to the Recycle Bin" is set for the volume, or by policy.</param>
/// <param name="MaxCapacityBytes">The bin's size limit; null when unknown.</param>
public readonly record struct RecycleBinVolume(bool HasRecycleBin, bool NukeOnDelete, long? MaxCapacityBytes);

/// <summary>
/// Decides, before a silent delete, whether Windows would recycle a file or destroy it. The
/// storage cap deletes without any dialog, so it only hands the shell files that will really go
/// to the Recycle Bin; anything else stays where it is and the cap reports it.
/// </summary>
public static class RecycleBinRules
{
    /// <summary>When a volume has no size limit recorded, Windows' default is a share of the drive.</summary>
    public const double DefaultCapacityShare = 0.05;

    /// <summary>True only when the shell will move a file of <paramref name="fileBytes"/> to the Recycle Bin.</summary>
    public static bool WillRecycle(RecycleBinVolume volume, long fileBytes) =>
        volume.HasRecycleBin && !volume.NukeOnDelete && fileBytes >= 0 &&
        (volume.MaxCapacityBytes is not { } capacity || fileBytes <= capacity);

    /// <summary>The capacity to assume when the volume has no MaxCapacity value.</summary>
    public static long? DefaultCapacity(long driveTotalBytes) =>
        driveTotalBytes > 0 ? (long)(driveTotalBytes * DefaultCapacityShare) : null;
}

/// <summary>Reads <see cref="RecycleBinVolume"/> for a path (shell, drive type and the per-volume BitBucket keys).</summary>
public static class RecycleBinProbe
{
    private const string BitBucketVolumes = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\";
    private const string ExplorerPolicies = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    [StructLayout(LayoutKind.Sequential)] // Natural packing on x64 (shellapi.h packs to 1 only on 32-bit).
    private struct ShQueryRbInfo
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string pszRootPath, ref ShQueryRbInfo pSHQueryRBInfo);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string lpszVolumeMountPoint,
        StringBuilder lpszVolumeName, int cchBufferLength);

    /// <summary>True when deleting <paramref name="path"/> with undo would recycle it. Any doubt answers false.</summary>
    public static bool WillRecycle(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return false;
            return RecycleBinRules.WillRecycle(Read(file.FullName), file.Length);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException or DllNotFoundException
            or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static RecycleBinVolume Read(string fullPath)
    {
        if (!OperatingSystem.IsWindows()) return default;
        string? root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return default;
        var drive = new DriveInfo(root);
        if (!drive.IsReady || drive.DriveType != DriveType.Fixed) return default;
        var info = new ShQueryRbInfo { cbSize = Marshal.SizeOf<ShQueryRbInfo>() };
        if (SHQueryRecycleBinW(root, ref info) != 0) return default;

        bool nuke = PolicySet(Registry.CurrentUser) || PolicySet(Registry.LocalMachine);
        long? capacity = RecycleBinRules.DefaultCapacity(drive.TotalSize);
        if (VolumeKey(root) is { } volume)
        {
            using var key = Registry.CurrentUser.OpenSubKey(BitBucketVolumes + volume);
            if (key?.GetValue("NukeOnDelete") is int nukeValue && nukeValue != 0) nuke = true;
            if (key?.GetValue("MaxCapacity") is int megabytes && megabytes > 0) capacity = megabytes * 1024L * 1024L;
        }
        return new RecycleBinVolume(true, nuke, capacity);
    }

    private static bool PolicySet(RegistryKey hive)
    {
        using var key = hive.OpenSubKey(ExplorerPolicies);
        return key?.GetValue("NoRecycleFiles") is int value && value != 0;
    }

    /// <summary>"{guid}" for a drive root, from its "\\?\Volume{guid}\" name.</summary>
    private static string? VolumeKey(string root)
    {
        var name = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPointW(Path.TrimEndingDirectorySeparator(root) + "\\", name, name.Capacity)) return null;
        string text = name.ToString();
        int open = text.IndexOf('{'), close = text.IndexOf('}');
        return open >= 0 && close > open ? text[open..(close + 1)] : null;
    }
}
