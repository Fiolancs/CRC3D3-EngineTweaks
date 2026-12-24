// Occlusion test of world space boxes against the depth buffer of the same frame.
// Depth is reversed as in Unity on D3D11: 1 is near, 0 is far. "Farthest" is therefore the minimum.

cbuffer Params : register(b0)
{
    row_major float4x4 viewProj; // rows, for mul(viewProj, column vector)
    uint2 sourceSize;            // of the level read, in texels
    uint2 screenSize;            // of the depth buffer, in pixels
    uint boxCount;
    uint levelCount;
    float minPixels;   // smaller objects count as occluded
    uint directionCount;
    uint sphereCount;
    float shadowDrop;  // metres below an object that its shadow is followed
    float2 unused;
    float4 directions[4]; // xyz: of the directional lights with shadows
    float4 spheres[16];   // xyz, range: of the other lights with shadows
};

#define TILE_SHIFT 2 // level 0 of the pyramid covers 4x4 pixels per texel

#if defined(REDUCE_DEPTH) || defined(REDUCE_LEVEL)

Texture2D<float> source : register(t0);
RWTexture2D<float> target : register(u0);

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
#ifdef REDUCE_DEPTH
    const uint factor = 1u << TILE_SHIFT;
#else
    const uint factor = 2;
#endif
    const uint2 last = sourceSize - 1;
    if (any(id.xy * factor > last))
        return;
    float farthest = 1;
    [unroll] for (uint y = 0; y < factor; y++)
        [unroll] for (uint x = 0; x < factor; x++)
            farthest = min(farthest, source.Load(int3(min(id.xy * factor + uint2(x, y), last), 0)));
    target[id.xy] = farthest;
}

#else

struct Box { float3 center; float3 extents; }; // a negative extents.x is a sphere of that radius

Texture2D<float> pyramid : register(t0);
StructuredBuffer<Box> boxes : register(t1);
RWStructuredBuffer<uint> results : register(u0);

#define FAR_OFFSCREEN 0
#define VISIBLE 1
#define OCCLUDED 2
#define NEAR_OFFSCREEN 3 // close enough to come into view before the next result arrives

#define GUARD 1.5         // size of the "near" zone relative to the screen
#define GUARD_BEHIND 3.0  // metres behind the camera
#define MARGIN 0.02       // metres added to every box, so that a flat object cannot occlude itself
#define SHADOW_LENGTH 300.0
#define TINY 16           // added to the result of an object that is only hidden because of its size

struct Volume
{
    float3 low, high;
    uint outside, farOutside;
    bool crossesNear;
};

void Add(inout Volume volume, float3 corner)
{
    const float4 clip = mul(viewProj, float4(corner, 1));
    const float guard = clip.w * GUARD;
    volume.outside &= (clip.x < -clip.w ? 1 : 0) | (clip.x > clip.w ? 2 : 0) | (clip.y < -clip.w ? 4 : 0)
        | (clip.y > clip.w ? 8 : 0) | (clip.z > clip.w ? 16 : 0) | (clip.z < 0 ? 32 : 0);
    volume.farOutside &= (clip.x < -guard ? 1 : 0) | (clip.x > guard ? 2 : 0) | (clip.y < -guard ? 4 : 0)
        | (clip.y > guard ? 8 : 0) | (clip.w < -GUARD_BEHIND ? 16 : 0) | (clip.z < 0 ? 32 : 0);
    volume.crossesNear = volume.crossesNear || clip.w <= 1e-5 || clip.z > clip.w;
    const float3 ndc = clip.xyz / max(clip.w, 1e-5);
    volume.low = min(volume.low, ndc);
    volume.high = max(volume.high, ndc);
}

