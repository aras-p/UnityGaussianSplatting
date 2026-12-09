// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Unity.Profiling;
using Unity.Profiling.LowLevel;
using UnityEngine;
using UnityEngine.Experimental.Rendering; // Required for TextureHandle in some Unity versions
using UnityEngine.Rendering;
using UnityEngine.Serialization;

namespace GaussianSplatting.Runtime
{
    [ExecuteAlways]
    public class GaussianSplatShadowRenderer : MonoBehaviour
    {
        public enum ShadowSoftnessQuality { Hard = 0, Medium = 1, High = 2 }

        public enum ShadowBackendMode { StochasticDepth = 0, QuantileTransmittance = 1 }
        public enum ShadowDebugViewMode { None = 0, Depth = 1, Normal = 2, DepthVariance = 3, RawShadow = 4, DenoisedShadow = 5 }

        [Header("광원 설정 (Light Settings)")]
        [Tooltip("그림자에 사용할 Unity 점 광원입니다. 지정하면 아래의 광원 위치보다 우선합니다.")]
        public Light pointLight;
        [FormerlySerializedAs("pointLightPosition")]
        [Tooltip("Unity 점 광원을 지정하지 않았을 때 사용할 광원 위치입니다.")]
        public Transform pointLightTransform;
        [Tooltip("Unity 광원의 색상, 색온도, 강도, 범위를 사용합니다.")]
        public bool syncUnityLightSettings = true;

        [Range(0.0f, 2.0f), Tooltip("그림자가 없는 영역의 밝기 배율입니다.")]
        public float lightBrightness = 1.0f;
        [Range(0.0f, 1.0f), Tooltip("그림자가 진 영역의 밝기")]
        public float shadowBrightness = 0.2f;

        [Tooltip("선형 색 공간에서 조명을 계산합니다.")]
        public bool useLinearLighting = true;
        [Tooltip("광원과의 거리에 따라 밝기를 줄이고 광원 범위에 이르면 빛을 없앱니다.")]
        public bool enableDistanceAttenuation = false;
        [Min(0.1f), Tooltip("Unity 광원 설정과 동기화하지 않을 때 거리 감쇠에 사용할 범위입니다.")]
        public float lightRange = 10.0f;
        [Min(0.01f), Tooltip("광원 가까이에서 밝기가 급격히 커지는 것을 완화하는 거리입니다.")]
        public float attenuationSoftening = 1.0f;

        [Header("소프트 섀도우 (Soft Shadows / PCF)")]
        [Tooltip("그림자 필터의 샘플 수입니다. Hard는 1개, Medium은 9개, High는 17개를 사용합니다.")]
        public ShadowSoftnessQuality shadowSoftnessQuality = ShadowSoftnessQuality.Medium;
        [Range(0.0f, 4.0f), Tooltip("큐브맵 텍셀 단위로 지정하는 그림자 필터 반경입니다.")]
        public float pcfFilterRadius = 1.5f;
        [Range(0.0f, 2.0f), Tooltip("기본 깊이 바이어스에 더할 텍셀의 월드 공간 크기 배율입니다.")]
        public float shadowDistanceBiasScale = 0.5f;

        [Header("그림자 맵 설정 (Shadow Map Settings)")]
        public int shadowCubemapResolution = 1024;
        public float lightNearPlane = 0.5f;
        public float lightFarPlane = 100.0f;
        public float shadowBias = 0.01f;

        [Range(0.0f, 1.0f)]
        [Tooltip("그림자 맵 생성 시 이 알파 값보다 낮은 스플랫은 그리지 않습니다.")]
        public float shadowAlphaCutoff = 0.10f;

        [Tooltip("정적 그림자 베이크 완료 후 일정 프레임이 지나면 임시 GPU 버퍼를 해제해 VRAM을 절약합니다.")]
        public bool releaseTransientBuffersWhenStatic = false;

        [Header("볼류메트릭 캐스터 & 플로터 필터 (Volumetric Caster)")]
        [Tooltip("Quantile Transmittance stores layered splat opacity. Stochastic Depth samples a depth cubemap.")]
        public ShadowBackendMode shadowBackendMode = ShadowBackendMode.QuantileTransmittance;
        [SerializeField, HideInInspector] private int m_ShadowSettingsVersion = 0;
        [Range(0.01f, 0.9f), Tooltip("그림자를 드리우는 최소 불투명도입니다.")]
        public float shadowMinOpacity = 0.10f;
        [Range(0.1f, 1.0f), Tooltip("이 불투명도부터 표면을 불투명하게 처리합니다.")]
        public float shadowSolidOpacity = 0.85f;
        [Range(0.0f, 1.5f), Tooltip("두께에 비례해 그림자 깊이를 뒤로 미는 비율입니다.")]
        public float shadowBackfaceBias = 0.85f;
        [Range(0.0f, 0.5f), Tooltip("그림자 깊이를 뒤로 미는 최대 거리입니다.")]
        public float shadowMaxBackfacePush = 0.14f;
        [Min(0.0f), Tooltip("이보다 큰 저밀도 스플랫을 제외합니다. 0이면 크기 필터를 끕니다.")]
        public float shadowMaxFloaterScale = 0.75f;
        [Range(0.0f, 1.0f), Tooltip("큰 스플랫을 제외할 불투명도 상한입니다.")]
        public float shadowMaxFloaterOpacity = 0.45f;

        [Range(0.0f, 0.9f), Tooltip("카메라 측 깊이 G-Buffer 누적에서 제외할 최소 스플랫 알파입니다. 공중 미세 플로터가 뒤쪽 그림자를 가리는 현상을 방지합니다.")]
        public float receiverDepthAlphaCutoff = 0.0f;
        [Range(0.5f, 4.0f), Tooltip("카메라 측 깊이 G-Buffer 누적 가중치 지수입니다. 값이 클수록 불투명 표면에 깊이가 더 강하게 밀착됩니다.")]
        public float receiverDepthAlphaPower = 1.0f;

        [Header("지연 그림자 & 디노이저 (Deferred Shadow & Denoiser)")]
        [Range(0.0f, 4.0f), Tooltip("표면 기울기에 따른 깊이 보정량입니다.")]
        public float shadowNormalBias = 1.25f;
        [Range(0.0f, 4.0f), Tooltip("깊이 편차에 따른 보정량입니다.")]
        public float shadowVarianceBias = 2.0f;
        [Tooltip("차폐물과의 거리에 따라 그림자 경계를 부드럽게 합니다.")]
        public bool enablePCSS = false;
        [Min(0.001f), Tooltip("부드러운 그림자 계산에 사용할 광원 반경입니다.")]
        public float lightRadius = 0.15f;
        [Tooltip("깊이와 법선을 기준으로 그림자 노이즈를 줄입니다.")]
        public bool enableDenoiser = true;
        [Range(0.002f, 0.2f), Tooltip("필터가 허용하는 깊이 차이입니다.")]
        public float denoiserDepthSigma = 0.025f;
        [Range(1.0f, 64.0f), Tooltip("법선 방향 차이에 대한 필터 민감도입니다.")]
        public float denoiserNormalPower = 6.0f;
        [Tooltip("가로와 세로 해상도를 절반으로 줄여 그림자를 계산합니다.")]
        public bool halfResShadow = false;

        [Header("합성 & 색조 (Composition & Tint)")]
        [Tooltip("그림자가 진 영역의 색조입니다.")]
        public Color shadowTintColor = new Color(0.85f, 0.90f, 1.0f, 1.0f);
        [Range(0.0f, 1.0f), Tooltip("이미 구워진 그림자의 밝기를 보존하는 비율입니다.")]
        public float bakedShadowPreserve = 0.25f;
        [Range(0.5f, 0.99f), Tooltip("광원 범위에서 그림자가 옅어지기 시작하는 지점입니다.")]
        public float shadowFarFadeStart = 0.85f;

        [Header("Unity 메시 상호 그림자 (Mesh Shadows)")]
        [Tooltip("메시를 그림자 큐브맵에 그립니다.")]
        public bool enableMeshShadowCasting = true;
        [Tooltip("그림자를 드리울 메시 레이어입니다.")]
        public LayerMask meshShadowCasterLayers = ~0;
        [Tooltip("메시 표면에 스플랫 그림자를 표시하는 선택적 전체 화면 근사 효과입니다. 주변광과 다른 광원도 어두워질 수 있습니다. 직접광에만 적용하려면 GaussianShadowCommon.hlsl의 SampleGaussianSplatOnlyPointShadow를 사용하세요.")]
        public bool enableMeshShadowReceiving = false;
        [Range(0.0f, 1.0f), Tooltip("메시가 받는 그림자의 강도입니다.")]
        public float meshShadowStrength = 0.75f;

        [Header("셰이더 참조 (Shader Reference)")]
        public Shader shadowCasterShader;
        [Tooltip("그림자 마스크 계산과 필터링에 사용할 셰이더입니다.")]
        public Shader deferredShadowShader;
        public Shader meshShadowCasterShader;

        public ComputeShader shadowUtilitiesOverride;
        public ComputeShader quantileShadowOverride;

        private Shader ResolveShadowCasterShader() => shadowCasterShader ? shadowCasterShader : GaussianSplatRenderingOptions.instance.shaderShadowCasterSplat;
        private Shader ResolveDeferredShadowShader() => deferredShadowShader ? deferredShadowShader : GaussianSplatRenderingOptions.instance.shaderDeferredShadow;
        private Shader ResolveMeshShadowCasterShader() => meshShadowCasterShader ? meshShadowCasterShader : GaussianSplatRenderingOptions.instance.shaderShadowCasterMesh;
        internal bool HasValidShadowCasterSetup => HasShadowCasterSetup(EffectiveShadowBackendMode == ShadowBackendMode.QuantileTransmittance);
        bool HasShadowCasterSetup(bool quantile) => quantile ? m_QuantileShadowCS != null : ResolveShadowCasterShader() && EnsureShadowCompute();
        internal bool HasValidDeferredShadowSetup => ResolveDeferredShadowShader() != null;

        [Header("디버깅 (Debugging)")]
        [Tooltip("화면에 표시할 그림자 중간 결과입니다.")]
        public ShadowDebugViewMode debugViewMode = ShadowDebugViewMode.None;
        [Tooltip("디버깅을 위해 매 프레임 큐브맵 렌더링을 강제합니다 (성능 저하 유발).")]
        public bool forceCubemapRenderForDebug = false;
        [Tooltip("Scene 뷰에서 광원 위치, Near/Far 큐브맵 범위 및 감쇠 반경 기즈모를 표시합니다.")]
        public bool showShadowGizmos = true;

        private RenderTexture m_ShadowCubemapRT; // URP 경로에서 재사용할 큐브맵 RT
        private RenderTexture m_SplatOnlyShadowCubemapRT;
        private Material m_MeshShadowCasterMaterial;
        private readonly List<Renderer> m_MeshCasterScratch = new();
        private readonly List<Material> m_MeshMaterialScratch = new();
        private readonly List<SkinnedMeshRenderer> m_DeadSkinnedCasters = new();
        private readonly Dictionary<SkinnedMeshRenderer, (Mesh Mesh, Transform[] Bones)> m_SkinnedBones = new();
        private int m_MeshCasterHash, m_PreviousMeshCasterHash, m_BakeVersion;
        private bool m_HasUntrackedDynamicMeshCasters;
        private MaterialPropertyBlock m_CasterMpbScratch;
        private bool m_ShadowMapValid;
        private Material m_DeferredShadowMaterial;
        private Material m_ShadowCasterMaterial;
        readonly List<GaussianSplatRenderer> m_SplatRenderersScratch = new();
        readonly List<(int id, int count, GraphicsBuffer pos, GraphicsBuffer other, float scale, float opacity)> m_PreviousGeometry = new();
        readonly List<Matrix4x4> m_PreviousMatrices = new();
        int m_TotalSplats;
        string m_BufferError;
        const int kLightViewDataStride = 52;
        const int kSharedLightDataStride = 44;
        const int kIdleFramesBeforeRelease = 4;
        private bool m_SharedDataDirty = true;
        private bool m_LightDirty = true;
        private int m_IdleFramesSinceBake;
        private int m_LastShadowFrame;

        internal bool HasValidSplatSources
        {
            get
            {
                GaussianSplatRenderSystem.instance.GatherAllValidSplatRenderers(m_SplatRenderersScratch);
                return m_SplatRenderersScratch.Count > 0;
            }
        }

