// Draws a mirror's mesh into the render target that Unity has bound, to limit a reflection to it.
//
// Main thread:   MirrorDraw stores what to draw and returns the event ID that draws it.
// Render thread: OnMirrorEvent, called by Unity through CommandBuffer.IssuePluginEvent or IssuePluginEventAndData.
//
// Also counts visible pixels, see counter.h, and measures GPU time, see gpu_timer.h.
//
// Unity and the plugin call plain functions and only pass numbers, so everything that lasts is global.
#include "../src/Common/NativeEnums.cs"
#include "counter.h"
#include "gpu_timer.h"
#include "mirror_far_vertex.h"
#include "mirror_pixel.h"
#include "mirror_surface.h"
#include "mirror_vertex.h"

#include <DirectXMath.h>
#include <d3d11.h>
#include <wrl/client.h>

#include <algorithm>
#include <atomic>
#include <iterator>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace
{
constexpr int RING_SIZE = COLLECT_COUNTS; // far more commands than two frames need

// Depth: how many mirrors a view is seen through, 0 for the main camera's.
constexpr auto getStencilAtDepth(int depth) { return std::uint8_t(0x7F + depth); } // same as in StencilMirror.cs

// Part of a Unity mesh, whose buffers these are. All steps for a mirror use the same one, so they cover the same samples.
struct Mesh
{
    ComPtr<ID3D11Buffer> vertices, indices;
    UINT stride = 0, offset = 0, first = 0, count = 0; // offset: of the position in a vertex
    DXGI_FORMAT format = DXGI_FORMAT_R16_UINT;
    int base = 0;
};
std::vector<Mesh> meshes; // only used on the main thread. Without vertices: free

// See mirror.hlsl.
struct Constants
{
    float proj[16], modelView[16], color[4], height, reflectivity, unused[2];
};

struct Command
{
    Constants values;
    Mesh mesh;
    Step step;
    int depth;
    PixelCounters::Ticket ticket;
};
Command ring[RING_SIZE];
int nextCommand;

GpuTimers timers;
PixelCounters counters;

std::atomic<int> lastError{0}; // line of the failing call

ComPtr<ID3D11Device> device;
ComPtr<ID3D11VertexShader> vertexShader, farVertexShader; // the second one for the far plane
ComPtr<ID3D11InputLayout> inputLayout;
ComPtr<ID3D11PixelShader> colorShader, surfaceShader;
ComPtr<ID3D11Buffer> constants;
enum Winding : int
{
    CLOCKWISE,
    COUNTERCLOCKWISE,
    WINDING_COUNT
}; // of front faces in the image
ComPtr<ID3D11RasterizerState> plain[WINDING_COUNT], inFront[WINDING_COUNT];
ComPtr<ID3D11BlendState> withColor, noColor, multiply;
enum Place : int
{
    IN_MAIN_VIEW,
    IN_MIRROR,
    PLACE_COUNT
}; // where the mirror is seen
ComPtr<ID3D11DepthStencilState> depthStates[STEP_COUNT][PLACE_COUNT], clearState; // the last one clears for ENTER
bool ready; // all of these, the timers and the counters exist

bool Check(HRESULT result, int line)
{
    if (FAILED(result)) lastError = line;
    return SUCCEEDED(result);
}
#define TRY(call) \
    if (!Check(call, __LINE__)) return false

HRESULT CreateDepthState(D3D11_COMPARISON_FUNC depthTest, bool writesDepth, D3D11_COMPARISON_FUNC stencilTest, D3D11_STENCIL_OP stencilOp, ComPtr<ID3D11DepthStencilState>& state)
{
    CD3D11_DEPTH_STENCIL_DESC desc(D3D11_DEFAULT);
    desc.DepthFunc = depthTest;
    desc.DepthWriteMask = writesDepth ? D3D11_DEPTH_WRITE_MASK_ALL : D3D11_DEPTH_WRITE_MASK_ZERO;
    desc.StencilEnable = TRUE;
    desc.FrontFace.StencilFunc = stencilTest;
    desc.FrontFace.StencilPassOp = stencilOp;
    desc.BackFace = desc.FrontFace;
    return device->CreateDepthStencilState(&desc, &state);
}

bool CreateDeviceObjects(ID3D11Device* newDevice)
{
    if (device.Get() == newDevice && ready)
        return true;
    ready = false;
    device = newDevice;
    TRY(device->CreateVertexShader(g_mirror_vertex, sizeof g_mirror_vertex, nullptr, &vertexShader));
    TRY(device->CreateVertexShader(g_mirror_far_vertex, sizeof g_mirror_far_vertex, nullptr, &farVertexShader));
    const D3D11_INPUT_ELEMENT_DESC position{"POSITION", 0, DXGI_FORMAT_R32G32B32_FLOAT, 0, 0, D3D11_INPUT_PER_VERTEX_DATA, 0};
    TRY(device->CreateInputLayout(&position, 1, g_mirror_vertex, sizeof g_mirror_vertex, &inputLayout));
    TRY(device->CreatePixelShader(g_mirror_pixel, sizeof g_mirror_pixel, nullptr, &colorShader));
    TRY(device->CreatePixelShader(g_mirror_surface, sizeof g_mirror_surface, nullptr, &surfaceShader));
    CD3D11_BUFFER_DESC constantsDesc(sizeof(Constants), D3D11_BIND_CONSTANT_BUFFER);
    TRY(device->CreateBuffer(&constantsDesc, nullptr, &constants));

    CD3D11_RASTERIZER_DESC raster(D3D11_DEFAULT);
    raster.MultisampleEnable = TRUE;
    TRY(device->CreateRasterizerState(&raster, &plain[CLOCKWISE]));
    raster.FrontCounterClockwise = TRUE;
    TRY(device->CreateRasterizerState(&raster, &plain[COUNTERCLOCKWISE]));
    // Only for COUNT, where the surface itself is there too, drawn with other rounding. Depth is reversed, so this is
    // closer to the camera. Never for what is drawn: a frame can be less than a millimetre in front of its mirror.
    raster.DepthBias = 1024;
    raster.SlopeScaledDepthBias = 0.02f;
    TRY(device->CreateRasterizerState(&raster, &inFront[COUNTERCLOCKWISE]));
    raster.FrontCounterClockwise = FALSE;
    TRY(device->CreateRasterizerState(&raster, &inFront[CLOCKWISE]));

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

    // Depth is reversed, so GREATER_EQUAL is where nothing is in front. The main camera's image can have stencil values from
    // the game, so nothing is compared there.
    constexpr auto NEAREST = D3D11_COMPARISON_GREATER_EQUAL, ALWAYS = D3D11_COMPARISON_ALWAYS, EQUAL = D3D11_COMPARISON_EQUAL;
    constexpr auto KEEP = D3D11_STENCIL_OP_KEEP;
    // In this order: depth test, whether it writes depth, stencil test, what happens to the stencil value.
    TRY(CreateDepthState(NEAREST, false, ALWAYS, D3D11_STENCIL_OP_REPLACE, depthStates[ENTER][IN_MAIN_VIEW]));
    TRY(CreateDepthState(NEAREST, false, EQUAL, D3D11_STENCIL_OP_INCR_SAT, depthStates[ENTER][IN_MIRROR]));
    TRY(CreateDepthState(ALWAYS, true, EQUAL, KEEP, clearState));
    TRY(CreateDepthState(ALWAYS, true, EQUAL, D3D11_STENCIL_OP_ZERO, depthStates[RESTORE][IN_MAIN_VIEW]));
    TRY(CreateDepthState(ALWAYS, true, EQUAL, D3D11_STENCIL_OP_DECR_SAT, depthStates[RESTORE][IN_MIRROR]));
    TRY(CreateDepthState(NEAREST, true, ALWAYS, KEEP, depthStates[DEPTH_PREPASS][IN_MAIN_VIEW]));
    TRY(CreateDepthState(NEAREST, true, EQUAL, KEEP, depthStates[DEPTH_PREPASS][IN_MIRROR]));
    TRY(CreateDepthState(NEAREST, false, ALWAYS, KEEP, depthStates[COUNT][IN_MAIN_VIEW]));
    TRY(CreateDepthState(NEAREST, false, EQUAL, KEEP, depthStates[COUNT][IN_MIRROR]));

    TRY(timers.CreateObjects(device.Get()));
    TRY(counters.CreateObjects(device.Get()));
    ready = true;
    return true;
}

// Every reflection turns the triangles around, and so does a projection that is upside down, like Unity's into textures.
Winding GetFrontWinding(const Constants& values)
{
    using namespace DirectX;
    const XMVECTOR x = XMLoadFloat4((const XMFLOAT4*)&values.modelView[0]), y = XMLoadFloat4((const XMFLOAT4*)&values.modelView[4]), z = XMLoadFloat4((const XMFLOAT4*)&values.modelView[8]);
    const bool reflected = XMVectorGetX(XMVector3Dot(x, XMVector3Cross(y, z))) > 0; // Unity's view matrix already reflects once
    const bool upsideDown = values.proj[5] < 0; // the scale of y
    return reflected != upsideDown ? COUNTERCLOCKWISE : CLOCKWISE;
}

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
    D3D11_TEXTURE2D_DESC textureDesc;
    texture->GetDesc(&textureDesc);

    // Sets only what it needs, and puts nothing back: with CommandBuffer.IssuePluginEvent, Unity has unbound all shaders, and
    // binds everything again later. Except the viewport, which already is the whole image.
    context->UpdateSubresource(constants.Get(), 0, nullptr, &command.values, 0, 0);
    context->VSSetConstantBuffers(0, 1, constants.GetAddressOf());
    context->PSSetConstantBuffers(0, 1, constants.GetAddressOf());
    const auto& mesh = command.mesh;
    context->IASetInputLayout(inputLayout.Get());
    context->IASetVertexBuffers(0, 1, mesh.vertices.GetAddressOf(), &mesh.stride, &mesh.offset);
    context->IASetIndexBuffer(mesh.indices.Get(), mesh.format, 0);
    context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);

    const auto step = command.step;
    const bool darkens = command.values.reflectivity < 1; // the reflection
    context->VSSetShader(vertexShader.Get(), nullptr, 0);
    context->PSSetShader(darkens ? surfaceShader.Get() : nullptr, nullptr, 0);
    context->RSSetState((step == COUNT ? inFront : plain)[GetFrontWinding(command.values)].Get());
    context->OMSetBlendState(darkens ? multiply.Get() : noColor.Get(), nullptr, ~0u);
    const bool ofMirror = step <= RESTORE, inside = command.depth > (ofMirror ? 1 : 0);
    const UINT8 value = getStencilAtDepth(step == ENTER && inside ? command.depth - 1 : command.depth);
    context->OMSetDepthStencilState(depthStates[step][inside ? IN_MIRROR : IN_MAIN_VIEW].Get(), value);

    auto* counter = counters.Begin(context, command.ticket, textureDesc.SampleDesc.Count);
    context->DrawIndexed(mesh.count, mesh.first, mesh.base);
    counters.End(context, counter);
    if (step != ENTER)
        return true;

    // What is marked now gets empty. Not in one draw: the mark needs the depth of the surface.
    const bool fills = command.values.color[3] > 0;
    context->VSSetShader(farVertexShader.Get(), nullptr, 0);
    context->PSSetShader(fills ? colorShader.Get() : nullptr, nullptr, 0);
    context->OMSetBlendState(fills ? withColor.Get() : noColor.Get(), nullptr, ~0u);
    context->OMSetDepthStencilState(clearState.Get(), getStencilAtDepth(command.depth));
    context->DrawIndexed(mesh.count, mesh.first, mesh.base);
    return true;
}

