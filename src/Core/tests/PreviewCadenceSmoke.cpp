#include <vector>
#include "Renderer/D3D11PreviewRenderer.h"
#include "Renderer/FrameGenerator.h"

#include <Windows.h>
#include <dxgi.h>
#include <d3d11.h>
#include <wrl/client.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <format>
#include <iostream>
#include <memory>
#include <stdexcept>
#include <string>
#include <thread>
#include <utility>

namespace {
using namespace std::chrono_literals;
using Clock = std::chrono::steady_clock;
using iPhoneMirror::media::DecodedFrame;
using iPhoneMirror::renderer::D3D11PreviewRenderer;

void require(bool condition, const std::string& message) {
    if (!condition) throw std::runtime_error(message);
}

void pump() {
    MSG message{};
    while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE)) {
        TranslateMessage(&message);
        DispatchMessageW(&message);
    }
}

struct TestWindow {
    HWND handle{};
    ~TestWindow() { if (handle) DestroyWindow(handle); }
};

struct TimerResolution {
    using Change = unsigned(WINAPI*)(unsigned);
    HMODULE module{};
    Change end{};
    bool active{};
    explicit TimerResolution(bool requested) {
        if (!requested) return;
        module = LoadLibraryW(L"winmm.dll");
        require(module != nullptr, "Cannot load the synthetic timer-resolution control");
        const auto begin = reinterpret_cast<Change>(GetProcAddress(module, "timeBeginPeriod"));
        end = reinterpret_cast<Change>(GetProcAddress(module, "timeEndPeriod"));
        if (!begin || !end || begin(1) != 0) {
            FreeLibrary(std::exchange(module, nullptr));
            throw std::runtime_error("Cannot request the synthetic 1ms timer resolution");
        }
        active = true;
    }
    ~TimerResolution() {
        if (active) (void)end(1);
        if (module) FreeLibrary(module);
    }
};

struct Counts {
    std::atomic_uint64_t provider{}, upload{}, present{}, successful{}, retry{}, occluded{}, errors{}, produced{}, duplicate{};
};

struct Snapshot {
    std::uint64_t provider{}, upload{}, present{}, successful{}, retry{}, occluded{}, errors{}, produced{}, duplicate{};
};

Snapshot sample(const Counts& counts) {
    return {counts.provider.load(), counts.upload.load(), counts.present.load(),
        counts.successful.load(), counts.retry.load(), counts.occluded.load(), counts.errors.load(),
        counts.produced.load(), counts.duplicate.load()};
}

struct IndependentSource {
    HANDLE timer{};
    std::atomic<std::shared_ptr<const DecodedFrame>> latest;
    std::atomic_bool failed{};
    std::jthread worker;

    IndependentSource(const DecodedFrame& picture, Clock::time_point epoch, Counts& counts) {
        timer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
            TIMER_MODIFY_STATE | SYNCHRONIZE);
        require(timer != nullptr, "Cannot create the independent high-resolution source timer");
        try {
            auto initial = std::make_shared<DecodedFrame>(picture);
            initial->timestamp_100ns = 1;
            initial->received_at = epoch;
            latest.store(initial);
            ++counts.produced;
            worker = std::jthread([&, epoch, picture](std::stop_token stop) {
                try {
                    std::uint64_t tick = 1;
                    while (!stop.stop_requested()) {
                        const auto deadline = epoch + std::chrono::nanoseconds(tick * 1'000'000'000ULL / 60ULL);
                        const auto remaining = std::chrono::duration_cast<std::chrono::nanoseconds>(
                            deadline - Clock::now()).count();
                        LARGE_INTEGER due{};
                        due.QuadPart = -std::max<std::int64_t>(1, (remaining + 99) / 100);
                        require(SetWaitableTimerEx(timer, &due, 0, nullptr, nullptr, nullptr, 0) != FALSE,
                            "Cannot arm the independent source timer");
                        require(WaitForSingleObject(timer, 100) == WAIT_OBJECT_0,
                            "The independent source timer did not fire");
                        if (stop.stop_requested()) break;
                        auto frame = std::make_shared<DecodedFrame>(picture);
                        frame->timestamp_100ns = static_cast<std::int64_t>((tick + 1ULL) * 10'000'000ULL / 60ULL);
                        frame->received_at = Clock::now();
                        latest.store(frame);
                        ++counts.produced;
                        ++tick;
                    }
                } catch (...) {
                    failed.store(true);
                }
            });
        } catch (...) {
            CloseHandle(std::exchange(timer, nullptr));
            throw;
        }
    }

