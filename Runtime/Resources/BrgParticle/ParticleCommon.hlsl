#ifndef BRGPARTICLE_COMMON_INCLUDED
#define BRGPARTICLE_COMMON_INCLUDED
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
#include "Packages/com.fujisheng.brgparticle/ShaderLibrary/BrgParticleInput.hlsl"

CBUFFER_START(UnityPerMaterial)
float4 _BaseMap_ST;
half4  _BaseColor;
float4 _Tiles;
float4 _PivotOffset;
half   _SoftDistance;
float  _ParticleKind;
float  _RenderAlignment;
float  _MeshFlipIsUv;
half   _ParticleLit;
half   _Cutoff;
float  _Src, _Dst, _ZWrite, _Cull;
CBUFFER_END
TEXTURE2D(_BaseMap);
SAMPLER(sampler_BaseMap);

float4 _BrgParticleScreen;
float3 _LightDirection;

struct ParticleAttributes
{
    float3 positionOS : POSITION;
    float3 normalOS : NORMAL;
    float2 uv : TEXCOORD0;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

#if defined(BRGPARTICLE_COMPACT_BILLBOARD)
struct BillboardVaryings
{
    float4 positionCS : SV_POSITION;
    half4  color      : COLOR0;
    float2 uv         : TEXCOORD0;
    UNITY_VERTEX_OUTPUT_STEREO
};

BillboardVaryings ParticleVert(ParticleAttributes input)
{
    UNITY_SETUP_INSTANCE_ID(input);
    BillboardVaryings output = (BillboardVaryings)0;
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
    BrgParticleInstance inst = BrgDecodeCompactInstance();
    float2 local = (input.positionOS.xy + _PivotOffset.xy) * inst.size;
    if (inst.rotZ != 0.0)
    {
        float sine, cosine;
        sincos(inst.rotZ, sine, cosine);
        local = float2(cosine * local.x - sine * local.y, sine * local.x + cosine * local.y);
    }
    float3 right = float3(UNITY_MATRIX_I_V._m00, UNITY_MATRIX_I_V._m10, UNITY_MATRIX_I_V._m20);
    float3 up    = float3(UNITY_MATRIX_I_V._m01, UNITY_MATRIX_I_V._m11, UNITY_MATRIX_I_V._m21);
    float3 position = inst.position + right * local.x + up * local.y;
    if (_PivotOffset.z != 0.0)
        position += GetWorldSpaceNormalizeViewDir(inst.position) * (_PivotOffset.z * inst.size);
#if defined(BRGPARTICLE_SHADOW_CASTER)
    float3 shadowNormal = GetWorldSpaceNormalizeViewDir(inst.position);
    output.positionCS = TransformWorldToHClip(ApplyShadowBias(position, shadowNormal, _LightDirection));
    #if UNITY_REVERSED_Z
        output.positionCS.z = min(output.positionCS.z, UNITY_NEAR_CLIP_VALUE);
    #else
        output.positionCS.z = max(output.positionCS.z, UNITY_NEAR_CLIP_VALUE);
    #endif
#else
    output.positionCS = TransformWorldToHClip(position);
#endif
    output.uv = ((input.uv - 0.5) * inst.flipUV + 0.5) * _BaseMap_ST.xy + _BaseMap_ST.zw;
    output.color = inst.color * _BaseColor;
    return output;
}

half4 ParticleFrag(BillboardVaryings input) : SV_Target
{
    UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
    half4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv);
    half4 color = input.color * tex;
#if defined(_ALPHATEST_ON)
    clip(color.a - _Cutoff);
#endif
    return color;
}

half4 ParticleDepth(BillboardVaryings input) : SV_Target
{
    ParticleFrag(input);
    return 0;
}
#else
struct ParticleVaryings
{
    float4 positionCS : SV_POSITION;
    half4  color      : COLOR0;
#if defined(_FLIPBOOKBLENDING_ON) && !defined(BRGPARTICLE_TRAIL_STRIP)
    float4 uv         : TEXCOORD0;
    half   blendFrame : TEXCOORD3;
#else
    float2 uv         : TEXCOORD0;
#endif
    float3 world      : TEXCOORD1;
    half3  normal     : TEXCOORD2;
    UNITY_VERTEX_OUTPUT_STEREO
};

