using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;

using BrgParticle;
using BrgParticle.Runtime.Simulation;
using BrgParticle.Runtime.Rendering;

namespace BrgParticle.Runtime.Compute
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct GpuEmitter
    {
        public Vector4 Origin, AxisX, AxisY, AxisZ, LifetimeSpeed, SizeAngle;
        public Vector4 ForceNoise, Shape, CollisionCenter, CollisionSize, Tint, Options, Appearance;
        public Vector4 TrailOptions, TrailShape, TrailAxis;
        public Vector4 WorldX, WorldY, WorldZ, WorldOrigin, WorldRotation, BillboardAxis;
        public Vector4 NoiseParams, CollisionExtra, ShapeExtra, FlipbookParams;
        public uint Group, Generation, MaxParticles, Geometry;
        public uint Flags, Pad0, Pad1, Pad2;

        public bool Same(in GpuEmitter other) => Origin.Equals(other.Origin) &&
            AxisX.Equals(other.AxisX) && AxisY.Equals(other.AxisY) && AxisZ.Equals(other.AxisZ) &&
            LifetimeSpeed.Equals(other.LifetimeSpeed) && SizeAngle.Equals(other.SizeAngle) &&
            ForceNoise.Equals(other.ForceNoise) && Shape.Equals(other.Shape) &&
            CollisionCenter.Equals(other.CollisionCenter) && CollisionSize.Equals(other.CollisionSize) &&
            Tint.Equals(other.Tint) && Options.Equals(other.Options) && Appearance.Equals(other.Appearance) &&
            TrailOptions.Equals(other.TrailOptions) && TrailShape.Equals(other.TrailShape) &&
            TrailAxis.Equals(other.TrailAxis) && WorldX.Equals(other.WorldX) && WorldY.Equals(other.WorldY) &&
            WorldZ.Equals(other.WorldZ) && WorldOrigin.Equals(other.WorldOrigin) && WorldRotation.Equals(other.WorldRotation) &&
            BillboardAxis.Equals(other.BillboardAxis) && NoiseParams.Equals(other.NoiseParams) &&
            CollisionExtra.Equals(other.CollisionExtra) && ShapeExtra.Equals(other.ShapeExtra) &&
            FlipbookParams.Equals(other.FlipbookParams) &&
            Group == other.Group && Generation == other.Generation &&
            MaxParticles == other.MaxParticles && Geometry == other.Geometry && Flags == other.Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct GpuEmission
    {
        public uint Emitter, First, Sequence, Seed;
        public uint Generation, Padding0, Padding1, Padding2;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct GpuLink
    {
        public uint Target, Generation, Count, Event;
    }

    internal sealed class ComputeParticleSimulator : IDisposable
    {
        public const int ViewRingCount = 2;

        public sealed class View : IDisposable
        {
            public readonly GraphicsBuffer[] ArgsRing = new GraphicsBuffer[ViewRingCount];
            public readonly GraphicsBuffer[] VisibleRing = new GraphicsBuffer[ViewRingCount];
            public int RingIndex;
            public int VisibleGroupCapacity { get; private set; }
            public readonly uint[] Commands;
            public readonly Plane[] Planes = new Plane[6];
            public readonly Vector4[] PlaneVectors = new Vector4[6];
            public int GroupVersion;
            public int LastFrame;
            public bool PendingCull;

            public GraphicsBuffer CurrentArgs => ArgsRing[RingIndex];
            public GraphicsBuffer CurrentVisible => VisibleRing[RingIndex];

            public View(int maxGroups, int visibleGroups, int capacity, int argsWords)
            {
                Commands = new uint[maxGroups * argsWords];
                VisibleGroupCapacity = visibleGroups;
                for (int r = 0; r < ViewRingCount; r++)
                {
                    ArgsRing[r] = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, maxGroups * argsWords, 4);
                    VisibleRing[r] = new GraphicsBuffer(GraphicsBuffer.Target.Raw, capacity * visibleGroups, 4);
                }
            }

            public void GrowVisibility(int groups, int capacity, Action<GraphicsBuffer> retire)
            {
                VisibleGroupCapacity = groups;
                for (int r = 0; r < ViewRingCount; r++)
                {
                    retire(VisibleRing[r]);
                    VisibleRing[r] = new GraphicsBuffer(GraphicsBuffer.Target.Raw, capacity * groups, 4);
                }
            }

            public void Dispose()
            {
                for (int r = 0; r < ViewRingCount; r++)
                {
                    ArgsRing[r]?.Dispose();
                    VisibleRing[r]?.Dispose();
                }
            }
        }

        private readonly struct RetiredBuffer
        {
            public readonly GraphicsBuffer Buffer;
            public readonly int Frame;
            public RetiredBuffer(GraphicsBuffer buffer, int frame) { Buffer = buffer; Frame = frame; }
        }

        // Cached shader property IDs (zero per-frame string hashing).
        private static readonly int IdCapacity = Shader.PropertyToID("_Capacity");
        private static readonly int IdEmitterCapacity = Shader.PropertyToID("_EmitterCapacity");
        private static readonly int IdDeltaTime = Shader.PropertyToID("_DeltaTime");
        private static readonly int IdEventCapacity = Shader.PropertyToID("_EventCapacity");
        private static readonly int IdMaxDepth = Shader.PropertyToID("_MaxDepth");
        private static readonly int IdRequested = Shader.PropertyToID("_Requested");
        private static readonly int IdCommandCount = Shader.PropertyToID("_CommandCount");
        private static readonly int IdGroupCount = Shader.PropertyToID("_GroupCount");
        private static readonly int IdArgsStride = Shader.PropertyToID("_ArgsStride");
        private static readonly int IdVisibleStride = Shader.PropertyToID("_VisibleStride");
        private static readonly int IdTrailGroupMask = Shader.PropertyToID("_TrailGroupMask");
        private static readonly int IdNeedEmitterCounts = Shader.PropertyToID("_NeedEmitterCounts");
        private static readonly int IdPlanes = Shader.PropertyToID("_Planes");
        private static readonly int IdDisableFrustumRejection = Shader.PropertyToID("_DisableFrustumRejection");
        private static readonly int IdState = Shader.PropertyToID("_State");
        private static readonly int IdCounters = Shader.PropertyToID("_Counters");
        private static readonly int IdEmitterCounts = Shader.PropertyToID("_EmitterCounts");
        private static readonly int IdFree = Shader.PropertyToID("_Free");
        private static readonly int IdAliveIn = Shader.PropertyToID("_AliveIn");
        private static readonly int IdAliveOut = Shader.PropertyToID("_AliveOut");
        private static readonly int IdDispatchArgs = Shader.PropertyToID("_DispatchArgs");
        private static readonly int IdEmitters = Shader.PropertyToID("_Emitters");
        private static readonly int IdCommands = Shader.PropertyToID("_Commands");
        private static readonly int IdCurves = Shader.PropertyToID("_Curves");
        private static readonly int IdLinks = Shader.PropertyToID("_Links");
        private static readonly int IdEventRead = Shader.PropertyToID("_EventRead");
        private static readonly int IdEventReadCount = Shader.PropertyToID("_EventReadCount");
        private static readonly int IdEventWrite = Shader.PropertyToID("_EventWrite");
        private static readonly int IdEventWriteCount = Shader.PropertyToID("_EventWriteCount");
        private static readonly int IdRenderData = Shader.PropertyToID("_RenderData");
        private static readonly int IdArgs = Shader.PropertyToID("_Args");
        private static readonly int IdVisible = Shader.PropertyToID("_Visible");

        public const int RenderColumns = 3; // _ParticlePosSize, _ParticlePacked, _ParticleExtra0 (48 B/particle)
        private const int StateStride = 64;
        public const int LinksPerEmitter = 8;
        private const int GroupSize = 64;
        private const uint IntegrateArgsByteOffset = 0u;
        private const uint ActiveArgsByteOffset = 16u;

        private readonly ComputeShader shader;
        private readonly GraphicsBuffer state, free, counters, emitterCounts, emitters, commands, links, dispatchArgs;
        private readonly GraphicsBuffer[] aliveLists = new GraphicsBuffer[2];
        private readonly GraphicsBuffer[] eventRecords = new GraphicsBuffer[2];
        private readonly GraphicsBuffer[] eventCounters = new GraphicsBuffer[2];
        private readonly GpuLink[] stagedLinks = new GpuLink[LinksPerEmitter];
        private readonly int eventLimit, maxDepth;
        private int aliveRead, eventRead;
        private bool hasLinks, needsPack;
        private GraphicsBuffer curves;
        private readonly GpuEmitter[] emitterData;
        private NativeList<GpuEmission> emissionData;
        private readonly Dictionary<int, View> views = new Dictionary<int, View>();
        private readonly List<RetiredBuffer> retiredBuffers = new List<RetiredBuffer>();
        private readonly int init, beginTick, integrate, prepareSpawn, spawn, spawnEvents, finishSpawn, resetEvents, step, finish, cull, resetView;
        private readonly int emitterCapacity, cameraLimit;
        private int curveCount, curveCapacity, planned, firstDirty = int.MaxValue, lastDirty = -1;
        private bool dead, readPending;
        private uint drops;
        public ulong DroppedViews { get; private set; }
        private int live;

        public readonly GraphicsBuffer RenderData;
        public readonly int Capacity, MaxGroups, ArgsWords, VisibleStride;
        public GpuTrailSimulator Trails { get; private set; }
        public GpuTrailSimulator EnableTrails(ParticleBudget budget) => Trails ??= new GpuTrailSimulator(budget);
        public int ActiveEstimate => live;
        public ulong Dropped => drops;
        public bool NeedsPack => needsPack;

        public long Bytes
        {
            get
            {
                long total = (long)Capacity * (StateStride + RenderColumns * 16 + 4 + 8);
                foreach (var pair in views)
                    total += ViewRingCount * ((long)VisibleStride * pair.Value.VisibleGroupCapacity + MaxGroups * ArgsWords) * 4;
                return total;
            }
        }

        public static bool Supported => BatchRendererGroup.BufferTarget == BatchBufferTarget.RawBuffer &&
            SystemInfo.supportsComputeShaders && SystemInfo.supportsIndirectArgumentsBuffer;

        public ComputeParticleSimulator(ParticleBudget budget)
        {
            shader = Resources.Load<ComputeShader>("BrgParticle/ParticleSim");
            if (shader == null)
                throw new InvalidOperationException("The particle simulation ComputeShader is missing.");
            Capacity = budget.Particles;
            eventLimit = budget.EventsPerTick;
            maxDepth = budget.SubEmitterDepth;
            cameraLimit = budget.Cameras;
            emitterCapacity = budget.Emitters;
            VisibleStride = Mathf.Max(Capacity, GpuTrailSimulator.EstimateRunSlots(budget));
            MaxGroups = Mathf.Clamp(8_388_608 / Mathf.Max(1, VisibleStride), 4, 32);
            ArgsWords = GraphicsBuffer.IndirectDrawIndexedArgs.size / 4;

            state = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Capacity, StateStride);
            free = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Capacity, 4);
            aliveLists[0] = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Capacity, 4);
            aliveLists[1] = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Capacity, 4);
            counters = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 8, 4);
            dispatchArgs = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 8, 4);
            emitterCounts = new GraphicsBuffer(GraphicsBuffer.Target.Structured, emitterCapacity, 4);
            emitters = new GraphicsBuffer(GraphicsBuffer.Target.Structured, emitterCapacity, UnsafeUtility.SizeOf<GpuEmitter>());
            commands = new GraphicsBuffer(GraphicsBuffer.Target.Structured, budget.EventsPerTick, UnsafeUtility.SizeOf<GpuEmission>());
            links = new GraphicsBuffer(GraphicsBuffer.Target.Structured, emitterCapacity * LinksPerEmitter, UnsafeUtility.SizeOf<GpuLink>());
            for (int i = 0; i < 2; i++)
            {
                eventRecords[i] = new GraphicsBuffer(GraphicsBuffer.Target.Structured, eventLimit, 32);
                eventCounters[i] = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4);
                eventCounters[i].SetData(new uint[1]);
            }
            RenderData = new GraphicsBuffer(GraphicsBuffer.Target.Raw, (4 + Capacity * RenderColumns) * 4, 4);
            RenderData.SetData(new uint[16]);
            emitterData = new GpuEmitter[emitterCapacity];
            emitters.SetData(emitterData);
            emissionData = new NativeList<GpuEmission>(budget.EventsPerTick, Allocator.Persistent);

            init = shader.FindKernel("Init");
            beginTick = shader.FindKernel("BeginTick");
            integrate = shader.FindKernel("Integrate");
            prepareSpawn = shader.FindKernel("PrepareSpawn");
            spawn = shader.FindKernel("Spawn");
            spawnEvents = shader.FindKernel("SpawnEvents");
            finishSpawn = shader.FindKernel("FinishSpawn");
            resetEvents = shader.FindKernel("ResetEvents");
            step = shader.FindKernel("Step");
            finish = shader.FindKernel("Pack");
            resetView = shader.FindKernel("ResetView");
            cull = shader.FindKernel("Cull");

            shader.SetInt(IdCapacity, Capacity);
            shader.SetBuffer(init, IdState, state);
            shader.SetBuffer(init, IdFree, free);
            shader.SetBuffer(init, IdCounters, counters);
            shader.SetBuffer(init, IdDispatchArgs, dispatchArgs);
            Dispatch(init, Capacity);
        }

        public void UpdateEmitter(int slot, in GpuEmitter value)
        {
            if (emitterData[slot].Same(value))
                return;
            emitterData[slot] = value;
            firstDirty = Math.Min(slot, firstDirty);
            lastDirty = Math.Max(slot, lastDirty);
        }

        public void RemoveEmitter(int slot) => UpdateEmitter(slot, default);

        public int Enqueue(int slot, int count, uint sequence, uint seed, uint generation)
        {
            int canTake = Mathf.Min(count, Capacity - planned);
            if (canTake <= 0 || emissionData.Length >= emissionData.Capacity)
                return 0;
            emissionData.AddNoResize(new GpuEmission { Emitter = (uint)slot, First = (uint)planned, Sequence = sequence, Seed = seed, Generation = generation });
            planned += canTake;
            return canTake;
        }

        public void CancelQueuedSpawns()
        {
            emissionData.Clear();
            planned = 0;
        }

        public void SetLinks(int slot, IReadOnlyList<GpuLink> active)
        {
            if (active.Count == 0)
                return;
            hasLinks = true;
            for (int i = 0; i < active.Count; i++)
                stagedLinks[i] = active[i];
            links.SetData(stagedLinks, 0, slot * LinksPerEmitter, active.Count);
        }

        public void FlushEmitters()
        {
            if (firstDirty > lastDirty)
                return;
            emitters.SetData(emitterData, firstDirty, firstDirty, lastDirty - firstDirty + 1);
            firstDirty = int.MaxValue;
            lastDirty = -1;
        }

        // Fixed-step simulation only — Pack runs ONCE per display frame via RecordPack / FlushPack!
        public void SimulateStep(float dt, NativeArray<CurveSample> samples)
        {
            CollectRetired();
            bool changed = firstDirty <= lastDirty;
            FlushEmitters();
            if (dt <= 0 && planned == 0 && !changed)
                return;
            UploadCurves(samples);
            shader.SetInt(IdCapacity, Capacity);
            shader.SetInt(IdEmitterCapacity, emitterCapacity);
            shader.SetFloat(IdDeltaTime, dt);
            shader.SetInt(IdEventCapacity, eventLimit);
            shader.SetInt(IdMaxDepth, maxDepth);
            shader.SetInt(IdRequested, planned);
            bool needEmitterCounts = planned > 0 || hasLinks;
            shader.SetInt(IdNeedEmitterCounts, needEmitterCounts ? 1 : 0);

            int outputQueue = dt > 0 ? 1 - eventRead : eventRead;
            if (dt > 0 && hasLinks)
            {
                shader.SetBuffer(resetEvents, IdEventWriteCount, eventCounters[outputQueue]);
                Dispatch(resetEvents, 1);
            }

            shader.SetBuffer(beginTick, IdCounters, counters);
            shader.SetBuffer(beginTick, IdEmitterCounts, emitterCounts);
            shader.SetBuffer(beginTick, IdDispatchArgs, dispatchArgs);
            Dispatch(beginTick, needEmitterCounts ? emitterCapacity : 1);

            Trails?.Prune(state, emitters);

            int aliveWrite = 1 - aliveRead;
            BindSimulation(integrate, aliveRead, aliveWrite);
            BindEventOutput(integrate, outputQueue);
            shader.DispatchIndirect(integrate, dispatchArgs, IntegrateArgsByteOffset);

            shader.SetBuffer(prepareSpawn, IdCounters, counters);
            shader.Dispatch(prepareSpawn, 1, 1, 1);

            if (planned > 0)
            {
                commands.SetData(emissionData.AsArray(), 0, 0, emissionData.Length);
                shader.SetInt(IdRequested, planned);
                shader.SetInt(IdCommandCount, emissionData.Length);
                shader.SetBuffer(spawn, IdCommands, commands);
                BindSimulation(spawn, aliveRead, aliveWrite);
                BindEventOutput(spawn, outputQueue);
                Dispatch(spawn, planned);
                emissionData.Clear();
                planned = 0;
            }
            if (dt > 0 && hasLinks)
            {
                BindSimulation(spawnEvents, aliveRead, aliveWrite);
                BindEventOutput(spawnEvents, outputQueue);
                shader.SetBuffer(spawnEvents, IdEventReadCount, eventCounters[eventRead]);
                shader.SetBuffer(spawnEvents, IdEventRead, eventRecords[eventRead]);
                Dispatch(spawnEvents, eventLimit);
                eventRead = outputQueue;
            }

            shader.SetBuffer(finishSpawn, IdCounters, counters);
            shader.SetBuffer(finishSpawn, IdDispatchArgs, dispatchArgs);
            shader.Dispatch(finishSpawn, 1, 1, 1);

            Trails?.Attach(state, emitters, curves, aliveLists[aliveWrite], counters, dispatchArgs, ActiveArgsByteOffset);

            if (dt > 0f)
            {
                shader.SetBuffer(step, IdState, state);
                shader.SetBuffer(step, IdEmitters, emitters);
                shader.SetBuffer(step, IdCurves, curves);
                shader.SetBuffer(step, IdAliveOut, aliveLists[aliveWrite]);
                shader.SetBuffer(step, IdCounters, counters);
                BindEventOutput(step, outputQueue);
                shader.DispatchIndirect(step, dispatchArgs, ActiveArgsByteOffset);
                Trails?.Sample(state, emitters, curves);
            }

            aliveRead = aliveWrite;
            needsPack = true;
        }

        // Executes Pack + PackTrails once per display frame into the provided RenderGraph ComputeCommandBuffer.
        public void RecordPack(ComputeCommandBuffer cmd)
        {
            if (!needsPack || curves == null)
                return;
            needsPack = false;
            cmd.SetComputeIntParam(shader, IdCapacity, Capacity);
            cmd.SetComputeBufferParam(shader, finish, IdState, state);
            cmd.SetComputeBufferParam(shader, finish, IdEmitters, emitters);
            cmd.SetComputeBufferParam(shader, finish, IdCurves, curves);
            cmd.SetComputeBufferParam(shader, finish, IdAliveIn, aliveLists[aliveRead]);
            cmd.SetComputeBufferParam(shader, finish, IdCounters, counters);
            cmd.SetComputeBufferParam(shader, finish, IdRenderData, RenderData);
            cmd.DispatchCompute(shader, finish, dispatchArgs, ActiveArgsByteOffset);
            Trails?.RecordPack(cmd, state, emitters, curves);
        }

        public void RecordPack(CommandBuffer cmd)
        {
            if (!needsPack || curves == null)
                return;
            needsPack = false;
            cmd.SetComputeIntParam(shader, IdCapacity, Capacity);
            cmd.SetComputeBufferParam(shader, finish, IdState, state);
            cmd.SetComputeBufferParam(shader, finish, IdEmitters, emitters);
            cmd.SetComputeBufferParam(shader, finish, IdCurves, curves);
            cmd.SetComputeBufferParam(shader, finish, IdAliveIn, aliveLists[aliveRead]);
            cmd.SetComputeBufferParam(shader, finish, IdCounters, counters);
            cmd.SetComputeBufferParam(shader, finish, IdRenderData, RenderData);
            cmd.DispatchCompute(shader, finish, dispatchArgs, ActiveArgsByteOffset);
            Trails?.RecordPack(cmd, state, emitters, curves);
        }

        public void ExecutePackImmediate()
        {
            if (!needsPack || curves == null)
                return;
            needsPack = false;
            shader.SetInt(IdCapacity, Capacity);
            shader.SetBuffer(finish, IdState, state);
            shader.SetBuffer(finish, IdEmitters, emitters);
            shader.SetBuffer(finish, IdCurves, curves);
            shader.SetBuffer(finish, IdAliveIn, aliveLists[aliveRead]);
            shader.SetBuffer(finish, IdCounters, counters);
            shader.SetBuffer(finish, IdRenderData, RenderData);
            shader.DispatchIndirect(finish, dispatchArgs, ActiveArgsByteOffset);
            Trails?.PackImmediate(state, emitters, curves);
        }

        private void UploadCurves(NativeArray<CurveSample> samples)
        {
            if (samples.Length == curveCount)
                return;
            if (samples.Length > curveCapacity)
            {
                if (curves != null)
                    RetireBuffer(curves);
                curveCapacity = Mathf.NextPowerOfTwo(samples.Length);
                curves = new GraphicsBuffer(GraphicsBuffer.Target.Structured, curveCapacity, UnsafeUtility.SizeOf<CurveSample>());
                curveCount = 0;
            }
            curves.SetData(samples, curveCount, curveCount, samples.Length - curveCount);
            curveCount = samples.Length;
        }

        private void RetireBuffer(GraphicsBuffer old)
        {
            retiredBuffers.Add(new RetiredBuffer(old, Time.frameCount));
        }

        private void CollectRetired()
        {
            int now = Time.frameCount;
            for (int i = retiredBuffers.Count - 1; i >= 0; i--)
            {
                if (now - retiredBuffers[i].Frame < 4)
                    continue;
                retiredBuffers[i].Buffer.Dispose();
                retiredBuffers.RemoveAt(i);
            }
        }

        private void BindEventOutput(int kernel, int queue)
        {
            shader.SetBuffer(kernel, IdLinks, links);
            shader.SetBuffer(kernel, IdEventWrite, eventRecords[queue]);
            shader.SetBuffer(kernel, IdEventWriteCount, eventCounters[queue]);
        }

        private void BindSimulation(int kernel, int readIndex, int writeIndex)
        {
            shader.SetBuffer(kernel, IdState, state);
            shader.SetBuffer(kernel, IdCounters, counters);
            shader.SetBuffer(kernel, IdEmitterCounts, emitterCounts);
            shader.SetBuffer(kernel, IdFree, free);
            shader.SetBuffer(kernel, IdAliveIn, aliveLists[readIndex]);
            shader.SetBuffer(kernel, IdAliveOut, aliveLists[writeIndex]);
            shader.SetBuffer(kernel, IdEmitters, emitters);
        }

        public View PrepareView(Camera camera, IReadOnlyList<SubMeshDescriptor> meshes, uint trailGroupMask, bool deferToRenderGraph)
        {
            CollectRetired();
            int key = camera.GetInstanceID();
            if (!views.TryGetValue(key, out var view))
            {
                if (views.Count >= cameraLimit)
                {
                    int old = 0;
                    foreach (var pair in views)
                    {
                        if (pair.Value.LastFrame + 2 < Time.frameCount)
                        {
                            old = pair.Key;
                            break;
                        }
                    }
                    if (old == 0)
                    {
                        DroppedViews++;
                        return null;
                    }
                    view = views[old];
                    views.Remove(old);
                }
                else
                {
                    int visibleGroups = Mathf.Min(MaxGroups, Mathf.NextPowerOfTwo(Mathf.Max(1, meshes.Count)));
                    view = new View(MaxGroups, visibleGroups, VisibleStride, ArgsWords);
                }
                views.Add(key, view);
            }
            if (view.GroupVersion != meshes.Count)
            {
                if (view.VisibleGroupCapacity < meshes.Count)
                {
                    int visibleGroups = Mathf.Min(MaxGroups, Mathf.NextPowerOfTwo(meshes.Count));
                    view.GrowVisibility(visibleGroups, VisibleStride, RetireBuffer);
                }
                for (int i = 0; i < meshes.Count; i++)
                {
                    var mesh = meshes[i];
                    int start = i * ArgsWords;
                    view.Commands[start] = (uint)mesh.indexCount;
                    view.Commands[start + 1] = 0;
                    view.Commands[start + 2] = (uint)mesh.indexStart;
                    view.Commands[start + 3] = (uint)mesh.baseVertex;
                    view.Commands[start + 4] = 0;
                }
                for (int r = 0; r < ViewRingCount; r++)
                    view.ArgsRing[r].SetData(view.Commands);
                view.GroupVersion = meshes.Count;
            }
            // Rotate ring buffer per rendered frame so GPU cull writes into a fresh slot without stalling frame N-1.
            if (view.LastFrame != Time.frameCount)
                view.RingIndex = (view.RingIndex + 1) % ViewRingCount;
            view.LastFrame = Time.frameCount;

            GeometryUtility.CalculateFrustumPlanes(camera, view.Planes);
            for (int i = 0; i < view.Planes.Length; i++)
            {
                var plane = view.Planes[i];
                view.PlaneVectors[i] = new Vector4(plane.normal.x, plane.normal.y, plane.normal.z, plane.distance);
            }
            FlushEmitters();

            if (deferToRenderGraph)
            {
                view.PendingCull = true;
            }
            else
            {
                view.PendingCull = false;
                ExecutePackImmediate();
                ExecuteViewCullImmediate(view, meshes.Count, trailGroupMask, camera.stereoEnabled);
            }
            RequestAsyncCounters();
            return view;
        }

        public void RecordViewCull(ComputeCommandBuffer cmd, View view, int groupCount, uint trailGroupMask, bool stereo)
        {
            if (view == null || !view.PendingCull)
                return;
            view.PendingCull = false;
            RecordPack(cmd);

            var args = view.CurrentArgs;
            var visible = view.CurrentVisible;
            cmd.SetComputeIntParam(shader, IdCapacity, Capacity);
            cmd.SetComputeIntParam(shader, IdGroupCount, groupCount);
            cmd.SetComputeIntParam(shader, IdArgsStride, ArgsWords * 4);
            cmd.SetComputeIntParam(shader, IdVisibleStride, VisibleStride);
            cmd.SetComputeIntParam(shader, IdTrailGroupMask, unchecked((int)trailGroupMask));
            cmd.SetComputeBufferParam(shader, resetView, IdArgs, args);
            cmd.DispatchCompute(shader, resetView, (groupCount + GroupSize - 1) / GroupSize, 1, 1);

            cmd.SetComputeVectorArrayParam(shader, IdPlanes, view.PlaneVectors);
            cmd.SetComputeIntParam(shader, IdDisableFrustumRejection, stereo ? 1 : 0);
            cmd.SetComputeBufferParam(shader, cull, IdState, state);
            cmd.SetComputeBufferParam(shader, cull, IdEmitters, emitters);
            cmd.SetComputeBufferParam(shader, cull, IdAliveIn, aliveLists[aliveRead]);
            cmd.SetComputeBufferParam(shader, cull, IdCounters, counters);
            cmd.SetComputeBufferParam(shader, cull, IdRenderData, RenderData);
            cmd.SetComputeBufferParam(shader, cull, IdArgs, args);
            cmd.SetComputeBufferParam(shader, cull, IdVisible, visible);
            cmd.DispatchCompute(shader, cull, dispatchArgs, ActiveArgsByteOffset);

            Trails?.RecordCull(cmd, view, emitters, VisibleStride, ArgsWords * 4, groupCount, stereo);
        }

        public void RecordViewCull(CommandBuffer cmd, View view, int groupCount, uint trailGroupMask, bool stereo)
        {
            if (view == null || !view.PendingCull)
                return;
            view.PendingCull = false;
            RecordPack(cmd);

            var args = view.CurrentArgs;
            var visible = view.CurrentVisible;
            cmd.SetComputeIntParam(shader, IdCapacity, Capacity);
            cmd.SetComputeIntParam(shader, IdGroupCount, groupCount);
            cmd.SetComputeIntParam(shader, IdArgsStride, ArgsWords * 4);
            cmd.SetComputeIntParam(shader, IdVisibleStride, VisibleStride);
            cmd.SetComputeIntParam(shader, IdTrailGroupMask, unchecked((int)trailGroupMask));
            cmd.SetComputeBufferParam(shader, resetView, IdArgs, args);
            cmd.DispatchCompute(shader, resetView, (groupCount + GroupSize - 1) / GroupSize, 1, 1);

            cmd.SetComputeVectorArrayParam(shader, IdPlanes, view.PlaneVectors);
            cmd.SetComputeIntParam(shader, IdDisableFrustumRejection, stereo ? 1 : 0);
            cmd.SetComputeBufferParam(shader, cull, IdState, state);
            cmd.SetComputeBufferParam(shader, cull, IdEmitters, emitters);
            cmd.SetComputeBufferParam(shader, cull, IdAliveIn, aliveLists[aliveRead]);
            cmd.SetComputeBufferParam(shader, cull, IdCounters, counters);
            cmd.SetComputeBufferParam(shader, cull, IdRenderData, RenderData);
            cmd.SetComputeBufferParam(shader, cull, IdArgs, args);
            cmd.SetComputeBufferParam(shader, cull, IdVisible, visible);
            cmd.DispatchCompute(shader, cull, dispatchArgs, ActiveArgsByteOffset);

            Trails?.RecordCull(cmd, view, emitters, VisibleStride, ArgsWords * 4, groupCount, stereo);
        }

        private void ExecuteViewCullImmediate(View view, int groupCount, uint trailGroupMask, bool stereo)
        {
            var args = view.CurrentArgs;
            var visible = view.CurrentVisible;
            shader.SetInt(IdCapacity, Capacity);
            shader.SetInt(IdGroupCount, groupCount);
            shader.SetInt(IdArgsStride, ArgsWords * 4);
            shader.SetInt(IdVisibleStride, VisibleStride);
            shader.SetInt(IdTrailGroupMask, unchecked((int)trailGroupMask));
            shader.SetBuffer(resetView, IdArgs, args);
            Dispatch(resetView, groupCount);

            shader.SetVectorArray(IdPlanes, view.PlaneVectors);
            shader.SetInt(IdDisableFrustumRejection, stereo ? 1 : 0);
            shader.SetBuffer(cull, IdState, state);
            shader.SetBuffer(cull, IdEmitters, emitters);
            shader.SetBuffer(cull, IdAliveIn, aliveLists[aliveRead]);
            shader.SetBuffer(cull, IdCounters, counters);
            shader.SetBuffer(cull, IdRenderData, RenderData);
            shader.SetBuffer(cull, IdArgs, args);
            shader.SetBuffer(cull, IdVisible, visible);
            shader.DispatchIndirect(cull, dispatchArgs, ActiveArgsByteOffset);

            Trails?.CullImmediate(view, emitters, VisibleStride, ArgsWords * 4, groupCount, stereo);
        }

        private void RequestAsyncCounters()
        {
            if (!readPending && Time.frameCount % 32 == 0 && SystemInfo.supportsAsyncGPUReadback)
            {
                readPending = true;
                AsyncGPUReadback.Request(counters, OnCounters);
            }
            Trails?.RequestAsyncCounters();
        }

        private void OnCounters(AsyncGPUReadbackRequest request)
        {
            readPending = false;
            if (dead || request.hasError)
                return;
            var values = request.GetData<uint>();
            live = (int)values[2];
            drops = values[3];
        }

        public bool TryGetView(int id, out View view) =>
            views.TryGetValue(id, out view) && view.LastFrame == Time.frameCount;

        private void Dispatch(int kernel, int items)
        {
            if (items > 0)
                shader.Dispatch(kernel, (items + GroupSize - 1) / GroupSize, 1, 1);
        }

        public void Dispose()
        {
            dead = true;
            Trails?.Dispose();
            state.Dispose(); free.Dispose(); counters.Dispose(); emitterCounts.Dispose();
            aliveLists[0].Dispose(); aliveLists[1].Dispose(); dispatchArgs.Dispose();
            links.Dispose();
            foreach (var buffer in eventRecords) buffer.Dispose();
            foreach (var buffer in eventCounters) buffer.Dispose();
            emitters.Dispose(); commands.Dispose(); RenderData.Dispose(); curves?.Dispose();
            foreach (var retired in retiredBuffers)
                retired.Buffer.Dispose();
            foreach (var view in views.Values)
                view.Dispose();
            emissionData.Dispose();
        }
    }
}
