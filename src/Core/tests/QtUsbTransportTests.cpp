#include "Transport/QtUsbTransport.h"
#include "Protocol/QuickTimePacket.h"

#include <algorithm>
#include <array>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <deque>
#include <stdexcept>
#include <thread>

// Supply the entire libusb API used by QtUsbTransport.cpp in this executable.
// It does not link a USB runtime or enumerate/open any real device.
struct libusb_context { bool usbdk{}; };
struct libusb_device {};
struct libusb_device_handle {};

namespace {
int contexts{};
bool fail_next_init{};
libusb_context* stale_context{};
std::stop_source* cancel_lookup{};
int list_error{};
bool different_serial{};
bool two_devices{};
int other_opens{};
int restore_requests{};
int other_requests{};
int claimed_other{};
int serial_reads{};
bool delay_serial{};
int active_configuration{5};
std::uint8_t port{1};
libusb_device device;
libusb_device other_device;
libusb_device_handle handle;
libusb_device_handle other_handle;
libusb_device* devices[]{&device, nullptr};
libusb_device* pair_devices[]{&other_device, &device, nullptr};
struct Transfer { int result; std::vector<std::uint8_t> bytes; };
std::deque<Transfer> transfers;
int bulk_calls{};
int open_handles{};
int open_calls{};
int claims{};
int unexpected_calls{};
int missing_lists{};
int list_calls{};
int activation_requests{};
int activation_result{};
bool allow_activation{};
int open_error{};
int serial_error{};
bool has_serial_descriptor{true};
bool missing_quicktime_out{};
bool other_descriptor_disappears{};
int other_descriptor_reads{};

void require(bool value, const char* message) {
    if (!value) throw std::runtime_error(message);
}

libusb_config_descriptor* descriptor() {
    static std::array<libusb_endpoint_descriptor, 2> endpoints{};
    static libusb_interface_descriptor alternate{};
    static libusb_interface interface_group{};
    static libusb_config_descriptor configuration{};
    endpoints[0].bEndpointAddress = 0x81;
    endpoints[1].bEndpointAddress = 0x02;
    for (auto& endpoint : endpoints) {
        endpoint.bmAttributes = LIBUSB_TRANSFER_TYPE_BULK;
        endpoint.wMaxPacketSize = 512;
    }
    alternate.bInterfaceNumber = 3;
    alternate.bInterfaceClass = 0xff;
    alternate.bInterfaceSubClass = 0x2a;
    alternate.bNumEndpoints = missing_quicktime_out ? 1 : static_cast<std::uint8_t>(endpoints.size());
    alternate.endpoint = endpoints.data();
    interface_group.altsetting = &alternate;
    interface_group.num_altsetting = 1;
    configuration.bConfigurationValue = 5;
    configuration.bNumInterfaces = 1;
    configuration.interface = &interface_group;
    return &configuration;
}
} // namespace

