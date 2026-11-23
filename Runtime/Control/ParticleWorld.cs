using System;
using System.Collections.Generic;
using System.Threading;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using Random = Unity.Mathematics.Random;

using BrgParticle.Runtime.Simulation;
using BrgParticle.Runtime.Rendering;
using BrgParticle.Runtime.Compute;
using BrgParticle.Runtime.Playback;
using BrgParticle.Runtime.Urp;

namespace BrgParticle
{
    internal struct ParticleEmitterEntity : IComponentData
    {
        public int EffectSlot, RuntimeSlot, EmitterIndex;
        public uint Generation, Seed;
    }

    public sealed partial class ParticleWorld : IDisposable
    {
        public const float FixedDelta = 1f / 60f;
        public const int MaxFixedSteps = 4;
        private static int nextWorldId;
        private static readonly ProfilerMarker SimulationMarker = new ProfilerMarker("BrgParticle Simulate");
        private static readonly ProfilerMarker IntegrationMarker = new ProfilerMarker("BrgParticle Integrate");
        private static readonly ProfilerMarker PublishMarker = new ProfilerMarker("BrgParticle Publish");
        private static readonly ProfilerMarker CommandsMarker = new ProfilerMarker("BrgParticle Apply Commands");
        private static readonly ProfilerMarker CaptureParticlesMarker = new ProfilerMarker("BrgParticle Capture Particles");

        private sealed class EffectInstance
        {
            public EffectHandle Handle;
            public BakedState Baked;
            public RuntimeEmitter[] Emitters;
            public int EmitterCount;
            public Matrix4x4 Matrix;
            public Transform Follow, CustomSpace;
            public ParticleBackend Backend;
            public uint Seed;
            public bool Playing;
            public bool Compute;
            public bool Paused;
            public float Rate, Speed, TrailTime;
            public Color Tint;
            public int Alive, Tracks;

            public void Reset(EffectHandle handle, int emitterCount, in SpawnOptions options)
            {
                Handle = handle;
                Baked = null;
                if (Emitters == null || Emitters.Length < emitterCount)
                    Emitters = emitterCount > 0 ? new RuntimeEmitter[emitterCount] : Array.Empty<RuntimeEmitter>();
                EmitterCount = emitterCount;
                Follow = options.Follow;
                CustomSpace = options.CustomSpace;
                Matrix = options.Matrix == default ? Matrix4x4.identity : options.Matrix;
                Seed = options.Seed == 0 ? 1u : options.Seed;
                Backend = options.Backend;
                Playing = true;
                Compute = false;
                Paused = false;
                Rate = 1f;
                Speed = 1f;
                TrailTime = 0f;
                Tint = Color.white;
                Alive = 0;
                Tracks = 0;
            }
        }

        private sealed class RuntimeEmitter
        {
            public EffectInstance Effect;
            public CompiledEmitter Definition;
            public Entity Entity;
            public int Slot, Index, Alive, DrawGroupId, ExtendedCurveOffset;
            public uint Sequence;
            public int GpuGroup, GpuTrailGroup;
            public uint GpuGeneration;
            public float GpuUntil, GpuDrain, GpuChainReach;
            public Bounds GpuBounds;
            public double Time, Fraction, DistanceFraction;
            public bool EmissionFinished, HasPreviousPosition, TransformCached;
            public Vector3 PreviousPosition, EmitterVelocity;
            public float FrameMovedDistance;
            public Matrix4x4 LastRootMatrix, EmitterMatrix, InverseEmitterMatrix, SimulationMatrix, InverseSimulation;
            public float SimulationScale, GeometryExtent;
            public Vector3 WorldAxis;
            public Quaternion SimulationRotation;
            public Transform AnimationAnchor;
            public ParticleBakeParameters AnimationParameters;
            public float AnimationRate, AnimationSize;
            public Color AnimationTint;

            public ParticleEmitterSettings Settings => Definition.Settings;

            public void Reset(int slot, int index, EffectInstance effect, CompiledEmitter definition, Entity entity,
                uint gpuGen, int drawGroupId, int extendedCurveOffset)
            {
                Slot = slot;
                Index = index;
                Effect = effect;
                Definition = definition;
                Entity = entity;
                Alive = 0;
                DrawGroupId = drawGroupId;
                ExtendedCurveOffset = extendedCurveOffset;
                Sequence = 0;
                GpuGroup = 0;
                GpuTrailGroup = -1;
                GpuGeneration = gpuGen;
                GpuUntil = 0;
                GpuDrain = 0;
                GpuChainReach = 0;
                GpuBounds = default;
                Time = 0;
                Fraction = 0;
                DistanceFraction = 0;
                EmissionFinished = false;
                HasPreviousPosition = false;
                TransformCached = false;
                PreviousPosition = Vector3.zero;
                EmitterVelocity = Vector3.zero;
                FrameMovedDistance = 0f;
                GeometryExtent = definition.GeometryExtent;
                AnimationAnchor = null;
                AnimationParameters = null;
                AnimationRate = 1f;
                AnimationSize = 1f;
                AnimationTint = Color.white;
            }
        }

        private sealed class DrawGroupRecord
        {
            public int Id;
            public BrgRegistry.DrawKey Key;
            public int DynamicEmitters;
            public bool Dirty = true;
        }

        private enum CommandKind { Emit, Override, Pause, Resume, Stop, Clear, Seek }
        private struct Command
        {
            public CommandKind Kind;
            public EffectHandle Handle;
            public BakedState Baked;
            public ParameterOverride Data;
            public int Emitter, Count;
        }

        private struct DeferredSpawn
        {
            public RuntimeEmitter Target;
            public Vector3 Position;
            public Color InheritColor;
            public float InheritSize;
            public float InheritAngle;
            public float InheritLifetime;
            public ParticleSubEmitterInherit InheritFlags;
            public int Count, Depth;
        }

        private readonly int worldId;
        private readonly World ecsWorld;
        private readonly EntityArchetype emitterType;
        private readonly bool ownsWorld;
        private readonly bool rendering;
        private readonly ParticleBudget budget;
        private readonly ParticlePagePool particles;
        private NativeArray<SimulationEmitter> emitterData;
        private NativeList<CurveSample> curves;
        private NativeList<ExtendedCurveSample> extendedCurves;
        private readonly Dictionary<CompiledEmitter, int> extendedCurveOffsets = new Dictionary<CompiledEmitter, int>();
        private readonly EffectInstance[] effects;
        private readonly RuntimeEmitter[] emitters;
        private readonly uint[] generations, emitterGenerations;
        private readonly Stack<int> availableEffects, availableEmitters;
        private readonly Stack<EffectInstance> effectPool;
        private readonly Stack<RuntimeEmitter> emitterPool;
        private readonly List<int> activeEffects;
        private readonly Dictionary<ParticleEffectAsset, CompiledEffect> compiled = new Dictionary<ParticleEffectAsset, CompiledEffect>();
        private readonly Dictionary<BrgRegistry.DrawKey, DrawGroupRecord> drawGroups = new Dictionary<BrgRegistry.DrawKey, DrawGroupRecord>();
        private readonly List<DrawGroupRecord> drawGroupList = new List<DrawGroupRecord>();
        private readonly List<int> priorityOrder;
        private readonly Comparison<int> comparePriority;
        private readonly List<Command> commands;
        private List<DeferredSpawn> nextEvents, dueEvents;
        private readonly List<ParticleEvent> notifications;
        private NativeList<RaycastCommand> rays;
        private NativeList<RaycastHit> hits;
        private readonly List<int> raySlots = new List<int>();
        private double accumulator, droppedSeconds;
        private ulong droppedParticles, droppedEvents;
        private long nextParticleId;
        private bool disposed, advancing, sortDirty;

        public event Action<ParticleEvent> ParticleEventRaised;
        public World EcsWorld => ecsWorld;
        public ParticleBudget Budget => budget;

