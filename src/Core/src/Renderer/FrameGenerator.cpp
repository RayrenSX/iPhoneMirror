#include "Renderer/FrameGenerator.h"
#include "Logging.h"
#include "../../../FrameProviders/FrameProvider.h"

#include <d3d11_4.h>
#include <d3dcompiler.h>
#include <dxgi1_3.h>
#include <wrl/client.h>
#include <filesystem>
#include <format>
#include <mutex>
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdlib>
#include <stdexcept>

#pragma warning(push)
#pragma warning(disable: 4324 4100)
#include "../../../../third_party/onnxruntime/dml_provider_factory.h"
#pragma warning(pop)

namespace iPhoneMirror::renderer::detail {
namespace {
using Microsoft::WRL::ComPtr;
namespace fs = std::filesystem;

std::mutex runtime_mutex;
fs::path runtime_directory;
std::mutex lifecycle_invoke_mutex;
DlssLifecycleCallback lifecycle_callback{};
std::atomic_int lifecycle_state{0}; // 0 = idle, 1 = in_progress, 2 = completed
std::atomic_bool lifecycle_has_callback{false};
unsigned lifecycle_active_inits{};

fs::path runtime() {
    std::lock_guard lock(runtime_mutex);
    return runtime_directory;
}

struct Library {
    HMODULE module{};
    Library(const Library&) = delete;
    explicit Library(const fs::path& path) {
        module = LoadLibraryExW(path.c_str(), nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!module) throw std::runtime_error(std::format("Cannot load {} ({})", path.filename().string(), GetLastError()));
    }
    ~Library() { FreeLibrary(module); }
    template<class T> T get(const char* name) const {
        auto fn = GetProcAddress(module, name);
        if (!fn) throw std::runtime_error(std::format("Missing provider API {}", name));
        return reinterpret_cast<T>(fn);
    }
};

void hr(HRESULT result, const char* step) {
    if (FAILED(result)) throw std::runtime_error(std::format("{} failed: {:08X}", step, unsigned(result)));
}

// Only data layout conversion. The upstream graph consumes planar RGB, RGB,
// timestep and returns planar RGB. Replicate the border to multiples of 64.
constexpr char layout[] = R"(
Texture2D<float4> oldImage : register(t0);
Texture2D<float4> newImage : register(t1);
RWBuffer<float> inputData : register(u0);
RWBuffer<float> outputData : register(u1);
RWTexture2D<float4> result : register(u2);
cbuffer Dimensions : register(b0) { uint width, height, pitch, plane; float timestep; };
[numthreads(8,8,1)]
void pack(uint3 p:SV_DispatchThreadID) {
    uint n = p.y*pitch + p.x;
    uint2 q = min(p.xy,uint2(width-1,height-1));
    float3 a = oldImage.Load(int3(q,0)).rgb;
    float3 b = newImage.Load(int3(q,0)).rgb;
    inputData[n] = a.r;
    inputData[n+plane] = a.g;
    inputData[n+2*plane] = a.b;
    inputData[n+3*plane] = b.r;
    inputData[n+4*plane] = b.g;
    inputData[n+5*plane] = b.b;
    inputData[n+6*plane] = timestep;
}
[numthreads(8,8,1)]
void unpack(uint3 p:SV_DispatchThreadID) {
    if (p.x >= width || p.y >= height) return;
    uint n = p.y*pitch + p.x;
    result[p.xy] = float4(outputData[n],outputData[n+plane],outputData[n+2*plane],1);
}
)";

struct OrtRuntime {
    Library direct{runtime()/L"DirectML.dll"}, ort{runtime()/L"onnxruntime.dll"};
    const OrtApi* api{};
    const OrtDmlApi* dml{};
    OrtEnv* env{};
    void check(OrtStatus* status) const {
        if (!status) return;
        std::string message(api->GetErrorMessage(status));
        api->ReleaseStatus(status);
        throw std::runtime_error(message);
    }
    OrtRuntime() {
        api = ort.get<decltype(&OrtGetApiBase)>("OrtGetApiBase")()->GetApi(ORT_API_VERSION);
        if (!api) throw std::runtime_error("Unsupported ONNX Runtime");
        check(api->GetExecutionProviderApi("DML", ORT_API_VERSION, reinterpret_cast<const void**>(&dml)));
        check(api->CreateEnv(ORT_LOGGING_LEVEL_ERROR, "Mirract", &env));
    }
    ~OrtRuntime() { if (env) api->ReleaseEnv(env); }
};

struct GpuBridge {
    ComPtr<ID3D11DeviceContext4> context;
    ComPtr<ID3D12Device> gpu;
    ComPtr<ID3D12CommandQueue> queue;
    ComPtr<ID3D12Fence> fence;
    ComPtr<ID3D11Fence> fence11;
    UINT64 sequence{};
    HANDLE completed{CreateEventW(nullptr, FALSE, FALSE, nullptr)};
    void drain() {
        if (queue && fence && completed && SUCCEEDED(queue->Signal(fence.Get(), ++sequence)) &&
            SUCCEEDED(fence->SetEventOnCompletion(sequence, completed))) WaitForSingleObject(completed, 5000);
    }
    ~GpuBridge() { if (completed) CloseHandle(completed); }
    void share_fence(ID3D11Device5* device) {
        HANDLE handle{};
        hr(gpu->CreateSharedHandle(fence.Get(), nullptr, GENERIC_ALL, nullptr, &handle), "GPU share");
        const auto result = device->OpenSharedFence(handle, IID_PPV_ARGS(&fence11));
        CloseHandle(handle);
        hr(result, "Open GPU fence");
    }

    void connect(ID3D11Device* device) {
        if (!completed) throw std::runtime_error("GPU fence event unavailable");
        ComPtr<ID3D11Device5> dev;
        hr(device->QueryInterface(IID_PPV_ARGS(&dev)), "D3D11 device");
        ComPtr<ID3D11DeviceContext3> ctx;
        dev->GetImmediateContext3(&ctx);
        hr(ctx.As(&context), "D3D11 fence support");
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        hr(dev.As(&dxgi), "DXGI");
        hr(dxgi->GetAdapter(&adapter), "GPU adapter");
        hr(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&gpu)), "D3D12CreateDevice");
        D3D12_COMMAND_QUEUE_DESC q{};
        hr(gpu->CreateCommandQueue(&q, IID_PPV_ARGS(&queue)), "GPU queue");
        hr(gpu->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&fence)), "GPU fence");
        share_fence(dev.Get());
    }
    void share_image(ID3D11Device* device, UINT w, UINT h, DXGI_FORMAT format, bool writable,
        ComPtr<ID3D11Texture2D>& texture, ComPtr<ID3D12Resource>& image) {
        D3D11_TEXTURE2D_DESC td{};
        td.Width=w; td.Height=h;
        td.Format = format;
        td.MipLevels = td.ArraySize = td.SampleDesc.Count = 1;
        td.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
        if (writable) td.BindFlags |= D3D11_BIND_UNORDERED_ACCESS;
        td.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED;
        hr(device->CreateTexture2D(&td,nullptr,&texture), "GPU shared image");
        ComPtr<IDXGIResource1> resource;
        hr(texture.As(&resource),"GPU shared DXGI");
        HANDLE handle{};
        hr(resource->CreateSharedHandle(nullptr,DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE,
            nullptr,&handle),"GPU image handle");
        const auto opened = gpu->OpenSharedHandle(handle,IID_PPV_ARGS(&image));
        CloseHandle(handle);
        hr(opened,"GPU shared image import");
    }
    void await_input() {
        hr(context->Signal(fence11.Get(), ++sequence),"D3D11 signal");
        context->Flush();
        hr(queue->Wait(fence.Get(),sequence),"GPU wait for inputs");
    }
    void await_output() {
        hr(queue->Signal(fence.Get(), ++sequence),"GPU signal");
        hr(fence->SetEventOnCompletion(sequence,completed),"GPU completion");
        if (WaitForSingleObject(completed,5000)!=WAIT_OBJECT_0 || fence->GetCompletedValue()==UINT64_MAX)
            throw std::runtime_error("GPU device lost or stalled");
    }
};

