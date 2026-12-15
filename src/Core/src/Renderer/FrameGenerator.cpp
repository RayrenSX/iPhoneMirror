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

struct VendorEngine final : FrameGenerator, GpuBridge {
    unsigned engine{};
    fs::path directory{runtime()}, cache;
    Library module;
    std::unique_ptr<NvidiaFlow> flow;
    bool use_hardware_flow{};
    GenerateFrame generate{module.get<GenerateFrame>("fg_run")};
    DestroyProvider destroy{module.get<DestroyProvider>("fg_close")};
    void* instance{};
    ComPtr<ID3D12CommandAllocator> allocator;
    ComPtr<ID3D12GraphicsCommandList> commands;
    ComPtr<ID3D11Texture2D> shared[4];
    ComPtr<ID3D12Resource> images[4];
    ComPtr<ID3D11RenderTargetView> motion, depth;
    UINT64 serial{};
    INT64 pts{}, last{};
    ID3D11Resource* last_frame{};

    explicit VendorEngine(unsigned mode) : engine(mode),
        module(directory / (mode==Dlss ? L"Mirract.Dlss.dll" : L"Mirract.Fsr.dll")) {}
    ~VendorEngine() override {
        drain();
        flow.reset();
        if (instance) destroy(instance);
    }
    unsigned mode() const noexcept override { return engine; }
    void timestamp(INT64 value) override { pts=value; }
    void check(unsigned code, const char* stage) const {
        if (code) throw std::runtime_error(std::format("{} {} failed: {:08X}",
            engine==Dlss ? "DLSS-G" : "FSR FG",stage,code));
    }
    void submit() {
        hr(commands->Close(),"FG close");
        ID3D12CommandList* lists[]{commands.Get()};
        queue->ExecuteCommandLists(1,lists);
        await_output();
    }
    void initialize(ID3D11Device* device, UINT w, UINT h, bool nvidia) {
        connect(device);
        hr(gpu->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT,IID_PPV_ARGS(&allocator)),"FG allocator");
        hr(gpu->CreateCommandList(0,D3D12_COMMAND_LIST_TYPE_DIRECT,allocator.Get(),nullptr,
            IID_PPV_ARGS(&commands)),"FG command list");
        constexpr DXGI_FORMAT formats[]{DXGI_FORMAT_R8G8B8A8_UNORM,DXGI_FORMAT_R16G16_FLOAT,
            DXGI_FORMAT_R32_FLOAT,DXGI_FORMAT_R8G8B8A8_UNORM};
        for (int i=0; i<4; ++i) share_image(device,w,h,formats[i],i==3 || (nvidia && i==1),shared[i],images[i]);
        hr(device->CreateRenderTargetView(shared[1].Get(),nullptr,&motion),"FG motion");
        hr(device->CreateRenderTargetView(shared[2].Get(),nullptr,&depth),"FG depth");
        use_hardware_flow = nvidia;
        if (engine==Dlss) {
            cache = ngx_cache();
        }
        ProviderConfig config{gpu.Get(),commands.Get(),directory.c_str(),cache.c_str(),w,h};
        check(module.get<CreateProvider>("fg_open")(&config,&instance),"initialization");
        submit();
    }
    void evaluate(ID3D11Resource* frame, bool reset, float ms) {
        context->CopyResource(shared[0].Get(),frame);
        if (!serial || reset) {
            // Video has neither a depth buffer nor per-object motion vectors.
            // Prime with stationary vectors. FSR also has its own optical flow.
            constexpr float flat[]{.9f,0,0,0}, stationary[4]{};
            context->ClearRenderTargetView(motion.Get(),stationary);
            context->ClearRenderTargetView(depth.Get(),flat);
        }
        await_input();
        hr(allocator->Reset(),"FG allocator reset");
        hr(commands->Reset(allocator.Get(),nullptr),"FG reset");
        D3D12_RESOURCE_BARRIER transitions[4]{};
        if (engine==Dlss) {
            for (int i=0;i<4;++i) transitions[i].Transition = {images[i].Get(),
                D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON,
                i==3 ? D3D12_RESOURCE_STATE_UNORDERED_ACCESS : D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE};
            commands->ResourceBarrier(4,transitions);
        }
        VideoFrameInput input{commands.Get(),images[0].Get(),images[1].Get(),images[2].Get(),
            images[3].Get(),++serial,ms,reset};
        check(generate(instance,&input),"dispatch");
        if (engine==Dlss) {
            for (auto& t : transitions) std::swap(t.Transition.StateBefore,t.Transition.StateAfter);
            commands->ResourceBarrier(4,transitions);
        }
        submit();
    }
    void run(ID3D11Resource* previous, ID3D11Resource* current, ID3D11Resource* output, float) override {
        // Register CUDA interop on the preview thread only. Registering on the
        // model loader while this device is presenting can deadlock D3D11.
        if (use_hardware_flow && !serial) {
            ComPtr<ID3D11Device> device;
            context->GetDevice(&device);
            try {
                flow=std::make_unique<NvidiaFlow>(device.Get(),shared[1].Get());
                logging::write("d3d_preview NVIDIA Optical Flow enabled");
            } catch (const std::exception& error) {
                if (engine==Dlss) throw;
                logging::write(std::format("d3d_preview using FSR internal flow only: {}",error.what()));
            }
        }
        const bool continuous=last>0 && pts>last && pts-last<1000000;
        const float ms=continuous ? float(pts-last)/10000.f : 1000.f/60;
        const bool reset=previous!=last_frame || !continuous;
        if (reset) evaluate(previous,true,ms);
        if (flow) check(flow->run(flow->instance,context.Get(),previous,current,reset),"hardware optical flow");
        evaluate(current,false,ms);
        context->CopyResource(output,shared[3].Get());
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
    const bool check_dlss = nvidia && fs::exists(dlss) && fs::exists(directory / L"Mirract.NvidiaFlow.dll");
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
