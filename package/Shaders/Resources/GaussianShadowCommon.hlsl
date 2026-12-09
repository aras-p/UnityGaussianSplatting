// SPDX-License-Identifier: MIT
#ifndef GAUSSIAN_SHADOW_COMMON_HLSL
#define GAUSSIAN_SHADOW_COMMON_HLSL

TextureCube _ShadowCubemap;
TextureCube _SplatOnlyShadowCubemap;
#ifndef GS_POINT_CLAMP_SAMPLER_DECLARED
SamplerState sampler_point_clamp;
#define GS_POINT_CLAMP_SAMPLER_DECLARED
#endif
uint _ShadowEnabled;
uint _ShadowBackendMode; // 0: StochasticDepth, 1: QuantileTransmittance
Texture2DArray<float4> _QtsmCrossingsArray;
Texture2DArray<float4> _QtsmMetaArray;
Texture2DArray<float> _QtsmMeshDepthArray;
uint _QtsmHasMeshDepth;
float4 _QtsmParams; // resolution, inverse resolution, unused, unused
float3 _PointLightPosition;
float _GSShadowBias;
float _LightNearPlaneGS;
float _LightFarPlaneGS;
float4 _LightZBufferParams;
float _LightBrightness;
float _ShadowBrightness;
float4 _ShadowPcfParams; // radius in texels, inverse resolution, distance bias scale, quality
float4 _PointLightColor; // direct RGB, linear lighting flag
float4 _PointLightAttenParams; // inverse squared range, squared softening, far fade start ratio, unused
float4 _ShadowReceiverParams; // normal bias, variance bias, PCSS flag, light radius
float4 _ShadowTintColor; // linear ambient RGB, baked shadow preservation

static const float4 kQtsmTauThresholds = float4(0.02f, 0.10f, 0.35f, 1.40f);

static const float2 kGS_PcfOffsets9[9] =
{
    float2(0.0f, 0.0f),
    float2(0.353553f, 0.353553f),
    float2(-0.353553f, 0.353553f),
    float2(-0.353553f, -0.353553f),
    float2(0.353553f, -0.353553f),
    float2(1.0f, 0.0f),
    float2(0.0f, 1.0f),
    float2(-1.0f, 0.0f),
    float2(0.0f, -1.0f),
};

static const float2 kGS_PcfOffsets17[17] =
{
    float2(0.0f, 0.0f),
    float2(0.520000f, 0.0f),
    float2(0.260000f, 0.450333f),
    float2(-0.260000f, 0.450333f),
    float2(-0.520000f, 0.0f),
    float2(-0.260000f, -0.450333f),
    float2(0.260000f, -0.450333f),
    float2(1.0f, 0.0f),
    float2(0.809016f, 0.587785f),
    float2(0.309016f, 0.951056f),
    float2(-0.309016f, 0.951056f),
    float2(-0.809016f, 0.587785f),
    float2(-1.0f, 0.0f),
    float2(-0.809016f, -0.587785f),
    float2(-0.309016f, -0.951056f),
    float2(0.309016f, -0.951056f),
    float2(0.809016f, -0.587785f),
};

float GS_IGN(float2 pixelCoord)
{
    return frac(52.9829189f * frac(dot(floor(pixelCoord), float2(0.06711056f, 0.00583715f))));
}

float GS_GetLightFaceDepth(float3 lightVec)
{
    lightVec = abs(lightVec);
    return max(lightVec.x, max(lightVec.y, lightVec.z));
}

float GS_DecodeLightLinearDepth(float rawDepth)
{
    return rcp(_LightZBufferParams.z * rawDepth + _LightZBufferParams.w);
}

bool GS_IsClearShadowDepth(float rawDepth)
{
#if UNITY_REVERSED_Z
    return rawDepth <= 1e-6f;
#else
    return rawDepth >= 1.0f - 1e-6f;
#endif
}

int GS_QtsmTexel(float3 sampleVec, float faceDepth, out float2 uv)
{
    // Match the face view matrices, choosing X then Y at edges tied for largest axis.
    float3 axis = abs(sampleVec);
    float2 projected;
    int face;
    if (axis.x >= axis.y && axis.x >= axis.z)
    {
        face = sampleVec.x >= 0.0f ? 0 : 1;
        projected = float2(face == 0 ? -sampleVec.z : sampleVec.z, -sampleVec.y);
    }
    else if (axis.y >= axis.z)
    {
        face = sampleVec.y >= 0.0f ? 2 : 3;
        projected = float2(sampleVec.x, face == 2 ? sampleVec.z : -sampleVec.z);
    }
    else
    {
        face = sampleVec.z >= 0.0f ? 4 : 5;
        projected = float2(face == 4 ? sampleVec.x : -sampleVec.x, -sampleVec.y);
    }

    uv = 0.5f + 0.5f * projected / faceDepth;
    return face;
}