extern "C" {
int LIBUSB_CALL libusb_init(libusb_context** result) {
    if (fail_next_init) { fail_next_init = false; return LIBUSB_ERROR_BUSY; }
    *result = new libusb_context{};
    ++contexts;
    return 0;
}
void LIBUSB_CALL libusb_exit(libusb_context* usb) { delete usb; --contexts; }
int LIBUSB_CALLV libusb_set_option(libusb_context* usb, libusb_option option, ...) {
    usb->usbdk = option == LIBUSB_OPTION_USE_USBDK;
    return 0;
}
ssize_t LIBUSB_CALL libusb_get_device_list(libusb_context* usb, libusb_device*** result) {
    ++list_calls;
    if (stale_context && usb != stale_context) {
        if (usb->usbdk != stale_context->usbdk || open_handles) ++unexpected_calls;
        if (different_serial) port = 2;
        if (cancel_lookup) cancel_lookup->request_stop();
        list_error = open_error = serial_error = missing_lists = 0;
        different_serial = false;
    }
    if (list_error) return list_error;
    if (missing_lists > 0) {
        --missing_lists;
        *result = devices + 1;
        return 0;
    }
    if (two_devices) { *result = pair_devices; return 2; }
    *result = devices; return 1;
}
void LIBUSB_CALL libusb_free_device_list(libusb_device**, int) {}
libusb_device* LIBUSB_CALL libusb_ref_device(libusb_device* value) { return value; }
void LIBUSB_CALL libusb_unref_device(libusb_device*) {}
std::uint8_t LIBUSB_CALL libusb_get_bus_number(libusb_device*) { return 1; }
std::uint8_t LIBUSB_CALL libusb_get_device_address(libusb_device*) { return 1; }
int LIBUSB_CALL libusb_get_port_numbers(libusb_device* value, std::uint8_t* ports, int count) {
    if (count < 1) return LIBUSB_ERROR_OVERFLOW;
    ports[0] = value == &other_device ? 1 : port; return 1;
}
int LIBUSB_CALL libusb_get_device_descriptor(libusb_device* value, libusb_device_descriptor* result) {
    if (value == &other_device && other_descriptor_disappears && ++other_descriptor_reads > 1)
        return LIBUSB_ERROR_NO_DEVICE;
    *result = {};
    result->idVendor = 0x05ac;
    result->idProduct = 0x1234;
    result->iSerialNumber = has_serial_descriptor ? 1 : 0;
    result->bNumConfigurations = 1;
    return 0;
}
int LIBUSB_CALL libusb_get_config_descriptor(libusb_device*, std::uint8_t,
    libusb_config_descriptor** result) { *result = descriptor(); return 0; }
void LIBUSB_CALL libusb_free_config_descriptor(libusb_config_descriptor*) {}
int LIBUSB_CALL libusb_open(libusb_device* value, libusb_device_handle** result) {
    if (value == &other_device) {
        *result = &other_handle; ++open_handles; ++other_opens; return 0;
    }
    if (open_error) return open_error;
    *result = &handle; ++open_handles; ++open_calls; return 0;
}
void LIBUSB_CALL libusb_close(libusb_device_handle*) { --open_handles; }
int LIBUSB_CALL libusb_get_configuration(libusb_device_handle*, int* value) { *value = active_configuration; return 0; }
int LIBUSB_CALL libusb_get_string_descriptor_ascii(libusb_device_handle* value, std::uint8_t,
    unsigned char* destination, int size) {
    ++serial_reads;
    if (delay_serial) std::this_thread::sleep_for(std::chrono::milliseconds(5100));
    if (serial_error) return serial_error;
    const std::string_view serial = different_serial || value == &other_handle ? "other" : "fixture";
    if (size < static_cast<int>(serial.size())) return LIBUSB_ERROR_OVERFLOW;
    std::memcpy(destination, serial.data(), serial.size());
    return static_cast<int>(serial.size());
}
int LIBUSB_CALL libusb_claim_interface(libusb_device_handle* value, int number) {
    if (value == &other_handle) ++claimed_other;
    if (number != 3) return LIBUSB_ERROR_NOT_FOUND;
    ++claims; return 0;
}
int LIBUSB_CALL libusb_release_interface(libusb_device_handle*, int) { --claims; return 0; }
int LIBUSB_CALL libusb_set_configuration(libusb_device_handle*, int) {
    ++unexpected_calls; return LIBUSB_ERROR_NOT_SUPPORTED;
}
int LIBUSB_CALL libusb_set_interface_alt_setting(libusb_device_handle*, int, int) {
    ++unexpected_calls; return LIBUSB_ERROR_NOT_SUPPORTED;
}
int LIBUSB_CALL libusb_clear_halt(libusb_device_handle*, unsigned char) {
    ++unexpected_calls; return LIBUSB_ERROR_NOT_SUPPORTED;
}
int LIBUSB_CALL libusb_control_transfer(libusb_device_handle* target, std::uint8_t, std::uint8_t request,
    std::uint16_t value, std::uint16_t index, unsigned char*, std::uint16_t, unsigned int) {
    if (target == &other_handle) ++other_requests;
    if (request == 0x52 && !value && !index) { ++restore_requests; return 0; }
    if (allow_activation && request == 0x52 && !value && index == 2) {
        ++activation_requests;
        return activation_result;
    }
    ++unexpected_calls; return LIBUSB_ERROR_NOT_SUPPORTED;
}
const char* LIBUSB_CALL libusb_error_name(int) { return "test USB result"; }
const libusb_version* LIBUSB_CALL libusb_get_version() { return nullptr; }
int LIBUSB_CALL libusb_bulk_transfer(libusb_device_handle* value, unsigned char endpoint,
    unsigned char* destination, int length, int* transferred, unsigned int timeout) {
    ++bulk_calls;
    if (value != &handle || endpoint != 0x81 || timeout != 25 || transfers.empty()) {
        ++unexpected_calls;
        *transferred = 0;
        return LIBUSB_ERROR_OTHER;
    }
    const auto transfer = std::move(transfers.front());
    transfers.pop_front();
    if (length < 0 || transfer.bytes.size() > static_cast<std::size_t>(length)) {
        ++unexpected_calls;
        *transferred = 0;
        return LIBUSB_ERROR_OVERFLOW;
    }
    std::ranges::copy(transfer.bytes, destination);
    *transferred = static_cast<int>(transfer.bytes.size());
    return transfer.result;
}
} // extern "C"

