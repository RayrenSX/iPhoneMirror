// Run explicitly on a supported RTX system against a staged component directory.
#include "Renderer/FrameGenerator.h"
#include <wrl/client.h>
#include <dxgi1_3.h>
#include <array>
#include <cstdio>
#include <stdexcept>
#include <string_view>
#include <vector>
#include <chrono>
#include <cmath>

using Microsoft::WRL::ComPtr;
using namespace iPhoneMirror::renderer::detail;

static void check(HRESULT hr) {
    if (FAILED(hr)) throw std::runtime_error("D3D operation failed");
}

int wmain(int argc, wchar_t** argv) try {
    if ((argc != 2 && argc != 3) || !set_frame_runtime(argv[1])) return 2;
    if (argc == 3 && std::wstring_view(argv[2]) != L"16") return 2;
    const unsigned step = argc == 3 ? 16 : 12;
    ComPtr<IDXGIFactory1> factory;
    check(CreateDXGIFactory1(IID_PPV_ARGS(&factory)));
    ComPtr<IDXGIAdapter1> adapter;
    for (UINT i = 0; ; ++i) {
        if (factory->EnumAdapters1(i, &adapter) != S_OK) return 77;
        DXGI_ADAPTER_DESC1 desc{};
        check(adapter->GetDesc1(&desc));
        if (desc.VendorId == 0x10de) break;
    }
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> ctx;
    check(D3D11CreateDevice(adapter.Get(),D3D_DRIVER_TYPE_UNKNOWN,nullptr,0,nullptr,0,
        D3D11_SDK_VERSION,&device,nullptr,&ctx));
    constexpr unsigned w = 960, h = 540;
    auto engine = create_generator(device.Get(),w,h,Dlss,true);
    const auto maximum = engine->max_multiplier();
    std::printf("max=%ux\n",maximum);
    if (maximum < 3) return 77;
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width=w; desc.Height=h;
    desc.Format=DXGI_FORMAT_R8G8B8A8_UNORM;
    desc.MipLevels=desc.ArraySize=desc.SampleDesc.Count=1;
    desc.BindFlags=D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
    ComPtr<ID3D11Texture2D> source[2], output, read;
    for (auto& image : source) check(device->CreateTexture2D(&desc,nullptr,&image));
    check(device->CreateTexture2D(&desc,nullptr,&output));
    desc.Usage=D3D11_USAGE_STAGING;
    desc.BindFlags=0;
    desc.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
    check(device->CreateTexture2D(&desc,nullptr,&read));
    std::vector<unsigned> pixels(w*h);
    // A high contrast textured card translates 12 or 16 pixels each frame.
    unsigned tick=0;
    auto upload=[&] {
        const unsigned left=70+tick*step;
        for (unsigned y=0;y<h;++y) for(unsigned x=0;x<w;++x) {
            const unsigned level=(x>=left && x<left+160 && y>90 && y<450)
                ? 160+((x-left)*73+y*43)%96 : 0;
            pixels[y*w+x]=0xff000000 | (level*0x10101);
        }
        ctx->UpdateSubresource(source[tick%2].Get(),0,nullptr,pixels.data(),w*4,0);
    };
    upload();
    bool passed=true;
    for (unsigned m=2;m<=maximum;++m) {
        double elapsed=0;
        for (int pair=0;pair<8;++pair) {
            ++tick;
            upload();
            engine->timestamp(tick*166667LL);
            double prior=-1;
            for(unsigned i=1;i<m;++i) {
                auto start=std::chrono::steady_clock::now();
                engine->generate_pair(source[(tick+1)%2].Get(),source[tick%2].Get(),output.Get(),m,i);
                if (pair>=3 && i==1) elapsed+=std::chrono::duration<double,std::milli>(
                    std::chrono::steady_clock::now()-start).count();
                if(pair<6) continue;
                ctx->CopyResource(read.Get(),output.Get());
                D3D11_MAPPED_SUBRESOURCE mapped{};
                check(ctx->Map(read.Get(),0,D3D11_MAP_READ,0,&mapped));
                double moment=0,mass=0;
                for(unsigned y=0;y<h;++y) {
                    auto row=static_cast<unsigned char*>(mapped.pData)+y*mapped.RowPitch;
                    for(unsigned x=0;x<w;++x) { moment+=row[x*4]*x; mass+=row[x*4]; }
                }
                ctx->Unmap(read.Get(),0);
                const auto center=moment/mass;
                if(pair==7) std::printf(" %.2f",center);
                const auto target=70+79.5+(tick-1)*step+double(step)*i/m;
                // Track subpixel regressions separately from repeats and reversed slots.
                if (center<prior) std::printf(" [backtrack %.3f px]",prior-center);
                if(!std::isfinite(center) || center==prior || center<prior-0.5 || std::abs(center-target)>3.0) passed=false;
                prior=center;
            }
        }
        std::printf(" %ux mean batch %.2f ms\n",m,elapsed/5);
    }
    return passed ? 0 : 1;
} catch (const std::exception& e) {
    std::fprintf(stderr,"%s\n",e.what());
    return 3;
}
