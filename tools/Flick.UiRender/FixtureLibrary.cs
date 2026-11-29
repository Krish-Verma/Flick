using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalClip.Core.Audio;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace Flick.UiRender;

internal static partial class Program
{
    /// <summary>
    /// Fourteen synthetic clips across Today, Yesterday and a dated day, in two games, with one
    /// favorite, one Ready card (a real placeholder MP4 that passes the production readiness
    /// check) and one card that the shelf fixture marks Preparing. Originals are empty files;
    /// thumbnails are generated gradients. Nothing here is decoded as media.
    /// </summary>
    private sealed class FixtureLibrary
    {
        public const string Valorant = "Valorant";
        public const string RocketLeague = "Rocket League";
        public const string ValorantExe = "VALORANT-Win64-Shipping.exe";
        public const string RocketLeagueExe = "RocketLeague.exe";
        public const string ValorantPath = @"C:\Riot Games\VALORANT\live\ShooterGame\Binaries\Win64\VALORANT-Win64-Shipping.exe";
        public const string RocketLeaguePath = @"C:\Program Files\Epic Games\rocketleague\Binaries\Win64\RocketLeague.exe";
        public const long ReadyBytes = 18_400_000; // "Ready · 18.4 MB" / "Drag to Discord · 18.4 MB"

        public required List<ClipMetadata> Clips { get; init; }
        /// <summary>"Clutch 1v3": three markers and Game, Microphone and System tracks.</summary>
        public required ClipMetadata MarkerClip { get; init; }
        public required ClipMetadata ReadyClip { get; init; }
        public required ClipMetadata PreparingClip { get; init; }
        public required ClipMetadata FavoriteClip { get; init; }
        public required string ReadyExportPath { get; init; }
        public required string StillsFolder { get; init; }

        public static FixtureLibrary Create(Harness h, AppSettings settings)
        {
            Directory.CreateDirectory(settings.OriginalsFolder);
            Directory.CreateDirectory(settings.ExportsFolder);
            string stills = Path.Combine(h.Fixtures, "Stills");
            Directory.CreateDirectory(stills);
            DateTime now = DateTime.Now, today = now.Date;
            // Times stay inside today even just after midnight, so the Today group always exists.
            DateTime TodayAt(int minutesAgo) => today.AddMinutes(Math.Max(1, (now - today).TotalMinutes - minutesAgo));
            DateTime DayAt(int daysAgo, int hour, int minute) => today.AddDays(-daysAgo).AddHours(hour).AddMinutes(minute);
            // (title or null for an automatic title, game, created, seconds)
            var specs = new (string? Title, string Game, DateTime Created, double Seconds)[]
            {
                ("Clutch 1v3", Valorant, TodayAt(12), 30),
                (null, Valorant, TodayAt(41), 30),
                ("Overtime winner", RocketLeague, TodayAt(76), 45),
                (null, RocketLeague, TodayAt(97), 20),
                ("Ace on Haven", Valorant, TodayAt(131), 60),
                (null, Valorant, DayAt(1, 22, 41), 30),
                ("Ceiling shot", RocketLeague, DayAt(1, 22, 5), 15),
                (null, Valorant, DayAt(1, 21, 30), 30),
                ("Retake on B", Valorant, DayAt(1, 20, 52), 40),
                (null, RocketLeague, DayAt(1, 20, 10), 30),
                ("Last-second save", RocketLeague, DayAt(4, 19, 44), 25),
                (null, Valorant, DayAt(4, 19, 20), 30),
                ("Spike defuse", Valorant, DayAt(4, 18, 58), 35),
                (null, RocketLeague, DayAt(4, 18, 31), 30),
            };
            var clips = new List<ClipMetadata>();
            for (int index = 0; index < specs.Length; index++)
            {
                var (title, game, created, seconds) = specs[index];
                // The editor's clip has a long imported-style name, so Details shows its ellipsis.
                string original = Path.Combine(settings.OriginalsFolder, index == 0
                    ? $"Valorant {created:yyyy.MM.dd - HH.mm.ss}.{index:D2}.DVR - Clutch 1v3 on Haven (imported).mkv"
                    : $"Flick_clip_{created:yyyyMMdd_HHmmss}_{index:D2}.mkv");
                File.WriteAllBytes(original, Array.Empty<byte>());
                string still = Path.Combine(stills, $"still-{index:D2}.png");
                WriteSyntheticStill(still, index, 320, 180);
                bool rocket = game == RocketLeague;
                var clip = new ClipMetadata
                {
                    Id = $"render-{index:D2}",
                    OriginalFilePath = original,
                    Title = title ?? ClipTitleRules.Create(game, created),
                    GameName = game,
                    GameExe = rocket ? RocketLeagueExe : ValorantExe,
                    TargetName = game,
                    CreatedAt = created,
                    DurationSeconds = seconds,
                    TrimEndSeconds = seconds,
                    Width = 1920, Height = 1080, Fps = rocket ? 30 : 60,
                    FileSizeBytes = (long)(seconds * 2_400_000),
                    ThumbnailPath = still,
                    AudioTracks = new()
                    {
                        new AudioTrackInfo { Name = "Game", StreamIndex = 0, TrackIndex = 0, Role = AudioTrackRole.Game, Gain = 1 },
                        new AudioTrackInfo { Name = "Microphone", StreamIndex = 1, TrackIndex = 1, Role = AudioTrackRole.Microphone, Gain = .8 },
                        new AudioTrackInfo { Name = "System", StreamIndex = 2, TrackIndex = 2, Role = AudioTrackRole.System, Gain = 1, IsMuted = true },
                    },
                };
                clips.Add(clip);
            }
            var marker = clips[0];
            marker.Markers = new() { new ClipMarker(6.2, ""), new ClipMarker(14.8, ""), new ClipMarker(24.1, "") };
            marker.TrimStartSeconds = 4.2;
            marker.TrimEndSeconds = 21.8;
            var favorite = clips[4];
            favorite.IsFavorite = true;

            // Ready: a placeholder file at the production export name, with the production
            // fingerprint and the exact size, so ReadyShareFile accepts it (it is never played).
            var ready = clips[1];
            int target = ShareExportTargets.IsValid(settings.DiscordTargetSizeMb) ? settings.DiscordTargetSizeMb : ShareExportTargets.DefaultMb;
            string export = Path.Combine(settings.ExportsFolder, ShareExportNaming.ForOriginal(ready.OriginalFilePath, target, ready.ExportAspectPreset));
            using (var stream = new FileStream(export, FileMode.CreateNew, FileAccess.Write)) stream.SetLength(ReadyBytes);
            var trim = TrimValidator.Normalize(ready.TrimStartSeconds, ready.TrimEndSeconds, ready.DurationSeconds);
            ready.ExportedFilePath = export;
            ready.ExportedFileSizeBytes = ReadyBytes;
            ready.LastExportFingerprint = ExportFingerprint.Compute(ready.OriginalFilePath, trim.Start, trim.End,
                ready.AudioTracks, target, ready.ExportAspectPreset);
            ready.LastExportTargetMb = target;
            ready.LastExportedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-30);
            ready.IsExportReady = true;

