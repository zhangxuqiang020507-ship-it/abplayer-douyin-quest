using System.Collections;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace ABPlayer
{
    public class HoveImageToggle : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler, IPointerClickHandler
    {
        CanvasGroup background;
        readonly Tween fade = new();
        Coroutine clickDelay;
        bool hovering;

        void Awake()
        {
            if (transform.childCount > 0) background = transform.GetChild(0).GetComponent<CanvasGroup>();
        }

        void OnEnable() => ResetBackground();
        void OnDisable()
        {
            if (clickDelay != null) StopCoroutine(clickDelay);
            clickDelay = null;
            hovering = false;
            ResetBackground();
        }

        void ResetBackground()
        {
            fade.Stop(this);
            if (!background) return;
            background.alpha = 0f;
            background.gameObject.SetActive(false);
        }

        public void OnPointerEnter(PointerEventData _)
        {
            hovering = true;
            if (clickDelay == null) Fade(true);
            ABPlayer.Haptics.Hover();
        }
        public void OnPointerExit(PointerEventData _) { hovering = false; Fade(false); }
        public void OnPointerClick(PointerEventData _)
        {
            if (!isActiveAndEnabled) return;
            if (clickDelay != null) StopCoroutine(clickDelay);
            ResetBackground();
            clickDelay = StartCoroutine(ResumeHover());
        }

        IEnumerator ResumeHover()
        {
            yield return new WaitForSecondsRealtime(.2f);
            clickDelay = null;
            if (hovering) Fade(true);
        }

        void Fade(bool show)
        {
            if (!background) return;
            float from = background.alpha, to = show ? 1f : 0f;
            if (Mathf.Abs(from - to) <= 1e-4f && background.gameObject.activeSelf == show)
            {
                fade.Stop(this);
                return;
            }
            if (show && !background.gameObject.activeSelf) background.gameObject.SetActive(true);
            float dur = PassthroughFrostedPanel.IsHeadMovingNow() ? 0f : .1f;
            fade.Play(this, dur, t =>
            {
                background.alpha = Mathf.Lerp(from, to, t);
                if (!show && t >= 1f) background.gameObject.SetActive(false);
            });
        }
    }
}
