using Unity.Entities;
using UnityEngine;

namespace BrgParticle
{
    [DisallowMultipleComponent]
    public sealed class ParticleWorldBehaviour : MonoBehaviour
    {
        public ParticleBudget Capacity = ParticleBudget.Default;
        public bool UseUnscaledTime;
        public bool ShareWithEcs = true;
        private ParticleWorld world;

        public ParticleWorld World
        {
            get
            {
                if (world == null)
                {
                    world = new ParticleWorld(Capacity);
                    if (ShareWithEcs && Unity.Entities.World.DefaultGameObjectInjectionWorld != null)
                    {
                        var sys = Unity.Entities.World.DefaultGameObjectInjectionWorld.GetExistingSystemManaged<ParticleEffectPresentationSystem>();
                        sys?.BindSharedWorld(world);
                    }
                }
                return world;
            }
        }

        private void LateUpdate() => world?.Advance(UseUnscaledTime ? Time.unscaledDeltaTime : Time.deltaTime);

        private void OnDestroy()
        {
            if (world != null)
            {
                if (ShareWithEcs && Unity.Entities.World.DefaultGameObjectInjectionWorld != null)
                {
                    var sys = Unity.Entities.World.DefaultGameObjectInjectionWorld.GetExistingSystemManaged<ParticleEffectPresentationSystem>();
                    sys?.UnbindSharedWorld(world);
                }
                world.Dispose();
                world = null;
            }
        }
    }
}
