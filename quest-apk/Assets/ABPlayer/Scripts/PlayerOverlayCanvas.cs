using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;

namespace ABPlayer
{
    [DefaultExecutionOrder(105)]
    public class PlayerOverlayCanvas : OVRRayTransformer
    {
        public enum DrawMode : int
        {
            Opaque = 0,
            OpaqueWithClip = 1,
            TransparentDefaultAlpha = 2,
            TransparentCorrectAlpha = 3,
            AlphaToMask = 4,
        }

        public enum CanvasShape : int
        {
            Flat = 0,
            Curved = 1,
        }

        public int maxTextureSize;
        public int renderInterval;
        public int renderIntervalFrameOffset;
        public bool expensive;
        public int layer;
        public int captureLayerOverride = -1;
        public PlayerOverlayCanvas.DrawMode opacity;
        public PlayerOverlayCanvas.CanvasShape shape;
        public float size;
        public float curveRadius;
        public bool overlapMask;
        public bool _overlayEnabled;
        internal bool releaseOnDisable;

        private Canvas canvas;
        private SharedOVROverlayCanvas shared;
        private SharedOVROverlayCanvas flat;
        private OVROverlayCanvas curved;
        private readonly OverlayCanvasChanges curvedChanges = new();
        private readonly List<Canvas> curvedCanvases = new();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        void OnEnable() => Camera.onPostRender += CountCurvedRender;
        void CountCurvedRender(Camera cam)
        {
            if (curved && cam && cam.transform.parent == transform && cam.name.EndsWith(" Overlay Camera", StringComparison.Ordinal))
                SharedOVROverlayCanvas.RecordCurvedRender();
        }
#endif
        private bool ownsCurved;
        private OVROverlay.OverlayType placement = OVROverlay.OverlayType.Underlay;
        private int depth;
        private Vector2 fixedTextureBounds;
        public OVROverlay.OverlayType Placement => placement;
        public int Depth => depth;

        internal void SetFixedTextureBounds(Vector2 bounds) => fixedTextureBounds = bounds;

        private void Awake()
        {
            canvas = GetComponent<Canvas>();
            foreach (var parent in GetComponentsInParent<SharedOVROverlayCanvas>(true))
            {
                if (parent.Contains(canvas)) { shared = parent; break; }
            }
        }

        internal void SetComposition(OVROverlay.OverlayType type, int order)
        {
            placement = type;
            depth = order;
            if (flat != null) { flat.placement = type; flat.compositionDepth = order; }
            if (curved != null && curved.Overlay != null)
            {
                curved.Overlay.currentOverlayType = type;
                curved.Overlay.compositionDepth = order;
            }
        }