        public ParticleWorld(ParticleBudget capacity = default, bool enableRendering = true)
            : this(null, capacity, enableRendering)
        {
        }

        internal ParticleWorld(World sharedWorld, ParticleBudget capacity, bool enableRendering)
        {
            worldId = Interlocked.Increment(ref nextWorldId);
            ecsWorld = sharedWorld ?? new World("BrgParticle " + worldId);
            ownsWorld = sharedWorld == null;
            emitterType = ecsWorld.EntityManager.CreateArchetype(typeof(ParticleEmitterEntity));
            budget = capacity.Validated();
            rendering = enableRendering;
            particles = new ParticlePagePool(budget.Particles, budget.DrawGroups);
            emitterData = new NativeArray<SimulationEmitter>(budget.Emitters, Allocator.Persistent);
            curves = new NativeList<CurveSample>(128, Allocator.Persistent);
            extendedCurves = new NativeList<ExtendedCurveSample>(64, Allocator.Persistent);
            effects = new EffectInstance[budget.Emitters];
            emitters = new RuntimeEmitter[budget.Emitters];
            generations = new uint[budget.Emitters];
            emitterGenerations = new uint[budget.Emitters];
            availableEffects = FreeSlots(budget.Emitters);
            availableEmitters = FreeSlots(budget.Emitters);
            effectPool = new Stack<EffectInstance>(Math.Min(budget.Emitters, 256));
            emitterPool = new Stack<RuntimeEmitter>(Math.Min(budget.Emitters, 256));
            activeEffects = new List<int>(budget.Emitters);
            priorityOrder = new List<int>(budget.Emitters);
            comparePriority = ComparePriority;
            commands = new List<Command>(budget.EventsPerTick);
            nextEvents = new List<DeferredSpawn>(budget.EventsPerTick);
            dueEvents = new List<DeferredSpawn>(budget.EventsPerTick);
            notifications = new List<ParticleEvent>(budget.EventsPerTick);
        }

        private static Stack<int> FreeSlots(int count)
        {
            var stack = new Stack<int>(count);
            for (int index = count - 1; index >= 0; index--)
                stack.Push(index);
            return stack;
        }

        private int ResolveDrawGroup(ParticleEmitterSettings settings)
        {
            var key = new BrgRegistry.DrawKey(settings);
            if (!drawGroups.TryGetValue(key, out var rec))
            {
                rec = new DrawGroupRecord { Id = drawGroupList.Count, Key = key, Dirty = true };
                drawGroups.Add(key, rec);
                drawGroupList.Add(rec);
            }
            return rec.Id;
        }

        private void MarkDrawGroupDirty(int groupId)
        {
            if ((uint)groupId < (uint)drawGroupList.Count)
                drawGroupList[groupId].Dirty = true;
        }

        public EffectHandle Spawn(ParticleEffectAsset effect, in SpawnOptions options) =>
            SpawnBound(effect, options, null, null);

        internal EffectHandle SpawnBound(ParticleEffectAsset effect, in SpawnOptions options,
            Transform[] anchors, ParticleBakeParameters[] parameters)
        {
            ThrowIfDisposed();
            if (advancing)
                throw new InvalidOperationException("Spawn effects outside the simulation callback. Use sub-emitters for in-step effects.");
            if (effect == null)
                return default;
            if (!compiled.TryGetValue(effect, out var definition))
            {
                if (!EffectCompiler.TryCompile(effect, curves.Length, out definition, out var report))
                {
                    Debug.LogError(report.ToString(), effect);
                    return default;
                }
                foreach (var emitter in definition.Emitters)
                {
                    foreach (var sample in emitter.Curves)
                        curves.Add(sample);
                    if (emitter.HasExtendedCurves)
                    {
                        extendedCurveOffsets.Add(emitter, extendedCurves.Length);
                        foreach (var ext in emitter.ExtendedCurves)
                            extendedCurves.Add(ext);
                    }
                }
                compiled.Add(effect, definition);
            }
            if (definition.EmitterCount > availableEmitters.Count || availableEffects.Count == 0)
                return default;

            var instance = ReserveEffect(options, definition.EmitterCount);
            bool anyPrewarm = false;
            float prewarmDuration = 0f;
            for (int index = 0; index < definition.Emitters.Length; index++)
            {
                var def = definition.Emitters[index];
                if (def.Settings.Needs3DTransform)
                    particles.Ensure3DColumns();
                ReserveEmitter(instance, def, index);
                var emitter = instance.Emitters[index];
                if (anchors != null)
                {
                    emitter.AnimationAnchor = anchors[index];
                    emitter.AnimationParameters = parameters[index];
                    UpdateTransform(emitter, 0f);
                }
                if (def.Settings.Prewarm && def.Settings.Loop && !def.Settings.OnlySubEmitter)
                {
                    anyPrewarm = true;
                    prewarmDuration = Mathf.Max(prewarmDuration, def.Settings.Duration);
                }
            }
            sortDirty = true;

            if (TryStartCompute(instance))
                return instance.Handle;

            if (anyPrewarm)
            {
                int ticks = Mathf.CeilToInt(Mathf.Min(prewarmDuration, 30) / FixedDelta);
                advancing = true;
                try
                {
                    for (int i = 0; i < ticks; i++)
                        Simulate(FixedDelta, instance);
                }
                finally
                {
                    advancing = false;
                }
            }
            return instance.Handle;
        }

        private EffectInstance ReserveEffect(in SpawnOptions options, int emitterCount)
        {
            int slot = availableEffects.Pop();
            uint generation = unchecked(generations[slot] + 1);
            generations[slot] = generation == 0 ? 1 : generation;
            var instance = effectPool.Count > 0 ? effectPool.Pop() : new EffectInstance();
            instance.Reset(new EffectHandle(worldId, slot, generations[slot]), emitterCount, in options);
            effects[slot] = instance;
            activeEffects.Add(slot);
            return instance;
        }

        private void ReserveEmitter(EffectInstance effect, CompiledEmitter definition, int index)
        {
            int slot = availableEmitters.Pop();
            var entity = ecsWorld.EntityManager.CreateEntity(emitterType);
            ecsWorld.EntityManager.SetComponentData(entity, new ParticleEmitterEntity
            {
                EffectSlot = effect.Handle.Slot, RuntimeSlot = slot, EmitterIndex = index,
                Generation = effect.Handle.Generation, Seed = effect.Seed
            });
            if (++emitterGenerations[slot] == 0)
                emitterGenerations[slot]++;

            int drawGroupId = ResolveDrawGroup(definition.Settings);
            var groupRec = drawGroupList[drawGroupId];
            if (!definition.StaticAppearance)
                groupRec.DynamicEmitters++;
            groupRec.Dirty = true;

            int extOffset = definition.HasExtendedCurves &&
                extendedCurveOffsets.TryGetValue(definition, out int eo) ? eo : -1;
            var state = emitterPool.Count > 0 ? emitterPool.Pop() : new RuntimeEmitter();
            state.Reset(slot, index, effect, definition, entity, emitterGenerations[slot], drawGroupId, extOffset);
            effect.Emitters[index] = emitters[slot] = state;
            priorityOrder.Add(slot);
            if ((state.Settings.Trail?.Mode ?? ParticleTrailMode.Off) != ParticleTrailMode.Off)
                trailEmitterCount++;
            UpdateTransform(state, 0f);
        }

        private void SortEmitters()
        {
            if (!sortDirty)
                return;
            priorityOrder.Sort(comparePriority);
            sortDirty = false;
        }

        private int ComparePriority(int a, int b)
        {
            int priority = emitters[b].Settings.Priority.CompareTo(emitters[a].Settings.Priority);
            return priority != 0 ? priority : a.CompareTo(b);
        }

        public bool IsAlive(EffectHandle handle) => Find(handle) != null;

