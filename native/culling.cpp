// Runs the occlusion test of culling.hlsl on the game's own D3D11 device.
//
// Main thread:   CullSubmit copies the boxes into a slot, CullFetch reads a finished one.
// Render thread: OnRenderEvent, called by Unity through CommandBuffer.IssuePluginEvent.
#define NOMINMAX
#include <cmath>
#include <d3d11.h>
#include <wrl/client.h>
#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <vector>
#include "reduce_depth.h"
#include "reduce_level.h"
#include "test_boxes.h"

using Microsoft::WRL::ComPtr;
#define EXPORT extern "C" __declspec(dllexport)

namespace
{
constexpr int SlotCount = 48, MaxLevels = 14;
constexpr uint32_t Capacity = 65536, TileShift = 2;

struct Box { float center[3], extents[3]; }; // a negative extents[0] is a sphere of that radius

// Lights that cast shadows. The same layout as in DepthTests.cs.
struct Lights
{
    float directions[4][4]; // xyz
    float spheres[16][4];   // center, range
    int directionCount, sphereCount;
    float drop; // metres below an object that its shadow is followed
};
constexpr float MaxShadowLength = 300; // same as in culling.hlsl

struct Params
{
    float viewProj[16];
    uint32_t sourceSize[2], screenSize[2], boxCount, levelCount;
    float minPixels;
    uint32_t directionCount, sphereCount;
    float shadowDrop, unused[2];
    float directions[4][4], spheres[16][4];
};
static_assert(sizeof(Params) == 432 && offsetof(Params, directions) == 112);

enum State { Free, Submitted, Running, Done };

struct Slot
{
    std::atomic<int> state{Free};
    std::vector<Box> boxes;
    float viewProj[16], minPixels;
    Lights lights;
    ID3D11Texture2D* depth = nullptr;
    int id = 0;
    ComPtr<ID3D11Buffer> staging;
    ComPtr<ID3D11Query> disjoint, begin, end;
    std::vector<uint32_t> results;
    float gpuMs = -1;
};

Slot slots[SlotCount];
std::atomic<int> lastError{0}; // line of the failing call

ComPtr<ID3D11Device> device;
ComPtr<ID3D11ComputeShader> reduceDepth, reduceLevel, testBoxes;
ComPtr<ID3D11Buffer> params, boxBuffer, resultBuffer;
ComPtr<ID3D11ShaderResourceView> boxView;
ComPtr<ID3D11UnorderedAccessView> resultView;

// One per depth buffer size: mirrors are rendered in the same frame as the screen.
struct Pyramid
{
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11ShaderResourceView> view, levelRead[MaxLevels];
    ComPtr<ID3D11UnorderedAccessView> levelWrite[MaxLevels];
    uint32_t width = 0, height = 0, levels = 0, lastUse = 0;
};
Pyramid pyramids[3];
uint32_t useCount;

bool Check(HRESULT result, int line)
{
    if (FAILED(result)) lastError = line;
    return SUCCEEDED(result);
}
#define TRY(call) if (!Check(call, __LINE__)) return false

uint32_t LevelSize(uint32_t size, uint32_t level) { return std::max(1u, ((size - 1) >> (TileShift + level)) + 1); }

bool CreateDeviceObjects(ID3D11Device* newDevice)
{
    if (device.Get() == newDevice && resultView)
        return true;
    device = newDevice;
    for (auto& pyramid : pyramids) pyramid = {};
    TRY(device->CreateComputeShader(g_reduce_depth, sizeof g_reduce_depth, nullptr, &reduceDepth));
    TRY(device->CreateComputeShader(g_reduce_level, sizeof g_reduce_level, nullptr, &reduceLevel));
    TRY(device->CreateComputeShader(g_test_boxes, sizeof g_test_boxes, nullptr, &testBoxes));

    CD3D11_BUFFER_DESC paramsDesc(sizeof(Params), D3D11_BIND_CONSTANT_BUFFER);
    TRY(device->CreateBuffer(&paramsDesc, nullptr, &params));
    CD3D11_BUFFER_DESC boxDesc(Capacity * sizeof(Box), D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_DYNAMIC,
        D3D11_CPU_ACCESS_WRITE, D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, sizeof(Box));
    TRY(device->CreateBuffer(&boxDesc, nullptr, &boxBuffer));
    TRY(device->CreateShaderResourceView(boxBuffer.Get(), nullptr, &boxView));
    CD3D11_BUFFER_DESC resultDesc(Capacity * 4, D3D11_BIND_UNORDERED_ACCESS, D3D11_USAGE_DEFAULT, 0,
        D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, 4);
    TRY(device->CreateBuffer(&resultDesc, nullptr, &resultBuffer));

    CD3D11_BUFFER_DESC stagingDesc(Capacity * 4, 0, D3D11_USAGE_STAGING, D3D11_CPU_ACCESS_READ);
    CD3D11_QUERY_DESC disjointDesc(D3D11_QUERY_TIMESTAMP_DISJOINT), timeDesc(D3D11_QUERY_TIMESTAMP);
    for (auto& slot : slots)
    {
        TRY(device->CreateBuffer(&stagingDesc, nullptr, &slot.staging));
        TRY(device->CreateQuery(&disjointDesc, &slot.disjoint));
        TRY(device->CreateQuery(&timeDesc, &slot.begin));
        TRY(device->CreateQuery(&timeDesc, &slot.end));
    }
    TRY(device->CreateUnorderedAccessView(resultBuffer.Get(), nullptr, &resultView));
    return true;
}

Pyramid* GetPyramid(uint32_t width, uint32_t height)
{
    auto* oldest = &pyramids[0];
    for (auto& pyramid : pyramids)
    {
        if (pyramid.texture && pyramid.width == width && pyramid.height == height)
        {
            pyramid.lastUse = ++useCount;
            return &pyramid;
        }
        if (pyramid.lastUse < oldest->lastUse) oldest = &pyramid;
    }
    auto create = [&](Pyramid& pyramid)
    {
        // Unlike a mip chain this rounds up, so that every pixel is covered. The texture needs room for that:
        // level n of a texture that is a power of two wide is never smaller than the rounded up size.
        uint32_t w = 1, h = 1;
        while (w < LevelSize(width, 0)) w <<= 1;
        while (h < LevelSize(height, 0)) h <<= 1;
        uint32_t levels = 1;
        while (levels < MaxLevels && std::max(w, h) >> levels) levels++;
        CD3D11_TEXTURE2D_DESC desc(DXGI_FORMAT_R32_FLOAT, w, h, 1, levels, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS);
        ComPtr<ID3D11Texture2D> texture;
        TRY(device->CreateTexture2D(&desc, nullptr, &texture));
        TRY(device->CreateShaderResourceView(texture.Get(), nullptr, &pyramid.view));
        for (uint32_t i = 0; i < levels; i++)
        {
            CD3D11_SHADER_RESOURCE_VIEW_DESC read(D3D11_SRV_DIMENSION_TEXTURE2D, desc.Format, i, 1);
            CD3D11_UNORDERED_ACCESS_VIEW_DESC write(D3D11_UAV_DIMENSION_TEXTURE2D, desc.Format, i);
            TRY(device->CreateShaderResourceView(texture.Get(), &read, &pyramid.levelRead[i]));
            TRY(device->CreateUnorderedAccessView(texture.Get(), &write, &pyramid.levelWrite[i]));
        }
        pyramid.width = width;
        pyramid.height = height;
        pyramid.levels = levels;
        pyramid.texture = texture;
        return true;
    };
    *oldest = {};
    if (!create(*oldest))
        return nullptr;
    oldest->lastUse = ++useCount;
    return oldest;
}

DXGI_FORMAT ReadableFormat(DXGI_FORMAT format)
{
    switch (format)
    {
    case DXGI_FORMAT_R32G8X24_TYPELESS: return DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS;
    case DXGI_FORMAT_R24G8_TYPELESS: return DXGI_FORMAT_R24_UNORM_X8_TYPELESS;
    case DXGI_FORMAT_R32_TYPELESS:
    case DXGI_FORMAT_R32_FLOAT: return DXGI_FORMAT_R32_FLOAT;
    case DXGI_FORMAT_R16_TYPELESS:
    case DXGI_FORMAT_R16_UNORM: return DXGI_FORMAT_R16_UNORM;
    default: return DXGI_FORMAT_UNKNOWN;
    }
}

// Unity remembers what it has bound, so everything touched here has to be put back.
struct SavedState
{
    ID3D11DeviceContext* context;
    ComPtr<ID3D11ComputeShader> shader;
    ComPtr<ID3D11Buffer> constants;
    ID3D11ShaderResourceView* reads[2]{};
    ComPtr<ID3D11UnorderedAccessView> write;
    ID3D11RenderTargetView* targets[D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT]{};
    ComPtr<ID3D11DepthStencilView> depth;

