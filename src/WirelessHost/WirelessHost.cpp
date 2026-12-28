// SPDX-License-Identifier: GPL-3.0-only

#include "ReceiverPorts.h"
#include "IpcProtocol.h"
#include "DlnaRenderer.h"
#include "HttpUrl.h"
#include "HostCommon.h"
#include "MusicMetadata.h"
#include "MusicRemote.h"
#include "../../third_party/airplay-server/patches/airplay-music-callback.h"
#include "../../third_party/airplay-server/patches/airplay-mirror-codec-policy.h"

#include <Windows.h>
#include <bcrypt.h>
#include <ws2tcpip.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <charconv>
#include <condition_variable>
#include <cstdint>
#include <cstring>
#include <cmath>
#include <deque>
#include <filesystem>
#include <format>
#include <limits>
#include <map>
#include <mutex>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <thread>
#include <utility>
#include <vector>

namespace {

using namespace iPhoneMirror::host_common;

constexpr char StartExport[] = "?fgServerStart@@YAPEAXQEBDIIPEAVIAirServerCallback@@@Z";
constexpr char StopExport[] = "?fgServerStop@@YAXPEAX@Z";

std::once_flag diagnostic_salt_once;
std::array<unsigned char, 32> diagnostic_salt{};
bool diagnostic_salt_ready{};

void initialize_diagnostic_salt() noexcept {
    diagnostic_salt_ready = BCryptGenRandom(nullptr, diagnostic_salt.data(),
        static_cast<ULONG>(diagnostic_salt.size()), BCRYPT_USE_SYSTEM_PREFERRED_RNG) >= 0;
}

std::string anonymous_label(std::string_view value) noexcept {
    try {
        if (value.empty()) return "anon-empty";
        if (value.size() > std::numeric_limits<ULONG>::max()) return "anon-too-large";
        std::call_once(diagnostic_salt_once, initialize_diagnostic_salt);
        if (!diagnostic_salt_ready) return "anon-unavailable";

        BCRYPT_ALG_HANDLE algorithm{};
        BCRYPT_HASH_HANDLE hash{};
        std::array<unsigned char, 32> digest{};
        bool success = BCryptOpenAlgorithmProvider(
            &algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) >= 0;
        success = success && BCryptCreateHash(
            algorithm, &hash, nullptr, 0, nullptr, 0, 0) >= 0;
        success = success && BCryptHashData(hash, diagnostic_salt.data(),
            static_cast<ULONG>(diagnostic_salt.size()), 0) >= 0;
        success = success && BCryptHashData(hash,
            reinterpret_cast<PUCHAR>(const_cast<char*>(value.data())),
            static_cast<ULONG>(value.size()), 0) >= 0;
        success = success && BCryptFinishHash(hash, digest.data(),
            static_cast<ULONG>(digest.size()), 0) >= 0;
        if (hash) BCryptDestroyHash(hash);
        if (algorithm) BCryptCloseAlgorithmProvider(algorithm, 0);
        if (!success) return "anon-unavailable";

        constexpr char hex[] = "0123456789abcdef";
        std::string result = "anon-";
        result.reserve(result.size() + 24);
        for (std::size_t index = 0; index < 12; ++index) {
            result.push_back(hex[digest[index] >> 4]);
            result.push_back(hex[digest[index] & 0x0f]);
        }
        return result;
    } catch (...) {
        return "anon-unavailable";
    }
}

struct SFgAudioFrame {
    unsigned long long pts;
    unsigned int sampleRate;
    unsigned short channels;
    unsigned short bitsPerSample;
    unsigned int dataLen;
    unsigned char* data;
};

struct SFgVideoFrame {
    unsigned long long pts;
    int isKey;
    unsigned int width;
    unsigned int height;
    unsigned int pitch[3];
    unsigned int dataLen[3];
    unsigned int dataTotalLen;
    unsigned char* data;
};

class IAirServerCallback {
public:
    virtual void connected(const char* remote_name, const char* remote_device_id) = 0;
    virtual void disconnected(const char* remote_name, const char* remote_device_id) = 0;
    virtual void outputAudio(SFgAudioFrame* data, const char* remote_name,
        const char* remote_device_id) = 0;
    virtual void outputVideo(SFgVideoFrame* data, const char* remote_name,
        const char* remote_device_id) = 0;
    virtual void videoPlay(char* url, double volume, double start_position) = 0;
    virtual void videoGetPlayInfo(double* duration, double* position, double* rate) = 0;
    virtual void setVolume(float volume, const char* remote_name,
        const char* remote_device_id) = 0;
    virtual void log(int level, const char* message) = 0;
};

using StartServer = void* (__cdecl*)(const char*, unsigned int, unsigned int,
    IAirServerCallback*);
using StopServer = void (__cdecl*)(void*);
using SendMusicEventCommand = int (__cdecl*)(const void*, unsigned int);
using StartServerWithMusic = void* (__cdecl*)(const char*, unsigned int, unsigned int,
    IAirServerCallback*, void*, im_music_callback);
using PlaybackStateCallback = int (__cdecl*)(void*, unsigned long long*);
using SetPlaybackStateCallback = void (__cdecl*)(void*, void*, PlaybackStateCallback);

struct DeviceMetadata {
    std::string device_id;
    std::string product_type;
    std::string os_version;
};

std::optional<DeviceMetadata> parse_device_metadata(std::string_view message) {
    constexpr std::string_view prefix = "IPHONE_MIRROR_DEVICE_INFO\t";
    if (!message.starts_with(prefix)) return std::nullopt;
    message.remove_prefix(prefix.size());

    std::array<std::string_view, 3> fields{};
    for (std::size_t index = 0; index < fields.size(); ++index) {
        auto& field = fields[index];
        const auto separator = message.find('\t');
        if (index + 1 == fields.size()) {
            if (separator != std::string_view::npos) return std::nullopt;
            field = message;
        } else {
            if (separator == std::string_view::npos) return std::nullopt;
            field = message.substr(0, separator);
            message.remove_prefix(separator + 1);
        }
    }

    const auto valid_field = [](std::string_view value, std::size_t limit,
        bool allow_empty) {
        if ((!allow_empty && value.empty()) || value.size() >= limit) return false;
        return std::ranges::all_of(value, [](unsigned char character) {
            return character >= 0x20 && character <= 0x7e;
        });
    };
    if (!valid_field(fields[0], iPhoneMirror::wireless::DeviceIdBytes, false) ||
        !valid_field(fields[1], iPhoneMirror::wireless::ProductTypeBytes, true) ||
        !valid_field(fields[2], iPhoneMirror::wireless::OsVersionBytes, true))
        return std::nullopt;
    return DeviceMetadata{
        .device_id = std::string(fields[0]),
        .product_type = std::string(fields[1]),
        .os_version = std::string(fields[2]),
    };
}

std::optional<iPhoneMirror::wireless::MessageHeader> parse_mirror_event(
    std::string_view message) {
    using namespace iPhoneMirror::wireless;
    MessageHeader header;
    std::size_t count{};
    if (message.starts_with("IPHONE_MIRROR_VIDEO_STATE\t")) {
        message.remove_prefix(std::string_view("IPHONE_MIRROR_VIDEO_STATE\t").size());
        header.type = MessageType::MirrorState;
        count = 2;
    } else if (message.starts_with("IPHONE_MIRROR_VIDEO_GEOMETRY\t")) {
        message.remove_prefix(std::string_view("IPHONE_MIRROR_VIDEO_GEOMETRY\t").size());
        header.type = MessageType::MirrorGeometry;
        count = 5;
    } else return std::nullopt;
    std::array<std::string_view, 5> fields{};
    for (std::size_t index = 0; index < count; ++index) {
        const auto separator = message.find('\t');
        if (index + 1 == count) {
            if (separator != std::string_view::npos) return std::nullopt;
            fields[index] = message;
        } else {
            if (separator == std::string_view::npos) return std::nullopt;
            fields[index] = message.substr(0, separator);
            message.remove_prefix(separator + 1);
        }
    }
    if (fields[0].empty() || fields[0].size() >= DeviceIdBytes ||
        !std::ranges::all_of(fields[0], [](unsigned char c) { return c >= 32 && c <= 126; }))
        return std::nullopt;
    std::memcpy(header.device_id, fields[0].data(), fields[0].size());
    std::array<std::uint32_t, 4> numbers{};
    for (std::size_t index = 1; index < count; ++index) {
        const auto field = fields[index];
        const auto [end, error] = std::from_chars(field.data(), field.data() + field.size(), numbers[index - 1]);
        if (error != std::errc{} || end != field.data() + field.size()) return std::nullopt;
    }
    if (header.type == MessageType::MirrorState) {
        if (numbers[0] > static_cast<std::uint32_t>(MirrorSenderState::Reconnecting)) return std::nullopt;
        header.reserved = numbers[0];
    } else {
        if (!std::ranges::all_of(numbers, [](auto value) { return value > 0 && value <= 16384; }))
            return std::nullopt;
        header.stride[0] = numbers[0]; header.stride[1] = numbers[1];
        header.width = numbers[2]; header.height = numbers[3];
    }
    return header;
}

float airplay_decibels_to_linear_gain(float decibels) noexcept {
    // The bundled AirPlay SDK reports RAOP volume in dB: 0 is full scale and
    // -144 is mute. iPhone/iPad use -30..0 dB as the volume slider range,
    // while the IPC contract and WASAPI renderer use a 0..1 slider value.
    if (!std::isfinite(decibels) || decibels <= -30.0F) return 0.0F;
    return std::clamp((decibels + 30.0F) / 30.0F, 0.0F, 1.0F);
}



class IpcWriter {
public:
    explicit IpcWriter(HANDLE pipe) : pipe_(pipe), worker_([this] { run(); }) {}
    ~IpcWriter() { shutdown(); }
    IpcWriter(const IpcWriter&) = delete;
    IpcWriter& operator=(const IpcWriter&) = delete;

