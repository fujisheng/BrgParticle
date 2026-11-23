# API Reference（公共接口手册）

本文档列出 `com.fujisheng.brgparticle` 的全部对外命名空间与核心 C# API。日常业务开发只需引入 `using BrgParticle;`。

---

## 1. 命名空间架构

| 命名空间 | 程序集 | 职责 |
| :--- | :--- | :--- |
| `BrgParticle` | `BrgParticle.Runtime` | 业务层公共 API：`ParticleWorld`、`EffectHandle`、`SpawnOptions`、`ParameterOverride`、`ParticleBudget`、`ParticleStats`、`ParticleEffectAsset`、`BakedEffectAsset`、`ParticleWorldBehaviour`、`EmitterAuthoring`、`ParticleEffectPresentationSystem` |
| `BrgParticle.Runtime.Simulation` | `BrgParticle.Runtime` | 资产编译器（`EffectCompiler`、`CompiledEffect`、`EffectValidationReport`）与 Burst 仿真内核 |
| `BrgParticle.Runtime.Rendering` | `BrgParticle.Runtime` | `BatchRendererGroup` 直接/间接合批与渲染快照 |
| `BrgParticle.Runtime.Compute` | `BrgParticle.Runtime` | GPU Compute 粒子与拖尾仿真管线 |
| `BrgParticle.Runtime.Playback` | `BrgParticle.Runtime` | GPU 驻留量化烘焙播放器 |
| `BrgParticle.Runtime.Urp` | `BrgParticle.Runtime` | URP `ParticleRendererFeature` |
| `BrgParticle.Editor.Authoring` | `BrgParticle.Editor` | Inspector、预览窗口与工程校验（`ParticleSetup`） |
| `BrgParticle.Editor.Baking` | `BrgParticle.Editor` | 离线烘焙 API（`ParticleBaker`、`BakeOptions`、`BakeResult`） |
| `BrgParticle.Editor.Migration` | `BrgParticle.Editor` | Shuriken 迁移分析与转换 API（`ParticleSystemImporter`、`MigrationReport`） |
| `BrgParticle.Editor.Build` | `BrgParticle.Editor` | 构建期 Shader 变体裁剪（`ParticleShaderStripper`） |

---

## 2. `ParticleWorld`（运行时核心控制器）

命名空间：`BrgParticle`

`ParticleWorld` 是粒子仿真、拖尾更新、烘焙回放与 BRG 渲染提交的统一管理器。实现 `IDisposable`，销毁时**必须**调用 `Dispose()` 释放 NativeArray 与 GPU `GraphicsBuffer`。

### 常量与构造函数
- `public const float FixedDelta = 1f / 60f;` — 固定仿真步长（60 Hz）。
- `public const int MaxFixedSteps = 4;` — 单次 `Advance` 允许的最大子步数（防止卡顿引发螺旋追帧）。
- `public ParticleWorld(ParticleBudget capacity = default, bool enableRendering = true)`
  - `capacity`：传 `default` 时自动采用 `ParticleBudget.Default`。
  - `enableRendering`：设为 `false` 可用于无头（Headless）仿真、单元测试或纯服务端模拟。

### 特效生成与生命周期控制
- `public EffectHandle Spawn(ParticleEffectAsset effect, in SpawnOptions options)`
  - 生成一个实时模拟特效。首次使用某 `ParticleEffectAsset` 时自动编译并缓存曲线表。
  - 返回 `EffectHandle`；若资产无效或超过 `ParticleBudget.Emitters` 上限，返回 `default`（`handle.IsValid == false`）。
  - **注意**：禁止在 `ParticleEventRaised` 回调期间递归调用 `Spawn`（请使用 SubEmitter）。
- `public EffectHandle Spawn(BakedEffectAsset clip, in SpawnOptions options)`
  - 生成一个离线烘焙特效实例。若 `clip.SupportsGpuPlayback == true` 且平台支持 Compute/RawBuffer，自动进入 GPU 驻留回放管线（`GpuBakedPlayer`）。
