using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Profiling;
using UnityEngine;

using BrgParticle.Runtime.Simulation;
using BrgParticle.Runtime.Rendering;

namespace BrgParticle
{
    public sealed partial class ParticleWorld
    {
        private static readonly ProfilerMarker TrailUpdateMarker = new ProfilerMarker("BrgParticle Update Trajectories");
        private static readonly ProfilerMarker TrailPruneMarker = new ProfilerMarker("BrgParticle Prune Trajectories");
        private static readonly ProfilerMarker TrailGeometryMarker = new ProfilerMarker("BrgParticle Build Trail Geometry");
        private TrailStore trails;
        private int trailEmitterCount;

        private sealed partial class TrailStore : IDisposable
        {
            private const int PointLimit = 1_048_576;
            private const int MaximumMotionSubdivisions = 4;
            private readonly struct Key : IEquatable<Key>
            {
                public readonly int Emitter;
                private readonly long source;
                private readonly ParticleTrailMode mode;
                public Key(int emitter, long source, ParticleTrailMode mode)
                {
                    Emitter = emitter;
                    this.source = source;
                    this.mode = mode;
                }
                public bool Equals(Key other) => Emitter == other.Emitter && source == other.source && mode == other.mode;
                public bool MatchesParticle(int emitter, long particle) =>
                    mode == ParticleTrailMode.Particle && Emitter == emitter && source == particle;
                public override bool Equals(object obj) => obj is Key other && Equals(other);
                public override int GetHashCode() => HashCode.Combine(Emitter, source, (int)mode);
            }

            private struct Point
            {
                public long Id, Particle;
                public int ParticleSlot;
                public Vector3 Position;
                public Color Color;
                public float Time, Distance, Size;
                public bool BreakBefore, Frozen, Gap;
            }

            private struct Track
            {
                public Key Key;
                public RuntimeEmitter Emitter;
                public int First, Count, FrozenCount;
            }

            private struct RenderPoint
            {
                public long Id;
                public Vector3 Position;
                public Color Color;
                public float Length, Cumulative, SampleDistance, Width, U, Size;
            }

            private NativeArray<Point> points;
            private readonly Track[] tracks;
            private readonly Dictionary<Key, int> lookup;
            private readonly List<int> active;
            private readonly int[] activePos;
            private readonly Stack<int> free;
            private readonly int slotsPerTrack;
            private readonly int emitterCapacity;
            private readonly int particleCapacity;
            // Ribbon slot state: 0 = unattached, -1 = pending attachment, -2 = evicted from ring, >= 1 = pointIndex + 1.
            private int[] ribbonPoints;
            private int pendingRibbonAttachments;
            private long nextId;
            public ulong Dropped { get; private set; }
            public int Count => active.Count;
            public bool HasPendingRibbonAttachments => pendingRibbonAttachments != 0;

