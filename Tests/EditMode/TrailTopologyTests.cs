using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Collections;
using UnityEngine;

using BrgParticle;
using BrgParticle.Runtime.Rendering;

namespace BrgParticle.Tests
{
    public sealed class TrailTopologyTests
    {
        private ParticleEffectAsset effect;
        private ParticleWorld world;
        private readonly List<RenderInstance> output = new List<RenderInstance>();
        private ParticleEmitterSettings Emitter => effect.Emitters[0];

        [SetUp]
        public void Setup()
        {
            effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            Emitter.Rate = 0;
            Emitter.Lifetime = Vector2.one;
            Emitter.Speed = Vector2.one * 2;
            Emitter.Trail.Lifetime = .2f;
            Emitter.Trail.MinDistance = .01f;
            Emitter.Trail.BreakDistance = 2;
            world = new ParticleWorld(new ParticleBudget
            {
                Particles = 16, Emitters = 1, Trajectories = 8, PointsPerTrajectory = 8
            }, false);
        }

        [TearDown]
        public void Cleanup()
        {
            world.Dispose();
            Object.DestroyImmediate(effect);
        }

        [Test]
        public void ParticleTrailOutlivesHeadAndEventuallyExpires()
        {
            Emitter.Lifetime = Vector2.one * .05f;
            Emitter.Trail.Mode = ParticleTrailMode.Particle;
            var handle = world.Spawn(effect, SpawnOptions.At(Vector3.zero));
            world.EmitBurst(handle, 0, 1);
            world.Stop(handle);
            Tick(5);
            Assert.That(world.GetStats().ActiveParticles, Is.Zero);
            Assert.IsTrue(world.IsAlive(handle));
            Assert.That(TrailCount(), Is.GreaterThan(0));
            Tick(20);
            Assert.IsFalse(world.IsAlive(handle));
            Assert.That(TrailCount(), Is.Zero);
        }

        [Test]
        public void EmitterTeleportDoesNotSpanGap()
        {
            Emitter.Trail.Mode = ParticleTrailMode.Emitter;
            var handle = world.Spawn(effect, SpawnOptions.At(Vector3.zero));
            Tick(1);
            Translate(handle, .1f);
            Tick(1);
            Assert.That(TrailCount(), Is.GreaterThan(0));
            Translate(handle, 8);
            Tick(1);
            world.Capture(output);
            foreach (var record in output.Where(r => r.Sample.Geometry == ParticleGeometry.Trail))
                Assert.That(Mathf.Abs(record.Sample.Start.x - record.Sample.End.x), Is.LessThan(1));
        }

        [Test]
        public void RibbonTrackDoesNotConnectAcrossDifferentTracks()
        {
            Emitter.Trail.Mode = ParticleTrailMode.Ribbon;
            Emitter.Trail.RibbonCount = 2;
            Emitter.Speed = Vector2.zero;
            var handle = world.Spawn(effect, SpawnOptions.At(Vector3.zero));
            for (int i = 0; i < 4; i++)
            {
                Translate(handle, i * .5f);
                world.EmitBurst(handle, 0, 1);
                Tick(1);
            }
            world.Capture(output);
            var spans = output.Where(x => x.Sample.Geometry == ParticleGeometry.Trail).Select(x => x.Sample).ToArray();
            Assert.That(spans.Length, Is.EqualTo(2));
            foreach (var span in spans)
                Assert.That(span.End.x - span.Start.x, Is.EqualTo(1).Within(.001));
        }

        [TestCase(1)]
        [TestCase(130)]
        public void StationaryRibbonRecoversWhenTrackBudgetBecomesAvailable(int particlesPerBurst)
        {
            world.Dispose();
            world = new ParticleWorld(new ParticleBudget
            {
                Particles = particlesPerBurst * 2 + 1, Emitters = 2, Trajectories = 1, PointsPerTrajectory = 256
            }, false);
            Emitter.Space = ParticleSpace.World;
            Emitter.Shape = EmissionShape.Point;
            Emitter.Speed = Vector2.zero;
            Emitter.MaxParticles = particlesPerBurst * 2;
            Emitter.Trail.Mode = ParticleTrailMode.Ribbon;
            Emitter.Trail.WorldSpace = true;
            Emitter.Trail.RibbonCount = 1;

            var occupying = world.Spawn(effect, SpawnOptions.At(Vector3.zero));
            world.EmitBurst(occupying, 0, 1);
            Tick(1);
            var waiting = world.Spawn(effect, SpawnOptions.At(Vector3.right));
            world.EmitBurst(waiting, 0, particlesPerBurst);
            Tick(1);
            Translate(waiting, 1.5f);
            world.EmitBurst(waiting, 0, particlesPerBurst);
            Tick(1);
            Assert.That(world.GetStats().TrailSegments, Is.Zero);
            Assert.That(world.GetStats().DroppedTrailSamples, Is.GreaterThan(0));

            world.Clear(occupying);
            Tick(1);
            Translate(waiting, 3);
            Tick(1);
            world.Capture(output);
            var segment = output.Single(record => record.Sample.Geometry == ParticleGeometry.Trail).Sample;
            Assert.That(Mathf.Min(segment.Start.x, segment.End.x), Is.EqualTo(1).Within(.001));
            Assert.That(Mathf.Max(segment.Start.x, segment.End.x), Is.EqualTo(1.5f).Within(.001));
        }