        public ParticleBackend GetBackend(EffectHandle handle)
        {
            var effect = Find(handle);
            return effect != null && IsComputeActive(effect) ? ParticleBackend.Compute : ParticleBackend.Burst;
        }

        public ParticleCommandStatus EmitBurst(EffectHandle handle, int emitterIndex, int count)
        {
            var effect = Find(handle);
            if (effect == null)
                return ParticleCommandStatus.InvalidHandle;
            if ((uint)emitterIndex >= (uint)effect.EmitterCount || count <= 0)
                return ParticleCommandStatus.InvalidParameter;
            return Enqueue(handle, CommandKind.Emit, default, emitterIndex, count);
        }

        public ParticleCommandStatus SetParameter(EffectHandle handle, in ParameterOverride value)
        {
            if (value.Parameter == ParticleParameter.RateMultiplier || value.Parameter == ParticleParameter.PlaybackSpeed)
            {
                if (!float.IsFinite(value.Scalar) || value.Scalar < 0 || value.Scalar > 10)
                    return ParticleCommandStatus.InvalidParameter;
            }
            else if (value.Parameter == ParticleParameter.Transform)
            {
                for (int i = 0; i < 16; i++)
                    if (!float.IsFinite(value.Matrix[i]))
                        return ParticleCommandStatus.InvalidParameter;
            }
            else if (value.Parameter == ParticleParameter.Tint)
            {
                if (!math.all(math.isfinite(ColorVector(value.Tint))))
                    return ParticleCommandStatus.InvalidParameter;
            }
            else
            {
                return ParticleCommandStatus.InvalidParameter;
            }
            return Enqueue(handle, CommandKind.Override, value);
        }

        public ParticleCommandStatus Pause(EffectHandle handle) => Enqueue(handle, CommandKind.Pause);
        public ParticleCommandStatus Resume(EffectHandle handle) => Enqueue(handle, CommandKind.Resume);
        public ParticleCommandStatus Stop(EffectHandle handle) => Enqueue(handle, CommandKind.Stop);
        public ParticleCommandStatus Clear(EffectHandle handle) => Enqueue(handle, CommandKind.Clear);

        private ParticleCommandStatus Enqueue(EffectHandle handle, CommandKind kind, ParameterOverride data = default, int emitter = 0, int count = 0)
        {
            if (Find(handle) == null)
                return ParticleCommandStatus.InvalidHandle;
            if (commands.Count >= budget.EventsPerTick)
                return ParticleCommandStatus.BudgetExceeded;
            commands.Add(new Command { Kind = kind, Handle = handle, Data = data, Emitter = emitter, Count = count });
            return ParticleCommandStatus.Queued;
        }

        private EffectInstance Find(EffectHandle handle)
        {
            if (disposed || handle.World != worldId || (uint)handle.Slot >= (uint)effects.Length)
                return null;
            var instance = effects[handle.Slot];
            return instance != null && instance.Handle.Generation == handle.Generation ? instance : null;
        }

        public int Advance(float seconds)
        {
            ThrowIfDisposed();
            if (!float.IsFinite(seconds) || seconds < 0)
                throw new ArgumentOutOfRangeException(nameof(seconds));
            if (advancing)
                throw new InvalidOperationException("ParticleWorld cannot advance recursively.");
            if (renderer != null && renderer.InRenderContext)
            {
                accumulator += seconds;
                return 0;
            }
            advancing = true;
            try
            {
                accumulator += seconds;
                double maxDebt = (double)FixedDelta * MaxFixedSteps;
                if (accumulator > maxDebt)
                {
                    droppedSeconds += accumulator - maxDebt;
                    accumulator = maxDebt;
                }
                ApplyCommands();
                int ticks = 0;
                while (ticks < MaxFixedSteps && accumulator + 1e-8 >= FixedDelta)
                {
                    Simulate(FixedDelta, null);
                    accumulator = Math.Max(0, accumulator - FixedDelta);
                    ticks++;
                }
                if (ticks == 0)
                    TickCompute(0, null);
                if (rendering)
                {
                    using var marker = PublishMarker.Auto();
                    PublishRendering();
                }
                return ticks;
            }
            finally
            {
                advancing = false;
            }
        }

        private void ApplyCommands()
        {
            using var marker = CommandsMarker.Auto();
            for (int index = 0; index < commands.Count; index++)
            {
                var command = commands[index];
                var effect = Find(command.Handle);
                if (effect == null)
                    continue;
                switch (command.Kind)
                {
                    case CommandKind.Emit:
                        var emitter = effect.Emitters[command.Emitter];
                        UpdateTransform(emitter, 0f);
                        if (!EmitCompute(emitter, command.Count))
                            Emit(emitter, command.Count, default, 0, false, default);
                        break;
                    case CommandKind.Override:
                        ApplyOverride(effect, command.Data);
                        break;
                    case CommandKind.Pause:
                        effect.Paused = true;
                        break;
                    case CommandKind.Resume:
                        effect.Paused = false;
                        break;
                    case CommandKind.Stop:
                        effect.Playing = false;
                        ApplyPlaybackStop(effect);
                        break;
                    case CommandKind.Seek:
                        effect.Baked.Time = command.Data.Scalar;
                        effect.Baked.Finished = false;
                        break;
                    case CommandKind.Clear:
                        Release(effect);
                        break;
                }
            }
            commands.Clear();
        }

        private void ApplyOverride(EffectInstance effect, ParameterOverride value)
        {
            if (value.Parameter == ParticleParameter.RateMultiplier)
                effect.Rate = value.Scalar;
            else if (value.Parameter == ParticleParameter.Tint)
            {
                if (effect.Tint != value.Tint)
                {
                    effect.Tint = value.Tint;
                    for (int i = 0; i < effect.EmitterCount; i++)
                        MarkDrawGroupDirty(effect.Emitters[i].DrawGroupId);
                }
            }
            else if (value.Parameter == ParticleParameter.PlaybackSpeed)
                effect.Speed = value.Scalar;
            else
            {
                effect.Matrix = value.Matrix;
                effect.Follow = null;
                for (int i = 0; i < effect.EmitterCount; i++)
                {
                    var e = effect.Emitters[i];
                    UpdateTransform(e, 0f);
                    if (e.Settings.Space != ParticleSpace.World)
                        MarkDrawGroupDirty(e.DrawGroupId);
                }
            }
        }