    bool send(iPhoneMirror::wireless::MessageHeader header,
        std::span<const std::uint8_t> payload = {}) noexcept {
        if (payload.size() > iPhoneMirror::wireless::MaxPayloadBytes) {
            rejected_payloads_.fetch_add(1, std::memory_order_relaxed);
            return false;
        }
        try {
            header.payload_size = static_cast<std::uint32_t>(payload.size());
            const auto message_bytes = sizeof(header) + payload.size();
            if (message_bytes > MaxQueuedBytes) {
                rejected_capacity_.fetch_add(1, std::memory_order_relaxed);
                return false;
            }

            std::unique_lock lock(mutex_);
            if (closing_) {
                rejected_closing_.fetch_add(1, std::memory_order_relaxed);
                return false;
            }

            if (header.type == iPhoneMirror::wireless::MessageType::Video) {
                // Keep one latest pending frame per device, including while
                // another frame is inside WriteFile. Equal dimensions do not
                // imply equal pixels; a static AirPlay screen may never send
                // another frame after its final update.
                for (auto position = queue_.begin(); position != queue_.end();) {
                    if (position->header.type == iPhoneMirror::wireless::MessageType::Video &&
                        std::strncmp(position->header.device_id, header.device_id,
                            iPhoneMirror::wireless::DeviceIdBytes) == 0) {
                        buffered_bytes_ -= position->size();
                        --buffered_messages_;
                        replaced_video_frames_.fetch_add(1, std::memory_order_relaxed);
                        position = queue_.erase(position);
                    }
                    else ++position;
                }
            }

            while (buffered_messages_ >= MaxQueuedMessages ||
                buffered_bytes_ + message_bytes > MaxQueuedBytes) {
                auto expendable = std::ranges::find_if(queue_, [](const QueuedMessage& queued) {
                    return queued.header.type == iPhoneMirror::wireless::MessageType::Audio;
                });
                if (expendable == queue_.end())
                    expendable = std::ranges::find_if(queue_, [](const QueuedMessage& queued) {
                        return is_media(queued.header.type);
                    });
                if (expendable == queue_.end())
                    expendable = std::ranges::find_if(queue_, [](const QueuedMessage& queued) {
                        return queued.header.type == iPhoneMirror::wireless::MessageType::Log;
                    });
                if (expendable == queue_.end()) {
                    rejected_capacity_.fetch_add(1, std::memory_order_relaxed);
                    return false;
                }
                switch (expendable->header.type) {
                case iPhoneMirror::wireless::MessageType::Audio:
                    dropped_audio_.fetch_add(1, std::memory_order_relaxed);
                    break;
                case iPhoneMirror::wireless::MessageType::Video:
                    dropped_video_.fetch_add(1, std::memory_order_relaxed);
                    break;
                case iPhoneMirror::wireless::MessageType::Log:
                    dropped_logs_.fetch_add(1, std::memory_order_relaxed);
                    break;
                default:
                    dropped_other_.fetch_add(1, std::memory_order_relaxed);
                    break;
                }
                buffered_bytes_ -= expendable->size();
                --buffered_messages_;
                queue_.erase(expendable);
            }

            // Copy only after capacity has been reserved. This keeps both the
            // queued and currently-writing media inside one hard memory bound,
            // even when several SDK callback threads publish concurrently.
            QueuedMessage message{.header = header};
            message.payload.assign(payload.begin(), payload.end());
            message.header.sequence = ++sequence_;
            queue_.push_back(std::move(message));
            buffered_bytes_ += message_bytes;
            ++buffered_messages_;
            lock.unlock();
            condition_.notify_one();
            enqueued_messages_.fetch_add(1, std::memory_order_relaxed);
            return true;
        } catch (...) {
            allocation_failures_.fetch_add(1, std::memory_order_relaxed);
            return false;
        }
    }

    bool send_text(iPhoneMirror::wireless::MessageType type,
        std::string_view text) noexcept {
        iPhoneMirror::wireless::MessageHeader header;
        header.type = type;
        return send(header, std::span(
            reinterpret_cast<const std::uint8_t*>(text.data()), text.size()));
    }

    bool send_text(iPhoneMirror::wireless::MessageType type, const char* text) noexcept {
        return send_text(type, text ? std::string_view(text) : std::string_view{});
    }

    bool send_device(iPhoneMirror::wireless::MessageHeader header,
        const char* remote_name, const char* remote_device_id,
        std::span<const std::uint8_t> payload = {}) noexcept {
        copy_text(header.device_id, remote_device_id);
        copy_text(header.device_name, remote_name);
        return send(header, payload);
    }

    bool send_device_info(const DeviceMetadata& metadata) noexcept {
        iPhoneMirror::wireless::MessageHeader header;
        header.type = iPhoneMirror::wireless::MessageType::DeviceInfo;
        copy_text(header.device_id, metadata.device_id.c_str());
        copy_text(header.product_type, metadata.product_type.c_str());
        copy_text(header.os_version, metadata.os_version.c_str());
        return send(header);
    }

    [[nodiscard]] std::string summary() const {
        std::scoped_lock lock(mutex_);
        return std::format(
            "ipc_summary enqueued={} written={} queued={} queued_bytes={} "
            "written_bytes={} "
            "replaced_video={} dropped_audio={} dropped_video={} dropped_log={} "
            "dropped_other={} rejected_payload={} rejected_capacity={} "
            "rejected_closing={} allocation_failures={} write_failures={} "
            "last_write_error={} write_dropped_messages={}",
            enqueued_messages_.load(std::memory_order_relaxed),
            written_messages_.load(std::memory_order_relaxed), buffered_messages_,
            buffered_bytes_, written_bytes_.load(std::memory_order_relaxed),
            replaced_video_frames_.load(std::memory_order_relaxed),
            dropped_audio_.load(std::memory_order_relaxed),
            dropped_video_.load(std::memory_order_relaxed),
            dropped_logs_.load(std::memory_order_relaxed),
            dropped_other_.load(std::memory_order_relaxed),
            rejected_payloads_.load(std::memory_order_relaxed),
            rejected_capacity_.load(std::memory_order_relaxed),
            rejected_closing_.load(std::memory_order_relaxed),
            allocation_failures_.load(std::memory_order_relaxed),
            write_failures_.load(std::memory_order_relaxed),
            last_write_error_.load(std::memory_order_relaxed),
            write_dropped_messages_.load(std::memory_order_relaxed));
    }

    std::uint64_t writtenCount() const noexcept {
        return written_messages_.load(std::memory_order_relaxed);
    }

    void shutdown() noexcept {
        std::thread worker;
        {
            std::scoped_lock lock(mutex_);
            closing_ = true;
            worker = std::move(worker_);
        }
        condition_.notify_all();
        if (worker.joinable()) worker.join();
    }

private:
    struct QueuedMessage {
        iPhoneMirror::wireless::MessageHeader header;
        std::vector<std::uint8_t> payload;

        [[nodiscard]] std::size_t size() const noexcept {
            return sizeof(header) + payload.size();
        }
    };

    static constexpr std::size_t MaxQueuedMessages = 96;
    static constexpr std::size_t MaxQueuedBytes =
        iPhoneMirror::wireless::MaxPayloadBytes + 8U * 1024U * 1024U;

    static bool is_media(iPhoneMirror::wireless::MessageType type) noexcept {
        return type == iPhoneMirror::wireless::MessageType::Video ||
            type == iPhoneMirror::wireless::MessageType::Audio;
    }

    template <std::size_t Size>
    static void copy_text(char (&destination)[Size], const char* source) noexcept {
        if (!source) return;
        // SDK callback strings are expected to be NUL terminated, but bound
        // the probe so a malformed callback cannot scan arbitrary memory.
        const auto length = strnlen_s(source, Size - 1);
        std::memcpy(destination, source, length);
        destination[length] = '\0';
    }

    void run() noexcept {
        while (true) {
            QueuedMessage message;
            {
                std::unique_lock lock(mutex_);
                condition_.wait(lock, [this] { return closing_ || !queue_.empty(); });
                if (queue_.empty()) {
                    if (closing_) return;
                    continue;
                }
                message = std::move(queue_.front());
                queue_.pop_front();
            }

            // A large original-quality frame may still be in the writer's
            // local buffer when iOS rotates. If a newer frame for the same
            // device is already queued, discard this stale frame before
            // entering WriteFile so rotation is not hidden behind an old
            // multi-megabyte payload.
            if (message.header.type == iPhoneMirror::wireless::MessageType::Video) {
                std::scoped_lock lock(mutex_);
                const auto newer = std::ranges::any_of(queue_,
                    [&message](const QueuedMessage& queued) {
                        return queued.header.type ==
                                iPhoneMirror::wireless::MessageType::Video &&
                            std::strncmp(queued.header.device_id,
                                message.header.device_id,
                                iPhoneMirror::wireless::DeviceIdBytes) == 0 &&
                            queued.header.sequence > message.header.sequence;
                    });
                if (newer) {
                    buffered_bytes_ -= message.size();
                    --buffered_messages_;
                    dropped_video_.fetch_add(1, std::memory_order_relaxed);
                    continue;
                }
            }

            DWORD write_error = ERROR_SUCCESS;
            const auto written = write_all(pipe_, &message.header, sizeof(message.header),
                &write_error) &&
                (message.payload.empty() ||
                    write_all(pipe_, message.payload.data(), message.payload.size(),
                        &write_error));
            std::scoped_lock lock(mutex_);
            buffered_bytes_ -= message.size();
            --buffered_messages_;
            if (!written) {
                write_failures_.fetch_add(1, std::memory_order_relaxed);
                last_write_error_.store(write_error, std::memory_order_relaxed);
                write_dropped_messages_.fetch_add(
                    static_cast<std::uint64_t>(buffered_messages_),
                    std::memory_order_relaxed);
                closing_ = true;
                queue_.clear();
                buffered_bytes_ = 0;
                buffered_messages_ = 0;
                return;
            }
            written_messages_.fetch_add(1, std::memory_order_relaxed);
            written_bytes_.fetch_add(static_cast<std::uint64_t>(message.size()),
                std::memory_order_relaxed);
        }
    }

    HANDLE pipe_{};
    mutable std::mutex mutex_;
    std::condition_variable condition_;
    std::deque<QueuedMessage> queue_;
    std::size_t buffered_bytes_{};
    std::size_t buffered_messages_{};
    std::uint64_t sequence_{};
    bool closing_{};
    std::thread worker_;
    std::atomic_uint64_t enqueued_messages_{};
    std::atomic_uint64_t written_messages_{};
    std::atomic_uint64_t written_bytes_{};
    std::atomic_uint64_t replaced_video_frames_{};
    std::atomic_uint64_t dropped_audio_{};
    std::atomic_uint64_t dropped_video_{};
    std::atomic_uint64_t dropped_logs_{};
    std::atomic_uint64_t dropped_other_{};
    std::atomic_uint64_t rejected_payloads_{};
    std::atomic_uint64_t rejected_capacity_{};
    std::atomic_uint64_t rejected_closing_{};
    std::atomic_uint64_t allocation_failures_{};
    std::atomic_uint64_t write_failures_{};
    std::atomic_uint32_t last_write_error_{};
    std::atomic_uint64_t write_dropped_messages_{};
};

class AirPlayCallback final : public IAirServerCallback {
public:
    explicit AirPlayCallback(IpcWriter& writer, SendMusicEventCommand send_music_event) :
        writer_(writer), send_music_event_(send_music_event), music_remote_(
        [this](std::uint64_t generation, bool available) {
            std::scoped_lock lock(music_mutex_);
            for (auto& [key, state] : music_sessions_)
                if (state.generation == generation) {
                    state.dacp_ready = available;
                    sendMusicControl(state);
                    return;
                }
        }) {}

    static void musicEvent(void* cls, const void* key, int event, const char* device,
        const char* name, const unsigned char* peer, int peer_length, const char* dacp,
        const char* active_remote, const void* data, int length) noexcept {
        try {
            if (!key || !device || !*device || length < 0 || (length && !data)) return;
            static_cast<AirPlayCallback*>(cls)->onMusic(key, event, device, name, peer,
                peer_length, dacp, active_remote, {static_cast<const std::uint8_t*>(data),
                    static_cast<std::size_t>(length)});
        } catch (...) {
            // An unavailable UI update must not interrupt the RTSP/audio stream.
        }
    }

