// SPDX-License-Identifier: MIT
Shader "Gaussian Splatting/Render Splats"
{
    Properties
    {
        _SrcBlend("Src Blend", Float) = 8 // OneMinusDstAlpha
        _DstBlend("Dst Blend", Float) = 1 // One
        _ZWrite("ZWrite", Float) = 0 // Off
    }
    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent" }

        Pass
        {
            ZWrite [_ZWrite]
            Blend 0 [_SrcBlend] [_DstBlend]
            Blend 1 [_SrcBlend] [_DstBlend]
            Cull Off

CGPROGRAM
#pragma vertex vert
#pragma fragment frag
#pragma require compute
#pragma use_dxc
#pragma multi_compile_local __ SPLAT_REPROJECTED
#pragma multi_compile _ GS_WRITE_DEPTH_GBUFFER
#pragma multi_compile _ GS_SOFT_DEPTH_TEST

#include "GaussianSplatting.hlsl"

StructuredBuffer<uint> _OrderBuffer;
float2 _SplatScreenSize;

#if defined(GS_WRITE_DEPTH_GBUFFER)
float4 _GSDepthFilterParams; // alpha cutoff, alpha power, unused, unused
#endif

#if defined(GS_SOFT_DEPTH_TEST)
Texture2D _GSCameraDepthTexture;
float4 _GSCameraZBufferParams;
float4 _GSSoftDepthOrthoParams; // is orthographic, near, far, unused
#endif

struct v2f
{
    half4 col : COLOR0;
    float2 pos : TEXCOORD0;
    nointerpolation uint idx : TEXCOORD1;
#if defined(GS_WRITE_DEPTH_GBUFFER) || defined(GS_SOFT_DEPTH_TEST)
    float eyeDepth : TEXCOORD2;
#endif
    float4 vertex : SV_POSITION;
};

// Separate constant buffer avoids Unity's DX12 stale-uniform bug (IN-99220).
cbuffer SplatGlobalUniforms // match struct SplatGlobalUniforms in C#
{
    uint sgu_transparencyMode;
    uint sgu_frameOffset;
}

StructuredBuffer<SplatViewData> _SplatViewData;

v2f vert (uint vtxID : SV_VertexID, uint instID : SV_InstanceID)
{
    v2f o = (v2f)0;
    if (sgu_transparencyMode == 0)
        instID = _OrderBuffer[instID];
    o.idx = instID + sgu_frameOffset;
	SplatViewData view = _SplatViewData[instID];
	// test "is this +inf" sentinel bits exactly
	bool culled = asuint(view.pos.x) == 0x7f800000u;
	if (culled)
	{
		o.vertex = asfloat(0x7fc00000); // NaN discards the primitive
	}
	else
	{
		o.col.r = f16tof32(view.color.x >> 16);
		o.col.g = f16tof32(view.color.x);
		o.col.b = f16tof32(view.color.y >> 16);
		o.col.a = f16tof32(view.color.y);

		uint idx = vtxID;
		float2 quadPos = float2(idx&1, (idx>>1)&1) * 2.0 - 1.0;
		quadPos *= 2;

		o.pos = quadPos;

		float2 axis1 = float2(f16tof32(view.axis1), f16tof32(view.axis1 >> 16));
		float2 axis2 = float2(f16tof32(view.axis2), f16tof32(view.axis2 >> 16));
		float2 deltaScreenPos = (quadPos.x * axis1 + quadPos.y * axis2) * 2 / _SplatScreenSize;
		o.vertex = float4(view.pos, 1);
		o.vertex.xy += deltaScreenPos;
#if defined(GS_WRITE_DEPTH_GBUFFER) || defined(GS_SOFT_DEPTH_TEST)
		float delta = clamp(dot(view.depthGrad, deltaScreenPos), -view.eyeDepth * 0.5f, view.eyeDepth * 0.5f);
		o.eyeDepth = max(1e-4f, view.eyeDepth + delta);
#endif
	}
	FlipProjectionIfBackbuffer(o.vertex);
    return o;
}

// Hash Functions for GPU Rendering
// https://jcgt.org/published/0009/03/02/
uint3 pcg3d16(uint3 v)
{
    v = v * 12829u + 47989u;

    v.x += v.y*v.z;
    v.y += v.z*v.x;
    v.z += v.x*v.y;

    v.x += v.y*v.z;
    v.y += v.z*v.x;
    v.z += v.x*v.y;

	v >>= 16u;
    return v;
}

struct FragOutput
{
    half4 color : SV_Target0;
#if defined(GS_WRITE_DEPTH_GBUFFER)
    float4 depthMoments : SV_Target1;
#elif defined(SPLAT_REPROJECTED)
    float depth : SV_Target1;
#endif
};

FragOutput frag (v2f i)
{
	float power = -dot(i.pos, i.pos);
	half alpha = exp(power);
	alpha = saturate(alpha * i.col.a);

    if (alpha < 1.0/255.0)
        discard;

#if defined(GS_SOFT_DEPTH_TEST)
    float rawZ = _GSCameraDepthTexture.Load(int3(i.vertex.xy, 0)).r;
#if UNITY_REVERSED_Z
    float raw01 = 1.0f - rawZ;
#else
    float raw01 = rawZ;
#endif
    if (raw01 < 1.0f - 1e-6f)
    {
        float sceneEyeDepth = _GSSoftDepthOrthoParams.x > 0.5f
            ? lerp(_GSSoftDepthOrthoParams.y, _GSSoftDepthOrthoParams.z, raw01)
            : rcp(_GSCameraZBufferParams.z * rawZ + _GSCameraZBufferParams.w);
        if (i.eyeDepth > sceneEyeDepth)
            discard;
    }
#endif

    FragOutput res;
    if (sgu_transparencyMode == 0)
    {
        i.col.rgb *= alpha;
#if defined(GS_WRITE_DEPTH_GBUFFER)
        float cutoff = saturate(_GSDepthFilterParams.x);
        float power = max(_GSDepthFilterParams.y, 0.25f);
        float mainW = cutoff > 1e-4f
            ? pow(saturate((alpha - cutoff) / max(1.0f - cutoff, 1e-4f)), power)
            : pow(saturate(alpha), power);
        float depthAlpha = max(mainW, 1e-4f * alpha * alpha);
        res.depthMoments = float4(i.eyeDepth * depthAlpha, i.eyeDepth * i.eyeDepth * depthAlpha, i.vertex.z * depthAlpha, depthAlpha);
#endif
    }
    else
    {
        // "Hashed Alpha Testing", Wyman, McGuire 2017
        // https://casual-effects.com/research/Wyman2017Hashed/index.html
        uint3 hash = pcg3d16(uint3(uint2(i.vertex.xy), i.idx));
        float cutoff = hash.x * (1.0 / 65536.0);
        if (alpha <= cutoff)
            discard;
        alpha = 1;
#if defined(GS_WRITE_DEPTH_GBUFFER)
        res.depthMoments = float4(i.eyeDepth, i.eyeDepth * i.eyeDepth, i.vertex.z, 1.0f);
#endif
    }
    res.color = half4(i.col.rgb, alpha);
#if defined(SPLAT_REPROJECTED) && !defined(GS_WRITE_DEPTH_GBUFFER)
    res.depth = i.vertex.z;
#endif
    return res;
}
ENDCG
        }
    }
}
