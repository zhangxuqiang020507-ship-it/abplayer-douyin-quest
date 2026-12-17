Shader "Obsidian Lake/Night Sky"
{
    SubShader
    {
        Tags { "Queue"="Geometry+25" "RenderType"="Opaque" "IgnoreProjector"="True" }
        Pass
        {
            Cull Off ZWrite Off
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "LakeCommon.cginc"

            struct Vertex { float4 vertex : POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Raster { float4 pos : SV_POSITION; float3 view : TEXCOORD0; UNITY_VERTEX_OUTPUT_STEREO };

            Raster vert(Vertex v)
            {
                Raster o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Raster, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.view = mul(unity_ObjectToWorld, v.vertex).xyz - _WorldSpaceCameraPos;
                return o;
            }

            half4 frag(Raster i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float3 d = normalize(i.view);
                float pixel = length(fwidth(d));
                float dyWidth = fwidth(d.y);
                // Slight blur hides the slab steps of the 512x128 aurora; ridges stay analytic below.
                half3 sky = tex2Dlod(_LakeSkyTex, float4(LakeSkyUV(d), 0, 0.25)).rgb;
                if (d.y > 0.0)
                    sky += LakeStars(mul((float3x3)_LakeCelestial, d), pixel, _LakeTime) * smoothstep(0.0, 0.12, d.y);
                half mountain = 0;
                if (d.y < 0.12)
                {
                    float el = asin(clamp(d.y, -1, 1));
                    float aa = max(dyWidth, 1e-4);
                    float ridge = LakeRidge(atan2(d.x, d.z));
                    mountain = 1 - smoothstep(ridge - aa, ridge + aa, el);
                }
                return half4(lerp(sky, LakeMountainColor(), mountain), 1);
            }
            ENDCG
        }
    }
}
