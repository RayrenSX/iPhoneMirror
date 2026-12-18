#include "FrameProvider.h"
#include <nvsdk_ngx_helpers_dlssg_d3d.h>
#include <atomic>
#include <cfloat>

namespace {
constexpr char ProjectId[] = "4d0b7c53-e4a0-48c2-bcfe-72f14fc71b30";
std::atomic_flag occupied{};
struct Dlss {
    ID3D12Device* device{};
    NVSDK_NGX_Parameter* params{};
    NVSDK_NGX_Handle* feature{};
    NVSDK_NGX_DLSSG_Opt_Eval_Params options{};
    NVSDK_NGX_FeatureCommonInfo info{};
    const wchar_t* directory{};
    bool owned{};
    unsigned max_generated{1};

    ~Dlss() {
        if (feature) NVSDK_NGX_D3D12_ReleaseFeature(feature);
        if (params) NVSDK_NGX_D3D12_DestroyParameters(params);
        if (device) NVSDK_NGX_D3D12_Shutdown1(device);
        if (owned) occupied.clear();
    }

    unsigned start(const ProviderConfig& cfg) {
        if (occupied.test_and_set()) return ERROR_BUSY;
        owned = true;
        directory = cfg.directory;
        info.PathListInfo = {&directory,1};
        auto code = NVSDK_NGX_D3D12_Init_with_ProjectID(ProjectId,
            NVSDK_NGX_ENGINE_TYPE_CUSTOM,"1.0",cfg.cache,cfg.device,&info);
        if (NVSDK_NGX_FAILED(code)) return code;
        device = cfg.device;
        code = NVSDK_NGX_D3D12_GetCapabilityParameters(&params);
        if (NVSDK_NGX_FAILED(code)) return code;
        int available{};
        unsigned long long wide{};
        params->Get(NVSDK_NGX_Parameter_FrameGeneration_Available,&available);
        params->Get(NVSDK_NGX_Parameter_FrameGeneration_Available,&wide);
        if (!available && !wide) return ERROR_NOT_SUPPORTED;
        unsigned supported{};
        if (NVSDK_NGX_SUCCEED(params->Get(NVSDK_NGX_DLSSG_Parameter_MultiFrameCountMax, &supported))
            && supported > 1) max_generated = supported > 5 ? 5 : supported;

        params->Set(NVSDK_NGX_DLSSG_Parameter_ResourceAlwaysProvided_Flags, unsigned(
            NVSDK_NGX_DLSSG_ResourceFlags_Backbuffer | NVSDK_NGX_DLSSG_ResourceFlags_MVecs |
            NVSDK_NGX_DLSSG_ResourceFlags_Depth));
        params->Set(NVSDK_NGX_DLSSG_Parameter_ResourceNeverProvided_Flags, unsigned(
            NVSDK_NGX_DLSSG_ResourceFlags_HUDLess | NVSDK_NGX_DLSSG_ResourceFlags_UI |
            NVSDK_NGX_DLSSG_ResourceFlags_UIAlpha | NVSDK_NGX_DLSSG_ResourceFlags_BidirectionalDistortionField));
        NVSDK_NGX_DLSSG_Create_Params create{cfg.width,cfg.height,DXGI_FORMAT_R8G8B8A8_UNORM,
            cfg.width,cfg.height,false};
        code = NGX_D3D12_CREATE_DLSSG(cfg.commands,1,1,&feature,params,&create);
        if (NVSDK_NGX_FAILED(code)) return code;

        // Fixed projection for a flat SDR video plane. No game camera data is available.
        auto& o = options;
        o.cameraNear = .1f;
        o.cameraFar = 1000;
        o.cameraFOV = 1.5707963f;
        o.cameraAspectRatio = float(cfg.width) / cfg.height;
        o.cameraRight[0] = o.cameraUp[1] = o.cameraFwd[2] = 1;
        for (int i=0; i<4; ++i)
            o.clipToPrevClip[i][i] = o.prevClipToClip[i][i] = o.clipToLensClip[i][i] = 1;
        const float z = o.cameraFar/(o.cameraFar-o.cameraNear);
        const float w = -o.cameraNear*z;
        o.cameraViewToClip[0][0] = 1/o.cameraAspectRatio;
        o.cameraViewToClip[1][1] = o.cameraViewToClip[2][3] = 1;
        o.cameraViewToClip[2][2] = z;
        o.cameraViewToClip[3][2] = w;
        o.clipToCameraView[0][0] = o.cameraAspectRatio;
        o.clipToCameraView[1][1] = o.clipToCameraView[3][2] = 1;
        o.clipToCameraView[2][3] = 1/w;
        o.clipToCameraView[3][3] = -z/w;
        o.mvecScale[0] = 1.f/cfg.width;
        o.mvecScale[1] = 1.f/cfg.height;
        o.cameraMotionIncluded = 1;
        o.motionVectorsInvalidValue = FLT_MAX;
        o.backbufferSubrectSize = o.outputInterpSubrectSize = o.mvecsSubrectSize =
            o.depthSubrectSize = {cfg.width,cfg.height};
        return 0;
    }

