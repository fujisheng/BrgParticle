using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

using BrgParticle;

namespace BrgParticle.Runtime.Simulation
{
    public sealed class EffectValidationReport
    {
        private readonly List<string> errors = new List<string>();
        public IReadOnlyList<string> Errors => errors;
        public bool Valid => errors.Count == 0;
        internal void Add(string message) => errors.Add(message);
        public override string ToString() => string.Join("\n", errors);
    }

    internal struct CurveSample
    {
        public float4 Color;
        public float Size;
        public float Speed;
        public float Angle;
        public float TrailWidth;
        public float4 TrailColor;
    }

    internal struct ExtendedCurveSample
    {
        public float3 VelocityLinear;
        public float3 ForceOverLifetime;
        public float3 Size3D;
        public float3 Rotation3D;
        public float4 ColorBySpeed;
        public float SizeBySpeed;
        public float4 Custom1;
        public float4 Custom2;
    }

    // O(1) Vose Alias Table entry for uniform triangle-area Mesh surface sampling.
    internal readonly struct EmissionTriangle
    {
        public readonly float3 A, B, C, Normal;
        public readonly float Probability;
        public readonly int Alias;

        public EmissionTriangle(float3 a, float3 b, float3 c, float3 normal, float probability, int alias)
        {
            A = a;
            B = b;
            C = c;
            Normal = normal;
            Probability = probability;
            Alias = alias;
        }
    }

    internal sealed class CompiledEmitter
    {
        public readonly ParticleEmitterSettings Settings;
        public readonly CurveSample[] Curves;
        public readonly ExtendedCurveSample[] ExtendedCurves;
        public readonly EmissionTriangle[] Surface;
        public readonly int CurveOffset;
        public readonly Matrix4x4 LocalTransform;
        public readonly float MaxSize, MaxVelocity;
        public readonly bool ConstantTrailWidth, ConstantTrailColor;
        public readonly bool ConstantSize, ConstantColor, ConstantAngle;
        public readonly bool Stationary, FixedWorldRibbon, StaticAppearance;
        public readonly float TrailWidthMultiplier;
        public readonly Color TrailColorMultiplier;
        public readonly float GeometryExtent;
        public readonly SimulationFlags StaticSimFlags;
        public readonly float4 ConstantColorValue;
        public readonly float ConstantSizeValue;
        public readonly float ConstantAngleValue;
        public readonly bool HasExtendedCurves;

