#pragma once

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <deque>
#include <stdexcept>
#include <string>
#include <vector>

namespace flick::capture {

struct Encoder {
    const char *id;
    const char *name;
    bool software;
};

// OBS Studio 32.2.2: obs-nvenc/nvenc.c, obs-qsv11/obs-qsv11.c,
// obs-ffmpeg/texture-amf.cpp, obs-ffmpeg/obs-ffmpeg-nvenc.c, obs-x264/obs-x264.c.
// "soft"/"fallback" vendor IDs still encode on hardware, using CPU-memory input.
// jim_nvenc is accepted for older configurations only when actually registered.
inline constexpr std::array<Encoder, 11> encoders{{
    {"obs_nvenc_h264_tex", "NVIDIA NVENC H.264", false},
    {"obs_qsv11_v2", "Intel Quick Sync H.264", false},
    {"h264_texture_amf", "AMD AMF H.264", false},
    {"obs_nvenc_h264_soft", "NVIDIA NVENC H.264 (compatibility)", false},
    {"obs_qsv11_soft_v2", "Intel Quick Sync H.264 (compatibility)", false},
    {"h264_fallback_amf", "AMD AMF H.264 (compatibility)", false},
    {"ffmpeg_nvenc", "NVIDIA NVENC H.264 (FFmpeg)", false},
    {"obs_qsv11", "Intel Quick Sync H.264 (legacy)", false},
    {"obs_qsv11_soft", "Intel Quick Sync H.264 (legacy compatibility)", false},
    {"jim_nvenc", "NVIDIA NVENC H.264 (legacy)", false},
    {"obs_x264", "CPU x264 H.264", true},
}};

inline const Encoder *find_encoder(const std::string &id) {
    for (const auto &encoder : encoders)
        if (id == encoder.id) return &encoder;
    return nullptr;
}

inline std::vector<Encoder> candidates(const std::string &requested, bool allow_software,
                                       const std::vector<std::string> &registered) {
    if (requested != "auto" && !find_encoder(requested))
        throw std::invalid_argument("Unknown H.264 encoder. Choose auto or a supported NVIDIA, Intel, AMD or obs_x264 encoder ID.");
    if (requested == "obs_x264" && !allow_software)
        throw std::invalid_argument("CPU encoding is disabled by allow_software_fallback=false.");
    std::vector<Encoder> result;
    for (const auto &encoder : encoders) {
        if (std::find(registered.begin(), registered.end(), encoder.id) == registered.end()) continue;
        if (encoder.software ? allow_software : requested == "auto" || requested == encoder.id)
            result.push_back(encoder);
    }
    return result;
}

struct Profile { int width; int height; int fps; int bitrate_kbps; };

inline Profile profile_for(const Encoder &encoder, Profile requested) {
    if (requested.width < 320 || requested.width > 7680 || requested.height < 240 || requested.height > 4320 ||
        requested.width % 2 || requested.height % 2 || requested.fps < 1 || requested.fps > 120 ||
        requested.bitrate_kbps < 100 || requested.bitrate_kbps > 200000)
        throw std::invalid_argument("Unsupported capture dimensions, frame rate or bitrate.");
    if (!encoder.software) return requested;
    const double scale = (std::min)({1.0, 1280.0 / requested.width, 720.0 / requested.height});
    requested.width = (std::max)(2, static_cast<int>(std::floor(requested.width * scale)) & ~1);
    requested.height = (std::max)(2, static_cast<int>(std::floor(requested.height * scale)) & ~1);
    requested.fps = (std::min)(requested.fps, 30);
    requested.bitrate_kbps = (std::min)(requested.bitrate_kbps, 6000);
    return requested;
}

inline Profile bootstrap_profile(const std::string &requested, bool allow_software, Profile requested_profile) {
    std::vector<std::string> all_known;
    all_known.reserve(encoders.size());
    for (const auto &encoder : encoders) all_known.emplace_back(encoder.id);
    const auto planned = candidates(requested, allow_software, all_known);
    if (planned.empty())
        throw std::invalid_argument("No eligible H.264 encoder candidate for requested policy.");
    return profile_for(planned.front(), requested_profile);
}

inline int software_threads(unsigned available) {
    // Leave gameplay headroom; x264 accepts threads through its documented x264opts parser.
    return static_cast<int>((std::max)(1u, (std::min)(2u, available > 1 ? available / 2 : 1u)));
}

inline void validate_replay_limits(int duration_seconds, int memory_mib) {
    if (duration_seconds < 1 || duration_seconds > 300 || memory_mib < 16 || memory_mib > 2048)
        throw std::invalid_argument("Replay duration or buffer memory limit is unsupported.");
}

inline size_t select_monitor(const std::vector<std::string> &available, const std::string &id, int index) {
    if (!id.empty()) {
        const auto found = std::find(available.begin(), available.end(), id);
        if (found != available.end()) return static_cast<size_t>(std::distance(available.begin(), found));
    } else if (index >= 0 && static_cast<size_t>(index) < available.size()) {
        return static_cast<size_t>(index);
    }
    throw std::invalid_argument("Selected monitor is unavailable; refusing silent monitor fallback.");
}

inline std::string window_identity(const std::string &title, const std::string &window_class, const std::string &exe) {
    if (title.empty() || window_class.empty() || exe.empty() || exe == "unknown")
        throw std::invalid_argument("Selected window identity is unavailable; reselect the window.");
    // OBS 32.2.2 libobs/util/windows/window-helpers.c encode_dstr format.
    auto encode = [](const std::string &part) {
        std::string result;
        for (const char c : part) {
            if (c == '#') result += "#22";
            else if (c == ':') result += "#3A";
            else result += c;
        }
        return result;
    };
    return encode(title) + ":" + encode(window_class) + ":" + encode(exe);
}

inline bool valid_save_id(const std::string &id) {
    if (id.empty() || id.size() > 128) return false;
    return std::all_of(id.begin(), id.end(), [](unsigned char c) {
        return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
    });
}

// Accessed under the owner's state mutex. An expired mux can never be assigned
// a new request ID on the same output, even if its callback arrives late.
class SaveLifecycle {
public:
    bool begin(const std::string &id) {
        if (phase_ != Phase::idle || !valid_save_id(id)) return false;
        id_ = id; phase_ = Phase::pending; return true;
    }
    bool pending() const { return phase_ == Phase::pending; }
    const std::string &id() const { return id_; }
    bool complete(const std::string &id) {
        if (!pending() || id != id_) return false;
        phase_ = Phase::idle; return true;
    }
    std::string fail_pending() {
        if (!pending()) return {};
        phase_ = Phase::blocked; return id_;
    }
    void reset() { phase_ = Phase::idle; id_.clear(); }
private:
    enum class Phase { idle, pending, blocked };
    Phase phase_ = Phase::idle;
    std::string id_;
};

struct ReplayPacket {
    int64_t dts_us;
    int64_t pts_us;
    uint64_t bytes;
    bool video;
    bool keyframe;
};

struct ReplaySnapshot {
    double seconds = 0;
    bool save_ready = false;
    bool tracking_limited = false;
    size_t packet_count = 0;
};

// Metadata only: mirrors the pinned OBS 32.2.2 replay buffer's whole-GOP
// max_size/max_time purge rules, not a public inspection of its private deque.
// The owner supplies synchronization; callbacks never copy encoded payloads.
class ReplayHistory {
public:
    static constexpr size_t maximum_packets = 131072;

