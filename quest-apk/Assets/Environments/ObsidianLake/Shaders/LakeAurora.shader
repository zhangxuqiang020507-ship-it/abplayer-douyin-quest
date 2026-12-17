Shader "Hidden/Obsidian Lake/Aurora Sky"
{
    Properties
    {
        [NoScaleOffset] _NoiseTex ("Noise", 2D) = "gray" {}
        _AuroraScale ("Curtain scale", Float) = 20
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #include "LakeCommon.cginc"
            #define STEPS 14

            sampler2D _NoiseTex;
            float _AuroraScale, _AuroraBrightness, _AuroraFilmTint, _AuroraAngle, _AuroraClock;

            struct Raster { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            Raster vert(float4 vertex : POSITION, float2 uv : TEXCOORD0)
            {
                Raster o;
                o.pos = UnityObjectToClipPos(vertex);
                o.uv = uv;
                return o;
            }

            float Sq(float x) { return x * x; }

            // Arcs are level sets of a warped noise field on a horizontal sheet.
            // Every slab samples the same field, so a fold seen through several
            // slabs reads as one vertical curtain with coherent rays.
            float Curtain(float2 p, float2 gx, float2 gy, float t)
            {
                float2 warp = tex2Dgrad(_NoiseTex, p * 0.012 + t * float2(0.004, 0.0015), gx * 0.012, gy * 0.012).rg - 0.5;
                float2 q = p + warp * 18.0;
                float v = tex2Dgrad(_NoiseTex, q * 0.0045 + t * float2(-0.0008, 0.0005), gx * 0.0045, gy * 0.0045).b;
                float arcs = exp(-Sq((v - 0.58) * 20.0)) + 0.6 * exp(-Sq((v - 0.40) * 27.0));
                // Wider gradients drop the finest octave, which would read as grain once the sky texture is magnified.
                float rays = tex2Dgrad(_NoiseTex, q * 0.09 + float2(t * 0.012, 0), gx * 0.3, gy * 0.3).r;
                return arcs * (0.25 + 1.2 * rays * rays);
            }

            float3 ToHsv(float3 c)
            {
                float4 k = float4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);
                float4 p = c.g < c.b ? float4(c.bg, k.wz) : float4(c.gb, k.xy);
                float4 q = c.r < p.x ? float4(p.xyw, c.r) : float4(c.r, p.yzx);
                float d = q.x - min(q.w, q.y);
                return float3(abs(q.z + (q.w - q.y) / (6.0 * d + 1e-6)), d / (q.x + 1e-6), q.x);
            }

            float3 FromHsv(float3 c)
            {
                float3 p = abs(frac(c.xxx + float3(1.0, 2.0 / 3.0, 1.0 / 3.0)) * 6.0 - 3.0);
                return c.z * lerp(1.0, saturate(p - 1.0), c.y);
            }

            half3 MilkyWay(float3 cd)
            {
                float b = dot(cd, float3(0.36, 0.27, 0.89));
                float band = exp(-b * b * 26.0) * (1.0 - 0.55 * exp(-b * b * 420.0));
                return half3(0.0075h, 0.0085h, 0.0125h) * band;
            }

            half4 frag(Raster i) : SV_Target
            {
                float3 d = LakeSkyDirection(i.uv);
                float3 cd = mul((float3x3)_LakeCelestial, d);
                half3 sky = LakeSkyBase(d) + MilkyWay(cd) * smoothstep(0.0, 0.2, d.y);

                // Compute screen-space gradients outside the horizon branch so quad derivatives stay valid.
                float s, c;
                sincos(_AuroraAngle, s, c);
                float2 flat = d.xz / (d.y + 0.03);
                float2 sheet = float2(c * flat.x - s * flat.y, s * flat.x + c * flat.y) * _AuroraScale;
                float2 gx = ddx(sheet), gy = ddy(sheet);

                half3 aurora = 0;
                if (d.y > 0.002 && _AuroraBrightness > 0.001)
                {
                    [unroll] for (int k = 0; k < STEPS; k++)
                    {
                        float f = (k + 0.5) / STEPS;
                        float h = 1.0 + f * 1.15;
                        float curtain = Curtain(sheet * h, gx * h, gy * h, _AuroraClock);
                        half3 tint = lerp(half3(0.06h, 1.0h, 0.42h), half3(0.10h, 0.62h, 0.95h), smoothstep(0.15, 0.6, f));
                        tint = lerp(tint, half3(0.72h, 0.16h, 0.80h), smoothstep(0.5, 1.0, f));
                        aurora += tint * (curtain * exp2(-f * 3.2) * smoothstep(0.0, 0.08, f + 0.02));
                    }
                    aurora *= smoothstep(0.0, 0.16, d.y) * _AuroraBrightness * (2.2 / STEPS);

                    // One hue rotation for the whole sky, measured from the green base of the
                    // curtains. Mixing colours directly greys out complementary pairs, and a
                    // film hue opposite to green fades the turn out instead of flipping it.
                    if (_AuroraFilmTint > 0.001 && _LakeScreenCenter.w >= 0.5)
                    {
                        float3 film = ToHsv(LakeFilmAverage());
                        float turn = frac(film.x - 0.40 + 0.5) - 0.5;
                        float follow = _AuroraFilmTint * smoothstep(0.08, 0.35, film.y) * smoothstep(0.01, 0.06, film.z)
                                     * (1 - smoothstep(0.32, 0.46, abs(turn)));
                        float3 hsv = ToHsv(aurora);
                        hsv.x = frac(hsv.x + turn * follow);
                        aurora = FromHsv(hsv);
                    }
                }

                float el = i.uv.y * i.uv.y * 1.5707963;
                float ridge = LakeRidge(atan2(d.x, d.z));
                float aa = 3.14159 * max(i.uv.y, 0.02) / 128.0 * 1.5;
                half mountain = 1 - smoothstep(ridge - aa, ridge + aa, el);
                return half4(sky + aurora, mountain);
            }
            ENDCG
        }
    }
}