        public CompiledEmitter(ParticleEmitterSettings settings, CurveSample[] curves,
            ExtendedCurveSample[] extendedCurves, EmissionTriangle[] surface, int offset)
        {
            Settings = settings;
            Curves = curves;
            ExtendedCurves = extendedCurves;
            HasExtendedCurves = extendedCurves != null;
            Surface = surface;
            CurveOffset = offset;
            LocalTransform = Matrix4x4.TRS(settings.Offset, Quaternion.Euler(settings.Rotation), Vector3.one);
            GeometryExtent = settings.Geometry == ParticleGeometry.Mesh && settings.Mesh != null
                ? settings.Mesh.bounds.extents.magnitude + settings.Mesh.bounds.center.magnitude
                : settings.Stretch;

            float3 effectiveForce = (float3)settings.Force + (float3)Physics.gravity * settings.GravityModifier;
            Stationary = settings.Speed.x == 0 && settings.Speed.y == 0 && settings.Noise == 0 &&
                math.all(effectiveForce == 0) && settings.Collision == ParticleCollision.Disabled &&
                !settings.UseVelocityOverLifetimeModule && !settings.UseForceOverLifetime &&
                !settings.UseInheritVelocity;

            ConstantSize = IsConstant(settings.SizeOverLifetime) && !settings.Use3DSizeOverLifetime && !settings.UseSizeBySpeed;
            ConstantColor = IsConstant(settings.ColorOverLifetime) && !settings.UseColorBySpeed;
            ConstantAngle = IsConstant(settings.RotationOverLifetime) && !settings.Use3DRotationOverLifetime &&
                            !(settings.UseAngularVelocity && curves[0].Angle != 0);
            ConstantColorValue = curves[0].Color;
            ConstantSizeValue = math.max(0f, curves[0].Size);
            ConstantAngleValue = curves[0].Angle;
            StaticAppearance = Stationary && ConstantSize && ConstantColor && ConstantAngle &&
                               settings.TilesX * settings.TilesY <= 1 &&
                               !settings.UseCustomData1 && !settings.UseCustomData2;

            SimulationFlags simFlags = SimulationFlags.None;
            if (Stationary) simFlags |= SimulationFlags.Stationary;
            if (settings.UseVelocityOverLifetimeModule) simFlags |= SimulationFlags.VelocityOverLifetime;
            if (settings.VelocitySpace == ParticleSpace.World && settings.Space != ParticleSpace.World)
                simFlags |= SimulationFlags.VelocityWorldSpace;
            if (settings.UseLimitVelocity) simFlags |= SimulationFlags.LimitVelocity;
            if (settings.UseSeparateLimitAxes) simFlags |= SimulationFlags.SeparateLimitAxes;
            if (settings.UseForceOverLifetime) simFlags |= SimulationFlags.ForceOverLifetime;
            if (settings.ForceSpace == ParticleSpace.World && settings.Space != ParticleSpace.World)
                simFlags |= SimulationFlags.ForceWorldSpace;
            if (settings.UseAngularVelocity) simFlags |= SimulationFlags.AngularVelocity;
            if (settings.Use3DRotationOverLifetime) simFlags |= SimulationFlags.Rotation3D;
            if (settings.NoiseCurl) simFlags |= SimulationFlags.NoiseCurl;
            if (settings.KillOnCollide) simFlags |= SimulationFlags.KillOnCollide;
            StaticSimFlags = simFlags;

            foreach (var sample in curves)
            {
                MaxSize = math.max(MaxSize, sample.Size);
                MaxVelocity = math.max(MaxVelocity, sample.Speed);
            }
            if (settings.Use3DSizeOverLifetime && extendedCurves != null)
            {
                foreach (var ext in extendedCurves)
                    MaxSize = math.max(MaxSize, math.cmax(math.abs(ext.Size3D)));
            }
            if (settings.Trail != null && settings.Trail.Mode != ParticleTrailMode.Off)
            {
                ConstantTrailWidth = IsConstant(settings.Trail.WidthOverLength);
                ConstantTrailColor = IsConstant(settings.Trail.ColorOverLength);
                if (ConstantTrailWidth)
                    TrailWidthMultiplier = settings.Trail.WidthOverLength?.Evaluate(1) ?? 1;
                if (ConstantTrailColor)
                    TrailColorMultiplier = settings.Trail.ColorOverLength?.Evaluate(0) ?? Color.white;
                if (settings.Trail.Mode == ParticleTrailMode.Ribbon && settings.Trail.WorldSpace &&
                    settings.Space == ParticleSpace.World && Stationary)
                {
                    float4 birthColor = (Vector4)(settings.ColorOverLifetime?.Evaluate(0) ?? Color.white);
                    FixedWorldRibbon = true;
                    foreach (var sample in curves)
                        FixedWorldRibbon &= math.all(sample.Color == birthColor);
                }
            }
        }

        private static bool IsConstant(AnimationCurve curve)
        {
            if (curve == null)
                return true;
            var keys = curve.keys;
            for (int i = 1; i < keys.Length; i++)
                if (!keys[i].value.Equals(keys[0].value) || keys[i - 1].outTangent != 0 || keys[i].inTangent != 0)
                    return false;
            return true;
        }

        private static bool IsConstant(Gradient gradient)
        {
            if (gradient == null)
                return true;
            var colors = gradient.colorKeys;
            for (int i = 1; i < colors.Length; i++)
                if (!colors[i].color.Equals(colors[0].color))
                    return false;
            var alphas = gradient.alphaKeys;
            for (int i = 1; i < alphas.Length; i++)
                if (!alphas[i].alpha.Equals(alphas[0].alpha))
                    return false;
            return true;
        }
    }

    public sealed class CompiledEffect
    {
        internal readonly CompiledEmitter[] Emitters;
        internal CompiledEffect(CompiledEmitter[] emitters) => Emitters = emitters;
        public int EmitterCount => Emitters.Length;
    }

    public static class EffectCompiler
    {
        internal const int Samples = 64;

