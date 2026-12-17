using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    internal sealed class PhotoToolbar : IDisposable
    {
        internal const float BarHeight = 76f;

        readonly CatalogHomeView home;
        readonly CatalogAppearance style;
        readonly TopBarPanelView topBar;
        readonly RectTransform root;
        readonly RectTransform transport;
        readonly RectTransform titleMaskRect, metaLineRect;
        readonly RectTransform hoverTipRoot;
        readonly float photoTitleLeft, photoBaseTitleRight, photoTipRight;
        readonly TMP_Text titleText, metaText, feedbackText, hoverTipText;
        readonly MarqueeTextEffect titleMarquee;
        readonly Button backButton, prevButton, nextButton, depthButton, pcButton, deviceButton, immersiveButton, brightnessButton;
        readonly ButtonHoverColorEffect prevHover, nextHover, depthHover, pcHover, deviceHover, immersiveHover, brightnessHover;
        readonly Image pcSurface, deviceSurface, depthRing, immersiveSpriteImage;
        readonly Sprite immersiveOffSprite, immersiveOnSprite;
        readonly Graphic prevIcon, nextIcon, depthIcon, immersiveIcon, brightnessIcon;
        readonly Material depthRingMat;

        string hoveredTool = "";
        string feedback = "";
        bool lastTipVisible;
        string lastTipText = "";
        float hoverEnteredAt, feedbackUntil, lastBrightnessAlpha = -1f;
        int lastDepthVisualKey = -1;
        bool lastCanPrev = true, lastCanNext = true, lastImmersive, lastPcSelected = true, lastHasFeedback;
        bool feedbackPeeking, visualsInitialized;
        PhotoDepthVisualState lastDepthState;
        bool lastUseDevice;

        internal bool IsFeedbackPeeking => feedbackPeeking;

        static Texture2D backArrowTex, prevArrowTex, nextArrowTex, immersiveTex, brightnessTex;

        internal PhotoToolbar(CatalogHomeView owner, RectTransform container, TopBarPanelView barView)
        {
            home = owner;
            topBar = barView;
            style = (owner ? owner.Style : null) ?? CatalogAppearance.Active;
            root = container;
            if (!root || !style) return;

            transport = Rect(root, "PhotoTransport");
            transport.anchorMin = new Vector2(0f, 1f);
            transport.anchorMax = new Vector2(1f, 1f);
            transport.pivot = new Vector2(.5f, 1f);
            transport.anchoredPosition = Vector2.zero;
            transport.sizeDelta = new Vector2(0f, BarHeight);

            // Layout geometry mirrors PlaybackToolbar (950px capsule, 42px circular rhythm).
            const float iconSize = 42f;
            const float iconStep = 46f;
            const float dividerGap = 14f;
            float brightnessAt = 46f;
#if ABPLAYER_FIELD_DEBUG
            brightnessAt += FieldDebug.FieldDebugTopBarWidget.PlaybackRightReserve;
#endif
            float immersiveAt = brightnessAt + iconStep;
            float divider1Right = immersiveAt + iconSize * .5f + dividerGap * .5f;
            float nextAt = divider1Right + dividerGap * .5f + iconSize * .5f;
            float prevAt = nextAt + iconStep;
            float divider2Right = prevAt + iconSize * .5f + dividerGap * .5f;
            const float segWidth = 122f;
            float segRight = divider2Right + dividerGap * .5f + 4f;
            float depthAt = segRight + segWidth + 12f + iconSize * .5f;
            float titleLeft = 80f;
            float titleRight = depthAt + iconSize * .5f + 18f;
            float hoverTipRight = depthAt + iconSize * .5f + 12f;
            photoTitleLeft = titleLeft;
            photoBaseTitleRight = titleRight;
            photoTipRight = hoverTipRight;

            // Left: Back button mirroring video TopBarBackButton.
            Sprite stockBackSprite = ResolveStockBackSprite(barView ? barView.TopBarBackButton : null);
            backButton = LeftCircularButton(transport, "返回相册", stockBackSprite, BackArrowTexture(), () =>
            {
                Haptics.Click();
                home?.ClosePhotoFromUi();
            }, 40f, "back");

            // Left info block: title with MarqueeTextEffect + subtitle/metadata line.
            var titleMask = Rect(transport, "PhotoTitleMask");
            titleMaskRect = titleMask;
            InfoLine(titleMask, titleLeft, 10f, titleRight, 34f);
            titleMask.gameObject.AddComponent<RectMask2D>();
            Surface(titleMask, Color.clear, true, null);
            titleText = PanelText(titleMask, "PhotoTitle", "", style.playerTitleSize, style.ink);
            if (style.cardTemplate && style.cardTemplate.Title && style.cardTemplate.Title.font)
                titleText.font = style.cardTemplate.Title.font;
            Stretch(titleText.rectTransform);
            titleMarquee = titleMask.gameObject.AddComponent<MarqueeTextEffect>();
            titleMarquee.targetText = titleText as TextMeshProUGUI;
            titleMarquee.scrollSpeed = 64f;
            titleMarquee.edgeFadeWidth = 28f;

            var metaLine = Rect(transport, "PhotoMetaLine");
            metaLineRect = metaLine;
            InfoLine(metaLine, titleLeft, 44f, titleRight, 22f);
            metaText = PanelText(metaLine, "PhotoMeta", "", style.playerCaptionSize, style.muted);
            Stretch(metaText.rectTransform);

            // Right: 3D circular button with V2 optical prism ring (same atlas & shader as video).
            var iconAtlas = Resources.Load<Texture2D>("PlaybackIcons");
            depthButton = RightCircularRawButton(transport, "图片 3D", iconAtlas, 0, () =>
            {
                Haptics.Click();
                home?.TogglePhotoStereoFromUi();
            }, depthAt, out depthHover, out RawImage depthRaw, "depth");
            depthIcon = depthRaw;

            if (style.frameShader)
            {
                const float ringSize = 54f;
                depthRingMat = new Material(style.frameShader) { name = "Photo 3D circular V2 prism" };
                depthRingMat.SetVector("_PanelSize", new Vector4(ringSize, ringSize, 0f, 0f));
                depthRingMat.SetFloat("_GlowPadding", 6f);
                depthRingMat.SetFloat("_GlowWidthPixels", 7.5f);
                depthRingMat.SetFloat("_PanelStrokeWidthPixels", 3.4f);
                depthRingMat.SetFloat("_PanelCornerRadiusPixels", 21f);
                depthRingMat.SetFloat("_Speed", 0.65f);
                depthRingMat.SetFloat("_TrackLevel", 0.24f);
                depthRingMat.SetFloat("_ArcLevel", 1f);
                depthRingMat.SetFloat("_GlowLevel", 1.15f);
                depthRingMat.SetFloat("_FillStrength", 0f);
                depthRingMat.SetColor("_ColorBusy", style.preparingFrame);
                depthRingMat.SetColor("_ColorDone", style.readyFrame);

                var ringRect = Rect(depthButton.transform, "3D optical ring");
                ringRect.anchorMin = ringRect.anchorMax = ringRect.pivot = new Vector2(.5f, .5f);
                ringRect.anchoredPosition = Vector2.zero;
                ringRect.sizeDelta = new Vector2(ringSize, ringSize);
                ringRect.SetAsFirstSibling();
                depthRing = ringRect.gameObject.AddComponent<Image>();
                depthRing.material = depthRingMat;
                depthRing.color = Color.white;
                depthRing.raycastTarget = false;
                depthRing.enabled = false;
            }

            // Segmented source pill: [电脑 | 端侧]
            var segRoot = Rect(transport, "PhotoSourceSegment");
            segRoot.anchorMin = segRoot.anchorMax = new Vector2(1f, .5f);
            segRoot.pivot = new Vector2(1f, .5f);
            segRoot.anchoredPosition = new Vector2(-segRight, 0f);
            segRoot.sizeDelta = new Vector2(segWidth, 34f);
            Surface(segRoot, new Color(1f, 1f, 1f, .10f), false, style.Pill);

            pcButton = SegmentButton(segRoot, "电脑", 2f, 58f, () =>
            {
                Haptics.Click();
                home?.SelectPhotoSourceFromUi(false);
            }, out pcSurface, out pcHover, "pc");
            deviceButton = SegmentButton(segRoot, "端侧", 62f, 58f, () =>
            {
                Haptics.Click();
                home?.SelectPhotoSourceFromUi(true);
            }, out deviceSurface, out deviceHover, "device");

            // Divider 2
            var div2 = Rect(transport, "DividerSource");
            RightCenterBox(div2, divider2Right, 1.5f, 20f);
            Surface(div2, new Color(1f, 1f, 1f, .22f), false, null);

            // Compact Prev / Next fallback circular buttons
            prevButton = RightCircularRawButton(transport, "上一张", PrevArrowTexture(), -1, () =>
            {
                Haptics.Click();
                home?.StepPhotoFromUi(-1);
            }, prevAt, out prevHover, out RawImage prevRaw, "prev");
            prevIcon = prevRaw;

            nextButton = RightCircularRawButton(transport, "下一张", NextArrowTexture(), -1, () =>
            {
                Haptics.Click();
                home?.StepPhotoFromUi(1);
            }, nextAt, out nextHover, out RawImage nextRaw, "next");
            nextIcon = nextRaw;

            // Divider 1
            var div1 = Rect(transport, "DividerEnv");
            RightCenterBox(div1, divider1Right, 1.5f, 20f);
            Surface(div1, new Color(1f, 1f, 1f, .22f), false, null);

            // Immersive backdrop dim toggle (same sync._Immersive and authored sprites as video)
            ResolveStockImmersiveSprites(barView, out immersiveOffSprite, out immersiveOnSprite);
            immersiveButton = RightCircularAutoButton(transport, "沉浸暗幕", immersiveOffSprite, ImmersiveTexture(), () =>
            {
                Haptics.Click();
                Relighted.SetImmersiveHaloMode(!Relighted.GetImmersiveHaloMode(), persist: true);
                Refresh();
            }, immersiveAt, out immersiveHover, out immersiveIcon, "immersive");
            immersiveSpriteImage = immersiveIcon as Image;

            // Brightness / Feather / Immersive Relight button (reuses BrightnessController)
            Sprite stockBrightnessSprite = barView && barView.brightnessController && barView.brightnessController.brightnessIcon
                ? barView.brightnessController.brightnessIcon.sprite
                : null;
            brightnessButton = RightCircularAutoButton(transport, "亮度与羽化", stockBrightnessSprite, BrightnessTexture(), () =>
            {
                Haptics.Click();
                barView?.brightnessController?.ToggleBrightnessMode();
            }, brightnessAt, out brightnessHover, out brightnessIcon, "brightness");

            // Hover tooltip capsule (mirrors PlaybackToolbar)
            hoverTipRoot = Rect(transport, "PhotoHoverTip");
            hoverTipRoot.anchorMin = hoverTipRoot.anchorMax = new Vector2(1f, .5f);
            hoverTipRoot.pivot = new Vector2(1f, .5f);
            hoverTipRoot.anchoredPosition = new Vector2(-hoverTipRight, 0f);
            hoverTipRoot.sizeDelta = new Vector2(126f, 26f);
            RoundedSurface(hoverTipRoot, new Color(.08f, .09f, .12f, .94f), 13f, false);
            hoverTipText = Text(hoverTipRoot, "Text", "", 13.5f, Color.white, true);
            hoverTipText.textWrappingMode = TextWrappingModes.NoWrap;
            hoverTipText.overflowMode = SafeEllipsis(hoverTipText.font);
            hoverTipText.rectTransform.anchorMin = Vector2.zero;
            hoverTipText.rectTransform.anchorMax = Vector2.one;
            hoverTipText.rectTransform.offsetMin = new Vector2(8f, 0f);
            hoverTipText.rectTransform.offsetMax = new Vector2(-8f, 0f);
            hoverTipRoot.gameObject.SetActive(false);

            // Bottom transient feedback line hosted on Shell so feather/brightness feedback stays visible
            // even while BrightnessController temporarily hides PhotoControls.
            RectTransform feedbackParent = (owner && owner.Presentation && owner.Presentation.Shell) ? owner.Presentation.Shell : root;
            feedbackText = PanelText(feedbackParent, "PhotoFeedback", "", style.playerCaptionSize, style.ink, true);
            var fbRect = feedbackText.rectTransform;
            fbRect.anchorMin = fbRect.anchorMax = fbRect.pivot = new Vector2(.5f, 1f);
            fbRect.anchoredPosition = new Vector2(0f, -BarHeight + 4f);
            fbRect.sizeDelta = new Vector2(BrightnessController.StandardTopBarWidth - 54f, style.playerStatusHeight);
            feedbackText.gameObject.SetActive(false);
        }

        internal void BindPhoto(string title, bool titleChanged)
        {
            if (!transport) return;
            if (titleText)
            {
                string safe = title ?? "";
                if (titleText.text != safe) titleText.text = safe;
                if (titleChanged)
                {
                    titleMarquee?.ResetImmediate();
                    titleText.rectTransform.anchoredPosition = Vector2.zero;
                }
            }
            if (titleChanged)
            {
                hoveredTool = "";
                ApplyPhotoTitleAndTooltipLayout(false, "", force: true);
            }
        }

        internal void UpdateState(
            string meta,
            PhotoDepthVisualState depthState,
            bool useDevice,
            bool canPrev,
            bool canNext)
        {
            if (!transport) return;
            lastDepthState = depthState;
            lastUseDevice = useDevice;
            if (metaText && metaText.text != (meta ?? ""))
                metaText.text = meta ?? "";

            if (!visualsInitialized || lastPcSelected != !useDevice)
            {
                lastPcSelected = !useDevice;
                ApplySegmentVisual(pcHover, pcSurface, !useDevice);
                ApplySegmentVisual(deviceHover, deviceSurface, useDevice);
            }

            if (!visualsInitialized || lastCanPrev != canPrev)
            {
                lastCanPrev = canPrev;
                Tint(prevIcon, canPrev ? Color.white : new Color(1f, 1f, 1f, .34f));
            }
            if (!visualsInitialized || lastCanNext != canNext)
            {
                lastCanNext = canNext;
                Tint(nextIcon, canNext ? Color.white : new Color(1f, 1f, 1f, .34f));
            }

            UpdateDepthVisuals(depthState);
            visualsInitialized = true;
            Refresh();
        }

        internal void ShowFeedback(string message, float seconds = 2.0f)
        {
            if (string.IsNullOrEmpty(message))
            {
                feedback = "";
                feedbackUntil = 0f;
                EndFeedbackPeek();
            }
            else
            {
                feedback = message;
                feedbackUntil = Time.unscaledTime + Mathf.Max(.4f, seconds);
                var ui = UIController.GetInstance();
                if (ui && ui.isImmersiveUIMode)
                {
                    feedbackPeeking = true;
                    ui.PeekTopbar(true);
                }
            }
            Refresh();
        }

        internal void ClearFeedback()
        {
            feedback = "";
            feedbackUntil = 0f;
            EndFeedbackPeek();
            if (feedbackText)
            {
                feedbackText.text = "";
                feedbackText.gameObject.SetActive(false);
            }
            lastHasFeedback = false;
            home?.Presentation?.ShowPhotoStatus(false);
        }

        void EndFeedbackPeek()
        {
            if (!feedbackPeeking) return;
            feedbackPeeking = false;
            var ui = UIController.GetInstance();
            if (ui && ui.isImmersiveUIMode && !(topBar && topBar.IsBarHovered))
                ui.PeekTopbar(false);
        }

        internal void Refresh()
        {
            if (!transport) return;
            var sync = Relighted.GetSyncShaderVariable();
            bool imm = sync && sync._Immersive > 0.5f;
            if (!visualsInitialized || lastImmersive != imm)
            {
                lastImmersive = imm;
                if (immersiveHover) immersiveHover.SetSelected(imm);
                if (immersiveSpriteImage && (immersiveOffSprite || immersiveOnSprite))
                    immersiveSpriteImage.sprite = imm && immersiveOnSprite ? immersiveOnSprite : (immersiveOffSprite ? immersiveOffSprite : immersiveOnSprite);
                Tint(immersiveIcon, imm ? new Color(.64f, .92f, 1f, 1f) : Color.white);
            }

            bool brightOn = topBar && topBar.brightnessController && topBar.brightnessController.brightnessMode;
            if (brightnessHover) brightnessHover.SetSelected(brightOn);
            SyncBrightnessIconAlpha();

            if (hoverTipRoot)
            {
                string tip = hoveredTool.Length > 0 && Time.unscaledTime - hoverEnteredAt >= style.tooltipSeconds
                    ? HoverTooltip() : "";
                bool showTip = tip.Length > 0;
                ApplyPhotoTitleAndTooltipLayout(showTip, tip);
            }

            string activeFeedback = Time.unscaledTime < feedbackUntil && feedback.Length > 0 ? feedback : "";
            bool hasFb = activeFeedback.Length > 0;
            if (!hasFb && feedbackPeeking) EndFeedbackPeek();
            if (feedbackText)
            {
                if (feedbackText.gameObject.activeSelf != hasFb) feedbackText.gameObject.SetActive(hasFb);
                if (hasFb)
                {
                    if (feedbackText.text != activeFeedback) feedbackText.text = activeFeedback;
                    var fbRect = feedbackText.rectTransform;
                    float baseH = brightOn
                        ? (home && home.Presentation && home.Presentation.BrightnessBarHeight > 0f ? home.Presentation.BrightnessBarHeight : BarHeight)
                        : BarHeight;
                    float fbY = -(baseH - 4f);
                    if (Mathf.Abs(fbRect.anchoredPosition.y - fbY) > 0.5f)
                        fbRect.anchoredPosition = new Vector2(0f, fbY);
                    float fbW = (brightOn ? BrightnessController.BrightnessModeTopBarWidth : BrightnessController.StandardTopBarWidth) - 44f;
                    if (Mathf.Abs(fbRect.sizeDelta.x - fbW) > 0.5f)
                        fbRect.sizeDelta = new Vector2(fbW, style.playerStatusHeight);
                }
            }
            if (lastHasFeedback != hasFb)
            {
                lastHasFeedback = hasFb;
                home?.Presentation?.ShowPhotoStatus(hasFb);
            }
        }

        void ApplyPhotoTitleAndTooltipLayout(bool showTip, string tip, bool force = false)
        {
            if (!force && showTip == lastTipVisible && (!showTip || string.Equals(tip, lastTipText, StringComparison.Ordinal)))
                return;
            bool becameVisible = showTip && !lastTipVisible;
            lastTipVisible = showTip;
            lastTipText = showTip ? (tip ?? "") : "";
            float preferredW = 0f;
            if (showTip && hoverTipText)
            {
                if (hoverTipText.text != lastTipText) hoverTipText.text = lastTipText;
                preferredW = hoverTipText.GetPreferredValues(lastTipText).x;
            }
            TopBarPanelView.ComputeTitleAndTooltipLayout(
                BrightnessController.StandardTopBarWidth, photoTitleLeft, photoBaseTitleRight, photoTipRight,
                showTip, preferredW,
                out float tipWidth, out float effectiveTitleRight, out bool showTitleText);
            bool renderTip = showTip && tipWidth > 0f;
            if (hoverTipRoot)
            {
                if (hoverTipRoot.gameObject.activeSelf != renderTip) hoverTipRoot.gameObject.SetActive(renderTip);
                if (renderTip)
                {
                    hoverTipRoot.anchoredPosition = new Vector2(-photoTipRight, 0f);
                    hoverTipRoot.sizeDelta = new Vector2(tipWidth, 26f);
                }
            }
            if (titleMaskRect) InfoLine(titleMaskRect, photoTitleLeft, 10f, effectiveTitleRight, 34f);
            if (metaLineRect) InfoLine(metaLineRect, photoTitleLeft, 44f, effectiveTitleRight, 22f);
            if (titleText && titleText.enabled != showTitleText) titleText.enabled = showTitleText;
            if (metaText && metaText.enabled != showTitleText) metaText.enabled = showTitleText;
            if ((becameVisible && renderTip) || !showTitleText) titleMarquee?.ResetImmediate();
        }

        void SyncBrightnessIconAlpha()
        {
            if (!brightnessIcon) return;
            float rawAlpha;
            if (topBar && topBar.brightnessController && topBar.brightnessController.brightnessIcon)
            {
                rawAlpha = topBar.brightnessController.brightnessIcon.color.a;
            }
            else
            {
                float level = Mathf.Clamp01(Relighted.GetExternalIntensity());
                if (Relighted.GetImmersiveRelightMode()) level = Mathf.Lerp(0.45f, 1f, level);
                rawAlpha = level;
            }
            float targetAlpha = Mathf.Clamp(Mathf.Lerp(0.35f, 1f, Mathf.Clamp01(rawAlpha)), 0.35f, 1f);
            if (Mathf.Abs(targetAlpha - lastBrightnessAlpha) <= 0.005f) return;
            lastBrightnessAlpha = targetAlpha;
            var c = brightnessIcon.color;
            c.a = targetAlpha;
            brightnessIcon.color = c;
        }

        void UpdateDepthVisuals(PhotoDepthVisualState state)
        {
            int key = (int)state.Kind;
            if (depthHover) depthHover.SetSelected(state.Kind == PhotoDepthVisualKind.Active);
            if (depthRing && depthRingMat && lastDepthVisualKey != key)
            {
                switch (state.Kind)
                {
                    case PhotoDepthVisualKind.Queued:
                        depthRing.enabled = true;
                        depthRingMat.SetFloat("_Activity", 1f);
                        depthRingMat.SetFloat("_Complete", 0f);
                        depthRingMat.SetFloat("_Progress", 0.16f);
                        depthRingMat.SetFloat("_Speed", 0.42f);
                        depthRingMat.SetFloat("_GlowLevel", 1.25f);
                        depthRingMat.SetFloat("_FillStrength", 0.22f);
                        depthRingMat.SetColor("_ColorBusy", style.queuedFrame);
                        depthRing.SetMaterialDirty();
                        break;
                    case PhotoDepthVisualKind.Generating:
                        depthRing.enabled = true;
                        depthRingMat.SetFloat("_Activity", 1f);
                        depthRingMat.SetFloat("_Complete", 0f);
                        depthRingMat.SetFloat("_Progress", 0.68f);
                        depthRingMat.SetFloat("_Speed", 1.35f);
                        depthRingMat.SetFloat("_GlowLevel", 1.40f);
                        depthRingMat.SetFloat("_FillStrength", 0.24f);
                        depthRingMat.SetColor("_ColorBusy", style.preparingFrame);
                        depthRing.SetMaterialDirty();
                        break;
                    case PhotoDepthVisualKind.Active:
                        depthRing.enabled = true;
                        depthRingMat.SetFloat("_Activity", 0f);
                        depthRingMat.SetFloat("_Complete", 1f);
                        depthRingMat.SetFloat("_GlowLevel", 0.85f);
                        depthRingMat.SetFloat("_FillStrength", 0.14f);
                        depthRingMat.SetColor("_ColorDone", style.readyFrame);
                        depthRing.SetMaterialDirty();
                        break;
                    case PhotoDepthVisualKind.Retry:
                        depthRing.enabled = true;
                        depthRingMat.SetFloat("_Activity", 0f);
                        depthRingMat.SetFloat("_Complete", 1f);
                        depthRingMat.SetFloat("_GlowLevel", 0.90f);
                        depthRingMat.SetFloat("_FillStrength", 0.18f);
                        depthRingMat.SetColor("_ColorDone", new Color(.98f, .44f, .38f, 1f));
                        depthRing.SetMaterialDirty();
                        break;
                    default:
                        depthRing.enabled = false;
                        break;
                }
            }

            if (depthIcon && lastDepthVisualKey != key)
            {
                Color tint = state.Kind switch
                {
                    PhotoDepthVisualKind.Active => new Color(.72f, 1f, .90f, 1f),
                    PhotoDepthVisualKind.Generating => new Color(.58f, .96f, 1f, 1f),
                    PhotoDepthVisualKind.Queued => new Color(1f, .88f, .58f, 1f),
                    PhotoDepthVisualKind.Retry => new Color(1f, .64f, .58f, 1f),
                    _ => Color.white
                };
                Tint(depthIcon, tint);
            }
            lastDepthVisualKey = key;
        }

        string HoverTooltip()
        {
            return hoveredTool switch
            {
                "back" => "返回相册",
                "prev" => lastCanPrev ? "上一张" : "已是第一张",
                "next" => lastCanNext ? "下一张" : "已是最后一张",
                "depth" => lastDepthState.Tooltip ?? "切换 3D",
                "pc" => lastUseDevice ? "切换电脑 3D" : "当前：电脑 3D",
                "device" => lastUseDevice ? "当前：端侧 3D" : "切换端侧 3D",
                "immersive" => lastImmersive ? "关闭沉浸暗幕" : "开启沉浸暗幕",
                "brightness" => "亮度与羽化",
                _ => ""
            };
        }

        static void ApplySegmentVisual(ButtonHoverColorEffect hover, Image surface, bool selected)
        {
            Color baseTint = selected ? new Color(1f, 1f, 1f, .28f) : new Color(1f, 1f, 1f, 0f);
            if (hover)
            {
                hover.normalColor = baseTint;
                hover.hoverColor = selected ? new Color(1f, 1f, 1f, .36f) : new Color(1f, 1f, 1f, .16f);
                hover.selectedColor = new Color(1f, 1f, 1f, .32f);
                hover.SetSelected(selected);
                hover.RefreshVisual();
            }
            else if (surface)
            {
                surface.color = baseTint;
            }
        }

        Button SegmentButton(RectTransform parent, string label, float x, float width, Action action,
            out Image surface, out ButtonHoverColorEffect hover, string hoverTag)
        {
            var rect = Rect(parent, label);
            rect.anchorMin = rect.anchorMax = new Vector2(0f, .5f);
            rect.pivot = new Vector2(0f, .5f);
            rect.anchoredPosition = new Vector2(x, 0f);
            rect.sizeDelta = new Vector2(width, 30f);

            surface = Surface(rect, Color.clear, true, style.Pill);
            var button = AttachButton(rect, surface);
            hover = rect.gameObject.AddComponent<ButtonHoverColorEffect>();
            hover.fadeDuration = .10f;
            hover.supportSelection = true;

            var text = PanelText(rect, "Label", label, 13.5f, style.ink, true);
            text.fontStyle = FontStyles.Bold;
            Stretch(text.rectTransform);

            if (action != null) button.onClick.AddListener(() => action());
            AttachHoverTag(rect, hoverTag);
            return button;
        }

        Button LeftCircularButton(RectTransform row, string name, Sprite stockSprite, Texture2D fallbackTex, Action action,
            float centerFromLeft, string hoverTag)
        {
            var rect = Rect(row, name);
            rect.anchorMin = rect.anchorMax = new Vector2(0f, .5f);
            rect.pivot = new Vector2(.5f, .5f);
            rect.anchoredPosition = new Vector2(centerFromLeft, 0f);
            rect.sizeDelta = new Vector2(42f, 42f);

            var bg = Surface(rect, Color.clear, true, style.circleSprite);
            var button = AttachButton(rect, bg);
            var hover = rect.gameObject.AddComponent<ButtonHoverColorEffect>();
            hover.normalColor = new Color(1f, 1f, 1f, 0f);
            hover.hoverColor = new Color(1f, 1f, 1f, .24f);
            hover.selectedColor = new Color(1f, 1f, 1f, .26f);
            hover.fadeDuration = .10f;
            hover.supportSelection = false;
            hover.RefreshVisual();

            CreateIconChild(rect, stockSprite, fallbackTex, -1);
            if (action != null) button.onClick.AddListener(() => action());
            AttachHoverTag(rect, hoverTag);
            return button;
        }

        Button RightCircularRawButton(RectTransform row, string name, Texture2D tex, int atlasSlot, Action action,
            float centerFromRight, out ButtonHoverColorEffect hover, out RawImage iconGraphic, string hoverTag)
        {
            var rect = CreateRightCircularShell(row, name, centerFromRight, out var button, out hover);
            iconGraphic = CreateRawIconChild(rect, tex, atlasSlot);
            if (action != null) button.onClick.AddListener(() => action());
            AttachHoverTag(rect, hoverTag);
            return button;
        }

        Button RightCircularAutoButton(RectTransform row, string name, Sprite stockSprite, Texture2D fallbackTex, Action action,
            float centerFromRight, out ButtonHoverColorEffect hover, out Graphic iconGraphic, string hoverTag)
        {
            var rect = CreateRightCircularShell(row, name, centerFromRight, out var button, out hover);
            iconGraphic = CreateIconChild(rect, stockSprite, fallbackTex, -1);
            if (action != null) button.onClick.AddListener(() => action());
            AttachHoverTag(rect, hoverTag);
            return button;
        }

        RectTransform CreateRightCircularShell(RectTransform row, string name, float centerFromRight,
            out Button button, out ButtonHoverColorEffect hover)
        {
            var rect = Rect(row, name);
            rect.anchorMin = rect.anchorMax = new Vector2(1f, .5f);
            rect.pivot = new Vector2(.5f, .5f);
            rect.anchoredPosition = new Vector2(-centerFromRight, 0f);
            rect.sizeDelta = new Vector2(42f, 42f);

            var bg = Surface(rect, Color.clear, true, style.circleSprite);
            button = AttachButton(rect, bg);
            hover = rect.gameObject.AddComponent<ButtonHoverColorEffect>();
            hover.normalColor = new Color(1f, 1f, 1f, 0f);
            hover.hoverColor = new Color(1f, 1f, 1f, .24f);
            hover.selectedColor = new Color(1f, 1f, 1f, .26f);
            hover.fadeDuration = .10f;
            hover.supportSelection = true;
            hover.SetSelected(false);
            hover.RefreshVisual();
            return rect;
        }

        static Graphic CreateIconChild(RectTransform parent, Sprite stockSprite, Texture2D fallbackTex, int atlasSlot)
        {
            if (stockSprite)
            {
                var iconRect = Rect(parent, "Icon");
                iconRect.anchorMin = iconRect.anchorMax = iconRect.pivot = new Vector2(.5f, .5f);
                iconRect.anchoredPosition = Vector2.zero;
                iconRect.sizeDelta = new Vector2(22f, 22f);
                var img = iconRect.gameObject.AddComponent<Image>();
                img.sprite = stockSprite;
                img.preserveAspect = true;
                img.color = Color.white;
                img.raycastTarget = false;
                return img;
            }
            return CreateRawIconChild(parent, fallbackTex, atlasSlot);
        }

        static RawImage CreateRawIconChild(RectTransform parent, Texture2D tex, int atlasSlot)
        {
            var iconRect = Rect(parent, "Icon");
            iconRect.anchorMin = iconRect.anchorMax = iconRect.pivot = new Vector2(.5f, .5f);
            iconRect.anchoredPosition = Vector2.zero;
            iconRect.sizeDelta = new Vector2(23f, 23f);
            var raw = iconRect.gameObject.AddComponent<RawImage>();
            raw.texture = tex;
            raw.uvRect = atlasSlot >= 0 ? new UnityEngine.Rect(atlasSlot * .5f, 0f, .5f, 1f) : new UnityEngine.Rect(0f, 0f, 1f, 1f);
            raw.color = Color.white;
            raw.raycastTarget = false;
            return raw;
        }

        void AttachHoverTag(RectTransform rect, string hoverTag)
        {
            rect.gameObject.AddComponent<CatalogHover>().Change = over =>
            {
                if (over) { hoveredTool = hoverTag; hoverEnteredAt = Time.unscaledTime; }
                else if (hoveredTool == hoverTag) hoveredTool = "";
            };
        }

        static void InfoLine(RectTransform rect, float left, float top, float right, float height)
        {
            Box(rect, left, top, -(left + right), height);
            rect.anchorMax = Vector2.one;
        }

        static void RightCenterBox(RectTransform rect, float right, float width, float height)
        {
            rect.anchorMin = rect.anchorMax = new Vector2(1f, .5f);
            rect.pivot = new Vector2(.5f, .5f);
            rect.anchoredPosition = new Vector2(-right, 0f);
            rect.sizeDelta = new Vector2(width, height);
        }

        static void Tint(Graphic graphic, Color color)
        {
            if (graphic && graphic.color != color) graphic.color = color;
        }

        static Sprite ResolveStockBackSprite(Button btn)
        {
            if (!btn) return null;
            // Read the Image component on the BackButton object itself (Back.png), NOT btn.image
            // which resolves to targetGraphic (BackButtonBackground / CircleMask.png in ABPlayer.unity).
            var ownImage = btn.GetComponent<Image>();
            var sprite = ownImage ? ownImage.sprite : null;
            if (!sprite) return null;
            string n = sprite.name ?? "";
            if (n.IndexOf("Circle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Mask", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Background", StringComparison.OrdinalIgnoreCase) >= 0)
                return null;
            return sprite;
        }

        static void ResolveStockImmersiveSprites(TopBarPanelView barView, out Sprite offSprite, out Sprite onSprite)
        {
            offSprite = null;
            onSprite = null;
            if (!barView || !barView.TopBarPanel) return;
            var all = barView.TopBarPanel.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i].name != "ImmersiveToggle") continue;
                var toggle = all[i].GetComponentInChildren<Toggle>(true);
                if (!toggle) return;
                offSprite = (toggle.targetGraphic as Image)?.sprite;
                onSprite = (toggle.graphic as Image)?.sprite;
                return;
            }
        }

        static Texture2D BackArrowTexture() => backArrowTex ? backArrowTex : (backArrowTex = BuildArrowTexture("PhotoBackArrow", -1, true));
        static Texture2D PrevArrowTexture() => prevArrowTex ? prevArrowTex : (prevArrowTex = BuildArrowTexture("PhotoPrevArrow", -1, false));
        static Texture2D NextArrowTexture() => nextArrowTex ? nextArrowTex : (nextArrowTex = BuildArrowTexture("PhotoNextArrow", 1, false));

        static Texture2D BuildArrowTexture(string name, int dir, bool withShaft)
        {
            const int S = 64;
            var pixels = new Color32[S * S];
            Vector2 tip = dir < 0 ? new Vector2(withShaft ? 17f : 23f, 32f) : new Vector2(withShaft ? 47f : 41f, 32f);
            Vector2 top = dir < 0 ? new Vector2(withShaft ? 33f : 41f, 48f) : new Vector2(withShaft ? 31f : 23f, 48f);
            Vector2 bot = dir < 0 ? new Vector2(withShaft ? 33f : 41f, 16f) : new Vector2(withShaft ? 31f : 23f, 16f);
            Vector2 tail = dir < 0 ? new Vector2(49f, 32f) : new Vector2(15f, 32f);

            for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                Vector2 p = new(x + .5f, y + .5f);
                float d = Mathf.Min(DistSeg(p, tip, top), DistSeg(p, tip, bot));
                if (withShaft) d = Mathf.Min(d, DistSeg(p, tip, tail));
                float a = Mathf.Clamp01(2.9f - d);
                pixels[y * S + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255f));
            }
            return MakeIconTexture(name, S, pixels);
        }

        static Texture2D ImmersiveTexture()
        {
            if (immersiveTex) return immersiveTex;
            const int S = 64;
            var pixels = new Color32[S * S];
            Vector2 c = new(32f, 32f);
            Vector2 cut = new(40f, 37f);
            for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                Vector2 p = new(x + .5f, y + .5f);
                float outer = Mathf.Clamp01(19.5f - Vector2.Distance(p, c));
                float inner = Mathf.Clamp01(16.0f - Vector2.Distance(p, cut));
                float a = Mathf.Clamp01(outer - inner);
                pixels[y * S + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255f));
            }
            return immersiveTex = MakeIconTexture("PhotoImmersiveIcon", S, pixels);
        }

        static Texture2D BrightnessTexture()
        {
            if (brightnessTex) return brightnessTex;
            const int S = 64;
            var pixels = new Color32[S * S];
            Vector2 c = new(32f, 32f);
            for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                Vector2 p = new(x + .5f, y + .5f);
                float ring = Mathf.Abs(Vector2.Distance(p, c) - 10.5f);
                float d = ring;
                for (int r = 0; r < 8; r++)
                {
                    float ang = r * Mathf.PI * .25f;
                    Vector2 dir = new(Mathf.Cos(ang), Mathf.Sin(ang));
                    d = Mathf.Min(d, DistSeg(p, c + dir * 16.5f, c + dir * 23.5f));
                }
                float a = Mathf.Clamp01(2.3f - d);
                pixels[y * S + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255f));
            }
            return brightnessTex = MakeIconTexture("PhotoBrightnessIcon", S, pixels);
        }

        static Texture2D MakeIconTexture(string name, int size, Color32[] pixels)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                name = name,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };
            tex.SetPixels32(pixels);
            tex.Apply(false, true);
            return tex;
        }

        static float DistSeg(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / Mathf.Max(1e-5f, ab.sqrMagnitude));
            return Vector2.Distance(p, a + ab * t);
        }

        public void Dispose()
        {
            if (depthRingMat) UnityEngine.Object.Destroy(depthRingMat);
            if (transport) UnityEngine.Object.Destroy(transport.gameObject);
            if (feedbackText) UnityEngine.Object.Destroy(feedbackText.gameObject);
        }
    }
}
