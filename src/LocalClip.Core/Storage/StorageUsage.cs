using System;
using System.IO;

namespace LocalClip.Core.Storage;

public readonly record struct StorageBreakdown(
    long OriginalsBytes, long ExportsBytes, long CacheBytes,
    long DriveTotalBytes, long DriveFreeBytes, string DriveName);

public static class StorageUsage
{
    public static StorageBreakdown Measure(string originalsDir, string exportsDir, string cacheDir)
    {
        long total = 0, free = 0;
        string name = "";
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(originalsDir));
            if (!string.IsNullOrEmpty(root))
            {
                var d = new DriveInfo(root);
                total = d.TotalSize;
                free = d.AvailableFreeSpace;
                name = d.Name;
            }
        }
        catch { total = 0; free = 0; name = ""; }

        return new StorageBreakdown(DirSize(originalsDir), DirSize(exportsDir), DirSize(cacheDir), total, free, name);
    }

    private static long DirSize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return 0;
        long sum = 0;
        var stack = new System.Collections.Generic.Stack<string>();
        stack.Push(path);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            try
            {
                var di = new DirectoryInfo(dir);
                if (!di.Exists) continue;
                foreach (var f in di.EnumerateFiles())
                {
                    try { if ((f.Attributes & FileAttributes.ReparsePoint) == 0) sum += f.Length; } catch { }
                }
                foreach (var s in di.EnumerateDirectories())
                {
                    try { if ((s.Attributes & FileAttributes.ReparsePoint) == 0) stack.Push(s.FullName); } catch { }
                }
            }
            catch { }
        }
        return sum;
    }
}
