Shader "BrgParticle/Standard"
{
    Properties
    {
        _BaseMap("Texture", 2D) = "white" {}
        [HDR] _BaseColor("Tint", Color) = (1, 1, 1, 1)
        [HideInInspector] _Tiles("Tiles", Vector) = (1, 1, 0, 0)
        [HideInInspector] _PivotOffset("Pivot Offset", Vector) = (0, 0, 0, 0)
        [HideInInspector] _ParticleKind("Primitive", Float) = 0
        [HideInInspector] _RenderAlignment("Alignment", Float) = 0
        [HideInInspector] _MeshFlipIsUv("Mesh Flip UV", Float) = 0
        [HideInInspector] _ParticleLit("Lit", Float) = 0
        [HideInInspector] _SoftDistance("Depth Fade", Float) = 0
        [HideInInspector] _Cutoff("Alpha Clip", Float) = 0.5
        [HideInInspector] _ZWrite("Z Write", Float) = 0
        [HideInInspector] _Src("Source Blend", Float) = 5
        [HideInInspector] _Dst("Destination Blend", Float) = 10
        [HideInInspector] _Cull("Cull", Float) = 0
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent" "RenderType" = "Transparent" }
        Cull [_Cull]

        Pass
        {
            Name "Particles"
            Tags { "LightMode" = "UniversalForwardOnly" }
            Blend [_Src] [_Dst]
            ZWrite [_ZWrite]
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex ParticleVert
            #pragma fragment ParticleFrag
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile_local _ BRGPARTICLE_COMPACT_BILLBOARD BRGPARTICLE_TRAIL_STRIP
            #pragma multi_compile_local _ _ALPHATEST_ON
            #pragma multi_compile_local _ _FLIPBOOKBLENDING_ON
            #pragma multi_compile_local _ _SOFTPARTICLES_ON
            #pragma multi_compile_local _ BRGPARTICLE_LIT
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS
            #include "ParticleCommon.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            ZWrite On
            ColorMask 0
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex ParticleVert
            #pragma fragment ParticleDepth
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile_local _ BRGPARTICLE_COMPACT_BILLBOARD BRGPARTICLE_TRAIL_STRIP
            #pragma multi_compile_local _ _ALPHATEST_ON
            #pragma multi_compile_local _ _FLIPBOOKBLENDING_ON
            #include "ParticleCommon.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            ZWrite On
            ColorMask 0
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex ParticleVert
            #pragma fragment ParticleDepth
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile_local _ BRGPARTICLE_COMPACT_BILLBOARD BRGPARTICLE_TRAIL_STRIP
            #pragma multi_compile_local _ _ALPHATEST_ON
            #pragma multi_compile_local _ _FLIPBOOKBLENDING_ON
            #define BRGPARTICLE_SHADOW_CASTER 1
            #include "ParticleCommon.hlsl"
            ENDHLSL
        }
    }
}
