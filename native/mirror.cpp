// Counts visible pixels, see counter.h, and measures GPU time, see gpu_timer.h. Unity has no functions for either.
//
// Render thread: OnMirrorEvent, called by Unity through CommandBuffer.IssuePluginEventAndData. Changes no state of Direct3D.
// Main thread:   everything else.
//
// Unity and the plugin call plain functions and only pass numbers, so everything that lasts is global.
#include "../src/Common/NativeEnums.cs"
#include "counter.h"
#include "gpu_timer.h"

#include <d3d11.h>
#include <wrl/client.h>

#include <cstdint>

using Microsoft::WRL::ComPtr;

namespace
{
constexpr int RING_SIZE = 4096; // far more counts than two frames need

GpuTimers timers;
PixelCounters counters;

struct PreparedCount
{
    PixelCounters::Ticket ticket;
    UINT samples;
};
PreparedCount prepared[RING_SIZE];
int nextPrepared;
PixelCounters::Query* openCount; // only used on the render thread

ComPtr<ID3D11Device> device;

void __stdcall OnMirrorEvent(int id, void* data)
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
    case BEGIN_COUNT:
    {
        const auto& count = prepared[reinterpret_cast<std::intptr_t>(data)];
        openCount = counters.Begin(context.Get(), count.ticket, count.samples);
        break;
    }
    case END_COUNT:
        counters.End(context.Get(), openCount);
        openCount = nullptr;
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
    }
}
}

#define EXPORT extern "C" __declspec(dllexport)

EXPORT void* MirrorGetRenderEvent() { return (void*)&OnMirrorEvent; }
EXPORT int MirrorGetVersion() { return 4; } // same as in Native.cs

// Any texture of the device will do. Once, before the first event. Returns 0 if it fails.
EXPORT int MirrorCreate(ID3D11Resource* texture)
{
    if (!texture)
        return 0;
    ComPtr<ID3D11Device> textureDevice;
    texture->GetDevice(&textureDevice);
    if (FAILED(timers.CreateObjects(textureDevice.Get())) || FAILED(counters.CreateObjects(textureDevice.Get())))
        return 0;
    device = textureDevice;
    return 1;
}

// A counter of visible pixels, for one user. Returns -1 if there are too many.
EXPORT int CounterCreate() { return counters.Create(); }

// Returns the index for BEGIN_COUNT, which counts everything that is drawn until END_COUNT. Samples: per pixel.
EXPORT int CounterPrepare(int counter, INT64 key, int samples)
{
    const int index = nextPrepared;
    nextPrepared = (nextPrepared + 1) % RING_SIZE;
    prepared[index] = {counters.NewTicket(counter, key), UINT(samples)};
    return index;
}

// How many pixels were visible, a few frames ago. The oldest first. Returns 0 if there is no other.
EXPORT int CounterTake(int counter, INT64* key, int* pixels) { return counters.Take(counter, key, pixels); }

// The camera is somewhere else now: what was drawn until now is not counted. Other counters keep theirs.
EXPORT void CounterForget(int counter) { counters.Forget(counter); }

// GPU time in milliseconds of everything between the time events of a clock since the last call, and how many pairs that were.
EXPORT int MirrorTakeTime(int clock, float* ms) { return timers.Take(clock, ms); }
