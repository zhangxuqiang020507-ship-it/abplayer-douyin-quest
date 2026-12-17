Shader "ABPlayer/CardHoverHalo"
{
    Properties
    {
        _Color ("Rim Tint", Color) = (0.96, 0.98, 1.0, 1.0)
        _HaloColor ("Halo Tint", Color) = (0.86, 0.91, 0.99, 1.0)
        _Size ("Outer W/H/Radius/Feather", Vector) = (585, 337, 27.5, 1.5)
        _Inner ("Inner W/H/Radius/Cutout", Vector) = (570, 322, 20, 1)
        _Ring ("RimWidth/RimAlpha/HaloAlpha/Opacity", Vector) = (2.8, 0.62, 0.16, 1)
        _ClipUV ("Clip UV MinMax", Vector) = (0, 0, 1, 1)
        _ZTest ("ZTest", Float) = 4
    }
    SubShader
    {
        Tags { "Queue"="Transparent+5" "RenderType"="Transparent" "IgnoreProjector"="True" }
        // Renders strictly after UIParent's Transparent (3000) alpha-hole cutout using premultiplied
        // alpha so OpenXR eye-over-underlay compositing matches exact standard alpha blending.
        Cull Off ZWrite Off ZTest [_ZTest]
        Blend One OneMinusSrcAlpha

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"

            half4 _Color;
            half4 _HaloColor;
            float4 _Size;
            float4 _Inner;
            float4 _Ring;
            float4 _ClipUV;

            struct Input
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Output
            {
                float4 vertex : SV_POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            float sdRoundBox(float2 p, float2 halfSize, float radius)
            {
                float r = min(radius, min(halfSize.x, halfSize.y));
                float2 q = abs(p) - (halfSize - r);
                return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
            }

            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                return o;
            }

            half4 frag(Output i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);

                float2 outerSize = max(_Size.xy, float2(1.0, 1.0));
                float2 outerHalf = outerSize * 0.5;
                float2 p = (i.uv - 0.5) * outerSize;

                float dOuter = sdRoundBox(p, outerHalf, _Size.z);
                float feather = max(0.75, max(_Size.w, fwidth(dOuter)));
                float outerMask = 1.0 - smoothstep(-feather, feather * 0.5, dOuter);

                // Clip cleanly against Grid.viewport bounds with crisp 1.5px edge AA so
                // top-row cards (15px padding) keep full brightness while scrolled edges clip cleanly.
                float2 clipFeather = 1.5 / outerSize;
                float2 clipMin = smoothstep(_ClipUV.xy - clipFeather, _ClipUV.xy + clipFeather, i.uv);
                float2 clipMax = 1.0 - smoothstep(_ClipUV.zw - clipFeather, _ClipUV.zw + clipFeather, i.uv);
                float clipMask = clipMin.x * clipMin.y * clipMax.x * clipMax.y;

                half3 rgb;
                float a;
                if (_Inner.w > 0.5)
                {
                    float2 innerHalf = max(_Inner.xy * 0.5, float2(1.0, 1.0));
                    float dInner = sdRoundBox(p, innerHalf, _Inner.z);
                    float outsideCover = smoothstep(-feather * 0.5, feather * 0.75, dInner);
                    float rimBand = outsideCover * (1.0 - smoothstep(_Ring.x - feather, _Ring.x + feather, dInner));
                    float skirt = max(1.0, max(outerHalf.x - innerHalf.x, outerHalf.y - innerHalf.y));
                    float haloFalloff = saturate(-dOuter / skirt);
                    float rimA = rimBand * _Ring.y * _Color.a;
                    float haloA = outsideCover * _Ring.z * (0.35 + 0.65 * haloFalloff) * _HaloColor.a;
                    // Porter-Duff rim over halo keeps premultiplied invariant (rgb <= a) everywhere.
                    float combinedA = rimA + haloA * (1.0 - rimA);
                    half3 combinedRgb = _Color.rgb * rimA + _HaloColor.rgb * haloA * (1.0 - rimA);
                    float vis = outerMask * clipMask * _Ring.w;
                    rgb = combinedRgb * vis;
                    a = combinedA * vis;
                }
                else
                {
                    a = outerMask * clipMask * _Ring.z * _Ring.w * _Color.a;
                    rgb = _Color.rgb * a;
                }

                return half4(rgb, a);
            }
            ENDCG
        }
    }
}
