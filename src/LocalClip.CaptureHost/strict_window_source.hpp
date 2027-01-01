#pragma once
// Flick-owned exact-HWND adapter over the pinned OBS 32.2.2 C WinRT API.
// Lifecycle follows upstream window-capture.c / libobs-winrt (GPL-2.0-or-later).
// No title resolver, process injection, audio source or monitor fallback.
#include <dwmapi.h>
#include "obs.h"
#include "graphics/graphics.h"
#include "encoder_policy.hpp"
#include "game_window_identity.hpp"
#include <atomic>
#include <chrono>
#include <filesystem>

namespace flick::game {
struct WinrtCapture;
struct WinrtApi {
    HMODULE module = nullptr;
    BOOL (*supported)() = nullptr;
    WinrtCapture *(*init)(BOOL, HWND, BOOL, BOOL) = nullptr;
    void (*free)(WinrtCapture *) = nullptr;
    BOOL (*active)(const WinrtCapture *) = nullptr;
    void (*render)(WinrtCapture *) = nullptr;
    uint32_t (*width)(const WinrtCapture *) = nullptr;
    uint32_t (*height)(const WinrtCapture *) = nullptr;
    gs_color_space (*color_space)(const WinrtCapture *) = nullptr;
};
inline WinrtApi winrt_api;
inline constexpr const char *exact_window_source_id = "flick_exact_window_capture";
struct ExactWindowSource {
    HWND window = nullptr;
    HANDLE process = nullptr;
    bool has_synchronize = true;
    ProcessIdentity identity;
    WinrtCapture *capture = nullptr;
    bool attempted = false, loss_registered = false, ever_captured = false;
    std::atomic<bool> capture_produced_frame{false};
    int reinit_failures = 0;
    uint32_t last_rendered_width = 0, last_rendered_height = 0;
    std::chrono::steady_clock::time_point last_init_attempt{};
    std::atomic<bool> terminal{false};
    std::atomic<bool> init_failed{false};
    std::atomic<bool> reinit_required{false};
    std::atomic<bool> has_usable_video_frame{false};
    std::atomic<uint64_t> last_usable_frame_ms{0};
    std::atomic<uint64_t> usable_frame_generation{0};
    std::atomic<uint32_t> width{0}, height{0};
    flick::capture::WindowVisibilityCache visibility_cache;
};
inline uint64_t steady_now_ms() {
    const auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now().time_since_epoch()).count();
    return ms > 0 ? static_cast<uint64_t>(ms) : 0;
}
inline bool process_handle_alive(HANDLE process, bool has_synchronize) {
    if (!process) return false;
    if (has_synchronize) return WaitForSingleObject(process, 0) == WAIT_TIMEOUT;
    DWORD exit_code = 0;
    return GetExitCodeProcess(process, &exit_code) != FALSE && exit_code == STILL_ACTIVE;
}
inline bool bound_window_exists(ExactWindowSource *source) {
    DWORD pid = 0;
    if (!source || source->terminal || !process_handle_alive(source->process, source->has_synchronize) ||
        !IsWindow(source->window) || !GetWindowThreadProcessId(source->window, &pid) ||
        pid != source->identity.pid) return false;
    return true;
}
inline bool bound_window_shown(ExactWindowSource *source) {
    return source && IsWindowVisible(source->window) && !IsIconic(source->window);
}
inline bool bound_window_cloaked(HWND window) {
    DWORD cloaked = 0;
    return SUCCEEDED(DwmGetWindowAttribute(window, DWMWA_CLOAKED, &cloaked, sizeof(cloaked))) && cloaked != 0;
}
inline bool bound_window_visible(ExactWindowSource *source) {
    if (!bound_window_exists(source)) return false;
    if (!bound_window_shown(source)) return false;
    return !bound_window_cloaked(source->window);
}
inline bool bound_window_alive(ExactWindowSource *source) {
    return bound_window_visible(source);
}
inline void release_capture_graphics(ExactWindowSource *source) {
    if (!source) return;
    source->width = 0;
    source->height = 0;
    source->last_rendered_width = 0;
    source->last_rendered_height = 0;
    source->capture_produced_frame.store(false, std::memory_order_release);
    if (source->loss_registered) {
        gs_unregister_loss_callbacks(source);
        source->loss_registered = false;
    }
    if (source->capture) {
        winrt_api.free(source->capture);
        source->capture = nullptr;
    }
}
inline void retire_exact_window(ExactWindowSource *source) {
    source->terminal = true;
    source->visibility_cache.mark_hidden();
    source->has_usable_video_frame.store(false, std::memory_order_release);
    source->last_usable_frame_ms.store(0, std::memory_order_release);
    source->capture_produced_frame.store(false, std::memory_order_release);
    source->width = 0; source->height = 0;
    source->last_rendered_width = 0; source->last_rendered_height = 0;
    if (source->capture) { winrt_api.free(source->capture); source->capture = nullptr; }
}
inline void retire_exact_window_from_tick(ExactWindowSource *source) {
    source->terminal = true;
    source->visibility_cache.mark_hidden();
    source->has_usable_video_frame.store(false, std::memory_order_release);
    source->last_usable_frame_ms.store(0, std::memory_order_release);
    source->capture_produced_frame.store(false, std::memory_order_release);
    source->width = 0; source->height = 0;
    source->last_rendered_width = 0; source->last_rendered_height = 0;
    if (source->loss_registered || source->capture) {
        obs_enter_graphics();
        release_capture_graphics(source);
        obs_leave_graphics();
    }
}
inline void exact_device_loss_release(void *data) {
    // The stock WinRT callback would rebuild from a raw, possibly recycled
    // HWND. Retire instead. Our callback remains registered until destruction;
    // freeing the capture removes only its already-replaced stock callback.
    retire_exact_window(static_cast<ExactWindowSource *>(data));
}
inline void exact_device_loss_rebuild(void *, void *) { /* A new consented session is required. */ }
inline void exact_get_status_proc(void *data, calldata_t *cd) {
    auto *source = static_cast<ExactWindowSource *>(data);
    calldata_set_bool(cd, "terminal", !source || source->terminal.load());
    calldata_set_bool(cd, "init_failed", !source || source->init_failed.load());
    calldata_set_bool(cd, "has_usable_video_frame", source && source->has_usable_video_frame.load(std::memory_order_acquire));
    calldata_set_bool(cd, "capture_produced_frame", source && source->capture_produced_frame.load(std::memory_order_acquire));
    calldata_set_int(cd, "last_usable_frame_ms", source ? static_cast<long long>(source->last_usable_frame_ms.load(std::memory_order_acquire)) : 0);
    calldata_set_int(cd, "usable_frame_generation", source ? static_cast<long long>(source->usable_frame_generation.load(std::memory_order_acquire)) : 0);
}
inline void exact_invalidate_for_pause_proc(void *data, calldata_t *) {
    auto *source = static_cast<ExactWindowSource *>(data);
    if (source) source->reinit_required.store(true, std::memory_order_release);
}
inline void *create_exact_window(obs_data_t *settings, obs_source_t *obs_source) {
    auto *source = new ExactWindowSource;
    source->window = reinterpret_cast<HWND>(static_cast<uintptr_t>(obs_data_get_int(settings, "hwnd")));
    source->identity.pid = static_cast<DWORD>(obs_data_get_int(settings, "pid"));
    source->identity.creation_time = static_cast<uint64_t>(obs_data_get_int(settings, "creation_time"));
    DWORD before_pid = 0, after_pid = 0;
    if (!from_utf8(obs_data_get_string(settings, "executable_path"), source->identity.executable_path) ||
        !IsWindow(source->window) || !GetWindowThreadProcessId(source->window, &before_pid) ||
        before_pid != source->identity.pid) { delete source; return nullptr; }
    source->has_synchronize = true;
    source->process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, FALSE, source->identity.pid);
    if (!source->process && GetLastError() == ERROR_ACCESS_DENIED) {
        source->has_synchronize = false;
        source->process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, source->identity.pid);
    }
    ProcessIdentity actual;
    if (!source->process || !process_handle_alive(source->process, source->has_synchronize) ||
        !process_identity_from_handle(source->process, source->identity.pid, actual) ||
        !same_process_identity(source->identity, actual) ||
        !GetWindowThreadProcessId(source->window, &after_pid) || after_pid != before_pid ||
        !bound_window_visible(source)) {
        if (source->process) CloseHandle(source->process);
        delete source; return nullptr;
    }
    source->visibility_cache.update_from_tick(true);
    if (obs_source) {
        if (proc_handler_t *ph = obs_source_get_proc_handler(obs_source)) {
            proc_handler_add(ph, "void get_window_status(out bool terminal, out bool init_failed, out bool has_usable_video_frame, out int last_usable_frame_ms, out int usable_frame_generation, out bool capture_produced_frame)", exact_get_status_proc, source);
            proc_handler_add(ph, "void invalidate_for_pause()", exact_invalidate_for_pause_proc, source);
        }
    }
    return source;
}
inline void tick_exact_window(void *data, float) {
    auto *source = static_cast<ExactWindowSource *>(data);
    if (!source) return;
    // Retire permanently ONLY when the window handle is destroyed or the bound process exited.
    if (!bound_window_exists(source)) { retire_exact_window_from_tick(source); return; }
    // Temporarily minimized, Alt-Tabbed, or cloaked: NEVER set terminal=true.
    // Release the WinRT capture item so restore must re-acquire a fresh
    // capture and deliver a genuinely new frame, while preserving
    // ever_captured / has_usable_video_frame / last_usable_frame_ms /
    // usable_frame_generation so retained buffer expiry still works.
    // Evaluate cloak state once here on tick and cache it for render_exact_window
    // so the D3D11 render lock never performs cross-process DWM IPC.
    const bool visible = bound_window_shown(source) && !bound_window_cloaked(source->window);
    source->visibility_cache.update_from_tick(visible);
    if (!visible) {
        if (source->capture || source->loss_registered) {
            obs_enter_graphics();
            release_capture_graphics(source);
            obs_leave_graphics();
        }
        source->width = 0;
        source->height = 0;
        source->attempted = false;
        source->reinit_failures = 0;
        return;
    }
    if (source->reinit_required.exchange(false, std::memory_order_acq_rel)) {
        if (source->capture || source->loss_registered) {
            obs_enter_graphics();
            release_capture_graphics(source);
            obs_leave_graphics();
        }
        source->width = 0;
        source->height = 0;
        source->attempted = false;
        source->reinit_failures = 0;
    }
    if (source->capture && !winrt_api.active(source->capture)) {
        obs_enter_graphics();
        release_capture_graphics(source);
        obs_leave_graphics();
        source->attempted = false;
    }
    if (!source->capture && !source->attempted) {
        const auto now = std::chrono::steady_clock::now();
        if (source->ever_captured && source->reinit_failures > 0 &&
            now - source->last_init_attempt < std::chrono::milliseconds(300)) {
            return;
        }
        source->last_init_attempt = now;
        source->attempted = true;
        if (!winrt_api.supported()) {
            source->init_failed = true;
            retire_exact_window_from_tick(source);
            return;
        }
        ProcessIdentity actual;
        if (!process_identity_from_handle(source->process, source->identity.pid, actual) ||
            !same_process_identity(source->identity, actual) || !bound_window_exists(source)) {
            retire_exact_window_from_tick(source);
            return;
        }
        obs_enter_graphics();
        source->capture = winrt_api.init(TRUE, source->window, FALSE, TRUE);
        if (source->capture) {
            source->capture_produced_frame.store(false, std::memory_order_release);
            source->width = 0;
            source->height = 0;
            // Replace automatic device-loss rebinding with a terminal stop.
            gs_unregister_loss_callbacks(source->capture);
            gs_device_loss loss{exact_device_loss_release, exact_device_loss_rebuild, source};
            gs_register_loss_callbacks(&loss);
            source->loss_registered = true;
        }
        obs_leave_graphics();
        if (!source->capture) {
            source->width = 0;
            source->height = 0;
            if (!source->ever_captured) {
                source->has_usable_video_frame.store(false, std::memory_order_release);
                source->last_usable_frame_ms.store(0, std::memory_order_release);
                source->init_failed = true;
                retire_exact_window_from_tick(source);
                return;
            }
            if (++source->reinit_failures >= 15) {
                retire_exact_window_from_tick(source);
                return;
            }
            source->attempted = false;
            return;
        }
        source->reinit_failures = 0;
        if (!bound_window_exists(source)) { retire_exact_window_from_tick(source); return; }
    }
    if (source->capture && winrt_api.active(source->capture)) {
        const uint32_t w = winrt_api.width(source->capture);
        const uint32_t h = winrt_api.height(source->capture);
        if (w > 0 && h > 0) {
            source->width = w;
            source->height = h;
        } else {
            source->width = 0;
            source->height = 0;
            if (!source->ever_captured && !source->capture_produced_frame.load(std::memory_order_acquire)) {
                source->has_usable_video_frame.store(false, std::memory_order_release);
                source->last_usable_frame_ms.store(0, std::memory_order_release);
            }
        }
    } else {
        source->width = 0;
        source->height = 0;
        if (!source->ever_captured && !source->capture_produced_frame.load(std::memory_order_acquire)) {
            source->has_usable_video_frame.store(false, std::memory_order_release);
            source->last_usable_frame_ms.store(0, std::memory_order_release);
        }
    }
}
inline void render_exact_window(void *data, gs_effect_t *) {
    auto *source = static_cast<ExactWindowSource *>(data);
    if (!source) return;
    if (!bound_window_exists(source)) {
        source->terminal = true;
        source->visibility_cache.mark_hidden();
        source->has_usable_video_frame.store(false, std::memory_order_release);
        source->last_usable_frame_ms.store(0, std::memory_order_release);
        source->width = 0; source->height = 0;
        source->last_rendered_width = 0; source->last_rendered_height = 0;
        return;
    }
    const bool force_reinit = source->reinit_required.exchange(false, std::memory_order_acq_rel);
    // Accepted <1-frame cloak trade-off: DwmGetWindowAttribute(DWMWA_CLOAKED) is sampled
    // in tick_exact_window and cached here so render_exact_window avoids cross-process DWM
    // IPC inside OBS's D3D11 render lock. Fast local minimize/hide (bound_window_shown) is
    // still checked at render time, and PR #79 replay-expiry/pause invariants remain intact.
    if (!source->visibility_cache.is_visible_for_render(bound_window_shown(source)) || force_reinit) {
        if (source->capture || source->loss_registered) {
            release_capture_graphics(source);
        }
        source->width = 0;
        source->height = 0;
        source->attempted = false;
        source->reinit_failures = 0;
        return;
    }
    if (source->capture && winrt_api.active(source->capture)) {
        const uint32_t prev_rendered_w = source->last_rendered_width;
        const uint32_t prev_rendered_h = source->last_rendered_height;
        const bool was_produced = source->capture_produced_frame.load(std::memory_order_acquire);
        winrt_api.render(source->capture);
        if (source->capture && !source->terminal.load() && winrt_api.active(source->capture)) {
            const uint32_t w = winrt_api.width(source->capture);
            const uint32_t h = winrt_api.height(source->capture);
            if (w > 0 && h > 0) {
                source->ever_captured = true;
                source->capture_produced_frame.store(true, std::memory_order_release);
                source->width = w;
                source->height = h;
                source->last_rendered_width = w;
                source->last_rendered_height = h;
                source->last_usable_frame_ms.store(steady_now_ms(), std::memory_order_release);
                if (flick::capture::should_advance_frame_generation(was_produced, prev_rendered_w, prev_rendered_h, w, h)) {
                    source->usable_frame_generation.fetch_add(1, std::memory_order_release);
                }
                source->has_usable_video_frame.store(true, std::memory_order_release);
            } else {
                source->width = 0;
                source->height = 0;
                if (!source->ever_captured && !source->capture_produced_frame.load(std::memory_order_acquire)) {
                    source->has_usable_video_frame.store(false, std::memory_order_release);
                    source->last_usable_frame_ms.store(0, std::memory_order_release);
                }
            }
        }
    }
}
inline void destroy_exact_window_on_graphics(void *data) {
    auto *source = static_cast<ExactWindowSource *>(data);
    source->terminal = true;
    source->visibility_cache.mark_hidden();
    source->has_usable_video_frame.store(false, std::memory_order_release);
    source->last_usable_frame_ms.store(0, std::memory_order_release);
    source->width = 0; source->height = 0;
    if (source->loss_registered || source->capture) {
        obs_enter_graphics();
        release_capture_graphics(source);
        obs_leave_graphics();
    }
    if (source->process) CloseHandle(source->process);
    delete source;
}
inline void destroy_exact_window(void *data) {
    if (!data) return;
    obs_queue_task(OBS_TASK_GRAPHICS, destroy_exact_window_on_graphics, data, false);
}
inline uint32_t exact_width(void *data) { return data ? static_cast<ExactWindowSource *>(data)->width.load() : 0; }
inline uint32_t exact_height(void *data) { return data ? static_cast<ExactWindowSource *>(data)->height.load() : 0; }
inline const char *exact_name(void *) { return "Flick Exact Window"; }
inline gs_color_space exact_color_space(void *, size_t, const gs_color_space *) { return GS_CS_SRGB; }
inline bool register_exact_window_source(const std::filesystem::path &runtime_bin) {
    if (!winrt_api.module) {
        // Retained through OBS shutdown and queued texture/event destruction.
        // Libobs loads this same pinned runtime file for its graphics dispatcher.
        winrt_api.module = LoadLibraryExW((runtime_bin / L"libobs-winrt.dll").c_str(), nullptr,
                                         LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        if (!winrt_api.module) return false;
#define FLICK_WINRT(member, name) winrt_api.member = reinterpret_cast<decltype(winrt_api.member)>(GetProcAddress(winrt_api.module, name)); if (!winrt_api.member) return false
        FLICK_WINRT(supported, "winrt_capture_supported");
        FLICK_WINRT(init, "winrt_capture_init_window"); FLICK_WINRT(free, "winrt_capture_free");
        FLICK_WINRT(active, "winrt_capture_active"); FLICK_WINRT(render, "winrt_capture_render");
        FLICK_WINRT(width, "winrt_capture_width"); FLICK_WINRT(height, "winrt_capture_height");
        FLICK_WINRT(color_space, "winrt_capture_get_color_space");
#undef FLICK_WINRT
    }
    if (!winrt_api.supported || !winrt_api.init || !winrt_api.free || !winrt_api.active || !winrt_api.render ||
        !winrt_api.width || !winrt_api.height || !winrt_api.color_space) return false;
    obs_source_info info{};
    info.id = exact_window_source_id; info.type = OBS_SOURCE_TYPE_INPUT;
    info.output_flags = OBS_SOURCE_VIDEO | OBS_SOURCE_CUSTOM_DRAW | OBS_SOURCE_SRGB;
    info.get_name = exact_name; info.create = create_exact_window; info.destroy = destroy_exact_window;
    info.video_tick = tick_exact_window; info.video_render = render_exact_window;
    info.get_width = exact_width; info.get_height = exact_height; info.video_get_color_space = exact_color_space;
    info.icon_type = OBS_ICON_TYPE_WINDOW_CAPTURE;
    obs_register_source(&info);
    return true;
}
}