bool IsOccluded(Volume volume)
{
    // Row 0 of the target is the top, y = 1. One pixel wider, against rounding and MSAA edges.
    const float2 size = screenSize;
    const int2 first = clamp(floor(float2(volume.low.x + 1, 1 - volume.high.y) * .5 * size) - 1, 0, size - 1);
    const int2 final = clamp(floor(float2(volume.high.x + 1, 1 - volume.low.y) * .5 * size) + 1, 0, size - 1);

    // The finest level where the rectangle covers at most 4x4 texels.
    int2 from = first >> TILE_SHIFT, to = final >> TILE_SHIFT;
    uint level = 0;
    while (level + 1 < levelCount && any(to - from > 3))
    {
        level++;
        from >>= 1;
        to >>= 1;
    }
    float farthest = 1;
    for (int y = from.y; y <= to.y; y++)
        for (int x = from.x; x <= to.x; x++)
            farthest = min(farthest, pyramid.Load(int3(x, y, level)));
    return volume.high.z < farthest;
}

uint Classify(Volume volume)
{
    if (volume.farOutside)
        return FAR_OFFSCREEN;
    if (volume.outside)
        return NEAR_OFFSCREEN;
    if (volume.crossesNear)
        return VISIBLE;
    return IsOccluded(volume) ? OCCLUDED : VISIBLE;
}

// Bits 0-1: the object itself. Bits 2-3: everything its shadow can fall on. Bit 4: TINY.
[numthreads(64, 1, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= boxCount)
        return;
    const Box box = boxes[id.x];
    float3 right = float3(1, 0, 0), up = float3(0, 1, 0), forward = float3(0, 0, 1);
    float3 extents = box.extents + MARGIN;
    if (box.extents.x < 0)
    {
        // A cube around the sphere that faces the camera, so that its front is exactly the nearest point.
        extents = MARGIN - box.extents.x;
        forward = normalize(viewProj[3].xyz);
        right = normalize(cross(viewProj[1].xyz, forward));
        up = cross(forward, right);
    }
    right *= extents.x;
    up *= extents.y;
    forward *= extents.z;
    Volume volume;
    volume.low = 1e30;
    volume.high = -1e30;
    volume.outside = volume.farOutside = 63;
    volume.crossesNear = false;
    uint i;
    [unroll] for (i = 0; i < 8; i++)
        Add(volume, box.center + (i & 1 ? right : -right) + (i & 2 ? up : -up) + (i & 4 ? forward : -forward));

    uint object = Classify(volume);
    const float2 pixels = (volume.high.xy - volume.low.xy) * .5 * screenSize;
    const bool tiny = object == VISIBLE && !volume.crossesNear && max(pixels.x, pixels.y) < minPixels;
    if (tiny)
        object = OCCLUDED;

    uint shadow = OCCLUDED;
    if (!tiny)
    {
        // A lamp throws shadows in every direction, so whatever it reaches keeps its shadow.
        for (uint s = 0; s < sphereCount && shadow != VISIBLE; s++)
        {
            const float3 away = max(abs(box.center - spheres[s].xyz) - extents, 0);
            if (dot(away, away) <= spheres[s].w * spheres[s].w)
                shadow = VISIBLE;
        }
        for (uint d = 0; d < directionCount && shadow != VISIBLE; d++)
        {
            const float3 light = directions[d].xyz;
            const float3 sweep = light * min((2 * extents.y + shadowDrop) / max(abs(light.y), .05), SHADOW_LENGTH);
            Volume swept = volume;
            [unroll] for (i = 0; i < 8; i++)
                Add(swept, box.center + sweep + (i & 1 ? right : -right) + (i & 2 ? up : -up) + (i & 4 ? forward : -forward));
            const uint result = Classify(swept);
            // The most visible of all lights counts.
            if (result == VISIBLE || (result == NEAR_OFFSCREEN && shadow != VISIBLE) || (result == FAR_OFFSCREEN && shadow == OCCLUDED))
                shadow = result;
        }
    }
    results[id.x] = object | shadow << 2 | (tiny ? TINY : 0);
}

#endif
