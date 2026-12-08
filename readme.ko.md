[English](./readme.md)

# Unity Gaussian Splatting 포인트 라이트 그림자

UnityGaussianSplatting v2.0.0을 기반으로 Unity 6의 URP 17, HDRP 14/17, 빌트인 렌더 파이프라인(BiRP)을 지원합니다. 바이너리 3DGS `.ply` 또는 `.spz`(v1~v4) 파일을 `Assets/StreamingAssets`에 넣고 `GaussianSplatRenderer`의 **PLY / SPZ** 필드로 끌어오면 파일을 직접 읽습니다. 업스트림 v2에서는 내장 스플랫 편집기와 `GaussianCutout`이 제거됐습니다. Unity 6000.0.81f1에서 URP와 HDRP 지원을 확인했습니다.

`GaussianSplatRenderingOptions`에서 여러 오브젝트의 스플랫을 함께 정렬하는 **Sorted Blended** 모드나 시간 재투영을 사용하는 확률적 투명도 모드를 선택합니다. [package/Shaders/Resources/](./package/Shaders/Resources/)의 셰이더는 `Resources.Load`로 불러오므로 수동 할당이나 빌드 시 셰이더 제거를 방지하는 별도 프로세서가 필요 없습니다.

## 포인트 라이트 그림자 설정

게임 오브젝트 하나에 `GaussianSplatShadowRenderer`를 추가하고 `pointLight`에 포인트 라이트를 지정합니다. 이 컴포넌트는 씬에서 활성화된 모든 `GaussianSplatRenderer`의 그림자를 포인트 라이트의 여섯 면에 그리므로 별도 오브젝트에 두어도 됩니다. URP에서는 렌더러에 `GaussianSplatURPFeature`를 추가합니다. HDRP에서는 Custom Pass Volume에 `GaussianSplatHDRPPass`를 추가하고 Injection Point를 **BeforeTransparent**로 설정합니다. **AfterPostProcess**에서는 메시가 스플랫 그림자를 받을 수 없습니다.

1. **그림자 백엔드.** 인스펙터 기본값은 `ShadowBackendMode.QuantileTransmittance`입니다. `GaussianQuantileShadow.compute`는 웨이브 연산 없이 SM5.0에서 스플랫을 8×8 타일로 나눕니다. 적응형 깊이 구간 16개에 Beer–Lambert 광학 깊이를 Q16.16 고정소수점으로 순서에 관계없이 누적합니다. 누적 광학 깊이가 0.02, 0.10, 0.35, 1.40에 도달하는 깊이를 6슬라이스 `RGBAHalf` `Texture2DArray`에 기록하며, 해당 포맷을 지원하지 않으면 `RGBAFloat`를 사용합니다. Sorted Blended에서는 시간 필터 없이도 풀이나 잎 같은 반투명 스플랫의 확률적 점 노이즈를 없애고 자기 그림자 얼룩을 줄입니다. 기존 방식은 인스펙터에서 `StochasticDepth`를 선택하세요.
2. **카메라 G 버퍼.** Sorted 모드는 두 렌더 타깃에 동시에 기록합니다. `receiverDepthAlphaCutoff`와 `receiverDepthAlphaPower`로 수광면 깊이에 알파 가중치를 연속적으로 적용해 희미한 전경 스플랫이 배경 그림자에 구멍을 내는 현상을 줄입니다. Stochastic + Temporal 모드는 시간 누적 전에 선형 공간에서 음영을 계산하고 필요할 때 전용 `D32_SFloat` 깊이 타깃을 사용합니다.
3. **디퍼드 그림자 처리.** [GaussianDeferredShadow.shader](./package/Shaders/Resources/GaussianDeferredShadow.shader)는 표면 법선을 복원하고 수광면, 깊이 분산, 법선에 따른 바이어스를 적용합니다. 인터리브드 그래디언트 노이즈로 포아송 샘플을 회전시켜 PCF/PCSS를 계산합니다. À-trous 교차 양방향 필터로 노이즈를 줄이고, 절반 해상도에서는 양방향 업샘플링을 적용합니다. 합성 단계에서는 그림자 색상, 원거리 페이드, 베이크된 그림자 보존을 지원합니다. `debugViewMode`로 깊이, 법선, 깊이 분산, 필터 적용 전후 그림자를 각각 확인할 수 있습니다. Sorted Blended에서는 한 픽셀 떨어진 이웃으로 스플랫 법선을 복원하며 깊이 차이가 적응형 임곗값을 넘는 이웃은 제외합니다. (`receiverDepthAlphaCutoff = 0.0`, `receiverDepthAlphaPower = 1.0`, `denoiserNormalPower = 6.0`이 기본값입니다.)
4. **메시와 스플랫 사이의 그림자.** 라이트의 축 정렬 경계 상자(AABB) 안에 있는 불투명 메시와 컷아웃 메시는 스플랫에 그림자를 드리웁니다. URP, BiRP, HDRP Lit 재질을 지원하며 HDRP 그림자 임곗값(`_UseShadowThreshold`, `_AlphaCutoffShadow`), 알파 범위(`_AlphaRemapMin`, `_AlphaRemapMax`), 양면 캐스팅(`ShadowCastingMode.TwoSided`)을 반영합니다. 메시가 스플랫 그림자를 받으려면 `enableMeshShadowReceiving`을 켜고 `meshShadowStrength`로 강도를 조절합니다. 이 경로는 가장 가까운 샘플을 선택하는 MSAA 깊이 리졸브와 XR 싱글패스·멀티패스를 지원합니다.

Phase 4 Compute Tile QTSM은 한 번의 베이크로 양방향 그림자를 처리합니다. `ShadowCasterMesh.shader`의 패스 4–7은 불투명·컷아웃 메시와 각각의 양면 변형에 대해 면별 선형 깊이를 6슬라이스 `R32_SFloat` 배열에 기록합니다. 스플랫은 스플랫 투과율과 메시 가시성의 곱을 사용합니다. `MeshReceiveShadow`는 `GaussianShadowCommon.hlsl`의 `SampleGaussianSplatOnlyPointShadow`로 스플랫 투과율만 읽으므로 메시 자신의 깊이로 인한 자기 그림자가 생기지 않습니다.
