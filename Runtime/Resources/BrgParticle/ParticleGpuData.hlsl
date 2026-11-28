#ifndef BRGPARTICLE_GPU_DATA
#define BRGPARTICLE_GPU_DATA

struct Particle
{
    float4 positionAge;
    float4 velocityLife;
    float4 appearance;
    uint emitter;
    uint generation;
    uint seed;
    uint trail;
};

struct Emitter
{
    float4 origin, axisX, axisY, axisZ, lifetimeSpeed, sizeAngle;
    float4 forceNoise, shape, collisionCenter, collisionSize, tint, options, appearance;
    float4 trailOptions, trailShape, trailAxis;
    float4 worldX, worldY, worldZ, worldOrigin, worldRotation, billboardAxis;
    float4 noiseParams;     // x=freq, y=scrollSpeed, z=octaves, w=curl
    float4 collisionExtra;  // x=dampen, y=lifetimeLoss, z=killOnCollide, w=useAngularVel
    float4 shapeExtra;      // x=radius, y=length, z=donutRadius, w=arcRad
    float4 flipbookParams;  // x=tilesTotal, y=cycles, z=startFrameMin, w=startFrameMax
    uint group, generation, maxParticles, geometry;
    uint flags, pad0, pad1, pad2;
};

struct Emission
{
    uint emitter, first, sequence, seed;
    uint generation, padding0, padding1, padding2;
};

struct Curve
{
    float4 color;
    float size, speed, angle, trailWidth;
    float4 trailColor;
};

uint PackHalf2Gpu(float a, float b)
{
    return (f32tof16(a) & 0xFFFFu) | (f32tof16(b) << 16);
}

uint2 PackHalf4Gpu(float4 c)
{
    return uint2(PackHalf2Gpu(c.x, c.y), PackHalf2Gpu(c.z, c.w));
}

float4 UnpackHalf4Gpu(uint2 packed)
{
    return float4(
        f16tof32(packed.x & 0xFFFFu),
        f16tof32(packed.x >> 16),
        f16tof32(packed.y & 0xFFFFu),
        f16tof32(packed.y >> 16));
}

uint4 PackCompactParticleGpu(float4 color, float rotZ, float age01, float flipbookFrame, float randomSeed)
{
    return uint4(
        PackHalf2Gpu(color.x, color.y),
        PackHalf2Gpu(color.z, color.w),
        PackHalf2Gpu(rotZ, age01),
        PackHalf2Gpu(flipbookFrame, randomSeed));
}

float SrgbChannelToLinearPreserveHdrGpu(float x)
{
    if (x <= 0.0) return 0.0;
    if (x <= 0.04045) return x * (1.0 / 12.92);
    if (x <= 1.0) return pow((x + 0.055) * (1.0 / 1.055), 2.4);
    return x;
}

float4 SrgbToLinearPreserveHdrGpu(float4 c)
{
    return float4(
        SrgbChannelToLinearPreserveHdrGpu(c.r),
        SrgbChannelToLinearPreserveHdrGpu(c.g),
        SrgbChannelToLinearPreserveHdrGpu(c.b),
        c.a);
}

float3 ParticleToWorldVector(Emitter e, float3 v)
{
    if ((e.flags & 2u) != 0u) return v;
    return e.worldX.xyz * v.x + e.worldY.xyz * v.y + e.worldZ.xyz * v.z;
}

float3 ParticleToWorld(Emitter e, float3 v)
{
    if ((e.flags & 2u) != 0u) return v;
    return e.worldX.xyz * v.x + e.worldY.xyz * v.y + e.worldZ.xyz * v.z + e.worldOrigin.xyz;
}

float4 ParticleMultiplyRotations(float4 a, float4 b)
{
    return float4(a.w * b.xyz + b.w * a.xyz + cross(a.xyz, b.xyz), a.w * b.w - dot(a.xyz, b.xyz));
}

// Lightweight 3D Simplex noise matching Burst SimNoise.cs
float3 BrgMod289(float3 x) { return x - floor(x * (1.0 / 289.0)) * 289.0; }
float4 BrgMod289(float4 x) { return x - floor(x * (1.0 / 289.0)) * 289.0; }
float4 BrgPermute(float4 x) { return BrgMod289(((x * 34.0) + 1.0) * x); }
float4 BrgTaylorInvSqrt(float4 r) { return 1.79284291400159 - 0.85373472095314 * r; }