struct NvidiaFlow {
    Library module{runtime()/L"Mirract.NvidiaFlow.dll"};
    using Open = unsigned(*)(ID3D11Device*,ID3D11Texture2D*,void**);
    using Run = unsigned(*)(void*,ID3D11DeviceContext*,ID3D11Resource*,ID3D11Resource*,bool);
    Run run{module.get<Run>("flow_run")};
    DestroyProvider close{module.get<DestroyProvider>("flow_close")};
    void* instance{};
    NvidiaFlow(ID3D11Device* device,ID3D11Texture2D* motion) {
        const auto error=module.get<Open>("flow_open")(device,motion,&instance);
        if (error) throw std::runtime_error(std::format("NVIDIA Optical Flow initialization failed: {:08X}",error));
    }
    ~NvidiaFlow() { if (instance) close(instance); }
};

// Both SDKs retain the last submitted real frame. A discontinuity requires
// priming the context with the previous source before requesting a midpoint.
fs::path ngx_cache() {
    wchar_t path[32768]{};
    const auto size = GetEnvironmentVariableW(L"LOCALAPPDATA", path, 32768);
    if (!size || size >= 32768) throw std::runtime_error("NGX cache unavailable");
    auto cache = fs::path(path) / L"Mirract" / L"NGX";
    fs::create_directories(cache);
    return cache;
}

int env_int_or(const wchar_t* name, int fallback) noexcept {
    wchar_t buf[32]{};
    const auto len = GetEnvironmentVariableW(name, buf, static_cast<DWORD>(std::size(buf)));
    if (!len || len >= std::size(buf)) return fallback;
    wchar_t* end{};
    const long val = std::wcstol(buf, &end, 10);
    return end == buf ? fallback : static_cast<int>(val);
}

struct VendorEngine final : FrameGenerator, GpuBridge {
    static constexpr unsigned QueryRingSize = 8;
    static constexpr unsigned QueriesPerSlot = 8;
    static constexpr unsigned AllocRingSize = 2;
    static constexpr unsigned MaxChunks = 5;
    struct QuerySlot {
        UINT64 fence_value{};
        UINT64 entry_qpc{};
        UINT64 cal_gpu{};
        UINT64 cal_cpu{};
        double predicted_first_ready_ms{};
        unsigned count{};
        bool active{};
        bool calibrated{};
        bool uses_out_fence{};
    };
    struct FrameSlot {
        ComPtr<ID3D12CommandAllocator> allocators[MaxChunks];
        ComPtr<ID3D12GraphicsCommandList> lists[MaxChunks];
        UINT64 end_fence{};
    };
    unsigned engine{};
    fs::path directory{runtime()}, cache;
    Library module;
    std::unique_ptr<NvidiaFlow> flow;
    bool use_hardware_flow{};
    bool async_pipeline{};
    int split_mode{1}; // 0=single, 1=1+rest, 2=2+rest, 3=per-frame
    GenerateFrame generate{module.get<GenerateFrame>("fg_run")};
    DestroyProvider destroy{module.get<DestroyProvider>("fg_close")};
    void* instance{};
    ComPtr<ID3D12CommandAllocator> allocator;
    ComPtr<ID3D12GraphicsCommandList> commands;
    // Separate unidirectional D3D12->D3D11 output fence for async GPU-side wait.
    // GpuBridge::fence (D3D11->D3D12) is only signaled by D3D11; fence_out is only signaled by D3D12.
    ComPtr<ID3D12Fence> fence_out;
    ComPtr<ID3D11Fence> fence_out11;
    UINT64 sequence_out{};
    FrameSlot frame_slots[AllocRingSize]{};
    unsigned slot_cursor{};
    UINT64 frame_ready_fence[6]{};
    UINT64 last_batch_end_fence{};
    UINT64 d3d11_waited_out_fence{};
    // Three inputs followed by up to five distinct ordered outputs.
    ComPtr<ID3D11Texture2D> shared[8];
    ComPtr<ID3D12Resource> images[8];
    GenerateIndexedFrame indexed{};
    unsigned maximum{2}, cached_count{};
    unsigned max_multiplier() const noexcept override { return maximum; }
    ComPtr<ID3D11RenderTargetView> motion, depth;
    UINT64 serial{};
    INT64 pts{}, last{};
    ID3D11Resource* last_frame{};

    // Low-overhead deferred timestamp query ring & CPU stage telemetry.
    ComPtr<ID3D12QueryHeap> query_heap;
    ComPtr<ID3D12Resource> query_readback;
    const UINT64* query_mapped{};
    UINT64 gpu_freq{};
    UINT64 qpc_freq{};
    QuerySlot query_slots[QueryRingSize]{};
    unsigned query_cursor{};
    mutable std::mutex telemetry_mutex;
    GenerationTelemetry stats{};
    std::uint64_t reset_epoch{};
    double ema_first_ready_ms{5.5};
    double ema_batch_ready_ms{6.5};
    UINT64 last_gpu_sample_qpc{};
    std::uint64_t total_first_frame_samples{};
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
    std::uint64_t test_spike_sample_idx{};
    double test_spike_ms{};
    bool test_spike_armed{};
#endif

    bool is_async() const noexcept override { return async_pipeline; }
    bool is_frame_ready(unsigned index) const noexcept override {
        if (!async_pipeline || !fence_out || index == 0 || index > 5) return true;
        const auto target = frame_ready_fence[index];
        if (!target) return true;
        const auto done = fence_out->GetCompletedValue();
        return done != UINT64_MAX && done >= target;
    }
    double estimated_first_ready_ms() const noexcept override {
        drain_completed_queries();
        std::lock_guard lock(telemetry_mutex);
        return ema_first_ready_ms;
    }
    double estimated_batch_ready_ms() const noexcept override {
        drain_completed_queries();
        std::lock_guard lock(telemetry_mutex);
        return ema_batch_ready_ms;
    }
    double last_sample_age_ms() const noexcept override {
        std::lock_guard lock(telemetry_mutex);
        if (!last_gpu_sample_qpc) return 0.0;
        return qpc_ms(last_gpu_sample_qpc, now_qpc());
    }
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
    void inject_first_ready_spike_for_test(std::uint64_t sample_idx, double spike_ms) noexcept override {
        std::lock_guard lock(telemetry_mutex);
        test_spike_sample_idx = sample_idx;
        test_spike_ms = spike_ms;
        test_spike_armed = spike_ms > 0.0;
    }
#endif

