// Cuts meshes into parts. The game deletes its own copy of a mesh once the GPU has it, so it is copied back from there.
//
// Main thread:   ClusterRead asks for a mesh, ClusterTake tells which parts are its own.
// Render thread: Update.
// Worker:        Build, one thread for each mesh.
#define NOMINMAX
#include "clusters.h"
#include <wrl/client.h>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <thread>
#include <vector>

using Microsoft::WRL::ComPtr;
#define EXPORT extern "C" __declspec(dllexport)

namespace
{
constexpr int PartSize = 32;        // triangles
constexpr int MaxExact = 64;        // Meshes with fewer triangles keep them, because a single one can be as large as a house.
constexpr uint32_t MaxParts = 2'000'000, FirstCapacity = 65536;

enum Format { Float32, Float16 };
enum Kind { None, Boxes, Triangles }; // the same as in ViewCulling.cs and culling.hlsl. A triangle takes the place of two boxes.

struct Range { int first, count, baseVertex; };

struct Mesh
{
    enum State { Wanted, Copying, Building, Built, Ready };
    std::atomic<int> state{Wanted};
    int id = 0, stride = 0, offset = 0, format = 0, indexSize = 0;
    ComPtr<ID3D11Buffer> source[2], staging[2]; // vertices, indices
    D3D11_MAPPED_SUBRESOURCE mapped[2]{};
    uint32_t size[2]{};
    std::vector<Range> ranges;
    std::vector<Box> parts;
    int kind = None, first = 0;
};

std::mutex access; // to the lists
std::vector<std::shared_ptr<Mesh>> meshes; // those that are on their way
std::vector<std::shared_ptr<Mesh>> uploads;
uint32_t used; // parts

// Render thread
ComPtr<ID3D11Device> owner;
ComPtr<ID3D11Buffer> buffer;
ComPtr<ID3D11ShaderResourceView> view;
uint32_t capacity;

struct Point { float at[3]; };
struct Triangle { Point corners[3]; };

float FromHalf(uint16_t value)
{
    const int exponent = value >> 10 & 31, mantissa = value & 1023;
    const float size = exponent ? std::ldexp(1.f + mantissa / 1024.f, exponent - 15) : std::ldexp(mantissa / 1024.f, -14);
    return value & 0x8000 ? -size : size;
}

Box Around(const Triangle* first, const Triangle* last)
{
    float low[3]{1e30f, 1e30f, 1e30f}, high[3]{-1e30f, -1e30f, -1e30f};
    for (; first < last; first++)
        for (const auto& corner : first->corners)
            for (int k = 0; k < 3; k++)
            {
                low[k] = std::min(low[k], corner.at[k]);
                high[k] = std::max(high[k], corner.at[k]);
            }
    Box box;
    for (int k = 0; k < 3; k++)
    {
        box.center[k] = (low[k] + high[k]) / 2;
        box.extents[k] = (high[k] - low[k]) / 2;
    }
    return box;
}

// Halves along the longest side until the parts are small enough.
void Split(Triangle* first, Triangle* last, std::vector<Box>& parts)
{
    const Box box = Around(first, last);
    const auto count = last - first;
    if (count <= PartSize)
    {
        parts.push_back(box);
        return;
    }
    const int axis = int(std::max_element(box.extents, box.extents + 3) - box.extents);
    const auto middle = first + (count / 2 + PartSize - 1) / PartSize * PartSize; // so that all but one are full
    std::nth_element(first, middle, last, [axis](const Triangle& a, const Triangle& b)
    {
        return a.corners[0].at[axis] + a.corners[1].at[axis] + a.corners[2].at[axis]
            < b.corners[0].at[axis] + b.corners[1].at[axis] + b.corners[2].at[axis];
    });
    Split(first, middle, parts);
    Split(middle, last, parts);
}

bool ReadTriangles(const Mesh& mesh, std::vector<Triangle>& triangles)
{
    const auto* vertices = (const uint8_t*)mesh.mapped[0].pData;
    const auto* indices = (const uint8_t*)mesh.mapped[1].pData;
    const uint32_t positionSize = mesh.format == Float32 ? 12 : 6;
    for (const auto& range : mesh.ranges)
    {
        if (range.first < 0 || range.count < 0 || (uint64_t(range.first) + range.count) * mesh.indexSize > mesh.size[1])
            return false;
        for (int i = range.first; i + 2 < range.first + range.count; i += 3)
        {
            Triangle triangle;
            for (int corner = 0; corner < 3; corner++)
            {
                const auto* index = indices + size_t(i + corner) * mesh.indexSize;
                const int64_t vertex = range.baseVertex + int64_t(mesh.indexSize == 2 ? *(const uint16_t*)index : *(const uint32_t*)index);
                if (vertex < 0 || uint64_t(vertex) * mesh.stride + mesh.offset + positionSize > mesh.size[0])
                    return false;
                const auto* position = vertices + vertex * mesh.stride + mesh.offset;
                for (int k = 0; k < 3; k++)
                    triangle.corners[corner].at[k] = mesh.format == Float32 ? ((const float*)position)[k] : FromHalf(((const uint16_t*)position)[k]);
            }
            triangles.push_back(triangle);
        }
    }
    return !triangles.empty();
}

void Build(const std::shared_ptr<Mesh>& mesh)
{
    try
    {
        std::vector<Triangle> triangles;
        if (ReadTriangles(*mesh, triangles))
        {
            if (triangles.size() <= MaxExact)
            {
                for (const auto& triangle : triangles)
                {
                    Box pair[2]{};
                    memcpy(pair, &triangle, sizeof triangle);
                    mesh->parts.insert(mesh->parts.end(), pair, pair + 2);
                }
                mesh->kind = Triangles;
            }
            else
            {
                Split(triangles.data(), triangles.data() + triangles.size(), mesh->parts);
                mesh->kind = Boxes;
            }
        }
    }
    catch (...) // out of memory
    {
        mesh->parts.clear();
        mesh->kind = None;
    }
    mesh->state = Mesh::Built;
}

bool Copy(ID3D11Device* device, ID3D11DeviceContext* context, Mesh& mesh)
{
    for (int i = 0; i < 2; i++)
    {
        D3D11_BUFFER_DESC desc;
        mesh.source[i]->GetDesc(&desc);
        mesh.size[i] = desc.ByteWidth;
        CD3D11_BUFFER_DESC stagingDesc(desc.ByteWidth, 0, D3D11_USAGE_STAGING, D3D11_CPU_ACCESS_READ);
        if (FAILED(device->CreateBuffer(&stagingDesc, nullptr, &mesh.staging[i])))
            return false;
        context->CopySubresourceRegion(mesh.staging[i].Get(), 0, 0, 0, 0, mesh.source[i].Get(), 0, nullptr);
        mesh.source[i].Reset();
    }
    return true;
}

// Returns false while the GPU is not done.
bool Open(ID3D11DeviceContext* context, Mesh& mesh, bool& failed)
{
    for (int i = 0; i < 2; i++)
    {
        if (mesh.mapped[i].pData)
            continue;
        const auto result = context->Map(mesh.staging[i].Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mesh.mapped[i]);
        if (result == DXGI_ERROR_WAS_STILL_DRAWING)
            return false;
        failed |= FAILED(result);
    }
    return true;
}

void Close(ID3D11DeviceContext* context, Mesh& mesh)
{
    for (int i = 0; i < 2; i++)
    {
        if (mesh.mapped[i].pData)
            context->Unmap(mesh.staging[i].Get(), 0);
        mesh.mapped[i] = {};
        mesh.staging[i].Reset();
        mesh.source[i].Reset();
    }
}

bool Grow(ID3D11Device* device, ID3D11DeviceContext* context, uint32_t needed)
{
    uint32_t next = std::max(capacity, FirstCapacity);
    while (next < needed)
        next *= 2;
    if (buffer && next == capacity)
        return true;
    ComPtr<ID3D11Buffer> larger;
    ComPtr<ID3D11ShaderResourceView> largerView;
    CD3D11_BUFFER_DESC desc(next * sizeof(Box), D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_DEFAULT, 0, D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, sizeof(Box));
    if (FAILED(device->CreateBuffer(&desc, nullptr, &larger)) || FAILED(device->CreateShaderResourceView(larger.Get(), nullptr, &largerView)))
        return false;
    if (buffer)
        context->CopySubresourceRegion(larger.Get(), 0, 0, 0, 0, buffer.Get(), 0, nullptr);
    buffer = larger;
    view = largerView;
    capacity = next;
    return true;
}
}

