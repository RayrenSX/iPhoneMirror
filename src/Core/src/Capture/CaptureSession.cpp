#include "Capture/CaptureSession.h"
#include "Capture/BundledDecoderCadence.h"
#include "Capture/BundledDecoderLoad.h"
#include "Capture/UsbOrientationMonitor.h"
#include "Device/AppleUsbDiscovery.h"
#include "Capture/UsbConfigurationRestorePolicy.h"
#include "Capture/UsbDisplaySize.h"

#include "Transport/UsbMuxClient.h"

#include "Media/MediaFoundationDecoder.h"
#include "Media/BundledH264Decoder.h"
#include "Media/H264.h"
#include "Media/ScreenContentGeometry.h"
#include "Audio/WasapiRenderer.h"
#include "Logging.h"
#include "Protocol/QuickTimePacket.h"
#include "Transport/LibUsb0Transport.h"
#include "Transport/QtUsbTransport.h"

#include <Windows.h>
#include <cfgmgr32.h>

#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <deque>
#include <exception>
#include <format>
#include <functional>
#include <limits>
#include <memory>
#include <semaphore>
#include <thread>
#include <optional>
#include <utility>
#include <vector>

namespace iPhoneMirror::capture {
namespace {

std::binary_semaphore usb_transition_gate{1};
// Guards the try_begin/end_usb_device_discovery pairing so end() never
// releases a binary_semaphore that was never acquired (undefined behavior).
std::atomic<bool> usb_discovery_held{false};
// The legacy libusb0/AppleUsbFilter stack performs configuration changes as
// asynchronous PnP transactions. A per-session transition gate cannot
// protect the driver when two CaptureSession instances tear down close
// together, so serialize only the restore phase process-wide. Streaming bulk
// transfers remain concurrent; the lease is held from the active-handle 0x52
// request through descriptor observation and any bounded fallback.
std::counting_semaphore<1> libusb0_restore_gate{1};
std::mutex active_usb_backend_mutex;
std::array<std::uint32_t, 3> active_usb_backend_counts{};
constexpr char LibUsb0WriteTimeoutDiagnostic[] = "QuickTime bulk write: libusb0 error -116";

std::optional<std::size_t> preferred_active_usb_backend() noexcept {
    try {
        std::scoped_lock lock(active_usb_backend_mutex);
        std::optional<std::size_t> selected;
        for (std::size_t index{}; index < active_usb_backend_counts.size(); ++index) {
            if (active_usb_backend_counts[index] == 0) continue;
            if (!selected || active_usb_backend_counts[index] >
                    active_usb_backend_counts[*selected]) selected = index;
        }
        return selected;
    } catch (...) {
        return std::nullopt;
    }
}

void retain_active_usb_backend(std::size_t backend) noexcept {
    if (backend >= active_usb_backend_counts.size()) return;
    try {
        std::scoped_lock lock(active_usb_backend_mutex);
        ++active_usb_backend_counts[backend];
    } catch (...) {}
}

void release_active_usb_backend(std::size_t backend) noexcept {
    if (backend >= active_usb_backend_counts.size()) return;
    try {
        std::scoped_lock lock(active_usb_backend_mutex);
        if (active_usb_backend_counts[backend] != 0)
            --active_usb_backend_counts[backend];
    } catch (...) {}
}

class DeferredCleanup final {
public:
    DeferredCleanup() = default;
    explicit DeferredCleanup(std::function<void()> cleanup)
        : cleanup_(std::move(cleanup)) {}
    ~DeferredCleanup() { run_now(); }
    DeferredCleanup(const DeferredCleanup&) = delete;
    DeferredCleanup& operator=(const DeferredCleanup&) = delete;

    void arm(std::function<void()> cleanup) {
        cleanup_ = std::move(cleanup);
    }

    void disarm() noexcept { cleanup_ = {}; }

    void run_now() noexcept {
        auto cleanup = std::move(cleanup_);
        cleanup_ = {};
        if (!cleanup) return;
        try { cleanup(); } catch (...) {}
    }

private:
    std::function<void()> cleanup_;
};

class LibUsb0RestoreLease final {
public:
    LibUsb0RestoreLease() = default;
    ~LibUsb0RestoreLease() { release(); }
    LibUsb0RestoreLease(const LibUsb0RestoreLease&) = delete;
    LibUsb0RestoreLease& operator=(const LibUsb0RestoreLease&) = delete;

    [[nodiscard]] bool acquire(std::string_view device_fp) noexcept {
        if (held_) return true;
        // Do not retry a timed-out acquisition from a second cleanup path. A
        // second wait would make application shutdown unbounded and could
        // overlap the previous owner's late PnP transition.
        if (attempted_) return false;
        attempted_ = true;
        device_fp_ = device_fp;
        logging::write(std::format(
            "usb_restore_gate acquire_begin device_fp={} timeout_ms=15000",
            device_fp));
        try {
            held_ = libusb0_restore_gate.try_acquire_for(
                std::chrono::seconds(15));
        } catch (...) {
            held_ = false;
        }
        if (held_) {
            logging::write(std::format(
                "usb_restore_gate acquired=true device_fp={}", device_fp));
        } else {
            logging::write(logging::Level::Warning, "usb_restore_gate",
                std::format(
                    "usb_restore_gate timeout device_fp={} action=skip_restore_controls",
                    device_fp));
        }
        return held_;
    }

    void release() noexcept {
        if (!held_) return;
        held_ = false;
        try { libusb0_restore_gate.release(); } catch (...) {}
        logging::write(std::format(
            "usb_restore_gate released device_fp={}", device_fp_));
    }

    [[nodiscard]] bool held() const noexcept { return held_; }

private:
    bool attempted_{};
    bool held_{};
    std::string_view device_fp_;
};

bool same_video_decoder_configuration(const coremedia::FormatDescription& left,
    const coremedia::FormatDescription& right) noexcept {
    const auto& left_color = left.color;
    const auto& right_color = right.color;
    return left.width == right.width && left.height == right.height &&
        left.video_codec() == right.video_codec() &&
        left.nalu_length_size == right.nalu_length_size &&
        left.chroma_format == right.chroma_format &&
        left.bit_depth_luma == right.bit_depth_luma &&
        left.bit_depth_chroma == right.bit_depth_chroma &&
        left.decoder_configuration_record == right.decoder_configuration_record &&
        left.video_parameter_sets == right.video_parameter_sets &&
        left.sequence_parameter_sets == right.sequence_parameter_sets &&
        left.picture_parameter_sets == right.picture_parameter_sets &&
        left_color.primaries == right_color.primaries &&
        left_color.transfer == right_color.transfer &&
        left_color.matrix == right_color.matrix &&
        left_color.range == right_color.range &&
        left_color.hdr.max_content_light_level ==
            right_color.hdr.max_content_light_level &&
        left_color.hdr.max_frame_average_light_level ==
            right_color.hdr.max_frame_average_light_level &&
        left_color.hdr.max_mastering_luminance ==
            right_color.hdr.max_mastering_luminance &&
        left_color.hdr.min_mastering_luminance ==
            right_color.hdr.min_mastering_luminance;
}

DecoderRuntimeMode decoder_runtime_mode(media::DecoderAcceleration acceleration) noexcept {
    switch (acceleration) {
    case media::DecoderAcceleration::Hardware:
        return DecoderRuntimeMode::Hardware;
    case media::DecoderAcceleration::Software:
        return DecoderRuntimeMode::Software;
    default:
        return DecoderRuntimeMode::Unknown;
    }
}

std::wstring widen(std::string_view utf8) {
    if (utf8.empty()) return {};
    const int length = MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), nullptr, 0);
    if (length <= 0) return L"未知错误";
    std::wstring result(static_cast<std::size_t>(length), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), result.data(), length);
    return result;
}

std::optional<transport::AppleUsbDevice> find_device(
    const transport::QtUsbContext& context,
    const transport::AppleUsbIdentity& identity,
    bool require_quicktime = false) {
    return context.find_apple_device(identity, require_quicktime);
}

std::uint16_t mux_product_id_for(std::string_view serial) noexcept {
    if (serial.empty()) return 0;
    for (const auto port : {std::uint16_t{27015}, std::uint16_t{37015}}) {
        if (!transport::Socket::probe_loopback(port)) continue;
        try {
            transport::UsbMuxClient mux(port);
            for (const auto& device : mux.list_devices()) {
                if (!transport::apple_usb_serial_equal(device.serial, serial) ||
                    device.product_id == 0 || device.product_id > 0xffffU)
                    continue;
                return static_cast<std::uint16_t>(device.product_id);
            }
        } catch (...) {
        }
    }
    return 0;
}

std::optional<bool> usbmux_presence(std::string_view serial) noexcept {
    if (serial.empty()) return std::nullopt;
    bool responded{};
    bool failed{};
    for (const auto port : {std::uint16_t{27015}, std::uint16_t{37015}}) {
        if (!transport::Socket::probe_loopback(port)) continue;
        try {
            transport::UsbMuxClient mux(port);
            if (transport::UsbMuxClient::contains_usb_device(mux.list_devices(), serial))
                return true;
            responded = true;
        } catch (...) {
            failed = true;
        }
    }
    if (!responded || failed) return std::nullopt;
    return false;
}

bool usbmux_contains_serial(std::string_view serial) noexcept {
    return usbmux_presence(serial).value_or(false);
}

transport::AppleUsbIdentity requested_usb_identity(std::string_view serial) {
    transport::AppleUsbIdentity identity;
    identity.serial = serial;
    identity.original_product_id = mux_product_id_for(serial);
    return identity;
}

class CaptureConnection {
public:
    virtual ~CaptureConnection() = default;
    virtual std::size_t read(std::span<std::uint8_t> destination, unsigned timeout_ms) = 0;
    virtual void write(std::span<const std::uint8_t> source, unsigned timeout_ms) = 0;
    virtual void clear_halt() = 0;
    virtual void recover_handshake() = 0;
    [[nodiscard]] virtual bool request_normal_configuration() = 0;
    virtual void cancel_pending_io() noexcept = 0;
    virtual void clear_io_cancellation() noexcept = 0;
    virtual void close() noexcept = 0;
};

template <typename Connection>
class CaptureConnectionAdapter final : public CaptureConnection {
public:
    explicit CaptureConnectionAdapter(Connection connection) : connection_(std::move(connection)) {}
    ~CaptureConnectionAdapter() override { connection_.close(); }
    std::size_t read(std::span<std::uint8_t> destination, unsigned timeout_ms) override {
        return connection_.read(destination, timeout_ms);
    }
    void write(std::span<const std::uint8_t> source, unsigned timeout_ms) override {
        connection_.write(source, timeout_ms);
    }
    void clear_halt() override { connection_.clear_halt(); }
    void recover_handshake() override { connection_.recover_handshake(); }
    bool request_normal_configuration() override {
        return connection_.request_normal_configuration();
    }
    void cancel_pending_io() noexcept override { connection_.cancel_pending_io(); }
    void clear_io_cancellation() noexcept override {
        connection_.clear_io_cancellation();
    }
    void close() noexcept override { connection_.close(); }
private:
    Connection connection_;
};

struct UsbConfigurationRestoreResult {
    bool normal_observed{};
    bool disable_requested{};
};

template <typename Observe, typename Disable>
UsbConfigurationRestoreResult restore_usb_configuration(
    std::string_view backend, Observe&& observe,
    Disable&& disable, bool primary_request_sent = false) noexcept {
    detail::UsbConfigurationRestorePolicy policy(primary_request_sent);
    // Windows tears down the temporary QuickTime composite node and starts
    // the Apple parent in separate PnP transactions. On the affected
    // libusb0/Apple filter stack this bounded state transition can take several
    // seconds; keep observing the descriptor/PnP evidence without issuing
    // another configuration request.
    constexpr auto RestoreObservationWindow = std::chrono::seconds(12);
    auto deadline = std::chrono::steady_clock::now() + RestoreObservationWindow;
    while (std::chrono::steady_clock::now() < deadline) {
        auto observation = detail::UsbConfigurationObservation::Missing;
        try { observation = observe(); } catch (...) {}

        const auto action = policy.observe(observation);
        if (action == detail::UsbConfigurationRestoreAction::Complete) {
            logging::write(std::format(
                "usb_configuration_restore backend={} result=normal disable_requested={}",
                backend, policy.disable_requested()));
            return {
                .normal_observed = true,
                .disable_requested = policy.disable_requested(),
            };
        }
        if (action == detail::UsbConfigurationRestoreAction::DisableQuickTime) {
            // 0x52 disconnects the device and can surface as I/O/NO_DEVICE even
            // when iOS accepted it. Mark it attempted before entering the
            // transport so no error path can send the request a second time.
            logging::write(std::format(
                "usb_configuration_restore backend={} action=disable_requested", backend));
            try { disable(); }
            catch (const std::exception& error) {
                logging::write(logging::Level::Warning, "usb",
                    std::format("usb_configuration_restore backend={} action=disable_failed error={}",
                        backend, error.what()));
            } catch (...) {
                logging::write(logging::Level::Warning, "usb",
                    std::format("usb_configuration_restore backend={} action=disable_failed error=unknown",
                        backend));
            }
            // The helper itself waits for removal/rearrival (up to 18s).
            // Give the newly arrived management/WPD children their complete
            // observation window after it returns, including an uncertain exit.
            deadline = std::chrono::steady_clock::now() + RestoreObservationWindow;
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(200));
    }
    logging::write(std::format(
        "usb_configuration_restore backend={} result=timeout disable_requested={}",
        backend, policy.disable_requested()));
    return {
        .normal_observed = false,
        .disable_requested = policy.disable_requested(),
    };
}

UsbConfigurationRestoreResult restore_libusb0_configuration(
    const transport::AppleUsbIdentity& identity,
    bool primary_request_sent = false) noexcept {
    bool restore_request_sent = primary_request_sent;
    const auto filter_safety =
        device::inspect_apple_usb_filter_stack(identity.serial);
    // The exact-device helper now owns the old handle until removal/arrival is
    // complete, including on the known libusb0 + Apple filter stack. Keep an
    // indeterminate stack observation-only, but allow the guarded one-shot
    // restore for a positively identified safe or known-unsafe stack.
    const bool fallback_allowed =
        filter_safety.safety != device::AppleUsbFilterSafety::Indeterminate;
    if (filter_safety.safety == device::AppleUsbFilterSafety::Unsafe) {
        logging::write(logging::Level::Warning, "usb_safety",
            std::format(
                "usb_configuration_restore backend=libusb0 fallback=guarded_exact_pnp diagnostic={}",
                filter_safety.diagnostic));
    } else if (!fallback_allowed) {
        logging::write(logging::Level::Warning, "usb_safety",
            std::format(
                "usb_configuration_restore backend=libusb0 fallback=disabled diagnostic={}",
                filter_safety.diagnostic));
    }
    auto result = restore_usb_configuration("libusb0",
        [&, previous_state = std::optional<unsigned>{}, stable_normal = 0U,
            stable_quicktime_residual = 0U,
            automatic_restore_deadline = std::chrono::steady_clock::now() +
                std::chrono::seconds(3)]() mutable {
        // USBMux is the exact, open-free authority for normal configuration.
        // Do not enumerate or reopen libusb0 while AppleUsbFilter is processing
        // the disconnecting control request.
        const bool mux_present = usbmux_contains_serial(identity.serial);
        const auto pnp =
            device::inspect_apple_normal_usb_stack(identity.serial);
        const bool pnp_normal =
            device::is_complete_apple_normal_usb_stack(pnp);
        const bool parent_present = pnp.parent_started;
        const bool normal = mux_present && pnp_normal && parent_present;
        stable_normal = normal ? stable_normal + 1U : 0U;
        // The QuickTime parent is started but has no normal management child
        // or exact USBMux row. A missing parent is only an in-flight PnP
        // transition and must never authorize a control open.
        bool quicktime_residual = detail::is_libusb0_quicktime_pnp_state(
            mux_present, pnp_normal, parent_present, true);
        if (fallback_allowed && !restore_request_sent && parent_present &&
            pnp_normal && !mux_present && std::chrono::steady_clock::now() >= automatic_restore_deadline) {
            const auto active = device::inspect_apple_usb_configuration(identity.serial);
            quicktime_residual = detail::has_residual_quicktime_configuration(
                parent_present, mux_present, active.value_or(0), identity.expected_quicktime_configuration);
        }
        stable_quicktime_residual = quicktime_residual
            ? stable_quicktime_residual + 1U : 0U;
        auto observation = detail::stabilize_normal_configuration_observation(
            normal, stable_normal);
        // Closing the claimed stream handle can complete iOS's transition back
        // to the management configuration without another vendor request. Give
        // that observed transition a bounded grace period. Only if it fails to
        // stabilize do we authorize one separate-control fallback request.
        if (fallback_allowed && !restore_request_sent &&
            stable_quicktime_residual >= 2 &&
            std::chrono::steady_clock::now() >= automatic_restore_deadline)
            observation = detail::UsbConfigurationObservation::QuickTime;
        const unsigned state = (mux_present ? 1U : 0U) |
            (parent_present ? 2U : 0U) |
            (pnp.media_interface_started ? 4U : 0U) |
            (pnp.management_interface_started ? 8U : 0U) |
            (restore_request_sent ? 16U : 0U);
        if (!previous_state || *previous_state != state || stable_normal == 2 ||
            stable_quicktime_residual == 2) {
            logging::write(std::format(
                "usb_configuration_restore backend=libusb0 observation={} usbmux_exact_present={} pnp_normal_stack={} parent_present={} mi00_media_started={} mi01_management_started={} request_sent={} stable_normal={} stable_quicktime_residual={}",
                observation == detail::UsbConfigurationObservation::VerifiedNormal
                    ? "verified_normal" :
                observation == detail::UsbConfigurationObservation::QuickTime
                    ? "fallback_validation_ready" : normal ? "normal_pending" : "missing",
                mux_present, pnp_normal, parent_present,
                pnp.media_interface_started,
                pnp.management_interface_started, restore_request_sent,
                stable_normal, stable_quicktime_residual));
            previous_state = state;
        }
        return observation;
    }, [&] {
        restore_request_sent = true;
        (void)transport::LibUsb0Connection::disable_quicktime_configuration(identity);
    }, primary_request_sent);
    result.disable_requested = restore_request_sent;
    const auto configuration = result.normal_observed ? std::optional<std::uint8_t>{} :
        device::inspect_apple_usb_configuration(identity.serial);
    const auto reconnect_pnp = device::inspect_apple_normal_usb_stack(identity.serial);
    const auto present = usbmux_presence(identity.serial);
    if (present && detail::should_reconnect_normal_usb_device(result.normal_observed,
            configuration.has_value(), configuration.value_or(0),
            reconnect_pnp.parent_started && reconnect_pnp.management_interface_started,
            *present)) {
        logging::write("usb_configuration_restore backend=libusb0 action=reconnect_exact_normal_port");
        for (unsigned attempt = 1; attempt <= 2; ++attempt) {
            bool accepted{};
            try { accepted = transport::LibUsb0Connection::reconnect_normal_device(identity); }
            catch (const std::exception& error) {
                logging::write(logging::Level::Warning, "usb_reconnect", error.what());
            } catch (...) {}
            if (!accepted) break;
            // An accepted cycle is not a recovered Apple management channel.
            // Require the exact USBMux row and complete normal PnP stack again.
            unsigned stable{};
            const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(12);
            while (std::chrono::steady_clock::now() < deadline) {
                const bool normal = usbmux_contains_serial(identity.serial) &&
                    device::is_apple_normal_usb_stack_present(identity.serial);
                stable = normal ? stable + 1U : 0U;
                if (stable >= 2) { result.normal_observed = true; break; }
                std::this_thread::sleep_for(std::chrono::milliseconds(200));
            }
            logging::write(std::format("usb_reconnect accepted=true management_restored={} attempt={}",
                result.normal_observed, attempt));
            if (result.normal_observed || attempt != 1) break;

            // The filter may publish the media child later than the parent.
            // Recheck current evidence after the first observation window.
            unsigned absent{};
            bool retry{};
            const auto settle = std::chrono::steady_clock::now() + std::chrono::seconds(5);
            while (std::chrono::steady_clock::now() < settle) {
                std::this_thread::sleep_for(std::chrono::milliseconds(400));
                const auto mux = usbmux_presence(identity.serial);
                const auto stack = device::is_apple_normal_usb_stack_present(identity.serial);
                stable = mux.value_or(false) && stack ? stable + 1U : 0U;
                if (stable >= 2) { result.normal_observed = true; break; }
                absent = mux && !*mux && stack ? absent + 1U : 0U;
                if (absent < 2) continue;
                const auto active = device::inspect_apple_usb_configuration(identity.serial);
                retry = detail::can_retry_normal_usb_reconnect(attempt, stack, active.value_or(0), absent);
                break;
            }
            if (!retry) break;
            logging::write("usb_reconnect action=retry_confirmed_missing_normal_device");
        }
    }
    return result;
}

