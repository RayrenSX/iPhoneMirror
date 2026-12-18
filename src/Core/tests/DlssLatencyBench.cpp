// Reproducible DLSS multi-frame latency & pipeline benchmark covering
// child HWND and DirectComposition paths, real-time independent frame pacing,
// exact unique-PTS frame reconciliation, mutually-exclusive drop/overload
// counters, GPU/CPU stage breakdowns, first-frame prediction error, AudioSync
// / sustained age offset / GPU spike injection verification.

#include "Capture/PreviewAudioSync.h"
#include "Renderer/D3D11PreviewRenderer.h"
#include "Renderer/FrameGenerator.h"

#include <Windows.h>
#include <d3d11.h>
#include <dxgi1_4.h>
#include <wrl/client.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <format>
#include <iostream>
#include <memory>
#include <mutex>
#include <numeric>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace {
using namespace std::chrono_literals;
using Clock = std::chrono::steady_clock;
using iPhoneMirror::capture::PreviewAudioSync;
using iPhoneMirror::media::DecodedFrame;
using iPhoneMirror::renderer::D3D11PreviewRenderer;
using iPhoneMirror::renderer::PresentedFrameRecord;
using iPhoneMirror::renderer::PreviewPerfSnapshot;
using iPhoneMirror::renderer::PreviewTestHooks;

void require(bool cond, const std::string& msg) {
    if (!cond) throw std::runtime_error(msg);
}

void pump_messages() {
    MSG msg{};
    while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
}

struct TestWindow {
    HWND handle{};
    ~TestWindow() { if (handle) DestroyWindow(handle); }
};

enum class SourcePattern { Steady, Jitter55_60, Static, SceneCut, StallResume, RotateSwitch };

struct Scenario {
    std::string name;
    double source_fps;
    unsigned requested_multiplier; // 0 = auto
    unsigned target_fps;
    SourcePattern pattern;
};

struct BenchOptions {
    double age_offset_ms{0.0};
    unsigned audio_sync_ms{0};
    std::uint64_t inject_spike_sample{0};
    double inject_spike_ms{0.0};
    bool print_phases{false};
    bool toggle_audio{false};
    bool check_turns{false};
    bool portrait{false};
};

// Diagnostic-only. Sample the bright marker near one corner of the active
// image, taking the letterbox/pillarbox into account.
struct OrientationCheck {
    std::atomic_int expected{-1};
    std::atomic_uint passed{}, failures{};
    bool portrait{};

    void inspect(int turns, bool generated, const std::uint8_t* pixels,
                 unsigned width, unsigned height, unsigned pitch, unsigned bpp) {
        const auto bit = 1U << (turns + (generated ? 4 : 0));
        const bool tall = portrait != ((turns & 1) != 0);
        const double aspect = tall ? 1640.0 / 2360.0 : 2360.0 / 1640.0;
        const double w = std::min<double>(width, height * aspect);
        const double h = w / aspect;
        for (int corner = 0; corner < 4; ++corner) {
            const auto x = static_cast<unsigned>(width * .5 + ((corner == 1 || corner == 2) ? .36 : -.36) * w);
            const auto y = static_cast<unsigned>(height * .5 + (corner >= 2 ? .36 : -.36) * h);
            if ((pixels[y * pitch + x * bpp] > 130) != (corner == turns)) {
                ++failures;
                return;
            }
        }
        passed.fetch_or(bit);
    }

    void preview(float phase, ID3D11RenderTargetView* target) {
        const int turns = expected.load();
        const bool generated = phase > 0 && phase < 1;
        if (turns < 0 || (passed.load() & (1U << (turns + (generated ? 4 : 0))))) return;
        using Microsoft::WRL::ComPtr;
        ComPtr<ID3D11Resource> resource;
        target->GetResource(&resource);
        ComPtr<ID3D11Texture2D> texture, staging;
        if (FAILED(resource.As(&texture))) { ++failures; return; }
        D3D11_TEXTURE2D_DESC desc{};
        texture->GetDesc(&desc);
        desc.Usage = D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        desc.BindFlags = desc.MiscFlags = 0;
        ComPtr<ID3D11Device> device;
        texture->GetDevice(&device);
        ComPtr<ID3D11DeviceContext> context;
        device->GetImmediateContext(&context);
        if (FAILED(device->CreateTexture2D(&desc, nullptr, &staging))) { ++failures; return; }
        context->CopyResource(staging.Get(), texture.Get());
        D3D11_MAPPED_SUBRESOURCE map{};
        if (FAILED(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &map))) { ++failures; return; }
        inspect(turns, generated, static_cast<const std::uint8_t*>(map.pData),
                desc.Width, desc.Height, map.RowPitch, 4);
        context->Unmap(staging.Get(), 0);
    }
};

struct FrameProducer {
    HANDLE timer{};
    std::atomic<std::shared_ptr<const DecodedFrame>> latest;
    std::mutex pts_mutex;
    std::vector<std::int64_t> produced_pts;
    std::atomic_bool active{};
    PreviewAudioSync audio_sync;
    std::mutex sync_mutex;
    unsigned audio_sync_delay_ms{};
    bool toggle_audio{};
    std::jthread worker;

