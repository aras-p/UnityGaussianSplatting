// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Profiling;
using Unity.Profiling.LowLevel;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.XR;
using SplatProps = GaussianSplatting.Runtime.GaussianSplatRenderer.Props;

namespace GaussianSplatting.Runtime
{
#if UNITY_6000_5_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    class GaussianSplatRenderSystem
    {
        // ReSharper disable MemberCanBePrivate.Global - used by HDRP/URP features that are not always compiled
        internal static readonly ProfilerMarker s_ProfDraw = new(ProfilerCategory.Render, "GaussianSplat.Draw", MarkerFlags.SampleGPU);
        internal static readonly ProfilerMarker s_ProfCompose = new(ProfilerCategory.Render, "GaussianSplat.Compose", MarkerFlags.SampleGPU);
        internal static readonly ProfilerMarker s_ProfCalcView = new(ProfilerCategory.Render, "GaussianSplat.CalcView", MarkerFlags.SampleGPU);
        // ReSharper restore MemberCanBePrivate.Global

        public static GaussianSplatRenderSystem instance => ms_Instance ??= new GaussianSplatRenderSystem();
        static GaussianSplatRenderSystem ms_Instance;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStaticState()
        {
            var previous = ms_Instance;
            if (previous == null)
                return;

            previous.CleanupAfterAllSplatsDeleted();
            ms_Instance = null;

            // ExecuteAlways components can stay enabled when scene reload is disabled.
            foreach (var splat in previous.m_Splats.Keys)
            {
                if (splat != null && splat.isActiveAndEnabled)
                    instance.RegisterSplat(splat);
            }
            foreach (var shadow in previous.m_ShadowRenderers)
            {
                if (shadow != null && shadow.isActiveAndEnabled)
                {
                    shadow.MarkShadowsDirty();
                    instance.RegisterShadowRenderer(shadow);
                }
            }
        }

        readonly Dictionary<GaussianSplatRenderer, MaterialPropertyBlock> m_Splats = new();
        readonly HashSet<Camera> m_CameraCommandBuffersDone = new();
        readonly List<(GaussianSplatRenderer, MaterialPropertyBlock)> m_ActiveSplats = new();
        readonly RenderTargetIdentifier[] m_SplatTargets =
        {
            new(GaussianSplatRenderer.Props.GaussianSplatRT),
            new(GaussianSplatRenderer.Props.GaussianSplatDepthRT)
        };
        readonly HashSet<Camera> m_CamerasForcedIntoTexture = new();
        static readonly int s_PrivateDepthRT = Shader.PropertyToID("_GSSplatPrivateDepth");
        static readonly int s_ShadowMaskRT = Shader.PropertyToID("_GSShadowMaskWorkRT");
        static readonly int s_ShadowMaskTempRT = Shader.PropertyToID("_ShadowMaskTempRT");
        static readonly int s_FullResShadowMaskRT = Shader.PropertyToID("_FullResShadowMaskRT");
        static readonly int s_LitSplatRT = Shader.PropertyToID("_GaussianLitSplatRT");

        readonly List<GaussianSplatShadowRenderer> m_ShadowRenderers = new();
        RenderTexture m_ActiveShadowCubemap;
        Cubemap m_DummyShadowCubemap;
        Texture2DArray m_DummyShadowArray;
        CommandBuffer m_CommandBuffer;
        GraphicsBuffer m_QuadIndexBuffer;
        GraphicsBuffer m_GlobalUniforms;
        Material m_MatSplats, m_MatComposite, m_MatDebugPoints;
        uint m_FrameOffset;
        GraphicsBuffer m_GpuView, m_GpuSortDistances, m_GpuSortKeys;
        GpuSorting m_Sorter;
        GpuSorting.Args m_SorterArgs;
        readonly MaterialPropertyBlock m_DrawProperties = new();
        int m_SplatCount;
        string m_BufferError;
        const int kGpuViewDataSize = 40;
        GaussianSplatTemporalAccumulator m_TemporalAccumulator;
        int m_SceneVersion;
#if UNITY_EDITOR
        readonly HashSet<Camera> m_RenderedSceneViews = new();
#endif

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size = 16)]
        struct SplatGlobalUniforms // match cbuffer SplatGlobalUniforms in shaders
        {
            // ReSharper disable once NotAccessedField.Local - used on shader side
            public uint transparencyMode;
            // ReSharper disable once NotAccessedField.Local - used on shader side
            public uint frameOffset;
        }

        public void RegisterSplat(GaussianSplatRenderer r)
        {
            if (m_Splats.Count == 0)
            {
                if (GraphicsSettings.currentRenderPipeline == null)
                    Camera.onPreCull += OnPreCullCamera;
#if UNITY_EDITOR
                UnityEditor.ObjectChangeEvents.changesPublished += OnSceneChanged;
                UnityEditor.SceneView.beforeSceneGui += OnBeforeSceneGUI;
#endif
            }

            m_Splats.Add(r, new MaterialPropertyBlock());
            InvalidateTemporalHistory();
        }

        public void UnregisterSplat(GaussianSplatRenderer r)
        {
            if (!m_Splats.ContainsKey(r))
                return;
            m_Splats.Remove(r);
            InvalidateTemporalHistory();
            if (m_Splats.Count == 0)
                CleanupAfterAllSplatsDeleted();
        }

        public void RegisterShadowRenderer(GaussianSplatShadowRenderer sr)
        {
            if (!m_ShadowRenderers.Contains(sr))
                m_ShadowRenderers.Add(sr);
        }

        public void UnregisterShadowRenderer(GaussianSplatShadowRenderer sr)
        {
            if (m_ShadowRenderers.Remove(sr) && m_ShadowRenderers.Count == 0)
            {
                m_ActiveShadowCubemap = null;
                if (m_Splats.Count == 0)
                    DestroyDummyShadowCubemap();
            }
        }

        public GaussianSplatShadowRenderer GetActiveShadowRenderer()
        {
            foreach (var sr in m_ShadowRenderers)
            {
                if (sr != null && sr.isActiveAndEnabled && sr.HasValidSplatSources &&
                    sr.HasValidLightSource && sr.HasValidShadowCasterSetup)
                    return sr;
            }
            return null;
        }

        public void SetActiveShadowCubemap(RenderTexture cubemap)
        {
            m_ActiveShadowCubemap = cubemap;
        }

        internal Texture GetActiveShadowCubemapForCompute(out bool enabled)
        {
            enabled = m_ActiveShadowCubemap != null && m_ActiveShadowCubemap.IsCreated();
            if (enabled)
                return m_ActiveShadowCubemap;

            return GetDummyShadowCubemap();
        }

        internal void SetWriteDepthGBuffer(CommandBuffer cmd, bool enabled)
        {
            if (enabled) cmd.EnableShaderKeyword("GS_WRITE_DEPTH_GBUFFER");
            else cmd.DisableShaderKeyword("GS_WRITE_DEPTH_GBUFFER");
        }

        internal void SetSoftDepthTest(CommandBuffer cmd, bool enabled)
        {
            if (enabled) cmd.EnableShaderKeyword("GS_SOFT_DEPTH_TEST");
            else cmd.DisableShaderKeyword("GS_SOFT_DEPTH_TEST");
        }

        internal void SetShadowDisabledGlobals(CommandBuffer cmd)
        {
            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.ShadowEnabled, 0);
            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.UseGBufferDepth, 0);
            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.SplatAlreadyLit, 0);
            SetActiveShadowCubemap(null);
            var array = GetDummyShadowTex2DArray();
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.QtsmCrossingsArray, array);
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.QtsmMetaArray, array);
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.QtsmMeshDepthArray, array);
            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.QtsmHasMeshDepth, 0);
            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.ShadowBackendMode, 0);
            cmd.SetGlobalVector(GaussianSplatRenderer.Props.QtsmParams, Vector4.one);
            var dummy = GetDummyShadowCubemap();
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.ShadowCubemap, dummy);
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.SplatOnlyShadowCubemap, dummy);
        }

        internal Texture2DArray GetDummyShadowTex2DArray()
        {
            if (!m_DummyShadowArray)
            {
                m_DummyShadowArray = new Texture2DArray(1, 1, 6, TextureFormat.RGBA32, false, true)
                {
                    name = "GS_DummyShadowArray", hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
                };
                var clear = new[] { Color.clear };
                for (int face = 0; face < 6; face++)
                    m_DummyShadowArray.SetPixels(clear, face);
                m_DummyShadowArray.Apply(false, true);
            }
            return m_DummyShadowArray;
        }

        internal Cubemap GetDummyShadowCubemap()
        {
            if (m_DummyShadowCubemap == null)
            {
                m_DummyShadowCubemap = new Cubemap(1, TextureFormat.RGBA32, false)
                {
                    name = "GS_DummyShadowCubemap",
                    hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Point
                };
                for (int face = 0; face < 6; ++face)
                    m_DummyShadowCubemap.SetPixel((CubemapFace)face, 0, 0, Color.white);
                m_DummyShadowCubemap.Apply(false, true);
            }
            return m_DummyShadowCubemap;
        }

        void DestroyDummyShadowCubemap()
        {
            if (m_DummyShadowArray)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(m_DummyShadowArray);
                else UnityEngine.Object.DestroyImmediate(m_DummyShadowArray);
                m_DummyShadowArray = null;
            }
            if (m_DummyShadowCubemap == null)
                return;
            if (Application.isPlaying)
                UnityEngine.Object.Destroy(m_DummyShadowCubemap);
            else
                UnityEngine.Object.DestroyImmediate(m_DummyShadowCubemap);
            m_DummyShadowCubemap = null;
        }

        internal void GatherAllValidSplatRenderers(List<GaussianSplatRenderer> dst)
        {
            dst.Clear();
            foreach (var gs in m_Splats.Keys)
                if (gs && gs.isActiveAndEnabled && gs.HasValidRenderSetup)
                    dst.Add(gs);
            dst.Sort((a, b) => a.GetInstanceID().CompareTo(b.GetInstanceID()));
        }

        void CleanupAfterAllSplatsDeleted()
        {
            if (m_CameraCommandBuffersDone != null)
            {
                if (m_CommandBuffer != null)
                {
                    foreach (var cam in m_CameraCommandBuffersDone)
                    {
                        if (cam)
                            cam.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha, m_CommandBuffer);
                    }
                }
                m_CameraCommandBuffersDone.Clear();
            }

            DestroyDummyShadowCubemap();
            m_ActiveShadowCubemap = null;
            m_ActiveSplats.Clear();
            DisposeSplatBuffers();
            m_Sorter = null;
            m_QuadIndexBuffer?.Dispose();
            m_QuadIndexBuffer = null;
            m_CommandBuffer?.Dispose();
            m_CommandBuffer = null;
            m_GlobalUniforms?.Dispose();
            m_GlobalUniforms = null;
            UnityEngine.Object.DestroyImmediate(m_MatSplats);
            UnityEngine.Object.DestroyImmediate(m_MatComposite);
            UnityEngine.Object.DestroyImmediate(m_MatDebugPoints);
            Camera.onPreCull -= OnPreCullCamera;
            Camera.onPostRender -= RestoreCameraTarget;
            foreach (var cam in m_CamerasForcedIntoTexture)
                if (cam) cam.forceIntoRenderTexture = false;
            m_CamerasForcedIntoTexture.Clear();
            m_TemporalAccumulator?.Dispose();
            m_TemporalAccumulator = null;
