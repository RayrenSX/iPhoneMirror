#pragma once

#include "Capture/DecoderSwitchCoordinator.h"
#include "Capture/ICaptureSession.h"
#include "Capture/PreviewAudioSync.h"
#include "Protocol/QuickTimeSession.h"

#include <atomic>
#include <chrono>
#include <cstddef>
#include <cstdint>
#include <deque>
#include <exception>
#include <functional>
#include <memory>
#include <mutex>
#include <optional>
#include <span>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <utility>
#include <vector>

namespace iPhoneMirror::audio {
class WasapiRenderer;
}

namespace iPhoneMirror::transport {
struct AppleUsbDevice;
}

namespace iPhoneMirror::capture {

// Device discovery enters usbmux/lockdownd and can make Apple's management
// stack reopen interfaces. Keep it outside the wired USB transition window.
[[nodiscard]] bool try_begin_usb_device_discovery() noexcept;
void end_usb_device_discovery() noexcept;

class UsbConfigurationNotReadyError final : public std::runtime_error {
public:
    using std::runtime_error::runtime_error;
};

namespace detail {

struct VideoInputMetadata {
    std::int64_t timestamp{};
    std::chrono::steady_clock::time_point received_at;
    std::optional<unsigned> rotation_turns;
    bool native_airplay{};
    std::optional<unsigned> physical_turns;
    // QuickTime attachment 29 is relative to the encoded pixels. It is
    // distinct from SpringBoard's physical orientation, especially on iPad.
    std::optional<unsigned> canvas_turns;
};

class VideoInputMetadataQueue {
public:
    void push(VideoInputMetadata metadata) {
        entries_.push_back(std::move(metadata));
        // Bound metadata independently of encoded media when a decoder stops
        // returning timestamps. Expired entries can never be guessed later.
        while (entries_.size() > 512) entries_.pop_front();
    }
    [[nodiscard]] std::optional<VideoInputMetadata> take(std::int64_t timestamp) {
        for (auto entry = entries_.begin(); entry != entries_.end(); ++entry) {
            if (entry->timestamp != timestamp) continue;
            auto result = *entry;
            entries_.erase(entry);
            return result;
        }
        return std::nullopt;
    }
    void clear() noexcept { entries_.clear(); }
private:
    std::deque<VideoInputMetadata> entries_;
};

enum class FrameOrientationResult { Applied, OrientationUnavailable, InvalidPixels };
struct AppliedVideoOrientation {
    FrameOrientationResult status;
    std::optional<unsigned> pixel_turns;
};
[[nodiscard]] AppliedVideoOrientation apply_video_input_metadata(
    media::DecodedFrame& frame, const std::optional<VideoInputMetadata>& metadata,
    bool native_airplay, std::chrono::steady_clock::time_point fallback_received_at,
    std::optional<unsigned> last_native_direction = std::nullopt,
    std::vector<std::uint8_t>* rotation_scratch = nullptr,
    std::wstring_view product_type = {});

class UsbOrientationWarningState {
public:
    using Clock = std::chrono::steady_clock;
    enum class Notice { None, Banner, RetryExhausted };

    void observe_frame(bool verified_direction, Clock::time_point now) noexcept {
        if (!first_frame_at_) first_frame_at_ = now;
        verified_frame_seen_ |= verified_direction;
    }

    void update_observer(bool available, bool retries_exhausted, Clock::time_point now) noexcept {
        if (available) unavailable_since_.reset();
        else if (!unavailable_since_) unavailable_since_ = now;
        retries_exhausted_ = retries_exhausted;
    }

