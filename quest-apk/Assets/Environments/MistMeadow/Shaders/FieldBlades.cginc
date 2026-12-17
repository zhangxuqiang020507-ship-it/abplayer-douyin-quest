// MeadowBake packs height fraction and stem length in UV0; alpha marks grain.
struct Vertex
{
    float4 vertex : POSITION;
    float2 uv : TEXCOORD0;
    half4 color : COLOR;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

struct Raster
{
    float4 pos : SV_POSITION;
    half3 lit : TEXCOORD0;
    UNITY_VERTEX_OUTPUT_STEREO
};

Raster vert(Vertex v)
{
    Raster o;
    UNITY_SETUP_INSTANCE_ID(v);
    UNITY_INITIALIZE_OUTPUT(Raster, o);
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
    if (_ABPlayerGlassCapture > 0.5)
    {
        o.pos = float4(2, 2, 2, 1);
        return o;
    }

    float3 p = v.vertex.xyz;
    half h = v.uv.x;
    half variation = 0.70h + 0.42h * v.color.g + 0.14h * v.color.b;
    half3 film = 0;
#ifdef FIELD_WHEAT
    half gust = WheatGust(p.xz);
    if (_WheatArrival > 0 && _WheatArrival < 1)
    {
        float2 radial = p.xz / max(length(p.xz), 0.5);
        float lag = _WheatArrival - (0.56 + 0.235 * radial.x - 0.07 * radial.y);
        float crest = saturate(1 - lag * lag * 39);
        gust = saturate(gust + 0.58 * crest * crest * (1 - smoothstep(0.76, 1, _WheatArrival)));
    }
    float bend = min(.82, (.09 + .52 * gust) * (.72 + .45 * v.color.b) * _WindStrength * WheatWindStrength());
    float push = bend * h * h * v.uv.y;
    p.xz += WheatWindDir() * push;
    p.y -= .51 * push * bend * h;

    half3 root, mid, tip, crestCol;
    WheatPalette(half2(v.color.r, v.color.g), _GoldenMix + _WheatGoldenMix, root, mid, tip, crestCol);
    half3 leaf = lerp(root, mid, saturate(h * 1.8h));
    leaf = lerp(leaf, tip, saturate(2.2h * h - 1.2h));
    half ear = v.color.a * smoothstep(.71h, .86h, h);
    leaf = lerp(leaf, half3(.89h,.68h,.16h), ear);
    leaf = lerp(leaf, crestCol, saturate(gust * h * _WaveHighlight * .46h));
    leaf *= variation * lerp(_RootShadow, 1.0h, h) * _Exposure;
    leaf += half3(.18h,.145h,.032h) * _Translucency * h * h * (gust + ear);
    half4 air = WheatAirAt(p);
    if (_WheatScreenCenter.w > .001)
    {
        float3 world = mul(unity_ObjectToWorld, float4(p, 1)).xyz;
        film = WheatFilmSurfaceAndMistLight(world, normalize(world - _WorldSpaceCameraPos), leaf, air.a);
    }
    o.lit = WheatSoftClamp(WheatApplyRuntimeAtmosphere(WheatToneMap(lerp(air.rgb, leaf, air.a))) + film);
#else
    half gust = MeadowGust(p.xz);
    float bend = h * h * v.uv.y * (.04 + .19 * gust * gust) * _WindStrength;
    p += float3(bend, -.22 * bend, .41 * bend);
    half3 leaf = MeadowGrassTops(v.color.r) * variation * _LeafExposure * (.23h + .92h * h);
    leaf += half3(.07h,.09h,.11h) * _Wetness * h * h * gust * v.color.b;
    half4 air = MeadowAirAt(p);
    if (_MeadowScreenCenter.w > .001)
    {
        float3 world = mul(unity_ObjectToWorld, float4(p, 1)).xyz;
        film = MeadowFilmSurfaceAndMistLight(world, normalize(world - _WorldSpaceCameraPos), leaf, air.a);
    }
    o.lit = MeadowSoftClamp(MeadowApplyAtmosphere(lerp(air.rgb, leaf, air.a)) + film);
#endif
    o.pos = UnityObjectToClipPos(float4(p, 1));
    return o;
}

half4 frag(Raster i) : SV_Target
{
    return half4(i.lit, 1);
}
