// SPDX-License-Identifier: GPL-3.0-only
#pragma once

#include <Windows.h>
#include <cstdint>
#include <optional>
#include <span>
#include <string>
#include <string_view>

namespace iPhoneMirror::wireless {
struct MusicTrack {
    std::string title, artist, identity;
    bool operator==(const MusicTrack&) const = default;
};

inline bool read_music_tags(std::span<const std::uint8_t> tags, unsigned depth,
    MusicTrack& track, std::optional<bool>& paused) {
    while (!tags.empty()) {
        if (tags.size() < 8) return false;
        const std::string_view key(reinterpret_cast<const char*>(tags.data()), 4);
        const auto length = (std::uint32_t(tags[4]) << 24) | (std::uint32_t(tags[5]) << 16) |
            (std::uint32_t(tags[6]) << 8) | tags[7];
        tags = tags.subspan(8);
        if (length > tags.size()) return false;
        const auto value = tags.first(length);
        tags = tags.subspan(length);
        if (key == "mlit" || key == "mdcl" || key == "mlcl" || key == "cmst") {
            if (depth >= 8 || !read_music_tags(value, depth + 1, track, paused)) return false;
        } else if (key == "caps" && length == 1) {
            // DMAP play status: 2 stopped, 3 paused, 4 playing.
            if (value[0] == 2 || value[0] == 3) paused = true;
            else if (value[0] == 4) paused = false;
        } else if (key == "minm" || key == "asar") {
            if (length > 4096) return false;
            const std::string_view text(reinterpret_cast<const char*>(value.data()), length);
            if (text.find('\0') != std::string_view::npos || (length &&
                !MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(),
                    static_cast<int>(length), nullptr, 0))) return false;
            (key == "minm" ? track.title : track.artist).assign(text);
        } else if (key == "mper" && length == 8) {
            track.identity.assign(reinterpret_cast<const char*>(value.data()), length);
        }
    }
    return true;
}
}
