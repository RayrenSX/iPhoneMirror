#pragma once

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>
#include <mutex>
#include <stdexcept>
#include <utility>
#include <vector>

namespace iPhoneMirror::renderer {

// Undo only the generator's canonical orientation. Preview rotation is local.
constexpr int stream_source_turns(int input_turns) noexcept {
    return (4 - input_turns) % 4;
}

// Raw and interpolated content share the decoder's monotonic capture clock.
inline std::int64_t stream_phase_time(std::int64_t previous, std::int64_t current, float phase) noexcept {
    if (phase == 1.0f) return std::max<std::int64_t>(0, current);
    if (!(phase > 0.0f && phase < 1.0f) || previous <= 0 || current <= previous) return 0;
    const auto span = current - previous;
    return previous + std::min(span - 1, static_cast<std::int64_t>(span * static_cast<double>(phase)));
}

// A lossy QPC-timestamped tap for constant-rate streaming. Recording uses
// its own independent queue and never consumes or holds this subscription.
class DlssOutput {
    struct Frame {
        std::vector<std::uint8_t> pixels;
        std::int64_t time{}, content_ns{};
        bool generated{};
    };
public:
    static constexpr bool valid_size(unsigned width, unsigned height) noexcept {
        return width >= 2 && width <= 3840 && height >= 2 && height <= 2160 &&
            ((width | height) & 1U) == 0;
    }

    const unsigned width, height, bytes;
    DlssOutput(unsigned w, unsigned h)
        : width(w), height(h), bytes(valid_size(w, h) ? w * h * 3 / 2 : 0),
          slots(bytes ? (std::min)(16U, 64U * 1024 * 1024 / bytes - 2) : 0) {
        if (!bytes) throw std::invalid_argument("Invalid stream frame size");
    }

    // While a preview changes hosts two render threads may overlap.
    bool claim(unsigned thread, std::uint64_t now) {
        std::lock_guard lock(queue_mutex);
        if (owner != thread) {
            if (owner && (now < last_active || now - last_active < 120)) return false;
            owner = thread;
            head = count = 0;
        }
        last_active = now;
        return true;
    }

    void publish(unsigned thread, const void* data, unsigned pitch, std::int64_t time,
        bool generated, std::int64_t content_ns = 0) {
        if (!data || pitch < width || time < 0) return;
        std::lock_guard producer(write_mutex);
        staging.pixels.resize(bytes);
        const auto* rows = static_cast<const std::uint8_t*>(data);
        if (pitch == width) {
            std::memcpy(staging.pixels.data(), rows, bytes);
        } else {
            for (unsigned y = 0; y < bytes / width; ++y)
                std::memcpy(staging.pixels.data() + y * width,
                    rows + static_cast<std::size_t>(y) * pitch, width);
        }
        staging.time = time;
        staging.content_ns = content_ns;
        staging.generated = generated;
        std::lock_guard lock(queue_mutex);
        // A delayed readback from the previous preview must not slip into
        // the new preview's queue. Keep accepted timestamps strictly ordered.
        if (!owner || owner != thread || time <= last_published) return;
        last_published = time;
        if (count == slots.size()) discard();
        std::swap(staging, at(count));
        ++count;
    }

    // Pick the nearest available frame; decline frames outside the matching
    // window. Frames are consumed once. A miss falls back to decoder output.
    int read(std::int64_t time, std::int64_t tick, void* output, unsigned size,
        std::int64_t* content_ns = nullptr) {
        if (content_ns) *content_ns = 0;
        constexpr auto max_time = (std::numeric_limits<std::int64_t>::max)();
        if (!output || size < bytes || tick <= 0 ||
            tick > (std::numeric_limits<std::int32_t>::max)() ||
            time < 2 * tick || time > max_time - 2 * tick) return 0;
        std::lock_guard reader(read_mutex);
        {
            std::lock_guard lock(queue_mutex);
            const auto earliest = time - 2 * tick;
            const auto latest = time + tick * 3 / 2;
            while (count && at(0).time < earliest) discard();
            if (!count || at(0).time > latest) return 0;
            const auto distance = [time](std::int64_t sample) {
                return sample > time ? sample - time : time - sample;
            };
            std::size_t selected{};
            for (std::size_t i = 1; i < count && at(i).time <= latest; ++i) {
                const auto d = distance(at(i).time);
                const auto best = distance(at(selected).time);
                if (d > best) break;
                if (d < best || (at(i).generated && !at(selected).generated))
                    selected = i;
            }
            for (std::size_t i = 0; i < selected; ++i) discard();
            std::swap(consumer, at(0));
            discard();
        }
        std::memcpy(output, consumer.pixels.data(), bytes);
        if (content_ns) *content_ns = consumer.content_ns;
        return consumer.generated ? 2 : 1;
    }

private:
    Frame& at(std::size_t index) noexcept { return slots[(head + index) % slots.size()]; }
    void discard() noexcept {
        head = (head + 1) % slots.size();
        --count;
    }
    std::mutex queue_mutex, write_mutex, read_mutex;
    unsigned owner{};
    std::uint64_t last_active{};
    std::int64_t last_published{-1};
    std::vector<Frame> slots;
    Frame staging, consumer;
    std::size_t head{}, count{};
};

} // namespace iPhoneMirror::renderer
