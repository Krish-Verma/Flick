using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Sound;
using Xunit;

namespace LocalClip.Core.Tests;

public class AirPodsAdvertisementTests
{
    // type, length, prefix, model (2), status, battery, charge|case, ...
    private static byte[] Broadcast(ushort model, byte status, byte battery, byte chargeAndCase) =>
        [0x07, 0x19, 0x01, (byte)(model >> 8), (byte)model, status, battery, chargeAndCase, 0x00, 0x00, 0x00];

    [Fact]
    public void ReadsBudsAndCaseWhenTheRightBudBroadcasts()
    {
        // Status high nibble 0x2 has bit 1 set: not flipped. Battery high nibble = right, low = left.
        var battery = AirPodsAdvertisement.TryParse(Broadcast(0x1420, 0x2B, 0x87, 0x54))!;
        Assert.Equal("AirPods Pro 2", battery.Model);
        Assert.Equal(70, battery.Left);
        Assert.Equal(80, battery.Right);
        Assert.Equal(40, battery.Case);
        Assert.False(battery.SingleUnit);
        // Charge nibble 0x5: bit 0 (left when not flipped) and bit 2 (case).
        Assert.True(battery.LeftCharging);
        Assert.False(battery.RightCharging);
        Assert.True(battery.CaseCharging);
        Assert.Equal("L 70% ⚡ · R 80% · Case 40% ⚡", AirPodsAdvertisement.Describe(battery));
    }

    [Fact]
    public void FlippedBroadcastSwapsTheBuds()
    {
        var battery = AirPodsAdvertisement.TryParse(Broadcast(0x0E20, 0x0B, 0x87, 0x0F))!;
        Assert.Equal("AirPods Pro", battery.Model);
        Assert.Equal(80, battery.Left);
        Assert.Equal(70, battery.Right);
        Assert.Null(battery.Case); // 0xF: the case isn't reporting.
    }

    [Fact]
    public void UnknownLevelsAndOtherMessagesAreIgnored()
    {
        Assert.Null(AirPodsAdvertisement.TryParse(Broadcast(0x1420, 0x2B, 0xFF, 0x0F))); // Nothing reporting.
        Assert.Null(AirPodsAdvertisement.TryParse([0x10, 0x05, 0x01, 0x18, 0x00, 0x00, 0x00, 0x00])); // Another Apple message type.
        Assert.Null(AirPodsAdvertisement.TryParse([0x07, 0x19, 0x01])); // Too short.
        var unknownModel = AirPodsAdvertisement.TryParse(Broadcast(0x9999, 0x2B, 0xA5, 0x0A))!;
        Assert.Equal("AirPods", unknownModel.Model);
        Assert.Equal(100, unknownModel.Right);
        Assert.Equal(100, unknownModel.Case);
    }

    [Fact]
    public void SingleUnitHeadsetsShowOneLevel()
    {
        var max = AirPodsAdvertisement.TryParse(Broadcast(0x0A20, 0x2B, 0xF6, 0x0F))!;
        Assert.True(max.SingleUnit);
        Assert.Equal(60, max.Headset);
        Assert.Null(max.Case);
        Assert.Equal("60%", AirPodsAdvertisement.Describe(max));
    }

    [Theory]
    [InlineData("AirPods Pro", true)]
    [InlineData("Krish's AirPods", true)]
    [InlineData("Beats Fit Pro", true)]
    [InlineData("WH-1000XM5", false)]
    [InlineData("", false)]
    public void PairedNamesMatchAppleHeadphones(string name, bool expected) =>
        Assert.Equal(expected, AirPodsAdvertisement.IsApplePairedName(name));
}

public class SoundDeviceModelTests
{
    internal static SoundEndpoint Endpoint(string id, string name, SoundFlow flow = SoundFlow.Output, bool active = true,
        bool bluetooth = false, string container = "", bool isDefault = false, bool communications = false, string device = "") =>
        new(id, name, device, flow, active ? SoundDeviceState.Active : SoundDeviceState.Unplugged, bluetooth, container, isDefault, communications);

