using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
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
        private readonly struct StripPreparation
        {
            private static readonly ProfilerMarker WaitMarker = new ProfilerMarker("BrgParticle Wait for Trail Strips");
            public readonly int Count;
            private readonly JobHandle handle;

            public StripPreparation(JobHandle handle, int count)
            {
                this.handle = handle;
                Count = count;
            }

            public void Complete()
            {
                if (Count == 0)
                    return;
                using var marker = WaitMarker.Auto();
                handle.Complete();
            }
        }

        private readonly struct DirectStripPreparation
        {
            public readonly JobHandle Handle;
            public readonly int GroupCount;
            public readonly bool FallbackNeeded;
            public readonly bool HasUnpreparedFallback;
            public bool Active => GroupCount > 0;

            public DirectStripPreparation(JobHandle handle, int groupCount, bool fallbackNeeded, bool hasUnpreparedFallback)
            {
                Handle = handle;
                GroupCount = groupCount;
                FallbackNeeded = fallbackNeeded;
                HasUnpreparedFallback = hasUnpreparedFallback;
            }
        }

        private sealed partial class TrailStore
        {
            private const int MinimumParallelTrailPoints = 512;
            private const int StripHeaderVec4 = 4;
            private const int LengthTableStride = ParticleBudget.MaximumPointsPerTrajectory + 1;
            private static readonly ProfilerMarker StripJobMarker = new ProfilerMarker("BrgParticle Prepare Trail Strips");
            private static readonly ProfilerMarker StripWaitMarker = new ProfilerMarker("BrgParticle Wait for Trail Strips");

            private NativeList<StripWork> stripWork;
            private NativeArray<StripStyle> stripStyles;
            private NativeList<StripRun> stripRuns;
            private NativeList<int> stripRunCounts;
            private int[] emitterStyleStamp;
            private int[] emitterGroupMap;
            private int styleFrameStamp;

            // Persistent native buffers for zero-copy Direct-to-GPU-Ring Trail Strip upload
            private readonly Dictionary<BrgRegistry.DrawKey, int> directGroupLookup = new Dictionary<BrgRegistry.DrawKey, int>(16);
            private readonly List<DirectGroupBucket> directGroupBuckets = new List<DirectGroupBucket>(16);
            private NativeList<DirectStripTarget> directTargets;
            private NativeList<int> directGroupWrittenRuns;
            private NativeList<int> directGroupOverflow;
            private NativeList<float3> directGroupMin;
            private NativeList<float3> directGroupMax;
            private NativeList<int> directLengthCounts;
            private NativeList<int> directLengthOffsets;
            private NativeArray<CurveSample> lastDirectCurves;

            private struct DirectGroupBucket
            {
                public BrgRegistry.DrawKey Key;
                public int TrackCount;
                public int PointCount;
                public int LockedIndex;
            }

            private struct StripWork
            {
                public int Track, Start, Count, Emitter, GroupIndex, FirstVertex, FirstRun;
            }

            [Flags]
            private enum StripStyleFlags : byte
            {
                None = 0,
                WorldSpace = 1 << 0,
                Tile = 1 << 1,
                ConstantWidth = 1 << 2,
                ConstantColor = 1 << 3,
                SizeAffectsWidth = 1 << 4,
                LinearColorSpace = 1 << 5
            }

            private struct StripStyle
            {
                public float4x4 Matrix;
                public float4 Tint, Color, AxisAndMiter;
                public float Width, BaseHalfWidth, BreakSquared, InvTileLength;
                public int Curves;
                public StripStyleFlags Flags;
            }

            private struct StripRun
            {
                public int First, Count, GroupIndex;
                public float4 AxisAndMiter;
                public float3 Minimum, Maximum;
            }

            private static bool CanCaptureStrip(RuntimeEmitter emitter)
            {
                var settings = emitter.Settings;
                var trail = settings.Trail;
                // All blend modes except per-segment sorted modes support RawBuffer indexed strips!
                return settings.Blend != ParticleBlend.SceneSortedAlpha &&
                    settings.Blend != ParticleBlend.DepthBuckets &&
                    (trail.Mode != ParticleTrailMode.Ribbon || trail.TextureMode != TrailTextureMode.Tile);
            }

            private void EnsureStripBuffers()
            {
                if (!stripWork.IsCreated)
                {
                    stripWork = new NativeList<StripWork>(Allocator.Persistent);
                    stripStyles = new NativeArray<StripStyle>(emitterCapacity, Allocator.Persistent);
                    stripRuns = new NativeList<StripRun>(Allocator.Persistent);
                    stripRunCounts = new NativeList<int>(Allocator.Persistent);
                    emitterStyleStamp = new int[emitterCapacity];
                    emitterGroupMap = new int[emitterCapacity];
                    directTargets = new NativeList<DirectStripTarget>(16, Allocator.Persistent);
                    directGroupWrittenRuns = new NativeList<int>(16, Allocator.Persistent);
                    directGroupOverflow = new NativeList<int>(16, Allocator.Persistent);
                    directGroupMin = new NativeList<float3>(16, Allocator.Persistent);
                    directGroupMax = new NativeList<float3>(16, Allocator.Persistent);
                    directLengthCounts = new NativeList<int>(16 * LengthTableStride, Allocator.Persistent);
                    directLengthOffsets = new NativeList<int>(16 * LengthTableStride, Allocator.Persistent);
                }
            }

            private void FillStripStyle(RuntimeEmitter emitter, bool linearGpu)
            {
                var settings = emitter.Settings.Trail;
                var matrix = emitter.EmitterMatrix;
                float scale = settings.WorldSpace ? 1f : MaxAxisScale(matrix);
                var axis = settings.WorldSpace ? settings.Axis : matrix.MultiplyVector(settings.Axis);
                StripStyleFlags flags = StripStyleFlags.None;
                if (settings.WorldSpace) flags |= StripStyleFlags.WorldSpace;
                if (settings.TextureMode == TrailTextureMode.Tile) flags |= StripStyleFlags.Tile;
                if (emitter.Definition.ConstantTrailWidth) flags |= StripStyleFlags.ConstantWidth;
                if (emitter.Definition.ConstantTrailColor) flags |= StripStyleFlags.ConstantColor;
                if (settings.SizeAffectsWidth) flags |= StripStyleFlags.SizeAffectsWidth;
                if (linearGpu && emitter.Settings.ApplyActiveColorSpace) flags |= StripStyleFlags.LinearColorSpace;
                stripStyles[emitter.Slot] = new StripStyle
                {
                    Matrix = matrix,
                    Tint = ColorVector(emitter.Effect.Tint),
                    Color = ColorVector(emitter.Definition.TrailColorMultiplier),
                    AxisAndMiter = new float4(axis.x, axis.y, axis.z, math.max(1f, settings.MiterLimit)),
                    Width = Mathf.Max(0f, settings.Width * emitter.Definition.TrailWidthMultiplier) * 0.5f * scale,
                    BaseHalfWidth = Mathf.Max(0f, settings.Width) * 0.5f * scale,
                    BreakSquared = settings.BreakDistance * settings.BreakDistance,
                    InvTileLength = 1f / math.max(1e-6f, settings.TileLength),
                    Curves = emitter.Definition.CurveOffset,
                    Flags = flags
                };
            }

            // Direct-to-GPU-Ring parallel Burst TrailStrip path (ZERO intermediate vertex list, ZERO MemCpy, ZERO main-thread strip loops!).
            public unsafe DirectStripPreparation PrepareDirectStrips(BrgRegistry renderer, NativeArray<CurveSample> curves, bool linearGpu = false)
            {
                if (active.Count == 0)
                    return default;

                using var marker = StripJobMarker.Auto();
                EnsureStripBuffers();
                stripWork.Clear();
                directGroupLookup.Clear();
                directGroupBuckets.Clear();
                directTargets.Clear();
                styleFrameStamp++;
                if (styleFrameStamp == 0)
                {
                    Array.Clear(emitterStyleStamp, 0, emitterStyleStamp.Length);
                    styleFrameStamp = 1;
                }

                bool hasUnpreparedFallback = false;
                int runCapacity = 0;

                for (int ai = 0; ai < active.Count; ai++)
                {
                    int index = active[ai];
                    ref readonly var track = ref tracks[index];
                    if (track.Count < 2)
                        continue;

                    var emitter = track.Emitter;
                    int slot = emitter.Slot;
                    int groupIdx;
                    if (emitterStyleStamp[slot] != styleFrameStamp)
                    {
                        emitterStyleStamp[slot] = styleFrameStamp;
                        if (!CanCaptureStrip(emitter))
                        {
                            emitterGroupMap[slot] = -1;
                            hasUnpreparedFallback = true;
                            continue;
                        }
                        if (!emitter.HasTrailDrawKey)
                        {
                            emitter.TrailDrawKey = new BrgRegistry.DrawKey(emitter.Settings, ParticleGeometry.Trail);
                            emitter.HasTrailDrawKey = true;
                        }
                        var key = emitter.TrailDrawKey;
                        if (!directGroupLookup.TryGetValue(key, out groupIdx))
                        {
                            groupIdx = directGroupBuckets.Count;
                            directGroupLookup.Add(key, groupIdx);
                            directGroupBuckets.Add(new DirectGroupBucket { Key = key, LockedIndex = -1 });
                        }
                        emitterGroupMap[slot] = groupIdx;
                        FillStripStyle(emitter, linearGpu);
                    }
                    else
                    {
                        groupIdx = emitterGroupMap[slot];
                        if (groupIdx < 0)
                        {
                            hasUnpreparedFallback = true;
                            continue;
                        }
                    }

                    var bucket = directGroupBuckets[groupIdx];
                    int firstVertex = bucket.PointCount;
                    bucket.TrackCount++;
                    bucket.PointCount += track.Count;
                    directGroupBuckets[groupIdx] = bucket;

                    stripWork.Add(new StripWork
                    {
                        Track = index,
                        Start = track.First,
                        Count = track.Count,
                        Emitter = slot,
                        GroupIndex = groupIdx,
                        FirstVertex = firstVertex,
                        FirstRun = runCapacity
                    });
                    runCapacity += track.Count / 2;
                }

                int groupCount = directGroupBuckets.Count;
                if (groupCount == 0 || stripWork.Length == 0)
                    return new DirectStripPreparation(default, 0, false, hasUnpreparedFallback);

                int lockedCount = 0;
                for (int g = 0; g < groupCount; g++)
                {
                    var bucket = directGroupBuckets[g];
                    if (renderer.TryBeginDirectStripUpload(in bucket.Key, bucket.TrackCount, bucket.PointCount, g, out var target))
                    {
                        bucket.LockedIndex = target.GroupIndex;
                        directGroupBuckets[g] = bucket;
                        directTargets.Add(target);
                        lockedCount++;
                    }
                    else
                    {
                        directTargets.Add(default);
                    }
                }

                if (lockedCount == 0)
                    return new DirectStripPreparation(default, 0, false, hasUnpreparedFallback);

                lastDirectCurves = curves;
                stripRuns.ResizeUninitialized(runCapacity);
                stripRunCounts.ResizeUninitialized(stripWork.Length);
                directGroupWrittenRuns.ResizeUninitialized(groupCount);
                directGroupOverflow.ResizeUninitialized(groupCount);
                directGroupMin.ResizeUninitialized(groupCount);
                directGroupMax.ResizeUninitialized(groupCount);
                directLengthCounts.ResizeUninitialized(groupCount * LengthTableStride);
                directLengthOffsets.ResizeUninitialized(groupCount * LengthTableStride);

                var buildHandle = new BuildDirectStripsJob
                {
                    Work = stripWork.AsArray(),
                    Styles = stripStyles,
                    Curves = curves,
                    Points = points,
                    Targets = directTargets.AsArray(),
                    RingLength = slotsPerTrack,
                    OnlyGroup = -1,
                    Runs = stripRuns.AsArray(),
                    RunCounts = stripRunCounts.AsArray()
                }.Schedule(stripWork.Length, 32);

                var finalizeHandle = new FinalizeDirectStripsJob
                {
                    Work = stripWork.AsArray(),
                    Runs = stripRuns.AsArray(),
                    RunCounts = stripRunCounts.AsArray(),
                    Targets = directTargets.AsArray(),
                    GroupCount = groupCount,
                    OnlyGroup = -1,
                    GroupWrittenRuns = directGroupWrittenRuns.AsArray(),
                    GroupOverflow = directGroupOverflow.AsArray(),
                    GroupMin = directGroupMin.AsArray(),
                    GroupMax = directGroupMax.AsArray(),
                    LengthCountsFlat = directLengthCounts.AsArray(),
                    LengthOffsetsFlat = directLengthOffsets.AsArray()
                }.Schedule(buildHandle);

                JobHandle.ScheduleBatchedJobs();
                return new DirectStripPreparation(finalizeHandle, groupCount, false, hasUnpreparedFallback);
            }

            public void CompleteDirectStrips(BrgRegistry renderer, in DirectStripPreparation prep)
            {
                using (StripWaitMarker.Auto())
                    prep.Handle.Complete();

                // Rare overflow recovery: if tracks split into more runs than initial PageCapacity, grow once cleanly.
                for (int g = 0; g < prep.GroupCount; g++)
                {
                    int needed = directGroupOverflow[g];
                    if (needed <= 0)
                        continue;
                    var bucket = directGroupBuckets[g];
                    if (bucket.LockedIndex < 0)
                        continue;
                    if (renderer.RebeginDirectStripGroup(bucket.LockedIndex, needed, bucket.PointCount, out var newTarget))
                    {
                        directTargets[g] = newTarget;
                        var buildHandle = new BuildDirectStripsJob
                        {
                            Work = stripWork.AsArray(),
                            Styles = stripStyles,
                            Curves = lastDirectCurves,
                            Points = points,
                            Targets = directTargets.AsArray(),
                            RingLength = slotsPerTrack,
                            OnlyGroup = g,
                            Runs = stripRuns.AsArray(),
                            RunCounts = stripRunCounts.AsArray()
                        }.Schedule(stripWork.Length, 32);

                        new FinalizeDirectStripsJob
                        {
                            Work = stripWork.AsArray(),
                            Runs = stripRuns.AsArray(),
                            RunCounts = stripRunCounts.AsArray(),
                            Targets = directTargets.AsArray(),
                            GroupCount = prep.GroupCount,
                            OnlyGroup = g,
                            GroupWrittenRuns = directGroupWrittenRuns.AsArray(),
                            GroupOverflow = directGroupOverflow.AsArray(),
                            GroupMin = directGroupMin.AsArray(),
                            GroupMax = directGroupMax.AsArray(),
                            LengthCountsFlat = directLengthCounts.AsArray(),
                            LengthOffsetsFlat = directLengthOffsets.AsArray()
                        }.Schedule(buildHandle).Complete();
                    }
                }

                renderer.EndDirectStripUploads(
                    directGroupWrittenRuns.AsArray(),
                    directGroupMin.AsArray(),
                    directGroupMax.AsArray(),
                    directLengthCounts.AsArray());
            }

            // CPU/Snapshot capture path (used by ParticleWorld.Capture for unit tests & Baker).
            public StripPreparation PrepareStrips(NativeList<TrailVertex> vertices, NativeArray<CurveSample> curves, bool linearGpu = false)
            {
                if (active.Count * slotsPerTrack < MinimumParallelTrailPoints)
                    return default;
                using var marker = StripJobMarker.Auto();
                EnsureStripBuffers();
                stripWork.Clear();
                styleFrameStamp++;
                if (styleFrameStamp == 0)
                {
                    Array.Clear(emitterStyleStamp, 0, emitterStyleStamp.Length);
                    styleFrameStamp = 1;
                }

                int firstVertex = vertices.Length;
                int vertexCount = firstVertex;
                int runCapacity = 0;
                for (int ai = 0; ai < active.Count; ai++)
                {
                    int index = active[ai];
                    ref readonly var track = ref tracks[index];
                    var emitter = track.Emitter;
                    if (track.Count < 2 || !CanCaptureStrip(emitter))
                        continue;
                    int slot = emitter.Slot;
                    if (emitterStyleStamp[slot] != styleFrameStamp)
                    {
                        emitterStyleStamp[slot] = styleFrameStamp;
                        FillStripStyle(emitter, linearGpu);
                    }
                    stripWork.Add(new StripWork
                    {
                        Track = index, Start = track.First, Count = track.Count, Emitter = slot, GroupIndex = 0,
                        FirstVertex = vertexCount, FirstRun = runCapacity
                    });
                    vertexCount += track.Count;
                    runCapacity += track.Count / 2;
                }
                if (vertexCount - firstVertex < MinimumParallelTrailPoints)
                    return default;

                vertices.ResizeUninitialized(vertexCount);
                stripRuns.ResizeUninitialized(runCapacity);
                stripRunCounts.ResizeUninitialized(stripWork.Length);
                var handle = new BuildStripsJob
                {
                    Work = stripWork.AsArray(), Styles = stripStyles, Curves = curves, Points = points, RingLength = slotsPerTrack,
                    Vertices = vertices.AsArray(), Runs = stripRuns.AsArray(), RunCounts = stripRunCounts.AsArray()
                }.Schedule(stripWork.Length, 32);
                JobHandle.ScheduleBatchedJobs();
                return new StripPreparation(handle, stripWork.Length);
            }

            private void AddPreparedStrips(int index, ParticleEmitterSettings settings, List<TrailStrip> output)
            {
                var item = stripWork[index];
                int count = stripRunCounts[index];
                var axisAndMiter = stripStyles[item.Emitter].AxisAndMiter;
                for (int i = 0; i < count; i++)
                {
                    var run = stripRuns[item.FirstRun + i];
                    var bounds = new Bounds();
                    bounds.SetMinMax(run.Minimum, run.Maximum);
                    output.Add(new TrailStrip(settings, bounds, axisAndMiter, run.First, run.Count));
                }
            }

            // Shared Burst write-only vertex builder (100% WC-safe: ZERO reads from dstVerts!).
            private static unsafe int BuildTrackVertices(in StripWork work, in StripStyle style,
                NativeArray<CurveSample> curves, NativeArray<Point> points, int ringLength,
                TrailVertex* dstVerts, NativeArray<StripRun> runs)
            {
                int source = work.Track * ringLength;
                bool worldSpace = (style.Flags & StripStyleFlags.WorldSpace) != 0;
                bool tile = (style.Flags & StripStyleFlags.Tile) != 0;
                bool constWidth = (style.Flags & StripStyleFlags.ConstantWidth) != 0;
                bool constColor = (style.Flags & StripStyleFlags.ConstantColor) != 0;
                bool sizeAffectsWidth = (style.Flags & StripStyleFlags.SizeAffectsWidth) != 0;
                bool linearColor = (style.Flags & StripStyleFlags.LinearColorSpace) != 0;

                // Single-pass fast path when U is tiled and width/color are constant.
                if (tile && constWidth && constColor)
                {
                    int cursor = work.Start;
                    int runCount = 0;
                    int start = 0;
                    float3 minimum = new float3(float.PositiveInfinity);
                    float3 maximum = new float3(float.NegativeInfinity);
                    float4 colorMul = style.Tint * style.Color;
                    Point previous = default;
                    for (int i = 0; i < work.Count; i++)
                    {
                        var point = points[source + cursor];
                        if (++cursor == ringLength)
                            cursor = 0;
                        if (i != 0)
                        {
                            float lenSq = ConnectedLengthSquared(previous, point, style.BreakSquared);
                            if (lenSq <= 0f)
                            {
                                if (i - start >= 2)
                                {
                                    runs[work.FirstRun + runCount++] = new StripRun
                                    {
                                        First = work.FirstVertex + start, Count = i - start, GroupIndex = work.GroupIndex,
                                        AxisAndMiter = style.AxisAndMiter, Minimum = minimum, Maximum = maximum
                                    };
                                }
                                start = i;
                                minimum = new float3(float.PositiveInfinity);
                                maximum = new float3(float.NegativeInfinity);
                            }
                        }
                        previous = point;
                        float3 position = worldSpace ? (float3)point.Position : math.transform(style.Matrix, point.Position);
                        float width = style.Width * (sizeAffectsWidth ? math.max(0f, point.Size) : 1f);
                        float extent = width * style.AxisAndMiter.w;
                        float4 finalColor = ColorVector(point.Color) * colorMul;
                        if (linearColor)
                            finalColor = SimNoise.SrgbToLinearPreserveHdr(finalColor);
                        dstVerts[work.FirstVertex + i] = new TrailVertex
                        {
                            PositionWidth = new float4(position, width),
                            ColorRG = SimNoise.PackHalf2(finalColor.x, finalColor.y),
                            ColorBA = SimNoise.PackHalf2(finalColor.z, finalColor.w),
                            U = point.Distance * style.InvTileLength
                        };
                        minimum = math.min(minimum, position - extent);
                        maximum = math.max(maximum, position + extent);
                    }
                    if (work.Count - start >= 2)
                    {
                        runs[work.FirstRun + runCount++] = new StripRun
                        {
                            First = work.FirstVertex + start, Count = work.Count - start, GroupIndex = work.GroupIndex,
                            AxisAndMiter = style.AxisAndMiter, Minimum = minimum, Maximum = maximum
                        };
                    }
                    return runCount;
                }

                // 2-pass stackalloc path (L1 cache only, strictly write-only to dstVerts — handles stretched U and curved width/color!).
                float* cumDist = stackalloc float[ParticleBudget.MaximumPointsPerTrajectory];
                byte* connected = stackalloc byte[ParticleBudget.MaximumPointsPerTrajectory];

                int c1 = work.Start;
                float totalDist = 0f;
                Point prev = default;
                for (int i = 0; i < work.Count; i++)
                {
                    var pt = points[source + c1];
                    if (++c1 == ringLength)
                        c1 = 0;
                    if (i == 0)
                    {
                        connected[0] = 0;
                        cumDist[0] = 0f;
                    }
                    else
                    {
                        float lenSq = ConnectedLengthSquared(prev, pt, style.BreakSquared);
                        if (lenSq > 0f)
                        {
                            totalDist += math.sqrt(lenSq);
                            connected[i] = 1;
                        }
                        else
                        {
                            connected[i] = 0;
                        }
                        cumDist[i] = totalDist;
                    }
                    prev = pt;
                }

                if (totalDist <= 1e-6f)
                    return 0;

                float invDist = 1f / totalDist;
                float4 constColorMul = style.Tint * style.Color;
                int c2 = work.Start;
                int runsOut = 0;
                int runStart = 0;
                float3 minB = new float3(float.PositiveInfinity);
                float3 maxB = new float3(float.NegativeInfinity);

                for (int i = 0; i < work.Count; i++)
                {
                    var pt = points[source + c2];
                    if (++c2 == ringLength)
                        c2 = 0;
                    if (i != 0 && connected[i] == 0)
                    {
                        if (i - runStart >= 2)
                        {
                            runs[work.FirstRun + runsOut++] = new StripRun
                            {
                                First = work.FirstVertex + runStart, Count = i - runStart, GroupIndex = work.GroupIndex,
                                AxisAndMiter = style.AxisAndMiter, Minimum = minB, Maximum = maxB
                            };
                        }
                        runStart = i;
                        minB = new float3(float.PositiveInfinity);
                        maxB = new float3(float.NegativeInfinity);
                    }

                    float fraction = cumDist[i] * invDist;
                    float width;
                    float4 finalColor;
                    if (constWidth && constColor)
                    {
                        width = style.Width * (sizeAffectsWidth ? math.max(0f, pt.Size) : 1f);
                        finalColor = ColorVector(pt.Color) * constColorMul;
                    }
                    else
                    {
                        BurstParticleSimulator.SampleTrail(curves, style.Curves, fraction, out float curveW, out float4 curveC);
                        width = (constWidth ? style.Width : math.max(0f, style.BaseHalfWidth * curveW)) * (sizeAffectsWidth ? math.max(0f, pt.Size) : 1f);
                        finalColor = ColorVector(pt.Color) * style.Tint * (constColor ? style.Color : curveC);
                    }
                    if (linearColor)
                        finalColor = SimNoise.SrgbToLinearPreserveHdr(finalColor);

                    float3 position = worldSpace ? (float3)pt.Position : math.transform(style.Matrix, pt.Position);
                    dstVerts[work.FirstVertex + i] = new TrailVertex
                    {
                        PositionWidth = new float4(position, width),
                        ColorRG = SimNoise.PackHalf2(finalColor.x, finalColor.y),
                        ColorBA = SimNoise.PackHalf2(finalColor.z, finalColor.w),
                        U = tile ? pt.Distance * style.InvTileLength : (1f - fraction)
                    };
                    float ext = width * style.AxisAndMiter.w;
                    minB = math.min(minB, position - ext);
                    maxB = math.max(maxB, position + ext);
                }

                if (work.Count - runStart >= 2)
                {
                    runs[work.FirstRun + runsOut++] = new StripRun
                    {
                        First = work.FirstVertex + runStart, Count = work.Count - runStart, GroupIndex = work.GroupIndex,
                        AxisAndMiter = style.AxisAndMiter, Minimum = minB, Maximum = maxB
                    };
                }
                return runsOut;
            }

            [BurstCompile(FloatMode = FloatMode.Fast)]
            private unsafe struct BuildDirectStripsJob : IJobParallelFor
            {
                [ReadOnly] public NativeArray<StripWork> Work;
                [ReadOnly] public NativeArray<StripStyle> Styles;
                [ReadOnly] public NativeArray<CurveSample> Curves;
                [ReadOnly] public NativeArray<Point> Points;
                [ReadOnly] public NativeArray<DirectStripTarget> Targets;
                public int RingLength;
                public int OnlyGroup;
                [NativeDisableParallelForRestriction] public NativeArray<StripRun> Runs;
                [WriteOnly] public NativeArray<int> RunCounts;

                public void Execute(int index)
                {
                    var work = Work[index];
                    if (OnlyGroup >= 0 && work.GroupIndex != OnlyGroup)
                        return;
                    var target = Targets[work.GroupIndex];
                    if (target.VertexPtr == null)
                    {
                        RunCounts[index] = 0;
                        return;
                    }
                    var style = Styles[work.Emitter];
                    RunCounts[index] = BuildTrackVertices(in work, in style, Curves, Points, RingLength, target.VertexPtr, Runs);
                }
            }

            [BurstCompile(FloatMode = FloatMode.Fast)]
            private unsafe struct FinalizeDirectStripsJob : IJob
            {
                [ReadOnly] public NativeArray<StripWork> Work;
                [ReadOnly] public NativeArray<StripRun> Runs;
                [ReadOnly] public NativeArray<int> RunCounts;
                [ReadOnly] public NativeArray<DirectStripTarget> Targets;
                public int GroupCount;
                public int OnlyGroup;
                public NativeArray<int> GroupWrittenRuns;
                public NativeArray<int> GroupOverflow;
                public NativeArray<float3> GroupMin;
                public NativeArray<float3> GroupMax;
                public NativeArray<int> LengthCountsFlat;
                public NativeArray<int> LengthOffsetsFlat;

                public void Execute()
                {
                    int gStart = OnlyGroup >= 0 ? OnlyGroup : 0;
                    int gEnd = OnlyGroup >= 0 ? OnlyGroup + 1 : GroupCount;

                    for (int g = gStart; g < gEnd; g++)
                    {
                        GroupWrittenRuns[g] = 0;
                        GroupOverflow[g] = 0;
                        GroupMin[g] = new float3(float.PositiveInfinity);
                        GroupMax[g] = new float3(float.NegativeInfinity);
                        int baseLen = g * LengthTableStride;
                        for (int l = 0; l < LengthTableStride; l++)
                            LengthCountsFlat[baseLen + l] = 0;
                    }

                    // Pass 1: count runs per group and bucket length.
                    for (int w = 0; w < Work.Length; w++)
                    {
                        var work = Work[w];
                        if (OnlyGroup >= 0 && work.GroupIndex != OnlyGroup)
                            continue;
                        int cnt = RunCounts[w];
                        if (cnt <= 0)
                            continue;
                        int g = work.GroupIndex;
                        int baseLen = g * LengthTableStride;
                        for (int r = 0; r < cnt; r++)
                        {
                            int len = Runs[work.FirstRun + r].Count;
                            GroupWrittenRuns[g]++;
                            LengthCountsFlat[baseLen + len]++;
                        }
                    }

                    // Compute prefix offsets & detect rare PageCapacity overflow.
                    for (int g = gStart; g < gEnd; g++)
                    {
                        int total = GroupWrittenRuns[g];
                        if (total == 0)
                        {
                            GroupMin[g] = float3.zero;
                            GroupMax[g] = float3.zero;
                            continue;
                        }
                        if (total > Targets[g].PageCapacity)
                        {
                            GroupOverflow[g] = total;
                            continue;
                        }
                        int baseLen = g * LengthTableStride;
                        int offset = 0;
                        for (int l = 2; l < LengthTableStride; l++)
                        {
                            LengthOffsetsFlat[baseLen + l] = offset;
                            offset += LengthCountsFlat[baseLen + l];
                        }
                    }

                    // Pass 2: write bucket-sorted strip headers + culling spheres directly into GPU ring buffer (write-only!).
                    for (int w = 0; w < Work.Length; w++)
                    {
                        var work = Work[w];
                        if (OnlyGroup >= 0 && work.GroupIndex != OnlyGroup)
                            continue;
                        int cnt = RunCounts[w];
                        if (cnt <= 0)
                            continue;
                        int g = work.GroupIndex;
                        if (GroupOverflow[g] > 0)
                            continue;
                        var target = Targets[g];
                        int baseLen = g * LengthTableStride;
                        int cap = target.PageCapacity;
                        uint4* hdr = target.HeaderPtr;
                        float4* spheres = target.SpheresPtr;
                        float3 minB = GroupMin[g];
                        float3 maxB = GroupMax[g];

                        for (int r = 0; r < cnt; r++)
                        {
                            var run = Runs[work.FirstRun + r];
                            int dstIdx = LengthOffsetsFlat[baseLen + run.Count]++;
                            hdr[StripHeaderVec4 + dstIdx] = new uint4(target.PointDataBytes, (uint)run.First, (uint)run.Count, 0u);
                            hdr[StripHeaderVec4 + cap + dstIdx] = math.asuint(run.AxisAndMiter);
                            float3 center = (run.Minimum + run.Maximum) * 0.5f;
                            float3 halfExt = (run.Maximum - run.Minimum) * 0.5f;
                            spheres[dstIdx] = new float4(center, math.length(halfExt));
                            minB = math.min(minB, run.Minimum);
                            maxB = math.max(maxB, run.Maximum);
                        }
                        GroupMin[g] = minB;
                        GroupMax[g] = maxB;
                    }
                }
            }

            [BurstCompile(FloatMode = FloatMode.Fast)]
            private unsafe struct BuildStripsJob : IJobParallelFor
            {
                [ReadOnly] public NativeArray<StripWork> Work;
                [ReadOnly] public NativeArray<StripStyle> Styles;
                [ReadOnly] public NativeArray<CurveSample> Curves;
                [ReadOnly] public NativeArray<Point> Points;
                public int RingLength;
                [NativeDisableParallelForRestriction] public NativeArray<TrailVertex> Vertices;
                [NativeDisableParallelForRestriction] public NativeArray<StripRun> Runs;
                [WriteOnly] public NativeArray<int> RunCounts;

                public void Execute(int index)
                {
                    var work = Work[index];
                    var style = Styles[work.Emitter];
                    var dstVerts = (TrailVertex*)NativeArrayUnsafeUtility.GetUnsafePtr(Vertices);
                    RunCounts[index] = BuildTrackVertices(in work, in style, Curves, Points, RingLength, dstVerts, Runs);
                }
            }

            private void DisposeStripPreparation()
            {
                if (!stripWork.IsCreated)
                    return;
                stripRunCounts.Dispose();
                stripRuns.Dispose();
                stripStyles.Dispose();
                stripWork.Dispose();
                directTargets.Dispose();
                directGroupWrittenRuns.Dispose();
                directGroupOverflow.Dispose();
                directGroupMin.Dispose();
                directGroupMax.Dispose();
                directLengthCounts.Dispose();
                directLengthOffsets.Dispose();
            }
        }
    }
}
