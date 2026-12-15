#include <d3d11.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <nvOpticalFlowCuda.h>
#include <cudaD3D11.h>
#include <memory>

// Use NVIDIA's 1x1 hardware flow field directly. The only shader converts
// the SDK's signed S10.5 vector format to the float pixel units used by FG.
namespace {
using Microsoft::WRL::ComPtr;
void check(int code) { if (code) throw code; }
struct Driver {
    HMODULE module;
    explicit Driver(const wchar_t* name) : module(LoadLibraryExW(name,nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32)) {
        if (!module) throw int(ERROR_MOD_NOT_FOUND);
    }
    ~Driver() { FreeLibrary(module); }
    template<typename T> T resolve(const char* name) {
        auto ptr=GetProcAddress(module,name);
        if (!ptr) throw int(ERROR_PROC_NOT_FOUND);
        return reinterpret_cast<T>(ptr);
    }
};
struct HardwareFlow {
    Driver cuda{L"nvcuda.dll"}, flow{L"nvofapi64.dll"};
    decltype(&cuCtxPushCurrent) push=cuda.resolve<decltype(push)>("cuCtxPushCurrent_v2");
    decltype(&cuCtxPopCurrent) pop=cuda.resolve<decltype(pop)>("cuCtxPopCurrent_v2");
    decltype(&cuDevicePrimaryCtxRelease) release=cuda.resolve<decltype(release)>("cuDevicePrimaryCtxRelease_v2");
    decltype(&cuGraphicsUnregisterResource) unregister=cuda.resolve<decltype(unregister)>("cuGraphicsUnregisterResource");
    decltype(&cuGraphicsMapResources) map=cuda.resolve<decltype(map)>("cuGraphicsMapResources");
    decltype(&cuGraphicsUnmapResources) unmap=cuda.resolve<decltype(unmap)>("cuGraphicsUnmapResources");
    decltype(&cuGraphicsSubResourceGetMappedArray) array=cuda.resolve<decltype(array)>("cuGraphicsSubResourceGetMappedArray");
    decltype(&cuMemcpy2D) copy=cuda.resolve<decltype(copy)>("cuMemcpy2D_v2");
    CUdevice ordinal{};
    CUcontext context{};
    CUgraphicsResource registered[3]{};
    NV_OF_CUDA_API_FUNCTION_LIST api{};
    NvOFHandle session{};
    NvOFGPUBufferHandle buffers[3]{};
    ComPtr<ID3D11Texture2D> textures[3];
    ComPtr<ID3D11ShaderResourceView> src;
    ComPtr<ID3D11UnorderedAccessView> dst;
    ComPtr<ID3D11ComputeShader> convert;
    UINT width{},height{};