        [Test]
        public void RibbonMiddleDeathPreservesLinks()
        {
            Emitter.Trail.Mode = ParticleTrailMode.Ribbon;
            Emitter.Trail.RibbonCount = 1;
            Emitter.Trail.Lifetime = .25f;
            Emitter.Speed = Vector2.zero;
            Emitter.Lifetime = new Vector2(.06f, .4f);
            var handle = world.Spawn(effect, SpawnOptions.At(Vector3.zero, 28));
            for (int i = 0; i < 3; i++)
            {
                Translate(handle, i * .5f);
                world.EmitBurst(handle, 0, 1);
                Tick(1);
            }
            Tick(6);
            world.Capture(output);
            var points = output.Where(r => r.Sample.Geometry != ParticleGeometry.Trail)
                .Select(r => r.Sample.Start.x).OrderBy(x => x).ToArray();
            Assert.That(points, Is.EqualTo(new[] { 0f, 1f }).Within(.001));
            var segments = output.Where(r => r.Sample.Geometry == ParticleGeometry.Trail)
                .Select(r => r.Sample.End.x - r.Sample.Start.x).ToArray();
            Assert.That(segments, Is.EqualTo(new[] { .5f, .5f }).Within(.001));
        }

        [Test]
        public void SharedTrailPointPreservesAuthoredWidthColorAndTiledUv()
        {
            var trail = Emitter.Trail;
            trail.Mode = ParticleTrailMode.Emitter;
            trail.MinDistance = .18f;
            trail.TextureMode = TrailTextureMode.Tile;
            trail.TileLength = .2f;
            trail.Width = .2f;
            trail.WidthOverLength = new AnimationCurve(new Keyframe(0, .5f, 0, 2),
                new Keyframe(1, .5f, -2, 0));
            trail.ColorOverLength = new Gradient { mode = GradientMode.Fixed };
            trail.ColorOverLength.SetKeys(
                new[] { new GradientColorKey(Color.red, 0), new GradientColorKey(Color.blue, .3f),
                    new GradientColorKey(Color.green, 1) },
                new[] { new GradientAlphaKey(.25f, 0), new GradientAlphaKey(.85f, .3f),
                    new GradientAlphaKey(.5f, 1) });

            var handle = world.Spawn(effect, SpawnOptions.At(Vector3.zero));
            Tick(1);
            Translate(handle, .2f);
            Tick(1);
            Translate(handle, .5f);
            Tick(1);
            world.Capture(output);
            var spans = output.Where(r => r.Sample.Geometry == ParticleGeometry.Trail).Select(r => r.Sample).ToArray();
            Assert.That(spans.Length, Is.EqualTo(2));
            float expectedWidth = trail.Width * .5f * trail.WidthOverLength.Evaluate(.6f);
            Assert.That(expectedWidth, Is.GreaterThan(trail.Width * .25f));
            Assert.That(spans[0].End.w, Is.EqualTo(expectedWidth).Within(.00001f));
            Assert.That(spans[1].Start.w, Is.EqualTo(expectedWidth).Within(.00001f));
            Vector4 expectedColor = trail.ColorOverLength.Evaluate(.4f);
            Assert.That(Vector4.Distance(spans[0].EndColor, expectedColor), Is.LessThan(.00001f));
            Assert.That(Vector4.Distance(spans[1].Color, expectedColor), Is.LessThan(.00001f));
            Assert.That(spans[0].TangentB.w, Is.EqualTo(1).Within(.00001f));
            Assert.That(spans[1].TangentA.w, Is.EqualTo(1).Within(.00001f));
            Assert.That(spans[1].TangentB.w, Is.EqualTo(2.5f).Within(.00001f));
        }