UsbConfigurationRestoreResult restore_qt_configuration(bool use_usbdk,
    const transport::AppleUsbIdentity& identity,
    bool primary_request_sent = false) noexcept {
    const auto backend = use_usbdk ? std::string_view("usbdk") :
        std::string_view("libusb1");
    unsigned normal_samples{};
    return restore_usb_configuration(backend, [&] {
        const auto previous = std::exchange(normal_samples, 0U);
        transport::QtUsbContext context(use_usbdk);
        const auto device = find_device(context, identity);
        if (!device) return detail::UsbConfigurationObservation::Missing;
        if (device->quicktime_active()) return detail::UsbConfigurationObservation::QuickTime;
        // A stale QuickTime descriptor can outlive the switch back to USBMux.
        // Require the original phone and two live management observations.
        const bool live_mux = device->active_configuration_known && device->mux_configuration &&
            device->active_configuration == device->mux_endpoints.configuration;
        if (live_mux || (!device->quicktime_configuration && usbmux_contains_serial(identity.serial))) {
            normal_samples = previous + 1U;
            return detail::stabilize_normal_configuration_observation(true, normal_samples);
        }
        return detail::UsbConfigurationObservation::Missing;
    }, [&] {
        transport::QtUsbContext context(use_usbdk);
        (void)transport::QtUsbConnection::disable_quicktime_configuration(
            context, identity);
    }, primary_request_sent);
}

std::uint8_t luma_as_8bit(const media::DecodedFrame& frame,
    const std::uint8_t* row, std::uint32_t x) noexcept {
    if (frame.pixel_format == media::PixelFormat::P010) {
        // P010 stores its 10 significant bits in the high bits of each
        // little-endian 16-bit component. The high byte is the correctly
        // scaled 8-bit value needed by these coarse orientation heuristics.
        return row[static_cast<std::size_t>(x) * 2U + 1U];
    }
    return row[x];
}

std::optional<bool> padded_content_orientation(const media::DecodedFrame& frame) {
    if (frame.width < 64 || frame.height < 64 || frame.nv12.empty()) return std::nullopt;
    const auto stride = static_cast<std::size_t>(std::abs(frame.stride));
    const auto row_bytes = static_cast<std::size_t>(frame.width) *
        (frame.pixel_format == media::PixelFormat::P010 ? 2U : 1U);
    if (stride < row_bytes || frame.nv12.size() < stride * frame.height) return std::nullopt;
    std::uint32_t min_x = frame.width, min_y = frame.height, max_x{}, max_y{};
    std::uint64_t active{};
    constexpr std::uint32_t step = 8;
    for (std::uint32_t y = 0; y < frame.height; y += step) {
        const auto* row = frame.nv12.data() + static_cast<std::size_t>(y) * stride;
        for (std::uint32_t x = 0; x < frame.width; x += step) {
            if (luma_as_8bit(frame, row, x) <= 28) continue;
            min_x = std::min(min_x, x); max_x = std::max(max_x, x);
            min_y = std::min(min_y, y); max_y = std::max(max_y, y);
            ++active;
        }
    }
    if (active < 128 || min_x > max_x || min_y > max_y) return std::nullopt;
    const auto content_width = max_x - min_x + step;
    const auto content_height = max_y - min_y + step;
    const double content_aspect = static_cast<double>(content_width) /
        static_cast<double>(std::max<std::uint32_t>(1, content_height));
    // Letterboxed square/near-square media is not evidence that the physical
    // device rotated. Require a clear landscape/portrait bias. 4:3 remains a
    // valid landscape shape, while 1:1 social video stays in portrait.
    constexpr double OrientationAspectThreshold = 1.20;
    if (frame.height > frame.width &&
        content_width > frame.width * 3U / 4U && content_height < frame.height * 2U / 3U &&
        content_aspect >= OrientationAspectThreshold)
        return true;
    if (frame.width > frame.height &&
        content_height > frame.height * 3U / 4U && content_width < frame.width * 2U / 3U &&
        content_aspect <= 1.0 / OrientationAspectThreshold)
        return false;
    return std::nullopt;
}

bool frame_is_nearly_black(const media::DecodedFrame& frame) noexcept {
    if (frame.width < 32 || frame.height < 32 || frame.nv12.empty()) return false;
    const auto stride = static_cast<std::size_t>(std::abs(frame.stride));
    const auto row_bytes = static_cast<std::size_t>(frame.width) *
        (frame.pixel_format == media::PixelFormat::P010 ? 2U : 1U);
    if (stride < row_bytes || frame.nv12.size() < stride * frame.height) return false;
    std::uint64_t samples{}, dark{};
    constexpr std::uint32_t step = 16;
    for (std::uint32_t y = 0; y < frame.height; y += step) {
        const auto* row = frame.nv12.data() + static_cast<std::size_t>(y) * stride;
        for (std::uint32_t x = 0; x < frame.width; x += step) {
            ++samples;
            if (luma_as_8bit(frame, row, x) <= 24) ++dark;
        }
    }
    return samples >= 128 && dark * 100U >= samples * 98U;
}

bool frame_is_protected_black_candidate(
    const media::DecodedFrame& frame) noexcept {
    if (frame.width < 32 || frame.height < 32 || frame.nv12.empty()) return false;
    const auto stride = static_cast<std::size_t>(std::abs(frame.stride));
    const auto component_bytes = frame.pixel_format == media::PixelFormat::P010
        ? 2U : 1U;
    const auto row_bytes = static_cast<std::size_t>(frame.width) * component_bytes;
    const auto chroma_rows = (static_cast<std::size_t>(frame.height) + 1U) / 2U;
    const auto luma_bytes = stride * frame.height;
    if (stride < row_bytes || frame.nv12.size() < luma_bytes + stride * chroma_rows)
        return false;

    std::uint64_t luma_samples{}, dark_luma{}, neutral_chroma{}, chroma_samples{};
    std::uint64_t luma_sum{};
    constexpr std::uint32_t step = 16;
    for (std::uint32_t y = 0; y < frame.height; y += step) {
        const auto* row = frame.nv12.data() + static_cast<std::size_t>(y) * stride;
        for (std::uint32_t x = 0; x < frame.width; x += step) {
            const auto value = luma_as_8bit(frame, row, x);
            ++luma_samples;
            luma_sum += value;
            if (value <= 24) ++dark_luma;
        }
    }
    for (std::uint32_t y = 0; y < frame.height / 2U; y += step) {
        const auto* row = frame.nv12.data() + luma_bytes +
            static_cast<std::size_t>(y) * stride;
        for (std::uint32_t x = 0; x + 1U < frame.width; x += step) {
            const auto u = luma_as_8bit(frame, row, x);
            const auto v = luma_as_8bit(frame, row, x + 1U);
            ++chroma_samples;
            if (u >= 112 && u <= 144 && v >= 112 && v <= 144)
                ++neutral_chroma;
        }
    }
    return luma_samples >= 128 && chroma_samples >= 64 &&
        dark_luma * 1000U >= luma_samples * 995U &&
        luma_sum <= luma_samples * 20U &&
        neutral_chroma * 100U >= chroma_samples * 98U;
}

std::uint32_t video_sample_count(const coremedia::SampleBuffer& sample) noexcept {
    return sample.sample_count > 1 && sample.sample_sizes.size() == sample.sample_count
        ? sample.sample_count : 1U;
}

} // namespace

bool try_begin_usb_device_discovery() noexcept {
    try {
        if (usb_transition_gate.try_acquire()) {
            usb_discovery_held.store(true, std::memory_order_release);
            return true;
        }
        return false;
    } catch (...) {
        return false;
    }
}

void end_usb_device_discovery() noexcept {
    // Only release when a matching acquire succeeded; releasing an unacquired
    // binary_semaphore would be undefined behavior.
    if (usb_discovery_held.exchange(false, std::memory_order_acq_rel))
        usb_transition_gate.release();
}

namespace detail {

bool BundledDecoderLoad::apply(media::MediaFoundationVideoDecoder& decoder, Clock::duration queue_age,
    Clock::time_point now, bool keyframe, bool presenting_backlog) noexcept {
    const bool throughput = observe(queue_age, now, keyframe);
    // A recovery IDR can supersede this entire prefix. Publish the pictures we
    // finish before that happens. Reference reconstruction stays unchanged.
    decoder.set_bundled_h264_output_limited(output_limited() && !presenting_backlog);
    return throughput;
}

std::optional<std::uint32_t> first_video_random_access_sample(const coremedia::SampleBuffer& sample,
    const std::optional<coremedia::FormatDescription>& format) noexcept {
    if (!format || !format->is_video()) return std::nullopt;
    const auto count = video_sample_count(sample);
    std::size_t offset{};
    for (std::uint32_t index{}; index < count; ++index) {
        const auto size = count > 1 ? sample.sample_sizes[index] : sample.sample_data.size();
        if (size > sample.sample_data.size() - offset) return std::nullopt;
        if (media::detail::is_random_access_sample(*format,
                std::span(sample.sample_data).subspan(offset, size))) return index;
        offset += size;
    }
    return std::nullopt;
}

void VideoRecoveryParameters::remember(const coremedia::SampleBuffer& sample,
    const std::optional<coremedia::FormatDescription>& format,
    std::span<const std::uint8_t> earlier_parameters) {
    if (!format || format->video_codec() != coremedia::VideoCodec::H264 || format->chroma_format != 3) {
        reset();
        return;
    }
    if (format_ && !same_video_decoder_configuration(*format_, *format)) reset();
    if (!earlier_parameters.empty())
        h264::append_parameter_sets_avcc(earlier_parameters, format->nalu_length_size, bytes_);

    const auto count = video_sample_count(sample);
    const auto data = std::span(sample.sample_data);
    std::size_t offset{};
    for (std::uint32_t index{}; index < count; ++index) {
        const auto size = count > 1 ? sample.sample_sizes[index] : data.size();
        if (size > data.size() - offset) break;
        h264::append_parameter_sets_avcc(data.subspan(offset, size), format->nalu_length_size, bytes_);
        offset += size;
    }
    if (!bytes_.empty() && !format_) format_ = *format;
}

std::vector<std::uint8_t> VideoRecoveryParameters::take_for(
    const std::optional<coremedia::FormatDescription>& format) {
    if (!format || !format_ || !same_video_decoder_configuration(*format_, *format)) bytes_.clear();
    format_.reset();
    return std::exchange(bytes_, {});
}

void VideoRecoveryParameters::reset() noexcept {
    format_.reset();
    bytes_.clear();
}

void normalize_wired_screen_mirroring_color(
    media::DecodedFrame& frame) noexcept {
    // QuickTime screen mirroring decoders publish SDR samples in full-range
    // NV12, but some MFTs retain a limited-range type-level annotation. Do not
    // expand those already-normalized pixels a second time.
    if (!frame.color.is_hdr()) frame.color.range = coremedia::ColorRange::Full;
}

void VideoWorkerFailure::capture_current() noexcept {
    const auto current = std::current_exception();
    try {
        std::scoped_lock lock(mutex_);
        if (!error_) error_ = current;
    } catch (...) {}
    failed_.store(true, std::memory_order_release);
}

bool VideoWorkerFailure::failed() const noexcept {
    return failed_.load(std::memory_order_acquire);
}

void VideoWorkerFailure::rethrow_if_set() const {
    if (!failed()) return;
    std::exception_ptr error;
    {
        std::scoped_lock lock(mutex_);
        error = error_;
    }
    if (error) {
        try {
            std::rethrow_exception(error);
        } catch (const std::exception&) {
            throw;
        } catch (...) {
            throw std::runtime_error(
                "video decoder worker failed with a non-standard exception");
        }
    }
    throw std::runtime_error("video decoder worker failed");
}

bool VideoQueueBudget::has_capacity(std::size_t pending_samples,
    std::size_t pending_bytes, std::size_t incoming_bytes) const noexcept {
    return !awaiting_keyframe_ && pending_samples < MaxPendingSamples &&
        incoming_bytes <= MaxPendingBytes &&
        pending_bytes <= MaxPendingBytes - incoming_bytes;
}

VideoQueueAdmission VideoQueueBudget::admit(std::size_t pending_samples,
    std::size_t pending_bytes, std::size_t incoming_bytes,
    bool keyframe, std::optional<VideoQueueKeyframe> queued_keyframe, bool drain_on_overflow,
    std::chrono::steady_clock::duration oldest_age) noexcept {
    if (has_capacity(pending_samples, pending_bytes, incoming_bytes)) {
        return {
            .action = VideoQueueAction::Enqueue,
            .dropped_samples = dropped_samples_,
            .dropped_bytes = dropped_bytes_,
        };
    }

    const auto add_dropped = [this](std::size_t samples, std::size_t bytes) noexcept {
        constexpr auto maximum = std::numeric_limits<std::uint64_t>::max();
        dropped_samples_ = samples > maximum - dropped_samples_
            ? maximum : dropped_samples_ + samples;
        dropped_bytes_ = bytes > maximum - dropped_bytes_
            ? maximum : dropped_bytes_ + bytes;
    };
    const bool recoverable_keyframe = keyframe && incoming_bytes <= MaxPendingBytes;
    if (awaiting_keyframe_) {
        if (recoverable_keyframe) {
            awaiting_keyframe_ = false;
            add_dropped(pending_samples, pending_bytes);
            return {
                .action = VideoQueueAction::ReplaceWithKeyframe,
                .dropped_samples = dropped_samples_,
                .dropped_bytes = dropped_bytes_,
            };
        }
        add_dropped(1, incoming_bytes);
        return {
            .action = VideoQueueAction::DropIncoming,
            .dropped_samples = dropped_samples_,
            .dropped_bytes = dropped_bytes_,
        };
    }

    const auto fits_reserve = [&](std::size_t count, std::size_t bytes) {
        return drain_on_overflow && count < MaxAirplayPendingSamples && oldest_age <= MaxAirplayReserveAge &&
            incoming_bytes <= MaxPendingBytes && bytes <= MaxPendingBytes - incoming_bytes;
    };
    // The newest pending IDR and its suffix form a decodable chain. Keep that
    // chain when it leaves room for the new sample instead of waiting for a
    // future IDR. Position zero cannot make room; retries must stay bounded.
    if (!recoverable_keyframe && queued_keyframe && queued_keyframe->preceding_samples > 0 &&
        queued_keyframe->preceding_samples < pending_samples && queued_keyframe->preceding_bytes <= pending_bytes &&
        (has_capacity(pending_samples - queued_keyframe->preceding_samples,
            pending_bytes - queued_keyframe->preceding_bytes, incoming_bytes) ||
            fits_reserve(pending_samples - queued_keyframe->preceding_samples,
                pending_bytes - queued_keyframe->preceding_bytes))) {
        add_dropped(queued_keyframe->preceding_samples, queued_keyframe->preceding_bytes);
        return {
            .action = VideoQueueAction::KeepQueuedKeyframe,
            .dropped_samples = dropped_samples_,
            .dropped_bytes = dropped_bytes_,
        };
    }

    if (recoverable_keyframe) {
        add_dropped(pending_samples, pending_bytes);
        return {
            .action = VideoQueueAction::ReplaceWithKeyframe,
            .dropped_samples = dropped_samples_,
            .dropped_bytes = dropped_bytes_,
        };
    }

    // Breaking a reference chain can cost the remainder of the GOP. Allow
    // a short extension only for a recent, intact AirPlay prefix. The IDR
    // paths above still move immediately to the more recent picture.
    if (fits_reserve(pending_samples, pending_bytes)) {
        return {
            .action = VideoQueueAction::Enqueue,
            .dropped_samples = dropped_samples_,
            .dropped_bytes = dropped_bytes_,
        };
    }
    add_dropped(1, incoming_bytes);
    awaiting_keyframe_ = true;
    // Only the incoming picture and its successors have a missing reference.
    // Present the complete queued prefix while waiting for an IDR. On arrival
    // the IDR supersedes any prefix the worker has not yet consumed.
    if (!drain_on_overflow) add_dropped(pending_samples, pending_bytes);
    return {
        .action = drain_on_overflow ? VideoQueueAction::DropIncoming : VideoQueueAction::ClearAndDrop,
        .dropped_samples = dropped_samples_,
        .dropped_bytes = dropped_bytes_,
        .entered_recovery = true,
    };
}

bool VideoQueueBudget::awaiting_keyframe() const noexcept {
    return awaiting_keyframe_;
}

void VideoQueueBudget::reset() noexcept {
    awaiting_keyframe_ = false;
    dropped_samples_ = 0;
    dropped_bytes_ = 0;
}

} // namespace detail

std::optional<detail::VideoDimensions> detail::parse_usb_diagnostic_display_override(
    std::wstring_view width, std::wstring_view height) noexcept {
    const auto parse = [](std::wstring_view text) -> std::optional<std::uint32_t> {
        if (text.empty()) return std::nullopt;
        std::uint32_t value{};
        for (const auto digit : text) {
            if (digit < L'0' || digit > L'9') return std::nullopt;
            value = value * 10U + static_cast<unsigned>(digit - L'0');
            // Reject before another multiply, including arbitrarily long input.
            if (value > 8192U) return std::nullopt;
        }
        return value >= 16U ? std::optional{value} : std::nullopt;
    };
    const auto parsed_width = parse(width);
    const auto parsed_height = parse(height);
    if (!parsed_width || !parsed_height) return std::nullopt;
    return VideoDimensions{*parsed_width, *parsed_height};
}

