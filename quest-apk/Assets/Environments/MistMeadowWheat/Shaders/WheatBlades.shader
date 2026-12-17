Shader "Mist Meadow Wheat/Windblown Wheat Blades"
{
    Properties
    {
        _WindStrength ("Wind bend strength", Range(0, 2.0)) = 0.95
        _GoldenMix ("Wheat gold mix (0=lush, 1=golden)", Range(0, 1)) = 0.22
        _WaveHighlight ("Wind wave sheen", Range(0, 1.5)) = 0.85
        _Translucency ("Sun backlight glow", Range(0, 1.5)) = 0.62
        _RootShadow ("Root ambient occlusion", Range(0.2, 0.95)) = 0.56
        _Exposure ("Meadow brightness", Range(0.5, 1.6)) = 1.04
    }
    SubShader
    {
        Tags { "Queue"="Geometry+5" "RenderType"="Opaque" "IgnoreProjector"="True" }
        Pass
        {
            Cull Off
            ZWrite On
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "WheatAtmosphere.cginc"

            half _WindStrength, _GoldenMix, _WaveHighlight, _Translucency, _RootShadow, _Exposure;
            float _WheatArrival;

            #define FIELD_WHEAT 1
            #include "../../MistMeadow/Shaders/FieldBlades.cginc"
            ENDCG
        }
    }
}
