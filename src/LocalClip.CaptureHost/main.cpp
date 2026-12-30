#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <psapi.h>
#include <dwmapi.h>
#include <iostream>
#include <string>
#include <vector>
#include <mutex>
#include <thread>
#include <atomic>
#include <chrono>
#include <cstring>
#include <limits>
#include <sstream>
#include <iomanip>
#include <filesystem>
#include <system_error>

#include "obs.h"
#include "util/windows/window-helpers.h"
#include "json.hpp"
#include "encoder_policy.hpp"
#include "diagnostic_policy.hpp"
#include "audio_policy.hpp"
#include "exact_process_audio.hpp"
#include "strict_window_source.hpp"

using json = nlohmann::json;

// Synchronization & Protocol Output
static std::mutex g_io_mutex;
static std::mutex g_state_mutex;

static void send_json_line(const json &j) {
    std::lock_guard<std::mutex> lock(g_io_mutex);
    // Invalid UTF-8 (window titles, OS error text) must never throw here.
    std::string s = j.dump(-1, ' ', false, json::error_handler_t::replace);
    std::cout << s << "\n";
    std::cout.flush();
}

static void send_event(const std::string &event_name, const json &data) {
    json j;
    j["event"] = event_name;
    j["data"] = data;
    send_json_line(j);
}

static void send_response(const std::string &req_id, bool ok, const json &result, const std::string &err = "") {
    json j;
    j["id"] = req_id;
    j["ok"] = ok;
    if (ok) {
        j["result"] = result;
    } else {
        j["error"] = err;
    }
    send_json_line(j);
}

// Redirect OBS logs to stderr so stdout is 100% clean JSON
static void obs_log_redirect(int lvl, const char *msg, va_list args, void *p) {
    char buf[4096];
    vsnprintf(buf, sizeof(buf), msg, args);
    std::cerr << "[OBS " << lvl << "] " << buf << std::endl;
}

// Capture State
enum class CaptureState {
    Off,
    Starting,
    Buffering,
    Armed,
    Stopping,
    Paused,
    Faulted
};

static const char* state_to_string(CaptureState s) {
    switch (s) {
        case CaptureState::Off: return "Off";
        case CaptureState::Starting: return "Starting";
        case CaptureState::Buffering: return "Buffering";
        case CaptureState::Armed: return "Armed";
        case CaptureState::Stopping: return "Stopping";
        case CaptureState::Paused: return "Paused";
        case CaptureState::Faulted: return "Faulted";
        default: return "Unknown";
    }
}

struct ActiveCapture {
    CaptureState state = CaptureState::Off;
    std::string target_type; // "monitor" or "window"
    int monitor_index = 0;
    std::string monitor_id;
    HWND window_hwnd = nullptr;
    DWORD window_pid = 0;
    int fps = 30;
    int width = 1920;
    int height = 1080;
    int bitrate_kbps = 15000;
    std::string encoder_id;
    std::string encoder_name;
    bool software_fallback = false;
    int duration_sec = 30;
    int buffer_mb = 256;
    std::string output_dir;
    std::string audio_mode; // "separated" or "system_fallback"
    bool enable_mic = false;
    bool enable_system_audio = true;
    std::string mic_device_id = "default";
    std::string system_device_id = "default";
    std::string target_exe;              // window target identity, reported on saves
    std::string target_title;

    std::chrono::steady_clock::time_point start_time;
    std::chrono::steady_clock::time_point stall_since{};
    bool stall_tracking = false;
    bool has_usable_video_frame = false;
    uint64_t last_usable_frame_ms = 0;
    uint64_t usable_frame_generation = 0;
    uint64_t hidden_frame_generation = 0;
    std::string fault_detail;
    std::atomic<bool> is_armed{false};

    obs_source_t *video_source = nullptr;
    obs_scene_t *video_scene = nullptr;
    obs_source_t *sys_audio_source = nullptr;
    obs_source_t *mic_audio_source = nullptr;
    obs_source_t *game_audio_source = nullptr;
    obs_source_t *voice_audio_source = nullptr;
    DWORD game_audio_pid = 0, voice_audio_pid = 0;
    bool separated_audio = false;
    obs_encoder_t *video_encoder = nullptr;
    std::vector<obs_encoder_t*> audio_encoders;
    obs_output_t *replay_output = nullptr;

    // Track metadata
    std::vector<std::string> track_names;

    // Pending save requests
    flick::capture::SaveLifecycle save;
    std::chrono::steady_clock::time_point pending_save_start;
    std::filesystem::file_time_type pending_save_walltime;
    bool pending_save_temp = false;
    std::string pending_save_exe;
    std::string pending_save_title;
};

static ActiveCapture g_cap;
static std::atomic<bool> g_obs_initialized{false};

// This callback has its own small metadata lock and never takes the capture
// state lock or emits protocol messages on an encoder's worker thread.
static std::mutex g_history_mutex;
static flick::capture::ReplayHistory g_history;
static bool g_history_enabled = false;
static bool g_history_failed = false;

static void on_replay_packet(obs_output_t *, struct encoder_packet *packet, struct encoder_packet_time *, void *) {
    if (!packet || packet->timebase_den <= 0 || packet->timebase_num <= 0) return;
    const auto pts_us = static_cast<int64_t>(static_cast<long double>(packet->pts) * packet->timebase_num * 1000000 / packet->timebase_den);
    std::lock_guard<std::mutex> lock(g_history_mutex);
    if (g_history_enabled) {
        try {
            g_history.observe({packet->dts_usec, pts_us, static_cast<uint64_t>(packet->size),
                               packet->type == OBS_ENCODER_VIDEO, packet->keyframe});
        } catch (...) {
            // Never unwind a C++ allocation failure through an OBS C callback.
            g_history_enabled = false;
            g_history_failed = true;
            g_history.reset(30, 256, 30);
        }
    }
}

static flick::capture::ReplaySnapshot replay_snapshot() {
    std::lock_guard<std::mutex> lock(g_history_mutex);
    return g_history.snapshot();
}

// Audio meters. The volmeter callback runs on the OBS audio thread and only
// touches the atomics below. Levels are emitted by the meter thread (only while
// set_meters is enabled) and silence transitions by the command thread, so no
// protocol output ever happens on the audio thread.
enum MeterIndex { METER_GAME = 0, METER_MIC = 1, METER_SYSTEM = 2, METER_COUNT = 3 };
static const char *const k_meter_names[METER_COUNT] = {"game", "mic", "system"};
struct AudioMeter {
    obs_volmeter_t *volmeter = nullptr;  // command thread only
    std::atomic<float> peak_db{flick::capture::kSilentPeakDb};
    std::atomic<long long> last_loud_ms{0};
    flick::capture::SilenceTracker silence;  // command thread only
};
static AudioMeter g_meters[METER_COUNT];
static std::atomic<bool> g_meters_attached{false};
static std::atomic<bool> g_meters_enabled{false};
static std::thread g_meter_thread;

static long long steady_ms() {
    return std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
}

static void on_volmeter_update(void *param, const float magnitude[MAX_AUDIO_CHANNELS],
                               const float peak[MAX_AUDIO_CHANNELS], const float input_peak[MAX_AUDIO_CHANNELS]) {
    (void)magnitude; (void)input_peak;
    auto *meter = static_cast<AudioMeter*>(param);
    const float db = flick::capture::channel_peak_db(peak, MAX_AUDIO_CHANNELS);
    flick::capture::store_peak_max(meter->peak_db, db);
    if (db >= flick::capture::kSilenceThresholdDb) meter->last_loud_ms.store(steady_ms(), std::memory_order_relaxed);
}

// A meter is optional: failing to attach one never fails capture.
static void attach_meter(int index, obs_source_t *source) {
    AudioMeter &meter = g_meters[index];
    if (!source || meter.volmeter) return;
    meter.peak_db = flick::capture::kSilentPeakDb;
    meter.last_loud_ms = 0;
    obs_volmeter_t *volmeter = obs_volmeter_create(OBS_FADER_LOG);
    if (!volmeter) return;
    if (!obs_volmeter_attach_source(volmeter, source)) {
        obs_volmeter_destroy(volmeter);
        return;
    }
    obs_volmeter_add_callback(volmeter, on_volmeter_update, &meter);
    meter.volmeter = volmeter;
    g_meters_attached = true;
}

// Called before the audio sources are released. remove_callback waits on the
// volmeter's callback mutex, so no callback is running once it returns.
static void detach_meters() {
    g_meters_attached = false;
    for (auto &meter : g_meters) {
        if (!meter.volmeter) continue;
        obs_volmeter_remove_callback(meter.volmeter, on_volmeter_update, &meter);
        obs_volmeter_destroy(meter.volmeter);
        meter.volmeter = nullptr;
        meter.peak_db = flick::capture::kSilentPeakDb;
    }
}

static void meter_thread_main() {
    try {
        while (g_meters_enabled.load()) {
            std::this_thread::sleep_for(std::chrono::milliseconds(100));
            if (!g_meters_enabled.load() || !g_meters_attached.load()) continue;
            json levels;
            for (int i = 0; i < METER_COUNT; ++i)
                levels[k_meter_names[i]] = g_meters[i].peak_db.exchange(flick::capture::kSilentPeakDb);
            send_event("levels", levels);
        }
    } catch (...) {
        // Never let a protocol failure terminate the helper from this thread.
        g_meters_enabled = false;
    }
}

// Command thread only. The thread exists only while the app window is visible.
static void set_meters_enabled(bool enabled) {
    if (enabled) {
        if (g_meter_thread.joinable()) {
            if (g_meters_enabled.load()) return;
            g_meter_thread.join();  // a previous thread stopped itself after an error
        }
        // Drop peaks held since the meters were last shown.
        for (auto &meter : g_meters) meter.peak_db = flick::capture::kSilentPeakDb;
        g_meters_enabled = true;
        g_meter_thread = std::thread(meter_thread_main);
    } else {
        g_meters_enabled = false;
        if (g_meter_thread.joinable()) g_meter_thread.join();
    }
}

// Command thread only: runs after every command, so the client's status poll
// drives it and no extra polling is added.
static void emit_silence_transitions() {
    const long long now = steady_ms();
    const bool armed = g_cap.is_armed.load();
    for (int i = 0; i < METER_COUNT; ++i) {
        AudioMeter &meter = g_meters[i];
        const int change = meter.silence.evaluate(armed && meter.volmeter != nullptr,
                                                  meter.last_loud_ms.load(std::memory_order_relaxed), now);
        if (change > 0) send_event("audio_silent", {{"source", k_meter_names[i]}});
        else if (change < 0) send_event("audio_resumed", {{"source", k_meter_names[i]}});
    }
}

static std::filesystem::path rewind_directory() {
    wchar_t local_app_data[32768] = {};
    DWORD len = GetEnvironmentVariableW(L"LOCALAPPDATA", local_app_data, 32768);
    if (!len || len >= 32768) return {};
    return std::filesystem::path(local_app_data) / L"LocalClip" / L"rewind";
}

static std::filesystem::path runtime_bin_directory() {
    wchar_t file_name[32768] = {};
    DWORD len = GetModuleFileNameW(nullptr, file_name, 32768);
    if (!len || len >= 32768) return {};
    return std::filesystem::path(file_name).parent_path();
}

// Forward declaration
static void internal_stop_capture(const std::string &reason);
static void cleanup_capture_resources();

static bool query_file_identity(const std::filesystem::path &path, flick::capture::FileIdentity &out) {
    out = {};
    HANDLE handle = CreateFileW(
        path.c_str(),
        FILE_READ_ATTRIBUTES,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT,
        nullptr);
    if (handle == INVALID_HANDLE_VALUE) return false;
    BY_HANDLE_FILE_INFORMATION info{};
    const BOOL ok = GetFileInformationByHandle(handle, &info);
    CloseHandle(handle);
    if (!ok) return false;
    out.volume_serial = info.dwVolumeSerialNumber;
    out.index_high = info.nFileIndexHigh;
    out.index_low = info.nFileIndexLow;
    out.size_high = info.nFileSizeHigh;
    out.size_low = info.nFileSizeLow;
    return out.has_identity();
}

