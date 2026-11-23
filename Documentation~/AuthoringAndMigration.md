# Authoring, Migration & Baking（资产制作、Shuriken 迁移与离线烘焙）

本指南面向特效美术（VFX Artist）与技术美术（TA），说明如何制作 `ParticleEffectAsset`、从 Unity 原生 `ParticleSystem` 一键迁移，以及使用离线 GPU 量化烘焙提升大批量特效性能。

---

## 1. 创建与编辑 `ParticleEffectAsset`

1. 在 Project 窗口右键：**Create > BRG Particle > Effect**。
2. 选中资产后，Inspector 自动渲染自定义编辑器（`ParticleEffectInspector`），支持多发射器管理、参数合法性实时校验，以及一键打开 **`Particle Preview`** 独立实时预览窗口。
3. 常用核心模块：
   - **Emission**：支持 `Rate`（按时间）、`RateOverDistance`（按移动距离）、`Bursts`（多时刻爆发，含 Cycle/Interval/Probability）、`Prewarm` 与 `StartDelay`。
   - **Shape**：支持 `Point`、`Box`、`Sphere`、`Hemisphere`、`Cone`、`Circle`、`Edge`、`Donut` 与 `MeshSurface`（编译期预构建 Vose Alias Table，发射期 O(1) 严格按三角形面积加权采样，网格需开启 Read/Write）。
   - **Motion & Forces**：支持 `Speed`、`VelocityOverLifetime`（标量倍率 + 3D Linear / Orbital / Radial）、`LimitVelocity`（阻尼 Drag + 速度上限）、`ForceOverLifetime`、`GravityModifier`、`InheritVelocity`（Initial / Current）及 **3D Simplex / Curl Noise**。
   - **Appearance & 3D**：支持 `ColorOverLifetime`、`SizeOverLifetime`（标量或 3D XYZ 分轴）、`RotationOverLifetime`（Z 轴角速度或 3D 旋转）、`ColorBySpeed`、`SizeBySpeed`、`Flipbook`（TilesX×TilesY、Cycles / FPS、SingleRow、随机起始帧与帧间混合）以及 **`CustomData1` / `CustomData2`**（4 通道曲线直通 Shader）。
   - **Geometry & Overdraw 优化**：
     - 除标准 `Billboard`、`HorizontalBillboard`、`VerticalBillboard`、`AxialBillboard`、`VelocityBillboard`、`Mesh` 外，所有 Billboard 均支持勾选 **`UseTightQuad`**（8 顶点切角八边形，减少约 **21%** 透明边角 Overdraw，移动端 TBDR 收益显著）。
   - **Collision & SubEmitters**：支持解析碰撞体（`Plane` / `Sphere` / `Box`，Burst 与 Compute 双后端支持）与场景物理射线碰撞（`Scene`，Burst 后端支持）；支持 `Birth` / `Death` / `Collision` 触发子发射器及颜色/尺寸/旋转/生命周期继承。
   - **Trails & Ribbons**：支持 `Particle`（粒子拖尾）、`Emitter`（发射器拖尾）与 `Ribbon`（多通道丝带，支持 `RibbonCount`、`BreakDistance`、`MiterLimit`、`WidthOverLength`、`ColorOverLength`、`Tile` / `Stretch` UV）。

---

## 2. 使用内置 `BrgParticle/Uber` 材质

创建 Material 并将 Shader 设为 **`BrgParticle/Uber`**，无需编写任何 Shader 代码即可实现绝大部分常见特效需求：

| 模块 | 关键属性 | 说明 |
| :--- | :--- | :--- |
| **Base** | `_BaseMap`, `_BaseColor`, `_BaseScroll` | 基础贴图、HDR 乘色与 UV 滚动 |
| **Mask** | `_UseMask` (`_MASKMAP_ON`), `_MaskMap`, `_MaskScroll` | 独立遮罩通道（采样 `.g`），带独立 UV 滚动 |
| **Dissolve** | `_UseDissolve` (`_DISSOLVE_ON`), `_DissolveMap`, `_DissolveAmount`, `_DissolveUseCustom1X`, `_DissolveSoftness`, `_DissolveEdgeWidth`, `_DissolveEdgeColor` | 噪声溶解 + HDR 灼烧亮边；开启 `_DissolveUseCustom1X` 后自动叠加粒子 `Custom1.x` 曲线驱动溶解进度 |
| **Fresnel Rim** | `_UseFresnel` (`_FRESNEL_ON`), `_FresnelColor`, `_FresnelPower` | 视角菲涅尔边缘光（特别适合 `Mesh` 粒子） |
| **Emission & Lit** | `_EmissionColor`, `_ParticleLit` (`BRGPARTICLE_LIT`) | HDR 自发光；简单光照（主光阴影 + SH 环境光 + 附加光） |
| **Rendering** | `_AlphaClip`, `_UseSoft`, `_UseFlipbook`, `_Cull`, `_Src`, `_Dst`, `_ZWrite` | 与 `ParticleEmitterSettings` 自动同步，未启用的功能在编译期通过 `shader_feature_local` 零开销剔除 |