    static UINT64 now_qpc() noexcept {
        LARGE_INTEGER v{};
        QueryPerformanceCounter(&v);
        return static_cast<UINT64>(v.QuadPart);
    }
    double qpc_ms(UINT64 start, UINT64 end) const noexcept {
        return qpc_freq ? static_cast<double>(end - start) * 1000.0 / static_cast<double>(qpc_freq) : 0.0;
    }

    explicit VendorEngine(unsigned mode) : engine(mode),
        module(directory / (mode==Dlss ? L"Mirract.Dlss.dll" : L"Mirract.Fsr.dll")) {
        LARGE_INTEGER f{};
        QueryPerformanceFrequency(&f);
        qpc_freq = static_cast<UINT64>(f.QuadPart);
        if (engine == Dlss) {
            async_pipeline = env_int_or(L"MIRRACT_DLSS_ASYNC_PIPELINE", 1) != 0;
            split_mode = std::clamp(env_int_or(L"MIRRACT_DLSS_SPLIT_MODE", 1), 0, 3);
        }
    }
    void drain_out() {
        if (queue && fence_out && completed && SUCCEEDED(queue->Signal(fence_out.Get(), ++sequence_out)) &&
            SUCCEEDED(fence_out->SetEventOnCompletion(sequence_out, completed)))
            WaitForSingleObject(completed, 5000);
    }
    ~VendorEngine() override {
        drain_out();
        drain();
        if (query_readback && query_mapped) {
            D3D12_RANGE written{0, 0};
            query_readback->Unmap(0, &written);
            query_mapped = nullptr;
        }
        flow.reset();
        if (instance) destroy(instance);
    }
    unsigned mode() const noexcept override { return engine; }
    void timestamp(INT64 value) override { pts=value; }

    void drain_completed_queries() const noexcept {
        if (!query_mapped || !gpu_freq || !fence) return;
        const UINT64 done_in = fence->GetCompletedValue();
        const UINT64 done_out = fence_out ? fence_out->GetCompletedValue() : 0;
        if (done_in == UINT64_MAX || done_out == UINT64_MAX) return;
        auto* self = const_cast<VendorEngine*>(this);
        std::lock_guard lock(telemetry_mutex);
        for (unsigned s = 0; s < QueryRingSize; ++s) {
            auto& slot = self->query_slots[s];
            if (!slot.active) continue;
            const UINT64 done = slot.uses_out_fence ? done_out : done_in;
            if (slot.fence_value > done) continue;
            const UINT64* ts = query_mapped + s * QueriesPerSlot;
            const unsigned n = slot.count;
            if (n >= 1 && n <= 5 && ts[1] >= ts[0] && ts[n + 1] >= ts[0]) {
                const double inv_gpu_ms = 1000.0 / static_cast<double>(gpu_freq);
                const double first_ms = static_cast<double>(ts[1] - ts[0]) * inv_gpu_ms;
                double extra_ms = 0.0;
                for (unsigned i = 2; i <= n; ++i) {
                    if (ts[i] >= ts[i - 1]) extra_ms += static_cast<double>(ts[i] - ts[i - 1]) * inv_gpu_ms;
                }
                const double batch_ms = static_cast<double>(ts[n + 1] - ts[0]) * inv_gpu_ms;
                self->stats.gpu_dlss_first_ms += first_ms;
                self->stats.gpu_dlss_extra_ms += extra_ms;
                self->stats.gpu_extra_frames += (n > 1 ? n - 1 : 0);
                self->stats.gpu_batch_total_ms += batch_ms;
                ++self->stats.gpu_samples;
                if (slot.calibrated && qpc_freq) {
                    const double cal_offset_ms =
                        static_cast<double>(static_cast<INT64>(slot.cal_cpu - slot.entry_qpc)) * 1000.0 / static_cast<double>(qpc_freq);
                    const double g1_ready = cal_offset_ms +
                        static_cast<double>(static_cast<INT64>(ts[1] - slot.cal_gpu)) * inv_gpu_ms;
                    const double batch_ready = cal_offset_ms +
                        static_cast<double>(static_cast<INT64>(ts[n + 1] - slot.cal_gpu)) * inv_gpu_ms;
                    if (g1_ready >= 0.0 && g1_ready < 500.0 && batch_ready >= 0.0 && batch_ready < 500.0) {
                        self->stats.first_frame_ready_ms += g1_ready;
                        self->stats.batch_ready_ms += batch_ready;
                        ++self->stats.first_frame_samples;
                        ++self->total_first_frame_samples;
                        self->stats.last_actual_first_ready_ms = g1_ready;
                        if (slot.predicted_first_ready_ms > 0.0 && self->total_first_frame_samples > 2) {
                            self->stats.first_ready_pred_err_ms += std::abs(slot.predicted_first_ready_ms - g1_ready);
                            ++self->stats.first_ready_pred_samples;
                        }
                        // Ignore cold-start shader/NGX warmup spikes in the latency estimator.
                        if (self->total_first_frame_samples > 2) {
                            double observed_g1 = g1_ready;
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
                            if (self->test_spike_armed && self->stats.first_frame_samples >= self->test_spike_sample_idx) {
                                observed_g1 = self->test_spike_ms;
                                self->test_spike_armed = false;
                            }
#endif
                            const double clamped_g1 = std::clamp(observed_g1, 1.0, 40.0);
                            const double clamped_batch = std::clamp(std::max(batch_ready, clamped_g1), clamped_g1, 45.0);
                            const UINT64 cur_qpc = now_qpc();
                            const double sample_gap_ms = self->last_gpu_sample_qpc
                                ? qpc_ms(self->last_gpu_sample_qpc, cur_qpc) : 0.0;
                            self->last_gpu_sample_qpc = cur_qpc;
                            // Fast recovery weighting when fresh GPU feedback arrives after a stale skip gap
                            // (>200 ms), so a single probe immediately heals an outdated transient spike EMA.
                            const double alpha_first = (sample_gap_ms > 200.0)
                                ? (clamped_g1 < self->ema_first_ready_ms ? 0.80 : 0.45)
                                : 0.25;
                            const double alpha_batch = (sample_gap_ms > 200.0)
                                ? (clamped_batch < self->ema_batch_ready_ms ? 0.80 : 0.45)
                                : 0.25;
                            self->ema_first_ready_ms = self->ema_first_ready_ms * (1.0 - alpha_first) + clamped_g1 * alpha_first;
                            self->ema_batch_ready_ms = self->ema_batch_ready_ms * (1.0 - alpha_batch) + clamped_batch * alpha_batch;
                            self->stats.current_est_first_ready_ms = self->ema_first_ready_ms;
                        }
                    }
                }
            }
            slot.active = false;
        }
    }

    GenerationTelemetry telemetry() const noexcept override {
        drain_completed_queries();
        std::lock_guard lock(telemetry_mutex);
        return stats;
    }

    void reset_telemetry() noexcept override {
        drain_completed_queries();
        std::lock_guard lock(telemetry_mutex);
        stats = {};
        for (auto& slot : query_slots) slot.active = false;
    }

