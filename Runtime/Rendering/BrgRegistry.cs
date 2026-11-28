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
using Object = UnityEngine.Object;

using BrgParticle;
using BrgParticle.Runtime.Simulation;
using BrgParticle.Runtime.Compute;
using BrgParticle.Runtime.Urp;

namespace BrgParticle.Runtime.Rendering
{
    internal unsafe struct DirectPageTarget
    {
        public uint4* BufferPtr;
        public float4* SpheresPtr;
        public int PageCapacity;
        public int ColumnCount;
        public int Col0, Col1, Col2, Col3, Col4, Col5;
        public int GroupIndex;
    }

    internal sealed partial class BrgRegistry : IDisposable
    {
        private const int Buckets = 16;
        private const int Header = 4;
        private const int ExpireAfter = 180;
        private const int RingCount = 3;

        private static readonly ProfilerMarker CullingMarker = new ProfilerMarker("BrgParticle Cull");
        private static readonly ProfilerMarker GroupMarker = new ProfilerMarker("BrgParticle Group");
        private static readonly ProfilerMarker PackMarker = new ProfilerMarker("BrgParticle Pack");
        private static readonly ProfilerMarker TransferMarker = new ProfilerMarker("BrgParticle Upload");

        // Standard v2.0 DOTS Instancing property columns:
        // 0: _ParticlePosSize  (float4)
        // 1: _ParticlePacked   (uint4)
        // 2: _ParticleExtra0   (float4)
        // 3: _ParticleExtra1   (float4)
        // 4: _ParticleExtra2   (float4)
        // 5: _ParticleExtra3   (float4)
        // 6: _ParticleCustom1  (float4)
        // 7: _ParticleCustom2  (float4)
        private static readonly int[] PropertyIds = {
            Shader.PropertyToID("_ParticlePosSize"),
            Shader.PropertyToID("_ParticlePacked"),
            Shader.PropertyToID("_ParticleExtra0"),
            Shader.PropertyToID("_ParticleExtra1"),
            Shader.PropertyToID("_ParticleExtra2"),
            Shader.PropertyToID("_ParticleExtra3"),
            Shader.PropertyToID("_ParticleCustom1"),
            Shader.PropertyToID("_ParticleCustom2")
        };

        private static readonly int IdBaseMap = Shader.PropertyToID("_BaseMap");
        private static readonly int IdMainTex = Shader.PropertyToID("_MainTex");
        private static readonly int IdBaseColor = Shader.PropertyToID("_BaseColor");
        private static readonly int IdColor = Shader.PropertyToID("_Color");
        private static readonly int IdCutoff = Shader.PropertyToID("_Cutoff");
        private static readonly int IdSrc = Shader.PropertyToID("_Src");
        private static readonly int IdDst = Shader.PropertyToID("_Dst");
        private static readonly int IdZWrite = Shader.PropertyToID("_ZWrite");
        private static readonly int IdParticleKind = Shader.PropertyToID("_ParticleKind");
        private static readonly int IdRenderAlignment = Shader.PropertyToID("_RenderAlignment");
        private static readonly int IdMeshFlipIsUv = Shader.PropertyToID("_MeshFlipIsUv");
        private static readonly int IdParticleLit = Shader.PropertyToID("_ParticleLit");
        private static readonly int IdSoftDistance = Shader.PropertyToID("_SoftDistance");
        private static readonly int IdTiles = Shader.PropertyToID("_Tiles");
        private static readonly int IdPivotOffset = Shader.PropertyToID("_PivotOffset");
        private static readonly int IdCull = Shader.PropertyToID("_Cull");
        private static readonly int IdCullMode = Shader.PropertyToID("_CullMode");

        private static readonly int[] CompactBillboardColumns = { 0, 1 };
        private static readonly int[] ExtendedColumns = { 0, 1, 2 };
        private static readonly int[] Extended3DColumns = { 0, 1, 2, 3 };
        private static readonly int[] TrailQuadColumns = { 0, 1, 2, 3, 4, 5 };

        internal readonly struct DrawKey : IEquatable<DrawKey>
        {
            public readonly Mesh Mesh;
            public readonly Material Source;
            public readonly ParticleGeometry Shape;
            public readonly ParticleBlend Blend;
            public readonly ParticleRenderAlignment RenderAlignment;
            public readonly int SubMesh, Layer, Priority, TilesX, TilesY;
            public readonly float Soft;
            public readonly Vector3 Pivot;
            public readonly bool Lit, CastShadows, BeforeOit, FlipbookBlend, Needs3D, Custom1, Custom2, TightQuad, MeshFlipIsUv, Hidden;

            public DrawKey(ParticleEmitterSettings profile, ParticleGeometry? shapeOverride = null)
            {
                Shape = shapeOverride ?? profile.Geometry;
                Blend = profile.Blend;
                if (Blend == ParticleBlend.WeightedOit && (!ParticleRendererFeature.HasFeature || !ParticleRendererFeature.WeightedSupported))
                    Blend = ParticleBlend.DepthBuckets;
                if (Blend == ParticleBlend.Distortion && (!ParticleRendererFeature.HasFeature || !ParticleRendererFeature.DistortionSupported))
                    Blend = ParticleBlend.Alpha;
                RenderAlignment = Shape == ParticleGeometry.Trail ? ParticleRenderAlignment.Auto : profile.RenderAlignment;
                MeshFlipIsUv = Shape == ParticleGeometry.Mesh && profile.MeshFlipIsUv;
                Mesh = Shape == ParticleGeometry.Mesh ? profile.Mesh : null;
                SubMesh = Shape == ParticleGeometry.Mesh ? profile.SubMesh : 0;
                Source = Shape == ParticleGeometry.Trail && profile.Trail?.Material != null ? profile.Trail.Material : profile.Material;
                Layer = profile.Layer;
                Priority = profile.RendererPriority;
                TilesX = Shape == ParticleGeometry.Trail ? 1 : profile.TilesX;
                TilesY = Shape == ParticleGeometry.Trail ? 1 : profile.TilesY;
                FlipbookBlend = Shape != ParticleGeometry.Trail && TilesX * TilesY > 1 && profile.FlipbookBlending;
                Soft = profile.SoftDistance;
                Pivot = Shape == ParticleGeometry.Trail ? Vector3.zero : profile.PivotOffset;
                Lit = Shape == ParticleGeometry.Mesh && profile.Lit;
                CastShadows = Shape == ParticleGeometry.Mesh && profile.CastShadows;
                BeforeOit = profile.AdditiveBeforeOit && ParticleRendererFeature.HasFeature;
                Needs3D = Shape == ParticleGeometry.Mesh ||
                          (Shape != ParticleGeometry.Trail && (profile.Use3DStartSize || profile.Use3DSizeOverLifetime)) ||
                          (Shape == ParticleGeometry.VelocityBillboard && Math.Abs(profile.StretchLengthScale - 1f) > 1e-4f);
                Custom1 = Shape != ParticleGeometry.Trail && profile.UseCustomData1;
                Custom2 = Shape != ParticleGeometry.Trail && profile.UseCustomData2;
                TightQuad = Shape != ParticleGeometry.Mesh && Shape != ParticleGeometry.Trail && profile.UseTightQuad;
                Hidden = Shape != ParticleGeometry.Trail && !profile.RenderParticles;
            }

            public bool Equals(DrawKey other) => Mesh == other.Mesh && Source == other.Source && Shape == other.Shape &&
                Blend == other.Blend && RenderAlignment == other.RenderAlignment && MeshFlipIsUv == other.MeshFlipIsUv &&
                SubMesh == other.SubMesh && Layer == other.Layer && Priority == other.Priority &&
                TilesX == other.TilesX && TilesY == other.TilesY && FlipbookBlend == other.FlipbookBlend &&
                Soft.Equals(other.Soft) && Pivot.Equals(other.Pivot) && Lit == other.Lit &&
                CastShadows == other.CastShadows && BeforeOit == other.BeforeOit &&
                Needs3D == other.Needs3D && Custom1 == other.Custom1 && Custom2 == other.Custom2 && TightQuad == other.TightQuad &&
                Hidden == other.Hidden;
            public override bool Equals(object obj) => obj is DrawKey other && Equals(other);
            public override int GetHashCode()
            {
                var hash = new HashCode();
                hash.Add(Mesh); hash.Add(Source); hash.Add(Shape); hash.Add(Blend);
                hash.Add(RenderAlignment); hash.Add(MeshFlipIsUv);
                hash.Add(SubMesh); hash.Add(Layer); hash.Add(Priority); hash.Add(TilesX); hash.Add(TilesY);
                hash.Add(FlipbookBlend); hash.Add(Soft); hash.Add(Pivot); hash.Add(Lit); hash.Add(CastShadows);
                hash.Add(BeforeOit); hash.Add(Needs3D); hash.Add(Custom1); hash.Add(Custom2); hash.Add(TightQuad); hash.Add(Hidden);
                return hash.ToHashCode();
            }
        }

        internal Mesh ResolveMesh(in DrawKey key) =>
            key.Shape == ParticleGeometry.Mesh ? key.Mesh : (key.TightQuad ? tightQuad : quad);

        private sealed partial class Group
        {
            public readonly DrawKey Key;
            public readonly Material Material;
            public readonly bool OwnsMaterial;
            public readonly BatchMeshID Mesh;
            public readonly BatchMaterialID MaterialId;
            public readonly List<int> InstanceIndices = new List<int>();
            public readonly List<Page> Pages = new List<Page>();
            public readonly int[] Columns;
            public readonly int PageCapacity;
            public int LastFrame;
            public Page DirectPage;
            public int DirectCount;
            public bool DirectMappedLocked;
            public int DirectWrittenVectors;

            public Group(BrgRegistry owner, in DrawKey key, bool indexedGpuTrail = false)
            {
                Key = key;
                Columns = BuildColumns(key);
                PageCapacity = 1_048_576;
                Material = MakeMaterial(key, indexedGpuTrail, out OwnsMaterial);
                MaterialId = owner.brg.RegisterMaterial(Material);
                Mesh = indexedGpuTrail ? owner.GetStripMesh(owner.gpuTrailPointCount) : owner.brg.RegisterMesh(owner.ResolveMesh(in key));
            }

