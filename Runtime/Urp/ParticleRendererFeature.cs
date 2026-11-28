using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

using BrgParticle;
using BrgParticle.Runtime.Rendering;

namespace BrgParticle.Runtime.Urp
{
    [Flags]
    internal enum ParticlePassDemand { None = 0, Under = 1, Weighted = 2, Distort = 4 }

    internal interface IParticleComputeDispatch
    {
        void RecordComputePass(RenderGraph graph, Camera camera);
        void ExecuteComputePass(CommandBuffer cmd, Camera camera);
    }

    public sealed class ParticleRendererFeature : ScriptableRendererFeature
    {
        private static readonly Dictionary<BrgRegistry, ParticlePassDemand> Demand = new Dictionary<BrgRegistry, ParticlePassDemand>();
        private static readonly List<IParticleComputeDispatch> ComputeDispatchers = new List<IParticleComputeDispatch>();
        private static RenderPipelineAsset cachedPipeline;
        private static bool cachedHasFeature;
        private static int cachedFrame = -1;

        [Tooltip("Render weighted transparency at half resolution with depth-aware upsampling.")]
        public bool HalfResolutionOit;
        private Material composite;
        private ParticleComputePass computePass;
        private ParticleRenderPass under, oit, distortion;

        internal static bool HasFeature
        {
            get
            {
                var current = GraphicsSettings.currentRenderPipeline;
                if (current == cachedPipeline && cachedFrame == Time.frameCount)
                    return cachedHasFeature;
                cachedPipeline = current;
                cachedFrame = Time.frameCount;
                cachedHasFeature = EvaluateHasFeature(current);
                return cachedHasFeature;
            }
        }

        private static bool EvaluateHasFeature(RenderPipelineAsset current)
        {
            if (current is not UniversalRenderPipelineAsset pipeline)
                return false;
            bool configured = false;
            foreach (var renderer in pipeline.rendererDataList)
            {
                if (renderer == null)
                    continue;
                bool hasFeature = false;
                foreach (var feature in renderer.rendererFeatures)
                {
                    if (feature is not ParticleRendererFeature { isActive: true })
                        continue;
                    hasFeature = true;
                    break;
                }
                if (!hasFeature)
                    return false;
                configured = true;
            }
            return configured;
        }

        internal static GraphicsFormat RevealFormat =>
            SystemInfo.IsFormatSupported(GraphicsFormat.R8_UNorm, GraphicsFormatUsage.Blend)
                ? GraphicsFormat.R8_UNorm
                : GraphicsFormat.R16_SFloat;

        internal static bool WeightedSupported => SystemInfo.supportedRenderTargetCount >= 2 &&
            SystemInfo.supportsSeparatedRenderTargetsBlend &&
            SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, GraphicsFormatUsage.Blend) &&
            (SystemInfo.IsFormatSupported(GraphicsFormat.R8_UNorm, GraphicsFormatUsage.Blend) ||
             SystemInfo.IsFormatSupported(GraphicsFormat.R16_SFloat, GraphicsFormatUsage.Blend));

        internal static bool DistortionSupported => SystemInfo.IsFormatSupported(
            GraphicsFormat.R16G16B16A16_SFloat, GraphicsFormatUsage.Blend);

        internal static void RegisterDemand(BrgRegistry registry, ParticlePassDemand demand)
        {
            if (demand == ParticlePassDemand.None)
                Demand.Remove(registry);
            else
                Demand[registry] = demand;
        }

        internal static void RegisterCompute(IParticleComputeDispatch dispatcher)
        {
            if (!ComputeDispatchers.Contains(dispatcher))
                ComputeDispatchers.Add(dispatcher);
        }

        internal static void UnregisterCompute(IParticleComputeDispatch dispatcher)
        {
            ComputeDispatchers.Remove(dispatcher);
        }

