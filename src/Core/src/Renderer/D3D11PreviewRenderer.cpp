#include "Renderer/D3D11PreviewRenderer.h"
#include "Renderer/PreviewRecording.h"
#include "Renderer/DeviceFrameOrientation.h"
#include "Renderer/FrameInterpolation.h"
#include "Renderer/DlssOutput.h"
#include "Renderer/FrameGenerator.h"
#include "Renderer/OutputModeState.h"

#include "Logging.h"

#include <d3d11.h>
#include <d3d11_1.h>
#include <d3dcompiler.h>
#include <dcomp.h>
#include <dxgi1_3.h>
#include <dxgi1_6.h>
#include <wrl/client.h>

#include <algorithm>
#include <atomic>
#include <bit>
#include <chrono>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <format>
#include <future>
#include <mutex>
#include <map>
#include <stdexcept>
#include <thread>

using Microsoft::WRL::ComPtr;

namespace iPhoneMirror::renderer {
namespace {

// The independent preview HWND uses these to apply the new bounds on its UI thread.
constexpr UINT PreviewGeometryChanged = WM_APP + 0x140;
constexpr wchar_t PendingPreviewGeometry[] = L"iPhoneMirrorPendingPreviewGeometry";
constexpr wchar_t AppliedPreviewGeometry[] = L"iPhoneMirrorAppliedPreviewGeometry";

// DXGI enumeration order and LUIDs can change after reboot. Persist a key
// derived from the PCI identity. Virtual displays can repeat a physical GPU.
struct AdapterChoice {
    ComPtr<IDXGIAdapter1> adapter;
    DXGI_ADAPTER_DESC1 desc{};
    UINT key{};
};

AdapterChoice find_adapter(UINT index, UINT requested_key) {
    ComPtr<IDXGIFactory1> factory;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) return {};
    std::vector<UINT> used;
    for (UINT i = 0; ; ++i) {
        AdapterChoice choice;
        if (FAILED(factory->EnumAdapters1(i, &choice.adapter))) break;
        auto& desc = choice.desc;
        if (FAILED(choice.adapter->GetDesc1(&desc)) ||
            (desc.Flags & (DXGI_ADAPTER_FLAG_SOFTWARE | DXGI_ADAPTER_FLAG_REMOTE))) continue;
        UINT key = 2166136261U;
        for (const auto part : {desc.VendorId, desc.DeviceId, desc.SubSysId, desc.Revision})
            key = (key ^ part) * 16777619U;
        if (!key) key = 1;
        if (std::find(used.begin(), used.end(), key) != used.end()) continue;
        choice.key = key;
        if (requested_key ? requested_key == key : used.size() == index) return choice;
        used.push_back(key);
    }
    return {};
}

UINT high_performance_adapter() {
    ComPtr<IDXGIFactory6> factory;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) return 0;
    ComPtr<IDXGIAdapter1> preferred;
    DXGI_ADAPTER_DESC1 desc{};
    if (FAILED(factory->EnumAdapterByGpuPreference(0, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE,
        IID_PPV_ARGS(&preferred))) || FAILED(preferred->GetDesc1(&desc))) return 0;
    for (UINT index=0; ; ++index) {
        const auto candidate = find_adapter(index, 0);
        if (!candidate.adapter) return 0;
        if (candidate.desc.AdapterLuid.LowPart == desc.AdapterLuid.LowPart &&
            candidate.desc.AdapterLuid.HighPart == desc.AdapterLuid.HighPart) return candidate.key;
    }
}

UINT automatic_adapter(UINT mode) {
    const auto preferred = high_performance_adapter();
    const unsigned required = mode == detail::Dlss ? detail::SupportsDlss :
        mode == detail::Fsr ? detail::SupportsFsr : 0U;
    if (!required) return preferred;
    for (UINT index = 0, fallback = 0; ; ++index) {
        const auto candidate = find_adapter(index, 0);
        if (!candidate.adapter) return fallback ? fallback : preferred;
        if (!(D3D11PreviewRenderer::adapter_capabilities(candidate.key) & required)) continue;
        if (candidate.key == preferred) return preferred;
        if (!fallback) fallback = candidate.key;
    }
}

class PreviewWait {
public:
    PreviewWait() noexcept : timer_(CreateWaitableTimerExW(nullptr, nullptr,
        CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_MODIFY_STATE | SYNCHRONIZE)) {}
    ~PreviewWait() { if (timer_) CloseHandle(timer_); }
    PreviewWait(const PreviewWait&) = delete;
    PreviewWait& operator=(const PreviewWait&) = delete;

    bool high_resolution() const noexcept { return timer_ != nullptr; }

    void wait(std::chrono::microseconds duration
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
        , const std::function<DWORD(HANDLE, DWORD)>& wait_for_timer
#endif
    ) noexcept {
        // Ordinary Sleep(1) can take a full 15.6 ms tick in this process.
        // Keep short preview polls independent of the system timer resolution;
        // long occlusion/error backoffs do not require precise wakeups.
        if (timer_ && duration < std::chrono::milliseconds(20)) {
            LARGE_INTEGER due{};
            due.QuadPart = -duration.count() * 10;
            if (SetWaitableTimerEx(timer_, &due, 0, nullptr, nullptr, nullptr, 0)) {
                constexpr DWORD timeout_ms = 50;
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
                const auto result = wait_for_timer ? wait_for_timer(timer_, timeout_ms) :
                    WaitForSingleObject(timer_, timeout_ms);
#else
                const auto result = WaitForSingleObject(timer_, timeout_ms);
#endif
                if (result == WAIT_OBJECT_0) return;
                // The requested delay has already elapsed on a timeout. Rearm
                // on the next poll so a single late wake does not change the
                // wait mode for the rest of the preview session.
                if (result == WAIT_TIMEOUT) {
                    if (!timeout_reported_) {
                        logging::write("d3d_preview precise_wait_timeout retry=high_resolution_timer");
                        timeout_reported_ = true;
                    }
                    return;
                }
            }
            CloseHandle(timer_);
            timer_ = nullptr;
            logging::write("d3d_preview precise_wait_failed fallback=Sleep");
        }
        std::this_thread::sleep_for(duration);
    }

private:
    HANDLE timer_{};
    bool timeout_reported_{};
};

std::uint64_t pack_corner_profile(float normalized_radius, float curve_exponent) noexcept {
    return (static_cast<std::uint64_t>(std::bit_cast<std::uint32_t>(normalized_radius)) << 32U) |
        std::bit_cast<std::uint32_t>(curve_exponent);
}

constexpr std::uint32_t DiagnosticMonitorShift = 0U;
constexpr std::uint32_t DiagnosticSourceHdrShift = 2U;
constexpr std::uint32_t DiagnosticHdrSurfaceShift = 4U;
constexpr std::uint32_t DiagnosticPreferenceShift = 5U;
constexpr std::uint32_t DiagnosticMonitorMask = 0x3U << DiagnosticMonitorShift;
constexpr std::uint32_t DiagnosticSourceHdrMask = 0x3U << DiagnosticSourceHdrShift;
constexpr std::uint32_t DiagnosticHdrSurfaceMask = 0x1U << DiagnosticHdrSurfaceShift;
constexpr std::uint32_t DiagnosticPreferenceMask = 0x3U << DiagnosticPreferenceShift;

std::uint32_t publish_diagnostic_field(std::atomic_uint32_t& snapshot,
    std::uint32_t mask, std::uint32_t value) noexcept {
    auto current = snapshot.load(std::memory_order_relaxed);
    for (;;) {
        const auto desired = (current & ~mask) | (value & mask);
        if (snapshot.compare_exchange_weak(current, desired,
            std::memory_order_release, std::memory_order_relaxed)) {
            return current;
        }
    }
}

OutputDiagnostics unpack_output_diagnostics(std::uint32_t packed) noexcept {
    OutputDiagnostics diagnostics;
    diagnostics.monitor_capability = static_cast<MonitorHdrCapability>(
        (packed & DiagnosticMonitorMask) >> DiagnosticMonitorShift);
    const auto source_hdr_state = static_cast<std::uint8_t>(
        (packed & DiagnosticSourceHdrMask) >> DiagnosticSourceHdrShift);
    diagnostics.source_hdr_known = source_hdr_state != 0;
    diagnostics.source_hdr = source_hdr_state == 2;
    diagnostics.actual_hdr_surface = (packed & DiagnosticHdrSurfaceMask) != 0;
    diagnostics.hdr_effective = output::hdr_output_is_effective(
        diagnostics.source_hdr,
        diagnostics.monitor_capability == MonitorHdrCapability::Hdr,
        diagnostics.actual_hdr_surface);
    diagnostics.requested_preference = static_cast<media::ColorOutputPreference>(
        (packed & DiagnosticPreferenceMask) >> DiagnosticPreferenceShift);
    return diagnostics;
}

void check(HRESULT result, const char* operation) {
    if (FAILED(result)) {
        throw std::runtime_error(std::format("{} failed: 0x{:08X}", operation,
            static_cast<unsigned>(result)));
    }
}

DXGI_FORMAT dxgi_format(output::SurfaceFormat format) noexcept {
    return format == output::SurfaceFormat::Rgba16Float
        ? DXGI_FORMAT_R16G16B16A16_FLOAT
        : DXGI_FORMAT_B8G8R8A8_UNORM;
}

output::SurfaceFormat output_surface_format(DXGI_FORMAT format) noexcept {
    return format == DXGI_FORMAT_R16G16B16A16_FLOAT
        ? output::SurfaceFormat::Rgba16Float
        : output::SurfaceFormat::Bgra8;
}

output::Failure classify_output_failure(HRESULT result) noexcept {
    if (SUCCEEDED(result)) return output::Failure::None;
    if (result == DXGI_ERROR_UNSUPPORTED) return output::Failure::Unsupported;
    if (result == DXGI_ERROR_DEVICE_REMOVED || result == DXGI_ERROR_DEVICE_RESET ||
        result == DXGI_ERROR_DEVICE_HUNG ||
        result == DXGI_ERROR_DRIVER_INTERNAL_ERROR) {
        return output::Failure::DeviceLost;
    }
    return output::Failure::Transient;
}

const char* output_failure_name(output::Failure failure) noexcept {
    switch (failure) {
    case output::Failure::None: return "none";
    case output::Failure::Unsupported: return "unsupported";
    case output::Failure::Transient: return "transient";
    case output::Failure::DeviceLost: return "device_lost";
    }
    return "unknown";
}

std::uint64_t steady_milliseconds() noexcept {
    return static_cast<std::uint64_t>(std::chrono::duration_cast<
        std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch())
        .count());
}

detail::DlssLatencyConfig load_dlss_latency_config() noexcept {
    detail::DlssLatencyConfig cfg{};
    wchar_t buf[64]{};
    if (const auto n = GetEnvironmentVariableW(L"MIRRACT_DLSS_LOW_LATENCY", buf, static_cast<DWORD>(std::size(buf)));
        n > 0 && n < std::size(buf)) {
        wchar_t* end{};
        const long v = std::wcstol(buf, &end, 10);
        if (end != buf) cfg.enabled = (v != 0);
    }
    if (const auto n = GetEnvironmentVariableW(L"MIRRACT_DLSS_LATENCY_BUDGET_MS", buf, static_cast<DWORD>(std::size(buf)));
        n > 0 && n < std::size(buf)) {
        wchar_t* end{};
        const double v = std::wcstod(buf, &end);
        if (end != buf && std::isfinite(v) && v >= 0.0) cfg.budget_ms = v;
    }
    return cfg;
}

ComPtr<ID3DBlob> compile_shader(const char* source, const char* entry, const char* target) {
    ComPtr<ID3DBlob> shader;
    ComPtr<ID3DBlob> errors;
    const auto result = D3DCompile(source, std::strlen(source), "iPhoneMirrorPreview", nullptr,
        nullptr, entry, target, D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &shader, &errors);
    if (FAILED(result)) {
        const auto* message = errors
            ? static_cast<const char*>(errors->GetBufferPointer())
            : "unknown shader error";
        throw std::runtime_error(std::format("D3DCompile {}: {}", entry, message));
    }
    return shader;
}

std::uint32_t leading_padding_rows(const media::DecodedFrame& frame) {
    (void)frame;
    return 0;
}

std::size_t allocated_nv12_height(const media::DecodedFrame& frame, std::size_t stride) {
    const auto candidate = stride == 0 ? 0 : (frame.nv12.size() * 2U) / (stride * 3U);
    if (candidate >= frame.height) {
        const auto required = stride * candidate + stride * ((candidate + 1U) / 2U);
        if (required <= frame.nv12.size()) return candidate;
    }
    return frame.height;
}

const char* monitor_hdr_state_name(MonitorHdrCapability state) noexcept {
    switch (state) {
    case MonitorHdrCapability::Unknown: return "unknown";
    case MonitorHdrCapability::Sdr: return "sdr";
    case MonitorHdrCapability::Hdr: return "hdr";
    }
    return "unknown";
}

MonitorHdrCapability monitor_hdr_state(IDXGIFactory1* factory, HWND window) noexcept {
    if (!factory || !window) return MonitorHdrCapability::Unknown;
    const auto monitor = MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST);
    if (!monitor) return MonitorHdrCapability::Unknown;
    for (UINT adapter_index{};; ++adapter_index) {
        ComPtr<IDXGIAdapter1> adapter;
        const auto adapter_result = factory->EnumAdapters1(adapter_index, &adapter);
        if (adapter_result == DXGI_ERROR_NOT_FOUND) break;
        if (FAILED(adapter_result)) return MonitorHdrCapability::Unknown;
        if (!adapter) continue;
        for (UINT output_index{};; ++output_index) {
            ComPtr<IDXGIOutput> output;
            const auto output_result = adapter->EnumOutputs(output_index, &output);
            if (output_result == DXGI_ERROR_NOT_FOUND) break;
            if (FAILED(output_result)) return MonitorHdrCapability::Unknown;
            if (!output) continue;
            DXGI_OUTPUT_DESC output_description{};
            if (FAILED(output->GetDesc(&output_description)))
                return MonitorHdrCapability::Unknown;
            if (output_description.Monitor != monitor) continue;
            ComPtr<IDXGIOutput6> output6;
            DXGI_OUTPUT_DESC1 description{};
            const auto output6_result = output.As(&output6);
            if (output6_result == E_NOINTERFACE) return MonitorHdrCapability::Sdr;
            if (FAILED(output6_result) || FAILED(output6->GetDesc1(&description)))
                return MonitorHdrCapability::Unknown;
            const bool advanced_color =
                description.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020 ||
                description.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709;
            return advanced_color && description.BitsPerColor >= 10
                ? MonitorHdrCapability::Hdr : MonitorHdrCapability::Sdr;
        }
    }
    return MonitorHdrCapability::Unknown;
}

constexpr const char* VertexShader = R"(
struct VSOutput {
    float4 position : SV_POSITION;
    float2 uv : TEXCOORD0;
};

VSOutput main(uint vertexId : SV_VertexID) {
    VSOutput output;
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    output.position = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    output.uv = uv;
    return output;
}
)";

constexpr const char* PreviewPixelShaders = R"(
Texture2D<float> yPlane : register(t0);
Texture2D<float2> uvPlane : register(t1);
Texture2D<float4> image : register(t2);
Texture2D<float4> deviceFrame : register(t3);
Texture2D<float> deviceScreenMask : register(t4);
SamplerState linearSampler : register(s0);

cbuffer ShapeConstants : register(b0) {
    float2 outputSize;
    float cornerRadius;
    float cornerExponent;
    float cornerEnabled;
    float rotationQuarterTurns;
    float phoneFrame;
    float shapePadding;
    float yOffset;
    float yScale;
    float chromaOffset;
    float chromaScale;
    float redCr;
    float greenCb;
    float greenCr;
    float blueCb;
    float transferFunction;
    float colorPrimaries;
    float hdrSurface;
    float preserveHdr;
    float sourcePeakNits;
    float3 colorPadding;
    float brightness;
    float contrast;
    float saturation;
    float gammaValue;
    float4 frameScreenRect;
    float frameRotation;
    float3 framePadding;
    float4 hiddenSensor;
    float2 outputOrigin;
};

float2 rotateBy(float2 uv, float rotation) {
    int turns = ((int)round(rotation) % 4 + 4) % 4;
    if (turns == 1) return float2(uv.y, 1.0 - uv.x);
    if (turns == 2) return float2(1.0 - uv.x, 1.0 - uv.y);
    if (turns == 3) return float2(1.0 - uv.y, uv.x);
    return uv;
}

float2 rotateUv(float2 uv) { return rotateBy(uv, rotationQuarterTurns); }

float cornerCoverage(float2 pixel) {
    if (cornerEnabled < 0.5) return 1.0;

    // Estimate pixel coverage in the direction normal to the outline.
    float radius = max(cornerRadius, 1.0);
    float2 halfSize = outputSize * 0.5;
    float2 inset = abs(pixel - outputOrigin - halfSize) - (halfSize - radius);
    float2 corner = max(inset, 0.0) / radius;
    float powered = pow(corner.x, cornerExponent) + pow(corner.y, cornerExponent);
    float normalizedDistance = pow(max(powered, 1.0e-8), 1.0 / cornerExponent) - 1.0;
    float distancePixels = normalizedDistance * radius;
    float coverage = saturate(0.5 - distancePixels / max(fwidth(distancePixels), 0.001));
    return min(inset.x, inset.y) > 0.0 ? coverage : 1.0;
}

float4 premultiplyForCorner(float3 rgb, float2 pixel) {
    float alpha = cornerCoverage(pixel);
    return float4(rgb * alpha, alpha);
}

float2 screenUv(float2 uv) {
    return phoneFrame > 0.5 ? (uv - frameScreenRect.xy) / frameScreenRect.zw : uv;
}

float3 inverseSrgb(float3 value);

float4 frameComposite(float3 rgb, float2 uv, float2 pixel) {
    if (phoneFrame < 0.5) return premultiplyForCorner(rgb, pixel);
    float2 artworkUv = rotateBy(uv, frameRotation);
    if (all(artworkUv >= hiddenSensor.xy) && all(artworkUv < hiddenSensor.zw))
        return float4(rgb, 1.0);
    float4 bezel = deviceFrame.Sample(linearSampler, artworkUv);
    if (hdrSurface > 0.5 && bezel.a > 0.0)
        bezel.rgb = inverseSrgb(bezel.rgb / bezel.a) * bezel.a;
    float mask = deviceScreenMask.Sample(linearSampler, artworkUv);
    return float4(bezel.rgb + rgb * mask, saturate(bezel.a + mask));
}

float3 inverseSrgb(float3 value) {
    float3 low = value / 12.92;
    float3 high = pow(max((value + 0.055) / 1.055, 0.0), 2.4);
    return lerp(high, low, step(value, 0.04045));
}

float3 encodeSrgb(float3 value) {
    value = max(value, 0.0);
    float3 low = value * 12.92;
    float3 high = 1.055 * pow(value, 1.0 / 2.4) - 0.055;
    return lerp(high, low, step(value, 0.0031308));
}

float3 pqToNits(float3 value) {
    const float m1 = 2610.0 / 16384.0;
    const float m2 = 2523.0 / 32.0;
    const float c1 = 3424.0 / 4096.0;
    const float c2 = 2413.0 / 128.0;
    const float c3 = 2392.0 / 128.0;
    float3 p = pow(saturate(value), 1.0 / m2);
    return 10000.0 * pow(max((p - c1) / max(c2 - c3 * p, 1.0e-6), 0.0), 1.0 / m1);
}

float3 hlgToNits(float3 value) {
    const float a = 0.17883277;
    const float b = 0.28466892;
    const float c = 0.55991073;
    float3 low = value * value / 3.0;
    float3 high = (exp((value - c) / a) + b) / 12.0;
    float3 sceneLinear = lerp(high, low, step(value, 0.5));
    return max(sourcePeakNits, 100.0) * pow(max(sceneLinear, 0.0), 1.2);
}

float3 convertPrimariesTo709(float3 linearRgb) {
    if (colorPrimaries > 0.5 && colorPrimaries < 1.5) {
        return float3(
            1.6605 * linearRgb.r - 0.5876 * linearRgb.g - 0.0728 * linearRgb.b,
           -0.1246 * linearRgb.r + 1.1329 * linearRgb.g - 0.0083 * linearRgb.b,
           -0.0182 * linearRgb.r - 0.1006 * linearRgb.g + 1.1187 * linearRgb.b);
    }
    if (colorPrimaries >= 1.5) {
        return float3(
            1.224745 * linearRgb.r - 0.224904 * linearRgb.g,
           -0.042058 * linearRgb.r + 1.042081 * linearRgb.g,
           -0.019642 * linearRgb.r - 0.078655 * linearRgb.g + 1.098537 * linearRgb.b);
    }
    return linearRgb;
}

float3 acesToneMap(float3 linearNits) {
    float3 value = max(linearNits / 203.0, 0.0);
    return saturate((value * (2.51 * value + 0.03)) /
        (value * (2.43 * value + 0.59) + 0.14));
}

float3 applyColorOutput(float3 encodedRgb) {
    encodedRgb = saturate(encodedRgb);
    if (transferFunction > 0.5) {
        float3 nits = transferFunction < 1.5
            ? pqToNits(encodedRgb)
            : hlgToNits(encodedRgb);
        nits = max(convertPrimariesTo709(nits), 0.0);
        if (preserveHdr > 0.5) return nits / 80.0;
        float3 toneMapped = acesToneMap(nits);
        return hdrSurface > 0.5 ? toneMapped : encodeSrgb(toneMapped);
    }
    if (hdrSurface > 0.5 || colorPrimaries > 0.5) {
        float3 linearRgb = max(convertPrimariesTo709(inverseSrgb(encodedRgb)), 0.0);
        return hdrSurface > 0.5 ? linearRgb : encodeSrgb(linearRgb);
    }
    return encodedRgb;
}

float3 applyImageAdjustments(float3 rgb) {
    rgb = (rgb - 0.5) * contrast + 0.5 + brightness;
    float luminance = dot(rgb, float3(0.2126, 0.7152, 0.0722));
    rgb = lerp(luminance.xxx, rgb, saturation);
    return pow(saturate(rgb), 1.0 / max(gammaValue, 0.01));
}

float4 nv12Main(float4 position : SV_POSITION, float2 uv : TEXCOORD0) : SV_TARGET {
    float2 outputUv = uv;
    uv = rotateUv(screenUv(uv));
    float y = max(0.0, yPlane.Sample(linearSampler, uv) - yOffset) * yScale;
    float2 chroma = (uvPlane.Sample(linearSampler, uv) -
        float2(chromaOffset, chromaOffset)) * chromaScale;
    float3 rgb;
    rgb.r = y + redCr * chroma.y;
    rgb.g = y + greenCb * chroma.x + greenCr * chroma.y;
    rgb.b = y + blueCb * chroma.x;
    return frameComposite(
        applyImageAdjustments(applyColorOutput(rgb)), outputUv, position.xy);
}

float4 copyMain(float4 position : SV_POSITION, float2 uv : TEXCOORD0) : SV_TARGET {
    return frameComposite(image.Sample(linearSampler, rotateUv(screenUv(uv))).rgb, uv, position.xy);
}