            private static int[] BuildColumns(in DrawKey key)
            {
                if (key.Shape == ParticleGeometry.Trail)
                    return TrailQuadColumns;

                int[] baseCols = key.Needs3D
                    ? Extended3DColumns
                    : key.Shape switch
                    {
                        ParticleGeometry.Billboard or ParticleGeometry.HorizontalBillboard or ParticleGeometry.VerticalBillboard => CompactBillboardColumns,
                        _ => ExtendedColumns
                    };
                if (!key.Custom1 && !key.Custom2)
                    return baseCols;
                int extra = (key.Custom1 ? 1 : 0) + (key.Custom2 ? 1 : 0);
                var result = new int[baseCols.Length + extra];
                Array.Copy(baseCols, result, baseCols.Length);
                int idx = baseCols.Length;
                if (key.Custom1) result[idx++] = 6;
                if (key.Custom2) result[idx] = 7;
                return result;
            }
        }

        private sealed partial class Page : IDisposable
        {
            public readonly BatchID[] RingIds = new BatchID[RingCount];
            public readonly GraphicsBuffer[] RingBuffers = new GraphicsBuffer[RingCount];
            public int CurrentRing;
            public bool HasValidUpload;
            public readonly int Capacity;
            public NativeArray<float4> CullingSpheres;
            public int Count;
            public Bounds Bounds;
            public readonly long Bytes;

            public BatchID CurrentBatchId => RingIds[CurrentRing];
            public GraphicsBuffer CurrentBuffer => RingBuffers[CurrentRing];

            public Page(BrgRegistry owner, int capacity, int[] columns, int trailVertexCapacity = 0)
            {
                Capacity = capacity;
                TrailVertexCapacity = trailVertexCapacity;
                if (trailVertexCapacity > 0)
                    StripRanges = new List<StripRange>();
                CullingSpheres = new NativeArray<float4>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                int vectors = Header + capacity * columns.Length + (trailVertexCapacity * TrailVertex.Stride + 15) / 16;
                int bytes = vectors * 16;
                Bytes = (long)bytes * RingCount;

                var metadata = new NativeArray<MetadataValue>(columns.Length, Allocator.Temp);
                try
                {
                    for (int i = 0; i < columns.Length; i++)
                        metadata[i] = new MetadataValue
                        {
                            NameID = PropertyIds[columns[i]],
                            Value = 0x80000000u | (uint)((Header + i * capacity) * 16)
                        };

                    for (int r = 0; r < RingCount; r++)
                    {
                        var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Raw, GraphicsBuffer.UsageFlags.LockBufferForWrite, bytes / 4, 4);
                        var hdr = buffer.LockBufferForWrite<uint4>(0, Header);
                        for (int h = 0; h < Header; h++)
                            hdr[h] = uint4.zero;
                        buffer.UnlockBufferAfterWrite<uint4>(Header);
                        RingBuffers[r] = buffer;
                        RingIds[r] = owner.brg.AddBatch(metadata, buffer.bufferHandle, 0, 0);
                    }
                }
                finally
                {
                    metadata.Dispose();
                }
            }

            public unsafe NativeArray<uint4> BeginRingWrite(int vectorCount)
            {
                CurrentRing = (CurrentRing + 1) % RingCount;
                var memory = RingBuffers[CurrentRing].LockBufferForWrite<uint4>(0, vectorCount);
                for (int h = 0; h < Header; h++)
                    memory[h] = uint4.zero;
                return memory;
            }

            public void EndRingWrite(int vectorCount)
            {
                RingBuffers[CurrentRing].UnlockBufferAfterWrite<uint4>(vectorCount);
                HasValidUpload = true;
            }

            public unsafe int UploadInstances(Group group, List<RenderInstance> instances, int offset, int count, bool linearColorSpace)
            {
                Count = count;
                int vectors = Header + (group.Columns.Length - 1) * Capacity + count;
                NativeArray<uint4> memory;
                using (TransferMarker.Auto())
                    memory = BeginRingWrite(vectors);
                try
                {
                    using (PackMarker.Auto())
                    {
                        float3 minimum = new float3(float.PositiveInfinity);
                        float3 maximum = new float3(float.NegativeInfinity);
                        var cols = group.Columns;
                        var dst = (uint4*)NativeArrayUnsafeUtility.GetUnsafePtr(memory);
                        var spheres = (float4*)NativeArrayUnsafeUtility.GetUnsafePtr(CullingSpheres);

                        for (int i = 0; i < count; i++)
                        {
                            var inst = instances[group.InstanceIndices[offset + i]];
                            var sample = inst.Sample;
                            bool applyLinear = linearColorSpace && (inst.Settings == null || inst.Settings.ApplyActiveColorSpace);
                            float radius = sample.Radius;
                            float3 center = sample.Center;
                            spheres[i] = new float4(center, radius);
                            minimum = math.min(minimum, center - radius);
                            maximum = math.max(maximum, center + radius);

                            int at = Header + i;
                            if (sample.Geometry == ParticleGeometry.Trail)
                            {
                                float4 c0 = (float4)sample.Color;
                                float4 c1 = (float4)sample.EndColor;
                                if (applyLinear)
                                {
                                    c0 = SimNoise.SrgbToLinearPreserveHdr(c0);
                                    c1 = SimNoise.SrgbToLinearPreserveHdr(c1);
                                }
                                dst[at] = math.asuint((float4)sample.Start);
                                dst[at + Capacity] = SimNoise.PackTrailQuadColors(c0, c1);
                                dst[at + 2 * Capacity] = math.asuint((float4)sample.End);
                                dst[at + 3 * Capacity] = math.asuint((float4)sample.TangentA);
                                dst[at + 4 * Capacity] = math.asuint((float4)sample.TangentB);
                                dst[at + 5 * Capacity] = math.asuint((float4)sample.Extra);
                            }
                            else
                            {
                                float age = sample.Extra.y;
                                float frame = group.Key.TilesX * group.Key.TilesY > 1
                                    ? math.clamp(age, 0f, 1f - 1e-5f) * (group.Key.TilesX * group.Key.TilesY)
                                    : 0f;
                                float4 col = (float4)sample.Color;
                                if (applyLinear)
                                    col = SimNoise.SrgbToLinearPreserveHdr(col);
                                dst[at] = math.asuint((float4)sample.Start);
                                dst[at + Capacity] = SimNoise.PackCompactInstance(col, sample.Extra.x, age, frame, sample.Extra.w);
                                for (int colIdx = 2; colIdx < cols.Length; colIdx++)
                                {
                                    int colId = cols[colIdx];
                                    float4 val = colId switch
                                    {
                                        2 => sample.Geometry == ParticleGeometry.Mesh ? (float4)sample.TangentA :
                                             sample.Geometry == ParticleGeometry.AxialBillboard ? (float4)sample.TangentB : (float4)sample.End,
                                        _ => float4.zero
                                    };
                                    dst[at + colIdx * Capacity] = math.asuint(val);
                                }
                            }
                        }
                        if (count > 0)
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

            public void RemoveBatches(BatchRendererGroup brg)
            {
                for (int r = 0; r < RingCount; r++)
                    brg.RemoveBatch(RingIds[r]);
            }

            public void Dispose()
            {
                if (CullingSpheres.IsCreated)
                    CullingSpheres.Dispose();
                for (int r = 0; r < RingCount; r++)
                    RingBuffers[r]?.Dispose();
            }
        }

        private readonly struct Retired
        {
            public readonly Page Page;
            public readonly Group Group;
            public readonly int Frame;
            public Retired(Page page, Group group, int frame)
            {
                Page = page;
                Group = group;
                Frame = frame;
            }
        }

        // Unmanaged snapshots consumed by asynchronous Burst DirectCullJob.
        private unsafe struct GroupCullMeta
        {
            public BatchMaterialID MaterialId;
            public BatchMeshID MeshId;
            public BatchMaterialID StripMaterialId;
            public ushort SubMesh;
            public byte Blend;
            public byte Layer;
            public int Priority;
            public byte Lit;
            public byte CastShadows;
            public int PageStart;
            public int PageCount;
            public int StripPageIndex;
        }

        private unsafe struct PageCullMeta
        {
            public BatchID BatchId;
            public float4* Spheres;
            public float3 BoundsCenter;
            public float3 BoundsExtents;
            public int Count;
        }

        private unsafe struct StripPageCullMeta
        {
            public BatchID BatchId;
            public float4* Spheres;
            public float3 BoundsCenter;
            public float3 BoundsExtents;
            public int RangeStart;
            public int RangeCount;
        }

        private struct StripRangeMeta
        {
            public int First;
            public int Count;
            public BatchMeshID MeshId;
        }

        private static readonly HashSet<int> PreviewViews = new HashSet<int>();
        private int previewView;
        private int contextDepth;
        public bool InRenderContext => contextDepth > 0;
        private readonly BatchRendererGroup brg;
        private readonly Mesh quad, tightQuad;
        private readonly int maximumGroups;
        private readonly Dictionary<DrawKey, Group> groups = new Dictionary<DrawKey, Group>();
        private readonly List<Group> active = new List<Group>();
        private readonly List<DrawKey> expired = new List<DrawKey>();
        private readonly List<Retired> retired = new List<Retired>();
        private readonly List<Group> lockedDirectGroups = new List<Group>();
        private readonly object sync = new object();

        // Snapshot arrays read by async Burst OnPerformCulling job.
        private NativeList<GroupCullMeta> cullGroups;
        private NativeList<PageCullMeta> cullPages;
        private NativeList<StripPageCullMeta> cullStripPages;
        private NativeList<StripRangeMeta> cullStripRanges;
        private JobHandle lastCullHandle;

        private bool disposed, castsShadows, linearColorSpace;
        private int frame, indexCapacity, commandCapacity, sortingCapacity;
        private long bufferBytes;
        private ulong uploaded, mappedCount, droppedDrawInstances;
        private Bounds aggregate;
        private bool includesBounds;

        public BrgRegistry(ParticleBudget budget)
        {
            maximumGroups = budget.DrawGroups;
            quad = new Mesh
            {
                name = "BRG Particle Quad",
                vertices = new[] { new Vector3(-.5f, -.5f), new Vector3(.5f, -.5f), new Vector3(.5f, .5f), new Vector3(-.5f, .5f) },
                uv = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) },
                triangles = new[] { 0, 2, 1, 0, 3, 2 }
            };
            quad.UploadMeshData(true);

            // Chamfered 8-vertex tight octagon quad (~21% less transparent corner overdraw on mobile TBDR).
            const float c = 0.25f;
            tightQuad = new Mesh
            {
                name = "BRG Particle Tight Octagon",
                vertices = new[]
                {
                    new Vector3(-c, -.5f), new Vector3(c, -.5f),
                    new Vector3(.5f, -c),  new Vector3(.5f, c),
                    new Vector3(c, .5f),   new Vector3(-c, .5f),
                    new Vector3(-.5f, c),  new Vector3(-.5f, -c)
                },
                uv = new[]
                {
                    new Vector2(.5f - c, 0), new Vector2(.5f + c, 0),
                    new Vector2(1, .5f - c), new Vector2(1, .5f + c),
                    new Vector2(.5f + c, 1), new Vector2(.5f - c, 1),
                    new Vector2(0, .5f + c), new Vector2(0, .5f - c)
                },
                triangles = new[]
                {
                    0, 2, 1, 0, 3, 2, 0, 4, 3, 0, 5, 4, 0, 6, 5, 0, 7, 6
                }
            };
            tightQuad.UploadMeshData(true);

            cullGroups = new NativeList<GroupCullMeta>(64, Allocator.Persistent);
            cullPages = new NativeList<PageCullMeta>(128, Allocator.Persistent);
            cullStripPages = new NativeList<StripPageCullMeta>(32, Allocator.Persistent);
            cullStripRanges = new NativeList<StripRangeMeta>(64, Allocator.Persistent);
            linearColorSpace = QualitySettings.activeColorSpace == ColorSpace.Linear;

            brg = new BatchRendererGroup(OnPerformCulling, IntPtr.Zero);
            brg.SetEnabledViewTypes(new[] { BatchCullingViewType.Camera });
            RenderPipelineManager.beginContextRendering += OnBeginContext;
            RenderPipelineManager.endContextRendering += OnEndContext;
        }

