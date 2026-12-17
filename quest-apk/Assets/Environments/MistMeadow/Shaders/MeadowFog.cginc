#ifndef MIST_MEADOW_FOG_INCLUDED
#define MIST_MEADOW_FOG_INCLUDED
#include "UnityCG.cginc"

float _MeadowVisibility;
float _MeadowExposure;
float4 _MeadowFilmTint;      // rgb: linear film tint, a: blend weight (0..1)
float4 _MeadowScreenCenter;  // xyz: world center, w: spatial light strength
float4 _MeadowScreenRight;   // xyz: half-width vector
float4 _MeadowScreenUp;      // xyz: half-height vector
sampler2D _MeadowScreenEdgeTex;
sampler2D _HorizonTex;
float _ABPlayerGlassCapture; // >0.5 during low-res blurred frosted-glass cubemap capture
static const float3 MeadowPanoramaOrigin = float3(0,1.55,0);

inline half MeadowExposure()
{
    return _MeadowExposure > 0.001 ? (half)_MeadowExposure : 1.0h;
}

inline half3 MeadowSampleScreenDirColor(float3 rel, float3 rDir, float3 uDir, float rLen, float uLen)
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
    half3 edgeCol = tex2Dlod(_MeadowScreenEdgeTex, float4(u, 0.5, 0.0, 0.0)).rgb;
    half edgePeak = max(edgeCol.r, max(edgeCol.g, edgeCol.b));
    half radial = smoothstep(0.15, 0.90, length(float2(lx / max(rLen, 0.1), ly / max(uLen, 0.1))));
    half3 baseCol = _MeadowFilmTint.rgb;
    return lerp(baseCol, max(edgeCol, baseCol * 0.45h), radial * 0.72h * saturate(edgePeak * 4.0h));
}

inline half3 MeadowFilmGroundLight(float3 worldPos, half3 surfaceAlbedo)
{
    if (_MeadowScreenCenter.w <= 0.001) return 0;
    float3 right = _MeadowScreenRight.xyz;
    float3 up = _MeadowScreenUp.xyz;
    float rLen = max(length(right), 0.1);
    float uLen = max(length(up), 0.1);
    float3 rDir = right / rLen;
    float3 uDir = up / uLen;
    float3 sn = normalize(cross(rDir, uDir));
    float3 front = dot(_WorldSpaceCameraPos - _MeadowScreenCenter.xyz, sn) > 0 ? sn : -sn;
    float3 rel = worldPos - _MeadowScreenCenter.xyz;
    float2 cl = clamp(float2(dot(rel, rDir), dot(rel, uDir)), -float2(rLen, uLen), float2(rLen, uLen));
    float3 closest = _MeadowScreenCenter.xyz + rDir * cl.x + uDir * cl.y;
    float3 toScreen = closest - worldPos;
    float dist2 = dot(toScreen, toScreen);
    float dist = sqrt(max(dist2, 0.04));
    float areaScale = max(0.85, rLen * uLen * 4.0);
    float atten = (areaScale / (dist2 + 1.15 + areaScale * 0.35)) * exp(-dist / 22.0);
    float frontLobe = lerp(0.55, 1.0, smoothstep(-0.55, 0.35, dot(-toScreen / dist, front)));
    half3 filmCol = MeadowSampleScreenDirColor(rel, rDir, uDir, rLen, uLen);
    return filmCol * (surfaceAlbedo * 2.15h + 0.055h) * (half)(atten * frontLobe * _MeadowScreenCenter.w);
}

inline half3 MeadowFilmMistLight(float3 worldPos, float3 viewDir)
{
    if (_MeadowScreenCenter.w <= 0.001) return 0;
    float3 right = _MeadowScreenRight.xyz;
    float3 up = _MeadowScreenUp.xyz;
    float rLen = max(length(right), 0.1);
    float uLen = max(length(up), 0.1);
    float3 rDir = right / rLen;
    float3 uDir = up / uLen;
    float3 rel = worldPos - _MeadowScreenCenter.xyz;
    float2 cl = clamp(float2(dot(rel, rDir), dot(rel, uDir)), -float2(rLen, uLen), float2(rLen, uLen));
    float3 closest = _MeadowScreenCenter.xyz + rDir * cl.x + uDir * cl.y;
    float3 toScreen = closest - worldPos;
    float dist2 = dot(toScreen, toScreen);
    float clampedDist2 = max(dist2, 0.04);
    float invDist = rsqrt(clampedDist2);
    float dist = clampedDist2 * invDist;
    float mistAtten = (2.35 / (1.0 + dist2 * 0.065)) * exp(-dist * 0.04545455);
    float3 toCenter = normalize(_MeadowScreenCenter.xyz - _WorldSpaceCameraPos);
    float align = saturate(dot(viewDir, toCenter));
    float forwardScatter = 0.48 + 0.52 * (align * align);
    half3 filmCol = MeadowSampleScreenDirColor(rel, rDir, uDir, rLen, uLen);
    return filmCol * (half)(mistAtten * forwardScatter * _MeadowScreenCenter.w * 0.42);
}

