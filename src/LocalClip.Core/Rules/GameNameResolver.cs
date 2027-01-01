using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace LocalClip.Core.Rules;

/// <summary>
/// Maps a captured process (exe + window title) to a friendly game name.
/// Order: built-in exe map, then cleaned window title, then exe name, then "".
/// Only mappings that are certain are listed; a title fallback beats a wrong name.
/// </summary>
public static class GameNameResolver
{
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["VALORANT-Win64-Shipping.exe"] = "Valorant",
        ["cs2.exe"] = "Counter-Strike 2",
        ["csgo.exe"] = "Counter-Strike: Global Offensive",
        ["r5apex.exe"] = "Apex Legends",
        ["r5apex_dx12.exe"] = "Apex Legends",
        ["FortniteClient-Win64-Shipping.exe"] = "Fortnite",
        ["League of Legends.exe"] = "League of Legends",
        ["Overwatch.exe"] = "Overwatch 2",
        ["RocketLeague.exe"] = "Rocket League",
        ["cod.exe"] = "Call of Duty",
        ["ModernWarfare.exe"] = "Call of Duty: Modern Warfare",
        ["GTA5.exe"] = "Grand Theft Auto V",
        ["RDR2.exe"] = "Red Dead Redemption 2",
        ["eldenring.exe"] = "Elden Ring",
        ["RainbowSix.exe"] = "Rainbow Six Siege",
        ["RainbowSix_Vulkan.exe"] = "Rainbow Six Siege",
        ["destiny2.exe"] = "Destiny 2",
        ["dota2.exe"] = "Dota 2",
        ["TslGame.exe"] = "PUBG: Battlegrounds",
        ["Marvel-Win64-Shipping.exe"] = "Marvel Rivals",
        ["MarvelRivals.exe"] = "Marvel Rivals",
        ["project8.exe"] = "Deadlock",
        ["helldivers2.exe"] = "Helldivers 2",
        ["DeltaForceClient-Win64-Shipping.exe"] = "Delta Force",
        ["DeltaForceClient.exe"] = "Delta Force",
        ["PathOfExileSteam.exe"] = "Path of Exile",
        ["PathOfExile.exe"] = "Path of Exile",
        ["PathOfExile_x64Steam.exe"] = "Path of Exile",
        ["PathOfExile_x64.exe"] = "Path of Exile",
        ["PathOfExile2Steam.exe"] = "Path of Exile 2",
        ["PathOfExile2.exe"] = "Path of Exile 2",
        ["PathOfExile2_x64Steam.exe"] = "Path of Exile 2",
        ["PathOfExile2_x64.exe"] = "Path of Exile 2",
        ["MonsterHunterWilds.exe"] = "Monster Hunter Wilds",
        ["FragPunk-Win64-Shipping.exe"] = "FragPunk",
        ["SplitFiction.exe"] = "Split Fiction",
        ["PioneerGame.exe"] = "ARC Raiders",
        ["ArcRaiders-Win64-Shipping.exe"] = "ARC Raiders",
        ["RainbowSix_DX11.exe"] = "Rainbow Six Siege",
        ["RainbowSix_DX12.exe"] = "Rainbow Six Siege",
        ["RainbowSix_BE.exe"] = "Rainbow Six Siege",
        ["FortniteClient-Win64-Shipping_EAC.exe"] = "Fortnite",
        ["FortniteClient-Win64-Shipping_EAC_EOS.exe"] = "Fortnite",
        ["FortniteClient-Win64-Shipping_BE.exe"] = "Fortnite",
        ["BlackOps6.exe"] = "Call of Duty: Black Ops 6",
        ["GTA5_Enhanced.exe"] = "Grand Theft Auto V",
        ["b1-Win64-Shipping.exe"] = "Black Myth: Wukong",
        ["Schedule I.exe"] = "Schedule I",
        ["REPO.exe"] = "R.E.P.O.",
        ["PEAK.exe"] = "PEAK",
        ["OblivionRemastered-Win64-Shipping.exe"] = "The Elder Scrolls IV: Oblivion Remastered",
        ["SandFall-Win64-Shipping.exe"] = "Clair Obscur: Expedition 33",
        ["KCD2.exe"] = "Kingdom Come: Deliverance II",
        ["Space Marine 2 - Retail.exe"] = "Warhammer 40,000: Space Marine 2",
        ["Warhammer 40000 Space Marine 2 - Retail.exe"] = "Warhammer 40,000: Space Marine 2",
        ["ArenaBreakoutInfinite.exe"] = "Arena Breakout: Infinite",
        ["UAGame.exe"] = "Arena Breakout: Infinite",
        ["TheFirstDescendant-Win64-Shipping.exe"] = "The First Descendant",
        ["OnceHuman.exe"] = "Once Human",
        ["GenshinImpact.exe"] = "Genshin Impact",
        ["StarRail.exe"] = "Honkai: Star Rail",
        ["ZenlessZoneZero.exe"] = "Zenless Zone Zero",
        ["Wuthering Waves.exe"] = "Wuthering Waves",
        ["RobloxPlayerBeta.exe"] = "Roblox",
        ["Minecraft.Windows.exe"] = "Minecraft",
        ["FC25.exe"] = "EA Sports FC 25",
        ["FC26.exe"] = "EA Sports FC 26",
        ["bf6.exe"] = "Battlefield 6",
        ["EscapeFromTarkov.exe"] = "Escape from Tarkov",
        ["Cyberpunk2077.exe"] = "Cyberpunk 2077",
        ["witcher3.exe"] = "The Witcher 3",
        ["bg3.exe"] = "Baldur's Gate 3",
        ["bg3_dx11.exe"] = "Baldur's Gate 3",
        ["Palworld-Win64-Shipping.exe"] = "Palworld",
        ["Wow.exe"] = "World of Warcraft",
        ["WowClassic.exe"] = "World of Warcraft Classic",
        ["Diablo IV.exe"] = "Diablo IV",
        ["Hearthstone.exe"] = "Hearthstone",
        ["Warframe.x64.exe"] = "Warframe",
        ["Gw2-64.exe"] = "Guild Wars 2",
        ["ffxiv_dx11.exe"] = "Final Fantasy XIV",
        ["eurotrucks2.exe"] = "Euro Truck Simulator 2",
        ["HogwartsLegacy.exe"] = "Hogwarts Legacy",
        ["Stardew Valley.exe"] = "Stardew Valley",
        ["Terraria.exe"] = "Terraria",
        ["Among Us.exe"] = "Among Us",
        ["FallGuys_client_game.exe"] = "Fall Guys",
        ["RustClient.exe"] = "Rust",
        ["DayZ_x64.exe"] = "DayZ",
        ["ArmA3_x64.exe"] = "Arma 3",
        ["Phasmophobia.exe"] = "Phasmophobia",
        ["Lethal Company.exe"] = "Lethal Company",
        ["Content Warning.exe"] = "Content Warning",
        ["Subnautica.exe"] = "Subnautica",
        ["hollow_knight.exe"] = "Hollow Knight",
        ["Celeste.exe"] = "Celeste",
        ["Cuphead.exe"] = "Cuphead",
        ["Sekiro.exe"] = "Sekiro: Shadows Die Twice",
        ["DarkSoulsIII.exe"] = "Dark Souls III",
        ["Dishonored2.exe"] = "Dishonored 2",
        ["BattlefieldV.exe"] = "Battlefield V",
        ["bf1.exe"] = "Battlefield 1",
        ["bf4.exe"] = "Battlefield 4",
        ["BF2042.exe"] = "Battlefield 2042",
        ["left4dead2.exe"] = "Left 4 Dead 2",
        ["tf_win64.exe"] = "Team Fortress 2",
    };

    private static readonly HashSet<string> JavaHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "javaw.exe", "java.exe",
    };

    private static readonly HashSet<string> GenericTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Desktop", "Program Manager", "Task Switching", "Start", "Search", "Settings",
        "Windows Default Lock Screen", "Windows Shell Experience Host", "Untitled",
    };

    private static readonly Regex VersionSuffix = new(@"\s+(v|ver\.?|version)\s*\d+(\.\d+)*\w*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ParenTag = new(
        @"\s*[\(\[]\s*(DX\s?\d+|DirectX\s?\d*|Vulkan|OpenGL|x64|x86|64-?bit|32-?bit|Beta)\s*[\)\]]\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    public static string Resolve(string exe, string windowTitle)
    {
        string exeName = Path.GetFileName((exe ?? "").Trim().Replace('\\', '/'));
        string title = windowTitle ?? "";

        if (TryGetKnownName(exeName, title, out var friendly)) return friendly;

        string stem = exeName.Length > 0 ? Path.GetFileNameWithoutExtension(exeName) : "";
        string cleanedStem = StripShippingSuffix(stem);
        string cleaned = CleanTitle(title);
        if (cleaned.Length > 0
            && !cleaned.Equals(stem, StringComparison.OrdinalIgnoreCase)
            && !cleaned.Equals(cleanedStem, StringComparison.OrdinalIgnoreCase)
            && !cleaned.Equals(exeName, StringComparison.OrdinalIgnoreCase))
        {
            return cleaned;
        }

        return cleanedStem;
    }

    private static string StripShippingSuffix(string stem)
    {
        foreach (string suffix in new[] { "-Win64-Shipping", "-WinGDK-Shipping" })
        {
            if (stem.Length > suffix.Length && stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return stem[..^suffix.Length];
        }
        return stem;
    }

    /// <summary>Hosts that are recognised only with a matching window title.</summary>
    public static bool IsTitleGatedHost(string exe)
    {
        string exeName = Path.GetFileName((exe ?? "").Trim().Replace('\\', '/'));
        return JavaHosts.Contains(exeName) || exeName.Equals("Discovery.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True only for the built-in, certain exe map (plus the title-gated Java
    /// and Discovery hosts). Title cleaning and exe-stem fallbacks never count.
    /// </summary>
    public static bool TryGetKnownName(string exe, string windowTitle, out string name)
    {
        name = "";
        string exeName = Path.GetFileName((exe ?? "").Trim().Replace('\\', '/'));
        string title = windowTitle ?? "";
        if (exeName.Length == 0) return false;
        if (JavaHosts.Contains(exeName))
        {
            if (title.Contains("Minecraft", StringComparison.OrdinalIgnoreCase)) name = "Minecraft";
        }
        else if (exeName.Equals("Discovery.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (title.Contains("FINALS", StringComparison.OrdinalIgnoreCase)) name = "The Finals";
        }
        else if (Known.TryGetValue(exeName, out var friendly))
        {
            name = friendly;
        }
        return name.Length > 0;
    }

    private static string CleanTitle(string title)
    {
        string t = Spaces.Replace(title.Trim(), " ");
        if (t.Length == 0) return "";

        int cut;
        // Dashes only separate when surrounded by spaces.
        foreach (var sep in new[] { " - ", " \u2013 ", " \u2014 " })
        {
            cut = t.IndexOf(sep, StringComparison.Ordinal);
            if (cut >= 0) t = t[..cut];
        }
        cut = t.IndexOf('|');
        if (cut >= 0) t = t[..cut];
        t = t.Trim();

        string prev;
        do
        {
            prev = t;
            t = ParenTag.Replace(t, "").Trim();
            t = VersionSuffix.Replace(t, "").Trim();
        } while (t != prev);

        if (t.Length == 0 || GenericTitles.Contains(t)) return "";
        return t;
    }
}
