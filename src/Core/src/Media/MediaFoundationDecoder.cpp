#include "Media/MediaFoundationDecoder.h"
#include "Media/DecoderFallback.h"
#include "Media/BundledH264Decoder.h"
#include "Media/H264.h"

#include "../Logging.h"

#include <Windows.h>
#include <codecapi.h>
#include <d3d10_1.h>
#include <d3d11.h>
#include <d3d11_1.h>
#include <dxgi1_2.h>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mftransform.h>
#include <wmcodecdsp.h>
#include <wrl/client.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstring>
#include <emmintrin.h>
#include <format>
#include <iterator>
#include <limits>
#include <mutex>
#include <stdexcept>
#include <string>
#include <thread>
#include <utility>

using Microsoft::WRL::ComPtr;

namespace iPhoneMirror::media {
namespace {

void check(HRESULT result, const char* operation) {
    if (FAILED(result)) {
        throw std::runtime_error(std::format("{} failed: 0x{:08X}", operation,
            static_cast<unsigned>(result)));
    }
}

void ensure_media_foundation() {
    static std::once_flag flag;
    static HRESULT startup_result = E_FAIL;
    std::call_once(flag, [] { startup_result = MFStartup(MF_VERSION, MFSTARTUP_LITE); });
    check(startup_result, "MFStartup");
}

bool environment_enabled(const char* name) noexcept {
    char value[8]{};
    const auto length = GetEnvironmentVariableA(name, value, static_cast<DWORD>(std::size(value)));
    return length > 0 && (value[0] == '1' || value[0] == 'y' || value[0] == 'Y');
}

std::string_view acceleration_name(detail::DecoderAcceleration value) noexcept {
    switch (value) {
    case detail::DecoderAcceleration::Software: return "software";
    case detail::DecoderAcceleration::Hardware: return "hardware";
    default: return "unknown";
    }
}

std::string narrow_ascii(std::wstring_view value) {
    std::string result;
    result.reserve(value.size());
    for (const auto ch : value) result.push_back(ch <= 0x7f ? static_cast<char>(ch) : '?');
    return result;
}

std::vector<std::uint8_t> parameter_sets_annex_b(
    const coremedia::FormatDescription& format) {
    std::vector<std::uint8_t> result;
    const auto add = [&result](const std::vector<std::uint8_t>& nalu) {
        result.insert(result.end(), {0, 0, 0, 1});
        result.insert(result.end(), nalu.begin(), nalu.end());
    };
    for (const auto& vps : format.video_parameter_sets) add(vps);
    for (const auto& sps : format.sequence_parameter_sets) add(sps);
    for (const auto& pps : format.picture_parameter_sets) add(pps);
    return result;
}

std::vector<std::uint8_t> length_prefixed_to_annex_b(
    std::span<const std::uint8_t> sample, std::uint8_t length_size) {
    if (length_size < 1 || length_size > 4) {
        throw std::runtime_error("invalid video NAL length size");
    }
    std::vector<std::uint8_t> result;
    result.reserve(sample.size() + 16);
    std::size_t offset{};
    while (offset < sample.size()) {
        if (sample.size() - offset < length_size) {
            throw std::runtime_error("truncated length-prefixed video NAL header");
        }
        std::uint32_t length{};
        for (std::uint8_t index{}; index < length_size; ++index) {
            length = (length << 8U) | sample[offset + index];
        }
        offset += length_size;
        if (length == 0 || length > sample.size() - offset) {
            throw std::runtime_error("invalid length-prefixed video NAL size");
        }
        result.insert(result.end(), {0, 0, 0, 1});
        result.insert(result.end(), sample.begin() + static_cast<std::ptrdiff_t>(offset),
            sample.begin() + static_cast<std::ptrdiff_t>(offset + length));
        offset += length;
    }
    return result;
}

// Overload that reuses a caller-supplied buffer to avoid per-frame heap
// allocation on the decode hot path. thread_local storage at the call site
// keeps a per-thread capacity across frames.
void length_prefixed_to_annex_b(std::span<const std::uint8_t> sample,
    std::uint8_t length_size, std::vector<std::uint8_t>& result) {
    if (length_size < 1 || length_size > 4) {
        throw std::runtime_error("invalid video NAL length size");
    }
    result.clear();
    result.reserve(sample.size() + 16);
    std::size_t offset{};
    while (offset < sample.size()) {
        if (sample.size() - offset < length_size) {
            throw std::runtime_error("truncated length-prefixed video NAL header");
        }
        std::uint32_t length{};
        for (std::uint8_t index{}; index < length_size; ++index) {
            length = (length << 8U) | sample[offset + index];
        }
        offset += length_size;
        if (length == 0 || length > sample.size() - offset) {
            throw std::runtime_error("invalid length-prefixed video NAL size");
        }
        result.insert(result.end(), {0, 0, 0, 1});
        result.insert(result.end(), sample.begin() + static_cast<std::ptrdiff_t>(offset),
            sample.begin() + static_cast<std::ptrdiff_t>(offset + length));
        offset += length;
    }
}

GUID input_subtype(coremedia::VideoCodec codec) {
    if (codec == coremedia::VideoCodec::H264) return MFVideoFormat_H264;
    if (codec == coremedia::VideoCodec::Hevc) return MFVideoFormat_HEVC;
    throw std::invalid_argument("unsupported compressed video codec");
}

coremedia::ColorPrimaries map_primaries(UINT32 value) noexcept {
    switch (value) {
    case MFVideoPrimaries_BT709: return coremedia::ColorPrimaries::Bt709;
    case MFVideoPrimaries_BT2020: return coremedia::ColorPrimaries::Bt2020;
    case MFVideoPrimaries_Display_P3: return coremedia::ColorPrimaries::DisplayP3;
    default: return coremedia::ColorPrimaries::Unspecified;
    }
}

coremedia::TransferFunction map_transfer(UINT32 value) noexcept {
    switch (value) {
    case MFVideoTransFunc_709: return coremedia::TransferFunction::Bt709;
    case MFVideoTransFunc_sRGB: return coremedia::TransferFunction::Srgb;
    case MFVideoTransFunc_2084: return coremedia::TransferFunction::Pq;
    case MFVideoTransFunc_HLG: return coremedia::TransferFunction::Hlg;
    default: return coremedia::TransferFunction::Unspecified;
    }
}

coremedia::MatrixCoefficients map_matrix(UINT32 value) noexcept {
    switch (value) {
    case MFVideoTransferMatrix_BT601: return coremedia::MatrixCoefficients::Bt601;
    case MFVideoTransferMatrix_BT709: return coremedia::MatrixCoefficients::Bt709;
    case MFVideoTransferMatrix_BT2020_10:
    case MFVideoTransferMatrix_BT2020_12:
        return coremedia::MatrixCoefficients::Bt2020;
    default: return coremedia::MatrixCoefficients::Unspecified;
    }
}

coremedia::ColorRange map_range(UINT32 value) noexcept {
    switch (value) {
    case MFNominalRange_0_255: return coremedia::ColorRange::Full;
    case MFNominalRange_16_235: return coremedia::ColorRange::Limited;
    default: return coremedia::ColorRange::Unspecified;
    }
}

coremedia::VideoColorDescription color_description(IMFAttributes* attributes,
    const coremedia::FormatDescription& format,
    const coremedia::VideoColorDescription* base = nullptr) noexcept {
    auto color = base ? *base : format.color;
    UINT32 value{};
    if (attributes && SUCCEEDED(attributes->GetUINT32(MF_MT_VIDEO_PRIMARIES, &value))) {
        const auto mapped = map_primaries(value);
        if (mapped != coremedia::ColorPrimaries::Unspecified) color.primaries = mapped;
    }
    if (attributes && SUCCEEDED(attributes->GetUINT32(MF_MT_TRANSFER_FUNCTION, &value))) {
        const auto mapped = map_transfer(value);
        if (mapped != coremedia::TransferFunction::Unspecified) color.transfer = mapped;
    }
    if (attributes && SUCCEEDED(attributes->GetUINT32(MF_MT_YUV_MATRIX, &value))) {
        const auto mapped = map_matrix(value);
        if (mapped != coremedia::MatrixCoefficients::Unspecified) color.matrix = mapped;
    }
    if (attributes && SUCCEEDED(attributes->GetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, &value))) {
        const auto mapped = map_range(value);
        if (mapped != coremedia::ColorRange::Unspecified) color.range = mapped;
    }
#if (WINVER >= _WIN32_WINNT_WIN10)
    if (attributes && SUCCEEDED(attributes->GetUINT32(MF_MT_MAX_LUMINANCE_LEVEL, &value)))
        color.hdr.max_content_light_level = value;
    if (attributes && SUCCEEDED(attributes->GetUINT32(MF_MT_MAX_FRAME_AVERAGE_LUMINANCE_LEVEL, &value)))
        color.hdr.max_frame_average_light_level = value;
    if (attributes && SUCCEEDED(attributes->GetUINT32(MF_MT_MAX_MASTERING_LUMINANCE, &value)))
        color.hdr.max_mastering_luminance = value;
    if (attributes && SUCCEEDED(attributes->GetUINT32(MF_MT_MIN_MASTERING_LUMINANCE, &value)))
        color.hdr.min_mastering_luminance = value;
#endif
    if (color.primaries == coremedia::ColorPrimaries::Unspecified)
        color.primaries = coremedia::ColorPrimaries::Bt709;
    if (color.transfer == coremedia::TransferFunction::Unspecified)
        color.transfer = coremedia::TransferFunction::Bt709;
    if (color.matrix == coremedia::MatrixCoefficients::Unspecified) {
        color.matrix = format.height >= 720
            ? coremedia::MatrixCoefficients::Bt709
            : coremedia::MatrixCoefficients::Bt601;
    }
    if (color.range == coremedia::ColorRange::Unspecified)
        color.range = coremedia::ColorRange::Limited;
    return color;
}

// Inspect the media type only when selecting an output format. Apertures are
// evidence about decoder geometry, not authorization to crop: keep every
// decoded pixel until a real-device capture establishes their meaning here.
void log_output_geometry(IMFMediaType* output,
    const coremedia::FormatDescription& format) noexcept {
    if (!output) return;
    try {
        UINT32 width{}, height{}, par_numerator{}, par_denominator{}, pan_scan{};
        const auto frame_result = MFGetAttributeSize(output, MF_MT_FRAME_SIZE, &width, &height);
        const auto par_result = MFGetAttributeRatio(output, MF_MT_PIXEL_ASPECT_RATIO,
            &par_numerator, &par_denominator);
        const auto pan_result = output->GetUINT32(MF_MT_PAN_SCAN_ENABLED, &pan_scan);
        const bool frame_valid = SUCCEEDED(frame_result) && width != 0 && height != 0;
        logging::write(std::format(
            "mf_decoder output_geometry vdim={}x{} frame={}x{} frame_status={} "
            "pixel_aspect={}/{} pixel_aspect_status={} pan_scan_enabled={} pan_scan_status={}",
            format.width, format.height, width, height,
            frame_valid ? "present" : FAILED(frame_result) ? "unavailable" : "invalid",
            par_numerator, par_denominator,
            FAILED(par_result) ? "unavailable" :
                par_numerator == 0 || par_denominator == 0 ? "invalid" : "present",
            pan_scan, SUCCEEDED(pan_result) ? "present" : "unavailable"));

        const std::array<std::pair<const char*, GUID>, 3> apertures{{
            {"geometric", MF_MT_GEOMETRIC_APERTURE},
            {"minimum_display", MF_MT_MINIMUM_DISPLAY_APERTURE},
            {"pan_scan", MF_MT_PAN_SCAN_APERTURE},
        }};
        for (const auto& [name, attribute] : apertures) {
            UINT32 blob_size{};
            const auto size_result = output->GetBlobSize(attribute, &blob_size);
            if (size_result == MF_E_ATTRIBUTENOTFOUND) {
                logging::write(std::format(
                    "mf_decoder output_aperture type={} status=absent", name));
                continue;
            }
            if (FAILED(size_result) || blob_size != sizeof(MFVideoArea)) {
                logging::write(std::format(
                    "mf_decoder output_aperture type={} status=invalid_blob "
                    "blob_bytes={} expected_bytes={} hr=0x{:08X}",
                    name, blob_size, sizeof(MFVideoArea), static_cast<unsigned>(size_result)));
                continue;
            }
            MFVideoArea area{};
            UINT32 copied{};
            const auto read_result = output->GetBlob(attribute,
                reinterpret_cast<UINT8*>(&area), static_cast<UINT32>(sizeof(area)), &copied);
            if (FAILED(read_result) || copied != sizeof(area)) {
                logging::write(std::format(
                    "mf_decoder output_aperture type={} status=read_failed "
                    "copied_bytes={} expected_bytes={} hr=0x{:08X}",
                    name, copied, sizeof(area), static_cast<unsigned>(read_result)));
                continue;
            }
            // MFOffset has a signed integer part and an unsigned 16-bit
            // fraction. Preserve fractional offsets rather than rounding them
            // into a proposed NV12/P010 crop or inferring pixel alignment.
            const double x = area.OffsetX.value + area.OffsetX.fract / 65536.0;
            const double y = area.OffsetY.value + area.OffsetY.fract / 65536.0;
            const auto inside = [&](UINT32 frame_width, UINT32 frame_height) {
                return x >= 0 && y >= 0 && area.Area.cx > 0 && area.Area.cy > 0 &&
                    x + area.Area.cx <= frame_width && y + area.Area.cy <= frame_height;
            };
            logging::write(std::format(
                "mf_decoder output_aperture type={} status=present offset={:.6f},{:.6f} "
                "area={}x{} integral_offset={} inside_frame={} inside_vdim={}",
                name, x, y, area.Area.cx, area.Area.cy,
                area.OffsetX.fract == 0 && area.OffsetY.fract == 0,
                frame_valid ? (inside(width, height) ? "true" : "false") : "unknown",
                inside(format.width, format.height)));
        }
    } catch (...) {
        // Optional diagnostics must not make a supported decoder fail setup.
        logging::write("mf_decoder output_geometry status=diagnostic_failed");
    }
}

struct DecoderCandidate {
    ComPtr<IMFActivate> activation;
    CLSID clsid{};
    bool use_clsid{};
    bool hardware{};
    bool request_dxva{};
    std::string name;
};

std::vector<DecoderCandidate> enumerate_pass(const GUID& subtype, UINT32 flags,
    bool request_dxva = false) {
    MFT_REGISTER_TYPE_INFO input{MFMediaType_Video, subtype};
    IMFActivate** raw{};
    UINT32 count{};
    const auto result = MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER, flags, &input, nullptr, &raw, &count);
    if (FAILED(result)) {
        logging::write(std::format("mf_decoder enumerate flags=0x{:X} hr=0x{:08X}",
            flags, static_cast<unsigned>(result)));
        return {};
    }
    std::vector<DecoderCandidate> candidates;
    candidates.reserve(count);
    for (UINT32 index{}; index < count; ++index) {
        ComPtr<IMFActivate> activation;
        activation.Attach(raw[index]);
        wchar_t* friendly{};
        UINT32 friendly_length{};
        std::string name = "MediaFoundationMFT";
        if (SUCCEEDED(activation->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute,
                &friendly, &friendly_length)) && friendly) {
            name = narrow_ascii(std::wstring_view(friendly, friendly_length));
            CoTaskMemFree(friendly);
        }
        wchar_t* hardware_url{};
        UINT32 hardware_url_length{};
        const bool hardware = SUCCEEDED(activation->GetAllocatedString(
            MFT_ENUM_HARDWARE_URL_Attribute, &hardware_url, &hardware_url_length));
        if (hardware_url) CoTaskMemFree(hardware_url);
        candidates.push_back({
            .activation = std::move(activation),
            .hardware = hardware,
            .request_dxva = request_dxva || hardware,
            .name = std::move(name),
        });
    }
    CoTaskMemFree(raw);
    std::string summary;
    for (const auto& candidate : candidates) {
        if (!summary.empty()) summary += ',';
        summary += candidate.name;
        summary += candidate.hardware ? "[hardware]" :
            candidate.request_dxva ? "[dxva]" : "[software]";
    }
    logging::write(std::format(
        "mf_decoder enumerate flags=0x{:X} count={} candidates={}",
        flags, candidates.size(), summary.empty() ? "none" : summary));
    return candidates;
}

