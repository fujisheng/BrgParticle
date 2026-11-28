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
        public float SizeMax;
        public float4 ColorMax;
        public float AngleMax;
        public float3 Rotation3DMax;
        public float3 VelocityOrbital;
        public float SpeedLimit;
        public float LimitDrag;
        public float FlipbookFrame;
    }

    internal struct EmitterCurveSample
    {
        public float RateOverTime;
        public float StartSize;
        public float StartSpeed;
        public float StartLifetime;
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
        public readonly float4[] StartColorTable;
        public readonly EmitterCurveSample[] EmitterCurves;
        public readonly EmissionTriangle[] Surface;
        public readonly int CurveOffset;
        public readonly Matrix4x4 LocalTransform;
        public readonly Matrix4x4 ShapeTransform;
        public readonly float MaxSize, MaxVelocity;
        public readonly bool ConstantTrailWidth, ConstantTrailColor, HasTrailColorOverLifetime;
        public readonly bool ConstantSize, ConstantColor, ConstantAngle, ConstantSpeed;
        public readonly bool HasShapeTransform, Stationary, FixedWorldRibbon, StaticAppearance;
        public readonly float TrailWidthMultiplier;
        public readonly Color TrailColorMultiplier;
        public readonly float GeometryExtent;
        public readonly SimulationFlags StaticSimFlags;
        public readonly uint StaticPackFlags;
        public readonly float4 ConstantColorValue;
        public readonly float ConstantSizeValue;
        public readonly float ConstantAngleValue;
        public readonly float ConstantSpeedValue;
        public readonly bool HasExtendedCurves;
        public bool HasStartColorTable => StartColorTable != null;
        public bool HasEmitterCurves => EmitterCurves != null;

        public CompiledEmitter(ParticleEmitterSettings settings, CurveSample[] curves,
            ExtendedCurveSample[] extendedCurves, EmissionTriangle[] surface, int offset,
            float4[] startColorTable = null, EmitterCurveSample[] emitterCurves = null)
        {
            Settings = settings;
            Curves = curves;
            ExtendedCurves = extendedCurves;
            StartColorTable = startColorTable;
            EmitterCurves = emitterCurves;
            HasExtendedCurves = extendedCurves != null;
            Surface = surface;
            CurveOffset = offset;
            LocalTransform = Matrix4x4.TRS(settings.Offset, Quaternion.Euler(settings.Rotation), Vector3.one);
            var shapeBasis = settings.ShapeZForward ? Quaternion.Euler(90f, 0f, 0f) : Quaternion.identity;
            var shapeScale = settings.ShapeScale == Vector3.zero ? Vector3.one : settings.ShapeScale;
            ShapeTransform = Matrix4x4.TRS(settings.ShapeOffset, Quaternion.Euler(settings.ShapeRotation), shapeScale) *
                Matrix4x4.Rotate(shapeBasis);
            HasShapeTransform = settings.ShapeOffset != Vector3.zero || settings.ShapeRotation != Vector3.zero ||
                settings.ShapeZForward || settings.ShapeScale != Vector3.one;
            GeometryExtent = settings.Geometry == ParticleGeometry.Mesh && settings.Mesh != null
                ? settings.Mesh.bounds.extents.magnitude + settings.Mesh.bounds.center.magnitude
                : settings.Stretch;

            float3 effectiveForce = (float3)settings.Force + (float3)Physics.gravity * settings.GravityModifier;
            float3 effectiveForceMax = (float3)settings.Force + (float3)Physics.gravity * (settings.UseRandomGravityModifier ? settings.GravityModifierMax : settings.GravityModifier);
            Stationary = settings.Speed.x == 0 && settings.Speed.y == 0 && settings.Noise == 0 &&
                math.all(effectiveForce == 0) && math.all(effectiveForceMax == 0) && settings.Collision == ParticleCollision.Disabled &&
                !settings.UseVelocityOverLifetimeModule && !settings.UseForceOverLifetime &&
                !settings.UseInheritVelocity && !settings.UseAngularVelocity &&
                !settings.UseRandomRotationOverLifetime &&
                !settings.Use3DRotationOverLifetime && !settings.UseRandom3DRotationOverLifetime;

            ConstantSize = IsConstant(settings.SizeOverLifetime) && !settings.Use3DSizeOverLifetime &&
                !settings.UseSizeBySpeed && !settings.UseRandomSizeOverLifetime;
            ConstantColor = IsConstant(settings.ColorOverLifetime) && !settings.UseColorBySpeed &&
                !settings.UseRandomColorOverLifetime;
            ConstantAngle = IsConstant(settings.RotationOverLifetime) && !settings.Use3DRotationOverLifetime &&
                !settings.UseRandomRotationOverLifetime && !settings.UseRandom3DRotationOverLifetime &&
                !(settings.UseAngularVelocity && curves[0].Angle != 0);
            ConstantSpeed = IsConstant(settings.VelocityOverLifetime);
            ConstantColorValue = curves[0].Color;
            ConstantSizeValue = math.max(0f, curves[0].Size);
            ConstantAngleValue = curves[0].Angle;
            ConstantSpeedValue = math.max(0f, curves[0].Speed);
            StaticAppearance = Stationary && ConstantSize && ConstantColor && ConstantAngle &&
                               !settings.UseAngularVelocity && !settings.Use3DRotationOverLifetime &&
                               !settings.UseRandomRotationOverLifetime && !settings.UseRandom3DRotationOverLifetime &&
                               settings.TilesX * settings.TilesY <= 1 &&
                               !settings.FlipbookUseFrameCurve && !settings.FlipbookStaticRandomFrame &&
                               !settings.FlipbookRandomRow && !settings.UseStartColorGradient &&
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
            if (settings.DragMultiplyBySize) simFlags |= SimulationFlags.DragBySize;
            if (settings.DragMultiplyByVelocity) simFlags |= SimulationFlags.DragByVelocity;
            if (settings.UseRandomRotationOverLifetime) simFlags |= SimulationFlags.RandomRotation;
            if (settings.UseRandom3DRotationOverLifetime) simFlags |= SimulationFlags.RandomRotation3D;
            if (settings.UseVelocityOverLifetimeModule && settings.UseVelocityOrbitalCurves)
                simFlags |= SimulationFlags.VelocityOrbitalCurves;
            if (settings.UseLimitVelocity && settings.UseLimitVelocityCurve)
                simFlags |= SimulationFlags.LimitVelocityCurve;
            if (!ConstantSpeed || settings.UseAngularVelocity || settings.DragMultiplyBySize)
                simFlags |= SimulationFlags.NeedsSimCurve;
            if (ConstantSpeed && Math.Abs(ConstantSpeedValue - 1f) <= 1e-5f)
                simFlags |= SimulationFlags.ConstantUnitSpeed;
            StaticSimFlags = simFlags;

            // Precompute static PackFlags bitmask matching ParticleWorld.PackFlags (eliminates 22 branches/emitter/frame).
            uint pf = 0u;
            if (settings.UseAngularVelocity) pf |= 1u << 0;
            if (settings.Geometry == ParticleGeometry.Mesh || settings.Use3DStartSize || settings.Use3DSizeOverLifetime) pf |= 1u << 1;
            if (settings.UseColorBySpeed) pf |= 1u << 2;
            if (settings.UseSizeBySpeed) pf |= 1u << 3;
            if (settings.UseCustomData1) pf |= 1u << 4;
            if (settings.UseCustomData2) pf |= 1u << 5;
            if (settings.TilesX * settings.TilesY > 1) pf |= 1u << 6;
            if (settings.FlipbookFps > 0) pf |= 1u << 7;
            if (settings.FlipbookSingleRow) pf |= 1u << 8;
            if (Math.Abs(settings.StretchLengthScale - 1f) > 1e-4f || (settings.Geometry == ParticleGeometry.VelocityBillboard && (settings.Use3DStartSize || settings.Use3DSizeOverLifetime)))
                pf |= 1u << 9;
            if (settings.Use3DSizeOverLifetime) pf |= 1u << 10;
            if (settings.Space == ParticleSpace.World) pf |= 1u << 11;
            if (ConstantColor && ConstantSize && ConstantAngle) pf |= 1u << 12;
            if (settings.UseVelocityOverLifetimeModule || settings.Noise > 0f) pf |= 1u << 14;
            if (settings.UseRandomSizeOverLifetime) pf |= 1u << 15;
            if (settings.UseRandomColorOverLifetime) pf |= 1u << 16;
            if (settings.UseRandomRotationOverLifetime) pf |= 1u << 17;
            if (settings.FlipRotation > 0f || settings.FlipAxes != Vector3.zero) pf |= 1u << 18;
            if (settings.FlipbookRandomRow) pf |= 1u << 19;
            if (settings.FlipbookUseFrameCurve) pf |= 1u << 20;
            if (settings.FlipbookStaticRandomFrame) pf |= 1u << 21;
            const uint complexBillboardMask = (1u << 2) | (1u << 3) | (1u << 4) | (1u << 5) | (1u << 6) |
                (1u << 1) | (1u << 15) | (1u << 16) | (1u << 17) | (1u << 18) | (1u << 19) | (1u << 20) | (1u << 21);
            if (settings.Geometry == ParticleGeometry.Billboard &&
                (settings.RenderAlignment == ParticleRenderAlignment.Auto || settings.RenderAlignment == ParticleRenderAlignment.View) &&
                (pf & complexBillboardMask) == 0u)
                pf |= 1u << 13; // SimpleBillboard
            if (settings.Use3DSizeOverLifetime || settings.UseColorBySpeed || settings.UseSizeBySpeed ||
                settings.UseCustomData1 || settings.UseCustomData2 || settings.UseRandomSizeOverLifetime ||
                settings.UseRandomColorOverLifetime || settings.UseRandomRotationOverLifetime || settings.FlipbookUseFrameCurve)
                pf |= 1u << 23; // NeedsPackExtended
            StaticPackFlags = pf;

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
                HasTrailColorOverLifetime = HasNonWhiteGradient(settings.Trail.ColorOverLifetime);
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

        private static bool HasNonWhiteGradient(Gradient g)
        {
            if (g == null)
                return false;
            var ck = g.colorKeys;
            for (int i = 0; i < ck.Length; i++)
                if (ck[i].color != Color.white)
                    return true;
            var ak = g.alphaKeys;
            for (int i = 0; i < ak.Length; i++)
                if (!Mathf.Approximately(ak[i].alpha, 1f))
                    return true;
            return false;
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
        internal const int StartColorSamples = 32;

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
                    emitter.UseCustomData1 || emitter.UseCustomData2 ||
                    emitter.UseRandomSizeOverLifetime || emitter.UseRandomColorOverLifetime ||
                    emitter.UseRandomRotationOverLifetime || emitter.UseRandom3DRotationOverLifetime ||
                    emitter.UseVelocityOrbitalCurves || emitter.UseLimitVelocityCurve || emitter.FlipbookUseFrameCurve;
                bool needsEmitterCurves = emitter.UseRateOverTimeCurve || emitter.UseStartSizeCurve ||
                    emitter.UseStartSpeedCurve || emitter.UseStartLifetimeCurve;

                var samples = new CurveSample[Samples];
                var extended = needsExtended ? new ExtendedCurveSample[Samples] : null;
                var emitterCurves = needsEmitterCurves ? new EmitterCurveSample[Samples] : null;
                float4[] startColorTable = null;
                if (emitter.UseStartColorGradient)
                {
                    startColorTable = new float4[StartColorSamples];
                    for (int i = 0; i < StartColorSamples; i++)
                    {
                        float gt = i / (float)(StartColorSamples - 1);
                        var gc = emitter.StartColorGradient?.Evaluate(gt) ?? Color.white;
                        startColorTable[i] = new float4(gc.r, gc.g, gc.b, gc.a);
                    }
                }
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
                    if (needsEmitterCurves)
                    {
                        emitterCurves[i] = new EmitterCurveSample
                        {
                            RateOverTime = emitter.RateOverTimeCurve?.Evaluate(time) ?? 1f,
                            StartSize = emitter.StartSizeCurve?.Evaluate(time) ?? 1f,
                            StartSpeed = emitter.StartSpeedCurve?.Evaluate(time) ?? 1f,
                            StartLifetime = emitter.StartLifetimeCurve?.Evaluate(time) ?? 1f
                        };
                    }
                    if (needsExtended)
                    {
                        var speedColor = emitter.ColorBySpeed?.Evaluate(time) ?? Color.white;
                        var colorMax = emitter.ColorOverLifetimeMax?.Evaluate(time) ?? color;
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
                                emitter.Custom2W?.Evaluate(time) ?? 0),
                            SizeMax = emitter.SizeOverLifetimeMax?.Evaluate(time) ?? samples[i].Size,
                            ColorMax = new float4(colorMax.r, colorMax.g, colorMax.b, colorMax.a),
                            AngleMax = math.radians(emitter.RotationOverLifetimeMax?.Evaluate(time) ?? 0),
                            Rotation3DMax = new float3(
                                math.radians(emitter.RotationOverLifetimeXMax?.Evaluate(time) ?? 0),
                                math.radians(emitter.RotationOverLifetimeYMax?.Evaluate(time) ?? 0),
                                math.radians(emitter.RotationOverLifetimeZMax?.Evaluate(time) ?? 0)),
                            VelocityOrbital = new float3(
                                emitter.VelocityOrbitalX?.Evaluate(time) ?? 0,
                                emitter.VelocityOrbitalY?.Evaluate(time) ?? 0,
                                emitter.VelocityOrbitalZ?.Evaluate(time) ?? 0),
                            SpeedLimit = emitter.SpeedLimitCurve?.Evaluate(time) ?? emitter.SpeedLimit,
                            LimitDrag = emitter.LimitDragCurve?.Evaluate(time) ?? emitter.Drag,
                            FlipbookFrame = emitter.FlipbookFrameOverTime?.Evaluate(time) ?? time
                        };
                    }
                }
                if (report.Errors.Count == previousErrors)
                {
                    emitters[index] = new CompiledEmitter(emitter.Snapshot(), samples, extended, triangles, offset, startColorTable, emitterCurves);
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
                !Finite(e.SimulationSpeed) || e.SimulationSpeed < 0 ||
                !Finite(e.Rate) || e.Rate < 0 || !Finite(e.RateOverDistance) || e.RateOverDistance < 0 ||
                e.MaxParticles < 1 || !PositiveRange(e.Lifetime) || !PositiveRange(e.Size) ||
                !Finite(e.Speed) || e.Speed.x > e.Speed.y || !Finite(e.Angle) || e.Angle.x > e.Angle.y ||
                !Finite(e.Offset) || !Finite(e.Rotation) || !Finite(e.ShapeOffset) || !Finite(e.ShapeRotation) || !Finite(e.ShapeScale) ||
                !Finite(e.Force) || !Finite(e.GravityModifier) || !Finite(e.GravityModifierMax) ||
                !Finite(e.ShapeSphericalDirection) || !Finite(e.ShapeRandomPosition) || !Finite(e.ShapeRadiusThickness) || !Finite(e.ShapeArcSpread) ||
                !Finite(e.FlipRotation) || !Finite(e.FlipAxes) || !Finite(e.VelocityOrbitalOffset) ||
                !Finite(e.ShapeSize) || !Finite(e.Axis) || !Finite(e.Drag) || e.Drag < 0 ||
                !Finite(e.SpeedLimit) || e.SpeedLimit < 0 || !Finite(e.SpeedLimit3D) ||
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
                if ((uint)child.EmitterIndex >= count || child.Count < 0 ||
                    (child.Count == 0 && child.Event != ParticleEventType.Birth))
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