// Stabilize only locally varying detail where both source frames agree.
Texture2D<float4> beforeFrame : register(t5);
Texture2D<float4> afterFrame : register(t6);
float delta8(float3 a, float3 b) {
    float3 d = abs(a - b);
    return 255.0 * max(max(d.x, d.y), d.z);
}
float confidence(float3 a, float3 b, float3 g) {
    float stable = 1.0 - smoothstep(1.0, 5.0, delta8(a,b));
    float compatible = 1.0 - smoothstep(3.0, 16.0, delta8(g,b));
    return stable * compatible;
}
float4 detailEdges(float4 p,float2 uv,bool rejectCommon) {
    float2 q = rotateUv(screenUv(uv));
    float3 b=afterFrame.SampleLevel(linearSampler,q,0).rgb;
    float3 a=beforeFrame.SampleLevel(linearSampler,q,0).rgb;
    float3 g=image.SampleLevel(linearSampler,q,0).rgb;
    float w0=confidence(a,b,g);
    // Reject unstable 2x2 quads even if the current sample happens to agree.
    float w1 = saturate(w0 - max(abs(ddx(w0)),abs(ddy(w0))));
    uint w,h; image.GetDimensions(w,h);
    float2 px = 1.0/float2(w,h);
    // A quad derivative alone misses edges crossing quad boundaries.
    float edge = 0.0;
    const float2 offsets[] = {float2(-1,0),float2(1,0),float2(0,-1),float2(0,1)};
    [unroll] for(int i=0;i<4;++i) {
        float3 nearB=afterFrame.SampleLevel(linearSampler,q+offsets[i]*px,0).rgb;
        edge=max(edge,delta8(b,nearB));
    }
    float gain = w1 * smoothstep(7.0,24.0,edge);
    if(rejectCommon) {
        // A common brightness change in a quad is not evidence of ringing.
        float3 diff = g-b;
        float3 local = max(abs(ddx(diff)),abs(ddy(diff)));
        float variation = 255.0 * max(local.x,max(local.y,local.z));
        gain *= smoothstep(1.0,4.0,variation);
    }
    return frameComposite(lerp(g,b,gain),uv,p.xy);
}
float4 detailNativeMain(float4 p:SV_POSITION,float2 uv:TEXCOORD0):SV_TARGET {
    return detailEdges(p,uv,true);
}
Texture2D<float4> fullEndpoint : register(t7);
float4 rifeMain(float4 p:SV_POSITION,float2 uv:TEXCOORD0):SV_TARGET {
    // Keep the same screen-to-texture mapping as the ordinary copy path.
    float2 q = rotateUv(screenUv(uv));
    float3 g = image.SampleLevel(linearSampler,q,0).rgb;
    // Only the two real inputs are evidence of change. The model can
    // soften fine strokes even when both inputs are identical.
    uint w,h; image.GetDimensions(w,h);
    float change = 0;
    [unroll] for (int y=-1; y<=1; ++y) {
        [unroll] for (int x=-1; x<=1; ++x) {
            float2 r = q + float2(x,y)/float2(w,h);
            change = max(change,delta8(beforeFrame.SampleLevel(linearSampler,r,0).rgb,
                                       afterFrame.SampleLevel(linearSampler,r,0).rgb));
        }
    }
    float motion = smoothstep(1,6,change);
    float3 original = fullEndpoint.SampleLevel(linearSampler,q,0).rgb;
    return frameComposite(lerp(original,g,motion),uv,p.xy);
}
float4 maskMain(float4 position : SV_POSITION, float2 uv : TEXCOORD0) : SV_TARGET {
    return premultiplyForCorner(float3(0.0, 0.0, 0.0), position.xy);
}
)";

// Sample the exact SDR texture submitted to the preview, before window
// decorations. Each thread writes a 2x2 block and one shared chroma pair.
// FFmpeg's existing input contract is full-range BT.709 NV12.
constexpr char OutputShader[] = R"(
Texture2D<float4> picture : register(t0);
SamplerState linearSampler : register(s0);
RWTexture2D<uint> dest : register(u0);
cbuffer Format : register(b0) { uint width, height, turns, stream; };
[numthreads(8,8,1)]
void main(uint3 id : SV_DispatchThreadID) {
    uint2 base = id.xy * 2;
    if (base.x >= width || base.y >= height) return;
    uint w,h;
    picture.GetDimensions(w,h);
    if (turns & 1) { uint tmp = w; w = h; h = tmp; }
    float2 outputSize = float2(width,height);
    float2 size = float2(w,h) * min(float(width)/w, float(height)/h);
    float2 offset = (outputSize-size)*0.5;
    if (stream != 0) {
        // Match copy_nv12_frame_letterboxed: no upscaling, even NV12 bounds.
        uint2 extent = max(uint2(2,2), uint2(floor(min(size,float2(w,h))+0.5)) & ~1u);
        size = float2(extent);
        offset = float2(((uint2(width,height)-extent)/2u) & ~1u);
    }
    float3 sum = 0;
    [unroll] for (uint i=0; i<4; ++i) {
        uint2 pos = base + uint2(i&1, i>>1);
        float2 uv = (float2(pos)+0.5-offset)/size;
        if (turns == 1) uv = float2(uv.y, 1.0 - uv.x);
        else if (turns == 2) uv = 1.0 - uv;
        else if (turns == 3) uv = float2(1.0 - uv.y, uv.x);
        float3 rgb = all(uv>=0) && all(uv<=1) ? picture.SampleLevel(linearSampler,uv,0).rgb : 0;
        dest[pos] = uint(round(255*dot(rgb,float3(.2126,.7152,.0722))));
        sum += rgb;
    }
    uint2 p = uint2(base.x,height+id.y);
    dest[p] = uint(clamp(round(128+63.75*dot(sum,float3(-.114572,-.385428,.5))),0,255));
    dest[p+uint2(1,0)] = uint(clamp(round(128+63.75*dot(sum,float3(.5,-.454153,-.045847))),0,255));
}
)";

// This output owns independent GPU slots, with no sampling throttle. Snapshot
// the final SDR content before Present; commit only a successful presentation.
struct StreamReadback {
    struct Pending {
        ComPtr<ID3D11Texture2D> texture;
        LONGLONG time{};
        std::int64_t content_ns{};
        bool generated{};
    };
    Pending ring[4];
    unsigned head{}, count{};
    LONGLONG next_due{};
    std::weak_ptr<DlssOutput> owner;
    ComPtr<ID3D11Texture2D> converted;
    ComPtr<ID3D11UnorderedAccessView> view;
    ComPtr<ID3D11Buffer> format[4];
    bool failed{};

    void initialize(ID3D11Device* device, const DlssOutput& out) {
        UINT values[]{out.width, out.height, 0, 1};
        D3D11_BUFFER_DESC desc{};
        desc.ByteWidth = sizeof(values);
        desc.Usage = D3D11_USAGE_IMMUTABLE;
        desc.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        D3D11_SUBRESOURCE_DATA data{values};
        for (UINT turns = 0; turns < 4; ++turns) {
            values[2] = turns;
            check(device->CreateBuffer(&desc, &data, &format[turns]), "Output format");
        }
        D3D11_TEXTURE2D_DESC tex{};
        tex.Width = out.width;
        tex.Height = out.height*3/2;
        tex.MipLevels = tex.ArraySize = tex.SampleDesc.Count = 1;
        tex.Format = DXGI_FORMAT_R8_UINT;
        tex.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
        check(device->CreateTexture2D(&tex, nullptr, &converted), "Output texture");
        check(device->CreateUnorderedAccessView(converted.Get(), nullptr, &view), "Output UAV");
        tex.Usage = D3D11_USAGE_STAGING;
        tex.BindFlags = 0;
        tex.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        for (auto& frame : ring)
            check(device->CreateTexture2D(&tex, nullptr, &frame.texture), "Output staging");
    }

    void submit(ID3D11DeviceContext* ctx, ID3D11ComputeShader* shader, ID3D11SamplerState* sampler,
        ID3D11ShaderResourceView* source, DlssOutput& out, LONGLONG now, bool generated, int turns,
        std::int64_t content_ns) {
        while (count) {
            auto& frame = ring[head];
            D3D11_MAPPED_SUBRESOURCE mapped{};
            const auto hr = ctx->Map(frame.texture.Get(), 0, D3D11_MAP_READ,
                D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
            if (hr == DXGI_ERROR_WAS_STILL_DRAWING) break;
            check(hr, "Output readback");
            try { out.publish(GetCurrentThreadId(), mapped.pData, mapped.RowPitch, frame.time, frame.generated, frame.content_ns); }
            catch (...) { ctx->Unmap(frame.texture.Get(), 0); throw; }
            ctx->Unmap(frame.texture.Get(), 0);
            head = (head+1)%4;
            --count;
        }
        if (count == 4) return;
        // DLSS submits phases in bursts after inference. Allow a second
        // adjacent submission while bounding average readback to 2x90 Hz.
        LARGE_INTEGER frequency;
        QueryPerformanceFrequency(&frequency);
        const auto interval = frequency.QuadPart/180;
        if (now + interval < next_due) return;
        next_due = std::max(now, next_due) + interval;
        ctx->CSSetShader(shader, nullptr, 0);
        ctx->CSSetShaderResources(0, 1, &source);
        ctx->CSSetSamplers(0, 1, &sampler);
        ctx->CSSetConstantBuffers(0, 1, format[turns].GetAddressOf());
        ctx->CSSetUnorderedAccessViews(0, 1, view.GetAddressOf(), nullptr);
        ctx->Dispatch((out.width+15)/16, (out.height+15)/16, 1);
        ID3D11UnorderedAccessView* empty_view{};
        ID3D11ShaderResourceView* empty_source{};
        ID3D11Buffer* empty_format{};
        ctx->CSSetUnorderedAccessViews(0, 1, &empty_view, nullptr);
        ctx->CSSetShaderResources(0, 1, &empty_source);
        ctx->CSSetConstantBuffers(0, 1, &empty_format);
        ctx->CSSetShader(nullptr, nullptr, 0);
        auto& frame = ring[(head+count)%4];
        frame.time = now;
        frame.content_ns = content_ns;
        frame.generated = generated;
        ctx->CopyResource(frame.texture.Get(), converted.Get());
        ++count;
    }
};

struct RecordReadback {
    struct Pending {
        ComPtr<ID3D11Texture2D> staging;
        std::int64_t qpc{};
        bool generated{};
    };
    static constexpr unsigned Depth = 8;
    Pending slots[Depth];
    unsigned head{}, count{};
    std::weak_ptr<PreviewRecording> owner;
    ComPtr<ID3D11Texture2D> snapshot, converted;
    ComPtr<ID3D11ShaderResourceView> input;
    ComPtr<ID3D11UnorderedAccessView> output;
    ComPtr<ID3D11Buffer> extent;
    unsigned input_width{}, input_height{};

    void drain(ID3D11DeviceContext* context, PreviewRecording& recording) {
        while (count) {
            auto& slot = slots[head];
            D3D11_MAPPED_SUBRESOURCE mapped{};
            const auto hr = context->Map(slot.staging.Get(), 0, D3D11_MAP_READ,
                D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
            if (hr == DXGI_ERROR_WAS_STILL_DRAWING) break;
            check(hr, "preview record readback");
            try { recording.publish(mapped.pData, mapped.RowPitch, slot.qpc, slot.generated); }
            catch (...) { context->Unmap(slot.staging.Get(), 0); throw; }
            context->Unmap(slot.staging.Get(), 0);
            head = (head+1)%Depth;
            --count;
        }
    }

    void prepare(ID3D11Device* device, ID3D11DeviceContext* context,
        ID3D11ComputeShader* shader, ID3D11SamplerState* sampler,
        ID3D11RenderTargetView* target, PreviewRecording& recording) {
        ComPtr<ID3D11Resource> resource;
        target->GetResource(&resource);
        ComPtr<ID3D11Texture2D> buffer;
        check(resource.As(&buffer), "preview record backbuffer");
        D3D11_TEXTURE2D_DESC desc{};
        buffer->GetDesc(&desc);
        if (desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM || desc.SampleDesc.Count != 1)
            throw std::runtime_error("preview recording requires SDR");
        if (!snapshot || desc.Width != input_width || desc.Height != input_height) {
            input.Reset();
            snapshot.Reset();
            input_width = desc.Width;
            input_height = desc.Height;
            desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            desc.MiscFlags = 0;
            check(device->CreateTexture2D(&desc, nullptr, &snapshot), "preview record snapshot");
            check(device->CreateShaderResourceView(snapshot.Get(), nullptr, &input), "preview record view");
        }
        if (!converted) {
            D3D11_TEXTURE2D_DESC nv12{};
            nv12.Width = recording.width;
            nv12.Height = recording.height*3/2;
            nv12.MipLevels = nv12.ArraySize = nv12.SampleDesc.Count = 1;
            nv12.Format = DXGI_FORMAT_R8_UINT;
            nv12.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
            check(device->CreateTexture2D(&nv12, nullptr, &converted), "preview record output");
            check(device->CreateUnorderedAccessView(converted.Get(), nullptr, &output), "preview record output view");
            nv12.Usage = D3D11_USAGE_STAGING;
            nv12.BindFlags = 0;
            nv12.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            for (auto& slot : slots)
                check(device->CreateTexture2D(&nv12, nullptr, &slot.staging), "preview record staging");
            const UINT values[]{recording.width, recording.height, 0, 0};
            D3D11_BUFFER_DESC cb{};
            cb.ByteWidth = sizeof(values);
            cb.Usage = D3D11_USAGE_IMMUTABLE;
            cb.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
            const D3D11_SUBRESOURCE_DATA data{values};
            check(device->CreateBuffer(&cb, &data, &extent), "preview record size");
        }
        context->OMSetRenderTargets(0, nullptr, nullptr);
        context->CopyResource(snapshot.Get(), buffer.Get());
        context->CSSetShader(shader, nullptr, 0);
        context->CSSetShaderResources(0, 1, input.GetAddressOf());
        context->CSSetSamplers(0, 1, &sampler);
        context->CSSetConstantBuffers(0, 1, extent.GetAddressOf());
        context->CSSetUnorderedAccessViews(0, 1, output.GetAddressOf(), nullptr);
        context->Dispatch((recording.width+15)/16, (recording.height+15)/16, 1);
        ID3D11UnorderedAccessView* no_output{};
        ID3D11ShaderResourceView* no_input{};
        ID3D11Buffer* no_extent{};
        context->CSSetUnorderedAccessViews(0, 1, &no_output, nullptr);
        context->CSSetShaderResources(0, 1, &no_input);
        context->CSSetConstantBuffers(0, 1, &no_extent);
        context->CSSetShader(nullptr, nullptr, 0);
        context->CopyResource(slots[(head+count)%Depth].staging.Get(), converted.Get());
    }
};

} // namespace

struct D3D11PreviewRenderer::Impl {
    std::atomic<std::weak_ptr<DlssOutput>> stream_output;
    StreamReadback stream_reader;
    ComPtr<ID3D11ComputeShader> stream_shader;

    void send_outputs(ID3D11ShaderResourceView* source, bool generated, int turns, std::int64_t content_ns) {
        auto out = stream_output.load().lock();
        if (!out || !out->claim(GetCurrentThreadId(), steady_milliseconds())) return;
        LARGE_INTEGER now;
        QueryPerformanceCounter(&now);
        if (stream_reader.owner.lock() != out) {
            stream_reader = {};
            stream_reader.owner = out;
        }
        if (stream_reader.failed) return;
        try {
            if (!stream_shader) {
                const auto blob = compile_shader(OutputShader, "main", "cs_5_0");
                check(device->CreateComputeShader(blob->GetBufferPointer(), blob->GetBufferSize(),
                    nullptr, &stream_shader), "Output shader");
            }
            if (!stream_reader.converted) stream_reader.initialize(device.Get(), *out);
            stream_reader.submit(context.Get(), stream_shader.Get(), sampler.Get(), source, *out, now.QuadPart, generated, turns, content_ns);
        } catch (const std::exception& error) {
            stream_reader.failed = true;
            logging::write(std::format("dlss_output failed error={}", error.what()));
        }
    }
    std::atomic<std::weak_ptr<PreviewRecording>> record_output;
    RecordReadback recorder;
    ComPtr<ID3D11ComputeShader> record_shader;

    struct RecordingOffer {
        std::shared_ptr<PreviewRecording> output;
        RecordReadback* reader{};
        RecordingOffer() = default;
        RecordingOffer(std::shared_ptr<PreviewRecording> o, RecordReadback* r)
            : output(std::move(o)), reader(r) {}
        RecordingOffer(RecordingOffer&&) = default;
        ~RecordingOffer() { if (output) output->accept(0, false); }
        void commit(std::int64_t time, bool generated) {
            if (!output) return;
            if (output->accept(time, true)) {
                auto& slot = reader->slots[(reader->head+reader->count)%RecordReadback::Depth];
                slot.qpc = time;
                slot.generated = generated;
                ++reader->count;
            }
            output.reset();
        }
    };
    RecordingOffer record_before_present() {
        auto output = record_output.load().lock();
        if (!output || !output->reserve()) return {};
        RecordingOffer offer(std::move(output), &recorder);
        if (recorder.owner.lock() != offer.output) {
            recorder = {};
            recorder.owner = offer.output;
        }
        try {
            recorder.drain(context.Get(), *offer.output);
            if (recorder.count == RecordReadback::Depth) {
                offer.output->fail(PreviewRecording::Overloaded);
                return {};
            }
            if (!record_shader) {
                const auto blob = compile_shader(OutputShader, "main", "cs_5_0");
                check(device->CreateComputeShader(blob->GetBufferPointer(), blob->GetBufferSize(),
                    nullptr, &record_shader), "preview record shader");
            }
            recorder.prepare(device.Get(), context.Get(), record_shader.Get(), sampler.Get(), target.Get(), *offer.output);
            return offer;
        } catch (const std::exception& error) {
            offer.output->fail(PreviewRecording::Unavailable);
            logging::write(std::format("preview_recording gpu_prepare_failed error={}", error.what()));
            return {};
        }
    }
    void drain_recording() {
        if (!context || !recorder.count) return;
        if (const auto output = recorder.owner.lock()) {
            try { recorder.drain(context.Get(), *output); }
            catch (...) {
                output->fail(PreviewRecording::Unavailable);
                recorder = {};
            }
        } else recorder = {};
    }

    enum class RenderResult { Presented, Retry, Occluded, Busy };

    struct alignas(16) ShapeConstantData {
        float output_width{};
        float output_height{};
        float corner_radius{};
        float corner_exponent{2.36F};
        float corner_enabled{};
        float rotation_quarter_turns{};
        float phone_frame{};
        float shape_padding{};
        float y_offset{};
        float y_scale{1.0F};
        float chroma_offset{0.5F};
        float chroma_scale{1.0F};
        float red_cr{1.5748F};
        float green_cb{-0.1873F};
        float green_cr{-0.4681F};
        float blue_cb{1.8556F};
        float transfer_function{};
        float color_primaries{};
        float hdr_surface{};
        float preserve_hdr{};
        float source_peak_nits{1000.0F};
        float color_padding[3]{};
        float brightness{};
        float contrast{1.0F};
        float saturation{1.0F};
        float gamma{1.0F};
        float frame_screen_rect[4]{};
        float frame_rotation{};
        float frame_padding[3]{};
        float hidden_sensor[4]{};
        float output_origin[2]{};
        float origin_padding[2]{};
    };

    struct ImageAdjustments {
        float brightness{};
        float contrast{1.0F};
        float saturation{1.0F};
        float gamma{1.0F};
    };

    HWND window{};
    FrameProvider provider;
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
    PreviewTestHooks test_hooks;
#endif
    std::jthread worker;
    bool main_preview{};
    bool composition_mode{};

    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IDXGIFactory2> factory;
    ComPtr<IDXGISwapChain1> swap_chain;
    ComPtr<IDCompositionDevice> composition_device;
    ComPtr<IDCompositionTarget> composition_target;
    ComPtr<IDCompositionVisual> composition_visual;
    ComPtr<IDCompositionEffectGroup> composition_effect;
    std::atomic<float> opacity{1.0F};
    float applied_opacity{1.0F};
    ComPtr<ID3D11RenderTargetView> target;
    ComPtr<ID3D11VertexShader> vertex_shader;
    ComPtr<ID3D11PixelShader> pixel_shader;
    ComPtr<ID3D11PixelShader> copy_pixel_shader;
    ComPtr<ID3D11PixelShader> detail_shader;
    ComPtr<ID3D11PixelShader> rife_shader;
    ComPtr<ID3D11PixelShader> mask_pixel_shader;
    ComPtr<ID3D11Buffer> shape_constants;
    ComPtr<ID3D11SamplerState> sampler;
    ComPtr<ID3D11Texture2D> y_texture;
    ComPtr<ID3D11Texture2D> uv_texture;
    ComPtr<ID3D11ShaderResourceView> y_view;
    ComPtr<ID3D11ShaderResourceView> uv_view;
    ComPtr<ID3D11Texture2D> shared_gpu_texture;
    ComPtr<ID3D11ShaderResourceView> shared_gpu_y_view;
    ComPtr<ID3D11ShaderResourceView> shared_gpu_uv_view;
    ComPtr<IDXGIKeyedMutex> shared_gpu_mutex;
    std::shared_ptr<const media::DecodedFrame::SharedGpuFrame> shared_gpu_frame;
    bool shared_gpu_acquired{};
    ComPtr<ID3D11Texture2D> render_texture;
    ComPtr<ID3D11RenderTargetView> render_target;
    ComPtr<ID3D11ShaderResourceView> render_view;
    output::State output_state;
    // Adapter (high 32), multiplier and mode (8 each), custom rate (low 16).
    std::atomic_uint64_t interpolation_request{};
    std::uint64_t applied_interpolation{};
    UINT preferred_adapter{};
    UINT requested_mode{};
    bool multi_frame_queue{};
    bool use_readback{};
    bool nvidia_adapter{};
    UINT actual_adapter_key{};
    std::optional<bool> dlss_bypass_supported;
    std::atomic_uint32_t active_interpolation_mode{}, interpolation_target{};
    detail::SourceRate source_rate;
    unsigned display_hz{60};
    double display_hz_exact{60.0};
    bool display_refresh_valid{};
    unsigned display_probe_failures{};
    HMONITOR display_monitor{};
    std::chrono::steady_clock::time_point next_hz_probe{};
    bool factory_stale_probed{};

