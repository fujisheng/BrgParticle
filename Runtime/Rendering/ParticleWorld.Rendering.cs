using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Rendering;

using BrgParticle.Runtime.Simulation;
using BrgParticle.Runtime.Rendering;

namespace BrgParticle
{
    public sealed partial class ParticleWorld
    {
        private BrgRegistry renderer;
        private readonly List<RenderInstance> renderItems = new List<RenderInstance>();
        private readonly List<TrailStrip> renderStrips = new List<TrailStrip>();
        private NativeList<TrailVertex> trailVertices;

        // Reusable native buffers for ALL-materials / ALL-geometries parallel Burst direct-to-GPU packing!
        private NativeArray<PackEmitterStyle> packStyles;
        private NativeList<DirectPageTarget> packTargets;
        private NativeList<PagePackTask> packTasks;
        private NativeList<float3> pageMinBounds, pageMaxBounds;
        private NativeList<float3> groupMinBounds, groupMaxBounds;
        private NativeList<int> groupCounts;
        private static readonly ProfilerMarker DirectPackMarker = new ProfilerMarker("BrgParticle Prepare Billboards");

        [Flags]
        private enum PackFlags : uint
        {
            None = 0,
            AngularVelocity = 1 << 0,
            Use3DSize = 1 << 1,
            UseColorBySpeed = 1 << 2,
            UseSizeBySpeed = 1 << 3,
            UseCustom1 = 1 << 4,
            UseCustom2 = 1 << 5,
            HasFlipbook = 1 << 6,
            FlipbookFpsMode = 1 << 7,
            FlipbookSingleRow = 1 << 8,
            HasStretchLength = 1 << 9,
            Use3DSizeOverLifetime = 1 << 10,
            WorldSpaceIdentity = 1 << 11,
            ConstantCurves = 1 << 12,
            SimpleBillboard = 1 << 13,
            UsePositionDeltaVelocity = 1 << 14,
            UseRandomSize = 1 << 15,
            UseRandomColor = 1 << 16,
            UseRandomRotation = 1 << 17,
            HasFlip = 1 << 18,
            FlipbookRandomRow = 1 << 19,
            FlipbookUseFrameCurve = 1 << 20,
            FlipbookStaticRandomFrame = 1 << 21,
            ApplyActiveColorSpace = 1 << 22,
            NeedsPackExtended = 1 << 23
        }

        private struct PackEmitterStyle
        {
            public float4x4 SimMatrix;
            public quaternion SimRotation;
            public float4 Tint;
            public float4 ConstantColor;
            public float3 WorldAxis;
            public float3 Scale3;
            public float Scale, SizeMultiplier, ConstantSize, ConstantAngle, Extent, StretchLengthScale;
            public float TilesTotal, FlipbookCycles, StartFrameMin, StartFrameMax, FlipbookFps;
            public int TilesX, TilesY, FlipbookRow;
            public float2 ColorSpeedRange, SizeSpeedRange;
            public int Curves, ExtendedCurves;
            public ParticleGeometry Geometry;
            public ParticleRenderAlignment RenderAlignment;
            public PackFlags Flags;
        }

        private struct PagePackTask
        {
            public int PoolPage;
            public int Count;
            public int TargetIndex;
            public int DestOffset;
        }

