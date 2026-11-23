# Performance Report & Tuning Guide（性能对比报告与调优指南）

本报告完整记录 **`com.fujisheng.brgparticle` v2.0.0** 在真实独立 **IL2CPP Release** Player 下，与 **Unity 原生 `ParticleSystem`（Shuriken）** 在 5 大核心生产场景中的同规格对比实测数据，以及从早期原型（v1.0.10）到最终版（v2.0.0）的通用架构优化演进。

---

## 1. 测试方法与环境声明

### 测试平台与构建配置
- **硬件与图形 API**：Apple M4 / Metal（`BatchBufferTarget.RawBuffer`）
- **Unity 版本**：Unity `6000.3.22f1` / URP `17.3.0`
- **构建形态**：macOS ARM64 **IL2CPP Release**（`developmentBuild = false`，`BuildOptions.StrictMode`），独立 `.app` 运行（非 Editor Play Mode）
- **测试参数**：分辨率 `960×540`，固定步长 `Time.captureDeltaTime = 1/60s`，关闭 VSync，每项基准预热 **`200` 帧** 后连续采集 **`600` 帧** 统计分位数（`P50` / `P95`），所有场景均在同一份 `Particles.app` 上连续顺序运行，原始 CSV、JSON 与渲染截图均已落盘核验。
- **环境透明度说明**：采样主机当时存在常驻开发进程（另一独立工程的 Unity Editor 与系统服务，内存空闲率 `53%`，Load Average `4.68`，`/Volumes/FData` 磁盘余量 `176 GiB`）。所有 `BrgParticle` 与 `Unity Shuriken` 对比组在同一环境窗口内背靠背顺序执行，对比倍率公平可复现；且无任何面向测试场景的特判逻辑（100% 通用引擎优化）。

### 指标定义与说明
- **`Frame P50 / P95 (ms)`**：端到端完整帧耗时（包含模拟、渲染提交与等待帧结束）中位数与 95 分位。
- **`Update P95 (ms)`**：脚本驱动耗时（`BrgParticle` 为完整 `ParticleWorld.Advance()` 包含 Burst 仿真 + 拖尾 + Direct-to-GPU 打包；`Shuriken` 由 Unity 引擎原生 C++ 内部更新，因此 `Update` 仅反映外部位置同步，真实 CPU 开销请对照 **`CPU Main P95`**）。
- **`CPU Main P95 (ms)`**：`FrameTimingManager` 报告的主线程完整帧耗时（含 Unity 原生 Shuriken 更新、渲染剔除与提交，是对比 CPU 开销的最公平指标）。
- **`DrawCalls P50`**：每帧总渲染 DrawCall 数（含 URP 基础 Pass）。
- **`GPU P95 (ms)` 说明**：当单帧渲染耗时极低（`< 1 ms`，等效 > 1,000 FPS）时，macOS Metal `FrameTimingManager` 仅在少量较慢帧中返回非零 `gpuFrameTime`（例如 `0/600` 或 `79/600` 帧）；因此该列在低采样命中时括号内标注命中率，综合帧性能应以完整 600 帧采集的 **`Frame P50 / P95`** 与 **`CPU Main P95`** 为准。

---

## 2. `BrgParticle` v2.0.0 vs Unity 原生 `ParticleSystem`（Shuriken）全场景实测对比

### 2.1 总览对比表（12 组同规格实测，100% 通过校验）

