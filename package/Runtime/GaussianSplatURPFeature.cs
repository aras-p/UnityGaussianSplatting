// SPDX-License-Identifier: MIT
#if GS_ENABLE_URP

#if !UNITY_6000_0_OR_NEWER
#error Unity Gaussian Splatting URP support only works in Unity 6 or later
#endif

using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;

namespace GaussianSplatting.Runtime
{
    // Note: I have no idea what is the purpose of ScriptableRendererFeature vs ScriptableRenderPass, which one of those
    // is supposed to do resource management vs logic, etc. etc. Code below "seems to work" but I'm just fumbling along,
    // without understanding any of it.
    //
    // ReSharper disable once InconsistentNaming
    class GaussianSplatURPFeature : ScriptableRendererFeature
    {
#if UNITY_6000_5_OR_NEWER
        [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
        class GSRenderPass : ScriptableRenderPass
        {
            const string GaussianSplatRTName = "_GaussianSplatRT";

            const string ProfilerTag = "GaussianSplatRenderGraph";
            static readonly ProfilingSampler s_profilingSampler = new(ProfilerTag);
            const string ShadowProfilerTag = "GaussianSplatShadowGraph";
            static readonly ProfilingSampler s_ShadowProfilingSampler = new(ShadowProfilerTag);
            static readonly int s_gaussianSplatRT = Shader.PropertyToID(GaussianSplatRTName);

            readonly GaussianSplatTemporalAccumulator m_Temporal = new();

            internal void Reset(Camera camera) => m_Temporal.Reset(camera);
            Material m_ExtractDepthFallbackMat;

            internal void Dispose()
            {
                m_Temporal.Dispose();
                CoreUtils.Destroy(m_ExtractDepthFallbackMat);
                m_ExtractDepthFallbackMat = null;
            }

            readonly RenderTargetIdentifier[] m_Mrt = new RenderTargetIdentifier[2];

            class ShadowPassData
            {
                internal GaussianSplatShadowRenderer ShadowRenderer;
                internal bool NeedsRender, RestoreInvertCulling;
                internal UniversalCameraData CameraData;
            }

            class PassData
            {
                internal UniversalCameraData CameraData;
                internal TextureHandle SourceTexture;
                internal TextureHandle SourceDepth;
                internal TextureHandle GaussianSplatRT;
                internal TextureHandle GaussianSplatDepthRT;
                internal GaussianSplatShadowRenderer ShadowRenderer;
                internal TextureHandle DepthSource, GaussianDepthRT, ShadowMaskRT, ShadowTempRT, FullResShadowMaskRT;
                internal RenderTargetIdentifier[] Mrt;
                internal Vector2Int MaskSize;
                internal TextureHandle PrivateDepthRT, ResolvedSceneDepth, GaussianLitSplatRT;
                internal TextureDimension DepthSourceDimension;
                internal bool WantDeferred, IsMsaa, DepthSourceIsMsaa;
                internal Material ExtractDepthFallbackMat;
                internal GSRenderPass Pass;
                internal StochasticTemporalFilter Filter;
                internal (Matrix4x4 View, Matrix4x4 Projection, int Eye, int TargetSlice)[] Views;
                internal int ViewCount;
                internal int Width, Height;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var cameraData = frameData.Get<UniversalCameraData>();
                var resourceData = frameData.Get<UniversalResourceData>();

                var options = GaussianSplatRenderingOptions.instance;
                var activeShadowRenderer = options.m_RenderMode == RenderMode.Splats
                    ? GaussianSplatRenderSystem.instance.GetActiveShadowRenderer() : null;

                if (activeShadowRenderer != null)
                {
                    using var shadowBuilder = renderGraph.AddUnsafePass(ShadowProfilerTag, out ShadowPassData shadowPassData);

                    shadowPassData.ShadowRenderer = activeShadowRenderer;
                    shadowPassData.NeedsRender = activeShadowRenderer.IsRenderNeeded();
                    shadowPassData.CameraData = cameraData;
                    shadowPassData.RestoreInvertCulling = cameraData.GetViewMatrix(0).determinant > 0f;

                    shadowBuilder.AllowGlobalStateModification(true);
                    shadowBuilder.AllowPassCulling(false);
                    shadowBuilder.SetRenderFunc(static (ShadowPassData data, UnsafeGraphContext context) =>
                    {
                        var cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                        using var _ = new ProfilingScope(cmd, s_ShadowProfilingSampler);
                        var cubemap = data.ShadowRenderer.GetOrCreateShadowCubemap();
                        if (cubemap != null && (data.NeedsRender || !data.ShadowRenderer.HasValidShadowCubemap))
                        {
                            data.CameraData.xr.StopSinglePass(cmd);
                            data.ShadowRenderer.RenderShadowFaces(cmd, cubemap, drawMeshCasters: true,
                                restoreInvertCulling: data.RestoreInvertCulling);
                            if (data.ShadowRenderer.enableMeshShadowCasting)
                                cmd.SetViewProjectionMatrices(data.CameraData.GetViewMatrix(0), data.CameraData.GetProjectionMatrix(0));
                            data.CameraData.xr.StartSinglePass(cmd);
                        }
                        else if (cubemap != null && data.ShadowRenderer.HasValidShadowCubemap)
                        {
                            data.ShadowRenderer.TickStaticBufferRelease();
                        }
                        if (cubemap == null || !data.ShadowRenderer.HasValidShadowCubemap)
                        {
                            GaussianSplatRenderSystem.instance.SetActiveShadowCubemap(null);
                            return;
                        }
                        cmd.SetGlobalTexture(GaussianSplatRenderer.Props.ShadowCubemap, cubemap);
                        cmd.SetGlobalTexture(GaussianSplatRenderer.Props.SplatOnlyShadowCubemap, data.ShadowRenderer.GetSplatOnlyShadowCubemap(cubemap));
                        data.ShadowRenderer.SetGlobalShadowParameters(cmd, false);
                        GaussianSplatRenderSystem.instance.SetActiveShadowCubemap(cubemap);
                    });
                }

                using var builder = renderGraph.AddUnsafePass(ProfilerTag, out PassData passData);

                RenderTextureDescriptor rtDesc = cameraData.cameraTargetDescriptor;
                // scratch color/depth are 2D for the current eye. note that camera targets
                // can be arrays even in multi-pass
                rtDesc.dimension = TextureDimension.Tex2D;
                rtDesc.volumeDepth = 1;
                rtDesc.vrUsage = VRTextureUsage.None;
                rtDesc.depthBufferBits = 0;
                rtDesc.msaaSamples = 1;
                rtDesc.bindMS = false;
                rtDesc.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;
                var textureHandle = UniversalRenderer.CreateRenderGraphTexture(renderGraph, rtDesc, GaussianSplatRTName, true);

                var filter = options.temporalFilter;
                passData.Pass = this;
                passData.Filter = filter;
                var xr = cameraData.xr;
                passData.ViewCount = xr.enabled && xr.singlePassEnabled ? xr.viewCount : 1;
                if (passData.Views == null || passData.Views.Length < passData.ViewCount)
                    passData.Views = new (Matrix4x4, Matrix4x4, int, int)[passData.ViewCount];
                passData.Width = rtDesc.width;
                passData.Height = rtDesc.height;
                passData.Mrt = m_Mrt;
                passData.ShadowRenderer = activeShadowRenderer;
                passData.WantDeferred = activeShadowRenderer != null && activeShadowRenderer.HasValidDeferredShadowSetup;
                passData.CameraData = cameraData;
                passData.SourceTexture = resourceData.activeColorTexture;
                passData.SourceDepth = resourceData.activeDepthTexture;
                passData.GaussianSplatRT = textureHandle;
                passData.IsMsaa = cameraData.cameraTargetDescriptor.msaaSamples > 1;
                var sourceDepthInfo = renderGraph.GetTextureDesc(passData.SourceDepth);
                var cameraDepth = resourceData.cameraDepthTexture;
                // The URP depth copy keeps the farthest sample at MSAA edges.
                passData.DepthSource = passData.IsMsaa && sourceDepthInfo.msaaSamples != MSAASamples.None && sourceDepthInfo.bindTextureMS
                    ? passData.SourceDepth
                    : cameraDepth.IsValid() ? cameraDepth : passData.SourceDepth;
                var depthInfo = passData.DepthSource.Equals(passData.SourceDepth)
                    ? sourceDepthInfo : renderGraph.GetTextureDesc(passData.DepthSource);
                passData.DepthSourceDimension = depthInfo.dimension;
                bool depthSrcIsMsaa = depthInfo.msaaSamples != MSAASamples.None;
                passData.DepthSourceIsMsaa = depthSrcIsMsaa && depthInfo.bindTextureMS;
                bool stochastic = options.m_Transparency == TransparencyMode.Stochastic;
                bool needPrivateDepth = stochastic && (passData.IsMsaa || (passData.WantDeferred && activeShadowRenderer.enableMeshShadowReceiving));
                bool needResolvedDepth = passData.IsMsaa || needPrivateDepth ||
                    depthInfo.dimension == TextureDimension.Tex2DArray || depthSrcIsMsaa;
                passData.PrivateDepthRT = passData.ResolvedSceneDepth = passData.GaussianLitSplatRT = default;
                if (needPrivateDepth)
                {
                    var privateDepthDesc = rtDesc;
                    privateDepthDesc.graphicsFormat = GraphicsFormat.None;
                    privateDepthDesc.depthStencilFormat = GraphicsFormat.D32_SFloat;
                    passData.PrivateDepthRT = UniversalRenderer.CreateRenderGraphTexture(renderGraph, privateDepthDesc, "_GSSplatPrivateDepth", false);
                    builder.UseTexture(passData.PrivateDepthRT, AccessFlags.ReadWrite);
                }
                if (needResolvedDepth)
                {
                    var resolvedDepthDesc = rtDesc;
                    resolvedDepthDesc.graphicsFormat = GraphicsFormat.R32_SFloat;
                    passData.ResolvedSceneDepth = UniversalRenderer.CreateRenderGraphTexture(renderGraph, resolvedDepthDesc, "_GSResolvedSceneDepth", false);
                    builder.UseTexture(passData.ResolvedSceneDepth, AccessFlags.ReadWrite);
                    if (options.shaderDeferredShadow && !m_ExtractDepthFallbackMat)
                        m_ExtractDepthFallbackMat = CoreUtils.CreateEngineMaterial(options.shaderDeferredShadow);
                    passData.ExtractDepthFallbackMat = m_ExtractDepthFallbackMat;
                }
                if (passData.WantDeferred)
                {
                    if (filter != StochasticTemporalFilter.None)
                    {
                        passData.GaussianLitSplatRT = UniversalRenderer.CreateRenderGraphTexture(renderGraph, rtDesc, "_GaussianLitSplatRT", false);
                        builder.UseTexture(passData.GaussianLitSplatRT, AccessFlags.ReadWrite);
                    }
                    rtDesc.graphicsFormat = GraphicsFormat.R32G32B32A32_SFloat;
                    passData.GaussianDepthRT = UniversalRenderer.CreateRenderGraphTexture(renderGraph, rtDesc, "_GaussianDepthRT", false);
                    builder.UseTexture(passData.GaussianDepthRT, AccessFlags.ReadWrite);
                    rtDesc.graphicsFormat = GraphicsFormat.R16_SFloat;
                    if (activeShadowRenderer.halfResShadow)
                    {
                        passData.FullResShadowMaskRT = UniversalRenderer.CreateRenderGraphTexture(renderGraph, rtDesc, "_FullResShadowMaskRT", false);
                        builder.UseTexture(passData.FullResShadowMaskRT, AccessFlags.ReadWrite);
                        rtDesc.width = Mathf.Max(1, rtDesc.width / 2);
                        rtDesc.height = Mathf.Max(1, rtDesc.height / 2);
                    }
                    passData.MaskSize = new Vector2Int(rtDesc.width, rtDesc.height);
                    passData.ShadowMaskRT = UniversalRenderer.CreateRenderGraphTexture(renderGraph, rtDesc, "_ShadowMaskRT", false);
                    passData.ShadowTempRT = UniversalRenderer.CreateRenderGraphTexture(renderGraph, rtDesc, "_ShadowMaskTempRT", false);
                    builder.UseTexture(passData.ShadowMaskRT, AccessFlags.ReadWrite);
                    builder.UseTexture(passData.ShadowTempRT, AccessFlags.ReadWrite);
                    if (!activeShadowRenderer.halfResShadow)
                        passData.FullResShadowMaskRT = passData.ShadowMaskRT;
                }
                else if (filter == StochasticTemporalFilter.Reprojected)
                {
                    rtDesc.graphicsFormat = GraphicsFormat.R32_SFloat;
                    passData.GaussianSplatDepthRT = UniversalRenderer.CreateRenderGraphTexture(renderGraph, rtDesc, "_GaussianSplatDepthRT", true);
                    builder.UseTexture(passData.GaussianSplatDepthRT, AccessFlags.ReadWrite);
                }
                if (filter == StochasticTemporalFilter.None)
                    m_Temporal.Reset(cameraData.camera);
                for (int v = 0; v < passData.ViewCount; ++v)
                {
                    int eye = xr.enabled ? (xr.singlePassEnabled ? v + 1 : xr.multipassId + 1) : 0;
                    passData.Views[v] = (cameraData.GetViewMatrix(v), GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(v), true),
                        eye, xr.enabled ? xr.GetTextureArraySlice(v) : -1);
                    if (filter != StochasticTemporalFilter.None)
                    {
                        var history = m_Temporal.Prepare(cameraData.camera, passData.Width, passData.Height, eye);
                        builder.UseTexture(renderGraph.ImportTexture(history.previousHandle), AccessFlags.ReadWrite);
                        builder.UseTexture(renderGraph.ImportTexture(history.nextHandle), AccessFlags.ReadWrite);
                    }
                }

                if (!passData.DepthSource.Equals(passData.SourceDepth))
                    builder.UseTexture(passData.DepthSource, AccessFlags.Read);

                builder.UseTexture(resourceData.activeColorTexture, AccessFlags.ReadWrite);
                builder.UseTexture(passData.SourceDepth, AccessFlags.ReadWrite);
                builder.UseTexture(textureHandle, AccessFlags.ReadWrite);
                builder.AllowGlobalStateModification(true);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc(static (PassData data, UnsafeGraphContext context) =>
                {
                    var cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                    using var _ = new ProfilingScope(cmd, s_profilingSampler);
                    var system = GaussianSplatRenderSystem.instance;
                    var camera = data.CameraData.camera;
                    bool deferred = data.WantDeferred && data.ShadowRenderer.HasValidShadowCubemap;
                    if (!deferred)
                    {
                        system.SetActiveShadowCubemap(null);
                        system.SetShadowDisabledGlobals(cmd);
                    }
                    var size = new Vector2Int(data.Width, data.Height);
                    var viewport = new Rect(0, 0, data.Width, data.Height);
                    bool needPrivateDepth = data.PrivateDepthRT.IsValid();
                    RenderTargetIdentifier cameraColor = data.SourceTexture;
                    RenderTargetIdentifier rawSceneDepth = data.DepthSource;
                    cmd.SetGlobalVector(GaussianSplatRenderer.Props.CameraTargetTextureTexelSize, Vector4.zero);
                    cmd.SetGlobalVector(GaussianSplatShadowRenderer.CompositeViewportId, Vector4.zero);
                    cmd.SetGlobalInteger(GaussianSplatRenderer.Props.SplatAlreadyLit, 0);

                    var xr = data.CameraData.xr;
                    xr.StopSinglePass(cmd);
                    for (int v = 0; v < data.ViewCount; ++v)
                    {
                        var (view, proj, eye, slice) = data.Views[v];
                        bool extracted = false;
                        if (data.ResolvedSceneDepth.IsValid())
                        {
                            if (data.ShadowRenderer)
                                extracted = data.ShadowRenderer.DispatchExtractSceneDepth(cmd, rawSceneDepth, data.DepthSourceDimension,
                                    data.DepthSourceIsMsaa, slice, data.ResolvedSceneDepth, size);
                            if (!extracted)
                                extracted = GaussianSplatShadowRenderer.DispatchExtractSceneDepth(cmd, data.ExtractDepthFallbackMat, rawSceneDepth,
                                    data.DepthSourceDimension, data.DepthSourceIsMsaa, slice, data.ResolvedSceneDepth, size);
                        }
                        RenderTargetIdentifier sampledDepth2D = extracted ? (RenderTargetIdentifier)data.ResolvedSceneDepth : rawSceneDepth;
                        bool hasDepth2D = extracted || (!data.DepthSourceIsMsaa && data.DepthSourceDimension == TextureDimension.Tex2D);
                        bool softDepth = needPrivateDepth || data.IsMsaa;
                        if (softDepth && !hasDepth2D)
                            continue;

                        RenderTargetIdentifier attachment;
                        if (needPrivateDepth)
                            attachment = data.PrivateDepthRT;
                        else if (data.IsMsaa)
                            attachment = BuiltinRenderTextureType.None;
                        else
                            attachment = new RenderTargetIdentifier((RenderTargetIdentifier)data.SourceDepth, 0, CubemapFace.Unknown, slice);

                        RenderTargetIdentifier splatForComposite = data.GaussianSplatRT;
                        cmd.SetGlobalTexture(s_gaussianSplatRT, splatForComposite);
                        cmd.SetGlobalInteger(GaussianSplatRenderer.Props.UseGBufferDepth, deferred ? 1 : 0);
                        if (deferred || data.Filter == StochasticTemporalFilter.Reprojected)
                        {
                            // A failed cubemap bake can still use the allocated RGBA target for scalar temporal depth.
                            data.Mrt[0] = splatForComposite;
                            data.Mrt[1] = data.WantDeferred ? data.GaussianDepthRT : data.GaussianSplatDepthRT;
                            cmd.SetGlobalTexture(deferred ? GaussianSplatRenderer.Props.GaussianDepthRT :
                                GaussianSplatRenderer.Props.GaussianSplatDepthRT, data.Mrt[1]);
                            cmd.SetRenderTarget(data.Mrt, attachment);
                        }
                        else
                            cmd.SetRenderTarget(splatForComposite, attachment);
                        cmd.ClearRenderTarget(needPrivateDepth, true, Color.clear);
                        if (softDepth)
                        {
                            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.CameraDepthTexture, sampledDepth2D);
                            cmd.SetGlobalVector(GaussianSplatRenderer.Props.CameraZBufferParams,
                                GaussianSplatShadowRenderer.ComputeZBufferParams(camera.nearClipPlane, camera.farClipPlane));
                            cmd.SetGlobalVector(GaussianSplatRenderer.Props.SoftDepthOrthoParams,
                                GaussianSplatShadowRenderer.ComputeSoftDepthOrthoParams(camera));
                        }
                        cmd.SetViewport(viewport);
                        system.SetSoftDepthTest(cmd, softDepth);
                        system.SetWriteDepthGBuffer(cmd, deferred);
                        Material matComposite = system.SortAndRenderSplats(camera, cmd, proj, data.Width, data.Height, view);
                        system.SetWriteDepthGBuffer(cmd, false);
                        system.SetSoftDepthTest(cmd, false);
                        if (!matComposite)
                            break;

                        bool maskOk = deferred && data.ShadowRenderer.DispatchDeferredShadowMask(cmd, camera, view, proj,
                            data.GaussianDepthRT, data.ShadowMaskRT, data.ShadowTempRT, data.FullResShadowMaskRT,
                            Vector2.one, size, Vector2.one, data.MaskSize);
                        if (maskOk && data.ShadowRenderer.DispatchDeferredDebugView(cmd, cameraColor, size, targetSlice: slice))
                            continue;

                        bool alreadyLit = maskOk && data.Filter != StochasticTemporalFilter.None;
                        if (data.Filter != StochasticTemporalFilter.None)
                        {
                            int sceneHash = system.GetTemporalSceneHash();
                            int temporalHash = System.HashCode.Combine(sceneHash, 0);
                            if (alreadyLit)
                            {
                                cmd.SetRenderTarget(data.GaussianLitSplatRT);
                                cmd.SetViewport(viewport);
                                cmd.DrawProcedural(Matrix4x4.identity, matComposite, 2, MeshTopology.Triangles, 3);
                                cmd.SetGlobalTexture(s_gaussianSplatRT, data.GaussianLitSplatRT);
                                temporalHash = System.HashCode.Combine(sceneHash, 1, data.ShadowRenderer.GetTemporalShadowHash());
                            }
                            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.UseGBufferDepth, deferred ? 1 : 0);
                            splatForComposite = data.Pass.m_Temporal.Accumulate(cmd, camera, matComposite, temporalHash,
                                data.Filter, data.Width, data.Height, proj * view, eye, view);
                            cmd.SetGlobalTexture(s_gaussianSplatRT, splatForComposite);
                        }
                        if (maskOk && hasDepth2D)
                            data.ShadowRenderer.DispatchMeshReceiveShadow(cmd, splatForComposite, sampledDepth2D, cameraColor, size, slice);

                        cmd.BeginSample(GaussianSplatRenderSystem.s_ProfCompose);
                        CoreUtils.SetRenderTarget(cmd, cameraColor, depthSlice: slice);
                        cmd.SetViewport(viewport);
                        cmd.SetGlobalInteger(GaussianSplatRenderer.Props.SplatAlreadyLit, alreadyLit ? 1 : 0);
                        cmd.DrawProcedural(Matrix4x4.identity, matComposite, 0, MeshTopology.Triangles, 3);
                        cmd.SetGlobalInteger(GaussianSplatRenderer.Props.SplatAlreadyLit, 0);
                        cmd.EndSample(GaussianSplatRenderSystem.s_ProfCompose);
                    }
                    xr.StartSinglePass(cmd);
                });
            }
        }

        GSRenderPass m_Pass;
        bool m_HasCamera;

        public override void Create()
        {
            m_Pass?.Dispose();
            m_Pass = new GSRenderPass
            {
                renderPassEvent = RenderPassEvent.BeforeRenderingTransparents,
                requiresIntermediateTexture = true
            };
            m_Pass.ConfigureInput(ScriptableRenderPassInput.Depth);
        }

        public override void OnCameraPreCull(ScriptableRenderer renderer, in CameraData cameraData)
        {
            m_HasCamera = false;
            var system = GaussianSplatRenderSystem.instance;
            if (!system.GatherSplatsForCamera(cameraData.camera))
            {
                m_Pass.Reset(cameraData.camera);
                return;
            }

            m_HasCamera = true;
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (!m_HasCamera)
                return;
            renderer.EnqueuePass(m_Pass);
        }

        protected override void Dispose(bool disposing)
        {
            m_Pass?.Dispose();
            m_Pass = null;
        }
    }
}

#endif // #if GS_ENABLE_URP
