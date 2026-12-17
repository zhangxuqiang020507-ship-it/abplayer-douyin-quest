Shader "Mist Meadow Wheat/Morning Valley Mist"
{
    Properties
    {
        [NoScaleOffset] _FieldNoise ("Field noise", 2D) = "gray" {}
        _Opacity ("Drifting morning mist", Range(0, 1)) = 0.24
        _DriftSpeed ("Mist drift speed", Range(0, 2)) = 0.85
    }
    SubShader
    {
        Tags { "Queue"="AlphaTest+200" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Pass
        {
            Cull Off
            ZWrite Off
            ColorMask RGB
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "WheatAtmosphere.cginc"

            half _Opacity, _DriftSpeed;
            sampler2D _FieldNoise;

            struct Vertex
            {
                float4 vertex : POSITION;
                float2 uv     : TEXCOORD0;
                half4  color  : COLOR; // r: speed, g: opacity weight, b: distance band
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Raster
            {
                float4 pos   : SV_POSITION;
                float3 bank  : TEXCOORD0;
                half4  light : TEXCOORD1;
                float3 worldPos : TEXCOORD2;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Raster vert(Vertex v)
            {
                Raster o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Raster, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                o.pos = UnityObjectToClipPos(v.vertex);
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                float t = WheatNow() * _DriftSpeed * lerp(0.25, 0.90, v.color.r);
                float2 dir = WheatWindDir();
                float freq = lerp(0.065, 0.022, v.color.b);
                o.bank = float3(v.vertex.xz * freq + v.uv.x * 3.7 - dir * t * 0.14, v.uv.y);

                float3 eye = WheatLocalEye();
                float3 ray = normalize(v.vertex.xyz - eye);
                float sunDot = saturate(dot(ray, WheatSunDir()));
                half3 mistCol = lerp(
                    WHEAT_SRGB(0.84h, 0.90h, 0.90h, 0.6814h, 0.7931h, 0.7931h),
                    WHEAT_SRGB(0.99h, 0.95h, 0.82h, 0.9781h, 0.8933h, 0.6462h),
                    (half)(sunDot * sunDot * 0.65 + 0.15));
                o.light = half4(mistCol, v.color.g * WheatFogScale());
                return o;
            }

            half4 frag(Raster i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                half n1 = tex2D(_FieldNoise, i.bank.xy * .21).r;
                half wisps = smoothstep(0.28, 0.82, n1);
                half vertical = sin(saturate(i.bank.z) * 3.1415926);
                half alpha = saturate(wisps * vertical * vertical * i.light.a * _Opacity);
                half3 mistCol = WheatApplyRuntimeAtmosphere(i.light.rgb);
                if (_WheatScreenCenter.w > 0.001)
                    mistCol += WheatFilmMistLight(i.worldPos, normalize(i.worldPos - _WorldSpaceCameraPos));
                return half4(WheatSoftClamp(mistCol), alpha);
            }
            ENDCG
        }
    }
}