            public TrailStore(ParticleBudget budget, int slotCapacity)
            {
                slotsPerTrack = budget.PointsPerTrajectory;
                emitterCapacity = budget.Emitters;
                particleCapacity = slotCapacity;
                int count = Math.Min(budget.Trajectories, PointLimit / slotsPerTrack);
                points = new NativeArray<Point>(count * slotsPerTrack, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                tracks = new Track[count];
                active = new List<int>(count);
                activePos = new int[count];
                Array.Fill(activePos, -1);
                free = FreeSlots(count);
                lookup = new Dictionary<Key, int>(count);
            }

            public void OnSlotMoved(int fromSlot, int toSlot)
            {
                if (ribbonPoints != null && (uint)fromSlot < (uint)ribbonPoints.Length && (uint)toSlot < (uint)ribbonPoints.Length)
                {
                    int oldTo = ribbonPoints[toSlot];
                    if (oldTo == -1)
                        pendingRibbonAttachments--;
                    int moved = ribbonPoints[fromSlot];
                    ribbonPoints[toSlot] = moved;
                    ribbonPoints[fromSlot] = 0;
                    if (moved > 0)
                    {
                        int loc = moved - 1;
                        var pt = points[loc];
                        pt.ParticleSlot = toSlot;
                        points[loc] = pt;
                    }
                }
                if (motionTracks != null && (uint)fromSlot < (uint)motionTracks.Length && (uint)toSlot < (uint)motionTracks.Length)
                {
                    motionTracks[toSlot] = motionTracks[fromSlot];
                    motionTracks[fromSlot] = 0;
                }
            }

            private int Acquire(RuntimeEmitter emitter, long source)
            {
                var key = new Key(emitter.Slot, source, emitter.Settings.Trail.Mode);
                if (lookup.TryGetValue(key, out int index))
                    return index;
                if (free.Count == 0)
                {
                    Dropped++;
                    return -1;
                }
                index = free.Pop();
                tracks[index] = new Track { Key = key, Emitter = emitter };
                activePos[index] = active.Count;
                active.Add(index);
                lookup.Add(key, index);
                emitter.Effect.Tracks++;
                return index;
            }

            private int Locate(int trackIndex, in Track track, int ordinal)
            {
                int idx = track.First + ordinal;
                if (idx >= slotsPerTrack)
                    idx -= slotsPerTrack;
                return trackIndex * slotsPerTrack + idx;
            }

            public void SampleMotion(RuntimeEmitter emitter, long source, Vector3 world, Color color, float size = 1f)
            {
                int index = Acquire(emitter, source);
                if (index < 0)
                    return;
                ref Track track = ref tracks[index];
                var settings = emitter.Settings.Trail;
                Vector3 position = Untether(emitter, world);
                float now = emitter.Effect.TrailTime;
                if (track.Count == 0)
                {
                    Append(index, ref track, new Point { ParticleSlot = -1, Position = position, Color = color, Time = now, Size = size });
                    return;
                }
                var tail = points[Locate(index, track, track.Count - 1)];
                int subdivisions = MotionSubdivisions(tail, position, now, settings.MinDistance, settings.MaxSampleInterval,
                    settings.BreakDistance, out float distance, out bool breakBefore);
                if (subdivisions == 0)
                {
                    if (track.Count >= 2 && distance > 1e-6f && !breakBefore)
                    {
                        int headSlot = Locate(index, track, track.Count - 1);
                        var head = points[headSlot];
                        head.Position = position;
                        head.Color = color;
                        head.Time = now;
                        head.Size = size;
                        points[headSlot] = head;
                    }
                    return;
                }
                for (int n = 1; n <= subdivisions; n++)
                {
                    float fraction = n / (float)subdivisions;
                    Append(index, ref track, InterpolateMotion(tail, position, color, now, distance, breakBefore, fraction, size));
                }
            }

            private static int MotionSubdivisions(in Point tail, Vector3 position, float time, float minDistance,
                float maxInterval, float breakDistance, out float distance, out bool breakBefore)
            {
                distance = Vector3.Distance(tail.Position, position);
                breakBefore = distance > breakDistance;
                if (distance < 1e-5f || (distance < minDistance && time - tail.Time < maxInterval))
                    return 0;
                return breakBefore ? 1 : Mathf.Clamp(Mathf.FloorToInt(distance / minDistance), 1, MaximumMotionSubdivisions);
            }

            private static Point InterpolateMotion(in Point tail, Vector3 position, Color color, float time,
                float distance, bool breakBefore, float fraction, float size = 1f) => new Point
            {
                ParticleSlot = -1,
                Position = Vector3.Lerp(tail.Position, position, fraction),
                Color = Color.LerpUnclamped(tail.Color, color, fraction),
                Time = Mathf.Lerp(tail.Time, time, fraction),
                Distance = breakBefore ? 0 : tail.Distance + distance * fraction,
                Size = Mathf.Lerp(tail.Size, size, fraction),
                BreakBefore = breakBefore
            };

            public int RibbonPoint(int slot)
            {
                if (ribbonPoints == null)
                    return -1;
                int encoded = ribbonPoints[slot];
                return encoded > 0 ? encoded - 1 : (encoded == -2 ? -2 : -1);
            }

            private void SetRibbonAddress(int slot, int address)
            {
                if (ribbonPoints[slot] == -1)
                    pendingRibbonAttachments--;
                if (address == -1)
                    pendingRibbonAttachments++;
                ribbonPoints[slot] = address;
            }

            public void SampleRibbon(RuntimeEmitter emitter, int slot, in ParticleLife life, Vector3 world, Color color, float size = 1f)
            {
                ribbonPoints ??= new int[particleCapacity];
                int encoded = ribbonPoints[slot];
                if (encoded == -2)
                    return;
                float now = emitter.Effect.TrailTime;
                Vector3 position = Untether(emitter, world);
                if (encoded > 0)
                {
                    int existing = encoded - 1;
                    var point = points[existing];
                    point.Position = position;
                    point.Color = color;
                    point.Time = now;
                    point.Size = size;
                    points[existing] = point;
                    return;
                }

                uint lane = life.Sequence % (uint)emitter.Settings.Trail.RibbonCount;
                int index = Acquire(emitter, lane);
                if (index < 0)
                {
                    SetRibbonAddress(slot, -1);
                    return;
                }
                ref Track track = ref tracks[index];
                bool gap = track.Count > 0 && Vector3.Distance(
                    points[Locate(index, track, track.Count - 1)].Position, position) > emitter.Settings.Trail.BreakDistance;
                int location = Append(index, ref track, new Point
                {
                    Particle = life.Id, ParticleSlot = slot, Position = position, Color = color, Time = now, Size = size, BreakBefore = gap
                });
                SetRibbonAddress(slot, location + 1);
            }

            private int Append(int index, ref Track track, Point point)
            {
                if (track.Count == slotsPerTrack)
                {
                    int oldLoc = Locate(index, track, 0);
                    var old = points[oldLoc];
                    if (old.ParticleSlot >= 0 && !old.Frozen && ribbonPoints != null && ribbonPoints[old.ParticleSlot] == oldLoc + 1)
                        SetRibbonAddress(old.ParticleSlot, -2);
                    if (old.Frozen)
                        track.FrozenCount--;
                    PopFirst(ref track);
                    Dropped++;
                }
                int location = Locate(index, track, track.Count++);
                point.Id = ++nextId;
                points[location] = point;
                return location;
            }

            private void PopFirst(ref Track track)
            {
                int next = track.First + 1;
                track.First = next == slotsPerTrack ? 0 : next;
                track.Count--;
            }

            public void Death(RuntimeEmitter emitter, int slot, long particle)
            {
                var settings = emitter.Settings.Trail;
                if (settings == null)
                    return;
                if (settings.Mode == ParticleTrailMode.Particle && settings.DieWithSource &&
                    lookup.TryGetValue(new Key(emitter.Slot, particle, ParticleTrailMode.Particle), out int index))
                    Release(index);
                if (settings.Mode == ParticleTrailMode.Ribbon)
                {
                    if (ribbonPoints == null)
                        return;
                    int encoded = ribbonPoints[slot];
                    SetRibbonAddress(slot, 0);
                    if (encoded <= 0)
                        return;
                    int location = encoded - 1;
                    var point = points[location];
                    if (point.Particle != particle || point.Frozen)
                        return;
                    point.ParticleSlot = -1;
                    point.Frozen = true;
                    point.Gap = settings.DieWithSource;
                    point.Time = emitter.Effect.TrailTime;
                    points[location] = point;
                    tracks[location / slotsPerTrack].FrozenCount++;
                }
            }

            public void Prune(EffectInstance only)
            {
                using var marker = TrailPruneMarker.Auto();
                for (int activeIndex = active.Count - 1; activeIndex >= 0; activeIndex--)
                {
                    int index = active[activeIndex];
                    ref Track track = ref tracks[index];
                    var effect = track.Emitter.Effect;
                    if (effect.Paused || (only != null && effect != only))
                        continue;
                    var settings = track.Emitter.Settings.Trail;
                    float before = effect.TrailTime - settings.Lifetime;
                    bool ribbon = settings.Mode == ParticleTrailMode.Ribbon;
                    if (HasFrozenInterior(index, track))
                    {
                        for (int i = 1; i + 1 < track.Count; i++)
                        {
                            int address = Locate(index, track, i);
                            var point = points[address];
                            if (point.Frozen && (point.Time <= before ||
                                IsExpired(points[Locate(index, track, i - 1)], before, true) ||
                                IsExpired(points[Locate(index, track, i + 1)], before, true)))
                            {
                                point.Gap = true;
                                points[address] = point;
                            }
                        }
                    }
                    while (track.Count > 0)
                    {
                        var point = points[Locate(index, track, 0)];
                        if (!IsExpired(point, before, ribbon))
                            break;
                        if (point.Frozen)
                            track.FrozenCount--;
                        PopFirst(ref track);
                    }
                    while (track.Count > 0)
                    {
                        var point = points[Locate(index, track, track.Count - 1)];
                        if (!IsExpired(point, before, ribbon))
                            break;
                        if (point.Frozen)
                            track.FrozenCount--;
                        track.Count--;
                    }
                    if (track.Count == 0 || (!effect.Playing && track.Emitter.Alive == 0 &&
                        settings.Mode == ParticleTrailMode.Emitter && settings.DieWithSource))
                        Release(index);
                }
            }

            private bool HasFrozenInterior(int index, in Track track)
            {
                if (track.Count <= 2 || track.FrozenCount == 0)
                    return false;
                int frozenEnds = (points[Locate(index, track, 0)].Frozen ? 1 : 0) +
                    (points[Locate(index, track, track.Count - 1)].Frozen ? 1 : 0);
                return track.FrozenCount > frozenEnds;
            }

            private static bool IsExpired(in Point point, float before, bool ribbon) =>
                point.Gap || ((!ribbon || point.Frozen) && point.Time <= before);

            public void Clear(EffectInstance effect)
            {
                for (int i = active.Count - 1; i >= 0; i--)
                {
                    int index = active[i];
                    if (tracks[index].Emitter.Effect == effect)
                        Release(index);
                }
            }

            private void Release(int index)
            {
                var track = tracks[index];
                if (ribbonPoints != null && track.Emitter.Settings.Trail.Mode == ParticleTrailMode.Ribbon)
                {
                    for (int i = 0; i < track.Count; i++)
                    {
                        int loc = Locate(index, track, i);
                        var pt = points[loc];
                        if (pt.ParticleSlot >= 0 && !pt.Frozen && ribbonPoints[pt.ParticleSlot] == loc + 1)
                            SetRibbonAddress(pt.ParticleSlot, 0);
                    }
                }
                lookup.Remove(track.Key);
                int pos = activePos[index];
                if (pos >= 0)
                {
                    int lastIdx = active.Count - 1;
                    int lastTrack = active[lastIdx];
                    active[pos] = lastTrack;
                    activePos[lastTrack] = pos;
                    active.RemoveAt(lastIdx);
                    activePos[index] = -1;
                }
                track.Emitter.Effect.Tracks--;
                tracks[index] = default;
                free.Push(index);
            }

            private static Vector3 Untether(RuntimeEmitter emitter, Vector3 world) => emitter.Settings.Trail.WorldSpace
                ? world : emitter.InverseEmitterMatrix.MultiplyPoint3x4(world);

            private static Vector3 World(RuntimeEmitter emitter, in Point point) => emitter.Settings.Trail.WorldSpace
                ? point.Position : emitter.EmitterMatrix.MultiplyPoint3x4(point.Position);

            private static float ConnectedLengthSquared(in Point a, in Point b, float maximumSquared)
            {
                if (a.Gap || b.Gap || b.BreakBefore)
                    return 0;
                float squared = (a.Position - b.Position).sqrMagnitude;
                return squared > 1e-10f && squared <= maximumSquared ? squared : 0;
            }

            public void Capture(List<RenderInstance> output, List<TrailStrip> strips, NativeList<TrailVertex> trailVertices,
                int prepared, bool skipDirectStrips = false, bool linearGpu = false)
            {
                using var marker = TrailGeometryMarker.Auto();
                int nextPrepared = 0;
                Span<RenderPoint> vertices = stackalloc RenderPoint[slotsPerTrack];
                for (int ai = 0; ai < active.Count; ai++)
                {
                    int index = active[ai];
                    var track = tracks[index];
                    if (track.Count < 2)
                        continue;
                    var emitter = track.Emitter;
                    if (skipDirectStrips && CanCaptureStrip(emitter))
                        continue;
                    if (nextPrepared < prepared && stripWork[nextPrepared].Track == index)
                    {
                        AddPreparedStrips(nextPrepared++, emitter.Settings, strips);
                        continue;
                    }
                    var settings = emitter.Settings.Trail;
                    float distance = 0;
                    float limit = settings.BreakDistance * settings.BreakDistance;
                    Point previous = default;
                    for (int i = 0; i < track.Count; i++)
                    {
                        var point = points[Locate(index, track, i)];
                        float length = i == 0 ? 0 : Mathf.Sqrt(ConnectedLengthSquared(previous, point, limit));
                        distance += length;
                        vertices[i] = new RenderPoint
                        {
                            Id = point.Id, Position = World(emitter, point), Color = point.Color,
                            Length = length, Cumulative = distance, SampleDistance = point.Distance, Size = point.Size
                        };
                        previous = point;
                    }
                    if (distance <= 1e-6f)
                        continue;

                    float scale = settings.WorldSpace ? 1 : MaxAxisScale(emitter.EmitterMatrix);
                    float halfWidth = Mathf.Max(0, settings.Width * emitter.Definition.TrailWidthMultiplier) * .5f * scale;
                    Color tint = emitter.Effect.Tint;
                    bool tile = settings.TextureMode == TrailTextureMode.Tile;
                    bool tileRibbon = tile && settings.Mode == ParticleTrailMode.Ribbon;
                    for (int i = 0; i < track.Count; i++)
                    {
                        ref var point = ref vertices[i];
                        if (point.Length == 0 && (i + 1 == track.Count || vertices[i + 1].Length == 0))
                            continue;
                        float fraction = point.Cumulative / distance;
                        Color color = emitter.Definition.ConstantTrailColor ? emitter.Definition.TrailColorMultiplier :
                            settings.ColorOverLength?.Evaluate(fraction) ?? Color.white;
                        point.Color = point.Color * tint * color;
                        float widthMul = settings.SizeAffectsWidth ? Mathf.Max(0f, point.Size) : 1f;
                        point.Width = (emitter.Definition.ConstantTrailWidth ? halfWidth :
                            Mathf.Max(0, settings.Width * (settings.WidthOverLength?.Evaluate(1 - fraction) ?? 1)) * .5f * scale) * widthMul;
                        point.U = tile ? (tileRibbon ? point.Cumulative : point.SampleDistance) / settings.TileLength : (1f - fraction);
                    }

                    var axis = settings.WorldSpace ? settings.Axis : emitter.EmitterMatrix.MultiplyVector(settings.Axis);
                    var extra = new Vector4(axis.x, axis.y, axis.z, Mathf.Max(1, settings.MiterLimit));
                    if (strips != null && CanCaptureStrip(emitter))
                    {
                        CaptureStrips(vertices.Slice(0, track.Count), emitter.Settings, extra, strips, trailVertices,
                            linearGpu && emitter.Settings.ApplyActiveColorSpace);
                        continue;
                    }
                    for (int i = 1; i < track.Count; i++)
                    {
                        ref readonly var a = ref vertices[i - 1];
                        ref readonly var b = ref vertices[i];
                        if (b.Length == 0)
                            continue;
                        Vector3 from = a.Position, to = b.Position;
                        var direction = to - from;
                        Vector3 before = i > 1 && a.Length > 0 ? from - vertices[i - 2].Position : direction;
                        Vector3 after = i + 1 < track.Count && vertices[i + 1].Length > 0 ? vertices[i + 1].Position - to : direction;
                        var sample = new RenderSample
                        {
                            Id = -b.Id, EmitterIndex = emitter.Index, Geometry = ParticleGeometry.Trail,
                            Start = new Vector4(from.x, from.y, from.z, a.Width),
                            End = new Vector4(to.x, to.y, to.z, b.Width),
                            Color = a.Color, EndColor = b.Color,
                            TangentA = new Vector4(before.x, before.y, before.z,
                                tileRibbon ? (b.Cumulative - b.Length) / settings.TileLength : a.U),
                            TangentB = new Vector4(after.x, after.y, after.z, b.U),
                            Extra = extra
                        };
                        output.Add(new RenderInstance(sample, emitter.Settings));
                    }
                }
            }

            private static void CaptureStrips(ReadOnlySpan<RenderPoint> points, ParticleEmitterSettings settings,
                Vector4 axisAndMiter, List<TrailStrip> strips, NativeList<TrailVertex> vertices, bool linearGpu)
            {
                int start = 0;
                for (int end = 1; end <= points.Length; end++)
                {
                    if (end < points.Length && points[end].Length > 0)
                        continue;
                    int count = end - start;
                    if (count >= 2)
                    {
                        int first = vertices.Length;
                        vertices.ResizeUninitialized(first + count);
                        var destination = vertices.AsArray();
                        Vector3 minimum = Vector3.positiveInfinity;
                        Vector3 maximum = Vector3.negativeInfinity;
                        for (int i = 0; i < count; i++)
                        {
                            ref readonly var point = ref points[start + i];
                            Vector3 position = point.Position;
                            var col = new Unity.Mathematics.float4(point.Color.r, point.Color.g, point.Color.b, point.Color.a);
                            if (linearGpu)
                                col = SimNoise.SrgbToLinearPreserveHdr(col);
                            destination[first + i] = new TrailVertex
                            {
                                PositionWidth = new Unity.Mathematics.float4(position.x, position.y, position.z, point.Width),
                                ColorRG = SimNoise.PackHalf2(col.x, col.y),
                                ColorBA = SimNoise.PackHalf2(col.z, col.w),
                                U = point.U
                            };
                            Vector3 extent = Vector3.one * (point.Width * axisAndMiter.w);
                            minimum = Vector3.Min(minimum, position - extent);
                            maximum = Vector3.Max(maximum, position + extent);
                        }
                        var bounds = new Bounds();
                        bounds.SetMinMax(minimum, maximum);
                        strips.Add(new TrailStrip(settings, bounds, axisAndMiter, first, count));
                    }
                    start = end;
                }
            }

            public void Gather(ref ParticleStats stats)
            {
                stats.ActiveTrails += Count;
                stats.DroppedTrailSamples += Dropped;
                for (int ai = 0; ai < active.Count; ai++)
                {
                    int index = active[ai];
                    var track = tracks[index];
                    stats.TrailPoints += track.Count;
                    float distance = track.Emitter.Settings.Trail.BreakDistance;
                    for (int i = 1; i < track.Count; i++)
                        if (ConnectedLengthSquared(points[Locate(index, track, i - 1)],
                            points[Locate(index, track, i)], distance * distance) > 0)
                            stats.TrailSegments++;
                }
            }

            public void Dispose()
            {
                DisposeStripPreparation();
                DisposeParticleMotion();
                points.Dispose();
            }
        }

