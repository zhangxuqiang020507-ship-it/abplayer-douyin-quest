#ifndef CRYSTAL_GROTTO_COMMON_INCLUDED
#define CRYSTAL_GROTTO_COMMON_INCLUDED
#include "UnityCG.cginc"

// Globals published by GrottoGlow and GrottoScreenLink.
float _GrottoTime;
float4 _GrottoPulse;           // x: film luminance, y: surge after cuts and flashes, z: wave age (s), w: wave strength
float4 _GrottoGlow;            // x: glow brightness, y: breathing depth, z: film tint, w: wave speed (m/s)
float4 _GrottoWaveOrigin;      // xyz: where light waves start
float4 _GrottoOculus;          // xyz: centre of the opening in the roof, w: its radius
float4 _GrottoMoon;            // xyz: direction toward the moon, w: moonlight strength
float _GrottoBake;             // 1 while the reflection cubemap is rendered
samplerCUBE _GrottoReflection; // Static view of the cave, stored at GROTTO_BAKE_SCALE of its brightness.
sampler2D _GrottoScreenTex;    // Small mipmapped copy of the film frame.
float4 _GrottoScreenCenter;    // xyz: world centre, w: 1 while a film is linked.
float4 _GrottoScreenRight;     // xyz: half-width vector.
float4 _GrottoScreenUp;        // xyz: half-height vector.
float4 _GrottoScreenParams;    // x: brightness, y: lod of the average texel, w: texture width.

#define GROTTO_BAKE_SCALE 0.25

