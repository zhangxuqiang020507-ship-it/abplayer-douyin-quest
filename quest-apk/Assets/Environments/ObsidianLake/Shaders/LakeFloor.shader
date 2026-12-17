Shader "Obsidian Lake/Lake Floor"
{
    Properties
    {
        [NoScaleOffset] _RippleTex ("Ripple slopes", 2D) = "gray" {}
        [NoScaleOffset] _NoiseTex ("Noise (a: stone veins)", 2D) = "gray" {}
        _PlatformRadius ("Platform radius (m)", Float) = 1.8
        _WaterBump ("Water wind ripples", Range(0, 0.3)) = 0.04
        _StoneBump ("Stone relief", Range(0, 0.1)) = 0.01
        _DropStrength ("Drop rings", Range(0, 1)) = 0.5
        _WaterMirror ("Water mirror", Range(0, 1)) = 0.25
        _StoneMirror ("Stone mirror", Range(0, 1)) = 0.1
        _WaterRough ("Water blur (rad)", Range(0, 0.2)) = 0.01
        _StoneRough ("Stone blur (rad)", Range(0, 0.3)) = 0.06
        _AlongView ("Along-view ripple boost", Range(1, 3)) = 1.5
        [Header(Film reflection on water)]
        _FilmRipple ("Ripple boost", Range(1, 8)) = 2.4
        _FilmAlongView ("Along-view boost", Range(1, 4)) = 2
        _FilmBlur ("Base blur (rad)", Range(0, 0.3)) = 0.035
        _FilmSlopeBlur ("Blur per unit slope", Range(0, 2)) = 0.6
        _FilmMinLod ("Minimum mip", Range(0, 7)) = 3.5
        _FilmEdge ("Edge softness (m)", Range(0, 3)) = 0.7
        _FilmStretch ("Streak length (m)", Range(0, 2)) = 0.5
        _FilmReflect ("Brightness", Range(0, 1)) = 0.75
        _FilmCover ("Max cover", Range(0, 1)) = 0.5
        _FilmGlint ("Glint contrast", Range(0, 1)) = 0.6
        [HDR] _RimColor ("Rim light", Color) = (0.03, 0.35, 0.24, 1)
        _RimFilm ("Rim follows film", Range(0, 1)) = 0.6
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
            #include "LakeCommon.cginc"

            sampler2D _RippleTex, _NoiseTex;
            float _PlatformRadius, _WaterBump, _StoneBump, _DropStrength;
            float _WaterMirror, _StoneMirror, _WaterRough, _StoneRough, _RimFilm, _AlongView;
            float _FilmRipple, _FilmAlongView, _FilmBlur, _FilmSlopeBlur, _FilmMinLod;
            float _FilmEdge, _FilmStretch, _FilmReflect, _FilmCover, _FilmGlint;
            half4 _RimColor;
            float _LakeArrival;

            struct Vertex { float4 vertex : POSITION; float3 normal : NORMAL; half4 color : COLOR; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Raster
            {
                float4 pos : SV_POSITION;
                float3 world : TEXCOORD0;
                float3 view : TEXCOORD1;
                float3 normal : TEXCOORD2;
                float2 local : TEXCOORD3;
                half tag : TEXCOORD4;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Raster vert(Vertex v)
            {
                Raster o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Raster, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float3 world = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.world = world;
                o.view = world - _WorldSpaceCameraPos;
                o.normal = UnityObjectToWorldNormal(v.normal);
                o.local = v.vertex.xz;
                o.tag = v.color.r;
                return o;
            }

            // A few drops land on the lake at a time, mostly in front of the viewer.
            float2 DropRings(float2 xz, float t)
            {
                float2 slope = 0;
                [unroll] for (int k = 0; k < 3; k++)
                {
                    float phase = t / (2.7 + k * 1.31) + k * 0.37;
                    float cycle = floor(phase);
                    float age = frac(phase);
                    float2 h = LakeHash22(float2(cycle, k * 17.0 + 3.0));
                    float bearing = (h.x - 0.5) * 3.8;
                    float2 centre = float2(sin(bearing), cos(bearing)) * (2.6 + h.y * 6.5);
                    float2 offset = xz - centre;
                    float d = length(offset) + 1e-4;
                    float x = d - age * 2.4;
                    slope += offset / d * (sin(x * 30.0) * exp(-x * x * 12.0) * (1 - age) * (1 - age));
                }
                return slope * 0.08;
            }

            half4 frag(Raster i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float t = _LakeTime;
                float dist = length(i.view);
                float3 V = i.view / dist;
                half water = step(0.75h, i.tag);
                half flat = saturate(1 - step(0.25h, i.tag) + water);
                float2 xz = i.local;

                float2 slope = (tex2D(_RippleTex, xz * 0.31 + t * float2(0.019, 0.011)).xy * 2 - 1) * 0.6
                             + (tex2D(_RippleTex, xz * 0.83 + t * float2(-0.015, 0.026)).xy * 2 - 1) * 0.4;
                float bump = lerp(_StoneBump, _WaterBump, water);
                slope *= bump;
                if (water > 0.5h && _DropStrength > 0.001 && dist < 25.6)
                    slope += DropRings(xz, t) * (_DropStrength * saturate(1.6 - dist * 0.0625));
                // One drop below the screen. Distort both the sky and the film reflection
                // using the water normal, with no billboard or extra transparent pass.
                if (_LakeArrival > 0.0 && _LakeArrival < 1.0)
                {
                    float2 offset = xz - float2(0.0, 4.8);
                    float radius = length(offset);
                    float phase = radius - _LakeArrival * 2.65;
                    float envelope = smoothstep(0.0,0.18,_LakeArrival) * (1.0-smoothstep(0.36,1.0,_LakeArrival));
                    slope += offset / max(radius,0.001) * (water * 0.053 * envelope * sin(phase * 26.0) * exp(-phase*phase*10.0));
                }

                // Tilt along the line of sight moves a reflection up and down the
                // screen, which is what breaks it into streaks on real water.
                float2 sight = normalize(V.xz + float2(1e-5, 0));
                float along = dot(slope, sight);
                float2 across = slope - along * sight;
                float2 skySlope = across + sight * (along * lerp(1.0, _AlongView, water));
                float3 baseNormal = normalize(i.normal);
                float3 N = normalize(baseNormal + float3(skySlope.x, 0, skySlope.y) * flat);

                float3 R = reflect(V, N);
                R = flat > 0.5 ? normalize(float3(R.x, max(R.y, 0.002), R.z)) : R;
                float pixel = length(fwidth(R));
                float cosT = saturate(-dot(V, N));
                float F0 = lerp(0.045, 0.02, water);
                float omc = 1 - cosT;
                float omc2 = omc * omc;
                float fres = F0 + (1 - F0) * (omc2 * omc2 * omc);
                fres = lerp(fres, 1, lerp(_StoneMirror, _WaterMirror, water));
                float rough = lerp(_StoneRough, _WaterRough, water);

                half3 reflection = LakeSkyReflection(R, log2(max(1.0, rough * 81.5)));
                if (R.y > 0.005)
                    reflection += LakeStarsReflection(mul((float3x3)_LakeCelestial, R), max(pixel, rough), t) * smoothstep(0.0, 0.1, R.y);
                half3 filmAvg = LakeFilmAverage();
                if (_LakeScreenCenter.w >= 0.5)
                {
                    // The film gets its own, much rougher normal so text and detail
                    // dissolve into moving colour; the sky keeps the calmer one.
                    float boost = lerp(1.0, _FilmRipple, water);
                    float2 filmSlope = (across + sight * (along * lerp(1.0, _FilmAlongView, water))) * boost;
                    float3 Nf = normalize(baseNormal + float3(filmSlope.x, 0, filmSlope.y) * flat);
                    float3 Rf = reflect(V, Nf);
                    Rf = flat > 0.5 ? normalize(float3(Rf.x, max(Rf.y, 0.002), Rf.z)) : Rf;
                    float slopeSize = length(filmSlope);
                    float filmSpread = rough + water * (_FilmBlur + slopeSize * _FilmSlopeBlur + dist * 0.002);
                    float streak = water * _FilmStretch * (0.5 + slopeSize / max(bump * boost, 1e-3));
                    half4 film = LakeScreenAlongRayWithAvg(i.world, Rf, filmSpread, water * _FilmMinLod, streak, 0.006 + water * _FilmEdge, filmAvg);
                    // Facets tilted toward the screen catch it; the rest go dark.
                    half glint = saturate(0.5h + 0.9h * along / max(bump, 1e-3));
                    glint = lerp(1.0h, glint * glint * 2.0h, _FilmGlint * water);
                    half cover = film.a * lerp(1.0h, _FilmCover, water);
                    reflection = reflection * (1 - cover) + film.rgb * (lerp(1.0h, _FilmReflect, water) * glint);
                }

                float2 stoneUv = xz * 0.37;
                float2 stoneGx = ddx(stoneUv);
                float2 stoneGy = ddy(stoneUv);
                half3 body = half3(0.0012h, 0.0022h, 0.0030h);
                if (water < 0.5h)
                {
                    half veins = tex2Dgrad(_NoiseTex, stoneUv, stoneGx, stoneGy).a;
                    body = lerp(half3(0.004h, 0.004h, 0.006h), half3(0.022h, 0.017h, 0.030h), veins);
                }
                half3 light = LakeFilmIrradianceWithAvg(i.world, N, filmAvg) + half3(0.02h, 0.03h, 0.04h);
                half3 color = body * light * (1 - fres) + reflection * fres;

                half rim = (1 - water) * flat * smoothstep(_PlatformRadius - 0.04, _PlatformRadius - 0.015, length(xz));
                if (rim > 0.001h)
                {
                    half3 rimColor = lerp(_RimColor.rgb, filmAvg * 0.8h, _RimFilm * _LakeScreenCenter.w);
                    color += rim * rimColor;
                }
                return half4(color, 1);
            }
            ENDCG
        }
    }
}