        public static bool TryCompile(ParticleEffectAsset source, out CompiledEffect effect, out EffectValidationReport report)
        {
            return TryCompile(source, 0, out effect, out report);
        }

        internal static bool TryCompile(ParticleEffectAsset source, int initialOffset,
            out CompiledEffect effect, out EffectValidationReport report)
        {
            report = new EffectValidationReport();
            effect = null;
            if (source == null || source.Version != ParticleEffectAsset.CurrentVersion ||
                source.Emitters == null || source.Emitters.Length < 1 || source.Emitters.Length > 256)
            {
                report.Add("An effect requires a supported version and 1–256 emitters.");
                return false;
            }

            var emitters = new CompiledEmitter[source.Emitters.Length];
            int offset = initialOffset;
            for (int index = 0; index < emitters.Length; index++)
            {
                var emitter = source.Emitters[index];
                if (emitter == null)
                {
                    report.Add($"Emitters[{index}] is missing.");
                    continue;
                }
                int previousErrors = report.Errors.Count;
                Validate(emitter, index, emitters.Length, report);
                var triangles = emitter.Shape == EmissionShape.MeshSurface ? BuildAliasTable(emitter.EmissionMesh) : Array.Empty<EmissionTriangle>();
                if (emitter.Shape == EmissionShape.MeshSurface && triangles.Length == 0)
                    report.Add($"Emitters[{index}].EmissionMesh needs readable, nondegenerate triangles.");

                bool needsExtended = emitter.UseVelocityOverLifetimeModule || emitter.UseForceOverLifetime ||
                    emitter.Use3DSizeOverLifetime || emitter.Use3DRotationOverLifetime ||
                    emitter.UseColorBySpeed || emitter.UseSizeBySpeed ||
                    emitter.UseCustomData1 || emitter.UseCustomData2;

                var samples = new CurveSample[Samples];
                var extended = needsExtended ? new ExtendedCurveSample[Samples] : null;
                for (int i = 0; i < samples.Length; i++)
                {
                    float time = i / (float)(samples.Length - 1);
                    var color = emitter.ColorOverLifetime?.Evaluate(time) ?? Color.white;
                    var trailColor = emitter.Trail?.ColorOverLength?.Evaluate(time) ?? Color.white;
                    samples[i] = new CurveSample
                    {
                        Color = new float4(color.r, color.g, color.b, color.a),
                        Size = emitter.SizeOverLifetime?.Evaluate(time) ?? 1,
                        Speed = emitter.VelocityOverLifetime?.Evaluate(time) ?? 1,
                        Angle = math.radians(emitter.RotationOverLifetime?.Evaluate(time) ?? 0),
                        TrailWidth = emitter.Trail?.WidthOverLength?.Evaluate(1 - time) ?? 1,
                        TrailColor = new float4(trailColor.r, trailColor.g, trailColor.b, trailColor.a)
                    };
                    if (!math.all(math.isfinite(samples[i].Color)) ||
                        !math.all(math.isfinite(new float3(samples[i].Size, samples[i].Speed, samples[i].Angle))))
                    {
                        report.Add($"Emitters[{index}] has a non-finite lifetime curve.");
                        break;
                    }
                    if (needsExtended)
                    {
                        var speedColor = emitter.ColorBySpeed?.Evaluate(time) ?? Color.white;
                        extended[i] = new ExtendedCurveSample
                        {
                            VelocityLinear = new float3(
                                emitter.VelocityLinearX?.Evaluate(time) ?? 0,
                                emitter.VelocityLinearY?.Evaluate(time) ?? 0,
                                emitter.VelocityLinearZ?.Evaluate(time) ?? 0),
                            ForceOverLifetime = new float3(
                                emitter.ForceCurveX?.Evaluate(time) ?? 0,
                                emitter.ForceCurveY?.Evaluate(time) ?? 0,
                                emitter.ForceCurveZ?.Evaluate(time) ?? 0),
                            Size3D = new float3(
                                emitter.SizeOverLifetimeX?.Evaluate(time) ?? 1,
                                emitter.SizeOverLifetimeY?.Evaluate(time) ?? 1,
                                emitter.SizeOverLifetimeZ?.Evaluate(time) ?? 1),
                            Rotation3D = new float3(
                                math.radians(emitter.RotationOverLifetimeX?.Evaluate(time) ?? 0),
                                math.radians(emitter.RotationOverLifetimeY?.Evaluate(time) ?? 0),
                                math.radians(emitter.RotationOverLifetimeZ?.Evaluate(time) ?? 0)),
                            ColorBySpeed = new float4(speedColor.r, speedColor.g, speedColor.b, speedColor.a),
                            SizeBySpeed = emitter.SizeBySpeed?.Evaluate(time) ?? 1,
                            Custom1 = new float4(
                                emitter.Custom1X?.Evaluate(time) ?? 0,
                                emitter.Custom1Y?.Evaluate(time) ?? 0,
                                emitter.Custom1Z?.Evaluate(time) ?? 0,
                                emitter.Custom1W?.Evaluate(time) ?? 0),
                            Custom2 = new float4(
                                emitter.Custom2X?.Evaluate(time) ?? 0,
                                emitter.Custom2Y?.Evaluate(time) ?? 0,
                                emitter.Custom2Z?.Evaluate(time) ?? 0,
                                emitter.Custom2W?.Evaluate(time) ?? 0)
                        };
                    }
                }
                if (report.Errors.Count == previousErrors)
                {
                    emitters[index] = new CompiledEmitter(emitter.Snapshot(), samples, extended, triangles, offset);
                    offset += Samples;
                }
            }

            if (report.Valid)
            {
                var marks = new byte[emitters.Length];
                for (int i = 0; i < emitters.Length; i++)
                {
                    if (Visit(i, emitters, marks))
                        continue;
                    report.Add($"Emitters[{i}].SubEmitters reaches a cycle.");
                    break;
                }
            }

            if (!report.Valid)
                return false;
            effect = new CompiledEffect(emitters);
            return true;
        }