    void check(unsigned code, const char* stage) const {
        if (code) throw std::runtime_error(std::format("{} {} failed: {:08X}",
            engine==Dlss ? "DLSS-G" : "FSR FG",stage,code));
    }
    void submit(double* submit_ms = nullptr, double* fence_wait_ms = nullptr) {
        const auto t0 = now_qpc();
        hr(commands->Close(),"FG close");
        ID3D12CommandList* lists[]{commands.Get()};
        queue->ExecuteCommandLists(1,lists);
        const auto t1 = now_qpc();
        if (submit_ms) *submit_ms = qpc_ms(t0, t1);
        await_output();
        const auto t2 = now_qpc();
        if (fence_wait_ms) *fence_wait_ms = qpc_ms(t1, t2);
    }
    void initialize(ID3D11Device* device, UINT w, UINT h, bool nvidia) {
        connect(device);
        hr(gpu->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT,IID_PPV_ARGS(&allocator)),"FG allocator");
        hr(gpu->CreateCommandList(0,D3D12_COMMAND_LIST_TYPE_DIRECT,allocator.Get(),nullptr,
            IID_PPV_ARGS(&commands)),"FG command list");
        constexpr DXGI_FORMAT formats[]{DXGI_FORMAT_R8G8B8A8_UNORM,DXGI_FORMAT_R16G16_FLOAT,
            DXGI_FORMAT_R32_FLOAT,DXGI_FORMAT_R8G8B8A8_UNORM};
        // DLSS-G reads the stationary motion texture initialized on first use/reset.
        // Only FSR can have an external writer for the motion texture.
        use_hardware_flow = engine == Fsr && nvidia;
        for (int i=0; i<4; ++i) share_image(device,w,h,formats[i],i==3 || (use_hardware_flow && i==1),shared[i],images[i]);
        hr(device->CreateRenderTargetView(shared[1].Get(),nullptr,&motion),"FG motion");
        hr(device->CreateRenderTargetView(shared[2].Get(),nullptr,&depth),"FG depth");
        if (engine==Dlss) {
            cache = ngx_cache();
        }
        ProviderConfig config{gpu.Get(),commands.Get(),directory.c_str(),cache.c_str(),w,h};
        check(module.get<CreateProvider>("fg_open")(&config,&instance),"initialization");
        submit();
        if (engine == Dlss) {
            auto limit = reinterpret_cast<MaxGeneratedFrames>(GetProcAddress(module.module, "fg_max_generated"));
            indexed = reinterpret_cast<GenerateIndexedFrame>(GetProcAddress(module.module, "fg_run_indexed"));
            if (limit && indexed) maximum = 1 + std::clamp(limit(instance), 1U, 5U);
            for (unsigned i=4; i<maximum+2; ++i)
                share_image(device,w,h,formats[3],true,shared[i],images[i]);
            if (async_pipeline) {
                ComPtr<ID3D11Device5> dev5;
                hr(device->QueryInterface(IID_PPV_ARGS(&dev5)), "D3D11 device5 for async output fence");
                hr(gpu->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&fence_out)), "GPU output fence");
                HANDLE handle{};
                hr(gpu->CreateSharedHandle(fence_out.Get(), nullptr, GENERIC_ALL, nullptr, &handle), "GPU output fence share");
                const auto open_res = dev5->OpenSharedFence(handle, IID_PPV_ARGS(&fence_out11));
                CloseHandle(handle);
                hr(open_res, "Open GPU output fence");
                for (unsigned s = 0; s < AllocRingSize; ++s) {
                    for (unsigned c = 0; c < MaxChunks; ++c) {
                        hr(gpu->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT,
                            IID_PPV_ARGS(&frame_slots[s].allocators[c])), "FG ring allocator");
                        hr(gpu->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT,
                            frame_slots[s].allocators[c].Get(), nullptr,
                            IID_PPV_ARGS(&frame_slots[s].lists[c])), "FG ring list");
                        hr(frame_slots[s].lists[c]->Close(), "FG ring list close");
                    }
                }
            }
            // Initialize deferred timestamp query heap + readback ring for GPU timing.
            if (SUCCEEDED(queue->GetTimestampFrequency(&gpu_freq)) && gpu_freq > 0) {
                D3D12_QUERY_HEAP_DESC qhd{};
                qhd.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP;
                qhd.Count = QueryRingSize * QueriesPerSlot;
                if (SUCCEEDED(gpu->CreateQueryHeap(&qhd, IID_PPV_ARGS(&query_heap)))) {
                    D3D12_HEAP_PROPERTIES hp{D3D12_HEAP_TYPE_READBACK};
                    D3D12_RESOURCE_DESC rd{};
                    rd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
                    rd.Width = UINT64(QueryRingSize * QueriesPerSlot) * sizeof(UINT64);
                    rd.Height = 1;
                    rd.DepthOrArraySize = 1;
                    rd.MipLevels = 1;
                    rd.SampleDesc.Count = 1;
                    rd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
                    if (SUCCEEDED(gpu->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &rd,
                            D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&query_readback)))) {
                        void* mapped{};
                        if (SUCCEEDED(query_readback->Map(0, nullptr, &mapped)))
                            query_mapped = static_cast<const UINT64*>(mapped);
                    }
                }
            }
            logging::write(std::format("d3d_preview DLSS-G maximum={}x async={} split={}",
                maximum, async_pipeline ? 1 : 0, split_mode));
        }
    }

    void wait_fence_out_cpu(UINT64 target, double* wait_ms = nullptr) {
        if (!target || !fence_out) return;
        const auto done = fence_out->GetCompletedValue();
        if (done == UINT64_MAX) throw std::runtime_error("GPU device lost or stalled");
        if (done >= target) return;
        const auto t0 = now_qpc();
        hr(fence_out->SetEventOnCompletion(target, completed), "GPU output fence completion");
        if (WaitForSingleObject(completed, 5000) != WAIT_OBJECT_0 || fence_out->GetCompletedValue() == UINT64_MAX)
            throw std::runtime_error("GPU device lost or stalled");
        if (wait_ms) *wait_ms += qpc_ms(t0, now_qpc());
    }

    void gpu_wait_output_fence(UINT64 target) {
        if (!async_pipeline || !target || target <= d3d11_waited_out_fence) return;
        hr(context->Wait(fence_out11.Get(), target), "D3D11 GPU wait for DLSS output");
        d3d11_waited_out_fence = target;
    }

    void evaluate_async(ID3D11Resource* frame, bool reset, float ms, unsigned count, UINT64 entry_qpc, bool record_telemetry) {
        if (record_telemetry) drain_completed_queries();
        // Ensure previous D3D12 batch finished reading shared[0..2] and writing shared[3..7] on GPU
        // before D3D11 overwrites shared[0] or motion/depth.
        gpu_wait_output_fence(last_batch_end_fence);

        const auto t_copy0 = now_qpc();
        context->CopyResource(shared[0].Get(), frame);
        if (!serial || reset) {
            constexpr float flat[]{.9f,0,0,0}, stationary[4]{};
            context->ClearRenderTargetView(motion.Get(), stationary);
            context->ClearRenderTargetView(depth.Get(), flat);
        }
        const auto t_copy1 = now_qpc();
        await_input();
        const auto t_in = now_qpc();

        // Pick next command allocator ring slot; wait on CPU only if that older slot is still in flight.
        auto& fslot = frame_slots[slot_cursor];
        slot_cursor = (slot_cursor + 1) % AllocRingSize;
        double fence_wait_ms = 0.0;
        wait_fence_out_cpu(fslot.end_fence, &fence_wait_ms);

        // Partition generated subframes into chunks for early G1 release.
        std::pair<unsigned, unsigned> chunks[MaxChunks]{};
        unsigned chunk_count = 0;
        if (count == 1 || split_mode == 0) {
            chunks[chunk_count++] = {1, count};
        } else if (split_mode == 1) {
            chunks[chunk_count++] = {1, 1};
            chunks[chunk_count++] = {2, count};
        } else if (split_mode == 2) {
            const unsigned first_end = std::min(2U, count);
            chunks[chunk_count++] = {1, first_end};
            if (count > first_end) chunks[chunk_count++] = {first_end + 1, count};
        } else {
            for (unsigned i = 1; i <= count; ++i) chunks[chunk_count++] = {i, i};
        }

        const bool use_queries = record_telemetry && query_heap && query_mapped && count >= 1 && count <= 5;
        unsigned qslot_idx = 0;
        UINT base_q = 0;
        bool qslot_available = false;
        if (use_queries) {
            qslot_idx = query_cursor;
            if (!query_slots[qslot_idx].active) {
                base_q = qslot_idx * QueriesPerSlot;
                qslot_available = true;
            }
        }
        UINT64 cal_gpu = 0, cal_cpu = 0;
        const bool calibrated = qslot_available && SUCCEEDED(queue->GetClockCalibration(&cal_gpu, &cal_cpu));

        const UINT64 cur_serial = ++serial;
        double dlss_first_ms = 0.0, dlss_extra_ms = 0.0, submit_ms = 0.0;
        for (unsigned c = 0; c < chunk_count; ++c) {
            const auto [lo, hi] = chunks[c];
            auto* alloc = fslot.allocators[c].Get();
            auto* cmd = fslot.lists[c].Get();
            hr(alloc->Reset(), "FG ring allocator reset");
            hr(cmd->Reset(alloc, nullptr), "FG ring list reset");

            D3D12_RESOURCE_BARRIER barriers[8]{};
            unsigned nb = 0;
            for (unsigned r = 0; r < 3; ++r) {
                barriers[nb++].Transition = {images[r].Get(),
                    D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON,
                    D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE};
            }
            for (unsigned idx = lo; idx <= hi; ++idx) {
                barriers[nb++].Transition = {images[2 + idx].Get(),
                    D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON,
                    D3D12_RESOURCE_STATE_UNORDERED_ACCESS};
            }
            cmd->ResourceBarrier(nb, barriers);
            if (qslot_available && c == 0)
                cmd->EndQuery(query_heap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, base_q);

            VideoFrameInput input{cmd, images[0].Get(), images[1].Get(), images[2].Get(),
                images[3].Get(), cur_serial, ms, reset};
            if (count == 1) {
                const auto d0 = now_qpc();
                check(generate(instance, &input), "dispatch");
                dlss_first_ms = qpc_ms(d0, now_qpc());
                if (qslot_available)
                    cmd->EndQuery(query_heap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, base_q + 1);
            } else {
                for (unsigned idx = lo; idx <= hi; ++idx) {
                    input.output = images[2 + idx].Get();
                    const auto d0 = now_qpc();
                    check(indexed(instance, &input, count, idx), "multi-frame dispatch");
                    const double d_ms = qpc_ms(d0, now_qpc());
                    if (idx == 1) dlss_first_ms = d_ms;
                    else dlss_extra_ms += d_ms;
                    if (qslot_available)
                        cmd->EndQuery(query_heap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, base_q + idx);
                }
            }

            for (unsigned k = 0; k < nb; ++k)
                std::swap(barriers[k].Transition.StateBefore, barriers[k].Transition.StateAfter);
            cmd->ResourceBarrier(nb, barriers);
            if (qslot_available && c + 1 == chunk_count) {
                cmd->EndQuery(query_heap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, base_q + count + 1);
                cmd->ResolveQueryData(query_heap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, base_q, count + 2,
                    query_readback.Get(), UINT64(base_q) * sizeof(UINT64));
            }

            const auto s0 = now_qpc();
            hr(cmd->Close(), "FG ring close");
            ID3D12CommandList* cl[]{cmd};
            queue->ExecuteCommandLists(1, cl);
            hr(queue->Signal(fence_out.Get(), ++sequence_out), "GPU output signal");
            submit_ms += qpc_ms(s0, now_qpc());
            for (unsigned idx = lo; idx <= hi; ++idx) frame_ready_fence[idx] = sequence_out;
        }
        fslot.end_fence = sequence_out;
        last_batch_end_fence = sequence_out;

        if (qslot_available) {
            auto& qslot = query_slots[qslot_idx];
            qslot.fence_value = sequence_out;
            qslot.entry_qpc = entry_qpc;
            qslot.cal_gpu = cal_gpu;
            qslot.cal_cpu = cal_cpu;
            {
                std::lock_guard lock(telemetry_mutex);
                qslot.predicted_first_ready_ms = ema_first_ready_ms;
            }
            qslot.count = count;
            qslot.calibrated = calibrated;
            qslot.uses_out_fence = true;
            qslot.active = true;
            query_cursor = (query_cursor + 1) % QueryRingSize;
        }
        if (record_telemetry) {
            drain_completed_queries();
            std::lock_guard lock(telemetry_mutex);
            stats.cpu_copy_in_ms += qpc_ms(t_copy0, t_copy1);
            stats.cpu_handoff_in_ms += qpc_ms(t_copy1, t_in);
            stats.cpu_dlss_first_ms += dlss_first_ms;
            stats.cpu_dlss_extra_ms += dlss_extra_ms;
            stats.cpu_submit_ms += submit_ms;
            stats.cpu_fence_wait_ms += fence_wait_ms;
            ++stats.batches;
            stats.generated_frames += count;
        }
    }

    void evaluate(ID3D11Resource* frame, bool reset, float ms, unsigned count = 1, UINT64 entry_qpc = 0, bool record_telemetry = false) {
        if (async_pipeline && engine == Dlss) {
            evaluate_async(frame, reset, ms, count, entry_qpc, record_telemetry);
            return;
        }
        if (record_telemetry) drain_completed_queries();
        const auto t_copy0 = now_qpc();
        context->CopyResource(shared[0].Get(),frame);
        if (!serial || reset) {
            // Video has neither a depth buffer nor per-object motion vectors.
            // Prime with stationary vectors. FSR also has its own optical flow.
            constexpr float flat[]{.9f,0,0,0}, stationary[4]{};
            context->ClearRenderTargetView(motion.Get(),stationary);
            context->ClearRenderTargetView(depth.Get(),flat);
        }
        const auto t_copy1 = now_qpc();
        await_input();
        const auto t_in = now_qpc();
        hr(allocator->Reset(),"FG allocator reset");
        hr(commands->Reset(allocator.Get(),nullptr),"FG reset");
        D3D12_RESOURCE_BARRIER transitions[8]{};
        const unsigned resources = 3 + count;
        if (engine==Dlss) {
            for (unsigned i=0;i<resources;++i) transitions[i].Transition = {images[i].Get(),
                D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON,
                i>=3 ? D3D12_RESOURCE_STATE_UNORDERED_ACCESS : D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE};
            commands->ResourceBarrier(resources,transitions);
        }
        const bool use_queries = record_telemetry && engine == Dlss && query_heap && query_mapped && count >= 1 && count <= 5;
        unsigned slot_idx = 0;
        UINT base_q = 0;
        if (use_queries) {
            slot_idx = query_cursor;
            if (!query_slots[slot_idx].active) {
                base_q = slot_idx * QueriesPerSlot;
                commands->EndQuery(query_heap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, base_q);
            }
        }
        const bool slot_available = use_queries && !query_slots[slot_idx].active;
        VideoFrameInput input{commands.Get(),images[0].Get(),images[1].Get(),images[2].Get(),
            images[3].Get(),++serial,ms,reset};
        double dlss_first_ms = 0.0, dlss_extra_ms = 0.0;
        if (count == 1) {
            const auto d0 = now_qpc();
            check(generate(instance,&input),"dispatch");
            dlss_first_ms = qpc_ms(d0, now_qpc());
            if (slot_available) commands->EndQuery(query_heap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, base_q + 1);
        } else for (unsigned i=1; i<=count; ++i) {
            // All subframes share one real backbuffer ID, flow field and timestamp.
            input.output = images[2+i].Get();
            const auto d0 = now_qpc();
            check(indexed(instance,&input,count,i),"multi-frame dispatch");
            const double d_ms = qpc_ms(d0, now_qpc());
            if (i == 1) dlss_first_ms = d_ms;
            else dlss_extra_ms += d_ms;
            if (slot_available) commands->EndQuery(query_heap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, base_q + i);
        }
        if (engine==Dlss) {
            for (unsigned i=0;i<resources;++i)
                std::swap(transitions[i].Transition.StateBefore,transitions[i].Transition.StateAfter);
            commands->ResourceBarrier(resources,transitions);
        }
        if (slot_available) {
            commands->EndQuery(query_heap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, base_q + count + 1);
            commands->ResolveQueryData(query_heap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, base_q, count + 2,
                query_readback.Get(), UINT64(base_q) * sizeof(UINT64));
        }
        UINT64 cal_gpu = 0, cal_cpu = 0;
        const bool calibrated = slot_available && SUCCEEDED(queue->GetClockCalibration(&cal_gpu, &cal_cpu));
        double submit_ms = 0.0, fence_wait_ms = 0.0;
        submit(&submit_ms, &fence_wait_ms);
        if (slot_available) {
            auto& slot = query_slots[slot_idx];
            slot.fence_value = sequence;
            slot.entry_qpc = entry_qpc;
            slot.cal_gpu = cal_gpu;
            slot.cal_cpu = cal_cpu;
            {
                std::lock_guard lock(telemetry_mutex);
                slot.predicted_first_ready_ms = ema_first_ready_ms;
            }
            slot.count = count;
            slot.calibrated = calibrated;
            slot.uses_out_fence = false;
            slot.active = true;
            query_cursor = (query_cursor + 1) % QueryRingSize;
        }
        if (record_telemetry) {
            drain_completed_queries();
            std::lock_guard lock(telemetry_mutex);
            stats.cpu_copy_in_ms += qpc_ms(t_copy0, t_copy1);
            stats.cpu_handoff_in_ms += qpc_ms(t_copy1, t_in);
            stats.cpu_dlss_first_ms += dlss_first_ms;
            stats.cpu_dlss_extra_ms += dlss_extra_ms;
            stats.cpu_submit_ms += submit_ms;
            stats.cpu_fence_wait_ms += fence_wait_ms;
            ++stats.batches;
            stats.generated_frames += count;
        }
    }
    void run(ID3D11Resource* previous, ID3D11Resource* current, ID3D11Resource* output, float) override {
        generate_pair(previous,current,output,2,1);
    }
    void generate_pair(ID3D11Resource* previous, ID3D11Resource* current, ID3D11Resource* output,
                       unsigned multiplier, unsigned index) override {
        if (multiplier < 2 || multiplier > maximum || index == 0 || index >= multiplier)
            throw std::invalid_argument("Invalid frame generation index");
        const bool cache_hit = last_frame == current && pts == last && cached_count == multiplier - 1;
        if (cache_hit) {
            const auto t0 = now_qpc();
            gpu_wait_output_fence(frame_ready_fence[index]);
            context->CopyResource(output,shared[2+index].Get());
            const double out_ms = qpc_ms(t0, now_qpc());
            std::lock_guard lock(telemetry_mutex);
            stats.cpu_handoff_out_ms += out_ms;
            return;
        }
        if (index > 1 && last_frame == current && pts == last)
            throw std::logic_error("Stale DLSS-G frame pair");
        const auto entry_qpc = now_qpc();
        // Register CUDA interop on the preview thread only. Registering on the
        // model loader while this device is presenting can deadlock D3D11.
        if (use_hardware_flow && !serial) {
            ComPtr<ID3D11Device> device;
            context->GetDevice(&device);
            try {
                flow=std::make_unique<NvidiaFlow>(device.Get(),shared[1].Get());
                logging::write("d3d_preview NVIDIA Optical Flow enabled");
            } catch (const std::exception& error) {
                logging::write(std::format("d3d_preview using FSR internal flow only: {}",error.what()));
            }
        }
        const bool continuous=last>0 && pts>last && pts-last<1000000;
        const float ms=continuous ? float(pts-last)/10000.f : 1000.f/60;
        const bool reset=previous!=last_frame || !continuous;
        if (reset) evaluate(previous,true,ms);
        if (flow) {
            // Wait for the previous D3D12 reader before FSR's external motion update.
            gpu_wait_output_fence(last_batch_end_fence);
            const auto t_flow0 = now_qpc();
            check(flow->run(flow->instance,context.Get(),previous,current,reset),"hardware optical flow");
            const auto t_flow1 = now_qpc();
            std::lock_guard lock(telemetry_mutex);
            stats.cpu_flow_ms += qpc_ms(t_flow0, t_flow1);
        }
        evaluate(current,false,ms,multiplier-1,entry_qpc,true);
        cached_count=multiplier-1;
        const auto t_out0 = now_qpc();
        gpu_wait_output_fence(frame_ready_fence[index]);
        context->CopyResource(output,shared[2+index].Get());
        const double out_ms = qpc_ms(t_out0, now_qpc());
        {
            std::lock_guard lock(telemetry_mutex);
            stats.cpu_handoff_out_ms += out_ms;
        }
        last_frame=current;
        last=pts;
    }
};

