using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace ABPlayer
{
    public class TextHoverEffect : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        public Color normalColor, hoverColor, selectedColor;
        public float fadeDuration;
        public bool supportSelection, startSelected, enableScaleEffect;
        public Vector3 normalScale;
        [System.NonSerialized] public TMP_Text targetText;
        [System.NonSerialized] public bool isHovering, isSelected;
        readonly Tween colorTween = new();
        Color TargetColor => supportSelection && isSelected ? selectedColor : isHovering ? hoverColor : normalColor;

        void Awake()
        {
            targetText = GetComponent<TMP_Text>();
            isSelected = supportSelection && startSelected;
        }

        void OnEnable() => RefreshVisual();
        void OnDisable()
        {
            isHovering = false;
            colorTween.Stop(this);
        }

        public void OnPointerEnter(PointerEventData _) => SetHover(true);
        public void OnPointerExit(PointerEventData _) => SetHover(false);

        static bool SameColor(Color a, Color b) =>
            Mathf.Abs(a.r - b.r) <= 1e-4f && Mathf.Abs(a.g - b.g) <= 1e-4f &&
            Mathf.Abs(a.b - b.b) <= 1e-4f && Mathf.Abs(a.a - b.a) <= 1e-4f;

        void SetHover(bool hovered)
        {
            if (isHovering == hovered) return;
            isHovering = hovered;
            FadeColor();
        }

        void FadeColor()
        {
            if (!targetText) return;
            Color from = targetText.color, to = TargetColor;
            if (SameColor(from, to))
            {
                colorTween.Stop(this);
                return;
            }
            float dur = PassthroughFrostedPanel.IsHeadMovingNow() ? 0f : fadeDuration;
            colorTween.Play(this, dur, t => targetText.color = Color.Lerp(from, to, t));
        }

        public void SetSelected(bool selected)
        {
            if (supportSelection && isSelected == selected) return;
            supportSelection = true;
            isSelected = selected;
            FadeColor();
        }

        public void RefreshVisual()
        {
            colorTween.Stop(this);
            if (targetText && !SameColor(targetText.color, TargetColor)) targetText.color = TargetColor;
        }
    }
}