void Clusters::Update(ID3D11Device* device, ID3D11DeviceContext* context)
{
    std::lock_guard lock(access);
    for (const auto& mesh : meshes)
    {
        if (mesh->state == Mesh::Wanted)
            mesh->state = Copy(device, context, *mesh) ? Mesh::Copying : Mesh::Built;
        else if (mesh->state == Mesh::Copying)
        {
            bool failed = false;
            if (!Open(context, *mesh, failed))
                continue;
            mesh->state = failed ? Mesh::Built : Mesh::Building;
            if (failed)
                continue;
            try
            {
                std::thread(Build, mesh).detach();
            }
            catch (...)
            {
                mesh->state = Mesh::Built;
            }
        }
        else if (mesh->state == Mesh::Built)
        {
            Close(context, *mesh);
            mesh->state = Mesh::Ready;
        }
    }
}

ID3D11ShaderResourceView* Clusters::Parts(ID3D11Device* device, ID3D11DeviceContext* context)
{
    std::lock_guard lock(access);
    if (owner.Get() != device)
    {
        if (owner)
            return nullptr;
        owner = device;
    }
    if (!uploads.empty() && !Grow(device, context, used))
        return nullptr;
    for (const auto& mesh : uploads)
    {
        const CD3D11_BOX place(UINT(mesh->first * sizeof(Box)), 0, 0, UINT((mesh->first + mesh->parts.size()) * sizeof(Box)), 1, 1);
        context->UpdateSubresource(buffer.Get(), 0, &place, mesh->parts.data(), 0, 0);
    }
    uploads.clear();
    return view.Get();
}

