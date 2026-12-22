// The test of the views inside mirrors, compared with random points of the boxes and of meshes on a real depth buffer with a stencil.
#define NOMINMAX
#include <d3d11.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <random>
#include <vector>
using Microsoft::WRL::ComPtr;

struct Box { float c[3], e[3]; };
struct View { float m[16]; int area[4], first, count, mark; float pixels, guard; };
struct Item { int instance, first, count, kind; };
struct Instance { float m[3][4]; };
struct Mesh { std::vector<float> triangles; int first, count, kind; }; // 9 for each
constexpr int MaxViews = 256, FirstViewEvent = 100000, EventsPerSlot = MaxViews + 1;

static int failures;
static void Expect(bool ok, const char* what) { if (!ok) { failures++; printf("FAIL %s\n", what); } }
template <class T> static T Get(HMODULE m, const char* n) { return (T)(void*)GetProcAddress(m, n); }

static const char* const code = R"(
cbuffer C : register(b0) { float4 corners[4]; };
float4 VS(uint id : SV_VertexID) : SV_Position { return corners[id]; }
#if SAMPLES > 1
Texture2DMS<float> d : register(t0); Texture2DMS<uint2> s : register(t1);
#define AT(t, p, i) t.Load(p, i)
#else
Texture2D<float> d : register(t0); Texture2D<uint2> s : register(t1);
#define AT(t, p, i) t.Load(int3(p, 0))
#endif
RWStructuredBuffer<float2> o : register(u0);
[numthreads(8, 8, 1)] void CS(uint3 p : SV_DispatchThreadID)
{
    uint w, h; o.GetDimensions(w, h);
    for (uint i = 0; i < SAMPLES; i++) if (p.x < WIDTH && p.y < HEIGHT) o[(p.y * WIDTH + p.x) * SAMPLES + i] = float2(AT(d, p.xy, i), AT(s, p.xy, i).y);
})";

// Turned and stretched, some of them mirrored.
static Instance Place(std::mt19937& rng, float x, float y, float z)
{
    auto rnd = [&](float a, float b) { return std::uniform_real_distribution<float>(a, b)(rng); };
    float q[4], l = 0; for (float& k : q) k = rnd(-1, 1), l += k * k; for (float& k : q) k /= std::sqrt(l);
    const float r[3][3] = {{1 - 2 * (q[1] * q[1] + q[2] * q[2]), 2 * (q[0] * q[1] - q[2] * q[3]), 2 * (q[0] * q[2] + q[1] * q[3])}, {2 * (q[0] * q[1] + q[2] * q[3]), 1 - 2 * (q[0] * q[0] + q[2] * q[2]), 2 * (q[1] * q[2] - q[0] * q[3])}, {2 * (q[0] * q[2] - q[1] * q[3]), 2 * (q[1] * q[2] + q[0] * q[3]), 1 - 2 * (q[0] * q[0] + q[1] * q[1])}};
    const float at[3] = {x, y, z}, size = std::exp(rnd(-2, 1)); Instance t;
    for (int k = 0; k < 3; k++) { const float s = size * rnd(.4f, 1.6f) * ((rng() % 5) ? 1.f : -1.f); for (int row = 0; row < 3; row++) t.m[row][k] = r[row][k] * s; t.m[k][3] = at[k]; }
    return t;
}
static void ToWorld(const Instance& t, const float* a, float* p) { for (int k = 0; k < 3; k++) p[k] = t.m[k][0] * a[0] + t.m[k][1] * a[1] + t.m[k][2] * a[2] + t.m[k][3]; }
static Box Around(const Mesh& mesh, const Instance& t)
{
    float lo[3]{1e9f, 1e9f, 1e9f}, hi[3]{-1e9f, -1e9f, -1e9f}, p[3]; for (size_t c = 0; c < mesh.triangles.size(); c += 3) { ToWorld(t, &mesh.triangles[c], p); for (int k = 0; k < 3; k++) { lo[k] = std::min(lo[k], p[k]); hi[k] = std::max(hi[k], p[k]); } }
    Box b; for (int k = 0; k < 3; k++) b.c[k] = (lo[k] + hi[k]) / 2, b.e[k] = (hi[k] - lo[k]) / 2; return b;
}
// The first ones are one on each triangle.
static void PointOn(const Mesh& mesh, const Instance& t, std::mt19937& rng, size_t q, float* p)
{
    std::uniform_real_distribution<float> rnd(0, 1); const size_t n = mesh.triangles.size() / 9; const float* a = &mesh.triangles[9 * (q < n ? q : rng() % n)]; float x = rnd(rng), y = rnd(rng), w[3]; if (x + y > 1) x = 1 - x, y = 1 - y;
    for (int k = 0; k < 3; k++) w[k] = a[k] + x * (a[3 + k] - a[k]) + y * (a[6 + k] - a[k]); ToWorld(t, w, p);
}

