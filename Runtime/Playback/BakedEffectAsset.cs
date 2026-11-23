using System;
using System.Runtime.InteropServices;
using UnityEngine;

using BrgParticle.Runtime.Rendering;

namespace BrgParticle
{
    [Serializable]
    internal struct BakedFrame
    {
        public float Time;
        public Bounds Bounds;
        public RenderSample[] Samples;
    }

    // Compact 24-byte GPU-resident quantized particle sample with O(1) NextIndex interpolation link!
    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    internal struct QuantizedBakedSample
    {
        public const int Stride = 24;
        public uint PosXY;
        public uint PosZSize;
        public uint ColorRG;
        public uint ColorBA;
        public uint RotAge;
        public int NextIndex;
    }

    [Serializable]
    internal struct QuantizedBakedFrameDesc
    {
        public int FirstSample;
        public int SampleCount;
    }

    public sealed class BakedEffectAsset : ScriptableObject
    {
        public const int CurrentVersion = 2;
        [SerializeField] private int version = CurrentVersion;
        [SerializeField] private float duration;
        [SerializeField] private int rate;
        [SerializeField] private bool loop;
        [SerializeField] private long bytes;
        [SerializeField] private bool gpuEligible;
        [SerializeField] private Bounds clipBounds;
        [SerializeField] internal ParticleEmitterSettings[] Profiles;
        [SerializeField] internal BakedFrame[] Frames;
        [SerializeField] internal QuantizedBakedFrameDesc[] QuantizedFrames;
        [SerializeField] internal QuantizedBakedSample[] QuantizedSamples;

        public int FrameCount => Frames?.Length ?? 0;
        public int FramesPerSecond => rate;
        public float Duration => duration;
        public bool Loop => loop;
        public long EstimatedBytes => bytes;
        public bool SupportsGpuPlayback => gpuEligible && QuantizedSamples != null && QuantizedSamples.Length > 0;
        public Bounds ClipBounds => clipBounds;
        public bool IsValid => version == CurrentVersion && rate > 0 && duration > 0 &&
            FrameCount >= 2 && Profiles != null && Profiles.Length > 0;

        internal void SetClip(float seconds, int frameRate, bool repeat, long size,
            ParticleEmitterSettings[] profiles, BakedFrame[] frames,
            bool supportsGpu = false, Bounds bounds = default,
            QuantizedBakedFrameDesc[] qFrames = null, QuantizedBakedSample[] qSamples = null)
        {
            version = CurrentVersion;
            duration = seconds;
            rate = frameRate;
            loop = repeat;
            bytes = size;
            Profiles = profiles;
            Frames = frames;
            gpuEligible = supportsGpu;
            clipBounds = bounds;
            QuantizedFrames = qFrames;
            QuantizedSamples = qSamples;
        }
    }
}
