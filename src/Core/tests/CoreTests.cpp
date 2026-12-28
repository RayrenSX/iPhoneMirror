#include "Transport/UsbMuxClient.h"
#include "Audio/WasapiRenderer.h"
#include "Media/CoreMedia.h"
#include "Media/H264.h"
#include "Media/MediaFoundationDecoder.h"
#include "Media/DecoderFallback.h"
#include "Media/BundledH264Decoder.h"
#include "Avc444Fixture.h"
#include "Protocol/Plist.h"
#include "Protocol/QuickTimePacket.h"
#include "Protocol/QuickTimeSession.h"
#include "Transport/AppleUsbIdentityCache.h"
#include "Transport/LibUsb0Transport.h"
#include "Transport/LibUsb0Readiness.h"
#include "Transport/QtUsbTransport.h"
#include "Capture/CaptureSession.h"
#include "Capture/BundledDecoderCadence.h"
#include "Capture/BundledDecoderLoad.h"
#include "Capture/PreviewAudioSync.h"
#include "Capture/UsbDisplaySize.h"
#include "Capture/UsbOrientationMonitor.h"
#include "Capture/WirelessCaptureSession.h"
#include "Device/AppleUsbDiscovery.h"
#include "Device/DeviceManager.h"
#include "Renderer/D3D11PreviewRenderer.h"
#include "Renderer/FrameInterpolation.h"
#include "Logging.h"
#include "IpcProtocol.h"
#include "iPhoneMirror/CoreApi.h"

#include <Windows.h>
#include <lusb0_usb.h>
#include <d3d11_1.h>
#include <dxgi1_2.h>
#include <wrl/client.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <exception>
#include <filesystem>
#include <fstream>
#include <future>
#include <iostream>
#include <limits>
#include <memory>
#include <span>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

namespace iPhoneMirror::capture {

struct WirelessReceiverHubTestAccess {
    static void handle(WirelessReceiverHub& hub,
        const wireless::MessageHeader& header, const std::vector<std::uint8_t>& payload = {}) {
        hub.handle_message(header, payload);
    }

    static bool connected(const WirelessReceiverHub& hub, std::wstring_view id) {
        std::scoped_lock lock(hub.mutex_);
        const auto found = hub.clients_.find(id);
        return found != hub.clients_.end() && found->second->connected();
    }

    static float remote_volume(const WirelessReceiverHub& hub,
        std::wstring_view id) {
        std::scoped_lock lock(hub.mutex_);
        const auto found = hub.clients_.find(id);
        if (found == hub.clients_.end())
            throw std::runtime_error("wireless test client is missing");
        return found->second->remote_audio_volume_.load(
            std::memory_order_relaxed);
    }
};

} // namespace iPhoneMirror::capture

namespace {

int failures{};

std::vector<std::uint8_t> read_fixture(const char* path) {
    std::ifstream stream(path, std::ios::binary);
    if (!stream) throw std::runtime_error(std::string("cannot open fixture: ") + path);
    return {std::istreambuf_iterator<char>(stream), std::istreambuf_iterator<char>()};
}

iPhoneMirror::quicktime::Packet decode_framed(const std::vector<std::uint8_t>& bytes) {
    iPhoneMirror::quicktime::StreamDecoder decoder;
    const auto packets = decoder.push(bytes);
    if (packets.size() != 1) throw std::runtime_error("fixture does not contain exactly one framed packet");
    return packets.front();
}

void check(bool condition, const char* message) {
    if (!condition) {
        ++failures;
        std::cerr << "FAIL: " << message << '\n';
    }
}

bool contains_ascii(const std::vector<std::uint8_t>& bytes, std::string_view value) {
    return std::search(bytes.begin(), bytes.end(), value.begin(), value.end()) != bytes.end();
}

std::vector<std::uint8_t> initial_hpd1(iPhoneMirror::quicktime::SessionOptions options) {
    using namespace iPhoneMirror::quicktime;
    SessionProtocol session(options);
    (void)session.process(decode_framed(make_ping()));
    const auto event = session.process(decode_framed(
        read_fixture("fixtures/quicktime_video_hack/cwpa-request1")));
    if (event.outbound.empty()) throw std::runtime_error("CWPA did not produce HPD1");
    return event.outbound.front();
}

template <typename Function>
void check_throws(Function&& function, const char* message) {
    try {
        function();
        check(false, message);
    } catch (...) {
    }
}

void test_plist() {
    const std::string xml = R"(<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>DeviceList</key><array><dict>
    <key>DeviceID</key><integer>7</integer>
    <key>Properties</key><dict>
      <key>SerialNumber</key><string>00008120-A&amp;B</string>
      <key>ConnectionType</key><string>USB</string>
    </dict>
  </dict></array>
  <key>Enabled</key><true/>
</dict></plist>)";
    const auto root = iPhoneMirror::plist::parse_xml(xml);
    check(root.type == iPhoneMirror::plist::Type::Dictionary, "plist root dictionary");
    check(root.find("Enabled") && root.find("Enabled")->bool_or(), "plist boolean");
    const auto* devices = root.find("DeviceList");
    check(devices && devices->array.size() == 1, "plist array");
    const auto* properties = devices->array.front().find("Properties");
    check(properties && properties->find("SerialNumber")->string_or() == "00008120-A&B", "plist XML entity");

    const auto round_trip = iPhoneMirror::plist::parse_xml(iPhoneMirror::plist::to_xml(root));
    check(round_trip.find("Enabled")->bool_or(), "plist serialization round trip");

    check_throws([] {
        (void)iPhoneMirror::plist::parse_xml("<integer/>");
    }, "empty plist integer rejected");
    check_throws([] {
        (void)iPhoneMirror::plist::parse_xml("<real></real>");
    }, "empty plist real rejected");
    check_throws([] {
        (void)iPhoneMirror::plist::parse_xml("<string>&#xD800;</string>");
    }, "surrogate XML entity rejected");
    check_throws([] {
        (void)iPhoneMirror::plist::parse_xml("<string>&#x110000;</string>");
    }, "out-of-range XML entity rejected");

    const auto nested = [](int count, bool mixed) {
        std::string value = "<true/>";
        for (int i = 0; i < count; ++i) {
            value = mixed && i % 2 ? "<dict><key>x</key>" + value + "</dict>"
                                  : "<array>" + value + "</array>";
        }
        return value;
    };
    for (bool mixed : {false, true}) {
        (void)iPhoneMirror::plist::parse_xml(nested(127, mixed));
        for (const auto& wrapper : {std::string{}, std::string{"<plist>"}}) {
            try {
                (void)iPhoneMirror::plist::parse_xml(wrapper + nested(128, mixed) +
                    (wrapper.empty() ? "" : "</plist>"));
                check(false, "excessive plist nesting must be rejected");
            } catch (const iPhoneMirror::plist::ParseError&) {
                // A recoverable parser error, never a stack overflow.
            }
        }
    }
    check_throws([&] {
        (void)iPhoneMirror::plist::parse_xml(nested(10000, false));
    }, "small deeply nested payload is safely rejected");
}

void test_quicktime_framing() {
    const auto ping = iPhoneMirror::quicktime::make_ping();
    const std::vector<std::uint8_t> captured_ping{
        0x10, 0x00, 0x00, 0x00, 0x67, 0x6e, 0x69, 0x70,
        0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00,
    };
    check(ping == captured_ping, "PING matches reference wire bytes");
    iPhoneMirror::quicktime::StreamDecoder decoder;
    auto packets = decoder.push(std::span(ping).first(3));
    check(packets.empty() && decoder.buffered_bytes() == 3, "fragmented header retained");
    packets = decoder.push(std::span(ping).subspan(3, 5));
    check(packets.empty(), "fragmented payload retained");
    packets = decoder.push(std::span(ping).subspan(8));
    check(packets.size() == 1, "fragmented ping assembled");
    check(packets.front().kind == iPhoneMirror::quicktime::PacketKind::Ping, "ping classified");

    const std::uint64_t clock = 0x0102030405060708ULL;
    const auto need = iPhoneMirror::quicktime::make_need(clock);
    check(need[4] == 0x6e && need[5] == 0x79 && need[6] == 0x73 && need[7] == 0x61,
        "ASYN uses reference wire byte order");
    check(need[16] == 0x64 && need[17] == 0x65 && need[18] == 0x65 && need[19] == 0x6e,
        "NEED uses reference wire byte order");
    packets = decoder.push(need);
    check(packets.size() == 1 && packets.front().subtype == iPhoneMirror::quicktime::fourcc('n', 'e', 'e', 'd'), "NEED subtype");
    check(packets.front().clock_ref == clock, "NEED clock reference");

    const std::vector<std::uint8_t> invalid{1, 0, 0, 0};
    check_throws([&] { (void)decoder.push(invalid); }, "invalid QuickTime length rejected");

    std::vector<std::uint8_t> stream = ping;
    stream.insert(stream.end(), need.begin(), need.end());
    stream.insert(stream.end(), ping.begin(), ping.end());
    for (std::size_t split = 0; split <= stream.size(); ++split) {
        decoder.reset();
        auto assembled = decoder.push(std::span(stream).first(split));
        check(decoder.push({}).empty(), "empty USB read preserves incomplete state");
        auto remainder = decoder.push(std::span(stream).subspan(split));
        for (auto& packet : remainder) assembled.push_back(std::move(packet));
        check(assembled.size() == 3 && decoder.buffered_bytes() == 0,
            "coalesced packets survive every header/payload split");
        if (assembled.size() == 3)
            check(assembled[0].payload == std::vector<std::uint8_t>(ping.begin() + 4, ping.end()) &&
                assembled[1].clock_ref == clock &&
                assembled[2].payload == assembled[0].payload,
                "fragment assembly preserves packet order and contents");
    }
    decoder.reset();
    std::size_t assembled_count{};
    for (const auto byte : stream)
        assembled_count += decoder.push(std::span(&byte, 1)).size();
    check(assembled_count == 3 && decoder.buffered_bytes() == 0,
        "one-byte USB fragments assemble without losing packet boundaries");
    auto owned_packet = decoder.push(stream);
    std::fill(stream.begin(), stream.end(), std::uint8_t{0});
    check(owned_packet.front().payload ==
        std::vector<std::uint8_t>(ping.begin() + 4, ping.end()),
        "complete packets own bytes independently of the USB read buffer");
    for (const auto bad_length : {0U, 7U, iPhoneMirror::quicktime::StreamDecoder::MaxPacketBytes + 1U}) {
        const std::array<std::uint8_t, 4> header{
            static_cast<std::uint8_t>(bad_length),
            static_cast<std::uint8_t>(bad_length >> 8U),
            static_cast<std::uint8_t>(bad_length >> 16U),
            static_cast<std::uint8_t>(bad_length >> 24U)};
        (void)decoder.push(std::span(header).first(3));
        check_throws([&] { (void)decoder.push(std::span(header).last(1)); },
            "fragmented invalid length rejected before retaining payload");
        check(decoder.buffered_bytes() == 0 && decoder.push(ping).size() == 1,
            "invalid length clears decoder state for the next valid packet");
    }
}

void test_gpu_frame_readback() {
    using Microsoft::WRL::ComPtr;
    using namespace iPhoneMirror::media;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    const auto created = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE,
        nullptr, D3D11_CREATE_DEVICE_VIDEO_SUPPORT, nullptr, 0,
        D3D11_SDK_VERSION, &device, nullptr, &context);
    if (FAILED(created)) {
        std::cout << "SKIP GPU readback: hardware D3D11 device unavailable\n";
        return;
    }
    struct Case { UINT width; UINT height; PixelFormat format; };
    for (const auto test : {Case{64, 48, PixelFormat::Nv12},
            Case{128, 64, PixelFormat::Nv12}, Case{128, 64, PixelFormat::P010},
            Case{64, 48, PixelFormat::Nv12}}) {
        const auto row_bytes = test.width * (test.format == PixelFormat::P010 ? 2U : 1U);
        D3D11_TEXTURE2D_DESC description{};
        description.Width = test.width;
        description.Height = test.height;
        description.MipLevels = description.ArraySize = description.SampleDesc.Count = 1;
        description.Format = test.format == PixelFormat::P010 ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12;
        description.Usage = D3D11_USAGE_DEFAULT;
        description.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        description.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE |
            D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;
        ComPtr<ID3D11Texture2D> texture;
        if (FAILED(device->CreateTexture2D(&description, nullptr, &texture))) {
            std::cout << "SKIP GPU readback format: " << pixel_format_name(test.format) << '\n';
            continue;
        }
        ComPtr<IDXGIKeyedMutex> mutex;
        ComPtr<IDXGIResource1> resource;
        if (FAILED(texture.As(&mutex)) || FAILED(texture.As(&resource)))
            throw std::runtime_error("GPU readback fixture cannot share texture");
        auto shared = std::make_shared<DecodedFrame::SharedGpuFrame>();
        HANDLE handle{};
        if (FAILED(resource->CreateSharedHandle(nullptr,
                DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, nullptr, &handle)))
            throw std::runtime_error("GPU readback fixture cannot create shared handle");
        shared->shared_handle = handle;
        shared->width = test.width;
        shared->height = test.height;
        shared->pixel_format = test.format;
        std::vector<std::uint8_t> pixels(static_cast<std::size_t>(row_bytes) * test.height * 3U / 2U);
        for (std::uint8_t iteration = 0; iteration < 3; ++iteration) {
            for (UINT row = 0; row < test.height * 3U / 2U; ++row)
                std::fill_n(pixels.data() + static_cast<std::size_t>(row) * row_bytes,
                    row_bytes, static_cast<std::uint8_t>(row + iteration * 31));
            if (mutex->AcquireSync(iteration == 0 ? 0 : 1, 1000) != WAIT_OBJECT_0)
                throw std::runtime_error("GPU readback fixture mutex timed out");
            context->UpdateSubresource(texture.Get(), 0, nullptr, pixels.data(), row_bytes, 0);
            if (FAILED(mutex->ReleaseSync(1)))
                throw std::runtime_error("GPU readback fixture mutex release failed");
            DecodedFrame frame;
            frame.width = test.width;
            frame.height = test.height;
            frame.pixel_format = test.format;
            frame.gpu_frame = shared;
            if (iteration == 1) {
                frame.height += 2;
                check(!detail::materialize_gpu_frame(frame),
                    "GPU readback rejects inconsistent texture dimensions");
                frame.height = test.height;
            }
            const auto success = detail::materialize_gpu_frame(frame);
            check(success, "GPU readback succeeds after reuse, resize, and format changes");
            if (!success) continue;
            bool matching = frame.stride >= static_cast<std::int32_t>(row_bytes);
            for (UINT row = 0; matching && row < test.height * 3U / 2U; ++row) {
                const auto* actual = frame.nv12.data() + static_cast<std::size_t>(row) * frame.stride;
                matching = std::equal(actual, actual + row_bytes,
                    pixels.data() + static_cast<std::size_t>(row) * row_bytes);
            }
            check(matching, "GPU readback retains luma/chroma rows without stale pixels");
        }
    }
}

void test_h264() {
    const auto high444 = iPhoneMirror::h264::sample_format_from_sps(avc444_fixture::sps);
    check(high444 && high444->chroma_format == 3 && high444->bit_depth_luma == 8 &&
        high444->bit_depth_chroma == 8, "High 4:4:4 SPS exposes the unsupported MFT input format");
    check(!iPhoneMirror::h264::sample_format_from_sps(
        std::span(avc444_fixture::sps).first(4)), "truncated high-profile SPS rejected");
    const std::array<std::uint8_t, 4> baseline_sps{0x67, 66, 0, 30};
    const auto baseline = iPhoneMirror::h264::sample_format_from_sps(baseline_sps);
    check(baseline && baseline->chroma_format == 1 && baseline->bit_depth_luma == 8,
        "baseline AVC keeps the existing 4:2:0 decoder path");
    const std::vector<std::uint8_t> avcc{
        0, 0, 0, 3, 0x65, 0xaa, 0xbb,
        0, 0, 0, 2, 0x41, 0xcc,
    };
    const auto annex_b = iPhoneMirror::h264::avcc_to_annex_b(avcc);
    const std::vector<std::uint8_t> expected{
        0, 0, 0, 1, 0x65, 0xaa, 0xbb,
        0, 0, 0, 1, 0x41, 0xcc,
    };
    check(annex_b == expected, "AVCC converted to Annex-B");
    check(iPhoneMirror::h264::slice_count_avcc(avcc, 4) == 2, "count only coded slices for decoder threading");
    const std::array<std::uint8_t, 6> single_slice{1, 0x67, 1, 0x68, 1, 0x65};
    check(iPhoneMirror::h264::slice_count_avcc(single_slice, 1) == 1, "SPS and PPS do not count as slices");
    check_throws([&] { (void)iPhoneMirror::h264::slice_count_avcc(std::span(single_slice).first(5), 1); },
        "incomplete slice header rejected");
    check(iPhoneMirror::h264::is_keyframe_avcc(avcc), "IDR detected as keyframe");
    check_throws([] {
        const std::vector<std::uint8_t> truncated{0, 0, 0, 8, 0x65};
        (void)iPhoneMirror::h264::avcc_to_annex_b(truncated);
    }, "truncated AVCC rejected");
}

void test_decoded_frame_rotation() {
    using namespace iPhoneMirror::media;
    using iPhoneMirror::coremedia::display_rotation_turns;
    check(display_rotation_turns(0) == 0U && display_rotation_turns(3) == 2U &&
        display_rotation_turns(4) == 1U && display_rotation_turns(7) == 3U,
        "QuickTime Home-screen orientation values map to verified pixel rotations");
    check(!display_rotation_turns(std::nullopt) && !display_rotation_turns(1) &&
        !display_rotation_turns(2) && !display_rotation_turns(5) &&
        !display_rotation_turns(6) && !display_rotation_turns(99),
        "missing and unverified orientations never guess a transform");
    for (const auto pixel_format : {PixelFormat::Nv12, PixelFormat::P010}) {
        const std::size_t component = pixel_format == PixelFormat::P010 ? 2 : 1;
        DecodedFrame original;
        original.width = 4;
        original.height = 2;
        original.stride = static_cast<std::int32_t>(8 * component); // padded input
        original.pixel_format = pixel_format;
        original.timestamp_100ns = 123456;
        original.nv12.assign(24 * component, 0xee);
        for (unsigned y = 0; y < 2; ++y)
            for (unsigned x = 0; x < 4; ++x)
                for (std::size_t b = 0; b < component; ++b)
                    original.nv12[y * original.stride + x * component + b] = static_cast<std::uint8_t>(y * 4 + x + 1);
        for (unsigned x = 0; x < 4; ++x)
            for (std::size_t b = 0; b < component; ++b)
                original.nv12[16 * component + x * component + b] = static_cast<std::uint8_t>(11 + x);
        for (unsigned turns = 1; turns <= 3; ++turns) {
            auto rotated = original;
            check(detail::rotate_decoded_frame(rotated, turns), "padded decoded frame rotates successfully");
            const unsigned expected_width = turns & 1 ? 2 : 4;
            const unsigned expected_height = turns & 1 ? 4 : 2;
            check(rotated.width == expected_width && rotated.height == expected_height &&
                rotated.timestamp_100ns == original.timestamp_100ns && rotated.pixel_format == pixel_format,
                "rotation preserves frame timestamp and pixel format while updating geometry");
            const std::array<std::array<unsigned, 8>, 3> luma{{
                {{5,1,6,2,7,3,8,4}}, {{8,7,6,5,4,3,2,1}}, {{4,8,3,7,2,6,1,5}}}};
            for (unsigned n = 0; n < 8; ++n)
                check(rotated.nv12[n * component] == luma[turns - 1][n],
                    "non-symmetric luma pattern has the expected clockwise rotation");
            check(detail::rotate_decoded_frame(rotated, 4 - turns), "inverse pixel rotation succeeds");
            for (unsigned y = 0; y < 2; ++y)
                for (unsigned x = 0; x < 4; ++x)
                    check(rotated.nv12[y * rotated.stride + x * component] == y * 4 + x + 1,
                        "inverse rotation restores every luma pixel");
            const auto uv_start = static_cast<std::size_t>(rotated.stride) * rotated.height;
            for (unsigned x = 0; x < 4; ++x)
                check(rotated.nv12[uv_start + x * component] == 11 + x,
                    "inverse rotation preserves UV sample ordering without swapping color channels");
        }
    }
    DecodedFrame invalid;
    invalid.width = 4; invalid.height = 2; invalid.stride = 4;
    check(!detail::rotate_decoded_frame(invalid, 1), "rotation rejects absent pixel planes");
    for (const auto pixel_format : {PixelFormat::Nv12, PixelFormat::P010}) {
        const std::size_t component = pixel_format == PixelFormat::P010 ? 2 : 1;
        DecodedFrame odd;
        odd.width = 3; odd.height = 5; odd.stride = static_cast<std::int32_t>(4 * component);
        odd.pixel_format = pixel_format;
        odd.nv12.resize(*detail::checked_video_buffer_size(3, 5, pixel_format), 0xee);
        for (unsigned y = 0; y < 5; ++y)
            for (unsigned x = 0; x < 3; ++x)
                odd.nv12[y * odd.stride + x * component] = static_cast<std::uint8_t>(y * 3 + x);
        for (unsigned n = 0; n < 12; ++n)
            odd.nv12[20 * component + n * component] = static_cast<std::uint8_t>(50 + n);
        const auto original = odd.nv12;
        std::vector<std::uint8_t> scratch(*detail::checked_video_buffer_size(5, 3, pixel_format), 0xff);
        const auto* reusable = scratch.data();
        check(detail::rotate_decoded_frame(odd, 1, &scratch) && odd.width == 5 && odd.height == 3 &&
            odd.stride == 6 * component, "odd physical panel axes use padded chroma without rounding luma dimensions");
        check(odd.nv12.data() == reusable && scratch == original, "rotation reuses independent storage");
        for (unsigned y = 0; y < odd.height; ++y)
            for (std::size_t byte = 0; byte < component; ++byte)
                check(odd.nv12[y * odd.stride + 5 * component + byte] == 0,
                    "reused odd-width luma padding is cleared");
        check(detail::rotate_decoded_frame(odd, 3, &scratch), "inverse odd-size rotation succeeds");
        for (unsigned y = 0; y < 5; ++y)
            for (unsigned x = 0; x < 3; ++x)
                check(odd.nv12[y * odd.stride + x * component] == original[y * 4 * component + x * component],
                    "odd-size automatic rotation preserves all visible pixels");
        for (unsigned n = 0; n < 12; ++n)
            check(odd.nv12[20 * component + n * component] == 50 + n,
                "odd-size inverse rotation preserves all interleaved UV pairs");

        DecodedFrame tiled;
        tiled.width = 39;
        tiled.height = 35;
        tiled.stride = static_cast<std::int32_t>(48 * component);
        tiled.pixel_format = pixel_format;
        tiled.nv12.resize(tiled.stride * (tiled.height + (tiled.height + 1) / 2));
        for (std::size_t i = 0; i < tiled.nv12.size(); ++i)
            tiled.nv12[i] = static_cast<std::uint8_t>(i * 29 + i / 7);
        for (const auto turns : {1U, 3U}) {
            auto rotated = tiled;
            const bool success = detail::rotate_decoded_frame(rotated, turns);
            check(success && rotated.width == tiled.height && rotated.height == tiled.width,
                "quarter-turn rotation handles full tiles and partial edges");
            if (!success) continue;
            for (const bool chroma : {false, true}) {
                const auto columns = chroma ? (tiled.width + 1) / 2 : tiled.width;
                const auto rows = chroma ? (tiled.height + 1) / 2 : tiled.height;
                const auto bytes = chroma ? component * 2 : component;
                const auto original_plane = tiled.nv12.data() + (chroma ? tiled.stride * tiled.height : 0);
                const auto rotated_plane = rotated.nv12.data() + (chroma ? rotated.stride * rotated.height : 0);
                bool exact = true;
                for (unsigned y = 0; y < rows; ++y) {
                    for (unsigned x = 0; x < columns; ++x) {
                        const auto dx = turns == 1 ? rows - 1 - y : y;
                        const auto dy = turns == 1 ? x : columns - 1 - x;
                        exact &= std::memcmp(original_plane + y * tiled.stride + x * bytes,
                            rotated_plane + dy * rotated.stride + dx * bytes, bytes) == 0;
                    }
                }
                check(exact, "quarter-turn rotation preserves every luma sample and UV pair");
            }
        }
    }
}

void test_system_orientation_timeline() {
    using namespace iPhoneMirror::capture::detail;
    using namespace std::chrono_literals;
    const auto start = OrientationTimeline::Clock::now();
    OrientationTimeline timeline;
    check(!timeline.at(start), "native direction is unavailable before first system observation");
    timeline.observe(2, start);
    timeline.observe(4, start + 100ms);
    timeline.observe(3, start + 200ms);
    check(timeline.at(start + 50ms) == 2U, "queued portrait frame retains the direction at receipt");
    check(timeline.at(start + 150ms) == 1U, "left landscape frame does not use a future system direction");
    check(timeline.at(start + 250ms) == 3U, "opposite landscape uses the verified SpringBoard transform");
    check(!timeline.at(start - 1ms) && !timeline.at(start + 4201ms),
        "future-only and genuinely stale direction observations cannot authorize native output");
    check(timeline.at(start + 1500ms) == 3U,
        "a brief SpringBoard interruption retains the last verified direction");
    timeline.observe(99, start + 300ms);
    timeline.observe(1, start + 50ms);
    check(timeline.at(start + 300ms) == 3U, "unknown or reordered system observations do not replace valid direction");
    check(springboard_rotation_turns(1) == 0U && !springboard_rotation_turns(0),
        "upright system portrait and unknown orientation are distinct");
    timeline.observe(4, start + 2300ms);
    check(timeline.at(start + 2200ms) == 3U && timeline.at(start + 2300ms) == 1U,
        "a reading after reconnect updates direction without rewriting previously received frames");
    timeline.record_failure();
    for (unsigned retry = 0; retry < 5; ++retry) {
        check(!timeline.retries_exhausted(), "the initial failure and fewer than five retries stay silent");
        timeline.record_failure();
    }
    check(timeline.retries_exhausted() && timeline.at(start + 3s) == 1U,
        "the fifth failed retry is reportable while the last good rotation remains usable");
    timeline.observe(1, start + 5s);
    timeline.record_failure();
    check(!timeline.retries_exhausted(), "a successful read resets the retry count");
    timeline.clear();
    check(!timeline.at(start + 2300ms), "stopping the device session revokes cached rotation");
    FastStreamReconnectGate native_idle;
    check(!native_idle.request_for_silence(60s, 10ms, true),
        "native static screen keeps its stream with live audio even after direction loss");
    check(native_idle.request_for_silence(60s, 3s, true),
        "native static-screen exemption never hides a simultaneous media outage");
    FastStreamReconnectGate ordinary;
    check(ordinary.request_for_silence(6s, 10ms),
        "ordinary B retains video-stall recovery even when its audio remains live");
}

void test_usb_orientation_warning() {
    using Warning = iPhoneMirror::capture::detail::UsbOrientationWarningState;
    using Notice = Warning::Notice;
    using namespace std::chrono_literals;
    const auto start = Warning::Clock::now();
    Warning warning;
    warning.update_observer(false, true, start);
    check(warning.notice(start + 8s) == Notice::None, "the warning waits for video");
    warning.observe_frame(false, start + 8s);
    check(warning.notice(start + 10s) == Notice::None, "slow startup with video gets a recovery grace period");
    check(warning.notice(start + 11s) == Notice::Banner, "persistent startup failure shows a banner");
    check(warning.notice(start + 19s) == Notice::None, "a persistent startup failure stops covering the preview");
    warning.update_observer(true, false, start + 20s);
    warning.update_observer(false, false, start + 21s);
    check(warning.notice(start + 23s) == Notice::None, "a new outage gets its own grace period");
    check(warning.notice(start + 24s) == Notice::Banner, "a later outage can show one banner again");
    warning.update_observer(true, false, start + 25s);
    check(warning.notice(start + 25s) == Notice::None,
        "the banner clears on a fresh system reading while the last video frame is static");

    warning.observe_frame(true, start + 26s);
    warning.update_observer(true, true, start + 28s);
    check(warning.notice(start + 28s) == Notice::None, "failed retries stay silent while direction is still fresh");
    warning.update_observer(false, true, start + 30s);
    check(warning.notice(start + 32s) == Notice::None, "exhausted retries still respect the outage grace period");
    check(warning.notice(start + 33s) == Notice::RetryExhausted, "a sustained outage can offer the mode switch");
    warning.update_observer(true, false, start + 34s);
    check(warning.notice(start + 34s) == Notice::None, "reading recovery closes the retry notice without a new frame");
}

void test_native_display_reconfigure_with_busy_audio() {
    using namespace iPhoneMirror;
    using namespace std::chrono_literals;
    capture::detail::DisplayReconfigureGate gate;
    quicktime::SessionProtocol protocol(quicktime::SessionOptions{.native_airplay = true});
    const auto release = protocol.begin_display_reconfigure(2360, 2360);
    check(release.size() == 1, "native reconfiguration begins by releasing the old display");
    const auto begin = capture::detail::DisplayReconfigureGate::Clock::now();
    gate.begin(begin);
    unsigned reattachments{};
    // Audio arrives every 20ms: no idle USB read and no RELS are needed for
    // the native HPD1 to be issued within its display-release deadline.
    for (unsigned packet = 0; packet < 150; ++packet) {
        const auto now = begin + 20ms * packet;
        if (gate.ready(now)) {
            const auto attach = protocol.complete_display_reconfigure();
            check(!attach.empty() && contains_ascii(attach.front(), "Stevenote") &&
                contains_ascii(attach.front(), "H264DecoderSupports444") &&
                contains_ascii(attach.front(), "DisplaySize"),
                "busy-audio reconfiguration retains the native B display and decoder capabilities");
            check(now == begin + 1200ms, "continuous transport traffic cannot postpone the release deadline");
            gate.finish();
            ++reattachments;
        }
    }
    check(reattachments == 1 && !gate.pending(), "native display reattaches once and accepts subsequent video");
    gate.begin(begin + 5s);
    gate.observe_release();
    check(gate.ready(begin + 5s), "a real RELS acknowledgment completes fallback without waiting for timeout");
    gate.finish();
    gate.observe_release();
    check(!gate.ready(begin + 10s), "late RELS cannot cause a duplicate display reattachment");
}