    struct Current {
        HardwareFlow& owner;
        explicit Current(HardwareFlow& of) : owner(of) { check(owner.push(owner.context)); }
        ~Current() { CUcontext old{}; owner.pop(&old); }
    };
    ~HardwareFlow() {
        if (!context) return;
        if (push(context)==CUDA_SUCCESS) {
            for (auto b : buffers) if (b) api.nvOFDestroyGPUBufferCuda(b);
            if (session) api.nvOFDestroy(session);
            for (auto r : registered) if (r) unregister(r);
            CUcontext old{};
            pop(&old);
        }
        release(ordinal);
    }
    void start(ID3D11Device* device, ID3D11Texture2D* output) {
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        check(device->QueryInterface(IID_PPV_ARGS(&dxgi)));
        check(dxgi->GetAdapter(&adapter));
        check(cuda.resolve<decltype(&cuInit)>("cuInit")(0));
        check(cuda.resolve<decltype(&cuD3D11GetDevice)>("cuD3D11GetDevice")(&ordinal,adapter.Get()));
        check(cuda.resolve<decltype(&cuDevicePrimaryCtxRetain)>("cuDevicePrimaryCtxRetain")(&context,ordinal));
        Current active(*this);
        check(flow.resolve<decltype(&NvOFAPICreateInstanceCuda)>("NvOFAPICreateInstanceCuda")(NV_OF_API_VERSION,&api));
        check(api.nvCreateOpticalFlowCuda(context,&session));
        D3D11_TEXTURE2D_DESC td{};
        output->GetDesc(&td);
        width=td.Width;
        height=td.Height;
        NV_OF_INIT_PARAMS init{};
        init.width=width;
        init.height=height;
        init.outGridSize=NV_OF_OUTPUT_VECTOR_GRID_SIZE_1;
        init.mode=NV_OF_MODE_OPTICALFLOW;
        init.perfLevel=NV_OF_PERF_LEVEL_MEDIUM;
        check(api.nvOFInit(session,&init));
        auto reg=cuda.resolve<decltype(&cuGraphicsD3D11RegisterResource)>("cuGraphicsD3D11RegisterResource");
        td.MiscFlags=0;
        td.BindFlags=D3D11_BIND_SHADER_RESOURCE;
        for (int i=0;i<3;++i) {
            td.Format=i==2 ? DXGI_FORMAT_R16G16_SINT : DXGI_FORMAT_R8G8B8A8_UNORM;
            check(device->CreateTexture2D(&td,nullptr,&textures[i]));
            check(reg(&registered[i],textures[i].Get(),0));
            NV_OF_BUFFER_DESCRIPTOR desc{width,height,i==2 ? NV_OF_BUFFER_USAGE_OUTPUT : NV_OF_BUFFER_USAGE_INPUT,
                i==2 ? NV_OF_BUFFER_FORMAT_SHORT2 : NV_OF_BUFFER_FORMAT_ABGR8};
            check(api.nvOFCreateGPUBufferCuda(session,&desc,NV_OF_CUDA_BUFFER_TYPE_CUARRAY,&buffers[i]));
        }
        check(device->CreateShaderResourceView(textures[2].Get(),nullptr,&src));
        check(device->CreateUnorderedAccessView(output,nullptr,&dst));
        constexpr char code[]=R"(
            Texture2D<int2> packed : register(t0);
            RWTexture2D<float2> motion : register(u0);
            [numthreads(8,8,1)] void main(uint3 p:SV_DispatchThreadID) {
                motion[p.xy]=float2(packed[p.xy]) / 32.0;
            })";
        ComPtr<ID3DBlob> blob;
        check(D3DCompile(code,sizeof(code)-1,nullptr,nullptr,nullptr,"main","cs_5_0",0,0,&blob,nullptr));
        check(device->CreateComputeShader(blob->GetBufferPointer(),blob->GetBufferSize(),nullptr,&convert));
    }
    void transfer(int i) {
        CUarray image{};
        check(array(&image,registered[i],0,0));
        auto data=api.nvOFGPUBufferGetCUarray(buffers[i]);
        CUDA_MEMCPY2D region{};
        region.WidthInBytes=width*4;
        region.Height=height;
        region.srcMemoryType=region.dstMemoryType=CU_MEMORYTYPE_ARRAY;
        region.srcArray=i==2 ? data : image;
        region.dstArray=i==2 ? image : data;
        check(copy(&region));
    }
    void run(ID3D11DeviceContext* ctx, ID3D11Resource* previous, ID3D11Resource* current, bool reset) {
        Current active(*this);
        ctx->CopyResource(textures[0].Get(),current);
        ctx->CopyResource(textures[1].Get(),previous);
        check(map(3,registered,nullptr));
        try {
            transfer(0);
            transfer(1);
            NV_OF_EXECUTE_INPUT_PARAMS input{};
            input.inputFrame=buffers[0];
            input.referenceFrame=buffers[1];
            input.disableTemporalHints=static_cast<NV_OF_BOOL>(reset);
            NV_OF_EXECUTE_OUTPUT_PARAMS output{};
            output.outputBuffer=buffers[2];
            check(api.nvOFExecute(session,&input,&output));
            transfer(2);
        } catch (...) { unmap(3,registered,nullptr); throw; }
        check(unmap(3,registered,nullptr));
        ctx->CSSetShader(convert.Get(),nullptr,0);
        ctx->CSSetShaderResources(0,1,src.GetAddressOf());
        ctx->CSSetUnorderedAccessViews(0,1,dst.GetAddressOf(),nullptr);
        ctx->Dispatch((width+7)/8,(height+7)/8,1);
        ID3D11ShaderResourceView* empty{};
        ID3D11UnorderedAccessView* none{};
        ctx->CSSetShaderResources(0,1,&empty);
        ctx->CSSetUnorderedAccessViews(0,1,&none,nullptr);
        ctx->CSSetShader(nullptr,nullptr,0);
    }
};
}
#define FLOW_EXPORT extern "C" __declspec(dllexport)
FLOW_EXPORT unsigned flow_open(ID3D11Device* dev, ID3D11Texture2D* motion, void** result) noexcept {
    try {
        auto session=std::make_unique<HardwareFlow>();
        session->start(dev,motion);
        *result=session.release();
        return 0;
    } catch (int error) { return error; } catch (...) { return E_FAIL; }
}
FLOW_EXPORT unsigned flow_run(void* ctx,ID3D11DeviceContext* device,ID3D11Resource* previous,
    ID3D11Resource* current,bool reset) noexcept {
    try { static_cast<HardwareFlow*>(ctx)->run(device,previous,current,reset); return 0; }
    catch (int error) { return error; } catch (...) { return E_FAIL; }
}
FLOW_EXPORT void flow_close(void* ctx) { delete static_cast<HardwareFlow*>(ctx); }
