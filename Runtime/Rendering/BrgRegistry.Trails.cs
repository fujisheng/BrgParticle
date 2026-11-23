using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

using BrgParticle;

namespace BrgParticle.Runtime.Rendering
{
    internal unsafe struct DirectStripTarget
    {
        public uint4* HeaderPtr;
        public TrailVertex* VertexPtr;
        public float4* SpheresPtr;
        public int PageCapacity;
        public uint PointDataBytes;
        public int GroupIndex;
    }

    internal sealed partial class BrgRegistry
    {
        // TrailStrip reads _ParticlePacked (index 1, uint4) and _ParticleExtra0 (index 2, float4)
        private static readonly int[] StripColumns = { 1, 2 };
        private readonly List<Group> lockedDirectStripGroups = new List<Group>();
        private Mesh[] stripMeshes;
        private BatchMeshID[] stripMeshIds;

        private readonly struct StripRange
        {
            public readonly int First, Count;
            public readonly BatchMeshID Mesh;

            public StripRange(int first, int count, BatchMeshID mesh)
            {
                First = first;
                Count = count;
                Mesh = mesh;
            }
        }

        private sealed partial class Group
        {
            public List<TrailStrip> Strips;
            public int StripVertexCount;
            public Page StripPage;
            public Material StripMaterial;
            public BatchMaterialID StripMaterialId;
            public bool DirectStripLocked;
            public bool DirectStripUploaded;
            public int DirectStripWrittenVectors;
            public int DirectStripTargetIndex;
        }

        private sealed partial class Page
        {
            public readonly int TrailVertexCapacity;
            public readonly List<StripRange> StripRanges;

            public unsafe int UploadStrips(BrgRegistry owner, List<TrailStrip> strips, NativeArray<TrailVertex> vertices, int totalVertices)
            {
                Span<int> offsets = stackalloc int[ParticleBudget.MaximumPointsPerTrajectory + 1];
                offsets.Clear();
                foreach (var strip in strips)
                    offsets[strip.Count]++;
                StripRanges.Clear();
                int first = 0;
                for (int length = 2; length < offsets.Length; length++)
                {
                    int count = offsets[length];
                    if (count == 0)
                        continue;
                    StripRanges.Add(new StripRange(first, count, owner.GetStripMesh(length)));
                    offsets[length] = first;
                    first += count;
                }

                Count = strips.Count;
                int pointDataVec4 = Header + StripColumns.Length * Capacity;
                uint pointDataBytes = (uint)(pointDataVec4 * 16);
                int vectors = pointDataVec4 + (totalVertices * TrailVertex.Stride + 15) / 16;

                NativeArray<uint4> memory;
                using (TransferMarker.Auto())
                    memory = BeginRingWrite(vectors);
                try
                {
                    using (PackMarker.Auto())
                    {
                        var dstVec = (uint4*)NativeArrayUnsafeUtility.GetUnsafePtr(memory);
                        var destination = (byte*)dstVec + pointDataBytes;
                        var source = (TrailVertex*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(vertices);
                        var spheres = (float4*)NativeArrayUnsafeUtility.GetUnsafePtr(CullingSpheres);

                        int vertex = 0;
                        float3 minimum = new float3(float.PositiveInfinity);
                        float3 maximum = new float3(float.NegativeInfinity);
                        foreach (var strip in strips)
                        {
                            int index = offsets[strip.Count]++;
                            // Exact uint4 strip header: (pointDataBytes, firstPoint, pointCount, 0)
                            dstVec[Header + index] = new uint4(pointDataBytes, (uint)vertex, (uint)strip.Count, 0u);
                            dstVec[Header + Capacity + index] = math.asuint((float4)strip.AxisAndMiter);
                            int bytes = strip.Count * TrailVertex.Stride;
                            UnsafeUtility.MemCpy(destination + vertex * TrailVertex.Stride, source + strip.First, bytes);
                            vertex += strip.Count;
                            float3 center = strip.Bounds.center;
                            spheres[index] = new float4(center, strip.Bounds.extents.magnitude);
                            minimum = math.min(minimum, (float3)strip.Bounds.min);
                            maximum = math.max(maximum, (float3)strip.Bounds.max);
                        }
                        if (strips.Count > 0)
                            Bounds.SetMinMax(minimum, maximum);
                        else
                            Bounds = default;
                    }
                }
                finally
                {
                    using var transfer = TransferMarker.Auto();
                    EndRingWrite(vectors);
                }
                return vectors * 16;
            }
        }

