using System;
using System.Collections.Generic;
using Oculus.Interaction;
using Oculus.Interaction.Surfaces;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;
using Projection = ABPlayer.MyVulkanSurfacePlugin.VideoProjection;
using QualityTier = ABPlayer.MyVulkanSurfacePlugin.PlaybackQualityTier;

namespace ABPlayer
{
    /// <summary>
    /// Unified frosted-glass Format, Quality &amp; VR Adjustment popover matching avm-quest's VR format sheet
    /// (Projection: Flat / VR 180° / VR 360°, Stereo: 2D / SBS 3D / OU 3D, Quality: Auto / 4K / 2K / 1080P / 720P,
    /// VR View Nudge &amp; Reset, VR Zoom 0.75x..1.50x, 3D Disparity, Multi-Part Switcher, Panorama sphere toggle &amp; recenter)
    /// using ABPlayer's Quest-safe 3-node translucent Underlay -5 frosted glass architecture.
    /// Parented above flatModeParentUI so it works seamlessly in both Flat mode and Pano mode.
    /// </summary>
    public sealed class PlaybackFormatPopup : MonoBehaviour
    {
        const float PanelWidth = 680f;
        const float PadX = 28f;
        const float ControlX = 120f;
        const float ControlWidth = PanelWidth - ControlX - PadX; // 532f
        const float DefaultHeight = 446f;
        const float MaxPopupHeight = 740f;

        static readonly string[] ProjectionLabels = { "平面", "VR 180°", "VR 360°" };
        static readonly string[] StereoLabels = { "2D", "左右 3D", "上下 3D" };
        static readonly float[] SpeedChoices = { 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 2.0f };
        static readonly string[] SpeedLabels = { "0.5x", "0.75x", "1.0x", "1.25x", "1.5x", "2.0x" };
        static readonly (string key, string label)[] DefaultQualities =
        {
            ("auto", "自动"),
            ("4k", "4K"),
            ("1080p60", "1080P60"),
            ("1080p", "1080P"),
            ("720p", "720P")
        };

        CatalogAppearance cachedStyle;
        MyVulkanSurfacePlugin player;
        VideoPlayerManager manager;
        TopBarPanelView topBar;
        FloatingOverlayHost host;
        RectTransform front;
        Vector2 currentPanelSize = new(PanelWidth, DefaultHeight);

        TMP_Text headingText;
        readonly Button[] projectionButtons = new Button[3];
        readonly Button[] stereoButtons = new Button[3];
        readonly Button[] speedButtons = new Button[6];
        RectTransform qualityPillsHost;
        readonly List<Button> qualityButtons = new();
        readonly List<string> qualityKeys = new();
        readonly List<string> qualityDisplayLabels = new();
        readonly List<bool> qualityAvailabilities = new();
        string lastQualitySignature = "";
        TMP_Text qualityHint;

        // Dynamic VR / 3D / Multi-part rows
        RectTransform vrViewRow, vrZoomRow, ai3DRow, disparityRow, partRow, partPillsHost, bottomDivider, viewModeRow;
        TMP_Text zoomReadout, disparityReadout, bottomHint;
        Button zoomResetButton, disparityResetButton, onDevice3DButton, pcRtx3DButton;
        RectTransform restartDialog;
        Action restartAction;
        Button sphereButton, flatPreviewButton, recenterButton;

        readonly List<Button> partButtons = new();
        int lastPartCount = -1;
        int lastPartIndex = -2;
        int partWindowStart;
        string lastPartSignature = "";

        Action<string> feedbackSink;

        public bool IsOpen => host != null && host.IsOpen;
        public bool IsHovered => host != null && host.IsHovered;
        internal bool HasPendingRestart => restartAction != null;
        public RectTransform Front => front;
        public BoxCollider HitCollider => host?.HitCollider;

        internal void Initialize(CatalogHomeView catalog, MyVulkanSurfacePlugin videoPlayer,
            VideoPlayerManager playerManager, TopBarPanelView owner, Action<string> onFeedback = null) =>
            Initialize(catalog ? catalog.Style : CatalogAppearance.Active,
                FloatingOverlayHost.ResolveSharedUiParent(catalog, owner), videoPlayer, playerManager, owner, onFeedback);

        internal void Initialize(CatalogAppearance style, Transform sharedUiParent, MyVulkanSurfacePlugin videoPlayer,
            VideoPlayerManager playerManager, TopBarPanelView owner, Action<string> onFeedback = null)
        {
            cachedStyle = style ? style : CatalogAppearance.Active;
            player = videoPlayer;
            manager = playerManager;
            topBar = owner;
            feedbackSink = onFeedback;

            host = new FloatingOverlayHost(
                "Format popup root", "Format popup",
                currentPanelSize, new Vector2(PanelWidth, MaxPopupHeight),
                sortingOrderOffset: 21,
                captureLayer: OverlayCaptureLayers.PlaybackPopover,
                style: cachedStyle,
                sharedUiParent: sharedUiParent,
                owner: topBar);
            front = host.Front;

            BuildBody(cachedStyle);
            restartDialog = Rect(front, "Confirm PC restart");
            Stretch(restartDialog);
            Surface(restartDialog, new Color(.055f,.074f,.105f,.99f), true);
            var prompt = PanelText(restartDialog, "Restart prompt", "是否从头观看电脑实时 3D？", 25f, Color.white, true);
            Box(prompt.rectTransform, PadX, 74, PanelWidth - PadX*2, 56);
            var note = PanelText(restartDialog, "Restart explanation", "电脑还没转换到当前位置。取消可继续当前播放。", 18f, Color.white, true);
            Box(note.rectTransform, PadX, 140, PanelWidth - PadX*2, 46);
            var cancel = PillButton(restartDialog, "取消", Close, style, false, false, 19f);
            var confirm = PillButton(restartDialog, "从头播放", () => {
                var action = restartAction;
                Close();
                action?.Invoke();
            }, style, true, false, 19f);
            Box((RectTransform)cancel.transform, 100, 218, 220, 58);
            Box((RectTransform)confirm.transform, 360, 218, 220, 58);
            restartDialog.gameObject.SetActive(false);
            if (player)
            {
                player.FormatChanged += RefreshVisuals;
                player.QualityChanged += OnQualityChanged;
                player.SpeedChanged += RefreshVisuals;
                player.OnDevice3DStateChanged += RefreshVisuals;
            }
            if (manager) manager.PartsChanged += RefreshVisuals;
            RefreshVisuals();
        }

