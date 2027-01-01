// Passes for a mirror's mesh. They set up the stencil and depth for the reflection, which Unity draws, and then tint and
// darken it.
//
// The stencil value is 0x7F + the mirror's nesting depth.
//
// The plugin sets these for each view:
//                             mirror in the main view   mirror in a mirror
//   _MirrorParentStencilRef   0x80, to be written       of the view it is in, to compare with
//   _MirrorParentStencilComp  Always                    Equal
//   _MirrorEnterStencilOp     Replace                   IncrementSaturate
//   _MirrorStencilRef         0x80                      0x7F + its depth
//   _MirrorRestoreStencilOp   Zero                      DecrementSaturate
// The main view has stencil values from the game, so nothing is compared there.
Shader "EngineTweaks/Mirror"
{
    Properties
    {
        _Tint ("Tint", 2D) = "white" {}
    }

    HLSLINCLUDE
    #pragma target 5.0
    #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

    TEXTURE2D(_Tint);
    SAMPLER(sampler_Tint);
    float4 _Tint_ST;
    // From the plugin.
    float4 _MirrorBackground; // the camera's background color, for views without a sky
    float _MirrorReflectivity; // straight on

    struct Surface
    {
        float2 uv : TEXCOORD0;
        float3 world : TEXCOORD1;
        float3 normal : TEXCOORD2;
        precise float4 position : SV_Position; // all passes have to cover the same samples
    };

    Surface OnSurface(float3 vertex : POSITION, float3 normal : NORMAL, float2 uv : TEXCOORD0)
    {
        Surface output;
        output.uv = TRANSFORM_TEX(uv, _Tint);
        output.world = TransformObjectToWorld(vertex);
        output.normal = TransformObjectToWorldNormal(normal);
        output.position = TransformWorldToHClip(output.world);
        return output;
    }

    // Every vertex, so nothing gets clipped that ENTER wrote.
    Surface OnFarPlane(float3 vertex : POSITION, float3 normal : NORMAL, float2 uv : TEXCOORD0)
    {
        Surface output = OnSurface(vertex, normal, uv);
        output.position.z = output.position.w * UNITY_RAW_FAR_CLIP_VALUE;
        return output;
    }

    void Nothing() { }

    float4 Background() : SV_Target { return _MirrorBackground; }

    float4 TintAndDarken(Surface input) : SV_Target
    {
        // Fresnel, as approximated by Schlick: the shallower the angle, the more is reflected. The rest is lost.
        const float facing = saturate(dot(normalize(input.normal), normalize(GetCameraPositionWS() - input.world)));
        const float away = 1 - facing, square = away * away;
        const float reflected = _MirrorReflectivity + (1 - _MirrorReflectivity) * square * square * away;
        return float4(SAMPLE_TEXTURE2D(_Tint, sampler_Tint, input.uv).rgb * reflected, 1);
    }
    ENDHLSL

    SubShader
    {
        Cull Back

        Pass
        {
            Name "DEPTH_PREPASS"
            ZTest LEqual ZWrite On ColorMask 0
            Stencil { Ref [_MirrorParentStencilRef] Comp [_MirrorParentStencilComp] }
            HLSLPROGRAM
            #pragma vertex OnSurface
            #pragma fragment Nothing
            ENDHLSL
        }

        // Counts visible pixels, with a depth bias towards the camera.
        Pass
        {
            Name "COUNT"
            ZTest LEqual ZWrite Off ColorMask 0
            Offset -0.02, -1024
            Stencil { Ref [_MirrorParentStencilRef] Comp [_MirrorParentStencilComp] }
            HLSLPROGRAM
            #pragma vertex OnSurface
            #pragma fragment Nothing
            ENDHLSL
        }

        // Writes the stencil where the mirror is visible.
        Pass
        {
            Name "ENTER"
            ZTest LEqual ZWrite Off ColorMask 0
            Stencil { Ref [_MirrorParentStencilRef] Comp [_MirrorParentStencilComp] Pass [_MirrorEnterStencilOp] }
            HLSLPROGRAM
            #pragma vertex OnSurface
            #pragma fragment Nothing
            ENDHLSL
        }

        // Empties it for the reflection.
        Pass
        {
            Name "CLEAR"
            ZTest Always ZWrite On
            Stencil { Ref [_MirrorStencilRef] Comp Equal }
            HLSLPROGRAM
            #pragma vertex OnFarPlane
            #pragma fragment Background
            ENDHLSL
        }

        // Finishes the reflection: tints it, puts the depth of the surface back and the stencil of the view it is in.
        Pass
        {
            Name "RESTORE"
            ZTest Always ZWrite On ColorMask RGB
            Blend DstColor Zero
            Stencil { Ref [_MirrorStencilRef] Comp Equal Pass [_MirrorRestoreStencilOp] }
            HLSLPROGRAM
            #pragma vertex OnSurface
            #pragma fragment TintAndDarken
            ENDHLSL
        }
    }
}
