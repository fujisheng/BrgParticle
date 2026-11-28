using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

using BrgParticle;
using BrgParticle.Runtime.Rendering;
using BrgParticle.Runtime.Simulation;

namespace BrgParticle.Tests
{
    public sealed class MathematicalParityTests
    {
        [Test]
        public void SrgbToLinearPreserveHdr_ConvertsSdrAndPreservesHdr()
        {
            float4 input = new float4(0.5f, 0.25f, 4.0f, 0.8f);
            float4 result = SimNoise.SrgbToLinearPreserveHdr(input);

            Assert.That(result.x, Is.EqualTo(Mathf.GammaToLinearSpace(0.5f)).Within(1e-4f));
            Assert.That(result.y, Is.EqualTo(Mathf.GammaToLinearSpace(0.25f)).Within(1e-4f));
            Assert.That(result.z, Is.EqualTo(4.0f).Within(1e-5f));
            Assert.That(result.w, Is.EqualTo(0.8f).Within(1e-5f));

            // Full SDR range polynomial parity check against Unity's Mathf.GammaToLinearSpace
            for (int i = 0; i <= 100; i++)
            {
                float s = i / 100f;
                float4 c = SimNoise.SrgbToLinearPreserveHdr(new float4(s, s, s, 1f));
                Assert.That(c.x, Is.EqualTo(Mathf.GammaToLinearSpace(s)).Within(1e-4f), $"sRGB={s}");
            }
        }

        [Test]
        public void SimNoise_EvaluateVector4_MatchesEvaluateVector()
        {
            float3 p0 = new float3(0.37f, -1.91f, 2.45f);
            float3 p1 = new float3(-4.12f, 3.66f, -0.83f);
            float3 p2 = new float3(7.29f, 0.14f, 5.51f);
            float3 p3 = new float3(-2.05f, -6.77f, 1.18f);
            float4 t = new float4(0.25f, 1.4f, 3.75f, 9.1f);

            for (int oct = 1; oct <= 3; oct++)
            {
                SimNoise.EvaluateVector4(
                    new float4(p0.x, p1.x, p2.x, p3.x),
                    new float4(p0.y, p1.y, p2.y, p3.y),
                    new float4(p0.z, p1.z, p2.z, p3.z),
                    t, 1.35f, 0.6f, oct,
                    out float4 nx, out float4 ny, out float4 nz);

                float3[] expected =
                {
                    SimNoise.EvaluateVector(p0, t.x, 1.35f, 0.6f, oct, false),
                    SimNoise.EvaluateVector(p1, t.y, 1.35f, 0.6f, oct, false),
                    SimNoise.EvaluateVector(p2, t.z, 1.35f, 0.6f, oct, false),
                    SimNoise.EvaluateVector(p3, t.w, 1.35f, 0.6f, oct, false)
                };

                float3[] actual =
                {
                    new float3(nx.x, ny.x, nz.x),
                    new float3(nx.y, ny.y, nz.y),
                    new float3(nx.z, ny.z, nz.z),
                    new float3(nx.w, ny.w, nz.w)
                };

                for (int k = 0; k < 4; k++)
                {
                    Assert.That(actual[k].x, Is.EqualTo(expected[k].x).Within(1e-5f), $"oct={oct} k={k} x");
                    Assert.That(actual[k].y, Is.EqualTo(expected[k].y).Within(1e-5f), $"oct={oct} k={k} y");
                    Assert.That(actual[k].z, Is.EqualTo(expected[k].z).Within(1e-5f), $"oct={oct} k={k} z");
                }
            }
        }