void append_candidates(std::vector<DecoderCandidate>& destination,
    std::vector<DecoderCandidate> source) {
    for (auto& candidate : source) destination.push_back(std::move(candidate));
}

std::vector<DecoderCandidate> software_candidates(const GUID& subtype,
    UINT32 flags, bool request_dxva = false) {
    auto candidates = enumerate_pass(subtype, flags, request_dxva);
    std::erase_if(candidates, [](const DecoderCandidate& candidate) {
        return candidate.hardware;
    });
    return candidates;
}

void append_builtin_candidates(std::vector<DecoderCandidate>& candidates,
    coremedia::VideoCodec codec) {
    const auto add = [&candidates](const CLSID& clsid, std::string name) {
        candidates.push_back({.clsid = clsid, .use_clsid = true,
            .name = std::move(name)});
    };
    if (codec == coremedia::VideoCodec::H264) {
        add(CLSID_MSH264DecoderMFT, "MSH264DecoderMFT");
        add(CLSID_CMSH264DecoderMFT, "CMSH264DecoderMFT");
    } else if (codec == coremedia::VideoCodec::Hevc) {
        add(CLSID_MSH265DecoderMFT, "MSH265DecoderMFT");
    }
}

std::vector<DecoderCandidate> decoder_candidates(coremedia::VideoCodec codec,
    DecoderPreference preference) {
    const auto subtype = input_subtype(codec);
    std::vector<DecoderCandidate> candidates;
    constexpr auto Sorted = static_cast<UINT32>(MFT_ENUM_FLAG_SORTANDFILTER);
    constexpr auto Software = static_cast<UINT32>(MFT_ENUM_FLAG_SYNCMFT) |
        static_cast<UINT32>(MFT_ENUM_FLAG_ASYNCMFT) |
        static_cast<UINT32>(MFT_ENUM_FLAG_LOCALMFT) | Sorted;
    if (preference == DecoderPreference::Auto ||
        preference == DecoderPreference::HardwarePreferred) {
        // Hardware decode keeps high-bitrate landscape games within the
        // device's real-time budget. The output is copied to CPU memory (not
        // shared through a keyed cross-device texture), and capture never
        // waits for the decoder queue, so this path cannot block USB replies.
        append_candidates(candidates, enumerate_pass(subtype,
            static_cast<UINT32>(MFT_ENUM_FLAG_HARDWARE) | Sorted, true));
        // Microsoft's inbox decoder is registered as a software MFT but can
        // use DXVA after receiving a D3D manager. Try that mode before the
        // identical system MFT without DXVA, which is the reliable fallback.
        append_candidates(candidates, software_candidates(subtype, Software, true));
        append_candidates(candidates, software_candidates(subtype, Software, false));
    } else {
        append_candidates(candidates, software_candidates(subtype, Software));
    }
    append_builtin_candidates(candidates, codec);
    return candidates;
}

} // namespace

std::string_view decoder_preference_name(DecoderPreference value) noexcept {
    switch (value) {
    case DecoderPreference::Auto: return "auto";
    case DecoderPreference::HardwarePreferred: return "hardware_preferred";
    case DecoderPreference::SoftwareCompatible: return "software_compatible";
    }
    return "unknown";
}

std::string_view pixel_format_name(PixelFormat value) noexcept {
    return value == PixelFormat::P010 ? "p010" : "nv12";
}

std::string_view codec_name(coremedia::VideoCodec value) noexcept {
    switch (value) {
    case coremedia::VideoCodec::H264: return "h264";
    case coremedia::VideoCodec::Hevc: return "hevc";
    default: return "unknown";
    }
}

std::string_view color_primaries_name(coremedia::ColorPrimaries value) noexcept {
    switch (value) {
    case coremedia::ColorPrimaries::Bt709: return "bt709";
    case coremedia::ColorPrimaries::Bt2020: return "bt2020";
    case coremedia::ColorPrimaries::DisplayP3: return "display_p3";
    default: return "unspecified";
    }
}

std::string_view transfer_function_name(coremedia::TransferFunction value) noexcept {
    switch (value) {
    case coremedia::TransferFunction::Bt709: return "bt709";
    case coremedia::TransferFunction::Srgb: return "srgb";
    case coremedia::TransferFunction::Pq: return "pq";
    case coremedia::TransferFunction::Hlg: return "hlg";
    default: return "unspecified";
    }
}

std::string_view matrix_coefficients_name(coremedia::MatrixCoefficients value) noexcept {
    switch (value) {
    case coremedia::MatrixCoefficients::Bt601: return "bt601";
    case coremedia::MatrixCoefficients::Bt709: return "bt709";
    case coremedia::MatrixCoefficients::Bt2020: return "bt2020";
    default: return "unspecified";
    }
}

std::string_view color_range_name(coremedia::ColorRange value) noexcept {
    switch (value) {
    case coremedia::ColorRange::Limited: return "limited";
    case coremedia::ColorRange::Full: return "full";
    default: return "unspecified";
    }
}