#if !defined(BRGPARTICLE_TRAIL_STRIP)
ParticleVaryings ParticleVert(ParticleAttributes input)
{
    UNITY_SETUP_INSTANCE_ID(input);
    ParticleVaryings output = (ParticleVaryings)0;
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);

    float3 right = float3(UNITY_MATRIX_I_V._m00, UNITY_MATRIX_I_V._m10, UNITY_MATRIX_I_V._m20);
    float3 up    = float3(UNITY_MATRIX_I_V._m01, UNITY_MATRIX_I_V._m11, UNITY_MATRIX_I_V._m21);
    float2 uv = input.uv;
    int shape = (int)_ParticleKind;
    float3 position;
    float3 normal;
    half4 color;
    float flipbookFrame = 0.0;

    if (shape == BRG_GEOM_TRAIL)
    {
        float4 start = BRG_PARTICLE_PROP_F4(_ParticlePosSize);
        float4 end   = BRG_PARTICLE_PROP_F4(_ParticleExtra0);
        uint4  cols  = BRG_PARTICLE_PROP_U4(_ParticlePacked);
        float4 tanA  = BRG_PARTICLE_PROP_F4(_ParticleExtra1);
        float4 tanB  = BRG_PARTICLE_PROP_F4(_ParticleExtra2);
        float4 extra = BRG_PARTICLE_PROP_F4(_ParticleExtra3);
        float3 direction = end.xyz - start.xyz;
        float side = 2.0 * input.uv.y - 1.0;
        bool finish = input.uv.x > 0.5;
        float3 endpoint = finish ? end.xyz : start.xyz;
        normal = GetWorldSpaceNormalizeViewDir(endpoint);
        float3 facing = BrgSafeNormalize(extra.xyz, normal);
        float3 miter = finish
            ? BrgJointSide(direction, tanB.xyz, facing, right, extra.w)
            : BrgJointSide(tanA.xyz, direction, facing, right, extra.w);
        position = endpoint + side * miter * (finish ? end.w : start.w);
        uv.x = finish ? tanB.w : tanA.w;
        color = BrgGammaToLinearColor(finish ? BrgUnpackHalf4(cols.zw) : BrgUnpackHalf4(cols.xy));
    }
    else
    {
        BrgParticleInstance inst = BrgDecodeCompactInstance();
        color = inst.color;
        flipbookFrame = inst.flipbookFrame;
        normal = GetWorldSpaceNormalizeViewDir(inst.position);
        float3 localPos = input.positionOS + _PivotOffset.xyz;

        if (shape == BRG_GEOM_MESH)
        {
            float4 rotation = BRG_PARTICLE_PROP_F4(_ParticleExtra0);
            float4 scale3 = BRG_PARTICLE_PROP_F4(_ParticleExtra1);
            float3 s = scale3.w > 0.5 ? scale3.xyz : inst.size.xxx;
            if (_MeshFlipIsUv > 0.5)
            {
                uv = (uv - 0.5) * inst.flipUV + 0.5;
            }
            else
            {
                localPos.xy *= inst.flipUV;
            }
            float3 rp = BrgRotateQuaternion(localPos * s, rotation);
            float3 rn = BrgRotateQuaternion(input.normalOS, rotation);
            int alignMode = (int)_RenderAlignment;
            if (alignMode == 1) // View
            {
                float3 camFwd = cross(right, up);
                position = inst.position + right * rp.x + up * rp.y + camFwd * rp.z;
                normal = right * rn.x + up * rn.y + camFwd * rn.z;
            }
            else if (alignMode == 4) // Facing
            {
                float3 fFwd = -normal;
                float3 fRight = BrgSafeNormalize(cross(up, fFwd), right);
                float3 fUp = cross(fFwd, fRight);
                position = inst.position + fRight * rp.x + fUp * rp.y + fFwd * rp.z;
                normal = fRight * rn.x + fUp * rn.y + fFwd * rn.z;
            }
            else
            {
                position = inst.position + rp;
                normal = rn;
            }
        }
        else if (shape == BRG_GEOM_VELOCITY_BILLBOARD)
        {
            uv = (uv - 0.5) * inst.flipUV + 0.5;
            float4 velStretch = BRG_PARTICLE_PROP_F4(_ParticleExtra0);
            float4 stretchParams = BRG_PARTICLE_PROP_F4(_ParticleExtra1);
            position = BrgTransformVelocityBillboard(
                input.positionOS, inst.position, normal, right, up, inst.size, velStretch, stretchParams, _PivotOffset.xyz);
        }
        else
        {
            uv = (uv - 0.5) * inst.flipUV + 0.5;
            bool applyDiagScale = false;
            if (shape == BRG_GEOM_AXIAL_BILLBOARD)
            {
                up = BrgSafeNormalize(BRG_PARTICLE_PROP_F4(_ParticleExtra0).xyz, up);
                right = BrgSafeNormalize(cross(normal, up), right);
            }
            else if (shape == BRG_GEOM_HORIZONTAL_BILLBOARD)
            {
                right = float3(1.0, 0.0, 0.0);
                up    = float3(0.0, 0.0, 1.0);
                normal = float3(0.0, 1.0, 0.0);
                applyDiagScale = true;
            }
            else if (shape == BRG_GEOM_VERTICAL_BILLBOARD)
            {
                up = float3(0.0, 1.0, 0.0);
                right = BrgSafeNormalize(cross(normal, up), right);
                applyDiagScale = true;
            }
            else if ((int)_RenderAlignment == 4) // Billboard Facing
            {
                float3 fFwd = -normal;
                right = BrgSafeNormalize(cross(up, fFwd), right);
                up = cross(fFwd, right);
            }
            else if ((int)_RenderAlignment == 2) // Billboard World
            {
                right = float3(1.0, 0.0, 0.0);
                up    = float3(0.0, 1.0, 0.0);
                normal = float3(0.0, 0.0, -1.0);
            }
            float4 scale3 = BRG_PARTICLE_PROP_F4(_ParticleExtra1);
            float2 sz = scale3.w > 0.5 ? scale3.xy : inst.size.xx;
            float2 local = localPos.xy * sz;
            if (applyDiagScale)
                local *= 0.70710678;
            if (inst.rotZ != 0.0)
            {
                float sine, cosine;
                sincos(inst.rotZ, sine, cosine);
                local = float2(cosine * local.x - sine * local.y, sine * local.x + cosine * local.y);
            }
            position = inst.position + right * local.x + up * local.y + normal * (_PivotOffset.z * sz.x);
        }
    }