        private static bool IsCustomBrgMaterial(Material source, in DrawKey key, bool trailStrip)
        {
            if (source == null || source.shader == null)
                return false;
            if (trailStrip && !string.Equals(source.GetTag("BrgTrailStrip", false), "True", StringComparison.OrdinalIgnoreCase))
                return false;
            bool isBrg = string.Equals(source.GetTag("BrgParticle", false), "True", StringComparison.OrdinalIgnoreCase) ||
                         source.HasProperty(PropertyIds[0]) || source.HasProperty(PropertyIds[1]);
            if (!isBrg)
                return false;
            // Verify custom shader provides required custom pass LightMode when OIT/Distortion/Under is active.
            if (key.Blend == ParticleBlend.WeightedOit && source.FindPass("BrgParticleOit") < 0)
                return false;
            if (key.Blend == ParticleBlend.Distortion && source.FindPass("BrgParticleDistortion") < 0)
                return false;
            if (key.Blend == ParticleBlend.Additive && key.BeforeOit && source.FindPass("BrgParticleUnder") < 0)
                return false;
            return true;
        }

        private static Material MakeMaterial(in DrawKey key, bool trailStrip, out bool ownsMaterial)
        {
            // Preserve custom hand-written HLSL / Uber materials directly!
            if (IsCustomBrgMaterial(key.Source, in key, trailStrip))
            {
                var custom = new Material(key.Source)
                {
                    name = key.Source.name + " (BRG)",
                    enableInstancing = true,
                    hideFlags = HideFlags.HideAndDontSave
                };
                if (custom.HasProperty(IdParticleKind)) custom.SetFloat(IdParticleKind, (int)key.Shape);
                if (custom.HasProperty(IdRenderAlignment)) custom.SetFloat(IdRenderAlignment, (int)key.RenderAlignment);
                if (custom.HasProperty(IdMeshFlipIsUv)) custom.SetFloat(IdMeshFlipIsUv, key.MeshFlipIsUv ? 1f : 0f);
                if (trailStrip)
                {
                    custom.EnableKeyword("BRGPARTICLE_TRAIL_STRIP");
                    if (custom.HasProperty(IdCull)) custom.SetFloat(IdCull, 0f);
                }
                else
                    custom.DisableKeyword("BRGPARTICLE_TRAIL_STRIP");
                if (key.Shape != ParticleGeometry.Billboard || key.Needs3D ||
                    (key.RenderAlignment != ParticleRenderAlignment.Auto && key.RenderAlignment != ParticleRenderAlignment.View))
                    custom.EnableKeyword("BRGPARTICLE_GEOM_EXTENDED");
                else
                    custom.DisableKeyword("BRGPARTICLE_GEOM_EXTENDED");
                if (custom.HasProperty(IdTiles)) custom.SetVector(IdTiles, new Vector4(key.TilesX, key.TilesY, 0, 0));
                if (custom.HasProperty(IdPivotOffset)) custom.SetVector(IdPivotOffset, key.Pivot);
                if (custom.HasProperty(IdSoftDistance) && key.Soft > 0)
                {
                    custom.SetFloat(IdSoftDistance, key.Soft);
                    custom.EnableKeyword("_SOFTPARTICLES_ON");
                }
                if (key.FlipbookBlend) custom.EnableKeyword("_FLIPBOOKBLENDING_ON");
                if (key.Blend == ParticleBlend.AlphaClip) custom.EnableKeyword("_ALPHATEST_ON");
                if (key.Lit)
                {
                    if (custom.HasProperty(IdParticleLit)) custom.SetFloat(IdParticleLit, 1f);
                    custom.EnableKeyword("BRGPARTICLE_LIT");
                }
                ownsMaterial = true;
                return custom;
            }

            ownsMaterial = true;
            bool forwardStrip = trailStrip && key.Blend == ParticleBlend.Additive && !key.BeforeOit;
            string resource = forwardStrip ? "BrgParticle/TrailStrip" : key.Blend switch
            {
                ParticleBlend.WeightedOit => "BrgParticle/ParticleOit",
                ParticleBlend.Distortion => "BrgParticle/ParticleDistortion",
                ParticleBlend.Additive when key.BeforeOit => "BrgParticle/ParticleUnder",
                _ => "BrgParticle/Particle"
            };
            var shader = Resources.Load<Shader>(resource) ?? Resources.Load<Shader>("BrgParticle/Particle");
            var material = new Material(shader) { name = "BRG particle material", enableInstancing = true, hideFlags = HideFlags.HideAndDontSave };
            if (trailStrip && !forwardStrip)
                material.EnableKeyword("BRGPARTICLE_TRAIL_STRIP");

            bool opaque = key.Blend == ParticleBlend.Opaque;
            bool clip = key.Blend == ParticleBlend.AlphaClip;
            if (clip)
                material.EnableKeyword("_ALPHATEST_ON");
            if (key.FlipbookBlend)
                material.EnableKeyword("_FLIPBOOKBLENDING_ON");
            if (key.Soft > 0)
                material.EnableKeyword("_SOFTPARTICLES_ON");
            if (key.Lit)
                material.EnableKeyword("BRGPARTICLE_LIT");

            // Compact billboard fast shader path for ALL single-tile, non-soft, unlit facing billboards (Additive, Alpha, DepthBuckets, SceneSortedAlpha, AlphaClip)!
            if (!trailStrip && key.Shape == ParticleGeometry.Billboard &&
                (key.RenderAlignment == ParticleRenderAlignment.Auto || key.RenderAlignment == ParticleRenderAlignment.View) &&
                !key.Needs3D && !opaque && key.Blend != ParticleBlend.WeightedOit && key.Blend != ParticleBlend.Distortion &&
                key.Soft == 0 && !key.Lit && key.TilesX == 1 && key.TilesY == 1)
                material.EnableKeyword("BRGPARTICLE_COMPACT_BILLBOARD");

            if (key.Source != null)
            {
                int texId = (key.Source.HasProperty(IdBaseMap) && key.Source.GetTexture(IdBaseMap) != null)
                    ? IdBaseMap
                    : (key.Source.HasProperty(IdMainTex) ? IdMainTex : IdBaseMap);
                if (key.Source.HasProperty(texId))
                {
                    material.SetTexture(IdBaseMap, key.Source.GetTexture(texId));
                    material.SetTextureScale(IdBaseMap, key.Source.GetTextureScale(texId));
                    material.SetTextureOffset(IdBaseMap, key.Source.GetTextureOffset(texId));
                }
                if (key.Source.HasProperty(IdBaseColor))
                    material.SetColor(IdBaseColor, key.Source.GetColor(IdBaseColor));
                else if (key.Source.HasProperty(IdColor))
                    material.SetColor(IdBaseColor, key.Source.GetColor(IdColor));
                if (material.HasProperty(IdCull))
                {
                    if (trailStrip)
                        material.SetFloat(IdCull, 0f);
                    else if (key.Source.HasProperty(IdCull))
                        material.SetFloat(IdCull, key.Source.GetFloat(IdCull));
                    else if (key.Source.HasProperty(IdCullMode))
                        material.SetFloat(IdCull, key.Source.GetFloat(IdCullMode));
                }
            }
            material.SetFloat(IdSrc, (float)(clip || opaque ? BlendMode.One : BlendMode.SrcAlpha));
            material.SetFloat(IdDst, (float)(clip || opaque ? BlendMode.Zero : key.Blend == ParticleBlend.Additive
                ? BlendMode.One : BlendMode.OneMinusSrcAlpha));
            material.SetFloat(IdZWrite, clip || opaque ? 1 : 0);
            material.SetFloat(IdCutoff, clip ? (key.Source != null && key.Source.HasProperty(IdCutoff) ? key.Source.GetFloat(IdCutoff) : .5f) : 0.5f);
            material.SetFloat(IdParticleKind, (int)key.Shape);
            if (material.HasProperty(IdRenderAlignment)) material.SetFloat(IdRenderAlignment, (int)key.RenderAlignment);
            if (material.HasProperty(IdMeshFlipIsUv)) material.SetFloat(IdMeshFlipIsUv, key.MeshFlipIsUv ? 1f : 0f);
            material.SetFloat(IdParticleLit, key.Lit ? 1 : 0);
            material.SetFloat(IdSoftDistance, key.Soft);
            material.SetVector(IdTiles, new Vector4(key.TilesX, key.TilesY, 0, 0));
            material.SetVector(IdPivotOffset, key.Pivot);
            material.renderQueue = opaque ? (int)RenderQueue.Geometry : clip ? (int)RenderQueue.AlphaTest :
                key.Source != null && key.Source.renderQueue > (int)RenderQueue.GeometryLast
                    ? key.Source.renderQueue : (int)RenderQueue.Transparent;
            return material;
        }

