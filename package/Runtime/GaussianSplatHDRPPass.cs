// SPDX-License-Identifier: MIT
#if GS_ENABLE_HDRP

using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace GaussianSplatting.Runtime
{
    [System.Serializable]
    class GaussianSplatHDRPPass : CustomPass
    {
        static bool s_LoggedAfterPostProcessWarning;
        static readonly int s_MsaaDepthTextureId = Shader.PropertyToID("_GSMsaaDepthTexture");
        RTHandle m_RenderTarget, m_DepthTarget, m_GBufferDepthTarget, m_ResolvedDepthRT;
        RTHandle m_ShadowMaskRT, m_ShadowTempRT, m_ShadowMaskHalfRT, m_ShadowTempHalfRT;
        GaussianSplatTemporalAccumulator m_Temporal;
        Material m_ResolveDepthFallbackMat;
        readonly RenderTargetIdentifier[] m_MrtTargets = new RenderTargetIdentifier[2];

        static RTHandle Allocate(string name, GraphicsFormat format, float scale = 1f) =>
            RTHandles.Alloc(Vector2.one * scale, colorFormat: format, useDynamicScale: true,
                filterMode: FilterMode.Point, wrapMode: TextureWrapMode.Clamp, name: name);

        protected override void Setup(ScriptableRenderContext renderContext, CommandBuffer cmd)
        {
            m_Temporal = new GaussianSplatTemporalAccumulator();
            m_RenderTarget = Allocate("_GaussianSplatRT", GraphicsFormat.R16G16B16A16_SFloat);
        }

        protected override void Execute(CustomPassContext ctx)
        {
            var cam = ctx.hdCamera.camera;
            Matrix4x4 view = cam.worldToCameraMatrix;
            Matrix4x4 projection = ctx.hdCamera.mainViewConstants.projMatrix;
            var system = GaussianSplatRenderSystem.instance;
            if (!system.GatherSplatsForCamera(cam))
            {
                m_Temporal.Reset(cam);
                return;
            }

            var cmd = ctx.cmd;
            var options = GaussianSplatRenderingOptions.instance;
            var filter = options.temporalFilter;
            var shadow = options.m_RenderMode == RenderMode.Splats ? system.GetActiveShadowRenderer() : null;
            var cubemap = shadow != null ? shadow.GetOrCreateShadowCubemap() : null;
            if (cubemap != null)
            {
                if (shadow.IsRenderNeeded() || !shadow.HasValidShadowCubemap)
                {
                    shadow.RenderShadowFaces(cmd, cubemap, drawMeshCasters: true);
                    if (shadow.enableMeshShadowCasting)
                        cmd.SetViewProjectionMatrices(view, cam.projectionMatrix);
                }
                else
                    shadow.TickStaticBufferRelease();

                if (shadow.HasValidShadowCubemap)
                {
                    cmd.SetGlobalTexture(GaussianSplatRenderer.Props.ShadowCubemap, cubemap);
                    cmd.SetGlobalTexture(GaussianSplatRenderer.Props.SplatOnlyShadowCubemap, shadow.GetSplatOnlyShadowCubemap(cubemap));
                    shadow.SetGlobalShadowParameters(cmd, true);
                }
                else
                    cubemap = null;
            }
            bool deferred = cubemap != null && shadow.HasValidDeferredShadowSetup;
            bool isMsaa = ctx.hdCamera.msaaEnabled;
            bool isAfterPostProcess = injectionPoint == CustomPassInjectionPoint.AfterPostProcess;
            if (deferred && isAfterPostProcess && !s_LoggedAfterPostProcessWarning)
            {
                Debug.LogWarning("[GaussianSplatHDRPPass] AfterPostProcess disables mesh shadow receiving. Use BeforeTransparent to receive shadows on meshes.");
                s_LoggedAfterPostProcessWarning = true;
            }
            system.SetActiveShadowCubemap(deferred ? cubemap : null);
            var splatSize = new Vector2Int(Mathf.Max(1, ctx.hdCamera.actualWidth), Mathf.Max(1, ctx.hdCamera.actualHeight));
            // HDRP publishes its unscaled camera viewport through the dynamic resolution handler.
            var targetSize = isAfterPostProcess
                ? Vector2Int.Max(Vector2Int.one, DynamicResolutionHandler.instance.finalViewport)
                : splatSize;
            bool resolvedMsaaDepth = false;
            if (isMsaa)
            {
                m_ResolvedDepthRT ??= Allocate("_GSResolvedSceneDepth", GraphicsFormat.R32_SFloat);
                if (shadow != null)
                    resolvedMsaaDepth = shadow.DispatchResolveMsaaDepth(cmd, ctx.cameraDepthBuffer, m_ResolvedDepthRT, splatSize);
                if (!resolvedMsaaDepth)
                {
                    if (!m_ResolveDepthFallbackMat)
                    {
                        var sh = options.shaderDeferredShadow;
                        if (sh) m_ResolveDepthFallbackMat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
                    }
                    if (m_ResolveDepthFallbackMat)
                    {
                        cmd.SetGlobalTexture(s_MsaaDepthTextureId, ctx.cameraDepthBuffer);
                        cmd.SetRenderTarget(m_ResolvedDepthRT);
                        cmd.SetViewport(new Rect(0, 0, splatSize.x, splatSize.y));
                        cmd.DrawProcedural(Matrix4x4.identity, m_ResolveDepthFallbackMat, 6, MeshTopology.Triangles, 3, 1);
                        resolvedMsaaDepth = true;
                    }
                }
            }
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.GaussianSplatRT, m_RenderTarget);
            cmd.SetGlobalVector(GaussianSplatRenderer.Props.CameraTargetTextureTexelSize, Vector4.zero);
            if (!deferred)
                system.SetShadowDisabledGlobals(cmd);
            cmd.SetGlobalInt(GaussianSplatRenderer.Props.UseGBufferDepth, deferred ? 1 : 0);
            if (deferred || filter == StochasticTemporalFilter.Reprojected)
            {
                RTHandle depth;
                if (deferred)
                    depth = m_GBufferDepthTarget ??= Allocate("_GaussianDepthRT", GraphicsFormat.R32G32B32A32_SFloat);
                else
                    depth = m_DepthTarget ??= Allocate("_GaussianSplatDepthRT", GraphicsFormat.R32_SFloat);
                cmd.SetGlobalTexture(deferred ? GaussianSplatRenderer.Props.GaussianDepthRT : GaussianSplatRenderer.Props.GaussianSplatDepthRT, depth);
                m_MrtTargets[0] = m_RenderTarget;
                m_MrtTargets[1] = depth;
                RenderTargetIdentifier attachment = isMsaa ? BuiltinRenderTextureType.None : ctx.cameraDepthBuffer.nameID;
                CoreUtils.SetRenderTarget(cmd, m_MrtTargets, attachment, ClearFlag.Color, Color.clear);
            }
            else if (isMsaa)
                CoreUtils.SetRenderTarget(cmd, m_RenderTarget, ClearFlag.Color, Color.clear);
            else
                CoreUtils.SetRenderTarget(cmd, m_RenderTarget, ctx.cameraDepthBuffer, ClearFlag.Color, Color.clear);
            if (resolvedMsaaDepth)
            {
                cmd.SetGlobalTexture(GaussianSplatRenderer.Props.CameraDepthTexture, m_ResolvedDepthRT);
                cmd.SetGlobalVector(GaussianSplatRenderer.Props.CameraZBufferParams, GaussianSplatShadowRenderer.ComputeZBufferParams(cam.nearClipPlane, cam.farClipPlane));
                cmd.SetGlobalVector(GaussianSplatRenderer.Props.SoftDepthOrthoParams, GaussianSplatShadowRenderer.ComputeSoftDepthOrthoParams(cam));
            }
            cmd.SetViewport(new Rect(0, 0, splatSize.x, splatSize.y));
            system.SetSoftDepthTest(cmd, resolvedMsaaDepth);
            system.SetWriteDepthGBuffer(cmd, deferred);
            Material matComposite = system.SortAndRenderSplats(cam, cmd, projection, splatSize.x, splatSize.y, view);
            system.SetWriteDepthGBuffer(cmd, false);
            system.SetSoftDepthTest(cmd, false);
            if (!matComposite)
                return;
            RenderTargetIdentifier splatForComposite = m_RenderTarget;
            if (filter != StochasticTemporalFilter.None)
            {
                splatForComposite = m_Temporal.Accumulate(cmd, cam, matComposite, system.GetTemporalSceneHash(),
                    filter, splatSize.x, splatSize.y, projection * view, view: view);
                cmd.SetGlobalTexture(GaussianSplatRenderer.Props.GaussianSplatRT, splatForComposite);
            }
            else
                m_Temporal.Reset(cam);
            if (deferred)
            {
                m_ShadowMaskRT ??= Allocate("_ShadowMaskRT", GraphicsFormat.R16_SFloat);
                if (shadow.halfResShadow)
                {
                    m_ShadowMaskHalfRT ??= Allocate("_ShadowMaskHalfRT", GraphicsFormat.R16_SFloat, 0.5f);
                    m_ShadowTempHalfRT ??= Allocate("_ShadowTempHalfRT", GraphicsFormat.R16_SFloat, 0.5f);
                }
                else
                    m_ShadowTempRT ??= Allocate("_ShadowMaskTempRT", GraphicsFormat.R16_SFloat);
                var mask = shadow.halfResShadow ? m_ShadowMaskHalfRT : m_ShadowMaskRT;
                var temp = shadow.halfResShadow ? m_ShadowTempHalfRT : m_ShadowTempRT;
                var maskSize = Vector2Int.Max(Vector2Int.one, mask.GetScaledSize(splatSize));
                Vector2 depthScale = m_GBufferDepthTarget.rtHandleProperties.rtHandleScale;
                Vector2 maskScale = mask.rtHandleProperties.rtHandleScale;
                RenderTargetIdentifier sceneDepthForMesh = resolvedMsaaDepth ? (RenderTargetIdentifier)m_ResolvedDepthRT : (RenderTargetIdentifier)ctx.cameraDepthBuffer;
                if (shadow.DispatchDeferredShadowPasses(cmd, cam, view, projection,
                    splatForComposite, m_GBufferDepthTarget, mask, temp,
                    m_ShadowMaskRT, ctx.cameraColorBuffer, sceneDepthForMesh, depthScale, splatSize, maskScale, maskSize,
                    allowMeshReceive: (!isMsaa || resolvedMsaaDepth) && !isAfterPostProcess,
                    targetViewportSize: targetSize,
                    sceneDepthProjMatrix: projection))
                    return;
            }
            cmd.BeginSample(GaussianSplatRenderSystem.s_ProfCompose);
            CoreUtils.SetRenderTarget(cmd, ctx.cameraColorBuffer, ClearFlag.None);
            cmd.SetViewport(new Rect(0, 0, targetSize.x, targetSize.y));
            cmd.SetGlobalVector(GaussianSplatShadowRenderer.CompositeViewportId, new Vector4(targetSize.x, targetSize.y, splatSize.x, splatSize.y));
            cmd.DrawProcedural(Matrix4x4.identity, matComposite, 0, MeshTopology.Triangles, 3, 1);
            cmd.SetGlobalVector(GaussianSplatShadowRenderer.CompositeViewportId, Vector4.zero);
            cmd.EndSample(GaussianSplatRenderSystem.s_ProfCompose);
        }

        protected override void Cleanup()
        {
            m_RenderTarget?.Release();
            m_DepthTarget?.Release();
            m_GBufferDepthTarget?.Release();
            m_ShadowMaskRT?.Release();
            m_ShadowTempRT?.Release();
            m_ShadowMaskHalfRT?.Release();
            m_ShadowTempHalfRT?.Release();
            m_ResolvedDepthRT?.Release();
            m_RenderTarget = m_DepthTarget = m_GBufferDepthTarget = m_ResolvedDepthRT = null;
            m_ShadowMaskRT = m_ShadowTempRT = m_ShadowMaskHalfRT = m_ShadowTempHalfRT = null;
            m_Temporal?.Dispose();
            m_Temporal = null;
            if (m_ResolveDepthFallbackMat)
            {
                CoreUtils.Destroy(m_ResolveDepthFallbackMat);
                m_ResolveDepthFallbackMat = null;
            }
        }
    }
}

#endif
