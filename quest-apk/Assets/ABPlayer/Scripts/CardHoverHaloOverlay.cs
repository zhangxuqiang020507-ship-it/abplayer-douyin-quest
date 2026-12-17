using System;
using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Single 2-triangle world-space SDF focus ring rendered in the stereo eye buffer
    /// (Default layer, Queue Transparent+5) coplanar with UIParent's alpha-hole cutout (Queue 3000)
    /// and strictly before CursorUnderlayRenderer's cutout (Queue 3010).
    /// Provides instant 90Hz hover & press highlights for catalog cards and author pills
    /// with zero 3072x2304 UIParent redraws, even during rapid head translation.
    /// </summary>
    [DefaultExecutionOrder(115)]
    public sealed class CardHoverHaloOverlay : MonoBehaviour
    {
        struct HoverEntry
        {
            public RectTransform target;
            public RectTransform clip;
            public float expandPx;
            public float outerRadiusPx;
            public float innerRadiusPx;
            public bool cutoutInner;
            public float rimWidthPx;
            public float rimAlpha;
            public float haloAlpha;
            public bool pressed;
        }

        static readonly Color DefaultAccent = new(0.86f, 0.91f, 0.99f, 1f);
        static readonly int ColorId = Shader.PropertyToID("_Color");
        static readonly int HaloColorId = Shader.PropertyToID("_HaloColor");
        static readonly int SizeId = Shader.PropertyToID("_Size");
        static readonly int InnerId = Shader.PropertyToID("_Inner");
        static readonly int RingId = Shader.PropertyToID("_Ring");
        static readonly int ClipUvId = Shader.PropertyToID("_ClipUV");
        static readonly int ZTestId = Shader.PropertyToID("_ZTest");

        const float FadeInDuration = 0.06f;
        const float FadeOutDuration = 0.08f;

        GameObject quadNode;
        Mesh quadMesh;
        Material material;
        MeshRenderer meshRenderer;
        MaterialPropertyBlock props;
        readonly Vector3[] targetCorners = new Vector3[4];
        readonly Vector3[] clipCorners = new Vector3[4];
        readonly List<HoverEntry> activeHovers = new(4);

        Func<bool> allowVisible;
        Camera viewerCamera;
        int lastProtectUi = -1;

        HoverEntry current;
        bool showing;
        float opacity;

        public static CardHoverHaloOverlay Create(Func<bool> canShow)
        {
            var host = new GameObject("ABPlayerCardHoverHaloHost") { hideFlags = HideFlags.DontSave };
            var overlay = host.AddComponent<CardHoverHaloOverlay>();
            overlay.allowVisible = canShow;
            overlay.EnsureResources();
            return overlay;
        }

        void EnsureResources()
        {
            if (meshRenderer) return;
            var shader = Resources.Load<Shader>("Shaders/ABPlayerCardHoverHalo");
            if (!shader || !shader.isSupported) return;

            quadNode = new GameObject("ABPlayerCardHoverHaloQuad") { hideFlags = HideFlags.DontSave, layer = 0 };
            quadNode.transform.SetParent(transform, false);

            quadMesh = new Mesh { name = "ABPlayerCardHoverHaloMesh", hideFlags = HideFlags.DontSave };
            quadMesh.vertices = new[]
            {
                new Vector3(-0.5f, -0.5f, 0f),
                new Vector3(-0.5f,  0.5f, 0f),
                new Vector3( 0.5f,  0.5f, 0f),
                new Vector3( 0.5f, -0.5f, 0f)
            };
            quadMesh.uv = new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right };
            quadMesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            quadMesh.RecalculateBounds();

            quadNode.AddComponent<MeshFilter>().sharedMesh = quadMesh;
            material = new Material(shader) { hideFlags = HideFlags.DontSave };
            meshRenderer = quadNode.AddComponent<MeshRenderer>();
            meshRenderer.sharedMaterial = material;
            meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            meshRenderer.receiveShadows = false;
            meshRenderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            meshRenderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
            meshRenderer.enabled = false;
            props = new MaterialPropertyBlock();
            lastProtectUi = -1;
        }

        void UpsertActive(in HoverEntry entry)
        {
            bool switchedTarget = current.target != entry.target;
            for (int i = activeHovers.Count - 1; i >= 0; i--)
            {
                if (activeHovers[i].target == entry.target || !activeHovers[i].target)
                    activeHovers.RemoveAt(i);
            }
            activeHovers.Add(entry);
            current = entry;
            showing = true;
            if (switchedTarget && opacity < 0.35f) opacity = 0.35f;
        }

        public void ShowCard(RectTransform target, RectTransform clipViewport, float coverRadiusPx, bool pressed)
        {
            if (!target) return;
            const float expand = 15f;
            UpsertActive(new HoverEntry
            {
                target = target,
                clip = clipViewport,
                expandPx = expand,
                innerRadiusPx = coverRadiusPx,
                outerRadiusPx = coverRadiusPx + expand * 0.5f,
                cutoutInner = true,
                rimWidthPx = pressed ? 3.4f : 2.8f,
                rimAlpha = pressed ? 0.94f : 0.78f,
                haloAlpha = pressed ? 0.28f : 0.18f,
                pressed = pressed
            });
        }

        public void ShowPill(RectTransform target, RectTransform clipViewport, float radiusPx, float alpha)
        {
            if (!target) return;
            UpsertActive(new HoverEntry
            {
                target = target,
                clip = clipViewport,
                expandPx = 0f,
                innerRadiusPx = 0f,
                outerRadiusPx = radiusPx,
                cutoutInner = false,
                rimWidthPx = 0f,
                rimAlpha = 0f,
                haloAlpha = alpha,
                pressed = false
            });
        }

        bool TryRestoreFallbackHover()
        {
            for (int i = activeHovers.Count - 1; i >= 0; i--)
            {
                var candidate = activeHovers[i];
                if (!candidate.target || !candidate.target.gameObject.activeInHierarchy ||
                    (candidate.clip && !candidate.clip.gameObject.activeInHierarchy))
                {
                    activeHovers.RemoveAt(i);
                    continue;
                }
                current = candidate;
                showing = true;
                if (opacity < 0.35f) opacity = 0.35f;
                return true;
            }
            return false;
        }

        public void Hide(RectTransform target)
        {
            if (target)
            {
                for (int i = activeHovers.Count - 1; i >= 0; i--)
                    if (activeHovers[i].target == target || !activeHovers[i].target) activeHovers.RemoveAt(i);
                if (current.target != target) return;
            }
            else
            {
                activeHovers.Clear();
            }
            if (TryRestoreFallbackHover()) return;
            showing = false;
        }

        public void RemoveImmediate(RectTransform target)
        {
            if (!target) return;
            for (int i = activeHovers.Count - 1; i >= 0; i--)
                if (activeHovers[i].target == target || !activeHovers[i].target) activeHovers.RemoveAt(i);
            if (current.target != target) return;
            if (TryRestoreFallbackHover()) return;
            showing = false;
            opacity = 0f;
            current = default;
            if (meshRenderer) meshRenderer.enabled = false;
        }

        public void Clear()
        {
            activeHovers.Clear();
            showing = false;
            opacity = 0f;
            current = default;
            if (meshRenderer) meshRenderer.enabled = false;
        }

        void LateUpdate()
        {
            if (!meshRenderer) return;

            bool allowed = allowVisible == null || allowVisible();
            if (!allowed)
            {
                if (opacity > 0f || meshRenderer.enabled || activeHovers.Count > 0) Clear();
                return;
            }

            bool targetLive = current.target && current.target.gameObject.activeInHierarchy &&
                (!current.clip || current.clip.gameObject.activeInHierarchy);
            if (!targetLive)
            {
                if (!TryRestoreFallbackHover())
                {
                    showing = false;
                    opacity = 0f;
                    current = default;
                    meshRenderer.enabled = false;
                    return;
                }
            }

            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);
            if (showing)
                opacity = Mathf.MoveTowards(opacity, 1f, dt / FadeInDuration);
            else
                opacity = Mathf.MoveTowards(opacity, 0f, dt / FadeOutDuration);

            if (opacity <= 0.002f)
            {
                opacity = 0f;
                if (!showing) current = default;
                meshRenderer.enabled = false;
                return;
            }

            Rect rect = current.target.rect;
            if (rect.width <= 1f || rect.height <= 1f)
            {
                meshRenderer.enabled = false;
                return;
            }

            current.target.GetWorldCorners(targetCorners);
            Vector3 rightEdge = targetCorners[3] - targetCorners[0];
            Vector3 upEdge = targetCorners[1] - targetCorners[0];
            float worldW = rightEdge.magnitude;
            float worldH = upEdge.magnitude;
            if (worldW <= 1e-5f || worldH <= 1e-5f)
            {
                meshRenderer.enabled = false;
                return;
            }

            Vector3 center = (targetCorners[0] + targetCorners[1] + targetCorners[2] + targetCorners[3]) * 0.25f;
            Vector3 forward = current.target.forward;
            if (!viewerCamera || !viewerCamera.isActiveAndEnabled) viewerCamera = Camera.main;
            if (viewerCamera && Vector3.Dot(viewerCamera.transform.position - center, forward) > -0.04f)
            {
                meshRenderer.enabled = false;
                return;
            }

            float outerW = rect.width + current.expandPx;
            float outerH = rect.height + current.expandPx;
            float scaleW = worldW * (outerW / rect.width);
            float scaleH = worldH * (outerH / rect.height);

            // Coplanar with UIParent (Queue 3000) relying on Queue Transparent+5 (3005)
            // for ordering so close viewing distances have zero parallax misalignment.
            Transform qt = quadNode.transform;
            qt.SetPositionAndRotation(center, current.target.rotation);
            qt.localScale = new Vector3(scaleW, scaleH, 1f);

            Vector4 clipUv = new Vector4(-1f, -1f, 2f, 2f);
            if (current.clip)
            {
                current.clip.GetWorldCorners(clipCorners);
                Vector3 bl = qt.InverseTransformPoint(clipCorners[0]);
                Vector3 tr = qt.InverseTransformPoint(clipCorners[2]);
                float uMin = Mathf.Min(bl.x, tr.x) + 0.5f;
                float uMax = Mathf.Max(bl.x, tr.x) + 0.5f;
                float vMin = Mathf.Min(bl.y, tr.y) + 0.5f;
                float vMax = Mathf.Max(bl.y, tr.y) + 0.5f;
                if (uMax <= 0f || uMin >= 1f || vMax <= 0f || vMin >= 1f)
                {
                    meshRenderer.enabled = false;
                    return;
                }
                clipUv = new Vector4(uMin, vMin, uMax, vMax);
            }

            // ZTest [_ZTest] is fixed-function render state and must be set on the Material (not MPB).
            int protectUi = FixedVenueAdapter.ProtectUI ? 1 : 0;
            if (protectUi != lastProtectUi)
            {
                lastProtectUi = protectUi;
                material.SetInt(ZTestId, protectUi != 0 ? (int)UnityEngine.Rendering.CompareFunction.Always : (int)UnityEngine.Rendering.CompareFunction.LessEqual);
            }

            ResolveThemeColors(current, out Color rimColor, out Color haloColor, out float effectiveHaloAlpha);
            props.SetColor(ColorId, rimColor);
            props.SetColor(HaloColorId, haloColor);
            props.SetVector(SizeId, new Vector4(outerW, outerH, current.outerRadiusPx, 1.5f));
            props.SetVector(InnerId, new Vector4(rect.width, rect.height, current.innerRadiusPx, current.cutoutInner ? 1f : 0f));
            props.SetVector(RingId, new Vector4(current.rimWidthPx, current.rimAlpha, effectiveHaloAlpha, opacity));
            props.SetVector(ClipUvId, clipUv);
            meshRenderer.SetPropertyBlock(props);
            meshRenderer.enabled = true;
        }

        static void ResolveThemeColors(in HoverEntry entry, out Color rimColor, out Color haloColor, out float haloAlpha)
        {
            var mgr = VirtualEnvironmentManager.Instance;
            var desc = mgr ? mgr.TargetDescriptor : null;
            Color accent = desc ? desc.accentColor : DefaultAccent;
            accent.a = 1f;
            bool inVirtual = desc && !desc.isPassthrough;
            if (entry.cutoutInner)
            {
                float whiteMix = inVirtual
                    ? (entry.pressed ? 0.44f : 0.26f)
                    : (entry.pressed ? 0.65f : 0.45f);
                rimColor = Color.Lerp(accent, Color.white, whiteMix);
                rimColor.a = 1f;
                haloColor = accent;
                haloAlpha = inVirtual ? entry.haloAlpha * 1.30f : entry.haloAlpha;
            }
            else
            {
                rimColor = Color.Lerp(accent, Color.white, inVirtual ? 0.36f : 0.55f);
                rimColor.a = 1f;
                haloColor = rimColor;
                haloAlpha = entry.haloAlpha;
            }
        }

        void OnDestroy()
        {
            if (material) Destroy(material);
            if (quadMesh) Destroy(quadMesh);
            material = null;
            quadMesh = null;
        }
    }
}