    unsigned run(const VideoFrameInput& f, unsigned count = 1, unsigned index = 1) {
        if (!index || index > count || count > max_generated) return ERROR_INVALID_PARAMETER;
        options.multiFrameCount = count;
        options.multiFrameIndex = index;
        NVSDK_NGX_D3D12_DLSSG_Eval_Params frame{};
        frame.pBackbuffer = f.color;
        frame.pDepth = f.depth;
        frame.pMVecs = f.motion;
        frame.pOutputInterpFrame = f.output;
        options.reset = f.reset;
        params->Set(NVSDK_NGX_DLSSG_Parameter_BackbufferFrameID,f.serial);
        auto code = NGX_D3D12_EVALUATE_DLSSG(f.commands,feature,params,&frame,&options);
        return NVSDK_NGX_FAILED(code) ? code : 0;
    }
};
}

// Discovery does not acquire the process-wide live DLSS context.
FG_EXPORT bool fg_supported(IDXGIAdapter* adapter, const ProviderConfig* cfg) {
    NVSDK_NGX_FeatureCommonInfo common{};
    auto directory = cfg->directory;
    common.PathListInfo = {&directory, 1};
    NVSDK_NGX_FeatureDiscoveryInfo request{};
    request.SDKVersion = NVSDK_NGX_Version_API;
    request.FeatureID = NVSDK_NGX_Feature_FrameGeneration;
    request.Identifier.IdentifierType = NVSDK_NGX_Application_Identifier_Type_Project_Id;
    request.Identifier.v.ProjectDesc = {ProjectId, NVSDK_NGX_ENGINE_TYPE_CUSTOM, "1.0"};
    request.ApplicationDataPath = cfg->cache;
    request.FeatureInfo = &common;
    NVSDK_NGX_FeatureRequirement result{};
    return NVSDK_NGX_SUCCEED(NVSDK_NGX_D3D12_GetFeatureRequirements(adapter, &request, &result)) &&
        result.FeatureSupported == NVSDK_NGX_FeatureSupportResult_Supported;
}

FG_EXPORT unsigned fg_open(const ProviderConfig* cfg, void** out) { return create_provider<Dlss>(cfg,out); }
FG_EXPORT unsigned fg_run(void* ctx,const VideoFrameInput* f) { return static_cast<Dlss*>(ctx)->run(*f); }
FG_EXPORT unsigned fg_max_generated(void* ctx) { return static_cast<Dlss*>(ctx)->max_generated; }
FG_EXPORT unsigned fg_run_indexed(void* ctx, const VideoFrameInput* f, unsigned count, unsigned index) {
    return static_cast<Dlss*>(ctx)->run(*f, count, index);
}
FG_EXPORT void fg_close(void* ctx) { delete static_cast<Dlss*>(ctx); }
