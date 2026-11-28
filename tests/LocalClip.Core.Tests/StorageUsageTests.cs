using System;
using System.IO;
using LocalClip.Core.Storage;
using Xunit;

namespace LocalClip.Core.Tests;

public class StorageUsageTests
{
    [Fact]
    public void Measure_SumsDirectories()
    {
        var root = Path.Combine(Path.GetTempPath(), "flick-usage-" + Guid.NewGuid().ToString("N"));
        try
        {
            var o = Path.Combine(root, "o"); var e = Path.Combine(root, "e"); var c = Path.Combine(root, "c");
            Directory.CreateDirectory(Path.Combine(o, "sub")); Directory.CreateDirectory(e); Directory.CreateDirectory(c);
            File.WriteAllBytes(Path.Combine(o, "a.mp4"), new byte[100]);
            File.WriteAllBytes(Path.Combine(o, "sub", "b.mp4"), new byte[50]);
            File.WriteAllBytes(Path.Combine(e, "x.mp4"), new byte[30]);
            File.WriteAllBytes(Path.Combine(c, "s.jpg"), new byte[7]);
            var b = StorageUsage.Measure(o, e, c);
            Assert.Equal(150, b.OriginalsBytes);
            Assert.Equal(30, b.ExportsBytes);
            Assert.Equal(7, b.CacheBytes);
            Assert.True(b.DriveTotalBytes >= b.DriveFreeBytes);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Measure_MissingDirectoriesAreZero()
    {
        var b = StorageUsage.Measure("/no/such/a", "/no/such/b", "/no/such/c");
        Assert.Equal(0, b.OriginalsBytes + b.ExportsBytes + b.CacheBytes);
    }
}
