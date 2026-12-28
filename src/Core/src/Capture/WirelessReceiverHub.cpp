#include "Capture/WirelessReceiverHub.h"

#include "HostCommon.h"
#include "HttpUrl.h"
#include "Audio/WasapiRenderer.h"
#include "IpcProtocol.h"
#include "Logging.h"
#include "iPhoneMirror/CoreApi.h"

#include <Windows.h>
#include <objbase.h>
#include <sddl.h>

#include <algorithm>
#include <cmath>
#include <emmintrin.h>
#include <filesystem>
#include <format>
#include <iterator>
#include <stdexcept>

namespace {

std::atomic_uint64_t next_wireless_landscape_run{1};
// Host generations restart when the child process is replaced. Tokens exposed
// to the UI stay unique so an old button cannot control a new sender.
std::atomic_uint64_t next_music_revision{1};

HANDLE as_handle(void* value) noexcept { return static_cast<HANDLE>(value); }

class LocalSecurityAttributes final {
public:
    LocalSecurityAttributes() {
        constexpr auto descriptor = L"D:P(A;;GA;;;SY)(A;;GA;;;OW)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(descriptor,
                SDDL_REVISION_1, &descriptor_, nullptr))
            throw std::runtime_error(std::format(
                "Could not create IPC security descriptor: {}", GetLastError()));
        attributes_ = {
            .nLength = sizeof(attributes_),
            .lpSecurityDescriptor = descriptor_,
            .bInheritHandle = FALSE,
        };
    }

    ~LocalSecurityAttributes() { if (descriptor_) LocalFree(descriptor_); }
    LocalSecurityAttributes(const LocalSecurityAttributes&) = delete;
    LocalSecurityAttributes& operator=(const LocalSecurityAttributes&) = delete;

    SECURITY_ATTRIBUTES* get() noexcept { return &attributes_; }

private:
    PSECURITY_DESCRIPTOR descriptor_{};
    SECURITY_ATTRIBUTES attributes_{};
};

std::wstring unique_ipc_suffix() {
    GUID value{};
    if (FAILED(CoCreateGuid(&value)))
        throw std::runtime_error("Could not generate an AirPlay IPC nonce");
    wchar_t text[40]{};
    if (StringFromGUID2(value, text, static_cast<int>(std::size(text))) == 0)
        throw std::runtime_error("Could not format an AirPlay IPC nonce");
    return std::format(L"{}-{}", GetCurrentProcessId(), text);
}


bool write_all(HANDLE pipe, const void* source, std::size_t size) noexcept {
    const auto* bytes = static_cast<const std::uint8_t*>(source);
    while (size != 0) {
        DWORD written{};
        const auto request = static_cast<DWORD>(std::min<std::size_t>(size, 1024U * 1024U));
        if (!WriteFile(pipe, bytes, request, &written, nullptr) || written == 0) return false;
        bytes += written;
        size -= written;
    }
    return true;
}

bool connect_expected_client(HANDLE pipe, DWORD expected_process_id,
    std::stop_token stop_token) {
    while (!stop_token.stop_requested()) {
        const auto connected = ConnectNamedPipe(pipe, nullptr) != FALSE ||
            GetLastError() == ERROR_PIPE_CONNECTED;
        if (!connected) return false;

        ULONG client_process_id{};
        if (GetNamedPipeClientProcessId(pipe, &client_process_id) &&
            client_process_id == expected_process_id)
            return true;

        iPhoneMirror::logging::write(std::format(
            "wireless_hub rejected pipe client pid={} expected={}",
            client_process_id, expected_process_id));
        DisconnectNamedPipe(pipe);
    }
    return false;
}

std::wstring quote_argument(std::wstring_view value) {
    std::wstring quoted{L"\""};
    std::size_t slashes{};
    for (const auto character : value) {
        if (character == L'\\') {
            ++slashes;
            continue;
        }
        if (character == L'\"') {
            quoted.append(slashes * 2 + 1, L'\\');
            quoted.push_back(L'\"');
            slashes = 0;
            continue;
        }
        quoted.append(slashes, L'\\');
        slashes = 0;
        quoted.push_back(character);
    }
    quoted.append(slashes * 2, L'\\');
    quoted.push_back(L'\"');
    return quoted;
}

std::wstring widen(std::string_view text) {
    if (text.empty()) return {};
    const auto length = MultiByteToWideChar(CP_UTF8, 0, text.data(),
        static_cast<int>(text.size()), nullptr, 0);
    if (length <= 0) return {};
    std::wstring result(static_cast<std::size_t>(length), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, text.data(), static_cast<int>(text.size()),
        result.data(), length);
    return result;
}

std::string narrow(std::wstring_view text) {
    if (text.empty()) return {};
    const auto length = WideCharToMultiByte(CP_UTF8, 0, text.data(),
        static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
    if (length <= 0) return {};
    std::string result(static_cast<std::size_t>(length), '\0');
    WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()),
        result.data(), length, nullptr, nullptr);
    return result;
}

std::string anonymous_label(std::wstring_view text) {
    return iPhoneMirror::logging::fingerprint(narrow(text));
}

template <std::size_t Size>
std::wstring header_text(const char (&value)[Size]) {
    return widen(std::string_view(value, strnlen_s(value, Size)));
}

} // namespace

