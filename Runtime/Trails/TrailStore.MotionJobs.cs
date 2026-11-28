using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;

using BrgParticle.Runtime.Simulation;
using BrgParticle.Runtime.Rendering;

namespace BrgParticle
{
    public sealed partial class ParticleWorld
    {
        private sealed partial class TrailStore
        {
            private static readonly ProfilerMarker MotionJobMarker = new ProfilerMarker("BrgParticle Sample Particle Trails");
            private NativeList<MotionWork> motionWork;
            private NativeArray<MotionStyle> motionStyles;
            private int[] motionTracks;
            private ParticleTrailMode[] motionModes;
            private bool includesParticleMotion;

            private struct MotionWork
            {
                public int Track, Slot, First, Count, Dropped, RibbonPoint;
            }

            private struct MotionStyle
            {
                public float4x4 SimulationMatrix, WorldToTrail;
                public float4 Tint;
                public float Time, MinDistance, MaxInterval, BreakDistance, Scale;
                public int Curves;
                public byte Flags; // bit 0: WorldSpace, bit 1: SimIdentity, bit 2: SizeAffectsWidth, bit 3: InheritParticleColor, bit 4: UseRandomStartColor
            }

            public void BeginParticleMotion(int particleCapacity)
            {
                if (!motionWork.IsCreated)
                {
                    motionWork = new NativeList<MotionWork>(Allocator.Persistent);
                    motionStyles = new NativeArray<MotionStyle>(emitterCapacity, Allocator.Persistent);
                    motionTracks = new int[particleCapacity];
                    motionModes = new ParticleTrailMode[emitterCapacity];
                }
                motionWork.Clear();
                includesParticleMotion = false;
                Array.Clear(motionModes, 0, motionModes.Length);
            }

            public ParticleTrailMode MotionMode(int emitter) => motionModes[emitter];

            public void QueueParticleMotion(RuntimeEmitter emitter, int slot, long particle)
            {
                int emitterSlot = emitter.Slot;
                int trackIndex = motionTracks[slot] - 1;
                if (trackIndex < 0 || !tracks[trackIndex].Key.MatchesParticle(emitterSlot, particle))
                {
                    trackIndex = Acquire(emitter, particle);
                    motionTracks[slot] = trackIndex + 1;
                    if (trackIndex < 0)
                        return;
                }
                includesParticleMotion = true;
                ref readonly var track = ref tracks[trackIndex];
                motionWork.Add(new MotionWork
                {
                    Track = trackIndex, Slot = slot, First = track.First, Count = track.Count, RibbonPoint = -1
                });
            }

            public void QueueRibbonMotion(int slot, long particle, int ribbonPoint)
            {
                var point = points[ribbonPoint];
                if (point.Particle != particle || point.Frozen)
                    return;
                motionWork.Add(new MotionWork { Slot = slot, RibbonPoint = ribbonPoint });
            }

            public void PrepareMotionStyle(RuntimeEmitter emitter, ParticleTrailMode mode)
            {
                var trail = emitter.Settings.Trail;
                byte flags = 0;
                if (trail.WorldSpace) flags |= 1;
                if (emitter.Settings.Space == ParticleSpace.World) flags |= 2;
                if (trail.SizeAffectsWidth) flags |= 4;
                if (trail.InheritParticleColor) flags |= 8;
                if (emitter.Settings.UseRandomStartColor) flags |= 16;
                float4 tint = !trail.InheritParticleColor
                    ? new float4(1f, 1f, 1f, 1f)
                    : ColorVector((emitter.Settings.UseRandomStartColor ? Color.white : emitter.Settings.StartColor) * emitter.AnimationTint);
                motionStyles[emitter.Slot] = new MotionStyle
                {
                    SimulationMatrix = emitter.SimulationMatrix,
                    WorldToTrail = trail.WorldSpace ? float4x4.identity : (float4x4)emitter.InverseEmitterMatrix,
                    Tint = tint,
                    Time = emitter.Effect.TrailTime,
                    MinDistance = trail.MinDistance,
                    MaxInterval = trail.MaxSampleInterval,
                    BreakDistance = trail.BreakDistance,
                    Scale = emitter.SimulationScale * emitter.AnimationSize,
                    Curves = emitter.Definition.CurveOffset,
                    Flags = flags
                };
                motionModes[emitter.Slot] = mode;
            }

