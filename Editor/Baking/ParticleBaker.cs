using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

using BrgParticle;
using BrgParticle.Runtime.Simulation;
using BrgParticle.Runtime.Rendering;

namespace BrgParticle.Editor.Baking
{
    public struct BakeOptions
    {
        public float Duration;
        public int FramesPerSecond;
        public uint Seed;
        public bool Loop;
        public long MaxBytes;
        public ParticleBudget Budget;
        public AnimationClip Animation;
        public GameObject ReferenceHierarchy;

        public static BakeOptions Default => new BakeOptions
        {
            Duration = 2,
            FramesPerSecond = 30,
            Seed = 1,
            MaxBytes = 128 * 1024 * 1024
        };
    }

    public readonly struct BakeResult
    {
        public readonly BakedEffectAsset Asset;
        public readonly string Error;
        public bool Succeeded => Asset != null;

        internal BakeResult(BakedEffectAsset asset, string error)
        {
            Asset = asset;
            Error = error;
        }
    }

    public static class ParticleBaker
    {
        private const long SampleSize = 128;

        public static BakeResult Bake(ParticleEffectAsset source, in BakeOptions options)
        {
            if (!EffectCompiler.TryCompile(source, out _, out var report))
                return new BakeResult(null, report.ToString());

            float duration = options.Duration;
            int rate = options.FramesPerSecond;
            if (!float.IsFinite(duration) || duration <= 0 || duration > 120 ||
                rate < 1 || rate > 60 || 60 % rate != 0)
                return new BakeResult(null, "Bake requires a duration in (0, 120] and a sampling rate that divides 60.");
            for (int i = 0; i < source.Emitters.Length; i++)
                if (source.Emitters[i].Collision == ParticleCollision.Scene)
                    return new BakeResult(null, $"Emitter {i} depends on live scene collision. Use live playback or an authored analytic collider.");

            string bindingErrors = ValidateBindings(options.Animation);
            if (bindingErrors != null)
                return new BakeResult(null, bindingErrors);

            Scene preview = default;
            GameObject root = null;
            Transform[] anchors = null;
            ParticleBakeParameters[] parameters = null;
            try
            {
                if (options.Animation != null || options.ReferenceHierarchy != null)
                {
                    preview = EditorSceneManager.NewPreviewScene();
                    root = new GameObject("Bake root") { hideFlags = HideFlags.HideAndDontSave };
                    SceneManager.MoveGameObjectToScene(root, preview);
                    var sourceRoot = options.ReferenceHierarchy != null ? options.ReferenceHierarchy.transform : null;
                    if (sourceRoot != null)
                        CopyLocalTransform(sourceRoot, root.transform);

                    var nodes = new Dictionary<string, Transform> { [""] = root.transform };
                    if (options.Animation != null)
                    {
                        foreach (var binding in AnimationUtility.GetCurveBindings(options.Animation))
                        {
                            var node = EnsureNode(binding.path, nodes, sourceRoot);
                            if (binding.type == typeof(ParticleBakeParameters))
                                EnsureParameters(node, binding.path, sourceRoot);
                        }
                    }

                    anchors = new Transform[source.Emitters.Length];
                    parameters = new ParticleBakeParameters[source.Emitters.Length];
                    for (int i = 0; i < anchors.Length; i++)
                    {
                        string path = source.Emitters[i].AnimationPath ?? "";
                        anchors[i] = EnsureNode(path, nodes, sourceRoot);
                        parameters[i] = EnsureParameters(anchors[i], path, sourceRoot);
                    }
                    options.Animation?.SampleAnimation(root, 0);
                }
                Quaternion originRotation = root != null ? root.transform.rotation : Quaternion.identity;
                Vector3 originPosition = root != null ? root.transform.position : Vector3.zero;
                Quaternion captureRotation = Quaternion.Inverse(originRotation);
                Matrix4x4 captureSpace = Matrix4x4.TRS(originPosition, originRotation, Vector3.one).inverse;

                using var world = new ParticleWorld(options.Budget, false);
                var spawn = SpawnOptions.At(Vector3.zero, options.Seed);
                spawn.Follow = root != null ? root.transform : null;
                var handle = world.SpawnBound(source, spawn, anchors, parameters);
                if (!handle.IsValid)
                    return new BakeResult(null, "The bake budget could not allocate the source effect.");

                int count = Mathf.CeilToInt(duration * rate - 1e-5f) + 1;
                var frames = new BakedFrame[count];
                var output = new List<RenderInstance>();
                var profiles = new ParticleEmitterSettings[source.Emitters.Length];
                for (int i = 0; i < profiles.Length; i++)
                    profiles[i] = CopyProfile(source.Emitters[i]);
                long bytes = 0;
                long cap = options.MaxBytes > 0 ? options.MaxBytes : BakeOptions.Default.MaxBytes;
                int tick = 0;
                bool gpuEligible = source.Emitters.Length == 1 &&
                    source.Emitters[0].Geometry == ParticleGeometry.Billboard &&
                    (source.Emitters[0].Trail == null || source.Emitters[0].Trail.Mode == ParticleTrailMode.Off) &&
                    source.Emitters[0].Blend != ParticleBlend.SceneSortedAlpha &&
                    source.Emitters[0].Blend != ParticleBlend.DepthBuckets &&
                    source.Emitters[0].Blend != ParticleBlend.WeightedOit &&
                    source.Emitters[0].Blend != ParticleBlend.Distortion;

                Bounds clipBounds = default;
                bool hasClipBounds = false;

                for (int i = 0; i < frames.Length; i++)
                {
                    float seconds = Mathf.Min(duration, i / (float)rate);
                    int step = Mathf.FloorToInt(seconds * 60 + 1e-4f);
                    while (tick < step)
                    {
                        tick++;
                        if (root != null)
                            options.Animation?.SampleAnimation(root, tick / 60f);
                        world.Advance(ParticleWorld.FixedDelta);
                    }
                    world.Capture(output);
                    bytes += output.Count * (gpuEligible ? QuantizedBakedSample.Stride : SampleSize);
                    if (bytes > cap)
                        return new BakeResult(null, $"Bake exceeded {cap} bytes at {seconds:F3}s.");

                    var samples = new RenderSample[output.Count];
                    Bounds bounds = default;
                    for (int n = 0; n < samples.Length; n++)
                    {
                        var sample = output[n].Sample;
                        ParticleWorld.TransformSample(ref sample, captureSpace, captureRotation, 1, Color.white);
                        samples[n] = sample;
                        if (sample.Geometry != ParticleGeometry.Billboard)
                            gpuEligible = false;
                        Vector3 margin = Vector3.one * sample.Radius;
                        if (n == 0)
                            bounds = new Bounds(sample.Center, margin * 2);
                        else
                        {
                            bounds.Encapsulate(sample.Center - margin);
                            bounds.Encapsulate(sample.Center + margin);
                        }
                    }
                    if (samples.Length > 0)
                    {
                        if (!hasClipBounds) { clipBounds = bounds; hasClipBounds = true; }
                        else clipBounds.Encapsulate(bounds);
                    }
                    Array.Sort(samples, (a, b) => a.Id.CompareTo(b.Id));
                    frames[i] = new BakedFrame { Time = seconds, Bounds = bounds, Samples = samples };
                }

                // Quantize eligible billboard clips into compact 24 B/particle/frame GPU-resident format
                // with precomputed O(1) NextIndex interpolation links!
                QuantizedBakedFrameDesc[] qFrames = null;
                QuantizedBakedSample[] qSamples = null;
                if (gpuEligible && hasClipBounds)
                    BuildQuantizedGpuClip(frames, ref clipBounds, out qFrames, out qSamples);

                var baked = ScriptableObject.CreateInstance<BakedEffectAsset>();
                baked.name = source.name + " (Baked)";
                baked.SetClip(duration, rate, options.Loop, bytes, profiles, frames,
                    gpuEligible && qSamples != null && qSamples.Length > 0, clipBounds, qFrames, qSamples);
                return new BakeResult(baked, null);
            }
            finally
            {
                if (root != null)
                    Object.DestroyImmediate(root);
                if (preview.IsValid())
                    EditorSceneManager.ClosePreviewScene(preview);
            }
        }