        // Phase 1 of Publish: prepare frame, collect retired, reset per-frame active lists.
        public void BeginFrame()
        {
#if UNITY_EDITOR
            linearColorSpace = QualitySettings.activeColorSpace == ColorSpace.Linear;
#endif
            lock (sync)
            {
                lastCullHandle.Complete();
                frame++;
                CollectRetired();
                foreach (var group in active)
                {
                    group.InstanceIndices.Clear();
                    group.Strips?.Clear();
                    group.StripVertexCount = 0;
                    group.DirectCount = 0;
                    group.DirectMappedLocked = false;
                    group.DirectStripLocked = false;
                    group.DirectStripUploaded = false;
                }
                active.Clear();
                lockedDirectGroups.Clear();
                lockedDirectStripGroups.Clear();
                indexCapacity = commandCapacity = sortingCapacity = 0;
                includesBounds = false;
            }
        }

        // Lock a triple-buffered ring slot for direct Burst parallel packing (ZERO staging copy, ZERO SetData!).
        // Returns false if skipped due to static dirty optimization (existing ring buffer reused intact!) or budget cap.
        public unsafe bool TryBeginDirectGroupUpload(in DrawKey key, int count, bool dirty,
            out DirectPageTarget target, out bool reusedStatic)
        {
            target = default;
            reusedStatic = false;
            if (count <= 0)
                return false;

            var group = ResolveGroup(in key, out bool capacityExceeded);
            if (group == null)
            {
                if (capacityExceeded)
                    droppedDrawInstances += (ulong)count;
                return false;
            }

            if (group.Pages.Count == 0)
            {
                var created = CreatePage(group, count);
                group.Pages.Add(created);
            }
            else if (group.Pages[0].Capacity < count)
            {
                Retire(group.Pages[0], null);
                group.Pages[0] = CreatePage(group, count);
            }

            var page = group.Pages[0];
            group.DirectPage = page;
            group.DirectCount = count;

            // Static/stationary dirty skip: reuse existing uploaded ring buffer with 0 bytes uploaded!
            if (!dirty && page.HasValidUpload && page.Count == count)
            {
                reusedStatic = true;
                return false;
            }

            page.Count = count;
            int vectors = Header + (group.Columns.Length - 1) * page.Capacity + count;
            NativeArray<uint4> memory;
            using (TransferMarker.Auto())
                memory = page.BeginRingWrite(vectors);

            group.DirectMappedLocked = true;
            group.DirectWrittenVectors = vectors;
            lockedDirectGroups.Add(group);

            var cols = group.Columns;
            target = new DirectPageTarget
            {
                BufferPtr = (uint4*)NativeArrayUnsafeUtility.GetUnsafePtr(memory),
                SpheresPtr = (float4*)NativeArrayUnsafeUtility.GetUnsafePtr(page.CullingSpheres),
                PageCapacity = page.Capacity,
                ColumnCount = cols.Length,
                Col0 = cols.Length > 0 ? cols[0] : -1,
                Col1 = cols.Length > 1 ? cols[1] : -1,
                Col2 = cols.Length > 2 ? cols[2] : -1,
                Col3 = cols.Length > 3 ? cols[3] : -1,
                Col4 = cols.Length > 4 ? cols[4] : -1,
                Col5 = cols.Length > 5 ? cols[5] : -1,
                GroupIndex = lockedDirectGroups.Count - 1
            };
            return true;
        }

        public void EndDirectGroupUploads(NativeArray<float3> minBounds, NativeArray<float3> maxBounds, NativeArray<int> writtenCounts)
        {
            using (TransferMarker.Auto())
            {
                for (int i = 0; i < lockedDirectGroups.Count; i++)
                {
                    var group = lockedDirectGroups[i];
                    var page = group.DirectPage;
                    page.Count = writtenCounts[i];
                    if (page.Count > 0)
                        page.Bounds.SetMinMax(minBounds[i], maxBounds[i]);
                    else
                        page.Bounds = default;
                    page.EndRingWrite(group.DirectWrittenVectors);
                    uploaded += (ulong)(group.DirectWrittenVectors * 16);
                    mappedCount++;
                    group.DirectMappedLocked = false;
                }
            }
            lockedDirectGroups.Clear();
        }

