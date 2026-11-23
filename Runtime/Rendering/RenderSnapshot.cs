using System;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

using BrgParticle;
using BrgParticle.Runtime.Simulation;

namespace BrgParticle.Runtime.Rendering
{
    // Compact 28-byte TrailVertex:
    //   +0..15  float4(position.xyz, halfWidth)
    //   +16..23 uint2(half2(color.rg), half2(color.ba))
    //   +24..27 float U
    internal struct TrailVertex
    {
        public const int Stride = 28;

        public float4 PositionWidth;
        public uint ColorRG;
        public uint ColorBA;
        public float U;

        public Vector4 Color => new Vector4(
            math.f16tof32(ColorRG & 0xFFFFu),
            math.f16tof32(ColorRG >> 16),
            math.f16tof32(ColorBA & 0xFFFFu),
            math.f16tof32(ColorBA >> 16));
    }

    internal readonly struct TrailStrip
    {
        public readonly ParticleEmitterSettings Settings;
        public readonly Bounds Bounds;
        public readonly Vector4 AxisAndMiter;
        public readonly int First, Count;

        public TrailStrip(ParticleEmitterSettings settings, Bounds bounds, Vector4 axisAndMiter, int first, int count)
        {
            Settings = settings;
            Bounds = bounds;
            AxisAndMiter = axisAndMiter;
            First = first;
            Count = count;
        }
    }

    [Serializable]
    internal struct RenderSample
    {
        public long Id;
        public int EmitterIndex;
        public ParticleGeometry Geometry;
        public Vector4 Start, End, Color, EndColor, TangentA, TangentB, Extra;

        public Vector3 Center => Geometry == ParticleGeometry.Trail
            ? (Vector3)(Start + End) * .5f : (Vector3)Start;

        public float Radius
        {
            get
            {
                if (Geometry == ParticleGeometry.Trail)
                    return Vector3.Distance(Start, End) * .5f + Mathf.Max(Start.w, End.w) * Mathf.Max(1, Extra.w);
                if (Geometry == ParticleGeometry.Mesh)
                    return Mathf.Abs(Start.w) * End.w;
                if (Geometry == ParticleGeometry.VelocityBillboard)
                    return Start.w * 1.42f + ((Vector3)End).magnitude * End.w * .5f;
                return Start.w * 1.42f;
            }
        }
    }

    internal readonly struct RenderInstance
    {
        public readonly RenderSample Sample;
        public readonly ParticleEmitterSettings Settings;

        public RenderInstance(in RenderSample sample, ParticleEmitterSettings settings)
        {
            Sample = sample;
            Settings = settings;
        }
    }
}