            return new FixtureLibrary
            {
                Clips = clips, MarkerClip = marker, ReadyClip = ready, PreparingClip = clips[2], FavoriteClip = favorite,
                ReadyExportPath = export, StillsFolder = stills,
            };
        }
    }

    private static readonly Color[][] StillPalettes =
    [
        [Color.FromRgb(0x2B, 0x1B, 0x4A), Color.FromRgb(0xE0, 0x6A, 0x5A)],
        [Color.FromRgb(0x10, 0x2A, 0x43), Color.FromRgb(0x3F, 0xA7, 0xC9)],
        [Color.FromRgb(0x1E, 0x32, 0x1F), Color.FromRgb(0x9C, 0xC9, 0x5B)],
        [Color.FromRgb(0x3A, 0x18, 0x2E), Color.FromRgb(0xF2, 0x9E, 0x4C)],
        [Color.FromRgb(0x14, 0x1C, 0x3A), Color.FromRgb(0x8E, 0x7C, 0xF0)],
        [Color.FromRgb(0x2E, 0x22, 0x14), Color.FromRgb(0xD9, 0xB0, 0x5E)],
        [Color.FromRgb(0x0F, 0x2E, 0x2E), Color.FromRgb(0x4F, 0xD1, 0xB0)],
    ];

    /// <summary>A generated "scene": a gradient sky, a sun and a ground band. Clearly not gameplay.</summary>
    private static DrawingVisual SyntheticScene(int seed, double width, double height)
    {
        var palette = StillPalettes[seed % StillPalettes.Length];
        var visual = new DrawingVisual();
        using var context = visual.RenderOpen();
        var sky = new LinearGradientBrush(palette[0], palette[1], new Point(0, 0), new Point(1, 1));
        context.DrawRectangle(sky, null, new Rect(0, 0, width, height));
        double sunX = width * (.2 + (seed * 37 % 60) / 100d), sunY = height * (.28 + (seed * 13 % 20) / 100d);
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(150, 255, 236, 200)), null, new Point(sunX, sunY), height * .12, height * .12);
        var ground = new StreamGeometry();
        using (var path = ground.Open())
        {
            path.BeginFigure(new Point(0, height * .72), true, true);
            path.LineTo(new Point(width * .35, height * (.62 + (seed % 3) * .03)), true, false);
            path.LineTo(new Point(width * .7, height * .7), true, false);
            path.LineTo(new Point(width, height * .64), true, false);
            path.LineTo(new Point(width, height), true, false);
            path.LineTo(new Point(0, height), true, false);
        }
        context.DrawGeometry(new SolidColorBrush(Color.FromArgb(200, 12, 10, 20)), null, ground);
        return visual;
    }

    private static void WriteSyntheticStill(string path, int seed, int width, int height)
    {
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(SyntheticScene(seed, width, height));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>Ten synthetic filmstrip frames (the unshown window never decodes the sprite strip).</summary>
    private static IReadOnlyList<Brush> SyntheticFilmstrip(int seed)
    {
        var frames = new List<Brush>();
        for (int index = 0; index < 10; index++)
        {
            var bitmap = new RenderTargetBitmap(160, 90, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(SyntheticScene(seed + index, 160, 90));
            bitmap.Freeze();
            var brush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            frames.Add(brush);
        }
        return frames;
    }
}