// Combined surface bounce + atmospheric mist bounce with a single screen-edge texture fetch.
inline half3 MeadowFilmSurfaceAndMistLight(float3 worldPos, float3 viewDir, half3 surfaceAlbedo, half airTransmittance)
{
    if (_MeadowScreenCenter.w <= 0.001) return 0;
    float3 right = _MeadowScreenRight.xyz;
    float3 up = _MeadowScreenUp.xyz;
    float rLen = max(length(right), 0.1);
    float uLen = max(length(up), 0.1);
    float3 rDir = right / rLen;
    float3 uDir = up / uLen;
    float3 sn = normalize(cross(rDir, uDir));
    float3 front = dot(_WorldSpaceCameraPos - _MeadowScreenCenter.xyz, sn) > 0 ? sn : -sn;
    float3 rel = worldPos - _MeadowScreenCenter.xyz;
    float2 cl = clamp(float2(dot(rel, rDir), dot(rel, uDir)), -float2(rLen, uLen), float2(rLen, uLen));
    float3 closest = _MeadowScreenCenter.xyz + rDir * cl.x + uDir * cl.y;
    float3 toScreen = closest - worldPos;
    float dist2 = dot(toScreen, toScreen);
    float clampedDist2 = max(dist2, 0.04);
    float invDist = rsqrt(clampedDist2);
    float dist = clampedDist2 * invDist;
    float expDist = exp(-dist * 0.04545455);
    float areaScale = max(0.85, rLen * uLen * 4.0);
    float groundAtten = (areaScale / (dist2 + 1.15 + areaScale * 0.35)) * expDist;
    float frontLobe = lerp(0.55, 1.0, smoothstep(-0.55, 0.35, dot(-toScreen * invDist, front)));
    float mistAtten = (2.35 / (1.0 + dist2 * 0.065)) * expDist;
    float3 toCenter = normalize(_MeadowScreenCenter.xyz - _WorldSpaceCameraPos);
    float align = saturate(dot(viewDir, toCenter));
    float forwardScatter = 0.48 + 0.52 * (align * align);
    half3 filmCol = MeadowSampleScreenDirColor(rel, rDir, uDir, rLen, uLen);
    half strength = (half)_MeadowScreenCenter.w;
    half3 groundBounce = (surfaceAlbedo * 2.15h + 0.055h) * (half)(groundAtten * frontLobe) * airTransmittance;
    half mistTerm = (half)(mistAtten * forwardScatter * 0.273) * (1.0h - airTransmittance);
    return filmCol * (groundBounce + mistTerm) * strength;
}

inline half3 MeadowFilmSkyGlow(float3 worldDir)
{
    if (_MeadowScreenCenter.w <= 0.001) return 0;
    float3 right = _MeadowScreenRight.xyz;
    float3 up = _MeadowScreenUp.xyz;
    float rLen = max(length(right), 0.1);
    float uLen = max(length(up), 0.1);
    float3 rDir = right / rLen;
    float3 uDir = up / uLen;
    float3 toCenter = normalize(_MeadowScreenCenter.xyz - _WorldSpaceCameraPos);
    float align = saturate(dot(worldDir, toCenter));
    float a2 = align * align;
    float a3 = a2 * align;
    float a5 = a3 * a2;
    half glow = (half)(a3 * 0.22 + (a5 * a5) * 0.12);
    half3 filmCol = MeadowSampleScreenDirColor(worldDir * 6.0, rDir, uDir, rLen, uLen);
    return filmCol * (glow * (half)_MeadowScreenCenter.w);
}

