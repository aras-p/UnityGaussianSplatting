// SPDX-License-Identifier: MIT
Shader "Hidden/Gaussian Splatting/ShadowCasterMesh"
{
    SubShader
    {
        Tags { "RenderType"="Opaque" }

        CGINCLUDE
        #include "UnityCG.cginc"

        Texture2D _GSCutoutMap;
        SamplerState sampler_GSCutoutMap;
        float4 _GSCutoutMap_ST;
        float4 _GSCutoutParams; // x = cutoff, y = baseColorAlpha, z = alphaRemapMin, w = alphaRemapMax

        struct v2fOpaque
        {
            float4 pos : SV_POSITION;
        };

        v2fOpaque vertOpaque(appdata_base v)
        {
            v2fOpaque o;
            o.pos = UnityObjectToClipPos(v.vertex);
            return o;
        }

        void fragOpaque(v2fOpaque i) {}

        struct v2fCutout
        {
            float4 pos : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        v2fCutout vertCutout(appdata_base v)
        {
            v2fCutout o;
            o.pos = UnityObjectToClipPos(v.vertex);
            o.uv = v.texcoord.xy * _GSCutoutMap_ST.xy + _GSCutoutMap_ST.zw;
            return o;
        }

        void fragCutout(v2fCutout i)
        {
            float texAlpha = _GSCutoutMap.Sample(sampler_GSCutoutMap, i.uv).a;
            float alpha = lerp(_GSCutoutParams.z, _GSCutoutParams.w, texAlpha) * _GSCutoutParams.y;
            clip(alpha - _GSCutoutParams.x);
        }

        struct v2fLinearDepth
        {
            float4 pos : SV_POSITION;
            float2 uv : TEXCOORD0;
            float faceDepth : TEXCOORD1;
        };

        v2fLinearDepth vertLinearDepth(appdata_base v)
        {
            v2fCutout cutout = vertCutout(v);
            v2fLinearDepth o;
            o.pos = cutout.pos;
            o.uv = cutout.uv;
            o.faceDepth = -UnityObjectToViewPos(v.vertex).z;
            return o;
        }

        // Keep the full vertex signature so Unity binds the depth interpolator.
        float fragLinearDepthOpaque(v2fLinearDepth i) : SV_Target
        {
            return i.faceDepth;
        }

        float fragLinearDepthCutout(v2fCutout i, float faceDepth : TEXCOORD1) : SV_Target
        {
            fragCutout(i);
            return faceDepth;
        }
        ENDCG

        Pass
        {
            Name "MeshShadowCasterOpaque"
            Cull Back
            ZWrite On
            ZTest LEqual
            ColorMask 0

            CGPROGRAM
            #pragma vertex vertOpaque
            #pragma fragment fragOpaque
            #pragma target 3.5
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "MeshShadowCasterOpaqueTwoSided"
            Cull Off
            ZWrite On
            ZTest LEqual
            ColorMask 0

            CGPROGRAM
            #pragma vertex vertOpaque
            #pragma fragment fragOpaque
            #pragma target 3.5
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "MeshShadowCasterCutout"
            Cull Back
            ZWrite On
            ZTest LEqual
            ColorMask 0

            CGPROGRAM
            #pragma vertex vertCutout
            #pragma fragment fragCutout
            #pragma target 3.5
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "MeshShadowCasterCutoutTwoSided"
            Cull Off
            ZWrite On
            ZTest LEqual
            ColorMask 0

            CGPROGRAM
            #pragma vertex vertCutout
            #pragma fragment fragCutout
            #pragma target 3.5
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "MeshShadowLinearDepthOpaque"
            Cull Back
            ZWrite On
            ZTest LEqual
            ColorMask R

            CGPROGRAM
            #pragma vertex vertLinearDepth
            #pragma fragment fragLinearDepthOpaque
            #pragma target 3.5
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "MeshShadowLinearDepthOpaqueTwoSided"
            Cull Off
            ZWrite On
            ZTest LEqual
            ColorMask R

            CGPROGRAM
            #pragma vertex vertLinearDepth
            #pragma fragment fragLinearDepthOpaque
            #pragma target 3.5
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "MeshShadowLinearDepthCutout"
            Cull Back
            ZWrite On
            ZTest LEqual
            ColorMask R

            CGPROGRAM
            #pragma vertex vertLinearDepth
            #pragma fragment fragLinearDepthCutout
            #pragma target 3.5
            #pragma use_dxc
            ENDCG
        }

        Pass
        {
            Name "MeshShadowLinearDepthCutoutTwoSided"
            Cull Off
            ZWrite On
            ZTest LEqual
            ColorMask R

            CGPROGRAM
            #pragma vertex vertLinearDepth
            #pragma fragment fragLinearDepthCutout
            #pragma target 3.5
            #pragma use_dxc
            ENDCG
        }
    }
}
