using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using Object = UnityEngine.Object;

using BrgParticle;
using BrgParticle.Runtime.Compute;
using BrgParticle.Runtime.Rendering;
using BrgParticle.Runtime.Urp;

namespace BrgParticle.Runtime.Playback
{
    // GPU-resident quantized baked playback engine:
    // Uploads each unique BakedEffectAsset's 24B/particle quantized frames ONCE to GPU.
    // Per playing instance, CPU uploads only 80 B (LocalToWorld + Tint + Frame + Blend).
    internal sealed class GpuBakedPlayer : IDisposable, IParticleComputeDispatch
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct GpuBakedInstance
        {
            public Vector4 MatRow0;
            public Vector4 MatRow1;
            public Vector4 MatRow2;
            public Vector4 Tint;
            public Vector4 BoundsMinScale;
            public Vector4 BoundsSpanBlend;
            public uint FrameStart;
            public uint SampleCount;
            public uint OutOffset;
            public uint GroupIndex;
        }

        private sealed class ClipUpload
        {
            public readonly BakedEffectAsset Asset;
            public readonly int BaseSampleOffset;
            public readonly int GroupIndex;
            public readonly Material Material;
            public readonly BatchMaterialID MaterialId;
            public readonly int Layer, Priority;

            public ClipUpload(BakedEffectAsset asset, int baseSampleOffset, int groupIndex, Material mat, BatchMaterialID matId)
            {
                Asset = asset;
                BaseSampleOffset = baseSampleOffset;
                GroupIndex = groupIndex;
                Material = mat;
                MaterialId = matId;
                var profile = asset.Profiles[0];
                Layer = profile.Layer;
                Priority = profile.RendererPriority;
            }
        }

        private sealed class ViewBuffers : IDisposable
        {
            public readonly GraphicsBuffer[] ArgsRing = new GraphicsBuffer[2];
            public readonly GraphicsBuffer[] VisibleRing = new GraphicsBuffer[2];
            public readonly uint[] InitArgs;
            public readonly Plane[] Planes = new Plane[6];
            public readonly Vector4[] PlaneVectors = new Vector4[6];
            public int RingIndex, LastFrame, GroupVersion;
            public bool PendingCull;

            public GraphicsBuffer CurrentArgs => ArgsRing[RingIndex];
            public GraphicsBuffer CurrentVisible => VisibleRing[RingIndex];

            public ViewBuffers(int maxGroups, int capacity, int argsWords)
            {
                InitArgs = new uint[maxGroups * argsWords];
                for (int r = 0; r < 2; r++)
                {
                    ArgsRing[r] = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, maxGroups * argsWords, 4);
                    VisibleRing[r] = new GraphicsBuffer(GraphicsBuffer.Target.Raw, capacity * maxGroups, 4);
                }
            }