void test_queued_frame_orientation_metadata() {
    using namespace iPhoneMirror::capture::detail;
    using namespace std::chrono_literals;
    const auto received_at = OrientationTimeline::Clock::now();
    OrientationTimeline timeline;
    timeline.observe(2, received_at);
    VideoInputMetadataQueue inputs;
    inputs.push({100, received_at, timeline.at(received_at), true});
    inputs.push({200, received_at + 20ms, 1U, true});
    // While the decoder is delayed, live system direction keeps progressing
    // and the old history is evicted. The sample's saved direction must live
    // independently and must be selected by output PTS, not queue order.
    for (unsigned observation = 1; observation <= 130; ++observation)
        timeline.observe(3, received_at + observation * 100ms);
    check(!timeline.at(received_at), "test decoder delay exceeds the retained live direction history");
    const auto make_frame = [](std::int64_t pts) {
        iPhoneMirror::media::DecodedFrame frame;
        frame.width = 4; frame.height = 2; frame.stride = 4;
        frame.timestamp_100ns = pts;
        frame.nv12 = {1,2,3,4,5,6,7,8,11,12,13,14};
        return frame;
    };
    auto later = make_frame(200);
    check(apply_video_input_metadata(later, inputs.take(200), true, received_at + 13s).status ==
        FrameOrientationResult::Applied && later.width == 2 && later.height == 4 &&
        later.nv12.front() == 5 && later.timestamp_100ns == 200 && later.received_at == received_at + 20ms &&
        later.device_orientation_turns == 1U,
        "reordered output uses its own saved clockwise direction and receipt time");
    auto earlier = make_frame(100);
    check(apply_video_input_metadata(earlier, inputs.take(100), true, received_at + 13s).status ==
        FrameOrientationResult::Applied && earlier.width == 4 && earlier.height == 2 &&
        earlier.nv12.front() == 8 && earlier.received_at == received_at && earlier.device_orientation_turns == 2U,
        "queued portrait frame retains its original direction after history eviction");
    for (unsigned turns : {1U, 3U}) {
        auto ordinary = make_frame(250);
        std::swap(ordinary.width, ordinary.height);
        ordinary.stride = 2;
        check(apply_video_input_metadata(ordinary, VideoInputMetadata{250, received_at, turns, false},
                  false, received_at).status == FrameOrientationResult::Applied &&
              ordinary.width == 4 && ordinary.height == 2 && ordinary.device_orientation_turns == turns,
            "ordinary USB portrait canvas supplies the matching landscape artwork rotation");
    }
    auto pre_oriented = make_frame(251);
    check(apply_video_input_metadata(pre_oriented, VideoInputMetadata{251, received_at, 0U, false},
              false, received_at).status == FrameOrientationResult::Applied && !pre_oriented.device_orientation_turns,
        "ordinary USB with pre-oriented landscape pixels cannot report a physical side from rotation zero");
    for (unsigned direction : {3U, 4U}) {
        const auto turns = springboard_rotation_turns(direction);
        const auto pts = 260 + direction;
        inputs.push({pts, received_at, std::nullopt, false, turns});
        auto compatibility = make_frame(pts);
        const auto original_pixels = compatibility.nv12;
        check(apply_video_input_metadata(compatibility, inputs.take(pts), false, received_at + 2s).status ==
                FrameOrientationResult::Applied && compatibility.device_orientation_turns == turns &&
            compatibility.width == 4 && compatibility.height == 2 && compatibility.nv12 == original_pixels &&
            compatibility.received_at == received_at,
            "USB compatibility uses the sampled left/right direction for artwork without rotating video");
    }
    auto mismatched = make_frame(270);
    check(apply_video_input_metadata(mismatched, VideoInputMetadata{270, received_at, std::nullopt, false, 0U},
              false, received_at).status == FrameOrientationResult::Applied && !mismatched.device_orientation_turns,
        "a portrait system sample cannot place the sensor on an already-oriented landscape frame");
    auto unmatched = make_frame(999);
    const auto original_pixels = unmatched.nv12;
    check(apply_video_input_metadata(unmatched, inputs.take(999), true, received_at).status ==
        FrameOrientationResult::OrientationUnavailable && unmatched.nv12 == original_pixels &&
        !unmatched.device_orientation_turns && unmatched.received_at == received_at,
        "native decoder output without a known direction can present its encoded pixels");
    const auto stale_at = received_at + 18s;
    inputs.push({300, stale_at, timeline.at(stale_at), true});
    const auto resumed_at = stale_at + 100ms;
    timeline.observe(1, resumed_at);
    inputs.push({400, resumed_at, timeline.at(resumed_at), true});
    unmatched.timestamp_100ns = 300;
    check(apply_video_input_metadata(unmatched, inputs.take(300), true, resumed_at, 3U).status ==
        FrameOrientationResult::OrientationUnavailable && unmatched.width == 2 && unmatched.height == 4 &&
        unmatched.nv12.front() == 4 && unmatched.device_orientation_turns == 3U &&
        unmatched.received_at == stale_at,
        "a new frame continues through direction loss with the last known rotation and a warning");
    unmatched = make_frame(400);
    check(apply_video_input_metadata(unmatched, inputs.take(400), true, resumed_at, 3U).status ==
        FrameOrientationResult::Applied && unmatched.nv12 == original_pixels &&
        unmatched.device_orientation_turns == 0U && unmatched.received_at == resumed_at,
        "the existing native decoder queue can present frames as soon as direction recovers");
    check(apply_video_input_metadata(unmatched, VideoInputMetadata{401, received_at, 2U, true}, true, received_at).status ==
        FrameOrientationResult::OrientationUnavailable && unmatched.nv12 == original_pixels,
        "direction belonging to a different PTS can never be applied to this frame");
    for (std::int64_t pts = 0; pts < 513; ++pts) inputs.push({pts, received_at, 2U, true});
    check(!inputs.take(0) && inputs.take(512).has_value(),
        "bounded metadata queue expires only old entries and never invents a timestamp match");
    inputs.clear();
    check(!inputs.take(511), "decoder reset revokes metadata from the previous decoder lifetime");
}

void test_ipad_native_usb_orientation() {
    using namespace iPhoneMirror::capture::detail;
    using Corners = std::array<std::uint8_t, 4>; // TL, TR, BL, BR
    const auto now = OrientationTimeline::Clock::now();
    const Corners upright{1, 2, 3, 4};
    const auto make_frame = [](unsigned width, unsigned height, Corners corners) {
        iPhoneMirror::media::DecodedFrame frame;
        frame.width = width;
        frame.height = height;
        frame.stride = (width + 31U) & ~31U;
        frame.nv12.resize(static_cast<std::size_t>(frame.stride) * height * 3 / 2);
        const auto bottom = static_cast<std::size_t>(height - 1) * frame.stride;
        frame.nv12[0] = corners[0];
        frame.nv12[width - 1] = corners[1];
        frame.nv12[bottom] = corners[2];
        frame.nv12[bottom + width - 1] = corners[3];
        return frame;
    };
    const auto corners_of = [](const iPhoneMirror::media::DecodedFrame& frame) {
        const auto right = frame.width - 1;
        const auto bottom = static_cast<std::size_t>(frame.height - 1) * frame.stride;
        return Corners{frame.nv12[0], frame.nv12[right], frame.nv12[bottom], frame.nv12[bottom + right]};
    };

    // Encoded corner labels indexed by the clockwise transform required.
    // In the issue recording the portrait bottom edge (3,4) runs down the right side.
    const std::array<Corners, 4> encoded{{upright, {2,4,1,3}, {4,3,2,1}, {3,1,4,2}}};
    const std::array<unsigned, 4> springboard{1, 4, 2, 3};
    const auto verify_native_canvas = [&](std::wstring_view model, unsigned width,
            unsigned height, unsigned canvas_turns, const char* message) {
        const auto short_edge = std::min(width, height);
        const auto long_edge = std::max(width, height);
        for (unsigned initial : {0U, 1U, 2U, 3U}) {
            const std::array directions{initial, 3U, 0U, 1U, 0U, 2U, 3U};
            OrientationTimeline timeline;
            VideoInputMetadataQueue inputs;
            std::int64_t pts = 0;
            for (unsigned direction : directions) {
                const auto received_at = now + std::chrono::seconds(pts);
                timeline.observe(springboard[direction], received_at);
                inputs.push({pts, received_at, timeline.at(received_at), true});
                ++pts;
            }
            pts = 0;
            for (unsigned direction : directions) {
                const auto pixel_turns = (direction + canvas_turns) % 4U;
                auto frame = make_frame(width, height, encoded[pixel_turns]);
                frame.timestamp_100ns = pts;
                const auto result = apply_video_input_metadata(frame, inputs.take(pts), true, now,
                    std::nullopt, nullptr, model);
                const bool landscape = direction % 2 != 0;
                check(result.status == FrameOrientationResult::Applied && result.pixel_turns == pixel_turns &&
                        frame.width == (landscape ? long_edge : short_edge) &&
                        frame.height == (landscape ? short_edge : long_edge) &&
                        corners_of(frame) == upright && frame.device_orientation_turns == direction, message);
                ++pts;
            }
        }
    };
    // Even, quarter-scale dimensions keep the repeated pixel rotations cheap.
    for (const auto& panel : iPhoneMirror::devices::AppleDisplays) {
        const auto short_edge = (panel.width + 4U) / 8U * 2U;
        const auto long_edge = (panel.height + 4U) / 8U * 2U;
        if (panel.product_type.starts_with(L"iPhone")) {
            verify_native_canvas(panel.product_type, short_edge, long_edge, 0,
                "iPhone portrait canvas keeps its original physical rotation");
            // A known phone must never receive the tablet correction, even
            // for a landscape video with exactly the aspect of an iPad.
            for (unsigned direction = 0; direction < 4; ++direction) {
                auto frame = make_frame(512, 384, encoded[direction]);
                const auto result = apply_video_input_metadata(frame,
                    VideoInputMetadata{0, now, direction, true}, true, now,
                    std::nullopt, nullptr, panel.product_type);
                check(result.pixel_turns == direction && corners_of(frame) == upright &&
                        frame.device_orientation_turns == direction,
                    "iPhone 4:3 video retains its own rotation in all directions");
            }
            continue;
        }
        if (!panel.product_type.starts_with(L"iPad")) continue;
        verify_native_canvas(panel.product_type, long_edge, short_edge, 1,
            "iPad fixed landscape canvas follows all four physical directions");
        verify_native_canvas(panel.product_type, short_edge, long_edge, 0,
            "iPad fixed portrait canvas follows all four physical directions");
        for (unsigned direction = 0; direction < 4; ++direction) {
            const auto width = direction & 1U ? long_edge : short_edge;
            const auto height = direction & 1U ? short_edge : long_edge;
            auto frame = make_frame(width, height, upright);
            const auto result = apply_video_input_metadata(frame,
                VideoInputMetadata{0, now, std::nullopt, false, direction}, false, now,
                std::nullopt, nullptr, panel.product_type);
            check(result.status == FrameOrientationResult::Applied && !result.pixel_turns &&
                    frame.width == width && frame.height == height && corners_of(frame) == upright &&
                    frame.device_orientation_turns == direction,
                "iPad demo keeps device-oriented pixels unchanged in every direction");
        }
    }
    // Replay actual full-resolution canvases, including scaled and aligned input.
    verify_native_canvas(L"iPad14,1", 2266, 1488, 1,
        "iPad mini native USB restores upright content and dimensions from a fixed landscape canvas");
    verify_native_canvas(L"iPad14,2", 2266, 1488, 1,
        "iPad mini cellular with the same native landscape canvas uses the same pixel transform");
    verify_native_canvas(L"iPad8,1", 2778, 1940, 1,
        "2018 iPad Pro 11 keeps the reported USB landscape canvas upright through physical rotations");
    verify_native_canvas(L"iPad8,4", 2388, 1668, 1,
        "2018 iPad Pro 11 also handles a panel-sized landscape canvas");
    verify_native_canvas(L"iPad14,3", 2778, 1940, 1,
        "#125 M2 landscape canvas keeps both horizontal sides upright");
    verify_native_canvas(L"iPad14,3", 3094, 2160, 1,
        "#125 M2 scaled landscape canvas applies the panel offset exactly once");
    verify_native_canvas(L"iPad14,3", 2388, 1668, 1,
        "#125 M2 panel-sized canvas restores both portrait orientations");
    verify_native_canvas(L"", 2778, 1940, 1,
        "the reported USB canvas still follows rotation when product metadata is missing");
    verify_native_canvas(L"", 1125, 2436, 0,
        "iPhone 12 mini retains its portrait reference during an anonymous USB start");
    verify_native_canvas(L"iPhone18,3", 1206, 2622, 0,
        "iPhone 17 native AirPlay uses its portrait reference");
    verify_native_canvas(L"iPad99,1", 2048, 1536, 1,
        "an uncatalogued iPad can use a known tablet aspect");
    verify_native_canvas(L"iPad16,3", 2420, 1668, 1,
        "iPad Pro M4 native USB keeps the 2420x1668 canvas upright at device turns 3 and follows rotation");
    verify_native_canvas(L"iPad16,3", 1920, 1324, 1,
        "iPad Pro M4 scaled native panel keeps the same landscape reference");
    verify_native_canvas(L"iPad16,3", 2432, 1680, 1,
        "iPad Pro M4 aligned landscape dimensions preserve the panel reference");
    verify_native_canvas(L"iPad13,16", 1640, 2360, 0,
        "iPad Air 5 native USB turns the portrait canvas once per physical direction without an offset");
    verify_native_canvas(L"iPad15,7", 1640, 2360, 0,
        "iPad A16 native USB still turns its fixed portrait canvas to the saved physical direction");

    auto pro = make_frame(2420, 1668, upright);
    const auto retained = apply_video_input_metadata(pro, std::nullopt, true, now, 3U, nullptr, L"iPad16,3");
    check(retained.status == FrameOrientationResult::OrientationUnavailable && retained.pixel_turns == 0U &&
            pro.device_orientation_turns == 3U && pro.width == 2420 && pro.height == 1668 && corners_of(pro) == upright,
        "iPad Pro M4 retains landscape pixels and the physical side when SpringBoard temporarily drops out");
    auto demo = make_frame(2420, 1668, upright);
    const auto compatibility = apply_video_input_metadata(demo, VideoInputMetadata{0, now, std::nullopt, false, 3U},
        false, now, std::nullopt, nullptr, L"iPad16,3");
    check(compatibility.status == FrameOrientationResult::Applied && !compatibility.pixel_turns &&
            demo.device_orientation_turns == 3U && demo.width == 2420 && demo.height == 1668 && corners_of(demo) == upright,
        "iPad Pro M4 demo uses the physical direction only for artwork");

    auto stale = make_frame(2266, 1488, encoded[1]);
    const auto fallback = apply_video_input_metadata(stale, std::nullopt, true, now, 0U, nullptr, L"iPad14,1");
    check(fallback.status == FrameOrientationResult::OrientationUnavailable && fallback.pixel_turns == 1U &&
            stale.device_orientation_turns == 0U && corners_of(stale) == upright,
        "temporary SpringBoard loss reuses the physical direction and composes the canvas offset once");
    auto unknown = make_frame(2266, 1488, encoded[1]);
    const auto missing = apply_video_input_metadata(unknown, std::nullopt, true, now, std::nullopt, nullptr, L"iPad14,1");
    check(missing.status == FrameOrientationResult::OrientationUnavailable && !missing.pixel_turns &&
            !unknown.device_orientation_turns && corners_of(unknown) == encoded[1],
        "a session with no physical observation preserves its encoded canvas");

    // A new landscape game can reuse the previous connection's PTS. Its
    // own sample attachment is a pixel transform, not a SpringBoard value.
    for (unsigned turns : {1U, 3U}) {
        VideoInputMetadataQueue queue;
        queue.push({0, now, 0U, true});
        queue.clear();
        const auto wire = turns == 1 ? 4U : 7U;
        queue.push({0, now, std::nullopt, true, std::nullopt,
            iPhoneMirror::coremedia::display_rotation_turns(wire)});
        auto game = make_frame(390, 844, encoded[turns]);
        const auto first = apply_video_input_metadata(game, queue.take(0), true, now,
            std::nullopt, nullptr, L"iPhone13,1");
        check(first.status == FrameOrientationResult::OrientationUnavailable &&
            first.pixel_turns == turns && game.width == 844 && game.height == 390 &&
            corners_of(game) == upright && !game.device_orientation_turns,
            "#132 a reopened game uses its own attachment until the system observer is ready");
        auto resumed = make_frame(390, 844, encoded[turns]);
        const auto verified = apply_video_input_metadata(resumed,
            VideoInputMetadata{0, now, turns, true, std::nullopt, 0U}, true, now);
        check(verified.status == FrameOrientationResult::Applied && verified.pixel_turns == turns &&
            resumed.device_orientation_turns == turns && corners_of(resumed) == upright,
            "verified SpringBoard direction supersedes a conflicting attachment");
    }
    auto tablet = make_frame(1194, 834, upright);
    const auto waiting = apply_video_input_metadata(tablet,
        VideoInputMetadata{0, now, std::nullopt, true, std::nullopt, 0U}, true, now,
        std::nullopt, nullptr, L"iPad14,3");
    check(waiting.pixel_turns == 0U && !tablet.device_orientation_turns && corners_of(tablet) == upright,
        "an attachment on a landscape iPad canvas does not get another quarter turn");

    const auto check_identity = [&](std::wstring_view model, bool native, unsigned width, unsigned height) {
        auto frame = make_frame(width, height, upright);
        const auto result = apply_video_input_metadata(frame, VideoInputMetadata{0, now, 0U, native},
            native, now, std::nullopt, nullptr, model);
        check(result.pixel_turns == 0U && frame.width == width && frame.height == height && corners_of(frame) == upright,
            "canvas correction requires native USB and a matching landscape iPad panel");
    };
    check_identity(L"iPad14,1", false, 2266, 1488);
    check_identity(L"iPad14,1", true, 1488, 2266);
    check_identity(L"iPad14,1", true, 512, 512);
    check_identity(L"iPad14,2", false, 2266, 1488);
    check_identity(L"iPad14,2", true, 1488, 2266);
    check_identity(L"iPad14,2", true, 1920, 1080);
    check_identity(L"iPad8,1", false, 1718, 1200);
    check_identity(L"iPad8,1", false, 2778, 1940);
    check_identity(L"iPad8,1", true, 1940, 2778);
    check_identity(L"iPad8,1", true, 1920, 1080);
    check_identity(L"iPad8,5", true, 2778, 1940);
    check_identity(L"iPhone13,4", true, 2778, 1940);
    check_identity(L"", true, 1920, 1080);
    check_identity(L"", true, 2778, 1950);
    check_identity(L"iPad99,1", true, 1920, 1080);
    check_identity(L"", false, 2778, 1940);
    check_identity(L"iPad16,3", false, 2420, 1668);
    check_identity(L"iPad16,3", true, 1668, 2420);
    check_identity(L"iPad16,3", true, 1324, 1920);
    check_identity(L"iPad16,3", false, 1920, 1324);
    check_identity(L"iPad16,3", true, 1080, 1080);
    check_identity(L"iPad16,3", true, 1920, 1080);
    verify_native_canvas(L"iPad15,7", 2420, 1668, 1,
        "a landscape canvas within 1% of the A16 panel uses the same reference as other iPads");
    check_identity(L"iPad15,7", true, 2266, 1488);
}

