[한국어](./readme.ko.md)

# Unity Gaussian Splatting with point-light shadows

Based on [aras-p/UnityGaussianSplatting](https://github.com/aras-p/UnityGaussianSplatting) v2.0.0, this fork adds deterministic volumetric point-light shadows and lets splats and Unity meshes cast shadows on each other.
The full deferred shadow path with quantile transmittance shadow maps (QTSM) runs on URP and HDRP, verified with URP 17 and HDRP 17 on Unity `6000.0.81f1`.
HDRP 14 is also supported. The Built-in Render Pipeline (BiRP) renders splats with shader globals set to disable shadows.

![Bidirectional QTSM point-light shadows in Unity 6 URP](./docs/Images/qtsm_hero.jpg)

## Quick Start

1. Put a binary 3DGS `.ply` or `.spz` file in `Assets/StreamingAssets`. Add a `GaussianSplatRenderer` and drag the file into its **PLY / SPZ** field.
2. Optionally add `GaussianSplatRenderingOptions` to choose **Sorted Blended** or **Stochastic + Temporal** transparency.
3. Add one `GaussianSplatShadowRenderer` to the scene and assign a Unity **Point Light** to `pointLight`. The component collects all active splat renderers.
4. In URP, add `GaussianSplatURPFeature` to the renderer. In HDRP, add `GaussianSplatHDRPPass` to a Custom Pass Volume and set its injection point to **BeforeTransparent**.

## Key Features

### Compute Tile QTSM

- The default backend, `ShadowBackendMode.QuantileTransmittance`, uses [GaussianQuantileShadow.compute](./package/Shaders/Resources/GaussianQuantileShadow.compute) to bin splats into 8×8 tiles on Shader Model 5.0 GPUs without wave operations.
- Each pixel accumulates Beer–Lambert optical depth across 16 adaptive depth bins. Q16.16 fixed-point addition makes the sum independent of splat order.
- A six-slice `RGBAHalf` `Texture2DArray` stores the depths where optical depth reaches τ = 0.02, 0.10, 0.35 and 1.40, with `RGBAFloat` as a fallback. Sampling bilinearly blends transmittance over 2×2 texels.
- Up to 1 million splats, each tile accepts 1,024 entries. The limit drops to 512 through 2.5 million splats and 256 above that. Above 2.5 million, or with the float fallback, each face is capped at 512×512.
- Select `StochasticDepth` in the Inspector to use the legacy backend.

![Shadow Off vs Legacy Stochastic Depth vs Compute Tile QTSM](./docs/Images/qtsm_render_comparison.jpg)

![Legacy Stochastic Depth Mask vs Compute Tile QTSM Mask](./docs/Images/qtsm_mask_comparison.jpg)

### Sorted Blended and Stochastic + Temporal

- **Sorted Blended** smooths receiver depth with a 3×3 bilateral filter and fits a weighted plane to a 3×3 neighborhood for splat normals. Low-alpha halo masking and light-direction variance bias suppress edge artifacts without temporal filtering.
- **Stochastic + Temporal** shades in linear space before temporal reprojection and uses a private `D32_SFloat` depth target when needed.

### Bidirectional Unity mesh shadows

- **Meshes cast onto splats.** A single QTSM bake includes a linear mesh depth array (`R32_SFloat`). Passes 4–7 of [ShadowCasterMesh.shader](./package/Shaders/Resources/ShadowCasterMesh.shader) handle opaque and cutout casters, including two-sided variants. Skinned meshes and HDRP Lit alpha cutoffs and remapping are supported.
- **Splats cast onto meshes.** Enable `enableMeshShadowReceiving`. The mesh pass calls [`SampleGaussianSplatOnlyPointShadow`](./package/Shaders/Resources/GaussianShadowCommon.hlsl) to sample splat transmittance alone, preventing mesh self-shadowing in this pass. It supports closest-sample MSAA depth resolve and single-pass or multipass XR.

### Deferred resolve and debug views

- Receiver-plane bias and interleaved gradient noise (IGN) rotation reduce artifacts in Poisson PCF. Optional PCSS weights blockers by opacity (`1 − T`, where `T` is transmittance).
- [GaussianDeferredShadow.shader](./package/Shaders/Resources/GaussianDeferredShadow.shader) applies optional à-trous bilateral denoising and bilateral upsampling for half-resolution shadows. The composite supports shadow tint, baked-shadow preservation and a far-distance fade.
- Set `debugViewMode` to `Depth`, `Normal`, `DepthVariance`, `RawShadow` or `DenoisedShadow` to inspect the result.

## Key Inspector Defaults

Defaults for a new [GaussianSplatShadowRenderer](./package/Runtime/GaussianSplatShadowRenderer.cs) component.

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

## Performance

Measured in Unity `6000.0.81f1` URP (`1920×1080`, NVIDIA GeForce RTX 3080, 447,294 splats across 3 statues + Plane + Capsule, GPU-synced median frame time):

| Configuration | D3D12 | Vulkan | Shadow RT VRAM |
| --- | ---: | ---: | ---: |
| Sorted Blended / QTSM 1024 (Static cache) | `12.22 ms` (`81.8 FPS`) | `12.22 ms` (`81.8 FPS`) | `149.5 MB` |
| Sorted Blended / QTSM 1024 (Dynamic every-frame bake) | `17.40 ms` (`57.5 FPS`) | `15.36 ms` (`65.1 FPS`) | `151.4 MB` |
| Sorted Blended / QTSM 512 (Dynamic every-frame bake) | `14.28 ms` (`70.0 FPS`) | `13.99 ms` (`71.5 FPS`) | `52.4 MB` |
| Stochastic + Temporal / QTSM 1024 (Static cache) | — | `4.22 ms` (`237.0 FPS`) | `149.5 MB` |
| Stochastic + Temporal / QTSM 1024 (Dynamic every-frame bake) | `11.44 ms` (`87.4 FPS`) | `8.90 ms` (`112.4 FPS`) | `151.4 MB` |
| Stochastic + Temporal / QTSM 512 (Dynamic every-frame bake) | `7.78 ms` (`128.6 FPS`) | `7.37 ms` (`135.6 FPS`) | `52.4 MB` |

> **Graphics APIs:** Verified on **Direct3D 12** and **Vulkan** with identical visual output and zero tile overflow. Although [GaussianQuantileShadow.compute](./package/Shaders/Resources/GaussianQuantileShadow.compute) is wave-free Shader Model 5.0, upstream v2.0.0 splat rendering (`GaussianSplatUtilities.compute` / `DeviceRadixSort.hlsl`) requires SM 6.0 wave operations (`wavebasic` / `waveballot`), so full splat rendering requires **D3D12, Vulkan, or Metal** (Direct3D 11 and OpenGL Core do not render splats).