    [Fact]
    public void BluetoothEndpointsGroupByPhysicalDevice()
    {
        var endpoints = new[]
        {
            Endpoint("a2dp", "Headphones (AirPods Pro)", bluetooth: true, container: "c1", device: "AirPods Pro"),
            Endpoint("hfp", "Headset (AirPods Pro Hands-Free)", bluetooth: true, container: "c1", active: false, device: "AirPods Pro"),
            Endpoint("mic", "Headset Microphone (AirPods Pro)", SoundFlow.Input, bluetooth: true, container: "c1", active: false),
            Endpoint("sony", "Headphones (WH-1000XM5)", bluetooth: true, container: "c2", active: false),
            Endpoint("speakers", "Speakers (Realtek)", isDefault: true),
        };
        var devices = SoundDeviceModel.GroupBluetooth(endpoints);
        Assert.Equal(2, devices.Count);
        Assert.Equal("AirPods Pro", devices[0].Name);
        Assert.True(devices[0].IsConnected);
        Assert.Equal(["a2dp", "hfp", "mic"], devices[0].EndpointIds);
        Assert.Equal("WH-1000XM5", devices[1].Name); // Name from the endpoint when the device name is missing.
        Assert.False(devices[1].IsConnected);
    }

    [Fact]
    public void NextOutputWrapsAroundActiveOutputsByName()
    {
        var endpoints = new[]
        {
            Endpoint("b", "Speakers", isDefault: true),
            Endpoint("a", "Headphones"),
            Endpoint("c", "TV", active: false),
            Endpoint("m", "Mic", SoundFlow.Input),
        };
        Assert.Equal("a", SoundDeviceModel.NextOutput(endpoints)!.Id); // Speakers is last by name: wrap to Headphones.
        Assert.Null(SoundDeviceModel.NextOutput([Endpoint("b", "Speakers", isDefault: true)]));
    }

    [Fact]
    public void MicMuteUnmutesOnlyWhenEveryMicIsMuted()
    {
        Assert.True(SoundDeviceModel.MicMuteTarget([false, true]));
        Assert.False(SoundDeviceModel.MicMuteTarget([true, true]));
        Assert.True(SoundDeviceModel.MicMuteTarget([]));
    }

    [Fact]
    public void SessionsMergePerProcessWithTheQuietestLevel()
    {
        var merged = SoundDeviceModel.MergeSessions(
        [
            new AudioAppSession(10, "Discord", 0.8f, false, false),
            new AudioAppSession(10, "Discord", 0.5f, true, false),
            new AudioAppSession(0, "System sounds", 1f, false, true),
            new AudioAppSession(20, "Chrome", 1f, true, false),
        ]);
        Assert.Equal(["System sounds", "Chrome", "Discord"], merged.Select(app => app.Name));
        var discord = merged.Single(app => app.ProcessId == 10);
        Assert.Equal(0.5f, discord.Volume);
        Assert.False(discord.Muted); // Not every stream is muted.
    }

    [Theory]
    [InlineData("Headphones (AirPods Pro)", "AirPods Pro")]
    [InlineData("Speakers", "Speakers")]
    [InlineData("", "Audio device")]
    public void StripRoleKeepsTheDeviceName(string name, string expected) => Assert.Equal(expected, SoundDeviceModel.StripRole(name));
}

public class SoundPriorityTests
{
    private static SoundEndpoint E(string id, SoundFlow flow = SoundFlow.Output, bool active = true, bool isDefault = false,
        bool bluetooth = false, bool communications = false) =>
        SoundDeviceModelTests.Endpoint(id, id, flow, active, bluetooth, "", isDefault, communications);

    private static PreferredSoundDevice P(string id, SoundFlow flow = SoundFlow.Output) => new() { Id = id, Name = id, Flow = flow };

    [Fact]
    public void HighestRankedConnectedDeviceWins()
    {
        var ranked = new[] { P("airpods"), P("headset"), P("speakers") };
        var endpoints = new[] { E("airpods", active: false), E("headset"), E("speakers", isDefault: true) };
        Assert.Equal("headset", SoundPriority.PreferredDefault(ranked, SoundFlow.Output, endpoints)!.Id);
        // Already the default: nothing to do.
        Assert.Null(SoundPriority.PreferredDefault(ranked, SoundFlow.Output, [E("headset", isDefault: true), E("speakers")]));
        // Unranked devices never move the default.
        Assert.Null(SoundPriority.PreferredDefault([], SoundFlow.Output, endpoints));
    }

