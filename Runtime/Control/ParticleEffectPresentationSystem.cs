using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;

namespace BrgParticle
{
    public struct ParticleEffectSource : IComponentData
    {
        public UnityObjectRef<ParticleEffectAsset> Effect;
        public UnityObjectRef<BakedEffectAsset> Baked;
        public uint Seed;
        public bool Play;
        public bool ClearOnDestroy;
        public ParticleBackend Backend;
    }

    internal struct ActiveParticleEffect : ICleanupComponentData
    {
        public EffectHandle Handle;
        public Matrix4x4 Transform;
        public bool ClearOnDestroy;
        public bool Autoplay;
    }

    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation | WorldSystemFilterFlags.ClientSimulation)]
    public partial class ParticleEffectPresentationSystem : SystemBase
    {
        private EntityQuery sources, removed;
        private ParticleWorld ownedInstance;
        private ParticleWorld externalWorld;

        public ParticleWorld Runtime
        {
            get
            {
                if (externalWorld != null)
                    return externalWorld;
                return ownedInstance ??= new ParticleWorld(World, ParticleBudget.Default, true);
            }
        }

        // Allow ParticleWorldBehaviour to share one unified BRG ParticleWorld with ECS SubScenes!
        internal void BindSharedWorld(ParticleWorld shared) => externalWorld = shared;
        internal void UnbindSharedWorld(ParticleWorld shared)
        {
            if (externalWorld == shared)
                externalWorld = null;
        }

        protected override void OnCreate()
        {
            sources = GetEntityQuery(ComponentType.ReadOnly<ParticleEffectSource>(), ComponentType.ReadOnly<LocalToWorld>());
            removed = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<ActiveParticleEffect>() },
                None = new[] { ComponentType.ReadOnly<ParticleEffectSource>() }
            });
        }

        protected override void OnUpdate()
        {
            if (ownedInstance == null && externalWorld == null && sources.IsEmptyIgnoreFilter)
                return;

            using var ecb = new EntityCommandBuffer(Allocator.Temp);
            var runtime = Runtime;

            if (!removed.IsEmptyIgnoreFilter)
            {
                using var entities = removed.ToEntityArray(Allocator.Temp);
                using var actives = removed.ToComponentDataArray<ActiveParticleEffect>(Allocator.Temp);
                for (int i = 0; i < entities.Length; i++)
                {
                    var active = actives[i];
                    if (active.ClearOnDestroy)
                        runtime.Clear(active.Handle);
                    else
                        runtime.Stop(active.Handle);
                    ecb.RemoveComponent<ActiveParticleEffect>(entities[i]);
                }
            }

            if (!sources.IsEmptyIgnoreFilter)
            {
                using var entities = sources.ToEntityArray(Allocator.Temp);
                using var srcArray = sources.ToComponentDataArray<ParticleEffectSource>(Allocator.Temp);
                using var ltwArray = sources.ToComponentDataArray<LocalToWorld>(Allocator.Temp);
                for (int i = 0; i < entities.Length; i++)
                {
                    var entity = entities[i];
                    var source = srcArray[i];
                    var matrix = ltwArray[i].Value;
                    var pose = new Matrix4x4(matrix.c0, matrix.c1, matrix.c2, matrix.c3);
                    bool exists = EntityManager.HasComponent<ActiveParticleEffect>(entity);
                    var active = exists ? EntityManager.GetComponentData<ActiveParticleEffect>(entity) : default;
                    if (source.Play && !active.Autoplay)
                    {
                        var options = new SpawnOptions { Matrix = pose, Seed = source.Seed, Backend = source.Backend };
                        active.Handle = source.Baked.Value != null ? runtime.Spawn(source.Baked.Value, options)
                            : runtime.Spawn(source.Effect.Value, options);
                    }
                    else if (!source.Play && active.Autoplay)
                    {
                        runtime.Stop(active.Handle);
                    }
                    else if (active.Transform != pose && active.Handle.IsValid)
                    {
                        runtime.SetParameter(active.Handle, new ParameterOverride { Parameter = ParticleParameter.Transform, Matrix = pose });
                    }
                    active.Autoplay = source.Play;
                    active.ClearOnDestroy = source.ClearOnDestroy;
                    active.Transform = pose;
                    if (!exists)
                        ecb.AddComponent(entity, active);
                    else
                        ecb.SetComponent(entity, active);
                }
            }

            ecb.Playback(EntityManager);

            // Only advance owned world; external ParticleWorldBehaviour advances itself in LateUpdate.
            if (externalWorld == null)
                ownedInstance?.Advance(SystemAPI.Time.DeltaTime);
        }

        protected override void OnDestroy() => ownedInstance?.Dispose();
    }
}
