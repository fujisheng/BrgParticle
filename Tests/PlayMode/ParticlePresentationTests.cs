using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.TestTools;

using BrgParticle;

namespace BrgParticle.Tests
{
    public sealed class ParticlePresentationTests
    {
        [UnityTest]
        public IEnumerator AuthoringPlaysThroughWorldAndStops()
        {
            var configuration = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            configuration.Emitters[0].Rate = 0;
            configuration.Emitters[0].Lifetime = Vector2.one * .05f;
            var sceneObject = new GameObject("Effects sample");
            sceneObject.SetActive(false);
            var host = sceneObject.AddComponent<ParticleWorldBehaviour>();
            host.Capacity = new ParticleBudget { Particles = 8, Emitters = 4, Trajectories = 4 };
            var emitter = sceneObject.AddComponent<EmitterAuthoring>();
            emitter.Host = host;
            emitter.Effect = configuration;
            emitter.Backend = ParticleBackend.Burst;
            sceneObject.SetActive(true);
            try
            {
                Assert.IsTrue(emitter.Handle.IsValid);
                Assert.That(host.World.EmitBurst(emitter.Handle, 0, 1), Is.EqualTo(ParticleCommandStatus.Queued));
                host.World.Advance(0);
                Assert.That(host.World.GetStats().ActiveParticles, Is.EqualTo(1));
                emitter.Stop();
                for (int i = 0; i < 6; i++)
                    host.World.Advance(ParticleWorld.FixedDelta);
                Assert.IsFalse(host.World.IsAlive(emitter.Handle));
            }
            finally
            {
                Object.Destroy(sceneObject);
                Object.Destroy(configuration);
            }
            yield return null;
        }

        [UnityTest]
        public IEnumerator WorldDisposalCanRepeatWithoutSharingHandles()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            var capacity = new ParticleBudget { Particles = 4, Emitters = 1, Trajectories = 1 };
            EffectHandle old = default;
            try
            {
                for (int i = 0; i < 100; i++)
                {
                    using var world = new ParticleWorld(capacity, false);
                    var value = world.Spawn(effect, SpawnOptions.At(Vector3.zero));
                    Assert.That(world.Clear(old), Is.EqualTo(ParticleCommandStatus.InvalidHandle));
                    Assert.IsTrue(world.IsAlive(value));
                    Assert.That(world.GetStats().ActiveEffects, Is.EqualTo(1));
                    old = value;
                }
            }
            finally
            {
                Object.Destroy(effect);
            }
            yield return null;
        }

        [UnityTest]
        public IEnumerator UberDissolvePreservesCustomShaderAndCustom1Stream()
        {
            RenderPipelineAsset prevDefault = GraphicsSettings.defaultRenderPipeline;
            RenderPipelineAsset prevQuality = QualitySettings.renderPipeline;
            UniversalRendererData tempRenderer = null;
            UniversalRenderPipelineAsset tempPipeline = null;
            if (GraphicsSettings.currentRenderPipeline == null)
            {
                tempRenderer = ScriptableObject.CreateInstance<UniversalRendererData>();
                tempPipeline = UniversalRenderPipelineAsset.Create(tempRenderer);
                tempPipeline.useSRPBatcher = true;
                GraphicsSettings.defaultRenderPipeline = tempPipeline;
                QualitySettings.renderPipeline = tempPipeline;
            }

            var shader = Resources.Load<Shader>("BrgParticle/ParticleUber") ?? Shader.Find("BrgParticle/Uber");
            Assert.IsNotNull(shader, "BrgParticle/Uber shader should load.");

            var mat = new Material(shader) { enableInstancing = true };
            mat.EnableKeyword("_DISSOLVE_ON");
            mat.SetFloat("_UseDissolve", 1f);
            mat.SetColor("_BaseColor", Color.red);
            mat.SetFloat("_DissolveAmount", 0f);
            mat.SetFloat("_DissolveUseCustom1X", 1f);
            mat.SetFloat("_DissolveSoftness", 0.05f);
            mat.SetFloat("_DissolveEdgeWidth", 0.35f);
            mat.SetColor("_DissolveEdgeColor", new Color(0f, 1.5f, 0f, 1f));
            mat.SetFloat("_Src", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
            mat.SetFloat("_Dst", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);

            string tag = mat.GetTag("BrgParticle", false);
            Assert.That(tag, Is.EqualTo("true").IgnoreCase);

            var camGo = new GameObject("UberTestCam");
            var cam = camGo.AddComponent<Camera>();
            cam.transform.position = new Vector3(0, 0, -10);
            cam.orthographic = true;
            cam.orthographicSize = 1f;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.black;
            var rt = new RenderTexture(64, 64, 24, RenderTextureFormat.ARGB32);
            cam.targetTexture = rt;

            var asset = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            var em = asset.Emitters[0];
            em.Rate = 0;
            em.Lifetime = Vector2.one;
            em.Speed = Vector2.zero;
            em.Size = Vector2.one * 0.6f;
            em.StartColor = Color.white;
            em.Shape = EmissionShape.Point;
            em.Material = mat;
            em.Blend = ParticleBlend.Alpha;
            em.UseCustomData1 = true;
            em.Custom1X = AnimationCurve.Constant(0, 1, 0.85f);

            using var world = new ParticleWorld(new ParticleBudget { Particles = 16, Emitters = 4 }, true);
            try
            {
                var h = world.Spawn(asset, SpawnOptions.At(Vector3.zero));
                world.EmitBurst(h, 0, 1);
                world.Advance(ParticleWorld.FixedDelta);
                cam.Render();
                yield return null;

                var prev = RenderTexture.active;
                RenderTexture.active = rt;
                var tex = new Texture2D(64, 64, TextureFormat.RGBA32, false);
                tex.ReadPixels(new Rect(0, 0, 64, 64), 0, 0);
                tex.Apply();
                RenderTexture.active = prev;
                var px = tex.GetPixel(32, 32);
                Object.Destroy(tex);
                Assert.That(px.r, Is.GreaterThan(0.7f), $"Expected strong red channel, got {px}");
                Assert.That(px.g, Is.GreaterThan(0.45f), $"Expected strong green dissolve edge from Custom1.x, got {px}");
                Assert.That(px.b, Is.LessThan(0.25f), $"Expected low blue channel, got {px}");
            }
            finally
            {
                Object.Destroy(camGo);
                Object.Destroy(rt);
                Object.Destroy(asset);
                Object.Destroy(mat);
                if (tempPipeline != null)
                {
                    GraphicsSettings.defaultRenderPipeline = prevDefault;
                    QualitySettings.renderPipeline = prevQuality;
                    Object.Destroy(tempPipeline);
                    Object.Destroy(tempRenderer);
                }
            }
        }
    }
}
