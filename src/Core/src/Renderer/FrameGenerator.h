#pragma once

#include <d3d11.h>
#include <memory>

namespace iPhoneMirror::renderer::detail {

// Values 1..4 and 7 are retired. Never interpret an old preference as a new engine.
enum FrameEngine : unsigned { Auto = 0, RifeLite = 5, Rife = 6, Unavailable = 8, SdrRequired = 9, Overloaded = 10, Dlss = 11, Fsr = 12 };

enum AdapterCapability : unsigned { NvidiaGpu = 1, SupportsDlss = 2, SupportsFsr = 4 };
bool has_frame_runtime();
bool set_frame_runtime(const wchar_t* directory);
unsigned query_capabilities(IDXGIAdapter* adapter, bool nvidia);

struct FrameGenerator {
    virtual ~FrameGenerator() = default;
    virtual unsigned mode() const noexcept = 0;
    virtual void timestamp(INT64) {}
    virtual void run(ID3D11Resource* previous, ID3D11Resource* current,
        ID3D11Resource* output, float timestep) = 0;
};

std::unique_ptr<FrameGenerator> create_generator(ID3D11Device* device, unsigned width, unsigned height,
    unsigned engine, bool nvidia);
}