float GS_DecodeQtsmTransmittance(float4 crossings, float tauTotal, float u)
{
    if (u >= 1.0f)
        return exp(-tauTotal);

    float prevU = 0.0f;
    float prevTau = 0.0f;
    [unroll]
    for (int i = 0; i < 4; ++i)
    {
        if (crossings[i] > 1.0f)
            continue;
        float knotU = max(prevU, crossings[i]);
        float knotTau = min(kQtsmTauThresholds[i], tauTotal);
        if (u < knotU)
            return exp(-lerp(prevTau, knotTau, (u - prevU) / (knotU - prevU)));
        prevU = knotU;
        prevTau = knotTau;
    }
    return exp(-lerp(prevTau, tauTotal, (u - prevU) / (1.0f - prevU)));
}

float2 GS_SampleQtsmTexel(int4 texel, float faceDepth, float effectiveBias, bool includeMeshDepth)
{
    if (includeMeshDepth && _QtsmHasMeshDepth != 0u)
    {
        float meshDepth = _QtsmMeshDepthArray.Load(texel);
        if (meshDepth > 0.0f && meshDepth < _LightFarPlaneGS && faceDepth > meshDepth + effectiveBias)
            return float2(0.0f, meshDepth);
    }

    float4 meta = _QtsmMetaArray.Load(texel);
    if (meta.w < 0.5f || meta.z <= 0.0f)
        return float2(1.0f, 0.0f);

    float evalDepth = faceDepth - effectiveBias;
    float tMin = exp2(meta.x);
    if (evalDepth <= tMin)
        return float2(1.0f, 0.0f);

    float tMax = exp2(meta.y);
    float4 crossings = _QtsmCrossingsArray.Load(texel);
    float blockerFaceDepth = 0.5f * (tMin + tMax);
    [unroll]
    for (int i = 0; i < 4; ++i)
    {
        if (crossings[i] <= 1.0f)
        {
            blockerFaceDepth = lerp(tMin, tMax, saturate(crossings[i]));
            break;
        }
    }

    if (evalDepth >= tMax)
        return float2(exp(-meta.z), blockerFaceDepth);
    float u = saturate((evalDepth - tMin) / max(tMax - tMin, 1e-6f));
    return float2(GS_DecodeQtsmTransmittance(crossings, meta.z, u), blockerFaceDepth);
}

float GS_SampleQtsmTap(float3 sampleVec, float faceDepth, float effectiveBias, bool includeMeshDepth,
    out float blockerFaceDepth)
{
    float2 uv;
    int face = GS_QtsmTexel(sampleVec, faceDepth, uv);
    float2 texCoord = uv * _QtsmParams.x - 0.5f;
    int2 baseTexel = int2(floor(texCoord));
    int texelMax = int(_QtsmParams.x) - 1;
    int2 lo = clamp(baseTexel, 0, texelMax);
    int2 hi = clamp(baseTexel + 1, 0, texelMax);
    float2 fraction = frac(texCoord);
    float4 weights = float4((1.0f - fraction.x) * (1.0f - fraction.y), fraction.x * (1.0f - fraction.y),
        (1.0f - fraction.x) * fraction.y, fraction.x * fraction.y);

    float2 tap00 = GS_SampleQtsmTexel(int4(lo, face, 0), faceDepth, effectiveBias, includeMeshDepth);
    float2 tap10 = GS_SampleQtsmTexel(int4(hi.x, lo.y, face, 0), faceDepth, effectiveBias, includeMeshDepth);
    float2 tap01 = GS_SampleQtsmTexel(int4(lo.x, hi.y, face, 0), faceDepth, effectiveBias, includeMeshDepth);
    float2 tap11 = GS_SampleQtsmTexel(int4(hi, face, 0), faceDepth, effectiveBias, includeMeshDepth);
    float4 vis = float4(tap00.x, tap10.x, tap01.x, tap11.x);
    float4 depths = float4(tap00.y, tap10.y, tap01.y, tap11.y);

    float4 blockerWeights = weights * (1.0f - vis);
    float blockerWeight = dot(blockerWeights, 1.0f);
    blockerFaceDepth = dot(blockerWeights, depths) / max(blockerWeight, 1e-6f);
    return saturate(dot(weights, vis));
}