        // Lock a triple-buffered StripPage directly for parallel Burst trail vertex + header packing (ZERO staging copy, ZERO MemCpy!).
        public unsafe bool TryBeginDirectStripUpload(in DrawKey key, int runCapacityHint, int totalVertices,
            int targetIndex, out DirectStripTarget target)
        {
            target = default;
            if (runCapacityHint <= 0 || totalVertices < 2)
                return false;

            var group = ResolveGroup(in key, out bool capacityExceeded);
            if (group == null)
            {
                if (capacityExceeded)
                    droppedDrawInstances += (ulong)Math.Max(1, totalVertices - runCapacityHint);
                return false;
            }

            if (group.StripMaterial == null)
            {
                group.StripMaterial = MakeMaterial(group.Key, trailStrip: true, out _);
                group.StripMaterialId = brg.RegisterMaterial(group.StripMaterial);
            }

            var page = group.StripPage;
            if (page == null || page.Capacity < runCapacityHint || page.TrailVertexCapacity < totalVertices)
            {
                if (page != null)
                    Retire(page, null);
                int instances = PageCapacity(runCapacityHint, group.PageCapacity);
                int points = PageCapacity(totalVertices, 1_048_576);
                page = new Page(this, instances, StripColumns, points);
                group.StripPage = page;
                bufferBytes += page.Bytes;
            }

            int pointDataVec4 = Header + StripColumns.Length * page.Capacity;
            uint pointDataBytes = (uint)(pointDataVec4 * 16);
            int vectors = pointDataVec4 + (totalVertices * TrailVertex.Stride + 15) / 16;

            NativeArray<uint4> memory;
            using (TransferMarker.Auto())
                memory = page.BeginRingWrite(vectors);

            group.DirectStripLocked = true;
            group.DirectStripWrittenVectors = vectors;
            group.DirectStripTargetIndex = targetIndex;
            lockedDirectStripGroups.Add(group);

            var dstVec = (uint4*)NativeArrayUnsafeUtility.GetUnsafePtr(memory);
            target = new DirectStripTarget
            {
                HeaderPtr = dstVec,
                VertexPtr = (TrailVertex*)((byte*)dstVec + pointDataBytes),
                SpheresPtr = (float4*)NativeArrayUnsafeUtility.GetUnsafePtr(page.CullingSpheres),
                PageCapacity = page.Capacity,
                PointDataBytes = pointDataBytes,
                GroupIndex = lockedDirectStripGroups.Count - 1
            };
            return true;
        }

        // Rare overflow recovery: when interior gaps split tracks into more runs than initial PageCapacity,
        // grow StripPage once and re-lock a fresh ring buffer cleanly (zero reads from write-combined GPU memory).
        public unsafe bool RebeginDirectStripGroup(int lockedIndex, int requiredRuns, int totalVertices, out DirectStripTarget target)
        {
            target = default;
            if ((uint)lockedIndex >= (uint)lockedDirectStripGroups.Count)
                return false;

            var group = lockedDirectStripGroups[lockedIndex];
            var oldPage = group.StripPage;
            if (group.DirectStripLocked && oldPage != null)
            {
                using (TransferMarker.Auto())
                    oldPage.EndRingWrite(group.DirectStripWrittenVectors);
                group.DirectStripLocked = false;
            }

            if (oldPage != null)
                Retire(oldPage, null);

            int instances = PageCapacity(requiredRuns, group.PageCapacity);
            int points = PageCapacity(totalVertices, 1_048_576);
            var page = new Page(this, instances, StripColumns, points);
            group.StripPage = page;
            bufferBytes += page.Bytes;

            int pointDataVec4 = Header + StripColumns.Length * page.Capacity;
            uint pointDataBytes = (uint)(pointDataVec4 * 16);
            int vectors = pointDataVec4 + (totalVertices * TrailVertex.Stride + 15) / 16;

            NativeArray<uint4> memory;
            using (TransferMarker.Auto())
                memory = page.BeginRingWrite(vectors);

            group.DirectStripLocked = true;
            group.DirectStripWrittenVectors = vectors;

            var dstVec = (uint4*)NativeArrayUnsafeUtility.GetUnsafePtr(memory);
            target = new DirectStripTarget
            {
                HeaderPtr = dstVec,
                VertexPtr = (TrailVertex*)((byte*)dstVec + pointDataBytes),
                SpheresPtr = (float4*)NativeArrayUnsafeUtility.GetUnsafePtr(page.CullingSpheres),
                PageCapacity = page.Capacity,
                PointDataBytes = pointDataBytes,
                GroupIndex = lockedIndex
            };
            return true;
        }