- `public bool IsAlive(EffectHandle handle)`
  - 查询句柄对应的特效实例是否仍然有效存活。
- `public ParticleBackend GetBackend(EffectHandle handle)`
  - 查询该实例实际运行在 `ParticleBackend.Compute` 还是 `ParticleBackend.Burst`（自动路由模式下可用来诊断是否回退）。
- `public ParticleCommandStatus EmitBurst(EffectHandle handle, int emitterIndex, int count)`
  - 向指定发射器追加一次即时爆发发射。
- `public ParticleCommandStatus SetParameter(EffectHandle handle, in ParameterOverride value)`
  - 运行时修改特效参数：
    - `ParticleParameter.RateMultiplier`（`Scalar` 范围 `[0, 10]`）
    - `ParticleParameter.PlaybackSpeed`（`Scalar` 范围 `[0, 10]`）
    - `ParticleParameter.Tint`（`Tint` 颜色）
    - `ParticleParameter.Transform`（`Matrix` 世界变换矩阵；会解除 `Follow` 绑定）
- `public ParticleCommandStatus Pause(EffectHandle handle)` / `Resume(EffectHandle handle)`
  - 暂停或恢复仿真与烘焙时钟。
- `public ParticleCommandStatus Stop(EffectHandle handle)`
  - 停止发射新粒子，已存活粒子继续走完生命周期后自动回收。
- `public ParticleCommandStatus Clear(EffectHandle handle)`
  - 立即销毁该特效及其所有存活粒子与拖尾。
- `public ParticleCommandStatus Seek(EffectHandle handle, float time)`
  - 仅适用于 `BakedEffectAsset` 实例：将播放进度跳转到指定秒数。

### 步进、事件与监控
- `public int Advance(float seconds)`
  - 按 `FixedDelta` 推进仿真与拖尾并发布当前帧 BRG 渲染数据；返回本帧实际执行的固定步数。
  - 若在渲染回调上下文（`RenderPipelineManager.beginContextRendering` 期间）被调用，会自动累加时间并延后到下一次安全时机执行。
- `public event Action<ParticleEvent> ParticleEventRaised`
  - 订阅粒子 `Birth` / `Death` / `Collision` 事件（仅在 Burst 后端发射事件通知）。
- `public ParticleStats GetStats()`
  - 获取当前活跃特效、发射器、粒子、分页、拖尾段数、DrawGroups、GPU 缓冲占用（`RenderBufferBytes`）、累计上传字节（`UploadedBytes`）与丢弃计数（`DroppedParticles` 等）。
- `public void Dispose()`
  - 释放全部原生内存与 GPU 缓冲区。

---

## 3. 核心数据结构（`BrgParticle`）

### `SpawnOptions`
| 字段 | 类型 | 说明 |
| :--- | :--- | :--- |
| `Matrix` | `Matrix4x4` | 初始世界变换矩阵 |
| `Follow` | `Transform` | 可选跟随 Transform（每帧自动同步世界矩阵） |
| `CustomSpace` | `Transform` | 当发射器 `Space == ParticleSpace.Custom` 时的自定义参考系 |
| `Seed` | `uint` | 随机种子（保证跨平台/同配置确定性） |
| `Backend` | `ParticleBackend` | `Automatic`（默认）/ `Burst` / `Compute` |

便捷构造：`SpawnOptions.At(Vector3 position, uint seed = 1)`

### `ParticleBudget`
所有上限在构造 `ParticleWorld` 时做一次性预分配，运行期零扩容尖刺：