    [[nodiscard]] Notice notice(Clock::time_point now) const noexcept {
        if (!first_frame_at_ || !unavailable_since_) return Notice::None;
        // Let startup and brief read failures settle before covering the preview.
        const auto started = *first_frame_at_ > *unavailable_since_ ? *first_frame_at_ : *unavailable_since_;
        const auto elapsed = now - started;
        constexpr auto grace = std::chrono::seconds(3);
        constexpr auto banner_duration = std::chrono::seconds(8);
        if (elapsed < grace) return Notice::None;
        if (verified_frame_seen_ && retries_exhausted_) return Notice::RetryExhausted;
        return elapsed < grace + banner_duration ? Notice::Banner : Notice::None;
    }

private:
    std::optional<Clock::time_point> first_frame_at_;
    std::optional<Clock::time_point> unavailable_since_;
    bool verified_frame_seen_{};
    bool retries_exhausted_{};
};

// Display release may be missing while audio packets keep arriving. Completion
// is driven by elapsed time on every transport iteration, never by an idle read.
class DisplayReconfigureGate {
public:
    using Clock = std::chrono::steady_clock;
    void begin(Clock::time_point now) noexcept {
        pending_ = true; released_ = false;
        deadline_ = now + std::chrono::milliseconds(1200);
    }
    void observe_release() noexcept { if (pending_) released_ = true; }
    [[nodiscard]] bool pending() const noexcept { return pending_; }
    [[nodiscard]] bool released() const noexcept { return released_; }
    [[nodiscard]] bool ready(Clock::time_point now) const noexcept {
        return pending_ && (released_ || now >= deadline_);
    }
    void finish() noexcept { pending_ = released_ = false; }
private:
    bool pending_{}, released_{};
    Clock::time_point deadline_{};
};

struct VideoDimensions {
    std::uint32_t width{};
    std::uint32_t height{};
};

// Explicit process-only diagnostic input. Both values must be plain decimal
// dimensions in [16, 8192]; ordinary saved capture preferences stay unchanged.
[[nodiscard]] std::optional<VideoDimensions> parse_usb_diagnostic_display_override(
    std::wstring_view width, std::wstring_view height) noexcept;
[[nodiscard]] std::optional<VideoDimensions> read_usb_diagnostic_display_override();

void normalize_wired_screen_mirroring_color(
    media::DecodedFrame& frame) noexcept;

[[nodiscard]] constexpr std::uint64_t pack_video_dimensions(
    std::uint32_t width, std::uint32_t height) noexcept {
    return (static_cast<std::uint64_t>(width) << 32U) | height;
}

[[nodiscard]] constexpr VideoDimensions unpack_video_dimensions(
    std::uint64_t packed) noexcept {
    return {
        .width = static_cast<std::uint32_t>(packed >> 32U),
        .height = static_cast<std::uint32_t>(packed),
    };
}

class VideoWorkerFailure final {
public:
    void capture_current() noexcept;
    [[nodiscard]] bool failed() const noexcept;
    void rethrow_if_set() const;

private:
    mutable std::mutex mutex_;
    std::exception_ptr error_;
    std::atomic_bool failed_{};
};

class StreamingSilenceWatchdog final {
public:
    using Clock = std::chrono::steady_clock;
    static constexpr auto SilenceLimit = std::chrono::seconds(10);
    static constexpr auto PhoneAudioSilenceLimit = std::chrono::seconds(45);

    void observe_media(Clock::time_point now) noexcept { last_media_at_ = now; }
    void reset() noexcept { last_media_at_.reset(); }
    void arm(Clock::time_point now) noexcept { last_media_at_ = now; }

    [[nodiscard]] bool expired(Clock::time_point now,
        Clock::duration limit = SilenceLimit) const noexcept {
        return last_media_at_ && now >= *last_media_at_ &&
            now - *last_media_at_ >= limit;
    }

    [[nodiscard]] std::chrono::milliseconds silence_duration(
        Clock::time_point now) const noexcept {
        if (!last_media_at_ || now < *last_media_at_) return {};
        return std::chrono::duration_cast<std::chrono::milliseconds>(
            now - *last_media_at_);
    }

private:
    std::optional<Clock::time_point> last_media_at_;
};

// A video-stream reconnect remains in flight until the source produces a
// video frame again. This blocks a tight retry loop but permits a later
// independent stream stall to recover within the same capture session.
class FastStreamReconnectGate final {
public:
    [[nodiscard]] bool request_for_silence(std::chrono::milliseconds video,
        std::chrono::milliseconds media, bool native_idle = false) noexcept {
        // Give video-only stalls a longer grace period, but do not let live
        // audio keep a frozen video stream from recovering indefinitely.
        constexpr auto media_limit = std::chrono::milliseconds(2500);
        constexpr auto video_limit = std::chrono::seconds(5);
        return ((!native_idle && video >= video_limit) ||
            (video >= media_limit && media >= media_limit)) && request();
    }

    [[nodiscard]] bool request() noexcept {
        if (awaiting_video_frame_) return false;
        awaiting_video_frame_ = true;
        ++attempt_count_;
        return true;
    }

    [[nodiscard]] bool observe_video_frame() noexcept {
        if (!awaiting_video_frame_) return false;
        awaiting_video_frame_ = false;
        return true;
    }

    [[nodiscard]] std::uint32_t attempt_count() const noexcept {
        return attempt_count_;
    }

private:
    bool awaiting_video_frame_{};
    std::uint32_t attempt_count_{};
};

class ProtectedVideoDetector final {
public:
    using Clock = std::chrono::steady_clock;
    static constexpr auto HoldLimit = std::chrono::seconds(8);
    static constexpr std::uint32_t ClearSamples = 2;
    static constexpr std::uint32_t WarmupSamples = 3;
    static constexpr std::uint32_t MinimumBlackSamples = 24;

