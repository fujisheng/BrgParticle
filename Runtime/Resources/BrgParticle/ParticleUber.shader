Shader "BrgParticle/Uber"
{
    Properties
    {
        [Header(Base)]
        _BaseMap("Base Map", 2D) = "white" {}
        [HDR] _BaseColor("Base Color", Color) = (1, 1, 1, 1)
        _BaseScroll("Base UV Scroll (XY)", Vector) = (0, 0, 0, 0)
        _ColorScale("Color Scale (HDR)", Float) = 1
        _Opacity("Opacity", Float) = 1

        [Header(Channel Picker and Ramp)]
        [Toggle(_CHANNEL_PICKER_ON)] _UseChannelPicker("Enable Channel Picker", Float) = 0
        _MainTexChannel("Main RGB Channel Weights", Vector) = (0, 0, 0, 0)
        _MainAlphaChannel("Main Alpha Channel Weights", Vector) = (0, 0, 0, 0)
        _Desaturate("Desaturate", Range(0, 1)) = 0
        [HideInInspector] _MainTexChannelMode("MainTex Channel Mode", Float) = 0
        [HideInInspector] _UseSoftAlpha("Use Soft Alpha", Float) = 0
        [Toggle(_COLOR_RAMP_ON)] _UseColorRamp("Enable Color Ramp", Float) = 0
        [HDR] _RampColor0("Ramp Color Low", Color) = (0, 0, 0, 1)
        [HDR] _RampColor1("Ramp Color Mid", Color) = (0.5, 0.5, 0.5, 1)
        [HDR] _RampColor2("Ramp Color High", Color) = (1, 1, 1, 1)
        _RampMidPos("Ramp Mid Position", Range(0.01, 0.99)) = 0.5
        [HideInInspector] _RampMidPos2("Ramp Mid Position 2", Float) = 1

        [Header(Noise and Flow)]
        [Toggle(_NOISEMAP_ON)] _UseNoise("Enable Noise Map", Float) = 0
        _NoiseMap("Noise Map", 2D) = "white" {}
        _NoiseScroll("Noise UV Scroll (XY)", Vector) = (0, 0, 0, 0)
        _NoiseMulChannel("Noise Multiply Channel", Vector) = (1, 0, 0, 0)
        _NoisePower("Noise Power", Float) = 1
        [HideInInspector] _NoiseMode("Noise Mode", Float) = 0
        [HideInInspector] _DetailAddChannel("Detail Additive Channel", Vector) = (0, 0, 0, 0)
        [HideInInspector] _DetailDistortChannel("Detail Distortion Channel", Vector) = (0, 0, 0, 0)
        [Toggle(_FLOWMAP_ON)] _UseFlow("Enable Flow Distortion", Float) = 0
        _FlowMap("Flow / Normal Map", 2D) = "bump" {}
        _FlowScroll("Flow UV Scroll (XY)", Vector) = (0, 0, 0, 0)
        _FlowPower("Flow Distortion Power", Float) = 0
        _FlowUseMask("Mask Flow by MaskMap", Float) = 0
        [HideInInspector] _FlowMode("Flow Mode", Float) = 0
        [HideInInspector] _FlowChannel("Flow Mask Channel", Vector) = (1, 1, 1, 1)

        [Header(Mask)]
        [Toggle(_MASKMAP_ON)] _UseMask("Enable Mask Map", Float) = 0
        _MaskMap("Mask Map", 2D) = "white" {}
        _MaskScroll("Mask UV Scroll (XY)", Vector) = (0, 0, 0, 0)
        _MaskChannel("Mask Channel Weights", Vector) = (0, 1, 0, 0)
        _MaskAlphaWeight("Mask Alpha Weight", Range(0, 1)) = 1
        _MaskEdgeFade("Mask Edge Fade (UDRL)", Vector) = (0, 0, 0, 0)
        [HideInInspector] _MaskOverrideAlpha("Mask Override Alpha", Float) = 0
        [HideInInspector] _CenterGlow("Use Center Glow", Float) = 0

        [Header(Dissolve)]
        [Toggle(_DISSOLVE_ON)] _UseDissolve("Enable Dissolve", Float) = 0
        _DissolveMap("Dissolve Noise (R)", 2D) = "white" {}
        _DissolveScroll("Dissolve UV Scroll (XY)", Vector) = (0, 0, 0, 0)
        _DissolveChannel("Dissolve Channel Weights", Vector) = (1, 0, 0, 0)
        _DissolveAmount("Dissolve Amount", Range(0, 1)) = 0
        [Toggle] _DissolveUseCustom1X("Add Custom1.x to Dissolve", Float) = 1
        [Toggle] _DissolveUseVertexAlpha("Add (1-VertexAlpha) to Dissolve", Float) = 0
        [Toggle] _DissolveInvert("Invert Dissolve Noise", Float) = 0
        _DissolveSoftness("Dissolve Softness", Range(0.001, 0.5)) = 0.08
        _DissolveEdgeWidth("Edge Width", Range(0, 0.3)) = 0
        [HDR] _DissolveEdgeColor("Edge Color", Color) = (0, 0, 0, 0)
        [HideInInspector] _DissolveMode("Dissolve Mode", Float) = 0
        [HideInInspector] _DissolveFadeRange("Dissolve Fade Range", Vector) = (0, 1, 0, 0)
        [HideInInspector] _DissolveStep("Dissolve Color Step", Vector) = (0, 1, 0, 0)
        [HideInInspector] _DissolveEdgeRange("Dissolve Edge Smoothstep", Vector) = (0, 1, 0, 0)

        [Header(Custom Data)]
        [Toggle(_CUSTOM_UV_OFFSET_ON)] _UseCustomUvOffset("Add Custom1.xy UV Offset", Float) = 0
        _Custom1ZBoost("Custom1.z Color Boost", Float) = 0
        [HideInInspector] _Custom1Mode("Custom1 Mode", Float) = 0

        [Header(Fresnel Rim)]
        [Toggle(_FRESNEL_ON)] _UseFresnel("Enable Fresnel Rim", Float) = 0
        [HDR] _FresnelColor("Fresnel Color", Color) = (1, 1, 1, 1)
        _FresnelPower("Fresnel Power", Range(0.25, 16)) = 3
        [HideInInspector] _FresnelMode("Fresnel Mode", Float) = 0
        [HideInInspector] _FresnelScale("Fresnel Scale", Float) = 1
        [HideInInspector] _FresnelInvert("Invert Fresnel", Float) = 0

        [Header(Emission and Lighting)]
        [HDR] _EmissionColor("Emission Color", Color) = (0, 0, 0, 0)
        [Toggle(BRGPARTICLE_LIT)] _ParticleLit("Enable Simple Lighting", Float) = 0

        [Header(Particle Rendering)]
        [Toggle(_ALPHAPREMULTIPLY_ON)] _AlphaPremultiply("Alpha Premultiply", Float) = 0
        [Toggle(_ALPHAMODULATE_ON)] _AlphaModulate("Alpha Modulate", Float) = 0
        [HideInInspector] _PremultiplyAlpha("Premultiply Alpha Uniform", Float) = 0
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
        [Enum(UnityEngine.Rendering.CompareFunction)] _ZTest("ZTest", Float) = 4
        [HideInInspector] _ParticleKind("Primitive", Float) = 0
        [HideInInspector] _RenderAlignment("Alignment", Float) = 0
        [HideInInspector] _MeshFlipIsUv("Mesh Flip UV", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Transparent"
            "RenderType" = "Transparent"
            "BrgParticle" = "True"
            "BrgTrailStrip" = "True"
        }

        Pass
        {
            Name "UberForward"
            Tags { "LightMode" = "UniversalForwardOnly" }
            Cull [_Cull]
            Blend [_Src] [_Dst]
            ZWrite [_ZWrite]
            ZTest [_ZTest]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex UberVert
            #pragma fragment UberFrag
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile_local _ BRGPARTICLE_GEOM_EXTENDED
            #pragma multi_compile_local _ BRGPARTICLE_TRAIL_STRIP
            #pragma shader_feature_local _ _CHANNEL_PICKER_ON
            #pragma shader_feature_local _ _COLOR_RAMP_ON
            #pragma shader_feature_local _ _NOISEMAP_ON
            #pragma shader_feature_local _ _FLOWMAP_ON
            #pragma shader_feature_local _ _MASKMAP_ON
            #pragma shader_feature_local _ _DISSOLVE_ON
            #pragma shader_feature_local _ _CUSTOM_UV_OFFSET_ON
            #pragma shader_feature_local _ _FRESNEL_ON
            #pragma shader_feature_local _ _ALPHAPREMULTIPLY_ON _ALPHAMODULATE_ON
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
            half   _ColorScale;
            half   _Opacity;
            float4 _MainTexChannel;
            float4 _MainAlphaChannel;
            half   _Desaturate;
            half   _MainTexChannelMode;
            half   _UseSoftAlpha;
            half4  _RampColor0;
            half4  _RampColor1;
            half4  _RampColor2;
            half   _RampMidPos;
            half   _RampMidPos2;
            float4 _NoiseMap_ST;
            float4 _NoiseScroll;
            float4 _NoiseMulChannel;
            half   _NoisePower;
            half   _NoiseMode;
            float4 _DetailAddChannel;
            float4 _DetailDistortChannel;
            float4 _FlowMap_ST;
            float4 _FlowScroll;
            half   _FlowPower;
            half   _FlowUseMask;
            half   _FlowMode;
            float4 _FlowChannel;
            float4 _MaskMap_ST;
            float4 _MaskScroll;
            float4 _MaskChannel;
            half   _MaskAlphaWeight;
            float4 _MaskEdgeFade;
            half   _MaskOverrideAlpha;
            half   _CenterGlow;
            float4 _DissolveMap_ST;
            float4 _DissolveScroll;
            float4 _DissolveChannel;
            half   _DissolveAmount;
            half   _DissolveUseCustom1X;
            half   _DissolveUseVertexAlpha;
            half   _DissolveInvert;
            half   _DissolveSoftness;
            half   _DissolveEdgeWidth;
            half4  _DissolveEdgeColor;
            half   _DissolveMode;
            float4 _DissolveFadeRange;
            float4 _DissolveStep;
            float4 _DissolveEdgeRange;
            half   _Custom1ZBoost;
            half   _Custom1Mode;
            half4  _FresnelColor;
            half   _FresnelPower;
            half   _FresnelMode;
            half   _FresnelScale;
            half   _FresnelInvert;
            half4  _EmissionColor;
            half   _ParticleLit;
            half   _PremultiplyAlpha;
            half   _Cutoff;
            half   _SoftDistance;
            float4 _Tiles;
            float4 _PivotOffset;
            float  _ParticleKind;
            float  _RenderAlignment;
            float  _MeshFlipIsUv;
            float  _Cull, _Src, _Dst, _ZWrite;
            CBUFFER_END

            TEXTURE2D(_BaseMap);     SAMPLER(sampler_BaseMap);
            TEXTURE2D(_MaskMap);     SAMPLER(sampler_MaskMap);
            TEXTURE2D(_DissolveMap); SAMPLER(sampler_DissolveMap);
            TEXTURE2D(_NoiseMap);    SAMPLER(sampler_NoiseMap);
            TEXTURE2D(_FlowMap);     SAMPLER(sampler_FlowMap);

            #if defined(_FRESNEL_ON) || defined(_SOFTPARTICLES_ON) || defined(BRGPARTICLE_LIT)
                #define UBER_NEEDS_POS_WS 1
            #endif
            #if defined(_FRESNEL_ON) || defined(BRGPARTICLE_LIT)
                #define UBER_NEEDS_NORMAL_WS 1
            #endif
            #if defined(_MASKMAP_ON) || defined(_DISSOLVE_ON) || defined(_NOISEMAP_ON) || defined(_FLOWMAP_ON) || (defined(_FLIPBOOKBLENDING_ON) && !defined(BRGPARTICLE_TRAIL_STRIP))
                #define UBER_NEEDS_UV4 1
            #endif
            #if defined(_DISSOLVE_ON) || defined(_MASKMAP_ON)
                #define UBER_NEEDS_FRAG_CUSTOM1 1
            #endif
            #if !defined(_COLOR_RAMP_ON) && !defined(_NOISEMAP_ON) && !defined(_MASKMAP_ON) && !defined(_DISSOLVE_ON) && !defined(_FRESNEL_ON)
                #define UBER_FAST_TINT 1
            #endif

            struct UberAttributes
            {
            #if defined(BRGPARTICLE_TRAIL_STRIP)
                uint vertex : SV_VertexID;
            #else
                float3 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv         : TEXCOORD0;
            #endif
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
            #if defined(_FLIPBOOKBLENDING_ON) && !defined(BRGPARTICLE_TRAIL_STRIP)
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
            #if defined(UBER_NEEDS_FRAG_CUSTOM1)
                half4  custom1    : TEXCOORD4; // xyz = Custom1.xyz, w = precomputed (_ColorScale * customBoost)
            #elif !defined(UBER_FAST_TINT)
                half   colorScale : TEXCOORD4; // precomputed (_ColorScale * customBoost)
            #endif
                UNITY_VERTEX_OUTPUT_STEREO
            };

            #define BRG_UBER_TRAIL_STRIDE 28u

            UberVaryings UberVert(UberAttributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                UberVaryings output = (UberVaryings)0;
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);

            #if defined(BRGPARTICLE_TRAIL_STRIP)
                float3 positionWS = 0.0;
                float2 meshUV = 0.0;
                half4 instColor = half4(1.0h, 1.0h, 1.0h, 1.0h);
                half4 custom1Val = 0.0h;
                #if defined(UBER_NEEDS_NORMAL_WS)
                    float3 normalWS = float3(0.0, 1.0, 0.0);
                #endif
                #if defined(UNITY_DOTS_INSTANCING_ENABLED) && !defined(UNITY_DOTS_INSTANCING_UNIFORM_BUFFER)
                    uint4 strip  = BRG_PARTICLE_PROP_U4(_ParticlePacked);
                    float4 extra = BRG_PARTICLE_PROP_F4(_ParticleExtra0);
                    uint last = strip.z - 1u;
                    uint pointIndex = min(input.vertex >> 1, last);
                    uint baseAddress = strip.x + strip.y * BRG_UBER_TRAIL_STRIDE;
                    uint address = baseAddress + pointIndex * BRG_UBER_TRAIL_STRIDE;
                    float4 positionWidth = asfloat(unity_DOTSInstanceData.Load4(address));
                    uint3  packedTail    = unity_DOTSInstanceData.Load3(address + 16u);
                    float3 before = 0.0;
                    float3 after  = 0.0;
                    if (pointIndex > 0u)
                        before = positionWidth.xyz - asfloat(unity_DOTSInstanceData.Load3(address - BRG_UBER_TRAIL_STRIDE));
                    if (pointIndex < last)
                        after = asfloat(unity_DOTSInstanceData.Load3(address + BRG_UBER_TRAIL_STRIDE)) - positionWidth.xyz;
                    if (pointIndex == 0u) before = after;
                    if (pointIndex == last) after = before;
                    float3 facing = BrgSafeNormalize(extra.xyz, GetWorldSpaceNormalizeViewDir(positionWidth.xyz));
                    float3 right  = float3(UNITY_MATRIX_I_V._m00, UNITY_MATRIX_I_V._m10, UNITY_MATRIX_I_V._m20);
                    float side = (input.vertex & 1u) ? 1.0 : -1.0;
                    float3 miter = BrgJointSide(before, after, facing, right, extra.w);
                    positionWS = positionWidth.xyz + side * miter * positionWidth.w;
                    meshUV = float2(asfloat(packedTail.z), (float)(input.vertex & 1u));
                    instColor = BrgGammaToLinearColor(BrgUnpackHalf4(packedTail.xy));
                    #if defined(UBER_NEEDS_NORMAL_WS)
                        normalWS = facing;
                    #endif
                #endif
                float2 baseUV = meshUV * _BaseMap_ST.xy + _BaseMap_ST.zw + _BaseScroll.xy * _Time.y;
                #if defined(UBER_NEEDS_UV4)
                    output.uvBase = float4(baseUV, meshUV);
                #else
                    output.uvBase = baseUV;
                #endif
                output.positionCS = TransformWorldToHClip(positionWS);
                #if defined(UBER_FAST_TINT)
                    output.color = half4(instColor.rgb * _BaseColor.rgb * _ColorScale, instColor.a * _BaseColor.a);
                #else
                    output.color = instColor;
                #endif
                output.fogFactor = (half)ComputeFogFactor(output.positionCS.z);
                #if defined(UBER_NEEDS_POS_WS)
                    output.positionWS = positionWS;
                #endif
                #if defined(UBER_NEEDS_NORMAL_WS)
                    output.normalWS = (half3)normalWS;
                #endif
                #if defined(UBER_NEEDS_FRAG_CUSTOM1)
                    output.custom1 = half4(custom1Val.xyz, _ColorScale);
                #elif !defined(UBER_FAST_TINT)
                    output.colorScale = _ColorScale;
                #endif
                return output;
            #else
                BrgParticleInstance inst = BrgDecodeCompactInstance();
                float3 right = float3(UNITY_MATRIX_I_V._m00, UNITY_MATRIX_I_V._m10, UNITY_MATRIX_I_V._m20);
                float3 up    = float3(UNITY_MATRIX_I_V._m01, UNITY_MATRIX_I_V._m11, UNITY_MATRIX_I_V._m21);
                float3 positionWS;
                float2 meshUV = input.uv;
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
                    if (_MeshFlipIsUv > 0.5)
                        meshUV = (meshUV - 0.5) * inst.flipUV + 0.5;
                    else
                        localPos.xy *= inst.flipUV;
                    float3 rp = BrgRotateQuaternion(localPos * s, rot);
                    float3 rn = BrgRotateQuaternion(input.normalOS, rot);
                    int alignMode = (int)_RenderAlignment;
                    if (alignMode == 1)
                    {
                        float3 camFwd = cross(right, up);
                        positionWS = inst.position + right * rp.x + up * rp.y + camFwd * rp.z;
                        #if defined(UBER_NEEDS_NORMAL_WS)
                            normalWS = right * rn.x + up * rn.y + camFwd * rn.z;
                        #endif
                    }
                    else if (alignMode == 4)
                    {
                        float3 fFwd = -viewNormal;
                        float3 fRight = BrgSafeNormalize(cross(up, fFwd), right);
                        float3 fUp = cross(fFwd, fRight);
                        positionWS = inst.position + fRight * rp.x + fUp * rp.y + fFwd * rp.z;
                        #if defined(UBER_NEEDS_NORMAL_WS)
                            normalWS = fRight * rn.x + fUp * rn.y + fFwd * rn.z;
                        #endif
                    }
                    else
                    {
                        positionWS = inst.position + rp;
                        #if defined(UBER_NEEDS_NORMAL_WS)
                            normalWS = rn;
                        #endif
                    }
                }
                else if (shape == BRG_GEOM_VELOCITY_BILLBOARD)
                {
                    meshUV = (meshUV - 0.5) * inst.flipUV + 0.5;
                    float4 velStretch = BRG_PARTICLE_PROP_F4(_ParticleExtra0);
                    float4 stretchParams = BRG_PARTICLE_PROP_F4(_ParticleExtra1);
                    positionWS = BrgTransformVelocityBillboard(
                        input.positionOS, inst.position, viewNormal, right, up, inst.size, velStretch, stretchParams, _PivotOffset.xyz);
                }
                else
                {
                    meshUV = (meshUV - 0.5) * inst.flipUV + 0.5;
                    bool applyDiag = false;
                    float3 billboardNormal = viewNormal;
                    if (shape == BRG_GEOM_AXIAL_BILLBOARD)
                    {
                        up = BrgSafeNormalize(BRG_PARTICLE_PROP_F4(_ParticleExtra0).xyz, up);
                        right = BrgSafeNormalize(cross(viewNormal, up), right);
                    }
                    else if (shape == BRG_GEOM_HORIZONTAL_BILLBOARD)
                    {
                        right = float3(1.0, 0.0, 0.0);
                        up    = float3(0.0, 0.0, 1.0);
                        billboardNormal = float3(0.0, 1.0, 0.0);
                        applyDiag = true;
                    }
                    else if (shape == BRG_GEOM_VERTICAL_BILLBOARD)
                    {
                        up = float3(0.0, 1.0, 0.0);
                        right = BrgSafeNormalize(cross(viewNormal, up), right);
                        applyDiag = true;
                    }
                    else if ((int)_RenderAlignment == 4)
                    {
                        float3 fFwd = -viewNormal;
                        right = BrgSafeNormalize(cross(up, fFwd), right);
                        up = cross(fFwd, right);
                    }
                    else if ((int)_RenderAlignment == 2)
                    {
                        right = float3(1.0, 0.0, 0.0);
                        up    = float3(0.0, 1.0, 0.0);
                        billboardNormal = float3(0.0, 0.0, -1.0);
                    }
                #if defined(UBER_NEEDS_NORMAL_WS)
                    normalWS = billboardNormal;
                #endif
                    float4 scale3 = BRG_PARTICLE_PROP_F4(_ParticleExtra1);
                    float2 sz = scale3.w > 0.5 ? scale3.xy : inst.size.xx;
                    float2 local = localPos.xy * sz;
                    if (applyDiag) local *= 0.70710678;
                    if (inst.rotZ != 0.0)
                    {
                        float sine, cosine;
                        sincos(inst.rotZ, sine, cosine);
                        local = float2(cosine * local.x - sine * local.y, sine * local.x + cosine * local.y);
                    }
                    positionWS = inst.position + right * local.x + up * local.y + billboardNormal * (_PivotOffset.z * sz.x);
                }
            #else
                meshUV = (meshUV - 0.5) * inst.flipUV + 0.5;
                float2 local = (input.positionOS.xy + _PivotOffset.xy) * inst.size;
                if (inst.rotZ != 0.0)
                {
                    float sine, cosine;
                    sincos(inst.rotZ, sine, cosine);
                    local = float2(cosine * local.x - sine * local.y, sine * local.x + cosine * local.y);
                }
                positionWS = inst.position + right * local.x + up * local.y;
                if (_PivotOffset.z != 0.0)
                    positionWS += GetWorldSpaceNormalizeViewDir(inst.position) * (_PivotOffset.z * inst.size);
            #endif

                float2 scroll = _BaseScroll.xy * _Time.y;
                float4 c1Raw = float4(0.0, 0.0, 0.0, 0.0);
            #if defined(_CUSTOM_UV_OFFSET_ON)
                c1Raw = BRG_PARTICLE_PROP_F4(_ParticleCustom1);
                if (_Custom1Mode > 0.5h && _Custom1Mode < 1.5h)
                    scroll += c1Raw.zw;
                else if (_Custom1Mode >= 1.5h && _Custom1Mode < 2.5h)
                    scroll += float2(c1Raw.y, 0.0);
                else
                    scroll += c1Raw.xy;
            #else
                float needC1 = (float)_Custom1Mode + (float)_Custom1ZBoost;
                #if defined(_MASKMAP_ON)
                    needC1 += (float)_CenterGlow;
                #endif
                #if defined(_DISSOLVE_ON)
                    needC1 += (float)_DissolveUseCustom1X + (float)_DissolveMode;
                #endif
                if (needC1 > 0.0)
                    c1Raw = BRG_PARTICLE_PROP_F4(_ParticleCustom1);
            #endif
                half4 c1 = (half4)c1Raw;
                half customBoost = 1.0h;
                if (_Custom1Mode > 0.5h && _Custom1Mode < 1.5h)
                    customBoost = _Custom1ZBoost > 1e-4h ? max(0.0h, 1.0h + c1.x * _Custom1ZBoost) : 1.0h;
                else if (_Custom1Mode >= 1.5h && _Custom1Mode < 2.5h)
                    customBoost = (_ColorScale + c1.z) / max(0.0001h, _ColorScale);
                else if (_Custom1ZBoost > 1e-4h)
                    customBoost += c1.z * _Custom1ZBoost;
                half finalScale = _ColorScale * customBoost;

                float4 baseST = float4(_BaseMap_ST.xy, _BaseMap_ST.zw + scroll);
                half blendFrame = 0.0h;
            #if defined(_FLIPBOOKBLENDING_ON)
                BrgComputeFlipbookUV(meshUV, _Tiles.xy, inst.flipbookFrame, baseST, output.uvBase, blendFrame);
            #else
                float2 baseUV;
                if (_Tiles.x * _Tiles.y > 1.5)
                {
                    float4 uvPair;
                    BrgComputeFlipbookUV(meshUV, _Tiles.xy, inst.flipbookFrame, baseST, uvPair, blendFrame);
                    baseUV = uvPair.xy;
                }
                else
                {
                    baseUV = meshUV * baseST.xy + baseST.zw;
                }
                #if defined(UBER_NEEDS_UV4)
                    output.uvBase = float4(baseUV, meshUV);
                #else
                    output.uvBase = baseUV;
                #endif
            #endif

                output.positionCS = TransformWorldToHClip(positionWS);
            #if defined(UBER_FAST_TINT)
                output.color = half4(inst.color.rgb * _BaseColor.rgb * finalScale, inst.color.a * _BaseColor.a);
            #else
                output.color = inst.color;
            #endif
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
            #if defined(UBER_NEEDS_FRAG_CUSTOM1)
                output.custom1 = half4(c1.xyz, finalScale);
            #elif !defined(UBER_FAST_TINT)
                output.colorScale = finalScale;
            #endif
                return output;
            #endif
            }

            #if defined(_FRESNEL_ON)
            half4 UberFrag(UberVaryings input, FRONT_FACE_TYPE frontFace : FRONT_FACE_SEMANTIC) : SV_Target
            #else
            half4 UberFrag(UberVaryings input) : SV_Target
            #endif
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
            #if defined(_FLIPBOOKBLENDING_ON) && !defined(BRGPARTICLE_TRAIL_STRIP)
                float2 rawUV = input.uvBase.xy;
                half fogFactor = input.flipFog.y;
            #elif defined(UBER_NEEDS_UV4)
                float2 rawUV = input.uvBase.zw;
                half fogFactor = input.fogFactor;
            #else
                float2 rawUV = input.uvBase;
                half fogFactor = input.fogFactor;
            #endif

                float2 baseFlowOffset = 0.0;
                float2 sharedFlowOffset = 0.0;
            #if defined(_FLOWMAP_ON) && defined(_MASKMAP_ON)
                bool sampledMaskInFlow = false;
                half4 cachedMaskRaw = half4(1.0h, 1.0h, 1.0h, 1.0h);
            #endif
            #if defined(_FLOWMAP_ON)
                float2 flowUV = rawUV * _FlowMap_ST.xy + _FlowMap_ST.zw + _FlowScroll.xy * _Time.y;
                half4 flowRaw = SAMPLE_TEXTURE2D(_FlowMap, sampler_FlowMap, flowUV);
                half4 flowMask4 = half4(1.0h, 1.0h, 1.0h, 1.0h);
                half flowMask = 1.0h;
                #if defined(_MASKMAP_ON)
                    if (_FlowUseMask > 0.5h)
                    {
                        float2 fMaskUV = rawUV * _MaskMap_ST.xy + _MaskMap_ST.zw + _MaskScroll.xy * _Time.y;
                        flowMask4 = SAMPLE_TEXTURE2D(_MaskMap, sampler_MaskMap, fMaskUV);
                        cachedMaskRaw = flowMask4;
                        sampledMaskInFlow = true;
                        flowMask = dot(flowMask4, (half4)_MaskChannel);
                    }
                #endif
                if (_FlowMode > 1.5h)
                {
                    half fD = saturate(dot(flowRaw, (half4)_DetailDistortChannel));
                    baseFlowOffset = ((float)(fD * 2.0h - 1.0h) * (float)(_FlowPower * flowMask)).xx;
                    sharedFlowOffset = baseFlowOffset;
                }
                else if (_FlowMode > 0.5h)
                {
                    baseFlowOffset = -(float2)(flowRaw.xy * flowMask4.xy) * (float)_FlowPower;
                    sharedFlowOffset = float2(0.0, 0.0);
                }
                else
                {
                    half2 flowSample = flowRaw.xy * 2.0h - 1.0h;
                    baseFlowOffset = (float2)flowSample * ((float)_FlowPower * (float)flowMask);
                    sharedFlowOffset = baseFlowOffset;
                }
            #endif

            #if defined(_FLIPBOOKBLENDING_ON) && !defined(BRGPARTICLE_TRAIL_STRIP)
                half4 texA = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uvBase.xy + baseFlowOffset);
                half4 texB = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uvBase.zw + baseFlowOffset);
                half4 tex = lerp(texA, texB, input.flipFog.x);
            #else
                half4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uvBase.xy + baseFlowOffset);
            #endif

            #if defined(_CHANNEL_PICKER_ON)
                half4 srcTex = tex;
                half rgbWeightSum = (half)dot(_MainTexChannel, 1.0);
                if (rgbWeightSum > 0.5h)
                {
                    if (_MainTexChannelMode > 0.5h)
                    {
                        bool multiCh = (_MainTexChannel.x > 0.01 && _MainTexChannel.y > 0.01) ||
                                       (_MainTexChannel.x > 0.01 && _MainTexChannel.z > 0.01) ||
                                       (_MainTexChannel.y > 0.01 && _MainTexChannel.z > 0.01);
                        tex.rgb = multiCh
                            ? (srcTex.rgb * (half3)_MainTexChannel.rgb + srcTex.aaa * (half)_MainTexChannel.w)
                            : saturate(dot(srcTex, (half4)_MainTexChannel)).xxx;
                    }
                    else
                    {
                        tex.rgb = _MainTexChannel.w > 1.5 ? half3(1.0h, 1.0h, 1.0h) : dot(srcTex, (half4)_MainTexChannel).xxx;
                    }
                }
                tex.rgb = lerp(tex.rgb, dot(tex.rgb, half3(0.299h, 0.587h, 0.114h)).xxx, _Desaturate);
                if (dot(_MainAlphaChannel, 1.0) > 0.5)
                {
                    half pickedAlpha = saturate(dot(srcTex, (half4)_MainAlphaChannel));
                    tex.a = _UseSoftAlpha > 0.5h ? (srcTex.a * pickedAlpha) : pickedAlpha;
                }
            #endif

            #if defined(UBER_FAST_TINT)
                half4 color = input.color * tex;
            #else
                half4 baseTint = input.color * _BaseColor;
                #if defined(_COLOR_RAMP_ON)
                    half rampT = saturate(dot(tex.rgb, half3(0.299h, 0.587h, 0.114h)));
                    half mid2 = max(_RampMidPos + 0.001h, _RampMidPos2);
                    half3 rampRgb = rampT < _RampMidPos
                        ? lerp(_RampColor0.rgb, _RampColor1.rgb, rampT / max(0.001h, _RampMidPos))
                        : lerp(_RampColor1.rgb, _RampColor2.rgb, saturate((rampT - _RampMidPos) / max(0.001h, mid2 - _RampMidPos)));
                    half4 color = half4(baseTint.rgb * rampRgb, baseTint.a * tex.a);
                #else
                    half4 color = baseTint * tex;
                #endif
            #endif

            #if defined(_NOISEMAP_ON)
                float2 noiseUV = rawUV * _NoiseMap_ST.xy + _NoiseMap_ST.zw + _NoiseScroll.xy * _Time.y + sharedFlowOffset;
                half4 nTex = SAMPLE_TEXTURE2D(_NoiseMap, sampler_NoiseMap, noiseUV);
                if (_NoiseMode > 1.5h)
                {
                    if (dot(_NoiseMulChannel, 1.0) > 0.01)
                    {
                        half nMul = saturate(dot(nTex, (half4)_NoiseMulChannel));
                        nMul = pow(max(0.0001h, nMul), max(0.01h, _NoisePower));
                        color.rgb *= nMul;
                    }
                    if (dot(_DetailAddChannel, 1.0) > 0.01)
                    {
                        half nAdd = saturate(dot(nTex, (half4)_DetailAddChannel));
                        color.rgb += baseTint.rgb * nAdd;
                    }
                }
                else if (_NoiseMode > 0.5h)
                {
                    color *= nTex;
                }
                else
                {
                    half nVal = dot(nTex, (half4)_NoiseMulChannel);
                    nVal = pow(max(0.0001h, nVal), max(0.01h, _NoisePower));
                    color.a *= saturate(nVal);
                    color.rgb *= nVal;
                }
            #endif

            #if defined(_MASKMAP_ON)
                half4 maskRaw;
                #if defined(_FLOWMAP_ON)
                    if (sampledMaskInFlow)
                    {
                        maskRaw = cachedMaskRaw;
                    }
                    else
                    {
                        float2 maskUV = rawUV * _MaskMap_ST.xy + _MaskMap_ST.zw + _MaskScroll.xy * _Time.y;
                        maskRaw = SAMPLE_TEXTURE2D(_MaskMap, sampler_MaskMap, maskUV);
                    }
                #else
                    float2 maskUV = rawUV * _MaskMap_ST.xy + _MaskMap_ST.zw + _MaskScroll.xy * _Time.y;
                    maskRaw = SAMPLE_TEXTURE2D(_MaskMap, sampler_MaskMap, maskUV);
                #endif
                half mask = saturate(dot(maskRaw, (half4)_MaskChannel));
                half edgeMask = 1.0h;
                if (any(_MaskEdgeFade > 0.001))
                {
                    half topFade = smoothstep(0.0h, max(0.001h, (half)_MaskEdgeFade.x), 1.0h - (half)rawUV.y);
                    half botFade = smoothstep(0.0h, max(0.001h, (half)_MaskEdgeFade.y), (half)rawUV.y);
                    half rgtFade = smoothstep(0.0h, max(0.001h, (half)_MaskEdgeFade.z), 1.0h - (half)rawUV.x);
                    half lftFade = smoothstep(0.0h, max(0.001h, (half)_MaskEdgeFade.w), (half)rawUV.x);
                    edgeMask = topFade * botFade * rgtFade * lftFade;
                }
                if (_MaskOverrideAlpha > 0.5h)
                    color.a = input.color.a * _BaseColor.a * saturate(mask * edgeMask);
                else
                    color.a *= lerp(1.0h, saturate(mask * edgeMask), _MaskAlphaWeight);
                if (_CenterGlow > 0.5h)
                {
                    half cgMask = clamp(maskRaw.r * (maskRaw.r - (1.0h - saturate(input.custom1.z))), 0.0h, 1.0h);
                    color.rgb *= cgMask;
                }
            #endif

            #if defined(_DISSOLVE_ON)
                float2 disUV = (_DissolveMode > 1.5h && _DissolveMode <= 2.5h)
                    ? (_DissolveFadeRange.x > 0.5 ? (rawUV * _DissolveMap_ST.xy + _DissolveMap_ST.zw + frac(_Time.yy * _DissolveScroll.xy)) : rawUV)
                    : (rawUV * _DissolveMap_ST.xy + _DissolveMap_ST.zw + _DissolveScroll.xy * _Time.y + sharedFlowOffset);
                half4 disTex = SAMPLE_TEXTURE2D(_DissolveMap, sampler_DissolveMap, disUV);
                half noise = dot(disTex, (half4)_DissolveChannel);
                if (_DissolveMode > 1.5h && _DissolveMode <= 2.5h && _DissolveFadeRange.x > 0.5)
                    noise = (half)rawUV.x + (noise * 2.0h - 1.0h) * input.custom1.z;
                if (_DissolveInvert > 0.5h)
                    noise = 1.0h - noise;
                half soft = max(0.001h, _DissolveSoftness);
                half disAlpha = 1.0h;
                if (_DissolveMode > 2.5h)
                {
                    half dEdge0 = (half)_DissolveEdgeRange.x;
                    half dEdge1 = max(dEdge0 + 1e-4h, (half)_DissolveEdgeRange.y);
                    disAlpha = smoothstep(dEdge0, dEdge1, noise - input.custom1.x);
                    if (dot(_DissolveEdgeColor.rgb, half3(1.0h, 1.0h, 1.0h)) > 0.001h && _DissolveStep.y > _DissolveStep.x)
                    {
                        half sEdge0 = (half)_DissolveStep.x;
                        half sEdge1 = max(sEdge0 + 1e-4h, (half)_DissolveStep.y);
                        half colMask = smoothstep(sEdge0, sEdge1, noise);
                        color.rgb = lerp(_DissolveEdgeColor.rgb * input.color.rgb, color.rgb, colMask);
                    }
                }
                else if (_DissolveMode > 1.5h)
                {
                    half cfxrTime = lerp(-soft, 1.0h + soft, input.custom1.x);
                    disAlpha = smoothstep(noise - soft, noise + soft, cfxrTime);
                    if (_DissolveFadeRange.y > 0.5 && input.custom1.y > 0.0h)
                    {
                        half subDis = smoothstep(noise - soft, noise + soft, cfxrTime - input.custom1.y);
                        disAlpha = saturate(disAlpha - subDis);
                    }
                }
                else if (_DissolveMode > 0.5h)
                {
                    half erThreshold = lerp((half)_DissolveFadeRange.x, (half)_DissolveFadeRange.y, input.custom1.y - 1.0h);
                    disAlpha = smoothstep(erThreshold, erThreshold + soft, noise);
                    if (_DissolveEdgeWidth > 0.0001h)
                    {
                        half edge = smoothstep(erThreshold, erThreshold + max(0.001h, _DissolveEdgeWidth), noise);
                        color.rgb += _DissolveEdgeColor.rgb * ((1.0h - edge) * disAlpha);
                    }
                }
                else
                {
                    half vertDrive = _DissolveUseVertexAlpha > 0.5h ? (1.0h - input.color.a) : 0.0h;
                    half threshold = saturate(_DissolveAmount + input.custom1.x * _DissolveUseCustom1X + vertDrive);
                    disAlpha = smoothstep(threshold - soft, threshold + soft, noise);
                    if (_DissolveEdgeWidth > 0.0001h)
                    {
                        half edge = smoothstep(threshold, threshold + max(0.001h, _DissolveEdgeWidth), noise);
                        color.rgb += _DissolveEdgeColor.rgb * ((1.0h - edge) * disAlpha);
                    }
                }
                color.a *= disAlpha;
            #endif

            #if defined(UBER_FAST_TINT)
                color.rgb += _EmissionColor.rgb * color.a;
            #elif defined(UBER_NEEDS_FRAG_CUSTOM1)
                color.rgb = color.rgb * input.custom1.w + _EmissionColor.rgb * color.a;
            #else
                color.rgb = color.rgb * input.colorScale + _EmissionColor.rgb * color.a;
            #endif

            #if defined(_FRESNEL_ON)
                half3 viewDir = (half3)GetWorldSpaceNormalizeViewDir(input.positionWS);
                half3 nrmWS = (half3)BrgSafeNormalize((float3)input.normalWS, float3(0.0, 1.0, 0.0));
                half ndv = saturate(dot(nrmWS, viewDir));
                half fPow = max(0.01h, _FresnelPower);
                if (_FresnelMode > 0.5h)
                {
                    if (IS_FRONT_VFACE(frontFace, true, false))
                    {
                        half fresBase = _FresnelInvert > 0.5h ? ndv : (1.0h - ndv);
                        half rim = saturate(pow(max(1e-4h, saturate(fresBase)), fPow) * _FresnelScale);
                        color.rgb = lerp(color.rgb, _FresnelColor.rgb * _ColorScale, rim);
                    }
                }
                else
                {
                    half rim = pow(max(1e-4h, 1.0h - ndv), fPow);
                    color.rgb += _FresnelColor.rgb * (_ColorScale * rim);
                }
            #endif
                color.a *= _Opacity;

            #if defined(_ALPHAPREMULTIPLY_ON)
                color.rgb *= color.a;
            #elif defined(_ALPHAMODULATE_ON)
                color.rgb = lerp(half3(1.0h, 1.0h, 1.0h), color.rgb, color.a);
            #else
                if (_PremultiplyAlpha > 0.5h)
                    color.rgb *= color.a;
            #endif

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
                    half fade = _Custom1Mode > 2.5h
                        ? saturate((half)((eye - own) * (float)_SoftDistance))
                        : saturate((half)((eye - own) / max(0.0001, (float)_SoftDistance)));
                    color.a *= fade;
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

                if (_Dst > 0.5 && _Dst < 1.5)
                    color.rgb = MixFogColor(color.rgb, half3(0.0h, 0.0h, 0.0h), fogFactor);
                else
                    color.rgb = MixFog(color.rgb, fogFactor);
                return color;
            }
            ENDHLSL
        }
    }
}