        void BuildBody(CatalogAppearance style)
        {
            float w = PanelWidth;

            // Header row
            headingText = PanelText(front, "Format heading", "空间与立体格式", 22f, style.ink);
            headingText.font = style.cardTemplate.Title.font;
            headingText.fontStyle = FontStyles.Bold;
            Box(headingText.rectTransform, PadX, 20f, 360f, 34f);

            var closeBtn = PillButton(front, "× 关闭", Close, style, false, false, 16.5f);
            closeBtn.name = "关闭";
            Box((RectTransform)closeBtn.transform, w - PadX - 96f, 18f, 96f, 36f);

            var divider = Rect(front, "Header divider");
            Box(divider, PadX, 64f, w - PadX * 2f, 1.5f);
            Surface(divider, new Color(1f, 1f, 1f, .24f), false, null);

            // Row 1: Projection (平面 / VR 180° / VR 360°)
            RowLabel(front, "投影", PadX, 84f);
            for (int i = 0; i < ProjectionLabels.Length; i++)
            {
                var targetProj = (Projection)i;
                var btn = PillButton(front, ProjectionLabels[i], () => SelectProjection(targetProj), style, false, false, 17f);
                btn.name = ProjectionLabels[i];
                Box((RectTransform)btn.transform, ControlX + i * 182f, 80f, 168f, 40f);
                projectionButtons[i] = btn;
            }

            // Row 2: Stereo Layout (2D / 左右 3D / 上下 3D)
            RowLabel(front, "立体", PadX, 138f);
            for (int i = 0; i < StereoLabels.Length; i++)
            {
                int targetStereo = i;
                var btn = PillButton(front, StereoLabels[i], () => SelectStereo(targetStereo), style, false, false, 17f);
                btn.name = StereoLabels[i];
                Box((RectTransform)btn.transform, ControlX + i * 182f, 134f, 168f, 40f);
                stereoButtons[i] = btn;
            }

            // Hairline divider before VR / 3D / View rows (Quality & Speed now live cleanly in 画质与色调)
            var divider2 = Rect(front, "Mid divider");
            Box(divider2, PadX, 188f, w - PadX * 2f, 1.5f);
            Surface(divider2, new Color(1f, 1f, 1f, .20f), false, null);

            // Dynamic Row A: VR 视角 (shown when Projection != Flat || IsPanoMode)
            vrViewRow = CreateRowContainer("VR视角行", 42f);
            RowLabel(vrViewRow, "VR 视角", PadX, 5f);
            AddVrNudgePill(vrViewRow, "左 -8°", ControlX + 0f, 80f, () => NudgeVrView(-8f, 0f), style);
            AddVrNudgePill(vrViewRow, "右 +8°", ControlX + 88f, 80f, () => NudgeVrView(8f, 0f), style);
            AddVrNudgePill(vrViewRow, "上 +6°", ControlX + 176f, 80f, () => NudgeVrView(0f, 6f), style);
            AddVrNudgePill(vrViewRow, "下 -6°", ControlX + 264f, 80f, () => NudgeVrView(0f, -6f), style);
            AddVrNudgePill(vrViewRow, "水平复位", ControlX + 352f, 86f, ResetVrDirection, style);
            AddVrNudgePill(vrViewRow, "回正视角", ControlX + 446f, 86f, () =>
            {
                Haptics.Click();
                RecenterView();
            }, style);

            // Dynamic Row B: VR 缩放 (shown when Projection != Flat || IsPanoMode)
            vrZoomRow = CreateRowContainer("VR缩放行", 42f);
            RowLabel(vrZoomRow, "VR 缩放", PadX, 5f);
            var zoomMinus = PillButton(vrZoomRow, "-", () => StepVrZoom(-0.05f), style, false, false, 22f);
            zoomMinus.name = "VR缩放-";
            Box((RectTransform)zoomMinus.transform, ControlX, 2f, 72f, 38f);
            zoomReadout = BuildReadoutPill(vrZoomRow, "VR缩放读数", "1.00x", ControlX + 82f, 148f);
            var zoomPlus = PillButton(vrZoomRow, "+", () => StepVrZoom(0.05f), style, false, false, 22f);
            zoomPlus.name = "VR缩放+";
            Box((RectTransform)zoomPlus.transform, ControlX + 240f, 2f, 72f, 38f);
            zoomResetButton = PillButton(vrZoomRow, "1.0x", ResetVrZoom, style, false, false, 16f);
            zoomResetButton.name = "VR缩放复位";
            Box((RectTransform)zoomResetButton.transform, ControlX + 324f, 2f, 100f, 38f);

            // Dynamic Row B2: AI 3D 模式（端侧实时 3D / PC 3D 转换 高质量）
            ai3DRow = CreateRowContainer("AI3D模式行", 42f);
            RowLabel(ai3DRow, "AI 3D", PadX, 5f);
            onDevice3DButton = PillButton(ai3DRow, "端侧 3D · 离线可用", ToggleOnDevice3DFromPopup, style, false, false, 16.5f);
            onDevice3DButton.name = "端侧实时 3D";
            Box((RectTransform)onDevice3DButton.transform, ControlX, 1f, 258f, 40f);
            pcRtx3DButton = PillButton(ai3DRow, "电脑实时 3D", TriggerPcRtx3DFromPopup, style, false, false, 16.5f);
            pcRtx3DButton.name = "PC 3D 转换";
            Box((RectTransform)pcRtx3DButton.transform, ControlX + 274f, 1f, 258f, 40f);

            // Dynamic Row C: 3D 视差 (shown when stereo != 0 or OnDevice3D active)
            disparityRow = CreateRowContainer("3D视差行", 42f);
            RowLabel(disparityRow, "3D 视差", PadX, 5f);
            var dispMinus = PillButton(disparityRow, "-", () => StepDisparity(-0.001f), style, false, false, 22f);
            dispMinus.name = "视差-";
            Box((RectTransform)dispMinus.transform, ControlX, 2f, 72f, 38f);
            disparityReadout = BuildReadoutPill(disparityRow, "视差读数", "+0.00%", ControlX + 82f, 148f);
            var dispPlus = PillButton(disparityRow, "+", () => StepDisparity(0.001f), style, false, false, 22f);
            dispPlus.name = "视差+";
            Box((RectTransform)dispPlus.transform, ControlX + 240f, 2f, 72f, 38f);
            disparityResetButton = PillButton(disparityRow, "复位", ResetDisparity, style, false, false, 16f);
            disparityResetButton.name = "视差复位";
            Box((RectTransform)disparityResetButton.transform, ControlX + 324f, 2f, 100f, 38f);

            // Dynamic Row D: 分段切换 (shown when manager.PartCount > 1)
            partRow = CreateRowContainer("分段切换行", 42f);
            RowLabel(partRow, "分段", PadX, 5f);
            partPillsHost = Rect(partRow, "Part pills");
            Box(partPillsHost, ControlX, 2f, ControlWidth, 38f);

            // Optional divider before view mode row
            bottomDivider = Rect(front, "Bottom divider");
            Box(bottomDivider, PadX, 0f, w - PadX * 2f, 1.5f);
            Surface(bottomDivider, new Color(1f, 1f, 1f, .18f), false, null);

            // Row: 视角切换行 (全景球面 / 平面窗口 / 回正视角)
            viewModeRow = CreateRowContainer("视角切换行", 42f);
            RowLabel(viewModeRow, "视角", PadX, 5f);
            sphereButton = PillButton(viewModeRow, "全景球面", () =>
            {
                Haptics.Click();
                if (manager) manager.PreferFlatPreviewForCurrentFeed = false;
                manager?.SetPanoramicView(true);
                RefreshVisuals();
                PlaceAtAnchor();
            }, style, false, false, 17f);
            sphereButton.name = "全景球面";
            Box((RectTransform)sphereButton.transform, ControlX, 1f, 168f, 40f);

            flatPreviewButton = PillButton(viewModeRow, "平面窗口", () =>
            {
                Haptics.Click();
                if (manager) manager.PreferFlatPreviewForCurrentFeed = true;
                manager?.SetPanoramicView(false);
                RefreshVisuals();
                PlaceAtAnchor();
            }, style, false, false, 17f);
            flatPreviewButton.name = "平面窗口";
            Box((RectTransform)flatPreviewButton.transform, ControlX + 182f, 1f, 168f, 40f);

            recenterButton = PillButton(viewModeRow, "回正视角", () =>
            {
                Haptics.Click();
                RecenterView();
            }, style, false, false, 17f);
            recenterButton.name = "回正视角";
            Box((RectTransform)recenterButton.transform, ControlX + 364f, 1f, 168f, 40f);

            // Bottom hint line
            bottomHint = PanelText(front, "Bottom VR hint", "", 14f, style.muted);
            bottomHint.textWrappingMode = TextWrappingModes.Normal;
            bottomHint.alignment = TextAlignmentOptions.TopLeft;
            Box(bottomHint.rectTransform, PadX, 340f, w - PadX * 2f, 38f);
        }

