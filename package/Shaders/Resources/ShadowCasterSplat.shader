// SPDX-License-Identifier: MIT
Shader "Hidden/ShadowCasterSplat"
{
    SubShader
    {
        Tags { "RenderType"="Opaque" }
        Pass
        {
            Name "ShadowCasterPass"
//            Tags { "LightMode" = "DepthOnly" }
            ZWrite On
            Blend Off
            ColorMask 0
            Cull Off

CGPROGRAM
#pragma vertex vert_shadow_caster
#pragma fragment frag_shadow_caster
// #pragma multi_compile_instancing
#pragma require compute
#pragma use_dxc

#include "GaussianSplatting.hlsl"

float _ShadowAlphaCutoff;
float4 _ShadowCasterParams; // min opacity, solid opacity, back-face bias, maximum back-face push
float4 _LightZBufferParams;
float _LightNearPlaneGS;
float _LightFarPlaneGS;

StructuredBuffer<LightViewData> _LightSplatViewDataOutput;
float4 _LightScreenParams; // .xy = resolution (width, height)

struct v2f_shadow_caster
{
    float4 vertex : SV_POSITION;
    float2 pos : TEXCOORD0;
    float tPlane : TEXCOORD1;
    nointerpolation float splatOpacity : TEXCOORD2;
    nointerpolation float raySigma : TEXCOORD3;
    nointerpolation uint origSplatIdx : TEXCOORD4;
};

float GetShadowFragmentCutoff()
{
    return max(_ShadowAlphaCutoff, 1.0f / 255.0f);
}

uint ShadowCasterHash(uint seed)
{
    uint state = seed * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

v2f_shadow_caster vert_shadow_caster(uint vtxID : SV_VertexID, uint instID : SV_InstanceID)
{
    v2f_shadow_caster o = (v2f_shadow_caster)0;
    LightViewData lightView = _LightSplatViewDataOutput[instID];
    float4 centerClipPos = lightView.centerClipPos;
    float fragCutoff = GetShadowFragmentCutoff();
    float peakCutoff = max(max(_ShadowCasterParams.x, fragCutoff), 1.0f / 255.0f);
    bool culled = centerClipPos.w <= 0 || lightView.opacity < peakCutoff;
    if (culled)
    {
        o.vertex = asfloat(0x7fc00000);
    }
    else
    {
        o.splatOpacity = lightView.opacity;
        o.raySigma = lightView.raySigma;
        o.origSplatIdx = lightView.origSplatIdx;

        float quadRadius = sqrt(CalcShadowCutoffRadiusSq(lightView.opacity, fragCutoff)) + 0.01f;
        float2 quadPos = (float2(vtxID & 1, (vtxID >> 1) & 1) * 2.0f - 1.0f) * quadRadius;

        o.pos = quadPos;
        float2 screenSpaceOffset = quadPos.x * lightView.axis1 + quadPos.y * lightView.axis2;
        float2 deltaNdc = screenSpaceOffset * 2.0f / _LightScreenParams.xy;
        o.vertex = centerClipPos;
        o.vertex.xy += deltaNdc * centerClipPos.w;
        float maxPlaneDelta = max(0.02f, lightView.raySigma * 6.0f + 0.5f);
        o.tPlane = centerClipPos.w + clamp(dot(lightView.depthGrad, deltaNdc), -maxPlaneDelta, maxPlaneDelta);
    }
    return o;
}

void frag_shadow_caster(v2f_shadow_caster i, out float outDepth : SV_Depth)
{
    float r2 = dot(i.pos, i.pos);
    float alpha = saturate(exp(-r2) * i.splatOpacity);
    float fragCutoff = GetShadowFragmentCutoff();
    if (alpha < fragCutoff)
        discard;

    float solidThresh = _ShadowCasterParams.y > 0.0f ? _ShadowCasterParams.y : 0.85f;
    if (solidThresh > fragCutoff && alpha < solidThresh)
    {
        uint2 pixel = uint2(i.vertex.xy);
        uint hash = ShadowCasterHash(pixel.x ^ ShadowCasterHash(pixel.y ^ ShadowCasterHash(i.origSplatIdx)));
        float rnd = (hash >> 8u) * (1.0f / 16777216.0f);
        if (alpha <= rnd)
            discard;
    }

    float radiusSq = CalcShadowCutoffRadiusSq(i.splatOpacity, fragCutoff);
    float deltaExit = i.raySigma * sqrt(2.0f * max(0.0f, radiusSq - r2));
    float push = min(_ShadowCasterParams.z * deltaExit, _ShadowCasterParams.w);
    float tShadow = clamp(i.tPlane + push, _LightNearPlaneGS, _LightFarPlaneGS);
    outDepth = saturate((rcp(tShadow) - _LightZBufferParams.w) / _LightZBufferParams.z);
}
ENDCG
        }
    }
}
