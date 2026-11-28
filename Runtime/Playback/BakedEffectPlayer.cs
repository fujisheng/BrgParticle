using System;
using System.Collections.Generic;
using UnityEngine;

using BrgParticle.Runtime.Rendering;
using BrgParticle.Runtime.Playback;

namespace BrgParticle
{
    public sealed partial class ParticleWorld
    {
        private GpuBakedPlayer gpuBaked;

        private sealed class BakedState
        {
            public BakedEffectAsset Clip;
            public double Time;
            public bool Finished;
            public bool UseGpu;
        }

        public EffectHandle Spawn(BakedEffectAsset clip, in SpawnOptions options)
        {
            ThrowIfDisposed();
            if (advancing)
                throw new InvalidOperationException("Spawn effects outside the simulation callback.");
            if (clip == null || !clip.IsValid || availableEffects.Count == 0)
                return default;

            var effect = ReserveEffect(options, 0);
            bool useGpu = rendering && clip.SupportsGpuPlayback && options.Backend != ParticleBackend.Burst && GpuBakedPlayer.Supported;
            effect.Baked = new BakedState { Clip = clip, UseGpu = useGpu };
            activeBakedCount++;
            return effect.Handle;
        }

        public ParticleCommandStatus Seek(EffectHandle handle, float time)
        {
            var effect = Find(handle);
            if (effect == null)
                return ParticleCommandStatus.InvalidHandle;
            if (effect.Baked == null)
                return ParticleCommandStatus.Unsupported;
            if (!float.IsFinite(time) || time < 0 || time > effect.Baked.Clip.Duration)
                return ParticleCommandStatus.InvalidParameter;
            return Enqueue(handle, CommandKind.Seek, new ParameterOverride { Scalar = time });
        }

        partial void TickPlayback(float dt, EffectInstance only)
        {
            if (activeBakedCount == 0)
                return;
            foreach (int slot in activeEffects)
            {
                var effect = effects[slot];
                var playback = effect.Baked;
                if (playback == null || playback.Finished || effect.Paused || (only != null && effect != only))
                    continue;
                playback.Time += dt * effect.Speed;
                if (playback.Time + 1e-8 < playback.Clip.Duration)
                    continue;
                if (playback.Clip.Loop && effect.Playing)
                {
                    playback.Time %= playback.Clip.Duration;
                }
                else
                {
                    playback.Time = playback.Clip.Duration;
                    playback.Finished = true;
                    effect.Playing = false;
                }
            }
        }

        partial void CapturePlayback(List<RenderInstance> output, bool forRendering)
        {
            bool anyGpu = false;
            if (forRendering)
                gpuBaked?.BeginFrame();

            foreach (int slot in activeEffects)
            {
                var effect = effects[slot];
                var state = effect.Baked;
                if (state == null || state.Finished)
                    continue;
                if (effect.Follow != null)
                    effect.Matrix = effect.Follow.localToWorldMatrix;

                // GPU-resident quantized playback (only 80 B/instance uploaded per frame!)
                if (forRendering && state.UseGpu && rendering)
                {
                    gpuBaked ??= new GpuBakedPlayer(budget.Particles);
                    if (!anyGpu)
                    {
                        gpuBaked.BeginFrame();
                        anyGpu = true;
                    }
                    if (gpuBaked.AddInstance(state.Clip, effect.Matrix, effect.Tint, state.Time))
                        continue;
                }

                var frames = state.Clip.Frames;
                int lower = state.Time >= state.Clip.Duration ? frames.Length - 1 :
                    Mathf.Min(frames.Length - 1, (int)(state.Time * state.Clip.FramesPerSecond + 1e-6));
                int upper = Math.Min(frames.Length - 1, lower + 1);
                var a = frames[lower];
                var b = frames[upper];
                float blend = upper != lower ? Mathf.InverseLerp(a.Time, b.Time, (float)state.Time) : 0;
                float scale = MaxAxisScale(effect.Matrix);
                Quaternion rootRotation = effect.Matrix.rotation;
                int next = 0;
                var left = a.Samples;
                var right = b.Samples;
                for (int i = 0; i < left.Length; i++)
                {
                    var sample = left[i];
                    while (next < right.Length && right[next].Id < sample.Id)
                        next++;
                    if (blend > 0 && next < right.Length && right[next].Id == sample.Id &&
                        right[next].Geometry == sample.Geometry && right[next].EmitterIndex == sample.EmitterIndex)
                        Interpolate(ref sample, right[next], blend);
                    TransformSample(ref sample, effect.Matrix, rootRotation, scale, effect.Tint);
                    output.Add(new RenderInstance(sample, state.Clip.Profiles[sample.EmitterIndex]));
                }
            }

            if (forRendering)
                gpuBaked?.EndFrame();
        }

