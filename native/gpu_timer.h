// Measures GPU time between two marks, for several clocks. They may overlap, the marks of one may not.
//
// Main thread:   Take.
// Render thread: Open and Close.
#pragma once
#include <d3d11.h>
#include <wrl/client.h>

#include <atomic>

class GpuTimers
{
public:
    static constexpr int CLOCK_COUNT = 2;

    HRESULT CreateObjects(ID3D11Device* device)
    {
        const CD3D11_QUERY_DESC disjointDesc(D3D11_QUERY_TIMESTAMP_DISJOINT), timeDesc(D3D11_QUERY_TIMESTAMP);
        for (auto& timer : timers)
        {
            if (const HRESULT result = device->CreateQuery(&disjointDesc, &timer.disjoint); FAILED(result))
                return result;
            if (const HRESULT result = device->CreateQuery(&timeDesc, &timer.begin); FAILED(result))
                return result;
            if (const HRESULT result = device->CreateQuery(&timeDesc, &timer.end); FAILED(result))
                return result;
        }
        return S_OK;
    }

    void Open(ID3D11DeviceContext* context, int clock)
    {
        Close(context, clock);
        Collect(context);
        for (auto& timer : timers)
        {
            if (timer.isBusy)
                continue;
            timer.isBusy = true;
            timer.clock = clock;
            open[clock] = &timer;
            context->Begin(timer.disjoint.Get());
            context->End(timer.begin.Get());
            break;
        }
    }

    void Close(ID3D11DeviceContext* context, int clock)
    {
        auto& timer = open[clock];
        if (!timer)
            return;
        context->End(timer->end.Get());
        context->End(timer->disjoint.Get());
        timer = nullptr;
    }

    // The time of a clock since the last call, and how many pairs of marks that were.
    int Take(int clock, float* ms)
    {
        *ms = 0;
        if (clock < 0 || clock >= CLOCK_COUNT)
            return 0;
        *ms = gpuMs[clock].exchange(0, std::memory_order_relaxed);
        return timed[clock].exchange(0, std::memory_order_relaxed);
    }

private:
    struct Timer
    {
        Microsoft::WRL::ComPtr<ID3D11Query> disjoint, begin, end;
        int clock = 0;
        bool isBusy = false;
    };

    // Never waits for the GPU.
    void Collect(ID3D11DeviceContext* context)
    {
        for (auto& timer : timers)
        {
            if (!timer.isBusy || &timer == open[timer.clock])
                continue;
            D3D11_QUERY_DATA_TIMESTAMP_DISJOINT clock;
            UINT64 begin, end;
            if (context->GetData(timer.disjoint.Get(), &clock, sizeof clock, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK
                || context->GetData(timer.begin.Get(), &begin, sizeof begin, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK
                || context->GetData(timer.end.Get(), &end, sizeof end, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK)
                continue;
            timer.isBusy = false;
            if (clock.Disjoint)
                continue;
            gpuMs[timer.clock].fetch_add(float(end - begin) * 1000.f / clock.Frequency, std::memory_order_relaxed);
            timed[timer.clock].fetch_add(1, std::memory_order_relaxed);
        }
    }

    Timer timers[64]; // a few a frame, read a few frames late
    Timer* open[CLOCK_COUNT]{};
    std::atomic<int> timed[CLOCK_COUNT];
    std::atomic<float> gpuMs[CLOCK_COUNT];
};
