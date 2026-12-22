// Compares the GPU test with an exact CPU reference on random scenes, outside the game.
#define NOMINMAX
#include <d3d11.h>
#include <wrl/client.h>
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <random>
#include <vector>
using Microsoft::WRL::ComPtr;
struct Box { float c[3], e[3]; };
struct Lights { float directions[4][4], spheres[16][4]; int directionCount, sphereCount; float drop; };
template <class T> T Get(HMODULE m, const char* n) { return (T)GetProcAddress(m, n); }
static int failures;
static void Expect(bool ok, const char* what) { if (!ok) { failures++; printf("FAIL %s\n", what); } }

int main()
{
    auto lib = LoadLibraryA("CRC3D_Culling.dll");
    if (!lib) { puts("no dll"); return 1; }
    auto event = (void(__stdcall*)(int))Get<void* (*)()>(lib, "CullGetRenderEvent")();
    auto submit = Get<int (*)(const Box*, int, const float*, const Lights*, float, ID3D11Texture2D*, int)>(lib, "CullSubmit");
    auto fetch = Get<int (*)(uint32_t*, int, int*, float*)>(lib, "CullFetch");
    auto error = Get<int (*)()>(lib, "CullTakeError");

    ComPtr<ID3D11Device> dev; ComPtr<ID3D11DeviceContext> ctx;
    if (FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_DEBUG, nullptr, 0, D3D11_SDK_VERSION, &dev, nullptr, &ctx))
        && FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &dev, nullptr, &ctx))) return 1;
    ComPtr<ID3D11InfoQueue> messages; dev.As(&messages); printf("debug layer: %s\n", messages ? "on" : "not installed");

    std::mt19937 rng(1); auto rnd = [&](float a, float b) { return std::uniform_real_distribution<float>(a, b)(rng); };
    const int sizes[][2] = {{2560, 1440}, {1920, 1080}, {1366, 767}, {333, 1}, {5, 777}};
    for (int run = 0; run < 15; run++)
    {
        const int W = sizes[run % 5][0], H = sizes[run % 5][1];
        // Reversed depth, flipped y, like GL.GetGPUProjectionMatrix(proj, true). Camera at the origin looking along -z.
        const float n = .1f, f = 1000, t = 1 / std::tan(.6f), asp = float(W) / H;
        float P[16]{}; P[0] = t / asp; P[5] = -t; P[10] = n / (f - n); P[14] = f * n / (f - n); P[11] = -1;
        // Undo the flip for the test: y up in clip space means row 0 is the top.
        P[5] = t;
        std::vector<float> depth(W * H, 0.f);
        for (int q = 0; q < 40; q++)
        {   // random rectangles at random distances
            const int x0 = int(rnd(-.2f, 1) * W), y0 = int(rnd(-.2f, 1) * H), x1 = x0 + int(rnd(.02f, .6f) * W), y1 = y0 + int(rnd(.02f, .6f) * H);
            const float dist = rnd(1, 60), z = (P[10] * -dist + P[14]) / dist;
            for (int y = std::max(0, y0); y < std::min(H, y1); y++) for (int x = std::max(0, x0); x < std::min(W, x1); x++) { auto& d = depth[y * W + x]; d = std::max(d, z); }
        }
        const bool typeless = run % 2;
        std::vector<uint64_t> wide; D3D11_SUBRESOURCE_DATA data{depth.data(), UINT(W * 4), 0};
        CD3D11_TEXTURE2D_DESC td(typeless ? DXGI_FORMAT_R32G8X24_TYPELESS : DXGI_FORMAT_R32_FLOAT, W, H, 1, 1, D3D11_BIND_SHADER_RESOURCE | (typeless ? D3D11_BIND_DEPTH_STENCIL : D3D11_BIND_RENDER_TARGET));
        if (typeless) { wide.resize(depth.size()); for (size_t i = 0; i < wide.size(); i++) memcpy(&wide[i], &depth[i], 4); data = {wide.data(), UINT(W * 8), 0}; }
        ComPtr<ID3D11Texture2D> tex; if (FAILED(dev->CreateTexture2D(&td, &data, &tex))) { puts("texture"); return 1; }

        std::vector<Box> B(20000 + run * 3000);
        for (auto& b : B) { const float d = std::exp(rnd(-1, 6)); b = {{rnd(-1.6f, 1.6f) * d, rnd(-1, 1) * d, -d * rnd(-.1f, 1)}, {std::exp(rnd(-4, 1.5f)), std::exp(rnd(-4, 1.5f)), std::exp(rnd(-4, 1.5f))}}; }
        // Every fifth is a sphere.
        for (size_t i = 0; i < B.size(); i += 5) B[i].e[0] = -std::max(B[i].e[0], .3f);
        // Leave the depth texture bound as a target and check that all state survives.
        ComPtr<ID3D11RenderTargetView> rtv; ComPtr<ID3D11DepthStencilView> dsv;
        if (typeless) { CD3D11_DEPTH_STENCIL_VIEW_DESC v(D3D11_DSV_DIMENSION_TEXTURE2D, DXGI_FORMAT_D32_FLOAT_S8X24_UINT); dev->CreateDepthStencilView(tex.Get(), &v, &dsv); }
        else dev->CreateRenderTargetView(tex.Get(), nullptr, &rtv);
        ctx->OMSetRenderTargets(rtv ? 1 : 0, rtv.GetAddressOf(), dsv.Get());
        CD3D11_BUFFER_DESC cbd(64, D3D11_BIND_CONSTANT_BUFFER); ComPtr<ID3D11Buffer> cb; dev->CreateBuffer(&cbd, nullptr, &cb); ctx->CSSetConstantBuffers(0, 1, cb.GetAddressOf());

        const float light[3] = {.48f, -.6f, .64f};
        Lights sun{}; for (int k = 0; k < 3; k++) sun.directions[0][k] = light[k]; sun.directionCount = 1; sun.drop = 10;
        const int slot = submit(B.data(), (int)B.size(), P, (run % 3) ? &sun : nullptr, 0, tex.Get(), run); Expect(slot >= 0, "submit");
        event(slot);
        ComPtr<ID3D11RenderTargetView> r2; ComPtr<ID3D11DepthStencilView> d2; ComPtr<ID3D11Buffer> c2;
        ctx->OMGetRenderTargets(1, &r2, &d2); ctx->CSGetConstantBuffers(0, 1, &c2);
        Expect(r2 == rtv && d2 == dsv && c2 == cb, "state restored");
        ctx->OMSetRenderTargets(0, nullptr, nullptr); ctx->Flush();

        std::vector<uint32_t> R(65536); int frame = -1, got = 0; float ms = 0;
        const auto start = std::chrono::steady_clock::now();
        while (!got && std::chrono::steady_clock::now() - start < std::chrono::seconds(5)) { event(-1); got = fetch(R.data(), 65536, &frame, &ms); }
        Expect(got == (int)B.size() && frame == run, "result count"); if (int e = error()) { printf("native error %d\n", e); failures++; }

        // Exact reference over every pixel the volume can touch: [0] the object, [1] with its shadow.
        int sphere[2]{}, sphereShadow[2]{}, sampled = 0, wrong[2]{}, wrongOff[2]{}, missed[2]{}, occ[2]{}, vis = 0, off = 0, nearOff = 0;
        for (size_t i = 0; i < B.size(); i++) for (int part = 0; part < ((run % 3) ? 2 : 1); part++)
        {
            if (B[i].e[0] < 0)
            {   // No point on the sphere, or on its way along the light, may be in front of the depth buffer.
                const int state = R[i] >> 2 * part & 3; const float rad = -B[i].e[0], reach = part ? std::min((2 * (rad + .02f) + 10) / .6f, 300.f) : 0;
                (part ? sphereShadow : sphere)[state == 2]++;
                for (int q = 0; q < 300 && state != 1; q++)
                {
                    float d[3] = {rnd(-1, 1), rnd(-1, 1), rnd(-1, 1)}; const float l = std::sqrt(d[0] * d[0] + d[1] * d[1] + d[2] * d[2]) + 1e-6f, s = rnd(0, reach);
                    const float x = B[i].c[0] + d[0] / l * rad + s * light[0], y = B[i].c[1] + d[1] / l * rad + s * light[1], z = B[i].c[2] + d[2] / l * rad + s * light[2];
                    const float cx = P[0] * x, cy = P[5] * y, cz = P[10] * z + P[14], cw = -z;
                    if (!(std::abs(cx) < cw && std::abs(cy) < cw && cz > 0 && cz < cw)) continue;
                    const int px = std::min(int((cx / cw + 1) / 2 * W), W - 1), py = std::min(int((1 - cy / cw) / 2 * H), H - 1);
                    if (state != 2 || cz / cw >= depth[py * W + px]) { wrong[part]++; break; }
                }
                continue;
            }
            const auto& b = B[i]; float lx = 1e9f, ly = 1e9f, hx = -1e9f, hy = -1e9f, hz = -1; bool nearCross = false; int out = 63;
            const float len = std::min((2 * b.e[1] + 10) / .6f, 300.f);
            for (int k = 0; k < 8 * (part + 1); k++)
            {
                const float s = k & 8 ? len : 0;
                const float x = b.c[0] + (k & 1 ? 1 : -1) * b.e[0] + s * light[0], y = b.c[1] + (k & 2 ? 1 : -1) * b.e[1] + s * light[1], z = b.c[2] + (k & 4 ? 1 : -1) * b.e[2] + s * light[2];
                const float cx = P[0] * x, cy = P[5] * y, cz = P[10] * z + P[14], cw = -z;
                out &= (cx < -cw) | (cx > cw) << 1 | (cy < -cw) << 2 | (cy > cw) << 3 | (cz > cw) << 4 | (cz < 0) << 5;
                if (cw <= n) { nearCross = true; continue; }
                lx = std::min(lx, cx / cw); hx = std::max(hx, cx / cw); ly = std::min(ly, cy / cw); hy = std::max(hy, cy / cw); hz = std::max(hz, cz / cw);
            }
            const int state = R[i] >> 2 * part & 3;
            if (!part) (state == 0 ? off : state == 1 ? vis : state == 3 ? nearOff : occ[0])++; else occ[1] += state == 2;
            if (state == 0 || state == 3)
            {   // The corner test cannot prove every case, so look for a point of the volume that is on screen.
                bool onScreen = false;
                for (int q = 0; q < 2000 && !out && !onScreen; q++)
                {
                    const float s = part ? rnd(0, len) : 0;
                    const float x = b.c[0] + rnd(-1, 1) * b.e[0] + s * light[0], y = b.c[1] + rnd(-1, 1) * b.e[1] + s * light[1], z = b.c[2] + rnd(-1, 1) * b.e[2] + s * light[2];
                    const float cx = P[0] * x, cy = P[5] * y, cz = P[10] * z + P[14], cw = -z;
                    onScreen = std::abs(cx) < cw && std::abs(cy) < cw && cz > 0 && cz < cw;
                }
                wrongOff[part] += onScreen; sampled += !out; continue;
            }
            if (nearCross) { if (state == 2) wrong[part]++; continue; }
            const int x0 = std::clamp(int(std::floor((lx + 1) / 2 * W)), 0, W - 1), x1 = std::clamp(int(std::floor((hx + 1) / 2 * W)), 0, W - 1);
            const int y0 = std::clamp(int(std::floor((1 - hy) / 2 * H)), 0, H - 1), y1 = std::clamp(int(std::floor((1 - ly) / 2 * H)), 0, H - 1);
            bool visible = false;
            for (int y = y0; y <= y1 && !visible; y++) for (int x = x0; x <= x1; x++) if (hz >= depth[y * W + x]) { visible = true; break; }
            if (state == 2 && visible) wrong[part]++;
            if (state == 1 && !visible && !out) missed[part]++;
        }
        printf("%dx%d %s: %zu boxes, far off %d, near off %d, visible %d, occluded %d + %d shadows | wrongly hidden %d + %d, wrongly offscreen %d + %d, missed %d + %d, sampled %d, spheres occluded %d of %d | GPU %.3f ms\n",
            W, H, typeless ? "depth" : "color", B.size(), off, nearOff, vis, occ[0], occ[1], wrong[0], wrong[1], wrongOff[0], wrongOff[1], missed[0], missed[1], sampled, sphere[1], sphere[0] + sphere[1], ms);
        Expect(!wrong[0] && !wrong[1] && !wrongOff[0] && !wrongOff[1], "correctness");
    }
    if (messages) for (UINT64 i = 0; i < std::min<UINT64>(messages->GetNumStoredMessages(), 10); i++)
    {   SIZE_T len = 0; messages->GetMessage(i, nullptr, &len); std::vector<char> buf(len); auto m = (D3D11_MESSAGE*)buf.data(); messages->GetMessage(i, m, &len);
        if (m->Severity <= D3D11_MESSAGE_SEVERITY_WARNING) { printf("D3D: %s\n", m->pDescription); failures++; } }
    {   // CullFindInside: random points of boxes and shadow volumes that are inside the planes must be found.
        auto find = Get<int (*)(const Box*, const uint8_t*, int, const float*, int, const Lights*, int*)>(lib, "CullFindInside");
        std::vector<Box> boxes(30000); std::vector<uint8_t> modes(boxes.size()); std::vector<int> found(boxes.size());
        const float light[3] = { .5f, -.7f, .51f }; Lights sun{}; for (int k = 0; k < 3; k++) sun.directions[0][k] = light[k]; sun.directionCount = 1; sun.drop = 10; int missing = 0, points = 0, total = 0; double ms = 0;
        for (int round = 0; round < 20; round++)
        {
            float planes[12][4];
            for (auto& p : planes) { float l = 0; for (int k = 0; k < 3; k++) { p[k] = rnd(-1, 1); l += p[k] * p[k]; } l = std::sqrt(l) + 1e-6f; for (int k = 0; k < 3; k++) p[k] /= l; p[3] = rnd(5, 25); }
            for (size_t i = 0; i < boxes.size(); i++) { modes[i] = uint8_t(i % 3); for (int k = 0; k < 3; k++) { boxes[i].c[k] = rnd(-60, 60); boxes[i].e[k] = rnd(.05f, 3); } }
            LARGE_INTEGER a, b, f; QueryPerformanceFrequency(&f); QueryPerformanceCounter(&a);
            const int n = find(boxes.data(), modes.data(), (int)boxes.size(), planes[0], 12, &sun, found.data());
            QueryPerformanceCounter(&b); ms += 1000.0 * (b.QuadPart - a.QuadPart) / f.QuadPart; total += n;
            std::vector<bool> has(boxes.size()); for (int i = 0; i < n; i++) has[found[i]] = true;
            for (size_t i = 0; i < boxes.size(); i++)
            {
                if (!modes[i]) { missing += has[i]; continue; }
                const float len = std::min((2 * boxes[i].e[1] + 10) / .7f, 300.f);
                for (int q = 0; q < 20; q++)
                {
                    const float s = modes[i] == 2 ? rnd(0, len) : 0; float x[3]; bool in = true;
                    for (int k = 0; k < 3; k++) x[k] = boxes[i].c[k] + rnd(-1, 1) * boxes[i].e[k] + s * light[k];
                    for (auto& p : planes) in &= p[0] * x[0] + p[1] * x[1] + p[2] * x[2] + p[3] > 1e-3f;
                    points += in; missing += in && !has[i];
                }
            }
        }
        printf("inside planes: 30000 boxes, %d found on average, %d points inside, missed %d | CPU %.3f ms\n", total / 20, points, missing, ms / 20);
        Expect(!missing && points > 1000, "find inside");
    }
    {   // Several lights have to give the most visible answer of each light alone, a lamp keeps what it reaches, and tiny is marked.
        const int W = 640, H = 360; std::vector<float> depth(W * H); for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) depth[y * W + x] = x < W / 2 ? .02f : 0;
        CD3D11_TEXTURE2D_DESC td(DXGI_FORMAT_R32_FLOAT, W, H, 1, 1, D3D11_BIND_SHADER_RESOURCE); D3D11_SUBRESOURCE_DATA data{depth.data(), W * 4, 0};
        ComPtr<ID3D11Texture2D> tex; dev->CreateTexture2D(&td, &data, &tex);
        const float n = .1f, f = 1000, t = 1 / std::tan(.6f); float P[16]{}; P[0] = t * H / W; P[5] = t; P[10] = n / (f - n); P[14] = f * n / (f - n); P[11] = -1;
        std::vector<Box> B(20000); for (auto& b : B) { const float d = std::exp(rnd(0, 5)); b = {{rnd(-3, 3) * d, rnd(-2, 2) * d, -d * rnd(-1, 1)}, {rnd(.01f, 2), rnd(.01f, 2), rnd(.01f, 2)}}; }
        auto test = [&](const Lights& l, float pixels) { std::vector<uint32_t> R(65536); int id, got = 0; float ms; event(submit(B.data(), (int)B.size(), P, &l, pixels, tex.Get(), 1)); ctx->Flush();
            const auto start = std::chrono::steady_clock::now(); while (!got && std::chrono::steady_clock::now() - start < std::chrono::seconds(5)) { event(-1); got = fetch(R.data(), 65536, &id, &ms); }
            Expect(got == (int)B.size(), "lights result count"); return R; };
        Lights a{}, b{}, both{}, lamps{}; const float da[3] = {.48f, -.6f, .64f}, db[3] = {-.8f, -.6f, 0};
        for (int k = 0; k < 3; k++) { a.directions[0][k] = both.directions[0][k] = da[k]; b.directions[0][k] = both.directions[1][k] = db[k]; }
        a.directionCount = b.directionCount = 1; both.directionCount = 2; a.drop = b.drop = both.drop = lamps.drop = 30;
        lamps.sphereCount = 2; const float s0[4] = {3, 1, -10, 8}, s1[4] = {-20, 0, 5, 15}; for (int k = 0; k < 4; k++) lamps.spheres[0][k] = s0[k], lamps.spheres[1][k] = s1[k];
        const auto ra = test(a, 0), rb = test(b, 0), rab = test(both, 0), rl = test(lamps, 0), rt = test(a, 100); int bad = 0, differ = 0, lit = 0, tiny = 0;
        const int rank[4] = {1, 3, 0, 2}; // occluded, far, near, visible
        for (size_t i = 0; i < B.size(); i++)
        {
            const int x = ra[i] >> 2 & 3, y = rb[i] >> 2 & 3, z = rab[i] >> 2 & 3; differ += x != y; bad += rank[z] != std::max(rank[x], rank[y]);
            bool in = false; for (auto s : {s0, s1}) { float q = 0; for (int k = 0; k < 3; k++) { const float w = std::max(std::abs(B[i].c[k] - s[k]) - B[i].e[k], 0.f); q += w * w; } in |= q <= s[3] * s[3]; }
            lit += in; bad += in && (rl[i] >> 2 & 3) != 1; bad += (ra[i] & 16) != 0;
            if (rt[i] & 16) { tiny++; bad += (rt[i] & 3) != 2 || (ra[i] & 3) != 1; } else bad += (rt[i] & 3) != (ra[i] & 3);
        }
        printf("lights: %d of 20000 differ between two suns, %d reached by a lamp, %d tiny, wrong %d\n", differ, lit, tiny, bad); Expect(!bad && differ > 100 && lit > 100 && tiny > 100, "lights");
        auto find = Get<int (*)(const Box*, const uint8_t*, int, const float*, int, const Lights*, int*)>(lib, "CullFindInside");
        const Box one{{0, 0, 0}, {1, 1, 1}}; const uint8_t mode = 2; const float plane[4] = {1, 0, 0, -6}; int found; Lights lamp{}; lamp.sphereCount = 1; lamp.spheres[0][0] = 4; lamp.spheres[0][3] = 5;
        Expect(find(&one, &mode, 1, plane, 1, &lamp, &found) == 1, "lamp shadow reaches view"); lamp.spheres[0][3] = 1; Expect(find(&one, &mode, 1, plane, 1, &lamp, &found) == 0, "lamp too far");
    }
    printf(failures ? "FAILED %d\n" : "ALL PASSED\n", failures);
    return failures != 0;
}