| 字段 | 默认值 | 上限 | 说明 |
| :--- | ---: | ---: | :--- |
| `Particles` | `100,000` | `1,048,576` | 世界内最大同时存活粒子槽位 |
| `Emitters` | `8,192` | `32,768` | 最大同时活跃发射器数 |
| `Trajectories` | `10,000` | `65,536` | 最大同时活跃拖尾/丝带轨迹数 |
| `PointsPerTrajectory` | `16` | `256` | 每条轨迹最大采样点数 |
| `EventsPerTick` | `4,096` | `65,536` | 单步最大命令与事件队列容量 |
| `SubEmitterDepth` | `4` | `32` | 子发射器最大递归深度 |
| `DrawGroups` | `512` | `8,192` | 最大 BRG 合批组数（材质/几何/混合组合） |
| `Cameras` | `8` | `32` | Compute 后端最大同时渲染相机数 |

### 核心枚举
- **`ParticleBackend`**：`Automatic`, `Burst`, `Compute`
- **`ParticleSpace`**：`World`, `Local`, `Custom`
- **`EmissionShape`**：`Point`, `Box`, `Sphere`, `Cone`, `MeshSurface`, `Hemisphere`, `Circle`, `Edge`, `Donut`
- **`ParticleGeometry`**：`Billboard`, `AxialBillboard`, `VelocityBillboard`, `Mesh`, `Trail`, `HorizontalBillboard`, `VerticalBillboard`
- **`ParticleBlend`**：`Alpha`, `Additive`, `WeightedOit`, `DepthBuckets`, `SceneSortedAlpha`, `AlphaClip`, `Distortion`
- **`ParticleCollision`**：`Disabled`, `Plane`, `Sphere`, `Box`, `Scene`
- **`ParticleTrailMode`**：`Off`, `Particle`, `Emitter`, `Ribbon`
- **`TrailTextureMode`**：`Stretch`, `Tile`, `DistributePerSegment`, `RepeatPerSegment`

---

## 4. 组件与 ECS 集成（`BrgParticle`）

- **`ParticleWorldBehaviour` (`MonoBehaviour`)**：场景级宿主组件，在 `LateUpdate` 中自动推进 `ParticleWorld`；勾选 `ShareWithEcs` 可与 ECS 共享同一渲染世界。
- **`EmitterAuthoring` (`MonoBehaviour`)**：挂载在特效节点上，支持 `Effect` / `BakedEffect`、`PlayOnEnable`、`ClearOnDisable`、`Seed`、`Backend` 与 `CustomSpace`；同时作为 ECS Baker 源组件。
- **`ParticleEffectSource` (`IComponentData`)** & **`ParticleEffectPresentationSystem` (`SystemBase`)**：ECS 数据组件与呈现系统，自动根据 `LocalToWorld` 驱动 `ParticleWorld`。
- **`ParticleBakeParameters` (`MonoBehaviour`)**：供离线烘焙动画驱动 `RateMultiplier`、`SizeMultiplier`、`Tint` 时挂载使用。

---

## 5. 资产校验与编辑器 API

### `BrgParticle.Runtime.Simulation.EffectCompiler`
```csharp
bool ok = EffectCompiler.TryCompile(asset, out CompiledEffect compiled, out EffectValidationReport report);
```
可在构建管线或单元测试中提前验证 `ParticleEffectAsset` 参数合法性与子发射器环检测。

### `BrgParticle.Editor.Migration.ParticleSystemImporter`
```csharp
MigrationReport report = ParticleSystemImporter.Analyze(shurikenPrefab);
ConversionResult res = ParticleSystemImporter.ConvertCopy(shurikenPrefab, "Assets/Vfx/MyEffect.asset",
    new ConversionOptions { WriteJsonReport = true, ConvertUrpMaterialsToUber = true });
```

### `BrgParticle.Editor.Baking.ParticleBaker`
```csharp
var opts = BakeOptions.Default;
opts.Duration = 2.0f;
opts.FramesPerSecond = 30;
opts.Loop = true;
BakeResult res = ParticleBaker.Bake(effectAsset, in opts);
```
