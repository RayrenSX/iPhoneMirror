#include "Media/BundledH264Decoder.h"
#include "Media/H264.h"
#include "../Logging.h"

#include <Windows.h>
#include <algorithm>
#include <array>
#include <bit>
#include <chrono>
#include <cstring>
#include <emmintrin.h>
#include <filesystem>
#include <format>
#include <limits>
#include <stdexcept>
#include <thread>
#include <tmmintrin.h>

namespace iPhoneMirror::media {
namespace {

// Public ABI prefixes from the pinned LGPL FFmpeg runtime in
// third_party/airplay-server/BUILD.json (libavcodec 58 / libavutil 56).
// Objects are allocated/freed by FFmpeg, never using sizeof these views.
// Reject other ABI majors before reading any field. See that directory's
// SOURCE.md and LICENSE-FFMPEG-LGPL-2.1.txt for source and license details.
struct AvPacket {
    void* buffer;
    std::int64_t pts, dts;
    std::uint8_t* data;
    int size;
};
struct AvFrame {
    std::uint8_t* data[8];
    int linesize[8];
    std::uint8_t** extended_data;
    int width, height, samples, format, key_frame, picture_type;
    int aspect_numerator, aspect_denominator;
    std::int64_t pts;
};
static_assert(offsetof(AvFrame, pts) == 136);
static_assert(offsetof(AvPacket, data) == 24);
constexpr int Again = -11;
constexpr int EndOfFile = -541478725;

template <typename Function>
Function symbol(HMODULE module, const char* name) {
    const auto address = GetProcAddress(module, name);
    if (!address) throw std::runtime_error(std::string("FFmpeg export missing: ") + name);
    return reinterpret_cast<Function>(address);
}

struct Runtime {
    HMODULE util{}, codec{};
    const void* decoder{};
    void* (*allocate_context)(const void*){};
    int (*open_context)(void*, const void*, void*){};
    void (*free_context)(void**){};
    AvPacket* (*allocate_packet)(){};
    int (*new_packet)(AvPacket*, int){};
    void (*unref_packet)(AvPacket*){};
    void (*free_packet)(AvPacket**){};
    int (*send_packet)(void*, const AvPacket*){};
    int (*receive_frame)(void*, AvFrame*){};
    void (*flush_context)(void*){};
    AvFrame* (*allocate_frame)(){};
    void (*unref_frame)(AvFrame*){};
    void (*free_frame)(AvFrame**){};
    int (*set_integer)(void*, const char*, std::int64_t, int){};
    int (*pixel_format)(const char*){};

