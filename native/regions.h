// GPU time of the regions that are named for RenderDoc, for a profile of the whole frame.
//
// All of a frame's timestamps share one disjoint query, so hundreds of regions cost little more than one. A region's
// time includes those inside it. Everything but Take is called on the render thread.
#pragma once
#include <d3d11.h>
#include <wrl/client.h>
#include <atomic>
#include <vector>

template <int MaxNames>
class RegionTimes
{
    template <class T> using ComPtr = Microsoft::WRL::ComPtr<T>;
    static constexpr size_t MaxStamps = 4096; // in a frame

    struct Region { int name; size_t begin, end; };
    struct Frame
    {
        ComPtr<ID3D11Query> disjoint;
        std::vector<ComPtr<ID3D11Query>> stamps; // kept for the next time, grows to what a frame needs
        std::vector<Region> regions;             // only finished ones
        size_t used = 0;
        bool busy = false;
    };

    Frame frames[8]; // read a few frames late
    Frame* current = nullptr;
    std::vector<Region> open;
    std::vector<UINT64> times;
    std::atomic<float> ms[MaxNames];
    std::atomic<int> counts[MaxNames], lost{0};

    static bool Create(ID3D11DeviceContext* context, D3D11_QUERY kind, ComPtr<ID3D11Query>& query)
    {
        ComPtr<ID3D11Device> owner;
        CD3D11_QUERY_DESC desc(kind);
        context->GetDevice(&owner);
        return SUCCEEDED(owner->CreateQuery(&desc, &query));
    }

    // False: it could not be made, or there are too many.
    static bool Stamp(ID3D11DeviceContext* context, Frame& frame, size_t& index)
    {
        if (frame.used == frame.stamps.size())
        {
            ComPtr<ID3D11Query> query;
            if (frame.used == MaxStamps || !Create(context, D3D11_QUERY_TIMESTAMP, query))
                return false;
            frame.stamps.push_back(query);
        }
        index = frame.used++;
        context->End(frame.stamps[index].Get());
        return true;
    }

    // False: the GPU has not finished it.
    bool Read(ID3D11DeviceContext* context, Frame& frame)
    {
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT clock;
        if (context->GetData(frame.disjoint.Get(), &clock, sizeof clock, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK)
            return false;
        times.resize(frame.used);
        for (size_t i = 0; i < frame.used; i++)
            if (context->GetData(frame.stamps[i].Get(), &times[i], sizeof times[i], D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK)
                return false;
        if (clock.Disjoint)
            lost++;
        else
            for (const auto& region : frame.regions)
            {
                ms[region.name].fetch_add(float(times[region.end] - times[region.begin]) * 1000.f / clock.Frequency);
                counts[region.name]++;
            }
        return true;
    }

public:
    // For a new device: what was asked of the old one never arrives.
    void Reset()
    {
        for (auto& frame : frames)
            frame = {};
        current = nullptr;
        open.clear();
    }

    void BeginFrame(ID3D11DeviceContext* context)
    {
        EndFrame(context);
        for (auto& frame : frames)
            if (frame.busy && Read(context, frame))
                frame.busy = false;
        for (auto& frame : frames)
        {
            if (frame.busy)
                continue;
            if (!frame.disjoint && !Create(context, D3D11_QUERY_TIMESTAMP_DISJOINT, frame.disjoint))
                break;
            frame.busy = true;
            frame.used = 0;
            frame.regions.clear();
            current = &frame;
            context->Begin(frame.disjoint.Get());
            return;
        }
        lost++;
    }

    void EndFrame(ID3D11DeviceContext* context)
    {
        if (current)
            context->End(current->disjoint.Get());
        current = nullptr;
        open.clear();
    }

    void Begin(ID3D11DeviceContext* context, int name)
    {
        if (!current)
            return;
        Region region{name, 0, 0};
        if (!Stamp(context, *current, region.begin))
            region.name = -1; // its end must not end another
        open.push_back(region);
    }

    void End(ID3D11DeviceContext* context)
    {
        if (!current || open.empty())
            return;
        Region region = open.back();
        open.pop_back();
        if (region.name >= 0 && Stamp(context, *current, region.end))
            current->regions.push_back(region);
    }

    // Since the last call. From any thread.
    int Take(int name, float* total)
    {
        *total = ms[name].exchange(0);
        return counts[name].exchange(0);
    }

    // Frames without times: the GPU was too far behind, or changed its clock.
    int TakeLost() { return lost.exchange(0); }
};