        bool CanAllocateShadowBuffers(bool quantile)
        {
            long total = 0;
            string error = null;
            var cs = quantile ? m_QuantileShadowCS : m_SplatUtilitiesCS;
            cs.GetKernelThreadGroupSizes(quantile ? m_QtsmSharedKernel : m_SharedKernel, out uint sharedGroupSize, out _, out _);
            cs.GetKernelThreadGroupSizes(quantile ? m_QtsmProjectAndCountKernel : m_ViewKernel, out uint viewGroupSize, out _, out _);
            foreach (var gs in m_SplatRenderersScratch)
            {
                total += gs.splatCount;
                if (gs.splatCount > 65535L * System.Math.Min(sharedGroupSize, viewGroupSize))
                    error = $"Cannot render shadows for '{gs.name}': splat count exceeds the compute dispatch limit.";
            }
            if (quantile && total > 65535L * kQtsmGroupSize)
                error = "QTSM projected splat count exceeds the compute dispatch limit.";
            if (total > int.MaxValue || total * (quantile ? kQtsmProjectedSplatStride : kLightViewDataStride) > SystemInfo.maxGraphicsBufferSize)
                error = $"Cannot render shadows for {total:N0} splats: the light view buffer exceeds the device limit.";
            if (error != null && error != m_BufferError)
                Debug.LogError(error, this);
            m_BufferError = error;
            if (error != null) return false;
            m_TotalSplats = (int)total;
            return true;
        }

        internal bool HasValidLightSource => pointLight != null
            ? (pointLight.isActiveAndEnabled && pointLight.type == LightType.Point)
            : pointLightTransform != null;
        private Transform EffectiveLightTransform => pointLight != null ? pointLight.transform : pointLightTransform;

        // 이전 상태 저장 변수들
        private Vector3 m_PreviousLightPosition;
        private int m_PreviousResolution;
        private ShadowBackendMode m_PreviousBackend;
        private float m_PreviousNear;
        private float m_PreviousFar;
        private float m_PreviousAlpha;
        int m_PreviousSplatCount;

        Vector4 FloaterParams => new Vector4(shadowMinOpacity, shadowMaxFloaterScale, shadowMaxFloaterOpacity, 0f);
        Vector4 CasterParams => new Vector4(shadowMinOpacity, shadowSolidOpacity, shadowBackfaceBias, shadowMaxBackfacePush);
        Vector4 m_PreviousFloaterParams, m_PreviousCasterParams;
        bool m_PreviousMeshCasting;
        LayerMask m_PreviousCasterLayers;

        // Shader Property IDs
        // 컴퓨트 셰이더 및 섀도우 캐스터 셰이더용 ID
        private static readonly int s_LightMVPMatrixID = Shader.PropertyToID("_LightMVPMatrix");
        private static readonly int s_LightObjectMaxScaleID = Shader.PropertyToID("_LightObjectMaxScale");
        private static readonly int s_LightIndirectArgsID = Shader.PropertyToID("_LightIndirectArgs");
        private static readonly int s_LightModelViewMatrixID = Shader.PropertyToID("_LightModelViewMatrix");
        private static readonly int s_LightProjMatrixID = Shader.PropertyToID("_LightProjMatrix");
        private static readonly int s_LightScreenParamsID_Shadow = Shader.PropertyToID("_LightScreenParams"); // 섀도우캐스터용
        private static readonly int s_LightSplatViewDataOutputID = Shader.PropertyToID("_LightSplatViewDataOutput");
        private static readonly int s_SharedLightDataInputID = Shader.PropertyToID("_SharedLightDataInput");
        private static readonly int s_SharedLightDataOutputID = Shader.PropertyToID("_SharedLightDataOutput");

        private static readonly int s_ShadowAlphaCutoffID = Shader.PropertyToID("_ShadowAlphaCutoff");

        // 주 스플랫 셰이더에 전달할 광원 파라미터 ID
        private static readonly int s_PointLightPositionID_Main = Shader.PropertyToID("_PointLightPosition");
        private static readonly int s_ShadowBiasID_Main = Shader.PropertyToID("_GSShadowBias");
        private static readonly int s_LightFarPlaneID_Main = Shader.PropertyToID("_LightFarPlaneGS");
        private static readonly int s_LightNearPlaneID_Main = Shader.PropertyToID("_LightNearPlaneGS");

        private static readonly int s_LightZBufferParamsID_Main = Shader.PropertyToID("_LightZBufferParams");

        private static readonly int s_LightBrightnessID_Main = Shader.PropertyToID("_LightBrightness");
        private static readonly int s_ShadowBrightnessID_Main = Shader.PropertyToID("_ShadowBrightness");
        private static readonly int s_ShadowPcfParamsID_Main = Shader.PropertyToID("_ShadowPcfParams");
        private static readonly int s_PointLightColorID_Main = Shader.PropertyToID("_PointLightColor");
        private static readonly int s_PointLightAttenParamsID_Main = Shader.PropertyToID("_PointLightAttenParams");

        private static readonly int s_ShadowFloaterParamsID = Shader.PropertyToID("_ShadowFloaterParams");
        private static readonly int s_ShadowMinOpacityID = Shader.PropertyToID("_ShadowMinOpacity");
        private static readonly int s_ShadowCasterParamsID = Shader.PropertyToID("_ShadowCasterParams");
        private static readonly int s_GSDepthFilterParamsID = Shader.PropertyToID("_GSDepthFilterParams");
        private static readonly int s_ShadowReceiverParamsID = Shader.PropertyToID("_ShadowReceiverParams");
        private static readonly int s_ShadowTintColorID = Shader.PropertyToID("_ShadowTintColor");
        private static readonly int s_GaussianDepthRTID = Shader.PropertyToID("_GaussianDepthRT");
        internal static readonly int CompositeViewportId = Shader.PropertyToID("_GSCompositeViewport");
        private static readonly int s_GSDepthRTScaleID = Shader.PropertyToID("_GSDepthRTScale");
        private static readonly int s_GSShadowMaskScaleID = Shader.PropertyToID("_GSShadowMaskScale");
        private static readonly int s_GSCameraInvProjID = Shader.PropertyToID("_GSCameraInvProj");
        private static readonly int s_GSCameraToWorldID = Shader.PropertyToID("_GSCameraToWorld");
        private static readonly int s_GSCameraInvVPID = Shader.PropertyToID("_GSCameraInvVP");
        private static readonly int s_GSSceneDepthInvProjID = Shader.PropertyToID("_GSSceneDepthInvProj");
        private static readonly int s_GSSceneDepthInvVPID = Shader.PropertyToID("_GSSceneDepthInvVP");
        private static readonly int s_CutoutMapID = Shader.PropertyToID("_GSCutoutMap");
        private static readonly int s_CutoutMapSTID = Shader.PropertyToID("_GSCutoutMap_ST");
        private static readonly int s_CutoutParamsID = Shader.PropertyToID("_GSCutoutParams");
        private static readonly (string Map, string ST)[] s_CutoutMaps =
        {
            ("_BaseMap", "_BaseMap_ST"), ("_BaseColorMap", "_BaseColorMap_ST"), ("_MainTex", "_MainTex_ST")
        };
        private static readonly int s_GSCameraPosID = Shader.PropertyToID("_GSCameraPos");
        private static readonly int s_GSShadowDenoiseParamsID = Shader.PropertyToID("_GSShadowDenoiseParams");
        private static readonly int s_GSDebugViewModeID = Shader.PropertyToID("_GSDebugViewMode");
        private static readonly int s_GSShadowSourceRTID = Shader.PropertyToID("_GSShadowSourceRT");
        private static readonly int s_ShadowMaskRTID = Shader.PropertyToID("_ShadowMaskRT");

        private ComputeShader m_SplatUtilitiesCS;
        private GraphicsBuffer m_LightViewDataBuffer;
        private GraphicsBuffer m_SharedLightDataBuffer;
        private GraphicsBuffer m_LightIndirectArgsBuffer;
        private MaterialPropertyBlock m_ShadowMpb;
        int m_ResetKernel, m_ViewKernel, m_SharedKernel;

        // 프로파일러 마커
        internal static readonly ProfilerMarker s_ProfCalcSharedData = new ProfilerMarker(ProfilerCategory.Render, "GaussianShadow.CalcSharedData", MarkerFlags.SampleGPU);
        private static readonly ProfilerMarker[] s_ProfDrawFaceMarkers = new ProfilerMarker[6]
        {
            new ProfilerMarker(ProfilerCategory.Render, "GaussianShadow.DrawFace_PX", MarkerFlags.SampleGPU),
            new ProfilerMarker(ProfilerCategory.Render, "GaussianShadow.DrawFace_NX", MarkerFlags.SampleGPU),
            new ProfilerMarker(ProfilerCategory.Render, "GaussianShadow.DrawFace_PY", MarkerFlags.SampleGPU),
            new ProfilerMarker(ProfilerCategory.Render, "GaussianShadow.DrawFace_NY", MarkerFlags.SampleGPU),
            new ProfilerMarker(ProfilerCategory.Render, "GaussianShadow.DrawFace_PZ", MarkerFlags.SampleGPU),
            new ProfilerMarker(ProfilerCategory.Render, "GaussianShadow.DrawFace_NZ", MarkerFlags.SampleGPU)
        };

        bool EnsureShadowCompute()
        {
            var cs = shadowUtilitiesOverride ? shadowUtilitiesOverride : GaussianSplatRenderingOptions.instance.csShadowUtilities;
            if (!cs || !SystemInfo.supportsComputeShaders) return false;
            if (m_SplatUtilitiesCS == cs) return true;
            m_SplatUtilitiesCS = null;
            if (!TryFindSupportedKernel(cs, "CSResetLightIndirectArgs", out m_ResetKernel) ||
                !TryFindSupportedKernel(cs, "CSCalcLightViewData", out m_ViewKernel) ||
                !TryFindSupportedKernel(cs, "CSCalcSharedLightData", out m_SharedKernel))
                return false;
            m_SplatUtilitiesCS = cs;
            MarkShadowsDirty();
            return true;
        }

        static bool TryFindSupportedKernel(ComputeShader cs, string name, out int kernel)
        {
            kernel = cs.HasKernel(name) ? cs.FindKernel(name) : -1;
            return kernel >= 0 && cs.IsSupported(kernel);
        }

        void MigrateShadowSettings()
        {
            if (m_ShadowSettingsVersion < 2)
            {
                shadowBackendMode = ShadowBackendMode.QuantileTransmittance;
                if (Mathf.Approximately(receiverDepthAlphaCutoff, 0.18f) && Mathf.Approximately(receiverDepthAlphaPower, 1.5f))
                {
                    receiverDepthAlphaCutoff = 0f;
                    receiverDepthAlphaPower = 1f;
                }
                if (Mathf.Approximately(denoiserNormalPower, 16f)) denoiserNormalPower = 6f;
            }
            if (m_ShadowSettingsVersion < 3)
            {
                if (shadowBias == 0.005f) shadowBias = 0.01f;
                if (shadowBackfaceBias == 0.6f) shadowBackfaceBias = 0.85f;
                if (shadowMaxBackfacePush == 0.08f) shadowMaxBackfacePush = 0.14f;
                if (shadowVarianceBias == 1.5f) shadowVarianceBias = 2.0f;
                m_ShadowSettingsVersion = 3;
            }
        }

        void OnEnable()
        {
            MigrateShadowSettings();
            if (!pointLight && !pointLightTransform && TryGetComponent<Light>(out var light) && light.type == LightType.Point)
                pointLight = light;
            MarkShadowsDirty();
            GaussianSplatRenderSystem.instance.RegisterShadowRenderer(this);
        }

        void OnDisable()
        {
            GaussianSplatRenderSystem.instance.UnregisterShadowRenderer(this);
            CleanupResources();
        }

        public void MarkShadowsDirty()
        {
            m_SharedDataDirty = true;
            m_LightDirty = true;
            m_SkinnedBones.Clear();
        }