        partial void GatherPathStats(ref ParticleStats stats)
        {
            if (gpuBaked == null)
                return;
            stats.ActiveParticles += gpuBaked.ActiveParticles;
            stats.DrawGroups += gpuBaked.DrawGroupCount;
            stats.UploadedBytes += gpuBaked.UploadedBytes;
            stats.RenderBufferBytes += gpuBaked.BufferBytes;
        }

        private void DisposeGpuBaked()
        {
            gpuBaked?.Dispose();
            gpuBaked = null;
        }

        private static void Interpolate(ref RenderSample sample, in RenderSample next, float blend)
        {
            sample.Start = Vector4.LerpUnclamped(sample.Start, next.Start, blend);
            sample.End = Vector4.LerpUnclamped(sample.End, next.End, blend);
            sample.Color = Vector4.LerpUnclamped(sample.Color, next.Color, blend);
            sample.EndColor = Vector4.LerpUnclamped(sample.EndColor, next.EndColor, blend);
            sample.TangentA = sample.Geometry == ParticleGeometry.Mesh
                ? QuaternionVector(Quaternion.SlerpUnclamped(AsQuaternion(sample.TangentA), AsQuaternion(next.TangentA), blend))
                : Vector4.LerpUnclamped(sample.TangentA, next.TangentA, blend);
            sample.TangentB = Vector4.LerpUnclamped(sample.TangentB, next.TangentB, blend);
            sample.Extra = Vector4.LerpUnclamped(sample.Extra, next.Extra, blend);
        }

        internal static void TransformSample(ref RenderSample sample, Matrix4x4 matrix, Quaternion rotation, float scale, Color tint)
        {
            var center = matrix.MultiplyPoint3x4(sample.Start);
            sample.Start = WithW(center, sample.Start.w * scale);
            sample.Color = Vector4.Scale(sample.Color, tint);
            sample.EndColor = Vector4.Scale(sample.EndColor, tint);
            switch (sample.Geometry)
            {
                case ParticleGeometry.Trail:
                    sample.End = WithW(matrix.MultiplyPoint3x4(sample.End), sample.End.w * scale);
                    sample.TangentA = WithW(matrix.MultiplyVector(sample.TangentA), sample.TangentA.w);
                    sample.TangentB = WithW(matrix.MultiplyVector(sample.TangentB), sample.TangentB.w);
                    sample.Extra = WithW(matrix.MultiplyVector(sample.Extra), sample.Extra.w);
                    break;
                case ParticleGeometry.Mesh:
                    sample.TangentA = QuaternionVector(rotation * AsQuaternion(sample.TangentA));
                    break;
                case ParticleGeometry.AxialBillboard:
                    sample.TangentB = WithW(matrix.MultiplyVector(sample.TangentB).normalized, sample.TangentB.w);
                    break;
                case ParticleGeometry.VelocityBillboard:
                    sample.End = WithW(matrix.MultiplyVector(sample.End), sample.End.w);
                    break;
            }
        }

        private static Vector4 WithW(Vector3 value, float w) => new Vector4(value.x, value.y, value.z, w);
        private static Quaternion AsQuaternion(Vector4 value) => new Quaternion(value.x, value.y, value.z, value.w);
        private static Vector4 QuaternionVector(Quaternion value) => new Vector4(value.x, value.y, value.z, value.w);
    }
}
