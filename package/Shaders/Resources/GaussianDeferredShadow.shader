// SPDX-License-Identifier: MIT
Shader "Hidden/Gaussian Splatting/Deferred Shadow"
{
    SubShader
    {
        ZWrite Off
        ZTest Always
        Cull Off

CGINCLUDE
#include "UnityCG.cginc"
#include "GaussianShadowCommon.hlsl"

Texture2D _GaussianSplatRT;
Texture2D _GaussianDepthRT;
Texture2D _ShadowMaskRT;
Texture2D _GSShadowSourceRT;
Texture2D _GSCameraDepthTexture;
Texture2DMS<float> _GSMsaaDepthTexture;
Texture2DMSArray<float> _GSMsaaDepthArrayTexture;
Texture2DArray<float> _GSDepthArrayTexture;
int _GSDepthArraySlice;
float4 _GSDepthRTScale;
float4 _GSShadowMaskScale;
float4 _GSCompositeViewport;
float4x4 _GSCameraInvProj;
float4x4 _GSCameraToWorld;
float4x4 _GSCameraInvVP;
float4x4 _GSSceneDepthInvProj;
float4x4 _GSSceneDepthInvVP;
float4 _GSCameraPos;
float4 _GSShadowDenoiseParams;
int _GSDebugViewMode;

struct v2f
{
    float4 vertex : SV_POSITION;
};

v2f vert(uint vtxID : SV_VertexID)
{
    v2f o;
    float2 quadPos = float2(vtxID & 1, (vtxID >> 1) & 1) * 4.0 - 1.0;
    o.vertex = float4(quadPos, 0.0, 1.0);
    return o;
}

float2 PixelNdc(int2 px)
{
    float2 uv = (px + 0.5) / _GSDepthRTScale.zw;
    float2 ndc = uv * 2.0 - 1.0;
#if UNITY_UV_STARTS_AT_TOP
    ndc.y = -ndc.y;
#endif
    return ndc;
}

float3 HomogeneousDivide(float4 p)
{
    return p.xyz / max(abs(p.w), 1e-6) * (p.w < 0.0 ? -1.0 : 1.0);
}

float3 ReconstructWorldPos(int2 px, float eyeDepth)
{
    float3 viewRay = HomogeneousDivide(mul(_GSCameraInvProj, float4(PixelNdc(px), 0.5, 1.0)));
    float3 viewPos = _GSCameraPos.w < 0.5 ? viewRay * (eyeDepth / max(-viewRay.z, 1e-5)) :
        float3(viewRay.xy, -eyeDepth);
    return mul(_GSCameraToWorld, float4(viewPos, 1.0)).xyz;
}

int2 MaskToFullPixel(int2 px)
{
    // Integer loads address the viewport directly, even when the allocation is larger.
    return min(int2((px + 0.5) * _GSDepthRTScale.zw / _GSShadowMaskScale.zw), int2(_GSDepthRTScale.zw) - 1);
}

float2 ReadGaussianDepth(float4 moments)
{
    if (moments.a < 1e-10)
        return 0.0;
    float eyeDepth = moments.r / moments.a;
    float rawVar = moments.g / moments.a - eyeDepth * eyeDepth;
    float fp32Floor = eyeDepth * eyeDepth * 1e-6;
    float variance = rawVar > fp32Floor ? (rawVar - fp32Floor) : 0.0;
    return float2(eyeDepth, variance);
}

float ReadGaussianNeighborDepth(int2 px)
{
    if (any(px < 0) || any(px >= int2(_GSDepthRTScale.zw)))
        return 0.0;
    float4 moments = _GaussianDepthRT.Load(int3(px, 0));
    return moments.a >= 0.02 ? moments.r / moments.a : 0.0;
}

float ReadSmoothGaussianDepth(int2 px, float centerDepth, float depthStdDev)
{
    float spread = min(depthStdDev, 0.15);
    float invSigma = rcp(max(0.03, 2.0 * spread));
    float sum = 0.0;
    float weightSum = 0.0;
    [unroll]
    for (int y = -1; y <= 1; ++y)
    {
        [unroll]
        for (int x = -1; x <= 1; ++x)
        {
            float depth = ReadGaussianNeighborDepth(px + int2(x, y));
            if (depth <= 0.0)
                continue;
            float delta = (depth - centerDepth) * invSigma;
            float spatialWeight = (x == 0 ? 2.0 : 1.0) * (y == 0 ? 2.0 : 1.0);
            float weight = spatialWeight * exp(-0.5 * delta * delta);
            sum += weight * depth;
            weightSum += weight;
        }
    }
    float maxShift = max(0.02, 1.5 * spread);
    return weightSum > 1e-6 ? clamp(sum / weightSum, centerDepth - maxShift, centerDepth + maxShift) : centerDepth;
}

bool ReadSceneClipDepth(int2 px, out float rawZ)
{
    rawZ = _GSCameraDepthTexture.Load(int3(px, 0)).r;
#if UNITY_REVERSED_Z
    return rawZ > 1e-6;
#else
    if (rawZ >= 1.0 - 1e-6)
        return false;
    // OpenGL stores window depth in [0, 1] and unprojects clip depth in [-1, 1].
    rawZ = lerp(UNITY_NEAR_CLIP_VALUE, 1.0, rawZ);
    return true;
#endif
}

float3 ReconstructSceneWorldPos(int2 px, float rawZ)
{
    return HomogeneousDivide(mul(_GSSceneDepthInvVP, float4(PixelNdc(px), rawZ, 1.0)));
}

float3 MeshReceiverTangent(int2 px, int2 offset, float3 worldPos, float eyeDepth)
{
    int2 viewportMax = int2(_GSDepthRTScale.zw) - 1;
    int2 before = max(px - offset, 0);
    int2 after = min(px + offset, viewportMax);
    float beforeRawZ, afterRawZ;
    bool hasBefore = any(before != px) && ReadSceneClipDepth(before, beforeRawZ);
    bool hasAfter = any(after != px) && ReadSceneClipDepth(after, afterRawZ);
    float beforeDepth = hasBefore ? -HomogeneousDivide(mul(_GSSceneDepthInvProj, float4(PixelNdc(before), beforeRawZ, 1.0))).z : 0.0;
    float afterDepth = hasAfter ? -HomogeneousDivide(mul(_GSSceneDepthInvProj, float4(PixelNdc(after), afterRawZ, 1.0))).z : 0.0;
    if (hasBefore && beforeDepth > 0.0 &&
        (!hasAfter || afterDepth <= 0.0 || abs(beforeDepth - eyeDepth) <= abs(afterDepth - eyeDepth)))
        return worldPos - ReconstructSceneWorldPos(before, beforeRawZ);
    if (hasAfter && afterDepth > 0.0)
        return ReconstructSceneWorldPos(after, afterRawZ) - worldPos;
    return 0.0;
}

float3 ReceiverViewDirection(float3 worldPos)
{
    return _GSCameraPos.w < 0.5 ? normalize(_GSCameraPos.xyz - worldPos) :
        normalize(mul((float3x3)_GSCameraToWorld, float3(0.0, 0.0, 1.0)));
}

float3 FaceReceiverNormal(float3 dx, float3 dy, float3 viewDir)
{
    float3 normal = cross(dx, dy);
    float normalSq = dot(normal, normal);
    if (normalSq <= 1e-20)
        return viewDir;
    return normal * rsqrt(normalSq) * (dot(normal, viewDir) < 0.0 ? -1.0 : 1.0);
}

float3 ReconstructGaussianNormal(int2 px, float eyeDepth, float depthStdDev)
{
    float3 worldPos = ReconstructWorldPos(px, eyeDepth);
    float3 viewDir = ReceiverViewDirection(worldPos);
    float worldPixelSize = length(ReconstructWorldPos(px + int2(1, 0), eyeDepth) - worldPos);
    float maxDepthJump = max(4.0 * worldPixelSize, 3.0 * min(depthStdDev, 0.08));
    float weightSum = 4.0;
    float2 offsetSum = 0.0;
    float3 offsetProducts = 0.0;
    float depthSum = 0.0;
    float2 slopeSum = 0.0;
    [unroll]
    for (int y = -1; y <= 1; ++y)
    {
        [unroll]
        for (int x = -1; x <= 1; ++x)
        {
            if (x == 0 && y == 0)
                continue;
            float depth = ReadGaussianNeighborDepth(px + int2(x, y));
            float delta = depth - eyeDepth;
            if (depth <= 0.0 || abs(delta) > maxDepthJump)
                continue;
            float2 offset = float2(x, y);
            float weight = x == 0 || y == 0 ? 2.0 : 1.0;
            weightSum += weight;
            offsetSum += weight * offset;
            offsetProducts += weight * float3(offset.x * offset.x, offset.x * offset.y, offset.y * offset.y);
            depthSum += weight * delta;
            slopeSum += weight * offset * delta;
        }
    }

    // Fit an intercept as well as slopes so missing taps at silhouettes do not skew the normal.
    float3 cov = offsetProducts - offsetSum.xxy * offsetSum.xyy / weightSum;
    float2 rhs = slopeSum - offsetSum * depthSum / weightSum;
    float det = cov.x * cov.z - cov.y * cov.y;
    if (det <= 1e-5)
        return viewDir;
    float2 gradient = float2(cov.z * rhs.x - cov.y * rhs.y, cov.x * rhs.y - cov.y * rhs.x) / det;
    float3 dx = ReconstructWorldPos(px + int2(1, 0), eyeDepth + gradient.x) - worldPos;
    float3 dy = ReconstructWorldPos(px + int2(0, 1), eyeDepth + gradient.y) - worldPos;
    return FaceReceiverNormal(dx, dy, viewDir);
}

float BilateralWeight(int2 px, float centerDepth, float depthSigma, float3 centerNormal)
{
    float4 moments = _GaussianDepthRT.Load(int3(px, 0));
    float2 depth = ReadGaussianDepth(moments);
    if (moments.a < 0.02 || depth.x <= 0.0)
        return 0.0;

    float depthDelta = (depth.x - centerDepth) / max(depthSigma, 1e-4);
    float weight = exp(-0.5 * depthDelta * depthDelta);
    if (weight < 1e-6)
        return 0.0;
    float3 normal = ReconstructGaussianNormal(px, depth.x, sqrt(depth.y));
    float normalWeight = pow(max(saturate(dot(normal, centerNormal)), 1e-6), _GSShadowDenoiseParams.y);
    return weight * normalWeight;
}

float SampleDeferredGaussianShadow(int2 px, float2 depth, float alpha, float2 pixelCoord)
{
    if (depth.x <= 0.0 || alpha <= 0.005 || _ShadowEnabled == 0u)
        return 1.0;
    float depthStdDev = sqrt(depth.y);
    float smoothEyeDepth = ReadSmoothGaussianDepth(px, depth.x, depthStdDev);
    float3 worldPos = ReconstructWorldPos(px, smoothEyeDepth);
    float3 normal = alpha >= 0.02 ? ReconstructGaussianNormal(px, depth.x, depthStdDev) : ReceiverViewDirection(worldPos);
    float vis = SampleGaussianPointShadowReceiverPlane(worldPos, normal, depthStdDev, pixelCoord);
    return lerp(1.0, vis, smoothstep(0.005, 0.05, alpha));
}

float DeferredShadow(v2f i) : SV_Target
{
    int2 px = MaskToFullPixel(int2(i.vertex.xy));
    float4 moments = _GaussianDepthRT.Load(int3(px, 0));
    return SampleDeferredGaussianShadow(px, ReadGaussianDepth(moments), moments.a, i.vertex.xy);
}

float DenoiseATrous(int2 maskPx, int stepSize)
{
    int2 px = MaskToFullPixel(maskPx);
    float4 moments = _GaussianDepthRT.Load(int3(px, 0));
    float2 depth = ReadGaussianDepth(moments);
    if (depth.x <= 0.0)
        return 1.0;
    float centerVis = _GSShadowSourceRT.Load(int3(maskPx, 0)).r;
    if (moments.a < 0.02)
        return centerVis;

    float centerStdDev = sqrt(depth.y);
    float depthSigma = max(_GSShadowDenoiseParams.x, 1.5 * min(centerStdDev, 0.08));
    float3 normal = ReconstructGaussianNormal(px, depth.x, centerStdDev);
    float sum = 4.0 * centerVis;
    float weightSum = 4.0;
    int2 viewportMax = int2(_GSShadowMaskScale.zw) - 1;
    [unroll]
    for (int y = -1; y <= 1; ++y)
    {
        [unroll]
        for (int x = -1; x <= 1; ++x)
        {
            if (x == 0 && y == 0)
                continue;
            int2 tap = clamp(maskPx + int2(x, y) * stepSize, 0, viewportMax);
            float spatialWeight = x == 0 || y == 0 ? 2.0 : 1.0;
            float weight = spatialWeight * BilateralWeight(MaskToFullPixel(tap), depth.x, depthSigma, normal);
            sum += weight * _GSShadowSourceRT.Load(int3(tap, 0)).r;
            weightSum += weight;
        }
    }
    return sum / weightSum;
}

float DenoiseATrous1(v2f i) : SV_Target
{
    return DenoiseATrous(int2(i.vertex.xy), 1);
}

float DenoiseATrous2(v2f i) : SV_Target
{
    return DenoiseATrous(int2(i.vertex.xy), 2);
}

float BilateralUpsample(v2f i) : SV_Target
{
    int2 px = int2(i.vertex.xy);
    float4 moments = _GaussianDepthRT.Load(int3(px, 0));
    float2 depth = ReadGaussianDepth(moments);
    if (depth.x <= 0.0)
        return 1.0;
    if (moments.a < 0.02)
        return SampleDeferredGaussianShadow(px, depth, moments.a, i.vertex.xy);

    float depthStdDev = sqrt(depth.y);
    float depthSigma = max(_GSShadowDenoiseParams.x, 1.5 * min(depthStdDev, 0.08));
    float3 normal = ReconstructGaussianNormal(px, depth.x, depthStdDev);
    float2 maskPos = (px + 0.5) * _GSShadowMaskScale.zw / _GSDepthRTScale.zw - 0.5;
    int2 basePx = int2(floor(maskPos));
    float2 fraction = frac(maskPos);
    int2 viewportMax = int2(_GSShadowMaskScale.zw) - 1;
    float sum = 0.0;
    float weightSum = 0.0;
    [unroll]
    for (int y = 0; y <= 1; ++y)
    {
        [unroll]
        for (int x = 0; x <= 1; ++x)
        {
            int2 tap = clamp(basePx + int2(x, y), 0, viewportMax);
            float2 spatialWeight = lerp(1.0 - fraction, fraction, float2(x, y));
            float weight = spatialWeight.x * spatialWeight.y * BilateralWeight(MaskToFullPixel(tap), depth.x, depthSigma, normal);
            sum += weight * _GSShadowSourceRT.Load(int3(tap, 0)).r;
            weightSum += weight;
        }
    }
    if (weightSum > 1e-5)
        return sum / weightSum;
    return SampleDeferredGaussianShadow(px, depth, moments.a, i.vertex.xy);
}

half4 MeshReceiveShadow(v2f i) : SV_Target
{
    int2 px = int2(i.vertex.xy);
    float strength = _GSShadowDenoiseParams.z;
    if (_ShadowEnabled == 0u || strength <= 1e-4 || _GaussianSplatRT.Load(int3(px, 0)).a >= 0.995)
        return half4(1, 1, 1, 1);

    float rawZ;
    if (!ReadSceneClipDepth(px, rawZ))
        return half4(1, 1, 1, 1);

    float4 clipPos = float4(PixelNdc(px), rawZ, 1.0);
    float3 worldPos = HomogeneousDivide(mul(_GSSceneDepthInvVP, clipPos));
    float eyeDepth = -HomogeneousDivide(mul(_GSSceneDepthInvProj, clipPos)).z;
    float3 dx = MeshReceiverTangent(px, int2(2, 0), worldPos, eyeDepth);
    float3 dy = MeshReceiverTangent(px, int2(0, 2), worldPos, eyeDepth);
    float3 normal = FaceReceiverNormal(dx, dy, ReceiverViewDirection(worldPos));
    float vis = SampleGaussianSplatOnlyPointShadow(worldPos, normal, i.vertex.xy);
    float attenuation = lerp(1.0, vis, strength);
    return half4(attenuation, attenuation, attenuation, 1.0);
}

half4 DebugView(v2f i) : SV_Target
{
    int2 px = (_GSCompositeViewport.x > 0.5 && _GSCompositeViewport.z > 0.5)
        ? min(int2(floor((i.vertex.xy / _GSCompositeViewport.xy) * _GSCompositeViewport.zw)), max(int2(_GSCompositeViewport.zw) - 1, 0))
        : int2(i.vertex.xy);
    bool isShadowView = _GSDebugViewMode == 4 || _GSDebugViewMode == 5;
    float4 moments = _GaussianDepthRT.Load(int3(px, 0));
    if (moments.a < 0.05)
        return isShadowView ? half4(1, 1, 1, 1) : half4(0, 0, 0, 1);
    if (isShadowView)
    {
        // The runtime bypasses denoising in RawShadow mode.
        float vis = _ShadowMaskRT.Load(int3(px, 0)).r;
        return half4(vis, vis, vis, 1.0);
    }

    float2 depth = ReadGaussianDepth(moments);
    if (depth.x <= 0.0)
        return half4(0, 0, 0, 1);
    if (_GSDebugViewMode == 2)
    {
        float3 normal = ReconstructGaussianNormal(px, depth.x, sqrt(depth.y));
        return half4(normal * 0.5 + 0.5, 1.0);
    }

    float value = _GSDebugViewMode == 3 ? saturate(depth.y) : depth.x / (1.0 + depth.x);
    return half4(value, value, value, 1.0);
}

float ResolveDepthMS(v2f i) : SV_Target
{
    int2 px = int2(i.vertex.xy);
    uint w, h, numSamples;
    _GSMsaaDepthTexture.GetDimensions(w, h, numSamples);
#if UNITY_REVERSED_Z
    float best = 0.0;
#else
    float best = 1.0;
#endif
    for (uint s = 0; s < numSamples; ++s)
    {
        float sampleDepth = _GSMsaaDepthTexture.Load(px, s);
#if UNITY_REVERSED_Z
        best = max(best, sampleDepth);
#else
        best = min(best, sampleDepth);
#endif
    }
    return best;
}

float ResolveDepthMSArray(v2f i) : SV_Target
{
    int2 px = int2(i.vertex.xy);
    uint w, h, elements, numSamples;
    _GSMsaaDepthArrayTexture.GetDimensions(w, h, elements, numSamples);
#if UNITY_REVERSED_Z
    float best = 0.0;
#else
    float best = 1.0;
#endif
    for (uint s = 0; s < numSamples; ++s)
    {
        float sampleDepth = _GSMsaaDepthArrayTexture.Load(int3(px, _GSDepthArraySlice), s);
#if UNITY_REVERSED_Z
        best = max(best, sampleDepth);
#else
        best = min(best, sampleDepth);
#endif
    }
    return best;
}

float CopyDepthArraySlice(v2f i) : SV_Target
{
    return _GSDepthArrayTexture.Load(int4(int2(i.vertex.xy), _GSDepthArraySlice, 0)).r;
}

float CopyDepth2D(v2f i) : SV_Target
{
    return _GSCameraDepthTexture.Load(int3(int2(i.vertex.xy), 0)).r;
}
ENDCG

        Pass
        {
            Name "DeferredShadow"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment DeferredShadow
            #pragma require compute
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "DenoiseATrous1"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment DenoiseATrous1
            #pragma require compute
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "DenoiseATrous2"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment DenoiseATrous2
            #pragma require compute
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "BilateralUpsample"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment BilateralUpsample
            #pragma require compute
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "MeshReceiveShadow"
            Blend DstColor Zero
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment MeshReceiveShadow
            #pragma require compute
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "DebugView"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment DebugView
            #pragma require compute
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "ResolveDepthMS"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment ResolveDepthMS
            #pragma require compute
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "ResolveDepthMSArray"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment ResolveDepthMSArray
            #pragma require compute
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "CopyDepthArraySlice"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment CopyDepthArraySlice
            #pragma require compute
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "CopyDepth2D"
            Blend Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment CopyDepth2D
            #pragma require compute
            #pragma use_dxc
            ENDCG
        }
    }
}
