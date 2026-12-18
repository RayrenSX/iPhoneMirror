#pragma once
#include <d3d12.h>
#include <dxgi.h>

// C ABI between the optional SDK modules and the preview's GPU queue.
// Each module owns its context. The caller owns textures and GPU fences.
struct VideoFrameInput {
    ID3D12GraphicsCommandList* commands;
    ID3D12Resource* color;
    ID3D12Resource* motion;
    ID3D12Resource* depth;
    ID3D12Resource* output;
    UINT64 serial;
    float interval_ms;
    bool reset;
};
struct ProviderConfig {
    ID3D12Device* device;
    ID3D12GraphicsCommandList* commands;
    const wchar_t* directory;
    const wchar_t* cache;
    UINT width, height;
};
using QueryProvider = bool(*)(IDXGIAdapter*, const ProviderConfig*);
using CreateProvider = unsigned(*)(const ProviderConfig*, void**);
using GenerateFrame = unsigned(*)(void*, const VideoFrameInput*);
// Optional DLSS-G extension. Keep the original ABI usable with 2x-only packages.
using MaxGeneratedFrames = unsigned(*)(void*);
using GenerateIndexedFrame = unsigned(*)(void*, const VideoFrameInput*, unsigned, unsigned);
using DestroyProvider = void(*)(void*);

#ifdef MIRRACT_PROVIDER
#include <memory>
#include <stdexcept>
#define FG_EXPORT extern "C" __declspec(dllexport)
template<class T>
unsigned create_provider(const ProviderConfig* cfg, void** result) noexcept {
    try {
        auto owner = std::make_unique<T>();
        const auto status = owner->start(*cfg);
        if (!status) *result = owner.release();
        return status;
    } catch (...) { return E_FAIL; }
}
#endif