    void observe(bool nearly_black, Clock::time_point now) noexcept {
        if (!nearly_black) {
            black_since_.reset();
            black_samples_ = 0;
            ordinary_samples_ = std::min(WarmupSamples,
                ordinary_samples_ + 1);
            if (detected_ && ++clear_samples_ >= ClearSamples) {
                detected_ = false;
                clear_samples_ = 0;
            }
            return;
        }
        clear_samples_ = 0;
        if (ordinary_samples_ < WarmupSamples) return;
        if (!black_since_) black_since_ = now;
        ++black_samples_;
        if (black_samples_ >= MinimumBlackSamples && now >= *black_since_ &&
            now - *black_since_ >= HoldLimit)
            detected_ = true;
    }

    [[nodiscard]] bool detected() const noexcept { return detected_; }

private:
    std::optional<Clock::time_point> black_since_;
    bool detected_{};
    std::uint32_t clear_samples_{};
    std::uint32_t ordinary_samples_{};
    std::uint32_t black_samples_{};
};

enum class VideoQueueAction {
    Enqueue,
    DropIncoming,
    ClearAndDrop,
    ReplaceWithKeyframe,
    KeepQueuedKeyframe,
};

// A QuickTime buffer can carry several pictures. Queue recovery starts at
// the random access picture, including when earlier pictures share its buffer.
[[nodiscard]] std::optional<std::uint32_t> first_video_random_access_sample(
    const coremedia::SampleBuffer& sample,
    const std::optional<coremedia::FormatDescription>& format) noexcept;

// Compressed pictures can be dropped during queue recovery, but the next
// IDR may depend on an SPS or PPS carried by one of those pictures.
class VideoRecoveryParameters final {
public:
    void remember(const coremedia::SampleBuffer& sample,
        const std::optional<coremedia::FormatDescription>& format,
        std::span<const std::uint8_t> earlier_parameters = {});
    [[nodiscard]] std::vector<std::uint8_t> take_for(
        const std::optional<coremedia::FormatDescription>& format);
    void reset() noexcept;

private:
    std::optional<coremedia::FormatDescription> format_;
    std::vector<std::uint8_t> bytes_;
};

struct VideoQueueAdmission {
    VideoQueueAction action{VideoQueueAction::Enqueue};
    std::uint64_t dropped_samples{};
    std::uint64_t dropped_bytes{};
    bool entered_recovery{};
};

struct VideoQueueKeyframe {
    std::size_t preceding_samples{};
    std::size_t preceding_bytes{};
};

class VideoQueueBudget final {
public:
    static constexpr std::size_t MaxPendingSamples = 12;
    static constexpr std::size_t MaxAirplayPendingSamples = 18;
    static constexpr auto MaxAirplayReserveAge = std::chrono::milliseconds(300);
    static constexpr std::size_t MaxPendingBytes = 64U * 1024U * 1024U;

    [[nodiscard]] bool has_capacity(std::size_t pending_samples,
        std::size_t pending_bytes, std::size_t incoming_bytes) const noexcept;
    [[nodiscard]] VideoQueueAdmission admit(std::size_t pending_samples,
        std::size_t pending_bytes, std::size_t incoming_bytes,
        bool keyframe, std::optional<VideoQueueKeyframe> queued_keyframe = std::nullopt,
        bool drain_on_overflow = false,
        std::chrono::steady_clock::duration oldest_age = std::chrono::steady_clock::duration::max()) noexcept;
    [[nodiscard]] bool awaiting_keyframe() const noexcept;
    void reset() noexcept;

private:
    bool awaiting_keyframe_{};
    std::uint64_t dropped_samples_{};
    std::uint64_t dropped_bytes_{};
};

} // namespace detail

struct UsbDisplayConfiguration {
    quicktime::SessionOptions session_options;
    bool adaptive_reconfiguration{};
};

[[nodiscard]] UsbDisplayConfiguration make_usb_display_configuration(
    UsbProjectionMode mode, std::uint32_t native_width, std::uint32_t native_height,
    std::uint32_t requested_width = 0, std::uint32_t requested_height = 0,
    bool native_airplay_available = false, bool tablet = false,
    std::optional<detail::VideoDimensions> diagnostic_display = std::nullopt) noexcept;

class CaptureSession final : public ICaptureSession {
public:
    explicit CaptureSession(std::string serial, bool play_audio = true);
    CaptureSession(std::string serial, CapturePreferences preferences,
        std::wstring product_type = {});
    ~CaptureSession() override;
    CaptureSession(const CaptureSession&) = delete;
    CaptureSession& operator=(const CaptureSession&) = delete;

