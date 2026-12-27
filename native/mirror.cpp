// Draws a mirror's mesh into the render target that Unity has bound, to limit a reflection to it.
//
// Main thread:   MirrorDraw stores what to draw and returns the event ID that draws it.
// Render thread: OnMirrorEvent, called by Unity through CommandBuffer.IssuePluginEvent.
//
// Also counts visible pixels, see counter.h, measures GPU time, see regions.h, and names parts of the frame for RenderDoc.
#define NOMINMAX
#include <d3d11_1.h>
#include <wrl/client.h>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <string>
#include <vector>
#include "counter.h"
#include "regions.h"
#include "mirror_vertex.h"
#include "mirror_pixel.h"
#include "mirror_surface.h"

using Microsoft::WRL::ComPtr;
#define EXPORT extern "C" __declspec(dllexport)

namespace
{
constexpr int RingSize = 4096, MaxNames = 1024;
// Same as in GpuTimer.cs, PixelCounter.cs and DebugTools.cs. The time events are for clock 0, those of the next one follow, two for each.
constexpr int BeginTimeEvent = 10000, EndTimeEvent = 10001, ClockCount = 2, CollectCountsEvent = 19996, BeginFrameEvent = 19997, EndFrameEvent = 19998, EndNameEvent = 19999, BeginNameEvent = 20000;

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

// Part of a Unity mesh, whose buffers these are. All steps for a mirror use the same one, so they cover the same samples.
struct Mesh
{
    ComPtr<ID3D11Buffer> vertices, indices;
    UINT stride = 0, offset = 0, first = 0, count = 0; // offset: of the position in a vertex
    DXGI_FORMAT format = DXGI_FORMAT_R16_UINT;
    int base = 0;
};
std::vector<Mesh> meshes; // only used on the main thread. Without vertices: free

struct Constants { float toClip[4][4], toEye[4][4], color[4], area[4], height, reflectivity; BOOL hasTint, toFarPlane; }; // see mirror.hlsl
struct Command { Constants values; Mesh mesh; int step, depth; PixelCounters::Ticket ticket; ComPtr<ID3D11ShaderResourceView> tint; };
Command ring[RingSize]; // far more than two frames need
int nextCommand;

struct Timer
{
    ComPtr<ID3D11Query> disjoint, begin, end;
    int clock = 0;
    bool busy = false;
};
Timer timers[64]; // a few a frame, read a few frames late
Timer* openTimers[ClockCount];

PixelCounters counters;
RegionTimes<MaxNames> regions;

std::wstring names[MaxNames]; // never changed once nameCount includes them
std::atomic<int> nameCount{0};

std::atomic<int> lastError{0}, timed[ClockCount]; // error: line of the failing call
std::atomic<float> gpuMs[ClockCount];

ComPtr<ID3D11Device> device;
ComPtr<ID3D11VertexShader> vertexShader;
ComPtr<ID3D11InputLayout> inputLayout;
ComPtr<ID3D11PixelShader> pixelShader, surfaceShader;
ComPtr<ID3D11SamplerState> sampler;
ComPtr<ID3D11Buffer> constants;
ComPtr<ID3D11RasterizerState> plain, inFront;
ComPtr<ID3D11BlendState> withColor, noColor, multiply;
ComPtr<ID3D11DepthStencilState> depthStates[StepCount][2]; // [1]: inside another mirror
bool ready; // all of these, the timers and the counters exist

bool Check(HRESULT result, int line)
{
    if (FAILED(result)) lastError = line;
    return SUCCEEDED(result);
}
#define TRY(call) if (!Check(call, __LINE__)) return false

bool CreateDeviceObjects(ID3D11Device* newDevice)
{
    if (device.Get() == newDevice && ready)
        return true;
    ready = false;
    device = newDevice;
    for (auto& timer : openTimers)
        timer = nullptr;
    regions.Reset();
    TRY(device->CreateVertexShader(g_mirror_vertex, sizeof g_mirror_vertex, nullptr, &vertexShader));
    const D3D11_INPUT_ELEMENT_DESC position{"POSITION", 0, DXGI_FORMAT_R32G32B32_FLOAT, 0, 0, D3D11_INPUT_PER_VERTEX_DATA, 0};
    TRY(device->CreateInputLayout(&position, 1, g_mirror_vertex, sizeof g_mirror_vertex, &inputLayout));
    TRY(device->CreatePixelShader(g_mirror_pixel, sizeof g_mirror_pixel, nullptr, &pixelShader));
    TRY(device->CreatePixelShader(g_mirror_surface, sizeof g_mirror_surface, nullptr, &surfaceShader));
    CD3D11_SAMPLER_DESC samplerDesc(D3D11_DEFAULT); // clamps, for samples just outside of the mirror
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
    TRY(counters.CreateObjects(device.Get()));
    ready = true;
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
    ComPtr<ID3D11Buffer> vertices, indices;
    UINT stride, offset, indexOffset;
    DXGI_FORMAT indexFormat;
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
        c->IAGetVertexBuffers(0, 1, &vertices, &stride, &offset);
        c->IAGetIndexBuffer(&indices, &indexFormat, &indexOffset);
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
        context->IASetVertexBuffers(0, 1, vertices.GetAddressOf(), &stride, &offset);
        context->IASetIndexBuffer(indices.Get(), indexFormat, indexOffset);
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
    const auto& mesh = command.mesh;
    context->IASetInputLayout(inputLayout.Get());
    context->IASetVertexBuffers(0, 1, mesh.vertices.GetAddressOf(), &mesh.stride, &mesh.offset);
    context->IASetIndexBuffer(mesh.indices.Get(), mesh.format, 0);
    context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    const CD3D11_VIEWPORT viewport(0.f, 0.f, (float)size.Width, (float)size.Height);
    context->RSSetViewports(1, &viewport);
    const auto step = command.step;
    context->RSSetState(step == Count ? inFront.Get() : plain.Get());
    context->OMSetBlendState(changes ? multiply.Get() : (step == Clear || step == Paint) && command.values.color[3] > 0 ? withColor.Get() : noColor.Get(), nullptr, ~0u);
    const bool ofMirror = step <= Restore, inside = command.depth > (ofMirror ? 1 : 0);
    const UINT8 value = ValueOf(step == Mark && inside ? command.depth - 1 : command.depth);
    context->OMSetDepthStencilState(depthStates[step][inside].Get(), value);

    auto* counter = counters.Begin(context, command.ticket, size.SampleDesc.Count);
    context->DrawIndexed(mesh.count, mesh.first, mesh.base);
    counters.End(context, counter);
    return true;
}

void CollectTimes(ID3D11DeviceContext* context)
{
    for (auto& timer : timers)
    {
        if (!timer.busy || &timer == openTimers[timer.clock])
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
        gpuMs[timer.clock].fetch_add(float(end - begin) * 1000.f / clock.Frequency);
        timed[timer.clock]++;
    }
}

void CloseTimer(ID3D11DeviceContext* context, int clock)
{
    auto& timer = openTimers[clock];
    if (!timer)
        return;
    context->End(timer->end.Get());
    context->End(timer->disjoint.Get());
    timer = nullptr;
}

void OpenTimer(ID3D11DeviceContext* context, int clock)
{
    CloseTimer(context, clock);
    CollectTimes(context);
    for (auto& timer : timers)
    {
        if (timer.busy)
            continue;
        timer.busy = true;
        timer.clock = clock;
        openTimers[clock] = &timer;
        context->Begin(timer.disjoint.Get());
        context->End(timer.begin.Get());
        break;
    }
}

// Only a tool like RenderDoc sees these. name -1: the end of the last one that is still open.
void Name(ID3D11DeviceContext* context, int name)
{
    ComPtr<ID3DUserDefinedAnnotation> annotation;
    if (FAILED(context->QueryInterface(IID_PPV_ARGS(&annotation))))
        return;
    if (name < 0)
        annotation->EndEvent();
    else
        annotation->BeginEvent(names[name].c_str());
}

void __stdcall OnMirrorEvent(int id)
{
    if (!device)
        return;
    ComPtr<ID3D11DeviceContext> context;
    device->GetImmediateContext(&context);
    if (id >= BeginTimeEvent && id < BeginTimeEvent + 2 * ClockCount)
    {
        const int clock = (id - BeginTimeEvent) / 2;
        if (id % 2)
            CloseTimer(context.Get(), clock);
        else
            OpenTimer(context.Get(), clock);
    }
    else if (id == CollectCountsEvent)
        counters.Collect(context.Get());
    else if (id == BeginFrameEvent)
        regions.BeginFrame(context.Get());
    else if (id == EndFrameEvent)
        regions.EndFrame(context.Get());
    else if (id == EndNameEvent)
    {
        regions.End(context.Get());
        Name(context.Get(), -1);
    }
    else if (id >= BeginNameEvent && id < BeginNameEvent + nameCount)
    {
        Name(context.Get(), id - BeginNameEvent);
        regions.Begin(context.Get(), id - BeginNameEvent);
    }
    else if (id >= 0 && id < RingSize)
        Draw(context.Get(), ring[id]);
}
}