namespace detail {

template <std::size_t SampleBytes>
void transpose_video_tile(const std::uint8_t* source, std::ptrdiff_t source_stride,
    std::uint8_t* target, std::ptrdiff_t target_stride) noexcept {
    constexpr int side = 8;
    if constexpr (SampleBytes == 1) {
        // Keep luma in byte lanes. Each register holds two transposed rows.
        __m128i pairs[4];
        for (int i = 0; i < 4; ++i) {
            const auto* row = source + (2 * i) * source_stride;
            pairs[i] = _mm_unpacklo_epi8(
                _mm_loadl_epi64(reinterpret_cast<const __m128i*>(row)),
                _mm_loadl_epi64(reinterpret_cast<const __m128i*>(row + source_stride)));
        }
        const __m128i top[] = {_mm_unpacklo_epi16(pairs[0], pairs[1]), _mm_unpackhi_epi16(pairs[0], pairs[1])};
        const __m128i bottom[] = {_mm_unpacklo_epi16(pairs[2], pairs[3]), _mm_unpackhi_epi16(pairs[2], pairs[3])};
        for (int i = 0; i < 2; ++i) {
            const auto first = _mm_unpacklo_epi32(top[i], bottom[i]);
            const auto second = _mm_unpackhi_epi32(top[i], bottom[i]);
            auto* row = target + (4 * i) * target_stride;
            _mm_storel_epi64(reinterpret_cast<__m128i*>(row), first);
            _mm_storel_epi64(reinterpret_cast<__m128i*>(row + target_stride), _mm_srli_si128(first, 8));
            _mm_storel_epi64(reinterpret_cast<__m128i*>(row + 2 * target_stride), second);
            _mm_storel_epi64(reinterpret_cast<__m128i*>(row + 3 * target_stride), _mm_srli_si128(second, 8));
        }
    } else {
        __m128i rows[side];
        for (int row = 0; row < side; ++row)
            rows[row] = _mm_loadu_si128(reinterpret_cast<const __m128i*>(source + row * source_stride));

        __m128i pairs[side];
        __m128i groups[side];
        for (int row = 0; row < side; row += 2) {
            pairs[row] = _mm_unpacklo_epi16(rows[row], rows[row + 1]);
            pairs[row + 1] = _mm_unpackhi_epi16(rows[row], rows[row + 1]);
        }
        for (int row = 0; row < side; row += 4) {
            groups[row] = _mm_unpacklo_epi32(pairs[row], pairs[row + 2]);
            groups[row + 1] = _mm_unpackhi_epi32(pairs[row], pairs[row + 2]);
            groups[row + 2] = _mm_unpacklo_epi32(pairs[row + 1], pairs[row + 3]);
            groups[row + 3] = _mm_unpackhi_epi32(pairs[row + 1], pairs[row + 3]);
        }
        for (int column = 0; column < side / 2; ++column) {
            const auto first = _mm_unpacklo_epi64(groups[column], groups[column + 4]);
            const auto second = _mm_unpackhi_epi64(groups[column], groups[column + 4]);
            auto* first_row = reinterpret_cast<__m128i*>(target + 2 * column * target_stride);
            auto* second_row = reinterpret_cast<__m128i*>(target + (2 * column + 1) * target_stride);
            _mm_storeu_si128(first_row, first);
            _mm_storeu_si128(second_row, second);
        }
    }
}

template <std::size_t SampleBytes>
void rotate_plane(const std::uint8_t* source, std::uint8_t* target,
    std::uint32_t columns, std::uint32_t rows, std::size_t source_stride,
    std::size_t target_stride, unsigned turns) {
    if (turns == 2) {
        for (std::uint32_t y = 0; y < rows; ++y) {
            const auto* source_row = source + (rows - 1 - y) * source_stride;
            auto* target_row = target + y * target_stride;
            for (std::uint32_t x = 0; x < columns; ++x)
                std::memcpy(target_row + x * SampleBytes,
                    source_row + (columns - 1 - x) * SampleBytes, SampleBytes);
        }
        return;
    }

    // Each 8x8 transpose reads and writes contiguous rows. Blocking the
    // transpose above that size keeps nearby source and target rows cached.
    constexpr std::uint32_t tile_size = 32;
    constexpr std::uint32_t vector_side = 8;
    const auto source_step = turns == 1 ? -static_cast<std::ptrdiff_t>(source_stride)
                                        : static_cast<std::ptrdiff_t>(source_stride);
    const auto target_step = turns == 1 ? static_cast<std::ptrdiff_t>(target_stride)
                                        : -static_cast<std::ptrdiff_t>(target_stride);
    for (std::uint32_t top = 0; top < columns; top += tile_size) {
        for (std::uint32_t left = 0; left < rows; left += tile_size) {
            const auto bottom = std::min(top + tile_size, columns);
            const auto right = std::min(left + tile_size, rows);
            auto vector_bottom = top;
            auto vector_right = left;
            if constexpr (SampleBytes <= 2) {
                vector_bottom = top + (bottom - top) / vector_side * vector_side;
                vector_right = left + (right - left) / vector_side * vector_side;
                for (auto y = top; y < vector_bottom; y += vector_side) {
                    const auto source_x = turns == 1 ? y : columns - y - vector_side;
                    const auto target_y = turns == 1 ? y : y + vector_side - 1;
                    for (auto x = left; x < vector_right; x += vector_side) {
                        const auto source_y = turns == 1 ? rows - 1 - x : x;
                        transpose_video_tile<SampleBytes>(
                            source + source_y * source_stride + source_x * SampleBytes, source_step,
                            target + target_y * target_stride + x * SampleBytes, target_step);
                    }
                }
            }
            const auto rotate_tail = [=](std::uint32_t start_y, std::uint32_t end_y, std::uint32_t start_x) {
                for (auto y = start_y; y < end_y; ++y) {
                    const auto source_x = turns == 1 ? y : columns - 1 - y;
                    const auto source_y = turns == 1 ? rows - 1 - start_x : start_x;
                    const auto* source_start = source + source_y * source_stride + source_x * SampleBytes;
                    auto* target_start = target + y * target_stride + start_x * SampleBytes;
                    for (std::uint32_t offset = 0; offset < right - start_x; ++offset)
                        std::memcpy(target_start + offset * SampleBytes,
                            source_start + offset * source_step, SampleBytes);
                }
            };
            if (vector_right != right) rotate_tail(top, vector_bottom, vector_right);
            rotate_tail(vector_bottom, bottom, left);
        }
    }
}

bool rotate_decoded_frame(DecodedFrame& frame, unsigned clockwise_turns,
    std::vector<std::uint8_t>* scratch) {
    const auto turns = clockwise_turns % 4U;
    if (!turns) return true;
    if (frame.nv12.empty() && frame.gpu_frame && !materialize_gpu_frame(frame)) return false;
    if (!frame.width || !frame.height || frame.stride <= 0)
        return false;
    const std::size_t component = frame.pixel_format == PixelFormat::P010 ? 2 : 1;
    const auto stride = static_cast<std::size_t>(frame.stride);
    const auto y_bytes = stride * frame.height;
    if (stride < ((static_cast<std::size_t>(frame.width) + 1U) & ~1ULL) * component ||
        frame.nv12.size() < y_bytes + stride * ((static_cast<std::size_t>(frame.height) + 1U) / 2U))
        return false;
    const auto width = (turns & 1U) ? frame.height : frame.width;
    const auto height = (turns & 1U) ? frame.width : frame.height;
    const auto bytes = checked_video_buffer_size(width, height, frame.pixel_format);
    if (!bytes) return false;
    const auto output_stride = ((static_cast<std::size_t>(width) + 1U) & ~1ULL) * component;
    // The previous frame's source storage can become this frame's destination.
    // No published frame shares its pixel buffer with the worker.
    std::vector<std::uint8_t> local_pixels;
    auto& pixels = scratch && scratch != &frame.nv12 ? *scratch : local_pixels;
    pixels.resize(*bytes);
    const auto rotate = [&]<std::size_t ComponentBytes>() {
        rotate_plane<ComponentBytes>(frame.nv12.data(), pixels.data(), frame.width,
            frame.height, stride, output_stride, turns);
        rotate_plane<ComponentBytes * 2>(frame.nv12.data() + y_bytes,
            pixels.data() + output_stride * height, (frame.width + 1U) / 2U,
            (frame.height + 1U) / 2U, stride, output_stride, turns);
    };
    if (component == 1) rotate.operator()<1>();
    else rotate.operator()<2>();
    if ((width & 1U) && scratch) {
        for (std::size_t y = 0; y < height; ++y)
            std::memset(pixels.data() + (y + 1) * output_stride - component, 0, component);
    }
    frame.width = width;
    frame.height = height;
    frame.stride = static_cast<std::int32_t>(output_stride);
    frame.nv12.swap(pixels);
    frame.gpu_frame.reset();
    return true;
}

std::optional<std::uint32_t> checked_video_buffer_size(
    std::uint32_t width, std::uint32_t height, PixelFormat format) noexcept {
    if (width == 0 || height == 0 || width > MaxDecodedVideoDimension ||
        height > MaxDecodedVideoDimension) return std::nullopt;
    const auto component_bytes = format == PixelFormat::P010 ? 2ULL : 1ULL;
    const auto stride = ((static_cast<std::uint64_t>(width) + 1U) & ~1ULL) * component_bytes;
    const auto y_bytes = stride * height;
    const auto uv_bytes = stride * ((static_cast<std::uint64_t>(height) + 1U) / 2U);
    const auto total = y_bytes + uv_bytes;
    if (total > std::numeric_limits<std::uint32_t>::max()) return std::nullopt;
    return static_cast<std::uint32_t>(total);
}

std::optional<std::uint32_t> checked_nv12_buffer_size(
    std::uint32_t width, std::uint32_t height) noexcept {
    return checked_video_buffer_size(width, height, PixelFormat::Nv12);
}

bool copy_nv12_frame_letterboxed(const DecodedFrame& frame,
    std::span<std::uint8_t> output, std::uint32_t output_width,
    std::uint32_t output_height, bool canonicalize_sdr) noexcept {
    if (frame.nv12.empty() && frame.gpu_frame) {
        auto materialized = frame;
        if (!materialize_gpu_frame(materialized)) return false;
        return copy_nv12_frame_letterboxed(materialized, output,
            output_width, output_height, canonicalize_sdr);
    }
    if (frame.width == 0 || frame.height == 0 || output_width == 0 ||
        output_height == 0 || (output_width & 1U) != 0 ||
        (output_height & 1U) != 0) {
        return false;
    }
    const auto required = checked_nv12_buffer_size(output_width, output_height);
    if (!required || output.size() < *required) return false;

    // std::abs on INT32_MIN is undefined behavior; widen to 64-bit first.
    const auto stride_ll = static_cast<std::int64_t>(frame.stride);
    const auto source_stride = static_cast<std::size_t>(stride_ll < 0 ? -stride_ll : stride_ll);
    const auto component_bytes = frame.pixel_format == PixelFormat::P010 ? 2U : 1U;
    const auto source_y_row_bytes = static_cast<std::size_t>(frame.width) *
        component_bytes;
    const auto source_uv_pairs = static_cast<std::size_t>(
        (frame.width + 1U) / 2U);
    const auto source_uv_row_bytes = source_uv_pairs * 2U * component_bytes;
    if (source_stride < std::max(source_y_row_bytes, source_uv_row_bytes))
        return false;

    const auto allocated_height_candidate = source_stride == 0 ? 0U :
        (frame.nv12.size() * 2U) / (source_stride * 3U);
    auto allocated_height = static_cast<std::size_t>(frame.height);
    if (allocated_height_candidate >= frame.height) {
        const auto candidate_required = source_stride * allocated_height_candidate +
            source_stride * ((allocated_height_candidate + 1U) / 2U);
        if (candidate_required <= frame.nv12.size())
            allocated_height = allocated_height_candidate;
    }
    const auto source_y_bytes = source_stride * allocated_height;
    const auto source_required = source_y_bytes + source_stride *
        ((allocated_height + 1U) / 2U);
    if (frame.nv12.size() < source_required) return false;

    const auto output_y_bytes = static_cast<std::size_t>(output_width) *
        output_height;
    const auto scale = std::min(1.0, std::min(
        static_cast<double>(output_width) / frame.width,
        static_cast<double>(output_height) / frame.height));
    const auto even_dimension = [](std::uint32_t value,
        std::uint32_t limit) noexcept {
        value = std::min(value, limit);
        if (value < 2U) return std::uint32_t{2};
        return value & ~1U;
    };
    const auto content_width = even_dimension(
        std::max<std::uint32_t>(1U, static_cast<std::uint32_t>(
            std::lround(frame.width * scale))), output_width);
    const auto content_height = even_dimension(
        std::max<std::uint32_t>(1U, static_cast<std::uint32_t>(
            std::lround(frame.height * scale))), output_height);
    // Every path below writes both planes throughout the content rectangle.
    // Initialize the background only if letterboxing exposes it.
    if (content_width != output_width || content_height != output_height) {
        const auto black_y = canonicalize_sdr ||
            frame.color.range == coremedia::ColorRange::Full
            ? std::uint8_t{0} : std::uint8_t{16};
        std::fill_n(output.data(), output_y_bytes, black_y);
        std::fill(output.begin() + static_cast<std::ptrdiff_t>(output_y_bytes),
            output.begin() + static_cast<std::ptrdiff_t>(*required), std::uint8_t{128});
    }
    const auto left = ((output_width - content_width) / 2U) & ~1U;
    const auto top = ((output_height - content_height) / 2U) & ~1U;
    const auto* source_y = frame.nv12.data();
    const auto* source_uv = source_y + source_y_bytes;
    auto* destination_y = output.data();
    auto* destination_uv = output.data() + output_y_bytes;

    const bool canonical_color = frame.pixel_format == PixelFormat::Nv12 &&
        !frame.color.is_hdr() && frame.color.range == coremedia::ColorRange::Full &&
        (frame.color.transfer == coremedia::TransferFunction::Bt709 ||
            frame.color.transfer == coremedia::TransferFunction::Unspecified) &&
        (frame.color.matrix == coremedia::MatrixCoefficients::Bt709 ||
            frame.color.matrix == coremedia::MatrixCoefficients::Unspecified) &&
        (frame.color.primaries == coremedia::ColorPrimaries::Bt709 ||
            frame.color.primaries == coremedia::ColorPrimaries::Unspecified);
    if (frame.pixel_format == PixelFormat::Nv12 &&
        (!canonicalize_sdr || canonical_color) &&
        content_width == frame.width && content_height == frame.height) {
        if (content_width == output_width && content_height == output_height &&
            source_stride == output_width && allocated_height == output_height) {
            std::memcpy(destination_y, source_y, *required);
            return true;
        }
        for (std::uint32_t y = 0; y < content_height; ++y) {
            std::memcpy(destination_y + static_cast<std::size_t>(top + y) *
                output_width + left, source_y + static_cast<std::size_t>(y) *
                source_stride, content_width);
        }
        for (std::uint32_t y = 0; y < content_height / 2U; ++y) {
            std::memcpy(destination_uv + static_cast<std::size_t>(top / 2U + y) *
                output_width + left, source_uv + static_cast<std::size_t>(y) *
                source_stride, content_width);
        }
        return true;
    }

    static thread_local std::uint32_t cached_source_width{};
    static thread_local std::uint32_t cached_source_height{};
    static thread_local std::uint32_t cached_content_width{};
    static thread_local std::uint32_t cached_content_height{};
    static thread_local std::vector<std::uint32_t> x_map;
    static thread_local std::vector<std::uint32_t> y_map;
    static thread_local std::vector<std::uint32_t> uv_x_map;
    static thread_local std::vector<std::uint32_t> uv_y_map;
    if (cached_source_width != frame.width ||
        cached_source_height != frame.height ||
        cached_content_width != content_width ||
        cached_content_height != content_height) {
        x_map.resize(content_width);
        y_map.resize(content_height);
        uv_x_map.resize(content_width / 2U);
        uv_y_map.resize(content_height / 2U);
        for (std::uint32_t x = 0; x < content_width; ++x) {
            x_map[x] = std::min<std::uint32_t>(frame.width - 1U,
                static_cast<std::uint32_t>(static_cast<std::uint64_t>(x) *
                    frame.width / content_width));
        }
        for (std::uint32_t y = 0; y < content_height; ++y) {
            y_map[y] = std::min<std::uint32_t>(frame.height - 1U,
                static_cast<std::uint32_t>(static_cast<std::uint64_t>(y) *
                    frame.height / content_height));
        }
        const auto source_uv_height = (frame.height + 1U) / 2U;
        for (std::uint32_t x = 0; x < content_width / 2U; ++x) {
            uv_x_map[x] = std::min<std::uint32_t>(
                static_cast<std::uint32_t>(source_uv_pairs - 1U),
                static_cast<std::uint32_t>(static_cast<std::uint64_t>(x) *
                    source_uv_pairs / (content_width / 2U)));
        }
        for (std::uint32_t y = 0; y < content_height / 2U; ++y) {
            uv_y_map[y] = std::min<std::uint32_t>(source_uv_height - 1U,
                static_cast<std::uint32_t>(static_cast<std::uint64_t>(y) *
                    source_uv_height / (content_height / 2U)));
        }
        cached_source_width = frame.width;
        cached_source_height = frame.height;
        cached_content_width = content_width;
        cached_content_height = content_height;
    }

    const auto sample_8bit = [&](const std::uint8_t* row,
        std::size_t component) noexcept {
        return frame.pixel_format == PixelFormat::P010
            ? row[component * 2U + 1U] : row[component];
    };
    if (canonicalize_sdr && !canonical_color) {
        const auto conversion = yuv_conversion_parameters(
            frame.pixel_format, frame.color.range, frame.color.matrix);
        const auto sample_normalized = [&](const std::uint8_t* row,
            std::size_t component) noexcept {
            if (frame.pixel_format == PixelFormat::P010) {
                const auto offset = component * 2U;
                const auto value = static_cast<std::uint16_t>(row[offset]) |
                    (static_cast<std::uint16_t>(row[offset + 1U]) << 8U);
                return static_cast<double>(value) / 65535.0;
            }
            return static_cast<double>(row[component]) / 255.0;
        };
        const auto sample_rgb = [&](std::uint32_t x,
            std::uint32_t y) noexcept {
            const auto source_x = x_map[x];
            const auto source_y_index = y_map[y];
            const auto* y_row = source_y +
                static_cast<std::size_t>(source_y_index) * source_stride;
            const auto* uv_row = source_uv +
                static_cast<std::size_t>(source_y_index / 2U) * source_stride;
            const auto chroma_component = static_cast<std::size_t>(source_x / 2U) * 2U;
            return convert_yuv_to_sdr(
                sample_normalized(y_row, source_x),
                sample_normalized(uv_row, chroma_component),
                sample_normalized(uv_row, chroma_component + 1U),
                frame.color, conversion);
        };
        const auto encode_luma = [](double value) noexcept {
            return static_cast<std::uint8_t>(std::clamp(
                static_cast<int>(std::lround(value * 255.0)), 0, 255));
        };
        const auto encode_chroma = [](double value) noexcept {
            return static_cast<std::uint8_t>(std::clamp(
                static_cast<int>(std::lround(value * 255.0 + 128.0)), 0, 255));
        };
        for (std::uint32_t y = 0; y < content_height; ++y) {
            auto* destination_row = destination_y +
                static_cast<std::size_t>(top + y) * output_width + left;
            for (std::uint32_t x = 0; x < content_width; ++x) {
                const auto rgb = sample_rgb(x, y);
                destination_row[x] = encode_luma(
                    0.2126 * rgb.red + 0.7152 * rgb.green + 0.0722 * rgb.blue);
            }
        }
        for (std::uint32_t y = 0; y < content_height; y += 2U) {
            auto* destination_row = destination_uv +
                static_cast<std::size_t>((top + y) / 2U) * output_width + left;
            for (std::uint32_t x = 0; x < content_width; x += 2U) {
                const auto a = sample_rgb(x, y);
                const auto b = sample_rgb(x + 1U, y);
                const auto c = sample_rgb(x, y + 1U);
                const auto d = sample_rgb(x + 1U, y + 1U);
                const auto red = (a.red + b.red + c.red + d.red) * 0.25;
                const auto green = (a.green + b.green + c.green + d.green) * 0.25;
                const auto blue = (a.blue + b.blue + c.blue + d.blue) * 0.25;
                destination_row[x] = encode_chroma(
                    -0.114572 * red - 0.385428 * green + 0.5 * blue);
                destination_row[x + 1U] = encode_chroma(
                    0.5 * red - 0.454153 * green - 0.045847 * blue);
            }
        }
        return true;
    }
    for (std::uint32_t y = 0; y < content_height; ++y) {
        const auto* source_row = source_y + static_cast<std::size_t>(y_map[y]) *
            source_stride;
        auto* destination_row = destination_y +
            static_cast<std::size_t>(top + y) * output_width + left;
        for (std::uint32_t x = 0; x < content_width; ++x)
            destination_row[x] = sample_8bit(source_row, x_map[x]);
    }
    for (std::uint32_t y = 0; y < content_height / 2U; ++y) {
        const auto* source_row = source_uv +
            static_cast<std::size_t>(uv_y_map[y]) * source_stride;
        auto* destination_row = destination_uv +
            static_cast<std::size_t>(top / 2U + y) * output_width + left;
        for (std::uint32_t x = 0; x < content_width / 2U; ++x) {
            const auto source_component = static_cast<std::size_t>(uv_x_map[x]) * 2U;
            destination_row[x * 2U] = sample_8bit(source_row, source_component);
            destination_row[x * 2U + 1U] = sample_8bit(source_row,
                source_component + 1U);
        }
    }
    return true;
}

bool copy_nv12_frame_letterboxed_sdr(const DecodedFrame& frame,
    std::span<std::uint8_t> output, std::uint32_t output_width,
    std::uint32_t output_height) noexcept {
    return copy_nv12_frame_letterboxed(frame, output, output_width,
        output_height, true);
}

bool materialize_gpu_frame(DecodedFrame& frame) noexcept {
    if (!frame.nv12.empty()) return true;
    if (!frame.gpu_frame || !frame.gpu_frame->shared_handle) return false;
    static std::mutex materialize_mutex;
    static ComPtr<ID3D11Device> device;
    static ComPtr<ID3D11Device1> device1;
    static ComPtr<ID3D11DeviceContext> context;
    static ComPtr<ID3D11Texture2D> staging_texture;
    static D3D11_TEXTURE2D_DESC staging_description{};
    std::scoped_lock lock(materialize_mutex);
    try {
        if (!device) {
            constexpr D3D_FEATURE_LEVEL levels[] = {
                D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0};
            check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
                D3D11_CREATE_DEVICE_VIDEO_SUPPORT, levels,
                static_cast<UINT>(std::size(levels)), D3D11_SDK_VERSION,
                &device, nullptr, &context), "create CPU materialize D3D device");
            check(device.As(&device1), "query CPU materialize D3D device 1");
        }
        ComPtr<ID3D11Texture2D> shared_texture;
        check(device1->OpenSharedResource1(
            static_cast<HANDLE>(frame.gpu_frame->shared_handle),
            IID_PPV_ARGS(&shared_texture)), "open CPU materialize shared texture");
        ComPtr<IDXGIKeyedMutex> keyed_mutex;
        check(shared_texture.As(&keyed_mutex), "query CPU materialize keyed mutex");
        const auto acquire = keyed_mutex->AcquireSync(1, 1000);
        if (acquire != WAIT_OBJECT_0)
            throw std::runtime_error("CPU materialize shared texture acquire timed out");
        struct ReadbackLocks {
            IDXGIKeyedMutex* mutex;
            ID3D11DeviceContext* context;
            ID3D11Texture2D* mapped_texture{};
            ~ReadbackLocks() {
                if (mapped_texture) context->Unmap(mapped_texture, 0);
                (void)mutex->ReleaseSync(1);
            }
        } locks{keyed_mutex.Get(), context.Get()};