struct RifeEngine final : FrameGenerator, GpuBridge {
    std::shared_ptr<OrtRuntime> rt;
    unsigned engine{}, w{}, h{}, pitch{}, rows{};
    ComPtr<IDMLDevice> ml;
    ComPtr<ID3D12DescriptorHeap> heap;
    ComPtr<ID3D12RootSignature> signature;
    ComPtr<ID3D12PipelineState> pipelines[2];
    ComPtr<ID3D12CommandAllocator> allocators[2];
    ComPtr<ID3D12GraphicsCommandList> lists[2];
    ComPtr<ID3D12Resource> tensors[2], images[3];
    ComPtr<ID3D11Texture2D> shared[3];
    OrtSessionOptions* options{};
    OrtSession* session{};
    OrtMemoryInfo* memory{};
    OrtValue* values[2]{};
    void* allocations[2]{};

    unsigned mode() const noexcept override { return engine; }

    ~RifeEngine() override {
        drain();
        if (!rt) return;
        for (auto* value : values) if (value) rt->api->ReleaseValue(value);
        for (auto* ptr : allocations) if (ptr) {
            auto* error = rt->dml->FreeGPUAllocation(ptr);
            if (error) rt->api->ReleaseStatus(error);
        }
        if (memory) rt->api->ReleaseMemoryInfo(memory);
        if (session) rt->api->ReleaseSession(session);
        if (options) rt->api->ReleaseSessionOptions(options);
    }

