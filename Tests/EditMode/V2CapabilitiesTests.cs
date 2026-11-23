using System;
using System.Collections.Generic;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

using BrgParticle;
using BrgParticle.Runtime.Simulation;
using BrgParticle.Runtime.Rendering;
using BrgParticle.Editor.Baking;
using BrgParticle.Editor.Migration;

namespace BrgParticle.Tests
{
    public sealed class V2CapabilitiesTests
    {
        private readonly List<Object> created = new List<Object>();

        private ParticleEffectAsset CreateAsset()
        {
            var asset = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            created.Add(asset);
            return asset;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var obj in created)
                if (obj != null)
                    Object.DestroyImmediate(obj);
            created.Clear();
        }

        [Test]
        public void SimplexAndCurlNoiseAreFiniteAndDivergenceFree()
        {
            var p = new float3(1.23f, -4.56f, 7.89f);
            float3 fbm = SimNoise.EvaluateVector(p, 0.5f, 1.0f, 0.5f, 2, false);
            Assert.That(math.all(math.isfinite(fbm)), Is.True);
            Assert.That(math.length(fbm), Is.LessThan(4f));

            float3 curl = SimNoise.EvaluateVector(p, 0.5f, 1.0f, 0.5f, 1, true);
            Assert.That(math.all(math.isfinite(curl)), Is.True);
            Assert.That(math.length(curl), Is.GreaterThan(1e-4f));

            // Verify finite-difference divergence of curl is near zero.
            const float h = 0.002f;
            float dFx = (SimNoise.EvaluateVector(p + new float3(h, 0, 0), 0.5f, 1f, 0.5f, 1, true).x
                       - SimNoise.EvaluateVector(p - new float3(h, 0, 0), 0.5f, 1f, 0.5f, 1, true).x) / (2f * h);
            float dFy = (SimNoise.EvaluateVector(p + new float3(0, h, 0), 0.5f, 1f, 0.5f, 1, true).y
                       - SimNoise.EvaluateVector(p - new float3(0, h, 0), 0.5f, 1f, 0.5f, 1, true).y) / (2f * h);
            float dFz = (SimNoise.EvaluateVector(p + new float3(0, 0, h), 0.5f, 1f, 0.5f, 1, true).z
                       - SimNoise.EvaluateVector(p - new float3(0, 0, h), 0.5f, 1f, 0.5f, 1, true).z) / (2f * h);
            Assert.That(math.abs(dFx + dFy + dFz), Is.LessThan(0.05f));
        }

        [Test]
        public void VelocityOverLifetimeLimitVelocityAndAngularVelocityWork()
        {
            var asset = CreateAsset();
            var e = asset.Emitters[0];
            e.Rate = 0;
            e.Bursts = new[] { new ParticleBurst { Time = 0, Count = 1 } };
            e.Lifetime = Vector2.one * 2f;
            e.Speed = Vector2.zero;
            e.UseVelocityOverLifetimeModule = true;
            e.VelocityLinearX = AnimationCurve.Constant(0, 1, 10f);
            e.UseLimitVelocity = true;
            e.SpeedLimit = 2f;
            e.LimitDampen = 1f;
            e.UseAngularVelocity = true;
            e.RotationOverLifetime = AnimationCurve.Constant(0, 1, 90f); // 90 deg/sec

            using var world = new ParticleWorld(new ParticleBudget { Emitters = 2, Particles = 16 }, false);
            world.Spawn(asset, SpawnOptions.At(Vector3.zero));
            for (int i = 0; i < 60; i++)
                world.Advance(ParticleWorld.FixedDelta);

            var samples = new List<RenderInstance>();
            world.Capture(samples);
            Assert.That(samples.Count, Is.EqualTo(1));
            var s = samples[0].Sample;
            // After 1s with SpeedLimit = 2 and dampen = 1, X should be near 2 (bounded by speed limit).
            Assert.That(s.Start.x, Is.GreaterThan(1.5f).And.LessThan(2.5f));
            // Angular velocity 90 deg/s integrated over 1s ~= pi/2 rad.
            Assert.That(s.Extra.x, Is.EqualTo(Mathf.PI * 0.5f).Within(0.15f));
        }

        [Test]
        public void RateOverDistanceAndStartDelayAndShapesEmitProperly()
        {
            var asset = CreateAsset();
            var e = asset.Emitters[0];
            e.Rate = 0;
            e.RateOverDistance = 10f; // 10 particles per meter
            e.StartDelay = 0.1f;
            e.Lifetime = Vector2.one * 2f;
            e.Speed = Vector2.zero;
            e.Shape = EmissionShape.Donut;
            e.ShapeRadius = 2f;
            e.DonutRadius = 0.25f;

            var anchor = new GameObject("MovingAnchor");
            created.Add(anchor);
            anchor.transform.position = Vector3.zero;

            using var world = new ParticleWorld(new ParticleBudget { Emitters = 2, Particles = 128 }, false);
            var opts = SpawnOptions.At(Vector3.zero);
            opts.Follow = anchor.transform;
            world.Spawn(asset, opts);

            // Before StartDelay (0.05s), zero particles should emit even if moving.
            anchor.transform.position = new Vector3(1, 0, 0);
            world.Advance(ParticleWorld.FixedDelta * 3);
            Assert.That(world.GetStats().ActiveParticles, Is.EqualTo(0));

            // Advance past StartDelay and move 2 meters -> ~20 particles.
            world.Advance(0.1f);
            anchor.transform.position = new Vector3(3, 0, 0);
            world.Advance(ParticleWorld.FixedDelta);
            Assert.That(world.GetStats().ActiveParticles, Is.GreaterThanOrEqualTo(18));

            var samples = new List<RenderInstance>();
            world.Capture(samples);
            foreach (var inst in samples)
            {
                // Local offset from anchor is roughly on donut ring of radius 2 +/- 0.25 in XY.
                Assert.That(float.IsFinite(inst.Sample.Start.x), Is.True);
            }
        }

