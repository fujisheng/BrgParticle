using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;

using BrgParticle;
using BrgParticle.Runtime.Compute;
using BrgParticle.Runtime.Urp;

namespace BrgParticle.Runtime.Rendering
{
    internal sealed partial class BrgRegistry : IParticleComputeDispatch
    {
        private readonly List<Group> gpuGroups = new List<Group>();
        private readonly List<SubMeshDescriptor> gpuMeshes = new List<SubMeshDescriptor>();
        private readonly Dictionary<DrawKey, int> gpuKeys = new Dictionary<DrawKey, int>();
        private ComputeParticleSimulator gpu;
        private BatchID indirectBatch, trailBatch;
        private uint trailGroups;
        private int gpuTrailPointCount;
        private bool trailBatchRegistered;
        private Bounds gpuBounds;
        private bool gpuRelevant;

        private sealed class ComputePassData
        {
            public ComputeParticleSimulator Simulator;
            public ComputeParticleSimulator.View View;
            public int GroupCount;
            public uint TrailGroupMask;
            public bool Stereo;
        }

        public ComputeParticleSimulator GetCompute(ParticleBudget budget)
        {
            if (gpu != null)
                return gpu;
            gpu = new ComputeParticleSimulator(budget);
            gpuTrailPointCount = budget.PointsPerTrajectory;
            var metadata = new NativeArray<MetadataValue>(ComputeParticleSimulator.RenderColumns, Allocator.Temp);
            try
            {
                // Col 0: _ParticlePosSize, Col 1: _ParticlePacked, Col 2: _ParticleExtra0
                for (int i = 0; i < ComputeParticleSimulator.RenderColumns; i++)
                    metadata[i] = new MetadataValue
                    {
                        NameID = PropertyIds[i],
                        Value = 0x80000000u | (uint)((Header + i * gpu.Capacity) * 16)
                    };
                indirectBatch = brg.AddBatch(metadata, gpu.RenderData.bufferHandle);
            }
            finally
            {
                metadata.Dispose();
            }
            RenderPipelineManager.beginCameraRendering += PrepareIndirect;
            ParticleRendererFeature.RegisterCompute(this);
            return gpu;
        }

        public int ReserveGpuGroup(ParticleEmitterSettings settings, ParticleGeometry? shape = null)
        {
            var key = new DrawKey(settings, shape);
            if (gpuKeys.TryGetValue(key, out int group))
                return group;
            if (gpuGroups.Count >= gpu.MaxGroups)
                return -1;
            group = gpuGroups.Count;
            bool indexedTrail = key.Shape == ParticleGeometry.Trail;
            gpuGroups.Add(new Group(this, key, indexedTrail));
            gpuKeys.Add(key, group);
            if (indexedTrail)
            {
                trailGroups |= 1u << group;
                gpuMeshes.Add(stripMeshes[gpuTrailPointCount].GetSubMesh(0));
            }
            else
                gpuMeshes.Add(ResolveMesh(in key).GetSubMesh(key.SubMesh));
            return group;
        }

        public void RegisterGpuTrails(ParticleBudget budget)
        {
            if (trailBatchRegistered)
                return;
            var stream = gpu.EnableTrails(budget);
            var metadata = new NativeArray<MetadataValue>(2, Allocator.Temp);
            try
            {
                // TrailStrip reads _ParticlePacked (index 1, uint4) and _ParticleExtra0 (index 2, float4)
                metadata[0] = new MetadataValue { NameID = PropertyIds[1], Value = 0x80000000u | (uint)(Header * 16) };
                metadata[1] = new MetadataValue { NameID = PropertyIds[2], Value = 0x80000000u | (uint)stream.ExtraOffsetBytes };
                trailBatch = brg.AddBatch(metadata, stream.RenderData.bufferHandle);
                trailBatchRegistered = true;
            }
            finally
            {
                metadata.Dispose();
            }
        }

        public void SetGpuBounds(Bounds bounds, bool relevant)
        {
            gpuBounds = bounds;
            gpuRelevant = relevant;
        }

        private void PrepareIndirect(ScriptableRenderContext context, Camera camera)
        {
            if (gpuRelevant && gpu != null && gpuGroups.Count > 0)
            {
                bool useRenderGraph = ParticleRendererFeature.HasFeature;
                gpu.PrepareView(camera, gpuMeshes, trailGroups, useRenderGraph);
            }
        }

