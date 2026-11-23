using UnityEngine;

using BrgParticle;

namespace BrgParticle.Samples
{
    [AddComponentMenu("Effects/BRG Particle Showcase")]
    public sealed class ParticleShowcase : MonoBehaviour
    {
        public BakedEffectAsset Playback;
        private ParticleWorld world;
        private ParticleEffectAsset burstAsset, trailAsset, ribbonAsset;
        private EffectHandle trail, ribbon;
        private float time, spawnTime, bakeTime;

        private void Start()
        {
            world = new ParticleWorld(new ParticleBudget { Particles = 4096, Emitters = 128, Trajectories = 1024 });
            burstAsset = Create("Violet sparks", new Color(.55f, .32f, 1f), ParticleTrailMode.Particle);
            var burst = burstAsset.Emitters[0];
            burst.Geometry = ParticleGeometry.VelocityBillboard;
            burst.Shape = EmissionShape.Cone;
            burst.ConeAngle = 65;
            burst.Speed = new Vector2(1.8f, 4);
            burst.Force = new Vector3(0, -2.5f, 0);
            burst.Lifetime = new Vector2(.25f, .6f);
            burst.Loop = false;
            burst.Duration = .05f;
            burst.Bursts = new[] { new ParticleBurst { Count = 140 } };

            trailAsset = Create("Turquoise emitter trail", new Color(.12f, 1, .75f), ParticleTrailMode.Emitter);
            trailAsset.Emitters[0].Trail.Width = .2f;
            trail = world.Spawn(trailAsset, SpawnOptions.At(transform.position));

            ribbonAsset = Create("Amber ribbon", new Color(1, .48f, .16f), ParticleTrailMode.Ribbon);
            var path = ribbonAsset.Emitters[0];
            path.Trail.Width = .13f;
            path.Trail.RibbonCount = 2;
            path.Speed = Vector2.zero;
            path.Lifetime = new Vector2(.5f, 1.55f);
            path.Rate = 30;
            ribbon = world.Spawn(ribbonAsset, SpawnOptions.At(transform.position));
        }

        private void Update()
        {
            if (world == null)
                return;
            time += Time.deltaTime;
            Vector3 center = transform.position;
            Move(trail, center + new Vector3(1.15f * Mathf.Cos(time * 3), .8f * Mathf.Sin(time * 3), 0));
            Move(ribbon, center + new Vector3(2.6f + .75f * Mathf.Cos(time * 2), Mathf.Sin(time * 2), 0));
            if (time > spawnTime)
            {
                spawnTime = time + .85f;
                world.Spawn(burstAsset, SpawnOptions.At(center + Vector3.left * 2.55f, (uint)(time * 100) + 1));
            }
            if (Playback != null && time > bakeTime)
            {
                bakeTime = time + Playback.Duration + .1f;
                world.Spawn(Playback, SpawnOptions.At(center + Vector3.down * 1.7f));
            }
            world.Advance(Time.deltaTime);
        }

        private void Move(EffectHandle handle, Vector3 position)
        {
            world.SetParameter(handle, new ParameterOverride
            {
                Parameter = ParticleParameter.Transform, Matrix = Matrix4x4.Translate(position)
            });
        }

        private static ParticleEffectAsset Create(string name, Color tint, ParticleTrailMode mode)
        {
            var effect = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            effect.name = name;
            var emitter = effect.Emitters[0];
            emitter.Rate = 0;
            emitter.StartColor = tint;
            emitter.Size = new Vector2(.055f, .11f);
            emitter.Trail.Mode = mode;
            emitter.Trail.MinDistance = .035f;
            emitter.Trail.Lifetime = .55f;
            return effect;
        }

        private void OnDestroy()
        {
            world?.Dispose();
            if (burstAsset != null) Destroy(burstAsset);
            if (trailAsset != null) Destroy(trailAsset);
            if (ribbonAsset != null) Destroy(ribbonAsset);
        }
    }
}
