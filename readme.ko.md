[English](./readme.md)

# Unity Gaussian Splatting 점 광원 그림자

[aras-p/UnityGaussianSplatting](https://github.com/aras-p/UnityGaussianSplatting) v2.0.0을 기반으로 점 광원의 빛이 스플랫을 통과하며 감쇠하는 과정을 결정론적으로 계산하며, 스플랫과 Unity 메시가 서로 그림자를 드리울 수 있습니다.
분위수 투과율 그림자 맵(QTSM)을 사용하는 전체 디퍼드 그림자 경로는 URP와 HDRP에서 동작하며, Unity `6000.0.81f1`의 URP 17과 HDRP 17에서 검증했습니다.
HDRP 14도 지원하며, 빌트인 렌더 파이프라인(BiRP)에서는 전역 셰이더 변수로 그림자를 끄고 스플랫을 렌더링합니다.

![Unity 6 URP 양방향 QTSM 점 광원 그림자](./docs/Images/qtsm_hero.jpg)

## 빠른 시작

1. 바이너리 3DGS `.ply` 또는 `.spz` 파일을 `Assets/StreamingAssets`에 넣습니다. 게임 오브젝트에 `GaussianSplatRenderer`를 추가하고 파일을 **PLY / SPZ** 필드로 끌어다 놓습니다.
2. 투명도 처리 방식을 선택하려면 `GaussianSplatRenderingOptions`를 추가하고 **Sorted Blended** 또는 **Stochastic + Temporal**을 선택합니다.
3. 씬에 `GaussianSplatShadowRenderer`를 하나 추가하고 `pointLight`에 Unity **Point Light**를 할당합니다. 이 컴포넌트가 씬의 활성 스플랫 렌더러를 모두 수집합니다.
4. URP에서는 렌더러에 `GaussianSplatURPFeature`를 추가합니다. HDRP에서는 Custom Pass Volume에 `GaussianSplatHDRPPass`를 추가하고 Injection Point를 **BeforeTransparent**로 설정합니다.

## 주요 기능

### 타일 기반 QTSM

- 기본 백엔드 `ShadowBackendMode.QuantileTransmittance`는 [GaussianQuantileShadow.compute](./package/Shaders/Resources/GaussianQuantileShadow.compute)에서 스플랫을 8×8 타일로 분류합니다. 셰이더 모델 5.0에서 웨이브 연산 없이 실행됩니다.
- 각 픽셀에서 깊이 범위를 16개 적응형 구간으로 나누고 Beer–Lambert 법칙에 따른 광학 깊이를 누적합니다. Q16.16 고정소수점으로 더하므로 스플랫 순서가 달라져도 합은 같습니다.
- 광학 깊이가 τ = 0.02, 0.10, 0.35, 1.40에 도달하는 위치를 슬라이스 6개의 `RGBAHalf` `Texture2DArray`에 기록합니다. 필요하면 `RGBAFloat`를 사용하며, 샘플링 시 2×2 텍셀의 투과율을 이중선형 보간합니다.
- 타일당 스플랫 수는 전체 100만 개 이하에서 1,024개, 100만 개 초과 250만 개 이하에서 512개, 250만 개 초과에서 256개로 제한합니다. 전체 스플랫이 250만 개를 넘거나 `RGBAFloat`를 쓰면 면당 최대 해상도는 512×512입니다.
- 기존 깊이 기반 백엔드를 사용하려면 인스펙터에서 `StochasticDepth`를 선택합니다.

![Shadow Off vs Legacy Stochastic Depth vs Compute Tile QTSM 비교](./docs/Images/qtsm_render_comparison.jpg)

![기존 Stochastic Depth 마스크 vs Compute Tile QTSM 볼류메트릭 마스크 비교](./docs/Images/qtsm_mask_comparison.jpg)

### Sorted Blended와 Stochastic + Temporal

- **Sorted Blended**는 3×3 양방향 필터로 그림자를 받는 표면의 깊이를 평활화하고, 3×3 이웃에 가중 평면을 맞춰 스플랫 법선을 구합니다. 알파가 낮은 영역의 번짐을 마스킹하고 광원 방향에 따른 깊이 분산 바이어스를 적용해 시간 필터 없이 경계 잡음을 줄입니다.
- **Stochastic + Temporal**은 선형 공간에서 조명을 계산한 뒤 이전 프레임을 재투영합니다. 필요할 때 전용 `D32_SFloat` 깊이 타깃을 사용합니다.

### Unity 메시와 스플랫 사이의 그림자

- **메시가 스플랫에 드리우는 그림자.** QTSM을 한 번 구울 때 메시의 선형 깊이도 `R32_SFloat` 배열에 기록합니다. [ShadowCasterMesh.shader](./package/Shaders/Resources/ShadowCasterMesh.shader)의 패스 4–7은 불투명·컷아웃 메시와 각각의 양면 변형을 처리합니다. 스킨드 메시와 HDRP Lit의 알파 컷오프 및 리매핑도 지원합니다.
- **스플랫이 메시에 드리우는 그림자.** `enableMeshShadowReceiving`을 켜면 메시 패스가 [`SampleGaussianSplatOnlyPointShadow`](./package/Shaders/Resources/GaussianShadowCommon.hlsl)로 스플랫 투과율만 읽어 메시 자체 그림자가 생기지 않습니다. MSAA에서는 가장 가까운 깊이 샘플을 사용하며, XR 싱글패스와 멀티패스를 지원합니다.

### 디퍼드 그림자 처리와 디버그 뷰

- 그림자를 받는 표면의 기울기에 따른 바이어스와 인터리브 그래디언트 노이즈(IGN)로 회전한 푸아송 PCF 샘플을 사용합니다. PCSS를 켜면 빛을 가리는 샘플의 가중치는 불투명도(`1 − T`, `T`는 투과율)로 계산합니다.
- [GaussianDeferredShadow.shader](./package/Shaders/Resources/GaussianDeferredShadow.shader)는 선택적으로 à-trous 양방향 필터로 잡음을 줄이고, 절반 해상도의 그림자를 양방향 업샘플링합니다. 합성할 때 그림자 색조, 베이크된 그림자 보존량, 원거리 페이드를 조절할 수 있습니다.
- `debugViewMode`에서 `Depth`, `Normal`, `DepthVariance`, `RawShadow`, `DenoisedShadow`를 선택해 각 결과를 확인할 수 있습니다.

## 주요 인스펙터 기본값

새 [GaussianSplatShadowRenderer](./package/Runtime/GaussianSplatShadowRenderer.cs) 컴포넌트의 기본값입니다.

| 설정 | 기본값 |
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

## 성능 측정

Unity `6000.0.81f1` URP (`1920×1080`, NVIDIA GeForce RTX 3080, 조각상 3개 총 447,294 스플랫 + Plane + Capsule, GPU 동기화 기준 중앙값):

| 구성 | D3D12 | Vulkan | Shadow RT VRAM |
| --- | ---: | ---: | ---: |
| Sorted Blended / QTSM 1024 (정적 캐시) | `12.22 ms` (`81.8 FPS`) | `12.22 ms` (`81.8 FPS`) | `149.5 MB` |
| Sorted Blended / QTSM 1024 (매 프레임 동적 베이크) | `17.40 ms` (`57.5 FPS`) | `15.36 ms` (`65.1 FPS`) | `151.4 MB` |
| Sorted Blended / QTSM 512 (매 프레임 동적 베이크) | `14.28 ms` (`70.0 FPS`) | `13.99 ms` (`71.5 FPS`) | `52.4 MB` |
| Stochastic + Temporal / QTSM 1024 (정적 캐시) | — | `4.22 ms` (`237.0 FPS`) | `149.5 MB` |
| Stochastic + Temporal / QTSM 1024 (매 프레임 동적 베이크) | `11.44 ms` (`87.4 FPS`) | `8.90 ms` (`112.4 FPS`) | `151.4 MB` |
| Stochastic + Temporal / QTSM 512 (매 프레임 동적 베이크) | `7.78 ms` (`128.6 FPS`) | `7.37 ms` (`135.6 FPS`) | `52.4 MB` |

> **그래픽스 API:** **Direct3D 12**와 **Vulkan**에서 동일한 렌더링 품질과 타일 오버플로 `0`을 검증했습니다. [GaussianQuantileShadow.compute](./package/Shaders/Resources/GaussianQuantileShadow.compute) 자체는 웨이브 연산 없는 Shader Model 5.0이지만, 업스트림 v2.0.0 스플랫 렌더러(`GaussianSplatUtilities.compute` / `DeviceRadixSort.hlsl`)가 SM 6.0 웨이브 연산(`wavebasic` / `waveballot`)을 요구하므로 전체 스플랫 렌더링에는 **D3D12, Vulkan 또는 Metal**이 필요합니다 (Direct3D 11 및 OpenGL Core에서는 스플랫이 출력되지 않습니다).