        void OnValidate()
        {
            MigrateShadowSettings();
            if (shadowCubemapResolution < 16) shadowCubemapResolution = 16;
            lightNearPlane = Mathf.Max(0.01f, lightNearPlane);
            if (lightFarPlane <= lightNearPlane) lightFarPlane = lightNearPlane + 0.1f;
            pcfFilterRadius = Mathf.Clamp(pcfFilterRadius, 0.0f, 4.0f);
            shadowDistanceBiasScale = Mathf.Clamp(shadowDistanceBiasScale, 0.0f, 2.0f);
            lightRange = Mathf.Max(0.1f, lightRange);
            attenuationSoftening = Mathf.Max(0.01f, attenuationSoftening);
            shadowMinOpacity = Mathf.Clamp(shadowMinOpacity, 0.01f, 0.9f);
            shadowAlphaCutoff = Mathf.Clamp(shadowAlphaCutoff, 0.004f, 0.99f);
            shadowSolidOpacity = Mathf.Clamp(shadowSolidOpacity, 0.1f, 1.0f);
            shadowBackfaceBias = Mathf.Clamp(shadowBackfaceBias, 0.0f, 1.5f);
            shadowMaxBackfacePush = Mathf.Clamp(shadowMaxBackfacePush, 0.0f, 0.5f);
            shadowMaxFloaterScale = Mathf.Max(0.0f, shadowMaxFloaterScale);
            shadowMaxFloaterOpacity = Mathf.Clamp(shadowMaxFloaterOpacity, 0.0f, 1.0f);
            shadowNormalBias = Mathf.Clamp(shadowNormalBias, 0.0f, 4.0f);
            shadowVarianceBias = Mathf.Clamp(shadowVarianceBias, 0.0f, 4.0f);
            lightRadius = Mathf.Max(0.001f, lightRadius);
            denoiserDepthSigma = Mathf.Clamp(denoiserDepthSigma, 0.002f, 0.2f);
            denoiserNormalPower = Mathf.Clamp(denoiserNormalPower, 1.0f, 64.0f);
            bakedShadowPreserve = Mathf.Clamp(bakedShadowPreserve, 0.0f, 1.0f);
            shadowFarFadeStart = Mathf.Clamp(shadowFarFadeStart, 0.5f, 0.99f);
            meshShadowStrength = Mathf.Clamp(meshShadowStrength, 0.0f, 1.0f);
            if (pointLight != null && pointLight.type != LightType.Point)
                Debug.LogWarning($"[{nameof(GaussianSplatShadowRenderer)}] pointLight는 Point 타입이어야 합니다 (현재: {pointLight.type}).", this);
        }

        private float GetEffectiveNearPlane() => Mathf.Max(0.01f, lightNearPlane);

        private float GetEffectiveFarPlane()
        {
            float rawFar = pointLight != null && syncUnityLightSettings ? pointLight.range : lightFarPlane;
            return Mathf.Max(GetEffectiveNearPlane() + 0.01f, rawFar);
        }

        private float GetEffectiveAttenuationRange()
        {
            float rawRange = pointLight != null && syncUnityLightSettings ? pointLight.range : lightRange;
            return Mathf.Max(GetEffectiveNearPlane() + 0.01f, rawRange);
        }

        internal bool IsRenderNeeded()
        {
            bool quantile = EffectiveShadowBackendMode == ShadowBackendMode.QuantileTransmittance;
            if (!HasValidLightSource || !HasValidSplatSources || !HasShadowCasterSetup(quantile) || !CanAllocateShadowBuffers(quantile))
            {
                m_ShadowMapValid = false;
                return false;
            }
            m_LightDirty |= HasLightViewChanged();
            return m_LightDirty || !HasValidShadowMap || forceCubemapRenderForDebug ||
                (enableMeshShadowCasting && m_HasUntrackedDynamicMeshCasters);
        }

        public RenderTextureDescriptor GetShadowFaceDescriptor()
        {
            var desc = new RenderTextureDescriptor(shadowCubemapResolution, shadowCubemapResolution)
            {
                graphicsFormat = GraphicsFormat.None, // 컬러 버퍼 없음
                depthStencilFormat = GraphicsFormat.D32_SFloat, // 32비트 부동소수점 뎁스
                dimension = TextureDimension.Cube,
                autoGenerateMips = false,
                useMipMap = false,
                msaaSamples = 1,
                memoryless = RenderTextureMemoryless.None,
                shadowSamplingMode = ShadowSamplingMode.None // 개별 2D 뎁스 RT는 보통 이 설정
            };
            return desc;
        }

        void DispatchSharedDataKernel(CommandBuffer cmd, bool quantile)
        {
            cmd.BeginSample(s_ProfCalcSharedData);

            var cs = quantile ? m_QuantileShadowCS : m_SplatUtilitiesCS;
            int kernel = quantile ? m_QtsmSharedKernel : m_SharedKernel;
            cs.GetKernelThreadGroupSizes(kernel, out uint groupSize, out _, out _);
            cmd.SetComputeBufferParam(cs, kernel, s_SharedLightDataOutputID, m_SharedLightDataBuffer);
            cmd.SetComputeVectorParam(cs, s_ShadowFloaterParamsID, FloaterParams);
            int offset = 0;
            foreach (var gs in m_SplatRenderersScratch)
            {
                gs.SetShadowGeometryOnCS(cmd, cs, kernel);
                cmd.SetComputeIntParam(cs, GaussianSplatRenderer.Props.SplatOffset, offset);
                cmd.SetComputeFloatParam(cs, GaussianSplatRenderer.Props.SplatScale, gs.m_SplatScale);
                cmd.SetComputeFloatParam(cs, GaussianSplatRenderer.Props.SplatOpacityScale, gs.m_OpacityScale);
                cmd.DispatchCompute(cs, kernel, (gs.splatCount - 1) / (int)groupSize + 1, 1, 1);
                offset += gs.splatCount;
            }
            cmd.EndSample(s_ProfCalcSharedData);
        }

        // URP Feature가 호출: 큐브맵 6개 면에 깊이 렌더링 명령 기록
        internal Matrix4x4 GetLightViewMatrix(CubemapFace face) => GetLightViewMatrixForFace(face);

        internal Matrix4x4 GetLightProjectionMatrix() =>
            GL.GetGPUProjectionMatrix(Matrix4x4.Perspective(90f, 1.0f, GetEffectiveNearPlane(), GetEffectiveFarPlane()), true);

        public void RenderShadowFacesURP(CommandBuffer cmd, RenderTexture shadowCubemap) =>
            RenderShadowFaces(cmd, shadowCubemap, drawMeshCasters: false);

        internal bool EnsureAndBakeShadowMap(CommandBuffer cmd, bool drawMeshCasters, bool restoreInvertCulling,
            System.Action beforeBake = null, System.Action afterBake = null)
        {
            if (!IsRenderNeeded())
            {
                TickStaticBufferRelease();
                return HasValidShadowMap;
            }

            bool quantile = EffectiveShadowBackendMode == ShadowBackendMode.QuantileTransmittance;
            if (quantile && m_ShadowCubemapRT)
            {
                CleanupShadowCubemap();
                CleanupTransientBuffers();
            }
            if (!quantile) ReleaseQtsmResources();
            var cubemap = quantile ? null : GetOrCreateShadowCubemap();
            if (!quantile && !cubemap) return false;
            beforeBake?.Invoke();
            try
            {
                RenderShadowFaces(cmd, cubemap, drawMeshCasters, restoreInvertCulling, quantile);
            }
            finally
            {
                afterBake?.Invoke();
            }
            return HasValidShadowMap;
        }

        private void RenderShadowFaces(CommandBuffer cmd, RenderTexture shadowCubemap, bool drawMeshCasters,
            bool restoreInvertCulling = false, bool quantile = false)
        {
            bool wasValid = HasValidShadowMap;
            m_ShadowMapValid = false;
            if (!HasValidLightSource || !HasValidSplatSources || !HasShadowCasterSetup(quantile) || !CanAllocateShadowBuffers(quantile)) return;
            m_SharedDataDirty |= quantile != (m_PreviousBackend == ShadowBackendMode.QuantileTransmittance) || HasSharedDataChanged();
            EnsureGpuResourcesForCompute(quantile);
            if (m_SharedLightDataBuffer == null || !m_SharedLightDataBuffer.IsValid() ||
                (!quantile && (m_LightViewDataBuffer == null || !m_LightViewDataBuffer.IsValid() ||
                    m_LightIndirectArgsBuffer == null || !m_LightIndirectArgsBuffer.IsValid())))
            {
                Debug.LogError("Could not allocate shadow compute buffers.", this);
                return;
            }
            if (m_SharedDataDirty) DispatchSharedDataKernel(cmd, quantile);

            float far = GetEffectiveFarPlane();
            bool castMeshes = drawMeshCasters && enableMeshShadowCasting;
            if (castMeshes)
                CollectLightMeshCasters(EffectiveLightTransform.position, far, out m_MeshCasterHash);
            // An untracked caster can require a refresh even when all tracked inputs are unchanged.
            bool updateBakeVersion = !castMeshes || !m_HasUntrackedDynamicMeshCasters || !wasValid ||
                m_LightDirty || m_SharedDataDirty || forceCubemapRenderForDebug || m_MeshCasterHash != m_PreviousMeshCasterHash;
            bool hasMeshCasters = castMeshes && m_MeshCasterScratch.Count > 0;
            if (quantile)
            {
                if (!BakeQuantileFaces(cmd, hasMeshCasters)) return;
            }
            else if (!shadowCubemap || !BakeStochasticFaces(cmd, shadowCubemap, hasMeshCasters)) return;

            if (quantile ? m_QtsmHasMeshDepth : hasMeshCasters) DrawMeshFaces(cmd, shadowCubemap, quantile, restoreInvertCulling);
            m_SharedDataDirty = false;
            m_LightDirty = false;
            m_ShadowMapValid = quantile || (shadowCubemap == m_ShadowCubemapRT && EffectiveShadowBackendMode == ShadowBackendMode.StochasticDepth);
            if (updateBakeVersion)
                m_BakeVersion++;
            m_IdleFramesSinceBake = 0;
            m_LastShadowFrame = Time.renderedFrameCount;
            UpdatePreviousSettings(castMeshes);
        }

        const int kQtsmProjectedSplatStride = 56;
        const int kQtsmTileSize = 8;
        const int kQtsmLargeSceneSplatCount = 2_500_000;
        const int kQtsmMaxWideSplats = 256;
        const int kQtsmMaxFaceRefs = 2097152;
        const int kQtsmGroupSize = 256;

        RenderTexture m_QtsmCrossingsRT, m_QtsmMetaRT, m_QtsmMeshDepthRT, m_QtsmMeshDepthFaceRT;
        bool m_QtsmHasMeshDepth, m_LoggedQtsmFallback;
        GraphicsFormat m_QtsmFormat;
        ComputeShader m_QuantileShadowCS, m_CheckedQtsmShader;
        bool m_CheckedQtsmSupport;
        int m_QtsmClearFaceKernel, m_QtsmProjectAndCountKernel, m_QtsmPrefixSumBlocksKernel, m_QtsmPrefixSumBlockTotalsKernel;
        int m_QtsmAddBlockOffsetsKernel, m_QtsmScatterTilesKernel, m_QtsmEvaluateFaceKernel, m_QtsmSharedKernel;
        GraphicsBuffer m_QtsmProjectedSplatsBuffer;
        GraphicsBuffer m_QtsmTileCountsBuffer;
        GraphicsBuffer m_QtsmTileOffsetsBuffer;
        GraphicsBuffer m_QtsmTileCursorsBuffer;
        GraphicsBuffer m_QtsmBlockSumsBuffer;
        GraphicsBuffer m_QtsmTileSplatIdsBuffer;
        GraphicsBuffer m_QtsmWideSplatIdsBuffer;
        GraphicsBuffer m_QtsmCountersBuffer;

        ShadowBackendMode EffectiveShadowBackendMode
        {
            get
            {
                if (shadowBackendMode != ShadowBackendMode.QuantileTransmittance) return ShadowBackendMode.StochasticDepth;
                if (EnsureQtsmCompute()) return ShadowBackendMode.QuantileTransmittance;
                if (!m_LoggedQtsmFallback)
                {
                    Debug.LogWarning("QTSM compute kernels or texture formats unavailable. Using Stochastic Depth.", this);
                    m_LoggedQtsmFallback = true;
                }
                return ShadowBackendMode.StochasticDepth;
            }
        }

