#include "MusicRemote.h"

#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <windns.h>

#include <algorithm>
#include <array>
#include <charconv>
#include <chrono>
#include <condition_variable>
#include <deque>
#include <mutex>
#include <optional>
#include <string_view>
#include <thread>
#include <unordered_map>

namespace iPhoneMirror::wireless {
namespace {

using Clock = std::chrono::steady_clock;
using namespace std::chrono_literals;

bool valid_credentials(std::string_view id, std::string_view token) {
    const auto decimal = [](char c) { return c >= '0' && c <= '9'; };
    const auto hex = [&](char c) {
        return decimal(c) || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
    };
    return !id.empty() && id.size() <= 16 && std::ranges::all_of(id, hex) &&
        !token.empty() && token.size() <= 20 && std::ranges::all_of(token, decimal);
}

std::optional<SOCKADDR_STORAGE> peer_address(const std::string& peer) {
    SOCKADDR_STORAGE address{};
    if (peer.empty() || peer.size() >= 64 || peer.find('\0') != std::string::npos)
        return std::nullopt;
    auto& ipv4 = reinterpret_cast<sockaddr_in&>(address);
    if (InetPtonA(AF_INET, peer.c_str(), &ipv4.sin_addr) == 1) {
        ipv4.sin_family = AF_INET;
        return address;
    }
    const auto scope_separator = peer.find('%');
    auto& ipv6 = reinterpret_cast<sockaddr_in6&>(address);
    if (InetPtonA(AF_INET6, peer.substr(0, scope_separator).c_str(), &ipv6.sin6_addr) != 1)
        return std::nullopt;
    if (scope_separator != std::string::npos) {
        const auto* end = peer.data() + peer.size();
        const auto parsed = std::from_chars(peer.data() + scope_separator + 1, end, ipv6.sin6_scope_id);
        if (parsed.ec != std::errc{} || parsed.ptr != end) return std::nullopt;
    }
    ipv6.sin6_family = AF_INET6;
    return address;
}

struct SrvQuery {
    explicit SrvQuery(std::wstring name) : name(std::move(name)) {}
    ~SrvQuery() {
        if (result.pQueryRecords) DnsRecordListFree(result.pQueryRecords, DnsFreeRecordList);
        if (done) CloseHandle(done);
    }
    std::wstring name;
    DNS_QUERY_REQUEST request{};
    DNS_QUERY_RESULT result{};
    DNS_QUERY_CANCEL cancel{};
    HANDLE done = CreateEventW(nullptr, TRUE, FALSE, nullptr);
};

void WINAPI query_finished(void* context, DNS_QUERY_RESULT*) {
    // An asynchronous cancellation can finish after the worker has left.
    std::unique_ptr<std::shared_ptr<SrvQuery>> pending(
        static_cast<std::shared_ptr<SrvQuery>*>(context));
    SetEvent((*pending)->done);
}

std::uint16_t resolve_dacp_port(std::string_view dacp_id) {
    std::wstring name(L"iTunes_Ctrl_");
    name.append(dacp_id.begin(), dacp_id.end());
    name += L"._dacp._tcp.local";
    auto query = std::make_shared<SrvQuery>(std::move(name));
    if (!query->done) return 0;
    auto& request = query->request;
    request.Version = DNS_QUERY_REQUEST_VERSION1;
    request.QueryName = query->name.c_str();
    request.QueryType = DNS_TYPE_SRV;
    request.QueryOptions = DNS_QUERY_MULTICAST_ONLY | DNS_QUERY_TREAT_AS_FQDN;
    request.pQueryCompletionCallback = query_finished;
    auto* pending = new std::shared_ptr<SrvQuery>(query);
    request.pQueryContext = pending;
    query->result.Version = DNS_QUERY_RESULTS_VERSION1;
    const auto status = DnsQueryEx(&request, &query->result, &query->cancel);
    if (status == DNS_REQUEST_PENDING) {
        if (WaitForSingleObject(query->done, 1500) != WAIT_OBJECT_0) {
            DnsCancelQuery(&query->cancel);
            return 0;
        }
    } else {
        delete pending;
        if (status != ERROR_SUCCESS) return 0;
    }
    if (query->result.QueryStatus != ERROR_SUCCESS) return 0;
    for (auto* record = query->result.pQueryRecords; record; record = record->pNext) {
        if (record->wType != DNS_TYPE_SRV || !record->pName || record->Data.SRV.wPort == 0)
            continue;
        std::wstring_view owner(record->pName);
        if (owner.ends_with(L'.')) owner.remove_suffix(1);
        if (owner.size() == query->name.size() &&
            _wcsnicmp(owner.data(), query->name.data(), owner.size()) == 0)
            return record->Data.SRV.wPort;
    }
    return 0;
}

const char* command_name(std::uint32_t command) {
    switch (command) {
    case 1: return "previtem";
    case 2: return "playpause";
    case 3: return "nextitem";
    case 4: return "play";
    case 5: return "pause";
    default: return nullptr;
    }
}

struct Socket {
    explicit Socket(int family) : value(socket(family, SOCK_STREAM, IPPROTO_TCP)) {}
    ~Socket() { if (value != INVALID_SOCKET) closesocket(value); }
    SOCKET value;
};

bool wait_socket(SOCKET value, bool write, Clock::time_point deadline) {
    const auto remaining = std::chrono::duration_cast<std::chrono::microseconds>(deadline - Clock::now());
    if (remaining <= 0us) return false;
    fd_set events{}, errors{};
    FD_SET(value, &events);
    FD_SET(value, &errors);
    timeval timeout{static_cast<long>(remaining.count() / 1000000),
        static_cast<long>(remaining.count() % 1000000)};
    return select(0, write ? nullptr : &events, write ? &events : nullptr,
        &errors, &timeout) == 1 && FD_ISSET(value, &events);
}

// The caller serializes each nonblocking send with session invalidation. Never
// replay a command on a timeout or partial response: the phone may have acted.
template<class Send>
bool send_command(SOCKADDR_STORAGE target, const std::string& peer, std::uint16_t port,
    const std::string& token, std::uint32_t command, Send&& send_current) {
    const bool ipv6 = target.ss_family == AF_INET6;
    if (ipv6) reinterpret_cast<sockaddr_in6&>(target).sin6_port = htons(port);
    else reinterpret_cast<sockaddr_in&>(target).sin_port = htons(port);
    Socket connection(target.ss_family);
    const auto fd = connection.value;
    u_long nonblocking = 1;
    if (fd == INVALID_SOCKET || ioctlsocket(fd, FIONBIO, &nonblocking)) return false;
    const auto deadline = Clock::now() + 1500ms;
    if (connect(fd, reinterpret_cast<const sockaddr*>(&target),
            ipv6 ? sizeof(sockaddr_in6) : sizeof(sockaddr_in)) == SOCKET_ERROR) {
        if (WSAGetLastError() != WSAEWOULDBLOCK || !wait_socket(fd, true, deadline)) return false;
        int error{}, length = sizeof(error);
        if (getsockopt(fd, SOL_SOCKET, SO_ERROR, reinterpret_cast<char*>(&error), &length) || error)
            return false;
    }
    const auto authority = ipv6 ? "[" + peer + "]" : peer;
    const auto request = std::string("GET /ctrl-int/1/") + command_name(command) +
        " HTTP/1.1\r\nHost: " + authority + ":" + std::to_string(port) +
        "\r\nActive-Remote: " + token + "\r\nConnection: close\r\n\r\n";
    std::size_t offset{};
    while (offset < request.size()) {
        if (!wait_socket(fd, true, deadline)) return false;
        const auto count = send_current(fd, request.data() + offset, static_cast<int>(request.size() - offset));
        if (count <= 0) return false;
        offset += count;
    }
    std::array<char, 13> reply{};
    offset = 0;
    while (offset < reply.size()) {
        if (!wait_socket(fd, false, deadline)) return false;
        const auto count = recv(fd, reply.data() + offset, static_cast<int>(reply.size() - offset), 0);
        if (count <= 0) return false;
        offset += count;
    }
    const std::string_view status(reply.data(), reply.size());
    return (status.starts_with("HTTP/1.0 ") || status.starts_with("HTTP/1.1 ")) &&
        status[9] == '2' && status[10] >= '0' && status[10] <= '9' &&
        status[11] >= '0' && status[11] <= '9' && (status[12] == ' ' || status[12] == '\r');
}

} // namespace

struct MusicRemote::Impl {
    struct Session {
        std::uint64_t generation{};
        std::string peer, id, token;
        std::optional<SOCKADDR_STORAGE> address;
        std::uint16_t port{};
        Clock::time_point next_resolution{};
        std::optional<bool> advertised;
    };
    using SessionPtr = std::shared_ptr<Session>;