    FrameProducer(const std::vector<std::shared_ptr<DecodedFrame>>& base_frames,
                  const std::shared_ptr<DecodedFrame>& cut_frame,
                  double fps, SourcePattern pattern, double age_offset_ms, unsigned audio_sync_ms)
        : audio_sync_delay_ms(audio_sync_ms) {
        timer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
            TIMER_MODIFY_STATE | SYNCHRONIZE);
        require(timer != nullptr, "Failed to create high-resolution producer timer");
        auto first = std::make_shared<DecodedFrame>(*base_frames[0]);
        first->timestamp_100ns = 100000;
        const auto age_dur = std::chrono::duration_cast<Clock::duration>(
            std::chrono::duration<double, std::milli>(age_offset_ms));
        first->received_at = Clock::now() - age_dur;
        if (audio_sync_delay_ms > 0) {
            std::lock_guard lock(sync_mutex);
            audio_sync.publish(first, true);
        }
        latest.store(first);

        worker = std::jthread([this, base_frames, cut_frame, fps, pattern, age_dur](std::stop_token stop) {
            std::uint64_t tick = 0;
            std::int64_t pts_100ns = 100000;
            auto next_deadline = Clock::now();
            while (!stop.stop_requested()) {
                double cur_fps = fps;
                if (pattern == SourcePattern::Jitter55_60) {
                    const double phase = std::sin(static_cast<double>(tick) * 0.27);
                    cur_fps = 57.5 + 2.5 * phase;
                }
                std::int64_t dt_ns = static_cast<std::int64_t>(1'000'000'000.0 / cur_fps);
                if (pattern == SourcePattern::StallResume && tick > 0 && (tick % 90) == 0) {
                    // Simulate a 280 ms input pause followed by clean resumption.
                    dt_ns = 280'000'000LL;
                }
                next_deadline += std::chrono::nanoseconds(dt_ns);
                const auto now = Clock::now();
                const auto rem_ns = std::chrono::duration_cast<std::chrono::nanoseconds>(next_deadline - now).count();
                if (rem_ns > 0) {
                    LARGE_INTEGER due{};
                    due.QuadPart = -std::max<std::int64_t>(1, (rem_ns + 99) / 100);
                    if (SetWaitableTimerEx(timer, &due, 0, nullptr, nullptr, nullptr, 0))
                        WaitForSingleObject(timer, 500);
                } else if (rem_ns < -50'000'000LL) {
                    next_deadline = Clock::now();
                }
                if (stop.stop_requested()) break;
                ++tick;
                if (pattern == SourcePattern::Static) continue;
                pts_100ns += dt_ns / 100;
                const bool is_cut = (pattern == SourcePattern::SceneCut) && ((tick % 30) == 0);
                const auto& tpl = is_cut ? cut_frame : base_frames[tick % base_frames.size()];
                auto f = std::make_shared<DecodedFrame>(*tpl);
                f->timestamp_100ns = pts_100ns;
                f->received_at = Clock::now() - age_dur;
                std::lock_guard publication(pts_mutex);
                if (audio_sync_delay_ms > 0) {
                    std::lock_guard lock(sync_mutex);
                    audio_sync.publish(f, true);
                }
                latest.store(f);
                if (active.load(std::memory_order_relaxed)) produced_pts.push_back(pts_100ns);
            }
        });
    }

    std::shared_ptr<const DecodedFrame> next_for_preview() {
        auto frame = latest.load();
        if (audio_sync_delay_ms == 0 || !frame) return frame;
        std::lock_guard lock(sync_mutex);
        // Leave history enabled while the audio device goes silent/resumes.
        const bool silent = toggle_audio && (!active.load() || (frame->timestamp_100ns / 10'000'000) % 2 == 0);
        return audio_sync.select(frame, silent ? 0U : audio_sync_delay_ms, Clock::now());
    }

    std::vector<std::int64_t> snapshot_produced_pts() {
        std::lock_guard lock(pts_mutex);
        return produced_pts;
    }

    ~FrameProducer() {
        if (worker.joinable()) {
            worker.request_stop();
            worker.join();
        }
        if (timer) { CancelWaitableTimer(timer); CloseHandle(timer); }
    }
};

double percentile(std::vector<double> values, double p) {
    if (values.empty()) return 0.0;
    std::sort(values.begin(), values.end());
    const double idx = (p / 100.0) * static_cast<double>(values.size() - 1);
    const std::size_t lo = static_cast<std::size_t>(std::floor(idx));
    const std::size_t hi = std::min(values.size() - 1, lo + 1);
    const double frac = idx - static_cast<double>(lo);
    return values[lo] * (1.0 - frac) + values[hi] * frac;
}

double query_process_cpu_time_ms() {
    FILETIME create{}, exit_t{}, kernel{}, user{};
    if (!GetProcessTimes(GetCurrentProcess(), &create, &exit_t, &kernel, &user)) return 0.0;
    ULARGE_INTEGER k{}, u{};
    k.LowPart = kernel.dwLowDateTime; k.HighPart = kernel.dwHighDateTime;
    u.LowPart = user.dwLowDateTime; u.HighPart = user.dwHighDateTime;
    return static_cast<double>(k.QuadPart + u.QuadPart) / 10000.0;
}

double query_nvidia_vram_mb() {
    Microsoft::WRL::ComPtr<IDXGIFactory4> factory;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) return 0.0;
    for (UINT i = 0; ; ++i) {
        Microsoft::WRL::ComPtr<IDXGIAdapter1> adapter;
        if (factory->EnumAdapters1(i, &adapter) != S_OK) break;
        DXGI_ADAPTER_DESC1 desc{};
        if (SUCCEEDED(adapter->GetDesc1(&desc)) && desc.VendorId == 0x10de) {
            Microsoft::WRL::ComPtr<IDXGIAdapter3> adapter3;
            DXGI_QUERY_VIDEO_MEMORY_INFO info{};
            if (SUCCEEDED(adapter.As(&adapter3)) &&
                SUCCEEDED(adapter3->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &info))) {
                return static_cast<double>(info.CurrentUsage) / (1024.0 * 1024.0);
            }
        }
    }
    return 0.0;
}

