#pragma once
#include "Capture/PreviewAudioSync.h"

#include "Capture/ICaptureSession.h"
#include "IpcProtocol.h"
#include "Media/ScreenContentGeometry.h"

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <span>
#include <string>
#include <thread>
#include <vector>

namespace iPhoneMirror::audio {
class WasapiRenderer;
}

namespace iPhoneMirror::wireless {
struct MessageHeader;
}

namespace iPhoneMirror::capture {

// Both receivers use TCP 7100 for legacy mirroring.
// The media receiver owns 5011/7011/8090 even when started after mirroring.
constexpr bool valid_raop_port(std::uint32_t port, bool media_only = false) noexcept {
    return port > 0 && port <= 65535 && port != 7001 && port != 7011 &&
        port != 7100 && port != 8090 && (media_only || port != 5011);
}

// RAII wrapper for Win32 HANDLEs. The deleter is declared here and defined in
// the translation unit that includes <Windows.h>, keeping this header free of
// platform headers.
struct HandleDeleter {
    void operator()(void* handle) const noexcept;
};
using ScopedHandle = std::unique_ptr<void, HandleDeleter>;

struct WirelessReceiverHubTestAccess;

struct WirelessDeviceSnapshot {
    std::wstring id;
    std::wstring name;
    std::wstring product_type;
    std::wstring os_version;
};

struct WirelessMusicSnapshot {
    std::uint32_t track_number{};
    std::uint64_t generation{}, revision{}, artwork_revision{};
    std::string title, artist;
    std::shared_ptr<const std::vector<std::uint8_t>> artwork;
    std::uint32_t control_flags{};
    [[nodiscard]] bool can_control() const noexcept { return (control_flags & wireless::MusicCanControl) != 0; }
};

enum class MediaCastCommandType : std::uint32_t {
    None, Play, Stop, Pause, Resume, Seek, Volume,
};

struct MediaCastCommand {
    std::uint64_t id{};
    MediaCastCommandType type{};
    std::uint32_t flags{};
    std::wstring url;
    double duration{};
    double start_position{};
    double volume{};
};

namespace detail {
[[nodiscard]] bool convert_i420_to_nv12(const wireless::MessageHeader& header,
    std::span<const std::uint8_t> payload, std::vector<std::uint8_t>& destination,
    std::int32_t& destination_stride) noexcept;
[[nodiscard]] bool is_valid_pcm_audio(const wireless::MessageHeader& header,
    std::span<const std::uint8_t> payload) noexcept;

class MediaCommandQueue final {
public:
    void reset() noexcept;
    [[nodiscard]] bool push(MediaCastCommand command);
    [[nodiscard]] MediaCastCommand pop();
    [[nodiscard]] std::uint64_t latest_id() const noexcept;
    [[nodiscard]] std::size_t size() const noexcept;

private:
    static constexpr std::size_t MaxPendingCommands = 64;
    std::deque<MediaCastCommand> commands_;
    std::uint64_t latest_id_{};
};
}

class WirelessClientStream final {
public:
    WirelessClientStream(std::wstring id, std::wstring name);
    ~WirelessClientStream();

    void set_identity(std::wstring name, bool connected);
    void set_metadata(std::wstring product_type, std::wstring os_version);
    [[nodiscard]] WirelessDeviceSnapshot device() const;
    [[nodiscard]] bool connected() const;
    void attach(CapturePreferences preferences);
    void detach() noexcept;
    [[nodiscard]] Snapshot snapshot() const;
    [[nodiscard]] Snapshot snapshot_at(std::chrono::steady_clock::time_point now) const;
    [[nodiscard]] std::int64_t latest_frame_timestamp() const;
    [[nodiscard]] std::shared_ptr<const media::DecodedFrame> latest_frame() const;
    [[nodiscard]] std::shared_ptr<const media::DecodedFrame> next_render_frame();
    [[nodiscard]] std::shared_ptr<const AudioPacket> next_audio_packet(
        std::uint64_t after_sequence) const;
    void set_audio_enabled(bool enabled) noexcept;
    void set_audio_volume(float volume) noexcept;
    void set_audio_playback_preferences(std::uint32_t buffer, bool sync);
    void set_remote_audio_volume(float volume) noexcept;
    void set_target_fps(std::uint32_t target_fps) noexcept;
    [[nodiscard]] std::uint32_t target_fps() const noexcept;
    void publish_video(const wireless::MessageHeader& header,
        std::span<const std::uint8_t> payload, bool external = false,
        std::optional<unsigned> device_turns = std::nullopt);
    void publish_audio(const wireless::MessageHeader& header,
        std::span<const std::uint8_t> payload);
    void set_mirror_state(wireless::MirrorSenderState state);
    void set_mirror_geometry(const wireless::MessageHeader& header);

private:
    friend struct WirelessReceiverHubTestAccess;
    std::wstring id_;
    std::wstring name_;
    std::wstring product_type_;
    std::wstring os_version_;
    mutable std::mutex mutex_;
    bool connected_{};
    wireless::MirrorSenderState mirror_state_{wireless::MirrorSenderState::Active};
    std::uint32_t source_width_{}, source_height_{}, output_width_{}, output_height_{};
    media::ScreenContentGeometry screen_content_geometry_;
    std::optional<media::ScreenContentRect> active_screen_content_;
    std::uint32_t active_screen_canvas_width_{}, active_screen_canvas_height_{};
    std::uint32_t attachments_{};
    Snapshot snapshot_;
    std::shared_ptr<const media::DecodedFrame> latest_frame_;
    PreviewAudioSync preview_audio_sync_;
    std::uint64_t landscape_run_{};
    std::atomic_uint32_t target_fps_{60};
    std::atomic_bool play_audio_{true};
    std::atomic<float> local_audio_volume_{1.0F};
    std::atomic_bool sync_audio_preview_{};
    std::uint32_t audio_buffer_{};
    std::atomic<float> remote_audio_volume_{1.0F};
    mutable std::mutex audio_mutex_;
    std::unique_ptr<audio::WasapiRenderer> audio_renderer_;
    std::deque<std::shared_ptr<const AudioPacket>> audio_output_queue_;
    std::uint64_t audio_output_sequence_{};
    std::uint32_t audio_sample_rate_{};
    std::uint16_t audio_channels_{};
    std::uint16_t audio_bits_{};
    bool audio_has_video_{};
    bool audio_renderer_failed_{};
    std::chrono::steady_clock::time_point started_at_{std::chrono::steady_clock::now()};
    std::chrono::steady_clock::time_point fps_sample_time_{started_at_};
    std::uint64_t fps_sample_frames_{};
    std::uint64_t rejected_video_messages_{};
    std::uint64_t rejected_audio_messages_{};

