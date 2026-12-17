using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace ABPlayer
{
    public class ButtonHoverAlphaEffect : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        public float normalAlpha, hoverAlpha, selectedAlpha, fadeDuration;
        public bool supportSelection, startSelected, enableScaleEffect;
        public Vector3 normalScale, hoverScale;
        public float scaleDuration;
        public bool enableSizeEffect;
        public float hoverSizeIncreasePixels, sizeDuration;

        [System.NonSerialized] public Image buttonImage;
        [System.NonSerialized] public RectTransform rectTransform;
        [System.NonSerialized] public bool isSelected, isHovering;
        [System.NonSerialized] public bool useExternalVisual;
        public System.Action<bool> ExternalHoverChanged;
        readonly Tween fade = new(), scale = new(), size = new();
        Vector2 normalSize;
        Vector3 baseScale = Vector3.one;
        float TargetAlpha => supportSelection && isSelected ? selectedAlpha : isHovering ? hoverAlpha : normalAlpha;
        bool UseScaleForSizeEffect =>
            enableSizeEffect && !enableScaleEffect && rectTransform &&
            rectTransform.childCount == 0 && normalSize.x > 1f && normalSize.y > 1f;

        Vector3 TargetSizeScale(bool expand)
        {
            Vector3 rest = baseScale == Vector3.zero ? Vector3.one : baseScale;
            if (!expand) return rest;
            return new Vector3(
                rest.x * (normalSize.x + hoverSizeIncreasePixels) / normalSize.x,
                rest.y * (normalSize.y + hoverSizeIncreasePixels) / normalSize.y,
                rest.z);
        }

        void Awake()
        {
            buttonImage = GetComponent<Image>();
            rectTransform = (RectTransform)transform;
            normalSize = rectTransform.sizeDelta;
            baseScale = rectTransform.localScale == Vector3.zero ? Vector3.one : rectTransform.localScale;
            isSelected = supportSelection && startSelected;
            // Keep Pressed/Disabled ColorTint feedback intact while eliminating the default 0.1s
            // Highlighted/Selected CrossFadeColor ramp that dirties UIParent for 9 frames on hover.
            if (buttonImage && TryGetComponent<Button>(out var btn) &&
                btn.transition == Selectable.Transition.ColorTint && btn.targetGraphic == buttonImage)
            {
                var colors = btn.colors;
                colors.fadeDuration = 0f;
                colors.highlightedColor = colors.normalColor;
                colors.selectedColor = colors.normalColor;
                btn.colors = colors;
            }
        }

        void OnEnable() => RefreshVisual();
        void OnDisable()
        {
            bool wasHovering = isHovering;
            fade.Stop(this);
            scale.Stop(this);
            size.Stop(this);
            isHovering = false;
            if (useExternalVisual)
            {
                if (wasHovering) ExternalHoverChanged?.Invoke(false);
                return;
            }
            if (rectTransform)
            {
                if (enableScaleEffect && normalScale != Vector3.zero) rectTransform.localScale = normalScale;
                else if (UseScaleForSizeEffect) rectTransform.localScale = baseScale;
                if (enableSizeEffect && normalSize.sqrMagnitude > 1e-4f &&
                    (rectTransform.sizeDelta - normalSize).sqrMagnitude > 1e-4f)
                    rectTransform.sizeDelta = normalSize;
            }
        }

        public void OnPointerEnter(PointerEventData _)
        {
            SetHover(true);
            ABPlayer.Haptics.Hover();
        }
        public void OnPointerExit(PointerEventData _) => SetHover(false);

        void UpdateScaleAndSize(bool expand)
        {
            if (useExternalVisual || !rectTransform) return;
            bool snap = PassthroughFrostedPanel.IsHeadMovingNow();
            if (enableScaleEffect)
            {
                Vector3 from = rectTransform.localScale, to = expand ? hoverScale : normalScale;
                if ((from - to).sqrMagnitude <= 1e-6f) scale.Stop(this);
                else scale.Play(this, snap ? 0f : scaleDuration, t => rectTransform.localScale = Vector3.Lerp(from, to, t));
            }
            if (enableSizeEffect)
            {
                if (UseScaleForSizeEffect)
                {
                    if ((rectTransform.sizeDelta - normalSize).sqrMagnitude > 1e-4f)
                        rectTransform.sizeDelta = normalSize;
                    Vector3 from = rectTransform.localScale, to = TargetSizeScale(expand);
                    if ((from - to).sqrMagnitude <= 1e-6f) size.Stop(this);
                    else size.Play(this, snap ? 0f : sizeDuration, t => rectTransform.localScale = Vector3.Lerp(from, to, t));
                }
                else
                {
                    Vector2 from = rectTransform.sizeDelta;
                    Vector2 to = normalSize + (expand ? Vector2.one * hoverSizeIncreasePixels : Vector2.zero);
                    if ((from - to).sqrMagnitude <= 1e-4f) size.Stop(this);
                    else size.Play(this, snap ? 0f : sizeDuration, t => rectTransform.sizeDelta = Vector2.Lerp(from, to, t));
                }
            }
        }

        void SetHover(bool hovered)
        {
            if (isHovering == hovered) return;
            isHovering = hovered;
            if (useExternalVisual)
            {
                ExternalHoverChanged?.Invoke(hovered);
                return;
            }
            bool expand = hovered && !(supportSelection && isSelected);
            FadeAlpha();
            UpdateScaleAndSize(expand);
        }

        void SetAlpha(float a)
        {
            if (!buttonImage) return;
            var color = buttonImage.color;
            if (Mathf.Abs(color.a - a) <= 1e-4f) return;
            color.a = a;
            buttonImage.color = color;
        }

        void FadeAlpha()
        {
            if (useExternalVisual || !buttonImage) return;
            float from = buttonImage.color.a, to = TargetAlpha;
            if (Mathf.Abs(from - to) <= 1e-4f)
            {
                fade.Stop(this);
                return;
            }
            float dur = PassthroughFrostedPanel.IsHeadMovingNow() ? 0f : fadeDuration;
            fade.Play(this, dur, t => SetAlpha(Mathf.Lerp(from, to, t)));
        }

        public void SetSelected(bool selected)
        {
            if (supportSelection && isSelected == selected) return;
            supportSelection = true;
            isSelected = selected;
            if (useExternalVisual) return;
            FadeAlpha();
            UpdateScaleAndSize(isHovering && !isSelected);
        }

        public void SetBaseSize(Vector2 baseSize)
        {
            if (!rectTransform) rectTransform = (RectTransform)transform;
            normalSize = baseSize;
            fade.Stop(this);
            size.Stop(this);
            if (useExternalVisual)
            {
                rectTransform.sizeDelta = baseSize;
                return;
            }
            SetAlpha(TargetAlpha);
            bool expand = isHovering && !(supportSelection && isSelected);
            if (UseScaleForSizeEffect)
            {
                rectTransform.sizeDelta = baseSize;
                rectTransform.localScale = TargetSizeScale(expand);
            }
            else
            {
                rectTransform.sizeDelta = baseSize + (enableSizeEffect && expand
                    ? Vector2.one * hoverSizeIncreasePixels : Vector2.zero);
            }
        }

        public void RefreshVisual()
        {
            if (useExternalVisual || !buttonImage) return;
            fade.Stop(this);
            SetAlpha(TargetAlpha);
            bool expand = isHovering && !(supportSelection && isSelected);
            if (enableScaleEffect && !expand && normalScale != Vector3.zero) rectTransform.localScale = normalScale;
            if (UseScaleForSizeEffect)
            {
                size.Stop(this);
                rectTransform.localScale = TargetSizeScale(expand);
            }
            else if (enableSizeEffect && !expand && normalSize.sqrMagnitude > 1e-4f)
            {
                rectTransform.sizeDelta = normalSize;
            }
        }
    }
}
