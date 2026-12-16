// SPDX-License-Identifier: GPL-3.0-only
#pragma once
#include <winsock2.h>
#include <array>
#include <string>

namespace receiver_tests {

// Hold all three provisional sockets until the OS has chosen three distinct
// ports. The fixture runs concurrently with other tests and possibly a user
// receiver, so never take over 5001/7001/7100 or require them to be free.
inline std::wstring free_port_arguments() {
    std::array<SOCKET, 3> sockets{INVALID_SOCKET, INVALID_SOCKET, INVALID_SOCKET};
    std::array<unsigned short, 3> ports{};
    for (std::size_t i = 0; i < sockets.size(); ++i) {
        const auto s = sockets[i] = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
        sockaddr_in addr{};
        addr.sin_family = AF_INET;
        addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        int size = sizeof(addr);
        if (s == INVALID_SOCKET ||
            bind(s, reinterpret_cast<sockaddr*>(&addr), size) != 0 ||
            getsockname(s, reinterpret_cast<sockaddr*>(&addr), &size) != 0) break;
        ports[i] = ntohs(addr.sin_port);
    }
    for (auto s : sockets) if (s != INVALID_SOCKET) closesocket(s);
    if (!ports.back()) return {};
    return L" --raop-port " + std::to_wstring(ports[0]) +
        L" --airplay-port " + std::to_wstring(ports[1]) +
        L" --mirror-port " + std::to_wstring(ports[2]);
}

} // namespace receiver_tests
