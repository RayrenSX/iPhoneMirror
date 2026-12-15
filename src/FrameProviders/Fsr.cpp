#include "FrameProvider.h"
#include <api/include/ffx_api_loader.h>
#include <api/include/dx12/ffx_api_dx12.h>
#include <framegeneration/include/ffx_framegeneration.h>
#include <filesystem>
#include <string_view>
#include <vector>

namespace {
struct Fsr {
    HMODULE loader{}, provider{};
    ffxFunctions api{};
    ffxContext context{};
    UINT width{}, height{};

    ~Fsr() {
        if (context) api.DestroyContext(&context, nullptr);
        if (provider) FreeLibrary(provider);
        if (loader) FreeLibrary(loader);
    }

    unsigned query(const ProviderConfig& cfg, ffxOverrideVersion& selected) {
        const auto load = [&](const wchar_t* name) {
            auto path = std::filesystem::path(cfg.directory) / name;
            return LoadLibraryExW(path.c_str(), nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        };
        loader = load(L"amd_fidelityfx_loader_dx12.dll");
        provider = load(L"amd_fidelityfx_framegeneration_dx12.dll");
        if (!loader || !provider) return ERROR_MOD_NOT_FOUND;
        ffxLoadFunctions(&api,loader);
        if (!api.CreateContext || !api.DestroyContext || !api.Configure || !api.Dispatch || !api.Query)
            return ERROR_PROC_NOT_FOUND;
        uint64_t count{};
        ffxQueryDescGetVersions versions{};
        versions.header.type = FFX_API_QUERY_DESC_TYPE_GET_VERSIONS;
        versions.createDescType = FFX_API_CREATE_CONTEXT_DESC_TYPE_FRAMEGENERATION;
        versions.device = cfg.device;
        versions.outputCount = &count;
        if (api.Query(nullptr,&versions.header) || !count || count>64) return ERROR_NOT_SUPPORTED;
        std::vector<uint64_t> ids(count);
        std::vector<const char*> names(count);
        versions.versionIds = ids.data();
        versions.versionNames = names.data();
        if (api.Query(nullptr,&versions.header) || count>ids.size()) return ERROR_NOT_SUPPORTED;
        selected.header.type = FFX_API_DESC_TYPE_OVERRIDE_VERSION;
        for (size_t i=0; i<count; ++i) {
            if (names[i] && std::string_view(names[i]).find("3.1.") != std::string_view::npos)
                selected.versionId = (std::max)(selected.versionId,ids[i]);
        }
        return selected.versionId ? 0 : ERROR_NOT_SUPPORTED;
    }

    unsigned start(const ProviderConfig& cfg) {
        width = cfg.width;
        height = cfg.height;
        ffxOverrideVersion selected{};
        if (auto error = query(cfg, selected)) return error;
        ffxCreateContextDescFrameGenerationVersion version{};
        version.header = {FFX_API_CREATE_CONTEXT_DESC_TYPE_FRAMEGENERATION_VERSION, &selected.header};
        version.version = FFX_FRAMEGENERATION_VERSION;
        ffxCreateBackendDX12Desc backend{};
        backend.header = {FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12, &version.header};
        backend.device = cfg.device;
        ffxCreateContextDescFrameGeneration create{};
        create.header = {FFX_API_CREATE_CONTEXT_DESC_TYPE_FRAMEGENERATION, &backend.header};
        create.flags = FFX_FRAMEGENERATION_ENABLE_DISPLAY_RESOLUTION_MOTION_VECTORS;
        create.displaySize = create.maxRenderSize = {width,height};
        create.backBufferFormat = ffxApiGetSurfaceFormatDX12(DXGI_FORMAT_R8G8B8A8_UNORM);
        const auto status = api.CreateContext(&context,&create.header,nullptr);
        if (status) return status;
        ffxQueryGetProviderVersion actual{};
        actual.header.type = FFX_API_QUERY_DESC_TYPE_GET_PROVIDER_VERSION;
        if (api.Query(&context,&actual.header) || actual.versionId != selected.versionId)
            return ERROR_REVISION_MISMATCH;
        return 0;
    }

    unsigned run(const VideoFrameInput& f) {
        ffxConfigureDescFrameGeneration config{};
        config.header.type = FFX_API_CONFIGURE_DESC_TYPE_FRAMEGENERATION;
        config.flags = FFX_FRAMEGENERATION_FLAG_NO_SWAPCHAIN_CONTEXT_NOTIFY;
        config.frameGenerationEnabled = true;
        config.frameID = f.serial;
        config.generationRect = {0,0,int(width),int(height)};
        if (auto code = api.Configure(&context,&config.header)) return code;

        ffxDispatchDescFrameGenerationPrepareV2 prep{};
        prep.header.type = FFX_API_DISPATCH_DESC_TYPE_FRAMEGENERATION_PREPARE_V2;
        prep.commandList = f.commands;
        prep.frameID = f.serial;
        prep.renderSize = {width,height};
        prep.motionVectorScale = {1,1};
        prep.frameTimeDelta = f.interval_ms;
        prep.reset = f.reset;
        prep.cameraNear = 0.1f;
        prep.cameraFar = 1000;
        prep.cameraFovAngleVertical = 1.5707963f;
        prep.viewSpaceToMetersFactor = 1;
        prep.cameraRight[0] = prep.cameraUp[1] = prep.cameraForward[2] = 1;
        prep.depth = ffxApiGetResourceDX12(f.depth, FFX_API_RESOURCE_STATE_COMMON);
        prep.motionVectors = ffxApiGetResourceDX12(f.motion, FFX_API_RESOURCE_STATE_COMMON);
        if (auto code = api.Dispatch(&context,&prep.header)) return code;

        ffxDispatchDescFrameGeneration generate{};
        generate.header.type = FFX_API_DISPATCH_DESC_TYPE_FRAMEGENERATION;
        generate.commandList = f.commands;
        generate.frameID = f.serial;
        generate.reset = f.reset;
        generate.presentColor = ffxApiGetResourceDX12(f.color, FFX_API_RESOURCE_STATE_COMMON);
        generate.outputs[0] = ffxApiGetResourceDX12(f.output, FFX_API_RESOURCE_STATE_COMMON);
        generate.numGeneratedFrames = 1;
        generate.generationRect = config.generationRect;
        generate.backbufferTransferFunction = FFX_API_BACKBUFFER_TRANSFER_FUNCTION_SRGB;
        generate.minMaxLuminance[1] = 1000;
        return api.Dispatch(&context,&generate.header);
    }
};
}

FG_EXPORT bool fg_supported(IDXGIAdapter*, const ProviderConfig* cfg) noexcept {
    try {
        ffxOverrideVersion selected{};
        return Fsr{}.query(*cfg, selected) == 0;
    } catch (...) { return false; }
}

FG_EXPORT unsigned fg_open(const ProviderConfig* cfg, void** out) { return create_provider<Fsr>(cfg,out); }
FG_EXPORT unsigned fg_run(void* ctx,const VideoFrameInput* f) { return static_cast<Fsr*>(ctx)->run(*f); }
FG_EXPORT void fg_close(void* ctx) { delete static_cast<Fsr*>(ctx); }