        RectTransform CreateRowContainer(string name, float height)
        {
            var row = Rect(front, name);
            Box(row, 0f, 0f, PanelWidth, height);
            return row;
        }

        static void RowLabel(RectTransform parent, string text, float x, float y)
        {
            var lbl = PanelText(parent, text + " label", text, 17.5f, new Color(1f, 1f, 1f, .92f));
            lbl.fontStyle = FontStyles.Bold;
            Box(lbl.rectTransform, x, y, 86f, 32f);
        }

        static Button AddVrNudgePill(RectTransform row, string caption, float x, float width, Action onClick, CatalogAppearance style)
        {
            var btn = PillButton(row, caption, onClick, style, false, false, 14.5f);
            btn.name = caption;
            Box((RectTransform)btn.transform, x, 2f, width, 38f);
            return btn;
        }

        static TMP_Text BuildReadoutPill(RectTransform row, string name, string initial, float x, float width)
        {
            var box = Rect(row, name);
            Box(box, x, 2f, width, 38f);
            RoundedSurface(box, new Color(1f, 1f, 1f, .10f), 19f, false);
            var txt = PanelText(box, "Value", initial, 17.5f, Color.white, true);
            txt.fontStyle = FontStyles.Bold;
            Stretch(txt.rectTransform);
            return txt;
        }

