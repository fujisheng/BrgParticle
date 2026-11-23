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
    }

    // DrawKey-partitioned 64-slot SoA page pool:
    // - Every page belongs to exactly ONE DrawKey group (eliminating per-frame regrouping & RenderInstance copies).
    // - Maintains O(1) swap-back ActivePages, O(1) per-group open-page reuse (zero fragmentation on continuous emitters),
    //   PageUniformEmitter[page] fast path, and Burst-populated PageHasExpired flags (zero-scan reclaim when nothing expires).
    internal sealed class ParticlePagePool : IDisposable
    {
        public const int PageSize = 64;

        public NativeArray<float3> Positions, Previous, Velocities;
        public NativeArray<ParticleLife> Life;
        public NativeArray<float3> Size3D;
        public NativeArray<quaternion> Rotation3D;
        public bool Has3DColumns { get; private set; }

        public NativeArray<int> PageCounts;
        public NativeArray<int> PageDrawGroup;
        public NativeArray<int> PageUniformEmitter;
        public NativeArray<byte> PageHasExpired;
        public NativeArray<int> ExpiredFlag; // [0] != 0 iff at least one active page has an expired particle
        public NativeList<int> ActivePages;

        private readonly Dictionary<int, List<int>> groupPages = new Dictionary<int, List<int>>();
        private readonly Dictionary<int, List<int>> groupOpenPages = new Dictionary<int, List<int>>();
        private readonly Stack<int> freePages;
        private readonly int[] pageActiveIndex;
        private readonly int[] pageGroupIndex;
        private readonly int[] pageOpenIndex;

        public int MaxPages { get; }
        public int SlotCapacity { get; }
        public int Capacity { get; }
        public int TotalAlive { get; private set; }
        public int ActivePageCount => ActivePages.Length;

        public ParticlePagePool(int capacity, int drawGroupBudget = 512)
        {
            Capacity = capacity;
            int basePages = (capacity + PageSize - 1) / PageSize;
            int slackPages = math.min(capacity, math.min(drawGroupBudget, 512));
            MaxPages = math.max(1, basePages + slackPages);
            SlotCapacity = MaxPages * PageSize;

            Positions = new NativeArray<float3>(SlotCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            Previous = new NativeArray<float3>(SlotCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            Velocities = new NativeArray<float3>(SlotCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            Life = new NativeArray<ParticleLife>(SlotCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            Size3D = new NativeArray<float3>(0, Allocator.Persistent);
            Rotation3D = new NativeArray<quaternion>(0, Allocator.Persistent);

            PageCounts = new NativeArray<int>(MaxPages, Allocator.Persistent);
            PageDrawGroup = new NativeArray<int>(MaxPages, Allocator.Persistent);
            PageUniformEmitter = new NativeArray<int>(MaxPages, Allocator.Persistent);
            PageHasExpired = new NativeArray<byte>(MaxPages, Allocator.Persistent);
            ExpiredFlag = new NativeArray<int>(1, Allocator.Persistent);
            ActivePages = new NativeList<int>(MaxPages, Allocator.Persistent);

            pageActiveIndex = new int[MaxPages];
            pageGroupIndex = new int[MaxPages];
            pageOpenIndex = new int[MaxPages];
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
            Size3D = new NativeArray<float3>(SlotCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            Rotation3D = new NativeArray<quaternion>(SlotCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            Has3DColumns = true;
        }

        public List<int> GetGroupPages(int drawGroupId)
        {
            return groupPages.TryGetValue(drawGroupId, out var list) ? list : null;
        }

        public void MarkSlotExpired(int slot)
        {
            PageHasExpired[slot / PageSize] = 1;
            ExpiredFlag[0] = 1;
        }

        public int Allocate(int drawGroupId, float3 position, float3 velocity, in ParticleLife life,
            float3 size3D, quaternion rot3D)
        {
            if (TotalAlive >= Capacity)
                return -1;
            if (!groupPages.TryGetValue(drawGroupId, out var pages))
            {
                pages = new List<int>(4);
                groupPages.Add(drawGroupId, pages);
                groupOpenPages.Add(drawGroupId, new List<int>(4));
            }
            var open = groupOpenPages[drawGroupId];

            int page = -1;
            if (open.Count > 0)
            {
                page = open[open.Count - 1];
            }
            else
            {
                if (freePages.Count == 0)
                    return -1;
                page = freePages.Pop();
                PageCounts[page] = 0;
                PageDrawGroup[page] = drawGroupId;
                PageUniformEmitter[page] = life.EmitterSlot;
                PageHasExpired[page] = 0;

                pageActiveIndex[page] = ActivePages.Length;
                ActivePages.AddNoResize(page);

                pageGroupIndex[page] = pages.Count;
                pages.Add(page);

                pageOpenIndex[page] = open.Count;
                open.Add(page);
            }

            if (PageUniformEmitter[page] != life.EmitterSlot)
                PageUniformEmitter[page] = -1;

            int local = PageCounts[page]++;
            if (local + 1 == PageSize)
                RemoveFromOpen(open, page);

            int slot = page * PageSize + local;
            Positions[slot] = Previous[slot] = position;
            Velocities[slot] = velocity;
            Life[slot] = life;
            if (Has3DColumns)
            {
                Size3D[slot] = size3D;
                Rotation3D[slot] = rot3D;
            }
            if (life.Age + 1e-6f >= life.Lifetime)
            {
                PageHasExpired[page] = 1;
                ExpiredFlag[0] = 1;
            }
            TotalAlive++;
            return slot;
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
            if (count == 0)
            {
                if (groupId >= 0)
                {
                    RemoveFromOpen(groupOpenPages[groupId], page);
                    RemoveFromGroup(groupPages[groupId], page);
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
                PageHasExpired[page] = 0;
                freePages.Push(page);
            }
            else if (oldCount == PageSize && groupId >= 0 && pageOpenIndex[page] < 0)
            {
                var open = groupOpenPages[groupId];
                pageOpenIndex[page] = open.Count;
                open.Add(page);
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
            PageCounts.Dispose();
            PageDrawGroup.Dispose();
            PageUniformEmitter.Dispose();
            PageHasExpired.Dispose();
            ExpiredFlag.Dispose();
            ActivePages.Dispose();
        }
    }
}
