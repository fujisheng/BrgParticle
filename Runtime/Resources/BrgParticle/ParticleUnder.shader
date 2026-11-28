Shader "BrgParticle/Under"
{
    Properties
    {
        _BaseMap("Texture", 2D) = "white" {}
        [HDR] _BaseColor("Tint", Color) = (1,1,1,1)
        [HideInInspector] _Tiles("Tiles", Vector) = (1,1,0,0)
        [HideInInspector] _PivotOffset("Pivot Offset", Vector) = (0,0,0,0)
        [HideInInspector] _ParticleKind("Primitive", Float) = 0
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
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent" "RenderType"="Transparent" }
        Cull Off
        ZWrite Off
        Pass
        {
            Tags { "LightMode"="BrgParticleUnder" }
            Blend SrcAlpha One
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex ParticleVert
            #pragma fragment ParticleFrag
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile_local _ BRGPARTICLE_COMPACT_BILLBOARD BRGPARTICLE_TRAIL_STRIP
            #pragma multi_compile_local _ _ALPHATEST_ON
            #pragma multi_compile_local _ _FLIPBOOKBLENDING_ON
            #pragma multi_compile_local _ _SOFTPARTICLES_ON
            #include "ParticleCommon.hlsl"
            ENDHLSL
        }
    }
}
