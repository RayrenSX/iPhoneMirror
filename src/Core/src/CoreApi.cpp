#include "iPhoneMirror/CoreApi.h"

#include "Device/DeviceManager.h"
#include "Device/AppleUsbDiscovery.h"
#include "Capture/CaptureSession.h"
#include "Capture/UsbDisplaySize.h"
#include "../../Shared/Devices/WirelessDisplayCapability.h"
#include "Capture/WirelessCaptureSession.h"
#include "Capture/WirelessReceiverHub.h"
#include "Logging.h"
#include "Media/SdrBgraConverter.h"
#include "Renderer/D3D11PreviewRenderer.h"
#include "Renderer/PreviewRecording.h"
#include "Renderer/DlssOutput.h"
#include "Renderer/FrameGenerator.h"
#include "Transport/LibUsb0Readiness.h"
#include "Transport/Socket.h"

#include <algorithm>
#include <cmath>
#include <cwchar>
#include <cstring>
#include <exception>
#include <atomic>
#include <mutex>
#include <shared_mutex>
#include <string>
#include <string_view>
#include <vector>
#include <memory>
#include <limits>
#include <chrono>
#include <unordered_map>
#include <unordered_set>
#include <Windows.h>

namespace {

std::mutex state_mutex;
std::mutex preview_window_mutex;
std::mutex device_metadata_mutex;
std::shared_mutex initialization_mutex;
bool initialized{};
thread_local std::wstring last_error;
iPhoneMirror::device::DeviceManager device_manager;
std::unordered_map<std::string, std::wstring> product_type_cache;
std::unordered_map<std::string, iPhoneMirror::DeviceAppearanceInfo> device_appearance_cache;
thread_local std::vector<iPhoneMirror::device::DeviceRecord> device_refresh_snapshot;
thread_local bool device_refresh_snapshot_valid{};
std::unique_ptr<iPhoneMirror::capture::ICaptureSession> capture_session;
std::unique_ptr<iPhoneMirror::renderer::D3D11PreviewRenderer> preview_renderer;
HWND preview_renderer_window{};
std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> wireless_receiver;
std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> media_cast_receiver;
iPhoneMirror::capture::CapturePreferences capture_preferences;
float preview_corner_radius{0.1784F};
float preview_corner_exponent{2.36F};

struct MultiSessionContext {
    mutable std::shared_mutex lifecycle_mutex;
    std::mutex renderers_mutex;
    std::shared_ptr<iPhoneMirror::capture::ICaptureSession> capture;
    std::unordered_map<HWND, std::unique_ptr<iPhoneMirror::renderer::D3D11PreviewRenderer>> renderers;
    std::weak_ptr<iPhoneMirror::renderer::DlssOutput> stream_output;
    std::weak_ptr<iPhoneMirror::renderer::PreviewRecording> preview_recording;
    iPhoneMirror::capture::CapturePreferences preferences;
    std::uint32_t interpolation_fps{}, interpolation_mode{}, interpolation_adapter{}, interpolation_multiplier{};
    float corner_radius{0.1784F};
    float corner_exponent{2.36F};
    std::string wired_device_identity;
    bool stopped{};
    std::atomic_bool accepting_renderers{true};
};

std::unordered_map<iPhoneMirror::SessionHandle, std::shared_ptr<MultiSessionContext>> multi_sessions;
// Reserve before USB preflight and release after the capture object is
// destroyed. This prevents concurrent starts and start/teardown overlap.
std::unordered_set<std::string> wired_session_reservations;
iPhoneMirror::SessionHandle next_session_handle{1};

// Caller holds preview_window_mutex. A flip-model swap chain is exclusive to
// its HWND across every capture mode, not merely within one session map.
// All paths that remove an owner keep this mutex until its renderer is fully
// destroyed, including session stop/destroy and core shutdown.
void release_preview_window_owners(HWND window, const MultiSessionContext* keep = nullptr) {
    std::unique_ptr<iPhoneMirror::renderer::D3D11PreviewRenderer> legacy;
    std::vector<std::shared_ptr<MultiSessionContext>> contexts;
    {
        std::scoped_lock lock(state_mutex);
        if (preview_renderer_window == window) {
            legacy = std::move(preview_renderer);
            preview_renderer_window = nullptr;
        }
        contexts.reserve(multi_sessions.size());
        for (const auto& [_, context] : multi_sessions) contexts.push_back(context);
    }

    std::vector<std::unique_ptr<iPhoneMirror::renderer::D3D11PreviewRenderer>> displaced;
    for (const auto& context : contexts) {
        if (!context || context.get() == keep) continue;
        std::scoped_lock lock(context->renderers_mutex);
        const auto found = context->renderers.find(window);
        if (found == context->renderers.end()) continue;
        displaced.push_back(std::move(found->second));
        context->renderers.erase(found);
    }
    legacy.reset();
    displaced.clear();
}

std::shared_ptr<const iPhoneMirror::media::DecodedFrame> latest_preview_frame() {
    std::scoped_lock lock(state_mutex);
    return capture_session ? capture_session->next_render_frame() : nullptr;
}

std::string narrow(const wchar_t* text) {
    if (!text || !*text) return {};
    const int input_length = static_cast<int>(std::wcslen(text));
    const int length = WideCharToMultiByte(CP_UTF8, 0, text, input_length, nullptr, 0, nullptr, nullptr);
    if (length <= 0) return {};
    std::string result(static_cast<std::size_t>(length), '\0');
    WideCharToMultiByte(CP_UTF8, 0, text, input_length, result.data(), length, nullptr, nullptr);
    return result;
}

std::string normalized_wired_device_identity(const wchar_t* udid) {
    auto identity = narrow(udid);
    std::transform(identity.begin(), identity.end(), identity.begin(),
        [](unsigned char character) {
            return character >= 'A' && character <= 'Z'
                ? static_cast<char>(character - 'A' + 'a')
                : static_cast<char>(character);
        });
    return identity;
}

std::wstring product_type_for_udid(const wchar_t* udid) {
    if (!udid || !*udid) return {};
    const auto identity = normalized_wired_device_identity(udid);
    if (identity.empty()) return {};
    std::scoped_lock lock(device_metadata_mutex);
    const auto found = product_type_cache.find(identity);
    return found == product_type_cache.end() ? std::wstring{} : found->second;
}

std::wstring widen(std::string_view text) {
    if (text.empty()) return {};
    const int length = MultiByteToWideChar(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0);
    if (length <= 0) return L"未知错误";
    std::wstring result(static_cast<std::size_t>(length), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), result.data(), length);
    return result;
}

template <std::size_t Size>
void copy_text(wchar_t (&destination)[Size], const std::wstring& source) {
    wcsncpy_s(destination, source.c_str(), _TRUNCATE);
}

std::int32_t fail(iPhoneMirror::Result result, std::wstring message) {
    try {
        iPhoneMirror::logging::write(iPhoneMirror::logging::Level::Warning, "api",
            std::format("api_failure result={} message={}",
                static_cast<std::int32_t>(result), narrow(message.c_str())));
    } catch (...) {
        // Error reporting must not change the C ABI failure path.
    }
    last_error = std::move(message);
    return static_cast<std::int32_t>(result);
}

void shutdown_logging_noexcept() noexcept {
    try {
        iPhoneMirror::logging::shutdown();
    } catch (...) {
    }
}

void fill_device(iPhoneMirror::DeviceInfo& output, const iPhoneMirror::device::DeviceRecord& input) {
    output = {};
    output.struct_size = sizeof(output);
    output.api_version = iPhoneMirror::ApiVersion;
    output.device_id = input.device_id;
    output.mux_port = input.mux_port;
    output.state = input.state;
    output.usb_connected = input.usb_connected;
    output.pair_record_present = input.pair_record_present;
    output.lockdown_accessible = input.lockdown_accessible;
    copy_text(output.udid, input.udid);
    copy_text(output.name, input.name);
    copy_text(output.product_type, input.product_type);
    copy_text(output.os_version, input.os_version);
    copy_text(output.connection_type, input.connection_type);
    copy_text(output.status, input.status);
}

void fill_wireless_device(iPhoneMirror::DeviceInfo& output,
    const iPhoneMirror::capture::WirelessDeviceSnapshot& input) {
    output = {};
    output.struct_size = sizeof(output);
    output.api_version = iPhoneMirror::ApiVersion;
    output.state = iPhoneMirror::ConnectionState::Ready;
    output.usb_connected = 0;
    output.pair_record_present = 1;
    output.lockdown_accessible = 1;
    copy_text(output.udid, L"airplay://" + input.id);
    copy_text(output.name, input.name.empty() ? L"iPhone" : input.name);
    copy_text(output.product_type,
        input.product_type.empty() ? L"AirPlay" : input.product_type);
    copy_text(output.os_version, input.os_version);
    copy_text(output.connection_type, L"AirPlay");
    copy_text(output.status, L"Connected via AirPlay");
}

std::wstring wireless_device_id(const wchar_t* value) {
    std::wstring result = value ? value : L"";
    constexpr std::wstring_view prefix = L"airplay://";
    if (result.starts_with(prefix)) result.erase(0, prefix.size());
    return result;
}

std::uint8_t clamp_byte(int value) noexcept {
    return static_cast<std::uint8_t>(std::clamp(value, 0, 255));
}

std::size_t video_component_bytes(const iPhoneMirror::media::DecodedFrame& frame) noexcept {
    return frame.pixel_format == iPhoneMirror::media::PixelFormat::P010 ? 2U : 1U;
}

double normalized_component(const std::uint8_t* row, std::size_t component,
    iPhoneMirror::media::PixelFormat format) noexcept {
    if (format == iPhoneMirror::media::PixelFormat::P010) {
        const auto offset = component * 2U;
        const auto value = static_cast<std::uint16_t>(row[offset]) |
            (static_cast<std::uint16_t>(row[offset + 1U]) << 8U);
        return static_cast<double>(value) / 65535.0;
    }
    return static_cast<double>(row[component]) / 255.0;
}

void write_bgra(std::uint8_t* destination,
    const iPhoneMirror::media::detail::SdrRgb& rgb) noexcept {
    destination[0] = clamp_byte(static_cast<int>(std::lround(rgb.blue * 255.0)));
    destination[1] = clamp_byte(static_cast<int>(std::lround(rgb.green * 255.0)));
    destination[2] = clamp_byte(static_cast<int>(std::lround(rgb.red * 255.0)));
    destination[3] = 255;
}

std::size_t nv12_allocated_height(const iPhoneMirror::media::DecodedFrame& frame,
    std::size_t stride) noexcept {
    if (stride == 0) return 0;
    const auto candidate = (frame.nv12.size() * 2U) / (stride * 3U);
    if (candidate >= frame.height) {
        const auto required = stride * candidate + stride * ((candidate + 1U) / 2U);
        if (required <= frame.nv12.size()) return candidate;
    }
    return frame.height;
}

bool nv12_to_bgra(const iPhoneMirror::media::DecodedFrame& frame, std::uint8_t* output) {
    if (frame.nv12.empty() && frame.gpu_frame) {
        auto materialized = frame;
        if (!iPhoneMirror::media::detail::materialize_gpu_frame(materialized)) return false;
        return nv12_to_bgra(materialized, output);
    }
    if (!output || frame.width == 0 || frame.height == 0) return false;
    const auto source_stride = static_cast<std::size_t>(std::abs(frame.stride));
    const auto component_bytes = video_component_bytes(frame);
    const auto y_row_bytes = static_cast<std::size_t>(frame.width) * component_bytes;
    const auto uv_components = static_cast<std::size_t>((frame.width + 1U) / 2U) * 2U;
    const auto uv_row_bytes = uv_components * component_bytes;
    if (source_stride < std::max(y_row_bytes, uv_row_bytes)) return false;
    const auto allocated_height = nv12_allocated_height(frame, source_stride);
    const auto y_bytes = source_stride * allocated_height;
    const auto required_source = y_bytes + source_stride * ((allocated_height + 1U) / 2U);
    if (frame.nv12.size() < required_source) return false;
    const auto* y_plane = frame.nv12.data();
    const auto* uv_plane = y_plane + y_bytes;
    const auto conversion = iPhoneMirror::media::detail::yuv_conversion_parameters(
        frame.pixel_format, frame.color.range, frame.color.matrix);
    const bool fast_sdr = iPhoneMirror::media::detail::SdrBgraConverter::supports(frame);
    const iPhoneMirror::media::detail::SdrBgraConverter sdr(frame);
    // The MFT reports a 2622-line visible picture in a 2624-line allocation.
    // The extra rows are allocation padding at the end, not a visible prefix.
    // The old black-row heuristic could crop legitimate dark status bars.
    constexpr std::uint32_t leading_padding_rows = 0;
    for (std::uint32_t y = 0; y < frame.height; ++y) {
        auto* destination = output + static_cast<std::size_t>(y) * frame.width * 4U;
        const std::uint32_t source_y = y + leading_padding_rows;
        if (source_y >= frame.height) {
            std::fill(destination, destination + static_cast<std::size_t>(frame.width) * 4U, std::uint8_t{0});
            for (std::uint32_t x = 0; x < frame.width; ++x) destination[x * 4U + 3U] = 255;
            continue;
        }
        const auto* luma = y_plane + static_cast<std::size_t>(source_y) * source_stride;
        const auto* chroma = uv_plane + static_cast<std::size_t>(source_y / 2U) * source_stride;
        if (fast_sdr) {
            sdr.row(luma, chroma, destination, frame.width);
            continue;
        }
        for (std::uint32_t x = 0; x < frame.width; ++x) {
            const auto chroma_component = static_cast<std::size_t>(x / 2U) * 2U;
            const auto rgb = iPhoneMirror::media::detail::convert_yuv_to_sdr(
                normalized_component(luma, x, frame.pixel_format),
                normalized_component(chroma, chroma_component, frame.pixel_format),
                normalized_component(chroma, chroma_component + 1U, frame.pixel_format),
                frame.color, conversion);
            write_bgra(destination + static_cast<std::size_t>(x) * 4U, rgb);
        }
    }

    // Some iOS 26/MFT combinations leave the first few decoded rows with
    // stale chroma. After conversion those rows are an unmistakable solid
    // green strip; remove only rows that are overwhelmingly that pattern.
    std::uint32_t green_padding_rows{};
    const auto row_bytes = static_cast<std::size_t>(frame.width) * 4U;
    for (; green_padding_rows < std::min<std::uint32_t>(16, frame.height); ++green_padding_rows) {
        const auto* row = output + static_cast<std::size_t>(green_padding_rows) * row_bytes;
        std::uint32_t green_pixels{};
        for (std::uint32_t x = 0; x < frame.width; ++x) {
            const auto* pixel = row + static_cast<std::size_t>(x) * 4U;
            if (pixel[0] <= 8 && pixel[2] <= 8 && pixel[1] >= 32) ++green_pixels;
        }
        if (green_pixels * 10U < frame.width * 9U) break;
    }
    if (green_padding_rows != 0 && green_padding_rows < frame.height) {
        const auto kept_rows = static_cast<std::size_t>(frame.height - green_padding_rows);
        std::memmove(output, output + static_cast<std::size_t>(green_padding_rows) * row_bytes,
            kept_rows * row_bytes);
        auto* fill = output + kept_rows * row_bytes;
        std::fill(fill, fill + static_cast<std::size_t>(green_padding_rows) * row_bytes, std::uint8_t{0});
        for (std::uint32_t y = 0; y < green_padding_rows; ++y) {
            auto* row = output + static_cast<std::size_t>(kept_rows + y) * row_bytes;
            for (std::uint32_t x = 0; x < frame.width; ++x) row[x * 4U + 3U] = 255;
        }
    }
    return true;
}

