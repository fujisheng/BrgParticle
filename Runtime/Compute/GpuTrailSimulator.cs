using System;
using UnityEngine;
using UnityEngine.Rendering;

using BrgParticle;
using BrgParticle.Runtime.Rendering;

namespace BrgParticle.Runtime.Compute
{
    internal sealed class GpuTrailSimulator : IDisposable
    {
        private const int Threads = 64;
        private const int TrackPointStride = 32; // Compact 32B TrackPoint (positionTime + half4 color + lengthAndBreak)
        private static readonly int IdTrackCount = Shader.PropertyToID("_TrackCount");
        private static readonly int IdPointsPerTrack = Shader.PropertyToID("_PointsPerTrack");
        private static readonly int IdRunsPerTrack = Shader.PropertyToID("_RunsPerTrack");
        private static readonly int IdRunCapacity = Shader.PropertyToID("_RunCapacity");
        private static readonly int IdVisibleStride = Shader.PropertyToID("_VisibleStride");
        private static readonly int IdArgsStride = Shader.PropertyToID("_ArgsStride");
        private static readonly int IdGroupCount = Shader.PropertyToID("_GroupCount");
        private static readonly int IdDisableFrustumRejection = Shader.PropertyToID("_DisableFrustumRejection");
        private static readonly int IdPlanes = Shader.PropertyToID("_Planes");
        private static readonly int IdTracks = Shader.PropertyToID("_Tracks");
        private static readonly int IdPoints = Shader.PropertyToID("_Points");
        private static readonly int IdFreeTracks = Shader.PropertyToID("_FreeTracks");
        private static readonly int IdActiveTracks = Shader.PropertyToID("_ActiveTracks");
        private static readonly int IdTrailDispatchArgs = Shader.PropertyToID("_TrailDispatchArgs");
        private static readonly int IdTrailCounters = Shader.PropertyToID("_TrailCounters");
        private static readonly int IdTrackRunCounts = Shader.PropertyToID("_TrackRunCounts");
        private static readonly int IdRunBounds = Shader.PropertyToID("_RunBounds");
        private static readonly int IdTrailData = Shader.PropertyToID("_TrailData");
        private static readonly int IdState = Shader.PropertyToID("_State");
        private static readonly int IdEmitters = Shader.PropertyToID("_Emitters");
        private static readonly int IdCurves = Shader.PropertyToID("_Curves");
        private static readonly int IdAliveOut = Shader.PropertyToID("_AliveOut");
        private static readonly int IdParticleCounters = Shader.PropertyToID("_ParticleCounters");
        private static readonly int IdVisible = Shader.PropertyToID("_Visible");
        private static readonly int IdArgs = Shader.PropertyToID("_Args");

        private readonly ComputeShader shader;
        private readonly GraphicsBuffer tracks, points, free, activeTracks, trailDispatchArgs, counters, trackRunCounts, runBounds;
        private readonly int init, reset, resetPack, prune, attach, prepareDispatch, sample, pack, cull;
        private readonly int tracksCount, samplesPerTrack;
        private bool disposed, reading;
        private int active, activePoints, activeSpans;
        private uint dropped;

        public readonly GraphicsBuffer RenderData;
        public int RunCapacity { get; }
        public int ExtraOffsetBytes => (4 + RunCapacity) * 16;
        public long Bytes => (long)tracksCount * (32 + 4 + 4 + samplesPerTrack * TrackPointStride) +
            (long)tracksCount * 4 + (long)RunCapacity * (32 + 16) +
            (long)tracksCount * samplesPerTrack * TrailVertex.Stride + 64;

