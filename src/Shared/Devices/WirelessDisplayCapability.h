// SPDX-License-Identifier: GPL-3.0-only

#pragma once
#include "AppleDisplayCatalog.generated.h"

namespace iPhoneMirror::devices {

// Keep the native entry point and both receivers on the same capability list.
// Orientation swaps are accepted so portrait and landscape both match.
[[nodiscard]] inline bool supported_capability(unsigned int width,
    unsigned int height, unsigned int fps) noexcept {
    const auto matches = [width, height](unsigned int long_edge,
        unsigned int short_edge) {
        return (width == long_edge && height == short_edge) ||
            (width == short_edge && height == long_edge);
    };
    if (fps != 30 && fps != 60) return false;
    return (width == height && is_apple_display_long_edge(width)) ||
        matches(2880, 2880) || matches(2360, 2360) || matches(2732, 2732) ||
        matches(5120, 2880) || matches(1920, 1080) || matches(1280, 720) || matches(960, 540);
}

} // namespace iPhoneMirror::devices
