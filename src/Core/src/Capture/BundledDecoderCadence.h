#pragma once

#include <chrono>
#include <cstdint>

namespace iPhoneMirror::capture::detail {

class BundledDecoderCadence final {
public:
    // A 60 Hz encoder can also run with one frame of buffering when the
    // worker keeps up. Require sustained, on-time source samples before
    // reducing the buffer again after a backlog.
    void observe(std::int64_t timestamp, std::chrono::steady_clock::duration queue_age) noexcept {
        if (queue_age >= std::chrono::milliseconds(40)) reset();
        const auto delta = previous_ > 0 && timestamp > previous_
            ? timestamp - previous_ : 0;
        previous_ = timestamp;
        if (delta >= 80'000 && delta <= 420'000 && queue_age <= std::chrono::milliseconds(8)) {
            if (on_time_ < 45 && ++on_time_ == 45) reduce_buffer_ = true;
        } else {
            on_time_ = 0;
        }
    }

    [[nodiscard]] bool reduce_buffer() const noexcept { return reduce_buffer_; }

    void reset() noexcept { *this = {}; }

private:
    std::int64_t previous_{};
    unsigned on_time_{};
    bool reduce_buffer_{};
};

} // namespace iPhoneMirror::capture::detail
