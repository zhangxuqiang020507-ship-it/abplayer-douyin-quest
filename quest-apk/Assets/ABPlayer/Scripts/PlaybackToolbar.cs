using System;
using ABPlayer.Models;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    internal sealed class PlaybackToolbar : IDisposable
    {
        readonly TopBarPanelView view;
        readonly CatalogHomeView home;
        readonly CatalogAppearance style;
        readonly VideoPlayerManager manager;
        readonly MyVulkanSurfacePlugin player;
        readonly MediaCatalogRepository repository;
        readonly RectTransform transport;
        readonly PlaybackTonePopup tonePopup;
        readonly PlaybackFormatPopup formatPopup;
        readonly SubtitleController subtitleController;
        readonly PlaybackSubtitlePopup subtitlePopup;
        readonly DanmakuController danmakuController;
        readonly PlaybackDanmakuPopup danmakuPopup;
        readonly PlaybackPartsPopup partsPopup;
        readonly Button depthButton, upgradePcButton, formatButton, toneButton, subtitleButton, danmakuButton, favorite, partButton;
        readonly Button creatorAvatarButton, creatorNameButton;
        readonly Image creatorNameHitSurface;
        readonly ButtonHoverColorEffect depthHover, upgradePcHover, formatHover, toneHover, subtitleHover, danmakuHover, partHover;
        readonly RawImage depthIcon, toneIcon, subtitleIcon, formatChevron;
        readonly Image depthRing, upgradePcSurface, toneActiveDot, subtitleActiveDot, danmakuActiveDot, modeSurface, favoriteIcon, seekLock;
        readonly Material depthRingMat;
        readonly Toggle immersive;
        readonly TMP_Text mode, status, hoverTipText, upgradePcLabel, partLabel, danmakuIconLabel;
        readonly RectTransform hoverTipRoot, titleMaskRect, authorLineRect;
        readonly RectTransform depthRect, upgradePcRect, formatRect, partRect, subtitleRect, danmakuRect, toneRect, dividerRect;
        readonly RectTransform playRect, immersionRect, brightnessRect, favoriteRect;
        readonly float baseFavoriteAt, iconSize = 42f, iconStep = 46f, formatWidth = 110f, upgradePcWidth = 92f, partWidth = 82f, dividerGap = 14f, titleStart = 122f;
        readonly MarqueeTextEffect titleMarquee;
        Feed feed;
        string feedback = "";
        string hoveredTool = "";
        string lastModeText = "";
        float feedbackUntil, hoverEnteredAt;
        bool lastStereo, lastPano, lastCanChange = true, visualsInitialized;
        int lastPartIndex = -2, lastPartCount = -1;
        Feed lastBoundFeed;
        long lastBoundCid = -1;
        int lastBoundFileId = -1;
        int lastBoundCommittedPartIdx = -2;
        int lastBoundGen = -1;
        string lastBoundContentKey = "";
        int lastDepthVisualKey = -1;
        int lastUpgradeVisualKey = -1;
        string lastUpgradeText = "";
        float lastDepthProgress = -1f;
        bool lastFormatOpen;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        internal static int ConversionRingWrites { get; private set; }
#endif
        bool lastLayoutShowFavorite = true, lastLayoutShowDepth = true, lastLayoutShowUpgradePc, lastLayoutShowPart;
        bool layoutInitialized;
        float currentBaseTitleRight, currentTipRight;
        bool lastTipVisible;
        string lastTipText = "";
        IPlaybackSourceResolver subscribedResolver;

        public bool AdjustingTone => tonePopup && tonePopup.IsOpen;
        public bool AdjustingFormat => formatPopup && formatPopup.IsOpen;
        public bool AdjustingSubtitle => subtitlePopup && subtitlePopup.IsOpen;
        public bool AdjustingDanmaku => danmakuPopup && danmakuPopup.IsOpen;
        public bool AdjustingParts => partsPopup && partsPopup.IsOpen;
        public bool IsTonePopupHoveredOrOpen => tonePopup && (tonePopup.IsOpen || tonePopup.IsHovered);
        public bool IsPopupHoveredOrOpen => IsTonePopupHoveredOrOpen ||
            (formatPopup && (formatPopup.IsOpen || formatPopup.IsHovered)) ||
            (subtitlePopup && (subtitlePopup.IsOpen || subtitlePopup.IsHovered)) ||
            (danmakuPopup && (danmakuPopup.IsOpen || danmakuPopup.IsHovered)) ||
            (partsPopup && (partsPopup.IsOpen || partsPopup.IsHovered));
        public PlaybackTonePopup TonePopup => tonePopup;
        public PlaybackFormatPopup FormatPopup => formatPopup;
        public PlaybackSubtitlePopup SubtitlePopup => subtitlePopup;
        public SubtitleController SubtitleController => subtitleController;
        public PlaybackDanmakuPopup DanmakuPopup => danmakuPopup;
        public DanmakuController DanmakuController => danmakuController;
        public PlaybackPartsPopup PartsPopup => partsPopup;

        internal PlaybackToolbar(TopBarPanelView owner, CatalogHomeView catalog)
        {
            view = owner;
            home = catalog;
            player = MyVulkanSurfacePlugin.Instance;
            manager = PlayerApp.GetVideoPlayerManager();
            var net = home ? home.Network : PlayerApp.GetNetworkManager();
            repository = home ? home.Repository : net?.Catalog;
            style = (home ? home.Style : null) ?? CatalogAppearance.Active;
            Transform rootTransform = home && home.Presentation && home.Presentation.PlayControls
                ? home.Presentation.PlayControls
                : (view.TopBarPanel ? view.TopBarPanel.transform.Find("Canvas/Background") : null);
            var root = rootTransform as RectTransform;
            if (!root || !style) return;
            transport = Header(root, "Transport");

            var back = (RectTransform)view.TopBarBackButton.transform;
            back.anchorMin = back.anchorMax = new Vector2(0, 1);
            back.anchoredPosition = new Vector2(40, -29);

            // Unified ABPlayer geometry: all right controls share the same 42px control rhythm
            // inside the 90px pill curve and cleanly above the timeline clocks.
            float favoriteAt = 46f;
#if ABPLAYER_FIELD_DEBUG
            favoriteAt += FieldDebug.FieldDebugTopBarWidget.PlaybackRightReserve;
#endif
            baseFavoriteAt = favoriteAt;
            float brightnessAt = favoriteAt + iconStep;
            float immersionAt = brightnessAt + iconStep;
            float playAt = immersionAt + iconStep;
            float dividerRight = playAt + iconSize * .5f + dividerGap * .5f;
            float toneCenter = dividerRight + dividerGap * .5f + iconSize * .5f;
            float subtitleCenter = toneCenter + iconStep;
            float danmakuCenter = subtitleCenter + iconStep;
            float formatRight = danmakuCenter + iconSize * .5f + 10f;
            float depthCenter = formatRight + formatWidth + 10f + iconSize * .5f;
            float partRight = depthCenter + iconSize * .5f + 10f;
            float initialTitleRight = depthCenter + iconSize * .5f + 16f;
            float initialHoverTipRight = depthCenter + iconSize * .5f + 10f;

            // Keep ABPlayer's circular avatar, original title mask, typefaces and transport icons.
            var avatar = view.TopBarCreatorAvatar.rectTransform;
            avatar.SetParent(transport, false);
            avatar.localScale = Vector3.one;
            Box(avatar, 74, 10, 38, 38);
            view.TopBarCreatorAvatar.raycastTarget = false;
            creatorAvatarButton = AttachButton(avatar, view.TopBarCreatorAvatar);
            creatorAvatarButton.onClick.AddListener(OnCreatorClicked);
            avatar.gameObject.AddComponent<CatalogHover>().Change = OnCreatorHoverChanged;
            var titleMask = (RectTransform)view.TopBarTittle.transform.parent;
            titleMaskRect = titleMask;
            titleMask.SetParent(transport, false);
            titleMask.gameObject.layer = transport.gameObject.layer;
            view.TopBarTittle.gameObject.layer = transport.gameObject.layer;
            // CJK fallback glyphs at 20px need ~30px line height; 26px caused TMP Truncate to drop the entire line.
            InfoLine(titleMask, titleStart, 2, initialTitleRight, 34);
            // TopBar already owns the single RayInteractable + PointableCanvas for playback controls;
            // disable TitleMask's legacy centered BoxCollider/RayInteractable so it never overlaps TopBarBackButton.
            if (titleMask.TryGetComponent<Oculus.Interaction.RayInteractable>(out var titleRay)) titleRay.enabled = false;
            if (titleMask.TryGetComponent<Oculus.Interaction.PointableCanvas>(out var titlePointable)) titlePointable.enabled = false;
            if (titleMask.TryGetComponent<Collider>(out var titleCol)) titleCol.enabled = false;
            PlayerApp.GetUIController()?.RefreshTopbarSurfaces();
            // Add transparent raycast hit plate + MarqueeTextEffect so long titles scroll cleanly on pointer hover.
            if (!titleMask.TryGetComponent<Graphic>(out _)) Surface(titleMask, Color.clear, true, null);
            titleMarquee = titleMask.TryGetComponent<MarqueeTextEffect>(out var existingMarquee)
                ? existingMarquee : titleMask.gameObject.AddComponent<MarqueeTextEffect>();
            titleMarquee.targetText = view.TopBarTittle;
            titleMarquee.scrollSpeed = 64f;
            titleMarquee.edgeFadeWidth = 28f;
            SetText(view.TopBarTittle, style.playerTitleSize);
            Stretch(view.TopBarTittle.rectTransform);
            var authorLine = Rect(transport, "Author line");
            authorLineRect = authorLine;
            InfoLine(authorLine, titleStart, 35, initialTitleRight, 22);
            creatorNameHitSurface = Surface(authorLine, Color.clear, false, null);
            creatorNameButton = AttachButton(authorLine, creatorNameHitSurface);
            creatorNameButton.onClick.AddListener(OnCreatorClicked);
            authorLine.gameObject.AddComponent<CatalogHover>().Change = OnCreatorHoverChanged;
            view.TopBarCreatorName = (TextMeshProUGUI)PanelText(authorLine, "CreatorName", "", style.playerCaptionSize, style.muted);
            Stretch(view.TopBarCreatorName.rectTransform);
            var creatorBg = root.Find("CreatorProfileBackground");
            if (creatorBg) creatorBg.gameObject.SetActive(false);

            var iconAtlas = Resources.Load<Texture2D>("PlaybackIcons");

            // Circular monoline 3D icon button with V2 optical prism ring (converting comet / ready emerald pulse / active 3D halo).
            depthButton = CircularIconButton(transport, "转 3D", iconAtlas, 0, OnDepthButtonClicked, depthCenter,
                out depthHover, out depthIcon, "depth");
            depthRect = (RectTransform)depthButton.transform;
            if (style.frameShader)
            {
                const float ringSize = 54f, pad = 6f;
                depthRingMat = new Material(style.frameShader) { name = "Playback 3D circular V2 prism" };
                depthRingMat.SetVector("_PanelSize", new Vector4(ringSize, ringSize, 0f, 0f));
                depthRingMat.SetFloat("_GlowPadding", pad);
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

            // Unified clickable Format & Quality dropdown pill button (2D / 3D / VR180 / VR360 + 清晰度).
            formatRect = Rect(transport, "格式");
            formatRect.anchorMin = formatRect.anchorMax = new Vector2(1f, .5f);
            formatRect.pivot = new Vector2(1f, .5f);
            formatRect.anchoredPosition = new Vector2(-formatRight, 0f);
            formatRect.sizeDelta = new Vector2(formatWidth, 34f);
            modeSurface = Surface(formatRect, new Color(1f, 1f, 1f, .18f), true, style.Pill);
            formatButton = AttachButton(formatRect, modeSurface);
            formatHover = formatRect.gameObject.AddComponent<ButtonHoverColorEffect>();
            formatHover.normalColor = new Color(1f, 1f, 1f, .18f);
            formatHover.hoverColor = new Color(1f, 1f, 1f, .30f);
            formatHover.selectedColor = new Color(1f, 1f, 1f, .34f);
            formatHover.fadeDuration = .10f;
            formatHover.supportSelection = true;
            formatHover.SetSelected(false);
            formatHover.RefreshVisual();
            formatButton.onClick.AddListener(ToggleFormatMenu);
            formatRect.gameObject.AddComponent<CatalogHover>().Change = over =>
            {
                if (over) { hoveredTool = "format"; hoverEnteredAt = Time.unscaledTime; }
                else if (hoveredTool == "format") hoveredTool = "";
            };

            mode = PanelText(formatRect, "Mode", "2D", 14f, style.ink, true);
            mode.fontStyle = FontStyles.Bold;
            mode.rectTransform.anchorMin = Vector2.zero;
            mode.rectTransform.anchorMax = Vector2.one;
            mode.rectTransform.offsetMin = new Vector2(8f, 0f);
            mode.rectTransform.offsetMax = new Vector2(-20f, 0f);

            var chevronRect = Rect(formatRect, "Chevron");
            chevronRect.anchorMin = new Vector2(1f, .5f);
            chevronRect.anchorMax = new Vector2(1f, .5f);
            chevronRect.pivot = new Vector2(.5f, .5f);
            chevronRect.anchoredPosition = new Vector2(-13f, 0f);
            chevronRect.sizeDelta = new Vector2(12f, 12f);
            formatChevron = chevronRect.gameObject.AddComponent<RawImage>();
            formatChevron.texture = ChevronTexture();
            formatChevron.color = style.ink;
            formatChevron.raycastTarget = false;

            // Manual PC 3D upgrade pill shown only when 3D is open and PC 3D is online.
            upgradePcRect = Rect(transport, "升级 PC 3D");
            upgradePcRect.anchorMin = upgradePcRect.anchorMax = new Vector2(1f, .5f);
            upgradePcRect.pivot = new Vector2(1f, .5f);
            upgradePcRect.anchoredPosition = new Vector2(-(depthCenter + iconSize * .5f + 8f), 0f);
            upgradePcRect.sizeDelta = new Vector2(upgradePcWidth, 34f);
            upgradePcSurface = Surface(upgradePcRect, new Color(.20f, .56f, .96f, .42f), true, style.Pill);
            upgradePcButton = AttachButton(upgradePcRect, upgradePcSurface);
            upgradePcHover = upgradePcRect.gameObject.AddComponent<ButtonHoverColorEffect>();
            upgradePcHover.normalColor = new Color(.20f, .56f, .96f, .42f);
            upgradePcHover.hoverColor = new Color(.28f, .64f, 1f, .58f);
            upgradePcHover.selectedColor = new Color(.14f, .86f, .64f, .56f);
            upgradePcHover.fadeDuration = .10f;
            upgradePcHover.supportSelection = false;
            upgradePcHover.RefreshVisual();
            upgradePcButton.onClick.AddListener(OnUpgradePcClicked);
            upgradePcRect.gameObject.AddComponent<CatalogHover>().Change = over =>
            {
                if (over) { hoveredTool = "upgradePc"; hoverEnteredAt = Time.unscaledTime; }
                else if (hoveredTool == "upgradePc") hoveredTool = "";
            };
            upgradePcLabel = PanelText(upgradePcRect, "UpgradeLabel", "升级 PC 3D", 13f, Color.white, true);
            upgradePcLabel.fontStyle = FontStyles.Bold;
            Stretch(upgradePcLabel.rectTransform);
            upgradePcRect.gameObject.SetActive(false);

            // Compact segment switcher pill shown only for multi-part videos (e.g. "分段 1/2").
            partRect = Rect(transport, "分段");
            partRect.anchorMin = partRect.anchorMax = new Vector2(1f, .5f);
            partRect.pivot = new Vector2(1f, .5f);
            partRect.anchoredPosition = new Vector2(-partRight, 0f);
            partRect.sizeDelta = new Vector2(partWidth, 34f);
            var partBg = Surface(partRect, new Color(1f, 1f, 1f, .18f), true, style.Pill);
            partButton = AttachButton(partRect, partBg);
            partHover = partRect.gameObject.AddComponent<ButtonHoverColorEffect>();
            partHover.normalColor = new Color(1f, 1f, 1f, .18f);
            partHover.hoverColor = new Color(1f, 1f, 1f, .30f);
            partHover.selectedColor = new Color(1f, 1f, 1f, .34f);
            partHover.fadeDuration = .10f;
            partHover.supportSelection = true;
            partHover.SetSelected(false);
            partHover.RefreshVisual();
            partButton.onClick.AddListener(TogglePartsMenu);
            partRect.gameObject.AddComponent<CatalogHover>().Change = over =>
            {
                if (over) { hoveredTool = "part"; hoverEnteredAt = Time.unscaledTime; }
                else if (hoveredTool == "part") hoveredTool = "";
            };
            partLabel = PanelText(partRect, "PartLabel", "", 13.5f, style.ink, true);
            partLabel.fontStyle = FontStyles.Bold;
            Stretch(partLabel.rectTransform);
            partRect.gameObject.SetActive(false);

            // Non-layout-shifting hover tooltip capsule tucked just left of the 3D icon inside the 90px pill.
            currentBaseTitleRight = initialTitleRight;
            currentTipRight = initialHoverTipRight;
            hoverTipRoot = Rect(transport, "Action hover tip");
            RightBox(hoverTipRoot, initialHoverTipRight, 16f, 134f, 26f);
            RoundedSurface(hoverTipRoot, new Color(.08f, .09f, .12f, .94f), 13f, false);
            hoverTipText = Text(hoverTipRoot, "Text", "", 13.5f, Color.white, true);
            hoverTipText.textWrappingMode = TextWrappingModes.NoWrap;
            hoverTipText.overflowMode = SafeEllipsis(hoverTipText.font);
            hoverTipText.rectTransform.anchorMin = Vector2.zero;
            hoverTipText.rectTransform.anchorMax = Vector2.one;
            hoverTipText.rectTransform.offsetMin = new Vector2(8f, 0f);
            hoverTipText.rectTransform.offsetMax = new Vector2(-8f, 0f);
            hoverTipRoot.gameObject.SetActive(false);

            // Circular monoline Tone / Picture button opening the floating Tone popup panel.
            toneButton = CircularIconButton(transport, "色调", iconAtlas, 1, ToggleToneMenu, toneCenter,
                out toneHover, out toneIcon, "tone");
            toneRect = (RectTransform)toneButton.transform;
            var dotRect = Rect(toneButton.transform, "Tone active dot");
            dotRect.anchorMin = dotRect.anchorMax = dotRect.pivot = new Vector2(.5f, .5f);
            dotRect.anchoredPosition = new Vector2(12f, -12f);
            dotRect.sizeDelta = new Vector2(6f, 6f);
            toneActiveDot = Surface(dotRect, new Color(1f, .86f, .46f, 1f), false, style.circleSprite);
            toneActiveDot.enabled = false;

            // Circular monoline Subtitle button opening the floating Subtitle popup panel.
            subtitleButton = CircularIconButton(transport, "字幕", SubtitleIconTexture(), -1, ToggleSubtitleMenu, subtitleCenter,
                out subtitleHover, out subtitleIcon, "subtitle");
            subtitleRect = (RectTransform)subtitleButton.transform;
            var subDotRect = Rect(subtitleButton.transform, "Subtitle active dot");
            subDotRect.anchorMin = subDotRect.anchorMax = subDotRect.pivot = new Vector2(.5f, .5f);
            subDotRect.anchoredPosition = new Vector2(12f, -12f);
            subDotRect.sizeDelta = new Vector2(6f, 6f);
            subtitleActiveDot = Surface(subDotRect, new Color(.45f, .96f, .78f, 1f), false, style.circleSprite);
            subtitleActiveDot.enabled = false;

            // Circular Danmaku ("弹") icon button opening the floating Above-Screen Danmaku popup.
            danmakuButton = CircularGlyphButton(transport, "弹幕", "弹", ToggleDanmakuMenu, danmakuCenter,
                out danmakuHover, out danmakuIconLabel, "danmaku");
            danmakuRect = (RectTransform)danmakuButton.transform;
            var dmDotRect = Rect(danmakuButton.transform, "Danmaku active dot");
            dmDotRect.anchorMin = dmDotRect.anchorMax = dmDotRect.pivot = new Vector2(.5f, .5f);
            dmDotRect.anchoredPosition = new Vector2(12f, -12f);
            dmDotRect.sizeDelta = new Vector2(6f, 6f);
            danmakuActiveDot = Surface(dmDotRect, new Color(.45f, .96f, .78f, 1f), false, style.circleSprite);
            danmakuActiveDot.enabled = false;

            dividerRect = Rect(transport, "Control divider");
            RightBox(dividerRect, dividerRight, 19, 1.5f, 20);
            Surface(dividerRect, new Color(1f, 1f, 1f, .22f), false, null);

            playRect = StockIcon(root, "PlayButton", playAt);
            immersionRect = StockIcon(root, "ImmersiveToggle", immersionAt);
            immersive = immersionRect.GetComponentInChildren<Toggle>(true);
            immersive.onValueChanged.AddListener(SetImmersive);
            brightnessRect = StockIcon(root, "BrightnessButton", brightnessAt);

            // Reuse ABPlayer's authored LikeButton (42x42 borderless circle hover + crisp heart outline/filled icon).
            favoriteRect = StockIcon(root, "LikeButton", favoriteAt);
            favoriteRect.gameObject.SetActive(true);
            favoriteRect.name = "收藏";
            favorite = view.TopBarLikeButton ? view.TopBarLikeButton : favoriteRect.GetComponent<Button>();
            favorite.onClick.RemoveAllListeners();
            favorite.onClick.AddListener(ToggleFavorite);
            favoriteIcon = view.TopBarLikeButtonImage;
            var favHover = favoriteRect.GetComponent<CatalogHover>() ?? favoriteRect.gameObject.AddComponent<CatalogHover>();
            favHover.Change = over =>
            {
                if (over) { hoveredTool = "favorite"; hoverEnteredAt = Time.unscaledTime; }
                else if (hoveredTool == "favorite") hoveredTool = "";
            };
#if ABPLAYER_FIELD_DEBUG
            FieldDebug.FieldDebugTopBarWidget.AttachPlayback(transport, style);
#endif

            var hostOwner = home ? (MonoBehaviour)home : view;
            var sharedUiParent = FloatingOverlayHost.ResolveSharedUiParent(home, view);
            // Floating frosted-glass Quality, Speed & Tone adjustment popup.
            tonePopup = hostOwner.gameObject.AddComponent<PlaybackTonePopup>();
            tonePopup.Initialize(style, sharedUiParent, player, manager, view, msg => Feedback(msg, 2.4f));
            // Floating frosted-glass 3D & VR spatial format dropdown (shown for 3D / VR180 / VR360 playback).
            formatPopup = hostOwner.gameObject.AddComponent<PlaybackFormatPopup>();
            formatPopup.Initialize(style, sharedUiParent, player, manager, view, msg => Feedback(msg, 2.4f));
            // Subtitle session controller + Quest 3 Underlay -3 stereo renderer + floating Subtitle popup.
            subtitleController = hostOwner.gameObject.AddComponent<SubtitleController>();
            subtitleController.Initialize(home, player, manager, view, msg => Feedback(msg, 2.6f));
            subtitlePopup = hostOwner.gameObject.AddComponent<PlaybackSubtitlePopup>();
            subtitlePopup.Initialize(style, sharedUiParent, view, subtitleController);
            // Above-screen spatial Danmaku controller + single-mesh SDF renderer + floating Danmaku popup.
            danmakuController = hostOwner.gameObject.AddComponent<DanmakuController>();
            danmakuController.Initialize(home, player, manager, view, msg => Feedback(msg, 2.4f));
            danmakuPopup = hostOwner.gameObject.AddComponent<PlaybackDanmakuPopup>();
            danmakuPopup.Initialize(style, sharedUiParent, view, danmakuController);
            // Scrollable Multi-P / Episode / File-Part selector popup.
            partsPopup = hostOwner.gameObject.AddComponent<PlaybackPartsPopup>();
            partsPopup.Initialize(style, sharedUiParent, player, manager, view, msg => Feedback(msg, 2.2f));
            if (view.brightnessController) view.brightnessController.OnBrightnessModeChanged += OnBrightnessModeChanged;

            var timeline = Rect(root, "Playback time and status");
            Stretch(timeline);
            var elapsed = PanelText(timeline, "Elapsed time", "", style.playerCaptionSize, style.muted);
            var total = PanelText(timeline, "Duration", "", style.playerCaptionSize, style.muted);
            float clockInset = 26f;
            float clockWidth = Mathf.Max(56f, style.playerTimelineInset - clockInset - 8f);
            Box(elapsed.rectTransform, clockInset, style.playerBarHeight - 30, clockWidth, 22);
            RightBox(total.rectTransform, clockInset, style.playerBarHeight - 30, clockWidth, 22);
            elapsed.alignment = total.alignment = TextAlignmentOptions.Center;
            view.videoProgressController.BindToolbarClocks(elapsed, total);
            status = PanelText(timeline, "Playback status", "", style.playerCaptionSize, style.muted, true);
            var statusArea = status.rectTransform;
            statusArea.anchorMin = statusArea.anchorMax = statusArea.pivot = new Vector2(.5f, 1);
            statusArea.anchoredPosition = new Vector2(0, -style.playerBarHeight + 3);
            statusArea.sizeDelta = new Vector2(BrightnessController.StandardTopBarWidth - 54, style.playerStatusHeight);
            seekLock = Surface(Rect(statusArea, "Seek locked"), Color.white, false, style.playbackLockSprite);
            seekLock.preserveAspect = true;
            seekLock.rectTransform.sizeDelta = new Vector2(15, 16);
            seekLock.gameObject.SetActive(false);
            view.brightnessController.elementsToHide = new[]
            {
                transport.gameObject, timeline.gameObject,
                view.videoProgressController.videoProgressSliderTransform.gameObject
            };
            if (repository != null) repository.Changed += RefreshFavorite;
            if (player)
            {
                player.VolumeChanged += OnVolume;
                player.OnDevice3DStateChanged += Refresh;
            }
            if (manager) manager.PartsChanged += RefreshParts;
            PlaybackSourceResolverRegistry.Changed += OnResolverChanged;
            OnResolverChanged(PlaybackSourceResolverRegistry.Current);
            BindFeed(manager ? manager.CurrentPlayingFeed : null);
        }

        void OnResolverChanged(IPlaybackSourceResolver resolver)
        {
            if (ReferenceEquals(subscribedResolver, resolver)) return;
            if (subscribedResolver != null) subscribedResolver.CapabilitiesChanged -= OnCapabilitiesChanged;
            subscribedResolver = resolver;
            if (subscribedResolver != null) subscribedResolver.CapabilitiesChanged += OnCapabilitiesChanged;
            RefreshDepthVisibility();
        }

        void OnCapabilitiesChanged(ServiceCapabilitySnapshot _)
        {
            RefreshDepthVisibility();
            if (subtitlePopup && subtitlePopup.IsOpen) subtitlePopup.RefreshVisuals();
        }

        void OnDepthButtonClicked()
        {
            if (!manager) return;
            if (manager.CanChangeDepth)
            {
                manager.ConversionClick();
                return;
            }
            Haptics.Tick();
            Feedback(manager.ExplainDepthUnavailableReason(), 2.2f);
        }

        void OnUpgradePcClicked()
        {
            if (!manager) return;
            Haptics.Click();
            if (!manager.CanUsePcRtx3DForCurrentFeed)
            {
                Feedback("未连接 PC 3D 转换", 2.2f);
                return;
            }
            var live = manager.CurrentLiveCache;
            string switchMsg = live?.Full == true ? "正在切换至缓存 3D…" : "正在切换至电脑实时 3D…";
            if (manager.RequestPcRtx3D() && !(formatPopup && formatPopup.HasPendingRestart))
                Feedback(manager.IsSwitching ? switchMsg : (string.IsNullOrEmpty(manager.ConversionMessage) ? "已发起 PC 3D 转换" : manager.ConversionMessage), 2.4f);
            Refresh();
        }

        bool ShouldShowDepthControl() => manager != null ? manager.ShouldShowDepthButton : feed != null;

        bool ShouldShowFormatControl() => manager != null && manager.ShouldShowFormatButton;

        bool ShouldShowUpgradePcControl() => manager != null && manager.ShouldShowUpgradePcButton;

        void RefreshDepthVisibility()
        {
            if (!transport || !depthButton) return;
            bool showDepth = ShouldShowDepthControl();
            bool showFormat = ShouldShowFormatControl();
            bool showUpgradePc = ShouldShowUpgradePcControl();
            bool changed = false;
            if (depthButton.gameObject.activeSelf != showDepth)
            {
                depthButton.gameObject.SetActive(showDepth);
                changed = true;
            }
            if (formatRect && formatRect.gameObject.activeSelf != showFormat)
            {
                formatRect.gameObject.SetActive(showFormat);
                changed = true;
            }
            if (upgradePcRect && upgradePcRect.gameObject.activeSelf != showUpgradePc)
            {
                upgradePcRect.gameObject.SetActive(showUpgradePc);
                changed = true;
            }
            if (changed)
                ReflowRightControls(favorite && favorite.gameObject.activeSelf, showFormat, showDepth, showUpgradePc, partButton && partButton.gameObject.activeSelf);
        }

        static RectTransform Header(Transform parent, string name)
        {
            var header = Rect(parent, name);
            header.anchorMin = new Vector2(0, 1);
            header.anchorMax = Vector2.one;
            header.pivot = new Vector2(.5f, 1);
            header.sizeDelta = new Vector2(0, 58);
            return header;
        }

        static void SetText(TMP_Text label, float size)
        {
            label.rectTransform.localScale = Vector3.one;
            if (CatalogAppearance.Active && CatalogAppearance.Active.textFont)
                label.font = CatalogAppearance.Active.textFont;
            label.color = CatalogAppearance.Active ? CatalogAppearance.Active.ink : Color.white;
            label.fontSize = size;
            label.characterSpacing = 0f;
            label.wordSpacing = 0f;
            label.lineSpacing = 0f;
            label.margin = Vector4.zero;
            label.enableAutoSizing = label.richText = label.raycastTarget = false;
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.overflowMode = SafeEllipsis(label.font);
            label.alignment = TextAlignmentOptions.MidlineLeft;
        }

        static void RightBox(RectTransform rect, float right, float top, float width, float height)
        {
            rect.anchorMin = rect.anchorMax = rect.pivot = Vector2.one;
            rect.anchoredPosition3D = new Vector3(-right, -top, 0);
            rect.sizeDelta = new Vector2(width, height);
        }

        static void InfoLine(RectTransform rect, float left, float top, float right, float height)
        {
            Box(rect, left, top, -(left + right), height);
            rect.anchorMax = Vector2.one;
        }

        Button CircularIconButton(RectTransform row, string name, Texture2D atlas, int slot, Action action, float centerFromRight,
            out ButtonHoverColorEffect hover, out RawImage iconGraphic, string hoverTag)
        {
            var rect = Rect(row, name);
            rect.anchorMin = rect.anchorMax = new Vector2(1f, .5f);
            rect.pivot = new Vector2(.5f, .5f);
            rect.anchoredPosition = new Vector2(-centerFromRight, 0f);
            rect.sizeDelta = new Vector2(42f, 42f);

            var bg = Surface(rect, Color.clear, true, style.circleSprite);
            var button = AttachButton(rect, bg);
            hover = rect.gameObject.AddComponent<ButtonHoverColorEffect>();
            hover.normalColor = new Color(1f, 1f, 1f, 0f);
            hover.hoverColor = new Color(1f, 1f, 1f, .24f);
            hover.selectedColor = new Color(1f, 1f, 1f, .26f);
            hover.fadeDuration = .10f;
            hover.supportSelection = true;
            hover.SetSelected(false);
            hover.RefreshVisual();

            var iconRect = Rect(rect, "Icon");
            iconRect.anchorMin = iconRect.anchorMax = iconRect.pivot = new Vector2(.5f, .5f);
            iconRect.anchoredPosition = Vector2.zero;
            iconRect.sizeDelta = new Vector2(23f, 23f);
            iconGraphic = iconRect.gameObject.AddComponent<RawImage>();
            iconGraphic.texture = atlas;
            iconGraphic.uvRect = slot >= 0 ? new UnityEngine.Rect(slot * .5f, 0f, .5f, 1f) : new UnityEngine.Rect(0f, 0f, 1f, 1f);
            iconGraphic.color = Color.white;
            iconGraphic.raycastTarget = false;

            if (action != null) button.onClick.AddListener(() => action());
            rect.gameObject.AddComponent<CatalogHover>().Change = over =>
            {
                if (over) { hoveredTool = hoverTag; hoverEnteredAt = Time.unscaledTime; }
                else if (hoveredTool == hoverTag) hoveredTool = "";
            };
            return button;
        }

        Button CircularGlyphButton(RectTransform row, string name, string glyph, Action action, float centerFromRight,
            out ButtonHoverColorEffect hover, out TMP_Text glyphLabel, string hoverTag)
        {
            var rect = Rect(row, name);
            rect.anchorMin = rect.anchorMax = new Vector2(1f, .5f);
            rect.pivot = new Vector2(.5f, .5f);
            rect.anchoredPosition = new Vector2(-centerFromRight, 0f);
            rect.sizeDelta = new Vector2(42f, 42f);

            var bg = Surface(rect, Color.clear, true, style.circleSprite);
            var button = AttachButton(rect, bg);
            hover = rect.gameObject.AddComponent<ButtonHoverColorEffect>();
            hover.normalColor = new Color(1f, 1f, 1f, 0f);
            hover.hoverColor = new Color(1f, 1f, 1f, .24f);
            hover.selectedColor = new Color(1f, 1f, 1f, .26f);
            hover.fadeDuration = .10f;
            hover.supportSelection = true;
            hover.SetSelected(false);
            hover.RefreshVisual();

            glyphLabel = PanelText(rect, "Glyph", glyph, 17f, Color.white, true);
            glyphLabel.fontStyle = FontStyles.Bold;
            Stretch(glyphLabel.rectTransform);

            if (action != null) button.onClick.AddListener(() => action());
            rect.gameObject.AddComponent<CatalogHover>().Change = over =>
            {
                if (over) { hoveredTool = hoverTag; hoverEnteredAt = Time.unscaledTime; }
                else if (hoveredTool == hoverTag) hoveredTool = "";
            };
            return button;
        }

        RectTransform StockIcon(RectTransform root, string name, float fromRight)
        {
            var icon = (RectTransform)root.Find(name);
            icon.SetParent(transport, false);
            icon.anchoredPosition = new Vector2(-fromRight, 0);
            return icon;
        }

        void ToggleToneMenu() => SetToneMenu(!AdjustingTone);
        void ToggleFormatMenu() => SetFormatMenu(!AdjustingFormat);
        void ToggleSubtitleMenu() => SetSubtitleMenu(!AdjustingSubtitle);
        void ToggleDanmakuMenu() => SetDanmakuMenu(!AdjustingDanmaku);
        void TogglePartsMenu()
        {
            if (!manager || manager.PartCount <= 1) return;
            Haptics.Click();
            SetPartsMenu(!AdjustingParts);
        }

        void OnBrightnessModeChanged(bool on)
        {
            if (on && AdjustingTone) SetToneMenu(false);
            if (on && AdjustingFormat) SetFormatMenu(false);
            if (on && AdjustingSubtitle) SetSubtitleMenu(false);
            if (on && AdjustingDanmaku) SetDanmakuMenu(false);
            if (on && AdjustingParts) SetPartsMenu(false);
        }

        public void SetFormatMenu(bool open, Transform customAnchor = null, bool placeAbove = false)
        {
            if (!formatPopup) return;
            if (open)
            {
                if (AdjustingTone) SetToneMenu(false);
                if (AdjustingSubtitle) SetSubtitleMenu(false);
                if (AdjustingDanmaku) SetDanmakuMenu(false);
                if (AdjustingParts) SetPartsMenu(false);
                if (view.brightnessController && view.brightnessController.brightnessMode)
                    view.brightnessController.ToggleBrightnessMode();
                formatPopup.Open(customAnchor, placeAbove);
            }
            else
            {
                formatPopup.Close();
            }
            if (formatHover) formatHover.SetSelected(AdjustingFormat);
        }

        public void SetToneMenu(bool open, Transform customAnchor = null, bool placeAbove = false)
        {
            if (!tonePopup) return;
            if (open)
            {
                if (AdjustingFormat) SetFormatMenu(false);
                if (AdjustingSubtitle) SetSubtitleMenu(false);
                if (AdjustingDanmaku) SetDanmakuMenu(false);
                if (AdjustingParts) SetPartsMenu(false);
                if (view.brightnessController && view.brightnessController.brightnessMode)
                    view.brightnessController.ToggleBrightnessMode();
                tonePopup.Open(customAnchor, placeAbove);
            }
            else
            {
                tonePopup.Close();
            }
            if (toneHover) toneHover.SetSelected(AdjustingTone);
        }

        public void SetSubtitleMenu(bool open, Transform customAnchor = null, bool placeAbove = false)
        {
            if (!subtitlePopup) return;
            if (open)
            {
                if (AdjustingTone) SetToneMenu(false);
                if (AdjustingFormat) SetFormatMenu(false);
                if (AdjustingDanmaku) SetDanmakuMenu(false);
                if (AdjustingParts) SetPartsMenu(false);
                if (view.brightnessController && view.brightnessController.brightnessMode)
                    view.brightnessController.ToggleBrightnessMode();
                subtitlePopup.Open(customAnchor, placeAbove);
            }
            else
            {
                subtitlePopup.Close();
            }
            if (subtitleHover) subtitleHover.SetSelected(AdjustingSubtitle);
        }

        public void SetDanmakuMenu(bool open, Transform customAnchor = null, bool placeAbove = false)
        {
            if (!danmakuPopup) return;
            if (open)
            {
                if (AdjustingTone) SetToneMenu(false);
                if (AdjustingFormat) SetFormatMenu(false);
                if (AdjustingSubtitle) SetSubtitleMenu(false);
                if (AdjustingParts) SetPartsMenu(false);
                if (view.brightnessController && view.brightnessController.brightnessMode)
                    view.brightnessController.ToggleBrightnessMode();
                danmakuPopup.Open(customAnchor, placeAbove);
            }
            else
            {
                danmakuPopup.Close();
            }
            if (danmakuHover) danmakuHover.SetSelected(AdjustingDanmaku);
        }

        public void SetPartsMenu(bool open, Transform customAnchor = null, bool placeAbove = false)
        {
            if (!partsPopup) return;
            if (open)
            {
                if (AdjustingTone) SetToneMenu(false);
                if (AdjustingFormat) SetFormatMenu(false);
                if (AdjustingSubtitle) SetSubtitleMenu(false);
                if (AdjustingDanmaku) SetDanmakuMenu(false);
                if (view.brightnessController && view.brightnessController.brightnessMode)
                    view.brightnessController.ToggleBrightnessMode();
                partsPopup.Open(customAnchor, placeAbove);
            }
            else
            {
                partsPopup.Close();
            }
            if (partHover) partHover.SetSelected(AdjustingParts);
        }

        static void SetImmersive(bool value)
        {
            Relighted.SetImmersiveHaloMode(value, persist: true);
        }

        public void RefreshFeedMetadata(Feed value)
        {
            if (!transport || value == null || feed == null) return;
            if (!ReferenceEquals(feed, value) && !string.Equals(feed.uuid, value.uuid, StringComparison.Ordinal)) return;
            feed = value;
            if (view.TopBarTittle)
            {
                string nextTitle = feed.title ?? "";
                if (!string.Equals(view.TopBarTittle.text, nextTitle, StringComparison.Ordinal))
                {
                    titleMarquee?.ResetImmediate();
                    view.TopBarTittle.rectTransform.anchoredPosition = Vector2.zero;
                    view.TopBarTittle.text = nextTitle;
                }
            }
            if (view.TopBarCreatorName)
            {
                string nextAuthor = string.IsNullOrEmpty(feed.author) ? (feed.user_name ?? "") : feed.author;
                if (!string.Equals(view.TopBarCreatorName.text, nextAuthor, StringComparison.Ordinal))
                    view.TopBarCreatorName.text = nextAuthor;
            }
            string avatarUrl = !string.IsNullOrEmpty(feed.catalogMedia?.Avatar) ? feed.catalogMedia.Avatar : feed.avatar_url;
            if (!string.IsNullOrEmpty(avatarUrl) && view.TopBarCreatorAvatar && view.TopBarCreatorAvatar.isActiveAndEnabled)
            {
                var net = home ? home.Network : PlayerApp.GetNetworkManager();
                if (net) net.BindCover(view.TopBarCreatorAvatar, avatarUrl, view.DefaultCreatorAvator as Texture2D);
            }
        }

        public void BindFeed(Feed value)
        {
            if (!transport) return;
            bool changed = !ReferenceEquals(feed, value);
            feed = value;
            bool haloOn = Relighted.GetImmersiveHaloMode();
            var sync = Relighted.GetSyncShaderVariable();
            if (sync) sync._Immersive = haloOn ? 1f : 0f;
            if (immersive) immersive.SetIsOnWithoutNotify(haloOn);
            if (changed)
            {
                feedback = "";
                hoveredTool = "";
                ApplyTitleAndTooltipLayout(false, "", force: true);
                SetToneMenu(false);
                SetFormatMenu(false);
                SetSubtitleMenu(false);
                SetDanmakuMenu(false);
                SetPartsMenu(false);
            }
            avatarPending = feed != null;
            if (feed != null)
            {
                bool showFavorite = feed.catalogMedia != null && repository != null;
                bool showDepth = ShouldShowDepthControl();
                bool showFormat = ShouldShowFormatControl();
                bool showUpgradePc = ShouldShowUpgradePcControl();
                depthButton.gameObject.SetActive(showDepth);
                if (formatRect) formatRect.gameObject.SetActive(showFormat);
                if (upgradePcRect) upgradePcRect.gameObject.SetActive(showUpgradePc);
                favorite.gameObject.SetActive(showFavorite);
                titleMarquee?.ResetImmediate();
                view.TopBarTittle.rectTransform.anchoredPosition = Vector2.zero;
                view.TopBarTittle.text = feed.title ?? "";
                view.TopBarCreatorName.text = string.IsNullOrEmpty(feed.author) ? feed.user_name ?? "" : feed.author;
                view.TopBarCreatorName.color = style.muted;
                UpdateCreatorClickability();
                BindVisibleAvatar();
                ReflowRightControls(showFavorite, showFormat, showDepth, showUpgradePc, lastPartCount > 1 && lastPartIndex >= 0);
            }
            subtitleController?.BindFeed(feed);
            danmakuController?.BindFeed(feed);
            RefreshFavorite();
            RefreshParts();
        }

        bool avatarPending;
        void BindVisibleAvatar()
        {
            // The first feed binding can precede the handoff that activates PlayControls.
            if (!avatarPending || !view.TopBarCreatorAvatar || !view.TopBarCreatorAvatar.isActiveAndEnabled) return;
            var net = home ? home.Network : PlayerApp.GetNetworkManager();
            if (!net) return;
            net.BindCover(view.TopBarCreatorAvatar, feed.catalogMedia?.Avatar ?? feed.avatar_url, view.DefaultCreatorAvator as Texture2D);
            avatarPending = false;
        }

        bool lastLayoutShowFormat = true;

        void ReflowRightControls(bool showFavorite, bool showFormat, bool showDepth, bool showUpgradePc, bool showPart)
        {
            if (layoutInitialized && showFavorite == lastLayoutShowFavorite && showFormat == lastLayoutShowFormat &&
                showDepth == lastLayoutShowDepth && showUpgradePc == lastLayoutShowUpgradePc && showPart == lastLayoutShowPart)
                return;
            layoutInitialized = true;
            lastLayoutShowFavorite = showFavorite;
            lastLayoutShowFormat = showFormat;
            lastLayoutShowDepth = showDepth;
            lastLayoutShowUpgradePc = showUpgradePc;
            lastLayoutShowPart = showPart;

            float cursor = baseFavoriteAt;
            if (showFavorite)
            {
                if (favoriteRect) favoriteRect.anchoredPosition = new Vector2(-cursor, 0f);
                cursor += iconStep;
            }
            if (brightnessRect) brightnessRect.anchoredPosition = new Vector2(-cursor, 0f);
            cursor += iconStep;
            if (immersionRect) immersionRect.anchoredPosition = new Vector2(-cursor, 0f);
            cursor += iconStep;
            if (playRect) playRect.anchoredPosition = new Vector2(-cursor, 0f);

            float dividerRight = cursor + iconSize * .5f + dividerGap * .5f;
            if (dividerRect) RightBox(dividerRect, dividerRight, 19f, 1.5f, 20f);
            float toneCenter = dividerRight + dividerGap * .5f + iconSize * .5f;
            if (toneRect) toneRect.anchoredPosition = new Vector2(-toneCenter, 0f);
            float subtitleCenter = toneCenter + iconStep;
            if (subtitleRect) subtitleRect.anchoredPosition = new Vector2(-subtitleCenter, 0f);
            float danmakuCenter = subtitleCenter + iconStep;
            if (danmakuRect) danmakuRect.anchoredPosition = new Vector2(-danmakuCenter, 0f);

            float pillGap = (showUpgradePc && showPart) ? 8f : 10f;
            float leftEdge = danmakuCenter + iconSize * .5f;
            if (showFormat)
            {
                float formatRight = leftEdge + pillGap;
                if (formatRect) formatRect.anchoredPosition = new Vector2(-formatRight, 0f);
                leftEdge = formatRight + formatWidth;
            }
            if (showDepth)
            {
                float depthCenter = leftEdge + pillGap + iconSize * .5f;
                if (depthRect) depthRect.anchoredPosition = new Vector2(-depthCenter, 0f);
                leftEdge = depthCenter + iconSize * .5f;
            }
            if (showUpgradePc)
            {
                float upgradeRight = leftEdge + pillGap;
                if (upgradePcRect) upgradePcRect.anchoredPosition = new Vector2(-upgradeRight, 0f);
                leftEdge = upgradeRight + upgradePcWidth;
            }
            if (showPart)
            {
                float partRight = leftEdge + pillGap;
                if (partRect) partRect.anchoredPosition = new Vector2(-partRight, 0f);
                leftEdge = partRight + partWidth;
            }
            float titleRight = leftEdge + 14f;
            float tipRight = leftEdge + 10f;
            currentBaseTitleRight = titleRight;
            currentTipRight = tipRight;
            ApplyTitleAndTooltipLayout(lastTipVisible, lastTipText, force: true);
        }

        void ApplyTitleAndTooltipLayout(bool showTip, string tip, bool force = false)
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
                BrightnessController.StandardTopBarWidth, titleStart, currentBaseTitleRight, currentTipRight,
                showTip, preferredW,
                out float tipWidth, out float effectiveTitleRight, out bool showTitleText);
            bool renderTip = showTip && tipWidth > 0f;
            if (hoverTipRoot)
            {
                if (hoverTipRoot.gameObject.activeSelf != renderTip) hoverTipRoot.gameObject.SetActive(renderTip);
                if (renderTip) RightBox(hoverTipRoot, currentTipRight, 16f, tipWidth, 26f);
            }
            if (titleMaskRect) InfoLine(titleMaskRect, titleStart, 2f, effectiveTitleRight, 34f);
            if (authorLineRect) InfoLine(authorLineRect, titleStart, 35f, effectiveTitleRight, 22f);
            if (view)
            {
                if (view.TopBarTittle && view.TopBarTittle.enabled != showTitleText) view.TopBarTittle.enabled = showTitleText;
                if (view.TopBarCreatorName && view.TopBarCreatorName.enabled != showTitleText) view.TopBarCreatorName.enabled = showTitleText;
            }
            if ((becameVisible && renderTip) || !showTitleText) titleMarquee?.ResetImmediate();
        }

        void RefreshParts()
        {
            if (!transport) return;
            int count = manager ? manager.PartCount : 0;
            int idx = manager ? manager.SelectedPartIndex : -1;
            bool changed = count != lastPartCount || idx != lastPartIndex;
            if (changed)
            {
                lastPartCount = count;
                lastPartIndex = idx;
                bool show = count > 1 && idx >= 0;
                if (partButton && partButton.gameObject.activeSelf != show)
                    partButton.gameObject.SetActive(show);
                if (show && partLabel)
                {
                    string label = manager.SelectedPartLabel;
                    bool isBiliPart = feed != null && feed.avmMovieId <= 0;
                    partLabel.text = !string.IsNullOrEmpty(label) && label.Length <= 6
                        ? label
                        : (isBiliPart ? $"P{idx + 1}/{count}" : $"分段 {idx + 1}/{count}");
                }
                ReflowRightControls(favorite && favorite.gameObject.activeSelf, formatRect && formatRect.gameObject.activeSelf, depthButton && depthButton.gameObject.activeSelf, upgradePcRect && upgradePcRect.gameObject.activeSelf, show);
            }
            long activeCid = manager ? manager.CurrentPartCid : (feed?.bilibiliCid ?? 0L);
            int activeFileId = manager ? manager.CurrentFileId : (feed?.avmFileId ?? 0);
            int activeCommittedPartIdx = manager ? manager.CurrentPartIndex : -1;
            int activeGen = manager ? manager.PlaybackSessionGeneration : 0;
            string activeContentKey = feed?.sourceDescriptor?.ContentKey ?? "";
            bool bindingChanged = !ReferenceEquals(feed, lastBoundFeed) ||
                activeCid != lastBoundCid || activeFileId != lastBoundFileId ||
                activeCommittedPartIdx != lastBoundCommittedPartIdx || activeGen != lastBoundGen ||
                !string.Equals(activeContentKey, lastBoundContentKey, StringComparison.Ordinal);
            if (bindingChanged && feed != null)
            {
                lastBoundFeed = feed;
                lastBoundCid = activeCid;
                lastBoundFileId = activeFileId;
                lastBoundCommittedPartIdx = activeCommittedPartIdx;
                lastBoundGen = activeGen;
                lastBoundContentKey = activeContentKey;
                subtitleController?.BindFeed(feed);
                danmakuController?.BindFeed(feed);
            }
            else if (feed == null && lastBoundFeed != null)
            {
                lastBoundFeed = null;
                lastBoundCid = -1;
                lastBoundFileId = -1;
                lastBoundCommittedPartIdx = -2;
                lastBoundGen = -1;
                lastBoundContentKey = "";
            }
        }

        void RefreshFavorite()
        {
            if (!favorite) return;
            var media = feed?.catalogMedia;
            bool selected = media != null && repository != null && repository.IsFavorite(media);
            bool busy = media != null && repository != null && repository.Busy(media);
            favorite.interactable = media != null && !media.IsPcLocalSource && repository != null && !busy;
            if (favoriteIcon)
            {
                if (selected && view.LikeSprite) favoriteIcon.sprite = view.LikeSprite;
                else if (!selected && view.DislikeSprite) favoriteIcon.sprite = view.DislikeSprite;
                favoriteIcon.color = new Color(1f, 1f, 1f, busy || media?.IsPcLocalSource == true ? .45f : 1f);
            }
        }

        void ToggleFavorite()
        {
            var media = feed?.catalogMedia;
            if (media == null || media.IsPcLocalSource || repository == null || repository.Busy(media)) return;
            var requestFeed = feed;
            favorite.interactable = false;
            if (favoriteIcon) favoriteIcon.color = new Color(1f, 1f, 1f, .45f);
            Action<string> done = message =>
            {
                if (ReferenceEquals(feed, requestFeed)) Feedback(message, 3.5f);
            };
            if (home) home.ToggleFavorite(media, done);
            else repository.ToggleFavorite(media, done);
        }

        void Feedback(string message, float seconds)
        {
            feedback = message;
            feedbackUntil = Time.unscaledTime + seconds;
            if (player && player.IsPanoMode.Value)
                PlayerApp.GetPanoModeController()?.ShowToast(message, seconds);
        }
        void OnVolume(float value) => Feedback($"音量 {Mathf.RoundToInt(value * 100)}%", 1.6f);

        void UpdateDepthVisuals(in VideoPlayerManager.DepthToolbarState state)
        {
            bool stereo = state.Stereo, canChange = state.CanChange;
            bool switching = state.Switching || state.Warming;
            bool converting = !stereo && state.Converting;

            // A pending track disables clicks, but the current stereo frame remains visible until commit.
            if (depthHover) depthHover.SetSelected(stereo && manager.OrdinaryFlat);

            int stateKey = (switching ? 4 : converting ? 2 : stereo ? 1 : 0) * 2 + (canChange ? 1 : 0);
            bool reservedPlaceholder = !canChange && !converting && !switching && (!state.CanUsePc || manager.IsOnDevice3DBlockedByResolution);
            if (reservedPlaceholder) stateKey |= 32;
            if (depthRing && depthRingMat)
            {
                if (switching)
                {
                    if (lastDepthVisualKey != stateKey)
                    {
                        depthRing.enabled = true;
                        depthRingMat.SetFloat("_Activity", 1f);
                        depthRingMat.SetFloat("_Complete", 0f);
                        depthRingMat.SetFloat("_Progress", 0.72f);
                        depthRingMat.SetFloat("_Speed", 1.65f);
                        depthRingMat.SetFloat("_GlowLevel", 1.50f);
                        depthRingMat.SetFloat("_FillStrength", 0.26f);
                        depthRingMat.SetColor("_ColorBusy", new Color(.36f, .92f, 1f, 1f));
                    }
                }
                else if (converting)
                {
                    var live = state.Live;
                    bool queued = live != null && live.State == "queued";
                    float progress = queued ? 0.12f : (live != null ? Mathf.Clamp(live.Progress, 0.10f, 0.96f) : 0.14f);
                    // Keep queued/active disjoint from switching (keys 8/9).
                    int convKey = 16 + stateKey * 2 + (queued ? 1 : 0);
                    if (lastDepthVisualKey != convKey || Mathf.Abs(progress - lastDepthProgress) > 0.005f)
                    {
                        lastDepthProgress = progress;
                        depthRing.enabled = true;
                        depthRingMat.SetFloat("_Activity", 1f);
                        depthRingMat.SetFloat("_Complete", 0f);
                        depthRingMat.SetFloat("_Progress", progress);
                        depthRingMat.SetFloat("_Speed", queued ? 0.35f : 0.72f);
                        depthRingMat.SetFloat("_GlowLevel", 1.30f);
                        depthRingMat.SetFloat("_FillStrength", 0.24f);
                        depthRingMat.SetColor("_ColorBusy", queued ? style.queuedFrame : style.preparingFrame);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                        ConversionRingWrites += 7;
#endif
                    }
                    stateKey = convKey;
                }
                else if (stereo)
                {
                    if (lastDepthVisualKey != stateKey)
                    {
                        depthRing.enabled = true;
                        depthRingMat.SetFloat("_Activity", 0f);
                        depthRingMat.SetFloat("_Complete", 1f);
                        depthRingMat.SetFloat("_GlowLevel", 0.85f);
                        depthRingMat.SetFloat("_FillStrength", 0.14f);
                        depthRingMat.SetColor("_ColorDone", style.readyFrame);
                    }
                }
                else if (depthRing.enabled)
                {
                    depthRing.enabled = false;
                }
                if (lastDepthVisualKey != stateKey && depthRing.enabled) depthRing.SetMaterialDirty();
            }

            if (depthIcon && lastDepthVisualKey != stateKey)
            {
                float alpha = canChange || converting || switching ? 1f : .45f;
                Color tint = reservedPlaceholder ? new Color(.62f, .62f, .62f, alpha)
                    : switching ? new Color(.58f, .96f, 1f, alpha)
                    : stereo ? new Color(.72f, 1f, .90f, alpha)
                    : converting ? new Color(.78f, .92f, 1f, alpha)
                    : new Color(1f, 1f, 1f, alpha);
                depthIcon.color = tint;
            }
            lastDepthVisualKey = stateKey;

            if (upgradePcButton && state.ShowUpgradePc)
            {
                bool interactable = state.CanUpgradePc;
                if (upgradePcButton.interactable != interactable) upgradePcButton.interactable = interactable;
                if (upgradePcLabel && lastUpgradeText != state.UpgradePcLabel)
                {
                    lastUpgradeText = state.UpgradePcLabel;
                    upgradePcLabel.text = state.UpgradePcLabel;
                }
                int upKey = (state.Switching ? 3 : state.PcReady ? 2 : state.Converting ? 1 : 0) * 2 + (interactable ? 1 : 0);
                if (lastUpgradeVisualKey != upKey)
                {
                    lastUpgradeVisualKey = upKey;
                    Color baseTint = state.PcReady ? new Color(.14f, .86f, .64f, .56f)
                        : (state.Switching || state.Converting) ? new Color(.22f, .60f, .96f, .46f)
                        : new Color(.20f, .56f, .96f, .40f);
                    if (upgradePcHover)
                    {
                        upgradePcHover.normalColor = baseTint;
                        upgradePcHover.hoverColor = new Color(
                            Mathf.Min(1f, baseTint.r + .12f),
                            Mathf.Min(1f, baseTint.g + .12f),
                            Mathf.Min(1f, baseTint.b + .12f),
                            Mathf.Min(1f, baseTint.a + .14f));
                        upgradePcHover.RefreshVisual();
                    }
                    else if (upgradePcSurface)
                    {
                        upgradePcSurface.color = baseTint;
                    }
                }
            }
        }

        bool CanOpenCurrentUploader()
        {
            var media = feed?.catalogMedia;
            return home != null && media != null && media.Group == null &&
                   string.Equals(media.Source, "bilibili", StringComparison.OrdinalIgnoreCase) &&
                   !BilibiliClient.IsPgcUri(media.Uri);
        }

        void UpdateCreatorClickability()
        {
            bool canOpen = CanOpenCurrentUploader();
            if (view && view.TopBarCreatorAvatar) view.TopBarCreatorAvatar.raycastTarget = canOpen;
            if (creatorAvatarButton) creatorAvatarButton.interactable = canOpen;
            if (creatorNameHitSurface) creatorNameHitSurface.raycastTarget = canOpen;
            if (creatorNameButton) creatorNameButton.interactable = canOpen;
            if (!canOpen && view && view.TopBarCreatorName) view.TopBarCreatorName.color = style.muted;
        }

        void OnCreatorHoverChanged(bool over)
        {
            bool canOpen = CanOpenCurrentUploader();
            if (over && canOpen)
            {
                hoveredTool = "uploader";
                hoverEnteredAt = Time.unscaledTime;
                if (view && view.TopBarCreatorName) view.TopBarCreatorName.color = Color.white;
            }
            else
            {
                if (hoveredTool == "uploader") hoveredTool = "";
                if (view && view.TopBarCreatorName) view.TopBarCreatorName.color = style.muted;
            }
        }

        void OnCreatorClicked()
        {
            if (!CanOpenCurrentUploader()) return;
            var media = feed.catalogMedia;
            hoveredTool = "";
            if (view && view.TopBarCreatorName) view.TopBarCreatorName.color = style.muted;
            home.OpenBilibiliUploader(media);
        }

        string HoverTooltip(in VideoPlayerManager.DepthToolbarState state)
        {
            if (hoveredTool == "uploader")
                return CanOpenCurrentUploader() ? "查看 UP主投稿" : "";
            if (hoveredTool == "upgradePc")
            {
                if (state.Switching) return "正在切换 PC 3D…";
                if (state.UpgradePcLabel == "切换 PC 3D") return "PC 3D 已就绪 · 点击切换";
                if (state.UpgradePcLabel == "从头 PC 3D") return "前段已就绪 · 点击从头切 PC 3D";
                if (state.Converting) return state.Live != null && !state.Live.DownloadDone ? "电脑正在下载原片" : "电脑正在转换 3D";
                if (state.Live?.Full == true) return "已有 PC 3D 缓存 · 点击切换";
                return "手动发起 PC 3D 转换";
            }
            if (hoveredTool == "depth")
            {
                if (manager.IsOnDevice3DBlockedByResolution && !state.Stereo && !state.Switching && !state.Warming)
                    return "8K 暂不支持端侧 3D";
                if (!state.CanChange && !state.Converting && !state.Switching && !state.CanUsePc)
                    return manager.ExplainDepthUnavailableReason();
                return state.Label switch
                {
                    "端侧 3D" => "开启端侧 3D",
                    "8K 暂不支持 3D" => "8K 暂不支持端侧 3D",
                    "取消开启" => "取消端侧 3D",
                    "切回 2D" => manager.IsOnDevice3DActive ? "关闭端侧 3D" : manager.IsPcRealtimePlayback ? "关电脑实时 3D" : "关闭缓存 3D",
                    "切换中" => "切换中…",
                    _ => "开启端侧 3D"
                };
            }
            if (hoveredTool == "favorite")
            {
                var media = feed?.catalogMedia;
                if (media == null) return "";
                if (media.IsPcLocalSource) return media.IsDesktopLocalFile ? "电脑本地视频不支持收藏" : "PC 文件不支持收藏";
                bool isFav = repository != null && repository.IsFavorite(media);
                bool isAvm = media.Source == "local" && media.MovieId > 0;
                return isAvm ? (isFav ? "取消片匣收藏" : "AVM 片匣收藏") : (isFav ? "移除本地收藏" : "头显本地收藏");
            }
            if (hoveredTool == "format")
                return AdjustingFormat ? "收起格式" : "空间格式";
            if (hoveredTool == "part")
                return AdjustingParts ? "收起选集" : "选集 · 分段";
            if (hoveredTool == "tone")
                return AdjustingTone ? "收起画质" : "画质与色调";
            if (hoveredTool == "subtitle")
                return AdjustingSubtitle ? "收起字幕" : (subtitleController && subtitleController.IsTranscribing ? "转写中…" : "字幕");
            if (hoveredTool == "danmaku")
                return AdjustingDanmaku ? "收起弹幕" : "双翼弹幕";
            return "";
        }

        public void Refresh()
        {
            if (!transport || !manager || !player) return;
            if (avatarPending) BindVisibleAvatar();
            RefreshParts();
            RefreshDepthVisibility();
            var state = new VideoPlayerManager.DepthToolbarState(manager);
            bool canChange = state.CanChange;
            bool depthInteractable = canChange;
            if (!visualsInitialized || depthInteractable != lastCanChange)
            {
                lastCanChange = depthInteractable;
                depthButton.interactable = depthInteractable;
            }

            bool stereo = state.Stereo;
            bool pano = player && player.Projection != MyVulkanSurfacePlugin.VideoProjection.Flat;
            string modeLabel = manager.TopBarModeLabel();
            if (!visualsInitialized || stereo != lastStereo || pano != lastPano || modeLabel != lastModeText)
            {
                lastStereo = stereo;
                lastPano = pano;
                lastModeText = modeLabel;
                mode.text = modeLabel;
                Color baseTint = pano ? new Color(.22f, .64f, .98f, .52f)
                    : stereo ? new Color(.14f, .86f, .64f, .52f)
                    : new Color(1f, 1f, 1f, .18f);
                if (formatHover)
                {
                    formatHover.normalColor = baseTint;
                    formatHover.hoverColor = new Color(
                        Mathf.Min(1f, baseTint.r + .12f),
                        Mathf.Min(1f, baseTint.g + .12f),
                        Mathf.Min(1f, baseTint.b + .12f),
                        Mathf.Min(1f, baseTint.a + .14f));
                    formatHover.selectedColor = new Color(1f, 1f, 1f, .36f);
                    formatHover.RefreshVisual();
                }
                else
                {
                    modeSurface.color = baseTint;
                }
            }
            bool formatOpen = AdjustingFormat;
            if (!visualsInitialized || lastFormatOpen != formatOpen)
            {
                lastFormatOpen = formatOpen;
                if (formatHover) formatHover.SetSelected(formatOpen);
                if (formatChevron) formatChevron.rectTransform.localEulerAngles = new Vector3(0f, 0f, formatOpen ? 180f : 0f);
            }
            visualsInitialized = true;

            UpdateDepthVisuals(state);

            bool toneAdjusted = player && (!player.IsPictureNeutral || (player.PlaybackSpeed > 0.01f && Mathf.Abs(player.PlaybackSpeed - 1f) > 0.03f));
            if (toneActiveDot) toneActiveDot.enabled = toneAdjusted;
            if (toneHover) toneHover.SetSelected(AdjustingTone);
            Tint(toneIcon, toneAdjusted ? new Color(1f, .92f, .72f, 1f) : Color.white);

            bool subReady = subtitleController && subtitleController.Enabled && subtitleController.HasTrack;
            bool subBusy = subtitleController && (subtitleController.IsTranscribing || subtitleController.IsResolving);
            if (subtitleActiveDot)
            {
                subtitleActiveDot.enabled = subReady || subBusy;
                Tint(subtitleActiveDot, subBusy ? new Color(.48f, .86f, 1f, 1f) : new Color(.45f, .96f, .78f, 1f));
            }
            if (subtitleHover) subtitleHover.SetSelected(AdjustingSubtitle);
            Tint(subtitleIcon, subReady ? new Color(.78f, 1f, .92f, 1f)
                : (subtitleController && !subtitleController.Enabled) ? new Color(1f, 1f, 1f, .52f) : Color.white);

            bool dmActive = danmakuController && danmakuController.Enabled && danmakuController.IsSupportedFeed && !danmakuController.IsClosed;
            bool dmBusy = danmakuController && danmakuController.IsLoading;
            if (danmakuActiveDot)
            {
                danmakuActiveDot.enabled = dmActive || dmBusy;
                Tint(danmakuActiveDot, dmBusy ? new Color(.48f, .86f, 1f, 1f) : new Color(.45f, .96f, .78f, 1f));
            }
            if (danmakuHover) danmakuHover.SetSelected(AdjustingDanmaku);
            Tint(danmakuIconLabel, dmActive ? new Color(.78f, 1f, .92f, 1f)
                : (danmakuController && (!danmakuController.Enabled || !danmakuController.IsSupportedFeed)) ? new Color(1f, 1f, 1f, .52f) : Color.white);
            if (partHover) partHover.SetSelected(AdjustingParts);

            if (hoverTipRoot)
            {
                string tip = hoveredTool.Length > 0 && Time.unscaledTime - hoverEnteredAt >= style.tooltipSeconds
                    ? HoverTooltip(state) : "";
                bool showTip = tip.Length > 0;
                ApplyTitleAndTooltipLayout(showTip, tip);
            }

            string convMsg = state.Message;
            string message = player.PlaybackError ?? (Time.unscaledTime < feedbackUntil && feedback.Length > 0 ? feedback : convMsg);
            bool locked = player.HasFrame && !player.CanSeek && message == convMsg;
            if (status.text != message || locked != seekLock.gameObject.activeSelf)
            {
                status.text = message;
                seekLock.gameObject.SetActive(locked);
                if (locked) seekLock.rectTransform.anchoredPosition = new Vector2(-status.GetPreferredValues(message).x / 2 - 14, 0);
            }
            home?.Presentation?.ShowPlayerStatus(!string.IsNullOrEmpty(message));
        }

        static void Tint(Graphic graphic, Color color)
        {
            if (graphic && graphic.color != color) graphic.color = color;
        }

        public void Dispose()
        {
            PlaybackSourceResolverRegistry.Changed -= OnResolverChanged;
            if (subscribedResolver != null)
            {
                subscribedResolver.CapabilitiesChanged -= OnCapabilitiesChanged;
                subscribedResolver = null;
            }
            if (repository != null) repository.Changed -= RefreshFavorite;
            if (player)
            {
                player.VolumeChanged -= OnVolume;
                player.OnDevice3DStateChanged -= Refresh;
            }
            if (manager) manager.PartsChanged -= RefreshParts;
            if (immersive) immersive.onValueChanged.RemoveListener(SetImmersive);
            if (view && view.brightnessController) view.brightnessController.OnBrightnessModeChanged -= OnBrightnessModeChanged;
            if (tonePopup) UnityEngine.Object.Destroy(tonePopup);
            if (formatPopup) UnityEngine.Object.Destroy(formatPopup);
            if (subtitlePopup) UnityEngine.Object.Destroy(subtitlePopup);
            if (subtitleController) UnityEngine.Object.Destroy(subtitleController);
            if (danmakuPopup) UnityEngine.Object.Destroy(danmakuPopup);
            if (danmakuController) UnityEngine.Object.Destroy(danmakuController);
            if (partsPopup) UnityEngine.Object.Destroy(partsPopup);
            if (depthRingMat) UnityEngine.Object.Destroy(depthRingMat);
        }
        internal void ShowFeedback(string message, float seconds = 2.4f) => Feedback(message, seconds);

        static Texture2D chevronTex, subtitleTex;
        static Texture2D SubtitleIconTexture()
        {
            if (subtitleTex) return subtitleTex;
            const int S = 64;
            var pixels = new Color32[S * S];
            for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                Vector2 p = new(x + .5f, y + .5f);
                // Rounded monoline caption frame centered at (32, 32), half-size (23, 17), corner radius 6
                Vector2 q = new Vector2(Mathf.Abs(p.x - 32f) - 17f, Mathf.Abs(p.y - 32f) - 11f);
                float boxSdf = new Vector2(Mathf.Max(q.x, 0f), Mathf.Max(q.y, 0f)).magnitude + Mathf.Min(Mathf.Max(q.x, q.y), 0f) - 6f;
                float stroke = Mathf.Abs(boxSdf);
                // Two horizontal caption bars inside the lower half of the frame
                float barTop = Mathf.Min(
                    DistSeg(p, new Vector2(18f, 30f), new Vector2(36f, 30f)),
                    DistSeg(p, new Vector2(41f, 30f), new Vector2(46f, 30f)));
                float barBot = Mathf.Min(
                    DistSeg(p, new Vector2(18f, 22f), new Vector2(26f, 22f)),
                    DistSeg(p, new Vector2(31f, 22f), new Vector2(46f, 22f)));
                float d = Mathf.Min(stroke, Mathf.Min(barTop, barBot));
                float alpha = Mathf.Clamp01(2.5f - d);
                pixels[y * S + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(alpha * 255f));
            }
            subtitleTex = new Texture2D(S, S, TextureFormat.RGBA32, false)
            {
                name = "PlaybackSubtitleIcon",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };
            subtitleTex.SetPixels32(pixels);
            subtitleTex.Apply(false, true);
            return subtitleTex;
        }
        static Texture2D ChevronTexture()
        {
            if (chevronTex) return chevronTex;
            const int S = 32;
            var pixels = new Color32[S * S];
            Vector2 a = new(6f, 21f), b = new(16f, 11f), c = new(26f, 21f);
            for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                Vector2 p = new(x + .5f, y + .5f);
                float d = Mathf.Min(DistSeg(p, a, b), DistSeg(p, b, c));
                float alpha = Mathf.Clamp01(2.2f - d);
                pixels[y * S + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(alpha * 255f));
            }
            chevronTex = new Texture2D(S, S, TextureFormat.RGBA32, false)
            {
                name = "PlaybackFormatChevron",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };
            chevronTex.SetPixels32(pixels);
            chevronTex.Apply(false, true);
            return chevronTex;
        }
        static float DistSeg(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / Mathf.Max(1e-5f, ab.sqrMagnitude));
            return Vector2.Distance(p, a + ab * t);
        }
    }
}
