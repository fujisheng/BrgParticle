using System.Runtime.CompilerServices;
using Unity.Mathematics;

using BrgParticle;

namespace BrgParticle.Runtime.Simulation
{
    // Burst-friendly 3D Simplex / Curl Noise matching the HLSL compute shader math.
    internal static class SimNoise
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float3 EvaluateVector(float3 p, float time, float frequency, float scrollSpeed, int octaves, bool curl)
        {
            float3 samplePos = p * frequency + new float3(0, time * scrollSpeed, 0);
            if (curl)
                return Curl3D(samplePos);

            float3 total = float3.zero;
            float amp = 1f;
            float norm = 0f;
            float freq = 1f;
            int count = math.clamp(octaves, 1, 3);
            for (int o = 0; o < count; o++)
            {
                float3 q = samplePos * freq;
                total += new float3(
                    noise.snoise(q),
                    noise.snoise(q + new float3(31.416f, -47.853f, 12.793f)),
                    noise.snoise(q + new float3(-23.140f, 19.371f, -37.219f))) * amp;
                norm += amp;
                amp *= 0.5f;
                freq *= 2.0f;
            }
            return total / norm;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float3 Curl3D(float3 p)
        {
            const float e = 0.01f;
            const float inv2e = 1f / (2f * e);
            float3 offsetY = new float3(31.416f, -47.853f, 12.793f);
            float3 offsetZ = new float3(-23.140f, 19.371f, -37.219f);

            float dx_y = (noise.snoise(p + offsetY + new float3(e, 0, 0)) - noise.snoise(p + offsetY - new float3(e, 0, 0))) * inv2e;
            float dx_z = (noise.snoise(p + offsetZ + new float3(e, 0, 0)) - noise.snoise(p + offsetZ - new float3(e, 0, 0))) * inv2e;
            float dy_x = (noise.snoise(p + new float3(0, e, 0)) - noise.snoise(p - new float3(0, e, 0))) * inv2e;
            float dy_z = (noise.snoise(p + offsetZ + new float3(0, e, 0)) - noise.snoise(p + offsetZ - new float3(0, e, 0))) * inv2e;
            float dz_x = (noise.snoise(p + new float3(0, 0, e)) - noise.snoise(p - new float3(0, 0, e))) * inv2e;
            float dz_y = (noise.snoise(p + offsetY + new float3(0, 0, e)) - noise.snoise(p + offsetY - new float3(0, 0, e))) * inv2e;

            return new float3(dy_z - dz_y, dz_x - dx_z, dx_y - dy_x);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint PackHalf2(float a, float b)
        {
            return (math.f32tof16(a) & 0xFFFFu) | (math.f32tof16(b) << 16);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint4 PackCompactInstance(float4 color, float rotZ, float age01, float flipbookFrame, float randomSeed)
        {
            return new uint4(
                PackHalf2(color.x, color.y),
                PackHalf2(color.z, color.w),
                PackHalf2(rotZ, age01),
                PackHalf2(flipbookFrame, randomSeed));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint4 PackTrailQuadColors(float4 colorA, float4 colorB)
        {
            return new uint4(
                PackHalf2(colorA.x, colorA.y),
                PackHalf2(colorA.z, colorA.w),
                PackHalf2(colorB.x, colorB.y),
                PackHalf2(colorB.z, colorB.w));
        }
    }
}