    ~IndependentSource() {
        if (worker.joinable()) {
            worker.request_stop();
            worker.join();
        }
        if (timer) { CancelWaitableTimer(timer); CloseHandle(timer); }
    }
};

void report(const std::string& name, unsigned stage, double seconds,
    const Snapshot& current, const Snapshot& previous) {
    std::cout << std::format(
        "preview_cadence surface={} stage={} seconds={:.3f} produced_hz={:.2f} provider_hz={:.2f} duplicate_polls={} upload_hz={:.2f} "
        "present_attempt_hz={:.2f} present_S_OK_fps={:.2f} retries={} occluded={} errors={}\n",
        name, stage, seconds, (current.produced - previous.produced) / seconds,
        (current.provider - previous.provider) / seconds, current.duplicate - previous.duplicate,
        (current.upload - previous.upload) / seconds, (current.present - previous.present) / seconds,
        (current.successful - previous.successful) / seconds, current.retry - previous.retry,
        current.occluded - previous.occluded, current.errors - previous.errors) << std::flush;
}

void run_surface(bool composition, const RECT& work, const wchar_t* class_name, bool independent_source,
    bool slow_upload, unsigned interpolation_fps, bool landscape) {
    const std::string name = composition ? "DirectComposition" : "child_HWND";
    const auto instance = GetModuleHandleW(nullptr);
    // Exact 2:1 downscale, still larger than the RIFE inference budget.
    const int width = landscape ? 879 : interpolation_fps ? 497 : 320;
    const int height = landscape ? 639 : interpolation_fps ? 1080 : 696;
    const auto input_hz = landscape ? 44ULL : 60ULL;
    TestWindow parent{CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
        class_name, L"Synthetic preview cadence test", WS_POPUP | WS_VISIBLE,
        work.left + 32, work.top + 32, width + 16, height + 16,
        nullptr, nullptr, instance, nullptr)};
    require(parent.handle != nullptr, name + ": cannot create owned background");
    TestWindow window{CreateWindowExW(composition
        ? WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP
        : WS_EX_NOACTIVATE, class_name, L"Synthetic 60 fps preview", composition
            ? WS_POPUP | WS_VISIBLE : WS_CHILD | WS_VISIBLE,
        composition ? work.left + 40 : 8, composition ? work.top + 40 : 8,
        width, height, parent.handle, nullptr, instance, nullptr)};
    require(window.handle != nullptr, name + ": cannot create owned preview");

    // The direct mode quantizes steady time without allocating in provider().
    // The independent mode publishes an immutable copy on its own timer;
    // provider() only loads the latest atomic shared pointer, like capture.
    std::vector<std::shared_ptr<DecodedFrame>> frames(interpolation_fps ? 18 : 3);
    for (auto& frame : frames) {
        frame = std::make_shared<DecodedFrame>();
        frame->width = frame->stride = landscape ? 2360 : 994;
        frame->height = landscape ? 1640 : 2160;
        frame->color.range = iPhoneMirror::coremedia::ColorRange::Full;
        frame->color.matrix = iPhoneMirror::coremedia::MatrixCoefficients::Bt709;
        frame->nv12.resize(frame->width * frame->height * 3 / 2, 128);
        for (unsigned y = 0; y < frame->height; ++y)
            for (unsigned x = 0; x < frame->width; ++x)
                frame->nv12[y * frame->stride + x] = static_cast<std::uint8_t>(48 + (x / 32 + y / 32) % 160);
    }
    // A small luminance strip permits subframe readback without triggering
    // scene-cut detection on the whole frame. The top panel moves horizontally.
    const auto pattern = [](int x, int y) {
        // A high-contrast textured panel translating 24 source pixels per tick.
        const unsigned block = unsigned(x / 17) * 73856093U ^ unsigned(y / 27) * 19349663U;
        return ((block ^ (block >> 9)) & 1) ? 205 : 45;
    };
    if (interpolation_fps) {
        int index = 0;
        for (auto& frame : frames) {
            for (unsigned y = 0; y < frame->height; ++y)
                for (unsigned x = 0; x < frame->width; ++x)
                    frame->nv12[y * frame->stride + x] = static_cast<std::uint8_t>(y < frame->height / 2
                        ? (x >= 128 && x < 256 && !landscape ? ((x / 4) % 2 ? 205 : 45)
                            : pattern(x + index * 24, y))
                        : (y > 1550 && y < 1690 ? 80 + (index % 3) * 14 : 80));
            ++index;
        }
    }
    Counts counts;
    std::atomic_bool freeze{};
    std::atomic_uint64_t intermediate{};
    std::atomic_bool verified_pixel{};
    std::atomic_bool check_adapter{};
    std::atomic<unsigned> measure_mode{};
    struct Measurement {
        std::atomic<unsigned> count{};
        std::atomic<double> error{}, blend{}, static_error{};
    } lite, quality, fsr, dlss;
    int prior_index = -1, current_index = -1;
    std::wstring active_gpu;
    std::atomic<float> last_phase{1};
    const auto source_epoch = Clock::now();
    std::unique_ptr<IndependentSource> producer;
    if (independent_source) producer = std::make_unique<IndependentSource>(*frames[0], source_epoch, counts);
    std::uint64_t supplied_tick = static_cast<std::uint64_t>(-1);
    std::int64_t previous_provider_timestamp{};
    std::shared_ptr<const DecodedFrame> supplied;
    // These callbacks all run on the renderer thread. A 22 ms upload has
    // already spent the entire 60 Hz interval by the time Present succeeds.
    bool awaiting_provider{};
    std::atomic_uint64_t waits_after_slow_present{};
    const auto provider = [&]() -> std::shared_ptr<const DecodedFrame> {
        awaiting_provider = false;
        ++counts.provider;
        if (producer) {
            const auto frame = producer->latest.load();
            if (frame && frame->timestamp_100ns == previous_provider_timestamp) ++counts.duplicate;
            if (frame) previous_provider_timestamp = frame->timestamp_100ns;
            return frame;
        }
        const auto now = Clock::now();
        const auto ns = std::chrono::duration_cast<std::chrono::nanoseconds>(now - source_epoch).count();
        const auto tick = static_cast<std::uint64_t>(ns) * input_hz / 1'000'000'000ULL;
        if (!supplied || (!freeze.load() && tick != supplied_tick)) {
            prior_index = current_index;
            current_index = static_cast<int>(tick % frames.size());
            auto& frame = frames[tick % frames.size()];
            frame->timestamp_100ns = static_cast<std::int64_t>((tick + 1ULL) * 10'000'000ULL / input_hz);
            frame->received_at = source_epoch + std::chrono::nanoseconds(tick * 1'000'000'000ULL / input_hz);
            supplied = frame;
            supplied_tick = tick;
            ++counts.produced;
        } else {
            ++counts.duplicate;
        }
        return supplied;
    };
    iPhoneMirror::renderer::PreviewTestHooks hooks;
    std::atomic_uint64_t timer_waits{};
    if (independent_source) {
        hooks.wait_for_timer = [&](HANDLE timer, DWORD timeout_ms) {
            if (slow_upload && awaiting_provider) ++waits_after_slow_present;
            const auto result = WaitForSingleObject(timer, timeout_ms);
            if (++timer_waits == 50 && result == WAIT_OBJECT_0) return DWORD{WAIT_TIMEOUT};
            return result;
        };
    }
    hooks.before_upload = [&] {
        if (slow_upload) std::this_thread::sleep_for(22ms);
        ++counts.upload;
        return true;
    };
    hooks.inspect_interpolation = [&](float phase, ID3D11RenderTargetView* target) {
        if (check_adapter.load()) {
            Microsoft::WRL::ComPtr<ID3D11Device> device;
            Microsoft::WRL::ComPtr<IDXGIDevice> dxgi;
            Microsoft::WRL::ComPtr<IDXGIAdapter> adapter;
            DXGI_ADAPTER_DESC desc{};
            target->GetDevice(&device);
            if (SUCCEEDED(device.As(&dxgi)) && SUCCEEDED(dxgi->GetAdapter(&adapter)) &&
                SUCCEEDED(adapter->GetDesc(&desc))) active_gpu = desc.Description;
            check_adapter = false;
        }
        last_phase.store(phase);
        if (landscape) return;
        if (phase >= 1) return;
        ++intermediate;
        const auto mode = measure_mode.load();
        const bool measure = mode && current_index == prior_index + 1 && prior_index >= 0;
        if ((!measure && verified_pixel) || phase < 0.3F || phase > 0.7F) return;
        using Microsoft::WRL::ComPtr;
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        ComPtr<ID3D11Resource> resource;
        ComPtr<ID3D11Texture2D> texture, staging;
        target->GetDevice(&device);
        device->GetImmediateContext(&context);
        target->GetResource(&resource);
        if (FAILED(resource.As(&texture))) return;
        D3D11_TEXTURE2D_DESC desc{};
        texture->GetDesc(&desc);
        if (desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM) return;
        const auto x = measure ? desc.Width / 8 : desc.Width / 2;
        const auto y = measure ? desc.Height / 4 : desc.Height * 3 / 4;
        const auto count = measure ? desc.Width * 3 / 4 : 1U;
        const auto screenWidth = desc.Width;
        const auto screenHeight = desc.Height;
        const D3D11_BOX box{x, y, 0, x + count, y + 1, 1};
        desc.Width = count;
        desc.Height = 1;
        desc.Usage = D3D11_USAGE_STAGING;
        desc.BindFlags = desc.MiscFlags = 0;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        if (FAILED(device->CreateTexture2D(&desc, nullptr, &staging))) return;
        context->CopySubresourceRegion(staging.Get(), 0, 0, 0, 0, texture.Get(), 0, &box);
        D3D11_MAPPED_SUBRESOURCE data{};
        if (FAILED(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &data))) return;
        if (measure) {
            double motion = 0, blend = 0, static_error = 0;
            for (unsigned i = 0; i < count; ++i) {
                const auto pixel = static_cast<unsigned char*>(data.pData)[i * 4 + 1];
                // Static strokes beside the translating panel must retain
                // their endpoint contrast even on generated frames.
                if (x + i < 136) {
                    if (x + i >= 80 && x + i < 112)
                        static_error += std::abs(int(pixel) - (((x + i) / 2) % 2 ? 205 : 45));
                    continue;
                }
                const double u = (x + i + 0.5) * 994 / screenWidth - 0.5 + 24 * prior_index;
                const int v = static_cast<int>((y + 0.5) * 2160 / screenHeight);
                const auto sample = [&](double t) {
                    const double p = u + t * 24;
                    const int start = static_cast<int>(p);
                    return std::lerp(double(pattern(start, v)), double(pattern(start + 1, v)), p - start);
                };
                motion += std::abs(pixel - sample(phase));
                blend += std::abs(std::lerp(sample(0), sample(1), phase) - sample(phase));
            }
            context->Unmap(staging.Get(), 0);
            auto& result = mode == 5 ? lite : mode == 6 ? quality : mode == 11 ? dlss : fsr;
            const auto moving_pixels = x + count - 136;
            result.error += motion / moving_pixels;
            result.blend += blend / moving_pixels;
            result.static_error += static_error / 32;
            ++result.count;
            return;
        }
        const int value = static_cast<unsigned char*>(data.pData)[1];
        context->Unmap(staging.Get(), 0);
        verified_pixel = (value > 82 && value < 92) || (value > 96 && value < 106);
    };
    std::atomic_uint64_t originals{}, accepted_intermediate{}, original_age_us{};
    hooks.after_present = [&](HRESULT result) {
        ++counts.present;
        if (result == S_OK) {
            if (landscape && supplied) {
                if (last_phase.load() < 1) ++accepted_intermediate;
                else {
                    ++originals;
                    original_age_us += std::chrono::duration_cast<std::chrono::microseconds>(
                        Clock::now() - supplied->received_at).count();
                }
            }
            ++counts.successful;
            awaiting_provider = true;
        }
        else if (result == DXGI_ERROR_WAS_STILL_DRAWING) ++counts.retry;
        else if (result == DXGI_STATUS_OCCLUDED) ++counts.occluded;
        else ++counts.errors;
    };
    {
        D3D11PreviewRenderer preview(window.handle, provider, std::move(hooks));
        if (landscape) {
            preview.set_max_fps(120);
            preview.set_color_output_preference(iPhoneMirror::media::ColorOutputPreference::ForceSdrToneMap);
            auto wait = [](auto span) {
                const auto until = Clock::now() + span;
                while (Clock::now() < until) { pump(); std::this_thread::sleep_for(1ms); }
            };
            for (unsigned mode : {0U, 11U, 12U, 5U}) {
                preview.set_interpolation(mode ? 88 : 0, mode, 0, mode ? 2 : 0);
                wait(700ms);
                const auto ready = Clock::now() + 10s;
                while (mode && Clock::now() < ready && !preview.active_interpolation_mode()) wait(20ms);
                if (mode && preview.active_interpolation_mode() != mode) {
                    std::cout << name << " skipped engine=" << mode << " status=" << preview.active_interpolation_mode() << std::endl;
                    continue;
                }
                wait(500ms);
                const auto before = sample(counts);
                const auto o = originals.load(), g = accepted_intermediate.load(), age = original_age_us.load();
                wait(4s);
                const auto after = sample(counts);
                const auto real = originals.load() - o, extra = accepted_intermediate.load() - g;
                std::cout << name << " engine=" << mode << " target=" << preview.interpolation_target()
                    << " original=" << real / 4. << " generated=" << extra / 4.
                    << " total=" << (real + extra) / 4. << " busy=" << after.retry - before.retry
                    << " age_ms=" << (original_age_us.load() - age) / 1000. / std::max(real, 1ULL) << std::endl;
                require(real >= 140, name + ": interpolation starved source frames");
                if (mode) require(extra > 40 && real + extra > 176 && preview.active_interpolation_mode() == mode,
                    name + ": generated output did not improve on 44 Hz");
            }
            return;
        }
        preview.set_max_fps(60);
        unsigned key{};
        std::wstring selected;
        if (interpolation_fps) {
            for (unsigned index = 0; index < 16; ++index) {
                wchar_t label[128]{};
                unsigned adapter{};
                if (!D3D11PreviewRenderer::adapter_info(index, adapter, label, 128)) break;
                if (!key || std::wstring_view(label).find(L"NVIDIA") != std::wstring_view::npos) {
                    key = adapter;
                    selected = label;
                }
            }
            preview.set_interpolation(interpolation_fps, 5, key);
        }
        preview.set_render_size_limit(0, 0);
        preview.set_corner_profile(0, 2.36F);
        preview.set_color_output_preference(iPhoneMirror::media::ColorOutputPreference::ForceSdrToneMap);
        const auto warm_until = Clock::now() + 500ms;
        while (Clock::now() < warm_until) { pump(); std::this_thread::sleep_for(1ms); }
        if (interpolation_fps) {
            const auto deadline = Clock::now() + 18s;
            while (Clock::now() < deadline && !preview.active_interpolation_mode()) {
                pump(); std::this_thread::sleep_for(2ms);
            }
            require(preview.active_interpolation_mode() == 5, name + ": failed to start RIFE Lite");
        }
        const auto started = Clock::now();
        auto last_time = started;
        const auto initial = sample(counts);
        const auto initial_waits = timer_waits.load();
        auto previous = initial;
        for (unsigned stage = 1; stage <= 4; ++stage) {
            const auto until = started + std::chrono::seconds(stage);
            while (Clock::now() < until) { pump(); std::this_thread::sleep_for(1ms); }
            const auto now = Clock::now();
            const auto current = sample(counts);
            report(name, stage, std::chrono::duration<double>(now - last_time).count(), current, previous);
            last_time = now;
            previous = current;
        }
        report(name + "_total", 4, std::chrono::duration<double>(last_time - started).count(), previous, initial);
        if (producer) std::cout << name << " timer_waits=" << timer_waits.load() - initial_waits << '\n';
        if (interpolation_fps) {
            const double measured = preview.preview_fps();
            const double accepted = (previous.successful - initial.successful) /
                std::chrono::duration<double>(last_time - started).count();
            std::cout << name << " status_bar_fps=" << measured << " accepted_fps=" << accepted << '\n';
            require(measured > 0 && std::abs(measured - accepted) < 40, name + ": invalid preview FPS sample");
            std::cout << name << " intermediate=" << intermediate << " verified_pixel=" << verified_pixel << '\n';
            require(verified_pixel && intermediate > 60, name + ": missing GPU intermediate pixels");
            require(previous.upload - initial.upload < previous.present - initial.present,
                name + ": repeated upload on generated frames");
            freeze = true;
            for (int i = 0; i < 2; ++i) {
                const auto until = Clock::now() + 150ms;
                const auto before = counts.present.load();
                while (Clock::now() < until) { pump(); std::this_thread::sleep_for(1ms); }
                if (i) require(counts.present == before && last_phase == 1.0F,
                    name + ": stationary source failed to settle on its real endpoint");
            }
            const auto idle = Clock::now() + 2100ms;
            while (Clock::now() < idle) { pump(); std::this_thread::sleep_for(2ms); }
            require(preview.preview_fps() == 0.0, name + ": static screen retained a stale rate");
            freeze = false;
            check_adapter = true;
            const auto timeout = Clock::now() + 2s;
            while (Clock::now() < timeout && check_adapter) { pump(); std::this_thread::sleep_for(2ms); }
            require(!check_adapter && active_gpu == selected, name + ": incorrect rendering GPU");
            std::wcout << L"Verified active GPU: " << active_gpu << L"\n";
            for (unsigned mode : {5U, 6U, 12U, 11U}) {
                std::cout << name << " starting engine=" << mode << std::endl;
                // Exercise Auto GPU with a concrete SDK engine, including hybrid laptops.
                preview.set_interpolation(144, mode, mode >= 11 ? 0U : key, mode == 11 ? 2 : mode == 12 ? 4 : 0);
                const auto ready = Clock::now() + 35s;
                while (Clock::now() < ready && preview.active_interpolation_mode() != mode && preview.active_interpolation_mode() != 8) {
                    pump(); std::this_thread::sleep_for(2ms);
                }
                if (mode >= 11 && preview.active_interpolation_mode() == 8) {
                    std::cout << name << " SDK unavailable mode=" << mode << '\n';
                    continue;
                }
                require(preview.active_interpolation_mode() == mode, name + ": wrong interpolation mode");
                auto& result = mode == 5 ? lite : mode == 6 ? quality : mode == 11 ? dlss : fsr;
                const auto first = result.count.load();
                const auto initial_error = result.error.load();
                const auto initial_blend = result.blend.load();
                measure_mode = mode;
                const auto until = Clock::now() + 3s;
                while (Clock::now() < until && result.count.load() < first + 12) {
                    pump(); std::this_thread::sleep_for(2ms);
                }
                measure_mode = 0;
                const auto samples = result.count.load() - first;
                require(samples >= 5 && preview.active_interpolation_mode() == mode, name + ": motion test stalled");
                const double motion = (result.error.load() - initial_error) / samples;
                const double blend = (result.blend.load() - initial_blend) / samples;
                std::cout << name << (mode == 5 ? " RIFE Lite" : mode == 6 ? " RIFE" : mode == 11 ? " DLSS-G" : " FSR FG") << " motion_MAE=" << motion
                    << " blend_MAE=" << blend << " samples=" << samples << '\n';
                if (mode >= 11) {
                    require(preview.interpolation_target() == 120, name + ": SDK cadence mismatch");
                    require(motion < blend, name + ": SDK did not resolve translation");
                } else {
                    require(motion < blend, name + ": RIFE did not resolve translation");
                    const auto error = result.static_error.load() / samples;
                    std::cout << name << " static_MAE=" << error << std::endl;
                    require(error < 5, name + ": RIFE blurred stationary strokes");
                }
            }
            preview.set_interpolation(144, 5, key, 3);
            const auto rate_deadline = Clock::now() + 10s;
            while (Clock::now() < rate_deadline && preview.interpolation_target() != 180) {
                pump(); std::this_thread::sleep_for(2ms);
            }
            require(preview.interpolation_target() == 180, name + ": 3x source cadence failed");
            freeze = true;
            const auto settled = Clock::now() + 180ms;
            while (Clock::now() < settled) { pump(); std::this_thread::sleep_for(1ms); }
            preview.set_interpolation(0, 0, 0);
            const auto generated = intermediate.load();
            freeze = false;
            const auto until = Clock::now() + 150ms;
            while (Clock::now() < until) { pump(); std::this_thread::sleep_for(1ms); }
            require(intermediate == generated, name + ": interpolation did not turn off");
        }
        require(previous.successful > initial.successful, name + ": no successful real presentation");
        require(previous.errors == initial.errors, name + ": unexpected presentation failure");
        require(waits_after_slow_present.load() == 0,
            name + ": a slow successful presentation waited an extra interval before fetching the next frame");
        require(!producer || !producer->failed.load(), name + ": independent source timer failed");
        require(!producer || slow_upload || timer_waits.load() > 50,
            name + ": high-resolution preview waits did not continue after a timeout");
    }
}
} // namespace

