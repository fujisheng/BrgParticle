using System;
using System.Runtime.CompilerServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

using BrgParticle;

namespace BrgParticle.Runtime.Simulation
{
    [Flags]
    internal enum SimulationFlags : uint
    {
        None = 0,
        Stationary = 1 << 0,
        VelocityOverLifetime = 1 << 1,
        LimitVelocity = 1 << 2,
        SeparateLimitAxes = 1 << 3,
        ForceOverLifetime = 1 << 4,
        AngularVelocity = 1 << 5,
        Rotation3D = 1 << 6,
        NoiseCurl = 1 << 7,
        KillOnCollide = 1 << 8,
        VelocityWorldSpace = 1 << 9,
        ForceWorldSpace = 1 << 10
    }

    internal struct SimulationEmitter
    {
        public float ScaleTime;
        public float Drag, Noise, Bounce;
        public float NoiseFrequency, NoiseScrollSpeed, NoiseRotationAmount, NoiseSizeAmount;
        public int NoiseOctaves;
        public float3 NoiseStrengthAxes;
        public float3 Force, CollisionCenter, CollisionSize;
        public float3 VelocityOrbital, SpeedLimit3D, Origin;
        public float VelocityRadial, SpeedLimit, LimitDampen;
        public float CollisionDampen, CollisionLifetimeLoss;
        public float3x3 WorldToSimRotation;
        public ParticleCollision Collision;
        public int Curves, ExtendedCurves;
        public SimulationFlags Flags;
    }

    // Per-page Burst SIMD particle integrator (64 contiguous slots per job item).
    // Populates PageHasExpired[page] & ExpiredFlag[0] in parallel so main-thread reclaim skips non-expiring pages in O(1)!
    [BurstCompile(FloatMode = FloatMode.Fast)]
    internal unsafe struct BurstParticleSimulator : IJobParallelFor
    {
        [ReadOnly] public NativeArray<int> ActivePages;
        [ReadOnly] public NativeArray<int> PageCounts;
        [ReadOnly] public NativeArray<int> PageUniformEmitter;
        [ReadOnly] public NativeArray<SimulationEmitter> Emitters;
        [ReadOnly] public NativeArray<CurveSample> Curves;
        [ReadOnly] public NativeArray<ExtendedCurveSample> ExtendedCurves;
        [NativeDisableParallelForRestriction] public NativeArray<float3> Positions, Previous, Velocities;
        [NativeDisableParallelForRestriction] public NativeArray<ParticleLife> Life;
        [NativeDisableParallelForRestriction] public NativeArray<quaternion> Rotation3D;
        [NativeDisableParallelForRestriction] public NativeArray<byte> PageHasExpired;
        [NativeDisableUnsafePtrRestriction] public int* ExpiredFlagPtr;
        public bool Has3DColumns;
        public float DeltaTime;

        public void Execute(int pageListIndex)
        {
            int page = ActivePages[pageListIndex];
            int count = PageCounts[page];
            int baseSlot = page * ParticlePagePool.PageSize;
            int uniform = PageUniformEmitter[page];
            bool anyExpired = false;

            // Fast path: entire 64-particle page shares one emitter — zero per-particle emitter lookup!
            if (uniform >= 0)
            {
                var emitter = Emitters[uniform];
                float dt = DeltaTime * emitter.ScaleTime;
                if ((emitter.Flags & SimulationFlags.Stationary) != 0)
                {
                    if (dt > 0)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            int slot = baseSlot + i;
                            var life = Life[slot];
                            life.Collided = false;
                            life.Age += dt;
                            if (life.Age + 1e-6f >= life.Lifetime)
                                anyExpired = true;
                            Life[slot] = life;
                        }
                    }
                    else
                    {
                        for (int i = 0; i < count; i++)
                        {
                            int slot = baseSlot + i;
                            var life = Life[slot];
                            life.Collided = false;
                            if (life.Age + 1e-6f >= life.Lifetime)
                                anyExpired = true;
                            Life[slot] = life;
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < count; i++)
                        anyExpired |= StepSlot(baseSlot + i, in emitter, dt);
                }
            }
            else
            {
                // Mixed-emitter page inside a shared DrawKey
                for (int i = 0; i < count; i++)
                {
                    int slot = baseSlot + i;
                    var life = Life[slot];
                    var emitter = Emitters[life.EmitterSlot];
                    float dt = DeltaTime * emitter.ScaleTime;
                    if ((emitter.Flags & SimulationFlags.Stationary) != 0)
                    {
                        life.Collided = false;
                        if (dt > 0) life.Age += dt;
                        if (life.Age + 1e-6f >= life.Lifetime)
                            anyExpired = true;
                        Life[slot] = life;
                        continue;
                    }
                    anyExpired |= StepSlot(slot, in emitter, dt);
                }
            }

