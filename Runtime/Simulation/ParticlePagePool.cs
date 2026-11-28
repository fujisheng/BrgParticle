using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;

using BrgParticle;

namespace BrgParticle.Runtime.Simulation
{
    internal struct ParticleLife
    {
        public long Id;
        public int EmitterSlot, Depth;
        public uint Sequence;
        public float Age, Lifetime, Size, Angle, Random;
        public uint ColorRG, ColorBA; // Packed half4 per-particle color multiplier (random start color / sub-emitter inherit)
        public bool Collided;
        public byte FlipFlags; // bit 0: flip angular velocity, bit 1: flip UV X, bit 2: flip UV Y
    }

    // DrawKey-partitioned 64-slot SoA page pool:
    // - Dense O(1) indexed drawGroup arrays (zero Dictionary lookups on particle birth/death).
    // - Per-emitter page affinity (keeps PageUniformEmitter[page] >= 0 even when many emitters share a DrawKey,
    //   unlocking uniform-emitter SIMD fast paths in both BurstParticleSimulator and PackDirectGroupsJob!).
    // - Maintains O(1) ActiveDrawGroups & ActivePages lists so empty historical draw groups cost 0 ns/frame.
    internal sealed class ParticlePagePool : IDisposable
    {
        public const int PageSize = 64;
        private const int SharedFallbackReserve = 32;

        public NativeArray<float3> Positions, Previous, Velocities;
        public NativeArray<ParticleLife> Life;
        public NativeArray<float3> Size3D;
        public NativeArray<quaternion> Rotation3D;
        public NativeArray<float3> Euler3D;
        public NativeArray<quaternion> BaseRotation3D;
        public bool Has3DColumns { get; private set; }

        public NativeArray<int> PageCounts;
        public NativeArray<int> PageDrawGroup;
        public NativeArray<int> PageUniformEmitter;
        public NativeArray<ulong> PageExpiredMask;
        public NativeArray<int> ExpiredFlag; // [0] != 0 iff at least one active page has an expired particle
        public NativeList<int> ActivePages;

        private readonly List<List<int>> groupPages = new List<List<int>>(64);
        private readonly List<List<int>> groupOpenPages = new List<List<int>>(64);
        private readonly List<int> groupActiveIndex = new List<int>(64);
        public readonly List<int> ActiveDrawGroups = new List<int>(64);

        private readonly Stack<int> freePages;
        private readonly int[] pageActiveIndex;
        private readonly int[] pageGroupIndex;
        private readonly int[] pageOpenIndex;
        private int[] emitterOpenPage;

        public int MaxPages { get; }
        public int SlotCapacity { get; }
        public int Capacity { get; }
        public int TotalAlive { get; private set; }
        public int ActivePageCount => ActivePages.Length;

