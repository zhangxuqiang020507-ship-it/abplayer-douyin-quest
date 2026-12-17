#ifndef OBSIDIAN_LAKE_COMMON_INCLUDED
#define OBSIDIAN_LAKE_COMMON_INCLUDED
#include "UnityCG.cginc"

// Globals published by LakeSky and LakeScreenLink.
sampler2D _LakeSkyTex;          // Upper hemisphere. rgb: sky without ridges, a: ridge mask.
float _LakeTime;
float4x4 _LakeCelestial;        // World direction -> rotating star frame.
sampler2D _LakeScreenTex;       // Small mipmapped copy of the film frame.
float4 _LakeScreenCenter;       // xyz: world centre, w: 1 while a film is linked.
float4 _LakeScreenRight;        // xyz: half-width vector.
float4 _LakeScreenUp;           // xyz: half-height vector.
float4 _LakeScreenParams;       // x: brightness, y: lod of the average texel, z: halo, w: texture width.

// The sky texture stores elevation with a square-root curve so the horizon,
// where the ridges and the brightest reflections sit, gets most of the rows.
float2 LakeSkyUV(float3 d)
{
    float az = atan2(d.x, d.z);
    float el = asin(saturate(d.y));
    return float2(az * 0.15915494 + 0.5, sqrt(el * 0.63661977));
}

float3 LakeSkyDirection(float2 uv)
{
    float az = (uv.x - 0.5) * 6.2831853;
    float el = uv.y * uv.y * 1.5707963;
    float c = cos(el);
    return float3(sin(az) * c, sin(el), cos(az) * c);
}

// Elevation of the distant ridge line, in radians. Integer harmonics keep it seamless.
float LakeRidge(float az)
{
    return 0.045 + 0.022 * sin(az * 2.0 + 1.3) + 0.014 * sin(az * 5.0 + 0.4)
         + 0.007 * sin(az * 11.0 + 2.1) + 0.0035 * sin(az * 23.0 + 0.7) + 0.0015 * sin(az * 53.0 + 1.9);
}

half3 LakeMountainColor() { return half3(0.0014h, 0.0020h, 0.0034h); }

half3 LakeSkyBase(float3 d)
{
    float y = saturate(d.y);
    half3 c = lerp(half3(0.011h, 0.020h, 0.030h), half3(0.0010h, 0.0019h, 0.0060h), pow(y, 0.45));
    return c + half3(0.004h, 0.011h, 0.007h) * exp(-y * 16.0);
}