        private unsafe void Simulate(float dt, EffectInstance only)
        {
            using var marker = SimulationMarker.Auto();
            SortEmitters();

            // 1. Reclaim expired particles ONLY across pages flagged by BurstParticleSimulator (O(1) skip when none expired!)
            if (particles.ExpiredFlag[0] != 0)
            {
                bool anyStillExpired = false;
                for (int pIdx = particles.ActivePages.Length - 1; pIdx >= 0; pIdx--)
                {
                    int page = particles.ActivePages[pIdx];
                    if (particles.PageHasExpired[page] == 0)
                        continue;
                    int baseSlot = page * ParticlePagePool.PageSize;
                    bool pageStillExpired = false;
                    for (int local = particles.PageCounts[page] - 1; local >= 0; local--)
                    {
                        int slot = baseSlot + local;
                        var life = particles.Life[slot];
                        if (!(life.Age + 1e-6f >= life.Lifetime))
                            continue;
                        var emitter = emitters[life.EmitterSlot];
                        if ((only == null || emitter.Effect == only) && !emitter.Effect.Paused)
                        {
                            OnParticleDeath(emitter, slot);
                            Notify(emitter, ParticleEventType.Death, WorldPosition(emitter, slot), life);
                            FreeParticle(emitter, page, local);
                        }
                        else
                        {
                            pageStillExpired = true;
                        }
                    }
                    if (particles.PageCounts[page] > 0)
                        particles.PageHasExpired[page] = pageStillExpired ? (byte)1 : (byte)0;
                    anyStillExpired |= pageStillExpired;
                }
                particles.ExpiredFlag[0] = anyStillExpired ? 1 : 0;
            }

            // 2. Process due sub-emitter spawns
            var events = dueEvents;
            for (int i = 0; i < events.Count; i++)
            {
                var request = events[i];
                if (!request.Target.Effect.Paused && (request.Target.Effect == only || only == null))
                {
                    UpdateTransform(request.Target, 0f);
                    Emit(request.Target, request.Count, request.Position, request.Depth, true, in request);
                }
                else if (nextEvents.Count < budget.EventsPerTick)
                {
                    nextEvents.Add(request);
                }
            }
            events.Clear();

            // 3. Advance trail clocks
            foreach (int slot in activeEffects)
            {
                var effect = effects[slot];
                if (!effect.Paused && (only == null || effect == only))
                    effect.TrailTime += dt * effect.Speed;
            }

            // 4. Update emitter transforms (cached when root hasn't moved), build Burst SimulationEmitter table, emit new particles
            float3 gravity = Physics.gravity;
            bool hasCollisions = false, hasSceneCollisions = false;
            for (int pIdx = 0; pIdx < priorityOrder.Count; pIdx++)
            {
                int slot = priorityOrder[pIdx];
                var emitter = emitters[slot];
                var effect = emitter.Effect;
                var def = emitter.Definition;
                var settings = def.Settings;
                float elapsed = !effect.Paused && (only == null || effect == only) ? dt * effect.Speed : 0f;
                bool moved = UpdateTransform(emitter, elapsed);
                if (moved && settings.Space != ParticleSpace.World)
                    MarkDrawGroupDirty(emitter.DrawGroupId);
                if (emitter.AnimationParameters != null)
                    MarkDrawGroupDirty(emitter.DrawGroupId);

                float3 effForce = (float3)settings.Force + gravity * settings.GravityModifier;
                float3x3 worldToSim = settings.Space == ParticleSpace.World
                    ? float3x3.identity
                    : new float3x3(
                        new float3(emitter.InverseSimulation.m00, emitter.InverseSimulation.m10, emitter.InverseSimulation.m20),
                        new float3(emitter.InverseSimulation.m01, emitter.InverseSimulation.m11, emitter.InverseSimulation.m21),
                        new float3(emitter.InverseSimulation.m02, emitter.InverseSimulation.m12, emitter.InverseSimulation.m22));

                emitterData[slot] = new SimulationEmitter
                {
                    ScaleTime = elapsed > 0 ? effect.Speed : 0f,
                    Drag = settings.Drag,
                    Noise = settings.Noise,
                    NoiseFrequency = settings.NoiseFrequency > 0 ? settings.NoiseFrequency : 1f,
                    NoiseScrollSpeed = settings.NoiseScrollSpeed,
                    NoiseOctaves = settings.NoiseOctaves,
                    NoiseStrengthAxes = settings.NoiseStrengthAxes,
                    NoiseRotationAmount = settings.NoiseRotationAmount,
                    NoiseSizeAmount = settings.NoiseSizeAmount,
                    Force = effForce,
                    Collision = settings.Collision,
                    CollisionCenter = settings.CollisionCenter,
                    CollisionSize = settings.CollisionSize,
                    Bounce = settings.Bounce,
                    CollisionDampen = settings.CollisionDampen,
                    CollisionLifetimeLoss = settings.CollisionLifetimeLoss,
                    VelocityOrbital = settings.VelocityOrbital,
                    VelocityRadial = settings.VelocityRadial,
                    Origin = emitter.InverseSimulation.MultiplyPoint3x4(emitter.EmitterMatrix.GetColumn(3)),
                    SpeedLimit = settings.SpeedLimit,
                    SpeedLimit3D = settings.SpeedLimit3D,
                    LimitDampen = settings.LimitDampen,
                    WorldToSimRotation = worldToSim,
                    Curves = def.CurveOffset,
                    ExtendedCurves = emitter.ExtendedCurveOffset,
                    Flags = def.StaticSimFlags
                };
                if (elapsed > 0 && effect.Playing && !emitter.EmissionFinished && !settings.OnlySubEmitter)
                    TickEmission(emitter, elapsed);
                if (emitter.Alive != 0)
                {
                    hasCollisions |= settings.Collision != ParticleCollision.Disabled;
                    hasSceneCollisions |= settings.Collision == ParticleCollision.Scene;
                }
            }

            // 5. Parallel per-page Burst SIMD simulation!
            if (particles.ActivePages.Length > 0)
            {
                var job = new BurstParticleSimulator
                {
                    ActivePages = particles.ActivePages.AsArray(),
                    PageCounts = particles.PageCounts,
                    PageUniformEmitter = particles.PageUniformEmitter,
                    Emitters = emitterData,
                    Curves = curves.AsArray(),
                    ExtendedCurves = extendedCurves.AsArray(),
                    Positions = particles.Positions,
                    Previous = particles.Previous,
                    Velocities = particles.Velocities,
                    Life = particles.Life,
                    Rotation3D = particles.Rotation3D,
                    PageHasExpired = particles.PageHasExpired,
                    ExpiredFlagPtr = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(particles.ExpiredFlag),
                    Has3DColumns = particles.Has3DColumns,
                    DeltaTime = dt
                };
                using (IntegrationMarker.Auto())
                    job.Schedule(particles.ActivePages.Length, 8).Complete();
                if (hasSceneCollisions)
                    ResolveSceneCollisions();
            }

            // 6. Collision notifications & sub-emitters
            if (hasCollisions)
            {
                for (int pIdx = particles.ActivePages.Length - 1; pIdx >= 0; pIdx--)
                {
                    int page = particles.ActivePages[pIdx];
                    int baseSlot = page * ParticlePagePool.PageSize;
                    int count = particles.PageCounts[page];
                    for (int local = count - 1; local >= 0; local--)
                    {
                        int slot = baseSlot + local;
                        var life = particles.Life[slot];
                        if (!life.Collided)
                            continue;
                        var emitter = emitters[life.EmitterSlot];
                        Notify(emitter, ParticleEventType.Collision, WorldPosition(emitter, slot), life);
                    }
                }
            }

            TickTrails(only);
            TickPlayback(dt, only);
            TickCompute(dt, only);

            dueEvents = nextEvents;
            nextEvents = events;

            // 7. Auto-release finished effects
            if (only == null)
            {
                for (int i = activeEffects.Count - 1; i >= 0; i--)
                {
                    var effect = effects[activeEffects[i]];
                    if (!effect.Paused && effect.Alive == 0 && effect.Tracks == 0 && !KeepBackendAlive(effect) &&
                        (!effect.Playing || AllEmittersFinished(effect)) &&
                        !HasEvents(effect))
                        Release(effect);
                }
            }

            var handler = ParticleEventRaised;
            if (handler != null)
                foreach (var notification in notifications)
                    handler(notification);
            notifications.Clear();
        }

        private static bool AllEmittersFinished(EffectInstance effect)
        {
            for (int i = 0; i < effect.EmitterCount; i++)
            {
                var e = effect.Emitters[i];
                if (!e.EmissionFinished && !e.Settings.OnlySubEmitter)
                    return false;
            }
            return true;
        }

        private bool HasEvents(EffectInstance effect)
        {
            for (int i = 0; i < dueEvents.Count; i++)
                if (dueEvents[i].Target.Effect == effect)
                    return true;
            return false;
        }