    [Fact]
    public void OnlyConnectionsCountAsAChange()
    {
        var before = new[] { E("a", isDefault: true), E("b") };
        Assert.False(SoundPriority.ActiveSetChanged(before, [E("a"), E("b", isDefault: true)])); // A default move isn't a connection.
        Assert.True(SoundPriority.ActiveSetChanged(before, [E("a"), E("b"), E("c")]));
        Assert.True(SoundPriority.ActiveSetChanged(before, [E("a"), E("b", active: false)]));
    }

    [Fact]
    public void StereoLockMovesAppsOffTheHeadsetMic()
    {
        var endpoints = new[]
        {
            E("airpods", isDefault: true, bluetooth: true),
            E("airpods-mic", SoundFlow.Input, isDefault: true, bluetooth: true, communications: true),
            E("webcam", SoundFlow.Input),
            E("usb-mic", SoundFlow.Input),
        };
        Assert.Equal("usb-mic", SoundPriority.StereoMicrophone(endpoints, [P("usb-mic", SoundFlow.Input)])!.Id); // Ranked first.
        Assert.Equal("usb-mic", SoundPriority.StereoMicrophone(endpoints, [])!.Id); // Else by name ("usb-mic" < "webcam").
    }

    [Fact]
    public void StereoLockLeavesWiredSetupsAndHeadsetOnlyMicsAlone()
    {
        // Wired output: nothing to protect.
        Assert.Null(SoundPriority.StereoMicrophone([E("speakers", isDefault: true), E("airpods-mic", SoundFlow.Input, isDefault: true, bluetooth: true)], []));
        // The headset mic is the only mic: keep it (calls still need a mic).
        Assert.Null(SoundPriority.StereoMicrophone([E("airpods", isDefault: true, bluetooth: true), E("airpods-mic", SoundFlow.Input, isDefault: true, bluetooth: true)], []));
        // Apps already use a wired mic.
        Assert.Null(SoundPriority.StereoMicrophone([E("airpods", isDefault: true, bluetooth: true), E("usb-mic", SoundFlow.Input, isDefault: true, communications: true),
            E("airpods-mic", SoundFlow.Input, bluetooth: true)], []));
    }

    [Fact]
    public void RankingMovesWithinAFlowAndStaysBounded()
    {
        var list = new[] { P("o1"), P("i1", SoundFlow.Input), P("o2"), P("o3") }.ToList();
        var moved = SoundPriority.Move(list, "o2", -1);
        Assert.Equal(["o2", "i1", "o1", "o3"], moved.Select(device => device.Id)); // Swapped with o1, skipping the input.
        Assert.Equal(["o1", "i1", "o2", "o3"], SoundPriority.Move(list, "o1", -1).Select(device => device.Id)); // Already first.
        Assert.Equal(["o1", "i1", "o3"], SoundPriority.Remove(list, "o2").Select(device => device.Id));
        var added = SoundPriority.Add(list, E("o4"));
        Assert.Equal("o4", added[^1].Id);
        Assert.Equal(list.Count + 1, added.Count);
        Assert.Equal(list.Count, SoundPriority.Add(list, E("o1")).Count); // Already ranked.
        var many = Enumerable.Range(0, 20).Select(i => P("x" + i)).Append(P("x1")).Append(new PreferredSoundDevice { Id = " " });
        Assert.Equal(SoundPriority.MaximumPerFlow, SoundPriority.Clean(many).Count);
    }
}

public class GamingModeTrackerTests
{
    [Fact]
    public void EntersAtOnceAndLeavesAfterTwoMisses()
    {
        var tracker = new GamingModeTracker();
        Assert.True(tracker.Observe(gameInFront: true, flickInFront: false));
        Assert.True(tracker.IsActive);
        Assert.False(tracker.Observe(false, false)); // One miss: an alt-tab or loading screen.
        Assert.True(tracker.IsActive);
        Assert.False(tracker.Observe(true, false));  // Back in the game resets the count.
        Assert.False(tracker.Observe(false, false));
        Assert.True(tracker.Observe(false, false));  // Two misses in a row: leave.
        Assert.False(tracker.IsActive);
    }

