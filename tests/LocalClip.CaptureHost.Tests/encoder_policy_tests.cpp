#include "../../src/LocalClip.CaptureHost/encoder_policy.hpp"
#include "../../src/LocalClip.CaptureHost/diagnostic_policy.hpp"
#include <atomic>
#include <cmath>
#include <iostream>

using namespace flick::capture;

static void require(bool condition, const char *message) {
    if (!condition) throw std::runtime_error(message);
}

int main() {
    try {
        const auto silent = audio_routing(false, false);
        require(silent.tracks == std::vector<std::string>{"Silent Diagnostic Audio"} &&
                silent.system_mixers == 0 && silent.microphone_mixers == 0,
                "A no-audio diagnostic keeps one silent AAC mix without a capture source");
        const auto mic_only = audio_routing(false, true);
        require(mic_only.tracks == std::vector<std::string>{"Combined Mix", "Microphone"} &&
                mic_only.system_mixers == 0 && mic_only.microphone_mixers == 3,
                "Mic-only capture routes to the actual second mix rather than absent mix two");
        const auto normal = audio_routing(true, true);
        require(normal.tracks == std::vector<std::string>{"Combined Mix", "System Audio", "Microphone"} &&
                normal.system_mixers == 3 && normal.microphone_mixers == 5,
                "Existing normal three-track routing remains unchanged");
        require(expected_window_matches(23, "Test", "fixture.exe", 23, "Test", "fixture.exe") &&
                !expected_window_matches(23, "Test", "fixture.exe", 24, "Test", "fixture.exe") &&
                !expected_window_matches(23, "Test", "fixture.exe", 23, "Other", "fixture.exe") &&
                !expected_window_matches(23, "Test", "fixture.exe", 23, "Test", "other.exe") &&
                !expected_window_matches(0, "", "", 23, "Test", "fixture.exe"),
                "Consented window identity rejects reused handles and incomplete expectations");
        const std::vector<std::string> registered{"obs_x264", "hevc_nvenc", "h264_texture_amf", "obs_qsv11_v2", "obs_nvenc_h264_tex"};
        auto automatic = candidates("auto", true, registered);
        require(automatic.size() == 4, "Only registered known H264 encoders are eligible");
        require(std::string(automatic[0].id) == "obs_nvenc_h264_tex" && std::string(automatic[1].id) == "obs_qsv11_v2" &&
                std::string(automatic[2].id) == "h264_texture_amf" && automatic[3].software, "Hardware order precedes CPU");
        auto explicit_amd = candidates("h264_texture_amf", true, registered);
        require(explicit_amd.size() == 2 && std::string(explicit_amd[0].id) == "h264_texture_amf" && explicit_amd[1].software,
                "Explicit hardware must not silently switch vendors");
        require(candidates("auto", false, {"obs_x264"}).empty(), "Software opt-out is respected");
        require(candidates("obs_nvenc_h264_tex", true, {"obs_x264"}).size() == 1, "Missing requested hardware can use permitted CPU");
        require(candidates("auto", true, {"unknown", "hevc_nvenc"}).empty(), "Unknown or non-H264 registrations never enter policy");
        for (const auto &request : {std::string("not_an_encoder"), std::string("obs_x264")}) {
            bool rejected = false;
            try { (void)candidates(request, false, registered); } catch (const std::invalid_argument &) { rejected = true; }
            require(rejected, "Unknown IDs and forbidden explicit software must fail");
        }
        const auto &cpu = *find_encoder("obs_x264");
        for (const auto &requested : {Profile{3840, 2160, 120, 15000}, Profile{3440, 1440, 60, 12000},
                                     Profile{1080, 1920, 60, 9000}, Profile{640, 480, 15, 3000}}) {
            const auto actual = profile_for(cpu, requested);
            require(actual.width <= 1280 && actual.height <= 720 && actual.width % 2 == 0 && actual.height % 2 == 0,
                    "CPU dimensions are bounded even pixels");
            require(actual.width <= requested.width && actual.height <= requested.height && actual.fps <= 30 && actual.bitrate_kbps <= 6000,
                    "CPU must never upscale or exceed its budget");
            const auto hardware = profile_for(*find_encoder("obs_qsv11_v2"), requested);
            require(hardware.width == requested.width && hardware.height == requested.height && hardware.fps == requested.fps,
                    "Hardware profile remains the requested profile");
            const double aspect_error = std::abs(static_cast<double>(actual.width) / actual.height - static_cast<double>(requested.width) / requested.height);
            require(aspect_error < .01, "CPU geometry preserves aspect ratio within even-pixel rounding");
        }
        require(software_threads(0) == 1 && software_threads(1) == 1 && software_threads(4) == 2 && software_threads(128) == 2,
                "Software thread count is bounded even when CPU count is unavailable");
        bool invalid_profile = false;
        try { (void)profile_for(cpu, {1921, 1080, 30, 15000}); } catch (const std::invalid_argument &) { invalid_profile = true; }
        require(invalid_profile, "Invalid geometry is rejected before attempting OBS");

        require(select_monitor({"display-b", "display-a"}, "display-a", 0) == 1,
                "A supplied monitor identity wins over a stale enumeration index");
        for (const auto &request : {std::pair<std::string, int>{"missing-display", 0}, {"", -1}, {"", 2}}) {
            bool rejected = false;
            try { (void)select_monitor({"display-a", "display-b"}, request.first, request.second); }
            catch (const std::invalid_argument &) { rejected = true; }
            require(rejected, "Unavailable monitors must never select the first available display");
        }
        require(window_identity("Game: #3A — 日本語", "Class:#", "game.exe") ==
                    "Game#3A #223A — 日本語:Class#3A#22:game.exe", "OBS window identity escapes separators without corrupting Unicode or escape-like text");
        require(window_identity(std::string(4096, 'x'), "Class", "game.exe").size() > 4096,
                "Long window identities are dynamically sized");
        bool missing_identity = false;
        try { (void)window_identity("game", "Class", "unknown"); } catch (const std::invalid_argument &) { missing_identity = true; }
        require(missing_identity, "An inaccessible window executable cannot become an approximate target");
        for (const auto &limits : {std::pair<int, int>{0, 256}, {301, 256}, {30, 15}, {30, 2049}}) {
            bool rejected = false;
            try { validate_replay_limits(limits.first, limits.second); } catch (const std::invalid_argument &) { rejected = true; }
            require(rejected, "Replay duration and memory are bounded before engine initialization");
        }
        validate_replay_limits(1, 16); validate_replay_limits(300, 2048);

        SaveLifecycle save;
        require(!save.begin("../unsafe") && !save.begin("") && !save.begin(std::string(129, 'x')),
                "Invalid save identities are rejected before starting a mux");
        require(save.begin("first-id") && !save.begin("second-id") && !save.complete("second-id"),
                "An accepted save owns its ID through the terminal callback");
        require(save.fail_pending() == "first-id" && !save.pending() && !save.begin("second-id") && !save.complete("first-id"),
                "A timed out mux blocks new requests and rejects its late completion");
        require(save.fail_pending().empty(), "A timeout emits exactly one terminal failure");
        save.reset();
        require(save.begin("new-output") && save.complete("new-output") && !save.pending(),
                "Only a fresh output reset permits saving after timeout");

        ReplayHistory history;
        history.reset(300, 16, 30);
        history.observe({0, 0, 100, true, false});
        require(!history.snapshot().save_ready && history.snapshot().seconds == 0, "No keyframe means no decodable retained history");
        history.observe({33333, 33333, 100, true, true});
        require(!history.snapshot().save_ready, "A single keyframe is not a complete replay");
        history.observe({66666, 66666, 100, true, false});
        require(history.snapshot().save_ready && history.snapshot().seconds > 0, "Keyframe and following video make partial replay saveable");
        history.reset(300, 16, 30);
        for (int frame = 0; frame < 30 * 600; ++frame) {
            const auto stamp = static_cast<int64_t>(frame) * 1000000 / 30;
            history.observe({stamp, stamp, 100000, true, frame % 60 == 0});
            history.observe({stamp, stamp, 1000, false, false});
        }
        auto retained = history.snapshot();
        require(retained.save_ready && retained.seconds > 1 && retained.seconds < 10 && !retained.tracking_limited,
                "Ten minutes elapsed never becomes a claimed300s replay when a16MiB memory cap retains only a few GOPs");
        history.reset(4, 2048, 30);
        for (int frame = 0; frame < 30 * 30; ++frame) {
            const auto stamp = static_cast<int64_t>(frame) * 1000000 / 30;
            history.observe({stamp, stamp, 100, true, frame % 60 == 0});
        }
        require(history.snapshot().save_ready && history.snapshot().seconds <= 4.1,
                "Time-based whole-GOP trimming measures retained video rather than total encoded uptime");
        history.reset(300, 2048, 30);
        for (size_t n = 0; n <= ReplayHistory::maximum_packets; ++n)
            history.observe({static_cast<int64_t>(n), static_cast<int64_t>(n), 1, false, false});
        require(history.snapshot().packet_count < ReplayHistory::maximum_packets && history.snapshot().tracking_limited && !history.snapshot().save_ready,
                "Metadata exhaustion is bounded and cannot invent retained decodable video");
        history.reset(30, 16, 30);
        history.observe({0, 0, 17 * 1024 * 1024, true, true});
        require(history.snapshot().tracking_limited && history.snapshot().packet_count == 0,
                "A single oversized packet cannot cause a purge loop or unbounded observer memory");

        // Model encoder creation succeeding but real output start rejecting it:
        // the failed pipeline must be cleaned before the next encoder/profile.
        bool live = false;
        int attempts = 0, cleanups = 0;
        bool started = start_candidates(automatic, [&](const Encoder &encoder) {
            require(!live, "Previous pipeline must be released before retry");
            live = true; ++attempts;
            return encoder.software ? Attempt::started : Attempt::retryable_failure;
        }, [&] { require(live, "Cleanup follows a live failed attempt"); live = false; ++cleanups; });
        require(started && attempts == 4 && cleanups == 3 && live, "Output-start failure retries through CPU and retains success");
        live = false; attempts = cleanups = 0;
        require(!start_candidates(automatic, [&](const Encoder &) { ++attempts; return Attempt::fatal_failure; }, [&] { ++cleanups; }),
                "Source/audio/output configuration failure is fatal");
        require(attempts == 1 && cleanups == 1, "Fatal errors never retry other vendors");
        attempts = cleanups = 0;
        require(!start_candidates(automatic, [&](const Encoder &) { ++attempts; return Attempt::retryable_failure; }, [&] { ++cleanups; }),
                "Exhausted encoders report failure");
        require(attempts == 4 && cleanups == 4, "Every exhausted pipeline is released");
        bool propagated = false;
        try {
            (void)start_candidates(automatic, [](const Encoder &) -> Attempt { throw std::runtime_error("injected creation error"); }, [&] { ++cleanups; });
        } catch (const std::runtime_error &) { propagated = true; }
        require(propagated && cleanups == 5, "Exceptions clean the partial pipeline and propagate");
        // Audio meters: peaks are clamped to a JSON-safe floor and accumulate as a max.
        const float peaks[4] = {-INFINITY, -12.5f, NAN, -30.0f};
        require(channel_peak_db(peaks, 4) == -12.5f, "Channel peak is the loudest finite channel");
        const float absent_channels[2] = {-INFINITY, NAN};
        require(channel_peak_db(absent_channels, 2) == kSilentPeakDb, "Absent channels report the silent floor");
        require(clamp_peak_db(-250.0f) == kSilentPeakDb && clamp_peak_db(3.0f) == 0.0f, "Peaks stay within the reported range");
        std::atomic<float> slot{kSilentPeakDb};
        store_peak_max(slot, -40.0f); store_peak_max(slot, -50.0f);
        require(slot.load() == -40.0f, "Peak slot keeps the loudest value since the last read");
        // Silence: 120 s below -60 dB while armed, reported once each way.
        SilenceTracker tracker;
        require(tracker.evaluate(false, 0, 1000) == 0, "Unarmed sources never report silence");
        require(tracker.evaluate(true, 0, 10000) == 0, "The hold starts when the source is armed");
        require(tracker.evaluate(true, 0, 10000 + kSilenceHoldMs - 1) == 0, "Silence needs the full hold");
        require(tracker.evaluate(true, 0, 10000 + kSilenceHoldMs) == 1 && tracker.silent(), "Silence is reported after the hold");
        require(tracker.evaluate(true, 0, 10000 + kSilenceHoldMs + 5000) == 0, "Silence is reported once");
        require(tracker.evaluate(true, 140000, 141000) == -1 && !tracker.silent(), "Recovery is reported when the source is loud again");
        require(tracker.evaluate(true, 140000, 140000 + kSilenceHoldMs) == 1, "A new quiet stretch is reported again");
        require(tracker.evaluate(false, 140000, 400000) == -1, "Disarming clears a reported silence");
        require(tracker.evaluate(true, 140000, 401000) == 0, "Re-arming restarts the hold");
        require(tracker.evaluate(true, 140000, 401000 + kSilenceHoldMs) == 1, "The restarted hold uses the arm time");

        // Cold-start bootstrap profile matches the first planned encoder candidate.
        const Profile requested_1080p60{1920, 1080, 60, 15000};
        const auto auto_boot = bootstrap_profile("auto", true, requested_1080p60);
        require(auto_boot.width == 1920 && auto_boot.height == 1080 && auto_boot.fps == 60 && auto_boot.bitrate_kbps == 15000,
                "Auto cold-start bootstrap uses hardware profile instead of x264 720p30");
        const auto amd_boot = bootstrap_profile("h264_texture_amf", false, requested_1080p60);
        require(amd_boot.width == 1920 && amd_boot.height == 1080 && amd_boot.fps == 60,
                "Explicit hardware cold-start bootstrap preserves requested profile");
        const auto cpu_boot = bootstrap_profile("obs_x264", true, requested_1080p60);
        require(cpu_boot.width == 1280 && cpu_boot.height == 720 && cpu_boot.fps == 30 && cpu_boot.bitrate_kbps == 6000,
                "Explicit CPU cold-start bootstrap applies bounded x264 profile");
        for (const auto &bad_req : {std::string("not_an_encoder"), std::string("obs_x264")}) {
            bool rejected = false;
            try { (void)bootstrap_profile(bad_req, false, requested_1080p60); } catch (const std::invalid_argument &) { rejected = true; }
            require(rejected, "Invalid or disallowed encoder IDs fail bootstrap before OBS init");
        }

        // Capture readiness & hidden-save gating: empty black canvas frames never arm or permit saving,
        // hidden replays expire once genuine gameplay ages out, and restore requires a fresh rendered frame.
        constexpr uint64_t kRetainedMs = 30000;
        constexpr uint64_t kLastFrameMs = 100000;
        const auto black_visible = evaluate_capture_readiness(
            /*hidden=*/false, /*dims=*/true, /*usable=*/false, /*history=*/true,
            kLastFrameMs, /*last_frame_ms=*/0, kRetainedMs);
        require(!black_visible.source_ready && !black_visible.has_retained_video && !black_visible.save_ready &&
                black_visible.next_state == ReadinessState::Buffering && !black_visible.is_armed,
                "Non-zero OBS canvas without a usable captured frame must stay Buffering");
        require(!can_save_replay(/*hidden=*/false, /*dims=*/true, /*usable=*/false, /*history=*/true,
                                 kLastFrameMs, /*last_frame_ms=*/0, kRetainedMs),
                "Visible capture without a usable captured frame refuses save");

        const auto black_hidden = evaluate_capture_readiness(
            /*hidden=*/true, /*dims=*/false, /*usable=*/false, /*history=*/true,
            kLastFrameMs, /*last_frame_ms=*/0, kRetainedMs);
        require(!black_hidden.source_ready && !black_hidden.has_retained_video && !black_hidden.save_ready &&
                black_hidden.next_state == ReadinessState::Paused && !black_hidden.is_armed,
                "Hidden capture before any usable frame transitions to Paused without reporting buffered video");
        require(!can_save_replay(/*hidden=*/true, /*dims=*/false, /*usable=*/false, /*history=*/true,
                                 kLastFrameMs, /*last_frame_ms=*/0, kRetainedMs),
                "Hidden capture without prior usable gameplay refuses black-frame save");

        const auto live_armed = evaluate_capture_readiness(
            /*hidden=*/false, /*dims=*/true, /*usable=*/true, /*history=*/true,
            kLastFrameMs, kLastFrameMs, kRetainedMs);
        require(live_armed.source_ready && live_armed.has_retained_video && live_armed.save_ready &&
                live_armed.next_state == ReadinessState::Armed && live_armed.is_armed,
                "Visible capture with usable video and retained history arms");
        require(can_save_replay(/*hidden=*/false, /*dims=*/true, /*usable=*/true, /*history=*/true,
                                kLastFrameMs, kLastFrameMs, kRetainedMs),
                "Armed visible capture permits saving");

        require(has_retained_genuine_gameplay(true, true, kLastFrameMs, kLastFrameMs, kRetainedMs),
                "Zero elapsed hidden time retains genuine gameplay");
        require(has_retained_genuine_gameplay(true, true, kLastFrameMs + kRetainedMs - 1, kLastFrameMs, kRetainedMs),
                "Hidden replay stays saveable while elapsed hide time is strictly below retained window duration");
        require(!has_retained_genuine_gameplay(true, true, kLastFrameMs + kRetainedMs, kLastFrameMs, kRetainedMs),
                "Hidden replay expires when elapsed hide time equals retained window duration");
        require(!has_retained_genuine_gameplay(true, true, kLastFrameMs + kRetainedMs + 5000, kLastFrameMs, kRetainedMs),
                "Hidden replay expires when elapsed hide time exceeds retained window duration");
        require(!has_retained_genuine_gameplay(true, true, kLastFrameMs - 1, kLastFrameMs, kRetainedMs),
                "Clock going backwards while hidden fails closed");
        require(!has_retained_genuine_gameplay(true, true, kLastFrameMs, 0, kRetainedMs) &&
                !has_retained_genuine_gameplay(true, true, kLastFrameMs, kLastFrameMs, 0) &&
                !has_retained_genuine_gameplay(false, false, kLastFrameMs, kLastFrameMs, kRetainedMs),
                "Missing frame timestamp, zero retention window, or unusable video fails closed");

        const auto alt_tab_paused = evaluate_capture_readiness(
            /*hidden=*/true, /*dims=*/false, /*usable=*/true, /*history=*/true,
            kLastFrameMs + kRetainedMs - 1, kLastFrameMs, kRetainedMs);
        require(!alt_tab_paused.source_ready && alt_tab_paused.has_retained_video && alt_tab_paused.save_ready &&
                alt_tab_paused.next_state == ReadinessState::Paused && !alt_tab_paused.is_armed,
                "Alt-Tabbed capture transitions to Paused while retaining genuine gameplay inside the buffer window");
        require(can_save_replay(/*hidden=*/true, /*dims=*/false, /*usable=*/true, /*history=*/true,
                                kLastFrameMs + kRetainedMs - 1, kLastFrameMs, kRetainedMs),
                "Alt-Tabbed capture permits saving genuine retained gameplay before expiry");
        require(!can_save_replay(/*hidden=*/true, /*dims=*/false, /*usable=*/true, /*history=*/true,
                                 kLastFrameMs + kRetainedMs, kLastFrameMs, kRetainedMs),
                "Alt-Tabbed capture refuses saving once elapsed hide time reaches retained window duration");
        const auto alt_tab_expired = evaluate_capture_readiness(
            /*hidden=*/true, /*dims=*/false, /*usable=*/true, /*history=*/true,
            kLastFrameMs + kRetainedMs, kLastFrameMs, kRetainedMs);
        require(!alt_tab_expired.source_ready && !alt_tab_expired.has_retained_video && !alt_tab_expired.save_ready &&
                alt_tab_expired.next_state == ReadinessState::Paused && !alt_tab_expired.is_armed,
                "Expired hidden replay reports save_ready=false and zero retained video while remaining Paused");
        require(!can_save_replay(/*hidden=*/true, /*dims=*/false, /*usable=*/true, /*history=*/false,
                                 kLastFrameMs + 1000, kLastFrameMs, kRetainedMs),
                "Alt-Tabbed capture without ready replay history refuses save");

        require(!can_exit_paused_after_restore(/*visible=*/false, 11, 10, 1920, 1080) &&
                !can_exit_paused_after_restore(/*visible=*/true, 10, 10, 1920, 1080) &&
                !can_exit_paused_after_restore(/*visible=*/true, 9, 10, 1920, 1080) &&
                !can_exit_paused_after_restore(/*visible=*/true, 11, 10, 0, 1080) &&
                !can_exit_paused_after_restore(/*visible=*/true, 11, 10, 1920, 0) &&
                can_exit_paused_after_restore(/*visible=*/true, 11, 10, 1920, 1080),
                "Exiting Paused after restore requires visibility, non-zero dimensions, and a newer rendered frame generation");

        const auto awaiting_fresh_restore = evaluate_capture_readiness(
            /*hidden=*/false, /*dims=*/true, /*usable=*/true, /*history=*/true,
            kLastFrameMs + 5000, kLastFrameMs, kRetainedMs, /*awaiting_restore_frame=*/true);
        require(!awaiting_fresh_restore.source_ready && awaiting_fresh_restore.has_retained_video && awaiting_fresh_restore.save_ready &&
                awaiting_fresh_restore.next_state == ReadinessState::Paused && !awaiting_fresh_restore.is_armed,
                "Restored visible window stays Paused until a fresh post-restore frame renders");
        const auto awaiting_expired_restore = evaluate_capture_readiness(
            /*hidden=*/false, /*dims=*/true, /*usable=*/true, /*history=*/true,
            kLastFrameMs + kRetainedMs, kLastFrameMs, kRetainedMs, /*awaiting_restore_frame=*/true);
        require(!awaiting_expired_restore.source_ready && !awaiting_expired_restore.has_retained_video && !awaiting_expired_restore.save_ready &&
                awaiting_expired_restore.next_state == ReadinessState::Paused && !awaiting_expired_restore.is_armed,
                "Restored visible window with expired buffer refuses save while awaiting a fresh frame");
        require(!can_save_replay(/*hidden=*/false, /*dims=*/true, /*usable=*/true, /*history=*/true,
                                 kLastFrameMs + kRetainedMs, kLastFrameMs, kRetainedMs, /*awaiting_restore_frame=*/true),
                "can_save_replay rejects an expired restore before a fresh frame renders");

        const auto restored_zero = evaluate_capture_readiness(
            /*hidden=*/false, /*dims=*/false, /*usable=*/true, /*history=*/true,
            kLastFrameMs + 5000, kLastFrameMs, kRetainedMs);
        require(!restored_zero.source_ready && !restored_zero.save_ready &&
                restored_zero.next_state == ReadinessState::Buffering && !restored_zero.is_armed,
                "Visible window with 0x0 live dimensions stays Buffering until replacement frames arrive");
        require(!can_save_replay(/*hidden=*/false, /*dims=*/false, /*usable=*/true, /*history=*/true,
                                 kLastFrameMs + 5000, kLastFrameMs, kRetainedMs),
                "Visible window with 0x0 dimensions refuses save");

        // Readiness parity: expired hidden gameplay with nonzero dimensions must report
        // save_ready=false from BOTH evaluate_capture_readiness and can_save_replay, and
        // the two functions must agree across the entire input matrix.
        const auto expired_hidden_nonzero = evaluate_capture_readiness(
            /*hidden=*/true, /*dims=*/true, /*usable=*/true, /*history=*/true,
            kLastFrameMs + kRetainedMs, kLastFrameMs, kRetainedMs);
        const bool expired_hidden_nonzero_save = can_save_replay(
            /*hidden=*/true, /*dims=*/true, /*usable=*/true, /*history=*/true,
            kLastFrameMs + kRetainedMs, kLastFrameMs, kRetainedMs);
        require(!expired_hidden_nonzero.source_ready && !expired_hidden_nonzero.has_retained_video &&
                !expired_hidden_nonzero.save_ready && !expired_hidden_nonzero_save &&
                expired_hidden_nonzero.next_state == ReadinessState::Paused && !expired_hidden_nonzero.is_armed,
                "Expired hidden gameplay with nonzero dimensions refuses save in both readiness evaluators");
        for (bool hidden : {false, true}) {
            for (bool dims : {false, true}) {
                for (bool usable : {false, true}) {
                    for (bool hist : {false, true}) {
                        for (bool awaiting : {false, true}) {
                            for (uint64_t last_ms : {uint64_t{0}, kLastFrameMs}) {
                                for (uint64_t now_ms : {kLastFrameMs - 1, kLastFrameMs, kLastFrameMs + kRetainedMs - 1, kLastFrameMs + kRetainedMs}) {
                                    const auto r = evaluate_capture_readiness(hidden, dims, usable, hist, now_ms, last_ms, kRetainedMs, awaiting);
                                    const bool c = can_save_replay(hidden, dims, usable, hist, now_ms, last_ms, kRetainedMs, awaiting);
                                    require(r.save_ready == c, "evaluate_capture_readiness.save_ready must always match can_save_replay");
                                    if (hidden || awaiting) {
                                        require(!r.source_ready, "Paused capture must never report source_ready=true");
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        // Simulated ExactWindowSource frame generation & pause-invalidation lifecycle:
        // no-op redraws never fabricate a fresh restore frame, while pause invalidation
        // releases the old capture so the new capture's first frame permits exiting Paused.
        struct SimulatedWindowSource {
            bool has_capture = true;
            bool attempted = true;
            bool reinit_required = false;
            bool terminal = false;
            bool init_failed = false;
            bool ever_captured = false;
            bool capture_produced_frame = false;
            bool has_usable_video_frame = false;
            int reinit_failures = 0;
            uint64_t last_usable_frame_ms = 0;
            uint64_t usable_frame_generation = 0;
            uint32_t width = 0;
            uint32_t height = 0;
            uint32_t last_rendered_width = 0;
            uint32_t last_rendered_height = 0;
            void release_capture() {
                width = 0;
                height = 0;
                last_rendered_width = 0;
                last_rendered_height = 0;
                capture_produced_frame = false;
                has_capture = false;
            }
            void retire() {
                terminal = true;
                has_usable_video_frame = false;
                last_usable_frame_ms = 0;
                capture_produced_frame = false;
                width = 0;
                height = 0;
                last_rendered_width = 0;
                last_rendered_height = 0;
                has_capture = false;
            }
            void fail_init() {
                has_capture = false;
                width = 0;
                height = 0;
                if (!ever_captured) {
                    has_usable_video_frame = false;
                    last_usable_frame_ms = 0;
                    init_failed = true;
                    retire();
                    return;
                }
                if (++reinit_failures >= 15) {
                    retire();
                    return;
                }
                attempted = false;
            }
            void tick(bool active, uint32_t w, uint32_t h) {
                if (terminal) return;
                if (reinit_required) {
                    reinit_required = false;
                    release_capture();
                    attempted = false;
                    reinit_failures = 0;
                    return;
                }
                if (has_capture && active && w > 0 && h > 0) {
                    width = w;
                    height = h;
                } else {
                    width = 0;
                    height = 0;
                    if (!ever_captured && !capture_produced_frame) {
                        has_usable_video_frame = false;
                        last_usable_frame_ms = 0;
                    }
                }
            }
            void render(uint32_t w, uint32_t h, uint64_t now_ms) {
                if (terminal) return;
                if (reinit_required) {
                    reinit_required = false;
                    release_capture();
                    attempted = false;
                    reinit_failures = 0;
                    return;
                }
                if (!has_capture) return;
                const uint32_t prev_rendered_w = last_rendered_width;
                const uint32_t prev_rendered_h = last_rendered_height;
                const bool was_produced = capture_produced_frame;
                if (w > 0 && h > 0) {
                    ever_captured = true;
                    capture_produced_frame = true;
                    width = w;
                    height = h;
                    last_rendered_width = w;
                    last_rendered_height = h;
                    last_usable_frame_ms = now_ms;
                    if (should_advance_frame_generation(was_produced, prev_rendered_w, prev_rendered_h, w, h)) {
                        ++usable_frame_generation;
                    }
                    has_usable_video_frame = true;
                } else {
                    width = 0;
                    height = 0;
                    if (!ever_captured && !capture_produced_frame) {
                        has_usable_video_frame = false;
                        last_usable_frame_ms = 0;
                    }
                }
            }
        };
        SimulatedWindowSource sim;
        // Initial !ever_captured zero dimensions and inactive capture keep save_ready=false.
        sim.tick(true, 0, 0);
        sim.render(0, 0, 500);
        sim.tick(false, 0, 0);
        require(!sim.ever_captured && !sim.has_usable_video_frame && sim.last_usable_frame_ms == 0 &&
                !can_save_replay(/*hidden=*/false, sim.width > 0 && sim.height > 0, sim.has_usable_video_frame,
                                 /*history=*/true, 500, sim.last_usable_frame_ms, kRetainedMs,
                                 /*awaiting_restore_frame=*/true),
                "Initial capture with zero or inactive dimensions before ever_captured stays save_ready=false");
        SimulatedWindowSource init_fail_sim;
        init_fail_sim.fail_init();
        require(init_fail_sim.init_failed && init_fail_sim.terminal &&
                !init_fail_sim.has_usable_video_frame && init_fail_sim.last_usable_frame_ms == 0 &&
                !can_save_replay(/*hidden=*/true, false, init_fail_sim.has_usable_video_frame,
                                 /*history=*/true, 500, init_fail_sim.last_usable_frame_ms, kRetainedMs),
                "Initial capture init failure sets init_failed/terminal and keeps save_ready=false");

        sim.render(1920, 1080, 1000);
        require(sim.ever_captured && sim.capture_produced_frame && sim.usable_frame_generation == 1 &&
                sim.last_usable_frame_ms == 1000 && sim.has_usable_video_frame &&
                sim.last_rendered_width == 1920 && sim.last_rendered_height == 1080,
                "Initial capture delivering its first frame advances usable_frame_generation");
        const uint64_t hidden_gen = sim.usable_frame_generation;
        // No-op redraw without pause invalidation / fresh capture acquisition.
        sim.render(1920, 1080, 1500);
        require(sim.usable_frame_generation == hidden_gen && sim.last_usable_frame_ms == 1500 &&
                !can_exit_paused_after_restore(/*visible=*/true, sim.usable_frame_generation, hidden_gen, sim.width, sim.height),
                "No-op redraw does not increment usable_frame_generation or allow exiting Paused");
        // Pause invalidation releases the old capture while retaining buffer expiry state.
        sim.reinit_required = true;
        sim.render(1920, 1080, 2000);
        require(!sim.has_capture && !sim.attempted && !sim.capture_produced_frame &&
                sim.width == 0 && sim.height == 0 &&
                sim.last_rendered_width == 0 && sim.last_rendered_height == 0 &&
                sim.ever_captured && sim.has_usable_video_frame && sim.last_usable_frame_ms == 1500 &&
                sim.usable_frame_generation == hidden_gen &&
                !can_exit_paused_after_restore(/*visible=*/true, sim.usable_frame_generation, hidden_gen, sim.width, sim.height),
                "Pause invalidation releases old capture while preserving retained-frame expiry metadata");
        // Transient re-init failure after ever_captured preserves unexpired replay history.
        sim.fail_init();
        require(!sim.terminal && !sim.init_failed && !sim.attempted && sim.reinit_failures == 1 &&
                sim.has_usable_video_frame && sim.last_usable_frame_ms == 1500 &&
                can_save_replay(/*hidden=*/false, sim.width > 0 && sim.height > 0, sim.has_usable_video_frame,
                                /*history=*/true, 1500 + kRetainedMs - 1, sim.last_usable_frame_ms, kRetainedMs,
                                /*awaiting_restore_frame=*/true),
                "Transient re-init failure after ever_captured preserves unexpired replay history and save_ready=true");
        // Freshly re-initialized capture reporting 0x0 or inactive status preserves unexpired history.
        sim.has_capture = true;
        sim.attempted = true;
        sim.reinit_failures = 0;
        sim.tick(true, 0, 0);
        sim.render(0, 0, 2100);
        sim.tick(false, 0, 0);
        require(sim.width == 0 && sim.height == 0 && sim.has_usable_video_frame &&
                sim.last_usable_frame_ms == 1500 &&
                can_save_replay(/*hidden=*/false, sim.width > 0 && sim.height > 0, sim.has_usable_video_frame,
                                /*history=*/true, 1500 + kRetainedMs - 1, sim.last_usable_frame_ms, kRetainedMs,
                                /*awaiting_restore_frame=*/true) &&
                !can_save_replay(/*hidden=*/false, sim.width > 0 && sim.height > 0, sim.has_usable_video_frame,
                                 /*history=*/true, 1500 + kRetainedMs, sim.last_usable_frame_ms, kRetainedMs,
                                 /*awaiting_restore_frame=*/true),
                "Post-restore 0x0 and inactive capture preserves unexpired replay history until 30s expiry");
        // Re-initialized capture ticks dimensions before first frame renders.
        sim.tick(true, 1920, 1080);
        require(sim.width == 1920 && sim.height == 1080 &&
                sim.last_rendered_width == 0 && sim.last_rendered_height == 0 &&
                !can_exit_paused_after_restore(/*visible=*/true, sim.usable_frame_generation, hidden_gen, sim.width, sim.height),
                "Re-initialized capture dimensions alone do not allow exiting Paused before first frame renders");
        // First real frame from the newly initialized capture advances generation and permits exit.
        sim.render(1920, 1080, 2500);
        require(sim.capture_produced_frame && sim.usable_frame_generation == hidden_gen + 1 &&
                sim.last_rendered_width == 1920 && sim.last_rendered_height == 1080 &&
                can_exit_paused_after_restore(/*visible=*/true, sim.usable_frame_generation, hidden_gen, sim.width, sim.height),
                "First frame from newly initialized capture increments usable_frame_generation and permits exiting Paused");
        // Subsequent same-size redraw stays steady; resize advances generation even if tick updates width/height first; zero dims do not.
        sim.render(1920, 1080, 2600);
        require(sim.usable_frame_generation == hidden_gen + 1,
                "Redraw after restore at unchanged dimensions does not increment usable_frame_generation");
        require(!should_advance_frame_generation(false, 0, 0, 0, 1080) &&
                !should_advance_frame_generation(false, 0, 0, 1920, 0),
                "Zero-dimension frames never advance usable_frame_generation");
        sim.tick(true, 1280, 720);
        require(sim.width == 1280 && sim.height == 720 &&
                sim.last_rendered_width == 1920 && sim.last_rendered_height == 1080 &&
                sim.usable_frame_generation == hidden_gen + 1,
                "Tick updates published dimensions without overwriting last_rendered dimensions or advancing generation");
        sim.render(1280, 720, 2700);
        require(sim.usable_frame_generation == hidden_gen + 2 &&
                sim.last_rendered_width == 1280 && sim.last_rendered_height == 720,
                "Render after tick-before-render 1920x1080->1280x720 resize still advances usable_frame_generation");
        sim.render(1280, 720, 2750);
        require(sim.usable_frame_generation == hidden_gen + 2,
                "Same-size redraw after resize does not increment usable_frame_generation");
        // Terminal window exit clears retained usability metadata and rendered dimensions.
        sim.retire();
        require(sim.terminal && !sim.has_usable_video_frame && sim.last_usable_frame_ms == 0 &&
                sim.width == 0 && sim.height == 0 &&
                sim.last_rendered_width == 0 && sim.last_rendered_height == 0 &&
                !can_save_replay(/*hidden=*/true, false, sim.has_usable_video_frame,
                                 /*history=*/true, 2800, sim.last_usable_frame_ms, kRetainedMs),
                "Terminal window exit clears retained usability metadata, rendered dimensions, and save_ready");
        // Exhausting transient re-init failures retires terminally and clears usability metadata.
        SimulatedWindowSource retry_exhaust_sim;
        retry_exhaust_sim.render(1920, 1080, 1000);
        retry_exhaust_sim.release_capture();
        for (int i = 0; i < 14; ++i) {
            retry_exhaust_sim.fail_init();
            require(!retry_exhaust_sim.terminal && retry_exhaust_sim.has_usable_video_frame &&
                    retry_exhaust_sim.last_usable_frame_ms == 1000,
                    "Transient re-init failures before retry limit keep replay metadata intact");
        }
        retry_exhaust_sim.fail_init();
        require(retry_exhaust_sim.terminal && !retry_exhaust_sim.has_usable_video_frame &&
                retry_exhaust_sim.last_usable_frame_ms == 0,
                "Fifteenth consecutive re-init failure retires terminally and clears replay metadata");

        // Re-hide while already Paused (Hide #1 -> brief Restore #1 -> Hide #2) refreshes
        // hidden_frame_generation and invalidates capture; capture_produced_frame=false
        // also blocks arming on Restore #2 tick-before-render even without a Hide #2 poll.
        require(should_refresh_pause_invalidation(false, true, true, 1, 0) &&
                should_refresh_pause_invalidation(false, true, false, 1, 0) &&
                !should_refresh_pause_invalidation(true, true, true, 1, 1) &&
                should_refresh_pause_invalidation(true, true, true, 2, 1) &&
                !should_refresh_pause_invalidation(true, true, false, 2, 1) &&
                !should_refresh_pause_invalidation(true, false, false, 2, 1),
                "should_refresh_pause_invalidation handles initial pause, steady pause, re-hide, and exit");

        // Probe 3: Hide #2 after unobserved brief Restore #1 (35s expired, tick-before-render).
        SimulatedWindowSource rehide_sim;
        rehide_sim.render(1920, 1080, 1000);
        uint64_t rehide_hidden_gen = rehide_sim.usable_frame_generation; // 1 (Hide #1)
        rehide_sim.reinit_required = true;
        rehide_sim.render(1920, 1080, 1100); // release old capture
        // Brief Restore #1 renders a frame (gen 1 -> 2), then Hide #2 happens before status exits Paused.
        rehide_sim.has_capture = true;
        rehide_sim.attempted = true;
        rehide_sim.render(1920, 1080, 1500);
        require(rehide_sim.usable_frame_generation == 2 && rehide_sim.capture_produced_frame,
                "Brief Restore #1 advances generation to 2");
        // Hide #2 poll while already Paused must refresh hidden_gen to 2 and trigger invalidate_for_pause.
        const bool refresh_on_hide2 = should_refresh_pause_invalidation(
            /*was_paused=*/true, /*next_paused=*/true, /*hidden=*/true,
            rehide_sim.usable_frame_generation, rehide_hidden_gen);
        require(refresh_on_hide2, "Re-hide while already Paused with newer frame triggers pause refresh");
        rehide_hidden_gen = rehide_sim.usable_frame_generation; // 2
        rehide_sim.reinit_required = true;
        // Probe 4: visible no-op redraw right after invalidation releases pre-hide capture without extending timestamp.
        rehide_sim.render(1920, 1080, 1600);
        require(!rehide_sim.has_capture && !rehide_sim.capture_produced_frame &&
                rehide_sim.last_usable_frame_ms == 1500,
                "Re-hide invalidation releases pre-hide capture without extending last_usable_frame_ms");
        // Restore #2 ticks 1920x1080 after 35s expiry before first frame renders.
        rehide_sim.has_capture = true;
        rehide_sim.attempted = true;
        rehide_sim.tick(true, 1920, 1080);
        const bool awaiting_with_poll = !can_exit_paused_after_restore(
            true, rehide_sim.usable_frame_generation, rehide_hidden_gen,
            rehide_sim.width, rehide_sim.height, rehide_sim.capture_produced_frame);
        const bool awaiting_without_poll = !can_exit_paused_after_restore(
            true, rehide_sim.usable_frame_generation, /*stale_hidden_gen=*/1,
            rehide_sim.width, rehide_sim.height, rehide_sim.capture_produced_frame);
        require(awaiting_with_poll && awaiting_without_poll,
                "Restore #2 tick-before-render stays awaiting restore frame both with and without Hide #2 poll");
        const auto expired_restore = evaluate_capture_readiness(
            /*hidden=*/false, /*has_dims=*/true, rehide_sim.has_usable_video_frame, /*history=*/true,
            1500 + 35000, rehide_sim.last_usable_frame_ms, kRetainedMs, awaiting_without_poll);
        require(expired_restore.next_state == ReadinessState::Paused &&
                !expired_restore.is_armed && !expired_restore.save_ready,
                "Expired buffer stays Paused with save_ready=false on Restore #2 tick-before-render");
        // Once Restore #2 renders a real frame, generation advances and capture exits Paused cleanly.
        rehide_sim.render(1920, 1080, 1500 + 35100);
        require(rehide_sim.capture_produced_frame && rehide_sim.usable_frame_generation == 3 &&
                can_exit_paused_after_restore(
                    true, rehide_sim.usable_frame_generation, rehide_hidden_gen,
                    rehide_sim.width, rehide_sim.height, rehide_sim.capture_produced_frame),
                "First real frame after Restore #2 advances generation and allows exiting Paused");

        // ReplayHistory::has_ready_history mirrors snapshot().save_ready.
        history.reset(30, 16, 30);
        require(!history.has_ready_history(), "Fresh replay history is not ready");
        history.observe({0, 0, 100, true, true});
        history.observe({33333, 33333, 100, true, false});
        require(history.has_ready_history(), "Keyframe + subsequent frame marks replay history ready");

        // FileIdentity verification rejects swapped volume serial, NTFS file index, and empty identity.
        const FileIdentity orig{0x12345678u, 0x00000001u, 0x0000ABCDu, 0u, 4096u};
        const FileIdentity same_resized{0x12345678u, 0x00000001u, 0x0000ABCDu, 0u, 8192u};
        const FileIdentity swapped_index{0x12345678u, 0x00000001u, 0x0000ABCEu, 0u, 4096u};
        const FileIdentity swapped_vol{0x87654321u, 0x00000001u, 0x0000ABCDu, 0u, 4096u};
        const FileIdentity empty_file{0x12345678u, 0x00000001u, 0x0000ABCDu, 0u, 0u};
        const FileIdentity empty_identity{};
        const FileIdentity zero_identity_sized{0u, 0u, 0u, 0u, 4096u};
        require(orig.has_identity() && orig.non_empty() && !empty_file.non_empty(),
                "FileIdentity distinguishes populated identity and non-empty files");
        require(!empty_identity.has_identity() && !empty_identity.same_file(empty_identity) &&
                !empty_identity.same_file(orig) && !zero_identity_sized.same_file(zero_identity_sized),
                "FileIdentity rejects empty or zeroed volume/index identity");
        require(orig.same_file(same_resized) && !orig.same_file(swapped_index) && !orig.same_file(swapped_vol),
                "FileIdentity matches only identical volume serial and file index");

        std::cout << "PASS: encoder policy, target identity, replay retention, save ownership, retry lifecycle and audio meters\n";
        return 0;
    } catch (const std::exception &error) {
        std::cerr << "FAIL: " << error.what() << '\n';
        return 1;
    }
}
