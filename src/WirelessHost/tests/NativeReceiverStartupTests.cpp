// SPDX-License-Identifier: GPL-3.0-only
// Integration test for the pinned, rebuilt DLL. Block its *first* control
// socket before the legacy 7100 bind or any call to DNS-SD can take place.
#include <winsock2.h>
#include <windows.h>
#include <filesystem>
#include <iostream>
#include "../../../third_party/airplay-server/patches/airplay-music-callback.h"

namespace {
struct SFgAudioFrame;
struct SFgVideoFrame;
struct TestCallback {
    virtual void connected(const char*, const char*) {}
    virtual void disconnected(const char*, const char*) {}
    virtual void outputAudio(SFgAudioFrame*, const char*, const char*) {}
    virtual void outputVideo(SFgVideoFrame*, const char*, const char*) {}
    virtual void videoPlay(char*, double, double) {}
    virtual void videoGetPlayInfo(double*, double*, double*) {}
    virtual void setVolume(float, const char*, const char*) {}
    virtual void log(int, const char*) {}
};

using Start = void* (__cdecl*)(const char*, unsigned, unsigned, TestCallback*);
using StartWithMusic = void* (__cdecl*)(const char*, unsigned, unsigned, TestCallback*,
    void*, im_music_callback);
using Stop = void (__cdecl*)(void*);
using StartError = int (__cdecl*)(unsigned*, int*, DWORD*);

bool verify(HMODULE module, unsigned short port) {
    const auto start = reinterpret_cast<Start>(GetProcAddress(module,
        "?fgServerStart@@YAPEAXQEBDIIPEAVIAirServerCallback@@@Z"));
    const auto music = reinterpret_cast<StartWithMusic>(GetProcAddress(module, "fgServerStartWithMusic"));
    const auto stop = reinterpret_cast<Stop>(GetProcAddress(module, "?fgServerStop@@YAXPEAX@Z"));
    const auto error = reinterpret_cast<StartError>(GetProcAddress(module, "fgServerGetStartError"));
    if (!start || !music || !stop || !error) {
        std::cerr << "Rebuild the receiver using the checked-startup patch before this test\n";
        return false;
    }
    TestCallback callback;
    bool passed = true;
    DWORD initial_handles{}, final_handles{};
    for (int i = 0; i < 20; ++i) {
        const auto handle = (i % 2 == 0)
            ? start("Startup Test", 0, port, &callback)
            : music("Startup Test", 0, port, &callback, nullptr, nullptr);
        if (handle) {
            stop(handle);
            std::cerr << "DLL returned a false success handle for an occupied HTTP port\n";
            return false;
        }
        unsigned actual_port{};
        int wsa{};
        DWORD win32{};
        const auto stage = error(&actual_port, &wsa, &win32);
        if (stage != 1 || actual_port != port || win32 != 0 ||
            (wsa != WSAEACCES && wsa != WSAEADDRINUSE)) {
            std::cerr << "Unexpected bind result: port=" << actual_port << " stage=" << stage
                << " wsa=" << wsa << " win32=" << win32 << '\n';
            return false;
        }
        if (i == 1) {
            std::cout << "HTTP conflict stage=" << stage << " port=" << actual_port
                << " wsa=" << wsa << '\n';
            passed = GetProcessHandleCount(GetCurrentProcess(), &initial_handles) != FALSE;
        }
    }
    passed = passed && GetProcessHandleCount(GetCurrentProcess(), &final_handles) != FALSE;
    std::cout << "20 real DLL startup failures across both ABIs; handles after warmup="
        << initial_handles << " end=" << final_handles << '\n';
    return passed && final_handles <= initial_handles;
}
} // namespace

int wmain(int argc, wchar_t** argv) {
    if (argc != 2) return 2;
    WSADATA data{};
    if (WSAStartup(MAKEWORD(2, 2), &data) != 0) return 3;
    const auto blocker = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    sockaddr_in address{};
    address.sin_family = AF_INET;
    int size = sizeof(address);
    const BOOL enabled = TRUE;
    bool passed = false;
    if (blocker != INVALID_SOCKET &&
        setsockopt(blocker, SOL_SOCKET, SO_EXCLUSIVEADDRUSE,
            reinterpret_cast<const char*>(&enabled), sizeof(enabled)) == 0 &&
        bind(blocker, reinterpret_cast<sockaddr*>(&address), size) == 0 &&
        getsockname(blocker, reinterpret_cast<sockaddr*>(&address), &size) == 0) {
        const auto path = std::filesystem::absolute(argv[1]);
        const auto module = LoadLibraryExW(path.c_str(), nullptr,
            LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (module) {
            passed = verify(module, ntohs(address.sin_port));
            FreeLibrary(module);
        } else {
            std::cerr << "Cannot load receiver DLL: " << GetLastError() << '\n';
        }
    }
    if (blocker != INVALID_SOCKET) closesocket(blocker);
    WSACleanup();
    return passed ? 0 : 1;
}