    void reset(int seconds, int memory_mib, int fps) {
        packets_.clear(); bytes_ = keyframes_ = 0; tracking_limited_ = false;
        maximum_us_ = static_cast<int64_t>(seconds) * 1000000;
        maximum_bytes_ = static_cast<uint64_t>(memory_mib) * 1024 * 1024;
        frame_us_ = fps > 0 ? 1000000 / fps : 0;
    }

    void observe(ReplayPacket packet) {
        if (!packet.bytes) return;
        // Never permit metadata growth or a single oversized packet to make
        // this observer unbounded. Rebuild from a subsequent keyframe.
        if (packets_.size() >= maximum_packets || packet.bytes > maximum_bytes_) {
            packets_.clear(); bytes_ = keyframes_ = 0; tracking_limited_ = true;
            if (packet.bytes > maximum_bytes_) return;
        }
        if (!packets_.empty() && keyframes_ > 2) {
            while (!packets_.empty() && bytes_ + packet.bytes > maximum_bytes_) purge();
        }
        if (!packets_.empty() && keyframes_ > 2) {
            while (!packets_.empty() && packet.dts_us - packets_.front().dts_us > maximum_us_) purge();
        }
        packets_.push_back(packet);
        bytes_ += packet.bytes;
        if (packet.video && packet.keyframe) ++keyframes_;
    }

    ReplaySnapshot snapshot() const {
        ReplaySnapshot result;
        result.tracking_limited = tracking_limited_;
        result.packet_count = packets_.size();
        bool found_keyframe = false;
        int64_t first_pts = 0, latest_pts = 0;
        size_t video_count = 0;
        for (const auto &packet : packets_) {
            if (!packet.video) continue;
            if (!found_keyframe) {
                if (!packet.keyframe) continue;
                found_keyframe = true;
                first_pts = latest_pts = packet.pts_us;
            }
            ++video_count;
            latest_pts = (std::max)(latest_pts, packet.pts_us);
        }
        result.save_ready = found_keyframe && video_count >= 2 && latest_pts > first_pts;
        if (result.save_ready)
            result.seconds = (std::max)(0.0, static_cast<double>(latest_pts - first_pts + frame_us_) / 1000000.0);
        return result;
    }

