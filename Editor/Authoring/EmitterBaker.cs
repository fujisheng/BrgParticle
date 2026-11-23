using Unity.Entities;

using BrgParticle;

namespace BrgParticle.Editor.Authoring
{
    public sealed class EmitterBaker : Baker<EmitterAuthoring>
    {
        public override void Bake(EmitterAuthoring source)
        {
            if (source.Effect == null && source.BakedEffect == null)
                return;
            var entity = GetEntity(TransformUsageFlags.Dynamic);
            DependsOn(source.Effect);
            DependsOn(source.BakedEffect);
            AddComponent(entity, new ParticleEffectSource
            {
                Effect = source.Effect, Baked = source.BakedEffect, Seed = source.Seed,
                Play = source.PlayOnEnable, ClearOnDestroy = source.ClearOnDisable, Backend = source.Backend
            });
        }
    }
}