        bool EnsureQtsmCompute()
        {
            var cs = quantileShadowOverride ? quantileShadowOverride : GaussianSplatRenderingOptions.instance.csQuantileShadow;
            if (m_CheckedQtsmSupport && m_CheckedQtsmShader == cs) return m_QuantileShadowCS != null;

            m_CheckedQtsmSupport = true;
            m_CheckedQtsmShader = cs;
            m_QuantileShadowCS = null;
            if (!cs || !SystemInfo.supportsComputeShaders || !SystemInfo.supports2DArrayTextures) return false;

            var usage = GraphicsFormatUsage.LoadStore | GraphicsFormatUsage.Sample;
            m_QtsmFormat = GraphicsFormat.R16G16B16A16_SFloat;
            if (!SystemInfo.IsFormatSupported(m_QtsmFormat, usage)) m_QtsmFormat = GraphicsFormat.R32G32B32A32_SFloat;
            if (!SystemInfo.IsFormatSupported(m_QtsmFormat, usage) ||
                !TryFindSupportedKernel(cs, "CSQtsmCalcSharedLightData", out m_QtsmSharedKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmClearFace", out m_QtsmClearFaceKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmProjectAndCount", out m_QtsmProjectAndCountKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmPrefixSumBlocks", out m_QtsmPrefixSumBlocksKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmPrefixSumBlockTotals", out m_QtsmPrefixSumBlockTotalsKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmAddBlockOffsets", out m_QtsmAddBlockOffsetsKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmScatterTiles", out m_QtsmScatterTilesKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmEvaluateFace", out m_QtsmEvaluateFaceKernel))
                return false;

            m_QuantileShadowCS = cs;
            MarkShadowsDirty();
            return true;
        }

        // Bound the per-pixel QTSM work in a six-face bake on large scenes.
        int EffectiveQtsmMaxSplatsPerTile => m_TotalSplats <= 1_000_000 ? 1024 :
            m_TotalSplats <= kQtsmLargeSceneSplatCount ? 512 : 256;

        int EffectiveResolution => EffectiveShadowBackendMode == ShadowBackendMode.StochasticDepth ? shadowCubemapResolution :
            (Mathf.Clamp(shadowCubemapResolution, 64,
                m_TotalSplats > kQtsmLargeSceneSplatCount || m_QtsmFormat == GraphicsFormat.R32G32B32A32_SFloat ? 512 : 1024) +
                kQtsmTileSize - 1) / kQtsmTileSize * kQtsmTileSize;

        private static void ReleaseTexture(ref RenderTexture rt)
        {
            if (!rt) return;
            rt.Release();
            DestroyResource(rt);
            rt = null;
        }

        static bool EnsureQtsmTexture(ref RenderTexture rt, string name, RenderTextureDescriptor desc)
        {
            if (rt && rt.IsCreated() && rt.width == desc.width && rt.graphicsFormat == desc.graphicsFormat &&
                rt.depthStencilFormat == desc.depthStencilFormat) return true;
            ReleaseTexture(ref rt);
            rt = new RenderTexture(desc)
            {
                name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave
            };
            return rt.Create();
        }

        private void ReleaseQtsmResources()
        {
            ReleaseTexture(ref m_QtsmCrossingsRT);
            ReleaseTexture(ref m_QtsmMetaRT);
            ReleaseTexture(ref m_QtsmMeshDepthRT);
            ReleaseTexture(ref m_QtsmMeshDepthFaceRT);
            m_QtsmHasMeshDepth = false;
            ReleaseQtsmBuffers();
        }

        private void ReleaseQtsmBuffers()
        {
            m_QtsmProjectedSplatsBuffer?.Dispose();
            m_QtsmProjectedSplatsBuffer = null;
            m_QtsmTileCountsBuffer?.Dispose();
            m_QtsmTileCountsBuffer = null;
            m_QtsmTileOffsetsBuffer?.Dispose();
            m_QtsmTileOffsetsBuffer = null;
            m_QtsmTileCursorsBuffer?.Dispose();
            m_QtsmTileCursorsBuffer = null;
            m_QtsmBlockSumsBuffer?.Dispose();
            m_QtsmBlockSumsBuffer = null;
            m_QtsmTileSplatIdsBuffer?.Dispose();
            m_QtsmTileSplatIdsBuffer = null;
            m_QtsmWideSplatIdsBuffer?.Dispose();
            m_QtsmWideSplatIdsBuffer = null;
            m_QtsmCountersBuffer?.Dispose();
            m_QtsmCountersBuffer = null;
        }

        static void EnsureQtsmBuffer(ref GraphicsBuffer buffer, int count, int stride = sizeof(uint))
        {
            if (buffer != null && buffer.IsValid() && buffer.count == count) return;
            buffer?.Dispose();
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, stride);
        }

        private bool BakeQuantileFaces(CommandBuffer cmd, bool hasMeshCasters)
        {
            int res = EffectiveResolution;
            var desc = new RenderTextureDescriptor(res, res, m_QtsmFormat, 0)
            {
                dimension = TextureDimension.Tex2DArray, volumeDepth = 6, enableRandomWrite = true, msaaSamples = 1
            };
            if (!EnsureQtsmTexture(ref m_QtsmCrossingsRT, "GS_QtsmCrossings", desc) ||
                !EnsureQtsmTexture(ref m_QtsmMetaRT, "GS_QtsmMeta", desc)) return false;
            m_QtsmHasMeshDepth = hasMeshCasters && ResolveMeshShadowCasterShader();
            if (m_QtsmHasMeshDepth)
            {
                const CopyTextureSupport copyFlags = CopyTextureSupport.Basic | CopyTextureSupport.DifferentTypes;
                bool copyFace = (SystemInfo.copyTextureSupport & copyFlags) == copyFlags;
                var depthFormat = SystemInfo.GetGraphicsFormat(DefaultFormat.DepthStencil);
                desc.enableRandomWrite = false;
                desc.graphicsFormat = GraphicsFormat.R32_SFloat;
                desc.depthStencilFormat = copyFace ? GraphicsFormat.None : depthFormat;
                if (!EnsureQtsmTexture(ref m_QtsmMeshDepthRT, "GS_QtsmMeshDepth", desc)) return false;
                if (copyFace)
                {
                    desc.dimension = TextureDimension.Tex2D;
                    desc.volumeDepth = 1;
                    desc.depthStencilFormat = depthFormat;
                    if (!EnsureQtsmTexture(ref m_QtsmMeshDepthFaceRT, "GS_QtsmMeshDepthFace", desc)) return false;
                }
                else ReleaseTexture(ref m_QtsmMeshDepthFaceRT);
            }
            else
            {
                ReleaseTexture(ref m_QtsmMeshDepthRT);
                ReleaseTexture(ref m_QtsmMeshDepthFaceRT);
            }

            int tiles = res / kQtsmTileSize;
            int numTiles = tiles * tiles;
            int blocks = (numTiles + kQtsmGroupSize - 1) / kQtsmGroupSize;
            EnsureQtsmBuffer(ref m_QtsmProjectedSplatsBuffer, m_TotalSplats, kQtsmProjectedSplatStride);
            EnsureQtsmBuffer(ref m_QtsmTileCountsBuffer, numTiles);
            EnsureQtsmBuffer(ref m_QtsmTileOffsetsBuffer, numTiles);
            EnsureQtsmBuffer(ref m_QtsmTileCursorsBuffer, numTiles);
            EnsureQtsmBuffer(ref m_QtsmBlockSumsBuffer, 256);
            EnsureQtsmBuffer(ref m_QtsmTileSplatIdsBuffer, kQtsmMaxFaceRefs);
            EnsureQtsmBuffer(ref m_QtsmWideSplatIdsBuffer, kQtsmMaxWideSplats);
            EnsureQtsmBuffer(ref m_QtsmCountersBuffer, 4);
            var cs = m_QuantileShadowCS;
            cs.GetKernelThreadGroupSizes(m_QtsmProjectAndCountKernel, out uint projectGroupSize, out _, out _);
            cmd.SetComputeIntParam(cs, "_QtsmMaxProjectedSplats", m_TotalSplats);
            cmd.SetComputeIntParam(cs, "_QtsmTilesX", tiles);
            cmd.SetComputeIntParam(cs, "_QtsmTilesY", tiles);
            cmd.SetComputeIntParam(cs, "_QtsmNumTiles", numTiles);
            cmd.SetComputeIntParam(cs, "_QtsmNumBlocks", blocks);
            cmd.SetComputeIntParam(cs, "_QtsmMaxSplatsPerTile", EffectiveQtsmMaxSplatsPerTile);
            cmd.SetComputeIntParam(cs, "_QtsmMaxFaceRefs", kQtsmMaxFaceRefs);
            cmd.SetComputeIntParam(cs, "_QtsmMaxWideSplats", kQtsmMaxWideSplats);

            float near = GetEffectiveNearPlane(), far = GetEffectiveFarPlane();
            var projection = Matrix4x4.Perspective(90f, 1f, near, far);
            cmd.SetComputeMatrixParam(cs, s_LightProjMatrixID, projection);
            cmd.SetComputeVectorParam(cs, s_LightScreenParamsID_Shadow, new Vector4(res, res, 1f / res, 1f / res));
            cmd.SetComputeFloatParam(cs, s_LightNearPlaneID_Main, near);
            cmd.SetComputeFloatParam(cs, s_LightFarPlaneID_Main, far);
            cmd.SetGlobalFloat(s_LightNearPlaneID_Main, near);
            cmd.SetGlobalFloat(s_LightFarPlaneID_Main, far);
            cmd.SetComputeFloatParam(cs, s_ShadowAlphaCutoffID, shadowAlphaCutoff);
            cmd.SetComputeFloatParam(cs, s_ShadowMinOpacityID, shadowMinOpacity);
            cmd.SetComputeVectorParam(cs, s_ShadowCasterParamsID, CasterParams);
            cmd.SetComputeBufferParam(cs, m_QtsmProjectAndCountKernel, s_SharedLightDataInputID, m_SharedLightDataBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmClearFaceKernel, "_QtsmTileCounts", m_QtsmTileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmClearFaceKernel, "_QtsmTileCursors", m_QtsmTileCursorsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmClearFaceKernel, "_QtsmCounters", m_QtsmCountersBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmProjectAndCountKernel, "_QtsmProjectedSplats", m_QtsmProjectedSplatsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmProjectAndCountKernel, "_QtsmTileCounts", m_QtsmTileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmProjectAndCountKernel, "_QtsmWideSplatIds", m_QtsmWideSplatIdsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmProjectAndCountKernel, "_QtsmCounters", m_QtsmCountersBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmPrefixSumBlocksKernel, "_QtsmTileCounts", m_QtsmTileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmPrefixSumBlocksKernel, "_QtsmTileOffsets", m_QtsmTileOffsetsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmPrefixSumBlocksKernel, "_QtsmBlockSums", m_QtsmBlockSumsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmPrefixSumBlockTotalsKernel, "_QtsmBlockSums", m_QtsmBlockSumsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmPrefixSumBlockTotalsKernel, "_QtsmCounters", m_QtsmCountersBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmAddBlockOffsetsKernel, "_QtsmTileCounts", m_QtsmTileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmAddBlockOffsetsKernel, "_QtsmTileOffsets", m_QtsmTileOffsetsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmAddBlockOffsetsKernel, "_QtsmBlockSums", m_QtsmBlockSumsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmAddBlockOffsetsKernel, "_QtsmCounters", m_QtsmCountersBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmScatterTilesKernel, "_QtsmProjectedSplats", m_QtsmProjectedSplatsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmScatterTilesKernel, "_QtsmTileOffsets", m_QtsmTileOffsetsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmScatterTilesKernel, "_QtsmTileCursors", m_QtsmTileCursorsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmScatterTilesKernel, "_QtsmTileSplatIds", m_QtsmTileSplatIdsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmScatterTilesKernel, "_QtsmCounters", m_QtsmCountersBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmEvaluateFaceKernel, "_QtsmProjectedSplats", m_QtsmProjectedSplatsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmEvaluateFaceKernel, "_QtsmTileCounts", m_QtsmTileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmEvaluateFaceKernel, "_QtsmTileOffsets", m_QtsmTileOffsetsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmEvaluateFaceKernel, "_QtsmTileSplatIds", m_QtsmTileSplatIdsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmEvaluateFaceKernel, "_QtsmWideSplatIds", m_QtsmWideSplatIdsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmEvaluateFaceKernel, "_QtsmCounters", m_QtsmCountersBuffer);
            cmd.SetComputeTextureParam(cs, m_QtsmEvaluateFaceKernel, "_QtsmCrossingsOut", m_QtsmCrossingsRT);
            cmd.SetComputeTextureParam(cs, m_QtsmEvaluateFaceKernel, "_QtsmMetaOut", m_QtsmMetaRT);
            for (int face = 0; face < 6; face++)
            {
                cmd.SetComputeIntParam(cs, "_QtsmFaceIndex", face);
                cmd.DispatchCompute(cs, m_QtsmClearFaceKernel, blocks, 1, 1);
                var view = GetLightViewMatrix((CubemapFace)face);
                int offset = 0;
                foreach (var gs in m_SplatRenderersScratch)
                {
                    var o2w = gs.transform.localToWorldMatrix;
                    var mv = view * o2w;
                    cmd.SetComputeIntParam(cs, GaussianSplatRenderer.Props.SplatCount, gs.splatCount);
                    cmd.SetComputeIntParam(cs, GaussianSplatRenderer.Props.SplatOffset, offset);
                    cmd.SetComputeMatrixParam(cs, s_LightMVPMatrixID, projection * mv);
                    cmd.SetComputeMatrixParam(cs, s_LightModelViewMatrixID, mv);
                    cmd.DispatchCompute(cs, m_QtsmProjectAndCountKernel, (gs.splatCount - 1) / (int)projectGroupSize + 1, 1, 1);
                    offset += gs.splatCount;
                }
                cmd.DispatchCompute(cs, m_QtsmPrefixSumBlocksKernel, blocks, 1, 1);
                cmd.DispatchCompute(cs, m_QtsmPrefixSumBlockTotalsKernel, 1, 1, 1);
                cmd.DispatchCompute(cs, m_QtsmAddBlockOffsetsKernel, blocks, 1, 1);
                cmd.DispatchCompute(cs, m_QtsmScatterTilesKernel, (m_TotalSplats - 1) / kQtsmGroupSize + 1, 1, 1);
                cmd.DispatchCompute(cs, m_QtsmEvaluateFaceKernel, tiles, tiles, 1);
            }
            return true;
        }

        internal void BindShadowMaps(CommandBuffer cmd)
        {
            var system = GaussianSplatRenderSystem.instance;
            bool quantile = EffectiveShadowBackendMode == ShadowBackendMode.QuantileTransmittance;
            var array = system.GetDummyShadowTex2DArray();
            var cube = system.GetDummyShadowCubemap();
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.ShadowCubemap, quantile ? (Texture)cube : m_ShadowCubemapRT);
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.SplatOnlyShadowCubemap, quantile ? cube : GetSplatOnlyShadowCubemap(m_ShadowCubemapRT));
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.QtsmCrossingsArray, quantile ? (Texture)m_QtsmCrossingsRT : array);
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.QtsmMetaArray, quantile ? (Texture)m_QtsmMetaRT : array);
            bool meshDepth = quantile && m_QtsmHasMeshDepth;
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.QtsmMeshDepthArray, meshDepth ? (Texture)m_QtsmMeshDepthRT : array);
            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.QtsmHasMeshDepth, meshDepth ? 1 : 0);
            system.SetActiveShadowCubemap(quantile ? null : m_ShadowCubemapRT);
        }

        private bool BakeStochasticFaces(CommandBuffer cmd, RenderTexture shadowCubemap, bool hasMeshCasters)
        {
            EnsureShadowCasterMaterial();
            if (!m_ShadowCasterMaterial) return false;
            float near = GetEffectiveNearPlane();
            float far = GetEffectiveFarPlane();
            Matrix4x4 lightProjectionMatrix = GetLightProjectionMatrix();
            var quadIdxBuf = GaussianSplatRenderSystem.instance.GetOrCreateQuadIndexBuffer();
            var screenParams = new Vector4(shadowCubemapResolution, shadowCubemapResolution, 0, 0);

            cmd.SetGlobalFloat(s_LightNearPlaneID_Main, near);
            cmd.SetGlobalFloat(s_LightFarPlaneID_Main, far);
            cmd.SetComputeBufferParam(m_SplatUtilitiesCS, m_ViewKernel, s_SharedLightDataInputID, m_SharedLightDataBuffer);
            cmd.SetComputeBufferParam(m_SplatUtilitiesCS, m_ViewKernel, s_LightSplatViewDataOutputID, m_LightViewDataBuffer);
            cmd.SetComputeBufferParam(m_SplatUtilitiesCS, m_ViewKernel, s_LightIndirectArgsID, m_LightIndirectArgsBuffer);
            cmd.SetComputeFloatParam(m_SplatUtilitiesCS, s_ShadowMinOpacityID, shadowMinOpacity);
            cmd.SetComputeFloatParam(m_SplatUtilitiesCS, s_ShadowAlphaCutoffID, shadowAlphaCutoff);
            cmd.SetComputeMatrixParam(m_SplatUtilitiesCS, s_LightProjMatrixID, lightProjectionMatrix);
            cmd.SetComputeVectorParam(m_SplatUtilitiesCS, s_LightScreenParamsID_Shadow, screenParams);

            m_SplatUtilitiesCS.GetKernelThreadGroupSizes(m_ViewKernel, out uint gsX, out _, out _);
            m_ShadowMpb ??= new MaterialPropertyBlock();
            m_ShadowMpb.Clear();
            m_ShadowMpb.SetVector(s_LightScreenParamsID_Shadow, screenParams);
            m_ShadowMpb.SetBuffer(s_LightSplatViewDataOutputID, m_LightViewDataBuffer);
            m_ShadowMpb.SetVector(s_ShadowCasterParamsID, CasterParams);
            m_ShadowMpb.SetVector(s_LightZBufferParamsID_Main, ComputeZBufferParams(near, far));
            m_ShadowMpb.SetFloat(s_LightNearPlaneID_Main, near);
            m_ShadowMpb.SetFloat(s_LightFarPlaneID_Main, far);
            m_ShadowMpb.SetFloat(s_ShadowAlphaCutoffID, shadowAlphaCutoff);

            bool canCopyWholeCubemap = (SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) != 0;
            if (hasMeshCasters)
            {
                if (!m_SplatOnlyShadowCubemapRT || !m_SplatOnlyShadowCubemapRT.IsCreated() ||
                    !m_SplatOnlyShadowCubemapRT.descriptor.Equals(shadowCubemap.descriptor))
                {
                    ReleaseSplatOnlyCubemap();
                    m_SplatOnlyShadowCubemapRT = new RenderTexture(shadowCubemap.descriptor)
                    {
                        filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
                        name = "GS_SplatOnlyShadowCubemap", hideFlags = HideFlags.HideAndDontSave
                    };
                    if (!m_SplatOnlyShadowCubemapRT.Create())
                        return false;
                }
            }
            else
                ReleaseSplatOnlyCubemap();

            var faceViewport = new Rect(0, 0, shadowCubemap.width, shadowCubemap.height);
            void DrawSplatFace(RenderTexture target, CubemapFace face)
            {
                cmd.SetRenderTarget(target, 0, face);
                cmd.SetViewport(faceViewport);
                cmd.ClearRenderTarget(true, false, Color.clear, 1.0f);
                cmd.DrawProceduralIndirect(quadIdxBuf, Matrix4x4.identity, m_ShadowCasterMaterial, 0,
                    MeshTopology.Triangles, m_LightIndirectArgsBuffer, 0, m_ShadowMpb);
            }

            for (int i = 0; i < 6; ++i)
            {
                cmd.BeginSample(s_ProfDrawFaceMarkers[i]);
                cmd.SetComputeBufferParam(m_SplatUtilitiesCS, m_ResetKernel, s_LightIndirectArgsID, m_LightIndirectArgsBuffer);
                cmd.DispatchCompute(m_SplatUtilitiesCS, m_ResetKernel, 1, 1, 1);

                CubemapFace face = (CubemapFace)i;
                Matrix4x4 faceView = GetLightViewMatrix(face);
                int offset = 0;
                foreach (var gs in m_SplatRenderersScratch)
                {
                    var o2w = gs.transform.localToWorldMatrix;
                    var modelView = faceView * o2w;
                    float objectMaxScale = Mathf.Max(o2w.GetColumn(0).magnitude, Mathf.Max(o2w.GetColumn(1).magnitude, o2w.GetColumn(2).magnitude));
                    cmd.SetComputeFloatParam(m_SplatUtilitiesCS, s_LightObjectMaxScaleID, objectMaxScale);
                    cmd.SetComputeIntParam(m_SplatUtilitiesCS, GaussianSplatRenderer.Props.SplatCount, gs.splatCount);
                    cmd.SetComputeIntParam(m_SplatUtilitiesCS, GaussianSplatRenderer.Props.SplatOffset, offset);
                    cmd.SetComputeMatrixParam(m_SplatUtilitiesCS, s_LightMVPMatrixID, lightProjectionMatrix * modelView);
                    cmd.SetComputeMatrixParam(m_SplatUtilitiesCS, s_LightModelViewMatrixID, modelView);
                    cmd.DispatchCompute(m_SplatUtilitiesCS, m_ViewKernel, (gs.splatCount - 1) / (int)gsX + 1, 1, 1);
                    offset += gs.splatCount;
                }

                DrawSplatFace(shadowCubemap, face);
                if (hasMeshCasters && !canCopyWholeCubemap)
                    DrawSplatFace(m_SplatOnlyShadowCubemapRT, face);
                cmd.EndSample(s_ProfDrawFaceMarkers[i]);
            }

            if (hasMeshCasters && canCopyWholeCubemap)
                cmd.CopyTexture(shadowCubemap, m_SplatOnlyShadowCubemapRT);

            return true;
        }

        private void DrawMeshFaces(CommandBuffer cmd, RenderTexture shadowCubemap, bool quantile, bool restoreInvertCulling)
        {
            int res = quantile ? m_QtsmMeshDepthRT.width : shadowCubemap.width;
            bool copyFace = quantile && m_QtsmMeshDepthFaceRT;
            var faceViewport = new Rect(0, 0, res, res);
            int passOffset = quantile ? 4 : 0;
            var meshShader = ResolveMeshShadowCasterShader();
            if (meshShader && (!m_MeshShadowCasterMaterial || m_MeshShadowCasterMaterial.shader != meshShader))
            {
                DestroyResource(m_MeshShadowCasterMaterial);
                m_MeshShadowCasterMaterial = new Material(meshShader) { hideFlags = HideFlags.HideAndDontSave };
            }
            if (meshShader)
            {
                var rawLightProj = Matrix4x4.Perspective(90f, 1f, GetEffectiveNearPlane(), GetEffectiveFarPlane());
                // Cubemap face views have the opposite handedness of a regular camera view.
                cmd.SetInvertCulling(true);
                for (int i = 0; i < 6; ++i)
                {
                    var face = (CubemapFace)i;
                    var view = GetLightViewMatrixForFace(face);
                    if (copyFace) cmd.SetRenderTarget(m_QtsmMeshDepthFaceRT);
                    else if (quantile) cmd.SetRenderTarget(m_QtsmMeshDepthRT, 0, CubemapFace.Unknown, i);
                    else cmd.SetRenderTarget(shadowCubemap, 0, face);
                    cmd.SetViewport(faceViewport);
                    if (quantile) cmd.ClearRenderTarget(true, true, Color.clear, 1f);
                    cmd.SetViewProjectionMatrices(view, rawLightProj);
                    foreach (var caster in m_MeshCasterScratch)
                    {
                        if (!caster) continue;
                        var mesh = GetCasterMesh(caster);
                        if (!mesh) continue;
                        caster.GetSharedMaterials(m_MeshMaterialScratch);
                        for (int sub = 0, count = mesh.subMeshCount; sub < count; ++sub)
                        {
                            var material = sub < m_MeshMaterialScratch.Count ? m_MeshMaterialScratch[sub] : null;
                            if (material && material.renderQueue >= (int)RenderQueue.Transparent)
                                continue;
                            bool twoSided = caster.shadowCastingMode == ShadowCastingMode.TwoSided || IsDoubleSided(material);
                            if (!IsAlphaClipped(material))
                            {
                                cmd.DrawRenderer(caster, m_MeshShadowCasterMaterial, sub, passOffset + (twoSided ? 1 : 0));
                                continue;
                            }

                            ResolveCutoutInputs(caster, sub, material, out var map, out var st, out var cutoutParams);
                            cmd.SetGlobalTexture(s_CutoutMapID, map ? map : Texture2D.whiteTexture);
                            cmd.SetGlobalVector(s_CutoutMapSTID, st);
                            cmd.SetGlobalVector(s_CutoutParamsID, cutoutParams);
                            cmd.DrawRenderer(caster, m_MeshShadowCasterMaterial, sub, passOffset + (twoSided ? 3 : 2));
                        }
                    }
                    if (copyFace) cmd.CopyTexture(m_QtsmMeshDepthFaceRT, 0, 0, m_QtsmMeshDepthRT, i, 0);
                }
                cmd.SetInvertCulling(restoreInvertCulling);
            }
        }

        internal void TickStaticBufferRelease()
        {
            if (!releaseTransientBuffersWhenStatic || forceCubemapRenderForDebug || !HasValidShadowMap ||
                m_IdleFramesSinceBake >= kIdleFramesBeforeRelease || m_LastShadowFrame == Time.renderedFrameCount)
                return;

            m_LastShadowFrame = Time.renderedFrameCount;
            if (++m_IdleFramesSinceBake >= kIdleFramesBeforeRelease)
                CleanupTransientBuffers();
        }

        internal void SetGlobalShadowParameters(CommandBuffer cmd, bool normalizePhysicalIntensity = false)
        {
            if (!HasValidLightSource) return;
            int res = EffectiveResolution;
            float near = GetEffectiveNearPlane();
            float far = GetEffectiveFarPlane();

            cmd.SetGlobalVector(s_PointLightPositionID_Main, EffectiveLightTransform.position);
            cmd.SetGlobalFloat(s_ShadowBiasID_Main, shadowBias);
            cmd.SetGlobalFloat(s_LightFarPlaneID_Main, far);
            cmd.SetGlobalFloat(s_LightNearPlaneID_Main, near);

            cmd.SetGlobalFloat(s_LightBrightnessID_Main, lightBrightness);
            cmd.SetGlobalFloat(s_ShadowBrightnessID_Main, shadowBrightness);

            float pcfRadius = shadowSoftnessQuality == ShadowSoftnessQuality.Hard ? 0.0f : Mathf.Max(0.0f, pcfFilterRadius);
            cmd.SetGlobalVector(s_ShadowPcfParamsID_Main, new Vector4(pcfRadius,
                1.0f / res, Mathf.Max(0.0f, shadowDistanceBiasScale), (float)shadowSoftnessQuality));

            Color directLight = Color.white * lightBrightness;
            if (pointLight != null && syncUnityLightSettings)
            {
                // pointLight.color is sRGB (gamma), while CorrelatedColorTemperatureToRGB returns linear RGB.
                Color lightColor = useLinearLighting ? pointLight.color.linear : pointLight.color;
                if (pointLight.useColorTemperature)
                {
                    Color cctLinear = Mathf.CorrelatedColorTemperatureToRGB(pointLight.colorTemperature);
                    lightColor *= useLinearLighting ? cctLinear : cctLinear.gamma;
                }
                float intensity = normalizePhysicalIntensity && pointLight.intensity > 50f ? 1f : Mathf.Max(0f, pointLight.intensity);
                directLight = lightColor * (intensity * lightBrightness);
            }
            cmd.SetGlobalVector(s_PointLightColorID_Main,
                new Vector4(directLight.r, directLight.g, directLight.b, useLinearLighting ? 1.0f : 0.0f));

            float range = GetEffectiveAttenuationRange();
            float inverseRangeSquared = enableDistanceAttenuation ? 1.0f / (range * range) : 0.0f;
            float softeningSquared = Mathf.Max(1e-4f, attenuationSoftening * attenuationSoftening);
            cmd.SetGlobalVector(s_PointLightAttenParamsID_Main, new Vector4(inverseRangeSquared, softeningSquared, shadowFarFadeStart, 0.0f));

            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.ShadowEnabled, 1);
            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.ShadowBackendMode, (int)EffectiveShadowBackendMode);
            cmd.SetGlobalVector(GaussianSplatRenderer.Props.QtsmParams, new Vector4(res, 1f / res, 0, 0));
            cmd.SetGlobalVector(s_GSDepthFilterParamsID, new Vector4(receiverDepthAlphaCutoff, receiverDepthAlphaPower, 0f, 0f));
            cmd.SetGlobalVector(s_ShadowReceiverParamsID, new Vector4(shadowNormalBias, shadowVarianceBias, enablePCSS ? 1f : 0f, lightRadius));
            Color tint = shadowTintColor.linear;
            cmd.SetGlobalVector(s_ShadowTintColorID, new Vector4(tint.r, tint.g, tint.b, bakedShadowPreserve));
            cmd.SetGlobalVector(s_LightZBufferParamsID_Main, ComputeZBufferParams(near, far));
        }

        internal static Vector4 ComputeSoftDepthOrthoParams(Camera cam) =>
            new Vector4(cam.orthographic ? 1f : 0f, cam.nearClipPlane, cam.farClipPlane, 0f);

        internal static Vector4 ComputeZBufferParams(float near, float far)
        {
            float ratio = far / near;
            float x = SystemInfo.usesReversedZBuffer ? ratio - 1f : 1f - ratio;
            float y = SystemInfo.usesReversedZBuffer ? 1f : ratio;
            return new Vector4(x, y, x / far, y / far);
        }

        internal Material GetOrCreateDeferredShadowMaterial()
        {
            var shader = ResolveDeferredShadowShader();
            if (m_DeferredShadowMaterial && m_DeferredShadowMaterial.shader != shader)
                DestroyDeferredShadowMaterial();
            if (!m_DeferredShadowMaterial && shader)
                m_DeferredShadowMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            return m_DeferredShadowMaterial;
        }

        private static void DestroyResource(Object resource)
        {
            if (!resource) return;
            if (Application.isPlaying) Destroy(resource);
            else DestroyImmediate(resource);
        }

        private void DestroyDeferredShadowMaterial()
        {
            DestroyResource(m_DeferredShadowMaterial);
            m_DeferredShadowMaterial = null;
        }

        internal bool DispatchExtractSceneDepth(CommandBuffer cmd, RenderTargetIdentifier srcDepth, TextureDimension srcDim,
            bool isMsaa, int arraySlice, RenderTargetIdentifier dstDepth2D, Vector2Int size) =>
            DispatchExtractSceneDepth(cmd, GetOrCreateDeferredShadowMaterial(), srcDepth, srcDim, isMsaa, arraySlice, dstDepth2D, size);

        internal static bool DispatchExtractSceneDepth(CommandBuffer cmd, Material deferredMat, RenderTargetIdentifier srcDepth,
            TextureDimension srcDim, bool isMsaa, int arraySlice, RenderTargetIdentifier dstDepth2D, Vector2Int size)
        {
            if (!deferredMat)
                return false;

            // Unity represents multisampled arrays as Tex2DArray with separate MSAA state.
            bool isArray = srcDim == TextureDimension.Tex2DArray;
            int pass = isMsaa ? (isArray ? 7 : 6) : (isArray ? 8 : 9);
            if (deferredMat.passCount <= pass)
                return false;

            int sourceId = isMsaa
                ? (isArray ? GaussianSplatRenderer.Props.MsaaDepthArrayTexture : GaussianSplatRenderer.Props.MsaaDepthTexture)
                : (isArray ? GaussianSplatRenderer.Props.DepthArrayTexture : GaussianSplatRenderer.Props.CameraDepthTexture);
            cmd.SetGlobalTexture(sourceId, srcDepth);
            if (isArray)
                cmd.SetGlobalInteger(GaussianSplatRenderer.Props.DepthArraySlice, Mathf.Max(0, arraySlice));
            DrawFullscreenPass(cmd, deferredMat, pass, dstDepth2D, size);
            return true;
        }

        internal bool DispatchDeferredShadowPasses(CommandBuffer cmd, Camera cam, Matrix4x4 viewMatrix, Matrix4x4 gpuProjMatrix,
            RenderTargetIdentifier splatRT, RenderTargetIdentifier depthRT, RenderTargetIdentifier shadowMaskRT,
            RenderTargetIdentifier shadowTempRT, RenderTargetIdentifier fullResShadowMaskRT, RenderTargetIdentifier targetColorRT,
            RenderTargetIdentifier cameraDepthRT, Vector2 depthRtScale, Vector2Int viewportSize, Vector2 shadowMaskScale, Vector2Int shadowMaskSize,
            bool allowMeshReceive = true, Vector2Int? targetViewportSize = null, Matrix4x4? sceneDepthProjMatrix = null)
        {
            if (!DispatchDeferredShadowMask(cmd, cam, viewMatrix, gpuProjMatrix, depthRT, shadowMaskRT, shadowTempRT,
                    fullResShadowMaskRT, depthRtScale, viewportSize, shadowMaskScale, shadowMaskSize, sceneDepthProjMatrix))
                return false;
            if (DispatchDeferredDebugView(cmd, targetColorRT, viewportSize, targetViewportSize))
                return true;
            if (allowMeshReceive)
                DispatchMeshReceiveShadow(cmd, splatRT, cameraDepthRT, targetColorRT, viewportSize);
            return false;
        }

        internal bool DispatchDeferredShadowMask(CommandBuffer cmd, Camera cam, Matrix4x4 viewMatrix, Matrix4x4 gpuProjMatrix,
            RenderTargetIdentifier depthRT, RenderTargetIdentifier shadowMaskRT, RenderTargetIdentifier shadowTempRT,
            RenderTargetIdentifier fullResShadowMaskRT, Vector2 depthRtScale, Vector2Int viewportSize, Vector2 shadowMaskScale,
            Vector2Int shadowMaskSize, Matrix4x4? sceneDepthProjMatrix = null)
        {
            var mat = GetOrCreateDeferredShadowMaterial();
            if (!mat)
            {
                GaussianSplatRenderSystem.instance.SetShadowDisabledGlobals(cmd);
                return false;
            }
            var cameraToWorld = viewMatrix.inverse;
            Vector3 pos = cameraToWorld.GetColumn(3);
            var effectiveSceneProj = sceneDepthProjMatrix ?? gpuProjMatrix;
            cmd.SetGlobalTexture(s_GaussianDepthRTID, depthRT);
            cmd.SetGlobalVector(s_GSDepthRTScaleID, new Vector4(depthRtScale.x, depthRtScale.y, viewportSize.x, viewportSize.y));
            cmd.SetGlobalVector(s_GSShadowMaskScaleID, new Vector4(shadowMaskScale.x, shadowMaskScale.y, shadowMaskSize.x, shadowMaskSize.y));
            cmd.SetGlobalMatrix(s_GSCameraInvProjID, gpuProjMatrix.inverse);
            cmd.SetGlobalMatrix(s_GSCameraToWorldID, cameraToWorld);
            cmd.SetGlobalMatrix(s_GSCameraInvVPID, (gpuProjMatrix * viewMatrix).inverse);
            cmd.SetGlobalMatrix(s_GSSceneDepthInvProjID, effectiveSceneProj.inverse);
            cmd.SetGlobalMatrix(s_GSSceneDepthInvVPID, (effectiveSceneProj * viewMatrix).inverse);
            cmd.SetGlobalVector(s_GSCameraPosID, new Vector4(pos.x, pos.y, pos.z, cam.orthographic ? 1f : 0f));
            cmd.SetGlobalVector(s_GSShadowDenoiseParamsID, new Vector4(denoiserDepthSigma, denoiserNormalPower, meshShadowStrength, 0f));
            cmd.SetGlobalInteger(s_GSDebugViewModeID, (int)debugViewMode);

            DrawFullscreenPass(cmd, mat, 0, shadowMaskRT, shadowMaskSize);
            if (enableDenoiser && debugViewMode != ShadowDebugViewMode.RawShadow)
            {
                cmd.SetGlobalTexture(s_GSShadowSourceRTID, shadowMaskRT);
                DrawFullscreenPass(cmd, mat, 1, shadowTempRT, shadowMaskSize);
                cmd.SetGlobalTexture(s_GSShadowSourceRTID, shadowTempRT);
                DrawFullscreenPass(cmd, mat, 2, shadowMaskRT, shadowMaskSize);
            }
            if (halfResShadow && shadowMaskSize != viewportSize)
            {
                cmd.SetGlobalTexture(s_GSShadowSourceRTID, shadowMaskRT);
                DrawFullscreenPass(cmd, mat, 3, fullResShadowMaskRT, viewportSize);
                cmd.SetGlobalTexture(s_ShadowMaskRTID, fullResShadowMaskRT);
            }
            else cmd.SetGlobalTexture(s_ShadowMaskRTID, shadowMaskRT);

            return true;
        }

        internal bool DispatchDeferredDebugView(CommandBuffer cmd, RenderTargetIdentifier targetColorRT, Vector2Int viewportSize,
            Vector2Int? targetViewportSize = null, int targetSlice = -1)
        {
            if (debugViewMode == ShadowDebugViewMode.None)
                return false;
            var mat = GetOrCreateDeferredShadowMaterial();
            if (!mat)
                return false;

            var finalViewport = targetViewportSize ?? viewportSize;
            cmd.SetGlobalVector(CompositeViewportId, new Vector4(finalViewport.x, finalViewport.y, viewportSize.x, viewportSize.y));
            DrawFullscreenPass(cmd, mat, 5, targetColorRT, finalViewport, targetSlice);
            cmd.SetGlobalVector(CompositeViewportId, Vector4.zero);
            return true;
        }

        internal void DispatchMeshReceiveShadow(CommandBuffer cmd, RenderTargetIdentifier splatRT,
            RenderTargetIdentifier cameraDepth2DRT, RenderTargetIdentifier targetColorRT, Vector2Int viewportSize, int targetSlice = -1)
        {
            if (!enableMeshShadowReceiving || meshShadowStrength <= 1e-4f)
                return;
            var mat = GetOrCreateDeferredShadowMaterial();
            if (!mat)
                return;

            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.GaussianSplatRT, splatRT);
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.CameraDepthTexture, cameraDepth2DRT);
            DrawFullscreenPass(cmd, mat, 4, targetColorRT, viewportSize, targetSlice);
        }

        static void DrawFullscreenPass(CommandBuffer cmd, Material material, int pass, RenderTargetIdentifier target, Vector2Int size, int slice = -1)
        {
            if (slice >= 0)
                cmd.SetRenderTarget(target, 0, CubemapFace.Unknown, slice);
            else
                cmd.SetRenderTarget(target);
            cmd.SetViewport(new Rect(0, 0, size.x, size.y));
            cmd.DrawProcedural(Matrix4x4.identity, material, pass, MeshTopology.Triangles, 3, 1);
        }

        internal int GetTemporalShadowHash()
        {
            var hash = new System.HashCode();
            hash.Add(m_BakeVersion);
            hash.Add(EffectiveLightTransform.position);
            hash.Add(GetEffectiveNearPlane());
            hash.Add(GetEffectiveFarPlane());
            hash.Add(GetEffectiveAttenuationRange());
            hash.Add(lightBrightness);
            hash.Add(shadowBrightness);
            hash.Add(shadowTintColor);
            hash.Add(bakedShadowPreserve);
            hash.Add(shadowBias);
            hash.Add(pcfFilterRadius);
            hash.Add(shadowSoftnessQuality);
            hash.Add(shadowDistanceBiasScale);
            hash.Add(shadowNormalBias);
            hash.Add(shadowVarianceBias);
            hash.Add(enablePCSS);
            hash.Add(lightRadius);
            hash.Add(enableDistanceAttenuation);
            hash.Add(attenuationSoftening);
            hash.Add(shadowFarFadeStart);
            hash.Add(enableDenoiser);
            hash.Add(denoiserDepthSigma);
            hash.Add(denoiserNormalPower);
            hash.Add(halfResShadow);
            hash.Add(pointLight ? (pointLight.color, pointLight.intensity, pointLight.useColorTemperature, pointLight.colorTemperature) : default);
            hash.Add(syncUnityLightSettings);
            hash.Add(useLinearLighting);
            return hash.ToHashCode();
        }

        static (int, int, GraphicsBuffer, GraphicsBuffer, float, float) GeometryState(GaussianSplatRenderer gs) =>
            (gs.GetInstanceID(), gs.splatCount, gs.GpuPosData, gs.GpuOtherData, gs.m_SplatScale, gs.m_OpacityScale);

        private bool HasSharedDataChanged()
        {
            if (m_TotalSplats != m_PreviousSplatCount || m_PreviousGeometry.Count != m_SplatRenderersScratch.Count ||
                !FloaterParams.Equals(m_PreviousFloaterParams))
                return true;
            for (int i = 0; i < m_PreviousGeometry.Count; i++)
                if (m_PreviousGeometry[i] != GeometryState(m_SplatRenderersScratch[i]))
                    return true;
            return false;
        }

        private static Mesh GetCasterMesh(Renderer renderer)
        {
            if (renderer is SkinnedMeshRenderer skinned) return skinned.sharedMesh;
            return renderer.TryGetComponent<MeshFilter>(out var filter) ? filter.sharedMesh : null;
        }

        private static bool IsAlphaClipped(Material material) => material &&
            (material.renderQueue >= (int)RenderQueue.AlphaTest || material.IsKeywordEnabled("_ALPHATEST_ON") ||
             (material.HasProperty("_AlphaClip") && material.GetFloat("_AlphaClip") > 0.5f) ||
             (material.HasProperty("_AlphaCutoffEnable") && material.GetFloat("_AlphaCutoffEnable") > 0.5f));

        private static bool IsDoubleSided(Material material) => material &&
            ((material.HasProperty("_Cull") && material.GetFloat("_Cull") < 0.5f) ||
             (material.HasProperty("_DoubleSidedEnable") && material.GetFloat("_DoubleSidedEnable") > 0.5f));

        private static bool TryGetFloat(MaterialPropertyBlock properties, Material material, string name, out float value)
        {
            if (properties != null && properties.HasFloat(name))
            {
                value = properties.GetFloat(name);
                return true;
            }
            if (material.HasProperty(name))
            {
                value = material.GetFloat(name);
                return true;
            }
            value = default;
            return false;
        }

        private void ResolveCutoutInputs(Renderer caster, int submeshIndex, Material material, out Texture map, out Vector4 st,
            out Vector4 cutoutParams)
        {
            MaterialPropertyBlock properties = null;
            if (caster.HasPropertyBlock())
            {
                properties = m_CasterMpbScratch ??= new MaterialPropertyBlock();
                caster.GetPropertyBlock(properties, submeshIndex);
                if (properties.isEmpty)
                    caster.GetPropertyBlock(properties);
            }

            map = Texture2D.whiteTexture;
            st = new Vector4(1f, 1f, 0f, 0f);
            foreach (var property in s_CutoutMaps)
            {
                bool materialHasMap = material.HasProperty(property.Map);
                bool blockHasMap = properties != null && properties.HasTexture(property.Map);
                if (!materialHasMap && !blockHasMap)
                    continue;

                map = blockHasMap ? properties.GetTexture(property.Map) : material.GetTexture(property.Map);
                if (properties != null && properties.HasVector(property.ST))
                    st = properties.GetVector(property.ST);
                else if (materialHasMap)
                {
                    var scale = material.GetTextureScale(property.Map);
                    var offset = material.GetTextureOffset(property.Map);
                    st = new Vector4(scale.x, scale.y, offset.x, offset.y);
                }
                break;
            }

            bool useShadowThreshold = TryGetFloat(properties, material, "_UseShadowThreshold", out float useShadowCutoff) && useShadowCutoff > 0.5f;
            if (!(useShadowThreshold && TryGetFloat(properties, material, "_AlphaCutoffShadow", out float cutoff)) &&
                !TryGetFloat(properties, material, "_Cutoff", out cutoff) &&
                !TryGetFloat(properties, material, "_AlphaCutoff", out cutoff))
                cutoff = 0.5f;
            float baseAlpha = properties != null && properties.HasColor("_BaseColor") ? properties.GetColor("_BaseColor").a
                : properties != null && properties.HasColor("_Color") ? properties.GetColor("_Color").a
                : material.HasProperty("_BaseColor") ? material.GetColor("_BaseColor").a
                : material.HasProperty("_Color") ? material.GetColor("_Color").a : 1f;
            TryGetFloat(properties, material, "_AlphaRemapMin", out float alphaRemapMin);
            if (!TryGetFloat(properties, material, "_AlphaRemapMax", out float alphaRemapMax))
                alphaRemapMax = 1f;
            cutoutParams = new Vector4(cutoff, baseAlpha, alphaRemapMin, alphaRemapMax);
        }

        private int GetSkinnedPoseHash(SkinnedMeshRenderer skinned, Mesh mesh)
        {
            // shortcut: same-mesh bone rebinds need MarkShadowsDirty until rebinds can be detected without allocations.
            if (!m_SkinnedBones.TryGetValue(skinned, out var cached) || cached.Mesh != mesh)
                m_SkinnedBones[skinned] = cached = (mesh, skinned.bones);

            var poseHash = new System.HashCode();
            var rootBone = skinned.rootBone;
            poseHash.Add(rootBone ? rootBone.localToWorldMatrix : Matrix4x4.identity);
            poseHash.Add(skinned.localBounds);
            if (cached.Bones != null)
                foreach (var bone in cached.Bones)
                    if (bone)
                        poseHash.Add(bone.localToWorldMatrix);

            int blendShapeCount = mesh.blendShapeCount;
            for (int b = 0; b < blendShapeCount; ++b)
                poseHash.Add(skinned.GetBlendShapeWeight(b));

            m_HasUntrackedDynamicMeshCasters |= (cached.Bones == null || cached.Bones.Length == 0) && blendShapeCount == 0;
            return poseHash.ToHashCode();
        }

        private void CollectLightMeshCasters(Vector3 lightPos, float far, out int stateHash)
        {
            foreach (var pair in m_SkinnedBones)
                if (!pair.Key || !pair.Value.Mesh) m_DeadSkinnedCasters.Add(pair.Key);
            foreach (var caster in m_DeadSkinnedCasters) m_SkinnedBones.Remove(caster);
            m_DeadSkinnedCasters.Clear();
            m_MeshCasterScratch.Clear();
            m_HasUntrackedDynamicMeshCasters = false;
            var lightBounds = new Bounds(lightPos, Vector3.one * (far * 2f));
            stateHash = 0;
            foreach (var caster in Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
            {
                if (!(caster is MeshRenderer or SkinnedMeshRenderer) || !caster.enabled || !caster.gameObject.activeInHierarchy ||
                    caster.shadowCastingMode == ShadowCastingMode.Off || (meshShadowCasterLayers.value & (1 << caster.gameObject.layer)) == 0 ||
                    !caster.bounds.Intersects(lightBounds)) continue;
                var mesh = GetCasterMesh(caster);
                if (!mesh) continue;
                m_MeshCasterScratch.Add(caster);
                caster.GetSharedMaterials(m_MeshMaterialScratch);
                var materialHash = new System.HashCode();
                for (int sub = 0; sub < mesh.subMeshCount; ++sub)
                {
                    var material = sub < m_MeshMaterialScratch.Count ? m_MeshMaterialScratch[sub] : null;
                    bool twoSided = caster.shadowCastingMode == ShadowCastingMode.TwoSided || IsDoubleSided(material);
                    bool alphaClip = IsAlphaClipped(material);
                    materialHash.Add(System.HashCode.Combine(material ? material.GetInstanceID() : 0,
                        material ? material.shader : null, material ? material.renderQueue : 0, twoSided, alphaClip));
                    if (alphaClip)
                    {
                        ResolveCutoutInputs(caster, sub, material, out var map, out var st, out var cutoutParams);
                        materialHash.Add(System.HashCode.Combine(map ? map.GetInstanceID() : 0, map ? map.updateCount : 0u, st, cutoutParams));
                    }
                }
                int casterId = caster.GetInstanceID();
                int poseHash = caster is SkinnedMeshRenderer skinned ? GetSkinnedPoseHash(skinned, mesh) : 0;
                // Unsorted scene queries can return static casters in a different order.
                stateHash = unchecked(stateHash + System.HashCode.Combine(casterId, caster.transform.localToWorldMatrix,
                    caster.bounds, caster.shadowCastingMode, mesh.GetInstanceID(), mesh.subMeshCount, poseHash, materialHash.ToHashCode()));
            }
        }

        private bool HasLightViewChanged()
        {
            if (enableMeshShadowCasting)
            {
                CollectLightMeshCasters(EffectiveLightTransform.position, GetEffectiveFarPlane(), out m_MeshCasterHash);
                bool hasSplatOnlyCopy = EffectiveShadowBackendMode == ShadowBackendMode.QuantileTransmittance ? m_QtsmHasMeshDepth : m_SplatOnlyShadowCubemapRT && m_SplatOnlyShadowCubemapRT.IsCreated();
                bool needSplatOnlyCopy = m_MeshCasterScratch.Count > 0 && (EffectiveShadowBackendMode == ShadowBackendMode.StochasticDepth || ResolveMeshShadowCasterShader());
                var bakedShader = m_MeshShadowCasterMaterial ? m_MeshShadowCasterMaterial.shader : null;
                if (m_PreviousMeshCasterHash != m_MeshCasterHash || needSplatOnlyCopy != hasSplatOnlyCopy ||
                    (m_MeshCasterScratch.Count > 0 && ResolveMeshShadowCasterShader() != bakedShader))
                    return true;
            }
            if (HasSharedDataChanged()) return true;
            for (int i = 0; i < m_PreviousMatrices.Count; i++)
                if (!m_PreviousMatrices[i].Equals(m_SplatRenderersScratch[i].transform.localToWorldMatrix))
                    return true;
            return !CasterParams.Equals(m_PreviousCasterParams) ||
                   enableMeshShadowCasting != m_PreviousMeshCasting || meshShadowCasterLayers.value != m_PreviousCasterLayers.value ||
                   m_PreviousLightPosition != EffectiveLightTransform.position ||
                   m_PreviousBackend != EffectiveShadowBackendMode || m_PreviousResolution != EffectiveResolution ||
                   m_PreviousNear != GetEffectiveNearPlane() ||
                   m_PreviousFar != GetEffectiveFarPlane() ||
                   m_PreviousAlpha != shadowAlphaCutoff ||
                   (EffectiveShadowBackendMode == ShadowBackendMode.StochasticDepth &&
                    (m_ShadowCasterMaterial == null || m_ShadowCasterMaterial.shader != ResolveShadowCasterShader()));
        }

        private void UpdatePreviousSettings(bool castMeshes)
        {
            m_PreviousLightPosition = EffectiveLightTransform.position;
            m_PreviousBackend = EffectiveShadowBackendMode;
            m_PreviousResolution = EffectiveResolution;
            m_PreviousNear = GetEffectiveNearPlane();
            m_PreviousFar = GetEffectiveFarPlane();
            m_PreviousCasterParams = CasterParams;
            m_PreviousFloaterParams = FloaterParams;
            m_PreviousMeshCasterHash = m_MeshCasterHash;
            m_PreviousMeshCasting = castMeshes;
            m_PreviousCasterLayers = meshShadowCasterLayers;
            m_PreviousAlpha = shadowAlphaCutoff;
            m_PreviousSplatCount = m_TotalSplats;
            m_PreviousGeometry.Clear();
            m_PreviousMatrices.Clear();
            foreach (var gs in m_SplatRenderersScratch)
            {
                m_PreviousGeometry.Add(GeometryState(gs));
                m_PreviousMatrices.Add(gs.transform.localToWorldMatrix);
            }
        }

        private void EnsureShadowCasterMaterial()
        {
            var shader = ResolveShadowCasterShader();
            if (!shader) {
                Debug.LogError($"[{nameof(GaussianSplatShadowRenderer)}] ShadowCasterShader가 할당되지 않았습니다.", this);
                enabled = false; // 또는 적절한 예외 처리
                return;
            }
            if (!m_ShadowCasterMaterial || m_ShadowCasterMaterial.shader != shader)
            {
                DestroyResource(m_ShadowCasterMaterial);
                m_ShadowCasterMaterial = new Material(shader) {
                    name = $"ShadowCasterSplat_Mat_{gameObject.GetInstanceID()}",
                    hideFlags = HideFlags.HideAndDontSave // 씬에 저장되지 않도록
                };
            }
        }

        private void EnsureGpuResourcesForCompute(bool quantile)
        {
            int splatCount = m_TotalSplats;
            if (splatCount == 0) return;

            if (!quantile && (m_LightViewDataBuffer == null || !m_LightViewDataBuffer.IsValid() || m_LightViewDataBuffer.count != splatCount))
            {
                CleanupLightViewBuffer();
                m_LightViewDataBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, splatCount, kLightViewDataStride) { name = "LightViewDataBuffer_GSSR" };
            }

            if (m_SharedLightDataBuffer == null || !m_SharedLightDataBuffer.IsValid() || m_SharedLightDataBuffer.count != splatCount)
            {
                CleanupSharedLightBuffer();
                m_SharedLightDataBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, splatCount, kSharedLightDataStride) { name = "SharedLightDataBuffer_GSSR" };
                m_SharedDataDirty = true;
            }

            if (!quantile && (m_LightIndirectArgsBuffer == null || !m_LightIndirectArgsBuffer.IsValid()))
            {
                m_LightIndirectArgsBuffer?.Dispose();
                m_LightIndirectArgsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Structured, 5, sizeof(uint))
                    { name = "LightIndirectArgs_GSSR" };
            }
        }

        // UNITY_MATRIX_V 대체
        // Camera.worldToCameraMatrix는 카메라의 전방이 -Z축이 되는 OpenGL 표준 규칙을 따름
        // https://discussions.unity.com/t/unity-custom-camera-view-matrix-in-shader/533800/5
        private Matrix4x4 GetLightViewMatrixForFace(CubemapFace face)
        {
            if (!HasValidLightSource) return Matrix4x4.identity;
            Vector3 right, up, forward;

            // Unity 큐브맵 렌더링 표준 좌표계 기준
            switch (face)
            {
                case CubemapFace.PositiveX: // +X
                    forward = Vector3.right;
                    up      = Vector3.down;
                    right   = Vector3.back;
                    break;
                case CubemapFace.NegativeX: // -X
                    forward = Vector3.left;
                    up      = Vector3.down;
                    right   = Vector3.forward;
                    break;
                case CubemapFace.PositiveY: // +Y
                    forward = Vector3.up;
                    up      = Vector3.forward;
                    right   = Vector3.right;
                    break;
                case CubemapFace.NegativeY: // -Y
                    forward = Vector3.down;
                    up      = Vector3.back;
                    right   = Vector3.right;
                    break;
                case CubemapFace.PositiveZ: // +Z
                    forward = Vector3.forward;
                    up      = Vector3.down;
                    right   = Vector3.right;
                    break;
                case CubemapFace.NegativeZ: // -Z
                    forward = Vector3.back;
                    up      = Vector3.down;
                    right   = Vector3.left;
                    break;
                default:
                    return Matrix4x4.identity;
            }

            // UNITY_MATRIX_V와 동일한 구조의 View Matrix를 직접 계산
            Vector3 pos = EffectiveLightTransform.position;
            Matrix4x4 matrix = new Matrix4x4();

            // Rotation part (좌표축 변환)
            // m20 : Unity/OpenGL은 -Z를 바라보므로 forward에 - 붙임
            matrix.m00 = right.x;    matrix.m01 = right.y;    matrix.m02 = right.z;
            matrix.m10 = up.x;       matrix.m11 = up.y;       matrix.m12 = up.z;
            matrix.m20 = -forward.x; matrix.m21 = -forward.y; matrix.m22 = -forward.z;

            // Translation part (원점 이동)
            matrix.m03 = -Vector3.Dot(right, pos);
            matrix.m13 = -Vector3.Dot(up, pos);
            matrix.m23 = Vector3.Dot(forward, pos); // -(-forward.dot(pos)) 이므로 +가 됨

            matrix.m33 = 1.0f;

            return matrix;
        }

        private void CleanupResources()
        {
            DestroyDeferredShadowMaterial();
            DestroyResource(m_MeshShadowCasterMaterial);
            m_MeshShadowCasterMaterial = null;
            m_SplatRenderersScratch.Clear();
            m_PreviousGeometry.Clear();
            m_PreviousMatrices.Clear();
            m_MeshCasterScratch.Clear();
            m_MeshMaterialScratch.Clear();
            m_SkinnedBones.Clear();
            ReleaseQtsmResources();
            CleanupShadowCubemap();
            CleanupTransientBuffers();

            DestroyResource(m_ShadowCasterMaterial);
            m_ShadowCasterMaterial = null;
        }

        internal Texture GetSplatOnlyShadowCubemap(RenderTexture combinedCubemap) =>
            enableMeshShadowCasting && m_SplatOnlyShadowCubemapRT && m_SplatOnlyShadowCubemapRT.IsCreated()
                ? m_SplatOnlyShadowCubemapRT : combinedCubemap;

        private void ReleaseSplatOnlyCubemap() => ReleaseTexture(ref m_SplatOnlyShadowCubemapRT);

        private void CleanupShadowCubemap()
        {
            ReleaseSplatOnlyCubemap();
            ReleaseTexture(ref m_ShadowCubemapRT);
            m_ShadowMapValid = false;
        }
        internal RenderTexture GetOrCreateShadowCubemap()
        {
            var desc = GetShadowFaceDescriptor();
            bool needsRecreate = m_ShadowCubemapRT == null ||
                                 !m_ShadowCubemapRT.IsCreated() ||
                                 m_ShadowCubemapRT.width != desc.width ||
                                 m_ShadowCubemapRT.height != desc.height ||
                                 m_ShadowCubemapRT.graphicsFormat != desc.graphicsFormat ||
                                 m_ShadowCubemapRT.depthStencilFormat != desc.depthStencilFormat;
            if (needsRecreate)
            {
                CleanupShadowCubemap();
                m_ShadowCubemapRT = new RenderTexture(desc)
                {
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                    name = $"ShadowCubemap_{gameObject.GetInstanceID()}",
                    hideFlags = HideFlags.HideAndDontSave
                };
                if (!m_ShadowCubemapRT.Create())
                {
                    Debug.LogError($"[{nameof(GaussianSplatShadowRenderer)}] 큐브맵 RenderTexture 생성에 실패했습니다.", this);
                    CleanupShadowCubemap();
                    return null;
                }
                m_ShadowMapValid = false;
            }
            return m_ShadowCubemapRT;
        }
        internal bool HasValidShadowMap => m_ShadowMapValid && m_PreviousBackend == EffectiveShadowBackendMode &&
            (m_PreviousBackend == ShadowBackendMode.QuantileTransmittance
                ? m_QtsmCrossingsRT && m_QtsmCrossingsRT.IsCreated() && m_QtsmMetaRT && m_QtsmMetaRT.IsCreated() &&
                    (!m_QtsmHasMeshDepth || (m_QtsmMeshDepthRT && m_QtsmMeshDepthRT.IsCreated()))
                : m_ShadowCubemapRT && m_ShadowCubemapRT.IsCreated());

        private void CleanupTransientBuffers()
        {
            ReleaseQtsmBuffers();
            m_ShadowMpb?.Clear();
            CleanupLightViewBuffer();
            CleanupSharedLightBuffer();
            m_LightIndirectArgsBuffer?.Dispose();
            m_LightIndirectArgsBuffer = null;
            m_SharedDataDirty = true;
        }

        private void CleanupLightViewBuffer()
        {
            m_LightViewDataBuffer?.Dispose();
            m_LightViewDataBuffer = null;
        }

        private void CleanupSharedLightBuffer()
        {
            m_SharedLightDataBuffer?.Dispose();
            m_SharedLightDataBuffer = null;
        }

