#include "Capture/UsbOrientationMonitor.h"
#include "Logging.h"
#include <Windows.h>
#include <array>
#include <algorithm>
#include <charconv>
#include <filesystem>
#include <format>
#include <string>
#include <thread>
#include <vector>

namespace iPhoneMirror::capture {
void detail::OrientationTimeline::observe(unsigned orientation, Clock::time_point at) {
    const auto turns = springboard_rotation_turns(orientation);
    if (!turns) return;
    std::scoped_lock lock(mutex_);
    if (!samples_.empty() && at < samples_.back().first) return;
    consecutive_failures_ = 0;
    samples_.emplace_back(at, *turns);
    while (samples_.size() > 128) samples_.pop_front();
}
std::optional<unsigned> detail::OrientationTimeline::at(Clock::time_point time) const {
    std::scoped_lock lock(mutex_);
    for (auto sample = samples_.rbegin(); sample != samples_.rend(); ++sample) {
        if (sample->first <= time) {
            if (time - sample->first > FreshnessLimit) return std::nullopt;
            return sample->second;
        }
    }
    return std::nullopt;
}
void detail::OrientationTimeline::record_failure() noexcept {
    std::scoped_lock lock(mutex_);
    // Count the initial failed read followed by the failed retries.
    if (consecutive_failures_ <= RetryLimit) ++consecutive_failures_;
}
bool detail::OrientationTimeline::retries_exhausted() const noexcept {
    std::scoped_lock lock(mutex_);
    return consecutive_failures_ > RetryLimit;
}
void detail::OrientationTimeline::clear() noexcept {
    std::scoped_lock lock(mutex_);
    samples_.clear();
    consecutive_failures_ = 0;
}

namespace {
struct Handle {
    HANDLE value{};
    ~Handle() { reset(); }
    void reset(HANDLE replacement = nullptr) noexcept {
        if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value);
        value = replacement;
    }
};
std::optional<unsigned> unsigned_field(std::string_view line, std::string_view prefix) {
    if (!line.starts_with(prefix)) return std::nullopt;
    line.remove_prefix(prefix.size());
    unsigned value{};
    const auto parsed = std::from_chars(line.data(), line.data() + line.size(), value);
    if (parsed.ec != std::errc{} || parsed.ptr != line.data() + line.size()) return std::nullopt;
    return value;
}

std::wstring published_loopback_endpoint(const std::wstring& key) {
    std::array<wchar_t, 128> value{};
    const auto length = GetEnvironmentVariableW(key.c_str(), value.data(), static_cast<DWORD>(value.size()));
    if (!length || length >= value.size()) return {};
    const std::wstring_view address(value.data(), length);
    constexpr std::wstring_view prefix = L"127.0.0.1:";
    if (!address.starts_with(prefix) || address.size() <= prefix.size() || address.size() > prefix.size() + 5)
        return {};
    unsigned port{};
    for (const auto digit : address.substr(prefix.size())) {
        if (digit < L'0' || digit > L'9') return {};
        port = port * 10 + static_cast<unsigned>(digit - L'0');
    }
    return port && port <= 65535 ? std::wstring(address) : std::wstring{};
}
}
struct UsbOrientationMonitor::Impl {
    enum class ReadResult { Exited, FailedRead, BrokerChanged };
    Handle input, output, process, job;
    std::jthread supervisor;
    detail::OrientationTimeline timeline;
    std::wstring environment_key, published_address, inherited_address;
    bool owns_endpoint{};

    void unpublish_endpoint() noexcept {
        if (owns_endpoint && !published_address.empty()) {
            std::array<wchar_t, 128> current{};
            GetEnvironmentVariableW(environment_key.c_str(), current.data(), static_cast<DWORD>(current.size()));
            if (current.data() == published_address)
                SetEnvironmentVariableW(environment_key.c_str(), nullptr);
        }
        published_address.clear();
        owns_endpoint = false;
    }

