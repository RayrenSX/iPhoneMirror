#include <winsock2.h>
#include <Windows.h>
#include <array>

#include <cstdlib>
#include <cstring>
#include <limits>
#include <string>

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
    virtual void connected(const char*, const char*) = 0;
    virtual void disconnected(const char*, const char*) = 0;
    virtual void outputAudio(SFgAudioFrame*, const char*, const char*) = 0;
    virtual void outputVideo(SFgVideoFrame*, const char*, const char*) = 0;
    virtual void videoPlay(char*, double, double) = 0;
    virtual void videoGetPlayInfo(double*, double*, double*) = 0;
    virtual void setVolume(float, const char*, const char*) = 0;
    virtual void log(int, const char*) = 0;
};

namespace {
std::array<SOCKET, 3> listeners{INVALID_SOCKET, INVALID_SOCKET, INVALID_SOCKET};
void close_listeners() {
    for (auto& s : listeners) {
        if (s != INVALID_SOCKET) closesocket(s);
        s = INVALID_SOCKET;
    }
}
bool listen_on_loopback(unsigned raop, unsigned airplay) {
    wchar_t mirror[8]{};
    const auto length = GetEnvironmentVariableW(L"IPHONE_MIRROR_FIXTURE_MIRROR_PORT", mirror, 8);
    if (!length || length >= 8) return false;
    const std::array ports{raop, airplay, static_cast<unsigned>(_wtoi(mirror))};
    for (std::size_t i = 0; i < ports.size(); ++i) {
        auto& s = listeners[i];
        s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
        sockaddr_in addr{};
        addr.sin_family = AF_INET;
        addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        addr.sin_port = htons(static_cast<unsigned short>(ports[i]));
        if (!ports[i] || s == INVALID_SOCKET ||
            bind(s, reinterpret_cast<const sockaddr*>(&addr), sizeof(addr)) ||
            listen(s, 1)) {
            close_listeners();
            return false;
        }
    }
    return true;
}
} // namespace

extern "C" __declspec(dllexport) BOOL WINAPI IPhoneMirrorAirPlayRecordsReady() {
    return listeners.back() != INVALID_SOCKET;
}

extern "C" void* __cdecl stub_start(const char*, unsigned int raop, unsigned int airplay,
    IAirServerCallback* callback) {
    if (!callback) return nullptr;
    const auto environment_value = [](const char* name) {
        char value[256]{};
        const auto length = GetEnvironmentVariableA(name, value, sizeof(value));
        return length && length < sizeof(value) ? std::string(value, length) : std::string{};
    };
    const auto device_id = environment_value("IPHONE_MIRROR_AIRPLAY_DEVICE_ID");
    const auto pairing_seed = environment_value("IPHONE_MIRROR_AIRPLAY_PAIRING_SEED");
    if (environment_value("IPHONE_MIRROR_AIRPLAY_WIDTH") != "1280" ||
        environment_value("IPHONE_MIRROR_AIRPLAY_HEIGHT") != "720" ||
        environment_value("IPHONE_MIRROR_AIRPLAY_FPS") != "30" ||
        environment_value("IPHONE_MIRROR_AIRPLAY_MODE") != "combined" ||
        environment_value("IPHONE_MIRROR_AIRPLAY_NAME") != "Smoke Test" ||
        !device_id.starts_with("02:") || pairing_seed.size() != 64) {
        callback->log(3, "stub AirPlay environment synchronization failed");
        return nullptr;
    }
    if (!listen_on_loopback(raop, airplay)) return nullptr;
    SetEnvironmentVariableW(L"IPHONE_MIRROR_AIRPLAY_PUBLIC_KEY",
        L"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
    callback->log(6, "stub protocol log");
    callback->log(7, "SETUP 2 (mirror, type=110) private-diagnostic-sentinel");
    callback->log(4, "Mirror TCP read timed out after 3000 ms private-diagnostic-sentinel");
    callback->log(6, "IPHONE_MIRROR_DEVICE_INFO\t00:11:22:33:44:55\tiPhone9,1\t17.5.1");
    callback->connected("Stub iPhone", "00:11:22:33:44:55");

    unsigned char video_bytes[]{
        16, 32, 48, 64, 80, 96, 112, 128,
        90, 100,
        140, 150,
    };
    SFgVideoFrame video{
        .pts = 1,
        .isKey = 1,
        .width = 4,
        .height = 2,
        .pitch = {4, 2, 2},
        .dataLen = {8, 2, 2},
        .dataTotalLen = sizeof(video_bytes),
        .data = video_bytes,
    };
    callback->outputVideo(&video, "Stub iPhone", "00:11:22:33:44:55");

    unsigned char audio_bytes[]{0, 0, 1, 0, 2, 0, 3, 0};
    SFgAudioFrame audio{
        .pts = 1,
        .sampleRate = 48000,
        .channels = 2,
        .bitsPerSample = 16,
        .dataLen = sizeof(audio_bytes),
        .data = audio_bytes,
    };
    callback->outputAudio(&audio, "Stub iPhone", "00:11:22:33:44:55");
    // The real RAOP callback reports dB, with -144 as its mute floor. Send a
    // mute, a mid-range step, and full volume to cover iPhone/iPad controls.
    callback->setVolume(-144.0F, "Stub iPhone", "00:11:22:33:44:55");
    callback->setVolume(-15.0F, "Stub iPhone", "00:11:22:33:44:55");
    callback->setVolume(-30.0F, "Stub iPhone", "00:11:22:33:44:55");
    callback->setVolume(0.0F, "Stub iPhone", "00:11:22:33:44:55");
    callback->connected("Second iPhone", "66:77:88:99:AA:BB");
    callback->outputVideo(&video, "Second iPhone", "66:77:88:99:AA:BB");
    callback->outputAudio(&audio, "Second iPhone", "66:77:88:99:AA:BB");
    callback->disconnected("Second iPhone", "66:77:88:99:AA:BB");
    char media_url[] = "https://example.test/video.m3u8";
    callback->videoPlay(media_url, 0.75, 12.5);
    char invalid_media_values_url[] = "https://example.test/invalid-values.mp4";
    callback->videoPlay(invalid_media_values_url,
        std::numeric_limits<double>::quiet_NaN(),
        std::numeric_limits<double>::infinity());
    return reinterpret_cast<void*>(1);
}

extern "C" void __cdecl stub_stop(void*) { close_listeners(); }