static bool delete_if_same_file(const std::filesystem::path &path, const flick::capture::FileIdentity &expected) {
    if (!expected.has_identity() || !expected.non_empty()) return false;
    HANDLE handle = CreateFileW(
        path.c_str(),
        DELETE | FILE_READ_ATTRIBUTES,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT,
        nullptr);
    if (handle == INVALID_HANDLE_VALUE) return false;
    BY_HANDLE_FILE_INFORMATION info{};
    const BOOL ok = GetFileInformationByHandle(handle, &info);
    bool deleted = false;
    if (ok) {
        flick::capture::FileIdentity current{};
        current.volume_serial = info.dwVolumeSerialNumber;
        current.index_high = info.nFileIndexHigh;
        current.index_low = info.nFileIndexLow;
        current.size_high = info.nFileSizeHigh;
        current.size_low = info.nFileSizeLow;
        if (expected.same_file(current)) {
            // Aggregate init avoids the Win32 DeleteFile -> DeleteFileW macro on UNICODE builds.
            FILE_DISPOSITION_INFO disposition = {TRUE};
            deleted = SetFileInformationByHandle(handle, FileDispositionInfo, &disposition, sizeof(disposition)) != FALSE;
        }
    }
    CloseHandle(handle);
    return deleted;
}

static bool move_verified_file_by_handle(const std::filesystem::path &src_path,
                                         const std::filesystem::path &dst_path,
                                         const flick::capture::FileIdentity &expected_identity,
                                         bool allow_cross_volume,
                                         DWORD &out_err,
                                         bool &out_identity_mismatch) {
    out_err = 0;
    out_identity_mismatch = false;
    if (!expected_identity.has_identity() || !expected_identity.non_empty()) {
        out_identity_mismatch = true;
        return false;
    }

    const DWORD desired_access = DELETE | FILE_READ_ATTRIBUTES |
                                 (allow_cross_volume ? static_cast<DWORD>(GENERIC_READ) : DWORD{0});
    HANDLE src_handle = CreateFileW(
        src_path.c_str(),
        desired_access,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT,
        nullptr);
    if (src_handle == INVALID_HANDLE_VALUE) {
        out_err = GetLastError();
        return false;
    }

    BY_HANDLE_FILE_INFORMATION info{};
    if (!GetFileInformationByHandle(src_handle, &info)) {
        out_err = GetLastError();
        CloseHandle(src_handle);
        return false;
    }
    flick::capture::FileIdentity current{};
    current.volume_serial = info.dwVolumeSerialNumber;
    current.index_high = info.nFileIndexHigh;
    current.index_low = info.nFileIndexLow;
    current.size_high = info.nFileSizeHigh;
    current.size_low = info.nFileSizeLow;
    if (!expected_identity.same_file(current)) {
        out_identity_mismatch = true;
        CloseHandle(src_handle);
        return false;
    }

    const std::wstring dst_wstr = dst_path.wstring();
    const DWORD max_dword = (std::numeric_limits<DWORD>::max)();
    if (dst_wstr.empty() ||
        dst_wstr.size() > (static_cast<size_t>(max_dword) - sizeof(FILE_RENAME_INFO)) / sizeof(wchar_t)) {
        out_err = ERROR_FILENAME_EXCED_RANGE;
        CloseHandle(src_handle);
        return false;
    }
    const size_t name_bytes = dst_wstr.size() * sizeof(wchar_t);
    const size_t rename_bytes = sizeof(FILE_RENAME_INFO) + name_bytes;
    static_assert(alignof(uint64_t) >= alignof(FILE_RENAME_INFO), "FILE_RENAME_INFO alignment");
    std::vector<uint64_t> rename_storage((rename_bytes + sizeof(uint64_t) - 1) / sizeof(uint64_t), 0);
    auto *rename_info = reinterpret_cast<FILE_RENAME_INFO *>(rename_storage.data());
    rename_info->ReplaceIfExists = FALSE;
    rename_info->RootDirectory = nullptr;
    rename_info->FileNameLength = static_cast<DWORD>(name_bytes);
    std::memcpy(rename_info->FileName, dst_wstr.data(), name_bytes);

    if (SetFileInformationByHandle(src_handle, FileRenameInfo, rename_info, static_cast<DWORD>(rename_bytes)) != FALSE) {
        CloseHandle(src_handle);
        return true;
    }
    const DWORD rename_err = GetLastError();
    if (rename_err != ERROR_NOT_SAME_DEVICE || !allow_cross_volume) {
        out_err = rename_err;
        CloseHandle(src_handle);
        return false;
    }

    LARGE_INTEGER src_size{};
    LARGE_INTEGER zero{};
    if (!GetFileSizeEx(src_handle, &src_size)) {
        out_err = GetLastError();
        CloseHandle(src_handle);
        return false;
    }
    if (src_size.QuadPart <= 0) {
        out_err = ERROR_INVALID_DATA;
        CloseHandle(src_handle);
        return false;
    }
    if (!SetFilePointerEx(src_handle, zero, nullptr, FILE_BEGIN)) {
        out_err = GetLastError();
        CloseHandle(src_handle);
        return false;
    }

    HANDLE dst_handle = CreateFileW(
        dst_path.c_str(),
        GENERIC_WRITE | DELETE,
        0,
        nullptr,
        CREATE_NEW,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_WRITE_THROUGH,
        nullptr);
    if (dst_handle == INVALID_HANDLE_VALUE) {
        out_err = GetLastError();
        CloseHandle(src_handle);
        return false;
    }

    auto abort_dst = [&](DWORD err) {
        out_err = err ? err : ERROR_WRITE_FAULT;
        // Aggregate init avoids the Win32 DeleteFile -> DeleteFileW macro on UNICODE builds.
        FILE_DISPOSITION_INFO dst_disposition = {TRUE};
        (void)SetFileInformationByHandle(dst_handle, FileDispositionInfo, &dst_disposition, sizeof(dst_disposition));
        CloseHandle(dst_handle);
        CloseHandle(src_handle);
        return false;
    };

    const uint64_t expected_bytes = static_cast<uint64_t>(src_size.QuadPart);
    std::vector<char> buffer(65536);
    uint64_t total_copied = 0;
    for (;;) {
        DWORD bytes_read = 0;
        if (!ReadFile(src_handle, buffer.data(), static_cast<DWORD>(buffer.size()), &bytes_read, nullptr)) {
            return abort_dst(GetLastError());
        }
        if (bytes_read == 0) break;
        if (bytes_read > expected_bytes - total_copied) {
            return abort_dst(ERROR_INVALID_DATA);
        }
        DWORD offset = 0;
        while (offset < bytes_read) {
            DWORD bytes_written = 0;
            const BOOL write_ok = WriteFile(dst_handle, buffer.data() + offset, bytes_read - offset, &bytes_written, nullptr);
            if (!write_ok || bytes_written == 0) {
                return abort_dst(write_ok ? ERROR_WRITE_FAULT : GetLastError());
            }
            offset += bytes_written;
        }
        total_copied += bytes_read;
    }
    if (total_copied != expected_bytes) {
        return abort_dst(ERROR_HANDLE_EOF);
    }
    if (!FlushFileBuffers(dst_handle)) {
        return abort_dst(GetLastError());
    }
    CloseHandle(dst_handle);

    // Aggregate init avoids the Win32 DeleteFile -> DeleteFileW macro on UNICODE builds.
    FILE_DISPOSITION_INFO src_disposition = {TRUE};
    if (SetFileInformationByHandle(src_handle, FileDispositionInfo, &src_disposition, sizeof(src_disposition)) == FALSE) {
        const DWORD cleanup_err = GetLastError();
        std::cerr << "[CaptureHost] Warning: flushed cross-volume target but could not remove source file (Win32 error "
                  << cleanup_err << ")" << std::endl;
    }
    CloseHandle(src_handle);
    return true;
}

