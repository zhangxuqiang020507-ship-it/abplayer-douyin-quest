Shader "Mist Meadow/Windblown Blades"
{
    Properties
    {
        [HideInInspector] _HorizonTex ("Overcast horizon", 2D) = "gray" {}
        _LeafExposure ("Leaf exposure", Range(0.5,2)) = 1.32
        _Wetness ("Wet leaf sheen", Range(0,1)) = 0.72
        _WindStrength ("Wind strength", Range(0,2)) = 0.78
        _WindSpeed ("Wind speed", Range(0,2)) = 0.73
        [HideInInspector] _WindPhase ("Wind phase", Float) = 0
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
            #include "MeadowWind.cginc"
            #include "MeadowFog.cginc"
            half _WindStrength, _LeafExposure, _Wetness;
            #include "FieldBlades.cginc"
            ENDCG
        }
    }
}