            public void Dispose()
            {
                for (int r = 0; r < 2; r++)
                {
                    ArgsRing[r]?.Dispose();
                    VisibleRing[r]?.Dispose();
                }
            }
        }

        private sealed class PassData
        {
            public GpuBakedPlayer Player;
            public ViewBuffers View;
            public bool Stereo;
        }

        private static readonly int IdClipSamples = Shader.PropertyToID("_ClipSamples");
        private static readonly int IdInstances = Shader.PropertyToID("_Instances");
        private static readonly int IdRenderData = Shader.PropertyToID("_RenderData");
        private static readonly int IdGroupIds = Shader.PropertyToID("_GroupIds");
        private static readonly int IdArgs = Shader.PropertyToID("_Args");
        private static readonly int IdVisible = Shader.PropertyToID("_Visible");
        private static readonly int IdInstanceCount = Shader.PropertyToID("_InstanceCount");
        private static readonly int IdTotalParticles = Shader.PropertyToID("_TotalParticles");
        private static readonly int IdCapacity = Shader.PropertyToID("_Capacity");
        private static readonly int IdGroupCount = Shader.PropertyToID("_GroupCount");
        private static readonly int IdArgsStride = Shader.PropertyToID("_ArgsStride");
        private static readonly int IdVisibleStride = Shader.PropertyToID("_VisibleStride");
        private static readonly int IdDisableFrustumRejection = Shader.PropertyToID("_DisableFrustumRejection");
        private static readonly int IdPlanes = Shader.PropertyToID("_Planes");
        private static readonly int IdPosSize = Shader.PropertyToID("_ParticlePosSize");
        private static readonly int IdPacked = Shader.PropertyToID("_ParticlePacked");

        private const int Header = 4;
        private const int MaxGroups = 16;
        private const int Threads = 64;

        private readonly ComputeShader shader;
        private readonly int expandKernel, resetKernel, cullKernel;
        private readonly BatchRendererGroup brg;
        private readonly Mesh quad;
        private readonly BatchMeshID quadId;
        private readonly SubMeshDescriptor quadSubMesh;
        private readonly int argsWords;
        private readonly int capacity;

        private GraphicsBuffer clipSamplesBuffer;
        private readonly List<(GraphicsBuffer Buffer, int Frame)> retiredBuffers = new List<(GraphicsBuffer, int)>();
        private int clipSamplesLength;
        private readonly List<QuantizedBakedSample> stagedClipSamples = new List<QuantizedBakedSample>();
        private readonly Dictionary<BakedEffectAsset, ClipUpload> clips = new Dictionary<BakedEffectAsset, ClipUpload>();
        private readonly List<ClipUpload> clipList = new List<ClipUpload>();

        private readonly GraphicsBuffer renderData;
        private readonly GraphicsBuffer groupIds;
        private GraphicsBuffer instancesBuffer;
        private int instancesCapacity;
        private readonly List<GpuBakedInstance> frameInstances = new List<GpuBakedInstance>(256);
        private readonly BatchID batchId;
        private readonly Dictionary<int, ViewBuffers> views = new Dictionary<int, ViewBuffers>();

        private int totalParticles;
        private bool needsExpand, disposed;
        private Bounds aggregateBounds;
        private ulong uploadedBytes;

        public int ActiveParticles => totalParticles;
        public int DrawGroupCount => totalParticles > 0 ? clipList.Count : 0;
        public ulong UploadedBytes => uploadedBytes;
        public long BufferBytes
        {
            get
            {
                long b = (long)(Header + capacity * 2) * 16 + (long)capacity * 4;
                if (clipSamplesBuffer != null) b += (long)clipSamplesBuffer.count * QuantizedBakedSample.Stride;
                if (instancesBuffer != null) b += (long)instancesBuffer.count * UnsafeUtility.SizeOf<GpuBakedInstance>();
                foreach (var v in views.Values)
                    b += 2L * ((long)capacity * MaxGroups + MaxGroups * argsWords) * 4;
                return b;
            }
        }

        public static bool Supported => ComputeParticleSimulator.Supported && Resources.Load<ComputeShader>("BrgParticle/BakedSim") != null;

        public GpuBakedPlayer(int particleCapacity)
        {
            shader = Resources.Load<ComputeShader>("BrgParticle/BakedSim");
            if (shader == null)
                throw new InvalidOperationException("BrgParticle/BakedSim compute shader is missing.");
            expandKernel = shader.FindKernel("ExpandBaked");
            resetKernel = shader.FindKernel("ResetBakedView");
            cullKernel = shader.FindKernel("CullBaked");

            capacity = Mathf.Clamp(particleCapacity, 64, 524_288);
            argsWords = GraphicsBuffer.IndirectDrawIndexedArgs.size / 4;

            quad = new Mesh
            {
                name = "BRG Baked Quad",
                vertices = new[] { new Vector3(-.5f, -.5f), new Vector3(.5f, -.5f), new Vector3(.5f, .5f), new Vector3(-.5f, .5f) },
                uv = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) },
                triangles = new[] { 0, 2, 1, 0, 3, 2 }
            };
            quad.UploadMeshData(true);
            quadSubMesh = quad.GetSubMesh(0);

            renderData = new GraphicsBuffer(GraphicsBuffer.Target.Raw, (Header + capacity * 2) * 4, 4);
            renderData.SetData(new uint[16]);
            groupIds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, 4);

            brg = new BatchRendererGroup(OnPerformCulling, IntPtr.Zero);
            brg.SetEnabledViewTypes(new[] { BatchCullingViewType.Camera });
            quadId = brg.RegisterMesh(quad);

            var meta = new NativeArray<MetadataValue>(2, Allocator.Temp);
            try
            {
                meta[0] = new MetadataValue { NameID = IdPosSize, Value = 0x80000000u | (uint)(Header * 16) };
                meta[1] = new MetadataValue { NameID = IdPacked, Value = 0x80000000u | (uint)((Header + capacity) * 16) };
                batchId = brg.AddBatch(meta, renderData.bufferHandle, 0, 0);
            }
            finally
            {
                meta.Dispose();
            }

            RenderPipelineManager.beginCameraRendering += OnBeginCamera;
            ParticleRendererFeature.RegisterCompute(this);
        }

        private ClipUpload RegisterClip(BakedEffectAsset asset)
        {
            if (clips.TryGetValue(asset, out var existing))
                return existing;
            if (clipList.Count >= MaxGroups)
                return null;

            int baseOffset = stagedClipSamples.Count;
            var samples = asset.QuantizedSamples;
            for (int i = 0; i < samples.Length; i++)
            {
                var s = samples[i];
                if (s.NextIndex >= 0)
                    s.NextIndex += baseOffset;
                stagedClipSamples.Add(s);
            }

            // Re-upload unified read-only clip sample buffer once per newly seen asset.
            if (clipSamplesBuffer != null)
                retiredBuffers.Add((clipSamplesBuffer, Time.frameCount));
            clipSamplesBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, stagedClipSamples.Count, QuantizedBakedSample.Stride);
            clipSamplesBuffer.SetData(stagedClipSamples);
            clipSamplesLength = stagedClipSamples.Count;

            var profile = asset.Profiles[0];
            var mat = CreateBakedMaterial(profile);
            var matId = brg.RegisterMaterial(mat);
            var upload = new ClipUpload(asset, baseOffset, clipList.Count, mat, matId);
            clips.Add(asset, upload);
            clipList.Add(upload);
            return upload;
        }

        private static Material CreateBakedMaterial(ParticleEmitterSettings profile)
        {
            var shader = Resources.Load<Shader>("BrgParticle/Particle");
            var mat = new Material(shader) { name = "BRG Baked Material", enableInstancing = true, hideFlags = HideFlags.HideAndDontSave };
            bool clip = profile.Blend == ParticleBlend.AlphaClip;
            if (clip) mat.EnableKeyword("_ALPHATEST_ON");
            if (profile.SoftDistance == 0 && profile.TilesX == 1 && profile.TilesY == 1)
                mat.EnableKeyword("BRGPARTICLE_COMPACT_BILLBOARD");
            if (profile.Material != null)
            {
                string tex = profile.Material.HasProperty("_BaseMap") ? "_BaseMap" : "_MainTex";
                if (profile.Material.HasProperty(tex))
                {
                    mat.SetTexture("_BaseMap", profile.Material.GetTexture(tex));
                    mat.SetTextureScale("_BaseMap", profile.Material.GetTextureScale(tex));
                    mat.SetTextureOffset("_BaseMap", profile.Material.GetTextureOffset(tex));
                }
                if (profile.Material.HasProperty("_BaseColor"))
                    mat.SetColor("_BaseColor", profile.Material.GetColor("_BaseColor"));
                else if (profile.Material.HasProperty("_Color"))
                    mat.SetColor("_BaseColor", profile.Material.GetColor("_Color"));
            }
            mat.SetFloat("_Src", (float)(clip ? BlendMode.One : BlendMode.SrcAlpha));
            mat.SetFloat("_Dst", (float)(clip ? BlendMode.Zero : profile.Blend == ParticleBlend.Additive ? BlendMode.One : BlendMode.OneMinusSrcAlpha));
            mat.SetFloat("_ZWrite", clip ? 1 : 0);
            mat.SetFloat("_Cutoff", 0.5f);
            mat.SetFloat("_ParticleKind", 0);
            mat.renderQueue = clip ? (int)RenderQueue.AlphaTest : (int)RenderQueue.Transparent;
            return mat;
        }

        public void BeginFrame()
        {
            frameInstances.Clear();
            totalParticles = 0;
            aggregateBounds = default;
        }

        public bool AddInstance(BakedEffectAsset clip, Matrix4x4 matrix, Color tint, double time)
        {
            var reg = RegisterClip(clip);
            if (reg == null)
                return false;

            var qFrames = clip.QuantizedFrames;
            int lower = time >= clip.Duration ? qFrames.Length - 1 :
                Mathf.Min(qFrames.Length - 1, (int)(time * clip.FramesPerSecond + 1e-6));
            int upper = Math.Min(qFrames.Length - 1, lower + 1);
            var desc = qFrames[lower];
            if (desc.SampleCount <= 0)
                return true;

            int canEmit = Math.Min(desc.SampleCount, capacity - totalParticles);
            if (canEmit <= 0)
                return true;

            float tLower = lower / (float)clip.FramesPerSecond;
            float tUpper = upper / (float)clip.FramesPerSecond;
            float blend = upper != lower ? Mathf.InverseLerp(tLower, tUpper, (float)time) : 0f;
            float scale = ParticleWorld.MaxAxisScale(matrix);
            var cb = clip.ClipBounds;

            bool applyLinear = QualitySettings.activeColorSpace == ColorSpace.Linear &&
                (clip.Profiles == null || clip.Profiles.Length == 0 || clip.Profiles[0].ApplyActiveColorSpace);
            uint packedGroup = (uint)reg.GroupIndex | (applyLinear ? 0x10000u : 0u);

            frameInstances.Add(new GpuBakedInstance
            {
                MatRow0 = matrix.GetRow(0),
                MatRow1 = matrix.GetRow(1),
                MatRow2 = matrix.GetRow(2),
                Tint = tint,
                BoundsMinScale = new Vector4(cb.min.x, cb.min.y, cb.min.z, scale),
                BoundsSpanBlend = new Vector4(cb.size.x, cb.size.y, cb.size.z, blend),
                FrameStart = (uint)(reg.BaseSampleOffset + desc.FirstSample),
                SampleCount = (uint)canEmit,
                OutOffset = (uint)totalParticles,
                GroupIndex = packedGroup
            });

            var center = matrix.MultiplyPoint3x4(cb.center);
            var ext = Vector3.one * (cb.extents.magnitude * scale + 0.5f);
            var b = new Bounds(center, ext * 2f);
            if (totalParticles == 0) aggregateBounds = b;
            else aggregateBounds.Encapsulate(b);

            totalParticles += canEmit;
            return true;
        }

        public void EndFrame()
        {
            for (int i = retiredBuffers.Count - 1; i >= 0; i--)
            {
                if (Time.frameCount - retiredBuffers[i].Frame >= 3)
                {
                    retiredBuffers[i].Buffer.Dispose();
                    retiredBuffers.RemoveAt(i);
                }
            }
            if (frameInstances.Count > 0)
            {
                if (instancesBuffer == null || instancesCapacity < frameInstances.Count)
                {
                    if (instancesBuffer != null)
                        retiredBuffers.Add((instancesBuffer, Time.frameCount));
                    instancesCapacity = Mathf.NextPowerOfTwo(Mathf.Max(64, frameInstances.Count));
                    instancesBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, instancesCapacity, UnsafeUtility.SizeOf<GpuBakedInstance>());
                }
                instancesBuffer.SetData(frameInstances, 0, 0, frameInstances.Count);
                uploadedBytes += (ulong)(frameInstances.Count * UnsafeUtility.SizeOf<GpuBakedInstance>());
                needsExpand = true;
            }
            else
            {
                needsExpand = false;
            }
            brg.SetGlobalBounds(totalParticles > 0 ? aggregateBounds : new Bounds(Vector3.zero, Vector3.zero));
        }

        private void OnBeginCamera(ScriptableRenderContext context, Camera camera)
        {
            if (totalParticles <= 0 || clipSamplesLength == 0 || clipList.Count == 0)
                return;

            int key = camera.GetInstanceID();
            if (!views.TryGetValue(key, out var view))
            {
                view = new ViewBuffers(MaxGroups, capacity, argsWords);
                views.Add(key, view);
            }
            if (view.GroupVersion != clipList.Count)
            {
                for (int i = 0; i < clipList.Count; i++)
                {
                    int start = i * argsWords;
                    view.InitArgs[start] = (uint)quadSubMesh.indexCount;
                    view.InitArgs[start + 1] = 0;
                    view.InitArgs[start + 2] = (uint)quadSubMesh.indexStart;
                    view.InitArgs[start + 3] = (uint)quadSubMesh.baseVertex;
                    view.InitArgs[start + 4] = 0;
                }
                for (int r = 0; r < 2; r++)
                    view.ArgsRing[r].SetData(view.InitArgs);
                view.GroupVersion = clipList.Count;
            }
            if (view.LastFrame != Time.frameCount)
                view.RingIndex = (view.RingIndex + 1) & 1;
            view.LastFrame = Time.frameCount;

            GeometryUtility.CalculateFrustumPlanes(camera, view.Planes);
            for (int i = 0; i < 6; i++)
                view.PlaneVectors[i] = new Vector4(view.Planes[i].normal.x, view.Planes[i].normal.y, view.Planes[i].normal.z, view.Planes[i].distance);

            if (ParticleRendererFeature.HasFeature)
            {
                view.PendingCull = true;
            }
            else
            {
                view.PendingCull = false;
                ExecuteImmediate(view, camera.stereoEnabled);
            }
        }

        public void RecordComputePass(RenderGraph graph, Camera camera)
        {
            if (totalParticles <= 0 || !views.TryGetValue(camera.GetInstanceID(), out var view) || !view.PendingCull)
                return;

            var argsHandle = graph.ImportBuffer(view.CurrentArgs);
            var visHandle = graph.ImportBuffer(view.CurrentVisible);
            var dataHandle = graph.ImportBuffer(renderData);

            using var builder = graph.AddComputePass<PassData>("BRG Baked Particle Compute", out var data);
            data.Player = this;
            data.View = view;
            data.Stereo = camera.stereoEnabled;
            builder.UseBuffer(argsHandle, AccessFlags.Write);
            builder.UseBuffer(visHandle, AccessFlags.Write);
            builder.UseBuffer(dataHandle, needsExpand ? AccessFlags.ReadWrite : AccessFlags.Read);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc(static (PassData pass, ComputeGraphContext ctx) =>
            {
                pass.Player.RecordCommands(ctx.cmd, pass.View, pass.Stereo);
            });
        }

        public void ExecuteComputePass(CommandBuffer cmd, Camera camera)
        {
            if (totalParticles <= 0 || !views.TryGetValue(camera.GetInstanceID(), out var view) || !view.PendingCull)
                return;
            RecordCommands(cmd, view, camera.stereoEnabled);
        }

        private void RecordCommands(CommandBuffer cmd, ViewBuffers view, bool stereo)
        {
            view.PendingCull = false;
            if (needsExpand && totalParticles > 0)
            {
                needsExpand = false;
                cmd.SetComputeIntParam(shader, IdInstanceCount, frameInstances.Count);
                cmd.SetComputeIntParam(shader, IdTotalParticles, totalParticles);
                cmd.SetComputeIntParam(shader, IdCapacity, capacity);
                cmd.SetComputeBufferParam(shader, expandKernel, IdClipSamples, clipSamplesBuffer);
                cmd.SetComputeBufferParam(shader, expandKernel, IdInstances, instancesBuffer);
                cmd.SetComputeBufferParam(shader, expandKernel, IdRenderData, renderData);
                cmd.SetComputeBufferParam(shader, expandKernel, IdGroupIds, groupIds);
                cmd.DispatchCompute(shader, expandKernel, (totalParticles + Threads - 1) / Threads, 1, 1);
            }

            cmd.SetComputeIntParam(shader, IdGroupCount, clipList.Count);
            cmd.SetComputeIntParam(shader, IdArgsStride, argsWords * 4);
            cmd.SetComputeIntParam(shader, IdVisibleStride, capacity);
            cmd.SetComputeIntParam(shader, IdTotalParticles, totalParticles);
            cmd.SetComputeIntParam(shader, IdDisableFrustumRejection, stereo ? 1 : 0);
            cmd.SetComputeVectorArrayParam(shader, IdPlanes, view.PlaneVectors);

            cmd.SetComputeBufferParam(shader, resetKernel, IdArgs, view.CurrentArgs);
            cmd.DispatchCompute(shader, resetKernel, (clipList.Count + Threads - 1) / Threads, 1, 1);

            cmd.SetComputeBufferParam(shader, cullKernel, IdRenderData, renderData);
            cmd.SetComputeBufferParam(shader, cullKernel, IdGroupIds, groupIds);
            cmd.SetComputeBufferParam(shader, cullKernel, IdArgs, view.CurrentArgs);
            cmd.SetComputeBufferParam(shader, cullKernel, IdVisible, view.CurrentVisible);
            cmd.DispatchCompute(shader, cullKernel, (totalParticles + Threads - 1) / Threads, 1, 1);
        }

        private void RecordCommands(ComputeCommandBuffer cmd, ViewBuffers view, bool stereo)
        {
            view.PendingCull = false;
            if (needsExpand && totalParticles > 0)
            {
                needsExpand = false;
                cmd.SetComputeIntParam(shader, IdInstanceCount, frameInstances.Count);
                cmd.SetComputeIntParam(shader, IdTotalParticles, totalParticles);
                cmd.SetComputeIntParam(shader, IdCapacity, capacity);
                cmd.SetComputeBufferParam(shader, expandKernel, IdClipSamples, clipSamplesBuffer);
                cmd.SetComputeBufferParam(shader, expandKernel, IdInstances, instancesBuffer);
                cmd.SetComputeBufferParam(shader, expandKernel, IdRenderData, renderData);
                cmd.SetComputeBufferParam(shader, expandKernel, IdGroupIds, groupIds);
                cmd.DispatchCompute(shader, expandKernel, (totalParticles + Threads - 1) / Threads, 1, 1);
            }

            cmd.SetComputeIntParam(shader, IdGroupCount, clipList.Count);
            cmd.SetComputeIntParam(shader, IdArgsStride, argsWords * 4);
            cmd.SetComputeIntParam(shader, IdVisibleStride, capacity);
            cmd.SetComputeIntParam(shader, IdTotalParticles, totalParticles);
            cmd.SetComputeIntParam(shader, IdDisableFrustumRejection, stereo ? 1 : 0);
            cmd.SetComputeVectorArrayParam(shader, IdPlanes, view.PlaneVectors);

            cmd.SetComputeBufferParam(shader, resetKernel, IdArgs, view.CurrentArgs);
            cmd.DispatchCompute(shader, resetKernel, (clipList.Count + Threads - 1) / Threads, 1, 1);

            cmd.SetComputeBufferParam(shader, cullKernel, IdRenderData, renderData);
            cmd.SetComputeBufferParam(shader, cullKernel, IdGroupIds, groupIds);
            cmd.SetComputeBufferParam(shader, cullKernel, IdArgs, view.CurrentArgs);
            cmd.SetComputeBufferParam(shader, cullKernel, IdVisible, view.CurrentVisible);
            cmd.DispatchCompute(shader, cullKernel, (totalParticles + Threads - 1) / Threads, 1, 1);
        }

        private void ExecuteImmediate(ViewBuffers view, bool stereo)
        {
            if (needsExpand && totalParticles > 0)
            {
                needsExpand = false;
                shader.SetInt(IdInstanceCount, frameInstances.Count);
                shader.SetInt(IdTotalParticles, totalParticles);
                shader.SetInt(IdCapacity, capacity);
                shader.SetBuffer(expandKernel, IdClipSamples, clipSamplesBuffer);
                shader.SetBuffer(expandKernel, IdInstances, instancesBuffer);
                shader.SetBuffer(expandKernel, IdRenderData, renderData);
                shader.SetBuffer(expandKernel, IdGroupIds, groupIds);
                shader.Dispatch(expandKernel, (totalParticles + Threads - 1) / Threads, 1, 1);
            }
            shader.SetInt(IdGroupCount, clipList.Count);
            shader.SetInt(IdArgsStride, argsWords * 4);
            shader.SetInt(IdVisibleStride, capacity);
            shader.SetInt(IdTotalParticles, totalParticles);
            shader.SetInt(IdDisableFrustumRejection, stereo ? 1 : 0);
            shader.SetVectorArray(IdPlanes, view.PlaneVectors);

            shader.SetBuffer(resetKernel, IdArgs, view.CurrentArgs);
            shader.Dispatch(resetKernel, (clipList.Count + Threads - 1) / Threads, 1, 1);

            shader.SetBuffer(cullKernel, IdRenderData, renderData);
            shader.SetBuffer(cullKernel, IdGroupIds, groupIds);
            shader.SetBuffer(cullKernel, IdArgs, view.CurrentArgs);
            shader.SetBuffer(cullKernel, IdVisible, view.CurrentVisible);
            shader.Dispatch(cullKernel, (totalParticles + Threads - 1) / Threads, 1, 1);
        }

        private unsafe JobHandle OnPerformCulling(BatchRendererGroup group, BatchCullingContext view,
            BatchCullingOutput output, IntPtr context)
        {
            if (totalParticles <= 0 || view.viewType != BatchCullingViewType.Camera ||
                !views.TryGetValue(view.viewID.GetInstanceID(), out var vb) || vb.LastFrame != Time.frameCount)
            {
                output.drawCommands[0] = new BatchCullingOutputDrawCommands();
                return default;
            }

            int count = clipList.Count;
            var draw = new BatchCullingOutputDrawCommands
            {
                indirectDrawCommands = Allocate<BatchDrawCommandIndirect>(count),
                drawRanges = Allocate<BatchDrawRange>(count),
                indirectDrawCommandCount = count,
                drawRangeCount = count
            };
            ushort split = (ushort)((1 << Mathf.Clamp(view.cullingSplits.Length, 1, 16)) - 1);
            var visHandle = vb.CurrentVisible.bufferHandle;
            var argsHandle = vb.CurrentArgs.bufferHandle;

            for (int i = 0; i < count; i++)
            {
                var c = clipList[i];
                draw.indirectDrawCommands[i] = new BatchDrawCommandIndirect
                {
                    batchID = batchId,
                    materialID = c.MaterialId,
                    meshID = quadId,
                    topology = quadSubMesh.topology,
                    splitVisibilityMask = split,
                    visibleOffset = (uint)(i * capacity),
                    visibleInstancesBufferHandle = visHandle,
                    indirectArgsBufferHandle = argsHandle,
                    indirectArgsBufferOffset = (uint)(i * argsWords * 4)
                };
                draw.drawRanges[i] = new BatchDrawRange
                {
                    drawCommandsType = BatchDrawCommandType.Indirect,
                    drawCommandsBegin = (uint)i,
                    drawCommandsCount = 1,
                    filterSettings = new BatchFilterSettings
                    {
                        layer = (byte)c.Layer,
                        renderingLayerMask = uint.MaxValue,
                        sceneCullingMask = ulong.MaxValue,
                        rendererPriority = c.Priority,
                        motionMode = MotionVectorGenerationMode.ForceNoMotion
                    }
                };
            }
            output.drawCommands[0] = draw;
            return default;
        }

        private static unsafe T* Allocate<T>(int count) where T : unmanaged => count > 0
            ? (T*)UnsafeUtility.Malloc((long)UnsafeUtility.SizeOf<T>() * count, 16, Allocator.TempJob) : null;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            ParticleRendererFeature.UnregisterCompute(this);
            RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
            brg.Dispose();
            clipSamplesBuffer?.Dispose();
            instancesBuffer?.Dispose();
            for (int i = 0; i < retiredBuffers.Count; i++)
                retiredBuffers[i].Buffer.Dispose();
            retiredBuffers.Clear();
            renderData.Dispose();
            groupIds.Dispose();
            foreach (var v in views.Values) v.Dispose();
            foreach (var c in clipList)
            {
                if (Application.isPlaying) Object.Destroy(c.Material);
                else Object.DestroyImmediate(c.Material);
            }
            if (Application.isPlaying) Object.Destroy(quad);
            else Object.DestroyImmediate(quad);
        }
    }
}
