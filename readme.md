<div align="center">

# Unity Gaussian Splatting — Point-Light Shadows

**English** · [한국어](./readme.ko.md)

![Unity 6](https://img.shields.io/badge/Unity-6000.0.81f1-black?logo=unity)
![Render Pipelines](https://img.shields.io/badge/Pipelines-URP%2017%20%7C%20HDRP%2014%20%26%2017%20%7C%20BiRP-blue)
![Graphics APIs](https://img.shields.io/badge/APIs-D3D12%20%7C%20Vulkan-orange)
![License](https://img.shields.io/badge/License-MIT-green)

Deterministic volumetric point-light shadows and bidirectional Unity mesh shadows built on top of [aras-p/UnityGaussianSplatting](https://github.com/aras-p/UnityGaussianSplatting) v2.0.0.

![Bidirectional QTSM point-light shadows in Unity 6 URP](./docs/Images/qtsm_hero.jpg)
*Three 3DGS statues (447,294 splats) interacting bidirectionally with Unity meshes under a single Compute Tile QTSM point-light shadow bake in Unity 6 URP.*

</div>

---

## Visual Comparison

### Final Render (Sorted Blended)

| Shadow Off | Legacy Stochastic Depth | Compute Tile QTSM (Default) |
| :---: | :---: | :---: |
| ![Shadow Off](./docs/Images/compare_shadow_off.jpg) | ![Legacy Stochastic Depth](./docs/Images/compare_stochastic.jpg) | ![Compute Tile QTSM](./docs/Images/qtsm_hero.jpg) |

### Shadow Mask (Volumetric Transmittance)

| Legacy Stochastic Depth Mask (Binary 0/1) | Compute Tile QTSM Mask (4-Quantile Volumetric) |
| :---: | :---: |
| ![Legacy Stochastic Depth Mask](./docs/Images/mask_stochastic.jpg) | ![Compute Tile QTSM Mask](./docs/Images/mask_qtsm.jpg) |

---

## Key Features

- **Compute Tile QTSM (Default Backend):** `ShadowBackendMode.QuantileTransmittance` uses [GaussianQuantileShadow.compute](./package/Shaders/Resources/GaussianQuantileShadow.compute) to bin splats into 8×8 tiles on Shader Model 5.0 GPUs without wave operations. Each pixel accumulates order-independent Q16.16 Beer–Lambert optical depth across 16 adaptive depth bins, stores four quantile depths (τ = 0.02, 0.10, 0.35, 1.40) in a 6-slice `RGBAHalf` `Texture2DArray` (`RGBAFloat` fallback), and bilinearly blends transmittance over 2×2 texels. Adaptive tile caps (1,024 / 512 / 256) and a 512×512 face cap above 2.5M splats prevent GPU TDR on multi-million-splat scenes. `StochasticDepth` remains selectable as a fallback.
- **Sorted Blended & Stochastic + Temporal:** **Sorted Blended** uses 3×3 bilateral receiver depth smoothing, 3×3 weighted plane-fit splat normals, low-alpha halo masking, and light-direction variance bias for clean edges without temporal filtering. **Stochastic + Temporal** shades in linear space before temporal reprojection with a private `D32_SFloat` depth target when needed.
- **Bidirectional Unity Mesh Shadows:** A single QTSM bake records a linear mesh depth array (`R32_SFloat`) via passes 4–7 of [ShadowCasterMesh.shader](./package/Shaders/Resources/ShadowCasterMesh.shader) (Opaque, Cutout, Two-Sided, SkinnedMesh, and HDRP Lit alpha cutoff/remapping). Enabling `enableMeshShadowReceiving` lets Unity meshes receive splat shadows via [`SampleGaussianSplatOnlyPointShadow`](./package/Shaders/Resources/GaussianShadowCommon.hlsl) without mesh self-shadowing, with closest-sample MSAA depth resolve and single-pass/multipass XR support.
- **Deferred Resolve, Denoiser & Debug Views:** Receiver-plane bias, IGN-rotated Poisson PCF, optional `1 − T` weighted PCSS, à-trous bilateral denoising, half-resolution bilateral upsampling, shadow tint/baked-shadow preservation/far fade in [GaussianDeferredShadow.shader](./package/Shaders/Resources/GaussianDeferredShadow.shader), plus `Depth`, `Normal`, `DepthVariance`, `RawShadow`, and `DenoisedShadow` debug views.

---

## Performance & Platform Support

Measured in **Unity `6000.0.81f1` URP** (`1920×1080`, NVIDIA GeForce RTX 3080, 447,294 splats across 3 statues + Plane + Capsule, GPU-synced median frame time):

| Configuration | D3D12 | Vulkan | Shadow RT VRAM |
| --- | ---: | ---: | ---: |
| Sorted Blended / QTSM 1024 (Static cache) | `12.22 ms` (`81.8 FPS`) | `12.22 ms` (`81.8 FPS`) | `149.5 MB` |
| Sorted Blended / QTSM 1024 (Dynamic every-frame bake) | `17.40 ms` (`57.5 FPS`) | `15.36 ms` (`65.1 FPS`) | `151.4 MB` |
| Sorted Blended / QTSM 512 (Dynamic every-frame bake) | `14.28 ms` (`70.0 FPS`) | `13.99 ms` (`71.5 FPS`) | `52.4 MB` |
| Stochastic + Temporal / QTSM 1024 (Static cache) | — | `4.22 ms` (`237.0 FPS`) | `149.5 MB` |
| Stochastic + Temporal / QTSM 1024 (Dynamic every-frame bake) | `11.44 ms` (`87.4 FPS`) | `8.90 ms` (`112.4 FPS`) | `151.4 MB` |
| Stochastic + Temporal / QTSM 512 (Dynamic every-frame bake) | `7.78 ms` (`128.6 FPS`) | `7.37 ms` (`135.6 FPS`) | `52.4 MB` |

### Render Pipeline Comparison (D3D12, QTSM 1024)

Same scene (`1920×1080`, RTX 3080, D3D12, 447,294 splats, bidirectional mesh shadows & denoiser enabled):

| Render Pipeline | Sorted Blended (Static) | Sorted Blended (Dynamic) | Stochastic + Temporal (Dynamic) |
| --- | ---: | ---: | ---: |
| **BiRP** | `11.24 ms` (`89.0 FPS`) | `17.57 ms` (`56.9 FPS`) | `10.54 ms` (`94.9 FPS`) |
| **URP 17** | `12.79 ms` (`78.2 FPS`) | `18.16 ms` (`55.1 FPS`) | `11.81 ms` (`84.7 FPS`) |
| **HDRP 17** | `17.97 ms` (`55.7 FPS`) | `26.42 ms` (`37.8 FPS`) | `25.24 ms` (`39.6 FPS`) |

- **Render Pipelines:** Compute Tile QTSM point-light shadows, including bidirectional mesh shadows, are supported in **URP 17**, **HDRP 17**, and the **Built-in Render Pipeline (BiRP)** on Unity `6000.0.81f1`. BiRP was verified on Direct3D 12. **HDRP 14** is also supported.
- **Graphics APIs:** Verified end-to-end on **Direct3D 12** and **Vulkan** with identical visual output and zero tile overflow. Although [GaussianQuantileShadow.compute](./package/Shaders/Resources/GaussianQuantileShadow.compute) is wave-free Shader Model 5.0, upstream v2.0.0 splat rendering (`GaussianSplatUtilities.compute` / `DeviceRadixSort.hlsl`) requires SM 6.0 wave operations (`wavebasic` / `waveballot`), so full splat rendering requires **D3D12, Vulkan, or Metal** (Direct3D 11 and OpenGL Core do not render splats).

---

## Quick Start

1. Place a binary 3DGS `.ply` or `.spz` file in `Assets/StreamingAssets`. Add a `GaussianSplatRenderer` component and drag the file into its **PLY / SPZ** field.
2. *(Optional)* Add `GaussianSplatRenderingOptions` to choose **Sorted Blended** or **Stochastic + Temporal** transparency.
3. Add one `GaussianSplatShadowRenderer` to the scene and assign a Unity **Point Light** to `pointLight`. All active splat renderers are collected automatically.
4. **URP:** Add `GaussianSplatURPFeature` to your URP Renderer. **HDRP:** Add `GaussianSplatHDRPPass` to a Custom Pass Volume with Injection Point set to **BeforeTransparent**. In **BiRP**, the camera runs the splat passes automatically.

<details>
<summary><strong>Inspector Defaults (<code>GaussianSplatShadowRenderer</code>)</strong></summary>

Defaults for a new [GaussianSplatShadowRenderer](./package/Runtime/GaussianSplatShadowRenderer.cs) component:

| Setting | Default |
| --- | --- |
| `shadowBackendMode` | `QuantileTransmittance` |
| `shadowCubemapResolution` | `1024` |
| `lightNearPlane` / `lightFarPlane` | `0.5` / `100.0` |
| `shadowBias` / `shadowNormalBias` / `shadowVarianceBias` | `0.01` / `1.25` / `2.0` |
| `shadowSoftnessQuality` / `pcfFilterRadius` | `Medium` / `1.5` |
| `receiverDepthAlphaCutoff` / `receiverDepthAlphaPower` | `0.0` / `1.0` |
| `enablePCSS` / `lightRadius` | `false` / `0.15` |
| `enableDenoiser` / `denoiserNormalPower` | `true` / `6.0` |
| `halfResShadow` | `false` |
| `enableMeshShadowCasting` / `enableMeshShadowReceiving` | `true` / `false` |
| `meshShadowStrength` | `0.75` |
| `debugViewMode` | `None` |

</details>

---

## Credits & License

- Built on [aras-p/UnityGaussianSplatting](https://github.com/aras-p/UnityGaussianSplatting) v2.0.0 (MIT License).
- All shadow pipeline additions in this fork are released under the **MIT License**. Note that the original [3D Gaussian Splatting](https://github.com/graphdeco-inria/gaussian-splatting) training codebase has its own license terms regarding how `.ply` assets are generated.