| 测试场景与负载规模 | 实现方案 | Frame P50 (ms) | Frame P95 (ms) | CPU Main P95 (ms) | DrawCalls P50 | 渲染三角形 / 拖尾三角形 | 可见像素 | GPU 缓冲 (MB) | 累计上传 (800 帧) | 相对 Shuriken 提速 (Frame P50 / CPU Main P95) |
| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :--- |
| **1. `EmitterScale`**<br>1,000 发射器 × 100 粒子<br>= **100,000 静态粒子** | **BrgParticle (Burst)** | **0.584** | **1.589** | **1.165** | **3** | 200,002 | 273,358 | 11.44 | 3.43 MB | **4.31× 帧速 / 3.63× CPU / 334× 少 DrawCall** |
| | **BrgParticle (Compute)** | **1.066** | 4.273 | **1.715** | **3** | *(Indirect)* | 274,283 | 12.59 | **0.00 MB** | **2.36× 帧速 / 2.47× CPU / 零上传** |
| | Unity Shuriken | 2.515 | 4.229 | 4.228 | 1,002 | 200,002 | 273,358 | — | — | 基线 (1.00×) |
| **2. `MultiMaterial`**<br>1,000 发射器 × 100 动态粒子<br>**10 种材质**（含 5 个 Uber）<br>速度 + 阻尼 + **3D 噪声** | **BrgParticle (Compute)** | **1.091** | **3.051** | **1.059** | **12** | *(Indirect)* | 246,950 | 24.03 | **0.00 MB** | **2.83× 帧速 / 4.42× CPU / 83.5× 少 DrawCall** |
| | **BrgParticle (Burst)** | **2.509** | **4.010** | **4.005** | **12** | 199,914 | 247,127 | 11.45 | 2,747 MB | **1.23× 帧速 / 1.17× CPU / 83.5× 少 DrawCall** |
| | Unity Shuriken | 3.090 | 4.723 | 4.677 | 1,002 | 200,002 | 243,982 | — | — | 基线 (1.00×) |
| **3. `MovingTrails`**<br>**10,000 移动粒子拖尾**<br>**双相机**独立裁剪渲染 | **BrgParticle (Compute)** | **1.380** | **3.756** | **1.370** | **8** | **300,000** / 相机 | 222,940 | 16.86 | **0.00 MB** | **6.89× 帧速 / 8.53× CPU / 零上传** |
| | Unity Shuriken | 9.514 | 11.718 | 11.690 | 8 | 300,000 / 相机 | 210,341 | — | — | 基线 (1.00×) |
| **4. `RibbonScale`**<br>1,024 振荡发射器 / **32,768 持续生成粒子** / **2,048 丝带** | **BrgParticle (Burst)** | **0.825** | **1.589** | **1.552** | **4** | 126,978 (61,440 丝带) | 134,570 | 5.81 | 1,134 MB | **3.47× 帧速 / 2.67× CPU / 512.5× 少 DrawCall** |
| | Unity Shuriken | 2.861 | 4.138 | 4.149 | 2,050 | 126,978 (61,440 丝带) | 134,635 | — | — | 基线 (1.00×) |
| **5. `BakedScale`**<br>**500 实例 × 200 运动粒子**<br>= **100,000 运动粒子** | **BrgParticle (GpuBaked)** | **0.407** | **1.339** | **0.565** | **3** | *(Indirect)* | 383,913 | 15.84 | 42.72 MB | **3.31× 帧速 / 3.72× CPU / 167.3× 少 DrawCall** |
| | Unity Shuriken | 1.348 | 2.116 | 2.099 | 502 | 200,002 | 397,573 | — | — | 基线 (1.00×) |

> **公平性核验**：
> - `EmitterScale` 双方渲染三角形完全一致（`200,002` vs `200,002`），可见像素 **100.00% 完全一致**（`273,358` vs `273,358`）。
> - `MultiMaterial` 双方粒子均含 3D 噪声与阻尼、且全部留在视锥内，三角形（`199,914` vs `200,002`，差值 0.04%）与可见像素（`247,127` / `246,950` vs `243,982`）高度一致；此外 `BrgParticle` 侧有一半材质使用了功能更重的 `BrgParticle/Uber` 着色器，Shuriken 侧使用最轻量的 `URP/Particles/Unlit`。
> - `MovingTrails` 双方双相机均精确生成 `300,000` 个拖尾三角形。
> - `RibbonScale` 双方三角形（`126,978` vs `126,978`）、丝带三角形（`61,440` vs `61,440`）与可见像素（`134,570` vs `134,635`，误差 0.05%）精确吻合。

