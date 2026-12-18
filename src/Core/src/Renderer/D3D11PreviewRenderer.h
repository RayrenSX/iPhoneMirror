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

struct PreviewPerfSnapshot {
    std::uint64_t upload_count{};
    double upload_ms{};
    std::uint64_t present_calls{};
    std::uint64_t present_ok{};
    std::uint64_t present_busy{};
    std::uint64_t present_occluded{};
    std::uint64_t present_failed{};
    double present_ms{};
    double present_retry_ms{};
    std::uint64_t original_presented{};
    std::uint64_t generated_presented{};
    std::uint64_t dropped_generated_expired{};
    std::uint64_t dropped_generated_new_frame{};
    std::uint64_t dropped_generated_budget{};
    std::uint64_t dropped_generated_busy{};
    std::uint64_t overload_gpu_slow{};
    std::uint64_t overload_present_busy{};
    std::uint64_t overload_deadline_expired{};
    std::uint64_t skipped_originals{};
    std::uint64_t ratio_downshifts{};
    std::uint64_t ratio_frames[7]{};
    std::uint32_t active_ratio{};
    std::uint32_t active_mode{};
    std::uint64_t gen_batches{};
    std::uint64_t gen_frames{};
    std::uint64_t gen_gpu_samples{};
    std::uint64_t gen_gpu_extra_frames{};
    std::uint64_t gen_first_frame_samples{};
    std::uint64_t gen_first_ready_pred_samples{};
    std::uint64_t gen_probe_count{};
    double gen_cpu_copy_in_ms{};
    double gen_cpu_flow_ms{};
    double gen_cpu_handoff_in_ms{};
    double gen_cpu_dlss_first_ms{};
    double gen_cpu_dlss_extra_ms{};
    double gen_cpu_submit_ms{};
    double gen_cpu_fence_wait_ms{};
    double gen_cpu_handoff_out_ms{};
    double gen_gpu_dlss_first_ms{};
    double gen_gpu_dlss_extra_ms{};
    double gen_gpu_batch_total_ms{};
    double gen_first_frame_ready_ms{};
    double gen_batch_ready_ms{};
    double gen_first_ready_pred_err_ms{};
    double gen_last_actual_first_ready_ms{};
    double gen_current_est_first_ready_ms{};
};

#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
struct PresentedFrameRecord {
    bool generated{};
    std::int64_t pts{};
    double receive_to_present_ms{};
    double present_time_ms{};
    unsigned ratio{};
    unsigned phase_index{};
};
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
    std::function<void(const PresentedFrameRecord&)> on_presented;
};
#endif

struct DeviceFrameArtwork {
    std::uint32_t width{}, height{};
    float screen_x{}, screen_y{}, screen_width{}, screen_height{};
    std::vector<std::uint8_t> premultiplied_bgra;
    std::vector<std::uint8_t> screen_mask;
};

class DlssOutput;
class PreviewRecording;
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
    // 0 auto, 5 RIFE Lite, 6 RIFE, 11 DLSS-G (0 display match or 2..6), 12 FSR FG (fixed 2x).
    [[nodiscard]] std::uint32_t active_interpolation_mode() const noexcept;
    void set_interpolation(std::uint32_t fps, std::uint32_t mode, std::uint32_t adapter, std::uint32_t multiplier = 0) noexcept;
    std::uint32_t interpolation_target() const noexcept;
    void set_dlss_output(std::weak_ptr<DlssOutput> output) noexcept;
    void set_preview_recording(std::weak_ptr<PreviewRecording> output) noexcept;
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
    [[nodiscard]] PreviewPerfSnapshot perf_snapshot() const noexcept;
    void reset_perf_snapshot() noexcept;
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
    void inject_gpu_spike_for_test(std::uint64_t sample_idx, double spike_ms) noexcept;
#endif

private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};

} // namespace iPhoneMirror::renderer
