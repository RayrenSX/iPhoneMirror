#pragma once

#include <span>

namespace iPhoneMirror::capture::detail {

enum class UsbConfigurationObservation {
    Missing,
    Normal,
    VerifiedNormal,
    QuickTime,
};

enum class UsbConfigurationRestoreAction {
    Wait,
    DisableQuickTime,
    Complete,
};

// Before a stream was claimed, the helper's interface arrival alone is not
// evidence of either state. Wait for the exact parent's live configuration.
[[nodiscard]] constexpr UsbConfigurationObservation unclaimed_usb_observation(
    bool parent_started, unsigned active, unsigned expected, bool management_ready) noexcept {
    if (!parent_started || !active) return UsbConfigurationObservation::Missing;
    if (expected != 0 && active == expected) return UsbConfigurationObservation::QuickTime;
    if (active == 3 && management_ready) return UsbConfigurationObservation::Normal;
    return UsbConfigurationObservation::Missing;
}

[[nodiscard]] inline UsbConfigurationObservation
stabilize_normal_configuration_observation(
    bool normal, unsigned int consecutive_normal_observations) noexcept {
    return normal && consecutive_normal_observations >= 2
        ? UsbConfigurationObservation::VerifiedNormal
        : UsbConfigurationObservation::Missing;
}

[[nodiscard]] inline bool is_libusb0_quicktime_pnp_state(
    bool exact_management_device_present, bool normal_stack_present,
    bool parent_present, bool transition_seen) noexcept {
    // The parent must already be started again. A missing parent is merely an
    // in-flight PnP transition and opening or restoring through libusb0 in
    // that window is precisely the unsafe race this state machine prevents.
    // ListDevices may retain a stale row after the management interface has
    // gone away, so it is diagnostic only for this negative classification.
    // It remains authoritative positive evidence when paired with a started
    // normal management child in the restore path.
    (void)exact_management_device_present;
    return transition_seen && !normal_stack_present && parent_present;
}

// Some iPhones keep both normal PnP children started while the hub still
// reports the session's QuickTime configuration. A descriptor alone is not
// sufficient: only accept the live configuration of the exact USB parent.
[[nodiscard]] constexpr bool has_residual_quicktime_configuration(
    bool parent_started, bool mux_present, unsigned active, unsigned expected) noexcept {
    return parent_started && !mux_present && expected != 0 && active == expected;
}

struct UsbConfigurationCandidateEvidence {
    bool serial_matches{};
    bool serial_available{};
    bool quicktime{};
};

[[nodiscard]] constexpr bool should_reconnect_normal_usb_device(
    bool restore_confirmed, bool configuration_known, unsigned configuration,
    bool management_stack_present, bool exact_usbmux_present) noexcept {
    return !restore_confirmed && configuration_known && configuration == 3 &&
        management_stack_present && !exact_usbmux_present;
}

// Only an explicitly accepted first cycle may be followed by a second.
// A missing management service or an incomplete PnP transition is not proof
// that the original device is stranded in the normal configuration.
[[nodiscard]] constexpr bool can_retry_normal_usb_reconnect(
    unsigned accepted_cycles, bool complete_stack, unsigned configuration,
    unsigned consecutive_confirmed_absences) noexcept {
    return accepted_cycles == 1 && complete_stack && configuration == 3 &&
        consecutive_confirmed_absences >= 2;
}

[[nodiscard]] inline UsbConfigurationObservation
classify_libusb0_configuration_observation(
    std::span<const UsbConfigurationCandidateEvidence> candidates,
    bool exact_management_device_present) noexcept {
    bool exact_normal{};
    bool unknown_quicktime{};
    for (const auto& candidate : candidates) {
        if (candidate.serial_matches) {
            if (candidate.quicktime)
                return UsbConfigurationObservation::QuickTime;
            exact_normal = true;
        } else if (!candidate.serial_available && candidate.quicktime) {
            unknown_quicktime = true;
        }
    }
    if (exact_normal) return UsbConfigurationObservation::Normal;
    // USBMux exposes the exact UDID only after Apple Mobile Device has opened
    // the normal management interface again. This is stronger than a started
    // PnP parent (which remains present in QuickTime mode) and does not require
    // opening libusb0 handles while AppleUsbFilter is re-enumerating.
    if (exact_management_device_present)
        return UsbConfigurationObservation::Normal;
    if (unknown_quicktime) return UsbConfigurationObservation::Missing;
    return UsbConfigurationObservation::Missing;
}

class UsbConfigurationRestorePolicy final {
public:
    explicit UsbConfigurationRestorePolicy(bool primary_request_sent = false) noexcept
        : transition_requested_(primary_request_sent) {}

    [[nodiscard]] UsbConfigurationRestoreAction observe(
        UsbConfigurationObservation observation) noexcept {
        if (complete_) return UsbConfigurationRestoreAction::Complete;
        if (observation == UsbConfigurationObservation::VerifiedNormal) {
            complete_ = true;
            return UsbConfigurationRestoreAction::Complete;
        }
        if (observation == UsbConfigurationObservation::Normal) {
            // A disconnecting 0x52 request is not complete merely because the
            // old USBMux/PnP node is still visible. Require the exact target to
            // disappear once and then return before releasing the restore
            // lease to another session.
            if (transition_requested_ && !missing_after_request_)
                return UsbConfigurationRestoreAction::Wait;
            complete_ = true;
            return UsbConfigurationRestoreAction::Complete;
        }
        if (observation == UsbConfigurationObservation::Missing) {
            if (transition_requested_) missing_after_request_ = true;
            return UsbConfigurationRestoreAction::Wait;
        }
        if (observation == UsbConfigurationObservation::QuickTime &&
            !disable_requested_ &&
            (!transition_requested_ || missing_after_request_)) {
            disable_requested_ = true;
            transition_requested_ = true;
            missing_after_request_ = false;
            return UsbConfigurationRestoreAction::DisableQuickTime;
        }
        return UsbConfigurationRestoreAction::Wait;
    }

    [[nodiscard]] bool disable_requested() const noexcept {
        return disable_requested_;
    }

private:
    bool transition_requested_{};
    bool missing_after_request_{};
    bool disable_requested_{};
    bool complete_{};
};

} // namespace iPhoneMirror::capture::detail