    void clear_media() noexcept;
    void reset_video_for_attach() noexcept;
    void stop_audio_renderer() noexcept;
    [[nodiscard]] float effective_audio_volume() const noexcept;
};

class WirelessReceiverHub final {
public:
    WirelessReceiverHub() = default;
    ~WirelessReceiverHub();
    WirelessReceiverHub(const WirelessReceiverHub&) = delete;
    WirelessReceiverHub& operator=(const WirelessReceiverHub&) = delete;

    void start(std::wstring receiver_name, std::wstring host_path,
        std::uint32_t width, std::uint32_t height, std::uint32_t frame_rate,
        std::uint32_t raop_port = 5001, bool media_only = false, std::wstring uxplay_path = {});
    void stop() noexcept;
    [[nodiscard]] bool running() const noexcept;
    [[nodiscard]] bool ready() const noexcept;
    [[nodiscard]] bool dlna_failed() const noexcept { return dlna_failed_.load(); }
    [[nodiscard]] std::vector<WirelessDeviceSnapshot> devices() const;
    [[nodiscard]] std::shared_ptr<WirelessClientStream> attach(
        std::wstring_view device_id, CapturePreferences preferences);
    [[nodiscard]] MediaCastCommand take_media_command();
    bool update_media_playback(std::uint64_t command_id, double duration,
        double position, double rate,
        wireless::MediaPlaybackState state = wireless::MediaPlaybackState::Unknown) noexcept;
    bool request_media_stop() noexcept;
    [[nodiscard]] std::shared_ptr<const WirelessMusicSnapshot> music(
        std::wstring_view device_id) const;
    bool request_music_control(std::wstring_view device_id, std::uint64_t generation,
        wireless::MusicControlCommand command);

private:
    friend struct WirelessReceiverHubTestAccess;
    mutable std::mutex lifecycle_mutex_;
    mutable std::mutex mutex_;
    mutable std::mutex pipe_write_mutex_;
    mutable std::mutex playback_mutex_;
    std::condition_variable_any playback_condition_;
    std::map<std::wstring, std::shared_ptr<WirelessClientStream>, std::less<>> clients_;
    std::wstring receiver_name_;
    std::wstring host_path_;
    std::wstring pipe_name_;
    std::wstring stop_event_name_;
    std::jthread worker_;
    std::jthread playback_worker_;
    ScopedHandle pipe_;
    ScopedHandle stop_event_;
    ScopedHandle process_;
    std::atomic_bool stopping_{};
    std::atomic_bool ready_{};
    std::atomic_bool dlna_failed_{};
    std::atomic_bool pipe_disconnected_{};
    detail::MediaCommandQueue media_commands_;
    struct MusicSession {
        std::uint64_t wire_generation{};
        std::shared_ptr<const WirelessMusicSnapshot> snapshot;
    };
    std::map<std::wstring, MusicSession, std::less<>> music_sessions_;
    std::deque<wireless::MessageHeader> music_requests_;
    void update_music(const wireless::MessageHeader& header,
        const std::vector<std::uint8_t>& payload);
    struct PlaybackUpdate {
        std::uint64_t command_id{};
        double duration{};
        double position{};
        double rate{};
        wireless::MediaPlaybackState state{};
        bool pending{};
        bool stop_requested{};
        std::uint64_t stop_command_id{};
        std::uint64_t stopped_command_id{};
    } playback_update_;

    void stop_locked() noexcept;
    void run(std::stop_token stop_token) noexcept;
    void run_playback_writer(std::stop_token stop_token) noexcept;
    void handle_message(const wireless::MessageHeader& header,
        const std::vector<std::uint8_t>& payload);
    [[nodiscard]] std::shared_ptr<WirelessClientStream> get_or_create(
        const wireless::MessageHeader& header, bool mark_connected);
    [[nodiscard]] std::shared_ptr<WirelessClientStream> find_connected(
        const wireless::MessageHeader& header) const;
    void mark_all_disconnected() noexcept;
};

} // namespace iPhoneMirror::capture
