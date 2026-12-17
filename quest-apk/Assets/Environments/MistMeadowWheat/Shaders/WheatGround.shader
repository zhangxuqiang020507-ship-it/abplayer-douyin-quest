Shader "Mist Meadow Wheat/Meadow Terrain"
{
    Properties
    {
        [NoScaleOffset] _FieldNoise ("Field noise", 2D) = "gray" {}
        _GoldenMix ("Wheat gold mix (0=lush, 1=golden)", Range(0, 1)) = 0.22
        _WaveHighlight ("Distant wave contrast", Range(0, 1.5)) = 0.85
        _Exposure ("Ground brightness", Range(0.5, 1.6)) = 1.02
    }
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" "IgnoreProjector"="True" }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "WheatAtmosphere.cginc"

            half _GoldenMix, _WaveHighlight, _Exposure;

            struct Vertex
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            sampler2D _FieldNoise;
            struct Raster
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                half3 color : TEXCOORD1;
                half contrast : TEXCOORD2;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Raster vert(Vertex v)
            {
                Raster o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Raster, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float3 p = v.vertex.xyz;
                float radius = length(p.xz);
                half canopy = smoothstep(3.0, 18.0, radius);
                if (_ABPlayerGlassCapture > .5) canopy = max(canopy, .85h);
                half gust = WheatGust(p.xz);
                half wave = gust * _WaveHighlight * (1 - smoothstep(18, 65, radius));
                p.y += canopy * (.34 - .085 * wave);
                o.pos = UnityObjectToClipPos(float4(p, 1));
                o.uv = float2(dot(p.xz, WheatWindDir()), dot(p.xz, float2(-.5407576,.8411785)));
                half3 root, mid, tip, crest;
                WheatPalette(WheatMacroField(p.xz), _GoldenMix + _WheatGoldenMix, root, mid, tip, crest);
                half3 tops = lerp(mid, tip, .42h + .38h * wave);
                tops = lerp(tops, crest, wave * .34h);
                half3 leaf = lerp(lerp(root, mid, .25h), tops, canopy);
                leaf *= (.60h + .38h * wave) * (.91h + .31h * dot(v.normal, WheatSunDir())) * _Exposure;
                half4 air = WheatAirAt(p);
                half3 film = 0;
                if (_WheatScreenCenter.w > .001)
                {
                    float3 world = mul(unity_ObjectToWorld, float4(p, 1)).xyz;
                    film = WheatFilmSurfaceAndMistLight(world, normalize(world - _WorldSpaceCameraPos), leaf, air.a);
                }
                o.color = WheatSoftClamp(WheatApplyRuntimeAtmosphere(WheatToneMap(lerp(air.rgb, leaf, air.a))) + film);
                o.contrast = air.a * (1 - smoothstep(28, 110, radius));
                return o;
            }

            half4 frag(Raster i) : SV_Target
            {
                half fine = tex2D(_FieldNoise, i.uv * float2(.72, 1.35)).g;
                half tuft = tex2D(_FieldNoise, i.uv * float2(.24, .52) + .19).g;
                half streak = tex2D(_FieldNoise, i.uv * float2(.045, .16)).r;
                half detail = (fine - .425h) * .56h + (tuft - .425h) * .38h + (streak - .444h) * .42h;
                return half4(i.color * (1 + detail * i.contrast), 1);
            }
            ENDCG
        }
    }
}