EXPORT void* MirrorGetRenderEvent() { return (void*)&OnMirrorEvent; }
EXPORT int MirrorGetVersion() { return 1; } // same as in Native.cs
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

// A part of a mesh, for MirrorDraw: triangles, with positions of three floats at the offset in each vertex. The buffers are
// kept until MirrorReleaseMesh. Returns -1 if they are not a vertex and an index buffer, -2 if they are too small.
EXPORT int MirrorCreateMesh(ID3D11Resource* vertices, ID3D11Resource* indices, int stride, int offset, int vertexCount, int indexSize, int first, int count, int base)
{
    Mesh mesh;
    if (!vertices || !indices || FAILED(vertices->QueryInterface(IID_PPV_ARGS(&mesh.vertices))) || FAILED(indices->QueryInterface(IID_PPV_ARGS(&mesh.indices))))
        return -1;
    D3D11_BUFFER_DESC vertexDesc, indexDesc;
    mesh.vertices->GetDesc(&vertexDesc);
    mesh.indices->GetDesc(&indexDesc);
    if (!(vertexDesc.BindFlags & D3D11_BIND_VERTEX_BUFFER) || !(indexDesc.BindFlags & D3D11_BIND_INDEX_BUFFER))
        return -1;
    if (offset < 0 || offset + 12 > stride || first < 0 || count < 3 || INT64(stride) * vertexCount > vertexDesc.ByteWidth || (INT64(first) + count) * indexSize > indexDesc.ByteWidth)
        return -2;
    mesh.stride = stride;
    mesh.offset = offset;
    mesh.format = indexSize == 2 ? DXGI_FORMAT_R16_UINT : DXGI_FORMAT_R32_UINT;
    mesh.first = first;
    mesh.count = count;
    mesh.base = base;
    size_t handle = 0;
    while (handle < meshes.size() && meshes[handle].vertices)
        handle++;
    if (handle == meshes.size())
        meshes.emplace_back();
    meshes[handle] = std::move(mesh);
    return int(handle);
}

