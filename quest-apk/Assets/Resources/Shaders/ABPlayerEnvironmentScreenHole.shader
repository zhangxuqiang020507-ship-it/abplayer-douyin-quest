Shader "Hidden/ABPlayer/EnvironmentScreenHole"
{
    Properties
    {
        _ScreenAspect ("Screen Aspect", Float) = 1.7777778
        _QuadScale ("Quad Pad Scale", Vector) = (1, 1, 0, 0)
        _CornerRNorm ("Corner Radius Norm", Float) = 0.08
        _FeatherWidth ("Feather Width", Float) = 0.084
        _OutwardPad ("Outward Pad Norm", Float) = 0
        _HoleAlpha ("Hole Alpha", Range(0, 1)) = 1
        _FilteredSmooth32Tex ("Filtered Smooth 32 Tex", 2D) = "black" {}
        _GlowStrength ("Ambient Halo Strength", Range(0, 2)) = 0.18
        _GlowReach ("Ambient Halo Reach", Range(0.05, 0.85)) = 0.38
        [HideInInspector] _PortalMask ("Portal Stencil Mask", Float) = 0
        [HideInInspector] _PortalComp ("Portal Stencil Comp", Float) = 8
    }
    SubShader
    {
        // Strictly after all virtual environments (<=2750) and transition dome (2860),
        // and strictly before SpatialVideo 3D mesh (2900) and all UI / subtitles / danmaku (>=3000).
        Tags { "Queue"="Transparent-120" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Cull Off
        ZWrite Off
        ZTest Always

        CGINCLUDE
        #include "UnityCG.cginc"

        struct appdata
        {
            float4 vertex : POSITION;
            float2 uv : TEXCOORD0;
            UNITY_VERTEX_INPUT_INSTANCE_ID
        };

        struct v2f
        {
            float4 pos : SV_POSITION;
            float2 uv : TEXCOORD0;
            UNITY_VERTEX_OUTPUT_STEREO
        };

        sampler2D _FilteredSmooth32Tex;
        float _ScreenAspect;
        float4 _QuadScale;
        float _CornerRNorm;
        float _FeatherWidth;
        float _OutwardPad;
        float _HoleAlpha;
        float _GlowStrength;
        float _GlowReach;

        v2f vert(appdata v)
        {
            v2f o;
            UNITY_SETUP_INSTANCE_ID(v);
            UNITY_INITIALIZE_OUTPUT(v2f, o);
            UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
            o.pos = UnityObjectToClipPos(v.vertex);
            o.uv = v.uv;
            return o;
        }

        // Single consistent Euclidean rounded-rectangle SDF shared across all passes so Pass 1 hole punch
        // and Pass 2 outward mean-color skirt stay 100% color-conserving at both straight edges and 45-deg corners.
        float ScreenRoundedSdf(float2 uv, out float2 p, out float aspect)
        {
            aspect = max(_ScreenAspect, 0.005);
            float halfW = 0.5 * aspect;
            float2 qScale = max(_QuadScale.xy, float2(1.0, 1.0));
            float2 local = (uv - 0.5) * qScale;
            p = float2(local.x * aspect, local.y);
            float r = clamp(_CornerRNorm, 0.002, min(halfW, 0.5) * 0.95);
            float2 q = abs(p) - float2(halfW - r, 0.5 - r);
            return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
        }

        // Pure geometric screen mask M in [0, 1] (independent of overall _HoleAlpha), shared across
        // Pass 1, Pass 2, PhotoEnvironmentSkirt, and SpatialVideo's _VirtualEnvFeather mode.
        float ComputeGeomMask(float dist)
        {
            // Evaluate derivative in uniform control flow before any per-pixel early return.
            float dFw = fwidth(dist);
            if (_FeatherWidth <= 0.0005)
            {
                // Clean pixel-adaptive anti-aliased rounded corner (safeInset=0.003 matching FlatVideo & OnDevice3D).
                const float cleanInset = 0.003;
                if (dist >= -cleanInset) return 0.0;
                float aa = max(0.0045, dFw * 1.5);
                return smoothstep(0.0, aa, -(dist + cleanInset));
            }
            const float safeInset = 0.0025;
            if (dist >= -safeInset) return 0.0;
            float depthIn = -(dist + safeInset);
            float feather = max(_FeatherWidth, 0.008);
            float g = 1.0 - saturate(depthIn / feather);
            // Matches FlatVideo.frag quartic feather curve: 1 - (4g^3 - 3g^4)
            float g2 = g * g;
            return 1.0 - (4.0 * g2 * g - 3.0 * g2 * g2);
        }

        // Overall hole punch alpha = A * M.
        float ComputeHoleCoverage(float dist)
        {
            return saturate(ComputeGeomMask(dist) * saturate(_HoleAlpha));
        }

        float PerimeterSampleU(float2 p, float aspect)
        {
            float2 scaled = float2(p.x / max(aspect, 0.001), p.y);
            float2 ab = abs(scaled);
            float z = sign(scaled.x) * sign(scaled.y) * min(ab.x, ab.y) / max(max(ab.x, ab.y), 0.0001);
            return ab.y < ab.x
                ? (scaled.x < 0.0 ? 0.125 : 0.625) - 0.125 * z
                : (scaled.y > 0.0 ? 0.375 : 0.875) + 0.125 * z;
        }
        ENDCG

        // Pass 1: Wide, black-border-free rounded feather punch into eye buffer.
        // Because FlatScreenUnderlay stays 100% opaque (alpha=1) in virtual environment mode,
        // multiplying Eye RGB & Alpha by (1 - hole) produces exact linear blending:
        // Final = (1 - hole) * Env + hole * Video (zero dark fringe).
        Pass
        {
            Name "HolePunch"
            Blend Zero OneMinusSrcAlpha, Zero OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile_instancing

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float2 p;
                float aspect;
                float dist = ScreenRoundedSdf(i.uv, p, aspect);
                float hole = ComputeHoleCoverage(dist);
                return fixed4(0.0, 0.0, 0.0, hole);
            }
            ENDCG
        }

        // Pass 2: Outward averaged-color feather skirt (active only when _OutwardPad > 0.5).
        // Never stretches video content pixels; blends pure _FilteredSmooth32Tex border mean color
        // outward over the virtual environment while preserving eye Alpha from Pass 1:
        // Final = hole * Video + (1 - hole) * (w * EdgeMean + (1 - w) * Env).
        Pass
        {
            Name "OutwardSkirt"
            Blend One OneMinusSrcAlpha
            ColorMask RGB
            Stencil { Ref 64 ReadMask [_PortalMask] WriteMask 0 Comp [_PortalComp] }

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile_instancing

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                if (_OutwardPad <= 0.5) return fixed4(0.0, 0.0, 0.0, 0.0);
                float holeAlpha = saturate(_HoleAlpha);
                if (holeAlpha <= 0.001) return fixed4(0.0, 0.0, 0.0, 0.0);

                float2 p;
                float aspect;
                float dist = ScreenRoundedSdf(i.uv, p, aspect);
                // Linear fade of the full screen+skirt composite over Env:
                // Final = (A*M)*Video + (A*(1-M)*S)*EdgeMean + (1 - A*M - A*(1-M)*S)*Env.
                // Guarantees 0% center tinting when translucent (M=1 => 1-M=0) and 100% white conservation.
                // Compute mask before any per-pixel early return so fwidth(dist) executes in uniform control flow.
                float geomMask = ComputeGeomMask(dist);

                // Compact quintic outward decay strictly in averaged-color domain (zero hard seam).
                const float skirtReach = 0.135;
                if (dist >= skirtReach) return fixed4(0.0, 0.0, 0.0, 0.0);

                float geomRemain = 1.0 - geomMask;
                if (geomRemain <= 0.0005) return fixed4(0.0, 0.0, 0.0, 0.0);

                float dOut = max(dist, 0.0);
                float uFade = saturate(1.0 - dOut / skirtReach);
                float u2 = uFade * uFade;
                float s = 0.72 * (u2 * u2 * uFade);

                float u = PerimeterSampleU(p, aspect);
                float3 edgeCol = tex2Dlod(_FilteredSmooth32Tex, float4(u, 0.5, 0.0, 0.0)).rgb;
                float edgePeak = max(edgeCol.r, max(edgeCol.g, edgeCol.b));
                float lumGate = lerp(0.18, 1.0, smoothstep(0.008, 0.09, edgePeak));
                s *= lerp(1.0, lumGate, smoothstep(0.0, 0.03, dOut));

                float skirtContrib = holeAlpha * geomRemain * s;
                if (skirtContrib <= 0.0005) return fixed4(0.0, 0.0, 0.0, 0.0);

                float hole = saturate(geomMask * holeAlpha);
                float wEff = saturate(skirtContrib / max(1.0 - hole, 1e-4));
                return fixed4(edgeCol * skirtContrib, wEff);
            }
            ENDCG
        }

        // Pass 3: Purely additive ambient screen halo (ColorMask RGB - never alters eye Alpha)
        // softly fusing the feathered movie perimeter into the surrounding virtual environment.
        Pass
        {
            Name "AmbientHalo"
            Blend One One
            ColorMask RGB
            Stencil { Ref 64 ReadMask [_PortalMask] WriteMask 0 Comp [_PortalComp] }

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile_instancing

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float strength = _GlowStrength * saturate(_HoleAlpha);
                if (strength <= 0.001) return fixed4(0.0, 0.0, 0.0, 0.0);

                float2 p;
                float aspect;
                float dist = ScreenRoundedSdf(i.uv, p, aspect);

                float reach = clamp(_GlowReach, 0.05, 0.80);
                // Strictly compactly-supported quintic decay inside the oversized quad (reach << pad):
                // hits exact zero with C4 continuity well before the quad boundary, preventing any rectangular
                // cutoff seam or Mach-band edge even in Linear space over pitch-dark environments.
                if (dist >= reach) return fixed4(0.0, 0.0, 0.0, 0.0);

                float feather = max(_FeatherWidth, 0.008);
                // Smooth C-infinity approximation of max(dist, 0) so the peak along dist=0 has no hard ridge.
                float dOut = 0.5 * (dist + sqrt(dist * dist + 0.0005));
                float uFade = saturate(1.0 - dOut / reach);
                float u2 = uFade * uFade;
                float outerDecay = u2 * u2 * uFade;
                float innerFade = _OutwardPad > 0.5
                    ? smoothstep(0.0, 0.08, dist)
                    : smoothstep(-feather * 0.90, feather * 0.16, dist);
                float halo = outerDecay * innerFade * strength;
                if (halo <= 0.0001) return fixed4(0.0, 0.0, 0.0, 0.0);

                float u = PerimeterSampleU(p, aspect);
                half3 edgeCol = tex2D(_FilteredSmooth32Tex, float2(u, 0.5)).rgb;
                // Softly compress high-luma neutral skies so additive spill reads as clean optical glow, not grey fog.
                half edgeLuma = dot(edgeCol, half3(0.2126, 0.7152, 0.0722));
                half3 softCol = edgeCol / (1.0 + 1.55 * edgeLuma);
                return fixed4(softCol * halo, 0.0);
            }
            ENDCG
        }
    }
}