    void start(bool use_usbdk);
    void stop() noexcept override;
    [[nodiscard]] Snapshot snapshot() const override;
    [[nodiscard]] std::int64_t latest_frame_timestamp() const override;
    [[nodiscard]] std::shared_ptr<const media::DecodedFrame> latest_frame() const override;
    [[nodiscard]] std::shared_ptr<const media::DecodedFrame> next_render_frame() override;
    [[nodiscard]] std::shared_ptr<const AudioPacket> next_audio_packet(
        std::uint64_t after_sequence) const override;
    void set_audio_enabled(bool enabled) noexcept override;
    void set_audio_volume(float volume) noexcept override;
    void set_audio_playback_preferences(std::uint32_t buffer, bool sync) override;
    void set_device_audio_route(bool enabled) noexcept;
    void set_target_fps(std::uint32_t target_fps) noexcept override;
    [[nodiscard]] std::uint32_t target_fps() const noexcept override;
    void set_decoder_preference(media::DecoderPreference preference) noexcept override;
    [[nodiscard]] DecoderSwitchStatus decoder_switch_status() const noexcept override;
    void request_display_orientation(bool landscape) noexcept override;

private:
    enum class UsbBackend { LibUsb1, UsbDk, LibUsb0 };
    std::string serial_;
    CapturePreferences preferences_;
    std::wstring product_type_;
    std::atomic_uint64_t native_portrait_size_{
        detail::pack_video_dimensions(1206, 2622)};
    mutable std::mutex mutex_;
    Snapshot snapshot_;
    detail::UsbOrientationWarningState orientation_warning_;
    std::shared_ptr<const media::DecodedFrame> latest_frame_;
    PreviewAudioSync preview_audio_sync_;
    std::jthread worker_;
    mutable std::mutex active_usb_mutex_;
    std::function<void()> active_usb_cancel_;
    UsbBackend usb_backend_{UsbBackend::LibUsb1};
    // The explicit start preflight already opened and identified this device.
    // Reuse that descriptor in the worker so startup does not immediately
    // enumerate and open every Apple device a second time.
    std::unique_ptr<transport::AppleUsbDevice> preflight_device_;
    // A process-wide binary semaphore is acquired by start() and released by
    // the worker after the first media sample or on every failure path. The
    // flag makes the cross-thread release idempotent.
    std::atomic_bool usb_transition_gate_held_{};
    std::atomic_uint32_t target_fps_{60};
    std::atomic_bool play_audio_{true};
    std::atomic<float> audio_volume_{1.0F};
    std::atomic_bool device_audio_route_{};
    std::atomic_bool sync_audio_preview_{};
    std::uint32_t audio_buffer_{};
    // Sustained black decoded video is the observable signature we can expose
    // for iOS protected-content capture restrictions. Audio may be absent too;
    // keep the capture session alive and let the UI explain the limitation.
    std::atomic_bool protected_video_detected_{};
    detail::DecoderSwitchCoordinator decoder_switch_;
    std::atomic_uint64_t native_probe_size_{};
    mutable std::mutex audio_mutex_;
    std::unique_ptr<audio::WasapiRenderer> audio_renderer_;
    std::deque<std::shared_ptr<const AudioPacket>> audio_output_queue_;
    std::uint64_t audio_output_sequence_{};

    // Result of the run() opening setup block. Carries the native display
    // size and device fingerprint back to the caller so the worker can reuse
    // them without re-running the side effects (atomic store + log write).
    struct RunOpenState {
        std::uint32_t native_width{};
        std::uint32_t native_height{};
        bool native_model_known{};
        std::string device_fp;
    };

    // Publishes native_portrait_size_ and writes the capture_run begin log.
    // Extracted from run() to lower its cyclomatic complexity; behavior is
    // unchanged. Returns the native panel size and the device fingerprint.
    [[nodiscard]] RunOpenState prepare_run_open_log() noexcept;

    void run(std::stop_token stop_token) noexcept;
    void acquire_usb_transition_gate() noexcept;
    void release_usb_transition_gate() noexcept;
    void set_state(State state, std::wstring message);
    void set_failure(FailureKind kind, FailureStage stage,
        std::int32_t error_code, std::wstring message);
    void set_stopped_warning(FailureKind kind, FailureStage stage,
        std::int32_t error_code, std::wstring message);
    void stop_audio_renderer() noexcept;
};

} // namespace iPhoneMirror::capture
