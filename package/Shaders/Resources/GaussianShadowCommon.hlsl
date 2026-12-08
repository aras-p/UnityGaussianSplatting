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
uint _ShadowBackendMode; // 0: StochasticDepth, 1: QuantileTransmittance (reserved)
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

float SampleGaussianPointShadowTapFrom(TextureCube shadowCube, float3 sampleVec, float effectiveBias)
{
    // Phase 4 QTSM: decode the four quantile depths and evaluate transmittance here.
    if (_ShadowBackendMode != 0u)
        return 1.0f;

    float receiverDepth = GS_GetLightFaceDepth(sampleVec);
    if (receiverDepth < _LightNearPlaneGS || receiverDepth > _LightFarPlaneGS)
        return 1.0f;

    float rawDepth = shadowCube.SampleLevel(sampler_point_clamp, sampleVec, 0).r;
    if (GS_IsClearShadowDepth(rawDepth))
        return 1.0f;
    float mapDepth = GS_DecodeLightLinearDepth(rawDepth);
    return receiverDepth <= mapDepth + effectiveBias || mapDepth >= _LightFarPlaneGS ? 1.0f : 0.0f;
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
    float depthStdDev, float2 pixelCoord)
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
    float texelWorldSize = 2.0f * faceDepth * _ShadowPcfParams.y;
    float normalOffset = _ShadowReceiverParams.x * texelWorldSize * sinTheta +
        _ShadowReceiverParams.y * clamp(depthStdDev, 0.0f, 0.25f);
    float3 biasedVec = lightVec + normal * normalOffset;
    float effectiveBias = _GSShadowBias + _ShadowPcfParams.z * texelWorldSize;
    float farFade = GS_ComputeSmoothFarFade(lightVec);
    float diskRadius = _ShadowPcfParams.x * texelWorldSize;
    float centerVisibility = SampleGaussianPointShadowTapFrom(shadowCube, biasedVec, effectiveBias);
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

    if (_ShadowBackendMode == 0u && _ShadowReceiverParams.z >= 0.5f && _ShadowReceiverParams.w > 1e-4f)
    {
        float blockerDistance = 0.0f;
        float blockerCount = 0.0f;
        [unroll]
        for (int i = 1; i < 9; ++i)
        {
            float2 offset = kGS_PcfOffsets9[i];
            float3 tap = biasedVec + diskRadius * (offset.x * diskX + offset.y * diskY);
            tap = GS_ProjectShadowTap(tap, normal, planeDistance, planeWeight);
            float tapDepth = GS_GetLightFaceDepth(tap);
            if (tapDepth <= 1e-6f || tapDepth < _LightNearPlaneGS || tapDepth > _LightFarPlaneGS)
                continue;
            float rawDepth = shadowCube.SampleLevel(sampler_point_clamp, tap, 0).r;
            if (GS_IsClearShadowDepth(rawDepth))
                continue;
            float mapDepth = GS_DecodeLightLinearDepth(rawDepth);
            if (mapDepth < _LightFarPlaneGS && mapDepth + effectiveBias < tapDepth)
            {
                // Convert face depths to distances before averaging blockers across cube faces.
                blockerDistance += length(tap) * mapDepth / tapDepth;
                blockerCount += 1.0f;
            }
        }

        float minRadius = min(0.5f * texelWorldSize, diskRadius);
        diskRadius = minRadius;
        if (blockerCount > 0.0f)
        {
            float avgBlocker = blockerDistance / blockerCount;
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
                GS_ProjectShadowTap(tap, normal, planeDistance, planeWeight), effectiveBias);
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
                GS_ProjectShadowTap(tap, normal, planeDistance, planeWeight), effectiveBias);
        }
        visibility *= 1.0f / 17.0f;
    }
    return lerp(visibility, 1.0f, farFade);
}

float SampleGaussianPointShadowReceiverPlane(float3 worldPos, float3 worldNormal, float depthStdDev, float2 pixelCoord)
{
    return SampleGaussianPointShadowReceiverPlaneFrom(_ShadowCubemap, worldPos, worldNormal, depthStdDev, pixelCoord);
}

float SampleGaussianPointShadow(float3 worldPos, float3 worldNormal, float2 pixelCoord)
{
    return SampleGaussianPointShadowReceiverPlane(worldPos, worldNormal, 0.0f, pixelCoord);
}

float SampleGaussianSplatOnlyPointShadow(float3 worldPos, float3 worldNormal, float2 pixelCoord)
{
    return SampleGaussianPointShadowReceiverPlaneFrom(_SplatOnlyShadowCubemap, worldPos, worldNormal, 0.0f, pixelCoord);
}

#endif // GAUSSIAN_SHADOW_COMMON_HLSL