        [Test]
        public void LimitVelocity_DampenAndLinearDragMatchUnityMath()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            using var world = new ParticleWorld(new ParticleBudget { Particles = 16, Emitters = 8 }, false);
            try
            {
                var dampenEmitter = new ParticleEmitterSettings
                {
                    Name = "Dampen",
                    Shape = EmissionShape.Cone,
                    ShapeZForward = true,
                    ConeAngle = 0f,
                    ShapeRadius = 0f,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(5f, 5f),
                    Speed = new Vector2(10f, 10f),
                    Size = new Vector2(3f, 3f),
                    UseLimitVelocity = true,
                    SpeedLimit = 2f,
                    LimitDampen = 0.5f,
                };
                var dragEmitter = new ParticleEmitterSettings
                {
                    Name = "LinearDragBySize",
                    Shape = EmissionShape.Cone,
                    ConeAngle = 0f,
                    ShapeRadius = 0f,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(5f, 5f),
                    Speed = new Vector2(10f, 10f),
                    Size = new Vector2(3f, 3f),
                    Drag = 2f,
                    DragMultiplyBySize = true,
                };
                var fullDampenEmitter = new ParticleEmitterSettings
                {
                    Name = "FullDampenGuard",
                    Shape = EmissionShape.Cone,
                    ConeAngle = 0f,
                    ShapeRadius = 0f,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(5f, 5f),
                    Speed = new Vector2(10f, 10f),
                    Size = new Vector2(1f, 1f),
                    UseLimitVelocity = true,
                    SpeedLimit = 2f,
                    LimitDampen = 1f,
                };

                var dragVelEmitter = new ParticleEmitterSettings
                {
                    Name = "LinearDragByVelocity",
                    Shape = EmissionShape.Cone,
                    ShapeZForward = true,
                    ConeAngle = 0f,
                    ShapeRadius = 0f,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(5f, 5f),
                    Speed = new Vector2(10f, 10f),
                    Size = new Vector2(3f, 3f),
                    Drag = 2f,
                    DragMultiplyByVelocity = true,
                };

                effect.Emitters = new[] { dampenEmitter, dragEmitter, fullDampenEmitter, dragVelEmitter };
                world.Spawn(effect, SpawnOptions.At(Vector3.zero, 7u));

                var output = new List<RenderInstance>();
                world.Advance(ParticleWorld.FixedDelta);
                world.Capture(output);
                Assert.That(output.Count, Is.EqualTo(4));

                var s0 = output.Single(o => o.Sample.EmitterIndex == 0).Sample;
                var s1 = output.Single(o => o.Sample.EmitterIndex == 1).Sample;
                var s2 = output.Single(o => o.Sample.EmitterIndex == 2).Sample;
                var s3 = output.Single(o => o.Sample.EmitterIndex == 3).Sample;

                Assert.That(((Vector3)s0.End).magnitude, Is.EqualTo(7.6569f).Within(0.02f));
                Assert.That(s0.Start.z, Is.EqualTo(0.1276f).Within(0.005f));
                Assert.That(((Vector3)s1.End).magnitude, Is.EqualTo(9.7644f).Within(0.02f));
                Assert.That(float.IsFinite(s2.End.x) && float.IsFinite(s2.End.z), Is.True);
                Assert.That(((Vector3)s2.End).magnitude, Is.EqualTo(2.0f).Within(0.02f));
                Assert.That(((Vector3)s3.End).magnitude, Is.EqualTo(6.6667f).Within(0.02f));

                world.Advance(ParticleWorld.FixedDelta);
                world.Capture(output);
                s0 = output.Single(o => o.Sample.EmitterIndex == 0).Sample;
                s3 = output.Single(o => o.Sample.EmitterIndex == 3).Sample;
                Assert.That(((Vector3)s0.End).magnitude, Is.EqualTo(6.0000f).Within(0.02f));
                Assert.That(((Vector3)s3.End).magnitude, Is.EqualTo(5.1852f).Within(0.02f));
            }
            finally
            {
                Object.DestroyImmediate(effect);
            }
        }