    explicit SavedState(ID3D11DeviceContext* c) : context(c)
    {
        c->CSGetShader(&shader, nullptr, nullptr);
        c->CSGetConstantBuffers(0, 1, &constants);
        c->CSGetShaderResources(0, 2, reads);
        c->CSGetUnorderedAccessViews(0, 1, &write);
        c->OMGetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, targets, &depth);
        // The depth texture reads as zero while it is still bound as a target.
        c->OMSetRenderTargets(0, nullptr, nullptr);
    }

    ~SavedState()
    {
        const UINT keepCount = ~0u;
        context->CSSetShader(shader.Get(), nullptr, 0);
        context->CSSetConstantBuffers(0, 1, constants.GetAddressOf());
        context->CSSetUnorderedAccessViews(0, 1, write.GetAddressOf(), &keepCount);
        context->CSSetShaderResources(0, 2, reads);
        context->OMSetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, targets, depth.Get());
        for (auto view : reads) if (view) view->Release();
        for (auto view : targets) if (view) view->Release();
    }
};

void Dispatch(ID3D11DeviceContext* context, ID3D11ComputeShader* shader, ID3D11ShaderResourceView* read0,
    ID3D11ShaderResourceView* read1, ID3D11UnorderedAccessView* write, const Params& values, UINT x, UINT y)
{
    context->UpdateSubresource(params.Get(), 0, nullptr, &values, 0, 0);
    ID3D11ShaderResourceView* reads[] = {read0, read1};
    context->CSSetShader(shader, nullptr, 0);
    context->CSSetConstantBuffers(0, 1, params.GetAddressOf());
    context->CSSetUnorderedAccessViews(0, 1, &write, nullptr);
    context->CSSetShaderResources(0, 2, reads);
    context->Dispatch(x, y, 1);
    // Unbound at once: each output is the next input.
    ID3D11UnorderedAccessView* noWrite = nullptr;
    ID3D11ShaderResourceView* noReads[2]{};
    context->CSSetUnorderedAccessViews(0, 1, &noWrite, nullptr);
    context->CSSetShaderResources(0, 2, noReads);
}

