#pragma once

#include "Media/CoreMedia.h"

#include <atomic>
#include <chrono>
#include <cstdint>
#include <memory>
#include <optional>
#include <span>
#include <string_view>
#include <vector>

namespace iPhoneMirror::media {

enum class DecoderPreference : std::uint8_t {
    Auto = 0,
    HardwarePreferred = 1,
    SoftwareCompatible = 2,
};

enum class ColorOutputPreference : std::uint8_t {
    Auto = 0,
    ForceSdrToneMap = 1,
    PreferHdrWhenSupported = 2,
};

enum class PixelFormat : std::uint8_t {
    Nv12,
    P010,
};

enum class DecoderAcceleration : std::uint8_t {
    Unknown,
    Software,
    Hardware,
};

[[nodiscard]] std::string_view decoder_preference_name(DecoderPreference value) noexcept;
[[nodiscard]] std::string_view pixel_format_name(PixelFormat value) noexcept;
[[nodiscard]] std::string_view codec_name(coremedia::VideoCodec value) noexcept;
[[nodiscard]] std::string_view color_primaries_name(coremedia::ColorPrimaries value) noexcept;
[[nodiscard]] std::string_view transfer_function_name(coremedia::TransferFunction value) noexcept;
[[nodiscard]] std::string_view matrix_coefficients_name(coremedia::MatrixCoefficients value) noexcept;
[[nodiscard]] std::string_view color_range_name(coremedia::ColorRange value) noexcept;

namespace detail {

inline constexpr std::uint32_t MaxDecodedVideoDimension = 8192;
inline constexpr std::uint32_t MaxDxgiAllocationPadding = 512;
inline constexpr std::uint64_t MaxDxgiReadbackBytes = 256ULL * 1024ULL * 1024ULL;

using DecoderAcceleration = ::iPhoneMirror::media::DecoderAcceleration;

struct DxgiReadbackLayout {
    std::uint32_t minimum_row_pitch{};
    std::uint32_t row_count{};
    std::uint32_t total_bytes{};
};

[[nodiscard]] std::optional<std::uint32_t> checked_video_buffer_size(
    std::uint32_t width, std::uint32_t height, PixelFormat format) noexcept;
[[nodiscard]] std::optional<std::uint32_t> checked_nv12_buffer_size(
    std::uint32_t width, std::uint32_t height) noexcept;
[[nodiscard]] DecoderAcceleration classify_dxva_mode(std::int32_t mode) noexcept;
[[nodiscard]] std::optional<DxgiReadbackLayout> checked_dxgi_readback_layout(
    std::uint32_t visible_width, std::uint32_t visible_height,
    std::uint32_t allocation_width, std::uint32_t allocation_height,
    std::uint32_t mip_levels, std::uint32_t array_size,
    std::uint32_t source_subresource, std::uint32_t sample_count,
    std::uint32_t row_pitch, PixelFormat format) noexcept;
[[nodiscard]] bool is_random_access_sample(const coremedia::FormatDescription& format,
    std::span<const std::uint8_t> length_prefixed_sample) noexcept;

struct YuvConversionParameters {
    double y_offset{};
    double y_scale{1.0};
    double chroma_offset{0.5};
    double chroma_scale{1.0};
    double red_cr{1.5748};
    double green_cb{-0.187324};
    double green_cr{-0.468124};
    double blue_cb{1.8556};
};

struct SdrRgb {
    double red{};
    double green{};
    double blue{};
};

[[nodiscard]] YuvConversionParameters yuv_conversion_parameters(PixelFormat format,
    coremedia::ColorRange range, coremedia::MatrixCoefficients matrix) noexcept;
// Converts normalized NV12/P010 component samples to display-ready SDR RGB.
// PQ and HLG inputs are deterministically tone-mapped using the same curve as
// the native D3D preview; SDR inputs retain their encoded transfer function.
[[nodiscard]] SdrRgb convert_yuv_to_sdr(double y, double cb, double cr,
    const coremedia::VideoColorDescription& color, PixelFormat format) noexcept;
[[nodiscard]] SdrRgb convert_yuv_to_sdr(double y, double cb, double cr,
    const coremedia::VideoColorDescription& color,
    const YuvConversionParameters& parameters) noexcept;

} // namespace detail

struct AtomicMonotonicTime {
    mutable std::atomic<std::int64_t> ticks{};
    AtomicMonotonicTime() noexcept = default;
    AtomicMonotonicTime(const AtomicMonotonicTime& other) noexcept
        : ticks(other.ticks.load(std::memory_order_relaxed)) {}
    AtomicMonotonicTime& operator=(const AtomicMonotonicTime& other) noexcept {
        ticks.store(other.ticks.load(std::memory_order_relaxed), std::memory_order_relaxed);
        return *this;
    }
    void store(std::chrono::steady_clock::time_point tp) const noexcept {
        ticks.store(tp.time_since_epoch().count(), std::memory_order_release);
    }
    [[nodiscard]] std::chrono::steady_clock::time_point load() const noexcept {
        const auto v = ticks.load(std::memory_order_acquire);
        return v ? std::chrono::steady_clock::time_point(std::chrono::steady_clock::duration(v))
                 : std::chrono::steady_clock::time_point{};
    }
};

struct DecodedFrame {
    std::uint32_t width{};
    std::uint32_t height{};
    // Byte stride for both NV12 and P010. P010 therefore normally reports at
    // least width * 2, while NV12 normally reports at least width.
    std::int32_t stride{};
    std::int64_t timestamp_100ns{};
    std::chrono::steady_clock::time_point received_at{};
    // Earliest monotonic time this frame is allowed to be presented when
    // preview audio sync intentionally holds frames (zero when unsynced).
    // Kept separate from received_at so end-to-end timing stays untouched.
    AtomicMonotonicTime present_after;
    PixelFormat pixel_format{PixelFormat::Nv12};
    coremedia::VideoColorDescription color;
    // Physical orientation relative to the portrait artwork, if supplied by capture.
    std::optional<unsigned> device_orientation_turns;
    // Identifies a continuous wireless landscape period. Zero for other frames.
    std::uint64_t wireless_landscape_run{};
    // Contiguous semi-planar Y followed by interleaved UV. The historical
    // member name is retained for ABI-local consumers; pixel_format tells
    // whether each component occupies 8 bits (NV12) or 16 bits (P010).
    std::vector<std::uint8_t> nv12;
    // Hardware decoders may publish a cross-device shared NV12/P010 texture.
    // CPU consumers can materialize nv12 on demand; the preview renderer can
    // import this handle directly and avoid a per-frame readback/upload.
    struct SharedGpuFrame {
        void* shared_handle{};
        std::uint32_t width{};
        std::uint32_t height{};
        PixelFormat pixel_format{PixelFormat::Nv12};
        ~SharedGpuFrame();
    };
    std::shared_ptr<const SharedGpuFrame> gpu_frame;
    // Timestamp-only output from the overloaded wired 4:4:4 decoder.
    // Capture still consumes its orientation and receive-time metadata.
    bool presentation_skipped{};
};

namespace detail {

// Copies a decoded NV12/P010 frame into a tightly packed 8-bit NV12 canvas.
// Scaling preserves aspect ratio without upscaling, and unused canvas pixels
// are filled with range-correct black and neutral chroma.
[[nodiscard]] bool copy_nv12_frame_letterboxed(const DecodedFrame& frame,
    std::span<std::uint8_t> output, std::uint32_t output_width,
    std::uint32_t output_height, bool canonicalize_sdr = false) noexcept;
// Copies a frame for encoded/streamed output. The result is always 8-bit
// full-range BT.709 SDR NV12; HDR and non-BT.709 inputs are tone-mapped and
// converted before being written.
[[nodiscard]] bool copy_nv12_frame_letterboxed_sdr(const DecodedFrame& frame,
    std::span<std::uint8_t> output, std::uint32_t output_width,
    std::uint32_t output_height) noexcept;
// Materializes a shared hardware frame for CPU-only API consumers. This is
// intentionally lazy so the normal D3D preview path remains GPU-only.
[[nodiscard]] bool materialize_gpu_frame(DecodedFrame& frame) noexcept;
// Reorient decoded pixels, including UV pairs, so every consumer observes the
// same dimensions. Never resizes or alters the compressed decoder format.
[[nodiscard]] bool rotate_decoded_frame(DecodedFrame& frame, unsigned clockwise_turns,
    std::vector<std::uint8_t>* scratch = nullptr);

} // namespace detail

class Nv12FrameBufferPool;

class MediaFoundationVideoDecoder {
public:
    // Continuous USB mirroring can overlap GPU readback by one frame. Keep
    // single/static-frame consumers immediate unless they explicitly opt in.
    explicit MediaFoundationVideoDecoder(
        DecoderPreference preference = DecoderPreference::Auto,
        bool pipeline_readback = false);
    ~MediaFoundationVideoDecoder();
    MediaFoundationVideoDecoder(const MediaFoundationVideoDecoder&) = delete;
    MediaFoundationVideoDecoder& operator=(const MediaFoundationVideoDecoder&) = delete;

