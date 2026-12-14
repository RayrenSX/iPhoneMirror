#include <winsock2.h>
#include <windows.h>
#include <windns.h>

#include <atomic>
#include <cstdio>
#include <stdexcept>
#include <string>

namespace {
std::atomic<WORD> test_port{};
std::atomic<unsigned> queries{};

// Only discovery is substituted. The worker connects and writes HTTP to a real
// loopback socket. The fake SRV target is deliberately different from the peer.
DNS_STATUS WINAPI local_service(DNS_QUERY_REQUEST* request, DNS_QUERY_RESULT* result,
    DNS_QUERY_CANCEL*) {
    ++queries;
    if (std::wstring_view(request->QueryName) != L"iTunes_Ctrl_A1._dacp._tcp.local" ||
        request->QueryType != DNS_TYPE_SRV || !(request->QueryOptions & DNS_QUERY_MULTICAST_ONLY))
        return ERROR_INVALID_PARAMETER;
    DNS_RECORDW record{};
    record.pName = const_cast<wchar_t*>(request->QueryName);
    record.wType = DNS_TYPE_SRV;
    record.wDataLength = sizeof(DNS_SRV_DATAW);
    record.Flags.S.CharSet = DnsCharSetUnicode;
    record.Data.SRV.pNameTarget = const_cast<wchar_t*>(L"wrong-host.invalid.");
    record.Data.SRV.wPort = test_port.load();
    result->pQueryRecords = static_cast<PDNS_RECORDW>(
        DnsRecordCopyEx(&record, DnsCharSetUnicode, DnsCharSetUnicode));
    return result->pQueryRecords ? ERROR_SUCCESS : ERROR_OUTOFMEMORY;
}
}

#define DnsQueryEx local_service
#include "../MusicRemote.cpp"
#undef DnsQueryEx

static void check(bool value, const char* message) {
    if (!value) throw std::runtime_error(message);
}

static void run_tests() {
    using namespace iPhoneMirror::wireless;
    check(peer_address("::1").has_value() && peer_address("fe80::1%14").has_value(), "numeric IPv6");
    check(!peer_address("host.invalid") && !peer_address("127.0.0.1:81") &&
        !peer_address("fe80::1%5junk"), "refuse DNS names, ports and invalid scopes");
    check(!valid_credentials("A1", "123\r\nx: y") && !valid_credentials("A1.foo", "23"),
        "refuse invalid credentials");
    Socket server(AF_INET);
    sockaddr_in address{};
    address.sin_family = AF_INET;
    address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    check(bind(server.value, reinterpret_cast<sockaddr*>(&address), sizeof(address)) == 0 &&
        listen(server.value, 1) == 0, "open local DACP server");
    int size = sizeof(address);
    check(getsockname(server.value, reinterpret_cast<sockaddr*>(&address), &size) == 0, "read local port");
    test_port = ntohs(address.sin_port);
    std::mutex mutex;
    std::condition_variable changed;
    std::unordered_map<std::uint64_t, bool> available;
    MusicRemote remote([&](std::uint64_t generation, bool ready) {
        std::lock_guard lock(mutex);
        available[generation] = ready;
        changed.notify_all();
    });
    const auto wait_ready = [&](std::uint64_t generation, bool expected) {
        std::unique_lock lock(mutex);
        return changed.wait_for(lock, std::chrono::seconds(3), [&] {
            const auto it = available.find(generation);
            return it != available.end() && it->second == expected;
        });
    };
    remote.configure(19, "host.invalid", "A1", "123");
    check(wait_ready(19, false) && queries == 0, "invalid peer disabled without DNS");
    remote.configure(23, "127.0.0.1", "A1", "123456");
    check(wait_ready(23, true), "service available");
    const auto old_queries = queries.load();
    remote.configure(23, "127.0.0.1", "A1", "123456");
    check(!remote.enqueue(19, 2) && !remote.enqueue(22, 2) && !remote.enqueue(23, 9),
        "only current credentials and recognized command");
    for (const auto number : {1U, 2U, 3U}) {
        check(remote.enqueue(23, number), "queue command");
        check(wait_socket(server.value, false, Clock::now() + std::chrono::seconds(3)), "connection arrived");
        auto client = accept(server.value, nullptr, nullptr);
        check(client != INVALID_SOCKET, "accept command");
        std::string text;
        char chunk[256];
        while (text.find("\r\n\r\n") == std::string::npos &&
            wait_socket(client, false, Clock::now() + std::chrono::seconds(1))) {
            const auto count = recv(client, chunk, sizeof(chunk), 0);
            if (count <= 0) break;
            text.append(chunk, count);
        }
        const std::string_view reply = number == 3 ?
            "HTTP/1.1 307 Redirect\r\nLocation: http://wrong-host.invalid/\r\n\r\n" :
            "HTTP/1.1 204 No Content\r\n\r\n";
        send(client, reply.data(), static_cast<int>(reply.size()), 0);
        closesocket(client);
        check(text.starts_with(std::string("GET /ctrl-int/1/") + command_name(number) + " HTTP/1.1\r\n") &&
            text.find("\r\nHost: 127.0.0.1:") != std::string::npos &&
            text.find("\r\nActive-Remote: 123456\r\n") != std::string::npos, "DACP request");
    }
    check(queries.load() == old_queries && wait_ready(23, false), "redirect rejected, no command replay");
    remote.remove(23);
    check(!remote.enqueue(23, 2), "removed session");
}

int main() {
    WSADATA data{};
    if (WSAStartup(MAKEWORD(2, 2), &data) != 0) return 1;
    int result{};
    try { run_tests(); }
    catch (const std::exception& error) { std::fprintf(stderr, "%s\n", error.what()); result = 1; }
    WSACleanup();
    return result;
}