        void SelectProjection(Projection projection)
        {
            Haptics.Click();
            if (manager && projection != Projection.Flat) manager.PreferFlatPreviewForCurrentFeed = false;
            manager?.SetManualProjection(projection, enterSphereIfPanorama: true);
            string label = projection == Projection.Equirect360 ? "VR 360° 全景"
                : projection == Projection.Equirect180 ? "VR 180° 半球" : "平面画面";
            feedbackSink?.Invoke("画面投影：" + label);
            RefreshVisuals();
            PlaceAtAnchor();
        }

        void SelectStereo(int layout)
        {
            Haptics.Click();
            manager?.SetManualStereoLayout(layout);
            string label = layout == 1 ? "左右 3D (SBS)" : layout == 2 ? "上下 3D (OU)" : "2D 平面";
            feedbackSink?.Invoke("立体格式：" + label);
            RefreshVisuals();
        }

        void SelectSpeed(float speed, string label)
        {
            Haptics.Click();
            player?.SetPlaybackSpeed(speed, persist: false);
            feedbackSink?.Invoke($"播放倍速：{label}");
            RefreshVisuals();
        }

        void SelectQualityKey(string key, string label, bool available, bool requiresLogin, bool requiresVip)
        {
            Haptics.Click();
            if (!available)
            {
                feedbackSink?.Invoke(requiresLogin
                    ? $"{label} 需要先在设置登录 B站"
                    : requiresVip
                        ? $"{label} 需要 B站大会员"
                        : $"当前片源暂不支持 {label}");
                return;
            }
            string prevKey = player ? player.CurrentQualityKey : "auto";
            player?.SetPreferredQualityKey(key, persist: true);
            bool reloaded = manager != null && manager.ReloadWithPreferredQuality(prevKey);
            feedbackSink?.Invoke(reloaded ? $"正在切换清晰度：{label}" : $"清晰度偏好：{label}");
            RefreshVisuals();
        }

        static string FormatQualityLabel(string key, string rawLabel)
        {
            if (!string.IsNullOrWhiteSpace(rawLabel)) return rawLabel.Trim();
            return MyVulkanSurfacePlugin.NormalizeQualityKey(key) switch
            {
                "auto" => "自动",
                "8k" => "8K",
                "4k" => "4K",
                "2k" => "2K",
                "1080p60" => "1080P60",
                "1080p" => "1080P",
                "720p60" => "720P60",
                "720p" => "720P",
                "480p" => "480P",
                "360p" => "360P",
                _ => string.IsNullOrWhiteSpace(key) ? "自动" : key.Trim().ToUpperInvariant()
            };
        }

        void RebuildQualityPillsIfNeeded()
        {
            if (!qualityPillsHost || cachedStyle == null) return;
            var dynamicList = manager != null ? manager.AvailableQualities : null;
            var entries = new List<(string key, string label, bool available, bool requiresLogin, bool requiresVip)>(7)
            {
                ("auto", "自动", true, false, false)
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "auto" };

            if (dynamicList != null && dynamicList.Count > 0)
            {
                var candidates = new List<(string key, string label, bool available, bool requiresLogin, bool requiresVip)>();
                for (int i = 0; i < dynamicList.Count; i++)
                {
                    var opt = dynamicList[i];
                    if (opt == null) continue;
                    string normKey = MyVulkanSurfacePlugin.NormalizeQualityKey(opt.Key);
                    if (string.IsNullOrEmpty(normKey) || !seen.Add(normKey)) continue;
                    candidates.Add((normKey, FormatQualityLabel(normKey, opt.Label), opt.Available, opt.RequiresLogin, opt.RequiresVip));
                }
                int availableCount = 0;
                for (int i = 0; i < candidates.Count; i++) if (candidates[i].available) availableCount++;
                int unavailableBudget = Math.Max(0, 6 - availableCount);
                for (int i = 0; i < candidates.Count && entries.Count < 7; i++)
                {
                    if (candidates[i].available)
                    {
                        entries.Add(candidates[i]);
                    }
                    else if (unavailableBudget > 0)
                    {
                        entries.Add(candidates[i]);
                        unavailableBudget--;
                    }
                }
            }
            else
            {
                for (int i = 1; i < DefaultQualities.Length; i++)
                {
                    entries.Add((DefaultQualities[i].key, DefaultQualities[i].label, true, false, false));
                }
            }

            var sigSb = new System.Text.StringBuilder();
            for (int i = 0; i < entries.Count; i++)
            {
                if (i > 0) sigSb.Append('|');
                sigSb.Append(entries[i].key).Append(':').Append(entries[i].label)
                     .Append(':').Append(entries[i].available ? '1' : '0')
                     .Append(':').Append(entries[i].requiresLogin ? '1' : '0')
                     .Append(':').Append(entries[i].requiresVip ? '1' : '0');
            }
            string sig = sigSb.ToString();
            if (sig == lastQualitySignature && qualityButtons.Count == entries.Count)
                return;

            lastQualitySignature = sig;
            Clear(qualityPillsHost);
            qualityButtons.Clear();
            qualityKeys.Clear();
            qualityDisplayLabels.Clear();
            qualityAvailabilities.Clear();

            int count = entries.Count;
            float gap = count >= 7 ? 5f : (count >= 6 ? 6f : 10f);
            float pillW = (ControlWidth - gap * (count - 1)) / Math.Max(1, count);
            float fontSize = count >= 7 ? 12.5f : (count >= 6 ? 13.5f : 15.5f);
            for (int i = 0; i < count; i++)
            {
                var entry = entries[i];
                var btn = PillButton(qualityPillsHost, entry.label,
                    () => SelectQualityKey(entry.key, entry.label, entry.available, entry.requiresLogin, entry.requiresVip),
                    cachedStyle, false, false, fontSize);
                btn.name = "清晰度_" + entry.label;
                if (!entry.available)
                {
                    var txt = btn.GetComponentInChildren<TMP_Text>(true);
                    if (txt) txt.color = new Color(1f, 1f, 1f, 0.45f);
                }
                Box((RectTransform)btn.transform, i * (pillW + gap), 0f, pillW, 40f);
                qualityButtons.Add(btn);
                qualityKeys.Add(entry.key);
                qualityDisplayLabels.Add(entry.label);
                qualityAvailabilities.Add(entry.available);
            }
        }

