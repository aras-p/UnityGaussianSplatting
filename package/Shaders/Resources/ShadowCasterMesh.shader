// SPDX-License-Identifier: MIT
Shader "Hidden/Gaussian Splatting/ShadowCasterMesh"
{
    SubShader
    {
        Tags { "RenderType"="Opaque" }

        Pass
        {
            Name "MeshShadowCaster"
            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull Back

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            struct v2f
            {
                float4 pos : SV_POSITION;
            };

            v2f vert(appdata_base v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                return o;
            }

            void frag(v2f i) {}
            ENDCG
        }
    }
}