        [Test]
        public void Euler3D_ZXYIntegrationMatchesUnity()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            var cubeGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var cube = cubeGo.GetComponent<MeshFilter>().sharedMesh;
            using var world = new ParticleWorld(new ParticleBudget { Particles = 8, Emitters = 4 }, false);
            try
            {
                var e = effect.Emitters[0];
                e.Geometry = ParticleGeometry.Mesh;
                e.Mesh = cube;
                e.Rate = 0f;
                e.Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } };
                e.Lifetime = new Vector2(2f, 2f);
                e.Speed = Vector2.zero;
                e.Use3DStartRotation = true;
                e.StartRotation3DMin = new Vector3(30f, 0f, 0f);
                e.StartRotation3DMax = new Vector3(30f, 0f, 0f);
                e.UseAngularVelocity = true;
                e.Use3DRotationOverLifetime = true;
                e.RotationOverLifetimeX = AnimationCurve.Constant(0f, 1f, 0f);
                e.RotationOverLifetimeY = AnimationCurve.Constant(0f, 1f, 90f);
                e.RotationOverLifetimeZ = AnimationCurve.Constant(0f, 1f, 0f);

                Assert.That(EffectCompiler.TryCompile(effect, out _, out var err), Is.True, err.ToString());
                world.Spawn(effect, SpawnOptions.At(Vector3.zero, 11u));
                for (int i = 0; i < 60; i++)
                    world.Advance(ParticleWorld.FixedDelta);

                var output = new List<RenderInstance>();
                world.Capture(output);
                Assert.That(output.Count, Is.EqualTo(1));
                var actual = new Quaternion(output[0].Sample.TangentA.x, output[0].Sample.TangentA.y,
                    output[0].Sample.TangentA.z, output[0].Sample.TangentA.w);
                var expected = (Quaternion)quaternion.EulerZXY(math.radians(new float3(30f, 90f, 0f)));
                Assert.That(Mathf.Abs(Quaternion.Dot(actual, expected)), Is.GreaterThan(0.9995f));
            }
            finally
            {
                Object.DestroyImmediate(cubeGo);
                Object.DestroyImmediate(effect);
            }
        }

        [Test]
        public void Shapes_BoxEdgeRectangleBoxEdgeConeBurstSpreadMatchUnity()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            using var world = new ParticleWorld(new ParticleBudget { Particles = 32, Emitters = 8 }, false);
            try
            {
                var box = new ParticleEmitterSettings
                {
                    Name = "BoxPlusZ",
                    Shape = EmissionShape.Box,
                    ShapeSize = Vector3.one,
                    ShapeZForward = false,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = new Vector2(1f, 1f),
                };
                var edge = new ParticleEmitterSettings
                {
                    Name = "EdgePlusY",
                    Shape = EmissionShape.Edge,
                    ShapeSize = new Vector3(2f, 1f, 1f),
                    ShapeZForward = false,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = new Vector2(1f, 1f),
                };
                var rect = new ParticleEmitterSettings
                {
                    Name = "Rectangle",
                    Shape = EmissionShape.Rectangle,
                    ShapeSize = new Vector3(2f, 4f, 1f),
                    ShapeZForward = false,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 2 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = new Vector2(1f, 1f),
                };
                var boxEdge = new ParticleEmitterSettings
                {
                    Name = "BoxEdge",
                    Shape = EmissionShape.BoxEdge,
                    ShapeSize = new Vector3(2f, 2f, 2f),
                    ShapeZForward = false,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 4 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = Vector2.zero,
                };
                var cone = new ParticleEmitterSettings
                {
                    Name = "ConeBurstSpread",
                    Shape = EmissionShape.Cone,
                    ConeAngle = 0f,
                    ShapeRadius = 1f,
                    ShapeArc = 180f,
                    ShapeArcMode = ShapeArcMode.BurstSpread,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 5 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = new Vector2(1f, 1f),
                };

                effect.Emitters = new[] { box, edge, rect, boxEdge, cone };
                world.Spawn(effect, SpawnOptions.At(Vector3.zero, 19u));
                world.Advance(ParticleWorld.FixedDelta);

                var output = new List<RenderInstance>();
                world.Capture(output);

                var boxSample = output.Single(o => o.Sample.EmitterIndex == 0).Sample;
                Assert.That(boxSample.End.z, Is.EqualTo(1f).Within(1e-3f));
                Assert.That(Mathf.Abs(boxSample.End.y), Is.LessThan(1e-3f));

                var edgeSample = output.Single(o => o.Sample.EmitterIndex == 1).Sample;
                Assert.That(edgeSample.End.y, Is.EqualTo(1f).Within(1e-3f));
                Assert.That(Mathf.Abs(edgeSample.End.z), Is.LessThan(1e-3f));

                foreach (var rec in output.Where(o => o.Sample.EmitterIndex == 2))
                {
                    Assert.That(Mathf.Abs(rec.Sample.Start.x), Is.LessThanOrEqualTo(1.001f));
                    Assert.That(Mathf.Abs(rec.Sample.Start.y), Is.LessThanOrEqualTo(2.001f));
                    Assert.That(rec.Sample.Start.z, Is.EqualTo(ParticleWorld.FixedDelta).Within(1e-3f));
                }

                foreach (var rec in output.Where(o => o.Sample.EmitterIndex == 3))
                {
                    int onFaceCount = 0;
                    if (Mathf.Abs(Mathf.Abs(rec.Sample.Start.x) - 1f) < 1e-3f) onFaceCount++;
                    if (Mathf.Abs(Mathf.Abs(rec.Sample.Start.y) - 1f) < 1e-3f) onFaceCount++;
                    if (Mathf.Abs(Mathf.Abs(rec.Sample.Start.z) - 1f) < 1e-3f) onFaceCount++;
                    Assert.That(onFaceCount, Is.EqualTo(2));
                }

                var coneSamples = output.Where(o => o.Sample.EmitterIndex == 4).Select(o => o.Sample).ToArray();
                Assert.That(coneSamples.Length, Is.EqualTo(5));
                foreach (var s in coneSamples)
                    Assert.That(s.Start.y, Is.GreaterThanOrEqualTo(-1e-3f));
            }
            finally
            {
                Object.DestroyImmediate(effect);
            }
        }

        [Test]
        public void ScalingMode_ShapeScalesPositionWithoutScalingParticleSize()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            using var world = new ParticleWorld(new ParticleBudget { Particles = 16, Emitters = 4 }, false);
            try
            {
                var hierEmitter = new ParticleEmitterSettings
                {
                    Name = "Hier",
                    Shape = EmissionShape.Circle,
                    ShapeRadius = 1f,
                    ShapeRadiusThickness = 0f,
                    ShapeArc = 0f,
                    ScalingMode = ParticleScalingMode.Hierarchy,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = Vector2.zero,
                    Size = new Vector2(1f, 1f),
                };
                var shapeEmitter = new ParticleEmitterSettings
                {
                    Name = "ShapeOnly",
                    Shape = EmissionShape.Circle,
                    ShapeRadius = 1f,
                    ShapeRadiusThickness = 0f,
                    ShapeArc = 0f,
                    ScalingMode = ParticleScalingMode.Shape,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = Vector2.zero,
                    Size = new Vector2(1f, 1f),
                };
                effect.Emitters = new[] { hierEmitter, shapeEmitter };

                var opts = SpawnOptions.At(Vector3.zero, 5u);
                opts.Matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(2f, 2f, 2f));
                world.Spawn(effect, opts);
                world.Advance(ParticleWorld.FixedDelta);

                var output = new List<RenderInstance>();
                world.Capture(output);
                var h = output.Single(o => o.Sample.EmitterIndex == 0).Sample;
                var sh = output.Single(o => o.Sample.EmitterIndex == 1).Sample;

                Assert.That(h.Start.w, Is.EqualTo(2f).Within(0.01f));
                Assert.That(sh.Start.w, Is.EqualTo(1f).Within(0.01f));
                Assert.That(new Vector3(sh.Start.x, sh.Start.y, sh.Start.z).magnitude, Is.EqualTo(2f).Within(0.02f));
            }
            finally
            {
                Object.DestroyImmediate(effect);
            }
        }

        [Test]
        public void Prewarm_IsolatesNonPrewarmedSiblings()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            using var world = new ParticleWorld(new ParticleBudget { Particles = 64, Emitters = 4 }, false);
            try
            {
                var delayed = new ParticleEmitterSettings
                {
                    Name = "DelayedNoPrewarm",
                    Prewarm = false,
                    StartDelay = 0.5f,
                    Loop = false,
                    Duration = 1f,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = Vector2.zero,
                };
                var prewarmed = new ParticleEmitterSettings
                {
                    Name = "PrewarmedLoop",
                    Prewarm = true,
                    Loop = true,
                    Duration = 1f,
                    Rate = 20f,
                    Lifetime = new Vector2(1f, 1f),
                    Speed = Vector2.zero,
                };
                effect.Emitters = new[] { delayed, prewarmed };

                world.Spawn(effect, SpawnOptions.At(Vector3.zero, 3u));
                world.Advance(ParticleWorld.FixedDelta);

                var output = new List<RenderInstance>();
                world.Capture(output);
                Assert.That(output.Count(o => o.Sample.EmitterIndex == 0), Is.Zero);
                Assert.That(output.Count(o => o.Sample.EmitterIndex == 1), Is.GreaterThan(0));
            }
            finally
            {
                Object.DestroyImmediate(effect);
            }
        }

        [Test]
        public void SubEmitter_InheritColorWorksWithStartColorGradient()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            using var world = new ParticleWorld(new ParticleBudget { Particles = 16, Emitters = 4 }, false);
            try
            {
                var grad = new Gradient();
                grad.SetKeys(
                    new[] { new GradientColorKey(Color.green, 0f), new GradientColorKey(Color.green, 1f) },
                    new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(1f, 1f) });

                var parent = new ParticleEmitterSettings
                {
                    Name = "Parent",
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(0.05f, 0.05f),
                    Speed = Vector2.zero,
                    UseStartColorGradient = true,
                    StartColorGradient = grad,
                    SubEmitters = new[]
                    {
                        new SubEmitter
                        {
                            Event = ParticleEventType.Death,
                            EmitterIndex = 1,
                            Count = 1,
                            Probability = 1f,
                            Inherit = ParticleSubEmitterInherit.Color,
                        }
                    }
                };
                var child = new ParticleEmitterSettings
                {
                    Name = "Child",
                    OnlySubEmitter = true,
                    Rate = 0f,
                    Lifetime = new Vector2(1f, 1f),
                    Speed = Vector2.zero,
                    UseRandomStartColor = true,
                    StartColor = new Color(1f, 0.5f, 1f, 1f),
                    StartColorMax = new Color(1f, 1f, 1f, 1f),
                };
                effect.Emitters = new[] { parent, child };

                world.Spawn(effect, SpawnOptions.At(Vector3.zero, 9u));
                for (int i = 0; i < 6; i++)
                    world.Advance(ParticleWorld.FixedDelta);

                var output = new List<RenderInstance>();
                world.Capture(output);
                Assert.That(output.Count, Is.EqualTo(1));
                Assert.That(output[0].Sample.EmitterIndex, Is.EqualTo(1));
                Assert.That(output[0].Sample.Color.x, Is.LessThan(0.01f));
                Assert.That(output[0].Sample.Color.y, Is.GreaterThanOrEqualTo(0.45f));
                Assert.That(output[0].Sample.Color.z, Is.LessThan(0.01f));
            }
            finally
            {
                Object.DestroyImmediate(effect);
            }
        }

        [Test]
        public void Flipbook_CompilesExtendedCurvesAndBuckets()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            try
            {
                var e = effect.Emitters[0];
                e.TilesX = 4;
                e.TilesY = 4;
                e.FlipbookSingleRow = true;
                e.FlipbookRandomRow = true;
                e.FlipbookUseFrameCurve = true;
                e.FlipbookFrameOverTime = AnimationCurve.Linear(0f, 0.75f, 1f, 0.25f);

                Assert.That(EffectCompiler.TryCompile(effect, out var compiled, out var err), Is.True, err.ToString());
                var extCurves = compiled.Emitters[0].ExtendedCurves;
                Assert.That(extCurves, Is.Not.Null);
                Assert.That(extCurves.Length, Is.GreaterThanOrEqualTo(2));
                Assert.That(extCurves[0].FlipbookFrame, Is.EqualTo(0.75f).Within(0.02f));
                Assert.That(extCurves[extCurves.Length - 1].FlipbookFrame, Is.EqualTo(0.25f).Within(0.02f));
            }
            finally
            {
                Object.DestroyImmediate(effect);
            }
        }

        [Test]
        public void TrailStore_StretchUZeroAtHeadOneAtTail_AndHeadSnapsCurrentPosition()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            using var world = new ParticleWorld(new ParticleBudget
            {
                Particles = 16, Emitters = 4, Trajectories = 16, PointsPerTrajectory = 64
            }, false);
            var vertices = new NativeList<TrailVertex>(Allocator.Persistent);
            try
            {
                var e = effect.Emitters[0];
                e.Shape = EmissionShape.Cone;
                e.ConeAngle = 0f;
                e.ShapeRadius = 0f;
                e.Rate = 0f;
                e.Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } };
                e.Lifetime = new Vector2(2f, 2f);
                e.Speed = new Vector2(10f, 10f);
                e.Trail.Mode = ParticleTrailMode.Particle;
                e.Trail.TextureMode = TrailTextureMode.Stretch;
                e.Trail.MinDistance = 0.05f;
                e.Trail.Lifetime = 1f;

                world.Spawn(effect, SpawnOptions.At(Vector3.zero, 1u));
                for (int i = 0; i < 6; i++)
                    world.Advance(ParticleWorld.FixedDelta);

                var output = new List<RenderInstance>();
                var strips = new List<TrailStrip>();
                world.Capture(output, strips, vertices, forRendering: false, captureParticles: true);

                Assert.That(strips.Count, Is.EqualTo(1));
                var strip = strips[0];
                Assert.That(strip.Count, Is.GreaterThanOrEqualTo(3));
                var tail = vertices[strip.First];
                var head = vertices[strip.First + strip.Count - 1];
                Assert.That(tail.U, Is.EqualTo(1f).Within(1e-4f));
                Assert.That(head.U, Is.EqualTo(0f).Within(1e-4f));

                var particle = output.First(o => o.Sample.Geometry != ParticleGeometry.Trail).Sample;
                Assert.That(Vector3.Distance((Vector3)(float3)head.PositionWidth.xyz, (Vector3)particle.Start), Is.LessThan(1e-3f));
            }
            finally
            {
                if (vertices.IsCreated) vertices.Dispose();
                Object.DestroyImmediate(effect);
            }
        }

        [Test]
        public void LimitVelocityDrag_DeceleratesVelocityOverLifetimeDrivenParticles()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            using var world = new ParticleWorld(new ParticleBudget { Particles = 16, Emitters = 4 }, false);
            try
            {
                var freeEmitter = new ParticleEmitterSettings
                {
                    Name = "FreeVol",
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = Vector2.zero,
                    UseVelocityOverLifetimeModule = true,
                    VelocityLinearY = AnimationCurve.Constant(0f, 1f, 10f),
                };
                var dragEmitter = new ParticleEmitterSettings
                {
                    Name = "DragVol",
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = Vector2.zero,
                    UseVelocityOverLifetimeModule = true,
                    VelocityLinearY = AnimationCurve.Constant(0f, 1f, 10f),
                    UseLimitVelocity = true,
                    SpeedLimit = 100f,
                    LimitDampen = 0f,
                    Drag = 4f,
                };
                var dragVelEmitter = new ParticleEmitterSettings
                {
                    Name = "DragByVelVol",
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = Vector2.zero,
                    UseVelocityOverLifetimeModule = true,
                    VelocityLinearY = AnimationCurve.Constant(0f, 1f, 10f),
                    UseLimitVelocity = true,
                    SpeedLimit = 100f,
                    LimitDampen = 0f,
                    Drag = 4f,
                    DragMultiplyByVelocity = true,
                };
                effect.Emitters = new[] { freeEmitter, dragEmitter, dragVelEmitter };
                world.Spawn(effect, SpawnOptions.At(Vector3.zero, 31u));
                for (int i = 0; i < 12; i++)
                    world.Advance(ParticleWorld.FixedDelta);

                var output = new List<RenderInstance>();
                world.Capture(output);
                var freeSample = output.Single(o => o.Sample.EmitterIndex == 0).Sample;
                var dragSample = output.Single(o => o.Sample.EmitterIndex == 1).Sample;
                var dragVelSample = output.Single(o => o.Sample.EmitterIndex == 2).Sample;
                Assert.That(freeSample.Start.y, Is.EqualTo(2.0f).Within(0.01f));
                Assert.That(dragSample.Start.y, Is.LessThan(freeSample.Start.y - 0.01f));
                Assert.That(dragVelSample.Start.y, Is.GreaterThan(0.1f));
                Assert.That(dragVelSample.Start.y, Is.LessThan(freeSample.Start.y * 0.5f));
            }
            finally
            {
                Object.DestroyImmediate(effect);
            }
        }

        [Test]
        public void ConeShape_RandomizeDirectionStaysWithinConeAngle()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            using var world = new ParticleWorld(new ParticleBudget { Particles = 64, Emitters = 4 }, false);
            try
            {
                var cone = new ParticleEmitterSettings
                {
                    Name = "ConeRandDir",
                    Shape = EmissionShape.Cone,
                    ShapeZForward = false,
                    ConeAngle = 15f,
                    ShapeRadius = 0f,
                    RandomizeDirection = 1f,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 24 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = new Vector2(10f, 10f),
                };
                effect.Emitters = new[] { cone };
                world.Spawn(effect, SpawnOptions.At(Vector3.zero, 37u));
                world.Advance(ParticleWorld.FixedDelta);

                var output = new List<RenderInstance>();
                world.Capture(output);
                Assert.That(output.Count, Is.EqualTo(24));
                float minDot = Mathf.Cos(15.5f * Mathf.Deg2Rad);
                foreach (var inst in output)
                {
                    Vector3 velDir = ((Vector3)inst.Sample.End).normalized;
                    Assert.That(Vector3.Dot(velDir, Vector3.up), Is.GreaterThanOrEqualTo(minDot));
                }
            }
            finally
            {
                Object.DestroyImmediate(effect);
            }
        }

        [Test]
        public void InheritVelocity_IgnoredInLocalSpaceAndAppliedInWorldSpace()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            var anchor = new GameObject("InheritVelAnchor");
            using var world = new ParticleWorld(new ParticleBudget { Particles = 16, Emitters = 4 }, false);
            try
            {
                float burstTime = ParticleWorld.FixedDelta * 1.5f;
                var localEmitter = new ParticleEmitterSettings
                {
                    Name = "LocalInherit",
                    Space = ParticleSpace.Local,
                    UseInheritVelocity = true,
                    InheritVelocityMultiplier = 1f,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = burstTime, Count = 1 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = Vector2.zero,
                };
                var worldEmitter = new ParticleEmitterSettings
                {
                    Name = "WorldInherit",
                    Space = ParticleSpace.World,
                    UseInheritVelocity = true,
                    InheritVelocityMultiplier = 1f,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = burstTime, Count = 1 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = Vector2.zero,
                };
                effect.Emitters = new[] { localEmitter, worldEmitter };
                var opts = SpawnOptions.At(Vector3.zero, 41u);
                opts.Follow = anchor.transform;
                world.Spawn(effect, opts);

                world.Advance(ParticleWorld.FixedDelta);
                anchor.transform.position = new Vector3(1f, 0f, 0f);
                world.Advance(ParticleWorld.FixedDelta);

                var output = new List<RenderInstance>();
                world.Capture(output);
                Assert.That(output.Count, Is.EqualTo(2));
                var localSample = output.Single(o => o.Sample.EmitterIndex == 0).Sample;
                var worldSample = output.Single(o => o.Sample.EmitterIndex == 1).Sample;
                Assert.That(Mathf.Abs(localSample.End.x), Is.LessThan(0.01f));
                Assert.That(worldSample.End.x, Is.GreaterThan(30f));
            }
            finally
            {
                Object.DestroyImmediate(anchor);
                Object.DestroyImmediate(effect);
            }
        }

        [Test]
        public void Prewarm_SubEmitterParticlesAgeAndExpireDuringPrewarm()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            using var world = new ParticleWorld(new ParticleBudget { Particles = 256, Emitters = 4 }, false);
            try
            {
                var parent = new ParticleEmitterSettings
                {
                    Name = "PrewarmParent",
                    Prewarm = true,
                    Loop = true,
                    Duration = 1f,
                    Rate = 30f,
                    Lifetime = new Vector2(0.05f, 0.05f),
                    Speed = Vector2.zero,
                    SubEmitters = new[]
                    {
                        new SubEmitter
                        {
                            Event = ParticleEventType.Death,
                            EmitterIndex = 1,
                            Count = 1,
                            Probability = 1f,
                        }
                    }
                };
                var child = new ParticleEmitterSettings
                {
                    Name = "SubChild",
                    OnlySubEmitter = true,
                    Rate = 0f,
                    Lifetime = new Vector2(0.1f, 0.1f),
                    Speed = Vector2.zero,
                };
                effect.Emitters = new[] { parent, child };
                world.Spawn(effect, SpawnOptions.At(Vector3.zero, 43u));
                world.Advance(ParticleWorld.FixedDelta);

                var output = new List<RenderInstance>();
                world.Capture(output);
                int childCount = output.Count(o => o.Sample.EmitterIndex == 1);
                Assert.That(childCount, Is.GreaterThan(0));
                Assert.That(childCount, Is.LessThanOrEqualTo(8), "Prewarmed sub-emitter particles must age and expire instead of piling up.");
            }
            finally
            {
                Object.DestroyImmediate(effect);
            }
        }

        [Test]
        public void RenderParticlesFalse_StillPreservesParentColorForSubEmitterInheritColor()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            using var world = new ParticleWorld(new ParticleBudget { Particles = 16, Emitters = 4 }, false);
            try
            {
                var parent = new ParticleEmitterSettings
                {
                    Name = "HiddenParent",
                    RenderParticles = false,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(0.05f, 0.05f),
                    Speed = Vector2.zero,
                    StartColor = Color.red,
                    SubEmitters = new[]
                    {
                        new SubEmitter
                        {
                            Event = ParticleEventType.Death,
                            EmitterIndex = 1,
                            Count = 1,
                            Probability = 1f,
                            Inherit = ParticleSubEmitterInherit.Color,
                        }
                    }
                };
                var child = new ParticleEmitterSettings
                {
                    Name = "VisibleChild",
                    OnlySubEmitter = true,
                    Rate = 0f,
                    Lifetime = new Vector2(1f, 1f),
                    Speed = Vector2.zero,
                    StartColor = Color.white,
                };
                effect.Emitters = new[] { parent, child };
                world.Spawn(effect, SpawnOptions.At(Vector3.zero, 47u));

                var output = new List<RenderInstance>();
                world.Advance(ParticleWorld.FixedDelta);
                world.Capture(output, forRendering: true);
                Assert.That(output.Count, Is.Zero, "Parent with RenderParticles=false must not emit render instances.");

                for (int i = 0; i < 5; i++)
                    world.Advance(ParticleWorld.FixedDelta);
                world.Capture(output, forRendering: true);
                Assert.That(output.Count, Is.EqualTo(1));
                Assert.That(output[0].Sample.EmitterIndex, Is.EqualTo(1));
                Assert.That(output[0].Sample.Color.x, Is.GreaterThan(0.9f));
                Assert.That(output[0].Sample.Color.y, Is.LessThan(0.05f));
                Assert.That(output[0].Sample.Color.z, Is.LessThan(0.05f));
            }
            finally
            {
                Object.DestroyImmediate(effect);
            }
        }

        [Test]
        public void NonUniformTransformScale_BillboardUsesXYNotZ()
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            using var world = new ParticleWorld(new ParticleBudget { Particles = 16, Emitters = 4 }, false);
            try
            {
                var e = new ParticleEmitterSettings
                {
                    Name = "BillboardScale",
                    Space = ParticleSpace.World,
                    ScalingMode = ParticleScalingMode.Hierarchy,
                    Geometry = ParticleGeometry.Billboard,
                    Rate = 0f,
                    Bursts = new[] { new ParticleBurst { Time = 0f, Count = 1 } },
                    Lifetime = new Vector2(2f, 2f),
                    Speed = Vector2.zero,
                    Size = new Vector2(1f, 1f),
                };
                effect.Emitters = new[] { e };

                var optsZ = SpawnOptions.At(Vector3.zero, 53u);
                optsZ.Matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(1f, 1f, 5f));
                world.Spawn(effect, optsZ);

                var optsXY = SpawnOptions.At(new Vector3(5f, 0f, 0f), 59u);
                optsXY.Matrix = Matrix4x4.TRS(new Vector3(5f, 0f, 0f), Quaternion.identity, new Vector3(4f, 1f, 1f));
                world.Spawn(effect, optsXY);

                world.Advance(ParticleWorld.FixedDelta);
                var output = new List<RenderInstance>();
                world.Capture(output);
                Assert.That(output.Count, Is.EqualTo(2));
                var sampleZ = output.Single(o => o.Sample.Start.x < 1f).Sample;
                var sampleXY = output.Single(o => o.Sample.Start.x > 1f).Sample;
                Assert.That(sampleZ.Start.w, Is.EqualTo(1f).Within(0.01f), "Billboard scalar size must ignore Z scale.");
                Assert.That(sampleXY.Start.w, Is.EqualTo(2f).Within(0.01f), "Billboard scalar size must use sqrt(scale.x * scale.y).");
            }
            finally
            {
                Object.DestroyImmediate(effect);
            }
        }
    }
}