bool nv12_to_bgra_scaled(const iPhoneMirror::media::DecodedFrame& frame,
    std::uint8_t* output, std::uint32_t output_width, std::uint32_t output_height) {
    if (output_width == frame.width && output_height == frame.height)
        return nv12_to_bgra(frame, output);
    if (frame.nv12.empty() && frame.gpu_frame) {
        auto materialized = frame;
        if (!iPhoneMirror::media::detail::materialize_gpu_frame(materialized)) return false;
        return nv12_to_bgra_scaled(materialized, output, output_width, output_height);
    }
    if (!output || frame.width == 0 || frame.height == 0 || output_width == 0 || output_height == 0) return false;
    const auto source_stride = static_cast<std::size_t>(std::abs(frame.stride));
    const auto component_bytes = video_component_bytes(frame);
    const auto y_row_bytes = static_cast<std::size_t>(frame.width) * component_bytes;
    const auto uv_components = static_cast<std::size_t>((frame.width + 1U) / 2U) * 2U;
    const auto uv_row_bytes = uv_components * component_bytes;
    if (source_stride < std::max(y_row_bytes, uv_row_bytes)) return false;
    const auto allocated_height = nv12_allocated_height(frame, source_stride);
    const auto y_bytes = source_stride * allocated_height;
    const auto required_source = y_bytes + source_stride * ((allocated_height + 1U) / 2U);
    if (frame.nv12.size() < required_source) return false;
    const auto* y_plane = frame.nv12.data();
    const auto* uv_plane = y_plane + y_bytes;
    const auto conversion = iPhoneMirror::media::detail::yuv_conversion_parameters(
        frame.pixel_format, frame.color.range, frame.color.matrix);
    const bool fast_sdr = iPhoneMirror::media::detail::SdrBgraConverter::supports(frame);
    const iPhoneMirror::media::detail::SdrBgraConverter sdr(frame);

    constexpr std::uint32_t leading_padding_rows = 0;

    // Build the nearest-neighbour maps once per output geometry. The old
    // inner loop performed two 64-bit divisions for every output pixel;
    // at 960x2087 this is over four million divisions per frame and can
    // consume more time than the H.264 decode itself.
    static thread_local std::uint32_t cached_source_width{};
    static thread_local std::uint32_t cached_source_height{};
    static thread_local std::uint32_t cached_output_width{};
    static thread_local std::uint32_t cached_output_height{};
    static thread_local std::uint32_t cached_leading_padding_rows{std::numeric_limits<std::uint32_t>::max()};
    static thread_local std::vector<std::uint32_t> x_map;
    static thread_local std::vector<std::uint32_t> y_map;
    if (cached_source_width != frame.width || cached_source_height != frame.height ||
        cached_output_width != output_width || cached_output_height != output_height ||
        cached_leading_padding_rows != leading_padding_rows) {
        x_map.resize(output_width);
        y_map.resize(output_height);
        for (std::uint32_t x = 0; x < output_width; ++x) {
            x_map[x] = std::min<std::uint32_t>(frame.width - 1U,
                static_cast<std::uint32_t>((static_cast<std::uint64_t>(x) * frame.width) / output_width));
        }
        for (std::uint32_t y = 0; y < output_height; ++y) {
            y_map[y] = std::min<std::uint32_t>(frame.height - 1U,
                static_cast<std::uint32_t>((static_cast<std::uint64_t>(y) * frame.height) / output_height) +
                leading_padding_rows);
        }
        cached_source_width = frame.width;
        cached_source_height = frame.height;
        cached_output_width = output_width;
        cached_output_height = output_height;
        cached_leading_padding_rows = leading_padding_rows;
    }

    for (std::uint32_t y = 0; y < output_height; ++y) {
        auto* destination = output + static_cast<std::size_t>(y) * output_width * 4U;
        const auto source_y = y_map[y];
        const auto* luma = y_plane + static_cast<std::size_t>(source_y) * source_stride;
        const auto* chroma = uv_plane + static_cast<std::size_t>(source_y / 2U) * source_stride;
        if (fast_sdr) {
            sdr.row(luma, chroma, destination, output_width, x_map);
            continue;
        }
        for (std::uint32_t x = 0; x < output_width; ++x) {
            const auto source_x = x_map[x];
            const auto chroma_component = static_cast<std::size_t>(source_x / 2U) * 2U;
            const auto rgb = iPhoneMirror::media::detail::convert_yuv_to_sdr(
                normalized_component(luma, source_x, frame.pixel_format),
                normalized_component(chroma, chroma_component, frame.pixel_format),
                normalized_component(chroma, chroma_component + 1U, frame.pixel_format),
                frame.color, conversion);
            auto* pixel = destination + static_cast<std::size_t>(x) * 4U;
            write_bgra(pixel, rgb);
        }
    }

    // Apply the same green-padding guard as the full-size path, in the
    // already-downscaled buffer so the GUI never receives a green strip.
    std::uint32_t green_rows{};
    for (; green_rows < std::min<std::uint32_t>(16, output_height); ++green_rows) {
        const auto* row = output + static_cast<std::size_t>(green_rows) * output_width * 4U;
        std::uint32_t green_pixels{};
        for (std::uint32_t x = 0; x < output_width; ++x) {
            const auto* pixel = row + static_cast<std::size_t>(x) * 4U;
            if (pixel[0] <= 8 && pixel[2] <= 8 && pixel[1] >= 32) ++green_pixels;
        }
        if (green_pixels * 10U < output_width * 9U) break;
    }
    if (green_rows != 0 && green_rows < output_height) {
        const auto row_bytes = static_cast<std::size_t>(output_width) * 4U;
        const auto kept_rows = static_cast<std::size_t>(output_height - green_rows);
        std::memmove(output, output + static_cast<std::size_t>(green_rows) * row_bytes,
            kept_rows * row_bytes);
        auto* fill = output + kept_rows * row_bytes;
        std::fill(fill, fill + static_cast<std::size_t>(green_rows) * row_bytes, std::uint8_t{0});
        for (std::uint32_t y = 0; y < green_rows; ++y) {
            auto* row = output + (kept_rows + y) * row_bytes;
            for (std::uint32_t x = 0; x < output_width; ++x) row[x * 4U + 3U] = 255;
        }
    }
    return true;
}

bool valid_video_preferences(std::uint32_t width, std::uint32_t height,
    std::uint32_t target_fps) noexcept {
    if ((width == 0) != (height == 0)) return false;
    if (width != 0 && (width < 16 || height < 16 || width > 8192 || height > 8192)) {
        return false;
    }
    return target_fps <= 120;
}

bool valid_image_adjustments(float brightness, float contrast,
    float saturation, float gamma) noexcept {
    return std::isfinite(brightness) && brightness >= -1.0F && brightness <= 1.0F &&
        std::isfinite(contrast) && contrast >= 0.0F && contrast <= 2.0F &&
        std::isfinite(saturation) && saturation >= 0.0F && saturation <= 2.0F &&
        std::isfinite(gamma) && gamma >= 0.5F && gamma <= 2.0F;
}

bool valid_capture_option_extensions(const iPhoneMirror::CaptureOptions& options) noexcept {
    // Retired value 2 remains accepted for older callers and maps to native.
    return options.reserved[2] <= 2 && options.reserved[3] <= 2 &&
        options.reserved[4] <= 2 &&
        valid_video_preferences(options.reserved[0], options.reserved[1], 0);
}

iPhoneMirror::capture::CapturePreferences preferences_from_options(
    const iPhoneMirror::CaptureOptions& options) noexcept {
    return {
        .render_max_width = options.requested_width,
        .render_max_height = options.requested_height,
        .target_fps = options.target_fps,
        .play_audio = options.play_audio != 0,
        .audio_volume = options.audio_volume,
        .usb_requested_width = options.reserved[0],
        .usb_requested_height = options.reserved[1],
        .usb_projection_mode = static_cast<iPhoneMirror::capture::UsbProjectionMode>(
            options.reserved[2] == 2 ? 1U : options.reserved[2]),
        .decoder_preference = static_cast<iPhoneMirror::media::DecoderPreference>(
            options.reserved[3]),
        .color_output_preference = static_cast<iPhoneMirror::media::ColorOutputPreference>(
            options.reserved[4]),
    };
}

std::int32_t start_capture_locked(const wchar_t* udid,
    const iPhoneMirror::capture::CapturePreferences& preferences) {
    if (!udid || !*udid) {
        return fail(iPhoneMirror::Result::InvalidArgument, L"必须选择 iPhone");
    }
    if (!initialized) {
        return fail(iPhoneMirror::Result::NotInitialized, L"核心尚未初始化");
    }
    try {
        const auto serial = narrow(udid);
        iPhoneMirror::logging::write(std::format(
            "im_start_capture udid_fp={} render_limit={}x{} render_fps_limit={} play_audio={} volume={:.3f}",
            iPhoneMirror::logging::fingerprint(serial),
            preferences.render_max_width, preferences.render_max_height,
            preferences.target_fps, preferences.play_audio, preferences.audio_volume));
        if (preview_renderer) {
            preview_renderer->set_render_size_limit(
                preferences.render_max_width, preferences.render_max_height);
            preview_renderer->set_max_fps(preferences.target_fps);
            preview_renderer->set_color_output_preference(
                preferences.color_output_preference);
            preview_renderer->set_image_adjustments(preferences.brightness,
                preferences.contrast, preferences.saturation, preferences.gamma);
        }
        if (capture_session) capture_session->stop();
        auto usb_capture = std::make_unique<iPhoneMirror::capture::CaptureSession>(
            serial, preferences, product_type_for_udid(udid));
        usb_capture->start(false);
        capture_session = std::move(usb_capture);
        last_error.clear();
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    } catch (const iPhoneMirror::capture::UsbConfigurationNotReadyError& error) {
        capture_session.reset();
        return fail(iPhoneMirror::Result::UsbConfigurationNotReady,
            L"USB configuration is not ready for a new capture session: " +
                widen(error.what()));
    } catch (const std::exception& error) {
        capture_session.reset();
        return fail(iPhoneMirror::Result::TransportUnavailable,
            L"USB 后端无法打开所选 iPhone：" + widen(error.what()));
    }
}

} // namespace

std::int32_t IM_CALL im_initialize() {
    std::unique_lock initialization_lock(initialization_mutex);
    std::scoped_lock lock(state_mutex);
    if (initialized) {
        last_error.clear();
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    }
    try {
        iPhoneMirror::logging::initialize();
        iPhoneMirror::logging::write(std::format(
            "im_initialize api={} pid={} core_version={}", iPhoneMirror::ApiVersion,
            GetCurrentProcessId(), IPHONEMIRROR_CORE_VERSION));
        iPhoneMirror::transport::ensure_winsock();
        initialized = true;
        last_error.clear();
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    } catch (const std::exception&) {
        shutdown_logging_noexcept();
        return fail(iPhoneMirror::Result::InternalError, L"初始化 Winsock 失败");
    } catch (...) {
        shutdown_logging_noexcept();
        return fail(iPhoneMirror::Result::InternalError, L"初始化核心时发生未知错误");
    }
}

void IM_CALL im_shutdown() {
    std::unique_lock initialization_lock(initialization_mutex);
    std::unique_ptr<iPhoneMirror::renderer::D3D11PreviewRenderer> renderer;
    std::unique_ptr<iPhoneMirror::capture::ICaptureSession> legacy_capture;
    std::vector<std::shared_ptr<MultiSessionContext>> sessions;
    std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> receiver;
    std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> media_receiver;
    bool had_core_state{};
    {
        std::scoped_lock owner_lock(preview_window_mutex);
        {
            std::scoped_lock lock(state_mutex);
            had_core_state = initialized || preview_renderer || capture_session ||
                !multi_sessions.empty() || wireless_receiver || media_cast_receiver;
            if (!had_core_state) {
                // A failed initialization can still have opened the best-effort
                // logger. Always close it without creating a new shutdown entry.
                initialized = false;
            } else {
                // Publish shutdown before releasing the state lock. Session creation
                // holds a shared initialization lock, so no in-flight creation can
                // escape this snapshot or write after logging is shut down.
                initialized = false;
                renderer = std::move(preview_renderer);
                preview_renderer_window = nullptr;
                legacy_capture = std::move(capture_session);
                for (auto& [_, session] : multi_sessions)
                    sessions.push_back(std::move(session));
                multi_sessions.clear();
                receiver = std::move(wireless_receiver);
                media_receiver = std::move(media_cast_receiver);
            }
        }
        // Keep HWND ownership serialized through destruction, but never join
        // while holding the locks acquired by a renderer's frame provider.
        renderer.reset();
        for (auto& context : sessions) {
            context->accepting_renderers.store(false, std::memory_order_release);
            std::unordered_map<HWND,
                std::unique_ptr<iPhoneMirror::renderer::D3D11PreviewRenderer>> renderers;
            {
                std::scoped_lock lock(context->renderers_mutex);
                renderers.swap(context->renderers);
            }
            renderers.clear();
        }
    }
    if (!had_core_state) {
        shutdown_logging_noexcept();
        return;
    }
    for (auto& context : sessions) {
        std::shared_ptr<iPhoneMirror::capture::ICaptureSession> session_capture;
        bool stopped{};
        {
            std::unique_lock lock(context->lifecycle_mutex);
            session_capture = std::move(context->capture);
            stopped = context->stopped;
            context->stopped = true;
        }
        if (session_capture && !stopped) session_capture->stop();
        session_capture.reset();
    }
    {
        std::scoped_lock lock(state_mutex);
        wired_session_reservations.clear();
    }
    if (legacy_capture) legacy_capture->stop();
    if (receiver) receiver->stop();
    if (media_receiver) media_receiver->stop();
    try {
        iPhoneMirror::logging::write("im_shutdown");
    } catch (...) {
    }
    shutdown_logging_noexcept();
}