        partial void TickTrails(EffectInstance only)
        {
            if (trailEmitterCount == 0)
                return;
            using var marker = TrailUpdateMarker.Auto();
            trails ??= new TrailStore(budget, particles.SlotCapacity);
            trails.Prune(only);
            bool parallelMotion = particles.TotalAlive >= ParticlePagePool.PageSize;
            bool keepFixedRibbons = !trails.HasPendingRibbonAttachments;
            bool hasParticleMotion = false;
            for (int i = 0; i < priorityOrder.Count; i++)
            {
                int slot = priorityOrder[i];
                var emitter = emitters[slot];
                var effect = emitter.Effect;
                if (effect.Paused || effect.Speed <= 0 || (only != null && effect != only))
                    continue;
                var trail = emitter.Settings.Trail;
                var mode = trail?.Mode ?? ParticleTrailMode.Off;
                if (mode == ParticleTrailMode.Particle || mode == ParticleTrailMode.Ribbon)
                {
                    if (emitter.Definition.HasTrailColorOverLifetime)
                        parallelMotion = false;
                }
            }
            for (int i = 0; i < priorityOrder.Count; i++)
            {
                int slot = priorityOrder[i];
                var emitter = emitters[slot];
                var effect = emitter.Effect;
                if (effect.Paused || effect.Speed <= 0 || (only != null && effect != only))
                    continue;
                var trail = emitter.Settings.Trail;
                var mode = trail?.Mode ?? ParticleTrailMode.Off;
                if (mode == ParticleTrailMode.Emitter)
                {
                    if (emitter.Alive > 0 || (effect.Playing && !emitter.EmissionFinished))
                        trails.SampleMotion(emitter, 0, emitter.EmitterMatrix.GetColumn(3),
                            trail.InheritParticleColor ? emitter.Settings.StartColor * emitter.AnimationTint : Color.white, 1f);
                }
                else if (emitter.Alive > 0 && (mode == ParticleTrailMode.Particle || mode == ParticleTrailMode.Ribbon))
                {
                    if (keepFixedRibbons && CanKeepRibbonBirthPoint(emitter))
                        continue;
                    if (parallelMotion)
                    {
                        if (!hasParticleMotion)
                            trails.BeginParticleMotion(particles.SlotCapacity);
                        trails.PrepareMotionStyle(emitter, mode);
                    }
                    hasParticleMotion = true;
                }
            }
            if (!hasParticleMotion)
                return;

            bool ribbonPointsMayHaveChanged = false;
            var curveSamples = curves.AsArray();
            for (int pIdx = 0; pIdx < particles.ActivePages.Length; pIdx++)
            {
                int page = particles.ActivePages[pIdx];
                if (parallelMotion)
                {
                    int uniform = particles.PageUniformEmitter[page];
                    if (uniform >= 0 && trails.MotionMode(uniform) == ParticleTrailMode.Off)
                        continue;
                }
                int baseSlot = page * ParticlePagePool.PageSize;
                int count = particles.PageCounts[page];
                for (int local = 0; local < count; local++)
                {
                    int slot = baseSlot + local;
                    var life = particles.Life[slot];
                    RuntimeEmitter emitter;
                    ParticleTrailMode mode;
                    if (parallelMotion)
                    {
                        mode = trails.MotionMode(life.EmitterSlot);
                        if (mode == ParticleTrailMode.Off)
                            continue;
                        if (mode == ParticleTrailMode.Particle)
                        {
                            trails.QueueParticleMotion(emitters[life.EmitterSlot], slot, life.Id);
                            continue;
                        }
                        int ribbonPoint = trails.RibbonPoint(slot);
                        if (ribbonPoint >= 0)
                        {
                            trails.QueueRibbonMotion(slot, life.Id, ribbonPoint);
                            continue;
                        }
                        if (ribbonPoint == -2)
                            continue;
                        emitter = emitters[life.EmitterSlot];
                    }
                    else
                    {
                        emitter = emitters[life.EmitterSlot];
                        mode = emitter.Settings.Trail?.Mode ?? ParticleTrailMode.Off;
                        if ((mode != ParticleTrailMode.Particle && mode != ParticleTrailMode.Ribbon) ||
                            emitter.Effect.Paused || emitter.Effect.Speed <= 0 || (only != null && emitter.Effect != only))
                            continue;
                        if (keepFixedRibbons && CanKeepRibbonBirthPoint(emitter))
                            continue;
                    }
                    float age01 = life.Age / life.Lifetime;
                    var curve = BurstParticleSimulator.Sample(curveSamples, emitter.Definition.CurveOffset, age01);
                    var trail = emitter.Settings.Trail;
                    Color color = SampleParticleTrailColor(emitter, in life, in curve, trail, age01);
                    float pSize = life.Size * Mathf.Max(0f, curve.Size) * emitter.SimulationScale * emitter.AnimationSize;
                    if (mode == ParticleTrailMode.Particle)
                        trails.SampleMotion(emitter, life.Id, WorldPosition(emitter, slot), color, pSize);
                    else
                    {
                        trails.SampleRibbon(emitter, slot, life, WorldPosition(emitter, slot), color, pSize);
                        ribbonPointsMayHaveChanged = true;
                    }
                }
            }
            if (parallelMotion)
                trails.SampleQueuedParticleMotion(particles, curveSamples, ribbonPointsMayHaveChanged);
        }