---

### 2.2 逐场景深度解析

1. **`EmitterScale`（海量发射器合批极限）**：
   - Unity 原生 Shuriken 即使材质完全相同，每个 `ParticleSystem` 仍产生独立 DrawCall（`1,002` 次）与主线程遍历开销（`CPU Main P95 = 4.228 ms`）。
   - `BrgParticle` 按 `DrawKey` 跨发射器自动合批为 **1 个 DrawGroup（总计 3 DrawCall）**；静态外观组直接复用 GPU 三缓冲 Ring（800 帧仅初始上传 3.43 MB，后续 **0 B/帧**），帧耗时 P50 压缩至 **0.584 ms**（快 **4.31×**）。
2. **`MultiMaterial`（10 材质 + 10 万 3D 噪声动态粒子最坏动态吞吐）**：
   - **Compute 后端表现惊人**：100,000 个粒子在 GPU 上完成 3D Simplex 噪声积分、阻尼、10 材质打包与视锥裁剪，全程 **0 MB CPU→GPU 上传**，帧 P50 仅 **1.091 ms**、主线程 CPU 仅 **1.059 ms**（比 Shuriken 快 **4.42×**），DrawCall 从 `1,002` 降至 `12`！
   - **Burst 后端同样全面胜出**：即便在 100% 动态无静态缓存的最坏情况下，依赖 Uniform-Page 分页打包、Direct-to-GPU-Ring 零拷贝写入、多核 4-Wide SIMD BRG 裁剪与 `BrgParticle/Uber` 变体/插值器裁剪，Burst 仍比 Shuriken 快 **1.23×**（Frame P50 `2.509 ms` vs `3.090 ms`），DrawCall 减少 **83.5×**。
3. **`MovingTrails`（万级移动粒子拖尾 + 双相机）**：
   - 原生 Shuriken 需要在 CPU 端为 10,000 条拖尾动态生成与上传 64 万个三角形顶点，主线程被拉升至 **11.690 ms**（帧 P50 **9.514 ms**，在移动设备上将直接跌破 60 FPS）。
   - `BrgParticle (Compute)` 将拖尾采样、压缩（32 B `TrackPoint`）、`ActiveTracks` 间接打包与双相机独立裁剪全部留在 GPU，主线程 CPU 仅 **1.370 ms**（快 **8.53×**），帧 P50 仅 **1.380 ms**（快 **6.89×**），且显存占用较优化前再降 16.5%（`16.86 MB`）。
4. **`RibbonScale`（高频持续发射与千级丝带）**：
   - 原生 Shuriken 1,024 个粒子系统 + 丝带渲染共产生 **2,050 次 DrawCall**（`Frame P50 = 2.861 ms`、`CPU Main P95 = 4.149 ms`）。
   - 受益于 v2.0.0 的 **O(1) `TrailStore`（消除 `Dictionary` 与 `List.Remove`）+ O(1) 开页复用池 + 零拷贝 Direct-to-GPU-Ring 丝带直写（`BuildDirectStripsJob` + `FinalizeDirectStripsJob`）**，`BrgParticle` 仅用 **4 次 DrawCall**，帧 P50 压至 **0.825 ms**（快 **3.47×**），主线程 CPU P95 仅 **1.552 ms**（快 **2.67×**），且 GPU P95（`1.972 ms`）优于 Shuriken（`1.997 ms`）。
5. **`BakedScale`（大批量重复特效离线烘焙回放）**：
   - 500 份 200 粒子运动特效（100,000 运动粒子），Shuriken 必须每帧实时模拟 500 个粒子系统并提交 `502` 次 DrawCall（`Frame P50 = 1.348 ms`、`CPU Main P95 = 2.099 ms`）。
   - `BrgParticle` 启用 GPU 驻留 24 B 量化烘焙回放（`GpuBakedPlayer`）后，CPU Update P95 仅 **0.062 ms**，主线程 P95 仅 **0.565 ms**（快 **3.72×**），帧 P50 仅 **0.407 ms**（快 **3.31×**），DrawCall 仅 **3 次**。