// Replay buffer callbacks: only the current OBS output and save request can
// publish a clip. Never pick the newest file from a directory (stale-clip bug).
static void on_replay_saved(void *data, calldata_t *cd) {
    (void)cd;
    obs_output_t *output = reinterpret_cast<obs_output_t*>(data);
    std::string save_id;
    std::string out_dir;
    std::vector<std::string> tracks;
    std::filesystem::file_time_type requested_at;
    bool temp = false;
    std::string target_exe;
    std::string target_title;
    {
        std::lock_guard<std::mutex> lock(g_state_mutex);
        if (!g_cap.save.pending() || !g_cap.replay_output ||
            g_cap.replay_output != output) return;
        save_id = g_cap.save.id();
        out_dir = g_cap.output_dir;
        requested_at = g_cap.pending_save_walltime;
        tracks = g_cap.track_names;
        temp = g_cap.pending_save_temp;
        target_exe = g_cap.pending_save_exe;
        target_title = g_cap.pending_save_title;
    }

    auto reject = [&](const char *message) {
        bool rejected = false;
        {
            std::lock_guard<std::mutex> lock(g_state_mutex);
            if (g_cap.replay_output == output) rejected = g_cap.save.complete(save_id);
        }
        if (rejected) send_event("save_failed", {{"reason", message}, {"save_id", save_id}});
    };

    // The OBS saved signal may omit the path. Query THIS output, not the
    // filesystem, and reject an absent/stale/unrelated result.
    std::string saved_path;
    proc_handler_t *ph = obs_output_get_proc_handler(output);
    if (ph) {
        calldata_t reply;
        calldata_init(&reply);
        if (proc_handler_call(ph, "get_last_replay", &reply)) {
            const char *p = nullptr;
            if (calldata_get_string(&reply, "path", &p) && p && *p)
                saved_path = p;
        }
        calldata_free(&reply);
    }
    if (saved_path.empty()) {
        reject("OBS did not supply the path for this replay; refusing to guess");
        return;
    }

    std::error_code ec;
    auto source = std::filesystem::u8path(saved_path);
    auto directory = std::filesystem::u8path(out_dir);
    if (source.extension() != L".mkv" ||
        !std::filesystem::is_regular_file(source, ec) || ec ||
        !std::filesystem::equivalent(source.parent_path(), directory, ec) || ec) {
        reject("Replay file is missing or outside the configured originals folder");
        return;
    }

    const auto modified = std::filesystem::last_write_time(source, ec);
    if (ec || modified + std::chrono::seconds(4) < requested_at ||
        std::filesystem::file_size(source, ec) == 0 || ec) {
        reject("Replay path points to an empty or stale file");
        return;
    }

    // Pin the exact NTFS/FAT file identity before entering any rename retries
    // so a swapped or recreated path can never be moved or deleted as ours.
    flick::capture::FileIdentity original_identity{};
    if (!query_file_identity(source, original_identity) || !original_identity.has_identity() || !original_identity.non_empty()) {
        reject("Could not verify replay file identity before finalizing");
        return;
    }

    auto cleanup_unmoved_temp = [&] {
        if (!temp) return;
        delete_if_same_file(source, original_identity);
    };

    // Each request gets a distinct immutable name even when multiple saves
    // occur within the same wall-clock second. MoveFileW never replaces.
    if (!flick::capture::valid_save_id(save_id)) {
        cleanup_unmoved_temp();
        reject("Replay save ID was invalid");
        return;
    }
    // Rewind snapshots go to %LOCALAPPDATA%\LocalClip\rewind\ (created when the
    // save was accepted); regular saves stay in the originals folder.
    const auto target_directory = temp ? rewind_directory() : directory;
    if (target_directory.empty()) {
        cleanup_unmoved_temp();
        reject("Rewind folder is unavailable");
        return;
    }
    auto make_target_path = [&](int suffix) {
        const std::string stem = suffix == 0 ? ("Flick_" + save_id) : ("Flick_" + save_id + "_" + std::to_string(suffix));
        return target_directory / std::filesystem::u8path(stem + ".mkv");
    };
    auto make_claimed_path = [&](int suffix) {
        const std::string stem = suffix == 0 ? ("Flick_" + save_id) : ("Flick_" + save_id + "_" + std::to_string(suffix));
        return temp ? directory / std::filesystem::u8path(stem + ".mkv.rewind-part")
                    : target_directory / std::filesystem::u8path(stem + ".mkv");
    };
    // Claim the file with a same-directory (same-volume, instant) rename. A
    // regular save is claimed straight into its final name. A Rewind snapshot
    // is claimed under a unique non-.mkv name, so a library scan never picks
    // it up, and is moved to the rewind folder after the lock is released.
    // Retry transient OneDrive / Windows Defender sharing locks without ever
    // holding g_state_mutex during sleep and without overwriting existing clips.
    constexpr int kMaxMoveAttempts = 12;
    auto is_retryable_move_error = [](DWORD err) {
        return err == ERROR_SHARING_VIOLATION || err == ERROR_LOCK_VIOLATION || err == ERROR_ACCESS_DENIED;
    };
    auto backoff_ms = [](int attempt) {
        if (attempt < 4) return 50;
        if (attempt < 8) return 75;
        return 100;
    };
    int name_suffix = 0;
    auto target = make_target_path(0);
    auto claimed = make_claimed_path(0);
    bool moved = false;
    bool cancelled = false;
    bool identity_changed = false;
    DWORD last_move_error = 0;
    for (int attempt = 0; attempt < kMaxMoveAttempts; ++attempt) {
        {
            std::lock_guard<std::mutex> lock(g_state_mutex);
            if (g_cap.replay_output != output || !g_cap.save.pending() || g_cap.save.id() != save_id) {
                cancelled = true;
                break;
            }
            bool attempt_identity_mismatch = false;
            // Commit ownership and the claim together: timeout cannot
            // concurrently fail this ID and let a late mux publish another save.
            if (move_verified_file_by_handle(source, claimed, original_identity,
                                             /*allow_cross_volume=*/false,
                                             last_move_error, attempt_identity_mismatch)) {
                moved = true;
                g_cap.save.complete(save_id);
                break;
            }
            if (attempt_identity_mismatch) {
                identity_changed = true;
                break;
            }
        }
        if (last_move_error == ERROR_ALREADY_EXISTS || last_move_error == ERROR_FILE_EXISTS) {
            ++name_suffix;
            target = make_target_path(name_suffix);
            claimed = make_claimed_path(name_suffix);
            continue;
        }
        if (!is_retryable_move_error(last_move_error) || attempt + 1 >= kMaxMoveAttempts) break;
        std::this_thread::sleep_for(std::chrono::milliseconds(backoff_ms(attempt)));
    }
    if ((cancelled || !moved) && !identity_changed) {
        cleanup_unmoved_temp();
    }
    if (cancelled) return;
    if (!moved) {
        bool completed = false;
        {
            std::lock_guard<std::mutex> lock(g_state_mutex);
            if (g_cap.replay_output == output && g_cap.save.pending() && g_cap.save.id() == save_id)
                completed = g_cap.save.complete(save_id);
        }
        if (completed) {
            const std::string reason = identity_changed
                ? "Replay source file changed or disappeared while retrying finalization; refusing to rename another file"
                : ("Could not finalize the unique replay file without overwriting another clip (Win32 error " + std::to_string(last_move_error) + ")");
            send_event("save_failed", {
                {"reason", reason},
                {"save_id", save_id}
            });
        }
        return;
    }
    if (temp) {
        // Re-verify and pin the claimed file's identity before relocating it.
        // Same-volume MoveFileW preserves volume serial and file index.
        flick::capture::FileIdentity claimed_identity{};
        if (!query_file_identity(claimed, claimed_identity) || !original_identity.same_file(claimed_identity)) {
            send_event("save_failed", {
                {"reason", "Could not verify claimed Rewind snapshot identity before relocation; refusing to move or delete another file"},
                {"save_id", save_id}
            });
            return;
        }
        // May copy across volumes; never under g_state_mutex, so get_status
        // keeps answering. Without REPLACE_EXISTING this never overwrites.
        bool rewind_moved = false;
        bool rewind_identity_changed = false;
        DWORD rewind_error = 0;
        for (int attempt = 0; attempt < kMaxMoveAttempts; ++attempt) {
            bool attempt_identity_mismatch = false;
            if (move_verified_file_by_handle(claimed, target, original_identity,
                                             /*allow_cross_volume=*/true,
                                             rewind_error, attempt_identity_mismatch)) {
                rewind_moved = true;
                break;
            }
            if (attempt_identity_mismatch) {
                rewind_identity_changed = true;
                break;
            }
            if (rewind_error == ERROR_ALREADY_EXISTS || rewind_error == ERROR_FILE_EXISTS) {
                ++name_suffix;
                target = make_target_path(name_suffix);
                continue;
            }
            if (!is_retryable_move_error(rewind_error) || attempt + 1 >= kMaxMoveAttempts) break;
            std::this_thread::sleep_for(std::chrono::milliseconds(backoff_ms(attempt)));
        }
        if (!rewind_moved) {
            if (!rewind_identity_changed) {
                delete_if_same_file(claimed, claimed_identity);  // only remove the verified snapshot
            }
            const std::string reason = rewind_identity_changed
                ? "Claimed Rewind snapshot changed or disappeared while retrying relocation; refusing to move or delete another file"
                : ("Could not move the Rewind snapshot into the rewind folder (Win32 error " + std::to_string(rewind_error) + ")");
            send_event("save_failed", {
                {"reason", reason},
                {"save_id", save_id}
            });
            return;
        }
    }
    send_event("replay_saved", {
        {"save_id", save_id},
        {"path", target.u8string()},
        {"tracks", tracks},
        {"target_exe", target_exe},
        {"target_title", target_title},
        {"temp", temp}
    });
}

// Window enumeration helpers
struct WindowInfo {
    uint64_t hwnd = 0;
    std::string title;
    DWORD pid = 0;
    std::string exe_name;
    std::string executable_path;
    uint64_t creation_time = 0;
    int width = 0;
    int height = 0;
};

static bool utf8_from_wide(const wchar_t *value, std::string &result) {
    const int bytes = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, value, -1, nullptr, 0, nullptr, nullptr);
    if (bytes <= 0) return false;
    std::string converted(static_cast<size_t>(bytes), '\0');
    if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, value, -1, converted.data(), bytes, nullptr, nullptr)) return false;
    converted.pop_back();
    result = std::move(converted);
    return true;
}

static bool query_process_identity_safe(DWORD pid, flick::game::ProcessIdentity &identity) {
    if (flick::game::query_process_identity(pid, identity)) return true;
    // Kernel anti-cheats frequently strip SYNCHRONIZE while allowing PROCESS_QUERY_LIMITED_INFORMATION.
    HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!process) return false;
    DWORD exit_code = 0;
    const bool valid = GetExitCodeProcess(process, &exit_code) != FALSE && exit_code == STILL_ACTIVE &&
                       flick::game::process_identity_from_handle(process, pid, identity);
    CloseHandle(process);
    return valid;
}

static BOOL CALLBACK EnumWindowsProc(HWND hwnd, LPARAM lParam) {
    auto *list = reinterpret_cast<std::vector<WindowInfo>*>(lParam);
    if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return TRUE;

    int cloaked = 0;
    if (SUCCEEDED(DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &cloaked, sizeof(cloaked))) && cloaked) {
        return TRUE;
    }

    LONG_PTR exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
    if (exStyle & WS_EX_TOOLWINDOW) return TRUE;

    int titleLen = GetWindowTextLengthW(hwnd);
    if (titleLen <= 0 || titleLen > 32768) return TRUE;

    RECT rc = {};
    if (!GetWindowRect(hwnd, &rc)) return TRUE;
    int w = rc.right - rc.left;
    int h = rc.bottom - rc.top;
    if (w < 100 || h < 100) return TRUE;

    std::vector<wchar_t> wtitle(titleLen + 1);
    if (!GetWindowTextW(hwnd, wtitle.data(), titleLen + 1)) return TRUE;

    wchar_t clsName[256] = {};
    if (!GetClassNameW(hwnd, clsName, 256)) return TRUE;
    if (wcscmp(clsName, L"Progman") == 0 || wcscmp(clsName, L"WorkerW") == 0 || wcscmp(clsName, L"Shell_TrayWnd") == 0) {
        return TRUE;
    }

    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);

    std::string exeName;
    HANDLE hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (hProc) {
        wchar_t path[MAX_PATH] = {};
        DWORD size = MAX_PATH;
        if (QueryFullProcessImageNameW(hProc, 0, path, &size)) {
            wchar_t *slash = wcsrchr(path, L'\\');
            std::wstring wexe = (slash ? slash + 1 : path);
            utf8_from_wide(wexe.c_str(), exeName);
        }
        CloseHandle(hProc);
    }

    std::string title;
    if (!utf8_from_wide(wtitle.data(), title)) return TRUE;

    WindowInfo info;
    info.hwnd = reinterpret_cast<uint64_t>(hwnd);
    info.title = std::move(title);
    info.pid = pid;
    info.exe_name = exeName;
    flick::game::ProcessIdentity process_identity;
    if (query_process_identity_safe(pid, process_identity)) {
        utf8_from_wide(process_identity.executable_path.c_str(), info.executable_path);
        info.creation_time = process_identity.creation_time;
        utf8_from_wide(std::filesystem::path(process_identity.executable_path).filename().wstring().c_str(), info.exe_name);
    }
    info.width = w;
    info.height = h;

    list->push_back(info);
    return TRUE;
}

static void enumerate_all_windows(std::vector<WindowInfo> &wins) {
    HDESK hdesk = OpenDesktopW(L"default", 0, FALSE, DESKTOP_READOBJECTS | DESKTOP_ENUMERATE);
    if (hdesk) {
        EnumDesktopWindows(hdesk, EnumWindowsProc, reinterpret_cast<LPARAM>(&wins));
        CloseDesktop(hdesk);
    } else {
        EnumWindows(EnumWindowsProc, reinterpret_cast<LPARAM>(&wins));
    }
}

// Monitor enumeration helpers
struct MonitorInfo {
    int index = 0;
    std::string device_name;
    int width = 0;
    int height = 0;
    bool is_primary = false;
};

static BOOL CALLBACK EnumMonitorsProc(HMONITOR hMon, HDC hdc, LPRECT rc, LPARAM lParam) {
    auto *list = reinterpret_cast<std::vector<MonitorInfo>*>(lParam);
    MONITORINFOEXW mi;
    mi.cbSize = sizeof(mi);
    if (GetMonitorInfoW(hMon, &mi)) {
        MonitorInfo minfo;
        minfo.index = static_cast<int>(list->size());
        char cdev[128] = {};
        if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, mi.szDevice, -1, cdev, sizeof(cdev), nullptr, nullptr)) return TRUE;
        minfo.device_name = cdev;
        minfo.width = mi.rcMonitor.right - mi.rcMonitor.left;
        minfo.height = mi.rcMonitor.bottom - mi.rcMonitor.top;
        minfo.is_primary = (mi.dwFlags & MONITORINFOF_PRIMARY) != 0;
        list->push_back(minfo);
    }
    return TRUE;
}

enum class TargetAvailability {
    Available,
    TemporarilyHidden,
    Lost
};