std::uint32_t IM_CALL im_api_version() { return iPhoneMirror::ApiVersion; }

std::int32_t IM_CALL im_log_message(const wchar_t* message) {
    if (!message)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Log message is required");
    const auto length = wcsnlen_s(message, 4097);
    if (length == 0 || length > 4096)
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"Log message must contain 1 to 4096 characters");
    std::wstring sanitized(message, length);
    for (auto& character : sanitized) {
        if (character == L'\r' || character == L'\n' || character == L'\t')
            character = L' ';
        else if (character < 0x20 || character == 0x7f)
            character = L'?';
    }
    std::scoped_lock lock(state_mutex);
    if (!initialized)
        return fail(iPhoneMirror::Result::NotInitialized, L"Core is not initialized");
    iPhoneMirror::logging::write("ui_event " + narrow(sanitized.c_str()));
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_get_device_appearance(const wchar_t* udid,
    iPhoneMirror::DeviceAppearanceInfo* appearance) {
    if (!appearance || appearance->struct_size != sizeof(*appearance))
        return static_cast<std::int32_t>(iPhoneMirror::Result::InvalidArgument);
    *appearance = {};
    appearance->struct_size = sizeof(*appearance);
    const auto identity = normalized_wired_device_identity(udid);
    if (identity.empty()) return static_cast<std::int32_t>(iPhoneMirror::Result::InvalidArgument);
    std::scoped_lock lock(device_metadata_mutex);
    const auto found = device_appearance_cache.find(identity);
    if (found != device_appearance_cache.end()) *appearance = found->second;
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_refresh_devices(iPhoneMirror::DeviceInfo* devices,
    std::uint32_t* count) {
    return im_refresh_devices_ex(devices, count, 0);
}

std::int32_t IM_CALL im_refresh_devices_ex(iPhoneMirror::DeviceInfo* devices,
    std::uint32_t* count, std::int32_t refresh_metadata) {
    if (!count) return fail(iPhoneMirror::Result::InvalidArgument, L"count 不能为空");
    std::shared_lock initialization_lock(initialization_mutex);
    {
        // DeviceManager serializes cached metadata internally. Holding
        // state_mutex across usbmux/Lockdown round trips would stall the D3D
        // frame provider and make a manual refresh look like a frozen preview.
        std::scoped_lock lock(state_mutex);
        if (!initialized) return fail(iPhoneMirror::Result::NotInitialized, L"核心尚未初始化");
    }
    if (!iPhoneMirror::capture::try_begin_usb_device_discovery()) {
        return fail(iPhoneMirror::Result::UsbConfigurationNotReady,
            L"Apple USB 配置正在切换；本次设备刷新已跳过");
    }
    struct DiscoveryGuard final {
        ~DiscoveryGuard() { iPhoneMirror::capture::end_usb_device_discovery(); }
    } discovery_guard;
    try {
        const auto started = std::chrono::steady_clock::now();
        if (!devices || !device_refresh_snapshot_valid) {
            std::vector<std::string> active_wired_identities;
            {
                std::scoped_lock lock(state_mutex);
                active_wired_identities.assign(wired_session_reservations.begin(),
                    wired_session_reservations.end());
            }
            device_refresh_snapshot = device_manager.refresh(refresh_metadata != 0,
                active_wired_identities);
            device_refresh_snapshot_valid = true;
            std::scoped_lock metadata_lock(device_metadata_mutex);
            for (const auto& record : device_refresh_snapshot) {
                const auto identity = normalized_wired_device_identity(
                    record.udid.c_str());
                if (!identity.empty() && !record.product_type.empty())
                    product_type_cache.insert_or_assign(
                        identity, record.product_type);
                if (!identity.empty()) {
                    iPhoneMirror::DeviceAppearanceInfo appearance{};
                    appearance.struct_size = sizeof(appearance);
                    copy_text(appearance.device_color, record.device_color);
                    copy_text(appearance.enclosure_color, record.enclosure_color);
                    copy_text(appearance.housing_color, record.housing_color);
                    device_appearance_cache.insert_or_assign(identity, appearance);
                }
            }
        }
        const auto& records = device_refresh_snapshot;
        const auto required = static_cast<std::uint32_t>(records.size());
        iPhoneMirror::logging::write_event(iPhoneMirror::logging::Level::Info,
            "devices", "refresh", std::format(
                "count={} elapsed_ms={:.3f} buffer_query={} metadata={}",
                required,
                std::chrono::duration<double, std::milli>(
                    std::chrono::steady_clock::now() - started).count(),
                devices == nullptr, refresh_metadata != 0));
        if (!devices) {
            *count = required;
            if (required == 0) {
                device_refresh_snapshot.clear();
                device_refresh_snapshot_valid = false;
            }
            last_error.clear();
            return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
        }
        const auto capacity = *count;
        *count = required;
        if (capacity < required) return fail(iPhoneMirror::Result::BufferTooSmall, L"设备列表缓冲区不足");
        for (std::size_t index = 0; index < records.size(); ++index) fill_device(devices[index], records[index]);
        device_refresh_snapshot.clear();
        device_refresh_snapshot_valid = false;
        last_error.clear();
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    } catch (...) {
        device_refresh_snapshot.clear();
        device_refresh_snapshot_valid = false;
        return fail(iPhoneMirror::Result::InternalError, L"刷新 Apple 设备时发生异常");
    }
}

std::int32_t IM_CALL im_wireless_receiver_start(const wchar_t* receiver_name,
    const wchar_t* host_path) {
    return im_wireless_receiver_start_ex(receiver_name, host_path, 2880, 2880, 60);
}

std::int32_t IM_CALL im_wireless_receiver_start_ex(const wchar_t* receiver_name,
    const wchar_t* host_path, std::uint32_t width, std::uint32_t height,
    std::uint32_t frame_rate) {
    return im_wireless_receiver_start_with_port(receiver_name, host_path,
        width, height, frame_rate, 5001);
}

static std::int32_t start_wireless_receiver(const wchar_t* receiver_name,
    const wchar_t* host_path, std::uint32_t width, std::uint32_t height,
    std::uint32_t frame_rate, std::uint32_t raop_port, const wchar_t* uxplay_path) {
    if (!receiver_name || !*receiver_name || !host_path || !*host_path)
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"Wireless receiver name and host path are required");
    if (!iPhoneMirror::capture::valid_raop_port(raop_port))
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"RAOP port must be 1-65535 excluding reserved ports 5011, 7001, 7011, 7100 and 8090");
    std::shared_lock initialization_lock(initialization_mutex);
    std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> receiver;
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized)
            return fail(iPhoneMirror::Result::NotInitialized, L"Core is not initialized");
        if (!wireless_receiver)
            wireless_receiver = std::make_shared<iPhoneMirror::capture::WirelessReceiverHub>();
        receiver = wireless_receiver;
    }
    try {
        if (!iPhoneMirror::devices::supported_capability(width, height, frame_rate))
            return fail(iPhoneMirror::Result::InvalidArgument,
                L"Unsupported AirPlay display capability profile");
        receiver->start(receiver_name, host_path, width, height, frame_rate, raop_port,
            false, uxplay_path);
        last_error.clear();
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    } catch (const std::exception& error) {
        return fail(iPhoneMirror::Result::TransportUnavailable,
            L"Could not start AirPlay receiver: " + widen(error.what()));
    }
}

std::int32_t IM_CALL im_wireless_receiver_start_with_port(const wchar_t* receiver_name,
    const wchar_t* host_path, std::uint32_t width, std::uint32_t height,
    std::uint32_t frame_rate, std::uint32_t raop_port) {
    return start_wireless_receiver(receiver_name, host_path, width, height, frame_rate, raop_port, L"");
}

std::int32_t IM_CALL im_wireless_receiver_start_uxplay(const wchar_t* receiver_name,
    const wchar_t* host_path, const wchar_t* uxplay_path,
    std::uint32_t width, std::uint32_t height, std::uint32_t frame_rate) {
    if (!uxplay_path || !*uxplay_path)
        return fail(iPhoneMirror::Result::InvalidArgument, L"UxPlay runtime path is required");
    return start_wireless_receiver(receiver_name, host_path, width, height, frame_rate, 5001, uxplay_path);
}

void IM_CALL im_wireless_receiver_stop() {
    std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> receiver;
    {
        std::scoped_lock lock(state_mutex);
        receiver = wireless_receiver;
    }
    if (receiver) receiver->stop();
}

std::int32_t IM_CALL im_wireless_receiver_get_status(
    std::int32_t* running, std::int32_t* ready) {
    if (!running || !ready)
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"Wireless receiver status outputs are required");
    std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> receiver;
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized)
            return fail(iPhoneMirror::Result::NotInitialized, L"Core is not initialized");
        receiver = wireless_receiver;
    }
    *running = receiver && receiver->running() ? 1 : 0;
    *ready = receiver && receiver->ready() ? 1 : 0;
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_refresh_wireless_devices(
    iPhoneMirror::DeviceInfo* devices, std::uint32_t* count) {
    if (!count)
        return fail(iPhoneMirror::Result::InvalidArgument, L"count cannot be null");
    std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> receiver;
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized)
            return fail(iPhoneMirror::Result::NotInitialized, L"Core is not initialized");
        receiver = wireless_receiver;
    }
    const auto records = receiver ? receiver->devices()
                                  : std::vector<iPhoneMirror::capture::WirelessDeviceSnapshot>{};
    const auto required = static_cast<std::uint32_t>(records.size());
    if (!devices) {
        *count = required;
        last_error.clear();
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    }
    const auto capacity = *count;
    *count = required;
    if (capacity < required)
        return fail(iPhoneMirror::Result::BufferTooSmall,
            L"Wireless device list buffer is too small");
    for (std::size_t index = 0; index < records.size(); ++index)
        fill_wireless_device(devices[index], records[index]);
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_media_cast_receiver_start(const wchar_t* receiver_name,
    const wchar_t* host_path) {
    if (!receiver_name || !*receiver_name || !host_path || !*host_path)
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"Media cast receiver name and host path are required");
    std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> receiver;
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized)
            return fail(iPhoneMirror::Result::NotInitialized, L"Core is not initialized");
        if (!media_cast_receiver)
            media_cast_receiver = std::make_shared<iPhoneMirror::capture::WirelessReceiverHub>();
        receiver = media_cast_receiver;
    }
    try {
        receiver->start(receiver_name, host_path, 1920, 1080, 60, 5011, true);
    } catch (const std::exception& error) {
        return fail(iPhoneMirror::Result::TransportUnavailable,
            L"Could not start video receiver: " + widen(error.what()));
    }
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_wireless_music_read(const wchar_t* device_id,
    std::uint64_t known_revision, std::uint64_t known_artwork_revision,
    iPhoneMirror::WirelessMusicInfo* info, std::uint8_t* text, std::uint32_t text_capacity,
    std::uint8_t* artwork, std::uint32_t artwork_capacity) {
    using iPhoneMirror::Result;
    if (!device_id || !*device_id || !info) return static_cast<int>(Result::InvalidArgument);
    *info = {};
    try {
        std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> receiver;
        {
            std::scoped_lock lock(state_mutex);
            receiver = wireless_receiver;
        }
        const auto state = receiver ? receiver->music(wireless_device_id(device_id)) : nullptr;
        if (!state) return static_cast<int>(Result::Ok);
        *info = {state->generation, state->revision, state->artwork_revision,
            static_cast<std::uint32_t>(state->title.size()),
            static_cast<std::uint32_t>(state->artist.size()),
            state->artwork ? static_cast<std::uint32_t>(state->artwork->size()) : 0,
            state->control_flags | (state->track_number << 3)};
        if (known_revision == state->revision) return static_cast<int>(Result::Ok);
        const auto text_size = info->title_bytes + info->artist_bytes;
        const bool copy_artwork = state->artwork && known_artwork_revision != state->artwork_revision;
        if ((text_size && (!text || text_capacity < text_size)) ||
            (copy_artwork && (!artwork || artwork_capacity < info->artwork_bytes)))
            return static_cast<int>(Result::BufferTooSmall);
        if (text_size) {
            std::copy(state->title.begin(), state->title.end(), text);
            std::copy(state->artist.begin(), state->artist.end(), text + info->title_bytes);
        }
        if (copy_artwork)
            std::copy(state->artwork->begin(), state->artwork->end(), artwork);
        return static_cast<int>(Result::Ok);
    } catch (...) {
        return static_cast<int>(Result::InternalError);
    }
}

std::int32_t IM_CALL im_wireless_music_control(const wchar_t* device_id,
    std::uint64_t generation, std::uint32_t command) {
    using iPhoneMirror::Result;
    if (!device_id || !*device_id) return static_cast<int>(Result::InvalidArgument);
    try {
        std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> receiver;
        {
            std::scoped_lock lock(state_mutex);
            receiver = wireless_receiver;
        }
        return static_cast<int>(receiver && receiver->request_music_control(wireless_device_id(device_id),
            generation, static_cast<iPhoneMirror::wireless::MusicControlCommand>(command))
            ? Result::Ok : Result::TransportUnavailable);
    } catch (...) {
        return static_cast<int>(Result::InternalError);
    }
}

void IM_CALL im_media_cast_receiver_stop() {
    std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> receiver;
    {
        std::scoped_lock lock(state_mutex);
        receiver = media_cast_receiver;
    }
    if (receiver) receiver->stop();
}