std::optional<detail::VideoDimensions> detail::read_usb_diagnostic_display_override() {
    std::array<wchar_t, 16> width{}, height{};
    const auto width_length = GetEnvironmentVariableW(
        L"IPHONEMIRROR_DIAGNOSTIC_USB_DISPLAY_WIDTH", width.data(),
        static_cast<DWORD>(width.size()));
    const auto height_length = GetEnvironmentVariableW(
        L"IPHONEMIRROR_DIAGNOSTIC_USB_DISPLAY_HEIGHT", height.data(),
        static_cast<DWORD>(height.size()));
    if (width_length == 0 && height_length == 0) return std::nullopt;
    std::optional<VideoDimensions> result;
    if (width_length < width.size() && height_length < height.size())
        result = parse_usb_diagnostic_display_override(
            std::wstring_view(width.data(), width_length),
            std::wstring_view(height.data(), height_length));
    if (result)
        logging::write(std::format("usb_projection diagnostic_display_override={}x{} source=process_environment",
            result->width, result->height));
    else
        logging::write("usb_projection diagnostic_display_override=invalid action=ignored reason=paired_decimal_16_8192_required");
    return result;
}

static bool ipad_landscape_canvas(std::wstring_view model, std::uint32_t width, std::uint32_t height) noexcept {
    if (width <= height || height == 0 || (!model.empty() && !model.starts_with(L"iPad"))) return false;

    // Native USB may scale the physical panel and align its edges for the
    // codec. Match ScreenContentGeometry's 1% tolerance, excluding e.g. 16:9
    // video. Never substitute another iPad's aspect for a known model.
    const auto matches = [=](const devices::AppleDisplay& panel) {
        const double expected = static_cast<double>(width) * panel.width / panel.height;
        const double tolerance = expected * 0.01;
        return std::abs(height - expected) <= (model.empty() ? std::min(2.0, tolerance) : tolerance);
    };
    if (const auto* panel = devices::find_apple_display(model)) return matches(*panel);

    // ProductType can be unavailable when restarting capture. Without even
    // a device family, allow only rounding to an even encoder dimension.
    for (const auto& panel : devices::AppleDisplays)
        if (panel.product_type.starts_with(L"iPad") && matches(panel)) return true;
    return false;
}

detail::AppliedVideoOrientation detail::apply_video_input_metadata(
    media::DecodedFrame& frame, const std::optional<VideoInputMetadata>& metadata,
    bool native_airplay, std::chrono::steady_clock::time_point fallback_received_at,
    std::optional<unsigned> last_native_direction,
    std::vector<std::uint8_t>* rotation_scratch, std::wstring_view product_type) {
    const auto* input = metadata && metadata->timestamp == frame.timestamp_100ns
        ? &*metadata : nullptr;
    native_airplay = native_airplay || (input && input->native_airplay);
    const auto rotation = input ? input->rotation_turns : std::nullopt;
    const bool orientation_unavailable = native_airplay && !rotation;
    const auto direction = orientation_unavailable ? last_native_direction : rotation;
    auto pixel_turns = direction;
    // SpringBoard uses portrait as its reference. A landscape iPad canvas
    // has the portrait Dock on the right (#109), so direction 3 is already
    // upright. Correct pixels once, keeping the physical side for artwork.
    if (native_airplay && direction && ipad_landscape_canvas(product_type, frame.width, frame.height))
        pixel_turns = (*direction + 1U) % 4U;
    // On a fresh connection the system observer may still be starting.
    // A verified transform on this exact sample can orient the pixels, but
    // must not become the physical side or be reused for another timestamp.
    if (native_airplay && !direction && input)
        pixel_turns = input->canvas_turns;
    const bool portrait_input = frame.height > frame.width;
    if (pixel_turns && !media::detail::rotate_decoded_frame(frame, *pixel_turns, rotation_scratch))
        return {FrameOrientationResult::InvalidPixels, std::nullopt};
    // Native AirPlay supplies physical SpringBoard orientation. Ordinary
    // QuickTime supplies a canvas transform, which is relative to the portrait
    // artwork only when the input canvas itself is portrait.
    if (native_airplay || portrait_input)
        frame.device_orientation_turns = direction;
    // The compatibility encoder already turns its pixels. Independently
    // observed physical direction only selects the artwork on a matching axis.
    if (input && input->physical_turns && frame.width != frame.height &&
        (*input->physical_turns & 1U) == static_cast<unsigned>(frame.width > frame.height))
        frame.device_orientation_turns = input->physical_turns;
    frame.received_at = input ? input->received_at : fallback_received_at;
    return {orientation_unavailable ? FrameOrientationResult::OrientationUnavailable
        : FrameOrientationResult::Applied, pixel_turns};
}

UsbDisplayConfiguration make_usb_display_configuration(UsbProjectionMode mode,
    std::uint32_t native_width, std::uint32_t native_height,
    std::uint32_t requested_width, std::uint32_t requested_height,
    bool native_airplay_available, [[maybe_unused]] bool tablet,
    std::optional<detail::VideoDimensions> diagnostic_display) noexcept {
    UsbDisplayConfiguration configuration;
    auto& options = configuration.session_options;
    switch (mode) {
    case UsbProjectionMode::Demo:
        options.demo_mode = true;
        options.requested_width = native_width;
        options.requested_height = native_height;
        break;
    case UsbProjectionMode::AirPlay:
        options.demo_mode = false;
        options.requested_width = requested_width != 0 ? requested_width : native_width;
        options.requested_height = requested_height != 0 ? requested_height : native_height;
        options.native_airplay = native_airplay_available;
        if (native_airplay_available) {
            if (requested_width == 0 && requested_height == 0) {
                // The native sink can choose a 3840x2160 timing while the
                // source is landscape. A panel-sized receiver clips that
                // timing and silently selects a lower encoder tier. This
                // envelope permits either axis; the sender retains panel
                // pixels and the decoder never scales the source frame.
                const auto edge = std::max(4096U, std::max(native_width, native_height));
                options.requested_width = options.requested_height = edge;
            } else {
                const auto edge = std::max(options.requested_width, options.requested_height);
                options.requested_width = options.requested_height = edge;
            }
        } else {
            // Match the wireless original-quality policy: permit the long
            // edge on either axis without restarting USB on rotation. Never
            // infer the physical panel from an already downsampled frame.
            const auto edge = std::max(options.requested_width, options.requested_height);
            options.requested_width = options.requested_height = edge;
        }
        // A downsampled first frame is not a panel measurement. In the native
        // presentation path retain the panel/custom request through startup.
        configuration.adaptive_reconfiguration = false;
        break;
    }
    // This bypasses the ordinary symmetric capability policy only for an
    // explicitly requested diagnostic comparison. It is never persisted and
    // must survive the later native-B configuration and fallback unchanged.
    if (mode != UsbProjectionMode::Demo && diagnostic_display &&
        diagnostic_display->width >= 16 && diagnostic_display->width <= 8192 &&
        diagnostic_display->height >= 16 && diagnostic_display->height <= 8192) {
        options.requested_width = diagnostic_display->width;
        options.requested_height = diagnostic_display->height;
        options.request_native_display_size = false;
    }
    return configuration;
}

CaptureSession::CaptureSession(std::string serial, bool play_audio)
    : CaptureSession(std::move(serial), CapturePreferences{.play_audio = play_audio}) {}

CaptureSession::CaptureSession(std::string serial, CapturePreferences preferences,
    std::wstring product_type)
    : serial_(std::move(serial)), preferences_(preferences), product_type_(std::move(product_type)),
      target_fps_(preferences.target_fps),
      play_audio_(preferences.play_audio),
      audio_volume_(std::clamp(preferences.audio_volume, 0.0F, 1.0F)),
      decoder_switch_(preferences.decoder_preference) {}
CaptureSession::~CaptureSession() { stop(); }

void CaptureSession::start(bool use_usbdk) {
    if (worker_.joinable()) throw std::runtime_error("capture session is already running");
    acquire_usb_transition_gate();
    try {
        preflight_device_.reset();
        const auto filter_safety =
            device::inspect_apple_usb_filter_stack(serial_);
        if (filter_safety.safety != device::AppleUsbFilterSafety::Safe) {
            logging::write(logging::Level::Warning, "usb_safety",
                std::format("capture proceeding with conservative USB lifecycle device_fp={} diagnostic={}",
                    logging::fingerprint(serial_), filter_safety.diagnostic));
        }
        // Synchronous preflight keeps the GUI from reporting a false successful start.
        std::string failure =
            "libusb cannot see the selected iPhone; USB backend/driver is not ready";
        std::vector<std::string> backend_diagnostics;
        bool ready{};
        std::unique_ptr<transport::AppleUsbDevice> selected_device;
        const auto requested_identity = requested_usb_identity(serial_);
        const auto backend_name = [](UsbBackend backend) constexpr -> std::string_view {
            return backend == UsbBackend::LibUsb0 ? "libusb0" :
                backend == UsbBackend::UsbDk ? "usbdk" : "libusb1";
        };
        const auto record_backend = [&](UsbBackend backend, std::string detail) {
            backend_diagnostics.push_back(std::format("{}:{}", backend_name(backend), detail));
            // A missing optional backend isn't a failed capture. If all probes
            // fail, startup reports their combined diagnostic separately.
            logging::write(detail.starts_with("exception=") ? logging::Level::Warning : logging::Level::Info,
                "usb", std::format("usb_backend_attempt backend={} {}", backend_name(backend), detail));
        };

        std::vector<UsbBackend> backend_order;
        const auto append_backend = [&](UsbBackend backend) {
            if (std::find(backend_order.begin(), backend_order.end(), backend) ==
                backend_order.end()) backend_order.push_back(backend);
        };
        const auto active_backend = preferred_active_usb_backend();
        const bool unsafe_filter_stack =
            filter_safety.safety != device::AppleUsbFilterSafety::Safe;
        if (unsafe_filter_stack) {
            // AppleUsbFilter has a known WDF handle-lifetime failure when the
            // legacy libusb0 path changes the QuickTime configuration. Prefer
            // the WinUSB/libusb-1 backend (and UsbDk when installed) so this
            // process does not enter that filter unless no safer backend can
            // open the exact device. The libusb0 fallback preserves wired
            // capture on installations that only expose the legacy filter.
            append_backend(use_usbdk ? UsbBackend::UsbDk : UsbBackend::LibUsb1);
            append_backend(use_usbdk ? UsbBackend::LibUsb1 : UsbBackend::UsbDk);
            if (active_backend)
                append_backend(static_cast<UsbBackend>(*active_backend));
            append_backend(UsbBackend::LibUsb0);
            logging::write(std::format(
                "usb_backend_order safety={} preferred=non_libusb0 active_backend={} order=libusb1_or_usbdk_then_fallback",
                filter_safety.safety == device::AppleUsbFilterSafety::Unsafe
                    ? "unsafe" : "indeterminate",
                active_backend ? std::to_string(*active_backend) : "none"));
        } else {
            // Continue on the backend already used by a live session whenever
            // it can see the target. This keeps active-device topology keys in
            // the same namespace and avoids a cross-backend descriptor reopen.
            if (active_backend)
                append_backend(static_cast<UsbBackend>(*active_backend));
            append_backend(UsbBackend::LibUsb0);
            append_backend(use_usbdk ? UsbBackend::UsbDk : UsbBackend::LibUsb1);
            append_backend(use_usbdk ? UsbBackend::LibUsb1 : UsbBackend::UsbDk);
        }

        for (const auto backend : backend_order) {
            record_backend(backend, "begin");
            if (backend == UsbBackend::LibUsb0) {
                if (!transport::libusb0_available()) {
                    record_backend(backend, "unavailable");
                    continue;
                }
                try {
                    const auto device =
                        transport::find_libusb0_device(requested_identity);
                    if (!device) {
                        failure = "libusb0 cannot find the selected iPhone";
                        record_backend(backend, "target_not_found");
                        continue;
                    }
                    if (!device->can_open) {
                        failure = "libusb0 sees the iPhone but cannot open it";
                        record_backend(backend, "target_not_openable");
                        continue;
                    }
                    if (!device->active_configuration_known) {
                        failure = "libusb0 opened the selected iPhone but could not read its active USB configuration; no configuration change was attempted";
                        record_backend(backend, "active_configuration_unreadable");
                        continue;
                    }
                    usb_backend_ = backend;
                    selected_device =
                        std::make_unique<transport::AppleUsbDevice>(*device);
                    ready = true;
                    record_backend(backend, std::format(
                        "selected topology={} active_configuration={} quicktime_descriptor={}",
                        device->topology_id, device->active_configuration,
                        device->quicktime_configuration));
                    break;
                } catch (const std::exception& error) {
                    failure = error.what();
                    record_backend(backend, std::format("exception={}", error.what()));
                } catch (...) {
                    failure = "libusb0 backend raised an unknown exception";
                    record_backend(backend, "exception=unknown");
                }
                continue;
            }

            const bool candidate_uses_usbdk = backend == UsbBackend::UsbDk;
            try {
                transport::QtUsbContext context(candidate_uses_usbdk);
                const auto device = find_device(context, requested_identity);
                if (!device) {
                    failure = std::format("{} cannot find the selected iPhone", backend_name(backend));
                    record_backend(backend, "target_not_found");
                    continue;
                }
                if (!device->can_open) {
                    failure = "libusb sees the iPhone but cannot open it; check the USB filter backend";
                    record_backend(backend, "target_not_openable");
                    continue;
                }
                usb_backend_ = backend;
                selected_device =
                    std::make_unique<transport::AppleUsbDevice>(*device);
                ready = true;
                record_backend(backend, std::format(
                    "selected topology={} quicktime_descriptor={} usbdk={}",
                    device->topology_id, device->quicktime_configuration,
                    candidate_uses_usbdk));
                break;
            } catch (const std::exception& error) {
                failure = error.what();
                record_backend(backend, std::format("exception={}", error.what()));
            } catch (...) {
                failure = std::format("{} backend raised an unknown exception",
                    backend_name(backend));
                record_backend(backend, "exception=unknown");
            }
        }

        if (!ready) {
            std::string attempts;
            for (const auto& diagnostic : backend_diagnostics) {
                if (!attempts.empty()) attempts += "; ";
                attempts += diagnostic;
            }
            throw std::runtime_error(std::format("{}; backend_attempts={}",
                failure, attempts));
        }
        preflight_device_ = std::move(selected_device);
        set_state(State::ActivatingUsb, L"正在激活 QuickTime USB 配置");
        worker_ = std::jthread([this](std::stop_token token) { run(token); });
    } catch (...) {
        release_usb_transition_gate();
        throw;
    }
}

void CaptureSession::acquire_usb_transition_gate() noexcept {
    if (usb_transition_gate_held_.load(std::memory_order_acquire)) return;
    usb_transition_gate.acquire();
    usb_transition_gate_held_.store(true, std::memory_order_release);
}

void CaptureSession::release_usb_transition_gate() noexcept {
    if (usb_transition_gate_held_.exchange(false, std::memory_order_acq_rel))
        usb_transition_gate.release();
}

void CaptureSession::stop() noexcept {
    if (worker_.joinable()) {
        const bool terminal_error_already_published =
            snapshot().state == State::Error;
        // set_state may throw std::bad_alloc while assigning the wide message.
        // stop() is noexcept, so swallow allocation failures here to keep the
        // previous state/message instead of invoking std::terminate.
        if (!terminal_error_already_published)
            try { set_state(State::Stopping, L"正在停止投屏"); } catch (...) {}
        worker_.request_stop();
        // Cancel pending I/O only on transports that implement a safe cancel.
        // The legacy libusb0 transport deliberately treats this callback as a
        // no-op and lets its bounded synchronous transfers return naturally.
        {
            std::scoped_lock lock(active_usb_mutex_);
            if (active_usb_cancel_) active_usb_cancel_();
        }
        worker_.join();
        // A normal stop may race with the bulk read timeout/close path. Keep
        // the terminal state stable for the GUI unless the worker reported a
        // genuine capture error.
        const auto terminal_state = snapshot().state;
        // The worker may have published a Stopped state WITH a USB-restore
        // warning. Reapplying Stopped clears that warning in set_state().
        if (!terminal_error_already_published && terminal_state != State::Error &&
            terminal_state != State::Stopped)
            try { set_state(State::Stopped, L"投屏已停止"); } catch (...) {}
    }
    // Decoded frames are immutable but device-specific. Do not let the native
    // preview or screenshot path expose the previous iPhone after a stop and
    // subsequent selection change.
    {
        std::scoped_lock lock(mutex_);
        latest_frame_.reset();
        preview_audio_sync_.clear();
    }
    release_usb_transition_gate();
}

void CaptureSession::set_audio_enabled(bool enabled) noexcept {
    play_audio_.store(enabled, std::memory_order_relaxed);
    std::scoped_lock lock(audio_mutex_);
    if (audio_renderer_) audio_renderer_->set_enabled(enabled);
    logging::write(std::format("audio playback_enabled={}", enabled));
}

void CaptureSession::set_audio_volume(float volume) noexcept {
    if (!std::isfinite(volume)) return;
    const auto clamped = std::clamp(volume, 0.0F, 1.0F);
    audio_volume_.store(clamped, std::memory_order_relaxed);
    std::scoped_lock lock(audio_mutex_);
    if (audio_renderer_) audio_renderer_->set_volume(clamped);
    logging::write(std::format("audio volume={:.3f}", clamped));
}

void CaptureSession::set_audio_playback_preferences(std::uint32_t buffer, bool sync) {
    {
        std::scoped_lock lock(audio_mutex_);
        audio_buffer_ = buffer;
        if (audio_renderer_) audio_renderer_->set_buffer(static_cast<audio::PlaybackBuffer>(buffer));
    }
    std::scoped_lock lock(mutex_);
    sync_audio_preview_.store(sync, std::memory_order_relaxed);
    if (!sync) preview_audio_sync_.clear();
}

void CaptureSession::set_device_audio_route(bool enabled) noexcept {
    device_audio_route_.store(enabled, std::memory_order_release);
}

void CaptureSession::set_target_fps(std::uint32_t target_fps) noexcept {
    target_fps_.store(target_fps, std::memory_order_relaxed);
    logging::write(std::format("video render_fps_limit={}", target_fps));
}

std::uint32_t CaptureSession::target_fps() const noexcept {
    return target_fps_.load(std::memory_order_relaxed);
}

void CaptureSession::set_decoder_preference(media::DecoderPreference preference) noexcept {
    const auto update = decoder_switch_.request(preference);
    if (!update.changed) return;
    logging::write(std::format(
        "video_worker decoder_switch requested from={} to={} generation={}",
        media::decoder_preference_name(update.previous.preference),
        media::decoder_preference_name(update.current.preference),
        update.current.generation));
}

DecoderSwitchStatus CaptureSession::decoder_switch_status() const noexcept {
    return decoder_switch_.status();
}

void CaptureSession::request_display_orientation(bool landscape) noexcept {
    // Display orientation is negotiated by iOS as part of the active stream.
    // Restarting QuickTime from a preview rotation can terminate mirroring.
    (void)landscape;
}

void CaptureSession::stop_audio_renderer() noexcept {
    std::unique_ptr<audio::WasapiRenderer> renderer;
    {
        std::scoped_lock lock(audio_mutex_);
        renderer = std::move(audio_renderer_);
        audio_output_queue_.clear();
    }
    renderer.reset();
}

