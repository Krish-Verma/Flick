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
    [InlineData("C:\\Games\\EldenRing\\eldenring.exe", "Elden Ring")]
    [InlineData("CS2.EXE", "Counter-Strike 2")]
    public void Resolve_KnownExes(string exe, string expected)
        => Assert.Equal(expected, GameNameResolver.Resolve(exe, "whatever - title"));

    [Fact]
    public void Resolve_FallsBackToCleanTitle()
        => Assert.Equal("My Game", GameNameResolver.Resolve("MyGame.exe", "My Game - v1.2"));

    [Theory]
    [InlineData("a.exe", "Cool Game | Main Menu", "Cool Game")]
    [InlineData("a.exe", "Cool Game (DX12)", "Cool Game")]
    [InlineData("a.exe", "  Cool   Game  v1.2.3 ", "Cool Game")]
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
    public void Resolve_EmptyInputs_ReturnsEmpty()
        => Assert.Equal("", GameNameResolver.Resolve("", ""));
}
