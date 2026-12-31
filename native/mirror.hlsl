// A mirror's mesh in the camera's image, for masks and for what its surface does to the reflection. See mirror.cpp.

cbuffer Mirror : register(b0)
{
    float4x4 projMat;
    float3x4 modelViewMat;
    float4 color;
    float height; // Mirror normal * incidence ray
    float reflectivity; // straight on
};

#ifdef MIRROR_VERTEX
// Precise: both variants have to cover the same samples.
void main(float3 vertex : POSITION, out float3 viewPosition : VIEW_POSITION, out precise float4 position : SV_Position)
{
    viewPosition = mul(modelViewMat, float4(vertex, 1));
    position = mul(projMat, float4(viewPosition, 1));
#ifdef FAR_PLANE
    // Unity's depth is reversed. Every vertex, so nothing gets clipped that was marked.
    position.z = 0;
#endif
}
#elif defined(MIRROR_SURFACE)
float4 main(float3 viewPosition : VIEW_POSITION) : SV_Target
{
    // Fresnel, as approximated by Schlick: the shallower the angle, the more is reflected. The rest is lost.
    const float facing = saturate(height / length(viewPosition));
    const float away = 1 - facing, square = away * away;
    return reflectivity + (1 - reflectivity) * square * square * away;
}
#else
float4 main() : SV_Target
{
    return color;
}
#endif