        partial void PublishRendering()
        {
            if (GraphicsSettings.currentRenderPipeline == null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                return;

            bool hasAnyBaked = HasActiveBakedEffects();
            bool hasTrails = trails != null && trails.Count > 0;
            bool hasLiveParticles = particles.TotalAlive > 0;
            if (!hasLiveParticles && !hasTrails && !hasAnyBaked && computeEffects == 0 && renderer == null)
                return;

            renderer ??= new BrgRegistry(budget);
            renderer.BeginFrame();

            renderItems.Clear();
            renderStrips.Clear();
            if (hasTrails)
            {
                if (!trailVertices.IsCreated)
                    trailVertices = new NativeList<TrailVertex>(Allocator.Persistent);
                trailVertices.Clear();
            }

            // 1) Schedule parallel Burst Direct-to-GPU-Ring TrailStrip preparation concurrently with Direct Particle Packing!
            var directStrips = hasTrails ? trails.PrepareDirectStrips(renderer, curves.AsArray(), linearColorSpace) : default;
            var trailPrep = hasTrails && directStrips.FallbackNeeded ? trails.PrepareStrips(trailVertices, curves.AsArray(), linearColorSpace) : default;

            // 2) Schedule parallel Burst Direct-to-GPU-Ring packing for ALL live particle DrawGroups (all materials, all geometries)!
            JobHandle packHandle = default;
            int lockedGroupCount = 0;
            try
            {
                if (hasLiveParticles)
                    packHandle = ScheduleDirectGroupPacking(out lockedGroupCount);

                // While worker threads pack particles & trail strips in parallel, collect any active baked frames on main thread.
                if (hasAnyBaked)
                    CapturePlayback(renderItems, true);
                else if (gpuBaked != null)
                {
                    gpuBaked.BeginFrame();
                    gpuBaked.EndFrame();
                }
            }
            finally
            {
                if (lockedGroupCount > 0)
                {
                    using var m = DirectPackMarker.Auto();
                    packHandle.Complete();
                    FinalizeDirectGroupBounds(lockedGroupCount);
                    renderer.EndDirectGroupUploads(groupMinBounds.AsArray(), groupMaxBounds.AsArray(), groupCounts.AsArray());
                }
                if (directStrips.Active)
                    trails.CompleteDirectStrips(renderer, in directStrips);
                trailPrep.Complete();
            }

            if (hasTrails && (!directStrips.Active || directStrips.HasUnpreparedFallback))
                trails.Capture(renderItems, renderStrips, trailVertices, trailPrep.Count, directStrips.Active, linearColorSpace);

            renderer.EndFrame(renderItems, renderStrips, trailVertices);
        }

        private bool HasActiveBakedEffects()
        {
            if (activeBakedCount == 0)
                return false;
            for (int i = 0; i < activeEffects.Count; i++)
            {
                var baked = effects[activeEffects[i]].Baked;
                if (baked != null && !baked.Finished)
                    return true;
            }
            return false;
        }

        private JobHandle ScheduleDirectGroupPacking(out int lockedGroupCount)
        {
            lockedGroupCount = 0;
            using var marker = DirectPackMarker.Auto();

            if (!packStyles.IsCreated)
            {
                packStyles = new NativeArray<PackEmitterStyle>(budget.Emitters, Allocator.Persistent);
                packTargets = new NativeList<DirectPageTarget>(64, Allocator.Persistent);
                packTasks = new NativeList<PagePackTask>(256, Allocator.Persistent);
                pageMinBounds = new NativeList<float3>(256, Allocator.Persistent);
                pageMaxBounds = new NativeList<float3>(256, Allocator.Persistent);
                groupMinBounds = new NativeList<float3>(64, Allocator.Persistent);
                groupMaxBounds = new NativeList<float3>(64, Allocator.Persistent);
                groupCounts = new NativeList<int>(64, Allocator.Persistent);
            }

            packTargets.Clear();
            packTasks.Clear();
            groupCounts.Clear();

            // Visit ONLY currently active non-empty DrawGroups (O(activeGroups) instead of scanning all historical DrawGroups!).
            bool anyDirtyGroup = false;
            var activeGroups = particles.ActiveDrawGroups;
            for (int ai = 0; ai < activeGroups.Count; ai++)
            {
                int g = activeGroups[ai];
                var rec = drawGroupList[g];
                if (rec.Key.Hidden)
                {
                    rec.Dirty = false;
                    continue;
                }
                var pages = particles.GetGroupPages(g);
                if (pages == null || pages.Count == 0)
                {
                    rec.Dirty = false;
                    continue;
                }

                int totalInGroup = 0;
                for (int i = 0; i < pages.Count; i++)
                    totalInGroup += particles.PageCounts[pages[i]];
                if (totalInGroup == 0)
                {
                    rec.Dirty = false;
                    continue;
                }

                bool isDirty = rec.Dirty || rec.DynamicEmitters > 0;
                if (!renderer.TryBeginDirectGroupUpload(in rec.Key, totalInGroup, isDirty, out var target, out bool reusedStatic))
                {
                    if (reusedStatic)
                        rec.Dirty = false;
                    continue;
                }

                rec.Dirty = false;
                anyDirtyGroup = true;
                int targetIdx = packTargets.Length;
                packTargets.Add(target);
                groupCounts.Add(totalInGroup);

                int offset = 0;
                for (int i = 0; i < pages.Count; i++)
                {
                    int poolPage = pages[i];
                    int cnt = particles.PageCounts[poolPage];
                    if (cnt <= 0)
                        continue;
                    packTasks.Add(new PagePackTask
                    {
                        PoolPage = poolPage,
                        Count = cnt,
                        TargetIndex = targetIdx,
                        DestOffset = offset
                    });
                    offset += cnt;
                }
            }

            if (!anyDirtyGroup || packTasks.Length == 0)
                return default;

            // Update PackEmitterStyle ONLY for dirty emitters (skips 240B struct writes for all stationary emitters!).
            for (int i = 0; i < priorityOrder.Count; i++)
            {
                int slot = priorityOrder[i];
                var e = emitters[slot];
                if (e.Alive == 0 || (!e.PackDirty && e.CachedPackLinear == linearColorSpace))
                    continue;
                e.PackDirty = false;
                e.CachedPackLinear = linearColorSpace;
                var def = e.Definition;
                var s = def.Settings;
                PackFlags pf = (PackFlags)def.StaticPackFlags;
                if (linearColorSpace && s.ApplyActiveColorSpace)
                    pf |= PackFlags.ApplyActiveColorSpace;

                float4 baseColor = (s.UseRandomStartColor || s.UseStartColorGradient) ? new float4(1f, 1f, 1f, 1f) : ColorVector(s.StartColor);
                float4 tint = baseColor * ColorVector(e.Effect.Tint * e.AnimationTint);
                packStyles[slot] = new PackEmitterStyle
                {
                    SimMatrix = e.SimulationMatrix,
                    SimRotation = e.SimulationRotation,
                    Tint = tint,
                    ConstantColor = def.ConstantColorValue * tint,
                    WorldAxis = e.WorldAxis,
                    Scale3 = e.SimulationScale3,
                    Scale = e.SimulationScale,
                    SizeMultiplier = e.AnimationSize,
                    ConstantSize = def.ConstantSizeValue * e.SimulationScale * e.AnimationSize,
                    ConstantAngle = def.ConstantAngleValue,
                    Extent = e.GeometryExtent,
                    StretchLengthScale = s.StretchLengthScale,
                    TilesTotal = s.TilesX * s.TilesY,
                    FlipbookCycles = s.FlipbookCycles > 0 ? s.FlipbookCycles : 1f,
                    StartFrameMin = s.FlipbookStartFrame.x,
                    StartFrameMax = s.FlipbookStartFrame.y,
                    FlipbookFps = s.FlipbookFps,
                    TilesX = s.TilesX,
                    TilesY = s.TilesY,
                    FlipbookRow = s.FlipbookRow,
                    ColorSpeedRange = s.ColorBySpeedRange,
                    SizeSpeedRange = s.SizeBySpeedRange,
                    Curves = def.CurveOffset,
                    ExtendedCurves = e.ExtendedCurveOffset,
                    Geometry = s.Geometry,
                    RenderAlignment = s.RenderAlignment,
                    Flags = pf
                };
            }

            lockedGroupCount = packTargets.Length;
            pageMinBounds.ResizeUninitialized(packTasks.Length);
            pageMaxBounds.ResizeUninitialized(packTasks.Length);
            groupMinBounds.ResizeUninitialized(lockedGroupCount);
            groupMaxBounds.ResizeUninitialized(lockedGroupCount);

            int workers = math.max(1, JobsUtility.JobWorkerCount);
            int batch = math.clamp(packTasks.Length / (workers * 2), 1, 16);
            var handle = new PackDirectGroupsJob
            {
                Tasks = packTasks.AsArray(),
                Targets = packTargets.AsArray(),
                PageUniformEmitter = particles.PageUniformEmitter,
                Styles = packStyles,
                Curves = curves.AsArray(),
                ExtendedCurves = extendedCurves.AsArray(),
                Positions = particles.Positions,
                Previous = particles.Previous,
                Velocities = particles.Velocities,
                Life = particles.Life,
                Size3D = particles.Size3D,
                Rotation3D = particles.Rotation3D,
                Has3DColumns = particles.Has3DColumns,
                LinearColorSpace = linearColorSpace,
                InvFixedDelta = 1f / FixedDelta,
                PageMin = pageMinBounds.AsArray(),
                PageMax = pageMaxBounds.AsArray()
            }.Schedule(packTasks.Length, batch);
            JobHandle.ScheduleBatchedJobs();
            return handle;
        }

        private void FinalizeDirectGroupBounds(int lockedGroupCount)
        {
            for (int g = 0; g < lockedGroupCount; g++)
            {
                groupMinBounds[g] = new float3(float.PositiveInfinity);
                groupMaxBounds[g] = new float3(float.NegativeInfinity);
            }
            for (int t = 0; t < packTasks.Length; t++)
            {
                int g = packTasks[t].TargetIndex;
                float3 mn = pageMinBounds[t];
                float3 mx = pageMaxBounds[t];
                if (mn.x <= mx.x)
                {
                    groupMinBounds[g] = math.min(groupMinBounds[g], mn);
                    groupMaxBounds[g] = math.max(groupMaxBounds[g], mx);
                }
            }
            for (int g = 0; g < lockedGroupCount; g++)
            {
                if (groupMinBounds[g].x > groupMaxBounds[g].x)
                {
                    groupMinBounds[g] = float3.zero;
                    groupMaxBounds[g] = float3.zero;
                    groupCounts[g] = 0;
                }
            }
        }

        [BurstCompile(FloatMode = FloatMode.Fast)]
        private unsafe struct PackDirectGroupsJob : IJobParallelFor
        {
            private const int Header = 4;
            private const uint DefaultWhiteHalf2 = 0x3C003C00u;

            [ReadOnly] public NativeArray<PagePackTask> Tasks;
            [ReadOnly] public NativeArray<DirectPageTarget> Targets;
            [ReadOnly] public NativeArray<int> PageUniformEmitter;
            [ReadOnly] public NativeArray<PackEmitterStyle> Styles;
            [ReadOnly] public NativeArray<CurveSample> Curves;
            [ReadOnly] public NativeArray<ExtendedCurveSample> ExtendedCurves;
            [ReadOnly] public NativeArray<float3> Positions, Previous, Velocities;
            [ReadOnly] public NativeArray<ParticleLife> Life;
            [ReadOnly] public NativeArray<float3> Size3D;
            [ReadOnly] public NativeArray<quaternion> Rotation3D;
            public bool Has3DColumns;
            public bool LinearColorSpace;
            public float InvFixedDelta;
            [WriteOnly] public NativeArray<float3> PageMin, PageMax;

            public void Execute(int taskIndex)
            {
                var task = Tasks[taskIndex];
                var target = Targets[task.TargetIndex];
                int baseSlot = task.PoolPage * ParticlePagePool.PageSize;
                int cap = target.PageCapacity;
                uint4* dst = target.BufferPtr;
                float4* spheres = target.SpheresPtr;
                int colCount = target.ColumnCount;
                int uniform = PageUniformEmitter[task.PoolPage];

                PackEmitterStyle* stylesPtr = (PackEmitterStyle*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Styles);
                CurveSample* curvesPtr = (CurveSample*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Curves);
                ExtendedCurveSample* extPtr = ExtendedCurves.Length > 0
                    ? (ExtendedCurveSample*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(ExtendedCurves)
                    : null;
                float3* posPtr = (float3*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Positions);
                ParticleLife* lifePtr = (ParticleLife*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Life);

                float3 minB = new float3(float.PositiveInfinity);
                float3 maxB = new float3(float.NegativeInfinity);

                // Uniform-emitter page fast path: hoists emitter style out of the 64-slot loop for 4-wide NEON vectorization!
                if (uniform >= 0)
                {
                    PackEmitterStyle* style = stylesPtr + uniform;
                    if ((style->Flags & PackFlags.SimpleBillboard) != 0)
                    {
                        PackSimpleBillboardRange(baseSlot, 0, task.Count, task.DestOffset, cap, dst, spheres, style, curvesPtr, posPtr, lifePtr, ref minB, ref maxB);
                        PageMin[taskIndex] = minB;
                        PageMax[taskIndex] = maxB;
                        return;
                    }
                    for (int i = 0; i < task.Count; i++)
                        PackGeneralSlot(baseSlot + i, task.DestOffset + i, cap, colCount, dst, spheres, in target, style, curvesPtr, extPtr, lifePtr, ref minB, ref maxB);
                    PageMin[taskIndex] = minB;
                    PageMax[taskIndex] = maxB;
                    return;
                }

                // Mixed-emitter page inside a shared DrawKey: group contiguous same-emitter runs so mixed pages
                // STILL execute the 4-particle NEON SIMD PackSimpleBillboardRange burst path!
                int idx = 0;
                while (idx < task.Count)
                {
                    int eSlot = lifePtr[baseSlot + idx].EmitterSlot;
                    int runStart = idx++;
                    while (idx < task.Count && lifePtr[baseSlot + idx].EmitterSlot == eSlot)
                        idx++;
                    PackEmitterStyle* style = stylesPtr + eSlot;
                    if ((style->Flags & PackFlags.SimpleBillboard) != 0)
                    {
                        PackSimpleBillboardRange(baseSlot, runStart, idx - runStart, task.DestOffset + runStart, cap, dst, spheres, style, curvesPtr, posPtr, lifePtr, ref minB, ref maxB);
                    }
                    else
                    {
                        for (int j = runStart; j < idx; j++)
                            PackGeneralSlot(baseSlot + j, task.DestOffset + j, cap, colCount, dst, spheres, in target, style, curvesPtr, extPtr, lifePtr, ref minB, ref maxB);
                    }
                }

                PageMin[taskIndex] = minB;
                PageMax[taskIndex] = maxB;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static void PackSimpleBillboardRange(int baseSlot, int start, int count, int destOffset, int cap,
                uint4* dst, float4* spheres, PackEmitterStyle* style, CurveSample* curvesPtr, float3* posPtr, ParticleLife* lifePtr,
                ref float3 minB, ref float3 maxB)
            {
                var flags = style->Flags;
                bool worldId = (flags & PackFlags.WorldSpaceIdentity) != 0;
                bool constCurves = (flags & PackFlags.ConstantCurves) != 0;
                bool angVel = (flags & PackFlags.AngularVelocity) != 0;
                bool applyLinear = (flags & PackFlags.ApplyActiveColorSpace) != 0;
                float4 constColor = style->ConstantColor;
                float4 constColorOut = applyLinear ? SimNoise.SrgbToLinearPreserveHdr(constColor) : constColor;
                uint2 constColorHalf = SimNoise.PackHalf4(constColorOut);
                uint constColorRG = constColorHalf.x;
                uint constColorBA = constColorHalf.y;
                float constSize = style->ConstantSize;
                float constAngle = style->ConstantAngle;
                float sizeScale = style->Scale * style->SizeMultiplier;
                float4x4 simMatrix = style->SimMatrix;
                float4 tint = style->Tint;
                CurveSample* curveBase = curvesPtr + style->Curves;

                if (constCurves)
                {
                    int i = 0;
                    int limit4 = count & ~3;
                    for (; i < limit4; i += 4)
                    {
                        int s0 = baseSlot + start + i;
                        int out0 = destOffset + i;
                        int dst0 = Header + out0;

                        ParticleLife* l0 = lifePtr + s0;
                        ParticleLife* l1 = lifePtr + s0 + 1;
                        ParticleLife* l2 = lifePtr + s0 + 2;
                        ParticleLife* l3 = lifePtr + s0 + 3;

                        float3 p0 = worldId ? posPtr[s0] : math.transform(simMatrix, posPtr[s0]);
                        float3 p1 = worldId ? posPtr[s0 + 1] : math.transform(simMatrix, posPtr[s0 + 1]);
                        float3 p2 = worldId ? posPtr[s0 + 2] : math.transform(simMatrix, posPtr[s0 + 2]);
                        float3 p3 = worldId ? posPtr[s0 + 3] : math.transform(simMatrix, posPtr[s0 + 3]);

                        float4 ages = new float4(l0->Age, l1->Age, l2->Age, l3->Age);
                        float4 lives = new float4(l0->Lifetime, l1->Lifetime, l2->Lifetime, l3->Lifetime);
                        float4 age01 = math.saturate(ages * math.rcp(lives));
                        bool4 exp4 = ages > lives + 1e-6f;
                        float4 sizes = math.select(new float4(l0->Size, l1->Size, l2->Size, l3->Size) * constSize, 0f, exp4);
                        float4 angles = new float4(l0->Angle, l1->Angle, l2->Angle, l3->Angle);
                        if (!angVel) angles += constAngle;

                        // Pack 4 particles' (angle, age01) & (0, random) using 4-wide NEON fcvtn!
                        uint4 hAng = math.f32tof16(angles);
                        uint4 hAge = math.f32tof16(age01);
                        uint4 hRnd = math.f32tof16(new float4(l0->Random, l1->Random, l2->Random, l3->Random));
                        uint4 aa = (hAng & 0xFFFFu) | (hAge << 16);
                        uint4 fr = hRnd << 16;

                        // Write 64-byte full cache-line burst to column 0!
                        dst[dst0] = math.asuint(new float4(p0, sizes.x));
                        dst[dst0 + 1] = math.asuint(new float4(p1, sizes.y));
                        dst[dst0 + 2] = math.asuint(new float4(p2, sizes.z));
                        dst[dst0 + 3] = math.asuint(new float4(p3, sizes.w));

                        // Single branchless check across all 4 particles for default white per-particle color!
                        uint colorDiff = (l0->ColorRG ^ DefaultWhiteHalf2) | (l0->ColorBA ^ DefaultWhiteHalf2) |
                                         (l1->ColorRG ^ DefaultWhiteHalf2) | (l1->ColorBA ^ DefaultWhiteHalf2) |
                                         (l2->ColorRG ^ DefaultWhiteHalf2) | (l2->ColorBA ^ DefaultWhiteHalf2) |
                                         (l3->ColorRG ^ DefaultWhiteHalf2) | (l3->ColorBA ^ DefaultWhiteHalf2);

                        int dst1 = dst0 + cap;
                        if (colorDiff == 0u)
                        {
                            // Write 64-byte full cache-line burst to column 1!
                            dst[dst1] = new uint4(constColorRG, constColorBA, aa.x, fr.x);
                            dst[dst1 + 1] = new uint4(constColorRG, constColorBA, aa.y, fr.y);
                            dst[dst1 + 2] = new uint4(constColorRG, constColorBA, aa.z, fr.z);
                            dst[dst1 + 3] = new uint4(constColorRG, constColorBA, aa.w, fr.w);
                        }
                        else
                        {
                            PackConstColorSlot(dst + dst1, l0, constColor, constColorRG, constColorBA, applyLinear, aa.x, fr.x);
                            PackConstColorSlot(dst + dst1 + 1, l1, constColor, constColorRG, constColorBA, applyLinear, aa.y, fr.y);
                            PackConstColorSlot(dst + dst1 + 2, l2, constColor, constColorRG, constColorBA, applyLinear, aa.z, fr.z);
                            PackConstColorSlot(dst + dst1 + 3, l3, constColor, constColorRG, constColorBA, applyLinear, aa.w, fr.w);
                        }

                        float4 rad = math.select(-1f, sizes * 1.42f, sizes > 0f);
                        spheres[out0] = new float4(p0, rad.x);
                        spheres[out0 + 1] = new float4(p1, rad.y);
                        spheres[out0 + 2] = new float4(p2, rad.z);
                        spheres[out0 + 3] = new float4(p3, rad.w);

                        if (sizes.x > 0f) { minB = math.min(minB, p0 - rad.x); maxB = math.max(maxB, p0 + rad.x); }
                        if (sizes.y > 0f) { minB = math.min(minB, p1 - rad.y); maxB = math.max(maxB, p1 + rad.y); }
                        if (sizes.z > 0f) { minB = math.min(minB, p2 - rad.z); maxB = math.max(maxB, p2 + rad.z); }
                        if (sizes.w > 0f) { minB = math.min(minB, p3 - rad.w); maxB = math.max(maxB, p3 + rad.w); }
                    }

                    for (; i < count; i++)
                    {
                        int slot = baseSlot + start + i;
                        int outIdx = destOffset + i;
                        int dstAt = Header + outIdx;
                        ParticleLife* lp = lifePtr + slot;
                        float age01 = math.saturate(lp->Age / lp->Lifetime);
                        bool expired = lp->Age > lp->Lifetime + 1e-6f;
                        float3 worldPos = worldId ? posPtr[slot] : math.transform(simMatrix, posPtr[slot]);
                        float size = expired ? 0f : lp->Size * constSize;
                        float angle = angVel ? lp->Angle : lp->Angle + constAngle;
                        uint2 meta = SimNoise.PackHalf4(new float4(angle, age01, 0f, lp->Random));

                        dst[dstAt] = math.asuint(new float4(worldPos, size));
                        PackConstColorSlot(dst + dstAt + cap, lp, constColor, constColorRG, constColorBA, applyLinear, meta.x, meta.y);

                        if (size > 0f)
                        {
                            float radius = size * 1.42f;
                            spheres[outIdx] = new float4(worldPos, radius);
                            minB = math.min(minB, worldPos - radius);
                            maxB = math.max(maxB, worldPos + radius);
                        }
                        else
                        {
                            spheres[outIdx] = new float4(worldPos, -1f);
                        }
                    }
                    return;
                }

                // Non-constant curves fast path with 4-wide NEON PackHalf4 and 5-FMA sRGB->Linear!
                for (int i = 0; i < count; i++)
                {
                    int slot = baseSlot + start + i;
                    int outIdx = destOffset + i;
                    int dstAt = Header + outIdx;
                    ParticleLife* lp = lifePtr + slot;
                    float age01 = math.saturate(lp->Age / lp->Lifetime);
                    bool expired = lp->Age > lp->Lifetime + 1e-6f;
                    float3 worldPos = worldId ? posPtr[slot] : math.transform(simMatrix, posPtr[slot]);

                    float sample = age01 * (EffectCompiler.Samples - 1);
                    int cIdx = (int)sample;
                    float w = sample - cIdx;
                    int next = math.min(cIdx + 1, EffectCompiler.Samples - 1);
                    CurveSample* ca = curveBase + cIdx;
                    CurveSample* cb = curveBase + next;
                    float size = expired ? 0f : lp->Size * math.max(0f, math.lerp(ca->Size, cb->Size, w)) * sizeScale;
                    float angle = angVel ? lp->Angle : lp->Angle + math.lerp(ca->Angle, cb->Angle, w);
                    float4 c = math.lerp(ca->Color, cb->Color, w) * tint;
                    if (lp->ColorRG != DefaultWhiteHalf2 || lp->ColorBA != DefaultWhiteHalf2)
                        c *= UnpackHalf4(lp->ColorRG, lp->ColorBA);
                    if (applyLinear)
                        c = SimNoise.SrgbToLinearPreserveHdr(c);

                    dst[dstAt] = math.asuint(new float4(worldPos, size));
                    dst[dstAt + cap] = SimNoise.PackCompactInstance(c, angle, age01, 0f, lp->Random);

                    if (size > 0f)
                    {
                        float radius = size * 1.42f;
                        spheres[outIdx] = new float4(worldPos, radius);
                        minB = math.min(minB, worldPos - radius);
                        maxB = math.max(maxB, worldPos + radius);
                    }
                    else
                    {
                        spheres[outIdx] = new float4(worldPos, -1f);
                    }
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static void PackConstColorSlot(uint4* dstCol1, ParticleLife* lp, float4 constColor,
                uint constColorRG, uint constColorBA, bool applyLinear, uint aa, uint fr)
            {
                if (lp->ColorRG == DefaultWhiteHalf2 && lp->ColorBA == DefaultWhiteHalf2)
                {
                    *dstCol1 = new uint4(constColorRG, constColorBA, aa, fr);
                }
                else
                {
                    float4 c = constColor * UnpackHalf4(lp->ColorRG, lp->ColorBA);
                    if (applyLinear) c = SimNoise.SrgbToLinearPreserveHdr(c);
                    uint2 ch = SimNoise.PackHalf4(c);
                    *dstCol1 = new uint4(ch.x, ch.y, aa, fr);
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void PackGeneralSlot(int slot, int outIdx, int cap, int colCount,
                uint4* dst, float4* spheres, in DirectPageTarget target, PackEmitterStyle* style,
                CurveSample* curvesPtr, ExtendedCurveSample* extPtr, ParticleLife* lifePtr,
                ref float3 minB, ref float3 maxB)
            {
                int dstAt = Header + outIdx;
                ParticleLife* lp = lifePtr + slot;
                var flags = style->Flags;

                float age01 = math.saturate(lp->Age / lp->Lifetime);
                bool expired = lp->Age > lp->Lifetime + 1e-6f;

                // Selective ExtendedCurveSample pointer lookup ONLY when an active pack feature reads extended curves!
                ExtendedCurveSample* extA = null;
                ExtendedCurveSample* extB = null;
                float extW = 0f;
                bool hasExt = (flags & PackFlags.NeedsPackExtended) != 0 && style->ExtendedCurves >= 0 && extPtr != null;
                if (hasExt)
                {
                    float s = age01 * (EffectCompiler.Samples - 1);
                    int idx = (int)s;
                    extW = s - idx;
                    int next = math.min(idx + 1, EffectCompiler.Samples - 1);
                    extA = extPtr + style->ExtendedCurves + idx;
                    extB = extPtr + style->ExtendedCurves + next;
                }

                float angSign = (flags & PackFlags.HasFlip) != 0 && (lp->FlipFlags & 1) != 0 ? -1f : 1f;
                float size;
                float4 color;
                float angle;
                float curveSize;
                if ((flags & PackFlags.ConstantCurves) != 0)
                {
                    curveSize = style->ConstantSize / math.max(1e-6f, style->Scale * style->SizeMultiplier);
                    size = expired ? 0f : lp->Size * style->ConstantSize;
                    color = style->ConstantColor;
                    angle = (flags & PackFlags.AngularVelocity) != 0 ? lp->Angle : lp->Angle + style->ConstantAngle * angSign;
                }
                else
                {
                    float s = age01 * (EffectCompiler.Samples - 1);
                    int idx = (int)s;
                    float w = s - idx;
                    int next = math.min(idx + 1, EffectCompiler.Samples - 1);
                    CurveSample* ca = curvesPtr + style->Curves + idx;
                    CurveSample* cb = curvesPtr + style->Curves + next;
                    curveSize = math.lerp(ca->Size, cb->Size, w);
                    float4 curveColor = math.lerp(ca->Color, cb->Color, w);
                    float curveAngle = math.lerp(ca->Angle, cb->Angle, w);
                    if (hasExt)
                    {
                        if ((flags & PackFlags.UseRandomSize) != 0)
                            curveSize = math.lerp(curveSize, math.lerp(extA->SizeMax, extB->SizeMax, extW), lp->Random);
                        if ((flags & PackFlags.UseRandomColor) != 0)
                            curveColor = math.lerp(curveColor, math.lerp(extA->ColorMax, extB->ColorMax, extW), lp->Random);
                        if ((flags & PackFlags.UseRandomRotation) != 0)
                            curveAngle = math.lerp(curveAngle, math.lerp(extA->AngleMax, extB->AngleMax, extW), lp->Random);
                    }
                    size = expired ? 0f : lp->Size * math.max(0f, curveSize) * style->Scale * style->SizeMultiplier;
                    color = curveColor * style->Tint;
                    angle = (flags & PackFlags.AngularVelocity) != 0 ? lp->Angle : lp->Angle + curveAngle * angSign;
                }

                float3 worldPos = (flags & PackFlags.WorldSpaceIdentity) != 0
                    ? Positions[slot]
                    : math.transform(style->SimMatrix, Positions[slot]);
                float3 worldVel = float3.zero;
                var geom = style->Geometry;
                bool needVel = geom == ParticleGeometry.VelocityBillboard ||
                               (geom == ParticleGeometry.Mesh && style->RenderAlignment == ParticleRenderAlignment.Velocity) ||
                               (flags & (PackFlags.UseColorBySpeed | PackFlags.UseSizeBySpeed)) != 0;
                if (needVel)
                {
                    float3 simVel = (flags & PackFlags.UsePositionDeltaVelocity) != 0 && lp->Age > 1e-6f
                        ? (Positions[slot] - Previous[slot]) * InvFixedDelta
                        : Velocities[slot];
                    worldVel = (flags & PackFlags.WorldSpaceIdentity) != 0
                        ? simVel
                        : math.rotate(style->SimMatrix, simVel);
                }

                float speed = 0f;
                if ((flags & (PackFlags.UseColorBySpeed | PackFlags.UseSizeBySpeed)) != 0)
                    speed = math.length(worldVel);

                float speedSizeMul = 1f;
                if ((flags & PackFlags.UseSizeBySpeed) != 0 && hasExt)
                {
                    float st = math.saturate((speed - style->SizeSpeedRange.x) / math.max(1e-5f, style->SizeSpeedRange.y - style->SizeSpeedRange.x));
                    float ss = st * (EffectCompiler.Samples - 1);
                    int sIdx = (int)ss;
                    int sNext = math.min(sIdx + 1, EffectCompiler.Samples - 1);
                    speedSizeMul = math.max(0f, math.lerp(extPtr[style->ExtendedCurves + sIdx].SizeBySpeed, extPtr[style->ExtendedCurves + sNext].SizeBySpeed, ss - sIdx));
                    size *= speedSizeMul;
                }

                if (lp->ColorRG != DefaultWhiteHalf2 || lp->ColorBA != DefaultWhiteHalf2)
                    color *= UnpackHalf4(lp->ColorRG, lp->ColorBA);
                if ((flags & PackFlags.UseColorBySpeed) != 0 && hasExt)
                {
                    float ct = math.saturate((speed - style->ColorSpeedRange.x) / math.max(1e-5f, style->ColorSpeedRange.y - style->ColorSpeedRange.x));
                    float cs = ct * (EffectCompiler.Samples - 1);
                    int cIdx = (int)cs;
                    int cNext = math.min(cIdx + 1, EffectCompiler.Samples - 1);
                    color *= math.lerp(extPtr[style->ExtendedCurves + cIdx].ColorBySpeed, extPtr[style->ExtendedCurves + cNext].ColorBySpeed, cs - cIdx);
                }
                if ((flags & PackFlags.ApplyActiveColorSpace) != 0)
                    color = SimNoise.SrgbToLinearPreserveHdr(color);

                float frame = 0f;
                if ((flags & PackFlags.HasFlipbook) != 0)
                {
                    float curveFrame = (hasExt && (flags & PackFlags.FlipbookUseFrameCurve) != 0)
                        ? math.lerp(extA->FlipbookFrame, extB->FlipbookFrame, extW)
                        : age01;
                    frame = ComputeFlipbookFrame(style, lp, age01, curveFrame);
                }

                float packedSize = (flags & PackFlags.HasFlip) != 0 && (lp->FlipFlags & 2) != 0 ? -size : size;
                float packedRand = (flags & PackFlags.HasFlip) != 0 && (lp->FlipFlags & 4) != 0 ? -math.max(1e-4f, lp->Random) : lp->Random;
                dst[dstAt] = math.asuint(new float4(worldPos, packedSize));
                dst[dstAt + cap] = SimNoise.PackCompactInstance(color, angle, age01, frame, packedRand);

                float3 s3 = new float3(size, size, size);
                if ((flags & PackFlags.Use3DSize) != 0 && !expired)
                {
                    float3 baseS3 = Has3DColumns ? Size3D[slot] : new float3(lp->Size);
                    float3 sizeCurve3 = hasExt && (flags & PackFlags.Use3DSizeOverLifetime) != 0
                        ? math.max(float3.zero, math.lerp(extA->Size3D, extB->Size3D, extW))
                        : new float3(math.max(0f, curveSize));
                    s3 = baseS3 * sizeCurve3 * (speedSizeMul * style->Scale3 * style->SizeMultiplier);
                }
                if (geom == ParticleGeometry.Mesh && (flags & PackFlags.HasFlip) != 0 && (lp->FlipFlags & 8) != 0)
                    s3.z = -s3.z;

                float radius = math.cmax(math.abs(s3)) * 1.42f;
                if (geom == ParticleGeometry.Mesh)
                {
                    radius = math.cmax(math.abs(s3)) * style->Extent;
                    quaternion baseSlotRot = Has3DColumns ? Rotation3D[slot] : quaternion.RotateZ(angle);
                    quaternion q = style->RenderAlignment == ParticleRenderAlignment.Velocity
                        ? math.mul(quaternion.LookRotationSafe(math.normalizesafe(worldVel, new float3(0, 0, 1)), new float3(0, 1, 0)), baseSlotRot)
                        : (style->RenderAlignment == ParticleRenderAlignment.World ||
                           style->RenderAlignment == ParticleRenderAlignment.View ||
                           style->RenderAlignment == ParticleRenderAlignment.Facing)
                            ? baseSlotRot
                            : math.mul(style->SimRotation, baseSlotRot);
                    WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 2, q.value);
                    if ((flags & PackFlags.Use3DSize) != 0)
                        WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 3, new float4(s3, 1f));
                }
                else if (geom == ParticleGeometry.VelocityBillboard)
                {
                    radius = math.cmax(math.abs(s3)) * 1.42f * math.max(1f, style->StretchLengthScale) + math.length(worldVel) * style->Extent * 0.5f;
                    WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 2, new float4(worldVel, style->Extent));
                    if ((flags & (PackFlags.HasStretchLength | PackFlags.Use3DSize)) != 0)
                        WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 3, new float4(s3.x, s3.y, style->StretchLengthScale, 1f));
                }
                else if (geom == ParticleGeometry.AxialBillboard)
                {
                    WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 2, new float4(style->WorldAxis, 0f));
                    if ((flags & PackFlags.Use3DSize) != 0)
                        WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 3, new float4(s3, 1f));
                }
                else if ((flags & PackFlags.Use3DSize) != 0)
                {
                    WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 2, new float4(0f, 0f, 0f, 1f));
                    WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 3, new float4(s3, 1f));
                }

                if ((flags & PackFlags.UseCustom1) != 0 && hasExt)
                    WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 6, math.lerp(extA->Custom1, extB->Custom1, extW));
                if ((flags & PackFlags.UseCustom2) != 0 && hasExt)
                    WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 7, math.lerp(extA->Custom2, extB->Custom2, extW));

