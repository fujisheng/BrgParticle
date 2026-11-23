using NUnit.Framework;
using UnityEngine;

using BrgParticle;
using BrgParticle.Runtime.Simulation;

namespace BrgParticle.Tests
{
    public sealed class EffectContractTests
    {
        private ParticleEffectAsset effect;

        [SetUp]
        public void CreateEffect()
        {
            effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            effect.Emitters[0].Rate = 0;
        }

        [TearDown]
        public void DestroyEffect() => Object.DestroyImmediate(effect);

        [Test]
        public void SharedEffectCompilesOnce()
        {
            using var world = new ParticleWorld(new ParticleBudget { Particles = 1, Emitters = 1000 }, false);
            for (int i = 0; i < 1000; i++)
                Assert.IsTrue(world.Spawn(effect, SpawnOptions.At(Vector3.zero)).IsValid);
            var stats = world.GetStats();
            Assert.That(stats.CompiledEffects, Is.EqualTo(1));
            Assert.That(stats.ActiveEmitters, Is.EqualTo(1000));
        }

        [Test]
        public void StaleHandleDoesNotAffectReusedEmitter()
        {
            using var world = new ParticleWorld(new ParticleBudget { Particles = 1, Emitters = 1 }, false);
            var old = world.Spawn(effect, SpawnOptions.At(Vector3.zero));
            world.Clear(old);
            world.Advance(0);
            var replacement = world.Spawn(effect, SpawnOptions.At(Vector3.zero));
            Assert.That(world.Stop(old), Is.EqualTo(ParticleCommandStatus.InvalidHandle));
            Assert.IsTrue(world.IsAlive(replacement));
        }

        [Test]
        public void RejectsSubEmitterCycle()
        {
            effect.Emitters[0].SubEmitters = new[] { new SubEmitter { EmitterIndex = 0, Count = 1 } };
            Assert.IsFalse(EffectCompiler.TryCompile(effect, out _, out var report));
            Assert.That(report.ToString(), Does.Contain("cycle"));
        }
    }
}