    static bool query_display_config_rate(const wchar_t* gdi_device, double& out_hz) noexcept {
        if (!gdi_device || !gdi_device[0]) return false;
        try {
            UINT32 path_count = 0, mode_count = 0;
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &path_count, &mode_count) != ERROR_SUCCESS ||
                path_count == 0)
                return false;
            std::vector<DISPLAYCONFIG_PATH_INFO> paths(path_count);
            std::vector<DISPLAYCONFIG_MODE_INFO> modes(mode_count);
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &path_count, paths.data(),
                    &mode_count, modes.data(), nullptr) != ERROR_SUCCESS)
                return false;
            for (UINT32 i = 0; i < path_count; ++i) {
                DISPLAYCONFIG_SOURCE_DEVICE_NAME source_name{};
                source_name.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                source_name.header.size = sizeof(source_name);
                source_name.header.adapterId = paths[i].sourceInfo.adapterId;
                source_name.header.id = paths[i].sourceInfo.id;
                if (DisplayConfigGetDeviceInfo(&source_name.header) != ERROR_SUCCESS) continue;
                if (_wcsicmp(source_name.viewGdiDeviceName, gdi_device) != 0) continue;
                const auto& rate = paths[i].targetInfo.refreshRate;
                if (rate.Denominator > 0 && rate.Numerator > 0) {
                    const double hz = static_cast<double>(rate.Numerator) / static_cast<double>(rate.Denominator);
                    if (hz >= 23.0 && hz <= 1000.0) {
                        out_hz = hz;
                        return true;
                    }
                }
            }
            return false;
        } catch (...) {
            return false;
        }
    }

    void update_display_rate(std::chrono::steady_clock::time_point now, bool force = false) {
        const HMONITOR monitor = MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST);
        const bool monitor_changed = monitor && monitor != display_monitor;
        const bool factory_stale = factory && !factory->IsCurrent();
        const bool factory_changed = factory_stale && !factory_stale_probed;
        if (!force && !monitor_changed && !factory_changed && now < next_hz_probe) return;
        if (factory_changed) {
            factory_stale_probed = true;
            next_color_output_probe = {};
        } else if (!factory_stale) {
            factory_stale_probed = false;
        }
        MONITORINFOEXW info{};
        info.cbSize = sizeof(info);
        double measured_hz = 0.0;
        bool ok = false;
        if (monitor && GetMonitorInfoW(monitor, &info)) {
            ok = query_display_config_rate(info.szDevice, measured_hz);
            if (!ok) {
                DEVMODEW mode{};
                mode.dmSize = sizeof(mode);
                if (EnumDisplaySettingsW(info.szDevice, ENUM_CURRENT_SETTINGS, &mode) &&
                    mode.dmDisplayFrequency > 1) {
                    measured_hz = static_cast<double>(mode.dmDisplayFrequency);
                    ok = true;
                }
            }
        }
        if (ok) {
            const bool rate_changed = !display_refresh_valid || monitor_changed ||
                std::abs(measured_hz - display_hz_exact) > 0.25;
            display_monitor = monitor;
            display_hz_exact = measured_hz;
            display_hz = static_cast<unsigned>(std::clamp<long>(std::lround(measured_hz), 24L, 1000L));
            display_refresh_valid = true;
            display_probe_failures = 0;
            next_hz_probe = now + std::chrono::seconds(1);
            if (rate_changed) {
                interpolation.dlss.on_display_change();
                logging::write(std::format("d3d_preview display_rate hz={:.3f} rounded={} monitor_changed={}",
                    display_hz_exact, display_hz, monitor_changed ? 1 : 0));
            }
        } else {
            ++display_probe_failures;
            next_hz_probe = now + std::chrono::milliseconds(250);
            if (monitor_changed || display_probe_failures >= 3U) {
                // Never keep a stale high refresh rate from a previous monitor or failed probe.
                const bool state_changed = display_refresh_valid || display_hz != 60U ||
                    display_monitor != monitor;
                display_monitor = monitor;
                display_hz_exact = 60.0;
                display_hz = 60U;
                display_refresh_valid = false;
                if (state_changed) interpolation.dlss.on_display_change();
            }
        }
    }
    struct Surface {
        ComPtr<ID3D11Texture2D> texture;
        ComPtr<ID3D11RenderTargetView> target;
        ComPtr<ID3D11ShaderResourceView> view;
    };
    struct DlssLifecycleGuard {
        bool armed{};
        DlssLifecycleGuard() = default;
        DlssLifecycleGuard(const DlssLifecycleGuard&) = delete;
        DlssLifecycleGuard& operator=(const DlssLifecycleGuard&) = delete;
        DlssLifecycleGuard(DlssLifecycleGuard&& other) noexcept
            : armed(std::exchange(other.armed, false)) {}
        DlssLifecycleGuard& operator=(DlssLifecycleGuard&& other) noexcept {
            if (this != &other) {
                abort();
                armed = std::exchange(other.armed, false);
            }
            return *this;
        }
        ~DlssLifecycleGuard() { abort(); }
        void arm() {
            if (armed) return;
            const auto result = detail::notify_dlss_first_init_begin();
            if (result == detail::DlssLifecycleArm::Rejected)
                throw std::runtime_error("DLSS compatibility initialization guard could not be persisted");
            armed = result == detail::DlssLifecycleArm::Armed;
        }
        void complete() noexcept {
            if (std::exchange(armed, false)) detail::notify_dlss_first_output_ready();
        }
        void abort() noexcept {
            if (std::exchange(armed, false)) detail::notify_dlss_first_init_aborted();
        }
    };
    struct Interpolation {
        Surface current, previous, generated;
        std::int64_t previous_content_ns{}, current_content_ns{};
        bool detail_logged{};
        std::unique_ptr<detail::FrameGenerator> engine;
        DlssLifecycleGuard dlss_lifecycle;
        detail::InterpolationClock clock;
        detail::DlssSchedule dlss;
        detail::DlssPairPlan plan;
        detail::UpstreamLatencyTracker latency_tracker;
        detail::DlssBudgetRecovery budget_recovery;
        detail::PresentedPreviewFrame cached;
        UINT width{}, height{}, mode{}, slow_frames{};
        unsigned last_effective_ratio{1};
        bool pending{}, force_original{}, native_after_timeout{}, busy_skip{}, deadline_skip{};
        bool gpu_slow{}, preempted_by_new_frame{}, neutral_skip{};
        double busy_rate_ema{};
        std::chrono::steady_clock::time_point pair_started{};
        std::chrono::steady_clock::time_point last_new_frame_at{};
        std::chrono::steady_clock::time_point prev_native_display_at{};
        void reset_pair_feedback() noexcept {
            busy_skip = false;
            deadline_skip = false;
            gpu_slow = false;
            preempted_by_new_frame = false;
            neutral_skip = false;
        }
    } interpolation;
    detail::DlssLatencyConfig dlss_latency_config{load_dlss_latency_config()};
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
    std::mutex test_spike_mutex;
    std::uint64_t pending_test_spike_sample{};
    double pending_test_spike_ms{};
    bool pending_test_spike_armed{};
