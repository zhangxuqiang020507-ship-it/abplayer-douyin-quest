using System.Collections;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;

namespace ABPlayer
{
    public class MarqueeTextEffect : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        public TextMeshProUGUI targetText;
        public float scrollSpeed = 50f;
        public float pauseBeforeReset = .25f;
        public float edgeFadeWidth = 20f;
        readonly TextMarquee marquee = new TextMarquee();

        public void OnPointerEnter(PointerEventData _) =>
            marquee.Begin(this, targetText, targetText ? targetText.rectTransform.parent as RectTransform : null,
                scrollSpeed, pauseBeforeReset, edgeFadeWidth);
        public void OnPointerExit(PointerEventData _) => marquee.EndOnPointerExit();
        public void ResetImmediate() => marquee.ResetImmediate(targetText);
        void OnDisable() => marquee.End();
        void OnDestroy() => marquee.End();
    }

    // Both the world-space title interactable and list item pointer events animate the authored TMP mesh.
    internal sealed class TextMarquee
    {
        TextMeshProUGUI text;
        MonoBehaviour owner;
        Coroutine animation;
        Vector2 rest, start;
        TextOverflowModes overflow;
        TextAlignmentOptions alignment;
        bool capturedState;
        bool deferredEnd;
        float cachedScaleRatio = 1f;

        const float HoverDwellSeconds = 0.55f;

        void ClearDeferredEnd()
        {
            if (!deferredEnd) return;
            deferredEnd = false;
            PassthroughFrostedPanel.HeadMotionStopped -= OnDeferredEndHeadStopped;
        }

        void OnDeferredEndHeadStopped()
        {
            ClearDeferredEnd();
            End();
        }

        public void Begin(MonoBehaviour host, TextMeshProUGUI label, RectTransform viewport, float speed, float pause, float fade)
        {
            if (!label || speed <= 0) return;
            bool reusingCaptured = deferredEnd && capturedState && text == label;
            if (deferredEnd)
            {
                ClearDeferredEnd();
                if (!reusingCaptured) End();
            }
            if (animation != null) return;
            var clip = viewport ? viewport : host.transform as RectTransform;
            if (!clip) { if (reusingCaptured) End(); return; }
            float clipWidth = clip.rect.width;
            if (clipWidth <= 1f || label.preferredWidth <= clipWidth + 2f) { if (reusingCaptured) End(); return; }
            owner = host;
            text = label;
            // Require a brief steady hover dwell with the head still before mutating TMP meshes
            // and starting 24Hz scrolling so casual ray sweeps never trigger 3072x2304 UI redraws.
            animation = owner.StartCoroutine(DeferredBegin(clip, speed, pause, fade, reusingCaptured));
        }

        IEnumerator DeferredBegin(RectTransform clip, float speed, float pause, float fade, bool reusingCaptured)
        {
            float stillElapsed = 0f;
            while (text && clip && stillElapsed < HoverDwellSeconds)
            {
                yield return null;
                if (!text || !clip) break;
                if (PassthroughFrostedPanel.IsHeadMovingNow())
                {
                    stillElapsed = 0f;
                    continue;
                }
                stillElapsed += Mathf.Min(Time.unscaledDeltaTime, 0.05f);
            }
            if (!text || !clip || PassthroughFrostedPanel.IsHeadMovingNow())
            {
                animation = null;
                if (capturedState) End();
                else { text = null; owner = null; }
                yield break;
            }
            if (!reusingCaptured && !PrepareMesh(clip))
            {
                animation = null;
                text = null;
                owner = null;
                yield break;
            }
            yield return Scroll(clip, speed, pause, fade);
        }

        bool PrepareMesh(RectTransform clip)
        {
            if (!text || !clip) return false;
            var rect = text.rectTransform;
            float clipWidth = clip.rect.width;
            if (clipWidth <= 1f || text.preferredWidth <= clipWidth + 2f) return false;
            text.ForceMeshUpdate(true, false);
            bool stretched = rect.anchorMin == Vector2.zero && rect.anchorMax == Vector2.one;
            rest = stretched ? Vector2.zero : rect.anchoredPosition;
            rect.anchoredPosition = rest;
            overflow = text.overflowMode;
            alignment = text.alignment;
            capturedState = true;
            var root = clip;
            while (root.parent is RectTransform parent && !parent.GetComponent<Canvas>()) root = parent;
            cachedScaleRatio = Mathf.Abs(root.lossyScale.x) / Mathf.Max(.00001f, Mathf.Abs(clip.lossyScale.x));
            float baseline = Baseline();
            text.overflowMode = TextOverflowModes.Overflow;
            text.horizontalAlignment = HorizontalAlignmentOptions.Left;
            text.ForceMeshUpdate(true, false);
            float afterBaseline = Baseline();
            float yDelta = Mathf.Clamp((baseline - afterBaseline) * rect.localScale.y, -8f, 8f);
            start = rest + Vector2.up * yDelta;
            return true;
        }

        float Baseline()
        {
            var info = text.textInfo;
            for (int i = 0; i < info.characterCount; i++)
                if (info.characterInfo[i].isVisible) return info.characterInfo[i].baseLine;
            return text.textBounds.center.y;
        }

        IEnumerator Scroll(RectTransform viewport, float speed, float pause, float fade)
        {
            yield return null;
            if (!text || !viewport) { End(); yield break; }
            var rect = text.rectTransform;
            float overflowWidth = Mathf.Max(0f, text.preferredWidth - viewport.rect.width + 24f);
            if (overflowWidth <= 4f) { End(); yield break; }
            float distance = overflowWidth * rect.localScale.x;
            var endPause = new WaitForSecondsRealtime(Mathf.Max(.45f, pause + .5f));
            var startPause = new WaitForSecondsRealtime(Mathf.Max(.35f, pause + .3f));
            const float StepInterval = 1f / 24f;
            while (text && viewport)
            {
                float offset = 0f;
                float moveElapsed = 0f;
                float stepTimer = 0f;
                rect.anchoredPosition = start;
                FadeEdges(viewport, fade);
                while (offset < distance)
                {
                    yield return null;
                    if (!text || !viewport) { End(); yield break; }
                    if (PassthroughFrostedPanel.IsHeadMovingNow())
                    {
                        moveElapsed = 0f;
                        stepTimer = 0f;
                        continue;
                    }
                    float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);
                    moveElapsed += dt;
                    stepTimer += dt;
                    if (stepTimer + 0.0005f < StepInterval && offset + speed * moveElapsed < distance) continue;
                    offset = Mathf.Min(distance, offset + speed * moveElapsed);
                    moveElapsed = 0f;
                    stepTimer = stepTimer >= StepInterval ? Mathf.Min(stepTimer - StepInterval, StepInterval * 0.5f) : 0f;
                    rect.anchoredPosition = start + Vector2.left * offset;
                    FadeEdges(viewport, fade);
                }
                if (!text || !viewport) { End(); yield break; }
                yield return endPause;
                while (text && viewport && PassthroughFrostedPanel.IsHeadMovingNow()) yield return null;
                if (!text || !viewport) { End(); yield break; }
                rect.anchoredPosition = start;
                FadeEdges(viewport, fade);
                yield return startPause;
                while (text && viewport && PassthroughFrostedPanel.IsHeadMovingNow()) yield return null;
            }
        }

        void FadeEdges(RectTransform viewport, float width)
        {
            if (!text || !viewport || width <= 0) return;
            width = Mathf.Min(viewport.rect.width / 4f, width * cachedScaleRatio);
            if (width <= 0) return;
            byte liveAlpha = (byte)Mathf.RoundToInt(Mathf.Clamp01(text.color.a) * 255f);
            var info = text.textInfo;
            var bounds = viewport.rect;
            Matrix4x4 toViewport = viewport.worldToLocalMatrix * text.rectTransform.localToWorldMatrix;
            for (int i = 0; i < info.characterCount; i++)
            {
                var letter = info.characterInfo[i];
                if (!letter.isVisible) continue;
                var mesh = info.meshInfo[letter.materialReferenceIndex];
                if (mesh.colors32 == null || letter.vertexIndex + 3 >= mesh.colors32.Length) continue;
                for (int j = letter.vertexIndex; j < letter.vertexIndex + 4; j++)
                {
                    float x = toViewport.MultiplyPoint3x4(mesh.vertices[j]).x;
                    float t = Mathf.Clamp01(Mathf.Min(x - bounds.xMin, bounds.xMax - x) / width);
                    mesh.colors32[j].a = (byte)Mathf.RoundToInt(liveAlpha * t * t * (3f - 2f * t));
                }
            }
            text.UpdateVertexData(TMP_VertexDataUpdateFlags.Colors32);
        }

        public void EndOnPointerExit()
        {
            if (capturedState && PassthroughFrostedPanel.IsHeadMovingNow())
            {
                if (animation != null && owner) owner.StopCoroutine(animation);
                animation = null;
                if (!deferredEnd)
                {
                    deferredEnd = true;
                    PassthroughFrostedPanel.HeadMotionStopped += OnDeferredEndHeadStopped;
                }
                return;
            }
            End();
        }

        public void End()
        {
            ClearDeferredEnd();
            if (animation != null && owner) owner.StopCoroutine(animation);
            animation = null;
            if (text && capturedState)
            {
                bool stretched = text.rectTransform.anchorMin == Vector2.zero && text.rectTransform.anchorMax == Vector2.one;
                text.rectTransform.anchoredPosition = stretched ? Vector2.zero : rest;
                text.alignment = alignment;
                text.overflowMode = overflow;
                if (text.isActiveAndEnabled) text.ForceMeshUpdate(false, false);
            }
            capturedState = false;
            text = null;
            owner = null;
        }

        public void ResetImmediate(TextMeshProUGUI fallbackTarget)
        {
            if (animation == null && !capturedState)
            {
                if (fallbackTarget)
                {
                    var rt = fallbackTarget.rectTransform;
                    if (rt.anchorMin == Vector2.zero && rt.anchorMax == Vector2.one) rt.anchoredPosition = Vector2.zero;
                }
                return;
            }
            bool hadCaptured = capturedState;
            var label = text ? text : fallbackTarget;
            bool willRefreshInEnd = hadCaptured && text && text == label && text.isActiveAndEnabled;
            End();
            if (!label || !hadCaptured) return;
            bool stretched = label.rectTransform.anchorMin == Vector2.zero && label.rectTransform.anchorMax == Vector2.one;
            if (stretched) label.rectTransform.anchoredPosition = Vector2.zero;
            if (!willRefreshInEnd && label.isActiveAndEnabled) label.ForceMeshUpdate(false, false);
        }
    }
}
