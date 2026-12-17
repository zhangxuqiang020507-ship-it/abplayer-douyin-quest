#ifndef WHEAT_MEADOW_ATMOSPHERE_INCLUDED
#define WHEAT_MEADOW_ATMOSPHERE_INCLUDED
#include "UnityCG.cginc"

float _WheatTime;
float _WheatWindSpeed;
float _WheatWindStrength;
float _WheatFogDensity;
float _WheatGoldenMix;
float _WheatExposure;
float4 _WheatScreenTint;    // rgb: linear film tint, a: blend weight (0..1)
float4 _WheatScreenCenter;  // xyz: world center, w: spatial light strength
float4 _WheatScreenRight;   // xyz: half-width vector
float4 _WheatScreenUp;      // xyz: half-height vector
sampler2D _WheatScreenEdgeTex;
float _ABPlayerGlassCapture; // >0.5 during low-res blurred frosted-glass cubemap capture

// Compile-time sRGB->Linear helper for constant colors (eliminates runtime pow() on Quest).
#ifdef UNITY_COLORSPACE_GAMMA
    #define WHEAT_SRGB(r, g, b, lr, lg, lb) half3(r, g, b)
#else
    #define WHEAT_SRGB(r, g, b, lr, lg, lb) half3(lr, lg, lb)
#endif

inline half WheatExposure()
{
    return _WheatExposure > 0.001 ? (half)_WheatExposure : 1.0h;
}

inline half3 WheatSampleScreenDirColor(float3 rel, float3 rDir, float3 uDir, float rLen, float uLen)
{
    float lx = dot(rel, rDir);
    float ly = dot(rel, uDir);
    float2 scaled = float2(lx * (uLen + 0.0001) / max(rLen, 0.05), ly);
    float2 ab = abs(scaled);
    float denom = max(max(ab.x, ab.y), 0.0001);
    float z = sign(scaled.x) * sign(scaled.y) * min(ab.x, ab.y) / denom;
    float u = ab.y < ab.x
        ? (scaled.x < 0.0 ? 0.125 : 0.625) - 0.125 * z
        : (scaled.y > 0.0 ? 0.375 : 0.875) + 0.125 * z;
    half3 edgeCol = tex2Dlod(_WheatScreenEdgeTex, float4(u, 0.5, 0.0, 0.0)).rgb;
    half edgePeak = max(edgeCol.r, max(edgeCol.g, edgeCol.b));
    half radial = smoothstep(0.15, 0.90, length(float2(lx / max(rLen, 0.1), ly / max(uLen, 0.1))));
    half3 baseCol = _WheatScreenTint.rgb;
    return lerp(baseCol, max(edgeCol, baseCol * 0.45h), radial * 0.72h * saturate(edgePeak * 4.0h));
}

inline half3 WheatFilmGroundLight(float3 worldPos, half3 surfaceAlbedo)
{
    if (_WheatScreenCenter.w <= 0.001) return 0;
    float3 right = _WheatScreenRight.xyz;
    float3 up = _WheatScreenUp.xyz;
    float rLen = max(length(right), 0.1);
    float uLen = max(length(up), 0.1);
    float3 rDir = right / rLen;
    float3 uDir = up / uLen;
    float3 sn = normalize(cross(rDir, uDir));
    float3 front = dot(_WorldSpaceCameraPos - _WheatScreenCenter.xyz, sn) > 0 ? sn : -sn;
    float3 rel = worldPos - _WheatScreenCenter.xyz;
    float2 cl = clamp(float2(dot(rel, rDir), dot(rel, uDir)), -float2(rLen, uLen), float2(rLen, uLen));
    float3 closest = _WheatScreenCenter.xyz + rDir * cl.x + uDir * cl.y;
    float3 toScreen = closest - worldPos;
    float dist2 = dot(toScreen, toScreen);
    float dist = sqrt(max(dist2, 0.04));
    float areaScale = max(0.85, rLen * uLen * 4.0);
    float atten = (areaScale / (dist2 + 1.15 + areaScale * 0.35)) * exp(-dist / 22.0);
    float frontLobe = lerp(0.55, 1.0, smoothstep(-0.55, 0.35, dot(-toScreen / dist, front)));
    half3 filmCol = WheatSampleScreenDirColor(rel, rDir, uDir, rLen, uLen);
    return filmCol * (surfaceAlbedo * 1.95h + 0.05h) * (half)(atten * frontLobe * _WheatScreenCenter.w);
}

