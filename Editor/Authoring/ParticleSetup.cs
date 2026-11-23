using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

using BrgParticle;
using BrgParticle.Runtime.Compute;
using BrgParticle.Runtime.Urp;

namespace BrgParticle.Editor.Authoring
{
    public static class ParticleSetup
    {
        [MenuItem("Tools/BRG Particle/Validate Rendering Setup")]
        public static void Validate()
        {
            if (!(GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset pipeline))
            {
                Debug.LogError("BrgParticle requires a Universal Render Pipeline asset.");
                return;
            }
            if (!pipeline.useSRPBatcher)
                Debug.LogError("Enable SRP Batcher on the active Universal Render Pipeline asset.");
            if (EditorGraphicsSettings.batchRendererGroupShaderStrippingMode != BatchRendererGroupStrippingMode.KeepAll)
                Debug.LogError("Set Project Settings > Graphics > BatchRendererGroup Variants to Keep All.");
            if (!ParticleRendererFeature.HasFeature)
                Debug.LogWarning("Add Particle Renderer Feature to each Universal Renderer using OIT, distortion or pre-OIT additive particles.");
            if (pipeline.useSRPBatcher &&
                EditorGraphicsSettings.batchRendererGroupShaderStrippingMode == BatchRendererGroupStrippingMode.KeepAll)
                Debug.Log($"BRG settings ready. Buffer target {BatchRendererGroup.BufferTarget}. " +
                    $"Indirect {ComputeParticleSimulator.Supported}. Weighted OIT {ParticleRendererFeature.WeightedSupported}.");
        }
    }
}
