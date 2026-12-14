#include "Protocol/QuickTimeSession.h"

#include "Logging.h"

#include <bit>
#include <cmath>
#include <format>
#include <span>
#include <stdexcept>
#include <string_view>
#include <utility>

namespace iPhoneMirror::quicktime {
namespace {

constexpr std::uint64_t EmptyClockRef = 1;

std::uint32_t u32le(const std::uint8_t* p) noexcept {
    return static_cast<std::uint32_t>(p[0]) |
        (static_cast<std::uint32_t>(p[1]) << 8U) |
        (static_cast<std::uint32_t>(p[2]) << 16U) |
        (static_cast<std::uint32_t>(p[3]) << 24U);
}

std::uint64_t u64le(const std::uint8_t* p) noexcept {
    return static_cast<std::uint64_t>(u32le(p)) | (static_cast<std::uint64_t>(u32le(p + 4)) << 32U);
}

void append_u32(std::vector<std::uint8_t>& bytes, std::uint32_t value) {
    for (int shift = 0; shift < 32; shift += 8) bytes.push_back(static_cast<std::uint8_t>(value >> shift));
}

void append_u64(std::vector<std::uint8_t>& bytes, std::uint64_t value) {
    append_u32(bytes, static_cast<std::uint32_t>(value));
    append_u32(bytes, static_cast<std::uint32_t>(value >> 32U));
}

std::vector<std::uint8_t> wrap_value(std::uint32_t magic, std::span<const std::uint8_t> payload) {
    std::vector<std::uint8_t> result;
    result.reserve(8 + payload.size());
    append_u32(result, static_cast<std::uint32_t>(8 + payload.size()));
    append_u32(result, magic);
    result.insert(result.end(), payload.begin(), payload.end());
    return result;
}

std::vector<std::uint8_t> number_u32(std::uint32_t value) {
    std::vector<std::uint8_t> payload{3};
    append_u32(payload, value);
    return wrap_value(fourcc('n', 'm', 'b', 'v'), payload);
}

std::vector<std::uint8_t> number_f64(double value) {
    std::vector<std::uint8_t> payload{6};
    append_u64(payload, std::bit_cast<std::uint64_t>(value));
    return wrap_value(fourcc('n', 'm', 'b', 'v'), payload);
}

std::vector<std::uint8_t> boolean_value(bool value) {
    const std::uint8_t byte = value ? 1 : 0;
    return wrap_value(fourcc('b', 'u', 'l', 'v'), std::span(&byte, 1));
}

std::vector<std::uint8_t> string_value(std::string_view value) {
    return wrap_value(fourcc('s', 't', 'r', 'v'),
        std::span(reinterpret_cast<const std::uint8_t*>(value.data()), value.size()));
}

std::vector<std::uint8_t> data_value(std::span<const std::uint8_t> value) {
    return wrap_value(fourcc('d', 'a', 't', 'v'), value);
}

using Entry = std::pair<std::string, std::vector<std::uint8_t>>;

std::vector<std::uint8_t> dictionary(std::vector<Entry> entries) {
    std::vector<std::uint8_t> payload;
    for (auto& [key, value] : entries) {
        const auto key_bytes = wrap_value(fourcc('s', 't', 'r', 'k'),
            std::span(reinterpret_cast<const std::uint8_t*>(key.data()), key.size()));
        std::vector<std::uint8_t> pair_payload;
        pair_payload.reserve(key_bytes.size() + value.size());
        pair_payload.insert(pair_payload.end(), key_bytes.begin(), key_bytes.end());
        pair_payload.insert(pair_payload.end(), value.begin(), value.end());
        const auto pair = wrap_value(fourcc('k', 'e', 'y', 'v'), pair_payload);
        payload.insert(payload.end(), pair.begin(), pair.end());
    }
    return wrap_value(fourcc('d', 'i', 'c', 't'), payload);
}

std::vector<std::uint8_t> async_dict(std::uint32_t subtype, std::uint64_t clock,
    std::vector<std::uint8_t> dict) {
    std::vector<std::uint8_t> result;
    result.reserve(20 + dict.size());
    append_u32(result, static_cast<std::uint32_t>(20 + dict.size()));
    append_u32(result, fourcc('a', 's', 'y', 'n'));
    append_u64(result, clock);
    append_u32(result, subtype);
    result.insert(result.end(), dict.begin(), dict.end());
    return result;
}

std::vector<std::uint8_t> make_hpd1(const SessionOptions& options) {
    if (options.request_native_display_size) {
        return async_dict(fourcc('h', 'p', 'd', '1'), EmptyClockRef, dictionary({
            {"Valeria", boolean_value(options.demo_mode)},
            {"HEVCDecoderSupports444", boolean_value(options.advertise_hevc_444)},
        }));
    }
    auto display_size = dictionary({
        {"Width", number_f64(options.requested_width)},
        {"Height", number_f64(options.requested_height)},
    });
    auto entries = std::vector<Entry>{
        {"Valeria", boolean_value(options.demo_mode)},
        {"HEVCDecoderSupports444", boolean_value(options.advertise_hevc_444)},
        {"DisplaySize", std::move(display_size)},
    };
    if (options.native_airplay) {
        entries.emplace_back("Stevenote", boolean_value(true));
        entries.emplace_back("H264DecoderSupports444", boolean_value(true));
    }
    return async_dict(fourcc('h', 'p', 'd', '1'), EmptyClockRef, dictionary(std::move(entries)));
}

std::vector<std::uint8_t> default_audio_descriptor() {
    std::vector<std::uint8_t> result;
    result.reserve(56);
    append_u64(result, std::bit_cast<std::uint64_t>(48000.0));
    append_u32(result, fourcc('l', 'p', 'c', 'm'));
    append_u32(result, 12);
    append_u32(result, 4);
    append_u32(result, 1);
    append_u32(result, 4);
    append_u32(result, 2);
    append_u32(result, 16);
    append_u32(result, 0);
    append_u64(result, std::bit_cast<std::uint64_t>(48000.0));
    append_u64(result, std::bit_cast<std::uint64_t>(48000.0));
    return result;
}

std::vector<std::uint8_t> make_hpa1(std::uint64_t clock) {
    const auto descriptor = default_audio_descriptor();
    return async_dict(fourcc('h', 'p', 'a', '1'), clock, dictionary({
        {"BufferAheadInterval", number_f64(0.07300000000000001)},
        {"deviceUID", string_value("Valeria")},
        {"ScreenLatency", number_f64(0.04)},
        {"formats", data_value(descriptor)},
        {"EDIDAC3Support", number_u32(0)},
        {"deviceName", string_value("Valeria")},
    }));
}

std::vector<std::uint8_t> clock_reply(std::uint64_t correlation, std::uint64_t clock) {
    std::vector<std::uint8_t> result;
    result.reserve(28);
    append_u32(result, 28);
    append_u32(result, fourcc('r', 'p', 'l', 'y'));
    append_u64(result, correlation);
    append_u32(result, 0);
    append_u64(result, clock);
    return result;
}

std::vector<std::uint8_t> zero_reply(std::uint64_t correlation) {
    std::vector<std::uint8_t> result;
    result.reserve(24);
    append_u32(result, 24);
    append_u32(result, fourcc('r', 'p', 'l', 'y'));
    append_u64(result, correlation);
    append_u64(result, 0);
    return result;
}

std::vector<std::uint8_t> afmt_reply(std::uint64_t correlation) {
    const auto dict = dictionary({{"Error", number_u32(0)}});
    std::vector<std::uint8_t> result;
    result.reserve(20 + dict.size());
    append_u32(result, static_cast<std::uint32_t>(20 + dict.size()));
    append_u32(result, fourcc('r', 'p', 'l', 'y'));
    append_u64(result, correlation);
    append_u32(result, 0);
    result.insert(result.end(), dict.begin(), dict.end());
    return result;
}

std::vector<std::uint8_t> time_reply(std::uint64_t correlation, std::int64_t nanoseconds) {
    std::vector<std::uint8_t> result;
    result.reserve(44);
    append_u32(result, 44);
    append_u32(result, fourcc('r', 'p', 'l', 'y'));
    append_u64(result, correlation);
    append_u32(result, 0);
    append_u64(result, static_cast<std::uint64_t>(nanoseconds));
    append_u32(result, 1'000'000'000);
    append_u32(result, 1);
    append_u64(result, 0);
    return result;
}

std::vector<std::uint8_t> skew_reply(std::uint64_t correlation, double skew) {
    std::vector<std::uint8_t> result;
    result.reserve(28);
    append_u32(result, 28);
    append_u32(result, fourcc('r', 'p', 'l', 'y'));
    append_u64(result, correlation);
    append_u32(result, 0);
    append_u64(result, std::bit_cast<std::uint64_t>(skew));
    return result;
}

std::vector<std::uint8_t> async_control(std::uint32_t subtype, std::uint64_t clock) {
    std::vector<std::uint8_t> result;
    result.reserve(20);
    append_u32(result, 20);
    append_u32(result, fourcc('a', 's', 'y', 'n'));
    append_u64(result, clock);
    append_u32(result, subtype);
    return result;
}

std::uint64_t correlation(const Packet& packet) {
    if (packet.payload.size() < 24) throw std::runtime_error("SYNC packet is shorter than correlation id");
    return u64le(packet.payload.data() + 16);
}

} // namespace

SessionProtocol::SessionProtocol(SessionOptions options)
    : options_(options), release_audio_on_stop_(options.request_audio) { reset(); }

void SessionProtocol::reset() {
    state_ = SessionState::WaitingForPing;
    epoch_ = std::chrono::steady_clock::now();
    device_audio_clock_ = local_audio_clock_ = device_video_clock_ = local_video_clock_ = local_host_clock_ = 0;
    have_audio_clock_ = false;
    audio_route_release_pending_ = false;
    video_frames_ = audio_packets_ = 0;
    need_sent_ = reply_received_ = 0;
    last_video_sample_at_.reset();
    last_audio_sample_at_.reset();
    video_format_.reset();
    audio_format_.reset();
    negotiated_audio_.reset();
}

namespace {

// Rate-limited one-line hex preview for protocol diagnostics. Keeps a single
// idle-screen reproduction to a handful of lines while still exposing the
// clock fields needed to correlate a device stall with NEED/RPLY traffic.
void log_packet_diagnostic(std::string_view event, std::uint64_t sequence,
    std::uint64_t clock_or_correlation, std::span<const std::uint8_t> payload) {
    const auto preview_bytes = std::min<std::size_t>(payload.size(), 24);
    std::string preview;
    preview.reserve(preview_bytes * 3);
    for (std::size_t index = 0; index < preview_bytes; ++index)
        preview += std::format("{:02x}", payload[index]);
    logging::write(std::format(
        "{} n={} clock_or_correlation={} bytes={} hex={}",
        event, sequence, clock_or_correlation, payload.size(), preview));
}

} // namespace

SessionEvent SessionProtocol::process(const Packet& packet) {
    SessionEvent event;
    event.state = state_;
    try {
        if (packet.kind == PacketKind::Ping) {
            event.outbound.push_back(make_ping());
            state_ = SessionState::WaitingForAudioClock;
        } else if (packet.kind == PacketKind::Sync) {
            const auto id = correlation(packet);
            if (packet.subtype == fourcc('c', 'w', 'p', 'a')) {
                if (packet.payload.size() < 32) throw std::runtime_error("CWPA has no device audio clock");
                device_audio_clock_ = u64le(packet.payload.data() + 24);
                have_audio_clock_ = true;
                local_audio_clock_ = device_audio_clock_ + 0x1000;
                event.outbound.push_back(make_hpd1(options_));
                event.outbound.push_back(clock_reply(id, local_audio_clock_));
                if (options_.request_audio && state_ != SessionState::Stopping && state_ != SessionState::Stopped)
                    event.outbound.push_back(make_hpa1(device_audio_clock_));
                state_ = SessionState::Negotiating;
            } else if (packet.subtype == fourcc('a', 'f', 'm', 't')) {
                if (packet.payload.size() < 64) throw std::runtime_error("AFMT has no ASBD");
                negotiated_audio_ = coremedia::parse_audio_format(std::span(packet.payload).subspan(24, 40));
                event.outbound.push_back(afmt_reply(id));
            } else if (packet.subtype == fourcc('c', 'v', 'r', 'p')) {
                if (packet.payload.size() < 32) throw std::runtime_error("CVRP has no device video clock");
                device_video_clock_ = u64le(packet.payload.data() + 24);
                local_video_clock_ = device_video_clock_ + 0x1000af;
                ++need_sent_;
                if (need_sent_ <= 3 || need_sent_ % 25 == 0)
                    log_packet_diagnostic("qt_need_sent", need_sent_,
                        device_video_clock_, {});
                event.outbound.push_back(make_need(device_video_clock_));
                event.outbound.push_back(clock_reply(id, local_video_clock_));
            } else if (packet.subtype == fourcc('c', 'l', 'o', 'k')) {
                local_host_clock_ = packet.clock_ref + 0x10000;
                event.outbound.push_back(clock_reply(id, local_host_clock_));
            } else if (packet.subtype == fourcc('t', 'i', 'm', 'e')) {
                const auto elapsed = std::chrono::duration_cast<std::chrono::nanoseconds>(
                    std::chrono::steady_clock::now() - epoch_).count();
                event.outbound.push_back(time_reply(id, elapsed));
            } else if (packet.subtype == fourcc('s', 'k', 'e', 'w')) {
                event.outbound.push_back(skew_reply(id, 48000.0));
            } else if (packet.subtype == fourcc('g', 'o', '!', ' ')) {
                event.outbound.push_back(zero_reply(id));
            } else if (packet.subtype == fourcc('s', 't', 'o', 'p')) {
                event.outbound.push_back(zero_reply(id));
                const bool route_release = audio_route_release_pending_ &&
                    (packet.clock_ref == device_audio_clock_ || packet.clock_ref == local_audio_clock_);
                if (route_release && state_ != SessionState::Stopping) {
                    audio_route_release_pending_ = false;
                } else if (state_ == SessionState::Stopping || !options_.request_audio) {
                    state_ = SessionState::Stopped;
                } else if (state_ != SessionState::Stopped) {
                    // SYNC STOP addresses a clock. With PC audio, changing the
                    // microphone can stop a clock while both EAT and FEED are
                    // still arriving. Each FEED still needs its video credit.
                    logging::write("quicktime_clock_stop windows_audio=retained");
                }
            } else {
                event.warning = "unsupported SYNC subtype " + fourcc_string(packet.subtype);
            }
        } else if (packet.kind == PacketKind::Async) {
            if (packet.is_video_sample()) {
                const bool tearing_down = state_ == SessionState::Stopping ||
                    state_ == SessionState::Stopped;
                const auto envelope = coremedia::parse_sample_envelope(packet.payload);
                auto sample = coremedia::parse_sample_buffer(envelope.serialized_sample_buffer);
                if (sample.format) video_format_ = sample.format;
                event.video_sample = std::move(sample);
                ++video_frames_;
                const auto video_now = std::chrono::steady_clock::now();
                if (last_video_sample_at_) {
                    const auto gap = video_now - *last_video_sample_at_;
                    if (gap >= std::chrono::seconds(1))
                        logging::write(std::format(
                            "qt_video_resume frame={} gap_ms={}",
                            video_frames_,
                            std::chrono::duration_cast<std::chrono::milliseconds>(gap).count()));
                }
                last_video_sample_at_ = video_now;
                if (video_frames_ <= 5 || video_frames_ % 25 == 0)
                    logging::write(std::format("qt_video_sample frame={}", video_frames_));
                if (!tearing_down && device_video_clock_ != 0) {
                    ++need_sent_;
                    if (need_sent_ <= 3 || need_sent_ % 25 == 0)
                        logging::write(std::format(
                            "qt_need_sent n={} device_clock={}",
                            need_sent_, device_video_clock_));
                    event.outbound.push_back(make_need(device_video_clock_));
                }
                // Media already queued by the device can arrive after HPD0 or
                // SYNC STOP. It must not roll a teardown state back to
                // Streaming and suppress the final HPD0 release control.
                if (!tearing_down)
                    state_ = SessionState::Streaming;
            } else if (packet.is_audio_sample()) {
                const auto envelope = coremedia::parse_sample_envelope(packet.payload);
                auto sample = coremedia::parse_sample_buffer(envelope.serialized_sample_buffer);
                if (sample.format) audio_format_ = sample.format;
                event.audio_sample = std::move(sample);
                ++audio_packets_;
                const auto audio_now = std::chrono::steady_clock::now();
                if (last_audio_sample_at_) {
                    const auto gap = audio_now - *last_audio_sample_at_;
                    if (gap >= std::chrono::seconds(1))
                        logging::write(std::format(
                            "qt_audio_resume packet={} gap_ms={}",
                            audio_packets_,
                            std::chrono::duration_cast<std::chrono::milliseconds>(gap).count()));
                }
                last_audio_sample_at_ = audio_now;
                if (audio_packets_ <= 5 || audio_packets_ % 25 == 0)
                    logging::write(std::format("qt_audio_sample packet={}", audio_packets_));
            }
        } else if (packet.kind == PacketKind::Reply) {
            // Diagnostics only: the device's clock answer to our NEED probe is
            // currently ignored by design; log it (rate-limited) to confirm
            // what the device returns and whether it keeps arriving while the
            // media stream stalls. No protocol behavior is changed here.
            ++reply_received_;
            if (reply_received_ <= 3 || reply_received_ % 20 == 0)
                log_packet_diagnostic("qt_reply_received", reply_received_,
                    packet.clock_ref, packet.payload);
        }
    } catch (const std::exception& error) {
        state_ = SessionState::Error;
        event.warning = error.what();
    }
    event.state = state_;
    return event;
}

std::vector<std::vector<std::uint8_t>> SessionProtocol::stop_messages() {
    state_ = SessionState::Stopping;
    std::vector<std::vector<std::uint8_t>> messages;
    if (release_audio_on_stop_ || options_.request_audio) {
        // Use the negotiated device audio clock when available. If the
        // session failed before CWPA/PING, still send the same audio-stop
        // control as the reference clients with the protocol empty clock.
        const auto audio_clock = device_audio_clock_ != 0 ? device_audio_clock_ : EmptyClockRef;
        messages.push_back(async_control(fourcc('h', 'p', 'a', '0'), audio_clock));
    }
    messages.push_back(async_control(fourcc('h', 'p', 'd', '0'), EmptyClockRef));
    return messages;
}

std::vector<std::uint8_t> SessionProtocol::set_audio_route(bool to_pc) {
    if (options_.request_audio == to_pc) return {};
    options_.request_audio = to_pc;
    if (!have_audio_clock_) return {};
    if (!to_pc) audio_route_release_pending_ = true;
    return to_pc ? make_hpa1(device_audio_clock_) :
        async_control(fourcc('h', 'p', 'a', '0'), device_audio_clock_);
}

std::vector<std::vector<std::uint8_t>> SessionProtocol::complete_stop_messages() {
    state_ = SessionState::Stopped;
    // Apple's reference teardown sends HPD0 once to request display release,
    // waits for both audio/video RELS notifications, then sends HPD0 once more
    // before the USB interface is released.
    return {async_control(fourcc('h', 'p', 'd', '0'), EmptyClockRef)};
}

std::vector<std::vector<std::uint8_t>> SessionProtocol::begin_display_reconfigure(
    std::uint32_t width, std::uint32_t height) {
    options_.request_native_display_size = false;
    options_.requested_width = width;
    options_.requested_height = height;
    return {async_control(fourcc('h', 'p', 'd', '0'), EmptyClockRef)};
}

std::vector<std::vector<std::uint8_t>> SessionProtocol::complete_display_reconfigure() {
    std::vector<std::vector<std::uint8_t>> messages;
    messages.push_back(make_hpd1(options_));
    if (device_video_clock_ != 0) messages.push_back(make_need(device_video_clock_));
    return messages;
}

} // namespace iPhoneMirror::quicktime
