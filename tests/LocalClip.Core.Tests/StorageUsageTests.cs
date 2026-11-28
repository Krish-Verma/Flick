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
            var o = Path.Combine(root, "o"); var e = Path.Combine(root, "e"); var data = Path.Combine(root, "data");
            Directory.CreateDirectory(Path.Combine(o, "sub")); Directory.CreateDirectory(e);
            File.WriteAllBytes(Path.Combine(o, "a.mp4"), new byte[100]);
            File.WriteAllBytes(Path.Combine(o, "sub", "b.mp4"), new byte[50]);
            File.WriteAllBytes(Path.Combine(e, "x.mp4"), new byte[30]);
            WriteCache(data);
            var b = StorageUsage.Measure(o, e, data);
            Assert.Equal(150, b.OriginalsBytes);
            Assert.Equal(30, b.ExportsBytes);
            Assert.Equal(11 + 13, b.CacheBytes); // Thumbnails, settings, index, logs and Rewind are not previews.
            Assert.True(b.DriveTotalBytes >= b.DriveFreeBytes);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void ClearPreviewsFreesExactlyWhatTheLegendCounts()
    {
        var data = Path.Combine(Path.GetTempPath(), "flick-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            WriteCache(data);
            long measured = StorageUsage.Measure("/no/such/o", "/no/such/e", data).CacheBytes;
            Assert.Equal(measured, CacheLocations.ClearUnder(data));
            Assert.Equal(0, StorageUsage.Measure("/no/such/o", "/no/such/e", data).CacheBytes);
            foreach (string kept in new[] { "settings.json", "clips_index.json", Path.Combine("logs", "flick.log"),
                         Path.Combine("rewind", "snap.mkv"), Path.Combine("PreviewCache", "user-video.mp4"),
                         Path.Combine("Thumbnails", "a.jpg") })
                Assert.True(File.Exists(Path.Combine(data, kept)), kept + " must survive Clear cache.");
            Assert.True(Directory.Exists(Path.Combine(data, "sprites"))); // Folders stay.
            Assert.DoesNotContain("Thumbnails", CacheLocations.RelativeDirectories); // The shelf keeps its stills.
        }
        finally { try { Directory.Delete(data, true); } catch { } }
    }

    /// <summary>11 bytes of sprites and 13 of playback previews, plus thumbnails and other non-preview files.</summary>
    private static void WriteCache(string data)
    {
        void Write(string relative, int bytes)
        {
            string path = Path.Combine(data, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[bytes]);
        }
        Write(Path.Combine("Thumbnails", "a.jpg"), 7);
        Write(Path.Combine("sprites", "a.jpg"), 11);
        Write(Path.Combine(CacheLocations.RelativeDirectories[1], "p.mp4"), 13);
        Write("settings.json", 100);
        Write("clips_index.json", 200);
        Write(Path.Combine("logs", "flick.log"), 300);
        Write(Path.Combine("rewind", "snap.mkv"), 400);
        Write(Path.Combine("PreviewCache", "user-video.mp4"), 500);
    }

    [Fact]
    public void Measure_MissingDirectoriesAreZero()
    {
        var b = StorageUsage.Measure("/no/such/a", "/no/such/b", "/no/such/c");
        Assert.Equal(0, b.OriginalsBytes + b.ExportsBytes + b.CacheBytes);
    }
}