        public override void Create()
        {
            cachedFrame = -1;
            if (composite != null)
                CoreUtils.Destroy(composite);
            composite = CoreUtils.CreateEngineMaterial(Resources.Load<Shader>("BrgParticle/ParticleComposite"));
            computePass = new ParticleComputePass(ComputeDispatchers);
            under = new ParticleRenderPass(ParticlePassDemand.Under, composite, (RenderPassEvent)((int)RenderPassEvent.BeforeRenderingTransparents - 2));
            oit = new ParticleRenderPass(ParticlePassDemand.Weighted, composite, (RenderPassEvent)((int)RenderPassEvent.BeforeRenderingTransparents - 1));
            distortion = new ParticleRenderPass(ParticlePassDemand.Distort, composite, (RenderPassEvent)((int)RenderPassEvent.BeforeRenderingTransparents - 3));
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (ComputeDispatchers.Count > 0)
                renderer.EnqueuePass(computePass);

            ParticlePassDemand flags = ParticlePassDemand.None;
            foreach (var world in Demand)
                flags |= world.Value;
            if ((flags & ParticlePassDemand.Distort) != 0)
                renderer.EnqueuePass(distortion);
            if ((flags & ParticlePassDemand.Under) != 0)
                renderer.EnqueuePass(under);
            if ((flags & ParticlePassDemand.Weighted) != 0)
            {
                oit.HalfResolution = HalfResolutionOit && !renderingData.cameraData.xr.enabled;
                renderer.EnqueuePass(oit);
            }
        }

        protected override void Dispose(bool disposing)
        {
            cachedFrame = -1;
            CoreUtils.Destroy(composite);
            composite = null;
        }
    }

    internal sealed class ParticleComputePass : ScriptableRenderPass
    {
        private readonly List<IParticleComputeDispatch> dispatchers;

        public ParticleComputePass(List<IParticleComputeDispatch> dispatchers)
        {
            this.dispatchers = dispatchers;
            renderPassEvent = RenderPassEvent.BeforeRenderingOpaques;
        }

        public override void RecordRenderGraph(RenderGraph graph, ContextContainer frameData)
        {
            if (dispatchers.Count == 0)
                return;
            var camera = frameData.Get<UniversalCameraData>().camera;
            for (int i = 0; i < dispatchers.Count; i++)
                dispatchers[i].RecordComputePass(graph, camera);
        }

#pragma warning disable CS0672, CS0618
        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            if (dispatchers.Count == 0)
                return;
            var cmd = CommandBufferPool.Get("BRG Particle Compute");
            var camera = renderingData.cameraData.camera;
            for (int i = 0; i < dispatchers.Count; i++)
                dispatchers[i].ExecuteComputePass(cmd, camera);
            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }
