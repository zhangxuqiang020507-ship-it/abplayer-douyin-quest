#if ABPLAYER_FIELD_DEBUG
using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer.FieldDebug
{
    /// <summary>
    /// Compact TopBar right-side REC capsule widget for both Browse/Tasks and Playback toolbars.
    /// Zero per-frame allocation when idle; updates timer text only once per second while recording.
    /// </summary>
    public sealed class FieldDebugTopBarWidget : MonoBehaviour
    {
        public const float BrowseButtonWidth = 92f;
        public const float BrowseRightReserve = 108f;
        public const float PlaybackButtonWidth = 66f;
        public const float PlaybackRightReserve = 74f;

        Button button;
        Image background, dot;
        ButtonHoverColorEffect hover;
        TMP_Text label;
        bool compact;
        int lastShownSeconds = -1;
        FieldDebugState lastVisualState = (FieldDebugState)(-1);
        bool lastVideoActive;

        static readonly Color IdleDot = new(0.98f, 0.30f, 0.34f, 0.95f);
        static readonly Color RecNormal = new(0.86f, 0.16f, 0.22f, 0.88f);
        static readonly Color RecHover = new(0.95f, 0.22f, 0.28f, 0.96f);
        static readonly Color ReqNormal = new(0.92f, 0.62f, 0.14f, 0.84f);
        static readonly Color ReqHover = new(0.98f, 0.70f, 0.20f, 0.94f);

        public static Button AttachBrowse(RectTransform header, CatalogAppearance style, float y, float height)
        {
            var btn = CreatePill(header, style, BrowseButtonWidth, height, false);
            Box((RectTransform)btn.transform, style.panel.x - style.inset - BrowseButtonWidth, y, BrowseButtonWidth, height);
            return btn;
        }

        public static Button AttachPlayback(RectTransform transport, CatalogAppearance style, float rightOffset = 26f)
        {
            var btn = CreatePill(transport, style, PlaybackButtonWidth, 34f, true);
            var rect = (RectTransform)btn.transform;
            rect.anchorMin = rect.anchorMax = rect.pivot = Vector2.one;
            rect.anchoredPosition3D = new Vector3(-rightOffset, -12f, 0f);
            rect.sizeDelta = new Vector2(PlaybackButtonWidth, 34f);
            return btn;
        }

        static Button CreatePill(RectTransform parent, CatalogAppearance style, float width, float height, bool isCompact)
        {
            var btn = PillButton(parent, "", FieldDebugRecorder.Toggle, style, false, isCompact, isCompact ? 14.5f : 17f);
            btn.name = "Debug录屏";
            var rect = (RectTransform)btn.transform;
            var widget = btn.gameObject.AddComponent<FieldDebugTopBarWidget>();
            widget.button = btn;
            widget.background = (Image)btn.targetGraphic;
            widget.hover = btn.GetComponent<ButtonHoverColorEffect>();
            widget.label = btn.GetComponentInChildren<TMP_Text>(true);
            widget.compact = isCompact;

            float dotSize = isCompact ? 8f : 10f;
            float dotLeft = isCompact ? 9f : 13f;
            var dotRect = Rect(rect, "Rec dot");
            dotRect.anchorMin = dotRect.anchorMax = new Vector2(0f, 0.5f);
            dotRect.pivot = new Vector2(0f, 0.5f);
            dotRect.anchoredPosition = new Vector2(dotLeft, 0f);
            dotRect.sizeDelta = new Vector2(dotSize, dotSize);
            widget.dot = Surface(dotRect, IdleDot, false, style.circleSprite);

            var textRect = widget.label.rectTransform;
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = new Vector2(dotLeft + dotSize + (isCompact ? 4f : 6f), 0f);
            textRect.offsetMax = new Vector2(-6f, 0f);
            widget.label.alignment = TextAlignmentOptions.MidlineLeft;
            widget.label.fontStyle = FontStyles.Bold;
            widget.label.color = Color.white;

            widget.RefreshVisual(true);
            return btn;
        }

        void OnEnable()
        {
            FieldDebugRecorder.StateChanged += OnRecorderStateChanged;
            RefreshVisual(true);
        }

        void OnDisable()
        {
            FieldDebugRecorder.StateChanged -= OnRecorderStateChanged;
        }

        void OnRecorderStateChanged() => RefreshVisual(true);

        void Update()
        {
            var st = FieldDebugRecorder.CurrentState;
            if (st != FieldDebugState.Recording) return;
            int sec = Mathf.FloorToInt(FieldDebugRecorder.ElapsedSeconds);
            if (sec != lastShownSeconds) RefreshVisual(false);
        }

        void RefreshVisual(bool forceColors)
        {
            if (!label || !hover) return;
            var st = FieldDebugRecorder.CurrentState;
            bool vid = FieldDebugRecorder.VideoActive;
            int sec = st == FieldDebugState.Recording ? Mathf.FloorToInt(FieldDebugRecorder.ElapsedSeconds) : -1;

            if (forceColors || st != lastVisualState || vid != lastVideoActive)
            {
                lastVisualState = st;
                lastVideoActive = vid;
                if (st == FieldDebugState.Recording)
                {
                    hover.normalColor = RecNormal;
                    hover.hoverColor = RecHover;
                    hover.selectedColor = RecHover;
                    if (dot) dot.color = Color.white;
                }
                else if (st == FieldDebugState.RequestingPermission || st == FieldDebugState.Finalizing)
                {
                    hover.normalColor = ReqNormal;
                    hover.hoverColor = ReqHover;
                    hover.selectedColor = ReqHover;
                    if (dot) dot.color = Color.white;
                }
                else
                {
                    hover.normalColor = compact ? new Color(1f, 1f, 1f, 0.08f) : new Color(1f, 1f, 1f, 0.16f);
                    hover.hoverColor = compact ? new Color(1f, 1f, 1f, 0.24f) : new Color(1f, 1f, 1f, 0.30f);
                    hover.selectedColor = new Color(1f, 1f, 1f, 0.90f);
                    if (dot) dot.color = IdleDot;
                }
                hover.SetSelected(false);
                hover.RefreshVisual();
                button.interactable = st != FieldDebugState.Finalizing;
            }

            if (sec != lastShownSeconds || forceColors)
            {
                lastShownSeconds = sec;
                if (dot && st == FieldDebugState.Recording)
                    dot.color = (sec & 1) == 0 ? Color.white : new Color(1f, 1f, 1f, 0.52f);
                label.text = st switch
                {
                    FieldDebugState.RequestingPermission => compact ? "授权" : "授权中",
                    FieldDebugState.Finalizing => compact ? "保存" : "保存中",
                    FieldDebugState.Recording => $"{sec / 60:00}:{sec % 60:00}",
                    _ => "REC"
                };
            }
        }
    }
}
#endif
