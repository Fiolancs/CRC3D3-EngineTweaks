// Draws a mirror's rectangle into the render target that Unity has bound, to limit a reflection to it.
//
// Main thread:   MirrorDraw stores a rectangle and returns the event ID that draws it.
// Render thread: OnMirrorEvent, called by Unity through CommandBuffer.IssuePluginEvent.
#define NOMINMAX
#include <d3d11_1.h>
#include <wrl/client.h>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <vector>
#include "mirror_vertex.h"
#include "mirror_pixel.h"
#include "mirror_surface.h"

using Microsoft::WRL::ComPtr;
#define EXPORT extern "C" __declspec(dllexport)

namespace
{
constexpr int RingSize = 4096, BeginTimeEvent = 10000, EndTimeEvent = 10001;

// Depth: how many mirrors a view is seen through, 0 for the main camera's. Each has a stencil value of its own, the
// whole byte. The pixels of a mirror are ours: whatever value something behind it has left there is not kept.
constexpr UINT8 ValueOf(int depth) { return UINT8(depth == 0 ? 0 : 0x7F + depth); } // same as in StencilMirror.cs

// Same as in StencilMirror.cs. The first three are for a mirror with its own depth, the others for the view it is in.
enum Step
{
    Mark,      // where the mirror's surface is the nearest thing: from the value of the view it is in to its own
    Clear,     // marked: color, if it is not transparent, and depth to the far plane
    Restore,   // marked: depth of the mirror's surface, what it does to the reflection, and the value goes back
    Paint,     // depth of a surface, and color, if it is not transparent
    Count,     // changes nothing, only for the number of visible pixels
    StepCount
};

struct Constants { float corners[4][4], color[4], rays[4][4], reflectivity; BOOL hasTint; float unused[2]; };
struct Command { Constants values; int step, depth, generation; INT64 key; ComPtr<ID3D11ShaderResourceView> tint; };
Command ring[RingSize]; // far more than two frames need
int nextCommand;

struct Timer
{
    ComPtr<ID3D11Query> disjoint, begin, end;
    bool busy = false;
};
Timer timers[64]; // a few a frame, read a few frames late
Timer* openTimer;

struct Counter
{
    ComPtr<ID3D11Query> query;
    INT64 key;
    int generation;
    UINT samples;
    bool busy = false;
};
Counter counters[1024]; // without a free one a mirror is not counted for a frame
struct Count { INT64 key; int pixels; };
std::mutex countsLock;
std::vector<Count> counts;
std::atomic<int> generation{0}; // counts of an earlier one mean nothing any more, see MirrorForgetCounts

std::atomic<int> lastError{0}, timed{0}; // error: line of the failing call
std::atomic<float> gpuMs{0};

ComPtr<ID3D11Device> device;
ComPtr<ID3D11VertexShader> vertexShader;
ComPtr<ID3D11PixelShader> pixelShader, surfaceShader;
ComPtr<ID3D11SamplerState> sampler;
ComPtr<ID3D11Buffer> constants;
ComPtr<ID3D11RasterizerState> plain, inFront;
ComPtr<ID3D11BlendState> withColor, noColor, multiply;
ComPtr<ID3D11DepthStencilState> depthStates[StepCount][2]; // [1]: inside another mirror

bool Check(HRESULT result, int line)
{
    if (FAILED(result)) lastError = line;
    return SUCCEEDED(result);
}
#define TRY(call) if (!Check(call, __LINE__)) return false

bool CreateDeviceObjects(ID3D11Device* newDevice)
{
    if (device.Get() == newDevice && depthStates[StepCount - 1][1])
        return true;
    device = newDevice;
    openTimer = nullptr;
    TRY(device->CreateVertexShader(g_mirror_vertex, sizeof g_mirror_vertex, nullptr, &vertexShader));
    TRY(device->CreatePixelShader(g_mirror_pixel, sizeof g_mirror_pixel, nullptr, &pixelShader));
    TRY(device->CreatePixelShader(g_mirror_surface, sizeof g_mirror_surface, nullptr, &surfaceShader));
    CD3D11_SAMPLER_DESC samplerDesc(D3D11_DEFAULT); // clamps, for samples just outside of the rectangle
    samplerDesc.Filter = D3D11_FILTER_ANISOTROPIC;
    samplerDesc.MaxAnisotropy = 8;
    TRY(device->CreateSamplerState(&samplerDesc, &sampler));
    CD3D11_BUFFER_DESC constantsDesc(sizeof(Constants), D3D11_BIND_CONSTANT_BUFFER);
    TRY(device->CreateBuffer(&constantsDesc, nullptr, &constants));

    CD3D11_RASTERIZER_DESC raster(D3D11_DEFAULT);
    raster.CullMode = D3D11_CULL_NONE;
    raster.MultisampleEnable = TRUE;
    TRY(device->CreateRasterizerState(&raster, &plain));
    // Only for Count, where the surface itself is there too, drawn with other rounding. Depth is reversed, so this is
    // closer to the camera. Never for what is drawn: a frame can be less than a millimetre in front of its mirror.
    raster.DepthBias = 1024;
    raster.SlopeScaledDepthBias = 0.02f;
    TRY(device->CreateRasterizerState(&raster, &inFront));

    CD3D11_BLEND_DESC blend(D3D11_DEFAULT);
    TRY(device->CreateBlendState(&blend, &withColor));
    blend.RenderTarget[0].RenderTargetWriteMask = 0;
    TRY(device->CreateBlendState(&blend, &noColor));
    auto& target = blend.RenderTarget[0];
    target.BlendEnable = TRUE;
    target.SrcBlend = D3D11_BLEND_DEST_COLOR;
    target.DestBlend = D3D11_BLEND_ZERO;
    target.RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_RED | D3D11_COLOR_WRITE_ENABLE_GREEN | D3D11_COLOR_WRITE_ENABLE_BLUE;
    TRY(device->CreateBlendState(&blend, &multiply));

    for (int step = 0; step < StepCount; step++)
        for (int inside = 0; inside < 2; inside++)
        {
            CD3D11_DEPTH_STENCIL_DESC desc(D3D11_DEFAULT);
            desc.DepthFunc = step == Mark || step == Paint || step == Count ? D3D11_COMPARISON_GREATER_EQUAL : D3D11_COMPARISON_ALWAYS;
            desc.DepthWriteMask = step == Mark || step == Count ? D3D11_DEPTH_WRITE_MASK_ZERO : D3D11_DEPTH_WRITE_MASK_ALL;
            desc.StencilEnable = TRUE;
            // The main camera's image can have other values than 0 from the game.
            desc.FrontFace.StencilFunc = !inside && (step == Mark || step == Paint || step == Count) ? D3D11_COMPARISON_ALWAYS : D3D11_COMPARISON_EQUAL;
            desc.FrontFace.StencilPassOp = step == Mark ? inside ? D3D11_STENCIL_OP_INCR_SAT : D3D11_STENCIL_OP_REPLACE
                : step == Restore ? inside ? D3D11_STENCIL_OP_DECR_SAT : D3D11_STENCIL_OP_ZERO : D3D11_STENCIL_OP_KEEP;
            desc.BackFace = desc.FrontFace;
            TRY(device->CreateDepthStencilState(&desc, &depthStates[step][inside]));
        }

    CD3D11_QUERY_DESC disjointDesc(D3D11_QUERY_TIMESTAMP_DISJOINT), timeDesc(D3D11_QUERY_TIMESTAMP);
    for (auto& timer : timers)
    {
        timer = {};
        TRY(device->CreateQuery(&disjointDesc, &timer.disjoint));
        TRY(device->CreateQuery(&timeDesc, &timer.begin));
        TRY(device->CreateQuery(&timeDesc, &timer.end));
    }
    CD3D11_QUERY_DESC countDesc(D3D11_QUERY_OCCLUSION);
    for (auto& counter : counters)
    {
        counter = {};
        TRY(device->CreateQuery(&countDesc, &counter.query));
    }
    return true;
}

// Unity remembers what it has bound, so everything touched here has to be put back.
struct SavedState
{
    ID3D11DeviceContext* context;
    ComPtr<ID3D11VertexShader> vertex;
    ComPtr<ID3D11HullShader> hull;
    ComPtr<ID3D11DomainShader> domain;
    ComPtr<ID3D11GeometryShader> geometry;
    ComPtr<ID3D11PixelShader> pixel;
    ComPtr<ID3D11Buffer> vertexConstants, pixelConstants;
    ComPtr<ID3D11ShaderResourceView> pixelTexture;
    ComPtr<ID3D11SamplerState> pixelSampler;
    ComPtr<ID3D11InputLayout> layout;
    D3D11_PRIMITIVE_TOPOLOGY topology;
    ComPtr<ID3D11RasterizerState> raster;
    D3D11_VIEWPORT viewports[D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE];
    UINT viewportCount = D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE;
    ComPtr<ID3D11BlendState> blend;
    float blendFactor[4];
    UINT sampleMask;
    ComPtr<ID3D11DepthStencilState> depth;
    UINT reference;