Snapshot CaptureSession::snapshot() const {
    std::scoped_lock lock(mutex_);
    auto status = snapshot_;
    if (status.state == State::Streaming && status.message == L"投屏中") {
        if (!latest_frame_) {
            status.message = L"VIDEO_FRAME_PENDING";
            status.width = status.height = 0;
        } else {
            switch (orientation_warning_.notice(std::chrono::steady_clock::now())) {
            case detail::UsbOrientationWarningState::Notice::Banner:
                status.message = L"USB_ORIENTATION_UNAVAILABLE";
                break;
            case detail::UsbOrientationWarningState::Notice::RetryExhausted:
                status.message = L"USB_ORIENTATION_RETRIES_EXHAUSTED";
                break;
            case detail::UsbOrientationWarningState::Notice::None:
                break;
            }
        }
    }
    return status;
}

std::int64_t CaptureSession::latest_frame_timestamp() const {
    std::scoped_lock lock(mutex_);
    return latest_frame_ ? latest_frame_->timestamp_100ns : 0;
}

std::shared_ptr<const media::DecodedFrame> CaptureSession::latest_frame() const {
    std::scoped_lock lock(mutex_);
    return latest_frame_;
}

std::shared_ptr<const media::DecodedFrame> CaptureSession::next_render_frame() {
    std::uint32_t delay{};
    if (sync_audio_preview_.load(std::memory_order_relaxed) &&
        play_audio_.load(std::memory_order_relaxed) && audio_volume_.load(std::memory_order_relaxed) > 0 &&
        !device_audio_route_.load(std::memory_order_acquire)) {
        std::scoped_lock lock(audio_mutex_);
        if (audio_renderer_) delay = audio_renderer_->preview_delay_ms();
    }
    std::scoped_lock lock(mutex_);
    return preview_audio_sync_.select(latest_frame_, delay);
}

std::shared_ptr<const AudioPacket> CaptureSession::next_audio_packet(
    std::uint64_t after_sequence) const {
    std::scoped_lock lock(audio_mutex_);
    const auto found = std::find_if(audio_output_queue_.begin(),
        audio_output_queue_.end(), [after_sequence](const auto& packet) {
            return packet && packet->sequence > after_sequence;
        });
    return found == audio_output_queue_.end() ? nullptr : *found;
}

void CaptureSession::set_state(State state, std::wstring message) {
    std::scoped_lock lock(mutex_);
    if (state != State::Streaming)
        protected_video_detected_.store(false, std::memory_order_release);
    snapshot_.state = state;
    if (state != State::Error) {
        snapshot_.failure_kind = FailureKind::None;
        snapshot_.failure_stage = FailureStage::None;
        snapshot_.error_code = 0;
    }
    snapshot_.message = std::move(message);
}

void CaptureSession::set_failure(FailureKind kind, FailureStage stage,
    std::int32_t error_code, std::wstring message) {
    std::scoped_lock lock(mutex_);
    snapshot_.state = State::Error;
    snapshot_.failure_kind = kind;
    snapshot_.failure_stage = stage;
    snapshot_.error_code = error_code;
    snapshot_.message = std::move(message);
}

void CaptureSession::set_stopped_warning(FailureKind kind, FailureStage stage,
    std::int32_t error_code, std::wstring message) {
    std::scoped_lock lock(mutex_);
    snapshot_.state = State::Stopped;
    snapshot_.failure_kind = kind;
    snapshot_.failure_stage = stage;
    snapshot_.error_code = error_code;
    snapshot_.message = std::move(message);
}

CaptureSession::RunOpenState CaptureSession::prepare_run_open_log() noexcept {
    RunOpenState state;
    const auto native = native_display_size(product_type_);
    state.native_width = native.width;
    state.native_height = native.height;
    state.native_model_known = native.model_known;
    native_portrait_size_.store(
        detail::pack_video_dimensions(native.width, native.height),
        std::memory_order_release);
    std::string product_type_ascii;
    product_type_ascii.reserve(product_type_.size());
    for (const auto ch : product_type_)
        product_type_ascii.push_back(ch <= 0x7f ? static_cast<char>(ch) : '?');
    state.device_fp = logging::fingerprint(serial_);
    // std::format may throw std::bad_alloc; this function is noexcept, so an
    // escaping exception would call std::terminate. Swallow formatting/log
    // failures here so the capture run can proceed without a diagnostic line.
    try {
        logging::write(std::format(
            "capture_run begin device_fp={} backend={} product_type={} usb_display_size={}x{} display_size_source={} render_fps_limit={} audio={} volume={:.3f} decoder_policy={} color_policy={}", state.device_fp,
            usb_backend_ == UsbBackend::LibUsb0 ? "libusb0" :
            usb_backend_ == UsbBackend::UsbDk ? "usbdk" : "libusb1",
            product_type_ascii,
            native.width, native.height,
            native.model_known ? "model" : "fallback",
            target_fps(),
            play_audio_.load(std::memory_order_relaxed),
            audio_volume_.load(std::memory_order_relaxed),
            media::decoder_preference_name(decoder_switch_.requested().preference),
            static_cast<unsigned>(preferences_.color_output_preference)));
    } catch (...) {
    }
    return state;
}

