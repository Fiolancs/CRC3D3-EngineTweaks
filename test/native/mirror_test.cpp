// Checks the mirror masks sample by sample, with and without MSAA, outside the game.
#define NOMINMAX
#include <d3d11.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <map>
#include <random>
#include <string>
#include <thread>
#include <vector>
using Microsoft::WRL::ComPtr;
static int failures;
static void Expect(bool ok, const char* what) { if (!ok) { failures++; printf("FAIL %s\n", what); } }
static ComPtr<ID3DBlob> Compile(const std::string& source, const char* target)
{
    ComPtr<ID3DBlob> code, errors;
    if (FAILED(D3DCompile(source.data(), source.size(), nullptr, nullptr, nullptr, "main", target, 0, 0, &code, &errors))) { puts(errors ? (char*)errors->GetBufferPointer() : "compile"); exit(1); }
    return code;
}

// Mirrors in mirrors, drawn in the order of StencilMirror.cs. Every view is also drawn alone, and what the image should
// be is put together from those, sample by sample.
using EventFunction = void(__stdcall*)(int);
using DrawFunction = int (*)(int, const float*, const float*, const float*, float, const float*, int, int, int, long long, void*, float);
struct Quad { float p[4][4]; uint32_t color; };
struct View { int depth = 0; uint32_t sky = 0; bool black = false; Quad mirror{}; int area[4]{}; std::vector<Quad> objects, late; std::vector<int> children; };

// The share of the light that a mirror reflects at a pixel, only from its direction and the pixel. The eye is at 0.
float Reflected(const float (*p)[4], const float* M, float x, float y, float r)
{
    const float a[3] = {p[1][0] - p[0][0], p[1][1] - p[0][1], p[1][2] - p[0][2]}, b[3] = {p[3][0] - p[0][0], p[3][1] - p[0][1], p[3][2] - p[0][2]};
    const float n[3] = {a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]}, d[3] = {x / M[0], y / M[5], -1};
    const float facing = std::abs(n[0] * d[0] + n[1] * d[1] + n[2] * d[2]) / std::sqrt((n[0] * n[0] + n[1] * n[1] + n[2] * n[2]) * (d[0] * d[0] + d[1] * d[1] + d[2] * d[2]));
    return r + (1 - r) * std::pow(1 - facing, 5.f);
}
void Rays(const float (*p)[4], float (*rays)[4])
{
    const float a[3] = {p[1][0] - p[0][0], p[1][1] - p[0][1], p[1][2] - p[0][2]}, b[3] = {p[3][0] - p[0][0], p[3][1] - p[0][1], p[3][2] - p[0][2]};
    const float n[3] = {a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]};
    const float height = std::abs(n[0] * p[0][0] + n[1] * p[0][1] + n[2] * p[0][2]) / std::sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]);
    for (int i = 0; i < 4; i++) { for (int k = 0; k < 3; k++) rays[i][k] = p[i][k]; rays[i][3] = height; }
}

// A mesh for the DLL. Its own space differs from the world, like in the game, so that the rounding does too.
struct Surface { std::vector<std::array<float, 3>> points; float world[3][4], area[4], height; }; // four points for each piece, in order around it
Surface SurfaceOf(const float (*p)[4])
{
    float rays[4][4]; Rays(p, rays); Surface s{{}, {{1, 0, 0, p[0][0]}, {0, 1, 0, p[0][1]}, {0, 0, 1, p[0][2]}}, {0, 0, 1, 1}, rays[0][3]};
    for (int i = 0; i < 4; i++) s.points.push_back({p[i][0] - p[0][0], p[i][1] - p[0][1], p[i][2] - p[0][2]});
    return s;
}
// Draws through buffers of all the layouts that a mesh can have, released before the DLL uses them.
struct Drawer
{
    ID3D11Device* dev; DrawFunction draw; int (*create)(ID3D11Resource*, ID3D11Resource*, int, int, int, int, int, int, int); void (*release)(int); int round = 0;
    int operator()(const Surface& s, const float* M, const float* color, int step, int depth, int counter, long long key, void* tint, float reflectivity)
    {
        const int kind = round++, offset = kind % 3 * 4, stride = 40 + kind % 2 * 8, base = kind % 5, size = kind % 4 == 3 ? 4 : 2; const int first = kind % 7, lead = kind % 6;
        std::vector<uint8_t> vertices((s.points.size() + lead + base) * stride, 0x7F), indices; auto index = [&](size_t i) { const uint32_t v = (uint32_t)i; indices.insert(indices.end(), (const uint8_t*)&v, (const uint8_t*)&v + size); };
        for (size_t i = 0; i < s.points.size(); i++) memcpy(&vertices[(i + lead + base) * stride + offset], s.points[i].data(), 12);
        for (int i = 0; i < first; i++) index(0);
        for (size_t i = 0; i < s.points.size(); i += 4) for (int k : {0, 1, 2, 0, 2, 3}) index(i + k + lead);
        const int count = int(s.points.size() / 4 * 6);
        CD3D11_BUFFER_DESC vd((UINT)vertices.size(), D3D11_BIND_VERTEX_BUFFER), id((UINT)indices.size(), D3D11_BIND_INDEX_BUFFER); const D3D11_SUBRESOURCE_DATA v{vertices.data()}, i{indices.data()}; ComPtr<ID3D11Buffer> vb, ib; dev->CreateBuffer(&vd, &v, &vb); dev->CreateBuffer(&id, &i, &ib);
        const int mesh = create(vb.Get(), ib.Get(), stride, offset, int(vertices.size() / stride), size, first, count, base); Expect(mesh >= 0, "mesh");
        float clip[4][4], eye[4][4]; // column by column. The eye is at 0
        for (int c = 0; c < 4; c++) for (int row = 0; row < 4; row++) { clip[c][row] = c == 3 ? M[row * 4 + 3] : 0; for (int k = 0; k < 3; k++) clip[c][row] += M[row * 4 + k] * s.world[k][c]; eye[c][row] = row < 3 ? s.world[row][c] : float(c == 3); }
        const int id_ = draw(mesh, clip[0], eye[0], s.area, s.height, color, step, depth, counter, key, tint, reflectivity); release(mesh); return id_;
    }
};

struct NestedTest
{
    ID3D11Device* dev; ID3D11DeviceContext* ctx; EventFunction event; Drawer& draw; bool same;
    ComPtr<ID3D11VertexShader> vs; ComPtr<ID3D11PixelShader> ps; ComPtr<ID3D11Buffer> cb; ComPtr<ID3D11RasterizerState> rs; ComPtr<ID3D11DepthStencilState> normal, masked; int levels = 1; bool limit = false; float reflectivity = 1;
    struct Constants { float m[16], p[4][4], color[4]; };
    float M[16]{}; UINT W = 640, H = 360, samples = 1; std::vector<View> views; std::mt19937 rng{7};
    enum { Mark, Clear, Restore, Paint, Count };
    float Random(float a, float b) { return std::uniform_real_distribution<float>(a, b)(rng); }