        private void TickEmission(RuntimeEmitter emitter, float dt)
        {
            var settings = emitter.Settings;
            double delay = settings.StartDelay;
            double start = emitter.Time, end = start + dt;
            if (!settings.Loop)
                end = Math.Min(end, delay + settings.Duration);
            emitter.Time = end;
            if (end <= delay)
                return;

            double activeStart = Math.Max(0, start - delay);
            double activeEnd = end - delay;
            double activeDt = activeEnd - activeStart;

            double amount = emitter.Fraction + activeDt * settings.Rate * emitter.Effect.Rate * emitter.AnimationRate;
            long emitCount = (long)Math.Min(int.MaxValue, Math.Floor(amount + 1e-6));
            emitter.Fraction = Math.Max(0, amount - Math.Floor(amount + 1e-6));

            // RateOverDistance emission (moving projectiles, footsteps, trails!)
            if (settings.RateOverDistance > 0 && emitter.FrameMovedDistance > 0f)
            {
                double distAmt = emitter.DistanceFraction + emitter.FrameMovedDistance * settings.RateOverDistance * emitter.Effect.Rate * emitter.AnimationRate;
                long distCount = (long)Math.Min(int.MaxValue, Math.Floor(distAmt + 1e-6));
                emitter.DistanceFraction = Math.Max(0, distAmt - distCount);
                emitCount = Math.Min(int.MaxValue, emitCount + distCount);
            }

            var bursts = settings.Bursts;
            if (bursts != null && bursts.Length > 0)
            {
                for (int b = 0; b < bursts.Length; b++)
                {
                    var burst = bursts[b];
                    int cycles = burst.EffectiveCycles;
                    float interval = burst.RepeatInterval > 0 ? burst.RepeatInterval : settings.Duration;
                    for (int c = 0; c < cycles; c++)
                    {
                        double bt = burst.Time + c * interval;
                        if (bt >= settings.Duration)
                            break;
                        long low = activeStart == 0 ? -1 : (long)Math.Floor((activeStart - bt - 1e-7) / settings.Duration);
                        long high = (long)Math.Floor((activeEnd - bt - 1e-7) / settings.Duration);
                        if (!settings.Loop)
                            high = Math.Min(0, high);
                        long triggers = Math.Max(0, high - low);
                        for (long t = 0; t < triggers; t++)
                        {
                            uint bSeed = math.hash(new uint4(emitter.Effect.Seed, (uint)emitter.Index, (uint)(b * 131 + c), (uint)(low + t + 1)));
                            var rng = new Random(bSeed == 0 ? 1u : bSeed);
                            if (burst.EffectiveProbability < 1f && rng.NextFloat() > burst.EffectiveProbability)
                                continue;
                            int cnt = burst.EffectiveMaxCount > burst.Count
                                ? rng.NextInt(burst.Count, burst.EffectiveMaxCount + 1)
                                : burst.Count;
                            emitCount = Math.Min(int.MaxValue, emitCount + cnt);
                        }
                    }
                }
            }
            if (!settings.Loop && activeEnd + 1e-8 >= settings.Duration)
                emitter.EmissionFinished = true;
            if (emitCount > 0 && !EmitCompute(emitter, (int)emitCount))
                Emit(emitter, (int)emitCount, default, 0, false, default);
        }

        private void Emit(RuntimeEmitter emitter, int count, Vector3 worldPosition, int depth, bool atPosition, in DeferredSpawn inherit)
        {
            var settings = emitter.Settings;
            int used = Math.Min(count, Math.Min(settings.MaxParticles - emitter.Alive, particles.Capacity - particles.TotalAlive));
            droppedParticles += (ulong)(count - used);
            if (used <= 0)
                return;
            var placement = emitter.EmitterMatrix;
            if (atPosition)
                placement.SetColumn(3, new Vector4(worldPosition.x, worldPosition.y, worldPosition.z, 1));
            Matrix4x4 conversion = emitter.InverseSimulation * placement;

            float3 inheritVel = float3.zero;
            if (settings.UseInheritVelocity)
                inheritVel = emitter.InverseSimulation.MultiplyVector(emitter.EmitterVelocity * settings.InheritVelocityMultiplier);

            bool hasInheritColor = atPosition && (inherit.InheritFlags & ParticleSubEmitterInherit.Color) != 0;
            bool hasInheritSize = atPosition && (inherit.InheritFlags & ParticleSubEmitterInherit.Size) != 0;
            bool hasInheritRot = atPosition && (inherit.InheritFlags & ParticleSubEmitterInherit.Rotation) != 0;
            bool hasInheritLife = atPosition && (inherit.InheritFlags & ParticleSubEmitterInherit.Lifetime) != 0;
            bool use3D = particles.Has3DColumns;

            MarkDrawGroupDirty(emitter.DrawGroupId);

            for (int i = 0; i < used; i++)
            {
                uint sequence = emitter.Sequence++;
                uint seed = math.hash(new uint4(emitter.Effect.Seed, (uint)emitter.Index, sequence, 0xcc12afu));
                var random = new Random(seed == 0 ? 1u : seed);
                SampleShape(emitter.Definition, ref random, out var position, out var direction);
                if (settings.RandomizeDirection > 0)
                    direction = math.normalizesafe(math.lerp(direction, random.NextFloat3Direction(), settings.RandomizeDirection), direction);
                float3 velocity = direction * random.NextFloat(settings.Speed.x, settings.Speed.y);
                position = conversion.MultiplyPoint3x4(position);
                velocity = (float3)conversion.MultiplyVector(velocity) + inheritVel;

                float4 colorMul = new float4(1f, 1f, 1f, 1f);
                if (settings.UseRandomStartColor)
                {
                    float t = random.NextFloat();
                    colorMul = math.lerp(ColorVector(settings.StartColor), ColorVector(settings.StartColorMax), t);
                    float4 baseC = ColorVector(settings.StartColor);
                    colorMul = new float4(
                        baseC.x > 1e-5f ? colorMul.x / baseC.x : 1f,
                        baseC.y > 1e-5f ? colorMul.y / baseC.y : 1f,
                        baseC.z > 1e-5f ? colorMul.z / baseC.z : 1f,
                        baseC.w > 1e-5f ? colorMul.w / baseC.w : 1f);
                }
                if (hasInheritColor)
                    colorMul *= ColorVector(inherit.InheritColor);

                float lifetime = hasInheritLife ? math.max(0.0001f, inherit.InheritLifetime) : random.NextFloat(settings.Lifetime.x, settings.Lifetime.y);
                float size = random.NextFloat(settings.Size.x, settings.Size.y);
                if (hasInheritSize) size *= inherit.InheritSize;
                float angle = math.radians(random.NextFloat(settings.Angle.x, settings.Angle.y));
                if (hasInheritRot) angle += inherit.InheritAngle;

                float3 size3D = new float3(size, size, size);
                quaternion rot3D = quaternion.RotateZ(angle);
                if (use3D)
                {
                    if (settings.Use3DStartSize)
                    {
                        size3D = random.NextFloat3(settings.StartSize3DMin, settings.StartSize3DMax);
                        if (hasInheritSize) size3D *= inherit.InheritSize;
                        size = math.cmax(size3D);
                    }
                    if (settings.Use3DStartRotation)
                    {
                        float3 deg = random.NextFloat3(settings.StartRotation3DMin, settings.StartRotation3DMax);
                        rot3D = quaternion.EulerXYZ(math.radians(deg));
                    }
                    else if (settings.AlignToDirection && math.lengthsq(velocity) > 1e-8f)
                    {
                        rot3D = quaternion.LookRotationSafe(math.normalize(velocity), new float3(0, 1, 0));
                    }
                }

                var life = new ParticleLife
                {
                    EmitterSlot = emitter.Slot, Id = ++nextParticleId, Sequence = sequence, Depth = depth,
                    Lifetime = lifetime, Size = size, Angle = angle, Random = random.NextFloat(),
                    ColorRG = SimNoise.PackHalf2(colorMul.x, colorMul.y),
                    ColorBA = SimNoise.PackHalf2(colorMul.z, colorMul.w)
                };

                int slot = particles.Allocate(emitter.DrawGroupId, position, velocity, in life, size3D, rot3D);
                if (slot < 0)
                {
                    droppedParticles += (ulong)(used - i);
                    break;
                }
                OnParticleBirth(emitter, slot);
                emitter.Alive++;
                emitter.Effect.Alive++;
                Notify(emitter, ParticleEventType.Birth, emitter.SimulationMatrix.MultiplyPoint3x4(position), life);
            }
        }