bool Run(Slot& slot)
{
    ComPtr<ID3D11Device> textureDevice;
    slot.depth->GetDevice(&textureDevice);
    if (!CreateDeviceObjects(textureDevice.Get()))
        return false;
    D3D11_TEXTURE2D_DESC desc;
    slot.depth->GetDesc(&desc);
    const auto format = ReadableFormat(desc.Format);
    if (format == DXGI_FORMAT_UNKNOWN || desc.SampleDesc.Count != 1)
    {
        lastError = -(int)desc.Format;
        return false;
    }
    auto* pyramid = GetPyramid(desc.Width, desc.Height);
    if (!pyramid)
        return false;
    CD3D11_SHADER_RESOURCE_VIEW_DESC viewDesc(D3D11_SRV_DIMENSION_TEXTURE2D, format, 0, 1);
    ComPtr<ID3D11ShaderResourceView> depthView;
    TRY(device->CreateShaderResourceView(slot.depth, &viewDesc, &depthView));

    ComPtr<ID3D11DeviceContext> context;
    device->GetImmediateContext(&context);
    const auto count = (uint32_t)slot.boxes.size();
    D3D11_MAPPED_SUBRESOURCE mapped;
    TRY(context->Map(boxBuffer.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped));
    memcpy(mapped.pData, slot.boxes.data(), count * sizeof(Box));
    context->Unmap(boxBuffer.Get(), 0);

    SavedState saved(context.Get());
    context->Begin(slot.disjoint.Get());
    context->End(slot.begin.Get());

    Params values{};
    memcpy(values.viewProj, slot.viewProj, sizeof values.viewProj);
    values.screenSize[0] = values.sourceSize[0] = desc.Width;
    values.screenSize[1] = values.sourceSize[1] = desc.Height;
    values.boxCount = count;
    values.levelCount = pyramid->levels;
    values.minPixels = slot.minPixels;
    values.directionCount = slot.lights.directionCount;
    values.sphereCount = slot.lights.sphereCount;
    values.shadowDrop = slot.lights.drop;
    memcpy(values.directions, slot.lights.directions, sizeof values.directions);
    memcpy(values.spheres, slot.lights.spheres, sizeof values.spheres);
    for (uint32_t i = 0; i < pyramid->levels; i++)
    {
        const auto width = LevelSize(desc.Width, i), height = LevelSize(desc.Height, i);
        Dispatch(context.Get(), i ? reduceLevel.Get() : reduceDepth.Get(), i ? pyramid->levelRead[i - 1].Get() : depthView.Get(),
            nullptr, pyramid->levelWrite[i].Get(), values, (width + 7) / 8, (height + 7) / 8);
        values.sourceSize[0] = width;
        values.sourceSize[1] = height;
    }
    Dispatch(context.Get(), testBoxes.Get(), pyramid->view.Get(), boxView.Get(), resultView.Get(), values, (count + 63) / 64, 1);
    const CD3D11_BOX used(0, 0, 0, count * 4, 1, 1);
    context->CopySubresourceRegion(slot.staging.Get(), 0, 0, 0, 0, resultBuffer.Get(), 0, &used);

    context->End(slot.end.Get());
    context->End(slot.disjoint.Get());
    return true;
}