        void NudgeVrView(float yawDeg, float pitchDeg)
        {
            Haptics.Tick();
            var pano = PlayerApp.GetPanoModeController();
            if (pano && player && player.IsPanoMode.Value) pano.NudgeView(yawDeg, pitchDeg);
            else player?.NudgePanorama(yawDeg, pitchDeg);
            feedbackSink?.Invoke("已微调 VR 视角");
        }

        void ResetVrDirection()
        {
            Haptics.Click();
            var pano = PlayerApp.GetPanoModeController();
            if (pano && player && player.IsPanoMode.Value) pano.ResetViewDirection();
            else player?.ResetPanoramaDirection();
            feedbackSink?.Invoke("VR 视角已水平复位");
        }

        void StepVrZoom(float delta)
        {
            if (!player) return;
            Haptics.Tick();
            float target = Mathf.Round((player.PanoZoom + delta) * 100f) / 100f;
            player.SetPanoZoom(target);
            feedbackSink?.Invoke($"VR 缩放 {player.PanoZoom:0.00}x");
            RefreshVisuals();
        }

        void ResetVrZoom()
        {
            if (!player) return;
            Haptics.Click();
            player.SetPanoZoom(1f);
            feedbackSink?.Invoke("VR 缩放已恢复 1.00x");
            RefreshVisuals();
        }

        void ToggleOnDevice3DFromPopup()
        {
            if (!manager) return;
            Haptics.Click();
            bool turningOn = !manager.IsOnDevice3DActive;
            bool warming = manager.IsOnDevice3DWarming;
            if (manager.SetOnDevice3DEnabled(turningOn))
                feedbackSink?.Invoke(turningOn ? "正在开启端侧 3D · 点击取消" : warming ? "已取消端侧 3D" : "已关闭端侧 3D，切回 2D");
            else if (turningOn && manager.IsOnDevice3DBlockedByResolution)
                feedbackSink?.Invoke(manager.ExplainDepthUnavailableReason());
            RefreshVisuals();
        }

        void TriggerPcRtx3DFromPopup()
        {
            if (!manager) return;
            Haptics.Click();
            if (!manager.CanUsePcRtx3DForCurrentFeed)
            {
                feedbackSink?.Invoke("未连接 PC 3D 转换");
                return;
            }
            var live = manager.CurrentLiveCache;
            string switchFeedback = live?.Full == true ? "正在切换至缓存 3D…" : "正在切换至电脑实时 3D…";
            if (manager.RequestPcRtx3D() && restartAction == null)
                feedbackSink?.Invoke(manager.IsSwitching ? switchFeedback : manager.ConversionMessage);
            RefreshVisuals();
        }

        void StepDisparity(float delta)
        {
            if (!player) return;
            Haptics.Tick();
            if (manager && manager.IsOnDevice3DActive && player.OnDeviceDepth)
            {
                float step = delta > 0f ? 0.002f : -0.002f;
                float targetStr = Mathf.Round((player.OnDeviceDepth.StereoStrength + step) * 1000f) / 1000f;
                player.OnDeviceDepth.SetStereoStrength(targetStr, persist: true);
                feedbackSink?.Invoke($"端侧 3D 强度 {player.OnDeviceDepth.StereoStrength * 100f:0.00}%");
                RefreshVisuals();
                return;
            }
            float minDisp = player.IsPanoMode.Value ? MyVulkanSurfacePlugin.PanoDisparityMin : -0.015f;
            float maxDisp = player.IsPanoMode.Value ? MyVulkanSurfacePlugin.PanoDisparityMax : 0.035f;
            float target = Mathf.Clamp(Mathf.Round((player.PanoDisparity + delta) * 2000f) / 2000f, minDisp, maxDisp);
            player.SetPanoDisparity(target);
            feedbackSink?.Invoke($"3D 视差 {player.PanoDisparity * 100f:+0.00;-0.00;+0.00}%");
            RefreshVisuals();
        }

        void ResetDisparity()
        {
            if (!player) return;
            Haptics.Click();
            if (manager && manager.IsOnDevice3DActive && player.OnDeviceDepth)
            {
                player.OnDeviceDepth.ResetStereoStrength(persist: true);
                feedbackSink?.Invoke($"端侧 3D 强度已复位 ({player.OnDeviceDepth.StereoStrength * 100f:0.00}%)");
                RefreshVisuals();
                return;
            }
            player.SetPanoDisparity(0f);
            feedbackSink?.Invoke("3D 视差已复位");
            RefreshVisuals();
        }