    void stop_child() noexcept {
        // Stop clients before releasing the mux owner. In normal application
        // teardown, reverse-control is already stopped before capture ends.
        input.reset();
        if (process.value && WaitForSingleObject(process.value, 5000) == WAIT_TIMEOUT) {
            TerminateJobObject(job.value, 1);
            WaitForSingleObject(process.value, 1000);
        }
        unpublish_endpoint();
        process.reset(); output.reset(); job.reset();
    }
    void stop() noexcept {
        supervisor.request_stop();
        if (supervisor.joinable()) supervisor.join();
        timeline.clear();
    }
    ~Impl() { stop(); }
    bool launch(std::string_view serial);
    void supervise(std::stop_token token, std::string_view serial, bool required) noexcept {
        while (!token.stop_requested()) {
            bool launched{};
            auto result = ReadResult::Exited;
            try {
                launched = launch(serial);
                if (launched) result = read(token, required);
            } catch (...) {}
            stop_child();
            if (token.stop_requested()) break;
            if (result == ReadResult::BrokerChanged) {
                logging::write("usb_orientation worker_rebind reason=shared_broker_changed");
                continue;
            }
            if (result == ReadResult::Exited) timeline.record_failure();
            logging::write(launched ? "usb_orientation worker_exited action=restart"
                : "usb_orientation worker_start_failed action=retry");
            for (int step = 0; step < 20 && !token.stop_requested(); ++step)
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
        }
    }
    ReadResult read(std::stop_token token, bool required) noexcept {
        bool reported_orientation = false;
        bool failure_reported = false;
        using Clock = detail::OrientationTimeline::Clock;
        auto last_heartbeat = Clock::now();
        auto next_broker_check = last_heartbeat;
        try {
            std::string pending;
            std::array<char, 2048> bytes{};
            while (!token.stop_requested()) {
                const auto now = Clock::now();
                if (!owns_endpoint && now >= next_broker_check) {
                    // A reverse-control child can publish its broker after this
                    // worker has inherited the parent's environment.
                    if (published_loopback_endpoint(environment_key) != inherited_address)
                        return ReadResult::BrokerChanged;
                    next_broker_check = now + std::chrono::milliseconds(100);
                }
                if (now - last_heartbeat >= std::chrono::seconds(30)) {
                    logging::write("usb_orientation worker_unresponsive reason=heartbeat_timeout");
                    break;
                }
                DWORD available{};
                if (!PeekNamedPipe(output.value, nullptr, 0, nullptr, &available, nullptr)) break;
                if (!available) {
                    if (WaitForSingleObject(process.value, 0) == WAIT_OBJECT_0) break;
                    std::this_thread::sleep_for(std::chrono::milliseconds(10));
                    continue;
                }
                DWORD count{};
                if (!ReadFile(output.value, bytes.data(),
                        static_cast<DWORD>(std::min<std::size_t>(bytes.size(), available)), &count, nullptr)) break;
                pending.append(bytes.data(), count);
                for (auto end = pending.find('\n'); end != std::string::npos; end = pending.find('\n')) {
                    auto line = pending.substr(0, end);
                    pending.erase(0, end + 1);
                    if (!line.empty() && line.back() == '\r') line.pop_back();
                    if (const auto orientation = unsigned_field(line, "IM_ORIENTATION ")) {
                        last_heartbeat = Clock::now();
                        if (!detail::springboard_rotation_turns(*orientation)) {
                            timeline.record_failure();
                            failure_reported = true;
                            continue;
                        }
                        timeline.observe(*orientation, last_heartbeat);
                        failure_reported = false;
                        if (!required && !reported_orientation) {
                            reported_orientation = true;
                            logging::write("usb_projection artwork_orientation=springboard mode=demo");
                        }
                    } else if (line == "IM_ORIENTATION_UNAVAILABLE" ||
                               line == "IM_ORIENTATION_RETRY_FAILED") {
                        // A service reconnect or transient unknown reply does
                        // not invalidate an earlier verified direction. Only
                        // successful samples refresh the timeline's age.
                        if (!failure_reported) logging::write("usb_orientation observer_retrying");
                        timeline.record_failure();
                        failure_reported = true;
                        last_heartbeat = Clock::now();
                    } else if (line == "IM_ORIENTATION_HEARTBEAT") {
                        last_heartbeat = Clock::now();
                    } else if (const auto port = unsigned_field(line, "IM_MUX "); port && *port && *port <= 65535) {
                        last_heartbeat = Clock::now();
                        if (!owns_endpoint && published_loopback_endpoint(environment_key) != inherited_address)
                            return ReadResult::BrokerChanged;
                        published_address = std::format(L"127.0.0.1:{}", *port);
                        owns_endpoint = published_address != inherited_address;
                        if (owns_endpoint)
                            SetEnvironmentVariableW(environment_key.c_str(), published_address.c_str());
                        logging::write(std::format("usb_orientation broker_port={} scope=loopback", *port));
                    }
                }
                if (pending.size() > 16384) pending.clear();
            }
        } catch (...) {}
        return failure_reported ? ReadResult::FailedRead : ReadResult::Exited;
    }
};
UsbOrientationMonitor::UsbOrientationMonitor() : impl_(std::make_unique<Impl>()) {}
UsbOrientationMonitor::~UsbOrientationMonitor() = default;
void UsbOrientationMonitor::stop() noexcept { impl_->stop(); }
std::optional<unsigned> UsbOrientationMonitor::at(detail::OrientationTimeline::Clock::time_point time) const {
    return impl_->timeline.at(time);
}
bool UsbOrientationMonitor::retries_exhausted() const noexcept {
    return impl_->timeline.retries_exhausted();
}
bool UsbOrientationMonitor::Impl::launch(std::string_view serial) {
    std::wstring identity;
    for (const auto character : serial) {
        if (character == '-') continue;
        if (!((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f') ||
                (character >= 'A' && character <= 'F'))) return false;
        identity.push_back(static_cast<wchar_t>(character >= 'a' && character <= 'f'
            ? character - 'a' + 'A' : character));
    }
    if (identity.empty()) return false;
    environment_key = L"IPHONE_MIRROR_CAPTURE_MUX_" + identity;
    std::array<wchar_t, 32768> executable{};
    const auto length = GetModuleFileNameW(nullptr, executable.data(), static_cast<DWORD>(executable.size()));
    if (!length || length >= executable.size()) return false;
    const auto helper = std::filesystem::path(executable.data()).parent_path() / L"tools" / L"iUsbBridge.exe";
    if (!std::filesystem::is_regular_file(helper)) return false;
    SECURITY_ATTRIBUTES security{sizeof(security), nullptr, TRUE};
    HANDLE input_read{}, input_write{}, output_read{}, output_write{};
    if (!CreatePipe(&input_read, &input_write, &security, 0)) return false;
    Handle child_input; child_input.value = input_read;
    input.value = input_write;
    if (!CreatePipe(&output_read, &output_write, &security, 0)) return false;
    Handle child_output; child_output.value = output_write;
    output.value = output_read;
    if (!SetHandleInformation(input_write, HANDLE_FLAG_INHERIT, 0) ||
        !SetHandleInformation(output_read, HANDLE_FLAG_INHERIT, 0)) return false;
    std::wstring command = L"\"" + helper.wstring() + L"\" --observe-orientation --usb --udid " +
        std::wstring(serial.begin(), serial.end());
    SIZE_T attribute_bytes{};
    InitializeProcThreadAttributeList(nullptr, 1, 0, &attribute_bytes);
    std::vector<std::byte> attributes(attribute_bytes);
    auto* list = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(attributes.data());
    if (!InitializeProcThreadAttributeList(list, 1, 0, &attribute_bytes)) return false;
    const std::array<HANDLE, 2> handles{input_read, output_write};
    const bool updated = UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
        const_cast<HANDLE*>(handles.data()), sizeof(handles), nullptr, nullptr) != FALSE;
    STARTUPINFOEXW startup{};
    startup.StartupInfo.cb = sizeof(startup);
    startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    startup.StartupInfo.hStdInput = input_read;
    startup.StartupInfo.hStdOutput = startup.StartupInfo.hStdError = output_write;
    startup.lpAttributeList = list;
    PROCESS_INFORMATION child{};
    inherited_address = published_loopback_endpoint(environment_key);
    const bool created = updated && CreateProcessW(helper.c_str(), command.data(), nullptr, nullptr, TRUE,
        CREATE_NO_WINDOW | CREATE_SUSPENDED | EXTENDED_STARTUPINFO_PRESENT,
        nullptr, helper.parent_path().c_str(), &startup.StartupInfo, &child);
    DeleteProcThreadAttributeList(list);
    if (!created) return false;
    process.value = child.hProcess;
    Handle thread; thread.value = child.hThread;
    job.value = CreateJobObjectW(nullptr, nullptr);
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    if (!job.value || !SetInformationJobObject(job.value, JobObjectExtendedLimitInformation,
            &limits, sizeof(limits)) || !AssignProcessToJobObject(job.value, child.hProcess)) {
        TerminateProcess(child.hProcess, 1);
        return false;
    }
    if (ResumeThread(child.hThread) != static_cast<DWORD>(-1)) return true;
    TerminateProcess(child.hProcess, 1);
    return false;
}

bool UsbOrientationMonitor::start(std::string_view serial, std::stop_token stop_token, bool required) {
    if (impl_->supervisor.joinable() || stop_token.stop_requested()) return false;
    try {
        impl_->supervisor = std::jthread([this, serial = std::string(serial), required](std::stop_token token) {
            impl_->supervise(token, serial, required);
        });
    } catch (...) { return false; }
    if (!required) return true;
    // Keep startup bounded while the helper continues attempting recovery in
    // the background. Starting QuickTime never depends on the first reading.
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(8);
    while (!stop_token.stop_requested() && std::chrono::steady_clock::now() < deadline) {
        if (at(std::chrono::steady_clock::now())) {
            logging::write("usb_orientation ready source=springboard");
            return true;
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(20));
    }
    if (stop_token.stop_requested()) return false;
    logging::write("usb_orientation initial_reading_pending native_airplay=true");
    return true;
}
}