    void controlMusic(const iPhoneMirror::wireless::MessageHeader& header) {
        const auto length = strnlen_s(header.device_id, sizeof(header.device_id));
        if (!length || length == sizeof(header.device_id) || !header.media_command_id ||
            header.reserved < 1 || header.reserved > 5) return;
        std::scoped_lock lock(music_mutex_);
        for (const auto& [key, state] : music_sessions_) {
            if (state.device == std::string_view(header.device_id, length) &&
                state.generation == header.media_command_id) {
                // Prefer the session-bound DACP service when advertised. Only
                // fall back before enqueue, never after a possible delivery.
                const bool dacp = state.dacp_ready &&
                    music_remote_.enqueue(state.generation, header.reserved);
                const bool queued = dacp || (state.event_ready && send_music_event_ &&
                    send_music_event_(key, header.reserved));
                diagnosticf("music command={} route={} queued={}",
                    header.reserved, dacp ? "dacp" : "event", queued);
                return;
            }
        }
    }

    void refreshIdleMusic() {
        // The desktop Core uses a synchronous duplex pipe. An outstanding read
        // stalls its command writer until a host message arrives. While PCM is
        // idle, repeat the current control flags without changing playback.
        std::scoped_lock lock(music_mutex_);
        for (const auto& [key, state] : music_sessions_)
            if (state.event_ready || state.dacp_ready) sendMusicControl(state);
    }

    int take_audio_discovery_request() noexcept {
        return audio_discovery_request_.exchange(0);
    }

    void connected(const char* remote_name, const char* remote_device_id) override {
        iPhoneMirror::wireless::MessageHeader header;
        header.type = iPhoneMirror::wireless::MessageType::Connected;
        const auto sent = writer_.send_device(header, remote_name, remote_device_id);
        connected_callbacks_.fetch_add(1, std::memory_order_relaxed);
        diagnostic(std::format("callback connected remote_fp={} device_fp={} sent={}",
            anonymous_label(safe_text(remote_name)),
            anonymous_label(safe_text(remote_device_id)), sent));
    }

    void disconnected(const char* remote_name, const char* remote_device_id) override {
        iPhoneMirror::wireless::MessageHeader header;
        header.type = iPhoneMirror::wireless::MessageType::Disconnected;
        const auto sent = writer_.send_device(header, remote_name, remote_device_id);
        disconnected_callbacks_.fetch_add(1, std::memory_order_relaxed);
        diagnostic(std::format("callback disconnected remote_fp={} device_fp={} sent={}",
            anonymous_label(safe_text(remote_name)),
            anonymous_label(safe_text(remote_device_id)), sent));
    }

    void outputAudio(SFgAudioFrame* data, const char* remote_name,
        const char* remote_device_id) override {
        const auto callback_index = audio_callbacks_.fetch_add(1,
            std::memory_order_relaxed) + 1;
        if (!data) {
            rejected_audio_.fetch_add(1, std::memory_order_relaxed);
            diagnostic("audio callback rejected: null frame");
            return;
        }
        if (!data->data || data->dataLen == 0 || data->dataLen >
            iPhoneMirror::wireless::MaxPayloadBytes) {
            rejected_audio_.fetch_add(1, std::memory_order_relaxed);
            diagnostic(std::format(
                "audio callback rejected index={} bytes={} rate={} channels={} bits={}",
                callback_index, data->dataLen, data->sampleRate, data->channels,
                data->bitsPerSample));
            return;
        }
        iPhoneMirror::wireless::MessageHeader header;
        header.type = iPhoneMirror::wireless::MessageType::Audio;
        header.sample_rate = data->sampleRate;
        header.channels = data->channels;
        header.bits_per_sample = data->bitsPerSample;
        const auto sent = writer_.send_device(header, remote_name, remote_device_id,
            std::span(data->data, data->dataLen));
        if (!sent) send_failures_.fetch_add(1, std::memory_order_relaxed);
        if (callback_index == 1 || callback_index % 500 == 0) {
            diagnostic(std::format(
                "audio callback index={} bytes={} rate={} channels={} bits={} sent={}",
                callback_index, data->dataLen, data->sampleRate, data->channels,
                data->bitsPerSample, sent));
        }
    }

    void outputVideo(SFgVideoFrame* data, const char* remote_name,
        const char* remote_device_id) override {
        const auto callback_index = video_callbacks_.fetch_add(1,
            std::memory_order_relaxed) + 1;
        if (!data) {
            rejected_video_.fetch_add(1, std::memory_order_relaxed);
            diagnostic("video callback rejected: null frame");
            return;
        }
        if (!data->data || data->width == 0 || data->height == 0 ||
            data->width > 8192 || data->height > 8192 || data->dataTotalLen == 0 ||
            data->dataTotalLen > iPhoneMirror::wireless::MaxPayloadBytes) {
            rejected_video_.fetch_add(1, std::memory_order_relaxed);
            diagnostic(std::format(
                "video callback rejected index={} size={}x{} bytes={} data={}",
                callback_index, data->width, data->height, data->dataTotalLen,
                data->data != nullptr));
            return;
        }
        const auto plane_total = static_cast<std::uint64_t>(data->dataLen[0]) +
            data->dataLen[1] + data->dataLen[2];
        if (plane_total > data->dataTotalLen || data->pitch[0] < data->width) {
            rejected_video_.fetch_add(1, std::memory_order_relaxed);
            diagnostic(std::format(
                "video callback rejected index={} size={}x{} pitches={}/{}/{} "
                "planes={}/{}/{} total={}", callback_index, data->width, data->height,
                data->pitch[0], data->pitch[1], data->pitch[2], data->dataLen[0],
                data->dataLen[1], data->dataLen[2], data->dataTotalLen));
            return;
        }

        iPhoneMirror::wireless::MessageHeader header;
        header.type = iPhoneMirror::wireless::MessageType::Video;
        header.width = data->width;
        header.height = data->height;
        for (int index = 0; index < 3; ++index) {
            header.stride[index] = data->pitch[index];
            header.plane_size[index] = data->dataLen[index];
        }
        const auto sent = writer_.send_device(header, remote_name, remote_device_id,
            std::span(data->data, data->dataTotalLen));
        if (!sent) send_failures_.fetch_add(1, std::memory_order_relaxed);
        if (callback_index == 1 || callback_index % 300 == 0) {
            diagnostic(std::format(
                "video callback index={} size={}x{} pitches={}/{}/{} "
                "planes={}/{}/{} total={} sent={}", callback_index, data->width,
                data->height, data->pitch[0], data->pitch[1], data->pitch[2],
                data->dataLen[0], data->dataLen[1], data->dataLen[2],
                data->dataTotalLen, sent));
        }
    }

    void videoPlay(char* url, double volume, double start_position) override {
        // Keep URL inspection bounded. A malformed SDK pointer or an
        // unterminated URL must be rejected rather than read without limit.
        std::string_view location = url
            ? safe_text(url, 16U * 1024U + 1U) : std::string_view{};
        if (location == "iphonemirror://pause") {
            diagnostic("media control request action=pause source=airplay_url");
            mediaPause();
            return;
        }
        if (location == "iphonemirror://resume") {
            diagnostic("media control request action=resume source=airplay_url");
            mediaResume();
            return;
        }
        if (location == "iphonemirror://seek") {
            diagnostic(std::format(
                "media control request action=seek source=airplay_url position={:.3f}",
                start_position));
            mediaSeek(start_position);
            return;
        }
        if (sendMediaPlay(location, volume, start_position, std::nullopt)) return;

        sendMediaStop(location.size());
    }

    void playDlnaMedia(std::string_view url, double duration, double volume,
        double start_position, bool muted, std::uint64_t generation) {
        if (!sendMediaPlay(url, volume, start_position, muted, duration, generation))
            diagnostic("dlna media play rejected: URL is not HTTP(S)");
    }

    void stopDlnaMedia(std::uint64_t generation) {
        sendMediaStop(0, generation);
    }

    void mediaPause(std::uint64_t dlna_generation = 0) noexcept {
        send_media_control(iPhoneMirror::wireless::MessageType::MediaPause, 0,
            dlna_generation);
    }

    void mediaResume(std::uint64_t dlna_generation = 0) noexcept {
        send_media_control(iPhoneMirror::wireless::MessageType::MediaResume, 0,
            dlna_generation);
    }

    void mediaSeek(double position, std::uint64_t dlna_generation = 0) noexcept {
        if (!std::isfinite(position) || position < 0) {
            diagnostic("media seek rejected: position is not finite or is negative");
            return;
        }
        send_media_control(iPhoneMirror::wireless::MessageType::MediaSeek,
            position, dlna_generation);
    }

    void videoGetPlayInfo(double* duration, double* position, double* rate) override {
        std::scoped_lock lock(playback_mutex_);
        auto current_position = playback_.position;
        if (playback_.rate != 0) {
            current_position += std::chrono::duration<double>(
                std::chrono::steady_clock::now() - playback_.updated_at).count() *
                playback_.rate;
        }
        if (playback_.duration > 0)
            current_position = std::clamp(current_position, 0.0, playback_.duration);
        if (duration) *duration = playback_.duration;
        if (position) *position = current_position;
        if (rate) *rate = playback_.rate;
    }

    int videoGetPlayState(unsigned long long* command) noexcept {
        std::scoped_lock lock(playback_mutex_);
        if (command) *command = playback_.item_id;
        return static_cast<int>(playback_.state);
    }

    template <typename CommitTransport>
    std::uint64_t updatePlayback(const iPhoneMirror::wireless::MessageHeader& header,
        CommitTransport&& commit_transport) noexcept {
        if (header.type != iPhoneMirror::wireless::MessageType::PlaybackState) return 0;
        std::scoped_lock lock(playback_mutex_);
        if (header.media_command_id != playback_.command_id || playback_.stopped) {
            const auto ignored = ignored_playback_updates_.fetch_add(
                1, std::memory_order_relaxed) + 1;
            if (ignored == 1 || ignored % 100 == 0) {
                diagnosticf(
                    "playback update ignored command={} expected={} stopped={} index={}",
                    header.media_command_id, playback_.command_id, playback_.stopped,
                    ignored);
            }
            return 0;
        }
        const auto previous_state = playback_.state;
        playback_.duration = std::max(0.0, header.media_duration);
        playback_.position = std::max(0.0, header.media_position);
        playback_.rate = header.media_rate;
        playback_.state = static_cast<iPhoneMirror::wireless::MediaPlaybackState>(
            header.reserved);
        playback_.updated_at = std::chrono::steady_clock::now();
        // The commit only changes in-memory transport state. Publishing its
        // GENA notification happens after this command lock is released.
        return playback_.dlna_generation && commit_transport(
            playback_.dlna_generation, previous_state, playback_.state)
            ? playback_.dlna_generation : 0;
    }

    std::uint64_t updatePlayback(const iPhoneMirror::wireless::MessageHeader& header) noexcept {
        return updatePlayback(header, [](std::uint64_t,
            iPhoneMirror::wireless::MediaPlaybackState previous,
            iPhoneMirror::wireless::MediaPlaybackState current) {
            const auto terminal = [](auto state) {
                return state == iPhoneMirror::wireless::MediaPlaybackState::Completed ||
                    state == iPhoneMirror::wireless::MediaPlaybackState::Failed;
            };
            return !terminal(previous) && terminal(current);
        });
    }