        D3D11_TEXTURE2D_DESC source_description{};
        shared_texture->GetDesc(&source_description);
        if (source_description.Width != frame.width ||
            source_description.Height != frame.height ||
            source_description.MipLevels != 1 || source_description.ArraySize != 1 ||
            source_description.SampleDesc.Count != 1 ||
            source_description.Format != (frame.pixel_format == PixelFormat::P010
                ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12)) return false;
        auto staging = source_description;
        staging.Usage = D3D11_USAGE_STAGING;
        staging.BindFlags = 0;
        staging.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        staging.MiscFlags = 0;
        // CPU output runs at video cadence. Reuse the readback allocation
        // until the source size/format changes; the mutex also protects Map.
        if (!staging_texture || staging.Width != staging_description.Width ||
            staging.Height != staging_description.Height ||
            staging.Format != staging_description.Format ||
            staging.SampleDesc.Quality != staging_description.SampleDesc.Quality) {
            ComPtr<ID3D11Texture2D> replacement;
            check(device->CreateTexture2D(&staging, nullptr, &replacement),
                "create CPU materialize staging texture");
            staging_texture = std::move(replacement);
            staging_description = staging;
        }
        context->CopyResource(staging_texture.Get(), shared_texture.Get());
        D3D11_MAPPED_SUBRESOURCE mapped{};
        check(context->Map(staging_texture.Get(), 0, D3D11_MAP_READ, 0, &mapped),
            "map CPU materialize staging texture");
        locks.mapped_texture = staging_texture.Get();
        const auto stride = static_cast<std::size_t>(mapped.RowPitch);
        const auto y_bytes = stride * frame.height;
        const auto uv_bytes = stride * ((static_cast<std::size_t>(frame.height) + 1U) / 2U);
        if (!mapped.pData || stride == 0 || y_bytes + uv_bytes >
            detail::MaxDxgiReadbackBytes)
            return false;
        frame.nv12.resize(y_bytes + uv_bytes);
        const auto* source = static_cast<const std::uint8_t*>(mapped.pData);
        std::memcpy(frame.nv12.data(), source, frame.nv12.size());
        frame.stride = static_cast<std::int32_t>(stride);
        return true;
    } catch (...) {
        // A removed device cannot serve the next readback. Rebuild all cached
        // resources together after RAII has unmapped/released the old ones.
        if (device && (!device1 || FAILED(device->GetDeviceRemovedReason()))) {
            staging_texture.Reset();
            context.Reset();
            device1.Reset();
            device.Reset();
        }
        return false;
    }
}

DecoderAcceleration classify_dxva_mode(std::int32_t mode) noexcept {
    switch (mode) {
    case eAVDecVideoDXVAMode_SW:
        return DecoderAcceleration::Software;
    case eAVDecVideoDXVAMode_MC:
    case eAVDecVideoDXVAMode_IDCT:
    case eAVDecVideoDXVAMode_VLD:
        return DecoderAcceleration::Hardware;
    default:
        return DecoderAcceleration::Unknown;
    }
}

std::optional<DxgiReadbackLayout> checked_dxgi_readback_layout(
    std::uint32_t visible_width, std::uint32_t visible_height,
    std::uint32_t allocation_width, std::uint32_t allocation_height,
    std::uint32_t mip_levels, std::uint32_t array_size,
    std::uint32_t source_subresource, std::uint32_t sample_count,
    std::uint32_t row_pitch, PixelFormat format) noexcept {
    if (visible_width == 0 || visible_height == 0 ||
        visible_width > MaxDecodedVideoDimension ||
        visible_height > MaxDecodedVideoDimension ||
        allocation_width < visible_width || allocation_height < visible_height ||
        mip_levels == 0 || array_size == 0 || sample_count != 1 || row_pitch == 0) {
        return std::nullopt;
    }

    const auto maximum_width = static_cast<std::uint64_t>(visible_width) +
        MaxDxgiAllocationPadding;
    const auto maximum_height = static_cast<std::uint64_t>(visible_height) +
        MaxDxgiAllocationPadding;
    if (allocation_width > maximum_width || allocation_height > maximum_height)
        return std::nullopt;

    const auto subresource_count = static_cast<std::uint64_t>(mip_levels) * array_size;
    if (source_subresource >= subresource_count ||
        source_subresource % mip_levels != 0) {
        return std::nullopt;
    }

    const auto component_bytes = format == PixelFormat::P010 ? 2ULL : 1ULL;
    const auto even_allocation_width = static_cast<std::uint64_t>(allocation_width) +
        (allocation_width & 1U);
    const auto minimum_row_pitch = even_allocation_width * component_bytes;
    const auto row_count = static_cast<std::uint64_t>(allocation_height) +
        (static_cast<std::uint64_t>(allocation_height) + 1ULL) / 2ULL;
    if (minimum_row_pitch > std::numeric_limits<std::uint32_t>::max() ||
        row_count > std::numeric_limits<std::uint32_t>::max() ||
        row_pitch < minimum_row_pitch || row_pitch % component_bytes != 0 ||
        row_pitch > static_cast<std::uint32_t>(
            std::numeric_limits<std::int32_t>::max()) ||
        row_count > MaxDxgiReadbackBytes / row_pitch) {
        return std::nullopt;
    }
    const auto total_bytes = row_count * row_pitch;
    if (total_bytes > MaxDxgiReadbackBytes ||
        total_bytes > std::numeric_limits<std::uint32_t>::max()) {
        return std::nullopt;
    }
    return DxgiReadbackLayout{
        .minimum_row_pitch = static_cast<std::uint32_t>(minimum_row_pitch),
        .row_count = static_cast<std::uint32_t>(row_count),
        .total_bytes = static_cast<std::uint32_t>(total_bytes),
    };
}

bool is_random_access_sample(const coremedia::FormatDescription& format,
    std::span<const std::uint8_t> sample) noexcept {
    if (format.nalu_length_size < 1 || format.nalu_length_size > 4) return false;
    std::size_t offset{};
    while (offset < sample.size()) {
        if (sample.size() - offset < format.nalu_length_size) return false;
        std::uint32_t length{};
        for (std::uint8_t index{}; index < format.nalu_length_size; ++index)
            length = (length << 8U) | sample[offset + index];
        offset += format.nalu_length_size;
        if (length == 0 || length > sample.size() - offset) return false;
        if (format.video_codec() == coremedia::VideoCodec::H264) {
            if ((sample[offset] & 0x1fU) == 5U) return true;
        } else if (format.video_codec() == coremedia::VideoCodec::Hevc) {
            const auto type = static_cast<std::uint8_t>((sample[offset] >> 1U) & 0x3fU);
            if (type >= 16U && type <= 21U) return true;
        }
        offset += length;
    }
    return false;
}

YuvConversionParameters yuv_conversion_parameters(PixelFormat format,
    coremedia::ColorRange range, coremedia::MatrixCoefficients matrix) noexcept {
    YuvConversionParameters result;
    const bool full_range = range == coremedia::ColorRange::Full;
    if (format == PixelFormat::P010) {
        constexpr double Denominator = 65535.0;
        result.y_offset = full_range ? 0.0 : (64.0 * 64.0) / Denominator;
        result.y_scale = full_range
            ? Denominator / (1023.0 * 64.0)
            : Denominator / (876.0 * 64.0);
        result.chroma_offset = (512.0 * 64.0) / Denominator;
        result.chroma_scale = full_range
            ? Denominator / (1023.0 * 64.0)
            : Denominator / (896.0 * 64.0);
    } else {
        result.y_offset = full_range ? 0.0 : 16.0 / 255.0;
        result.y_scale = full_range ? 1.0 : 255.0 / 219.0;
        result.chroma_offset = 128.0 / 255.0;
        result.chroma_scale = full_range ? 1.0 : 255.0 / 224.0;
    }
    if (matrix == coremedia::MatrixCoefficients::Bt601) {
        result.red_cr = 1.4020;
        result.green_cb = -0.344136;
        result.green_cr = -0.714136;
        result.blue_cb = 1.7720;
    } else if (matrix == coremedia::MatrixCoefficients::Bt2020) {
        result.red_cr = 1.4746;
        result.green_cb = -0.164553;
        result.green_cr = -0.571353;
        result.blue_cb = 1.8814;
    }
    return result;
}