    void initialize(ID3D11Device* device, unsigned width, unsigned height, unsigned model) {
        engine = model;
        w = width; h = height;
        pitch = (w+63) & ~63U;
        rows = (h+63) & ~63U;
        rt = std::make_shared<OrtRuntime>();
        connect(device);
        hr(rt->direct.get<decltype(&DMLCreateDevice)>("DMLCreateDevice")(gpu.Get(),
            DML_CREATE_DEVICE_FLAG_NONE, IID_PPV_ARGS(&ml)), "DirectML device");
        auto& api = *rt->api;
        rt->check(api.CreateSessionOptions(&options));
        rt->check(api.DisableMemPattern(options));
        rt->check(api.SetSessionExecutionMode(options, ORT_SEQUENTIAL));
        rt->check(api.SetIntraOpNumThreads(options, 1));
        rt->check(api.AddFreeDimensionOverrideByName(options, "batch", 1));
        rt->check(api.AddFreeDimensionOverrideByName(options, "height", rows));
        rt->check(api.AddFreeDimensionOverrideByName(options, "width", pitch));
        rt->check(rt->dml->SessionOptionsAppendExecutionProvider_DML1(options, ml.Get(), queue.Get()));
        const auto file = runtime() / (model == RifeLite ? L"rife_v4.22_lite.onnx" : L"rife_v4.26.onnx");
        rt->check(api.CreateSession(rt->env, file.c_str(), options, &session));
        rt->check(api.CreateMemoryInfo("DML", OrtDeviceAllocator, 0, OrtMemTypeDefault, &memory));

        D3D12_DESCRIPTOR_HEAP_DESC hd{D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, 5,
            D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE, 0};
        hr(gpu->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&heap)), "DML descriptors");
        auto slot = heap->GetCPUDescriptorHandleForHeapStart();
        const UINT step = gpu->GetDescriptorHandleIncrementSize(hd.Type);
        D3D12_HEAP_PROPERTIES props{D3D12_HEAP_TYPE_DEFAULT};
        for (int i=0; i<3; ++i) {
            share_image(device,w,h,i==2 ? DXGI_FORMAT_R8G8B8A8_UNORM : DXGI_FORMAT_B8G8R8A8_UNORM,
                i==2,shared[i],images[i]);
            if (i<2) {
                gpu->CreateShaderResourceView(images[i].Get(),nullptr,slot);
                slot.ptr += step;
            }
        }
        for (int i=0; i<2; ++i) {
            const unsigned channels = i==0 ? 7 : 3;
            const UINT count = channels*pitch*rows;
            D3D12_RESOURCE_DESC bd{D3D12_RESOURCE_DIMENSION_BUFFER,0,UINT64(count)*4,1,1,1,
                DXGI_FORMAT_UNKNOWN,{1,0},D3D12_TEXTURE_LAYOUT_ROW_MAJOR,D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS};
            hr(gpu->CreateCommittedResource(&props,D3D12_HEAP_FLAG_NONE,&bd,D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                nullptr,IID_PPV_ARGS(&tensors[i])), "DML tensor");
            D3D12_UNORDERED_ACCESS_VIEW_DESC view{};
            view.Format = DXGI_FORMAT_R32_FLOAT;
            view.ViewDimension = D3D12_UAV_DIMENSION_BUFFER;
            view.Buffer.NumElements = count;
            gpu->CreateUnorderedAccessView(tensors[i].Get(),nullptr,&view,slot);
            slot.ptr += step;
            rt->check(rt->dml->CreateGPUAllocationFromD3DResource(tensors[i].Get(), &allocations[i]));
            const int64_t shape[]{1,channels,rows,pitch};
            rt->check(api.CreateTensorWithDataAsOrtValue(memory, allocations[i], bd.Width, shape, 4,
                ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT, &values[i]));
        }
        gpu->CreateUnorderedAccessView(images[2].Get(),nullptr,nullptr,slot);
        make_pipeline();
        logging::write(std::format("d3d_preview RIFE DirectML ready model={} size={}x{}",engine,w,h));
    }

    void make_pipeline() {
        D3D12_DESCRIPTOR_RANGE ranges[]{{D3D12_DESCRIPTOR_RANGE_TYPE_SRV,2,0,0,0},
            {D3D12_DESCRIPTOR_RANGE_TYPE_UAV,3,0,0,2}};
        D3D12_ROOT_PARAMETER params[2]{};
        params[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        params[0].DescriptorTable = {2,ranges};
        params[1].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
        params[1].Constants = {0,0,5};
        D3D12_ROOT_SIGNATURE_DESC desc{2,params};
        ComPtr<ID3DBlob> root;
        hr(D3D12SerializeRootSignature(&desc,D3D_ROOT_SIGNATURE_VERSION_1,&root,nullptr),"DML root");
        hr(gpu->CreateRootSignature(0,root->GetBufferPointer(),root->GetBufferSize(),
            IID_PPV_ARGS(&signature)), "DML signature");
        for (int i=0;i<2;++i) {
            ComPtr<ID3DBlob> code, errors;
            const auto compiled = D3DCompile(layout,sizeof(layout)-1,"RIFE format conversion",nullptr,nullptr,
                i==0?"pack":"unpack","cs_5_0",0,0,&code,&errors);
            if (FAILED(compiled) && errors) throw std::runtime_error(static_cast<char*>(errors->GetBufferPointer()));
            hr(compiled,"DML shader");
            D3D12_COMPUTE_PIPELINE_STATE_DESC pipeline{};
            pipeline.pRootSignature = signature.Get();
            pipeline.CS = {code->GetBufferPointer(),code->GetBufferSize()};
            hr(gpu->CreateComputePipelineState(&pipeline,IID_PPV_ARGS(&pipelines[i])), "DML format pipeline");
            hr(gpu->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT,IID_PPV_ARGS(&allocators[i])), "DML allocator");
            hr(gpu->CreateCommandList(0,D3D12_COMMAND_LIST_TYPE_DIRECT,allocators[i].Get(),
                nullptr,IID_PPV_ARGS(&lists[i])), "DML list");
            hr(lists[i]->Close(),"DML close");
        }
    }

    void convert(int i, float timestep) {
        auto* cmd = lists[i].Get();
        hr(allocators[i]->Reset(),"DML reset allocator");
        hr(cmd->Reset(allocators[i].Get(),pipelines[i].Get()),"DML reset list");
        cmd->SetComputeRootSignature(signature.Get());
        cmd->SetDescriptorHeaps(1,heap.GetAddressOf());
        cmd->SetComputeRootDescriptorTable(0,heap->GetGPUDescriptorHandleForHeapStart());
        const UINT dims[]{w,h,pitch,rows*pitch};
        cmd->SetComputeRoot32BitConstants(1,4,dims,0);
        cmd->SetComputeRoot32BitConstants(1,1,&timestep,4);
        auto transition = [&](bool before) {
            for (int j = i==0 ? 0 : 2; j < (i==0 ? 2 : 3); ++j) {
                D3D12_RESOURCE_BARRIER barrier{};
                barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
                const auto state = i==0 ? D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE : D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
                barrier.Transition = {images[j].Get(),0,before ? D3D12_RESOURCE_STATE_COMMON : state,
                    before ? state : D3D12_RESOURCE_STATE_COMMON};
                cmd->ResourceBarrier(1,&barrier);
            }
        };
        D3D12_RESOURCE_BARRIER uav{};
        uav.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
        if (i==1) cmd->ResourceBarrier(1,&uav);
        transition(true);
        cmd->Dispatch(pitch/8, rows/8, 1);
        transition(false);
        if (i==0) cmd->ResourceBarrier(1,&uav);
        hr(cmd->Close(),"DML close dispatch");
        ID3D12CommandList* batch[]{cmd};
        queue->ExecuteCommandLists(1,batch);
    }

    void run(ID3D11Resource* previous, ID3D11Resource* current, ID3D11Resource* output, float timestep) override {
        context->CopyResource(shared[0].Get(), previous);
        context->CopyResource(shared[1].Get(), current);
        await_input();
        convert(0,timestep);
        const char* input = "input";
        const char* result = "output";
        const OrtValue* src = values[0];
        rt->check(rt->api->Run(session,nullptr,&input,&src,1,&result,1,&values[1]));
        convert(1,timestep);
        await_output();
        context->CopyResource(output,shared[2].Get());
    }
};

} // namespace