inline half3 WheatFilmMistLight(float3 worldPos, float3 viewDir)
{
    if (_WheatScreenCenter.w <= 0.001) return 0;
    float3 right = _WheatScreenRight.xyz;
    float3 up = _WheatScreenUp.xyz;
    float rLen = max(length(right), 0.1);
    float uLen = max(length(up), 0.1);
    float3 rDir = right / rLen;
    float3 uDir = up / uLen;
    float3 rel = worldPos - _WheatScreenCenter.xyz;
    float2 cl = clamp(float2(dot(rel, rDir), dot(rel, uDir)), -float2(rLen, uLen), float2(rLen, uLen));
    float3 closest = _WheatScreenCenter.xyz + rDir * cl.x + uDir * cl.y;
    float3 toScreen = closest - worldPos;
    float dist2 = dot(toScreen, toScreen);
    float dist = sqrt(max(dist2, 0.04));
    float mistAtten = (2.25 / (1.0 + dist2 * 0.065)) * exp(-dist / 22.0);
    float3 toCenter = normalize(_WheatScreenCenter.xyz - _WorldSpaceCameraPos);
    float align = saturate(dot(viewDir, toCenter));
    float forwardScatter = 0.48 + 0.52 * (align * align);
    half3 filmCol = WheatSampleScreenDirColor(rel, rDir, uDir, rLen, uLen);
    return filmCol * (half)(mistAtten * forwardScatter * _WheatScreenCenter.w * 0.42);
}

// Combined surface bounce + atmospheric mist bounce with a single screen-edge texture fetch.
inline half3 WheatFilmSurfaceAndMistLight(float3 worldPos, float3 viewDir, half3 surfaceAlbedo, half airTransmittance)
{
    if (_WheatScreenCenter.w <= 0.001) return 0;
    float3 right = _WheatScreenRight.xyz;
    float3 up = _WheatScreenUp.xyz;
    float rLen = max(length(right), 0.1);
    float uLen = max(length(up), 0.1);
    float3 rDir = right / rLen;
    float3 uDir = up / uLen;
    float3 sn = normalize(cross(rDir, uDir));
    float3 front = dot(_WorldSpaceCameraPos - _WheatScreenCenter.xyz, sn) > 0 ? sn : -sn;
    float3 rel = worldPos - _WheatScreenCenter.xyz;
    float2 cl = clamp(float2(dot(rel, rDir), dot(rel, uDir)), -float2(rLen, uLen), float2(rLen, uLen));
    float3 closest = _WheatScreenCenter.xyz + rDir * cl.x + uDir * cl.y;
    float3 toScreen = closest - worldPos;
    float dist2 = dot(toScreen, toScreen);
    float clampedDist2 = max(dist2, 0.04);
    float invDist = rsqrt(clampedDist2);
    float dist = clampedDist2 * invDist;
    float expDist = exp(-dist * 0.04545455);
    float areaScale = max(0.85, rLen * uLen * 4.0);
    float groundAtten = (areaScale / (dist2 + 1.15 + areaScale * 0.35)) * expDist;
    float frontLobe = lerp(0.55, 1.0, smoothstep(-0.55, 0.35, dot(-toScreen * invDist, front)));
    float mistAtten = (2.25 / (1.0 + dist2 * 0.065)) * expDist;
    float3 toCenter = normalize(_WheatScreenCenter.xyz - _WorldSpaceCameraPos);
    float align = saturate(dot(viewDir, toCenter));
    float forwardScatter = 0.48 + 0.52 * (align * align);
    half3 filmCol = WheatSampleScreenDirColor(rel, rDir, uDir, rLen, uLen);
    half strength = (half)_WheatScreenCenter.w;
    half3 groundBounce = (surfaceAlbedo * 1.95h + 0.05h) * (half)(groundAtten * frontLobe) * airTransmittance;
    half mistTerm = (half)(mistAtten * forwardScatter * 0.252) * (1.0h - airTransmittance);
    return filmCol * (groundBounce + mistTerm) * strength;
}

inline half3 WheatFilmSkyGlow(float3 worldDir)
{
    if (_WheatScreenCenter.w <= 0.001) return 0;
    float3 right = _WheatScreenRight.xyz;
    float3 up = _WheatScreenUp.xyz;
    float rLen = max(length(right), 0.1);
    float uLen = max(length(up), 0.1);
    float3 rDir = right / rLen;
    float3 uDir = up / uLen;
    float3 toCenter = normalize(_WheatScreenCenter.xyz - _WorldSpaceCameraPos);
    float align = saturate(dot(worldDir, toCenter));
    float a2 = align * align;
    float a3 = a2 * align;
    float a5 = a3 * a2;
    half glow = (half)(a3 * 0.22 + (a5 * a5) * 0.12);
    half3 filmCol = WheatSampleScreenDirColor(worldDir * 6.0, rDir, uDir, rLen, uLen);
    return filmCol * (glow * (half)_WheatScreenCenter.w);
}

