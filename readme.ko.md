<div align="center">

# Unity Gaussian Splatting — 점 광원 그림자

[English](./readme.md) · **한국어**

![Unity 6](https://img.shields.io/badge/Unity-6000.0.81f1-black?logo=unity)
![Render Pipelines](https://img.shields.io/badge/Pipelines-URP%2017%20%7C%20HDRP%2014%20%26%2017%20%7C%20BiRP-blue)
![Graphics APIs](https://img.shields.io/badge/APIs-D3D12%20%7C%20Vulkan-orange)
![License](https://img.shields.io/badge/License-MIT-green)

[aras-p/UnityGaussianSplatting](https://github.com/aras-p/UnityGaussianSplatting) v2.0.0 기반으로 결정론적 볼류메트릭 점 광원 그림자(QTSM)와 Unity 메시 양방향 그림자를 추가한 포크입니다.

![Unity 6 URP 양방향 QTSM 점 광원 그림자](./docs/Images/qtsm_hero.jpg)
*Unity 6 URP에서 단일 Compute Tile QTSM 베이크로 3DGS 조각상 3개(447,294 스플랫)와 Unity 메시가 서로 그림자를 주고받는 모습.*

</div>

---

## 시각 비교

### 최종 렌더링 (Sorted Blended)

| 그림자 꺼짐 (Shadow Off) | 기존 Stochastic Depth | Compute Tile QTSM (기본값) |
| :---: | :---: | :---: |
| ![그림자 꺼짐](./docs/Images/compare_shadow_off.jpg) | ![기존 Stochastic Depth](./docs/Images/compare_stochastic.jpg) | ![Compute Tile QTSM](./docs/Images/qtsm_hero.jpg) |

### 그림자 마스크 (볼류메트릭 투과율)

| 기존 Stochastic Depth 마스크 (이진 0/1) | Compute Tile QTSM 마스크 (4-분위수 볼류메트릭) |
| :---: | :---: |
| ![기존 Stochastic Depth 마스크](./docs/Images/mask_stochastic.jpg) | ![Compute Tile QTSM 마스크](./docs/Images/mask_qtsm.jpg) |

---

## 주요 기능

- **타일 기반 QTSM (기본 백엔드):** `ShadowBackendMode.QuantileTransmittance`는 [GaussianQuantileShadow.compute](./package/Shaders/Resources/GaussianQuantileShadow.compute)에서 웨이브 연산 없이 셰이더 모델 5.0으로 스플랫을 8×8 타일에 분류합니다. 각 픽셀은 16개 적응형 깊이 구간에 Q16.16 고정소수점 Beer–Lambert 광학 깊이를 순서 무관하게 누적하고, τ = 0.02, 0.10, 0.35, 1.40에 도달하는 4개 깊이를 6-슬라이스 `RGBAHalf` `Texture2DArray`(`RGBAFloat` 폴백)에 저장한 뒤 2×2 이중선형 보간으로 샘플링합니다. 대규모 씬(250만 스플랫 초과)에서는 타일 한도(1,024 / 512 / 256)와 512×512 해상도 상한을 자동 적용해 GPU TDR을 방지합니다. 기존 `StochasticDepth` 백엔드도 인스펙터에서 선택할 수 있습니다.
- **Sorted Blended 및 Stochastic + Temporal:** **Sorted Blended**는 3×3 양방향 깊이 평활화, 3×3 가중 평면 피팅 법선, 저알파 번짐 마스킹, 광원 방향 깊이 분산 바이어스를 적용해 시간 필터 없이 깔끔한 경계를 만듭니다. **Stochastic + Temporal**은 선형 공간에서 음영을 계산한 뒤 이전 프레임을 재투영하며 필요 시 전용 `D32_SFloat` 깊이 타깃을 사용합니다.
- **Unity 메시 양방향 그림자:** QTSM을 한 번 구울 때 [ShadowCasterMesh.shader](./package/Shaders/Resources/ShadowCasterMesh.shader)의 패스 4–7(불투명, 컷아웃, 양면, 스킨드 메시, HDRP Lit 알파 컷오프·리매핑)로 메시의 선형 깊이 배열(`R32_SFloat`)을 함께 기록합니다. `enableMeshShadowReceiving`을 켜면 메시 패스가 [`SampleGaussianSplatOnlyPointShadow`](./package/Shaders/Resources/GaussianShadowCommon.hlsl)로 스플랫 투과율만 샘플링해 메시 자체 그림자를 방지하며, MSAA 최근접 깊이 리졸브와 XR 싱글패스/멀티패스를 지원합니다.
- **디퍼드 그림자 처리·디노이저·디버그 뷰:** 수신면 기울기 바이어스, IGN 회전 푸아송 PCF, 선택적 `1 − T` 가중 PCSS, à-trous 양방향 디노이저, 절반 해상도 양방향 업샘플링, 색조·베이크 보존·원거리 페이드([GaussianDeferredShadow.shader](./package/Shaders/Resources/GaussianDeferredShadow.shader)) 및 `Depth`, `Normal`, `DepthVariance`, `RawShadow`, `DenoisedShadow` 디버그 뷰를 제공합니다.

---

## 성능 측정 및 지원 환경

**Unity `6000.0.81f1` URP** 실측 (`1920×1080`, NVIDIA GeForce RTX 3080, 조각상 3개 총 447,294 스플랫 + Plane + Capsule, GPU 동기화 기준 중앙값):

| 구성 | D3D12 | Vulkan | Shadow RT VRAM |
| --- | ---: | ---: | ---: |
| Sorted Blended / QTSM 1024 (정적 캐시) | `12.22 ms` (`81.8 FPS`) | `12.22 ms` (`81.8 FPS`) | `149.5 MB` |
| Sorted Blended / QTSM 1024 (매 프레임 동적 베이크) | `17.40 ms` (`57.5 FPS`) | `15.36 ms` (`65.1 FPS`) | `151.4 MB` |
| Sorted Blended / QTSM 512 (매 프레임 동적 베이크) | `14.28 ms` (`70.0 FPS`) | `13.99 ms` (`71.5 FPS`) | `52.4 MB` |
| Stochastic + Temporal / QTSM 1024 (정적 캐시) | — | `4.22 ms` (`237.0 FPS`) | `149.5 MB` |
| Stochastic + Temporal / QTSM 1024 (매 프레임 동적 베이크) | `11.44 ms` (`87.4 FPS`) | `8.90 ms` (`112.4 FPS`) | `151.4 MB` |
| Stochastic + Temporal / QTSM 512 (매 프레임 동적 베이크) | `7.78 ms` (`128.6 FPS`) | `7.37 ms` (`135.6 FPS`) | `52.4 MB` |

### 렌더 파이프라인별 비교 (D3D12, QTSM 1024)

동일 씬 (`1920×1080`, RTX 3080, D3D12, 447,294 스플랫, 양방향 메시 그림자 및 디노이저 활성):

| 렌더 파이프라인 | Sorted Blended (정적 캐시) | Sorted Blended (동적 베이크) | Stochastic + Temporal (동적 베이크) |
| --- | ---: | ---: | ---: |
| **BiRP** | `11.24 ms` (`89.0 FPS`) | `17.57 ms` (`56.9 FPS`) | `10.54 ms` (`94.9 FPS`) |
| **URP 17** | `12.79 ms` (`78.2 FPS`) | `18.16 ms` (`55.1 FPS`) | `11.81 ms` (`84.7 FPS`) |
| **HDRP 17** | `17.97 ms` (`55.7 FPS`) | `26.42 ms` (`37.8 FPS`) | `25.24 ms` (`39.6 FPS`) |

- **렌더 파이프라인:** Unity `6000.0.81f1`의 **URP 17**, **HDRP 17**, **빌트인 렌더 파이프라인(BiRP)**에서 메시와 스플랫이 서로 그림자를 주고받는 Compute Tile QTSM 점 광원 그림자를 지원합니다. BiRP는 Direct3D 12에서 검증했습니다. **HDRP 14**도 지원합니다.
- **그래픽스 API:** **Direct3D 12**와 **Vulkan**에서 동일한 렌더링 품질과 타일 오버플로 `0`을 검증했습니다. [GaussianQuantileShadow.compute](./package/Shaders/Resources/GaussianQuantileShadow.compute) 자체는 웨이브 연산 없는 Shader Model 5.0이지만, 업스트림 v2.0.0 스플랫 렌더러(`GaussianSplatUtilities.compute` / `DeviceRadixSort.hlsl`)가 SM 6.0 웨이브 연산(`wavebasic` / `waveballot`)을 요구하므로 전체 스플랫 렌더링에는 **D3D12, Vulkan 또는 Metal**이 필요합니다 (Direct3D 11 및 OpenGL Core에서는 스플랫이 출력되지 않습니다).

---

## 빠른 시작

1. 바이너리 3DGS `.ply` 또는 `.spz` 파일을 `Assets/StreamingAssets`에 넣습니다. 게임 오브젝트에 `GaussianSplatRenderer`를 추가하고 파일을 **PLY / SPZ** 필드로 끌어다 놓습니다.
2. *(선택)* 투명도 처리 방식을 바꾸려면 `GaussianSplatRenderingOptions`를 추가해 **Sorted Blended** 또는 **Stochastic + Temporal**을 선택합니다.
3. 씬에 `GaussianSplatShadowRenderer`를 하나 추가하고 `pointLight`에 Unity **Point Light**를 할당합니다. 활성 스플랫 렌더러는 자동으로 수집됩니다.
4. **URP:** 렌더러에 `GaussianSplatURPFeature`를 추가합니다. **HDRP:** Custom Pass Volume에 `GaussianSplatHDRPPass`를 추가하고 Injection Point를 **BeforeTransparent**로 설정합니다. **BiRP**에서는 카메라가 스플랫 렌더링 패스를 자동으로 실행합니다.

<details>
<summary><strong>주요 인스펙터 기본값 (<code>GaussianSplatShadowRenderer</code>)</strong></summary>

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

</details>

---

## 크레딧 및 라이선스

- [aras-p/UnityGaussianSplatting](https://github.com/aras-p/UnityGaussianSplatting) v2.0.0 (MIT License) 기반입니다.
- 이 포크에 추가된 그림자 파이프라인 코드는 **MIT License**를 따릅니다. 단, `.ply` 에셋 생성에 사용하는 원본 [3D Gaussian Splatting](https://github.com/graphdeco-inria/gaussian-splatting) 학습 코드의 라이선스 조건은 별도로 확인해야 합니다.