    explicit SavedState(ID3D11DeviceContext* c) : context(c)
    {
        c->VSGetShader(&vertex, nullptr, nullptr);
        c->HSGetShader(&hull, nullptr, nullptr);
        c->DSGetShader(&domain, nullptr, nullptr);
        c->GSGetShader(&geometry, nullptr, nullptr);
        c->PSGetShader(&pixel, nullptr, nullptr);
        c->VSGetConstantBuffers(0, 1, &vertexConstants);
        c->PSGetConstantBuffers(0, 1, &pixelConstants);
        c->PSGetShaderResources(0, 1, &pixelTexture);
        c->PSGetSamplers(0, 1, &pixelSampler);
        c->IAGetInputLayout(&layout);
        c->IAGetPrimitiveTopology(&topology);
        c->RSGetState(&raster);
        c->RSGetViewports(&viewportCount, viewports);
        c->OMGetBlendState(&blend, blendFactor, &sampleMask);
        c->OMGetDepthStencilState(&depth, &reference);
    }

    ~SavedState()
    {
        context->VSSetShader(vertex.Get(), nullptr, 0);
        context->HSSetShader(hull.Get(), nullptr, 0);
        context->DSSetShader(domain.Get(), nullptr, 0);
        context->GSSetShader(geometry.Get(), nullptr, 0);
        context->PSSetShader(pixel.Get(), nullptr, 0);
        context->VSSetConstantBuffers(0, 1, vertexConstants.GetAddressOf());
        context->PSSetConstantBuffers(0, 1, pixelConstants.GetAddressOf());
        context->PSSetShaderResources(0, 1, pixelTexture.GetAddressOf());
        context->PSSetSamplers(0, 1, pixelSampler.GetAddressOf());
        context->IASetInputLayout(layout.Get());
        context->IASetPrimitiveTopology(topology);
        context->RSSetState(raster.Get());
        context->RSSetViewports(viewportCount, viewports);
        context->OMSetBlendState(blend.Get(), blendFactor, sampleMask);
        context->OMSetDepthStencilState(depth.Get(), reference);
    }
};

bool Draw(ID3D11DeviceContext* context, const Command& command)
{
    ComPtr<ID3D11DepthStencilView> view;
    context->OMGetRenderTargets(0, nullptr, &view);
    if (!view)
    {
        lastError = __LINE__;
        return false;
    }
    D3D11_DEPTH_STENCIL_VIEW_DESC viewDesc;
    view->GetDesc(&viewDesc);
    if (viewDesc.Format != DXGI_FORMAT_D32_FLOAT_S8X24_UINT && viewDesc.Format != DXGI_FORMAT_D24_UNORM_S8_UINT)
    {
        lastError = -(int)viewDesc.Format; // no stencil
        return false;
    }
    ComPtr<ID3D11Resource> resource;
    ComPtr<ID3D11Texture2D> texture;
    view->GetResource(&resource);
    TRY(resource.As(&texture));
    D3D11_TEXTURE2D_DESC size;
    texture->GetDesc(&size);

    SavedState saved(context);
    context->UpdateSubresource(constants.Get(), 0, nullptr, &command.values, 0, 0);
    context->VSSetShader(vertexShader.Get(), nullptr, 0);
    context->HSSetShader(nullptr, nullptr, 0);
    context->DSSetShader(nullptr, nullptr, 0);
    context->GSSetShader(nullptr, nullptr, 0);
    const bool changes = command.tint || command.values.reflectivity < 1; // the reflection
    context->PSSetShader(changes ? surfaceShader.Get() : pixelShader.Get(), nullptr, 0);
    if (changes)
    {
        context->PSSetShaderResources(0, 1, command.tint.GetAddressOf());
        context->PSSetSamplers(0, 1, sampler.GetAddressOf());
    }
    context->VSSetConstantBuffers(0, 1, constants.GetAddressOf());
    context->PSSetConstantBuffers(0, 1, constants.GetAddressOf());
    context->IASetInputLayout(nullptr);
    context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
    const CD3D11_VIEWPORT viewport(0.f, 0.f, (float)size.Width, (float)size.Height);
    context->RSSetViewports(1, &viewport);
    const auto step = command.step;
    context->RSSetState(step == Count ? inFront.Get() : plain.Get());
    context->OMSetBlendState(changes ? multiply.Get() : (step == Clear || step == Paint) && command.values.color[3] > 0 ? withColor.Get() : noColor.Get(), nullptr, ~0u);
    const bool ofMirror = step <= Restore, inside = command.depth > (ofMirror ? 1 : 0);
    const UINT8 value = ValueOf(step == Mark && inside ? command.depth - 1 : command.depth);
    context->OMSetDepthStencilState(depthStates[step][inside].Get(), value);

    Counter* counter = nullptr;
    if (command.key)
        for (auto& candidate : counters)
            if (!candidate.busy)
            {
                counter = &candidate;
                break;
            }
    if (counter)
    {
        counter->busy = true;
        counter->key = command.key;
        counter->generation = command.generation;
        counter->samples = size.SampleDesc.Count;
        context->Begin(counter->query.Get());
    }
    context->Draw(4, 0);
    if (counter)
        context->End(counter->query.Get());
    return true;
}

void CollectTimes(ID3D11DeviceContext* context)
{
    for (auto& timer : timers)
    {
        if (!timer.busy || &timer == openTimer)
            continue;
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT clock;
        UINT64 begin, end;
        if (context->GetData(timer.disjoint.Get(), &clock, sizeof clock, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK
            || context->GetData(timer.begin.Get(), &begin, sizeof begin, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK
            || context->GetData(timer.end.Get(), &end, sizeof end, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK)
            continue;
        timer.busy = false;
        if (clock.Disjoint)
            continue;
        gpuMs.fetch_add(float(end - begin) * 1000.f / clock.Frequency);
        timed++;
    }
}

void CollectCounts(ID3D11DeviceContext* context)
{
    for (auto& counter : counters)
    {
        UINT64 passed;
        if (!counter.busy || context->GetData(counter.query.Get(), &passed, sizeof passed, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK)
            continue;
        counter.busy = false;
        std::lock_guard lock(countsLock);
        if (counter.generation == generation && counts.size() < 4096) // nobody takes them
            counts.push_back({counter.key, int(passed / counter.samples)});
    }
}

void CloseTimer(ID3D11DeviceContext* context)
{
    if (!openTimer)
        return;
    context->End(openTimer->end.Get());
    context->End(openTimer->disjoint.Get());
    openTimer = nullptr;
}

void __stdcall OnMirrorEvent(int id)
{
    if (!device)
        return;
    ComPtr<ID3D11DeviceContext> context;
    device->GetImmediateContext(&context);
    if (id == BeginTimeEvent)
    {
        CloseTimer(context.Get());
        CollectTimes(context.Get());
        CollectCounts(context.Get());
        for (auto& timer : timers)
        {
            if (timer.busy)
                continue;
            timer.busy = true;
            openTimer = &timer;
            context->Begin(timer.disjoint.Get());
            context->End(timer.begin.Get());
            break;
        }
    }
    else if (id == EndTimeEvent)
        CloseTimer(context.Get());
    else if (id >= 0 && id < RingSize)
        Draw(context.Get(), ring[id]);
}
}

EXPORT void* MirrorGetRenderEvent() { return (void*)&OnMirrorEvent; }
EXPORT int MirrorGetVersion() { return 18; } // same as in Native.cs
EXPORT int MirrorTakeError() { return lastError.exchange(0); }

// Any texture of the device will do. Only creates objects, which D3D11 allows on every thread.
EXPORT int MirrorCreate(ID3D11Resource* texture)
{
    ComPtr<ID3D11Device> textureDevice;
    if (!texture)
        return 0;
    texture->GetDevice(&textureDevice);
    return CreateDeviceObjects(textureDevice.Get());
}

// A view of a half float RGBA texture, for MirrorDraw. Null if that fails.
EXPORT ID3D11ShaderResourceView* MirrorCreateTint(ID3D11Resource* texture)
{
    CD3D11_SHADER_RESOURCE_VIEW_DESC desc(D3D11_SRV_DIMENSION_TEXTURE2D, DXGI_FORMAT_R16G16B16A16_FLOAT);
    ID3D11ShaderResourceView* view = nullptr;
    if (device && texture)
        Check(device->CreateShaderResourceView(texture, &desc, &view), __LINE__);
    return view;
}

EXPORT void MirrorReleaseTint(ID3D11ShaderResourceView* view)
{
    if (view) view->Release(); // Commands that still need it hold their own reference.
}

// corners: 4 positions in clip space, in order around the mirror. Returns the event ID to issue.
// key: 0, or for Mark and Count, to have the visible pixels counted, see MirrorTakeCount.
// tint: null, or for Restore, with its corners in the same order: (0, 0), (1, 0), (1, 1), (0, 1).
// rays: from the eye to the corners, and the distance from the eye to the mirror's plane, 4 times. Only used with a
// reflectivity below 1, for Restore: the share of the light that is reflected straight on.
EXPORT int MirrorDraw(const float* corners, const float* color, int step, int depth, INT64 key, ID3D11ShaderResourceView* tint, const float* rays, float reflectivity)
{
    const int index = nextCommand;
    nextCommand = (nextCommand + 1) % RingSize;
    auto& command = ring[index];
    memcpy(command.values.corners, corners, sizeof command.values.corners);
    memcpy(command.values.color, color, sizeof command.values.color);
    // Moved to the far plane. All corners, so nothing gets clipped that was marked.
    if (step == Clear)
        for (auto& corner : command.values.corners)
            corner[2] = 0;
    command.step = step;
    command.depth = depth;
    command.key = key;
    command.generation = generation;
    command.tint = tint;
    command.values.hasTint = tint != nullptr;
    command.values.reflectivity = rays ? reflectivity : 1;
    if (rays)
        memcpy(command.values.rays, rays, sizeof command.values.rays);
    return index;
}

// How many pixels of a mirror were visible, a few frames ago. The oldest first. Returns 0 if there is no other.
EXPORT int MirrorTakeCount(INT64* key, int* pixels)
{
    static std::vector<Count> taken;
    static size_t next;
    if (next == taken.size())
    {
        taken.clear();
        next = 0;
        std::lock_guard lock(countsLock);
        taken.swap(counts);
    }
    if (next == taken.size())
        return 0;
    *key = taken[next].key;
    *pixels = taken[next++].pixels;
    return 1;
}

// The camera is somewhere else now: what was drawn until now is not counted. After taking all counts.
EXPORT void MirrorForgetCounts()
{
    std::lock_guard lock(countsLock);
    generation++;
    counts.clear();
}

// GPU time of everything between the two time events since the last call, and how many pairs that were.
EXPORT int MirrorTakeTime(float* ms)
{
    *ms = gpuMs.exchange(0);
    return timed.exchange(0);
}
