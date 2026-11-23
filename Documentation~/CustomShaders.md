# Custom Shaders（自定义手写 HLSL Shader 接入规范）

`com.fujisheng.brgparticle` 原生支持项目自定义的手写 URP HLSL Shader。只要遵循本文档的 Tag 与 DOTS Instancing 数据契约，`BrgRegistry` 会**完整保留您的自定义 Shader 与材质属性**，直接以 BRG Direct / Indirect 合批提交渲染，不会将其替换为内置着色器。

---

## 1. 接入前置条件（3 项必需）

1. **SubShader Tag**：在 `SubShader` 中声明 `"BrgParticle" = "True"`（大小写不敏感）。
2. **Shader Target 与关键字**：
   ```hlsl
   #pragma target 4.5
   #pragma multi_compile _ DOTS_INSTANCING_ON
   ```
3. **引入公共输入头文件**：
   ```hlsl
   #include "Packages/com.fujisheng.brgparticle/ShaderLibrary/BrgParticleInput.hlsl"
   ```

---

## 2. DOTS Instancing 逐实例数据布局

引入 `BrgParticleInput.hlsl` 后，以下逐实例属性自动注册在 `UNITY_DOTS_INSTANCING_START(UserPropertyMetadata)` 中：

| 属性名 | 类型 | 布局与含义 | 启用条件 |
| :--- | :--- | :--- | :--- |
| `_ParticlePosSize` | `float4` | `xyz` = 世界坐标，`w` = 粒子尺寸（`size`） | 始终提供 |
| `_ParticlePacked` | `uint4` | 压缩元数据（通过 `BrgDecodeCompactInstance()` 一次解包）：`x` = half2(R,G)，`y` = half2(B,A)，`z` = half2(rotZ, age01)，`w` = half2(flipbookFrame, randomSeed) | 始终提供 |
| `_ParticleExtra0` | `float4` | `Mesh` = 四元数旋转 `xyzw`；`VelocityBillboard` = `(worldVel.xyz, stretch)`；`AxialBillboard` = `(worldAxis.xyz, 0)` | 非标准 Billboard |
| `_ParticleExtra1` | `float4` | `Mesh` = 3D 缩放 `(sx, sy, sz, 1)`；`VelocityBillboard` = `(0, stretch, lengthScale, 1)` | 启用 3D 缩放或速度拉伸倍率 |
| `_ParticleCustom1` | `float4` | 粒子 `CustomData1` 曲线采样值 `xyzw` | `UseCustomData1 == true` |
| `_ParticleCustom2` | `float4` | 粒子 `CustomData2` 曲线采样值 `xyzw` | `UseCustomData2 == true` |

### 推荐辅助函数（`BrgParticleInput.hlsl`）
- `BrgParticleInstance BrgDecodeCompactInstance()` — 解包 `_ParticlePosSize` 与 `_ParticlePacked`，返回：
  - `float3 position`
  - `float size`
  - `half4 color`
  - `float rotZ`
  - `half age01`
  - `float flipbookFrame`
  - `half randomSeed`
- `BRG_PARTICLE_PROP_F4(_ParticleCustom1)` / `BRG_PARTICLE_PROP_F4(_ParticleCustom2)` — 读取自定义 4 通道流。
- `float3 BrgRotateQuaternion(float3 v, float4 q)` — 用于 `Mesh` 粒子的四元数旋转。
- `void BrgComputeFlipbookUV(float2 uv, float2 tiles, float frameValue, float4 baseST, out float4 outUV, out half outBlend)` — 序列帧 UV 计算与帧间插值权重。

---

## 3. 最小自定义 Shader 模板（支持 Custom1 驱动）