> **提示**：对于不使用溶解/遮罩/菲涅尔的普通面片粒子，直接留空 `Material`（或赋予标准 URP Unlit 贴图材质）会自动走极简的 `BRGPARTICLE_COMPACT_BILLBOARD` 变体，拥有最低的寄存器占用与最高 GPU 吞吐。

---

## 3. 从 Unity 原生 `ParticleSystem`（Shuriken）迁移

1. 打开菜单：**`Tools > BRG Particle > Migrate Particle System`**。
2. 拖入包含 `ParticleSystem` 的 Prefab 或场景节点，点击 **Analyze**：
   - 自动扫描整个节点层级，输出支持项、近似映射项与不兼容项清单（`MigrationReport`）。
3. 勾选 **`Convert URP Materials to Uber`**（可选：自动将 URP Particle 材质映射为 `BrgParticle/Uber` 材质副本）与 **`Write JSON Report`**。
4. 点击 **Convert Copy**：
   - **不修改原始 Prefab**，在目标目录生成全新的 `ParticleEffectAsset` 及（可选）转换后的材质与 JSON 报告。
5. 使用 **`Particle Preview`** 或在场景挂载 `EmitterAuthoring` 对比原效果并微调。

---

## 4. 离线 GPU 量化烘焙（`ParticleBaker` & `BakedEffectAsset`）

### 适用场景
- 同屏存在 **50 ~ 1,000+** 份相同或相似的爆发、魔法阵、技能命中、环境光晕等特效。
- 特效不依赖实时动态碰撞（`ParticleCollision.Scene`），且粒子形态为 Billboard / Mesh。

### 烘焙原理与收益
- `ParticleBaker.Bake` 在编辑器中以确定性 60 Hz 步长模拟特效，并按目标帧率（支持整除 60 的帧率，如 `30 fps`）抽帧。
- 对满足条件的粒子帧自动执行 **24 字节量化压缩**（局部空间相对包围盒 16-bit 量化位置 + fp16 尺寸/颜色/旋转/年龄 + 帧间平滑插值索引 `NextIndex`），存入 `BakedEffectAsset` v2。
- 运行时全部关键帧数据**一次性常驻 GPU**，每帧 CPU 仅上传每个活跃实例的 **64 字节** 变换与播放进度（500 实例总上传量仅 **~32~56 KB/帧**），由 `BakedSim.compute` 直接在 GPU 上完成帧间插值、视锥裁剪与 `BatchDrawCommandIndirect` 绘制！
- 实测在 500 实例 / 100,000 运动粒子下，CPU `Update` 仅 **0.062 ms**，总帧耗时 **0.407 ms**（比 500 个原生 Shuriken 粒子快 **3.31×**，DrawCall 从 **502** 降至 **3**）。

### 烘焙代码示例（也可通过 `ParticleEffectInspector` 界面一键烘焙）
```csharp
using BrgParticle;
using BrgParticle.Editor.Baking;
using UnityEditor;

public static class MyEffectBakeTool
{
    public static void BakeSkill(ParticleEffectAsset source, string savePath)
    {
        var options = BakeOptions.Default;
        options.Duration = 1.5f;
        options.FramesPerSecond = 30;
        options.Loop = true;
        options.Budget = new ParticleBudget { Particles = 2000, Emitters = 8, Trajectories = 64 };

        var result = ParticleBaker.Bake(source, in options);
        if (!result.Succeeded)
        {
            UnityEngine.Debug.LogError(result.Error);
            return;
        }
        AssetDatabase.CreateAsset(result.Asset, savePath);
        AssetDatabase.SaveAssets();
    }
}
```
> **注意**：含实时拖尾/丝带的烘焙资产会自动使用 CPU 回放路径（`SupportsGpuPlayback == false`），同样支持 `Seek`、`Loop` 与确定性重放；纯粒子（Billboard/Mesh）自动启用 GPU 量化回放路径。
