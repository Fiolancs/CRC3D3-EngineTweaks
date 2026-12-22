// Runs the occlusion test of culling.hlsl on the game's own D3D11 device.
//
// Main thread:   CullSubmit copies the boxes into a slot, CullFetch reads a finished one.
// Render thread: OnRenderEvent, called by Unity through CommandBuffer.IssuePluginEvent.
#define NOMINMAX
#include <cmath>
#include "clusters.h"
#include <wrl/client.h>
#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <vector>
#include "reduce_depth.h"
#include "reduce_level.h"
#include "reduce_marked1.h"
#include "reduce_marked2.h"
#include "reduce_marked4.h"
#include "reduce_marked8.h"
#include "test_boxes.h"
#include "test_parts.h"
#include "test_view.h"

using Microsoft::WRL::ComPtr;
#define EXPORT extern "C" __declspec(dllexport)

namespace
{
constexpr int SlotCount = 48, MaxLevels = 14, MaxViews = 256;
// Event IDs of the views of a slot, then the one that ends it. The same as in DepthTests.cs.
constexpr int FirstViewEvent = 100000, EventsPerSlot = MaxViews + 1;
constexpr uint32_t Capacity = 65536, TileShift = 2;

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
    uint32_t sourceFirst[2], sourceLast[2], screenSize[2], boxCount, levelCount;
    float minPixels;
    uint32_t directionCount, sphereCount;
    float shadowDrop;
    uint32_t targetFirst[2], firstBox, mark, firstChunk;
    float eyeDepth, guard;
    uint32_t unused;
    float directions[4][4], spheres[16][4];
};
static_assert(sizeof(Params) == 464 && offsetof(Params, directions) == 144);

// A part of the picture with its own camera and its own stencil value, a mirror. The same layout as in DepthTests.cs.
struct View
{
    float viewProj[16];
    int area[4]; // first and last pixel
    int firstBox, boxCount, mark;
    float minPixels, guard;
};

// The parts of the object of a box, see clusters.cpp. The same layout as in DepthTests.cs.
struct Item { int instance, firstPart, partCount, kind; };
struct Instance { float rows[3][4]; };
struct Chunk { uint32_t item, instance, firstPart, count; }; // see culling.hlsl
constexpr int ChunkSize = 64, TriangleKind = 2;

enum State { Free, Submitted, Running, Done };

struct Slot
{
    std::atomic<int> state{Free};
    std::vector<Box> boxes;
    float viewProj[16], minPixels;
    Lights lights;
    std::vector<View> views; // instead of the depth, and tested one by one while they are drawn
    std::vector<Instance> instances;
    std::vector<Chunk> chunks;
    std::vector<std::pair<int, int>> viewChunks; // first and count, for each view
    bool uploaded = false, failed = false;
    ID3D11Texture2D* depth = nullptr;
    int id = 0;
    ComPtr<ID3D11Buffer> staging;
    ComPtr<ID3D11Query> disjoint, begin, end;
    std::vector<uint32_t> results;
    float gpuMs = -1;
};

Slot slots[SlotCount];
std::atomic<int> lastError{0}, viewError{0}; // line of the failing call

ComPtr<ID3D11Device> device;
ComPtr<ID3D11ComputeShader> reduceDepth, reduceLevel, testBoxes, testView, testParts, reduceMarked[4]; // for 1, 2, 4 and 8 samples
ComPtr<ID3D11Buffer> params, boxBuffer, resultBuffer;
ComPtr<ID3D11ShaderResourceView> boxView;
ComPtr<ID3D11UnorderedAccessView> resultView;

// Grows with what is put into it.
struct Stream
{
    ComPtr<ID3D11Buffer> buffer;
    ComPtr<ID3D11ShaderResourceView> view;
    size_t capacity = 0;
};
Stream instanceStream, chunkStream;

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
    instanceStream = chunkStream = {};
    TRY(device->CreateComputeShader(g_reduce_depth, sizeof g_reduce_depth, nullptr, &reduceDepth));
    TRY(device->CreateComputeShader(g_reduce_level, sizeof g_reduce_level, nullptr, &reduceLevel));
    TRY(device->CreateComputeShader(g_test_boxes, sizeof g_test_boxes, nullptr, &testBoxes));
    TRY(device->CreateComputeShader(g_reduce_marked1, sizeof g_reduce_marked1, nullptr, &reduceMarked[0]));
    TRY(device->CreateComputeShader(g_reduce_marked2, sizeof g_reduce_marked2, nullptr, &reduceMarked[1]));
    TRY(device->CreateComputeShader(g_reduce_marked4, sizeof g_reduce_marked4, nullptr, &reduceMarked[2]));
    TRY(device->CreateComputeShader(g_reduce_marked8, sizeof g_reduce_marked8, nullptr, &reduceMarked[3]));
    TRY(device->CreateComputeShader(g_test_view, sizeof g_test_view, nullptr, &testView));
    TRY(device->CreateComputeShader(g_test_parts, sizeof g_test_parts, nullptr, &testParts));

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