#pragma warning restore CS0672, CS0618
    }

    internal sealed class ParticleRenderPass : ScriptableRenderPass
    {
        private static readonly int AccumId = Shader.PropertyToID("_BrgParticleAccum");
        private static readonly int RevealId = Shader.PropertyToID("_BrgParticleReveal");
        private static readonly int DistortId = Shader.PropertyToID("_BrgParticleDistort");
        private static readonly int ScreenId = Shader.PropertyToID("_BrgParticleScreen");
        private readonly ParticlePassDemand mode;
        private readonly ShaderTagId tag;
        private readonly Material compositor;
        private readonly string passName;
        public bool HalfResolution;

        private sealed class DrawData
        {
            public RendererListHandle Objects;
            public Vector4 Screen;
        }

        private sealed class CompositeData
        {
            public Material Material;
            public int Pass;
            public Vector4 Screen;
        }

        public ParticleRenderPass(ParticlePassDemand mode, Material compositor, RenderPassEvent timing)
        {
            this.mode = mode;
            this.compositor = compositor;
            passName = mode switch
            {
                ParticlePassDemand.Weighted => "BRG Particle OIT",
                ParticlePassDemand.Distort => "BRG Particle Distortion",
                _ => "BRG Particle Additive Under"
            };
            renderPassEvent = timing;
            tag = new ShaderTagId(mode == ParticlePassDemand.Weighted ? "BrgParticleOit"
                : mode == ParticlePassDemand.Distort ? "BrgParticleDistortion" : "BrgParticleUnder");
            ConfigureInput(mode == ParticlePassDemand.Distort ? ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Color
                : ScriptableRenderPassInput.Depth);
        }

        public override void RecordRenderGraph(RenderGraph graph, ContextContainer frameData)
        {
            var resources = frameData.Get<UniversalResourceData>();
            var camera = frameData.Get<UniversalCameraData>();
            var rendering = frameData.Get<UniversalRenderingData>();
            var lights = frameData.Get<UniversalLightData>();
            var drawing = RenderingUtils.CreateDrawingSettings(tag, rendering, camera, lights, SortingCriteria.OptimizeStateChanges);
            var filter = new FilteringSettings(RenderQueueRange.transparent, camera.camera.cullingMask);
            var list = graph.CreateRendererList(new RendererListParams(rendering.cullResults, drawing, filter));

            bool oit = mode == ParticlePassDemand.Weighted;
            bool distortion = mode == ParticlePassDemand.Distort;
            bool customTarget = oit || distortion;
            bool msaa = camera.cameraTargetDescriptor.msaaSamples > 1;
            bool half = oit && HalfResolution && resources.cameraDepthTexture.IsValid();
            bool manualDepth = half || (customTarget && msaa && resources.cameraDepthTexture.IsValid());
            int width = camera.cameraTargetDescriptor.width;
            int height = camera.cameraTargetDescriptor.height;
            if (half)
            {
                width = Mathf.Max(1, (width + 1) / 2);
                height = Mathf.Max(1, (height + 1) / 2);
            }
            Vector4 screen = new Vector4(1f / width, 1f / height, manualDepth ? 1 : 0, 0);
            TextureHandle accumulation = default, reveal = default;
            if (customTarget)
            {
                var descriptor = graph.GetTextureDesc(resources.activeColorTexture);
                descriptor.msaaSamples = MSAASamples.None;
                descriptor.bindTextureMS = false;
                if (half)
                {
                    descriptor.sizeMode = TextureSizeMode.Explicit;
                    descriptor.width = width;
                    descriptor.height = height;
                }
                descriptor.colorFormat = GraphicsFormat.R16G16B16A16_SFloat;
                descriptor.depthBufferBits = DepthBits.None;
                descriptor.enableRandomWrite = false;
                descriptor.clearBuffer = true;
                descriptor.clearColor = Color.clear;
                descriptor.name = oit ? "BRG Particle Accumulation" : "BRG Particle Distortion";
                accumulation = graph.CreateTexture(descriptor);
                if (oit)
                {
                    descriptor.name = "BRG Particle Revealage";
                    descriptor.colorFormat = ParticleRendererFeature.RevealFormat;
                    descriptor.clearColor = Color.white;
                    reveal = graph.CreateTexture(descriptor);
                }
            }

            using (var builder = graph.AddRasterRenderPass<DrawData>(passName, out var data))
            {
                data.Objects = list;
                data.Screen = screen;
                builder.UseRendererList(list);
                builder.SetRenderAttachment(customTarget ? accumulation : resources.activeColorTexture, 0,
                    customTarget ? AccessFlags.Write : AccessFlags.ReadWrite);
                if (oit)
                    builder.SetRenderAttachment(reveal, 1, AccessFlags.Write);
                if (!manualDepth && resources.activeDepthTexture.IsValid())
                    builder.SetRenderAttachmentDepth(resources.activeDepthTexture, AccessFlags.Read);
                if (resources.cameraDepthTexture.IsValid() && (manualDepth || !resources.cameraDepthTexture.Equals(resources.activeDepthTexture)))
                    builder.UseTexture(resources.cameraDepthTexture, AccessFlags.Read);
                if (customTarget)
                {
                    builder.SetGlobalTextureAfterPass(accumulation, oit ? AccumId : DistortId);
                    if (oit)
                        builder.SetGlobalTextureAfterPass(reveal, RevealId);
                    builder.AllowPassCulling(false);
                }
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(static (DrawData pass, RasterGraphContext context) =>
                {
                    context.cmd.SetGlobalVector(ScreenId, pass.Screen);
                    context.cmd.DrawRendererList(pass.Objects);
                });
            }
            if (!customTarget)
                return;

            if (distortion && !resources.cameraOpaqueTexture.IsValid())
                return;
            using (var builder = graph.AddRasterRenderPass<CompositeData>("BRG Particle Composite", out var data))
            {
                data.Material = compositor;
                data.Pass = oit ? 0 : 1;
                data.Screen = new Vector4(1f / width, 1f / height, half ? 1 : 0, 0);
                builder.UseTexture(accumulation, AccessFlags.Read);
                if (oit)
                    builder.UseTexture(reveal, AccessFlags.Read);
                if (distortion)
                    builder.UseTexture(resources.cameraOpaqueTexture, AccessFlags.Read);
                if (half && resources.cameraDepthTexture.IsValid())
                    builder.UseTexture(resources.cameraDepthTexture, AccessFlags.Read);
                builder.SetRenderAttachment(resources.activeColorTexture, 0, AccessFlags.ReadWrite);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(static (CompositeData pass, RasterGraphContext context) =>
                {
                    context.cmd.SetGlobalVector(ScreenId, pass.Screen);
                    context.cmd.DrawProcedural(Matrix4x4.identity, pass.Material, pass.Pass, MeshTopology.Triangles, 3);
                });
            }
        }
    }
}
