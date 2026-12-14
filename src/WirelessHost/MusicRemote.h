#pragma once

#include <cstdint>
#include <functional>
#include <memory>
#include <string>

namespace iPhoneMirror::wireless {

// Each generation identifies one live RAOP session. The worker only uses DNS-SD
// to discover the service port. The destination address comes from that session.
class MusicRemote final {
public:
    using Availability = std::function<void(std::uint64_t, bool)>;

    explicit MusicRemote(Availability availability);
    ~MusicRemote();

    MusicRemote(const MusicRemote&) = delete;
    MusicRemote& operator=(const MusicRemote&) = delete;

    void configure(std::uint64_t generation, std::string peer,
        std::string dacp_id, std::string active_remote);
    void remove(std::uint64_t generation);
    bool enqueue(std::uint64_t generation, std::uint32_t command);

private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};

} // namespace iPhoneMirror::wireless