float SampleGaussianPointShadowTapFrom(TextureCube shadowCube, float3 sampleVec, float effectiveBias,
    bool includeMeshDepth)
{
    float receiverDepth = GS_GetLightFaceDepth(sampleVec);
    if (receiverDepth < _LightNearPlaneGS || receiverDepth > _LightFarPlaneGS)
        return 1.0f;

    if (_ShadowBackendMode == 1u && receiverDepth > 1e-6f)
    {
        float unusedBlockerDepth;
        return GS_SampleQtsmTap(sampleVec, receiverDepth, effectiveBias, includeMeshDepth, unusedBlockerDepth);
    }
    if (_ShadowBackendMode != 0u)
        return 1.0f;

    float rawDepth = shadowCube.SampleLevel(sampler_point_clamp, sampleVec, 0).r;
    if (GS_IsClearShadowDepth(rawDepth))
        return 1.0f;
    float mapDepth = GS_DecodeLightLinearDepth(rawDepth);
    return receiverDepth <= mapDepth + effectiveBias || mapDepth >= _LightFarPlaneGS ? 1.0f : 0.0f;
}

float SampleGaussianPointShadowTapFrom(TextureCube shadowCube, float3 sampleVec, float effectiveBias)
{
    return SampleGaussianPointShadowTapFrom(shadowCube, sampleVec, effectiveBias, true);
}

float GS_ComputeSmoothFarFade(float3 lightVec)
{
    // The far plane clips along each face's forward axis.
    float startRatio = clamp(_PointLightAttenParams.z, 0.0f, 0.9999f);
    return smoothstep(_LightFarPlaneGS * startRatio, _LightFarPlaneGS, GS_GetLightFaceDepth(lightVec));
}

float GS_ComputePointLightAttenuation(float3 lightVec)
{
    if (_PointLightAttenParams.x <= 0.0f)
        return 1.0f;

    float distSq = dot(lightVec, lightVec);
    float factor = distSq * _PointLightAttenParams.x;
    float window = saturate(1.0f - factor * factor);
    return window * window / (distSq + max(_PointLightAttenParams.y, 1e-4f));
}

float3 GS_ProjectShadowTap(float3 tap, float3 normal, float planeDistance, float planeWeight)
{
    float denominator = dot(tap, normal);
    denominator = (denominator < 0.0f ? -1.0f : 1.0f) * max(abs(denominator), 1e-5f);
    float planeScale = clamp(planeDistance / denominator, 0.75f, 1.35f);
    return tap * lerp(1.0f, planeScale, planeWeight);
}

