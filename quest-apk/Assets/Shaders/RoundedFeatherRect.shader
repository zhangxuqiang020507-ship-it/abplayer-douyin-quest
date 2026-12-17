Shader "ABPlayer/UI/RoundedFeatherRect"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        _Color ("Color", Color) = (1,1,1,1)
        _HalfWidth ("Half Width", Float) = 247
        _HalfHeight ("Half Height", Float) = 185
        _Radius ("Radius", Float) = 30
        _Feather ("Feather", Float) = 3
        _UVRectX ("UV Rect X", Float) = 0
        _UVRectY ("UV Rect Y", Float) = 0
        _UVRectW ("UV Rect W", Float) = 1
        _UVRectH ("UV Rect H", Float) = 1
        _UseUV1Rect ("Use UV1 Rect Shape", Float) = 0
        _StencilComp ("Stencil Comparison", Float) = 8
        _Stencil ("Stencil ID", Float) = 0
        _StencilOp ("Stencil Operation", Float) = 0
        _StencilWriteMask ("Stencil Write Mask", Float) = 255
        _StencilReadMask ("Stencil Read Mask", Float) = 255
        _ColorMask ("Color Mask", Float) = 15
        [Toggle(UNITY_UI_ALPHACLIP)] _UseUIAlphaClip ("Use Alpha Clip", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "Queue"="Transparent"
            "IgnoreProjector"="True"
            "RenderType"="Transparent"
            "PreviewType"="Plane"
            "CanUseSpriteAtlas"="True"
        }

        Stencil
        {
            Ref [_Stencil]
            Comp [_StencilComp]
            Pass [_StencilOp]
            ReadMask [_StencilReadMask]
            WriteMask [_StencilWriteMask]
        }

        Cull Off
        Lighting Off
        ZWrite Off
        ZTest [unity_GUIZTestMode]
        Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha
        ColorMask [_ColorMask]

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_local _ UNITY_UI_CLIP_RECT
            #pragma target 2.0
            #include "UnityCG.cginc"
            #include "UnityUI.cginc"

            struct appdata_t
            {
                float4 vertex    : POSITION;
                float4 color     : COLOR;
                float2 texcoord  : TEXCOORD0;
                float2 texcoord1 : TEXCOORD1;
                float2 texcoord2 : TEXCOORD2;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 vertex        : SV_POSITION;
                fixed4 color         : COLOR;
                float2 texcoord      : TEXCOORD0;
                float4 worldPosition : TEXCOORD1;
                float4 rectShape     : TEXCOORD2;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            sampler2D _MainTex;
            fixed4 _Color;
            fixed4 _TextureSampleAdd;
            float4 _ClipRect;
            float _HalfWidth;
            float _HalfHeight;
            float _Radius;
            float _Feather;
            float _UVRectX;
            float _UVRectY;
            float _UVRectW;
            float _UVRectH;
            float _UseUV1Rect;

            v2f vert(appdata_t v)
            {
                v2f OUT;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);
                OUT.worldPosition = v.vertex;
                OUT.vertex = UnityObjectToClipPos(OUT.worldPosition);
                OUT.texcoord = v.texcoord;
                OUT.rectShape = float4(v.texcoord1, v.texcoord2);
                OUT.color = v.color * _Color;
                return OUT;
            }

            fixed4 frag(v2f IN) : SV_Target
            {
                float2 uv = float2(_UVRectX, _UVRectY) + IN.texcoord * float2(_UVRectW, _UVRectH);
                half4 color = (tex2D(_MainTex, uv) + _TextureSampleAdd) * IN.color;

                // When AutoRawImageCropper writes uncropped quad UV (TEXCOORD1) and live half-size (TEXCOORD2),
                // evaluate the rounded-rect SDF against those so RawImage.uvRect cropping never clips corners square.
                bool hasRectShape = _UseUV1Rect > 0.5 && IN.rectShape.z > 0.5 && IN.rectShape.w > 0.5;
                float2 halfSize = hasRectShape ? IN.rectShape.zw : max(float2(_HalfWidth, _HalfHeight), float2(1.0, 1.0));
                float2 shapeUv = hasRectShape ? IN.rectShape.xy : IN.texcoord;
                float r = min(_Radius, min(halfSize.x, halfSize.y));
                float2 p = (shapeUv - 0.5) * (halfSize * 2.0);
                float2 q = abs(p) - (halfSize - r);
                float d = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
                float f = max(max(_Feather, 0.5), fwidth(d));
                float mask = 1.0 - smoothstep(-f, 0.0, d);

                color.a *= mask;
                #ifdef UNITY_UI_CLIP_RECT
                color.a *= UnityGet2DClipping(IN.worldPosition.xy, _ClipRect);
                #endif
                return color;
            }
            ENDCG
        }
    }
}