            if (anyExpired)
            {
                PageHasExpired[page] = 1;
                *ExpiredFlagPtr = 1;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool StepSlot(int slot, in SimulationEmitter emitter, float dt)
        {
            var life = Life[slot];
            life.Collided = false;
            float3 position = Positions[slot];
            Previous[slot] = position;
            if (dt <= 0)
            {
                Life[slot] = life;
                return life.Age + 1e-6f >= life.Lifetime;
            }

            float age01 = life.Age / life.Lifetime;
            var curve = Sample(Curves, emitter.Curves, age01);
            float3 acceleration = emitter.Force;

            if ((emitter.Flags & SimulationFlags.ForceOverLifetime) != 0 && emitter.ExtendedCurves >= 0)
            {
                float3 extForce = SampleExtended(ExtendedCurves, emitter.ExtendedCurves, age01).ForceOverLifetime;
                if ((emitter.Flags & SimulationFlags.ForceWorldSpace) != 0)
                    extForce = math.mul(emitter.WorldToSimRotation, extForce);
                acceleration += extForce;
            }

            if (emitter.Noise > 0)
            {
                float3 n = SimNoise.EvaluateVector(position, life.Age + life.Random * 17f,
                    emitter.NoiseFrequency, emitter.NoiseScrollSpeed, emitter.NoiseOctaves,
                    (emitter.Flags & SimulationFlags.NoiseCurl) != 0);
                acceleration += n * emitter.NoiseStrengthAxes * emitter.Noise;
                if (emitter.NoiseRotationAmount != 0)
                    life.Angle += n.z * emitter.NoiseRotationAmount * dt;
            }

            float3 velocity = (Velocities[slot] + acceleration * dt) * math.exp(-dt * emitter.Drag);
            float3 moveVel = velocity * math.max(0, curve.Speed);
            if ((emitter.Flags & SimulationFlags.VelocityOverLifetime) != 0 && emitter.ExtendedCurves >= 0)
            {
                var ext = SampleExtended(ExtendedCurves, emitter.ExtendedCurves, age01);
                float3 linVel = ext.VelocityLinear;
                if ((emitter.Flags & SimulationFlags.VelocityWorldSpace) != 0)
                    linVel = math.mul(emitter.WorldToSimRotation, linVel);
                moveVel += linVel;
                if (math.any(emitter.VelocityOrbital != 0) || emitter.VelocityRadial != 0)
                {
                    float3 rel = position - emitter.Origin;
                    if (math.any(emitter.VelocityOrbital != 0))
                        moveVel += math.cross(emitter.VelocityOrbital, rel);
                    if (emitter.VelocityRadial != 0)
                        moveVel += math.normalizesafe(rel) * emitter.VelocityRadial;
                }
            }

            if ((emitter.Flags & SimulationFlags.LimitVelocity) != 0)
            {
                float damp = math.saturate(emitter.LimitDampen);
                if ((emitter.Flags & SimulationFlags.SeparateLimitAxes) != 0)
                {
                    float3 lim = math.max(0.0001f, emitter.SpeedLimit3D);
                    velocity = math.lerp(velocity, math.clamp(velocity, -lim, lim), damp);
                    moveVel = math.lerp(moveVel, math.clamp(moveVel, -lim, lim), damp);
                }
                else
                {
                    float baseSpeed = math.length(velocity);
                    if (baseSpeed > emitter.SpeedLimit && baseSpeed > 1e-6f)
                        velocity *= math.lerp(baseSpeed, emitter.SpeedLimit, damp) / baseSpeed;
                    float moveSpeed = math.length(moveVel);
                    if (moveSpeed > emitter.SpeedLimit && moveSpeed > 1e-6f)
                        moveVel *= math.lerp(moveSpeed, emitter.SpeedLimit, damp) / moveSpeed;
                }
            }

            float3 next = position + moveVel * dt;
            if (emitter.Collision != ParticleCollision.Disabled && ResolveCollision(in emitter, position, ref next, ref velocity))
            {
                life.Collided = true;
                velocity *= 1f - math.saturate(emitter.CollisionDampen);
                if ((emitter.Flags & SimulationFlags.KillOnCollide) != 0)
                    life.Age = life.Lifetime;
                else if (emitter.CollisionLifetimeLoss > 0)
                    life.Age += life.Lifetime * emitter.CollisionLifetimeLoss;
            }

            if ((emitter.Flags & SimulationFlags.AngularVelocity) != 0)
                life.Angle += curve.Angle * dt;

            if (Has3DColumns && (emitter.Flags & SimulationFlags.Rotation3D) != 0 && emitter.ExtendedCurves >= 0)
            {
                float3 angVel = SampleExtended(ExtendedCurves, emitter.ExtendedCurves, age01).Rotation3D * dt;
                quaternion dq = quaternion.EulerXYZ(angVel);
                Rotation3D[slot] = math.normalize(math.mul(Rotation3D[slot], dq));
            }

            life.Age += dt;
            Positions[slot] = next;
            Velocities[slot] = velocity;
            Life[slot] = life;
            return life.Age + 1e-6f >= life.Lifetime;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static CurveSample Sample(NativeArray<CurveSample> curves, int start, float time)
        {
            float sample = math.saturate(time) * (EffectCompiler.Samples - 1);
            int index = (int)sample;
            var a = curves[start + index];
            var b = curves[start + math.min(index + 1, EffectCompiler.Samples - 1)];
            float weight = sample - index;
            return new CurveSample
            {
                Color = math.lerp(a.Color, b.Color, weight),
                Size = math.lerp(a.Size, b.Size, weight),
                Speed = math.lerp(a.Speed, b.Speed, weight),
                Angle = math.lerp(a.Angle, b.Angle, weight)
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SampleTrail(NativeArray<CurveSample> curves, int start, float time, out float width, out float4 color)
        {
            float sample = math.saturate(time) * (EffectCompiler.Samples - 1);
            int index = (int)sample;
            var a = curves[start + index];
            var b = curves[start + math.min(index + 1, EffectCompiler.Samples - 1)];
            float weight = sample - index;
            width = math.lerp(a.TrailWidth, b.TrailWidth, weight);
            color = math.lerp(a.TrailColor, b.TrailColor, weight);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ExtendedCurveSample SampleExtended(NativeArray<ExtendedCurveSample> curves, int start, float time)
        {
            float sample = math.saturate(time) * (EffectCompiler.Samples - 1);
            int index = (int)sample;
            var a = curves[start + index];
            var b = curves[start + math.min(index + 1, EffectCompiler.Samples - 1)];
            float weight = sample - index;
            return new ExtendedCurveSample
            {
                VelocityLinear = math.lerp(a.VelocityLinear, b.VelocityLinear, weight),
                ForceOverLifetime = math.lerp(a.ForceOverLifetime, b.ForceOverLifetime, weight),
                Size3D = math.lerp(a.Size3D, b.Size3D, weight),
                Rotation3D = math.lerp(a.Rotation3D, b.Rotation3D, weight),
                ColorBySpeed = math.lerp(a.ColorBySpeed, b.ColorBySpeed, weight),
                SizeBySpeed = math.lerp(a.SizeBySpeed, b.SizeBySpeed, weight),
                Custom1 = math.lerp(a.Custom1, b.Custom1, weight),
                Custom2 = math.lerp(a.Custom2, b.Custom2, weight)
            };
        }

        private static bool ResolveCollision(in SimulationEmitter emitter, float3 previous, ref float3 position, ref float3 velocity)
        {
            float3 delta = position - emitter.CollisionCenter;
            float3 normal;
            switch (emitter.Collision)
            {
                case ParticleCollision.Plane:
                    normal = math.normalizesafe(emitter.CollisionSize, new float3(0, 1, 0));
                    float depth = math.dot(delta, normal);
                    if (depth >= 0 || math.dot(previous - emitter.CollisionCenter, normal) < 0)
                        return false;
                    position -= normal * depth;
                    break;
                case ParticleCollision.Sphere:
                    float radius = math.max(.001f, math.abs(emitter.CollisionSize.x));
                    float distance = math.length(delta);
                    if (distance >= radius)
                        return false;
                    normal = math.normalizesafe(delta, new float3(0, 1, 0));
                    position = emitter.CollisionCenter + normal * radius;
                    break;
                case ParticleCollision.Box:
                    float3 extents = math.max(.001f, math.abs(emitter.CollisionSize) * .5f);
                    float3 distanceToFace = extents - math.abs(delta);
                    if (math.cmin(distanceToFace) < 0)
                        return false;
                    int axis = distanceToFace.x <= distanceToFace.y && distanceToFace.x <= distanceToFace.z
                        ? 0 : distanceToFace.y <= distanceToFace.z ? 1 : 2;
                    normal = 0;
                    normal[axis] = delta[axis] < 0 ? -1 : 1;
                    position += normal * distanceToFace[axis];
                    break;
                default:
                    return false;
            }
            float towardSurface = math.dot(velocity, normal);
            if (towardSurface < 0)
                velocity -= normal * towardSurface * (1 + math.saturate(emitter.Bounce));
            return true;
        }
    }
}
