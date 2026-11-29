using LocalClip.Core.Storage;

namespace LocalClip.Core.Tests;

public class DurableJsonTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "flick-dj-" + Guid.NewGuid().ToString("N"));
    public DurableJsonTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private record Sample(string Name, int Value);

    [Fact]
    public void Save_WritesBakOfPrevious()
    {
        string path = Path.Combine(_dir, "a.json");
        DurableJson.Save(path, new Sample("one", 1));
        DurableJson.Save(path, new Sample("two", 2));
        Assert.True(File.Exists(path + ".bak"));
        Assert.Contains("one", File.ReadAllText(path + ".bak"));
        Assert.Contains("two", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Load_FallsBackToBak_WhenPrimaryCorrupt()
    {
        string path = Path.Combine(_dir, "b.json");
        DurableJson.Save(path, new Sample("one", 1));
        DurableJson.Save(path, new Sample("two", 2));
        File.WriteAllText(path, "{ not json");
        Assert.True(DurableJson.TryLoad<Sample>(path, out var v, out bool fromBackup));
        Assert.True(fromBackup);
        Assert.Equal("one", v!.Name);
    }

    [Fact]
    public void Load_FallsBackToBak_WhenPrimaryZeroLength()
    {
        string path = Path.Combine(_dir, "c.json");
        DurableJson.Save(path, new Sample("one", 1));
        DurableJson.Save(path, new Sample("two", 2));
        File.WriteAllBytes(path, Array.Empty<byte>());
        Assert.True(DurableJson.TryLoad<Sample>(path, out var v, out bool fromBackup));
        Assert.True(fromBackup);
        Assert.Equal(1, v!.Value);
    }

    [Fact]
    public void Load_ReturnsFalse_WhenBothUnreadable()
    {
        string path = Path.Combine(_dir, "d.json");
        File.WriteAllText(path, "garbage");
        File.WriteAllText(path + ".bak", "garbage");
        Assert.False(DurableJson.TryLoad<Sample>(path, out _, out _));
    }

    [Fact]
    public void Load_UsesPrimary_WhenValid()
    {
        string path = Path.Combine(_dir, "e.json");
        DurableJson.Save(path, new Sample("one", 1));
        Assert.True(DurableJson.TryLoad<Sample>(path, out var v, out bool fromBackup));
        Assert.False(fromBackup);
        Assert.Equal("one", v!.Name);
    }
}