#endif
    bool interpolation_failed{};
    // Model compilation can take a second. Keep presenting source pictures,
    // and discard any stale result after a resize or device change.
    std::future<std::unique_ptr<detail::FrameGenerator>> loading;
    DlssLifecycleGuard loading_dlss_lifecycle;
    bool loading_discarded{};
    ComPtr<ID3D11Device> loading_device;
    UINT loading_width{}, loading_height{}, loading_mode{};
    std::chrono::steady_clock::time_point size_stable_at{};

    Surface make_surface(UINT width, UINT height, DXGI_FORMAT format) {
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = width;
        desc.Height = height;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = format;
        desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        ComPtr<ID3D11Texture2D> texture;
        Surface surface;
        check(device->CreateTexture2D(&desc, nullptr, &texture), "Create interpolation texture");
        check(device->CreateRenderTargetView(texture.Get(), nullptr, &surface.target), "Create interpolation RTV");
        check(device->CreateShaderResourceView(texture.Get(), nullptr, &surface.view), "Create interpolation SRV");
        surface.texture = texture;
        return surface;
    }

    bool prepare_interpolation(UINT width, UINT height) {
        if (interpolation.engine && interpolation.width == width && interpolation.height == height) return true;
        // Release any stale engine/surfaces while preserving DLSS auto-match state
        // across async model loading so stable source rates do not bounce on ready.
        if (interpolation.engine || interpolation.current.texture ||
            interpolation.previous.texture || interpolation.generated.texture) {
            const auto preserved_dlss = interpolation.dlss;
            interpolation = {};
            if (requested_mode == detail::Dlss) {
                interpolation.dlss = preserved_dlss;
                interpolation.dlss.previous_pts = 0;
                interpolation.dlss.index = 0;
            }
        }
        if (dxgi_format(output_state.actual_format) != DXGI_FORMAT_B8G8R8A8_UNORM)
            throw std::runtime_error("Frame generation requires SDR");
        if (std::chrono::steady_clock::now() < size_stable_at) return false;
        if (!loading.valid()) {
            loading_device = device;
            loading_width = width;
            loading_height = height;
            loading_mode = requested_mode;
            loading_discarded = false;
            if (requested_mode == detail::Dlss) loading_dlss_lifecycle.arm();
            loading = std::async(std::launch::async, [gpu=device, width, height, mode=requested_mode, nv=nvidia_adapter] {
                return detail::create_generator(gpu.Get(), width, height, mode, nv);
            });
            return false;
        }
        if (loading.wait_for(std::chrono::seconds(0)) != std::future_status::ready) return false;
        if (loading_discarded || loading_device.Get() != device.Get() || loading_width != width ||
            loading_height != height || loading_mode != requested_mode) {
            try { (void)loading.get(); } catch (...) {}
            loading = {};
            loading_discarded = false;
            loading_dlss_lifecycle.abort();
            loading_device.Reset();
            return false;
        }
        loading_device.Reset();
        interpolation.engine = loading.get();
        interpolation.dlss_lifecycle = std::move(loading_dlss_lifecycle);
        const auto engine_mode = interpolation.engine->mode();
        if ((engine_mode == detail::RifeLite || engine_mode == detail::Rife) && !rife_shader) {
            const auto blob = compile_shader(PreviewPixelShaders, "rifeMain", "ps_5_0");
            check(device->CreatePixelShader(blob->GetBufferPointer(), blob->GetBufferSize(),
                nullptr, &rife_shader), "Create RIFE static detail shader");
        }
        if (requested_mode == detail::Dlss && !detail_shader) {
            const auto blob = compile_shader(PreviewPixelShaders, "detailNativeMain", "ps_5_0");
            check(device->CreatePixelShader(blob->GetBufferPointer(), blob->GetBufferSize(),
                nullptr, &detail_shader), "Create DLSS static detail shader");
        }
        const auto format = requested_mode == detail::Dlss || requested_mode == detail::Fsr
            ? DXGI_FORMAT_R8G8B8A8_UNORM : DXGI_FORMAT_B8G8R8A8_UNORM;
        interpolation.current = make_surface(width, height, format);
        interpolation.previous = make_surface(width, height, format);
        interpolation.generated = make_surface(width, height, DXGI_FORMAT_R8G8B8A8_UNORM);
        logging::write(std::format("d3d_preview provider={} inference={}x{}", interpolation.engine->mode(), width, height));
        interpolation.width = width;
        interpolation.height = height;
        return true;
    }

    RenderResult disable_interpolation(const std::exception& error) {
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
        std::fprintf(stderr, "Frame provider unavailable: %s\n", error.what());
#endif
        logging::write(std::format("d3d_preview interpolation_disabled reason={}", error.what()));
        if (loading.valid()) {
            if (loading.wait_for(std::chrono::seconds(0)) == std::future_status::ready) {
                try { (void)loading.get(); } catch (...) {}
                loading = {};
                loading_discarded = false;
                loading_dlss_lifecycle.abort();
                loading_device.Reset();
            } else {
                loading_discarded = true;
            }
        } else {
            loading_dlss_lifecycle.abort();
        }
        interpolation = {};
        interpolation_failed = true;
        active_interpolation_mode.store(dxgi_format(output_state.actual_format) == DXGI_FORMAT_B8G8R8A8_UNORM
            ? detail::Unavailable : detail::SdrRequired);
        return RenderResult::Retry;
    }

    std::uint32_t frame_width{};
    std::uint32_t frame_height{};
    UINT target_width{};
    UINT target_height{};
    bool follows_frame_geometry{};
    std::uint32_t notified_geometry{};
    std::uint32_t ready_geometry{};
    UINT render_width{};
    UINT render_height{};
    UINT local_render_width{};
    UINT local_render_height{};
    bool using_limited_pass{};
    detail::PresentedPreviewFrame last_presented_frame;
    std::shared_ptr<const media::DecodedFrame> last_frame;
    std::uint64_t rendered_frames{};
    std::chrono::steady_clock::time_point first_presented_at{};
    std::atomic_bool refresh_requested{true};
    std::atomic_bool clear_requested{};
    std::atomic_uint32_t max_fps{60};
    // Packed as width in the high dword and height in the low dword so the
    // render thread never observes a mixed pair during a live preset change.
    std::atomic_uint64_t render_size_limit{};
    // Radius/exponent are published as one atomic value so a live device
    // switch cannot render one frame using a mixed profile.
    std::atomic_bool phone_frame{false};
    std::mutex device_frame_mutex;
    std::shared_ptr<const DeviceFrameArtwork> requested_artwork;
    std::shared_ptr<const DeviceFrameArtwork> uploaded_artwork;
    ComPtr<ID3D11ShaderResourceView> device_frame_view;
    ComPtr<ID3D11ShaderResourceView> device_mask_view;
    int artwork_rotation{};
    std::optional<detail::SensorBounds> artwork_sensor;
    detail::WirelessLandscapeOrientation wireless_landscape_orientation;
    bool hide_artwork_sensor{};
    std::atomic<int> presented_artwork_rotation{-1};
    bool artwork_active{};
    std::atomic_uint64_t corner_profile{pack_corner_profile(0.1784F, 2.36F)};
    std::mutex image_adjustments_mutex;
    ImageAdjustments image_adjustments;
    std::atomic_int rotation_quarter_turns{};
    std::atomic_uint64_t color_output_policy_generation{};
    // A single packed load prevents torn diagnostics. Renderer-owned fields
    // still advance as their underlying facts change, so a newly detected SDR
    // monitor may legitimately coexist briefly with the previous HDR surface.
    // Source HDR uses 0=unknown, 1=SDR, 2=HDR.
    std::atomic_uint32_t diagnostic_output_snapshot{};
    media::PixelFormat texture_pixel_format{media::PixelFormat::Nv12};
    std::atomic_uint64_t color_signature{};
    HMONITOR configured_monitor{};
    MonitorHdrCapability configured_monitor_hdr{MonitorHdrCapability::Sdr};
    HMONITOR last_probed_monitor{};
    bool factory_refresh_pending{true};
    std::uint64_t monitor_generation{};
    std::chrono::steady_clock::time_point next_color_output_probe{};
    std::chrono::steady_clock::time_point next_resize_allowed{};
    std::uint32_t scheduled_fps{};
    std::chrono::steady_clock::time_point next_present_due{};
    PreviewWait preview_wait;

    struct CadenceSample {
        std::chrono::steady_clock::time_point started_at{};
        std::uint64_t presented{}, generated{}, retries{}, cap_waits{}, duplicate_waits{}, empty_waits{};
        std::uint64_t sleep_calls{};
        double prepare_ms{}, provider_ms{}, output_ms{}, render_ms{}, sleep_ms{}, max_sleep_ms{};
        double original_age_ms{}, generation_ms{};
        unsigned timed_originals{}, runs{};
    } cadence;

    mutable std::mutex perf_mutex;
    PreviewPerfSnapshot perf_stats{};
    std::atomic_bool perf_reset_requested{};
    std::uint64_t last_seen_frame_pts{};

    void sync_perf_telemetry() noexcept {
        detail::GenerationTelemetry gt{};
        const bool has_engine = interpolation.engine != nullptr;
        if (has_engine) gt = interpolation.engine->telemetry();
        std::lock_guard lock(perf_mutex);
        perf_stats.active_ratio = (requested_mode == detail::Dlss && dlss_latency_config.enabled)
            ? interpolation.last_effective_ratio
            : interpolation.dlss.ratio;
        perf_stats.active_mode = active_interpolation_mode.load(std::memory_order_relaxed);
        perf_stats.gen_probe_count = interpolation.budget_recovery.probe_count;
        if (has_engine) {
            perf_stats.gen_batches = gt.batches;
            perf_stats.gen_frames = gt.generated_frames;
            perf_stats.gen_gpu_samples = gt.gpu_samples;
            perf_stats.gen_gpu_extra_frames = gt.gpu_extra_frames;
            perf_stats.gen_first_frame_samples = gt.first_frame_samples;
            perf_stats.gen_first_ready_pred_samples = gt.first_ready_pred_samples;
            perf_stats.gen_cpu_copy_in_ms = gt.cpu_copy_in_ms;
            perf_stats.gen_cpu_flow_ms = gt.cpu_flow_ms;
            perf_stats.gen_cpu_handoff_in_ms = gt.cpu_handoff_in_ms;
            perf_stats.gen_cpu_dlss_first_ms = gt.cpu_dlss_first_ms;
            perf_stats.gen_cpu_dlss_extra_ms = gt.cpu_dlss_extra_ms;
            perf_stats.gen_cpu_submit_ms = gt.cpu_submit_ms;
            perf_stats.gen_cpu_fence_wait_ms = gt.cpu_fence_wait_ms;
            perf_stats.gen_cpu_handoff_out_ms = gt.cpu_handoff_out_ms;
            perf_stats.gen_gpu_dlss_first_ms = gt.gpu_dlss_first_ms;
            perf_stats.gen_gpu_dlss_extra_ms = gt.gpu_dlss_extra_ms;
            perf_stats.gen_gpu_batch_total_ms = gt.gpu_batch_total_ms;
            perf_stats.gen_first_frame_ready_ms = gt.first_frame_ready_ms;
            perf_stats.gen_batch_ready_ms = gt.batch_ready_ms;
            perf_stats.gen_first_ready_pred_err_ms = gt.first_ready_pred_err_ms;
            perf_stats.gen_last_actual_first_ready_ms = gt.last_actual_first_ready_ms;
            perf_stats.gen_current_est_first_ready_ms = gt.current_est_first_ready_ms;
        }
    }

    std::chrono::steady_clock::time_point active_local_deadline() const noexcept {
        return interpolation.plan.local_deadline.time_since_epoch().count() != 0
            ? interpolation.plan.local_deadline
            : interpolation.plan.original_deadline;
    }

    void apply_dlss_feedback(detail::DlssPerfFeedback feedback, bool gpu_slow, bool busy_overload,
        bool deadline_overload, bool period_overrun, bool preempted, double elapsed_ms) {
        const auto prev_ceiling = interpolation.dlss.ceiling;
        interpolation.dlss.observe(feedback);
        {
            std::lock_guard lock(perf_mutex);
            if (gpu_slow) ++perf_stats.overload_gpu_slow;
            if (busy_overload) ++perf_stats.overload_present_busy;
            if (deadline_overload) ++perf_stats.overload_deadline_expired;
            if (interpolation.dlss.ceiling < prev_ceiling) ++perf_stats.ratio_downshifts;
        }
        if (interpolation.dlss.ceiling != prev_ceiling) {
            const char* fb_name = feedback == detail::DlssPerfFeedback::Overloaded ? "overloaded"
                : feedback == detail::DlssPerfFeedback::Neutral ? "neutral" : "healthy";
            logging::write(std::format(
                "d3d_preview dlss_ceiling_change {}->{} ratio={} feedback={} preempt={} gpu_slow={} busy={} deadline={} period_overrun={} elapsed_ms={:.2f}",
                prev_ceiling, interpolation.dlss.ceiling, interpolation.dlss.ratio, fb_name,
                preempted ? 1 : 0, gpu_slow ? 1 : 0, busy_overload ? 1 : 0,
                deadline_overload ? 1 : 0, period_overrun ? 1 : 0, elapsed_ms));
        }
    }

    // Use the same remaining-slot test at all three points that can detect a
    // newer input. Evaluate before advancing last_presented_idx to the endpoint.
    void skip_remaining_dlss(std::chrono::steady_clock::time_point now, bool preempted) {
        auto& plan = interpolation.plan;
        const auto step = detail::DlssLowLatencyScheduler::select_next(plan, now,
            interpolation.engine && interpolation.engine->is_async(), preempted, {});
        interpolation.preempted_by_new_frame |= preempted;
        if (!plan.explicit_budget && step.local_expired) interpolation.deadline_skip = true;
        else interpolation.neutral_skip = true;
        plan.last_presented_idx = plan.planned_ratio - 1U;
    }

    void settle_dlss_pair(std::chrono::steady_clock::time_point now, unsigned multiplier,
        unsigned fps, bool abandoned, bool preempted = false) {
        const auto& plan = interpolation.plan;
        const bool planned = dlss_latency_config.enabled && plan.active;
        const bool budgeted = planned && plan.explicit_budget;
        const double elapsed_ms = detail::DlssLowLatencyScheduler::to_ms(now - interpolation.pair_started);
        const double period_ms = planned ? plan.source_period_ms :
            1000.0 * std::max(2U, multiplier) / std::max(1U, fps);
        // Measure the allowance from the scheduler's own origin, but charge
        // upload/draw time to the total elapsed budget.
        const double span_ms = planned
            ? detail::DlssLowLatencyScheduler::to_ms(active_local_deadline() - plan.pair_started)
            : period_ms;
        const double limit_ms = dlss_latency_config.enabled
            ? std::max(1.08 * period_ms, span_ms + 2.5) : 1.04 * period_ms;
        const bool period_overrun = !budgeted && (abandoned && !planned
            ? elapsed_ms >= period_ms : elapsed_ms > limit_ms);
        const bool deadline = interpolation.deadline_skip ||
            (abandoned && planned && !budgeted && now >= active_local_deadline());
        const bool busy = interpolation.busy_skip && !budgeted;
        const bool overloaded = interpolation.gpu_slow || busy || deadline || period_overrun;
        preempted |= interpolation.preempted_by_new_frame;
        const bool neutral = abandoned || preempted || interpolation.neutral_skip || interpolation.busy_skip;
        const auto feedback = overloaded ? detail::DlssPerfFeedback::Overloaded
            : neutral ? detail::DlssPerfFeedback::Neutral : detail::DlssPerfFeedback::Healthy;
        apply_dlss_feedback(feedback, interpolation.gpu_slow, busy, deadline,
            period_overrun, preempted, elapsed_ms);
    }

    void abandon_dlss_pair(std::chrono::steady_clock::time_point now, unsigned multiplier,
        unsigned fps, bool preempted) {
        settle_dlss_pair(now, multiplier, fps, true, preempted);
        interpolation.pending = interpolation.force_original = false;
        interpolation.plan = {};
        interpolation.cached.clear();
        interpolation.reset_pair_feedback();
        std::lock_guard lock(perf_mutex);
        ++perf_stats.skipped_originals;
    }

    double frame_burst_age_ms(const media::DecodedFrame& frame, std::chrono::steady_clock::time_point now) const noexcept {
        auto release_at = frame.received_at;
        const auto pa = frame.present_after.load();
        if (pa.time_since_epoch().count() != 0 && pa <= now &&
            (release_at.time_since_epoch().count() == 0 || pa > release_at)) {
            release_at = pa;
        }
        if (release_at.time_since_epoch().count() == 0 || release_at > now) return 0.0;
        const double raw_ms = detail::DlssLowLatencyScheduler::to_ms(now - release_at);
        return std::max(0.0, raw_ms - interpolation.latency_tracker.baseline_ms());
    }

    // One writer per swap chain. Busy/occluded attempts, polls, and black
    // clears never reach Presented. Keep logging's longer window independent.
    std::chrono::steady_clock::time_point rate_start{};
    unsigned rate_frames{};
    std::atomic<double> measured_fps{-1.0};
    std::atomic<std::int64_t> rate_sample_ms{};

    void reset_rate() noexcept {
        rate_start = {};
        rate_frames = 0;
        measured_fps.store(-1.0, std::memory_order_relaxed);
    }

    void sample_rate(std::chrono::steady_clock::time_point now) noexcept {
        if (rate_start == std::chrono::steady_clock::time_point{}) return;
        const auto seconds = std::chrono::duration<double>(now - rate_start).count();
        if (seconds < 1.0) return;
        measured_fps.store(rate_frames / seconds, std::memory_order_relaxed);
        rate_sample_ms.store(std::chrono::duration_cast<std::chrono::milliseconds>(
            now.time_since_epoch()).count(), std::memory_order_release);
        rate_start = now;
        rate_frames = 0;
    }

    void report_cadence(std::chrono::steady_clock::time_point now) {
        if (cadence.started_at.time_since_epoch().count() == 0) cadence.started_at = now;
        const auto seconds = std::chrono::duration<double>(now - cadence.started_at).count();
        if (seconds < 5.0) return;
        if (cadence.presented != 0 || cadence.retries != 0) {
            logging::write(std::format(
                "d3d_preview cadence window_s={:.3f} present_fps={:.2f} presented={} interpolated={} retries={} "
                "cap_waits={} duplicate_waits={} empty_waits={} prepare_ms={:.3f} provider_ms={:.3f} "
                "output_ms={:.3f} render_ms={:.3f} sleep_ms={:.3f} sleep_calls={} max_sleep_ms={:.3f} "
                "generation_ms={:.2f} original_age_ms={:.2f}",
                seconds, static_cast<double>(cadence.presented) / seconds,
                cadence.presented, cadence.generated, cadence.retries, cadence.cap_waits, cadence.duplicate_waits,
                cadence.empty_waits, cadence.prepare_ms, cadence.provider_ms, cadence.output_ms,
                cadence.render_ms, cadence.sleep_ms, cadence.sleep_calls, cadence.max_sleep_ms,
                cadence.generation_ms / std::max(1U, cadence.runs),
                cadence.original_age_ms / std::max(1U, cadence.timed_originals)));
        }
        cadence = {};
        cadence.started_at = now;
    }

    void sleep_preview(std::chrono::microseconds duration) {
        const auto started = std::chrono::steady_clock::now();
        preview_wait.wait(duration
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
            , test_hooks.wait_for_timer
#endif
        );
        const auto elapsed = std::chrono::duration<double, std::milli>(
            std::chrono::steady_clock::now() - started).count();
        ++cadence.sleep_calls;
        cadence.sleep_ms += elapsed;
        cadence.max_sleep_ms = std::max(cadence.max_sleep_ms, elapsed);
    }

    Impl(HWND value, FrameProvider frame_provider
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
        , PreviewTestHooks hooks
#endif
    ) : window(value), provider(std::move(frame_provider)) {
        follows_frame_geometry = GetPropW(window, AppliedPreviewGeometry) != nullptr;
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
        test_hooks = std::move(hooks);
#endif
        try {
            initialize();
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
            if (test_hooks.after_initialize) test_hooks.after_initialize();
#endif
            worker = std::jthread([this](std::stop_token token) { run(token); });
        } catch (...) {
            // A partially initialized swap chain also owns its HWND. Impl's
            // destructor is not called when construction throws.
            release_device_resources();
            throw;
        }
    }

    ~Impl() {
        if (worker.joinable()) {
            worker.request_stop();
            worker.join();
        }
        // Finish pending provider creation while both devices are still alive.
        if (loading.valid()) {
            try { (void)loading.get(); }
            catch (...) { } // Initialization may have failed during shutdown.
        }
        loading_dlss_lifecycle.abort();
        loading_device.Reset();
        release_device_resources();
    }

    void initialize() {
        RECT rect{};
        main_preview = GetPropW(window, L"iPhoneMirrorMainPreview") != nullptr;
        const auto previous_dpi = main_preview
            ? SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(window)) : nullptr;
        GetClientRect(window, &rect);
        if (previous_dpi) (void)SetThreadDpiAwarenessContext(previous_dpi);
        target_width = std::max<LONG>(1, rect.right - rect.left);
        target_height = std::max<LONG>(1, rect.bottom - rect.top);
        const auto window_style = GetWindowLongPtrW(window, GWL_STYLE);
        const auto extended_style = GetWindowLongPtrW(window, GWL_EXSTYLE);
        composition_mode = (extended_style & WS_EX_NOREDIRECTIONBITMAP) != 0 &&
            ((window_style & WS_CHILD) == 0 || main_preview);

        constexpr D3D_FEATURE_LEVEL levels[] = {
            D3D_FEATURE_LEVEL_11_1,
            D3D_FEATURE_LEVEL_11_0,
        };
        D3D_FEATURE_LEVEL selected{};
        const auto chosen = preferred_adapter ? find_adapter(0, preferred_adapter) : AdapterChoice{};
        if (preferred_adapter && !chosen.adapter)
            logging::write("d3d_preview requested GPU unavailable, using Windows default");
        use_readback = false;
        check(D3D11CreateDevice(chosen.adapter.Get(),
            chosen.adapter ? D3D_DRIVER_TYPE_UNKNOWN : D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
            levels, static_cast<UINT>(std::size(levels)), D3D11_SDK_VERSION,
            &device, &selected, &context), "D3D11CreateDevice");

        ComPtr<IDXGIDevice> dxgi_device;
        ComPtr<IDXGIAdapter> adapter;
        check(device.As(&dxgi_device), "query IDXGIDevice");
        ComPtr<IDXGIDevice1> dxgi_device1;
        if (SUCCEEDED(dxgi_device.As(&dxgi_device1))) {
            // Limit queued presents without waiting on the swap-chain latency
            // handle. On a WPF HwndHost child window that handle was observed
            // to signal every ~78 ms instead of each vblank.
            check(dxgi_device1->SetMaximumFrameLatency(multi_frame_queue ? 2 : 1),
                "IDXGIDevice1 SetMaximumFrameLatency");
        }
        check(dxgi_device->GetAdapter(&adapter), "IDXGIDevice GetAdapter");
        DXGI_ADAPTER_DESC gpu{};
        check(adapter->GetDesc(&gpu), "IDXGIAdapter GetDesc");
        nvidia_adapter = gpu.VendorId == 0x10de;
        actual_adapter_key = chosen.key;
        dlss_bypass_supported.reset();
        if (!actual_adapter_key && nvidia_adapter) {
            for (UINT index = 0; ; ++index) {
                const auto candidate = find_adapter(index, 0);
                if (!candidate.adapter) break;
                if (candidate.desc.AdapterLuid.LowPart == gpu.AdapterLuid.LowPart &&
                    candidate.desc.AdapterLuid.HighPart == gpu.AdapterLuid.HighPart) {
                    actual_adapter_key = candidate.key;
                    break;
                }
            }
        }
        logging::write(std::format("d3d_preview gpu vendor={:04X} device={:04X} adapter={}",
            gpu.VendorId, gpu.DeviceId, chosen.key));
        check(adapter->GetParent(IID_PPV_ARGS(&factory)), "query IDXGIFactory2");
        factory_refresh_pending = true;
        const auto monitor = MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST);
        const auto hdr_monitor = monitor_hdr_state(factory.Get(), window);
        publish_diagnostic_field(diagnostic_output_snapshot,
            DiagnosticMonitorMask,
            static_cast<std::uint32_t>(hdr_monitor) << DiagnosticMonitorShift);
        last_probed_monitor = monitor;
        if (hdr_monitor != MonitorHdrCapability::Unknown) {
            configured_monitor = monitor;
            configured_monitor_hdr = hdr_monitor;
            ++monitor_generation;
            factory_refresh_pending = false;
        }
        const auto now = std::chrono::steady_clock::now();
        next_color_output_probe = now + (hdr_monitor == MonitorHdrCapability::Unknown
            ? std::chrono::milliseconds(250) : std::chrono::seconds(1));
        next_resize_allowed = {};
        DXGI_SWAP_CHAIN_DESC1 swap_description{};
        swap_description.Width = target_width;
        swap_description.Height = target_height;
        // Start in the inexpensive SDR format. The first HDR frame upgrades
        // the swap chain only when the window is actually on an HDR display.
        swap_description.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        swap_description.SampleDesc.Count = 1;
        swap_description.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        swap_description.BufferCount = multi_frame_queue ? 3 : 2;
        swap_description.Scaling = DXGI_SCALING_STRETCH;
        swap_description.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        swap_description.AlphaMode = composition_mode
            ? DXGI_ALPHA_MODE_PREMULTIPLIED
            : DXGI_ALPHA_MODE_IGNORE;
        const auto create_swap_chain = [&](DXGI_FORMAT format) -> HRESULT {
            swap_description.Format = format;
            ComPtr<IDXGISwapChain1> candidate;
            const auto result = composition_mode
                ? factory->CreateSwapChainForComposition(device.Get(), &swap_description,
                    nullptr, &candidate)
                : factory->CreateSwapChainForHwnd(device.Get(), window, &swap_description,
                    nullptr, nullptr, &candidate);
            if (FAILED(result)) return result;
            if (format == DXGI_FORMAT_R16G16B16A16_FLOAT) {
                ComPtr<IDXGISwapChain3> swap_chain3;
                UINT support{};
                if (FAILED(candidate.As(&swap_chain3)) ||
                    FAILED(swap_chain3->CheckColorSpaceSupport(
                        DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709, &support)) ||
                    (support & DXGI_SWAP_CHAIN_COLOR_SPACE_SUPPORT_FLAG_PRESENT) == 0 ||
                    FAILED(swap_chain3->SetColorSpace1(
                        DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709))) {
                    return DXGI_ERROR_UNSUPPORTED;
                }
            }
            swap_chain = std::move(candidate);
            return S_OK;
        };
        const auto swap_result = create_swap_chain(swap_description.Format);
        check(swap_result, composition_mode
            ? "CreateSwapChainForComposition" : "CreateSwapChainForHwnd");

        if (composition_mode) {
            check(DCompositionCreateDevice(dxgi_device.Get(), IID_PPV_ARGS(&composition_device)),
                "DCompositionCreateDevice");
            check(composition_device->CreateTargetForHwnd(window, TRUE, &composition_target),
                "IDCompositionDevice CreateTargetForHwnd");
            check(composition_device->CreateVisual(&composition_visual),
                "IDCompositionDevice CreateVisual");
            check(composition_visual->SetContent(swap_chain.Get()),
                "IDCompositionVisual SetContent");
            check(composition_device->CreateEffectGroup(&composition_effect),
                "IDCompositionDevice CreateEffectGroup");
            applied_opacity = opacity.load(std::memory_order_relaxed);
            check(composition_effect->SetOpacity(applied_opacity),
                "IDCompositionEffectGroup SetOpacity");
            check(composition_visual->SetEffect(composition_effect.Get()),
                "IDCompositionVisual SetEffect");
            check(composition_target->SetRoot(composition_visual.Get()),
                "IDCompositionTarget SetRoot");
            check(composition_device->Commit(), "IDCompositionDevice Commit");
        } else {
            (void)factory->MakeWindowAssociation(window, DXGI_MWA_NO_ALT_ENTER);
        }

        const auto vertex_blob = compile_shader(VertexShader, "main", "vs_5_0");
        const auto pixel_blob = compile_shader(PreviewPixelShaders, "nv12Main", "ps_5_0");
        const auto copy_pixel_blob = compile_shader(PreviewPixelShaders, "copyMain", "ps_5_0");
        const auto mask_pixel_blob = compile_shader(PreviewPixelShaders, "maskMain", "ps_5_0");
        check(device->CreateVertexShader(vertex_blob->GetBufferPointer(), vertex_blob->GetBufferSize(),
            nullptr, &vertex_shader), "CreateVertexShader");
        check(device->CreatePixelShader(pixel_blob->GetBufferPointer(), pixel_blob->GetBufferSize(),
            nullptr, &pixel_shader), "CreatePixelShader");
        check(device->CreatePixelShader(copy_pixel_blob->GetBufferPointer(),
            copy_pixel_blob->GetBufferSize(), nullptr, &copy_pixel_shader),
            "Create copy PixelShader");
        logging::write("d3d_preview DLSS config inference=source detail_C=enabled");
        check(device->CreatePixelShader(mask_pixel_blob->GetBufferPointer(),
            mask_pixel_blob->GetBufferSize(), nullptr, &mask_pixel_shader),
            "Create mask PixelShader");

        D3D11_BUFFER_DESC constant_description{};
        constant_description.ByteWidth = sizeof(ShapeConstantData);
        constant_description.Usage = D3D11_USAGE_DYNAMIC;
        constant_description.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        constant_description.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        check(device->CreateBuffer(&constant_description, nullptr, &shape_constants),
            "Create shape constant buffer");

        D3D11_SAMPLER_DESC sampler_description{};
        sampler_description.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
        sampler_description.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
        sampler_description.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
        sampler_description.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        sampler_description.MaxLOD = D3D11_FLOAT32_MAX;
        check(device->CreateSamplerState(&sampler_description, &sampler), "CreateSamplerState");
        recreate_target();
        output_state = {};
        output_state.monitor_generation = monitor_generation;
        output_state.policy_generation =
            color_output_policy_generation.load(std::memory_order_acquire);
        output::commit_device_rebuild(output_state,
            output_surface_format(swap_description.Format),
            swap_description.Format == DXGI_FORMAT_R16G16B16A16_FLOAT
                ? output::AppliedColorSpace::Hdr
                : output::AppliedColorSpace::Sdr,
            true);
        publish_diagnostic_field(diagnostic_output_snapshot,
            DiagnosticHdrSurfaceMask,
            static_cast<std::uint32_t>(hdr_surface_active()) << DiagnosticHdrSurfaceShift);
        present_black();
        logging::write(std::format(
            "d3d_preview initialized feature_level=0x{:04X} target={}x{} mode={} output={} hdr_monitor={}",
            static_cast<unsigned>(selected), target_width, target_height,
            composition_mode ? "composition" : "hwnd",
            output_state.applied_color_space == output::AppliedColorSpace::Hdr
                ? "scrgb_fp16" : "sdr_bgra8",
            monitor_hdr_state_name(hdr_monitor)));
    }

    void release_device_resources() noexcept {
        stream_reader = {};
        stream_shader.Reset();
        if (recorder.count) {
            if (const auto output = recorder.owner.lock()) output->fail(PreviewRecording::Unavailable);
        }
        recorder = {};
        record_shader.Reset();
        if (context) {
            context->ClearState();
        }
        if (composition_visual) (void)composition_visual->SetContent(nullptr);
        if (composition_device) (void)composition_device->Commit();

        release_shared_gpu_frame();
        target.Reset();
        device_frame_view.Reset();
        device_mask_view.Reset();
        uploaded_artwork.reset();
        artwork_active = false;
        render_view.Reset();
        render_target.Reset();
        render_texture.Reset();
        y_view.Reset();
        uv_view.Reset();
        y_texture.Reset();
        uv_texture.Reset();
        sampler.Reset();
        shape_constants.Reset();
        interpolation = {};
        interpolation_failed = false;
        mask_pixel_shader.Reset();
        copy_pixel_shader.Reset();
        detail_shader.Reset();
        rife_shader.Reset();
        pixel_shader.Reset();
        vertex_shader.Reset();
        composition_visual.Reset();
        composition_effect.Reset();
        composition_target.Reset();
        composition_device.Reset();
        swap_chain.Reset();
        // D3D11 defers object destruction. Flush only after all back-buffer
        // views, pipeline bindings and swap-chain references are released;
        // otherwise the next flip-model chain for this HWND can fail with
        // E_ACCESSDENIED, leaving an actively decoding session black.
        if (context) context->Flush();
        factory.Reset();
        context.Reset();
        device.Reset();

        frame_width = frame_height = 0;
        render_width = render_height = 0;
        local_render_width = local_render_height = 0;
        using_limited_pass = false;
        scheduled_fps = 0;
        next_present_due = {};
        next_resize_allowed = {};
        next_hz_probe = {};
        factory_stale_probed = false;
        display_refresh_valid = false;
        output_state.target_valid = false;
        output_state.applied_color_space = output::AppliedColorSpace::Invalid;
        output_state.color_space_monitor_generation = 0;
        output_state.last_failure = output::Failure::DeviceLost;
        publish_diagnostic_field(diagnostic_output_snapshot,
            DiagnosticHdrSurfaceMask, 0);
    }

    void rebuild_device_resources() {
        const auto removed_reason = device ? device->GetDeviceRemovedReason() : E_POINTER;
        logging::write(std::format(
            "d3d_preview device_rebuild_begin removed_hr=0x{:08X}",
            static_cast<unsigned>(removed_reason)));
        release_device_resources();
        try {
            try {
                initialize();
            } catch (const std::exception& error) {
                if (!preferred_adapter) throw;
                logging::write(std::format("d3d_preview GPU fallback to default: {}", error.what()));
                release_device_resources();
                preferred_adapter = 0;
                initialize();
            }
            refresh_requested.store(true, std::memory_order_release);
            color_signature.store(0, std::memory_order_relaxed);
            logging::write("d3d_preview device_rebuild_complete");
        } catch (...) {
            release_device_resources();
            logging::write("d3d_preview device_rebuild_failed");
            throw;
        }
    }

    bool hdr_surface_active() const noexcept {
        return output_state.target_valid &&
            output_state.actual_format == output::SurfaceFormat::Rgba16Float &&
            output_state.applied_color_space == output::AppliedColorSpace::Hdr;
    }

    HRESULT try_recreate_target() noexcept {
        ComPtr<ID3D11Texture2D> back_buffer;
        auto result = swap_chain
            ? swap_chain->GetBuffer(0, IID_PPV_ARGS(&back_buffer)) : E_POINTER;
        if (FAILED(result)) return result;
        ComPtr<ID3D11RenderTargetView> replacement;
        result = device->CreateRenderTargetView(
            back_buffer.Get(), nullptr, &replacement);
        if (FAILED(result)) return result;
        target = std::move(replacement);
        return S_OK;
    }

    void recreate_target() {
        target.Reset();
        check(try_recreate_target(), "recreate swap-chain target");
    }

    void release_swap_chain_targets() noexcept {
        interpolation = {};
        interpolation_failed = false;
        ID3D11ShaderResourceView* empty[] = {nullptr, nullptr, nullptr};
        context->PSSetShaderResources(0, 3, empty);
        context->OMSetRenderTargets(0, nullptr, nullptr);
        // Immediate contexts retain binding references after the owning ComPtr
        // is reset. ResizeBuffers requires every back-buffer reference gone.
        context->ClearState();
        context->Flush();
        target.Reset();
        render_view.Reset();
        render_target.Reset();
        render_texture.Reset();
        render_width = render_height = 0;
    }

    HRESULT set_swap_chain_color_space(output::Mode mode) noexcept {
        ComPtr<IDXGISwapChain3> swap_chain3;
        auto result = swap_chain.As(&swap_chain3);
        if (FAILED(result)) return result;
        const auto color_space = mode == output::Mode::Hdr
            ? DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709
            : DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709;
        UINT support{};
        result = swap_chain3->CheckColorSpaceSupport(color_space, &support);
        if (FAILED(result)) return result;
        if ((support & DXGI_SWAP_CHAIN_COLOR_SPACE_SUPPORT_FLAG_PRESENT) == 0)
            return DXGI_ERROR_UNSUPPORTED;
        return swap_chain3->SetColorSpace1(color_space);
    }

    bool update_output_mode(const media::DecodedFrame& frame) {
        publish_diagnostic_field(diagnostic_output_snapshot,
            DiagnosticSourceHdrMask,
            (frame.color.is_hdr() ? 2U : 1U) << DiagnosticSourceHdrShift);
        const auto now = std::chrono::steady_clock::now();
        const auto monitor = MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST);
        if (monitor != last_probed_monitor || now >= next_color_output_probe) {
            bool factory_refresh_failed{};
            if (factory && !factory->IsCurrent()) {
                ComPtr<IDXGIFactory2> replacement;
                const auto result = CreateDXGIFactory1(IID_PPV_ARGS(&replacement));
                if (SUCCEEDED(result)) {
                    factory = std::move(replacement);
                    factory_refresh_pending = true;
                    factory_stale_probed = false;
                } else {
                    factory_refresh_failed = true;
                }
                logging::write(std::format(
                    "d3d_preview factory_refresh hr=0x{:08X}",
                    static_cast<unsigned>(result)));
            }
            const auto active_hdr = factory_refresh_failed
                ? MonitorHdrCapability::Unknown : monitor_hdr_state(factory.Get(), window);
            publish_diagnostic_field(diagnostic_output_snapshot,
                DiagnosticMonitorMask,
                static_cast<std::uint32_t>(active_hdr) << DiagnosticMonitorShift);
            last_probed_monitor = monitor;
            if (active_hdr == MonitorHdrCapability::Unknown) {
                // DXGI output enumeration can be briefly unavailable while a
                // window crosses monitors. Keep the active format/color space
                // stable and retry without publishing a false SDR transition.
                next_color_output_probe = now + std::chrono::milliseconds(250);
                logging::write(std::format(
                    "d3d_preview monitor_probe monitor={} advanced_color=unknown "
                    "generation={} retry_ms=250",
                    reinterpret_cast<std::uintptr_t>(monitor), monitor_generation));
            } else {
                const bool capability_changed = monitor != configured_monitor ||
                    active_hdr != configured_monitor_hdr || factory_refresh_pending;
                if (capability_changed) ++monitor_generation;
                if (capability_changed) {
                    logging::write(std::format(
                        "d3d_preview monitor_changed monitor={} advanced_color={} generation={}",
                        reinterpret_cast<std::uintptr_t>(monitor),
                        monitor_hdr_state_name(active_hdr), monitor_generation));
                }
                configured_monitor = monitor;
                configured_monitor_hdr = active_hdr;
                factory_refresh_pending = false;
                next_color_output_probe = now + std::chrono::seconds(1);
            }
        }

        // The generation is published after the preference. Acquiring it first
        // guarantees that consuming a new generation also sees its policy.
        const auto policy_generation =
            color_output_policy_generation.load(std::memory_order_acquire);
        const auto preference = unpack_output_diagnostics(
            diagnostic_output_snapshot.load(std::memory_order_acquire))
            .requested_preference;
        const bool want_hdr = frame.color.is_hdr() &&
            configured_monitor_hdr == MonitorHdrCapability::Hdr &&
            preference != media::ColorOutputPreference::ForceSdrToneMap;
        const auto desired_mode = want_hdr ? output::Mode::Hdr : output::Mode::Sdr;
        const auto now_ms = steady_milliseconds();
        const auto plan = output::plan_update(
            output_state, desired_mode, monitor_generation,
            policy_generation, now_ms);
        if (plan.action == output::Action::None) return false;
        if (plan.action == output::Action::RebuildDevice) {
            rebuild_device_resources();
            return true;
        }

        struct Backend {
            Impl& owner;
            HRESULT resize_hr{S_FALSE};
            HRESULT color_hr{S_FALSE};
            HRESULT target_hr{S_FALSE};

            void release_targets() noexcept { owner.release_swap_chain_targets(); }
            output::Failure resize(output::SurfaceFormat format) noexcept {
                resize_hr = owner.swap_chain->ResizeBuffers(0,
                    owner.target_width, owner.target_height, dxgi_format(format), 0);
                return classify_output_failure(resize_hr);
            }
            output::Failure set_color_space(output::Mode mode) noexcept {
                color_hr = owner.set_swap_chain_color_space(mode);
                // Some drivers reject SetColorSpace1 with E_INVALIDARG even
                // after CheckColorSpaceSupport advertises PRESENT support.
                if (color_hr == E_INVALIDARG) return output::Failure::Unsupported;
                return classify_output_failure(color_hr);
            }
            output::Failure create_target() noexcept {
                target_hr = owner.try_recreate_target();
                return classify_output_failure(target_hr);
            }
        } backend{*this};

        const auto result = output::execute_transaction(output_state, backend, now_ms);
        publish_diagnostic_field(diagnostic_output_snapshot,
            DiagnosticHdrSurfaceMask,
            static_cast<std::uint32_t>(hdr_surface_active()) << DiagnosticHdrSurfaceShift);
        if (result.failure != output::Failure::None) {
            logging::write(std::format(
                "d3d_preview output_switch_failed requested={} failure={} "
                "resize_hr=0x{:08X} color_hr=0x{:08X} target_hr=0x{:08X} "
                "actual_format={} color_space={} target_valid={} retry_at_ms={}",
                want_hdr ? "hdr_scrgb" : "sdr_bgra8",
                output_failure_name(result.failure),
                static_cast<unsigned>(backend.resize_hr),
                static_cast<unsigned>(backend.color_hr),
                static_cast<unsigned>(backend.target_hr),
                static_cast<unsigned>(output_state.actual_format),
                static_cast<unsigned>(output_state.applied_color_space),
                output_state.target_valid ? "true" : "false",
                output_state.retry_not_before_ms));
        }
        if (result.rebuild_device) {
            rebuild_device_resources();
            return true;
        }
        if (result.applied) {
            color_signature.store(0, std::memory_order_relaxed);
            logging::write(std::format("d3d_preview output_switched output={}",
                hdr_surface_active() ? "hdr_scrgb" : "sdr_bgra8"));
        } else if (!output_state.target_valid) {
            refresh_requested.store(true, std::memory_order_release);
        }
        if (result.needs_redraw)
            color_signature.store(0, std::memory_order_relaxed);
        return result.applied || result.needs_redraw;
    }

    void update_shape_constants(float width, float height, bool enabled, int rotation = 0,
        const media::DecodedFrame* frame = nullptr,
        const D3D11_VIEWPORT* picture = nullptr) {
        ShapeConstantData values{};
        values.output_width = width;
        values.output_height = height;
        if (picture) {
            values.output_width = picture->Width;
            values.output_height = picture->Height;
            values.output_origin[0] = picture->TopLeftX;
            values.output_origin[1] = picture->TopLeftY;
        }
        const auto packed_profile = corner_profile.load(std::memory_order_relaxed);
        const auto normalized_radius = std::bit_cast<float>(
            static_cast<std::uint32_t>(packed_profile >> 32U));
        const auto curve_exponent = std::bit_cast<float>(
            static_cast<std::uint32_t>(packed_profile & 0xFFFFFFFFU));
        values.phone_frame = enabled && artwork_active ? 1.0F : 0.0F;
        if (values.phone_frame > 0.5F) {
            const auto& art = *uploaded_artwork;
            float x = art.screen_x, y = art.screen_y, w = art.screen_width, h = art.screen_height;
            for (int i = 0; i < artwork_rotation; ++i) {
                const float old_x = x, old_w = w;
                x = 1.0F - y - h; y = old_x; w = h; h = old_w;
            }
            values.frame_screen_rect[0] = x; values.frame_screen_rect[1] = y;
            values.frame_screen_rect[2] = w; values.frame_screen_rect[3] = h;
            values.frame_rotation = static_cast<float>(artwork_rotation);
            if (hide_artwork_sensor) {
                const auto& sensor = *artwork_sensor;
                // The detector bounds describe the visible sensor. Include
                // its faint edge texels and the linear filter's footprint so
                // the neighboring screen pixels cannot pick up the artwork.
                // Keep the replacement inside the screen aperture.
                const auto pad_x = 2.0F / art.width;
                const auto pad_y = 2.0F / art.height;
                values.hidden_sensor[0] = std::max(art.screen_x, sensor.left - pad_x);
                values.hidden_sensor[1] = std::max(art.screen_y, sensor.top - pad_y);
                values.hidden_sensor[2] = std::min(art.screen_x + art.screen_width, sensor.right + pad_x);
                values.hidden_sensor[3] = std::min(art.screen_y + art.screen_height, sensor.bottom + pad_y);
            }
        }
        ID3D11ShaderResourceView* artwork_views[] = {device_frame_view.Get(), device_mask_view.Get()};
        context->PSSetShaderResources(3, 2, artwork_views);
        const auto effective_radius = values.phone_frame > 0.5F && normalized_radius == 0.0F
            ? 0.1784F : normalized_radius;
        const auto short_edge = std::min(values.output_width, values.output_height);
        values.corner_radius = short_edge * effective_radius;
        values.corner_exponent = curve_exponent;
        values.corner_enabled = enabled && values.corner_radius > 0.0F ? 1.0F : 0.0F;
        values.rotation_quarter_turns = static_cast<float>(rotation);
        values.hdr_surface = hdr_surface_active() ? 1.0F : 0.0F;
        {
            std::scoped_lock lock(image_adjustments_mutex);
            values.brightness = image_adjustments.brightness;
            values.contrast = image_adjustments.contrast;
            values.saturation = image_adjustments.saturation;
            values.gamma = image_adjustments.gamma;
        }
        if (frame) {
            const auto conversion = media::detail::yuv_conversion_parameters(
                frame->pixel_format, frame->color.range, frame->color.matrix);
            values.y_offset = static_cast<float>(conversion.y_offset);
            values.y_scale = static_cast<float>(conversion.y_scale);
            values.chroma_offset = static_cast<float>(conversion.chroma_offset);
            values.chroma_scale = static_cast<float>(conversion.chroma_scale);
            values.red_cr = static_cast<float>(conversion.red_cr);
            values.green_cb = static_cast<float>(conversion.green_cb);
            values.green_cr = static_cast<float>(conversion.green_cr);
            values.blue_cb = static_cast<float>(conversion.blue_cb);
            if (frame->color.transfer == coremedia::TransferFunction::Pq)
                values.transfer_function = 1.0F;
            else if (frame->color.transfer == coremedia::TransferFunction::Hlg)
                values.transfer_function = 2.0F;
            if (frame->color.primaries == coremedia::ColorPrimaries::Bt2020)
                values.color_primaries = 1.0F;
            else if (frame->color.primaries == coremedia::ColorPrimaries::DisplayP3)
                values.color_primaries = 2.0F;
            const auto preference = unpack_output_diagnostics(
                diagnostic_output_snapshot.load(std::memory_order_acquire))
                .requested_preference;
            values.preserve_hdr = hdr_surface_active() && frame->color.is_hdr() &&
                preference != media::ColorOutputPreference::ForceSdrToneMap ? 1.0F : 0.0F;
            if (frame->color.hdr.max_mastering_luminance != 0)
                values.source_peak_nits = static_cast<float>(
                    frame->color.hdr.max_mastering_luminance);
            else if (frame->color.hdr.max_content_light_level != 0)
                values.source_peak_nits = static_cast<float>(
                    frame->color.hdr.max_content_light_level);
        }

        D3D11_MAPPED_SUBRESOURCE mapped{};
        check(context->Map(shape_constants.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped),
            "Map shape constant buffer");
        std::memcpy(mapped.pData, &values, sizeof(values));
        context->Unmap(shape_constants.Get(), 0);
        context->PSSetConstantBuffers(0, 1, shape_constants.GetAddressOf());
    }

    bool rounded_window_enabled() const noexcept {
        if (main_preview) return true;
        const auto packed_profile = corner_profile.load(std::memory_order_relaxed);
        const auto normalized_radius = std::bit_cast<float>(
            static_cast<std::uint32_t>(packed_profile >> 32U));
        return (normalized_radius > 0.0F || phone_frame.load(std::memory_order_relaxed)) && !IsZoomed(window) &&
            GetPropW(window, L"iPhoneMirrorFullScreen") == nullptr;
    }

    void draw_black_background(bool rounded) {
        D3D11_VIEWPORT viewport{};
        viewport.Width = static_cast<float>(target_width);
        viewport.Height = static_cast<float>(target_height);
        viewport.MinDepth = 0;
        viewport.MaxDepth = 1;
        context->RSSetViewports(1, &viewport);
        context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->VSSetShader(vertex_shader.Get(), nullptr, 0);
        context->PSSetShader(mask_pixel_shader.Get(), nullptr, 0);
        update_shape_constants(static_cast<float>(target_width), static_cast<float>(target_height), rounded);
        context->Draw(3, 0);
    }

    void present_black() {
        if (!target || !output_state.target_valid) return;
        constexpr float black[] = {0, 0, 0, 1};
        constexpr float transparent[] = {0, 0, 0, 0};
        context->OMSetRenderTargets(1, target.GetAddressOf(), nullptr);
        context->ClearRenderTargetView(target.Get(), composition_mode ? transparent : black);
        if (composition_mode && !main_preview)
            draw_black_background(rounded_window_enabled());
        check(swap_chain->Present(1, 0), "Present black frame");
    }

    bool resize_if_needed(std::chrono::steady_clock::time_point now) {
        RECT rect{};
        if (!GetClientRect(window, &rect)) return false;
        const auto width = static_cast<UINT>(std::max<LONG>(0, rect.right - rect.left));
        const auto height = static_cast<UINT>(std::max<LONG>(0, rect.bottom - rect.top));
        if (width == 0 || height == 0 || (width == target_width && height == target_height))
            return false;
        // Coalesce WM_SIZE bursts by sampling the newest client size at most
        // once per present interval. The final mismatch remains pending and
        // is applied on the next eligible render-thread iteration.
        if (now < next_resize_allowed) return false;
        next_resize_allowed = now + std::chrono::milliseconds(16);
        size_stable_at = now + std::chrono::milliseconds(180);
        context->OMSetRenderTargets(0, nullptr, nullptr);
        target.Reset();
        output_state.target_valid = false;
        const auto resize_result = swap_chain->ResizeBuffers(
            0, width, height, DXGI_FORMAT_UNKNOWN, 0);
        if (FAILED(resize_result)) {
            const auto target_result = try_recreate_target();
            output_state.target_valid = SUCCEEDED(target_result);
            logging::write(std::format(
                "d3d_preview resize_failed size={}x{} hr=0x{:08X} "
                "target_restore_hr=0x{:08X}",
                width, height, static_cast<unsigned>(resize_result),
                static_cast<unsigned>(target_result)));
            if (classify_output_failure(resize_result) == output::Failure::DeviceLost ||
                classify_output_failure(target_result) == output::Failure::DeviceLost) {
                output_state.last_failure = output::Failure::DeviceLost;
                output_state.applied_color_space = output::AppliedColorSpace::Invalid;
                output_state.color_space_monitor_generation = 0;
            }
            check(resize_result, "ResizeBuffers");
        }
        target_width = width;
        target_height = height;
        const auto target_result = try_recreate_target();
        output_state.target_valid = SUCCEEDED(target_result);
        if (classify_output_failure(target_result) == output::Failure::DeviceLost)
            output_state.last_failure = output::Failure::DeviceLost;
        check(target_result, "recreate resized swap-chain target");
        refresh_requested.store(true, std::memory_order_release);
        return true;
    }

    bool prepare_window_geometry(const media::DecodedFrame& frame) {
        if (!follows_frame_geometry || frame.width > 0xffff || frame.height > 0xffff) return true;
        const auto geometry = (frame.width << 16) | frame.height;
        if (geometry == notified_geometry && geometry == ready_geometry) return true;
        const auto packed = reinterpret_cast<HANDLE>(static_cast<UINT_PTR>(geometry));
        if (geometry != notified_geometry) {
            if (!SetPropW(window, PendingPreviewGeometry, packed) ||
                !PostMessageW(window, PreviewGeometryChanged, 0, 0)) return true;
            notified_geometry = geometry;
        }
        const auto applied = GetPropW(window, AppliedPreviewGeometry);
        if (applied != packed) return applied == nullptr;
        // SetWindowPos is complete. Resize the swap chain before the first
        // frame at the new aspect, even if the normal resize cooldown is active.
        next_resize_allowed = {};
        (void)resize_if_needed(std::chrono::steady_clock::now());
        ready_geometry = geometry;
        return true;
    }

    void release_shared_gpu_frame() noexcept {
        if (shared_gpu_acquired && shared_gpu_mutex) {
            if (context) context->Flush();
            // Shared frames can have several read-only consumers. Return the
            // consumer key after this renderer has submitted its sampling work.
            (void)shared_gpu_mutex->ReleaseSync(1);
        }
        shared_gpu_acquired = false;
        shared_gpu_mutex.Reset();
        shared_gpu_y_view.Reset();
        shared_gpu_uv_view.Reset();
        shared_gpu_texture.Reset();
        shared_gpu_frame.reset();
    }

    bool prepare_shared_gpu_frame(const media::DecodedFrame& frame) {
        const auto& gpu_frame = frame.gpu_frame;
        if (!gpu_frame || !gpu_frame->shared_handle || gpu_frame->width == 0 ||
            gpu_frame->height == 0) return false;
        if (shared_gpu_frame != gpu_frame) {
            release_shared_gpu_frame();
            ComPtr<ID3D11Device1> device1;
            check(device.As(&device1), "query D3D11 device 1");
            if (use_readback) return false;
            const auto opened = device1->OpenSharedResource1(
                static_cast<HANDLE>(gpu_frame->shared_handle), IID_PPV_ARGS(&shared_gpu_texture));
            if (FAILED(opened) && preferred_adapter) {
                // The decoder can live on another adapter. Read back once per
                // source picture on that device, then interpolate locally.
                use_readback = true;
                logging::write("d3d_preview cross_adapter_readback");
                return false;
            }
            check(opened, "open shared decoder texture");
            check(shared_gpu_texture.As(&shared_gpu_mutex),
                "query shared decoder keyed mutex");

            D3D11_SHADER_RESOURCE_VIEW_DESC y_description{};
            y_description.Format = gpu_frame->pixel_format == media::PixelFormat::P010
                ? DXGI_FORMAT_R16_UNORM : DXGI_FORMAT_R8_UNORM;
            y_description.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
            y_description.Texture2D.MipLevels = 1;
            check(device->CreateShaderResourceView(shared_gpu_texture.Get(),
                &y_description, &shared_gpu_y_view), "create shared decoder Y view");

            D3D11_SHADER_RESOURCE_VIEW_DESC uv_description{};
            uv_description.Format = gpu_frame->pixel_format == media::PixelFormat::P010
                ? DXGI_FORMAT_R16G16_UNORM : DXGI_FORMAT_R8G8_UNORM;
            uv_description.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
            uv_description.Texture2D.MipLevels = 1;
            check(device->CreateShaderResourceView(shared_gpu_texture.Get(),
                &uv_description, &shared_gpu_uv_view), "create shared decoder UV view");
            shared_gpu_frame = gpu_frame;

        }
        const auto wait_result = shared_gpu_mutex->AcquireSync(1, 1000);
        if (wait_result != WAIT_OBJECT_0)
            throw std::runtime_error(std::format(
                "acquire shared decoder texture failed: 0x{:08X}",
                static_cast<unsigned>(wait_result)));
        shared_gpu_acquired = true;
        return true;
    }

    void recreate_video_textures(const media::DecodedFrame& frame) {
        frame_width = frame.width;
        frame_height = frame.height;
        texture_pixel_format = frame.pixel_format;
        y_view.Reset();
        uv_view.Reset();
        y_texture.Reset();
        uv_texture.Reset();

        D3D11_TEXTURE2D_DESC description{};
        description.Width = frame.width;
        description.Height = frame.height;
        description.MipLevels = 1;
        description.ArraySize = 1;
        description.Format = frame.pixel_format == media::PixelFormat::P010
            ? DXGI_FORMAT_R16_UNORM : DXGI_FORMAT_R8_UNORM;
        description.SampleDesc.Count = 1;
        description.Usage = D3D11_USAGE_DYNAMIC;
        description.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        description.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        check(device->CreateTexture2D(&description, nullptr, &y_texture), "Create Y texture");
        check(device->CreateShaderResourceView(y_texture.Get(), nullptr, &y_view), "Create Y view");

        description.Width = (frame.width + 1U) / 2U;
        description.Height = (frame.height + 1U) / 2U;
        description.Format = frame.pixel_format == media::PixelFormat::P010
            ? DXGI_FORMAT_R16G16_UNORM : DXGI_FORMAT_R8G8_UNORM;
        check(device->CreateTexture2D(&description, nullptr, &uv_texture), "Create UV texture");
        check(device->CreateShaderResourceView(uv_texture.Get(), nullptr, &uv_view), "Create UV view");
        logging::write(std::format("d3d_preview textures={}x{} format={}",
            frame.width, frame.height, media::pixel_format_name(frame.pixel_format)));
    }

    std::pair<UINT, UINT> limited_render_size(const media::DecodedFrame& frame) const {
        double scale = 1.0;
        const auto packed = render_size_limit.load(std::memory_order_relaxed);
        const auto limit_width = static_cast<std::uint32_t>(packed >> 32U);
        const auto limit_height = static_cast<std::uint32_t>(packed & 0xFFFFFFFFU);
        if (limit_width != 0 && limit_height != 0) {
            // Presets are expressed in conventional landscape order (for
            // example 1920x1080), while an iPhone frame can rotate at runtime.
            // Compare long/short edges so the same cap follows orientation.
            const auto source_long = std::max(frame.width, frame.height);
            const auto source_short = std::min(frame.width, frame.height);
            const auto limit_long = std::max(limit_width, limit_height);
            const auto limit_short = std::min(limit_width, limit_height);
            scale = std::min(scale, std::min(
                static_cast<double>(limit_long) / source_long,
                static_cast<double>(limit_short) / source_short));
        }

        scale = std::clamp(scale, 1.0 / std::max(frame.width, frame.height), 1.0);
        const auto width = std::max<UINT>(1, static_cast<UINT>(
            std::lround(static_cast<double>(frame.width) * scale)));
        const auto height = std::max<UINT>(1, static_cast<UINT>(
            std::lround(static_cast<double>(frame.height) * scale)));
        return {width, height};
    }

    void ensure_render_texture(UINT width, UINT height) {
        if (render_texture && width == render_width && height == render_height) return;
        ID3D11ShaderResourceView* empty[] = {nullptr, nullptr};
        context->PSSetShaderResources(0, 2, empty);
        context->OMSetRenderTargets(0, nullptr, nullptr);
        render_view.Reset();
        render_target.Reset();
        render_texture.Reset();

        D3D11_TEXTURE2D_DESC description{};
        description.Width = width;
        description.Height = height;
        description.MipLevels = 1;
        description.ArraySize = 1;
        description.Format = dxgi_format(output_state.actual_format);
        description.SampleDesc.Count = 1;
        description.Usage = D3D11_USAGE_DEFAULT;
        description.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        check(device->CreateTexture2D(&description, nullptr, &render_texture),
            "Create limited render texture");
        check(device->CreateRenderTargetView(render_texture.Get(), nullptr, &render_target),
            "Create limited render target");
        check(device->CreateShaderResourceView(render_texture.Get(), nullptr, &render_view),
            "Create limited render view");
        render_width = width;
        render_height = height;
        const auto packed = render_size_limit.load(std::memory_order_relaxed);
        logging::write(std::format(
            "d3d_preview render_texture={}x{} limit={}x{} window={}x{}",
            render_width, render_height, static_cast<std::uint32_t>(packed >> 32U),
            static_cast<std::uint32_t>(packed & 0xFFFFFFFFU), target_width, target_height));
    }

    bool upload_cpu(const media::DecodedFrame& frame) {
        if (!y_texture || frame.width != frame_width || frame.height != frame_height ||
            frame.pixel_format != texture_pixel_format) {
            recreate_video_textures(frame);
        }
        const auto source_stride = static_cast<std::size_t>(std::abs(frame.stride));
        const auto component_bytes = frame.pixel_format == media::PixelFormat::P010 ? 2U : 1U;
        const auto y_row_bytes = static_cast<std::size_t>(frame.width) * component_bytes;
        const auto uv_components = static_cast<std::size_t>((frame.width + 1U) / 2U) * 2U;
        const auto uv_row_bytes = uv_components * component_bytes;
        const auto allocated_height = allocated_nv12_height(frame, source_stride);
        const auto y_bytes = source_stride * allocated_height;
        const auto required = y_bytes + source_stride * ((allocated_height + 1U) / 2U);
        if (source_stride < std::max(y_row_bytes, uv_row_bytes) ||
            frame.nv12.size() < required) {
            throw std::runtime_error("invalid NV12/P010 frame layout for D3D preview");
        }
        const auto padding = leading_padding_rows(frame);
        const auto* source_y_plane = frame.nv12.data();
        const auto* source_uv_plane = source_y_plane + y_bytes;

        D3D11_MAPPED_SUBRESOURCE mapped{};
        check(context->Map(y_texture.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map Y texture");
        for (std::uint32_t row{}; row < frame.height; ++row) {
            auto* destination = static_cast<std::uint8_t*>(mapped.pData) +
                static_cast<std::size_t>(row) * mapped.RowPitch;
            const auto source_row = row + padding;
            if (source_row < frame.height) {
                std::memcpy(destination, source_y_plane +
                    static_cast<std::size_t>(source_row) * source_stride, y_row_bytes);
            } else {
                if (frame.pixel_format == media::PixelFormat::P010) {
                    const auto black = frame.color.range == coremedia::ColorRange::Full
                        ? std::uint16_t{} : static_cast<std::uint16_t>(64U << 6U);
                    std::fill_n(static_cast<std::uint16_t*>(mapped.pData) +
                        static_cast<std::size_t>(row) * (mapped.RowPitch / 2U),
                        frame.width, black);
                } else {
                    std::memset(destination,
                        frame.color.range == coremedia::ColorRange::Full ? 0 : 16,
                        y_row_bytes);
                }
            }
        }
        context->Unmap(y_texture.Get(), 0);

        check(context->Map(uv_texture.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map UV texture");
        const auto uv_height = (frame.height + 1U) / 2U;
        for (std::uint32_t row{}; row < uv_height; ++row) {
            auto* destination = static_cast<std::uint8_t*>(mapped.pData) +
                static_cast<std::size_t>(row) * mapped.RowPitch;
            const auto source_row = row + padding / 2U;
            if (source_row < uv_height) {
                std::memcpy(destination, source_uv_plane +
                    static_cast<std::size_t>(source_row) * source_stride, uv_row_bytes);
            } else {
                if (frame.pixel_format == media::PixelFormat::P010) {
                    std::fill_n(static_cast<std::uint16_t*>(mapped.pData) +
                        static_cast<std::size_t>(row) * (mapped.RowPitch / 2U),
                        uv_components, static_cast<std::uint16_t>(512U << 6U));
                } else {
                    std::memset(destination, 128, uv_row_bytes);
                }
            }
        }
        context->Unmap(uv_texture.Get(), 0);
        return true;
    }

    bool upload(const media::DecodedFrame& frame) {
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
        if (test_hooks.before_upload && !test_hooks.before_upload()) return false;
#endif
        if (frame.gpu_frame) {
            try {
                if (prepare_shared_gpu_frame(frame)) {
                    frame_width = frame.width;
                    frame_height = frame.height;
                    texture_pixel_format = frame.pixel_format;
                    return true;
                }
            } catch (const std::exception& error) {
                logging::write(std::format(
                    "d3d_preview shared_frame_import_failed reason={}", error.what()));
            }
            if (frame.nv12.empty() && frame.gpu_frame) {
                auto materialized = frame;
                if (media::detail::materialize_gpu_frame(materialized))
                    return upload_cpu(materialized);
                return false;
            }
        }
        release_shared_gpu_frame();
        return upload_cpu(frame);
    }

    void release_unrequested_device_frame() {
        { std::scoped_lock lock(device_frame_mutex); if (requested_artwork) return; }
        if (!uploaded_artwork && !device_frame_view && !device_mask_view) return;
        ID3D11ShaderResourceView* empty[] = {nullptr, nullptr};
        context->PSSetShaderResources(3, 2, empty);
        device_frame_view.Reset();
        device_mask_view.Reset();
        uploaded_artwork.reset();
        artwork_active = false;
    }

    void prepare_device_frame() {
        std::shared_ptr<const DeviceFrameArtwork> artwork;
        { std::scoped_lock lock(device_frame_mutex); artwork = requested_artwork; }
        if (artwork == uploaded_artwork) return;
        device_frame_view.Reset(); device_mask_view.Reset();
        artwork_sensor = artwork ? detail::find_center_sensor(*artwork) : std::nullopt;
        if (artwork) {
            const auto upload_texture = [&](DXGI_FORMAT format, const std::uint8_t* bytes, UINT stride,
                ComPtr<ID3D11ShaderResourceView>& view) {
                D3D11_TEXTURE2D_DESC desc{};
                desc.Width = artwork->width; desc.Height = artwork->height;
                desc.MipLevels = 1; desc.ArraySize = 1; desc.Format = format;
                desc.SampleDesc.Count = 1; desc.Usage = D3D11_USAGE_IMMUTABLE;
                desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
                D3D11_SUBRESOURCE_DATA data{bytes, stride, 0};
                ComPtr<ID3D11Texture2D> texture;
                check(device->CreateTexture2D(&desc, &data, &texture), "Create device frame texture");
                check(device->CreateShaderResourceView(texture.Get(), nullptr, &view), "Create device frame view");
            };
            upload_texture(DXGI_FORMAT_B8G8R8A8_UNORM, artwork->premultiplied_bgra.data(), artwork->width * 4, device_frame_view);
            upload_texture(DXGI_FORMAT_R8_UNORM, artwork->screen_mask.data(), artwork->width, device_mask_view);
        }
        uploaded_artwork = std::move(artwork);
    }

    RenderResult render(const media::DecodedFrame& frame, unsigned fps, bool reuse,
        std::chrono::steady_clock::time_point sample_time, bool dlss_bypass = false) {
        if (target_width == 0 || target_height == 0) return RenderResult::Retry;
        if (!reuse) {
            const auto upload_start = std::chrono::steady_clock::now();
            const bool uploaded = upload(frame);
            const auto upload_elapsed = std::chrono::duration<double, std::milli>(
                std::chrono::steady_clock::now() - upload_start).count();
            {
                std::lock_guard lock(perf_mutex);
                ++perf_stats.upload_count;
                perf_stats.upload_ms += upload_elapsed;
            }
            if (!uploaded) return RenderResult::Retry;
        }

        const auto signature =
            (static_cast<std::uint64_t>(frame.pixel_format) << 32U) |
            (static_cast<std::uint64_t>(frame.color.primaries) << 24U) |
            (static_cast<std::uint64_t>(frame.color.transfer) << 16U) |
            (static_cast<std::uint64_t>(frame.color.matrix) << 8U) |
            static_cast<std::uint64_t>(frame.color.range);
        if (signature != color_signature.load(std::memory_order_relaxed)) {
            interpolation.clock = {};
            interpolation.dlss.previous_pts = 0;
            color_signature.store(signature, std::memory_order_relaxed);
            const auto preference = unpack_output_diagnostics(
                diagnostic_output_snapshot.load(std::memory_order_acquire))
                .requested_preference;
            logging::write(std::format(
                "d3d_preview color format={} primaries={} transfer={} matrix={} range={} "
                "source_hdr={} output={} policy={}",
                media::pixel_format_name(frame.pixel_format),
                media::color_primaries_name(frame.color.primaries),
                media::transfer_function_name(frame.color.transfer),
                media::matrix_coefficients_name(frame.color.matrix),
                media::color_range_name(frame.color.range),
                frame.color.is_hdr() ? "true" : "false",
                hdr_surface_active() && frame.color.is_hdr() &&
                    preference != media::ColorOutputPreference::ForceSdrToneMap
                    ? "hdr_scrgb" : "sdr_tonemap",
                static_cast<unsigned>(preference)));
        }

        const auto turns = ((rotation_quarter_turns.load(std::memory_order_relaxed) % 4) + 4) % 4;
        prepare_device_frame();
        // An unresolved square canvas has no phone-shaped aperture. Keep
        // its pixels square even before the UI receives the new dimensions.
        artwork_active = frame.width != frame.height && phone_frame.load(std::memory_order_relaxed) && uploaded_artwork &&
            !IsZoomed(window) && GetPropW(window, L"iPhoneMirrorFullScreen") == nullptr;
        const auto landscape = frame.width > frame.height;
        auto source_turns = landscape ? 1 : 0;
        hide_artwork_sensor = false;
        if (artwork_active) {
            std::optional<int> physical_turns;
            if (frame.device_orientation_turns && frame.width != frame.height &&
                (*frame.device_orientation_turns & 1U) == static_cast<unsigned>(landscape)) {
                physical_turns = static_cast<int>(*frame.device_orientation_turns % 4U);
                source_turns = *physical_turns;
            }
            if (landscape && artwork_sensor) {
                const auto observed = detail::landscape_sensor_turns(frame, *uploaded_artwork, *artwork_sensor);
                const auto previous_side = wireless_landscape_orientation.confirmed();
                const auto detected = frame.wireless_landscape_run != 0
                    ? wireless_landscape_orientation.observe(frame, *artwork_sensor, observed, physical_turns)
                    : observed;
                if (frame.wireless_landscape_run != 0 && detected && previous_side != detected)
                    logging::write(std::format("d3d_preview wireless_frame_side run={} turns={}",
                        frame.wireless_landscape_run, *detected));
                source_turns = detected.value_or(source_turns);
                // The video already contains the island on the observed side.
                // While a wireless flip is being confirmed, avoid adding a second one.
                hide_artwork_sensor = (observed && *observed != source_turns) || (!detected && !physical_turns);
            }
        }
        artwork_rotation = (turns + source_turns) % 4;
        const bool swaps_axes = (turns & 1) != 0;
        float source_aspect = swaps_axes
            ? static_cast<float>(frame.height) / frame.width
            : static_cast<float>(frame.width) / frame.height;
        if (artwork_active) source_aspect = (artwork_rotation & 1)
            ? static_cast<float>(uploaded_artwork->height) / uploaded_artwork->width
            : static_cast<float>(uploaded_artwork->width) / uploaded_artwork->height;
        const float target_aspect = static_cast<float>(target_width) / target_height;
        D3D11_VIEWPORT viewport{};
        if (target_aspect > source_aspect) {
            viewport.Height = static_cast<float>(target_height);
            viewport.Width = viewport.Height * source_aspect;
            viewport.TopLeftX = (static_cast<float>(target_width) - viewport.Width) * 0.5F;
        } else {
            viewport.Width = static_cast<float>(target_width);
            viewport.Height = viewport.Width / source_aspect;
            viewport.TopLeftY = (static_cast<float>(target_height) - viewport.Height) * 0.5F;
        }
        // The native window controller preserves the source aspect in integer
        // client pixels. That final integer rounding can leave the fitted
        // viewport less than one physical pixel short (for example 576x1253
        // for a 1206x2622 source), which appears as a thin black strip at the
        // bottom or side. Fill the complete client only for this sub-pixel
        // mismatch; genuine letterboxing remains unchanged.
        const float horizontal_gap = static_cast<float>(target_width) - viewport.Width;
        const float vertical_gap = static_cast<float>(target_height) - viewport.Height;
        const float aspect_error = std::abs(target_aspect - source_aspect) /
            std::max(source_aspect, 0.000001F);
        const float pixel_error_limit = 1.0F /
            static_cast<float>(std::max(target_width, target_height));
        if (horizontal_gap >= 0.0F && horizontal_gap < 1.0F &&
            vertical_gap >= 0.0F && vertical_gap < 1.0F &&
            (main_preview || aspect_error <= pixel_error_limit)) {
            viewport.TopLeftX = 0.0F;
            viewport.TopLeftY = 0.0F;
            viewport.Width = static_cast<float>(target_width);
            viewport.Height = static_cast<float>(target_height);
        }
        if (main_preview) {
            // Align the straight edges and the coverage mask to the same pixels.
            viewport.Width = std::max(1.0F, std::round(viewport.Width));
            viewport.Height = std::max(1.0F, std::round(viewport.Height));
            viewport.TopLeftX = std::floor((target_width - viewport.Width) * 0.5F);
            viewport.TopLeftY = std::floor((target_height - viewport.Height) * 0.5F);
        }
        viewport.MinDepth = 0;
        viewport.MaxDepth = 1;

        const auto packed_limit = render_size_limit.load(std::memory_order_relaxed);
        auto [limited_width, limited_height] = limited_render_size(frame);
        const bool cap_reduces_source = limited_width < frame.width || limited_height < frame.height;
        if (swaps_axes) std::swap(limited_width, limited_height);
        const bool use_limited_pass = packed_limit != 0 && cap_reduces_source &&
            (viewport.Width > static_cast<float>(limited_width) + 0.5F ||
             viewport.Height > static_cast<float>(limited_height) + 0.5F);
        const auto current_local_width = use_limited_pass
            ? limited_width
            : std::max<UINT>(1, static_cast<UINT>(std::lround(viewport.Width)));
        const auto current_local_height = use_limited_pass
            ? limited_height
            : std::max<UINT>(1, static_cast<UINT>(std::lround(viewport.Height)));
        if (current_local_width != local_render_width ||
            current_local_height != local_render_height ||
            use_limited_pass != using_limited_pass) {
            local_render_width = current_local_width;
            local_render_height = current_local_height;
            using_limited_pass = use_limited_pass;
            logging::write(std::format(
                "d3d_preview local_render={}x{} mode={} source={}x{} window={}x{} limit={}x{}",
                local_render_width, local_render_height,
                using_limited_pass ? "limited" : "direct",
                frame.width, frame.height, target_width, target_height,
                static_cast<std::uint32_t>(packed_limit >> 32U),
                static_cast<std::uint32_t>(packed_limit & 0xFFFFFFFFU)));
        }

        constexpr float black[] = {0, 0, 0, 1};
        constexpr float transparent[] = {0, 0, 0, 0};
        ID3D11ShaderResourceView* empty[] = {nullptr, nullptr, nullptr};
        const auto rounded = rounded_window_enabled();
        const auto draw_background = composition_mode && !artwork_active && !main_preview;
        const auto picture = main_preview ? &viewport : nullptr;
        const auto draw_nv12 = [&](const D3D11_VIEWPORT& draw_viewport,
                                   UINT output_width, UINT output_height,
                                   bool final_pass, int rotation) {
            context->RSSetViewports(1, &draw_viewport);
            context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            context->VSSetShader(vertex_shader.Get(), nullptr, 0);
            context->PSSetShader(pixel_shader.Get(), nullptr, 0);
            update_shape_constants(static_cast<float>(output_width), static_cast<float>(output_height),
                final_pass && rounded, rotation, &frame, final_pass ? picture : nullptr);
            ID3D11ShaderResourceView* nv12_views[] = {
                shared_gpu_frame ? shared_gpu_y_view.Get() : y_view.Get(),
                shared_gpu_frame ? shared_gpu_uv_view.Get() : uv_view.Get()};
            context->PSSetShaderResources(0, 2, nv12_views);
            context->PSSetSamplers(0, 1, sampler.GetAddressOf());
            context->Draw(3, 0);
            context->PSSetShaderResources(0, 3, empty);
        };

        float phase = 1;
        bool scaled_inference = false;
        // Keep DLSS in source space. A 90-degree turn changes the viewport,
        // not the generator, its optical-flow registration or its GPU fences.
        int input_turns = turns;
        int stream_turns = 0;
        ID3D11ShaderResourceView* stream_view{};
        const auto original_width = std::min(current_local_width, limited_width);
        const auto original_height = std::min(current_local_height, limited_height);
        auto multiplier = requested_mode == detail::Dlss ? interpolation.dlss.ratio :
            static_cast<UINT>((applied_interpolation >> 24) & 0xff);
        if (dlss_bypass) {
            if (dxgi_format(output_state.actual_format) != DXGI_FORMAT_B8G8R8A8_UNORM)
                return disable_interpolation(std::runtime_error("Frame generation requires SDR"));
            if (!detail::has_frame_runtime())
                return disable_interpolation(std::runtime_error("Frame generation components are not installed"));
            if (!nvidia_adapter)
                return disable_interpolation(std::runtime_error("DLSS-G requires an NVIDIA adapter"));
            if (!dlss_bypass_supported.has_value()) {
                try {
                    // A newly attached adapter may not have a cached SDK probe result.
                    DlssLifecycleGuard probe_guard;
                    probe_guard.arm();
                    dlss_bypass_supported =
                        (D3D11PreviewRenderer::adapter_capabilities(actual_adapter_key) & detail::SupportsDlss) != 0;
                } catch (const std::exception& error) {
                    return disable_interpolation(error);
                }
            }
            if (!*dlss_bypass_supported)
                return disable_interpolation(std::runtime_error("DLSS-G is not supported by this adapter"));
            fps = 0;
            multiplier = 1U;
            if (!reuse && !last_presented_frame.matches(last_frame)) {
                source_rate.push(frame.timestamp_100ns);
                interpolation.dlss.previous_pts = 0;
                interpolation.plan.active = false;
                interpolation.last_effective_ratio = 1U;
                interpolation.last_new_frame_at = std::chrono::steady_clock::now();
                interpolation.previous_content_ns = interpolation.current_content_ns;
                interpolation.current_content_ns = std::chrono::duration_cast<std::chrono::nanoseconds>(
                    frame.received_at.time_since_epoch()).count();
            }
        }
        const bool bypass_needs_stream = dlss_bypass && !stream_output.load().expired();
        if (fps) {
            try {
                // Match both DLSS endpoints and intermediates to the decoded source.
                // Keep the first orientation across rotations and viewport resizes.
                UINT w = frame.width, h = frame.height;
                if (requested_mode == detail::Dlss) {
                    const bool portrait = h > w;
                    const bool tall = interpolation.engine ? interpolation.height > interpolation.width :
                        (loading.valid() && loading_mode == detail::Dlss ?
                            loading_height > loading_width : portrait);
                    input_turns = portrait != tall ? 1 : 0;
                    if (input_turns) std::swap(w, h);
                } else {
                    const auto size = detail::inference_size(original_width, original_height,
                        requested_mode == detail::Fsr, multiplier, fps);
                    w = size.first;
                    h = size.second;
                    scaled_inference = w != original_width || h != original_height;
                }
                if (reuse && (interpolation.width != w || interpolation.height != h))
                    return RenderResult::Retry;
                if (!prepare_interpolation(w, h)) {
                    // Keep tracking real source frame cadence while DLSS loads asynchronously
                    // so loading latency does not look like a stall when the engine comes ready.
                    if (requested_mode == detail::Dlss && !reuse && !last_presented_frame.matches(last_frame)) {
                        source_rate.push(frame.timestamp_100ns);
                    }
                    fps = 0;
                }
                else if (scaled_inference) ensure_render_texture(original_width, original_height);
            } catch (const std::exception& error) {
                return disable_interpolation(error);
            }
        }
        if (!use_limited_pass && !fps && !bypass_needs_stream) {
            context->OMSetRenderTargets(1, target.GetAddressOf(), nullptr);
            context->ClearRenderTargetView(target.Get(), composition_mode ? transparent : black);
            if (draw_background) draw_black_background(rounded);
            draw_nv12(viewport, target_width, target_height, true, turns);
        } else {
            if (!reuse) {
                if (fps) {
                    if (scaled_inference) {
                        context->OMSetRenderTargets(1, render_target.GetAddressOf(), nullptr);
                        const D3D11_VIEWPORT original{0, 0, static_cast<float>(original_width),
                            static_cast<float>(original_height), 0, 1};
                        draw_nv12(original, original_width, original_height, false, turns);
                    }
                    interpolation.pair_started = sample_time;
                    std::swap(interpolation.current, interpolation.previous);
                    interpolation.previous_content_ns = interpolation.current_content_ns;
                    interpolation.current_content_ns = std::chrono::duration_cast<std::chrono::nanoseconds>(
                        frame.received_at.time_since_epoch()).count();
                    source_rate.push(frame.timestamp_100ns);
                    interpolation.clock.push(sample_time, frame.timestamp_100ns, fps);
                } else {
                    const UINT offscreen_w = use_limited_pass ? limited_width : (swaps_axes ? frame.height : frame.width);
                    const UINT offscreen_h = use_limited_pass ? limited_height : (swaps_axes ? frame.width : frame.height);
                    ensure_render_texture(offscreen_w, offscreen_h);
                }
                const auto w = fps ? interpolation.width : (use_limited_pass ? limited_width : (swaps_axes ? frame.height : frame.width));
                const auto h = fps ? interpolation.height : (use_limited_pass ? limited_height : (swaps_axes ? frame.width : frame.height));
                auto* offscreen = fps ? interpolation.current.target.Get() : render_target.Get();
                context->OMSetRenderTargets(1, &offscreen, nullptr);
                const D3D11_VIEWPORT intermediate{0, 0, static_cast<float>(w), static_cast<float>(h), 0, 1};
                draw_nv12(intermediate, w, h, false, fps ? input_turns : turns);
                context->OMSetRenderTargets(0, nullptr, nullptr);
            }
            if (fps) {
                phase = interpolation.clock.phase(sample_time, fps);
                if (requested_mode == detail::Dlss) {
                    auto& batch=interpolation.dlss;
                    if (!reuse) {
                        const auto prev_pts = batch.previous_pts;
                        const bool cut = batch.scene_cut(
                            frame.pixel_format == media::PixelFormat::Nv12 ? frame.nv12.data() : nullptr,
                            frame.nv12.size(), frame.width, frame.height, frame.stride);
                        if (cut) {
                            batch.previous_pts = 0;
                            interpolation.prev_native_display_at = {};
                        }
                        batch.begin(multiplier, frame.timestamp_100ns);
                        // After a legacy timeout prioritize the freshest native input
                        // once. Keep its timestamp as the next pair's anchor, without
                        // crediting an ungenerated batch as healthy.
                        if (std::exchange(interpolation.native_after_timeout, false))
                            batch.index = multiplier;
                        if (batch.index == multiplier) {
                            // Discontinuity / first frame after idle: clear cross-pair display anchor.
                            interpolation.prev_native_display_at = {};
                            interpolation.last_effective_ratio = 1U;
                        }
                        interpolation.reset_pair_feedback();
                        interpolation.last_new_frame_at = std::chrono::steady_clock::now();
                        if (dlss_latency_config.enabled && batch.index && batch.index < multiplier) {
                            const auto now = std::chrono::steady_clock::now();
                            const double est_ready = interpolation.engine
                                ? (interpolation.engine->is_async()
                                    ? interpolation.engine->estimated_first_ready_ms()
                                    : interpolation.engine->estimated_batch_ready_ms())
                                : 5.5;
                            interpolation.plan = detail::DlssLowLatencyScheduler::plan_pair(
                                now, frame.received_at, frame.present_after.load(),
                                interpolation.prev_native_display_at,
                                prev_pts, frame.timestamp_100ns,
                                source_rate.median_interval_ms(), source_rate.jitter_ms(),
                                est_ready, display_hz, multiplier,
                                interpolation.busy_rate_ema, dlss_latency_config,
                                &interpolation.latency_tracker, &interpolation.budget_recovery);
                            if (interpolation.plan.budget_trimmed) {
                                std::lock_guard lock(perf_mutex);
                                perf_stats.dropped_generated_budget += interpolation.plan.budget_trimmed;
                            }
                            if (interpolation.plan.skip_generation) {
                                if (interpolation.engine) interpolation.mode = interpolation.engine->mode();
                                interpolation.last_effective_ratio = 1U;
                                if (!interpolation.plan.explicit_budget) {
                                    // Full-ratio skip_generation is triggered solely by upstream burst backlog
                                    // before GPU inference starts; do not misattribute it as GPU overload.
                                    std::lock_guard lock(perf_mutex);
                                    perf_stats.dropped_generated_expired += (multiplier - 1U);
                                    interpolation.neutral_skip = true;
                                }
                                batch.index = multiplier;
                            } else {
                                batch.ratio = interpolation.plan.planned_ratio;
                                multiplier = batch.ratio;
                                interpolation.last_effective_ratio = batch.ratio;
                                const unsigned initial_idx =
                                    detail::DlssLowLatencyScheduler::select_initial_index(interpolation.plan, now);
                                if (initial_idx > 1U) {
                                    std::lock_guard lock(perf_mutex);
                                    perf_stats.dropped_generated_budget += std::min(initial_idx - 1U, batch.ratio - 1U);
                                }
                                batch.index = initial_idx;
                            }
                        } else if (dlss_latency_config.enabled) {
                            interpolation.plan = {};
                            interpolation.last_effective_ratio = 1U;
                        } else {
                            interpolation.last_effective_ratio = multiplier;
                        }
                    } else if (dlss_latency_config.enabled && interpolation.plan.active) {
                        multiplier = batch.ratio;
                    }
                    phase = batch.index && batch.index < multiplier ? float(batch.index)/multiplier : 1.f;
                } else if (multiplier == 2) {
                    // One midpoint, then the actual source. Timestamp jitter cannot
                    // create a second midpoint or change the SDK's history.
                    phase = !reuse && phase < 1 ? .5f : 1.f;
                }
                if (interpolation.force_original || (!reuse && interpolation.pending)) phase = 1;
                if (requested_mode == detail::Dlss || requested_mode == detail::Fsr) {
                    interpolation.engine->timestamp(frame.timestamp_100ns);
                }
            }
            if (phase > 0 && phase < 1) {
                release_shared_gpu_frame();
                try {
                    const auto start = std::chrono::steady_clock::now();
                    if (requested_mode == detail::Dlss) {
                        // Re-arm first-generation protection if an earlier guard was aborted while bypassed.
                        interpolation.dlss_lifecycle.arm();
                        interpolation.engine->generate_pair(interpolation.previous.texture.Get(),
                            interpolation.current.texture.Get(), interpolation.generated.texture.Get(),
                            multiplier,interpolation.dlss.index);
                    } else
                        interpolation.engine->run(interpolation.previous.texture.Get(), interpolation.current.texture.Get(),
                            interpolation.generated.texture.Get(), phase);
                    // Ignore startup and isolated spikes. Stop a severely
                    // overloaded provider before it starves the source preview.
                    const auto elapsed = std::chrono::steady_clock::now() - start;
                    const auto cost = std::chrono::duration<double, std::milli>(elapsed).count();
                    cadence.generation_ms += cost;
                    ++cadence.runs;
                    const auto budget = std::clamp(1000.0 * std::max(2U, multiplier) / fps, 12.0, 40.0);
                    if (requested_mode == detail::Dlss) {
                        // Use one unified GPU-cost criterion across 2x..6x so 2x neither blinds
                        // itself to real async GPU overload nor inherits a stale slow_frames flag.
                        const double effective_cost = interpolation.engine->is_async()
                            ? std::max(cost, interpolation.engine->estimated_batch_ready_ms()) : cost;
                        const double period_ms = interpolation.plan.active
                            ? interpolation.plan.source_period_ms
                            : (1000.0 * static_cast<double>(std::max(2U, multiplier)) / static_cast<double>(std::max(1U, fps)));
                        interpolation.gpu_slow |= (reuse ? cost : effective_cost) > 0.85 * period_ms;
                        // Only permanently disable DLSS at 2x if synchronous CPU/GPU stall severely
                        // starves the source preview for a sustained window (not a brief 17-25ms spike).
                        const double fatal_budget = std::max(budget * 2.0, 40.0);
                        if (multiplier == 2U && interpolation.mode && cost > fatal_budget) {
                            if (++interpolation.slow_frames >= 24) {
                                logging::write(std::format(
                                    "d3d_preview dlss_overloaded_disabled multiplier={} ceiling={} cost_ms={:.2f} budget_ms={:.2f}",
                                    multiplier, interpolation.dlss.ceiling, cost, fatal_budget));
                                const auto result = disable_interpolation(std::runtime_error("GPU inference too slow"));
                                active_interpolation_mode.store(detail::Overloaded);
                                return result;
                            }
                        } else {
                            interpolation.slow_frames = 0;
                        }
                    } else if (cost > budget && interpolation.mode) {
                        if (++interpolation.slow_frames >= 8) {
                            const auto result = disable_interpolation(std::runtime_error("GPU inference too slow"));
                            active_interpolation_mode.store(detail::Overloaded);
                            return result;
                        }
                    } else interpolation.slow_frames = 0;
                    interpolation.mode = interpolation.engine->mode();
                } catch (const std::exception& error) {
                    return disable_interpolation(error);
                }
            } else phase = 1;
            context->OMSetRenderTargets(1, target.GetAddressOf(), nullptr);
            context->ClearRenderTargetView(target.Get(), composition_mode ? transparent : black);
            if (draw_background) draw_black_background(rounded);
            context->RSSetViewports(1, &viewport);
            context->PSSetShader(copy_pixel_shader.Get(), nullptr, 0);
            // The full-resolution endpoint was already drawn with 'turns'.
            // Generated frames and unscaled endpoints use the canonical texture.
            const int draw_turns = fps && (phase < 1 || !scaled_inference)
                ? (turns + 4 - input_turns) % 4 : 0;
            update_shape_constants(static_cast<float>(target_width), static_cast<float>(target_height),
                rounded, draw_turns, nullptr, picture);
            auto* copy_view = !fps ? render_view.Get() : phase < 1
                ? interpolation.generated.view.Get()
                : scaled_inference ? render_view.Get() : interpolation.current.view.Get();
            if (fps && interpolation.mode == detail::Dlss) {
                stream_view = copy_view;
                stream_turns = stream_source_turns(input_turns);
            } else if (bypass_needs_stream) {
                stream_view = copy_view;
                stream_turns = stream_source_turns(turns);
            }
            const bool scaled_rife = scaled_inference &&
                (interpolation.mode == detail::RifeLite || interpolation.mode == detail::Rife);
            const bool correct_generated = fps && (requested_mode == detail::Dlss || scaled_rife)
                && phase > 0 && phase < 1;
            if (correct_generated) {
                ID3D11ShaderResourceView* refs[] = {
                    interpolation.previous.view.Get(), interpolation.current.view.Get()};
                context->PSSetShaderResources(5, 2, refs);
                if (scaled_rife) context->PSSetShaderResources(7, 1, render_view.GetAddressOf());
                context->PSSetShader(scaled_rife ? rife_shader.Get() : detail_shader.Get(), nullptr, 0);
            }
            context->PSSetShaderResources(2, 1, &copy_view);
            context->Draw(3, 0);
            if (correct_generated) {
                context->PSSetShaderResources(5, scaled_rife ? 3 : 2, empty);
                if (!interpolation.detail_logged) {
                    logging::write(std::format("d3d_preview {}=applied source={}x{} inference={}x{}",
                        scaled_rife ? "rife_static_detail" : "detail_C",
                        frame.width, frame.height, interpolation.width, interpolation.height));
                    interpolation.detail_logged = true;
                }
            }
            context->PSSetShaderResources(0, 3, empty);
        }
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
        if (fps && test_hooks.inspect_interpolation) test_hooks.inspect_interpolation(phase, target.Get());
#endif
        // The render loop applies the requested frame-rate cap. A nonblocking
        // flip presentation must not hold up the newest landscape frame when
        // DWM is late with a vblank; skip that presentation and keep capture
        // and decode independent of desktop composition.
        HRESULT present_result = S_OK;
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
        if (test_hooks.before_present) present_result = test_hooks.before_present();
#endif
        auto recording = present_result == S_OK ? record_before_present() : RecordingOffer{};
        const auto present_start = std::chrono::steady_clock::now();
        double present_retry_elapsed = 0.0;
        std::uint64_t present_busy_count = 0;
        if (present_result == S_OK) {
            present_result = swap_chain->Present(0, DXGI_PRESENT_DO_NOT_WAIT);
            // A busy flip queue often clears a fraction of a tick later. Keep
            // the same back buffer and never wait past the next output slot.
            if (present_result == DXGI_ERROR_WAS_STILL_DRAWING) {
                ++present_busy_count;
                const auto retry_start = std::chrono::steady_clock::now();
                release_shared_gpu_frame();
                // Retry the existing back buffer, not the 4K upload or SDK call.
                // Favor endpoints, even when inference has already consumed a slot.
                const auto now = std::chrono::steady_clock::now();
                auto deadline = now + std::chrono::milliseconds(phase < 1 ? 2 : 4);
                if (phase < 1 && requested_mode == detail::Dlss && dlss_latency_config.enabled &&
                    interpolation.plan.active && interpolation.plan.original_deadline > now + std::chrono::microseconds(400)) {
                    deadline = std::min(deadline, interpolation.plan.original_deadline);
                } else if (phase < 1 && !(requested_mode == detail::Dlss && dlss_latency_config.enabled)) {
                    deadline = std::min(sample_time + std::chrono::microseconds(1'000'000 / fps), deadline);
                }
                while (present_result == DXGI_ERROR_WAS_STILL_DRAWING) {
                    if (std::chrono::steady_clock::now() + std::chrono::microseconds(400) >= deadline) break;
                    sleep_preview(std::chrono::microseconds(400));
                    present_result = swap_chain->Present(0, DXGI_PRESENT_DO_NOT_WAIT);
                    if (present_result == DXGI_ERROR_WAS_STILL_DRAWING) ++present_busy_count;
                }
                present_retry_elapsed = std::chrono::duration<double, std::milli>(
                    std::chrono::steady_clock::now() - retry_start).count();
            }
        }
        if (present_result == S_OK && recording.output) {
            LARGE_INTEGER qpc{};
            QueryPerformanceCounter(&qpc);
            recording.commit(qpc.QuadPart, phase < 1);
        }
        const auto present_done = std::chrono::steady_clock::now();
        const auto present_elapsed = std::chrono::duration<double, std::milli>(present_done - present_start).count();
        {
            std::lock_guard lock(perf_mutex);
            ++perf_stats.present_calls;
            perf_stats.present_ms += present_elapsed;
            perf_stats.present_retry_ms += present_retry_elapsed;
            perf_stats.present_busy += present_busy_count;
            if (present_result == S_OK) ++perf_stats.present_ok;
            else if (present_result == DXGI_STATUS_OCCLUDED) ++perf_stats.present_occluded;
            else if (present_result != DXGI_ERROR_WAS_STILL_DRAWING) ++perf_stats.present_failed;
        }
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
        if (test_hooks.after_present) test_hooks.after_present(present_result);
#endif
        if (FAILED(present_result) && present_result != DXGI_ERROR_WAS_STILL_DRAWING)
            check(present_result, "Present");
        release_shared_gpu_frame();
        if (present_result != S_OK) {
            if (present_result == DXGI_ERROR_WAS_STILL_DRAWING)
                interpolation.busy_rate_ema = interpolation.busy_rate_ema * 0.95 + 0.05;
            // A nonblocking present can be rejected while DWM is still
            // composing (or while the child HWND is temporarily occluded).
            // The caller keeps the frame dirty without advancing the media
            // cursor, and backs off longer for an occluded window.
            if (fps && present_result == DXGI_ERROR_WAS_STILL_DRAWING) return RenderResult::Busy;
            return present_result == DXGI_STATUS_OCCLUDED
                ? RenderResult::Occluded : RenderResult::Retry;
        }
        interpolation.busy_rate_ema *= 0.95;
        if (!interpolation_failed)
            active_interpolation_mode.store(dlss_bypass ? detail::DlssBypassed : (fps ? interpolation.mode : 0U),
                std::memory_order_relaxed);
        if (stream_view)
            send_outputs(stream_view, phase < 1, stream_turns,
                stream_phase_time(interpolation.previous_content_ns, interpolation.current_content_ns, phase));
        else if (stream_reader.converted) stream_reader = {};
        if (requested_mode == detail::Dlss && fps && phase == 1 &&
            (interpolation.pending || interpolation.neutral_skip)) {
            settle_dlss_pair(present_done, multiplier, fps, false);
        }
        const unsigned presented_phase_index = requested_mode == detail::Dlss ? interpolation.dlss.index : 0U;
        const bool presented_generated = phase < 1;
        const unsigned effective_ratio = dlss_bypass ? 1U
            : (requested_mode == detail::Dlss && dlss_latency_config.enabled)
                ? (presented_generated ? interpolation.plan.planned_ratio : interpolation.last_effective_ratio)
                : (fps && multiplier ? multiplier : 1U);
        {
            std::lock_guard lock(perf_mutex);
            if (presented_generated) ++perf_stats.generated_presented;
            else ++perf_stats.original_presented;
            const unsigned r_idx = std::clamp(effective_ratio, 1U, 6U);
            ++perf_stats.ratio_frames[r_idx];
        }
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
        if (test_hooks.on_presented) {
            PresentedFrameRecord rec{};
            rec.generated = presented_generated;
            rec.pts = frame.timestamp_100ns;
            rec.present_time_ms = std::chrono::duration<double, std::milli>(
                present_done.time_since_epoch()).count();
            if (frame.received_at.time_since_epoch().count() != 0)
                rec.receive_to_present_ms = std::chrono::duration<double, std::milli>(
                    present_done - frame.received_at).count();
            rec.ratio = effective_ratio;
            rec.phase_index = presented_generated ? presented_phase_index : effective_ratio;
            test_hooks.on_presented(rec);
        }
#endif
        interpolation.pending = presented_generated;
        if (requested_mode == detail::Dlss) {
            if (presented_generated) interpolation.dlss_lifecycle.complete();
            if (dlss_latency_config.enabled && interpolation.plan.active) {
                if (presented_generated) interpolation.plan.last_presented_idx = presented_phase_index;
                else {
                    interpolation.prev_native_display_at = present_done;
                    interpolation.plan.active = false;
                    interpolation.reset_pair_feedback();
                }
            } else {
                if (!presented_generated) {
                    interpolation.prev_native_display_at = present_done;
                    interpolation.reset_pair_feedback();
                }
                if (interpolation.pending) ++interpolation.dlss.index;
            }
        }
        interpolation.force_original = false;
        sync_perf_telemetry();
        ++rendered_frames;
        presented_artwork_rotation.store(artwork_active ? artwork_rotation + (hide_artwork_sensor ? 4 : 0) : -1,
            std::memory_order_relaxed);
        if (rendered_frames == 1) first_presented_at = std::chrono::steady_clock::now();
        if (rendered_frames <= 3 || rendered_frames % 300 == 0) {
            // DXGI refresh counters describe the display clock, not how many
            // distinct video frames reached scanout. Keep them as raw evidence;
            // cadence reports successful submission FPS over a short window.
            DXGI_FRAME_STATISTICS frame_statistics{};
            const auto statistics_result = swap_chain->GetFrameStatistics(&frame_statistics);
            const auto elapsed = std::chrono::duration<double>(
                std::chrono::steady_clock::now() - first_presented_at).count();
            const auto present_fps = elapsed > 0.0
                ? static_cast<double>(rendered_frames - 1U) / elapsed
                : 0.0;
            logging::write(std::format(
                "d3d_preview render={} timestamp={} submit_fps_mean={:.2f} "
                "fps_cap={} render={}x{} stats_hr=0x{:08X} dxgi_present_count={} dxgi_refresh_count={}",
                rendered_frames, frame.timestamp_100ns, present_fps,
                fps ? fps : max_fps.load(std::memory_order_relaxed),
                local_render_width, local_render_height,
                static_cast<unsigned>(statistics_result), frame_statistics.PresentCount,
                frame_statistics.SyncRefreshCount));
        }
        return RenderResult::Presented;
    }

    void run(std::stop_token token) noexcept {
        // A worker otherwise inherits the process default, which can differ
        // from its HWND's owning thread. DXGI buffers use physical pixels.
        if (main_preview)
            (void)SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(window));
        logging::write(std::format("d3d_preview wait_mode={}",
            preview_wait.high_resolution() ? "high_resolution_timer" : "Sleep_fallback"));
        while (!token.stop_requested()) {
            try {
                const auto iteration_started = std::chrono::steady_clock::now();
                if (perf_reset_requested.exchange(false, std::memory_order_acq_rel)) {
                    if (interpolation.engine) interpolation.engine->reset_telemetry();
                    interpolation.budget_recovery.probe_count = 0;
                    std::lock_guard lock(perf_mutex);
                    perf_stats = {};
                }
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
                if (interpolation.engine) {
                    std::lock_guard lock(test_spike_mutex);
                    if (pending_test_spike_armed) {
                        interpolation.engine->inject_first_ready_spike_for_test(
                            pending_test_spike_sample, pending_test_spike_ms);
                        pending_test_spike_armed = false;
                    }
                }
#endif
                if (recorder.converted && recorder.owner.expired()) recorder = {};
                if (stream_reader.converted && stream_reader.owner.expired()) stream_reader = {};
                drain_recording();
                report_cadence(iteration_started);
                sample_rate(iteration_started);
                if (!IsWindow(window)) break;
                const auto request = interpolation_request.load(std::memory_order_acquire);
                const bool interpolation_requested = (request != 0ULL);
                const auto custom_fps = static_cast<UINT>(request & 0xffff);
                const auto requested_mult = static_cast<UINT>((request >> 24) & 0xff);
                auto multiplier = requested_mult;
                const bool dlss = interpolation_requested && ((request >> 16) & 0xff) == detail::Dlss;
                const bool needs_queue = dlss && (dlss_latency_config.enabled || requested_mult != 2);
                if (applied_interpolation != request) {
                    auto adapter = interpolation_requested ? static_cast<UINT>(request >> 32) : 0U;
                    const auto mode = static_cast<UINT>((request >> 16) & 0xff);
                    if (interpolation_requested && !adapter) adapter = automatic_adapter(mode);
                    const auto previous = preferred_adapter;
                    const bool reset = !interpolation_requested || previous != adapter || mode != requested_mode;
                    if (dlss && !reset) interpolation.dlss = {};
                    requested_mode = mode;
                    applied_interpolation = request;
                    reset_rate();
                    if (reset) source_rate = {};
                    if (reset || interpolation_failed) {
                        active_interpolation_mode.store(0, std::memory_order_relaxed);
                        interpolation = {};
                    }
                    interpolation_failed = false;
                    next_hz_probe = {};
                    refresh_requested.store(true, std::memory_order_release);
                    // Reserve a second queued present only for multi-frame bursts.
                    if (previous != adapter || multi_frame_queue != needs_queue) {
                        multi_frame_queue = needs_queue;
                        preferred_adapter = adapter;
                        rebuild_device_resources();
                    }
                }
                if (dlss) {
                    update_display_rate(iteration_started, false);
                    auto& batch = interpolation.dlss;
                    const auto maximum = interpolation.engine ? interpolation.engine->max_multiplier() : 2U;
                    if (!interpolation.pending) {
                        batch.update_ratio(requested_mult, display_hz_exact, display_refresh_valid,
                            source_rate.stable_fps(), source_rate.stable(), source_rate.generation(),
                            maximum);
                        // The explicit 90 FPS stream consumes actual generated preview frames.
                        // Keep the previous 2x minimum while that subscription is active,
                        // independently of a low-refresh local display.
                        batch.require_stream_generation(!stream_output.load().expired());
                    }
                    multiplier = batch.ratio;
                }
                const bool dlss_bypass = dlss && requested_mult == 0 && multiplier == 1U && !interpolation_failed;
                if (dlss_bypass && interpolation.dlss_lifecycle.armed) {
                    // Entering bypass before first generated output must not leave a dangling
                    // first-generation crash marker across an active bypass session.
                    interpolation.dlss_lifecycle.abort();
                }
                if (loading.valid() &&
                    loading.wait_for(std::chrono::seconds(0)) == std::future_status::ready &&
                    (!request || interpolation_failed || dlss_bypass || loading_discarded ||
                     loading_mode != requested_mode || loading_device.Get() != device.Get() || !last_frame)) {
                    try { (void)loading.get(); } catch (...) {}
                    loading = {};
                    loading_discarded = false;
                    loading_dlss_lifecycle.abort();
                    loading_device.Reset();
                }
                const auto requested_interpolation = !interpolation_requested ? 0U
                    : dlss_bypass ? 0U
                    : (multiplier ? source_rate.target(multiplier) : custom_fps);
                if (output_state.last_failure == output::Failure::DeviceLost ||
                    !device || !context || !swap_chain) {
                    rebuild_device_resources();
                }
                // Release disabled artwork even if capture has cleared its last
                // image or the surface cannot currently present a video frame.
                release_unrequested_device_frame();
                // Coalesce interactive WM_SIZE bursts independently of media
                // FPS. A resize iteration bypasses the media deadline below
                // and immediately presents the newest retained frame.
                // Commit independently of frame arrival/FPS: paused and empty
                // previews must respond to the opacity slider too. Rebuilds
                // restore the atomic preference in initialize().
                const auto requested_opacity = opacity.load(std::memory_order_relaxed);
                if (composition_effect && requested_opacity != applied_opacity) {
                    check(composition_effect->SetOpacity(requested_opacity),
                        "IDCompositionEffectGroup SetOpacity");
                    check(composition_device->Commit(), "Commit preview opacity");
                    applied_opacity = requested_opacity;
                }
                const bool target_resized = resize_if_needed(
                    std::chrono::steady_clock::now());
                if (clear_requested.exchange(false, std::memory_order_acq_rel)) {
                    presented_artwork_rotation.store(-1, std::memory_order_relaxed);
                    wireless_landscape_orientation = {};
                    last_frame.reset();
                    source_rate = {};
                    last_presented_frame.clear();
                    reset_rate();
                    if (loading.valid()) {
                        if (loading.wait_for(std::chrono::seconds(0)) == std::future_status::ready) {
                            try { (void)loading.get(); } catch (...) {}
                            loading = {};
                            loading_discarded = false;
                            loading_dlss_lifecycle.abort();
                            loading_device.Reset();
                        } else {
                            loading_discarded = true;
                        }
                    }
                    interpolation = {};
                    publish_diagnostic_field(diagnostic_output_snapshot,
                        DiagnosticSourceHdrMask, 0);
                    refresh_requested.store(false, std::memory_order_release);
                    present_black();
                    logging::write("d3d_preview cleared");
                    continue;
                }
                const auto fps = interpolation_failed ? 0U : requested_interpolation;
                interpolation_target.store(dlss_bypass ? source_rate.measured_target(1)
                    : (fps && multiplier ? source_rate.measured_target(multiplier) : fps),
                    std::memory_order_relaxed);
                // In DLSS auto bypass, present original frames directly on source cadence
                // without re-applying an inactive local max_fps cap.
                const auto requested_fps = dlss_bypass ? 0U : (fps ? fps : max_fps.load(std::memory_order_relaxed));
                const auto effective_fps = std::max(requested_fps, 1U);
                const auto interval = std::chrono::duration_cast<std::chrono::steady_clock::duration>(
                    std::chrono::duration<double>(1.0 / effective_fps));
                const bool allow_source_burst = !fps && effective_fps >= 50;
                cadence.prepare_ms += std::chrono::duration<double, std::milli>(
                    std::chrono::steady_clock::now() - iteration_started).count();
                if (requested_fps != 0) {
                    const auto now = std::chrono::steady_clock::now();
                    if (scheduled_fps != effective_fps ||
                        next_present_due.time_since_epoch().count() == 0) {
                        scheduled_fps = effective_fps;
                        // Preserve an active low-latency pair deadline when budget pre-trimming
                        // adjusted the batch ratio for the current frame pair.
                        if (!(dlss && dlss_latency_config.enabled && interpolation.pending && interpolation.plan.active)) {
                            next_present_due = now;
                            // Allow the same brief burst at startup and after
                            // idle. The first upload can span several slots.
                            if (allow_source_burst) next_present_due -= 3 * interval;
                        }
                    }
                    // Poll shortly before the target deadline. Present is
                    // nonblocking; deadlines follow the ideal cadence rather
                    // than accumulating the last wakeup/presentation delay.
                    if (fps && (!multiplier || interpolation.pending) && !target_resized && now < next_present_due &&
                        !refresh_requested.load(std::memory_order_acquire)) {
                        if (dlss && dlss_latency_config.enabled && interpolation.pending &&
                            interpolation.plan.active && provider && last_frame) {
                            // Sync estimated G1 completion to real GPU fence completion when it finishes early.
                            if (interpolation.engine && interpolation.engine->is_async() &&
                                interpolation.plan.last_presented_idx == 1 &&
                                interpolation.engine->is_frame_ready(1) &&
                                now < interpolation.plan.g1_gpu_ready) {
                                interpolation.plan.g1_gpu_ready = now;
                            }
                            // Actively check whether a newer real native frame has arrived while
                            // waiting to present remaining intermediate subframes.
                            auto newest = provider();
                            if (newest && !interpolation.cached.matches(newest) &&
                                newest->timestamp_100ns > last_frame->timestamp_100ns) {
                                const unsigned remaining_gen =
                                    (!interpolation.force_original &&
                                     interpolation.plan.last_presented_idx + 1U < interpolation.plan.planned_ratio)
                                        ? (interpolation.plan.planned_ratio - 1U - interpolation.plan.last_presented_idx)
                                        : 0U;
                                if (remaining_gen) {
                                    skip_remaining_dlss(now, true);
                                    std::lock_guard lock(perf_mutex);
                                    perf_stats.dropped_generated_new_frame += remaining_gen;
                                }
                                const double new_burst_ms = frame_burst_age_ms(*newest, now);
                                if (new_burst_ms >= interpolation.plan.source_period_ms * 0.5) {
                                    // Severe backlog: preserve any concurrent real overload feedback,
                                    // then abandon stale pair and jump straight to newest frame.
                                    abandon_dlss_pair(now, multiplier, fps, true);
                                    next_present_due = now;
                                } else {
                                    // Promptly present current native endpoint B, then start (B, C).
                                    interpolation.force_original = true;
                                    interpolation.dlss.index = interpolation.plan.planned_ratio;
                                    next_present_due = now;
                                }
                                continue;
                            }
                            ++cadence.cap_waits;
                            sleep_preview(std::min(std::chrono::ceil<std::chrono::microseconds>(next_present_due - now),
                                std::chrono::microseconds(1500)));
                            continue;
                        }
                        ++cadence.cap_waits;
                        sleep_preview(std::min(std::chrono::ceil<std::chrono::microseconds>(next_present_due - now),
                            std::chrono::microseconds(8000)));
                        continue;
                    }
                    if (!fps && !target_resized &&
                        now + std::chrono::milliseconds(4) < next_present_due) {
                        ++cadence.cap_waits;
                        // One timer wake is enough to reach the polling window.
                        // Still service resize, clear and settings within 8 ms.
                        const auto remaining = next_present_due - now - std::chrono::milliseconds(4);
                        sleep_preview(std::min(std::chrono::ceil<std::chrono::milliseconds>(remaining),
                            std::chrono::milliseconds(8)));
                        continue;
                    }
                } else {
                    scheduled_fps = 0;
                    next_present_due = {};
                }
                const bool force_refresh = refresh_requested.exchange(false,
                    std::memory_order_acq_rel);
                const auto provider_started = std::chrono::steady_clock::now();
                // A new decode can arrive before the endpoint of a generated pair.
                // Finish that pair from the cached texture. Never queue older pairs.
                bool finish_pair = false;
                if (dlss && dlss_latency_config.enabled && fps && interpolation.pending &&
                    !force_refresh && !target_resized && interpolation.cached.matches(last_frame) &&
                    interpolation.plan.active) {
                    const auto now_probe = std::chrono::steady_clock::now();
                    auto newest = provider ? provider() : nullptr;
                    const bool has_newer = newest && !interpolation.cached.matches(newest) &&
                        last_frame && newest->timestamp_100ns > last_frame->timestamp_100ns;
                    if (has_newer) {
                        const unsigned remaining_gen =
                            (!interpolation.force_original &&
                             interpolation.plan.last_presented_idx + 1U < interpolation.plan.planned_ratio)
                                ? (interpolation.plan.planned_ratio - 1U - interpolation.plan.last_presented_idx)
                                : 0U;
                        if (remaining_gen) {
                            skip_remaining_dlss(now_probe, true);
                            std::lock_guard lock(perf_mutex);
                            perf_stats.dropped_generated_new_frame += remaining_gen;
                        }
                        const double new_burst_ms = frame_burst_age_ms(*newest, now_probe);
                        if (new_burst_ms >= interpolation.plan.source_period_ms * 0.5) {
                            abandon_dlss_pair(now_probe, multiplier, fps, true);
                            next_present_due = now_probe;
                            continue;
                        } else {
                            interpolation.force_original = true;
                            interpolation.dlss.index = interpolation.plan.planned_ratio;
                            finish_pair = true;
                        }
                    } else {
                        // Non-blocking fence readiness check (Item 06): if the next scheduled
                        // generated subframe is not yet finished on GPU and we still have margin
                        // before original_deadline, yield briefly via timer instead of stalling D3D11.
                        if (!interpolation.force_original &&
                            interpolation.dlss.index < interpolation.plan.planned_ratio &&
                            interpolation.engine && interpolation.engine->is_async() &&
                            !interpolation.engine->is_frame_ready(interpolation.dlss.index) &&
                            now_probe + std::chrono::microseconds(450) < interpolation.plan.original_deadline) {
                            ++cadence.cap_waits;
                            sleep_preview(std::chrono::microseconds(400));
                            continue;
                        }
                        // Also check absolute deadline expiry so stale intermediates never hold up B.
                        if (!interpolation.force_original && now_probe >= interpolation.plan.original_deadline) {
                            const unsigned remaining_gen =
                                interpolation.plan.last_presented_idx + 1U < interpolation.plan.planned_ratio
                                    ? (interpolation.plan.planned_ratio - 1U - interpolation.plan.last_presented_idx)
                                    : 0U;
                            if (remaining_gen) {
                                skip_remaining_dlss(now_probe, false);
                                std::lock_guard lock(perf_mutex);
                                perf_stats.dropped_generated_expired += remaining_gen;
                            }
                            interpolation.force_original = true;
                            interpolation.dlss.index = interpolation.plan.planned_ratio;
                        }
                        finish_pair = true;
                    }
                } else {
                    finish_pair = fps && interpolation.pending && !force_refresh && !target_resized &&
                        (dlss || multiplier == 2 || interpolation.force_original) && interpolation.cached.matches(last_frame) &&
                        iteration_started - interpolation.pair_started < std::chrono::duration<double>((dlss ? multiplier : 2.0) / fps);
                    if (!finish_pair && dlss && fps && interpolation.pending &&
                        !force_refresh && !target_resized && interpolation.cached.matches(last_frame)) {
                        // Re-enter at the batch boundary to apply any new ceiling.
                        // Legacy rendering must not restart at G1 on every timeout.
                        abandon_dlss_pair(iteration_started, multiplier, fps, false);
                        interpolation.native_after_timeout = !dlss_latency_config.enabled;
                        next_present_due = iteration_started;
                        continue;
                    }
                }
                auto frame = finish_pair ? last_frame : (provider ? provider() : nullptr);
                // WASAPI can resume with a larger hold while the history is
                // still populated. Keep this preview's current picture until
                // the audio clock catches up. Receipt time is monotonic across
                // source PTS resets, and clear_requested releases last_frame.
                if (!finish_pair && frame && last_frame &&
                    frame->present_after.load() != std::chrono::steady_clock::time_point{} &&
                    frame->received_at < last_frame->received_at) {
                    frame = last_frame;
                }
                cadence.provider_ms += std::chrono::duration<double, std::milli>(
                    std::chrono::steady_clock::now() - provider_started).count();
                if (!frame && force_refresh) frame = last_frame;
                if (!frame) {
                    if (target_resized) present_black();
                    if (force_refresh) refresh_requested.store(true, std::memory_order_release);
                    ++cadence.empty_waits;
                    sleep_preview(std::chrono::milliseconds(1));
                    continue;
                }
                if (!prepare_window_geometry(*frame)) {
                    // Keep the old image until the independent window has
                    // applied the new dimensions. Do not block the UI thread.
                    if (force_refresh) refresh_requested.store(true, std::memory_order_release);
                    sleep_preview(std::chrono::milliseconds(1));
                    continue;
                }
                // Retain a complete candidate before attempting any GPU work.
                // Even the first presentation can fail after the provider has
                // handed off its last frame from a now-static AirPlay screen.
                if (fps && (force_refresh || target_resized || !last_frame ||
                    last_frame->width != frame->width || last_frame->height != frame->height)) {
                    interpolation.clock = {};
                    interpolation.dlss.previous_pts = 0;
                    interpolation.dlss.index = 0;
                    interpolation.plan.active = false;
                    interpolation.cached.clear();
                    interpolation.pending = interpolation.force_original = false;
                    interpolation.reset_pair_feedback();
                }
                last_frame = frame;
                const auto output_started = std::chrono::steady_clock::now();
                const bool output_mode_changed = update_output_mode(*frame);
                cadence.output_ms += std::chrono::duration<double, std::milli>(
                    std::chrono::steady_clock::now() - output_started).count();
                if (!output_state.target_valid || !target) {
                    refresh_requested.store(true, std::memory_order_release);
                    sleep_preview(std::chrono::milliseconds(1));
                    continue;
                }
                const bool reuse = fps && interpolation.cached.matches(frame);
                const bool duplicate = !force_refresh && !target_resized && !output_mode_changed &&
                    last_presented_frame.matches(frame) && !(fps && interpolation.pending);
                bool repaint = false;
                if (duplicate) {
                    if (const auto output = record_output.load().lock())
                        repaint = output->needs_refresh(iteration_started);
                    if (repaint && fps) interpolation.force_original = true;
                }
                if (duplicate && !repaint) {
                    ++cadence.duplicate_waits;
                    if (dlss && dlss_latency_config.enabled &&
                        interpolation.last_new_frame_at.time_since_epoch().count() != 0) {
                        const auto now_w = std::chrono::steady_clock::now();
                        const double period_ms = source_rate.median_interval_ms();
                        const double since_last_ms = detail::DlssLowLatencyScheduler::to_ms(
                            now_w - interpolation.last_new_frame_at);
                        if (since_last_ms > period_ms * 2.5) {
                            // Static screen: back off slightly to save CPU.
                            sleep_preview(std::chrono::microseconds(2000));
                        } else if (since_last_ms + 1.8 < period_ms) {
                            const auto until_window = static_cast<std::int64_t>((period_ms - since_last_ms - 1.2) * 1000.0);
                            sleep_preview(std::chrono::microseconds(std::clamp<std::int64_t>(until_window, 400, 1200)));
                        } else {
                            // Inside expected arrival window: fine-grained wakeup to cut receipt-to-pickup lag.
                            sleep_preview(std::chrono::microseconds(400));
                        }
                    } else {
                        sleep_preview(std::chrono::milliseconds(1));
                    }
                    continue;
                }
                const auto render_started = std::chrono::steady_clock::now();
                // Anchor fixed ratios to new pictures rather than polling the
                // source only after waiting a whole extra presentation interval.
                if (fps && multiplier && !reuse) next_present_due = render_started;
                const auto sample_time = fps && next_present_due < render_started &&
                    render_started - next_present_due < std::chrono::duration<double>(1.0 / fps)
                    ? next_present_due : render_started;
                const auto render_result = render(*frame, fps, reuse, sample_time, dlss_bypass);
                const auto render_ms = std::chrono::duration<double, std::milli>(
                    std::chrono::steady_clock::now() - render_started).count();
                cadence.render_ms += render_ms;
                if (render_result != RenderResult::Presented && render_result != RenderResult::Busy) {
                    ++cadence.retries;
                    release_shared_gpu_frame();
                    // Rearm every failed redraw, including upload failures of
                    // a frame whose timestamp was presented before a resize.
                    refresh_requested.store(true, std::memory_order_release);
                    sleep_preview(std::chrono::milliseconds(
                        render_result == RenderResult::Occluded ? 100 : 1));
                    continue;
                }
                if (fps && interpolation.engine) interpolation.cached.set(frame);
                if (render_result == RenderResult::Busy) {
                    // A rejected midpoint must not consume an entire slot. Retry
                    // the cached endpoint promptly without running the SDK again.
                    ++cadence.retries;
                    interpolation.pending = true;
                    interpolation.force_original = true;
                    interpolation.busy_skip = true;
                    if (dlss && dlss_latency_config.enabled && interpolation.plan.active) {
                        const unsigned remaining_gen =
                            interpolation.plan.last_presented_idx + 1U < interpolation.plan.planned_ratio
                                ? (interpolation.plan.planned_ratio - 1U - interpolation.plan.last_presented_idx)
                                : 0U;
                        if (remaining_gen) {
                            interpolation.plan.last_presented_idx = interpolation.plan.planned_ratio - 1U;
                            std::lock_guard lock(perf_mutex);
                            perf_stats.dropped_generated_busy += remaining_gen;
                        }
                        interpolation.dlss.index = interpolation.plan.planned_ratio;
                    }
                    next_present_due = std::chrono::steady_clock::now() + std::chrono::microseconds(600);
                    continue;
                } else {
                    if (rate_start == std::chrono::steady_clock::time_point{})
                        rate_start = std::chrono::steady_clock::now();
                    else
                        ++rate_frames;
                    ++cadence.presented;
                    if (interpolation.pending) ++cadence.generated;
                    else if (frame->received_at.time_since_epoch().count()) {
                        ++cadence.timed_originals;
                        cadence.original_age_ms += std::chrono::duration<double, std::milli>(
                            std::chrono::steady_clock::now() - frame->received_at).count();
                    }
                    last_presented_frame.set(frame);
                }
                if (requested_fps != 0) {
                    if (dlss && dlss_latency_config.enabled) {
                        const auto now = std::chrono::steady_clock::now();
                        if (interpolation.pending && interpolation.plan.active) {
                            bool has_newer = false;
                            std::chrono::steady_clock::time_point newer_recv{};
                            if (provider && last_frame) {
                                auto newest = provider();
                                if (newest && !interpolation.cached.matches(newest) &&
                                    newest->timestamp_100ns > last_frame->timestamp_100ns) {
                                    has_newer = true;
                                    newer_recv = newest->received_at;
                                }
                            }
                            const bool is_async = interpolation.engine && interpolation.engine->is_async();
                            // If G1 has already completed on GPU earlier than estimated, pull g1_gpu_ready to now.
                            if (is_async && interpolation.plan.last_presented_idx == 1 &&
                                interpolation.engine->is_frame_ready(1) &&
                                now < interpolation.plan.g1_gpu_ready) {
                                interpolation.plan.g1_gpu_ready = now;
                            }
                            const auto step = detail::DlssLowLatencyScheduler::select_next(
                                interpolation.plan, now, is_async, has_newer, newer_recv);
                            if (step.skipped_generated) {
                                if (step.next_index >= interpolation.plan.planned_ratio)
                                    interpolation.plan.last_presented_idx = interpolation.plan.planned_ratio - 1U;
                                std::lock_guard lock(perf_mutex);
                                if (step.preempted_by_new_frame) {
                                    perf_stats.dropped_generated_new_frame += step.skipped_generated;
                                } else if (step.expired || !interpolation.plan.explicit_budget) {
                                    perf_stats.dropped_generated_expired += step.skipped_generated;
                                } else {
                                    perf_stats.dropped_generated_budget += step.skipped_generated;
                                }
                            }
                            if (step.skipped_generated) {
                                interpolation.preempted_by_new_frame |= step.preempted_by_new_frame;
                                if (!interpolation.plan.explicit_budget && step.local_expired)
                                    interpolation.deadline_skip = true;
                                else
                                    interpolation.neutral_skip = true;
                            }
                            if (step.next_index >= interpolation.plan.planned_ratio) {
                                interpolation.force_original = true;
                                interpolation.dlss.index = interpolation.plan.planned_ratio;
                            } else {
                                interpolation.dlss.index = step.next_index;
                            }
                            next_present_due = step.due;
                        } else {
                            // Native endpoint just presented: immediately allow picking up next native frame.
                            next_present_due = now;
                        }
                    } else {
                        // A slow upload may already have consumed the next frame's
                        // interval. Let the next iteration fetch fresh video then.
                        // A late USB keyframe can be followed by pictures only
                        // a few ms apart. Bound the credit to three intervals
                        // even after a long idle period.
                        if (allow_source_burst)
                            next_present_due = std::max(next_present_due, render_started - 4 * interval);
                        else if (render_started >= next_present_due + interval)
                            next_present_due = render_started;
                        next_present_due += interval;
                        if (dlss && interpolation.pending && multiplier>2) {
                            // NGX emits the whole batch on the first tick. Spread the remaining
                            // presents over the unused source interval instead of queuing latency.
                            const auto now=std::chrono::steady_clock::now();
                            const auto end=interpolation.pair_started + interval * multiplier;
                            const auto remaining=multiplier+2-interpolation.dlss.index;
                            auto anchor = now;
                            if (interpolation.engine && interpolation.engine->is_async() && interpolation.dlss.index == 2) {
                                const auto gpu_ready = interpolation.pair_started +
                                    std::chrono::duration_cast<std::chrono::steady_clock::duration>(
                                        std::chrono::duration<double, std::milli>(interpolation.engine->estimated_first_ready_ms()));
                                if (gpu_ready > anchor) anchor = gpu_ready;
                            }
                            if (anchor<end) next_present_due=anchor+(end-anchor)/remaining;
                            else {
                                const unsigned skipped = interpolation.dlss.index < multiplier
                                    ? multiplier - interpolation.dlss.index : 0U;
                                if (skipped) {
                                    std::lock_guard lock(perf_mutex);
                                    perf_stats.dropped_generated_expired += skipped;
                                }
                                interpolation.deadline_skip = true;
                                interpolation.force_original=true;
                                next_present_due=now;
                            }
                        }
                    }
                }
                if (render_ms >= 20.0 || rendered_frames <= 3 || rendered_frames % 300 == 0) {
                    const auto frame_age_ms = frame->received_at.time_since_epoch().count() != 0
                        ? std::chrono::duration<double, std::milli>(
                            std::chrono::steady_clock::now() - frame->received_at).count()
                        : -1.0;
                    logging::write(std::format(
                        "d3d_preview timing render={} render_ms={:.3f} receive_to_present_ms={:.3f}",
                        rendered_frames, render_ms, frame_age_ms));
                }
            } catch (const std::exception& error) {
                release_shared_gpu_frame();
                refresh_requested.store(true, std::memory_order_release);
                const auto removed_reason = device
                    ? device->GetDeviceRemovedReason() : E_POINTER;
                if (FAILED(removed_reason)) {
                    output_state.last_failure = output::Failure::DeviceLost;
                    output_state.target_valid = false;
                    output_state.applied_color_space =
                        output::AppliedColorSpace::Invalid;
                    output_state.color_space_monitor_generation = 0;
                    publish_diagnostic_field(diagnostic_output_snapshot,
                        DiagnosticHdrSurfaceMask, 0);
                }
                logging::write(std::format(
                    "d3d_preview error={} removed_hr=0x{:08X}",
                    error.what(), static_cast<unsigned>(removed_reason)));
                sleep_preview(std::chrono::milliseconds(100));
            }
        }
        logging::write(std::format("d3d_preview stopped rendered={}", rendered_frames));
    }
};

D3D11PreviewRenderer::D3D11PreviewRenderer(HWND window, FrameProvider provider
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
    , PreviewTestHooks test_hooks
#endif
) : impl_(std::make_unique<Impl>(window, std::move(provider)
#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
    , std::move(test_hooks)
#endif
)) {}

D3D11PreviewRenderer::~D3D11PreviewRenderer() {
    if (impl_) {
        if (const auto record = impl_->record_output.load().lock()) record->fail(PreviewRecording::Unavailable);
    }
}

void D3D11PreviewRenderer::request_refresh() noexcept {
    if (impl_) impl_->refresh_requested.store(true, std::memory_order_release);
}

void D3D11PreviewRenderer::clear() noexcept {
    if (impl_) impl_->clear_requested.store(true, std::memory_order_release);
}

std::uint32_t D3D11PreviewRenderer::adapter_capabilities(std::uint32_t key) {
    if (!key) return 0;
    const auto choice = find_adapter(0, key);
    if (!choice.adapter) return 0;
    // Don't cache the partial result while the optional package is missing or being verified.
    if (!detail::has_frame_runtime()) return choice.desc.VendorId == 0x10de ? detail::NvidiaGpu : 0U;
    // Reuse SDK discovery across both settings windows and preview renderers.
    static std::mutex lock;
    static std::map<UINT64, UINT> results;
    const auto luid = std::bit_cast<UINT64>(choice.desc.AdapterLuid);
    std::lock_guard guard(lock);
    if (auto it = results.find(luid); it != results.end()) return it->second;
    const auto flags = detail::query_capabilities(choice.adapter.Get(), choice.desc.VendorId == 0x10de);
    results.emplace(luid, flags);
    return flags;
}

bool D3D11PreviewRenderer::adapter_info(std::uint32_t index, std::uint32_t& key,
    wchar_t* name, std::uint32_t capacity) {
    const auto choice = find_adapter(index, 0);
    if (!choice.adapter || !name || capacity < 128) return false;
    key = choice.key;
    return wcscpy_s(name, capacity, choice.desc.Description) == 0;
}

double D3D11PreviewRenderer::preview_fps() const noexcept {
    if (!impl_) return -1.0;
    const auto sampled = impl_->rate_sample_ms.load(std::memory_order_acquire);
    const auto now = std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now().time_since_epoch()).count();
    if (!sampled || now - sampled > 2000) return -1.0;
    return impl_->measured_fps.load(std::memory_order_relaxed);
}

std::uint32_t D3D11PreviewRenderer::active_interpolation_mode() const noexcept {
    return impl_ ? impl_->active_interpolation_mode.load(std::memory_order_relaxed) : 0;
}

void D3D11PreviewRenderer::set_dlss_output(std::weak_ptr<DlssOutput> output) noexcept {
    if (impl_) impl_->stream_output.store(std::move(output));
}

void D3D11PreviewRenderer::set_preview_recording(std::weak_ptr<PreviewRecording> output) noexcept {
    if (impl_) impl_->record_output.store(std::move(output));
}

std::uint32_t D3D11PreviewRenderer::interpolation_target() const noexcept {
    return impl_ ? impl_->interpolation_target.load(std::memory_order_relaxed) : 0;
}

void D3D11PreviewRenderer::set_interpolation(std::uint32_t fps,
    std::uint32_t mode, std::uint32_t adapter, std::uint32_t multiplier) noexcept {
    if (!impl_) return;
    if (mode == detail::Fsr) multiplier = 2;
    const auto request = fps ? (static_cast<std::uint64_t>(adapter) << 32) |
        (static_cast<std::uint64_t>(multiplier) << 24) | (static_cast<std::uint64_t>(mode) << 16) | std::min(fps, 1000U) : 0ULL;
    impl_->interpolation_request.store(request, std::memory_order_release);
}

void D3D11PreviewRenderer::set_max_fps(std::uint32_t fps) noexcept {
    if (!impl_) return;
    impl_->max_fps.store(std::min<std::uint32_t>(fps, 120), std::memory_order_relaxed);
    impl_->refresh_requested.store(true, std::memory_order_release);
}

void D3D11PreviewRenderer::set_render_size_limit(std::uint32_t width,
    std::uint32_t height) noexcept {
    if (!impl_) return;
    const auto packed = (static_cast<std::uint64_t>(width) << 32U) | height;
    impl_->render_size_limit.store(packed, std::memory_order_relaxed);
    impl_->refresh_requested.store(true, std::memory_order_release);
}

void D3D11PreviewRenderer::set_corner_profile(float normalized_radius,
    float curve_exponent) noexcept {
    if (!impl_) return;
    normalized_radius = std::clamp(normalized_radius, 0.0F, 0.5F);
    curve_exponent = std::clamp(curve_exponent, 1.5F, 8.0F);
    impl_->corner_profile.store(pack_corner_profile(normalized_radius, curve_exponent),
        std::memory_order_relaxed);
    impl_->refresh_requested.store(true, std::memory_order_release);
}

void D3D11PreviewRenderer::set_opacity(float opacity) noexcept {
    if (!impl_ || !std::isfinite(opacity)) return;
    impl_->opacity.store(std::clamp(opacity, 0.1F, 1.0F), std::memory_order_relaxed);
}

void D3D11PreviewRenderer::set_device_frame(std::shared_ptr<const DeviceFrameArtwork> artwork) noexcept {
    { std::scoped_lock lock(impl_->device_frame_mutex); impl_->requested_artwork = std::move(artwork); }
    request_refresh();
}

void D3D11PreviewRenderer::set_phone_frame(bool enabled) noexcept {
    impl_->phone_frame.store(enabled, std::memory_order_relaxed);
    request_refresh();
}

int D3D11PreviewRenderer::presented_phone_frame_orientation() const noexcept {
    return impl_->presented_artwork_rotation.load(std::memory_order_relaxed);
}

void D3D11PreviewRenderer::set_rotation(std::int32_t quarter_turns) noexcept {
    if (!impl_) return;
    impl_->rotation_quarter_turns.store(quarter_turns, std::memory_order_relaxed);
    impl_->refresh_requested.store(true, std::memory_order_release);
}

void D3D11PreviewRenderer::set_color_output_preference(
    media::ColorOutputPreference preference) noexcept {
    if (!impl_) return;
    const auto previous_snapshot = publish_diagnostic_field(
        impl_->diagnostic_output_snapshot,
        DiagnosticPreferenceMask,
        static_cast<std::uint32_t>(preference) << DiagnosticPreferenceShift);
    const auto previous = unpack_output_diagnostics(previous_snapshot)
        .requested_preference;
    if (previous != preference) {
        impl_->color_output_policy_generation.fetch_add(1, std::memory_order_acq_rel);
    }
    impl_->color_signature.store(0, std::memory_order_relaxed);
    impl_->refresh_requested.store(true, std::memory_order_release);
}

void D3D11PreviewRenderer::set_image_adjustments(float brightness,
    float contrast, float saturation, float gamma) noexcept {
    if (!impl_) return;
    {
        std::scoped_lock lock(impl_->image_adjustments_mutex);
        impl_->image_adjustments = {brightness, contrast, saturation, gamma};
    }
    impl_->refresh_requested.store(true, std::memory_order_release);
}

OutputDiagnostics D3D11PreviewRenderer::output_diagnostics() const noexcept {
    if (!impl_) return {};
    return unpack_output_diagnostics(
        impl_->diagnostic_output_snapshot.load(std::memory_order_acquire));
}

PreviewPerfSnapshot D3D11PreviewRenderer::perf_snapshot() const noexcept {
    if (!impl_) return {};
    std::lock_guard lock(impl_->perf_mutex);
    return impl_->perf_stats;
}

void D3D11PreviewRenderer::reset_perf_snapshot() noexcept {
    if (!impl_) return;
    impl_->perf_reset_requested.store(true, std::memory_order_release);
}

#ifdef IPHONEMIRROR_PREVIEW_TEST_HOOKS
void D3D11PreviewRenderer::inject_gpu_spike_for_test(std::uint64_t sample_idx, double spike_ms) noexcept {
    if (!impl_) return;
    std::lock_guard lock(impl_->test_spike_mutex);
    impl_->pending_test_spike_sample = sample_idx;
    impl_->pending_test_spike_ms = spike_ms;
    impl_->pending_test_spike_armed = spike_ms > 0.0;
}
#endif

} // namespace iPhoneMirror::renderer
