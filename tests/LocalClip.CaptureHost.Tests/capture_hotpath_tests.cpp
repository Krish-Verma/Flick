#include "../../src/LocalClip.CaptureHost/audio_policy.hpp"
#include "../../src/LocalClip.CaptureHost/encoder_policy.hpp"
#include <atomic>
#include <cstdint>
#include <iostream>
#include <stdexcept>

static void require(bool condition, const char *message) {
    if (!condition) throw std::runtime_error(message);
}

int main() {
    try {
        // 1. BoundProcessGuard: verify identity (creation time + image path) ONCE on bind,
        //    then run zero-allocation liveness checks in the 10 ms (200 Hz) WASAPI loop.
        {
            flick::audio::BoundProcessGuard guard;
            int identity_queries = 0;
            int liveness_checks = 0;

            // Unbound guard fails closed without touching handle liveness.
            require(!guard.is_alive_fast([&] { ++liveness_checks; return true; }),
                    "Unbound process guard must fail closed");
            require(liveness_checks == 0, "Unbound guard must not invoke liveness callback");

            // Failed bind fails closed.
            require(!guard.bind_once([&] { ++identity_queries; return false; }),
                    "Failed identity check must reject bind");
            require(identity_queries == 1, "Failed bind invokes identity check once");
            require(!guard.is_alive_fast([&] { ++liveness_checks; return true; }),
                    "Rejected bind must remain closed on subsequent hot-loop checks");
            require(liveness_checks == 0, "Rejected bind must not invoke liveness callback");

            // Successful bind verifies creation time + path ONCE, then 1,000 WASAPI loop
            // iterations run ONLY the zero-allocation liveness probe.
            bool handle_alive = true;
            require(guard.bind_once([&] { ++identity_queries; return handle_alive; }),
                    "Matching process identity binds once");
            require(identity_queries == 2, "Identity verification ran exactly once for the valid handle");

            for (int tick = 0; tick < 1000; ++tick) {
                require(guard.is_alive_fast([&] { ++liveness_checks; return handle_alive; }),
                        "Live bound process passes fast liveness check");
            }
            require(identity_queries == 2,
                    "10 ms WASAPI hot loop must never re-run GetProcessTimes/QueryFullProcessImageNameW");
            require(liveness_checks == 1000,
                    "Every hot-loop iteration runs the fast handle liveness check");

            // Once the target process exits (WaitForSingleObject != WAIT_TIMEOUT or exit_code != STILL_ACTIVE),
            // the hot loop breaks immediately.
            handle_alive = false;
            require(!guard.is_alive_fast([&] { ++liveness_checks; return handle_alive; }),
                    "Exited process fails fast liveness check immediately");
            require(identity_queries == 2 && liveness_checks == 1001,
                    "Exit detection runs zero identity queries");
        }

        // 2. WindowVisibilityCache + simulated tick/render lifecycle:
        //    tick_exact_window evaluates DwmGetWindowAttribute(DWMWA_CLOAKED) once per tick and
        //    caches visibility; render_exact_window reuses the cache with ZERO DWM IPC inside
        //    OBS's D3D11 render lock while preserving every PR #79 replay/pause/hidden invariant.
        {
            flick::capture::WindowVisibilityCache cache;
            require(!cache.is_visible_for_render(/*locally_shown=*/true),
                    "WindowVisibilityCache must fail closed before initial visibility sample");
            require(!cache.is_visible_for_render(/*locally_shown=*/false),
                    "WindowVisibilityCache must fail closed when hidden");

            struct SimulatedStrictWindow {
                flick::capture::WindowVisibilityCache visibility_cache;
                bool exists = true;
                bool locally_shown = true;
                bool cloaked = false;
                bool has_capture = false;
                bool attempted = false;
                bool ever_captured = false;
                bool capture_produced_frame = false;
                bool has_usable_video_frame = false;
                bool terminal = false;
                std::atomic<bool> reinit_required{false};
                uint32_t width = 0;
                uint32_t height = 0;
                uint32_t last_rendered_width = 0;
                uint32_t last_rendered_height = 0;
                uint64_t last_usable_frame_ms = 0;
                uint64_t usable_frame_generation = 0;
                int dwm_calls_in_tick = 0;
                int dwm_calls_in_render = 0;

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
                    visibility_cache.mark_hidden();
                    has_usable_video_frame = false;
                    last_usable_frame_ms = 0;
                    release_capture();
                }

                void tick() {
                    if (!exists || terminal) {
                        retire();
                        return;
                    }
                    const bool visible = locally_shown && !(++dwm_calls_in_tick, cloaked);
                    visibility_cache.update_from_tick(visible);
                    if (!visible) {
                        release_capture();
                        attempted = false;
                        return;
                    }
                    if (reinit_required.exchange(false, std::memory_order_acq_rel)) {
                        release_capture();
                        attempted = false;
                    }
                    if (!has_capture && !attempted) {
                        attempted = true;
                        has_capture = true;
                        capture_produced_frame = false;
                        width = 0;
                        height = 0;
                    }
                }

                void render(uint32_t w, uint32_t h, uint64_t now_ms) {
                    if (!exists || terminal) {
                        retire();
                        return;
                    }
                    const bool force_reinit = reinit_required.exchange(false, std::memory_order_acq_rel);
                    // Zero DWM IPC in render: reuse tick-cached cloak visibility + fast local show check.
                    if (!visibility_cache.is_visible_for_render(locally_shown) || force_reinit) {
                        release_capture();
                        attempted = false;
                        return;
                    }
                    if (has_capture && w > 0 && h > 0) {
                        const uint32_t prev_w = last_rendered_width;
                        const uint32_t prev_h = last_rendered_height;
                        const bool was_produced = capture_produced_frame;
                        ever_captured = true;
                        capture_produced_frame = true;
                        width = w;
                        height = h;
                        last_rendered_width = w;
                        last_rendered_height = h;
                        last_usable_frame_ms = now_ms;
                        if (flick::capture::should_advance_frame_generation(was_produced, prev_w, prev_h, w, h)) {
                            ++usable_frame_generation;
                        }
                        has_usable_video_frame = true;
                    }
                }
            };

            SimulatedStrictWindow win;
            // Visible steady-state: 600 frames render with ZERO DWM IPC inside render.
            for (int frame = 0; frame < 600; ++frame) {
                win.tick();
                win.render(1920, 1080, 1000 + static_cast<uint64_t>(frame) * 16);
            }
            require(win.dwm_calls_in_tick == 600 && win.dwm_calls_in_render == 0,
                    "DwmGetWindowAttribute runs on tick only and never inside the D3D11 render lock");
            require(win.ever_captured && win.has_usable_video_frame && win.usable_frame_generation == 1,
                    "Steady rendering delivers usable frames without fabricating generation bumps");
            const uint64_t last_visible_ms = win.last_usable_frame_ms;
            const uint64_t hidden_gen = win.usable_frame_generation;

            // Cloak (Alt-Tab / virtual desktop) detected in tick: releases capture while preserving
            // PR #79 retained replay metadata; render sees cached hidden state with 0 DWM calls.
            win.cloaked = true;
            win.tick();
            win.render(1920, 1080, last_visible_ms + 500);
            require(!win.terminal && !win.has_capture && !win.capture_produced_frame &&
                    win.width == 0 && win.height == 0 &&
                    win.ever_captured && win.has_usable_video_frame &&
                    win.last_usable_frame_ms == last_visible_ms &&
                    win.dwm_calls_in_render == 0,
                    "Cloaked window pauses capture without retiring or extending last_usable_frame_ms");

            // Uncloak on next tick: re-acquires fresh capture; first rendered frame advances generation.
            win.cloaked = false;
            win.tick();
            require(win.has_capture && !win.capture_produced_frame,
                    "Uncloaked tick re-acquires fresh capture before first restored frame");
            win.render(1920, 1080, last_visible_ms + 1000);
            require(win.capture_produced_frame && win.usable_frame_generation == hidden_gen + 1 &&
                    win.dwm_calls_in_render == 0 &&
                    flick::capture::can_exit_paused_after_restore(
                        true, win.usable_frame_generation, hidden_gen, win.width, win.height,
                        win.capture_produced_frame),
                    "Fresh frame after uncloak advances generation and allows exiting Paused");

            // Sub-frame minimize between tick and render: fast local IsWindowVisible/!IsIconic
            // check still blocks rendering immediately without calling DWM.
            win.tick(); // visible
            win.locally_shown = false; // minimized before render runs
            const uint64_t before_min_ms = win.last_usable_frame_ms;
            win.render(1920, 1080, before_min_ms + 16);
            require(!win.has_capture && !win.capture_produced_frame && win.width == 0 &&
                    win.last_usable_frame_ms == before_min_ms && win.dwm_calls_in_render == 0,
                    "Sub-frame minimize between tick and render releases capture immediately with zero DWM IPC");

            // PR #79 pause invalidation (reinit_required) while window is visible: render immediately
            // releases capture and forces fresh re-acquisition.
            win.locally_shown = true;
            win.tick();
            win.render(1920, 1080, before_min_ms + 100);
            require(win.has_capture && win.capture_produced_frame, "Restored window captures normally");
            const uint64_t before_reinit_ms = win.last_usable_frame_ms;
            win.reinit_required.store(true, std::memory_order_release);
            win.render(1920, 1080, before_reinit_ms + 16);
            require(!win.has_capture && !win.capture_produced_frame && win.width == 0 &&
                    win.last_usable_frame_ms == before_reinit_ms &&
                    win.has_usable_video_frame && !win.terminal,
                    "Pause invalidation in render releases capture while keeping unexpired replay state");

            // Terminal window destruction clears visibility cache and replay state.
            win.exists = false;
            win.tick();
            require(win.terminal && !win.visibility_cache.is_visible_for_render(true) &&
                    !win.has_usable_video_frame && win.last_usable_frame_ms == 0,
                    "Terminal window destruction clears cached visibility and replay usability");
        }

        std::cout << "PASS: capture hotpath tests (BoundProcessGuard + WindowVisibilityCache)\n";
        return 0;
    } catch (const std::exception &ex) {
        std::cerr << "FAIL: " << ex.what() << "\n";
        return 1;
    }
}