void set_dlss_lifecycle_callback(DlssLifecycleCallback callback) noexcept {
    // Acquire invoke mutex so clearing the callback synchronously waits for any
    // in-flight native-to-managed callback invocation to finish before returning.
    std::lock_guard lock(lifecycle_invoke_mutex);
    lifecycle_callback = callback;
    lifecycle_has_callback.store(callback != nullptr, std::memory_order_release);
}

DlssLifecycleArm notify_dlss_first_init_begin() noexcept {
    if (lifecycle_state.load(std::memory_order_acquire) == 2 ||
        !lifecycle_has_callback.load(std::memory_order_acquire))
        return DlssLifecycleArm::NotNeeded;
    std::lock_guard lock(lifecycle_invoke_mutex);
    if (!lifecycle_callback || lifecycle_state.load(std::memory_order_relaxed) == 2)
        return DlssLifecycleArm::NotNeeded;
    if (lifecycle_active_inits == 0) {
        try {
            if (!lifecycle_callback(DlssLifecycleBegin)) return DlssLifecycleArm::Rejected;
        } catch (...) { return DlssLifecycleArm::Rejected; }
    }
    ++lifecycle_active_inits;
    lifecycle_state.store(1, std::memory_order_release);
    return DlssLifecycleArm::Armed;
}