        [TestCase(TrailTextureMode.Stretch)]
        [TestCase(TrailTextureMode.Tile)]
        public void StripCaptureMatchesSegmentsAcrossRingWrapAndTeleport(TrailTextureMode textureMode)
        {
            const int particles = 320;
            const int pointsPerTrack = 16;
            world.Dispose();
            world = new ParticleWorld(new ParticleBudget
            {
                Particles = particles, Emitters = 1, Trajectories = particles, PointsPerTrajectory = pointsPerTrack
            }, false);
            Emitter.Blend = ParticleBlend.Additive;
            Emitter.Space = ParticleSpace.Local;
            Emitter.Speed = Vector2.zero;
            Emitter.MaxParticles = particles;
            var trail = Emitter.Trail;
            trail.Mode = ParticleTrailMode.Particle;
            trail.Lifetime = .8f;
            trail.BreakDistance = .2f;
            trail.WidthOverLength = AnimationCurve.Constant(0, 1, .75f);
            trail.TextureMode = textureMode;
            trail.TileLength = .09f;

            var handle = world.Spawn(effect, SpawnOptions.At(Vector3.zero));
            world.EmitBurst(handle, 0, particles);
            Tick(1);
            for (int frame = 1; frame <= 18; frame++)
            {
                Translate(handle, frame * .016f + (frame >= 10 ? 1f : 0f));
                Tick(1);
            }

            world.Capture(output);
            var segments = output.Where(record => record.Sample.Geometry == ParticleGeometry.Trail)
                .Select(record => record.Sample).ToArray();
            Assert.That(segments.Length, Is.EqualTo(particles * (pointsPerTrack - 2)));
            using var vertices = new NativeList<TrailVertex>(Allocator.TempJob);
            var strips = new List<TrailStrip>();
            world.Capture(output, strips, vertices);
            Assert.That(strips.Count, Is.EqualTo(particles * 2));
            int segmentIndex = 0;
            foreach (var strip in strips)
            {
                for (int i = 1; i < strip.Count; i++)
                {
                    var left = vertices[strip.First + i - 1];
                    var right = vertices[strip.First + i];
                    var expected = segments[segmentIndex++];
                    Assert.That(Vector4.Distance(left.PositionWidth, expected.Start), Is.LessThan(.00001f));
                    Assert.That(Vector4.Distance(right.PositionWidth, expected.End), Is.LessThan(.00001f));
                    Assert.That(Vector4.Distance(left.Color, expected.Color), Is.LessThan(.00001f));
                    Assert.That(Vector4.Distance(right.Color, expected.EndColor), Is.LessThan(.00001f));
                    Assert.That(left.U, Is.EqualTo(expected.TangentA.w).Within(.00001f));
                    Assert.That(right.U, Is.EqualTo(expected.TangentB.w).Within(.00001f));
                }
            }
            Assert.That(segmentIndex, Is.EqualTo(segments.Length));
        }

        [Test]
        public void ParallelRibbonSamplingKeepsEvictedParticlesOutOfReusedPointSlots()
        {
            const int particles = 320;
            const int points = 4;
            world.Dispose();
            world = new ParticleWorld(new ParticleBudget
            {
                Particles = particles, Emitters = 1, Trajectories = 1, PointsPerTrajectory = points
            }, false);
            Emitter.Trail.Mode = ParticleTrailMode.Ribbon;
            Emitter.Trail.RibbonCount = 1;
            Emitter.Shape = EmissionShape.Box;
            Emitter.ShapeSize = Vector3.one;
            Emitter.Speed = Vector2.zero;
            Emitter.MaxParticles = particles;
            var handle = world.Spawn(effect, SpawnOptions.At(Vector3.zero));
            world.EmitBurst(handle, 0, particles);
            Tick(2);

            world.Capture(output);
            var expected = output.Where(record => record.Sample.Geometry != ParticleGeometry.Trail)
                .Select(record => record.Sample).OrderByDescending(sample => sample.Id).Take(points).Reverse().ToArray();
            var segments = output.Where(record => record.Sample.Geometry == ParticleGeometry.Trail)
                .Select(record => record.Sample).ToArray();
            Assert.That(expected.Length, Is.EqualTo(points));
            Assert.That(segments.Length, Is.EqualTo(points - 1));
            for (int i = 0; i < segments.Length; i++)
            {
                Assert.That(Vector3.Distance(segments[i].Start, expected[i].Start), Is.LessThan(.00001f));
                Assert.That(Vector3.Distance(segments[i].End, expected[i + 1].Start), Is.LessThan(.00001f));
            }
        }

        private int TrailCount()
        {
            world.Capture(output);
            return output.Count(x => x.Sample.Geometry == ParticleGeometry.Trail);
        }

        private void Translate(EffectHandle handle, float x)
        {
            world.SetParameter(handle, new ParameterOverride
            {
                Parameter = ParticleParameter.Transform, Matrix = Matrix4x4.Translate(Vector3.right * x)
            });
        }

        private void Tick(int count)
        {
            for (int n = 0; n < count; n++)
                world.Advance(ParticleWorld.FixedDelta);
        }
    }
}