    explicit Runtime(const std::filesystem::path& directory) {
        const auto load = [&directory](const wchar_t* name) {
            return LoadLibraryExW((directory / name).c_str(), nullptr,
                LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        };
        try {
            util = load(L"avutil-56.dll");
            codec = load(L"avcodec-58.dll");
            if (!util || !codec) throw std::runtime_error("bundled FFmpeg runtime unavailable");
            if ((symbol<unsigned (*)()>(util, "avutil_version")() >> 16U) != 56 ||
                (symbol<unsigned (*)()>(codec, "avcodec_version")() >> 16U) != 58)
                throw std::runtime_error("bundled FFmpeg ABI mismatch");
            decoder = symbol<const void* (*)(const char*)>(codec, "avcodec_find_decoder_by_name")("h264");
            if (!decoder) throw std::runtime_error("bundled H.264 decoder unavailable");
#define LOAD(member, module, name) member = symbol<decltype(member)>(module, name)
            LOAD(allocate_context, codec, "avcodec_alloc_context3");
            LOAD(open_context, codec, "avcodec_open2");
            LOAD(free_context, codec, "avcodec_free_context");
            LOAD(allocate_packet, codec, "av_packet_alloc");
            LOAD(new_packet, codec, "av_new_packet");
            LOAD(unref_packet, codec, "av_packet_unref");
            LOAD(free_packet, codec, "av_packet_free");
            LOAD(send_packet, codec, "avcodec_send_packet");
            LOAD(receive_frame, codec, "avcodec_receive_frame");
            LOAD(flush_context, codec, "avcodec_flush_buffers");
            LOAD(allocate_frame, util, "av_frame_alloc");
            LOAD(unref_frame, util, "av_frame_unref");
            LOAD(free_frame, util, "av_frame_free");
            LOAD(set_integer, util, "av_opt_set_int");
            LOAD(pixel_format, util, "av_get_pix_fmt");
#undef LOAD
        } catch (...) {
            release();
            throw;
        }
    }
    void release() noexcept {
        if (codec) FreeLibrary(codec);
        if (util) FreeLibrary(util);
        codec = util = nullptr;
    }
    ~Runtime() { release(); }
};

std::shared_ptr<Runtime> runtime() noexcept {
    static const auto instance = []() -> std::shared_ptr<Runtime> {
        try {
            HMODULE module{};
            GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(&runtime), &module);
            std::array<wchar_t, 32768> path{};
            const auto length = GetModuleFileNameW(module, path.data(), static_cast<DWORD>(path.size()));
            if (!length || length >= path.size()) return {};
            // Absolute paths only: never search the working directory or PATH.
            const auto directory = std::filesystem::path(path.data()).parent_path() / L"Wireless";
            return std::make_shared<Runtime>(directory);
        } catch (...) {
            return {};
        }
    }();
    return instance;
}

void checked(int result, const char* operation) {
    if (result < 0) throw std::runtime_error(std::format("FFmpeg {} failed: {}", operation, result));
}

constexpr std::uint64_t FrameThreadingMinPixels = 1920U * 1080U;

bool supports_frame_threads(const coremedia::FormatDescription& format) noexcept {
    return static_cast<std::uint64_t>(format.width) * format.height >= FrameThreadingMinPixels;
}

bool single_cpu_budget(unsigned processors) noexcept {
    if (processors == 1) return true;
    DWORD_PTR affinity{}, system_affinity{};
    if (GetProcessAffinityMask(GetCurrentProcess(), &affinity, &system_affinity) && std::has_single_bit(affinity))
        return true;

    // A hard-capped job shares its CPU allowance across all slice workers.
    // Running four workers against roughly one CPU exhausts each scheduling
    // period early and leaves the preview waiting for the next period.
    JOBOBJECT_CPU_RATE_CONTROL_INFORMATION rate{};
    constexpr auto hard_cap = JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP;
    if (QueryInformationJobObject(nullptr, JobObjectCpuRateControlInformation, &rate, sizeof(rate), nullptr) &&
        (rate.ControlFlags & hard_cap) == hard_cap && rate.CpuRate) {
        const auto system_processors = GetActiveProcessorCount(ALL_PROCESSOR_GROUPS);
        if (system_processors)
            return static_cast<std::uint64_t>(system_processors) * rate.CpuRate < 20'000;
    }
    return false;
}

// Sum each 2x2 block in 16-bit lanes and round once, matching the scalar tail.
template <bool HasSsse3>
__m128i downsample_chroma(const std::uint8_t* row, const std::uint8_t* next) noexcept {
    const auto first = _mm_loadu_si128(reinterpret_cast<const __m128i*>(row));
    const auto second = _mm_loadu_si128(reinterpret_cast<const __m128i*>(next));
    __m128i sum;
    if constexpr (HasSsse3) {
        const auto ones = _mm_set1_epi8(1);
        sum = _mm_add_epi16(_mm_maddubs_epi16(first, ones), _mm_maddubs_epi16(second, ones));
    } else {
        const auto low_byte = _mm_set1_epi16(0xff);
        const auto even = _mm_add_epi16(_mm_and_si128(first, low_byte), _mm_and_si128(second, low_byte));
        const auto odd = _mm_add_epi16(_mm_srli_epi16(first, 8), _mm_srli_epi16(second, 8));
        sum = _mm_add_epi16(even, odd);
    }
    return _mm_srli_epi16(_mm_add_epi16(sum, _mm_set1_epi16(2)), 2);
}

template <bool HasSsse3>
void convert_chroma(const AvFrame& frame, std::uint8_t* target, std::size_t stride) noexcept {
    for (int y = 0; y < frame.height; y += 2) {
        const auto next_y = std::min(y + 1, frame.height - 1);
        auto* uv = target + static_cast<std::size_t>(y / 2) * stride;
        const auto* u = frame.data[1] + static_cast<std::ptrdiff_t>(y) * frame.linesize[1];
        const auto* v = frame.data[2] + static_cast<std::ptrdiff_t>(y) * frame.linesize[2];
        const auto* next_u = frame.data[1] + static_cast<std::ptrdiff_t>(next_y) * frame.linesize[1];
        const auto* next_v = frame.data[2] + static_cast<std::ptrdiff_t>(next_y) * frame.linesize[2];
        int x{};
        for (; x + 16 <= frame.width; x += 16) {
            const auto sum_u = downsample_chroma<HasSsse3>(u + x, next_u + x);
            const auto sum_v = downsample_chroma<HasSsse3>(v + x, next_v + x);
            const auto packed = _mm_packus_epi16(sum_u, sum_v);
            const auto interleaved = _mm_unpacklo_epi8(packed, _mm_srli_si128(packed, 8));
            _mm_storeu_si128(reinterpret_cast<__m128i*>(uv + x), interleaved);
        }
        for (; x < frame.width; x += 2) {
            const auto next_x = std::min(x + 1, frame.width - 1);
            uv[x] = static_cast<std::uint8_t>((u[x] + u[next_x] + next_u[x] + next_u[next_x] + 2) / 4);
            uv[x + 1] = static_cast<std::uint8_t>((v[x] + v[next_x] + next_v[x] + next_v[next_x] + 2) / 4);
        }
    }
}
} // namespace

std::vector<std::uint8_t> Nv12FrameBufferPool::take(std::size_t bytes) {
    std::vector<std::uint8_t> pixels;
    {
        const std::scoped_lock lock(mutex_);
        if (spare_.capacity() >= bytes) pixels.swap(spare_);
    }
    pixels.resize(bytes);
    return pixels;
}

void Nv12FrameBufferPool::recycle(std::vector<std::uint8_t> pixels) noexcept {
    const std::scoped_lock lock(mutex_);
    if (pixels.capacity() > spare_.capacity()) pixels.swap(spare_);
}

struct BundledH264Decoder::Impl {
    std::shared_ptr<Runtime> api{runtime()};
    std::shared_ptr<Nv12FrameBufferPool> frame_buffers;
    coremedia::FormatDescription format;
    void* context{};
    AvPacket* packet{};
    AvFrame* frame{};
    bool parameter_sets_sent{};
    bool in_band_parameter_sets{};
    bool output_limited{};
    std::int64_t last_presented_timestamp{};
    std::chrono::steady_clock::time_point last_presented_at{};
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
    std::optional<std::chrono::steady_clock::time_point> presentation_time_for_test;
#endif