        void RecenterView()
        {
            var pano = PlayerApp.GetPanoModeController();
            if (pano && player && player.IsPanoMode.Value)
            {
                pano.RecenterPanorama();
                feedbackSink?.Invoke("已回正全景视角");
                return;
            }
            var placer = FindFirstObjectByType<PlaceOnStart>(FindObjectsInactive.Include);
            if (placer) placer.RepositionPanel();
            else if (Application.platform == RuntimePlatform.Android && OVRManager.display != null)
                OVRManager.display.RecenterPose();
            feedbackSink?.Invoke("已回正视角");
        }

        void OnQualityChanged(QualityTier _) => RefreshVisuals();

        public void Open(Transform customAnchor = null, bool placeAbove = false)
        {
            if (host == null) return;
            RefreshVisuals();
            host.Open(this, player, customAnchor, placeAbove);
        }

        internal void ConfirmRestart(Action action)
        {
            if (!IsOpen) Open();
            restartAction = action;
            restartDialog.SetAsLastSibling();
            restartDialog.gameObject.SetActive(true);
        }

        internal void DismissRestart()
        {
            if (restartAction != null) Close();
        }

        public void Close()
        {
            restartAction = null;
            if (restartDialog) restartDialog.gameObject.SetActive(false);
            host?.Close(this);
        }

        public void Toggle(Transform customAnchor = null, bool placeAbove = false)
        {
            if (IsOpen) Close();
            else Open(customAnchor, placeAbove);
        }

        void LateUpdate()
        {
            if (IsOpen) host.PlaceAtAnchor(player);
        }

        void PlaceAtAnchor() => host?.PlaceAtAnchor(player);

        void RebuildPartPillsIfNeeded(int partCount, int activeIndex, bool keepWindow = false)
        {
            if (!partPillsHost || cachedStyle == null) return;
            var labels = manager != null ? manager.PartLabels : null;
            const int windowSize = 4;
            int clampedActive = partCount > 0 ? Mathf.Clamp(activeIndex, 0, partCount - 1) : -1;
            int maxStart = Mathf.Max(0, partCount - windowSize);
            if (!keepWindow && (partCount != lastPartCount || activeIndex != lastPartIndex))
            {
                if (clampedActive < partWindowStart || clampedActive >= partWindowStart + windowSize)
                    partWindowStart = Mathf.Clamp(clampedActive - 1, 0, maxStart);
            }
            partWindowStart = Mathf.Clamp(partWindowStart, 0, maxStart);
            string allLabels = labels != null && labels.Count > 0 ? string.Join("|", labels) : "";
            string sig = $"{partCount}:{activeIndex}:{partWindowStart}:{allLabels}";
            if (partCount == lastPartCount && activeIndex == lastPartIndex && sig == lastPartSignature)
                return;
            lastPartCount = partCount;
            lastPartIndex = activeIndex;
            lastPartSignature = sig;

            Clear(partPillsHost);
            partButtons.Clear();
            if (partCount <= 1) return;

            const int maxDirectPills = 5;
            if (partCount <= maxDirectPills)
            {
                float gap = 8f;
                float pillW = (ControlWidth - gap * (partCount - 1)) / partCount;
                for (int i = 0; i < partCount; i++)
                {
                    int targetIdx = i;
                    string caption = (labels != null && i < labels.Count && !string.IsNullOrEmpty(labels[i]))
                        ? labels[i] : $"Part {i + 1}";
                    var btn = PillButton(partPillsHost, caption, () => SwitchToPart(targetIdx), cachedStyle, i == activeIndex, false, 15f);
                    btn.name = "Part_" + (i + 1);
                    Box((RectTransform)btn.transform, i * (pillW + gap), 0f, pillW, 38f);
                    partButtons.Add(btn);
                }
                return;
            }

            // Windowed switcher: ◀ / ▶ page the visible pill window without forcing intermediate decoder reloads.
            const float arrowW = 44f, gapW = 8f;
            int start = partWindowStart;
            var prev = PillButton(partPillsHost, "◀", () =>
            {
                Haptics.Tick();
                partWindowStart = Mathf.Max(0, partWindowStart - windowSize);
                RebuildPartPillsIfNeeded(partCount, activeIndex, keepWindow: true);
            }, cachedStyle, false, false, 15f);
            prev.name = "Part_Prev";
            prev.interactable = start > 0;
            Box((RectTransform)prev.transform, 0f, 0f, arrowW, 38f);

            float middleAvail = ControlWidth - (arrowW + gapW) * 2f;
            float itemW = (middleAvail - gapW * (windowSize - 1)) / windowSize;
            for (int k = 0; k < windowSize && start + k < partCount; k++)
            {
                int targetIdx = start + k;
                string caption = (labels != null && targetIdx < labels.Count && !string.IsNullOrEmpty(labels[targetIdx]))
                    ? labels[targetIdx] : $"Part {targetIdx + 1}";
                var btn = PillButton(partPillsHost, caption, () => SwitchToPart(targetIdx), cachedStyle, targetIdx == clampedActive, false, 14.5f);
                btn.name = "Part_" + (targetIdx + 1);
                Box((RectTransform)btn.transform, arrowW + gapW + k * (itemW + gapW), 0f, itemW, 38f);
                partButtons.Add(btn);
            }

            var next = PillButton(partPillsHost, "▶", () =>
            {
                Haptics.Tick();
                partWindowStart = Mathf.Min(maxStart, partWindowStart + windowSize);
                RebuildPartPillsIfNeeded(partCount, activeIndex, keepWindow: true);
            }, cachedStyle, false, false, 15f);
            next.name = "Part_Next";
            next.interactable = start + windowSize < partCount;
            Box((RectTransform)next.transform, ControlWidth - arrowW, 0f, arrowW, 38f);
        }