#if UNITY_EDITOR
        private void OnDrawGizmos()
        {
            if (!showShadowGizmos || !HasValidLightSource)
                return;

            var lightTr = EffectiveLightTransform;
            var activeGo = UnityEditor.Selection.activeGameObject;
            bool isSelected = activeGo == gameObject || (lightTr != null && activeGo == lightTr.gameObject);
            if (!isSelected)
                return;

            Vector3 pos = lightTr.position;
            float near = GetEffectiveNearPlane();
            float far = GetEffectiveFarPlane();

            Color prevColor = Gizmos.color;
            Matrix4x4 prevMatrix = Gizmos.matrix;
            Gizmos.matrix = Matrix4x4.identity;

            // Light center marker
            Color lightTint = (pointLight != null && syncUnityLightSettings) ? pointLight.color : Color.yellow;
            lightTint.a = 0.9f;
            Gizmos.color = lightTint;
            Gizmos.DrawWireSphere(pos, Mathf.Min(0.15f, near * 0.25f));

            // Cubemap axis indicators (+X red, +Y green, +Z blue)
            float axisLen = Mathf.Max(0.25f, near * 0.6f);
            Gizmos.color = new Color(1.0f, 0.3f, 0.3f, 0.85f);
            Gizmos.DrawLine(pos, pos + Vector3.right * axisLen);
            Gizmos.color = new Color(0.3f, 1.0f, 0.3f, 0.85f);
            Gizmos.DrawLine(pos, pos + Vector3.up * axisLen);
            Gizmos.color = new Color(0.3f, 0.6f, 1.0f, 0.85f);
            Gizmos.DrawLine(pos, pos + Vector3.forward * axisLen);

            // Exact L-infinity cubemap Near/Far clip bounds
            Gizmos.color = new Color(0.2f, 0.9f, 1.0f, 0.75f);
            Gizmos.DrawWireCube(pos, Vector3.one * (near * 2.0f));

            Gizmos.color = new Color(1.0f, 0.85f, 0.2f, 0.35f);
            Gizmos.DrawWireCube(pos, Vector3.one * (far * 2.0f));

            // Spherical L2 distance attenuation range
            if (enableDistanceAttenuation)
            {
                float attenRange = GetEffectiveAttenuationRange();
                Gizmos.color = new Color(1.0f, 0.55f, 0.15f, 0.6f);
                Gizmos.DrawWireSphere(pos, attenRange);
            }

            Gizmos.matrix = prevMatrix;
            Gizmos.color = prevColor;
        }
#endif
    }
}