    bool opened{};
    bool adjustable_frame_buffer{};
    bool reduce_frame_buffer{};

    explicit Impl(const coremedia::FormatDescription& value, bool reduced_buffer)
        : format(value), reduce_frame_buffer(reduced_buffer) {
        if (!api || value.video_codec() != coremedia::VideoCodec::H264 ||
            value.chroma_format != 3 || value.bit_depth_luma != 8 || value.bit_depth_chroma != 8 ||
            !detail::checked_video_buffer_size(value.width, value.height, PixelFormat::Nv12))
            throw std::runtime_error("bundled H.264 decoder unavailable or invalid dimensions");
        try {
            context = api->allocate_context(api->decoder);
            packet = api->allocate_packet();
            frame = api->allocate_frame();
            if (!context || !packet || !frame) throw std::bad_alloc();
        } catch (...) {
            release();
            throw;
        }
    }
    void release() noexcept {
        if (!api) return;
        if (frame) api->free_frame(&frame);
        if (packet) api->free_packet(&packet);
        if (context) api->free_context(&context);
    }
    ~Impl() { release(); }

    void open_for_sample(std::span<const std::uint8_t> sample) {
        const auto slices = h264::slice_count_avcc(sample, format.nalu_length_size);
        const auto processors = std::thread::hardware_concurrency();
        // Parallel slices in the same picture need no extra frames in flight.
        // A large single-slice picture can only use more cores across frames.
        const bool frame_threads = slices < 2 && supports_frame_threads(format) && processors >= 4;
        adjustable_frame_buffer = frame_threads && processors >= 6;
        const auto slice_workers = single_cpu_budget(processors) ? 1U :
            static_cast<unsigned>(std::clamp<std::size_t>(slices, 2, std::clamp(processors, 2U, 4U)));
        const auto workers = frame_threads ? (adjustable_frame_buffer && !reduce_frame_buffer ? 3U : 2U) : slice_workers;
        checked(api->set_integer(context, "threads", workers, 0), "set decoder threads");
        checked(api->set_integer(context, "thread_type", frame_threads ? 1 : 2, 0), "set decoder threading");
        checked(api->open_context(context, api->decoder, nullptr), "open H.264 decoder");
        opened = true;
        logging::write(std::format("ffmpeg_h264_444 threading={} workers={} slices={} logical_processors={} size={}x{}",
            frame_threads ? "frame" : "slice", workers, slices, processors, format.width, format.height));
    }