    // Optional on a new decoder. Bind media types only after the real format arrives.
    void prepare_h264();
    void configure(const coremedia::FormatDescription& format,
        std::uint32_t fps_numerator = 60, std::uint32_t fps_denominator = 1);
    [[nodiscard]] std::vector<DecodedFrame> decode(
        std::span<const std::uint8_t> length_prefixed_sample,
        std::int64_t timestamp_100ns, std::int64_t duration_100ns);
    [[nodiscard]] std::vector<DecodedFrame> drain();
    void flush();
    void set_bundled_h264_frame_buffer_pool(std::shared_ptr<Nv12FrameBufferPool> pool) noexcept;
    void set_bundled_h264_output_limited(bool enabled) noexcept;
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
    void set_bundled_h264_presentation_time_for_test(std::chrono::steady_clock::time_point now);
#endif
    void set_bundled_h264_preference(DecoderPreference preference) noexcept;
    [[nodiscard]] bool can_adjust_bundled_h264_buffer() const noexcept;
    [[nodiscard]] bool can_recreate_bundled_h264() const noexcept;
    // At an IDR, drain the old context only after the replacement accepts the
    // sample. An empty optional leaves the active decoder and sample untouched.
    [[nodiscard]] std::optional<std::vector<DecodedFrame>> switch_bundled_h264_at_keyframe(
        std::span<const std::uint8_t> sample, std::int64_t timestamp_100ns,
        bool reduce_frame_buffer);

    [[nodiscard]] DecoderPreference preference() const noexcept;
    [[nodiscard]] std::string_view selected_decoder_name() const noexcept;
    [[nodiscard]] DecoderAcceleration decoder_acceleration() const noexcept;
    [[nodiscard]] bool selected_decoder_is_hardware() const noexcept;
    [[nodiscard]] PixelFormat output_pixel_format() const noexcept;

private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
    bool com_initialized_{};
};

// Source compatibility for callers compiled against the original H.264-only
// class. configure() now validates and accepts both AVC and HEVC descriptions.
using MediaFoundationH264Decoder = MediaFoundationVideoDecoder;

} // namespace iPhoneMirror::media