namespace {

double clamp_unit(double value) noexcept { return std::clamp(value, 0.0, 1.0); }

double inverse_srgb(double value) noexcept {
    value = clamp_unit(value);
    return value <= 0.04045 ? value / 12.92
        : std::pow((value + 0.055) / 1.055, 2.4);
}

double encode_srgb(double value) noexcept {
    value = std::max(0.0, value);
    return value <= 0.0031308 ? value * 12.92
        : 1.055 * std::pow(value, 1.0 / 2.4) - 0.055;
}

double pq_to_nits(double value) noexcept {
    constexpr double m1 = 2610.0 / 16384.0;
    constexpr double m2 = 2523.0 / 32.0;
    constexpr double c1 = 3424.0 / 4096.0;
    constexpr double c2 = 2413.0 / 128.0;
    constexpr double c3 = 2392.0 / 128.0;
    const auto p = std::pow(clamp_unit(value), 1.0 / m2);
    return 10000.0 * std::pow(std::max((p - c1) /
        std::max(c2 - c3 * p, 1.0e-12), 0.0), 1.0 / m1);
}

double hlg_to_nits(double value, double peak_nits) noexcept {
    constexpr double a = 0.17883277;
    constexpr double b = 0.28466892;
    constexpr double c = 0.55991073;
    value = clamp_unit(value);
    const auto scene = value <= 0.5 ? value * value / 3.0
        : (std::exp((value - c) / a) + b) / 12.0;
    return std::max(peak_nits, 100.0) * std::pow(std::max(scene, 0.0), 1.2);
}

SdrRgb convert_primaries_to_709(SdrRgb value,
    coremedia::ColorPrimaries primaries) noexcept {
    if (primaries == coremedia::ColorPrimaries::Bt2020) {
        return {
            1.6605 * value.red - 0.5876 * value.green - 0.0728 * value.blue,
           -0.1246 * value.red + 1.1329 * value.green - 0.0083 * value.blue,
           -0.0182 * value.red - 0.1006 * value.green + 1.1187 * value.blue,
        };
    }
    if (primaries == coremedia::ColorPrimaries::DisplayP3) {
        return {
            1.224745 * value.red - 0.224904 * value.green,
           -0.042058 * value.red + 1.042081 * value.green,
           -0.019642 * value.red - 0.078655 * value.green + 1.098537 * value.blue,
        };
    }
    return value;
}

double aces_tone_map(double nits) noexcept {
    const auto value = std::max(nits / 203.0, 0.0);
    return clamp_unit((value * (2.51 * value + 0.03)) /
        (value * (2.43 * value + 0.59) + 0.14));
}

} // namespace

SdrRgb convert_yuv_to_sdr(double y, double cb, double cr,
    const coremedia::VideoColorDescription& color, PixelFormat format) noexcept {
    return convert_yuv_to_sdr(y, cb, cr, color,
        yuv_conversion_parameters(format, color.range, color.matrix));
}

SdrRgb convert_yuv_to_sdr(double y, double cb, double cr,
    const coremedia::VideoColorDescription& color,
    const YuvConversionParameters& parameters) noexcept {
    y = std::max(0.0, y - parameters.y_offset) * parameters.y_scale;
    cb = (cb - parameters.chroma_offset) * parameters.chroma_scale;
    cr = (cr - parameters.chroma_offset) * parameters.chroma_scale;
    SdrRgb encoded{
        y + parameters.red_cr * cr,
        y + parameters.green_cb * cb + parameters.green_cr * cr,
        y + parameters.blue_cb * cb,
    };
    encoded.red = clamp_unit(encoded.red);
    encoded.green = clamp_unit(encoded.green);
    encoded.blue = clamp_unit(encoded.blue);
    if (color.is_hdr()) {
        auto peak_nits = color.hdr.max_mastering_luminance != 0
            ? static_cast<double>(color.hdr.max_mastering_luminance)
            : color.hdr.max_content_light_level != 0
            ? static_cast<double>(color.hdr.max_content_light_level) : 1000.0;
        SdrRgb nits;
        if (color.transfer == coremedia::TransferFunction::Pq) {
            nits = {pq_to_nits(encoded.red), pq_to_nits(encoded.green),
                pq_to_nits(encoded.blue)};
        } else {
            nits = {hlg_to_nits(encoded.red, peak_nits),
                hlg_to_nits(encoded.green, peak_nits),
                hlg_to_nits(encoded.blue, peak_nits)};
        }
        nits = convert_primaries_to_709(nits, color.primaries);
        return {
            clamp_unit(encode_srgb(aces_tone_map(nits.red))),
            clamp_unit(encode_srgb(aces_tone_map(nits.green))),
            clamp_unit(encode_srgb(aces_tone_map(nits.blue))),
        };
    }
    if (color.primaries != coremedia::ColorPrimaries::Bt709 &&
        color.primaries != coremedia::ColorPrimaries::Unspecified) {
        auto linear = convert_primaries_to_709({inverse_srgb(encoded.red),
            inverse_srgb(encoded.green), inverse_srgb(encoded.blue)}, color.primaries);
        return {clamp_unit(encode_srgb(linear.red)),
            clamp_unit(encode_srgb(linear.green)),
            clamp_unit(encode_srgb(linear.blue))};
    }
    return encoded;
}

} // namespace detail

DecodedFrame::SharedGpuFrame::~SharedGpuFrame() {
    if (shared_handle) {
        CloseHandle(static_cast<HANDLE>(shared_handle));
        shared_handle = nullptr;
    }
}

struct MediaFoundationVideoDecoder::Impl {
    DecoderPreference preference{DecoderPreference::Auto};
    std::unique_ptr<BundledH264Decoder> software_444;
    std::shared_ptr<Nv12FrameBufferPool> bundled_frame_buffers;
    bool reduced_bundled_deblocking{};
    bool limited_bundled_output{};
    ComPtr<IMFTransform> transform;
    ComPtr<IMFMediaType> output_type;
    ComPtr<IMFMediaEventGenerator> event_generator;
    ComPtr<IMFActivate> active_activation;
    ComPtr<IMFDXGIDeviceManager> d3d_manager;
    ComPtr<ID3D11Device> d3d_device;
    ComPtr<ID3D11DeviceContext> d3d_context;
    struct SharedTextureSlot {
        ComPtr<ID3D11Texture2D> texture;
        ComPtr<IDXGIKeyedMutex> mutex;
        std::shared_ptr<DecodedFrame::SharedGpuFrame> frame;
    };
    // The renderer, latest-frame mailbox, analysis probe, and transient
    // resize/screenshot consumers can retain several GPU frames at once.
    // Four slots caused constant CPU fallback under normal 60 fps rendering.
    std::array<SharedTextureSlot, 16> shared_texture_slots;
    std::chrono::steady_clock::time_point last_pool_exhausted_log{};
    std::chrono::steady_clock::time_point last_shared_frame_log{};
    std::array<ComPtr<ID3D11Texture2D>, 2> readback_textures;
    std::optional<DecodedFrame> pending_readback;
    UINT readback_write_index{};
    bool pipeline_readback{};
    DXGI_FORMAT readback_format{DXGI_FORMAT_UNKNOWN};
    UINT readback_width{};
    UINT readback_height{};
    coremedia::FormatDescription format;
    std::vector<DecoderCandidate> candidates;
    std::size_t candidate_index{std::numeric_limits<std::size_t>::max()};
    bool h264_candidate_prepared{};
    std::uint32_t fps_numerator{60};
    std::uint32_t fps_denominator{1};
    std::uint32_t minimum_output_bytes{};
    PixelFormat output_format{PixelFormat::Nv12};
    coremedia::VideoColorDescription output_color;
    std::string selected_name;
    detail::DecoderAcceleration actual_acceleration{detail::DecoderAcceleration::Unknown};
    bool selected_hardware{};
    bool selected_candidate_hardware{};
    bool asynchronous{};
    bool dxva_requested{};
    bool acceleration_query_complete{};
    bool acceleration_query_exhausted{};
    bool saw_dxgi_output{};
    std::uint32_t acceleration_query_attempts{};
    std::chrono::steady_clock::time_point next_acceleration_query{};
    std::uint32_t pending_input_requests{};
    bool configured{};
    bool sent_parameter_sets{};
    bool waiting_for_random_access{};

    explicit Impl(DecoderPreference value, bool pipeline)
        : preference(value), pipeline_readback(pipeline) {}

    ~Impl() { reset_transform(); }

    void reset_transform() noexcept {
        if (active_activation) (void)active_activation->ShutdownObject();
        output_type.Reset();
        transform.Reset();
        event_generator.Reset();
        active_activation.Reset();
        d3d_manager.Reset();
        d3d_context.Reset();
        d3d_device.Reset();
        for (auto& slot : shared_texture_slots) {
            slot.frame.reset();
            slot.mutex.Reset();
            slot.texture.Reset();
        }
        pending_readback.reset();
        for (auto& texture : readback_textures) texture.Reset();
        readback_write_index = 0;
        readback_format = DXGI_FORMAT_UNKNOWN;
        readback_width = readback_height = 0;
        minimum_output_bytes = 0;
        selected_name.clear();
        actual_acceleration = detail::DecoderAcceleration::Unknown;
        selected_hardware = false;
        selected_candidate_hardware = false;
        asynchronous = false;
        dxva_requested = false;
        acceleration_query_complete = false;
        acceleration_query_exhausted = false;
        saw_dxgi_output = false;
        acceleration_query_attempts = 0;
        next_acceleration_query = {};
        pending_input_requests = 0;
        configured = false;
        sent_parameter_sets = false;
    }

    void enable_common_attributes(bool request_dxva) {
        ComPtr<IMFAttributes> attributes;
        HRESULT low_latency_attribute_result = E_NOINTERFACE;
        bool d3d11_aware{};
        if (SUCCEEDED(transform->GetAttributes(&attributes))) {
            UINT32 async_attribute{};
            if (SUCCEEDED(attributes->GetUINT32(MF_TRANSFORM_ASYNC, &async_attribute)) &&
                async_attribute != 0) {
                asynchronous = true;
                check(attributes->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE),
                    "unlock asynchronous decoder MFT");
            }
            low_latency_attribute_result = attributes->SetUINT32(MF_LOW_LATENCY, TRUE);
            UINT32 aware{};
            d3d11_aware = SUCCEEDED(attributes->GetUINT32(MF_SA_D3D11_AWARE, &aware)) && aware != 0;
        }
        ComPtr<ICodecAPI> codec_api;
        HRESULT codec_result = E_NOINTERFACE;
        if (SUCCEEDED(transform.As(&codec_api))) {
            VARIANT value;
            VariantInit(&value);
            value.vt = VT_UI4;
            value.ulVal = TRUE;
            codec_result = codec_api->SetValue(&CODECAPI_AVLowLatencyMode, &value);
            VariantClear(&value);
        }
        logging::write(std::format(
            "mf_decoder attributes low_latency_hr=0x{:08X} codec_hr=0x{:08X} d3d11_aware={} async={}",
            static_cast<unsigned>(low_latency_attribute_result),
            static_cast<unsigned>(codec_result), d3d11_aware ? "true" : "false",
            asynchronous ? "true" : "false"));
        if (asynchronous) {
            check(transform.As(&event_generator),
                "query asynchronous decoder event generator");
        }