---

## 3. 从 v1.0.10 到 v2.0.0 的架构演进收益

对比早期 v1.0.10 原型（相同 IL2CPP Release 校验体系）：

| 场景 | v1.0.10 原型 | v2.0.0 最终版 | 关键通用优化来源 |
| :--- | :--- | :--- | :--- |
| **`EmitterScale` (Burst)** | Frame P50 `1.506 ms`<br>Update P95 `1.628 ms`<br>上传 `4,120 MB` | Frame P50 **`0.584 ms`** (**-61%**)<br>Update P95 **`0.507 ms`** (**-69%**)<br>上传 **`3.43 MB`** (**-99.9%**) | 32B 紧凑 DOTS 布局、三缓冲 Direct-to-GPU-Ring + 静态组零上传复用、`PageHasExpired` O(1) 跳过回收、多核 4-Wide SIMD BRG 裁剪 |
| **`RibbonScale` (Burst)** | Frame P95 `4.502 ms`<br>上传 `2,075 MB` | Frame P95 **`1.589 ms`** (**-65%**)<br>上传 **`1,134 MB`** (**-45%**) | 28B 紧凑 `TrailVertex`、Direct-to-GPU-Ring 丝带直写（零 `MemCpy`、零写合并内存回读）、O(1) `TrailStore` + O(1) 开页复用 |
| **`MovingTrails` (Compute)** | Frame P95 `14.593 ms`<br>GPU 缓冲 `19.80 MB` | Frame P95 **`3.756 ms`** (**-74%**)<br>GPU 缓冲 **`16.86 MB`** (**-15%**) | RenderGraph 异步打包/双相机独立 Ring、32B `TrackPoint`、`ActiveTracks + DispatchIndirect`、`Emitter.flags` 常量曲线快路径 |

---

## 4. 生产环境性能调优建议

1. **后端选型黄金法则**：
   - **纯大规模粒子 / 万级移动拖尾 / 3D 噪声动态粒子**：优先使用 **`ParticleBackend.Compute`**（或 `Automatic`），将 CPU 开销和 PCIe/内存上传带宽降至接近 0。
   - **大批量同款技能/爆炸/光环特效（≥ 20 实例）**：使用 **`ParticleBaker.Bake`** 转为 `BakedEffectAsset`，启用 GPU 量化回放，100k 粒子 CPU 耗时仅 ~0.06 ms。
   - **丝带（Ribbon）、场景物理碰撞、`BrgParticle/Uber` + `Custom1/2` 曲线**：使用 **`ParticleBackend.Burst`**，自动享受多核直写与 SIMD 裁剪。
2. **控制 DrawGroup（材质/混合组合）数量**：
   - `BrgParticle` 跨发射器合批的最小单元是 `DrawKey`。尽量复用公共贴图集（Atlas）与共享材质，避免动态 `new Material()` 破坏合批。
3. **移动端 Overdraw 控制**：
   - 对边缘有大片透明区域的火焰/烟雾/光斑面片，务必在 `ParticleEmitterSettings` 上勾选 **`UseTightQuad`**（8 顶点切角八边形，约减少 21% 透明像素 Overdraw）。
   - 普通无溶解/无菲涅尔面片建议留空自定义材质（自动走 `BRGPARTICLE_COMPACT_BILLBOARD` 极简变体）。
4. **合理配置 `ParticleBudget`**：
   - 避免盲目将 `ParticleBudget.Particles` 或 `Trajectories` 设成远超实际需求的值（例如仅需 5,000 拖尾却填 65,536），因为 GPU 缓冲区在初始化时按预算一次性预分配，按项目峰值 + 20% 冗余配置即可获得最佳显存与带宽效率。