        private static void BuildQuantizedGpuClip(BakedFrame[] frames, ref Bounds clipBounds,
            out QuantizedBakedFrameDesc[] qFrames, out QuantizedBakedSample[] qSamples)
        {
            // Expand zero-extent axes slightly so division is always finite.
            Vector3 size = clipBounds.size;
            size.x = Mathf.Max(0.001f, size.x);
            size.y = Mathf.Max(0.001f, size.y);
            size.z = Mathf.Max(0.001f, size.z);
            clipBounds = new Bounds(clipBounds.center, size);
            Vector3 bMin = clipBounds.min;
            Vector3 invSpan = new Vector3(1f / size.x, 1f / size.y, 1f / size.z);

            qFrames = new QuantizedBakedFrameDesc[frames.Length];
            int total = 0;
            for (int f = 0; f < frames.Length; f++)
            {
                qFrames[f] = new QuantizedBakedFrameDesc { FirstSample = total, SampleCount = frames[f].Samples.Length };
                total += frames[f].Samples.Length;
            }
            qSamples = new QuantizedBakedSample[total];

            for (int f = 0; f < frames.Length; f++)
            {
                var left = frames[f].Samples;
                var right = f + 1 < frames.Length ? frames[f + 1].Samples : Array.Empty<RenderSample>();
                int rightBase = f + 1 < frames.Length ? qFrames[f + 1].FirstSample : 0;
                int leftBase = qFrames[f].FirstSample;
                int nextCursor = 0;

                for (int i = 0; i < left.Length; i++)
                {
                    var s = left[i];
                    while (nextCursor < right.Length && right[nextCursor].Id < s.Id)
                        nextCursor++;
                    int nextIdx = (nextCursor < right.Length && right[nextCursor].Id == s.Id &&
                        right[nextCursor].Geometry == s.Geometry && right[nextCursor].EmitterIndex == s.EmitterIndex)
                        ? rightBase + nextCursor : -1;

                    uint qx = (uint)Mathf.Clamp(Mathf.RoundToInt((s.Start.x - bMin.x) * invSpan.x * 65535f), 0, 65535);
                    uint qy = (uint)Mathf.Clamp(Mathf.RoundToInt((s.Start.y - bMin.y) * invSpan.y * 65535f), 0, 65535);
                    uint qz = (uint)Mathf.Clamp(Mathf.RoundToInt((s.Start.z - bMin.z) * invSpan.z * 65535f), 0, 65535);
                    uint hSize = math.f32tof16(s.Start.w) & 0xFFFFu;

                    qSamples[leftBase + i] = new QuantizedBakedSample
                    {
                        PosXY = qx | (qy << 16),
                        PosZSize = qz | (hSize << 16),
                        ColorRG = SimNoise.PackHalf2(s.Color.x, s.Color.y),
                        ColorBA = SimNoise.PackHalf2(s.Color.z, s.Color.w),
                        RotAge = SimNoise.PackHalf2(s.Extra.x, s.Extra.y),
                        NextIndex = nextIdx
                    };
                }
            }
        }