        private static void Validate(ParticleEmitterSettings e, int index, int count, EffectValidationReport report)
        {
            string name = $"Emitters[{index}]";
            if (!Finite(e.Duration) || e.Duration <= 0 || !Finite(e.StartDelay) || e.StartDelay < 0 ||
                !Finite(e.Rate) || e.Rate < 0 || !Finite(e.RateOverDistance) || e.RateOverDistance < 0 ||
                e.MaxParticles < 1 || !PositiveRange(e.Lifetime) || !PositiveRange(e.Size) ||
                !Finite(e.Speed) || e.Speed.x > e.Speed.y || !Finite(e.Angle) || e.Angle.x > e.Angle.y ||
                !Finite(e.Offset) || !Finite(e.Rotation) || !Finite(e.Force) || !Finite(e.GravityModifier) ||
                !Finite(e.ShapeSize) || !Finite(e.Axis) || !Finite(e.Drag) || e.Drag < 0 ||
                !Finite(e.Noise) || e.Noise < 0 || !Finite(e.ConeAngle) ||
                !Finite(e.CollisionCenter) || !Finite(e.CollisionSize) || !Finite(e.Bounce) ||
                !Finite(e.Stretch) || !Finite(e.SoftDistance) || !Finite(e.PivotOffset) ||
                !math.all(math.isfinite(new float4(e.StartColor.r, e.StartColor.g, e.StartColor.b, e.StartColor.a))))
                report.Add($"{name} has invalid simulation or appearance parameters.");
            if (e.Geometry == ParticleGeometry.Trail || e.Geometry == ParticleGeometry.Mesh &&
                (e.Mesh == null || e.SubMesh < 0 || e.SubMesh >= e.Mesh.subMeshCount))
                report.Add($"{name}.Geometry requires a valid particle primitive or mesh and submesh.");
            if (e.TilesX < 1 || e.TilesX > 256 || e.TilesY < 1 || e.TilesY > 256 || e.Layer < 0 || e.Layer > 31)
                report.Add($"{name} has invalid tile or layer settings.");
            foreach (var burst in e.Bursts ?? Array.Empty<ParticleBurst>())
                if (!Finite(burst.Time) || burst.Time < 0 || burst.Time >= e.Duration || burst.Count < 1)
                    report.Add($"{name}.Bursts must fall within the duration and have positive counts.");
            foreach (var child in e.SubEmitters ?? Array.Empty<SubEmitter>())
                if ((uint)child.EmitterIndex >= count || child.Count < 1)
                    report.Add($"{name}.SubEmitters contains an invalid target or count.");
            var trail = e.Trail;
            if (trail != null && trail.Mode != ParticleTrailMode.Off &&
                (!Finite(trail.Lifetime) || trail.Lifetime <= 0 || !Finite(trail.Width) || trail.Width < 0 ||
                 !Finite(trail.MinDistance) || trail.MinDistance <= 0 || !Finite(trail.MaxSampleInterval) ||
                 trail.MaxSampleInterval <= 0 || !Finite(trail.BreakDistance) || trail.BreakDistance <= 0 ||
                 !Finite(trail.Axis) || !Finite(trail.MiterLimit) || !Finite(trail.TileLength) || trail.TileLength <= 0 ||
                 trail.RibbonCount < 1 || trail.RibbonCount > 64))
                report.Add($"{name}.Trail has invalid sampling or geometry parameters.");
        }

