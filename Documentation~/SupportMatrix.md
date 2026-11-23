# Support Matrix（平台、图形 API 与后端能力矩阵）

`com.fujisheng.brgparticle` v2.0.0 面向现代 GPU 管线设计，统一采用 `#pragma target 4.5`、`BatchBufferTarget.RawBuffer`、Compute Shader 与 `BatchDrawCommandIndirect`，不维护传统 OpenGL ES 3.0 / UBO 切片兼容分支。

---

## 1. 目标平台与构建验证状态

| 平台 | 图形 API | 脚本后端 | 最低要求 | 2.0.0 实测验证状态 |
| :--- | :--- | :--- | :--- | :--- |
| **macOS** | Metal | IL2CPP / Mono (ARM64) | macOS 13+ / Apple Silicon | **已通过**：IL2CPP Release StrictMode 构建 + 22/22 `ReleaseValidation` 渲染/功能探针 + 12 组 Shuriken 对比基准 |
| **iOS** | Metal | IL2CPP (ARM64) | iOS 15+ / A12+ | **已通过**：IL2CPP `StrictMode` Xcode 全量导出（0 Error / 0 Warning，Shader/Compute/URP 变体全编译） |
| **Android** | Vulkan | IL2CPP (ARM64) | Android 10+ / Vulkan 1.1+ | **已通过**：IL2CPP ARM64 `StrictMode` APK 全量构建（0 Error / 0 Warning，SPIR-V Shader/Compute 全编译） |
| **Windows** | Direct3D 12 / Vulkan | IL2CPP / Mono (x64) | SM 4.5+ / RawBuffer | 统一 HLSL 4.5 + RawBuffer + Indirect 契约（待 Windows 主机现场运行校验） |

---

## 2. 三大运行时后端对比与自动路由策略

当 `SpawnOptions.Backend == ParticleBackend.Automatic` 时，`ParticleWorld` 会根据特效使用的模块自动路由至最优后端；亦可通过 `SpawnOptions.Backend` 强制指定 `Burst` 或 `Compute`。

| 能力 / 特性 | **Burst (BRG Direct)** | **Compute (BRG Indirect)** | **GpuBaked (`BakedEffectAsset` v2)** |
| :--- | :---: | :---: | :---: |
| **仿真位置** | 多核 CPU Burst SIMD | 100% GPU Compute | 离线烘焙，GPU 帧间插值 |
| **裁剪方式** | 多核 4-Wide SIMD BRG 裁剪 | GPU Compute 逐粒子视锥裁剪 | GPU Compute 逐实例/粒子视锥裁剪 |
| **每帧 CPU→GPU 上传** | Direct-to-GPU-Ring（静态组 0 B；动态组 32 B/粒子） | **0 B**（仅脏发射器同步） | **64 B / 实例**（500 实例约 32~56 KB/帧） |
| **发射器形状（含 `MeshSurface`）** | 全部 9 种（含 Vose Alias `MeshSurface`） | 8 种（`MeshSurface` 自动路由至 Burst） | 支持（烘焙期展开） |
| **3D Simplex / Curl 噪声** | ✅ | ✅ | ✅（烘焙期展开） |
| **解析碰撞（Plane / Sphere / Box）** | ✅ | ✅ | ✅（烘焙期展开） |
| **场景物理射线碰撞（`Scene`）** | ✅（`RaycastCommand` 批处理） | 自动回退 Burst | 不支持（烘焙器报错提示） |
| **Velocity / Force Over Lifetime 扩展曲线 & 3D 尺寸/旋转** | ✅ | 自动回退 Burst | ✅（烘焙期展开） |
| **CustomData1 / CustomData2 曲线流** | ✅ | 自动回退 Burst | 仅基础颜色/尺寸/旋转 |
| **`BrgParticle/Uber` 与自定义 HLSL** | ✅ | ✅（不含 Custom1/2 扩展流） | ✅（Billboard/Mesh） |
| **粒子拖尾（`ParticleTrailMode.Particle`）** | ✅（Direct-to-GPU-Ring Strip） | ✅（32B `TrackPoint` + `ActiveTracks` Indirect） | CPU 烘焙回放路径 |
| **发射器拖尾（`Emitter`）与丝带（`Ribbon`）** | ✅（Direct-to-GPU-Ring Strip） | 自动回退 Burst | CPU 烘焙回放路径 |
| **子发射器（Birth / Death / Collision）** | ✅（含属性继承） | ✅（基础子发射器） | ✅（烘焙期展开） |
| **多相机独立视锥裁剪** | ✅（每次 `OnPerformCulling` 独立裁剪） | ✅（每相机独立双缓冲 Args/Visible Ring） | ✅ |
| **C# 事件回调 (`ParticleEventRaised`)** | ✅ | 自动回退 Burst（若订阅了事件） | 不触发 |
| **最佳适用场景** | 丝带、自定义 Uber+Custom1、场景碰撞、混合复杂曲线、中等规模静态/动态特效 | 万级以上移动粒子拖尾、多材质海量 3D 噪声动态粒子、极低 CPU 主线程预算 | 大批量重复播放的技能/爆发/光环/环境特效（50~1,000+ 实例） |

---

## 3. 混合模式与 URP RenderFeature 依赖

| `ParticleBlend` 模式 | 所需 URP 配置 | 降级行为（若未挂载 `ParticleRendererFeature`） |
| :--- | :--- | :--- |
| `Alpha` / `Additive` / `AlphaClip` | 无额外要求 | 直接渲染 |
| `DepthBuckets`（16 桶深度分批） | 无额外要求 | 直接渲染 |
| `SceneSortedAlpha`（逐粒子深度排序） | 无额外要求 | 直接渲染 |
| `WeightedOit`（加权顺序无关透明） | `ParticleRendererFeature` + Depth Texture + 浮点 RT 支持 | 自动安全降级为 `DepthBuckets` |
| `Distortion`（屏幕折射扰动） | `ParticleRendererFeature` + Opaque Texture | 自动安全降级为 `Alpha` |
| `Additive` + `AdditiveBeforeOit` | `ParticleRendererFeature` | 自动回退至常规 `Additive` |