float SampleGaussianPointShadowReceiverPlaneFrom(TextureCube shadowCube, float3 worldPos, float3 worldNormal,
    float depthStdDev, float2 pixelCoord, bool includeMeshDepth)
{
    if (_ShadowEnabled == 0u)
        return 1.0f;

    float3 lightVec = worldPos - _PointLightPosition;
    float faceDepth = GS_GetLightFaceDepth(lightVec);
    if (faceDepth <= 1e-6f || faceDepth < _LightNearPlaneGS || faceDepth >= _LightFarPlaneGS)
        return 1.0f;

    float3 normal = worldNormal * rsqrt(max(dot(worldNormal, worldNormal), 1e-12f));
    float NdotL = saturate(dot(normal, -normalize(lightVec)));
    float sinTheta = sqrt(saturate(1.0f - NdotL * NdotL));
    bool useQtsm = _ShadowBackendMode == 1u;
    float texelWorldSize = 2.0f * faceDepth * (useQtsm ? _QtsmParams.y : _ShadowPcfParams.y);
    float normalOffset = _ShadowReceiverParams.x * texelWorldSize * sinTheta;
    float3 biasedVec = lightVec + normal * normalOffset;
    float varianceBias = _ShadowReceiverParams.y * clamp(depthStdDev, 0.0f, 0.25f);
    float effectiveBias = _GSShadowBias + _ShadowPcfParams.z * texelWorldSize + varianceBias;
    float farFade = GS_ComputeSmoothFarFade(lightVec);
    float diskRadius = _ShadowPcfParams.x * texelWorldSize;
    float centerVisibility = SampleGaussianPointShadowTapFrom(shadowCube, biasedVec, effectiveBias, includeMeshDepth);
    if (_ShadowPcfParams.w < 0.5f || diskRadius <= 1e-5f || dot(biasedVec, biasedVec) <= 1e-12f)
        return lerp(centerVisibility, 1.0f, farFade);

    float3 dir = biasedVec * rsqrt(max(dot(biasedVec, biasedVec), 1e-12f));
    float3 up = abs(dir.y) < 0.99f ? float3(0.0f, 1.0f, 0.0f) : float3(1.0f, 0.0f, 0.0f);
    float3 tangent = normalize(cross(up, dir));
    float3 bitangent = cross(dir, tangent);
    float sinAngle, cosAngle;
    sincos(GS_IGN(pixelCoord) * 6.28318530718f, sinAngle, cosAngle);
    float3 diskX = cosAngle * tangent + sinAngle * bitangent;
    float3 diskY = -sinAngle * tangent + cosAngle * bitangent;
    float planeDistance = dot(biasedVec, normal);
    float planeWeight = smoothstep(0.05f, 0.25f, NdotL);

    if (_ShadowBackendMode <= 1u && _ShadowReceiverParams.z >= 0.5f && _ShadowReceiverParams.w > 1e-4f)
    {
        float blockerDistance = 0.0f;
        float blockerWeight = 0.0f;
        [unroll]
        for (int i = 1; i < 9; ++i)
        {
            float2 offset = kGS_PcfOffsets9[i];
            float3 tap = biasedVec + diskRadius * (offset.x * diskX + offset.y * diskY);
            tap = GS_ProjectShadowTap(tap, normal, planeDistance, planeWeight);
            float tapDepth = GS_GetLightFaceDepth(tap);
            if (tapDepth <= 1e-6f || tapDepth < _LightNearPlaneGS || tapDepth > _LightFarPlaneGS)
                continue;
            float blockerFaceDepth;
            float occ;
            if (useQtsm)
            {
                float tapVis = GS_SampleQtsmTap(tap, tapDepth, effectiveBias, includeMeshDepth, blockerFaceDepth);
                occ = saturate(1.0f - tapVis);
                if (occ <= 0.02f)
                    continue;
            }
            else
            {
                float rawDepth = shadowCube.SampleLevel(sampler_point_clamp, tap, 0).r;
                if (GS_IsClearShadowDepth(rawDepth))
                    continue;
                blockerFaceDepth = GS_DecodeLightLinearDepth(rawDepth);
                if (!(blockerFaceDepth < _LightFarPlaneGS && blockerFaceDepth + effectiveBias < tapDepth))
                    continue;
                occ = 1.0f;
            }
            // Convert face depths to distances before averaging blockers across cube faces.
            blockerDistance += occ * length(tap) * blockerFaceDepth / tapDepth;
            blockerWeight += occ;
        }

        float minRadius = min(0.5f * texelWorldSize, diskRadius);
        diskRadius = minRadius;
        if (blockerWeight > 0.0f)
        {
            float avgBlocker = blockerDistance / blockerWeight;
            float penumbra = _ShadowReceiverParams.w * (length(biasedVec) - avgBlocker) / max(avgBlocker, 1e-4f);
            diskRadius = clamp(penumbra, minRadius, _ShadowPcfParams.x * texelWorldSize);
        }
    }

    float visibility = centerVisibility;
    if (_ShadowPcfParams.w < 1.5f)
    {
        [unroll]
        for (int i = 1; i < 9; ++i)
        {
            float2 offset = kGS_PcfOffsets9[i];
            float3 tap = biasedVec + diskRadius * (offset.x * diskX + offset.y * diskY);
            visibility += SampleGaussianPointShadowTapFrom(shadowCube,
                GS_ProjectShadowTap(tap, normal, planeDistance, planeWeight), effectiveBias, includeMeshDepth);
        }
        visibility *= 1.0f / 9.0f;
    }
    else
    {
        [unroll]
        for (int i = 1; i < 17; ++i)
        {
            float2 offset = kGS_PcfOffsets17[i];
            float3 tap = biasedVec + diskRadius * (offset.x * diskX + offset.y * diskY);
            visibility += SampleGaussianPointShadowTapFrom(shadowCube,
                GS_ProjectShadowTap(tap, normal, planeDistance, planeWeight), effectiveBias, includeMeshDepth);
        }
        visibility *= 1.0f / 17.0f;
    }
    return lerp(visibility, 1.0f, farFade);
}

float SampleGaussianPointShadowReceiverPlane(float3 worldPos, float3 worldNormal, float depthStdDev, float2 pixelCoord)
{
    return SampleGaussianPointShadowReceiverPlaneFrom(_ShadowCubemap, worldPos, worldNormal, depthStdDev, pixelCoord, true);
}

float SampleGaussianPointShadow(float3 worldPos, float3 worldNormal, float2 pixelCoord)
{
    return SampleGaussianPointShadowReceiverPlane(worldPos, worldNormal, 0.0f, pixelCoord);
}

float SampleGaussianSplatOnlyPointShadow(float3 worldPos, float3 worldNormal, float2 pixelCoord)
{
    return SampleGaussianPointShadowReceiverPlaneFrom(_SplatOnlyShadowCubemap, worldPos, worldNormal, 0.0f, pixelCoord, false);
}

#endif // GAUSSIAN_SHADOW_COMMON_HLSL
