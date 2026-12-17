using UnityEngine;

namespace ABPlayer
{
    [DefaultExecutionOrder(105)]
    public class CursorUnderlayRenderer : MonoBehaviour
    {
        [System.Serializable]
        public struct CursorGroup { public GameObject root; public Renderer anchor; }
        public CursorGroup[] cursors;
        public int cursorLayer, maskLayer, textureSize, compositionDepth;
        static readonly int ColorId = Shader.PropertyToID("_Color");
        static readonly int RadialGradientScaleId = Shader.PropertyToID("_RadialGradientScale");
        SharedOVROverlayCanvas[] captures;
        MaterialPropertyBlock probeBlock;
        Color[] lastColors;
        float[] lastRadialScales;
        bool[] hasSampledVisual;
        bool[] lastPlaneAligned;
        SharedOVROverlayCanvas panel;
        Camera eye;

        internal bool PanelDrawsCursorInEye
        {
            get
            {
                return panel && panel.DrawsInWorld;
            }
        }

        void Start()
        {
            captures = new SharedOVROverlayCanvas[cursors.Length];
            probeBlock = new MaterialPropertyBlock();
            lastColors = new Color[cursors.Length];
            lastRadialScales = new float[cursors.Length];
            hasSampledVisual = new bool[cursors.Length];
            lastPlaneAligned = new bool[cursors.Length];
            var rig = FindFirstObjectByType<OVRCameraRig>();
            eye = rig ? rig.centerEyeAnchor.GetComponent<Camera>() : Camera.main;
            var root = ABPlayer.Interaction.CommonData.Instance?.UIParent;
            if (root) panel = root.GetComponent<SharedOVROverlayCanvas>();
        }

        void LateUpdate()
        {
            // World canvases and their reticles are rendered by the same stereo cameras.
            if (!SharedOVROverlayCanvas.XrActive || !eye || PanelDrawsCursorInEye)
            {
                HideCursors();
                return;
            }
            for (int i = 0; i < cursors.Length; i++)
            {
                var cursor = cursors[i];
                bool show = cursor.root && cursor.anchor && cursor.root.activeInHierarchy && cursor.anchor.enabled && cursor.anchor.gameObject.activeInHierarchy;
                if (!show)
                {
                    hasSampledVisual[i] = false;
                    if (captures[i]) captures[i].enabled = false;
                    continue;
                }
                if (!captures[i])
                {
                    var node = new GameObject("ABPlayer cursor layer") { hideFlags = HideFlags.DontSave };
                    node.transform.SetParent(transform, false);
                    var group = node.AddComponent<SharedOVROverlayCanvas>();
                    group.isCursorLayer = true;
                    group.alwaysRedraw = false;
                    group.drawInterval = 1;
                    group.drawOffset = i;
                    group.sourceRenderers = cursor.root.GetComponentsInChildren<Renderer>(true);
                    int assignedLayer = i == 0 ? cursorLayer : Mathf.Min(30, 17 + i - 1);
                    if (assignedLayer == maskLayer) assignedLayer = Mathf.Min(30, assignedLayer + 1);
                    group.captureLayer = assignedLayer;
                    group.maskLayer = maskLayer;
                    group.boundsPadding = 0.001f;
                    group.textureResolution = new Vector2Int(textureSize, textureSize);
                    group.compositionDepth = compositionDepth - i;
                    group.SetViewer(eye);
                    captures[i] = group;
                }
                var target = captures[i];
                var center = cursor.anchor.bounds.center;
                Vector3 look = center - eye.transform.position;
                Vector3 anchorFwd = cursor.anchor.transform.forward;
                bool planeAligned = false;
                if (anchorFwd.sqrMagnitude > 1e-6f && look.sqrMagnitude > 1e-6f)
                {
                    Vector3 fwd = Vector3.Dot(anchorFwd, look) >= 0f ? anchorFwd : -anchorFwd;
                    // Align parallel to the reticle plane whenever comfortably front-facing (>8 cm clearance)
                    // so head motion never rotates the capture AABB or foreshortens the reticle.
                    if (Vector3.Dot(look, fwd.normalized) > 0.08f)
                    {
                        planeAligned = true;
                        Vector3 up = cursor.anchor.transform.up;
                        if (Vector3.Cross(fwd, up).sqrMagnitude < 1e-6f) up = eye.transform.up;
                        target.transform.SetPositionAndRotation(center, Quaternion.LookRotation(fwd, up));
                    }
                    else
                    {
                        target.transform.SetPositionAndRotation(center, Quaternion.LookRotation(look, eye.transform.up));
                    }
                }
                else if (look.sqrMagnitude > 1e-6f)
                {
                    target.transform.SetPositionAndRotation(center, Quaternion.LookRotation(look, eye.transform.up));
                }
                else
                {
                    target.transform.position = center;
                }
                bool orientationModeChanged = hasSampledVisual[i] && lastPlaneAligned[i] != planeAligned;
                lastPlaneAligned[i] = planeAligned;
                if (orientationModeChanged) target.RequestImmediateRedraw();
                if (probeBlock != null)
                {
                    cursor.anchor.GetPropertyBlock(probeBlock);
                    Color curColor = probeBlock.GetColor(ColorId);
                    float curScale = probeBlock.GetFloat(RadialGradientScaleId);
                    float colorDiffSq =
                        (curColor.r - lastColors[i].r) * (curColor.r - lastColors[i].r) +
                        (curColor.g - lastColors[i].g) * (curColor.g - lastColors[i].g) +
                        (curColor.b - lastColors[i].b) * (curColor.b - lastColors[i].b) +
                        (curColor.a - lastColors[i].a) * (curColor.a - lastColors[i].a);
                    if (!hasSampledVisual[i] || colorDiffSq > 1.5e-5f || Mathf.Abs(curScale - lastRadialScales[i]) > 0.002f)
                    {
                        hasSampledVisual[i] = true;
                        lastColors[i] = curColor;
                        lastRadialScales[i] = curScale;
                        target.RequestImmediateRedraw();
                    }
                }
                target.enabled = true;
            }
        }

        void OnDisable() => HideCursors();

        void HideCursors()
        {
            if (captures == null) return;
            foreach (var group in captures) if (group) group.enabled = false;
        }

        void OnDestroy()
        {
            if (captures != null)
                foreach (var group in captures) if (group) Destroy(group.gameObject);
        }
    }
}