#if UNITY_EDITOR
            UnityEditor.ObjectChangeEvents.changesPublished -= OnSceneChanged;
            UnityEditor.SceneView.beforeSceneGui -= OnBeforeSceneGUI;
            m_RenderedSceneViews.Clear();
#endif
        }

        public void InvalidateTemporalHistory() => ++m_SceneVersion;

        void DisposeSplatBuffers()
        {
            m_GpuView?.Dispose(); m_GpuView = null;
            m_GpuSortDistances?.Dispose(); m_GpuSortDistances = null;
            m_GpuSortKeys?.Dispose(); m_GpuSortKeys = null;
            m_SorterArgs.resources.Dispose();
            m_SorterArgs = default;
        }

        void EnsureSplatBuffers()
        {
            bool sorting = GaussianSplatRenderingOptions.instance.needSorting;
            // note: view compute kernel still needs valid bindings,
            // even when it does not write sort keys
            int sortCount = sorting ? m_SplatCount : 1;
            if (m_GpuView != null && m_GpuView.count == m_SplatCount &&
                m_GpuSortKeys.count == sortCount && (m_SorterArgs.resources.altBuffer != null) == sorting)
                return;
            DisposeSplatBuffers();
            try
            {
                m_GpuView = new GraphicsBuffer(GraphicsBuffer.Target.Structured, m_SplatCount, kGpuViewDataSize) {name = "GaussianSplatViewData"};
                m_GpuSortDistances = new GraphicsBuffer(GraphicsBuffer.Target.Structured, sortCount, 4) {name = "GaussianSplatSortDistances"};
                m_GpuSortKeys = new GraphicsBuffer(GraphicsBuffer.Target.Structured, sortCount, 4) {name = "GaussianSplatSortIndices"};
                if (!sorting)
                    return;
                m_Sorter ??= new GpuSorting(GaussianSplatRenderingOptions.instance.csUtilities);
                m_SorterArgs = new GpuSorting.Args
                {
                    count = (uint)m_SplatCount,
                    inputKeys = m_GpuSortDistances,
                    inputValues = m_GpuSortKeys,
                    resources = GpuSorting.SupportResources.Load((uint)m_SplatCount)
                };
            }
            catch
            {
                DisposeSplatBuffers();
                throw;
            }
        }