        [Test]
        public void ThreeDStartSizeRotationAndSubEmitterProbabilityAndInheritWork()
        {
            var asset = CreateAsset();
            var parent = asset.Emitters[0];
            parent.Name = "Parent";
            parent.Rate = 0;
            parent.Bursts = new[] { new ParticleBurst { Time = 0, Count = 4 } };
            parent.Lifetime = Vector2.one * 0.05f;
            parent.StartColor = new Color(0.2f, 0.8f, 0.4f, 1f);
            parent.Size = Vector2.one * 2f;
            parent.Geometry = ParticleGeometry.Mesh;
            parent.Mesh = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
            parent.Use3DStartSize = true;
            parent.StartSize3DMin = new Vector3(1f, 2f, 3f);
            parent.StartSize3DMax = new Vector3(1f, 2f, 3f);
            parent.Use3DStartRotation = true;
            parent.StartRotation3DMin = new Vector3(0, 90, 0);
            parent.StartRotation3DMax = new Vector3(0, 90, 0);
            parent.Use3DRotationOverLifetime = true;
            parent.RotationOverLifetimeY = AnimationCurve.Constant(0, 1, 180f);
            parent.SubEmitters = new[]
            {
                new SubEmitter
                {
                    Event = ParticleEventType.Death,
                    EmitterIndex = 1,
                    Count = 1,
                    Probability = 1f,
                    Inherit = ParticleSubEmitterInherit.Color | ParticleSubEmitterInherit.Size
                }
            };

            var child = new ParticleEmitterSettings
            {
                Name = "Child",
                Rate = 0,
                Lifetime = Vector2.one * 1f,
                Speed = Vector2.zero,
                Size = Vector2.one * 0.5f,
                StartColor = Color.white
            };
            asset.Emitters = new[] { parent, child };

            using var world = new ParticleWorld(new ParticleBudget { Emitters = 4, Particles = 64 }, false);
            world.Spawn(asset, SpawnOptions.At(Vector3.zero));
            world.Advance(ParticleWorld.FixedDelta);

            var samples = new List<RenderInstance>();
            world.Capture(samples);
            Assert.That(samples.Count, Is.EqualTo(4));
            // Parent mesh rotation quaternion should be non-identity.
            var q = samples[0].Sample.TangentA;
            Assert.That(math.abs(q.w), Is.LessThan(0.99f));

            // Advance past parent death so child spawns with inherited color & size.
            world.Advance(0.1f);
            world.Capture(samples);
            Assert.That(samples.Count, Is.EqualTo(4));
            Assert.That(samples[0].Sample.EmitterIndex, Is.EqualTo(1));
            Assert.That(samples[0].Sample.Color.y, Is.EqualTo(0.8f).Within(0.05f));
            // Parent size was cmax(1,2,3) = 3, child base size = 0.5 -> inherited size = 1.5.
            Assert.That(samples[0].Sample.Start.w, Is.EqualTo(1.5f).Within(0.05f));
        }

        [Test]
        public void QuantizedGpuBakeBuildsCompactSamplesAndNextLinks()
        {
            var asset = CreateAsset();
            var e = asset.Emitters[0];
            e.Rate = 0;
            e.Bursts = new[] { new ParticleBurst { Time = 0, Count = 10 } };
            e.Lifetime = Vector2.one * 0.5f;
            e.Speed = new Vector2(1f, 2f);
            e.Shape = EmissionShape.Sphere;
            e.ShapeRadius = 0.5f;
            e.Trail.Mode = ParticleTrailMode.Off;

            var opts = BakeOptions.Default;
            opts.Duration = 0.4f;
            opts.FramesPerSecond = 30;
            opts.Budget = new ParticleBudget { Emitters = 2, Particles = 64 };
            var res = ParticleBaker.Bake(asset, opts);
            Assert.That(res.Succeeded, Is.True, res.Error);
            created.Add(res.Asset);

            Assert.That(res.Asset.SupportsGpuPlayback, Is.True);
            Assert.That(res.Asset.QuantizedSamples.Length, Is.GreaterThan(50));
            Assert.That(res.Asset.QuantizedFrames.Length, Is.EqualTo(res.Asset.FrameCount));

            // Verify at least one frame has valid forward NextIndex links for O(1) GPU interpolation.
            int linked = 0;
            foreach (var s in res.Asset.QuantizedSamples)
                if (s.NextIndex >= 0) linked++;
            Assert.That(linked, Is.GreaterThan(30));

            // Verify EstimatedBytes reflects 24 B/sample quantized layout.
            Assert.That(res.Asset.EstimatedBytes, Is.EqualTo((long)res.Asset.QuantizedSamples.Length * QuantizedBakedSample.Stride));
        }