void notify_dlss_first_output_ready() noexcept {
    if (lifecycle_state.load(std::memory_order_acquire) != 1) return;
    std::lock_guard lock(lifecycle_invoke_mutex);
    if (lifecycle_state.load(std::memory_order_relaxed) != 1) return;
    lifecycle_state.store(2, std::memory_order_release);
    lifecycle_active_inits = 0;
    if (lifecycle_callback) {
        try { lifecycle_callback(DlssLifecycleReady); } catch (...) {}
    }
}

void notify_dlss_first_init_aborted() noexcept {
    if (lifecycle_state.load(std::memory_order_acquire) != 1) return;
    std::lock_guard lock(lifecycle_invoke_mutex);
    if (lifecycle_state.load(std::memory_order_relaxed) != 1) return;
    if (lifecycle_active_inits > 0) --lifecycle_active_inits;
    if (lifecycle_active_inits == 0) {
        lifecycle_state.store(0, std::memory_order_release);
        if (lifecycle_callback) {
            try { lifecycle_callback(DlssLifecycleAborted); } catch (...) {}
        }
    }
}

bool has_frame_runtime() { return !runtime().empty(); }

bool set_frame_runtime(const wchar_t* directory) {
    if (!directory || !fs::path(directory).is_absolute() || !fs::is_directory(directory)) return false;
    std::lock_guard lock(runtime_mutex);
    // Never switch a running renderer to a different set of loaded DLLs.
    if (!runtime_directory.empty()) return runtime_directory == directory;
    runtime_directory = directory;
    return true;
}

unsigned query_capabilities(IDXGIAdapter* adapter, bool nvidia) {
    unsigned flags = nvidia ? NvidiaGpu : 0U;
    const auto directory = runtime();
    if (directory.empty()) return flags;
    const auto dlss = directory / L"Mirract.Dlss.dll";
    const auto fsr = directory / L"Mirract.Fsr.dll";
    const bool check_dlss = nvidia && fs::exists(dlss);
    if (!check_dlss && !fs::exists(fsr)) return flags;
    ComPtr<ID3D12Device> gpu;
    if (FAILED(D3D12CreateDevice(adapter, D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&gpu)))) return flags;
    auto supported = [&](const fs::path& dll, bool ngx) {
        try {
            Library library(dll);
            const auto cache = ngx ? ngx_cache() : fs::path{};
            const ProviderConfig cfg{gpu.Get(), nullptr, directory.c_str(), cache.c_str(), 0, 0};
            return library.get<QueryProvider>("fg_supported")(adapter, &cfg);
        } catch (const std::exception& error) {
            logging::write(std::format("d3d_preview capability query: {}", error.what()));
            return false;
        }
    };
    if (check_dlss && supported(dlss, true)) flags |= SupportsDlss;
    if (fs::exists(fsr) && supported(fsr, false)) flags |= SupportsFsr;
    return flags;
}

std::unique_ptr<FrameGenerator> create_generator(ID3D11Device* device, unsigned width, unsigned height,
    unsigned engine, bool nvidia) {
    if (runtime().empty()) throw std::runtime_error("Frame generation components are not installed");
    if (engine == Dlss || engine == Fsr) {
        if (engine == Dlss && !nvidia) throw std::runtime_error("DLSS-G requires an NVIDIA adapter");
        auto vendor=std::make_unique<VendorEngine>(engine);
        vendor->initialize(device,width,height,nvidia);
        return vendor;
    }
    if (engine != Auto && engine != Rife && engine != RifeLite)
        throw std::runtime_error("Unsupported frame generation provider");
    auto model = std::make_unique<RifeEngine>();
    model->initialize(device,width,height,engine==Rife ? Rife : RifeLite);
    return model;
}
} // namespace iPhoneMirror::renderer::detail