#if UNITY_EDITOR
        // Invalidate temporal history upon scene edits. Ignore camera changes,
        // since e.g. reprojected temporal filtering can handle camera movement; for
        // non-reprojected case this will be handled elsewhere.
        void OnSceneChanged(ref UnityEditor.ObjectChangeEventStream stream)
        {
            for (int i = 0; i < stream.length; ++i)
            {
                if (stream.GetEventType(i) == UnityEditor.ObjectChangeKind.ChangeGameObjectOrComponentProperties)
                {
                    stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var change);
#if UNITY_6000_6_OR_NEWER
                    var obj = UnityEditor.EditorUtility.EntityIdToObject(change.entityId);
#elif UNITY_6000_3_OR_NEWER
                    var obj = UnityEditor.EditorUtility.EntityIdToObject(change.instanceId);
#else
                    var obj = UnityEditor.EditorUtility.InstanceIDToObject(change.instanceId);
#endif
                    if (obj is Camera || obj is Transform tr && tr.GetComponent<Camera>() != null)
                        continue;
                }
                InvalidateTemporalHistory();
                break;
            }
        }
        void OnBeforeSceneGUI(UnityEditor.SceneView view) => m_RenderedSceneViews.Remove(view.camera);
#endif

        internal int GetTemporalSceneHash()
        {
            var hash = new HashCode();
            hash.Add(m_SceneVersion);
            var options = GaussianSplatRenderingOptions.instance;
            hash.Add(options.m_SHOnly);
            foreach (var (gs, _) in m_ActiveSplats)
            {
                hash.Add(gs);
                hash.Add(gs.transform.localToWorldMatrix);
                hash.Add(gs.m_SplatScale);
                hash.Add(gs.m_OpacityScale);
                hash.Add(gs.m_SHOrder);
            }
            return hash.ToHashCode();
        }

        // ReSharper disable once MemberCanBePrivate.Global - used by HDRP/URP features that are not always compiled
        public bool GatherSplatsForCamera(Camera cam)
        {
            if (cam.cameraType == CameraType.Preview)
                return false;
            // gather all active & valid splat objects
            m_ActiveSplats.Clear();
            foreach (var kvp in m_Splats)
            {
                var gs = kvp.Key;
                if (gs == null || !gs.isActiveAndEnabled || !gs.HasValidRenderSetup)
                    continue;
                m_ActiveSplats.Add((kvp.Key, kvp.Value));
            }
            if (m_ActiveSplats.Count == 0)
                return false;

            // points read source buffers directly; no need for shared view/sort buffers
            if (GaussianSplatRenderingOptions.instance.m_RenderMode == RenderMode.DebugPoints)
                return true;

            long count = 0;
            string error = null;
            foreach (var (gs, _) in m_ActiveSplats)
            {
                count += gs.splatCount;
                
                // view preparation dispatch is 1D, with 1024 group size
                int splatLimit = 65535 * 1024;
                if (gs.splatCount > splatLimit)
                    error = $"Can't render '{gs.name}': view preparation supports at most {splatLimit:N0} splats per object";
            }

            // check view data buffer against maximum supported by system
            long bytes = count * kGpuViewDataSize;
            long limit = SystemInfo.maxGraphicsBufferSize;
            if (count > int.MaxValue || bytes > limit)
                error = $"Cannot render all {count:N0} splats: shared view buffer needs {bytes:N0} bytes (max graphics buffer size {limit:N0})";
            
            // radix sort dispatches one group per 3840 keys
            var options = GaussianSplatRenderingOptions.instance;
            int sortLimit = 65535 * 3840;
            if (options.m_RenderMode == RenderMode.Splats && options.needSorting && count > sortLimit)
                error = $"Cannot sort all {count:N0} splats: we support at most {sortLimit:N0} splats";
            if (error != null)
            {
                if (m_BufferError != error) Debug.LogError(error);
                m_BufferError = error;
                return false;
            }
            m_BufferError = null;
            m_SplatCount = (int)count;
            EnsureSplatBuffers();

            return true;
        }

        // ReSharper disable once MemberCanBePrivate.Global - used by HDRP/URP features that are not always compiled
        public void SortAllSplats(Camera cam, CommandBuffer cmb)
        {
            if (cam.cameraType == CameraType.Preview)
                return;
            if (!GaussianSplatRenderingOptions.instance.needSorting)
                return;
            cmb.BeginSample(GaussianSplatRenderer.s_ProfSort);
            m_SorterArgs.count = (uint)m_SplatCount;
            m_Sorter.Dispatch(cmb, m_SorterArgs);
            cmb.EndSample(GaussianSplatRenderer.s_ProfSort);
        }

        // ReSharper disable once MemberCanBePrivate.Global - used by HDRP/URP features that are not always compiled
        public void CacheViewDataForAllSplats(Camera cam, CommandBuffer cmb, Matrix4x4 projection, Matrix4x4 view, int width, int height)
        {
            var options = GaussianSplatRenderingOptions.instance;
            if (options.m_RenderMode == RenderMode.DebugPoints)
                return;
            int offset = 0;
            foreach (var (gs, _) in m_ActiveSplats)
            {
                cmb.BeginSample(s_ProfCalcView);
                gs.CalcViewData(cmb, cam, m_GpuView, m_GpuSortDistances, m_GpuSortKeys, offset, options.needSorting, projection, view, width, height);
                cmb.EndSample(s_ProfCalcView);
                offset += gs.splatCount;
            }
        }

        // ReSharper disable once MemberCanBePrivate.Global - used by HDRP/URP features that are not always compiled
        public void RenderAllSplats(Camera cam, CommandBuffer cmb, Matrix4x4 projection, Matrix4x4 view, int width, int height)
        {
            EnsureMaterials();
            GaussianSplatRenderingOptions settings = GaussianSplatRenderingOptions.instance;
            if (m_MatSplats == null)
                return;

            EnsureQuadIndexBuffer();
            if (settings.m_RenderMode == RenderMode.DebugPoints)
            {
                RenderDebugPoints(cmb, settings, projection * view, width, height);
                return;
            }

            bool stochastic = settings.m_Transparency == TransparencyMode.Stochastic;
            bool reprojected = stochastic && settings.m_RenderMode == RenderMode.Splats &&
                               settings.m_TemporalFilter == StochasticTemporalFilter.Reprojected;
            if (reprojected) m_MatSplats.EnableKeyword("SPLAT_REPROJECTED");
            else m_MatSplats.DisableKeyword("SPLAT_REPROJECTED");

            m_GlobalUniforms ??= new GraphicsBuffer(GraphicsBuffer.Target.Constant, 1, UnsafeUtility.SizeOf<SplatGlobalUniforms>());
            NativeArray<SplatGlobalUniforms> sgu = new(1, Allocator.Temp);
            sgu[0] = new SplatGlobalUniforms
            {
                transparencyMode = (uint)settings.m_Transparency,
                frameOffset = m_FrameOffset
            };
            using (sgu)
                cmb.SetBufferData(m_GlobalUniforms, sgu);
            m_FrameOffset++;

            m_MatSplats.SetInt(GaussianSplatRenderer.Props.SrcBlend, (int)(stochastic ? BlendMode.One : BlendMode.OneMinusDstAlpha));
            m_MatSplats.SetInt(GaussianSplatRenderer.Props.DstBlend, (int)(stochastic ? BlendMode.Zero : BlendMode.One));
            m_MatSplats.SetInt(GaussianSplatRenderer.Props.ZWrite, stochastic ? 1 : 0);

            var mpb = m_DrawProperties;
            mpb.Clear();
            mpb.SetVector(GaussianSplatRenderer.Props.SplatScreenSize, new Vector4(width, height, 0, 0));
            mpb.SetBuffer(GaussianSplatRenderer.Props.SplatViewData, m_GpuView);
            mpb.SetBuffer(GaussianSplatRenderer.Props.OrderBuffer, m_GpuSortKeys);
            mpb.SetConstantBuffer(GaussianSplatRenderer.Props.SplatGlobalUniforms, m_GlobalUniforms, 0, m_GlobalUniforms.stride);
            cmb.BeginSample(s_ProfDraw);
            cmb.DrawProcedural(m_QuadIndexBuffer, Matrix4x4.identity, m_MatSplats, 0, MeshTopology.Triangles, 6, m_SplatCount, mpb);
            cmb.EndSample(s_ProfDraw);
        }

        void RenderDebugPoints(CommandBuffer cmb, GaussianSplatRenderingOptions settings, Matrix4x4 viewProjection, int width, int height)
        {
            foreach (var (gs, mpb) in m_ActiveSplats)
            {
                mpb.Clear();
                gs.SetDataOnMaterial(mpb);
                mpb.SetMatrix(GaussianSplatRenderer.Props.SplatMatrixVP, viewProjection);
                mpb.SetVector(GaussianSplatRenderer.Props.SplatScreenSize, new Vector4(width, height, 0, 0));
                mpb.SetFloat(GaussianSplatRenderer.Props.SplatSize, settings.m_PointDisplaySize);
                cmb.BeginSample(s_ProfDraw);
                cmb.DrawProcedural(m_QuadIndexBuffer, gs.transform.localToWorldMatrix, m_MatDebugPoints, 0,
                    MeshTopology.Triangles, 6, gs.splatCount, mpb);
                cmb.EndSample(s_ProfDraw);
            }
        }

        public Material SortAndRenderSplats(Camera cam, CommandBuffer cmb, Matrix4x4? projection = null, int width = 0, int height = 0, Matrix4x4? view = null)
        {
            Matrix4x4 gpuProjection = projection ?? GL.GetGPUProjectionMatrix(cam.projectionMatrix, true);
            Matrix4x4 viewMatrix = view ?? cam.worldToCameraMatrix;
            width = width > 0 ? width : (XRSettings.eyeTextureWidth != 0 ? XRSettings.eyeTextureWidth : cam.pixelWidth);
            height = height > 0 ? height : (XRSettings.eyeTextureHeight != 0 ? XRSettings.eyeTextureHeight : cam.pixelHeight);
            CacheViewDataForAllSplats(cam, cmb, gpuProjection, viewMatrix, width, height);
            SortAllSplats(cam, cmb);
            RenderAllSplats(cam, cmb, gpuProjection, viewMatrix, width, height);
            return m_MatComposite;
        }

        internal GraphicsBuffer GetOrCreateQuadIndexBuffer()
        {
            EnsureQuadIndexBuffer();
            return m_QuadIndexBuffer;
        }

        void EnsureQuadIndexBuffer()
        {
            if (m_QuadIndexBuffer != null)
                return;
            m_QuadIndexBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Index, 6, 2);
            m_QuadIndexBuffer.SetData(new ushort[] {0, 1, 2, 1, 3, 2});
        }

        void EnsureMaterials()
        {
            GaussianSplatRenderingOptions settings = GaussianSplatRenderingOptions.instance;
            if (m_MatSplats == null && settings.resourcesFound)
            {
                m_MatSplats = new Material(settings.shaderSplats) {name = "GaussianSplats"};
                m_MatComposite = new Material(settings.shaderComposite) {name = "GaussianClearDstAlpha"};
                m_MatDebugPoints = new Material(settings.shaderDebugPoints) {name = "GaussianDebugPoints"};
            }
        }

        // ReSharper disable once MemberCanBePrivate.Global - used by HDRP/URP features that are not always compiled
        // ReSharper disable once UnusedMethodReturnValue.Global - used by HDRP/URP features that are not always compiled
        public CommandBuffer InitialClearCmdBuffer(Camera cam)
        {
            m_CommandBuffer ??= new CommandBuffer {name = "RenderGaussianSplats"};
            if (GraphicsSettings.currentRenderPipeline == null && cam != null && !m_CameraCommandBuffersDone.Contains(cam))
            {
                cam.AddCommandBuffer(CameraEvent.BeforeForwardAlpha, m_CommandBuffer);
                m_CameraCommandBuffersDone.Add(cam);
            }

            // get render target for all splats
            m_CommandBuffer.Clear();
            return m_CommandBuffer;
        }

        void OnPreCullCamera(Camera cam)
        {
#if UNITY_EDITOR
            // camera callbacks are also invoked for outline passes etc.; only advance
            // temporal history once per actual repaint
            if (cam.cameraType == CameraType.SceneView &&
                GaussianSplatRenderingOptions.instance.temporalFilter != StochasticTemporalFilter.None &&
                !m_RenderedSceneViews.Add(cam))
                return;
#endif
            if (!GatherSplatsForCamera(cam))
            {
                m_CommandBuffer?.Clear();
                m_TemporalAccumulator?.Reset(cam);
                return;
            }

            var cmd = InitialClearCmdBuffer(cam);
            if (!m_MatComposite)
                EnsureMaterials();
            if (!m_MatComposite)
                return;
            var options = GaussianSplatRenderingOptions.instance;
            var filter = options.temporalFilter;
            bool temporal = filter != StochasticTemporalFilter.None;
            bool reprojected = filter == StochasticTemporalFilter.Reprojected;
            var shadow = options.m_RenderMode == RenderMode.Splats ? GetActiveShadowRenderer() : null;
            var view = cam.worldToCameraMatrix;
            var projection = cam.projectionMatrix;
            var gpuProjection = GL.GetGPUProjectionMatrix(projection, true);
            bool deferred = shadow && shadow.HasValidDeferredShadowSetup &&
                shadow.EnsureAndBakeShadowMap(cmd, true, view.determinant > 0f, afterBake: () =>
                {
                    if (shadow.enableMeshShadowCasting)
                        cmd.SetViewProjectionMatrices(view, projection);
                });
            if (deferred)
            {
                shadow.BindShadowMaps(cmd);
                shadow.SetGlobalShadowParameters(cmd);
            }
            else
                SetShadowDisabledGlobals(cmd);

            bool msaa = cam.targetTexture ? cam.targetTexture.antiAliasing > 1 :
                cam.allowMSAA && cam.actualRenderingPath != RenderingPath.DeferredShading && QualitySettings.antiAliasing > 1;
            bool meshReceive = deferred && shadow.enableMeshShadowReceiving;
            bool stochastic = options.m_RenderMode == RenderMode.Splats && options.m_Transparency == TransparencyMode.Stochastic;
            bool privateDepth = stochastic && (msaa || meshReceive);
            bool softDepth = msaa || privateDepth;
            // Shadow reconstruction, temporal reprojection, and soft depth testing against _CameraDepthTexture must agree on the render texture projection.
            if ((deferred || softDepth) && !cam.targetTexture && !cam.forceIntoRenderTexture)
            {
                if (m_CamerasForcedIntoTexture.Count == 0)
                    Camera.onPostRender += RestoreCameraTarget;
                cam.forceIntoRenderTexture = true;
                m_CamerasForcedIntoTexture.Add(cam);
            }
            // BiRP publishes a single-sample opaque depth texture for shader reads, including for MSAA cameras.
            RenderTargetIdentifier sceneDepth = BuiltinRenderTextureType.Depth;
            if (softDepth || meshReceive)
                cam.depthTextureMode |= DepthTextureMode.Depth;

            var size = new Vector2Int(cam.pixelWidth, cam.pixelHeight);
            var cameraColor = new RenderTargetIdentifier(BuiltinRenderTextureType.CameraTarget);
            RenderTargetIdentifier depth = BuiltinRenderTextureType.CurrentActive;
            if (privateDepth)
            {
                var desc = new RenderTextureDescriptor(size.x, size.y, GraphicsFormat.None, GraphicsFormat.D32_SFloat);
                cmd.GetTemporaryRT(s_PrivateDepthRT, desc, FilterMode.Point);
                depth = s_PrivateDepthRT;
            }
            else if (msaa)
                depth = BuiltinRenderTextureType.None;
            else if (deferred)
                cmd.SetRenderTarget(cameraColor); // Restore the active camera depth after baking shadow faces.

            cmd.SetGlobalVector(SplatProps.CameraTargetTextureTexelSize, Vector4.zero);
            cmd.SetGlobalVector(GaussianSplatShadowRenderer.CompositeViewportId, Vector4.zero);
            cmd.SetGlobalInteger(SplatProps.SplatAlreadyLit, 0);
            cmd.SetGlobalInteger(SplatProps.UseGBufferDepth, deferred ? 1 : 0);
            // BiRP uses this binding to detect direct-to-backbuffer rendering.
            cmd.SetGlobalTexture(SplatProps.CameraTargetTexture, cameraColor);

            int width = deferred || softDepth ? size.x : -1;
            int height = deferred || softDepth ? size.y : -1;
            cmd.GetTemporaryRT(SplatProps.GaussianSplatRT, width, height, 0, FilterMode.Point, GraphicsFormat.R16G16B16A16_SFloat);
            int splatDepthRT = deferred ? SplatProps.GaussianDepthRT : SplatProps.GaussianSplatDepthRT;
            if (deferred || reprojected)
            {
                cmd.GetTemporaryRT(splatDepthRT, width, height, 0, FilterMode.Point,
                    deferred ? GraphicsFormat.R32G32B32A32_SFloat : GraphicsFormat.R32_SFloat);
                m_SplatTargets[1] = new RenderTargetIdentifier(splatDepthRT);
                cmd.SetRenderTarget(m_SplatTargets, depth);
            }
            else
                cmd.SetRenderTarget(SplatProps.GaussianSplatRT, depth);
            cmd.ClearRenderTarget(privateDepth, true, Color.clear);
            if (softDepth)
            {
                cmd.SetGlobalTexture(SplatProps.CameraDepthTexture, sceneDepth);
                cmd.SetGlobalVector(SplatProps.CameraZBufferParams,
                    GaussianSplatShadowRenderer.ComputeZBufferParams(cam.nearClipPlane, cam.farClipPlane));
                cmd.SetGlobalVector(SplatProps.SoftDepthOrthoParams, GaussianSplatShadowRenderer.ComputeSoftDepthOrthoParams(cam));
            }
            SetWriteDepthGBuffer(cmd, deferred);
            SetSoftDepthTest(cmd, softDepth);
            var matComposite = SortAndRenderSplats(cam, cmd, gpuProjection, width, height, view);
            if (deferred)
                SetWriteDepthGBuffer(cmd, false);
            if (softDepth)
                SetSoftDepthTest(cmd, false);

            var maskSize = deferred && shadow.halfResShadow ? Vector2Int.Max(Vector2Int.one, size / 2) : size;
            bool halfRes = maskSize != size;
            bool denoise = deferred && shadow.enableDenoiser && shadow.debugViewMode != GaussianSplatShadowRenderer.ShadowDebugViewMode.RawShadow;
            bool maskOk = false;
            if (deferred)
            {
                cmd.GetTemporaryRT(s_ShadowMaskRT, maskSize.x, maskSize.y, 0, FilterMode.Point, GraphicsFormat.R16_SFloat);
                if (denoise)
                    cmd.GetTemporaryRT(s_ShadowMaskTempRT, maskSize.x, maskSize.y, 0, FilterMode.Point, GraphicsFormat.R16_SFloat);
                if (halfRes)
                    cmd.GetTemporaryRT(s_FullResShadowMaskRT, size.x, size.y, 0, FilterMode.Point, GraphicsFormat.R16_SFloat);
                maskOk = shadow.DispatchDeferredShadowMask(cmd, cam, view, gpuProjection, splatDepthRT, s_ShadowMaskRT,
                    denoise ? s_ShadowMaskTempRT : s_ShadowMaskRT, halfRes ? s_FullResShadowMaskRT : s_ShadowMaskRT,
                    Vector2.one, size, Vector2.one, maskSize);
            }

            if (!temporal)
            {
                m_TemporalAccumulator?.Dispose();
                m_TemporalAccumulator = null;
            }

            bool debug = maskOk && shadow.DispatchDeferredDebugView(cmd, cameraColor, size);
            bool alreadyLit = maskOk && temporal && !debug;
            if (matComposite && !debug)
            {
                cmd.BeginSample(s_ProfCompose);
                RenderTargetIdentifier splatForComposite = SplatProps.GaussianSplatRT;
                if (temporal)
                {
                    int temporalHash = GetTemporalSceneHash();
                    if (alreadyLit)
                    {
                        cmd.GetTemporaryRT(s_LitSplatRT, size.x, size.y, 0, FilterMode.Point, GraphicsFormat.R16G16B16A16_SFloat);
                        cmd.SetRenderTarget(s_LitSplatRT);
                        cmd.DrawProcedural(Matrix4x4.identity, matComposite, 2, MeshTopology.Triangles, 3);
                        cmd.SetGlobalTexture(SplatProps.GaussianSplatRT, s_LitSplatRT);
                        temporalHash = HashCode.Combine(temporalHash, 1, shadow.GetTemporalShadowHash());
                    }
                    cmd.SetGlobalInteger(SplatProps.UseGBufferDepth, deferred ? 1 : 0);
                    m_TemporalAccumulator ??= new GaussianSplatTemporalAccumulator();
                    splatForComposite = m_TemporalAccumulator.Accumulate(cmd, cam, matComposite, temporalHash, filter,
                        size.x, size.y, gpuProjection * view, view: view);
                    cmd.SetGlobalTexture(SplatProps.GaussianSplatRT, splatForComposite);
                }
                if (maskOk && meshReceive)
                    shadow.DispatchMeshReceiveShadow(cmd, splatForComposite, sceneDepth, cameraColor, size);
                cmd.SetRenderTarget(cameraColor);
                cmd.SetGlobalInteger(SplatProps.SplatAlreadyLit, alreadyLit ? 1 : 0);
                cmd.DrawProcedural(Matrix4x4.identity, matComposite, 0, MeshTopology.Triangles, 3);
                if (alreadyLit)
                {
                    cmd.SetGlobalInteger(SplatProps.SplatAlreadyLit, 0);
                    cmd.ReleaseTemporaryRT(s_LitSplatRT);
                }
                cmd.EndSample(s_ProfCompose);
            }

            if (deferred)
                cmd.ReleaseTemporaryRT(s_ShadowMaskRT);
            if (denoise)
                cmd.ReleaseTemporaryRT(s_ShadowMaskTempRT);
            if (halfRes)
                cmd.ReleaseTemporaryRT(s_FullResShadowMaskRT);
            if (privateDepth)
                cmd.ReleaseTemporaryRT(s_PrivateDepthRT);
            if (deferred || reprojected)
                cmd.ReleaseTemporaryRT(splatDepthRT);
            cmd.ReleaseTemporaryRT(SplatProps.GaussianSplatRT);
        }

        void RestoreCameraTarget(Camera cam)
        {
            if (m_CamerasForcedIntoTexture.Remove(cam) && cam)
                cam.forceIntoRenderTexture = false;
            m_CamerasForcedIntoTexture.RemoveWhere(c => !c);
            if (m_CamerasForcedIntoTexture.Count == 0)
                Camera.onPostRender -= RestoreCameraTarget;
        }
    }

    [ExecuteInEditMode]
    public class GaussianSplatRenderer : MonoBehaviour
    {
        [Tooltip("Path relative to StreamingAssets or current directory, an absolute path, or a URL") ]
        public string m_SourcePath;

        // Call after any runtime changes that affect splat visibility / history
        public void InvalidateTemporalHistory() => GaussianSplatRenderSystem.instance.InvalidateTemporalHistory();

        [Range(0.1f, 2.0f)] [Tooltip("Additional scaling factor for the splats")]
        public float m_SplatScale = 1.0f;
        [Range(0.05f, 20.0f)]
        [Tooltip("Additional scaling factor for opacity")]
        public float m_OpacityScale = 1.0f;
        [Range(0, 3)] [Tooltip("Spherical Harmonics order to use")]
        public int m_SHOrder = 3;
        int m_SplatCount;
        GraphicsBuffer m_GpuPosData;
        GraphicsBuffer m_GpuOtherData;
        GraphicsBuffer m_GpuSHData;
        GraphicsBuffer m_GpuColorData;
        string m_PrevSourcePath;
        GaussianSplatLoadOperation m_LoadOperation;
        int m_SHCoefficients;
        bool m_Registered;

        public bool isLoading { get; private set; }
        public string loadError { get; private set; }
        public Bounds localBounds { get; private set; }
        public int sourceSHDegree { get; private set; }
        public GaussianSplatCameras.CameraInfo[] cameras { get; private set; } = Array.Empty<GaussianSplatCameras.CameraInfo>();

        internal static readonly ProfilerMarker s_ProfSort = new(ProfilerCategory.Render, "GaussianSplat.Sort", MarkerFlags.SampleGPU);

        internal static class Props
        {
            public static readonly int ShadowBackendMode = Shader.PropertyToID("_ShadowBackendMode");
            public static readonly int QtsmCrossingsArray = Shader.PropertyToID("_QtsmCrossingsArray");
            public static readonly int QtsmMetaArray = Shader.PropertyToID("_QtsmMetaArray");
            public static readonly int QtsmMeshDepthArray = Shader.PropertyToID("_QtsmMeshDepthArray");
            public static readonly int QtsmHasMeshDepth = Shader.PropertyToID("_QtsmHasMeshDepth");
            public static readonly int QtsmParams = Shader.PropertyToID("_QtsmParams");
            public static readonly int ShadowCubemap = Shader.PropertyToID("_ShadowCubemap");
            public static readonly int SplatOnlyShadowCubemap = Shader.PropertyToID("_SplatOnlyShadowCubemap");
            public static readonly int ShadowEnabled = Shader.PropertyToID("_ShadowEnabled");
            public static readonly int GaussianDepthRT = Shader.PropertyToID("_GaussianDepthRT");
            public static readonly int UseGBufferDepth = Shader.PropertyToID("_GSUseGBufferDepth");
            public static readonly int CameraDepthTexture = Shader.PropertyToID("_GSCameraDepthTexture");
            public static readonly int SplatAlreadyLit = Shader.PropertyToID("_GSSplatAlreadyLit");
            public static readonly int MsaaDepthTexture = Shader.PropertyToID("_GSMsaaDepthTexture");
            public static readonly int MsaaDepthArrayTexture = Shader.PropertyToID("_GSMsaaDepthArrayTexture");
            public static readonly int DepthArrayTexture = Shader.PropertyToID("_GSDepthArrayTexture");
            public static readonly int DepthArraySlice = Shader.PropertyToID("_GSDepthArraySlice");
            public static readonly int CameraZBufferParams = Shader.PropertyToID("_GSCameraZBufferParams");
            public static readonly int SoftDepthOrthoParams = Shader.PropertyToID("_GSSoftDepthOrthoParams");
            public static readonly int SrcBlend = Shader.PropertyToID("_SrcBlend");
            public static readonly int DstBlend = Shader.PropertyToID("_DstBlend");
            public static readonly int ZWrite = Shader.PropertyToID("_ZWrite");
            public static readonly int SplatGlobalUniforms = Shader.PropertyToID("SplatGlobalUniforms");
            public static readonly int SplatPos = Shader.PropertyToID("_SplatPos");
            public static readonly int SplatOther = Shader.PropertyToID("_SplatOther");
            public static readonly int SplatSH = Shader.PropertyToID("_SplatSH");
            public static readonly int SplatColor = Shader.PropertyToID("_SplatColor");
            public static readonly int SHCoefficients = Shader.PropertyToID("_SHCoefficients");
            public static readonly int SplatViewData = Shader.PropertyToID("_SplatViewData");
            public static readonly int SplatOffset = Shader.PropertyToID("_SplatOffset");
            public static readonly int WriteSortKeys = Shader.PropertyToID("_WriteSortKeys");
            public static readonly int OrderBuffer = Shader.PropertyToID("_OrderBuffer");
            public static readonly int SplatScale = Shader.PropertyToID("_SplatScale");
            public static readonly int SplatOpacityScale = Shader.PropertyToID("_SplatOpacityScale");
            public static readonly int SplatSize = Shader.PropertyToID("_SplatSize");
            public static readonly int SplatCount = Shader.PropertyToID("_SplatCount");
            public static readonly int SHOrder = Shader.PropertyToID("_SHOrder");
            public static readonly int SHOnly = Shader.PropertyToID("_SHOnly");
            public static readonly int GaussianSplatRT = Shader.PropertyToID("_GaussianSplatRT");
            public static readonly int GaussianSplatDepthRT = Shader.PropertyToID("_GaussianSplatDepthRT");
            public static readonly int SplatSortKeys = Shader.PropertyToID("_SplatSortKeys");
            public static readonly int SplatSortDistances = Shader.PropertyToID("_SplatSortDistances");
            public static readonly int SplatScreenSize = Shader.PropertyToID("_SplatScreenSize");
            public static readonly int SplatMatrixVP = Shader.PropertyToID("_SplatMatrixVP");
            public static readonly int CameraTargetTextureTexelSize = Shader.PropertyToID("_CameraTargetTexture_TexelSize");
            public static readonly int MatrixP = Shader.PropertyToID("_MatrixP");
            public static readonly int MatrixVP = Shader.PropertyToID("_MatrixVP");
            public static readonly int MatrixMV = Shader.PropertyToID("_MatrixMV");
            public static readonly int MatrixObjectToWorld = Shader.PropertyToID("_MatrixObjectToWorld");
            public static readonly int MatrixWorldToObject = Shader.PropertyToID("_MatrixWorldToObject");
            public static readonly int VecScreenParams = Shader.PropertyToID("_VecScreenParams");
            public static readonly int VecWorldSpaceCameraPos = Shader.PropertyToID("_VecWorldSpaceCameraPos");
            public static readonly int CameraTargetTexture = Shader.PropertyToID("_CameraTargetTexture");
        }

        public int splatCount => m_SplatCount;

        const int kKernelCalcViewData = 0;

        public bool HasValidRenderResources => resourcesAreSetUp;
        public bool HasValidRenderSetup => m_SplatCount > 0 && m_GpuPosData != null && m_GpuColorData != null;

        static GraphicsBuffer Upload(NativeArray<uint> data, string name)
        {
            var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Raw, data.Length, 4) { name = name };
            try { buffer.SetData(data); return buffer; }
            catch { buffer.Dispose(); throw; }
        }

        void CreateResources(GaussianSplatData data)
        {
            m_SplatCount = data.count;
            sourceSHDegree = data.shDegree;
            m_SHCoefficients = data.shCoefficients;
            localBounds = data.bounds;
            m_GpuPosData = Upload(data.positions, "GaussianPosData");
            m_GpuOtherData = Upload(data.geometry, "GaussianOtherData");
            m_GpuColorData = Upload(data.colors, "GaussianColorData");
            m_GpuSHData = Upload(data.sh, "GaussianSHData");
            EnsureRegistered();
            GaussianSplatRenderSystem.instance.InvalidateTemporalHistory();
        }

        bool resourcesAreSetUp => GaussianSplatRenderingOptions.instance.resourcesFound;

        public void EnsureRegistered()
        {
            if (!m_Registered && resourcesAreSetUp)
            {
                GaussianSplatRenderSystem.instance.RegisterSplat(this);
                m_Registered = true;
            }
        }

        public void OnEnable()
        {
            Reload();
        }

        public void Reload()
        {
            FinishLoading();
            m_PrevSourcePath = m_SourcePath;
            DisposeResources();
            loadError = null;
            cameras = Array.Empty<GaussianSplatCameras.CameraInfo>();
            if (!isActiveAndEnabled || string.IsNullOrWhiteSpace(m_SourcePath)) return;
            try
            {
                if (!resourcesAreSetUp) throw new InvalidOperationException("Shader resources are missing or compute shaders are unsupported");
                EnsureRegistered();
                m_LoadOperation = new GaussianSplatLoadOperation(Application.streamingAssetsPath, m_SourcePath);
                isLoading = true;
#if UNITY_EDITOR
                UnityEditor.EditorApplication.update += EditorUpdateLoading;
#endif
            }
            catch (Exception e) { LoadFailed(e); }
        }

        void LoadFailed(Exception e)
        {
            DisposeResources();
            loadError = e.Message;
            Debug.LogError($"Cannot load splats '{m_SourcePath}': {e.Message}", this);
            FinishLoading();
        }

        void FinishLoading()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.update -= EditorUpdateLoading;