// Model serial and topology selection without linking the libusb0 backend.
namespace iPhoneMirror::transport {
bool apple_usb_serial_equal(std::string_view left, std::string_view right) noexcept {
    return left == right;
}
AppleUsbIdentity make_apple_usb_identity(const AppleUsbDevice& value) noexcept {
    return {.serial = value.serial, .topology_id = value.topology_id};
}
AppleUsbSelection select_apple_usb_device(std::span<const AppleUsbDevice> values,
    const AppleUsbIdentity& identity, bool) noexcept {
    for (std::size_t i{}; i < values.size(); ++i)
        if (!identity.serial.empty() && values[i].serial == identity.serial)
            return {.index = i, .match_kind = AppleUsbMatchKind::Serial};
    for (std::size_t i{}; i < values.size(); ++i)
        if (!identity.topology_id.empty() && identity.topology_id == values[i].topology_id &&
            values[i].serial.empty())
            return {.index = i, .match_kind = AppleUsbMatchKind::Topology};
    return {};
}
bool apple_usb_candidate_in_scope(std::string_view topology,
    const AppleUsbIdentity& id) noexcept { return !id.serial.empty() || topology == id.topology_id; }
UsbEndpointSet select_best_quicktime_endpoints(std::span<const UsbEndpointSet> values) noexcept {
    return values.empty() ? UsbEndpointSet{} : values.front();
}
UsbEndpointSet conventional_quicktime_endpoints(const AppleUsbIdentity&) noexcept {
    ++unexpected_calls; return {};
}
} // namespace iPhoneMirror::transport