static bool process_pid_exited(DWORD pid) {
    if (!pid) return true;
    HANDLE process = OpenProcess(SYNCHRONIZE, FALSE, pid);
    if (process) {
        const bool exited = WaitForSingleObject(process, 0) == WAIT_OBJECT_0;
        CloseHandle(process);
        return exited;
    }
    if (GetLastError() == ERROR_INVALID_PARAMETER) return true;
    process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!process) return GetLastError() == ERROR_INVALID_PARAMETER;
    DWORD exit_code = 0;
    const bool exited = GetExitCodeProcess(process, &exit_code) != FALSE && exit_code != STILL_ACTIVE;
    CloseHandle(process);
    return exited;
}

static TargetAvailability selected_target_availability(bool require_visible, std::string &reason) {
    if (g_cap.target_type == "window") {
        DWORD pid = 0;
        if (!IsWindow(g_cap.window_hwnd) || !GetWindowThreadProcessId(g_cap.window_hwnd, &pid) ||
            !pid || pid != g_cap.window_pid || process_pid_exited(g_cap.window_pid)) {
            reason = "Selected window was closed or exited; reselect a visible window";
            return TargetAvailability::Lost;
        }
        DWORD cloaked = 0;
        const bool is_cloaked = SUCCEEDED(DwmGetWindowAttribute(g_cap.window_hwnd, DWMWA_CLOAKED, &cloaked, sizeof(cloaked))) && cloaked;
        if (!IsWindowVisible(g_cap.window_hwnd) || IsIconic(g_cap.window_hwnd) || is_cloaked) {
            if (require_visible) {
                reason = "Selected window is closed, hidden or minimized; reselect a visible window";
                return TargetAvailability::Lost;
            }
            return TargetAvailability::TemporarilyHidden;
        }
    } else if (g_cap.target_type == "monitor") {
        std::vector<MonitorInfo> monitors;
        EnumDisplayMonitors(nullptr, nullptr, EnumMonitorsProc, reinterpret_cast<LPARAM>(&monitors));
        const auto found = std::find_if(monitors.begin(), monitors.end(), [](const MonitorInfo &monitor) {
            return !g_cap.monitor_id.empty() && monitor.device_name == g_cap.monitor_id;
        });
        if (found == monitors.end()) {
            reason = "Selected monitor was disconnected; reselect a display";
            return TargetAvailability::Lost;
        }
    } else {
        reason = "Selected capture target is unavailable";
        return TargetAvailability::Lost;
    }
    return TargetAvailability::Available;
}

// Initialization of OBS engine
static bool ensure_obs_init(int width, int height, int fps) {
    bool already_initialized = g_obs_initialized.load();
    if (already_initialized) {
        // A failed reset may have torn down the old video subsystem. Inspect
        // the live engine rather than trusting the last requested dimensions.
        struct obs_video_info current = {};
        if (obs_get_video_info(&current) && obs_get_video() &&
            current.base_width == static_cast<uint32_t>(width) && current.base_height == static_cast<uint32_t>(height) &&
            current.output_width == static_cast<uint32_t>(width) && current.output_height == static_cast<uint32_t>(height) &&
            current.fps_num == static_cast<uint32_t>(fps) && current.fps_den == 1)
            return true;
    }

    if (!already_initialized) {
        base_set_log_handler(obs_log_redirect, nullptr);
        if (!obs_startup("en-US", nullptr, nullptr)) return false;
    }

    struct obs_video_info ovi = {};
    ovi.graphics_module = "libobs-d3d11.dll";
    ovi.fps_num = static_cast<uint32_t>(fps);
    ovi.fps_den = 1;
    ovi.base_width = static_cast<uint32_t>(width);
    ovi.base_height = static_cast<uint32_t>(height);
    ovi.output_width = static_cast<uint32_t>(width);
    ovi.output_height = static_cast<uint32_t>(height);
    ovi.output_format = VIDEO_FORMAT_NV12;
    ovi.adapter = 0;
    ovi.gpu_conversion = true;
    ovi.colorspace = VIDEO_CS_709;
    ovi.range = VIDEO_RANGE_PARTIAL;
    ovi.scale_type = OBS_SCALE_BILINEAR;
    if (obs_reset_video(&ovi) != OBS_VIDEO_SUCCESS) {
        if (!already_initialized) obs_shutdown();
        return false;
    }
    if (already_initialized) return true;

    struct obs_audio_info oai = {};
    oai.samples_per_sec = 48000;
    oai.speakers = SPEAKERS_STEREO;
    if (!obs_reset_audio(&oai)) {
        obs_shutdown();
        return false;
    }
    const auto bin_dir = runtime_bin_directory();
    const auto runtime_dir = bin_dir.parent_path().parent_path();
    const char *mods[] = {
        "obs-ffmpeg", "obs-nvenc", "obs-qsv11", "obs-x264", "obs-outputs", "win-capture", "win-wasapi"
    };
    bool load_ok = true;
    for (const char *m : mods) {
        obs_module_t *mod = nullptr;
        auto dll = runtime_dir / "obs-plugins" / "64bit" / (std::string(m) + ".dll");
        auto data = runtime_dir / "data" / "obs-plugins" / m;
        std::string dll_utf8 = dll.u8string();
        std::string data_utf8 = data.u8string();
        int code = obs_open_module(&mod, dll_utf8.c_str(), data_utf8.c_str());
        if (code != MODULE_SUCCESS || !mod || !obs_init_module(mod)) {
            std::cerr << "Failed to load OBS plugin " << m << ", code=" << code << std::endl;
            if (std::string(m) != "obs-x264" && std::string(m) != "obs-nvenc" && std::string(m) != "obs-qsv11")
                load_ok = false;
        }
    }
    if (!load_ok) {
        obs_shutdown();
        return false;
    }
    if (!flick::game::register_exact_window_source(bin_dir)) {
        obs_shutdown();
        return false;
    }
    flick::audio::register_process_audio();
    obs_post_load_modules();
    g_obs_initialized = true;
    return true;
}