    [Fact]
    public void BringingFlickForwardLeavesImmediately()
    {
        var tracker = new GamingModeTracker();
        tracker.Observe(true, false);
        Assert.True(tracker.Observe(false, flickInFront: true));
        Assert.False(tracker.IsActive);
        Assert.False(tracker.Reset());
    }

    [Fact]
    public void StatusExplainsEachState()
    {
        Assert.StartsWith("Off", GamingModeTracker.Status(false, false));
        Assert.StartsWith("Active", GamingModeTracker.Status(true, true));
        Assert.StartsWith("Waiting", GamingModeTracker.Status(true, false));
    }
}

public class FeatureSettingsTests
{
    [Fact]
    public void OlderFilesGetTheFeatureDefaults()
    {
        string folder = Path.Combine(Path.GetTempPath(), "flick-features-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var old = AppSettings.CreateDefault();
            string json = JsonSerializer.Serialize(old);
            using var document = JsonDocument.Parse(json);
            // Drop every Flick 1.2 property, as a 1.1 file would look.
            var trimmed = document.RootElement.EnumerateObject()
                .Where(property => property.Name is not (nameof(AppSettings.SoundModuleEnabled) or nameof(AppSettings.GamingModeEnabled)
                    or nameof(AppSettings.SoundQuickPanelFromTray) or nameof(AppSettings.ShowAirPodsBattery)
                    or nameof(AppSettings.MicMuteHotkey) or nameof(AppSettings.SwitchOutputHotkey)
                    or nameof(AppSettings.AutoSwitchToPreferredDevices) or nameof(AppSettings.PreferredSoundDevices)
                    or nameof(AppSettings.KeepBluetoothStereo)))
                .ToDictionary(property => property.Name, property => property.Value.Clone());
            string path = Path.Combine(folder, "settings.json");
            File.WriteAllText(path, JsonSerializer.Serialize(trimmed));
            var loaded = AppSettings.Load(path);
            Assert.False(loaded.SoundModuleEnabled); // Clipping-only until the user opts in.
            Assert.False(loaded.GamingModeEnabled); // Opt-in, like every module.
            Assert.True(loaded.SoundQuickPanelFromTray);
            Assert.True(loaded.ShowAirPodsBattery);
            Assert.True(loaded.AutoSwitchToPreferredDevices);
            Assert.True(loaded.KeepBluetoothStereo);
            Assert.Empty(loaded.PreferredSoundDevices);
            Assert.Equal("", loaded.MicMuteHotkey);
            Assert.False(loaded.RequiresExplicitSettingsSave); // Missing new fields are not a repair.
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void FeatureChangesHaveTheirOwnEffect()
    {
        var before = AppSettings.CreateDefault();
        var after = SettingsChangeRulesTests.Clone(before);
        after.SoundModuleEnabled = true;
        var effects = SettingsChangeRules.Diff(before, after);
        Assert.True(effects.HasFlag(SettingsEffects.Features));
        Assert.True(effects.HasFlag(SettingsEffects.Hotkeys)); // Sound shortcuts register or release.
        var gaming = SettingsChangeRulesTests.Clone(before);
        gaming.GamingModeEnabled = true;
        Assert.Equal(SettingsEffects.Features, SettingsChangeRules.Diff(before, gaming));
        var hotkey = SettingsChangeRulesTests.Clone(before);
        hotkey.MicMuteHotkey = "Ctrl+Alt+M";
        Assert.Equal(SettingsEffects.Hotkeys, SettingsChangeRules.Diff(before, hotkey));
        var ranked = SettingsChangeRulesTests.Clone(before);
        ranked.PreferredSoundDevices = [new PreferredSoundDevice { Id = "x", Name = "X", Flow = SoundFlow.Output }];
        Assert.Equal(SettingsEffects.Features, SettingsChangeRules.Diff(before, ranked));
    }
}
