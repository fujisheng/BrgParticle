Shader "BrgParticle/Uber"
{
    Properties
    {
        [Header(Base)]
        _BaseMap("Base Map", 2D) = "white" {}
        [HDR] _BaseColor("Base Color", Color) = (1, 1, 1, 1)
        _BaseScroll("Base UV Scroll (XY)", Vector) = (0, 0, 0, 0)

        [Header(Mask)]
        [Toggle(_MASKMAP_ON)] _UseMask("Enable Mask Map", Float) = 0
        _MaskMap("Mask Map (G/R)", 2D) = "white" {}
        _MaskScroll("Mask UV Scroll (XY)", Vector) = (0, 0, 0, 0)

        [Header(Dissolve)]
        [Toggle(_DISSOLVE_ON)] _UseDissolve("Enable Dissolve", Float) = 0
        _DissolveMap("Dissolve Noise (R)", 2D) = "white" {}
        _DissolveScroll("Dissolve UV Scroll (XY)", Vector) = (0, 0, 0, 0)
        _DissolveAmount("Dissolve Amount", Range(0, 1)) = 0
        [Toggle] _DissolveUseCustom1X("Add Custom1.x to Dissolve", Float) = 1
        _DissolveSoftness("Dissolve Softness", Range(0.001, 0.5)) = 0.08
        _DissolveEdgeWidth("Edge Width", Range(0, 0.3)) = 0.05
        [HDR] _DissolveEdgeColor("Edge Color", Color) = (2, 0.8, 0.2, 1)

        [Header(Fresnel Rim)]
        [Toggle(_FRESNEL_ON)] _UseFresnel("Enable Fresnel Rim", Float) = 0
        [HDR] _FresnelColor("Fresnel Color", Color) = (1, 1, 1, 1)
        _FresnelPower("Fresnel Power", Range(0.25, 16)) = 3

        [Header(Emission and Lighting)]
        [HDR] _EmissionColor("Emission Color", Color) = (0, 0, 0, 0)
        [Toggle(BRGPARTICLE_LIT)] _ParticleLit("Enable Simple Lighting", Float) = 0

        [Header(Particle Rendering)]
        [Toggle(_ALPHATEST_ON)] _AlphaClip("Alpha Clip", Float) = 0
        _Cutoff("Alpha Cutoff", Range(0, 1)) = 0.5
        [Toggle(_SOFTPARTICLES_ON)] _UseSoft("Soft Particles", Float) = 0
        _SoftDistance("Soft Fade Distance", Float) = 0
        [Toggle(_FLIPBOOKBLENDING_ON)] _UseFlipbook("Flipbook Blending", Float) = 0
        _Tiles("Flipbook Tiles (XY)", Vector) = (1, 1, 0, 0)
        _PivotOffset("Pivot Offset", Vector) = (0, 0, 0, 0)
        [Enum(UnityEngine.Rendering.CullMode)] _Cull("Cull", Float) = 0
        [Enum(UnityEngine.Rendering.BlendMode)] _Src("Src Blend", Float) = 5
        [Enum(UnityEngine.Rendering.BlendMode)] _Dst("Dst Blend", Float) = 1
        [Toggle] _ZWrite("ZWrite", Float) = 0
        [HideInInspector] _ParticleKind("Primitive", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Transparent"
            "RenderType" = "Transparent"
            "BrgParticle" = "True"
        }

        Pass
        {
            Name "UberForward"
            Tags { "LightMode" = "UniversalForwardOnly" }
            Cull [_Cull]
            Blend [_Src] [_Dst]
            ZWrite [_ZWrite]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex UberVert
            #pragma fragment UberFrag
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile_local _ BRGPARTICLE_GEOM_EXTENDED
            #pragma shader_feature_local _ _MASKMAP_ON
            #pragma shader_feature_local _ _DISSOLVE_ON
            #pragma shader_feature_local _ _FRESNEL_ON
            #pragma shader_feature_local _ _ALPHATEST_ON
            #pragma shader_feature_local _ _SOFTPARTICLES_ON
            #pragma shader_feature_local _ _FLIPBOOKBLENDING_ON
            #pragma shader_feature_local _ BRGPARTICLE_LIT
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS
            #pragma multi_compile_fog

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
            #include "Packages/com.fujisheng.brgparticle/ShaderLibrary/BrgParticleInput.hlsl"

            CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST;
            half4  _BaseColor;
            float4 _BaseScroll;
            float4 _MaskMap_ST;
            float4 _MaskScroll;
            float4 _DissolveMap_ST;
            float4 _DissolveScroll;
            half   _DissolveAmount;
            half   _DissolveUseCustom1X;
            half   _DissolveSoftness;
            half   _DissolveEdgeWidth;
            half4  _DissolveEdgeColor;
            half4  _FresnelColor;
            half   _FresnelPower;
            half4  _EmissionColor;
            half   _ParticleLit;
            half   _Cutoff;
            half   _SoftDistance;
            float4 _Tiles;
            float4 _PivotOffset;
            float  _ParticleKind;
            float  _Cull, _Src, _Dst, _ZWrite;
            CBUFFER_END

            TEXTURE2D(_BaseMap);     SAMPLER(sampler_BaseMap);
            TEXTURE2D(_MaskMap);     SAMPLER(sampler_MaskMap);
            TEXTURE2D(_DissolveMap); SAMPLER(sampler_DissolveMap);

            #if defined(_FRESNEL_ON) || defined(_SOFTPARTICLES_ON) || defined(BRGPARTICLE_LIT)
                #define UBER_NEEDS_POS_WS 1
            #endif
            #if defined(_FRESNEL_ON) || defined(BRGPARTICLE_LIT)
                #define UBER_NEEDS_NORMAL_WS 1
            #endif
            #if defined(_MASKMAP_ON) || defined(_DISSOLVE_ON) || defined(_FLIPBOOKBLENDING_ON)
                #define UBER_NEEDS_UV4 1
            #endif

            struct UberAttributes
            {
                float3 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct UberVaryings
            {
                float4 positionCS : SV_POSITION;
                half4  color      : COLOR0;
            #if defined(UBER_NEEDS_UV4)
                float4 uvBase     : TEXCOORD0; // xy = base/frameA, zw = raw UV or frameB
            #else
                float2 uvBase     : TEXCOORD0;
            #endif
            #if defined(_FLIPBOOKBLENDING_ON)
                half2  flipFog    : TEXCOORD1; // x = blendFrame, y = fogFactor
            #else
                half   fogFactor  : TEXCOORD1;
            #endif
            #if defined(UBER_NEEDS_POS_WS)
                float3 positionWS : TEXCOORD2;
            #endif
            #if defined(UBER_NEEDS_NORMAL_WS)
                half3  normalWS   : TEXCOORD3;
            #endif
            #if defined(_DISSOLVE_ON)
                half4  custom1    : TEXCOORD4;
            #endif
                UNITY_VERTEX_OUTPUT_STEREO
            };

            UberVaryings UberVert(UberAttributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                UberVaryings output = (UberVaryings)0;
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);

                BrgParticleInstance inst = BrgDecodeCompactInstance();
                float3 right = float3(UNITY_MATRIX_I_V._m00, UNITY_MATRIX_I_V._m10, UNITY_MATRIX_I_V._m20);
                float3 up    = float3(UNITY_MATRIX_I_V._m01, UNITY_MATRIX_I_V._m11, UNITY_MATRIX_I_V._m21);
                float3 positionWS;
            #if defined(UBER_NEEDS_NORMAL_WS)
                float3 normalWS = GetWorldSpaceNormalizeViewDir(inst.position);
            #endif

            #if defined(BRGPARTICLE_GEOM_EXTENDED)
                int shape = (int)_ParticleKind;
                float3 viewNormal = GetWorldSpaceNormalizeViewDir(inst.position);
                float3 localPos = input.positionOS + _PivotOffset.xyz;
                if (shape == BRG_GEOM_MESH)
                {
                    float4 rot = BRG_PARTICLE_PROP_F4(_ParticleExtra0);
                    float4 scale3 = BRG_PARTICLE_PROP_F4(_ParticleExtra1);
                    float3 s = scale3.w > 0.5 ? scale3.xyz : inst.size.xxx;
                    positionWS = inst.position + BrgRotateQuaternion(localPos * s, rot);
                #if defined(UBER_NEEDS_NORMAL_WS)
                    normalWS = BrgRotateQuaternion(input.normalOS, rot);
                #endif
                }
                else
                {
                    if (shape == BRG_GEOM_AXIAL_BILLBOARD)
                    {
                        up = BrgSafeNormalize(BRG_PARTICLE_PROP_F4(_ParticleExtra0).xyz, up);
                        right = BrgSafeNormalize(cross(up, viewNormal), right);
                    }
                    else if (shape == BRG_GEOM_HORIZONTAL_BILLBOARD)
                    {
                        right = float3(1.0, 0.0, 0.0);
                        up    = float3(0.0, 0.0, 1.0);
                    #if defined(UBER_NEEDS_NORMAL_WS)
                        normalWS = float3(0.0, 1.0, 0.0);
                    #endif
                    }
                    else if (shape == BRG_GEOM_VERTICAL_BILLBOARD)
                    {
                        up = float3(0.0, 1.0, 0.0);
                        right = BrgSafeNormalize(cross(up, viewNormal), right);
                    }
                    else if (shape == BRG_GEOM_VELOCITY_BILLBOARD)
                    {
                        float4 velStretch = BRG_PARTICLE_PROP_F4(_ParticleExtra0);
                        float3 projected = velStretch.xyz - viewNormal * dot(velStretch.xyz, viewNormal);
                        up = BrgSafeNormalize(projected, up);
                        right = BrgSafeNormalize(cross(up, viewNormal), right);
                    }
                    float2 local = localPos.xy * inst.size;
                    if (shape == BRG_GEOM_VELOCITY_BILLBOARD)
                    {
                        float4 velStretch = BRG_PARTICLE_PROP_F4(_ParticleExtra0);
                        local.y += localPos.y * length(velStretch.xyz) * velStretch.w;
                    }
                    if (inst.rotZ != 0.0)
                    {
                        float sine, cosine;
                        sincos(inst.rotZ, sine, cosine);
                        local = float2(cosine * local.x - sine * local.y, sine * local.x + cosine * local.y);
                    }
                    positionWS = inst.position + right * local.x + up * local.y;
                }
            #else
                // Fast facing-billboard path (minimal VGPRs & zero extra DOTS loads).
                float2 local = (input.positionOS.xy + _PivotOffset.xy) * inst.size;
                if (inst.rotZ != 0.0)
                {
                    float sine, cosine;
                    sincos(inst.rotZ, sine, cosine);
                    local = float2(cosine * local.x - sine * local.y, sine * local.x + cosine * local.y);
                }
                positionWS = inst.position + right * local.x + up * local.y;
            #endif

                float2 scroll = _BaseScroll.xy * _Time.y;
                float4 baseST = float4(_BaseMap_ST.xy, _BaseMap_ST.zw + scroll);
                half blendFrame = 0.0h;
            #if defined(_FLIPBOOKBLENDING_ON)
                BrgComputeFlipbookUV(input.uv, _Tiles.xy, inst.flipbookFrame, baseST, output.uvBase, blendFrame);
            #else
                float2 baseUV;
                if (_Tiles.x * _Tiles.y > 1.5)
                {
                    float4 uvPair;
                    BrgComputeFlipbookUV(input.uv, _Tiles.xy, inst.flipbookFrame, baseST, uvPair, blendFrame);
                    baseUV = uvPair.xy;
                }
                else
                {
                    baseUV = input.uv * baseST.xy + baseST.zw;
                }
                #if defined(UBER_NEEDS_UV4)
                    output.uvBase = float4(baseUV, input.uv);
                #else
                    output.uvBase = baseUV;
                #endif
            #endif

                output.positionCS = TransformWorldToHClip(positionWS);
                output.color = inst.color * _BaseColor;
                half fog = (half)ComputeFogFactor(output.positionCS.z);
            #if defined(_FLIPBOOKBLENDING_ON)
                output.flipFog = half2(blendFrame, fog);
            #else
                output.fogFactor = fog;
            #endif
            #if defined(UBER_NEEDS_POS_WS)
                output.positionWS = positionWS;
            #endif
            #if defined(UBER_NEEDS_NORMAL_WS)
                output.normalWS = (half3)normalWS;
            #endif
            #if defined(_DISSOLVE_ON)
                output.custom1 = (half4)BRG_PARTICLE_PROP_F4(_ParticleCustom1);
            #endif
                return output;
            }

            half4 UberFrag(UberVaryings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
            #if defined(_FLIPBOOKBLENDING_ON)
                half4 texA = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uvBase.xy);
                half4 texB = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uvBase.zw);
                half4 color = input.color * lerp(texA, texB, input.flipFog.x);
                float2 rawUV = input.uvBase.xy;
                half fogFactor = input.flipFog.y;
            #elif defined(UBER_NEEDS_UV4)
                half4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uvBase.xy);
                half4 color = input.color * tex;
                float2 rawUV = input.uvBase.zw;
                half fogFactor = input.fogFactor;
            #else
                half4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uvBase);
                half4 color = input.color * tex;
                half fogFactor = input.fogFactor;
            #endif

            #if defined(_MASKMAP_ON)
                float2 maskUV = rawUV * _MaskMap_ST.xy + _MaskMap_ST.zw + _MaskScroll.xy * _Time.y;
                half mask = SAMPLE_TEXTURE2D(_MaskMap, sampler_MaskMap, maskUV).g;
                color.a *= mask;
            #endif

            #if defined(_DISSOLVE_ON)
                float2 disUV = rawUV * _DissolveMap_ST.xy + _DissolveMap_ST.zw + _DissolveScroll.xy * _Time.y;
                half noise = SAMPLE_TEXTURE2D(_DissolveMap, sampler_DissolveMap, disUV).r;
                half threshold = saturate(_DissolveAmount + input.custom1.x * _DissolveUseCustom1X);
                half soft = max(0.001h, _DissolveSoftness);
                half disAlpha = smoothstep(threshold - soft, threshold + soft, noise);
                half edge = smoothstep(threshold, threshold + max(0.001h, _DissolveEdgeWidth), noise);
                color.rgb += _DissolveEdgeColor.rgb * ((1.0h - edge) * disAlpha);
                color.a *= disAlpha;
            #endif

            #if defined(_FRESNEL_ON)
                half3 viewDir = (half3)GetWorldSpaceNormalizeViewDir(input.positionWS);
                half ndv = saturate(dot(normalize(input.normalWS), viewDir));
                half rim = pow(1.0h - ndv, _FresnelPower);
                color.rgb += _FresnelColor.rgb * rim;
            #endif

                color.rgb += _EmissionColor.rgb * color.a;

            #if defined(_ALPHATEST_ON)
                clip(color.a - _Cutoff);
            #endif

            #if defined(_SOFTPARTICLES_ON)
                if (_SoftDistance > 0.0h)
                {
                    float2 screenUV = GetNormalizedScreenSpaceUV(input.positionCS);
                    float depth = SampleSceneDepth(screenUV);
                    float eye = unity_OrthoParams.w > 0.5 ? LinearDepthToEyeDepth(depth) : LinearEyeDepth(depth, _ZBufferParams);
                    float own = -TransformWorldToView(input.positionWS).z;
                    color.a *= saturate((half)((eye - own) / (float)_SoftDistance));
                }
            #endif

            #if defined(BRGPARTICLE_LIT)
                if (_ParticleLit > 0.5h)
                {
                    half3 n = normalize(input.normalWS);
                    Light mainLight = GetMainLight(TransformWorldToShadowCoord(input.positionWS));
                    half ndl = saturate(dot(n, (half3)mainLight.direction));
                    half3 lit = SampleSH(n) + (half3)mainLight.color * (ndl * (half)mainLight.shadowAttenuation);
                #if defined(_ADDITIONAL_LIGHTS)
                    uint lightCount = GetAdditionalLightsCount();
                    for (uint li = 0u; li < lightCount; li++)
                    {
                        Light addLight = GetAdditionalLight(li, input.positionWS);
                        half addNdl = saturate(dot(n, (half3)addLight.direction));
                        lit += (half3)addLight.color * (addNdl * (half)(addLight.distanceAttenuation * addLight.shadowAttenuation));
                    }
                #endif
                    color.rgb *= max(half3(0.05h, 0.05h, 0.05h), lit);
                }
            #endif

                color.rgb = MixFog(color.rgb, fogFactor);
                return color;
            }
            ENDHLSL
        }
    }
}
