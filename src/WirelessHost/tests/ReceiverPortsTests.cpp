// SPDX-License-Identifier: GPL-3.0-only
#include "../ReceiverPorts.h"
#include <iostream>
#include <stdexcept>

namespace {
using namespace iPhoneMirror::wireless;

void require(bool ok, const char* message) {
    if (!ok) throw std::runtime_error(message);
}

struct Endpoint {
    SOCKET handle{socket(AF_INET, SOCK_STREAM, IPPROTO_TCP)};
    unsigned port{};
    Endpoint() {
        require(handle != INVALID_SOCKET, "socket");
        sockaddr_in address{};
        address.sin_family = AF_INET;
        address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        int length = sizeof(address);
        require(bind(handle, reinterpret_cast<sockaddr*>(&address), length) == 0 &&
            getsockname(handle, reinterpret_cast<sockaddr*>(&address), &length) == 0, "bind");
        port = ntohs(address.sin_port);
    }
    void start() { require(listen(handle, 1) == 0, "listen"); }
    void stop() {
        if (handle != INVALID_SOCKET) closesocket(handle);
        handle = INVALID_SOCKET;
    }
    ~Endpoint() { stop(); }
};

void run() {
    static_assert(bind_error_reason(10013) == "access_denied_or_excluded");
    static_assert(bind_error_reason(10048) == "in_use");
    static_assert(bind_error_reason(10049) == "address_unavailable");
    require(preflight_ports({0, 7001}).reason == "invalid_port", "zero port");
    require(preflight_ports({65536, 7001}).reason == "invalid_port", "wrapped port");
    require(preflight_ports({7100, 7001}).reason == "port_collision", "legacy collision");
    require(preflight_ports({5011, 5011}).reason == "port_collision", "role collision");
    for (int i = 0; i < 20; ++i) {
        Endpoint a, b, c;
        const ReceiverPorts ports{a.port, b.port, c.port};
        a.start();
        b.start();
        const auto occupied = preflight_ports(ports);
        require(occupied.port == a.port && occupied.reason == "in_use", "occupied RAOP");
        const auto partial = verify_ports(ports, INADDR_LOOPBACK);
        require(partial.port == c.port && bool(partial), "bound but not listening");
        c.start();
        require(!verify_ports(ports, INADDR_LOOPBACK), "all fixture ports owned");
        require(bool(verify_ports(ports)), "loopback must not qualify as wildcard");
        b.stop();
        const auto lost = verify_ports(ports, INADDR_LOOPBACK);
        require(lost.port == b.port && lost.reason == "listener_missing", "lost HTTP listener");
        a.stop();
        c.stop();
        require(!preflight_ports(ports), "ports not released");
        require(bool(verify_ports(ports)), "no listeners after stop");
    }
}
} // namespace

int main() {
    WSADATA data{};
    if (WSAStartup(MAKEWORD(2, 2), &data) != 0) return 2;
    try {
        run();
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        WSACleanup();
        return 1;
    }
    WSACleanup();
    std::cout << "Winsock diagnostics, collision checks and 20 listener lifecycles passed\n";
    return 0;
}
