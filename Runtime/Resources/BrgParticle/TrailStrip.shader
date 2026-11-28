Shader "BrgParticle/TrailStrip"
{
    Properties
    {
        _BaseMap("Texture", 2D) = "white" {}
        [HDR] _BaseColor("Tint", Color) = (1, 1, 1, 1)
        [HideInInspector] _Tiles("Tiles", Vector) = (1, 1, 0, 0)
        [HideInInspector] _PivotOffset("Pivot Offset", Vector) = (0, 0, 0, 0)
        [HideInInspector] _ParticleKind("Primitive", Float) = 4
        [HideInInspector] _RenderAlignment("Alignment", Float) = 0
        [HideInInspector] _MeshFlipIsUv("Mesh Flip UV", Float) = 0
        [HideInInspector] _ParticleLit("Lit", Float) = 0
        [HideInInspector] _SoftDistance("Depth Fade", Float) = 0
        [HideInInspector] _Cutoff("Alpha Clip", Float) = 0.5
        [HideInInspector] _ZWrite("Z Write", Float) = 0
        [HideInInspector] _Src("Source Blend", Float) = 5
        [HideInInspector] _Dst("Destination Blend", Float) = 1
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent" "RenderType" = "Transparent" }
        Cull Off

        Pass
        {
            Name "Trail"
            Tags { "LightMode" = "UniversalForwardOnly" }
            Blend [_Src] [_Dst]
            ZWrite [_ZWrite]
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex TrailStripVert
            #pragma fragment ParticleFrag
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile_local _ _ALPHATEST_ON
            #pragma multi_compile_local _ _SOFTPARTICLES_ON
            #define BRGPARTICLE_TRAIL_STRIP 1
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
            #pragma vertex TrailStripVert
            #pragma fragment ParticleDepth
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile_local _ _ALPHATEST_ON
            #define BRGPARTICLE_TRAIL_STRIP 1
            #include "ParticleCommon.hlsl"
            ENDHLSL
        }
    }
}
