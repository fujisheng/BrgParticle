# Getting Started（快速上手）

本文档介绍如何在 Unity 6 URP 项目中安装、配置并在 5 分钟内运行 `com.fujisheng.brgparticle`。

---

## 1. 环境要求

- **Unity 版本**：Unity `6000.3` 及以上（推荐 `6000.3.22f1`）
- **渲染管线**：URP `17.3.0+`（Forward / Forward+ 均支持）
- **依赖包**（通过 `package.json` 自动拉取）：
  - `com.unity.burst` (`1.8.30+`)
  - `com.unity.collections` (`2.6.8+`)
  - `com.unity.entities` (`1.4.8+`)
  - `com.unity.mathematics` (`1.3.3+`)
  - `com.unity.render-pipelines.universal` (`17.3.0+`)
- **目标平台与图形 API**：
  - macOS：Metal（ARM64 / Apple Silicon）
  - Windows：Direct3D 12 / Vulkan
  - iOS：Metal（IL2CPP）
  - Android：Vulkan（ARM64 / IL2CPP）

---

## 2. 安装包

### 方式 A：通过 Git URL（推荐）
在 Unity Editor 中打开 **Window > Package Manager > + > Add package from git URL...**，输入：
```text
https://github.com/fujisheng/BrgParticle.git
```
或在工程的 `Packages/manifest.json` 中添加（支持 `#v2.0.0` 版本标签锁定）：
```json
{
  "dependencies": {
    "com.fujisheng.brgparticle": "https://github.com/fujisheng/BrgParticle.git#v2.0.0"
  }
}
```

### 方式 B：通过本地目录（本地开发集成）
在工程的 `Packages/manifest.json` 中添加：
```json
{
  "dependencies": {
    "com.fujisheng.brgparticle": "file:../../Packages/com.fujisheng.brgparticle"
  }
}
```
或在 Unity Editor 中打开 **Window > Package Manager > + > Add package from disk...**，选择 `com.fujisheng.brgparticle/package.json`。

### 方式 C：通过 UPM `.tgz` 压缩包
打开 **Package Manager > + > Add package from tarball...** 选择 `com.fujisheng.brgparticle-2.0.0.tgz`。

---

## 3. 工程必备配置（一次性）

执行以下三项配置，或点击菜单 **`Tools > BRG Particle > Validate Rendering Setup`** 一键检查：

1. **开启 BRG Shader 变体保留（重要！）**
   - 打开 **Edit > Project Settings > Graphics**
   - 将 **BatchRendererGroup Variants** 设置为 **`Keep All`**（否则发布构建会裁剪 `DOTS_INSTANCING_ON` 变体导致粒子不可见）。
2. **添加 URP `ParticleRendererFeature`**
   - 选中项目使用的 `UniversalRendererData`（URP Renderer Asset）
   - 点击 **Add Renderer Feature > Particle Renderer Feature**（命名空间 `BrgParticle.Runtime.Urp`）
   - 该 Feature 负责：
     - 驱动 GPU Compute / GPU Baked 的 RenderGraph `Pack + Cull` 异步调度
     - 渲染 `WeightedOit`（加权顺序无关透明）、`Distortion`（屏幕扰动）与 `AdditiveBeforeOit` 通道
3. **可选：开启 Depth / Opaque Texture**
   - 若特效使用 **Soft Particles**（`_SoftDistance > 0`）或 **`WeightedOit`**，在 URP Asset 上勾选 **Depth Texture**。
   - 若特效使用 **`Distortion`**（扭曲扰动），在 URP Asset 上勾选 **Opaque Texture**。

---

## 4. 三种接入方式

### 方式 1：组件拖拽（零代码，适合美术/关卡）
1. 在场景中创建一个空物体，挂载 **`ParticleWorldBehaviour`**（建议每个场景一个全局实例，可调节 `Capacity` 预算）。
2. 右键 Project 窗口选择 **Create > BRG Particle > Effect** 创建 `ParticleEffectAsset`（或使用迁移工具从 Shuriken 转换）。
3. 在特效挂点物体上挂载 **`EmitterAuthoring`**，将 `Effect`（或 `BakedEffect`）与 `Host` 拖入槽位，勾选 `PlayOnEnable`。
4. 进入 Play Mode 即可自动播放与合批渲染。

### 方式 2：纯 C# 代码控制（推荐用于高频弹幕/技能/对象池）
```csharp
using BrgParticle;
using UnityEngine;

public class SkillVfxManager : MonoBehaviour
{
    [SerializeField] private ParticleEffectAsset hitEffect;
    [SerializeField] private BakedEffectAsset explosionBaked;

    private ParticleWorld world;

    private void Awake()
    {
        var budget = ParticleBudget.Default;
        budget.Particles = 100_000;
        budget.Emitters = 4096;
        world = new ParticleWorld(budget);
    }

    public EffectHandle SpawnHit(Vector3 pos, Color tint)
    {
        var options = SpawnOptions.At(pos, seed: (uint)Time.frameCount + 1u);
        options.Backend = ParticleBackend.Automatic; // 或显式指定 Burst / Compute
        EffectHandle handle = world.Spawn(hitEffect, in options);

        world.SetParameter(handle, new ParameterOverride
        {
            Parameter = ParticleParameter.Tint,
            Tint = tint
        });
        return handle;
    }

    public EffectHandle SpawnBakedExplosion(Vector3 pos)
    {
        // 自动走 GPU 驻留量化回放（GpuBakedPlayer），单实例仅占 64 B CPU 上传
        return world.Spawn(explosionBaked, SpawnOptions.At(pos));
    }

    private void LateUpdate()
    {
        world.Advance(Time.deltaTime);
    }

    private void OnDestroy()
    {
        world?.Dispose();
    }
}
```

### 方式 3：Unity Entities / ECS SubScene 接入
1. 场景（或 SubScene）中的 `EmitterAuthoring` 会在 Baking 时自动通过 `EmitterBaker` 转换为 `ParticleEffectSource` 组件。
2. `ParticleEffectPresentationSystem`（位于 `PresentationSystemGroup`）自动管理特效生命周期与 `LocalToWorld` 同步。
3. 若同时存在 GameObject 侧 `ParticleWorldBehaviour`，勾选 `ShareWithEcs = true`（默认开启）即可让 GameObject 与 ECS 共享同一个 `ParticleWorld` 与 BRG 合批表。

---

## 5. 导入内置示例

在 **Package Manager** 中选中 **BRG Particle**，展开 **Samples** 面板可导入：
- **Particle Showcase**：展示实时特效、拖尾、丝带、烘焙回放及 Uber 材质效果。
- **Particle Stress**：可配置发射器数、粒子数与拖尾规模的压力测试场景。
