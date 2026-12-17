Shader "Mist Meadow Wheat/Morning Sky Dome"
{
    Properties
    {
        [NoScaleOffset] _FieldNoise ("Field noise", 2D) = "gray" {}
        _CloudCoverage ("Cloud fullness", Range(0, 1)) = 0.56
        _CloudSpeed ("Cloud drift speed", Range(0, 2)) = 0.65
        _MountainVisibility ("Distant hills visibility", Range(0, 1)) = 0.90
    }
    SubShader
    {
        Tags { "Queue"="Geometry+25" "RenderType"="Opaque" "IgnoreProjector"="True" }
        Pass
        {
            Cull Front
            ZWrite Off
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "WheatAtmosphere.cginc"

            half _CloudCoverage, _CloudSpeed, _MountainVisibility;

            struct Vertex
            {
                float4 vertex : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Raster
            {
                float4 pos : SV_POSITION;
                float3 ray : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Raster vert(Vertex v)
            {
                Raster o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Raster, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.ray = v.vertex.xyz - WheatLocalEye();
                return o;
            }

            // Layered organic distant mountain ranges (BotW Hyrule peaks + gentle misty foothills).
            float FarRidgeElevation(float az)
            {
                float base = 0.056
                           + 0.024 * sin(az * 2.0 + 0.6)
                           + 0.016 * sin(az * 3.0 - 1.3)
                           + 0.011 * sin(az * 5.0 + 2.0)
                           + 0.007 * sin(az * 8.0 - 0.5)
                           + 0.004 * sin(az * 13.0 + 1.4)
                           + 0.002 * sin(az * 23.0 - 0.8);
                // Add a few gentle iconic peaks using smooth abs-ridge shaping
                float peak = pow(abs(sin(az * 2.0 - 0.4)), 2.4) * 0.024;
                return base + peak;
            }

            float NearRidgeElevation(float az)
            {
                return 0.036
                     + 0.016 * sin(az * 2.0 - 1.8)
                     + 0.011 * sin(az * 4.0 + 0.9)
                     + 0.007 * sin(az * 7.0 - 0.3)
                     + 0.004 * sin(az * 12.0 + 2.2)
                     + 0.002 * sin(az * 21.0 - 1.1);
            }

            sampler2D _FieldNoise;
            half4 frag(Raster i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float3 dir = normalize(i.ray);
                float3 sunDir = WheatSunDir();
                float sunDot = saturate(dot(dir, sunDir));
                float sd2 = sunDot * sunDot;
                float sd3 = sd2 * sunDot;
                float sd4 = sd2 * sd2;
                float sd8 = sd4 * sd4;
                half3 sky = WheatSkyColor(dir);

                // Realistic, tasteful morning sun core + soft bloom halo (no giant white orb).
                half sunCore = smoothstep(0.99950, 0.99985, sunDot);
                float sd16 = sd8 * sd8;
                float sd42 = (sd16 * sd16) * sd8 * sd2;
                half sunHalo = (half)(sd42 * 0.42 + (sd8 * sunDot) * 0.14);
                sky += WHEAT_SRGB(1.00h, 0.95h, 0.80h, 1.0000h, 0.8933h, 0.6121h) * (sunHalo + sunCore * 1.15h);

                // Fluffy Ghibli / BotW cumulus clouds with crisp sunlit billows and cool-blue undersides.
                if (dir.y > 0.01)
                {
                    float t = WheatNow() * 0.016 * _CloudSpeed;
                    float2 windDir = WheatWindDir();
                    float2 cloudUV = dir.xz / (dir.y + 0.22) * 1.05 - windDir * t;

                    half2 bank = tex2D(_FieldNoise, cloudUV * .31).rg;
                    half wisps = tex2D(_FieldNoise, cloudUV * .83).r;
                    half cBase = bank.r * .74h + wisps * .26h;
                    half threshold = lerp(.65h, .34h, _CloudCoverage);
                    half cloudShape = smoothstep(threshold, threshold + .19h, cBase);
                    cloudShape *= smoothstep(.015, .15, dir.y);
                    if (cloudShape > .002h)
                    {
                        half litEdge = saturate(.85h + .32h * bank.g - .55h * cBase);
                        half3 cloudShadow = WHEAT_SRGB(0.58h, 0.72h, 0.85h, 0.3017h, 0.4854h, 0.6994h);
                        half3 cloudBright = lerp(
                            WHEAT_SRGB(0.98h, 0.98h, 0.96h, 0.9565h, 0.9565h, 0.9141h),
                            WHEAT_SRGB(1.00h, 0.94h, 0.82h, 1.0000h, 0.8727h, 0.6462h),
                            (half)(sd2 * 0.60 + 0.15));
                        half3 cloudCol = lerp(cloudShadow, cloudBright, litEdge);
                        // Silver lining near the sun
                        cloudCol += WHEAT_SRGB(1.00h, 0.96h, 0.84h, 1.0000h, 0.9141h, 0.6814h) * ((half)sd8 * (1.0h - (half)cloudShape * 0.45h) * 0.32h);

                        sky = lerp(sky, cloudCol, (half)cloudShape * 0.92h);
                    }
                }

                // Distant hazy layered mountain ranges (max ridge elevation ~0.144 rad; skip above horizon band).
                float dyWidth = fwidth(dir.y);
                if (dir.y < 0.18 && _MountainVisibility > 0.001)
                {
                    float az = atan2(dir.x, dir.z);
                    float el = asin(clamp(dir.y, -1.0, 1.0));
                    float px = max(dyWidth, 0.0010);

                    float farH = FarRidgeElevation(az);
                    float farMask = (1.0 - smoothstep(farH - px * 1.5, farH + px * 1.5, el)) * _MountainVisibility;
                    if (farMask > 0.001)
                    {
                        float belowRidge = saturate((farH - el) * 16.0);
                        float valleyShade = WheatNoise2D(float2(az * 7.5, el * 26.0));
                        half3 farTop = WHEAT_SRGB(0.49h, 0.64h, 0.76h, 0.2082h, 0.3746h, 0.5468h) * (0.92h + 0.14h * valleyShade);
                        half3 farMistBase = WHEAT_SRGB(0.79h, 0.86h, 0.86h, 0.5954h, 0.7176h, 0.7176h);
                        half3 farCol = lerp(farTop, farMistBase, smoothstep(0.0, 0.88, belowRidge));
                        farCol = lerp(farCol, WHEAT_SRGB(0.91h, 0.90h, 0.81h, 0.8126h, 0.7931h, 0.6290h), (half)(sd3 * 0.38));
                        sky = lerp(sky, farCol, (half)farMask * 0.88h);
                    }

                    float nearH = NearRidgeElevation(az);
                    float nearMask = (1.0 - smoothstep(nearH - px * 1.5, nearH + px * 1.5, el)) * _MountainVisibility;
                    if (nearMask > 0.001)
                    {
                        float belowRidge = saturate((nearH - el) * 20.0);
                        float hillDetail = WheatNoise2D(float2(az * 11.0 + 3.0, el * 32.0));
                        half3 nearTop = WHEAT_SRGB(0.38h, 0.56h, 0.54h, 0.1190h, 0.2793h, 0.2578h) * (0.90h + 0.16h * hillDetail);
                        half3 nearMistBase = WHEAT_SRGB(0.74h, 0.82h, 0.79h, 0.5156h, 0.6462h, 0.5954h);
                        half3 nearCol = lerp(nearTop, nearMistBase, smoothstep(0.0, 0.92, belowRidge));
                        nearCol = lerp(nearCol, WHEAT_SRGB(0.87h, 0.87h, 0.75h, 0.7361h, 0.7361h, 0.5310h), (half)(sd2 * sqrt(sunDot) * 0.30));
                        sky = lerp(sky, nearCol, (half)nearMask * 0.90h);
                    }
                }

                if (dir.y < 0.05)
                {
                    float el = asin(clamp(dir.y, -1.0, 1.0));
                    half below = 1.0h - smoothstep(-0.02, 0.032, el);
                    if (below > 0.001h)
                    {
                        half3 horizonHaze = WheatSkyColor(normalize(float3(dir.x, 0.02, dir.z)));
                        sky = lerp(sky, horizonHaze, below * 0.50h);
                    }
                }

                half3 skyOut = WheatApplyRuntimeAtmosphere(WheatToneMap(sky));
                if (_WheatScreenCenter.w > 0.001)
                {
                    float3 worldDir = normalize(mul((float3x3)unity_ObjectToWorld, dir));
                    skyOut += WheatFilmSkyGlow(worldDir);
                }
                return half4(WheatSoftClamp(skyOut), 1.0h);
            }
            ENDCG
        }
    }
}