static float clipZ(const float* m, const float* p) { return m[2] * p[0] + m[6] * p[1] + m[10] * p[2] + p[2]; } // z - w along a direction

int main()
{
    auto lib = LoadLibraryA("CRC3D_Culling.dll");
    if (!lib) { puts("no dll"); return 1; }
    auto event = (void(__stdcall*)(int))Get<void* (*)()>(lib, "CullGetRenderEvent")();
    auto submit = Get<int (*)(const Box*, int, const float*, const void*, float, ID3D11Texture2D*, int)>(lib, "CullSubmit");
    auto submitViews = Get<int (*)(const Box*, const Item*, int, const Instance*, int, const View*, int, int)>(lib, "CullSubmitViews");
    auto read = Get<void (*)(int, ID3D11Buffer*, int, int, int, ID3D11Buffer*, int, const int*, int)>(lib, "ClusterRead"); auto take = Get<int (*)(int*, int*, int*, int*)>(lib, "ClusterTake");
    auto fetch = Get<int (*)(uint32_t*, int, int*, float*)>(lib, "CullFetch");
    auto error = Get<int (*)()>(lib, "CullTakeError"), viewError = Get<int (*)()>(lib, "CullTakeViewError");
    ComPtr<ID3D11Device> dev; ComPtr<ID3D11DeviceContext> ctx;
    if (FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &dev, nullptr, &ctx))) return 1;
    std::mt19937 rng(5); auto rnd = [&](float a, float b) { return std::uniform_real_distribution<float>(a, b)(rng); };
    std::vector<uint32_t> R(65536);
    auto wait = [&](int id) { int got = 0, is = -1; float ms; const auto start = std::chrono::steady_clock::now(); ctx->Flush();
        while (!got && std::chrono::steady_clock::now() - start < std::chrono::seconds(5)) { event(-1); got = fetch(R.data(), 65536, &is, &ms); } Expect(is == id, "which result"); return got; };
    {   // The library has to know the device.
        CD3D11_TEXTURE2D_DESC td(DXGI_FORMAT_R32_FLOAT, 64, 64, 1, 1, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET); ComPtr<ID3D11Texture2D> t; dev->CreateTexture2D(&td, nullptr, &t);
        const Box b{{0, 0, -5}, {1, 1, 1}}; float I[16]{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1}; event(submit(&b, 1, I, nullptr, 0, t.Get(), 1)); wait(1);
    }
    std::vector<Mesh> meshes(60); long partCount = 0;
    {   // Rooms, walls and heaps of bent sheets, in all formats that are read.
        for (int id = 0; id < (int)meshes.size(); id++)
        {
            auto& mesh = meshes[id]; const bool half = id % 3 == 1; const int indexSize = (id % 2) ? 2 : 4, stride = half ? 20 : 28, offset = (id % 4 == 3) ? 8 : 0; std::vector<uint8_t> vertices; std::vector<uint32_t> indices; int ranges[6]{0, 0, 0, 0, 0, 5};
            auto vertex = [&](const float* p) { const size_t at = vertices.size(); vertices.resize(at + stride); if (!half) { memcpy(&vertices[at + offset], p, 12); return; }
                for (int k = 0; k < 3; k++) { uint32_t bits; memcpy(&bits, p + k, 4); const int e = int(bits >> 23 & 255) - 112; const uint16_t h = uint16_t((bits >> 16 & 0x8000) | (e > 0 ? e << 10 | (bits >> 13 & 1023) : 0)); memcpy(&vertices[at + offset + 2 * k], &h, 2); } };
            const int sheets = id < 20 ? 1 + id % 8 : 6 + id, n = id < 20 ? 1 + id % 2 : 3 + id % 9;
            for (int s = 0; s < sheets; s++)
            {
                if (s == (sheets + 1) / 2) { ranges[1] = ranges[3] = (int)indices.size(); } // the second submesh counts from vertex 5
                float o[3], u[3], v[3], w[3]; for (int k = 0; k < 3; k++) { o[k] = rnd(-4, 4); u[k] = rnd(-3, 3); v[k] = rnd(-3, 3); w[k] = rnd(-.3f, .3f); } const uint32_t base = uint32_t(vertices.size() / stride);
                for (int y = 0; y <= n; y++) for (int x = 0; x <= n; x++) { float p[3]; const float bend = std::sin(x * 1.3f) * std::cos(y * .9f); for (int k = 0; k < 3; k++) p[k] = o[k] + u[k] * x / n + v[k] * y / n + w[k] * bend; vertex(p); }
                const uint32_t back = ranges[1] ? 5 : 0; for (int y = 0; y < n; y++) for (int x = 0; x < n; x++) { const uint32_t a = base + y * (n + 1) + x, b = a + n + 1; for (uint32_t i : {a, a + 1, b, b, a + 1, b + 1}) indices.push_back(i - back); }
            }
            if (!ranges[1]) ranges[1] = ranges[3] = (int)indices.size(); ranges[4] = (int)indices.size() - ranges[3];

            for (int r = 0; r < 2; r++) for (int i = 0; i < ranges[3 * r + 1]; i++) { const auto* p = &vertices[size_t(indices[ranges[3 * r] + i] + ranges[3 * r + 2]) * stride + offset];
                for (int k = 0; k < 3; k++) { float f; if (half) { uint16_t h; memcpy(&h, p + 2 * k, 2); const uint32_t bits = uint32_t(h & 0x8000) << 16 | ((h & 0x7FFF) ? uint32_t((h & 0x7FFF) + (112 << 10)) << 13 : 0); memcpy(&f, &bits, 4); } else memcpy(&f, p + 4 * k, 4); mesh.triangles.push_back(f); } }
            std::vector<uint16_t> narrow; for (uint32_t i : indices) narrow.push_back((uint16_t)i); const void* data = indexSize == 2 ? (void*)narrow.data() : (void*)indices.data();
            CD3D11_BUFFER_DESC vd((UINT)vertices.size(), D3D11_BIND_VERTEX_BUFFER, (id % 5) ? D3D11_USAGE_DEFAULT : D3D11_USAGE_IMMUTABLE), xd(UINT(indices.size() * indexSize), D3D11_BIND_INDEX_BUFFER); const D3D11_SUBRESOURCE_DATA v0{vertices.data()}, x0{data};
            ComPtr<ID3D11Buffer> vb, xb; dev->CreateBuffer(&vd, &v0, &vb); dev->CreateBuffer(&xd, &x0, &xb); read(id, vb.Get(), stride, offset, half, xb.Get(), indexSize, ranges, 2);
            if (id == 7) { ranges[1] = 1 << 30; read(1000, vb.Get(), stride, offset, half, xb.Get(), indexSize, ranges, 2); } // more than there is
        }
        const auto start = std::chrono::steady_clock::now(); int got = 0, bad = 0;
        while (got + bad < (int)meshes.size() + 1 && std::chrono::steady_clock::now() - start < std::chrono::seconds(10)) { event(-1); ctx->Flush(); int id, first, count, kind; while (take(&id, &first, &count, &kind)) if (id == 1000) { bad++; Expect(!count && !kind, "indices beyond the end"); } else {
            auto& mesh = meshes[id]; got++; mesh.first = first; mesh.count = count; mesh.kind = kind; partCount += count; const int triangles = int(mesh.triangles.size() / 9); Expect(kind == (triangles <= 64 ? 2 : 1) && count == (kind == 2 ? triangles : (triangles + 31) / 32), "parts of a mesh"); } }
        Expect(got == (int)meshes.size() && bad == 1, "all meshes read");
        // A mesh as large as the island of the game.
        std::vector<float> large(9 * 100000); for (int i = 0; i < 100000; i++) { const float x = rnd(-300, 300), y = rnd(-300, 300); for (int k = 0; k < 3; k++) { large[9 * i + 3 * k] = x + rnd(-1, 1); large[9 * i + 3 * k + 1] = rnd(0, 9); large[9 * i + 3 * k + 2] = y + rnd(-1, 1); } } std::vector<uint32_t> order(300000); for (uint32_t i = 0; i < 300000; i++) order[i] = i;
        CD3D11_BUFFER_DESC vd(UINT(large.size() * 4), D3D11_BIND_VERTEX_BUFFER), xd(1200000, D3D11_BIND_INDEX_BUFFER); const D3D11_SUBRESOURCE_DATA v0{large.data()}, x0{order.data()}; ComPtr<ID3D11Buffer> vb, xb; dev->CreateBuffer(&vd, &v0, &vb); dev->CreateBuffer(&xd, &x0, &xb); const int range[3]{0, 300000, 0}; read(2000, vb.Get(), 12, 0, 0, xb.Get(), 4, range, 1);
        const auto begin = std::chrono::steady_clock::now(); double most = 0; int id = 0, first, count, kind; while (!take(&id, &first, &count, &kind) && std::chrono::steady_clock::now() - begin < std::chrono::seconds(10)) { const auto a = std::chrono::steady_clock::now(); event(-1); most = std::max(most, std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - a).count()); ctx->Flush(); }
        printf("meshes: %d read, %ld parts | one with 100000 triangles: %d parts after %.0f ms, render thread at most %.2f ms at once\n", got, partCount, count, std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - begin).count(), most); Expect(id == 2000 && count == 3125, "large mesh");
    }
    long total = 0, hidden = 0, covered = 0, wrong = 0, crossing = 0, crossingHidden = 0, tooSmall = 0, objects = 0, unseen = 0, byBox = 0, byParts = 0, wrongParts = 0;
    for (int run = 0; run < 16; run++)
    {
        const int W = run % 3 == 2 ? 1366 : 1280, H = run % 3 == 2 ? 767 : 720, samples = run % 8 == 7 ? 8 : run % 8 == 5 ? 2 : run % 4 == 3 ? 1 : 4, V = 3; const float t = 1 / std::tan(.6f);
        char size[3][16]; sprintf_s(size[0], "%d", W); sprintf_s(size[1], "%d", H); sprintf_s(size[2], "%d", samples);
        const D3D_SHADER_MACRO macros[] = {{"WIDTH", size[0]}, {"HEIGHT", size[1]}, {"SAMPLES", size[2]}, {}};
        ComPtr<ID3DBlob> vb, cb, message; if (FAILED(D3DCompile(code, strlen(code), nullptr, macros, nullptr, "VS", "vs_5_0", 0, 0, &vb, &message)) || FAILED(D3DCompile(code, strlen(code), nullptr, macros, nullptr, "CS", "cs_5_0", 0, 0, &cb, &message))) { puts((char*)message->GetBufferPointer()); return 1; }
        ComPtr<ID3D11VertexShader> vs; ComPtr<ID3D11ComputeShader> cs; dev->CreateVertexShader(vb->GetBufferPointer(), vb->GetBufferSize(), nullptr, &vs); dev->CreateComputeShader(cb->GetBufferPointer(), cb->GetBufferSize(), nullptr, &cs);
        CD3D11_TEXTURE2D_DESC td(DXGI_FORMAT_R32G8X24_TYPELESS, W, H, 1, 1, D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_DEFAULT, 0, samples);
        ComPtr<ID3D11Texture2D> tex; dev->CreateTexture2D(&td, nullptr, &tex); const bool ms = samples > 1;
        CD3D11_DEPTH_STENCIL_VIEW_DESC dd(ms ? D3D11_DSV_DIMENSION_TEXTURE2DMS : D3D11_DSV_DIMENSION_TEXTURE2D, DXGI_FORMAT_D32_FLOAT_S8X24_UINT); ComPtr<ID3D11DepthStencilView> dsv; dev->CreateDepthStencilView(tex.Get(), &dd, &dsv);
        const auto dim = ms ? D3D11_SRV_DIMENSION_TEXTURE2DMS : D3D11_SRV_DIMENSION_TEXTURE2D; CD3D11_SHADER_RESOURCE_VIEW_DESC a(dim, DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS, 0, 1), b(dim, DXGI_FORMAT_X32_TYPELESS_G8X24_UINT, 0, 1);
        ComPtr<ID3D11ShaderResourceView> srv[2]; dev->CreateShaderResourceView(tex.Get(), &a, &srv[0]); dev->CreateShaderResourceView(tex.Get(), &b, &srv[1]);
        const UINT count = W * H * samples; CD3D11_BUFFER_DESC od(count * 8, D3D11_BIND_UNORDERED_ACCESS, D3D11_USAGE_DEFAULT, 0, D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, 8), sd(count * 8, 0, D3D11_USAGE_STAGING, D3D11_CPU_ACCESS_READ), cd(64, D3D11_BIND_CONSTANT_BUFFER);
        ComPtr<ID3D11Buffer> out, stage, constants; dev->CreateBuffer(&od, nullptr, &out); dev->CreateBuffer(&sd, nullptr, &stage); dev->CreateBuffer(&cd, nullptr, &constants); ComPtr<ID3D11UnorderedAccessView> uav; dev->CreateUnorderedAccessView(out.Get(), nullptr, &uav);
        CD3D11_RASTERIZER_DESC rd(D3D11_DEFAULT); rd.CullMode = D3D11_CULL_NONE; rd.MultisampleEnable = ms; ComPtr<ID3D11RasterizerState> rs; dev->CreateRasterizerState(&rd, &rs);
        CD3D11_DEPTH_STENCIL_DESC sdd(D3D11_DEFAULT); sdd.DepthFunc = D3D11_COMPARISON_GREATER; sdd.StencilEnable = TRUE; sdd.FrontFace.StencilFunc = sdd.BackFace.StencilFunc = D3D11_COMPARISON_EQUAL; ComPtr<ID3D11DepthStencilState> solid, marking; dev->CreateDepthStencilState(&sdd, &solid);
        sdd.DepthFunc = D3D11_COMPARISON_ALWAYS; sdd.FrontFace.StencilFunc = sdd.BackFace.StencilFunc = D3D11_COMPARISON_ALWAYS; sdd.FrontFace.StencilPassOp = sdd.BackFace.StencilPassOp = D3D11_STENCIL_OP_REPLACE; dev->CreateDepthStencilState(&sdd, &marking);
        ctx->ClearDepthStencilView(dsv.Get(), D3D11_CLEAR_DEPTH | D3D11_CLEAR_STENCIL, 0, 0); ctx->OMSetRenderTargets(0, nullptr, dsv.Get()); ctx->RSSetState(rs.Get()); const CD3D11_VIEWPORT vp(0.f, 0.f, (float)W, (float)H); ctx->RSSetViewports(1, &vp);
        ctx->VSSetShader(vs.Get(), nullptr, 0); ctx->PSSetShader(nullptr, nullptr, 0); ctx->VSSetConstantBuffers(0, 1, constants.GetAddressOf()); ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
        auto quad = [&](const float (&p)[4][4], ID3D11DepthStencilState* state, int ref) { ctx->UpdateSubresource(constants.Get(), 0, nullptr, p, 0, 0); ctx->OMSetDepthStencilState(state, ref); ctx->Draw(4, 0); };

        View views[V]{}; float plane[V][4], P[V][16]; std::vector<Box> boxes; std::vector<Item> items; std::vector<Instance> instances; std::vector<int> meshOf; constexpr int Plain = 3000, Objects = 600;
        for (int v = 0; v < V; v++)
        {   // A mirror in front of the eye, that looks along -z. It is the near plane: z = w on it, and less behind it.
            float* q = plane[v]; q[0] = rnd(-.7f, .7f); q[1] = rnd(-.3f, .3f); q[2] = -1; const float l = std::sqrt(q[0] * q[0] + q[1] * q[1] + 1); for (int k = 0; k < 3; k++) q[k] /= l; q[3] = -rnd(1, 8);
            const float px = t * H / W, most = (std::abs(q[0]) / px + std::abs(q[1]) / t - q[2]) * 1.02f, k = 1 / most; // distance from the plane for each unit of w
            float* m = P[v]; memset(m, 0, 64); m[0] = px; m[5] = t; m[11] = -1; m[2] = -k * q[0]; m[6] = -k * q[1]; m[10] = -1 - k * q[2]; m[14] = -k * q[3];
            auto clip = [&](const float* p, float* c) { c[0] = m[0] * p[0]; c[1] = m[5] * p[1]; c[2] = m[2] * p[0] + m[6] * p[1] + m[10] * p[2] + m[14]; c[3] = -p[2]; };
            memcpy(views[v].m, m, 64); views[v].mark = 128 + v; views[v].pixels = 0;
            const float facing = clipZ(m, q) > 0 ? -1.f : 1.f; // which way is in front of it
            // Its marked part, a slanted shape within its third of the screen.
            const float x0 = -1 + 2.f * v / V, x1 = x0 + 2.f / V; float shape[4][4]; const float reach = run ? 1.f : 0.f, left = x0 + reach * rnd(0, .2f), right = x1 - reach * rnd(0, .2f), low = -1 + reach * rnd(0, .8f), high = 1 - reach * rnd(0, .8f); // up to the edge in the first run
            const float s[4][2] = {{left, low}, {right, low + rnd(-.1f, .1f)}, {left, high}, {right, high + rnd(-.1f, .1f)}}; float lx = 1, hx = -1, ly = 1, hy = -1;
            for (int i = 0; i < 4; i++) { shape[i][0] = s[i][0]; shape[i][1] = std::clamp(s[i][1], -1.f, 1.f); shape[i][2] = 0; shape[i][3] = 1; lx = std::min(lx, shape[i][0]); hx = std::max(hx, shape[i][0]); ly = std::min(ly, shape[i][1]); hy = std::max(hy, shape[i][1]); }
            quad(shape, marking.Get(), 128 + v);
            views[v].area[0] = int((lx + 1) / 2 * W) - 1; views[v].area[1] = int((1 - hy) / 2 * H) - 1; views[v].area[2] = int((hx + 1) / 2 * W) + 1; views[v].area[3] = int((1 - ly) / 2 * H) + 1;
            for (int i = 0; i < 14; i++)
            {   // walls at an angle
                const float d = -q[3] + rnd(.5f, 30), w = rnd(.1f, .6f) * d, h = rnd(.1f, .8f) * d, x = rnd(x0, x1) / px * d, y = rnd(-1, 1) / t * d, turn = rnd(-1, 1); float c[4][4];
                for (int j = 0; j < 4; j++) { const float sx = j & 1 ? w : -w, p[3] = {x + sx * std::cos(turn), y + (j & 2 ? h : -h), -d + sx * std::sin(turn)}; clip(p, c[j]); }
                quad(c, solid.Get(), 128 + v);
            }
            views[v].first = (int)boxes.size(); views[v].count = Plain + Objects; views[v].guard = 1;
            for (int i = 0; i < 3000; i++) { const float d = rnd(-3, 45); const float e = (i % 4) ? 0.f : 2.f; boxes.push_back({{rnd(-1.4f, 1.4f) * std::abs(d), rnd(-1, 1) * std::abs(d), -d}, {std::exp(rnd(-3, 1 + e)), std::exp(rnd(-3, 1 + e)), std::exp(rnd(-3, 1 + e))}}); items.push_back({}); meshOf.push_back(-1); }
            for (int i = 0; i < Objects; i++)
            {
                const int id = int(rng() % meshes.size()); const float d = rnd(-3, 45); Instance placed = Place(rng, rnd(-1.4f, 1.4f) * std::abs(d), rnd(-1, 1) * std::abs(d), -d);
                if (i % 10 == 1)
                {   // Flat on the mirror, up to 2 cm in front of it: x and y of the mesh along the mirror, z almost gone.
                    const float side = rnd(x0, x1) / px, up = rnd(-.6f, .6f) / t, away = -q[3] / (-q[2] - q[0] * side - q[1] * up), along[3] = {-q[2], 0, q[0]}, across[3] = {q[1] * along[2], q[2] * along[0] - q[0] * along[2], -q[1] * along[0]}, at[3] = {side * away, up * away, -away}, gap = rnd(.001f, .02f), scale = rnd(.02f, .2f);
                    for (int row = 0; row < 3; row++) { placed.m[row][0] = along[row] * scale; placed.m[row][1] = across[row] * scale; placed.m[row][2] = q[row] * 1e-5f; placed.m[row][3] = at[row] + q[row] * gap * facing; }
                }
                boxes.push_back(Around(meshes[id], placed)); items.push_back({(int)instances.size(), meshes[id].first, meshes[id].count, meshes[id].kind}); instances.push_back(placed); meshOf.push_back(id);
                if (i % 10 < 2) // These are really there, and may not hide themselves.
                    for (size_t c = 0; c < std::min<size_t>(meshes[id].triangles.size(), 9 * 300); c += 9) { float p[4][4]; for (int corner = 0; corner < 4; corner++) { float world[3]; ToWorld(placed, &meshes[id].triangles[c + 3 * std::min(corner, 2)], world); clip(world, p[corner]); } quad(p, solid.Get(), 128 + v); }
            }
        }
        const int slot = submitViews(boxes.data(), items.data(), (int)boxes.size(), instances.data(), (int)instances.size(), views, V, run + 2); Expect(slot >= 0, "submit views");
        for (int v = V - 1; v >= 0; v--) event(FirstViewEvent + slot * EventsPerSlot + v); // in any order
        event(FirstViewEvent + slot * EventsPerSlot + MaxViews);
        ComPtr<ID3D11DepthStencilView> still; ctx->OMGetRenderTargets(0, nullptr, &still); Expect(still == dsv, "state restored");
        Expect(wait(run + 2) == (int)boxes.size(), "result count"); if (int e = viewError()) { printf("view error %d\n", e); failures++; } if (int e = error()) { printf("error %d\n", e); failures++; }

        ctx->OMSetRenderTargets(0, nullptr, nullptr); ID3D11ShaderResourceView* reads[] = {srv[0].Get(), srv[1].Get()}; ctx->CSSetShader(cs.Get(), nullptr, 0); ctx->CSSetShaderResources(0, 2, reads); ctx->CSSetUnorderedAccessViews(0, 1, uav.GetAddressOf(), nullptr); ctx->Dispatch((W + 7) / 8, (H + 7) / 8, 1);
        ID3D11ShaderResourceView* none[2]{}; ID3D11UnorderedAccessView* noWrite = nullptr; ctx->CSSetShaderResources(0, 2, none); ctx->CSSetUnorderedAccessViews(0, 1, &noWrite, nullptr); ctx->CopyResource(stage.Get(), out.Get());
        D3D11_MAPPED_SUBRESOURCE map; ctx->Map(stage.Get(), 0, D3D11_MAP_READ, 0, &map); const float* S = (const float*)map.pData;
        auto isVisible = [&](int v, const float* p) { const float* m = P[v]; const float cx = m[0] * p[0], cy = m[5] * p[1], cz = m[2] * p[0] + m[6] * p[1] + m[10] * p[2] + m[14], cw = -p[2]; if (cz > cw || cw < 1e-2f || std::abs(cx) >= cw || std::abs(cy) >= cw) return false;
            const int x = std::min(int((cx / cw + 1) / 2 * W), W - 1), y = std::min(int((1 - cy / cw) / 2 * H), H - 1); const float* at = S + 2 * (size_t(y) * W + x) * samples; for (int k = 0; k < samples; k++) if (at[2 * k + 1] == 128 + v && cz / cw > at[2 * k]) return true; return false; };
        for (int v = 0; v < V; v++) for (int i = views[v].first; i < views[v].first + views[v].count; i++)
        {
            if (meshOf[i] >= 0)
            {   // The same with points on its triangles.
                bool visible = false; for (int q = 0; q < 1500 && !visible; q++) { float p[3]; PointOn(meshes[meshOf[i]], instances[items[i].instance], rng, q, p); visible = isVisible(v, p); }
                const bool inView = (R[i] & 3) == 1, shown = inView && (R[i] & 64); objects++; unseen += !visible && (R[i] & 3) != 3; byBox += (R[i] & 3) == 2; byParts += inView && !shown; wrongParts += visible && !shown; continue;
            }
            const Box& box = boxes[i]; const float* m = P[v]; const uint32_t state = R[i] & 3; bool front = false, behind = false, seen = false;
            for (int q = 0; q < 400 && !seen; q++)
            {   // points on its surface, the first ones are the corners
                float p[3]; const int face = q % 3; for (int k = 0; k < 3; k++) p[k] = box.c[k] + (q < 8 ? (q >> k & 1 ? 1.f : -1.f) : k == face ? (q & 8 ? 1.f : -1.f) : rnd(-1, 1)) * box.e[k];
                const float cz = m[2] * p[0] + m[6] * p[1] + m[10] * p[2] + m[14], cw = -p[2];
                (cz <= cw ? front : behind) = true;
                seen |= isVisible(v, p);
            }
            total++; hidden += state == 2; wrong += seen && state != 1; covered += !seen;
            if (front && behind) { crossing++; crossingHidden += state == 2; }
        }
        ctx->Unmap(stage.Get(), 0);
        if (run == 0)
        {   // Small ones are marked, but only those that would be visible.
            const auto before = R; for (auto& v : views) v.pixels = 150; ctx->OMSetRenderTargets(0, nullptr, dsv.Get()); const int again = submitViews(boxes.data(), items.data(), (int)boxes.size(), instances.data(), (int)instances.size(), views, V, 1000);
            for (int v = 0; v <= V; v++) event(FirstViewEvent + again * EventsPerSlot + (v < V ? v : MaxViews)); wait(1000); bool ok = true;
            for (size_t i = 0; i < boxes.size(); i++) if (meshOf[i] >= 0) continue; else if (R[i] & 16) { tooSmall++; ok &= (R[i] & 3) == 2 && (before[i] & 3) == 1; } else ok &= R[i] == before[i]; Expect(ok && tooSmall > 50, "too small");
            // While the camera turns, what is just beside the screen is shown as well.
            for (auto& v : views) v.pixels = 0, v.guard = 1.3f; const int third = submitViews(boxes.data(), items.data(), (int)boxes.size(), instances.data(), (int)instances.size(), views, V, 1001); for (int v = 0; v <= V; v++) event(FirstViewEvent + third * EventsPerSlot + (v < V ? v : MaxViews)); wait(1001); int more = 0, lost = 0;
            for (size_t i = 0; i < boxes.size(); i++) { const bool was = (before[i] & 3) == 1 && (meshOf[i] < 0 || before[i] & 64), is = (R[i] & 3) == 1 && (meshOf[i] < 0 || R[i] & 64); more += is && !was; lost += was && !is; } printf("turning: %d more shown, %d fewer\n", more, lost); Expect(more > 20 && !lost, "turning");
        }
    }
    printf("views: %ld boxes, no visible point found on %ld, hidden %ld, wrongly %ld | cut by the mirror %ld, of those hidden %ld | too small %ld\n", total, covered, hidden, wrong, crossing, crossingHidden, tooSmall);
    printf("objects: %ld, no visible point found on %ld, hidden by box %ld, by parts %ld more, wrongly %ld\n", objects, unseen, byBox, byParts, wrongParts); Expect(!wrongParts && byParts > (unseen - byBox) / 3, "objects");
    Expect(!wrong && hidden > total / 5 && crossingHidden > 100, "views");
    {   // What it costs, with the size and format of the game.
        CD3D11_TEXTURE2D_DESC td(DXGI_FORMAT_R32G8X24_TYPELESS, 2560, 1440, 1, 1, D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_DEFAULT, 0, 4); ComPtr<ID3D11Texture2D> tex; dev->CreateTexture2D(&td, nullptr, &tex);
        CD3D11_DEPTH_STENCIL_VIEW_DESC dd(D3D11_DSV_DIMENSION_TEXTURE2DMS, DXGI_FORMAT_D32_FLOAT_S8X24_UINT); ComPtr<ID3D11DepthStencilView> dsv; dev->CreateDepthStencilView(tex.Get(), &dd, &dsv); ctx->ClearDepthStencilView(dsv.Get(), D3D11_CLEAR_DEPTH | D3D11_CLEAR_STENCIL, .01f, 128); ctx->OMSetRenderTargets(0, nullptr, dsv.Get());
        CD3D11_QUERY_DESC jd(D3D11_QUERY_TIMESTAMP_DISJOINT), qd(D3D11_QUERY_TIMESTAMP); ComPtr<ID3D11Query> disjoint, begin, end; dev->CreateQuery(&jd, &disjoint); dev->CreateQuery(&qd, &begin); dev->CreateQuery(&qd, &end);
        auto measure = [&](int V, int each, float share, int parts) { std::vector<double> all; std::vector<Box> boxes(size_t(V) * each); for (auto& b : boxes) b = {{rnd(-9, 9), rnd(-5, 5), rnd(-30, -3)}, {.3f, .3f, .3f}}; std::vector<View> views(V); std::vector<Item> items; std::vector<Instance> instances; for (auto& b : boxes) { Instance t{}; for (int k = 0; k < 3; k++) t.m[k][k] = .05f, t.m[k][3] = b.c[k]; t.m[2][3] = -200; if (parts) items.push_back({(int)instances.size(), 0, parts, 1}); instances.push_back(t); }
            float scale = std::sqrt(share);
            for (int v = 0; v < V; v++, scale *= .77f) { View& w = views[v]; w = {}; w.m[0] = .8f; w.m[5] = 1.4f; w.m[11] = -1; w.m[14] = .1f; w.area[0] = 100; w.area[1] = 100; w.area[2] = 100 + int(2400 * scale); w.area[3] = 100 + int(1300 * scale); w.first = v * each; w.count = each; w.mark = 128; }
            for (int r = 0; r < 40; r++) { const int slot = submitViews(boxes.data(), parts ? items.data() : nullptr, (int)boxes.size(), instances.data(), (int)instances.size(), views.data(), V, 5000 + r); ctx->Begin(disjoint.Get()); ctx->End(begin.Get()); for (int v = 0; v <= V; v++) event(FirstViewEvent + slot * EventsPerSlot + (v < V ? v : MaxViews)); ctx->End(end.Get()); ctx->End(disjoint.Get()); wait(5000 + r);
                D3D11_QUERY_DATA_TIMESTAMP_DISJOINT j; UINT64 x = 0, y = 0; while (ctx->GetData(disjoint.Get(), &j, sizeof j, 0) != S_OK); while (ctx->GetData(begin.Get(), &x, 8, 0) != S_OK); while (ctx->GetData(end.Get(), &y, 8, 0) != S_OK); if (!j.Disjoint) all.push_back(1000. * (y - x) / j.Frequency); }
            std::sort(all.begin(), all.end()); printf("cost: %2d views with %5d boxes of %4d parts each, the first with %2.0f %% of the screen: GPU %.3f ms\n", V, each, parts, share * 100, all[all.size() / 2]); };
        puts("(the first three only wake the GPU up)");
        for (int parts : {0, 0, 50, 200}) { measure(1, 100, .44f, parts); measure(8, 100, .44f, parts); measure(32, 100, .44f, parts); }
    }
    {   // The search on the CPU has to give the same as the slow way.
        auto group = Get<void (*)(const Box*, int)>(lib, "CullGroup"); auto find = Get<int (*)(const Box*, int, const float*, int, int*)>(lib, "CullFindInView"); auto slow = Get<int (*)(const Box*, const uint8_t*, int, const float*, int, const void*, int*)>(lib, "CullFindInside");
        std::vector<Box> boxes(30011); const std::vector<uint8_t> modes(boxes.size(), 1); std::vector<int> x(boxes.size()), y(boxes.size()); float c[3]{}; for (size_t i = 0; i < boxes.size(); i++) { if (i % 90 == 0) for (float& k : c) k = rnd(-100, 100); for (int k = 0; k < 3; k++) boxes[i].c[k] = c[k] + rnd(-6, 6), boxes[i].e[k] = rnd(.05f, 2); }
        double ms[2]{}; int differ = 0, sum = 0; LARGE_INTEGER a, b, f; QueryPerformanceFrequency(&f); QueryPerformanceCounter(&a); group(boxes.data(), (int)boxes.size()); QueryPerformanceCounter(&b); ms[0] = 1000. * (b.QuadPart - a.QuadPart) / f.QuadPart;
        for (int r = 0; r < 50; r++) { float planes[10][4]; for (auto& p : planes) { float l = 0; for (int k = 0; k < 3; k++) p[k] = rnd(-1, 1), l += p[k] * p[k]; for (int k = 0; k < 3; k++) p[k] /= std::sqrt(l) + 1e-6f; p[3] = rnd(5, 30); }
            QueryPerformanceCounter(&a); const int n = find(boxes.data(), (int)boxes.size(), planes[0], 10, x.data()); QueryPerformanceCounter(&b); ms[1] += 1000. * (b.QuadPart - a.QuadPart) / f.QuadPart; const int m = slow(boxes.data(), modes.data(), (int)boxes.size(), planes[0], 10, nullptr, y.data()); sum += n; differ += n < m || !std::includes(x.begin(), x.begin() + n, y.begin(), y.begin() + m) || n > m + 5; }
        printf("search: %d boxes found on average, wrong %d | CPU %.3f ms once, %.3f ms for each view\n", sum / 50, differ, ms[0], ms[1] / 50); Expect(!differ && sum > 1000, "search");
    }
    printf(failures ? "FAILED %d\n" : "ALL PASSED\n", failures);
    return failures != 0;
}
