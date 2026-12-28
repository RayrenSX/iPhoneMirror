#pragma once

#include <cstddef>
#include <cstdint>

namespace iPhoneMirror::wireless {

inline constexpr std::uint32_t IpcMagic = 0x50414D49U; // IMAP
inline constexpr std::uint16_t IpcVersion = 8;
inline constexpr std::uint32_t MaxPayloadBytes = 64U * 1024U * 1024U;
// Ready remains usable for AirPlay; this bit reports a degraded DLNA service.
inline constexpr std::uint32_t ReadyDlnaFailed = 1U;
inline constexpr std::size_t DeviceIdBytes = 64;
inline constexpr std::size_t DeviceNameBytes = 128;
inline constexpr std::size_t ProductTypeBytes = 64;
inline constexpr std::size_t OsVersionBytes = 32;

enum class MessageType : std::uint16_t {
    Ready = 1,
    Connected = 2,
    Disconnected = 3,
    Video = 4,
    Audio = 5,
    Log = 6,
    DeviceInfo = 7,
    MediaPlay = 8,
    MediaStop = 9,
    PlaybackState = 10,
    MediaPause = 11,
    MediaResume = 12,
    MediaSeek = 13,
    MediaStopRequest = 14,
    MediaVolume = 15,
    MirrorState = 16,
    MirrorGeometry = 17,
    MusicMetadata = 18,
    MusicArtwork = 19,
    MusicControlAvailability = 20,
    MusicControlRequest = 21,
};

// Music messages identify the audio sender in device_id and its session in
// media_command_id. Metadata is title then artist (UTF-8 byte lengths in
// stride[0..1]); its reserved word is the session-local track number (0 if unknown).
// Artwork is a JPEG/PNG or empty to remove it. Availability
// carries MusicControlFlags in reserved; a request carries a MusicControlCommand instead.
inline constexpr std::size_t MaxMusicTextBytes = 4096;
inline constexpr std::size_t MaxMusicArtworkBytes = 2U * 1024U * 1024U;
inline constexpr std::uint32_t MusicCanControl = 1, MusicPlaybackKnown = 2, MusicPaused = 4;
inline constexpr std::uint32_t MusicControlFlags = MusicCanControl | MusicPlaybackKnown | MusicPaused;
enum class MusicControlCommand : std::uint32_t { Previous = 1, PlayPause = 2, Next = 3, Play = 4, Pause = 5 };

// MirrorState carries this value in reserved. MirrorGeometry carries output
// dimensions in width/height and source dimensions in stride[0]/stride[1].
enum class MirrorSenderState : std::uint32_t {
    Active = 0,
    Paused = 1,
    Reconnecting = 2,
};

// PlaybackState carries this in reserved; values match the public Core enum.
enum class MediaPlaybackState : std::uint32_t {
    Unknown = 0,
    Playing = 1,
    Paused = 2,
    Loading = 3,
    Stopped = 4,
    Failed = 5,
    Completed = 6,
};

// MediaVolume uses the header's reserved word as an explicit routing tag. A
// mirrored AirPlay stream must carry a device id and never enter the logical
// URL-cast command queue; URL-cast controls must not be applied to a mirror.
// MediaPlay reuses only the two mute bits so a renderer can start muted without
// briefly exposing audio at the stored base volume.
enum class MediaVolumeTarget : std::uint32_t {
    MirroredStream = 1,
    MediaCast = 2,
};

inline constexpr std::uint32_t MediaVolumeTargetMask = 0x000000ffU;
inline constexpr std::uint32_t MediaVolumeMuteSpecified = 0x00000100U;
inline constexpr std::uint32_t MediaVolumeMuted = 0x00000200U;
inline constexpr std::uint32_t MediaPlayAllowedMask =
    MediaVolumeMuteSpecified | MediaVolumeMuted;
inline constexpr std::uint32_t MediaVolumeAllowedMask =
    MediaVolumeTargetMask | MediaVolumeMuteSpecified | MediaVolumeMuted;

#pragma pack(push, 1)
struct MessageHeader {
    std::uint32_t magic{IpcMagic};
    std::uint16_t version{IpcVersion};
    MessageType type{MessageType::Ready};
    std::uint32_t payload_size{};
    std::uint32_t width{};
    std::uint32_t height{};
    std::uint32_t stride[3]{};
    std::uint32_t plane_size[3]{};
    std::uint32_t sample_rate{};
    std::uint16_t channels{};
    std::uint16_t bits_per_sample{};
    std::uint64_t sequence{};
    std::uint64_t media_command_id{};
    double media_duration{};
    double media_position{};
    double media_rate{};
    double media_volume{};
    std::uint32_t reserved{};
    char device_id[DeviceIdBytes]{};
    char device_name[DeviceNameBytes]{};
    char product_type[ProductTypeBytes]{};
    char os_version[OsVersionBytes]{};
};
#pragma pack(pop)

static_assert(sizeof(MessageHeader) == 392);

} // namespace iPhoneMirror::wireless