EXPORT void MirrorReleaseMesh(int mesh)
{
    if (mesh >= 0 && mesh < int(meshes.size()))
        meshes[mesh] = {}; // Commands that still need it hold their own reference.
}

// Returns the event ID to issue, or -1 if there is no such mesh. Matrices are column by column, like Unity's.
// toClip, toEye: from the mesh to clip space, and to the world as seen from the eye.
// area: of the mesh, in x and y: the least, and 1 / size.
// counter: -1, or for Mark and Count, to have the visible pixels counted under that key, see CounterTake.
// tint: null, or for Restore, stretched over the area.
// height, reflectivity: the distance from the eye to the mirror's plane, and for Restore the share of the light that is
// reflected straight on.
EXPORT int MirrorDraw(int mesh, const float* toClip, const float* toEye, const float* area, float height, const float* color, int step, int depth, int counter, INT64 key, ID3D11ShaderResourceView* tint, float reflectivity)
{
    if (mesh < 0 || mesh >= int(meshes.size()) || !meshes[mesh].vertices)
        return -1;
    const int index = nextCommand;
    nextCommand = (nextCommand + 1) % RingSize;
    auto& command = ring[index];
    auto& values = command.values;
    memcpy(values.toClip, toClip, sizeof values.toClip);
    memcpy(values.toEye, toEye, sizeof values.toEye);
    memcpy(values.color, color, sizeof values.color);
    memcpy(values.area, area, sizeof values.area);
    values.height = height;
    values.reflectivity = reflectivity;
    values.hasTint = tint != nullptr;
    values.toFarPlane = step == Clear;
    command.mesh = meshes[mesh];
    command.step = step;
    command.depth = depth;
    command.ticket = counters.NewTicket(counter, key);
    command.tint = tint;
    return index;
}

// A counter of visible pixels, for one user. Returns -1 if there are too many.
EXPORT int CounterCreate() { return counters.Create(); }

// How many pixels were visible, a few frames ago. The oldest first. Returns 0 if there is no other.
EXPORT int CounterTake(int counter, INT64* key, int* pixels) { return counters.Take(counter, key, pixels); }

// The camera is somewhere else now: what was drawn until now is not counted. Other counters keep theirs.
EXPORT void CounterForget(int counter) { counters.Forget(counter); }

// GPU time of everything between the time events of a clock since the last call, and how many pairs that were.
EXPORT int MirrorTakeTime(int clock, float* ms)
{
    *ms = 0;
    if (clock < 0 || clock >= ClockCount)
        return 0;
    *ms = gpuMs[clock].exchange(0);
    return timed[clock].exchange(0);
}

// Returns the event ID that opens a region with this name in RenderDoc, or 0 if there are too many. EndNameEvent closes it.
EXPORT int MirrorAddName(const wchar_t* name)
{
    const int index = nameCount;
    if (index == MaxNames)
        return 0;
    names[index] = name;
    nameCount = index + 1;
    return BeginNameEvent + index;
}

// GPU time of all regions with the name of this event ID since the last call, and how many there were. Only measured
// between BeginFrameEvent and EndFrameEvent.
EXPORT int MirrorTakeRegionTime(int id, float* ms)
{
    *ms = 0;
    return id >= BeginNameEvent && id < BeginNameEvent + nameCount ? regions.Take(id - BeginNameEvent, ms) : 0;
}

// Frames without region times since the last call.
EXPORT int MirrorTakeLostFrames() { return regions.TakeLost(); }
