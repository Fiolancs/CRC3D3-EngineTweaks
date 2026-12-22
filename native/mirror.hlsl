// A mirror's rectangle in the camera's image, for masks. See mirror.cpp.

cbuffer Quad : register(b0)
{
    float4 corners[4]; // in clip space, in order around the rectangle
    float4 color;
};

Texture2D tint : register(t0); // what the surface multiplies the reflection by, stretched over the rectangle
SamplerState smooth : register(s0);

#ifdef MIRROR_VERTEX
void main(uint id : SV_VertexID, out float2 place : PLACE, out float4 position : SV_Position)
{
    const uint corner = id ^ (id >> 1); // 0 1 3 2, as a strip
    place = float2(corner == 1 || corner == 2, corner >= 2);
    position = corners[corner];
}
#elif defined(MIRROR_TINT)
float4 main(float2 place : PLACE) : SV_Target
{
    return tint.Sample(smooth, place);
}
#else
float4 main() : SV_Target
{
    return color;
}
#endif