        private static void SampleShape(CompiledEmitter emitter, ref Random rng, out float3 position, out float3 direction)
        {
            var settings = emitter.Settings;
            position = float3.zero;
            direction = new float3(0, 1, 0);
            switch (settings.Shape)
            {
                case EmissionShape.Box:
                    if (settings.ShapeEmitFrom == ParticleShapeEmitFrom.Shell)
                    {
                        float3 p = rng.NextFloat3(-.5f, .5f);
                        int axis = rng.NextInt(0, 3);
                        float sign = rng.NextFloat() < .5f ? -.5f : .5f;
                        p[axis] = sign;
                        position = p * (float3)settings.ShapeSize;
                    }
                    else
                    {
                        position = rng.NextFloat3(-.5f, .5f) * (float3)settings.ShapeSize;
                    }
                    break;

                case EmissionShape.Sphere:
                    direction = rng.NextFloat3Direction();
                    float sr = settings.ShapeEmitFrom == ParticleShapeEmitFrom.Shell ? 1f : math.pow(rng.NextFloat(), 1f / 3f);
                    position = direction * sr * (float3)settings.ShapeSize * .5f;
                    break;

                case EmissionShape.Hemisphere:
                    direction = rng.NextFloat3Direction();
                    direction.y = math.abs(direction.y);
                    float hr = settings.ShapeEmitFrom == ParticleShapeEmitFrom.Shell ? 1f : math.pow(rng.NextFloat(), 1f / 3f);
                    position = direction * hr * (float3)settings.ShapeSize * .5f;
                    break;

                case EmissionShape.Cone:
                {
                    float angle = math.radians(settings.ConeAngle);
                    float cos = rng.NextFloat(math.cos(angle), 1);
                    float sin = math.sqrt(math.max(0f, 1 - cos * cos));
                    float arc = settings.ShapeArc > 0 ? math.radians(settings.ShapeArc) : 2f * math.PI;
                    float phi = rng.NextFloat(0, arc);
                    direction = new float3(math.cos(phi) * sin, cos, math.sin(phi) * sin);
                    if (settings.ShapeRadius > 0 || settings.ShapeLength > 0)
                    {
                        float r = settings.ShapeEmitFrom == ParticleShapeEmitFrom.Shell
                            ? settings.ShapeRadius : math.sqrt(rng.NextFloat()) * settings.ShapeRadius;
                        float h = rng.NextFloat() * settings.ShapeLength;
                        position = new float3(math.cos(phi) * r, 0f, math.sin(phi) * r) + direction * h;
                    }
                    break;
                }

                case EmissionShape.Circle:
                {
                    float arc = settings.ShapeArc > 0 ? math.radians(settings.ShapeArc) : 2f * math.PI;
                    float phi = rng.NextFloat(0, arc);
                    float rad = settings.ShapeRadius > 0 ? settings.ShapeRadius : settings.ShapeSize.x * 0.5f;
                    float r = settings.ShapeEmitFrom == ParticleShapeEmitFrom.Shell ? rad : math.sqrt(rng.NextFloat()) * rad;
                    direction = new float3(math.cos(phi), 0f, math.sin(phi));
                    position = direction * r;
                    break;
                }

                case EmissionShape.Edge:
                    position = new float3((rng.NextFloat() - .5f) * settings.ShapeSize.x, 0f, 0f);
                    direction = new float3(0, 1, 0);
                    break;

                case EmissionShape.Donut:
                {
                    float major = settings.ShapeRadius > 0 ? settings.ShapeRadius : settings.ShapeSize.x * 0.5f;
                    float minor = settings.DonutRadius;
                    float arc = settings.ShapeArc > 0 ? math.radians(settings.ShapeArc) : 2f * math.PI;
                    float u = rng.NextFloat(0, arc);
                    float v = rng.NextFloat(0, 2f * math.PI);
                    float tubeR = settings.ShapeEmitFrom == ParticleShapeEmitFrom.Shell ? minor : math.sqrt(rng.NextFloat()) * minor;
                    float3 radial = new float3(math.cos(u), 0f, math.sin(u));
                    float3 tubeDir = radial * math.cos(v) + new float3(0f, math.sin(v), 0f);
                    position = radial * major + tubeDir * tubeR;
                    direction = math.normalizesafe(tubeDir, new float3(0, 1, 0));
                    break;
                }

                case EmissionShape.MeshSurface:
                {
                    // O(1) Vose Alias Table lookup!
                    var triangles = emitter.Surface;
                    int idx = rng.NextInt(0, triangles.Length);
                    var entry = triangles[idx];
                    var triangle = rng.NextFloat() < entry.Probability ? entry : triangles[entry.Alias];
                    float u = math.sqrt(rng.NextFloat());
                    float v = rng.NextFloat();
                    position = triangle.A * (1 - u) + triangle.B * (u * (1 - v)) + triangle.C * (u * v);
                    direction = triangle.Normal;
                    break;
                }
            }
        }

        private void Notify(RuntimeEmitter emitter, ParticleEventType type, Vector3 position, in ParticleLife life)
        {
            if (ParticleEventRaised != null && notifications.Count < budget.EventsPerTick)
                notifications.Add(new ParticleEvent(emitter.Effect.Handle, emitter.Index, type, position));
            var links = emitter.Settings.SubEmitters;
            if (links == null || links.Length == 0)
                return;
            int depth = life.Depth + 1;
            for (int i = 0; i < links.Length; i++)
            {
                var link = links[i];
                if (link.Event != type)
                    continue;
                if (link.EffectiveProbability < 1f)
                {
                    uint pSeed = math.hash(new uint4((uint)life.Id, (uint)i, (uint)type, emitter.Effect.Seed));
                    var rng = new Random(pSeed == 0 ? 1u : pSeed);
                    if (rng.NextFloat() > link.EffectiveProbability)
                        continue;
                }
                if (depth > budget.SubEmitterDepth || nextEvents.Count >= budget.EventsPerTick)
                {
                    droppedEvents++;
                    continue;
                }
                Color inheritColor = Color.white;
                if ((link.Inherit & ParticleSubEmitterInherit.Color) != 0)
                {
                    var curve = BurstParticleSimulator.Sample(curves.AsArray(), emitter.Definition.CurveOffset, life.Age / life.Lifetime);
                    float4 c = curve.Color * ColorVector(emitter.Settings.StartColor * emitter.Effect.Tint);
                    inheritColor = new Color(c.x, c.y, c.z, c.w);
                }
                nextEvents.Add(new DeferredSpawn
                {
                    Target = emitter.Effect.Emitters[link.EmitterIndex],
                    Count = link.Count,
                    Position = position,
                    Depth = depth,
                    InheritFlags = link.Inherit,
                    InheritColor = inheritColor,
                    InheritSize = life.Size,
                    InheritAngle = life.Angle,
                    InheritLifetime = life.Lifetime
                });
            }
        }

