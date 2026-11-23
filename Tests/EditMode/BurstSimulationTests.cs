using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

using BrgParticle;
using BrgParticle.Runtime.Simulation;
using BrgParticle.Runtime.Rendering;

namespace BrgParticle.Tests
{
    public sealed class BurstSimulationTests
    {
        private ParticleEffectAsset effect;
        private ParticleWorld world;

        [SetUp]
        public void Setup()
        {
            effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            var e = effect.Emitters[0];
            e.Rate = 0;
            e.Lifetime = Vector2.one * ParticleWorld.FixedDelta;
            e.Speed = Vector2.one * 3;
            e.MaxParticles = 1;
            world = new ParticleWorld(new ParticleBudget { Particles = 1, Emitters = 4 }, false);
        }

        [TearDown]
        public void Cleanup()
        {
            world.Dispose();
            Object.DestroyImmediate(effect);
        }

        [Test]
        public void RecoversExpiredSlotBeforeEmitting()
        {
            effect.Emitters[0].Bursts = new[]
            {
                new ParticleBurst { Count = 1, Time = 0 },
                new ParticleBurst { Count = 1, Time = ParticleWorld.FixedDelta }
            };
            world.Spawn(effect, SpawnOptions.At(Vector3.zero));
            world.Advance(ParticleWorld.FixedDelta);
            world.Advance(ParticleWorld.FixedDelta);
            var output = new List<RenderInstance>();
            world.Capture(output);
            Assert.That(output.Count, Is.EqualTo(1));
            Assert.That(output[0].Sample.Id, Is.EqualTo(2L));
            Assert.That(world.GetStats().DroppedParticles, Is.Zero);
        }

        [Test]
        public void CapsCatchUpSteps()
        {
            world.Spawn(effect, SpawnOptions.At(Vector3.zero));
            Assert.That(world.Advance(1), Is.EqualTo(4));
            Assert.That(world.GetStats().DroppedSeconds, Is.GreaterThan(.9));
        }

        [Test]
        public void StopDrainsAndRaisesDeathOnce()
        {
            var handle = world.Spawn(effect, SpawnOptions.At(Vector3.zero));
            int births = 0, deaths = 0;
            world.ParticleEventRaised += e =>
            {
                if (e.Type == ParticleEventType.Birth) births++;
                if (e.Type == ParticleEventType.Death) deaths++;
            };
            world.EmitBurst(handle, 0, 1);
            world.Advance(ParticleWorld.FixedDelta);
            world.Stop(handle);
            world.Advance(ParticleWorld.FixedDelta);
            world.Advance(ParticleWorld.FixedDelta);
            Assert.That(births, Is.EqualTo(1));
            Assert.That(deaths, Is.EqualTo(1));
            Assert.IsFalse(world.IsAlive(handle));
        }

        [Test]
        public void ParticleEmittedInTickRaisesCollisionEvent()
        {
            var emitter = effect.Emitters[0];
            emitter.Shape = EmissionShape.Point;
            emitter.Rotation = new Vector3(0, 0, 180);
            emitter.Rate = 60;
            emitter.Collision = ParticleCollision.Plane;
            emitter.CollisionCenter = Vector3.zero;
            emitter.CollisionSize = Vector3.up;
            int collisions = 0;
            world.ParticleEventRaised += entry =>
            {
                if (entry.Type == ParticleEventType.Collision)
                    collisions++;
            };
            world.Spawn(effect, SpawnOptions.At(new Vector3(0, .02f, 0)));
            world.Advance(ParticleWorld.FixedDelta);
            Assert.That(collisions, Is.EqualTo(1));
        }

        [Test]
        public void LocalParticlesFollowEffect()
        {
            effect.Emitters[0].Space = ParticleSpace.Local;
            var handle = world.Spawn(effect, SpawnOptions.At(Vector3.zero));
            world.EmitBurst(handle, 0, 1);
            world.Advance(0);
            world.SetParameter(handle, new ParameterOverride
            {
                Parameter = ParticleParameter.Transform, Matrix = Matrix4x4.Translate(Vector3.right)
            });
            world.Advance(0);
            var output = new List<RenderInstance>();
            world.Capture(output);
            Assert.That(output[0].Sample.Start.x, Is.EqualTo(1).Within(0.0001));
        }
    }
}