inline half3 WheatApplyRuntimeAtmosphere(half3 col)
{
    half3 c = col * WheatExposure();
    if (_WheatScreenTint.a > 0.001)
    {
        half lum = dot(c, half3(0.2126h, 0.7152h, 0.0722h));
        half3 relit = c * 0.58h + _WheatScreenTint.rgb * max(lum * 1.10h, 0.015h);
        c = lerp(c, relit, saturate((half)_WheatScreenTint.a) * 0.50h);
    }
    return c;
}

inline half3 WheatSoftClamp(half3 c)
{
    return c / (1.0h + max(c, 0.0h) * 0.14h);
}

inline half3 WheatSRGB(half r, half g, half b)
{
    #ifdef UNITY_COLORSPACE_GAMMA
        return half3(r, g, b);
    #else
        return pow(max(half3(r, g, b), 0.0001h), 2.2h);
    #endif
}

// Gentle filmic shoulder so sunlit tips glow creamy gold instead of clipping harshly in Built-in pipeline.
inline half3 WheatToneMap(half3 c)
{
    c = max(c, 0.0h);
    #ifdef UNITY_COLORSPACE_GAMMA
        return c / (1.0h + c * 0.22h);
    #else
        half3 a = c * (2.51h * c + 0.03h);
        half3 b = c * (2.43h * c + 0.59h) + 0.14h;
        return saturate(a / b);
    #endif
}

inline float WheatNow()
{
    return _WheatTime > -0.5 ? _WheatTime : _Time.y;
}

inline float WheatWindSpeed()
{
    return _WheatWindSpeed > 0.001 ? _WheatWindSpeed : 1.0;
}

inline float WheatWindStrength()
{
    return _WheatWindStrength > 0.001 ? _WheatWindStrength : 1.0;
}

inline float WheatFogScale()
{
    return _WheatFogDensity > 0.001 ? _WheatFogDensity : 1.0;
}

inline float3 WheatSunDir()
{
    // Pre-normalized normalize(float3(0.58, 0.34, 0.74)).
    return float3(0.58011603, 0.34006802, 0.74014804);
}

inline float2 WheatWindDir()
{
    // Pre-normalized normalize(float2(0.84, 0.54)).
    return float2(0.8411785, 0.5407576);
}

inline float3 WheatLocalEye()
{
    return mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1.0)).xyz;
}

