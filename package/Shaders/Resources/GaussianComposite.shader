// SPDX-License-Identifier: MIT
Shader "Hidden/Gaussian Splatting/Composite"
{
CGINCLUDE
#pragma require compute
#pragma use_dxc
#include "UnityCG.cginc"
#include "GaussianShadowCommon.hlsl"

struct v2f
{
    float4 vertex : SV_POSITION;
};

v2f vert (uint vtxID : SV_VertexID)
{
    v2f o;
    float2 quadPos = float2(vtxID&1, (vtxID>>1)&1) * 4.0 - 1.0;
	o.vertex = float4(quadPos, 1, 1);
    return o;
}

Texture2D _GaussianSplatRT;
Texture2D _GaussianDepthRT;
Texture2D _ShadowMaskRT;
uint _GSSplatAlreadyLit;
float4 _GSCompositeViewport; // xy: target viewport size, zw: splat viewport size
float4 _GSDepthRTScale;
float4x4 _GSCameraInvProj;
float4x4 _GSCameraToWorld;
float4 _GSCameraPos;

float3 ReconstructWorldPos(int2 px, float eyeDepth)
{
    float2 uv = (px + 0.5) / _GSDepthRTScale.zw;
    float2 ndc = uv * 2.0 - 1.0;
#if UNITY_UV_STARTS_AT_TOP
    ndc.y = -ndc.y;
#endif
    float4 viewH = mul(_GSCameraInvProj, float4(ndc, 0.5, 1.0));
    float3 viewRay = viewH.xyz / max(abs(viewH.w), 1e-6) * (viewH.w < 0.0 ? -1.0 : 1.0);
    float3 viewPos = _GSCameraPos.w < 0.5 ? viewRay * (eyeDepth / max(-viewRay.z, 1e-5)) :
        float3(viewRay.xy, -eyeDepth);
    return mul(_GSCameraToWorld, float4(viewPos, 1.0)).xyz;
}

float3 ComputeShadowLightFactor(int2 px, float3 linearCol)
{
    float vis = _ShadowMaskRT.Load(int3(px, 0)).r;
    float3 ambient = max(_ShadowTintColor.rgb, 0.0) * _ShadowBrightness;
    float preserve = saturate(_ShadowTintColor.w);
    float luma = dot(linearCol, float3(0.2126, 0.7152, 0.0722));
    float darkFactor = 1.0 - smoothstep(0.02, 0.25, luma);
    bool attenuated = _PointLightAttenParams.x > 0.0;
    float3 preserveFloor = attenuated ? 1.0 : min(_PointLightColor.rgb, 1.0);
    float3 effectiveAmbient = lerp(ambient, max(ambient, preserveFloor), preserve * darkFactor);

    if (!attenuated)
        return lerp(effectiveAmbient, _PointLightColor.rgb, vis);

    float4 moments = _GaussianDepthRT.Load(int3(px, 0));
    float atten = 0.0;
    if (moments.a >= 1e-10)
    {
        float3 worldPos = ReconstructWorldPos(px, moments.r / moments.a);
        atten = GS_ComputePointLightAttenuation(worldPos - _PointLightPosition);
    }
    return effectiveAmbient + _PointLightColor.rgb * (vis * atten);
}

half4 frag (v2f i) : SV_Target
{
    int2 px = (_GSCompositeViewport.x > 0.5 && _GSCompositeViewport.z > 0.5)
        ? min(int2(floor((i.vertex.xy / _GSCompositeViewport.xy) * _GSCompositeViewport.zw)), max(int2(_GSCompositeViewport.zw) - 1, 0))
        : int2(i.vertex.xy);
    half4 col = _GaussianSplatRT.Load(int3(px, 0));
    if (_GSSplatAlreadyLit != 0u)
    {
        float3 linearCol = col.a != 0 ? col.rgb / col.a : col.rgb;
        return half4(linearCol, col.a);
    }

    float3 linearCol = GammaToLinearSpace(col.a != 0 ? col.rgb / col.a : col.rgb);
    if (_ShadowEnabled != 0u)
        linearCol *= ComputeShadowLightFactor(px, linearCol);
    return half4(linearCol, col.a);
}
ENDCG
    SubShader
    {
        ZWrite Off
        ZTest Always
        Cull Off

        // Composite splats
        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
CGPROGRAM
#pragma vertex vert
#pragma fragment frag
ENDCG
        }

        // Stochastic temporal: average premultiplied splat color and coverage,
        // with optional reprojection
        Pass
        {
            Blend Off
CGPROGRAM
#pragma vertex vert
#pragma fragment fragAccumulate
#pragma multi_compile_local __ SPLAT_REPROJECTED
Texture2D _SplatHistory;

#if defined(SPLAT_REPROJECTED)
Texture2D _GaussianSplatDepthRT;
uint _GSUseGBufferDepth;
SamplerState linear_clamp_sampler;
float4x4 _SplatInvViewProjection;
float4x4 _SplatPreviousViewProjection;
float3 _SplatCameraPosition;
uint _SplatOrthographic;
float2 _SplatRenderSize; // need externally passed RT size; in URP/HDRP RTHandle backing texture can be larger
float4 _CameraTargetTexture_TexelSize;

// use YCoCg for history rejection, similar to SteadySplats
float4 HistoryColor(float4 color)
{
    return float4(dot(color.rgb, float3(0.25, 0.5, 0.25)),
        (color.r - color.b) * 0.5, dot(color.rgb, float3(-0.25, 0.5, -0.25)), color.a);
}

half4 ReprojectHistory(float2 pixel, half4 current)
{
    uint width = (uint)_SplatRenderSize.x, height = (uint)_SplatRenderSize.y;
    float2 size = float2(width, height);
    float2 clipXY = pixel / size * 2.0 - 1.0;
    // match FlipProjectionIfBackbuffer in the splat vertex shader: BiRP
    // direct-to-backbuffer path flips the supplied GPU projection once more
#if UNITY_UV_STARTS_AT_TOP
    float projectionY = -1.0;
#else
    float projectionY = 1.0;
#endif
    if (_CameraTargetTexture_TexelSize.z == 1.0)
        projectionY = -projectionY;
    clipXY.y *= projectionY;

    float depth = _GSUseGBufferDepth != 0u ? _GaussianDepthRT.Load(int3(pixel, 0)).b : _GaussianSplatDepthRT.Load(int3(pixel, 0)).r;
#if !UNITY_REVERSED_Z
    depth = lerp(UNITY_NEAR_CLIP_VALUE, 1.0, depth);
#endif
    float4 world;
    if (current.a == 0)
    {
        // we are in the background pixel; there's no depth.
        // for perspective case, reproject rays at infinity;
        // skip reprojection for orthographic background pixels.
        if (_SplatOrthographic != 0)
            return current;
        world = mul(_SplatInvViewProjection, float4(clipXY, 0.5, 1));
        world.xyz -= _SplatCameraPosition * world.w;
        world.w = 0;
    }
    else
        world = mul(_SplatInvViewProjection, float4(clipXY, depth, 1));

    float4 previousClip = mul(_SplatPreviousViewProjection, world);
    if (previousClip.w <= 0)
        return current; // no usable history for perspective samples behind old camera
    float2 uv = previousClip.xy / previousClip.w;
    uv.y *= projectionY;
    uv = uv * 0.5 + 0.5;

    // keep bilinear footprint inside history instead of clamping edge texels
    if (any(uv < 0.5 / size) || any(uv > 1.0 - 0.5 / size))
        return current;

    half4 history = _SplatHistory.SampleLevel(linear_clamp_sampler, uv, 0);

    // motion adaptive soft history rejection similar to SteadySplats appendix 8
    // https://arxiv.org/html/2610.05576v2
    // we don't do spatial resampling bit though
    float4 mean = 0, secondMoment = 0;
    for (int y = -1; y <= 1; ++y)
    {
        for (int x = -1; x <= 1; ++x)
        {
            int2 p = clamp(int2(pixel) + int2(x, y), int2(0, 0), int2(width, height) - 1);
            float4 color = HistoryColor(_GaussianSplatRT.Load(int3(p, 0)));
            mean += color;
            secondMoment += color * color;
        }
    }
    mean /= 9.0;
    float4 deviation = sqrt(max(0, secondMoment / 9.0 - mean * mean));
    float velocity = length(uv * size - pixel);

    // confidence width from paper: 4 stddev at zero pixel motion, reduced to 1 at >=4 pixels of motion
    float gamma = lerp(4.0, 1.0, saturate(velocity / 4.0));
    float4 extent = max(gamma * deviation, float4(0.01, 0.005, 0.005, 0.01));
    float4 distance = abs(HistoryColor(history) - mean) / extent;
    float mismatch = max(max(distance.x, distance.y), max(distance.z, distance.w));
    float retention = 0.7 / max(1.0, mismatch);
    return lerp(current, history, retention);
}
#else
float _SplatFrameWeight;
#endif

half4 fragAccumulate(v2f i) : SV_Target
{
    half4 current = _GaussianSplatRT.Load(int3(i.vertex.xy, 0));
#if defined(SPLAT_REPROJECTED)
    return ReprojectHistory(i.vertex.xy, current);
#else
    // at reset weight=1, just copy without reading uninitialized history
    if (_SplatFrameWeight == 1.0)
        return current;
    half4 history = _SplatHistory.Load(int3(i.vertex.xy, 0));
    return lerp(history, current, _SplatFrameWeight);
#endif
}
ENDCG
        }

        Pass
        {
            Name "ShadeStochasticSample"
            Blend Off
CGPROGRAM
#pragma vertex vert
#pragma fragment fragShadeStochastic
#pragma require compute
#pragma use_dxc

half4 fragShadeStochastic(v2f i) : SV_Target
{
    int2 px = int2(i.vertex.xy);
    half4 col = _GaussianSplatRT.Load(int3(px, 0));
    if (col.a <= 0)
        return half4(0, 0, 0, 0);

    float3 linearCol = GammaToLinearSpace(col.rgb / col.a);
    if (_ShadowEnabled != 0u)
        linearCol *= ComputeShadowLightFactor(px, linearCol);
    return half4(linearCol * col.a, col.a);
}
ENDCG
        }
    }
}
