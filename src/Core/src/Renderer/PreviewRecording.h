// SPDX-License-Identifier: GPL-3.0-only
#pragma once
#include <algorithm>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <vector>

namespace iPhoneMirror::renderer {

// A recording is lossless with respect to accepted Presents, or it fails.
// The preview producer never waits for the encoder. Only the consumer waits.
class PreviewRecording {
    struct Frame {
        std::vector<std::uint8_t> pixels;
        std::int64_t qpc{};
        bool generated{};
    };

public:
    enum Status : int {
        Pending = 0, Original = 1, Generated = 2, Done = 3,
        Unavailable = -1, Overloaded = -2, BadTimestamp = -3
    };
    const unsigned width, height, bytes;
    PreviewRecording(unsigned w, unsigned h)
        : width(w), height(h), bytes(w*h*3/2),
          slots(std::max(1U, std::min(160U, 128U*1024*1024/bytes))) {}

    bool arm(std::int64_t epoch) {
        std::lock_guard lock(mutex);
        if (started || epoch <= 0 || failure || stopped) return false;
        started = epoch;
        return true;
    }
    void stop(std::int64_t cutoff = 0) {
        std::lock_guard lock(mutex);
        if (stopped) return;
        stopped = true;
        // A Present can acquire this lock after the caller samples its
        // cutoff but before stop() acquires it. Never retract an accepted
        // frame. Keep zero as the explicit close-without-drain sentinel.
        stop_qpc = cutoff > 0 ? std::max(cutoff, last_qpc) : 0;
        // Reservations begun before Stop can drain if their actual Present
        // completed by the shared cutoff. No new reservation can start.
        changed.notify_all();
    }
    bool reserve() {
        std::lock_guard lock(mutex);
        if (!started || stopped || failure) return false;
        ++in_flight;
        return true;
    }
    // A static source may never deliver another decoded frame. Repaint the
    // cached endpoint while recording, including immediately after arming.
    bool needs_refresh(std::chrono::steady_clock::time_point now) {
        std::lock_guard lock(mutex);
        return started && !stopped && !failure &&
            (!accepted || now - last_present >= std::chrono::seconds(1));
    }
    bool accept(std::int64_t qpc, bool presented) {
        std::lock_guard lock(mutex);
        if (!presented || (stopped && (!stop_qpc || qpc > stop_qpc)) || failure) {
            --in_flight;
            changed.notify_all();
            return false;
        }
        if (qpc < started || qpc <= last_qpc) {
            failure = BadTimestamp;
            --in_flight;
            changed.notify_all();
            return false;
        }
        last_qpc = qpc;
        last_present = std::chrono::steady_clock::now();
        ++accepted;
        return true;
    }
    void fail(Status reason) {
        std::lock_guard lock(mutex);
        if (!failure && !(stopped && in_flight == 0)) failure = reason;
        changed.notify_all();
    }
    void publish(const void* pixels, unsigned pitch, std::int64_t qpc, bool generated) {
        std::lock_guard lock(mutex);
        --in_flight;
        if (!failure && count == slots.size()) failure = Overloaded;
        if (!failure) {
            auto& slot = slots[(head+count)%slots.size()];
            const auto* data = static_cast<const std::uint8_t*>(pixels);
            slot.pixels.resize(bytes);
            if (pitch == width) std::memcpy(slot.pixels.data(), data, bytes);
            else for (unsigned y = 0; y < height*3/2; ++y)
                std::memcpy(slot.pixels.data()+y*width, data+std::size_t(y)*pitch, width);
            slot.qpc = qpc;
            slot.generated = generated;
            ++count;
        }
        changed.notify_all();
    }
    int read(void* pixels, unsigned size, std::int64_t& qpc, std::uint64_t& submitted, unsigned timeout) {
        if (!pixels || size < bytes) return Unavailable;
        {
            std::unique_lock lock(mutex);
            changed.wait_for(lock, std::chrono::milliseconds(timeout),
                [this] { return count || failure || (stopped && in_flight == 0); });
            submitted = accepted;
            if (failure) return failure;
            if (!count) {
                if (!stopped || in_flight) return Pending;
                qpc = stop_qpc;
                return Done;
            }
            std::swap(consumer, slots[head]);
            head = (head+1)%slots.size();
            --count;
        }
        qpc = consumer.qpc;
        std::memcpy(pixels, consumer.pixels.data(), bytes);
        return consumer.generated ? Generated : Original;
    }

private:
    std::mutex mutex;
    std::condition_variable changed;
    std::int64_t started{}, last_qpc{}, stop_qpc{};
    std::chrono::steady_clock::time_point last_present{};
    bool stopped{};
    unsigned in_flight{};
    std::uint64_t accepted{};
    int failure{};
    std::vector<Frame> slots;
    Frame consumer;
    std::size_t head{}, count{};
};

} // namespace iPhoneMirror::renderer
