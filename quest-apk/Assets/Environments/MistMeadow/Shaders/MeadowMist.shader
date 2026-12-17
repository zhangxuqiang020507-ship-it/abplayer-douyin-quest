Shader "Mist Meadow/Valley Mist"
{
    Properties
    {
        [NoScaleOffset] _MainTex ("Fog breakup", 2D) = "gray" {}
        [HideInInspector] _HorizonTex ("Overcast horizon", 2D) = "white" {}
        _Opacity ("Drifting ground mist", Range(0,1)) = 0.46
        _DriftSpeed ("Drift speed", Range(0,2)) = 1
    }
    SubShader
    {
        Tags { "Queue"="AlphaTest+200" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Pass
        {
            Cull Off ZWrite Off ColorMask RGB Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "MeadowFog.cginc"
            sampler2D _MainTex;
            half _Opacity, _DriftSpeed;
            half _MeadowArrivalMist;
            struct Vertex { float4 vertex : POSITION; float2 uv : TEXCOORD0; half4 color : COLOR; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Raster { float4 vertex : SV_POSITION; float3 bank : TEXCOORD0; half4 light : TEXCOORD1; float3 worldPos : TEXCOORD2; UNITY_VERTEX_OUTPUT_STEREO };
            Raster vert(Vertex v)
            {
                Raster o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Raster, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                float frequency = lerp(0.044,0.012,v.color.b);
                float drift = (_Time.y*_DriftSpeed)*lerp(0.36,1.25,v.color.r);
                o.bank = float3(v.vertex.xz*frequency+v.uv.x+float2(-0.005,0.0017)*drift,v.uv.y);
                float3 eye = MeadowEye();
                float3 ray = normalize(v.vertex.xyz-eye);
                half3 air = MeadowAirlight(ray);
                if (v.color.b > 0.30h)
                {
                    air = lerp(air,MeadowHorizonLight(eye,ray),smoothstep(0.30h,0.88h,v.color.b));
                }
                o.light = half4(air,v.color.g*clamp(20/MeadowVisibility(),0.77h,1.5h));
                return o;
            }
            half4 frag(Raster i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float2 uv = i.bank.xy + i.bank.z*float2(0.07,0.26);
                half2 bank = tex2D(_MainTex,uv).rg;
                half2 curl = tex2D(_MainTex,uv*2.73+float2(0.24,0.57)-_Time.y*_DriftSpeed*0.0015).rg;
                half pattern = bank.r*0.65h + curl.r*0.22h + bank.g*0.13h;
                half centre = (i.bank.z*2-1)+(bank.g-0.5h)*0.72h+(curl.g-0.5h)*0.27h;
                half core = saturate(1-centre*centre);
                half rim = smoothstep(0,0.21h,min(i.bank.z,1-i.bank.z));
                half alpha = saturate(core*core*rim*smoothstep(0.21h,0.68h,pattern)*i.light.a*_Opacity);
                half3 mistCol = MeadowApplyAtmosphere(i.light.rgb);
                if (_MeadowScreenCenter.w > 0.001)
                    mistCol += MeadowFilmMistLight(i.worldPos, normalize(i.worldPos - _WorldSpaceCameraPos));
                return half4(MeadowSoftClamp(mistCol), saturate(alpha * (1.0h + 1.4h * _MeadowArrivalMist)));
            }
            ENDCG
        }
    }
}
