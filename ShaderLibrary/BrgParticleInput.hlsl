#ifndef BRGPARTICLE_INPUT_INCLUDED
#define BRGPARTICLE_INPUT_INCLUDED

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

// Public DOTS Instancing contract for BRG Particle v2.0.
// Compatible with Desktop (Metal / D3D12 / Vulkan), iOS (Metal), and Android (Vulkan).
#if defined(UNITY_DOTS_INSTANCING_ENABLED)
UNITY_DOTS_INSTANCING_START(UserPropertyMetadata)
    UNITY_DOTS_INSTANCED_PROP(float4, _ParticlePosSize)
    UNITY_DOTS_INSTANCED_PROP(uint4,  _ParticlePacked)
    UNITY_DOTS_INSTANCED_PROP(float4, _ParticleExtra0)
    UNITY_DOTS_INSTANCED_PROP(float4, _ParticleExtra1)
    UNITY_DOTS_INSTANCED_PROP(float4, _ParticleExtra2)
    UNITY_DOTS_INSTANCED_PROP(float4, _ParticleExtra3)
    UNITY_DOTS_INSTANCED_PROP(float4, _ParticleCustom1)
    UNITY_DOTS_INSTANCED_PROP(float4, _ParticleCustom2)
UNITY_DOTS_INSTANCING_END(UserPropertyMetadata)

#define BRG_PARTICLE_PROP_F4(name) UNITY_ACCESS_DOTS_INSTANCED_PROP(float4, name)
#define BRG_PARTICLE_PROP_U4(name) UNITY_ACCESS_DOTS_INSTANCED_PROP(uint4,  name)
#else
#define BRG_PARTICLE_PROP_F4(name) float4(0, 0, 0, 1)
#define BRG_PARTICLE_PROP_U4(name) uint4(0x3C003C00u, 0x3C003C00u, 0u, 0u)
#endif

// Geometry kind constants matching BrgParticle.ParticleGeometry.
#define BRG_GEOM_BILLBOARD            0
#define BRG_GEOM_AXIAL_BILLBOARD      1
#define BRG_GEOM_VELOCITY_BILLBOARD   2
#define BRG_GEOM_MESH                 3
#define BRG_GEOM_TRAIL                4
#define BRG_GEOM_HORIZONTAL_BILLBOARD 5
#define BRG_GEOM_VERTICAL_BILLBOARD   6

half2 BrgUnpackHalf2(uint packed)
{
    return half2(f16tof32(packed & 0xFFFFu), f16tof32(packed >> 16));
}

half4 BrgUnpackHalf4(uint2 packed)
{
    return half4(BrgUnpackHalf2(packed.x), BrgUnpackHalf2(packed.y));
}

float3 BrgSafeNormalize(float3 v, float3 fallback)
{
    float d = dot(v, v);
    return d > 1e-10 ? v * rsqrt(max(d, 1e-10)) : fallback;
}

float3 BrgRotateQuaternion(float3 v, float4 q)
{
    float3 t = 2.0 * cross(q.xyz, v);
    return v + q.w * t + cross(q.xyz, t);
}

float3 BrgJointSide(float3 a, float3 b, float3 facing, float3 fallback, float limit)
{
    float3 na = BrgSafeNormalize(cross(facing, BrgSafeNormalize(a, b)), fallback);
    float3 nb = BrgSafeNormalize(cross(facing, BrgSafeNormalize(b, a)), na);
    float3 join = BrgSafeNormalize(na + nb, fallback);
    float scale = min(max(1.0, limit), rcp(max(0.001, abs(dot(join, nb)))));
    return join * scale;
}

struct BrgParticleInstance
{
    float3 position;
    float  size;
    half4  color;
    float  rotZ;
    half   age01;
    float  flipbookFrame;
    half   randomSeed;
};

BrgParticleInstance BrgDecodeCompactInstance()
{
    float4 posSize = BRG_PARTICLE_PROP_F4(_ParticlePosSize);
    uint4  packed  = BRG_PARTICLE_PROP_U4(_ParticlePacked);
    half2  rg      = BrgUnpackHalf2(packed.x);
    half2  ba      = BrgUnpackHalf2(packed.y);
    half2  rotAge  = BrgUnpackHalf2(packed.z);
    half2  frmSeed = BrgUnpackHalf2(packed.w);

    BrgParticleInstance inst;
    inst.position      = posSize.xyz;
    inst.size          = posSize.w;
    inst.color         = half4(rg, ba);
    inst.rotZ          = (float)rotAge.x;
    inst.age01         = rotAge.y;
    inst.flipbookFrame = (float)frmSeed.x;
    inst.randomSeed    = frmSeed.y;
    return inst;
}

void BrgComputeFlipbookUV(float2 uv, float2 tiles, float frameValue, float4 baseST, out float4 outUV, out half outBlend)
{
    float2 safeTiles = max(float2(1.0, 1.0), tiles);
    float totalFrames = max(1.0, safeTiles.x * safeTiles.y);
    float maxIndex = totalFrames - 1.0;
    float clamped = clamp(frameValue, 0.0, maxIndex);
    float idA = floor(clamped);
    float idB = min(idA + 1.0, maxIndex);
    float invTilesX = rcp(safeTiles.x);
    float2 invTiles = rcp(safeTiles);
    float rowA = floor(idA * invTilesX);
    float rowB = floor(idB * invTilesX);
    float2 offsetA = float2(idA - rowA * safeTiles.x, safeTiles.y - 1.0 - rowA);
    float2 offsetB = float2(idB - rowB * safeTiles.x, safeTiles.y - 1.0 - rowB);
    outUV.xy = ((uv + offsetA) * invTiles) * baseST.xy + baseST.zw;
    outUV.zw = ((uv + offsetB) * invTiles) * baseST.xy + baseST.zw;
    outBlend = (half)frac(clamped);
}

#endif