        public void EndDirectStripUploads(NativeArray<int> writtenRuns, NativeArray<float3> minBounds,
            NativeArray<float3> maxBounds, NativeArray<int> lengthCountsFlat)
        {
            const int lengthStride = ParticleBudget.MaximumPointsPerTrajectory + 1;
            using (TransferMarker.Auto())
            {
                for (int i = 0; i < lockedDirectStripGroups.Count; i++)
                {
                    var group = lockedDirectStripGroups[i];
                    var page = group.StripPage;
                    int tIdx = group.DirectStripTargetIndex;
                    int count = writtenRuns[tIdx];
                    page.Count = count;
                    page.StripRanges.Clear();

                    if (count > 0)
                    {
                        int baseLen = tIdx * lengthStride;
                        int first = 0;
                        for (int len = 2; len < lengthStride; len++)
                        {
                            int c = lengthCountsFlat[baseLen + len];
                            if (c == 0)
                                continue;
                            page.StripRanges.Add(new StripRange(first, c, GetStripMesh(len)));
                            first += c;
                        }
                        page.Bounds.SetMinMax(minBounds[tIdx], maxBounds[tIdx]);
                        group.DirectStripUploaded = true;
                        Include(page.Bounds);
                        indexCapacity += count;
                        commandCapacity += page.StripRanges.Count;
                    }
                    else
                    {
                        page.Bounds = default;
                        group.DirectStripUploaded = false;
                    }

                    if (group.DirectStripLocked)
                    {
                        page.EndRingWrite(group.DirectStripWrittenVectors);
                        uploaded += (ulong)(group.DirectStripWrittenVectors * 16);
                        mappedCount++;
                        group.DirectStripLocked = false;
                    }
                }
            }
            lockedDirectStripGroups.Clear();
        }

        private void GroupStrips(List<TrailStrip> strips)
        {
            ParticleEmitterSettings settings = null;
            Group group = null;
            bool capacityExceeded = false;
            foreach (var strip in strips)
            {
                if (!ReferenceEquals(settings, strip.Settings))
                {
                    settings = strip.Settings;
                    group = ResolveGroup(new DrawKey(settings, ParticleGeometry.Trail), out capacityExceeded);
                    if (group != null)
                        group.Strips ??= new List<TrailStrip>();
                }
                if (group != null)
                {
                    group.Strips.Add(strip);
                    group.StripVertexCount += strip.Count;
                }
                else if (capacityExceeded)
                    droppedDrawInstances += (ulong)(strip.Count - 1);
            }
        }

        private void PublishStrips(Group group, NativeArray<TrailVertex> vertices)
        {
            if (group.StripMaterial == null)
            {
                group.StripMaterial = MakeMaterial(group.Key, trailStrip: true, out _);
                group.StripMaterialId = brg.RegisterMaterial(group.StripMaterial);
            }

            var page = group.StripPage;
            int count = group.Strips.Count;
            if (page == null || page.Capacity < count || page.TrailVertexCapacity < group.StripVertexCount)
            {
                if (page != null)
                    Retire(page, null);
                int instances = PageCapacity(count, group.PageCapacity);
                int points = PageCapacity(group.StripVertexCount, 1_048_576);
                page = new Page(this, instances, StripColumns, points);
                group.StripPage = page;
                bufferBytes += page.Bytes;
            }

            uploaded += (ulong)page.UploadStrips(this, group.Strips, vertices, group.StripVertexCount);
            mappedCount++;
            Include(page.Bounds);
            indexCapacity += count;
            commandCapacity += page.StripRanges.Count;
        }

        private BatchMeshID GetStripMesh(int length)
        {
            if (stripMeshes == null)
            {
                stripMeshes = new Mesh[ParticleBudget.MaximumPointsPerTrajectory + 1];
                stripMeshIds = new BatchMeshID[stripMeshes.Length];
            }
            if (stripMeshes[length] != null)
                return stripMeshIds[length];

            var indices = new int[(length - 1) * 6];
            for (int segment = 0; segment < length - 1; segment++)
            {
                int vertex = segment * 2;
                int index = segment * 6;
                indices[index] = vertex;
                indices[index + 1] = vertex + 3;
                indices[index + 2] = vertex + 2;
                indices[index + 3] = vertex;
                indices[index + 4] = vertex + 1;
                indices[index + 5] = vertex + 3;
            }
            var mesh = new Mesh
            {
                name = "BRG Particle Trail",
                vertices = new Vector3[length * 2],
                triangles = indices,
                bounds = new Bounds(Vector3.zero, Vector3.one)
            };
            mesh.UploadMeshData(true);
            stripMeshes[length] = mesh;
            stripMeshIds[length] = brg.RegisterMesh(mesh);
            return stripMeshIds[length];
        }
    }
}
