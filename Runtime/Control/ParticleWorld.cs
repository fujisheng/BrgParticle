using System;
using System.Collections.Generic;
using System.Threading;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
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
            public int Alive, Tracks, ActiveIndex;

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
                ActiveIndex = -1;
            }
        }

        private sealed class RuntimeEmitter
        {
            public EffectInstance Effect;
            public CompiledEmitter Definition;
            public Entity Entity;
            public int Slot, Index, Alive, DrawGroupId, ExtendedCurveOffset, PriorityIndex;
            public uint Sequence;
            public int GpuGroup, GpuTrailGroup;
            public uint GpuGeneration;
            public float GpuUntil, GpuDrain, GpuChainReach;
            public Bounds GpuBounds;
            public double Time, Fraction, DistanceFraction;
            public bool EmissionFinished, HasPreviousPosition, TransformCached, SimDirty, PackDirty, CachedPackLinear;
            public bool HasContinuousSubEmitter, HasDeathSubEmitter, Needs3DWrite, HasTrailDrawKey;
            public BrgRegistry.DrawKey TrailDrawKey;
            public float CachedScaleTime;
            public float3 CachedGravity;
            public SimulationEmitter CachedSim;
            public Vector3 PreviousPosition, EmitterVelocity;
            public float FrameMovedDistance;
            public Matrix4x4 LastRootMatrix, EmitterMatrix, InverseEmitterMatrix, SimulationMatrix, InverseSimulation;
            public float SimulationScale, HierarchyScale, LocalScale, GeometryExtent;
            public float3 SimulationScale3, HierarchyScale3, LocalScale3;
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
                PriorityIndex = -1;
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
                SimDirty = true;
                PackDirty = true;
                CachedPackLinear = false;
                HasContinuousSubEmitter = false;
                HasDeathSubEmitter = false;
                var s = definition.Settings;
                if (s.SubEmitters != null)
                {
                    for (int si = 0; si < s.SubEmitters.Length; si++)
                        if (s.SubEmitters[si].Event == ParticleEventType.Death && s.SubEmitters[si].Count > 0)
                        {
                            HasDeathSubEmitter = true;
                            break;
                        }
                }
                Needs3DWrite = s.Geometry == ParticleGeometry.Mesh || s.Use3DStartSize || s.Use3DSizeOverLifetime ||
                               s.Use3DStartRotation || s.Use3DRotationOverLifetime || s.AlignToDirection;
                HasTrailDrawKey = false;
                CachedScaleTime = float.NaN;
                CachedGravity = new float3(float.NaN);
                PreviousPosition = Vector3.zero;
                EmitterVelocity = Vector3.zero;
                FrameMovedDistance = 0f;
                SimulationScale3 = new float3(1f);
                HierarchyScale3 = new float3(1f);
                LocalScale3 = new float3(1f);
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
        private int nonZeroPriorityCount, continuousSubEmitterCount, activeBakedCount;
        private bool disposed, advancing, sortDirty, linearColorSpace;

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
            particles = new ParticlePagePool(budget.Particles, budget.DrawGroups, budget.Emitters);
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
            linearColorSpace = QualitySettings.activeColorSpace == ColorSpace.Linear;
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
                if (def.Settings.Needs3DTransform || def.Settings.Geometry == ParticleGeometry.Mesh || def.Settings.AlignToDirection)
                    particles.Ensure3DColumns();
                ReserveEmitter(instance, definition, def, index);
                var emitter = instance.Emitters[index];
                if (anchors != null)
                {
                    emitter.AnimationAnchor = anchors[index];
                    emitter.AnimationParameters = parameters[index];
                    UpdateTransform(emitter, 0f);
                }
                if (def.Settings.Prewarm && def.Settings.Loop && !def.Settings.OnlySubEmitter && def.Settings.SimulationSpeed > 0f)
                {
                    anyPrewarm = true;
                    prewarmDuration = Mathf.Max(prewarmDuration, def.Settings.Duration / def.Settings.SimulationSpeed);
                }
            }
            if (nonZeroPriorityCount > 0)
                sortDirty = true;

            if (TryStartCompute(instance))
                return instance.Handle;

            if (anyPrewarm)
            {
                // Freeze all other emitters once before prewarm loop so each prewarm tick only touches `instance.Emitters`!
                for (int pIdx = 0; pIdx < priorityOrder.Count; pIdx++)
                {
                    int otherSlot = priorityOrder[pIdx];
                    var other = emitters[otherSlot];
                    if (other.Effect != instance && other.CachedScaleTime != 0f)
                    {
                        other.CachedScaleTime = 0f;
                        var sim = emitterData[otherSlot];
                        sim.ScaleTime = 0f;
                        emitterData[otherSlot] = sim;
                    }
                }
                int ticks = Mathf.CeilToInt(Mathf.Min(prewarmDuration, 30) / FixedDelta);
                advancing = true;
                try
                {
                    for (int i = 0; i < ticks; i++)
                        Simulate(FixedDelta, instance, true);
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
            instance.ActiveIndex = activeEffects.Count;
            activeEffects.Add(slot);
            return instance;
        }

        private void ReserveEmitter(EffectInstance effect, CompiledEffect compiledEffect, CompiledEmitter definition, int index)
        {
            int slot = availableEmitters.Pop();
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
            state.Reset(slot, index, effect, definition, Entity.Null, emitterGenerations[slot], drawGroupId, extOffset);
            effect.Emitters[index] = emitters[slot] = state;
            state.PriorityIndex = priorityOrder.Count;
            priorityOrder.Add(slot);
            if (definition.Settings.Priority != 0)
                nonZeroPriorityCount++;
            var links = definition.Settings.SubEmitters;
            if (links != null && links.Length > 0)
            {
                for (int k = 0; k < links.Length; k++)
                {
                    if (links[k].Event != ParticleEventType.Birth)
                        continue;
                    var tgt = compiledEffect.Emitters[links[k].EmitterIndex].Settings;
                    if (tgt.Rate > 0f || tgt.RateOverDistance > 0f || tgt.UseRateOverTimeCurve)
                    {
                        state.HasContinuousSubEmitter = true;
                        continuousSubEmitterCount++;
                        break;
                    }
                }
            }
            if ((state.Settings.Trail?.Mode ?? ParticleTrailMode.Off) != ParticleTrailMode.Off)
                trailEmitterCount++;
            UpdateTransform(state, 0f);
        }

        private void SortEmitters()
        {
            if (!sortDirty)
                return;
            sortDirty = false;
            if (nonZeroPriorityCount == 0)
                return;
            priorityOrder.Sort(comparePriority);
            for (int i = 0; i < priorityOrder.Count; i++)
                emitters[priorityOrder[i]].PriorityIndex = i;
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
#if UNITY_EDITOR
            linearColorSpace = QualitySettings.activeColorSpace == ColorSpace.Linear;
#endif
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
                    {
                        var e = effect.Emitters[i];
                        e.PackDirty = true;
                        MarkDrawGroupDirty(e.DrawGroupId);
                    }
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
                    e.TransformCached = false;
                    e.PackDirty = true;
                    UpdateTransform(e, 0f);
                    if (e.Settings.Space != ParticleSpace.World)
                        MarkDrawGroupDirty(e.DrawGroupId);
                }
            }
        }

        private unsafe void Simulate(float dt, EffectInstance only, bool prewarmOnly = false)
        {
            using var marker = SimulationMarker.Auto();
            SortEmitters();

            // 1. Reclaim ONLY exact expired slots via 64-bit PageExpiredMask (lzcnt descending order, zero live-slot scan!).
            if (particles.ExpiredFlag[0] != 0)
            {
                bool hasGlobalEventHandler = ParticleEventRaised != null;
                bool anyStillExpired = false;
                for (int pIdx = particles.ActivePages.Length - 1; pIdx >= 0; pIdx--)
                {
                    int page = particles.ActivePages[pIdx];
                    ulong mask = particles.PageExpiredMask[page];
                    if (mask == 0UL)
                        continue;
                    int baseSlot = page * ParticlePagePool.PageSize;
                    ulong remainingMask = 0UL;
                    while (mask != 0UL)
                    {
                        int local = 63 - math.lzcnt(mask);
                        mask &= ~(1UL << local);
                        int slot = baseSlot + local;
                        var life = particles.Life[slot];
                        var emitter = emitters[life.EmitterSlot];
                        if ((only == null || emitter.Effect == only) && !emitter.Effect.Paused)
                        {
                            OnParticleDeath(emitter, slot);
                            if (hasGlobalEventHandler || emitter.HasDeathSubEmitter)
                                Notify(emitter, ParticleEventType.Death, WorldPosition(emitter, slot), life);
                            particles.FreeAt(page, local, out int movedFrom, out int movedTo);
                            if (movedFrom >= 0)
                            {
                                OnParticleSlotMoved(movedFrom, movedTo);
                                if (remainingMask != 0UL)
                                {
                                    int fromLocal = movedFrom - baseSlot;
                                    ulong fromBit = 1UL << fromLocal;
                                    if ((remainingMask & fromBit) != 0UL)
                                    {
                                        remainingMask = (remainingMask & ~fromBit) | (1UL << (movedTo - baseSlot));
                                    }
                                }
                            }
                            emitter.Alive--;
                            emitter.Effect.Alive--;
                            MarkDrawGroupDirty(emitter.DrawGroupId);
                        }
                        else
                        {
                            remainingMask |= 1UL << local;
                        }
                    }
                    if (particles.PageCounts[page] > 0)
                        particles.PageExpiredMask[page] = remainingMask;
                    anyStillExpired |= remainingMask != 0UL;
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

            // 3. Advance trail clocks & deduplicate Follow.localToWorldMatrix ONCE per EffectInstance
            if (only != null)
            {
                if (!only.Paused)
                    only.TrailTime += dt * only.Speed;
                if (only.Follow != null)
                    only.Matrix = only.Follow.localToWorldMatrix;
            }
            else
            {
                for (int i = 0; i < activeEffects.Count; i++)
                {
                    var effect = effects[activeEffects[i]];
                    if (!effect.Paused)
                        effect.TrailTime += dt * effect.Speed;
                    if (effect.Follow != null)
                        effect.Matrix = effect.Follow.localToWorldMatrix;
                }
            }

            // 4. Update emitter transforms & cached Burst SimulationEmitter table, emit new particles
            float3 gravity = Physics.gravity;
            bool hasCollisions = false, hasSceneCollisions = false;
            if (only != null)
            {
                for (int ei = 0; ei < only.EmitterCount; ei++)
                    StepEmitterSetup(only.Emitters[ei], dt, gravity, prewarmOnly, ref hasCollisions, ref hasSceneCollisions);
            }
            else
            {
                for (int pIdx = 0; pIdx < priorityOrder.Count; pIdx++)
                    StepEmitterSetup(emitters[priorityOrder[pIdx]], dt, gravity, prewarmOnly, ref hasCollisions, ref hasSceneCollisions);
            }

            // 5. Parallel per-page Burst SIMD simulation!
            if (particles.ActivePages.Length > 0)
            {
                int workers = math.max(1, JobsUtility.JobWorkerCount);
                int batch = math.clamp(particles.ActivePages.Length / (workers * 2), 1, 16);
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
                    Euler3D = particles.Euler3D,
                    Life = particles.Life,
                    Rotation3D = particles.Rotation3D,
                    BaseRotation3D = particles.BaseRotation3D,
                    PageExpiredMask = particles.PageExpiredMask,
                    ExpiredFlagPtr = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(particles.ExpiredFlag),
                    Has3DColumns = particles.Has3DColumns,
                    DeltaTime = dt
                };
                using (IntegrationMarker.Auto())
                    job.Schedule(particles.ActivePages.Length, batch).Complete();
                if (hasSceneCollisions)
                    ResolveSceneCollisions();
            }

            // 6. Collision notifications & continuous/event sub-emitters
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

            if (continuousSubEmitterCount > 0 && particles.ActivePages.Length > 0)
                TickContinuousBirthSubEmitters(dt, only);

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

        private void StepEmitterSetup(RuntimeEmitter emitter, float dt, float3 gravity, bool prewarmOnly,
            ref bool hasCollisions, ref bool hasSceneCollisions)
        {
            var effect = emitter.Effect;
            var def = emitter.Definition;
            var settings = def.Settings;
            bool activeSim = !effect.Paused && (!prewarmOnly || settings.OnlySubEmitter || (settings.Prewarm && settings.Loop));
            float simSpeed = math.max(0f, settings.SimulationSpeed);
            float scaleTime = activeSim ? effect.Speed * simSpeed : 0f;
            float elapsed = dt * scaleTime;
            bool moved = UpdateTransform(emitter, elapsed, refreshFollow: false);
            if (moved)
            {
                emitter.PackDirty = true;
                if (settings.Space != ParticleSpace.World)
                    MarkDrawGroupDirty(emitter.DrawGroupId);
            }
            if (emitter.AnimationParameters != null)
            {
                emitter.PackDirty = true;
                MarkDrawGroupDirty(emitter.DrawGroupId);
            }

            bool gravityChanged = (settings.GravityModifier != 0f || settings.UseRandomGravityModifier) && !math.all(gravity == emitter.CachedGravity);
            if (moved || emitter.SimDirty || gravityChanged)
            {
                bool worldSpace = settings.Space == ParticleSpace.World;
                float3x3 worldToSim = worldSpace
                    ? float3x3.identity
                    : new float3x3(
                        new float3(emitter.InverseSimulation.m00, emitter.InverseSimulation.m10, emitter.InverseSimulation.m20),
                        new float3(emitter.InverseSimulation.m01, emitter.InverseSimulation.m11, emitter.InverseSimulation.m21),
                        new float3(emitter.InverseSimulation.m02, emitter.InverseSimulation.m12, emitter.InverseSimulation.m22));
                float3 gravityInSim = worldSpace ? gravity : math.mul(worldToSim, gravity);
                float3 effForce = settings.UseRandomGravityModifier
                    ? (float3)settings.Force
                    : (float3)settings.Force + gravityInSim * settings.GravityModifier;

                var simFlags = def.StaticSimFlags;
                if (settings.UseRandomGravityModifier)
                    simFlags |= SimulationFlags.RandomGravity;

                float3x3 velToSim = float3x3.identity;
                float3x3 forceToSim = float3x3.identity;
                bool needEmitterToWorld = (settings.UseVelocityOverLifetimeModule && settings.VelocitySpace != ParticleSpace.World) ||
                    (settings.UseForceOverLifetime && settings.ForceSpace != ParticleSpace.World);
                float3x3 emitterToWorld = float3x3.identity;
                if (needEmitterToWorld)
                {
                    emitterToWorld = new float3x3(
                        math.normalizesafe(new float3(emitter.EmitterMatrix.m00, emitter.EmitterMatrix.m10, emitter.EmitterMatrix.m20), new float3(1, 0, 0)),
                        math.normalizesafe(new float3(emitter.EmitterMatrix.m01, emitter.EmitterMatrix.m11, emitter.EmitterMatrix.m21), new float3(0, 1, 0)),
                        math.normalizesafe(new float3(emitter.EmitterMatrix.m02, emitter.EmitterMatrix.m12, emitter.EmitterMatrix.m22), new float3(0, 0, 1)));
                }

                if (settings.UseVelocityOverLifetimeModule)
                {
                    if (settings.VelocitySpace == ParticleSpace.World)
                    {
                        if (!worldSpace)
                        {
                            velToSim = worldToSim;
                            simFlags |= SimulationFlags.TransformVelocity;
                        }
                    }
                    else
                    {
                        velToSim = worldSpace ? emitterToWorld : math.mul(worldToSim, emitterToWorld);
                        if (worldSpace || settings.Rotation != Vector3.zero)
                            simFlags |= SimulationFlags.TransformVelocity;
                    }
                }

                if (settings.UseForceOverLifetime)
                {
                    if (settings.ForceSpace == ParticleSpace.World)
                    {
                        if (!worldSpace)
                        {
                            forceToSim = worldToSim;
                            simFlags |= SimulationFlags.TransformForce;
                        }
                    }
                    else
                    {
                        forceToSim = worldSpace ? emitterToWorld : math.mul(worldToSim, emitterToWorld);
                        if (worldSpace || settings.Rotation != Vector3.zero)
                            simFlags |= SimulationFlags.TransformForce;
                    }
                }

                float3 orbitalVel = settings.VelocityOrbital;
                if ((simFlags & SimulationFlags.TransformVelocity) != 0 && math.any(orbitalVel != 0))
                    orbitalVel = math.mul(velToSim, orbitalVel);
                float3 orbitalOffset = settings.VelocityOrbitalOffset;
                if (settings.UseVelocityOverLifetimeModule && math.any(orbitalOffset != 0))
                {
                    if ((simFlags & SimulationFlags.TransformVelocity) != 0)
                        orbitalOffset = math.mul(velToSim, orbitalOffset);
                    else if ((simFlags & SimulationFlags.VelocityWorldSpace) != 0)
                        orbitalOffset = math.mul(worldToSim, orbitalOffset);
                }
                float3 origin = worldSpace
                    ? new float3(emitter.EmitterMatrix.m03, emitter.EmitterMatrix.m13, emitter.EmitterMatrix.m23)
                    : (float3)emitter.InverseSimulation.MultiplyPoint3x4(emitter.EmitterMatrix.GetColumn(3));

                float limitDecay = 1f;
                if (settings.UseLimitVelocity)
                {
                    float damp = math.saturate(settings.LimitDampen);
                    limitDecay = damp >= 0.9999f ? 0f : math.pow(math.max(0f, 1f - damp), elapsed * 30f);
                }

                emitter.CachedSim = new SimulationEmitter
                {
                    ScaleTime = scaleTime,
                    Drag = settings.Drag,
                    Noise = settings.Noise,
                    NoiseFrequency = settings.NoiseFrequency > 0 ? settings.NoiseFrequency : 1f,
                    NoiseScrollSpeed = settings.NoiseScrollSpeed,
                    NoiseOctaves = settings.NoiseOctaves,
                    NoiseStrengthAxes = settings.NoiseStrengthAxes,
                    NoiseRotationAmount = settings.NoiseRotationAmount,
                    NoiseSizeAmount = settings.NoiseSizeAmount,
                    NoisePositionAmount = settings.NoisePositionAmount,
                    GravityModifierMin = settings.GravityModifier,
                    GravityModifierMax = settings.GravityModifierMax,
                    Force = effForce,
                    GravityVector = gravityInSim,
                    Collision = settings.Collision,
                    CollisionCenter = settings.CollisionCenter,
                    CollisionSize = settings.CollisionSize,
                    Bounce = settings.Bounce,
                    CollisionDampen = settings.CollisionDampen,
                    CollisionLifetimeLoss = settings.CollisionLifetimeLoss,
                    VelocityOrbital = orbitalVel,
                    VelocityRadial = settings.VelocityRadial,
                    Origin = origin,
                    OrbitalCenter = origin + orbitalOffset,
                    SpeedLimit = settings.SpeedLimit,
                    SpeedLimit3D = settings.SpeedLimit3D,
                    LimitDampen = settings.LimitDampen,
                    LimitDecay = limitDecay,
                    ConstantSpeed = def.ConstantSpeedValue,
                    WorldToSimRotation = worldToSim,
                    VelocityToSimRotation = velToSim,
                    ForceToSimRotation = forceToSim,
                    Curves = def.CurveOffset,
                    ExtendedCurves = emitter.ExtendedCurveOffset,
                    Flags = simFlags
                };
                emitter.SimDirty = false;
                emitter.CachedScaleTime = scaleTime;
                emitter.CachedGravity = gravity;
                emitterData[emitter.Slot] = emitter.CachedSim;
            }
            else if (scaleTime != emitter.CachedScaleTime)
            {
                emitter.CachedScaleTime = scaleTime;
                emitter.CachedSim.ScaleTime = scaleTime;
                if (settings.UseLimitVelocity)
                {
                    float damp = math.saturate(settings.LimitDampen);
                    emitter.CachedSim.LimitDecay = damp >= 0.9999f ? 0f : math.pow(math.max(0f, 1f - damp), elapsed * 30f);
                }
                emitterData[emitter.Slot] = emitter.CachedSim;
            }

            if (elapsed > 0 && effect.Playing && !emitter.EmissionFinished && !settings.OnlySubEmitter)
                TickEmission(emitter, elapsed);
            if (emitter.Alive != 0)
            {
                hasCollisions |= settings.Collision != ParticleCollision.Disabled;
                hasSceneCollisions |= settings.Collision == ParticleCollision.Scene;
            }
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
            float emitterNorm = EmitterNormalizedTime(emitter);
            float rateValue = settings.UseRateOverTimeCurve && emitter.Definition.HasEmitterCurves
                ? math.max(0f, SampleEmitterCurves(emitter.Definition.EmitterCurves, emitterNorm).RateOverTime)
                : settings.Rate;

            double amount = emitter.Fraction + activeDt * rateValue * emitter.Effect.Rate * emitter.AnimationRate;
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

            if (emitCount > 0 && !EmitCompute(emitter, (int)emitCount))
                Emit(emitter, (int)emitCount, default, 0, false, default);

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
                            if (cnt > 0 && !EmitCompute(emitter, cnt))
                                Emit(emitter, cnt, default, 0, false, default, true);
                        }
                    }
                }
            }
            if (!settings.Loop && activeEnd + 1e-8 >= settings.Duration)
                emitter.EmissionFinished = true;
        }

        private void Emit(RuntimeEmitter emitter, int count, Vector3 worldPosition, int depth, bool atPosition, in DeferredSpawn inherit, bool isBurst = false)
        {
            var settings = emitter.Settings;
            int used = Math.Min(count, Math.Min(settings.MaxParticles - emitter.Alive, particles.Capacity - particles.TotalAlive));
            droppedParticles += (ulong)(count - used);
            if (used <= 0)
                return;
            var placement = emitter.EmitterMatrix;
            if (atPosition)
                placement.SetColumn(3, new Vector4(worldPosition.x, worldPosition.y, worldPosition.z, 1));
            Matrix4x4 conversion = settings.Space == ParticleSpace.World
                ? placement
                : emitter.InverseSimulation * placement;

            float3 inheritVel = float3.zero;
            if (settings.UseInheritVelocity && settings.Space != ParticleSpace.Local)
                inheritVel = emitter.InverseSimulation.MultiplyVector(emitter.EmitterVelocity * settings.InheritVelocityMultiplier);

            bool hasInheritColor = atPosition && (inherit.InheritFlags & ParticleSubEmitterInherit.Color) != 0;
            bool hasInheritSize = atPosition && (inherit.InheritFlags & ParticleSubEmitterInherit.Size) != 0;
            bool hasInheritRot = atPosition && (inherit.InheritFlags & ParticleSubEmitterInherit.Rotation) != 0;
            bool hasInheritLife = atPosition && (inherit.InheritFlags & ParticleSubEmitterInherit.Lifetime) != 0;
            bool use3D = particles.Has3DColumns;
            float emitterNorm = EmitterNormalizedTime(emitter);
            EmitterCurveSample emitterCurve = emitter.Definition.HasEmitterCurves
                ? SampleEmitterCurves(emitter.Definition.EmitterCurves, emitterNorm)
                : default;

            // Hoist loop-invariant emission parameters outside the per-particle birth loop.
            float3 birthScale3 = settings.Space == ParticleSpace.World
                ? (settings.ScalingMode == ParticleScalingMode.Hierarchy ? emitter.HierarchyScale3
                    : settings.ScalingMode == ParticleScalingMode.Local ? emitter.LocalScale3 : new float3(1f))
                : new float3(1f);
            float birthScale = settings.Geometry == ParticleGeometry.Mesh
                ? math.cmax(birthScale3)
                : math.sqrt(math.max(0f, birthScale3.x * birthScale3.y));
            bool preferUniformPage = settings.MaxParticles >= 16;
            bool worldMeshRot = use3D && settings.Space == ParticleSpace.World && settings.Geometry == ParticleGeometry.Mesh && !settings.AlignToDirection;
            quaternion worldMeshBaseRot = quaternion.identity;
            if (worldMeshRot)
            {
                Vector3 colZ = placement.GetColumn(2);
                Vector3 colY = placement.GetColumn(1);
                if (colZ.sqrMagnitude > 1e-8f && colY.sqrMagnitude > 1e-8f)
                    worldMeshBaseRot = math.normalize(quaternion.LookRotationSafe(colZ, colY));
            }
            bool useStartGrad = settings.UseStartColorGradient && emitter.Definition.HasStartColorTable;
            bool useRandColor = !useStartGrad && settings.UseRandomStartColor;
            float4 startColMin = useRandColor ? ColorVector(settings.StartColor) : default;
            float4 startColMax = useRandColor ? ColorVector(settings.StartColorMax) : default;
            float4 inheritColVec = hasInheritColor ? ColorVector(inherit.InheritColor) : new float4(1f, 1f, 1f, 1f);
            bool hasAnyFlip = settings.FlipRotation > 0f || settings.FlipAxes != Vector3.zero;
            bool hasBirthNotify = ParticleEventRaised != null || (settings.SubEmitters != null && settings.SubEmitters.Length > 0);

            MarkDrawGroupDirty(emitter.DrawGroupId);

            for (int i = 0; i < used; i++)
            {
                uint sequence = emitter.Sequence++;
                uint seed = math.hash(new uint4(emitter.Effect.Seed, (uint)emitter.Index, sequence, 0xcc12afu));
                var random = new Random(seed == 0 ? 1u : seed);
                SampleShape(emitter.Definition, ref random, i, used, isBurst, emitterNorm, out var position, out var direction);
                if (settings.ShapeRandomPosition > 0f)
                    position += random.NextFloat3Direction() * random.NextFloat(0f, settings.ShapeRandomPosition);
                if (settings.RandomizeDirection > 0 && settings.Shape == EmissionShape.Cone)
                {
                    // Unity Cone ShapeModule randomizes direction within ConeAngle rather than over the full sphere.
                    float coneRad = math.min(math.radians(settings.ConeAngle), 1.56f);
                    float sinSign = settings.ShapeZForward ? -1f : 1f;
                    float phi2 = random.NextFloat(0f, 2f * math.PI);
                    float slope2 = math.sqrt(random.NextFloat()) * math.tan(coneRad);
                    float3 coneRandDir = math.normalizesafe(new float3(math.cos(phi2) * slope2, 1f, sinSign * math.sin(phi2) * slope2), new float3(0f, 1f, 0f));
                    direction = math.normalizesafe(math.lerp(direction, coneRandDir, settings.RandomizeDirection), direction);
                }
                if (emitter.Definition.HasShapeTransform)
                {
                    position = emitter.Definition.ShapeTransform.MultiplyPoint3x4(position);
                    direction = math.normalizesafe(emitter.Definition.ShapeTransform.MultiplyVector(direction), direction);
                }
                if (settings.ShapeSphericalDirection > 0f)
                {
                    float3 radial = position - (float3)settings.ShapeOffset;
                    if (math.lengthsq(radial) > 1e-8f)
                        direction = math.normalizesafe(math.lerp(direction, math.normalize(radial), settings.ShapeSphericalDirection), direction);
                }
                if (settings.RandomizeDirection > 0 && settings.Shape != EmissionShape.Cone)
                    direction = math.normalizesafe(math.lerp(direction, random.NextFloat3Direction(), settings.RandomizeDirection), direction);
                float baseSpeed = settings.UseStartSpeedCurve && emitter.Definition.HasEmitterCurves
                    ? emitterCurve.StartSpeed
                    : random.NextFloat(settings.Speed.x, settings.Speed.y);
                float3 velocity = direction * baseSpeed;
                position = conversion.MultiplyPoint3x4(position);
                if (settings.ScalingMode == ParticleScalingMode.Shape)
                {
                    float3 rotatedDir = math.normalizesafe((float3)(conversion.rotation * (Vector3)direction), direction);
                    velocity = rotatedDir * baseSpeed + inheritVel;
                }
                else
                {
                    velocity = (float3)conversion.MultiplyVector(velocity) + inheritVel;
                }

                uint colorRG = 0x3C003C00u;
                uint colorBA = 0x3C003C00u;
                if (useStartGrad || useRandColor || hasInheritColor)
                {
                    float4 colorMul = new float4(1f, 1f, 1f, 1f);
                    if (useStartGrad)
                    {
                        float gt = settings.StartColorRandomFromGradient ? random.NextFloat() : emitterNorm;
                        colorMul = SampleStartColorTable(emitter.Definition.StartColorTable, gt);
                    }
                    else if (useRandColor)
                    {
                        colorMul = math.lerp(startColMin, startColMax, random.NextFloat());
                    }
                    if (hasInheritColor)
                        colorMul *= inheritColVec;
                    colorRG = SimNoise.PackHalf2(colorMul.x, colorMul.y);
                    colorBA = SimNoise.PackHalf2(colorMul.z, colorMul.w);
                }

                byte flipFlags = 0;
                if (hasAnyFlip)
                {
                    if (settings.FlipRotation > 0f && random.NextFloat() < settings.FlipRotation)
                        flipFlags |= 1;
                    if (settings.FlipAxes.x > 0f && random.NextFloat() < settings.FlipAxes.x)
                        flipFlags |= 2;
                    if (settings.FlipAxes.y > 0f && random.NextFloat() < settings.FlipAxes.y)
                        flipFlags |= 4;
                    if (settings.FlipAxes.z > 0f && random.NextFloat() < settings.FlipAxes.z)
                        flipFlags |= 8;
                }

                float lifetime = hasInheritLife
                    ? math.max(0.0001f, inherit.InheritLifetime)
                    : (settings.UseStartLifetimeCurve && emitter.Definition.HasEmitterCurves
                        ? math.max(0.0001f, emitterCurve.StartLifetime)
                        : random.NextFloat(settings.Lifetime.x, settings.Lifetime.y));
                float baseSize = settings.UseStartSizeCurve && emitter.Definition.HasEmitterCurves
                    ? math.max(0.0001f, emitterCurve.StartSize)
                    : random.NextFloat(settings.Size.x, settings.Size.y);
                float size = baseSize * birthScale;
                if (hasInheritSize) size *= inherit.InheritSize;
                float angle = math.radians(random.NextFloat(settings.Angle.x, settings.Angle.y));
                if (hasInheritRot) angle += inherit.InheritAngle;

                float3 size3D = new float3(size, size, size);
                float3 euler3D = new float3(0f, 0f, angle);
                quaternion baseRot3D = worldMeshBaseRot;
                quaternion rot3D = quaternion.identity;
                if (use3D && emitter.Needs3DWrite)
                {
                    if (settings.Use3DStartSize)
                    {
                        size3D = random.NextFloat3(settings.StartSize3DMin, settings.StartSize3DMax) * birthScale3;
                        if (hasInheritSize) size3D *= inherit.InheritSize;
                        size = math.cmax(size3D);
                    }
                    else if (settings.Geometry == ParticleGeometry.Mesh || settings.Use3DSizeOverLifetime)
                    {
                        size3D = new float3(baseSize) * birthScale3;
                        if (hasInheritSize) size3D *= inherit.InheritSize;
                    }
                    if (settings.Use3DStartRotation)
                    {
                        float3 deg = random.NextFloat3(settings.StartRotation3DMin, settings.StartRotation3DMax);
                        euler3D = math.radians(deg);
                    }
                    if (settings.AlignToDirection && math.lengthsq(velocity) > 1e-8f)
                        baseRot3D = quaternion.LookRotationSafe(math.normalize(velocity), new float3(0, 1, 0));
                    rot3D = math.normalize(math.mul(baseRot3D, quaternion.EulerZXY(euler3D)));
                }

                var life = new ParticleLife
                {
                    EmitterSlot = emitter.Slot, Id = ++nextParticleId, Sequence = sequence, Depth = depth,
                    Lifetime = lifetime, Size = size, Angle = angle, Random = random.NextFloat(),
                    FlipFlags = flipFlags, ColorRG = colorRG, ColorBA = colorBA
                };

                int slot = particles.Allocate(emitter.DrawGroupId, position, velocity, in life, size3D, rot3D, euler3D, baseRot3D, preferUniformPage);
                if (slot < 0)
                {
                    droppedParticles += (ulong)(used - i);
                    break;
                }
                OnParticleBirth(emitter, slot);
                emitter.Alive++;
                emitter.Effect.Alive++;
                if (hasBirthNotify)
                    Notify(emitter, ParticleEventType.Birth, emitter.SimulationMatrix.MultiplyPoint3x4(position), life);
            }
        }

        private static float EmitterNormalizedTime(RuntimeEmitter emitter)
        {
            var settings = emitter.Settings;
            double activeAge = Math.Max(0.0, emitter.Time - settings.StartDelay);
            if (settings.Duration <= 1e-4f)
                return 0f;
            float norm = (float)(activeAge / settings.Duration);
            return settings.Loop ? math.frac(norm) : math.saturate(norm);
        }

        private static float4 SampleStartColorTable(float4[] table, float t)
        {
            int n = table.Length;
            float sample = math.saturate(t) * (n - 1);
            int idx = (int)sample;
            return math.lerp(table[idx], table[math.min(idx + 1, n - 1)], sample - idx);
        }

        private static EmitterCurveSample SampleEmitterCurves(EmitterCurveSample[] table, float t)
        {
            int n = table.Length;
            float sample = math.saturate(t) * (n - 1);
            int idx = (int)sample;
            int next = math.min(idx + 1, n - 1);
            float w = sample - idx;
            return new EmitterCurveSample
            {
                RateOverTime = math.lerp(table[idx].RateOverTime, table[next].RateOverTime, w),
                StartSize = math.lerp(table[idx].StartSize, table[next].StartSize, w),
                StartSpeed = math.lerp(table[idx].StartSpeed, table[next].StartSpeed, w),
                StartLifetime = math.lerp(table[idx].StartLifetime, table[next].StartLifetime, w)
            };
        }

        private static float SampleShapeArcPhi(ParticleEmitterSettings settings, ref Random rng, int index, int batchCount, bool isBurst, float emitterNorm)
        {
            float arc = settings.ShapeArc > 0f ? math.radians(settings.ShapeArc) : 2f * math.PI;
            float phi;
            switch (settings.ShapeArcMode)
            {
                case ShapeArcMode.BurstSpread:
                    if (isBurst && batchCount > 1)
                        phi = arc >= 2f * math.PI - 1e-4f ? arc * (index / (float)batchCount) : arc * (index / (float)(batchCount - 1));
                    else if (isBurst)
                        phi = 0f;
                    else
                        phi = rng.NextFloat(0f, arc);
                    break;
                case ShapeArcMode.Loop:
                    phi = math.frac(emitterNorm) * arc;
                    break;
                case ShapeArcMode.PingPong:
                {
                    float u = math.frac(emitterNorm * 2f);
                    float pp = math.frac(emitterNorm) < 0.5f ? u : 1f - u;
                    phi = pp * arc;
                    break;
                }
                default:
                    phi = rng.NextFloat(0f, arc);
                    break;
            }
            if (settings.ShapeArcSpread > 0f)
            {
                float step = settings.ShapeArcSpread * arc;
                if (step > 1e-4f)
                    phi = math.floor(phi / step) * step;
            }
            return phi;
        }

        private static void SampleShape(CompiledEmitter emitter, ref Random rng, int particleIndex, int batchCount,
            bool isBurst, float emitterNorm, out float3 position, out float3 direction)
        {
            var settings = emitter.Settings;
            position = float3.zero;
            direction = new float3(0, 1, 0);
            float sinSign = settings.ShapeZForward ? -1f : 1f;
            float thickness = settings.ShapeEmitFrom == ParticleShapeEmitFrom.Shell ? 0f : math.saturate(settings.ShapeRadiusThickness);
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
                    direction = new float3(0, 0, 1);
                    break;

                case EmissionShape.BoxEdge:
                {
                    int axis = rng.NextInt(0, 3);
                    float3 p = new float3(rng.NextFloat() < .5f ? -.5f : .5f, rng.NextFloat() < .5f ? -.5f : .5f, rng.NextFloat() < .5f ? -.5f : .5f);
                    p[axis] = rng.NextFloat(-.5f, .5f);
                    position = p * (float3)settings.ShapeSize;
                    direction = new float3(0, 0, 1);
                    break;
                }

                case EmissionShape.Rectangle:
                    position = new float3((rng.NextFloat() - .5f) * settings.ShapeSize.x, (rng.NextFloat() - .5f) * settings.ShapeSize.y, 0f);
                    direction = new float3(0, 0, 1);
                    break;

                case EmissionShape.Sphere:
                {
                    direction = rng.NextFloat3Direction();
                    float inner = 1f - thickness;
                    float sr = thickness <= 0f ? 1f : math.pow(math.lerp(inner * inner * inner, 1f, rng.NextFloat()), 1f / 3f);
                    position = direction * sr * (float3)settings.ShapeSize * .5f;
                    break;
                }

                case EmissionShape.Hemisphere:
                {
                    direction = rng.NextFloat3Direction();
                    direction.y = math.abs(direction.y);
                    float inner = 1f - thickness;
                    float hr = thickness <= 0f ? 1f : math.pow(math.lerp(inner * inner * inner, 1f, rng.NextFloat()), 1f / 3f);
                    position = direction * hr * (float3)settings.ShapeSize * .5f;
                    break;
                }

                case EmissionShape.Cone:
                {
                    float angle = math.min(math.radians(settings.ConeAngle), 1.56f);
                    float phi = SampleShapeArcPhi(settings, ref rng, particleIndex, batchCount, isBurst, emitterNorm);
                    float inner = 1f - thickness;
                    float radialU = thickness <= 0f ? 1f : math.sqrt(math.lerp(inner * inner, 1f, rng.NextFloat()));
                    float slope = radialU * math.tan(angle);
                    float sPhi = sinSign * math.sin(phi);
                    float cPhi = math.cos(phi);
                    direction = math.normalizesafe(new float3(cPhi * slope, 1f, sPhi * slope), new float3(0, 1, 0));
                    if (settings.ShapeRadius > 0 || settings.ShapeLength > 0)
                    {
                        float r = radialU * settings.ShapeRadius;
                        float h = rng.NextFloat() * settings.ShapeLength;
                        position = new float3(cPhi * r, 0f, sPhi * r) + direction * h;
                    }
                    break;
                }

                case EmissionShape.Circle:
                {
                    float phi = SampleShapeArcPhi(settings, ref rng, particleIndex, batchCount, isBurst, emitterNorm);
                    float rad = settings.ShapeRadius > 0 ? settings.ShapeRadius : settings.ShapeSize.x * 0.5f;
                    float inner = 1f - thickness;
                    float r = (thickness <= 0f ? 1f : math.sqrt(math.lerp(inner * inner, 1f, rng.NextFloat()))) * rad;
                    direction = new float3(math.cos(phi), 0f, sinSign * math.sin(phi));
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
                    float u = SampleShapeArcPhi(settings, ref rng, particleIndex, batchCount, isBurst, emitterNorm);
                    float v = rng.NextFloat(0, 2f * math.PI);
                    float inner = 1f - thickness;
                    float tubeR = (thickness <= 0f ? 1f : math.sqrt(math.lerp(inner * inner, 1f, rng.NextFloat()))) * minor;
                    float3 radial = new float3(math.cos(u), 0f, sinSign * math.sin(u));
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
                if (link.Event != type || link.Count <= 0)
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
                    var curve = BurstParticleSimulator.Sample(curves.AsArray(), emitter.Definition.CurveOffset, life.Age / math.max(1e-4f, life.Lifetime));
                    float4 lifeMul = new float4(math.f16tof32(life.ColorRG & 0xFFFFu), math.f16tof32(life.ColorRG >> 16),
                                                math.f16tof32(life.ColorBA & 0xFFFFu), math.f16tof32(life.ColorBA >> 16));
                    float4 baseStart = (emitter.Settings.UseRandomStartColor || emitter.Settings.UseStartColorGradient)
                        ? new float4(1f, 1f, 1f, 1f)
                        : ColorVector(emitter.Settings.StartColor);
                    float4 c = curve.Color * lifeMul * baseStart * ColorVector(emitter.Effect.Tint * emitter.AnimationTint);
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

        private void TickContinuousBirthSubEmitters(float dt, EffectInstance only)
        {
            if (dt <= 0f)
                return;
            bool anyContinuous = false;
            for (int pIdx = 0; pIdx < priorityOrder.Count; pIdx++)
            {
                var em = emitters[priorityOrder[pIdx]];
                if (em.Alive <= 0 || em.Effect.Paused || (only != null && em.Effect != only))
                    continue;
                var links = em.Settings.SubEmitters;
                if (links == null || links.Length == 0)
                    continue;
                for (int k = 0; k < links.Length; k++)
                {
                    if (links[k].Event != ParticleEventType.Birth)
                        continue;
                    var tgt = em.Effect.Emitters[links[k].EmitterIndex].Settings;
                    if (tgt.Rate > 0f || tgt.RateOverDistance > 0f || tgt.UseRateOverTimeCurve)
                    {
                        anyContinuous = true;
                        break;
                    }
                }
                if (anyContinuous)
                    break;
            }
            if (!anyContinuous)
                return;

            var curveSamples = curves.AsArray();
            for (int pIdx = particles.ActivePages.Length - 1; pIdx >= 0; pIdx--)
            {
                int page = particles.ActivePages[pIdx];
                int baseSlot = page * ParticlePagePool.PageSize;
                int count = particles.PageCounts[page];
                for (int local = 0; local < count; local++)
                {
                    int slot = baseSlot + local;
                    var life = particles.Life[slot];
                    var emitter = emitters[life.EmitterSlot];
                    var effect = emitter.Effect;
                    if (effect.Paused || (only != null && effect != only))
                        continue;
                    var links = emitter.Settings.SubEmitters;
                    if (links == null || links.Length == 0)
                        continue;
                    int depth = life.Depth + 1;
                    if (depth > budget.SubEmitterDepth)
                        continue;

                    Vector3 worldPos = WorldPosition(emitter, slot);
                    Vector3 prevWorldPos = emitter.SimulationMatrix.MultiplyPoint3x4(particles.Previous[slot]);
                    float moved = Vector3.Distance(worldPos, prevWorldPos);

                    for (int li = 0; li < links.Length; li++)
                    {
                        var link = links[li];
                        if (link.Event != ParticleEventType.Birth)
                            continue;
                        var target = effect.Emitters[link.EmitterIndex];
                        var ts = target.Settings;
                        if (ts.Rate <= 0f && ts.RateOverDistance <= 0f && !ts.UseRateOverTimeCurve)
                            continue;

                        float subSpeed = math.max(0f, ts.SimulationSpeed) * effect.Speed;
                        float subAge = life.Age * subSpeed;
                        if (subAge < ts.StartDelay)
                            continue;
                        float activeAge = subAge - ts.StartDelay;
                        if (!ts.Loop && activeAge > ts.Duration)
                            continue;

                        if (link.EffectiveProbability < 1f)
                        {
                            uint probSeed = math.hash(new uint4((uint)life.Id, (uint)li, 0x7A31u, effect.Seed));
                            if (new Random(probSeed == 0 ? 1u : probSeed).NextFloat() > link.EffectiveProbability)
                                continue;
                        }

                        float rate = ts.Rate;
                        if (ts.UseRateOverTimeCurve && target.Definition.HasEmitterCurves && ts.Duration > 1e-4f)
                        {
                            float norm = ts.Loop ? math.frac(activeAge / ts.Duration) : math.saturate(activeAge / ts.Duration);
                            rate = math.max(0f, SampleEmitterCurves(target.Definition.EmitterCurves, norm).RateOverTime);
                        }
                        float expected = (rate * dt * subSpeed + ts.RateOverDistance * moved) * effect.Rate * target.AnimationRate;
                        if (expected <= 1e-6f)
                            continue;

                        int emitCnt = (int)math.floor(expected);
                        float frac = expected - emitCnt;
                        if (frac > 1e-6f)
                        {
                            uint tickHash = math.hash(new uint4((uint)life.Id, (uint)li, (uint)(life.Age * 1000f) ^ (uint)target.Sequence, effect.Seed));
                            if (new Random(tickHash == 0 ? 1u : tickHash).NextFloat() < frac)
                                emitCnt++;
                        }
                        if (emitCnt <= 0)
                            continue;

                        Color inheritColor = Color.white;
                        if ((link.Inherit & ParticleSubEmitterInherit.Color) != 0)
                        {
                            var curve = BurstParticleSimulator.Sample(curveSamples, emitter.Definition.CurveOffset, life.Age / math.max(1e-4f, life.Lifetime));
                            float4 lifeMul = new float4(math.f16tof32(life.ColorRG & 0xFFFFu), math.f16tof32(life.ColorRG >> 16),
                                                        math.f16tof32(life.ColorBA & 0xFFFFu), math.f16tof32(life.ColorBA >> 16));
                            float4 baseStart = (emitter.Settings.UseRandomStartColor || emitter.Settings.UseStartColorGradient)
                                ? new float4(1f, 1f, 1f, 1f)
                                : ColorVector(emitter.Settings.StartColor);
                            float4 c = curve.Color * lifeMul * baseStart * ColorVector(effect.Tint * emitter.AnimationTint);
                            inheritColor = new Color(c.x, c.y, c.z, c.w);
                        }

                        var req = new DeferredSpawn
                        {
                            Target = target,
                            Count = emitCnt,
                            Position = worldPos,
                            Depth = depth,
                            InheritFlags = link.Inherit,
                            InheritColor = inheritColor,
                            InheritSize = life.Size,
                            InheritAngle = life.Angle,
                            InheritLifetime = life.Lifetime
                        };
                        UpdateTransform(target, 0f);
                        Emit(target, emitCnt, worldPos, depth, true, in req);
                    }
                }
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

        private static Matrix4x4 FastInverseAffine(in Matrix4x4 m)
        {
            float c00 = m.m11 * m.m22 - m.m12 * m.m21;
            float c01 = m.m12 * m.m20 - m.m10 * m.m22;
            float c02 = m.m10 * m.m21 - m.m11 * m.m20;
            float det = m.m00 * c00 + m.m01 * c01 + m.m02 * c02;
            if (math.abs(det) < 1e-12f)
                return m.inverse;
            float invDet = 1f / det;

            Matrix4x4 inv;
            inv.m00 = c00 * invDet;
            inv.m01 = (m.m02 * m.m21 - m.m01 * m.m22) * invDet;
            inv.m02 = (m.m01 * m.m12 - m.m02 * m.m11) * invDet;
            inv.m10 = c01 * invDet;
            inv.m11 = (m.m00 * m.m22 - m.m02 * m.m20) * invDet;
            inv.m12 = (m.m02 * m.m10 - m.m00 * m.m12) * invDet;
            inv.m20 = c02 * invDet;
            inv.m21 = (m.m01 * m.m20 - m.m00 * m.m21) * invDet;
            inv.m22 = (m.m00 * m.m11 - m.m01 * m.m10) * invDet;

            float tx = m.m03, ty = m.m13, tz = m.m23;
            inv.m03 = -(inv.m00 * tx + inv.m01 * ty + inv.m02 * tz);
            inv.m13 = -(inv.m10 * tx + inv.m11 * ty + inv.m12 * tz);
            inv.m23 = -(inv.m20 * tx + inv.m21 * ty + inv.m22 * tz);
            inv.m30 = 0f; inv.m31 = 0f; inv.m32 = 0f; inv.m33 = 1f;
            return inv;
        }

        private static bool UpdateTransform(RuntimeEmitter emitter, float dt, bool refreshFollow = true)
        {
            var effect = emitter.Effect;
            if (refreshFollow && effect.Follow != null)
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
            emitter.TransformCached = !emitter.HasPreviousPosition || dt > 1e-6f;
            emitter.EmitterMatrix = root * emitter.Definition.LocalTransform;
            Vector3 currentPos = new Vector3(emitter.EmitterMatrix.m03, emitter.EmitterMatrix.m13, emitter.EmitterMatrix.m23);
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
            if (!emitter.HasPreviousPosition || dt > 1e-6f)
            {
                emitter.PreviousPosition = currentPos;
                emitter.HasPreviousPosition = true;
            }

            emitter.HierarchyScale3 = AxisScales(emitter.EmitterMatrix);
            emitter.HierarchyScale = math.cmax(emitter.HierarchyScale3);
            if (settings.ScalingMode == ParticleScalingMode.Local)
            {
                Transform localTransform = emitter.AnimationAnchor != null ? emitter.AnimationAnchor : effect.Follow;
                emitter.LocalScale3 = localTransform != null ? math.abs((float3)localTransform.localScale) : new float3(1f);
                emitter.LocalScale = math.cmax(emitter.LocalScale3);
            }
            else
            {
                emitter.LocalScale3 = new float3(1f);
                emitter.LocalScale = 1f;
            }

            bool needLocalTrailInverse = settings.Trail != null && settings.Trail.Mode != ParticleTrailMode.Off && !settings.Trail.WorldSpace;
            if (settings.Space == ParticleSpace.World)
            {
                emitter.SimulationMatrix = Matrix4x4.identity;
                emitter.InverseSimulation = Matrix4x4.identity;
                emitter.SimulationScale3 = new float3(1f);
                emitter.SimulationScale = 1f;
                emitter.SimulationRotation = Quaternion.identity;
                emitter.InverseEmitterMatrix = needLocalTrailInverse ? FastInverseAffine(in emitter.EmitterMatrix) : Matrix4x4.identity;
            }
            else
            {
                if (settings.Space == ParticleSpace.Local)
                {
                    if (settings.ScalingMode == ParticleScalingMode.Shape)
                        emitter.SimulationMatrix = Matrix4x4.TRS(currentPos, emitter.EmitterMatrix.rotation, Vector3.one);
                    else if (settings.ScalingMode == ParticleScalingMode.Local)
                        emitter.SimulationMatrix = Matrix4x4.TRS(currentPos, emitter.EmitterMatrix.rotation, (Vector3)emitter.LocalScale3);
                    else
                        emitter.SimulationMatrix = emitter.EmitterMatrix;
                }
                else
                {
                    emitter.SimulationMatrix = effect.CustomSpace != null ? effect.CustomSpace.localToWorldMatrix : effect.Matrix;
                }
                emitter.InverseSimulation = FastInverseAffine(in emitter.SimulationMatrix);
                emitter.SimulationScale3 = settings.ScalingMode == ParticleScalingMode.Shape
                    ? new float3(1f)
                    : (settings.ScalingMode == ParticleScalingMode.Local
                        ? emitter.LocalScale3
                        : (settings.Space == ParticleSpace.Local ? emitter.HierarchyScale3 : AxisScales(emitter.SimulationMatrix)));
                emitter.SimulationScale = settings.Geometry == ParticleGeometry.Mesh
                    ? math.cmax(emitter.SimulationScale3)
                    : math.sqrt(math.max(0f, emitter.SimulationScale3.x * emitter.SimulationScale3.y));
                emitter.SimulationRotation = emitter.SimulationMatrix.rotation;
                emitter.InverseEmitterMatrix = settings.Space == ParticleSpace.Local
                    ? emitter.InverseSimulation
                    : (needLocalTrailInverse ? FastInverseAffine(in emitter.EmitterMatrix) : Matrix4x4.identity);
            }
            emitter.WorldAxis = emitter.GeometryExtent >= 0f && settings.Geometry == ParticleGeometry.AxialBillboard
                ? emitter.EmitterMatrix.MultiplyVector(settings.Axis).normalized
                : settings.Axis;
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
            if (effect.Alive > 0)
            {
                // Scan ONLY pages belonging to this effect's draw groups instead of all active pages in the world!
                for (int ei = 0; ei < effect.EmitterCount && effect.Alive > 0; ei++)
                {
                    var em = effect.Emitters[ei];
                    if (em.Alive <= 0)
                        continue;
                    var pages = particles.GetGroupPages(em.DrawGroupId);
                    if (pages == null)
                        continue;
                    for (int pIdx = pages.Count - 1; pIdx >= 0 && em.Alive > 0; pIdx--)
                    {
                        int page = pages[pIdx];
                        int uniform = particles.PageUniformEmitter[page];
                        if (uniform >= 0 && uniform != em.Slot)
                            continue;
                        int baseSlot = page * ParticlePagePool.PageSize;
                        for (int local = particles.PageCounts[page] - 1; local >= 0 && em.Alive > 0; local--)
                        {
                            int slot = baseSlot + local;
                            var owner = emitters[particles.Life[slot].EmitterSlot];
                            if (owner.Effect != effect)
                                continue;
                            OnParticleDeath(owner, slot);
                            FreeParticle(owner, page, local);
                        }
                    }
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
                // O(1) swap-back removal from priorityOrder (eliminates O(E) linear scan + shift per emitter!).
                int pIdx = emitter.PriorityIndex;
                if ((uint)pIdx < (uint)priorityOrder.Count && priorityOrder[pIdx] == emitter.Slot)
                {
                    int lastIdx = priorityOrder.Count - 1;
                    if (pIdx != lastIdx)
                    {
                        int swappedSlot = priorityOrder[lastIdx];
                        priorityOrder[pIdx] = swappedSlot;
                        emitters[swappedSlot].PriorityIndex = pIdx;
                        if (nonZeroPriorityCount > 0)
                            sortDirty = true;
                    }
                    priorityOrder.RemoveAt(lastIdx);
                }
                if (emitter.Settings.Priority != 0)
                    nonZeroPriorityCount = Math.Max(0, nonZeroPriorityCount - 1);
                if (emitter.HasContinuousSubEmitter)
                    continuousSubEmitterCount = Math.Max(0, continuousSubEmitterCount - 1);
                if ((emitter.Settings.Trail?.Mode ?? ParticleTrailMode.Off) != ParticleTrailMode.Off)
                    trailEmitterCount--;
                if (!emitter.Definition.StaticAppearance && (uint)emitter.DrawGroupId < (uint)drawGroupList.Count)
                    drawGroupList[emitter.DrawGroupId].DynamicEmitters = Math.Max(0, drawGroupList[emitter.DrawGroupId].DynamicEmitters - 1);
                MarkDrawGroupDirty(emitter.DrawGroupId);
                particles.OnEmitterReleased(emitter.Slot);
                emitters[emitter.Slot] = null;
                availableEmitters.Push(emitter.Slot);
                emitter.Effect = null;
                emitter.Definition = null;
                emitter.AnimationAnchor = null;
                emitter.AnimationParameters = null;
                emitterPool.Push(emitter);
                effect.Emitters[i] = null;
            }
            if (effect.Baked != null)
                activeBakedCount = Math.Max(0, activeBakedCount - 1);
            effects[effect.Handle.Slot] = null;
            // O(1) swap-back removal from activeEffects!
            int aIdx = effect.ActiveIndex;
            if ((uint)aIdx < (uint)activeEffects.Count && activeEffects[aIdx] == effect.Handle.Slot)
            {
                int lastA = activeEffects.Count - 1;
                if (aIdx != lastA)
                {
                    int swappedEffectSlot = activeEffects[lastA];
                    activeEffects[aIdx] = swappedEffectSlot;
                    effects[swappedEffectSlot].ActiveIndex = aIdx;
                }
                activeEffects.RemoveAt(lastA);
            }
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
                    if (forRendering && !settings.RenderParticles)
                        continue;
                    float age = life.Age / life.Lifetime;
                    var curve = BurstParticleSimulator.Sample(samples, emitter.Definition.CurveOffset, age);
                    float curveSize = curve.Size;
                    float4 curveColor = curve.Color;
                    float curveAngle = curve.Angle;
                    if (emitter.ExtendedCurveOffset >= 0 &&
                        (settings.UseRandomSizeOverLifetime || settings.UseRandomColorOverLifetime || settings.UseRandomRotationOverLifetime))
                    {
                        var ext = BurstParticleSimulator.SampleExtended(extendedCurves.AsArray(), emitter.ExtendedCurveOffset, age);
                        if (settings.UseRandomSizeOverLifetime)
                            curveSize = math.lerp(curveSize, ext.SizeMax, life.Random);
                        if (settings.UseRandomColorOverLifetime)
                            curveColor = math.lerp(curveColor, ext.ColorMax, life.Random);
                        if (settings.UseRandomRotationOverLifetime)
                            curveAngle = math.lerp(curveAngle, ext.AngleMax, life.Random);
                    }
                    var position = WorldPosition(emitter, slot);
                    float size = life.Size * Mathf.Max(0, curveSize) * emitter.SimulationScale * emitter.AnimationSize;
                    float4 mul = new float4(math.f16tof32(life.ColorRG & 0xFFFFu), math.f16tof32(life.ColorRG >> 16),
                                            math.f16tof32(life.ColorBA & 0xFFFFu), math.f16tof32(life.ColorBA >> 16));
                    float4 baseStartColor = (settings.UseRandomStartColor || settings.UseStartColorGradient) ? new float4(1f, 1f, 1f, 1f) : ColorVector(settings.StartColor);
                    Vector4 color = curveColor * mul * baseStartColor * ColorVector(emitter.Effect.Tint * emitter.AnimationTint);
                    float angSign = (life.FlipFlags & 1) != 0 ? -1f : 1f;
                    float angle = settings.UseAngularVelocity ? life.Angle : life.Angle + curveAngle * angSign;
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
                    bool applySimRot = settings.RenderAlignment != ParticleRenderAlignment.World
                        && settings.RenderAlignment != ParticleRenderAlignment.View
                        && settings.RenderAlignment != ParticleRenderAlignment.Facing;
                    Quaternion localRot = particles.Has3DColumns
                        ? (Quaternion)particles.Rotation3D[slot]
                        : Quaternion.AngleAxis(angle * Mathf.Rad2Deg, Vector3.forward);
                    var rotation = settings.Geometry == ParticleGeometry.Mesh
                        ? (applySimRot ? emitter.SimulationRotation * localRot : localRot)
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

        internal static float3 AxisScales(Matrix4x4 matrix) => new float3(
            ((Vector3)matrix.GetColumn(0)).magnitude,
            ((Vector3)matrix.GetColumn(1)).magnitude,
            ((Vector3)matrix.GetColumn(2)).magnitude);

        internal static float MaxAxisScale(Matrix4x4 matrix) => math.cmax(AxisScales(matrix));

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
