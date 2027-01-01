#pragma once
#include <stdexcept>
#include <string>
#include <vector>
#include <cstdint>

namespace flick::audio {
struct Routing {
    std::vector<std::string> tracks;
    uint32_t system = 0, game = 0, voice = 0, microphone = 0;
};
// Mixer zero is the combined playback track. Every real source has exactly
// one dedicated bus; never synthesize a Game/Voice bus from device loopback.
inline Routing routing(bool separated, bool system, bool game, bool voice, bool mic) {
    if (separated && system) throw std::invalid_argument("Separated audio cannot include whole-device loopback");
    if (!separated && (game || voice)) throw std::invalid_argument("Process audio requires separated mode");
    Routing result;
    if (!system && !game && !voice && !mic) { result.tracks = {"Silent Diagnostic Audio"}; return result; }
    result.tracks = {"Combined Audio"};
    auto add = [&](bool enabled, const char *name, uint32_t &mask) {
        if (!enabled) return;
        mask = 1u | (1u << result.tracks.size());
        result.tracks.emplace_back(name);
    };
    add(system, "System Audio (whole device)", result.system);
    add(game, "Game Audio (process tree)", result.game);
    add(voice, "Voice Audio (process tree)", result.voice);
    add(mic, "Microphone", result.microphone);
    return result;
}
inline bool process_identity_valid(uint32_t pid, uint64_t birth, const std::string &path) {
    return pid != 0 && birth != 0 && !path.empty() && path.size() <= 32768;
}
inline bool distinct_processes(uint32_t game, uint32_t voice) { return !game || !voice || game != voice; }

// Verifies an immutable OS process handle's creation time and executable path
// once when opened/bound, then runs a zero-allocation liveness check on the
// high-frequency (10 ms / up to 200 Hz) WASAPI loopback capture loop.
struct BoundProcessGuard {
    bool identity_verified = false;

    template <typename VerifyIdentityFn>
    bool bind_once(VerifyIdentityFn &&verify_identity) {
        identity_verified = static_cast<bool>(verify_identity());
        return identity_verified;
    }

    template <typename CheckAliveFn>
    bool is_alive_fast(CheckAliveFn &&check_alive) const {
        return identity_verified && static_cast<bool>(check_alive());
    }
};
}