    template <typename CommitTransport>
    bool stopPlaybackFromController(std::uint64_t command_id,
        CommitTransport&& commit_transport) noexcept {
        {
            std::scoped_lock lock(playback_mutex_);
            if (command_id == 0 || command_id != playback_.command_id) {
                diagnosticf("media stop request rejected command={} expected={}",
                    command_id, playback_.command_id);
                return false;
            }
            if (playback_.rate != 0) {
                playback_.position += std::chrono::duration<double>(
                    std::chrono::steady_clock::now() - playback_.updated_at).count() *
                    playback_.rate;
                if (playback_.duration > 0)
                    playback_.position = std::clamp(
                        playback_.position, 0.0, playback_.duration);
            }
            playback_.rate = 0;
            playback_.stopped = true;
            playback_.state = iPhoneMirror::wireless::MediaPlaybackState::Stopped;
            playback_.updated_at = std::chrono::steady_clock::now();
            if (playback_.dlna_generation)
                commit_transport(playback_.dlna_generation);
        }
        diagnosticf("media stop requested by controller command={}", command_id);
        return true;
    }

    bool stopPlaybackFromController(std::uint64_t command_id) noexcept {
        return stopPlaybackFromController(command_id, [](std::uint64_t) {});
    }

    void setVolume(float volume, const char* remote_name,
        const char* remote_device_id) override {
        const auto valid = std::isfinite(volume);
        const auto normalized = valid
            ? airplay_decibels_to_linear_gain(volume) : 0.0F;
        iPhoneMirror::wireless::MessageHeader header;
        header.type = iPhoneMirror::wireless::MessageType::MediaVolume;
        header.reserved = static_cast<std::uint32_t>(
            iPhoneMirror::wireless::MediaVolumeTarget::MirroredStream);
        header.media_volume = normalized;
        header.media_command_id = mirror_volume_command_id_.fetch_add(
            1, std::memory_order_relaxed) + 1;
        const auto has_device = remote_device_id != nullptr &&
            strnlen_s(remote_device_id,
                iPhoneMirror::wireless::DeviceIdBytes) != 0;
        bool sent{};
        if (valid && has_device)
            sent = writer_.send_device(header, remote_name, remote_device_id);
        if (valid && has_device && !sent)
            media_send_failures_.fetch_add(1, std::memory_order_relaxed);
        diagnostic(std::format(
            "callback volume remote_fp={} device_fp={} db={:.3f} gain={:.3f} "
            "valid={} has_device={} sent={}",
            anonymous_label(safe_text(remote_name)),
            anonymous_label(safe_text(remote_device_id)),
            volume, normalized, valid, has_device, sent));
    }

    void mediaVolume(double volume,
        std::optional<bool> muted = std::nullopt) noexcept {
        if (!std::isfinite(volume)) {
            diagnostic("media volume rejected: value is not finite");
            return;
        }
        iPhoneMirror::wireless::MessageHeader header;
        header.type = iPhoneMirror::wireless::MessageType::MediaVolume;
        header.reserved = static_cast<std::uint32_t>(
            iPhoneMirror::wireless::MediaVolumeTarget::MediaCast);
        if (muted.has_value()) {
            header.reserved |= iPhoneMirror::wireless::MediaVolumeMuteSpecified;
            if (*muted)
                header.reserved |= iPhoneMirror::wireless::MediaVolumeMuted;
        }
        header.media_volume = std::clamp(volume, 0.0, 1.0);
        bool sent{};
        {
            std::scoped_lock lock(playback_mutex_);
            header.media_command_id = media_command_id_ + 1;
            auto next_playback = playback_;
            if (next_playback.rate != 0) {
                next_playback.position += std::chrono::duration<double>(
                    std::chrono::steady_clock::now() - next_playback.updated_at).count() *
                    next_playback.rate;
                if (next_playback.duration > 0)
                    next_playback.position = std::clamp(
                        next_playback.position, 0.0, next_playback.duration);
            }
            next_playback.command_id = header.media_command_id;
            next_playback.updated_at = std::chrono::steady_clock::now();
            sent = writer_.send(header);
            if (sent) {
                media_command_id_ = header.media_command_id;
                playback_ = next_playback;
            }
        }
        if (!sent) media_send_failures_.fetch_add(1, std::memory_order_relaxed);
        diagnosticf(
            "media volume command={} value={:.3f} mute_specified={} muted={} sent={}",
            header.media_command_id, header.media_volume, muted.has_value(),
            muted.value_or(false), sent);
    }

    void log(int level, const char* message) override {
        const auto text = safe_text(message);
        // Classify protocol milestones without copying sender-controlled URLs,
        // addresses, names or credentials into diagnostics. Keep these after
        // the generic handshake log budget is exhausted as well.
        constexpr std::pair<std::string_view, std::string_view> milestones[] = {
            {"SETUP 1", "setup_keys"},
            {"SETUP 2 (mirror", "setup_mirror"},
            {"SETUP 3 (audio", "setup_audio"},
            {"teardown raop", "teardown_audio"},
            {"teardown mirror", "teardown_mirror"},
            {"teardown client", "teardown_client"},
            {"Mirror TCP read timed out", "mirror_read_timeout"},
            {"Mirror TCP keepalive configured", "mirror_keepalive_configured"},
            {"Mirror TCP keepalive fallback", "mirror_keepalive_fallback"},
            {"Mirror TCP select failed", "mirror_select_failed"},
            {"Mirror TCP socket closed", "mirror_peer_closed"},
            {"Mirror TCP receive failed", "mirror_receive_failed"},
            {"TCP socket closed", "mirror_peer_closed"},
            {"Error in recv", "mirror_receive_failed"},
            {"Invalid mirror payload size", "mirror_invalid_payload"},
            {"Connection closed for socket", "control_peer_closed"},
            {"Error receiving data on socket", "control_receive_failed"},
            {"RAOP not initialized at SETUP", "setup_missing_session"},
            {"Stopping raop rtp mirror", "mirror_stopping"},
            {"Exiting exception thread", "transport_exception"},
            {"mWidthSource =", "mirror_codec_configuration"},
            {"lengthofSPS =", "mirror_sps"},
            {"lengthofPPS =", "mirror_pps"}
        };
        for (const auto& [prefix, event] : milestones) {
            if (text.starts_with(prefix)) {
                diagnostic(std::format("protocol_event={} level={}", event, level));
                return;
            }
        }
        constexpr std::string_view video_diagnostic_prefix = "IPHONE_MIRROR_VIDEO_DIAG ";
        if (text.starts_with(video_diagnostic_prefix)) {
            auto fields = text.substr(video_diagnostic_prefix.size());
            std::array<int, 7> numbers{};
            bool valid = true;
            for (auto& number : numbers) {
                const auto separator = fields.find(' ');
                const auto field = fields.substr(0, separator);
                const auto [end, error] = std::from_chars(field.data(), field.data() + field.size(), number);
                if (error != std::errc{} || end != field.data() + field.size()) { valid = false; break; }
                if (separator == std::string_view::npos) fields = {};
                else fields.remove_prefix(separator + 1);
            }
            if (valid && fields.empty()) {
                if (numbers[0] == 40 && numbers[1] == 3) {
                    if (numbers[2] == 3 && numbers[3] == 1 && numbers[4] == 1)
                        audio_discovery_request_.store(1);
                    else if (numbers[2] == 4)
                        audio_discovery_request_.store(-1);
                }
                diagnostic(std::format("video_diag event={} values={},{},{},{},{},{}",
                    numbers[0], numbers[1], numbers[2], numbers[3], numbers[4], numbers[5], numbers[6]));
                if (numbers[0] == 34) {
                    diagnostic(std::format("video_cadence decoded_callbacks={} {}",
                        video_callbacks_.load(std::memory_order_relaxed), writer_.summary()));
                }
                return;
            }
        }
        if (const auto event = parse_mirror_event(text)) {
            if (!writer_.send(*event)) send_failures_.fetch_add(1, std::memory_order_relaxed);
            return;
        }
        if (const auto metadata = parse_device_metadata(text)) {
            const auto sent = writer_.send_device_info(*metadata);
            diagnostic(std::format("device metadata device_fp={} model={} os={} sent={}",
                anonymous_label(metadata->device_id), metadata->product_type,
                metadata->os_version,
                sent));
            if (!sent) send_failures_.fetch_add(1, std::memory_order_relaxed);
            return;
        }
        const auto log_index = log_callbacks_.fetch_add(1, std::memory_order_relaxed) + 1;
        // AirPlayServer uses syslog levels (INFO=6, DEBUG=7). Keep the opening
        // handshake in full, then retain errors only so a long stream cannot
        // flood the media pipe or the application log.
        if (log_index <= 512 || level <= 4) {
            diagnostic(std::format("airplay level={} message_bytes={} message_fp={}",
                level, text.size(), anonymous_label(text)));
        } else {
            suppressed_log_callbacks_.fetch_add(1, std::memory_order_relaxed);
        }
    }

private:
    struct PlaybackState {
        std::uint64_t command_id{};
        std::uint64_t item_id{};
        std::uint64_t dlna_generation{};
        double duration{};
        double position{};
        double rate{};
        iPhoneMirror::wireless::MediaPlaybackState state{};
        bool stopped{};
        std::chrono::steady_clock::time_point updated_at{std::chrono::steady_clock::now()};
    };

    void sendMediaStop(std::size_t url_bytes,
        std::uint64_t dlna_generation = 0) {
        iPhoneMirror::wireless::MessageHeader header;
        header.type = iPhoneMirror::wireless::MessageType::MediaStop;
        bool sent{};
        {
            std::scoped_lock lock(playback_mutex_);
            if (dlna_generation && (!playback_.dlna_generation ||
                dlna_generation < playback_.dlna_generation)) return;
            header.media_command_id = media_command_id_ + 1;
            const PlaybackState next_playback{
                .command_id = header.media_command_id,
                .item_id = playback_.item_id,
                .dlna_generation = dlna_generation,
                .state = iPhoneMirror::wireless::MediaPlaybackState::Stopped,
            };
            sent = writer_.send(header);
            if (sent) {
                media_command_id_ = header.media_command_id;
                playback_ = next_playback;
            }
        }
        if (!sent) media_send_failures_.fetch_add(1, std::memory_order_relaxed);
        diagnostic(std::format("media stop command={} reason=invalid_or_unsupported_url "
            "url_bytes={} sent={}", header.media_command_id, url_bytes, sent));
    }

