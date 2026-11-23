# Changelog

All notable changes to `com.fujisheng.brgparticle` are documented in this file.

## [2.0.0] - 2026-11-23

### Package & Namespace Architecture
- Standardized package identifier to `com.fujisheng.brgparticle` (display name: **BRG Particle**).
- Organized assemblies and namespaces cleanly:
  - Public gameplay/runtime API under root namespace `BrgParticle`.
  - Internal/subsystem runtime namespaces under `BrgParticle.Runtime.{Simulation,Rendering,Compute,Playback,Urp}`.
  - Editor tooling under `BrgParticle.Editor.{Authoring,Baking,Migration,Build}`.
  - Test & sample assemblies under `BrgParticle.Tests` and `BrgParticle.Samples`.
- Standardized all shaders, macros, and `Resources` paths under `BrgParticle/*` (`BrgParticle/Standard`, `BrgParticle/Uber`, `BrgParticle/TrailStrip`, `BrgParticle/Oit`, `BrgParticle/Under`, `BrgParticle/Distortion`, `Hidden/BrgParticle/Composite`, `Packages/com.fujisheng.brgparticle/ShaderLibrary/BrgParticleInput.hlsl`).

### Major Rendering & Feature Upgrades
- **Full Modern GPU Pipeline (`#pragma target 4.5`)**: Unified `BatchBufferTarget.RawBuffer` + Compute + `BatchDrawCommandIndirect` across Desktop (Metal / D3D12 / Vulkan), iOS (Metal), and Android (Vulkan).
- **Compact 32-Byte Billboard / 48-Byte Extended DOTS Layout**: Packed fp16 RGBA color, rotation, age01, flipbook frame, and random seed into `_ParticlePacked` (`uint4`).
- **Built-in `BrgParticle/Uber` Shader & Custom HLSL Support**: Supports Mask Map, Dissolve with `Custom1.x`, Fresnel Rim, HDR Emission, Flipbook Blending, Soft Particles, Simple Lit, and custom user HLSL shaders tagged `"BrgParticle" = "True"`.
- **Extended Shuriken Parity Modules**: Added Velocity over Lifetime (Linear/Orbital/Radial), Limit Velocity (Drag), Force over Lifetime, 3D Start Size & 3D Size/Rotation over Lifetime, Color/Size by Speed, Custom Data 1 & 2, 3D Simplex & Curl Noise, 9 Emission Shapes (including Vose Alias Table O(1) Mesh Surface sampling), Rate over Distance, Inherit Velocity, Tight Octagon Quads, and Sub-Emitter Inheritance.
- **GPU-Resident Quantized Baked Playback (`BakedEffectAsset` v2)**: 24-byte quantized keyframes evaluated directly on GPU Compute (`BakedSim.compute`) with `BatchDrawCommandIndirect` (~56 KB/frame for 500 instances / 100k particles).
- **URP RenderGraph Integration**: Deferred Compute Pack/Cull and Weighted OIT / Distortion / Under passes via `ParticleRendererFeature`.
- **Editor Tooling**: Added `ParticleSystem` analyzer & converter (`Tools > BRG Particle > Migrate Particle System`), setup validator (`Tools > BRG Particle > Validate Rendering Setup`), live preview window, and automatic Shader variant stripper (`ParticleShaderStripper`).

### General-Purpose Performance Optimizations
- **Page-Pool & Simulation Hot Path**: Added `PageHasExpired` / `ExpiredFlag` O(1) reclaim skip, O(1) swap-back group page removal and open-page reuse, precomputed `StaticSimFlags` / `GeometryExtent` / `ConstantCurves`, cached `LastRootMatrix` & `InverseEmitterMatrix`, and hoisted `Physics.gravity`.
- **Zero-Copy Direct-to-GPU-Ring Particle & Trail Strip Packing**: Parallel Burst workers write particle instances AND trail strip vertices/headers (supporting both constant and curved width/color) directly into triple-buffered `GraphicsBuffer.LockBufferForWrite` rings with zero intermediate staging copies and zero write-combined reads.
- **O(1) `TrailStore`**: Replaced O(N) `active.Remove` with swap-back `activePos` and eliminated `Dictionary<long, int> ribbonLocations` in favor of O(1) slot-indexed tracking.
- **Multi-Threaded 4-Wide SIMD BRG Culling**: Upgraded `BrgRegistry.OnPerformCulling` with `PlanePack` 4-wide SIMD frustum culling and parallel chunked culling (`ParallelDirectCullJob` + `MergeDirectCullJob`) for large direct workloads.
- **GPU Compute & Shader Tuning**: Compressed GPU `TrackPoint` from 48 B to 32 B (-33% trail buffer traffic), added `ActiveTracks + DispatchIndirect` for `SampleTrails` / `PackTrails` / `CullTrails`, eliminated idle `_EmitterCounts` global atomic contention, added `Emitter.flags` fast paths, guarded `sincos` when `rotZ == 0`, eliminated redundant endpoint `Load3` in `TrailStripVert`, and trimmed `BrgParticle/Uber` vertex/varying footprint via `BRGPARTICLE_GEOM_EXTENDED`.