// Asks for the parts of a mesh. ranges: first index, number of indices and base vertex of what is drawn as triangles.
EXPORT void ClusterRead(int id, ID3D11Buffer* vertices, int stride, int offset, int format, ID3D11Buffer* indices, int indexSize,
    const int* ranges, int rangeCount)
{
    auto mesh = std::make_shared<Mesh>();
    mesh->id = id;
    mesh->source[0] = vertices;
    mesh->source[1] = indices;
    mesh->stride = stride;
    mesh->offset = offset;
    mesh->format = format;
    mesh->indexSize = indexSize;
    mesh->ranges.assign((const Range*)ranges, (const Range*)ranges + rangeCount);
    std::lock_guard lock(access);
    meshes.push_back(mesh);
}

// The next mesh that is done. Returns 0 if there is none. first and count are in parts, or triangles count once.
EXPORT int ClusterTake(int* id, int* first, int* count, int* kind)
{
    std::lock_guard lock(access);
    const auto done = std::find_if(meshes.begin(), meshes.end(), [](const auto& mesh) { return mesh->state == Mesh::Ready; });
    if (done == meshes.end())
        return 0;
    const auto mesh = *done;
    meshes.erase(done);
    if (used + mesh->parts.size() > MaxParts)
        mesh->kind = None;
    *id = mesh->id;
    *kind = mesh->kind;
    *first = mesh->first = (int)used;
    *count = mesh->kind == None ? 0 : int(mesh->parts.size()) / (mesh->kind == Triangles ? 2 : 1);
    if (mesh->kind == None)
        return 1;
    used += (uint32_t)mesh->parts.size();
    uploads.push_back(mesh);
    return 1;
}