// Build a fresh pipeline for one registered encoder. The caller owns retry
// cleanup and never holds g_state_mutex while OBS starts/stops worker threads.
static bool start_capture_attempt(const json &params, const flick::capture::Encoder &encoder,
                                  flick::capture::Profile profile, bool &retryable, std::string &out_err) {
    retryable = false;
    if (!ensure_obs_init(profile.width, profile.height, profile.fps)) {
        retryable = true;
        out_err = "OBS could not configure the requested video profile";
        return false;
    }

    g_cap.target_type = params.value("target_type", "monitor");
    g_cap.monitor_index = params.value("monitor_index", 0);
    g_cap.monitor_id.clear();
    uint64_t hwnd_raw = params.value("window_hwnd", 0ULL);
    g_cap.window_hwnd = reinterpret_cast<HWND>(hwnd_raw);
    g_cap.window_pid = 0;
    g_cap.fps = profile.fps;
    g_cap.width = profile.width;
    g_cap.height = profile.height;
    g_cap.bitrate_kbps = profile.bitrate_kbps;
    g_cap.encoder_id = encoder.id;
    g_cap.encoder_name = encoder.name;
    g_cap.software_fallback = encoder.software;
    g_cap.duration_sec = params.value("duration_sec", 30);
    g_cap.buffer_mb = params.value("buffer_mb", 256);
    g_cap.output_dir = params.value("output_dir", std::string{});
    g_cap.audio_mode = params.value("audio_mode", "system_fallback");
    g_cap.enable_mic = params.value("enable_mic", false);
    g_cap.enable_system_audio = params.value("enable_system_audio", true);
    g_cap.mic_device_id = params.value("mic_device_id", "default");
    g_cap.system_device_id = params.value("system_device_id", "default");
    g_cap.target_exe.clear();
    g_cap.target_title.clear();
    g_cap.has_usable_video_frame = false;
    g_cap.last_usable_frame_ms = 0;
    g_cap.usable_frame_generation = 0;
    g_cap.hidden_frame_generation = 0;

    std::error_code directory_error;
    if (g_cap.output_dir.empty() ||
        (!std::filesystem::create_directories(std::filesystem::u8path(g_cap.output_dir), directory_error) && directory_error)) {
        out_err = "Unable to create originals directory";
        return false;
    }
    if (g_cap.target_type != "monitor" && g_cap.target_type != "window") {
        out_err = "Unknown capture target type";
        return false;
    }
    if (g_cap.target_type == "window" && !g_cap.window_hwnd) {
        out_err = "Window unavailable; refusing silent monitor fallback";
        return false;
    }

    // 1. Create Video Source
    if (g_cap.target_type == "window" && g_cap.window_hwnd) {
        HDESK hdesk = OpenDesktopW(L"default", 0, FALSE, GENERIC_ALL);
        if (hdesk) {
            SetThreadDesktop(hdesk);
            CloseDesktop(hdesk);
        }
        GetWindowThreadProcessId(g_cap.window_hwnd, &g_cap.window_pid);
        if (selected_target_availability(/*require_visible=*/true, out_err) != TargetAvailability::Available) {
            return false;
        }
        flick::game::ProcessIdentity process_identity;
        if (!query_process_identity_safe(g_cap.window_pid, process_identity)) {
            out_err = "Selected window process identity is unavailable; refusing recording";
            return false;
        }
        std::vector<wchar_t> title(32769);
        if (!GetWindowTextW(g_cap.window_hwnd, title.data(), static_cast<int>(title.size()))) {
            out_err = "Selected window title is unavailable";
            return false;
        }
        std::string selected_title, selected_exe;
        const auto basename = std::filesystem::path(process_identity.executable_path).filename().wstring();
        if (!utf8_from_wide(title.data(), selected_title) || !utf8_from_wide(basename.c_str(), selected_exe)) {
            out_err = "Selected window metadata is unavailable";
            return false;
        }
        const bool expected_window = params.contains("expected_window_pid") ||
                                     params.contains("expected_window_title") || params.contains("expected_window_exe");
        if (expected_window && (!params.contains("expected_window_pid") || !params.contains("expected_window_title") ||
            !params.contains("expected_window_exe") || !flick::capture::expected_window_matches(
                params.value("expected_window_pid", 0u), params.value("expected_window_title", ""),
                params.value("expected_window_exe", ""), g_cap.window_pid, selected_title, selected_exe))) {
            out_err = "The consented window changed; select it again before recording";
            return false;
        }
        const bool expected_process = params.contains("expected_window_path") || params.contains("expected_window_creation_time");
        if (expected_process) {
            if (!expected_window || !params.contains("expected_window_path") || !params.contains("expected_window_creation_time")) {
                out_err = "The approved process identity is incomplete";
                return false;
            }
            flick::game::ProcessIdentity expected;
            expected.pid = g_cap.window_pid;
            expected.creation_time = params.value("expected_window_creation_time", 0ULL);
            if (!flick::game::from_utf8(params.value("expected_window_path", ""), expected.executable_path) ||
                !flick::game::same_process_identity(expected, process_identity)) {
                out_err = "The approved game process changed; refusing recording";
                return false;
            }
        }
        std::string full_path;
        if (!utf8_from_wide(process_identity.executable_path.c_str(), full_path)) {
            out_err = "Selected executable path cannot be represented safely";
            return false;
        }
        g_cap.target_exe = selected_exe;
        g_cap.target_title = selected_title;
        obs_data_t *w_settings = obs_data_create();
        obs_data_set_int(w_settings, "hwnd", static_cast<long long>(hwnd_raw));
        obs_data_set_int(w_settings, "pid", process_identity.pid);
        obs_data_set_int(w_settings, "creation_time", static_cast<long long>(process_identity.creation_time));
        obs_data_set_string(w_settings, "executable_path", full_path.c_str());
        g_cap.video_source = obs_source_create(flick::game::exact_window_source_id, "ExactWindowSource", w_settings, nullptr);
        obs_data_release(w_settings);
        if (!g_cap.video_source) {
            g_cap.fault_detail = "window_init_failed";
            out_err = "window_init_failed: Selected window could not be captured directly (protected or anti-cheat window)";
            return false;
        }
    } else {
        // Monitor capture
        std::vector<MonitorInfo> mons;
        EnumDisplayMonitors(nullptr, nullptr, EnumMonitorsProc, reinterpret_cast<LPARAM>(&mons));
        std::vector<std::string> ids;
        for (const auto &monitor : mons) ids.push_back(monitor.device_name);
        g_cap.monitor_index = static_cast<int>(flick::capture::select_monitor(ids, params.value("monitor_id", ""), g_cap.monitor_index));
        g_cap.monitor_id = mons[g_cap.monitor_index].device_name;
        const auto &mon_id = g_cap.monitor_id;
        std::cerr << "[CaptureHost] Configured monitor capture: mon_id=" << mon_id << ", index=" << g_cap.monitor_index << ", method=0 (Auto: DXGI with WGC fallback)" << std::endl;
        obs_data_t *m_settings = obs_data_create();
        if (!mon_id.empty()) {
            obs_data_set_string(m_settings, "monitor_id", mon_id.c_str());
        }
        obs_data_set_int(m_settings, "monitor", g_cap.monitor_index);
        obs_data_set_int(m_settings, "method", 0); // 0 = OBS Auto (DXGI Desktop Duplication with automatic WGC fallback)
        obs_data_set_bool(m_settings, "capture_cursor", true);
        g_cap.video_source = obs_source_create("monitor_capture", "DisplaySource", m_settings, nullptr);
        obs_data_release(m_settings);
    }

    if (!g_cap.video_source) {
        out_err = "Failed to create video capture source";
        return false;
    }
    // Fit the entire selected source into the negotiated canvas. Directly
    // outputting a 4K source onto a 720p canvas would crop its top-left corner.
    g_cap.video_scene = obs_scene_create("CaptureCanvas");
    obs_sceneitem_t *item = g_cap.video_scene ? obs_scene_add(g_cap.video_scene, g_cap.video_source) : nullptr;
    if (!item) {
        out_err = "Could not create the aspect-preserving capture canvas";
        return false;
    }
    struct vec2 bounds;
    vec2_set(&bounds, static_cast<float>(g_cap.width), static_cast<float>(g_cap.height));
    obs_sceneitem_set_bounds_type(item, OBS_BOUNDS_SCALE_INNER);
    obs_sceneitem_set_bounds(item, &bounds);
    obs_sceneitem_set_bounds_alignment(item, OBS_ALIGN_CENTER);
    obs_sceneitem_set_alignment(item, OBS_ALIGN_TOP | OBS_ALIGN_LEFT);
    obs_set_output_source(0, obs_scene_get_source(g_cap.video_scene));

    // Real process isolation is explicit and never falls back to device audio.
    g_cap.separated_audio = g_cap.audio_mode == "separated" && g_cap.enable_system_audio;
    if (g_cap.audio_mode != "separated" && g_cap.audio_mode != "systemfallback" && g_cap.audio_mode != "system_fallback") {
        out_err = "Unknown audio capture mode"; return false;
    }
    g_cap.game_audio_pid = g_cap.voice_audio_pid = 0;
    auto requested_pid = [&](const char *key) -> DWORD {
        return params.contains(key) && params[key].is_object() ? params[key].value("pid", 0u) : 0u;
    };
    if (g_cap.separated_audio) {
        if (!flick::audio::supported()) { out_err = "App audio requires Windows build 20348 or newer. Select System Audio explicitly if desired."; return false; }
        g_cap.game_audio_pid = requested_pid("game_audio"); g_cap.voice_audio_pid = requested_pid("voice_audio");
        if (!g_cap.game_audio_pid && !g_cap.voice_audio_pid) { out_err = "Select at least one app audio source in Settings"; return false; }
        if (g_cap.game_audio_pid && g_cap.voice_audio_pid &&
            (flick::audio::is_ancestor(g_cap.game_audio_pid, g_cap.voice_audio_pid) || flick::audio::is_ancestor(g_cap.voice_audio_pid, g_cap.game_audio_pid))) {
            out_err = "Game and Voice audio process trees overlap. Select distinct apps to avoid duplicate audio."; return false;
        }
    }
    const auto routing = flick::audio::routing(g_cap.separated_audio,
        g_cap.enable_system_audio && !g_cap.separated_audio, g_cap.game_audio_pid != 0, g_cap.voice_audio_pid != 0, g_cap.enable_mic);
    g_cap.track_names = routing.tracks;
    auto create_process = [&](const char *key, const char *name, uint32_t mask, int channel, obs_source_t *&source) {
        if (!mask) return true;
        const auto &identity = params.at(key);
        const DWORD pid = identity.value("pid", 0u);
        const auto birth = identity.value("creation_time", uint64_t{0});
        const auto path = identity.value("path", std::string{});
        if (!flick::audio::process_identity_valid(pid, birth, path)) { out_err = "App audio identity is incomplete; refresh and select the app again"; return false; }
        obs_data_t *settings = obs_data_create();
        obs_data_set_int(settings, "pid", pid); obs_data_set_int(settings, "birth", static_cast<int64_t>(birth)); obs_data_set_string(settings, "path", path.c_str());
        source = obs_source_create("flick_exact_process_audio", name, settings, nullptr);
        obs_data_release(settings);
        calldata_t status; calldata_init(&status);
        const bool attached = source && proc_handler_call(obs_source_get_proc_handler(source), "get_audio_status", &status) && calldata_bool(&status, "attached");
        calldata_free(&status);
        if (!attached) { out_err = std::string(name) + " could not attach to the exact selected process; refresh the source or choose System Audio explicitly"; return false; }
        obs_source_set_audio_mixers(source, mask); obs_set_output_source(channel, source); return true;
    };
    if (!create_process("game_audio", "Game Audio", routing.game, 3, g_cap.game_audio_source) ||
        !create_process("voice_audio", "Voice Audio", routing.voice, 4, g_cap.voice_audio_source)) return false;
    if (routing.system) {
        obs_data_t *settings = obs_data_create();
        obs_data_set_string(settings, "device_id", g_cap.system_device_id.c_str());
        g_cap.sys_audio_source = obs_source_create("wasapi_output_capture", "SystemAudio", settings, nullptr);
        obs_data_release(settings);
        if (!g_cap.sys_audio_source) { out_err = "System audio loopback source could not be created"; return false; }
        obs_source_set_audio_mixers(g_cap.sys_audio_source, routing.system); obs_set_output_source(1, g_cap.sys_audio_source);
    }
    if (g_cap.enable_mic) {
        obs_data_t *settings = obs_data_create();
        obs_data_set_string(settings, "device_id", g_cap.mic_device_id.c_str());
        g_cap.mic_audio_source = obs_source_create("wasapi_input_capture", "Microphone", settings, nullptr);
        obs_data_release(settings);
        if (!g_cap.mic_audio_source) { out_err = "Microphone source could not be created; disable mic or select an input"; return false; }
        obs_source_set_audio_mixers(g_cap.mic_audio_source, routing.microphone); obs_set_output_source(2, g_cap.mic_audio_source);
    }

    // Meters observe the sources created above; the Game meter follows the
    // exact-process Game Audio source when separated audio is in use.
    attach_meter(METER_SYSTEM, g_cap.sys_audio_source);
    attach_meter(METER_MIC, g_cap.mic_audio_source);
    attach_meter(METER_GAME, g_cap.game_audio_source);

    // Use vendor-specific settings from the pinned OBS 32.2.2 plugins.
    obs_data_t *v_settings = obs_data_create();
    obs_data_set_int(v_settings, "bitrate", g_cap.bitrate_kbps);
    const bool modern_nvenc = g_cap.encoder_id.rfind("obs_nvenc_", 0) == 0;
    obs_data_set_string(v_settings, "rate_control", modern_nvenc ? "cbr" : "CBR");
    obs_data_set_int(v_settings, "keyint_sec", 2);
    if (encoder.software) {
        obs_data_set_string(v_settings, "preset", "ultrafast");
        obs_data_set_string(v_settings, "tune", "zerolatency");
        obs_data_set_string(v_settings, "profile", "high");
        const std::string options = "threads=" + std::to_string(flick::capture::software_threads(std::thread::hardware_concurrency())) +
                                    " lookahead-threads=1";
        obs_data_set_string(v_settings, "x264opts", options.c_str());
    } else if (g_cap.encoder_id.rfind("h264_", 0) == 0) {
        obs_data_set_string(v_settings, "preset", "speed");
        obs_data_set_bool(v_settings, "pre_analysis", false);
    }
    g_cap.video_encoder = obs_video_encoder_create(encoder.id, "h264_enc", v_settings, nullptr);
    obs_data_release(v_settings);
    if (!g_cap.video_encoder) {
        retryable = true;
        out_err = std::string(encoder.name) + " could not create an encoder";
        return false;
    }
    obs_encoder_set_video(g_cap.video_encoder, obs_get_video());

    // 4. Audio Encoders for active tracks
    g_cap.audio_encoders.clear();
    for (size_t t = 0; t < g_cap.track_names.size(); ++t) {
        obs_data_t *a_settings = obs_data_create();
        obs_data_set_int(a_settings, "bitrate", 128);
        std::string a_name = "aac_track_" + std::to_string(t);
        obs_encoder_t *a_enc = obs_audio_encoder_create("ffmpeg_aac", a_name.c_str(), a_settings, static_cast<size_t>(t), nullptr);
        obs_data_release(a_settings);
        if (!a_enc) {
            out_err = "Could not create AAC audio encoder";
            return false;
        }
        obs_encoder_set_audio(a_enc, obs_get_audio());
        g_cap.audio_encoders.push_back(a_enc);
    }

    // 5. Replay Buffer Output
    obs_data_t *rb_settings = obs_data_create();
    obs_data_set_int(rb_settings, "max_time_sec", g_cap.duration_sec);
    obs_data_set_int(rb_settings, "max_size_mb", g_cap.buffer_mb);
    obs_data_set_string(rb_settings, "directory", g_cap.output_dir.c_str());
    obs_data_set_string(rb_settings, "format", "Clip_%CCYY-%MM-%DD_%hh-%mm-%ss");
    obs_data_set_string(rb_settings, "extension", "mkv");
    g_cap.replay_output = obs_output_create("replay_buffer", "ReplayBuffer", rb_settings, nullptr);
    obs_data_release(rb_settings);

    if (!g_cap.replay_output) {
        out_err = "Failed to create replay buffer output";
        return false;
    }

    obs_output_set_video_encoder(g_cap.replay_output, g_cap.video_encoder);
    for (size_t t = 0; t < g_cap.audio_encoders.size(); ++t) {
        obs_output_set_audio_encoder(g_cap.replay_output, g_cap.audio_encoders[t], static_cast<size_t>(t));
    }

    {
        std::lock_guard<std::mutex> lock(g_history_mutex);
        g_history.reset(g_cap.duration_sec, g_cap.buffer_mb, g_cap.fps);
        g_history_enabled = true;
        g_history_failed = false;
    }
    obs_output_add_packet_callback(g_cap.replay_output, on_replay_packet, nullptr);
    signal_handler_connect(obs_output_get_signal_handler(g_cap.replay_output), "saved", on_replay_saved, g_cap.replay_output);

    if (!obs_output_start(g_cap.replay_output)) {
        retryable = true;
        const char *obs_error = obs_output_get_last_error(g_cap.replay_output);
        out_err = std::string("Failed to start replay buffer: ") + (obs_error ? obs_error : "unknown OBS error");
        return false;
    }

    // The successful public registration is available through OBS's API.
    // OBS 32.2.2 returns orig_info.id here; an internal texture-to-memory
    // reroute stays within that vendor's hardware encoder and is not exposed.
    if (const char *selected_id = obs_encoder_get_id(g_cap.video_encoder)) {
        g_cap.encoder_id = selected_id;
        if (const auto *selected = flick::capture::find_encoder(g_cap.encoder_id)) {
            g_cap.encoder_name = selected->name;
            g_cap.software_fallback = selected->software;
        } else if (const char *name = obs_encoder_get_display_name(selected_id))
            g_cap.encoder_name = name;
    }
    const auto actual_width = obs_encoder_get_width(g_cap.video_encoder);
    const auto actual_height = obs_encoder_get_height(g_cap.video_encoder);
    struct obs_video_info actual_video = {};
    if (!actual_width || !actual_height || !obs_get_video_info(&actual_video) || !actual_video.fps_den) {
        retryable = true;
        out_err = "Encoder started without a valid output video profile";
        return false;
    }
    g_cap.width = static_cast<int>(actual_width);
    g_cap.height = static_cast<int>(actual_height);
    g_cap.fps = static_cast<int>(actual_video.fps_num / actual_video.fps_den);
    return true;
}

