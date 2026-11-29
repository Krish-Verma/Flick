using System;
using System.Collections.Generic;

namespace LocalClip.Core.Sound;

/// <summary>
/// Battery from an AirPods or Beats "proximity pairing" Bluetooth LE broadcast. Levels are
/// percentages in steps of 10, or null when that part is not reporting (in the case with the
/// lid shut, out of range, or a single-unit headset's other side).
/// </summary>
public sealed record AirPodsBattery(
    string Model,
    int? Left,
    int? Right,
    int? Case,
    bool LeftCharging,
    bool RightCharging,
    bool CaseCharging,
    bool SingleUnit)
{
    /// <summary>One number for headsets with no separate buds (AirPods Max, Beats over-ear).</summary>
    public int? Headset => SingleUnit ? Left ?? Right : null;

    /// <summary>The lowest bud level, for a compact tray or panel summary.</summary>
    public int? Lowest => Left is int l && Right is int r ? Math.Min(l, r) : Left ?? Right;
}

/// <summary>
/// Parses Apple manufacturer data (company 0x004C) of type 0x07, as Windows hands it over:
/// the two company-ID bytes are already stripped. The layout is community-documented
/// (OpenPods, AirPodsDesktop, LibrePods); nothing here talks to the device.
/// </summary>
public static class AirPodsAdvertisement
{
    public const ushort AppleCompanyId = 0x004C;
    public const byte ProximityPairingType = 0x07;
    /// <summary>Readings weaker than this are probably someone else's AirPods.</summary>
    public const short MinimumRssi = -70;

    private static readonly IReadOnlyDictionary<ushort, (string Name, bool Single)> Models = new Dictionary<ushort, (string, bool)>
    {
        [0x0220] = ("AirPods", false),
        [0x0F20] = ("AirPods (2nd generation)", false),
        [0x1320] = ("AirPods (3rd generation)", false),
        [0x1920] = ("AirPods 4", false),
        [0x1B20] = ("AirPods 4", false),
        [0x0E20] = ("AirPods Pro", false),
        [0x1420] = ("AirPods Pro 2", false),
        [0x2420] = ("AirPods Pro 2", false),
        [0x0A20] = ("AirPods Max", true),
        [0x1F20] = ("AirPods Max", true),
        [0x0320] = ("Powerbeats3", false),
        [0x0520] = ("BeatsX", false),
        [0x0620] = ("Beats Solo3", true),
        [0x0920] = ("Beats Studio3", true),
        [0x0B20] = ("Powerbeats Pro", false),
        [0x0C20] = ("Beats Solo Pro", true),
        [0x1020] = ("Beats Flex", false),
        [0x1120] = ("Beats Studio Buds", false),
        [0x1220] = ("Beats Fit Pro", false),
    };

    /// <summary>The battery reading, or null for anything that isn't a proximity-pairing broadcast.</summary>
    public static AirPodsBattery? TryParse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8 || data[0] != ProximityPairingType) return null;
        ushort modelId = (ushort)((data[3] << 8) | data[4]);
        (string name, bool single) = Models.TryGetValue(modelId, out var known) ? known : ("AirPods", false);

        // Bit 1 of the status byte's high nibble clear: the broadcasting bud is the left one,
        // so the battery nibbles are swapped.
        bool flipped = ((data[5] >> 4) & 0x02) == 0;
        int high = data[6] >> 4, low = data[6] & 0x0F;
        int? left = Level(flipped ? high : low);
        int? right = Level(flipped ? low : high);
        int? box = Level(data[7] & 0x0F);
        int charge = data[7] >> 4;
        bool leftCharging = left != null && (charge & (flipped ? 0x02 : 0x01)) != 0;
        bool rightCharging = right != null && (charge & (flipped ? 0x01 : 0x02)) != 0;
        bool caseCharging = box != null && (charge & 0x04) != 0;
        if (left == null && right == null && box == null) return null;
        return new AirPodsBattery(name, left, right, single ? null : box, leftCharging, rightCharging, !single && caseCharging, single);
    }

    /// <summary>0–10 is tens of percent; 15 (and anything else) means "not reporting".</summary>
    private static int? Level(int nibble) => nibble is >= 0 and <= 10 ? nibble * 10 : null;

    /// <summary>True for paired-device names the battery can belong to.</summary>
    public static bool IsApplePairedName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (name.Contains("AirPods", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("Beats", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("Powerbeats", StringComparison.OrdinalIgnoreCase));

    /// <summary>"L 80% · R 70% · Case 40%", with ⚡ after a level that is charging.</summary>
    public static string Describe(AirPodsBattery battery)
    {
        ArgumentNullException.ThrowIfNull(battery);
        if (battery.SingleUnit)
            return battery.Headset is int level ? Percent(level, battery.LeftCharging || battery.RightCharging) : "Battery unknown";
        var parts = new List<string>(3);
        if (battery.Left is int l) parts.Add("L " + Percent(l, battery.LeftCharging));
        if (battery.Right is int r) parts.Add("R " + Percent(r, battery.RightCharging));
        if (battery.Case is int c) parts.Add("Case " + Percent(c, battery.CaseCharging));
        return parts.Count == 0 ? "Battery unknown" : string.Join(" · ", parts);
    }

    private static string Percent(int level, bool charging) => level + "%" + (charging ? " ⚡" : "");
}