    bool has_ready_history() const { return snapshot().save_ready; }

private:
    bool pop_front() {
        const auto packet = packets_.front();
        packets_.pop_front(); bytes_ -= packet.bytes;
        if (packet.video && packet.keyframe) { --keyframes_; return true; }
        return false;
    }
    void purge() {
        if (pop_front()) {
            while (!packets_.empty() && !(packets_.front().video && packets_.front().keyframe)) pop_front();
        }
    }
    std::deque<ReplayPacket> packets_;
    uint64_t bytes_ = 0;
    size_t keyframes_ = 0;
    int64_t maximum_us_ = 30000000, frame_us_ = 33333;
    uint64_t maximum_bytes_ = 256 * 1024 * 1024;
    bool tracking_limited_ = false;
};

enum class Attempt { started, retryable_failure, fatal_failure };

// Shared by the real OBS start path and portable lifecycle tests. Every failed
// attempt (including exceptions) is torn down before another profile is applied.
template<typename Start, typename Cleanup>
bool start_candidates(const std::vector<Encoder> &options, Start start, Cleanup cleanup) {
    for (const auto &encoder : options) {
        Attempt outcome;
        try { outcome = start(encoder); }
        catch (...) { cleanup(); throw; }
        if (outcome == Attempt::started) return true;
        cleanup();
        if (outcome == Attempt::fatal_failure) return false;
    }
    return false;
}

// Audio meters. OBS volmeter callbacks run on the audio thread and only use
// clamp/store_peak_max; protocol output happens on the host's own threads.
constexpr float kSilentPeakDb = -100.0f;      // JSON-safe floor for -inf/NaN
constexpr float kSilenceThresholdDb = -60.0f;
constexpr long long kSilenceHoldMs = 120000;  // 120 s below threshold while armed

inline float clamp_peak_db(float db) {
    if (!(db > kSilentPeakDb)) return kSilentPeakDb;  // also catches NaN
    return db > 0.0f ? 0.0f : db;
}

inline float channel_peak_db(const float *peaks, size_t count) {
    float loudest = kSilentPeakDb;
    for (size_t i = 0; i < count; ++i) loudest = (std::max)(loudest, clamp_peak_db(peaks[i]));
    return loudest;
}

inline void store_peak_max(std::atomic<float> &slot, float db) {
    float current = slot.load(std::memory_order_relaxed);
    while (db > current && !slot.compare_exchange_weak(current, db, std::memory_order_relaxed)) {
    }
}

// Command-thread only. Returns 1 when the source became silent, -1 when a
// reported silence ended (or the source was disarmed), 0 otherwise.
class SilenceTracker {
public:
    int evaluate(bool armed, long long last_loud_ms, long long now_ms) {
        if (!armed) {
            armed_since_ms_ = -1;
            return set(false);
        }
        if (armed_since_ms_ < 0) armed_since_ms_ = now_ms;
        const long long quiet_since = (std::max)(last_loud_ms, armed_since_ms_);
        return set(now_ms - quiet_since >= kSilenceHoldMs);
    }
    bool silent() const { return silent_; }
private:
    int set(bool silent) {
        if (silent == silent_) return 0;
        silent_ = silent;
        return silent ? 1 : -1;
    }
    long long armed_since_ms_ = -1;
    bool silent_ = false;
};

struct FileIdentity {
    uint32_t volume_serial = 0;
    uint32_t index_high = 0;
    uint32_t index_low = 0;
    uint32_t size_high = 0;
    uint32_t size_low = 0;

    bool has_identity() const {
        return volume_serial != 0 || index_high != 0 || index_low != 0;
    }

    bool same_file(const FileIdentity &other) const {
        return has_identity() && other.has_identity() &&
               volume_serial == other.volume_serial &&
               index_high == other.index_high &&
               index_low == other.index_low;
    }