    explicit Impl(Availability notify)
        : availability(std::move(notify)), worker([this] { run(); }) {}
    ~Impl() {
        {
            std::lock_guard lock(mutex);
            stopping = true;
        }
        wake.notify_one();
        worker.join();
    }

    bool current(const SessionPtr& session) const {
        const auto it = sessions.find(session->generation);
        return !stopping && it != sessions.end() && it->second == session;
    }
    void run() {
        WSADATA data{};
        const bool network = WSAStartup(MAKEWORD(2, 2), &data) == 0;
        std::unique_lock lock(mutex);
        while (!stopping) {
            SessionPtr session;
            std::uint32_t command = 0;
            if (!commands.empty()) {
                std::tie(session, command) = std::move(commands.front());
                commands.pop_front();
                if (!current(session) || !session->port) continue;
            } else {
                auto deadline = Clock::time_point::max();
                for (const auto& [generation, s] : sessions) {
                    if (s->next_resolution < deadline) {
                        session = s;
                        deadline = s->next_resolution;
                    }
                }
                if (!session) { wake.wait(lock); continue; }
                if (deadline > Clock::now()) { wake.wait_until(lock, deadline); continue; }
            }
            const auto port = session->port;
            lock.unlock();
            std::uint16_t resolved{};
            try {
                if (command) {
                    if (send_command(*session->address, session->peer, port, session->token, command,
                            [&](SOCKET fd, const char* bytes, int length) {
                                std::lock_guard guard(mutex);
                                return current(session) ? send(fd, bytes, length, 0) : SOCKET_ERROR;
                            }))
                        resolved = port;
                } else if (network && session->address) {
                    resolved = resolve_dacp_port(session->id);
                }
            } catch (...) { /* No remote operation can terminate the receiver. */ }
            lock.lock();
            if (!current(session)) continue;
            session->port = resolved;
            session->next_resolution = resolved || !session->address || !network ?
                Clock::time_point::max() : Clock::now() + 10s;
            const bool ready = resolved != 0;
            if (session->advertised == ready) continue;
            session->advertised = ready;
            lock.unlock();
            try { availability(session->generation, ready); } catch (...) {}
            lock.lock();
        }
        lock.unlock();
        if (network) WSACleanup();
    }
    std::mutex mutex;
    std::condition_variable wake;
    bool stopping{};
    std::unordered_map<std::uint64_t, SessionPtr> sessions;
    std::deque<std::pair<SessionPtr, std::uint32_t>> commands;
    Availability availability;
    std::thread worker;
};

MusicRemote::MusicRemote(Availability availability)
    : impl_(std::make_unique<Impl>(std::move(availability))) {}
MusicRemote::~MusicRemote() = default;

void MusicRemote::configure(std::uint64_t generation, std::string peer,
    std::string id, std::string token) {
    if (generation == 0) return;
    std::lock_guard lock(impl_->mutex);
    const auto it = impl_->sessions.find(generation);
    if (it != impl_->sessions.end() && it->second->peer == peer &&
        it->second->id == id && it->second->token == token) return;
    auto session = std::make_shared<Impl::Session>();
    session->generation = generation;
    if (valid_credentials(id, token)) session->address = peer_address(peer);
    session->peer = std::move(peer);
    session->id = std::move(id);
    session->token = std::move(token);
    impl_->sessions.insert_or_assign(generation, std::move(session));
    impl_->wake.notify_one();
}

void MusicRemote::remove(std::uint64_t generation) {
    std::lock_guard lock(impl_->mutex);
    impl_->sessions.erase(generation);
    std::erase_if(impl_->commands, [generation](const auto& entry) {
        return entry.first->generation == generation;
    });
    impl_->wake.notify_one();
}

bool MusicRemote::enqueue(std::uint64_t generation, std::uint32_t command) {
    std::lock_guard lock(impl_->mutex);
    const auto it = impl_->sessions.find(generation);
    if (!command_name(command) || it == impl_->sessions.end() ||
        !it->second->port || impl_->commands.size() >= 4) return false;
    impl_->commands.emplace_back(it->second, command);
    impl_->wake.notify_one();
    return true;
}

} // namespace iPhoneMirror::wireless
