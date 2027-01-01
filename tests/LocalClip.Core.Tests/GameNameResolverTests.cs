using LocalClip.Core.Rules;
using Xunit;

namespace LocalClip.Core.Tests;

public class GameNameResolverTests
{
    [Theory]
    [InlineData("VALORANT-Win64-Shipping.exe", "Valorant")]
    [InlineData("cs2.exe", "Counter-Strike 2")]
    [InlineData("r5apex.exe", "Apex Legends")]
    [InlineData("r5apex_dx12.exe", "Apex Legends")]
    [InlineData("FortniteClient-Win64-Shipping.exe", "Fortnite")]
    [InlineData("FortniteClient-Win64-Shipping_EAC_EOS.exe", "Fortnite")]
    [InlineData("Marvel-Win64-Shipping.exe", "Marvel Rivals")]
    [InlineData("MarvelRivals.exe", "Marvel Rivals")]
    [InlineData("DeltaForceClient-Win64-Shipping.exe", "Delta Force")]
    [InlineData("PathOfExileSteam.exe", "Path of Exile")]
    [InlineData("PathOfExile2Steam.exe", "Path of Exile 2")]
    [InlineData("MonsterHunterWilds.exe", "Monster Hunter Wilds")]
    [InlineData("FragPunk-Win64-Shipping.exe", "FragPunk")]
    [InlineData("SplitFiction.exe", "Split Fiction")]
    [InlineData("PioneerGame.exe", "ARC Raiders")]
    [InlineData("RainbowSix_DX12.exe", "Rainbow Six Siege")]
    [InlineData("C:\\Games\\EldenRing\\eldenring.exe", "Elden Ring")]
    [InlineData("CS2.EXE", "Counter-Strike 2")]
    public void Resolve_KnownExes(string exe, string expected)
        => Assert.Equal(expected, GameNameResolver.Resolve(exe, "whatever - title"));

    [Fact]
    public void Resolve_StripsUnrealShippingSuffixOnStemFallback()
    {
        Assert.Equal("CustomShooter", GameNameResolver.Resolve("CustomShooter-Win64-Shipping.exe", ""));
        Assert.Equal("CustomShooter", GameNameResolver.Resolve("CustomShooter-WinGDK-Shipping.exe", "Desktop"));
    }

    [Fact]
    public void Resolve_FallsBackToCleanTitle()
        => Assert.Equal("My Game", GameNameResolver.Resolve("MyGame.exe", "My Game - v1.2"));

    [Theory]
    [InlineData("a.exe", "Cool Game | Main Menu", "Cool Game")]
    [InlineData("a.exe", "Cool Game (DX12)", "Cool Game")]
    [InlineData("a.exe", "  Cool   Game  v1.2.3 ", "Cool Game")]
    [InlineData("a.exe", "Cool Game version 2.0", "Cool Game")]
    [InlineData("a.exe", "Cool Game ver 3", "Cool Game")]
    [InlineData("a.exe", "Counter-Strike 1.6", "Counter-Strike 1.6")]
    [InlineData("a.exe", "Cool Game (2023)", "Cool Game (2023)")]
    [InlineData("a.exe", "Cool Game (2)", "Cool Game (2)")]
    [InlineData("a.exe", "Cool Game (Vulkan)", "Cool Game")]
    [InlineData("a.exe", "Cool Game (Beta)", "Cool Game")]
    [InlineData("a.exe", "Cool Game (64-bit)", "Cool Game")]
    [InlineData("a.exe", "Cool Game \u2013 Level 3", "Cool Game")]
    [InlineData("a.exe", "Cool Game \u2014 Level 3", "Cool Game")]
    public void Resolve_CleansTitle(string exe, string title, string expected)
        => Assert.Equal(expected, GameNameResolver.Resolve(exe, title));

    [Theory]
    [InlineData("Desktop")]
    [InlineData("Program Manager")]
    [InlineData("")]
    [InlineData("MyGame.exe")]
    [InlineData("MyGame")]
    public void Resolve_IgnoresGenericOrEmptyTitles(string title)
        => Assert.Equal("MyGame", GameNameResolver.Resolve("MyGame.exe", title));

    [Fact]
    public void Resolve_JavawOnlyMapsWithMinecraftTitle()
    {
        Assert.Equal("Minecraft", GameNameResolver.Resolve("javaw.exe", "Minecraft 1.21"));
        Assert.Equal("Some Launcher", GameNameResolver.Resolve("javaw.exe", "Some Launcher"));
        Assert.Equal("javaw", GameNameResolver.Resolve("javaw.exe", ""));
    }

    [Fact]
    public void Resolve_LauncherAndAmbiguousExes()
    {
        Assert.Equal("League of Legends", GameNameResolver.Resolve("League of Legends.exe", ""));
        Assert.Equal("Launcher", GameNameResolver.Resolve("LeagueClient.exe", "Launcher"));
        Assert.Equal("The Finals", GameNameResolver.Resolve("Discovery.exe", "THE FINALS"));
        Assert.Equal("Discovery", GameNameResolver.Resolve("Discovery.exe", ""));
        Assert.Equal("Other App", GameNameResolver.Resolve("Discovery.exe", "Other App"));
    }

    [Fact]
    public void Resolve_EmptyInputs_ReturnsEmpty()
        => Assert.Equal("", GameNameResolver.Resolve("", ""));
}
