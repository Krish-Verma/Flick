using System.Text.Json;
using LocalClip.Core.Ipc;
using LocalClip.Core.Models;

namespace LocalClip.Core.Tests;

public class PendingReplaySavesTests
{
    [Fact]
    public void AcceptedAcknowledgementRemainsPendingUntilMatchingTerminalEvent()
    {
        var saves = new PendingReplaySaves();
        saves.Begin("accepted-save");

        Assert.False(saves.Acknowledge("accepted-save", accepted: true));
        Assert.Equal(1, saves.Count);
        Assert.False(saves.Complete("another-save"));
        Assert.Equal(1, saves.Count);
        Assert.True(saves.Complete("accepted-save"));
        Assert.Equal(0, saves.Count);
    }

    [Fact]
    public void TerminalBeforeAcknowledgementCannotResurrectCompletedSave()
    {
        var saves = new PendingReplaySaves();
        saves.Begin("fast-save");
        Assert.True(saves.Complete("fast-save"));

        Assert.False(saves.Acknowledge("fast-save", accepted: true));
        Assert.Equal(0, saves.Count);
    }

    [Fact]
    public void RejectedRequestOnlySettlesItsOwnSave()
    {
        var saves = new PendingReplaySaves();
        saves.Begin("active-save");
        saves.Begin("busy-rejection");

        Assert.True(saves.Acknowledge("busy-rejection", accepted: false));
        Assert.Equal(1, saves.Count);
        Assert.True(saves.Complete("active-save"));
    }

    [Fact]
    public void OffOrFaultWithoutConfirmedExitDoesNotAbandonAcceptedSave()
    {
        var saves = new PendingReplaySaves();
        saves.Begin("unsettled-save");
        saves.Acknowledge("unsettled-save", accepted: true);

        Assert.Empty(saves.HostExited(confirmed: false));
        Assert.Equal(1, saves.Count);
        Assert.Equal(new[] { "unsettled-save" }, saves.HostExited(confirmed: true));
        Assert.Equal(0, saves.Count);
        Assert.Empty(saves.HostExited(confirmed: true));
    }

    [Fact]
    public void DuplicatePendingIdentityIsRejectedWithoutLosingTheOriginal()
    {
        var saves = new PendingReplaySaves();
        saves.Begin("same-save");
        Assert.Throws<InvalidOperationException>(() => saves.Begin("same-save"));
        Assert.Equal(1, saves.Count);
        Assert.True(saves.Complete("same-save"));
    }