        private static bool HasColorOverLifetime(Gradient g)
        {
            if (g == null)
                return false;
            var ck = g.colorKeys;
            for (int i = 0; i < ck.Length; i++)
                if (ck[i].color != Color.white)
                    return true;
            var ak = g.alphaKeys;
            for (int i = 0; i < ak.Length; i++)
                if (!Mathf.Approximately(ak[i].alpha, 1f))
                    return true;
            return false;
        }

        private static Color SampleParticleTrailColor(RuntimeEmitter emitter, in ParticleLife life, in CurveSample curve, ParticleTrailSettings trail, float age01)
        {
            Color color = Color.white;
            if (trail.InheritParticleColor)
            {
                Color mul = new Color(
                    Mathf.HalfToFloat((ushort)(life.ColorRG & 0xFFFFu)), Mathf.HalfToFloat((ushort)(life.ColorRG >> 16)),
                    Mathf.HalfToFloat((ushort)(life.ColorBA & 0xFFFFu)), Mathf.HalfToFloat((ushort)(life.ColorBA >> 16)));
                Color start = emitter.Settings.UseRandomStartColor ? Color.white : emitter.Settings.StartColor;
                color = (Color)(Vector4)curve.Color * mul * start * emitter.AnimationTint;
            }
            if (trail.ColorOverLifetime != null)
                color *= trail.ColorOverLifetime.Evaluate(age01);
            return color;
        }