        // Complete frame publication: upload any remaining RenderInstance items (baked playback / fallback) + trail strips,
        // and build unmanaged cull snapshots for async Burst OnPerformCulling.
        public unsafe void EndFrame(List<RenderInstance> fallbackInstances, List<TrailStrip> strips, NativeList<TrailVertex> trailVertices)
        {
            lock (sync)
            {
                using (GroupMarker.Auto())
                {
                    ParticleEmitterSettings settings = null;
                    ParticleGeometry shape = default;
                    Group group = null;
                    bool capacityExceeded = false;
                    for (int index = 0; index < fallbackInstances.Count; index++)
                    {
                        var instance = fallbackInstances[index];
                        if (instance.Sample.Start.w <= 0 && instance.Sample.Geometry != ParticleGeometry.Trail)
                            continue;
                        if (!ReferenceEquals(settings, instance.Settings) || shape != instance.Sample.Geometry)
                        {
                            settings = instance.Settings;
                            shape = instance.Sample.Geometry;
                            group = ResolveGroup(new DrawKey(settings, shape), out capacityExceeded);
                        }
                        if (group != null)
                            group.InstanceIndices.Add(index);
                        else if (capacityExceeded)
                            droppedDrawInstances++;
                    }
                    GroupStrips(strips);
                }

                bool hasShadows = false;
                cullGroups.Clear();
                cullPages.Clear();
                cullStripPages.Clear();
                cullStripRanges.Clear();

                foreach (var group in active)
                {
                    hasShadows |= group.Key.CastShadows;
                    int pageStart = cullPages.Length;

                    // 1) Direct Burst packed page (already uploaded in ring buffer!)
                    if (group.DirectCount > 0 && group.DirectPage != null)
                    {
                        var page = group.DirectPage;
                        if (page.Count > 0)
                        {
                            Include(page.Bounds);
                            indexCapacity += page.Count;
                            if (group.Key.Blend == ParticleBlend.SceneSortedAlpha)
                                commandCapacity += 1;
                            else
                                commandCapacity += group.Key.Blend == ParticleBlend.DepthBuckets ? Buckets : 1;

                            cullPages.Add(new PageCullMeta
                            {
                                BatchId = page.CurrentBatchId,
                                Spheres = (float4*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(page.CullingSpheres),
                                BoundsCenter = page.Bounds.center,
                                BoundsExtents = page.Bounds.extents,
                                Count = page.Count
                            });
                        }
                    }

                    // 2) Fallback RenderInstance items (baked playback / non-strip quad trails)
                    int fallbackOffset = group.DirectCount > 0 ? 1 : 0;
                    int fallbackCount = group.InstanceIndices.Count;
                    int fallbackPages = (fallbackCount + group.PageCapacity - 1) / group.PageCapacity;
                    for (int i = 0; i < fallbackPages; i++)
                    {
                        int pageSlot = fallbackOffset + i;
                        int start = i * group.PageCapacity;
                        int instancesOnPage = Math.Min(fallbackCount - start, group.PageCapacity);
                        Page page;
                        if (pageSlot >= group.Pages.Count)
                        {
                            page = CreatePage(group, instancesOnPage);
                            group.Pages.Add(page);
                        }
                        else if (group.Pages[pageSlot].Capacity < instancesOnPage)
                        {
                            Retire(group.Pages[pageSlot], null);
                            page = CreatePage(group, instancesOnPage);
                            group.Pages[pageSlot] = page;
                        }
                        else
                        {
                            page = group.Pages[pageSlot];
                        }
                        uploaded += (ulong)page.UploadInstances(group, fallbackInstances, start, instancesOnPage, linearColorSpace);
                        mappedCount++;
                        if (page.Count > 0)
                        {
                            Include(page.Bounds);
                            indexCapacity += instancesOnPage;
                            if (group.Key.Blend == ParticleBlend.SceneSortedAlpha)
                                commandCapacity += 1;
                            else
                                commandCapacity += group.Key.Blend == ParticleBlend.DepthBuckets ? Buckets : 1;

                            cullPages.Add(new PageCullMeta
                            {
                                BatchId = page.CurrentBatchId,
                                Spheres = (float4*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(page.CullingSpheres),
                                BoundsCenter = page.Bounds.center,
                                BoundsExtents = page.Bounds.extents,
                                Count = page.Count
                            });
                        }
                    }
                    for (int i = fallbackOffset + fallbackPages; i < group.Pages.Count; i++)
                        group.Pages[i].Count = 0;

                    // 3) Trail strips (either already direct-uploaded to GPU ring, or fallback via PublishStrips!)
                    int stripPageIndex = -1;
                    if (group.DirectStripUploaded || group.StripVertexCount != 0)
                    {
                        if (!group.DirectStripUploaded)
                            PublishStrips(group, trailVertices.AsArray());
                        var sp = group.StripPage;
                        if (sp != null && sp.Count > 0)
                        {
                            int rangeStart = cullStripRanges.Length;
                            for (int r = 0; r < sp.StripRanges.Count; r++)
                            {
                                var sr = sp.StripRanges[r];
                                cullStripRanges.Add(new StripRangeMeta { First = sr.First, Count = sr.Count, MeshId = sr.Mesh });
                            }
                            stripPageIndex = cullStripPages.Length;
                            cullStripPages.Add(new StripPageCullMeta
                            {
                                BatchId = sp.CurrentBatchId,
                                Spheres = (float4*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(sp.CullingSpheres),
                                BoundsCenter = sp.Bounds.center,
                                BoundsExtents = sp.Bounds.extents,
                                RangeStart = rangeStart,
                                RangeCount = sp.StripRanges.Count
                            });
                        }
                    }

                    int pageCount = cullPages.Length - pageStart;
                    if (pageCount > 0 || stripPageIndex >= 0)
                    {
                        cullGroups.Add(new GroupCullMeta
                        {
                            MaterialId = group.MaterialId,
                            MeshId = group.Mesh,
                            StripMaterialId = group.StripMaterialId,
                            SubMesh = (ushort)group.Key.SubMesh,
                            Blend = (byte)group.Key.Blend,
                            Layer = (byte)group.Key.Layer,
                            Priority = group.Key.Priority,
                            Lit = group.Key.Lit ? (byte)1 : (byte)0,
                            CastShadows = group.Key.CastShadows ? (byte)1 : (byte)0,
                            PageStart = pageStart,
                            PageCount = pageCount,
                            StripPageIndex = stripPageIndex
                        });
                    }
                }

                if (hasShadows != castsShadows)
                {
                    castsShadows = hasShadows;
                    brg.SetEnabledViewTypes(castsShadows
                        ? new[] { BatchCullingViewType.Camera, BatchCullingViewType.Light }
                        : new[] { BatchCullingViewType.Camera });
                }
                AddIndirectBounds();
                ParticlePassDemand demand = ParticlePassDemand.None;
                foreach (var group in active)
                    demand |= RequiredPasses(group.Key);
                if (gpuRelevant)
                    foreach (var group in gpuGroups)
                        demand |= RequiredPasses(group.Key);
                ParticleRendererFeature.RegisterDemand(this, demand);
                brg.SetGlobalBounds(includesBounds ? aggregate : new Bounds(Vector3.zero, Vector3.zero));

                if ((frame & 31) == 0)
                {
                    expired.Clear();
                    foreach (var pair in groups)
                        if (frame - pair.Value.LastFrame > ExpireAfter)
                            expired.Add(pair.Key);
                    foreach (var key in expired)
                    {
                        var group = groups[key];
                        foreach (var page in group.Pages)
                            Retire(page, null);
                        if (group.StripPage != null)
                            Retire(group.StripPage, null);
                        Retire(null, group);
                        groups.Remove(key);
                    }
                }
            }
        }

        private Group ResolveGroup(in DrawKey key, out bool capacityExceeded)
        {
            capacityExceeded = false;
            if (ResolveMesh(in key) == null)
                return null;
            if (!groups.TryGetValue(key, out var group))
            {
                if (groups.Count >= maximumGroups)
                {
                    capacityExceeded = true;
                    return null;
                }
                group = new Group(this, key);
                groups.Add(key, group);
            }
            if (group.LastFrame != frame)
            {
                group.LastFrame = frame;
                active.Add(group);
            }
            return group;
        }

        private static ParticlePassDemand RequiredPasses(in DrawKey key) => key.Blend switch
        {
            ParticleBlend.WeightedOit => ParticlePassDemand.Weighted,
            ParticleBlend.Distortion => ParticlePassDemand.Distort,
            ParticleBlend.Additive when key.BeforeOit => ParticlePassDemand.Under,
            _ => ParticlePassDemand.None
        };

        private void Include(Bounds bounds)
        {
            if (!includesBounds)
            {
                aggregate = bounds;
                includesBounds = true;
            }
            else
                aggregate.Encapsulate(bounds);
        }

        private Page CreatePage(Group group, int count)
        {
            var page = new Page(this, PageCapacity(count, group.PageCapacity), group.Columns);
            bufferBytes += page.Bytes;
            return page;
        }

        private int PageCapacity(int count, int limit)
        {
            int capacity = Mathf.NextPowerOfTwo(Mathf.Max(16, count));
            capacity = Math.Min(capacity, count + Math.Max(16, count / 4));
            return Math.Min(limit, capacity);
        }

        private void OnBeginContext(ScriptableRenderContext context, List<Camera> cameras) => contextDepth++;

        private void OnEndContext(ScriptableRenderContext context, List<Camera> cameras) =>
            contextDepth = Math.Max(0, contextDepth - 1);

        private void Retire(Page page, Group group) => retired.Add(new Retired(page, group, frame));

        private void CollectRetired()
        {
            for (int i = retired.Count - 1; i >= 0; i--)
            {
                var old = retired[i];
                if (frame - old.Frame < RingCount + 1)
                    continue;
                if (old.Page != null)
                {
                    old.Page.RemoveBatches(brg);
                    old.Page.Dispose();
                    bufferBytes -= old.Page.Bytes;
                }
                if (old.Group != null)
                {
                    brg.UnregisterMaterial(old.Group.MaterialId);
                    brg.UnregisterMesh(old.Group.Mesh);
                    if (old.Group.OwnsMaterial)
                        DestroyObject(old.Group.Material);
                    if (old.Group.StripMaterial != null)
                    {
                        brg.UnregisterMaterial(old.Group.StripMaterialId);
                        DestroyObject(old.Group.StripMaterial);
                    }
                }
                retired.RemoveAt(i);
            }
        }

        public void RestrictPreview(Camera camera)
        {
            if (previewView != 0)
                PreviewViews.Remove(previewView);
            previewView = camera != null ? camera.GetInstanceID() : 0;
            if (previewView != 0)
                PreviewViews.Add(previewView);
        }

        private const int ParallelCullThreshold = 4096;
        private const int ParallelCullChunkSize = 2048;

        private unsafe struct PlanePack
        {
            public const int MaxInline = 12;
            public fixed float Nx[MaxInline];
            public fixed float Ny[MaxInline];
            public fixed float Nz[MaxInline];
            public fixed float D[MaxInline];
            public int InlineCount;
            public int TotalCount;

            public static PlanePack Create(NativeArray<Plane> planes)
            {
                PlanePack pack = default;
                int total = planes.Length;
                int inlineCount = math.min(total, MaxInline);
                pack.TotalCount = total;
                pack.InlineCount = inlineCount;
                for (int i = 0; i < inlineCount; i++)
                {
                    var p = planes[i];
                    float3 n = p.normal;
                    pack.Nx[i] = n.x;
                    pack.Ny[i] = n.y;
                    pack.Nz[i] = n.z;
                    pack.D[i] = p.distance;
                }
                return pack;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int BoxVisibility(float3 center, float3 extents, NativeArray<Plane> planes)
            {
                int result = 2;
                int n = InlineCount;
                for (int i = 0; i < n; i++)
                {
                    float3 normal = new float3(Nx[i], Ny[i], Nz[i]);
                    float r = math.dot(math.abs(normal), extents);
                    float d = math.dot(normal, center) + D[i];
                    if (d < -r)
                        return 0;
                    if (d < r)
                        result = 1;
                }
                for (int i = n; i < TotalCount; i++)
                {
                    var p = planes[i];
                    float3 normal = p.normal;
                    float r = math.dot(math.abs(normal), extents);
                    float d = math.dot(normal, center) + p.distance;
                    if (d < -r)
                        return 0;
                    if (d < r)
                        result = 1;
                }
                return result;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool4 Test4(float4 s0, float4 s1, float4 s2, float4 s3, NativeArray<Plane> planes)
            {
                float4 x = new float4(s0.x, s1.x, s2.x, s3.x);
                float4 y = new float4(s0.y, s1.y, s2.y, s3.y);
                float4 z = new float4(s0.z, s1.z, s2.z, s3.z);
                float4 negR = -new float4(s0.w, s1.w, s2.w, s3.w);
                bool4 vis = negR <= 0f;
                int n = InlineCount;
                for (int i = 0; i < n; i++)
                {
                    float4 d = x * Nx[i] + y * Ny[i] + z * Nz[i] + D[i];
                    vis &= d >= negR;
                }
                for (int i = n; i < TotalCount; i++)
                {
                    var p = planes[i];
                    float3 normal = p.normal;
                    float4 d = x * normal.x + y * normal.y + z * normal.z + p.distance;
                    vis &= d >= negR;
                }
                return vis;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Test1(float4 s, NativeArray<Plane> planes)
            {
                if (s.w < 0f)
                    return false;
                float3 pos = s.xyz;
                float negR = -s.w;
                int n = InlineCount;
                for (int i = 0; i < n; i++)
                {
                    if (pos.x * Nx[i] + pos.y * Ny[i] + pos.z * Nz[i] + D[i] < negR)
                        return false;
                }
                for (int i = n; i < TotalCount; i++)
                {
                    var p = planes[i];
                    if (math.dot((float3)p.normal, pos) + p.distance < negR)
                        return false;
                }
                return true;
            }
        }

        private unsafe struct CullChunk
        {
            public float4* Spheres;
            public int Start;
            public int Count;
            public int DestOffset;
            public byte FillIdentity;
        }

        private struct PageCullPlan
        {
            public byte Visibility; // 0 = culled, 1 = partial (chunked scratch), 2 = full (written direct)
            public int DirectOffset;
            public int ChunkStart;
            public int ChunkCount;
        }

        private unsafe JobHandle OnPerformCulling(BatchRendererGroup group, BatchCullingContext view,
            BatchCullingOutput output, IntPtr context)
        {
            using var marker = CullingMarker.Auto();
            lock (sync)
            {
                int viewId = view.viewID.GetInstanceID();
                if ((previewView != 0 && previewView != viewId) || (previewView == 0 && PreviewViews.Contains(viewId)))
                {
                    output.drawCommands[0] = new BatchCullingOutputDrawCommands();
                    return default;
                }
                int gpuCount = IndirectCapacity(view);
                if (commandCapacity == 0 && gpuCount == 0)
                {
                    output.drawCommands[0] = new BatchCullingOutputDrawCommands();
                    return default;
                }

                var draw = new BatchCullingOutputDrawCommands
                {
                    drawRanges = Allocate<BatchDrawRange>(cullGroups.Length + gpuCount + 1),
                    drawCommands = Allocate<BatchDrawCommand>(commandCapacity),
                    visibleInstances = Allocate<int>(indexCapacity),
                    instanceSortingPositions = Allocate<float>(sortingCapacity),
                    indirectDrawCommands = Allocate<BatchDrawCommandIndirect>(gpuCount)
                };

                ushort splitMask = (ushort)((1 << Mathf.Clamp(view.cullingSplits.Length, 1, 16)) - 1);
                if (gpuCount > 0)
                    WriteIndirect(view, gpuCount, splitMask, ref draw);

                output.drawCommands[0] = draw;
                if (commandCapacity == 0)
                    return default;

                bool isLightView = view.viewType == BatchCullingViewType.Light;
                var drawPtr = (BatchCullingOutputDrawCommands*)NativeArrayUnsafeUtility.GetUnsafePtr(output.drawCommands);

                // Multi-threaded 4-wide SIMD parallel culling for large direct workloads (>= 4096 instances),
                // even when SceneSortedAlpha / DepthBuckets groups coexist in the scene!
                if (!isLightView && indexCapacity >= ParallelCullThreshold && cullPages.Length > 0)
                {
                    var planes = PlanePack.Create(view.cullingPlanes);
                    var pagePlans = new NativeArray<PageCullPlan>(cullPages.Length, Allocator.TempJob, NativeArrayOptions.ClearMemory);
                    int totalChunks = 0;
                    int reservedDirect = 0;
                    int scratchTotal = 0;

                    for (int g = 0; g < cullGroups.Length; g++)
                    {
                        var grp = cullGroups[g];
                        var blend = (ParticleBlend)grp.Blend;
                        if (blend == ParticleBlend.DepthBuckets || blend == ParticleBlend.SceneSortedAlpha)
                            continue;
                        for (int p = 0; p < grp.PageCount; p++)
                        {
                            int pageIdx = grp.PageStart + p;
                            var page = cullPages[pageIdx];
                            if (page.Count <= 0)
                                continue;
                            int vis = planes.BoxVisibility(page.BoundsCenter, page.BoundsExtents, view.cullingPlanes);
                            if (vis == 0)
                                continue;
                            int chunksForPage = (page.Count + ParallelCullChunkSize - 1) / ParallelCullChunkSize;
                            pagePlans[pageIdx] = new PageCullPlan
                            {
                                Visibility = (byte)vis,
                                DirectOffset = vis == 2 ? reservedDirect : 0,
                                ChunkStart = totalChunks,
                                ChunkCount = chunksForPage
                            };
                            totalChunks += chunksForPage;
                            if (vis == 2)
                                reservedDirect += page.Count;
                            else
                                scratchTotal += page.Count;
                        }
                    }

                    if (totalChunks > 0)
                    {
                        var chunks = new NativeArray<CullChunk>(totalChunks, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
                        var chunkCounts = new NativeArray<int>(totalChunks, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
                        var scratch = new NativeArray<int>(math.max(1, scratchTotal), Allocator.TempJob, NativeArrayOptions.UninitializedMemory);

                        int chunkCursor = 0;
                        int scratchCursor = 0;
                        for (int g = 0; g < cullGroups.Length; g++)
                        {
                            var grp = cullGroups[g];
                            var blend = (ParticleBlend)grp.Blend;
                            if (blend == ParticleBlend.DepthBuckets || blend == ParticleBlend.SceneSortedAlpha)
                                continue;
                            for (int p = 0; p < grp.PageCount; p++)
                            {
                                int pageIdx = grp.PageStart + p;
                                var plan = pagePlans[pageIdx];
                                if (plan.Visibility == 0)
                                    continue;
                                var page = cullPages[pageIdx];
                                bool isFull = plan.Visibility == 2;
                                int baseDst = isFull ? plan.DirectOffset : scratchCursor;
                                for (int start = 0; start < page.Count; start += ParallelCullChunkSize)
                                {
                                    int len = math.min(ParallelCullChunkSize, page.Count - start);
                                    chunks[chunkCursor++] = new CullChunk
                                    {
                                        Spheres = page.Spheres,
                                        Start = start,
                                        Count = len,
                                        DestOffset = baseDst + start,
                                        FillIdentity = isFull ? (byte)1 : (byte)0
                                    };
                                }
                                if (!isFull)
                                    scratchCursor += page.Count;
                            }
                        }

                        var parallelJob = new ParallelDirectCullJob
                        {
                            Chunks = chunks,
                            Planes = view.cullingPlanes,
                            PackedPlanes = planes,
                            DirectVisibleInstances = draw.visibleInstances,
                            ScratchIndices = scratch,
                            ChunkCounts = chunkCounts
                        };
                        var parallelHandle = parallelJob.Schedule(totalChunks, 2);

                        var mergeJob = new MergeDirectCullJob
                        {
                            Groups = cullGroups.AsArray(),
                            Pages = cullPages.AsArray(),
                            StripPages = cullStripPages.AsArray(),
                            StripRanges = cullStripRanges.AsArray(),
                            Planes = view.cullingPlanes,
                            PackedPlanes = planes,
                            PagePlans = pagePlans,
                            Chunks = chunks,
                            ChunkCounts = chunkCounts,
                            ScratchIndices = scratch,
                            CameraPosition = view.lodParameters.cameraPosition,
                            DefaultSplitMask = splitMask,
                            ReservedDirectCount = reservedDirect,
                            Output = drawPtr
                        };
                        var mergeHandle = mergeJob.Schedule(parallelHandle);
                        lastCullHandle = JobHandle.CombineDependencies(lastCullHandle, mergeHandle);
                        return mergeHandle;
                    }
                    pagePlans.Dispose();
                }

                // Single-job 4-wide SIMD Burst culling for small/medium frames, shadow lights, or scene-sorted alpha.
                var cullJob = new DirectCullJob
                {
                    Groups = cullGroups.AsArray(),
                    Pages = cullPages.AsArray(),
                    StripPages = cullStripPages.AsArray(),
                    StripRanges = cullStripRanges.AsArray(),
                    Planes = view.cullingPlanes,
                    Splits = view.cullingSplits,
                    CameraPosition = view.lodParameters.cameraPosition,
                    DefaultSplitMask = splitMask,
                    IsLightView = isLightView,
                    Output = drawPtr
                };
                var handle = cullJob.Schedule();
                lastCullHandle = JobHandle.CombineDependencies(lastCullHandle, handle);
                return handle;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void FillIdentityIndices(int* dst, int firstVal, int count)
        {
            int i = 0;
            int limit4 = count & ~3;
            for (; i < limit4; i += 4)
            {
                dst[i] = firstVal + i;
                dst[i + 1] = firstVal + i + 1;
                dst[i + 2] = firstVal + i + 2;
                dst[i + 3] = firstVal + i + 3;
            }
            for (; i < count; i++)
                dst[i] = firstVal + i;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe int CullSpheres4Wide(in PlanePack planes, NativeArray<Plane> extraPlanes,
            float4* spheres, int start, int count, int* dst)
        {
            int written = 0;
            int end = start + count;
            int i = start;
            int end4 = start + (count & ~3);
            for (; i < end4; i += 4)
            {
                bool4 vis4 = planes.Test4(spheres[i], spheres[i + 1], spheres[i + 2], spheres[i + 3], extraPlanes);
                if (vis4.x) dst[written++] = i;
                if (vis4.y) dst[written++] = i + 1;
                if (vis4.z) dst[written++] = i + 2;
                if (vis4.w) dst[written++] = i + 3;
            }
            for (; i < end; i++)
            {
                if (planes.Test1(spheres[i], extraPlanes))
                    dst[written++] = i;
            }
            return written;
        }

        [BurstCompile(FloatMode = FloatMode.Fast)]
        private unsafe struct ParallelDirectCullJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<CullChunk> Chunks;
            [ReadOnly] public NativeArray<Plane> Planes;
            public PlanePack PackedPlanes;
            [NativeDisableUnsafePtrRestriction] public int* DirectVisibleInstances;
            [NativeDisableParallelForRestriction] public NativeArray<int> ScratchIndices;
            [WriteOnly] public NativeArray<int> ChunkCounts;

            public void Execute(int chunkIndex)
            {
                var chunk = Chunks[chunkIndex];
                if (chunk.FillIdentity != 0)
                {
                    FillIdentityIndices(DirectVisibleInstances + chunk.DestOffset, chunk.Start, chunk.Count);
                    ChunkCounts[chunkIndex] = chunk.Count;
                    return;
                }
                int* dst = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(ScratchIndices) + chunk.DestOffset;
                ChunkCounts[chunkIndex] = CullSpheres4Wide(in PackedPlanes, Planes, chunk.Spheres, chunk.Start, chunk.Count, dst);
            }
        }

        [BurstCompile(FloatMode = FloatMode.Fast)]
        private unsafe struct MergeDirectCullJob : IJob
        {
            [ReadOnly] public NativeArray<GroupCullMeta> Groups;
            [ReadOnly] public NativeArray<PageCullMeta> Pages;
            [ReadOnly] public NativeArray<StripPageCullMeta> StripPages;
            [ReadOnly] public NativeArray<StripRangeMeta> StripRanges;
            [ReadOnly] public NativeArray<Plane> Planes;
            public PlanePack PackedPlanes;
            [ReadOnly, DeallocateOnJobCompletion] public NativeArray<PageCullPlan> PagePlans;
            [ReadOnly, DeallocateOnJobCompletion] public NativeArray<CullChunk> Chunks;
            [ReadOnly, DeallocateOnJobCompletion] public NativeArray<int> ChunkCounts;
            [ReadOnly, DeallocateOnJobCompletion] public NativeArray<int> ScratchIndices;
            public float3 CameraPosition;
            public ushort DefaultSplitMask;
            public int ReservedDirectCount;
            [NativeDisableUnsafePtrRestriction] public BatchCullingOutputDrawCommands* Output;

            public void Execute()
            {
                ref var draw = ref Output[0];
                draw.visibleInstanceCount = ReservedDirectCount;
                int* scratchPtr = (int*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(ScratchIndices);

                for (int g = 0; g < Groups.Length; g++)
                {
                    var grp = Groups[g];
                    int firstCmd = draw.drawCommandCount;
                    var blend = (ParticleBlend)grp.Blend;
                    bool bucketed = blend == ParticleBlend.DepthBuckets;
                    bool sorted = blend == ParticleBlend.SceneSortedAlpha;

                    for (int p = 0; p < grp.PageCount; p++)
                    {
                        int pageIdx = grp.PageStart + p;
                        var page = Pages[pageIdx];
                        if (page.Count <= 0)
                            continue;

                        if (bucketed)
                        {
                            int vis = PackedPlanes.BoxVisibility(page.BoundsCenter, page.BoundsExtents, Planes);
                            if (vis != 0)
                                WriteBuckets4Wide(in grp, in page, vis, in PackedPlanes, Planes, CameraPosition, DefaultSplitMask, ref draw);
                            continue;
                        }
                        if (sorted)
                        {
                            int vis = PackedPlanes.BoxVisibility(page.BoundsCenter, page.BoundsExtents, Planes);
                            if (vis != 0)
                                WriteSceneSortedPage(in grp, in page, vis, in PackedPlanes, Planes, CameraPosition, DefaultSplitMask, ref draw);
                            continue;
                        }

                        var plan = PagePlans[pageIdx];
                        if (plan.Visibility == 0)
                            continue;

                        int dist = (int)math.round(math.distance(page.BoundsCenter, CameraPosition));
                        if (plan.Visibility == 2)
                        {
                            AddCmd(in grp, page.BatchId, grp.MeshId, grp.MaterialId, plan.DirectOffset,
                                page.Count, DefaultSplitMask, BatchDrawCommandFlags.None, dist, ref draw);
                        }
                        else
                        {
                            int offset = draw.visibleInstanceCount;
                            for (int c = 0; c < plan.ChunkCount; c++)
                            {
                                int chunkIdx = plan.ChunkStart + c;
                                int cnt = ChunkCounts[chunkIdx];
                                if (cnt <= 0)
                                    continue;
                                var chunk = Chunks[chunkIdx];
                                UnsafeUtility.MemCpy(draw.visibleInstances + draw.visibleInstanceCount,
                                    scratchPtr + chunk.DestOffset, (long)cnt * sizeof(int));
                                draw.visibleInstanceCount += cnt;
                            }
                            int total = draw.visibleInstanceCount - offset;
                            if (total > 0)
                                AddCmd(in grp, page.BatchId, grp.MeshId, grp.MaterialId, offset,
                                    total, DefaultSplitMask, BatchDrawCommandFlags.None, dist, ref draw);
                        }
                    }

                    if (grp.StripPageIndex >= 0)
                        CullStripPage4Wide(in grp, StripPages[grp.StripPageIndex], StripRanges, in PackedPlanes, Planes, CameraPosition, DefaultSplitMask, ref draw);

                    int cmdCount = draw.drawCommandCount - firstCmd;
                    if (cmdCount > 0)
                        AddDrawRange(in grp, firstCmd, cmdCount, false, ref draw);
                }
            }
        }

        [BurstCompile(FloatMode = FloatMode.Fast)]
        private unsafe struct DirectCullJob : IJob
        {
            [ReadOnly] public NativeArray<GroupCullMeta> Groups;
            [ReadOnly] public NativeArray<PageCullMeta> Pages;
            [ReadOnly] public NativeArray<StripPageCullMeta> StripPages;
            [ReadOnly] public NativeArray<StripRangeMeta> StripRanges;
            [ReadOnly] public NativeArray<Plane> Planes;
            [ReadOnly] public NativeArray<CullingSplit> Splits;
            public float3 CameraPosition;
            public ushort DefaultSplitMask;
            public bool IsLightView;
            [NativeDisableUnsafePtrRestriction] public BatchCullingOutputDrawCommands* Output;

            public void Execute()
            {
                ref var draw = ref Output[0];
                int splitCount = Splits.Length;
                var packed = PlanePack.Create(Planes);

                for (int g = 0; g < Groups.Length; g++)
                {
                    var grp = Groups[g];
                    if (IsLightView && grp.CastShadows == 0)
                        continue;

                    int firstCmd = draw.drawCommandCount;
                    var blend = (ParticleBlend)grp.Blend;
                    bool sorted = blend == ParticleBlend.SceneSortedAlpha && !IsLightView;
                    bool bucketed = blend == ParticleBlend.DepthBuckets && !IsLightView;

                    for (int p = 0; p < grp.PageCount; p++)
                    {
                        var page = Pages[grp.PageStart + p];
                        if (page.Count <= 0)
                            continue;

                        ushort mask = DefaultSplitMask;
                        int vis;
                        if (IsLightView)
                        {
                            mask = ComputeLightSplitMask(page.BoundsCenter, page.BoundsExtents, splitCount);
                            if (mask == 0)
                                continue;
                            vis = 2;
                        }
                        else
                        {
                            vis = packed.BoxVisibility(page.BoundsCenter, page.BoundsExtents, Planes);
                            if (vis == 0)
                                continue;
                        }

                        if (bucketed)
                        {
                            WriteBuckets4Wide(in grp, in page, vis, in packed, Planes, CameraPosition, mask, ref draw);
                            continue;
                        }
                        if (sorted)
                        {
                            WriteSceneSortedPage(in grp, in page, vis, in packed, Planes, CameraPosition, mask, ref draw);
                            continue;
                        }

                        int offset = draw.visibleInstanceCount;
                        if (vis == 2)
                        {
                            FillIdentityIndices(draw.visibleInstances + offset, 0, page.Count);
                            draw.visibleInstanceCount = offset + page.Count;
                        }
                        else
                        {
                            int written = CullSpheres4Wide(in packed, Planes, page.Spheres, 0, page.Count, draw.visibleInstances + offset);
                            draw.visibleInstanceCount = offset + written;
                        }

                        if (draw.visibleInstanceCount > offset)
                        {
                            int dist = (int)math.round(math.distance(page.BoundsCenter, CameraPosition));
                            AddCmd(in grp, page.BatchId, grp.MeshId, grp.MaterialId, offset,
                                draw.visibleInstanceCount - offset, mask, BatchDrawCommandFlags.None, dist, ref draw);
                        }
                    }

                    if (!IsLightView && grp.StripPageIndex >= 0)
                        CullStripPage4Wide(in grp, StripPages[grp.StripPageIndex], StripRanges, in packed, Planes, CameraPosition, DefaultSplitMask, ref draw);

                    int cmdCount = draw.drawCommandCount - firstCmd;
                    if (cmdCount > 0)
                        AddDrawRange(in grp, firstCmd, cmdCount, false, ref draw);
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private ushort ComputeLightSplitMask(float3 center, float3 extents, int splitCount)
            {
                if (splitCount <= 0)
                    return DefaultSplitMask;
                ushort mask = 0;
                int limit = math.min(splitCount, 16);
                for (int s = 0; s < limit; s++)
                {
                    var split = Splits[s];
                    if (BoxVisibilitySlice(center, extents, split.cullingPlaneOffset, split.cullingPlaneCount) != 0)
                        mask |= (ushort)(1 << s);
                }
                return mask;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private int BoxVisibilitySlice(float3 center, float3 extents, int offset, int count)
            {
                int result = 2;
                for (int i = 0; i < count; i++)
                {
                    var p = Planes[offset + i];
                    float3 n = p.normal;
                    float r = math.dot(math.abs(n), extents);
                    float d = math.dot(n, center) + p.distance;
                    if (d < -r)
                        return 0;
                    if (d < r)
                        result = 1;
                }
                return result;
            }
        }

        private static unsafe void CullStripPage4Wide(in GroupCullMeta grp, in StripPageCullMeta sp,
            NativeArray<StripRangeMeta> stripRanges, in PlanePack packed, NativeArray<Plane> planes,
            float3 cameraPosition, ushort defaultSplitMask, ref BatchCullingOutputDrawCommands draw)
        {
            int vis = packed.BoxVisibility(sp.BoundsCenter, sp.BoundsExtents, planes);
            if (vis == 0)
                return;
            int dist = (int)math.round(math.distance(sp.BoundsCenter, cameraPosition));
            for (int r = 0; r < sp.RangeCount; r++)
            {
                var range = stripRanges[sp.RangeStart + r];
                int offset = draw.visibleInstanceCount;
                if (vis == 2)
                {
                    FillIdentityIndices(draw.visibleInstances + offset, range.First, range.Count);
                    draw.visibleInstanceCount = offset + range.Count;
                }
                else
                {
                    int written = CullSpheres4Wide(in packed, planes, sp.Spheres, range.First, range.Count, draw.visibleInstances + offset);
                    draw.visibleInstanceCount = offset + written;
                }
                int count = draw.visibleInstanceCount - offset;
                if (count > 0)
                    AddCmd(in grp, sp.BatchId, range.MeshId, grp.StripMaterialId, offset, count,
                        defaultSplitMask, BatchDrawCommandFlags.None, dist, ref draw);
            }
        }

        // Exact back-to-front per-particle depth sorting within ONE instanced BatchDrawCommand
        // (matches Unity Native ParticleSystemSortMode.Distance without emitting 1 draw call per particle!).
        private static unsafe void WriteSceneSortedPage(in GroupCullMeta grp, in PageCullMeta page, int vis,
            in PlanePack packed, NativeArray<Plane> planes, float3 cameraPosition,
            ushort splitMask, ref BatchCullingOutputDrawCommands draw)
        {
            var sortKeys = new NativeArray<ulong>(page.Count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            ulong* keys = (ulong*)NativeArrayUnsafeUtility.GetUnsafePtr(sortKeys);
            float4* spheres = page.Spheres;
            int count = 0;

            if (vis == 2)
            {
                for (int i = 0; i < page.Count; i++)
                {
                    float4 s = spheres[i];
                    if (s.w < 0f)
                        continue;
                    float distSq = math.distancesq(s.xyz, cameraPosition);
                    // Non-negative float bits are monotonic; bitwise NOT yields descending (farthest-first) ascending sort order!
                    keys[count++] = ((ulong)~math.asuint(distSq) << 32) | (uint)i;
                }
            }
            else
            {
                int i = 0;
                int limit4 = page.Count & ~3;
                for (; i < limit4; i += 4)
                {
                    float4 s0 = spheres[i], s1 = spheres[i + 1], s2 = spheres[i + 2], s3 = spheres[i + 3];
                    bool4 vis4 = packed.Test4(s0, s1, s2, s3, planes);
                    if (vis4.x) keys[count++] = ((ulong)~math.asuint(math.distancesq(s0.xyz, cameraPosition)) << 32) | (uint)i;
                    if (vis4.y) keys[count++] = ((ulong)~math.asuint(math.distancesq(s1.xyz, cameraPosition)) << 32) | (uint)(i + 1);
                    if (vis4.z) keys[count++] = ((ulong)~math.asuint(math.distancesq(s2.xyz, cameraPosition)) << 32) | (uint)(i + 2);
                    if (vis4.w) keys[count++] = ((ulong)~math.asuint(math.distancesq(s3.xyz, cameraPosition)) << 32) | (uint)(i + 3);
                }
                for (; i < page.Count; i++)
                {
                    float4 s = spheres[i];
                    if (packed.Test1(s, planes))
                        keys[count++] = ((ulong)~math.asuint(math.distancesq(s.xyz, cameraPosition)) << 32) | (uint)i;
                }
            }

            if (count > 0)
            {
                if (count > 1)
                    SortUlongKeys(keys, count);
                int offset = draw.visibleInstanceCount;
                int* visDst = draw.visibleInstances + offset;
                for (int k = 0; k < count; k++)
                    visDst[k] = (int)(keys[k] & 0xFFFFFFFFu);
                draw.visibleInstanceCount = offset + count;

                int dist = (int)math.round(math.distance(page.BoundsCenter, cameraPosition));
                AddCmd(in grp, page.BatchId, grp.MeshId, grp.MaterialId, offset, count, splitMask,
                    BatchDrawCommandFlags.None, dist, ref draw);
            }
            sortKeys.Dispose();
        }

        // Iterative Burst quicksort with median-of-three pivot + insertion sort tail (zero recursion stack risk).
        private static unsafe void SortUlongKeys(ulong* arr, int count)
        {
            int* stackL = stackalloc int[64];
            int* stackR = stackalloc int[64];
            int sp = 0;
            stackL[0] = 0;
            stackR[0] = count - 1;
            sp = 1;

            while (sp > 0)
            {
                sp--;
                int lo = stackL[sp];
                int hi = stackR[sp];
                while (hi - lo > 16)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    if (arr[mid] < arr[lo]) { ulong t = arr[lo]; arr[lo] = arr[mid]; arr[mid] = t; }
                    if (arr[hi] < arr[lo]) { ulong t = arr[lo]; arr[lo] = arr[hi]; arr[hi] = t; }
                    if (arr[hi] < arr[mid]) { ulong t = arr[mid]; arr[mid] = arr[hi]; arr[hi] = t; }
                    ulong pivot = arr[mid];

                    int i = lo, j = hi;
                    while (i <= j)
                    {
                        while (arr[i] < pivot) i++;
                        while (arr[j] > pivot) j--;
                        if (i <= j)
                        {
                            ulong t = arr[i]; arr[i] = arr[j]; arr[j] = t;
                            i++; j--;
                        }
                    }

                    // Push larger partition, loop on smaller to guarantee O(log N) stack depth!
                    if (j - lo < hi - i)
                    {
                        if (i < hi && sp < 64) { stackL[sp] = i; stackR[sp] = hi; sp++; }
                        hi = j;
                    }
                    else
                    {
                        if (lo < j && sp < 64) { stackL[sp] = lo; stackR[sp] = j; sp++; }
                        lo = i;
                    }
                }
                for (int i = lo + 1; i <= hi; i++)
                {
                    ulong key = arr[i];
                    int j = i - 1;
                    while (j >= lo && arr[j] > key)
                    {
                        arr[j + 1] = arr[j];
                        j--;
                    }
                    arr[j + 1] = key;
                }
            }
        }

        // Single-pass 4-wide SIMD Burst depth bucketing.
        private static unsafe void WriteBuckets4Wide(in GroupCullMeta grp, in PageCullMeta page, int vis,
            in PlanePack packed, NativeArray<Plane> planes, float3 cameraPosition,
            ushort splitMask, ref BatchCullingOutputDrawCommands draw)
        {
            var bucketTags = new NativeArray<byte>(page.Count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            byte* tags = (byte*)NativeArrayUnsafeUtility.GetUnsafePtr(bucketTags);
            int* counts = stackalloc int[Buckets];
            int* offsets = stackalloc int[Buckets];
            for (int b = 0; b < Buckets; b++) counts[b] = 0;

            float4* spheres = page.Spheres;
            int i = 0;
            int limit4 = page.Count & ~3;
            for (; i < limit4; i += 4)
            {
                float4 s0 = spheres[i];
                float4 s1 = spheres[i + 1];
                float4 s2 = spheres[i + 2];
                float4 s3 = spheres[i + 3];
                bool4 vis4 = vis == 2 ? new bool4(true) : packed.Test4(s0, s1, s2, s3, planes);
                if (vis4.x) { int b = math.clamp((int)(math.log2(math.distance(s0.xyz, cameraPosition) + 1f) * 2f), 0, Buckets - 1); tags[i] = (byte)b; counts[b]++; } else tags[i] = 255;
                if (vis4.y) { int b = math.clamp((int)(math.log2(math.distance(s1.xyz, cameraPosition) + 1f) * 2f), 0, Buckets - 1); tags[i + 1] = (byte)b; counts[b]++; } else tags[i + 1] = 255;
                if (vis4.z) { int b = math.clamp((int)(math.log2(math.distance(s2.xyz, cameraPosition) + 1f) * 2f), 0, Buckets - 1); tags[i + 2] = (byte)b; counts[b]++; } else tags[i + 2] = 255;
                if (vis4.w) { int b = math.clamp((int)(math.log2(math.distance(s3.xyz, cameraPosition) + 1f) * 2f), 0, Buckets - 1); tags[i + 3] = (byte)b; counts[b]++; } else tags[i + 3] = 255;
            }
            for (; i < page.Count; i++)
            {
                float4 s = spheres[i];
                if (vis != 2 && !packed.Test1(s, planes))
                {
                    tags[i] = 255;
                    continue;
                }
                int b = math.clamp((int)(math.log2(math.distance(s.xyz, cameraPosition) + 1f) * 2f), 0, Buckets - 1);
                tags[i] = (byte)b;
                counts[b]++;
            }

            for (int b = Buckets - 1; b >= 0; b--)
            {
                offsets[b] = draw.visibleInstanceCount;
                if (counts[b] <= 0)
                    continue;
                int depth = (int)math.round(math.exp2((b + 0.5f) * 0.5f) - 1f);
                AddCmd(in grp, page.BatchId, grp.MeshId, grp.MaterialId, offsets[b], counts[b],
                    splitMask, BatchDrawCommandFlags.None, depth, ref draw);
                draw.visibleInstanceCount += counts[b];
            }

            for (int k = 0; k < page.Count; k++)
            {
                byte b = tags[k];
                if (b < Buckets)
                    draw.visibleInstances[offsets[b]++] = k;
            }
            bucketTags.Dispose();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void AddDrawRange(in GroupCullMeta grp, int firstCmd, int cmdCount, bool sorted,
            ref BatchCullingOutputDrawCommands draw)
        {
            draw.drawRanges[draw.drawRangeCount++] = new BatchDrawRange
            {
                drawCommandsBegin = (uint)firstCmd,
                drawCommandsCount = (uint)cmdCount,
                drawCommandsType = BatchDrawCommandType.Direct,
                filterSettings = new BatchFilterSettings
                {
                    layer = grp.Layer,
                    renderingLayerMask = uint.MaxValue,
                    sceneCullingMask = ulong.MaxValue,
                    rendererPriority = grp.Priority,
                    receiveShadows = grp.Lit != 0,
                    allDepthSorted = sorted,
                    shadowCastingMode = grp.CastShadows != 0 ? ShadowCastingMode.On : ShadowCastingMode.Off,
                    motionMode = MotionVectorGenerationMode.ForceNoMotion
                }
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void AddCmd(in GroupCullMeta grp, BatchID batchId, BatchMeshID meshId, BatchMaterialID matId,
            int first, int count, ushort split, BatchDrawCommandFlags flags, int sorting,
            ref BatchCullingOutputDrawCommands draw)
        {
            draw.drawCommands[draw.drawCommandCount++] = new BatchDrawCommand
            {
                batchID = batchId,
                meshID = meshId,
                materialID = matId,
                submeshIndex = grp.SubMesh,
                visibleOffset = (uint)first,
                visibleCount = (uint)count,
                splitVisibilityMask = split,
                flags = flags,
                sortingPosition = sorting
            };
        }

        private static BatchFilterSettings Filters(in DrawKey key, bool allDepthSorted) => new BatchFilterSettings
        {
            layer = (byte)key.Layer, renderingLayerMask = uint.MaxValue, sceneCullingMask = ulong.MaxValue,
            rendererPriority = key.Priority, receiveShadows = key.Lit, allDepthSorted = allDepthSorted,
            shadowCastingMode = key.CastShadows ? ShadowCastingMode.On : ShadowCastingMode.Off,
            motionMode = MotionVectorGenerationMode.ForceNoMotion
        };

        private static unsafe T* Allocate<T>(int count) where T : unmanaged => count > 0
            ? (T*)UnsafeUtility.Malloc((long)UnsafeUtility.SizeOf<T>() * count, 16, Allocator.TempJob) : null;

        public void Gather(ref ParticleStats stats)
        {
            stats.DrawGroups += active.Count;
            stats.UploadedBytes += uploaded;
            stats.MappedUploads += mappedCount;
            stats.DroppedDrawInstances += droppedDrawInstances;
            stats.RenderBufferBytes += bufferBytes;
            GatherIndirect(ref stats);
        }

        private static void DestroyObject(Object value)
        {
            if (value == null)
                return;
            if (Application.isPlaying)
                Object.Destroy(value);
            else
                Object.DestroyImmediate(value);
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            lastCullHandle.Complete();
            if (previewView != 0)
                PreviewViews.Remove(previewView);
            RenderPipelineManager.beginContextRendering -= OnBeginContext;
            RenderPipelineManager.endContextRendering -= OnEndContext;
            ParticleRendererFeature.RegisterDemand(this, ParticlePassDemand.None);
            brg.Dispose();
            DisposeIndirect();
            foreach (var group in groups.Values)
            {
                foreach (var page in group.Pages)
                    page.Dispose();
                group.StripPage?.Dispose();
                if (group.OwnsMaterial)
                    DestroyObject(group.Material);
                DestroyObject(group.StripMaterial);
            }
            foreach (var old in retired)
            {
                old.Page?.Dispose();
                if (old.Group != null)
                {
                    if (old.Group.OwnsMaterial)
                        DestroyObject(old.Group.Material);
                    DestroyObject(old.Group.StripMaterial);
                }
            }
            if (stripMeshes != null)
                foreach (var mesh in stripMeshes)
                    DestroyObject(mesh);
            DestroyObject(quad);
            DestroyObject(tightQuad);
            if (cullGroups.IsCreated) cullGroups.Dispose();
            if (cullPages.IsCreated) cullPages.Dispose();
            if (cullStripPages.IsCreated) cullStripPages.Dispose();
            if (cullStripRanges.IsCreated) cullStripRanges.Dispose();
        }

        partial void AddIndirectBounds();
        partial void GatherIndirect(ref ParticleStats stats);
        partial void GetIndirectCapacity(BatchCullingContext view, ref int count);
        private int IndirectCapacity(BatchCullingContext view) { int count = 0; GetIndirectCapacity(view, ref count); return count; }
        partial void WriteIndirect(BatchCullingContext view, int capacity, ushort split, ref BatchCullingOutputDrawCommands draw);
    }
}
