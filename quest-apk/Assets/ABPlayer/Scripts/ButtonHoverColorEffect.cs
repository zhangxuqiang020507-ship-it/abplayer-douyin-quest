using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace ABPlayer
{
    public class ButtonHoverColorEffect : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        public Color normalColor, hoverColor, selectedColor;
        public float fadeDuration;
        public bool supportSelection, startSelected, enableScaleEffect;
        public Vector3 normalScale, hoverScale;
        public float scaleDuration;
        [System.NonSerialized] public Image buttonImage;
        [System.NonSerialized] public RectTransform rectTransform;
        [System.NonSerialized] public bool isHovering, isSelected;
        [System.NonSerialized] public bool useExternalVisual;
        public System.Action<bool> ExternalHoverChanged;
        readonly Tween colorTween = new();
        readonly Tween scaleTween = new();
        Color TargetColor => supportSelection && isSelected ? selectedColor : isHovering ? hoverColor : normalColor;

        void Awake()
        {
            buttonImage = GetComponent<Image>();
            rectTransform = (RectTransform)transform;
            isSelected = supportSelection && startSelected;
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
            isHovering = false;
            colorTween.Stop(this);
            scaleTween.Stop(this);
            if (useExternalVisual)
            {
                if (wasHovering) ExternalHoverChanged?.Invoke(false);
                return;
            }
            if (enableScaleEffect && rectTransform && normalScale != Vector3.zero)
                rectTransform.localScale = normalScale;
        }

        public void OnPointerEnter(PointerEventData _)
        {
            SetHover(true);
            ABPlayer.Haptics.Hover();
        }
        public void OnPointerExit(PointerEventData _) => SetHover(false);

        static bool SameColor(Color a, Color b) =>
            Mathf.Abs(a.r - b.r) <= 1e-4f && Mathf.Abs(a.g - b.g) <= 1e-4f &&
            Mathf.Abs(a.b - b.b) <= 1e-4f && Mathf.Abs(a.a - b.a) <= 1e-4f;

        void UpdateScale(bool expand)
        {
            if (useExternalVisual || !enableScaleEffect || !rectTransform) return;
            Vector3 from = rectTransform.localScale;
            Vector3 to = expand ? hoverScale : normalScale;
            if ((from - to).sqrMagnitude <= 1e-6f)
            {
                scaleTween.Stop(this);
                return;
            }
            float dur = PassthroughFrostedPanel.IsHeadMovingNow() ? 0f : scaleDuration;
            scaleTween.Play(this, dur, t => rectTransform.localScale = Vector3.Lerp(from, to, t));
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
            FadeColor();
            UpdateScale(hovered && !(supportSelection && isSelected));
        }

        void FadeColor()
        {
            if (useExternalVisual || !buttonImage) return;
            Color from = buttonImage.color, to = TargetColor;
            if (SameColor(from, to))
            {
                colorTween.Stop(this);
                return;
            }
            float dur = PassthroughFrostedPanel.IsHeadMovingNow() ? 0f : fadeDuration;
            colorTween.Play(this, dur, t => buttonImage.color = Color.Lerp(from, to, t));
        }

        public void SetSelected(bool selected)
        {
            if (supportSelection && isSelected == selected) return;
            supportSelection = true;
            isSelected = selected;
            if (useExternalVisual) return;
            FadeColor();
            UpdateScale(isHovering && !isSelected);
        }

        public void RefreshVisual()
        {
            if (useExternalVisual) return;
            colorTween.Stop(this);
            if (buttonImage && !SameColor(buttonImage.color, TargetColor)) buttonImage.color = TargetColor;
            bool expand = isHovering && !(supportSelection && isSelected);
            if (enableScaleEffect && rectTransform && !expand && normalScale != Vector3.zero)
                rectTransform.localScale = normalScale;
        }
    }
}