inline half3 MeadowApplyAtmosphere(half3 col)
{
    half3 c = col * MeadowExposure();
    if (_MeadowFilmTint.a > 0.001)
    {
        half lum = dot(c, half3(0.2126h, 0.7152h, 0.0722h));
        half3 relit = c * 0.55h + _MeadowFilmTint.rgb * max(lum * 1.15h, 0.015h);
        c = lerp(c, relit, saturate((half)_MeadowFilmTint.a) * 0.55h);
    }
    return c;
}

inline half3 MeadowSoftClamp(half3 c)
{
    return c / (1.0h + max(c, 0.0h) * 0.14h);
}

float2 MeadowPanoramaUV(float3 direction)
{
    return float2(0.5+atan2(direction.x,direction.z)*0.15915494,
                  (asin(clamp(direction.y,-1,1))+0.59341195)*0.4620627);
}

float3 MeadowEye()
{
    return mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1)).xyz;
}

half3 MeadowAirlight(float3 direction)
{
    // Broad skylight scattered by droplets. There is no visible solar disc.
    half facing = saturate(dot(direction, float3(0.515, 0.17, 0.84)) * 0.62h + 0.38h);
    half glow = facing * facing * facing;
    #ifdef UNITY_COLORSPACE_GAMMA
        return lerp(half3(0.58h, 0.65h, 0.68h), half3(0.73h, 0.78h, 0.80h), glow);
    #else
        return lerp(half3(0.296h, 0.380h, 0.420h), half3(0.492h, 0.571h, 0.604h), glow);
    #endif
}

float MeadowVisibility() { return _MeadowVisibility > 0 ? _MeadowVisibility : 20; }

// Low sheets of cold air drift across the field. Long clear patches between
// them let grass remain visible at different distances in each direction.
float MeadowGroundDensity(float3 position, float time)
{
    float bend = sin(dot(position.xz,float2(0.027,-0.041))+time*0.48);
    float pocket = 0.5+0.5*sin(dot(position.xz,float2(0.072,0.108))+1.46*bend-time);
    float top = 0.28+0.55*pocket+0.14*bend;
    return (0.14+0.86*pocket*pocket)*exp2(-1.32*max(0,position.y-top));
}

half3 MeadowHorizonLight(float3 eye, float3 direction)
{
    float3 bearing = normalize(eye-MeadowPanoramaOrigin+direction*340);
    return tex2Dlod(_HorizonTex,float4(MeadowPanoramaUV(bearing),0,3)).rgb;
}

half4 MeadowAirAtDist(float3 localPosition, float3 eye, float range)
{
    float safeRange = max(range, 0.001);
    float3 direction = (localPosition - eye) / safeRange;
    // Resolve the air between the eye and the nearby grasses. Beyond that
    // stretch, accumulate distant haze continuously out to the horizon.
    float localPath = min(safeRange, 36.0);
    float3 nearby = direction * localPath;
    float drift = _Time.y * 0.055;
    float density = 0.44 * MeadowGroundDensity(eye + nearby * 0.36, drift)
                  + 0.56 * MeadowGroundDensity(eye + nearby * 0.79, drift);
    float opticalDepth = localPath * (0.0038 + 0.039 * density)
                       + (safeRange - localPath) * (0.027 + 0.013 * density);
    half3 air = MeadowAirlight(direction);
    float transmission = exp2(-1.4427 * opticalDepth * 20.0 / MeadowVisibility());
    // The outer field disappears into the same photographed horizon as the sky.
    UNITY_BRANCH if (safeRange > 12.0)
    {
        half3 horizon = MeadowHorizonLight(eye, direction);
        half extraFog = saturate((20 - MeadowVisibility()) * 0.07h) * 0.53h;
        horizon = lerp(horizon, air, extraFog);
        air = lerp(air, horizon, smoothstep(12, 61, safeRange));
        transmission *= 1.0 - smoothstep(95, 159, safeRange);
    }
    return half4(air, transmission);
}

half4 MeadowAirAt(float3 localPosition)
{
    float3 eye = MeadowEye();
    return MeadowAirAtDist(localPosition, eye, length(localPosition - eye));
}

half3 MeadowGrassTops(half cover)
{
    #ifdef UNITY_COLORSPACE_GAMMA
        return lerp(half3(0.182h,0.290h,0.137h),half3(0.343h,0.445h,0.259h),cover);
    #else
        return lerp(half3(0.028h,0.068h,0.017h),half3(0.096h,0.167h,0.055h),cover);
    #endif
}
#endif
