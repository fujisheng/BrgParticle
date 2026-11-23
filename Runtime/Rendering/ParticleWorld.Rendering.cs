using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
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
            SimpleBillboard = 1 << 13
        }

        private struct PackEmitterStyle
        {
            public float4x4 SimMatrix;
            public quaternion SimRotation;
            public float4 Tint;
            public float4 ConstantColor;
            public float3 WorldAxis;
            public float Scale, SizeMultiplier, ConstantSize, ConstantAngle, Extent, StretchLengthScale;
            public float TilesTotal, FlipbookCycles, StartFrameMin, StartFrameMax, FlipbookFps;
            public int TilesX, FlipbookRow;
            public float2 ColorSpeedRange, SizeSpeedRange;
            public int Curves, ExtendedCurves;
            public ParticleGeometry Geometry;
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
            var directStrips = hasTrails ? trails.PrepareDirectStrips(renderer, curves.AsArray()) : default;
            var trailPrep = hasTrails && directStrips.FallbackNeeded ? trails.PrepareStrips(trailVertices, curves.AsArray()) : default;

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
                trails.Capture(renderItems, renderStrips, trailVertices, trailPrep.Count, directStrips.Active);

            renderer.EndFrame(renderItems, renderStrips, trailVertices);
        }

        private bool HasActiveBakedEffects()
        {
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

            bool anyDirtyGroup = false;
            for (int g = 0; g < drawGroupList.Count; g++)
            {
                var rec = drawGroupList[g];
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

            // Fill emitter styles once per active Burst emitter
            for (int i = 0; i < priorityOrder.Count; i++)
            {
                int slot = priorityOrder[i];
                var e = emitters[slot];
                if (e.Alive == 0)
                    continue;
                var def = e.Definition;
                var s = def.Settings;
                PackFlags pf = PackFlags.None;
                if (s.UseAngularVelocity) pf |= PackFlags.AngularVelocity;
                if (s.Use3DStartSize || s.Use3DSizeOverLifetime) pf |= PackFlags.Use3DSize;
                if (s.Use3DSizeOverLifetime) pf |= PackFlags.Use3DSizeOverLifetime;
                if (s.UseColorBySpeed) pf |= PackFlags.UseColorBySpeed;
                if (s.UseSizeBySpeed) pf |= PackFlags.UseSizeBySpeed;
                if (s.UseCustomData1) pf |= PackFlags.UseCustom1;
                if (s.UseCustomData2) pf |= PackFlags.UseCustom2;
                int totalTiles = s.TilesX * s.TilesY;
                if (totalTiles > 1) pf |= PackFlags.HasFlipbook;
                if (s.FlipbookFps > 0) pf |= PackFlags.FlipbookFpsMode;
                if (s.FlipbookSingleRow) pf |= PackFlags.FlipbookSingleRow;
                if (Math.Abs(s.StretchLengthScale - 1f) > 1e-4f) pf |= PackFlags.HasStretchLength;
                if (s.Space == ParticleSpace.World) pf |= PackFlags.WorldSpaceIdentity;
                bool constantCurves = def.ConstantColor && def.ConstantSize && def.ConstantAngle;
                if (constantCurves) pf |= PackFlags.ConstantCurves;
                if ((s.Geometry == ParticleGeometry.Billboard || s.Geometry == ParticleGeometry.HorizontalBillboard || s.Geometry == ParticleGeometry.VerticalBillboard) &&
                    (pf & (PackFlags.UseColorBySpeed | PackFlags.UseSizeBySpeed | PackFlags.UseCustom1 | PackFlags.UseCustom2 | PackFlags.HasFlipbook)) == 0)
                    pf |= PackFlags.SimpleBillboard;

                float4 tint = ColorVector(s.StartColor * e.Effect.Tint * e.AnimationTint);
                packStyles[slot] = new PackEmitterStyle
                {
                    SimMatrix = e.SimulationMatrix,
                    SimRotation = e.SimulationRotation,
                    Tint = tint,
                    ConstantColor = def.ConstantColorValue * tint,
                    WorldAxis = e.WorldAxis,
                    Scale = e.SimulationScale,
                    SizeMultiplier = e.AnimationSize,
                    ConstantSize = def.ConstantSizeValue * e.SimulationScale * e.AnimationSize,
                    ConstantAngle = def.ConstantAngleValue,
                    Extent = e.GeometryExtent,
                    StretchLengthScale = s.StretchLengthScale,
                    TilesTotal = totalTiles,
                    FlipbookCycles = s.FlipbookCycles > 0 ? s.FlipbookCycles : 1f,
                    StartFrameMin = s.FlipbookStartFrame.x,
                    StartFrameMax = s.FlipbookStartFrame.y,
                    FlipbookFps = s.FlipbookFps,
                    TilesX = s.TilesX,
                    FlipbookRow = s.FlipbookRow,
                    ColorSpeedRange = s.ColorBySpeedRange,
                    SizeSpeedRange = s.SizeBySpeedRange,
                    Curves = def.CurveOffset,
                    ExtendedCurves = e.ExtendedCurveOffset,
                    Geometry = s.Geometry,
                    Flags = pf
                };
            }

            lockedGroupCount = packTargets.Length;
            pageMinBounds.ResizeUninitialized(packTasks.Length);
            pageMaxBounds.ResizeUninitialized(packTasks.Length);
            groupMinBounds.ResizeUninitialized(lockedGroupCount);
            groupMaxBounds.ResizeUninitialized(lockedGroupCount);

            var handle = new PackDirectGroupsJob
            {
                Tasks = packTasks.AsArray(),
                Targets = packTargets.AsArray(),
                PageUniformEmitter = particles.PageUniformEmitter,
                Styles = packStyles,
                Curves = curves.AsArray(),
                ExtendedCurves = extendedCurves.AsArray(),
                Positions = particles.Positions,
                Velocities = particles.Velocities,
                Life = particles.Life,
                Size3D = particles.Size3D,
                Rotation3D = particles.Rotation3D,
                Has3DColumns = particles.Has3DColumns,
                PageMin = pageMinBounds.AsArray(),
                PageMax = pageMaxBounds.AsArray()
            }.Schedule(packTasks.Length, 8);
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
            [ReadOnly] public NativeArray<float3> Positions, Velocities;
            [ReadOnly] public NativeArray<ParticleLife> Life;
            [ReadOnly] public NativeArray<float3> Size3D;
            [ReadOnly] public NativeArray<quaternion> Rotation3D;
            public bool Has3DColumns;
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

                float3 minB = new float3(float.PositiveInfinity);
                float3 maxB = new float3(float.NegativeInfinity);

                // Uniform-emitter page fast path: hoists emitter style out of the 64-slot loop for full SIMD vectorization!
                if (uniform >= 0)
                {
                    var style = Styles[uniform];
                    if ((style.Flags & PackFlags.SimpleBillboard) != 0)
                    {
                        PackSimpleBillboardUniform(baseSlot, task.Count, task.DestOffset, cap, dst, spheres, in style, out minB, out maxB);
                        PageMin[taskIndex] = minB;
                        PageMax[taskIndex] = maxB;
                        return;
                    }
                    for (int i = 0; i < task.Count; i++)
                        PackGeneralSlot(baseSlot + i, task.DestOffset + i, cap, colCount, dst, spheres, in target, in style, ref minB, ref maxB);
                    PageMin[taskIndex] = minB;
                    PageMax[taskIndex] = maxB;
                    return;
                }

                // Mixed-emitter page inside a shared DrawKey
                for (int i = 0; i < task.Count; i++)
                {
                    int slot = baseSlot + i;
                    var style = Styles[Life[slot].EmitterSlot];
                    PackGeneralSlot(slot, task.DestOffset + i, cap, colCount, dst, spheres, in target, in style, ref minB, ref maxB);
                }

                PageMin[taskIndex] = minB;
                PageMax[taskIndex] = maxB;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void PackSimpleBillboardUniform(int baseSlot, int count, int destOffset, int cap,
                uint4* dst, float4* spheres, in PackEmitterStyle style, out float3 minB, out float3 maxB)
            {
                minB = new float3(float.PositiveInfinity);
                maxB = new float3(float.NegativeInfinity);
                bool worldId = (style.Flags & PackFlags.WorldSpaceIdentity) != 0;
                bool constCurves = (style.Flags & PackFlags.ConstantCurves) != 0;
                bool angVel = (style.Flags & PackFlags.AngularVelocity) != 0;
                float4 constColor = style.ConstantColor;
                uint constColorRG = SimNoise.PackHalf2(constColor.x, constColor.y);
                uint constColorBA = SimNoise.PackHalf2(constColor.z, constColor.w);
                float constSize = style.ConstantSize;
                float constAngle = style.ConstantAngle;
                float sizeScale = style.Scale * style.SizeMultiplier;

                for (int i = 0; i < count; i++)
                {
                    int slot = baseSlot + i;
                    int outIdx = destOffset + i;
                    int dstAt = Header + outIdx;
                    var life = Life[slot];
                    float age01 = math.saturate(life.Age / life.Lifetime);
                    bool expired = life.Age > life.Lifetime + 1e-6f;
                    float3 worldPos = worldId ? Positions[slot] : math.transform(style.SimMatrix, Positions[slot]);

                    float size;
                    float angle;
                    uint packedRG, packedBA;
                    if (constCurves)
                    {
                        size = expired ? 0f : life.Size * constSize;
                        angle = angVel ? life.Angle : life.Angle + constAngle;
                        if (life.ColorRG == DefaultWhiteHalf2 && life.ColorBA == DefaultWhiteHalf2)
                        {
                            packedRG = constColorRG;
                            packedBA = constColorBA;
                        }
                        else
                        {
                            float4 c = constColor * UnpackHalf4(life.ColorRG, life.ColorBA);
                            packedRG = SimNoise.PackHalf2(c.x, c.y);
                            packedBA = SimNoise.PackHalf2(c.z, c.w);
                        }
                    }
                    else
                    {
                        var curve = BurstParticleSimulator.Sample(Curves, style.Curves, age01);
                        size = expired ? 0f : life.Size * math.max(0f, curve.Size) * sizeScale;
                        angle = angVel ? life.Angle : life.Angle + curve.Angle;
                        float4 c = curve.Color * style.Tint;
                        if (life.ColorRG != DefaultWhiteHalf2 || life.ColorBA != DefaultWhiteHalf2)
                            c *= UnpackHalf4(life.ColorRG, life.ColorBA);
                        packedRG = SimNoise.PackHalf2(c.x, c.y);
                        packedBA = SimNoise.PackHalf2(c.z, c.w);
                    }

                    dst[dstAt] = math.asuint(new float4(worldPos, size));
                    dst[dstAt + cap] = new uint4(packedRG, packedBA, SimNoise.PackHalf2(angle, age01), SimNoise.PackHalf2(0f, life.Random));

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
            private void PackGeneralSlot(int slot, int outIdx, int cap, int colCount,
                uint4* dst, float4* spheres, in DirectPageTarget target, in PackEmitterStyle style,
                ref float3 minB, ref float3 maxB)
            {
                int dstAt = Header + outIdx;
                var life = Life[slot];

                float age01 = math.saturate(life.Age / life.Lifetime);
                bool expired = life.Age > life.Lifetime + 1e-6f;
                float size;
                float4 color;
                float angle;
                if ((style.Flags & PackFlags.ConstantCurves) != 0)
                {
                    size = expired ? 0f : life.Size * style.ConstantSize;
                    color = style.ConstantColor;
                    angle = (style.Flags & PackFlags.AngularVelocity) != 0 ? life.Angle : life.Angle + style.ConstantAngle;
                }
                else
                {
                    var curve = BurstParticleSimulator.Sample(Curves, style.Curves, age01);
                    size = expired ? 0f : life.Size * math.max(0f, curve.Size) * style.Scale * style.SizeMultiplier;
                    color = curve.Color * style.Tint;
                    angle = (style.Flags & PackFlags.AngularVelocity) != 0 ? life.Angle : life.Angle + curve.Angle;
                }

                ExtendedCurveSample ext = default;
                bool hasExt = style.ExtendedCurves >= 0;
                if (hasExt)
                    ext = BurstParticleSimulator.SampleExtended(ExtendedCurves, style.ExtendedCurves, age01);

                float3 worldPos = (style.Flags & PackFlags.WorldSpaceIdentity) != 0
                    ? Positions[slot]
                    : math.transform(style.SimMatrix, Positions[slot]);
                float3 worldVel = float3.zero;
                bool needVel = style.Geometry == ParticleGeometry.VelocityBillboard ||
                               (style.Flags & (PackFlags.UseColorBySpeed | PackFlags.UseSizeBySpeed)) != 0;
                if (needVel)
                    worldVel = (style.Flags & PackFlags.WorldSpaceIdentity) != 0
                        ? Velocities[slot]
                        : math.rotate(style.SimMatrix, Velocities[slot]);

                float speed = 0f;
                if ((style.Flags & (PackFlags.UseColorBySpeed | PackFlags.UseSizeBySpeed)) != 0)
                    speed = math.length(worldVel);

                if ((style.Flags & PackFlags.UseSizeBySpeed) != 0 && hasExt)
                {
                    float st = math.saturate((speed - style.SizeSpeedRange.x) / math.max(1e-5f, style.SizeSpeedRange.y - style.SizeSpeedRange.x));
                    size *= math.max(0f, BurstParticleSimulator.SampleExtended(ExtendedCurves, style.ExtendedCurves, st).SizeBySpeed);
                }

                if (life.ColorRG != DefaultWhiteHalf2 || life.ColorBA != DefaultWhiteHalf2)
                    color *= UnpackHalf4(life.ColorRG, life.ColorBA);
                if ((style.Flags & PackFlags.UseColorBySpeed) != 0 && hasExt)
                {
                    float ct = math.saturate((speed - style.ColorSpeedRange.x) / math.max(1e-5f, style.ColorSpeedRange.y - style.ColorSpeedRange.x));
                    color *= BurstParticleSimulator.SampleExtended(ExtendedCurves, style.ExtendedCurves, ct).ColorBySpeed;
                }

                float frame = 0f;
                if ((style.Flags & PackFlags.HasFlipbook) != 0)
                {
                    float startF = math.lerp(style.StartFrameMin, style.StartFrameMax, life.Random);
                    if ((style.Flags & PackFlags.FlipbookFpsMode) != 0)
                        frame = (startF * style.TilesTotal + life.Age * style.FlipbookFps) % style.TilesTotal;
                    else if ((style.Flags & PackFlags.FlipbookSingleRow) != 0)
                    {
                        float rowCols = math.max(1f, style.TilesX);
                        float localF = math.frac(startF + age01 * style.FlipbookCycles) * (rowCols - 1f);
                        frame = style.FlipbookRow * rowCols + localF;
                    }
                    else
                    {
                        frame = math.frac(startF + age01 * style.FlipbookCycles) * (style.TilesTotal - 1f);
                    }
                }

                dst[dstAt] = math.asuint(new float4(worldPos, size));
                dst[dstAt + cap] = SimNoise.PackCompactInstance(color, angle, age01, frame, life.Random);

                float radius = size * 1.42f;
                if (style.Geometry == ParticleGeometry.Mesh)
                {
                    float3 sizeCurve3 = hasExt && (style.Flags & PackFlags.Use3DSizeOverLifetime) != 0
                        ? math.max(float3.zero, ext.Size3D)
                        : new float3((style.Flags & PackFlags.ConstantCurves) != 0
                            ? style.ConstantSize / math.max(1e-6f, style.Scale * style.SizeMultiplier)
                            : math.max(0f, BurstParticleSimulator.Sample(Curves, style.Curves, age01).Size));
                    float3 s3 = Has3DColumns && (style.Flags & PackFlags.Use3DSize) != 0
                        ? Size3D[slot] * sizeCurve3 * style.Scale * style.SizeMultiplier
                        : new float3(size, size, size);
                    radius = math.cmax(math.abs(s3)) * style.Extent;
                    quaternion q = Has3DColumns
                        ? math.mul(style.SimRotation, Rotation3D[slot])
                        : math.mul(style.SimRotation, quaternion.RotateZ(angle));
                    WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 2, q.value);
                    if ((style.Flags & PackFlags.Use3DSize) != 0)
                        WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 3, new float4(s3, 1f));
                }
                else if (style.Geometry == ParticleGeometry.VelocityBillboard)
                {
                    radius = size * 1.42f * math.max(1f, style.StretchLengthScale) + math.length(worldVel) * style.Extent * 0.5f;
                    WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 2, new float4(worldVel, style.Extent));
                    if ((style.Flags & PackFlags.HasStretchLength) != 0)
                        WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 3, new float4(0f, style.Extent, style.StretchLengthScale, 1f));
                }
                else if (style.Geometry == ParticleGeometry.AxialBillboard)
                {
                    WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 2, new float4(style.WorldAxis, 0f));
                }

                if ((style.Flags & PackFlags.UseCustom1) != 0 && hasExt)
                    WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 6, ext.Custom1);
                if ((style.Flags & PackFlags.UseCustom2) != 0 && hasExt)
                    WriteOptionalColumn(dst, dstAt, cap, colCount, in target, 7, ext.Custom2);

                if (size > 0f)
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
