using System;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

using BrgParticle.Runtime.Simulation;
using BrgParticle.Runtime.Rendering;
using BrgParticle.Runtime.Compute;
using BrgParticle.Runtime.Urp;

namespace BrgParticle
{
    public sealed partial class ParticleWorld
    {
        private ComputeParticleSimulator compute;
        private int computeEffects;

        internal bool TryReadGpuTrailTriangles(Camera camera, out long triangles)
        {
            triangles = 0;
            return renderer != null && renderer.TryReadGpuTrailTriangles(camera, out triangles);
        }

        partial void TryCompute(EffectInstance effect, ref bool started)
        {
            if (!rendering || effect.Backend == ParticleBackend.Burst || !ComputeParticleSimulator.Supported ||
                GraphicsSettings.currentRenderPipeline == null || ParticleEventRaised != null)
                return;
            bool automatic = effect.Backend == ParticleBackend.Automatic;
            bool linked = false;
            for (int i = 0; i < effect.EmitterCount; i++)
            {
                var subs = effect.Emitters[i].Settings.SubEmitters;
                if (subs != null && subs.Length > 0)
                {
                    linked = true;
                    for (int s = 0; s < subs.Length; s++)
                    {
                        if (subs[s].Event != ParticleEventType.Birth)
                            continue;
                        var ts = effect.Emitters[subs[s].EmitterIndex].Settings;
                        if (ts.Rate > 0f || ts.RateOverDistance > 0f || ts.UseRateOverTimeCurve)
                            return;
                    }
                }
            }

            for (int i = 0; i < effect.EmitterCount; i++)
            {
                var e = effect.Emitters[i].Settings;
                // Route emitters using CPU-only modules (scene physics, 3D transforms, custom curves, orbital/limit velocity, random start color, rate over distance) to Burst!
                if (linked && e.Space != ParticleSpace.World || e.Collision == ParticleCollision.Scene || e.Prewarm ||
                    e.Shape == EmissionShape.MeshSurface || e.CastShadows || e.Blend == ParticleBlend.SceneSortedAlpha ||
                    e.Blend == ParticleBlend.WeightedOit && (!ParticleRendererFeature.HasFeature || !ParticleRendererFeature.WeightedSupported) ||
                    e.Blend == ParticleBlend.DepthBuckets ||
                    e.Trail != null && e.Trail.Mode != ParticleTrailMode.Off && (e.Trail.Mode != ParticleTrailMode.Particle || !e.Trail.WorldSpace) ||
                    e.SubEmitters != null && e.SubEmitters.Length > ComputeParticleSimulator.LinksPerEmitter ||
                    e.Needs3DTransform || e.UseVelocityOverLifetimeModule || e.UseLimitVelocity ||
                    e.UseForceOverLifetime || e.UseInheritVelocity || e.UseColorBySpeed || e.UseSizeBySpeed ||
                    e.UseCustomData1 || e.UseCustomData2 || e.UseRandomStartColor || e.RateOverDistance > 0 ||
                    e.ShapeOffset != Vector3.zero || e.ShapeRotation != Vector3.zero ||
                    e.ShapeScale != Vector3.one || e.ShapeZForward || e.ShapeSphericalDirection > 0f || e.ShapeRandomPosition > 0f ||
                    e.FlipRotation > 0f || e.FlipAxes != Vector3.zero || e.DragMultiplyBySize || e.DragMultiplyByVelocity ||
                    e.UseRandomGravityModifier || e.UseRandomSizeOverLifetime || e.UseRandomRotationOverLifetime ||
                    e.UseRandom3DRotationOverLifetime || e.UseRandomColorOverLifetime ||
                    !Mathf.Approximately(e.SimulationSpeed, 1f) || e.UseStartColorGradient ||
                    e.UseRateOverTimeCurve || e.UseStartSizeCurve || e.UseStartSpeedCurve || e.UseStartLifetimeCurve ||
                    e.UseVelocityOrbitalCurves || e.UseLimitVelocityCurve ||
                    e.FlipbookRandomRow || e.FlipbookUseFrameCurve || e.FlipbookStaticRandomFrame ||
                    e.Shape == EmissionShape.Rectangle || e.Shape == EmissionShape.BoxEdge ||
                    e.ShapeArcMode != ShapeArcMode.Random || Mathf.Abs(e.ShapeRadiusThickness - 1f) > 1e-4f ||
                    (e.RenderAlignment != ParticleRenderAlignment.Auto && e.RenderAlignment != ParticleRenderAlignment.View) ||
                    e.Blend == ParticleBlend.Opaque || !e.RenderParticles ||
                    (e.Trail != null && e.Trail.Mode != ParticleTrailMode.Off && (e.Trail.SizeAffectsWidth || !e.Trail.InheritParticleColor)) ||
                    (e.Geometry == ParticleGeometry.Mesh && e.Space == ParticleSpace.World) ||
                    automatic && e.MaxParticles < 4096)
                    return;
            }

            renderer ??= new BrgRegistry(budget);
            compute ??= renderer.GetCompute(budget);
            for (int i = 0; i < effect.EmitterCount; i++)
            {
                var emitter = effect.Emitters[i];
                int group = renderer.ReserveGpuGroup(emitter.Settings);
                if (group < 0)
                    return;
                emitter.GpuGroup = group;
                if (emitter.Settings.Trail?.Mode == ParticleTrailMode.Particle)
                {
                    var trailGroup = renderer.ReserveGpuGroup(emitter.Settings, ParticleGeometry.Trail);
                    if (trailGroup < 0)
                        return;
                    renderer.RegisterGpuTrails(budget);
                    emitter.GpuTrailGroup = trailGroup;
                }
            }
            for (int i = 0; i < effect.EmitterCount; i++)
            {
                var emitter = effect.Emitters[i];
                EvaluateDrain(emitter);
                var authored = emitter.Settings.SubEmitters;
                if (authored == null || authored.Length == 0)
                    continue;
                var active = new GpuLink[authored.Length];
                for (int k = 0; k < active.Length; k++)
                {
                    var entry = authored[k];
                    var child = effect.Emitters[entry.EmitterIndex];
                    active[k] = new GpuLink { Target = (uint)child.Slot, Generation = child.GpuGeneration,
                        Count = (uint)entry.Count, Event = (uint)entry.Event };
                }
                compute.SetLinks(emitter.Slot, active);
            }
            effect.Compute = true;
            computeEffects++;
            started = true;
        }