static json audio_configuration_json() {
    json sources = json::array();
    auto process = [&](const char *kind, obs_source_t *source, DWORD pid) {
        if (!source) return;
        calldata_t status; calldata_init(&status);
        const bool queried = proc_handler_call(obs_source_get_proc_handler(source), "get_audio_status", &status);
        const bool attached = queried && calldata_bool(&status, "attached");
        sources.push_back({{"kind", kind}, {"process_id", pid}, {"state", attached ? "Attached" : "Lost"},
                           {"signal_observed", queried && calldata_bool(&status, "signal_observed")}});
        calldata_free(&status);
    };
    process("Game", g_cap.game_audio_source, g_cap.game_audio_pid);
    process("Voice", g_cap.voice_audio_source, g_cap.voice_audio_pid);
    if (g_cap.sys_audio_source) sources.push_back({{"kind", "System"}, {"state", "Device loopback"}, {"signal_observed", false}});
    if (g_cap.mic_audio_source) sources.push_back({{"kind", "Microphone"}, {"state", "Input device"}, {"signal_observed", false}});
    return {{"audio_mode_requested", g_cap.audio_mode},
            {"audio_mode_actual", g_cap.separated_audio ? "Separated" : (g_cap.sys_audio_source ? "SystemFallback" : "NoSystemAudio")},
            {"audio_sources", sources}};
}

static json capture_configuration_json() {
    json result = {{"encoder", g_cap.encoder_id}, {"encoder_name", g_cap.encoder_name},
            {"software_fallback", g_cap.software_fallback}, {"width", g_cap.width},
            {"height", g_cap.height}, {"fps", g_cap.fps},
            {"system_audio_enabled", g_cap.enable_system_audio}, {"microphone_enabled", g_cap.enable_mic}};
    result.update(audio_configuration_json()); return result;
}

static bool start_capture_session(const json &params, std::string &out_err) {
    {
        std::lock_guard<std::mutex> lock(g_state_mutex);
        if (g_cap.state != CaptureState::Off && g_cap.state != CaptureState::Faulted) {
            out_err = "Capture is already active or transitioning";
            return false;
        }
        g_cap.state = CaptureState::Starting;
        g_cap.has_usable_video_frame = false;
        g_cap.last_usable_frame_ms = 0;
        g_cap.usable_frame_generation = 0;
        g_cap.hidden_frame_generation = 0;
        g_cap.fault_detail.clear();
    }
    try {
        cleanup_capture_resources();
        const std::string requested = params.value("encoder", "auto");
        const bool allow_software = params.value("allow_software_fallback", true);
        const flick::capture::Profile profile{params.value("width", 1920), params.value("height", 1080),
                                              params.value("fps", 30), params.value("bitrate_kbps", 15000)};
        // Validate before OBS initialization, including unknown explicit IDs, and
        // bootstrap with the first planned candidate's profile to avoid an
        // unnecessary obs_reset_video teardown/reinit on cold start.
        const auto bootstrap = flick::capture::bootstrap_profile(requested, allow_software, profile);
        const int duration = params.value("duration_sec", 30), buffer = params.value("buffer_mb", 256);
        flick::capture::validate_replay_limits(duration, buffer);
        bool obs_ready = g_obs_initialized.load() || ensure_obs_init(bootstrap.width, bootstrap.height, bootstrap.fps);
        if (!obs_ready && allow_software) {
            const auto cpu_bootstrap = flick::capture::profile_for(*flick::capture::find_encoder("obs_x264"), profile);
            if (cpu_bootstrap.width != bootstrap.width || cpu_bootstrap.height != bootstrap.height || cpu_bootstrap.fps != bootstrap.fps) {
                obs_ready = ensure_obs_init(cpu_bootstrap.width, cpu_bootstrap.height, cpu_bootstrap.fps);
            }
        }
        if (!obs_ready) {
            out_err = "OBS D3D11 capture initialization failed. Install current GPU drivers and the Microsoft Visual C++ v14 x64 runtime; Windows graphics support is required.";
            internal_stop_capture("initialization_failed");
            return false;
        }
        std::vector<std::string> registered;
        const char *id = nullptr;
        for (size_t index = 0; obs_enum_encoder_types(index, &id); ++index) {
            const char *codec = obs_get_encoder_codec(id);
            if (obs_get_encoder_type(id) == OBS_ENCODER_VIDEO && codec && std::string(codec) == "h264")
                registered.emplace_back(id);
        }
        const auto options = flick::capture::candidates(requested, allow_software, registered);
        if (options.empty()) {
            out_err = "No requested H.264 encoder is registered. Update GPU drivers or enable the CPU compatibility fallback.";
            internal_stop_capture("no_encoder");
            return false;
        }
        std::string failures;
        const bool started = flick::capture::start_candidates(options, [&](const flick::capture::Encoder &encoder) {
            const auto actual = flick::capture::profile_for(encoder, profile);
            bool retryable = false;
            std::string error;
            if (start_capture_attempt(params, encoder, actual, retryable, error)) return flick::capture::Attempt::started;
            if (!failures.empty()) failures += "; ";
            failures += std::string(encoder.id) + ": " + error;
            return retryable ? flick::capture::Attempt::retryable_failure : flick::capture::Attempt::fatal_failure;
        }, cleanup_capture_resources);
        if (!started) {
            out_err = "Capture could not start. " + failures;
            internal_stop_capture("start_failed");
            return false;
        }
        g_cap.start_time = std::chrono::steady_clock::now();
        g_cap.stall_tracking = false;
        {
            std::lock_guard<std::mutex> lock(g_state_mutex);
            g_cap.state = CaptureState::Buffering;
            g_cap.is_armed = false;
        }
        auto configured = capture_configuration_json();
        send_event("capture_configured", configured);
        configured["state"] = "Buffering";
        configured["target"] = g_cap.target_type;
        configured["duration_sec"] = g_cap.duration_sec;
        configured["tracks"] = g_cap.track_names;
        send_event("state_changed", configured);
        return true;
    } catch (const std::exception &error) {
        out_err = std::string("Capture could not start: ") + error.what();
        internal_stop_capture("configuration_failed");
        return false;
    }
}

// Release OBS worker/output resources without holding g_state_mutex: saved
// callbacks need that mutex, including callbacks already in flight at stop.
static void cleanup_capture_resources() {
    // Keep an accepted save's callback connected while its mux finishes.
    // Command handling is serialized; workers may settle the request while
    // this bounded wait owns neither the state nor the OBS signal mutex.
    auto save_deadline = std::chrono::steady_clock::now();
    {
        std::lock_guard<std::mutex> lock(g_state_mutex);
        if (g_cap.save.pending()) save_deadline = g_cap.pending_save_start + std::chrono::seconds(30);
    }
    for (;;) {
        bool pending = false;
        { std::lock_guard<std::mutex> lock(g_state_mutex); pending = g_cap.save.pending(); }
        if (!pending || std::chrono::steady_clock::now() >= save_deadline) break;
        std::this_thread::sleep_for(std::chrono::milliseconds(20));
    }
    obs_output_t *output = nullptr;
    std::string failed_save;
    {
        std::lock_guard<std::mutex> lock(g_state_mutex);
        failed_save = g_cap.save.fail_pending();
        g_cap.is_armed = false;
        output = g_cap.replay_output;
        g_cap.replay_output = nullptr;
    }
    if (!failed_save.empty())
        send_event("save_failed", {{"save_id", failed_save}, {"reason", "Replay save did not finish before capture stopped"}});
    {
        std::lock_guard<std::mutex> lock(g_history_mutex);
        g_history_enabled = false;
    }
    if (output) {
        // OBS removes packet callbacks under the callback-list mutex, waiting
        // for this metadata observer without the state/history locks held.
        obs_output_remove_packet_callback(output, on_replay_packet, nullptr);
        // In OBS 32.2.2, disconnect takes the same per-signal mutex that is
        // held while callbacks execute. From this command thread it waits
        // for any in-flight saved callback before the local owner is freed.
        signal_handler_disconnect(obs_output_get_signal_handler(output), "saved", on_replay_saved, output);
        obs_output_stop(output);
        auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(2000);
        while (obs_output_active(output) && std::chrono::steady_clock::now() < deadline)
            std::this_thread::sleep_for(std::chrono::milliseconds(20));
        if (obs_output_active(output)) {
            std::cerr << "Replay buffer stop deadline exceeded, forcing stop" << std::endl;
            obs_output_force_stop(output);
        }
        obs_output_release(output);
    }
    {
        std::lock_guard<std::mutex> lock(g_history_mutex);
        g_history.reset(30, 256, 30);
        g_history_failed = false;
    }

    if (g_cap.video_encoder) {
        obs_encoder_release(g_cap.video_encoder);
        g_cap.video_encoder = nullptr;
    }

    for (auto *a_enc : g_cap.audio_encoders) {
        obs_encoder_release(a_enc);
    }
    g_cap.audio_encoders.clear();

    // Meters hold weak source references; remove them before the sources.
    detach_meters();

    // OBS dereferences its engine even when setting a null source. Idle stop,
    // first-start cleanup and an initialization failure have no live engine.
    if (g_obs_initialized) {
        obs_set_output_source(0, nullptr);
        obs_set_output_source(1, nullptr);
        obs_set_output_source(2, nullptr);
        obs_set_output_source(3, nullptr);
        obs_set_output_source(4, nullptr);
    }

    if (g_cap.sys_audio_source) {
        obs_source_release(g_cap.sys_audio_source);
        g_cap.sys_audio_source = nullptr;
    }

    if (g_cap.game_audio_source) { obs_source_release(g_cap.game_audio_source); g_cap.game_audio_source = nullptr; }
    if (g_cap.voice_audio_source) { obs_source_release(g_cap.voice_audio_source); g_cap.voice_audio_source = nullptr; }
    g_cap.game_audio_pid = g_cap.voice_audio_pid = 0;
    g_cap.separated_audio = false;
    if (g_cap.mic_audio_source) {
        obs_source_release(g_cap.mic_audio_source);
        g_cap.mic_audio_source = nullptr;
    }

    if (g_cap.video_scene) {
        obs_scene_release(g_cap.video_scene);
        g_cap.video_scene = nullptr;
    }

    if (g_cap.video_source) {
        obs_source_release(g_cap.video_source);
        g_cap.video_source = nullptr;
    }

    // Capture plugins destroy textures asynchronously. Finish those releases
    // before a retry changes the video canvas/device resources.
    if (g_obs_initialized) obs_wait_for_destroy_queue();

    {
        std::lock_guard<std::mutex> lock(g_state_mutex);
        g_cap.save.reset();
        g_cap.has_usable_video_frame = false;
        g_cap.last_usable_frame_ms = 0;
        g_cap.usable_frame_generation = 0;
        g_cap.hidden_frame_generation = 0;
    }

    g_cap.encoder_id.clear();
    g_cap.encoder_name.clear();
    g_cap.software_fallback = false;
}