int run_preview_cadence_smoke(bool request_timer_resolution, bool independent_source, bool slow_upload, unsigned interpolation_fps, bool landscape) {
    const auto instance = GetModuleHandleW(nullptr);
    constexpr auto class_name = L"iPhoneMirrorPreviewCadenceSmoke";
    bool registered{};
    try {
        if (interpolation_fps) {
            wchar_t path[32768]{};
            const auto length = GetEnvironmentVariableW(L"MIRRACT_TEST_FRAME_RUNTIME", path, 32768);
            if (!length || length >= 32768 || !iPhoneMirror::renderer::detail::set_frame_runtime(path))
                throw std::runtime_error("Set MIRRACT_TEST_FRAME_RUNTIME to the prepared test components");
        }
        TimerResolution timer_resolution(request_timer_resolution);
        WNDCLASSW window_class{};
        window_class.hInstance = instance;
        window_class.lpfnWndProc = DefWindowProcW;
        window_class.lpszClassName = class_name;
        window_class.hbrBackground = static_cast<HBRUSH>(GetStockObject(BLACK_BRUSH));
        require(RegisterClassW(&window_class) != 0, "Cannot register cadence preview class");
        registered = true;
        RECT work{};
        require(SystemParametersInfoW(SPI_GETWORKAREA, 0, &work, 0) != FALSE, "Cannot inspect monitor work area");
        if (landscape) std::cout << "Synthetic 2360x1640 NV12, 44 Hz, 879x639 viewport" << std::endl;
        else std::cout << "Synthetic preview source=994x2160 NV12 clock=" <<
            (independent_source ? "independent_high_resolution_timer_60Hz" : "provider_steady_60Hz") <<
            " cap=" << (interpolation_fps ? interpolation_fps : 60) << " render_limit=native timer_resolution=" <<
            (request_timer_resolution ? "requested_1ms" : "unchanged") << ' ' <<
            "duration_per_surface=4s warmup=500ms (presentation submissions, not measured scanout)\n" << std::flush;
        run_surface(false, work, class_name, independent_source, slow_upload, interpolation_fps, landscape);
        run_surface(true, work, class_name, independent_source, slow_upload, interpolation_fps, landscape);
        UnregisterClassW(class_name, instance);
        std::cout << "Preview cadence smoke completed\n";
        return 0;
    } catch (const std::exception& error) {
        if (registered) UnregisterClassW(class_name, instance);
        std::cerr << "Preview cadence smoke failed: " << error.what() << '\n';
        return 1;
    }
}
