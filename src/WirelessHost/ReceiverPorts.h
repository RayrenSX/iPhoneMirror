// SPDX-License-Identifier: GPL-3.0-only
#pragma once

#include <winsock2.h>
#include <ws2tcpip.h>
#include <iphlpapi.h>

#include <array>
#include <cstdint>
#include <string>
#include <string_view>
#include <vector>

namespace iPhoneMirror::wireless {

// airplay.c in the pinned receiver also starts a fixed, legacy HTTP server.
// Both media and mirror instances start it, using SO_REUSEADDR. Per-session
// audio, timing and video sockets do not exist until the sender sends SETUP.
struct ReceiverPorts {
    unsigned raop, airplay, mirror{7100};

    [[nodiscard]] constexpr auto all() const noexcept {
        return std::array{raop, airplay, mirror};
    }
};

struct PortIssue {
    unsigned port{};
    int wsa{};
    DWORD win32{};
    std::string_view reason{};

    [[nodiscard]] explicit operator bool() const noexcept { return !reason.empty(); }
};

inline constexpr std::string_view bind_error_reason(int error) noexcept {
    switch (error) {
    case WSAEACCES: return "access_denied_or_excluded";
    case WSAEADDRINUSE: return "in_use";
    case WSAEADDRNOTAVAIL: return "address_unavailable";
    default: return "bind_failed";
    }
}

namespace receiver_ports_detail {

inline bool same_host_image(DWORD pid) {
    // Never accept another program's 7100 as evidence of our readiness.
    // The two sibling processes may share that port, but each must own a row.
    const auto other = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!other) return false;
    const auto image_name = [](HANDLE handle) {
        std::wstring path(32768, L'\0');
        auto size = static_cast<DWORD>(path.size());
        if (!QueryFullProcessImageNameW(handle, 0, path.data(), &size)) size = 0;
        path.resize(size);
        return path;
    };
    const auto peer = image_name(other);
    CloseHandle(other);
    const auto self = image_name(GetCurrentProcess());
    return !peer.empty() && !self.empty() &&
        CompareStringOrdinal(peer.c_str(), -1, self.c_str(), -1, TRUE) == CSTR_EQUAL;
}

// Only bind, never listen or accept. The DLL needs to bind its own sockets,
// so this probe cannot reserve the actual endpoint or substitute for verification.
inline int probe(unsigned port, bool shared, DWORD local_address) noexcept {
    const auto s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (s == INVALID_SOCKET) return WSAGetLastError();
    sockaddr_in endpoint{};
    endpoint.sin_family = AF_INET;
    endpoint.sin_addr.s_addr = htonl(local_address);
    endpoint.sin_port = htons(static_cast<unsigned short>(port));
    const BOOL enabled = TRUE;
    const auto option = shared ? SO_REUSEADDR : SO_EXCLUSIVEADDRUSE;
    const auto failed = setsockopt(s, SOL_SOCKET, option,
        reinterpret_cast<const char*>(&enabled), sizeof(enabled)) == SOCKET_ERROR ||
        bind(s, reinterpret_cast<const sockaddr*>(&endpoint), sizeof(endpoint)) == SOCKET_ERROR;
    const auto error = failed ? WSAGetLastError() : 0;
    closesocket(s);
    return error;
}

inline PortIssue check(ReceiverPorts ports, bool after_start, DWORD local_address) {
    const auto all = ports.all();
    for (std::size_t i = 0; i < all.size(); ++i) {
        if (all[i] == 0 || all[i] > 65535) return {all[i], 0, 0, "invalid_port"};
        for (std::size_t j = 0; j < i; ++j)
            if (all[i] == all[j]) return {all[i], 0, 0, "port_collision"};
    }
    // The IP Helper owner table preserves duplicate wildcard listeners (unlike
    // some WMI views). Use a single snapshot for the whole receiver.
    DWORD bytes = 4096;
    std::vector<DWORD> buffer;
    DWORD result = ERROR_INSUFFICIENT_BUFFER;
    for (int attempt = 0; result == ERROR_INSUFFICIENT_BUFFER && attempt < 4; ++attempt) {
        buffer.resize((bytes + sizeof(DWORD) - 1) / sizeof(DWORD));
        result = GetExtendedTcpTable(buffer.data(), &bytes, FALSE, AF_INET,
            TCP_TABLE_OWNER_PID_LISTENER, 0);
    }
    if (result != NO_ERROR) return {0, 0, result, "listener_table_unavailable"};
    const auto& table = *reinterpret_cast<const MIB_TCPTABLE_OWNER_PID*>(buffer.data());
    const auto pid = GetCurrentProcessId();
    PortIssue missing{};
    for (const auto port : all) {
        bool own = false;
        for (DWORD i = 0; i < table.dwNumEntries; ++i) {
            const auto& row = table.table[i];
            if (row.dwState != MIB_TCP_STATE_LISTEN ||
                ntohs(static_cast<unsigned short>(row.dwLocalPort)) != port) continue;
            const auto expected_address = ntohl(row.dwLocalAddr) == local_address;
            if (after_start && row.dwOwningPid == pid && expected_address) {
                own = true;
            } else if (port != ports.mirror || !expected_address ||
                row.dwOwningPid == pid || !same_host_image(row.dwOwningPid)) {
                return {port, after_start ? 0 : probe(port, false, local_address), 0, "in_use"};
            }
        }
        if (own) continue;
        // A missing listener after a successful preflight may be caused by
        // a late bind race. Diagnose all missing ports before blaming the first.
        const auto error = probe(port, port == ports.mirror, local_address);
        if (error != 0) return {port, error, 0, bind_error_reason(error)};
        if (after_start && !missing) missing = {port, 0, 0, "listener_missing"};
    }
    return missing;
}

} // namespace receiver_ports_detail

inline PortIssue preflight_ports(ReceiverPorts ports, DWORD local_address = INADDR_ANY) {
    return receiver_ports_detail::check(ports, false, local_address);
}

inline PortIssue verify_ports(ReceiverPorts ports, DWORD local_address = INADDR_ANY) {
    return receiver_ports_detail::check(ports, true, local_address);
}

} // namespace iPhoneMirror::wireless
