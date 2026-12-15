#pragma once

#include <chrono>
#include <optional>

namespace iPhoneMirror::media {
class MediaFoundationVideoDecoder;
}

namespace iPhoneMirror::capture::detail {

class BundledDecoderLoad final {
public:
    using Clock = std::chrono::steady_clock;

    [[nodiscard]] bool apply(media::MediaFoundationVideoDecoder& decoder, Clock::duration queue_age,
        Clock::time_point now, bool keyframe, bool presenting_backlog) noexcept;

    // Queue pressure is local to the worker, so use monotonic time even if
    // the capture clock resets or does not provide presentation times.
    [[nodiscard]] bool observe(Clock::duration queue_age,
        Clock::time_point now, bool keyframe) noexcept {
        constexpr auto NormalOutputQueueAge = std::chrono::milliseconds(16);
        if (queue_age >= std::chrono::milliseconds(50)) {
            output_limited_ = true;
            reset_output_observations();
        } else if (output_limited_) {
            if (!output_window_start_) output_window_start_ = now;
            ++output_samples_;
            if (queue_age > NormalOutputQueueAge) ++output_late_samples_;
            on_time_samples_ = queue_age <= std::chrono::milliseconds(4) ? on_time_samples_ + 1 : 0;
            if (on_time_samples_ >= 6) {
                // A large IDR can briefly put an otherwise 60 Hz stream behind.
                // Once six consecutive pictures arrive at an idle worker, resume
                // full output without sacrificing the rest of this GOP.
                output_limited_ = false;
                reset_output_observations();
            } else if (now - *output_window_start_ >= std::chrono::seconds(1)) {
                // A large IDR or a brief USB burst can delay a few pictures
                // even after the worker has caught up. Require most pictures
                // to be on time and resume only once the queue is small.
                if (output_late_samples_ <= output_samples_ / 6U && queue_age <= NormalOutputQueueAge)
                    output_limited_ = false;
                reset_output_observations();
            }
        }
        if (queue_age >= std::chrono::milliseconds(30)) throughput_mode_ = true;
        if (throughput_mode_) {
            if (queue_age > std::chrono::milliseconds(8)) {
                quiet_since_.reset();
            } else if (!quiet_since_) {
                quiet_since_ = now;
            } else if (keyframe && now - *quiet_since_ >= std::chrono::seconds(3)) {
                throughput_mode_ = false;
                quiet_since_.reset();
            }
        }
        return throughput_mode_;
    }

    void recover_from_overload() noexcept {
        throughput_mode_ = true;
        output_limited_ = true;
        quiet_since_.reset();
        reset_output_observations();
    }

    void reset() noexcept { *this = {}; }
    [[nodiscard]] bool throughput_mode() const noexcept { return throughput_mode_; }
    [[nodiscard]] bool output_limited() const noexcept { return output_limited_; }

private:
    void reset_output_observations() noexcept {
        output_window_start_.reset();
        output_samples_ = output_late_samples_ = on_time_samples_ = 0;
    }

    std::optional<Clock::time_point> quiet_since_;
    std::optional<Clock::time_point> output_window_start_;
    unsigned output_samples_{};
    unsigned output_late_samples_{};
    unsigned on_time_samples_{};
    bool throughput_mode_{};
    bool output_limited_{};
};

} // namespace iPhoneMirror::capture::detail