    bool sendMediaPlay(std::string_view location, double volume,
        double start_position, std::optional<bool> muted,
        double duration = 0, std::uint64_t dlna_generation = 0) {
        if (!iPhoneMirror::wireless::is_valid_http_url(location)) return false;

        iPhoneMirror::wireless::MessageHeader header;
        header.type = iPhoneMirror::wireless::MessageType::MediaPlay;
        header.media_position = std::isfinite(start_position)
            ? std::max(0.0, start_position) : 0.0;
        header.media_duration = std::isfinite(duration) && duration > 0
            ? duration : 0.0;
        header.media_volume = std::isfinite(volume)
            ? std::clamp(volume, 0.0, 1.0) : 1.0;
        if (muted.has_value()) {
            header.reserved = iPhoneMirror::wireless::MediaVolumeMuteSpecified;
            if (*muted)
                header.reserved |= iPhoneMirror::wireless::MediaVolumeMuted;
        }
        bool sent{};
        {
            std::scoped_lock lock(playback_mutex_);
            header.media_command_id = media_command_id_ + 1;
            const PlaybackState next_playback{
                .command_id = header.media_command_id,
                .item_id = header.media_command_id,
                .dlna_generation = dlna_generation,
                .position = header.media_position,
                .state = iPhoneMirror::wireless::MediaPlaybackState::Loading,
                .updated_at = std::chrono::steady_clock::now(),
            };
            sent = writer_.send(header, std::span(
                reinterpret_cast<const std::uint8_t*>(location.data()),
                location.size()));
            if (sent) {
                media_command_id_ = header.media_command_id;
                playback_ = next_playback;
            }
        }
        if (!sent) media_send_failures_.fetch_add(1, std::memory_order_relaxed);
        diagnosticf(
            "media play command={} start={:.3f} volume={:.3f} mute_specified={} "
            "muted={} url_bytes={} sent={}", header.media_command_id,
            header.media_position, header.media_volume, muted.has_value(),
            muted.value_or(false), location.size(), sent);
        return true;
    }

    static std::string_view safe_text(const char* value,
        std::size_t maximum = 64U * 1024U) noexcept {
        return value ? std::string_view(value, strnlen_s(value, maximum))
                     : std::string_view("<null>");
    }

    template <typename... Args>
    void diagnosticf(std::format_string<Args...> pattern, Args&&... args) noexcept {
        try {
            const auto message = std::format(pattern, std::forward<Args>(args)...);
            diagnostic(message);
        } catch (...) {
            // Diagnostics must never terminate an SDK callback on allocation
            // or formatting failure.
        }
    }

    void diagnostic(std::string_view message) noexcept {
        writer_.send_text(iPhoneMirror::wireless::MessageType::Log, message);
    }

    void send_media_control(iPhoneMirror::wireless::MessageType type,
        double position, std::uint64_t dlna_generation = 0) noexcept {
        if (!std::isfinite(position) || position < 0) {
            diagnostic("media control rejected: invalid position");
            return;
        }
        iPhoneMirror::wireless::MessageHeader header;
        header.type = type;
        bool sent{};
        {
            std::scoped_lock lock(playback_mutex_);
            header.media_command_id = media_command_id_ + 1;
            auto next_playback = playback_;
            // A delayed DLNA control cannot take back an item that a new Play
            // or an AirPlay sender has already replaced.
            if (dlna_generation && (!next_playback.dlna_generation ||
                dlna_generation < next_playback.dlna_generation)) return;
            if (dlna_generation) next_playback.dlna_generation = dlna_generation;
            if (type == iPhoneMirror::wireless::MessageType::MediaSeek) {
                next_playback.position = position;
                if (next_playback.state != iPhoneMirror::wireless::MediaPlaybackState::Paused)
                    next_playback.state = iPhoneMirror::wireless::MediaPlaybackState::Loading;
                next_playback.rate = 0;
            } else {
                auto current = next_playback.position;
                if (next_playback.rate != 0) {
                    current += std::chrono::duration<double>(
                        std::chrono::steady_clock::now() - next_playback.updated_at).count() *
                        next_playback.rate;
                }
                next_playback.position = current;
                next_playback.rate = 0;
                // A sender commonly pauses immediately after receiving ended.
                // Keep that terminal state stable so reverse polling cannot
                // observe Completed -> Paused -> Completed for the same item.
                const auto terminal = next_playback.state ==
                    iPhoneMirror::wireless::MediaPlaybackState::Completed ||
                    next_playback.state == iPhoneMirror::wireless::MediaPlaybackState::Failed;
                if (type != iPhoneMirror::wireless::MessageType::MediaPause || !terminal)
                    next_playback.state = type == iPhoneMirror::wireless::MessageType::MediaPause
                        ? iPhoneMirror::wireless::MediaPlaybackState::Paused
                        : iPhoneMirror::wireless::MediaPlaybackState::Loading;
            }
            next_playback.command_id = header.media_command_id;
            next_playback.updated_at = std::chrono::steady_clock::now();
            header.media_position = next_playback.position;
            sent = writer_.send(header);
            if (sent) {
                media_command_id_ = header.media_command_id;
                playback_ = next_playback;
            }
        }
        if (!sent) media_send_failures_.fetch_add(1, std::memory_order_relaxed);
        diagnosticf("media control type={} command={} position={:.3f} sent={}",
            static_cast<unsigned>(type), header.media_command_id,
            header.media_position, sent);
    }

public:
    [[nodiscard]] std::string summary() const {
        return std::format(
            "callback_summary connected={} disconnected={} audio={} video={} "
            "audio_rejected={} video_rejected={} send_failures={} media_send_failures={} "
            "ignored_playback_updates={} airplay_logs={} suppressed_airplay_logs={}",
            connected_callbacks_.load(std::memory_order_relaxed),
            disconnected_callbacks_.load(std::memory_order_relaxed),
            audio_callbacks_.load(std::memory_order_relaxed),
            video_callbacks_.load(std::memory_order_relaxed),
            rejected_audio_.load(std::memory_order_relaxed),
            rejected_video_.load(std::memory_order_relaxed),
            send_failures_.load(std::memory_order_relaxed),
            media_send_failures_.load(std::memory_order_relaxed),
            ignored_playback_updates_.load(std::memory_order_relaxed),
            log_callbacks_.load(std::memory_order_relaxed),
            suppressed_log_callbacks_.load(std::memory_order_relaxed));
    }

private:
    IpcWriter& writer_;
    SendMusicEventCommand send_music_event_;
    struct MusicSession {
        std::uint64_t generation;
        std::string device, name;
        std::optional<iPhoneMirror::wireless::MusicTrack> track;
        bool event_ready{}, dacp_ready{};
        std::optional<bool> paused;
        std::uint32_t track_number{};
    };
    std::mutex music_mutex_;
    std::map<const void*, MusicSession> music_sessions_;
    std::uint64_t music_generation_{GetTickCount64() << 16};
    // Destroy the worker (and finish its callbacks) before the session map and mutex.
    iPhoneMirror::wireless::MusicRemote music_remote_;

    void sendMusicControl(const MusicSession& state) {
        using namespace iPhoneMirror::wireless;
        const auto flags = (state.event_ready || state.dacp_ready ? MusicCanControl : 0U) |
            (state.paused.has_value() ? MusicPlaybackKnown : 0U) |
            (state.paused == true ? MusicPaused : 0U);
        sendMusic(state, MessageType::MusicControlAvailability, {}, flags);
    }

    void sendMusic(const MusicSession& session, iPhoneMirror::wireless::MessageType type,
        std::span<const std::uint8_t> payload = {}, std::uint32_t flags = 0,
        std::uint32_t title_size = 0, std::uint32_t artist_size = 0) {
        iPhoneMirror::wireless::MessageHeader header;
        header.type = type;
        header.media_command_id = session.generation;
        header.reserved = flags;
        header.stride[0] = title_size;
        header.stride[1] = artist_size;
        writer_.send_device(header, session.name.c_str(), session.device.c_str(), payload);
    }