void test_bundled_h264_444_decoder() {
    using namespace iPhoneMirror;
    using namespace std::chrono_literals;
    check(media::BundledH264Decoder::available(), "packaged High 4:4:4 software decoder is available");
    coremedia::FormatDescription format;
    format.media_type = quicktime::fourcc('v', 'i', 'd', 'e');
    format.codec = quicktime::fourcc('a', 'v', 'c', '1');
    format.width = 64;
    format.height = 48;
    format.chroma_format = 3;
    format.sequence_parameter_sets.emplace_back(avc444_fixture::sps.begin(), avc444_fixture::sps.end());
    format.picture_parameter_sets.emplace_back(avc444_fixture::pps.begin(), avc444_fixture::pps.end());
    std::vector<std::uint8_t> sample;
    for (int shift = 24; shift >= 0; shift -= 8)
        sample.push_back(static_cast<std::uint8_t>(avc444_fixture::idr.size() >> shift));
    sample.insert(sample.end(), avc444_fixture::idr.begin(), avc444_fixture::idr.end());
    media::MediaFoundationVideoDecoder decoder;
    decoder.prepare_h264();
    decoder.configure(format);
    check(decoder.decoder_acceleration() == media::DecoderAcceleration::Software,
        "High 4:4:4 reports software rather than falsely claiming hardware decoding");
    check(decoder.drain().empty(), "draining before the first access unit produces no frame");
    decoder.flush();
    auto frames = decoder.decode(sample, 1'000'000, 333'333);
    check(frames.size() == 1 && frames[0].width == 64 && frames[0].height == 48 &&
        frames[0].timestamp_100ns == 1'000'000 && !frames[0].nv12.empty(),
        "real High 4:4:4 bitstream produces an unscaled NV12 frame with its original timestamp");
    check(!decoder.can_adjust_bundled_h264_buffer(), "slice threading has no frame buffer to retune");
    if (!frames.empty()) {
        const auto [minimum, maximum] = std::minmax_element(frames[0].nv12.begin(),
            frames[0].nv12.begin() + frames[0].stride * frames[0].height);
        check(*maximum - *minimum > 100, "decoded test pattern retains image contrast");
    }
    if (!frames.empty()) {
        const auto ordinary_pixels = frames.front().nv12;
        auto pool = std::make_shared<media::Nv12FrameBufferPool>();
        std::vector<std::uint8_t> retired(ordinary_pixels.size(), 0xee);
        const auto* storage = retired.data();
        pool->recycle(std::move(retired));
        decoder.set_bundled_h264_frame_buffer_pool(std::move(pool));
        auto reused = decoder.decode(sample, 1'166'667, 166'667);
        check(reused.size() == 1 && reused.front().nv12.data() == storage &&
            reused.front().nv12 == ordinary_pixels,
            "the captured picture reuses retired pixel storage and overwrites the previous contents");
        decoder.set_bundled_h264_frame_buffer_pool(nullptr);
    }
    check(decoder.decode({}, 1'333'333, 333'333).empty(),
        "an empty High 4:4:4 sample does not enter FFmpeg or stop playback");
    frames = decoder.decode(sample, 1'666'666, 333'333);
    check(frames.size() == 1 && frames[0].timestamp_100ns == 1'666'666,
        "decoding continues after an empty High 4:4:4 sample");
    decoder.flush();
    frames = decoder.decode(sample, 2'000'000, 333'333);
    check(frames.size() == 1 && frames[0].timestamp_100ns == 2'000'000,
        "flushing High 4:4:4 resends parameter sets and preserves fresh timestamps");
    check(decoder.drain().empty(), "low-latency 4:4:4 decoding leaves no delayed frame");
    auto portrait = format;
    portrait.width = 48;
    portrait.height = 64;
    portrait.sequence_parameter_sets = {std::vector<std::uint8_t>(avc444_fixture::portrait_sps.begin(), avc444_fixture::portrait_sps.end())};
    portrait.picture_parameter_sets = {std::vector<std::uint8_t>(avc444_fixture::portrait_pps.begin(), avc444_fixture::portrait_pps.end())};
    std::vector<std::uint8_t> rotated_sample;
    for (int shift = 24; shift >= 0; shift -= 8)
        rotated_sample.push_back(static_cast<std::uint8_t>(avc444_fixture::portrait_idr.size() >> shift));
    rotated_sample.insert(rotated_sample.end(), avc444_fixture::portrait_idr.begin(), avc444_fixture::portrait_idr.end());
    decoder.configure(portrait);
    frames = decoder.decode(rotated_sample, 3'000'000, 333'333);
    check(frames.size() == 1 && frames[0].width == 48 && frames[0].height == 64 &&
        frames[0].timestamp_100ns == 3'000'000,
        "new portrait parameter sets and IDR replace old landscape decoded geometry");
    decoder.configure(format);
    frames = decoder.decode(sample, 4'000'000, 333'333);
    check(frames.size() == 1 && frames[0].width == 64 && frames[0].height == 48,
        "decoder reconfiguration returns from portrait to landscape without stale frames");
    auto switched = decoder.switch_bundled_h264_at_keyframe(sample, 4'333'333, true);
    check(switched && switched->size() == 1 && switched->front().timestamp_100ns == 4'333'333,
        "threading change consumes an IDR exactly once");
    frames = decoder.decode(sample, 4'666'666, 333'333);
    check(frames.size() == 1 && frames[0].timestamp_100ns == 4'666'666,
        "the new context continues decoding after the change");

    // x264 64x48 red YUV444P, sps-id=0, cabac=0. These parameter sets
    // replace the same IDs from the initial format, with a different PPS.
    constexpr std::array<std::uint8_t, 22> changed_sps{
        0x67, 0xf4, 0x00, 0x0a, 0x91, 0x96, 0x84, 0x7b, 0x01, 0x10, 0x00,
        0x00, 0x03, 0x00, 0x10, 0x00, 0x00, 0x07, 0x88, 0xf1, 0x22, 0x6a};
    constexpr std::array<std::uint8_t, 6> changed_pps{0x68, 0xcf, 0x0f, 0x19, 0x21, 0x90};
    constexpr std::array<std::uint8_t, 33> changed_idr{
        0x65, 0x88, 0x84, 0x04, 0xbe, 0xff, 0xff, 0x17, 0x14, 0x00, 0x04,
        0x4b, 0x7c, 0x50, 0x00, 0x10, 0x65, 0xf1, 0x40, 0x00, 0x45, 0xb3,
        0xc9, 0xe4, 0xf2, 0x7a, 0xf5, 0xeb, 0xd7, 0xaf, 0x5e, 0xbd, 0x7c};
    std::vector<std::uint8_t> updated_sample;
    for (const auto nalu : {std::span<const std::uint8_t>(changed_sps), std::span<const std::uint8_t>(changed_pps),
                           std::span<const std::uint8_t>(changed_idr)}) {
        updated_sample.insert(updated_sample.end(), {0, 0, 0, static_cast<std::uint8_t>(nalu.size())});
        updated_sample.insert(updated_sample.end(), nalu.begin(), nalu.end());
    }
    check(!decoder.switch_bundled_h264_at_keyframe(updated_sample, 5'000'000, false),
        "a candidate leaves an IDR with new in-band parameters for the current decoder");
    frames = decoder.decode(updated_sample, 5'000'000, 333'333);
    check(frames.size() == 1 && frames.front().timestamp_100ns == 5'000'000 &&
        !decoder.can_recreate_bundled_h264(), "the active context retains the new in-band parameters");
    if (frames.size() != 1) return;
    const auto expected_pixels = std::move(frames.front().nv12);
    const auto idr_only = std::span(updated_sample).last(changed_idr.size() + 4);
    const auto parameter_sets = std::span(updated_sample).first(updated_sample.size() - idr_only.size());
    std::vector<std::uint8_t> skipped_sample{0, 0, 0, 1, 0x41};
    skipped_sample.insert(skipped_sample.end(), parameter_sets.begin(), parameter_sets.end());
    std::vector<std::uint8_t> recovered_sample;
    iPhoneMirror::h264::append_parameter_sets_avcc(skipped_sample, 4, recovered_sample);
    skipped_sample.push_back(0); // A malformed earlier picture contributes no partial headers.
    iPhoneMirror::h264::append_parameter_sets_avcc(skipped_sample, 4, recovered_sample);
    recovered_sample.insert(recovered_sample.end(), idr_only.begin(), idr_only.end());
    check(recovered_sample == updated_sample,
        "a batched recovery IDR retains in-band parameters from skipped pictures without their slices");

    capture::detail::VideoRecoveryParameters overflow_headers;
    const std::optional<coremedia::FormatDescription> queued_format = format;
    const auto sps_bytes = changed_sps.size() + 4;
    coremedia::SampleBuffer discarded;
    discarded.sample_data.assign(parameter_sets.begin(), parameter_sets.begin() + sps_bytes);
    overflow_headers.remember(discarded, queued_format);
    auto earlier_headers = overflow_headers.take_for(queued_format);
    discarded.sample_data.assign(parameter_sets.begin() + sps_bytes, parameter_sets.end());
    overflow_headers.remember(discarded, queued_format, earlier_headers);
    recovered_sample = overflow_headers.take_for(queued_format);
    recovered_sample.insert(recovered_sample.end(), idr_only.begin(), idr_only.end());
    check(recovered_sample == updated_sample && overflow_headers.take_for(queued_format).empty(),
        "overflow preserves ordered headers across discarded buffers and repeat overflow before decode");
    media::MediaFoundationVideoDecoder recovered_decoder;
    recovered_decoder.configure(format);
    const auto recovered_frames = recovered_decoder.decode(recovered_sample, 5'000'000, 333'333);
    check(recovered_frames.size() == 1 && recovered_frames.front().nv12 == expected_pixels,
        "an IDR without headers decodes correctly after restoring parameters from the discarded queue");

    overflow_headers.remember(discarded, queued_format);
    auto resized_format = queued_format;
    resized_format->width += 2;
    check(overflow_headers.take_for(resized_format).empty() && overflow_headers.take_for(queued_format).empty(),
        "recovery headers from another decoder format are dropped");
    std::vector<std::uint8_t> repeated_updates;
    for (int index = 0; index < 9'000; ++index)
        repeated_updates.insert(repeated_updates.end(), parameter_sets.begin(), parameter_sets.end());
    std::vector<std::uint8_t> bounded_headers;
    h264::append_parameter_sets_avcc(repeated_updates, 4, bounded_headers);
    check(bounded_headers.size() >= parameter_sets.size() && bounded_headers.size() <= 256U * 1024U &&
        std::ranges::equal(std::span(bounded_headers).last(parameter_sets.size()), parameter_sets) &&
        !h264::avcc_to_annex_b(bounded_headers).empty(),
        "a prolonged overflow bounds memory while preserving complete recent header records");

    decoder.set_bundled_h264_preference(media::DecoderPreference::HardwarePreferred);
    check(decoder.preference() == media::DecoderPreference::HardwarePreferred &&
        decoder.decoder_acceleration() == media::DecoderAcceleration::Software && !decoder.can_recreate_bundled_h264(),
        "a preference change keeps the software decoder and its learned in-band parameters");
    check(!decoder.switch_bundled_h264_at_keyframe(idr_only, 5'333'333, false),
        "later IDRs cannot replace a decoder that relies on earlier in-band parameters");
    decoder.flush();
    frames = decoder.decode(idr_only, 5'333'333, 333'333);
    check(frames.size() == 1 && frames.front().timestamp_100ns == 5'333'333 &&
        frames.front().nv12 == expected_pixels, "queue recovery preserves in-band parameters across flush");

    using capture::detail::BundledDecoderLoad;
    const auto start = BundledDecoderLoad::Clock::time_point{} + 1s;
    decoder.set_bundled_h264_presentation_time_for_test(start);
    frames = decoder.decode(idr_only, 6'000'000, 333'333);
    check(frames.size() == 1 && frames.front().nv12 == expected_pixels,
        "decoding continues with intact parameter sets after recovery");

    decoder.set_bundled_h264_output_limited(true);
    decoder.set_bundled_h264_presentation_time_for_test(start + 15ms);
    frames = decoder.decode(idr_only, 6'166'667, 166'667);
    check(frames.size() == 1 && frames.front().presentation_skipped && frames.front().nv12.empty() &&
        frames.front().timestamp_100ns == 6'166'667,
        "overload skips pixel conversion while returning the skipped timestamp");
    frames = decoder.decode(idr_only, 6'333'334, 166'667);
    check(frames.size() == 1 && !frames.front().presentation_skipped && frames.front().nv12 == expected_pixels,
        "overload presents the next frame with unchanged pixels");
    frames = decoder.decode(idr_only, 6'666'667, 333'333);
    check(frames.size() == 1 && !frames.front().presentation_skipped,
        "30 fps pictures continue at source cadence while output is limited");
    decoder.flush();
    frames = decoder.decode(idr_only, 6'716'667, 166'667);
    check(frames.size() == 1 && !frames.front().presentation_skipped,
        "flush allows the first new picture through immediately");
    decoder.set_bundled_h264_presentation_time_for_test(start + 31ms);
    frames = decoder.decode(idr_only, 6'775'000, 166'667);
    check(frames.size() == 1 && !frames.front().presentation_skipped,
        "closely spaced source timestamps still present after exactly 16 ms");
    decoder.set_bundled_h264_output_limited(false);
    frames = decoder.decode(idr_only, 6'883'334, 166'667);
    check(frames.size() == 1 && !frames.front().presentation_skipped,
        "ending overload restores output for every picture immediately");

    const auto reference_fixture = read_fixture("fixtures/avc444-reference.avcc");
    if (reference_fixture.size() != 1107 + 165 + 159) throw std::runtime_error("invalid AVC reference fixture size");
    const auto reference_samples = std::span(reference_fixture);
    const auto reference_start = reference_samples.first(1107); // SPS, PPS and IDR
    const auto first_prediction = reference_samples.subspan(reference_start.size(), 165);
    const auto second_prediction = reference_samples.subspan(reference_start.size() + first_prediction.size());
    format.width = 96;
    format.height = 64;
    format.sequence_parameter_sets.clear();
    format.picture_parameter_sets.clear();
    decoder.configure(format);
    decoder.set_bundled_h264_presentation_time_for_test(start);
    (void)decoder.decode(reference_start, 1'000'000, 166'667);
    const auto normal_reference = decoder.decode(first_prediction, 1'166'667, 166'667);
    const auto normal_prediction = decoder.decode(second_prediction, 1'333'334, 166'667);
    // At (47, 32) the full decoder reconstructs Y=52. Skipping the loop filter
    // on both reference P-frames yields Y=61 in the same fixture.
    check(normal_reference.size() == 1 && normal_prediction.size() == 1 &&
        normal_prediction.front().nv12.size() >= 96U * 64U && normal_prediction.front().nv12[32 * 96 + 47] == 52,
        "the unthrottled inter frame contains the expected loop-filtered pixels");

    const auto replay = [&](BundledDecoderLoad::Clock::duration age, bool presenting_backlog, bool expect_skip) {
        BundledDecoderLoad load;
        decoder.flush();
        decoder.set_bundled_h264_presentation_time_for_test(start);
        (void)load.apply(decoder, 0ms, start, true, false);
        (void)decoder.decode(reference_start, 1'000'000, 166'667);
        decoder.set_bundled_h264_presentation_time_for_test(start + 5ms);
        check(load.apply(decoder, age, start + 5ms, false, presenting_backlog),
            "queued P-frame enters throughput mode");
        const auto reference = decoder.decode(first_prediction, 1'166'667, 166'667);
        decoder.set_bundled_h264_presentation_time_for_test(start + 10ms);
        (void)load.apply(decoder, age, start + 10ms, false, presenting_backlog);
        const auto prediction = decoder.decode(second_prediction, 1'333'334, 166'667);
        check(reference.size() == 1 && reference.front().presentation_skipped == expect_skip &&
            (expect_skip ? reference.front().nv12.empty() :
                normal_reference.size() == 1 && reference.front().nv12 == normal_reference.front().nv12),
            "queue pressure only skips preview conversion when presentation is limited");
        check(normal_prediction.size() == 1 && prediction.size() == 1 &&
            prediction.front().nv12 == normal_prediction.front().nv12,
            "queue pressure preserves all reconstructed pixels in the next inter frame");
    };
    replay(30'994us, false, false); // Observed queue spike below the presentation threshold.
    replay(50ms, false, true);
    replay(50ms, true, false); // Publish the prefix while waiting for a recovery IDR.
}

void test_bundled_decoder_cadence() {
    using iPhoneMirror::capture::detail::BundledDecoderCadence;
    using namespace std::chrono_literals;
    BundledDecoderCadence cadence;
    std::int64_t pts{1};
    cadence.observe(pts, 0ms);
    for (int i = 0; i < 44; ++i) cadence.observe(pts += 333'333, 0ms);
    check(!cadence.reduce_buffer(), "short slow source bursts retain throughput");
    cadence.observe(pts += 333'333, 0ms);
    check(cadence.reduce_buffer(), "sustained 30 fps source pacing reduces buffering");
    cadence.observe(pts += 900'000, 0ms);
    check(cadence.reduce_buffer(), "an isolated source gap does not change threading");
    for (int i = 0; i < 3; ++i) cadence.observe(pts += 166'667, 0ms);
    check(cadence.reduce_buffer(), "a short burst does not immediately change threading");
    cadence.observe(pts += 166'667, 0ms);
    check(cadence.reduce_buffer(), "a healthy 60 Hz source keeps the lower latency buffer");
    for (int i = 0; i < 45; ++i) cadence.observe(pts += 333'333, 0ms);
    check(cadence.reduce_buffer(), "reduced buffering can be selected again");
    cadence.observe(pts += 333'333, 40ms);
    cadence.observe(pts += 166'667, 24ms);
    cadence.observe(pts += 166'667, 11ms);
    check(cadence.reduce_buffer(), "a transient keyframe spike does not increase buffering");
    for (int i = 0; i < 4; ++i) cadence.observe(pts += 166'667, 16ms);
    check(!cadence.reduce_buffer(), "sustained decoder backlog restores throughput");
    for (int i = 0; i < 11; ++i) cadence.observe(pts += 166'667, 1ms, true);
    check(!cadence.reduce_buffer(), "a partial recovery still allows a switch to parallel decoding");
    cadence.observe(pts += 166'667, 1ms, true);
    check(cadence.reduce_buffer(), "a cleared backlog avoids rebuilding the active decoder at the next IDR");
    cadence.observe(pts += 166'667, 80ms, true);
    check(!cadence.reduce_buffer(), "severe pressure restores throughput immediately");
    for (int i = 0; i < 45; ++i) cadence.observe(pts += 166'667, 0ms);
    check(cadence.reduce_buffer(), "a healthy 60 Hz source can leave throughput mode");
    using iPhoneMirror::capture::detail::BundledDecoderLoad;
    BundledDecoderLoad load;
    const auto time = BundledDecoderLoad::Clock::time_point{};
    check(!load.observe(5ms, time, false), "healthy decode allows low-latency buffering");
    check(load.observe(30ms, time + 100ms, false) && !load.output_limited(),
        "ordinary backlog selects throughput buffering at full preview cadence");
    check(load.observe(0ms, time + 200ms, true), "first quiet IDR does not reset overload mode");
    check(load.observe(0ms, time + 3200ms, false), "throughput mode persists until the next IDR");
    check(!load.observe(0ms, time + 3500ms, true), "quiet IDR permits lower-latency buffering after hysteresis");
    load.recover_from_overload();
    check(load.observe(0ms, time + 4s, true) && load.output_limited(),
        "queue reset retains overload relief for the following pictures");
    check(load.observe(0ms, time + 4900ms, false) && load.output_limited(),
        "short recovery retains the slower preview cadence");
    check(load.observe(16ms, time + 5s, false) && !load.output_limited(),
        "one second without a backlog restores full output during throughput mode");
    check(load.observe(100ms, time + 5100ms, false) && load.output_limited(),
        "a large queue enables presentation relief before discarding reference pictures");
    check(load.observe(17ms, time + 7100ms, true) && load.output_limited(),
        "new delay keeps throughput buffering and limits presentation cadence");
    for (int index = 1; index <= 100; ++index)
        (void)load.observe(index % 2 == 0 ? 0ms : 35ms, time + 7100ms + 20ms * index, false);
    check(load.output_limited(), "repeated backlog keeps presentation limited");
    load.recover_from_overload();
    for (int index = 0; index <= 50; ++index)
        (void)load.observe(index % 10 == 5 ? 42ms : 3ms, time + 10s + 20ms * index, false);
    check(!load.output_limited(), "occasional keyframe spikes still allow full cadence to recover");
    load.recover_from_overload();
    for (int i = 0; i < 5; ++i) (void)load.observe(2ms, time + 12s + 16ms * i, false);
    check(load.output_limited(), "a few on-time pictures alone do not end overload relief");
    (void)load.observe(2ms, time + 12s + 80ms, false);
    check(!load.output_limited(), "a cleared queue restores full output within the same GOP");
    load.reset();
    check(!load.throughput_mode() && !load.output_limited(), "new content session starts with full output and no backlog");
}

void test_coremedia() {
    std::vector<std::uint8_t> time(24);
    time[0] = 0xe8; time[1] = 0x03; // value = 1000
    time[8] = 0xe8; time[9] = 0x03; // timescale = 1000
    time[12] = 1;                  // valid flag
    const auto parsed = iPhoneMirror::coremedia::parse_time(time);
    check(parsed.valid() && std::abs(parsed.seconds() - 1.0) < 0.0001, "CMTime parsed");
    check(parsed.to_100ns() && *parsed.to_100ns() == 10'000'000,
        "CMTime converts to 100ns units without floating-point rounding");
    using iPhoneMirror::coremedia::CMTime;
    check(CMTime{.value = -1500, .timescale = 1000, .flags = 1}.to_100ns() == -15'000'000,
        "negative CMTime conversion preserves truncation semantics");
    check(CMTime{.value = std::numeric_limits<std::int64_t>::max(),
            .timescale = 10'000'000, .flags = 1}.to_100ns() ==
            std::numeric_limits<std::int64_t>::max() &&
        CMTime{.value = std::numeric_limits<std::int64_t>::min(),
            .timescale = 10'000'000, .flags = 1}.to_100ns() ==
            std::numeric_limits<std::int64_t>::min(),
        "CMTime conversion handles exact int64 boundaries");
    check(!CMTime{.value = std::numeric_limits<std::int64_t>::max(),
            .timescale = 1, .flags = 1}.to_100ns() &&
        !CMTime{.value = 1, .timescale = -1, .flags = 1}.valid() &&
        !CMTime{.value = 1, .timescale = 1, .flags = 5}.valid(),
        "CMTime rejects overflow, negative timescales, and implied infinity flags");

    std::vector<std::uint8_t> sample;
    const auto append32 = [&sample](std::uint32_t value) {
        for (int shift = 0; shift < 32; shift += 8) sample.push_back(static_cast<std::uint8_t>(value >> shift));
    };
    const auto append64 = [&append32](std::uint64_t value) {
        append32(static_cast<std::uint32_t>(value));
        append32(static_cast<std::uint32_t>(value >> 32U));
    };
    append32(iPhoneMirror::quicktime::fourcc('a', 's', 'y', 'n'));
    append64(42);
    append32(iPhoneMirror::quicktime::fourcc('f', 'e', 'e', 'd'));
    append32(12); // includes this length field; 8 bytes follow after it
    append32(iPhoneMirror::quicktime::fourcc('s', 'b', 'u', 'f'));
    append32(0x11223344);
    const auto envelope = iPhoneMirror::coremedia::parse_sample_envelope(sample);
    check(envelope.video && envelope.clock_ref == 42, "FEED envelope parsed");
    check(envelope.serialized_sample_buffer.size() == 8, "sbuf span length");

    const auto append32_to = [](std::vector<std::uint8_t>& target, std::uint32_t value) {
        for (int shift = 0; shift < 32; shift += 8) target.push_back(static_cast<std::uint8_t>(value >> shift));
    };
    const auto chunk = [&append32_to](std::uint32_t magic, const std::vector<std::uint8_t>& payload) {
        std::vector<std::uint8_t> result;
        append32_to(result, static_cast<std::uint32_t>(8 + payload.size()));
        append32_to(result, magic);
        result.insert(result.end(), payload.begin(), payload.end());
        return result;
    };
    const auto append = [](std::vector<std::uint8_t>& target, const std::vector<std::uint8_t>& value) {
        target.insert(target.end(), value.begin(), value.end());
    };

    std::vector<std::uint8_t> format_payload;
    std::vector<std::uint8_t> media_type;
    append32_to(media_type, iPhoneMirror::quicktime::fourcc('v', 'i', 'd', 'e'));
    append(format_payload, chunk(iPhoneMirror::quicktime::fourcc('m', 'd', 'i', 'a'), media_type));
    std::vector<std::uint8_t> dimensions;
    append32_to(dimensions, 1920); append32_to(dimensions, 1080);
    append(format_payload, chunk(iPhoneMirror::quicktime::fourcc('v', 'd', 'i', 'm'), dimensions));
    std::vector<std::uint8_t> codec;
    append32_to(codec, iPhoneMirror::quicktime::fourcc('a', 'v', 'c', '1'));
    append(format_payload, chunk(iPhoneMirror::quicktime::fourcc('c', 'o', 'd', 'c'), codec));
    std::vector<std::uint8_t> extensions;
    append32_to(extensions, iPhoneMirror::quicktime::fourcc('d', 'a', 't', 'v'));
    const std::vector<std::uint8_t> avcc{1, 100, 0, 40, 0xff, 0xe1, 0, 2, 0x67, 0x64, 1, 0, 2, 0x68, 0xee};
    append(extensions, avcc);
    append(format_payload, chunk(iPhoneMirror::quicktime::fourcc('e', 'x', 't', 'n'), extensions));

    std::vector<std::uint8_t> serialized;
    append32_to(serialized, iPhoneMirror::quicktime::fourcc('s', 'b', 'u', 'f'));
    std::vector<std::uint8_t> count;
    append32_to(count, 1);
    append(serialized, chunk(iPhoneMirror::quicktime::fourcc('n', 's', 'm', 'p'), count));
    const std::vector<std::uint8_t> encoded{0, 0, 0, 2, 0x65, 0xaa};
    append(serialized, chunk(iPhoneMirror::quicktime::fourcc('s', 'd', 'a', 't'), encoded));
    append(serialized, chunk(iPhoneMirror::quicktime::fourcc('f', 'd', 's', 'c'), format_payload));

    const auto parsed_sample = iPhoneMirror::coremedia::parse_sample_buffer(serialized);
    check(parsed_sample.sample_count == 1 && parsed_sample.sample_data == encoded, "CMSampleBuffer payload parsed");
    check(parsed_sample.format && parsed_sample.format->width == 1920 && parsed_sample.format->height == 1080,
        "video format dimensions parsed");
    check(parsed_sample.format && parsed_sample.format->nalu_length_size == 4,
        "AVCC NAL length size parsed");
    check(parsed_sample.format && parsed_sample.format->sequence_parameter_sets.size() == 1 &&
        parsed_sample.format->picture_parameter_sets.size() == 1, "AVCC SPS/PPS parsed");

    // Captured QuickTime layout: satt contains keyv entries with uint16 idxk
    // keys and tagged little-endian NSNumber values, not an XML plist.
    const auto attachment = [&chunk, &append, &append32_to](std::uint32_t rotation) {
        std::vector<std::uint8_t> number{3};
        append32_to(number, rotation);
        auto pair = chunk(iPhoneMirror::quicktime::fourcc('i', 'd', 'x', 'k'), {29, 0});
        append(pair, chunk(iPhoneMirror::quicktime::fourcc('n', 'm', 'b', 'v'), number));
        return chunk(iPhoneMirror::quicktime::fourcc('s', 'a', 't', 't'),
            chunk(iPhoneMirror::quicktime::fourcc('k', 'e', 'y', 'v'), pair));
    };
    for (const auto rotation : {0U, 3U, 4U, 5U, 7U}) {
        auto oriented = serialized;
        append(oriented, attachment(rotation));
        check(iPhoneMirror::coremedia::parse_sample_buffer(oriented).display_rotation == rotation,
            "sample display orientation is retained separately from compressed dimensions");
    }
    auto invalid_rotation = serialized;
    append(invalid_rotation, attachment(99));
    check(!iPhoneMirror::coremedia::parse_sample_buffer(invalid_rotation).display_rotation,
        "unknown display orientation does not rotate frames by a guessed amount");

    std::vector<std::uint8_t> hevc_format_payload;
    append(hevc_format_payload, chunk(iPhoneMirror::quicktime::fourcc('m', 'd', 'i', 'a'), media_type));
    append(hevc_format_payload, chunk(iPhoneMirror::quicktime::fourcc('v', 'd', 'i', 'm'), dimensions));
    std::vector<std::uint8_t> hevc_codec;
    append32_to(hevc_codec, iPhoneMirror::quicktime::fourcc('h', 'v', 'c', '1'));
    append(hevc_format_payload, chunk(iPhoneMirror::quicktime::fourcc('c', 'o', 'd', 'c'), hevc_codec));
    std::vector<std::uint8_t> hvcc{
        1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 120,
        0xf0, 0, 0xfc, 0xfd, 0xfa, 0xfa, 0, 0, 0xff, 3,
    };
    const auto append_hevc_array = [&hvcc](std::uint8_t type,
        std::initializer_list<std::uint8_t> nalu) {
        hvcc.push_back(static_cast<std::uint8_t>(0x80U | type));
        hvcc.insert(hvcc.end(), {0, 1, 0, static_cast<std::uint8_t>(nalu.size())});
        hvcc.insert(hvcc.end(), nalu);
    };
    append_hevc_array(32, {0x40, 0x01});
    append_hevc_array(33, {0x42, 0x01});
    append_hevc_array(34, {0x44, 0x01});
    std::vector<std::uint8_t> hevc_extensions;
    append32_to(hevc_extensions, iPhoneMirror::quicktime::fourcc('d', 'a', 't', 'v'));
    append(hevc_extensions, hvcc);
    append(hevc_format_payload,
        chunk(iPhoneMirror::quicktime::fourcc('e', 'x', 't', 'n'), hevc_extensions));
    std::vector<std::uint8_t> hevc_serialized;
    append32_to(hevc_serialized, iPhoneMirror::quicktime::fourcc('s', 'b', 'u', 'f'));
    const std::vector<std::uint8_t> hevc_idr{0, 0, 0, 2, 0x26, 0x01};
    append(hevc_serialized,
        chunk(iPhoneMirror::quicktime::fourcc('s', 'd', 'a', 't'), hevc_idr));
    append(hevc_serialized,
        chunk(iPhoneMirror::quicktime::fourcc('f', 'd', 's', 'c'), hevc_format_payload));
    const auto parsed_hevc = iPhoneMirror::coremedia::parse_sample_buffer(hevc_serialized);
    check(parsed_hevc.format &&
        parsed_hevc.format->video_codec() == iPhoneMirror::coremedia::VideoCodec::Hevc &&
        parsed_hevc.format->bit_depth_luma == 10 &&
        parsed_hevc.format->video_parameter_sets.size() == 1 &&
        parsed_hevc.format->sequence_parameter_sets.size() == 1 &&
        parsed_hevc.format->picture_parameter_sets.size() == 1,
        "hvcC parses HEVC VPS/SPS/PPS and 10-bit format metadata");
    check(parsed_hevc.format && iPhoneMirror::media::detail::is_random_access_sample(
        *parsed_hevc.format, hevc_idr), "HEVC IDR is recognized as a random-access sample");
}

void test_upstream_capture_fixtures() {
    iPhoneMirror::quicktime::StreamDecoder decoder;
    const auto feed_bytes = read_fixture("fixtures/quicktime_video_hack/asyn-feed");
    const auto feed_packets = decoder.push(feed_bytes);
    check(feed_packets.size() == 1 && feed_packets.front().is_video_sample(), "upstream FEED frame classified");
    const auto feed_envelope = iPhoneMirror::coremedia::parse_sample_envelope(feed_packets.front().payload);
    const auto video = iPhoneMirror::coremedia::parse_sample_buffer(feed_envelope.serialized_sample_buffer);
    check(video.sample_count == 1 && video.sample_data.size() == 90750, "upstream H264 sample extracted");
    check(video.format && video.format->width == 1126 && video.format->height == 2436, "upstream video dimensions extracted");
    check(video.format && video.format->codec == iPhoneMirror::quicktime::fourcc('a', 'v', 'c', '1'), "upstream AVC1 codec extracted");
    check(video.format && !video.format->sequence_parameter_sets.empty() && !video.format->picture_parameter_sets.empty(),
        "upstream SPS/PPS extracted");
    check(iPhoneMirror::h264::is_keyframe_avcc(video.sample_data,
        video.format ? video.format->nalu_length_size : 4), "upstream FEED contains IDR frame");

    decoder.reset();
    const auto eat_bytes = read_fixture("fixtures/quicktime_video_hack/asyn-eat");
    // This upstream fixture intentionally omits the outer 4-byte USB length,
    // unlike asyn-feed. parse_payload accepts the post-framing representation.
    const auto eat_packet = iPhoneMirror::quicktime::parse_payload(eat_bytes);
    check(eat_packet.is_audio_sample(), "upstream EAT frame classified");
    const auto eat_envelope = iPhoneMirror::coremedia::parse_sample_envelope(eat_packet.payload);
    const auto audio = iPhoneMirror::coremedia::parse_sample_buffer(eat_envelope.serialized_sample_buffer);
    check(audio.sample_count == 1024 && audio.sample_data.size() == 4096, "upstream PCM sample extracted");
    check(audio.format && audio.format->audio && audio.format->audio->sample_rate == 48000.0 &&
        audio.format->audio->channels_per_frame == 2 && audio.format->audio->bits_per_channel == 16,
        "upstream 48 kHz stereo PCM format extracted");

    decoder.reset();
    const auto afmt_bytes = read_fixture("fixtures/quicktime_video_hack/afmt-request");
    const auto afmt_packets = decoder.push(afmt_bytes);
    check(afmt_packets.size() == 1 && afmt_packets.front().kind == iPhoneMirror::quicktime::PacketKind::Sync &&
        afmt_packets.front().subtype == iPhoneMirror::quicktime::fourcc('a', 'f', 'm', 't'),
        "upstream AFMT frame classified");
    const auto afmt = iPhoneMirror::coremedia::parse_audio_format(
        std::span(afmt_packets.front().payload).subspan(24));
    check(afmt.sample_rate == 48000.0 && afmt.channels_per_frame == 2 && afmt.bits_per_channel == 16,
        "upstream AFMT ASBD parsed");

    decoder.reset();
    const auto cvrp_bytes = read_fixture("fixtures/quicktime_video_hack/cvrp-request");
    const auto cvrp_packets = decoder.push(cvrp_bytes);
    check(cvrp_packets.size() == 1 && cvrp_packets.front().kind == iPhoneMirror::quicktime::PacketKind::Sync &&
        cvrp_packets.front().subtype == iPhoneMirror::quicktime::fourcc('c', 'v', 'r', 'p'),
        "upstream CVRP frame classified");
}

void test_session_protocol() {
    using namespace iPhoneMirror::quicktime;
    SessionProtocol session(SessionOptions{.requested_width = 1920, .requested_height = 1080});

    auto event = session.process(decode_framed(make_ping()));
    check(event.state == SessionState::WaitingForAudioClock && event.outbound.size() == 1 &&
        event.outbound.front() == make_ping(), "session replies to PING");

    const auto cwpa = decode_framed(read_fixture("fixtures/quicktime_video_hack/cwpa-request1"));
    event = session.process(cwpa);
    check(event.state == SessionState::Negotiating && event.outbound.size() == 3,
        "CWPA produces HPD1, clock reply and HPA1");
    check(decode_framed(event.outbound[0]).subtype == fourcc('h', 'p', 'd', '1'), "CWPA sends HPD1");
    check(decode_framed(event.outbound[1]).kind == PacketKind::Reply, "CWPA sends clock RPLY");
    const auto startup_audio = decode_framed(event.outbound[2]);
    check(startup_audio.subtype == fourcc('h', 'p', 'a', '1'), "CWPA sends HPA1");

    const auto afmt = decode_framed(read_fixture("fixtures/quicktime_video_hack/afmt-request"));
    event = session.process(afmt);
    check(event.outbound.size() == 1 && session.negotiated_audio() &&
        session.negotiated_audio()->sample_rate == 48000.0, "AFMT negotiated and acknowledged");
    check(event.outbound.front() == read_fixture("fixtures/quicktime_video_hack/afmt-reply"),
        "AFMT reply matches upstream golden packet");

    const auto cvrp = decode_framed(read_fixture("fixtures/quicktime_video_hack/cvrp-request"));
    event = session.process(cvrp);
    check(event.outbound.size() == 2 && decode_framed(event.outbound[0]).subtype == fourcc('n', 'e', 'e', 'd') &&
        decode_framed(event.outbound[1]).kind == PacketKind::Reply, "CVRP produces NEED and clock reply");
    const auto need = event.outbound.front();

    event = session.process(decode_framed(read_fixture("fixtures/quicktime_video_hack/clok-request")));
    check(event.outbound.size() == 1 && decode_framed(event.outbound[0]).kind == PacketKind::Reply,
        "CLOK acknowledged");
    event = session.process(decode_framed(read_fixture("fixtures/quicktime_video_hack/time-request1")));
    check(event.outbound.size() == 1 && event.outbound[0].size() == 44, "TIME returns CMTime");
    event = session.process(decode_framed(read_fixture("fixtures/quicktime_video_hack/skew-request")));
    check(event.outbound.size() == 1 && event.outbound[0].size() == 28, "SKEW returns clock rate");
    event = session.process(decode_framed(read_fixture("fixtures/quicktime_video_hack/og-request")));
    check(event.outbound.size() == 1 && event.outbound[0].size() == 24, "OG acknowledged");

    event = session.process(decode_framed(read_fixture("fixtures/quicktime_video_hack/asyn-feed")));
    check(event.state == SessionState::Streaming && event.video_sample && event.outbound.size() == 1,
        "FEED emits video and replenishes NEED");
    const auto eat_bytes = read_fixture("fixtures/quicktime_video_hack/asyn-eat");
    event = session.process(parse_payload(eat_bytes));
    check(event.audio_sample && session.audio_packets() == 1, "EAT emits PCM sample");

    // With Windows audio, iOS may stop a clock on either microphone transition.
    // The sender drains its outstanding FEEDs (eight in #108) without new NEEDs.
    const auto clock_stop = decode_framed(read_fixture("fixtures/quicktime_video_hack/stop-request"));
    const auto feed = decode_framed(read_fixture("fixtures/quicktime_video_hack/asyn-feed"));
    const auto eat = parse_payload(eat_bytes);
    for (int transition = 0; transition < 2; ++transition) {
        event = session.process(clock_stop);
        check(event.state == SessionState::Streaming && event.outbound.size() == 1 &&
            decode_framed(event.outbound.front()).kind == PacketKind::Reply,
            "a clock STOP during PC audio playback is acknowledged in the live session");
        for (int frame = 0; frame < 9; ++frame) {
            event = session.process(feed);
            check(event.video_sample && event.outbound.size() == 1 && event.outbound.front() == need,
                "video continues to replenish the negotiated display clock across a microphone change");
            event = session.process(eat);
            check(event.audio_sample && event.audio_sample->sample_data.size() == 4096 &&
                event.outbound.empty(), "PCM remains available on the Windows route");
        }
    }

    const auto stop = session.stop_messages();
    check(stop.size() == 2 && decode_framed(stop[0]).subtype == fourcc('h', 'p', 'a', '0') &&
        decode_framed(stop[1]).subtype == fourcc('h', 'p', 'd', '0'), "session emits HPA0 and HPD0");
    event = session.process(decode_framed(read_fixture(
        "fixtures/quicktime_video_hack/asyn-feed")));
    check(event.state == SessionState::Stopping && event.outbound.empty(),
        "late video packets cannot roll teardown back to streaming or request more frames");
    event = session.process(clock_stop);
    check(event.state == SessionState::Stopped && event.outbound.size() == 1,
        "clock STOP is acknowledged during explicit session teardown");
    event = session.process(feed);
    check(event.state == SessionState::Stopped && event.outbound.empty(),
        "queued video after teardown STOP cannot replenish NEED");
    const auto stop_complete = session.complete_stop_messages();
    check(stop_complete.size() == 1 &&
        decode_framed(stop_complete.front()).subtype == fourcc('h', 'p', 'd', '0') &&
        session.state() == SessionState::Stopped,
        "session emits the final HPD0 after release notifications");

    SessionProtocol phone_audio(SessionOptions{});
    check(phone_audio.set_audio_route(false).empty(), "a route change waits for the audio clock");
    event = phone_audio.process(cwpa);
    check(event.outbound.size() == 2 &&
        decode_framed(event.outbound[0]).subtype == fourcc('h', 'p', 'd', '1'),
        "phone-only audio starts video without requesting HPA1");
    const auto to_pc = decode_framed(phone_audio.set_audio_route(true));
    check(to_pc.subtype == fourcc('h', 'p', 'a', '1') && to_pc.clock_ref == startup_audio.clock_ref,
        "a running session can request PC audio on the device clock");
    check(phone_audio.set_audio_route(true).empty(), "unchanged routes do not write to the phone");
    const auto to_device = decode_framed(phone_audio.set_audio_route(false));
    check(to_device.subtype == fourcc('h', 'p', 'a', '0') && to_device.clock_ref == startup_audio.clock_ref,
        "a running session can hand audio back to the device");
    auto audio_stop = cwpa;
    audio_stop.subtype = fourcc('s', 't', 'o', 'p');
    audio_stop.clock_ref = startup_audio.clock_ref;
    event = phone_audio.process(audio_stop);
    check(event.outbound.size() == 1 && event.state == SessionState::Negotiating,
        "an audio clock STOP acknowledges the route release while keeping video alive");
    event = phone_audio.process(audio_stop);
    check(event.outbound.size() == 1 && event.state == SessionState::Stopped,
        "an independent STOP still ends the session");
    check(phone_audio.stop_messages().size() == 2,
        "a phone-only route preserves the original USB shutdown controls");
}

void test_interpolation_clock() {
    iPhoneMirror::renderer::detail::SourceRate rate;
    std::int64_t timestamp = 1;
    for (int hz : {24, 30, 60, 120, 30}) {
        for (int i = 0; i < 12; ++i) rate.push(timestamp += 10000000 / hz);
        rate.push(timestamp += 20000000 / hz);
        check(rate.target(2) == unsigned(hz * 2) && rate.target(4) == unsigned(hz * 4),
            "Fixed multiplier tracks source rate across changes and one dropped frame");
    }
    using namespace std::chrono_literals;
    iPhoneMirror::renderer::detail::SourceRate variable;
    for (int i = 0; i <= 88; ++i)
        variable.push(1 + (i * 60LL / 44) * 10'000'000 / 60);
    check(variable.measured_target(2) == 88, "44 fps over a 60 Hz transport has an 88 fps target");
    for (bool vendor : {true, false}) {
        using iPhoneMirror::renderer::detail::inference_size;
        const auto [w,h] = inference_size(1295, 900, vendor, 2, 120);
        check(w * h <= (vendor ? 960U * 540U : 640U * 384U) &&
            std::abs(double(w) / h - 1295.0 / 900) < 0.01, "Bound inference work without stretching iPad frames");
        check(inference_size(320, 480, vendor, 2, 120) == std::pair{320U, 480U}, "Small previews remain native");
    }
    iPhoneMirror::renderer::detail::InterpolationClock clock;
    auto now = std::chrono::steady_clock::now();
    clock.push(now, 0, 120);
    check(clock.phase(now, 120) == 1, "no interpolation before the second frame");
    now += 16667us;
    clock.push(now, 166667, 120);
    check(std::abs(clock.phase(now, 120) - 0.5F) < 0.001F &&
        clock.phase(now + 8333us, 120) == 1, "60 to 120 presents a midpoint and the endpoint");
    now += 200ms;
    clock.push(now, 2166667, 144);
    check(clock.phase(now, 144) == 1, "do not interpolate through an idle gap");
    now += 16667us;
    clock.push(now, 2333334, 144);
    check(std::abs(clock.phase(now, 144) - 60.0F / 144) < 0.001F &&
        std::abs(clock.phase(now + 6944us, 144) - 120.0F / 144) < 0.001F,
        "non-integer target ratios retain fractional time");
    now += 16667us;
    clock.push(now, 1, 144);
    check(clock.phase(now, 144) == 1, "a timestamp reset cannot interpolate across streams");
    now += 16667us;
    clock.push(now, 166668, 30);
    check(clock.phase(now, 30) == 1, "a lower target only caps the preview");
}

void test_preview_frame_identity() {
    using iPhoneMirror::media::DecodedFrame;
    iPhoneMirror::renderer::detail::PresentedPreviewFrame presented;
    auto first = std::make_shared<DecodedFrame>();
    auto replacement = std::make_shared<DecodedFrame>();
    check(!presented.matches(first), "a new picture with a zero timestamp is eligible for presentation");
    presented.set(first);
    check(presented.matches(first) && !presented.matches(replacement),
        "a new picture with the same timestamp is distinct from the picture already on screen");
    const std::weak_ptr<DecodedFrame> first_reference = first;
    first.reset();
    check(first_reference.expired(), "remembering presentation does not retain an extra decoded surface");
    presented.set(replacement);
    ++replacement->timestamp_100ns;
    check(!presented.matches(replacement), "a provider can reuse storage for a different timestamp");
    presented.set(replacement);
    presented.clear();
    check(!presented.matches(replacement), "clearing the preview invalidates presentation history");
}

void test_preview_audio_sync() {
    using namespace std::chrono_literals;
    using iPhoneMirror::capture::PreviewAudioSync;
    using iPhoneMirror::media::DecodedFrame;
    PreviewAudioSync preview;
    const auto now = std::chrono::steady_clock::now();
    const auto make_frame = [&](std::chrono::milliseconds age, std::uint32_t width = 1080) {
        auto frame = std::make_shared<DecodedFrame>();
        frame->received_at = now - age;
        frame->width = width;
        frame->height = 1920;
        return frame;
    };
    const auto first = make_frame(60ms);
    const auto second = make_frame(30ms);
    const auto newest = make_frame(0ms);
    preview.publish(first, true);
    preview.publish(second, true);
    preview.publish(newest, true);
    check(preview.select(newest, 25, now) == second, "preview uses the newest frame due for audio");
    check(preview.select(newest, 0, now) == newest, "muted audio uses the newest frame");
    check(preview.select(newest, 25, now + 30ms) == newest, "an idle screen catches up to the newest frame");
    const auto rotated = make_frame(0ms, 1920);
    preview.publish(rotated, true);
    check(preview.select(rotated, 100, now) == rotated, "resolution changes clear old preview frames");
    preview.clear();
    for (int i = 12; i >= 0; --i) preview.publish(make_frame(i * 1ms), true);
    check(preview.select(newest, 100, now)->received_at == now - 7ms,
        "preview history is bounded to protect the decoder texture pool");
}

void test_usb_projection_modes() {
    using namespace iPhoneMirror::capture;

    // Issue #54: all 2018 12.9-inch storage/radio variants must request their
    // actual panel, not the generic Air-size fallback. Also cover #55's iPad.
    for (const auto model : {L"iPad8,5", L"iPad8,6", L"iPad8,7", L"iPad8,8", L"iPad13,11"}) {
        const auto panel = native_display_size(model);
        check(panel.model_known && panel.width == 2048 && panel.height == 2732,
            "12.9-inch iPad Pro resolves to its native portrait panel");
        for (const auto mode : {UsbProjectionMode::Demo, UsbProjectionMode::AirPlay}) {
            const auto config = make_usb_display_configuration(mode, panel.width, panel.height);
            check(config.session_options.requested_width ==
                    (mode == UsbProjectionMode::Demo ? 2048U : 2732U) &&
                config.session_options.requested_height == 2732,
                "A preserves panel axes and B preserves the same panel long edge in either orientation");
            check(contains_ascii(initial_hpd1(config.session_options), "DisplaySize"),
                "iPad native request still includes DisplaySize required to start video");
        }
    }
    const auto air = native_display_size(L"iPad13,17");
    check(air.model_known && air.width == 1640 && air.height == 2360,
        "cellular iPad Air 5 is explicitly mapped");
    const auto pro11 = native_display_size(L"iPad8,4");
    check(pro11.width == 1668 && pro11.height == 2388,
        "11-inch and 12.9-inch models in the iPad8 family stay distinct");
    const auto mini = native_display_size(L"iPad14,2");
    check(mini.width == 1488 && mini.height == 2266, "iPad mini uses its own aspect ratio");
    const auto proM4 = native_display_size(L"iPad16,6");
    check(proM4.width == 2064 && proM4.height == 2752, "13-inch M4 has a different panel");
    for (const auto model : {L"iPad99,1", L"iPad8,50"}) {
        const auto fallback = native_display_size(model);
        check(!fallback.model_known && fallback.width == 1640 && fallback.height == 2360,
            "unknown iPads use a fallback without claiming it is native");
    }
    const auto phone = native_display_size(L"iPhone13,1");
    check(phone.model_known && phone.width == 1080 && phone.height == 2340,
        "verified iPhone request is unchanged");
    check(std::size(iPhoneMirror::devices::AppleDisplays) == 174,
        "native display catalog covers the downloaded complete iPhone and iPad identifier index");
    for (const auto& display : iPhoneMirror::devices::AppleDisplays) {
        const auto found = native_display_size(display.product_type);
        check(found.model_known && found.width == display.width && found.height == display.height,
            "every exact ProductType resolves to the shared Apple physical display specification");
        const auto native_mode = make_usb_display_configuration(UsbProjectionMode::AirPlay,
            found.width, found.height, 0, 0, display.product_type.starts_with(L"iPad"),
            display.product_type.starts_with(L"iPad"));
        check(native_mode.session_options.requested_width == native_mode.session_options.requested_height &&
            !native_mode.adaptive_reconfiguration,
            "all iPhone and iPad B defaults remain symmetric and never restart USB for physical rotation");
    }
    check(native_display_size(L"iPhone10,3").width == 1125 && native_display_size(L"iPhone10,3").height == 2436,
        "catalog records actual iPhone X panel pixels without rounding to an encoder allocation");
    check(native_display_size(L"iPad17,3").width == 2064 && native_display_size(L"iPad17,3").height == 2752 &&
        native_display_size(L"iPad17,1").height == 2420,
        "M5 iPad Pro display sizes use separate verified Apple articles");

    const auto demo = make_usb_display_configuration(
        UsbProjectionMode::Demo, 1206, 2622);
    check(demo.session_options.demo_mode, "demo mode enables Valeria");
    check(!demo.session_options.request_native_display_size,
        "demo mode includes a native DisplaySize to start video");
    check(demo.session_options.requested_width == 1206 &&
        demo.session_options.requested_height == 2622,
        "demo mode requests native portrait dimensions");
    check(!demo.adaptive_reconfiguration,
        "demo mode does not run AirPlay display reconfiguration");
    const auto demo_hpd1 = initial_hpd1(demo.session_options);
    check(contains_ascii(demo_hpd1, "Valeria"), "demo HPD1 contains Valeria");
    check(contains_ascii(demo_hpd1, "DisplaySize"),
        "demo HPD1 contains the native DisplaySize required for video");

    const auto airplay = make_usb_display_configuration(
        UsbProjectionMode::AirPlay, 1206, 2622);
    check(!airplay.session_options.demo_mode, "AirPlay mode disables Valeria");
    check(airplay.session_options.requested_width == 2622 &&
        airplay.session_options.requested_height == 2622,
        "AirPlay mode permits the native long edge in both orientations");
    check(!airplay.adaptive_reconfiguration,
        "AirPlay mode never feeds a downsampled first frame back as a new native request");
    check(contains_ascii(initial_hpd1(airplay.session_options), "DisplaySize"),
        "AirPlay HPD1 contains DisplaySize");

    const auto custom_airplay = make_usb_display_configuration(
        UsbProjectionMode::AirPlay, 1206, 2622, 1920, 1080);
    check(custom_airplay.session_options.requested_width == 1920 &&
        custom_airplay.session_options.requested_height == 1920,
        "AirPlay mode preserves the advanced custom long edge in both orientations");

    const auto native_airplay = make_usb_display_configuration(
        UsbProjectionMode::AirPlay, 1640, 2360, 0, 0, true);
    for (const auto panel : {detail::VideoDimensions{1206, 2622}, detail::VideoDimensions{1080, 2340}}) {
        const auto phone_native = make_usb_display_configuration(
            UsbProjectionMode::AirPlay, panel.width, panel.height, 0, 0, true, false);
        const auto hpd1 = initial_hpd1(phone_native.session_options);
        check(phone_native.session_options.native_airplay && !phone_native.session_options.demo_mode &&
            phone_native.session_options.requested_width == 4096 &&
            phone_native.session_options.requested_height == 4096 &&
            contains_ascii(hpd1, "Stevenote") && contains_ascii(hpd1, "H264DecoderSupports444"),
            "native iPhone B uses presentation and decoder capabilities without the demo status bar");
        check(!phone_native.adaptive_reconfiguration,
            "native iPhone B never lowers its request to match a reduced first frame");
    }
    check(native_airplay.session_options.native_airplay && !native_airplay.session_options.demo_mode,
        "native iPad presentation keeps Valeria disabled");
    check(!native_airplay.adaptive_reconfiguration,
        "native iPad presentation never overwrites the panel with a downsampled first frame");
    check(native_airplay.session_options.requested_width == 4096 && native_airplay.session_options.requested_height == 4096,
        "native default permits landscape timing without clipping the source to a lower tier");
    const auto native_hpd1 = initial_hpd1(native_airplay.session_options);
    check(contains_ascii(native_hpd1, "Stevenote") && contains_ascii(native_hpd1, "H264DecoderSupports444") &&
        contains_ascii(native_hpd1, "DisplaySize"), "native iPad HPD1 carries the matched display and decoder capabilities");
    iPhoneMirror::quicktime::SessionProtocol native_protocol(native_airplay.session_options);
    native_protocol.reset();
    check(native_protocol.begin_display_reconfigure(4096, 4096).size() == 1,
        "native reconnect releases the old display before requesting a new one");
    const auto reconnect_hpd1 = native_protocol.complete_display_reconfigure();
    check(!reconnect_hpd1.empty() && contains_ascii(reconnect_hpd1.front(), "Stevenote") &&
        contains_ascii(reconnect_hpd1.front(), "H264DecoderSupports444") &&
        contains_ascii(reconnect_hpd1.front(), "DisplaySize"),
        "native reconnect preserves both presentation and 444 decoder capabilities");
    check(!contains_ascii(initial_hpd1(airplay.session_options), "Stevenote"),
        "missing software runtime retains the compatible non-Stevenote request");
    const auto custom_native = make_usb_display_configuration(
        UsbProjectionMode::AirPlay, 1640, 2360, 2732, 2048, true);
    check(custom_native.session_options.requested_width == 2732 && custom_native.session_options.requested_height == 2732,
        "native custom requests use the long edge in both axes to preserve automatic rotation");
    const auto tablet = make_usb_display_configuration(
        UsbProjectionMode::AirPlay, 1640, 2360, 0, 0, false, true);
    check(tablet.session_options.requested_width == 2360 && tablet.session_options.requested_height == 2360 &&
        !tablet.session_options.native_airplay && !tablet.session_options.demo_mode && !tablet.adaptive_reconfiguration,
        "normal iPad B sessions keep rotation available and never enable Stevenote as a hidden fallback");
    check(!make_usb_display_configuration(UsbProjectionMode::Demo, 1640, 2360, 0, 0, true).session_options.native_airplay,
        "native decoder availability does not change the compatible protocol");
}

void test_usb_diagnostic_display_override() {
    using namespace iPhoneMirror::capture;
    using detail::VideoDimensions;
    using detail::parse_usb_diagnostic_display_override;

    const auto rectangle = parse_usb_diagnostic_display_override(L"5120", L"2880");
    check(rectangle && rectangle->width == 5120 && rectangle->height == 2880,
        "USB diagnostic display accepts an explicit rectangular capability");
    const auto boundary = parse_usb_diagnostic_display_override(L"16", L"8192");
    check(boundary && boundary->width == 16 && boundary->height == 8192,
        "USB diagnostic display accepts both inclusive dimension boundaries");
    for (const auto invalid : {L"", L"0", L"15", L"8193", L"-1080", L"+1080",
            L" 1080", L"1080 ", L"1080p", L"1080.0", L"42949672961234"}) {
        check(!parse_usb_diagnostic_display_override(invalid, L"1920") &&
            !parse_usb_diagnostic_display_override(L"1920", invalid),
            "USB diagnostic display rejects either invalid member without partial application");
    }

    for (const auto mode : {UsbProjectionMode::Demo, UsbProjectionMode::AirPlay}) {
        for (const bool native : {false, true}) {
            const auto original = make_usb_display_configuration(mode, 1640, 2360, 0, 0, native, true);
            const auto overridden = make_usb_display_configuration(mode, 1640, 2360, 0, 0,
                native, true, rectangle);
            auto expected_options = original.session_options;
            if (mode != UsbProjectionMode::Demo) {
                expected_options.requested_width = 5120;
                expected_options.requested_height = 2880;
            }
            check(initial_hpd1(overridden.session_options) == initial_hpd1(expected_options),
                "diagnostic dimensions reach HPD1 exactly in non-demo modes while demo remains unchanged");
            check(overridden.adaptive_reconfiguration == original.adaptive_reconfiguration,
                "diagnostic display does not introduce rotation-triggered USB reconfiguration");
            const auto invalid = make_usb_display_configuration(mode, 1640, 2360, 0, 0,
                native, true, VideoDimensions{5120, 8193});
            check(initial_hpd1(invalid.session_options) == initial_hpd1(original.session_options),
                "configuration factory also rejects invalid diagnostic dimensions");
        }
    }

    // Exercise the same process environment reader used before capture starts,
    // preserving any diagnostic values inherited by this test process.
    constexpr auto width_name = L"IPHONEMIRROR_DIAGNOSTIC_USB_DISPLAY_WIDTH";
    constexpr auto height_name = L"IPHONEMIRROR_DIAGNOSTIC_USB_DISPLAY_HEIGHT";
    const auto read_environment = [](const wchar_t* name) -> std::optional<std::wstring> {
        const auto required = GetEnvironmentVariableW(name, nullptr, 0);
        if (required == 0) return std::nullopt;
        std::wstring value(required, L'\0');
        const auto length = GetEnvironmentVariableW(name, value.data(), required);
        value.resize(length);
        return value;
    };
    struct RestoreEnvironment {
        const wchar_t* width_name;
        const wchar_t* height_name;
        std::optional<std::wstring> width, height;
        ~RestoreEnvironment() {
            SetEnvironmentVariableW(width_name, width ? width->c_str() : nullptr);
            SetEnvironmentVariableW(height_name, height ? height->c_str() : nullptr);
        }
    } restore{width_name, height_name, read_environment(width_name), read_environment(height_name)};
    SetEnvironmentVariableW(width_name, nullptr);
    SetEnvironmentVariableW(height_name, nullptr);
    check(!detail::read_usb_diagnostic_display_override(),
        "ordinary capture has no diagnostic dimensions without process overrides");
    SetEnvironmentVariableW(width_name, L"5120");
    check(!detail::read_usb_diagnostic_display_override(),
        "one process override never changes a single HPD1 axis");
    SetEnvironmentVariableW(height_name, L"2880");
    const auto environment = detail::read_usb_diagnostic_display_override();
    check(environment && environment->width == 5120 && environment->height == 2880,
        "native API capture reads exact rectangular dimensions from its process environment");
    SetEnvironmentVariableW(width_name, L"000000000000000000005120");
    check(!detail::read_usb_diagnostic_display_override(),
        "truncated environment values cannot enable a diagnostic capability");
}

void test_libusb_runtime() {
    class CountingProbeSource final : public iPhoneMirror::transport::UsbRuntimeProbeSource {
    public:
        void read_user_mode_metadata(
            iPhoneMirror::transport::UsbRuntimeProbe& probe) override {
            ++metadata_calls;
            probe.runtime_available = true;
            probe.usbdk_helper_installed = true;
            probe.version = "test";
        }

        void probe_usb_backends(
            iPhoneMirror::transport::UsbRuntimeProbe& probe) override {
            ++backend_calls;
            probe.usbdk_backend_probed = true;
            probe.usbdk_backend_available = true;
            probe.apple_device_count_probed = true;
            probe.apple_device_count = 1;
        }

        int metadata_calls{};
        int backend_calls{};
    };

    const bool legacy_runtime_was_loaded =
        GetModuleHandleW(L"libusb0.dll") != nullptr;
    CountingProbeSource source;
    const auto automatic = iPhoneMirror::transport::probe_usb_runtime(source);
    check(source.metadata_calls == 1,
        "automatic runtime probe reads user-mode metadata once");
    check(source.backend_calls == 0,
        "automatic runtime probe does not enter USB backends");
    check(!automatic.usbdk_backend_probed &&
        !automatic.apple_device_count_probed,
        "automatic runtime probe reports backend state as unknown");

    const auto explicit_probe =
        iPhoneMirror::transport::probe_usb_runtime(source, true);
    check(source.metadata_calls == 2 && source.backend_calls == 1,
        "explicit runtime probe enters USB backends exactly once");
    check(explicit_probe.usbdk_backend_probed &&
        explicit_probe.usbdk_backend_available &&
        explicit_probe.apple_device_count_probed &&
        explicit_probe.apple_device_count == 1,
        "explicit runtime probe returns backend results");

    const auto probe = iPhoneMirror::transport::probe_usb_runtime();
    check(probe.runtime_available, "libusb runtime loads");
    check(probe.version.starts_with("1.0.29"), "libusb runtime version is 1.0.29");
    check(!probe.usbdk_backend_probed && !probe.apple_device_count_probed,
        "system runtime metadata leaves USB backend state unknown");
    if (!legacy_runtime_was_loaded) {
        check(GetModuleHandleW(L"libusb0.dll") == nullptr,
            "automatic runtime metadata does not load the legacy USB runtime");
    }
}

void test_apple_usb_serial_matching() {
    using iPhoneMirror::transport::apple_usb_serial_equal;
    check(apple_usb_serial_equal(
        "000081010000000000000001", "00008101-0000000000000001"),
        "24-character USB serial matches 25-character usbmux UDID");
    check(apple_usb_serial_equal(
        "00008150-0000000000000002", "00008150-0000000000000002"),
        "Apple serial matching is case-insensitive");
    check(!apple_usb_serial_equal(
        "000081010000000000000001", "00008150-0000000000000002"),
        "different Apple serials do not match");

    std::string padded_serial = "00008103000E74501104A01E";
    padded_serial.resize(40, '\0');
    check(apple_usb_serial_equal(
        padded_serial, "00008103-000E74501104A01E"),
        "USB descriptors padded with NUL code points match usbmux UDIDs");
    check(!apple_usb_serial_equal(
        std::string("00008103000E74501104A01E\0unexpected", 35),
        "00008103-000E74501104A01E"),
        "non-padding bytes after an embedded NUL are rejected");
    check(!apple_usb_serial_equal({}, {}) &&
        !apple_usb_serial_equal("   ", "\t"),
        "empty normalized USB serials never identify a device");
}

void test_device_metadata_recovery() {
    using namespace iPhoneMirror;
    using namespace iPhoneMirror::device;
    DeviceRecord cached;
    cached.device_id = 7;
    cached.mux_port = 27015;
    cached.name = L"Saved iPhone";
    cached.product_type = L"iPhone13,1";
    DeviceRecord mux_ready;
    mux_ready.udid = L"00008101-0000000000000001";
    mux_ready.state = ConnectionState::Ready;
    mux_ready.lockdown_accessible = true;
    std::vector<DeviceRecord> inventory{mux_ready};
    const std::vector<PhysicalAppleDevice> windows{
        {L"Already listed", LR"(USB\VID_05AC&PID_12A8\000081010000000000000001)"},
        {L"Other iPhone", LR"(USB\VID_05AC&PID_12A8\00008101-0000000000000002)"},
        {L"Unrecognized location", LR"(USB\VID_05AC&PID_12A8\6&9FDA5C&0&4)"},
        {L"Excluded Apple accessory", LR"(USB\VID_05AC&PID_110A\000081010000000000000003)"},
    };
    check(detail::canonical_device_udid("00008101-ABCDEF0000000002") ==
        detail::canonical_device_udid("00008101abcdef0000000002"),
        "Windows and usbmux representations share a stable UDID");
    detail::append_windows_usb_devices(inventory, windows, {{"00008101-0000000000000002", cached}});
    check(inventory.size() == 2 && inventory.front().lockdown_accessible &&
        inventory.back().state == ConnectionState::UsbPresentNoMux &&
        inventory.back().name == cached.name && !inventory.back().lockdown_accessible &&
        inventory.back().usb_connected && inventory.back().mux_port == 0,
        "Windows-only devices supplement usbmux without stale readiness or duplicates");
    cached.device_color = L"1";
    cached.enclosure_color = L"9";
    cached.housing_color = L"9";
    const auto numeric_color = plist::Value::Integer(9);
    const auto named_color = plist::Value::String("Blue");
    const auto hex_color = plist::Value::String("#302f34");
    const auto wrong_type = plist::Value::Bool(true);
    check(detail::device_color_token(&numeric_color) == L"9" &&
        detail::device_color_token(&named_color) == L"Blue" &&
        detail::device_color_token(&hex_color) == L"#302f34" &&
        detail::device_color_token(&wrong_type).empty() && detail::device_color_token(nullptr).empty(),
        "Lockdown appearance preserves integer/name/hex tokens without treating front glass as enclosure");
    cached.os_version = L"18.7.8";
    cached.state = ConnectionState::Ready;
    cached.pair_record_present = true;
    cached.lockdown_accessible = true;
    auto current = cached;
    check(!detail::needs_device_metadata_refresh(false, current, &cached),
        "healthy unchanged device avoids extra Lockdown reads");
    check(detail::needs_device_metadata_refresh(true, current, &cached),
        "explicit recovery verification bypasses cached readiness");
    current.device_id++;
    check(detail::needs_device_metadata_refresh(false, current, &cached),
        "new Apple device handle must not reuse old readiness");
    current = cached;
    current.mux_port = 37015;
    check(detail::needs_device_metadata_refresh(false, current, &cached),
        "replacement mux route requires new metadata verification");
    DeviceRecord failed;
    failed.device_id = cached.device_id;
    failed.mux_port = cached.mux_port;
    failed.state = ConnectionState::Paired;
    failed.status = L"Unlock the iPhone";
    detail::preserve_cached_device_display_metadata(failed, cached);
    check(failed.name == cached.name && failed.product_type == cached.product_type &&
        failed.os_version == cached.os_version && failed.device_color == L"1" &&
        failed.enclosure_color == L"9" && failed.housing_color == L"9" && !failed.lockdown_accessible &&
        !failed.pair_record_present && failed.state == ConnectionState::Paired &&
        failed.status == L"Unlock the iPhone",
        "failed fresh read preserves display fields without reviving trust or Ready");
    check(detail::needs_device_metadata_refresh(false, failed, &failed),
        "unreadable cached device is retried on the next inventory poll");
    check(!detail::needs_device_metadata_refresh(true, failed, nullptr, true),
        "active wired devices never get a Lockdown probe, even with no cache");
    check(detail::needs_device_metadata_refresh(true, failed, &failed, false),
        "a blocked device can be freshly verified while another device streams");
}

void test_decoder_runtime_fallback_chain() {
    std::size_t selected{}, attempts{};
    const auto frame = iPhoneMirror::media::detail::decode_with_fallback([&] {
        ++attempts;
        if (selected < 2) throw std::runtime_error("configured transform rejected input");
        return 42;
    }, [&](const std::exception&) { return ++selected < 3; });
    check(frame == 42 && selected == 2 && attempts == 3,
        "hardware and DXVA first-input failures still reach the software candidate");
    selected = attempts = 0;
    bool exhausted{};
    try {
        (void)iPhoneMirror::media::detail::decode_with_fallback([&]() -> int {
            ++attempts;
            throw std::runtime_error("all transforms rejected input");
        }, [&](const std::exception&) { return ++selected < 3; });
    } catch (const std::runtime_error&) { exhausted = true; }
    check(exhausted && attempts == 3,
        "runtime decoder fallback stops after the final candidate");
}

void test_apple_usb_filter_safety() {
    using iPhoneMirror::transport::MuxDevice;
    using iPhoneMirror::transport::UsbMuxClient;
    const std::vector<MuxDevice> wireless_only{
        {.serial = "00008101-00044D600A22001E", .connection_type = "Network"},
        {.serial = "another-phone", .connection_type = "USB"},
    };
    check(!UsbMuxClient::contains_usb_device(wireless_only,
            "00008101-00044D600A22001E"),
        "a wireless row and another phone's USB row do not prove USB recovery");
    auto recovered = wireless_only;
    recovered.push_back({.serial = "0000810100044d600a22001e", .connection_type = "USB"});
    check(UsbMuxClient::contains_usb_device(recovered,
            "00008101-00044D600A22001E"),
        "restored USB row preserves normalized exact identity matching");
    check(!UsbMuxClient::contains_usb_device(
            std::vector<MuxDevice>{{.serial = "00008101-00044D600A22001E"}},
            "00008101-00044D600A22001E") &&
        !UsbMuxClient::contains_usb_device(recovered, ""),
        "missing transport and missing selected identity cannot prove USB recovery");
    using iPhoneMirror::device::is_unsafe_apple_usb_filter_combination;
    using iPhoneMirror::device::apple_usb_parent_instance_matches_serial;
    using iPhoneMirror::device::libusb0_apple_interface_path_matches;
    using iPhoneMirror::device::is_apple_usb_parent_instance_id;
    using iPhoneMirror::device::is_apple_audio_adapter_product_id;
    using iPhoneMirror::device::is_apple_mobile_capture_product_id;
    using iPhoneMirror::device::is_apple_mobile_capture_parent_instance_id;
    using iPhoneMirror::device::AppleNormalUsbStackEvidence;
    using iPhoneMirror::device::is_complete_apple_normal_usb_stack;
    const std::vector<std::wstring> libusb0{L"libusb0"};
    const std::vector<std::wstring> libusb0_mixed_case{L"LiBuSb0"};
    const std::vector<std::wstring> apple_lower{L"AppleLowerFilter"};
    const std::vector<std::wstring> apple_kmdf{L"AppleKmdfFilter"};
    const std::vector<std::wstring> apple_lower_mixed_case{L"aPpLeLoWeRfIlTeR"};
    const std::vector<std::wstring> no_filters;

    check(is_complete_apple_normal_usb_stack({true, true, true}),
        "normal Apple USB recovery requires the parent and both essential interfaces");
    check(!is_complete_apple_normal_usb_stack({true, false, true}) &&
            !is_complete_apple_normal_usb_stack({true, true, false}) &&
            !is_complete_apple_normal_usb_stack({false, true, true}),
        "a partial WPD, management, or parent recovery is never reported as normal");

    check(is_unsafe_apple_usb_filter_combination(libusb0, apple_lower),
        "libusb0 plus AppleLowerFilter is diagnosed as a high-risk stack");
    check(is_unsafe_apple_usb_filter_combination(libusb0, apple_kmdf),
        "libusb0 plus AppleKmdfFilter is diagnosed as a high-risk stack");
    check(is_unsafe_apple_usb_filter_combination(
            libusb0_mixed_case, apple_lower_mixed_case),
        "Apple USB filter safety matching is case-insensitive");
    check(!is_unsafe_apple_usb_filter_combination(libusb0, no_filters),
        "libusb0 without an Apple lower filter is not this unsafe combination");
    check(!is_unsafe_apple_usb_filter_combination(no_filters, apple_lower),
        "an Apple lower filter without libusb0 is not this unsafe combination");

    check(apple_usb_parent_instance_matches_serial(
            L"USB\\VID_05AC&PID_12A8\\0000810100044D600A22001E",
            "00008101-00044D600A22001E"),
        "Apple USB parent identity matches normalized exact serial forms");
    check(!apple_usb_parent_instance_matches_serial(
            L"USB\\VID_05AC&PID_12A8\\00008150001903580A9B401C",
            "00008101-00044D600A22001E") &&
        !apple_usb_parent_instance_matches_serial(
            L"USB\\VID_05AC&PID_12A8&MI_01\\0000810100044D600A22001E",
            "00008101-00044D600A22001E"),
        "Apple USB parent identity rejects another phone and interface children");
    check(is_apple_usb_parent_instance_id(
              L"USB\\VID_05AC&PID_12A8\\0000810100044D600A22001E") &&
            !is_apple_usb_parent_instance_id(
              L"USB\\VID_05AC&PID_12A8&MI_00\\7&2F771A7E&3&0000") &&
            !is_apple_usb_parent_instance_id(
              L"USB\\VID_05AC&PID_12A8&MI_01\\7&2F771A7E&3&0001") &&
            !is_apple_usb_parent_instance_id(
              L"USB\\VID_1234&PID_12A8\\0000810100044D600A22001E"),
        "physical Apple USB discovery counts a composite parent once and rejects children");

    check(is_apple_audio_adapter_product_id(0x110A) &&
            !is_apple_audio_adapter_product_id(0x12A8),
        "Apple USB-C audio adapter is excluded without excluding an iPhone product");
    check(is_apple_mobile_capture_product_id(0x1290) &&
            is_apple_mobile_capture_product_id(0x12A8) &&
            !is_apple_mobile_capture_product_id(0x12A7) &&
            !is_apple_mobile_capture_product_id(0x1200) &&
            !is_apple_mobile_capture_product_id(0x110A) &&
            !is_apple_mobile_capture_product_id(0x200E) &&
            is_apple_mobile_capture_parent_instance_id(
                L"USB\\VID_05AC&PID_12A8\\0000810100044D600A22001E") &&
            is_apple_mobile_capture_parent_instance_id(
                L"usb\\vid_05ac&pid_12a8\\0000810100044d600a22001e") &&
            !is_apple_mobile_capture_parent_instance_id(
                L"USB\\VID_05AC&PID_110A\\0000000000000000"),
        "only Apple mobile USB parents can become capture targets regardless of case");

    constexpr auto interface_path =
        LR"(\\?\USB#VID_05AC&PID_12A8#0000810100044D600A22001E#{f9f3ff14-ae21-48a0-8a25-8011a7a931d9})";
    check(libusb0_apple_interface_path_matches(interface_path, 0x12a8,
            "00008101-00044D600A22001E"),
        "libusb0 interface readiness matches the exact Apple VID, PID and serial");
    check(!libusb0_apple_interface_path_matches(interface_path, 0x12ab,
            "00008101-00044D600A22001E") &&
        !libusb0_apple_interface_path_matches(interface_path, 0x12a8,
            "00008150-001903580A9B401C") &&
        !libusb0_apple_interface_path_matches(
            LR"(\\?\USB#VID_05AC&PID_12A8#0000810100044D600A22001E#{a5dcbf10-6530-11d2-901f-00c04fb951ed})",
            0x12a8, "00008101-00044D600A22001E"),
        "libusb0 readiness rejects another product, phone and generic USB interface");
}

void test_active_apple_usb_identity_cache() {
    using namespace iPhoneMirror::transport;
    const AppleUsbIdentity identity{
        .serial = "00008101-00044D600A22001E",
        .topology_id = "test-active-usb:3:2",
    };
    check(cached_active_apple_usb_serial(identity.topology_id).empty(),
        "active USB identity cache started with a stale entry");
    check(retain_active_apple_usb_identity(identity),
        "active USB identity cache rejected the first owner");
    check(apple_usb_serial_equal(
            cached_active_apple_usb_serial(identity.topology_id), identity.serial),
        "active USB identity cache did not return the retained serial");
    check(retain_active_apple_usb_identity(identity),
        "active USB identity cache rejected a matching second owner");

    auto conflicting = identity;
    conflicting.serial = "00008101-0000000000000000";
    check(!retain_active_apple_usb_identity(conflicting),
        "active USB identity cache accepted a conflicting serial");

    release_active_apple_usb_identity(identity.topology_id, identity.serial);
    check(!cached_active_apple_usb_serial(identity.topology_id).empty(),
        "active USB identity cache dropped a shared owner too early");
    release_active_apple_usb_identity(identity.topology_id, identity.serial);
    check(cached_active_apple_usb_serial(identity.topology_id).empty(),
        "active USB identity cache retained a released owner");

}

void test_apple_usb_reenumeration_selection() {
    using namespace iPhoneMirror::transport;

    AppleUsbDevice initial;
    initial.vendor_id = 0x05ac;
    initial.product_id = 0x12ab;
    initial.serial = "00008103000E74501104A01E";
    initial.topology_id = "3:2.4";
    initial.can_open = true;
    initial.configuration_count = 5;
    initial.highest_configuration_value = 5;
    const auto identity = make_apple_usb_identity(initial);
    check(identity.expected_quicktime_configuration == 6 &&
        identity.original_product_id == 0x12ab,
        "modern iPad identity derives appended QuickTime configuration 6");
    check(apple_usb_candidate_in_scope("3:9.9", identity),
        "an exact serial keeps re-enumerated candidates whose topology key changed");
    auto topology_only_identity = identity;
    topology_only_identity.serial.clear();
    check(apple_usb_candidate_in_scope(initial.topology_id,
            topology_only_identity) &&
        !apple_usb_candidate_in_scope("3:9.9", topology_only_identity),
        "a topology-only identity never expands to an unrelated physical device");

    AppleUsbDevice descriptor_unavailable;
    descriptor_unavailable.serial = initial.serial;
    const auto incomplete_identity = make_apple_usb_identity(descriptor_unavailable);
    check(incomplete_identity.expected_quicktime_configuration == 0,
        "missing descriptors do not invent a conventional QuickTime configuration");

    AppleUsbDevice other;
    other.vendor_id = 0x05ac;
    other.product_id = 0x12ab;
    other.serial = "000081010000000000000001";
    other.topology_id = "3:2.3";
    other.can_open = true;
    other.quicktime_configuration = true;
    other.quicktime_endpoints = {
        .configuration = 5, .interface_number = 2,
        .bulk_in = 0x86, .bulk_out = 0x05,
        .bulk_in_packet_size = 512, .bulk_out_packet_size = 512,
    };

    AppleUsbDevice reenumerated = initial;
    reenumerated.product_id = 0x12cd; // PID changes are not device identity.
    reenumerated.address = 19;
    reenumerated.serial.resize(40, '\0');
    reenumerated.configuration_count = 6;
    reenumerated.highest_configuration_value = 6;
    reenumerated.quicktime_configuration = true;
    reenumerated.quicktime_endpoints = {
        .configuration = 6, .interface_number = 4, .alternate_setting = 1,
        .bulk_in = 0x87, .bulk_out = 0x06,
        .bulk_in_packet_size = 1024, .bulk_out_packet_size = 1024,
    };

    const std::vector exact_candidates{other, reenumerated};
    const auto exact = select_apple_usb_device(exact_candidates, identity, true);
    check(exact.index && *exact.index == 1 &&
        exact.match_kind == AppleUsbMatchKind::Serial && !exact.ambiguous,
        "re-enumeration selects the exact iPad despite PID/address changes");

    auto same_model_other = reenumerated;
    same_model_other.serial = other.serial;
    same_model_other.topology_id = other.topology_id;
    same_model_other.address = 20;
    const std::vector same_model_candidates{same_model_other, reenumerated};
    const auto same_model = select_apple_usb_device(same_model_candidates,
        identity, true);
    check(same_model.index && *same_model.index == 1 &&
        same_model.match_kind == AppleUsbMatchKind::Serial,
        "same-model devices with the same PID remain isolated by serial");

    auto serial_temporarily_unreadable = reenumerated;
    serial_temporarily_unreadable.serial.clear();
    const std::vector topology_candidates{other, serial_temporarily_unreadable};
    const auto topology = select_apple_usb_device(topology_candidates,
        identity, true);
    check(topology.index && *topology.index == 1 &&
        topology.match_kind == AppleUsbMatchKind::Topology,
        "unique physical port safely bridges a temporarily unreadable serial");

    auto known_other_device = reenumerated;
    known_other_device.serial = other.serial;
    const std::vector known_other_candidates{known_other_device};
    const auto known_other = select_apple_usb_device(known_other_candidates,
        identity, true);
    check(!known_other.index && known_other.topology_matches == 0,
        "physical-port fallback rejects a known different device serial");

    auto ambiguous = serial_temporarily_unreadable;
    const std::vector ambiguous_candidates{serial_temporarily_unreadable, ambiguous};
    const auto ambiguous_selection = select_apple_usb_device(
        ambiguous_candidates, identity, true);
    check(!ambiguous_selection.index && ambiguous_selection.ambiguous,
        "ambiguous physical matches never cross-bind concurrent devices");

    auto same_pid_wrong_device = other;
    same_pid_wrong_device.topology_id = "3:2.8";
    const std::vector wrong_candidates{same_pid_wrong_device};
    check(!select_apple_usb_device(wrong_candidates, identity, true).index,
        "VID/PID equality alone never selects another connected device");

    const std::vector endpoint_candidates{
        other.quicktime_endpoints, reenumerated.quicktime_endpoints};
    const auto endpoints = select_best_quicktime_endpoints(endpoint_candidates);
    check(endpoints.configuration == 6 && endpoints.interface_number == 4 &&
        endpoints.alternate_setting == 1 && endpoints.bulk_in == 0x87 &&
        endpoints.bulk_out == 0x06,
        "QuickTime endpoint selection supports config 6 and alternate settings");
    const auto conventional = conventional_quicktime_endpoints(identity);
    check(conventional.configuration == 6 &&
        conventional.interface_number == 2 && conventional.bulk_in == 0x86 &&
        conventional.bulk_out == 0x05,
        "stale-descriptor fallback uses the derived appended configuration");

    const auto diagnostic = describe_apple_usb_candidates(exact_candidates,
        identity);
    check(diagnostic.find("configs=6/6") != std::string::npos &&
        diagnostic.find("serial_match=true") != std::string::npos,
        "USB selection diagnostics record descriptor and match decisions");

    auto active_reenumerated = reenumerated;
    active_reenumerated.active_configuration =
        active_reenumerated.quicktime_endpoints.configuration;
    active_reenumerated.active_configuration_known = true;
    check(can_initialize_libusb0_quicktime_configuration(
            AppleUsbMatchKind::Serial, active_reenumerated,
            active_reenumerated.quicktime_endpoints),
        "libusb0 configuration initialization accepts an exact serial and descriptor-backed interface");
    check(!can_initialize_libusb0_quicktime_configuration(
            AppleUsbMatchKind::Topology, active_reenumerated,
            active_reenumerated.quicktime_endpoints),
        "libusb0 configuration initialization rejects topology-only matches");
    check(!can_initialize_libusb0_quicktime_configuration(
            AppleUsbMatchKind::None, active_reenumerated,
            active_reenumerated.quicktime_endpoints),
        "libusb0 configuration initialization rejects an unverified match");
    auto inactive_reenumerated = active_reenumerated;
    inactive_reenumerated.active_configuration = 4;
    check(!can_initialize_libusb0_quicktime_configuration(
            AppleUsbMatchKind::Serial, inactive_reenumerated,
            inactive_reenumerated.quicktime_endpoints),
        "libusb0 configuration initialization rejects a retained descriptor in a normal active configuration");
    auto invented_endpoints = active_reenumerated.quicktime_endpoints;
    invented_endpoints.configuration = 5;
    check(!can_initialize_libusb0_quicktime_configuration(
            AppleUsbMatchKind::Serial, active_reenumerated, invented_endpoints),
        "libusb0 configuration initialization rejects endpoints not present in the selected descriptor");
    invented_endpoints = active_reenumerated.quicktime_endpoints;
    invented_endpoints.bulk_in ^= 0x01;
    check(!can_initialize_libusb0_quicktime_configuration(
            AppleUsbMatchKind::Serial, active_reenumerated, invented_endpoints),
        "libusb0 configuration initialization rejects descriptor-mismatched bulk endpoints");
    check(is_libusb0_invalid_configuration_claim(-22,
            "libusb0-dll:err [claim_interface] could not claim interface 2, invalid configuration 0"),
        "libusb0 invalid-configuration claim is narrowly recognized");
    check(!is_libusb0_invalid_configuration_claim(-22,
            "libusb0-dll:err [claim_interface] could not claim interface 2, busy"),
        "libusb0 busy claim does not authorize reconfiguration");
    check(!is_libusb0_invalid_configuration_claim(-16,
            "libusb0-dll:err [claim_interface] could not claim interface 2, invalid configuration 0"),
        "other libusb0 claim errors do not authorize reconfiguration");
    const std::array<std::uint8_t, 32> quicktime_descriptor{
        9, 2, 32, 0, 1, 5, 0, 0x80, 50,
        9, 4, 2, 0, 2, 0xff, 0x2a, 0, 0,
        7, 5, 0x81, 2, 0x00, 0x02, 0,
        7, 5, 0x02, 2, 0x00, 0x02, 0,
    };
    const auto parsed_quicktime = parse_libusb0_quicktime_configuration(
        quicktime_descriptor, 5);
    check(parsed_quicktime.configuration == 5 &&
        parsed_quicktime.interface_number == 2 &&
        parsed_quicktime.bulk_in == 0x81 &&
        parsed_quicktime.bulk_out == 0x02,
        "single-handle readiness parses a descriptor-backed QuickTime interface");
    auto truncated_quicktime = quicktime_descriptor;
    truncated_quicktime[18] = 64;
    check(parse_libusb0_quicktime_configuration(
            truncated_quicktime, 5).configuration == 0 &&
        parse_libusb0_quicktime_configuration(
            quicktime_descriptor, 6).configuration == 0,
        "single-handle readiness rejects truncated and unexpected configurations");
    auto active_quicktime = reenumerated;
    active_quicktime.active_configuration =
        active_quicktime.quicktime_endpoints.configuration;
    active_quicktime.active_configuration_known = true;
    check(is_libusb0_quicktime_configuration_active(active_quicktime),
        "matching active and descriptor configurations identify a reusable QuickTime node");
    active_quicktime.active_configuration = 4;
    check(!is_libusb0_quicktime_configuration_active(active_quicktime),
        "a retained QuickTime descriptor does not make the normal active configuration reusable");
    active_quicktime.active_configuration = 0;
    check(!is_libusb0_quicktime_configuration_active(active_quicktime),
        "an unknown active configuration is never assumed to be QuickTime");
    active_quicktime.active_configuration =
        active_quicktime.quicktime_endpoints.configuration;
    active_quicktime.active_configuration_known = false;
    check(!is_libusb0_quicktime_configuration_active(active_quicktime),
        "a configuration value without a successful GET_CONFIGURATION is not trusted");
}

void test_media_foundation_decoder() {
    const auto packet = decode_framed(read_fixture("fixtures/quicktime_video_hack/asyn-feed"));
    const auto envelope = iPhoneMirror::coremedia::parse_sample_envelope(packet.payload);
    const auto sample = iPhoneMirror::coremedia::parse_sample_buffer(envelope.serialized_sample_buffer);
    check(sample.format.has_value(), "decoder fixture has video format");
    if (!sample.format) return;
    iPhoneMirror::media::MediaFoundationH264Decoder decoder(
        iPhoneMirror::media::DecoderPreference::Auto, true);
    auto oversized = *sample.format;
    oversized.width = iPhoneMirror::media::detail::MaxDecodedVideoDimension + 1;
    check_throws([&] { decoder.configure(oversized, 60, 1); },
        "Media Foundation rejects oversized H264 dimensions before allocation");
    decoder.prepare_h264();
    decoder.configure(*sample.format, 60, 1);
    check(!decoder.selected_decoder_name().empty() &&
        decoder.output_pixel_format() == iPhoneMirror::media::PixelFormat::Nv12,
        "decoder reports the selected MFT and negotiated output format");
    std::vector<iPhoneMirror::media::DecodedFrame> frames;
    for (int index = 0; index < 8 && frames.empty(); ++index) {
        auto decoded = decoder.decode(sample.sample_data, static_cast<std::int64_t>(index) * 166667, 166667);
        for (auto& frame : decoded) frames.push_back(std::move(frame));
    }
    if (frames.empty()) {
        auto drained = decoder.drain();
        for (auto& frame : drained) frames.push_back(std::move(frame));
    }
    check(!frames.empty(), "Media Foundation decodes captured H264 IDR");
    if (!frames.empty()) {
        check(frames.back().width == 1126 && frames.back().height == 2436, "decoded NV12 dimensions match format");
        check(!frames.back().nv12.empty() || frames.back().gpu_frame,
            "decoded NV12 frame contains CPU pixels or a shared GPU frame");
    }

    // The hardware readback keeps one frame in flight. Draining must include
    // the final picture with its original timestamp, and flushing must discard
    // that pending picture before a new timeline starts.
    decoder.flush();
    frames.clear();
    constexpr std::int64_t restarted_timestamp = 70'000'000;
    for (int index = 0; index < 4; ++index) {
        auto decoded = decoder.decode(sample.sample_data,
            restarted_timestamp + static_cast<std::int64_t>(index) * 166667, 166667);
        for (auto& frame : decoded) frames.push_back(std::move(frame));
    }
    for (auto& frame : decoder.drain()) frames.push_back(std::move(frame));
    check(frames.size() == 4, "decoder drain includes every pipelined readback frame");
    for (std::size_t index = 0; index < frames.size(); ++index) {
        check(frames[index].timestamp_100ns == restarted_timestamp +
            static_cast<std::int64_t>(index) * 166667,
            "pipelined GPU readback preserves frame order and original timestamps after flush");
    }

    iPhoneMirror::media::MediaFoundationH264Decoder software_decoder(
        iPhoneMirror::media::DecoderPreference::SoftwareCompatible);
    software_decoder.configure(*sample.format, 60, 1);
    check(!software_decoder.selected_decoder_is_hardware(),
        "software-compatible H264 policy explicitly selects CPU decoding");
    std::vector<iPhoneMirror::media::DecodedFrame> software_frames;
    for (int index = 0; index < 8 && software_frames.empty(); ++index) {
        auto decoded = software_decoder.decode(sample.sample_data,
            static_cast<std::int64_t>(index) * 166667, 166667);
        for (auto& frame : decoded) software_frames.push_back(std::move(frame));
    }
    if (software_frames.empty()) {
        auto drained = software_decoder.drain();
        for (auto& frame : drained) software_frames.push_back(std::move(frame));
    }
    check(!software_frames.empty(),
        "software-compatible Media Foundation decoder still decodes captured H264");
}

void test_decoder_switch_transaction() {
    using iPhoneMirror::capture::detail::DecoderPreferenceState;
    using iPhoneMirror::capture::detail::DecoderPreferenceUpdate;
    using iPhoneMirror::capture::detail::DecoderSwitchCoordinator;
    using iPhoneMirror::capture::detail::trial_and_commit_decoder;
    using iPhoneMirror::capture::DecoderRuntimeMode;
    using iPhoneMirror::capture::DecoderSwitchPhase;
    using iPhoneMirror::media::DecoderPreference;

    DecoderSwitchCoordinator coordinator(DecoderPreference::Auto);
    const auto initial_status = coordinator.status();
    check(initial_status.phase == DecoderSwitchPhase::Applied &&
        initial_status.requested == DecoderPreference::Auto &&
        initial_status.applied == DecoderPreference::Auto &&
        initial_status.requested_generation == initial_status.applied_generation &&
        initial_status.runtime_mode == DecoderRuntimeMode::Unknown,
        "decoder switch status starts applied without inventing an acceleration mode");
    auto active_decoder = std::make_unique<int>(1);
    const auto hardware_request = coordinator.request(
        DecoderPreference::HardwarePreferred);
    const auto pending_status = coordinator.status();
    check(pending_status.phase == DecoderSwitchPhase::Pending &&
        pending_status.requested == DecoderPreference::HardwarePreferred &&
        pending_status.applied == DecoderPreference::Auto &&
        pending_status.requested_generation > pending_status.applied_generation,
        "decoder request remains pending until its trial decode commits");
    bool trial_completed{};
    bool commit_observed_trial{};
    std::vector<int> accepted_output{7};
    auto replacement = std::make_unique<int>(2);
    const bool empty_output_committed = trial_and_commit_decoder(
        coordinator, hardware_request.current, replacement,
        [&](auto& candidate) {
            trial_completed = candidate && *candidate == 2;
            return std::vector<int>{};
        },
        [&](std::unique_ptr<int>&& accepted_decoder,
            std::vector<int>&& trial_output) noexcept {
            commit_observed_trial = trial_completed;
            active_decoder.swap(accepted_decoder);
            accepted_output.swap(trial_output);
        }, DecoderRuntimeMode::Hardware);
    check(empty_output_committed && commit_observed_trial &&
        active_decoder && *active_decoder == 2 && replacement &&
        *replacement == 1 && accepted_output.empty(),
        "decoder switch commits only after a successful trial decode, including empty output");
    const auto hardware_status = coordinator.status();
    check(hardware_status.phase == DecoderSwitchPhase::Applied &&
        hardware_status.applied == DecoderPreference::HardwarePreferred &&
        hardware_status.runtime_mode == DecoderRuntimeMode::Hardware,
        "committed decoder status exposes the applied policy and actual engine");

    const auto software_request = coordinator.request(
        DecoderPreference::SoftwareCompatible);
    replacement = std::make_unique<int>(3);
    bool failed_candidate_committed{};
    bool trial_threw{};
    try {
        (void)trial_and_commit_decoder(
            coordinator, software_request.current, replacement,
            [](auto&) -> std::vector<int> {
                throw std::runtime_error("synthetic decoder rejection");
            },
            [&](auto&&, auto&&) noexcept {
                failed_candidate_committed = true;
            });
    } catch (const std::runtime_error&) {
        trial_threw = true;
    }
    check(trial_threw && !failed_candidate_committed && active_decoder &&
        *active_decoder == 2 && replacement && *replacement == 3,
        "failed candidate trial decode retains the known-good decoder");
    check(coordinator.mark_failed_if_current(software_request.current),
        "current decoder rejection records a failed generation");
    const auto failed_status = coordinator.status();
    check(failed_status.phase == DecoderSwitchPhase::Failed &&
        failed_status.requested == DecoderPreference::SoftwareCompatible &&
        failed_status.applied == DecoderPreference::HardwarePreferred &&
        failed_status.runtime_mode == DecoderRuntimeMode::Hardware,
        "failed decoder status keeps reporting the known-good active engine");

    const auto stale_request = coordinator.request(DecoderPreference::Auto);
    replacement = std::make_unique<int>(4);
    DecoderPreferenceUpdate superseding_request;
    const bool stale_candidate_committed = trial_and_commit_decoder(
        coordinator, stale_request.current, replacement,
        [&](auto&) {
            superseding_request = coordinator.request(
                DecoderPreference::HardwarePreferred);
            return std::vector<int>{11};
        },
        [&](auto&&, auto&&) noexcept {
            failed_candidate_committed = true;
        });
    check(!stale_candidate_committed && superseding_request.changed &&
        coordinator.requested() == superseding_request.current &&
        active_decoder && *active_decoder == 2 && replacement &&
        *replacement == 4,
        "candidate decoded for a superseded generation cannot replace the active decoder");
    check(!coordinator.mark_failed_if_current(stale_request.current) &&
        coordinator.status().phase == DecoderSwitchPhase::Pending,
        "a stale decoder failure cannot poison the superseding request status");

    DecoderSwitchCoordinator synchronized(DecoderPreference::Auto);
    const DecoderPreferenceState expected = synchronized.request(
        DecoderPreference::HardwarePreferred).current;
    std::promise<void> commit_entered_promise;
    auto commit_entered = commit_entered_promise.get_future();
    std::promise<void> release_commit_promise;
    auto release_commit = release_commit_promise.get_future();
    std::promise<void> setter_finished_promise;
    auto setter_finished = setter_finished_promise.get_future();
    bool commit_succeeded{};
    DecoderPreferenceUpdate concurrent_update;
    std::jthread commit_thread([&] {
        commit_succeeded = synchronized.commit_if_current(expected, [&] {
            commit_entered_promise.set_value();
            release_commit.wait();
        });
    });
    if (commit_entered.wait_for(std::chrono::seconds(1)) !=
        std::future_status::ready) {
        check(false, "decoder commit transaction enters its synchronized boundary");
        release_commit_promise.set_value();
        commit_thread.join();
        return;
    }
    std::jthread setter_thread([&] {
        concurrent_update = synchronized.request(
            DecoderPreference::SoftwareCompatible);
        setter_finished_promise.set_value();
    });
    check(setter_finished.wait_for(std::chrono::milliseconds(50)) ==
        std::future_status::timeout,
        "decoder preference publication cannot cross the final recheck and swap boundary");
    release_commit_promise.set_value();
    commit_thread.join();
    setter_thread.join();
    check(commit_succeeded && concurrent_update.changed &&
        concurrent_update.previous == expected &&
        synchronized.requested() == concurrent_update.current,
        "a request arriving during commit is published as the next generation");
}

void test_wireless_decoder_status() {
    using iPhoneMirror::capture::DecoderRuntimeMode;
    using iPhoneMirror::capture::DecoderSwitchPhase;
    using iPhoneMirror::capture::WirelessCaptureSession;
    using iPhoneMirror::media::DecoderPreference;

    WirelessCaptureSession session(nullptr, L"test-wireless-device", {});
    session.set_decoder_preference(DecoderPreference::HardwarePreferred);
    const auto status = session.decoder_switch_status();
    check(status.phase == DecoderSwitchPhase::Applied &&
        status.requested == DecoderPreference::HardwarePreferred &&
        status.applied == DecoderPreference::HardwarePreferred &&
        status.runtime_mode == DecoderRuntimeMode::External,
        "wireless session reports the external receiver decoder instead of detecting forever");
}

void test_external_media_source() {
    using iPhoneMirror::capture::WirelessCaptureSession;
    iPhoneMirror::capture::CapturePreferences preferences;
    preferences.play_audio = false;
    WirelessCaptureSession first(L"coredevice-test-a", preferences);
    WirelessCaptureSession second(L"coredevice-test-b", preferences);
    first.start(); second.start();
    std::vector<std::uint8_t> pixels(4 * 8 * 3 / 2, 96);
    std::fill(pixels.begin() + 32, pixels.begin() + 40, std::uint8_t{112});
    std::fill(pixels.begin() + 40, pixels.end(), std::uint8_t{144});
    check(first.publish_external(1, 4, 8, pixels), "CoreDevice accepts complete I420");
    check(first.latest_frame() && !second.latest_frame(), "CoreDevice sessions isolate frames");
    check(first.snapshot().width == 4 && first.snapshot().height == 8,
        "CoreDevice publishes decoded dimensions");
    check(!first.publish_external(1, 8192, 8192, pixels) &&
        !first.publish_external(1, 3, 8, pixels) && !first.publish_external(9, 4, 8, pixels),
        "CoreDevice rejects mismatched and unknown frames");
    check(first.snapshot().video_frames == 1, "rejected CoreDevice frames do not advance counters");
    check(first.publish_external(1, 8, 4, pixels) && first.snapshot().width == 8,
        "CoreDevice rotation follows a complete decoded frame");
    pixels[0] = 77;
    check(first.publish_external(8, 4, 8, pixels) &&
        first.snapshot().width == 8 && first.snapshot().height == 4 &&
        first.latest_frame()->device_orientation_turns == 1U &&
        first.latest_frame()->nv12[7] == 77,
        "CoreDevice rotates a raw portrait panel clockwise and preserves its physical direction");
    check(first.publish_external(8, 8, 4, pixels) && first.latest_frame()->nv12[0] == 77,
        "CoreDevice does not rotate pixels already encoded in landscape");
    std::this_thread::sleep_for(std::chrono::milliseconds(520));
    check(first.publish_external(8, 4, 8, pixels) && first.snapshot().fps > 0,
        "Continuous CoreDevice frames must not reset the FPS sample");
    std::vector<std::uint8_t> odd_pixels(3 * 5 + 2 * 2 * 3, 128);
    check(first.publish_external(1, 3, 5, odd_pixels) && first.snapshot().width == 3 && first.latest_frame(),
        "CoreDevice preserves odd native panel dimensions with ceil-sized chroma planes");
    first.external_state(false);
    check(first.latest_frame() != nullptr, "CoreDevice recovery retains the last complete frame");
    first.stop();
    check(!first.publish_external(1, 4, 8, pixels), "stopped CoreDevice source rejects late media");
}

void test_capture_media_safety_helpers() {
    using iPhoneMirror::capture::detail::ProtectedVideoDetector;
    using iPhoneMirror::capture::detail::FastStreamReconnectGate;
    using iPhoneMirror::capture::detail::StreamingSilenceWatchdog;
    using iPhoneMirror::capture::detail::VideoQueueAction;
    using iPhoneMirror::capture::detail::VideoQueueBudget;

    const auto odd_nv12 = iPhoneMirror::media::detail::checked_nv12_buffer_size(3, 3);
    check(odd_nv12 && *odd_nv12 == 20,
        "checked NV12 size uses even stride and rounded chroma height");
    const auto maximum_nv12 = iPhoneMirror::media::detail::checked_nv12_buffer_size(
        iPhoneMirror::media::detail::MaxDecodedVideoDimension,
        iPhoneMirror::media::detail::MaxDecodedVideoDimension);
    check(maximum_nv12 && *maximum_nv12 == 100663296,
        "maximum supported NV12 dimensions have a checked 64-bit size");
    check(!iPhoneMirror::media::detail::checked_nv12_buffer_size(0, 1080) &&
        !iPhoneMirror::media::detail::checked_nv12_buffer_size(8193, 1080) &&
        !iPhoneMirror::media::detail::checked_nv12_buffer_size(UINT32_MAX, UINT32_MAX),
        "checked NV12 size rejects zero, oversized, and overflowing dimensions");
    const auto odd_p010 = iPhoneMirror::media::detail::checked_video_buffer_size(
        3, 3, iPhoneMirror::media::PixelFormat::P010);
    check(odd_p010 && *odd_p010 == 40,
        "checked P010 size uses two-byte components and an even chroma stride");
    const auto maximum_p010 = iPhoneMirror::media::detail::checked_video_buffer_size(
        iPhoneMirror::media::detail::MaxDecodedVideoDimension,
        iPhoneMirror::media::detail::MaxDecodedVideoDimension,
        iPhoneMirror::media::PixelFormat::P010);
    check(maximum_p010 && *maximum_p010 == 201326592,
        "maximum supported P010 allocation remains bounded");

    iPhoneMirror::media::DecodedFrame nv12_frame;
    nv12_frame.width = 4;
    nv12_frame.height = 4;
    nv12_frame.stride = 4;
    nv12_frame.pixel_format = iPhoneMirror::media::PixelFormat::Nv12;
    nv12_frame.color.range = iPhoneMirror::coremedia::ColorRange::Limited;
    nv12_frame.nv12 = {
        1, 2, 3, 4,
        5, 6, 7, 8,
        9, 10, 11, 12,
        13, 14, 15, 16,
        101, 102, 103, 104,
        105, 106, 107, 108,
    };
    std::vector<std::uint8_t> letterboxed(8U * 8U * 3U / 2U);
    check(iPhoneMirror::media::detail::copy_nv12_frame_letterboxed(
            nv12_frame, letterboxed, 8, 8),
        "NV12 recording export accepts a valid decoded frame");
    std::vector<std::uint8_t> expected_letterbox(letterboxed.size(),
        std::uint8_t{16});
    std::fill(expected_letterbox.begin() + 64, expected_letterbox.end(),
        std::uint8_t{128});
    for (std::size_t row{}; row < 4; ++row) {
        std::copy_n(nv12_frame.nv12.begin() + static_cast<std::ptrdiff_t>(row * 4),
            4, expected_letterbox.begin() +
                static_cast<std::ptrdiff_t>((row + 2) * 8 + 2));
    }
    for (std::size_t row{}; row < 2; ++row) {
        std::copy_n(nv12_frame.nv12.begin() +
                static_cast<std::ptrdiff_t>(16 + row * 4), 4,
            expected_letterbox.begin() +
                static_cast<std::ptrdiff_t>(64 + (row + 1) * 8 + 2));
    }
    check(letterboxed == expected_letterbox,
        "NV12 recording export centers content with limited-range black bars");

    iPhoneMirror::media::DecodedFrame p010_frame;
    p010_frame.width = 4;
    p010_frame.height = 4;
    p010_frame.stride = 8;
    p010_frame.pixel_format = iPhoneMirror::media::PixelFormat::P010;
    p010_frame.color.range = iPhoneMirror::coremedia::ColorRange::Limited;
    p010_frame.nv12.resize(48);
    for (std::size_t component{}; component < 24; ++component) {
        p010_frame.nv12[component * 2] = 0x55;
        p010_frame.nv12[component * 2 + 1] =
            static_cast<std::uint8_t>(component + 1);
    }
    std::vector<std::uint8_t> p010_output(24);
    check(iPhoneMirror::media::detail::copy_nv12_frame_letterboxed(
            p010_frame, p010_output, 4, 4),
        "P010 recording export accepts a valid decoded frame");
    check(std::all_of(p010_output.begin(), p010_output.end(),
            [index = std::size_t{}](std::uint8_t value) mutable {
                return value == ++index;
            }),
        "P010 recording export reduces each component to its high eight bits");
    iPhoneMirror::media::DecodedFrame full_range_gray;
    full_range_gray.width = 4;
    full_range_gray.height = 4;
    full_range_gray.stride = 4;
    full_range_gray.pixel_format = iPhoneMirror::media::PixelFormat::Nv12;
    full_range_gray.color.primaries =
        iPhoneMirror::coremedia::ColorPrimaries::Bt709;
    full_range_gray.color.transfer =
        iPhoneMirror::coremedia::TransferFunction::Bt709;
    full_range_gray.color.matrix =
        iPhoneMirror::coremedia::MatrixCoefficients::Bt709;
    full_range_gray.color.range =
        iPhoneMirror::coremedia::ColorRange::Full;
    full_range_gray.nv12.assign(24, 128);
    std::fill_n(full_range_gray.nv12.data(), 16, std::uint8_t{243});
    std::vector<std::uint8_t> canonical_output(24);
    check(iPhoneMirror::media::detail::copy_nv12_frame_letterboxed_sdr(
            full_range_gray, canonical_output, 4, 4) &&
            std::all_of(canonical_output.begin(), canonical_output.begin() + 16,
                [](std::uint8_t value) { return value == 243; }) &&
            std::all_of(canonical_output.begin() + 16, canonical_output.end(),
                [](std::uint8_t value) { return value == 128; }),
        "full-range SDR NV12 export preserves gray 243 and neutral chroma");
    auto padded_nv12 = full_range_gray;
    padded_nv12.stride = 8;
    constexpr std::size_t padded_height = 6;
    padded_nv12.nv12.assign(8 * (padded_height + padded_height / 2), 0xCC);
    for (std::size_t row = 0; row < 4; ++row)
        std::copy_n(full_range_gray.nv12.data() + row * 4, 4,
            padded_nv12.nv12.data() + row * 8);
    for (std::size_t row = 0; row < 2; ++row)
        std::copy_n(full_range_gray.nv12.data() + 16 + row * 4, 4,
            padded_nv12.nv12.data() + (padded_height + row) * 8);
    std::vector<std::uint8_t> padded_export(24, 0xA5);
    check(iPhoneMirror::media::detail::copy_nv12_frame_letterboxed_sdr(
            padded_nv12, padded_export, 4, 4) && padded_export == canonical_output,
        "full-size NV12 export skips stride and allocation-height padding");
    std::vector<std::uint8_t> scaled_canonical_output(8U * 8U * 3U / 2U);
    check(iPhoneMirror::media::detail::copy_nv12_frame_letterboxed_sdr(
            full_range_gray, scaled_canonical_output, 8, 8) &&
            [&] {
                for (std::uint32_t y{}; y < 8; ++y)
                    for (std::uint32_t x{}; x < 8; ++x) {
                        const auto expected = x >= 2 && x < 6 && y >= 2 && y < 6
                            ? std::uint8_t{243} : std::uint8_t{0};
                        if (scaled_canonical_output[y * 8U + x] != expected)
                            return false;
                    }
                return true;
            }(),
        "scaled full-range SDR NV12 export keeps gray levels and black bars");
    iPhoneMirror::media::DecodedFrame p010_reference = p010_frame;
    p010_reference.color.range = iPhoneMirror::coremedia::ColorRange::Limited;
    p010_reference.nv12.assign(48, 0);
    for (std::size_t component{}; component < 16; ++component) {
        const auto value = static_cast<std::uint16_t>(940U << 6U);
        p010_reference.nv12[component * 2] =
            static_cast<std::uint8_t>(value & 0xffU);
        p010_reference.nv12[component * 2 + 1] =
            static_cast<std::uint8_t>(value >> 8U);
    }
    for (std::size_t component{}; component < 8; ++component) {
        const auto offset = 32U + component * 2U;
        const auto value = static_cast<std::uint16_t>(512U << 6U);
        p010_reference.nv12[offset] = static_cast<std::uint8_t>(value & 0xffU);
        p010_reference.nv12[offset + 1U] =
            static_cast<std::uint8_t>(value >> 8U);
    }
    std::fill(canonical_output.begin(), canonical_output.end(), std::uint8_t{0});
    check(iPhoneMirror::media::detail::copy_nv12_frame_letterboxed_sdr(
            p010_reference, canonical_output, 4, 4) &&
            std::all_of(canonical_output.begin(), canonical_output.begin() + 16,
                [](std::uint8_t value) { return value >= 254; }) &&
            std::all_of(canonical_output.begin() + 16, canonical_output.end(),
                [](std::uint8_t value) { return value == 128; }),
        "limited-range P010 reference white is tone-mapped to SDR white");
    for (std::size_t component{}; component < 16; ++component) {
        const auto value = static_cast<std::uint16_t>(64U << 6U);
        p010_reference.nv12[component * 2] =
            static_cast<std::uint8_t>(value & 0xffU);
        p010_reference.nv12[component * 2 + 1] =
            static_cast<std::uint8_t>(value >> 8U);
    }
    std::fill(canonical_output.begin(), canonical_output.end(), std::uint8_t{0});
    check(iPhoneMirror::media::detail::copy_nv12_frame_letterboxed_sdr(
            p010_reference, canonical_output, 4, 4) &&
            std::all_of(canonical_output.begin(), canonical_output.begin() + 16,
                [](std::uint8_t value) { return value == 0; }) &&
            std::all_of(canonical_output.begin() + 16, canonical_output.end(),
                [](std::uint8_t value) { return value == 128; }),
        "limited-range P010 reference black is normalized to SDR black");
    p010_frame.nv12.pop_back();
    check(!iPhoneMirror::media::detail::copy_nv12_frame_letterboxed(
            p010_frame, p010_output, 4, 4) &&
        !iPhoneMirror::media::detail::copy_nv12_frame_letterboxed(
            nv12_frame, letterboxed, 3, 4),
        "NV12 recording export rejects truncated sources and odd output sizes");

    using iPhoneMirror::media::detail::DecoderAcceleration;
    check(iPhoneMirror::media::detail::classify_dxva_mode(0) ==
            DecoderAcceleration::Unknown &&
        iPhoneMirror::media::detail::classify_dxva_mode(1) ==
            DecoderAcceleration::Software &&
        iPhoneMirror::media::detail::classify_dxva_mode(2) ==
            DecoderAcceleration::Hardware &&
        iPhoneMirror::media::detail::classify_dxva_mode(3) ==
            DecoderAcceleration::Hardware &&
        iPhoneMirror::media::detail::classify_dxva_mode(4) ==
            DecoderAcceleration::Hardware &&
        iPhoneMirror::media::detail::classify_dxva_mode(5) ==
            DecoderAcceleration::Unknown,
        "DXVA mode classification only resolves documented SW/MC/IDCT/VLD values");

    const auto odd_dxgi_nv12 =
        iPhoneMirror::media::detail::checked_dxgi_readback_layout(
            3, 3, 3, 3, 1, 1, 0, 1, 4,
            iPhoneMirror::media::PixelFormat::Nv12);
    check(odd_dxgi_nv12 && odd_dxgi_nv12->minimum_row_pitch == 4 &&
            odd_dxgi_nv12->row_count == 5 && odd_dxgi_nv12->total_bytes == 20,
        "DXGI NV12 layout rounds odd luma width and chroma height safely");
    const auto padded_dxgi_p010 =
        iPhoneMirror::media::detail::checked_dxgi_readback_layout(
            3, 3, 4, 4, 2, 3, 4, 1, 8,
            iPhoneMirror::media::PixelFormat::P010);
    check(padded_dxgi_p010 && padded_dxgi_p010->minimum_row_pitch == 8 &&
            padded_dxgi_p010->row_count == 6 &&
            padded_dxgi_p010->total_bytes == 48,
        "DXGI P010 layout accepts a mip-zero array slice and padded allocation");
    check(!iPhoneMirror::media::detail::checked_dxgi_readback_layout(
            3, 3, 4, 4, 2, 3, 3, 1, 8,
            iPhoneMirror::media::PixelFormat::P010) &&
        !iPhoneMirror::media::detail::checked_dxgi_readback_layout(
            3, 3, 4, 4, 1, 1, 0, 2, 8,
            iPhoneMirror::media::PixelFormat::P010) &&
        !iPhoneMirror::media::detail::checked_dxgi_readback_layout(
            3, 3, 516, 4, 1, 1, 0, 1, 1032,
            iPhoneMirror::media::PixelFormat::P010) &&
        !iPhoneMirror::media::detail::checked_dxgi_readback_layout(
            3, 3, 4, 4, 1, 1, 0, 1, 6,
            iPhoneMirror::media::PixelFormat::P010),
        "DXGI readback rejects nonzero mips, multisampling, excess padding, and short rows");
    const auto near_limit_dxgi =
        iPhoneMirror::media::detail::checked_dxgi_readback_layout(
            8192, 8192, 8192, 8192, 1, 1, 0, 1, 21844,
            iPhoneMirror::media::PixelFormat::P010);
    check(near_limit_dxgi &&
            near_limit_dxgi->total_bytes <=
                iPhoneMirror::media::detail::MaxDxgiReadbackBytes &&
        !iPhoneMirror::media::detail::checked_dxgi_readback_layout(
            8192, 8192, 8192, 8192, 1, 1, 0, 1, 21846,
            iPhoneMirror::media::PixelFormat::P010),
        "DXGI readback enforces the 256 MiB mapped allocation ceiling");

    iPhoneMirror::coremedia::VideoColorDescription sdr_color{
        .primaries = iPhoneMirror::coremedia::ColorPrimaries::Bt709,
        .transfer = iPhoneMirror::coremedia::TransferFunction::Bt709,
        .matrix = iPhoneMirror::coremedia::MatrixCoefficients::Bt709,
        .range = iPhoneMirror::coremedia::ColorRange::Limited,
    };
    iPhoneMirror::media::DecodedFrame wired_sdr_frame;
    wired_sdr_frame.color = sdr_color;
    iPhoneMirror::capture::detail::normalize_wired_screen_mirroring_color(
        wired_sdr_frame);
    const auto wired_light_gray =
        iPhoneMirror::media::detail::convert_yuv_to_sdr(
            243.0 / 255.0, 128.0 / 255.0, 128.0 / 255.0,
            wired_sdr_frame.color, iPhoneMirror::media::PixelFormat::Nv12);
    check(wired_sdr_frame.color.range ==
            iPhoneMirror::coremedia::ColorRange::Full &&
            std::lround(wired_light_gray.red * 255.0) == 243 &&
            std::lround(wired_light_gray.green * 255.0) == 243 &&
            std::lround(wired_light_gray.blue * 255.0) == 243,
        "wired SDR screen mirroring does not expand gray 243 to white");
    const auto p010_black = iPhoneMirror::media::detail::convert_yuv_to_sdr(
        static_cast<double>(64U << 6U) / 65535.0,
        static_cast<double>(512U << 6U) / 65535.0,
        static_cast<double>(512U << 6U) / 65535.0,
        sdr_color, iPhoneMirror::media::PixelFormat::P010);
    const auto p010_white = iPhoneMirror::media::detail::convert_yuv_to_sdr(
        static_cast<double>(940U << 6U) / 65535.0,
        static_cast<double>(512U << 6U) / 65535.0,
        static_cast<double>(512U << 6U) / 65535.0,
        sdr_color, iPhoneMirror::media::PixelFormat::P010);
    check(p010_black.red < 0.001 && p010_black.green < 0.001 &&
        p010_black.blue < 0.001 && p010_white.red > 0.999 &&
        p010_white.green > 0.999 && p010_white.blue > 0.999,
        "P010 limited-range conversion preserves reference black and white");

    auto hdr_color = sdr_color;
    hdr_color.primaries = iPhoneMirror::coremedia::ColorPrimaries::Bt2020;
    hdr_color.transfer = iPhoneMirror::coremedia::TransferFunction::Pq;
    hdr_color.matrix = iPhoneMirror::coremedia::MatrixCoefficients::Bt2020;
    hdr_color.range = iPhoneMirror::coremedia::ColorRange::Full;
    hdr_color.hdr.max_mastering_luminance = 1000;
    iPhoneMirror::media::DecodedFrame wired_hdr_frame;
    wired_hdr_frame.color = hdr_color;
    wired_hdr_frame.color.range = iPhoneMirror::coremedia::ColorRange::Limited;
    iPhoneMirror::capture::detail::normalize_wired_screen_mirroring_color(
        wired_hdr_frame);
    check(wired_hdr_frame.color.range ==
            iPhoneMirror::coremedia::ColorRange::Limited,
        "wired HDR frames retain decoder-provided nominal range metadata");
    const auto tone_mapped = iPhoneMirror::media::detail::convert_yuv_to_sdr(
        0.75, static_cast<double>(512U << 6U) / 65535.0,
        static_cast<double>(512U << 6U) / 65535.0,
        hdr_color, iPhoneMirror::media::PixelFormat::P010);
    check(std::isfinite(tone_mapped.red) && tone_mapped.red > 0.8 &&
        tone_mapped.red <= 1.0 && tone_mapped.green > 0.8 &&
        tone_mapped.blue > 0.8,
        "PQ BT.2020 conversion deterministically tone-maps HDR into SDR gamut");
    check(iPhoneMirror::media::decoder_preference_name(
        iPhoneMirror::media::DecoderPreference::HardwarePreferred) ==
        "hardware_preferred", "decoder policy values have stable diagnostics");

    iPhoneMirror::coremedia::AudioStreamBasicDescription audio_format{
        .sample_rate = 48000,
        .format_id = 0x6c70636dU,
        .format_flags = 1U << 2U,
        .bytes_per_packet = 4,
        .frames_per_packet = 1,
        .bytes_per_frame = 4,
        .channels_per_frame = 2,
        .bits_per_channel = 16,
    };
    const auto audio_layout =
        iPhoneMirror::audio::detail::checked_wasapi_buffer_layout(audio_format);
    check(audio_layout && audio_layout->block_align == 4 &&
        audio_layout->capacity_frames == 8192 &&
        audio_layout->capacity_bytes == 32768,
        "WASAPI validates PCM before computing its bounded ring layout");
    const auto audio_capacity = audio_layout ? audio_layout->capacity_frames : 0;

    const auto network_audio_layout =
        iPhoneMirror::audio::detail::checked_wasapi_buffer_layout(
            audio_format, 24000);
    check(network_audio_layout && network_audio_layout->capacity_frames == 24000 &&
        network_audio_layout->capacity_bytes == 96000,
        "WASAPI expands its bounded ring for network jitter buffering");

    const auto queue_1024 = iPhoneMirror::audio::detail::wasapi_queue_thresholds(
        1024, audio_capacity, 1056);
    const auto queue_2048 = iPhoneMirror::audio::detail::wasapi_queue_thresholds(
        2048, audio_capacity, 1056);
    const auto queue_4096 = iPhoneMirror::audio::detail::wasapi_queue_thresholds(
        4096, audio_capacity, 1056);
    check(queue_1024.startup_frames == 3072 &&
        queue_1024.high_water_frames == 4096 &&
        queue_2048.startup_frames == 3104 &&
        queue_2048.high_water_frames == 5152 &&
        queue_4096.startup_frames == 5152 &&
        queue_4096.high_water_frames == 8192,
        "WASAPI jitter thresholds adapt to the observed PCM packet and endpoint sizes");

    const auto network_queue = iPhoneMirror::audio::detail::wasapi_queue_thresholds(
        352, 24000, 1056, 8640, 19200);
    const auto network_burst = iPhoneMirror::audio::detail::plan_wasapi_enqueue(
        19000, 352, 24000, network_queue);
    check(network_queue.startup_frames == 8640 &&
        network_queue.high_water_frames == 19200 &&
        network_burst.drop_existing_frames == 152 &&
        network_burst.final_frames == 19200,
        "WASAPI network buffering covers retransmit jitter before bounded catch-up");

    const auto queue_4096_before_endpoint =
        iPhoneMirror::audio::detail::wasapi_queue_thresholds(
            4096, audio_capacity);
    const auto first_large_packet =
        iPhoneMirror::audio::detail::plan_wasapi_enqueue(
            0, 4096, audio_capacity,
            queue_4096_before_endpoint);
    const auto second_large_packet =
        iPhoneMirror::audio::detail::plan_wasapi_enqueue(
            4096, 4096, audio_capacity,
            queue_4096_before_endpoint);
    check(first_large_packet.drop_existing_frames == 0 &&
        first_large_packet.final_frames == 4096 &&
        second_large_packet.drop_existing_frames == 0 &&
        second_large_packet.final_frames == 8192,
        "WASAPI keeps two 4096-frame packets instead of discarding the jitter reserve");

    const auto large_packet_catchup =
        iPhoneMirror::audio::detail::plan_wasapi_enqueue(
            4097, 4096, audio_capacity, queue_4096);
    const auto medium_packet_at_limit =
        iPhoneMirror::audio::detail::plan_wasapi_enqueue(
            queue_2048.startup_frames, 2048,
            audio_capacity, queue_2048);
    const auto large_packet_burst =
        iPhoneMirror::audio::detail::plan_wasapi_enqueue(
            4512, 4096, audio_capacity, queue_4096);
    check(large_packet_catchup.drop_existing_frames == 1 &&
        large_packet_catchup.final_frames == queue_4096.high_water_frames &&
        large_packet_burst.drop_existing_frames == 416 &&
        large_packet_burst.final_frames == queue_4096.high_water_frames &&
        medium_packet_at_limit.drop_existing_frames == 0 &&
        medium_packet_at_limit.final_frames == queue_2048.high_water_frames,
        "WASAPI drops only the excess above the adaptive high-water mark");

    const auto saturated_queue =
        iPhoneMirror::audio::detail::wasapi_queue_thresholds(
            audio_capacity * 2, audio_capacity, audio_capacity);
    check(saturated_queue.startup_frames == audio_capacity &&
        saturated_queue.high_water_frames == audio_capacity,
        "WASAPI queue threshold arithmetic saturates at ring capacity");

    audio_format.sample_rate = std::numeric_limits<double>::infinity();
    check(!iPhoneMirror::audio::detail::checked_wasapi_buffer_layout(audio_format),
        "WASAPI rejects non-finite rates before allocation");
    audio_format.sample_rate = 48000;
    audio_format.bytes_per_frame = std::numeric_limits<std::uint32_t>::max();
    check(!iPhoneMirror::audio::detail::checked_wasapi_buffer_layout(audio_format),
        "WASAPI rejects malformed block alignment before allocation");

    constexpr auto packed = iPhoneMirror::capture::detail::pack_video_dimensions(
        1206, 2622);
    constexpr auto unpacked =
        iPhoneMirror::capture::detail::unpack_video_dimensions(packed);
    static_assert(unpacked.width == 1206 && unpacked.height == 2622);
    check(unpacked.width == 1206 && unpacked.height == 2622,
        "adaptive display dimensions publish as one atomic value");

    StreamingSilenceWatchdog silence_watchdog;
    const StreamingSilenceWatchdog::Clock::time_point media_started{};
    check(!silence_watchdog.expired(media_started + std::chrono::seconds(30)),
        "streaming silence watchdog does not fire before valid media arrives");
    silence_watchdog.observe_media(media_started);
    check(!silence_watchdog.expired(
            media_started + StreamingSilenceWatchdog::SilenceLimit -
                std::chrono::milliseconds(1)),
        "streaming silence watchdog keeps a full ten-second grace period");
    check(silence_watchdog.expired(
            media_started + StreamingSilenceWatchdog::SilenceLimit) &&
        silence_watchdog.silence_duration(
            media_started + StreamingSilenceWatchdog::SilenceLimit) ==
                std::chrono::milliseconds(10'000),
        "streaming silence watchdog expires at ten seconds");
    const auto phone_audio_limit = StreamingSilenceWatchdog::PhoneAudioSilenceLimit;
    check(!silence_watchdog.expired(media_started + phone_audio_limit -
              std::chrono::milliseconds(1), phone_audio_limit) &&
          silence_watchdog.expired(media_started + phone_audio_limit, phone_audio_limit),
        "phone-only audio allows longer idle screens but eventually detects a silent session");
    silence_watchdog.observe_media(media_started + std::chrono::seconds(9));
    check(!silence_watchdog.expired(media_started + std::chrono::seconds(18)) &&
        silence_watchdog.expired(media_started + std::chrono::seconds(19)),
        "new video or audio media resets the streaming silence deadline");

    FastStreamReconnectGate reconnect_gate;
    check(!reconnect_gate.request_for_silence(std::chrono::milliseconds(2565),
            std::chrono::milliseconds(0)) && reconnect_gate.attempt_count() == 0,
        "live audio gives short video stalls a longer recovery grace period");
    check(!reconnect_gate.request_for_silence(std::chrono::milliseconds(2500),
            std::chrono::milliseconds(2499)),
        "a video stall does not reset a recently active media session");
    check(reconnect_gate.request() && !reconnect_gate.request() &&
        reconnect_gate.attempt_count() == 1 && reconnect_gate.observe_video_frame() &&
        reconnect_gate.request() && reconnect_gate.attempt_count() == 2,
        "a recovered video stream permits a later fast reconnect attempt");
    FastStreamReconnectGate silent_gate;
    check(silent_gate.request_for_silence(std::chrono::milliseconds(2500),
            std::chrono::milliseconds(2500)) &&
        !silent_gate.request_for_silence(std::chrono::seconds(10), std::chrono::seconds(10)),
        "a fully silent transport still gets one bounded reconnect attempt");

    FastStreamReconnectGate video_only_gate;
    StreamingSilenceWatchdog video_watchdog;
    StreamingSilenceWatchdog audio_active_watchdog;
    video_watchdog.observe_media(media_started);
    for (int elapsed_ms = 0; elapsed_ms < 5000; ++elapsed_ms) {
        const auto now = media_started + std::chrono::milliseconds(elapsed_ms);
        audio_active_watchdog.observe_media(now);
        check(!video_only_gate.request_for_silence(
                video_watchdog.silence_duration(now),
                audio_active_watchdog.silence_duration(now)),
            "continuous audio does not shorten the five-second video grace period");
    }
    const auto video_deadline = media_started + std::chrono::seconds(5);
    audio_active_watchdog.observe_media(video_deadline);
    check(video_only_gate.request_for_silence(
            video_watchdog.silence_duration(video_deadline),
            audio_active_watchdog.silence_duration(video_deadline)) &&
        video_only_gate.attempt_count() == 1,
        "five seconds without video reconnects even while audio keeps arriving");
    check(!video_only_gate.request_for_silence(std::chrono::seconds(6),
            std::chrono::milliseconds(0)),
        "a video-only stall cannot start duplicate reconnects while recovery is pending");
    check(video_only_gate.observe_video_frame() &&
        video_only_gate.request_for_silence(std::chrono::seconds(5),
            std::chrono::milliseconds(0)) && video_only_gate.attempt_count() == 2,
        "another five-second video stall can reconnect after video recovery");

    ProtectedVideoDetector protected_video;
    static_assert(ProtectedVideoDetector::HoldLimit == std::chrono::seconds(8));
    const ProtectedVideoDetector::Clock::time_point black_started{};
    ProtectedVideoDetector startup_black;
    for (std::uint32_t index{};
         index < ProtectedVideoDetector::MinimumBlackSamples; ++index)
        startup_black.observe(true,
            black_started + ProtectedVideoDetector::HoldLimit);
    check(!startup_black.detected(),
        "protected video hint requires ordinary frames before a black transition");
    for (std::uint32_t index{};
         index < ProtectedVideoDetector::WarmupSamples; ++index)
        protected_video.observe(false, black_started);
    protected_video.observe(true, black_started);
    check(!protected_video.detected(),
        "protected video hint waits for sustained black frames");
    protected_video.observe(true,
        black_started + ProtectedVideoDetector::HoldLimit -
            std::chrono::milliseconds(1));
    check(!protected_video.detected(),
        "protected video hint ignores short black transitions");
    for (std::uint32_t index{1};
         index < ProtectedVideoDetector::MinimumBlackSamples; ++index)
        protected_video.observe(true,
            black_started + ProtectedVideoDetector::HoldLimit);
    check(protected_video.detected(),
        "protected video hint does not depend on audio activity");
    protected_video.observe(false,
        black_started + ProtectedVideoDetector::HoldLimit +
            std::chrono::milliseconds(1));
    check(protected_video.detected(),
        "protected video hint uses exit hysteresis for one bright sample");
    protected_video.observe(false,
        black_started + ProtectedVideoDetector::HoldLimit +
            std::chrono::milliseconds(2));
    check(!protected_video.detected(),
        "protected video hint clears when ordinary frames resume");

    VideoQueueBudget budget;
    check(budget.has_capacity(0, 0, 1024),
        "empty compressed video queue accepts a normal sample");
    const auto overflow = budget.admit(VideoQueueBudget::MaxPendingSamples,
        4096, 1024, false);
    check(overflow.action == VideoQueueAction::ClearAndDrop &&
        overflow.entered_recovery && budget.awaiting_keyframe() &&
        overflow.dropped_samples == VideoQueueBudget::MaxPendingSamples + 1,
        "queue overflow drops the stale GOP and waits for a keyframe");
    const auto inter_frame = budget.admit(0, 0, 2048, false);
    check(inter_frame.action == VideoQueueAction::DropIncoming &&
        budget.awaiting_keyframe(),
        "queue recovery rejects inter frames without growing memory");
    const auto keyframe = budget.admit(0, 0, 4096, true);
    check(keyframe.action == VideoQueueAction::ReplaceWithKeyframe &&
        !budget.awaiting_keyframe(),
        "queue recovery resumes at a keyframe with decoder reset");
    check(!budget.has_capacity(0, 0, VideoQueueBudget::MaxPendingBytes + 1),
        "single compressed samples cannot exceed the queue byte budget");

    using iPhoneMirror::capture::detail::VideoQueueKeyframe;
    budget.reset();
    const auto pending_idr = budget.admit(VideoQueueBudget::MaxPendingSamples, 12'000, 1'000, false,
        VideoQueueKeyframe{8, 8'000});
    check(pending_idr.action == VideoQueueAction::KeepQueuedKeyframe &&
        pending_idr.dropped_samples == 8 && pending_idr.dropped_bytes == 8'000 && !budget.awaiting_keyframe(),
        "overflow retains the newest pending IDR and its reference chain");
    const auto too_old_idr = budget.admit(VideoQueueBudget::MaxPendingSamples, 12'000, 1'000, false,
        VideoQueueKeyframe{});
    check(too_old_idr.action == VideoQueueAction::ClearAndDrop && budget.awaiting_keyframe(),
        "an IDR at the front cannot defeat the queue budget");
    budget.reset();
    const auto newest_idr = budget.admit(VideoQueueBudget::MaxPendingSamples, 12'000, 1'000, true,
        VideoQueueKeyframe{8, 8'000});
    check(newest_idr.action == VideoQueueAction::ReplaceWithKeyframe && newest_idr.dropped_samples == 12,
        "a new IDR supersedes any queued recovery candidate");
    budget.reset();
    const auto over_byte_cap = budget.admit(2, VideoQueueBudget::MaxPendingBytes, 2'000, false,
        VideoQueueKeyframe{1, 1'000});
    check(over_byte_cap.action == VideoQueueAction::ClearAndDrop && budget.awaiting_keyframe(),
        "a retained chain must also fit the compressed-byte budget");
    budget.reset();
    const auto reserve = budget.admit(VideoQueueBudget::MaxPendingSamples, 12'000,
        1'000, false, std::nullopt, true, std::chrono::milliseconds(200));
    check(reserve.action == VideoQueueAction::Enqueue && !budget.awaiting_keyframe(),
        "a recent intact AirPlay chain can absorb a transient decode delay");
    const auto shorter_chain = budget.admit(VideoQueueBudget::MaxAirplayPendingSamples, 18'000,
        1'000, false, VideoQueueKeyframe{3, 3'000}, true, std::chrono::milliseconds(250));
    check(shorter_chain.action == VideoQueueAction::KeepQueuedKeyframe && shorter_chain.dropped_samples == 3,
        "prefer a more recent IDR even when its suffix needs part of the reserve");
    check(budget.admit(VideoQueueBudget::MaxPendingSamples + 1, 13'000, 800, true,
        std::nullopt, true, std::chrono::milliseconds(220)).action == VideoQueueAction::ReplaceWithKeyframe,
        "a new IDR supersedes the reserve immediately");
    budget.reset();
    check(budget.admit(VideoQueueBudget::MaxPendingSamples, 12'000, 1'000, false, std::nullopt,
        true, VideoQueueBudget::MaxAirplayReserveAge + std::chrono::milliseconds(1)).entered_recovery,
        "an old queue cannot grow into the AirPlay reserve");
    budget.reset();
    check(budget.admit(VideoQueueBudget::MaxPendingSamples, VideoQueueBudget::MaxPendingBytes, 1, false,
        std::nullopt, true, std::chrono::milliseconds(100)).entered_recovery,
        "the AirPlay reserve cannot exceed the compressed-byte cap");
    budget.reset();
    const auto drain = budget.admit(VideoQueueBudget::MaxAirplayPendingSamples, 12'000,
        1'000, false, std::nullopt, true, std::chrono::milliseconds(200));
    check(drain.action == VideoQueueAction::DropIncoming && drain.entered_recovery &&
        drain.dropped_samples == 1 && drain.dropped_bytes == 1'000,
        "AirPlay overflow leaves queued reference pictures available for playback");
    const auto missing_reference = budget.admit(4, 4'000, 800, false, std::nullopt, true);
    check(missing_reference.action == VideoQueueAction::DropIncoming && !missing_reference.entered_recovery,
        "space released by the worker cannot admit a picture with a missing reference");
    const auto resume = budget.admit(2, 2'000, 900, true, std::nullopt, true);
    check(resume.action == VideoQueueAction::ReplaceWithKeyframe && !budget.awaiting_keyframe() &&
        resume.dropped_samples == 4 && resume.dropped_bytes == 3'800,
        "recovery counts only the undrained tail and both rejected arrivals");

    iPhoneMirror::coremedia::FormatDescription avc;
    avc.media_type = iPhoneMirror::quicktime::fourcc('v', 'i', 'd', 'e');
    avc.codec = iPhoneMirror::quicktime::fourcc('a', 'v', 'c', '1');
    iPhoneMirror::coremedia::SampleBuffer batch;
    batch.sample_count = 3;
    batch.sample_sizes = {5, 0, 5};
    batch.sample_data = {0, 0, 0, 1, 0x41, 0, 0, 0, 1, 0x65};
    using iPhoneMirror::capture::detail::first_video_random_access_sample;
    check(first_video_random_access_sample(batch, avc) == 2U,
        "queue recovery locates the IDR after inter and empty pictures within the same buffer");
    batch.sample_data.pop_back();
    check(!first_video_random_access_sample(batch, avc),
        "truncated batched IDR cannot release queue recovery");

    iPhoneMirror::capture::detail::VideoWorkerFailure standard_failure;
    try {
        throw std::runtime_error("decoder fault");
    } catch (...) {
        standard_failure.capture_current();
    }
    check(standard_failure.failed(), "decoder worker failure is observable by capture loop");
    check_throws([&] { standard_failure.rethrow_if_set(); },
        "decoder worker exception is rethrown on the capture thread");

    iPhoneMirror::capture::detail::VideoWorkerFailure nonstandard_failure;
    try {
        throw 7;
    } catch (...) {
        nonstandard_failure.capture_current();
    }
    bool normalized_nonstandard{};
    try {
        nonstandard_failure.rethrow_if_set();
    } catch (const std::runtime_error&) {
        normalized_nonstandard = true;
    }
    check(normalized_nonstandard,
        "non-standard decoder exceptions are normalized before leaving noexcept run");
}

void test_image_adjustment_api_validation() {
    const auto invalid_argument =
        static_cast<std::int32_t>(iPhoneMirror::Result::InvalidArgument);
    const auto not_initialized =
        static_cast<std::int32_t>(iPhoneMirror::Result::NotInitialized);

    check(im_set_image_adjustments(-1.0F, 0.0F, 0.0F, 0.5F) == not_initialized &&
        im_set_image_adjustments(1.0F, 2.0F, 2.0F, 2.0F) == not_initialized,
        "image adjustment API accepts every inclusive boundary before initialization");
    check(im_set_image_adjustments(-1.001F, 1.0F, 1.0F, 1.0F) == invalid_argument &&
        im_set_image_adjustments(1.001F, 1.0F, 1.0F, 1.0F) == invalid_argument,
        "image adjustment API rejects brightness outside [-1, 1]");
    check(im_set_image_adjustments(0.0F, -0.001F, 1.0F, 1.0F) == invalid_argument &&
        im_set_image_adjustments(0.0F, 2.001F, 1.0F, 1.0F) == invalid_argument,
        "image adjustment API rejects contrast outside [0, 2]");
    check(im_set_image_adjustments(0.0F, 1.0F, -0.001F, 1.0F) == invalid_argument &&
        im_set_image_adjustments(0.0F, 1.0F, 2.001F, 1.0F) == invalid_argument,
        "image adjustment API rejects saturation outside [0, 2]");
    check(im_set_image_adjustments(0.0F, 1.0F, 1.0F, 0.499F) == invalid_argument &&
        im_set_image_adjustments(0.0F, 1.0F, 1.0F, 2.001F) == invalid_argument,
        "image adjustment API rejects gamma outside [0.5, 2]");
    check(im_set_image_adjustments(std::numeric_limits<float>::quiet_NaN(),
              1.0F, 1.0F, 1.0F) == invalid_argument &&
        im_set_image_adjustments(0.0F, std::numeric_limits<float>::infinity(),
              1.0F, 1.0F) == invalid_argument,
        "image adjustment API rejects non-finite values");
    check(im_session_set_image_adjustments(0, -1.001F, 1.0F, 1.0F, 1.0F) ==
            invalid_argument &&
        im_session_set_image_adjustments(0, 0.0F, 1.0F, 1.0F, 0.499F) ==
            invalid_argument,
        "session image adjustment API validates values before resolving handles");
}

void test_wireless_i420_conversion() {
    iPhoneMirror::wireless::MessageHeader header;
    header.type = iPhoneMirror::wireless::MessageType::Video;
    header.width = 3;
    header.height = 2;
    header.stride[0] = 4;
    header.stride[1] = 2;
    header.stride[2] = 2;
    header.plane_size[0] = 8;
    header.plane_size[1] = 2;
    header.plane_size[2] = 2;
    const std::vector<std::uint8_t> i420{
        1, 2, 3, 99, 4, 5, 6, 99,
        10, 11,
        20, 21,
    };
    std::vector<std::uint8_t> nv12;
    std::int32_t stride{};
    check(iPhoneMirror::capture::detail::convert_i420_to_nv12(
        header, i420, nv12, stride), "wireless I420 frame converts to NV12");
    check(stride == 4, "wireless NV12 stride is even");
    check(nv12 == std::vector<std::uint8_t>{
        1, 2, 3, 0, 4, 5, 6, 0, 10, 20, 11, 21,
    }, "wireless NV12 planes and chroma order are correct");
    for (const bool padded : {false, true}) {
        auto wide = header;
        wide.width = padded ? 65 : 66;
        wide.height = 5;
        constexpr std::uint32_t chroma_width = 33;
        constexpr std::uint32_t chroma_height = 3;
        wide.stride[0] = padded ? 72 : wide.width;
        wide.stride[1] = padded ? 39 : chroma_width;
        wide.stride[2] = padded ? 43 : chroma_width;
        wide.plane_size[0] = wide.stride[0] * wide.height;
        wide.plane_size[1] = wide.stride[1] * chroma_height;
        wide.plane_size[2] = wide.stride[2] * chroma_height;
        std::vector<std::uint8_t> input(wide.plane_size[0] + wide.plane_size[1] + wide.plane_size[2]);
        for (std::size_t index = 0; index < input.size(); ++index)
            input[index] = static_cast<std::uint8_t>(index * 29U);

        constexpr std::size_t expected_stride = 66;
        std::vector<std::uint8_t> expected(expected_stride * (wide.height + chroma_height), 0);
        for (std::size_t row = 0; row < wide.height; ++row)
            std::copy_n(input.data() + row * wide.stride[0], wide.width,
                expected.data() + row * expected_stride);
        for (std::size_t row = 0; row < chroma_height; ++row) {
            for (std::size_t col = 0; col < chroma_width; ++col) {
                const auto output = (wide.height + row) * expected_stride + 2 * col;
                expected[output] = input[wide.plane_size[0] + row * wide.stride[1] + col];
                expected[output + 1] = input[wide.plane_size[0] + wide.plane_size[1] + row * wide.stride[2] + col];
            }
        }
        check(iPhoneMirror::capture::detail::convert_i420_to_nv12(wide, input, nv12, stride) &&
            stride == static_cast<std::int32_t>(expected_stride) && nv12 == expected,
            padded ? "I420 interleave preserves padded planes and odd dimensions" :
                "I420 interleave preserves tightly packed planes and its scalar tail");
    }
    iPhoneMirror::capture::WirelessClientStream stream(L"test", L"test");
    stream.set_identity(L"test", true);
    stream.publish_video(header, i420);
    const auto published = stream.latest_frame();
    check(stream.snapshot_at(published->received_at + std::chrono::seconds(6)).message ==
            L"AirPlay video stalled" &&
        stream.snapshot_at(published->received_at + std::chrono::seconds(6)).fps == 0,
        "a silent video transport cannot keep reporting active mirroring and stale FPS");
    stream.set_mirror_state(iPhoneMirror::wireless::MirrorSenderState::Paused);
    check(stream.latest_frame() == published &&
        stream.snapshot().state == iPhoneMirror::capture::State::Streaming &&
        stream.snapshot().message == L"AirPlay video paused",
        "sender pause preserves the decoded frame and live capture state");
    check(stream.snapshot_at(published->received_at + std::chrono::seconds(6)).message ==
        L"AirPlay video paused", "an explicit sender pause is not a transport stall");
    auto geometry = header;
    geometry.width = 1280; geometry.height = 720;
    geometry.stride[0] = 1920; geometry.stride[1] = 1080;
    stream.set_mirror_geometry(geometry);
    check(stream.snapshot().width == 3 && stream.snapshot().height == 2 &&
        stream.latest_frame() == published,
        "reported geometry cannot replace actual decoded frame dimensions");
    stream.set_mirror_state(iPhoneMirror::wireless::MirrorSenderState::Reconnecting);
    stream.attach({.play_audio = false});
    check(stream.latest_frame() == published,
        "transport interruption and local reattach retain the last static frame");
    stream.detach();
    stream.publish_video(header, i420);
    check(stream.snapshot().message == L"Wireless mirroring",
        "a decoded frame clears sender pause and reconnect state");
    check(published && published->color.range ==
            iPhoneMirror::coremedia::ColorRange::Full,
        "wireless AirPlay frames retain their full-range color levels");
    if (published) {
        const auto light_gray =
            iPhoneMirror::media::detail::convert_yuv_to_sdr(
                243.0 / 255.0, 128.0 / 255.0, 128.0 / 255.0,
                published->color, published->pixel_format);
        check(std::lround(light_gray.red * 255.0) == 243 &&
                std::lround(light_gray.green * 255.0) == 243 &&
                std::lround(light_gray.blue * 255.0) == 243,
            "wireless full-range gray 243 is not expanded and clipped to white");
    }
    check(!iPhoneMirror::capture::detail::convert_i420_to_nv12(
        header, std::span(i420).first(11), nv12, stride),
        "wireless conversion rejects truncated planes");
    check(sizeof(iPhoneMirror::wireless::MessageHeader) == 392 &&
        sizeof(iPhoneMirror::CaptureStatus) == 464 &&
        iPhoneMirror::ApiVersion == 18 &&
        header.magic == iPhoneMirror::wireless::IpcMagic &&
        header.version == iPhoneMirror::wireless::IpcVersion &&
        iPhoneMirror::wireless::IpcVersion == 8,
        "wireless IPC header layout and version are stable");
    check(static_cast<std::uint32_t>(
            iPhoneMirror::capture::MediaCastCommandType::Pause) == 3 &&
        static_cast<std::uint32_t>(
            iPhoneMirror::capture::MediaCastCommandType::Resume) == 4 &&
        static_cast<std::uint32_t>(
            iPhoneMirror::capture::MediaCastCommandType::Seek) == 5 &&
        static_cast<std::uint32_t>(
            iPhoneMirror::capture::MediaCastCommandType::Volume) == 6,
        "media playback controls have stable public ABI values");
    check(static_cast<std::uint32_t>(
            iPhoneMirror::wireless::MediaVolumeTarget::MirroredStream) == 1 &&
        static_cast<std::uint32_t>(
            iPhoneMirror::wireless::MediaVolumeTarget::MediaCast) == 2,
        "media volume routes have stable IPC values");
    check(static_cast<std::uint32_t>(
            iPhoneMirror::MediaCastFlags::MuteSpecified) == 1 &&
        static_cast<std::uint32_t>(
            iPhoneMirror::MediaCastFlags::Muted) == 2 &&
        iPhoneMirror::wireless::MediaVolumeMuteSpecified == 0x100 &&
        iPhoneMirror::wireless::MediaVolumeMuted == 0x200,
        "media mute flags have stable public and IPC values");
}

void test_wireless_multi_stream_isolation() {
    iPhoneMirror::capture::CapturePreferences preferences;
    preferences.play_audio = false;
    auto first = std::make_shared<iPhoneMirror::capture::WirelessClientStream>(
        L"00:11:22:33:44:55", L"First iPhone");
    auto second = std::make_shared<iPhoneMirror::capture::WirelessClientStream>(
        L"66:77:88:99:AA:BB", L"Second iPhone");
    first->set_identity(L"First iPhone", true);
    second->set_identity(L"Second iPhone", true);
    first->set_metadata(L"iPad17,3", L"26.5.2");
    second->set_metadata(L"iPhone19,2", L"26.5.2");
    first->attach(preferences);
    second->attach(preferences);
    check(!first->next_render_frame() && !second->next_render_frame(),
        "wireless previews are empty before their first frame");

    iPhoneMirror::wireless::MessageHeader first_header;
    first_header.type = iPhoneMirror::wireless::MessageType::Video;
    first_header.width = 4;
    first_header.height = 2;
    first_header.stride[0] = 4;
    first_header.stride[1] = first_header.stride[2] = 2;
    first_header.plane_size[0] = 8;
    first_header.plane_size[1] = first_header.plane_size[2] = 2;
    const std::vector<std::uint8_t> first_i420{
        1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 20, 21,
    };
    auto second_header = first_header;
    second_header.width = 2;
    second_header.stride[0] = 2;
    second_header.stride[1] = second_header.stride[2] = 1;
    second_header.plane_size[0] = 4;
    second_header.plane_size[1] = second_header.plane_size[2] = 1;
    const std::vector<std::uint8_t> second_i420{31, 32, 33, 34, 40, 50};

    first->publish_video(first_header, first_i420);
    second->publish_video(second_header, second_i420);
    const auto first_snapshot = first->snapshot();
    const auto second_snapshot = second->snapshot();
    check(first_snapshot.width == 4 && first_snapshot.height == 2 &&
        first_snapshot.video_frames == 1, "first wireless client owns its frame state");
    check(second_snapshot.width == 2 && second_snapshot.height == 2 &&
        second_snapshot.video_frames == 1, "second wireless client owns its frame state");
    check(first->latest_frame()->nv12 != second->latest_frame()->nv12,
        "wireless client pixel buffers are isolated");

    const auto frame_before_local_recovery = first->latest_frame();
    const auto initial_landscape_run = frame_before_local_recovery->wireless_landscape_run;
    check(initial_landscape_run != 0 && second->latest_frame()->wireless_landscape_run == 0,
        "only wireless landscape frames carry a landscape run");
    for (int repaint = 0; repaint < 100; ++repaint) {
        const auto main_preview = first->next_render_frame();
        const auto independent_preview = first->next_render_frame();
        check(main_preview == frame_before_local_recovery &&
                independent_preview == frame_before_local_recovery,
            "idle wireless previews can repeatedly repaint the same last frame");
    }
    check(first->snapshot().video_frames == first_snapshot.video_frames &&
            first->latest_frame_timestamp() == frame_before_local_recovery->timestamp_100ns,
        "repainting an idle wireless frame does not invent incoming video progress");
    first->detach();
    first->attach(preferences);
    const auto frame_after_local_recovery = first->latest_frame();
    check(first->connected() && frame_before_local_recovery && frame_after_local_recovery &&
            frame_before_local_recovery->timestamp_100ns ==
                frame_after_local_recovery->timestamp_100ns &&
            frame_before_local_recovery->nv12 == frame_after_local_recovery->nv12,
        "local wireless session recovery keeps the last frame visible");
    check(first->next_render_frame() == frame_after_local_recovery,
        "a new wireless preview can render while the phone remains static");
    auto replacement_i420 = first_i420;
    replacement_i420[0] = 200;
    first->publish_video(first_header, replacement_i420);
    check(first->latest_frame() && first->latest_frame()->nv12.front() == 200,
        "wireless session recovery accepts a replacement frame without reconnecting");
    check(first->next_render_frame() == first->latest_frame() &&
            first->next_render_frame() != frame_before_local_recovery,
        "all wireless previews immediately pick up a new frame after inactivity");
    check(first->latest_frame()->wireless_landscape_run == initial_landscape_run,
        "local reattachment and subsequent landscape frames preserve the run");

    first->publish_video(second_header, second_i420);
    check(first->next_render_frame()->width == 2 &&
            first->next_render_frame() == first->latest_frame(),
        "wireless orientation changes replace the retained frame for every preview");
    first->publish_video(first_header, first_i420);
    check(first->latest_frame()->wireless_landscape_run == initial_landscape_run,
        "a transient square does not establish a new landscape run");
    auto portrait_header = first_header;
    portrait_header.width = 2; portrait_header.height = 4;
    portrait_header.stride[0] = 2;
    portrait_header.stride[1] = portrait_header.stride[2] = 1;
    first->publish_video(portrait_header, first_i420);
    check(first->snapshot().width == 2 && first->snapshot().height == 4 &&
        first->latest_frame()->width == 2 && first->latest_frame()->height == 4,
        "known physical panel metadata never overrides a newly decoded portrait frame's real size");
    first->publish_video(first_header, first_i420);
    check(first->snapshot().width == 4 && first->snapshot().height == 2 &&
        first->latest_frame()->width == 4 && second->snapshot().width == 2,
        "portrait-to-landscape return is automatic and does not alter another device stream");
    const auto rotated_landscape_run = first->latest_frame()->wireless_landscape_run;
    check(rotated_landscape_run != 0 && rotated_landscape_run != initial_landscape_run,
        "a portrait transition invalidates the run even when previews skip that frame");

    const auto video_frames_before_disconnect = first->snapshot().video_frames;
    first->set_identity(L"First iPhone", false);
    check(first->snapshot().width == 0 &&
            first->snapshot().state == iPhoneMirror::capture::State::Stopped && second->snapshot().width == 2,
        "disconnect clears only the matching wireless client");
    check(!first->next_render_frame() &&
            second->next_render_frame() == second->latest_frame(),
        "disconnect clears retained rendering only for the disconnected device");
    first->publish_video(first_header, first_i420);
    check(first->snapshot().video_frames == video_frames_before_disconnect &&
            first->latest_frame() == nullptr,
        "late frames after disconnect cannot repopulate the wireless client");
    first->set_identity(L"First iPhone", true);
    check(!first->next_render_frame() && first->device().product_type.empty(),
        "a new AirPlay connection must wait for its own frame and model metadata");
    first->publish_video(first_header, first_i420);
    second->publish_video(first_header, first_i420);
    const auto reconnected_run = first->latest_frame()->wireless_landscape_run;
    const auto other_run = second->latest_frame()->wireless_landscape_run;
    check(reconnected_run != 0 && reconnected_run != rotated_landscape_run &&
            other_run != 0 && other_run != reconnected_run,
        "reconnects and other devices cannot reuse a previous landscape run");
    first->set_mirror_state(iPhoneMirror::wireless::MirrorSenderState::Reconnecting);
    first->publish_video(first_header, first_i420);
    check(first->latest_frame()->wireless_landscape_run != reconnected_run,
        "a replacement video transport must provide fresh landscape evidence");
    first->detach();
    second->detach();
}

void test_wireless_screen_content_geometry() {
    using iPhoneMirror::capture::WirelessClientStream;
    using namespace std::chrono_literals;
    constexpr std::uint32_t ShortEdge = 148, LongEdge = 320;
    constexpr std::uint32_t ContentY = (LongEdge - ShortEdge) / 2;
    const auto header_for = [](std::uint32_t width, std::uint32_t height) {
        iPhoneMirror::wireless::MessageHeader header;
        header.type = iPhoneMirror::wireless::MessageType::Video;
        header.width = width;
        header.height = height;
        header.stride[0] = width;
        header.stride[1] = header.stride[2] = width / 2;
        header.plane_size[0] = width * height;
        header.plane_size[1] = header.plane_size[2] = width * height / 4;
        return header;
    };
    const auto luma_at = [](std::uint32_t x, std::uint32_t y) {
        return static_cast<std::uint8_t>(64U + (x * 3U + y * 5U) % 128U);
    };
    const auto picture_for = [&luma_at](std::uint32_t width, std::uint32_t height,
        std::uint32_t top, std::uint32_t content_height) {
        const auto luma_bytes = static_cast<std::size_t>(width) * height;
        std::vector<std::uint8_t> picture(luma_bytes * 3U / 2U, 128);
        std::fill_n(picture.begin(), luma_bytes, std::uint8_t{0});
        for (std::uint32_t y = top; y < top + content_height; ++y)
            for (std::uint32_t x = 0; x < width; ++x)
                picture[static_cast<std::size_t>(y) * width + x] = luma_at(x, y - top);
        const auto chroma_stride = width / 2U;
        for (std::uint32_t y = top / 2U; y < (top + content_height) / 2U; ++y) {
            std::fill_n(picture.begin() + luma_bytes + static_cast<std::size_t>(y) * chroma_stride,
                chroma_stride, std::uint8_t{80});
            std::fill_n(picture.begin() + luma_bytes * 5U / 4U + static_cast<std::size_t>(y) * chroma_stride,
                chroma_stride, std::uint8_t{176});
        }
        return picture;
    };
    const auto portrait_header = header_for(ShortEdge, LongEdge);
    const auto square_header = header_for(LongEdge, LongEdge);
    const auto portrait = picture_for(ShortEdge, LongEdge, 0, LongEdge);
    const auto padded_landscape = picture_for(LongEdge, LongEdge, ContentY, ShortEdge);
    iPhoneMirror::capture::CapturePreferences preferences;
    preferences.play_audio = false;
    WirelessClientStream first(L"content-test-first", L"Content test first");
    WirelessClientStream second(L"content-test-second", L"Content test second");
    first.set_identity(L"Content test first", true);
    second.set_identity(L"Content test second", true);
    first.set_metadata(L"iPhone18,3", L"27.2");
    second.set_metadata(L"iPhone18,3", L"27.2");
    first.attach(preferences);
    second.attach(preferences);
    // Replay a 1920x800 movie centered in the sender's 2880 square. The
    // movie itself does not reach the top/bottom edges of the phone screen.
    const auto cinema = picture_for(2880, 2880, 840, 1200);
    const auto canvas = header_for(2880, 2880);
    const auto replay_movie = [&](const wchar_t* model, unsigned short_edge, const char* name) {
        WirelessClientStream stream(model, model);
        stream.set_identity(model, true);
        stream.set_metadata(model, L"27.2");
        stream.attach(preferences);
        const auto scene = picture_for(2880, short_edge, 0, short_edge);
        for (unsigned i = 0; i < 3; ++i)
            stream.publish_video(header_for(2880, short_edge), scene);
        for (unsigned i = 0; i < 3; ++i) {
            if (i) std::this_thread::sleep_for(65ms);
            stream.publish_video(canvas, cinema);
        }
        const auto image = stream.latest_frame();
        const auto expected = (short_edge + 3U) & ~3U;
        check(image && image->width == 2880 && image->height == expected &&
            stream.snapshot().height == expected && image->nv12.front() == 0 &&
            image->nv12[(expected / 2U - 600U) * 2880] == luma_at(0, 0) &&
            image->nv12[(expected / 2U + 600U) * 2880 - 1] == luma_at(2879, 1199), name);
        stream.detach();
    };
    replay_movie(L"iPhone18,3", 1324, "iPhone 17 preserves landscape and letterbox during AirPlay movie");
    replay_movie(L"iPhone14,5", 1330, "iPhone 13 preserves landscape and letterbox during AirPlay movie");
    replay_movie(L"iPad11,3", 2160, "iPad preserves landscape and letterbox during AirPlay movie");
    replay_movie(L"iPhone19,4", 2026, "Duo inner screen preserves landscape and letterbox during AirPlay movie");
    replay_movie(L"iPhone19,4", 1980, "Duo cover preserves landscape and letterbox during AirPlay movie");
    for (int index = 0; index < 3; ++index) {
        first.publish_video(portrait_header, portrait);
        if (index != 2) std::this_thread::sleep_for(70ms);
    }
    check(first.snapshot().width == ShortEdge && first.snapshot().height == LongEdge,
        "wireless real rectangular reference is published at its actual decoded size");
    for (int index = 0; index < 3; ++index) {
        first.publish_video(square_header, padded_landscape);
        second.publish_video(square_header, padded_landscape);
        if (index == 1) {
            // Both methods can occur while the sender is still on one stream.
            // They must not erase the first client's reference/candidate.
            first.set_identity(L"Content test first", true);
            first.set_metadata(L"iPhone18,3", L"27.2");
            first.detach();
            first.attach(preferences);
        }
        if (index != 2) std::this_thread::sleep_for(70ms);
    }
    const auto normalized = first.latest_frame();
    const auto effective = first.snapshot();
    check(normalized && normalized->width == LongEdge && normalized->height == ShortEdge &&
        effective.width == LongEdge && effective.height == ShortEdge &&
        first.next_render_frame() == normalized,
        "wireless publish, snapshot and every renderer share the same normalized landscape frame");
    if (normalized && normalized->width == LongEdge && normalized->height == ShortEdge) {
        const auto stride = static_cast<std::size_t>(normalized->stride);
        check(normalized->nv12[0] == luma_at(0, 0) &&
            normalized->nv12[LongEdge - 1U] == luma_at(LongEdge - 1U, 0) &&
            normalized->nv12[(ShortEdge - 1U) * stride] == luma_at(0, ShortEdge - 1U) &&
            normalized->nv12[(ShortEdge - 1U) * stride + LongEdge - 1U] ==
                luma_at(LongEdge - 1U, ShortEdge - 1U),
            "wireless screen crop preserves all four original content corner pixels exactly");
        const auto uv_start = stride * ShortEdge;
        check(normalized->nv12[uv_start] == 80 && normalized->nv12[uv_start + 1U] == 176,
            "wireless screen crop retains NV12 chroma channels without swapping or scaling");
    }
    check(second.snapshot().width == LongEdge && second.snapshot().height == LongEdge &&
        second.latest_frame()->width == LongEdge && second.latest_frame()->height == LongEdge,
        "another wireless client cannot borrow the first client's rectangular reference");
    auto non_padding = padded_landscape;
    std::fill_n(non_padding.begin(), static_cast<std::size_t>(ContentY) * LongEdge,
        std::uint8_t{96});
    first.publish_video(square_header, non_padding);
    check(first.snapshot().width == LongEdge && first.snapshot().height == LongEdge &&
        first.latest_frame()->nv12[0] == 96 && first.next_render_frame() == first.latest_frame(),
        "wireless non-black outer pixels immediately revoke the crop and restore the complete square");
    first.publish_video(portrait_header, portrait);
    check(first.snapshot().width == ShortEdge && first.snapshot().height == LongEdge &&
        first.latest_frame()->nv12.front() == luma_at(0, 0),
        "wireless return to portrait immediately restores the real rectangular frame");
    first.set_identity(L"Content test first", false);
    first.set_identity(L"Content test first", true);
    for (int index = 0; index < 3; ++index) {
        first.publish_video(square_header, padded_landscape);
        if (index != 2) std::this_thread::sleep_for(70ms);
    }
    check(first.snapshot().width == LongEdge && first.snapshot().height == LongEdge &&
        first.latest_frame()->height == LongEdge,
        "a new wireless connection cannot reuse a previous connection's screen-content reference");
    first.detach();
    second.detach();
}

void test_wireless_audio_only_stream() {
    iPhoneMirror::capture::WirelessClientStream stream(
        L"00:11:22:33:44:55", L"Music iPhone");
    stream.set_identity(L"Music iPhone", true);

    iPhoneMirror::wireless::MessageHeader video;
    video.type = iPhoneMirror::wireless::MessageType::Video;
    video.width = video.height = 2;
    video.stride[0] = 2;
    video.stride[1] = video.stride[2] = 1;
    video.plane_size[0] = 4;
    video.plane_size[1] = video.plane_size[2] = 1;
    stream.publish_video(video, std::array<std::uint8_t, 6>{1, 2, 3, 4, 5, 6});
    stream.set_identity(L"Music iPhone", false);
    stream.set_identity(L"Music iPhone", true);

    iPhoneMirror::wireless::MessageHeader header;
    header.type = iPhoneMirror::wireless::MessageType::Audio;
    header.sample_rate = 44100;
    header.channels = 2;
    header.bits_per_sample = 16;
    const std::vector<std::uint8_t> pcm{0, 0, 1, 0, 2, 0, 3, 0};
    stream.publish_audio(header, pcm);

    const auto audio = stream.snapshot();
    check(audio.state == iPhoneMirror::capture::State::Streaming &&
        audio.width == 0 && audio.height == 0 && audio.video_frames == 1 &&
        audio.audio_packets == 1 && audio.message == L"AirPlay music streaming" &&
        audio.audio_sample_rate == 44100 && audio.audio_channels == 2,
        "audio-only AirPlay packet starts a new music session after prior video");

    header.bits_per_sample = 24;
    stream.publish_audio(header, pcm);
    check(stream.snapshot().audio_packets == 1,
        "unsupported AirPlay audio does not advance the stream state");
}

void test_wireless_volume_before_connection() {
    using iPhoneMirror::capture::WirelessReceiverHubTestAccess;
    iPhoneMirror::capture::WirelessReceiverHub hub;
    constexpr char device_id[] = "00:11:22:33:44:55";

    iPhoneMirror::wireless::MessageHeader volume;
    volume.type = iPhoneMirror::wireless::MessageType::MediaVolume;
    volume.reserved = static_cast<std::uint32_t>(
        iPhoneMirror::wireless::MediaVolumeTarget::MirroredStream);
    volume.media_command_id = 1;
    volume.media_volume = 0.25;
    std::copy(std::begin(device_id), std::end(device_id), volume.device_id);
    WirelessReceiverHubTestAccess::handle(hub, volume);
    check(!WirelessReceiverHubTestAccess::connected(hub, L"00:11:22:33:44:55") &&
          std::abs(WirelessReceiverHubTestAccess::remote_volume(
              hub, L"00:11:22:33:44:55") - 0.25F) < 0.001F,
        "AirPlay volume is retained before the connected callback");

    iPhoneMirror::wireless::MessageHeader connected;
    connected.type = iPhoneMirror::wireless::MessageType::Connected;
    std::copy(std::begin(device_id), std::end(device_id), connected.device_id);
    WirelessReceiverHubTestAccess::handle(hub, connected);
    check(WirelessReceiverHubTestAccess::connected(hub, L"00:11:22:33:44:55") &&
          std::abs(WirelessReceiverHubTestAccess::remote_volume(
              hub, L"00:11:22:33:44:55") - 0.25F) < 0.001F,
        "AirPlay connection consumes the retained remote volume");

    volume.media_command_id = 2;
    volume.media_volume = 0.0;
    WirelessReceiverHubTestAccess::handle(hub, volume);
    volume.media_command_id = 3;
    volume.media_volume = 0.5;
    WirelessReceiverHubTestAccess::handle(hub, volume);
    check(std::abs(WirelessReceiverHubTestAccess::remote_volume(
              hub, L"00:11:22:33:44:55") - 0.5F) < 0.001F,
        "AirPlay volume recovers after a remote mute event");

    auto disconnected = connected;
    disconnected.type = iPhoneMirror::wireless::MessageType::Disconnected;
    WirelessReceiverHubTestAccess::handle(hub, disconnected);
    check(std::abs(WirelessReceiverHubTestAccess::remote_volume(
              hub, L"00:11:22:33:44:55") - 1.0F) < 0.001F,
        "AirPlay disconnect clears the retained remote volume");
}

void test_wireless_partial_readiness() {
    using namespace iPhoneMirror;
    capture::WirelessReceiverHub hub;
    wireless::MessageHeader ready{.type = wireless::MessageType::Ready,
        .reserved = wireless::ReadyDlnaFailed};
    capture::WirelessReceiverHubTestAccess::handle(hub, ready);
    check(hub.ready() && hub.dlna_failed(),
        "DLNA failure must remain visible while AirPlay is usable");
    ready.reserved = 0;
    capture::WirelessReceiverHubTestAccess::handle(hub, ready);
    check(hub.ready() && !hub.dlna_failed(),
        "DLNA recovery clears only the degraded service state");
}

void test_wireless_music_session() {
    using namespace iPhoneMirror;
    using capture::WirelessReceiverHubTestAccess;
    using wireless::MessageType;
    constexpr char id[] = "music-sender";
    capture::WirelessReceiverHub hub;
    wireless::MessageHeader event{.type = MessageType::MusicMetadata};
    event.reserved = 1;
    std::copy(std::begin(id), std::end(id), event.device_id);
    event.media_command_id = 12;
    event.stride[0] = 5;
    event.stride[1] = 2;
    WirelessReceiverHubTestAccess::handle(hub, event, {'H','e','l','l','o','D','J'});
    check(!hub.music(L"music-sender"), "music metadata can precede connection without advertising a source");
    wireless::MessageHeader connected{.type = MessageType::Connected};
    std::copy(std::begin(id), std::end(id), connected.device_id);
    WirelessReceiverHubTestAccess::handle(hub, connected);
    const auto initial = hub.music(L"music-sender");
    check(initial && initial->title == "Hello" && initial->artist == "DJ" &&
        !initial->can_control() && !initial->artwork, "music subject follows its sender");

    event.type = MessageType::MusicArtwork;
    const std::vector<std::uint8_t> cover{0xff,0xd8,0xff,0xd9};
    WirelessReceiverHubTestAccess::handle(hub, event, cover);
    const auto with_cover = hub.music(L"music-sender");
    event.type = MessageType::MusicControlAvailability;
    event.reserved = 1;
    WirelessReceiverHubTestAccess::handle(hub, event);
    const auto with_control = hub.music(L"music-sender");
    WirelessReceiverHubTestAccess::handle(hub, event);
    check(with_control && hub.music(L"music-sender") == with_control && with_control->track_number == 1,
        "idle heartbeats preserve the track number and do not republish metadata");
    event.type = MessageType::MusicMetadata;
    event.reserved = 2;
    WirelessReceiverHubTestAccess::handle(hub, event, {'H','e','l','l','o','D','J'});
    const auto same_name = hub.music(L"music-sender");
    check(same_name && same_name->track_number == 2 && same_name->can_control() &&
        same_name->generation == initial->generation, "same-name track change keeps the active sender");
    event.type = MessageType::MusicControlAvailability;
    event.reserved = 1;
    WirelessReceiverHubTestAccess::handle(hub, {.type = MessageType::Ready});
    check(with_cover && with_cover->artwork && *with_cover->artwork == cover &&
        with_control && with_control->artwork == with_cover->artwork &&
        with_control->revision != with_cover->revision && with_control->generation == initial->generation,
        "artwork is independent from capability and unchanged artwork is shared");
    check(hub.request_music_control(L"music-sender", initial->generation,
        wireless::MusicControlCommand::PlayPause) &&
        !hub.request_music_control(L"another sender", initial->generation, wireless::MusicControlCommand::PlayPause),
        "controls are routed only to the device with the matching music session");
    connected.type = MessageType::Disconnected;
    WirelessReceiverHubTestAccess::handle(hub, connected);
    WirelessReceiverHubTestAccess::handle(hub, event);
    connected.type = MessageType::Connected;
    WirelessReceiverHubTestAccess::handle(hub, connected);
    check(!hub.music(L"music-sender") &&
        !hub.request_music_control(L"music-sender", initial->generation, wireless::MusicControlCommand::Next),
        "disconnect retires artwork and controls, including late capability updates");
    event.media_command_id++;
    WirelessReceiverHubTestAccess::handle(hub, event);
    const auto replacement = hub.music(L"music-sender");
    check(replacement && replacement->generation != initial->generation &&
        !replacement->artwork && replacement->title.empty() && replacement->can_control() &&
        !hub.request_music_control(L"music-sender", initial->generation, wireless::MusicControlCommand::Next),
        "a new music session never inherits prior track, cover or control token");
}

void test_media_command_queue() {
    using iPhoneMirror::capture::MediaCastCommand;
    using iPhoneMirror::capture::MediaCastCommandType;
    iPhoneMirror::capture::detail::MediaCommandQueue queue;
    check(queue.push(MediaCastCommand{.id = 1, .type = MediaCastCommandType::Play,
        .url = L"https://example.test/video.mp4"}), "first media command is accepted");
    check(queue.push(MediaCastCommand{.id = 2, .type = MediaCastCommandType::Seek,
        .start_position = 12.5}), "newer seek command is accepted");
    check(queue.push(MediaCastCommand{.id = 3, .type = MediaCastCommandType::Pause}),
        "newer pause command is accepted");
    check(queue.pop().id == 1 && queue.pop().id == 2 && queue.pop().id == 3,
        "media commands preserve Play/Seek/Pause order");

    check(!queue.push(MediaCastCommand{.id = 3, .type = MediaCastCommandType::Resume}) &&
        !queue.push(MediaCastCommand{.id = 2, .type = MediaCastCommandType::Seek}) &&
        !queue.push(MediaCastCommand{.id = 0, .type = MediaCastCommandType::Stop}),
        "stale and zero media commands are rejected");
    check(queue.size() == 0 && queue.latest_id() == 3,
        "media command queue rejects duplicate and out-of-order command ids");

    queue.reset();
    check(queue.push(MediaCastCommand{.id = 4, .type = MediaCastCommandType::Volume,
              .volume = 0.25}) &&
          queue.push(MediaCastCommand{.id = 5, .type = MediaCastCommandType::Volume,
              .volume = 0.75}),
        "newer media volume commands are accepted");
    const auto volume = queue.pop();
    check(volume.id == 5 && volume.type == MediaCastCommandType::Volume &&
          volume.volume == 0.75 && queue.size() == 0,
        "pending media volume changes coalesce to the newest value");

    queue.reset();
    const auto mute_specified = static_cast<std::uint32_t>(
        iPhoneMirror::MediaCastFlags::MuteSpecified);
    const auto muted = static_cast<std::uint32_t>(
        iPhoneMirror::MediaCastFlags::Muted);
    check(queue.push(MediaCastCommand{.id = 6, .type = MediaCastCommandType::Volume,
              .flags = mute_specified | muted, .volume = 0.25}) &&
          queue.push(MediaCastCommand{.id = 7, .type = MediaCastCommandType::Volume,
              .volume = 0.60}),
        "volume coalescing accepts a base-volume change after mute");
    const auto muted_volume = queue.pop();
    check(muted_volume.id == 7 && muted_volume.volume == 0.60 &&
          muted_volume.flags == (mute_specified | muted) && queue.size() == 0,
        "base-volume coalescing preserves the latest explicit mute state");

    queue.reset();
    check(queue.push(MediaCastCommand{.id = 8, .type = MediaCastCommandType::Volume,
              .flags = mute_specified | muted, .volume = 0.60}) &&
          queue.push(MediaCastCommand{.id = 9, .type = MediaCastCommandType::Volume,
              .flags = mute_specified, .volume = 0.60}),
        "explicit unmute supersedes an earlier muted command");
    const auto unmuted_volume = queue.pop();
    check(unmuted_volume.id == 9 && unmuted_volume.flags == mute_specified &&
          queue.size() == 0,
        "volume coalescing retains an explicit unmute state");

    queue.reset();
    check(queue.push(MediaCastCommand{.id = 10,
              .type = MediaCastCommandType::Volume,
              .flags = mute_specified | muted, .volume = 0.20}) &&
          queue.push(MediaCastCommand{.id = 11,
              .type = MediaCastCommandType::Play, .volume = 0.80}) &&
          queue.push(MediaCastCommand{.id = 12,
              .type = MediaCastCommandType::Volume, .volume = 0.60}),
        "media queue accepts volume changes around a new play boundary");
    const auto old_session_volume = queue.pop();
    const auto next_session_play = queue.pop();
    const auto next_session_volume = queue.pop();
    check(old_session_volume.id == 10 &&
          old_session_volume.type == MediaCastCommandType::Volume &&
          next_session_play.id == 11 &&
          next_session_play.type == MediaCastCommandType::Play &&
          next_session_volume.id == 12 &&
          next_session_volume.type == MediaCastCommandType::Volume &&
          next_session_volume.flags == 0 && queue.size() == 0,
        "volume coalescing never moves mute state across Play");

    queue.reset();
    check(queue.push(MediaCastCommand{.id = 10, .type = MediaCastCommandType::Play}),
        "media queue accepts play after reset");
    for (std::uint64_t id = 11; id <= 90; ++id)
        check(queue.push(MediaCastCommand{.id = id, .type = MediaCastCommandType::Seek,
            .start_position = static_cast<double>(id)}),
            "monotonic media command flood is accepted");
    check(queue.size() == 64, "media command queue has a hard bound");
    check(queue.pop().id == 10, "control floods never evict the Play prerequisite");
    std::uint64_t final_id{};
    while (queue.size() != 0) final_id = queue.pop().id;
    check(final_id == 90 && queue.latest_id() == 90,
        "media command queue retains the newest control and command id");
}

void test_logging_shutdown_boundary() {
    namespace logging = iPhoneMirror::logging;
    logging::shutdown();

    const auto path = std::filesystem::temp_directory_path() /
        (L"iPhoneMirror-logging-boundary-" +
            std::to_wstring(GetCurrentProcessId()) + L".log");
    std::error_code error;
    std::filesystem::remove(path, error);
    SetEnvironmentVariableW(L"IPHONE_MIRROR_LOG_FILE", path.c_str());

    logging::write("late-write-must-be-discarded");
    check(!std::filesystem::exists(path),
        "logging shutdown prevents a late write from reopening the file");

    logging::initialize();
    constexpr std::string_view sensitive_identifier =
        "00008110-0012345678901234";
    const auto identifier_fingerprint = logging::fingerprint(sensitive_identifier);
    check(identifier_fingerprint == logging::fingerprint(sensitive_identifier) &&
        identifier_fingerprint != logging::fingerprint("another-device") &&
        identifier_fingerprint.starts_with("anon-") &&
        identifier_fingerprint.find(sensitive_identifier) == std::string::npos,
        "log fingerprints are stable within a process and do not expose identifiers");
    logging::write("test_identifier_fp=" + identifier_fingerprint);
    logging::write("write-after-explicit-reinitialize");
    logging::write(iPhoneMirror::logging::Level::Warning, "test/category",
        "warning-line-one\nwarning-line-two");
    logging::write_event(iPhoneMirror::logging::Level::Error, "test",
        "synthetic_failure", "code=42");
    logging::shutdown();
    std::ifstream stream(path, std::ios::binary);
    const std::string contents{
        std::istreambuf_iterator<char>(stream), std::istreambuf_iterator<char>()};
    check(contents.find("late-write-must-be-discarded") == std::string::npos &&
        contents.find(sensitive_identifier) == std::string::npos &&
        contents.find(identifier_fingerprint) != std::string::npos &&
        contents.find("write-after-explicit-reinitialize") != std::string::npos &&
        contents.find("[level=WARN] [category=test_category]") != std::string::npos &&
        contents.find("warning-line-one warning-line-two") != std::string::npos &&
        contents.find("[level=ERROR] [category=test]") != std::string::npos &&
        contents.find("event=synthetic_failure code=42") != std::string::npos &&
        contents.find("[seq=") != std::string::npos &&
        contents.find("[session=") != std::string::npos &&
        contents.find("dropped_before_start=1") != std::string::npos &&
        contents.find("[shutdown] session=") != std::string::npos &&
        contents.find("warnings=1 errors=1") != std::string::npos,
        "structured logging preserves context, sanitizes lines, and writes a summary");

    SetEnvironmentVariableW(L"IPHONE_MIRROR_LOG_FILE", nullptr);
    stream.close();
    std::filesystem::remove(path, error);

    const auto failed_directory = std::filesystem::temp_directory_path() /
        (L"iPhoneMirror-logging-failure-" +
            std::to_wstring(GetCurrentProcessId()));
    std::filesystem::remove_all(failed_directory, error);
    std::filesystem::create_directories(failed_directory, error);
    SetEnvironmentVariableW(L"IPHONE_MIRROR_LOG_FILE", failed_directory.c_str());
    logging::initialize();
    logging::write("write-to-directory-must-be-counted");

    // A failed destination must be recoverable without tearing down Core. In
    // production this covers a transiently unavailable custom log directory.
    SetEnvironmentVariableW(L"IPHONE_MIRROR_LOG_FILE", path.c_str());
    logging::initialize();
    logging::write("write-after-failed-log-target");
    logging::shutdown();
    std::ifstream recovery_stream(path, std::ios::binary);
    const std::string recovery_contents{
        std::istreambuf_iterator<char>(recovery_stream),
        std::istreambuf_iterator<char>()};
    check(recovery_contents.find("dropped_before_start=1") != std::string::npos &&
        recovery_contents.find("write-after-failed-log-target") != std::string::npos,
        "failed log targets recover in-place and retain the dropped-write count");
    recovery_stream.close();
    SetEnvironmentVariableW(L"IPHONE_MIRROR_LOG_FILE", nullptr);
    std::filesystem::remove(path, error);
    std::filesystem::remove_all(failed_directory, error);
}

} // namespace

int run_preview_opacity_smoke();
void test_sdr_bgra_converter(bool benchmark = false);
int run_wasapi_underrun_smoke();
int run_preview_static_frame_smoke(bool retry_only = false);
int run_preview_cadence_smoke(bool request_timer_resolution = false, bool independent_source = false,
    bool slow_upload = false, unsigned interpolation_fps = 0, bool landscape = false);
int run_preview_handoff_smoke();
int run_preview_ownership_smoke();

int main(int argc, char** argv) {
    if (argc == 2 && std::string_view(argv[1]) == "--usb-geometry-only") {
        try {
            test_usb_projection_modes();
            test_usb_diagnostic_display_override();
            test_decoded_frame_rotation();
            test_queued_frame_orientation_metadata();
            test_ipad_native_usb_orientation();
            if (failures != 0) return 1;
            std::cout << "USB geometry tests passed\n";
            return 0;
        } catch (const std::exception& error) {
            std::cerr << error.what() << '\n';
            return 2;
        }
    }
    if (argc == 2 && std::string_view(argv[1]) == "--sdr-bgra-only") {
        try { test_sdr_bgra_converter(true); return 0; }
        catch (const std::exception& error) { std::cerr << error.what() << '\n'; return 1; }
    }
    if (argc == 3 && std::string_view(argv[1]) == "--usb-configure-only") {
        try {
            const auto selected = iPhoneMirror::transport::find_libusb0_device(argv[2]);
            if (!selected || !selected->can_open ||
                !iPhoneMirror::transport::apple_usb_serial_equal(selected->serial, argv[2]) ||
                !iPhoneMirror::transport::is_libusb0_quicktime_configuration_active(*selected))
                throw std::runtime_error("Exact active QuickTime identity required");
            const auto identity = iPhoneMirror::transport::make_apple_usb_identity(*selected);
            usb_init();
            if (usb_find_busses() < 0 || usb_find_devices() < 0)
                throw std::runtime_error("USB enumeration failed");
            struct usb_device* matching{};
            unsigned matches{};
            for (auto* bus = usb_get_busses(); bus; bus = bus->next)
                for (auto* device = bus->devices; device; device = device->next) {
                    const auto topology = std::format("{}:{:08x}:{}", bus->dirname, bus->location, device->filename);
                    if (topology == identity.topology_id && device->descriptor.idVendor == 0x05ac) {
                        matching = device;
                        ++matches;
                    }
                }
            if (matches != 1) throw std::runtime_error("Exact topology changed");
            std::unique_ptr<usb_dev_handle, decltype(&usb_close)> handle(usb_open(matching), &usb_close);
            if (!handle) throw std::runtime_error("Selected device open failed");
            char serial[256]{};
            const auto length = usb_get_string_simple(handle.get(), matching->descriptor.iSerialNumber, serial, sizeof(serial));
            if (length <= 0 || length > static_cast<int>(sizeof(serial)) ||
                !iPhoneMirror::transport::apple_usb_serial_equal(std::string_view(serial, static_cast<std::size_t>(length)), argv[2]))
                throw std::runtime_error("Fresh exact serial validation failed");
            char active{};
            if (usb_control_msg(handle.get(), 0x80, 0x08, 0, 0, &active, 1, 1000) != 1 ||
                static_cast<unsigned char>(active) != identity.expected_quicktime_configuration)
                throw std::runtime_error("Active configuration changed");
            const auto result = usb_set_configuration(handle.get(), identity.expected_quicktime_configuration);
            if (result < 0) throw std::runtime_error("Selected configuration initialization failed");
            std::cout << "QuickTime configuration initialized; interface_claims=0 media_packets=0\n";
            return 0;
        } catch (const std::exception& error) {
            std::cerr << error.what() << '\n';
            return 1;
        }
    }
    if (argc == 3 && std::string_view(argv[1]) == "--usb-quicktime-open-only") {
        try {
            // Opt-in hardware isolation after the caller's exact activation.
            // No media, mux, HID, Pair or vendor transition request is sent.
            const auto selected = iPhoneMirror::transport::find_libusb0_device(argv[2]);
            if (!selected || !selected->can_open ||
                !iPhoneMirror::transport::apple_usb_serial_equal(selected->serial, argv[2]) ||
                !iPhoneMirror::transport::is_libusb0_quicktime_configuration_active(*selected)) {
                std::cerr << "Exact active QuickTime identity required\n";
                return 2;
            }
            const auto identity = iPhoneMirror::transport::make_apple_usb_identity(*selected);
            auto connection = iPhoneMirror::transport::LibUsb0Connection::open_quicktime(identity,
                {.allow_configuration_initialization = true});
            connection.close();
            std::cout << "QuickTime interface initialized, claimed and closed; media_packets=0\n";
            return 0;
        } catch (const std::exception& error) {
            std::cerr << error.what() << '\n';
            return 1;
        }
    }
    if (argc == 3 && std::string_view(argv[1]) == "--usb-helper-identity") {
        // Only resolve the exact current phone. The caller must still use the
        // helper's independent fresh serial validation before any transition.
        const auto selected = iPhoneMirror::transport::find_libusb0_device(argv[2]);
        if (!selected || !selected->can_open ||
            !iPhoneMirror::transport::apple_usb_serial_equal(selected->serial, argv[2])) {
            std::cerr << "Exact readable USB identity missing\n";
            return 2;
        }
        const auto identity = iPhoneMirror::transport::make_apple_usb_identity(*selected);
        std::cout << "topology=" << identity.topology_id << '\n'
                  << "expected_configuration=" << static_cast<unsigned>(identity.expected_quicktime_configuration) << '\n';
        return 0;
    }
    if (argc == 3 && std::string_view(argv[1]) == "--usb-restore-state") {
        // Read-only hardware evidence using the same discovery paths as restore.
        const auto pnp = iPhoneMirror::device::inspect_apple_normal_usb_stack(argv[2]);
        std::cout << "parent=" << pnp.parent_started
                  << " media=" << pnp.media_interface_started
                  << " management=" << pnp.management_interface_started << '\n';
        const auto configuration =
            iPhoneMirror::device::inspect_apple_usb_configuration(argv[2]);
        std::cout << "active_configuration_known=" << configuration.has_value()
                  << " active_configuration="
                  << (configuration ? static_cast<unsigned>(*configuration) : 0U)
                  << '\n';
        for (const auto port : {std::uint16_t{27015}, std::uint16_t{37015}}) {
            try {
                iPhoneMirror::transport::UsbMuxClient mux(port);
                const auto devices = mux.list_devices();
                std::cout << "port=" << port << " selected_usb="
                          << mux.contains_usb_device(devices, argv[2]) << '\n';
            } catch (const std::exception&) {
                std::cout << "port=" << port << " unavailable\n";
            }
        }
        return 0;
    }
    if (argc == 2 && std::string_view(argv[1]) == "--device-appearance-only") {
        test_device_metadata_recovery();
        iPhoneMirror::DeviceAppearanceInfo appearance{};
        check(im_get_device_appearance(L"fixture-missing", &appearance) != 0,
            "appearance getter validates caller buffer size");
        appearance.struct_size = sizeof(appearance);
        check(im_get_device_appearance(L"fixture-missing", &appearance) == 0 &&
            appearance.enclosure_color[0] == 0 && appearance.housing_color[0] == 0,
            "missing cached identity never inherits another device's appearance");
        std::cout << "Device appearance metadata tests complete\n";
        return failures == 0 ? 0 : 1;
    }
    if (argc == 2 && std::string_view(argv[1]) == "--preview-opacity-only")
        return run_preview_opacity_smoke();
    if (argc == 2 && std::string_view(argv[1]) == "--wasapi-underrun-only")
        return run_wasapi_underrun_smoke();
    if (argc == 2 && std::string_view(argv[1]) == "--preview-static-frame-only")
        return run_preview_static_frame_smoke();
    if (argc == 2 && std::string_view(argv[1]) == "--preview-landscape-interpolation-only")
        return run_preview_cadence_smoke(false, false, false, 88, true);
    if (argc == 2 && std::string_view(argv[1]) == "--preview-interpolation-only")
        return run_preview_cadence_smoke(false, false, false, 144);
    if (argc == 2 && std::string_view(argv[1]) == "--preview-cadence-only")
        return run_preview_cadence_smoke();
    if (argc == 2 && std::string_view(argv[1]) == "--preview-cadence-timer-only")
        return run_preview_cadence_smoke(true);
    if (argc == 2 && std::string_view(argv[1]) == "--preview-cadence-producer-only")
        return run_preview_cadence_smoke(false, true);
    if (argc == 2 && std::string_view(argv[1]) == "--preview-cadence-producer-timer-only")
        return run_preview_cadence_smoke(true, true);
    if (argc == 2 && std::string_view(argv[1]) == "--preview-cadence-slow-upload-only")
        return run_preview_cadence_smoke(true, true, true);
    if (argc == 2 && std::string_view(argv[1]) == "--preview-static-frame-retry-only")
        return run_preview_static_frame_smoke(true);
    if (argc == 2 && std::string_view(argv[1]) == "--preview-handoff-only")
        return run_preview_handoff_smoke();
    if (argc == 2 && std::string_view(argv[1]) == "--preview-ownership-only")
        return run_preview_ownership_smoke();
    if (argc == 2 && std::string_view(argv[1]) == "--usb-runtime-probe-only") {
        try {
            test_libusb_runtime();
            test_active_apple_usb_identity_cache();
        } catch (const std::exception& error) {
            std::cerr << "UNEXPECTED: " << error.what() << '\n';
            return 2;
        }
        if (failures != 0) {
            std::cerr << failures << " test(s) failed\n";
            return 1;
        }
        std::cout << "USB runtime probe policy tests passed\n";
        return 0;
    }

    {
        const iPhoneMirror::quicktime::SessionOptions native_options;
        check(native_options.requested_width == 1206 && native_options.requested_height == 2622,
            "default HPD1 requests the verified native portrait tier");
        check(!native_options.request_native_display_size,
            "default HPD1 includes the verified native DisplaySize");
        check(!native_options.demo_mode, "default HPD1 preserves the real status bar");
    }
    try {
        test_plist();
        test_sdr_bgra_converter();
        test_device_metadata_recovery();
        test_decoder_runtime_fallback_chain();
        test_quicktime_framing();
        test_gpu_frame_readback();
        test_h264();
        test_decoded_frame_rotation();
        test_system_orientation_timeline();
        test_usb_orientation_warning();
    test_native_display_reconfigure_with_busy_audio();
        test_queued_frame_orientation_metadata();
        test_ipad_native_usb_orientation();
        test_bundled_h264_444_decoder();
        test_bundled_decoder_cadence();
        test_coremedia();
        test_upstream_capture_fixtures();
        test_session_protocol();
        test_preview_frame_identity();
        test_interpolation_clock();
        test_preview_audio_sync();
        test_usb_projection_modes();
        test_usb_diagnostic_display_override();
        test_apple_usb_serial_matching();
        test_apple_usb_filter_safety();
        test_active_apple_usb_identity_cache();
        test_apple_usb_reenumeration_selection();
        test_libusb_runtime();
        test_media_foundation_decoder();
        test_decoder_switch_transaction();
        test_wireless_decoder_status();
        test_external_media_source();
        test_capture_media_safety_helpers();
        test_image_adjustment_api_validation();
        test_wireless_i420_conversion();
        test_wireless_multi_stream_isolation();
        test_wireless_screen_content_geometry();
        test_wireless_audio_only_stream();
        test_wireless_volume_before_connection();
        test_wireless_music_session();
        test_wireless_partial_readiness();
        test_media_command_queue();
        test_logging_shutdown_boundary();
    } catch (const std::exception& error) {
        std::cerr << "UNEXPECTED: " << error.what() << '\n';
        return 2;
    }
    if (failures != 0) {
        std::cerr << failures << " test(s) failed\n";
        return 1;
    }
    std::cout << "All native protocol tests passed\n";
    return 0;
}