namespace iPhoneMirror::capture {

// read_all is shared via HostCommon.h; pull it into this namespace so the
// existing unqualified call sites resolve to host_common::read_all.
using iPhoneMirror::host_common::read_all;

void HandleDeleter::operator()(void* handle) const noexcept {
    if (handle) CloseHandle(handle);
}

namespace detail {

bool convert_i420_to_nv12(const wireless::MessageHeader& header,
    std::span<const std::uint8_t> payload, std::vector<std::uint8_t>& destination,
    std::int32_t& destination_stride) noexcept {
    if (header.width == 0 || header.height == 0 || header.width > 8192 ||
        header.height > 8192 || header.stride[0] < header.width) return false;
    const auto chroma_width = (header.width + 1U) / 2U;
    const auto chroma_height = (header.height + 1U) / 2U;
    if (header.stride[1] < chroma_width || header.stride[2] < chroma_width ||
        header.plane_size[0] < static_cast<std::uint64_t>(header.stride[0]) * header.height ||
        header.plane_size[1] < static_cast<std::uint64_t>(header.stride[1]) * chroma_height ||
        header.plane_size[2] < static_cast<std::uint64_t>(header.stride[2]) * chroma_height)
        return false;
    const auto total = static_cast<std::uint64_t>(header.plane_size[0]) +
        header.plane_size[1] + header.plane_size[2];
    if (total > payload.size()) return false;

    const auto stride = static_cast<std::size_t>((header.width + 1U) & ~1U);
    const auto y_bytes = stride * header.height;
    try {
        destination.assign(y_bytes + stride * chroma_height, 0);
    } catch (...) {
        return false;
    }
    destination_stride = static_cast<std::int32_t>(stride);

    const auto* y_plane = payload.data();
    const auto* u_plane = y_plane + header.plane_size[0];
    const auto* v_plane = u_plane + header.plane_size[1];
    if (header.stride[0] == stride && header.width == stride) {
        std::copy_n(y_plane, y_bytes, destination.data());
    } else {
        for (std::uint32_t row = 0; row < header.height; ++row)
            std::copy_n(y_plane + static_cast<std::size_t>(row) * header.stride[0],
                header.width, destination.data() + static_cast<std::size_t>(row) * stride);
    }

    const auto interleave_chroma = [](const std::uint8_t* source_u, const std::uint8_t* source_v,
        std::uint8_t* output, std::size_t samples) {
        // SSE2 is part of the Windows x64 baseline. Padded rows are processed
        // separately so neither the vector loads nor the tail include padding.
        std::size_t column{};
        for (; column + 16U <= samples; column += 16U) {
            const auto u = _mm_loadu_si128(reinterpret_cast<const __m128i*>(source_u + column));
            const auto v = _mm_loadu_si128(reinterpret_cast<const __m128i*>(source_v + column));
            _mm_storeu_si128(reinterpret_cast<__m128i*>(output + column * 2U), _mm_unpacklo_epi8(u, v));
            _mm_storeu_si128(reinterpret_cast<__m128i*>(output + column * 2U + 16U), _mm_unpackhi_epi8(u, v));
        }
        for (; column < samples; ++column) {
            output[column * 2U] = source_u[column];
            output[column * 2U + 1U] = source_v[column];
        }
    };
    auto* uv = destination.data() + y_bytes;
    if (header.stride[1] == chroma_width && header.stride[2] == chroma_width) {
        interleave_chroma(u_plane, v_plane, uv, static_cast<std::size_t>(chroma_width) * chroma_height);
    } else {
        for (std::uint32_t row = 0; row < chroma_height; ++row)
            interleave_chroma(u_plane + static_cast<std::size_t>(row) * header.stride[1],
                v_plane + static_cast<std::size_t>(row) * header.stride[2],
                uv + static_cast<std::size_t>(row) * stride, chroma_width);
    }
    return true;
}

bool is_valid_pcm_audio(const wireless::MessageHeader& header,
    std::span<const std::uint8_t> payload) noexcept {
    return !payload.empty() && header.bits_per_sample == 16 &&
        header.channels != 0 && header.channels <= 8 &&
        header.sample_rate >= 8000 && header.sample_rate <= 192000 &&
        payload.size() % (static_cast<std::size_t>(header.channels) * 2U) == 0;
}

void MediaCommandQueue::reset() noexcept {
    commands_.clear();
    latest_id_ = 0;
}

bool MediaCommandQueue::push(MediaCastCommand command) {
    if (command.id == 0 || command.id <= latest_id_) return false;
    latest_id_ = command.id;
    if (command.type == MediaCastCommandType::Volume) {
        auto coalesce_begin = commands_.begin();
        const auto boundary = std::ranges::find_if(
            commands_.rbegin(), commands_.rend(), [](const auto& queued) {
                return queued.type == MediaCastCommandType::Play ||
                    queued.type == MediaCastCommandType::Stop;
            });
        if (boundary != commands_.rend()) coalesce_begin = boundary.base();
        for (auto position = coalesce_begin; position != commands_.end();) {
            if (position->type == MediaCastCommandType::Volume) {
                if ((command.flags & static_cast<std::uint32_t>(
                        iPhoneMirror::MediaCastFlags::MuteSpecified)) == 0 &&
                    (position->flags & static_cast<std::uint32_t>(
                        iPhoneMirror::MediaCastFlags::MuteSpecified)) != 0) {
                    command.flags |= position->flags &
                        (static_cast<std::uint32_t>(
                            iPhoneMirror::MediaCastFlags::MuteSpecified) |
                         static_cast<std::uint32_t>(
                            iPhoneMirror::MediaCastFlags::Muted));
                }
                position = commands_.erase(position);
            } else {
                ++position;
            }
        }
    }
    if (commands_.size() >= MaxPendingCommands) {
        const auto expendable = std::ranges::find_if(commands_, [](const auto& queued) {
            return queued.type == MediaCastCommandType::Pause ||
                queued.type == MediaCastCommandType::Resume ||
                queued.type == MediaCastCommandType::Seek ||
                queued.type == MediaCastCommandType::Volume;
        });
        if (expendable != commands_.end()) commands_.erase(expendable);
        else commands_.pop_front();
    }
    commands_.push_back(std::move(command));
    return true;
}

MediaCastCommand MediaCommandQueue::pop() {
    if (commands_.empty()) return {};
    auto command = std::move(commands_.front());
    commands_.pop_front();
    return command;
}

std::uint64_t MediaCommandQueue::latest_id() const noexcept { return latest_id_; }

std::size_t MediaCommandQueue::size() const noexcept { return commands_.size(); }

} // namespace detail

WirelessClientStream::WirelessClientStream(std::wstring id, std::wstring name)
    : id_(std::move(id)), name_(std::move(name)) {
    snapshot_.state = State::WaitingForDevice;
    snapshot_.message = L"AirPlay client discovered";
}

WirelessClientStream::~WirelessClientStream() { stop_audio_renderer(); }

void WirelessClientStream::set_identity(std::wstring name, bool connected) {
    bool changed_connection{};
    {
        std::scoped_lock lock(mutex_);
        if (!name.empty()) name_ = std::move(name);
        changed_connection = connected_ != connected;
        connected_ = connected;
        if (changed_connection) {
            // A new sender connection must establish its own rectangular
            // reference. Subscriber reattachment does not enter this path.
            screen_content_geometry_.reset();
            landscape_run_ = 0;
            if (!connected) {
                product_type_.clear();
                os_version_.clear();
                screen_content_geometry_.configure(0, 0);
            }
        }
        if (changed_connection || !connected) {
            snapshot_.state = connected ? State::Handshaking : State::Stopped;
            snapshot_.message = connected ? L"AirPlay connected: " + name_
                                          : L"AirPlay disconnected";
        }
    }
    if (!connected) clear_media();
}

void WirelessClientStream::set_metadata(
    std::wstring product_type, std::wstring os_version) {
    std::scoped_lock lock(mutex_);
    if (!product_type.empty()) product_type_ = std::move(product_type);
    if (!os_version.empty()) os_version_ = std::move(os_version);
    const auto* display = devices::find_apple_display(product_type_);
    // Unknown models (including the synthetic CoreDevice external source)
    // never enable screen-content normalization. Repeated metadata for the
    // same known panel preserves the stream's established reference.
    using Source = media::ScreenContentGeometry::Source;
    screen_content_geometry_.configure(display ? display->width : 0,
        display ? display->height : 0, product_type_ == L"iPhone19,4" ? Source::AirPlayDuo : Source::AirPlay);
    if (display)
        logging::write(std::format("wireless_display_catalog model={} panel={}x{} long_edge={}",
            narrow(product_type_), display->width, display->height, display->height));
}

void WirelessClientStream::set_mirror_state(wireless::MirrorSenderState state) {
    std::scoped_lock lock(mutex_);
    if (!connected_) return;
    if (state == wireless::MirrorSenderState::Reconnecting) landscape_run_ = 0;
    mirror_state_ = state;
    if (latest_frame_) snapshot_.state = State::Streaming;
    snapshot_.message = state == wireless::MirrorSenderState::Paused
        ? L"AirPlay video paused" : state == wireless::MirrorSenderState::Reconnecting
        ? L"AirPlay video reconnecting" : L"Wireless mirroring";
    fps_sample_time_ = std::chrono::steady_clock::now();
    fps_sample_frames_ = snapshot_.video_frames;
    snapshot_.fps = 0;
}

void WirelessClientStream::set_mirror_geometry(const wireless::MessageHeader& header) {
    if (header.width == 0 || header.height == 0 || header.width > 16384 ||
        header.height > 16384 || header.stride[0] == 0 || header.stride[1] == 0 ||
        header.stride[0] > 16384 || header.stride[1] > 16384) return;
    std::scoped_lock lock(mutex_);
    if (!connected_) return;
    source_width_ = header.stride[0]; source_height_ = header.stride[1];
    output_width_ = header.width; output_height_ = header.height;
    // Retain decoded dimensions and pixels until a new decoded frame arrives.
    logging::write(std::format("wireless_geometry device_fp={} source={}x{} output={}x{}",
        anonymous_label(id_), source_width_, source_height_, output_width_, output_height_));
}

WirelessDeviceSnapshot WirelessClientStream::device() const {
    std::scoped_lock lock(mutex_);
    return {
        .id = id_,
        .name = name_,
        .product_type = product_type_,
        .os_version = os_version_,
    };
}

bool WirelessClientStream::connected() const {
    std::scoped_lock lock(mutex_);
    return connected_;
}

void WirelessClientStream::attach(CapturePreferences preferences) {
    bool reset_video{};
    {
        std::scoped_lock lock(mutex_);
        reset_video = attachments_ == 0;
        ++attachments_;
        if (!connected_ || !latest_frame_) {
            snapshot_.state = connected_ ? State::Handshaking : State::WaitingForDevice;
            snapshot_.message = connected_ ? L"AirPlay connected: " + name_
                                           : L"Waiting for AirPlay device";
        }
    }
    if (reset_video) reset_video_for_attach();
    set_target_fps(preferences.target_fps);
    set_audio_volume(preferences.audio_volume);
    set_audio_enabled(preferences.play_audio);
}

void WirelessClientStream::reset_video_for_attach() noexcept {
    std::scoped_lock lock(mutex_);
    // A local capture-session recovery must not blank an otherwise live
    // AirPlay connection. Keep the last decoded frame visible while the
    // subscriber is re-attached; the next frame will replace it and the
    // format-change path below will clear it only when geometry really changes.
    // This is deliberately different from a new device connection, where no
    // frame exists yet and the counters should start from zero.
    if (!latest_frame_) {
        snapshot_.width = snapshot_.height = 0;
        snapshot_.fps = snapshot_.latency_ms = 0;
        snapshot_.video_frames = snapshot_.audio_packets = 0;
        snapshot_.audio_sample_rate = snapshot_.audio_channels = 0;
    }
    started_at_ = std::chrono::steady_clock::now();
    fps_sample_time_ = started_at_;
    fps_sample_frames_ = snapshot_.video_frames;
}

void WirelessClientStream::detach() noexcept {
    bool stop_audio{};
    {
        std::scoped_lock lock(mutex_);
        if (attachments_ != 0) --attachments_;
        stop_audio = attachments_ == 0;
    }
    if (stop_audio) stop_audio_renderer();
}

Snapshot WirelessClientStream::snapshot() const {
    return snapshot_at(std::chrono::steady_clock::now());
}

Snapshot WirelessClientStream::snapshot_at(std::chrono::steady_clock::time_point now) const {
    std::scoped_lock lock(mutex_);
    auto result = snapshot_;
    if (connected_ && latest_frame_ &&
        mirror_state_ == wireless::MirrorSenderState::Active &&
        now - latest_frame_->received_at >= std::chrono::seconds(5)) {
        result.fps = 0;
        result.message = L"AirPlay video stalled";
    }
    return result;
}

std::int64_t WirelessClientStream::latest_frame_timestamp() const {
    std::scoped_lock lock(mutex_);
    return latest_frame_ ? latest_frame_->timestamp_100ns : 0;
}

std::shared_ptr<const media::DecodedFrame> WirelessClientStream::latest_frame() const {
    std::scoped_lock lock(mutex_);
    return latest_frame_;
}

std::shared_ptr<const media::DecodedFrame> WirelessClientStream::next_render_frame() {
    std::uint32_t delay{};
    if (sync_audio_preview_.load(std::memory_order_relaxed) &&
        play_audio_.load(std::memory_order_relaxed) && effective_audio_volume() > 0) {
        std::scoped_lock lock(audio_mutex_);
        if (audio_renderer_) delay = audio_renderer_->preview_delay_ms();
    }
    std::scoped_lock lock(mutex_);
    return preview_audio_sync_.select(latest_frame_, delay);
}

std::shared_ptr<const AudioPacket> WirelessClientStream::next_audio_packet(
    std::uint64_t after_sequence) const {
    std::scoped_lock lock(audio_mutex_);
    const auto found = std::find_if(audio_output_queue_.begin(),
        audio_output_queue_.end(), [after_sequence](const auto& packet) {
            return packet && packet->sequence > after_sequence;
        });
    return found == audio_output_queue_.end() ? nullptr : *found;
}

void WirelessClientStream::set_audio_enabled(bool enabled) noexcept {
    play_audio_.store(enabled, std::memory_order_relaxed);
    std::scoped_lock lock(audio_mutex_);
    if (audio_renderer_) audio_renderer_->set_enabled(enabled);
}

void WirelessClientStream::set_audio_playback_preferences(std::uint32_t buffer, bool sync) {
    {
        std::scoped_lock lock(audio_mutex_);
        audio_buffer_ = buffer;
        if (audio_renderer_) audio_renderer_->set_buffer(static_cast<audio::PlaybackBuffer>(buffer));
    }
    std::scoped_lock lock(mutex_);
    sync_audio_preview_.store(sync, std::memory_order_relaxed);
    if (!sync) preview_audio_sync_.clear();
}

void WirelessClientStream::set_audio_volume(float volume) noexcept {
    if (!std::isfinite(volume)) return;
    const auto clamped = std::clamp(volume, 0.0F, 1.0F);
    local_audio_volume_.store(clamped, std::memory_order_relaxed);
    std::scoped_lock lock(audio_mutex_);
    if (audio_renderer_) audio_renderer_->set_volume(effective_audio_volume());
}

void WirelessClientStream::set_remote_audio_volume(float volume) noexcept {
    if (!std::isfinite(volume)) return;
    remote_audio_volume_.store(std::clamp(volume, 0.0F, 1.0F),
        std::memory_order_relaxed);
    std::scoped_lock lock(audio_mutex_);
    if (audio_renderer_) audio_renderer_->set_volume(effective_audio_volume());
}

float WirelessClientStream::effective_audio_volume() const noexcept {
    return std::clamp(
        local_audio_volume_.load(std::memory_order_relaxed) *
            remote_audio_volume_.load(std::memory_order_relaxed),
        0.0F, 1.0F);
}

void WirelessClientStream::set_target_fps(std::uint32_t target_fps) noexcept {
    target_fps_.store(target_fps, std::memory_order_relaxed);
}

std::uint32_t WirelessClientStream::target_fps() const noexcept {
    return target_fps_.load(std::memory_order_relaxed);
}

void WirelessClientStream::publish_video(const wireless::MessageHeader& header,
    std::span<const std::uint8_t> payload, bool external, std::optional<unsigned> device_turns) {
    const auto received_at = std::chrono::steady_clock::now();
    auto frame = std::make_shared<media::DecodedFrame>();
    if (!detail::convert_i420_to_nv12(header, payload, frame->nv12, frame->stride)) {
        if (++rejected_video_messages_ == 1)
            logging::write(std::format("wireless_video rejected device_fp={} size={}x{}",
                anonymous_label(id_), header.width, header.height));
        return;
    }
    frame->width = header.width;
    frame->height = header.height;
    frame->pixel_format = media::PixelFormat::Nv12;
    frame->color.primaries = coremedia::ColorPrimaries::Bt709;
    frame->color.transfer = coremedia::TransferFunction::Bt709;
    frame->color.matrix = coremedia::MatrixCoefficients::Bt709;
    // AirPlay screen mirroring publishes full-range I420. Treating these
    // samples as video-range expands light UI grays (for example 243) to 255.
    frame->color.range = coremedia::ColorRange::Full;
    frame->received_at = received_at;
    if (external && device_turns) {
        // CoreDevice's raw built-in panel is ordinarily portrait even when
        // SpringBoard is landscape. Landscape-encoded frames already have
        // landscape pixels; preserve their orientation.
        if (header.width < header.height && !media::detail::rotate_decoded_frame(*frame, *device_turns))
            return;
        if ((frame->width > frame->height) == ((*device_turns & 1U) != 0))
            frame->device_orientation_turns = device_turns;
    }

    std::scoped_lock lock(mutex_);
    // The hub can observe a frame concurrently with a disconnect callback.
    // Re-check the connection while holding the stream lock so a late frame
    // cannot repopulate a device that was just cleared.
    if (!connected_) return;
    frame->timestamp_100ns = std::chrono::duration_cast<std::chrono::nanoseconds>(
        received_at - started_at_).count() / 100;
    // The CoreDevice decoder crops and scales to the device's panel. The
    // AirPlay black-margin detector would mistake legitimate dark content for padding.
    const auto active_content = external ? std::nullopt : screen_content_geometry_.process(*frame);
    // Track orientation on capture so previews cannot miss a brief portrait
    // transition between two landscape frames of the same dimensions.
    if (frame->width < frame->height) {
        landscape_run_ = 0;
    } else if (frame->width > frame->height) {
        if (landscape_run_ == 0)
            landscape_run_ = next_wireless_landscape_run.fetch_add(1, std::memory_order_relaxed);
        frame->wireless_landscape_run = landscape_run_;
    }
    const bool active_content_changed = active_content != active_screen_content_ ||
        (active_content && (active_screen_canvas_width_ != header.width ||
            active_screen_canvas_height_ != header.height));
    if (active_content_changed) {
        // Keep encoded/negotiated geometry separate from the effective pixels
        // published to every preview, export and input-coordinate consumer.
        logging::write(std::format(
            "wireless_active_area device_fp={} active={} decoded={}x{} rect={},{},{}x{} effective={}x{}",
            anonymous_label(id_), active_content.has_value(), header.width, header.height,
            active_content ? active_content->x : 0, active_content ? active_content->y : 0,
            active_content ? active_content->width : header.width,
            active_content ? active_content->height : header.height, frame->width, frame->height));
        active_screen_content_ = active_content;
        active_screen_canvas_width_ = header.width;
        active_screen_canvas_height_ = header.height;
    }
    const bool format_changed = snapshot_.width != 0 && snapshot_.height != 0 &&
        (snapshot_.width != frame->width || snapshot_.height != frame->height);
    if (snapshot_.video_frames == 0 || format_changed) {
        const auto* display = devices::find_apple_display(product_type_);
        const bool panel_pixels = display &&
            ((display->width == frame->width && display->height == frame->height) ||
             (display->width == frame->height && display->height == frame->width));
        logging::write(std::format(
            "wireless_resolution model={} panel={}x{} decoded={}x{} effective={}x{} panel_pixels={} orientation={}",
            narrow(product_type_), display ? display->width : 0, display ? display->height : 0,
            header.width, header.height, frame->width, frame->height, panel_pixels,
            frame->width == frame->height ? "unknown" :
                frame->width > frame->height ? "landscape" : "portrait"));
    }
    if (format_changed) {
        // Replace the retained frame atomically below, so all previews see
        // the new orientation without draining frames with old geometry.
        fps_sample_frames_ = snapshot_.video_frames;
        fps_sample_time_ = received_at;
        logging::write(std::format(
            "wireless_video format_changed device_fp={} from={}x{} to={}x{}",
            anonymous_label(id_), snapshot_.width, snapshot_.height,
            frame->width, frame->height));
    }
    latest_frame_ = frame;
    preview_audio_sync_.publish(frame, sync_audio_preview_.load(std::memory_order_relaxed));
    snapshot_.state = State::Streaming;
    snapshot_.message = L"Wireless mirroring";
    mirror_state_ = wireless::MirrorSenderState::Active;
    snapshot_.width = frame->width;
    snapshot_.height = frame->height;
    ++snapshot_.video_frames;
    const auto elapsed = std::chrono::duration<double>(received_at - fps_sample_time_).count();
    if (elapsed >= 0.5) {
        snapshot_.fps = static_cast<double>(snapshot_.video_frames - fps_sample_frames_) / elapsed;
        fps_sample_frames_ = snapshot_.video_frames;
        fps_sample_time_ = received_at;
    }
    snapshot_.latency_ms = std::chrono::duration<double, std::milli>(
        std::chrono::steady_clock::now() - received_at).count();
    if (snapshot_.video_frames == 1)
        logging::write(std::format("wireless_video published device_fp={} size={}x{} stride={} bytes={}",
            anonymous_label(id_), frame->width, frame->height, frame->stride, frame->nv12.size()));
}

void WirelessClientStream::publish_audio(const wireless::MessageHeader& header,
    std::span<const std::uint8_t> payload) {
    if (!detail::is_valid_pcm_audio(header, payload)) {
        if (++rejected_audio_messages_ == 1)
            logging::write(std::format("wireless_audio rejected device_fp={}",
                anonymous_label(id_)));
        return;
    }
    bool attached{};
    {
        std::scoped_lock lock(mutex_);
        if (!connected_) return;
        attached = attachments_ != 0;
        snapshot_.state = State::Streaming;
        if (mirror_state_ == wireless::MirrorSenderState::Active)
            snapshot_.message = snapshot_.width == 0 || snapshot_.height == 0
                ? L"AirPlay music streaming" : L"Wireless mirroring";
        ++snapshot_.audio_packets;
        snapshot_.audio_sample_rate = header.sample_rate;
        snapshot_.audio_channels = header.channels;
    }
    if (attached) {
        std::scoped_lock lock(audio_mutex_);
        bool has_video{};
        // detach() releases mutex_ before stopping the renderer. Re-check
        // attachments after taking audio_mutex_ to avoid creating a new
        // renderer in the gap between those two operations.
        {
            std::scoped_lock stream_lock(mutex_);
            if (!connected_ || attachments_ == 0) return;
            has_video = latest_frame_ != nullptr;
        }
        auto packet = std::make_shared<AudioPacket>();
        packet->sequence = ++audio_output_sequence_;
        packet->sample_rate = header.sample_rate;
        packet->channels = header.channels;
        packet->bits_per_sample = header.bits_per_sample;
        packet->pcm.assign(payload.begin(), payload.end());
        audio_output_queue_.push_back(std::move(packet));
        while (audio_output_queue_.size() > 256)
            audio_output_queue_.pop_front();
        const auto format_changed = audio_sample_rate_ != header.sample_rate ||
            audio_channels_ != header.channels || audio_bits_ != header.bits_per_sample;
        // Music can queue ahead to absorb network jitter. A live video preview
        // shows the newest frame, so that same audio queue makes speech late.
        // Audio may arrive before the first frame; switch on the next packet.
        if (format_changed || audio_has_video_ != has_video ||
            (!audio_renderer_ && !audio_renderer_failed_)) {
            audio_renderer_.reset();
            audio_renderer_failed_ = false;
            audio_has_video_ = has_video;
            audio_sample_rate_ = header.sample_rate;
            audio_channels_ = header.channels;
            audio_bits_ = header.bits_per_sample;
            coremedia::AudioStreamBasicDescription format{
                .sample_rate = static_cast<double>(header.sample_rate),
                .format_id = 0x6c70636dU,
                .format_flags = 1U << 2U,
                .bytes_per_packet = static_cast<std::uint32_t>(header.channels * 2U),
                .frames_per_packet = 1,
                .bytes_per_frame = static_cast<std::uint32_t>(header.channels * 2U),
                .channels_per_frame = header.channels,
                .bits_per_channel = header.bits_per_sample,
            };
            try {
                audio_renderer_ = std::make_unique<audio::WasapiRenderer>(format,
                    play_audio_.load(std::memory_order_relaxed),
                    effective_audio_volume(),
                    has_video ? audio::WasapiBufferingMode::LowLatency :
                                audio::WasapiBufferingMode::NetworkJitter,
                    static_cast<audio::PlaybackBuffer>(audio_buffer_));
            } catch (const std::exception& error) {
                audio_renderer_failed_ = true;
                logging::write(std::format("wireless audio playback disabled for device_fp={}: {}",
                    anonymous_label(id_), error.what()));
            }
        }
        if (audio_renderer_) audio_renderer_->enqueue(payload);
    }
}

void WirelessClientStream::clear_media() noexcept {
    {
        std::scoped_lock lock(mutex_);
        latest_frame_.reset();
        preview_audio_sync_.clear();
        snapshot_.width = snapshot_.height = 0;
        screen_content_geometry_.reset();
        if (active_screen_content_) {
            try {
                logging::write(std::format(
                    "wireless_active_area device_fp={} active=false reason=disconnected",
                    anonymous_label(id_)));
            } catch (...) {
                // Best-effort diagnostics must never interrupt disconnect cleanup.
            }
            active_screen_content_.reset();
        }
        active_screen_canvas_width_ = active_screen_canvas_height_ = 0;
        mirror_state_ = wireless::MirrorSenderState::Active;
        source_width_ = source_height_ = output_width_ = output_height_ = 0;
        snapshot_.fps = snapshot_.latency_ms = 0;
        snapshot_.audio_sample_rate = snapshot_.audio_channels = 0;
    }
    remote_audio_volume_.store(1.0F, std::memory_order_relaxed);
    stop_audio_renderer();
}

void WirelessClientStream::stop_audio_renderer() noexcept {
    std::unique_ptr<audio::WasapiRenderer> renderer;
    {
        std::scoped_lock lock(audio_mutex_);
        renderer = std::move(audio_renderer_);
        audio_output_queue_.clear();
        audio_sample_rate_ = 0;
        audio_channels_ = audio_bits_ = 0;
        audio_has_video_ = false;
        audio_renderer_failed_ = false;
    }
    renderer.reset();
}

WirelessReceiverHub::~WirelessReceiverHub() { stop(); }

void WirelessReceiverHub::start(std::wstring receiver_name, std::wstring host_path,
    std::uint32_t width, std::uint32_t height, std::uint32_t frame_rate,
    std::uint32_t raop_port, bool media_only, std::wstring uxplay_path) {
    if (!valid_raop_port(raop_port, media_only))
        throw std::invalid_argument("Invalid RAOP port or conflict with AirPlay/DLNA port");
    std::scoped_lock lifecycle_lock(lifecycle_mutex_);
    // A crashed host leaves a signaled process handle and a joinable reader
    // thread behind. Reap that stale state before starting its replacement.
    if (process_ && (WaitForSingleObject(as_handle(process_.get()), 0) != WAIT_TIMEOUT ||
            pipe_disconnected_.load(std::memory_order_acquire)))
        stop_locked();
    if (worker_.joinable() || playback_worker_.joinable() || process_) return;
    if (!std::filesystem::is_regular_file(host_path))
        throw std::runtime_error("wireless host executable is missing");
    receiver_name_ = std::move(receiver_name);
    host_path_ = std::move(host_path);
    {
        std::scoped_lock lock(mutex_);
        media_commands_.reset();
    }
    const auto suffix = unique_ipc_suffix();
    pipe_name_ = L"\\\\.\\pipe\\iPhoneMirror-AirPlay-Hub-" + suffix;
    stop_event_name_ = L"Local\\iPhoneMirror-AirPlay-Hub-Stop-" + suffix;

    LocalSecurityAttributes security;
    const auto pipe = CreateNamedPipeW(pipe_name_.c_str(),
        PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE,
        PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
        1, 64U * 1024U, 8U * 1024U * 1024U,
        0, security.get());
    if (pipe == INVALID_HANDLE_VALUE)
        throw std::runtime_error(std::format("CreateNamedPipe failed: {}", GetLastError()));
    pipe_.reset(pipe);
    SetLastError(ERROR_SUCCESS);
    const auto stop_event = CreateEventW(security.get(), TRUE, FALSE, stop_event_name_.c_str());
    const auto stop_event_error = GetLastError();
    if (!stop_event) {
        pipe_.reset();
        throw std::runtime_error(std::format("CreateEvent failed: {}", stop_event_error));
    }
    if (stop_event_error == ERROR_ALREADY_EXISTS) {
        CloseHandle(stop_event);
        pipe_.reset();
        throw std::runtime_error("AirPlay stop event name was already claimed");
    }
    stop_event_.reset(stop_event);

    auto command = quote_argument(host_path_) + L" --pipe " + quote_argument(pipe_name_) +
        L" --stop-event " + quote_argument(stop_event_name_) + L" --name " +
        quote_argument(receiver_name_) + L" --parent-pid " + std::to_wstring(GetCurrentProcessId()) +
        L" --width " + std::to_wstring(width) + L" --height " + std::to_wstring(height) +
        L" --fps " + std::to_wstring(frame_rate) +
        (media_only ? L" --mode media --raop-port " : L" --mode mirror --raop-port ") +
        std::to_wstring(raop_port) +
        (media_only ? L" --airplay-port 7011 --dlna-port 8090" : L" --airplay-port 7001");
    if (!uxplay_path.empty()) command += L" --uxplay " + quote_argument(uxplay_path);
    STARTUPINFOW startup{.cb = sizeof(startup)};
    PROCESS_INFORMATION process{};
    const auto working_directory = std::filesystem::path(host_path_).parent_path().wstring();
    if (!CreateProcessW(host_path_.c_str(), command.data(), nullptr, nullptr, FALSE,
            CREATE_NO_WINDOW, nullptr, working_directory.c_str(), &startup, &process)) {
        stop_event_.reset();
        pipe_.reset();
        throw std::runtime_error(std::format("CreateProcess for wireless host failed: {}",
            GetLastError()));
    }
    CloseHandle(process.hThread);
    process_.reset(process.hProcess);
    stopping_.store(false, std::memory_order_release);
    ready_.store(false, std::memory_order_release);
    pipe_disconnected_.store(false, std::memory_order_release);
    {
        std::scoped_lock lock(playback_mutex_);
        playback_update_ = {};
        music_requests_.clear();
    }
    try {
        logging::write(std::format(
            "wireless_hub host_started pid={} receiver_fp={} capability={}x{}@{} "
            "mode={} raop_port={} host_file={}", process.dwProcessId,
            anonymous_label(receiver_name_), width, height, frame_rate,
            media_only ? "media" : "mirror", raop_port,
            narrow(std::filesystem::path(host_path_).filename().wstring())));
        worker_ = std::jthread([this](std::stop_token token) { run(token); });
        playback_worker_ = std::jthread(
            [this](std::stop_token token) { run_playback_writer(token); });
    } catch (...) {
        stop_locked();
        throw;
    }
}

void WirelessReceiverHub::stop() noexcept {
    std::scoped_lock lifecycle_lock(lifecycle_mutex_);
    stop_locked();
}

void WirelessReceiverHub::stop_locked() noexcept {
    if (!worker_.joinable() && !playback_worker_.joinable() && !process_) return;
    stopping_.store(true, std::memory_order_release);
    ready_.store(false, std::memory_order_release);
    if (stop_event_) SetEvent(as_handle(stop_event_.get()));
    if (playback_worker_.joinable()) {
        playback_worker_.request_stop();
        CancelSynchronousIo(playback_worker_.native_handle());
    }
    playback_condition_.notify_all();
    if (pipe_) {
        CancelIoEx(as_handle(pipe_.get()), nullptr);
        DisconnectNamedPipe(as_handle(pipe_.get()));
    }
    if (worker_.joinable()) {
        worker_.request_stop();
        worker_.join();
    }
    if (playback_worker_.joinable()) playback_worker_.join();
    if (process_) {
        if (WaitForSingleObject(as_handle(process_.get()), 3000) == WAIT_TIMEOUT) {
            TerminateProcess(as_handle(process_.get()), 1);
            WaitForSingleObject(as_handle(process_.get()), 1000);
        }
        process_.reset();
    }
    stop_event_.reset();
    pipe_.reset();
    mark_all_disconnected();
    logging::write("wireless_hub stopped");
}

bool WirelessReceiverHub::running() const noexcept {
    std::scoped_lock lifecycle_lock(lifecycle_mutex_);
    return process_ && !pipe_disconnected_.load(std::memory_order_acquire) &&
        WaitForSingleObject(as_handle(process_.get()), 0) == WAIT_TIMEOUT;
}

bool WirelessReceiverHub::ready() const noexcept {
    return ready_.load(std::memory_order_acquire);
}

std::vector<WirelessDeviceSnapshot> WirelessReceiverHub::devices() const {
    std::vector<std::shared_ptr<WirelessClientStream>> streams;
    {
        std::scoped_lock lock(mutex_);
        for (const auto& [_, stream] : clients_) streams.push_back(stream);
    }
    std::vector<WirelessDeviceSnapshot> result;
    for (const auto& stream : streams)
        if (stream->connected()) result.push_back(stream->device());
    std::ranges::sort(result, {}, &WirelessDeviceSnapshot::name);
    return result;
}

std::shared_ptr<WirelessClientStream> WirelessReceiverHub::attach(
    std::wstring_view device_id, CapturePreferences preferences) {
    std::shared_ptr<WirelessClientStream> stream;
    {
        std::scoped_lock lock(mutex_);
        const auto found = clients_.find(device_id);
        if (found == clients_.end() || !found->second->connected())
            throw std::runtime_error("AirPlay device is no longer connected");
        stream = found->second;
    }
    stream->attach(preferences);
    return stream;
}

MediaCastCommand WirelessReceiverHub::take_media_command() {
    std::scoped_lock lock(mutex_);
    return media_commands_.pop();
}

std::shared_ptr<const WirelessMusicSnapshot> WirelessReceiverHub::music(
    std::wstring_view device_id) const {
    std::scoped_lock lock(mutex_);
    const auto it = music_sessions_.find(device_id);
    if (it == music_sessions_.end() || !it->second.snapshot) return {};
    const auto client = clients_.find(device_id);
    return client != clients_.end() && client->second->connected()
        ? it->second.snapshot : nullptr;
}

void WirelessReceiverHub::update_music(const wireless::MessageHeader& header,
    const std::vector<std::uint8_t>& payload) {
    using wireless::MessageType;
    const auto id = header_text(header.device_id);
    if (id.empty() || header.media_command_id == 0) return;
    if (header.type == MessageType::MusicMetadata) {
        if (header.stride[0] > wireless::MaxMusicTextBytes ||
            header.stride[1] > wireless::MaxMusicTextBytes ||
            header.stride[0] + header.stride[1] != payload.size()) return;
    } else if (header.type == MessageType::MusicControlAvailability) {
        if ((header.reserved & ~wireless::MusicControlFlags) || !payload.empty()) return;
    } else if (payload.size() > wireless::MaxMusicArtworkBytes) {
        return;
    }

    std::scoped_lock lock(mutex_);
    auto& session = music_sessions_[id];
    if (header.media_command_id < session.wire_generation ||
        (header.media_command_id == session.wire_generation && !session.snapshot)) return;
    // Idle heartbeats wake the pipe writer but do not change the UI snapshot.
    if (header.media_command_id == session.wire_generation && session.snapshot &&
        header.type == MessageType::MusicControlAvailability &&
        session.snapshot->control_flags == header.reserved) return;
    if (header.media_command_id == session.wire_generation && header.type == MessageType::MusicArtwork) {
        const auto& current = session.snapshot->artwork;
        if ((!current && payload.empty()) || (current && *current == payload)) return;
    }
    auto next = std::make_shared<WirelessMusicSnapshot>();
    if (header.media_command_id == session.wire_generation) {
        *next = *session.snapshot;
    } else {
        next->generation = next_music_revision.fetch_add(1);
    }
    next->revision = next_music_revision.fetch_add(1);
    if (header.type == MessageType::MusicMetadata) {
        next->track_number = header.reserved;
        const auto artist = payload.begin() + header.stride[0];
        next->title.assign(payload.begin(), artist);
        next->artist.assign(artist, payload.end());
    } else if (header.type == MessageType::MusicArtwork) {
        next->artwork_revision = next->revision;
        next->artwork = payload.empty() ? nullptr :
            std::make_shared<const std::vector<std::uint8_t>>(payload);
    } else {
        next->control_flags = header.reserved;
    }
    session = {header.media_command_id, std::move(next)};
}

bool WirelessReceiverHub::request_music_control(std::wstring_view device_id,
    std::uint64_t generation, wireless::MusicControlCommand command) {
    if (!generation || command < wireless::MusicControlCommand::Previous ||
        command > wireless::MusicControlCommand::Pause) return false;
    wireless::MessageHeader header{.type = wireless::MessageType::MusicControlRequest};
    {
        std::scoped_lock lock(mutex_, playback_mutex_);
        const auto it = music_sessions_.find(device_id);
        const auto client = clients_.find(device_id);
        if (stopping_.load() || !ready_.load() || music_requests_.size() >= 16 ||
            it == music_sessions_.end() || !it->second.snapshot ||
            it->second.snapshot->generation != generation || !it->second.snapshot->can_control() ||
            client == clients_.end() || !client->second->connected()) return false;
        const auto id = narrow(device_id);
        if (id.empty() || id.size() >= sizeof(header.device_id)) return false;
        std::copy(id.begin(), id.end(), header.device_id);
        header.media_command_id = it->second.wire_generation;
        header.reserved = static_cast<std::uint32_t>(command);
        music_requests_.push_back(header);
    }
    playback_condition_.notify_one();
    return true;
}

bool WirelessReceiverHub::update_media_playback(std::uint64_t command_id,
    double duration, double position, double rate,
    wireless::MediaPlaybackState state) noexcept {
    if (!std::isfinite(duration) || !std::isfinite(position) || !std::isfinite(rate) ||
        command_id == 0 || duration < 0 || position < 0 ||
        static_cast<std::uint32_t>(state) >
            static_cast<std::uint32_t>(wireless::MediaPlaybackState::Completed) ||
        stopping_.load(std::memory_order_acquire) ||
        !ready_.load(std::memory_order_acquire)) return false;
    {
        // The UI publishes twice per second. Keep only the newest snapshot so
        // a stalled receiver can never apply backpressure to the WPF thread.
        // Assign fields individually: a UI stop queues a non-lossy control
        // beside this coalesced state and must not be cleared by the final
        // rate=0 report emitted during local player teardown.
        std::scoped_lock lock(playback_mutex_);
        if (playback_update_.stopped_command_id == command_id) return true;
        playback_update_.command_id = command_id;
        playback_update_.duration = duration;
        playback_update_.position = position;
        playback_update_.rate = rate;
        playback_update_.state = state;
        playback_update_.pending = true;
    }
    playback_condition_.notify_one();
    return true;
}

bool WirelessReceiverHub::request_media_stop() noexcept {
    if (stopping_.load(std::memory_order_acquire) ||
        !ready_.load(std::memory_order_acquire)) {
        logging::write("wireless_hub media_stop_request rejected: host not ready");
        return false;
    }
    std::uint64_t command_id{};
    {
        std::scoped_lock lock(mutex_);
        command_id = media_commands_.latest_id();
    }
    if (command_id == 0) {
        logging::write("wireless_hub media_stop_request rejected: no active command");
        return false;
    }
    {
        std::scoped_lock lock(playback_mutex_);
        playback_update_.stop_requested = true;
        playback_update_.stop_command_id = command_id;
        playback_update_.stopped_command_id = command_id;
        if (playback_update_.pending && playback_update_.command_id == command_id)
            playback_update_.pending = false;
    }
    playback_condition_.notify_one();
    logging::write(std::format(
        "wireless_hub media_stop_request queued command={}", command_id));
    return true;
}

void WirelessReceiverHub::run_playback_writer(std::stop_token stop_token) noexcept {
    while (!stop_token.stop_requested()) {
        PlaybackUpdate update;
        bool send_stop{};
        std::optional<wireless::MessageHeader> music_request;
        {
            std::unique_lock lock(playback_mutex_);
            if (!playback_condition_.wait(lock, stop_token,
                    [this] { return playback_update_.pending ||
                        playback_update_.stop_requested || !music_requests_.empty() ||
                        pipe_disconnected_.load(std::memory_order_acquire); })) break;
            if (pipe_disconnected_.load(std::memory_order_acquire)) break;
            send_stop = playback_update_.stop_requested;
            if (send_stop) {
                update.stop_command_id = playback_update_.stop_command_id;
                playback_update_.stop_requested = false;
            } else if (!music_requests_.empty()) {
                music_request = music_requests_.front();
                music_requests_.pop_front();
            } else {
                update = playback_update_;
                playback_update_.pending = false;
            }
        }

        wireless::MessageHeader header;
        if (music_request) {
            header = *music_request;
        } else if (send_stop) {
            header.type = wireless::MessageType::MediaStopRequest;
            header.media_command_id = update.stop_command_id;
        } else {
            header.type = wireless::MessageType::PlaybackState;
            header.media_command_id = update.command_id;
            header.media_duration = update.duration;
            header.media_position = update.position;
            header.media_rate = update.rate;
            header.reserved = static_cast<std::uint32_t>(update.state);
        }
        std::scoped_lock write_lock(pipe_write_mutex_);
        if (!pipe_ || !write_all(as_handle(pipe_.get()), &header, sizeof(header))) {
            if (!stopping_.load(std::memory_order_acquire))
                logging::write("wireless_hub playback writer disconnected");
            ready_.store(false, std::memory_order_release);
            pipe_disconnected_.store(true, std::memory_order_release);
            playback_condition_.notify_all();
            break;
        }
        if (send_stop) logging::write(std::format(
            "wireless_hub media_stop_request sent command={}",
            update.stop_command_id));
    }
}

void WirelessReceiverHub::run(std::stop_token stop_token) noexcept {
    try {
        const auto pipe = as_handle(pipe_.get());
        const auto expected_process_id = process_ ? GetProcessId(as_handle(process_.get())) : 0;
        const auto connected = expected_process_id != 0 &&
            connect_expected_client(pipe, expected_process_id, stop_token);
        if (!connected) throw std::runtime_error("wireless host could not connect");
        logging::write("wireless_hub pipe_connected");
        while (!stop_token.stop_requested()) {
            wireless::MessageHeader header;
            if (!read_all(pipe, &header, sizeof(header))) break;
            if (header.magic != wireless::IpcMagic || header.version != wireless::IpcVersion ||
                header.payload_size > wireless::MaxPayloadBytes)
                throw std::runtime_error("invalid wireless IPC message");
            std::vector<std::uint8_t> payload(header.payload_size);
            if (!payload.empty() && !read_all(pipe, payload.data(), payload.size())) break;
            handle_message(header, payload);
        }
    } catch (const std::exception& error) {
        if (!stopping_.load(std::memory_order_acquire))
            logging::write(std::format("wireless_hub error: {}", error.what()));
    }
    ready_.store(false, std::memory_order_release);
    pipe_disconnected_.store(true, std::memory_order_release);
    playback_condition_.notify_all();
    if (!stopping_.load(std::memory_order_acquire)) mark_all_disconnected();
}

void WirelessReceiverHub::handle_message(const wireless::MessageHeader& header,
    const std::vector<std::uint8_t>& payload) {
    switch (header.type) {
    case wireless::MessageType::Ready:
        dlna_failed_.store((header.reserved & wireless::ReadyDlnaFailed) != 0);
        ready_.store(true, std::memory_order_release);
        logging::write("wireless_hub ready");
        break;
    case wireless::MessageType::Connected: {
        const auto stream = get_or_create(header, true);
        if (stream) logging::write(std::format(
            "wireless_hub connected id_fp={} name_fp={}",
            anonymous_label(stream->device().id),
            anonymous_label(stream->device().name)));
        break;
    }
    case wireless::MessageType::Disconnected: {
        {
            std::scoped_lock lock(mutex_);
            const auto it = music_sessions_.find(header_text(header.device_id));
            if (it != music_sessions_.end()) {
                if (header.media_command_id && header.media_command_id < it->second.wire_generation)
                    break;
                it->second.snapshot.reset();
            }
        }
        const auto stream = get_or_create(header, false);
        if (stream) {
            auto device = stream->device();
            const auto name = header_text(header.device_name);
            stream->set_identity(name.empty() ? device.name : name, false);
            logging::write(std::format("wireless_hub disconnected id_fp={}",
                anonymous_label(device.id)));
        }
        break;
    }
    case wireless::MessageType::Video:
        if (const auto stream = find_connected(header)) stream->publish_video(header, payload);
        break;
    case wireless::MessageType::MirrorState:
        if (!payload.empty() || header.reserved >
            static_cast<std::uint32_t>(wireless::MirrorSenderState::Reconnecting))
            throw std::runtime_error("invalid mirror state");
        if (const auto stream = find_connected(header))
            stream->set_mirror_state(static_cast<wireless::MirrorSenderState>(header.reserved));
        break;
    case wireless::MessageType::MirrorGeometry:
        if (!payload.empty()) throw std::runtime_error("invalid mirror geometry payload");
        if (const auto stream = find_connected(header)) stream->set_mirror_geometry(header);
        break;
    case wireless::MessageType::Audio:
        // Some RAOP-only senders begin publishing PCM without invoking the
        // wrapper's generic connected callback. A valid media packet still
        // proves that this sender owns a live AirPlay session, so let it create
        // the source card and start the automatic managed capture session.
        if (detail::is_valid_pcm_audio(header, payload)) {
            if (const auto stream = get_or_create(header, true))
                stream->publish_audio(header, payload);
        }
        break;
    case wireless::MessageType::MusicMetadata:
    case wireless::MessageType::MusicArtwork:
    case wireless::MessageType::MusicControlAvailability:
        update_music(header, payload);
        break;
    case wireless::MessageType::Log:
        logging::write("airplay_host: " + std::string(
            reinterpret_cast<const char*>(payload.data()), payload.size()));
        break;
    case wireless::MessageType::DeviceInfo: {
        const auto stream = get_or_create(header, false);
        if (stream) {
            stream->set_metadata(header_text(header.product_type),
                header_text(header.os_version));
            const auto device = stream->device();
            logging::write(std::format(
                "wireless_hub metadata id_fp={} model={} os={}",
                anonymous_label(device.id),
                narrow(device.product_type), narrow(device.os_version)));
        }
        break;
    }
    case wireless::MessageType::MediaPlay: {
        if (header.media_command_id == 0 || payload.empty() ||
            payload.size() > 16U * 1024U ||
            !std::isfinite(header.media_position) || header.media_position < 0 ||
            !std::isfinite(header.media_volume))
            throw std::runtime_error("invalid media play command");
        if ((header.reserved & ~wireless::MediaPlayAllowedMask) != 0 ||
            (header.reserved & wireless::MediaVolumeMuted) != 0 &&
            (header.reserved & wireless::MediaVolumeMuteSpecified) == 0)
            throw std::runtime_error("invalid media play flags");
        const auto encoded_url = std::string_view(
            reinterpret_cast<const char*>(payload.data()), payload.size());
        if (!wireless::is_valid_http_url(encoded_url))
            throw std::runtime_error("media play URL is not HTTP(S)");
        const auto url = widen(encoded_url);
        bool accepted{};
        {
            std::scoped_lock lock(mutex_);
            accepted = media_commands_.push({
                .id = header.media_command_id,
                .type = MediaCastCommandType::Play,
                .flags =
                    (header.reserved & wireless::MediaVolumeMuteSpecified ?
                        static_cast<std::uint32_t>(
                            iPhoneMirror::MediaCastFlags::MuteSpecified) : 0U) |
                    (header.reserved & wireless::MediaVolumeMuted ?
                        static_cast<std::uint32_t>(
                            iPhoneMirror::MediaCastFlags::Muted) : 0U),
                .url = url,
                .duration = std::isfinite(header.media_duration) &&
                    header.media_duration > 0 ? header.media_duration : 0.0,
                .start_position = std::max(0.0, header.media_position),
                .volume = std::clamp(header.media_volume, 0.0, 1.0),
            });
        }
        if (!accepted) {
            logging::write(std::format(
                "wireless_hub media_play ignored stale_command={}",
                header.media_command_id));
            break;
        }
        logging::write(std::format("wireless_hub media_play command={} url_bytes={}",
            header.media_command_id, payload.size()));
        break;
    }
    case wireless::MessageType::MediaStop:
        if (header.media_command_id == 0)
            throw std::runtime_error("invalid media stop command");
        {
            std::scoped_lock lock(mutex_);
            if (!media_commands_.push({
                .id = header.media_command_id,
                .type = MediaCastCommandType::Stop,
            })) break;
        }
        logging::write(std::format("wireless_hub media_stop command={}",
            header.media_command_id));
        break;
    case wireless::MessageType::MediaPause:
    case wireless::MessageType::MediaResume:
    case wireless::MessageType::MediaSeek: {
        if (header.media_command_id == 0 || !payload.empty() ||
            !std::isfinite(header.media_position) || header.media_position < 0)
            throw std::runtime_error("invalid media playback control command");
        const auto type = header.type == wireless::MessageType::MediaPause
            ? MediaCastCommandType::Pause
            : header.type == wireless::MessageType::MediaResume
                ? MediaCastCommandType::Resume
                : MediaCastCommandType::Seek;
        {
            std::scoped_lock lock(mutex_);
            if (!media_commands_.push({
                .id = header.media_command_id,
                .type = type,
                .start_position = header.media_position,
            })) break;
        }
        logging::write(std::format(
            "wireless_hub media_control type={} command={} position={:.3f}",
            static_cast<unsigned>(type), header.media_command_id,
            header.media_position));
        break;
    }
    case wireless::MessageType::MediaVolume: {
        if (header.media_command_id == 0 || !payload.empty() ||
            !std::isfinite(header.media_volume) || header.media_volume < 0.0 ||
            header.media_volume > 1.0)
            throw std::runtime_error("invalid media volume command");
        if ((header.reserved & ~wireless::MediaVolumeAllowedMask) != 0 ||
            (header.reserved & wireless::MediaVolumeMuted) != 0 &&
            (header.reserved & wireless::MediaVolumeMuteSpecified) == 0)
            throw std::runtime_error("invalid media volume flags");
        const auto target = static_cast<wireless::MediaVolumeTarget>(
            header.reserved & wireless::MediaVolumeTargetMask);
        const auto volume_flags = header.reserved &
            (wireless::MediaVolumeMuteSpecified | wireless::MediaVolumeMuted);
        const auto has_device = !header_text(header.device_id).empty();
        if (target == wireless::MediaVolumeTarget::MirroredStream) {
            if (!has_device || volume_flags != 0)
                throw std::runtime_error("mirrored volume is missing device id");
            // Volume may be the first callback for RAOP-only senders. Keep it
            // on a disconnected placeholder until Connected or audio arrives.
            if (const auto stream = get_or_create(header, false))
                stream->set_remote_audio_volume(
                    static_cast<float>(header.media_volume));
            logging::write(std::format(
                "wireless_hub stream_volume command={} value={:.3f}",
                header.media_command_id, header.media_volume));
            break;
        }
        if (target != wireless::MediaVolumeTarget::MediaCast || has_device)
            throw std::runtime_error("invalid media volume target");
        bool accepted{};
        {
            std::scoped_lock lock(mutex_);
            accepted = media_commands_.push({
                .id = header.media_command_id,
                .type = MediaCastCommandType::Volume,
                .flags =
                    (volume_flags & wireless::MediaVolumeMuteSpecified ?
                        static_cast<std::uint32_t>(
                            iPhoneMirror::MediaCastFlags::MuteSpecified) : 0U) |
                    (volume_flags & wireless::MediaVolumeMuted ?
                        static_cast<std::uint32_t>(
                            iPhoneMirror::MediaCastFlags::Muted) : 0U),
                .volume = header.media_volume,
            });
        }
        if (!accepted) break;
        logging::write(std::format(
            "wireless_hub media_volume command={} value={:.3f}",
            header.media_command_id, header.media_volume));
        break;
    }
    case wireless::MessageType::PlaybackState:
        throw std::runtime_error("unexpected playback state from wireless host");
    default:
        throw std::runtime_error("unknown wireless IPC message type");
    }
}

std::shared_ptr<WirelessClientStream> WirelessReceiverHub::get_or_create(
    const wireless::MessageHeader& header, bool mark_connected) {
    auto id = header_text(header.device_id);
    if (id.empty()) {
        logging::write("wireless_hub rejected message without device id");
        return nullptr;
    }
    auto name = header_text(header.device_name);
    std::shared_ptr<WirelessClientStream> stream;
    {
        std::scoped_lock lock(mutex_);
        auto position = clients_.find(id);
        if (position == clients_.end()) {
            // Construct before inserting so a bad_alloc never leaves a null
            // entry that find_connected would later dereference.
            auto created = std::make_shared<WirelessClientStream>(id, name);
            position = clients_.emplace(id, std::move(created)).first;
        }
        stream = position->second;
    }
    if (mark_connected) stream->set_identity(std::move(name), true);
    return stream;
}

std::shared_ptr<WirelessClientStream> WirelessReceiverHub::find_connected(
    const wireless::MessageHeader& header) const {
    const auto id = header_text(header.device_id);
    if (id.empty()) return nullptr;
    std::scoped_lock lock(mutex_);
    const auto found = clients_.find(id);
    if (found == clients_.end() || !found->second->connected()) return nullptr;
    return found->second;
}

void WirelessReceiverHub::mark_all_disconnected() noexcept {
    std::vector<std::shared_ptr<WirelessClientStream>> streams;
    {
        std::scoped_lock lock(mutex_);
        music_sessions_.clear();
        for (const auto& [_, stream] : clients_) streams.push_back(stream);
    }
    for (const auto& stream : streams) stream->set_identity(stream->device().name, false);
}

} // namespace iPhoneMirror::capture
