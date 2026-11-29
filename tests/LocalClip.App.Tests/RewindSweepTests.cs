using System.IO;
using System.Reflection;
using LocalClip.App.ViewModels;
using Xunit;

namespace LocalClip.App.Tests;

/// <summary>Startup sweep (spec 5.3, final review minor 3): real files in temp folders, no profile access.</summary>
public sealed class RewindSweepTests
{
    [Fact]
    public void SweepDeletesEverySnapshotAndPartButNothingElse()
    {
        string root = Path.Combine(Path.GetTempPath(), "Flick-Rewind-Sweep-" + Guid.NewGuid().ToString("N"));
        string rewind = Path.Combine(root, "rewind"), originals = Path.Combine(root, "Originals");
        Directory.CreateDirectory(rewind);
        Directory.CreateDirectory(originals);
        var now = DateTime.UtcNow;
        string File(string folder, string name, TimeSpan age)
        {
            string path = Path.Combine(folder, name);
            System.IO.File.WriteAllBytes(path, [1]);
            System.IO.File.SetLastWriteTimeUtc(path, now - age);
            return path;
        }
        try
        {
            string old = File(rewind, "Flick_old.mkv", TimeSpan.FromHours(30));
            string fresh = File(rewind, "Flick_new.mkv", TimeSpan.FromMinutes(3));
            string part = File(rewind, "Flick_x.mkv.rewind-part", TimeSpan.Zero);
            string other = File(rewind, "notes.txt", TimeSpan.FromDays(9));
            string clip = File(originals, "Flick_clip_1.mkv", TimeSpan.FromDays(9));
            string originalsPart = File(originals, "Flick_y.mkv.rewind-part", TimeSpan.Zero);
            string keepPartial = File(originals, "Flick_clip_2.mkv.partial", TimeSpan.Zero); // an unfinished Keep copy

            var sweep = typeof(MainViewModel).GetMethod("SweepRewindLeftovers", BindingFlags.Static | BindingFlags.NonPublic)!;
            int deleted = (int)sweep.Invoke(null, [rewind, originals, null])!;

            Assert.Equal(5, deleted);
            Assert.False(System.IO.File.Exists(keepPartial));
            Assert.False(System.IO.File.Exists(old));
            Assert.False(System.IO.File.Exists(part));
            Assert.False(System.IO.File.Exists(originalsPart));
            Assert.False(System.IO.File.Exists(fresh)); // Nothing can reopen it after a restart.
            Assert.True(System.IO.File.Exists(other));
            Assert.True(System.IO.File.Exists(clip)); // The library is never touched.
            Assert.Equal(0, (int)sweep.Invoke(null, [Path.Combine(root, "missing"), null, null])!);
        }
        finally { Directory.Delete(root, true); }
    }
}
