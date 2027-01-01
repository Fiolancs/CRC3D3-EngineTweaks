// Checks the DLL outside the game: counted pixels, and GPU time.
#define NOMINMAX
#include "../../src/Common/NativeEnums.cs"

#include <d3d11.h>
#include <d3dcompiler.h>
#include <wrl/client.h>

#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <map>
#include <thread>

using Microsoft::WRL::ComPtr;

namespace
{
constexpr int SIZE = 256; // of the target
// One triangle over the whole viewport.
constexpr char VERTEX_SHADER[] = "float4 main(uint id : SV_VertexID) : SV_Position { return float4(id == 2 ? 3 : -1, id == 1 ? 3 : -1, 0.5, 1); }";

int failures;
ComPtr<ID3D11Device> device;
ComPtr<ID3D11DeviceContext> context;

void(__stdcall* onEvent)(int, void*);
int (*create)(ID3D11Resource*);
int (*takeTime)(int, float*);
int (*newCounter)();
int (*prepare)(int, long long, int);
int (*take)(int, long long*, int*);
void (*forget)(int);

void Expect(bool ok, const char* what)
{
    if (ok)
        return;
    ++failures;
    printf("FAIL %s\n", what);
}

template <class Function>
bool Load(HMODULE library, const char* name, Function& function)
{
    function = Function(GetProcAddress(library, name));
    if (!function)
        printf("no %s in the DLL\n", name);
    return function;
}

bool LoadDll()
{
    const HMODULE library = LoadLibraryA("CRC3D_Mirrors.dll");
    void* (*getEvent)();
    if (!library || !Load(library, "MirrorGetRenderEvent", getEvent))
        return false;
    onEvent = decltype(onEvent)(getEvent());
    return Load(library, "MirrorCreate", create) && Load(library, "MirrorTakeTime", takeTime) && Load(library, "CounterCreate", newCounter)
        && Load(library, "CounterPrepare", prepare) && Load(library, "CounterTake", take) && Load(library, "CounterForget", forget);
}

void Event(PluginEvent id, int data = 0) { onEvent(id, reinterpret_cast<void*>(std::intptr_t(data))); }

// Repeats it until it returns true, but not forever.
template <class Done>
void WaitUntil(Done done)
{
    const auto start = std::chrono::steady_clock::now();
    while (!done() && std::chrono::steady_clock::now() - start < std::chrono::seconds(5))
    {
        context->Flush();
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
}

void Bind(UINT samples)
{
    const CD3D11_TEXTURE2D_DESC desc(DXGI_FORMAT_D32_FLOAT, SIZE, SIZE, 1, 1, D3D11_BIND_DEPTH_STENCIL, D3D11_USAGE_DEFAULT, 0, samples);
    ComPtr<ID3D11Texture2D> depth;
    ComPtr<ID3D11DepthStencilView> view;
    device->CreateTexture2D(&desc, nullptr, &depth);
    device->CreateDepthStencilView(depth.Get(), nullptr, &view);
    context->ClearDepthStencilView(view.Get(), D3D11_CLEAR_DEPTH, 1, 0);
    context->OMSetRenderTargets(0, nullptr, view.Get());
}

// From the top left corner. Smaller depths are in front.
void Draw(int width, int height, float depth)
{
    const CD3D11_VIEWPORT viewport(0.f, 0.f, float(width), float(height), depth, depth);
    context->RSSetViewports(1, &viewport);
    context->Draw(3, 0);
}

void Count(int counter, long long key, UINT samples, int width, int height)
{
    Event(BEGIN_COUNT, prepare(counter, key, samples));
    Draw(width, height, 0.5f);
    Event(END_COUNT);
}

// Adds what arrives to the counts, by key, until there are so many.
void Receive(int counter, std::map<long long, int>& counts, size_t enough)
{
    WaitUntil([&]
        {
        Event(COLLECT_COUNTS);
        long long key;
        int pixels;
        while (take(counter, &key, &pixels))
            counts[key] += pixels;
        return counts.size() >= enough; });
}

// Half of each is behind something, and what is drawn after a count doesn't belong to it.
void CheckCounts(int counter)
{
    for (const UINT samples : {1u, 2u, 4u, 8u})
    {
        constexpr int COUNT = 100;
        std::map<long long, int> counts;
        int wrong = 0;
        for (int i = 1; i <= COUNT; ++i)
        {
            Bind(samples);
            Draw(i, SIZE, 0.25f);
            Count(counter, i, samples, 2 * i, i);
            Draw(SIZE, SIZE, 0.1f);
        }
        Receive(counter, counts, COUNT);
        for (const auto& [key, pixels] : counts)
        {
            if (pixels == key * key)
                continue;
            if (wrong++ == 0)
                printf("the first wrong one: %d pixels counted instead of %lld\n", pixels, key * key);
        }
        printf("counts, MSAA %u: %zu of %d arrived, %d wrong\n", samples, counts.size(), COUNT, wrong);
        Expect(counts.size() == COUNT && !wrong, "counts");
    }
}

// Counts that are still on their way must not arrive, but those of another counter with the same key must.
void CheckForget(int counter, int other)
{
    Bind(1);
    Count(counter, 1, 1, 10, 10);
    Bind(1);
    Count(other, 1, 1, 20, 20);
    forget(counter);
    Bind(1);
    Count(counter, 2, 1, 30, 30);
    std::map<long long, int> counts, others;
    Receive(counter, counts, 1);
    Receive(other, others, 1);
    printf("forget: %d pixels from before, %d from after | another counter: %d\n", counts[1], counts[2], others[1]);
    Expect(counts[1] == 0 && counts[2] == 900 && others[1] == 400, "forget");
}

// The main camera's clock runs around that of the mirrors, and measures more.
void CheckClocks()
{
    const CD3D11_TEXTURE2D_DESC desc(DXGI_FORMAT_R16G16B16A16_FLOAT, 4096, 4096, 1, 1, D3D11_BIND_RENDER_TARGET);
    ComPtr<ID3D11Texture2D> from, to;
    device->CreateTexture2D(&desc, nullptr, &from);
    device->CreateTexture2D(&desc, nullptr, &to);
    const auto work = [&]
    { context->CopyResource(to.Get(), from.Get()); };
    float outerMs = 0, innerMs = 0;
    int outer = 0, inner = 0;
    WaitUntil([&]
        {
        Event(BEGIN_MAIN_CAMERA_TIME);
        work();
        Event(BEGIN_MIRRORS_TIME);
        work();
        Event(END_MIRRORS_TIME);
        work();
        Event(END_MAIN_CAMERA_TIME);
        float ms;
        outer += takeTime(MAIN_CAMERA_CLOCK, &ms);
        outerMs += ms;
        inner += takeTime(MIRRORS_CLOCK, &ms);
        innerMs += ms;
        return outer >= 20 && inner >= 20; });
    printf("clocks: %d outer, %.3f ms in all, %d inner, %.3f ms in all\n", outer, outerMs, inner, innerMs);
    Expect(outer >= 20 && inner >= 20 && innerMs > 0 && outerMs / outer > 2 * innerMs / inner, "clocks");
}
}

int main()
{
    if (!LoadDll())
    {
        puts("FAILED: could not load the DLL");
        return 1;
    }
    if (FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &context)))
    {
        puts("FAILED: no Direct3D 11");
        return 1;
    }
    ComPtr<ID3DBlob> code;
    ComPtr<ID3D11VertexShader> shader;
    ComPtr<ID3D11Texture2D> any;
    const CD3D11_TEXTURE2D_DESC desc(DXGI_FORMAT_R8G8B8A8_UNORM, 4, 4);
    if (FAILED(D3DCompile(VERTEX_SHADER, strlen(VERTEX_SHADER), nullptr, nullptr, nullptr, "main", "vs_5_0", 0, 0, &code, nullptr))
        || FAILED(device->CreateVertexShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &shader))
        || FAILED(device->CreateTexture2D(&desc, nullptr, &any)) || !create(any.Get()))
    {
        puts("FAILED: could not create the Direct3D objects");
        return 1;
    }
    context->VSSetShader(shader.Get(), nullptr, 0);
    context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);

    const int counter = newCounter(), other = newCounter();
    CheckCounts(counter);
    CheckForget(counter, other);
    CheckClocks();
    printf(failures ? "FAILED %d\n" : "ALL PASSED\n", failures);
    return failures != 0;
}