// The second one is only there with IssuePluginEventAndData, and never used.
void __stdcall OnMirrorEvent(int id, void*)
{
    if (!device)
        return;
    ComPtr<ID3D11DeviceContext> context;
    device->GetImmediateContext(&context);
    switch (id)
    {
    case COLLECT_COUNTS:
        counters.Collect(context.Get());
        break;
    case BEGIN_MIRRORS_TIME:
        timers.Open(context.Get(), MIRRORS_CLOCK);
        break;
    case END_MIRRORS_TIME:
        timers.Close(context.Get(), MIRRORS_CLOCK);
        break;
    case BEGIN_MAIN_CAMERA_TIME:
        timers.Open(context.Get(), MAIN_CAMERA_CLOCK);
        break;
    case END_MAIN_CAMERA_TIME:
        timers.Close(context.Get(), MAIN_CAMERA_CLOCK);
        break;
    default:
        if (id >= 0 && id < RING_SIZE)
            Draw(context.Get(), ring[id]);
    }
}
}

#define EXPORT extern "C" __declspec(dllexport)

EXPORT void* MirrorGetRenderEvent() { return (void*)&OnMirrorEvent; }
EXPORT int MirrorGetVersion() { return 3; } // same as in Native.cs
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

// Adds a part of a mesh for MirrorDraw: triangles, with positions of three floats at the offset in each vertex. Its buffers
// are kept until MirrorReleaseMesh. Returns -1 if they are not a vertex and an index buffer, -2 if they are too small.
EXPORT int MirrorAddMesh(ID3D11Resource* vertices, ID3D11Resource* indices, int stride, int offset, int vertexCount, int indexSize, int first, int count, int base)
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
        ++handle;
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
// height, reflectivity: the distance from the eye to the mirror's plane, and for RESTORE the share of the light that is
// reflected straight on.
// color: for ENTER.
// counter: -1, or for ENTER and COUNT, to have the visible pixels counted under that key, see CounterTake.
EXPORT int MirrorDraw(int mesh, const float* proj, const float* modelView, float height, float reflectivity, const float* color, Step step, int depth, int counter, INT64 key)
{
    if (mesh < 0 || mesh >= int(meshes.size()) || !meshes[mesh].vertices)
        return -1;
    const int index = nextCommand;
    nextCommand = (nextCommand + 1) % RING_SIZE;
    auto& command = ring[index];
    auto& values = command.values;
    std::copy_n(proj, std::size(values.proj), values.proj);
    std::copy_n(modelView, std::size(values.modelView), values.modelView);
    std::copy_n(color, std::size(values.color), values.color);
    values.height = height;
    values.reflectivity = reflectivity;
    command.mesh = meshes[mesh];
    command.step = step;
    command.depth = depth;
    command.ticket = counters.NewTicket(counter, key);
    return index;
}

// A counter of visible pixels, for one user. Returns -1 if there are too many.
EXPORT int CounterCreate() { return counters.Create(); }

// How many pixels were visible, a few frames ago. The oldest first. Returns 0 if there is no other.
EXPORT int CounterTake(int counter, INT64* key, int* pixels) { return counters.Take(counter, key, pixels); }

// The camera is somewhere else now: what was drawn until now is not counted. Other counters keep theirs.
EXPORT void CounterForget(int counter) { counters.Forget(counter); }

// GPU time in milliseconds of everything between the time events of a clock since the last call, and how many pairs that were.
EXPORT int MirrorTakeTime(int clock, float* ms) { return timers.Take(clock, ms); }
