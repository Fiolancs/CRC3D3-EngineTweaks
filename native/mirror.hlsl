// A mirror's rectangle in the camera's image, for masks and for what its surface does to the reflection. See mirror.cpp.

cbuffer Quad : register(b0)
{
    float4 corners[4]; // in clip space, in order around the rectangle
    float4 color;
    float4 rays[4]; // from the eye to the corners, and in w how far the eye is from the mirror's plane
    float reflectivity; // straight on
    bool hasTint;
};

Texture2D tint : register(t0); // what the surface multiplies the reflection by, stretched over the rectangle
SamplerState smooth : register(s0);

#ifdef MIRROR_VERTEX
void main(uint id : SV_VertexID, out float2 place : PLACE, out float4 ray : RAY, out float4 position : SV_Position)
{
    const uint corner = id ^ (id >> 1); // 0 1 3 2, as a strip
    place = float2(corner == 1 || corner == 2, corner >= 2);
    ray = rays[corner];
    position = corners[corner];
}
#elif defined(MIRROR_SURFACE)
float4 main(float2 place : PLACE, float4 ray : RAY) : SV_Target
{
    const float4 surface = tint.Sample(smooth, place);
    // Fresnel, as approximated by Schlick: the shallower the angle, the more is reflected. The rest is lost.
    const float facing = saturate(ray.w / length(ray.xyz));
    const float away = 1 - facing, square = away * away;
    const float reflected = reflectivity + (1 - reflectivity) * square * square * away;
    return (hasTint ? surface : 1) * reflected;
}
#else
float4 main() : SV_Target
{
    return color;
}
#endif