    static void Unpack(uint32_t c, float* k) { k[0] = (c >> 16 & 255) / 255.f; k[1] = (c >> 8 & 255) / 255.f; k[2] = (c & 255) / 255.f; k[3] = 1; }
    void Draw(const Quad& q, ID3D11DepthStencilState* state, UINT value = 0, ID3D11RasterizerState* raster = nullptr)
    {
        Constants c; memcpy(c.m, M, sizeof M); memcpy(c.p, q.p, 64); Unpack(q.color, c.color); ctx->UpdateSubresource(cb.Get(), 0, nullptr, &c, 0, 0);
        ctx->VSSetShader(vs.Get(), nullptr, 0); ctx->PSSetShader(ps.Get(), nullptr, 0); ctx->VSSetConstantBuffers(0, 1, cb.GetAddressOf()); ctx->PSSetConstantBuffers(0, 1, cb.GetAddressOf());
        ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP); ctx->RSSetState(raster ? raster : rs.Get());
        ctx->OMSetDepthStencilState(state, value); ctx->Draw(4, 0);
    }
    void Step(const Quad& q, int step, int depth, uint32_t color = 0)
    {
        float k[4]; Unpack(color, k); k[3] = color != 0;
        event(draw(SurfaceOf(q.p), M, k, step, depth, -1, 0, nullptr, step == Restore ? reflectivity : 1));
    }
    // No stencil test and the same depth in all views, like Unity's. Only pushed back.
    void DrawSky(const View& view)
    {
        CD3D11_RASTERIZER_DESC desc(D3D11_DEFAULT); desc.CullMode = D3D11_CULL_NONE; desc.MultisampleEnable = TRUE; desc.DepthBias = same ? 0 : -65536 * levels * view.depth; desc.ScissorEnable = limit;
        ComPtr<ID3D11RasterizerState> raster; dev->CreateRasterizerState(&desc, &raster); const D3D11_RECT rect{view.area[0], view.area[1], view.area[2], view.area[3]}; ctx->RSSetScissorRects(1, &rect);
        Draw(Sky(view), normal.Get(), 0, raster.Get());
    }
    // The pixels of a mirror that can be seen, and one more.
    void SetArea(View& view, const View& parent)
    {
        float low[2] = {1, 1}, high[2] = {-1, -1};
        for (auto& p : view.mirror.p)
            for (int axis = 0; axis < 2; axis++) { const float at = M[axis * 5] * p[axis] / -p[2]; low[axis] = std::min(low[axis], at); high[axis] = std::max(high[axis], at); }
        const float w = W / 2.f, h = H / 2.f; const int area[4] = {(int)std::floor((low[0] + 1) * w) - 1, (int)std::floor((1 - high[1]) * h) - 1, (int)std::ceil((high[0] + 1) * w) + 1, (int)std::ceil((1 - low[1]) * h) + 1};
        for (int i = 0; i < 4; i++) view.area[i] = i < 2 ? std::max(area[i], parent.area[i]) : std::max(std::min(area[i], parent.area[i]), view.area[i - 2]);
    }
    static Quad Rectangle(float x, float y, float z, float w, float h, float yaw, uint32_t color)
    {
        Quad q{}; q.color = color;
        for (int i = 0; i < 4; i++) { const float u = (i == 1 || i == 2 ? 1 : -1) * w, v = (i >= 2 ? 1 : -1) * h; q.p[i][0] = x + u * std::cos(yaw); q.p[i][1] = y + v; q.p[i][2] = z + u * std::sin(yaw); q.p[i][3] = 1; }
        return q;
    }
    static Quad Sky(const View& view) { return Rectangle(0, 0, -990, 5000, 5000, 0, view.sky); }

    // Only the surface of a mirror without a reflection is drawn.
    static Quad Switched(const View& view) { Quad q = view.mirror; q.color = view.sky; return q; }

    void DrawContents(const View& view)
    {
        const UINT value = 0x7F + view.depth;
        for (auto& q : view.objects) Draw(q, masked.Get(), value);
        for (int c : view.children) if (views[c].black) Draw(Switched(views[c]), masked.Get(), value);
        DrawSky(view);
        DrawChildren(view);
        for (auto& q : view.late) Draw(q, masked.Get(), value);
    }
    void DrawChildren(const View& view)
    {
        int count = 0;
        for (int c : view.children) count += !views[c].black;
        if (!count) return;
        for (int c : view.children) if (!views[c].black) { if (count == 1) Step(views[c].mirror, Mark, views[c].depth); else Step(views[c].mirror, Paint, view.depth); }
        for (int c : view.children)
        {
            const View& child = views[c];
            if (child.black) continue;
            if (count > 1) Step(child.mirror, Mark, child.depth);
            Step(child.mirror, Clear, child.depth); DrawContents(child); Step(child.mirror, Restore, child.depth);
        }
    }
    std::vector<float> Read(ID3D11Texture2D* color, ID3D11Texture2D* depth, DXGI_FORMAT format = DXGI_FORMAT_R8G8B8A8_UNORM)
    {
        const std::string ms = samples > 1 ? "Texture2DMS<" : "Texture2D<", at = samples > 1 ? "int2(i.x/4,i.y),i.x%4" : "int3(i.xy,0)";
        auto code = Compile(ms + "float4> c:register(t0);" + ms + "float> d:register(t1);" + ms + "uint2> s:register(t2);RWStructuredBuffer<float4> o:register(u0);[numthreads(8,8,1)]void main(uint3 i:SV_DispatchThreadID){uint w=" + std::to_string(W * samples) + ";if(i.x<w&&i.y<" + std::to_string(H) + "){float3 k=c.Load(" + at + ").rgb*255+.5;o[i.y*w+i.x]=float4(floor(k.r)*65536+floor(k.g)*256+floor(k.b),d.Load(" + at + ").x,s.Load(" + at + ").y,0);}}", "cs_5_0");
        ComPtr<ID3D11ComputeShader> shader; dev->CreateComputeShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &shader);
        const UINT count = W * samples * H; CD3D11_BUFFER_DESC od(count * 16, D3D11_BIND_UNORDERED_ACCESS, D3D11_USAGE_DEFAULT, 0, D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, 16), sd(count * 16, 0, D3D11_USAGE_STAGING, D3D11_CPU_ACCESS_READ);
        ComPtr<ID3D11Buffer> out, stage; dev->CreateBuffer(&od, nullptr, &out); dev->CreateBuffer(&sd, nullptr, &stage); ComPtr<ID3D11UnorderedAccessView> uav; dev->CreateUnorderedAccessView(out.Get(), nullptr, &uav);
        const auto dim = samples > 1 ? D3D11_SRV_DIMENSION_TEXTURE2DMS : D3D11_SRV_DIMENSION_TEXTURE2D; ComPtr<ID3D11ShaderResourceView> v[3];
        CD3D11_SHADER_RESOURCE_VIEW_DESC a(dim, format, 0, 1), b(dim, DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS, 0, 1), e(dim, DXGI_FORMAT_X32_TYPELESS_G8X24_UINT, 0, 1);
        dev->CreateShaderResourceView(color, &a, &v[0]); dev->CreateShaderResourceView(depth, &b, &v[1]); dev->CreateShaderResourceView(depth, &e, &v[2]);
        ctx->OMSetRenderTargets(0, nullptr, nullptr); ID3D11ShaderResourceView* srvs[3] = {v[0].Get(), v[1].Get(), v[2].Get()}; ctx->CSSetShader(shader.Get(), nullptr, 0); ctx->CSSetShaderResources(0, 3, srvs); ctx->CSSetUnorderedAccessViews(0, 1, uav.GetAddressOf(), nullptr); ctx->Dispatch((W * samples + 7) / 8, (H + 7) / 8, 1); ctx->ClearState();
        ctx->CopyResource(stage.Get(), out.Get()); D3D11_MAPPED_SUBRESOURCE m; ctx->Map(stage.Get(), 0, D3D11_MAP_READ, 0, &m); std::vector<float> r((float*)m.pData, (float*)m.pData + count * 4); ctx->Unmap(stage.Get(), 0); return r;
    }

    void Run()
    {
        const float n = .1f, f = 1000, t = 1 / std::tan(.5f); M[0] = t * H / W; M[5] = -t; M[10] = n / (f - n); M[11] = f * n / (f - n); M[14] = -1;
        long total = 0, wrong = 0, depthOff = 0, stencilLeft = 0, darkOff = 0, plainOff = 0, plainOffMs = 0, byDepth[8]{};
        for (int run = 0; run < 40; run++)
        {
            samples = (run % 2) ? 4 : 1; limit = run % 4 < 2; levels = (run % 3) ? 1 : 8; // also as far back as 32 deep
            // Main 0, with 1, 2 and a black 3. In 1 are 4 and 5, in 4 is 6, in 6 are 7 and a black 8, in 2 are 9 and a black 10.
            const int parents[] = {-1, 0, 0, 0, 1, 1, 4, 6, 6, 2, 2}; views.assign(11, {});
            uint32_t next = 0x101010; auto color = [&] { return next += 0x010203; };
            for (int i = 0; i < 11; i++)
            {
                View& view = views[i]; view.sky = color(); view.black = i == 3 || i == 8 || i == 10;
                if (i > 0)
                {
                    view.depth = views[parents[i]].depth + 1; views[parents[i]].children.push_back(i);
                    const float z = Random(-20, -4); view.mirror = Rectangle(Random(-.35f, .35f) * z, Random(-.2f, .2f) * z, z, Random(.25f, .5f) * -z, Random(.2f, .4f) * -z, Random(-1, 1), color());
                }
                for (int k = 0; k < 8; k++) { const float z = Random(-40, -2); (k < 6 ? view.objects : view.late).push_back(Rectangle(Random(-.6f, .6f) * z, Random(-.4f, .4f) * z, z, Random(.02f, .15f) * -z, Random(.02f, .2f) * -z, Random(-1, 1), color())); }
            }
            views[0].area[2] = W; views[0].area[3] = H; for (int i = 1; i < 11; i++) SetArea(views[i], views[parents[i]]);
            CD3D11_TEXTURE2D_DESC cdsc(DXGI_FORMAT_R8G8B8A8_UNORM, W, H, 1, 1, D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_DEFAULT, 0, samples), ddsc(DXGI_FORMAT_R32G8X24_TYPELESS, W, H, 1, 1, D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_DEFAULT, 0, samples);
            ComPtr<ID3D11Texture2D> image, depth; dev->CreateTexture2D(&cdsc, nullptr, &image); dev->CreateTexture2D(&ddsc, nullptr, &depth);
            ComPtr<ID3D11RenderTargetView> rtv; ComPtr<ID3D11DepthStencilView> dsv; dev->CreateRenderTargetView(image.Get(), nullptr, &rtv);
            CD3D11_DEPTH_STENCIL_VIEW_DESC dv(samples > 1 ? D3D11_DSV_DIMENSION_TEXTURE2DMS : D3D11_DSV_DIMENSION_TEXTURE2D, DXGI_FORMAT_D32_FLOAT_S8X24_UINT); dev->CreateDepthStencilView(depth.Get(), &dv, &dsv);
            auto begin = [&] { const float black[4]{}; ctx->ClearRenderTargetView(rtv.Get(), black); ctx->ClearDepthStencilView(dsv.Get(), D3D11_CLEAR_DEPTH | D3D11_CLEAR_STENCIL, 0, 0); ctx->OMSetRenderTargets(1, rtv.GetAddressOf(), dsv.Get()); const CD3D11_VIEWPORT vp(0.f, 0.f, (float)W, (float)H); ctx->RSSetViewports(1, &vp); };
            std::vector<std::vector<float>> layers;
            for (auto& view : views)
            {
                begin();
                for (auto& q : view.objects) Draw(q, normal.Get());
                for (int c : view.children) Draw(views[c].black ? Switched(views[c]) : views[c].mirror, normal.Get());
                Draw(Sky(view), normal.Get());
                for (auto& q : view.late) Draw(q, normal.Get());
                layers.push_back(Read(image.Get(), depth.Get()));
            }
            const View& main = views[0];
            DXGI_FORMAT format = DXGI_FORMAT_R8G8B8A8_UNORM;
            auto compose = [&](float r)
            {
                reflectivity = r;
                begin();
                for (auto& q : main.objects) Draw(q, normal.Get());
                for (int c : main.children) if (views[c].black) Draw(Switched(views[c]), normal.Get());
                DrawSky(main);
                DrawChildren(main);
                for (auto& q : main.late) Draw(q, normal.Get());
                return Read(image.Get(), depth.Get(), format);
            };
            const auto result = compose(1), plain = compose(.7f);
            // Again in the game's format.
            cdsc.Format = DXGI_FORMAT_R11G11B10_FLOAT; image.Reset(); rtv.Reset(); dev->CreateTexture2D(&cdsc, nullptr, &image); dev->CreateRenderTargetView(image.Get(), nullptr, &rtv);
            format = cdsc.Format; const auto darker = compose(.7f); format = DXGI_FORMAT_R8G8B8A8_UNORM;
            for (size_t i = 0; i < result.size(); i += 4)
            {
                int v = 0; uint32_t c = 0; float share = 1; const size_t at = i / 4; const float x = ((at % (W * samples)) / samples + .5f) / W * 2 - 1, y = 1 - (at / (W * samples) + .5f) / H * 2;
                for (bool deeper = true; deeper;)
                {
                    deeper = false; c = (uint32_t)layers[v][i];
                    for (int child : views[v].children) if (!views[child].black && c == views[child].mirror.color) { v = child; deeper = true; share *= Reflected(views[v].mirror.p, M, x, y, .7f); break; }
                }
                // Its colors have 6 bits, or 5 for blue, and are rounded once for each mirror.
                auto differs = [&](uint32_t is, float rounding) { for (int shift = 0; shift < 24; shift += 8) { const float should = float(c >> shift & 255) * share; if (std::abs(float(is >> shift & 255) - should) > 1 + views[v].depth * (1 + should * rounding)) return true; } return false; };
                darkOff += differs((uint32_t)darker[i], 1 / 32.f); (samples > 1 ? plainOffMs : plainOff) += differs((uint32_t)plain[i], 0);
                total++; byDepth[views[v].depth]++; wrong += (uint32_t)result[i] != c; stencilLeft += result[i + 2] != 0;
                depthOff += std::abs(result[i + 1] - layers[0][i + 1]) > 2e-3f * layers[0][i + 1] + 2e-6f;
            }
        }
        printf("nested: %ld samples, %ld / %ld / %ld / %ld / %ld from 0 to 4 mirrors deep | wrong %ld, darker off %ld (8 bit %ld, with MSAA %ld), depth off %ld, stencil left %ld\n", total, byDepth[0], byDepth[1], byDepth[2], byDepth[3], byDepth[4], wrong, darkOff, plainOff, plainOffMs, depthOff, stencilLeft);
        // Where two surfaces cross, either may win.
        Expect(wrong < total / 2000 && darkOff < total / 2000 && plainOff < total / 2000 && depthOff < total / 2000 && !stencilLeft && byDepth[4] > 10000, "nested");
    }
};