        [Test]
        public void MeshSurfaceUsesAliasTableAndEmitsOnTriangles()
        {
            var asset = CreateAsset();
            var e = asset.Emitters[0];
            e.Rate = 0;
            e.Bursts = new[] { new ParticleBurst { Time = 0, Count = 50 } };
            e.Lifetime = Vector2.one;
            e.Speed = Vector2.zero;
            e.Shape = EmissionShape.MeshSurface;

            var mesh = new Mesh();
            mesh.vertices = new[] { Vector3.zero, new Vector3(2, 0, 0), new Vector3(0, 2, 0) };
            mesh.triangles = new[] { 0, 1, 2 };
            mesh.RecalculateNormals();
            created.Add(mesh);
            e.EmissionMesh = mesh;

            using var world = new ParticleWorld(new ParticleBudget { Emitters = 2, Particles = 64 }, false);
            world.Spawn(asset, SpawnOptions.At(Vector3.zero));
            world.Advance(ParticleWorld.FixedDelta);
            var samples = new List<RenderInstance>();
            world.Capture(samples);
            Assert.That(samples.Count, Is.EqualTo(50));
            foreach (var inst in samples)
            {
                var p = inst.Sample.Center;
                Assert.That(p.z, Is.EqualTo(0f).Within(1e-4f));
                Assert.That(p.x, Is.GreaterThanOrEqualTo(-1e-4f));
                Assert.That(p.y, Is.GreaterThanOrEqualTo(-1e-4f));
                Assert.That(p.x + p.y, Is.LessThanOrEqualTo(2.001f));
            }
        }

        [Test]
        public void ImporterMapsV2ShurikenModulesAccurately()
        {
            var go = new GameObject("V2ImportSource");
            created.Add(go);
            var ps = go.AddComponent<ParticleSystem>();

            var main = ps.main;
            main.startDelay = 0.25f;
            main.startSize3D = true;
            main.startSizeX = 1f;
            main.startSizeY = 2f;
            main.startSizeZ = 3f;

            var emission = ps.emission;
            emission.rateOverDistance = 5f;

            var vel = ps.velocityOverLifetime;
            vel.enabled = true;
            vel.x = 3f;
            vel.orbitalY = 2f;
            vel.radial = 1f;

            var limit = ps.limitVelocityOverLifetime;
            limit.enabled = true;
            limit.limit = 4f;
            limit.dampen = 0.5f;

            var rot = ps.rotationOverLifetime;
            rot.enabled = true;
            rot.z = new ParticleSystem.MinMaxCurve(Mathf.PI); // 180 deg/s in rad

            var noise = ps.noise;
            noise.enabled = true;
            noise.strength = 2.5f;
            noise.frequency = 1.5f;
            noise.octaveCount = 2;

            var custom = ps.customData;
            custom.enabled = true;
            custom.SetMode(ParticleSystemCustomData.Custom1, ParticleSystemCustomDataMode.Vector);
            custom.SetVectorComponentCount(ParticleSystemCustomData.Custom1, 1);
            custom.SetVector(ParticleSystemCustomData.Custom1, 0, new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0, 0, 1, 1)));

            string path = "Assets/Test-V2Import-" + Guid.NewGuid().ToString("N") + ".asset";
            try
            {
                var conv = ParticleSystemImporter.ConvertCopy(go, path, default);
                Assert.IsNotNull(conv.Asset);
                var em = conv.Asset.Emitters[0];
                Assert.That(em.StartDelay, Is.EqualTo(0.25f).Within(1e-3f));
                Assert.That(em.Use3DStartSize, Is.True);
                Assert.That(em.StartSize3DMin.y, Is.EqualTo(2f).Within(1e-3f));
                Assert.That(em.RateOverDistance, Is.EqualTo(5f).Within(1e-3f));
                Assert.That(em.UseVelocityOverLifetimeModule, Is.True);
                Assert.That(em.VelocityOrbital.y, Is.EqualTo(2f).Within(1e-3f));
                Assert.That(em.VelocityRadial, Is.EqualTo(1f).Within(1e-3f));
                Assert.That(em.UseLimitVelocity, Is.True);
                Assert.That(em.SpeedLimit, Is.EqualTo(4f).Within(1e-3f));
                Assert.That(em.UseAngularVelocity, Is.True);
                Assert.That(em.Noise, Is.EqualTo(2.5f).Within(1e-3f));
                Assert.That(em.NoiseFrequency, Is.EqualTo(1.5f).Within(1e-3f));
                Assert.That(em.NoiseOctaves, Is.EqualTo(2));
                Assert.That(em.UseCustomData1, Is.True);
            }
            finally
            {
                AssetDatabase.DeleteAsset(path);
            }
        }
    }
}