        public ParticlePagePool(int capacity, int drawGroupBudget = 512, int emitterBudget = 1024)
        {
            Capacity = capacity;
            int basePages = (capacity + PageSize - 1) / PageSize;
            int slackPages = math.min(capacity, math.max(math.min(drawGroupBudget, 512), math.min(emitterBudget, 1024)));
            MaxPages = math.max(1, basePages + slackPages);
            SlotCapacity = MaxPages * PageSize;

            Positions = new NativeArray<float3>(SlotCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            Previous = new NativeArray<float3>(SlotCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            Velocities = new NativeArray<float3>(SlotCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            Life = new NativeArray<ParticleLife>(SlotCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            Size3D = new NativeArray<float3>(0, Allocator.Persistent);
            Rotation3D = new NativeArray<quaternion>(0, Allocator.Persistent);
            Euler3D = new NativeArray<float3>(0, Allocator.Persistent);
            BaseRotation3D = new NativeArray<quaternion>(0, Allocator.Persistent);

            PageCounts = new NativeArray<int>(MaxPages, Allocator.Persistent);
            PageDrawGroup = new NativeArray<int>(MaxPages, Allocator.Persistent);
            PageUniformEmitter = new NativeArray<int>(MaxPages, Allocator.Persistent);
            PageExpiredMask = new NativeArray<ulong>(MaxPages, Allocator.Persistent);
            ExpiredFlag = new NativeArray<int>(1, Allocator.Persistent);
            ActivePages = new NativeList<int>(MaxPages, Allocator.Persistent);

            pageActiveIndex = new int[MaxPages];
            pageGroupIndex = new int[MaxPages];
            pageOpenIndex = new int[MaxPages];
            emitterOpenPage = new int[math.max(16, emitterBudget)];
            Array.Fill(emitterOpenPage, -1);
            freePages = new Stack<int>(MaxPages);

            for (int p = MaxPages - 1; p >= 0; p--)
            {
                PageDrawGroup[p] = -1;
                PageUniformEmitter[p] = -1;
                pageActiveIndex[p] = -1;
                pageGroupIndex[p] = -1;
                pageOpenIndex[p] = -1;
                freePages.Push(p);
            }
        }

        public void Ensure3DColumns()
        {
            if (Has3DColumns)
                return;
            if (Size3D.IsCreated) Size3D.Dispose();
            if (Rotation3D.IsCreated) Rotation3D.Dispose();
            if (Euler3D.IsCreated) Euler3D.Dispose();
            if (BaseRotation3D.IsCreated) BaseRotation3D.Dispose();
            Size3D = new NativeArray<float3>(SlotCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            Rotation3D = new NativeArray<quaternion>(SlotCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            Euler3D = new NativeArray<float3>(SlotCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            BaseRotation3D = new NativeArray<quaternion>(SlotCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            Has3DColumns = true;
        }

        public void OnEmitterReleased(int emitterSlot)
        {
            if ((uint)emitterSlot < (uint)emitterOpenPage.Length)
                emitterOpenPage[emitterSlot] = -1;
        }

        public List<int> GetGroupPages(int drawGroupId)
        {
            return (uint)drawGroupId < (uint)groupPages.Count ? groupPages[drawGroupId] : null;
        }

        public void MarkSlotExpired(int slot)
        {
            PageExpiredMask[slot / PageSize] |= 1UL << (slot & (PageSize - 1));
            ExpiredFlag[0] = 1;
        }

        private void EnsureGroupSlot(int drawGroupId)
        {
            while (groupPages.Count <= drawGroupId)
            {
                groupPages.Add(new List<int>(4));
                groupOpenPages.Add(new List<int>(4));
                groupActiveIndex.Add(-1);
            }
        }

        public int Allocate(int drawGroupId, float3 position, float3 velocity, in ParticleLife life,
            float3 size3D, quaternion rot3D)
        {
            return Allocate(drawGroupId, position, velocity, in life, size3D, rot3D, float3.zero, rot3D, true);
        }

        public int Allocate(int drawGroupId, float3 position, float3 velocity, in ParticleLife life,
            float3 size3D, quaternion rot3D, float3 euler3D, quaternion baseRot3D, bool preferUniformPage = true)
        {
            if (TotalAlive >= Capacity)
                return -1;
            if ((uint)drawGroupId >= (uint)groupPages.Count)
                EnsureGroupSlot(drawGroupId);
            var pages = groupPages[drawGroupId];
            var open = groupOpenPages[drawGroupId];

            int emitterSlot = life.EmitterSlot;
            if ((uint)emitterSlot >= (uint)emitterOpenPage.Length)
            {
                int oldLen = emitterOpenPage.Length;
                Array.Resize(ref emitterOpenPage, math.max(oldLen * 2, emitterSlot + 1));
                Array.Fill(emitterOpenPage, -1, oldLen, emitterOpenPage.Length - oldLen);
            }

            int page = -1;
            int preferred = emitterOpenPage[emitterSlot];
            if (preferred >= 0 && PageDrawGroup[preferred] == drawGroupId &&
                PageUniformEmitter[preferred] == emitterSlot && PageCounts[preferred] < PageSize)
            {
                page = preferred;
            }
            else if (preferUniformPage && freePages.Count > SharedFallbackReserve)
            {
                page = AllocFreshPage(drawGroupId, emitterSlot, pages, open);
                emitterOpenPage[emitterSlot] = page;
            }
            else if (open.Count > 0)
            {
                page = open[open.Count - 1];
            }
            else
            {
                if (freePages.Count == 0)
                    return -1;
                page = AllocFreshPage(drawGroupId, emitterSlot, pages, open);
                if (preferUniformPage)
                    emitterOpenPage[emitterSlot] = page;
            }

            if (PageUniformEmitter[page] != emitterSlot)
                PageUniformEmitter[page] = -1;

            int local = PageCounts[page]++;
            if (local + 1 == PageSize)
            {
                RemoveFromOpen(open, page);
                if (emitterOpenPage[emitterSlot] == page)
                    emitterOpenPage[emitterSlot] = -1;
            }

            int slot = page * PageSize + local;
            Positions[slot] = Previous[slot] = position;
            Velocities[slot] = velocity;
            Life[slot] = life;
            if (Has3DColumns)
            {
                Size3D[slot] = size3D;
                Rotation3D[slot] = rot3D;
                Euler3D[slot] = euler3D;
                BaseRotation3D[slot] = baseRot3D;
            }
            if (life.Age + 1e-6f >= life.Lifetime)
            {
                PageExpiredMask[page] |= 1UL << local;
                ExpiredFlag[0] = 1;
            }
            TotalAlive++;
            return slot;
        }

        private int AllocFreshPage(int drawGroupId, int emitterSlot, List<int> pages, List<int> open)
        {
            int page = freePages.Pop();
            PageCounts[page] = 0;
            PageDrawGroup[page] = drawGroupId;
            PageUniformEmitter[page] = emitterSlot;
            PageExpiredMask[page] = 0UL;

            pageActiveIndex[page] = ActivePages.Length;
            ActivePages.AddNoResize(page);

            if (pages.Count == 0 && groupActiveIndex[drawGroupId] < 0)
            {
                groupActiveIndex[drawGroupId] = ActiveDrawGroups.Count;
                ActiveDrawGroups.Add(drawGroupId);
            }
            pageGroupIndex[page] = pages.Count;
            pages.Add(page);

            pageOpenIndex[page] = open.Count;
            open.Add(page);
            return page;
        }

        public void FreeAt(int page, int localIndex, out int movedFromSlot, out int movedToSlot)
        {
            int oldCount = PageCounts[page];
            int count = oldCount - 1;
            PageCounts[page] = count;
            TotalAlive--;

            int baseSlot = page * PageSize;
            int deadSlot = baseSlot + localIndex;
            int lastSlot = baseSlot + count;
            if (localIndex != count)
            {
                Positions[deadSlot] = Positions[lastSlot];
                Previous[deadSlot] = Previous[lastSlot];
                Velocities[deadSlot] = Velocities[lastSlot];
                Life[deadSlot] = Life[lastSlot];
                if (Has3DColumns)
                {
                    Size3D[deadSlot] = Size3D[lastSlot];
                    Rotation3D[deadSlot] = Rotation3D[lastSlot];
                    Euler3D[deadSlot] = Euler3D[lastSlot];
                    BaseRotation3D[deadSlot] = BaseRotation3D[lastSlot];
                }
                movedFromSlot = lastSlot;
                movedToSlot = deadSlot;
            }
            else
            {
                movedFromSlot = -1;
                movedToSlot = -1;
            }

            int groupId = PageDrawGroup[page];
            int uniformEm = PageUniformEmitter[page];
            if (count == 0)
            {
                if (uniformEm >= 0 && (uint)uniformEm < (uint)emitterOpenPage.Length && emitterOpenPage[uniformEm] == page)
                    emitterOpenPage[uniformEm] = -1;

                if (groupId >= 0)
                {
                    RemoveFromOpen(groupOpenPages[groupId], page);
                    var pages = groupPages[groupId];
                    RemoveFromGroup(pages, page);
                    if (pages.Count == 0)
                    {
                        int aIdx = groupActiveIndex[groupId];
                        if (aIdx >= 0)
                        {
                            int lastG = ActiveDrawGroups.Count - 1;
                            if (aIdx != lastG)
                            {
                                int swappedG = ActiveDrawGroups[lastG];
                                ActiveDrawGroups[aIdx] = swappedG;
                                groupActiveIndex[swappedG] = aIdx;
                            }
                            ActiveDrawGroups.RemoveAt(lastG);
                            groupActiveIndex[groupId] = -1;
                        }
                    }
                }

                int activeIdx = pageActiveIndex[page];
                int lastActiveIdx = ActivePages.Length - 1;
                if (activeIdx != lastActiveIdx)
                {
                    int swappedPage = ActivePages[lastActiveIdx];
                    ActivePages[activeIdx] = swappedPage;
                    pageActiveIndex[swappedPage] = activeIdx;
                }
                ActivePages.RemoveAt(lastActiveIdx);
                pageActiveIndex[page] = -1;
                PageDrawGroup[page] = -1;
                PageUniformEmitter[page] = -1;
                PageExpiredMask[page] = 0UL;
                freePages.Push(page);
            }
            else if (oldCount == PageSize && groupId >= 0 && pageOpenIndex[page] < 0)
            {
                var open = groupOpenPages[groupId];
                pageOpenIndex[page] = open.Count;
                open.Add(page);
                if (uniformEm >= 0 && (uint)uniformEm < (uint)emitterOpenPage.Length && emitterOpenPage[uniformEm] < 0)
                    emitterOpenPage[uniformEm] = page;
            }
        }

        private void RemoveFromGroup(List<int> list, int page)
        {
            int idx = pageGroupIndex[page];
            if (idx < 0) return;
            int last = list.Count - 1;
            if (idx != last)
            {
                int swapped = list[last];
                list[idx] = swapped;
                pageGroupIndex[swapped] = idx;
            }
            list.RemoveAt(last);
            pageGroupIndex[page] = -1;
        }

        private void RemoveFromOpen(List<int> list, int page)
        {
            int idx = pageOpenIndex[page];
            if (idx < 0) return;
            int last = list.Count - 1;
            if (idx != last)
            {
                int swapped = list[last];
                list[idx] = swapped;
                pageOpenIndex[swapped] = idx;
            }
            list.RemoveAt(last);
            pageOpenIndex[page] = -1;
        }

        public void Dispose()
        {
            Positions.Dispose();
            Previous.Dispose();
            Velocities.Dispose();
            Life.Dispose();
            if (Size3D.IsCreated) Size3D.Dispose();
            if (Rotation3D.IsCreated) Rotation3D.Dispose();
            if (Euler3D.IsCreated) Euler3D.Dispose();
            if (BaseRotation3D.IsCreated) BaseRotation3D.Dispose();
            PageCounts.Dispose();
            PageDrawGroup.Dispose();
            PageUniformEmitter.Dispose();
            PageExpiredMask.Dispose();
            ExpiredFlag.Dispose();
            ActivePages.Dispose();
        }
    }
}