float BrgSimplex3D(float3 v)
{
    const float2 C = float2(1.0 / 6.0, 1.0 / 3.0);
    const float4 D = float4(0.0, 0.5, 1.0, 2.0);
    float3 i = floor(v + dot(v, C.yyy));
    float3 x0 = v - i + dot(i, C.xxx);
    float3 g = step(x0.yzx, x0.xyz);
    float3 l = 1.0 - g;
    float3 i1 = min(g.xyz, l.zxy);
    float3 i2 = max(g.xyz, l.zxy);
    float3 x1 = x0 - i1 + C.xxx;
    float3 x2 = x0 - i2 + C.yyy;
    float3 x3 = x0 - D.yyy;
    i = BrgMod289(i);
    float4 p = BrgPermute(BrgPermute(BrgPermute(
                i.z + float4(0.0, i1.z, i2.z, 1.0))
              + i.y + float4(0.0, i1.y, i2.y, 1.0))
              + i.x + float4(0.0, i1.x, i2.x, 1.0));
    float n_ = 0.142857142857;
    float3 ns = n_ * D.wyz - D.xzx;
    float4 j = p - 49.0 * floor(p * ns.z * ns.z);
    float4 x_ = floor(j * ns.z);
    float4 y_ = floor(j - 7.0 * x_);
    float4 x = x_ * ns.x + ns.yyyy;
    float4 y = y_ * ns.x + ns.yyyy;
    float4 h = 1.0 - abs(x) - abs(y);
    float4 b0 = float4(x.xy, y.xy);
    float4 b1 = float4(x.zw, y.zw);
    float4 s0 = floor(b0) * 2.0 + 1.0;
    float4 s1 = floor(b1) * 2.0 + 1.0;
    float4 sh = -step(h, 0.0);
    float4 a0 = b0.xzyw + s0.xzyw * sh.xxyy;
    float4 a1 = b1.xzyw + s1.xzyw * sh.zzww;
    float3 p0 = float3(a0.xy, h.x);
    float3 p1 = float3(a0.zw, h.y);
    float3 p2 = float3(a1.xy, h.z);
    float3 p3 = float3(a1.zw, h.w);
    float4 norm = BrgTaylorInvSqrt(float4(dot(p0, p0), dot(p1, p1), dot(p2, p2), dot(p3, p3)));
    p0 *= norm.x; p1 *= norm.y; p2 *= norm.z; p3 *= norm.w;
    float4 m = max(0.6 - float4(dot(x0, x0), dot(x1, x1), dot(x2, x2), dot(x3, x3)), 0.0);
    m = m * m;
    return 42.0 * dot(m * m, float4(dot(p0, x0), dot(p1, x1), dot(p2, x2), dot(p3, x3)));
}

float3 EvaluateNoise3D(float3 pos, float time, float4 noiseParams)
{
    float freq = max(0.001, noiseParams.x);
    float scroll = noiseParams.y;
    float3 samplePos = pos * freq + float3(0, time * scroll, 0);
    float3 offY = float3(31.416, -47.853, 12.793);
    float3 offZ = float3(-23.140, 19.371, -37.219);
    if (noiseParams.w > 0.5)
    {
        const float e = 0.05;
        const float inv2e = 10.0;
        float dx_y = (BrgSimplex3D(samplePos + offY + float3(e, 0, 0)) - BrgSimplex3D(samplePos + offY - float3(e, 0, 0))) * inv2e;
        float dx_z = (BrgSimplex3D(samplePos + offZ + float3(e, 0, 0)) - BrgSimplex3D(samplePos + offZ - float3(e, 0, 0))) * inv2e;
        float dy_x = (BrgSimplex3D(samplePos + float3(0, e, 0)) - BrgSimplex3D(samplePos - float3(0, e, 0))) * inv2e;
        float dy_z = (BrgSimplex3D(samplePos + offZ + float3(0, e, 0)) - BrgSimplex3D(samplePos + offZ - float3(0, e, 0))) * inv2e;
        float dz_x = (BrgSimplex3D(samplePos + float3(0, 0, e)) - BrgSimplex3D(samplePos - float3(0, 0, e))) * inv2e;
        float dz_y = (BrgSimplex3D(samplePos + offY + float3(0, 0, e)) - BrgSimplex3D(samplePos + offY - float3(0, 0, e))) * inv2e;
        return float3(dy_z - dz_y, dz_x - dx_z, dx_y - dy_x);
    }
    int octaves = clamp((int)noiseParams.z, 1, 3);
    float3 total = 0;
    float amp = 1.0;
    float norm = 0.0;
    float f = 1.0;
    for (int o = 0; o < octaves; o++)
    {
        float3 q = samplePos * f;
        total += float3(BrgSimplex3D(q), BrgSimplex3D(q + offY), BrgSimplex3D(q + offZ)) * amp;
        norm += amp;
        amp *= 0.5;
        f *= 2.0;
    }
    return total / norm;
}

#endif