std::int32_t IM_CALL im_media_cast_receiver_get_status(
    std::int32_t* running, std::int32_t* ready) {
    if (!running || !ready)
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"Media cast receiver status outputs are required");
    std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> receiver;
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized)
            return fail(iPhoneMirror::Result::NotInitialized, L"Core is not initialized");
        receiver = media_cast_receiver;
    }
    *running = receiver && receiver->running() ? 1 : 0;
    // 2 means AirPlay is ready but DLNA is recovering independently.
    *ready = receiver && receiver->ready() ? (receiver->dlna_failed() ? 2 : 1) : 0;
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_media_cast_get_request(iPhoneMirror::MediaCastRequest* request) {
    if (!request || request->struct_size != sizeof(iPhoneMirror::MediaCastRequest))
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid MediaCastRequest");
    std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> receiver;
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized)
            return fail(iPhoneMirror::Result::NotInitialized, L"Core is not initialized");
        receiver = media_cast_receiver;
    }
    const auto command = receiver ? receiver->take_media_command()
                                   : iPhoneMirror::capture::MediaCastCommand{};
    // MediaCastRequest contains a 16K-wchar URL buffer. Aggregate assignment
    // creates a ~32 KiB temporary and clears the whole buffer on every poll.
    // Every scalar is assigned below and copy_text always terminates the URL,
    // so initialize the fields directly instead.
    request->struct_size = sizeof(*request);
    request->api_version = iPhoneMirror::ApiVersion;
    request->command_id = command.id;
    request->command = static_cast<iPhoneMirror::MediaCastCommand>(command.type);
    request->reserved = command.flags;
    request->duration = command.duration;
    request->start_position = command.start_position;
    request->volume = command.volume;
    copy_text(request->url, command.url);
    if (command.id != 0) {
        iPhoneMirror::logging::write_event(iPhoneMirror::logging::Level::Info,
            "media", "command_received", std::format(
                "id={} type={} duration={:.3f} start_position={:.3f} volume={:.3f} url_bytes={}",
                command.id, static_cast<std::uint32_t>(command.type),
                command.duration, command.start_position, command.volume,
                command.url.size()));
    }
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_media_cast_set_playback_state(std::uint64_t command_id,
    double duration, double position, double rate) {
    return im_media_cast_set_playback_state_ex(command_id, duration, position,
        rate, static_cast<std::uint32_t>(iPhoneMirror::MediaCastPlaybackState::Unknown));
}

std::int32_t IM_CALL im_media_cast_set_playback_state_ex(std::uint64_t command_id,
    double duration, double position, double rate, std::uint32_t state) {
    if (state > static_cast<std::uint32_t>(iPhoneMirror::MediaCastPlaybackState::Completed))
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid media playback state");
    std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> receiver;
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized)
            return fail(iPhoneMirror::Result::NotInitialized, L"Core is not initialized");
        receiver = media_cast_receiver;
    }
    if (!receiver || !receiver->update_media_playback(command_id, duration, position, rate,
            static_cast<iPhoneMirror::wireless::MediaPlaybackState>(state)))
        return fail(iPhoneMirror::Result::TransportUnavailable,
            L"Media cast receiver is not connected");
    iPhoneMirror::logging::write_event(iPhoneMirror::logging::Level::Debug,
        "media", "playback_state", std::format(
            "id={} duration={:.3f} position={:.3f} rate={:.3f} state={}",
            command_id, duration, position, rate, state));
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_media_cast_request_stop() {
    std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> receiver;
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized)
            return fail(iPhoneMirror::Result::NotInitialized, L"Core is not initialized");
        receiver = media_cast_receiver;
    }
    if (!receiver || !receiver->request_media_stop())
        return fail(iPhoneMirror::Result::TransportUnavailable,
            L"Media cast receiver is not connected");
    iPhoneMirror::logging::write_event(iPhoneMirror::logging::Level::Info,
        "media", "stop_requested", "source=local_ui");
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_get_environment(iPhoneMirror::EnvironmentInfo* environment) {
    if (!environment || environment->struct_size != sizeof(iPhoneMirror::EnvironmentInfo)) {
        return fail(iPhoneMirror::Result::InvalidArgument, L"EnvironmentInfo 结构版本不匹配");
    }
    std::shared_lock initialization_lock(initialization_mutex);
    {
        // Service/PnP/socket queries can take hundreds of milliseconds. UI
        // receiver-status polling shares state_mutex, so holding it here
        // stalls the dispatcher even when discovery runs on a worker thread.
        std::scoped_lock lock(state_mutex);
        if (!initialized) return fail(iPhoneMirror::Result::NotInitialized, L"核心尚未初始化");
    }
    try {
        const auto info = device_manager.environment();
        environment->api_version = iPhoneMirror::ApiVersion;
        environment->apple_mobile_device_service_installed = info.service_installed;
        environment->apple_mobile_device_service_running = info.service_running;
        environment->standard_usbmux_available = info.standard_mux;
        environment->capture_usbmux_available = info.capture_mux;
        environment->physical_apple_usb_devices = info.physical_device_count;
        copy_text(environment->diagnostic, info.diagnostic);
        environment->libusb_runtime_available = info.libusb_runtime;
        environment->usbdk_backend_available = info.usbdk_backend;
        environment->libusb_apple_devices = info.libusb_apple_devices;
        copy_text(environment->libusb_version, info.libusb_version);
        environment->usbdk_backend_known = info.usbdk_backend_known;
        environment->libusb_apple_devices_known =
            info.libusb_apple_devices_known;
        last_error.clear();
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    } catch (...) {
        return fail(iPhoneMirror::Result::InternalError, L"读取驱动环境时发生异常");
    }
}

std::int32_t IM_CALL im_is_libusb0_device_available(
    const wchar_t* udid, std::int32_t* available) {
    if (!available) {
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"available cannot be null");
    }
    *available = 0;
    if (!udid || !*udid) {
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"udid cannot be empty");
    }

    std::scoped_lock lock(state_mutex);
    if (!initialized) {
        return fail(iPhoneMirror::Result::NotInitialized,
            L"core is not initialized");
    }
    try {
        const auto serial = narrow(udid);
        if (serial.empty()) {
            return fail(iPhoneMirror::Result::InvalidArgument,
                L"udid could not be converted to UTF-8");
        }
        *available = iPhoneMirror::transport::is_libusb0_device_available(serial) ? 1 : 0;
        last_error.clear();
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    } catch (const std::exception& error) {
        return fail(iPhoneMirror::Result::InternalError,
            L"libusb0 device probe failed: " + widen(error.what()));
    } catch (...) {
        return fail(iPhoneMirror::Result::InternalError,
            L"libusb0 device probe failed");
    }
}

std::int32_t IM_CALL im_start_capture_ex(const wchar_t* udid, std::int32_t play_audio) {
    std::scoped_lock lock(state_mutex);
    auto preferences = capture_preferences;
    preferences.play_audio = play_audio != 0;
    return start_capture_locked(udid, preferences);
}

std::int32_t IM_CALL im_start_capture(const wchar_t* udid) {
    return im_start_capture_ex(udid, 1);
}

std::int32_t IM_CALL im_start_capture_with_options(const wchar_t* udid,
    const iPhoneMirror::CaptureOptions* options) {
    if (!options || options->struct_size != sizeof(iPhoneMirror::CaptureOptions) ||
        !valid_video_preferences(options->requested_width, options->requested_height,
            options->target_fps) ||
        !std::isfinite(options->audio_volume) || options->audio_volume < 0.0F ||
        options->audio_volume > 1.0F || !valid_capture_option_extensions(*options)) {
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"CaptureOptions 参数无效");
    }
    auto preferences = preferences_from_options(*options);
    std::scoped_lock lock(state_mutex);
    capture_preferences = preferences;
    return start_capture_locked(udid, preferences);
}

std::int32_t IM_CALL im_stop_capture() {
    std::scoped_lock lock(state_mutex);
    iPhoneMirror::logging::write("im_stop_capture");
    if (capture_session) {
        capture_session->stop();
        const auto snapshot = capture_session->snapshot();
        if (snapshot.state == iPhoneMirror::capture::State::Error &&
            snapshot.failure_stage ==
                iPhoneMirror::capture::FailureStage::SessionTeardown)
            return fail(iPhoneMirror::Result::SessionTeardownFailed,
                snapshot.message.empty() ? L"投屏停止时 USB 资源恢复失败" : snapshot.message);
        if (snapshot.state == iPhoneMirror::capture::State::Stopped &&
            snapshot.failure_stage ==
                iPhoneMirror::capture::FailureStage::SessionTeardown &&
            snapshot.error_code == -2108) {
            if (preview_renderer) preview_renderer->clear();
            return fail(iPhoneMirror::Result::UsbConfigurationRestoreWarning,
                snapshot.message.empty()
                    ? L"Mirroring stopped and resources were released, but the normal Apple USB configuration was not observed"
                    : snapshot.message);
        }
    }
    if (preview_renderer) preview_renderer->clear();
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_get_capture_status(iPhoneMirror::CaptureStatus* status) {
    if (!status || status->struct_size != sizeof(iPhoneMirror::CaptureStatus)) {
        return fail(iPhoneMirror::Result::InvalidArgument, L"CaptureStatus 结构版本不匹配");
    }
    std::scoped_lock lock(state_mutex);
    status->api_version = iPhoneMirror::ApiVersion;
    if (!capture_session) {
        status->state = iPhoneMirror::CaptureState::Idle;
        status->width = status->height = 0;
        status->fps = status->latency_ms = 0;
        status->video_frames = status->audio_packets = 0;
        status->audio_sample_rate = status->audio_channels = 0;
        status->failure_kind = iPhoneMirror::CaptureFailureKind::None;
        status->failure_stage = iPhoneMirror::CaptureFailureStage::None;
        status->error_code = 0;
        copy_text(status->message, L"等待设备");
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    }
    const auto snapshot = capture_session->snapshot();
    status->state = static_cast<iPhoneMirror::CaptureState>(snapshot.state);
    status->width = snapshot.width;
    status->height = snapshot.height;
    status->fps = snapshot.fps;
    status->latency_ms = snapshot.latency_ms;
    status->video_frames = snapshot.video_frames;
    status->audio_packets = snapshot.audio_packets;
    status->audio_sample_rate = snapshot.audio_sample_rate;
    status->audio_channels = snapshot.audio_channels;
    status->failure_kind = static_cast<iPhoneMirror::CaptureFailureKind>(
        snapshot.failure_kind);
    status->failure_stage = static_cast<iPhoneMirror::CaptureFailureStage>(
        snapshot.failure_stage);
    status->error_code = snapshot.error_code;
    copy_text(status->message, snapshot.message);
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_get_latest_video_timestamp(std::int64_t* timestamp_100ns) {
    if (!timestamp_100ns) return fail(iPhoneMirror::Result::InvalidArgument, L"视频时间戳指针无效");
    std::scoped_lock lock(state_mutex);
    if (!initialized) return fail(iPhoneMirror::Result::NotInitialized, L"核心尚未初始化");
    if (!capture_session) {
        *timestamp_100ns = 0;
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    }
    *timestamp_100ns = capture_session->latest_frame_timestamp();
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_copy_latest_video_frame(iPhoneMirror::VideoFrameInfo* info,
    std::uint8_t* buffer, std::uint32_t* buffer_size) {
    if (!info || info->struct_size != sizeof(iPhoneMirror::VideoFrameInfo) || !buffer_size) {
        return fail(iPhoneMirror::Result::InvalidArgument, L"VideoFrameInfo 结构版本不匹配");
    }
    std::shared_ptr<const iPhoneMirror::media::DecodedFrame> frame;
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized) return fail(iPhoneMirror::Result::NotInitialized, L"核心尚未初始化");
        if (!capture_session) return fail(iPhoneMirror::Result::CaptureBackendUnavailable, L"当前没有投屏会话");
        frame = capture_session->latest_frame();
    }
    if (!frame) return fail(iPhoneMirror::Result::CaptureBackendUnavailable, L"正在等待首个解码视频帧");
    const auto required_64 = static_cast<std::uint64_t>(frame->width) * frame->height * 4U;
    if (required_64 > std::numeric_limits<std::uint32_t>::max()) {
        return fail(iPhoneMirror::Result::InternalError, L"视频帧尺寸过大");
    }
    const auto required = static_cast<std::uint32_t>(required_64);
    info->api_version = iPhoneMirror::ApiVersion;
    info->width = frame->width;
    info->height = frame->height;
    info->stride = frame->width * 4U;
    info->pixel_format = 1;
    info->timestamp_100ns = frame->timestamp_100ns;
    const auto capacity = *buffer_size;
    *buffer_size = required;
    if (!buffer || capacity < required) return static_cast<std::int32_t>(iPhoneMirror::Result::BufferTooSmall);
    if (!nv12_to_bgra(*frame, buffer))
        return fail(iPhoneMirror::Result::ProtocolError, L"NV12/P010 视频帧布局无效");
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_copy_latest_video_frame_scaled(iPhoneMirror::VideoFrameInfo* info,
    std::uint8_t* buffer, std::uint32_t* buffer_size,
    std::uint32_t max_width, std::uint32_t max_height) {
    if (!info || info->struct_size != sizeof(iPhoneMirror::VideoFrameInfo) || !buffer_size ||
        max_width == 0 || max_height == 0) {
        return fail(iPhoneMirror::Result::InvalidArgument, L"缩放视频帧参数无效");
    }
    std::shared_ptr<const iPhoneMirror::media::DecodedFrame> frame;
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized) return fail(iPhoneMirror::Result::NotInitialized, L"核心尚未初始化");
        if (!capture_session) return fail(iPhoneMirror::Result::CaptureBackendUnavailable, L"当前没有投屏会话");
        frame = capture_session->latest_frame();
    }
    if (!frame || frame->width == 0 || frame->height == 0) {
        return fail(iPhoneMirror::Result::CaptureBackendUnavailable, L"正在等待首个解码视频帧");
    }
    const auto width_scale = static_cast<double>(max_width) / frame->width;
    const auto height_scale = static_cast<double>(max_height) / frame->height;
    const auto scale = std::min(1.0, std::min(width_scale, height_scale));
    const auto output_width = std::max<std::uint32_t>(1,
        static_cast<std::uint32_t>(std::lround(frame->width * scale)));
    const auto output_height = std::max<std::uint32_t>(1,
        static_cast<std::uint32_t>(std::lround(frame->height * scale)));
    const auto required_64 = static_cast<std::uint64_t>(output_width) * output_height * 4U;
    if (required_64 > std::numeric_limits<std::uint32_t>::max()) {
        return fail(iPhoneMirror::Result::InternalError, L"缩放视频帧尺寸过大");
    }
    const auto required = static_cast<std::uint32_t>(required_64);
    info->api_version = iPhoneMirror::ApiVersion;
    info->width = output_width;
    info->height = output_height;
    info->stride = output_width * 4U;
    info->pixel_format = 1;
    info->timestamp_100ns = frame->timestamp_100ns;
    const auto capacity = *buffer_size;
    *buffer_size = required;
    if (!buffer || capacity < required) return static_cast<std::int32_t>(iPhoneMirror::Result::BufferTooSmall);
    const auto conversion_started = std::chrono::steady_clock::now();
    if (!nv12_to_bgra_scaled(*frame, buffer, output_width, output_height)) {
        return fail(iPhoneMirror::Result::ProtocolError, L"NV12/P010 缩放视频帧布局无效");
    }
    static std::atomic<std::uint64_t> conversion_count{};
    const auto conversion_number = conversion_count.fetch_add(1, std::memory_order_relaxed) + 1;
    if (conversion_number <= 3 || conversion_number % 60 == 0) {
        const auto elapsed = std::chrono::duration<double, std::milli>(
            std::chrono::steady_clock::now() - conversion_started).count();
        iPhoneMirror::logging::write(std::format(
            "preview_copy n={} source={}x{} output={}x{} conversion_ms={:.3f}",
            conversion_number, frame->width, frame->height, output_width, output_height, elapsed));
    }
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_attach_preview_window(void* hwnd) {
    const auto window = static_cast<HWND>(hwnd);
    if (!window || !IsWindow(window)) {
        return fail(iPhoneMirror::Result::InvalidArgument, L"预览窗口句柄无效");
    }
    std::scoped_lock owner_lock(preview_window_mutex);
    std::uint32_t target_fps{};
    std::uint32_t render_max_width{};
    std::uint32_t render_max_height{};
    float corner_radius{};
    float corner_exponent{};
    float brightness{};
    float contrast{1.0F};
    float saturation{1.0F};
    float gamma{1.0F};
    iPhoneMirror::media::ColorOutputPreference color_output_preference{};
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized) {
            return fail(iPhoneMirror::Result::NotInitialized, L"核心尚未初始化");
        }
        if (preview_renderer && preview_renderer_window == window) {
            preview_renderer->request_refresh();
            last_error.clear();
            return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
        }
    }
    release_preview_window_owners(window);
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized) {
            return fail(iPhoneMirror::Result::NotInitialized, L"Core is not initialized");
        }
        target_fps = capture_session ? capture_session->target_fps() : capture_preferences.target_fps;
        render_max_width = capture_preferences.render_max_width;
        render_max_height = capture_preferences.render_max_height;
        corner_radius = preview_corner_radius;
        corner_exponent = preview_corner_exponent;
        color_output_preference = capture_preferences.color_output_preference;
        brightness = capture_preferences.brightness;
        contrast = capture_preferences.contrast;
        saturation = capture_preferences.saturation;
        gamma = capture_preferences.gamma;
    }
    try {
        auto renderer = std::make_unique<iPhoneMirror::renderer::D3D11PreviewRenderer>(
            window, latest_preview_frame);
        renderer->set_render_size_limit(render_max_width, render_max_height);
        renderer->set_max_fps(target_fps);
        renderer->set_corner_profile(corner_radius, corner_exponent);
        renderer->set_color_output_preference(color_output_preference);
        renderer->set_image_adjustments(brightness, contrast, saturation, gamma);
        std::unique_ptr<iPhoneMirror::renderer::D3D11PreviewRenderer> displaced;
        bool installed{};
        {
            std::scoped_lock lock(state_mutex);
            // Capture preferences can change while D3D initializes. Never
            // destroy/join a displaced renderer while holding state_mutex:
            // its frame provider briefly takes the same lock.
            if (initialized) {
                renderer->set_max_fps(capture_session
                    ? capture_session->target_fps()
                    : capture_preferences.target_fps);
                renderer->set_render_size_limit(
                    capture_preferences.render_max_width,
                    capture_preferences.render_max_height);
                renderer->set_corner_profile(preview_corner_radius, preview_corner_exponent);
                renderer->set_color_output_preference(
                    capture_preferences.color_output_preference);
                renderer->set_image_adjustments(capture_preferences.brightness,
                    capture_preferences.contrast, capture_preferences.saturation,
                    capture_preferences.gamma);
                displaced = std::move(preview_renderer);
                preview_renderer = std::move(renderer);
                preview_renderer_window = window;
                last_error.clear();
                installed = true;
            }
        }
        displaced.reset();
        if (!installed) {
            return fail(iPhoneMirror::Result::NotInitialized, L"核心已在预览初始化期间关闭");
        }
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    } catch (const std::exception& error) {
        return fail(iPhoneMirror::Result::InternalError,
            L"D3D11 预览初始化失败：" + widen(error.what()));
    }
}