            public void SampleQueuedParticleMotion(ParticlePagePool particles, NativeArray<CurveSample> curves,
                bool ribbonPointsMayHaveChanged)
            {
                if (ribbonPointsMayHaveChanged)
                {
                    // A later serial birth or retry may have overwritten a sparse Ribbon point.
                    // Validate the final addresses before workers can touch any of them.
                    for (int i = motionWork.Length - 1; i >= 0; i--)
                    {
                        var item = motionWork[i];
                        if (item.RibbonPoint < 0)
                            continue;
                        var point = points[item.RibbonPoint];
                        if (point.Particle != particles.Life[item.Slot].Id || point.Frozen)
                            motionWork.RemoveAtSwapBack(i);
                    }
                }
                int count = motionWork.Length;
                if (count == 0)
                    return;
                using (MotionJobMarker.Auto())
                {
                    new SampleTrailsJob
                    {
                        Work = motionWork.AsArray(), Styles = motionStyles, Curves = curves,
                        Life = particles.Life, Positions = particles.Positions, Points = points,
                        RingLength = slotsPerTrack, FirstId = nextId
                    }.Schedule(count, 64).Complete();
                }
                if (!includesParticleMotion)
                    return;
                // Reserve a disjoint ID range for each particle so scheduling order cannot change trail identity.
                nextId += (long)count * MaximumMotionSubdivisions;
                for (int i = 0; i < motionWork.Length; i++)
                {
                    var item = motionWork[i];
                    if (item.RibbonPoint >= 0)
                        continue;
                    ref var track = ref tracks[item.Track];
                    track.First = item.First;
                    track.Count = item.Count;
                    Dropped += (ulong)item.Dropped;
                }
            }

            [BurstCompile(FloatMode = FloatMode.Fast)]
            private struct SampleTrailsJob : IJobParallelFor
            {
                public NativeArray<MotionWork> Work;
                [ReadOnly] public NativeArray<MotionStyle> Styles;
                [ReadOnly] public NativeArray<CurveSample> Curves;
                [ReadOnly] public NativeArray<ParticleLife> Life;
                [ReadOnly] public NativeArray<float3> Positions;
                // Particle samples own disjoint rings. Ribbon samples own validated point addresses.
                [NativeDisableParallelForRestriction] public NativeArray<Point> Points;
                public long FirstId;
                public int RingLength;

                public void Execute(int index)
                {
                    var work = Work[index];
                    var life = Life[work.Slot];
                    var style = Styles[life.EmitterSlot];
                    float3 pos = (style.Flags & 2) != 0 ? Positions[work.Slot] : math.transform(style.SimulationMatrix, Positions[work.Slot]);
                    if ((style.Flags & 1) == 0)
                        pos = math.transform(style.WorldToTrail, pos);
                    Vector3 position = pos;
                    var curve = BurstParticleSimulator.Sample(Curves, style.Curves, life.Age / life.Lifetime);
                    float pSize = math.max(0f, life.Size * math.max(0f, curve.Size) * style.Scale);
                    float4 c = style.Tint;
                    if ((style.Flags & 8) != 0)
                    {
                        float4 mul = new float4(
                            math.f16tof32(life.ColorRG & 0xFFFFu), math.f16tof32(life.ColorRG >> 16),
                            math.f16tof32(life.ColorBA & 0xFFFFu), math.f16tof32(life.ColorBA >> 16));
                        c = curve.Color * mul * style.Tint;
                    }
                    if (work.RibbonPoint >= 0)
                    {
                        var point = Points[work.RibbonPoint];
                        point.Position = position;
                        point.Color = new Color(c.x, c.y, c.z, c.w);
                        point.Time = style.Time;
                        point.Size = pSize;
                        Points[work.RibbonPoint] = point;
                        return;
                    }
                    int start = work.Track * RingLength;
                    long id = FirstId + (long)index * MaximumMotionSubdivisions;
                    var tail = work.Count > 0 ? Points[start + Slot(work.First + work.Count - 1)] : default;
                    float distance = 0;
                    bool breakBefore = false;
                    int steps = work.Count > 0 ? MotionSubdivisions(tail, position, style.Time, style.MinDistance,
                        style.MaxInterval, style.BreakDistance, out distance, out breakBefore) : 1;
                    if (steps == 0)
                        return;
                    Color color = new Color(c.x, c.y, c.z, c.w);
                    for (int step = 1; step <= steps; step++)
                    {
                        var point = work.Count > 0 ? InterpolateMotion(tail, position, color, style.Time, distance,
                            breakBefore, step / (float)steps, pSize) : new Point { ParticleSlot = -1, Position = position, Color = color, Time = style.Time, Size = pSize };
                        if (work.Count == RingLength)
                        {
                            work.First = Slot(work.First + 1);
                            work.Count--;
                            work.Dropped++;
                        }
                        point.Id = id + step;
                        Points[start + Slot(work.First + work.Count++)] = point;
                    }
                    Work[index] = work;
                }

                private int Slot(int ordinal) => ordinal < RingLength ? ordinal : ordinal - RingLength;
            }

            private void DisposeParticleMotion()
            {
                if (!motionWork.IsCreated)
                    return;
                motionStyles.Dispose();
                motionWork.Dispose();
            }
        }
    }
}
