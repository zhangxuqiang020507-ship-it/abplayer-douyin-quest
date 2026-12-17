using System;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace ABPlayer
{
    internal sealed class EmptyRaycastGraphic : Image
    {
        protected override void OnPopulateMesh(VertexHelper vh) => vh.Clear();
    }

    internal static class CatalogWidgets
    {
        public static RectTransform Rect(Transform parent, string name)
        {
            var rect = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
            rect.SetParent(parent,false); rect.gameObject.layer = parent.gameObject.layer;
            return rect;
        }
        public static void Box(RectTransform rect, float x,float y,float width,float height)
        {
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0,1);
            rect.anchoredPosition3D = new Vector3(x,-y,0); rect.sizeDelta = new Vector2(width,height);
        }
        public static void Stretch(RectTransform rect)
        {
            rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one; rect.offsetMin = rect.offsetMax = Vector2.zero;
        }
        public static EmptyRaycastGraphic HitPlate(RectTransform rect)
        {
            var plate = rect.gameObject.AddComponent<EmptyRaycastGraphic>();
            plate.color = Color.clear;
            plate.raycastTarget = true;
            plate.canvasRenderer.cullTransparentMesh = false;
            return plate;
        }
        public static Image Surface(RectTransform rect, Color color, bool hit = true, Sprite sprite = null)
        {
            var image = rect.gameObject.AddComponent<Image>();
            image.sprite = sprite ? sprite : color.a > 0 ? CatalogAppearance.Active.panelSprite : null;
            if (image.sprite && image.sprite.border != Vector4.zero) image.type = Image.Type.Sliced;
            image.color = color; image.raycastTarget = hit;
            if (hit && color.a <= 0f) image.canvasRenderer.cullTransparentMesh = false;
            if (sprite && sprite == CatalogAppearance.Active.Pill && image.type == Image.Type.Sliced)
                rect.gameObject.AddComponent<PillShape>().Bind(image);
            return image;
        }
        public static Image RoundedSurface(RectTransform rect, Color color, float cornerRadius, bool hit = true)
        {
            var image = rect.gameObject.AddComponent<Image>();
            image.sprite = CatalogAppearance.Active.Pill;
            if (image.sprite && image.sprite.border != Vector4.zero) image.type = Image.Type.Sliced;
            image.color = color; image.raycastTarget = hit;
            if (hit && color.a <= 0f) image.canvasRenderer.cullTransparentMesh = false;
            if (image.type == Image.Type.Sliced)
                rect.gameObject.AddComponent<PillShape>().Bind(image, cornerRadius);
            return image;
        }
        public static TextOverflowModes SafeEllipsis(TMP_FontAsset font) =>
            font && font.HasCharacter('\u2026', false, false) ? TextOverflowModes.Ellipsis : TextOverflowModes.Truncate;
        public static TMP_Text Text(Transform parent, string name, string text, float size, Color color, bool center = false)
        {
            var label = Rect(parent,name).gameObject.AddComponent<TextMeshProUGUI>();
            label.font = CatalogAppearance.Active.textFont; label.fontSize = size; label.color = color; label.richText = false;
            label.raycastTarget = false; label.textWrappingMode = TextWrappingModes.NoWrap; label.overflowMode = SafeEllipsis(label.font);
            label.alignment = center ? TextAlignmentOptions.Center : TextAlignmentOptions.MidlineLeft;
            label.text = text; return label;
        }
        public static TMP_Text PanelText(Transform parent,string name,string text,float size,Color color,bool center=false) =>
            Text(parent,name,text,size,color,center);
        public static void FolderGlyph(Transform parent, float size, Color color)
        {
            var tab = Rect(parent, "Tab");
            Box(tab, 0, size * .13f, size * .48f, size * .28f);
            RoundedSurface(tab, color, size * .075f, false);
            var body = Rect(parent, "Folder");
            Box(body, 0, size * .28f, size, size * .62f);
            RoundedSurface(body, color, size * .095f, false);
        }
        public static TMP_Text Heading(RectTransform parent,string text,float width,CatalogAppearance style)
        {
            var label=PanelText(parent,"Title",text,style.headingSize,style.ink,true);
            label.font=style.cardTemplate.Title.font;
            Box(label.rectTransform,width*.15f,24,width*.7f,50);
            return label;
        }
        public static void MenuSurface(RectTransform rect,CatalogAppearance style) =>
            Surface(rect,Color.white,true,style.contextSprite);
        public static Button PictureButton(Transform parent,string name,Action click)
        {
            var rect=Rect(parent,name);
            var face=Surface(rect,Color.clear);
            var button=AttachButton(rect,face);
            var hover=rect.gameObject.AddComponent<ButtonHoverColorEffect>();
            hover.normalColor=Color.clear;
            hover.hoverColor=new Color(1f,1f,1f,.12f);
            hover.selectedColor=new Color(1f,1f,1f,.18f);
            hover.RefreshVisual();
            button.onClick.AddListener(()=>click());
            return button;
        }
        public static Button Button(Transform parent,string caption,Action click, CatalogAppearance style, bool selected = false)
        {
            var control = UnityEngine.Object.Instantiate(style.tagTemplate,parent,false);
            control.name = caption;
            var button = control.GetComponent<Button>();
            var background = control.GetComponent<ButtonHoverColorEffect>();
            background.startSelected = selected;
            background.SetSelected(selected);
            background.RefreshVisual();
            var label = control.GetComponentInChildren<TMP_Text>(true);
            label.richText = false; label.raycastTarget = false;
            label.text = caption; label.fontSize = style.labelSize;
            var ink = label.gameObject.AddComponent<CatalogTagInk>();
            ink.Select(selected);
            if (click != null) button.onClick.AddListener(() => click());
            return button;
        }
        internal static Button AttachButton(RectTransform rect, Graphic target)
        {
            var button = rect.gameObject.AddComponent<Button>();
            button.transition = Selectable.Transition.None;
            button.targetGraphic = target;
            // Selectable.OnEnable runs with default ColorTint before Transition.None is assigned;
            // if built under a non-interactable CanvasGroup (e.g. panel fade-in), clear the stamped disabledColor.
            if (target) target.CrossFadeColor(Color.white, 0f, true, true);
            return button;
        }
        public static Button PillButton(Transform parent,string caption,Action click,CatalogAppearance style,
            bool selected=false,bool ghost=false,float fontSize=0)
        {
            var rect = Rect(parent,caption);
            var bg = Surface(rect,Color.clear,true,style.Pill);
            var button = AttachButton(rect, bg);
            var hover = rect.gameObject.AddComponent<ButtonHoverColorEffect>();
            hover.normalColor = ghost ? new Color(1f,1f,1f,0f) : new Color(1f,1f,1f,.18f);
            hover.hoverColor = ghost ? new Color(1f,1f,1f,.24f) : new Color(1f,1f,1f,.32f);
            hover.selectedColor = new Color(1f,1f,1f,.90f);
            hover.fadeDuration = .10f;
            hover.supportSelection = true;
            hover.startSelected = selected;
            hover.SetSelected(selected);
            hover.RefreshVisual();
            var label = Text(rect,"Label",caption,fontSize > 0 ? fontSize : style.labelSize,Color.white,true);
            Stretch(label.rectTransform);
            var pill = rect.gameObject.AddComponent<PillVisual>();
            pill.Bind(hover,label,ghost);
            pill.Select(selected);
            if (click != null) button.onClick.AddListener(() => click());
            return button;
        }
        public static void SetPillSelected(Button button,bool selected)
        {
            if (!button) return;
            if (button.TryGetComponent<PillVisual>(out var pill)) { pill.Select(selected); return; }
            if (button.TryGetComponent<ButtonHoverColorEffect>(out var hover)) hover.SetSelected(selected);
            var ink = button.GetComponentInChildren<CatalogTagInk>(true);
            if (ink) ink.Select(selected);
        }
        public static void Clear(Transform root)
        {
            for(int i=root.childCount-1;i>=0;i--) { var child=root.GetChild(i); child.gameObject.SetActive(false); UnityEngine.Object.Destroy(child.gameObject); }
        }
        public static TMP_InputField Input(Transform parent, string value, string placeholder, CatalogAppearance style, Action<string> submit)
        {
            var field=UnityEngine.Object.Instantiate(style.searchTemplate,parent,false).GetComponent<TMP_InputField>();
            field.name="Search";
            field.richText=false; field.textComponent.richText=false; field.lineType=TMP_InputField.LineType.SingleLine;
            field.restoreOriginalTextOnEscape=false;
            ((TMP_Text)field.placeholder).text=placeholder; field.SetTextWithoutNotify(value);
            void Finish(string input) { field.DeactivateInputField(); submit?.Invoke(input.Trim()); }
            field.onSubmit.AddListener(Finish);
            var search=field.GetComponentInChildren<Button>(true);
            search.name="搜索"; search.onClick.AddListener(()=>Finish(field.text));
            return field;
        }
    }
    internal sealed class CatalogTagInk : MonoBehaviour
    {
        bool selected;
        Image chevron;
        public void BindChevron(Image image) { chevron = image; Apply(); }
        public void Select(bool value) { selected = value; Apply(); }
        void OnEnable() => Apply();
        void Apply()
        {
            var profile = UIThemeManager.CurrentProfile;
            var label = GetComponent<TMP_Text>();
            if (!label) return;
            Color color = selected
                ? (profile ? profile.searchTagSelectedText : new Color32(76, 76, 76, 255))
                : (profile ? profile.searchTagDefaultText : Color.white);
            if (TryGetComponent<TextHoverEffect>(out var effect))
            {
                effect.normalColor = effect.hoverColor = effect.selectedColor = color;
                effect.enabled = false;
            }
            label.color = color;
            if (chevron) chevron.color = color;
            label.fontStyle = selected ? FontStyles.Bold : FontStyles.Normal;
        }
    }
    internal sealed class PillVisual : MonoBehaviour
    {
        ButtonHoverColorEffect hover;
        TMP_Text label;
        Graphic icon;
        bool ghost, selected;
        internal void Bind(ButtonHoverColorEffect effect, TMP_Text text, bool isGhost) { hover = effect; label = text; ghost = isGhost; }
        internal void BindIcon(Graphic glyph) { icon = glyph; Apply(); }
        public void Select(bool value) { selected = value; Apply(); }
        void OnEnable() => Apply();
        void Apply()
        {
            if (!hover || !label) return;
            hover.normalColor = ghost ? new Color(1f, 1f, 1f, 0f) : new Color(1f, 1f, 1f, .18f);
            hover.hoverColor = ghost ? new Color(1f, 1f, 1f, .24f) : new Color(1f, 1f, 1f, .32f);
            hover.selectedColor = new Color(1f, 1f, 1f, .90f);
            Color ink = selected ? new Color32(24, 24, 30, 255) : Color.white;
            label.color = ink;
            if (icon) icon.color = ink;
            label.fontStyle = selected ? FontStyles.Bold : FontStyles.Normal;
            hover.SetSelected(selected);
            hover.RefreshVisual();
        }
    }
    internal sealed class CatalogHover : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        public Action<bool> Change;
        bool hovered;
        public void OnPointerEnter(PointerEventData e) { hovered = true; Change?.Invoke(true); }
        public void OnPointerExit(PointerEventData e) { if (hovered) { hovered = false; Change?.Invoke(false); } }
        void OnDisable() { if (hovered) { hovered = false; Change?.Invoke(false); } }
    }
    internal sealed class PillShape : MonoBehaviour
    {
        Image image;
        Vector2 lastSize;
        float lastRefPpu, fixedRadius;

        public void Bind(Image target, float cornerRadius = 0f) { image = target; fixedRadius = cornerRadius; lastSize = Vector2.zero; Sync(); }
        void OnEnable() => Sync();
        void Start() => Sync();
        void OnRectTransformDimensionsChange() => Sync();

        void Sync()
        {
            if (!image) image = GetComponent<Image>();
            if (!image || !image.sprite || image.type != Image.Type.Sliced) return;
            var rect = image.rectTransform.rect;
            if (rect.width <= 0.5f || rect.height <= 0.5f) return;
            float refPpu = image.canvas ? image.canvas.referencePixelsPerUnit : 100f;
            if (Mathf.Approximately(rect.width, lastSize.x) && Mathf.Approximately(rect.height, lastSize.y) && Mathf.Approximately(refPpu, lastRefPpu)) return;
            lastSize = rect.size;
            lastRefPpu = refPpu;

            float maxRadius = Mathf.Max(1f, Mathf.Min(rect.width, rect.height) * 0.5f);
            float radius = fixedRadius > 0.5f ? Mathf.Min(fixedRadius, maxRadius) : maxRadius;
            float baseBorder = image.sprite.border.x * (refPpu / Mathf.Max(1f, image.sprite.pixelsPerUnit));
            if (baseBorder <= 0.01f) return;
            image.pixelsPerUnitMultiplier = Mathf.Clamp(baseBorder / radius, 0.05f, 32f);
        }
    }
    internal sealed class RoundedCoverCropper : MonoBehaviour
    {
        static readonly int HalfWidthId = Shader.PropertyToID("_HalfWidth");
        static readonly int HalfHeightId = Shader.PropertyToID("_HalfHeight");
        static readonly int RadiusId = Shader.PropertyToID("_Radius");
        static readonly int FeatherId = Shader.PropertyToID("_Feather");
        static readonly int UvRectXId = Shader.PropertyToID("_UVRectX");
        static readonly int UvRectYId = Shader.PropertyToID("_UVRectY");
        static readonly int UvRectWId = Shader.PropertyToID("_UVRectW");
        static readonly int UvRectHId = Shader.PropertyToID("_UVRectH");
        static readonly int UseUv1RectId = Shader.PropertyToID("_UseUV1Rect");

        RawImage raw;
        Material instance;
        Material source;
        Material lastRenderedMat;
        bool syncPending;
        float radius = 16f, feather = 1.5f, verticalBias = 0.72f;
        Vector4 lastKey;

        public void Bind(RawImage target, Material template, float cornerRadius, float featherPx = 1.5f, float verticalAnchor = 0.72f)
        {
            if (raw && raw != target) raw.UnregisterDirtyMaterialCallback(ScheduleSync);
            if (raw != target) target.RegisterDirtyMaterialCallback(ScheduleSync);
            raw = target;
            radius = cornerRadius;
            feather = featherPx;
            verticalBias = verticalAnchor;
            if (instance && source != template) { Destroy(instance); instance = null; }
            source = template;
            if (template)
            {
                if (!instance) instance = new Material(template);
                raw.material = instance;
            }
            raw.uvRect = new Rect(0f, 0f, 1f, 1f);
            lastKey = Vector4.zero;
            lastRenderedMat = null;
            Sync();
        }

        void OnEnable() { lastRenderedMat = null; Sync(); }
        void OnRectTransformDimensionsChange() => Sync();
        void ScheduleSync() => syncPending = true;
        void LateUpdate()
        {
            if (!syncPending) return;
            syncPending = false;
            Sync();
        }
        void OnDestroy()
        {
            if (raw) raw.UnregisterDirtyMaterialCallback(ScheduleSync);
            if (instance) Destroy(instance);
            instance = null;
            lastRenderedMat = null;
        }

        public void Sync()
        {
            if (!enabled || !raw || !instance || raw.material != instance) return;
            if (raw.uvRect != new Rect(0f, 0f, 1f, 1f)) raw.uvRect = new Rect(0f, 0f, 1f, 1f);
            var r = raw.rectTransform.rect;
            if (r.width <= 0.5f || r.height <= 0.5f) return;
            var tex = raw.texture;
            float tw = tex ? tex.width : r.width;
            float th = tex ? tex.height : r.height;
            var rendered = raw.materialForRendering;
            var key = new Vector4(r.width, r.height, tw, th);
            if (key == lastKey && rendered == lastRenderedMat) return;
            lastKey = key;
            lastRenderedMat = rendered;

            float targetAspect = r.width / r.height;
            float texAspect = tw / Mathf.Max(1f, th);
            float ux = 0f, uy = 0f, uw = 1f, uh = 1f;
            if (tex && !Mathf.Approximately(targetAspect, texAspect))
            {
                if (texAspect > targetAspect) { uw = targetAspect / texAspect; ux = (1f - uw) * 0.5f; }
                else { uh = texAspect / targetAspect; uy = (1f - uh) * verticalBias; }
            }
            Apply(instance, r.width * 0.5f, r.height * 0.5f, ux, uy, uw, uh);
            // UGUI Mask clones `instance` via StencilMaterial.Add; mirror live crop uniforms onto the
            // active masked copy so downloaded textures never stay frozen at UV (0,0,1,1).
            if (rendered && rendered != instance) Apply(rendered, r.width * 0.5f, r.height * 0.5f, ux, uy, uw, uh);
        }

        void Apply(Material mat, float halfW, float halfH, float ux, float uy, float uw, float uh)
        {
            mat.SetFloat(HalfWidthId, halfW);
            mat.SetFloat(HalfHeightId, halfH);
            mat.SetFloat(RadiusId, radius);
            mat.SetFloat(FeatherId, feather);
            mat.SetFloat(UvRectXId, ux);
            mat.SetFloat(UvRectYId, uy);
            mat.SetFloat(UvRectWId, uw);
            mat.SetFloat(UvRectHId, uh);
            mat.SetFloat(UseUv1RectId, 0f);
        }
    }
}
