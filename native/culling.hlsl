// Occlusion test of world space boxes against the depth buffer of the same frame.
// Depth is reversed as in Unity on D3D11: 1 is near, 0 is far. "Farthest" is therefore the minimum.

cbuffer Params : register(b0)
{
    row_major float4x4 viewProj; // rows, for mul(viewProj, column vector)
    uint2 sourceFirst, sourceLast; // the part that is read, in texels of the level read. For the test, in pixels
    uint2 screenSize;            // of the depth buffer, in pixels
    uint boxCount;
    uint levelCount;
    float minPixels;   // smaller objects count as occluded
    uint directionCount;
    uint sphereCount;
    float shadowDrop;  // metres below an object that its shadow is followed
    uint2 targetFirst; // the first texel that is written
    uint firstBox;
    uint mark;         // the stencil value of the view
    uint firstChunk;
    float eyeDepth;    // z of the eye in clip space
    float guard;       // of a view: how much wider than the screen it counts
    uint unused;
    float4 directions[4]; // xyz: of the directional lights with shadows
    float4 spheres[16];   // xyz, range: of the other lights with shadows
};

#define TILE_SHIFT 2 // level 0 of the pyramid covers 4x4 pixels per texel

#define NOTHING 2    // nearer than everything: where a view has no pixels

#if defined(REDUCE_DEPTH) || defined(REDUCE_LEVEL)

#if !defined(MARKED)
Texture2D<float> source : register(t0);
float Read(int2 place) { return source.Load(int3(place, 0)); }
#elif MARKED == 1
Texture2D<float> source : register(t0);
Texture2D<uint2> stencil : register(t1);
float Read(int2 place) { return stencil.Load(int3(place, 0)).y == mark ? source.Load(int3(place, 0)) : NOTHING; }
#else
Texture2DMS<float> source : register(t0);
Texture2DMS<uint2> stencil : register(t1);
float Read(int2 place)
{
    float farthest = NOTHING;
    [unroll] for (uint i = 0; i < MARKED; i++) // the number of samples, because asking the texture for it takes twice as long
        if (stencil.Load(place, i).y == mark)
            farthest = min(farthest, source.Load(place, i));
    return farthest;
}
#endif
RWTexture2D<float> target : register(u0);

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
#ifdef REDUCE_DEPTH
    const uint factor = 1u << TILE_SHIFT;
#else
    const uint factor = 2;
#endif
    const uint2 place = id.xy + targetFirst;
    if (any(place * factor > sourceLast))
        return;
    float farthest = NOTHING;
    [unroll] for (uint y = 0; y < factor; y++)
        [unroll] for (uint x = 0; x < factor; x++)
            farthest = min(farthest, Read(clamp(place * factor + uint2(x, y), sourceFirst, sourceLast)));
    target[place] = farthest;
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
    int2 first = clamp(floor(float2(volume.low.x + 1, 1 - volume.high.y) * .5 * size) - 1, -1, size);
    int2 final = clamp(floor(float2(volume.high.x + 1, 1 - volume.low.y) * .5 * size) + 1, -1, size);
    if (any(first > (int2)sourceLast) || any(final < (int2)sourceFirst))
        return true; // beside the view
    first = max(first, (int2)sourceFirst);
    final = min(final, (int2)sourceLast);

    // The finest level where the rectangle covers at most 4x4 texels.
    int2 from = first >> TILE_SHIFT, to = final >> TILE_SHIFT;
    uint level = 0;
    while (level + 1 < levelCount && any(to - from > 3))
    {
        level++;
        from >>= 1;
        to >>= 1;
    }
    float farthest = NOTHING;
    for (int y = from.y; y <= to.y; y++)
        for (int x = from.x; x <= to.x; x++)
            farthest = min(farthest, pyramid.Load(int3(x, y, level)));
    return volume.high.z < farthest;
}

#ifdef TEST_VIEW

// What a mirror shows is only what is in front of it. Its plane is the near plane of the view, so a box that crosses it
// is cut there. In front of the eye too, which can be beside the box.
#define MOST 6 // corners of a quad that was cut twice
#define SEEN 64 // added to the result of an object if one of its parts is visible

struct Shape
{
    float4 corners[8];
    bool isCut;
};

float4 ToClip(float3 place) { return mul(viewProj, float4(place, 1)); }
bool IsBehind(float4 clip) { return clip.z > clip.w || clip.w < 1e-3; }

void Cut(inout float4 points[MOST], inout uint count, uint plane)
{
    float4 result[MOST];
    uint next = 0;
    for (uint i = 0; i < count; i++)
    {
        const float4 a = points[i], b = points[i + 1 < count ? i + 1 : 0];
        const float da = plane ? a.w - 1e-3 : a.w - a.z, db = plane ? b.w - 1e-3 : b.w - b.z;
        if (da >= 0 && next < MOST)
            result[next++] = a;
        if ((da >= 0) != (db >= 0) && next < MOST)
        {
            float4 between = lerp(a, b, da / (da - db));
            if (!plane)
                between.z = between.w;
            result[next++] = between;
        }
    }
    count = next;
    [unroll] for (uint j = 0; j < MOST; j++)
        points[j] = j < next ? result[j] : 0;
}

void Include(inout Volume volume, float4 clip)
{
    const float3 ndc = clip.xyz / clip.w;
    volume.low = min(volume.low, ndc);
    volume.high = max(volume.high, ndc);
}

// towardsEye: metres that it is moved after the cut, so that it stays in front of the mirror.
void IncludeCut(inout Volume volume, inout float4 points[MOST], uint count, float towardsEye)
{
    Cut(points, count, 0);
    Cut(points, count, 1);
    for (uint i = 0; i < count; i++)
    {
        points[i].z += towardsEye / points[i].w * eyeDepth;
        Include(volume, points[i]);
    }
}

