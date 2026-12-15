#pragma once

#include "Media/MediaFoundationDecoder.h"

#include <mutex>

namespace iPhoneMirror::media {

// Capture and preview can release the last reference on different threads.
// Keep one spare allocation per capture and reuse it only after the last reader.
class Nv12FrameBufferPool {
public:
    [[nodiscard]] std::vector<std::uint8_t> take(std::size_t bytes);
    void recycle(std::vector<std::uint8_t> pixels) noexcept;

private:
    std::mutex mutex_;
    std::vector<std::uint8_t> spare_;
};

// The bundled AirPlay FFmpeg runtime also decodes High 4:4:4 Predictive AVC,
// which the Windows H.264 MFT cannot decode. Only advertise that capability
// after the matching runtime and decoder have been found.
class BundledH264Decoder {
public:
    [[nodiscard]] static bool available() noexcept;
    [[nodiscard]] static bool has_single_cpu_budget() noexcept;
    [[nodiscard]] bool has_adjustable_frame_buffer() const noexcept;
    explicit BundledH264Decoder(const coremedia::FormatDescription& format,
        bool reduce_frame_buffer = false);
    ~BundledH264Decoder();
    BundledH264Decoder(const BundledH264Decoder&) = delete;
    BundledH264Decoder& operator=(const BundledH264Decoder&) = delete;
    [[nodiscard]] std::vector<DecodedFrame> decode(
        std::span<const std::uint8_t> sample, std::int64_t timestamp);
    [[nodiscard]] std::vector<DecodedFrame> drain();
    void flush();
    void set_frame_buffer_pool(std::shared_ptr<Nv12FrameBufferPool> pool) noexcept;
    void set_output_limited(bool enabled) noexcept;
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
    void set_presentation_time_for_test(std::chrono::steady_clock::time_point now) noexcept;
#endif
    [[nodiscard]] bool can_recreate_from_format() const noexcept;

private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};

} // namespace iPhoneMirror::media