        public GpuTrailSimulator(ParticleBudget budget)
        {
            shader = Resources.Load<ComputeShader>("BrgParticle/TrailSim");
            if (shader == null)
                throw new InvalidOperationException("The GPU trail kernels are missing.");
            samplesPerTrack = budget.PointsPerTrajectory;
            tracksCount = Mathf.Min(budget.Trajectories, 1_048_576 / samplesPerTrack);
            RunCapacity = tracksCount * (samplesPerTrack / 2);
            tracks = new GraphicsBuffer(GraphicsBuffer.Target.Structured, tracksCount, 32);
            points = new GraphicsBuffer(GraphicsBuffer.Target.Structured, tracksCount * samplesPerTrack, TrackPointStride);
            free = new GraphicsBuffer(GraphicsBuffer.Target.Structured, tracksCount, 4);
            activeTracks = new GraphicsBuffer(GraphicsBuffer.Target.Structured, tracksCount, 4);
            trailDispatchArgs = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 4, 4);
            counters = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 8, 4);
            trackRunCounts = new GraphicsBuffer(GraphicsBuffer.Target.Structured, tracksCount, 4);
            runBounds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, RunCapacity, 16);
            int words = 16 + RunCapacity * 8 + tracksCount * samplesPerTrack * (TrailVertex.Stride / 4);
            RenderData = new GraphicsBuffer(GraphicsBuffer.Target.Raw, words, 4);
            RenderData.SetData(new uint[16]);

            init = shader.FindKernel("InitTrails");
            reset = shader.FindKernel("ResetTrails");
            resetPack = shader.FindKernel("ResetPackCounters");
            prune = shader.FindKernel("PruneTrails");
            attach = shader.FindKernel("AttachTrails");
            prepareDispatch = shader.FindKernel("PrepareTrailDispatch");
            sample = shader.FindKernel("SampleTrails");
            pack = shader.FindKernel("PackTrails");
            cull = shader.FindKernel("CullTrails");
            SetDimensions();
            shader.SetBuffer(init, IdTracks, tracks);
            shader.SetBuffer(init, IdTrailCounters, counters);
            shader.SetBuffer(init, IdTrailDispatchArgs, trailDispatchArgs);
            shader.SetBuffer(init, IdTrackRunCounts, trackRunCounts);
            Dispatch(init, tracksCount);
        }

        public static int EstimateRunSlots(ParticleBudget budget) =>
            Mathf.Min(budget.Trajectories, 1_048_576 / budget.PointsPerTrajectory) * (budget.PointsPerTrajectory / 2);

        private void SetDimensions()
        {
            shader.SetInt(IdTrackCount, tracksCount);
            shader.SetInt(IdPointsPerTrack, samplesPerTrack);
            shader.SetInt(IdRunsPerTrack, samplesPerTrack / 2);
            shader.SetInt(IdRunCapacity, RunCapacity);
        }

        private void SetDimensions(ComputeCommandBuffer cmd)
        {
            cmd.SetComputeIntParam(shader, IdTrackCount, tracksCount);
            cmd.SetComputeIntParam(shader, IdPointsPerTrack, samplesPerTrack);
            cmd.SetComputeIntParam(shader, IdRunsPerTrack, samplesPerTrack / 2);
            cmd.SetComputeIntParam(shader, IdRunCapacity, RunCapacity);
        }

        private void SetDimensions(CommandBuffer cmd)
        {
            cmd.SetComputeIntParam(shader, IdTrackCount, tracksCount);
            cmd.SetComputeIntParam(shader, IdPointsPerTrack, samplesPerTrack);
            cmd.SetComputeIntParam(shader, IdRunsPerTrack, samplesPerTrack / 2);
            cmd.SetComputeIntParam(shader, IdRunCapacity, RunCapacity);
        }

        public void Prune(GraphicsBuffer state, GraphicsBuffer emitters)
        {
            SetDimensions();
            shader.SetBuffer(reset, IdTrailCounters, counters);
            shader.Dispatch(reset, 1, 1, 1);
            shader.SetBuffer(prune, IdTracks, tracks);
            shader.SetBuffer(prune, IdPoints, points);
            shader.SetBuffer(prune, IdFreeTracks, free);
            shader.SetBuffer(prune, IdActiveTracks, activeTracks);
            shader.SetBuffer(prune, IdTrailCounters, counters);
            shader.SetBuffer(prune, IdState, state);
            shader.SetBuffer(prune, IdEmitters, emitters);
            Dispatch(prune, tracksCount);
        }

        public void Attach(GraphicsBuffer state, GraphicsBuffer emitters, GraphicsBuffer curves,
            GraphicsBuffer aliveOut, GraphicsBuffer particleCounters, GraphicsBuffer dispatchArgs, uint argsByteOffset)
        {
            BindParticleKernel(attach, state, emitters, curves);
            shader.SetBuffer(attach, IdAliveOut, aliveOut);
            shader.SetBuffer(attach, IdParticleCounters, particleCounters);
            shader.SetBuffer(attach, IdFreeTracks, free);
            shader.SetBuffer(attach, IdActiveTracks, activeTracks);
            shader.SetBuffer(attach, IdTrailCounters, counters);
            shader.DispatchIndirect(attach, dispatchArgs, argsByteOffset);

            shader.SetBuffer(prepareDispatch, IdTrailCounters, counters);
            shader.SetBuffer(prepareDispatch, IdTrailDispatchArgs, trailDispatchArgs);
            shader.Dispatch(prepareDispatch, 1, 1, 1);
        }

        public void Sample(GraphicsBuffer state, GraphicsBuffer emitters, GraphicsBuffer curves)
        {
            BindParticleKernel(sample, state, emitters, curves);
            shader.SetBuffer(sample, IdActiveTracks, activeTracks);
            shader.SetBuffer(sample, IdTrailCounters, counters);
            shader.DispatchIndirect(sample, trailDispatchArgs, 0);
        }

        public void RecordPack(ComputeCommandBuffer cmd, GraphicsBuffer state, GraphicsBuffer emitters, GraphicsBuffer curves)
        {
            SetDimensions(cmd);
            cmd.SetComputeBufferParam(shader, resetPack, IdTrailCounters, counters);
            cmd.DispatchCompute(shader, resetPack, 1, 1, 1);
            cmd.SetComputeBufferParam(shader, pack, IdTracks, tracks);
            cmd.SetComputeBufferParam(shader, pack, IdPoints, points);
            cmd.SetComputeBufferParam(shader, pack, IdActiveTracks, activeTracks);
            cmd.SetComputeBufferParam(shader, pack, IdEmitters, emitters);
            cmd.SetComputeBufferParam(shader, pack, IdState, state);
            cmd.SetComputeBufferParam(shader, pack, IdCurves, curves);
            cmd.SetComputeBufferParam(shader, pack, IdTrailData, RenderData);
            cmd.SetComputeBufferParam(shader, pack, IdTrackRunCounts, trackRunCounts);
            cmd.SetComputeBufferParam(shader, pack, IdRunBounds, runBounds);
            cmd.SetComputeBufferParam(shader, pack, IdTrailCounters, counters);
            cmd.DispatchCompute(shader, pack, trailDispatchArgs, 0);
        }

        public void RecordPack(CommandBuffer cmd, GraphicsBuffer state, GraphicsBuffer emitters, GraphicsBuffer curves)
        {
            SetDimensions(cmd);
            cmd.SetComputeBufferParam(shader, resetPack, IdTrailCounters, counters);
            cmd.DispatchCompute(shader, resetPack, 1, 1, 1);
            cmd.SetComputeBufferParam(shader, pack, IdTracks, tracks);
            cmd.SetComputeBufferParam(shader, pack, IdPoints, points);
            cmd.SetComputeBufferParam(shader, pack, IdActiveTracks, activeTracks);
            cmd.SetComputeBufferParam(shader, pack, IdEmitters, emitters);
            cmd.SetComputeBufferParam(shader, pack, IdState, state);
            cmd.SetComputeBufferParam(shader, pack, IdCurves, curves);
            cmd.SetComputeBufferParam(shader, pack, IdTrailData, RenderData);
            cmd.SetComputeBufferParam(shader, pack, IdTrackRunCounts, trackRunCounts);
            cmd.SetComputeBufferParam(shader, pack, IdRunBounds, runBounds);
            cmd.SetComputeBufferParam(shader, pack, IdTrailCounters, counters);
            cmd.DispatchCompute(shader, pack, trailDispatchArgs, 0);
        }

        public void PackImmediate(GraphicsBuffer state, GraphicsBuffer emitters, GraphicsBuffer curves)
        {
            SetDimensions();
            shader.SetBuffer(resetPack, IdTrailCounters, counters);
            shader.Dispatch(resetPack, 1, 1, 1);
            BindParticleKernel(pack, state, emitters, curves);
            shader.SetBuffer(pack, IdActiveTracks, activeTracks);
            shader.SetBuffer(pack, IdTrailData, RenderData);
            shader.SetBuffer(pack, IdTrackRunCounts, trackRunCounts);
            shader.SetBuffer(pack, IdRunBounds, runBounds);
            shader.SetBuffer(pack, IdTrailCounters, counters);
            shader.DispatchIndirect(pack, trailDispatchArgs, 0);
        }

        private void BindParticleKernel(int kernel, GraphicsBuffer state, GraphicsBuffer emitters, GraphicsBuffer curves)
        {
            shader.SetBuffer(kernel, IdTracks, tracks);
            shader.SetBuffer(kernel, IdPoints, points);
            shader.SetBuffer(kernel, IdEmitters, emitters);
            shader.SetBuffer(kernel, IdState, state);
            shader.SetBuffer(kernel, IdCurves, curves);
        }

        public void RecordCull(ComputeCommandBuffer cmd, ComputeParticleSimulator.View view, GraphicsBuffer emitters,
            int visibleStride, int argsStride, int groupCount, bool stereo)
        {
            SetDimensions(cmd);
            cmd.SetComputeVectorArrayParam(shader, IdPlanes, view.PlaneVectors);
            cmd.SetComputeIntParam(shader, IdDisableFrustumRejection, stereo ? 1 : 0);
            cmd.SetComputeIntParam(shader, IdVisibleStride, visibleStride);
            cmd.SetComputeIntParam(shader, IdArgsStride, argsStride);
            cmd.SetComputeIntParam(shader, IdGroupCount, groupCount);
            cmd.SetComputeBufferParam(shader, cull, IdTrailData, RenderData);
            cmd.SetComputeBufferParam(shader, cull, IdTracks, tracks);
            cmd.SetComputeBufferParam(shader, cull, IdActiveTracks, activeTracks);
            cmd.SetComputeBufferParam(shader, cull, IdTrailCounters, counters);
            cmd.SetComputeBufferParam(shader, cull, IdEmitters, emitters);
            cmd.SetComputeBufferParam(shader, cull, IdTrackRunCounts, trackRunCounts);
            cmd.SetComputeBufferParam(shader, cull, IdRunBounds, runBounds);
            cmd.SetComputeBufferParam(shader, cull, IdVisible, view.CurrentVisible);
            cmd.SetComputeBufferParam(shader, cull, IdArgs, view.CurrentArgs);
            cmd.DispatchCompute(shader, cull, trailDispatchArgs, 0);
        }

        public void RecordCull(CommandBuffer cmd, ComputeParticleSimulator.View view, GraphicsBuffer emitters,
            int visibleStride, int argsStride, int groupCount, bool stereo)
        {
            SetDimensions(cmd);
            cmd.SetComputeVectorArrayParam(shader, IdPlanes, view.PlaneVectors);
            cmd.SetComputeIntParam(shader, IdDisableFrustumRejection, stereo ? 1 : 0);
            cmd.SetComputeIntParam(shader, IdVisibleStride, visibleStride);
            cmd.SetComputeIntParam(shader, IdArgsStride, argsStride);
            cmd.SetComputeIntParam(shader, IdGroupCount, groupCount);
            cmd.SetComputeBufferParam(shader, cull, IdTrailData, RenderData);
            cmd.SetComputeBufferParam(shader, cull, IdTracks, tracks);
            cmd.SetComputeBufferParam(shader, cull, IdActiveTracks, activeTracks);
            cmd.SetComputeBufferParam(shader, cull, IdTrailCounters, counters);
            cmd.SetComputeBufferParam(shader, cull, IdEmitters, emitters);
            cmd.SetComputeBufferParam(shader, cull, IdTrackRunCounts, trackRunCounts);
            cmd.SetComputeBufferParam(shader, cull, IdRunBounds, runBounds);
            cmd.SetComputeBufferParam(shader, cull, IdVisible, view.CurrentVisible);
            cmd.SetComputeBufferParam(shader, cull, IdArgs, view.CurrentArgs);
            cmd.DispatchCompute(shader, cull, trailDispatchArgs, 0);
        }

        public void CullImmediate(ComputeParticleSimulator.View view, GraphicsBuffer emitters, int visibleStride,
            int argsStride, int groupCount, bool stereo)
        {
            SetDimensions();
            shader.SetVectorArray(IdPlanes, view.PlaneVectors);
            shader.SetInt(IdDisableFrustumRejection, stereo ? 1 : 0);
            shader.SetInt(IdVisibleStride, visibleStride);
            shader.SetInt(IdArgsStride, argsStride);
            shader.SetInt(IdGroupCount, groupCount);
            shader.SetBuffer(cull, IdTrailData, RenderData);
            shader.SetBuffer(cull, IdTracks, tracks);
            shader.SetBuffer(cull, IdActiveTracks, activeTracks);
            shader.SetBuffer(cull, IdTrailCounters, counters);
            shader.SetBuffer(cull, IdEmitters, emitters);
            shader.SetBuffer(cull, IdTrackRunCounts, trackRunCounts);
            shader.SetBuffer(cull, IdRunBounds, runBounds);
            shader.SetBuffer(cull, IdVisible, view.CurrentVisible);
            shader.SetBuffer(cull, IdArgs, view.CurrentArgs);
            shader.DispatchIndirect(cull, trailDispatchArgs, 0);
        }

        public void RequestAsyncCounters()
        {
            if (!reading && Time.frameCount % 32 == 0 && SystemInfo.supportsAsyncGPUReadback)
            {
                reading = true;
                AsyncGPUReadback.Request(counters, ReadCounts);
            }
        }

        private void ReadCounts(AsyncGPUReadbackRequest request)
        {
            reading = false;
            if (disposed || request.hasError)
                return;
            var values = request.GetData<uint>();
            active = (int)values[2];
            activePoints = (int)values[3];
            activeSpans = (int)values[4];
            dropped = values[5];
        }

        public void Gather(ref ParticleStats stats)
        {
            stats.ActiveTrails += active;
            stats.TrailPoints += activePoints;
            stats.TrailSegments += activeSpans;
            stats.DroppedTrailSamples += dropped;
            stats.RenderBufferBytes += Bytes;
        }

        private void Dispatch(int kernel, int count) =>
            shader.Dispatch(kernel, (count + Threads - 1) / Threads, 1, 1);

        public void Dispose()
        {
            disposed = true;
            RenderData.Dispose();
            tracks.Dispose();
            points.Dispose();
            free.Dispose();
            activeTracks.Dispose();
            trailDispatchArgs.Dispose();
            counters.Dispose();
            trackRunCounts.Dispose();
            runBounds.Dispose();
        }
    }
}
