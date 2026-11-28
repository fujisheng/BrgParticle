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
        ForceWorldSpace = 1 << 10,
        TransformVelocity = 1 << 11,
        TransformForce = 1 << 12,
        DragBySize = 1 << 13,
        DragByVelocity = 1 << 14,
        RandomRotation = 1 << 15,
        RandomRotation3D = 1 << 16,
        RandomGravity = 1 << 17,
        VelocityOrbitalCurves = 1 << 18,
        LimitVelocityCurve = 1 << 19,
        NeedsSimCurve = 1 << 20,
        ConstantUnitSpeed = 1 << 21
    }

    internal struct SimulationEmitter
    {
        public float ScaleTime;
        public float Drag, Noise, Bounce;
        public float NoiseFrequency, NoiseScrollSpeed, NoiseRotationAmount, NoiseSizeAmount, NoisePositionAmount;
        public float GravityModifierMin, GravityModifierMax;
        public int NoiseOctaves;
        public float3 NoiseStrengthAxes;
        public float3 Force, GravityVector, CollisionCenter, CollisionSize;
        public float3 VelocityOrbital, SpeedLimit3D, Origin, OrbitalCenter;
        public float VelocityRadial, SpeedLimit, LimitDampen, LimitDecay, ConstantSpeed;
        public float CollisionDampen, CollisionLifetimeLoss;
        public float3x3 WorldToSimRotation;
        public float3x3 VelocityToSimRotation;
        public float3x3 ForceToSimRotation;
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
        [NativeDisableParallelForRestriction] public NativeArray<float3> Positions, Previous, Velocities, Euler3D;
        [NativeDisableParallelForRestriction] public NativeArray<ParticleLife> Life;
        [NativeDisableParallelForRestriction] public NativeArray<quaternion> Rotation3D;
        [ReadOnly] public NativeArray<quaternion> BaseRotation3D;
        [NativeDisableParallelForRestriction] public NativeArray<ulong> PageExpiredMask;
        [NativeDisableUnsafePtrRestriction] public int* ExpiredFlagPtr;
        public bool Has3DColumns;
        public float DeltaTime;

        private const SimulationFlags SimpleFastRejectMask =
            SimulationFlags.NeedsSimCurve | SimulationFlags.RandomGravity |
            SimulationFlags.ForceOverLifetime | SimulationFlags.VelocityOverLifetime |
            SimulationFlags.DragBySize | SimulationFlags.DragByVelocity |
            SimulationFlags.LimitVelocityCurve | SimulationFlags.SeparateLimitAxes |
            SimulationFlags.AngularVelocity | SimulationFlags.Rotation3D |
            SimulationFlags.NoiseCurl;

        public void Execute(int pageListIndex)
        {
            int page = ActivePages[pageListIndex];
            int count = PageCounts[page];
            int baseSlot = page * ParticlePagePool.PageSize;
            int uniform = PageUniformEmitter[page];
            ulong expiredMask = 0UL;

            SimulationEmitter* emittersPtr = (SimulationEmitter*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Emitters);
            CurveSample* curvesPtr = (CurveSample*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Curves);
            ExtendedCurveSample* extPtr = ExtendedCurves.Length > 0
                ? (ExtendedCurveSample*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(ExtendedCurves)
                : null;
            float3* posPtr = (float3*)NativeArrayUnsafeUtility.GetUnsafePtr(Positions);
            float3* prevPtr = (float3*)NativeArrayUnsafeUtility.GetUnsafePtr(Previous);
            float3* velPtr = (float3*)NativeArrayUnsafeUtility.GetUnsafePtr(Velocities);
            ParticleLife* lifePtr = (ParticleLife*)NativeArrayUnsafeUtility.GetUnsafePtr(Life);

            if (uniform >= 0)
            {
                SimulationEmitter* emitter = emittersPtr + uniform;
                ExecuteEmitterRange(baseSlot, 0, count, emitter, curvesPtr, extPtr, posPtr, prevPtr, velPtr, lifePtr, DeltaTime * emitter->ScaleTime, ref expiredMask);
            }
            else
            {
                // Mixed-emitter page: group contiguous same-emitter runs so mixed pages STILL hit 4-wide SIMD fast paths!
                int i = 0;
                while (i < count)
                {
                    int eSlot = lifePtr[baseSlot + i].EmitterSlot;
                    int runStart = i++;
                    while (i < count && lifePtr[baseSlot + i].EmitterSlot == eSlot)
                        i++;
                    SimulationEmitter* emitter = emittersPtr + eSlot;
                    ExecuteEmitterRange(baseSlot, runStart, i - runStart, emitter, curvesPtr, extPtr, posPtr, prevPtr, velPtr, lifePtr, DeltaTime * emitter->ScaleTime, ref expiredMask);
                }
            }

            PageExpiredMask[page] = expiredMask;
            if (expiredMask != 0UL)
                *ExpiredFlagPtr = 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteEmitterRange(int baseSlot, int start, int count, SimulationEmitter* emitter,
            CurveSample* curvesPtr, ExtendedCurveSample* extPtr,
            float3* posPtr, float3* prevPtr, float3* velPtr, ParticleLife* lifePtr, float dt, ref ulong expiredMask)
        {
            var flags = emitter->Flags;
            int end = start + count;

            if ((flags & SimulationFlags.Stationary) != 0)
            {
                if (dt > 0f)
                {
                    for (int i = start; i < end; i++)
                    {
                        ParticleLife* lp = lifePtr + baseSlot + i;
                        lp->Collided = false;
                        float age = lp->Age + dt;
                        lp->Age = age;
                        if (age + 1e-6f >= lp->Lifetime)
                            expiredMask |= 1UL << i;
                    }
                }
                else
                {
                    for (int i = start; i < end; i++)
                    {
                        ParticleLife* lp = lifePtr + baseSlot + i;
                        lp->Collided = false;
                        if (lp->Age + 1e-6f >= lp->Lifetime)
                            expiredMask |= 1UL << i;
                    }
                }
                return;
            }

            if (dt <= 0f)
            {
                for (int i = start; i < end; i++)
                {
                    int slot = baseSlot + i;
                    ParticleLife* lp = lifePtr + slot;
                    lp->Collided = false;
                    prevPtr[slot] = posPtr[slot];
                    if (lp->Age + 1e-6f >= lp->Lifetime)
                        expiredMask |= 1UL << i;
                }
                return;
            }

            // Specialized zero-branch fast paths for standard ballistic / drag / noise / limit-velocity emitters.
            bool isSimple = emitter->Collision == ParticleCollision.Disabled &&
                            (flags & SimpleFastRejectMask) == 0 &&
                            (flags & SimulationFlags.ConstantUnitSpeed) != 0 &&
                            emitter->NoiseRotationAmount == 0f;
            if (isSimple)
            {
                bool hasNoise = emitter->Noise > 0f;
                bool hasDrag = emitter->Drag > 0f;
                bool hasLimit = (flags & SimulationFlags.LimitVelocity) != 0;

                if (!hasNoise && !hasDrag && !hasLimit)
                {
                    float3 forceDt = emitter->Force * dt;
                    for (int i = start; i < end; i++)
                    {
                        int slot = baseSlot + i;
                        ParticleLife* lp = lifePtr + slot;
                        lp->Collided = false;
                        float3 p = posPtr[slot];
                        prevPtr[slot] = p;
                        float3 v = velPtr[slot] + forceDt;
                        posPtr[slot] = p + v * dt;
                        velPtr[slot] = v;
                        float age = lp->Age + dt;
                        lp->Age = age;
                        if (age + 1e-6f >= lp->Lifetime)
                            expiredMask |= 1UL << i;
                    }
                    return;
                }

                StepSimpleDragNoiseRange(baseSlot, start, end, emitter, posPtr, prevPtr, velPtr, lifePtr, dt, hasNoise, hasDrag, hasLimit, ref expiredMask);
                return;
            }

            for (int i = start; i < end; i++)
            {
                if (StepSlot(baseSlot + i, emitter, curvesPtr, extPtr, lifePtr, dt))
                    expiredMask |= 1UL << i;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StepSimpleDragNoiseRange(int baseSlot, int start, int end, SimulationEmitter* emitter,
            float3* posPtr, float3* prevPtr, float3* velPtr, ParticleLife* lifePtr,
            float dt, bool hasNoise, bool hasDrag, bool hasLimit, ref ulong expiredMask)
        {
            float3 forceDt = emitter->Force * dt;
            float dragDt = emitter->Drag * dt;
            float limit = emitter->SpeedLimit;
            float limitSq = limit * limit;
            float decay = emitter->LimitDecay;

            if (hasNoise)
            {
                float3 noiseScale = emitter->NoiseStrengthAxes * (emitter->Noise * emitter->NoisePositionAmount);
                float freq = emitter->NoiseFrequency;
                float scroll = emitter->NoiseScrollSpeed;
                int octaves = emitter->NoiseOctaves;

                int i = start;
                int limit4 = start + ((end - start) & ~3);
                for (; i < limit4; i += 4)
                {
                    int s0 = baseSlot + i;
                    int s1 = s0 + 1;
                    int s2 = s0 + 2;
                    int s3 = s0 + 3;

                    float3 p0 = posPtr[s0], p1 = posPtr[s1], p2 = posPtr[s2], p3 = posPtr[s3];
                    prevPtr[s0] = p0; prevPtr[s1] = p1; prevPtr[s2] = p2; prevPtr[s3] = p3;

                    ParticleLife* l0 = lifePtr + s0;
                    ParticleLife* l1 = lifePtr + s1;
                    ParticleLife* l2 = lifePtr + s2;
                    ParticleLife* l3 = lifePtr + s3;

                    // 4-particle simultaneous NEON 3D noise (3 Snoise4 passes = 100% SIMD lane utilization!).
                    SimNoise.EvaluateVector4(
                        new float4(p0.x, p1.x, p2.x, p3.x),
                        new float4(p0.y, p1.y, p2.y, p3.y),
                        new float4(p0.z, p1.z, p2.z, p3.z),
                        new float4(l0->Age + l0->Random * 17f, l1->Age + l1->Random * 17f, l2->Age + l2->Random * 17f, l3->Age + l3->Random * 17f),
                        freq, scroll, octaves,
                        out float4 nx, out float4 ny, out float4 nz);

                    StepNoisySingle(s0, i, p0, new float3(nx.x, ny.x, nz.x) * noiseScale, forceDt, dragDt, limit, limitSq, decay, dt, hasDrag, hasLimit, posPtr, velPtr, l0, ref expiredMask);
                    StepNoisySingle(s1, i + 1, p1, new float3(nx.y, ny.y, nz.y) * noiseScale, forceDt, dragDt, limit, limitSq, decay, dt, hasDrag, hasLimit, posPtr, velPtr, l1, ref expiredMask);
                    StepNoisySingle(s2, i + 2, p2, new float3(nx.z, ny.z, nz.z) * noiseScale, forceDt, dragDt, limit, limitSq, decay, dt, hasDrag, hasLimit, posPtr, velPtr, l2, ref expiredMask);
                    StepNoisySingle(s3, i + 3, p3, new float3(nx.w, ny.w, nz.w) * noiseScale, forceDt, dragDt, limit, limitSq, decay, dt, hasDrag, hasLimit, posPtr, velPtr, l3, ref expiredMask);
                }
                for (; i < end; i++)
                {
                    int slot = baseSlot + i;
                    float3 p = posPtr[slot];
                    prevPtr[slot] = p;
                    ParticleLife* lp = lifePtr + slot;
                    float3 n = SimNoise.EvaluateVector(p, lp->Age + lp->Random * 17f, freq, scroll, octaves, false);
                    StepNoisySingle(slot, i, p, n * noiseScale, forceDt, dragDt, limit, limitSq, decay, dt, hasDrag, hasLimit, posPtr, velPtr, lp, ref expiredMask);
                }
                return;
            }

            // Drag and/or LimitVelocity without Noise: identical moveVel == velocity, zero dead branches!
            for (int i = start; i < end; i++)
            {
                int slot = baseSlot + i;
                ParticleLife* lp = lifePtr + slot;
                lp->Collided = false;
                float3 p = posPtr[slot];
                prevPtr[slot] = p;
                float3 v = velPtr[slot] + forceDt;
                if (hasDrag)
                {
                    float sSq = math.lengthsq(v);
                    if (sSq > 1e-12f)
                    {
                        float s = math.sqrt(sSq);
                        v *= math.max(0f, s - dragDt) / s;
                    }
                }
                if (hasLimit)
                {
                    float sSq = math.lengthsq(v);
                    if (sSq > limitSq && sSq > 1e-12f)
                    {
                        float s = math.sqrt(sSq);
                        v *= (limit + (s - limit) * decay) / s;
                    }
                }
                posPtr[slot] = p + v * dt;
                velPtr[slot] = v;
                float age = lp->Age + dt;
                lp->Age = age;
                if (age + 1e-6f >= lp->Lifetime)
                    expiredMask |= 1UL << i;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StepNoisySingle(int slot, int local, float3 p, float3 noiseVel,
            float3 forceDt, float dragDt, float limit, float limitSq, float decay, float dt,
            bool hasDrag, bool hasLimit, float3* posPtr, float3* velPtr, ParticleLife* lp, ref ulong expiredMask)
        {
            lp->Collided = false;
            float3 baseVel = velPtr[slot] + forceDt;
            float3 vel = baseVel;
            float3 moveVel = baseVel + noiseVel;
            if (hasDrag)
            {
                float bSq = math.lengthsq(baseVel);
                if (bSq > 1e-12f)
                {
                    float s = math.sqrt(bSq);
                    vel = baseVel * (math.max(0f, s - dragDt) / s);
                }
                float mSq = math.lengthsq(moveVel);
                if (mSq > 1e-12f)
                {
                    float s = math.sqrt(mSq);
                    moveVel *= math.max(0f, s - dragDt) / s;
                }
            }
            if (hasLimit)
            {
                float vSq = math.lengthsq(vel);
                if (vSq > limitSq && vSq > 1e-12f)
                {
                    float s = math.sqrt(vSq);
                    vel *= (limit + (s - limit) * decay) / s;
                }
                float mSq = math.lengthsq(moveVel);
                if (mSq > limitSq && mSq > 1e-12f)
                {
                    float s = math.sqrt(mSq);
                    moveVel *= (limit + (s - limit) * decay) / s;
                }
            }
            posPtr[slot] = p + moveVel * dt;
            velPtr[slot] = vel;
            float age = lp->Age + dt;
            lp->Age = age;
            if (age + 1e-6f >= lp->Lifetime)
                expiredMask |= 1UL << local;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool StepSlot(int slot, SimulationEmitter* emitter, CurveSample* curvesPtr,
            ExtendedCurveSample* extPtr, ParticleLife* lifePtr, float dt)
        {
            ParticleLife* lp = lifePtr + slot;
            lp->Collided = false;
            float3 position = Positions[slot];
            Previous[slot] = position;
            if (dt <= 0)
                return lp->Age + 1e-6f >= lp->Lifetime;

            var flags = emitter->Flags;
            float age = lp->Age;
            float lifetime = lp->Lifetime;
            float age01 = age / lifetime;

            float curveSpeed = emitter->ConstantSpeed;
            float curveSize = 1f;
            float curveAngle = 0f;
            if ((flags & SimulationFlags.NeedsSimCurve) != 0)
            {
                float sample = math.saturate(age01) * (EffectCompiler.Samples - 1);
                int idx = (int)sample;
                float w = sample - idx;
                int cNext = math.min(idx + 1, EffectCompiler.Samples - 1);
                CurveSample* a = curvesPtr + emitter->Curves + idx;
                CurveSample* b = curvesPtr + emitter->Curves + cNext;
                curveSpeed = math.lerp(a->Speed, b->Speed, w);
                if ((flags & SimulationFlags.DragBySize) != 0)
                    curveSize = math.lerp(a->Size, b->Size, w);
                if ((flags & SimulationFlags.AngularVelocity) != 0)
                    curveAngle = math.lerp(a->Angle, b->Angle, w);
            }

            // Compute shared extended curve indices ONCE only if an active sim module reads ExtendedCurves (zero 320-byte full-struct copies!).
            int extStart = emitter->ExtendedCurves;
            ExtendedCurveSample* extA = null;
            ExtendedCurveSample* extB = null;
            float extW = 0f;
            if (extStart >= 0 && extPtr != null &&
                (flags & (SimulationFlags.ForceOverLifetime | SimulationFlags.VelocityOverLifetime |
                    SimulationFlags.Rotation3D | SimulationFlags.RandomRotation | SimulationFlags.RandomRotation3D |
                    SimulationFlags.VelocityOrbitalCurves | SimulationFlags.LimitVelocityCurve)) != 0)
            {
                float sample = math.saturate(age01) * (EffectCompiler.Samples - 1);
                int idx = (int)sample;
                extW = sample - idx;
                int eNext = math.min(idx + 1, EffectCompiler.Samples - 1);
                extA = extPtr + extStart + idx;
                extB = extPtr + extStart + eNext;
            }

            float3 acceleration = emitter->Force;
            if ((flags & SimulationFlags.RandomGravity) != 0)
                acceleration += emitter->GravityVector * math.lerp(emitter->GravityModifierMin, emitter->GravityModifierMax, lp->Random);

            if ((flags & SimulationFlags.ForceOverLifetime) != 0 && extA != null)
            {
                float3 extForce = math.lerp(extA->ForceOverLifetime, extB->ForceOverLifetime, extW);
                if ((flags & SimulationFlags.TransformForce) != 0)
                    extForce = math.mul(emitter->ForceToSimRotation, extForce);
                else if ((flags & SimulationFlags.ForceWorldSpace) != 0)
                    extForce = math.mul(emitter->WorldToSimRotation, extForce);
                acceleration += extForce;
            }

            float3 noiseVel = float3.zero;
            bool hasNoise = emitter->Noise > 0f;
            if (hasNoise)
            {
                float3 n = SimNoise.EvaluateVector(position, age + lp->Random * 17f,
                    emitter->NoiseFrequency, emitter->NoiseScrollSpeed, emitter->NoiseOctaves,
                    (flags & SimulationFlags.NoiseCurl) != 0);
                noiseVel = n * emitter->NoiseStrengthAxes * (emitter->Noise * emitter->NoisePositionAmount);
                if (emitter->NoiseRotationAmount != 0)
                    lp->Angle += n.z * emitter->NoiseRotationAmount * dt;
            }

            float3 baseVel = Velocities[slot] + acceleration * dt;
            float effectiveDrag = ((flags & SimulationFlags.LimitVelocityCurve) != 0 && extA != null)
                ? math.max(0f, math.lerp(extA->LimitDrag, extB->LimitDrag, extW))
                : emitter->Drag;
            float3 velocity = baseVel;

            float3 extraVel = float3.zero;
            bool hasVelOverLife = (flags & SimulationFlags.VelocityOverLifetime) != 0 && extA != null;
            if (hasVelOverLife)
            {
                extraVel += TransformVelocity(emitter, math.lerp(extA->VelocityLinear, extB->VelocityLinear, extW));
                float3 orbital = (flags & SimulationFlags.VelocityOrbitalCurves) != 0
                    ? TransformVelocity(emitter, math.lerp(extA->VelocityOrbital, extB->VelocityOrbital, extW))
                    : emitter->VelocityOrbital;
                if (math.any(orbital != 0) || emitter->VelocityRadial != 0)
                {
                    float3 rel = position - emitter->OrbitalCenter;
                    if (math.any(orbital != 0))
                        extraVel += math.cross(orbital, rel);
                    if (emitter->VelocityRadial != 0)
                        extraVel += math.normalizesafe(rel) * emitter->VelocityRadial;
                }
            }

            bool identicalMoveVel = !hasNoise && !hasVelOverLife && (flags & SimulationFlags.ConstantUnitSpeed) != 0;
            float3 moveVel = identicalMoveVel ? baseVel : (baseVel * math.max(0f, curveSpeed) + noiseVel + extraVel);

            if (effectiveDrag > 0f)
            {
                float sizeDragFactor = 1f;
                if ((flags & SimulationFlags.DragBySize) != 0)
                {
                    float pSize = math.max(0f, lp->Size * math.max(0f, curveSize));
                    sizeDragFactor = math.PI * 0.25f * pSize * pSize;
                }
                bool byVel = (flags & SimulationFlags.DragByVelocity) != 0;
                float baseSpeedSq = math.lengthsq(baseVel);
                if (baseSpeedSq > 1e-12f)
                {
                    float baseSpeed = math.sqrt(baseSpeedSq);
                    float d = effectiveDrag * sizeDragFactor;
                    if (byVel)
                        d *= baseSpeedSq;
                    float newBaseSpeed = math.max(0f, baseSpeed - d * dt);
                    velocity = baseVel * (newBaseSpeed / baseSpeed);
                }
                if (identicalMoveVel)
                {
                    moveVel = velocity;
                }
                else
                {
                    float moveSpeedSq = math.lengthsq(moveVel);
                    if (moveSpeedSq > 1e-12f)
                    {
                        float moveSpeed = math.sqrt(moveSpeedSq);
                        float dm = effectiveDrag * sizeDragFactor;
                        if (byVel)
                            dm *= moveSpeedSq;
                        float newMoveSpeed = math.max(0f, moveSpeed - dm * dt);
                        moveVel *= newMoveSpeed / moveSpeed;
                    }
                }
            }

            if ((flags & SimulationFlags.LimitVelocity) != 0)
            {
                float decay = emitter->LimitDecay;
                if ((flags & SimulationFlags.SeparateLimitAxes) != 0)
                {
                    float3 lim = math.max(0f, emitter->SpeedLimit3D);
                    ApplyAxisLimit(ref velocity, lim, decay);
                    if (identicalMoveVel) moveVel = velocity;
                    else ApplyAxisLimit(ref moveVel, lim, decay);
                }
                else
                {
                    float lim = ((flags & SimulationFlags.LimitVelocityCurve) != 0 && extA != null)
                        ? math.max(0f, math.lerp(extA->SpeedLimit, extB->SpeedLimit, extW))
                        : emitter->SpeedLimit;
                    ApplySpeedLimit(ref velocity, lim, decay);
                    if (identicalMoveVel) moveVel = velocity;
                    else ApplySpeedLimit(ref moveVel, lim, decay);
                }
            }

            float3 next = position + moveVel * dt;
            if (emitter->Collision != ParticleCollision.Disabled && ResolveCollision(emitter, position, ref next, ref velocity))
            {
                lp->Collided = true;
                velocity *= 1f - math.saturate(emitter->CollisionDampen);
                if ((flags & SimulationFlags.KillOnCollide) != 0)
                    age = lifetime;
                else if (emitter->CollisionLifetimeLoss > 0)
                    age += lifetime * emitter->CollisionLifetimeLoss;
            }

            if ((flags & (SimulationFlags.AngularVelocity | SimulationFlags.Rotation3D)) != 0)
            {
                float angSign = (lp->FlipFlags & 1) != 0 ? -1f : 1f;
                float angVel = 0f;
                if ((flags & SimulationFlags.AngularVelocity) != 0)
                {
                    angVel = ((flags & SimulationFlags.RandomRotation) != 0 && extA != null)
                        ? math.lerp(curveAngle, math.lerp(extA->AngleMax, extB->AngleMax, extW), lp->Random)
                        : curveAngle;
                    angVel *= angSign;
                    lp->Angle += angVel * dt;
                }

                if (Has3DColumns)
                {
                    if ((flags & SimulationFlags.Rotation3D) != 0 && extA != null)
                    {
                        float3 r3 = math.lerp(extA->Rotation3D, extB->Rotation3D, extW);
                        if ((flags & SimulationFlags.RandomRotation3D) != 0)
                        {
                            float3 r3Max = math.lerp(extA->Rotation3DMax, extB->Rotation3DMax, extW);
                            r3 = math.lerp(r3, r3Max, lp->Random);
                        }
                        float3 euler = Euler3D[slot] + r3 * (angSign * dt);
                        Euler3D[slot] = euler;
                        Rotation3D[slot] = math.normalize(math.mul(BaseRotation3D[slot], quaternion.EulerZXY(euler)));
                    }
                    else if ((flags & SimulationFlags.AngularVelocity) != 0 && angVel != 0f)
                    {
                        float3 euler = Euler3D[slot];
                        euler.z += angVel * dt;
                        Euler3D[slot] = euler;
                        Rotation3D[slot] = math.normalize(math.mul(BaseRotation3D[slot], quaternion.EulerZXY(euler)));
                    }
                }
            }

            age += dt;
            lp->Age = age;
            Positions[slot] = next;
            Velocities[slot] = velocity;
            return age + 1e-6f >= lifetime;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float3 TransformVelocity(SimulationEmitter* emitter, float3 v)
        {
            if ((emitter->Flags & SimulationFlags.TransformVelocity) != 0)
                return math.mul(emitter->VelocityToSimRotation, v);
            if ((emitter->Flags & SimulationFlags.VelocityWorldSpace) != 0)
                return math.mul(emitter->WorldToSimRotation, v);
            return v;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ApplySpeedLimit(ref float3 v, float limit, float decay)
        {
            float sSq = math.lengthsq(v);
            if (sSq > limit * limit && sSq > 1e-12f)
            {
                float s = math.sqrt(sSq);
                float newSpeed = limit + (s - limit) * decay;
                v *= newSpeed / s;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ApplyAxisLimit(ref float3 v, float3 limit, float decay)
        {
            if (math.abs(v.x) > limit.x)
                v.x = math.sign(v.x) * (limit.x + (math.abs(v.x) - limit.x) * decay);
            if (math.abs(v.y) > limit.y)
                v.y = math.sign(v.y) * (limit.y + (math.abs(v.y) - limit.y) * decay);
            if (math.abs(v.z) > limit.z)
                v.z = math.sign(v.z) * (limit.z + (math.abs(v.z) - limit.z) * decay);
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
                Custom2 = math.lerp(a.Custom2, b.Custom2, weight),
                SizeMax = math.lerp(a.SizeMax, b.SizeMax, weight),
                ColorMax = math.lerp(a.ColorMax, b.ColorMax, weight),
                AngleMax = math.lerp(a.AngleMax, b.AngleMax, weight),
                Rotation3DMax = math.lerp(a.Rotation3DMax, b.Rotation3DMax, weight),
                VelocityOrbital = math.lerp(a.VelocityOrbital, b.VelocityOrbital, weight),
                SpeedLimit = math.lerp(a.SpeedLimit, b.SpeedLimit, weight),
                LimitDrag = math.lerp(a.LimitDrag, b.LimitDrag, weight),
                FlipbookFrame = math.lerp(a.FlipbookFrame, b.FlipbookFrame, weight)
            };
        }

        private static bool ResolveCollision(SimulationEmitter* emitter, float3 previous, ref float3 position, ref float3 velocity)
        {
            float3 delta = position - emitter->CollisionCenter;
            float3 normal;
            switch (emitter->Collision)
            {
                case ParticleCollision.Plane:
                    normal = math.normalizesafe(emitter->CollisionSize, new float3(0, 1, 0));
                    float depth = math.dot(delta, normal);
                    if (depth >= 0 || math.dot(previous - emitter->CollisionCenter, normal) < 0)
                        return false;
                    position -= normal * depth;
                    break;
                case ParticleCollision.Sphere:
                    float radius = math.max(.001f, math.abs(emitter->CollisionSize.x));
                    float distance = math.length(delta);
                    if (distance >= radius)
                        return false;
                    normal = math.normalizesafe(delta, new float3(0, 1, 0));
                    position = emitter->CollisionCenter + normal * radius;
                    break;
                case ParticleCollision.Box:
                    float3 extents = math.max(.001f, math.abs(emitter->CollisionSize) * .5f);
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
                velocity -= normal * towardSurface * (1 + math.saturate(emitter->Bounce));
            return true;
        }
    }
}