void CaptureSession::run(std::stop_token stop_token) noexcept {
    const auto run_open = prepare_run_open_log();
    const auto device_fp = run_open.device_fp;
    const NativeDisplaySize native{
        run_open.native_width, run_open.native_height, run_open.native_model_known};
    DeferredCleanup transition_release(
        [this] { release_usb_transition_gate(); });
    UsbConfigurationRestoreResult configuration_restore_result;
    bool configuration_restore_attempted{};
    bool active_normal_request_sent{};
    bool libusb0_restore_authorized{};
    std::optional<transport::AppleUsbIdentity> libusb0_restore_identity;
    LibUsb0RestoreLease libusb0_restore_lease;
    bool libusb0_restore_lease_acquired{};
    DeferredCleanup configuration_restore;
    DeferredCleanup active_backend_release;
    auto preflight_device = std::move(preflight_device_);
    // Keep the transport context alive until after the connection has been
    // closed on every exception path. Destruction is reverse declaration
    // order, so the handle must be declared after its owning context.
    std::unique_ptr<transport::QtUsbContext> qt_context;
    std::unique_ptr<CaptureConnection> usb;
    DeferredCleanup active_connection_release([this] {
        std::scoped_lock lock(active_usb_mutex_);
        active_usb_cancel_ = {};
    });
    quicktime::StreamDecoder decoder;
    const bool tablet = product_type_.starts_with(L"iPad");
    // Start with ordinary B options. Enable native presentation only after
    // the read-only system-direction service is ready on the active USB mux.
    constexpr bool native_airplay_available = false;
    const auto diagnostic_display = detail::read_usb_diagnostic_display_override();
    if (diagnostic_display && preferences_.usb_projection_mode == UsbProjectionMode::Demo)
        logging::write("usb_projection diagnostic_display_override=ignored reason=demo_mode");
    const auto display_configuration = make_usb_display_configuration(
        preferences_.usb_projection_mode, native.width, native.height,
        preferences_.usb_requested_width, preferences_.usb_requested_height,
        preferences_.usb_projection_mode == UsbProjectionMode::AirPlay &&
            native_airplay_available, tablet, diagnostic_display);
    auto session_options = display_configuration.session_options;
    const bool adaptive_display = display_configuration.adaptive_reconfiguration;
    // Always negotiate the audio stream. The playback toggle is deliberately
    // local so it can be switched on again without restarting USB/QuickTime.
    session_options.request_audio = true;
    if (preferences_.usb_projection_mode == UsbProjectionMode::AirPlay &&
        preferences_.usb_requested_width != 0 && preferences_.usb_requested_height != 0) {
        logging::write(std::format("advanced_usb_request={}x{}",
            preferences_.usb_requested_width, preferences_.usb_requested_height));
    }
    const char* projection_mode = preferences_.usb_projection_mode == UsbProjectionMode::Demo
        ? "demo" : "airplay";
    logging::write(std::format(
        "usb_projection mode={} valeria={} native_size={} display_size={}x{} adaptive={} stevenote={} h264_444={}",
        projection_mode, session_options.demo_mode,
        session_options.request_native_display_size,
        session_options.requested_width, session_options.requested_height,
        adaptive_display, session_options.native_airplay, session_options.native_airplay));
    quicktime::SessionProtocol protocol(session_options);
    UsbOrientationMonitor orientation_monitor;
    bool audio_initialization_disabled{};
    std::vector<std::uint8_t> read_buffer(1024U * 1024U);
    bool shutdown_done{};
    detail::VideoWorkerFailure video_worker_failure;
    auto failure_stage = FailureStage::UsbActivation;
    auto failure_kind = FailureKind::UsbConnection;
    std::int32_t failure_code{-2101};
    bool peer_session_ended{};

    // Once the QuickTime endpoint is open, every exit path must send the same
    // HPA0/HPD0 shutdown controls used by the working macOS/Aisi clients.
    // This also covers a session that never returned its initial PING.
    const auto shutdown_usb = [&]() noexcept {
        if (!usb || shutdown_done) return;
        shutdown_done = true;
        const bool handshake_started = protocol.state() != quicktime::SessionState::WaitingForPing;
        const auto stop_messages = protocol.stop_messages();
        logging::write(std::format(
            "shutdown_usb device_fp={} handshake_started={} stop_messages={}",
            device_fp, handshake_started, stop_messages.size()));
        try {
            std::size_t stop_messages_written{};
            for (const auto& message : stop_messages) {
                try {
                    usb->write(message, 500);
                    ++stop_messages_written;
                } catch (const std::exception& error) {
                    logging::write(logging::Level::Warning, "shutdown",
                        std::format(
                            "shutdown_usb device_fp={} stop_write_failed index={} error={}",
                            device_fp, stop_messages_written, error.what()));
                    break;
                } catch (...) {
                    logging::write(logging::Level::Warning, "shutdown",
                        std::format(
                            "shutdown_usb device_fp={} stop_write_failed index={} error=unknown",
                            device_fp, stop_messages_written));
                    break;
                }
            }

            std::size_t release_count{};
            std::size_t sync_stop_count{};
            std::size_t decoded_packet_count{};
            std::string drain_result = "timeout";
            const auto release_deadline = std::chrono::steady_clock::now() +
                (peer_session_ended || !handshake_started
                    ? std::chrono::seconds(1)
                    : std::chrono::seconds(6));
            while (release_count < 2 && std::chrono::steady_clock::now() < release_deadline) {
                try {
                    const auto count = usb->read(read_buffer, 250);
                    if (count == 0) continue;
                    for (const auto& packet : decoder.push(std::span(read_buffer).first(count))) {
                        ++decoded_packet_count;
                        // Reply to SYNC STOP before accepting RELS. Dropping
                        // this RPLY leaves the device clock session open.
                        try {
                            const auto event = protocol.process(packet);
                            if (packet.kind == quicktime::PacketKind::Sync &&
                                packet.subtype == quicktime::fourcc('s', 't', 'o', 'p'))
                                ++sync_stop_count;
                            for (const auto& response : event.outbound) {
                                try { usb->write(response, 500); } catch (...) {}
                            }
                        } catch (...) {}
                        if (packet.kind == quicktime::PacketKind::Async &&
                            packet.subtype == quicktime::fourcc('r', 'e', 'l', 's')) {
                            ++release_count;
                        }
                    }
                } catch (const std::exception& error) {
                    drain_result = std::format("io_error:{}", error.what());
                    break;
                } catch (...) {
                    drain_result = "io_error:unknown";
                    break;
                }
            }
            bool final_hpd0_sent{};
            if (release_count >= 2) {
                drain_result = "complete";
                for (const auto& message : protocol.complete_stop_messages()) {
                    try {
                        usb->write(message, 500);
                        final_hpd0_sent = true;
                    } catch (const std::exception& error) {
                        drain_result = std::format("final_hpd0_error:{}", error.what());
                    } catch (...) {
                        drain_result = "final_hpd0_error:unknown";
                    }
                }
            }
            logging::write(std::format(
                "shutdown_usb device_fp={} drain_result={} stop_written={}/{} sync_stop={} releases={}/2 decoded_packets={} final_hpd0_sent={}",
                device_fp, drain_result, stop_messages_written, stop_messages.size(),
                sync_stop_count, release_count, decoded_packet_count,
                final_hpd0_sent));
        } catch (...) {}
        orientation_monitor.stop();
        // AppleUsbFilter is unsafe when the stream handle that owns bulk pipes
        // is also used to disconnect its own PnP node. For libusb0, take the
        // process-wide restore lease and close that claimed stream handle
        // first; the deferred restore then opens one short-lived, unclaimed
        // control handle. libusb-1/UsbDk retain their active-handle path.
        try {
            if (usb_backend_ == UsbBackend::LibUsb0) {
                libusb0_restore_lease_acquired =
                    libusb0_restore_lease.acquire(device_fp);
                logging::write(std::format(
                    "usb_configuration_restore action=close_stream_before_control device_fp={} lease_acquired={}",
                    device_fp, libusb0_restore_lease_acquired));
            } else {
                libusb0_restore_lease_acquired = true;
                const bool acknowledged = usb->request_normal_configuration();
                active_normal_request_sent = true;
                logging::write(std::format(
                    "usb_configuration_restore action=active_handle_requested acknowledged={}",
                    acknowledged));
            }
        } catch (const std::exception& error) {
            // An exception means interface release failed before 0x52, so
            // keep the marker clear and permit one fallback only after close.
            logging::write(logging::Level::Warning, "usb",
                std::format("usb_configuration_restore action=active_handle_not_sent error={}",
                    error.what()));
        } catch (...) {
            logging::write(logging::Level::Warning, "usb",
                "usb_configuration_restore action=active_handle_not_sent error=unknown");
        }
        usb->close();
    };
    const auto prepare_shutdown_usb = [&]() noexcept {
        // Stop and teardown use the same lock so a cancellation cannot be
        // lost between a transfer being submitted and published. Clear the
        // persistent marker only after any concurrent Stop callback returns;
        // a later Stop can still cancel a teardown transfer if the driver
        // stalls while the worker is releasing QuickTime.
        std::scoped_lock lock(active_usb_mutex_);
        if (usb) usb->clear_io_cancellation();
    };
    const auto finalize_configuration_restore = [&](bool publish_failure = true) noexcept {
        if (!configuration_restore_attempted) return true;
        const bool restored = configuration_restore_result.normal_observed;
        logging::write(std::format(
            "usb_configuration_restore finalized device_fp={} normal_observed={} disable_requested={} primary_request_sent={}",
            device_fp, configuration_restore_result.normal_observed,
            configuration_restore_result.disable_requested,
            active_normal_request_sent));
        if (!restored && publish_failure) {
            const auto configuration =
                device::inspect_apple_usb_configuration(serial_);
            const auto pnp = device::inspect_apple_normal_usb_stack(serial_);
            logging::write(logging::Level::Warning, "usb",
                std::format(
                    "usb_restore_unavailable device_fp={} active_configuration_known={} active_configuration={} parent_started={} media_started={} management_started={}",
                    device_fp, configuration.has_value(),
                    configuration ? static_cast<unsigned>(*configuration) : 0U,
                    pnp.parent_started, pnp.media_interface_started,
                    pnp.management_interface_started));
            set_stopped_warning(FailureKind::UsbConnection,
                FailureStage::SessionTeardown,
                -2108,
                L"投屏已停止并释放资源，但尚未确认 Apple USB 通道恢复可用。自动重连可能未获管理员授权或未成功；如手机出现信任提示，请点信任并输入密码。若仍无法识别，请重新插拔数据线后再试");
        }
        return restored;
    };

    try {
        struct PendingVideoSample {
            coremedia::SampleBuffer sample;
            std::optional<coremedia::FormatDescription> format;
            std::chrono::steady_clock::time_point received_at;
            std::optional<std::uint32_t> keyframe_sample_index;
            std::optional<std::uint32_t> recovery_sample_index;
            std::vector<std::uint8_t> recovery_parameter_sets;
            bool native_airplay{};
            std::optional<unsigned> rotation_turns;
            std::optional<unsigned> physical_turns;
            std::uint32_t content_session_generation{};
        };
        std::mutex video_queue_mutex;
        std::condition_variable video_queue_cv;
        std::deque<PendingVideoSample> video_queue;
        std::size_t video_queue_bytes{};
        detail::VideoQueueBudget video_queue_budget;
        detail::VideoRecoveryParameters video_recovery_parameters;
        const auto read_native_portrait_size = [this]() noexcept {
            return detail::unpack_video_dimensions(
                native_portrait_size_.load(std::memory_order_acquire));
        };
        std::atomic<std::int64_t> last_audio_activity_ns{};
        std::atomic_bool fast_stream_reconnect_requested{};
        // A decoder reset or orientation format change stays in the same
        // display session. Only a new protocol/display session revokes the
        // rectangular reference used to validate a later square canvas.
        std::atomic_uint32_t content_session_generation{};
        detail::VideoDimensions active_display_request{};
        // The queue preserves normal H.264 reference order. If it overflows,
        // the producer keeps the most recent decodable chain and any required
        // headers, then marks the IDR where the worker should resume.
        std::jthread video_worker([&](std::stop_token worker_token) noexcept {
            try {
            std::unique_ptr<media::MediaFoundationVideoDecoder> video_decoder;
            std::optional<coremedia::FormatDescription> current_format;
            std::optional<coremedia::FormatDescription> configured_format;
            detail::BundledDecoderCadence bundled_cadence;
            detail::BundledDecoderLoad bundled_load;
            bool using_reduced_bundled_buffer{};
            auto next_bundled_buffer_retry = std::chrono::steady_clock::time_point{};
            const auto initial_decoder_status = decoder_switch_.status();
            auto active_decoder_preference = initial_decoder_status.applied;
            if (preferences_.usb_projection_mode == UsbProjectionMode::Demo) {
                // Prepare the transform on its owning COM thread while USB opens.
                // The codec, SPS and actual dimensions arrive with the first sample.
                try {
                    video_decoder = std::make_unique<media::MediaFoundationVideoDecoder>(active_decoder_preference, true);
                    video_decoder->prepare_h264();
                } catch (const std::exception& error) {
                    video_decoder.reset();
                    logging::write(std::format("video_worker decoder_preparation deferred reason={}", error.what()));
                }
            }
            auto active_decoder_runtime_mode = initial_decoder_status.runtime_mode;
            auto applied_decoder_generation =
                initial_decoder_status.applied_generation;
            auto retry_decoder_generation = applied_decoder_generation;
            auto next_decoder_switch_retry = std::chrono::steady_clock::time_point{};
            std::uint64_t preference_switch_wait_samples{};
            std::uint64_t video_decode_count{};
            std::uint64_t video_output_count{};
            std::uint64_t video_skipped_presentation_count{};
            detail::ProtectedVideoDetector protected_video_detector;
            bool native_probe_published{};
            bool reordered_timing_reported{};
            detail::VideoInputMetadataQueue input_times;
            std::optional<unsigned> reported_rotation;
            std::optional<unsigned> last_native_direction;
            std::vector<std::uint8_t> rotation_scratch;
            std::shared_ptr<media::Nv12FrameBufferPool> bundled_frame_buffers;
            std::optional<unsigned> reported_artwork_rotation;
            std::optional<std::array<std::uint32_t, 11>> reported_geometry;
            std::optional<std::array<std::uint32_t, 8>> reported_active_area;
            media::ScreenContentGeometry screen_content;
            const bool screen_content_enabled = native.model_known &&
                preferences_.usb_projection_mode != UsbProjectionMode::Demo;
            if (screen_content_enabled) screen_content.configure(native.width, native.height);
            std::uint32_t applied_content_session_generation{};
            logging::write(std::format(
                "usb_active_area configured={} panel={}x{} model_known={} demo={}",
                screen_content_enabled, native.width, native.height, native.model_known,
                preferences_.usb_projection_mode == UsbProjectionMode::Demo));
            auto decoder_started = std::chrono::steady_clock::time_point{};
            while (!worker_token.stop_requested()) {
                PendingVideoSample pending;
                bool presenting_backlog{};
                {
                    std::unique_lock lock(video_queue_mutex);
                    video_queue_cv.wait_for(lock, std::chrono::milliseconds(10), [&] {
                        return worker_token.stop_requested() || !video_queue.empty();
                    });
                    if (worker_token.stop_requested()) break;
                    if (video_queue.empty()) continue;
                    // Preserve H.264 reference pictures: dropping an arbitrary
                    // inter frame would make the decoder wait for the next
                    // IDR and is perceived as a much worse freeze. The queue
                    // is normally empty (decode is faster than 60 fps); it
                    // only absorbs the occasional large keyframe spike.
                    pending = std::move(video_queue.front());
                    presenting_backlog = video_queue_budget.awaiting_keyframe() ||
                        video_queue.size() > detail::VideoQueueBudget::MaxPendingSamples;
                    video_queue.pop_front();
                    video_queue_bytes -= pending.sample.sample_data.size();
                }
                if (decoder_started == std::chrono::steady_clock::time_point{})
                    decoder_started = pending.received_at;
                video_queue_cv.notify_all();
                if (pending.content_session_generation != content_session_generation.load(
                        std::memory_order_acquire)) continue;
                // Observe reconnects after taking the pending sample. A reset
                // may happen while this worker waits; the first new-session
                // IDR must never enter a decoder retaining the old PTS queue.
                const bool new_content_session =
                    pending.content_session_generation != applied_content_session_generation;
                if (new_content_session) {
                    video_decoder.reset();
                    current_format.reset();
                    configured_format.reset();
                    input_times.clear();
                    bundled_cadence.reset();
                    bundled_load.reset();
                    next_bundled_buffer_retry = {};
                    decoder_switch_.set_applied_runtime_mode(
                        {active_decoder_preference, applied_decoder_generation},
                        DecoderRuntimeMode::Unknown);
                    active_decoder_runtime_mode = DecoderRuntimeMode::Unknown;
                    logging::write("video_worker decoder_reset reason=quicktime_fast_reconnect");
                    screen_content.reset();
                    reported_active_area.reset();
                    reported_geometry.reset();
                    reported_rotation.reset();
                    last_native_direction.reset();
                    reported_artwork_rotation.reset();
                    applied_content_session_generation = pending.content_session_generation;
                }
                if (pending.recovery_sample_index) {
                    bool reuse_decoder = video_decoder && configured_format && pending.format &&
                        same_video_decoder_configuration(*configured_format, *pending.format) &&
                        (preferences_.usb_projection_mode == UsbProjectionMode::Demo ||
                            (configured_format->video_codec() == coremedia::VideoCodec::H264 &&
                                configured_format->chroma_format == 3 &&
                                (!using_reduced_bundled_buffer || !video_decoder->can_recreate_bundled_h264())));
                    if (reuse_decoder) {
                        // Discard delayed pictures at the recovery IDR while
                        // retaining the already negotiated decoder and surfaces.
                        try {
                            video_decoder->flush();
                        } catch (const std::runtime_error& error) {
                            reuse_decoder = false;
                            logging::write(std::format("video_worker recovery_flush failed reason={}", error.what()));
                        }
                    }
                    if (!reuse_decoder) {
                        video_decoder.reset();
                        current_format.reset();
                        configured_format.reset();
                        decoder_switch_.set_applied_runtime_mode(
                            {active_decoder_preference, applied_decoder_generation},
                            DecoderRuntimeMode::Unknown);
                        active_decoder_runtime_mode = DecoderRuntimeMode::Unknown;
                    }
                    bundled_cadence.reset();
                    bundled_load.recover_from_overload();
                    next_bundled_buffer_retry = {};
                    input_times.clear();
                    {
                        std::scoped_lock lock(mutex_);
                        preview_audio_sync_.clear();
                    }
                    logging::write(std::format("video_worker decoder_reset reason=queue_overflow_keyframe context={}",
                        reuse_decoder ? "reused" : "rebuilt"));
                }
                if (pending.format) current_format = std::move(pending.format);
                if (!current_format || !current_format->is_video()) continue;
                const auto& format = *current_format;
                const bool bundled_h264 = format.video_codec() == coremedia::VideoCodec::H264 && format.chroma_format == 3;
                const bool bundled_native_stream = pending.native_airplay && bundled_h264;
                if (!video_decoder || !configured_format ||
                    !same_video_decoder_configuration(*configured_format, format)) {
                    if (configured_format) {
                        std::scoped_lock lock(mutex_);
                        latest_frame_.reset();
                        preview_audio_sync_.clear();
                        logging::write(std::format(
                            "video_worker preview_frames_cleared format_change={}x{}_to_{}x{}",
                            configured_format->width, configured_format->height,
                            format.width, format.height));
                    }
                    if (!video_decoder || configured_format)
                        video_decoder = std::make_unique<media::MediaFoundationVideoDecoder>(
                            active_decoder_preference, true);
                    video_decoder->configure(format, 60, 1);
                    bundled_frame_buffers.reset();
                    if (bundled_native_stream) {
                        // Published frames may outlive the decoder during a
                        // format change. Give the new format its own spare.
                        bundled_frame_buffers = std::make_shared<media::Nv12FrameBufferPool>();
                        video_decoder->set_bundled_h264_frame_buffer_pool(bundled_frame_buffers);
                    }
                    if (!pending.recovery_sample_index) bundled_load.reset();
                    using_reduced_bundled_buffer = false;
                    bundled_cadence.reset();
                    next_bundled_buffer_retry = {};
                    active_decoder_runtime_mode = decoder_runtime_mode(
                        video_decoder->decoder_acceleration());
                    decoder_switch_.set_applied_runtime_mode(
                        {active_decoder_preference, applied_decoder_generation},
                        active_decoder_runtime_mode);
                    configured_format = format;
                    input_times.clear();
                }
                auto& sample = pending.sample;
                std::size_t sample_offset{};
                const auto sample_total = video_sample_count(sample);
                const auto first_sample_index = pending.recovery_sample_index.value_or(0);
                auto& recovery_parameter_sets = pending.recovery_parameter_sets;
                for (std::uint32_t sample_index{}; sample_index < sample_total; ++sample_index) {
                    const auto sample_size = sample_total > 1
                        ? sample.sample_sizes[sample_index]
                        : sample.sample_data.size();
                    if (sample_offset > sample.sample_data.size() ||
                        sample_size > sample.sample_data.size() - sample_offset) {
                        logging::write("video queue sample sizes exceed payload; dropping sample");
                        break;
                    }
                    auto encoded_sample = std::span<const std::uint8_t>(sample.sample_data)
                        .subspan(sample_offset, sample_size);
                    sample_offset += sample_size;
                    // Empty entries are not pictures and must not occupy a
                    // timestamp slot in the decoder's orientation queue.
                    if (encoded_sample.empty()) continue;
                    if (sample_index < first_sample_index) {
                        if (format.video_codec() == coremedia::VideoCodec::H264)
                            h264::append_parameter_sets_avcc(encoded_sample, format.nalu_length_size,
                                recovery_parameter_sets);
                        continue;
                    }
                    if (sample_index == first_sample_index && !recovery_parameter_sets.empty()) {
                        recovery_parameter_sets.insert(recovery_parameter_sets.end(),
                            encoded_sample.begin(), encoded_sample.end());
                        encoded_sample = recovery_parameter_sets;
                    }

                    const auto decode_started = std::chrono::steady_clock::now();
                    ++video_decode_count;
                    std::int64_t timestamp_100ns{};
                    std::int64_t duration_100ns{166'667};
                    if (sample_index < sample.timing.size()) {
                        const auto& timing = sample.timing[sample_index];
                        if (const auto timestamp = timing.presentation_timestamp.to_100ns())
                            timestamp_100ns = *timestamp;
                        if (const auto duration = timing.duration.to_100ns();
                            duration && *duration > 0) duration_100ns = *duration;
                        if (!reordered_timing_reported && timing.decode_timestamp.valid() &&
                            timing.presentation_timestamp.valid() &&
                            std::abs(timing.decode_timestamp.seconds() -
                                timing.presentation_timestamp.seconds()) > 0.000001) {
                            reordered_timing_reported = true;
                            logging::write(std::format(
                                "video_timing warning=reordered_pts dts={}/{} pts={}/{}",
                                timing.decode_timestamp.value, timing.decode_timestamp.timescale,
                                timing.presentation_timestamp.value, timing.presentation_timestamp.timescale));
                        }
                    }

                    if (bundled_native_stream) {
                        const auto queue_age = decode_started - pending.received_at;
                        const bool was_output_limited = bundled_load.output_limited();
                        const bool keyframe = bundled_load.throughput_mode() &&
                            media::detail::is_random_access_sample(format, encoded_sample);
                        const bool throughput_mode = bundled_load.apply(*video_decoder, queue_age, decode_started,
                            keyframe, presenting_backlog);
                        const bool output_limited = bundled_load.output_limited();
                        const bool recovering = pending.recovery_sample_index &&
                            sample_index == *pending.recovery_sample_index;
                        if (output_limited != was_output_limited || recovering) {
                            logging::write(std::format(
                                "video_worker ffmpeg_presentation mode={} queue_ms={:.3f} skipped={}",
                                output_limited ? "limited" : "full",
                                std::chrono::duration<double, std::milli>(queue_age).count(),
                                video_skipped_presentation_count));
                        }
                        // A single large IDR may take longer than one display interval.
                        // Escalate an active low-delay decoder only for sustained pressure.
                        if (throughput_mode && !using_reduced_bundled_buffer) bundled_cadence.reset();
                    }

                    std::vector<media::DecodedFrame> decoded_frames;
                    bool decoded_by_replacement{};
                    const auto requested = decoder_switch_.requested();
                    const auto requested_generation = requested.generation;
                    if (requested_generation != applied_decoder_generation) {
                        const auto requested_preference = requested.preference;
                        if (requested_generation != retry_decoder_generation) {
                            retry_decoder_generation = requested_generation;
                            next_decoder_switch_retry = {};
                            preference_switch_wait_samples = 0;
                        }
                        if (bundled_h264 || requested_preference == active_decoder_preference) {
                            // Preferences cannot select another decoder for High 4:4:4.
                            // Keep the active reference pictures and in-band parameter sets.
                            const bool coalesced = decoder_switch_.commit_if_current(
                                requested, [&] {
                                    video_decoder->set_bundled_h264_preference(requested_preference);
                                    active_decoder_preference = requested_preference;
                                    applied_decoder_generation = requested_generation;
                                }, active_decoder_runtime_mode);
                            if (coalesced) {
                                next_decoder_switch_retry = {};
                                preference_switch_wait_samples = 0;
                                logging::write(std::format(
                                    "video_worker decoder_switch coalesced generation={} policy={}",
                                    applied_decoder_generation,
                                    media::decoder_preference_name(active_decoder_preference)));
                            }
                        } else if (!media::detail::is_random_access_sample(
                                format, encoded_sample)) {
                            ++preference_switch_wait_samples;
                            if (preference_switch_wait_samples <= 3 ||
                                preference_switch_wait_samples % 60 == 0) {
                                logging::write(std::format(
                                    "video_worker decoder_switch waiting_for_keyframe "
                                    "generation={} observed_samples={}",
                                    requested_generation,
                                    preference_switch_wait_samples));
                            }
                        } else if (std::chrono::steady_clock::now() >=
                            next_decoder_switch_retry) {
                            try {
                                auto replacement =
                                    std::make_unique<media::MediaFoundationVideoDecoder>(
                                        requested_preference, true);
                                replacement->configure(format, 60, 1);
                                if (bundled_frame_buffers)
                                    replacement->set_bundled_h264_frame_buffer_pool(bundled_frame_buffers);
                                const bool applied = detail::trial_and_commit_decoder(
                                    decoder_switch_, requested, replacement,
                                    [&](auto& candidate) {
                                        return candidate->decode(encoded_sample,
                                            timestamp_100ns, duration_100ns);
                                    },
                                    [&](std::unique_ptr<media::MediaFoundationVideoDecoder>&&
                                            accepted_decoder,
                                        std::vector<media::DecodedFrame>&& accepted_frames) noexcept {
                                        video_decoder.swap(accepted_decoder);
                                        decoded_frames.swap(accepted_frames);
                                        active_decoder_preference = requested_preference;
                                        active_decoder_runtime_mode =
                                            DecoderRuntimeMode::Unknown;
                                        applied_decoder_generation = requested_generation;
                                    });
                                if (!applied) {
                                    const auto latest_request = decoder_switch_.requested();
                                    retry_decoder_generation = latest_request.generation;
                                    next_decoder_switch_retry = {};
                                    preference_switch_wait_samples = 0;
                                    logging::write(std::format(
                                        "video_worker decoder_switch superseded configured_generation={} "
                                        "latest_generation={} latest_policy={}",
                                        requested_generation, latest_request.generation,
                                        media::decoder_preference_name(
                                            latest_request.preference)));
                                } else {
                                    decoded_by_replacement = true;
                                    using_reduced_bundled_buffer = false;
                                    retry_decoder_generation = requested_generation;
                                    next_decoder_switch_retry = {};
                                    preference_switch_wait_samples = 0;
                                    input_times.clear();
                                    logging::write(std::format(
                                        "video_worker decoder_switch applied generation={} "
                                        "policy={} selected={} actual={} trial_output_frames={}",
                                        applied_decoder_generation,
                                        media::decoder_preference_name(
                                            active_decoder_preference),
                                        video_decoder->selected_decoder_name(),
                                        active_decoder_runtime_mode ==
                                                DecoderRuntimeMode::Hardware
                                            ? "hardware"
                                            : active_decoder_runtime_mode ==
                                                    DecoderRuntimeMode::Software
                                                ? "software"
                                                : "unknown",
                                        decoded_frames.size()));
                                }
                            } catch (const std::exception& error) {
                                // Retain the known-good decoder and feed it this
                                // IDR. A policy request must never terminate the
                                // transport.
                                const bool failure_recorded =
                                    decoder_switch_.mark_failed_if_current(requested);
                                next_decoder_switch_retry =
                                    std::chrono::steady_clock::now() +
                                    std::chrono::seconds(5);
                                preference_switch_wait_samples = 0;
                                logging::write(std::format(
                                    "video_worker decoder_switch rejected generation={} "
                                    "requested={} retained={} retry_ms=5000 reason={}",
                                    requested_generation,
                                    media::decoder_preference_name(requested_preference),
                                    media::decoder_preference_name(
                                        active_decoder_preference),
                                    error.what()));
                                if (!failure_recorded) {
                                    logging::write(std::format(
                                        "video_worker decoder_switch rejection_superseded "
                                        "generation={}", requested_generation));
                                }
                            }
                        }
                    }

                    if (bundled_native_stream && video_decoder->can_adjust_bundled_h264_buffer()) {
                        bundled_cadence.observe(timestamp_100ns, decode_started - pending.received_at,
                            using_reduced_bundled_buffer);
                        const auto reduce_buffer = bundled_cadence.reduce_buffer();
                        if (!decoded_by_replacement && requested_generation == applied_decoder_generation &&
                            reduce_buffer != using_reduced_bundled_buffer &&
                            decode_started >= next_bundled_buffer_retry &&
                            media::detail::is_random_access_sample(format, encoded_sample)) {
                            try {
                                if (auto replacement_frames = video_decoder->switch_bundled_h264_at_keyframe(
                                        encoded_sample, timestamp_100ns, reduce_buffer)) {
                                    decoded_frames = std::move(*replacement_frames);
                                    decoded_by_replacement = true;
                                    using_reduced_bundled_buffer = reduce_buffer;
                                    logging::write(std::format("video_worker ffmpeg_buffer mode={} reason=source_cadence_or_backlog",
                                        reduce_buffer ? "one_frame" : "two_frames"));
                                }
                            } catch (const std::runtime_error& error) {
                                next_bundled_buffer_retry = decode_started + std::chrono::seconds(5);
                                logging::write(std::format("video_worker ffmpeg_buffer switch_failed={}", error.what()));
                            }
                        }
                    }

                    if (!decoded_by_replacement) {
                        decoded_frames = video_decoder->decode(
                            encoded_sample, timestamp_100ns, duration_100ns);
                    }
                    const auto observed_runtime_mode = decoder_runtime_mode(
                        video_decoder->decoder_acceleration());
                    if (observed_runtime_mode != active_decoder_runtime_mode) {
                        active_decoder_runtime_mode = observed_runtime_mode;
                        decoder_switch_.set_applied_runtime_mode(
                            {active_decoder_preference, applied_decoder_generation},
                            active_decoder_runtime_mode);
                        logging::write(std::format(
                            "video_worker decoder_runtime generation={} mode={}",
                            applied_decoder_generation,
                            active_decoder_runtime_mode == DecoderRuntimeMode::Hardware
                                ? "hardware"
                                : active_decoder_runtime_mode == DecoderRuntimeMode::Software
                                    ? "software"
                                    : "unknown"));
                    }
                    input_times.push({timestamp_100ns, pending.received_at,
                        pending.rotation_turns, pending.native_airplay, pending.physical_turns,
                        coremedia::display_rotation_turns(sample.display_rotation)});
                    const double decode_ms = std::chrono::duration<double, std::milli>(
                        std::chrono::steady_clock::now() - decode_started).count();
                    const bool report_decode = video_decode_count % 120 == 0 ||
                        (decode_ms >= 20.0 && video_decode_count % 30 == 1);
                    if (report_decode) {
                        const bool has_picture = std::ranges::any_of(decoded_frames,
                            [](const auto& frame) { return !frame.presentation_skipped; });
                        logging::write(std::format(
                            "video_decode n={} sample_index={} codec={} decoder={} input_bytes={} decode_ms={:.3f} output={} timestamp={} queue_ms={:.3f}",
                            video_decode_count, sample_index, media::codec_name(format.video_codec()),
                            video_decoder->selected_decoder_name(), encoded_sample.size(), decode_ms,
                            has_picture ? "yes" : "no", timestamp_100ns,
                            std::chrono::duration<double, std::milli>(
                                decode_started - pending.received_at).count()));
                    }
                    std::shared_ptr<const media::DecodedFrame> published;
                    for (auto& decoded_frame : decoded_frames) {
                        // A completed decode may belong to the session which
                        // was released while this worker was processing it.
                        // Do not let that late frame train the new reference.
                        if (pending.content_session_generation != content_session_generation.load(
                                std::memory_order_acquire)) continue;
                        const auto received = input_times.take(decoded_frame.timestamp_100ns);
                        if (decoded_frame.presentation_skipped) {
                            ++video_skipped_presentation_count;
                            continue;
                        }
                        detail::normalize_wired_screen_mirroring_color(decoded_frame);
                        const auto decoded_width = decoded_frame.width;
                        const auto decoded_height = decoded_frame.height;
                        const auto orientation_started = std::chrono::steady_clock::now();
                        const auto orientation_result = detail::apply_video_input_metadata(
                            decoded_frame, received, pending.native_airplay, pending.received_at,
                            last_native_direction, bundled_native_stream ? &rotation_scratch : nullptr, product_type_);
                        if (report_decode && orientation_result.pixel_turns.value_or(0) != 0) {
                            logging::write(std::format("video_orientation_timing n={} turns={} transform_ms={:.3f}",
                                video_decode_count, *orientation_result.pixel_turns,
                                std::chrono::duration<double, std::milli>(
                                    std::chrono::steady_clock::now() - orientation_started).count()));
                        }
                        if (orientation_result.status == detail::FrameOrientationResult::InvalidPixels)
                            throw std::runtime_error("cannot apply QuickTime display orientation");
                        const bool native_frame = received ? received->native_airplay : pending.native_airplay;
                        const bool orientation_unavailable =
                            orientation_result.status == detail::FrameOrientationResult::OrientationUnavailable;
                        if (native_frame && !orientation_unavailable)
                            last_native_direction = received->rotation_turns;
                        const auto rotation_turns = orientation_result.pixel_turns.value_or(
                            std::numeric_limits<std::uint32_t>::max());
                        const auto rotated_width = decoded_frame.width;
                        const auto rotated_height = decoded_frame.height;
                        if (screen_content_enabled) {
                            std::optional<media::ScreenContentRect> active;
                            // Preserve zero-copy hardware output. This fallback
                            // must never materialize driver-owned surfaces just
                            // to search for black padding during a transition.
                            // The helper rejects GPU/unavailable pixels itself,
                            // clearing only transient evidence for continuity.
                            const bool cpu_available = !decoded_frame.gpu_frame && !decoded_frame.nv12.empty();
                            active = screen_content.process(decoded_frame);
                            const media::ScreenContentRect area = active.value_or(
                                media::ScreenContentRect{0, 0, rotated_width, rotated_height});
                            const std::array<std::uint32_t, 8> active_area{
                                rotated_width, rotated_height, area.x, area.y, area.width, area.height,
                                active ? 1U : 0U, cpu_available ? 1U : 0U};
                            if (reported_active_area != active_area) {
                                reported_active_area = active_area;
                                logging::write(std::format(
                                    "usb_active_area source={}x{} rect={},{},{}x{} applied={} cpu_pixels={} timestamp={}",
                                    rotated_width, rotated_height, area.x, area.y, area.width, area.height,
                                    active.has_value(), cpu_available, decoded_frame.timestamp_100ns));
                            }
                        }
                        const std::array<std::uint32_t, 11> geometry{
                            format.width, format.height, decoded_width, decoded_height,
                            rotated_width, rotated_height, decoded_frame.width, decoded_frame.height, rotation_turns,
                            native_frame ? 1U : 0U, orientation_unavailable ? 1U : 0U};
                        if (reported_geometry != geometry) {
                            reported_geometry = geometry;
                            const auto physical = decoded_frame.device_orientation_turns;
                            const int offset = native_frame && physical && orientation_result.pixel_turns
                                ? static_cast<int>((rotation_turns + 4U - *physical) % 4U) : -1;
                            const auto source = !native_frame ? "quicktime" :
                                !orientation_unavailable ? "springboard" : physical ? "retained" :
                                orientation_result.pixel_turns ? "attachment" : "unavailable";
                            logging::write(std::format(
                                "usb_geometry requested={}x{} encoded={}x{} decoded={}x{} rotated={}x{} display={}x{} rotation_turns={} native_airplay={} timestamp={} device_turns={} canvas_offset_turns={} orientation_source={}",
                                active_display_request.width, active_display_request.height,
                                format.width, format.height, decoded_width, decoded_height,
                                rotated_width, rotated_height, decoded_frame.width, decoded_frame.height,
                                rotation_turns == std::numeric_limits<std::uint32_t>::max()
                                    ? -1 : static_cast<int>(rotation_turns),
                                native_frame, decoded_frame.timestamp_100ns,
                                physical ? static_cast<int>(*physical) : -1, offset, source));
                        }
                        if (orientation_result.pixel_turns && reported_rotation != orientation_result.pixel_turns) {
                            reported_rotation = orientation_result.pixel_turns;
                            logging::write(std::format(
                                "video_orientation clockwise_turns={} width={} height={} timestamp={} device_turns={}",
                                *reported_rotation, decoded_frame.width, decoded_frame.height,
                                decoded_frame.timestamp_100ns,
                                decoded_frame.device_orientation_turns ? static_cast<int>(*decoded_frame.device_orientation_turns) : -1));
                        }
                        if (!native_frame && reported_artwork_rotation != decoded_frame.device_orientation_turns) {
                            reported_artwork_rotation = decoded_frame.device_orientation_turns;
                            logging::write(std::format("usb_artwork_orientation turns={} width={} height={}",
                                reported_artwork_rotation ? static_cast<int>(*reported_artwork_rotation) : -1,
                                decoded_frame.width, decoded_frame.height));
                        }
                        auto picture = bundled_native_stream && bundled_frame_buffers
                            ? std::shared_ptr<media::DecodedFrame>(
                                new media::DecodedFrame(std::move(decoded_frame)),
                                [pool = bundled_frame_buffers](media::DecodedFrame* retired) noexcept {
                                    pool->recycle(std::move(retired->nv12));
                                    delete retired;
                                })
                            : std::make_shared<media::DecodedFrame>(std::move(decoded_frame));
                        std::scoped_lock lock(mutex_);
                        // The USB thread can start a new display session while
                        // this worker is rotating the previous session's frame.
                        if (pending.content_session_generation != content_session_generation.load(
                                std::memory_order_relaxed)) continue;
                        published = std::move(picture);
                        ++video_output_count;
                        if (!latest_frame_ || latest_frame_->width != published->width ||
                            latest_frame_->height != published->height) {
                            const auto* display = devices::find_apple_display(product_type_);
                            const bool panel_pixels = display &&
                                ((display->width == published->width && display->height == published->height) ||
                                 (display->width == published->height && display->height == published->width));
                            logging::write(std::format(
                                "usb_resolution device_fp={} panel={}x{} decoded={}x{} source={}x{} display={}x{} panel_pixels={}",
                                device_fp, display ? display->width : 0, display ? display->height : 0,
                                decoded_width, decoded_height, rotated_width, rotated_height,
                                published->width, published->height, panel_pixels));
                        }
                        latest_frame_ = published;
                        if (native_frame)
                            orientation_warning_.observe_frame(!orientation_unavailable, std::chrono::steady_clock::now());
                        preview_audio_sync_.publish(published, sync_audio_preview_.load(std::memory_order_relaxed));
                        snapshot_.width = published->width;
                        snapshot_.height = published->height;
                    }
                    {
                        std::scoped_lock lock(mutex_);
                        // The renderer replaces this with receive-to-display
                        // latency. Keep decode time for headless diagnostics.
                        snapshot_.latency_ms = decode_ms;
                    }
                    if (published && report_decode) {
                        logging::write(std::format(
                            "video_output n={} width={} height={} stride={} nv12_bytes={} timestamp={} receive_to_output_ms={:.3f}",
                            video_decode_count, published->width, published->height,
                            published->stride, published->nv12.size(), published->timestamp_100ns,
                            std::chrono::duration<double, std::milli>(
                                std::chrono::steady_clock::now() - published->received_at).count()));
                    }
                    // Keep shared GPU frames on the GPU path. The protected-content
                    // and letterbox heuristics accept unavailable CPU pixels, while
                    // readback during a live format transition can race driver-owned
                    // NV12 surfaces and destabilize the capture process.
                    std::shared_ptr<const media::DecodedFrame> analysis_frame = published;
                    if (published) {
                        if (!analysis_frame->nv12.empty())
                            protected_video_detector.observe(
                                frame_is_protected_black_candidate(*analysis_frame),
                                std::chrono::steady_clock::now());
                        protected_video_detected_.store(
                            protected_video_detector.detected(),
                            std::memory_order_release);
                    }
                    if (published && video_output_count % 15 == 0) {
                        if (adaptive_display && !native_probe_published &&
                            preferences_.usb_requested_width == 0 &&
                            preferences_.usb_requested_height == 0 &&
                            published->height > published->width) {
                            native_probe_published = true;
                            const auto packed = (static_cast<std::uint64_t>(published->width) << 32U) |
                                published->height;
                            native_probe_size_.store(packed, std::memory_order_release);
                            logging::write(std::format(
                                "display valeria_probe source={}x{} captured=true",
                                published->width, published->height));
                        }
                    }
                }
            }
            const auto elapsed = video_decode_count ? std::chrono::duration<double>(
                std::chrono::steady_clock::now() - decoder_started).count() : 0.0;
            logging::write(std::format(
                "video_worker stopped input={} output={} output_fps={:.3f} skipped_presentation={}",
                video_decode_count, video_output_count,
                elapsed > 0 ? static_cast<double>(video_output_count) / elapsed : 0.0,
                video_skipped_presentation_count));
            } catch (...) {
                video_worker_failure.capture_current();
                video_queue_cv.notify_all();
            }
        });
        bool quicktime_open_recovered{};
        bool newly_activated_libusb0{};
        if (preferences_.usb_projection_mode == UsbProjectionMode::AirPlay &&
            !media::BundledH264Decoder::available()) {
            failure_stage = FailureStage::Decoder;
            failure_kind = FailureKind::VideoStream;
            failure_code = -2110;
            throw std::runtime_error("Native AirPlay decoder runtime is unavailable");
        }
        if (usb_backend_ == UsbBackend::LibUsb0) {
            bool quicktime_activation_requested{};
            bool adopted_existing_quicktime{};
            std::optional<transport::AppleUsbDevice> device;
            if (preflight_device) device = std::move(*preflight_device);
            else device = transport::find_libusb0_device(serial_);
            if (!device)
                throw std::runtime_error("Apple device disconnected before capture started");
            auto identity = transport::make_apple_usb_identity(*device);
            logging::write(std::format(
                "usb_identity device_fp={} pid={:04x} configs={}/{} active_config={} active_config_known={} expected_qt_config={} topology={}",
                device_fp, device->product_id, device->configuration_count,
                device->highest_configuration_value,
                device->active_configuration,
                device->active_configuration_known,
                identity.expected_quicktime_configuration,
                identity.topology_id));
            if (transport::is_libusb0_quicktime_configuration_active(*device)) {
                adopted_existing_quicktime = true;
                // Preflight successfully opened and read the exact target in
                // its QuickTime configuration, so a bounded restore is safe if
                // the subsequent claim fails.
                libusb0_restore_authorized = true;
                logging::write(std::format(
                    "usb_preflight device_fp={} configuration=quicktime action=adopt_existing_exact_serial",
                    device_fp));
                libusb0_restore_identity = identity;
                configuration_restore.arm([&] {
                    configuration_restore_attempted = true;
                    if (!libusb0_restore_authorized) {
                        logging::write(logging::Level::Warning, "usb",
                            std::format(
                                "usb_configuration_restore backend=libusb0 action=skip_control reason=quicktime_interface_not_ready device_fp={}",
                                device_fp));
                        return;
                    }
                    if (!libusb0_restore_lease_acquired) {
                        libusb0_restore_lease_acquired =
                            libusb0_restore_lease.acquire(device_fp);
                    }
                    if (!libusb0_restore_lease_acquired) return;
                    configuration_restore_result = restore_libusb0_configuration(
                        *libusb0_restore_identity, active_normal_request_sent);
                });
            }
            if (!transport::is_libusb0_quicktime_configuration_active(*device)) {
                if (stop_token.stop_requested())
                    throw std::runtime_error("USB activation cancelled");
                quicktime_activation_requested = true;
                newly_activated_libusb0 = true;
                set_state(State::WaitingForDevice,
                    L"等待 Apple 设备以 QuickTime 配置重新连接");
                failure_stage = FailureStage::DeviceReenumeration;
                failure_code = -2102;
                const bool activation_acknowledged =
                    transport::LibUsb0Connection::enable_quicktime_configuration(identity);
                if (!activation_acknowledged) {
                    throw std::runtime_error(
                        "Apple device rejected the QuickTime configuration request and no USB interface transition occurred");
                }
                libusb0_restore_identity = identity;
                configuration_restore.arm([&] {
                    configuration_restore_attempted = true;
                    // Stop may have arrived inside the configuration helper,
                    // before any stream handle existed. Only the exact USB
                    // parent's live configuration can authorize cleanup here.
                    if (!libusb0_restore_authorized && stop_token.stop_requested()) {
                        const auto& target = *libusb0_restore_identity;
                        const auto active = device::inspect_apple_usb_configuration(target.serial);
                        libusb0_restore_authorized = target.expected_quicktime_configuration != 0 &&
                            active == target.expected_quicktime_configuration;
                    }
                    if (!libusb0_restore_authorized) {
                        logging::write(logging::Level::Warning, "usb",
                            std::format(
                                "usb_configuration_restore backend=libusb0 action=skip_control reason=quicktime_interface_not_ready device_fp={}",
                                device_fp));
                        return;
                    }
                    if (!libusb0_restore_lease_acquired) {
                        libusb0_restore_lease_acquired =
                            libusb0_restore_lease.acquire(device_fp);
                    }
                    if (!libusb0_restore_lease_acquired) return;
                    configuration_restore_result = restore_libusb0_configuration(
                        *libusb0_restore_identity, active_normal_request_sent);
                });
                logging::write(std::format(
                    "usb_activation requested device_fp={} helper_succeeded={} acknowledgment_scope=pnp_transition configuration_verified=false expected_qt_config={}",
                    device_fp, activation_acknowledged,
                    identity.expected_quicktime_configuration));
                if (stop_token.stop_requested()) {
                    throw std::runtime_error("USB activation cancelled after helper");
                }
                logging::write(std::format(
                    "usb_reenumeration device_fp={} backend=libusb0 source=configuration_helper pnp_stable=true configuration_verified=false stop_requested=false",
                    device_fp));
            }
            failure_stage = FailureStage::InterfaceOpen;
            failure_code = -2103;
            if (!usb) {
                try {
                    auto connection = transport::LibUsb0Connection::open_quicktime(
                        identity, {
                            .allow_conventional_fallback = false,
                            .allow_configuration_initialization =
                                quicktime_activation_requested ||
                                adopted_existing_quicktime,
                            .wait_for_activated_descriptor =
                                quicktime_activation_requested,
                            .stop_token = stop_token,
                        });
                    if (libusb0_restore_identity &&
                        !connection.active_topology_id().empty()) {
                        const auto previous_topology =
                            libusb0_restore_identity->topology_id;
                        libusb0_restore_identity->topology_id =
                            connection.active_topology_id();
                        logging::write(std::format(
                            "usb_identity device_fp={} action=update_restore_topology previous={} active={}",
                            device_fp, previous_topology,
                            libusb0_restore_identity->topology_id));
                    }
                    usb = std::make_unique<CaptureConnectionAdapter<transport::LibUsb0Connection>>(
                        std::move(connection));
                    libusb0_restore_authorized = true;
                } catch (const std::exception& error) {
                    logging::write(logging::Level::Warning, "usb",
                        std::format("quicktime_open failed device_fp={} recovery=disabled error={}",
                            device_fp, error.what()));
                    throw;
                }
            }
        } else {
            const bool use_usbdk = usb_backend_ == UsbBackend::UsbDk;
            qt_context = std::make_unique<transport::QtUsbContext>(use_usbdk);
            std::optional<transport::AppleUsbDevice> device;
            if (preflight_device) device = std::move(*preflight_device);
            else device = find_device(*qt_context,
                requested_usb_identity(serial_));
            if (!device)
                throw std::runtime_error("Apple device disconnected before capture started");
            auto identity = transport::make_apple_usb_identity(*device);
            const auto wait_for_usb = [&](std::chrono::milliseconds delay) {
                std::mutex mutex;
                std::unique_lock lock(mutex);
                std::condition_variable_any{}.wait_for(lock, stop_token, delay, [] { return false; });
                if (stop_token.stop_requested()) throw std::runtime_error("USB startup cancelled");
            };
            if (device->quicktime_active()) {
                configuration_restore.arm([&, use_usbdk, identity] {
                    configuration_restore_attempted = true;
                    configuration_restore_result = restore_qt_configuration(
                        use_usbdk, identity, active_normal_request_sent);
                });
            } else {
                auto activation =
                    transport::QtUsbConnection::enable_quicktime_configuration(
                        *qt_context, identity, stop_token);
                // The original phone may have returned on a different port.
                // Don't use the old port as fallback during reconnect/restore.
                identity.topology_id = std::move(activation.verified_topology);
                configuration_restore.arm([&, use_usbdk, identity] {
                    configuration_restore_attempted = true;
                    configuration_restore_result = restore_qt_configuration(
                        use_usbdk, identity, active_normal_request_sent);
                });
                logging::write(std::format(
                    "usb_activation {} device_fp={} acknowledged={} expected_qt_config={} lookup_attempts={} prior_failures={}",
                    activation.already_active ? "already_active" : "requested",
                    device_fp, activation.acknowledged, identity.expected_quicktime_configuration,
                    activation.attempts, activation.lookup_failures.empty() ? "none" : activation.lookup_failures));
                qt_context.reset();
                set_state(State::WaitingForDevice,
                    L"等待 Apple 设备以 QuickTime 配置重新连接");
                failure_stage = FailureStage::DeviceReenumeration;
                failure_code = -2102;
                const auto deadline = std::chrono::steady_clock::now() +
                    std::chrono::seconds(20);
                std::string last_usb_diagnostic;
                do {
                    device.reset();
                    qt_context.reset();
                    wait_for_usb(std::chrono::milliseconds(250));
                    try {
                        qt_context = std::make_unique<transport::QtUsbContext>(use_usbdk);
                        device = qt_context->find_apple_device(identity, true, stop_token);
                        const auto diagnostic = device
                            ? std::format("target_ready={} config={} interface={}",
                                device->quicktime_active(),
                                device->quicktime_endpoints.configuration,
                                device->quicktime_endpoints.interface_number)
                            : std::string("target_ready=false");
                        if (diagnostic != last_usb_diagnostic) {
                            logging::write(std::format(
                                "usb_reenumeration device_fp={} backend={} {}",
                                device_fp, use_usbdk ? "usbdk" : "libusb1",
                                diagnostic));
                            last_usb_diagnostic = diagnostic;
                        }
                        if (device && device->quicktime_active()) break;
                    } catch (const std::exception& error) {
                        if (stop_token.stop_requested()) throw;
                        device.reset();
                        qt_context.reset();
                        logging::write(logging::Level::Warning, "usb",
                            std::format("usb_reenumeration pending device_fp={} backend={} error={}",
                                device_fp, use_usbdk ? "usbdk" : "libusb1", error.what()));
                    }
                } while (std::chrono::steady_clock::now() < deadline);
                if (!device || !device->quicktime_active()) {
                    logging::write(std::format(
                        "usb_reenumeration descriptor_timeout device_fp={} backend={} expected_qt_config={} fallback=disabled",
                        device_fp, use_usbdk ? "usbdk" : "libusb1",
                        identity.expected_quicktime_configuration));
                    throw std::runtime_error(
                        "Apple device did not expose a stable QuickTime USB interface after activation");
                }
                wait_for_usb(std::chrono::seconds(1));
            }
            failure_stage = FailureStage::InterfaceOpen;
            failure_code = -2103;
            if (!usb) {
                if (!qt_context)
                    qt_context = std::make_unique<transport::QtUsbContext>(use_usbdk);
                usb = std::make_unique<CaptureConnectionAdapter<transport::QtUsbConnection>>(
                    transport::QtUsbConnection::open_quicktime(*qt_context, identity, false, stop_token));
            }
        }
        // libusb1/UsbDk needs an explicit halt clear. The libusb0 filter
        // backend historically succeeded without this extra control transfer
        // and starts its bulk read immediately after claiming the discovered
        // QuickTime interface.
        if (usb_backend_ != UsbBackend::LibUsb0) {
            try { usb->clear_halt(); } catch (...) {}
        }
        {
            std::scoped_lock lock(active_usb_mutex_);
            active_usb_cancel_ = [connection = usb.get()] {
                connection->cancel_pending_io();
            };
        }
        if (stop_token.stop_requested()) usb->cancel_pending_io();
        const auto active_backend = static_cast<std::size_t>(usb_backend_);
        retain_active_usb_backend(active_backend);
        active_backend_release.arm([active_backend] {
            release_active_usb_backend(active_backend);
        });
        if (preferences_.usb_projection_mode == UsbProjectionMode::AirPlay) {
            // Keep the original-quality negotiation even if the direction
            // observer cannot start. The first frames can use the encoded canvas.
            if (!orientation_monitor.start(serial_, stop_token) && !stop_token.stop_requested())
                logging::write(logging::Level::Warning, "capture",
                    std::format("native_airplay_orientation device_fp={} worker_unavailable=true", device_fp));
            if (stop_token.stop_requested())
                throw std::runtime_error("Native AirPlay startup cancelled");
            session_options = make_usb_display_configuration(preferences_.usb_projection_mode,
                native.width, native.height, preferences_.usb_requested_width,
                preferences_.usb_requested_height, true, tablet, diagnostic_display).session_options;
            session_options.request_audio = true;
            protocol = quicktime::SessionProtocol(session_options);
            logging::write("usb_projection native_airplay=true h264_444=true orientation=springboard");
            logging::write(std::format("usb_projection native_canvas_request={}x{}",
                session_options.requested_width, session_options.requested_height));
        } else {
            // A can present as soon as QuickTime delivers video. The read-only
            // side channel may become ready later or be missing on this device.
            if (!orientation_monitor.start(serial_, stop_token, false) && !stop_token.stop_requested())
                logging::write("usb_orientation worker_unavailable mode=demo fallback=video");
        }
        // Published to the worker by the first queue insertion.
        active_display_request = {session_options.requested_width, session_options.requested_height};
        const bool native_airplay = session_options.native_airplay;
        const auto orientation_started = std::chrono::steady_clock::now();
        bool native_orientation_available = !native_airplay || orientation_monitor.at(orientation_started).has_value();
        bool native_orientation_retries_exhausted = false;
        {
            std::scoped_lock lock(mutex_);
            orientation_warning_ = {};
            orientation_warning_.update_observer(native_orientation_available, false, orientation_started);
        }
        set_state(State::Handshaking, L"已连接 QuickTime 端点，等待 PING");
        failure_stage = FailureStage::QuickTimeHandshake;
        failure_kind = FailureKind::Timeout;
        failure_code = -2104;
        const auto started = std::chrono::steady_clock::now();
        auto fps_sample_at = started;
        auto last_activity_log_at = started;
        std::uint64_t fps_sample_frames{};
        std::uint64_t usb_reads{}, usb_empty_reads{};
        double max_usb_read_ms{}, max_usb_reply_ms{}, max_packet_batch_ms{};
        detail::DisplayReconfigureGate display_reconfigure;
        auto ping_deadline = std::chrono::steady_clock::now() + std::chrono::seconds(8);
        std::optional<std::chrono::steady_clock::time_point>
            first_video_wait_started;
        bool missing_decoded_frame_recovery_attempted{};
        auto next_decoded_frame_check = std::chrono::steady_clock::time_point::min();
        auto ping_recovery_deadline = std::chrono::steady_clock::now() + std::chrono::seconds(1);
        bool ping_recovery_attempted{};
        bool ping_recovery_write_timed_out{};
        detail::FastStreamReconnectGate fast_stream_reconnect_gate;
        detail::StreamingSilenceWatchdog media_silence_watchdog;
        detail::StreamingSilenceWatchdog video_silence_watchdog;
        auto next_phone_audio_usb_check = std::chrono::steady_clock::time_point::min();
        const auto request_fast_reconnect_for_missing_frame_rate = [&] {
            if (display_reconfigure.pending() ||
                device_audio_route_.load(std::memory_order_acquire)) return;
            const auto now = std::chrono::steady_clock::now();
            if (video_silence_watchdog.silence_duration(now) <
                std::chrono::milliseconds(2500)) return;
            if (!fast_stream_reconnect_gate.request_for_silence(
                    video_silence_watchdog.silence_duration(now),
                    media_silence_watchdog.silence_duration(now), native_airplay)) return;
            fast_stream_reconnect_requested.store(true, std::memory_order_release);
            {
                std::scoped_lock lock(mutex_);
                snapshot_.fps = 0;
                snapshot_.message = L"画面帧率不可用，正在重新连接投屏";
                snapshot_.state = State::Handshaking;
            }
            logging::write(
                std::format("quicktime_fast_reconnect requested=frame_rate_unavailable "
                    "attempt={} video_silence_ms={} media_silence_ms={} usb_configuration=retained",
                    fast_stream_reconnect_gate.attempt_count(),
                    video_silence_watchdog.silence_duration(now).count(),
                    media_silence_watchdog.silence_duration(now).count()));
        };
        const auto detect_streaming_media_silence = [&] {
            const auto now = std::chrono::steady_clock::now();
            if (!media_silence_watchdog.expired(now)) return;

            const bool phone_audio = device_audio_route_.load(std::memory_order_acquire) &&
                protocol.state() != quicktime::SessionState::Stopped;
            const bool in_phone_audio_grace = phone_audio && !media_silence_watchdog.expired(
                now, detail::StreamingSilenceWatchdog::PhoneAudioSilenceLimit);
            // Avoid enumerating the entire Windows device tree on every USB
            // read while still noticing an unplug during the longer grace period.
            if (in_phone_audio_grace && now < next_phone_audio_usb_check) return;

            const auto silence = media_silence_watchdog.silence_duration(now);
            const bool usb_parent_present =
                device::is_apple_usb_parent_present(serial_);
            // An idle picture can arrive less often without PCM traffic. Allow
            // more time and try one in-place reconnect before retiring a silent
            // USB session. A missing USB device still uses the usual deadline.
            if (usb_parent_present && phone_audio) {
                if (in_phone_audio_grace) {
                    next_phone_audio_usb_check = now + std::chrono::seconds(1);
                    return;
                }
                if (!display_reconfigure.pending() && fast_stream_reconnect_gate.request()) {
                    fast_stream_reconnect_requested.store(true, std::memory_order_release);
                    media_silence_watchdog.arm(now);
                    logging::write("quicktime_fast_reconnect requested=phone_audio_media_silent usb_configuration=retained");
                    return;
                }
            }
            failure_stage = FailureStage::VideoStream;
            failure_kind = usb_parent_present
                ? FailureKind::SystemClosed
                : FailureKind::DeviceDisconnected;
            failure_code = usb_parent_present ? -2109 : -2110;
            peer_session_ended = usb_parent_present;
            const auto diagnostic = usb_parent_present
                ? "The iPhone or iPad ended mirroring while the wired USB device remained connected"
                : "The wired Apple USB device disappeared after the media stream became silent";
            logging::write(logging::Level::Warning, "capture",
                std::format(
                    "streaming_media_silence device_fp={} elapsed_ms={} "
                    "video_frames={} audio_packets={} usb_parent_present={} "
                    "classification={}",
                    device_fp, silence.count(), protocol.video_frames(),
                    protocol.audio_packets(), usb_parent_present,
                    usb_parent_present ? "system_closed" : "device_disconnected"));
            if (peer_session_ended) {
                // Publish the terminal reason before teardown. The managed
                // layer immediately detaches previews, then waits for Stop to
                // finish the bounded native cleanup before showing a prompt.
                set_failure(failure_kind, failure_stage, failure_code,
                    widen(diagnostic));
            }
            throw std::runtime_error(diagnostic);
        };
        while (!stop_token.stop_requested()) {
            video_worker_failure.rethrow_if_set();
            if (native_airplay) {
                const auto now = std::chrono::steady_clock::now();
                const bool available = orientation_monitor.at(now).has_value();
                const bool retries_exhausted = orientation_monitor.retries_exhausted();
                if (available != native_orientation_available ||
                    retries_exhausted != native_orientation_retries_exhausted) {
                    if (available != native_orientation_available)
                        logging::write(available ? logging::Level::Info : logging::Level::Warning, "capture",
                            std::format("native_airplay_orientation device_fp={} available={} session=retained",
                                device_fp, available));
                    native_orientation_available = available;
                    native_orientation_retries_exhausted = retries_exhausted;
                    {
                        std::scoped_lock lock(mutex_);
                        orientation_warning_.update_observer(available, retries_exhausted, now);
                    }
                }
            }
            if (display_reconfigure.ready(std::chrono::steady_clock::now())) {
                for (const auto& request : protocol.complete_display_reconfigure())
                    usb->write(request, 1000);
                logging::write(std::format(
                    "display reconfigure complete release_seen={}",
                    display_reconfigure.released()));
                display_reconfigure.finish();
                first_video_wait_started.reset();
                video_silence_watchdog.arm(std::chrono::steady_clock::now());
            }
            if (!display_reconfigure.pending()) {
                const bool to_pc = !device_audio_route_.load(std::memory_order_acquire);
                if (auto route = protocol.set_audio_route(to_pc); !route.empty()) {
                    usb->write(route, 1000);
                    stop_audio_renderer();
                    const auto now = std::chrono::steady_clock::now();
                    media_silence_watchdog.arm(now);
                    video_silence_watchdog.arm(now);
                    logging::write(std::format("quicktime_audio_route output={}", to_pc ? "windows" : "device"));
                }
            }
            const auto activity_log_now = std::chrono::steady_clock::now();
            if (activity_log_now - last_activity_log_at >= std::chrono::seconds(2)) {
                last_activity_log_at = activity_log_now;
                const auto video_age_ms = protocol.last_video_sample_at()
                    ? std::chrono::duration_cast<std::chrono::milliseconds>(
                          activity_log_now - *protocol.last_video_sample_at()).count()
                    : -1LL;
                const auto audio_age_ms = protocol.last_audio_sample_at()
                    ? std::chrono::duration_cast<std::chrono::milliseconds>(
                          activity_log_now - *protocol.last_audio_sample_at()).count()
                    : -1LL;
                // Diagnostic only: expose per-stream silence watchdogs so the
                // 19.6s/73-frame death mode can be correlated with video
                // silence while audio remains active. Does not alter control
                // flow or protocol behavior.
                const auto video_silence_ms =
                    video_silence_watchdog.silence_duration(activity_log_now).count();
                const auto media_silence_ms =
                    media_silence_watchdog.silence_duration(activity_log_now).count();
                logging::write(std::format(
                    "stream_activity video_frames={} audio_packets={} need_sent={} "
                    "reply_received={} video_age_ms={} audio_age_ms={} "
                    "video_silence_ms={} media_silence_ms={} usb_reads={} usb_empty_reads={} "
                    "usb_read_max_ms={:.3f} usb_reply_max_ms={:.3f} packet_batch_max_ms={:.3f}",
                    protocol.video_frames(), protocol.audio_packets(),
                    protocol.need_sent(), protocol.reply_received(),
                    video_age_ms, audio_age_ms,
                    video_silence_ms, media_silence_ms,
                    usb_reads, usb_empty_reads, max_usb_read_ms,
                    max_usb_reply_ms, max_packet_batch_ms));
                usb_reads = usb_empty_reads = 0;
                max_usb_read_ms = max_usb_reply_ms = max_packet_batch_ms = 0;
            }
            if (fast_stream_reconnect_requested.exchange(false, std::memory_order_acq_rel)) {
                try {
                    {
                        std::scoped_lock lock(video_queue_mutex);
                        video_queue.clear();
                        video_queue_bytes = 0;
                        video_queue_budget.reset();
                        video_recovery_parameters.reset();
                    }
                    video_queue_cv.notify_all();
                    {
                        std::scoped_lock lock(mutex_);
                        content_session_generation.fetch_add(1, std::memory_order_acq_rel);
                        latest_frame_.reset();
                        snapshot_.width = snapshot_.height = 0;
                        preview_audio_sync_.clear();
                    }
                    stop_audio_renderer();
                    usb->clear_io_cancellation();
                    decoder.reset();
                    protocol.reset();
                    ping_recovery_write_timed_out = false;
                    // Protocol frame counters restart at zero. Sampling the
                    // new counter against the old unsigned total underflows
                    // and previously reported FPS around 2e19 after reconnect.
                    fps_sample_frames = 0;
                    fps_sample_at = std::chrono::steady_clock::now();
                    {
                        std::scoped_lock lock(mutex_);
                        snapshot_.fps = 0;
                    }
                    usb->recover_handshake();
                    usb->write(quicktime::make_ping(), 1000);
                    media_silence_watchdog.arm(std::chrono::steady_clock::now());
                    video_silence_watchdog.arm(std::chrono::steady_clock::now());
                    first_video_wait_started.reset();
                    ping_recovery_attempted = true;
                    ping_deadline = std::chrono::steady_clock::now() +
                        std::chrono::seconds(8);
                    ping_recovery_deadline = std::chrono::steady_clock::now() +
                        std::chrono::seconds(1);
                    logging::write(
                        "quicktime_fast_reconnect sent=true usb_configuration=retained");
                } catch (const std::exception& error) {
                    ping_recovery_write_timed_out = std::string_view(error.what()) == LibUsb0WriteTimeoutDiagnostic;
                    if (ping_recovery_write_timed_out) {
                        ping_recovery_attempted = true;
                        ping_deadline = std::chrono::steady_clock::now() + std::chrono::seconds(8);
                    }
                    logging::write(logging::Level::Warning, "usb", std::format(
                        "quicktime_fast_reconnect send_failed={} usb_configuration=retained",
                        error.what()));
                }
            }
            const auto usb_read_started = std::chrono::steady_clock::now();
            const auto count = usb->read(read_buffer, 250);
            ++usb_reads;
            if (count == 0) ++usb_empty_reads;
            max_usb_read_ms = std::max(max_usb_read_ms,
                std::chrono::duration<double, std::milli>(
                    std::chrono::steady_clock::now() - usb_read_started).count());
            video_worker_failure.rethrow_if_set();
            const auto frame_check_at = std::chrono::steady_clock::now();
            if (protocol.state() != quicktime::SessionState::WaitingForPing &&
                frame_check_at >= next_decoded_frame_check) {
                next_decoded_frame_check = frame_check_at + std::chrono::milliseconds(250);
                const bool received_video = protocol.video_frames() != 0;
                if (received_video && latest_frame()) {
                    first_video_wait_started.reset();
                    missing_decoded_frame_recovery_attempted = false;
                } else {
                    if (!first_video_wait_started) first_video_wait_started = frame_check_at;
                    const auto elapsed = frame_check_at - *first_video_wait_started;
                    if (elapsed >= std::chrono::seconds(12)) {
                        failure_stage = received_video ? FailureStage::Decoder : FailureStage::VideoStream;
                        failure_kind = FailureKind::NoVideoFrames;
                        failure_code = -2105;
                        throw std::runtime_error(received_video
                            ? "QuickTime delivered video but no decoded frame became available within 12 seconds"
                            : "QuickTime session established but no video frame arrived within 12 seconds");
                    }
                    if (received_video && elapsed >= std::chrono::seconds(6) &&
                        !missing_decoded_frame_recovery_attempted && !display_reconfigure.pending() &&
                        fast_stream_reconnect_gate.request()) {
                        missing_decoded_frame_recovery_attempted = true;
                        fast_stream_reconnect_requested.store(true, std::memory_order_release);
                        logging::write("quicktime_fast_reconnect requested=no_decoded_frame usb_configuration=retained");
                    }
                }
            }
            if (count == 0) {
                request_fast_reconnect_for_missing_frame_rate();
                detect_streaming_media_silence();
                if (!ping_recovery_attempted &&
                    protocol.state() == quicktime::SessionState::WaitingForPing &&
                    std::chrono::steady_clock::now() >= ping_recovery_deadline) {
                    ping_recovery_attempted = true;
                    try {
                        // A freshly activated Apple QuickTime configuration
                        // can expose and claim its bulk pipes before iOS starts
                        // the endpoint. The reference libusb0 path performs
                        // this one control kick after the first read timeout.
                        // Never send it while adopting an existing session.
                        if (newly_activated_libusb0)
                            usb->recover_handshake();
                        usb->write(quicktime::make_ping(), 1000);
                        logging::write(std::format(
                            "quicktime_handshake recovery_sent=true control_kick={}",
                            newly_activated_libusb0));
                    } catch (const std::exception& error) {
                        // Some libusb0 filter builds report a cancelled OUT
                        // request while the device still processes the kick.
                        ping_recovery_write_timed_out = std::string_view(error.what()) == LibUsb0WriteTimeoutDiagnostic;
                        logging::write(logging::Level::Warning, "usb",
                            std::format(
                                "quicktime_handshake recovery_error={} control_kick={}",
                                error.what(), newly_activated_libusb0));
                    }
                }
                if (protocol.state() == quicktime::SessionState::WaitingForPing &&
                    std::chrono::steady_clock::now() >= ping_deadline) {
                    if (ping_recovery_write_timed_out)
                        throw std::runtime_error(LibUsb0WriteTimeoutDiagnostic);
                    throw std::runtime_error("QuickTime endpoint opened but iPhone sent no PING; keep the device unlocked");
                }
                continue;
            }
            const auto packet_batch_started = std::chrono::steady_clock::now();
            const auto packets = decoder.push(std::span(read_buffer).first(count));
            for (const auto& packet : packets) {
                if (display_reconfigure.pending() && packet.kind == quicktime::PacketKind::Async &&
                    packet.subtype == quicktime::fourcc('r', 'e', 'l', 's')) {
                    display_reconfigure.observe_release();
                    logging::write("display reconfigure release acknowledged");
                }
                if (packet.kind == quicktime::PacketKind::Async &&
                    packet.subtype == quicktime::fourcc('s', 'p', 'r', 'p')) {
                    std::string preview;
                    const auto bytes = std::min<std::size_t>(packet.payload.size(), 96);
                    preview.reserve(bytes * 3);
                    for (std::size_t index = 0; index < bytes; ++index)
                        preview += std::format("{:02x}", packet.payload[index]);
                    logging::write(std::format("async_sprp bytes={} hex={}",
                        packet.payload.size(), preview));
                }
                auto event = protocol.process(packet);
                if (event.state == quicktime::SessionState::Error) throw std::runtime_error(event.warning);
                if (!event.outbound.empty()) {
                    const auto reply_started = std::chrono::steady_clock::now();
                    for (const auto& response : event.outbound) usb->write(response, 1000);
                    max_usb_reply_ms = std::max(max_usb_reply_ms,
                        std::chrono::duration<double, std::milli>(
                            std::chrono::steady_clock::now() - reply_started).count());
                }

                if (event.video_sample && !event.video_sample->sample_data.empty()) {
                    failure_stage = FailureStage::Decoder;
                    failure_kind = FailureKind::VideoStream;
                    failure_code = -2107;
                    PendingVideoSample pending;
                    pending.received_at = std::chrono::steady_clock::now();
                    pending.content_session_generation = content_session_generation.load(
                        std::memory_order_acquire);
                    pending.sample = std::move(*event.video_sample);
                    pending.native_airplay = native_airplay;
                    // Preserve the direction while the sample is received.
                    // Decoder backlog must not force a later lookup in an
                    // already evicted or revoked system-direction history.
                    pending.rotation_turns = pending.native_airplay
                        ? orientation_monitor.at(pending.received_at)
                        : preferences_.usb_projection_mode == UsbProjectionMode::AirPlay
                            ? coremedia::display_rotation_turns(pending.sample.display_rotation)
                            : std::nullopt;
                    if (!pending.native_airplay && preferences_.usb_projection_mode == UsbProjectionMode::Demo)
                        pending.physical_turns = orientation_monitor.at(pending.received_at);
                    if (pending.sample.format) pending.format = std::move(pending.sample.format);
                    else if (protocol.video_format()) pending.format = *protocol.video_format();
                    const auto incoming_bytes = pending.sample.sample_data.size();
                    pending.keyframe_sample_index = detail::first_video_random_access_sample(pending.sample, pending.format);
                    detail::VideoQueueAdmission admission;
                    std::deque<PendingVideoSample> discarded;
                    std::size_t queue_depth{};
                    std::size_t queue_bytes{};
                    bool enqueued{};
                    bool queue_cancelled{};
                    bool was_recovering{};
                    {
                        std::unique_lock lock(video_queue_mutex);
                        // This is the USB receive thread. Never wait for the
                        // decoder here: high-bitrate landscape frames can
                        // arrive faster than a format-switching decoder
                        // drains them, and even a 20ms wait delays NEED/clock
                        // replies enough for some iOS versions to end the
                        // QuickTime stream. The admission policy below drops
                        // safely through the next IDR and resets the decoder.
                        queue_cancelled = stop_token.stop_requested() ||
                            video_worker_failure.failed();
                        if (!queue_cancelled) {
                            was_recovering = video_queue_budget.awaiting_keyframe();
                            std::optional<detail::VideoQueueKeyframe> queued_keyframe;
                            const bool bundled_airplay = pending.native_airplay && pending.format &&
                                pending.format->video_codec() == coremedia::VideoCodec::H264 && pending.format->chroma_format == 3;
                            if (!was_recovering && !pending.keyframe_sample_index && bundled_airplay &&
                                !video_queue_budget.has_capacity(video_queue.size(), video_queue_bytes, incoming_bytes)) {
                                detail::VideoQueueKeyframe position;
                                for (const auto& queued : video_queue) {
                                    if (!queued.format || !same_video_decoder_configuration(*pending.format, *queued.format) ||
                                        queued.content_session_generation != pending.content_session_generation) {
                                        queued_keyframe.reset();
                                    } else if (queued.keyframe_sample_index) {
                                        queued_keyframe = position;
                                    }
                                    ++position.preceding_samples;
                                    position.preceding_bytes += queued.sample.sample_data.size();
                                }
                            }
                            admission = video_queue_budget.admit(video_queue.size(),
                                video_queue_bytes, incoming_bytes, pending.keyframe_sample_index.has_value(), queued_keyframe,
                                bundled_airplay, video_queue.empty() ? std::chrono::steady_clock::duration::zero() :
                                    pending.received_at - video_queue.front().received_at);
                            if (admission.action == detail::VideoQueueAction::ClearAndDrop ||
                                admission.action == detail::VideoQueueAction::ReplaceWithKeyframe) {
                                discarded.swap(video_queue);
                                video_queue_bytes = 0;
                            } else if (admission.action == detail::VideoQueueAction::KeepQueuedKeyframe) {
                                for (std::size_t i = 0; i < queued_keyframe->preceding_samples; ++i) {
                                    discarded.push_back(std::move(video_queue.front()));
                                    video_queue.pop_front();
                                }
                                video_queue_bytes -= queued_keyframe->preceding_bytes;
                                video_queue.front().recovery_sample_index = video_queue.front().keyframe_sample_index;
                            }
                            if (pending.native_airplay) {
                                // Record the prefix before the missing picture, even if some
                                // of it is still queued when the recovery IDR arrives. Replaying
                                // its older SPS/PPS after later updates would change the stream.
                                if (!was_recovering) {
                                    const auto& prefix = admission.entered_recovery &&
                                        admission.action == detail::VideoQueueAction::DropIncoming ? video_queue : discarded;
                                    for (const auto& queued : prefix)
                                        video_recovery_parameters.remember(queued.sample, queued.format,
                                            queued.recovery_parameter_sets);
                                }
                                if (admission.action == detail::VideoQueueAction::ClearAndDrop ||
                                    admission.action == detail::VideoQueueAction::DropIncoming) {
                                    video_recovery_parameters.remember(pending.sample, pending.format);
                                } else if (admission.action == detail::VideoQueueAction::ReplaceWithKeyframe) {
                                    pending.recovery_parameter_sets = video_recovery_parameters.take_for(pending.format);
                                } else if (admission.action == detail::VideoQueueAction::KeepQueuedKeyframe) {
                                    auto& recovery = video_queue.front();
                                    recovery.recovery_parameter_sets = video_recovery_parameters.take_for(recovery.format);
                                }
                            }
                            if (admission.action == detail::VideoQueueAction::Enqueue ||
                                admission.action == detail::VideoQueueAction::ReplaceWithKeyframe ||
                                admission.action == detail::VideoQueueAction::KeepQueuedKeyframe) {
                                if (admission.action == detail::VideoQueueAction::ReplaceWithKeyframe)
                                    pending.recovery_sample_index = pending.keyframe_sample_index;
                                video_queue_bytes += incoming_bytes;
                                video_queue.push_back(std::move(pending));
                                enqueued = true;
                            }
                            queue_depth = video_queue.size();
                            queue_bytes = video_queue_bytes;
                        }
                    }
                    discarded.clear();
                    video_worker_failure.rethrow_if_set();
                    if (queue_cancelled) break;
                    if (admission.entered_recovery) {
                        logging::write(std::format(
                            "video_queue overflow action=drop_until_keyframe "
                            "incoming_bytes={} dropped_samples={} dropped_bytes={}",
                            incoming_bytes, admission.dropped_samples,
                            admission.dropped_bytes));
                    } else if (admission.action ==
                        detail::VideoQueueAction::ReplaceWithKeyframe) {
                        logging::write(std::format(
                            "video_queue recovery={} action=decoder_reset depth={} bytes={} "
                            "dropped_samples={} dropped_bytes={}",
                            was_recovering ? "keyframe" : "overflow_keyframe",
                            queue_depth, queue_bytes, admission.dropped_samples,
                            admission.dropped_bytes));
                    } else if (admission.action == detail::VideoQueueAction::KeepQueuedKeyframe) {
                        logging::write(std::format("video_queue recovery=queued_keyframe action=decoder_reset "
                            "depth={} bytes={} dropped_samples={} dropped_bytes={}",
                            queue_depth, queue_bytes, admission.dropped_samples, admission.dropped_bytes));
                    } else if (admission.action == detail::VideoQueueAction::DropIncoming &&
                        (admission.dropped_samples <= 3 || admission.dropped_samples % 60 == 0)) {
                        logging::write(std::format(
                            "video_queue dropping_until_keyframe dropped_samples={} dropped_bytes={}",
                            admission.dropped_samples, admission.dropped_bytes));
                    }
                    if (enqueued) video_queue_cv.notify_one();
                }

                if (event.audio_sample && !device_audio_route_.load(std::memory_order_relaxed)) {
                    last_audio_activity_ns.store(std::chrono::duration_cast<std::chrono::nanoseconds>(
                        std::chrono::steady_clock::now().time_since_epoch()).count(),
                        std::memory_order_release);
                    const auto& sample = *event.audio_sample;
                    const coremedia::FormatDescription* audio_format{};
                    if (sample.format && sample.format->audio) {
                        audio_format = &*sample.format;
                    } else if (protocol.audio_format() && protocol.audio_format()->audio) {
                        audio_format = &*protocol.audio_format();
                    }
                    if (audio_format && audio_format->audio) {
                        std::scoped_lock lock(audio_mutex_);
                        const auto layout = audio::detail::checked_wasapi_buffer_layout(
                            *audio_format->audio);
                        if (layout && !sample.sample_data.empty()) {
                            auto audio_output = std::make_shared<AudioPacket>();
                            audio_output->sequence = ++audio_output_sequence_;
                            audio_output->sample_rate = static_cast<std::uint32_t>(
                                audio_format->audio->sample_rate);
                            audio_output->channels = static_cast<std::uint16_t>(
                                audio_format->audio->channels_per_frame);
                            audio_output->bits_per_sample = static_cast<std::uint16_t>(
                                audio_format->audio->bits_per_channel);
                            audio_output->pcm.assign(sample.sample_data.begin(),
                                sample.sample_data.end());
                            audio_output_queue_.push_back(std::move(audio_output));
                            while (audio_output_queue_.size() > 256)
                                audio_output_queue_.pop_front();
                        }
                        if (!audio_initialization_disabled && !audio_renderer_) {
                            try {
                                audio_renderer_ = std::make_unique<audio::WasapiRenderer>(
                                    *audio_format->audio,
                                    play_audio_.load(std::memory_order_relaxed),
                                    audio_volume_.load(std::memory_order_relaxed),
                                    audio::WasapiBufferingMode::LowLatency,
                                    static_cast<audio::PlaybackBuffer>(audio_buffer_));
                            } catch (const std::exception& error) {
                                logging::write(std::format(
                                    "wasapi initialization_disabled error={}", error.what()));
                                audio_initialization_disabled = true;
                            }
                        }
                        if (!audio_initialization_disabled && audio_renderer_)
                            audio_renderer_->enqueue(sample.sample_data);
                    }
                }

                if (event.video_sample || event.audio_sample) {
                    const auto media_received_at = std::chrono::steady_clock::now();
                    media_silence_watchdog.observe_media(media_received_at);
                    if (event.video_sample) {
                        video_silence_watchdog.observe_media(media_received_at);
                        if (fast_stream_reconnect_gate.observe_video_frame())
                            logging::write(std::format(
                                "quicktime_fast_reconnect recovered=true attempt={} "
                                "usb_configuration=retained",
                                fast_stream_reconnect_gate.attempt_count()));
                    }
                    // Keep all wired preflight, activation, re-enumeration,
                    // claim and handshake work serialized. A second wired
                    // session may begin only after this one proves a stable
                    // media stream, or after an error path releases the gate.
                    transition_release.run_now();
                    std::scoped_lock lock(mutex_);
                    snapshot_.state = State::Streaming;
                    const bool video_protected = protected_video_detected_.load(
                        std::memory_order_acquire);
                    const auto media_now_ns =
                        std::chrono::duration_cast<std::chrono::nanoseconds>(
                            media_received_at.time_since_epoch()).count();
                    const auto last_audio_ns = last_audio_activity_ns.load(
                        std::memory_order_acquire);
                    const auto audio_age_ns = media_now_ns - last_audio_ns;
                    const bool audio_active = last_audio_ns > 0 &&
                        audio_age_ns >= 0 &&
                        audio_age_ns <= std::chrono::duration_cast<
                            std::chrono::nanoseconds>(std::chrono::seconds(3)).count();
                    snapshot_.message = !video_protected
                        ? L"投屏中"
                        : audio_active
                            ? L"DRM_VIDEO_PROTECTED_AUDIO_ACTIVE"
                            : L"DRM_VIDEO_PROTECTED_AUDIO_INACTIVE";
                    snapshot_.video_frames = protocol.video_frames();
                    snapshot_.audio_packets = protocol.audio_packets();
                    const auto now = media_received_at;
                    const double fps_seconds = std::chrono::duration<double>(now - fps_sample_at).count();
                    if (fps_seconds >= 0.5) {
                        snapshot_.fps = static_cast<double>(
                            snapshot_.video_frames - fps_sample_frames) / fps_seconds;
                        fps_sample_frames = snapshot_.video_frames;
                        fps_sample_at = now;
                    }
                    // The encoded canvas can be portrait throughout a landscape
                    // game. Publish only decoded, rotated and cropped dimensions.
                    if (protocol.video_format() &&
                        (protocol.video_format()->width == 0 || protocol.video_format()->height == 0)) {
                        failure_stage = FailureStage::VideoStream;
                        failure_kind = FailureKind::InvalidVideoDimensions;
                        failure_code = -2106;
                        throw std::runtime_error(
                            "QuickTime video stream reported invalid zero dimensions");
                    }
                    if (protocol.audio_format() && protocol.audio_format()->audio) {
                        if (!video_protected || audio_active) {
                            snapshot_.audio_sample_rate = static_cast<std::uint32_t>(
                                protocol.audio_format()->audio->sample_rate);
                            snapshot_.audio_channels = protocol.audio_format()->audio->channels_per_frame;
                        } else {
                            snapshot_.audio_sample_rate = 0;
                            snapshot_.audio_channels = 0;
                        }
                    } else {
                        snapshot_.audio_sample_rate = 0;
                        snapshot_.audio_channels = 0;
                    }
                }
            }
            max_packet_batch_ms = std::max(max_packet_batch_ms,
                std::chrono::duration<double, std::milli>(
                    std::chrono::steady_clock::now() - packet_batch_started).count());
            request_fast_reconnect_for_missing_frame_rate();
            detect_streaming_media_silence();
            const auto probed_size = display_reconfigure.pending() ? 0 :
                native_probe_size_.exchange(0, std::memory_order_acq_rel);
            if (adaptive_display && probed_size != 0 && !display_reconfigure.pending()) {
                const auto probed_width = static_cast<std::uint32_t>(probed_size >> 32U);
                const auto probed_height = static_cast<std::uint32_t>(probed_size);
                native_portrait_size_.store(
                    detail::pack_video_dimensions(probed_width, probed_height),
                    std::memory_order_release);
                const std::uint32_t activation_width = quicktime_open_recovered ? 1080U : probed_width;
                const std::uint32_t activation_height = quicktime_open_recovered ? 1920U : probed_height;
                protocol.set_demo_mode(false);
                for (const auto& request : protocol.begin_display_reconfigure(
                    activation_width, activation_height))
                    usb->write(request, 1000);
                display_reconfigure.begin(std::chrono::steady_clock::now());
                logging::write(std::format(
                    "display valeria_probe disable target={}x{} probed_native={}x{} recovery_fallback={}",
                    activation_width, activation_height, probed_width, probed_height,
                    quicktime_open_recovered));
            }

        }

        // Serialize the whole release/close/restore transition against other
        // sessions starting or stopping. Streaming bulk calls remain protected
        // by the backend's own API lock.
        acquire_usb_transition_gate();
        video_worker.request_stop();
        video_queue_cv.notify_all();
        video_worker.join();
        stop_audio_renderer();
        prepare_shutdown_usb();
        shutdown_usb();
        configuration_restore.run_now();
        const bool restored = finalize_configuration_restore();
        active_backend_release.run_now();
        libusb0_restore_lease.release();
        transition_release.run_now();
        release_usb_transition_gate();
        logging::write("capture_run stop path");
        if (restored) set_state(State::Stopped, L"投屏已停止");
    } catch (const std::exception& error) {
        // Stop requests intentionally interrupt USB I/O while iOS restores
        // its normal configuration. This is a normal terminal condition.
        const bool stopped_by_request = stop_token.stop_requested() &&
            !video_worker_failure.failed() && !peer_session_ended;
        std::string diagnostic = error.what();
        if (const auto* usb_error =
                dynamic_cast<const transport::UsbError*>(&error))
            failure_code = usb_error->code();
        // A bulk transfer can fail after the decoder has already accepted
        // a frame. Do not leave the last sample's Decoder stage attached
        // to a transport failure; that misclassifies the legacy filter
        // error and sends the user down the wrong recovery path.
        const bool bulk_transport_failure =
            diagnostic.find("bulk read") != std::string::npos ||
            diagnostic.find("bulk write") != std::string::npos;
        if (diagnostic == LibUsb0WriteTimeoutDiagnostic) {
            failure_code = -116;
            failure_stage = protocol.state() == quicktime::SessionState::WaitingForPing
                ? FailureStage::QuickTimeHandshake : FailureStage::VideoStream;
            failure_kind = FailureKind::Driver;
        } else if (bulk_transport_failure) {
            failure_stage = FailureStage::VideoStream;
            failure_kind = FailureKind::Driver;
        }
        if (diagnostic.find("disconnected") != std::string::npos ||
            diagnostic.find("NO_DEVICE") != std::string::npos ||
            diagnostic.find("no device") != std::string::npos) {
            failure_kind = FailureKind::DeviceDisconnected;
        } else if (diagnostic.find("driver") != std::string::npos ||
            diagnostic.find("libusb0") != std::string::npos) {
            failure_kind = FailureKind::Driver;
        }
        if (!stopped_by_request)
            set_failure(failure_kind, failure_stage, failure_code,
                L"采集失败：" + widen(diagnostic));
        acquire_usb_transition_gate();
        stop_audio_renderer();
        prepare_shutdown_usb();
        shutdown_usb();
        configuration_restore.run_now();
        const bool restored = finalize_configuration_restore(stopped_by_request);
        active_backend_release.run_now();
        libusb0_restore_lease.release();
        transition_release.run_now();
        release_usb_transition_gate();
        if (stopped_by_request && restored && diagnostic.find("cancelled") != std::string::npos) {
            logging::write(logging::Level::Info, "capture",
                std::format("capture_run cancelled stop_requested=true reason={}", error.what()));
        } else {
            logging::write(std::format("capture_run exception stop_requested={} error={}",
                stop_token.stop_requested(), error.what()));
        }
        if (stopped_by_request) {
            if (restored) set_state(State::Stopped, L"投屏已停止");
        } else {
            if (!restored) {
                diagnostic += "; teardown released application resources but "
                    "could not confirm that the Apple USB device returned to "
                    "its normal configuration";
            }
            set_failure(failure_kind, failure_stage, failure_code,
                L"采集失败：" + widen(diagnostic));
        }
    }
}

} // namespace iPhoneMirror::capture