        void SwitchToPart(int index)
        {
            if (!manager) return;
            Haptics.Click();
            if (manager.SwitchPart(index))
            {
                feedbackSink?.Invoke($"切换至分段 {index + 1}/{manager.PartCount}");
                RefreshVisuals();
            }
        }

        void UpdateDynamicLayout(bool showVr, bool showAi3D, bool showDisparity, bool showParts)
        {
            float y = 202f;
            const float rowStep = 50f;
            bool anyExtra = false;

            if (vrViewRow)
            {
                vrViewRow.gameObject.SetActive(showVr);
                if (showVr) { Box(vrViewRow, 0f, y, PanelWidth, 42f); y += rowStep; anyExtra = true; }
            }
            if (vrZoomRow)
            {
                vrZoomRow.gameObject.SetActive(showVr);
                if (showVr) { Box(vrZoomRow, 0f, y, PanelWidth, 42f); y += rowStep; anyExtra = true; }
            }
            if (ai3DRow)
            {
                ai3DRow.gameObject.SetActive(showAi3D);
                if (showAi3D) { Box(ai3DRow, 0f, y, PanelWidth, 42f); y += rowStep; anyExtra = true; }
            }
            if (disparityRow)
            {
                disparityRow.gameObject.SetActive(showDisparity);
                if (showDisparity) { Box(disparityRow, 0f, y, PanelWidth, 42f); y += rowStep; anyExtra = true; }
            }
            if (partRow)
                partRow.gameObject.SetActive(false);
            if (bottomDivider)
            {
                bottomDivider.gameObject.SetActive(anyExtra);
                if (anyExtra)
                {
                    Box(bottomDivider, PadX, y + 2f, PanelWidth - PadX * 2f, 1.5f);
                    y += 14f;
                }
            }
            if (viewModeRow)
            {
                Box(viewModeRow, 0f, y, PanelWidth, 42f);
                y += 50f;
            }
            if (bottomHint)
            {
                float hintHeight = showVr ? 38f : 24f;
                Box(bottomHint.rectTransform, PadX, y, PanelWidth - PadX * 2f, hintHeight);
                y += hintHeight + 14f;
            }

            float targetHeight = Mathf.Max(288f, y);
            if (!Mathf.Approximately(currentPanelSize.y, targetHeight))
            {
                currentPanelSize = new Vector2(PanelWidth, targetHeight);
                host?.SetSize(currentPanelSize);
                if (IsOpen) PlaceAtAnchor();
            }
        }

