Shader "Mist Meadow/Dawn Horizon"
{
    Properties
    {
        [NoScaleOffset] _MainTex ("Overcast sky and horizon", 2D) = "gray" {}
        _RidgeVisibility ("Distant mountain visibility", Range(0,1)) = 0.68
    }
    SubShader
    {
        Tags { "Queue"="Geometry+25" "RenderType"="Opaque" "IgnoreProjector"="True" }
        Pass
        {
            Cull Front ZWrite Off
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "MeadowFog.cginc"
            sampler2D _MainTex;
            half _RidgeVisibility;
            struct Vertex { float4 vertex : POSITION; float2 uv : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Raster { float4 vertex : SV_POSITION; float2 uv : TEXCOORD0; float3 ray : TEXCOORD1; UNITY_VERTEX_OUTPUT_STEREO };
            Raster vert(Vertex v)
            {
                Raster o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Raster, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.ray = v.vertex.xyz - MeadowEye();
                // The lower alpha band stores fixed ridges. Cloud drift starts
                // above the first complete ring of the sky mesh (6.43 degrees).
                float elevation = v.uv.y*124.0-34.0;
                half flow = smoothstep(7.0,12.0,elevation) * smoothstep(0.16h,0.85h,tex2Dlod(_MainTex,float4(v.uv,0,4)).a);
                float phase = sin(v.uv.x*12.56637+v.uv.y*8.2);
                float time = _Time.y*0.043;
                o.uv = v.uv + flow*float2(0.00128*(sin(time+phase)-sin(phase)),
                                         0.00078*(sin(time*0.72+phase*1.6)-sin(phase*1.6)));
                return o;
            }
            half4 frag(Raster i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float3 direction = normalize(i.ray);
                float cloud = smoothstep(0.045,0.32,direction.y);
                float elevation = i.uv.y*124.0-34.0;
                float drift = smoothstep(7.0,18.0,elevation);
                float2 uv = i.uv + drift*float2(0.00052,0.00017)*sin(_Time.y*0.039);
                half4 panorama = tex2D(_MainTex,uv);
                half shadow = panorama.a * (1-smoothstep(3.4,4.3,elevation)) * _RidgeVisibility;
                #ifdef UNITY_COLORSPACE_GAMMA
                    half3 shading = half3(0.28h,0.23h,0.19h);
                #else
                    half3 shading = half3(0.54h,0.46h,0.38h);
                #endif
                half3 skyline = panorama.rgb*(1-shadow*shading);
                half haze = saturate((20-MeadowVisibility())*0.07h)*(1-cloud)*0.53h;
                half3 skyCol = MeadowApplyAtmosphere(lerp(skyline,MeadowAirlight(direction),haze));
                if (_MeadowScreenCenter.w > 0.001)
                {
                    float3 worldDir = normalize(mul((float3x3)unity_ObjectToWorld, direction));
                    skyCol += MeadowFilmSkyGlow(worldDir);
                }
                return half4(MeadowSoftClamp(skyCol),1);
            }
            ENDCG
        }
    }
}