float GrottoHash12(float2 p)
{
    float3 p3 = frac(p.xyx * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

float2 GrottoHash22(float2 p)
{
    float3 p3 = frac(p.xyx * float3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.xx + p3.yz) * p3.zy);
}

half3 GrottoFilmAverage()
{
    if (_GrottoScreenCenter.w < 0.5) return 0;
    return tex2Dlod(_GrottoScreenTex, float4(0.5, 0.5, 0, _GrottoScreenParams.y)).rgb * _GrottoScreenParams.x;
}

// A ring of light that leaves the screen after a cut or flash and fades as it spreads.
half GrottoWave(float3 p)
{
    if (_GrottoPulse.w <= 0.0005) return 0;
    float front = _GrottoPulse.z * _GrottoGlow.w;
    float x = (distance(p, _GrottoWaveOrigin.xyz) - front) / (0.9 + front * 0.12);
    return _GrottoPulse.w * exp(-x * x) * exp(-_GrottoPulse.z * 0.3);
}

// How brightly an emitter glows right now. Each emitter breathes on its own phase.
half GrottoGlowLevel(float phase, float3 p)
{
    half breath = 1 + _GrottoGlow.y * sin(_GrottoTime * 0.8 + phase * 6.2831853);
    return _GrottoGlow.x * (breath + _GrottoPulse.x * 0.3 + _GrottoPulse.y * 1.2 + GrottoWave(p) * 2.0);
}

// The palette leans toward the film's colour; dark films leave it alone.
half3 GrottoTint(half3 tint)
{
    half3 film = GrottoFilmAverage();
    half peak = max(film.r, max(film.g, film.b));
    half3 hue = film / max(peak, 1e-3);
    half tintPeak = max(tint.r, max(tint.g, tint.b));
    return lerp(tint, hue * tintPeak, _GrottoGlow.z * saturate(peak * 5));
}

half3 GrottoEnvironment(float3 dir, float lod)
{
    return texCUBElod(_GrottoReflection, float4(dir, lod)).rgb * (1.0 / GROTTO_BAKE_SCALE);
}

// Where a ray meets the screen.
//   spread:   angular blur in radians; the blur in metres grows with travel.
//   minLod:   lowest mip used, so lettering never survives.
//   edgeSoft: metres over which the frame fades out at its borders.
bool GrottoScreenHit(float3 origin, float3 dir, float spread, float minLod, float edgeSoft,
                     out float2 uv, out half cover, out float lod, out float blur)
{
    uv = 0.5; cover = 0; lod = 0; blur = 0;
    if (_GrottoScreenCenter.w < 0.5) return false;
    float3 right = _GrottoScreenRight.xyz;
    float3 up = _GrottoScreenUp.xyz;
    float3 n = cross(right, up);
    float facing = dot(dir, n);
    if (abs(facing) < 1e-6) return false;
    float travel = dot(_GrottoScreenCenter.xyz - origin, n) / facing;
    if (travel <= 0) return false;
    float3 q = origin + dir * travel - _GrottoScreenCenter.xyz;
    float2 extent = float2(length(right), length(up));
    float2 local = float2(dot(q, right), dot(q, up)) / (extent * extent);
    float2 inside = (1 - abs(local)) * extent;
    blur = spread * travel;
    float soft = edgeSoft + blur;
    // Most of the fade sits inside the frame, and smoothly fades to zero as travel -> 0+.
    cover = smoothstep(-0.35 * soft, soft, min(inside.x, inside.y)) * smoothstep(0.0, 0.45, travel);
    lod = max(minLod, log2(max(1.0, blur / (2.0 * extent.x) * _GrottoScreenParams.w)));
    uv = saturate(local * 0.5 + 0.5);
    return true;
}

// One blurred sample of the film along a ray. rgb is weighted by coverage.
half4 GrottoScreenGlint(float3 origin, float3 dir, float spread, float minLod, float edgeSoft)
{
    float2 uv; half cover; float lod, blur;
    if (!GrottoScreenHit(origin, dir, spread, minLod, edgeSoft, uv, cover, lod, blur)) return 0;
    return half4(tex2Dlod(_GrottoScreenTex, float4(uv, 0, lod)).rgb * (_GrottoScreenParams.x * cover), cover);
}

// Three samples smeared along the screen's vertical axis, which on water is the line of sight.
half4 GrottoScreenStreak(float3 origin, float3 dir, float spread, float minLod, float edgeSoft, float stretch)
{
    float2 uv; half cover; float lod, blur;
    if (!GrottoScreenHit(origin, dir, spread, minLod, edgeSoft, uv, cover, lod, blur)) return 0;
    float2 smear = float2(0, (stretch + blur * 0.5) / (2.0 * length(_GrottoScreenUp.xyz)));
    half3 frame = tex2Dlod(_GrottoScreenTex, float4(uv, 0, lod)).rgb * 0.4h
                + tex2Dlod(_GrottoScreenTex, float4(saturate(uv + smear), 0, lod + 0.5)).rgb * 0.3h
                + tex2Dlod(_GrottoScreenTex, float4(saturate(uv - smear), 0, lod + 0.5)).rgb * 0.3h;
    return half4(frame * (_GrottoScreenParams.x * cover), cover);
}

// The screen treated as one area light at its centre.
half3 GrottoFilmIrradiance(float3 p, float3 n)
{
    if (_GrottoScreenCenter.w < 0.5) return 0;
    float3 toScreen = _GrottoScreenCenter.xyz - p;
    float d2 = dot(toScreen, toScreen);
    float3 l = toScreen * rsqrt(d2);
    float3 sn = normalize(cross(_GrottoScreenRight.xyz, _GrottoScreenUp.xyz));
    float area = 4.0 * length(_GrottoScreenRight.xyz) * length(_GrottoScreenUp.xyz);
    return GrottoFilmAverage() * (saturate(dot(n, l)) * abs(dot(sn, l)) * area / (3.14159 * (d2 + area * 0.25)));
}

// Moonlight falling through the opening in the roof.
half GrottoMoonlight(float3 p, float3 n)
{
    float3 m = _GrottoMoon.xyz;
    float3 v = _GrottoOculus.xyz - p;
    float along = dot(v, m);
    float r = _GrottoOculus.w * (1 + along * 0.03);
    half beam = smoothstep(r * 1.2, r * 0.7, length(v - m * along)) * step(0, along);
    return _GrottoMoon.w * beam * saturate(dot(n, m));
}

// Dark mist that gathers low over the floor and the water.
half3 GrottoFog(half3 c, float3 world, float dist)
{
    float low = exp(-max(world.y + 0.1, 0) * 1.2);
    float f = 1 - exp(-dist * (0.018 + 0.04 * low));
    half3 haze = half3(0.0025h, 0.008h, 0.011h) * (1 + _GrottoPulse.y * 2 + GrottoWave(world) * 2)
               + GrottoFilmAverage() * 0.01h;
    return lerp(c, haze, f);
}

half3 GrottoStarLayer(float2 g, float key, float pixel, float density, float radius, float gain)
{
    float2 cell = floor(g);
    float2 id = cell + key;
    float h = GrottoHash12(id);
    float2 offset = g - cell - (GrottoHash22(id + 17.0) * 0.6 + 0.2);
    float hb = GrottoHash12(id + 41.0);
    float r = radius * (0.4 + hb);
    float w2 = r * r + pixel * pixel * 0.45;
    float twinkle = 0.75 + 0.25 * sin(_GrottoTime * (1.1 + h * 31.0) + hb * 50.0);
    float lum = gain * (0.15 + hb * hb * hb) * twinkle * (r * r / w2) * exp(-dot(offset, offset) / w2);
    return lerp(half3(0.62h, 0.74h, 1.0h), half3(1.0h, 0.86h, 0.68h), GrottoHash12(id + 73.0)) * (lum * step(h, density));
}

// Night sky seen through the opening.
half3 GrottoSky(float3 d, float pixel)
{
    float y = saturate(d.y);
    half3 c = lerp(half3(0.012h, 0.020h, 0.045h), half3(0.002h, 0.004h, 0.014h), sqrt(y));
    float m = saturate(dot(d, _GrottoMoon.xyz));
    c += half3(0.05h, 0.07h, 0.12h) * (pow(m, 24) * _GrottoMoon.w);
    float3 a = abs(d);
    float2 f; float face;
    if (a.x >= a.y && a.x >= a.z) { f = d.yz / a.x; face = d.x > 0 ? 0 : 1; }
    else if (a.y >= a.z) { f = d.xz / a.y; face = d.y > 0 ? 2 : 3; }
    else { f = d.xy / a.z; face = d.z > 0 ? 4 : 5; }
    c += GrottoStarLayer(f * 60.0, face * 977.0 + 1.0, pixel * 60.0, 0.3, 0.03, 1.2)
       + GrottoStarLayer(f * 160.0, face * 977.0 + 500.0, pixel * 160.0, 0.25, 0.05, 0.3);
    return c;
}

half4 GrottoOutput(half3 c)
{
    return half4(c * lerp(1.0, GROTTO_BAKE_SCALE, _GrottoBake), 1);
}
#endif
