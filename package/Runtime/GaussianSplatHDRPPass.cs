// SPDX-License-Identifier: MIT
#if GS_ENABLE_HDRP

using System;
using System.Reflection;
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
        // HDRP 14 and 17 expose XRPass through an internal HDCamera property.
        static readonly Func<HDCamera, XRPass> s_GetXrPass = typeof(HDCamera)
            .GetProperty("xr", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?
            .GetGetMethod(true)?.CreateDelegate(typeof(Func<HDCamera, XRPass>)) as Func<HDCamera, XRPass>;
        RTHandle m_RenderTarget, m_DepthTarget, m_GBufferDepthTarget, m_ResolvedDepthRT, m_PrivateDepthRT, m_LitRenderTarget;
        RTHandle m_ShadowMaskRT, m_ShadowTempRT, m_ShadowMaskHalfRT, m_ShadowTempHalfRT;
        GaussianSplatTemporalAccumulator m_Temporal;
        Material m_ResolveDepthFallbackMat;
        readonly RenderTargetIdentifier[] m_MrtTargets = new RenderTargetIdentifier[2];

        static RTHandle Allocate(string name, GraphicsFormat format, float scale = 1f) =>
            RTHandles.Alloc(Vector2.one * scale, slices: 1, dimension: TextureDimension.Tex2D, colorFormat: format, useDynamicScale: true,
                filterMode: FilterMode.Point, wrapMode: TextureWrapMode.Clamp, name: name);

        protected override void Setup(ScriptableRenderContext renderContext, CommandBuffer cmd)
        {
            m_Temporal = new GaussianSplatTemporalAccumulator();
            m_RenderTarget = Allocate("_GaussianSplatRT", GraphicsFormat.R16G16B16A16_SFloat);
        }

        protected override void Execute(CustomPassContext ctx)
        {
            var cam = ctx.hdCamera.camera;
            var xr = s_GetXrPass?.Invoke(ctx.hdCamera) ?? XRSystem.emptyPass;
            int viewCount = xr.enabled && xr.singlePassEnabled ? xr.viewCount : 1;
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
            xr.StopSinglePass(cmd);
            var cubemap = shadow != null ? shadow.GetOrCreateShadowCubemap() : null;
            if (cubemap != null)
            {
                if (shadow.IsRenderNeeded() || !shadow.HasValidShadowCubemap)
                {
                    var cameraView = xr.enabled ? xr.GetViewMatrix(0) : cam.worldToCameraMatrix;
                    shadow.RenderShadowFaces(cmd, cubemap, drawMeshCasters: true, restoreInvertCulling: cameraView.determinant > 0f);
                    if (shadow.enableMeshShadowCasting)
                        cmd.SetViewProjectionMatrices(cam.worldToCameraMatrix, cam.projectionMatrix);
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
            var depthTexture = ctx.cameraDepthBuffer.rt;
            TextureDimension depthDim = depthTexture ? depthTexture.dimension : TextureXR.dimension;
            bool isMsaa = depthTexture ? depthTexture.antiAliasing > 1 : ctx.hdCamera.msaaEnabled;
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
            bool allowMeshReceive = !isAfterPostProcess && deferred && shadow.enableMeshShadowReceiving;
            bool stochastic = options.m_Transparency == TransparencyMode.Stochastic;
            bool needPrivateDepth = stochastic && (isMsaa || allowMeshReceive);
            bool needExtractDepth = isMsaa || needPrivateDepth || depthDim == TextureDimension.Tex2DArray || allowMeshReceive;
            if (needExtractDepth)
                m_ResolvedDepthRT ??= Allocate("_GSResolvedSceneDepth", GraphicsFormat.R32_SFloat);
            if (needPrivateDepth)
            {
                m_PrivateDepthRT ??= RTHandles.Alloc(Vector2.one, slices: 1, depthBufferBits: DepthBits.Depth32,
                    colorFormat: GraphicsFormat.None, filterMode: FilterMode.Point, wrapMode: TextureWrapMode.Clamp,
                    dimension: TextureDimension.Tex2D, useDynamicScale: true, name: "_GSSplatPrivateDepth");
            }

            RTHandle splatDepth = null;
            RTHandle mask = null;
            RTHandle temp = null;
            if (deferred)
            {
                splatDepth = m_GBufferDepthTarget ??= Allocate("_GaussianDepthRT", GraphicsFormat.R32G32B32A32_SFloat);
                m_ShadowMaskRT ??= Allocate("_ShadowMaskRT", GraphicsFormat.R16_SFloat);
                if (shadow.halfResShadow)
                {
                    mask = m_ShadowMaskHalfRT ??= Allocate("_ShadowMaskHalfRT", GraphicsFormat.R16_SFloat, 0.5f);
                    temp = m_ShadowTempHalfRT ??= Allocate("_ShadowMaskTempHalfRT", GraphicsFormat.R16_SFloat, 0.5f);
                }
                else
                {
                    mask = m_ShadowMaskRT;
                    temp = m_ShadowTempRT ??= Allocate("_ShadowMaskTempRT", GraphicsFormat.R16_SFloat);
                }
                if (filter != StochasticTemporalFilter.None)
                    m_LitRenderTarget ??= Allocate("_GaussianLitSplatRT", GraphicsFormat.R16G16B16A16_SFloat);
            }
            else if (filter == StochasticTemporalFilter.Reprojected)
                splatDepth = m_DepthTarget ??= Allocate("_GaussianSplatDepthRT", GraphicsFormat.R32_SFloat);

            if (!deferred)
                system.SetShadowDisabledGlobals(cmd);
            if (filter == StochasticTemporalFilter.None)
                m_Temporal.Reset(cam);
            cmd.SetGlobalVector(GaussianSplatRenderer.Props.CameraTargetTextureTexelSize, Vector4.zero);
            cmd.SetGlobalVector(GaussianSplatShadowRenderer.CompositeViewportId, Vector4.zero);
            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.SplatAlreadyLit, 0);

            var viewport = new Rect(0, 0, splatSize.x, splatSize.y);
            RenderTargetIdentifier cameraColor = ctx.cameraColorBuffer.nameID;
            RenderTargetIdentifier rawSceneDepth = ctx.cameraDepthBuffer.nameID;
            bool depthSourceIsMsaa = isMsaa && (!depthTexture || depthTexture.bindTextureMS);
            for (int v = 0; v < viewCount; ++v)
            {
                Matrix4x4 view = xr.enabled ? xr.GetViewMatrix(v) : cam.worldToCameraMatrix;
                Matrix4x4 projection = xr.enabled ? GL.GetGPUProjectionMatrix(xr.GetProjMatrix(v), true) : ctx.hdCamera.mainViewConstants.projMatrix;
                int eye = xr.enabled ? (xr.singlePassEnabled ? v + 1 : xr.multipassId + 1) : 0;
                int targetSlice = xr.enabled ? xr.GetTextureArraySlice(v) : 0;

                bool extracted = false;
                if (needExtractDepth)
                {
                    if (shadow)
                        extracted = shadow.DispatchExtractSceneDepth(cmd, rawSceneDepth, depthDim, depthSourceIsMsaa, targetSlice, m_ResolvedDepthRT, splatSize);
                    if (!extracted)
                    {
                        if (options.shaderDeferredShadow && !m_ResolveDepthFallbackMat)
                            m_ResolveDepthFallbackMat = CoreUtils.CreateEngineMaterial(options.shaderDeferredShadow);
                        extracted = GaussianSplatShadowRenderer.DispatchExtractSceneDepth(cmd, m_ResolveDepthFallbackMat,
                            rawSceneDepth, depthDim, depthSourceIsMsaa, targetSlice, m_ResolvedDepthRT, splatSize);
                    }
                }
                RenderTargetIdentifier sampledDepth2D = extracted ? (RenderTargetIdentifier)m_ResolvedDepthRT : rawSceneDepth;
                bool hasDepth2D = extracted || (!depthSourceIsMsaa && depthDim == TextureDimension.Tex2D);
                bool softDepth = needPrivateDepth || isMsaa;
                if (softDepth && !hasDepth2D)
                    continue;

                RenderTargetIdentifier attachment;
                if (needPrivateDepth)
                    attachment = m_PrivateDepthRT.nameID;
                else if (isMsaa)
                    attachment = BuiltinRenderTextureType.None;
                else
                    attachment = new RenderTargetIdentifier(rawSceneDepth, 0, CubemapFace.Unknown, targetSlice);

                RenderTargetIdentifier splatForComposite = m_RenderTarget;
                cmd.SetGlobalTexture(GaussianSplatRenderer.Props.GaussianSplatRT, splatForComposite);
                cmd.SetGlobalInteger(GaussianSplatRenderer.Props.UseGBufferDepth, deferred ? 1 : 0);
                if (splatDepth != null)
                {
                    cmd.SetGlobalTexture(deferred ? GaussianSplatRenderer.Props.GaussianDepthRT :
                        GaussianSplatRenderer.Props.GaussianSplatDepthRT, splatDepth);
                    m_MrtTargets[0] = splatForComposite;
                    m_MrtTargets[1] = splatDepth;
                    cmd.SetRenderTarget(m_MrtTargets, attachment);
                }
                else
                    cmd.SetRenderTarget(splatForComposite, attachment);
                cmd.ClearRenderTarget(needPrivateDepth, true, Color.clear);
                if (softDepth)
                {
                    cmd.SetGlobalTexture(GaussianSplatRenderer.Props.CameraDepthTexture, sampledDepth2D);
                    cmd.SetGlobalVector(GaussianSplatRenderer.Props.CameraZBufferParams,
                        GaussianSplatShadowRenderer.ComputeZBufferParams(cam.nearClipPlane, cam.farClipPlane));
                    cmd.SetGlobalVector(GaussianSplatRenderer.Props.SoftDepthOrthoParams,
                        GaussianSplatShadowRenderer.ComputeSoftDepthOrthoParams(cam));
                }
                cmd.SetViewport(viewport);
                system.SetSoftDepthTest(cmd, softDepth);
                system.SetWriteDepthGBuffer(cmd, deferred);
                Material matComposite = system.SortAndRenderSplats(cam, cmd, projection, splatSize.x, splatSize.y, view);
                system.SetWriteDepthGBuffer(cmd, false);
                system.SetSoftDepthTest(cmd, false);
                if (!matComposite)
                    break;

                bool maskOk = deferred && shadow.DispatchDeferredShadowMask(cmd, cam, view, projection, m_GBufferDepthTarget,
                    mask, temp, m_ShadowMaskRT, m_GBufferDepthTarget.rtHandleProperties.rtHandleScale, splatSize,
                    mask.rtHandleProperties.rtHandleScale, Vector2Int.Max(Vector2Int.one, mask.GetScaledSize(splatSize)));
                if (maskOk && shadow.DispatchDeferredDebugView(cmd, cameraColor, splatSize, targetSize, targetSlice))
                    continue;

                bool alreadyLit = maskOk && filter != StochasticTemporalFilter.None;
                if (filter != StochasticTemporalFilter.None)
                {
                    int sceneHash = system.GetTemporalSceneHash();
                    int temporalHash = System.HashCode.Combine(sceneHash, 0);
                    if (alreadyLit)
                    {
                        cmd.SetRenderTarget(m_LitRenderTarget);
                        cmd.SetViewport(viewport);
                        cmd.DrawProcedural(Matrix4x4.identity, matComposite, 2, MeshTopology.Triangles, 3);
                        cmd.SetGlobalTexture(GaussianSplatRenderer.Props.GaussianSplatRT, m_LitRenderTarget);
                        temporalHash = System.HashCode.Combine(sceneHash, 1, shadow.GetTemporalShadowHash());
                    }
                    cmd.SetGlobalInteger(GaussianSplatRenderer.Props.UseGBufferDepth, deferred ? 1 : 0);
                    splatForComposite = m_Temporal.Accumulate(cmd, cam, matComposite, temporalHash,
                        filter, splatSize.x, splatSize.y, projection * view, eye, view);
                    cmd.SetGlobalTexture(GaussianSplatRenderer.Props.GaussianSplatRT, splatForComposite);
                }
                if (maskOk && allowMeshReceive && hasDepth2D)
                    shadow.DispatchMeshReceiveShadow(cmd, splatForComposite, sampledDepth2D, cameraColor, splatSize, targetSlice);

                cmd.BeginSample(GaussianSplatRenderSystem.s_ProfCompose);
                CoreUtils.SetRenderTarget(cmd, ctx.cameraColorBuffer, ClearFlag.None, depthSlice: targetSlice);
                cmd.SetViewport(new Rect(0, 0, targetSize.x, targetSize.y));
                cmd.SetGlobalVector(GaussianSplatShadowRenderer.CompositeViewportId, new Vector4(targetSize.x, targetSize.y, splatSize.x, splatSize.y));
                cmd.SetGlobalInteger(GaussianSplatRenderer.Props.SplatAlreadyLit, alreadyLit ? 1 : 0);
                cmd.DrawProcedural(Matrix4x4.identity, matComposite, 0, MeshTopology.Triangles, 3, 1);
                cmd.SetGlobalInteger(GaussianSplatRenderer.Props.SplatAlreadyLit, 0);
                cmd.SetGlobalVector(GaussianSplatShadowRenderer.CompositeViewportId, Vector4.zero);
                cmd.EndSample(GaussianSplatRenderSystem.s_ProfCompose);
            }
            xr.StartSinglePass(cmd);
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
            m_PrivateDepthRT?.Release();
            m_LitRenderTarget?.Release();
            m_PrivateDepthRT = m_LitRenderTarget = null;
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