namespace {
void test_reenumerated_identity() {
    using namespace iPhoneMirror::transport;
    QtUsbContext usb(true);
    AppleUsbIdentity id{.serial = "fixture", .topology_id = "1:1"};
    // An unrelated phone now owns the original port. The original phone is
    // still attached to the same PC, on a different port with the same PID.
    port = 2;
    two_devices = true;
    auto observed = usb.find_apple_device(id, true);
    auto connection = QtUsbConnection::open_quicktime(usb, id);
    connection.close();
    const bool restored = QtUsbConnection::disable_quicktime_configuration(usb, id);
    require(observed && observed->serial == id.serial && observed->topology_id == "1:2" &&
        !claimed_other && restored && restore_requests == 1 && !other_requests,
        "a replacement on the old port must not receive the stream or the restore command");
    require(serial_reads == 6 && open_calls == 3 && other_opens == 3,
        "lookup must reuse the verified handle for the claim and the control request");
    id.topology_id = "1:2";
    auto direct = QtUsbConnection::open_quicktime(usb, id);
    direct.close();
    require(other_opens == 3, "an exact match on the known port must not probe the second phone");
    id.topology_id = "1:1";
    require(open_handles == 0 && !claims && !unexpected_calls, "reconnect leaked a handle");
    two_devices = false;
    port = 1;
    for (const bool unreadable : {false, true}) {
        different_serial = !unreadable;
        serial_error = unreadable ? LIBUSB_ERROR_IO : 0;
        bool opened{}, disabled{};
        try { opened = QtUsbConnection::open_quicktime(usb, id).valid(); }
        catch (const std::runtime_error&) {}
        try { disabled = QtUsbConnection::disable_quicktime_configuration(usb, id); }
        catch (const std::runtime_error&) {}
        require(!opened && !disabled && restore_requests == 1 && !open_handles && !claims,
            "a wrong or unreadable serial must not authorize a claim or restore");
    }
    different_serial = false;
    serial_error = 0;
}

void test_usbdk_reenumeration() {
    using namespace iPhoneMirror::transport;
    QtUsbContext usb(true);
    AppleUsbIdentity id{.serial = "fixture", .topology_id = "1:1"};
    const auto opens = open_calls;
    const auto reads = serial_reads;
    missing_quicktime_out = true;
    for (int i = 0; i < 3; ++i)
        require(!usb.find_apple_device(id, true), "partial interface must not be ready");
    require(open_calls == opens && serial_reads == reads && !open_handles,
        "UsbDk must not open a device still missing the QuickTime endpoint pair");
    auto normal = usb.find_apple_device(id);
    require(normal && !normal->quicktime_configuration && open_calls == opens + 1,
        "normal preflight and restore must still identify a phone without QuickTime");
    missing_quicktime_out = false;
    active_configuration = 0;
    auto pending = usb.find_apple_device(id, true);
    require(pending && !pending->quicktime_active(), "descriptor alone must not authorize capture");
    active_configuration = 5;
    different_serial = true;
    require(!usb.find_apple_device(id, true), "an unrelated phone must not match by port");
    different_serial = false;
    auto ready = usb.find_apple_device(id, true);
    require(ready && ready->quicktime_active() && open_calls == opens + 4 && !open_handles,
        "the returning phone must use one verified handle per probe");

    // CaptureSession waits after observing readiness. The endpoints may
    // disappear again before the separate stream open.
    missing_quicktime_out = true;
    bool rejected{};
    try { (void)QtUsbConnection::open_quicktime(usb, id); }
    catch (const std::runtime_error& error) {
        rejected = std::string_view(error.what()).find("QuickTime endpoints") != std::string_view::npos;
    }
    require(rejected && open_calls == opens + 4 && !open_handles && !claims,
        "strict UsbDk stream open must reject a vanished endpoint pair before opening");
    missing_quicktime_out = false;

    // The old port now belongs to a phone that disconnects during probing.
    two_devices = other_descriptor_disappears = true;
    port = 2;
    auto moved = usb.find_apple_device(id, true);
    require(other_descriptor_reads > 1 && moved && moved->topology_id == "1:2" &&
        moved->quicktime_active() && !open_handles,
        "a disappearing candidate must not hide a verified phone on another port");
    two_devices = other_descriptor_disappears = false;
    port = 1;
}

void test_stale_activation_state() {
    using namespace iPhoneMirror::transport;
    QtUsbContext usb(false);
    AppleUsbIdentity id{.serial = "fixture", .topology_id = "1:1"};
    const auto restores = restore_requests;
    active_configuration = 1; // The old configuration 5 descriptor is still listed.
    bool opened{};
    try { opened = QtUsbConnection::open_quicktime(usb, id).valid(); }
    catch (const std::runtime_error&) {}
    (void)QtUsbConnection::disable_quicktime_configuration(usb, id);
    allow_activation = true;
    delay_serial = true;
    bool expired{};
    try { (void)QtUsbConnection::enable_quicktime_configuration(usb, id); }
    catch (const std::runtime_error& error) {
        expired = std::string_view(error.what()).find("timeout") != std::string_view::npos;
    }
    delay_serial = false;
    active_configuration = 5;
    const auto active = QtUsbConnection::enable_quicktime_configuration(usb, id);
    require(active.already_active && !active.acknowledged && !activation_requests,
        "a phone that activated while waiting must not receive another vendor request");
    allow_activation = false;
    if (opened || restore_requests != restores || !expired || activation_requests)
        std::fprintf(stderr, "stale_claim=%d redundant_restore=%d late_activation=%d\n",
            opened, restore_requests - restores, activation_requests);
    require(!opened && restore_requests == restores && expired && !activation_requests &&
        !open_handles && !claims, "stale configuration or timed-out lookup was used");
}

void test_activation_after_preflight() {
    using namespace iPhoneMirror::transport;
    QtUsbContext usb(true);
    AppleUsbIdentity id{.serial = "fixture", .topology_id = "1:1"};
    allow_activation = true;
    active_configuration = 1;
    missing_lists = 2;
    require(QtUsbConnection::enable_quicktime_configuration(usb, id).acknowledged &&
        list_calls == 3 && activation_requests == 1 && open_calls == 1 && open_handles == 0,
        "a brief UsbDk enumeration gap must recover with one activation");
    activation_result = LIBUSB_ERROR_NO_DEVICE;
    require(!QtUsbConnection::enable_quicktime_configuration(usb, id).acknowledged &&
        list_calls == 4 && activation_requests == 2 && open_handles == 0,
        "disconnect during activation must not repeat the control transfer");
    std::stop_source cancelled;
    cancelled.request_stop();
    bool stopped{};
    try { (void)QtUsbConnection::enable_quicktime_configuration(usb, id, cancelled.get_token()); }
    catch (const std::runtime_error&) { stopped = true; }
    require(stopped && list_calls == 4 && activation_requests == 2, "cancel before enumeration");
    auto expect_failure = [&](std::string_view reason, std::string_view results) {
        const int before = list_calls;
        try { (void)QtUsbConnection::enable_quicktime_configuration(usb, id); }
        catch (const std::runtime_error& error) {
            const std::string message = error.what();
            require(message.starts_with("usb_activation_lookup reason=" + std::string(reason) +
                " attempts=9 results=" + std::string(results)), "wrong activation lookup diagnostic");
            require(message.find("fixture") == std::string::npos &&
                message.find("other") == std::string::npos && message.find("1:1") == std::string::npos,
                "activation diagnostics must not include identifiers");
            require(list_calls == before + 9 && activation_requests == 2 && open_handles == 0 && contexts == 1,
                "failed lookup must stop without activating a replacement or leaking handles");
            return;
        }
        throw std::runtime_error("activation unexpectedly succeeded");
    };
    id.serial = "other";
    expect_failure("mismatch", "mismatch:0");
    id.serial = "fixture";
    missing_lists = 9;
    expect_failure("missing", "missing:0");
    missing_lists = 2;
    open_error = LIBUSB_ERROR_BUSY;
    expect_failure("busy", "missing:0,missing:0,busy:-6,busy:-6,busy:-6");
    id.topology_id = "1:2";
    expect_failure("missing", "missing:0");
    id.topology_id = "1:1";
    open_error = LIBUSB_ERROR_ACCESS;
    expect_failure("open_failed", "open_failed:-3");
    open_error = 0;
    serial_error = LIBUSB_ERROR_IO;
    expect_failure("serial_read", "serial_read:-1");
    serial_error = LIBUSB_ERROR_NO_DEVICE;
    expect_failure("missing", "missing:-4");
    serial_error = 0;
    has_serial_descriptor = false;
    expect_failure("serial_read", "serial_read:0");
    has_serial_descriptor = true;
    allow_activation = false;
}

void test_activation_recovery() {
    using namespace iPhoneMirror::transport;
    QtUsbContext usb(true);
    AppleUsbIdentity id{.serial = "fixture", .topology_id = "1:1"};
    allow_activation = true;
    activation_result = 0;
    stale_context = usb.native();
    auto recover = [&](std::string_view reason, std::string_view expected_port = "1:1") {
        const auto before = activation_requests;
        const auto result = QtUsbConnection::enable_quicktime_configuration(usb, id);
        require(result.acknowledged && result.attempts == 6 && result.verified_topology == expected_port &&
            result.lookup_failures.starts_with(reason) && activation_requests == before + 1 &&
            open_handles == 0 && contexts == 1 && !unexpected_calls,
            "refresh must retain the backend, verify the original phone and activate only once");
    };
    open_error = LIBUSB_ERROR_BUSY;
    recover("busy:-6");
    serial_error = LIBUSB_ERROR_IO;
    recover("serial_read:-1");
    missing_lists = 20;
    recover("missing:0");
    open_error = LIBUSB_ERROR_IO;
    recover("open_failed:-1");
    list_error = LIBUSB_ERROR_TIMEOUT;
    recover("open_failed:-7");
    different_serial = true;
    recover("mismatch:0", "1:2");
    port = 1;

    const auto before = activation_requests;
    std::stop_source stop;
    cancel_lookup = &stop;
    missing_lists = 20;
    bool cancelled{};
    try { (void)QtUsbConnection::enable_quicktime_configuration(usb, id, stop.get_token()); }
    catch (const std::runtime_error& error) { cancelled = std::string_view(error.what()) == "USB activation cancelled"; }
    require(cancelled && activation_requests == before && open_handles == 0 && contexts == 1,
        "stop during refresh must prevent activation");
    cancel_lookup = nullptr;
    stale_context = nullptr;
    fail_next_init = true;
    missing_lists = 5;
    const auto fallback = QtUsbConnection::enable_quicktime_configuration(usb, id);
    require(fallback.acknowledged && fallback.attempts == 6 &&
        fallback.lookup_failures.ends_with("refresh:-6") && activation_requests == before + 1 &&
        open_handles == 0 && contexts == 1, "a failed refresh must leave the original context usable");
    id.serial.clear();
    bool refused{};
    try { (void)QtUsbConnection::enable_quicktime_configuration(usb, id); }
    catch (const std::runtime_error&) { refused = true; }
    require(refused && activation_requests == before + 1, "a port alone must never authorize activation");
    allow_activation = false;
    active_configuration = 5;
}

void test_partial_timeout_preserves_packet_framing() {
    using namespace iPhoneMirror;
    transport::QtUsbContext usb(false);
    auto connection = transport::QtUsbConnection::open_quicktime(usb,
        transport::AppleUsbIdentity{.serial = "fixture", .topology_id = "1:1"});
    const auto ping = quicktime::make_ping();
    const auto need = quicktime::make_need(0x12345678);
    std::vector<std::uint8_t> bytes = ping;
    bytes.insert(bytes.end(), need.begin(), need.end());
    transfers.push_back({LIBUSB_ERROR_TIMEOUT, {bytes.begin(), bytes.begin() + 5}});
    transfers.push_back({LIBUSB_ERROR_TIMEOUT, {}});
    transfers.push_back({LIBUSB_SUCCESS, {bytes.begin() + 5, bytes.end()}});
    quicktime::StreamDecoder decoder;
    std::array<std::uint8_t, 64> buffer{};
    const auto first = connection.read(buffer, 25);
    require(first == 5, "return bytes consumed by a timed-out bulk read");
    require(decoder.push(std::span(buffer).first(first)).empty(),
        "buffer the partial first packet");
    require(connection.read(buffer, 25) == 0, "zero-byte timeout remains no data");
    const auto final = connection.read(buffer, 25);
    const auto packets = decoder.push(std::span(buffer).first(final));
    require(packets.size() == 2 && packets[0].kind == quicktime::PacketKind::Ping &&
        packets[1].subtype == quicktime::fourcc('n', 'e', 'e', 'd') &&
        packets[1].clock_ref == 0x12345678 && decoder.buffered_bytes() == 0,
        "preserve QuickTime stream framing across partial timeout and retry");

    // A full packet can also be delivered together with a timeout result.
    transfers.push_back({LIBUSB_ERROR_TIMEOUT, ping});
    require(decoder.push(std::span(buffer).first(connection.read(buffer, 25))).size() == 1,
        "decode a complete packet delivered by a timed-out transfer");
    transfers.push_back({LIBUSB_SUCCESS, {}});
    require(connection.read(buffer, 25) == 0, "empty successful reads remain empty");
    transfers.push_back({LIBUSB_ERROR_NO_DEVICE, {1, 2}});
    bool disconnected{};
    try { (void)connection.read(buffer, 25); }
    catch (const transport::UsbError& error) { disconnected = error.code() == LIBUSB_ERROR_NO_DEVICE; }
    require(disconnected, "non-timeout USB errors still fail capture");
    const auto calls_before_invalid_read = bulk_calls;
    bool invalid{};
    try { (void)connection.read({}, 25); }
    catch (const std::invalid_argument&) { invalid = true; }
    require(invalid && bulk_calls == calls_before_invalid_read,
        "reject an empty destination before calling libusb");
    connection.close();
    require(open_handles == 0 && claims == 0 && transfers.empty() && unexpected_calls == 0,
        "release all fake USB resources without unplanned device operations");
}
} // namespace

int main() {
    try {
        test_reenumerated_identity();
        test_usbdk_reenumeration();
        test_stale_activation_state();
        list_calls = open_calls = 0;
        test_activation_after_preflight();
        test_activation_recovery();
        test_partial_timeout_preserves_packet_framing();
        std::puts("QuickTime USB transport tests passed.");
        return 0;
    } catch (const std::exception& error) {
        std::fprintf(stderr, "FAIL: %s\n", error.what());
        return 1;
    }
}
