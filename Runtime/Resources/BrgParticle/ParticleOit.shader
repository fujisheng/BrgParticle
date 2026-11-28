Shader "BrgParticle/Oit"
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
        [HideInInspector] _Dst("Destination Blend", Float) = 10
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent" "RenderType"="Transparent" }
        Cull Off
        ZWrite Off
        Pass
        {
            Tags { "LightMode"="BrgParticleOit" }
            Blend 0 One One
            Blend 1 Zero OneMinusSrcColor
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex ParticleVert
            #pragma fragment FragOit
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile_local _ BRGPARTICLE_TRAIL_STRIP
            #pragma multi_compile_local _ _ALPHATEST_ON
            #pragma multi_compile_local _ _FLIPBOOKBLENDING_ON
            #pragma multi_compile_local _ BRGPARTICLE_LIT
            #define BRGPARTICLE_OIT 1
            #include "ParticleCommon.hlsl"

            struct OitTargets { half4 sum : SV_Target0; half4 reveal : SV_Target1; };
            OitTargets FragOit(ParticleVaryings input)
            {
                half4 color = ParticleColor(input, true);
                half eye = (half)max(0.0, -TransformWorldToView(input.world).z);
                half aTerm = color.a * 4.0h + 0.03h;
                half dTerm = max(0.15h, 1.0h - eye * 0.005h);
                half weight = clamp((aTerm * aTerm * aTerm) * (dTerm * dTerm * dTerm), 0.02h, 32.0h);
                OitTargets result;
                result.sum = half4(color.rgb * color.a, color.a) * weight;
                result.reveal = color.aaaa;
                return result;
            }
            ENDHLSL
        }
    }
}