// Stop is called by the command reader, never while holding g_state_mutex.
static void internal_stop_capture(const std::string &reason) {
    bool transitioning = false;
    {
        std::lock_guard<std::mutex> lock(g_state_mutex);
        transitioning = g_cap.state != CaptureState::Off;
        if (transitioning) g_cap.state = CaptureState::Stopping;
        g_cap.is_armed = false;
    }
    if (transitioning) send_event("state_changed", {{"state", "Stopping"}, {"reason", reason}});
    cleanup_capture_resources();
    {
        std::lock_guard<std::mutex> lock(g_state_mutex);
        g_cap.state = CaptureState::Off;
        g_cap.is_armed = false;
        g_cap.has_usable_video_frame = false;
        g_cap.last_usable_frame_ms = 0;
        g_cap.usable_frame_generation = 0;
        g_cap.hidden_frame_generation = 0;
        g_cap.fault_detail.clear();
    }

    json d;
    d["state"] = "Off";
    d["reason"] = reason;
    send_event("state_changed", d);
}

struct WindowSourceStatus {
    bool queried = false;
    bool terminal = false;
    bool init_failed = false;
    bool has_usable_video_frame = false;
    bool capture_produced_frame = false;
    uint64_t last_usable_frame_ms = 0;
    uint64_t usable_frame_generation = 0;
};

static uint64_t steady_now_u64_ms() {
    const long long now = steady_ms();
    return now > 0 ? static_cast<uint64_t>(now) : 0;
}

static uint64_t retained_buffer_ms(int duration_sec, double history_seconds) {
    const double bounded = (std::max)(0.0, (std::min)(static_cast<double>(duration_sec), history_seconds));
    return static_cast<uint64_t>(bounded * 1000.0);
}

static WindowSourceStatus query_window_source_status() {
    WindowSourceStatus result;
    if (g_cap.target_type != "window" || !g_cap.video_source) return result;
    if (proc_handler_t *ph = obs_source_get_proc_handler(g_cap.video_source)) {
        calldata_t status;
        calldata_init(&status);
        if (proc_handler_call(ph, "get_window_status", &status)) {
            result.queried = true;
            result.terminal = calldata_bool(&status, "terminal");
            result.init_failed = calldata_bool(&status, "init_failed");
            result.has_usable_video_frame = calldata_bool(&status, "has_usable_video_frame");
            result.capture_produced_frame = calldata_bool(&status, "capture_produced_frame");
            const long long last_ms = calldata_int(&status, "last_usable_frame_ms");
            const long long generation = calldata_int(&status, "usable_frame_generation");
            result.last_usable_frame_ms = last_ms > 0 ? static_cast<uint64_t>(last_ms) : 0;
            result.usable_frame_generation = generation > 0 ? static_cast<uint64_t>(generation) : 0;
        }
        calldata_free(&status);
    }
    return result;
}

static bool refresh_video_readiness(TargetAvailability availability, bool &source_has_dimensions,
                                    uint32_t &source_width, uint32_t &source_height,
                                    WindowSourceStatus *out_window_status = nullptr) {
    source_width = g_cap.video_source ? obs_source_get_width(g_cap.video_source) : 0;
    source_height = g_cap.video_source ? obs_source_get_height(g_cap.video_source) : 0;
    source_has_dimensions = source_width > 0 && source_height > 0;
    if (g_cap.target_type == "window") {
        const auto ws = query_window_source_status();
        if (out_window_status) *out_window_status = ws;
        if (ws.queried) {
            g_cap.has_usable_video_frame = ws.has_usable_video_frame;
            g_cap.last_usable_frame_ms = ws.last_usable_frame_ms;
            if (ws.usable_frame_generation > g_cap.usable_frame_generation) {
                g_cap.usable_frame_generation = ws.usable_frame_generation;
            }
        } else {
            g_cap.has_usable_video_frame = false;
            g_cap.last_usable_frame_ms = 0;
        }
    } else if (g_cap.target_type == "monitor") {
        if (availability == TargetAvailability::Available && source_has_dimensions) {
            g_cap.has_usable_video_frame = true;
            g_cap.last_usable_frame_ms = steady_now_u64_ms();
        }
    }
    return source_has_dimensions && g_cap.has_usable_video_frame;
}

static bool is_awaiting_restore_frame(TargetAvailability availability, uint32_t width, uint32_t height,
                                      bool capture_produced_frame) {
    return g_cap.target_type == "window" &&
           g_cap.state == CaptureState::Paused &&
           availability == TargetAvailability::Available &&
           !flick::capture::can_exit_paused_after_restore(
               /*visible=*/true,
               g_cap.usable_frame_generation,
               g_cap.hidden_frame_generation,
               width,
               height,
               capture_produced_frame);
}

static void refresh_window_pause_invalidation(bool target_temporarily_hidden) {
    g_cap.hidden_frame_generation = g_cap.usable_frame_generation;
    if (target_temporarily_hidden && g_cap.target_type == "window" && g_cap.video_source) {
        if (proc_handler_t *ph = obs_source_get_proc_handler(g_cap.video_source)) {
            calldata_t cd;
            calldata_init(&cd);
            (void)proc_handler_call(ph, "invalidate_for_pause", &cd);
            calldata_free(&cd);
        }
    }
}

// Save replay buffer request
// `duplicate` is set when save_id names the save already in flight; the caller
// must not emit save_failed for it, or the client would settle a live save.
static bool trigger_save_replay(const std::string &save_id, const std::string &, bool temp,
                                std::string &out_err, bool &duplicate) {
    std::lock_guard<std::mutex> lock(g_state_mutex);
    duplicate = g_cap.save.pending() && g_cap.save.id() == save_id;
    if (!g_cap.replay_output || !obs_output_active(g_cap.replay_output)) {
        out_err = "Replay buffer is not active";
        return false;
    }

    const auto availability = selected_target_availability(/*require_visible=*/false, out_err);
    if (availability == TargetAvailability::Lost) {
        g_cap.state = CaptureState::Faulted;
        g_cap.is_armed = false;
        g_cap.fault_detail = out_err;
        send_event("fault", {{"reason", out_err}});
        return false;
    }
    bool source_has_dimensions = false;
    uint32_t source_width = 0;
    uint32_t source_height = 0;
    WindowSourceStatus window_status;
    (void)refresh_video_readiness(availability, source_has_dimensions, source_width, source_height, &window_status);
    if (g_cap.target_type == "window" && window_status.terminal) {
        out_err = window_status.init_failed
            ? "Selected window could not be captured directly (protected or anti-cheat window)"
            : "Selected window was closed or could no longer be captured; reselect a visible window";
        g_cap.state = CaptureState::Faulted;
        g_cap.is_armed = false;
        g_cap.fault_detail = window_status.init_failed ? "window_init_failed" : out_err;
        send_event("fault", {{"reason", out_err}, {"fault_detail", g_cap.fault_detail}});
        return false;
    }
    const bool target_temporarily_hidden = availability == TargetAvailability::TemporarilyHidden;
    if (flick::capture::should_refresh_pause_invalidation(
            g_cap.state == CaptureState::Paused,
            /*next_paused=*/g_cap.state == CaptureState::Paused && target_temporarily_hidden,
            target_temporarily_hidden,
            g_cap.usable_frame_generation,
            g_cap.hidden_frame_generation)) {
        refresh_window_pause_invalidation(target_temporarily_hidden);
    }
    const bool awaiting_restore_frame = is_awaiting_restore_frame(
        availability, source_width, source_height,
        window_status.queried && window_status.capture_produced_frame);
    const auto history = replay_snapshot();
    const uint64_t now_ms = steady_now_u64_ms();
    const uint64_t retained_ms = retained_buffer_ms(g_cap.duration_sec, history.seconds);
    if (!flick::capture::can_save_replay(target_temporarily_hidden, source_has_dimensions,
                                         g_cap.has_usable_video_frame, history.save_ready,
                                         now_ms, g_cap.last_usable_frame_ms, retained_ms,
                                         awaiting_restore_frame)) {
        out_err = (target_temporarily_hidden || awaiting_restore_frame) &&
                  g_cap.has_usable_video_frame && history.save_ready
            ? "No genuine gameplay video remains in the replay buffer; return to the selected window to resume capture"
            : "No decodable replay video is retained yet; wait for the selected source to produce video";
        return false;
    }

    if (!flick::capture::valid_save_id(save_id)) {
        out_err = "Save ID must contain 1 to 128 letters, digits, dashes or underscores";
        return false;
    }
    if (g_cap.save.pending()) {
        out_err = "A save request is already in progress";
        return false;
    }
    if (temp) {
        std::error_code rewind_error;
        const auto rewind_dir = rewind_directory();
        if (rewind_dir.empty() ||
            (!std::filesystem::create_directories(rewind_dir, rewind_error) && rewind_error)) {
            out_err = "Unable to create the Rewind folder";
            return false;
        }
    }
    if (!g_cap.save.begin(save_id)) {
        out_err = "Previous replay save failed; restart capture before saving again";
        return false;
    }
    g_cap.pending_save_start = std::chrono::steady_clock::now();
    g_cap.pending_save_walltime = std::filesystem::file_time_type::clock::now();
    g_cap.pending_save_temp = temp;
    // Name the clip after what was on screen: the selected window, or for a
    // monitor target the foreground window at the moment of the save.
    g_cap.pending_save_exe = g_cap.target_exe;
    g_cap.pending_save_title = g_cap.target_title;
    if (g_cap.target_type == "monitor") {
        g_cap.pending_save_exe.clear();
        g_cap.pending_save_title.clear();
        if (HWND foreground = GetForegroundWindow()) {
            struct dstr title = {}, executable = {};
            ms_get_window_title(&title, foreground);
            ms_get_window_exe(&executable, foreground);
            g_cap.pending_save_title = title.array ? title.array : "";
            g_cap.pending_save_exe = executable.array ? executable.array : "";
            dstr_free(&title); dstr_free(&executable);
        }
    }

    proc_handler_t *ph = obs_output_get_proc_handler(g_cap.replay_output);
    calldata_t cd;
    calldata_init(&cd);
    bool accepted = ph && proc_handler_call(ph, "save", &cd);
    calldata_free(&cd);
    if (!accepted) {
        g_cap.save.complete(save_id);
        out_err = "Replay buffer did not accept save operation";
        return false;
    }
    return true;
}