        // A live Ribbon point's retention clock starts when its source dies.
        private static bool CanKeepRibbonBirthPoint(RuntimeEmitter emitter) =>
            emitter.Definition.FixedWorldRibbon && emitter.AnimationParameters is null;

        partial void OnParticleBirth(RuntimeEmitter emitter, int slot)
        {
            var trail = emitter.Settings.Trail;
            var mode = trail?.Mode ?? ParticleTrailMode.Off;
            if (mode != ParticleTrailMode.Particle && mode != ParticleTrailMode.Ribbon)
                return;
            trails ??= new TrailStore(budget, particles.SlotCapacity);
            var life = particles.Life[slot];
            var curve = curves.AsArray()[emitter.Definition.CurveOffset];
            Color color = SampleParticleTrailColor(emitter, in life, in curve, trail, 0f);
            float pSize = life.Size * Mathf.Max(0f, curve.Size) * emitter.SimulationScale * emitter.AnimationSize;
            Vector3 position = WorldPosition(emitter, slot);
            if (mode == ParticleTrailMode.Particle)
                trails.SampleMotion(emitter, life.Id, position, color, pSize);
            else
                trails.SampleRibbon(emitter, slot, life, position, color, pSize);
        }

        partial void OnParticleDeath(RuntimeEmitter emitter, int slot) => trails?.Death(emitter, slot, particles.Life[slot].Id);
        partial void OnParticleSlotMoved(int fromSlot, int toSlot) => trails?.OnSlotMoved(fromSlot, toSlot);
        partial void ClearTrails(EffectInstance effect) => trails?.Clear(effect);
        partial void GatherTrailStats(ref ParticleStats stats) => trails?.Gather(ref stats);
        partial void DisposeTrails() => trails?.Dispose();
    }
}
