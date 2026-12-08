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
            internal void Dispose() => m_Temporal.Dispose();

            readonly RenderTargetIdentifier[] m_Mrt = new RenderTargetIdentifier[2];

            class ShadowPassData
            {
                internal GaussianSplatShadowRenderer ShadowRenderer;
                internal bool NeedsRender;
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
                internal TextureHandle CameraDepth, GaussianDepthRT, ShadowMaskRT, ShadowTempRT, FullResShadowMaskRT;
                internal RenderTargetIdentifier[] Mrt;
                internal Vector2Int MaskSize;
                internal bool WantDeferred, IsMsaa;
                internal GSRenderPass Pass;
                internal StochasticTemporalFilter Filter;
                internal Matrix4x4 Projection, View;
                internal int Eye, TargetSlice;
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

                    shadowBuilder.AllowGlobalStateModification(true);
                    shadowBuilder.AllowPassCulling(false);
                    shadowBuilder.SetRenderFunc(static (ShadowPassData data, UnsafeGraphContext context) =>
                    {
                        var cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                        using var _ = new ProfilingScope(cmd, s_ShadowProfilingSampler);
                        var cubemap = data.ShadowRenderer.GetOrCreateShadowCubemap();
                        if (cubemap != null && (data.NeedsRender || !data.ShadowRenderer.HasValidShadowCubemap))
                        {
                            data.ShadowRenderer.RenderShadowFaces(cmd, cubemap, drawMeshCasters: true);
                            if (data.ShadowRenderer.enableMeshShadowCasting)
                                cmd.SetViewProjectionMatrices(data.CameraData.GetViewMatrix(), data.CameraData.GetProjectionMatrix());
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
                passData.IsMsaa = rtDesc.msaaSamples > 1;
                rtDesc.msaaSamples = 1;
                rtDesc.bindMS = false;
                rtDesc.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;
                var textureHandle = UniversalRenderer.CreateRenderGraphTexture(renderGraph, rtDesc, GaussianSplatRTName, true);

                var filter = options.temporalFilter;
                passData.Pass = this;
                passData.Filter = filter;
                passData.Projection = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true);
                passData.View = cameraData.GetViewMatrix();
                passData.Eye = cameraData.xr.enabled ? cameraData.xr.multipassId + 1 : 0;
                passData.TargetSlice = cameraData.xr.enabled ? cameraData.xr.GetTextureArraySlice() : -1;
                passData.Width = rtDesc.width;
                passData.Height = rtDesc.height;
                passData.Mrt = m_Mrt;
                passData.ShadowRenderer = activeShadowRenderer;
                passData.WantDeferred = activeShadowRenderer != null && activeShadowRenderer.HasValidDeferredShadowSetup;
                if (passData.WantDeferred)
                {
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
                if (filter != StochasticTemporalFilter.None)
                {
                    var history = m_Temporal.Prepare(cameraData.camera, passData.Width, passData.Height, passData.Eye);
                    builder.UseTexture(renderGraph.ImportTexture(history.previousHandle), AccessFlags.ReadWrite);
                    builder.UseTexture(renderGraph.ImportTexture(history.nextHandle), AccessFlags.ReadWrite);
                }
                else
                    m_Temporal.Reset(cameraData.camera);

                passData.CameraData = cameraData;
                passData.SourceTexture = resourceData.activeColorTexture;
                passData.SourceDepth = resourceData.activeDepthTexture;
                passData.GaussianSplatRT = textureHandle;
                passData.CameraDepth = resourceData.cameraDepthTexture;
                if (passData.CameraDepth.IsValid() && !passData.CameraDepth.Equals(passData.SourceDepth))
                    builder.UseTexture(passData.CameraDepth, AccessFlags.Read);

                builder.UseTexture(resourceData.activeColorTexture, AccessFlags.ReadWrite);
                builder.UseTexture(resourceData.activeDepthTexture, AccessFlags.ReadWrite);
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
                    RenderTargetIdentifier cameraColor = new RenderTargetIdentifier((RenderTargetIdentifier)data.SourceTexture, 0, CubemapFace.Unknown, data.TargetSlice);
                    RenderTargetIdentifier cameraDepth = new RenderTargetIdentifier((RenderTargetIdentifier)data.SourceDepth, 0, CubemapFace.Unknown, data.TargetSlice);
                    RenderTargetIdentifier sampledDepth = data.CameraDepth.IsValid()
                        ? new RenderTargetIdentifier((RenderTargetIdentifier)data.CameraDepth, 0, CubemapFace.Unknown, data.TargetSlice) : cameraDepth;
                    RenderTargetIdentifier attachment = data.IsMsaa ? BuiltinRenderTextureType.None : cameraDepth;
                    RenderTargetIdentifier splatForComposite = data.GaussianSplatRT;
                    cmd.SetGlobalTexture(s_gaussianSplatRT, splatForComposite);
                    cmd.SetGlobalVector(GaussianSplatRenderer.Props.CameraTargetTextureTexelSize, Vector4.zero);
                    if (!deferred)
                    {
                        system.SetActiveShadowCubemap(null);
                        system.SetShadowDisabledGlobals(cmd);
                    }
                    cmd.SetGlobalInt(GaussianSplatRenderer.Props.UseGBufferDepth, deferred ? 1 : 0);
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
                    cmd.ClearRenderTarget(false, true, Color.clear);
                    bool softDepth = data.IsMsaa && data.CameraDepth.IsValid();
                    if (softDepth)
                    {
                        cmd.SetGlobalTexture(GaussianSplatRenderer.Props.CameraDepthTexture, sampledDepth);
                        cmd.SetGlobalVector(GaussianSplatRenderer.Props.CameraZBufferParams,
                            GaussianSplatShadowRenderer.ComputeZBufferParams(camera.nearClipPlane, camera.farClipPlane));
                        cmd.SetGlobalVector(GaussianSplatRenderer.Props.SoftDepthOrthoParams,
                            GaussianSplatShadowRenderer.ComputeSoftDepthOrthoParams(camera));
                    }
                    var viewport = new Rect(0, 0, data.Width, data.Height);
                    cmd.SetViewport(viewport);
                    system.SetSoftDepthTest(cmd, softDepth);
                    system.SetWriteDepthGBuffer(cmd, deferred);
                    Material matComposite = system.SortAndRenderSplats(camera, cmd, data.Projection, data.Width, data.Height, data.View);
                    system.SetWriteDepthGBuffer(cmd, false);
                    system.SetSoftDepthTest(cmd, false);
                    if (!matComposite)
                        return;
                    if (data.Filter != StochasticTemporalFilter.None)
                    {
                        splatForComposite = data.Pass.m_Temporal.Accumulate(cmd, camera, matComposite, system.GetTemporalSceneHash(),
                            data.Filter, data.Width, data.Height, data.Projection * data.View, data.Eye, data.View);
                        cmd.SetGlobalTexture(s_gaussianSplatRT, splatForComposite);
                    }
                    if (deferred && data.ShadowRenderer.DispatchDeferredShadowPasses(cmd, camera, data.View, data.Projection,
                        splatForComposite, data.GaussianDepthRT, data.ShadowMaskRT, data.ShadowTempRT, data.FullResShadowMaskRT,
                        cameraColor, sampledDepth, Vector2.one, new Vector2Int(data.Width, data.Height), Vector2.one, data.MaskSize,
                        allowMeshReceive: !data.IsMsaa || data.CameraDepth.IsValid()))
                        return;
                    cmd.BeginSample(GaussianSplatRenderSystem.s_ProfCompose);
                    CoreUtils.SetRenderTarget(cmd, cameraColor, depthSlice: data.TargetSlice);
                    cmd.SetViewport(viewport);
                    cmd.SetGlobalVector(GaussianSplatShadowRenderer.CompositeViewportId, Vector4.zero);
                    cmd.DrawProcedural(Matrix4x4.identity, matComposite, 0, MeshTopology.Triangles, 3);
                    cmd.EndSample(GaussianSplatRenderSystem.s_ProfCompose);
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