        public void RefreshVisuals()
        {
            if (!player || !front) return;
            int proj = (int)player.Projection;
            int sourceStereo = player.StereoLayout;
            int displayStereo = manager ? manager.CurrentDisplayStereoLayout : player.StereoLayout;
            string qualityKey = MyVulkanSurfacePlugin.NormalizeQualityKey(player.CurrentQualityKey);
            bool inPano = player.IsPanoMode.Value;
            bool onDeviceActive = manager && manager.IsOnDevice3DActive;
            bool showAi3D = manager && manager.OrdinaryFlat;
            bool showDisparity = displayStereo != 0 || onDeviceActive;
            int partCount = manager ? manager.PartCount : 0;
            bool showParts = partCount > 1;

            RebuildQualityPillsIfNeeded();

            if (headingText) headingText.text = inPano ? "VR 空间与立体调节" : "空间与立体格式";

            for (int i = 0; i < projectionButtons.Length; i++)
                if (projectionButtons[i]) SetPillSelected(projectionButtons[i], i == proj);
            for (int i = 0; i < stereoButtons.Length; i++)
                if (stereoButtons[i]) SetPillSelected(stereoButtons[i], !onDeviceActive && i == sourceStereo);
            bool rtxOnline = manager && manager.CanUsePcRtx3DForCurrentFeed;
            bool rtxActive = manager && manager.CurrentDisplayMode == PlaybackDisplayMode.PcRtx3D;
            bool showRtxButton = rtxOnline || rtxActive;
            if (onDevice3DButton)
            {
                SetPillSelected(onDevice3DButton, onDeviceActive);
                onDevice3DButton.interactable = onDeviceActive || (manager && manager.CanUseOnDevice3DForCurrentFeed);
                Box((RectTransform)onDevice3DButton.transform, ControlX, 1f, showRtxButton ? 258f : ControlWidth, 40f);
                var devTxt = onDevice3DButton.GetComponentInChildren<TMP_Text>(true);
                if (devTxt) devTxt.text = onDeviceActive ? "端侧 3D · 播放中"
                    : (manager && manager.IsOnDevice3DBlockedByResolution) ? "8K 暂不支持端侧 3D"
                    : "端侧 3D · 离线可用";
            }
            if (pcRtx3DButton)
            {
                pcRtx3DButton.gameObject.SetActive(showRtxButton);
                if (showRtxButton)
                {
                    Box((RectTransform)pcRtx3DButton.transform, ControlX + 274f, 1f, 258f, 40f);
                    SetPillSelected(pcRtx3DButton, rtxActive);
                    pcRtx3DButton.interactable = rtxOnline && !rtxActive;
                    var txt = pcRtx3DButton.GetComponentInChildren<TMP_Text>(true);
                    if (txt)
                    {
                        var live = manager.CurrentLiveCache;
                        txt.color = Color.white;
                        txt.text = rtxActive
                            ? (manager.IsPcRealtimePlayback ? "电脑实时 3D 播放中" : "缓存 3D 播放中")
                            : live?.Full == true ? "切换至缓存 3D"
                            : (player.SecondaryReady || live?.Realtime == true) ? "切换至电脑实时 3D"
                            : manager.IsConverting ? "查看电脑 3D 进度" : "开启电脑实时 3D";
                    }
                }
            }
            string activePrefLabel = FormatQualityLabel(qualityKey, "");
            for (int i = 0; i < qualityButtons.Count && i < qualityKeys.Count; i++)
            {
                bool available = i >= qualityAvailabilities.Count || qualityAvailabilities[i];
                bool selected = available && string.Equals(qualityKeys[i], qualityKey, StringComparison.OrdinalIgnoreCase);
                if (selected && i < qualityDisplayLabels.Count) activePrefLabel = qualityDisplayLabels[i];
                if (qualityButtons[i])
                {
                    SetPillSelected(qualityButtons[i], selected);
                    if (!available)
                    {
                        var txt = qualityButtons[i].GetComponentInChildren<TMP_Text>(true);
                        if (txt) txt.color = new Color(1f, 1f, 1f, 0.45f);
                    }
                }
            }

            float curSpeed = player.PlaybackSpeed > 0.01f ? player.PlaybackSpeed : 1.0f;
            for (int i = 0; i < speedButtons.Length; i++)
                if (speedButtons[i]) SetPillSelected(speedButtons[i], Mathf.Abs(curSpeed - SpeedChoices[i]) < 0.03f);

            if (zoomReadout) zoomReadout.text = $"{player.PanoZoom:0.00}x";
            if (zoomResetButton) zoomResetButton.interactable = Mathf.Abs(player.PanoZoom - 1f) > 0.005f;

            if (disparityReadout)
            {
                if (onDeviceActive && player.OnDeviceDepth)
                {
                    disparityReadout.text = $"{player.OnDeviceDepth.StereoStrength * 100f:0.00}%";
                }
                else
                {
                    float pct = player.PanoDisparity * 100f;
                    disparityReadout.text = Mathf.Abs(pct) < 0.005f ? "+0.00%" : $"{pct:+0.00;-0.00}%";
                }
            }
            if (disparityResetButton)
            {
                disparityResetButton.interactable = (onDeviceActive && player.OnDeviceDepth)
                    ? Mathf.Abs(player.OnDeviceDepth.StereoStrength - OnDeviceDepthController.DefaultStereoStrength) > 0.0002f
                    : Mathf.Abs(player.PanoDisparity) > 0.0001f;
            }

            if (showParts) RebuildPartPillsIfNeeded(partCount, manager.CurrentPartIndex);
            else if (lastPartCount > 1) RebuildPartPillsIfNeeded(0, -1);

            if (sphereButton) SetPillSelected(sphereButton, inPano);
            if (flatPreviewButton) SetPillSelected(flatPreviewButton, !inPano);
            if (recenterButton) recenterButton.interactable = true;

            if (qualityHint)
            {
                int currentP = player.HighestResolutionP.Value;
                string activeQuality = manager?.ActiveSourceDescriptor?.ActiveQuality;
                string liveTier = !string.IsNullOrWhiteSpace(activeQuality)
                    ? $"当前流 {FormatQualityLabel(activeQuality, "")}"
                    : (currentP > 0 ? $"当前流 {currentP}P" : "正在探测流规格");
                qualityHint.text = string.Equals(qualityKey, "auto", StringComparison.OrdinalIgnoreCase)
                    ? $"已选自动清晰度 · {liveTier}"
                    : $"已选 {activePrefLabel} · {liveTier}（在线 2D 流即时生效）";
            }

            if (bottomHint)
            {
                bottomHint.text = inPano
                    ? "VR 模式：拖底部细条或按住握把旋转视角 · 扳机+摇杆缩放 · 长按 B/Y 回正 · 纯黑无透视"
                    : player.Projection != Projection.Flat
                        ? "平面预览模式：点击画面下方「进入 3D 世界」即可进入沉浸球幕"
                        : showAi3D
                            ? (onDeviceActive ? "当前：端侧 3D（头显本地推理，离线可用）"
                                : rtxActive ? (manager.IsPcRealtimePlayback
                                    ? "当前：电脑实时 3D（边转边看，支持拖动，完成后自动转为缓存 3D）"
                                    : "当前：缓存 3D（电脑完整离线缓存，拖动零等待）")
                                : rtxOnline ? "可选端侧 3D（离线可用），或开启电脑实时 3D / 缓存 3D"
                                : "端侧 3D · 头显本地离线可用")
                            : "原生 3D 立体模式：可微调视差或校准片源左右/上下分屏";
            }

            UpdateDynamicLayout(inPano, showAi3D, showDisparity, showParts);
        }

        void OnDestroy()
        {
            if (player)
            {
                player.FormatChanged -= RefreshVisuals;
                player.QualityChanged -= OnQualityChanged;
                player.SpeedChanged -= RefreshVisuals;
                player.OnDevice3DStateChanged -= RefreshVisuals;
            }
            if (manager) manager.PartsChanged -= RefreshVisuals;
            host?.Dispose();
        }
    }
}
