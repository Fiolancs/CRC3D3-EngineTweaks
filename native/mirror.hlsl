// A mirror's mesh in the camera's image, for masks and for what its surface does to the reflection. See mirror.cpp.

cbuffer Mirror : register(b0)
{
    float4x4 toClip; // from the mesh
    float4x4 toEye; // from the mesh to the world, as seen from the eye
    float4 color;
    float4 area; // of the mesh, in x and y: the least, and 1 / size
    float height; // how far the eye is from the mirror's plane
    float reflectivity; // straight on
    bool hasTint;
    bool toFarPlane;
};

Texture2D tint : register(t0); // what the surface multiplies the reflection by, stretched over the area
SamplerState smooth : register(s0);

#ifdef MIRROR_VERTEX
void main(float3 vertex : POSITION, out float2 place : PLACE, out float3 ray : RAY, out float4 position : SV_Position)
{
    place = (vertex.xy - area.xy) * area.zw;
    ray = mul(toEye, float4(vertex, 1)).xyz;
    position = mul(toClip, float4(vertex, 1));
    // Every vertex, so nothing gets clipped that was marked.
    if (toFarPlane)
        position.z = 0;
}
#elif defined(MIRROR_SURFACE)
float4 main(float2 place : PLACE, float3 ray : RAY) : SV_Target
{
    const float4 surface = tint.Sample(smooth, place);
    // Fresnel, as approximated by Schlick: the shallower the angle, the more is reflected. The rest is lost.
    const float facing = saturate(height / length(ray));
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
