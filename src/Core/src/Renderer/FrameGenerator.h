#pragma once

#include <cstdint>
#include <d3d11.h>
#include <memory>

namespace iPhoneMirror::renderer::detail {

// Values 1..4 and 7 are retired. Never interpret an old preference as a new engine.
enum FrameEngine : unsigned { Auto = 0, RifeLite = 5, Rife = 6, Unavailable = 8, SdrRequired = 9, Overloaded = 10, Dlss = 11, Fsr = 12, DlssBypassed = 13 };

enum AdapterCapability : unsigned { NvidiaGpu = 1, SupportsDlss = 2, SupportsFsr = 4 };
enum DlssLifecycleEvent : std::uint32_t {
    DlssLifecycleBegin = 1,
    DlssLifecycleReady = 2,
    DlssLifecycleAborted = 3,
};
using DlssLifecycleCallback = std::int32_t (__cdecl*)(std::uint32_t);
enum class DlssLifecycleArm { NotNeeded, Armed, Rejected };
void set_dlss_lifecycle_callback(DlssLifecycleCallback callback) noexcept;
DlssLifecycleArm notify_dlss_first_init_begin() noexcept;
void notify_dlss_first_output_ready() noexcept;
void notify_dlss_first_init_aborted() noexcept;
bool has_frame_runtime();
bool set_frame_runtime(const wchar_t* directory);
unsigned query_capabilities(IDXGIAdapter* adapter, bool nvidia);

struct GenerationTelemetry {
    std::uint64_t batches{};
    std::uint64_t generated_frames{};
    std::uint64_t gpu_samples{};
    std::uint64_t gpu_extra_frames{};
    std::uint64_t first_frame_samples{};
    // CPU stage accumulated times (ms)
    double cpu_copy_in_ms{};
    double cpu_flow_ms{};
    double cpu_handoff_in_ms{};
    double cpu_dlss_first_ms{};
    double cpu_dlss_extra_ms{};
    double cpu_submit_ms{};
    double cpu_fence_wait_ms{};
    double cpu_handoff_out_ms{};
    // GPU actual execution times via deferred D3D12 timestamp queries (ms)
    double gpu_dlss_first_ms{};
    double gpu_dlss_extra_ms{};
    double gpu_batch_total_ms{};
    // Wall-clock from generate_pair entry to GPU completion of G1 and full batch (ms)
    double first_frame_ready_ms{};
    double batch_ready_ms{};
    // Prediction error between estimated_first_ready_ms() at submission and actual GPU completion (ms)
    double first_ready_pred_err_ms{};
    std::uint64_t first_ready_pred_samples{};
    double last_actual_first_ready_ms{};
    double current_est_first_ready_ms{};
};

struct FrameGenerator {
    virtual ~FrameGenerator() = default;
    virtual unsigned mode() const noexcept = 0;
    virtual void timestamp(INT64) {}
    virtual unsigned max_multiplier() const noexcept { return 2; }
    virtual bool is_async() const noexcept { return false; }
    virtual bool is_frame_ready(unsigned /*index*/) const noexcept { return true; }
    virtual double estimated_first_ready_ms() const noexcept { return 0.0; }
    virtual double estimated_batch_ready_ms() const noexcept { return 0.0; }
    virtual double last_sample_age_ms() const noexcept { return 0.0; }
    virtual GenerationTelemetry telemetry() const noexcept { return {}; }
    virtual void reset_telemetry() noexcept {}
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
    virtual void inject_first_ready_spike_for_test(std::uint64_t /*sample_idx*/, double /*spike_ms*/) noexcept {}
#endif
    virtual void generate_pair(ID3D11Resource* previous, ID3D11Resource* current,
        ID3D11Resource* output, unsigned, unsigned) { run(previous, current, output, .5f); }
    virtual void run(ID3D11Resource* previous, ID3D11Resource* current,
        ID3D11Resource* output, float timestep) = 0;
};

std::unique_ptr<FrameGenerator> create_generator(ID3D11Device* device, unsigned width, unsigned height,
    unsigned engine, bool nvidia);
}