        private static bool Visit(int index, CompiledEmitter[] emitters, byte[] marks)
        {
            if (marks[index] != 0)
                return marks[index] == 2;
            marks[index] = 1;
            foreach (var child in emitters[index].Settings.SubEmitters ?? Array.Empty<SubEmitter>())
                if (!Visit(child.EmitterIndex, emitters, marks))
                    return false;
            marks[index] = 2;
            return true;
        }

        // Vose Alias Method: O(N) build at compile time, O(1) exact area-weighted sampling at emit time.
        private static EmissionTriangle[] BuildAliasTable(Mesh mesh)
        {
            if (mesh == null || !mesh.isReadable)
                return Array.Empty<EmissionTriangle>();
            var vertices = mesh.vertices;
            var rawA = new List<float3>();
            var rawB = new List<float3>();
            var rawC = new List<float3>();
            var rawN = new List<float3>();
            var areas = new List<float>();
            double totalArea = 0;

            for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
            {
                if (mesh.GetTopology(submesh) != MeshTopology.Triangles)
                    continue;
                int[] indices = mesh.GetTriangles(submesh);
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    float3 a = vertices[indices[i]], b = vertices[indices[i + 1]], c = vertices[indices[i + 2]];
                    float3 cross = math.cross(b - a, c - a);
                    float len = math.length(cross);
                    float triArea = len * .5f;
                    if (!Finite(triArea) || triArea <= 1e-7f)
                        continue;
                    rawA.Add(a);
                    rawB.Add(b);
                    rawC.Add(c);
                    rawN.Add(cross / len);
                    areas.Add(triArea);
                    totalArea += triArea;
                }
            }

            int n = areas.Count;
            if (n == 0)
                return Array.Empty<EmissionTriangle>();

            var prob = new float[n];
            var alias = new int[n];
            var small = new Stack<int>(n);
            var large = new Stack<int>(n);
            double scale = n / totalArea;
            for (int i = 0; i < n; i++)
            {
                prob[i] = (float)(areas[i] * scale);
                if (prob[i] < 1f) small.Push(i);
                else large.Push(i);
            }
            while (small.Count > 0 && large.Count > 0)
            {
                int l = small.Pop();
                int g = large.Pop();
                alias[l] = g;
                prob[g] = (prob[g] + prob[l]) - 1f;
                if (prob[g] < 1f) small.Push(g);
                else large.Push(g);
            }
            while (large.Count > 0) prob[large.Pop()] = 1f;
            while (small.Count > 0) prob[small.Pop()] = 1f;

            var table = new EmissionTriangle[n];
            for (int i = 0; i < n; i++)
                table[i] = new EmissionTriangle(rawA[i], rawB[i], rawC[i], rawN[i], prob[i], alias[i]);
            return table;
        }

        private static bool Finite(float value) => math.isfinite(value);
        private static bool Finite(Vector2 value) => math.all(math.isfinite((float2)value));
        private static bool Finite(Vector3 value) => math.all(math.isfinite((float3)value));
        private static bool PositiveRange(Vector2 value) => Finite(value) && value.x >= 0.0001f && value.y >= value.x;
    }
}