```hlsl
Shader "Game/Vfx/MyCustomBrgParticle"
{
    Properties
    {
        _BaseMap("Base Map", 2D) = "white" {}
        [HDR] _BaseColor("Base Color", Color) = (1, 1, 1, 1)
        _PivotOffset("Pivot Offset", Vector) = (0, 0, 0, 0)
        [HideInInspector] _ParticleKind("Primitive", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Transparent"
            "RenderType" = "Transparent"
            "BrgParticle" = "True"
        }

        Pass
        {
            Name "UniversalForward"
            Tags { "LightMode" = "UniversalForwardOnly" }
            Cull Off
            Blend SrcAlpha One
            ZWrite Off

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ DOTS_INSTANCING_ON

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.fujisheng.brgparticle/ShaderLibrary/BrgParticleInput.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseMap_ST;
                half4  _BaseColor;
                float4 _PivotOffset;
                float  _ParticleKind;
            CBUFFER_END

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);

            struct Attributes
            {
                float3 positionOS : POSITION;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                half4  color      : COLOR0;
                float2 uv         : TEXCOORD0;
                half4  custom1    : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings Vert(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                Varyings o = (Varyings)0;
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                BrgParticleInstance inst = BrgDecodeCompactInstance();
                float2 local = (input.positionOS.xy + _PivotOffset.xy) * inst.size;
                if (inst.rotZ != 0.0)
                {
                    float s, c;
                    sincos(inst.rotZ, s, c);
                    local = float2(c * local.x - s * local.y, s * local.x + c * local.y);
                }
                float3 right = float3(UNITY_MATRIX_I_V._m00, UNITY_MATRIX_I_V._m10, UNITY_MATRIX_I_V._m20);
                float3 up    = float3(UNITY_MATRIX_I_V._m01, UNITY_MATRIX_I_V._m11, UNITY_MATRIX_I_V._m21);
                float3 worldPos = inst.position + right * local.x + up * local.y;

                o.positionCS = TransformWorldToHClip(worldPos);
                o.uv = input.uv * _BaseMap_ST.xy + _BaseMap_ST.zw;
                o.color = inst.color * _BaseColor;
                o.custom1 = (half4)BRG_PARTICLE_PROP_F4(_ParticleCustom1);
                return o;
            }

            half4 Frag(Varyings i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                half4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv);
                half dissolve = step(i.custom1.x, tex.a);
                return half4(i.color.rgb * tex.rgb, i.color.a * dissolve);
            }
            ENDHLSL
        }
    }
}
```

---

## 4. 高级 Pass 契约（OIT / Distortion / AdditiveBeforeOit）

如果您的自定义材质需要搭配以下特殊混合模式，Shader 中必须声明对应 `LightMode` Pass（否则 `BrgRegistry` 会自动回退到内置着色器以保证混合正确）：

| `ParticleBlend` 设置 | 所需 Pass `LightMode` | 说明 |
| :--- | :--- | :--- |
| `ParticleBlend.WeightedOit` | `"BrgParticleOit"` | MRT 输出 Accum (`SV_Target0`) 与 Revealage (`SV_Target1`) |
| `ParticleBlend.Distortion` | `"BrgParticleDistortion"` | 输出屏幕空间 UV 偏移向量至扰动缓冲 |
| `Additive` + `AdditiveBeforeOit = true` | `"BrgParticleUnder"` | 在 OIT 合成前优先叠加绘制 |

---

## 5. `shader_feature_local` 与构建变体注意事项

- 如果自定义 Shader 使用了 `#pragma shader_feature_local`（例如 `_DISSOLVE_ON`、`_MASKMAP_ON`），在独立 Player 构建中，**至少需要有一个被构建场景或 Resources/Addressables 引用的 `.mat` 资产开启了对应关键字**，Unity 才会将该变体打入包体（参考 `BrgParticle/Uber` 的做法）。
- 如果自定义 Shader 支持 `Mesh` / `VelocityBillboard` / `AxialBillboard` 扩展几何分支，可声明 `#pragma multi_compile_local _ BRGPARTICLE_GEOM_EXTENDED`：`BrgRegistry` 会在创建材质实例时对 `Billboard` 自动关闭该关键字，对其他几何形态自动开启，大幅降低普通面片的 VGPR 寄存器占用。
- 请务必确认 **Graphics Settings > BatchRendererGroup Variants = Keep All**。