    void onMusic(const void* key, int event, const char* device, const char* name,
        const unsigned char* peer, int peer_length, const char* dacp, const char* active_remote,
        std::span<const std::uint8_t> data) {
        using namespace iPhoneMirror::wireless;
        if (strnlen_s(device, DeviceIdBytes) >= DeviceIdBytes) return;
        std::scoped_lock lock(music_mutex_);
        if (event == IM_MUSIC_BEGIN) {
            for (auto it = music_sessions_.begin(); it != music_sessions_.end();) {
                if (it->first == key || it->second.device == device) {
                    music_remote_.remove(it->second.generation);
                    it = music_sessions_.erase(it);
                } else ++it;
            }
            music_sessions_.emplace(key, MusicSession{++music_generation_, device,
                std::string(safe_text(name, DeviceNameBytes - 1)), std::nullopt});
        }
        const auto it = music_sessions_.find(key);
        if (it == music_sessions_.end() || it->second.device != device) return;
        auto& session = it->second;
        switch (event) {
        case IM_MUSIC_BEGIN:
            // Establish the generation and reset stale metadata even for a sender
            // which never transmits track tags or advertises remote control.
            sendMusic(session, MessageType::MusicControlAvailability);
            // BEGIN follows a successful type-96 audio SETUP. Event socket
            // availability alone says nothing about playback.
            session.paused = false;
            sendMusicControl(session);
            [[fallthrough]];
        case IM_MUSIC_REMOTE: {
            char address[INET6_ADDRSTRLEN]{};
            const int family = peer_length == 4 ? AF_INET : peer_length == 16 ? AF_INET6 : AF_UNSPEC;
            if (peer && family != AF_UNSPEC && inet_ntop(family, peer, address, sizeof(address)) &&
                dacp && *dacp && active_remote && *active_remote)
                music_remote_.configure(session.generation, address, dacp, active_remote);
            break;
        }
        case IM_MUSIC_EVENT_READY:
        case IM_MUSIC_EVENT_CLOSED:
            // The optional remote-control channel can close while RTSP remains connected.
            if (session.event_ready != (event == IM_MUSIC_EVENT_READY)) {
                session.event_ready = event == IM_MUSIC_EVENT_READY;
                sendMusicControl(session);
            }
            break;
        case IM_MUSIC_PAUSED:
        case IM_MUSIC_PLAYING:
            if (session.paused != (event == IM_MUSIC_PAUSED)) {
                session.paused = event == IM_MUSIC_PAUSED;
                diagnosticf("music playback source=rtsp paused={}", *session.paused);
                sendMusicControl(session);
            }
            break;
        case IM_MUSIC_TAGS: {
            MusicTrack track;
            std::optional<bool> paused;
            if (data.size() > 256 * 1024 || !read_music_tags(data, 0, track, paused)) return;
            // Status can arrive alone or alongside repeated metadata. Publish it
            // only after validating the entire payload, before track deduplication.
            if (paused && session.paused != paused) {
                session.paused = paused;
                diagnosticf("music playback source=caps paused={}", *paused);
                sendMusicControl(session);
            }
            if (track.title.empty() && track.artist.empty() && track.identity.empty()) return;
            if (!session.track) session.track_number = 1;
            if (session.track) {
                const auto& previous = *session.track;
                const bool different_id = !previous.identity.empty() && !track.identity.empty() &&
                    previous.identity != track.identity;
                const bool different_title = !previous.title.empty() && !track.title.empty() &&
                    previous.title != track.title;
                const bool different_artist = !previous.artist.empty() && !track.artist.empty() &&
                    previous.artist != track.artist;
                const bool has_ids = !previous.identity.empty() && !track.identity.empty();
                if (!different_id && (has_ids || (!different_title && !different_artist))) {
                    if (track.title.empty()) track.title = previous.title;
                    if (track.artist.empty()) track.artist = previous.artist;
                    if (track.identity.empty()) track.identity = previous.identity;
                    if (track.title == previous.title && track.artist == previous.artist) {
                        session.track = std::move(track);
                        return;
                    }
                } else {
                    ++session.track_number;
                    sendMusic(session, MessageType::MusicArtwork);
                }
            }
            diagnosticf("music metadata title={} artist={} identity={}",
                !track.title.empty(), !track.artist.empty(), !track.identity.empty());
            const std::string text = track.title + track.artist;
            sendMusic(session, MessageType::MusicMetadata,
                {reinterpret_cast<const std::uint8_t*>(text.data()), text.size()}, session.track_number,
                static_cast<std::uint32_t>(track.title.size()), static_cast<std::uint32_t>(track.artist.size()));
            session.track = std::move(track);
            break;
        }
        case IM_MUSIC_ART: {
            constexpr std::uint8_t png[]{137, 80, 78, 71, 13, 10, 26, 10};
            const bool jpeg = data.size() >= 3 && data[0] == 0xff && data[1] == 0xd8 && data[2] == 0xff;
            if (data.size() <= MaxMusicArtworkBytes && (jpeg ||
                (data.size() >= sizeof(png) && std::memcmp(data.data(), png, sizeof(png)) == 0)))
                sendMusic(session, MessageType::MusicArtwork, data);
            break;
        }
        case IM_MUSIC_END:
            music_remote_.remove(session.generation);
            sendMusic(session, MessageType::Disconnected);
            music_sessions_.erase(it);
            break;
        }
    }
    std::atomic_int audio_discovery_request_{};
    std::mutex playback_mutex_;
    // Mask the tick count to 48 bits before shifting so the high bits are not
    // truncated, keeping the command ids distinct from mirror_volume_command_id_.
    static constexpr std::uint64_t TickMask = 0x0000FFFFFFFFFFFFULL;
    std::uint64_t media_command_id_{(GetTickCount64() & TickMask) << 16};
    std::atomic_uint64_t mirror_volume_command_id_{(GetTickCount64() & TickMask) << 16};
    PlaybackState playback_;
    std::atomic_uint64_t audio_callbacks_{};
    std::atomic_uint64_t video_callbacks_{};
    std::atomic_uint64_t log_callbacks_{};
    std::atomic_uint64_t connected_callbacks_{};
    std::atomic_uint64_t disconnected_callbacks_{};
    std::atomic_uint64_t rejected_audio_{};
    std::atomic_uint64_t rejected_video_{};
    std::atomic_uint64_t send_failures_{};
    std::atomic_uint64_t media_send_failures_{};
    std::atomic_uint64_t ignored_playback_updates_{};
    std::atomic_uint64_t suppressed_log_callbacks_{};
};


unsigned int argument_uint(int argc, wchar_t** argv, std::wstring_view name,
    unsigned int fallback) noexcept {
    const auto value = argument_value(argc, argv, name);
    if (value.empty()) return fallback;
    try {
        std::size_t consumed{};
        const auto parsed = std::stoul(value, &consumed);
        return consumed == value.size() && parsed <= 65535 ?
            static_cast<unsigned int>(parsed) : fallback;
    } catch (...) {
        return fallback;
    }
}



bool set_airplay_environment(std::wstring_view name,
    std::wstring_view value) {
    const std::wstring wide_name(name);
    const std::wstring wide_value(value);
    // The receiver DLL synchronizes these Win32 values into its own CRT before
    // initializing AirPlayServer; the DNS-SD shim reads them directly.
    return SetEnvironmentVariableW(wide_name.c_str(), wide_value.c_str()) != FALSE;
}

std::wstring stable_airplay_device_id(std::string_view profile) {
    wchar_t computer[MAX_COMPUTERNAME_LENGTH + 1]{};
    DWORD length = static_cast<DWORD>(std::size(computer));
    if (!GetComputerNameW(computer, &length)) {
        constexpr wchar_t fallback[] = L"iPhoneMirror";
        std::copy(std::begin(fallback), std::end(fallback), computer);
        length = static_cast<DWORD>(std::size(fallback) - 1);
    }
    std::uint64_t hash = 1469598103934665603ULL;
    for (DWORD index = 0; index < length; ++index) {
        hash ^= static_cast<std::uint8_t>(computer[index]);
        hash *= 1099511628211ULL;
    }
    for (const auto byte : profile) {
        hash ^= static_cast<std::uint8_t>(byte);
        hash *= 1099511628211ULL;
    }
    return std::format(L"02:{:02X}:{:02X}:{:02X}:{:02X}:{:02X}",
        static_cast<std::uint8_t>(hash), static_cast<std::uint8_t>(hash >> 8),
        static_cast<std::uint8_t>(hash >> 16), static_cast<std::uint8_t>(hash >> 24),
        static_cast<std::uint8_t>(hash >> 32));
}

std::wstring stable_airplay_pairing_seed(std::wstring_view device_id) {
    constexpr std::string_view salt = "iPhoneMirror AirPlay pairing identity v1";
    const auto identity = utf8(device_id);
    std::array<unsigned char, 32> digest{};
    BCRYPT_ALG_HANDLE algorithm{};
    BCRYPT_HASH_HANDLE hash{};
    const auto opened = BCryptOpenAlgorithmProvider(
        &algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0);
    const auto created = opened >= 0 && BCryptCreateHash(
        algorithm, &hash, nullptr, 0, nullptr, 0, 0) >= 0;
    const auto hashed_identity = created && BCryptHashData(hash,
        reinterpret_cast<PUCHAR>(const_cast<char*>(identity.data())),
        static_cast<ULONG>(identity.size()), 0) >= 0;
    const auto hashed_salt = hashed_identity && BCryptHashData(hash,
        reinterpret_cast<PUCHAR>(const_cast<char*>(salt.data())),
        static_cast<ULONG>(salt.size()), 0) >= 0;
    const auto finished = hashed_salt && BCryptFinishHash(
        hash, digest.data(), static_cast<ULONG>(digest.size()), 0) >= 0;
    if (hash) BCryptDestroyHash(hash);
    if (algorithm) BCryptCloseAlgorithmProvider(algorithm, 0);
    if (!finished) return {};

    std::wstring result;
    result.reserve(digest.size() * 2);
    constexpr wchar_t hex[] = L"0123456789abcdef";
    for (const auto byte : digest) {
        result.push_back(hex[byte >> 4]);
        result.push_back(hex[byte & 0x0f]);
    }
    return result;
}

std::string stable_dlna_uuid(std::wstring_view pairing_seed) {
    auto value = utf8(pairing_seed);
    if (value.size() != 64) return "uuid:7f1e0000-0000-4000-8000-000000000001";
    value[12] = '4';
    value[16] = "89ab"[static_cast<unsigned>(value[16]) % 4];
    return std::format("uuid:{}-{}-{}-{}-{}", value.substr(0, 8),
        value.substr(8, 4), value.substr(12, 4), value.substr(16, 4),
        value.substr(20, 12));
}

std::wstring dlna_receiver_name(std::wstring name) {
    constexpr std::wstring_view suffix = L" AirPlay";
    if (name.ends_with(suffix)) name.resize(name.size() - suffix.size());
    name += L" Video";
    return name;
}


struct WinsockSession {
    WSADATA data{};
    int error{WSAStartup(MAKEWORD(2, 2), &data)};
    ~WinsockSession() { if (error == 0) WSACleanup(); }
};

struct AirPlayLibraryLoad {
    HMODULE library{};
    DLL_DIRECTORY_COOKIE search_cookie{};
    DWORD error{};
};

AirPlayLibraryLoad load_airplay_library(const std::filesystem::path& path) noexcept {
    SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32 | LOAD_LIBRARY_SEARCH_USER_DIRS);
    const auto search_cookie = AddDllDirectory(path.parent_path().c_str());
    const auto library = LoadLibraryExW(path.c_str(), nullptr,
        LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32 |
        LOAD_LIBRARY_SEARCH_USER_DIRS);
    return {
        .library = library,
        .search_cookie = search_cookie,
        .error = library ? ERROR_SUCCESS : GetLastError(),
    };
}

void close_airplay_library(const AirPlayLibraryLoad& loaded) noexcept {
    if (loaded.library) FreeLibrary(loaded.library);
    if (loaded.search_cookie) RemoveDllDirectory(loaded.search_cookie);
}


DWORD probe_image(const std::filesystem::path& path) noexcept {
    const auto file = CreateFileW(path.c_str(), GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return GetLastError();
    const auto image = CreateFileMappingW(file, nullptr,
        PAGE_READONLY | SEC_IMAGE, 0, 0, nullptr);
    const auto error = image ? ERROR_SUCCESS : GetLastError();
    if (image) CloseHandle(image);
    CloseHandle(file);
    return error;
}

DWORD probe_runtime_images(const std::filesystem::path& library_path) noexcept {
    try {
        const auto directory = library_path.parent_path();
        const std::array paths{
            library_path,
            directory / L"avcodec-58.dll",
            directory / L"avutil-56.dll",
            directory / L"dnssd.dll",
            directory / L"swresample-3.dll",
            directory / L"swscale-5.dll",
        };
        for (const auto& path : paths) {
            const auto error = probe_image(path);
            if (error != ERROR_SUCCESS) return error;
        }
        return ERROR_SUCCESS;
    } catch (...) {
        return ERROR_NOT_ENOUGH_MEMORY;
    }
}

int preflight_airplay_runtime(const std::filesystem::path& path) noexcept {
    const auto image_error = probe_runtime_images(path);
    if (image_error != ERROR_SUCCESS)
        return is_code_integrity_error(image_error) ? 40 : 41;
    const auto loaded = load_airplay_library(path);
    if (!loaded.library) {
        close_airplay_library(loaded);
        return is_code_integrity_error(loaded.error) ? 40 : 41;
    }
    const auto exports_available =
        GetProcAddress(loaded.library, StartExport) != nullptr &&
        GetProcAddress(loaded.library, StopExport) != nullptr;
    close_airplay_library(loaded);
    return exports_available ? 0 : 42;
}


bool receive_playback_updates(HANDLE pipe, AirPlayCallback& callback,
    iPhoneMirror::wireless::DlnaRenderer& dlna, DWORD* failure_reason = nullptr) noexcept {
    if (failure_reason) *failure_reason = ERROR_SUCCESS;
    DWORD available{};
    while (PeekNamedPipe(pipe, nullptr, 0, nullptr, &available, nullptr)) {
        if (available < sizeof(iPhoneMirror::wireless::MessageHeader)) return true;
        iPhoneMirror::wireless::MessageHeader header;
        if (!read_all(pipe, &header, sizeof(header))) {
            if (failure_reason) *failure_reason = GetLastError();
            return false;
        }
        if (header.magic != iPhoneMirror::wireless::IpcMagic ||
            header.version != iPhoneMirror::wireless::IpcVersion ||
            header.payload_size != 0) {
            if (failure_reason) *failure_reason = ERROR_INVALID_DATA;
            return false;
        }
        if (header.type == iPhoneMirror::wireless::MessageType::PlaybackState) {
            if (header.reserved > static_cast<std::uint32_t>(
                    iPhoneMirror::wireless::MediaPlaybackState::Completed) ||
                !std::isfinite(header.media_duration) || header.media_duration < 0 ||
                !std::isfinite(header.media_position) || header.media_position < 0 ||
                !std::isfinite(header.media_rate)) {
                if (failure_reason) *failure_reason = ERROR_INVALID_DATA;
                return false;
            }
            const auto changed = callback.updatePlayback(header,
                [&dlna](std::uint64_t generation, auto, auto state) {
                    using iPhoneMirror::wireless::MediaPlaybackState;
                    switch (state) {
                    case MediaPlaybackState::Playing:
                    case MediaPlaybackState::Loading:
                        return dlna.update_transport_playback(generation, "PLAYING");
                    case MediaPlaybackState::Paused:
                        return dlna.update_transport_playback(generation, "PAUSED_PLAYBACK");
                    case MediaPlaybackState::Stopped:
                    case MediaPlaybackState::Failed:
                    case MediaPlaybackState::Completed:
                        return dlna.update_transport_playback(generation, "STOPPED");
                    default:
                        return false;
                    }
                });
            if (changed) dlna.notify_transport_changed();
        } else if (header.type == iPhoneMirror::wireless::MessageType::MusicControlRequest) {
            callback.controlMusic(header);
        } else if (header.type ==
            iPhoneMirror::wireless::MessageType::MediaStopRequest) {
            bool changed{};
            callback.stopPlaybackFromController(header.media_command_id,
                [&dlna, &changed](std::uint64_t generation) {
                    changed = dlna.update_transport_playback(generation, "STOPPED");
                });
            if (changed) dlna.notify_transport_changed();
        } else {
            if (failure_reason) *failure_reason = ERROR_INVALID_DATA;
            return false;
        }
    }
    if (failure_reason) *failure_reason = GetLastError();
    return false;
}

} // namespace