        if (!d3d11_aware || !request_dxva) {
            logging::write(std::format(
                "mf_decoder d3d11_manager=disabled policy={} d3d11_aware={} requested={}",
                decoder_preference_name(preference), d3d11_aware ? "true" : "false",
                request_dxva ? "true" : "false"));
            return;
        }
        D3D_FEATURE_LEVEL level{};
        constexpr D3D_FEATURE_LEVEL levels[] = {
            D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0};
        const auto device_result = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE,
            nullptr, D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            levels, static_cast<UINT>(std::size(levels)), D3D11_SDK_VERSION,
            &d3d_device, &level, &d3d_context);
        if (FAILED(device_result)) {
            d3d_device.Reset();
            d3d_context.Reset();
            logging::write(std::format(
                "mf_decoder d3d11_manager=unavailable stage=create_device hr=0x{:08X}",
                static_cast<unsigned>(device_result)));
            return;
        }
        ComPtr<ID3D10Multithread> multithread;
        check(d3d_device.As(&multithread),
            "query decoder D3D multithread protection");
        (void)multithread->SetMultithreadProtected(TRUE);
        if (!multithread->GetMultithreadProtected())
            throw std::runtime_error(
                "decoder D3D multithread protection could not be enabled");
        logging::write("mf_decoder d3d11_multithread_protected=true");
        UINT reset_token{};
        auto manager_result = MFCreateDXGIDeviceManager(&reset_token, &d3d_manager);
        if (SUCCEEDED(manager_result))
            manager_result = d3d_manager->ResetDevice(d3d_device.Get(), reset_token);
        if (SUCCEEDED(manager_result)) {
            manager_result = transform->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER,
                reinterpret_cast<ULONG_PTR>(d3d_manager.Get()));
        }
        if (FAILED(manager_result)) {
            d3d_manager.Reset();
            d3d_context.Reset();
            d3d_device.Reset();
            logging::write(std::format(
                "mf_decoder d3d11_manager=unavailable stage=attach hr=0x{:08X}",
                static_cast<unsigned>(manager_result)));
            return;
        }
        dxva_requested = true;
        logging::write(std::format("mf_decoder d3d11_manager=enabled feature_level=0x{:04X}",
            static_cast<unsigned>(level)));
    }

    void enforce_software_decoding(const DecoderCandidate& candidate) {
        if (preference != DecoderPreference::SoftwareCompatible) return;
        if (candidate.hardware || candidate.request_dxva || dxva_requested) {
            throw std::runtime_error(
                "software decoder policy selected a hardware/DXVA candidate");
        }
        if (format.video_codec() != coremedia::VideoCodec::H264) {
            // The public CodecAPI only exposes a legacy H.264 acceleration
            // switch. HEVC software operation is enforced by never attaching
            // a D3D device manager to the software MFT.
            logging::write(std::format(
                "mf_decoder software_enforcement candidate={} codec={} "
                "method=no_d3d11_manager codecapi=not_available result=software",
                candidate.name, codec_name(format.video_codec())));
            return;
        }

        ComPtr<ICodecAPI> codec_api;
        auto result = transform.As(&codec_api);
        VARIANT value;
        VariantInit(&value);
        value.vt = VT_UI4;
        value.ulVal = FALSE;
        if (SUCCEEDED(result)) {
            result = codec_api->SetValue(
                &CODECAPI_AVDecVideoAcceleration_H264, &value);
        }
        VariantClear(&value);
        logging::write(std::format(
            "mf_decoder software_enforcement candidate={} codec=h264 "
            "method=CODECAPI_AVDecVideoAcceleration_H264 value=false "
            "hr=0x{:08X} result={}",
            candidate.name, static_cast<unsigned>(result),
            SUCCEEDED(result) ? "software" : "rejected"));
        if (FAILED(result)) {
            throw std::runtime_error(std::format(
                "cannot enforce H.264 software decoding: 0x{:08X}",
                static_cast<unsigned>(result)));
        }
    }

    void select_output() {
        output_type.Reset();
        const bool prefer_p010 = format.bit_depth_luma > 8 || format.bit_depth_chroma > 8;
        const std::array<GUID, 2> preferred = prefer_p010
            ? std::array<GUID, 2>{MFVideoFormat_P010, MFVideoFormat_NV12}
            : std::array<GUID, 2>{MFVideoFormat_NV12, MFVideoFormat_P010};
        for (const auto& wanted : preferred) {
            for (DWORD index{};; ++index) {
                ComPtr<IMFMediaType> candidate;
                const auto result = transform->GetOutputAvailableType(0, index, &candidate);
                if (result == MF_E_NO_MORE_TYPES) break;
                check(result, "enumerate decoder output type");
                GUID subtype{};
                if (SUCCEEDED(candidate->GetGUID(MF_MT_SUBTYPE, &subtype)) && subtype == wanted &&
                    SUCCEEDED(transform->SetOutputType(0, candidate.Get(), 0))) {
                    output_type = std::move(candidate);
                    output_format = wanted == MFVideoFormat_P010 ? PixelFormat::P010 : PixelFormat::Nv12;
                    const auto output_bytes = detail::checked_video_buffer_size(
                        format.width, format.height, output_format);
                    if (!output_bytes) throw std::runtime_error("decoded output buffer size overflow");
                    minimum_output_bytes = *output_bytes;
                    output_color = color_description(output_type.Get(), format);
                    log_output_geometry(output_type.Get(), format);
                    return;
                }
            }
        }
        throw std::runtime_error("decoder exposes neither NV12 nor P010 output");
    }

    void activate_candidate(std::size_t index) {
        reset_transform();
        auto& candidate = candidates.at(index);
        if (candidate.use_clsid) {
            check(CoCreateInstance(candidate.clsid, nullptr, CLSCTX_INPROC_SERVER,
                IID_PPV_ARGS(&transform)), "create built-in video decoder");
        } else {
            check(candidate.activation->ActivateObject(IID_PPV_ARGS(&transform)),
                "activate enumerated video decoder");
            active_activation = candidate.activation;
        }
        enable_common_attributes(candidate.request_dxva);
    }

    void configure_candidate(std::size_t index) {
        if (!std::exchange(h264_candidate_prepared, false)) activate_candidate(index);
        const auto& candidate = candidates.at(index);
        enforce_software_decoding(candidate);

        ComPtr<IMFMediaType> input;
        check(MFCreateMediaType(&input), "create decoder input type");
        check(input->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video),
            "set decoder input major type");
        check(input->SetGUID(MF_MT_SUBTYPE, input_subtype(format.video_codec())),
            "set decoder input subtype");
        check(MFSetAttributeSize(input.Get(), MF_MT_FRAME_SIZE, format.width, format.height),
            "set decoder input frame size");
        check(MFSetAttributeRatio(input.Get(), MF_MT_FRAME_RATE, fps_numerator, fps_denominator),
            "set decoder input frame rate");
        check(input->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive),
            "set decoder input interlace mode");
        if (!environment_enabled("IPHONE_MIRROR_ALLOW_FRAME_REORDERING")) {
            check(input->SetUINT32(MF_MT_VIDEO_NO_FRAME_ORDERING, TRUE),
                "disable decoder frame reordering");
        }
        if (dxva_requested && format.video_codec() == coremedia::VideoCodec::H264)
            (void)input->SetUINT32(MF_MT_VIDEO_H264_NO_FMOASO, TRUE);
        const auto sequence_header = parameter_sets_annex_b(format);
        if (!sequence_header.empty()) {
            check(input->SetBlob(MF_MT_MPEG_SEQUENCE_HEADER, sequence_header.data(),
                static_cast<UINT32>(sequence_header.size())), "set decoder sequence header");
        }
        check(transform->SetInputType(0, input.Get(), 0), "set decoder input type");
        select_output();
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0),
            "begin decoder streaming");
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0),
            "start decoder stream");
        candidate_index = index;
        selected_name = candidate.name;
        selected_candidate_hardware = candidate.hardware;
        actual_acceleration = preference == DecoderPreference::SoftwareCompatible
            ? detail::DecoderAcceleration::Software
            : candidate.hardware ? detail::DecoderAcceleration::Hardware
            : !dxva_requested ? detail::DecoderAcceleration::Software
                              : detail::DecoderAcceleration::Unknown;
        selected_hardware = actual_acceleration == detail::DecoderAcceleration::Hardware;
        configured = true;
        sent_parameter_sets = false;
        logging::write(std::format(
            "mf_decoder selected={} candidate={} dxva_requested={} actual={} "
            "policy={} codec={} output={} size={}x{} "
            "bit_depth={}/{} primaries={} transfer={} matrix={} range={} hdr={}",
            selected_name, candidate.hardware ? "hardware_mft" : "software_mft",
            dxva_requested ? "true" : "false",
            acceleration_name(actual_acceleration),
            decoder_preference_name(preference), codec_name(format.video_codec()),
            pixel_format_name(output_format), format.width, format.height,
            format.bit_depth_luma, format.bit_depth_chroma,
            color_primaries_name(output_color.primaries),
            transfer_function_name(output_color.transfer),
            matrix_coefficients_name(output_color.matrix),
            color_range_name(output_color.range), output_color.is_hdr() ? "true" : "false"));
    }

    void select_first_working_candidate(std::size_t begin = 0) {
        std::string failures;
        for (std::size_t index = begin; index < candidates.size(); ++index) {
            try {
                configure_candidate(index);
                return;
            } catch (const std::exception& error) {
                logging::write(std::format(
                    "mf_decoder candidate_rejected name={} candidate={} "
                    "dxva_intent={} reason={}",
                    candidates[index].name,
                    candidates[index].hardware ? "hardware_mft" : "software_mft",
                    candidates[index].request_dxva ? "true" : "false",
                    error.what()));
                if (!failures.empty()) failures += "; ";
                failures += candidates[index].name + ": " + error.what();
            }
        }
        reset_transform();
        throw std::runtime_error("no compatible Media Foundation decoder: " + failures);
    }

    void configure(const coremedia::FormatDescription& value,
        std::uint32_t numerator, std::uint32_t denominator) {
        if (!value.is_video() || value.video_codec() == coremedia::VideoCodec::Unknown ||
            !detail::checked_video_buffer_size(value.width, value.height, PixelFormat::Nv12) ||
            numerator == 0 || denominator == 0) {
            throw std::invalid_argument("invalid AVC/HEVC format description or dimensions");
        }
        format = value;
        fps_numerator = numerator;
        fps_denominator = denominator;
        software_444.reset();
        reduced_bundled_deblocking = false;
        limited_bundled_output = false;
        if (format.video_codec() == coremedia::VideoCodec::H264 && format.chroma_format == 3) {
            h264_candidate_prepared = false;
            candidates.clear();
            reset_transform();
            software_444 = std::make_unique<BundledH264Decoder>(format);
            software_444->set_frame_buffer_pool(bundled_frame_buffers);
            selected_name = "FFmpeg H264 High 4:4:4 decoder";
            actual_acceleration = detail::DecoderAcceleration::Software;
            selected_hardware = false;
            output_format = PixelFormat::Nv12;
            configured = true;
            waiting_for_random_access = false;
            logging::write(std::format("video_decoder selected=ffmpeg_h264_444 size={}x{} runtime=software",
                format.width, format.height));
            return;
        }
        if (!h264_candidate_prepared || format.video_codec() != coremedia::VideoCodec::H264) {
            h264_candidate_prepared = false;
            candidates = decoder_candidates(format.video_codec(), preference);
        }
        if (candidates.empty()) throw std::runtime_error("no Media Foundation video decoder is installed");
        waiting_for_random_access = false;
        select_first_working_candidate();
    }

    void report_acceleration_mode() {
        constexpr std::uint32_t MaxQueryAttempts = 8;
        constexpr auto QueryInterval = std::chrono::milliseconds(250);
        if (preference == DecoderPreference::SoftwareCompatible ||
            acceleration_query_complete || acceleration_query_exhausted) {
            return;
        }
        const auto now = std::chrono::steady_clock::now();
        if (now < next_acceleration_query) return;
        next_acceleration_query = now + QueryInterval;
        ++acceleration_query_attempts;

        ComPtr<ICodecAPI> codec_api;
        HRESULT result = transform.As(&codec_api);
        VARIANT value;
        VariantInit(&value);
        if (SUCCEEDED(result))
            result = codec_api->GetValue(&CODECAPI_AVDecVideoDXVAMode, &value);
        std::int32_t mode = -1;
        if (SUCCEEDED(result)) {
            if (value.vt == VT_UI4 &&
                value.ulVal <= static_cast<ULONG>(std::numeric_limits<std::int32_t>::max())) {
                mode = static_cast<std::int32_t>(value.ulVal);
            }
            else if (value.vt == VT_I4) mode = value.lVal;
        }
        VariantClear(&value);
        const auto reported = detail::classify_dxva_mode(mode);
        if (reported != detail::DecoderAcceleration::Unknown) {
            actual_acceleration = reported;
            selected_hardware = reported == detail::DecoderAcceleration::Hardware;
            acceleration_query_complete = true;
        } else if (acceleration_query_attempts >= MaxQueryAttempts) {
            acceleration_query_exhausted = true;
            // Some inbox MFTs do not expose CODECAPI_AVDecVideoDXVAMode. A
            // DXGI-backed sample is definitive hardware evidence; after the
            // bounded query window, CPU-backed output from a software MFT is
            // definitive enough to avoid reporting "detecting" forever.
            actual_acceleration = selected_candidate_hardware || saw_dxgi_output
                ? detail::DecoderAcceleration::Hardware
                : detail::DecoderAcceleration::Software;
            selected_hardware =
                actual_acceleration == detail::DecoderAcceleration::Hardware;
            acceleration_query_complete = true;
        }
        logging::write(std::format(
            "mf_decoder acceleration candidate={} dxva_requested={} "
            "query_attempt={}/{} query_hr=0x{:08X} dxva_mode={} actual={} state={}",
            selected_candidate_hardware ? "hardware_mft" : "software_mft",
            dxva_requested ? "true" : "false", acceleration_query_attempts,
            MaxQueryAttempts, static_cast<unsigned>(result), mode,
            acceleration_name(actual_acceleration),
            acceleration_query_complete ? "resolved" :
                acceleration_query_exhausted ? "exhausted" : "retry"));
    }

    bool try_share_dxgi_output(ID3D11Texture2D* source, UINT source_subresource,
        const D3D11_TEXTURE2D_DESC& source_description, DecodedFrame& frame) {
        if (!source || !d3d_device || !d3d_context || format.width == 0 ||
            format.height == 0 || source_description.Width < format.width ||
            source_description.Height < format.height)
            return false;
        SharedTextureSlot* selected_slot = nullptr;
        for (auto& slot : shared_texture_slots) {
            if (slot.frame && slot.frame.use_count() != 1) continue;
            if (slot.frame && slot.frame->width == format.width &&
                slot.frame->height == format.height &&
                slot.frame->pixel_format == output_format) {
                selected_slot = &slot;
                break;
            }
            if (!selected_slot) selected_slot = &slot;
        }
        if (!selected_slot) {
            const auto now = std::chrono::steady_clock::now();
            if (last_pool_exhausted_log.time_since_epoch().count() == 0 ||
                now - last_pool_exhausted_log >= std::chrono::seconds(1)) {
                last_pool_exhausted_log = now;
                logging::write("mf_decoder dxgi_zero_copy_pool_exhausted fallback=cpu");
            }
            return false;
        }
        if (selected_slot->frame &&
            (selected_slot->frame->width != format.width ||
             selected_slot->frame->height != format.height ||
             selected_slot->frame->pixel_format != output_format)) {
            selected_slot->frame.reset();
            selected_slot->mutex.Reset();
            selected_slot->texture.Reset();
        }

        D3D11_TEXTURE2D_DESC shared_description{};
        shared_description.Width = format.width;
        shared_description.Height = format.height;
        shared_description.MipLevels = 1;
        shared_description.ArraySize = 1;
        shared_description.Format = output_format == PixelFormat::P010
            ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12;
        shared_description.SampleDesc.Count = 1;
        shared_description.Usage = D3D11_USAGE_DEFAULT;
        shared_description.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        shared_description.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE |
            D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;

        if (!selected_slot->texture) {
            if (FAILED(d3d_device->CreateTexture2D(&shared_description, nullptr,
                    &selected_slot->texture))) return false;
            if (FAILED(selected_slot->texture.As(&selected_slot->mutex))) {
                selected_slot->texture.Reset();
                return false;
            }
        }
        const auto acquire_key = selected_slot->frame ? 1U : 0U;
        if (selected_slot->mutex->AcquireSync(acquire_key, 1000) != WAIT_OBJECT_0)
            return false;
        const D3D11_BOX visible_box{0, 0, 0, format.width, format.height, 1};
        d3d_context->CopySubresourceRegion(selected_slot->texture.Get(), 0, 0, 0, 0,
            source, source_subresource, &visible_box);
        const auto release_hr = selected_slot->mutex->ReleaseSync(1);
        if (FAILED(release_hr)) {
            // The keyed mutex is now in an inconsistent state; record the
            // HRESULT so consumers are not left blocking silently on the next
            // AcquireSync before giving up on this slot.
            logging::write(std::format(
                "mf_decoder keyed_mutex release failed hr=0x{:08X}",
                static_cast<unsigned int>(release_hr)));
            return false;
        }

        if (!selected_slot->frame) {
            ComPtr<IDXGIResource1> resource;
            if (FAILED(selected_slot->texture.As(&resource))) return false;
            HANDLE shared_handle{};
            const auto handle_result = resource->CreateSharedHandle(nullptr,
                DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, nullptr,
                &shared_handle);
            if (FAILED(handle_result) || !shared_handle) return false;
            selected_slot->frame = std::make_shared<DecodedFrame::SharedGpuFrame>();
            selected_slot->frame->shared_handle = shared_handle;
            selected_slot->frame->width = format.width;
            selected_slot->frame->height = format.height;
            selected_slot->frame->pixel_format = output_format;
        }
        frame.gpu_frame = selected_slot->frame;
        frame.stride = static_cast<std::int32_t>(format.width *
            (output_format == PixelFormat::P010 ? 2U : 1U));
        const auto now = std::chrono::steady_clock::now();
        if (last_shared_frame_log.time_since_epoch().count() == 0 ||
            now - last_shared_frame_log >= std::chrono::seconds(1)) {
            last_shared_frame_log = now;
            logging::write(std::format(
                "mf_decoder dxgi_zero_copy_shared size={}x{} format={} source={}x{}",
                format.width, format.height, pixel_format_name(output_format),
                source_description.Width, source_description.Height));
        }
        return true;
    }

    bool copy_dxgi_output(IMFSample* sample, DecodedFrame& frame) {
        if (!sample || !d3d_context) return false;
        ComPtr<IMFMediaBuffer> buffer;
        if (FAILED(sample->GetBufferByIndex(0, &buffer))) return false;
        ComPtr<IMFDXGIBuffer> dxgi_buffer;
        if (FAILED(buffer.As(&dxgi_buffer))) return false;

        ComPtr<ID3D11Texture2D> source;
        check(dxgi_buffer->GetResource(IID_PPV_ARGS(&source)),
            "get decoder DXGI output texture");
        UINT source_subresource{};
        check(dxgi_buffer->GetSubresourceIndex(&source_subresource),
            "get decoder DXGI output subresource");
        D3D11_TEXTURE2D_DESC description{};
        source->GetDesc(&description);
        const auto expected_format = output_format == PixelFormat::P010
            ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12;
        if (description.Format != expected_format ||
            description.Width > D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION ||
            description.Height > D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION) {
            throw std::runtime_error(std::format(
                "unexpected decoder DXGI output format={} size={}x{} visible={}x{} "
                "mips={} array={} subresource={} samples={}",
                static_cast<unsigned>(description.Format), description.Width,
                description.Height, format.width, format.height,
                description.MipLevels, description.ArraySize, source_subresource,
                description.SampleDesc.Count));
        }
        // Keep decoded frames private to the decoder device. Sharing the NV12
        // texture through a keyed mutex with each preview device looked
        // efficient, but an iOS portrait-to-landscape format change can leave
        // the consumer keyed mutex behind a pending Present. That stalls the
        // decoder/USB receive path until iOS ends mirroring. The DXVA decoder
        // remains enabled; only the final frame hand-off uses the established
        // CPU copy path, which has no cross-device synchronization.
        const auto component_bytes = output_format == PixelFormat::P010 ? 2ULL : 1ULL;
        const auto minimum_pitch_64 =
            (static_cast<std::uint64_t>(description.Width) +
                (description.Width & 1U)) * component_bytes;
        if (minimum_pitch_64 > std::numeric_limits<std::uint32_t>::max() ||
            !detail::checked_dxgi_readback_layout(
                format.width, format.height, description.Width, description.Height,
                description.MipLevels, description.ArraySize, source_subresource,
                description.SampleDesc.Count,
                static_cast<std::uint32_t>(minimum_pitch_64), output_format)) {
            throw std::runtime_error(std::format(
                "unsafe decoder DXGI source layout size={}x{} visible={}x{} "
                "mips={} array={} subresource={} samples={} max_padding={} max_bytes={}",
                description.Width, description.Height, format.width, format.height,
                description.MipLevels, description.ArraySize, source_subresource,
                description.SampleDesc.Count, detail::MaxDxgiAllocationPadding,
                detail::MaxDxgiReadbackBytes));
        }
        if (!readback_textures[0] || readback_format != description.Format ||
            readback_width != description.Width || readback_height != description.Height) {
            pending_readback.reset();
            readback_write_index = 0;
            auto readback = description;
            readback.MipLevels = 1;
            readback.ArraySize = 1;
            readback.SampleDesc.Count = 1;
            readback.SampleDesc.Quality = 0;
            readback.Usage = D3D11_USAGE_STAGING;
            readback.BindFlags = 0;
            readback.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            readback.MiscFlags = 0;
            for (auto& texture : readback_textures) {
                texture.Reset();
                check(d3d_device->CreateTexture2D(&readback, nullptr, &texture),
                    "create decoder DXGI readback texture");
            }
            readback_format = description.Format;
            readback_width = description.Width;
            readback_height = description.Height;
        }

        d3d_context->CopySubresourceRegion(readback_textures[readback_write_index].Get(), 0, 0, 0, 0,
            source.Get(), source_subresource, nullptr);
        if (!pipeline_readback) {
            readback_into_frame(frame, readback_textures[readback_write_index].Get());
            saw_dxgi_output = true;
            actual_acceleration = detail::DecoderAcceleration::Hardware;
            selected_hardware = true;
            acceleration_query_complete = true;
            return true;
        }
        // Submit this copy now and read the previous surface. Mapping the
        // just-decoded texture serializes GPU decode, GPU copy and CPU work;
        // under camera/OBS load it can stall long enough to overflow the
        // compressed input queue. One frame of latency lets these overlap.
        d3d_context->Flush();
        auto previous = std::exchange(pending_readback, frame);
        readback_write_index ^= 1U;
        saw_dxgi_output = true;
        actual_acceleration = detail::DecoderAcceleration::Hardware;
        selected_hardware = true;
        acceleration_query_complete = true;
        if (!previous) {
            frame.width = frame.height = 0;
            return true;
        }
        frame = std::move(*previous);
        readback_into_frame(frame, readback_textures[readback_write_index].Get());
        return true;
    }

    void readback_into_frame(DecodedFrame& frame, ID3D11Texture2D* texture) {
        D3D11_MAPPED_SUBRESOURCE mapped{};
        check(d3d_context->Map(texture, 0, D3D11_MAP_READ, 0, &mapped),
            "map decoder DXGI readback texture");
        try {
            const auto source_layout = detail::checked_dxgi_readback_layout(
                frame.width, frame.height, readback_width, readback_height,
                1, 1, 0, 1, mapped.RowPitch, frame.pixel_format);
            const auto visible_layout = detail::checked_dxgi_readback_layout(
                frame.width, frame.height, frame.width, frame.height,
                1, 1, 0, 1, mapped.RowPitch, frame.pixel_format);
            if (!mapped.pData || !source_layout || !visible_layout) {
                throw std::runtime_error(std::format(
                    "invalid decoder DXGI mapped layout row_pitch={} allocation={}x{} "
                    "visible={}x{} max_bytes={}",
                    mapped.RowPitch, readback_width, readback_height,
                    frame.width, frame.height, detail::MaxDxgiReadbackBytes));
            }
            const auto* source_bytes = static_cast<const std::uint8_t*>(mapped.pData);
            const auto y_bytes = static_cast<std::size_t>(frame.height) * mapped.RowPitch;
            const auto chroma_bytes = static_cast<std::size_t>(
                (static_cast<std::uint64_t>(frame.height) + 1ULL) / 2ULL) *
                mapped.RowPitch;
            frame.nv12.reserve(visible_layout->total_bytes);
            frame.nv12.insert(frame.nv12.end(), source_bytes, source_bytes + y_bytes);
            const auto* source_chroma = source_bytes +
                static_cast<std::size_t>(readback_height) * mapped.RowPitch;
            frame.nv12.insert(frame.nv12.end(), source_chroma,
                source_chroma + chroma_bytes);
            frame.stride = static_cast<std::int32_t>(mapped.RowPitch);
        } catch (...) {
            d3d_context->Unmap(texture, 0);
            throw;
        }
        d3d_context->Unmap(texture, 0);
    }

    std::optional<DecodedFrame> receive_output() {
        for (;;) {
            const auto output_started = std::chrono::steady_clock::now();
            MFT_OUTPUT_STREAM_INFO stream_info{};
            check(transform->GetOutputStreamInfo(0, &stream_info),
                "get decoder output stream info");
            ComPtr<IMFSample> sample;
            if ((stream_info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) == 0) {
                ComPtr<IMFMediaBuffer> buffer;
                check(MFCreateSample(&sample), "create decoder output sample");
                check(MFCreateMemoryBuffer(std::max<DWORD>(stream_info.cbSize,
                    minimum_output_bytes), &buffer), "create decoder output buffer");
                check(sample->AddBuffer(buffer.Get()), "attach decoder output buffer");
            }
            MFT_OUTPUT_DATA_BUFFER output{};
            output.dwStreamID = 0;
            output.pSample = sample.Get();
            DWORD status{};
            const auto process_started = std::chrono::steady_clock::now();
            const auto result = transform->ProcessOutput(0, 1, &output, &status);
            const auto process_finished = std::chrono::steady_clock::now();
            ComPtr<IMFCollection> output_events;
            if (output.pEvents) output_events.Attach(output.pEvents);
            // When MFT_OUTPUT_STREAM_PROVIDES_SAMPLES is set, ProcessOutput
            // returns a new sample reference. Adopt it immediately so stream
            // change, failure, and early-return paths release it exactly once.
            ComPtr<IMFSample> transform_sample;
            if (output.pSample && output.pSample != sample.Get())
                transform_sample.Attach(output.pSample);
            IMFSample* decoded_sample = transform_sample
                ? transform_sample.Get() : sample.Get();
            if (result == MF_E_TRANSFORM_NEED_MORE_INPUT) return std::nullopt;
            if (result == MF_E_TRANSFORM_STREAM_CHANGE) {
                select_output();
                continue;
            }
            check(result, "decoder ProcessOutput");
            if (!decoded_sample) return std::nullopt;

            DecodedFrame frame;
            frame.width = format.width;
            frame.height = format.height;
            frame.pixel_format = output_format;
            // Hardware MFTs may attach updated mastering/color information to
            // individual samples. Prefer it over the initial media type, as a
            // stream can switch between SDR and HDR without changing geometry.
            frame.color = color_description(decoded_sample, format, &output_color);
            LONGLONG time{};
            if (SUCCEEDED(decoded_sample->GetSampleTime(&time))) frame.timestamp_100ns = time;
            if (!copy_dxgi_output(decoded_sample, frame)) {
                ComPtr<IMFMediaBuffer> contiguous;
                check(decoded_sample->ConvertToContiguousBuffer(&contiguous),
                    "make decoder output contiguous");
                BYTE* source{};
                DWORD current{};
                check(contiguous->Lock(&source, nullptr, &current), "lock decoder output");
                try {
                    frame.nv12.assign(source, source + current);
                } catch (...) {
                    contiguous->Unlock();
                    throw;
                }
                contiguous->Unlock();
            }
            if (frame.width == 0) continue; // first pipelined GPU readback
            static std::atomic<std::uint64_t> output_count{};
            if (++output_count % 120 == 0) {
                const auto now = std::chrono::steady_clock::now();
                logging::write(std::format(
                    "mf_decoder output_timing allocation_ms={:.3f} process_ms={:.3f} readback_ms={:.3f}",
                    std::chrono::duration<double, std::milli>(process_started - output_started).count(),
                    std::chrono::duration<double, std::milli>(process_finished - process_started).count(),
                    std::chrono::duration<double, std::milli>(now - process_finished).count()));
            }
            report_acceleration_mode();
            UINT32 raw_stride{};
            if (frame.stride != 0) {
                // DXGI readback preserves the actual row pitch.
            } else if (output_type && SUCCEEDED(output_type->GetUINT32(
                    MF_MT_DEFAULT_STRIDE, &raw_stride))) {
                frame.stride = static_cast<std::int32_t>(raw_stride);
            } else {
                frame.stride = static_cast<std::int32_t>(format.width *
                    (output_format == PixelFormat::P010 ? 2U : 1U));
            }
            return frame;
        }
    }

    void handle_async_event(IMFMediaEvent* event,
        std::vector<DecodedFrame>& decoded, bool& drain_complete) {
        HRESULT event_status{};
        check(event->GetStatus(&event_status), "read asynchronous decoder event status");
        check(event_status, "asynchronous decoder event");
        MediaEventType type{MEUnknown};
        check(event->GetType(&type), "read asynchronous decoder event type");
        if (type == METransformNeedInput) {
            UINT32 stream_id{};
            if (SUCCEEDED(event->GetUINT32(MF_EVENT_MFT_INPUT_STREAM_ID, &stream_id)) &&
                stream_id != 0) throw std::runtime_error("decoder requested an unknown input stream");
            if (pending_input_requests != std::numeric_limits<std::uint32_t>::max())
                ++pending_input_requests;
        } else if (type == METransformHaveOutput) {
            if (auto output = receive_output()) decoded.push_back(std::move(*output));
        } else if (type == METransformDrainComplete) {
            drain_complete = true;
        }
    }

    bool get_async_event(DWORD flags, std::vector<DecodedFrame>& decoded,
        bool& drain_complete) {
        ComPtr<IMFMediaEvent> event;
        const auto result = event_generator->GetEvent(flags, &event);
        if (result == MF_E_NO_EVENTS_AVAILABLE) return false;
        check(result, "get asynchronous decoder event");
        handle_async_event(event.Get(), decoded, drain_complete);
        return true;
    }

    void pump_available_async_events(std::vector<DecodedFrame>& decoded) {
        bool drain_complete{};
        while (get_async_event(MF_EVENT_FLAG_NO_WAIT, decoded, drain_complete)) {}
    }

    void wait_for_async_input(std::vector<DecodedFrame>& decoded) {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(2);
        bool drain_complete{};
        while (pending_input_requests == 0) {
            if (!get_async_event(MF_EVENT_FLAG_NO_WAIT, decoded, drain_complete)) {
                if (std::chrono::steady_clock::now() >= deadline)
                    throw std::runtime_error("asynchronous decoder input request timed out");
                std::this_thread::sleep_for(std::chrono::milliseconds(1));
            }
        }
    }

    std::vector<DecodedFrame> decode_once(std::span<const std::uint8_t> source,
        std::int64_t timestamp, std::int64_t duration, bool random_access) {
        // Reuse a per-thread buffer across frames to avoid per-frame heap
        // allocation on the decode hot path. Only the first frame (which
        // prepends parameter sets) allocates a fresh vector.
        thread_local static std::vector<std::uint8_t> annex_b_buffer;
        length_prefixed_to_annex_b(source, format.nalu_length_size, annex_b_buffer);
        const std::vector<std::uint8_t>* encoded = &annex_b_buffer;
        std::vector<std::uint8_t> parameter_sets_storage;
        if (!sent_parameter_sets) {
            parameter_sets_storage = parameter_sets_annex_b(format);
            parameter_sets_storage.insert(parameter_sets_storage.end(),
                annex_b_buffer.begin(), annex_b_buffer.end());
            encoded = &parameter_sets_storage;
            sent_parameter_sets = true;
        }
        if (encoded->size() > std::numeric_limits<DWORD>::max())
            throw std::runtime_error("compressed video sample is too large");
        ComPtr<IMFSample> sample;
        ComPtr<IMFMediaBuffer> buffer;
        check(MFCreateSample(&sample), "create decoder input sample");
        check(MFCreateMemoryBuffer(static_cast<DWORD>(encoded->size()), &buffer),
            "create decoder input buffer");
        BYTE* destination{};
        DWORD capacity{};
        check(buffer->Lock(&destination, &capacity, nullptr), "lock decoder input buffer");
        std::copy(encoded->begin(), encoded->end(), destination);
        buffer->Unlock();
        check(buffer->SetCurrentLength(static_cast<DWORD>(encoded->size())),
            "set decoder input length");
        check(sample->AddBuffer(buffer.Get()), "attach decoder input buffer");
        check(sample->SetSampleTime(timestamp), "set decoder sample time");
        check(sample->SetSampleDuration(std::max<std::int64_t>(1, duration)),
            "set decoder sample duration");
        if (random_access) check(sample->SetUINT32(MFSampleExtension_CleanPoint, TRUE),
            "mark decoder clean point");

        std::vector<DecodedFrame> decoded;
        if (asynchronous) {
            wait_for_async_input(decoded);
            --pending_input_requests;
            check(transform->ProcessInput(0, sample.Get(), 0),
                "asynchronous decoder ProcessInput");
            pump_available_async_events(decoded);
            return decoded;
        }
        auto input_result = transform->ProcessInput(0, sample.Get(), 0);
        while (input_result == MF_E_NOTACCEPTING) {
            auto pending = receive_output();
            if (!pending) {
                check(input_result,
                    "decoder ProcessInput (no output while not accepting)");
                throw std::runtime_error(
                    "decoder accepted no input and produced no output");
            }
            decoded.push_back(std::move(*pending));
            input_result = transform->ProcessInput(0, sample.Get(), 0);
        }
        check(input_result, "decoder ProcessInput");
        while (auto output = receive_output()) decoded.push_back(std::move(*output));
        return decoded;
    }

    std::vector<DecodedFrame> drain() {
        if (!configured) return {};
        if (software_444) return software_444->drain();
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0),
            "end decoder stream");
        check(transform->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0),
            "drain decoder");
        std::vector<DecodedFrame> decoded;
        if (!asynchronous) {
            while (auto output = receive_output()) decoded.push_back(std::move(*output));
            drain_readback(decoded);
            return decoded;
        }
        bool drain_complete{};
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (!drain_complete) {
            if (!get_async_event(MF_EVENT_FLAG_NO_WAIT, decoded, drain_complete)) {
                if (std::chrono::steady_clock::now() >= deadline)
                    throw std::runtime_error("asynchronous decoder drain timed out");
                std::this_thread::sleep_for(std::chrono::milliseconds(1));
            }
        }
        drain_readback(decoded);
        return decoded;
    }

    void drain_readback(std::vector<DecodedFrame>& decoded) {
        if (!pending_readback) return;
        auto last = std::move(*pending_readback);
        pending_readback.reset();
        readback_into_frame(last, readback_textures[readback_write_index ^ 1U].Get());
        decoded.push_back(std::move(last));
    }

    void flush() {
        pending_readback.reset();
        readback_write_index = 0;
        if (software_444) {
            software_444->flush();
            waiting_for_random_access = true;
            return;
        }
        if (!transform) return;
        check(transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0), "flush decoder");
        pending_input_requests = 0;
        if (asynchronous && event_generator) {
            for (;;) {
                ComPtr<IMFMediaEvent> event;
                if (event_generator->GetEvent(MF_EVENT_FLAG_NO_WAIT, &event) ==
                    MF_E_NO_EVENTS_AVAILABLE) break;
                if (!event) break;
            }
            check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0), "restart flushed decoder");
        }
        sent_parameter_sets = false;
        waiting_for_random_access = true;
    }

    std::vector<DecodedFrame> decode(std::span<const std::uint8_t> sample,
        std::int64_t timestamp, std::int64_t duration) {
        if (!configured) throw std::logic_error("video decoder is not configured");
        const bool random_access = detail::is_random_access_sample(format, sample);
        if (waiting_for_random_access && !random_access) return {};
        if (random_access) waiting_for_random_access = false;
        if (software_444) return software_444->decode(sample, timestamp);
        return detail::decode_with_fallback([&]() -> std::vector<DecodedFrame> {
            if (waiting_for_random_access) return {};
            return decode_once(sample, timestamp, duration, random_access);
        }, [&](const std::exception& error) {
            const auto failed_name = selected_name;
            logging::write(std::format(
                "mf_decoder runtime_failure selected={} random_access={} reason={}",
                failed_name, random_access ? "true" : "false", error.what()));
            const auto next = candidate_index == std::numeric_limits<std::size_t>::max()
                ? candidates.size() : candidate_index + 1U;
            if (next >= candidates.size()) return false;
            select_first_working_candidate(next);
            logging::write(std::format("mf_decoder fallback from={} to={}",
                failed_name, selected_name));
            if (!random_access) waiting_for_random_access = true;
            return true;
        });
    }
};

