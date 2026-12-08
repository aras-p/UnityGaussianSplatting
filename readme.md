[한국어](./readme.ko.md)

# Unity Gaussian Splatting with deferred point-light shadows

This fork builds on UnityGaussianSplatting v2.0.0 and supports Unity 6 URP 17, HDRP 14/17 and the Built-in Render Pipeline (BiRP). Place a binary 3DGS `.ply` or `.spz` (v1–v4) in `Assets/StreamingAssets` and drag it onto the **PLY / SPZ** field of a `GaussianSplatRenderer`. The renderer loads the file directly. Upstream v2 removed the built-in splat editor and `GaussianCutout`.

Add `GaussianSplatRenderingOptions` to choose global multi-object sorting (**Sorted Blended**) or stochastic transparency with temporal reprojection. Shaders in [package/Shaders/Resources/](./package/Shaders/Resources/) load through `Resources.Load` without manual assignment or a build-stripping processor.

## Set up point-light shadows

Add one standalone `GaussianSplatShadowRenderer` to a GameObject and assign a point light to `pointLight`. It collects all active `GaussianSplatRenderer` instances into a shared point-light shadow cubemap. The shadow component can live on its own GameObject. In URP, add `GaussianSplatURPFeature` to the renderer. In HDRP, add `GaussianSplatHDRPPass` to a Custom Pass Volume and set its injection point to **BeforeTransparent**. **AfterPostProcess** disables mesh shadow receiving.

1. **Shadow caster.** Exact 3D ellipsoid depth with a back bias and core-preserving stochastic alpha retain dense splat centers. Tune `shadowMinOpacity`, `shadowMaxFloaterScale` and `shadowMaxFloaterOpacity` to filter floaters, and `shadowAlphaCutoff` to discard faint coverage.
2. **Camera G-buffer.** Sorted mode writes two render targets. Continuous receiver-depth weighting (`receiverDepthAlphaCutoff`, `receiverDepthAlphaPower`) keeps faint foreground floaters from punching holes in background shadows. Stochastic + Temporal shades in linear space before accumulation and uses a private `D32_SFloat` depth target when needed.
3. **Deferred resolve.** [GaussianDeferredShadow.shader](./package/Shaders/Resources/GaussianDeferredShadow.shader) reconstructs surface normals and applies receiver-plane, variance and normal bias. Interleaved gradient noise rotates Poisson samples for PCF/PCSS. An à-trous cross-bilateral filter denoises the shadows, with bilateral upsampling at half resolution. The composite supports shadow tint, smooth far fade and preservation of baked shadows. Use `debugViewMode` to inspect depth, normals, depth variance, raw shadows or denoised shadows.
4. **Mesh interaction.** Opaque and cutout mesh casters inside the light AABB can shadow splats. Caster handling supports URP, BiRP and HDRP Lit, including HDRP shadow thresholds (`_UseShadowThreshold`, `_AlphaCutoffShadow`), alpha remapping (`_AlphaRemapMin`, `_AlphaRemapMax`) and `ShadowCastingMode.TwoSided`. Enable `enableMeshShadowReceiving` and adjust `meshShadowStrength` for splats to shadow meshes. This path samples a separate `_SplatOnlyShadowCubemap` and supports closest-sample MSAA depth resolve and single-pass or multipass XR.

Phase 4 reserves `_ShadowBackendMode` for a future quantile transmittance shadow map (QTSM) backend. The current backend uses stochastic depth.
