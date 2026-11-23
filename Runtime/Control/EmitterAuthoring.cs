using UnityEngine;

namespace BrgParticle
{
    [DisallowMultipleComponent]
    public sealed class EmitterAuthoring : MonoBehaviour
    {
        public ParticleWorldBehaviour Host;
        public ParticleEffectAsset Effect;
        public BakedEffectAsset BakedEffect;
        public bool PlayOnEnable = true;
        public bool ClearOnDisable;
        public uint Seed = 1;
        public ParticleBackend Backend;
        public Transform CustomSpace;
        private ParticleWorld world;
        private EffectHandle handle;

        public EffectHandle Handle => handle;

        private void OnEnable()
        {
            if (PlayOnEnable && Application.isPlaying)
                Play();
        }

        public EffectHandle Play()
        {
            if (Host == null)
                Host = FindFirstObjectByType<ParticleWorldBehaviour>();
            if (Host == null)
            {
                Debug.LogError("Add a Particle World to the scene or assign a Host.", this);
                return default;
            }
            if (world != null && world.IsAlive(handle))
                world.Clear(handle);
            world = Host.World;
            var options = new SpawnOptions
            {
                Matrix = transform.localToWorldMatrix, Follow = transform, CustomSpace = CustomSpace,
                Seed = Seed, Backend = Backend
            };
            handle = BakedEffect != null ? world.Spawn(BakedEffect, options) : world.Spawn(Effect, options);
            return handle;
        }

        public void Stop() => world?.Stop(handle);
        public void Clear() => world?.Clear(handle);

        private void OnDisable()
        {
            if (ClearOnDisable)
                Clear();
            else
                Stop();
        }
    }
}
