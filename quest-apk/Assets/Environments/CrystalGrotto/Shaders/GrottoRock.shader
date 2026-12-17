Shader "Crystal Grotto/Rock"
{
    Properties
    {
        [NoScaleOffset] _NoiseTex ("Noise", 2D) = "gray" {}
        _DetailScale ("Detail scale (1/m)", Float) = 0.45
        _RockDark ("Rock", Color) = (0.07, 0.07, 0.09, 1)
        _RockLight ("Rock highlight", Color) = (0.32, 0.30, 0.34, 1)
        _Relief ("Relief depth (m)", Range(0, 0.5)) = 0.16
        _CrystalLight ("Crystal light on rock", Range(0, 4)) = 1
        _Directional ("Light follows relief", Range(0, 1)) = 0.8
        _FilmLight ("Film light", Range(0, 3)) = 1
        _Ambient ("Ambient", Range(0, 0.2)) = 0.015
        [HDR] _MossColor ("Glowing moss", Color) = (0.05, 0.85, 0.6, 1)
        _MossAmount ("Moss amount", Range(0, 2)) = 1
        [HDR] _MoonColor ("Moonlight", Color) = (0.9, 1.1, 1.6, 1)
    }
    SubShader
    {
        // Drawn after crystals and coral so the large rock surfaces lose most hidden pixels to the depth test.
        Tags { "Queue"="Geometry+5" "RenderType"="Opaque" "IgnoreProjector"="True" }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "GrottoCommon.cginc"

            sampler2D _NoiseTex;
            float _DetailScale, _Relief, _CrystalLight, _Directional, _FilmLight, _Ambient, _MossAmount;
            half4 _RockDark, _RockLight, _MossColor, _MoonColor;

            // color: rgb light baked from the crystals and coral, a ambient occlusion.
            // uv0: x surface (0 floor, 1 wall, 2 sky seen through the roof), y moss.
            // uv1: xyz direction most of the baked light comes from, w how directional it is.
            struct Vertex { float4 vertex : POSITION; float3 normal : NORMAL; half4 color : COLOR; float4 uv : TEXCOORD0; float4 uv1 : TEXCOORD1; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Raster
            {
                float4 pos : SV_POSITION;
                float3 world : TEXCOORD0;
                float3 normal : TEXCOORD1;
                half4 baked : TEXCOORD2;
                half2 tag : TEXCOORD3;
                half4 lightDir : TEXCOORD4;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Raster vert(Vertex v)
            {
                Raster o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Raster, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.world = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.normal = UnityObjectToWorldNormal(v.normal);
                o.baked = v.color;
                o.tag = v.uv.xy;
                o.lightDir = half4(UnityObjectToWorldDir(v.uv1.xyz), v.uv1.w);
                return o;
            }

            half4 frag(Raster i) : SV_Target
            {
                float3 view = i.world - _WorldSpaceCameraPos;
                float dist = length(view);
                if (i.tag.x > 1.5)
                {
                    float3 d = view / dist;
                    return GrottoOutput(GrottoSky(d, length(fwidth(d))));
                }
                float3 n = normalize(i.normal);
                float3 w = n * n;
                w *= w;
                w /= w.x + w.y + w.z;
                float3 p = i.world * _DetailScale;
                half4 s = tex2D(_NoiseTex, p.zy) * w.x + tex2D(_NoiseTex, p.xz) * w.y + tex2D(_NoiseTex, p.xy) * w.z;
                half wall = saturate(i.tag.x);

                // Relief from the noise height, using screen-space derivatives instead of a normal map.
                float height = (s.b * 0.6 + s.r * 0.4 - s.a * 0.15) * _Relief * saturate(1.5 - dist / 20.0);
                float3 dpdx = ddx(i.world), dpdy = ddy(i.world);
                float3 r1 = cross(dpdy, n), r2 = cross(n, dpdx);
                float det = dot(dpdx, r1);
                float3 grad = sign(det) * (ddx(height) * r1 + ddy(height) * r2);
                float3 nb = normalize(abs(det) * n - grad);

                half strata = 0.5h + 0.5h * sin(i.world.y * 2.6 + s.g * 6.0);
                half tone = saturate(s.b * 1.1h + s.r * 0.6h - 0.55h + strata * 0.35h * wall);
                half3 albedo = lerp(_RockDark.rgb, _RockLight.rgb, tone) * (1 - s.a * 0.6h);

                half facing = saturate(dot(nb, i.lightDir.xyz)) * 1.8h;
                half shade = lerp(1.0h, facing, i.lightDir.w * _Directional);
                half3 light = i.baked.rgb * (_CrystalLight * GrottoGlowLevel(0.0, i.world) * shade)
                            + GrottoFilmIrradiance(i.world, nb) * _FilmLight
                            + _MoonColor.rgb * GrottoMoonlight(i.world, nb) + _Ambient;
                half3 c = albedo * light * i.baked.a;

                // Glowing moss lives in the cracks along the shore and on the lower walls.
                if (i.tag.y > 0.001h)
                {
                    half moss = i.tag.y * smoothstep(0.62h, 0.95h, s.a) * (0.3h + s.r * 0.7h) * _MossAmount;
                    if (moss > 0.001h)
                        c += GrottoTint(_MossColor.rgb) * (moss * GrottoGlowLevel(s.g * 3.0, i.world) * 0.1h);
                }
                return GrottoOutput(GrottoFog(c, i.world, dist));
            }            ENDCG
        }
    }
}