#if defined(_FLIPBOOKBLENDING_ON)
    BrgComputeFlipbookUV(uv, _Tiles.xy, flipbookFrame, _BaseMap_ST, output.uv, output.blendFrame);
#else
    if (_Tiles.x * _Tiles.y > 1.5)
    {
        float4 uvPair;
        half unusedBlend;
        BrgComputeFlipbookUV(uv, _Tiles.xy, flipbookFrame, _BaseMap_ST, uvPair, unusedBlend);
        output.uv = uvPair.xy;
    }
    else
    {
        output.uv = uv * _BaseMap_ST.xy + _BaseMap_ST.zw;
    }
#endif

    output.world = position;
    output.normal = (half3)normal;
#if defined(BRGPARTICLE_SHADOW_CASTER)
    position = ApplyShadowBias(position, normal, _LightDirection);
    float4 clipPos = TransformWorldToHClip(position);
    #if UNITY_REVERSED_Z
    clipPos.z = min(clipPos.z, UNITY_NEAR_CLIP_VALUE);
    #else
    clipPos.z = max(clipPos.z, UNITY_NEAR_CLIP_VALUE);
    #endif
    output.positionCS = clipPos;
#else
    output.positionCS = TransformWorldToHClip(position);
#endif
    output.color = color * _BaseColor;
    return output;
}
#endif

#if defined(BRGPARTICLE_TRAIL_STRIP)
// Compact 28-byte TrailVertex:
//   +0..15  float4(position.xyz, width)
//   +16..27 uint3(half2(color.rg), half2(color.ba), asuint(u))
#define BRG_TRAIL_VERTEX_STRIDE 28u