    bool non_empty() const {
        return size_high != 0 || size_low != 0;
    }
};

enum class ReadinessState {
    Buffering,
    Armed,
    Paused
};

struct CaptureReadiness {
    bool source_ready = false;
    bool has_retained_video = false;
    bool save_ready = false;
    ReadinessState next_state = ReadinessState::Buffering;
    bool is_armed = false;
};

// Returns false when no usable frame was ever produced, or when a hidden
// replay buffer has aged past its retained gameplay duration (or has no valid
// monotonic timestamp/duration). Fails closed if now_ms < last_usable_frame_ms.
inline bool has_retained_genuine_gameplay(bool has_usable_video_frame,
                                          bool temporarily_hidden,
                                          uint64_t now_ms,
                                          uint64_t last_usable_frame_ms,
                                          uint64_t retained_duration_ms) {
    if (!has_usable_video_frame) return false;
    if (!temporarily_hidden) return true;
    if (last_usable_frame_ms == 0 || retained_duration_ms == 0) return false;
    if (now_ms < last_usable_frame_ms) return false;
    return (now_ms - last_usable_frame_ms) < retained_duration_ms;
}

// Restoring a previously hidden window requires a newly rendered non-zero frame
// strictly newer than the generation recorded when entering Paused.
inline bool can_exit_paused_after_restore(bool visible,
                                          uint64_t current_generation,
                                          uint64_t hidden_generation,
                                          uint32_t width,
                                          uint32_t height,
                                          bool capture_produced_frame = true) {
    return visible && capture_produced_frame && width > 0 && height > 0 &&
           current_generation > hidden_generation;
}

inline bool should_refresh_pause_invalidation(bool was_paused,
                                              bool next_paused,
                                              bool target_temporarily_hidden,
                                              uint64_t current_generation,
                                              uint64_t hidden_generation) {
    if (!next_paused) return false;
    if (!was_paused) return true;
    return target_temporarily_hidden && current_generation > hidden_generation;
}

inline bool can_save_replay(bool target_temporarily_hidden,
                            bool source_has_dimensions,
                            bool has_usable_video_frame,
                            bool history_save_ready,
                            uint64_t now_ms,
                            uint64_t last_usable_frame_ms,
                            uint64_t retained_duration_ms,
                            bool awaiting_restore_frame = false) {
    if (!has_usable_video_frame || !history_save_ready) return false;
    if (target_temporarily_hidden || awaiting_restore_frame) {
        return has_retained_genuine_gameplay(
            has_usable_video_frame, /*temporarily_hidden=*/true,
            now_ms, last_usable_frame_ms, retained_duration_ms);
    }
    return source_has_dimensions;
}

// Advances usable_frame_generation only when a newly initialized capture
// delivers its first non-zero frame or when live frame dimensions change.
// No-op redraws of an already-produced capture never fabricate freshness.
inline bool should_advance_frame_generation(bool was_produced,
                                            uint32_t prev_w,
                                            uint32_t prev_h,
                                            uint32_t w,
                                            uint32_t h) {
    if (w == 0 || h == 0) return false;
    return !was_produced || w != prev_w || h != prev_h;
}

// Pure capture readiness & save gating policy shared by main.cpp and portable
// C++ unit tests. Empty black canvas frames never mark capture ready or allow
// saving while hidden, and hidden replays expire once genuine gameplay ages out.
inline CaptureReadiness evaluate_capture_readiness(bool target_temporarily_hidden,
                                                   bool source_has_dimensions,
                                                   bool has_usable_video_frame,
                                                   bool history_save_ready,
                                                   uint64_t now_ms,
                                                   uint64_t last_usable_frame_ms,
                                                   uint64_t retained_duration_ms,
                                                   bool awaiting_restore_frame = false) {
    const bool paused = target_temporarily_hidden || awaiting_restore_frame;
    const bool retained_genuine = has_retained_genuine_gameplay(
        has_usable_video_frame, paused, now_ms, last_usable_frame_ms, retained_duration_ms);
    CaptureReadiness result;
    result.source_ready = !paused && source_has_dimensions && has_usable_video_frame;
    result.has_retained_video = has_usable_video_frame && (result.source_ready || retained_genuine);
    result.save_ready = can_save_replay(target_temporarily_hidden, source_has_dimensions,
                                        has_usable_video_frame, history_save_ready,
                                        now_ms, last_usable_frame_ms, retained_duration_ms,
                                        awaiting_restore_frame);
    if (paused) {
        result.next_state = ReadinessState::Paused;
        result.is_armed = false;
    } else if (result.source_ready && history_save_ready) {
        result.next_state = ReadinessState::Armed;
        result.is_armed = true;
    } else {
        result.next_state = ReadinessState::Buffering;
        result.is_armed = false;
    }
    return result;
}

// Caches tick-evaluated window visibility/cloak state so render_exact_window
// avoids cross-process DwmGetWindowAttribute(DWMWA_CLOAKED) IPC inside OBS's
// D3D11 render lock, while still failing closed on local hide/minimize.
struct WindowVisibilityCache {
    std::atomic<bool> tick_visible{false};

    void update_from_tick(bool visible) noexcept {
        tick_visible.store(visible, std::memory_order_release);
    }

    void mark_hidden() noexcept {
        tick_visible.store(false, std::memory_order_release);
    }

    bool is_visible_for_render(bool locally_shown) const noexcept {
        return locally_shown && tick_visible.load(std::memory_order_acquire);
    }
};

} // namespace flick::capture