    bool skip_presentation(std::int64_t timestamp) noexcept {
        // Keep decoding every compressed picture. During sustained overload,
        // avoid pixel conversion and rotation between presentation intervals.
        // Close PTS values can arrive in a burst. If real decoding has
        // already consumed a display interval, present this picture now.
        constexpr std::int64_t MinOutputInterval100ns = 250'000;
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
        const auto now = presentation_time_for_test.value_or(std::chrono::steady_clock::now());
#else
        const auto now = std::chrono::steady_clock::now();
#endif
        if (output_limited && last_presented_timestamp > 0 && timestamp > last_presented_timestamp &&
            timestamp - last_presented_timestamp < MinOutputInterval100ns &&
            now - last_presented_at < std::chrono::milliseconds(16)) return true;
        last_presented_timestamp = timestamp;
        last_presented_at = now;
        return false;
    }

    void receive(std::vector<DecodedFrame>& result) {
        for (;;) {
            const auto rc = api->receive_frame(context, frame);
            if (rc == Again || rc == EndOfFile) return;
            checked(rc, "receive frame");
            if (frame->width != static_cast<int>(format.width) ||
                frame->height != static_cast<int>(format.height) || !frame->data[0])
                throw std::runtime_error("H.264 decoded dimensions do not match source format");
            const bool jpeg_range = frame->format == api->pixel_format("yuvj444p");
            if ((!jpeg_range && frame->format != api->pixel_format("yuv444p")) ||
                !frame->data[1] || !frame->data[2])
                throw std::runtime_error("expected planar 8-bit AVC 4:4:4 frame");
            for (int plane = 0; plane < 3; ++plane)
                if (frame->linesize[plane] == std::numeric_limits<int>::min() ||
                    std::abs(frame->linesize[plane]) < frame->width)
                    throw std::runtime_error("invalid decoded AVC 4:4:4 plane stride");
            if (skip_presentation(frame->pts)) {
                auto& skipped = result.emplace_back();
                skipped.timestamp_100ns = frame->pts;
                skipped.presentation_skipped = true;
                api->unref_frame(frame);
                continue;
            }
            const auto full_range = jpeg_range || format.color.range == coremedia::ColorRange::Full;
            DecodedFrame decoded;
            decoded.width = format.width;
            decoded.height = format.height;
            // CPU conversion uses unaligned stores. Match the packed layout
            // of the rotated output so a retired buffer needs no new padding.
            decoded.stride = static_cast<int>(frame_buffers ? (format.width + 1U) & ~1U
                                                           : (format.width + 31U) & ~31U);
            decoded.timestamp_100ns = frame->pts;
            decoded.color = format.color;
            decoded.color.range = full_range ? coremedia::ColorRange::Full : coremedia::ColorRange::Limited;
            const auto y_bytes = static_cast<std::size_t>(decoded.stride) * format.height;
            const auto bytes = y_bytes + static_cast<std::size_t>(decoded.stride) * ((format.height + 1U) / 2U);
            if (frame_buffers) decoded.nv12 = frame_buffers->take(bytes);
            else decoded.nv12.resize(bytes);
            // Preserve every luma pixel and the source range. Only chroma is
            // box-filtered to the existing NV12 renderer's 4:2:0 layout. A
            // generic YUV converter can silently remap full-range to limited.
            for (int y = 0; y < frame->height; ++y) {
                auto* row = decoded.nv12.data() + static_cast<std::size_t>(y) * decoded.stride;
                std::memcpy(row, frame->data[0] + static_cast<std::ptrdiff_t>(y) * frame->linesize[0], format.width);
                if ((format.width & 1U) && frame_buffers) row[format.width] = 0;
            }
            static const bool has_ssse3 = IsProcessorFeaturePresent(PF_SSSE3_INSTRUCTIONS_AVAILABLE);
            auto* uv = decoded.nv12.data() + y_bytes;
            if (frame_buffers && has_ssse3) convert_chroma<true>(*frame, uv, decoded.stride);
            else convert_chroma<false>(*frame, uv, decoded.stride);
            api->unref_frame(frame);
            result.push_back(std::move(decoded));
        }
    }
    std::vector<DecodedFrame> decode(std::span<const std::uint8_t> sample, std::int64_t timestamp) {
        // A zero-size AVPacket with a non-null data pointer is invalid to FFmpeg.
        if (sample.empty()) return {};
        if (!opened) open_for_sample(sample);
        if (!in_band_parameter_sets && h264::has_unlisted_parameter_sets(sample,
                format.nalu_length_size, format.sequence_parameter_sets, format.picture_parameter_sets)) {
            in_band_parameter_sets = true;
            logging::write("ffmpeg_h264_444 in_band_parameter_sets detected; retaining active context");
        }
        auto bytes = h264::avcc_to_annex_b(sample, format.nalu_length_size);
        if (!parameter_sets_sent) {
            std::vector<std::uint8_t> headers;
            const auto append = [&headers](const auto& sets) {
                for (const auto& nalu : sets) {
                    headers.insert(headers.end(), {0, 0, 0, 1});
                    headers.insert(headers.end(), nalu.begin(), nalu.end());
                }
            };
            append(format.sequence_parameter_sets);
            append(format.picture_parameter_sets);
            headers.insert(headers.end(), bytes.begin(), bytes.end());
            bytes = std::move(headers);
        }
        if (bytes.size() > static_cast<std::size_t>(std::numeric_limits<int>::max()))
            throw std::runtime_error("H.264 sample exceeds packet size limit");
        api->unref_packet(packet);
        checked(api->new_packet(packet, static_cast<int>(bytes.size())), "allocate packet");
        std::memcpy(packet->data, bytes.data(), bytes.size());
        packet->pts = timestamp;
        packet->dts = timestamp;
        std::vector<DecodedFrame> result;
        auto rc = api->send_packet(context, packet);
        if (rc == Again) {
            receive(result);
            rc = api->send_packet(context, packet);
        }
        checked(rc, "send packet");
        parameter_sets_sent = true;
        receive(result);
        return result;
    }
};

bool BundledH264Decoder::available() noexcept { return static_cast<bool>(runtime()); }
bool BundledH264Decoder::has_single_cpu_budget() noexcept {
    return single_cpu_budget(std::thread::hardware_concurrency());
}
bool BundledH264Decoder::has_adjustable_frame_buffer() const noexcept {
    return impl_->adjustable_frame_buffer;
}
BundledH264Decoder::BundledH264Decoder(const coremedia::FormatDescription& format,
    bool reduce_frame_buffer) : impl_(std::make_unique<Impl>(format, reduce_frame_buffer)) {}
BundledH264Decoder::~BundledH264Decoder() = default;
std::vector<DecodedFrame> BundledH264Decoder::decode(
    std::span<const std::uint8_t> sample, std::int64_t timestamp) {
    return impl_->decode(sample, timestamp);
}
std::vector<DecodedFrame> BundledH264Decoder::drain() {
    std::vector<DecodedFrame> result;
    if (!impl_->opened) return result;
    const auto rc = impl_->api->send_packet(impl_->context, nullptr);
    if (rc != EndOfFile) checked(rc, "drain decoder");
    impl_->receive(result);
    return result;
}
void BundledH264Decoder::flush() {
    if (impl_->opened) impl_->api->flush_context(impl_->context);
    impl_->last_presented_timestamp = 0;
    // FFmpeg flush keeps H.264 parameter sets. Resending the format's older
    // copy could overwrite an in-band replacement with the same ID.
    if (!impl_->in_band_parameter_sets) impl_->parameter_sets_sent = false;
}

void BundledH264Decoder::set_frame_buffer_pool(std::shared_ptr<Nv12FrameBufferPool> pool) noexcept {
    impl_->frame_buffers = std::move(pool);
}

void BundledH264Decoder::set_output_limited(bool enabled) noexcept {
    // H.264 prediction uses the loop-filtered reference pixels. Only throttle
    // presentation so even an undisplayed picture stays valid for prediction.
    impl_->output_limited = enabled;
}

#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
void BundledH264Decoder::set_presentation_time_for_test(std::chrono::steady_clock::time_point now) noexcept {
    impl_->presentation_time_for_test = now;
}
#endif

bool BundledH264Decoder::can_recreate_from_format() const noexcept {
    return !impl_->in_band_parameter_sets && !impl_->format.sequence_parameter_sets.empty() &&
        !impl_->format.picture_parameter_sets.empty();
}

} // namespace iPhoneMirror::media