struct TrailStripAttributes
{
    uint vertex : SV_VertexID;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

ParticleVaryings TrailStripVert(TrailStripAttributes input)
{
    UNITY_SETUP_INSTANCE_ID(input);
    ParticleVaryings output = (ParticleVaryings)0;
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
#if defined(UNITY_DOTS_INSTANCING_ENABLED) && !defined(UNITY_DOTS_INSTANCING_UNIFORM_BUFFER)
    uint4 strip  = BRG_PARTICLE_PROP_U4(_ParticlePacked);
    float4 extra = BRG_PARTICLE_PROP_F4(_ParticleExtra0);
    uint last = strip.z - 1u;
    uint pointIndex = min(input.vertex >> 1, last);
    uint baseAddress = strip.x + strip.y * BRG_TRAIL_VERTEX_STRIDE;
    uint address = baseAddress + pointIndex * BRG_TRAIL_VERTEX_STRIDE;
    float4 positionWidth = asfloat(unity_DOTSInstanceData.Load4(address));
    uint3  packedTail    = unity_DOTSInstanceData.Load3(address + 16u);
    float3 before = 0.0;
    float3 after  = 0.0;
    if (pointIndex > 0u)
        before = positionWidth.xyz - asfloat(unity_DOTSInstanceData.Load3(address - BRG_TRAIL_VERTEX_STRIDE));
    if (pointIndex < last)
        after = asfloat(unity_DOTSInstanceData.Load3(address + BRG_TRAIL_VERTEX_STRIDE)) - positionWidth.xyz;
    if (pointIndex == 0u) before = after;
    if (pointIndex == last) after = before;
    float3 facing = BrgSafeNormalize(extra.xyz, GetWorldSpaceNormalizeViewDir(positionWidth.xyz));
    float3 right  = float3(UNITY_MATRIX_I_V._m00, UNITY_MATRIX_I_V._m10, UNITY_MATRIX_I_V._m20);
    float side = (input.vertex & 1u) ? 1.0 : -1.0;
    float3 miter = BrgJointSide(before, after, facing, right, extra.w);
    output.world = positionWidth.xyz + side * miter * positionWidth.w;
    output.positionCS = TransformWorldToHClip(output.world);
    float2 uv = float2(asfloat(packedTail.z), (float)(input.vertex & 1u));
    output.uv = uv * _BaseMap_ST.xy + _BaseMap_ST.zw;
    output.color = BrgGammaToLinearColor(BrgUnpackHalf4(packedTail.xy)) * _BaseColor;
#endif
    return output;
}

ParticleVaryings ParticleVert(TrailStripAttributes input)
{
    return TrailStripVert(input);
}
#endif

half4 ParticleColor(ParticleVaryings input, bool depthFade)
{
    UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
#if defined(_FLIPBOOKBLENDING_ON) && !defined(BRGPARTICLE_TRAIL_STRIP)
    half4 a = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv.xy);
    half4 b = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv.zw);
    half4 color = input.color * lerp(a, b, input.blendFrame);
#else
    half4 a = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv);
    half4 color = input.color * a;
#endif

#if defined(_ALPHATEST_ON)
    clip(color.a - _Cutoff);
#endif

#if defined(BRGPARTICLE_OIT)
    bool manualDepth = _BrgParticleScreen.z > 0.5;
#else
    const bool manualDepth = false;
#endif

#if defined(_SOFTPARTICLES_ON) || defined(BRGPARTICLE_OIT)
    if (depthFade && (_SoftDistance > 0.0h || manualDepth))
    {
        float2 screenUV = manualDepth ? input.positionCS.xy * _BrgParticleScreen.xy : GetNormalizedScreenSpaceUV(input.positionCS);
        float depth = SampleSceneDepth(screenUV);
        float eye = unity_OrthoParams.w > 0.5 ? LinearDepthToEyeDepth(depth) : LinearEyeDepth(depth, _ZBufferParams);
        float own = -TransformWorldToView(input.world).z;
        if (manualDepth)
            clip(eye - own + 0.001);
        if (_SoftDistance > 0.0h)
            color.a *= saturate((half)((eye - own) / (float)_SoftDistance));
    }
#endif

#if !defined(BRGPARTICLE_TRAIL_STRIP) && defined(BRGPARTICLE_LIT)
    if (depthFade && _ParticleLit > 0.5h)
    {
        half3 n = normalize(input.normal);
        Light mainLight = GetMainLight(TransformWorldToShadowCoord(input.world));
        half ndl = saturate(dot(n, (half3)mainLight.direction));
        half3 ambient = SampleSH(n);
        half3 lit = ambient + (half3)mainLight.color * (ndl * (half)mainLight.shadowAttenuation);
    #if defined(_ADDITIONAL_LIGHTS)
        uint lightCount = GetAdditionalLightsCount();
        for (uint li = 0u; li < lightCount; li++)
        {
            Light addLight = GetAdditionalLight(li, input.world);
            half addNdl = saturate(dot(n, (half3)addLight.direction));
            lit += (half3)addLight.color * (addNdl * (half)(addLight.distanceAttenuation * addLight.shadowAttenuation));
        }
    #endif
        color.rgb *= max(half3(0.05h, 0.05h, 0.05h), lit);
    }
#endif
    return color;
}

half4 ParticleFrag(ParticleVaryings input) : SV_Target { return ParticleColor(input, true); }
half4 ParticleDepth(ParticleVaryings input) : SV_Target { ParticleColor(input, false); return 0; }
#endif
#endif
