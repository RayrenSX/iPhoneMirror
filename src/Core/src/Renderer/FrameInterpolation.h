#pragma once

#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <utility>

namespace iPhoneMirror::renderer::detail {

// Limit work per generated frame. The source endpoint keeps its original
// resolution and is rendered independently of the provider's input size.
inline std::pair<unsigned, unsigned> inference_size(unsigned w, unsigned h, bool vendor,
    unsigned multiplier, unsigned fps) noexcept {
    const double pixels = vendor ? 960.0 * 540 : (multiplier > 2 || (!multiplier && fps > 144))
        ? 512.0 * 320 : 640.0 * 384;
    if (double(w) * h <= pixels) return {w,h};
    const auto scale = std::sqrt(pixels / (double(w) * h));
    auto side = [scale](unsigned value) { return std::max(1U, unsigned(value * scale) & ~1U); };
    return {side(w), side(h)};
}

// Use decoded timestamps, not the presentation clock. Ignore a single
// dropped packet and avoid rebuilding the schedule for fractional-rate jitter.
class SourceRate {
    std::array<double, 9> intervals_{};
    unsigned count_{}, cursor_{}, rate_{};
    std::int64_t last_{};
    double sample_seconds_{};
    unsigned sample_frames_{}, measured_{};
public:
    void push(std::int64_t pts) noexcept {
        const double dt = (static_cast<double>(pts) - last_) / 1e7;
        const auto previous = last_;
        last_ = pts;
        if (!previous || dt < 1.0 / 250) return;
        if (dt > 0.125) {
            sample_seconds_ = 0;
            sample_frames_ = measured_ = 0;
            return;
        }
        // A 44 fps stream on a 60 Hz iPad alternates one and two display ticks.
        // The median is useful for deadlines but overstates the 2x target.
        sample_seconds_ += dt;
        ++sample_frames_;
        if (sample_seconds_ >= 0.499) {
            measured_ = static_cast<unsigned>(std::lround(sample_frames_ / sample_seconds_));
            sample_seconds_ = 0;
            sample_frames_ = 0;
        }
        intervals_[cursor_] = dt;
        cursor_ = (cursor_ + 1) % 9;
        if (count_ < 9) ++count_;
        if (count_ < 5) return;
        auto sorted = intervals_;
        std::sort(sorted.begin(), sorted.begin() + count_);
        const auto hz = static_cast<unsigned>(std::lround(1.0 / sorted[count_ / 2]));
        if (hz + 1 < rate_ || hz > rate_ + 1) rate_ = hz;
    }
    unsigned measured_target(unsigned multiplier) const noexcept {
        return measured_ ? std::min(1000U, measured_ * multiplier) : target(multiplier);
    }
    unsigned target(unsigned multiplier) const noexcept {
        return std::min(1000U, (rate_ ? rate_ : 60U) * multiplier);
    }
};

// The renderer samples a pair on the output clock. Keep the fractional part
// across pairs so e.g. 60 -> 144 does not round to a fixed number of copies.
class InterpolationClock {
    using Clock = std::chrono::steady_clock;
    using Seconds = std::chrono::duration<double>;
    Clock::time_point start_{};
    std::int64_t pts_{};
    double period_{};
    double offset_{};

public:
    void push(Clock::time_point now, std::int64_t pts, unsigned fps) noexcept {
        const double tick = 1.0 / fps;
        const double elapsed = Seconds(now - start_).count();
        const double media = (static_cast<double>(pts) - static_cast<double>(pts_)) / 1e7;
        const double interval = media > 0 && media <= 0.1 ? media : elapsed;
        const bool continuous = start_ != Clock::time_point{} && elapsed <= 0.1 &&
            media >= 0 && media <= 0.1 && interval > tick * 1.01;
        // Bound jitter and discard accumulated debt after a stall or seek.
        const double residual = period_ > 0 ? Seconds(now - start_).count() + offset_ - period_ : 0;
        offset_ = continuous ? std::clamp(residual, -tick * 0.75, tick * 0.75) : 0;
        period_ = continuous ? interval : 0;
        start_ = now;
        pts_ = pts;
    }

    [[nodiscard]] float phase(Clock::time_point now, unsigned fps) const noexcept {
        if (period_ == 0) return 1;
        const double value = (Seconds(now - start_).count() + offset_ + 1.0 / fps) / period_;
        return value >= 0.995 ? 1.0F : static_cast<float>(std::clamp(value, 0.0, 1.0));
    }
};

} // namespace iPhoneMirror::renderer::detail