std::vector<std::shared_ptr<DecodedFrame>> build_synthetic_frames(unsigned width, unsigned height, unsigned count) {
    std::vector<std::shared_ptr<DecodedFrame>> frames(count);
    auto pattern = [](int x, int y) {
        const unsigned block = unsigned(x / 17) * 73856093U ^ unsigned(y / 27) * 19349663U;
        return ((block ^ (block >> 9)) & 1) ? 205 : 45;
    };
    for (unsigned idx = 0; idx < count; ++idx) {
        auto f = std::make_shared<DecodedFrame>();
        f->width = f->stride = width;
        f->height = height;
        f->color.range = iPhoneMirror::coremedia::ColorRange::Full;
        f->color.matrix = iPhoneMirror::coremedia::MatrixCoefficients::Bt709;
        f->nv12.resize(static_cast<std::size_t>(width) * height * 3 / 2, 128);
        for (unsigned y = 0; y < height; ++y) {
            auto* row = f->nv12.data() + static_cast<std::size_t>(y) * width;
            for (unsigned x = 0; x < width; ++x) {
                row[x] = static_cast<std::uint8_t>(y < height / 2
                    ? pattern(static_cast<int>(x) + static_cast<int>(idx) * 24, static_cast<int>(y))
                    : 64 + ((x / 32 + y / 32 + idx) % 120));
            }
        }
        frames[idx] = std::move(f);
    }
    return frames;
}

std::shared_ptr<DecodedFrame> build_cut_frame(unsigned width, unsigned height) {
    auto f = std::make_shared<DecodedFrame>();
    f->width = f->stride = width;
    f->height = height;
    f->color.range = iPhoneMirror::coremedia::ColorRange::Full;
    f->color.matrix = iPhoneMirror::coremedia::MatrixCoefficients::Bt709;
    f->nv12.resize(static_cast<std::size_t>(width) * height * 3 / 2, 128);
    std::fill_n(f->nv12.data(), static_cast<std::size_t>(width) * height, std::uint8_t{235});
    return f;
}

struct RunSummary {
    double input_fps{};
    double submit_fps{};
    std::uint64_t produced_in_window{};
    std::uint64_t matched_orig{};
    std::uint64_t true_skip_orig{};
    std::uint64_t in_flight_tail{};
    std::uint64_t dup_orig{};
    std::uint64_t orig_presented{};
    std::uint64_t gen_presented{};
    unsigned active_ratio{};
    std::uint64_t downshifts{};
    std::string ratio_hist;
    std::string planned_hist;
    unsigned incomplete_groups{}, regressions{};
    double elapsed_s{};
    double cpu_gen_ms{};
    double gpu_batch_ms{};
    double gpu_first_ms{};
    double gpu_extra_per_frame_ms{};
    double first_frame_ready_ms{};
    double batch_ready_ms{};
    double first_ready_pred_err_ms{};
    std::uint64_t probes{};
    double cpu_fence_wait_ms{};
    double cpu_flow_ms{};
    double upload_ms{};
    double present_ms{};
    double orig_lat_mean{};
    double orig_lat_p50{};
    double orig_lat_p95{};
    double orig_lat_p99{};
    double orig_lat_first_half{};
    double orig_lat_second_half{};
    double interval_mean{};
    double interval_std{};
    double interval_min{};
    double interval_max{};
    double interval_p95{};
    std::uint64_t dropped_expired{};
    std::uint64_t dropped_new_frame{};
    std::uint64_t dropped_budget{};
    std::uint64_t dropped_busy{};
    std::uint64_t overload_gpu_slow{};
    std::uint64_t overload_present_busy{};
    std::uint64_t overload_deadline_expired{};
    std::uint64_t present_busy{};
    std::uint64_t present_failed{};
    double cpu_pct{};
    double vram_mb{};
    // Spike recovery diagnostics (populated when --inject-spike-sample is used)
    double spike_stall_ms{-1.0};
    std::uint64_t spike_skipped_orig{};
};

