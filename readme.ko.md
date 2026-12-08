[English](./readme.md)

# Unity Gaussian Splatting 포인트 라이트 그림자

UnityGaussianSplatting v2.0.0을 기반으로 Unity 6의 URP 17, HDRP 14/17, 빌트인 렌더 파이프라인(BiRP)을 지원합니다. 바이너리 3DGS `.ply` 또는 `.spz`(v1~v4) 파일을 `Assets/StreamingAssets`에 넣고 `GaussianSplatRenderer`의 **PLY / SPZ** 필드로 끌어오면 파일을 직접 읽습니다. 업스트림 v2에서는 내장 스플랫 편집기와 `GaussianCutout`이 제거됐습니다.

`GaussianSplatRenderingOptions`에서 여러 오브젝트의 스플랫을 함께 정렬하는 **Sorted Blended** 모드나 시간 재투영을 사용하는 확률적 투명도 모드를 선택합니다. [package/Shaders/Resources/](./package/Shaders/Resources/)의 셰이더는 `Resources.Load`로 불러오므로 수동 할당이나 빌드 시 셰이더 제거를 방지하는 별도 프로세서가 필요 없습니다.

## 포인트 라이트 그림자 설정

게임 오브젝트 하나에 `GaussianSplatShadowRenderer`를 추가하고 `pointLight`에 포인트 라이트를 지정합니다. 이 컴포넌트는 씬에서 활성화된 모든 `GaussianSplatRenderer`의 그림자를 하나의 큐브맵에 그리므로 별도 오브젝트에 두어도 됩니다. URP에서는 렌더러에 `GaussianSplatURPFeature`를 추가합니다. HDRP에서는 Custom Pass Volume에 `GaussianSplatHDRPPass`를 추가하고 Injection Point를 **BeforeTransparent**로 설정합니다. **AfterPostProcess**에서는 메시가 스플랫 그림자를 받을 수 없습니다.

1. **그림자 캐스터.** 3D 타원체의 깊이를 정확히 계산해 뒤쪽으로 편향시키고, 중심부를 보존하는 확률적 알파 검사로 밀도 높은 영역을 유지합니다. 공중에 떠 있는 스플랫은 `shadowMinOpacity`, `shadowMaxFloaterScale`, `shadowMaxFloaterOpacity`로 걸러냅니다. `shadowAlphaCutoff`은 희미한 가장자리를 제거하는 기준입니다.
2. **카메라 G 버퍼.** Sorted 모드는 두 렌더 타깃에 동시에 기록합니다. `receiverDepthAlphaCutoff`와 `receiverDepthAlphaPower`로 수광면 깊이에 알파 가중치를 연속적으로 적용해 희미한 전경 스플랫이 배경 그림자에 구멍을 내는 현상을 줄입니다. Stochastic + Temporal 모드는 시간 누적 전에 선형 공간에서 음영을 계산하고 필요할 때 전용 `D32_SFloat` 깊이 타깃을 사용합니다.
3. **디퍼드 그림자 처리.** [GaussianDeferredShadow.shader](./package/Shaders/Resources/GaussianDeferredShadow.shader)는 표면 법선을 복원하고 수광면, 깊이 분산, 법선에 따른 바이어스를 적용합니다. 인터리브드 그래디언트 노이즈로 포아송 샘플을 회전시켜 PCF/PCSS를 계산합니다. À-trous 교차 양방향 필터로 노이즈를 줄이고, 절반 해상도에서는 양방향 업샘플링을 적용합니다. 합성 단계에서는 그림자 색상, 원거리 페이드, 베이크된 그림자 보존을 지원합니다. `debugViewMode`로 깊이, 법선, 깊이 분산, 필터 적용 전후 그림자를 각각 확인할 수 있습니다.
4. **메시와 스플랫 사이의 그림자.** 라이트의 축 정렬 경계 상자(AABB) 안에 있는 불투명 메시와 컷아웃 메시는 스플랫에 그림자를 드리웁니다. URP, BiRP, HDRP Lit 재질을 지원하며 HDRP 그림자 임곗값(`_UseShadowThreshold`, `_AlphaCutoffShadow`), 알파 범위(`_AlphaRemapMin`, `_AlphaRemapMax`), 양면 캐스팅(`ShadowCastingMode.TwoSided`)을 반영합니다. 메시가 스플랫 그림자를 받으려면 `enableMeshShadowReceiving`을 켜고 `meshShadowStrength`로 강도를 조절합니다. 이 경로는 별도의 `_SplatOnlyShadowCubemap`을 사용하며 가장 가까운 샘플을 선택하는 MSAA 깊이 리졸브와 XR 싱글패스·멀티패스를 지원합니다.

현재 그림자 백엔드는 확률적 깊이를 사용합니다. `_ShadowBackendMode`는 향후 Phase 4에서 분위수 투과율 그림자 맵(QTSM)을 연결하기 위해 예약돼 있습니다.