#endif
            m_LoadOperation?.Dispose();
            m_LoadOperation = null;
            isLoading = false;
#if UNITY_EDITOR
            UnityEditor.EditorApplication.QueuePlayerLoopUpdate();
            UnityEditor.SceneView.RepaintAll();
#endif
        }

        internal GraphicsBuffer GpuPosData => m_GpuPosData;
        internal GraphicsBuffer GpuOtherData => m_GpuOtherData;

        internal void SetShadowGeometryOnCS(CommandBuffer cmd, ComputeShader cs, int kernel)
        {
            cmd.SetComputeBufferParam(cs, kernel, Props.SplatPos, m_GpuPosData);
            cmd.SetComputeBufferParam(cs, kernel, Props.SplatOther, m_GpuOtherData);
            cmd.SetComputeIntParam(cs, Props.SplatCount, m_SplatCount);
        }

        void SetDataOnCS(CommandBuffer cmb)
        {
            ComputeShader cs = GaussianSplatRenderingOptions.instance.csUtilities;
            int kernelIndex = kKernelCalcViewData;
            cmb.SetComputeBufferParam(cs, kernelIndex, Props.SplatPos, m_GpuPosData);
            cmb.SetComputeBufferParam(cs, kernelIndex, Props.SplatOther, m_GpuOtherData);
            cmb.SetComputeBufferParam(cs, kernelIndex, Props.SplatSH, m_GpuSHData);
            cmb.SetComputeBufferParam(cs, kernelIndex, Props.SplatColor, m_GpuColorData);

            cmb.SetComputeIntParam(cs, Props.SHCoefficients, m_SHCoefficients);
            cmb.SetComputeIntParam(cs, Props.SplatCount, m_SplatCount);
        }

        internal void SetDataOnMaterial(MaterialPropertyBlock mat)
        {
            mat.SetBuffer(Props.SplatPos, m_GpuPosData);
            mat.SetBuffer(Props.SplatOther, m_GpuOtherData);
            mat.SetBuffer(Props.SplatSH, m_GpuSHData);
            mat.SetBuffer(Props.SplatColor, m_GpuColorData);
            mat.SetInteger(Props.SHCoefficients, m_SHCoefficients);
        }

        static void DisposeBuffer(ref GraphicsBuffer buf)
        {
            buf?.Dispose();
            buf = null;
        }

        void DisposeResources()
        {
            DisposeBuffer(ref m_GpuColorData);

            DisposeBuffer(ref m_GpuPosData);
            DisposeBuffer(ref m_GpuOtherData);
            DisposeBuffer(ref m_GpuSHData);

            m_SplatCount = 0;
        }

        public void OnDisable()
        {
            FinishLoading();
            DisposeResources();
            GaussianSplatRenderSystem.instance.UnregisterSplat(this);
            m_Registered = false;

        }

        internal void CalcViewData(CommandBuffer cmb, Camera cam, GraphicsBuffer view, GraphicsBuffer distances,
            GraphicsBuffer indices, int offset, bool writeSortKeys, Matrix4x4 projection, Matrix4x4 matView, int width, int height)
        {
            if (cam.cameraType == CameraType.Preview)
                return;

            var tr = transform;

            Matrix4x4 matO2W = tr.localToWorldMatrix;
            Matrix4x4 matW2O = tr.worldToLocalMatrix;
            Vector4 screenPar = new Vector4(width, height, 0, 0);
            Vector4 camPos = matView.inverse.GetColumn(3);

            // calculate view dependent data for each splat
            SetDataOnCS(cmb);

            GaussianSplatRenderingOptions options = GaussianSplatRenderingOptions.instance;
            ComputeShader cs = options.csUtilities;
            cmb.SetComputeBufferParam(cs, kKernelCalcViewData, Props.SplatViewData, view);
            cmb.SetComputeBufferParam(cs, kKernelCalcViewData, Props.SplatSortDistances, distances);
            cmb.SetComputeBufferParam(cs, kKernelCalcViewData, Props.SplatSortKeys, indices);
            cmb.SetComputeIntParam(cs, Props.SplatOffset, offset);
            cmb.SetComputeIntParam(cs, Props.WriteSortKeys, writeSortKeys ? 1 : 0);
            cmb.SetComputeMatrixParam(cs, Props.MatrixMV, matView * matO2W);
            cmb.SetComputeMatrixParam(cs, Props.MatrixP, projection);
            cmb.SetComputeMatrixParam(cs, Props.MatrixVP, projection * matView);
            cmb.SetComputeMatrixParam(cs, Props.MatrixObjectToWorld, matO2W);
            cmb.SetComputeMatrixParam(cs, Props.MatrixWorldToObject, matW2O);

            cmb.SetComputeVectorParam(cs, Props.VecScreenParams, screenPar);
            cmb.SetComputeVectorParam(cs, Props.VecWorldSpaceCameraPos, camPos);
            cmb.SetComputeFloatParam(cs, Props.SplatScale, m_SplatScale);
            cmb.SetComputeFloatParam(cs, Props.SplatOpacityScale, m_OpacityScale);
            cmb.SetComputeIntParam(cs, Props.SHOrder, m_SHOrder);
            cmb.SetComputeIntParam(cs, Props.SHOnly, options.m_SHOnly ? 1 : 0);

            cs.GetKernelThreadGroupSizes(kKernelCalcViewData, out uint gsX, out _, out _);
            cmb.DispatchCompute(cs, kKernelCalcViewData, (m_SplatCount + (int)gsX - 1)/(int)gsX, 1, 1);
        }

        public void Update()
        {
            if (m_PrevSourcePath != m_SourcePath) Reload();
#if UNITY_EDITOR
            if (!Application.isPlaying) return;
#endif
            UpdateLoading();
        }