RunSummary run_once(const Scenario& sc, bool composition, const RECT& work, const wchar_t* class_name,
                    const std::vector<std::shared_ptr<DecodedFrame>>& base_frames,
                    const std::shared_ptr<DecodedFrame>& cut_frame,
                    double warmup_s, double sample_s, const BenchOptions& opts) {
    const auto instance = GetModuleHandleW(nullptr);
    constexpr int win_w = 879, win_h = 639;
    TestWindow parent{CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
        class_name, L"DLSS Latency Bench Host", WS_POPUP | WS_VISIBLE,
        work.left + 32, work.top + 32, win_w + 16, win_h + 16,
        nullptr, nullptr, instance, nullptr)};
    require(parent.handle != nullptr, "Failed to create host window");
    TestWindow window{CreateWindowExW(composition
        ? WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP
        : WS_EX_NOACTIVATE,
        class_name, L"DLSS Latency Bench Preview",
        composition ? (WS_POPUP | WS_VISIBLE) : (WS_CHILD | WS_VISIBLE),
        composition ? work.left + 40 : 8, composition ? work.top + 40 : 8,
        win_w, win_h, parent.handle, nullptr, instance, nullptr)};
    require(window.handle != nullptr, "Failed to create preview window");

    FrameProducer producer(base_frames, cut_frame, sc.source_fps, sc.pattern,
        opts.age_offset_ms, opts.audio_sync_ms);
    producer.toggle_audio = opts.toggle_audio;
    OrientationCheck orientation;
    orientation.portrait = opts.portrait;

    bool recording{};
    std::mutex rec_mutex;
    std::vector<PresentedFrameRecord> records;
    records.reserve(8192);

    PreviewTestHooks hooks;
    if (opts.check_turns) hooks.inspect_interpolation = [&](float phase, ID3D11RenderTargetView* target) {
        orientation.preview(phase, target);
    };
    hooks.on_presented = [&](const PresentedFrameRecord& rec) {
        std::lock_guard lock(rec_mutex);
        if (recording) records.push_back(rec);
    };

    D3D11PreviewRenderer preview(window.handle, [&] { return producer.next_for_preview(); }, std::move(hooks));
    preview.set_max_fps(120);
    preview.set_color_output_preference(iPhoneMirror::media::ColorOutputPreference::ForceSdrToneMap);
    preview.set_interpolation(sc.target_fps, iPhoneMirror::renderer::detail::Dlss, 0, sc.requested_multiplier);

    auto pump_for = [&](double seconds, bool rotate_live) {
        const auto start = Clock::now();
        const auto until = start + std::chrono::duration<double>(seconds);
        int last_step = 0;
        while (Clock::now() < until) {
            pump_messages();
            if (rotate_live) {
                const double elapsed = std::chrono::duration<double>(Clock::now() - start).count();
                const int step = static_cast<int>(elapsed / 1.5);
                if (opts.check_turns) orientation.expected.store(elapsed - step * 1.5 > .25 ? step % 4 : -1);
                if (step != last_step) {
                    last_step = step;
                    preview.set_rotation(opts.check_turns ? step % 4 : step & 1);
                }
            }
            std::this_thread::sleep_for(2ms);
        }
    };

    const auto init_deadline = Clock::now() + 15s;
    while (Clock::now() < init_deadline) {
        if (preview.active_interpolation_mode() == iPhoneMirror::renderer::detail::Dlss) break;
        if (sc.pattern == SourcePattern::Static && Clock::now() > init_deadline - 12s) break;
        pump_messages();
        std::this_thread::sleep_for(5ms);
    }
    if (sc.pattern != SourcePattern::Static) {
        require(preview.active_interpolation_mode() == iPhoneMirror::renderer::detail::Dlss,
            "DLSS-G failed to activate, mode=" + std::to_string(preview.active_interpolation_mode()));
    }

    pump_for(warmup_s, false);

    preview.reset_perf_snapshot();
    if (opts.inject_spike_sample > 0 && opts.inject_spike_ms > 0.0) {
        preview.inject_gpu_spike_for_test(opts.inject_spike_sample, opts.inject_spike_ms);
    }
    // Sample source and presentation counters over the same interval.
    auto boundary = [&](bool start) {
        std::scoped_lock lock(rec_mutex, producer.pts_mutex);
        const auto now = Clock::now();
        recording = start;
        producer.active.store(start);
        return now;
    };
    const double cpu_before = query_process_cpu_time_ms();
    const auto t0 = boundary(true);

    pump_for(sample_s, sc.pattern == SourcePattern::RotateSwitch);

    const auto t1 = boundary(false);
    if (opts.check_turns) {
        orientation.expected.store(-1);
        require(!orientation.failures.load() && orientation.passed.load() == 0xffU,
            std::format("Orientation mismatch or missing samples, mask={:04x} errors={}",
                orientation.passed.load(), orientation.failures.load()));
    }
    const double cpu_after = query_process_cpu_time_ms();
    const double elapsed_s = std::chrono::duration<double>(t1 - t0).count();
    const auto snap = preview.perf_snapshot();
    const auto prod_pts = producer.snapshot_produced_pts();

    std::vector<PresentedFrameRecord> recs_copy;
    {
        std::lock_guard lock(rec_mutex);
        recs_copy = records;
    }
    const auto begin_ms = std::chrono::duration<double, std::milli>(t0.time_since_epoch()).count();
    const auto end_ms = std::chrono::duration<double, std::milli>(t1.time_since_epoch()).count();
    std::erase_if(recs_copy, [&](const auto& r) {
        return r.present_time_ms < begin_ms || r.present_time_ms >= end_ms;
    });

    // Exact unique-PTS reconciliation (Item 07):
    // produced_in_window == matched_orig + true_skip_orig + in_flight_tail
    std::unordered_map<std::int64_t, unsigned> presented_orig_counts;
    std::int64_t max_presented_pts = 0;
    for (const auto& r : recs_copy) {
        if (!r.generated) {
            ++presented_orig_counts[r.pts];
            if (r.pts > max_presented_pts) max_presented_pts = r.pts;
        }
    }
    std::uint64_t matched = 0, true_skip = 0, in_flight = 0, dups = 0;
    for (const auto& [pts, cnt] : presented_orig_counts) {
        if (cnt > 1) dups += (cnt - 1);
    }
    for (std::size_t i = 0; i < prod_pts.size(); ++i) {
        const auto pts = prod_pts[i];
        if (presented_orig_counts.contains(pts)) {
            ++matched;
        } else if (pts > max_presented_pts) {
            ++in_flight;
        } else {
            ++true_skip;
        }
    }

    RunSummary s{};
    s.produced_in_window = prod_pts.size();
    s.matched_orig = matched;
    s.true_skip_orig = true_skip;
    s.in_flight_tail = in_flight;
    s.dup_orig = dups;
    s.input_fps = static_cast<double>(s.produced_in_window) / elapsed_s;
    s.elapsed_s = elapsed_s;
    s.submit_fps = static_cast<double>(recs_copy.size()) / elapsed_s;
    s.active_ratio = snap.active_ratio;
    s.downshifts = snap.ratio_downshifts;
    s.probes = snap.gen_probe_count;

    // A generated phase carries the PTS of its native endpoint. Count only
    // complete groups. The first group may start before t0, and a preempted
    // group can lose its endpoint. Neither is evidence of an effective ratio.
    std::array<unsigned, 7> actual{}, planned{};
    std::int64_t native_pts{}, group_pts{};
    unsigned phases = 0;
    bool first_group = true;
    for (const auto& rec : recs_copy) {
        if (phases && rec.pts != group_pts) {
            ++s.incomplete_groups;
            phases = 0;
            first_group = false;
        }
        group_pts = rec.pts;
        if (rec.generated) {
            ++s.gen_presented;
            ++phases;
            continue;
        }
        if (s.orig_presented && rec.pts < native_pts) ++s.regressions;
        native_pts = rec.pts;
        ++s.orig_presented;
        if (first_group) ++s.incomplete_groups;
        else {
            require(phases < 6, "Too many generated phases for a native endpoint");
            ++actual[1 + phases];
            ++planned[std::clamp(rec.ratio, 1U, 6U)];
        }
        phases = 0;
        first_group = false;
    }
    if (phases) ++s.incomplete_groups;
    auto histogram = [](const auto& counts) {
        std::string hist;
        for (unsigned r = 1; r <= 6; ++r) {
            if (!counts[r]) continue;
            if (!hist.empty()) hist += '|';
            hist += std::format("{}x:{}", r, counts[r]);
        }
        return hist.empty() ? std::string("none") : hist;
    };
    s.ratio_hist = histogram(actual);
    s.planned_hist = histogram(planned);

    const double nb = snap.gen_batches ? static_cast<double>(snap.gen_batches) : 1.0;
    const double ng = snap.gen_gpu_samples ? static_cast<double>(snap.gen_gpu_samples) : 1.0;
    const double nf = snap.gen_first_frame_samples ? static_cast<double>(snap.gen_first_frame_samples) : 1.0;
    const double ne = snap.gen_gpu_extra_frames ? static_cast<double>(snap.gen_gpu_extra_frames) : 1.0;
    if (snap.gen_batches) {
        s.cpu_gen_ms = (snap.gen_cpu_flow_ms + snap.gen_cpu_copy_in_ms + snap.gen_cpu_handoff_in_ms +
            snap.gen_cpu_dlss_first_ms + snap.gen_cpu_dlss_extra_ms + snap.gen_cpu_submit_ms +
            snap.gen_cpu_fence_wait_ms + snap.gen_cpu_handoff_out_ms) / nb;
        s.cpu_fence_wait_ms = snap.gen_cpu_fence_wait_ms / nb;
        s.cpu_flow_ms = snap.gen_cpu_flow_ms / nb;
    }
    if (snap.gen_gpu_samples) {
        s.gpu_batch_ms = snap.gen_gpu_batch_total_ms / ng;
        s.gpu_first_ms = snap.gen_gpu_dlss_first_ms / ng;
        s.gpu_extra_per_frame_ms = snap.gen_gpu_extra_frames ? (snap.gen_gpu_dlss_extra_ms / ne) : 0.0;
    }
    if (snap.gen_first_frame_samples) {
        s.first_frame_ready_ms = snap.gen_first_frame_ready_ms / nf;
        s.batch_ready_ms = snap.gen_batch_ready_ms / nf;
    }
    if (snap.gen_first_ready_pred_samples) {
        s.first_ready_pred_err_ms = snap.gen_first_ready_pred_err_ms /
            static_cast<double>(snap.gen_first_ready_pred_samples);
    }
    if (snap.upload_count) s.upload_ms = snap.upload_ms / static_cast<double>(snap.upload_count);
    if (snap.present_calls) s.present_ms = snap.present_ms / static_cast<double>(snap.present_calls);

    s.dropped_expired = snap.dropped_generated_expired;
    s.dropped_new_frame = snap.dropped_generated_new_frame;
    s.dropped_budget = snap.dropped_generated_budget;
    s.dropped_busy = snap.dropped_generated_busy;
    s.overload_gpu_slow = snap.overload_gpu_slow;
    s.overload_present_busy = snap.overload_present_busy;
    s.overload_deadline_expired = snap.overload_deadline_expired;
    s.present_busy = snap.present_busy;
    s.present_failed = snap.present_failed;
    s.cpu_pct = 100.0 * (cpu_after - cpu_before) / (elapsed_s * 1000.0 * std::max(1U, std::thread::hardware_concurrency()));
    s.vram_mb = query_nvidia_vram_mb();

    std::vector<double> orig_lats, intervals;
    double prev_t = -1.0;
    // Track longest consecutive run of 1x native-only frames (for spike recovery timing)
    bool in_stall = false;
    double stall_start_t = 0.0;
    std::uint64_t cur_stall_orig = 0;
    double max_stall_ms = 0.0;
    std::uint64_t max_stall_orig = 0;
    bool recovered_after_stall = false;
    for (std::size_t idx = 0; idx < recs_copy.size(); ++idx) {
        const auto& r = recs_copy[idx];
        if (!r.generated && r.receive_to_present_ms > 0.0) orig_lats.push_back(r.receive_to_present_ms);
        const double iv = (prev_t >= 0.0 && r.present_time_ms >= prev_t) ? (r.present_time_ms - prev_t) : -1.0;
        if (iv >= 0.0) intervals.push_back(iv);
        if (opts.print_phases && idx < 36) {
            std::cerr << std::format("  [phase {:02d}] kind={} ratio={}x idx={} iv_ms={:.2f} r2p_ms={:.2f} pts={}\n",
                idx, r.generated ? "G" : "B", r.ratio, r.phase_index, iv >= 0.0 ? iv : 0.0,
                r.receive_to_present_ms, r.pts);
        }
        if (opts.inject_spike_sample > 0) {
            if (!r.generated && r.ratio == 1U) {
                if (!in_stall) { in_stall = true; stall_start_t = r.present_time_ms; cur_stall_orig = 0; }
                ++cur_stall_orig;
            } else if (r.generated && in_stall) {
                const double dur = r.present_time_ms - stall_start_t;
                if (cur_stall_orig > max_stall_orig) {
                    max_stall_orig = cur_stall_orig;
                    max_stall_ms = dur;
                    recovered_after_stall = true;
                }
                in_stall = false;
            }
        }
        prev_t = r.present_time_ms;
    }
    if (opts.inject_spike_sample > 0) {
        if (in_stall && !recovered_after_stall) {
            s.spike_stall_ms = -2.0; // Never recovered within window
            s.spike_skipped_orig = cur_stall_orig;
        } else if (recovered_after_stall) {
            s.spike_stall_ms = max_stall_ms;
            s.spike_skipped_orig = max_stall_orig;
        } else {
            s.spike_stall_ms = 0.0;
            s.spike_skipped_orig = 0;
        }
    }

    if (!orig_lats.empty()) {
        s.orig_lat_mean = std::accumulate(orig_lats.begin(), orig_lats.end(), 0.0) / static_cast<double>(orig_lats.size());
        s.orig_lat_p50 = percentile(orig_lats, 50.0);
        s.orig_lat_p95 = percentile(orig_lats, 95.0);
        s.orig_lat_p99 = percentile(orig_lats, 99.0);
        const std::size_t half = orig_lats.size() / 2;
        if (half > 0) {
            s.orig_lat_first_half = std::accumulate(orig_lats.begin(), orig_lats.begin() + half, 0.0) / static_cast<double>(half);
            s.orig_lat_second_half = std::accumulate(orig_lats.begin() + half, orig_lats.end(), 0.0) / static_cast<double>(orig_lats.size() - half);
        }
    }
    if (!intervals.empty()) {
        s.interval_mean = std::accumulate(intervals.begin(), intervals.end(), 0.0) / static_cast<double>(intervals.size());
        double var = 0.0;
        s.interval_min = intervals[0];
        s.interval_max = intervals[0];
        for (double v : intervals) {
            double d = v - s.interval_mean;
            var += d * d;
            s.interval_min = std::min(s.interval_min, v);
            s.interval_max = std::max(s.interval_max, v);
        }
        s.interval_std = std::sqrt(var / static_cast<double>(intervals.size()));
        s.interval_p95 = percentile(intervals, 95.0);
    }
    return s;
}

} // namespace