        private static string ValidateBindings(AnimationClip clip)
        {
            if (clip == null)
                return null;
            var unsupported = new List<string>();
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                if (binding.type == typeof(Transform))
                    continue;
                string property = binding.propertyName;
                if (binding.type == typeof(ParticleBakeParameters) &&
                    (property == nameof(ParticleBakeParameters.RateMultiplier) ||
                     property == nameof(ParticleBakeParameters.SizeMultiplier) ||
                     property == "Tint.r" || property == "Tint.g" || property == "Tint.b" || property == "Tint.a"))
                    continue;
                unsupported.Add(binding.path + ":" + property);
            }
            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                unsupported.Add(binding.path + ":" + binding.propertyName);
            return unsupported.Count == 0 ? null : "Unsupported animation bindings: " + string.Join(", ", unsupported);
        }

        private static Transform EnsureNode(string path, Dictionary<string, Transform> nodes, Transform source)
        {
            if (nodes.TryGetValue(path, out var existing))
                return existing;
            int separator = path.LastIndexOf('/');
            string parentPath = separator >= 0 ? path.Substring(0, separator) : "";
            string name = separator >= 0 ? path.Substring(separator + 1) : path;
            var parent = EnsureNode(parentPath, nodes, source);
            var node = new GameObject(name) { hideFlags = HideFlags.HideAndDontSave }.transform;
            node.SetParent(parent, false);
            var reference = source != null ? source.Find(path) : null;
            if (reference != null)
                CopyLocalTransform(reference, node);
            nodes.Add(path, node);
            return node;
        }

        private static void CopyLocalTransform(Transform source, Transform target)
        {
            target.localPosition = source.localPosition;
            target.localRotation = source.localRotation;
            target.localScale = source.localScale;
        }

        private static ParticleBakeParameters EnsureParameters(Transform target, string path, Transform reference)
        {
            if (target.TryGetComponent<ParticleBakeParameters>(out var result))
                return result;
            var source = reference == null || string.IsNullOrEmpty(path) ? reference : reference.Find(path);
            if (source != null && source.TryGetComponent<ParticleBakeParameters>(out var authored))
            {
                result = target.gameObject.AddComponent<ParticleBakeParameters>();
                result.RateMultiplier = authored.RateMultiplier;
                result.SizeMultiplier = authored.SizeMultiplier;
                result.Tint = authored.Tint;
                return result;
            }
            return target.gameObject.AddComponent<ParticleBakeParameters>();
        }

        private static ParticleEmitterSettings CopyProfile(ParticleEmitterSettings e)
        {
            return new ParticleEmitterSettings
            {
                Name = e.Name, Mesh = e.Mesh, Material = e.Material, SubMesh = e.SubMesh,
                Geometry = e.Geometry, Blend = e.Blend, AdditiveBeforeOit = e.AdditiveBeforeOit,
                Lit = e.Lit, CastShadows = e.CastShadows, SoftDistance = e.SoftDistance,
                TilesX = e.TilesX, TilesY = e.TilesY, Layer = e.Layer, RendererPriority = e.RendererPriority,
                Trail = new ParticleTrailSettings { Material = e.Trail?.Material }
            };
        }
    }
}