int wmain(int argc, wchar_t** argv) {
    using namespace iPhoneMirror::host_common;
    // LoadLibrary failures must be reported through IPC/preflight instead of a
    // system "Bad Image" dialog that incorrectly describes policy blocks as corruption.
    SetErrorMode(GetErrorMode() | SEM_FAILCRITICALERRORS);
    SetThreadErrorMode(SEM_FAILCRITICALERRORS, nullptr);
    const auto pipe_name = argument_value(argc, argv, L"--pipe");
    const auto stop_event_name = argument_value(argc, argv, L"--stop-event");
    const auto receiver_name_wide = argument_value(argc, argv, L"--name");
    const auto receiver_mode = argument_value(argc, argv, L"--mode");
    const auto parent_text = argument_value(argc, argv, L"--parent-pid");
    const auto library_override = argument_value(argc, argv, L"--library");
    const auto capability_width = argument_uint(argc, argv, L"--width", 5120);
    const auto capability_height = argument_uint(argc, argv, L"--height", 2880);
    const auto capability_fps = argument_uint(argc, argv, L"--fps", 60);
    const auto raop_port = argument_uint(argc, argv, L"--raop-port", 5001);
    const auto airplay_port = argument_uint(argc, argv, L"--airplay-port", 7001);
    const auto dlna_port = argument_uint(argc, argv, L"--dlna-port", 8090);
    const auto dlna_ssdp_port = argument_uint(argc, argv, L"--dlna-ssdp-port", 1900);
    std::filesystem::path directory;
    try {
        directory = executable_directory();
    } catch (...) {
        return 4;
    }
    const auto library_path = library_override.empty()
        ? directory / L"airplay2dll.dll"
        : std::filesystem::absolute(std::filesystem::path(library_override));
    if (has_argument(argc, argv, L"--check-runtime"))
        return preflight_airplay_runtime(library_path);
    if (pipe_name.empty() || stop_event_name.empty()) return 2;

    const auto pipe = connect_pipe(pipe_name);
    if (pipe == INVALID_HANDLE_VALUE) return 3;
    IpcWriter writer(pipe);
    writer.send_text(iPhoneMirror::wireless::MessageType::Log,
        std::format("wireless_host startup pid={} parent_arg={} mode_arg={} "
            "capability={}x{}@{} raop_port={} airplay_port={} dlna_port={} ssdp_port={}",
            GetCurrentProcessId(), utf8(parent_text), utf8(receiver_mode),
            capability_width, capability_height, capability_fps, raop_port,
            airplay_port, dlna_port, dlna_ssdp_port));

    if (!supported_capability(capability_width, capability_height, capability_fps)) {
        writer.send_text(iPhoneMirror::wireless::MessageType::Log,
            std::format("wireless_host capability_rejected width={} height={} fps={}",
                capability_width, capability_height, capability_fps));
        writer.send_text(iPhoneMirror::wireless::MessageType::Log, writer.summary());
        writer.shutdown();
        CloseHandle(pipe);
        return 7;
    }
    const auto effective_mode = receiver_mode == L"media" ? L"media" :
        receiver_mode == L"combined" ? L"combined" : L"mirror";
    const auto effective_receiver_name = receiver_name_wide.empty()
        ? std::wstring(L"Mirract AirPlay") : receiver_name_wide;
    const auto media_only = std::wstring_view(effective_mode) == L"media";
    const auto mirror_no_audio = !media_only && iphone_mirror_diagnostic_mirror_flag_enabled(
        L"IPHONE_MIRROR_DIAGNOSTIC_MIRROR_NO_AUDIO");
    const auto audio_event = !media_only && iphone_mirror_diagnostic_mirror_flag_enabled(
        L"IPHONE_MIRROR_DIAGNOSTIC_MIRROR_AUDIO_EVENT");
    const auto withdraw_raop = audio_event && !mirror_no_audio &&
        iphone_mirror_diagnostic_mirror_flag_enabled(L"IPHONE_MIRROR_DIAGNOSTIC_WITHDRAW_RAOP");
    const auto video_only_capabilities = mirror_no_audio &&
        iphone_mirror_diagnostic_mirror_flag_enabled(L"IPHONE_MIRROR_DIAGNOSTIC_VIDEO_ONLY_CAPABILITIES");
    const std::string_view identity_profile = media_only ? "airplay-video-v1" :
        video_only_capabilities ? "airplay-phone-audio-video-only-v2" :
        withdraw_raop ? "airplay-phone-audio-withdraw-v1" :
        audio_event ? (mirror_no_audio ? "airplay-phone-audio-cold-v1" : "airplay-phone-audio-hot-v1") :
        mirror_no_audio ? "airplay-no-audio-experiment-v1" : "airplay-compat-v3";
    const auto device_id = stable_airplay_device_id(identity_profile);
    const auto pairing_seed = stable_airplay_pairing_seed(device_id);
    if (pairing_seed.empty()) {
        writer.send_text(iPhoneMirror::wireless::MessageType::Log,
            "wireless_host pairing_identity_failed");
        writer.send_text(iPhoneMirror::wireless::MessageType::Log, writer.summary());
        writer.shutdown();
        CloseHandle(pipe);
        return 8;
    }
    const auto capability_width_text = std::to_wstring(capability_width);
    const auto capability_height_text = std::to_wstring(capability_height);
    const auto capability_fps_text = std::to_wstring(capability_fps);
    const auto environment_ready = set_airplay_environment(
            L"IPHONE_MIRROR_AIRPLAY_WIDTH", capability_width_text) &&
        set_airplay_environment(
            L"IPHONE_MIRROR_AIRPLAY_HEIGHT", capability_height_text) &&
        set_airplay_environment(L"IPHONE_MIRROR_AIRPLAY_FPS", capability_fps_text) &&
        set_airplay_environment(L"IPHONE_MIRROR_AIRPLAY_MODE", effective_mode) &&
        set_airplay_environment(
            L"IPHONE_MIRROR_AIRPLAY_NAME", effective_receiver_name) &&
        set_airplay_environment(L"IPHONE_MIRROR_AIRPLAY_DEVICE_ID", device_id) &&
        set_airplay_environment(
            L"IPHONE_MIRROR_AIRPLAY_PAIRING_SEED", pairing_seed);
    if (!environment_ready) {
        writer.send_text(iPhoneMirror::wireless::MessageType::Log,
            "wireless_host airplay_environment_sync_failed");
        writer.send_text(iPhoneMirror::wireless::MessageType::Log, writer.summary());
        writer.shutdown();
        CloseHandle(pipe);
        return 10;
    }

    const auto loaded_library = load_airplay_library(library_path);
    const auto library = loaded_library.library;
    if (!library) {
        const auto error = loaded_library.error;
        const auto message = std::format(
            "wireless_host airplay_library_failed file={} custom_path={} win32={} "
            "code_integrity={}", library_path.filename().string(),
            !library_override.empty(), error, is_code_integrity_error(error));
        writer.send_text(iPhoneMirror::wireless::MessageType::Log,
            message);
        writer.send_text(iPhoneMirror::wireless::MessageType::Log, writer.summary());
        writer.shutdown();
        CloseHandle(pipe);
        close_airplay_library(loaded_library);
        return 4;
    }

    const auto start_server = reinterpret_cast<StartServer>(GetProcAddress(library, StartExport));
    const auto start_with_music = reinterpret_cast<StartServerWithMusic>(
        GetProcAddress(library, "fgServerStartWithMusic"));
    const auto stop_server = reinterpret_cast<StopServer>(GetProcAddress(library, StopExport));
    const auto set_playback_state_callback = reinterpret_cast<SetPlaybackStateCallback>(
        GetProcAddress(library, "fgServerSetPlaybackStateCallback"));
    using SetAudioDiscovery = int (__cdecl*)(void*, int);
    const auto set_audio_discovery = reinterpret_cast<SetAudioDiscovery>(
        GetProcAddress(library, "fgServerSetAudioDiscoveryWithdrawn"));
    if (!start_server || !stop_server) {
        writer.send_text(iPhoneMirror::wireless::MessageType::Log,
            "wireless_host airplay_exports_missing");
        writer.send_text(iPhoneMirror::wireless::MessageType::Log, writer.summary());
        writer.shutdown();
        close_airplay_library(loaded_library);
        CloseHandle(pipe);
        return 5;
    }

    using iPhoneMirror::wireless::MessageType;
    using iPhoneMirror::wireless::PortIssue;
    using iPhoneMirror::wireless::ReceiverPorts;
    ReceiverPorts ports{raop_port, airplay_port};
#if defined(IPHONEMIRROR_RECEIVER_FIXTURE)
    // Only the non-installed smoke test executable accepts this option. The
    // real DLL does not allow relocating its legacy HTTP endpoint.
    ports.mirror = argument_uint(argc, argv, L"--mirror-port", ports.mirror);
    SetEnvironmentVariableW(L"IPHONE_MIRROR_FIXTURE_MIRROR_PORT",
        std::to_wstring(ports.mirror).c_str());
    constexpr DWORD listener_address = INADDR_LOOPBACK;
#else
    constexpr DWORD listener_address = INADDR_ANY;
#endif
    const auto failure = [&](std::string_view stage, PortIssue issue) {
        writer.send_text(MessageType::Log,
            std::format("wireless_host startup_failed stage={} tcp_port={} "
                "wsa={} win32={} reason={}", stage, issue.port, issue.wsa,
                issue.win32, issue.reason));
    };
    const auto abort_start = [&](std::string_view stage, PortIssue issue, void* handle = nullptr) {
        failure(stage, issue);
        if (handle) stop_server(handle);
        writer.send_text(MessageType::Log, writer.summary());
        writer.shutdown();
        close_airplay_library(loaded_library);
        CloseHandle(pipe);
        return 6;
    };
    WinsockSession winsock;
    if (winsock.error)
        return abort_start("port_preflight", {0, winsock.error, 0, "winsock_start"});
    if (const auto issue = preflight_ports(ports, listener_address))
        return abort_start("port_preflight", issue);

    AirPlayCallback callback(writer, reinterpret_cast<SendMusicEventCommand>(
        GetProcAddress(library, "fgServerSendMusicEventCommand")));
    auto receiver_name = utf8(effective_receiver_name);
    writer.send_text(iPhoneMirror::wireless::MessageType::Log,
        std::format("wireless_host server_start receiver_fp={} capability={}x{}@{} "
            "mode={} raop_port={} airplay_port={} dlna_port={} dlna_ssdp_port={} mirror_no_audio={} audio_event={} video_only_capabilities={}",
            anonymous_label(receiver_name), capability_width,
            capability_height, capability_fps,
            utf8(effective_mode), raop_port, airplay_port, dlna_port,
            dlna_ssdp_port, mirror_no_audio, audio_event, video_only_capabilities).c_str());
    const auto server = start_with_music ?
        start_with_music(receiver_name.c_str(), raop_port, airplay_port, &callback,
            &callback, &AirPlayCallback::musicEvent) :
        start_server(receiver_name.c_str(), raop_port, airplay_port, &callback);
    if (!server) {
        // Optional, additive ABI in the patched DLL. Never infer a Winsock
        // code from GetLastError after the receiver has torn down its sockets.
        using StartError = int (__cdecl*)(unsigned*, int*, DWORD*);
        const auto get_start_error = reinterpret_cast<StartError>(
            GetProcAddress(library, "fgServerGetStartError"));
        PortIssue issue{0, 0, 0, "native_start_failed"};
        if (get_start_error) {
            switch (get_start_error(&issue.port, &issue.wsa, &issue.win32)) {
            case 1:
                issue.reason = iPhoneMirror::wireless::bind_error_reason(issue.wsa);
                return abort_start("native_bind", issue);
            case 2:
                issue.reason = "listen_failed";
                return abort_start("native_listen", issue);
            case 3:
                issue.reason = "listener_worker_failed";
                return abort_start("native_thread", issue);
            case 4:
                issue.reason = "native_registration_failed";
                return abort_start("dns_registration", issue);
            }
        }
        return abort_start("airplay_start", issue);
    }
    // The pinned export can return an allocated handle even if start() has
    // already run stop(). A process, pairing key or a DLNA listener alone
    // cannot establish AirPlay readiness. All three TCP binds are synchronous.
    if (const auto issue = verify_ports(ports, listener_address))
        return abort_start("listener_check", issue, server);
    writer.send_text(MessageType::Log,
        std::format("wireless_host listeners_verified mode={} raop_port={} "
            "airplay_port={} mirror_port={}", utf8(effective_mode), ports.raop,
            ports.airplay, ports.mirror));
    if (set_playback_state_callback) {
        set_playback_state_callback(server, &callback,
            +[](void* cls, unsigned long long* command) -> int {
                return static_cast<AirPlayCallback*>(cls)->videoGetPlayState(command);
            });
    }
    wchar_t public_key[65]{};
    const auto public_key_length = GetEnvironmentVariableW(
        L"IPHONE_MIRROR_AIRPLAY_PUBLIC_KEY", public_key,
        static_cast<DWORD>(std::size(public_key)));
    if (public_key_length != 64 && library_override.empty()) {
        writer.send_text(iPhoneMirror::wireless::MessageType::Log,
            std::format("wireless_host pairing_public_key_invalid length={}",
                public_key_length));
        stop_server(server);
        writer.shutdown();
        close_airplay_library(loaded_library);
        CloseHandle(pipe);
        return 9;
    }
    if (public_key_length == 64) {
        writer.send_text(iPhoneMirror::wireless::MessageType::Log,
            std::format("wireless_host pairing_public_key_valid=true bytes={}",
                public_key_length));
    }

    iPhoneMirror::wireless::DlnaRenderer dlna;
    const auto dlna_enabled = std::wstring_view(effective_mode) == L"media" ||
        std::wstring_view(effective_mode) == L"combined";
    const auto start_dlna = [&] {
        return dlna.start(utf8(dlna_receiver_name(effective_receiver_name)),
            stable_dlna_uuid(pairing_seed), static_cast<std::uint16_t>(dlna_port),
            static_cast<std::uint16_t>(dlna_ssdp_port), {
                .play = [&callback](std::string_view url, double duration,
                            double position, double volume, bool muted,
                            std::uint64_t generation) {
                    callback.playDlnaMedia(url, duration, volume, position, muted,
                        generation);
                },
                .stop = [&callback](std::uint64_t generation) {
                    callback.stopDlnaMedia(generation);
                },
                .pause = [&callback](std::uint64_t generation) {
                    callback.mediaPause(generation);
                },
                .resume = [&callback](std::uint64_t generation) {
                    callback.mediaResume(generation);
                },
                .seek = [&callback](double position, std::uint64_t generation) {
                    callback.mediaSeek(position, generation);
                },
                .set_volume = [&callback](double volume) {
                    callback.mediaVolume(volume);
                },
                .set_mute = [&callback](bool muted, double volume) {
                    callback.mediaVolume(volume, muted);
                },
                .get_play_info = [&callback](double* duration, double* position,
                                     double* rate) {
                    callback.videoGetPlayInfo(duration, position, rate);
                },
                .log = [&writer](std::string_view message) {
                    writer.send_text(iPhoneMirror::wireless::MessageType::Log,
                        message);
                },
            });
    };
    bool dlna_started = !dlna_enabled || start_dlna();
    if (!dlna_started) {
        writer.send_text(iPhoneMirror::wireless::MessageType::Log,
            "wireless_host dlna_start_failed; retry_in_seconds=5; airplay_preserved=true");
    }
    auto next_dlna_retry = std::chrono::steady_clock::now() + std::chrono::seconds(5);
    writer.send_text(iPhoneMirror::wireless::MessageType::Log,
        std::format("wireless_host receiver_ready mode={} dlna_enabled={}",
            utf8(effective_mode), dlna_enabled));
    const auto ready_sent = writer.send(iPhoneMirror::wireless::MessageHeader{
        .type = iPhoneMirror::wireless::MessageType::Ready,
        .reserved = dlna_started ? 0U : iPhoneMirror::wireless::ReadyDlnaFailed});
    writer.send_text(iPhoneMirror::wireless::MessageType::Log,
        std::format("wireless_host ready_ipc sent={}", ready_sent));

    const auto stop_event = OpenEventW(SYNCHRONIZE, FALSE, stop_event_name.c_str());
    const auto stop_event_error = stop_event ? ERROR_SUCCESS : GetLastError();
    HANDLE parent{};
    DWORD parent_error = ERROR_SUCCESS;
    if (!parent_text.empty()) {
        try {
            parent = OpenProcess(SYNCHRONIZE, FALSE,
                static_cast<DWORD>(std::stoul(parent_text)));
            if (!parent) parent_error = GetLastError();
        } catch (...) {
            parent_error = ERROR_INVALID_PARAMETER;
        }
    }
    HANDLE waits[2]{};
    DWORD wait_count{};
    if (stop_event) waits[wait_count++] = stop_event;
    if (parent) waits[wait_count++] = parent;
    std::string wait_reason = wait_count == 0 ? "no_wait_handles" : "unknown";
    DWORD wait_error = ERROR_SUCCESS;
    const auto wait_started = std::chrono::steady_clock::now();
    bool audio_discovery_withdrawn = false;
    if (stop_event_error != ERROR_SUCCESS || parent_error != ERROR_SUCCESS) {
        writer.send_text(iPhoneMirror::wireless::MessageType::Log,
            std::format("wireless_host wait_handles stop_event={} stop_error={} "
                "parent={} parent_error={}", stop_event != nullptr, stop_event_error,
                parent != nullptr, parent_error));
    }
    std::uint64_t last_written{};
    while (wait_count != 0) {
        const auto result = WaitForMultipleObjects(wait_count, waits, FALSE, 50);
        if (result == WAIT_TIMEOUT) {
            if (withdraw_raop && set_audio_discovery) {
                const int request = callback.take_audio_discovery_request();
                if (request != 0 && (request > 0) != audio_discovery_withdrawn) {
                    const bool changed = set_audio_discovery(server, request > 0) != 0;
                    if (changed) audio_discovery_withdrawn = request > 0;
                    writer.send_text(iPhoneMirror::wireless::MessageType::Log,
                        std::format("wireless_host audio_discovery withdraw={} changed={}", request > 0, changed));
                }
            }
            if (!dlna_started && std::chrono::steady_clock::now() >= next_dlna_retry) {
                dlna_started = start_dlna();
                next_dlna_retry = std::chrono::steady_clock::now() + std::chrono::seconds(5);
                writer.send_text(iPhoneMirror::wireless::MessageType::Log,
                    std::format("wireless_host dlna_retry success={}", dlna_started));
                if (dlna_started) writer.send(iPhoneMirror::wireless::MessageHeader{
                    .type = iPhoneMirror::wireless::MessageType::Ready});
            }
            const auto written = writer.writtenCount();
            if (written == last_written) callback.refreshIdleMusic();
            last_written = written;
            DWORD receive_error{};
            if (!receive_playback_updates(pipe, callback, dlna, &receive_error)) {
                wait_reason = "ipc_disconnected_or_protocol_error";
                wait_error = receive_error;
                break;
            }
            continue;
        }
        if (result >= WAIT_OBJECT_0 && result < WAIT_OBJECT_0 + wait_count) {
            const auto index = result - WAIT_OBJECT_0;
            wait_reason = (waits[index] == stop_event) ? "stop_event" : "parent_exit";
        } else {
            wait_reason = "wait_failed";
            wait_error = GetLastError();
        }
        break;
    }
    const auto wait_duration = std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now() - wait_started).count();
    writer.send_text(iPhoneMirror::wireless::MessageType::Log,
        std::format("wireless_host wait_end reason={} error={} duration_ms={}",
            wait_reason, wait_error, wait_duration));

    writer.send_text(iPhoneMirror::wireless::MessageType::Log,
        "wireless_host shutdown_begin");
    const auto dlna_stop_started = std::chrono::steady_clock::now();
    dlna.stop();
    const auto dlna_stop_duration = std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now() - dlna_stop_started).count();
    writer.send_text(iPhoneMirror::wireless::MessageType::Log,
        std::format("wireless_host dlna_stopped duration_ms={}", dlna_stop_duration));
    const auto server_stop_started = std::chrono::steady_clock::now();
    stop_server(server);
    const auto server_stop_duration = std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now() - server_stop_started).count();
    writer.send_text(iPhoneMirror::wireless::MessageType::Log,
        std::format("wireless_host airplay_stopped duration_ms={}", server_stop_duration));
    writer.send_text(iPhoneMirror::wireless::MessageType::Log, callback.summary());
    writer.send_text(iPhoneMirror::wireless::MessageType::Log, writer.summary());
    writer.shutdown();
    if (parent) CloseHandle(parent);
    if (stop_event) CloseHandle(stop_event);
    close_airplay_library(loaded_library);
    CloseHandle(pipe);
    return 0;
}