int wmain(int argc, wchar_t** argv) try {
    if (argc < 2) {
        std::fprintf(stderr,
            "Usage: DlssLatencyBench <components_dir> [--full|--quick|--pair|--soak|--extra] "
            "[--scenario NAME] [--repeats N] [--duration S] [--surface both|hwnd|dcomp] "
            "[--toggle-audio] [--check-turns] [--portrait] "
            "[--age-offset-ms MS] [--audio-sync-ms MS] [--inject-spike-sample N --inject-spike-ms MS] [--print-phases]\n");
        return 2;
    }
    require(iPhoneMirror::renderer::detail::set_frame_runtime(argv[1]), "Invalid frame runtime directory");

    bool full = false, soak = false, pair_only = false, extra = false;
    unsigned repeats = 1;
    double duration_s = 5.0;
    double warmup_s = 1.5;
    std::string surface = "both";
    std::string scenario_filter;
    BenchOptions opts{};

    for (int i = 2; i < argc; ++i) {
        std::wstring_view arg(argv[i]);
        if (arg == L"--full") full = true;
        else if (arg == L"--quick") full = false;
        else if (arg == L"--pair") pair_only = true;
        else if (arg == L"--extra") extra = true;
        else if (arg == L"--soak") { soak = true; duration_s = 30.0; }
        else if (arg == L"--print-phases") opts.print_phases = true;
        else if (arg == L"--toggle-audio") opts.toggle_audio = true;
        else if (arg == L"--check-turns") opts.check_turns = true;
        else if (arg == L"--portrait") opts.portrait = true;
        else if (arg == L"--repeats" && i + 1 < argc) repeats = static_cast<unsigned>(std::wcstoul(argv[++i], nullptr, 10));
        else if (arg == L"--duration" && i + 1 < argc) duration_s = std::wcstod(argv[++i], nullptr);
        else if (arg == L"--age-offset-ms" && i + 1 < argc) opts.age_offset_ms = std::wcstod(argv[++i], nullptr);
        else if (arg == L"--audio-sync-ms" && i + 1 < argc) opts.audio_sync_ms = static_cast<unsigned>(std::wcstoul(argv[++i], nullptr, 10));
        else if (arg == L"--inject-spike-sample" && i + 1 < argc) opts.inject_spike_sample = std::wcstoull(argv[++i], nullptr, 10);
        else if (arg == L"--inject-spike-ms" && i + 1 < argc) opts.inject_spike_ms = std::wcstod(argv[++i], nullptr);
        else if (arg == L"--scenario" && i + 1 < argc) {
            std::wstring_view ws(argv[++i]);
            scenario_filter.clear();
            for (wchar_t ch : ws) scenario_filter.push_back(static_cast<char>(ch));
        } else if (arg == L"--surface" && i + 1 < argc) {
            std::wstring_view s(argv[++i]);
            if (s == L"hwnd") surface = "hwnd";
            else if (s == L"dcomp") surface = "dcomp";
            else surface = "both";
        }
    }

    require(!opts.toggle_audio || opts.audio_sync_ms > 0, "--toggle-audio requires --audio-sync-ms > 0");
    require(!opts.check_turns || (scenario_filter == "rotate_switch" && duration_s >= 6),
        "--check-turns requires --scenario rotate_switch --duration 6 or longer");
    const auto instance = GetModuleHandleW(nullptr);
    constexpr auto class_name = L"MirractDlssLatencyBenchWnd";
    WNDCLASSW wc{};
    wc.hInstance = instance;
    wc.lpfnWndProc = DefWindowProcW;
    wc.lpszClassName = class_name;
    wc.hbrBackground = static_cast<HBRUSH>(GetStockObject(BLACK_BRUSH));
    require(RegisterClassW(&wc) != 0, "RegisterClassW failed");

    RECT work{};
    require(SystemParametersInfoW(SPI_GETWORKAREA, 0, &work, 0) != FALSE, "SPI_GETWORKAREA failed");

    const unsigned src_w = opts.portrait ? 1640 : 2360;
    const unsigned src_h = opts.portrait ? 2360 : 1640;
    const auto base_frames = build_synthetic_frames(src_w, src_h, 18);
    const auto cut_frame = build_cut_frame(src_w, src_h);
    if (opts.check_turns) {
        for (const auto& f : base_frames) {
            for (unsigned y = 0; y < src_h; ++y) {
                if (y >= src_h / 4 && y < src_h * 3 / 4) continue;
                auto* row = f->nv12.data() + y * src_w;
                std::fill_n(row, src_w / 4, static_cast<std::uint8_t>(y < src_h / 4 ? 230 : 24));
                std::fill_n(row + src_w * 3 / 4, src_w / 4, std::uint8_t{24});
            }
        }
    }

    std::vector<Scenario> all_scenarios = {
        {"24fps_2x", 24.0, 2, 48, SourcePattern::Steady},
        {"30fps_2x", 30.0, 2, 60, SourcePattern::Steady},
        {"30fps_3x", 30.0, 3, 90, SourcePattern::Steady},
        {"44fps_2x", 44.0, 2, 88, SourcePattern::Steady},
        {"50fps_6x", 50.0, 6, 300, SourcePattern::Steady},
        {"60fps_2x", 60.0, 2, 120, SourcePattern::Steady},
        {"60fps_3x", 60.0, 3, 180, SourcePattern::Steady},
        {"60fps_4x", 60.0, 4, 240, SourcePattern::Steady},
        {"60fps_5x", 60.0, 5, 300, SourcePattern::Steady},
        {"60fps_6x", 60.0, 6, 360, SourcePattern::Steady},
        {"55_60_auto", 57.5, 0, 300, SourcePattern::Jitter55_60},
        {"static_auto", 60.0, 0, 300, SourcePattern::Static},
        {"scenecut_auto", 60.0, 0, 300, SourcePattern::SceneCut},
        {"stall_resume", 60.0, 5, 300, SourcePattern::StallResume},
        {"rotate_switch", 60.0, 5, 300, SourcePattern::RotateSwitch},
    };

    std::vector<Scenario> scenarios;
    if (!scenario_filter.empty()) {
        for (const auto& sc : all_scenarios)
            if (sc.name == scenario_filter) scenarios.push_back(sc);
        require(!scenarios.empty(), "Unknown scenario: " + scenario_filter);
    } else if (extra) {
        scenarios = {
            {"24fps_2x", 24.0, 2, 48, SourcePattern::Steady},
            {"stall_resume", 60.0, 5, 300, SourcePattern::StallResume},
            {"rotate_switch", 60.0, 5, 300, SourcePattern::RotateSwitch},
        };
    } else if (soak || pair_only) {
        scenarios = {
            {"60fps_2x", 60.0, 2, 120, SourcePattern::Steady},
            {"60fps_5x", 60.0, 5, 300, SourcePattern::Steady},
        };
    } else if (full) {
        scenarios = {
            {"24fps_2x", 24.0, 2, 48, SourcePattern::Steady},
            {"30fps_2x", 30.0, 2, 60, SourcePattern::Steady},
            {"30fps_3x", 30.0, 3, 90, SourcePattern::Steady},
            {"44fps_2x", 44.0, 2, 88, SourcePattern::Steady},
            {"50fps_6x", 50.0, 6, 300, SourcePattern::Steady},
            {"60fps_2x", 60.0, 2, 120, SourcePattern::Steady},
            {"60fps_3x", 60.0, 3, 180, SourcePattern::Steady},
            {"60fps_4x", 60.0, 4, 240, SourcePattern::Steady},
            {"60fps_5x", 60.0, 5, 300, SourcePattern::Steady},
            {"60fps_6x", 60.0, 6, 360, SourcePattern::Steady},
            {"55_60_auto", 57.5, 0, 300, SourcePattern::Jitter55_60},
            {"static_auto", 60.0, 0, 300, SourcePattern::Static},
            {"scenecut_auto", 60.0, 0, 300, SourcePattern::SceneCut},
        };
    } else {
        scenarios = {
            {"60fps_2x", 60.0, 2, 120, SourcePattern::Steady},
            {"60fps_3x", 60.0, 3, 180, SourcePattern::Steady},
            {"60fps_4x", 60.0, 4, 240, SourcePattern::Steady},
            {"60fps_5x", 60.0, 5, 300, SourcePattern::Steady},
            {"60fps_6x", 60.0, 6, 360, SourcePattern::Steady},
            {"55_60_auto", 57.5, 0, 300, SourcePattern::Jitter55_60},
        };
    }

    std::vector<bool> surfaces;
    if (surface == "hwnd") surfaces = {false};
    else if (surface == "dcomp") surfaces = {true};
    else surfaces = {false, true};

    std::cout << std::format(
        "# DlssLatencyBench toggle_audio={} check_turns={} source={}x{}_NV12 viewport=879x639 warmup={:.1f}s sample={:.1f}s repeats={} "
        "age_offset_ms={:.1f} audio_sync_ms={} spike_sample={} spike_ms={:.1f}\n",
        opts.toggle_audio, opts.check_turns, src_w, src_h, warmup_s, duration_s, repeats,
        opts.age_offset_ms, opts.audio_sync_ms, opts.inject_spike_sample, opts.inject_spike_ms);
    std::cout << "surface,scenario,run,in_fps,submit_fps,prod_win,matched_orig,true_skip,in_flight,dup_orig,"
                 "orig_n,gen_n,ratio,downshifts,ratio_hist,"
                 "orig_mean_ms,orig_p50_ms,orig_p95_ms,orig_p99_ms,drift_ms,"
                 "int_mean_ms,int_std_ms,int_min_ms,int_max_ms,int_p95_ms,"
                 "cpu_gen_ms,cpu_flow_ms,cpu_fence_ms,gpu_batch_ms,gpu_first_ms,gpu_extra_ms,"
                 "first_ready_ms,batch_ready_ms,pred_err_ms,probes,upload_ms,present_ms,"
                 "drop_exp,drop_new,drop_bgt,drop_busy,ovl_gpu,ovl_busy,ovl_exp,busy,failed,cpu_pct,vram_mb"
              << (opts.inject_spike_sample > 0 ? ",spike_stall_ms,spike_skip_orig" : "")
              << ",elapsed_s,requested_ratio,planned_hist,incomplete_groups,pts_backwards\n" << std::flush;

    // Use a stable 2x workload for corner-marker validation. The standalone
    // performance-only rotate_switch run keeps its normal 5x target.
    if (opts.check_turns) {
        for (auto& sc : scenarios) {
            sc.requested_multiplier = 2;
            sc.target_fps = 120;
        }
    }
    for (bool dcomp : surfaces) {
        const char* sname = dcomp ? "dcomp" : "hwnd";
        for (const auto& sc : scenarios) {
            for (unsigned r = 1; r <= repeats; ++r) {
                const auto s = run_once(sc, dcomp, work, class_name, base_frames, cut_frame,
                    warmup_s, duration_s, opts);
                std::cout << std::format(
                    "{},{},{},{:.2f},{:.2f},{},{},{},{},{},"
                    "{},{},{},{},{},"
                    "{:.2f},{:.2f},{:.2f},{:.2f},{:+.2f},"
                    "{:.2f},{:.2f},{:.2f},{:.2f},{:.2f},"
                    "{:.2f},{:.2f},{:.2f},{:.2f},{:.2f},{:.2f},"
                    "{:.2f},{:.2f},{:.2f},{},{:.2f},{:.2f},"
                    "{},{},{},{},{},{},{},{},{},{:.1f},{:.1f}",
                    sname, sc.name, r, s.input_fps, s.submit_fps,
                    s.produced_in_window, s.matched_orig, s.true_skip_orig, s.in_flight_tail, s.dup_orig,
                    s.orig_presented, s.gen_presented, s.active_ratio, s.downshifts, s.ratio_hist,
                    s.orig_lat_mean, s.orig_lat_p50, s.orig_lat_p95, s.orig_lat_p99,
                    s.orig_lat_second_half - s.orig_lat_first_half,
                    s.interval_mean, s.interval_std, s.interval_min, s.interval_max, s.interval_p95,
                    s.cpu_gen_ms, s.cpu_flow_ms, s.cpu_fence_wait_ms, s.gpu_batch_ms, s.gpu_first_ms, s.gpu_extra_per_frame_ms,
                    s.first_frame_ready_ms, s.batch_ready_ms, s.first_ready_pred_err_ms, s.probes, s.upload_ms, s.present_ms,
                    s.dropped_expired, s.dropped_new_frame, s.dropped_budget, s.dropped_busy,
                    s.overload_gpu_slow, s.overload_present_busy, s.overload_deadline_expired,
                    s.present_busy, s.present_failed, s.cpu_pct, s.vram_mb);
                if (opts.inject_spike_sample > 0) {
                    std::cout << std::format(",{:.1f},{}", s.spike_stall_ms, s.spike_skipped_orig);
                }
                std::cout << std::format(",{:.8f},{},{},{},{}\n", s.elapsed_s, sc.requested_multiplier,
                    s.planned_hist, s.incomplete_groups, s.regressions) << std::flush;
                require(!opts.toggle_audio || (!s.regressions && s.gen_presented && s.orig_presented),
                    "Audio transition regressed native PTS or stalled generation");
            }
        }
    }
    return 0;
} catch (const std::exception& error) {
    std::cerr << "DlssLatencyBench failed: " << error.what() << '\n';
    return 1;
}