MediaFoundationVideoDecoder::MediaFoundationVideoDecoder(DecoderPreference preference,
    bool pipeline_readback) {
    const auto com_result = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(com_result) && com_result != RPC_E_CHANGED_MODE)
        check(com_result, "CoInitializeEx");
    com_initialized_ = SUCCEEDED(com_result);
    try {
        ensure_media_foundation();
        impl_ = std::make_unique<Impl>(preference, pipeline_readback);
    } catch (...) {
        impl_.reset();
        if (com_initialized_) {
            CoUninitialize();
            com_initialized_ = false;
        }
        throw;
    }
}

MediaFoundationVideoDecoder::~MediaFoundationVideoDecoder() {
    impl_.reset();
    if (com_initialized_) CoUninitialize();
}

void MediaFoundationVideoDecoder::prepare_h264() {
    if (impl_->configured || impl_->h264_candidate_prepared) return;
    impl_->candidates = decoder_candidates(coremedia::VideoCodec::H264, impl_->preference);
    if (!impl_->candidates.empty()) {
        impl_->activate_candidate(0);
        impl_->h264_candidate_prepared = true;
    }
}

void MediaFoundationVideoDecoder::configure(const coremedia::FormatDescription& format,
    std::uint32_t fps_numerator, std::uint32_t fps_denominator) {
    impl_->configure(format, fps_numerator, fps_denominator);
}

