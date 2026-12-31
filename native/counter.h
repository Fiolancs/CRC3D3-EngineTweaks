// Counts visible pixels on the GPU, for any number of users that know nothing of each other. Each has a system of its
// own, and gives what it counts whatever keys it likes.
//
// Main thread:   Create, Forget, Take, and Generation when a draw is queued.
// Render thread: Begin and End around the draw, Collect once a frame.
#pragma once
#include <d3d11_1.h>
#include <wrl/client.h>

#include <atomic>
#include <mutex>
#include <vector>

class PixelCounters
{
public:
    static constexpr int MAX_SYSTEMS = 16;

    // What a queued draw counts. System -1: nothing.
    struct Ticket
    {
        int system, generation;
        INT64 key;
    };
    struct Query
    {
        Microsoft::WRL::ComPtr<ID3D11Query> query;
        Ticket ticket;
        UINT samples;
        bool busy = false;
    };

    HRESULT CreateObjects(ID3D11Device* device)
    {
        const CD3D11_QUERY_DESC desc(D3D11_QUERY_OCCLUSION);
        for (auto& query : queries)
        {
            query = {};
            if (const HRESULT result = device->CreateQuery(&desc, &query.query); FAILED(result))
                return result;
        }
        return S_OK;
    }

    // Returns -1 if there are too many.
    int Create() { return systemCount < MAX_SYSTEMS ? systemCount++ : -1; }

    Ticket NewTicket(int system, INT64 key) const
    {
        return system >= 0 && system < systemCount ? Ticket{system, systems[system].generation, key} : Ticket{-1, 0, 0};
    }

    // Null if nothing is to be counted, or if all queries are in use: then this one is left out for a frame.
    Query* Begin(ID3D11DeviceContext* context, const Ticket& ticket, UINT samples)
    {
        if (ticket.system < 0)
            return nullptr;
        for (auto& query : queries)
        {
            if (query.busy)
                continue;
            query.busy = true;
            query.ticket = ticket;
            query.samples = samples;
            context->Begin(query.query.Get());
            return &query;
        }
        return nullptr;
    }

    static void End(ID3D11DeviceContext* context, Query* query)
    {
        if (query)
            context->End(query->query.Get());
    }

    // Never waits for the GPU.
    void Collect(ID3D11DeviceContext* context)
    {
        for (auto& query : queries)
        {
            UINT64 passed;
            if (!query.busy || context->GetData(query.query.Get(), &passed, sizeof passed, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK)
                continue;
            query.busy = false;
            auto& system = systems[query.ticket.system];
            std::lock_guard lock(system.lock);
            if (query.ticket.generation == system.generation && system.arrived.size() < 4096) // nobody takes them
                system.arrived.push_back({query.ticket.key, int(passed / query.samples)});
        }
    }

    // What this system has counted until now means nothing any more, also what is still on its way.
    void Forget(int index)
    {
        if (index < 0 || index >= systemCount)
            return;
        auto& system = systems[index];
        std::lock_guard lock(system.lock);
        ++system.generation;
        system.arrived.clear();
        system.taken.clear();
        system.next = 0;
    }

    // The oldest first. Returns false if there is no other.
    bool Take(int index, INT64* key, int* pixels)
    {
        if (index < 0 || index >= systemCount)
            return false;
        auto& system = systems[index];
        if (system.next == system.taken.size())
        {
            system.taken.clear();
            system.next = 0;
            std::lock_guard lock(system.lock);
            system.taken.swap(system.arrived);
        }
        if (system.next == system.taken.size())
            return false;
        *key = system.taken[system.next].key;
        *pixels = system.taken[system.next++].pixels;
        return true;
    }

private:
    struct Count
    {
        INT64 key;
        int pixels;
    };
    struct System
    {
        std::atomic<int> generation{0};
        std::mutex lock; // for arrived
        std::vector<Count> arrived, taken;
        size_t next = 0;
    };

    Query queries[1024];
    System systems[MAX_SYSTEMS];
    std::atomic<int> systemCount{0};
};