// Status query
static json get_current_status() {
    std::lock_guard<std::mutex> lock(g_state_mutex);
    json j;
    std::string fault_reason;

    // A driver/encoder may fail after obs_output_start accepted the pipeline.
    // Do not advance an inactive output to Armed just because time elapsed.
    if ((g_cap.state == CaptureState::Buffering || g_cap.state == CaptureState::Armed || g_cap.state == CaptureState::Paused) &&
        (!g_cap.replay_output || !obs_output_active(g_cap.replay_output))) {
        g_cap.state = CaptureState::Faulted;
        g_cap.is_armed = false;
        fault_reason = "capture_output_stopped";
        const char *detail = g_cap.replay_output ? obs_output_get_last_error(g_cap.replay_output) : nullptr;
        g_cap.fault_detail = detail && *detail ? detail : "Capture output stopped unexpectedly; check GPU drivers or try CPU compatibility mode";
        send_event("fault", {{"reason", g_cap.fault_detail}});
    }

    std::string target_error;
    bool target_valid = true;
    bool target_temporarily_hidden = false;
    bool source_has_dimensions = false;
    bool source_ready = false;
    bool awaiting_restore_frame = false;
    uint32_t source_width = 0;
    uint32_t source_height = 0;
    auto capturing = [&] { return g_cap.state == CaptureState::Buffering || g_cap.state == CaptureState::Armed || g_cap.state == CaptureState::Paused; };
    if (capturing()) {
        const auto availability = selected_target_availability(/*require_visible=*/false, target_error);
        target_valid = availability != TargetAvailability::Lost;
        target_temporarily_hidden = availability == TargetAvailability::TemporarilyHidden;
        WindowSourceStatus window_status;
        source_ready = refresh_video_readiness(availability, source_has_dimensions, source_width, source_height, &window_status);
        awaiting_restore_frame = is_awaiting_restore_frame(
            availability, source_width, source_height,
            window_status.queried && window_status.capture_produced_frame);
        if (awaiting_restore_frame) {
            source_ready = false;
        }

        const auto now = std::chrono::steady_clock::now();
        bool stalled = false;
        if (target_temporarily_hidden) {
            // Do not increment or trigger the 0x0 stall timer while Alt-Tabbed/minimized/cloaked.
            g_cap.stall_tracking = false;
        } else if (source_ready) {
            g_cap.stall_tracking = false;
        } else {
            if (!g_cap.stall_tracking) {
                g_cap.stall_tracking = true;
                g_cap.stall_since = now;
            }
            stalled = (now - g_cap.stall_since > std::chrono::seconds(10));
        }

        if (!target_valid || window_status.terminal || stalled) {
            g_cap.state = CaptureState::Faulted;
            g_cap.is_armed = false;
            fault_reason = "capture_target_lost";
            if (target_error.empty()) {
                target_error = window_status.init_failed
                    ? "Selected window could not be captured directly (protected or anti-cheat window)"
                    : "Selected source did not produce video; reselect a visible source or check graphics support";
            }
            const bool init_failed = g_cap.target_type == "window" && window_status.init_failed;
            g_cap.fault_detail = init_failed ? "window_init_failed" : target_error;
            send_event("fault", {{"reason", target_error}, {"fault_detail", g_cap.fault_detail}});
        }
    }
    if (capturing() && g_cap.separated_audio) {
        const auto audio = audio_configuration_json();
        for (const auto &source : audio["audio_sources"]) if (source.value("state", "") == "Lost") {
            g_cap.state = CaptureState::Faulted;
            g_cap.is_armed = false;
            fault_reason = "capture_audio_source_lost";
            g_cap.fault_detail = "A selected app audio process exited or stopped. Replay stopped; refresh the audio selection.";
            send_event("fault", {{"reason", g_cap.fault_detail}});
            break;
        }
    }
    const auto history = replay_snapshot();
    {
        std::lock_guard<std::mutex> history_lock(g_history_mutex);
        if (capturing() && g_history_failed) {
            g_cap.state = CaptureState::Faulted;
            g_cap.is_armed = false;
            fault_reason = "capture_buffer_tracking_failed";
            g_cap.fault_detail = "Replay buffer tracking failed; restart capture";
            send_event("fault", {{"reason", g_cap.fault_detail}});
        }
    }
    const uint64_t now_ms = steady_now_u64_ms();
    const uint64_t retained_ms = retained_buffer_ms(g_cap.duration_sec, history.seconds);
    const auto readiness = flick::capture::evaluate_capture_readiness(
        target_temporarily_hidden, source_has_dimensions, g_cap.has_usable_video_frame, history.save_ready,
        now_ms, g_cap.last_usable_frame_ms, retained_ms, awaiting_restore_frame);
    if (capturing()) {
        const auto next_state =
            readiness.next_state == flick::capture::ReadinessState::Paused ? CaptureState::Paused :
            readiness.next_state == flick::capture::ReadinessState::Armed ? CaptureState::Armed :
            CaptureState::Buffering;
        g_cap.is_armed = readiness.is_armed;
        if (flick::capture::should_refresh_pause_invalidation(
                g_cap.state == CaptureState::Paused,
                next_state == CaptureState::Paused,
                target_temporarily_hidden,
                g_cap.usable_frame_generation,
                g_cap.hidden_frame_generation)) {
            refresh_window_pause_invalidation(target_temporarily_hidden);
        }
        if (g_cap.state != next_state) {
            g_cap.state = next_state;
            send_event("state_changed", {{"state", state_to_string(next_state)}});
        }
    }

    const double buffered = capturing() && readiness.has_retained_video ? (std::min)(static_cast<double>(g_cap.duration_sec), history.seconds) : 0.0;
    if (g_cap.save.pending() &&
        std::chrono::steady_clock::now() - g_cap.pending_save_start > std::chrono::seconds(30)) {
        const auto expired_id = g_cap.save.fail_pending();
        g_cap.state = CaptureState::Faulted;
        g_cap.is_armed = false;
        fault_reason = "capture_save_timed_out";
        g_cap.fault_detail = "Replay save timed out after 30 seconds; capture stopped to protect save identity";
        send_event("save_failed", {{"reason", g_cap.fault_detail}, {"save_id", expired_id}});
    }
    j["buffered_sec"] = buffered;
    j["max_sec"] = g_cap.duration_sec;
    j["target_type"] = g_cap.target_type;
    j.update(capture_configuration_json());
    j["buffered_duration_estimated"] = true;
    j["buffer_tracking_limited"] = history.tracking_limited;
    j["tracks"] = g_cap.track_names;
    j["target_valid"] = target_valid;

    j["state"] = state_to_string(g_cap.state);
    j["is_armed"] = g_cap.is_armed.load();
    j["save_ready"] = capturing() && readiness.save_ready;
    if (!fault_reason.empty()) j["fault_reason"] = fault_reason;
    if (!g_cap.fault_detail.empty()) j["fault_detail"] = g_cap.fault_detail;

    // Process memory usage (private bytes)
    PROCESS_MEMORY_COUNTERS_EX pmc;
    if (GetProcessMemoryInfo(GetCurrentProcess(), (PROCESS_MEMORY_COUNTERS*)&pmc, sizeof(pmc))) {
        j["private_bytes"] = pmc.PrivateUsage;
        j["working_set"] = pmc.WorkingSetSize;
    }

    return j;
}

// Main entry point
int main(int argc, char **argv) {
    if (HMODULE user32 = GetModuleHandleW(L"user32.dll")) {
        using SetProcessDpiAwarenessContextFn = BOOL(WINAPI *)(HANDLE);
        if (auto setDpi = reinterpret_cast<SetProcessDpiAwarenessContextFn>(
                GetProcAddress(user32, "SetProcessDpiAwarenessContext"))) {
            setDpi(reinterpret_cast<HANDLE>(static_cast<intptr_t>(-4))); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        } else {
            SetProcessDPIAware();
        }
    }

    HDESK hDefaultDesk = OpenDesktopW(L"default", 0, FALSE, GENERIC_ALL);
    if (hDefaultDesk) {
        SetThreadDesktop(hDefaultDesk);
        CloseDesktop(hDefaultDesk);
    }

    const auto bin_dir = runtime_bin_directory();
    if (bin_dir.empty() || !SetCurrentDirectoryW(bin_dir.c_str())) {
        std::cerr << "Unable to locate local OBS runtime directory" << std::endl;
        return 2;
    }

    // Start background stdin reader
    std::string line;
    while (std::getline(std::cin, line)) {
        if (line.empty()) continue;

        // Declared outside the try so the catch-all reply keeps the request id
        // and a save that threw is still reported as failed.
        std::string id;
        std::string cmd;
        std::string save_id;
        bool save_reported = false;
        try {
            json req = json::parse(line);
            id = req.value("id", "");
            cmd = req.value("cmd", "");

            if (cmd == "ping") {
                send_response(id, true, "pong");
            }
            else if (cmd == "get_capabilities") {
                send_response(id, true, {{"protocol_version", 2}, {"diagnostic_no_system_audio", true},
                                         {"source_identity_binding", true}, {"exact_process_audio", flick::audio::supported()},
                                         {"exact_window_binding", true}});
            }
            else if (cmd == "enum_targets") {
                // Windows
                std::vector<WindowInfo> wins;
                enumerate_all_windows(wins);
                json jwins = json::array();
                for (const auto &w : wins) {
                    jwins.push_back({
                        {"hwnd", w.hwnd},
                        {"title", w.title},
                        {"pid", w.pid},
                        {"exe", w.exe_name},
                        {"exe_path", w.executable_path},
                        {"executable_path", w.executable_path},
                        {"process_creation_time", w.creation_time},
                        {"width", w.width},
                        {"height", w.height}
                    });
                }

                // Monitors
                std::vector<MonitorInfo> mons;
                EnumDisplayMonitors(nullptr, nullptr, EnumMonitorsProc, reinterpret_cast<LPARAM>(&mons));
                json jmons = json::array();
                for (const auto &m : mons) {
                    jmons.push_back({
                        {"index", m.index},
                        {"device", m.device_name},
                        {"width", m.width},
                        {"height", m.height},
                        {"primary", m.is_primary}
                    });
                }

                json res;
                res["windows"] = jwins;
                res["monitors"] = jmons;
                send_response(id, true, res);
            }
            else if (cmd == "start_capture") {
                json params = req.value("params", json::object());
                std::string err;
                if (start_capture_session(params, err)) {
                    auto configured = capture_configuration_json();
                    configured["status"] = "Buffering";
                    send_response(id, true, configured);
                } else {
                    send_response(id, false, nullptr, err);
                }
            }
            else if (cmd == "save_replay") {
                json params = req.value("params", json::object());
                save_id = params.value("save_id", "clip");
                std::string prefix = params.value("prefix", "Clip");
                const bool temp = params.value("temp", false);
                std::string err;
                bool duplicate = false;
                if (trigger_save_replay(save_id, prefix, temp, err, duplicate)) {
                    save_reported = true;
                    send_response(id, true, {{"save_id", save_id}, {"status", "saving"}, {"temp", temp}});
                } else {
                    save_reported = true;
                    send_response(id, false, nullptr, err);
                    // Every rejected save also gets a terminal event, so a client
                    // whose request timed out still settles it.
                    if (!duplicate) send_event("save_failed", {{"save_id", save_id}, {"reason", err}});
                }
                if (g_cap.state == CaptureState::Faulted)
                    internal_stop_capture(g_cap.fault_detail == "window_init_failed" ? "window_init_failed" : "capture_target_lost");
            }
            else if (cmd == "get_status") {
                json st = get_current_status();
                send_response(id, true, st);
                if (g_cap.state == CaptureState::Faulted) {
                    // Do not leave an actively encoding source behind a faulted UI.
                    internal_stop_capture(st.value("fault_reason", "capture_fault"));
                }
            }
            else if (cmd == "set_meters") {
                json params = req.value("params", json::object());
                const bool enabled = params.value("enabled", false);
                set_meters_enabled(enabled);
                send_response(id, true, {{"enabled", enabled}});
            }
            else if (cmd == "stop_capture") {
                internal_stop_capture("user_requested");
                send_response(id, true, {{"status", "Off"}});
            }
            else if (cmd == "shutdown") {
                set_meters_enabled(false);
                internal_stop_capture("shutdown");
                if (g_obs_initialized) {
                    obs_shutdown();
                    g_obs_initialized = false;
                }
                send_response(id, true, {{"status", "shutdown_complete"}});
                break;
            }
            else {
                send_response(id, false, nullptr, "Unknown command: " + cmd);
            }
            emit_silence_transitions();
        }
        catch (const std::exception &ex) {
            const std::string err = std::string("JSON parse/exec error: ") + ex.what();
            send_response(id, false, nullptr, err);
            if (cmd == "save_replay" && !save_reported && flick::capture::valid_save_id(save_id)) {
                bool in_flight = false;
                {
                    std::lock_guard<std::mutex> lock(g_state_mutex);
                    in_flight = g_cap.save.pending() && g_cap.save.id() == save_id;
                }
                if (!in_flight) send_event("save_failed", {{"save_id", save_id}, {"reason", err}});
            }
        }
    }

    // Clean exit. The meter thread must be joined before static destruction.
    set_meters_enabled(false);
    if (g_obs_initialized) {
        cleanup_capture_resources();
        obs_shutdown();
        g_obs_initialized = false;
    }
    return 0;
}
