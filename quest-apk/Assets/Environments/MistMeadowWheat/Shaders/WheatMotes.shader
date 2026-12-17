Shader "Mist Meadow Wheat/Wind Motes"
{
    Properties
    {
        _Intensity ("Mote brightness", Range(0, 2)) = 0.85
    }
    SubShader
    {
        Tags { "Queue"="AlphaTest+205" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Pass
        {
            Cull Off
            ZWrite Off
            ColorMask RGB
            Blend SrcAlpha One
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "WheatAtmosphere.cginc"

            half _Intensity;

            struct Vertex
            {
                float4 vertex : POSITION; // center anchor
                float2 uv     : TEXCOORD0; // -1..1 billboard quad
                half4  color  : COLOR;     // r: size, g: speed, b: phase, a: warm tint
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Raster
            {
                float4 pos   : SV_POSITION;
                float2 uv    : TEXCOORD0;
                half4  color : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Raster vert(Vertex v)
            {
                Raster o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Raster, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                float t = WheatNow() * WheatWindSpeed();
                float2 wDir = WheatWindDir();
                float2 wPerp = float2(-wDir.y, wDir.x);

                float phase = v.color.b * 6.2831853;
                float speed = lerp(0.55, 1.35, v.color.g);

                // Wrap motes smoothly inside a 26m box around the meadow center so wind carries pollen endlessly.
                float3 basePos = v.vertex.xyz;
                float drift = t * speed * 1.15;
                float2 moved = basePos.xz + wDir * drift;
                moved = frac((moved + 13.0) / 26.0) * 26.0 - 13.0;
                moved += wPerp * sin(t * 0.85 + phase) * 0.65;
                float y = basePos.y + sin(t * 1.25 + phase * 1.3) * 0.28 + cos(t * 0.6 + phase) * 0.14;
                float3 center = float3(moved.x, y, moved.y);

                // Camera-facing tiny soft pollen/seed fluff billboard.
                float3 eye = WheatLocalEye();
                float dist = length(center - eye);
                float3 forward = normalize(eye - center);
                float3 right = normalize(cross(float3(0, 1, 0), forward));
                float3 up = cross(forward, right);

                float radius = lerp(0.008, 0.022, v.color.r) * (1.0 + dist * 0.025);
                float3 worldPos = center + (right * v.uv.x + up * v.uv.y) * radius;

                o.pos = UnityObjectToClipPos(float4(worldPos, 1.0));
                o.uv = v.uv;

                half fade = smoothstep(0.9, 2.6, dist) * (1.0 - smoothstep(10.5, 16.0, dist));
                half twinkle = 0.55h + 0.45h * sin(t * 2.4 + phase * 2.1);
                half3 tint = lerp(
                    WHEAT_SRGB(0.95h, 0.97h, 0.84h, 0.8933h, 0.9352h, 0.6814h),
                    WHEAT_SRGB(1.00h, 0.90h, 0.58h, 1.0000h, 0.7931h, 0.3017h),
                    v.color.a);
                float3 moteWorld = mul(unity_ObjectToWorld, float4(center, 1.0)).xyz;
                half3 moteLight = WheatApplyRuntimeAtmosphere(tint * _Intensity) + WheatFilmMistLight(moteWorld, normalize(moteWorld - _WorldSpaceCameraPos)) * 1.4h;
                o.color = half4(WheatSoftClamp(moteLight), fade * twinkle * 0.68h);
                return o;
            }

            half4 frag(Raster i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float r2 = dot(i.uv, i.uv);
                half glow = exp(-r2 * 4.5);
                half alpha = glow * i.color.a * step(r2, 1.0);
                return half4(i.color.rgb, alpha);
            }
            ENDCG
        }
    }
}