        private static void EvaluateDrain(RuntimeEmitter emitter)
        {
            if (emitter.GpuDrain > 0)
                return;
            var e = emitter.Settings;
            float childTime = 0, childReach = 0;
            if (e.SubEmitters != null)
            {
                for (int i = 0; i < e.SubEmitters.Length; i++)
                {
                    var child = emitter.Effect.Emitters[e.SubEmitters[i].EmitterIndex];
                    EvaluateDrain(child);
                    childTime = Math.Max(childTime, child.GpuDrain);
                    childReach = Math.Max(childReach, child.GpuChainReach + EstimateReach(child));
                }
            }
            float trail = emitter.GpuTrailGroup >= 0 && !e.Trail.DieWithSource ? e.Trail.Lifetime : 0;
            emitter.GpuDrain = e.Lifetime.y + Math.Max(trail, childTime) + FixedDelta * 2;
            emitter.GpuChainReach = childReach;
        }

        private static float EstimateReach(RuntimeEmitter emitter)
        {
            var settings = emitter.Settings;
            float life = settings.Lifetime.y;
            float sourceScale = Mathf.Max(1, MaxAxisScale(emitter.EmitterMatrix)) * 1.74f;
            float motionScale = Mathf.Max(1, emitter.SimulationScale) * 1.74f;
            float initial = Mathf.Max(Mathf.Abs(settings.Speed.x), Mathf.Abs(settings.Speed.y)) * sourceScale;
            Vector3 effForce = settings.Force + Physics.gravity * settings.GravityModifier;
            float peak = initial + (effForce.magnitude + 1.74f * settings.Noise) * life * motionScale;
            float shapeSpan = Mathf.Max(settings.ShapeSize.magnitude, settings.ShapeRadius + settings.ShapeLength + settings.DonutRadius);
            float radius = shapeSpan * sourceScale +
                peak * life * emitter.Definition.MaxVelocity +
                settings.Size.y * emitter.Definition.MaxSize * motionScale * Mathf.Max(1.42f, emitter.GeometryExtent);
            if (settings.Geometry == ParticleGeometry.VelocityBillboard)
                radius += peak * settings.Stretch * .5f;
            if (settings.Collision != ParticleCollision.Disabled)
                radius += Vector3.Distance(emitter.EmitterMatrix.GetColumn(3),
                    emitter.SimulationMatrix.MultiplyPoint3x4(settings.CollisionCenter)) + settings.CollisionSize.magnitude * motionScale;
            if (settings.Trail?.Mode == ParticleTrailMode.Particle)
                radius += settings.Trail.Width * settings.Trail.MiterLimit;
            return radius;
        }