float LakeHash12(float2 p)
{
    float3 p3 = frac(p.xyx * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

float2 LakeHash22(float2 p)
{
    float3 p3 = frac(p.xyx * float3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.xx + p3.yz) * p3.zy);
}

// Point stars in cells on the faces of a cube. Each star is widened to at
// least one pixel and dimmed by the same factor, so it does not shimmer.
half3 LakeStarLayer(float2 g, float key, float pixel, float density, float rMin, float rMax, float gain, float time)
{
    float2 cell = floor(g);
    float2 id = cell + key;
    float h = LakeHash12(id);
    float2 centre = LakeHash22(id + 17.0) * 0.6 + 0.2;
    float2 offset = g - cell - centre;
    float hb = LakeHash12(id + 41.0);
    float r = lerp(rMin, rMax, hb * hb);
    float w2 = r * r + pixel * pixel * 0.45;
    float twinkle = 0.72 + 0.28 * sin(time * (1.1 + h * 37.0) + hb * 50.0);
    float lum = gain * (0.15 + hb * hb * hb) * twinkle * (r * r / w2) * exp(-dot(offset, offset) / w2);
    half3 tint = lerp(half3(0.62h, 0.74h, 1.0h), half3(1.0h, 0.84h, 0.64h), LakeHash12(id + 73.0));
    return tint * (lum * step(h, density));
}

half3 LakeStars(float3 d, float pixelAngle, float time)
{
    float3 a = abs(d);
    float2 f; float face;
    if (a.x >= a.y && a.x >= a.z) { f = d.yz / a.x; face = d.x > 0 ? 0 : 1; }
    else if (a.y >= a.z) { f = d.xz / a.y; face = d.y > 0 ? 2 : 3; }
    else { f = d.xy / a.z; face = d.z > 0 ? 4 : 5; }
    return LakeStarLayer(f * 150.0, face * 977.0 + 1.0, pixelAngle * 150.0, 0.10, 0.04, 0.09, 0.22, time)
         + LakeStarLayer(f * 44.0, face * 977.0 + 500.0, pixelAngle * 44.0, 0.13, 0.012, 0.03, 1.6, time);
}

// Single bright star layer for rippled water reflections (faint 150x stars dissolve below water roughness).
half3 LakeStarsReflection(float3 d, float pixelAngle, float time)
{
    float3 a = abs(d);
    float2 f; float face;
    if (a.x >= a.y && a.x >= a.z) { f = d.yz / a.x; face = d.x > 0 ? 0 : 1; }
    else if (a.y >= a.z) { f = d.xz / a.y; face = d.y > 0 ? 2 : 3; }
    else { f = d.xy / a.z; face = d.z > 0 ? 4 : 5; }
    return LakeStarLayer(f * 44.0, face * 977.0 + 500.0, pixelAngle * 44.0, 0.13, 0.012, 0.03, 1.6, time);
}

half3 LakeFilmAverage()
{
    if (_LakeScreenCenter.w < 0.5) return 0;
    return tex2Dlod(_LakeScreenTex, float4(0.5, 0.5, 0, _LakeScreenParams.y)).rgb * _LakeScreenParams.x;
}

half3 LakeSkyReflection(float3 d, float lod)
{
    if (d.y <= 0.0) return LakeMountainColor();
    half4 s = tex2Dlod(_LakeSkyTex, float4(LakeSkyUV(d), 0, lod));
    return lerp(s.rgb, LakeMountainColor(), s.a);
}

// Film light carried by a ray. rgb is already weighted by coverage; a is how
// much of the ray the screen blocks.
//   spread:   angular blur in radians; the blur in metres grows with travel.
//   minLod:   lowest mip used, so lettering and fine detail never survive.
//   stretch:  metres of extra smear along the screen's vertical axis. On water
//             that axis is the line of sight, where real reflections streak.
//   edgeSoft: metres over which the reflected frame fades out at its borders.
half4 LakeScreenAlongRayWithAvg(float3 origin, float3 dir, float spread, float minLod, float stretch, float edgeSoft, half3 filmAvg)
{
    if (_LakeScreenCenter.w < 0.5) return 0;
    float3 right = _LakeScreenRight.xyz;
    float3 up = _LakeScreenUp.xyz;
    float3 n = cross(right, up);
    float facing = dot(dir, n);
    if (abs(facing) < 1e-6) return 0;
    float travel = dot(_LakeScreenCenter.xyz - origin, n) / facing;
    if (travel <= 0) return 0;
    // Fade reflection and halo smoothly to zero as surface points approach the screen plane
    // (travel -> 0+), preventing a razor-sharp horizontal cutoff across foreground water.
    float travelFade = smoothstep(0.0, 0.75, travel);
    float3 q = origin + dir * travel - _LakeScreenCenter.xyz;
    float2 extent = float2(length(right), length(up));
    float2 local = float2(dot(q, right), dot(q, up)) / (extent * extent);
    float2 inside = (1 - abs(local)) * extent;
    float edge = min(inside.x, inside.y);
    float blur = spread * travel;
    float soft = edgeSoft + blur;
    // Most of the fade sits inside the frame, so the border never reads as a cut.
    half cover = smoothstep(-0.35 * soft, soft, edge) * travelFade;
    half3 frame = 0;
    if (cover > 0.001h)
    {
        float lod = max(minLod, log2(max(1.0, blur / (2.0 * extent.x) * _LakeScreenParams.w)));
        float2 uv = saturate(local * 0.5 + 0.5);
        float2 smear = float2(0, (stretch + blur * 0.5) / (2.0 * extent.y));
        frame = tex2Dlod(_LakeScreenTex, float4(uv, 0, lod)).rgb * 0.4h
              + tex2Dlod(_LakeScreenTex, float4(saturate(uv + smear), 0, lod + 0.5)).rgb * 0.3h
              + tex2Dlod(_LakeScreenTex, float4(saturate(uv - smear), 0, lod + 0.5)).rgb * 0.3h;
        frame *= _LakeScreenParams.x;
    }
    float2 outside = max(abs(local) - 1.0, 0.0) * extent;
    float outDist = length(outside);
    half halo = _LakeScreenParams.z * exp(-outDist / (0.35 + soft * 1.15)) * (1 - cover) * travelFade;
    return half4(frame * cover + filmAvg * halo, cover);
}

half4 LakeScreenAlongRay(float3 origin, float3 dir, float spread, float minLod, float stretch, float edgeSoft)
{
    return LakeScreenAlongRayWithAvg(origin, dir, spread, minLod, stretch, edgeSoft, LakeFilmAverage());
}

// The screen treated as one area light at its centre.
half3 LakeFilmIrradianceWithAvg(float3 p, float3 n, half3 filmAvg)
{
    if (_LakeScreenCenter.w < 0.5) return 0;
    float3 toScreen = _LakeScreenCenter.xyz - p;
    float d2 = dot(toScreen, toScreen);
    float3 l = toScreen * rsqrt(d2);
    float3 sn = normalize(cross(_LakeScreenRight.xyz, _LakeScreenUp.xyz));
    float area = 4.0 * length(_LakeScreenRight.xyz) * length(_LakeScreenUp.xyz);
    return filmAvg * (saturate(dot(n, l)) * abs(dot(sn, l)) * area / (3.14159 * (d2 + area * 0.25)));
}

half3 LakeFilmIrradiance(float3 p, float3 n)
{
    return LakeFilmIrradianceWithAvg(p, n, LakeFilmAverage());
}
#endif