void IM_CALL im_detach_preview_window() {
    std::scoped_lock owner_lock(preview_window_mutex);
    std::unique_ptr<iPhoneMirror::renderer::D3D11PreviewRenderer> renderer;
    {
        std::scoped_lock lock(state_mutex);
        renderer = std::move(preview_renderer);
        preview_renderer_window = nullptr;
    }
    renderer.reset();
}

std::int32_t IM_CALL im_force_preview_refresh() {
    std::scoped_lock lock(state_mutex);
    if (!initialized) {
        return fail(iPhoneMirror::Result::NotInitialized, L"核心尚未初始化");
    }
    if (!preview_renderer) {
        return fail(iPhoneMirror::Result::CaptureBackendUnavailable, L"当前没有已连接的预览窗口");
    }
    preview_renderer->request_refresh();
    iPhoneMirror::logging::write("preview refresh requested");
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_set_preview_corner_profile(float normalized_radius,
    float curve_exponent) {
    if (!std::isfinite(normalized_radius) || !std::isfinite(curve_exponent) ||
        normalized_radius < 0.0F || normalized_radius > 0.5F ||
        curve_exponent < 1.5F || curve_exponent > 8.0F) {
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"预览圆角参数无效");
    }
    std::scoped_lock lock(state_mutex);
    if (!initialized) {
        return fail(iPhoneMirror::Result::NotInitialized, L"核心尚未初始化");
    }
    preview_corner_radius = normalized_radius;
    preview_corner_exponent = curve_exponent;
    if (preview_renderer) {
        preview_renderer->set_corner_profile(normalized_radius, curve_exponent);
    }
    iPhoneMirror::logging::write(std::format(
        "preview corner_profile radius={:.5f} exponent={:.3f} enabled={}",
        normalized_radius, curve_exponent, normalized_radius > 0.0F));
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_set_video_preferences(std::uint32_t max_width,
    std::uint32_t max_height, std::uint32_t max_fps) {
    if (!valid_video_preferences(max_width, max_height, max_fps)) {
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"本地渲染尺寸或帧率参数无效");
    }
    std::scoped_lock lock(state_mutex);
    if (!initialized) {
        return fail(iPhoneMirror::Result::NotInitialized, L"核心尚未初始化");
    }
    capture_preferences.render_max_width = max_width;
    capture_preferences.render_max_height = max_height;
    capture_preferences.target_fps = max_fps;
    if (capture_session) capture_session->set_target_fps(max_fps);
    if (preview_renderer) {
        preview_renderer->set_render_size_limit(max_width, max_height);
        preview_renderer->set_max_fps(max_fps);
    }
    iPhoneMirror::logging::write(std::format(
        "video preferences local_render_limit={}x{} render_fps_limit={} usb_renegotiated=false",
        capture_preferences.render_max_width, capture_preferences.render_max_height,
        max_fps));
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_set_image_adjustments(float brightness, float contrast,
    float saturation, float gamma) {
    if (!valid_image_adjustments(brightness, contrast, saturation, gamma)) {
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"Invalid image adjustments");
    }
    std::scoped_lock lock(state_mutex);
    if (!initialized)
        return fail(iPhoneMirror::Result::NotInitialized, L"Core is not initialized");
    capture_preferences.brightness = brightness;
    capture_preferences.contrast = contrast;
    capture_preferences.saturation = saturation;
    capture_preferences.gamma = gamma;
    if (preview_renderer)
        preview_renderer->set_image_adjustments(
            brightness, contrast, saturation, gamma);
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_set_audio_enabled(std::int32_t enabled) {
    std::scoped_lock lock(state_mutex);
    if (!initialized) {
        return fail(iPhoneMirror::Result::NotInitialized, L"核心尚未初始化");
    }
    capture_preferences.play_audio = enabled != 0;
    if (capture_session) capture_session->set_audio_enabled(enabled != 0);
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_set_audio_volume(float volume) {
    if (!std::isfinite(volume) || volume < 0.0F || volume > 1.0F) {
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"音量必须位于 0.0 到 1.0 之间");
    }
    std::scoped_lock lock(state_mutex);
    if (!initialized) {
        return fail(iPhoneMirror::Result::NotInitialized, L"核心尚未初始化");
    }
    capture_preferences.audio_volume = volume;
    if (capture_session) capture_session->set_audio_volume(volume);
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_create(const wchar_t* udid,
    const iPhoneMirror::CaptureOptions* options, iPhoneMirror::SessionHandle* handle) {
    if (!udid || !*udid || !handle || !options ||
        options->struct_size != sizeof(iPhoneMirror::CaptureOptions) ||
        !valid_video_preferences(options->requested_width, options->requested_height,
            options->target_fps) || !std::isfinite(options->audio_volume) ||
        options->audio_volume < 0.0F || options->audio_volume > 1.0F ||
        !valid_capture_option_extensions(*options)) {
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid multi-device session options");
    }
    // Shutdown owns the exclusive side of this gate. Holding a shared lock
    // keeps capture startup, rollback, and its final log writes inside the
    // initialized lifetime while still allowing devices to start in parallel.
    std::shared_lock initialization_lock(initialization_mutex);
    *handle = 0;
    std::string wired_device_identity;
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized) return fail(iPhoneMirror::Result::NotInitialized, L"Core is not initialized");
        wired_device_identity = normalized_wired_device_identity(udid);
        if (wired_device_identity.empty())
            return fail(iPhoneMirror::Result::InvalidArgument,
                L"Device UDID could not be converted to UTF-8");
        if (!wired_session_reservations.emplace(wired_device_identity).second)
            return fail(iPhoneMirror::Result::SessionAlreadyExists,
                L"A wired capture session for this device already exists or is still stopping");
    }
    try {
        auto context = std::make_shared<MultiSessionContext>();
        context->preferences = preferences_from_options(*options);
        context->wired_device_identity = wired_device_identity;
        auto usb_capture = std::make_unique<iPhoneMirror::capture::CaptureSession>(
            narrow(udid), context->preferences, product_type_for_udid(udid));
        usb_capture->start(false);
        context->capture = std::move(usb_capture);
        std::scoped_lock lock(state_mutex);
        if (!initialized) {
            context->capture->stop();
            return fail(iPhoneMirror::Result::NotInitialized, L"Core closed while creating session");
        }
        const auto id = next_session_handle++;
        multi_sessions.emplace(id, std::move(context));
        *handle = id;
        try {
            iPhoneMirror::logging::write(std::format(
                "multi_session create handle={} udid_fp={}", id,
                iPhoneMirror::logging::fingerprint(wired_device_identity)));
        } catch (...) {
            // The handle is committed. Logging cannot turn success into an
            // orphaned session that the caller has no handle to destroy.
        }
        last_error.clear();
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    } catch (const iPhoneMirror::capture::UsbConfigurationNotReadyError& error) {
        {
            std::scoped_lock lock(state_mutex);
            wired_session_reservations.erase(wired_device_identity);
        }
        return fail(iPhoneMirror::Result::UsbConfigurationNotReady,
            L"Could not create device session: " + widen(error.what()));
    } catch (const std::exception& error) {
        {
            std::scoped_lock lock(state_mutex);
            wired_session_reservations.erase(wired_device_identity);
        }
        return fail(iPhoneMirror::Result::TransportUnavailable,
            L"Could not create device session: " + widen(error.what()));
    } catch (...) {
        {
            std::scoped_lock lock(state_mutex);
            wired_session_reservations.erase(wired_device_identity);
        }
        return fail(iPhoneMirror::Result::InternalError,
            L"Could not create device session: unknown error");
    }
}

std::int32_t IM_CALL im_wireless_session_create(const wchar_t* device_id,
    const iPhoneMirror::CaptureOptions* options,
    iPhoneMirror::SessionHandle* handle) {
    if (!device_id || !*device_id || !handle || !options ||
        options->struct_size != sizeof(iPhoneMirror::CaptureOptions) ||
        !valid_video_preferences(options->requested_width, options->requested_height,
            options->target_fps) || !std::isfinite(options->audio_volume) ||
        options->audio_volume < 0.0F || options->audio_volume > 1.0F ||
        !valid_capture_option_extensions(*options)) {
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid wireless session options");
    }
    std::shared_lock initialization_lock(initialization_mutex);
    std::shared_ptr<iPhoneMirror::capture::WirelessReceiverHub> receiver;
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized) return fail(iPhoneMirror::Result::NotInitialized, L"Core is not initialized");
        receiver = wireless_receiver;
    }
    if (!receiver || !receiver->running())
        return fail(iPhoneMirror::Result::TransportUnavailable,
            L"AirPlay receiver is not running");
    try {
        auto context = std::make_shared<MultiSessionContext>();
        context->preferences = preferences_from_options(*options);
        auto wireless = std::make_unique<iPhoneMirror::capture::WirelessCaptureSession>(
            receiver, wireless_device_id(device_id), context->preferences);
        wireless->start();
        context->capture = std::move(wireless);
        std::scoped_lock lock(state_mutex);
        if (!initialized) {
            context->capture->stop();
            return fail(iPhoneMirror::Result::NotInitialized,
                L"Core closed while creating wireless session");
        }
        const auto id = next_session_handle++;
        const auto device_fingerprint =
            iPhoneMirror::logging::fingerprint(narrow(device_id));
        const auto log_message = std::format(
            "wireless_session create handle={} device_fp={}", id,
            device_fingerprint);
        multi_sessions.emplace(id, std::move(context));
        *handle = id;
        iPhoneMirror::logging::write(log_message);
        last_error.clear();
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    } catch (const std::exception& error) {
        return fail(iPhoneMirror::Result::TransportUnavailable,
            L"Could not create wireless session: " + widen(error.what()));
    }
}

static std::shared_ptr<MultiSessionContext> find_multi_session(iPhoneMirror::SessionHandle handle) {
    std::scoped_lock lock(state_mutex);
    const auto found = multi_sessions.find(handle);
    return found == multi_sessions.end() ? nullptr : found->second;
}

