# BRG Particle (`com.fujisheng.brgparticle`)

**BRG Particle** 是一个面向 Unity 6 / URP（Universal Render Pipeline）的现代数据导向高性能粒子与拖尾系统，基于 **Burst SIMD + Compute Shader + BatchRendererGroup (Direct & Indirect) + GPU 驻留量化烘焙回放** 构建，目标平台覆盖 **Desktop（Metal / D3D12 / Vulkan）**、**iOS（Metal）** 与 **Android（Vulkan）**。

核心设计目标：
- **极简 DrawCall**：按渲染键（`DrawKey`）自动合批，1,000 个同材质发射器仅需 **1~3 次 DrawCall**（原生 `ParticleSystem` 为 1,000+ 次）。
- **零托管 GC 与零中转拷贝**：粒子与拖尾网格通过 Burst 多线程直接写入三缓冲 GPU Ring（`LockBufferForWrite`），或全程驻留 GPU Compute + `BatchDrawCommandIndirect` 渲染。
- **内置 Uber Shader 与自定义 HLSL 支持**：开箱提供 `BrgParticle/Standard`、`BrgParticle/Uber`（支持 Mask、Dissolve、Custom1/Custom2、Fresnel、Emission、Soft Particles、Flipbook Blending、Simple Lit）及完整公共头文件 `BrgParticleInput.hlsl`。
- **兼容 GameObject 与 Entities/ECS 双工作流**：提供 `ParticleWorldBehaviour`、`EmitterAuthoring`、`ParticleEffectPresentationSystem` 与纯代码 `ParticleWorld` 四种接入方式。
- **一键 Shuriken 迁移与离线量化烘焙**：可将现有 Unity `ParticleSystem` 资产无损分析并迁移为 `ParticleEffectAsset`，亦可将复杂循环/爆发特效离线烘焙为 `BakedEffectAsset`（24 B 量化帧），在 GPU 上以微秒级 CPU 开销批量回放数百实例。

---

## 快速安装（Unity Package Manager）

在 Unity Editor 中打开 **Window > Package Manager > + > Add package from git URL...**，输入：

```text
https://github.com/fujisheng/BrgParticle.git
```

或在工程的 `Packages/manifest.json` 中固定版本号：

```json
{
  "dependencies": {
    "com.fujisheng.brgparticle": "https://github.com/fujisheng/BrgParticle.git#v2.0.0"
  }
}
```

> 安装后请按 [GettingStarted.md](Documentation~/GettingStarted.md) 完成 **Graphics Settings (`BatchRendererGroup Variants = Keep All`)** 与 URP **`ParticleRendererFeature`** 配置（或点击菜单 **`Tools > BRG Particle > Validate Rendering Setup`** 一键自检）。

---

## 核心性能一览（Apple M4 Metal / IL2CPP Release / 960×540）

与 Unity 原生 `ParticleSystem`（Shuriken）在**同粒子数、同发射器数、同三角形与像素覆盖**下的实测对比（详细方法论与全量数据见 [Documentation~/PerformanceReport.md](Documentation~/PerformanceReport.md)）：

| 场景 | 规模 | `BrgParticle` 帧耗时 P50 | Unity Shuriken 帧耗时 P50 | 加速比 | DrawCall 对比 |
| :--- | :--- | ---: | ---: | ---: | ---: |
| **大规模发射器 (`EmitterScale`)** | 1,000 发射器 / 100k 粒子 | **0.584 ms** (Burst) | 2.515 ms | **4.31×** | **3 vs 1,002** |
| **多材质动态噪声 (`MultiMaterial`)** | 1,000 发射器 / 100k 动态粒子 / 10 材质 | **1.091 ms** (Compute) / **2.509 ms** (Burst) | 3.090 ms | **2.83×** / **1.23×** | **12 vs 1,002** |
| **海量移动拖尾 (`MovingTrails`)** | 10,000 移动粒子拖尾 / 双相机 | **1.380 ms** (Compute) | 9.514 ms | **6.89×** | **8 vs 8** (CPU 主线程 **8.53×** 更快) |
| **高频丝带 (`RibbonScale`)** | 1,024 发射器 / 32k 粒子 / 2,048 丝带 | **0.825 ms** (Burst) | 2.861 ms | **3.47×** | **4 vs 2,050** |
| **批量特效回放 (`BakedScale`)** | 500 实例 / 100k 运动粒子 | **0.407 ms** (GpuBaked) | 1.348 ms | **3.31×** | **3 vs 502** |

---

## 文档导航

| 文档 | 内容说明 |
| :--- | :--- |
| [Documentation~/GettingStarted.md](Documentation~/GettingStarted.md) | 5 分钟快速上手：UPM 安装、URP 与 Graphics Settings 配置、MonoBehaviour / 代码 / ECS 三种接入示例 |
| [Documentation~/ApiReference.md](Documentation~/ApiReference.md) | 完整命名空间结构与 C# 公共 API 手册（`ParticleWorld`、`EffectHandle`、`ParticleBudget`、`ParticleEffectAsset`、`BakedEffectAsset` 等） |
| [Documentation~/AuthoringAndMigration.md](Documentation~/AuthoringAndMigration.md) | 资产制作、Shuriken 一键迁移工具、离线 GPU 量化烘焙（`ParticleBaker`）与 `BrgParticle/Uber` 材质指南 |
| [Documentation~/CustomShaders.md](Documentation~/CustomShaders.md) | 自定义手写 HLSL Shader 接入规范、`BrgParticleInput.hlsl` 接口、OIT/Distortion 自定义 Pass 与变体裁剪 |
| [Documentation~/SupportMatrix.md](Documentation~/SupportMatrix.md) | 平台 / 图形 API / Unity 版本要求、Burst vs Compute vs GpuBaked 后端自动选择与回退能力矩阵 |
| [Documentation~/PerformanceReport.md](Documentation~/PerformanceReport.md) | 完整性能对比报告（含与 Unity 原生 ParticleSystem 的逐项实测对比、架构优化原理解析与生产调优指南） |
| [CHANGELOG.md](CHANGELOG.md) | 版本更新日志与 v2.0.0 架构演进说明 |

---

## 命名空间概览

- `BrgParticle` — 面向业务与玩法代码的核心公开 API（`ParticleWorld`、`EffectHandle`、`SpawnOptions`、`ParticleBudget`、`ParticleEffectAsset`、`BakedEffectAsset`、`ParticleWorldBehaviour`、`EmitterAuthoring`、`ParticleEffectPresentationSystem`）
- `BrgParticle.Runtime.Simulation` — Burst 粒子仿真、分页对象池、编译器与曲线采样（`EffectCompiler`、`CompiledEffect`）
- `BrgParticle.Runtime.Rendering` — `BatchRendererGroup` 渲染注册表与直接/间接管线
- `BrgParticle.Runtime.Compute` — GPU Compute 粒子与拖尾仿真器
- `BrgParticle.Runtime.Playback` — GPU 驻留量化烘焙播放器
- `BrgParticle.Runtime.Urp` — URP `ParticleRendererFeature`（Weighted OIT / Distortion / Under / Compute RenderGraph Pass）
- `BrgParticle.Editor.Authoring` — Inspector、实时预览窗口、工程配置自检
- `BrgParticle.Editor.Baking` — 离线粒子烘焙器（`ParticleBaker`）
- `BrgParticle.Editor.Migration` — Unity `ParticleSystem` 迁移分析与转换器（`ParticleSystemImporter`）
- `BrgParticle.Editor.Build` — Shader 变体裁剪器（`ParticleShaderStripper`）