Volume Empty()
{
    Volume volume = (Volume)0;
    volume.low = 1e30;
    volume.high = -1e30;
    return volume;
}

Shape ShapeOf(float3 center, float3 right, float3 up, float3 forward)
{
    Shape shape;
    shape.isCut = false;
    [unroll] for (uint i = 0; i < 8; i++)
    {
        shape.corners[i] = ToClip(center + (i & 1 ? right : -right) + (i & 2 ? up : -up) + (i & 4 ? forward : -forward));
        shape.isCut = shape.isCut || IsBehind(shape.corners[i]);
    }
    return shape;
}

Volume VolumeOf(Shape shape)
{
    Volume volume = Empty();
    if (!shape.isCut)
        [unroll] for (uint i = 0; i < 8; i++)
            Include(volume, shape.corners[i]);
    else
        for (uint face = 0; face < 6; face++)
        {
            // The two axes along the face, and the side it is on.
            const uint u = 1u << (face / 2 + 1) % 3, v = 1u << (face / 2 + 2) % 3, side = face & 1 ? 1u << face / 2 : 0;
            float4 points[MOST] = { shape.corners[side], shape.corners[side | u], shape.corners[side | u | v], shape.corners[side | v], (float4)0, (float4)0 };
            IncludeCut(volume, points, 4, 0);
        }
    return volume;
}

// While the camera turns, what is just beside the screen counts too, if the mirror goes on there.
bool IsHidden(Volume volume)
{
    if (volume.high.x < volume.low.x)
        return true; // all of it is behind the mirror
    const uint2 last = screenSize - 1;
    if (guard > 1 && all(volume.low.xy < guard) && all(volume.high.xy > -guard)
        && ((volume.low.x < -1 && sourceFirst.x == 0) || (volume.high.x > 1 && sourceLast.x == last.x)
            || (volume.high.y > 1 && sourceFirst.y == 0) || (volume.low.y < -1 && sourceLast.y == last.y)))
        return false;
    return IsOccluded(volume);
}

#ifdef TEST_PARTS

struct Instance { float4 rows[3]; };                   // from the mesh to the world
struct Chunk { uint item, instance, firstPart, count; }; // up to 64 parts of one object. The top bit of count: triangles

StructuredBuffer<Instance> instances : register(t2);
StructuredBuffer<Chunk> chunks : register(t3);
StructuredBuffer<Box> parts : register(t4); // or half a triangle each: its corners one after the other

[numthreads(64, 1, 1)]
void main(uint3 group : SV_GroupID, uint index : SV_GroupIndex)
{
    const Chunk chunk = chunks[firstChunk + group.x];
    if (index >= (chunk.count & 0x7FFFFFFF))
        return;
    const uint known = results[chunk.item];
    if ((known & 3) != VISIBLE || (known & SEEN))
        return;
    const float4 rows[3] = instances[chunk.instance].rows;
    const float3x4 toWorld = float3x4(rows[0], rows[1], rows[2]);
    Volume volume;
    if (chunk.count >> 31)
    {
        const Box a = parts[chunk.firstPart + 2 * index], b = parts[chunk.firstPart + 2 * index + 1];
        const float3 corners[3] = { a.center, a.extents, b.center };
        float4 points[MOST];
        [unroll] for (uint i = 0; i < MOST; i++)
            points[i] = i < 3 ? ToClip(mul(toWorld, float4(corners[min(i, 2)], 1))) : 0;
        volume = Empty();
        IncludeCut(volume, points, 3, MARGIN);
    }
    else
    {
        const Box box = parts[chunk.firstPart + index];
        const float3x3 axes = transpose((float3x3)toWorld);
        const float3 size = max(float3(length(axes[0]), length(axes[1]), length(axes[2])), 1e-5);
        const float3 extents = box.extents + MARGIN / size;
        volume = VolumeOf(ShapeOf(mul(toWorld, float4(box.center, 1)), axes[0] * extents.x, axes[1] * extents.y, axes[2] * extents.z));
    }
    if (!IsHidden(volume))
        InterlockedOr(results[chunk.item], SEEN);
}

#else

[numthreads(64, 1, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= boxCount)
        return;
    const Box box = boxes[firstBox + id.x];
    const float3 extents = box.extents + MARGIN;
    const Shape shape = ShapeOf(box.center, float3(extents.x, 0, 0), float3(0, extents.y, 0), float3(0, 0, extents.z));
    uint outside = 31;
    [unroll] for (uint i = 0; i < 8; i++)
    {
        const float4 clip = shape.corners[i];
        outside &= (clip.x < -clip.w ? 1 : 0) | (clip.x > clip.w ? 2 : 0) | (clip.y < -clip.w ? 4 : 0) | (clip.y > clip.w ? 8 : 0)
            | (clip.z > clip.w ? 16 : 0);
    }
    if (outside)
    {
        // Beside the screen, where a turn could bring it into view. Unity leaves it out until then.
        results[firstBox + id.x] = outside & 16 ? OCCLUDED : NEAR_OFFSCREEN;
        return;
    }
    const Volume volume = VolumeOf(shape);
    uint object = IsHidden(volume) ? OCCLUDED : VISIBLE;
    const float2 pixels = (volume.high.xy - volume.low.xy) * .5 * screenSize;
    if (object == VISIBLE && !shape.isCut && max(pixels.x, pixels.y) < minPixels)
        object = OCCLUDED | TINY;
    results[firstBox + id.x] = object;
}

#endif

#else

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

#endif
