// Counts visible pixels on the GPU, for any number of users that know nothing of each other. Each has a system of its
// own, and gives what it counts whatever keys it likes.
//
// Main thread:   Create, Take, and NewTicket when a draw is queued.
// Render thread: Begin and End around the draw, Collect.
#pragma once
#include <d3d11_1.h>
#include <wrl/client.h>

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <mutex>
#include <vector>

class PixelCounters
{
public:
    static constexpr int MAX_SYSTEMS = 16;

    // What a queued draw counts. System -1: nothing.
    struct Ticket
    {
        int system;
        std::int64_t key;
    };
    struct Query
    {
        Microsoft::WRL::ComPtr<ID3D11Query> query;
        Ticket ticket;
        std::uint32_t samples;
        bool isBusy = false;
    };

    HRESULT CreateObjects(ID3D11Device* device)
    {
        const CD3D11_QUERY_DESC desc(D3D11_QUERY_OCCLUSION);
        for (auto& query : queries)
        {
            if (const HRESULT result = device->CreateQuery(&desc, &query.query); FAILED(result))
                return result;
        }
        return S_OK;
    }

    // Returns -1 if there are too many.
    int Create(void) { return systemCount < MAX_SYSTEMS ? systemCount++ : -1; }

    Ticket NewTicket(int system, std::int64_t key) const
    {
        return system >= 0 && system < systemCount ? Ticket{system, key} : Ticket{-1, 0};
    }

    // Null if nothing is to be counted, or if all queries are in use: then this one is left out for a frame.
    Query* Begin(ID3D11DeviceContext* context, const Ticket& ticket, std::uint32_t samples)
    {
        if (ticket.system < 0)
            return nullptr;
        for (auto& query : queries)
        {
            if (query.isBusy)
                continue;
            query.isBusy = true;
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
            std::uint64_t passed;
            if (!query.isBusy || context->GetData(query.query.Get(), &passed, sizeof passed, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK)
                continue;
            query.isBusy = false;
            auto& system = systems[query.ticket.system];
            std::lock_guard lock(system.lock);
            if (system.arrived.size() < 4096) // nobody takes them
                system.arrived.push_back({query.ticket.key, int(passed / query.samples)});
        }
    }

    // The oldest first. Returns false if there is no other.
    bool Take(int index, std::int64_t* key, int* pixels)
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
        std::int64_t key;
        int pixels;
    };
    struct System
    {
        std::mutex lock; // for arrived
        std::vector<Count> arrived, taken;
        std::size_t next = 0;
    };

    Query queries[1024];
    System systems[MAX_SYSTEMS];
    std::atomic<int> systemCount{0};
};