        private void Update()
        {
            bool draw = SharedOVROverlayCanvas.XrActive && _overlayEnabled && canvas != null &&
                canvas.isActiveAndEnabled && shared == null && placement != OVROverlay.OverlayType.None;
            if (!draw) { DisableOwned(); return; }
            if (shape == CanvasShape.Flat)
            {
                if (ownsCurved) SetCurvedVisible(false);
                else if (curved) curved.enabled = false;
                if (flat == null)
                {
                    flat = gameObject.AddComponent<SharedOVROverlayCanvas>();
                    flat.filtering = SharedOVROverlayCanvas.LayerFiltering.Automatic;
                    flat.sourceCanvases = new[] { canvas };
                    flat.boundsPadding = 0.002f;
                    flat.maskLayer = Mathf.Clamp(layer, 0, 31);
                    flat.captureLayer = ResolveCaptureLayer(flat.maskLayer);
                    var mainCam = OVRManager.FindMainCamera();
                    if (mainCam) flat.SetViewer(mainCam);
                }
                var rect = (RectTransform)canvas.transform;
                float bw = fixedTextureBounds.x > 0f ? fixedTextureBounds.x : rect.rect.width * Mathf.Abs(rect.lossyScale.x);
                float bh = fixedTextureBounds.y > 0f ? fixedTextureBounds.y : rect.rect.height * Mathf.Abs(rect.lossyScale.y);
                float aspect = Mathf.Max(0.001f, bw) / Mathf.Max(0.001f, bh);
                int edge = Mathf.Clamp(maxTextureSize > 0 ? maxTextureSize : 1024, 16, SystemInfo.maxTextureSize);
                flat.textureResolution = aspect >= 1f ? new Vector2Int(edge, Mathf.Max(2, Mathf.RoundToInt(edge / aspect))) :
                    new Vector2Int(Mathf.Max(2, Mathf.RoundToInt(edge * aspect)), edge);
                flat.drawInterval = Mathf.Max(1, renderInterval);
                flat.drawOffset = renderIntervalFrameOffset;
                flat.placement = placement;
                flat.compositionDepth = depth;
                flat.releaseResourcesOnDisable = releaseOnDisable;
                flat.enabled = true;
            }
            else
            {
                if (flat != null) flat.enabled = false;
                if (curved == null)
                {
                    curved = GetComponent<OVROverlayCanvas>();
                    if (curved == null) { curved = gameObject.AddComponent<CurvedOverlayCanvas>(); ownsCurved = true; }
                    curved.rectTransform = (RectTransform)canvas.transform;
                    curved.shape = OVROverlayCanvas.CanvasShape.Curved;
                    curved.curveRadius = Mathf.Max(0.001f, curveRadius);
                    curved.maxTextureSize = Mathf.Max(16, maxTextureSize);
                    curved.renderInterval = Mathf.Max(1, renderInterval);
                    curved.renderIntervalFrameOffset = renderIntervalFrameOffset;
                    curved.superSample = expensive;
                    curved.layer = layer;
                    curved.opacity = opacity == DrawMode.TransparentCorrectAlpha ? OVROverlayCanvas.DrawMode.Transparent : (OVROverlayCanvas.DrawMode)opacity;
                    curved.overlapMask = overlapMask;
                    curved.compositionMode = (OVROverlayCanvas.CompositionMode)placement;
                }
                if (ownsCurved) SetCurvedVisible(true);
                else curved.enabled = true;
                // The SDK queries ShouldRender more than once per Update. Its one-shot dirty
                // flag survives culling, and is consumed only when its camera actually draws.
                curved.manualRedraw = true;
                curvedChanges.Begin(transform);
                canvas.GetComponentsInChildren(false, curvedCanvases);
                foreach (var nested in curvedCanvases)
                {
                    if (!nested.isActiveAndEnabled) continue;
                    var graphics = GraphicRegistry.GetGraphicsForCanvas(nested);
                    for (int i = 0; i < graphics.Count; i++)
                        if (graphics[i] && graphics[i].isActiveAndEnabled) curvedChanges.Observe(graphics[i]);
                }
                curvedChanges.End();
                if (curvedChanges.Dirty) { curved.SetFrameDirty(); curvedChanges.Consume(); }
                SetComposition(placement, depth);
            }
        }

        private int ResolveCaptureLayer(int maskLayer)
        {
            if (captureLayerOverride >= 0 && captureLayerOverride <= 31)
                return captureLayerOverride;
            // Prevent PanoModeLoadingUI from sharing captureLayer 7 with PanoModeUI when both are active.
            if (transform.parent != null && transform.parent.name.IndexOf("Loading", StringComparison.OrdinalIgnoreCase) >= 0)
                return OverlayCaptureLayers.PanoLoading;
            return maskLayer == 7 ? 8 : 7;
        }

        private void DisableOwned()
        {
            if (flat != null) flat.enabled = false;
            if (ownsCurved) SetCurvedVisible(false);
            else if (curved) curved.enabled = false;
            if (curved) curvedChanges.Invalidate();
        }

        private void SetCurvedVisible(bool visible)
        {
            if (curved is CurvedOverlayCanvas owned) owned.SetVisible(visible);
        }

        private void OnDisable()
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            Camera.onPostRender -= CountCurvedRender;
#endif
            DisableOwned();
            curvedChanges.Clear();
        }

        private void OnDestroy()
        {
            if (flat != null) Destroy(flat);
            if (curved != null && ownsCurved) Destroy(curved);
        }

        public override Ray TransformRay(Ray ray) =>
            curved != null && curved.isActiveAndEnabled && shape == CanvasShape.Curved ? curved.TransformRay(ray) : ray;
    }

    // The SDK's overlayEnabled setter tears down the native layer. Its priority and redraw
    // hooks allow a temporary hide while the SDK continues to own the curved geometry.
    internal sealed class CurvedOverlayCanvas : OVROverlayCanvas
    {
        bool visible = true;
        MeshRenderer mask;
        public override bool IsCanvasPriority => visible && base.IsCanvasPriority;
        protected override bool ShouldRender()
        {
            ApplyVisibility();
            return visible && base.ShouldRender();
        }

        internal void SetVisible(bool value)
        {
            visible = value;
            ApplyVisibility();
        }

        private void ApplyVisibility()
        {
            if (Overlay) Overlay.hidden = !IsCanvasPriority;
            if (!mask && Overlay)
            {
                var generator = GetComponentInChildren<OVROverlayMeshGenerator>(true);
                if (generator) mask = generator.GetComponent<MeshRenderer>();
            }
            if (mask) mask.forceRenderingOff = !visible;
        }
    }
}
