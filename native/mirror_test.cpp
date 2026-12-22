// Checks the mirror masks sample by sample, with and without MSAA, outside the game.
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

int main()
{
    auto lib = LoadLibraryA("CRC3D_Culling.dll"); if (!lib) { puts("no dll"); return 1; }
    auto event = (void(__stdcall*)(int))((void* (*)())GetProcAddress(lib, "MirrorGetRenderEvent"))();
    auto create = (int (*)(ID3D11Resource*))GetProcAddress(lib, "MirrorCreate");
    auto draw = (int (*)(const float*, const float*, int, void*))GetProcAddress(lib, "MirrorDraw");
    auto makeTint = (ID3D11ShaderResourceView * (*)(ID3D11Resource*)) GetProcAddress(lib, "MirrorCreateTint");
    auto freeTint = (void (*)(ID3D11ShaderResourceView*))GetProcAddress(lib, "MirrorReleaseTint");
    auto error = (int (*)())GetProcAddress(lib, "MirrorTakeError");
    auto time = (int (*)(float*))GetProcAddress(lib, "MirrorTakeTime");
    ComPtr<ID3D11Device> dev; ComPtr<ID3D11DeviceContext> ctx;
    if (FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &dev, nullptr, &ctx))) return 1;

    // World positions and a matrix, like Unity, so the rounding differs from the clip space corners of the DLL.
    auto vsCode = Compile("cbuffer C:register(b0){row_major float4x4 m;float4 p[4];float4 color;} float4 main(uint i:SV_VertexID):SV_Position{return mul(m,p[i^(i>>1)]);}", "vs_5_0");
    auto psCode = Compile("cbuffer C:register(b0){row_major float4x4 m;float4 p[4];float4 color;} float4 main():SV_Target{return color;}", "ps_5_0");
    ComPtr<ID3D11VertexShader> vs; ComPtr<ID3D11PixelShader> ps; dev->CreateVertexShader(vsCode->GetBufferPointer(), vsCode->GetBufferSize(), nullptr, &vs); dev->CreatePixelShader(psCode->GetBufferPointer(), psCode->GetBufferSize(), nullptr, &ps);
    struct Constants { float m[16], p[4][4], color[4]; }; CD3D11_BUFFER_DESC cd(sizeof(Constants), D3D11_BIND_CONSTANT_BUFFER); ComPtr<ID3D11Buffer> cb; dev->CreateBuffer(&cd, nullptr, &cb);
    CD3D11_RASTERIZER_DESC rd(D3D11_DEFAULT); rd.CullMode = D3D11_CULL_NONE; rd.MultisampleEnable = TRUE; ComPtr<ID3D11RasterizerState> rs; dev->CreateRasterizerState(&rd, &rs);
    CD3D11_DEPTH_STENCIL_DESC dd(D3D11_DEFAULT); dd.DepthFunc = D3D11_COMPARISON_GREATER_EQUAL; ComPtr<ID3D11DepthStencilState> normal, masked; dev->CreateDepthStencilState(&dd, &normal);
    dd.StencilEnable = TRUE; dd.StencilReadMask = 0x80; dd.StencilWriteMask = 0; dd.FrontFace.StencilFunc = dd.BackFace.StencilFunc = D3D11_COMPARISON_EQUAL; dev->CreateDepthStencilState(&dd, &masked);

    std::mt19937 rng(3); auto rnd = [&](float a, float b) { return std::uniform_real_distribution<float>(a, b)(rng); };
    long marked = 0, wrong = 0, spill = 0, depthOff = 0, stencilLeft = 0, reds = 0, fills = 0, blues = 0, blocked = 0, farSpill = 0, tinted = 0, tintOff = 0, tintOffHdr = 0; double worst = 0;
    for (int run = 0; run < 60; run++)
    {
        const UINT samples = (run % 2) ? 4 : 1, W = (run % 3) ? 640 : 641, H = 360;
        const auto format = run % 8 >= 4 ? DXGI_FORMAT_R11G11B10_FLOAT : DXGI_FORMAT_R8G8B8A8_UNORM; // the game has the first one
        CD3D11_TEXTURE2D_DESC cdsc(format, W, H, 1, 1, D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_DEFAULT, 0, samples), ddsc(DXGI_FORMAT_R32G8X24_TYPELESS, W, H, 1, 1, D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_DEFAULT, 0, samples);
        ComPtr<ID3D11Texture2D> color, depth, color0, depth0; dev->CreateTexture2D(&cdsc, nullptr, &color); dev->CreateTexture2D(&ddsc, nullptr, &depth); dev->CreateTexture2D(&cdsc, nullptr, &color0); dev->CreateTexture2D(&ddsc, nullptr, &depth0);
        ComPtr<ID3D11RenderTargetView> rtv; ComPtr<ID3D11DepthStencilView> dsv; dev->CreateRenderTargetView(color.Get(), nullptr, &rtv);
        CD3D11_DEPTH_STENCIL_VIEW_DESC dv(samples > 1 ? D3D11_DSV_DIMENSION_TEXTURE2DMS : D3D11_DSV_DIMENSION_TEXTURE2D, DXGI_FORMAT_D32_FLOAT_S8X24_UINT); dev->CreateDepthStencilView(depth.Get(), &dv, &dsv);
        Expect(create(color.Get()) == 1, "create");
        const bool tint = run % 4 >= 2; ID3D11ShaderResourceView* tintView = nullptr;
        if (tint)
        {
            // Half floats. Corner 0 is the first texel: red .5, corner 1 to its right: green .5, then blue .5, and .25 for all.
            const uint16_t h = 0x3800, o = 0x3C00, q = 0x3400, texels[4][4] = {{h, o, o, o}, {o, h, o, o}, {q, q, q, o}, {o, o, h, o}};
            D3D11_SUBRESOURCE_DATA data{texels, 16, 0}; CD3D11_TEXTURE2D_DESC td(DXGI_FORMAT_R16G16B16A16_FLOAT, 2, 2, 1, 1, D3D11_BIND_SHADER_RESOURCE); ComPtr<ID3D11Texture2D> t2; dev->CreateTexture2D(&td, &data, &t2);
            tintView = makeTint(t2.Get()); Expect(tintView != nullptr, "tint view");
        }
        const float n = .1f, f = 1000, t = 1 / std::tan(.5f); float M[16]{}; M[0] = t * H / W; M[5] = -t; M[10] = n / (f - n); M[11] = f * n / (f - n); M[14] = -1; // rows
        const float black[4]{}; ctx->ClearRenderTargetView(rtv.Get(), black); ctx->ClearDepthStencilView(dsv.Get(), D3D11_CLEAR_DEPTH | D3D11_CLEAR_STENCIL, 0, 0x05);
        ctx->OMSetRenderTargets(1, rtv.GetAddressOf(), dsv.Get()); const CD3D11_VIEWPORT vp(0.f, 0.f, (float)W, (float)H); ctx->RSSetViewports(1, &vp);
        auto quad = [&](const float (*p)[4], float r, float g, float b, ID3D11DepthStencilState* state)
        {
            Constants c; memcpy(c.m, M, sizeof M); memcpy(c.p, p, 64); const float k[4] = {r, g, b, 1}; memcpy(c.color, k, 16); ctx->UpdateSubresource(cb.Get(), 0, nullptr, &c, 0, 0);
            ctx->VSSetShader(vs.Get(), nullptr, 0); ctx->PSSetShader(ps.Get(), nullptr, 0); ctx->VSSetConstantBuffers(0, 1, cb.GetAddressOf()); ctx->PSSetConstantBuffers(0, 1, cb.GetAddressOf());
            ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP); ctx->RSSetState(rs.Get()); ctx->OMSetDepthStencilState(state, 0x80); ctx->Draw(4, 0);
        };
        auto rectangle = [&](float (*p)[4], float x, float y, float z, float w, float h, float yaw) { for (int i = 0; i < 4; i++) { const float u = (i == 1 || i == 2 ? 1 : -1) * w, v = (i >= 2 ? 1 : -1) * h; p[i][0] = x + u * std::cos(yaw); p[i][1] = y + v; p[i][2] = z + u * std::sin(yaw); p[i][3] = 1; } };
        float mirror[4][4], p[4][4]; const bool close = run % 5 == 4; // the last kind reaches behind the camera
        const float mz = close ? -1.f : rnd(-20, -2), yaw = close ? 1.2f : rnd(-1.2f, 1.2f); rectangle(mirror, rnd(-.2f, .2f) * -mz, 0, mz, close ? 3.f : -mz * .4f, close ? 1.f : -mz * .3f, yaw);
        quad(mirror, 0, 1, 0, normal.Get());
        for (int i = 0; i < 6; i++) { const float z = rnd(-40, -.5f); rectangle(p, rnd(-.6f, .6f) * z, rnd(-.4f, .4f) * z, z, rnd(.02f, .2f) * -z, rnd(.02f, .3f) * -z, rnd(-1, 1)); quad(p, .2f + .1f * i, 0, .4f, normal.Get()); }
        ctx->CopyResource(color0.Get(), color.Get()); ctx->CopyResource(depth0.Get(), depth.Get());

        auto step = [&](const float (*q)[4], int s, const float* c, void* view = nullptr) { float clip[4][4]; for (int i = 0; i < 4; i++) for (int row = 0; row < 4; row++) { clip[i][row] = 0; for (int k = 0; k < 4; k++) clip[i][row] += M[row * 4 + k] * q[i][k]; } event(draw(clip[0], c, s, view)); };
        const float fill[4] = {1, 1, 0, 1}, blue[4] = {0, 0, 1, 1};
        event(1000);
        step(mirror, 0, black); step(mirror, 1, fill);
        ComPtr<ID3D11VertexShader> v2; ComPtr<ID3D11RasterizerState> r2; ComPtr<ID3D11DepthStencilState> d2; ComPtr<ID3D11Buffer> b2; ComPtr<ID3D11ShaderResourceView> srv0; UINT ref, one = 1; D3D11_VIEWPORT p2{}; ctx->VSGetShader(&v2, nullptr, nullptr); ctx->RSGetState(&r2); ctx->OMGetDepthStencilState(&d2, &ref); ctx->VSGetConstantBuffers(0, 1, &b2); ctx->RSGetViewports(&one, &p2);
        Expect(v2 == vs && r2 == rs && d2 == normal && b2 == cb && ref == 0x80 && p2.Width == W, "state survives");
        // Stands for the reflection: behind the mirror's plane, so only right if the depth was cleared.
        rectangle(p, -500, 0, -900, 500, 900, 0); quad(p, 1, 0, 0, masked.Get());
        rectangle(p, 0, 0, -500, 60, 400, 0); quad(p, 1, 0, 0, masked.Get()); step(p, 2, blue);
        step(mirror, 3, black, tintView); freeTint(tintView);
        ctx->PSGetShaderResources(0, 1, &srv0); Expect(!srv0, "texture slot survives");
        event(1001);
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
                const float by[3] = {.5f * k0 + k1 + .25f * k2 + k3, k0 + .5f * k1 + .25f * k2 + k3, k0 + k1 + .25f * k2 + .5f * k3}; const float got[3] = {float(is >> 16 & 255), float(is >> 8 & 255), float(is & 255)};
                bool ok = false; for (const uint32_t c : {0xFF0000u, 0xFFFF00u, 0x0000FFu}) { bool all = true; for (int k = 0; k < 3; k++) all &= std::abs(got[k] - float(c >> (16 - 8 * k) & 255) * by[k]) <= 12; ok |= all; }
                (format == DXGI_FORMAT_R11G11B10_FLOAT ? tintOffHdr : tintOff) += !ok; depthOff += std::abs(after[i + 1] - before[i + 1]) > 1e-5f * std::max(before[i + 1], 1e-3f) + 2e-6f;
            }
            else if (was == 0x00FF00) { marked++; if (is == 0xFF0000) reds++; else if (is == 0xFFFF00) fills++; else if (is == 0x0000FF) blues++; else wrong++; depthOff += std::abs(after[i + 1] - before[i + 1]) > 1e-5f * std::max(before[i + 1], 1e-3f) + 2e-6f; }
            else
            {
                blocked++;
                // Restore wrote the surface's depth there, so this is how far the thing in front was from it, in metres.
                if (is != was) { const double w = f * n / (f - n), k = n / (f - n), gap = std::abs(w / (before[i + 1] + k) - w / (after[i + 1] + k)); spill++; worst = std::max(worst, gap); farSpill += gap > .002; }
                else depthOff += after[i + 1] != before[i + 1];
            }
            stencilLeft += after[i + 2] != 5;
        }
    }
    printf("masks: %ld samples in mirrors (%ld reflection, %ld background, %ld painted), %ld outside | not drawn %ld, spilled %ld (up to %.2f mm in front of the surface), depth off %ld, stencil off %ld\n", marked, reds, fills, blues, blocked, wrong, spill, worst * 1000, depthOff, stencilLeft);
    // Things that touch the surface may lose samples, nothing else.
    Expect(!wrong && !farSpill && spill * 10000 < blocked && !depthOff && !stencilLeft && reds > 1000 && fills > 1000 && blues > 1000, "masks");
    printf("tint: %ld samples, wrong %ld, in the game's format %ld\n", tinted, tintOff, tintOffHdr); 
    // An RTX 3080 Ti averages the samples of a pixel when it multiplies 8 bit MSAA colors, WARP does not. The game has the other format.
    Expect(tinted > 100000 && !tintOffHdr && tintOff * 200 < tinted, "tint");
    // The culling has a timer of its own that overlaps.
    CD3D11_QUERY_DESC outerDesc(D3D11_QUERY_TIMESTAMP_DISJOINT); ComPtr<ID3D11Query> outer; dev->CreateQuery(&outerDesc, &outer);
    float ms = 0, total = 0; int count = 0; const auto start = std::chrono::steady_clock::now(); ctx->Flush();
    while (count == 0 && std::chrono::steady_clock::now() - start < std::chrono::seconds(5)) { ctx->Begin(outer.Get()); event(1000); ctx->End(outer.Get()); event(1001); ctx->Flush(); std::this_thread::sleep_for(std::chrono::milliseconds(5)); count += time(&ms); total += ms; }
    printf("timer: %d pairs, %.3f ms each\n", count, count ? total / count : 0.f); Expect(count > 0 && total >= 0 && total / count < 100, "timer");
    printf(failures ? "FAILED %d\n" : "ALL PASSED\n", failures); return failures != 0;
}