std::vector<DecodedFrame> MediaFoundationVideoDecoder::decode(
    std::span<const std::uint8_t> sample, std::int64_t timestamp_100ns,
    std::int64_t duration_100ns) {
    return impl_->decode(sample, timestamp_100ns, duration_100ns);
}

std::vector<DecodedFrame> MediaFoundationVideoDecoder::drain() {
    return impl_->drain();
}

void MediaFoundationVideoDecoder::flush() {
    impl_->flush();
}

void MediaFoundationVideoDecoder::set_bundled_h264_frame_buffer_pool(
    std::shared_ptr<Nv12FrameBufferPool> pool) noexcept {
    impl_->bundled_frame_buffers = std::move(pool);
    if (impl_->software_444) impl_->software_444->set_frame_buffer_pool(impl_->bundled_frame_buffers);
}

void MediaFoundationVideoDecoder::set_bundled_h264_reduced_deblocking(bool enabled) noexcept {
    if (impl_->software_444 && impl_->reduced_bundled_deblocking != enabled) {
        impl_->software_444->set_reduced_deblocking(enabled);
        impl_->reduced_bundled_deblocking = enabled;
    }
}

void MediaFoundationVideoDecoder::set_bundled_h264_output_limited(bool enabled) noexcept {
    if (impl_->software_444 && impl_->limited_bundled_output != enabled) {
        impl_->software_444->set_output_limited(enabled);
        impl_->limited_bundled_output = enabled;
    }
}

void MediaFoundationVideoDecoder::set_bundled_h264_preference(DecoderPreference preference) noexcept {
    if (impl_->software_444) impl_->preference = preference;
}

bool MediaFoundationVideoDecoder::can_adjust_bundled_h264_buffer() const noexcept {
    return impl_->software_444 && impl_->software_444->has_adjustable_frame_buffer() &&
        impl_->software_444->can_recreate_from_format();
}

bool MediaFoundationVideoDecoder::can_recreate_bundled_h264() const noexcept {
    return impl_->software_444 && impl_->software_444->can_recreate_from_format();
}

std::optional<std::vector<DecodedFrame>> MediaFoundationVideoDecoder::switch_bundled_h264_at_keyframe(
    std::span<const std::uint8_t> sample, std::int64_t timestamp_100ns,
    bool reduce_frame_buffer) {
    const auto& format = impl_->format;
    if (!can_recreate_bundled_h264() || !detail::is_random_access_sample(format, sample) ||
        h264::has_unlisted_parameter_sets(sample, format.nalu_length_size,
            format.sequence_parameter_sets, format.picture_parameter_sets))
        return std::nullopt;
    auto replacement = std::make_unique<BundledH264Decoder>(format, reduce_frame_buffer);
    replacement->set_frame_buffer_pool(impl_->bundled_frame_buffers);
    if (impl_->reduced_bundled_deblocking) replacement->set_reduced_deblocking(true);
    if (impl_->limited_bundled_output) replacement->set_output_limited(true);
    auto new_frames = replacement->decode(sample, timestamp_100ns);
    std::vector<DecodedFrame> frames;
    try {
        frames = impl_->software_444->drain();
    } catch (const std::runtime_error& error) {
        // The new context has accepted the IDR and can continue even if a
        // damaged picture was still buffered in the old context.
        logging::write(std::format("ffmpeg_h264_444 old_context_drain_failed error={}", error.what()));
    }
    frames.insert(frames.end(), std::make_move_iterator(new_frames.begin()),
        std::make_move_iterator(new_frames.end()));
    impl_->software_444 = std::move(replacement);
    impl_->waiting_for_random_access = false;
    return frames;
}

DecoderPreference MediaFoundationVideoDecoder::preference() const noexcept {
    return impl_->preference;
}

std::string_view MediaFoundationVideoDecoder::selected_decoder_name() const noexcept {
    return impl_->selected_name;
}

DecoderAcceleration MediaFoundationVideoDecoder::decoder_acceleration() const noexcept {
    return impl_->actual_acceleration;
}

bool MediaFoundationVideoDecoder::selected_decoder_is_hardware() const noexcept {
    return impl_->selected_hardware;
}

PixelFormat MediaFoundationVideoDecoder::output_pixel_format() const noexcept {
    return impl_->output_format;
}

} // namespace iPhoneMirror::media
