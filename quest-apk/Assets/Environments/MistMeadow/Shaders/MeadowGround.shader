Shader "Mist Meadow/Grassland"
{
    Properties
    {
        [NoScaleOffset] _FieldTex ("Canopy noise", 2D) = "gray" {}
        [HideInInspector] _HorizonTex ("Overcast horizon", 2D) = "gray" {}
        _WindSpeed ("Wind speed", Range(0,2)) = 0.73
        [HideInInspector] _WindPhase ("Wind phase", Float) = 0
        _SoilExposure ("Wet ground exposure", Range(0.25,1.5)) = 0.78
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" "IgnoreProjector"="True" }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "MeadowFog.cginc"
            #include "MeadowWind.cginc"
            sampler2D _FieldTex;
            half _SoilExposure;
            struct Vertex { float4 vertex : POSITION; half4 color : COLOR; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Raster
            {
                float4 vertex : SV_POSITION;
                float2 field : TEXCOORD0;
                half4 light : TEXCOORD1;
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
                half canopy = smoothstep(2.2, 15.0, radius);
                if (_ABPlayerGlassCapture > .5) canopy = max(canopy, .85h);
                half gust = MeadowGust(p.xz) * (1 - smoothstep(14, 38, radius));
                p.y += canopy * (.215 - .036 * gust);
                o.vertex = UnityObjectToClipPos(float4(p, 1));
                o.field = p.xz;
                half4 air = MeadowAirAt(p);
                half cover = saturate(.48h + 1.42h * (v.color.r - .5h) + .70h * (v.color.b - .5h));
                half3 leaf = MeadowGrassTops(cover) * (.76h + .34h * v.color.g);
                leaf *= lerp(.51h * _SoilExposure, .87h + .26h * gust, canopy);
                half3 film = 0;
                if (_MeadowScreenCenter.w > .001)
                {
                    float3 world = mul(unity_ObjectToWorld, float4(p, 1)).xyz;
                    film = MeadowFilmSurfaceAndMistLight(world, normalize(world - _WorldSpaceCameraPos), leaf, air.a);
                }
                o.light = half4(MeadowSoftClamp(MeadowApplyAtmosphere(lerp(air.rgb, leaf, air.a)) + film), air.a);
                return o;
            }
            half4 frag(Raster i) : SV_Target
            {
                float2 swath = float2(dot(i.field,float2(.90,.43)), dot(i.field,float2(-.43,.90)));
                half litter = tex2D(_FieldTex, swath * float2(.82, 1.55)).g;
                half clump = tex2D(_FieldTex, swath * float2(.28, .58) + .17).g;
                half broad = tex2D(_FieldTex, swath * float2(.085, .19) + .37).r;
                half grain = .96h + .92h * (litter - .425h) + .54h * (clump - .425h) + .68h * (broad - .444h);
                return half4(i.light.rgb * lerp(1.0h, grain, i.light.a), 1);
            }
            ENDCG
        }
    }
}