std::int32_t IM_CALL im_external_session_create(const wchar_t* device_id,
    const iPhoneMirror::CaptureOptions* options, iPhoneMirror::SessionHandle* handle) {
    if (!device_id || !*device_id || !options || !handle ||
        options->struct_size != sizeof(*options) || !valid_capture_option_extensions(*options) ||
        !valid_video_preferences(options->requested_width, options->requested_height, options->target_fps) ||
        !std::isfinite(options->audio_volume) || options->audio_volume < 0 || options->audio_volume > 1)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid external media options");
    *handle = 0;
    std::shared_lock initialization_lock(initialization_mutex);
    std::string identity = normalized_wired_device_identity(device_id);
    {
        std::scoped_lock lock(state_mutex);
        if (!initialized) return fail(iPhoneMirror::Result::NotInitialized, L"Core is not initialized");
        if (identity.empty() || !wired_session_reservations.emplace(identity).second)
            return fail(iPhoneMirror::Result::SessionAlreadyExists, L"Device capture already exists or is stopping");
    }
    try {
        auto context = std::make_shared<MultiSessionContext>();
        context->preferences = preferences_from_options(*options);
        context->wired_device_identity = identity;
        auto source = std::make_unique<iPhoneMirror::capture::WirelessCaptureSession>(device_id, context->preferences);
        source->start();
        context->capture = std::move(source);
        std::scoped_lock lock(state_mutex);
        const auto id = next_session_handle++;
        multi_sessions.emplace(id, std::move(context));
        *handle = id;
        last_error.clear();
        return 0;
    } catch (const std::exception& error) {
        std::scoped_lock lock(state_mutex);
        wired_session_reservations.erase(identity);
        return fail(iPhoneMirror::Result::InternalError, widen(error.what()));
    }
}

std::int32_t IM_CALL im_external_session_push(iPhoneMirror::SessionHandle handle,
    std::uint32_t kind, std::uint32_t width, std::uint32_t height,
    const std::uint8_t* data, std::uint32_t length) {
    const auto context = find_multi_session(handle);
    if (!context || !data || length > 64U * 1024U * 1024U)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid external media frame");
    std::shared_lock lock(context->lifecycle_mutex);
    auto* source = dynamic_cast<iPhoneMirror::capture::WirelessCaptureSession*>(context->capture.get());
    if (context->stopped || !source || !source->publish_external(kind, width, height, {data, length}))
        return fail(iPhoneMirror::Result::InvalidArgument, L"External media rejected");
    return 0;
}

std::int32_t IM_CALL im_external_session_state(iPhoneMirror::SessionHandle handle, std::int32_t active) {
    const auto context = find_multi_session(handle);
    if (!context) return -1;
    std::shared_lock lock(context->lifecycle_mutex);
    auto* source = dynamic_cast<iPhoneMirror::capture::WirelessCaptureSession*>(context->capture.get());
    if (context->stopped || !source) return -1;
    source->external_state(active != 0);
    return 0;
}