void Poll(Slot& slot)
{
    ComPtr<ID3D11DeviceContext> context;
    device->GetImmediateContext(&context);
    D3D11_QUERY_DATA_TIMESTAMP_DISJOINT clock;
    UINT64 begin, end;
    if (context->GetData(slot.disjoint.Get(), &clock, sizeof clock, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK
        || context->GetData(slot.begin.Get(), &begin, sizeof begin, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK
        || context->GetData(slot.end.Get(), &end, sizeof end, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK)
        return;
    D3D11_MAPPED_SUBRESOURCE mapped;
    const auto result = context->Map(slot.staging.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
    if (result == DXGI_ERROR_WAS_STILL_DRAWING)
        return;
    if (!Check(result, __LINE__))
    {
        slot.state = Free;
        return;
    }
    slot.results.resize(slot.boxes.size());
    memcpy(slot.results.data(), mapped.pData, slot.results.size() * 4);
    context->Unmap(slot.staging.Get(), 0);
    slot.gpuMs = clock.Disjoint ? -1.f : float(end - begin) * 1000.f / clock.Frequency;
    slot.state = Done;
}

void __stdcall OnRenderEvent(int index)
{
    for (auto& slot : slots)
        if (slot.state == Running)
            Poll(slot);
    if (index < 0 || index >= SlotCount || slots[index].state != Submitted)
        return;
    auto& slot = slots[index];
    const auto ok = Run(slot);
    slot.depth->Release();
    slot.depth = nullptr;
    slot.state = ok ? Running : Free;
}
}

EXPORT void* CullGetRenderEvent() { return (void*)&OnRenderEvent; }
EXPORT int CullGetVersion() { return 12; }
EXPORT int CullGetCapacity() { return Capacity; }
EXPORT int CullTakeError() { return lastError.exchange(0); }

// Returns the event ID to issue on the render thread, or -1 when all slots are busy.
// viewProj is column by column, as Unity stores it. lights may be null: then shadows are not tested.
EXPORT int CullSubmit(const Box* boxes, int count, const float* viewProj, const Lights* lights,
    float minPixels, ID3D11Texture2D* depth, int id)
{
    if (!depth || count <= 0 || count > (int)Capacity)
        return -1;
    for (int i = 0; i < SlotCount; i++)
    {
        auto& slot = slots[i];
        if (slot.state != Free)
            continue;
        slot.boxes.assign(boxes, boxes + count);
        for (int row = 0; row < 4; row++)
            for (int column = 0; column < 4; column++)
                slot.viewProj[row * 4 + column] = viewProj[column * 4 + row];
        slot.lights = lights ? *lights : Lights{};
        slot.lights.directionCount = std::clamp(slot.lights.directionCount, 0, 4);
        slot.lights.sphereCount = std::clamp(slot.lights.sphereCount, 0, 16);
        slot.minPixels = minPixels;
        depth->AddRef();
        slot.depth = depth;
        slot.id = id;
        slot.state = Submitted;
        return i;
    }
    return -1;
}

// Which boxes reach into a convex volume of planes that face inwards. On the CPU, for right now.
// modes: 0 skip, 1 test the box, 2 also test the volumes its shadows fall through (same length as in culling.hlsl).
EXPORT int CullFindInside(const Box* boxes, const uint8_t* modes, int count, const float* planes, int planeCount,
    const Lights* lights, int* found)
{
    const auto inside = [&](const float* c, const float* e)
    {
        for (int i = 0; i < planeCount; i++)
        {
            const float* p = planes + 4 * i;
            if (p[0] * c[0] + p[1] * c[1] + p[2] * c[2] + p[3] < -(fabsf(p[0]) * e[0] + fabsf(p[1]) * e[1] + fabsf(p[2]) * e[2]))
                return false;
        }
        return true;
    };
    int result = 0;
    for (int i = 0; i < count; i++)
    {
        if (!modes[i])
            continue;
        const Box& box = boxes[i];
        bool needed = inside(box.center, box.extents);
        if (!needed && modes[i] == 2 && lights)
            for (int s = 0; s < lights->sphereCount && !needed; s++)
            {
                float distance = 0;
                for (int k = 0; k < 3; k++)
                {
                    const float away = fmaxf(fabsf(box.center[k] - lights->spheres[s][k]) - box.extents[k], 0);
                    distance += away * away;
                }
                // Its shadow stays within the reach of the lamp.
                const float range = lights->spheres[s][3], reach[3]{range, range, range};
                needed = distance <= range * range && inside(lights->spheres[s], reach);
            }
        if (!needed && modes[i] == 2 && lights)
            for (int d = 0; d < lights->directionCount && !needed; d++)
            {
                const float* light = lights->directions[d];
                const float length = fminf((2 * box.extents[1] + lights->drop) / fmaxf(fabsf(light[1]), .05f), MaxShadowLength);
                float center[3], extents[3];
                for (int k = 0; k < 3; k++)
                {
                    center[k] = box.center[k] + light[k] * length / 2;
                    extents[k] = box.extents[k] + fabsf(light[k]) * length / 2;
                }
                needed = inside(center, extents);
            }
        if (needed)
            found[result++] = i;
    }
    return result;
}

// Returns the number of results of the oldest finished test, 0 if there is none.
EXPORT int CullFetch(uint32_t* results, int capacity, int* id, float* gpuMs)
{
    Slot* oldest = nullptr;
    for (auto& slot : slots)
        if (slot.state == Done && (!oldest || slot.id < oldest->id))
            oldest = &slot;
    if (!oldest)
        return 0;
    const int count = std::min(capacity, (int)oldest->results.size());
    memcpy(results, oldest->results.data(), count * 4);
    *id = oldest->id;
    *gpuMs = oldest->gpuMs;
    oldest->state = Free;
    return count;
}
