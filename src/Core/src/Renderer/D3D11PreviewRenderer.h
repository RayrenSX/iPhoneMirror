#pragma once

#include "Media/MediaFoundationDecoder.h"

#include <Windows.h>

#include <cstdint>
#include <functional>
#include <memory>
#include <vector>

#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
struct ID3D11RenderTargetView;
#endif

namespace iPhoneMirror::renderer {

namespace detail {

// Source timestamps can repeat across capture sessions and zero is a valid
// timestamp. Track the presented picture without holding an extra GPU frame.
class PresentedPreviewFrame final {
public:
    [[nodiscard]] bool matches(const std::shared_ptr<const media::DecodedFrame>& frame) const noexcept {
        return frame && timestamp_ == frame->timestamp_100ns && frame_.lock() == frame;
    }

    void set(const std::shared_ptr<const media::DecodedFrame>& frame) noexcept {
        frame_ = frame;
        timestamp_ = frame->timestamp_100ns;
    }

    void clear() noexcept { frame_.reset(); }

private:
    std::weak_ptr<const media::DecodedFrame> frame_;
    std::int64_t timestamp_{};
};

} // namespace detail

enum class MonitorHdrCapability : std::uint8_t {
    Unknown,
    Sdr,
    Hdr,
};

struct OutputDiagnostics {
    MonitorHdrCapability monitor_capability{MonitorHdrCapability::Unknown};
    bool source_hdr_known{};
    bool source_hdr{};
    bool actual_hdr_surface{};
    bool hdr_effective{};
    media::ColorOutputPreference requested_preference{
        media::ColorOutputPreference::Auto};
};

#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
// Per-renderer fault injection for the opt-in synthetic GPU smoke test only.
// S_OK from before_present delegates to the real swap-chain presentation.
struct PreviewTestHooks {
    std::function<bool()> before_upload;
    std::function<HRESULT()> before_present;
    std::function<void(HRESULT)> after_present;
    std::function<void(float, ID3D11RenderTargetView*)> inspect_interpolation;
    // Runs after the initial swap chain is bound but before its worker starts.
    std::function<void()> after_initialize;
    std::function<DWORD(HANDLE, DWORD)> wait_for_timer;
};
#endif

struct DeviceFrameArtwork {
    std::uint32_t width{}, height{};
    float screen_x{}, screen_y{}, screen_width{}, screen_height{};
    std::vector<std::uint8_t> premultiplied_bgra;
    std::vector<std::uint8_t> screen_mask;
};

class D3D11PreviewRenderer {
public:
    using FrameProvider = std::function<std::shared_ptr<const media::DecodedFrame>()>;

    D3D11PreviewRenderer(HWND window, FrameProvider provider
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
        , PreviewTestHooks test_hooks = {}
#endif
    );
    ~D3D11PreviewRenderer();
    D3D11PreviewRenderer(const D3D11PreviewRenderer&) = delete;
    D3D11PreviewRenderer& operator=(const D3D11PreviewRenderer&) = delete;

    // Re-present the newest complete frame even when its media timestamp has
    // not changed. Used after a window resize/device restore and by the GUI's
    // explicit refresh action.
    void request_refresh() noexcept;
    // Drops the retained frame and presents black on the render thread. This
    // prevents the previous iPhone's last frame from remaining visible after
    // the user selects another device.
    void clear() noexcept;
    // Zero restores the normal low-latency preview cap.
    // 0 auto, 5 RIFE Lite, 6 RIFE, 11 DLSS-G and 12 FSR FG (fixed 2x). No local synthesis fallback.
    [[nodiscard]] std::uint32_t active_interpolation_mode() const noexcept;
    void set_interpolation(std::uint32_t fps, std::uint32_t mode, std::uint32_t adapter, std::uint32_t multiplier = 0) noexcept;
    std::uint32_t interpolation_target() const noexcept;
    // Successful local video submissions per second, or -1 before the first sample.
    [[nodiscard]] double preview_fps() const noexcept;
    static std::uint32_t adapter_capabilities(std::uint32_t key);
    static bool adapter_info(std::uint32_t index, std::uint32_t& key, wchar_t* name, std::uint32_t capacity);
    void set_max_fps(std::uint32_t fps) noexcept;
    // Limits the local GPU intermediate render texture while leaving the
    // decoded/USB source untouched. (0,0) uses native source resolution.
    void set_render_size_limit(std::uint32_t width, std::uint32_t height) noexcept;
    // Configures the top-level preview's continuous display outline. Radius is
    // normalized to the short edge; zero disables clipping. Child/main-window
    // previews remain rectangular because their WPF panel owns that shape.
    void set_corner_profile(float normalized_radius, float curve_exponent) noexcept;
    void set_phone_frame(bool enabled) noexcept;
    void set_device_frame(std::shared_ptr<const DeviceFrameArtwork> artwork) noexcept;
    [[nodiscard]] int presented_phone_frame_orientation() const noexcept;
    void set_rotation(std::int32_t quarter_turns) noexcept;
    // Applies to this composition visual only, including its black background.
    void set_opacity(float opacity) noexcept;
    void set_color_output_preference(media::ColorOutputPreference preference) noexcept;
    void set_image_adjustments(float brightness, float contrast,
        float saturation, float gamma) noexcept;
    // Lock-free snapshot intended for UI diagnostics. HDR is effective only
    // for an HDR source on an HDR monitor with a committed FP16/scRGB surface.
    [[nodiscard]] OutputDiagnostics output_diagnostics() const noexcept;

private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};

} // namespace iPhoneMirror::renderer