        partial void ComputeStatus(EffectInstance effect, ref bool active) => active = effect.Compute;

        partial void ComputeEmit(RuntimeEmitter emitter, int count, ref bool emitted)
        {
            if (!emitter.Effect.Compute)
                return;
            int accepted = compute.Enqueue(emitter.Slot, count, emitter.Sequence, emitter.Effect.Seed ^ (uint)emitter.Index, emitter.GpuGeneration);
            emitter.Sequence += (uint)accepted;
            droppedParticles += (uint)(count - accepted);
            if (accepted > 0)
                emitter.GpuUntil = Math.Max(emitter.GpuUntil, emitter.Effect.TrailTime + emitter.GpuDrain);
            emitted = true;
        }

        partial void TickCompute(float dt, EffectInstance only)
        {
            if (computeEffects == 0 || only != null)
                return;
            Bounds bounds = default;
            bool exists = false;
            Vector3 gravity = Physics.gravity;
            for (int pIdx = 0; pIdx < priorityOrder.Count; pIdx++)
            {
                int slot = priorityOrder[pIdx];
                var e = emitters[slot];
                if (!e.Effect.Compute)
                    continue;
                var settings = e.Settings;
                float extent = e.GeometryExtent;
                var trail = settings.Trail;
                Matrix4x4 birthMatrix = settings.Space == ParticleSpace.World ? e.EmitterMatrix
                    : settings.Space == ParticleSpace.Local ? Matrix4x4.identity
                    : e.InverseSimulation * e.EmitterMatrix;
                Vector3 effForce = settings.Force + gravity * settings.GravityModifier;
                uint gpuFlags = 0u;
                if (e.Definition.Stationary && !settings.UseAngularVelocity) gpuFlags |= 1u;
                if (settings.Space == ParticleSpace.World) gpuFlags |= 2u;
                if (e.Definition.ConstantColor && e.Definition.ConstantSize && e.Definition.ConstantAngle) gpuFlags |= 4u;
                if (e.Definition.ConstantTrailWidth && e.Definition.ConstantTrailColor) gpuFlags |= 8u;
                if (linearColorSpace && settings.ApplyActiveColorSpace) gpuFlags |= 16u;
                var packed = new GpuEmitter
                {
                    Origin = birthMatrix.GetColumn(3), AxisX = birthMatrix.GetColumn(0),
                    AxisY = birthMatrix.GetColumn(1), AxisZ = birthMatrix.GetColumn(2),
                    WorldX = e.SimulationMatrix.GetColumn(0), WorldY = e.SimulationMatrix.GetColumn(1),
                    WorldZ = e.SimulationMatrix.GetColumn(2), WorldOrigin = WithW(e.SimulationMatrix.GetColumn(3), e.SimulationScale),
                    WorldRotation = QuaternionVector(e.SimulationRotation), BillboardAxis = WithW(e.WorldAxis, 0),
                    LifetimeSpeed = new Vector4(settings.Lifetime.x, settings.Lifetime.y, settings.Speed.x, settings.Speed.y),
                    SizeAngle = new Vector4(settings.Size.x, settings.Size.y, settings.Angle.x * Mathf.Deg2Rad, settings.Angle.y * Mathf.Deg2Rad),
                    ForceNoise = WithW(effForce, settings.Noise), Shape = WithW(settings.ShapeSize, (int)settings.Shape),
                    CollisionCenter = WithW(settings.CollisionCenter, settings.Bounce),
                    CollisionSize = WithW(settings.CollisionSize, (int)settings.Collision),
                    Tint = ColorVector(settings.StartColor * e.Effect.Tint),
                    Options = new Vector4(e.Effect.Paused ? 0 : e.Effect.Speed, settings.Drag, e.Definition.CurveOffset,
                        Mathf.Cos(settings.ConeAngle * Mathf.Deg2Rad)),
                    Appearance = new Vector4(extent, e.GpuTrailGroup >= 0 ? e.Effect.TrailTime : 0, settings.SubEmitters?.Length ?? 0, trail != null && trail.DieWithSource ? 1 : 0),
                    TrailOptions = trail == null ? default : new Vector4(trail.Width, trail.Lifetime, trail.MinDistance, trail.MaxSampleInterval),
                    TrailShape = trail == null ? default : new Vector4(trail.BreakDistance, trail.MiterLimit, trail.TileLength, (int)trail.TextureMode),
                    TrailAxis = trail == null ? default : WithW(trail.Axis, e.GpuTrailGroup + 1),
                    NoiseParams = new Vector4(settings.NoiseFrequency > 0 ? settings.NoiseFrequency : 1f, settings.NoiseScrollSpeed, settings.NoiseOctaves, settings.NoiseCurl ? 1f : 0f),
                    CollisionExtra = new Vector4(settings.CollisionDampen, settings.CollisionLifetimeLoss, settings.KillOnCollide ? 1f : 0f, settings.UseAngularVelocity ? 1f : 0f),
                    ShapeExtra = new Vector4(settings.ShapeRadius, settings.ShapeLength, settings.DonutRadius, settings.ShapeArc * Mathf.Deg2Rad),
                    FlipbookParams = new Vector4(settings.TilesX * settings.TilesY, settings.FlipbookCycles > 0 ? settings.FlipbookCycles : 1f, settings.FlipbookStartFrame.x, settings.FlipbookStartFrame.y),
                    Geometry = (uint)settings.Geometry, MaxParticles = (uint)settings.MaxParticles,
                    Generation = e.GpuGeneration, Group = (uint)e.GpuGroup, Flags = gpuFlags
                };
                compute.UpdateEmitter(slot, packed);
                float radius = EstimateReach(e) + e.GpuChainReach + .01f;
                Vector3 position = e.EmitterMatrix.GetColumn(3);
                var current = new Bounds(position, Vector3.one * radius * 2);
                if (e.Effect.TrailTime >= e.GpuUntil)
                    e.GpuBounds = current;
                else if (e.GpuBounds.size == Vector3.zero)
                    e.GpuBounds = current;
                else
                    e.GpuBounds.Encapsulate(current);
                if (exists)
                    bounds.Encapsulate(e.GpuBounds);
                else
                    bounds = e.GpuBounds;
                exists = true;
            }
            compute.SimulateStep(dt, curves.AsArray());
            renderer.SetGpuBounds(bounds, exists);
        }

        partial void OtherPathAlive(EffectInstance effect, ref bool alive)
        {
            if (!effect.Compute)
                return;
            for (int i = 0; i < effect.EmitterCount; i++)
                if (effect.TrailTime < effect.Emitters[i].GpuUntil)
                    alive = true;
        }

        partial void ClearOtherPaths(EffectInstance effect)
        {
            if (!effect.Compute)
                return;
            computeEffects--;
            for (int i = 0; i < effect.EmitterCount; i++)
                compute.RemoveEmitter(effect.Emitters[i].Slot);
            compute.FlushEmitters();
            if (computeEffects == 0)
            {
                compute.CancelQueuedSpawns();
                renderer.SetGpuBounds(default, false);
            }
        }
    }
}