int main(int count_, char**)
{
    const bool same = count_ > 1; // any argument: shows that the test finds a sky that is not pushed back
    auto lib = LoadLibraryA("CRC3D_Mirrors.dll"); if (!lib) { puts("no dll"); return 1; }
    auto event = (void(__stdcall*)(int))((void* (*)())GetProcAddress(lib, "MirrorGetRenderEvent"))();
    auto create = (int (*)(ID3D11Resource*))GetProcAddress(lib, "MirrorCreate");
    auto makeTint = (ID3D11ShaderResourceView * (*)(ID3D11Resource*)) GetProcAddress(lib, "MirrorCreateTint");
    auto freeTint = (void (*)(ID3D11ShaderResourceView*))GetProcAddress(lib, "MirrorReleaseTint");
    auto error = (int (*)())GetProcAddress(lib, "MirrorTakeError");
    auto time = (int (*)(int, float*))GetProcAddress(lib, "MirrorTakeTime");
    auto takeCount = (int (*)(int, long long*, int*))GetProcAddress(lib, "CounterTake");
    auto newCounter = (int (*)())GetProcAddress(lib, "CounterCreate"); const int counter = newCounter(), second = newCounter(); Expect(counter == 0 && second == 1, "counter handles");
    auto addName = (int (*)(const wchar_t*))GetProcAddress(lib, "MirrorAddName");
    enum { Mark, Clear, Restore, Paint, Count };
    std::map<long long, long> expected, extra;
    ComPtr<ID3D11Device> dev; ComPtr<ID3D11DeviceContext> ctx;
    if (FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &dev, nullptr, &ctx))) return 1;

    // World positions and a matrix, like Unity, so the rounding differs from the clip space corners of the DLL.
    auto vsCode = Compile("cbuffer C:register(b0){row_major float4x4 m;float4 p[4];float4 color;} float4 main(uint i:SV_VertexID):SV_Position{return mul(m,p[i^(i>>1)]);}", "vs_5_0");
    auto psCode = Compile("cbuffer C:register(b0){row_major float4x4 m;float4 p[4];float4 color;} float4 main():SV_Target{return color;}", "ps_5_0");
    ComPtr<ID3D11VertexShader> vs; ComPtr<ID3D11PixelShader> ps; dev->CreateVertexShader(vsCode->GetBufferPointer(), vsCode->GetBufferSize(), nullptr, &vs); dev->CreatePixelShader(psCode->GetBufferPointer(), psCode->GetBufferSize(), nullptr, &ps);
    Drawer draw{dev.Get(), (DrawFunction)GetProcAddress(lib, "MirrorDraw"), (decltype(Drawer::create))GetProcAddress(lib, "MirrorCreateMesh"), (decltype(Drawer::release))GetProcAddress(lib, "MirrorReleaseMesh")};
    // The game's buffers: whatever Unity has bound has to survive.
    CD3D11_BUFFER_DESC boundDesc(64, D3D11_BIND_VERTEX_BUFFER | D3D11_BIND_INDEX_BUFFER); ComPtr<ID3D11Buffer> bound; dev->CreateBuffer(&boundDesc, nullptr, &bound);
    struct Constants { float m[16], p[4][4], color[4]; }; CD3D11_BUFFER_DESC cd(sizeof(Constants), D3D11_BIND_CONSTANT_BUFFER); ComPtr<ID3D11Buffer> cb; dev->CreateBuffer(&cd, nullptr, &cb);
    CD3D11_RASTERIZER_DESC rd(D3D11_DEFAULT); rd.CullMode = D3D11_CULL_NONE; rd.MultisampleEnable = TRUE; ComPtr<ID3D11RasterizerState> rs; dev->CreateRasterizerState(&rd, &rs);
    rd.DepthBias = same ? 0 : -65536; ComPtr<ID3D11RasterizerState> back; dev->CreateRasterizerState(&rd, &back);
    CD3D11_DEPTH_STENCIL_DESC dd(D3D11_DEFAULT); dd.DepthFunc = D3D11_COMPARISON_GREATER_EQUAL; ComPtr<ID3D11DepthStencilState> normal, masked; dev->CreateDepthStencilState(&dd, &normal);
    dd.StencilEnable = TRUE; dd.StencilWriteMask = 0; dd.FrontFace.StencilFunc = dd.BackFace.StencilFunc = D3D11_COMPARISON_EQUAL; dev->CreateDepthStencilState(&dd, &masked);

    std::mt19937 rng(3); auto rnd = [&](float a, float b) { return std::uniform_real_distribution<float>(a, b)(rng); };
    long marked = 0, wrong = 0, spill = 0, depthOff = 0, stencilLeft = 0, reds = 0, fills = 0, blues = 0, skies = 0, blocked = 0, farSpill = 0, tinted = 0, tintOff = 0, tintOffHdr = 0; double worst = 0;
    for (int run = 0; run < 60; run++)
    {
        // The game's sky has stencil 0. Without a sky, the other stencil bits have to survive.
        const bool sky = run % 3 != 2; const UINT8 base = sky ? 0 : 5;
        const UINT samples = (run % 2) ? 4 : 1, W = (run % 3) ? 640 : 641, H = 360;
        const auto format = run % 8 >= 4 ? DXGI_FORMAT_R11G11B10_FLOAT : DXGI_FORMAT_R8G8B8A8_UNORM; // the game has the first one
        CD3D11_TEXTURE2D_DESC cdsc(format, W, H, 1, 1, D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_DEFAULT, 0, samples), ddsc(DXGI_FORMAT_R32G8X24_TYPELESS, W, H, 1, 1, D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_DEFAULT, 0, samples);
        ComPtr<ID3D11Texture2D> color, depth, color0, depth0; dev->CreateTexture2D(&cdsc, nullptr, &color); dev->CreateTexture2D(&ddsc, nullptr, &depth); dev->CreateTexture2D(&cdsc, nullptr, &color0); dev->CreateTexture2D(&ddsc, nullptr, &depth0);
        ComPtr<ID3D11RenderTargetView> rtv; ComPtr<ID3D11DepthStencilView> dsv; dev->CreateRenderTargetView(color.Get(), nullptr, &rtv);
        CD3D11_DEPTH_STENCIL_VIEW_DESC dv(samples > 1 ? D3D11_DSV_DIMENSION_TEXTURE2DMS : D3D11_DSV_DIMENSION_TEXTURE2D, DXGI_FORMAT_D32_FLOAT_S8X24_UINT); dev->CreateDepthStencilView(depth.Get(), &dv, &dsv);
        Expect(create(color.Get()) == 1, "create");
        const float reflectivity = run % 4 == 3 ? .6f : 1; // with a tint
        const bool tint = run % 4 >= 2; ID3D11ShaderResourceView* tintView = nullptr;
        if (tint)
        {
            // Half floats. Corner 0 is the first texel: red .5, corner 1 to its right: green .5, then blue .5, and .25 for all.
            const uint16_t h = 0x3800, o = 0x3C00, q = 0x3400, texels[4][4] = {{h, o, o, o}, {o, h, o, o}, {q, q, q, o}, {o, o, h, o}};
            D3D11_SUBRESOURCE_DATA data{texels, 16, 0}; CD3D11_TEXTURE2D_DESC td(DXGI_FORMAT_R16G16B16A16_FLOAT, 2, 2, 1, 1, D3D11_BIND_SHADER_RESOURCE); ComPtr<ID3D11Texture2D> t2; dev->CreateTexture2D(&td, &data, &t2);
            tintView = makeTint(t2.Get()); Expect(tintView != nullptr, "tint view");
        }
        const float n = .1f, f = 1000, t = 1 / std::tan(.5f); float M[16]{}; M[0] = t * H / W; M[5] = -t; M[10] = n / (f - n); M[11] = f * n / (f - n); M[14] = -1; // rows
        const float black[4]{}; ctx->ClearRenderTargetView(rtv.Get(), black); ctx->ClearDepthStencilView(dsv.Get(), D3D11_CLEAR_DEPTH | D3D11_CLEAR_STENCIL, 0, base);
        ctx->OMSetRenderTargets(1, rtv.GetAddressOf(), dsv.Get()); const CD3D11_VIEWPORT vp(0.f, 0.f, (float)W, (float)H); ctx->RSSetViewports(1, &vp);
        auto quad = [&](const float (*p)[4], float r, float g, float b, ID3D11DepthStencilState* state, ID3D11RasterizerState* raster = nullptr)
        {
            Constants c; memcpy(c.m, M, sizeof M); memcpy(c.p, p, 64); const float k[4] = {r, g, b, 1}; memcpy(c.color, k, 16); ctx->UpdateSubresource(cb.Get(), 0, nullptr, &c, 0, 0);
            ctx->VSSetShader(vs.Get(), nullptr, 0); ctx->PSSetShader(ps.Get(), nullptr, 0); ctx->VSSetConstantBuffers(0, 1, cb.GetAddressOf()); ctx->PSSetConstantBuffers(0, 1, cb.GetAddressOf());
            ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP); ctx->RSSetState(raster ? raster : rs.Get()); ctx->OMSetDepthStencilState(state, 0x80); ctx->Draw(4, 0);
        };
        auto rectangle = [&](float (*p)[4], float x, float y, float z, float w, float h, float yaw) { for (int i = 0; i < 4; i++) { const float u = (i == 1 || i == 2 ? 1 : -1) * w, v = (i >= 2 ? 1 : -1) * h; p[i][0] = x + u * std::cos(yaw); p[i][1] = y + v; p[i][2] = z + u * std::sin(yaw); p[i][3] = 1; } };
        float mirror[4][4], p[4][4]; const bool close = run % 5 == 4; // the last kind reaches behind the camera
        const float mz = close ? -1.f : rnd(-20, -2), yaw = close ? 1.2f : rnd(-1.2f, 1.2f); rectangle(mirror, rnd(-.2f, .2f) * -mz, 0, mz, close ? 3.f : -mz * .4f, close ? 1.f : -mz * .3f, yaw);
        // Rectangles, panes with gaps between them, and round ones, in pieces of four corners from -1 to 1.
        std::vector<std::array<std::array<float, 2>, 4>> pieces; const int shape = run / 2 % 3;
        if (shape == 0) pieces.push_back({{{-1, -1}, {1, -1}, {1, 1}, {-1, 1}}});
        else if (shape == 1) for (const float at : {-1.f, -.25f, .5f}) pieces.push_back({{{at, -1}, {at + .5f, -1}, {at + .5f, 1}, {at, 1}}});
        else for (int i = 0; i < 16; i += 2) { auto on = [](int k) { const float a = (k % 16) * 3.14159265f / 8; return std::array<float, 2>{std::cos(a), std::sin(a)}; }; pieces.push_back({{{0, 0}, on(i), on(i + 1), on(i + 2)}}); }
        const float right[3] = {(mirror[1][0] - mirror[0][0]) / 2, 0, (mirror[1][2] - mirror[0][2]) / 2}, up = (mirror[3][1] - mirror[0][1]) / 2; float middle[3]; for (int a = 0; a < 3; a++) middle[a] = (mirror[0][a] + mirror[2][a]) / 2;
        float mirrorRays[4][4]; Rays(mirror, mirrorRays); Surface glass{{}, {{right[0], 0, 0, middle[0]}, {0, up, 0, middle[1]}, {right[2], 0, 1, middle[2]}}, {-1, -1, .5f, .5f}, mirrorRays[0][3]};
        for (auto& piece : pieces) for (auto& corner : piece) glass.points.push_back({corner[0], corner[1], 0});
        // The first time with the surface, to compare with. The second time without, as when a reflection is drawn. The
        // strips are as close to the surface as in the game, where Mark once covered them.
        float things[8][4][4]; for (int i = 0; i < 6; i++) { const float z = rnd(-40, -.5f); rectangle(things[i], rnd(-.6f, .6f) * z, rnd(-.4f, .4f) * z, z, rnd(.02f, .2f) * -z, rnd(.02f, .3f) * -z, rnd(-1, 1)); }
        for (int i = 6; i < 8; i++) for (int k = 0; k < 4; k++)
        {
            const float at = (i == 6 ? .04f : .9f) + (k == 1 || k == 2 ? .04f : 0), gap = -mz * .0002f; const float* side = mirror[k >= 2 ? 3 : 0], *other = mirror[k >= 2 ? 2 : 1];
            const float out[3] = {-std::sin(yaw) * gap, 0, std::cos(yaw) * gap}; for (int a = 0; a < 3; a++) things[i][k][a] = side[a] + (other[a] - side[a]) * at + out[a]; things[i][k][3] = 1;
        }
        auto scene = [&](bool surface)
        {
            if (surface) for (auto& piece : pieces)
            {
                float q[4][4]; for (int k = 0; k < 4; k++) { for (int a = 0; a < 3; a++) q[k][a] = middle[a] + right[a] * piece[k][0] + (a == 1 ? up * piece[k][1] : 0); q[k][3] = 1; }
                quad(q, 0, 1, 0, normal.Get());
            }
            for (int i = 0; i < 8; i++) quad(things[i], i < 6 ? .2f + .1f * i : .9f, i < 6 ? 0 : .9f, .4f, normal.Get());
            if (sky) { float q[4][4]; rectangle(q, 0, 0, -990, 5000, 5000, 0); quad(q, 1, 1, 1, normal.Get()); } // the one around the mirror
        };
        scene(true);
        ctx->CopyResource(color0.Get(), color.Get()); ctx->CopyResource(depth0.Get(), depth.Get());
        ctx->ClearRenderTargetView(rtv.Get(), black); ctx->ClearDepthStencilView(dsv.Get(), D3D11_CLEAR_DEPTH | D3D11_CLEAR_STENCIL, 0, base); scene(false);

        auto step = [&](const Surface& q, int s, const float* c, int d = 1, void* view = nullptr, long long key = 0) { event(draw(q, M, c, s, d, key ? counter : -1, key, view, s == Restore ? reflectivity : 1)); };
        const float fill[4] = {1, 1, 0, 1}, blue[4] = {0, 0, 1, 1};
        const UINT boundStride = 16, boundOffset = 8; ctx->IASetVertexBuffers(0, 1, bound.GetAddressOf(), &boundStride, &boundOffset); ctx->IASetIndexBuffer(bound.Get(), DXGI_FORMAT_R32_UINT, 4);
        event(10000); event(19996);
        step(glass, Count, fill, 0, nullptr, 1000 + run); step(glass, Mark, black, 1, nullptr, run + 1); step(glass, Clear, fill);
        ComPtr<ID3D11VertexShader> v2; ComPtr<ID3D11RasterizerState> r2; ComPtr<ID3D11DepthStencilState> d2; ComPtr<ID3D11Buffer> b2; ComPtr<ID3D11ShaderResourceView> srv0; UINT ref, one = 1; D3D11_VIEWPORT p2{}; ctx->VSGetShader(&v2, nullptr, nullptr); ctx->RSGetState(&r2); ctx->OMGetDepthStencilState(&d2, &ref); ctx->VSGetConstantBuffers(0, 1, &b2); ctx->RSGetViewports(&one, &p2);
        Expect(v2 == vs && r2 == rs && d2 == normal && b2 == cb && ref == 0x80 && p2.Width == W, "state survives");
        { ComPtr<ID3D11Buffer> vb, ib; UINT st, of, io; DXGI_FORMAT fo; ctx->IAGetVertexBuffers(0, 1, &vb, &st, &of); ctx->IAGetIndexBuffer(&ib, &fo, &io); Expect(vb == bound && ib == bound && st == 16 && of == 8 && io == 4 && fo == DXGI_FORMAT_R32_UINT, "buffers survive"); }
        // Stands for the reflection: behind the mirror's plane, so only right if the depth was cleared.
        rectangle(p, -500, 0, -900, 500, 900, 0); quad(p, 1, 0, 0, masked.Get());
        rectangle(p, 0, 0, -500, 60, 400, 0); quad(p, 1, 0, 0, masked.Get()); step(SurfaceOf(p), Paint, blue);
        if (sky) { rectangle(p, 0, 0, -990, 5000, 5000, 0); quad(p, 0, 1, 1, normal.Get(), back.Get()); } // no stencil test, like Unity's
        step(glass, Restore, black, 1, tintView); freeTint(tintView);
        ctx->PSGetShaderResources(0, 1, &srv0); Expect(!srv0, "texture slot survives");
        event(10001);
        Expect(error() == 0, "native error");

        // Every sample to a pixel of its own.
        const std::string ms = samples > 1 ? "Texture2DMS<" : "Texture2D<", at = samples > 1 ? "int2(i.x/4,i.y),i.x%4" : "int3(i.xy,0)";
        auto cs = Compile(ms + "float4> c:register(t0);" + ms + "float> d:register(t1);" + ms + "uint2> s:register(t2);RWStructuredBuffer<float4> o:register(u0);[numthreads(8,8,1)]void main(uint3 i:SV_DispatchThreadID){uint w=" + std::to_string(W * samples) + ";if(i.x<w&&i.y<" + std::to_string(H) + "){float3 k=c.Load(" + at + ").rgb*255+.5;o[i.y*w+i.x]=float4(floor(k.r)*65536+floor(k.g)*256+floor(k.b),d.Load(" + at + ").x,s.Load(" + at + ").y,0);}}", "cs_5_0");
        ComPtr<ID3D11ComputeShader> shader; dev->CreateComputeShader(cs->GetBufferPointer(), cs->GetBufferSize(), nullptr, &shader);
        auto read = [&](ID3D11Texture2D* c, ID3D11Texture2D* d)
        {
            const UINT count = W * samples * H; CD3D11_BUFFER_DESC od(count * 16, D3D11_BIND_UNORDERED_ACCESS, D3D11_USAGE_DEFAULT, 0, D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, 16), sd(count * 16, 0, D3D11_USAGE_STAGING, D3D11_CPU_ACCESS_READ);
            ComPtr<ID3D11Buffer> out, stage; dev->CreateBuffer(&od, nullptr, &out); dev->CreateBuffer(&sd, nullptr, &stage); ComPtr<ID3D11UnorderedAccessView> uav; dev->CreateUnorderedAccessView(out.Get(), nullptr, &uav);
            const auto dim = samples > 1 ? D3D11_SRV_DIMENSION_TEXTURE2DMS : D3D11_SRV_DIMENSION_TEXTURE2D; ComPtr<ID3D11ShaderResourceView> v[3];
            CD3D11_SHADER_RESOURCE_VIEW_DESC a(dim, format, 0, 1), b(dim, DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS, 0, 1), e(dim, DXGI_FORMAT_X32_TYPELESS_G8X24_UINT, 0, 1); dev->CreateShaderResourceView(c, &a, &v[0]); dev->CreateShaderResourceView(d, &b, &v[1]); dev->CreateShaderResourceView(d, &e, &v[2]);
            ctx->OMSetRenderTargets(0, nullptr, nullptr); ID3D11ShaderResourceView* views[3] = {v[0].Get(), v[1].Get(), v[2].Get()}; ctx->CSSetShader(shader.Get(), nullptr, 0); ctx->CSSetShaderResources(0, 3, views); ctx->CSSetUnorderedAccessViews(0, 1, uav.GetAddressOf(), nullptr); ctx->Dispatch((W * samples + 7) / 8, (H + 7) / 8, 1); ctx->ClearState();
            ctx->CopyResource(stage.Get(), out.Get()); D3D11_MAPPED_SUBRESOURCE m; ctx->Map(stage.Get(), 0, D3D11_MAP_READ, 0, &m); std::vector<float> r((float*)m.pData, (float*)m.pData + count * 4); ctx->Unmap(stage.Get(), 0); return r;
        };
        const auto before = read(color0.Get(), depth0.Get()), after = read(color.Get(), depth.Get());
        const long markedBefore = marked, spillBefore = spill; long strips = 0;
        // Where the near plane cuts thin triangles, the new corners round differently, by 0.4 mm on an RTX 3080 Ti.
        const auto isOff = [&](float a, float b) { const double w = f * n / (f - n), k = n / (f - n); return std::abs(b - a) > 1e-5f * std::max(a, 1e-3f) + 2e-6f && !(close && shape == 2 && std::abs(w / (a + k) - w / (b + k)) < .001); };
        for (size_t i = 0; i < before.size(); i += 4)
        {
            const uint32_t was = (uint32_t)before[i], is = (uint32_t)after[i];
            if (was == 0x00FF00 && tint)
            {
                // Where the sample is on the mirror, from its depth and place on the screen.
                marked++; tinted++;
                const size_t s = i / 4; const float x = ((s % (W * samples)) / samples + .5f) / W * 2 - 1, y = 1 - ((s / (W * samples)) + .5f) / H * 2, w = f * n / (f - n) / (before[i + 1] + n / (f - n));
                const float wx = x * w * W / (t * H), wy = -y * w / t, dx = mirror[1][0] - mirror[0][0], dz = mirror[1][2] - mirror[0][2];
                const float u = ((wx - mirror[0][0]) * dx + (-w - mirror[0][2]) * dz) / (dx * dx + dz * dz), v = (wy - mirror[0][1]) / (mirror[3][1] - mirror[0][1]);
                const float a = std::clamp(u * 2 - .5f, 0.f, 1.f), b = std::clamp(v * 2 - .5f, 0.f, 1.f), k0 = (1 - a) * (1 - b), k1 = a * (1 - b), k2 = (1 - a) * b, k3 = a * b;
                const float by[3] = {.5f * k0 + k1 + .25f * k2 + k3, k0 + .5f * k1 + .25f * k2 + k3, k0 + k1 + .25f * k2 + .5f * k3}; const float share = Reflected(mirror, M, x, y, reflectivity); const float got[3] = {float(is >> 16 & 255), float(is >> 8 & 255), float(is & 255)};
                bool ok = false; for (const uint32_t c : {0xFF0000u, 0xFFFF00u, 0x0000FFu, 0x00FFFFu}) { bool all = true; for (int k = 0; k < 3; k++) all &= std::abs(got[k] - float(c >> (16 - 8 * k) & 255) * by[k] * share) <= 12; ok |= all; }
                (format == DXGI_FORMAT_R11G11B10_FLOAT ? tintOffHdr : tintOff) += !ok; depthOff += isOff(before[i + 1], after[i + 1]);
            }
            else if (was == 0x00FF00) { marked++; if (is == 0xFF0000) reds++; else if (is == 0xFFFF00) fills++; else if (is == 0x0000FF) blues++; else if (is == 0x00FFFF && sky) skies++; else wrong++; depthOff += isOff(before[i + 1], after[i + 1]); }
            else
            {
                blocked++; strips += (was >> 16) > 0xE0 && (was & 255) < 0x70; // in either format
                // Restore wrote the surface's depth there, so this is how far the thing in front was from it, in metres.
                if (is != was) { const double w = f * n / (f - n), k = n / (f - n), gap = std::abs(w / (before[i + 1] + k) - w / (after[i + 1] + k)); spill++; worst = std::max(worst, gap); farSpill += gap > .002; }
                else depthOff += after[i + 1] != before[i + 1];
            }
            // What is behind a mirror may lose its value, nothing else.
            stencilLeft += after[i + 2] != base && !(after[i + 2] == 0 && (was == 0x00FF00 || is != was));
        }
        expected[1000 + run] = expected[run + 1] = (marked - markedBefore + spill - spillBefore) / samples; extra[1000 + run] = strips / samples + 1; // Count is in front of the strips
    }
    printf("masks: %ld samples in mirrors (%ld reflection, %ld background, %ld painted, %ld sky), %ld outside | not drawn %ld, spilled %ld (up to %.2f mm in front of the surface), depth off %ld, stencil off %ld\n", marked, reds, fills, blues, skies, blocked, wrong, spill, worst * 1000, depthOff, stencilLeft);
    // Things that touch the surface may lose samples, nothing else.
    Expect(!wrong && !farSpill && spill < blocked / 10000 && !depthOff && !stencilLeft && reds > 1000 && fills > 1000 && blues > 1000 && skies > 1000, "masks");
    printf("tint: %ld samples, wrong %ld, in the game's format %ld\n", tinted, tintOff, tintOffHdr); 
    // An RTX 3080 Ti averages the samples of a pixel when it multiplies 8 bit MSAA colors, WARP does not. The game has the other format.
    Expect(tinted > 100000 && !tintOffHdr && tintOff * 200 < tinted, "tint");
    NestedTest nestedTest{dev.Get(), ctx.Get(), event, draw, same, vs, ps, cb, rs, normal, masked}; nestedTest.Run();
    // Whoever else measures time, such as a profiler, overlaps.
    CD3D11_QUERY_DESC outerDesc(D3D11_QUERY_TIMESTAMP_DISJOINT); ComPtr<ID3D11Query> outer; dev->CreateQuery(&outerDesc, &outer);
    float ms = 0, total = 0; int count = 0; const auto start = std::chrono::steady_clock::now(); ctx->Flush();
    while (count == 0 && std::chrono::steady_clock::now() - start < std::chrono::seconds(5)) { ctx->Begin(outer.Get()); event(10000); ctx->End(outer.Get()); event(10001); ctx->Flush(); std::this_thread::sleep_for(std::chrono::milliseconds(5)); count += time(0, &ms); total += ms; }
    printf("timer: %d pairs, %.3f ms each\n", count, count ? total / count : 0.f); Expect(count > 0 && total >= 0 && total / count < 100, "timer");
    // The main camera's clock runs around that of the mirrors. Names are only seen by RenderDoc, here they must do no harm.
    {
        time(1, &ms); time(0, &ms); int outerCount = 0, innerCount = 0; float outerMs = 0, innerMs = 0; const int name = addName(L"Test region"); Expect(name >= 20000, "name");
        CD3D11_TEXTURE2D_DESC big(DXGI_FORMAT_R16G16B16A16_FLOAT, 4096, 4096, 1, 1, D3D11_BIND_RENDER_TARGET); ComPtr<ID3D11Texture2D> work, copy; dev->CreateTexture2D(&big, nullptr, &work); dev->CreateTexture2D(&big, nullptr, &copy);
        const auto from = std::chrono::steady_clock::now();
        while ((outerCount < 5 || innerCount < 5) && std::chrono::steady_clock::now() - from < std::chrono::seconds(5))
        {
            event(10002); event(name); ctx->CopyResource(copy.Get(), work.Get()); event(10000); ctx->CopyResource(work.Get(), copy.Get()); event(10001); ctx->CopyResource(copy.Get(), work.Get()); event(19999); event(10003); ctx->Flush(); std::this_thread::sleep_for(std::chrono::milliseconds(5));
            outerCount += time(1, &ms); outerMs += ms; innerCount += time(0, &ms); innerMs += ms;
        }
        printf("two clocks: %d outer, %.3f ms each, %d inner, %.3f ms each\n", outerCount, outerMs / std::max(1, outerCount), innerCount, innerMs / std::max(1, innerCount));
        Expect(outerCount >= 5 && innerCount >= 5 && outerMs / outerCount > innerMs / innerCount && innerMs > 0 && error() == 0, "two clocks");
    }
    // A whole frame: a region in another, a frame whose end is missing, an end too many, and one name twice.
    {
        auto regionTime = (int (*)(int, float*))GetProcAddress(lib, "MirrorTakeRegionTime"); auto lostFrames = (int (*)())GetProcAddress(lib, "MirrorTakeLostFrames");
        const int outside = addName(L"Outer"), inside = addName(L"Inner"), never = addName(L"Never closed"); int outerCount = 0, innerCount = 0, rounds = 0; float outerMs = 0, innerMs = 0;
        CD3D11_TEXTURE2D_DESC big(DXGI_FORMAT_R16G16B16A16_FLOAT, 4096, 4096, 1, 1, D3D11_BIND_RENDER_TARGET); ComPtr<ID3D11Texture2D> work, copy; dev->CreateTexture2D(&big, nullptr, &work); dev->CreateTexture2D(&big, nullptr, &copy);
        event(outside); event(19999); // not in a frame: not measured
        const auto from = std::chrono::steady_clock::now();
        while (outerCount < 5 && std::chrono::steady_clock::now() - from < std::chrono::seconds(5))
        {
            event(19997); event(never); event(19997); event(10002); event(outside); ctx->CopyResource(copy.Get(), work.Get());
            for (int i = 0; i < 2; i++) { event(inside); ctx->CopyResource(work.Get(), copy.Get()); event(19999); }
            ctx->CopyResource(copy.Get(), work.Get()); event(19999); event(19999); event(10003); event(19998); ctx->Flush(); rounds++; std::this_thread::sleep_for(std::chrono::milliseconds(5));
            outerCount += regionTime(outside, &ms); outerMs += ms; innerCount += regionTime(inside, &ms); innerMs += ms;
        }
        printf("regions: %d outer, %.3f ms each, %d inner, %.3f ms each, %d frames lost of %d\n", outerCount, outerMs / std::max(1, outerCount), innerCount, innerMs / std::max(1, innerCount), lostFrames(), 2 * rounds);
        Expect(outerCount >= 5 && innerCount == 2 * outerCount && innerMs > 0 && outerMs > innerMs && regionTime(never, &ms) == 0 && regionTime(5, &ms) == 0 && regionTime(outside, &ms) >= 0 && error() == 0, "regions");
        time(1, &ms); time(0, &ms);
    }
    long long key; int pixels, counted = 0, off = 0;
    event(19996);
    while (takeCount(counter, &key, &pixels)) { counted++; const long least = expected[key], most = least + extra[key]; off += pixels < least - least / 1000 - 2 || pixels > most + most / 1000 + 2; }
    // The same draw twice, once before the counts are forgotten and once after. Only the second may arrive. Another
    // counter with the same key keeps its own.
    auto forget = (void (*)(int))GetProcAddress(lib, "CounterForget"); int before = 0, after = 0, others = 0, mixed = 0;
    {
        CD3D11_TEXTURE2D_DESC dt(DXGI_FORMAT_R32G8X24_TYPELESS, 64, 64, 1, 1, D3D11_BIND_DEPTH_STENCIL); ComPtr<ID3D11Texture2D> depth; dev->CreateTexture2D(&dt, nullptr, &depth);
        CD3D11_DEPTH_STENCIL_VIEW_DESC dv(D3D11_DSV_DIMENSION_TEXTURE2D, DXGI_FORMAT_D32_FLOAT_S8X24_UINT); ComPtr<ID3D11DepthStencilView> view; dev->CreateDepthStencilView(depth.Get(), &dv, &view);
        ctx->ClearDepthStencilView(view.Get(), D3D11_CLEAR_DEPTH | D3D11_CLEAR_STENCIL, 0, 0); ctx->OMSetRenderTargets(0, nullptr, view.Get());
        const float all[4][4] = {{-1, -1, .5f, 1}, {1, -1, .5f, 1}, {1, 1, .5f, 1}, {-1, 1, .5f, 1}}, none[4]{}, one[16] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
        auto countAll = [&](int c, long long k) { event(draw(SurfaceOf(all), one, none, Count, 0, c, k, nullptr, 1)); };
        countAll(counter, 5001); countAll(second, 5001); forget(counter); countAll(counter, 5002); countAll(second, 5003); countAll(99, 5004); ctx->Flush(); const auto from = std::chrono::steady_clock::now();
        while ((!after || others < 2) && std::chrono::steady_clock::now() - from < std::chrono::seconds(5)) { event(19996); ctx->Flush(); while (takeCount(counter, &key, &pixels)) { before += key == 5001; after += key == 5002 && pixels == 64 * 64; mixed += key != 5002; } while (takeCount(second, &key, &pixels)) { const bool own = (key == 5001 || key == 5003) && pixels == 64 * 64; others += own; mixed += !own; } }
        ctx->OMSetRenderTargets(0, nullptr, nullptr);
    }
    printf("forgotten counts: %d arrived, new ones: %d, of another counter: %d, mixed up: %d\n", before, after, others, mixed); Expect(!before && after == 1 && others == 2 && !mixed && !takeCount(99, &key, &pixels), "forget");
    printf("counts: %d mirrors, wrong %d\n", counted, off); Expect(counted == (int)expected.size() && !off, "counts");
    // What is not a mesh is refused, and so is one that ends behind its buffers.
    {
        CD3D11_BUFFER_DESC otherDesc(4096, D3D11_BIND_CONSTANT_BUFFER); ComPtr<ID3D11Buffer> other; dev->CreateBuffer(&otherDesc, nullptr, &other); ID3D11Buffer* b = bound.Get();
        CD3D11_TEXTURE2D_DESC td(DXGI_FORMAT_R8G8B8A8_UNORM, 4, 4); ComPtr<ID3D11Texture2D> texture; dev->CreateTexture2D(&td, nullptr, &texture); const float zero[16]{};
        const int results[] = {draw.create(nullptr, b, 16, 0, 4, 2, 0, 6, 0), draw.create(other.Get(), b, 16, 0, 4, 2, 0, 6, 0), draw.create(texture.Get(), b, 16, 0, 4, 2, 0, 6, 0), draw.create(b, b, 16, 0, 5, 2, 0, 6, 0), draw.create(b, b, 16, 8, 4, 2, 0, 6, 0), draw.create(b, b, 16, 0, 4, 2, 27, 6, 0)}; const int good = draw.create(b, b, 16, 4, 4, 2, 26, 6, 0);
        Expect(results[0] == -1 && results[1] == -1 && results[2] == -1 && results[3] == -2 && results[4] == -2 && results[5] == -2 && good >= 0, "bad meshes"); draw.release(good);
        Expect(draw.draw(good, zero, zero, zero, 0, zero, Mark, 1, -1, 0, nullptr, 1) == -1 && draw.draw(-1, zero, zero, zero, 0, zero, Mark, 1, -1, 0, nullptr, 1) == -1, "released mesh");
    }
    printf(failures ? "FAILED %d\n" : "ALL PASSED\n", failures); return failures != 0;
}