                if (size > 0f || ((flags & PackFlags.Use3DSize) != 0 && !expired && math.cmax(math.abs(s3)) > 1e-6f))
                {
                    spheres[outIdx] = new float4(worldPos, radius);
                    minB = math.min(minB, worldPos - radius);
                    maxB = math.max(maxB, worldPos + radius);
                }
                else
                {
                    spheres[outIdx] = new float4(worldPos, -1f);
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static float ComputeFlipbookFrame(PackEmitterStyle* style, ParticleLife* lp, float age01, float curveFrame)
            {
                int tx = math.max(1, style->TilesX);
                int ty = math.max(1, style->TilesY);
                float total = math.max(1f, style->TilesTotal);
                float startF = math.lerp(style->StartFrameMin, style->StartFrameMax, lp->Random);
                var flags = style->Flags;
                bool singleRow = (flags & PackFlags.FlipbookSingleRow) != 0;
                int row = singleRow
                    ? ((flags & PackFlags.FlipbookRandomRow) != 0
                        ? (int)math.floor(math.clamp(lp->Random, 0f, 1f - 1e-5f) * ty)
                        : math.clamp(style->FlipbookRow, 0, ty - 1))
                    : 0;

                if ((flags & PackFlags.FlipbookStaticRandomFrame) != 0)
                {
                    float s = math.clamp(startF, 0f, 1f - 1e-5f);
                    return singleRow ? row * tx + math.floor(s * tx) : math.floor(s * total);
                }
                if ((flags & PackFlags.FlipbookFpsMode) != 0)
                {
                    float steps = startF * (singleRow ? tx : total) + lp->Age * style->FlipbookFps;
                    return singleRow ? row * tx + math.fmod(steps, tx) : math.fmod(steps, total);
                }
                float u;
                if ((flags & PackFlags.FlipbookUseFrameCurve) != 0)
                {
                    u = math.clamp(startF + curveFrame, 0f, 1f - 1e-5f);
                }
                else
                {
                    float cycle = startF + age01 * style->FlipbookCycles;
                    float f = math.frac(cycle);
                    if (age01 > 0f && f == 0f)
                        f = 1f - 1e-5f;
                    u = math.clamp(f, 0f, 1f - 1e-5f);
                }
                return singleRow ? row * tx + u * tx : u * total;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static float4 UnpackHalf4(uint rg, uint ba) => new float4(
                math.f16tof32(rg & 0xFFFFu), math.f16tof32(rg >> 16),
                math.f16tof32(ba & 0xFFFFu), math.f16tof32(ba >> 16));

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static void WriteOptionalColumn(uint4* dst, int dstAt, int cap, int colCount, in DirectPageTarget target, int semanticCol, float4 value)
            {
                if (colCount > 2 && target.Col2 == semanticCol) { dst[dstAt + 2 * cap] = math.asuint(value); return; }
                if (colCount > 3 && target.Col3 == semanticCol) { dst[dstAt + 3 * cap] = math.asuint(value); return; }
                if (colCount > 4 && target.Col4 == semanticCol) { dst[dstAt + 4 * cap] = math.asuint(value); return; }
                if (colCount > 5 && target.Col5 == semanticCol) { dst[dstAt + 5 * cap] = math.asuint(value); }
            }
        }

        internal void RestrictPreview(Camera camera)
        {
            renderer ??= new BrgRegistry(budget);
            renderer.RestrictPreview(camera);
        }

        partial void DisposeRendering()
        {
            DisposeGpuBaked();
            renderer?.Dispose();
            if (trailVertices.IsCreated)
                trailVertices.Dispose();
            if (packStyles.IsCreated)
            {
                packStyles.Dispose();
                packTargets.Dispose();
                packTasks.Dispose();
                pageMinBounds.Dispose();
                pageMaxBounds.Dispose();
                groupMinBounds.Dispose();
                groupMaxBounds.Dispose();
                groupCounts.Dispose();
            }
        }
    }
}