        private void ResolveSceneCollisions()
        {
            if (!rays.IsCreated)
            {
                rays = new NativeList<RaycastCommand>(Allocator.Persistent);
                hits = new NativeList<RaycastHit>(Allocator.Persistent);
            }
            rays.Clear();
            raySlots.Clear();
            for (int pIdx = 0; pIdx < particles.ActivePages.Length; pIdx++)
            {
                int page = particles.ActivePages[pIdx];
                int baseSlot = page * ParticlePagePool.PageSize;
                int count = particles.PageCounts[page];
                for (int local = 0; local < count; local++)
                {
                    int slot = baseSlot + local;
                    var emitter = emitters[particles.Life[slot].EmitterSlot];
                    if (emitter.Settings.Collision != ParticleCollision.Scene)
                        continue;
                    Vector3 start = emitter.SimulationMatrix.MultiplyPoint3x4(particles.Previous[slot]);
                    Vector3 delta = WorldPosition(emitter, slot) - start;
                    float distance = delta.magnitude;
                    if (distance < 1e-6f)
                        continue;
                    var query = new QueryParameters(emitter.Settings.CollisionMask, false, QueryTriggerInteraction.Ignore, false);
                    rays.Add(new RaycastCommand(start, delta / distance, query, distance));
                    raySlots.Add(slot);
                }
            }
            if (rays.Length == 0)
                return;
            hits.ResizeUninitialized(rays.Length);
            RaycastCommand.ScheduleBatch(rays.AsArray(), hits.AsArray(), 32, 1).Complete();
            for (int i = 0; i < hits.Length; i++)
            {
                var hit = hits[i];
                if (hit.collider == null)
                    continue;
                int slot = raySlots[i];
                var life = particles.Life[slot];
                var emitter = emitters[life.EmitterSlot];
                var settings = emitter.Settings;
                Vector3 velocity = emitter.SimulationMatrix.MultiplyVector(particles.Velocities[slot]);
                float normalSpeed = Vector3.Dot(velocity, hit.normal);
                if (normalSpeed < 0)
                    velocity -= hit.normal * normalSpeed * (1 + settings.Bounce);
                velocity *= 1f - Mathf.Clamp01(settings.CollisionDampen);
                particles.Positions[slot] = emitter.InverseSimulation.MultiplyPoint3x4(hit.point + hit.normal * .0001f);
                particles.Velocities[slot] = emitter.InverseSimulation.MultiplyVector(velocity);
                life.Collided = true;
                if (settings.KillOnCollide)
                    life.Age = life.Lifetime;
                else if (settings.CollisionLifetimeLoss > 0)
                    life.Age += life.Lifetime * settings.CollisionLifetimeLoss;
                particles.Life[slot] = life;
                if (life.Age + 1e-6f >= life.Lifetime)
                    particles.MarkSlotExpired(slot);
            }
        }

        private static bool UpdateTransform(RuntimeEmitter emitter, float dt)
        {
            var effect = emitter.Effect;
            if (effect.Follow != null)
                effect.Matrix = effect.Follow.localToWorldMatrix;
            var root = emitter.AnimationAnchor != null ? emitter.AnimationAnchor.localToWorldMatrix : effect.Matrix;
            var parameters = emitter.AnimationParameters;
            if (parameters != null)
            {
                emitter.AnimationRate = Mathf.Clamp(parameters.RateMultiplier, 0, 100);
                emitter.AnimationSize = Mathf.Clamp(parameters.SizeMultiplier, 0, 100);
                emitter.AnimationTint = parameters.Tint;
            }
            var settings = emitter.Settings;
            bool customTransform = settings.Space == ParticleSpace.Custom && effect.CustomSpace != null;
            if (emitter.TransformCached && !customTransform && root == emitter.LastRootMatrix)
            {
                emitter.FrameMovedDistance = 0f;
                emitter.EmitterVelocity = Vector3.zero;
                return false;
            }

            emitter.LastRootMatrix = root;
            emitter.TransformCached = true;
            emitter.EmitterMatrix = root * emitter.Definition.LocalTransform;
            Vector3 currentPos = emitter.EmitterMatrix.GetColumn(3);
            if (emitter.HasPreviousPosition && dt > 1e-6f)
            {
                Vector3 delta = currentPos - emitter.PreviousPosition;
                emitter.FrameMovedDistance = delta.magnitude;
                emitter.EmitterVelocity = delta / dt;
            }
            else
            {
                emitter.FrameMovedDistance = 0f;
                emitter.EmitterVelocity = Vector3.zero;
            }
            if (!emitter.HasPreviousPosition || dt > 0f)
            {
                emitter.PreviousPosition = currentPos;
                emitter.HasPreviousPosition = true;
            }

            if (settings.Space == ParticleSpace.World)
            {
                emitter.SimulationMatrix = Matrix4x4.identity;
                emitter.InverseSimulation = Matrix4x4.identity;
                emitter.SimulationScale = 1f;
                emitter.SimulationRotation = Quaternion.identity;
                emitter.InverseEmitterMatrix = settings.Trail != null && settings.Trail.Mode != ParticleTrailMode.Off && !settings.Trail.WorldSpace
                    ? emitter.EmitterMatrix.inverse
                    : Matrix4x4.identity;
            }
            else
            {
                emitter.SimulationMatrix = settings.Space == ParticleSpace.Local
                    ? emitter.EmitterMatrix
                    : (effect.CustomSpace != null ? effect.CustomSpace.localToWorldMatrix : effect.Matrix);
                emitter.InverseSimulation = emitter.SimulationMatrix.inverse;
                emitter.SimulationScale = MaxAxisScale(emitter.SimulationMatrix);
                emitter.SimulationRotation = emitter.SimulationMatrix.rotation;
                emitter.InverseEmitterMatrix = settings.Space == ParticleSpace.Local
                    ? emitter.InverseSimulation
                    : (settings.Trail != null && settings.Trail.Mode != ParticleTrailMode.Off && !settings.Trail.WorldSpace
                        ? emitter.EmitterMatrix.inverse
                        : Matrix4x4.identity);
            }
            emitter.WorldAxis = emitter.EmitterMatrix.MultiplyVector(settings.Axis).normalized;
            return true;
        }

        private void FreeParticle(RuntimeEmitter emitter, int page, int localIndex)
        {
            particles.FreeAt(page, localIndex, out int movedFrom, out int movedTo);
            if (movedFrom >= 0)
                OnParticleSlotMoved(movedFrom, movedTo);
            emitter.Alive--;
            emitter.Effect.Alive--;
            MarkDrawGroupDirty(emitter.DrawGroupId);
        }

        private void Release(EffectInstance effect)
        {
            ClearOtherPaths(effect);
            ClearTrails(effect);
            for (int pIdx = particles.ActivePages.Length - 1; pIdx >= 0 && effect.Alive > 0; pIdx--)
            {
                int page = particles.ActivePages[pIdx];
                int baseSlot = page * ParticlePagePool.PageSize;
                for (int local = particles.PageCounts[page] - 1; local >= 0 && effect.Alive > 0; local--)
                {
                    int slot = baseSlot + local;
                    var emitter = emitters[particles.Life[slot].EmitterSlot];
                    if (emitter.Effect != effect)
                        continue;
                    OnParticleDeath(emitter, slot);
                    FreeParticle(emitter, page, local);
                }
            }
            for (int i = dueEvents.Count - 1; i >= 0; i--)
                if (dueEvents[i].Target.Effect == effect)
                    dueEvents.RemoveAt(i);
            for (int i = nextEvents.Count - 1; i >= 0; i--)
                if (nextEvents[i].Target.Effect == effect)
                    nextEvents.RemoveAt(i);

            for (int i = 0; i < effect.EmitterCount; i++)
            {
                var emitter = effect.Emitters[i];
                if (ecsWorld.IsCreated)
                    ecsWorld.EntityManager.DestroyEntity(emitter.Entity);
                priorityOrder.Remove(emitter.Slot);
                if ((emitter.Settings.Trail?.Mode ?? ParticleTrailMode.Off) != ParticleTrailMode.Off)
                    trailEmitterCount--;
                if (!emitter.Definition.StaticAppearance && (uint)emitter.DrawGroupId < (uint)drawGroupList.Count)
                    drawGroupList[emitter.DrawGroupId].DynamicEmitters = Math.Max(0, drawGroupList[emitter.DrawGroupId].DynamicEmitters - 1);
                MarkDrawGroupDirty(emitter.DrawGroupId);
                emitters[emitter.Slot] = null;
                availableEmitters.Push(emitter.Slot);
                emitter.Effect = null;
                emitter.Definition = null;
                emitter.AnimationAnchor = null;
                emitter.AnimationParameters = null;
                emitterPool.Push(emitter);
                effect.Emitters[i] = null;
            }
            effects[effect.Handle.Slot] = null;
            activeEffects.Remove(effect.Handle.Slot);
            availableEffects.Push(effect.Handle.Slot);
            effect.Follow = null;
            effect.CustomSpace = null;
            effect.Baked = null;
            effectPool.Push(effect);
        }

