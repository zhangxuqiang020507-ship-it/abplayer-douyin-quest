Shader "ABPlayer/Emberlake"
{
    Properties
    {
        _MainTex("Surface", 2D) = "white" {}
        _Detail("Irradiance or flow", 2D) = "black" {}
        _VenueLighting("Film tint and exposure", Vector) = (0,0,0,1)
        _CampClock("Preview seconds", Float) = -1
        _BroadcastLive("Screen lowered", Float) = 0
        _Style("Batch", Float) = 0
        _Add("Additive", Float) = 0
        _Write("Depth write", Float) = 1
    }
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" "DisableBatching"="True" }
        Pass
        {
            Cull Off
            ZWrite [_Write]
            Blend One [_Add]
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"
            sampler2D _MainTex, _Detail;
            half4 _VenueLighting;
            float _CampClock;
            half _Style, _Add, _BroadcastLive;

            struct Input
            {
                float4 pos : POSITION;
                half4 color : COLOR;
                float2 uv : TEXCOORD0;
                float4 cue : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos : SV_POSITION;
                float4 uv : TEXCOORD0;
                half4 rgb : TEXCOORD1;
                float4 data : TEXCOORD2;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Output vert(Input v)
            {
                UNITY_SETUP_INSTANCE_ID(v);
                Output o;
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float t = _CampClock < 0 ? _Time.y : _CampClock;
                float3 p = v.pos.xyz;
                int style = (int)_Style;
                o.uv = float4(v.uv.x,1-v.uv.y,p.x,p.z);
                o.rgb = half4(GammaToLinearSpace(v.color.rgb),v.color.a);
                // Flame shape changes quickly. Reflected light is confined to a
                // small, slower band, independent of the movie and the night sky.
                float pulse = 1+.042*sin(3.13*t)+.025*sin(5.43*t+.3)+.013*sin(8.9*t+1.71);
                o.data = float4(t,pulse,v.cue.x,v.cue.w);
                if (style==0 || style==2)
                {
                    if (v.cue.w == -1 && _BroadcastLive < .5) p = float3(0,3.94,6.1);
                    o.rgb.rgb += v.cue.rgb*pulse + _VenueLighting.rgb*v.color.a*.148h;
                    o.data.z = saturate(1.27-length(p.xz-float2(-1.63,2.02))*2.46);
                }
                else if (style==1)
                {
                    o.rgb.a = smoothstep(1.43,3.42,p.z)*(1-smoothstep(1.9,4.0,abs(p.x)));
                }
                else if (style==6)
                {
                    float h = v.uv.y;
                    float phase = v.cue.x*16;
                    float wave = 3.8*t+phase-7*h;
                    p.xz += float2(.78,.63)*h*(.038*sin(wave)+.024*sin(wave*1.7+phase));
                    p.y += h*h*(.065*sin(4.1*t+phase)+.031*sin(wave*2.1));
                }
                else if (style==7)
                {
                    float life = frac(t*v.cue.y+v.cue.x);
                    p.y += v.cue.z*life;
                    p.xz += float2(life*v.cue.w-.057*life*life,.02*sin(t+v.cue.x*50)*life);
                    o.rgb.rgb = half3(1,.286,.038)*smoothstep(.18,.49,life)*
                        (1-smoothstep(.52,.97,life))*(.48+.38*sin(v.cue.x*61+1.9*t));
                }
                o.pos = UnityObjectToClipPos(float4(p,1));
                return o;
            }

            half3 plume(float2 uv, float t, float seed)
            {
                // Two rising gradients advect a narrow hot inner ribbon. The
                // curling outer edge sheds small, dim tips above the fuel.
                float h = 1-uv.y;
                float2 st = float2(uv.x*.32+seed,h*.56-t*.47+seed*2);
                half3 curl = tex2D(_MainTex,st).rgb-.5h;
                float2 advect = curl.xy*(.08+.27*h);
                half3 eddy = tex2D(_MainTex,st*float2(1.83,1.38)+advect+float2(.033*t,-.164*t)).rgb-.5h;
                half x = (uv.x-.5)*2 + (curl.x*1.56+eddy.y*.88)*(.22+h);
                half body = 1-abs(x)*1.32h-h*(1.16h+curl.z*.48h)
                            +eddy.x*.54h+curl.y*.65h;
                half edge = saturate((.5-abs(uv.x-.5))*10)*saturate(uv.y*9)*saturate(h*16);
                half shell = smoothstep(-.24h,.13h,body);
                half core = smoothstep(-.01h,.67h,body);
                half ridge = saturate(1-abs(body-.08h)*10);
                return edge*shell*(half3(.64,.094,.009) + half3(.76,.57,.135)*core +
                                    half3(.47,.25,.067)*ridge);
            }

            half4 frag(Output i) : SV_Target
            {
                int style = (int)_Style;
                float t = i.data.x;
                float2 uv = i.uv.xy;
                float2 xz = i.uv.zw;
                half3 color = 0;
                half alpha = 1-_Add;
                UNITY_BRANCH if (style==1)
                {
                    half3 light = tex2D(_Detail,.5+float2(xz.x,-xz.y)/9).rgb;
                    light *= light;
                    half3 sky = half3(.011,.033,.092)*light.b;
                    half3 fire = half3(5,1.81,.43)*light.r*i.data.y;
                    half3 fill = half3(1.45,.64,.21)*light.g;
                    half3 spill = _VenueLighting.rgb*i.rgb.a*light.b*.24h;
                    half3 dirt = tex2D(_MainTex,uv).rgb;
                    half mono = dot(dirt,half3(.34,.43,.23));
                    color = lerp(dirt,mono.xxx,.56h)*(sky+fire+fill+spill);
                }
                else if (style==2)
                {
                    half3 bark = tex2D(_MainTex,uv).rgb;
                    half ash = tex2D(_Detail,uv*float2(4.9,1.85)).g;
                    half heat = i.data.z*(.72h+.45h*ash)*i.data.y;
                    half seam = 1-smoothstep(.032h,.145h,bark.r);
                    color = bark*i.rgb.rgb + half3(1,.135,.012)*seam*heat*heat;
                }
                else if (style==4)
                {
                    float2 st = xz*float2(.29,1.82);
                    half2 wave = tex2D(_Detail,st+float2(.012,.038)*t).rg-.5h;
                    wave += .53h*(tex2D(_Detail,st*float2(.43,.68)-float2(.017,.066)*t).gb-.5h);
                    half blur = saturate(5/max(1,xz.y));
                    half3 mirror = tex2D(_MainTex,uv+wave*float2(.017,.080)*blur).rgb;
                    // A broken pool of low-frequency colour under the screen.
                    // Sampling the film itself would make bright cuts legible twice.
                    half band = 1-smoothstep(.7,2.95,abs(xz.x+wave.x*.91));
                    half streak = saturate(.47h+wave.y*1.43h);
                    half3 spill = _VenueLighting.rgb*band*streak*streak*blur*.183h;
                    half nearWater = 1-smoothstep(12,32,length(xz));
                    color = mirror*lerp(half3(.60,.71,.90),half3(.46,.56,.66),nearWater) +
                            half3(.002,.004,.008)*streak*nearWater+spill;
                }
                else if (style==6)
                    color = plume(uv,t,i.data.z)*i.data.w;
                else if (style==5 || style==9)
                {
                    half4 tex = tex2D(_MainTex,uv);
                    alpha = tex.a;
                    if (style==5)
                    {
                        alpha *= smoothstep(0,.032,min(uv.x,1-uv.x)) * (1-smoothstep(.79,1.,uv.y));
                        tex.rgb *= .32+.68*smoothstep(.08,.28,uv.y);
                    }
                    color = tex.rgb*i.rgb.rgb*alpha;
                }
                else if (style>=7)
                {
                    half2 d = uv*2-1;
                    half r = saturate(1-dot(d,d));
                    color = i.rgb.rgb*r*r;
                    if (style==8) color *= r*r*(.32h*lerp(1,i.data.y,i.data.w));
                }
                else
                {
                    color = tex2D(_MainTex,uv).rgb*i.rgb.rgb;
                    if (style==3) color = lerp(color,half3(.001,.002,.006),i.data.z);
                }
                return half4(color*_VenueLighting.w,alpha);
            }
            ENDCG
        }
    }
}