float WheatHash12(float2 p)
{
    float3 p3 = frac(p.xyx * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

float WheatNoise2D(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = WheatHash12(i);
    float b = WheatHash12(i + float2(1.0, 0.0));
    float c = WheatHash12(i + float2(0.0, 1.0));
    float d = WheatHash12(i + float2(1.0, 1.0));
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

// Macro field variation (0..1): x = golden wheat patches, y = lush emerald moisture patches.
float2 WheatMacroField(float2 xz)
{
    float warm = WheatNoise2D(xz * 0.036 + float2(3.1, 7.4));
    float lush = WheatNoise2D(xz * 0.062 + float2(-11.2, 5.7));
    return float2(smoothstep(0.18, 0.82, warm), smoothstep(0.14, 0.86, lush));
}

// One continuous front across the geometry-to-canopy transition.
float WheatGust(float2 xz)
{
    float t = WheatNow() * WheatWindSpeed();
    float along = dot(xz, WheatWindDir());
    float across = dot(xz, float2(-0.5407576, 0.8411785));
    float warp = sin(across * .41 + along * .13 - t * .54);
    float front = sin(along * .78 - t * 1.65 + warp * 1.55);
    return saturate(.44 + .38 * front + .18 * sin(.29 * along + .32 * across - t * .83));
}

// Painterly Breath-of-the-Wild morning sky gradient.
half3 WheatSkyColor(float3 dir)
{
    float y = saturate(dir.y);
    float3 sunDir = WheatSunDir();
    float sunDot = saturate(dot(dir, sunDir));

    half3 zenith  = WHEAT_SRGB(0.24h, 0.54h, 0.86h, 0.0433h, 0.2578h, 0.7176h);
    half3 midSky  = WHEAT_SRGB(0.50h, 0.75h, 0.90h, 0.2176h, 0.5310h, 0.7931h);
    half3 horizon = WHEAT_SRGB(0.84h, 0.89h, 0.85h, 0.6814h, 0.7739h, 0.6994h);
    half3 sunWarm = WHEAT_SRGB(0.98h, 0.90h, 0.72h, 0.9565h, 0.7931h, 0.4854h);

    float sy = sqrt(y);
    float yCurve = lerp(sqrt(sy), sy, 0.76);
    half3 sky = lerp(horizon, midSky, (half)yCurve);
    sky = lerp(sky, zenith, smoothstep(0.14, 0.76, y));

    // Gentle sunlit haze toward the morning sun without washing out the whole sky.
    float sd2 = sunDot * sunDot;
    float sd3 = sd2 * sunDot;
    half horizonSun = (half)(sd3 * (1.0 - smoothstep(0.0, 0.58, y)));
    sky = lerp(sky, sunWarm, horizonSun * 0.48h);
    float sd4 = sd2 * sd2;
    float sd8 = sd4 * sd4;
    float sd16 = sd8 * sd8;
    sky += WHEAT_SRGB(1.00h, 0.93h, 0.76h, 1.0000h, 0.8524h, 0.5468h) * (half)((sd16 * sd8 * sd4) * 0.28);

    if (_WheatScreenTint.a > 0.001)
    {
        sky = lerp(sky, sky * 0.68h + _WheatScreenTint.rgb * 0.50h, _WheatScreenTint.a * 0.35h);
    }
    return sky;
}

// Morning mist + aerial perspective, smoothly blending the outer hills into hazy mountain air.
// Returns half4(fogColor, transmittance).
half4 WheatAirAtDist(float3 localPos, float3 eye, float dist)
{
    float safeDist = max(dist, 0.001);
    float3 dir = (localPos - eye) / safeDist;
    float fogScale = WheatFogScale();

    float heightFactor = exp(-max(localPos.y + 0.3, 0.0) * 0.22);
    float distFog = 1.0 - exp(-safeDist * (0.0050 + 0.0054 * heightFactor) * fogScale);
    float horizonFade = smoothstep(140.0, 255.0, safeDist);
    float fogAmount = saturate(max(distFog, horizonFade));

    float sunDot = saturate(dot(dir, WheatSunDir()));
    half3 coolMist = WHEAT_SRGB(0.75h, 0.86h, 0.88h, 0.5310h, 0.7176h, 0.7549h);
    half3 warmMist = WHEAT_SRGB(0.93h, 0.91h, 0.81h, 0.8524h, 0.8126h, 0.6290h);
    half3 mistColor = lerp(coolMist, warmMist, (half)(sunDot * sunDot * 0.60 + 0.18));

    if (safeDist > 28.0)
    {
        half3 skyHorizon = WheatSkyColor(normalize(float3(dir.x, max(dir.y, 0.015), dir.z)));
        mistColor = lerp(mistColor, skyHorizon, smoothstep(28.0, 145.0, safeDist));
    }

    return half4(mistColor, 1.0h - (half)fogAmount);
}

half4 WheatAirAt(float3 localPos)
{
    float3 eye = WheatLocalEye();
    return WheatAirAtDist(localPos, eye, length(localPos - eye));
}

// Rich Hyrule emerald-green + sunlit wheat-gold palette shared between blades and distant terrain.
void WheatPalette(float2 macroPatch, float goldenMix, out half3 rootCol, out half3 midCol, out half3 tipCol, out half3 crestCol)
{
    half gMix = saturate(goldenMix);
    half patchWarm = macroPatch.x;
    half patchLush = macroPatch.y;

    // Vibrant Hyrule meadow green (lush cool-emerald shadows, fresh sunlit green tips)
    half3 lushRoot   = WHEAT_SRGB(0.14h, 0.31h, 0.13h, 0.0132h, 0.0760h, 0.0112h);
    half3 lushMid    = WHEAT_SRGB(0.25h, 0.55h, 0.19h, 0.0474h, 0.2684h, 0.0259h);
    half3 lushTip    = WHEAT_SRGB(0.56h, 0.76h, 0.27h, 0.2793h, 0.5468h, 0.0561h);
    half3 lushCrest  = WHEAT_SRGB(0.79h, 0.88h, 0.42h, 0.5954h, 0.7549h, 0.1483h);

    // Sunlit harvest wheat gold (warm amber roots, honey-gold mid, bright cream-gold crests)
    half3 goldRoot   = WHEAT_SRGB(0.28h, 0.26h, 0.10h, 0.0608h, 0.0516h, 0.0063h);
    half3 goldMid    = WHEAT_SRGB(0.62h, 0.56h, 0.20h, 0.3494h, 0.2793h, 0.0290h);
    half3 goldTip    = WHEAT_SRGB(0.90h, 0.80h, 0.35h, 0.7931h, 0.6121h, 0.0993h);
    half3 goldCrest  = WHEAT_SRGB(0.98h, 0.91h, 0.54h, 0.9565h, 0.8126h, 0.2578h);

    half warmWeight = saturate(gMix * 0.82h + (patchWarm - 0.35h) * 0.42h - patchLush * 0.14h);
    rootCol  = lerp(lushRoot,  goldRoot,  warmWeight * 0.82h);
    midCol   = lerp(lushMid,   goldMid,   warmWeight);
    tipCol   = lerp(lushTip,   goldTip,   warmWeight);
    crestCol = lerp(lushCrest, goldCrest, warmWeight);
}

#endif