DXGI_FORMAT StencilFormat(DXGI_FORMAT format)
{
    switch (format)
    {
    case DXGI_FORMAT_R32G8X24_TYPELESS: return DXGI_FORMAT_X32_TYPELESS_G8X24_UINT;
    case DXGI_FORMAT_R24G8_TYPELESS: return DXGI_FORMAT_X24_TYPELESS_G8_UINT;
    default: return DXGI_FORMAT_UNKNOWN;
    }
}

// Unity remembers what it has bound, so everything touched here has to be put back.
struct SavedState
{
    ID3D11DeviceContext* context;
    ComPtr<ID3D11ComputeShader> shader;
    ComPtr<ID3D11Buffer> constants;
    static constexpr int ReadCount = 5;
    ID3D11ShaderResourceView* reads[ReadCount]{};
    ComPtr<ID3D11UnorderedAccessView> write;
    ID3D11RenderTargetView* targets[D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT]{};
    ComPtr<ID3D11DepthStencilView> depth;

    explicit SavedState(ID3D11DeviceContext* c) : context(c)
    {
        c->CSGetShader(&shader, nullptr, nullptr);
        c->CSGetConstantBuffers(0, 1, &constants);
        c->CSGetShaderResources(0, ReadCount, reads);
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
        context->CSSetShaderResources(0, ReadCount, reads);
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

bool Upload(ID3D11DeviceContext* context, const std::vector<Box>& boxes)
{
    D3D11_MAPPED_SUBRESOURCE mapped;
    TRY(context->Map(boxBuffer.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped));
    memcpy(mapped.pData, boxes.data(), boxes.size() * sizeof(Box));
    context->Unmap(boxBuffer.Get(), 0);
    return true;
}

template <class T> bool Upload(ID3D11DeviceContext* context, Stream& stream, const std::vector<T>& values)
{
    if (values.empty())
        return true;
    if (stream.capacity < values.size())
    {
        const auto capacity = std::max<size_t>(values.size() * 3 / 2, 1024);
        stream = {};
        CD3D11_BUFFER_DESC desc(UINT(capacity * sizeof(T)), D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_DYNAMIC, D3D11_CPU_ACCESS_WRITE,
            D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, sizeof(T));
        TRY(device->CreateBuffer(&desc, nullptr, &stream.buffer));
        TRY(device->CreateShaderResourceView(stream.buffer.Get(), nullptr, &stream.view));
        stream.capacity = capacity;
    }
    D3D11_MAPPED_SUBRESOURCE mapped;
    TRY(context->Map(stream.buffer.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped));
    memcpy(mapped.pData, values.data(), values.size() * sizeof(T));
    context->Unmap(stream.buffer.Get(), 0);
    return true;
}

// The eye is where x, y and w are 0.
float EyeDepth(const float* m)
{
    const double a[3]{m[0], m[1], m[2]}, b[3]{m[4], m[5], m[6]}, c[3]{m[12], m[13], m[14]}, right[3]{-m[3], -m[7], -m[15]};
    const auto cross = [](const double* u, const double* v, int k) { return u[(k + 1) % 3] * v[(k + 2) % 3] - u[(k + 2) % 3] * v[(k + 1) % 3]; };
    double determinant = 0, depth = m[11];
    for (int k = 0; k < 3; k++)
        determinant += a[k] * cross(b, c, k);
    if (std::abs(determinant) < 1e-12)
        return 0;
    for (int k = 0; k < 3; k++)
        depth += m[8 + k] * (right[0] * cross(b, c, k) + right[1] * cross(c, a, k) + right[2] * cross(a, b, k)) / determinant;
    return (float)depth;
}

// Fills the pyramid for a part of the screen. Leaves the values as the test needs them.
void BuildPyramid(ID3D11DeviceContext* context, Pyramid& pyramid, ID3D11ComputeShader* first, ID3D11ShaderResourceView* depth,
    ID3D11ShaderResourceView* stencil, Params& values, uint32_t levels)
{
    const uint32_t area[]{values.sourceFirst[0], values.sourceFirst[1], values.sourceLast[0], values.sourceLast[1]};
    for (uint32_t i = 0; i < levels; i++)
    {
        const uint32_t shift = TileShift + i, x = area[0] >> shift, y = area[1] >> shift;
        const uint32_t lastX = area[2] >> shift, lastY = area[3] >> shift;
        values.targetFirst[0] = x;
        values.targetFirst[1] = y;
        Dispatch(context, i ? reduceLevel.Get() : first, i ? pyramid.levelRead[i - 1].Get() : depth, i ? nullptr : stencil,
            pyramid.levelWrite[i].Get(), values, (lastX - x + 8) / 8, (lastY - y + 8) / 8);
        values.sourceFirst[0] = x;
        values.sourceFirst[1] = y;
        values.sourceLast[0] = lastX;
        values.sourceLast[1] = lastY;
    }
    for (int k = 0; k < 2; k++)
    {
        values.sourceFirst[k] = area[k];
        values.sourceLast[k] = area[k + 2];
    }
    values.levelCount = levels;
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
    if (!Upload(context.Get(), slot.boxes))
        return false;

    SavedState saved(context.Get());
    context->Begin(slot.disjoint.Get());
    context->End(slot.begin.Get());

    Params values{};
    memcpy(values.viewProj, slot.viewProj, sizeof values.viewProj);
    values.screenSize[0] = desc.Width;
    values.screenSize[1] = desc.Height;
    values.sourceLast[0] = desc.Width - 1;
    values.sourceLast[1] = desc.Height - 1;
    values.boxCount = count;
    values.minPixels = slot.minPixels;
    values.directionCount = slot.lights.directionCount;
    values.sphereCount = slot.lights.sphereCount;
    values.shadowDrop = slot.lights.drop;
    memcpy(values.directions, slot.lights.directions, sizeof values.directions);
    memcpy(values.spheres, slot.lights.spheres, sizeof values.spheres);
    BuildPyramid(context.Get(), *pyramid, reduceDepth.Get(), depthView.Get(), nullptr, values, pyramid->levels);
    Dispatch(context.Get(), testBoxes.Get(), pyramid->view.Get(), boxView.Get(), resultView.Get(), values, (count + 63) / 64, 1);
    const CD3D11_BOX used(0, 0, 0, count * 4, 1, 1);
    context->CopySubresourceRegion(slot.staging.Get(), 0, 0, 0, 0, resultBuffer.Get(), 0, &used);

    context->End(slot.end.Get());
    context->End(slot.disjoint.Get());
    return true;
}

#undef TRY
#define TRY(call) if (const HRESULT result = call; FAILED(result)) { viewError = __LINE__; return false; }

// In the middle of the mirrors, so the depth buffer is the one that is bound.
bool RunView(Slot& slot, int index)
{
    const View& view = slot.views[index];
    ComPtr<ID3D11DepthStencilView> bound;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11Resource> resource;
    ComPtr<ID3D11Texture2D> depth;
    if (!device)
        return false; // not before the main camera's first test
    device->GetImmediateContext(&context);
    context->OMGetRenderTargets(0, nullptr, &bound);
    if (!bound)
    {
        viewError = __LINE__;
        return false;
    }
    bound->GetResource(&resource);
    TRY(resource.As(&depth));
    D3D11_TEXTURE2D_DESC desc;
    depth->GetDesc(&desc);
    const auto format = ReadableFormat(desc.Format), stencilFormat = StencilFormat(desc.Format);
    if (stencilFormat == DXGI_FORMAT_UNKNOWN || !(desc.BindFlags & D3D11_BIND_SHADER_RESOURCE))
    {
        viewError = -(int)desc.Format;
        return false;
    }
    int kind = 0;
    while (kind < 3 && 1u << kind < desc.SampleDesc.Count)
        kind++;
    const auto dimension = desc.SampleDesc.Count > 1 ? D3D11_SRV_DIMENSION_TEXTURE2DMS : D3D11_SRV_DIMENSION_TEXTURE2D;
    CD3D11_SHADER_RESOURCE_VIEW_DESC depthDesc(dimension, format, 0, 1), stencilDesc(dimension, stencilFormat, 0, 1);
    ComPtr<ID3D11ShaderResourceView> depthView, stencilView;
    TRY(device->CreateShaderResourceView(depth.Get(), &depthDesc, &depthView));
    TRY(device->CreateShaderResourceView(depth.Get(), &stencilDesc, &stencilView));
    auto* pyramid = GetPyramid(desc.Width, desc.Height);
    if (!pyramid || (!slot.uploaded && !(Upload(context.Get(), slot.boxes) && Upload(context.Get(), instanceStream, slot.instances) && Upload(context.Get(), chunkStream, slot.chunks))))
    {
        viewError = __LINE__;
        return false;
    }
    slot.uploaded = true;

    Params values{};
    memcpy(values.viewProj, view.viewProj, sizeof values.viewProj);
    values.screenSize[0] = desc.Width;
    values.screenSize[1] = desc.Height;
    const int most[]{(int)desc.Width - 1, (int)desc.Height - 1};
    for (int i = 0; i < 2; i++)
    {
        values.sourceFirst[i] = std::clamp(view.area[i], 0, most[i]);
        values.sourceLast[i] = std::clamp(view.area[i + 2], (int)values.sourceFirst[i], most[i]);
    }
    values.boxCount = view.boxCount;
    values.firstBox = view.firstBox;
    values.mark = view.mark;
    values.minPixels = view.minPixels;
    values.guard = view.guard;
    values.eyeDepth = EyeDepth(view.viewProj);
    // Up to the level that covers the whole part with 4x4 texels. The test never reads a higher one.
    uint32_t levels = 1;
    const auto isLarge = [&](int i) { const auto shift = TileShift + levels - 1; return (values.sourceLast[i] >> shift) - (values.sourceFirst[i] >> shift) > 3; };
    while (levels < pyramid->levels && (isLarge(0) || isLarge(1)))
        levels++;

    SavedState saved(context.Get());
    BuildPyramid(context.Get(), *pyramid, reduceMarked[kind].Get(), depthView.Get(), stencilView.Get(), values, levels);
    Dispatch(context.Get(), testView.Get(), pyramid->view.Get(), boxView.Get(), resultView.Get(), values, (values.boxCount + 63) / 64, 1);
    const auto [firstChunk, chunkCount] = slot.viewChunks[index];
    auto* parts = chunkCount ? Clusters::Parts(device.Get(), context.Get()) : nullptr;
    if (!parts || chunkCount > D3D11_CS_DISPATCH_MAX_THREAD_GROUPS_PER_DIMENSION)
        return !chunkCount;
    values.firstChunk = firstChunk;
    ID3D11ShaderResourceView* reads[]{instanceStream.view.Get(), chunkStream.view.Get(), parts};
    context->CSSetShaderResources(2, 3, reads);
    Dispatch(context.Get(), testParts.Get(), pyramid->view.Get(), nullptr, resultView.Get(), values, chunkCount, 1);
    return true;
}

// For the view of the index, or the end after all of them.
void OnViewEvent(int index, int view)
{
    auto& slot = slots[index];
    if (slot.state != Submitted || slot.views.empty())
        return;
    if (view < (int)slot.views.size())
    {
        if (!slot.failed && slot.views[view].boxCount > 0)
            slot.failed = !RunView(slot, view);
        return;
    }
    if (slot.failed || !slot.uploaded)
    {
        slot.state = Free;
        return;
    }
    ComPtr<ID3D11DeviceContext> context;
    device->GetImmediateContext(&context);
    const CD3D11_BOX used(0, 0, 0, (UINT)slot.boxes.size() * 4, 1, 1);
    context->CopySubresourceRegion(slot.staging.Get(), 0, 0, 0, 0, resultBuffer.Get(), 0, &used);
    slot.state = Running;
}

#undef TRY
#define TRY(call) if (!Check(call, __LINE__)) return false

void Poll(Slot& slot)
{
    ComPtr<ID3D11DeviceContext> context;
    device->GetImmediateContext(&context);
    D3D11_QUERY_DATA_TIMESTAMP_DISJOINT clock{};
    UINT64 begin = 0, end = 0;
    // Views count as a part of what they are in.
    const bool isTimed = slot.views.empty();
    if (isTimed && (context->GetData(slot.disjoint.Get(), &clock, sizeof clock, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK
        || context->GetData(slot.begin.Get(), &begin, sizeof begin, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK
        || context->GetData(slot.end.Get(), &end, sizeof end, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK))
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
    slot.gpuMs = !isTimed || clock.Disjoint ? -1.f : float(end - begin) * 1000.f / clock.Frequency;
    slot.state = Done;
}

void __stdcall OnRenderEvent(int index)
{
    if (index >= FirstViewEvent)
    {
        index -= FirstViewEvent;
        if (index < SlotCount * EventsPerSlot)
            OnViewEvent(index / EventsPerSlot, index % EventsPerSlot);
        return;
    }
    for (auto& slot : slots)
        if (slot.state == Running)
            Poll(slot);
    if (device)
    {
        ComPtr<ID3D11DeviceContext> context;
        device->GetImmediateContext(&context);
        Clusters::Update(device.Get(), context.Get());
    }
    if (index < 0 || index >= SlotCount || slots[index].state != Submitted || !slots[index].depth)
        return;
    auto& slot = slots[index];
    const auto ok = Run(slot);
    slot.depth->Release();
    slot.depth = nullptr;
    slot.state = ok ? Running : Free;
}
}

EXPORT void* CullGetRenderEvent() { return (void*)&OnRenderEvent; }
EXPORT int CullGetVersion() { return 15; }
EXPORT int CullGetCapacity() { return Capacity; }
EXPORT int CullTakeError() { return lastError.exchange(0); }
EXPORT int CullTakeViewError() { return viewError.exchange(0); }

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
        slot.views.clear();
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

// The same for the boxes of several views, that are tested while a picture is drawn. Issue FirstViewEvent +
// items: one for each box, or null. Then a visible box is not enough, one of the parts has to be visible.
// EventsPerSlot * the result + the index of a view when it is drawn, and at the end the one with the index MaxViews.
EXPORT int CullSubmitViews(const Box* boxes, const Item* items, int count, const Instance* instances, int instanceCount, const View* views, int viewCount, int id)
{
    if (count <= 0 || count > (int)Capacity || viewCount <= 0 || viewCount > MaxViews)
        return -1;
    for (int i = 0; i < SlotCount; i++)
    {
        auto& slot = slots[i];
        if (slot.state != Free)
            continue;
        slot.boxes.assign(boxes, boxes + count);
        slot.views.assign(views, views + viewCount);
        for (int v = 0; v < viewCount; v++)
            for (int row = 0; row < 4; row++)
                for (int column = 0; column < 4; column++)
                    slot.views[v].viewProj[row * 4 + column] = views[v].viewProj[column * 4 + row];
        slot.instances.assign(instances, instances + instanceCount);
        slot.chunks.clear();
        slot.viewChunks.clear();
        for (const auto& view : slot.views)
        {
            const int first = (int)slot.chunks.size();
            for (int b = view.firstBox; items && b < view.firstBox + view.boxCount; b++)
                for (int part = 0; part < items[b].partCount; part += ChunkSize)
                {
                    const bool exact = items[b].kind == TriangleKind;
                    slot.chunks.push_back({(uint32_t)b, (uint32_t)items[b].instance, uint32_t(items[b].firstPart + part * (exact ? 2 : 1)),
                        (uint32_t)std::min(ChunkSize, items[b].partCount - part) | (exact ? 1u << 31 : 0)});
                }
            slot.viewChunks.push_back({first, (int)slot.chunks.size() - first});
        }
        slot.uploaded = slot.failed = false;
        slot.id = id;
        slot.state = Submitted;
        return i;
    }
    return -1;
}

namespace
{
// Neighbours in the list are mostly neighbours in the world, so most of them can be skipped together.
constexpr int GroupSize = 64;
std::vector<Box> groups;
}

// Before CullFindInView, whenever the boxes have changed.
EXPORT void CullGroup(const Box* boxes, int count)
{
    groups.resize((count + GroupSize - 1) / GroupSize);
    for (int g = 0; g < (int)groups.size(); g++)
    {
        float low[3]{1e30f, 1e30f, 1e30f}, high[3]{-1e30f, -1e30f, -1e30f};
        for (int i = g * GroupSize; i < std::min(count, (g + 1) * GroupSize); i++)
            for (int k = 0; k < 3; k++)
            {
                low[k] = std::min(low[k], boxes[i].center[k] - boxes[i].extents[k]);
                high[k] = std::max(high[k], boxes[i].center[k] + boxes[i].extents[k]);
            }
        for (int k = 0; k < 3; k++)
        {
            groups[g].center[k] = (low[k] + high[k]) / 2;
            groups[g].extents[k] = (high[k] - low[k]) / 2;
        }
    }
}

// Which boxes reach into the planes, without their shadows.
EXPORT int CullFindInView(const Box* boxes, int count, const float* planes, int planeCount, int* found)
{
    const auto isInside = [&](const Box& box)
    {
        for (int i = 0; i < planeCount; i++)
        {
            const float* p = planes + 4 * i;
            if (p[0] * box.center[0] + p[1] * box.center[1] + p[2] * box.center[2] + p[3]
                < -(fabsf(p[0]) * box.extents[0] + fabsf(p[1]) * box.extents[1] + fabsf(p[2]) * box.extents[2]) - 1e-3f)
                return false;
        }
        return true;
    };
    int result = 0;
    for (int g = 0; g < (int)groups.size(); g++)
        if (isInside(groups[g]))
            for (int i = g * GroupSize; i < std::min(count, (g + 1) * GroupSize); i++)
                if (isInside(boxes[i]))
                    found[result++] = i;
    return result;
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
