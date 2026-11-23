using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;

using BrgParticle;
using BrgParticle.Runtime.Rendering;
using BrgParticle.Editor.Baking;

namespace BrgParticle.Tests
{
    public sealed class ParticleBakeTests
    {
        private ParticleEffectAsset source;

        [SetUp]
        public void Setup()
        {
            source = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            var emitter = source.Emitters[0];
            emitter.Rate = 0;
            emitter.Speed = Vector2.one;
            emitter.Lifetime = Vector2.one * .1f;
            emitter.Bursts = new[] { new ParticleBurst { Count = 1 } };
            emitter.Trail.Mode = ParticleTrailMode.Particle;
            emitter.Trail.Lifetime = .3f;
            emitter.Trail.MinDistance = .003f;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(source);

        [Test]
        public void BakesTailAfterParticleDeath()
        {
            var options = BakeOptions.Default;
            options.Budget = new ParticleBudget { Emitters = 4, Particles = 4, Trajectories = 4, PointsPerTrajectory = 16 };
            var result = ParticleBaker.Bake(source, options);
            Assert.That(result.Error, Is.Null);
            try
            {
                var clip = result.Asset;
                Assert.That(clip.FrameCount, Is.EqualTo(61));
                using var world = new ParticleWorld(options.Budget, false);
                var handle = world.Spawn(clip, SpawnOptions.At(new Vector3(4, 0, 0)));
                world.Seek(handle, .2f);
                world.Advance(0);
                var captured = new List<RenderInstance>();
                world.Capture(captured);
                Assert.That(captured.Count, Is.GreaterThan(0));
                Assert.That(captured.All(p => p.Sample.Geometry == ParticleGeometry.Trail), Is.True);
                foreach (var span in captured)
                    Assert.That(span.Sample.Start.x, Is.EqualTo(4).Within(.001));
                world.Seek(handle, .8f);
                world.Advance(0);
                world.Capture(captured);
                Assert.IsEmpty(captured);
            }
            finally
            {
                Object.DestroyImmediate(result.Asset);
            }
        }

        [Test]
        public void BakeIdentitySurvivesSlotReuse()
        {
            source.Emitters[0].Lifetime = Vector2.one * (2 * ParticleWorld.FixedDelta);
            source.Emitters[0].Trail.Mode = ParticleTrailMode.Off;
            source.Emitters[0].Bursts = new[]
            {
                new ParticleBurst { Count = 1 },
                new ParticleBurst { Count = 1, Time = 2 * ParticleWorld.FixedDelta }
            };
            var options = BakeOptions.Default;
            options.Duration = .2f;
            options.FramesPerSecond = 30;
            options.Budget = new ParticleBudget { Particles = 1, Emitters = 1, Trajectories = 4 };
            var result = ParticleBaker.Bake(source, options);
            Assert.That(result.Error, Is.Null);
            try
            {
                var clip = result.Asset;
                using var world = new ParticleWorld(options.Budget, false);
                var handle = world.Spawn(clip, SpawnOptions.At(Vector3.zero));
                var captured = new List<RenderInstance>();
                world.Seek(handle, .05f);
                world.Advance(0);
                world.Capture(captured);
                Assert.That(captured.Single().Sample.Id, Is.EqualTo(1));
                world.Seek(handle, .08f);
                world.Advance(0);
                world.Capture(captured);
                Assert.That(captured.Single().Sample.Id, Is.EqualTo(2));
            }
            finally
            {
                Object.DestroyImmediate(result.Asset);
            }
        }

        [Test]
        public void BakesRibbonWithRootAnimation()
        {
            var emitter = source.Emitters[0];
            emitter.Trail.Mode = ParticleTrailMode.Ribbon;
            emitter.Speed = Vector2.zero;
            emitter.Lifetime = Vector2.one * .35f;
            emitter.Bursts = System.Array.Empty<ParticleBurst>();
            emitter.Rate = 30;
            var animation = new AnimationClip { legacy = true };
            animation.SetCurve("", typeof(Transform), "localPosition.x", AnimationCurve.Linear(0, 0, .8f, .8f));
            var options = BakeOptions.Default;
            options.Duration = .6f;
            options.Animation = animation;
            options.Budget = new ParticleBudget { Particles = 64, Emitters = 1, Trajectories = 2, PointsPerTrajectory = 16 };
            var output = ParticleBaker.Bake(source, options);
            try
            {
                Assert.That(output.Error, Is.Null);
                var ribbonSamples = output.Asset.Frames[7].Samples
                    .Where(x => x.Geometry == ParticleGeometry.Trail).ToArray();
                Assert.That(ribbonSamples.Length, Is.GreaterThanOrEqualTo(3));
                Assert.IsTrue(ribbonSamples.All(s => s.End.x > s.Start.x));
            }
            finally
            {
                Object.DestroyImmediate(animation);
                if (output.Asset != null)
                    Object.DestroyImmediate(output.Asset);
            }
        }

        [Test]
        public void BakesHierarchyAndAnimatedAppearance()
        {
            var emitter = source.Emitters[0];
            emitter.AnimationPath = "Parent/Nozzle";
            emitter.Trail.Mode = ParticleTrailMode.Off;
            emitter.Speed = Vector2.zero;
            emitter.Size = Vector2.one * .2f;
            emitter.Lifetime = Vector2.one;
            var animation = new AnimationClip { legacy = true };
            animation.SetCurve("Parent", typeof(Transform), "localPosition.x", AnimationCurve.Constant(0, .4f, 2));
            animation.SetCurve("Parent/Nozzle", typeof(Transform), "localPosition.x", AnimationCurve.Constant(0, .4f, 1));
            animation.SetCurve("Parent/Nozzle", typeof(ParticleBakeParameters), "SizeMultiplier", AnimationCurve.Constant(0, .4f, 2));
            animation.SetCurve("Parent/Nozzle", typeof(ParticleBakeParameters), "Tint.r", AnimationCurve.Constant(0, .4f, .5f));
            var options = BakeOptions.Default;
            options.Duration = .2f;
            options.Animation = animation;
            options.Budget = new ParticleBudget { Particles = 4, Emitters = 1, Trajectories = 1 };
            var output = ParticleBaker.Bake(source, options);
            try
            {
                Assert.That(output.Error, Is.Null);
                var sample = output.Asset.Frames[3].Samples.Single();
                Assert.That(sample.Start.x, Is.EqualTo(3).Within(.001));
                Assert.That(sample.Start.w, Is.EqualTo(.4f).Within(.001));
                Assert.That(sample.Color.x, Is.EqualTo(.5f).Within(.001));
            }
            finally
            {
                Object.DestroyImmediate(animation);
                if (output.Asset != null)
                    Object.DestroyImmediate(output.Asset);
            }
        }

        [Test]
        public void RemovesReferenceScenePlacementFromBakedFrames()
        {
            source.Emitters[0].Trail.Mode = ParticleTrailMode.Off;
            source.Emitters[0].Lifetime = Vector2.one;
            source.Emitters[0].Speed = Vector2.zero;
            var root = new GameObject("Reference hierarchy");
            root.transform.position = new Vector3(31, -4, 2);
            root.transform.rotation = Quaternion.Euler(0, 0, 90);
            var options = BakeOptions.Default;
            options.ReferenceHierarchy = root;
            options.Duration = .1f;
            options.Budget = new ParticleBudget { Particles = 4, Emitters = 1, Trajectories = 1 };
            var output = ParticleBaker.Bake(source, options);
            try
            {
                Assert.That(output.Error, Is.Null);
                Assert.That(output.Asset.Frames[1].Samples.Single().Center.sqrMagnitude, Is.LessThan(1e-5));
            }
            finally
            {
                Object.DestroyImmediate(root);
                if (output.Asset != null)
                    Object.DestroyImmediate(output.Asset);
            }
        }

        [Test]
        public void BakeReportsLiveCollisionDependency()
        {
            source.Emitters[0].Collision = ParticleCollision.Scene;
            var result = ParticleBaker.Bake(source, BakeOptions.Default);
            Assert.IsFalse(result.Succeeded);
            Assert.That(result.Error, Does.Contain("scene collision"));
        }
    }
}