        public void RecordComputePass(RenderGraph graph, Camera camera)
        {
            if (!gpuRelevant || gpu == null || gpuGroups.Count == 0)
                return;
            if (!gpu.TryGetView(camera.GetInstanceID(), out var view) || !view.PendingCull)
                return;

            var argsHandle = graph.ImportBuffer(view.CurrentArgs);
            var visibleHandle = graph.ImportBuffer(view.CurrentVisible);
            var renderDataHandle = graph.ImportBuffer(gpu.RenderData);
            BufferHandle trailDataHandle = default;
            if (gpu.Trails != null)
                trailDataHandle = graph.ImportBuffer(gpu.Trails.RenderData);

            using var builder = graph.AddComputePass<ComputePassData>("BRG Particle Compute", out var data);
            data.Simulator = gpu;
            data.View = view;
            data.GroupCount = gpuGroups.Count;
            data.TrailGroupMask = trailGroups;
            data.Stereo = camera.stereoEnabled;

            builder.UseBuffer(argsHandle, AccessFlags.Write);
            builder.UseBuffer(visibleHandle, AccessFlags.Write);
            builder.UseBuffer(renderDataHandle, gpu.NeedsPack ? AccessFlags.ReadWrite : AccessFlags.Read);
            if (trailDataHandle.IsValid())
                builder.UseBuffer(trailDataHandle, gpu.NeedsPack ? AccessFlags.ReadWrite : AccessFlags.Read);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc(static (ComputePassData pass, ComputeGraphContext ctx) =>
            {
                pass.Simulator.RecordViewCull(ctx.cmd, pass.View, pass.GroupCount, pass.TrailGroupMask, pass.Stereo);
            });
        }

        public void ExecuteComputePass(CommandBuffer cmd, Camera camera)
        {
            if (!gpuRelevant || gpu == null || gpuGroups.Count == 0)
                return;
            if (!gpu.TryGetView(camera.GetInstanceID(), out var view) || !view.PendingCull)
                return;
            gpu.RecordViewCull(cmd, view, gpuGroups.Count, trailGroups, camera.stereoEnabled);
        }

        internal bool TryReadGpuTrailTriangles(Camera camera, out long triangles)
        {
            triangles = 0;
            if (trailGroups == 0 || gpu == null || !gpu.TryGetView(camera.GetInstanceID(), out var view))
                return false;

            var words = new uint[gpuGroups.Count * gpu.ArgsWords];
            view.CurrentArgs.GetData(words, 0, 0, words.Length);
            for (int group = 0; group < gpuGroups.Count; group++)
            {
                if ((trailGroups & (1u << group)) == 0)
                    continue;
                int start = group * gpu.ArgsWords;
                triangles += words[start] / 3L * words[start + 1];
            }
            return true;
        }

        partial void AddIndirectBounds()
        {
            if (gpuRelevant)
                Include(gpuBounds);
        }

        partial void GetIndirectCapacity(BatchCullingContext view, ref int count)
        {
            if (gpuRelevant && view.viewType == BatchCullingViewType.Camera &&
                gpu.TryGetView(view.viewID.GetInstanceID(), out _))
                count = gpuGroups.Count;
        }

        partial void WriteIndirect(BatchCullingContext view, int capacity, ushort split, ref BatchCullingOutputDrawCommands draw)
        {
            if (capacity == 0 || !gpu.TryGetView(view.viewID.GetInstanceID(), out var buffers))
                return;
            unsafe
            {
                var visibleHandle = buffers.CurrentVisible.bufferHandle;
                var argsHandle = buffers.CurrentArgs.bufferHandle;
                for (int i = 0; i < capacity; i++)
                {
                    var group = gpuGroups[i];
                    draw.indirectDrawCommands[i] = new BatchDrawCommandIndirect
                    {
                        batchID = group.Key.Shape == ParticleGeometry.Trail ? trailBatch : indirectBatch,
                        materialID = group.MaterialId,
                        meshID = group.Mesh,
                        topology = gpuMeshes[i].topology,
                        splitVisibilityMask = split,
                        visibleOffset = (uint)(i * gpu.VisibleStride),
                        visibleInstancesBufferHandle = visibleHandle,
                        indirectArgsBufferHandle = argsHandle,
                        indirectArgsBufferOffset = (uint)(i * gpu.ArgsWords * 4)
                    };
                    draw.drawRanges[draw.drawRangeCount++] = new BatchDrawRange
                    {
                        drawCommandsType = BatchDrawCommandType.Indirect,
                        drawCommandsBegin = (uint)i,
                        drawCommandsCount = 1,
                        filterSettings = Filters(group.Key, false)
                    };
                }
                draw.indirectDrawCommandCount = capacity;
            }
        }

        partial void GatherIndirect(ref ParticleStats stats)
        {
            if (gpu == null)
                return;
            stats.ActiveParticles += gpu.ActiveEstimate;
            stats.DroppedParticles += gpu.Dropped;
            stats.DroppedViews += gpu.DroppedViews;
            stats.RenderBufferBytes += gpu.Bytes;
            gpu.Trails?.Gather(ref stats);
            if (gpuRelevant)
                stats.DrawGroups += gpuGroups.Count;
        }

        private void DisposeIndirect()
        {
            ParticleRendererFeature.UnregisterCompute(this);
            RenderPipelineManager.beginCameraRendering -= PrepareIndirect;
            gpu?.Dispose();
            foreach (var group in gpuGroups)
            {
                if (group.OwnsMaterial)
                    DestroyObject(group.Material);
            }
        }
    }
}
