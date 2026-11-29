using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using Xunit;

namespace LocalClip.Core.Tests;

public sealed class ExportAspectTests
{
    [Theory]
    [InlineData(1920,1080)] [InlineData(1080,1920)] [InlineData(641,359)] [InlineData(854,480)]
    public void FitPresetsAreBoundedEvenAndHaveExactAspect(int width, int height)
    {
        foreach (string preset in ExportAspectPresets.All.Where(p => !ExportAspectPresets.Crops(p)))
        {
            var canvas = ExportAspectPresets.Canvas(preset, width, height);
            Assert.True(canvas.Width <= width && canvas.Height <= height);
            Assert.True(ExportAspectPresets.MatchesDimensions(preset, canvas.Width, canvas.Height));
            string filter = ExportAspectPresets.VideoFilter(preset, canvas.Width, canvas.Height);
            Assert.Contains("force_original_aspect_ratio=decrease", filter);
            if (preset != ExportAspectPresets.Original) Assert.Contains("pad=", filter);
            Assert.DoesNotContain("crop=", filter);
        }
    }

    [Fact]
    public void AspectChangesFingerprintAndNameButOrganizationDoesNot()
    {
        string path = Path.Combine(Path.GetTempPath(), "nonexistent-clip.mkv");
        var clip = new ClipMetadata { OriginalFilePath = path, AudioTracks = [] };
        string Fingerprint(string aspect) => ExportFingerprint.Compute(path, 0, 10, clip.AudioTracks, 20, aspect);
        string original = Fingerprint(ExportAspectPresets.Original);
        clip.Tags = ["favorite moment"]; clip.GameName = "Arena"; clip.IsFavorite = true;
        Assert.Equal(original, Fingerprint(ExportAspectPresets.Original));
        Assert.NotEqual(original, Fingerprint(ExportAspectPresets.Vertical9x16));
        Assert.NotEqual(Fingerprint(ExportAspectPresets.Square1x1), Fingerprint(ExportAspectPresets.Vertical9x16));
        Assert.NotEqual(ShareExportNaming.ForOriginal(path, 20), ShareExportNaming.ForOriginal(path, 20, ExportAspectPresets.Square1x1));
        Assert.Throws<ArgumentException>(() => Fingerprint("crop-unknown"));
        Assert.Throws<ArgumentException>(() => ExportAspectPresets.Canvas(ExportAspectPresets.Vertical9x16, 8, 8));
        Assert.NotEqual(Fingerprint(ExportAspectPresets.Fill9x16), Fingerprint(ExportAspectPresets.Vertical9x16));
        Assert.NotEqual(ShareExportNaming.ForOriginal(path, 20, ExportAspectPresets.Vertical9x16),
            ShareExportNaming.ForOriginal(path, 20, ExportAspectPresets.Fill9x16));
        Assert.EndsWith("_Fill9x16.mp4", ShareExportNaming.ForOriginal(path, 20, ExportAspectPresets.Fill9x16));
    }

    [Theory]
    [InlineData(1920,1080)] [InlineData(1080,1920)] [InlineData(641,359)] [InlineData(854,480)] [InlineData(2560,1440)]
    public void FillCropsTheCentreIntoAnExactNineBySixteenCanvas(int width, int height)
    {
        var canvas = ExportAspectPresets.Canvas(ExportAspectPresets.Fill9x16, width, height);
        Assert.Equal(ExportAspectPresets.Canvas(ExportAspectPresets.Vertical9x16, width, height), canvas);
        Assert.True(canvas.Width <= width && canvas.Height <= height);
        Assert.True(ExportAspectPresets.MatchesDimensions(ExportAspectPresets.Fill9x16, canvas.Width, canvas.Height));
        string filter = ExportAspectPresets.VideoFilter(ExportAspectPresets.Fill9x16, canvas.Width, canvas.Height);
        Assert.StartsWith($"scale={canvas.Width}:{canvas.Height}:force_original_aspect_ratio=increase", filter);
        Assert.Contains($"crop={canvas.Width}:{canvas.Height}:(in_w-{canvas.Width})/2:(in_h-{canvas.Height})/2", filter);
        Assert.DoesNotContain("pad=", filter);
        Assert.EndsWith(",setsar=1,format=yuv420p", filter);
        Assert.True(filter.IndexOf("scale=", StringComparison.Ordinal) < filter.IndexOf("crop=", StringComparison.Ordinal));
    }

    [Fact]
    public void FillIsAValidPresetBesideFitAndKeepsItsOwnLabel()
    {
        Assert.Equal(new[] { "Original", "Vertical9x16", "Fill9x16", "Square1x1" }, ExportAspectPresets.All);
        Assert.True(ExportAspectPresets.IsValid(ExportAspectPresets.Fill9x16));
        Assert.True(ExportAspectPresets.Crops(ExportAspectPresets.Fill9x16));
        Assert.False(ExportAspectPresets.Crops(ExportAspectPresets.Vertical9x16));
        Assert.Equal("Fit 9:16", ExportAspectPresets.Label(ExportAspectPresets.Vertical9x16));
        Assert.Equal("Fill 9:16 (crop)", ExportAspectPresets.Label(ExportAspectPresets.Fill9x16));
        Assert.False(ExportAspectPresets.MatchesDimensions(ExportAspectPresets.Fill9x16, 1920, 1080));
        Assert.Equal("pixel", ExportAspectPresets.VideoFilter(ExportAspectPresets.Fill9x16, 594, 1056, "pixel").Split("format=")[1]);
    }

    [Fact]
    public void AClipSavedWithFillLoadsBackWithItsPreset()
    {
        var clip = new ClipMetadata { ExportAspectPreset = ExportAspectPresets.Fill9x16 };
        string json = System.Text.Json.JsonSerializer.Serialize(clip);
        var loaded = System.Text.Json.JsonSerializer.Deserialize<ClipMetadata>(json)!;
        Assert.Equal(ExportAspectPresets.Fill9x16, loaded.ExportAspectPreset);
        Assert.True(ExportAspectPresets.IsValid(loaded.ExportAspectPreset));
    }
}
