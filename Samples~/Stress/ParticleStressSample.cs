using UnityEngine;

using BrgParticle;

namespace BrgParticle.Samples
{
    [AddComponentMenu("Effects/BRG Particle Stress")]
    public sealed class ParticleStressSample : MonoBehaviour
    {
        [Min(1)] public int Emitters = 1000;
        [Min(1)] public int Particles = 100000;
        public ParticleBackend Backend = ParticleBackend.Burst;
        public ParticleBlend Blend = ParticleBlend.Additive;
        public ParticleStats Stats { get; private set; }
        private ParticleWorld world;
        private ParticleEffectAsset configuration;
        private float nextReport;

        private void Start()
        {
            int particles = Mathf.Clamp(Particles, 1, 1_048_576);
            int emitters = Mathf.Clamp(Emitters, 1, Mathf.Min(particles, 32768));
            world = new ParticleWorld(new ParticleBudget
            {
                Particles = particles, Emitters = emitters,
                EventsPerTick = emitters + 32, Trajectories = 1
            });
            configuration = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            var emitter = configuration.Emitters[0];
            emitter.MaxParticles = Mathf.CeilToInt(particles / (float)emitters);
            emitter.Rate = 0;
            emitter.Lifetime = Vector2.one * 120;
            emitter.Size = Vector2.one * .009f;
            emitter.Speed = Vector2.zero;
            emitter.StartColor = new Color(.2f, .55f, 1f, .4f);
            emitter.Shape = EmissionShape.Box;
            emitter.ShapeSize = new Vector3(7, 3.5f, 1);
            emitter.Blend = Blend;
            int sent = 0;
            for (int i = 0; i < emitters && sent < particles; i++)
            {
                var options = SpawnOptions.At(transform.position, (uint)i + 1);
                options.Backend = Backend;
                var handle = world.Spawn(configuration, options);
                int amount = Mathf.Min(emitter.MaxParticles, particles - sent);
                if (world.EmitBurst(handle, 0, amount) == ParticleCommandStatus.Queued)
                    sent += amount;
            }
        }

        private void Update()
        {
            world?.Advance(Time.deltaTime);
            if (world != null && Time.unscaledTime > nextReport)
            {
                nextReport = Time.unscaledTime + 1;
                Stats = world.GetStats();
            }
        }

        private void OnDestroy()
        {
            world?.Dispose();
            if (configuration != null) Destroy(configuration);
        }
    }
}