    [Fact]
    public async Task SaveDoesNotLaunchAnIdleHelperOrInventAPendingOperation()
    {
        using var client = new CaptureHostClient(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe"));

        Assert.False(await client.SaveReplayAsync("idle-save"));
        Assert.False(client.IsRunning);
        Assert.False(client.HasPendingReplaySaves);
        Assert.Equal("Replay capture is no longer active.", client.LastSaveError);
    }

    private static CaptureHostMessageRouter Router(PendingReplaySaves saves, Action<string, JsonElement?>? dispatch, Action? changed = null) =>
        new(saves, dispatch ?? ((_, _) => { }), changed ?? (() => { }));

    [Fact]
    public async Task TimedOutSave_IsSettledByLateFailureResponse()
    {
        var saves = new PendingReplaySaves();
        int changed = 0;
        var dispatched = new List<string>();
        var router = Router(saves, (name, _) => dispatched.Add(name), () => changed++);
        saves.Begin("late-save");
        var reply = router.Register("req-1", "late-save");

        Assert.True(router.Expire("req-1", new TimeoutException("timed out")));
        await Assert.ThrowsAsync<TimeoutException>(() => reply);
        Assert.Equal(1, saves.Count);
        Assert.Equal(1, router.LateHandlerCount);

        router.RouteLine("{\"id\":\"req-1\",\"ok\":false,\"error\":\"A save request is already in progress\"}");

        Assert.Equal(0, saves.Count);
        Assert.Equal(1, changed);
        Assert.Equal(0, router.LateHandlerCount);

        // The caller only saw a timeout, so the helper's terminal event is still delivered.
        router.RouteLine("{\"event\":\"save_failed\",\"data\":{\"save_id\":\"late-save\",\"reason\":\"busy\"}}");
        Assert.Equal(new[] { "save_failed" }, dispatched);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void TimedOutSave_LateAcceptanceStaysPendingUntilTerminalEvent()
    {
        var saves = new PendingReplaySaves();
        var router = Router(saves, null);
        saves.Begin("slow-save");
        _ = router.Register("req-2", "slow-save");
        router.Expire("req-2", new TimeoutException());

        router.RouteLine("{\"id\":\"req-2\",\"ok\":true,\"result\":{\"save_id\":\"slow-save\"}}");
        Assert.Equal(1, saves.Count);

        router.RouteLine("{\"event\":\"replay_saved\",\"data\":{\"save_id\":\"slow-save\",\"path\":\"C:/x.mkv\"}}");
        Assert.Equal(0, saves.Count);
    }

    [Fact]
    public void ResponseBeforeTimeoutDoesNotRegisterLateHandler()
    {
        var saves = new PendingReplaySaves();
        var router = Router(saves, null);
        saves.Begin("prompt-save");
        var reply = router.Register("req-3", "prompt-save");
        router.RouteLine("{\"id\":\"req-3\",\"ok\":true}");

        Assert.True(reply.IsCompletedSuccessfully);
        Assert.False(router.Expire("req-3", new TimeoutException()));
        Assert.Equal(0, router.LateHandlerCount);
        Assert.Equal(1, saves.Count);
    }

    [Fact]
    public async Task AnsweredRejection_SettlesOnReadAndIsNotReportedTwice()
    {
        var saves = new PendingReplaySaves();
        var dispatched = new List<string>();
        var router = Router(saves, (name, data) => dispatched.Add(name + ":" + data?.GetProperty("save_id").GetString()));
        saves.Begin("busy-save");
        saves.Begin("other-save");
        var reply = router.Register("req-4", "busy-save");

        router.RouteLine("{\"id\":\"req-4\",\"ok\":false,\"error\":\"Replay buffer is not active\"}");
        Assert.False((await reply).Ok);
        Assert.Equal(1, saves.Count);

        router.RouteLine("{\"event\":\"save_failed\",\"data\":{\"save_id\":\"busy-save\",\"reason\":\"Replay buffer is not active\"}}");
        router.RouteLine("{\"event\":\"save_failed\",\"data\":{\"save_id\":\"other-save\",\"reason\":\"timed out\"}}");

        Assert.Equal(new[] { "save_failed:other-save" }, dispatched);
        Assert.Equal(0, saves.Count);
    }

    [Fact]
    public void HandlerException_StillCompletesPendingSave()
    {
        var saves = new PendingReplaySaves();
        int changed = 0;
        var router = Router(saves, (_, _) => throw new InvalidOperationException("subscriber failed"), () => changed++);
        saves.Begin("throwing-save");

        Assert.Throws<InvalidOperationException>(() =>
            router.RouteLine("{\"event\":\"replay_saved\",\"data\":{\"save_id\":\"throwing-save\",\"path\":\"C:/x.mkv\"}}"));

        Assert.Equal(0, saves.Count);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void SaveFailedEventSettlesOnlyItsOwnSave()
    {
        var saves = new PendingReplaySaves();
        var router = Router(saves, null);
        saves.Begin("rejected-save");
        saves.Begin("other-save");

        router.RouteLine("{\"event\":\"save_failed\",\"data\":{\"save_id\":\"rejected-save\",\"reason\":\"busy\"}}");

        Assert.Equal(1, saves.Count);
        Assert.True(saves.Complete("other-save"));
    }

    [Fact]
    public void FailAllAbortsRequestsAndDropsLateHandlers()
    {
        var router = Router(new PendingReplaySaves(), null);
        var live = router.Register("live");
        _ = router.Register("expired", "expired-save");
        router.Expire("expired", new TimeoutException());

        router.FailAll(new IOException("exited"));

        Assert.True(live.IsFaulted);
        Assert.Equal(0, router.LateHandlerCount);
    }

    [Fact]
    public void ReplaySavedInfoCarriesTargetAndTempFlag()
    {
        using var doc = JsonDocument.Parse("""
            {"save_id":"s1","path":"C:/r/Flick_s1.mkv","tracks":["Combined Mix","Game"],
             "target_exe":"game.exe","target_title":"Game Window","temp":true}
            """);
        var info = ReplaySavedInfo.FromEventData(doc.RootElement);

        Assert.Equal("s1", info.SaveId);
        Assert.Equal("C:/r/Flick_s1.mkv", info.FilePath);
        Assert.Equal(new[] { "Combined Mix", "Game" }, info.Tracks);
        Assert.Equal("game.exe", info.TargetExe);
        Assert.Equal("Game Window", info.TargetTitle);
        Assert.True(info.IsTemp);

        using var legacy = JsonDocument.Parse("""{"save_id":"s2","path":"C:/o/x.mkv"}""");
        var old = ReplaySavedInfo.FromEventData(legacy.RootElement);
        Assert.Equal("", old.TargetExe);
        Assert.False(old.IsTemp);
        Assert.Empty(old.Tracks);
    }

    [Fact]
    public void CreateStartParameters_SizesTheBufferFromTheReplayEstimate()
    {
        // Monitor identity and app audio sources are sent by main's CaptureStartOptions
        // and AudioCapturePolicy; this covers the automatic buffer size only.
        var settings = AppSettings.CreateDefault();
        var request = JsonSerializer.SerializeToElement(CaptureHostClient.CreateStartParameters(settings));

        Assert.False(request.TryGetProperty("monitor_id", out _));
        // 30 s at 15 Mbps estimates ~63 MiB; x1.25 is below the 256 MiB floor.
        Assert.Equal(256, request.GetProperty("buffer_mb").GetInt32());

        settings.ReplayDurationSeconds = 120;
        settings.VideoBitrateKbps = 20000;
        settings.EnableMicrophone = true;
        request = JsonSerializer.SerializeToElement(CaptureHostClient.CreateStartParameters(settings));
        long estimate = RecordingProfiles.EstimatedReplayBytes(120, 20000, true);
        Assert.Equal((int)Math.Ceiling(estimate / 1_048_576d * 1.25), request.GetProperty("buffer_mb").GetInt32());
        Assert.Equal(420, request.GetProperty("buffer_mb").GetInt32());

        settings.ReplayDurationSeconds = 300;
        settings.VideoBitrateKbps = 50000;
        request = JsonSerializer.SerializeToElement(CaptureHostClient.CreateStartParameters(settings));
        Assert.Equal(1024, request.GetProperty("buffer_mb").GetInt32());
    }

    [Fact]
    public void ResetSaveRoutesForgetsLateRepliesAndAnsweredRejectionsFromAnOldHelper()
    {
        var saves = new PendingReplaySaves();
        var dispatched = new List<string>();
        var router = Router(saves, (name, _) => dispatched.Add(name));
        saves.Begin("answered");
        _ = router.Register("req-a", "answered");
        router.RouteLine("{\"id\":\"req-a\",\"ok\":false,\"error\":\"busy\"}");
        _ = router.Register("req-b", "timed-out");
        router.Expire("req-b", new TimeoutException());

        router.ResetSaveRoutes();

        Assert.Equal(0, router.LateHandlerCount);
        // A new helper's save_failed for a reused (and again pending) id is no longer swallowed.
        saves.Begin("answered");
        router.RouteLine("{\"event\":\"save_failed\",\"data\":{\"save_id\":\"answered\",\"reason\":\"x\"}}");
        Assert.Equal(new[] { "save_failed" }, dispatched);
    }
}