        private Vector3 WorldPosition(RuntimeEmitter emitter, int slot) =>
            emitter.SimulationMatrix.MultiplyPoint3x4(particles.Positions[slot]);

        private static float4 ColorVector(Color color) => new float4(color.r, color.g, color.b, color.a);

        internal void Capture(List<RenderInstance> output, List<TrailStrip> strips = null,
            NativeList<TrailVertex> trailVertices = default, bool forRendering = false, bool captureParticles = true)
        {
            var preparation = strips != null && trails != null ? trails.PrepareStrips(trailVertices, curves.AsArray()) : default;
            try
            {
                if (captureParticles)
                    CaptureParticles(output, forRendering);
                else
                    output.Clear();
            }
            finally
            {
                preparation.Complete();
            }
            trails?.Capture(output, strips, trailVertices, preparation.Count, false);
            CapturePlayback(output, false);
        }

        private void CaptureParticles(List<RenderInstance> output, bool forRendering)
        {
            using var marker = CaptureParticlesMarker.Auto();
            output.Clear();
            var samples = curves.AsArray();
            for (int pIdx = 0; pIdx < particles.ActivePages.Length; pIdx++)
            {
                int page = particles.ActivePages[pIdx];
                int baseSlot = page * ParticlePagePool.PageSize;
                int count = particles.PageCounts[page];
                for (int local = 0; local < count; local++)
                {
                    int slot = baseSlot + local;
                    var life = particles.Life[slot];
                    if (life.Age > life.Lifetime + 1e-6f)
                        continue;
                    var emitter = emitters[life.EmitterSlot];
                    var settings = emitter.Settings;
                    float age = life.Age / life.Lifetime;
                    var curve = BurstParticleSimulator.Sample(samples, emitter.Definition.CurveOffset, age);
                    var position = WorldPosition(emitter, slot);
                    float size = life.Size * Mathf.Max(0, curve.Size) * emitter.SimulationScale * emitter.AnimationSize;
                    float4 mul = new float4(math.f16tof32(life.ColorRG & 0xFFFFu), math.f16tof32(life.ColorRG >> 16),
                                            math.f16tof32(life.ColorBA & 0xFFFFu), math.f16tof32(life.ColorBA >> 16));
                    Vector4 color = curve.Color * mul * ColorVector(settings.StartColor * emitter.Effect.Tint * emitter.AnimationTint);
                    float angle = settings.UseAngularVelocity ? life.Angle : life.Angle + curve.Angle;
                    var start = new Vector4(position.x, position.y, position.z, size);
                    var extra = new Vector4(angle, Mathf.Clamp01(age), (int)settings.Geometry, life.Random);
                    if (forRendering && settings.Geometry == ParticleGeometry.Billboard)
                    {
                        output.Add(new RenderInstance(new RenderSample
                        {
                            Id = life.Id, EmitterIndex = emitter.Index, Geometry = settings.Geometry,
                            Start = start, Color = color, Extra = extra
                        }, settings));
                        continue;
                    }
                    var velocity = emitter.SimulationMatrix.MultiplyVector(particles.Velocities[slot]);
                    var rotation = settings.Geometry == ParticleGeometry.Mesh
                        ? (particles.Has3DColumns
                            ? emitter.SimulationRotation * (Quaternion)particles.Rotation3D[slot]
                            : emitter.SimulationRotation * Quaternion.AngleAxis(angle * Mathf.Rad2Deg, Vector3.forward))
                        : Quaternion.identity;
                    var axis = emitter.WorldAxis;
                    var sample = new RenderSample
                    {
                        Id = life.Id, EmitterIndex = emitter.Index, Geometry = settings.Geometry,
                        Start = start,
                        End = new Vector4(velocity.x, velocity.y, velocity.z, emitter.GeometryExtent),
                        Color = color, EndColor = color,
                        TangentA = new Vector4(rotation.x, rotation.y, rotation.z, rotation.w),
                        TangentB = new Vector4(axis.x, axis.y, axis.z, 0),
                        Extra = extra
                    };
                    output.Add(new RenderInstance(sample, settings));
                }
            }
        }

        internal static float MaxAxisScale(Matrix4x4 matrix) =>
            Mathf.Max(((Vector3)matrix.GetColumn(0)).magnitude,
                Mathf.Max(((Vector3)matrix.GetColumn(1)).magnitude, ((Vector3)matrix.GetColumn(2)).magnitude));

        public ParticleStats GetStats()
        {
            ThrowIfDisposed();
            var stats = new ParticleStats
            {
                ActiveEffects = activeEffects.Count, ActiveEmitters = priorityOrder.Count,
                ActiveParticles = particles.TotalAlive, ActivePages = particles.ActivePageCount,
                CompiledEffects = compiled.Count, DroppedParticles = droppedParticles,
                DroppedSeconds = droppedSeconds, DroppedEvents = droppedEvents
            };
            renderer?.Gather(ref stats);
            GatherPathStats(ref stats);
            GatherTrailStats(ref stats);
            return stats;
        }

        private void ThrowIfDisposed()
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(ParticleWorld));
        }

        public void Dispose()
        {
            if (disposed)
                return;
            if (advancing)
                throw new InvalidOperationException("Dispose the particle world outside its simulation callback.");
            while (activeEffects.Count > 0)
                Release(effects[activeEffects[activeEffects.Count - 1]]);
            DisposeRendering();
            DisposeTrails();
            curves.Dispose();
            extendedCurves.Dispose();
            emitterData.Dispose();
            particles.Dispose();
            if (rays.IsCreated)
            {
                rays.Dispose();
                hits.Dispose();
            }
            if (ownsWorld && ecsWorld.IsCreated)
                ecsWorld.Dispose();
            disposed = true;
        }

        partial void PublishRendering();
        partial void DisposeRendering();
        partial void TickTrails(EffectInstance only);
        partial void ClearTrails(EffectInstance effect);
        partial void OnParticleBirth(RuntimeEmitter emitter, int slot);
        partial void OnParticleDeath(RuntimeEmitter emitter, int slot);
        partial void OnParticleSlotMoved(int fromSlot, int toSlot);
        partial void GatherTrailStats(ref ParticleStats stats);
        partial void DisposeTrails();
        partial void TickPlayback(float dt, EffectInstance only);
        partial void ApplyPlaybackStop(EffectInstance effect);
        partial void CapturePlayback(List<RenderInstance> output, bool forRendering);
        partial void TickCompute(float dt, EffectInstance only);
        partial void ClearOtherPaths(EffectInstance effect);
        partial void GatherPathStats(ref ParticleStats stats);
        partial void TryCompute(EffectInstance effect, ref bool started);
        partial void ComputeStatus(EffectInstance effect, ref bool active);
        partial void ComputeEmit(RuntimeEmitter emitter, int count, ref bool emitted);
        partial void OtherPathAlive(EffectInstance effect, ref bool alive);
        private bool TryStartCompute(EffectInstance effect) { bool active = false; TryCompute(effect, ref active); return active; }
        private bool IsComputeActive(EffectInstance effect) { bool active = false; ComputeStatus(effect, ref active); return active; }
        private bool EmitCompute(RuntimeEmitter emitter, int count) { bool emitted = false; ComputeEmit(emitter, count, ref emitted); return emitted; }
        private bool KeepBackendAlive(EffectInstance effect) { bool alive = effect.Baked != null && !effect.Baked.Finished; OtherPathAlive(effect, ref alive); return alive; }
    }
}