#if UNITY_EDITOR
        void EditorUpdateLoading()
        {
            if (!Application.isPlaying) UpdateLoading();
        }
#endif

        void UpdateLoading()
        {
            if (m_LoadOperation == null) return;
            try
            {
                m_LoadOperation.Update();
                using var data = m_LoadOperation.TakeData();
                if (data != null)
                {
                    CreateResources(data);
#if UNITY_EDITOR
                    UnityEditor.SceneView.RepaintAll();
#endif
                }
                if (m_LoadOperation.isDone)
                {
                    cameras = m_LoadOperation.cameras;
                    if (m_LoadOperation.cameraError != null) Debug.LogWarning(m_LoadOperation.cameraError, this);
                    FinishLoading();
                }
            }
            catch (Exception e) { LoadFailed(e); }
        }

        public void ActivateCamera(int index)
        {
            Camera mainCam = Camera.main;
            if (!mainCam)
                return;
            if (cameras == null || index < 0 || index >= cameras.Length)
                return;

            var selfTr = transform;
            var camTr = mainCam.transform;
            var prevParent = camTr.parent;
            var cam = cameras[index];
            camTr.parent = selfTr;
            camTr.localPosition = cam.position;
            camTr.localRotation = cam.rotation;
            camTr.parent = prevParent;
            camTr.localScale = Vector3.one;
#if UNITY_EDITOR
            UnityEditor.EditorUtility.SetDirty(camTr);
#endif
        }
    }
}
