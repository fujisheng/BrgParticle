using System;
using UnityEngine;

namespace BrgParticle
{
    public enum ParticleCommandStatus { Queued, InvalidHandle, InvalidParameter, BudgetExceeded, Unsupported }
    public enum ParticleParameter { RateMultiplier, Tint, Transform, PlaybackSpeed }

    public readonly struct EffectHandle : IEquatable<EffectHandle>
    {
        internal readonly int World;
        internal readonly int Slot;
        internal readonly uint Generation;
        public bool IsValid => World != 0 && Generation != 0;

        internal EffectHandle(int world, int slot, uint generation)
        {
            World = world;
            Slot = slot;
            Generation = generation;
        }

        public bool Equals(EffectHandle other) => World == other.World && Slot == other.Slot && Generation == other.Generation;
        public override bool Equals(object obj) => obj is EffectHandle other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(World, Slot, Generation);
    }

    public struct SpawnOptions
    {
        public Matrix4x4 Matrix;
        public Transform Follow;
        public Transform CustomSpace;
        public uint Seed;
        public ParticleBackend Backend;

        public static SpawnOptions At(Vector3 position, uint seed = 1)
        {
            return new SpawnOptions { Matrix = Matrix4x4.Translate(position), Seed = seed };
        }
    }

    public struct ParameterOverride
    {
        public ParticleParameter Parameter;
        public float Scalar;
        public Color Tint;
        public Matrix4x4 Matrix;
    }

    [Serializable]
    public struct ParticleBudget
    {
        internal const int MaximumPointsPerTrajectory = 256;
        [Min(1)] public int Particles;
        [Min(1)] public int Emitters;
        [Min(1)] public int Trajectories;
        [Min(2)] public int PointsPerTrajectory;
        [Min(1)] public int EventsPerTick;
        [Min(1)] public int SubEmitterDepth;
        [Min(1)] public int DrawGroups;
        [Min(1)] public int Cameras;

        public static ParticleBudget Default => new ParticleBudget
        {
            Particles = 100000,
            Emitters = 8192,
            Trajectories = 10000,
            PointsPerTrajectory = 16,
            EventsPerTick = 4096,
            SubEmitterDepth = 4,
            DrawGroups = 512,
            Cameras = 8
        };

        internal ParticleBudget Validated()
        {
            var defaults = Default;
            return new ParticleBudget
            {
                Particles = Particles > 0 ? Mathf.Min(Particles, 1_048_576) : defaults.Particles,
                Emitters = Emitters > 0 ? Mathf.Min(Emitters, 32768) : defaults.Emitters,
                Trajectories = Trajectories > 0 ? Mathf.Min(Trajectories, 65536) : defaults.Trajectories,
                PointsPerTrajectory = PointsPerTrajectory > 0
                    ? Mathf.Clamp(PointsPerTrajectory, 2, MaximumPointsPerTrajectory) : defaults.PointsPerTrajectory,
                EventsPerTick = EventsPerTick > 0 ? Mathf.Min(EventsPerTick, 65536) : defaults.EventsPerTick,
                SubEmitterDepth = SubEmitterDepth > 0 ? Mathf.Min(SubEmitterDepth, 32) : defaults.SubEmitterDepth,
                DrawGroups = DrawGroups > 0 ? Mathf.Min(DrawGroups, 8192) : defaults.DrawGroups,
                Cameras = Cameras > 0 ? Mathf.Min(Cameras, 32) : defaults.Cameras
            };
        }
    }

    public struct ParticleStats
    {
        public int ActiveEffects, ActiveEmitters, ActiveParticles, ActivePages, ActiveTrails, TrailPoints, TrailSegments;
        public int DrawGroups;
        public int CompiledEffects;
        public ulong DroppedParticles, DroppedEvents, DroppedTrailSamples;
        public ulong UploadedBytes, MappedUploads, DroppedDrawInstances, DroppedViews;
        public long RenderBufferBytes;
        public double DroppedSeconds;
    }

    public readonly struct ParticleEvent
    {
        public readonly EffectHandle Effect;
        public readonly int Emitter;
        public readonly ParticleEventType Type;
        public readonly Vector3 Position;

        internal ParticleEvent(EffectHandle effect, int emitter, ParticleEventType type, Vector3 position)
        {
            Effect = effect;
            Emitter = emitter;
            Type = type;
            Position = position;
        }
    }
}