std::int32_t IM_CALL im_session_stop(iPhoneMirror::SessionHandle handle) {
    auto context = find_multi_session(handle);
    if (!context) return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    {
        std::scoped_lock owner_lock(preview_window_mutex);
        context->accepting_renderers.store(false, std::memory_order_release);
        std::unordered_map<HWND,
            std::unique_ptr<iPhoneMirror::renderer::D3D11PreviewRenderer>> renderers;
        {
            std::scoped_lock lock(context->renderers_mutex);
            renderers.swap(context->renderers);
        }
        renderers.clear();
    }
    {
        std::unique_lock lock(context->lifecycle_mutex);
        if (context->capture && !context->stopped) context->capture->stop();
        context->stopped = true;
    }
    iPhoneMirror::logging::write(std::format("multi_session stop handle={}", handle));
    iPhoneMirror::capture::Snapshot snapshot;
    {
        std::shared_lock lock(context->lifecycle_mutex);
        if (context->capture) snapshot = context->capture->snapshot();
    }
    if (snapshot.state == iPhoneMirror::capture::State::Error &&
        snapshot.failure_stage ==
            iPhoneMirror::capture::FailureStage::SessionTeardown) {
        return fail(iPhoneMirror::Result::SessionTeardownFailed,
            snapshot.message.empty() ? L"投屏停止时 USB 资源恢复失败" : snapshot.message);
    }
    if (snapshot.state == iPhoneMirror::capture::State::Stopped &&
        snapshot.failure_stage ==
            iPhoneMirror::capture::FailureStage::SessionTeardown &&
        snapshot.error_code == -2108) {
        return fail(iPhoneMirror::Result::UsbConfigurationRestoreWarning,
            snapshot.message.empty()
                ? L"Mirroring stopped and resources were released, but the normal Apple USB configuration was not observed"
                : snapshot.message);
    }
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

void IM_CALL im_session_destroy(iPhoneMirror::SessionHandle handle) {
    std::shared_ptr<MultiSessionContext> context;
    {
        std::scoped_lock owner_lock(preview_window_mutex);
        {
            std::scoped_lock lock(state_mutex);
            const auto found = multi_sessions.find(handle);
            if (found == multi_sessions.end()) return;
            context = std::move(found->second);
            multi_sessions.erase(found);
        }
        context->accepting_renderers.store(false, std::memory_order_release);
        std::unordered_map<HWND,
            std::unique_ptr<iPhoneMirror::renderer::D3D11PreviewRenderer>> renderers;
        {
            std::scoped_lock lock(context->renderers_mutex);
            renderers.swap(context->renderers);
        }
        renderers.clear();
    }
    std::shared_ptr<iPhoneMirror::capture::ICaptureSession> capture;
    bool stopped{};
    {
        std::unique_lock lock(context->lifecycle_mutex);
        capture = std::move(context->capture);
        stopped = context->stopped;
        context->stopped = true;
    }
    if (capture && !stopped) capture->stop();
    // Capture destruction calls stop() defensively. Complete it before a new
    // session can reserve and reopen the same USB device.
    capture.reset();
    if (!context->wired_device_identity.empty()) {
        std::scoped_lock lock(state_mutex);
        wired_session_reservations.erase(context->wired_device_identity);
    }
    iPhoneMirror::logging::write(std::format("multi_session destroy handle={}", handle));
}

std::int32_t IM_CALL im_session_get_status(iPhoneMirror::SessionHandle handle,
    iPhoneMirror::CaptureStatus* status) {
    if (!status || status->struct_size != sizeof(iPhoneMirror::CaptureStatus))
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid CaptureStatus");
    auto context = find_multi_session(handle);
    if (!context)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    iPhoneMirror::capture::Snapshot snapshot;
    {
        std::shared_lock lock(context->lifecycle_mutex);
        if (!context->capture)
            return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
        snapshot = context->capture->snapshot();
    }
    status->api_version = iPhoneMirror::ApiVersion;
    status->state = static_cast<iPhoneMirror::CaptureState>(snapshot.state);
    status->width = snapshot.width;
    status->height = snapshot.height;
    status->fps = snapshot.fps;
    status->latency_ms = snapshot.latency_ms;
    status->video_frames = snapshot.video_frames;
    status->audio_packets = snapshot.audio_packets;
    status->audio_sample_rate = snapshot.audio_sample_rate;
    status->audio_channels = snapshot.audio_channels;
    status->failure_kind = static_cast<iPhoneMirror::CaptureFailureKind>(
        snapshot.failure_kind);
    status->failure_stage = static_cast<iPhoneMirror::CaptureFailureStage>(
        snapshot.failure_stage);
    status->error_code = snapshot.error_code;
    copy_text(status->message, snapshot.message);
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_get_video_output_status(
    iPhoneMirror::SessionHandle handle, void* hwnd,
    iPhoneMirror::VideoOutputStatus* status) {
    if (!status || status->struct_size != sizeof(iPhoneMirror::VideoOutputStatus))
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid VideoOutputStatus");
    const auto window = static_cast<HWND>(hwnd);
    if (window && !IsWindow(window))
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid preview HWND");
    auto context = find_multi_session(handle);
    if (!context)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");

    iPhoneMirror::capture::DecoderSwitchStatus decoder_status;
    {
        std::shared_lock lock(context->lifecycle_mutex);
        if (!context->capture || context->stopped)
            return fail(iPhoneMirror::Result::InvalidArgument, L"Session is stopped");
        decoder_status = context->capture->decoder_switch_status();
    }

    iPhoneMirror::renderer::OutputDiagnostics diagnostics{};
    if (window) {
        std::scoped_lock lock(context->renderers_mutex);
        const auto found = context->renderers.find(window);
        if (found == context->renderers.end() || !found->second)
            return fail(iPhoneMirror::Result::InvalidArgument,
                L"Preview renderer is not attached");
        diagnostics = found->second->output_diagnostics();
    }

    status->api_version = iPhoneMirror::ApiVersion;
    status->monitor_hdr_capability =
        static_cast<std::uint32_t>(diagnostics.monitor_capability);
    status->source_hdr_known = diagnostics.source_hdr_known ? 1 : 0;
    status->source_hdr = diagnostics.source_hdr ? 1 : 0;
    status->actual_hdr_surface = diagnostics.actual_hdr_surface ? 1 : 0;
    status->hdr_effective = diagnostics.hdr_effective ? 1 : 0;
    status->requested_color_output_preference =
        static_cast<std::uint32_t>(diagnostics.requested_preference);
    status->requested_decoder_preference =
        static_cast<std::uint32_t>(decoder_status.requested);
    status->applied_decoder_preference =
        static_cast<std::uint32_t>(decoder_status.applied);
    status->decoder_switch_state = static_cast<iPhoneMirror::DecoderSwitchState>(
        decoder_status.phase);
    status->decoder_runtime_mode = static_cast<iPhoneMirror::DecoderRuntimeMode>(
        decoder_status.runtime_mode);
    status->requested_decoder_generation = decoder_status.requested_generation;
    status->applied_decoder_generation = decoder_status.applied_generation;
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_attach_preview(iPhoneMirror::SessionHandle handle, void* hwnd) {
    const auto window = static_cast<HWND>(hwnd);
    if (!window || !IsWindow(window))
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid preview HWND");
    std::scoped_lock owner_lock(preview_window_mutex);
    auto context = find_multi_session(handle);
    if (!context || !context->accepting_renderers.load(std::memory_order_acquire))
        return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    iPhoneMirror::logging::write(std::format(
        "session_preview_attach begin handle={} hwnd=0x{:X} style=0x{:X} exstyle=0x{:X}",
        handle, reinterpret_cast<std::uintptr_t>(window),
        static_cast<std::uintptr_t>(GetWindowLongPtrW(window, GWL_STYLE)),
        static_cast<std::uintptr_t>(GetWindowLongPtrW(window, GWL_EXSTYLE))));
    try {
        std::weak_ptr<MultiSessionContext> weak = context;
        {
            std::shared_lock lifecycle_lock(context->lifecycle_mutex);
            std::scoped_lock renderers_lock(context->renderers_mutex);
            if (!context->accepting_renderers.load(std::memory_order_acquire) ||
                !context->capture || context->stopped)
                return fail(iPhoneMirror::Result::InvalidArgument, L"Session is stopping");

            const auto found = context->renderers.find(window);
            if (found != context->renderers.end()) {
                found->second->request_refresh();
                iPhoneMirror::logging::write(std::format(
                    "session_preview_attach reuse handle={} hwnd=0x{:X}",
                    handle, reinterpret_cast<std::uintptr_t>(window)));
                last_error.clear();
                return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
            }
        }

        release_preview_window_owners(window, context.get());
        auto renderer = std::make_unique<iPhoneMirror::renderer::D3D11PreviewRenderer>(window,
            [weak]() -> std::shared_ptr<const iPhoneMirror::media::DecodedFrame> {
                const auto locked = weak.lock();
                if (!locked) return nullptr;
                std::shared_lock lock(locked->lifecycle_mutex);
                return locked->capture ? locked->capture->next_render_frame() : nullptr;
            });
        {
            std::shared_lock lifecycle_lock(context->lifecycle_mutex);
            std::scoped_lock renderers_lock(context->renderers_mutex);
            // Allocate the map node before moving the running renderer. If
            // allocation fails, both locks unwind before its destructor joins
            // the frame provider (which also takes lifecycle_mutex).
            const auto slot = context->renderers.try_emplace(window).first;
            renderer->set_render_size_limit(context->preferences.render_max_width,
                context->preferences.render_max_height);
            renderer->set_max_fps(context->preferences.target_fps);
            renderer->set_interpolation(context->interpolation_fps,
                context->interpolation_mode, context->interpolation_adapter, context->interpolation_multiplier);
            renderer->set_dlss_output(context->stream_output);
            renderer->set_corner_profile(context->corner_radius, context->corner_exponent);
            renderer->set_color_output_preference(
                context->preferences.color_output_preference);
            renderer->set_image_adjustments(context->preferences.brightness,
                context->preferences.contrast, context->preferences.saturation,
                context->preferences.gamma);
            slot->second = std::move(renderer);
        }
        iPhoneMirror::logging::write(std::format(
            "session_preview_attach complete handle={} hwnd=0x{:X}",
            handle, reinterpret_cast<std::uintptr_t>(window)));
        last_error.clear();
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    } catch (const std::exception& error) {
        return fail(iPhoneMirror::Result::InternalError, L"Could not attach session preview: " + widen(error.what()));
    }
}

void IM_CALL im_session_detach_preview(iPhoneMirror::SessionHandle handle, void* hwnd) {
    std::scoped_lock owner_lock(preview_window_mutex);
    auto context = find_multi_session(handle);
    if (!context) return;
    std::unique_ptr<iPhoneMirror::renderer::D3D11PreviewRenderer> renderer;
    {
        std::scoped_lock lock(context->renderers_mutex);
        const auto window = static_cast<HWND>(hwnd);
        const auto found = context->renderers.find(window);
        if (found == context->renderers.end()) return;
        renderer = std::move(found->second);
        context->renderers.erase(found);
    }
    renderer.reset();
}

std::int32_t IM_CALL im_session_set_video_preferences(iPhoneMirror::SessionHandle handle,
    std::uint32_t width, std::uint32_t height, std::uint32_t fps) {
    if (!valid_video_preferences(width, height, fps))
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid video preferences");
    auto context = find_multi_session(handle);
    if (!context) return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    {
        std::unique_lock lock(context->lifecycle_mutex);
        if (!context->capture || context->stopped)
            return fail(iPhoneMirror::Result::InvalidArgument, L"Session is stopped");
        context->preferences.render_max_width = width;
        context->preferences.render_max_height = height;
        context->preferences.target_fps = fps;
        context->capture->set_target_fps(fps);
    }
    std::scoped_lock lock(context->renderers_mutex);
    for (auto& [_, renderer] : context->renderers) {
        renderer->set_render_size_limit(width, height);
        renderer->set_max_fps(fps);
    }
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_set_frame_runtime(const wchar_t* directory) {
    try { return iPhoneMirror::renderer::detail::set_frame_runtime(directory) ? 0 : -1; }
    catch (...) { return -1; }
}

void IM_CALL im_set_dlss_lifecycle_callback(DlssLifecycleCallback callback) {
    iPhoneMirror::renderer::detail::set_dlss_lifecycle_callback(callback);
}

std::uint32_t IM_CALL im_get_preview_adapter_capabilities(std::uint32_t key) {
    try {
        return iPhoneMirror::renderer::D3D11PreviewRenderer::adapter_capabilities(key);
    } catch (...) { return 0; }
}

std::int32_t IM_CALL im_get_preview_adapter(
    std::uint32_t index, std::uint32_t* key, wchar_t* name, std::uint32_t capacity) {
    if (!key || !name || capacity < 128) return static_cast<std::int32_t>(iPhoneMirror::Result::InvalidArgument);
    try {
        return iPhoneMirror::renderer::D3D11PreviewRenderer::adapter_info(index, *key, name, capacity)
            ? 0 : static_cast<std::int32_t>(iPhoneMirror::Result::DeviceNotFound);
    } catch (...) {
        return static_cast<std::int32_t>(iPhoneMirror::Result::InternalError);
    }
}

double IM_CALL im_session_preview_rate(iPhoneMirror::SessionHandle handle,
    void* hwnd, std::uint32_t* mode, std::uint32_t* target) {
    if (mode) *mode = 0;
    if (target) *target = 0;
    auto context = find_multi_session(handle);
    if (!context || !hwnd) return -1.0;
    std::scoped_lock lock(context->renderers_mutex);
    const auto found = context->renderers.find(static_cast<HWND>(hwnd));
    if (found == context->renderers.end() || !found->second) return -1.0;
    const auto& preview = *found->second;
    if (mode) *mode = preview.active_interpolation_mode();
    if (target) *target = preview.interpolation_target();
    return preview.preview_fps();
}

std::uint32_t IM_CALL im_session_interpolation_mode(iPhoneMirror::SessionHandle handle) {
    auto context = find_multi_session(handle);
    if (!context) return 0;
    std::scoped_lock lock(context->renderers_mutex);
    std::uint32_t mode{};
    for (const auto& [_, renderer] : context->renderers) {
        const auto active = renderer->active_interpolation_mode();
        if (active && (!mode || active < mode)) mode = active;
    }
    return mode;
}

std::int32_t IM_CALL im_session_set_interpolation(
    iPhoneMirror::SessionHandle handle, std::uint32_t fps, std::uint32_t mode, std::uint32_t adapter) {
    return im_session_set_interpolation_ex(handle, fps, mode, adapter, 0);
}

std::uint32_t IM_CALL im_session_interpolation_target(iPhoneMirror::SessionHandle handle) {
    auto context = find_multi_session(handle);
    if (!context) return 0;
    std::scoped_lock lock(context->renderers_mutex);
    for (const auto& [_, renderer] : context->renderers) {
        if (auto target = renderer->interpolation_target()) return target;
    }
    return 0;
}

using PreviewRecordingHandle = std::shared_ptr<iPhoneMirror::renderer::PreviewRecording>;
void* IM_CALL im_session_open_preview_recording(iPhoneMirror::SessionHandle handle, unsigned width, unsigned height) {
    if (width < 2 || height < 2 || width > 3840 || height > 2160 || ((width | height) & 1U)) return nullptr;
    try {
        const auto context = find_multi_session(handle);
        if (!context) return nullptr;
        std::scoped_lock lock(context->renderers_mutex);
        if (!context->preview_recording.expired()) return nullptr;
        iPhoneMirror::renderer::D3D11PreviewRenderer* selected{};
        int best{};
        const auto foreground = GetForegroundWindow();
        for (const auto& [hwnd, renderer] : context->renderers) {
            if (!renderer || !IsWindowVisible(hwnd)) continue;
            const auto mode = renderer->active_interpolation_mode();
            if (mode != iPhoneMirror::renderer::detail::Dlss &&
                mode != iPhoneMirror::renderer::detail::DlssBypassed) continue;
            const auto top = GetAncestor(hwnd, GA_ROOT);
            if (IsIconic(top)) continue;
            const int rank = top == foreground ? 3 : GetPropW(hwnd, L"iPhoneMirrorMainPreview") ? 2 : 1;
            if (rank > best) { best = rank; selected = renderer.get(); }
        }
        if (!selected) return nullptr;
        auto output = std::make_shared<iPhoneMirror::renderer::PreviewRecording>(width, height);
        auto result = std::make_unique<PreviewRecordingHandle>(output);
        context->preview_recording = output;
        selected->set_preview_recording(output);
        return result.release();
    } catch (...) { return nullptr; }
}
int IM_CALL im_arm_preview_recording(void* handle, std::int64_t epoch) {
    if (!handle) return 0;
    try { return (*static_cast<PreviewRecordingHandle*>(handle))->arm(epoch) ? 1 : 0; }
    catch (...) { return 0; }
}
void IM_CALL im_stop_preview_recording(void* handle, std::int64_t cutoff) {
    if (!handle) return;
    try { (*static_cast<PreviewRecordingHandle*>(handle))->stop(cutoff); } catch (...) {}
}
int IM_CALL im_read_preview_recording(void* handle, void* pixels, unsigned size,
    std::int64_t* qpc, std::uint64_t* submitted, unsigned timeout) {
    if (!handle || !qpc || !submitted) return -1;
    try { return (*static_cast<PreviewRecordingHandle*>(handle))->read(pixels, size, *qpc, *submitted,
        std::min(timeout, 100U)); }
    catch (...) { return -1; }
}
void IM_CALL im_close_preview_recording(void* handle) {
    im_stop_preview_recording(handle, 0);
    delete static_cast<PreviewRecordingHandle*>(handle);
}

using DlssOutputHandle = std::shared_ptr<iPhoneMirror::renderer::DlssOutput>;

void* IM_CALL im_session_open_dlss_output(iPhoneMirror::SessionHandle handle, unsigned width, unsigned height) {
    if (!iPhoneMirror::renderer::DlssOutput::valid_size(width, height)) return nullptr;
    try {
        auto context = find_multi_session(handle);
        if (!context) return nullptr;
        auto output = std::make_shared<iPhoneMirror::renderer::DlssOutput>(width, height);
        auto result = std::make_unique<DlssOutputHandle>(output);
        std::scoped_lock lock(context->renderers_mutex);
        context->stream_output = output;
        for (const auto& [_, renderer] : context->renderers)
            renderer->set_dlss_output(output);
        return result.release();
    } catch (...) { return nullptr; }
}

int IM_CALL im_read_dlss_output(void* output, std::int64_t time, std::int64_t tick,
    void* pixels, unsigned size) {
    if (!output) return 0;
    try { return (*static_cast<DlssOutputHandle*>(output))->read(time, tick, pixels, size); }
    catch (...) { return 0; }
}

int IM_CALL im_read_dlss_output_timed(void* output, std::int64_t time, std::int64_t tick,
    void* pixels, unsigned size, std::int64_t* content_ns) {
    if (!content_ns) return 0;
    *content_ns = 0;
    if (!output || tick <= 0 || tick > INT32_MAX || time < 2*tick || time > INT64_MAX-2*tick) return 0;
    try { return (*static_cast<DlssOutputHandle*>(output))->read(time, tick, pixels, size, content_ns); }
    catch (...) { return 0; }
}

void IM_CALL im_close_dlss_output(void* output) {
    delete static_cast<DlssOutputHandle*>(output);
}

std::int32_t IM_CALL im_session_set_interpolation_ex(iPhoneMirror::SessionHandle handle,
    std::uint32_t fps, std::uint32_t mode, std::uint32_t adapter, std::uint32_t multiplier) {
    if (fps > 1000 || (mode && mode != 11 && mode != 12 && (mode < 5 || mode > 6)) ||
        multiplier == 1 || multiplier > (mode == 11 ? 6U : 4U))
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid interpolation settings");
    auto context = find_multi_session(handle);
    if (!context) return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    std::shared_lock lifecycle(context->lifecycle_mutex);
    if (!context->capture || context->stopped)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Session is stopped");
    std::scoped_lock lock(context->renderers_mutex);
    context->interpolation_fps = fps;
    context->interpolation_mode = mode;
    context->interpolation_adapter = adapter;
    context->interpolation_multiplier = multiplier;
    for (auto& [_, renderer] : context->renderers) renderer->set_interpolation(fps, mode, adapter, multiplier);
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_set_image_adjustments(
    iPhoneMirror::SessionHandle handle, float brightness, float contrast,
    float saturation, float gamma) {
    if (!valid_image_adjustments(brightness, contrast, saturation, gamma)) {
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"Invalid image adjustments");
    }
    auto context = find_multi_session(handle);
    if (!context)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    {
        std::unique_lock lock(context->lifecycle_mutex);
        if (!context->capture || context->stopped)
            return fail(iPhoneMirror::Result::InvalidArgument, L"Session is stopped");
        context->preferences.brightness = brightness;
        context->preferences.contrast = contrast;
        context->preferences.saturation = saturation;
        context->preferences.gamma = gamma;
    }
    {
        std::scoped_lock lock(context->renderers_mutex);
        for (auto& [_, renderer] : context->renderers)
            renderer->set_image_adjustments(
                brightness, contrast, saturation, gamma);
    }
    iPhoneMirror::logging::write(std::format(
        "multi_session image_adjustments handle={} brightness={:.3f} "
        "contrast={:.3f} saturation={:.3f} gamma={:.3f}",
        handle, brightness, contrast, saturation, gamma));
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_set_pipeline_preferences(
    iPhoneMirror::SessionHandle handle, std::uint32_t decoder_preference,
    std::uint32_t color_output_preference) {
    if (decoder_preference > static_cast<std::uint32_t>(
            iPhoneMirror::media::DecoderPreference::SoftwareCompatible) ||
        color_output_preference > static_cast<std::uint32_t>(
            iPhoneMirror::media::ColorOutputPreference::PreferHdrWhenSupported)) {
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"Invalid decoder or color output preference");
    }
    auto context = find_multi_session(handle);
    if (!context) return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    const auto decoder = static_cast<iPhoneMirror::media::DecoderPreference>(decoder_preference);
    const auto color = static_cast<iPhoneMirror::media::ColorOutputPreference>(
        color_output_preference);
    {
        std::unique_lock lock(context->lifecycle_mutex);
        if (!context->capture || context->stopped)
            return fail(iPhoneMirror::Result::InvalidArgument, L"Session is stopped");
        context->preferences.decoder_preference = decoder;
        context->preferences.color_output_preference = color;
        context->capture->set_decoder_preference(decoder);
    }
    {
        std::scoped_lock lock(context->renderers_mutex);
        for (auto& [_, renderer] : context->renderers)
            renderer->set_color_output_preference(color);
    }
    iPhoneMirror::logging::write(std::format(
        "multi_session pipeline_preferences handle={} decoder={} color_output={} "
        "transport_restarted=false",
        handle, iPhoneMirror::media::decoder_preference_name(decoder),
        static_cast<unsigned>(color)));
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_set_audio_enabled(iPhoneMirror::SessionHandle handle, std::int32_t enabled) {
    auto context = find_multi_session(handle);
    if (!context) return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    std::unique_lock lock(context->lifecycle_mutex);
    if (!context->capture || context->stopped)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Session is stopped");
    context->preferences.play_audio = enabled != 0;
    context->capture->set_audio_enabled(enabled != 0);
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_set_audio_volume(iPhoneMirror::SessionHandle handle, float volume) {
    if (!std::isfinite(volume) || volume < 0.0F || volume > 1.0F)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid audio volume");
    auto context = find_multi_session(handle);
    if (!context) return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    std::unique_lock lock(context->lifecycle_mutex);
    if (!context->capture || context->stopped)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Session is stopped");
    context->preferences.audio_volume = volume;
    context->capture->set_audio_volume(volume);
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_set_audio_playback_preferences(
    iPhoneMirror::SessionHandle handle, std::uint32_t buffer, std::int32_t sync,
    std::int32_t device_output) {
    if (buffer > 3 || sync < 0 || sync > 1 || device_output < 0 || device_output > 1)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid audio playback preferences");
    auto context = find_multi_session(handle);
    if (!context) return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    std::unique_lock lock(context->lifecycle_mutex);
    if (!context->capture || context->stopped)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Session is stopped");
    auto* wired = dynamic_cast<iPhoneMirror::capture::CaptureSession*>(context->capture.get());
    if (device_output && !wired)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Device audio output requires a USB capture session");
    context->capture->set_audio_playback_preferences(buffer, sync != 0);
    if (wired) wired->set_device_audio_route(device_output != 0);
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_set_corner_profile(iPhoneMirror::SessionHandle handle,
    float radius, float exponent) {
    if (!std::isfinite(radius) || !std::isfinite(exponent) || radius < 0 || radius > 0.5F ||
        exponent < 1.5F || exponent > 8.0F)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid corner profile");
    auto context = find_multi_session(handle);
    if (!context) return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    {
        std::unique_lock lock(context->lifecycle_mutex);
        if (!context->capture || context->stopped)
            return fail(iPhoneMirror::Result::InvalidArgument, L"Session is stopped");
        context->corner_radius = radius;
        context->corner_exponent = exponent;
    }
    std::scoped_lock lock(context->renderers_mutex);
    for (auto& [_, renderer] : context->renderers)
        renderer->set_corner_profile(radius, exponent);
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_get_latest_video_timestamp(iPhoneMirror::SessionHandle handle,
    std::int64_t* timestamp) {
    if (!timestamp) return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid timestamp pointer");
    auto context = find_multi_session(handle);
    if (!context)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    std::shared_lock lock(context->lifecycle_mutex);
    if (!context->capture)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    *timestamp = context->capture->latest_frame_timestamp();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_try_get_latest_video_size(iPhoneMirror::SessionHandle handle,
    std::uint32_t* width, std::uint32_t* height) {
    return im_session_try_get_latest_video_geometry(handle, width, height, nullptr);
}

std::int32_t IM_CALL im_session_try_get_latest_video_geometry(iPhoneMirror::SessionHandle handle,
    std::uint32_t* width, std::uint32_t* height, std::int32_t* orientation_turns) {
    if (!width || !height) return static_cast<std::int32_t>(iPhoneMirror::Result::InvalidArgument);
    const auto context = find_multi_session(handle);
    if (!context) return static_cast<std::int32_t>(iPhoneMirror::Result::InvalidArgument);
    std::shared_lock lock(context->lifecycle_mutex, std::try_to_lock);
    if (!lock.owns_lock() || !context->capture || context->stopped)
        return static_cast<std::int32_t>(iPhoneMirror::Result::CaptureBackendUnavailable);
    const auto frame = context->capture->latest_frame();
    *width = frame ? frame->width : 0;
    *height = frame ? frame->height : 0;
    if (orientation_turns)
        *orientation_turns = frame && frame->device_orientation_turns
            ? static_cast<std::int32_t>(*frame->device_orientation_turns % 4U) : -1;
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

static std::int32_t copy_session_video_frame(iPhoneMirror::SessionHandle handle,
    iPhoneMirror::VideoFrameInfo* info, std::uint8_t* buffer, std::uint32_t* buffer_size,
    std::uint32_t max_width, std::uint32_t max_height, std::int32_t* orientation_turns) {
    if (!info || info->struct_size != sizeof(iPhoneMirror::VideoFrameInfo) || !buffer_size ||
        ((max_width == 0) != (max_height == 0)))
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid video frame request");
    auto context = find_multi_session(handle);
    if (!context)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    std::shared_ptr<const iPhoneMirror::media::DecodedFrame> frame;
    {
        std::shared_lock lock(context->lifecycle_mutex);
        if (!context->capture)
            return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
        frame = context->capture->latest_frame();
    }
    if (!frame || frame->width == 0 || frame->height == 0)
        return fail(iPhoneMirror::Result::CaptureBackendUnavailable, L"Waiting for first decoded frame");
    std::uint32_t width = frame->width;
    std::uint32_t height = frame->height;
    if (max_width != 0) {
        const auto scale = std::min(1.0, std::min(static_cast<double>(max_width) / width,
            static_cast<double>(max_height) / height));
        width = std::max<std::uint32_t>(1, static_cast<std::uint32_t>(std::lround(width * scale)));
        height = std::max<std::uint32_t>(1, static_cast<std::uint32_t>(std::lround(height * scale)));
    }
    const auto required64 = static_cast<std::uint64_t>(width) * height * 4U;
    if (required64 > std::numeric_limits<std::uint32_t>::max())
        return fail(iPhoneMirror::Result::InternalError, L"Frame is too large");
    const auto required = static_cast<std::uint32_t>(required64);
    info->api_version = iPhoneMirror::ApiVersion;
    info->width = width;
    info->height = height;
    info->stride = width * 4U;
    info->pixel_format = 1;
    info->timestamp_100ns = frame->timestamp_100ns;
    if (orientation_turns)
        *orientation_turns = frame->device_orientation_turns
            ? static_cast<std::int32_t>(*frame->device_orientation_turns % 4U) : -1;
    const auto capacity = *buffer_size;
    *buffer_size = required;
    if (!buffer || capacity < required)
        return static_cast<std::int32_t>(iPhoneMirror::Result::BufferTooSmall);
    const auto converted = max_width == 0 ? nv12_to_bgra(*frame, buffer)
        : nv12_to_bgra_scaled(*frame, buffer, width, height);
    return converted ? static_cast<std::int32_t>(iPhoneMirror::Result::Ok)
        : fail(iPhoneMirror::Result::ProtocolError, L"Invalid decoded NV12 frame");
}

std::int32_t IM_CALL im_session_copy_latest_video_frame(iPhoneMirror::SessionHandle handle,
    iPhoneMirror::VideoFrameInfo* info, std::uint8_t* buffer, std::uint32_t* buffer_size,
    std::uint32_t max_width, std::uint32_t max_height) {
    return copy_session_video_frame(handle, info, buffer, buffer_size, max_width, max_height, nullptr);
}

std::int32_t IM_CALL im_session_copy_latest_video_frame_with_orientation(
    iPhoneMirror::SessionHandle handle, iPhoneMirror::VideoFrameInfo* info,
    std::uint8_t* buffer, std::uint32_t* buffer_size,
    std::uint32_t max_width, std::uint32_t max_height, std::int32_t* orientation_turns) {
    return copy_session_video_frame(handle, info, buffer, buffer_size, max_width, max_height, orientation_turns);
}

static std::int32_t copy_session_video_frame_nv12(
    iPhoneMirror::SessionHandle handle, iPhoneMirror::VideoFrameInfo* info,
    std::uint8_t* buffer, std::uint32_t* buffer_size,
    std::uint32_t output_width, std::uint32_t output_height, std::int64_t* content_ns) {
    if (content_ns) *content_ns = 0;
    if (!info || info->struct_size != sizeof(iPhoneMirror::VideoFrameInfo) ||
        !buffer_size || output_width == 0 || output_height == 0 ||
        (output_width & 1U) != 0 || (output_height & 1U) != 0) {
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"Invalid NV12 video frame request");
    }
    auto context = find_multi_session(handle);
    if (!context)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    std::shared_ptr<const iPhoneMirror::media::DecodedFrame> frame;
    {
        std::shared_lock lock(context->lifecycle_mutex);
        if (!context->capture)
            return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
        frame = context->capture->latest_frame();
    }
    if (!frame || frame->width == 0 || frame->height == 0)
        return fail(iPhoneMirror::Result::CaptureBackendUnavailable,
            L"Waiting for first decoded frame");
    const auto required =
        iPhoneMirror::media::detail::checked_nv12_buffer_size(
            output_width, output_height);
    if (!required)
        return fail(iPhoneMirror::Result::InternalError, L"NV12 frame is too large");
    info->api_version = iPhoneMirror::ApiVersion;
    info->width = output_width;
    info->height = output_height;
    info->stride = output_width;
    info->pixel_format = 2;
    info->timestamp_100ns = frame->timestamp_100ns;
    const auto capacity = *buffer_size;
    *buffer_size = *required;
    if (!buffer || capacity < *required)
        return static_cast<std::int32_t>(iPhoneMirror::Result::BufferTooSmall);
    if (!iPhoneMirror::media::detail::copy_nv12_frame_letterboxed_sdr(
            *frame, std::span<std::uint8_t>(buffer, *required), output_width, output_height))
        return fail(iPhoneMirror::Result::ProtocolError, L"Invalid decoded NV12/P010 frame");
    if (content_ns)
        *content_ns = std::chrono::duration_cast<std::chrono::nanoseconds>(
            frame->received_at.time_since_epoch()).count();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_copy_latest_video_frame_nv12(
    iPhoneMirror::SessionHandle handle, iPhoneMirror::VideoFrameInfo* info,
    std::uint8_t* buffer, std::uint32_t* buffer_size,
    std::uint32_t output_width, std::uint32_t output_height) {
    return copy_session_video_frame_nv12(handle, info, buffer, buffer_size, output_width, output_height, nullptr);
}

std::int32_t IM_CALL im_session_copy_latest_video_frame_nv12_timed(
    iPhoneMirror::SessionHandle handle, iPhoneMirror::VideoFrameInfo* info,
    std::uint8_t* buffer, std::uint32_t* buffer_size,
    std::uint32_t output_width, std::uint32_t output_height, std::int64_t* content_ns) {
    if (!content_ns)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Missing content timestamp");
    return copy_session_video_frame_nv12(handle, info, buffer, buffer_size, output_width, output_height, content_ns);
}

std::int32_t IM_CALL im_session_copy_next_audio_packet(
    iPhoneMirror::SessionHandle handle, std::uint64_t after_sequence,
    iPhoneMirror::AudioPacketInfo* info, std::uint8_t* buffer,
    std::uint32_t* buffer_size) {
    if (!info || info->struct_size != sizeof(iPhoneMirror::AudioPacketInfo) ||
        !buffer_size)
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"Invalid audio packet request");
    auto context = find_multi_session(handle);
    if (!context)
        return fail(iPhoneMirror::Result::InvalidArgument,
            L"Unknown session handle");
    std::shared_ptr<const iPhoneMirror::capture::AudioPacket> packet;
    {
        std::shared_lock lock(context->lifecycle_mutex);
        if (!context->capture || context->stopped)
            return fail(iPhoneMirror::Result::InvalidArgument,
                L"Session is stopped");
        packet = context->capture->next_audio_packet(after_sequence);
    }
    if (!packet)
        return static_cast<std::int32_t>(
            iPhoneMirror::Result::CaptureBackendUnavailable);
    if (packet->pcm.size() > std::numeric_limits<std::uint32_t>::max())
        return fail(iPhoneMirror::Result::InternalError,
            L"Audio packet is too large");
    const auto required = static_cast<std::uint32_t>(packet->pcm.size());
    info->api_version = iPhoneMirror::ApiVersion;
    info->sequence = packet->sequence;
    info->sample_rate = packet->sample_rate;
    info->channels = packet->channels;
    info->bits_per_sample = packet->bits_per_sample;
    const auto capacity = *buffer_size;
    *buffer_size = required;
    if (!buffer || capacity < required)
        return static_cast<std::int32_t>(
            iPhoneMirror::Result::BufferTooSmall);
    if (required != 0)
        std::memcpy(buffer, packet->pcm.data(), required);
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_force_preview_refresh(iPhoneMirror::SessionHandle handle) {
    auto context = find_multi_session(handle);
    if (!context) return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    std::scoped_lock lock(context->renderers_mutex);
    if (context->renderers.empty())
        return fail(iPhoneMirror::Result::CaptureBackendUnavailable, L"Session preview is detached");
    for (auto& [_, renderer] : context->renderers) renderer->request_refresh();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_set_window_device_frame(iPhoneMirror::SessionHandle handle,
    void* hwnd, std::uint32_t width, std::uint32_t height, const std::uint8_t* bgra,
    const std::uint8_t* mask, float x, float y, float w, float h) {
    if (!bgra || !mask || width < 1 || height < 1 || width > 4096 || height > 4096 ||
        !std::isfinite(x) || !std::isfinite(y) || !std::isfinite(w) || !std::isfinite(h) ||
        x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > 1.00001F || y + h > 1.00001F)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid device frame artwork");
    auto context = find_multi_session(handle);
    if (!context) return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    try {
        auto art = std::make_shared<iPhoneMirror::renderer::DeviceFrameArtwork>();
        art->width = width; art->height = height;
        art->screen_x = x; art->screen_y = y; art->screen_width = w; art->screen_height = h;
        art->premultiplied_bgra.assign(bgra, bgra + static_cast<std::size_t>(width) * height * 4);
        art->screen_mask.assign(mask, mask + static_cast<std::size_t>(width) * height);
        std::scoped_lock lock(context->renderers_mutex);
        const auto found = context->renderers.find(static_cast<HWND>(hwnd));
        if (found == context->renderers.end())
            return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown preview window");
        found->second->set_device_frame(std::move(art));
        return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
    } catch (const std::exception&) {
        return fail(iPhoneMirror::Result::InvalidArgument, L"Could not load device frame artwork");
    }
}

std::int32_t IM_CALL im_session_set_window_phone_frame(iPhoneMirror::SessionHandle handle,
    void* hwnd, std::int32_t enabled) {
    auto context = find_multi_session(handle);
    if (!context) return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    std::scoped_lock lock(context->renderers_mutex);
    const auto found = context->renderers.find(static_cast<HWND>(hwnd));
    if (found == context->renderers.end())
        return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown preview window");
    found->second->set_phone_frame(enabled != 0);
    // The application supplies the selected artwork again when enabling.
    // Drop both the pending CPU copy and uploaded textures after disabling,
    // including when a paused source is redrawn without a new video frame.
    if (enabled == 0) found->second->set_device_frame(nullptr);
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_get_window_phone_frame_orientation(
    iPhoneMirror::SessionHandle handle, void* hwnd) {
    auto context = find_multi_session(handle);
    if (!context) return -1;
    std::scoped_lock lock(context->renderers_mutex);
    const auto found = context->renderers.find(static_cast<HWND>(hwnd));
    return found == context->renderers.end() ? -1 : found->second->presented_phone_frame_orientation();
}

std::int32_t IM_CALL im_session_set_window_corner_profile(iPhoneMirror::SessionHandle handle,
    void* hwnd, float radius, float exponent) {
    if (!std::isfinite(radius) || !std::isfinite(exponent) || radius < 0 || radius > 0.5F ||
        exponent < 1.5F || exponent > 8.0F)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid window corner profile");
    auto context = find_multi_session(handle);
    if (!context) return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    std::scoped_lock lock(context->renderers_mutex);
    const auto found = context->renderers.find(static_cast<HWND>(hwnd));
    if (found == context->renderers.end())
        return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown preview window");
    found->second->set_corner_profile(radius, exponent);
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_set_window_rotation(iPhoneMirror::SessionHandle handle,
    void* hwnd, std::int32_t quarter_turns) {
    auto context = find_multi_session(handle);
    if (!context) return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    std::shared_lock lifecycle_lock(context->lifecycle_mutex);
    if (!context->capture || context->stopped)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Session is stopped");
    std::scoped_lock renderers_lock(context->renderers_mutex);
    const auto found = context->renderers.find(static_cast<HWND>(hwnd));
    if (found == context->renderers.end())
        return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown preview window");
    const auto normalized = ((quarter_turns % 4) + 4) % 4;
    // A rotation is a local preview preference. Reconfiguring the QuickTime
    // display stream here sends HPD0/HPD1 over USB and can make iOS terminate
    // an otherwise healthy mirroring session during a game orientation change.
    found->second->set_rotation(normalized);
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

std::int32_t IM_CALL im_session_set_window_opacity(iPhoneMirror::SessionHandle handle,
    void* hwnd, float opacity) {
    if (!std::isfinite(opacity) || opacity < 0.1F || opacity > 1.0F)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Invalid window opacity");
    auto context = find_multi_session(handle);
    if (!context) return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown session handle");
    std::scoped_lock lock(context->renderers_mutex);
    const auto window = static_cast<HWND>(hwnd);
    const auto found = context->renderers.find(window);
    if (found == context->renderers.end() ||
        (GetWindowLongPtrW(window, GWL_EXSTYLE) & WS_EX_NOREDIRECTIONBITMAP) == 0)
        return fail(iPhoneMirror::Result::InvalidArgument, L"Unknown composition preview window");
    found->second->set_opacity(opacity);
    last_error.clear();
    return static_cast<std::int32_t>(iPhoneMirror::Result::Ok);
}

const wchar_t* IM_CALL im_last_error() { return last_error.c_str(); }
