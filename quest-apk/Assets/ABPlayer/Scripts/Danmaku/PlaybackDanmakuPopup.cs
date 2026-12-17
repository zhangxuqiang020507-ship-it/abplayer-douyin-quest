using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Floating frosted-glass Danmaku settings popover
    /// (Toggle + loaded count, Display Style DualWing / Z-floated Overlay, Rows/Area, Opacity, Speed,
    /// Font Size, Block Top/Bottom/Color, Smart Shield Weight) using FloatingOverlayHost (Underlay -5,
    /// OverlayCaptureLayers.PlaybackPopover, mutually exclusive with Format/Tone/Subtitle/Parts).
    /// </summary>
    public sealed class PlaybackDanmakuPopup : MonoBehaviour
    {
        static readonly Vector2 PanelSize = new(680f, 574f);
        static readonly string[] DualWingLaneLabels = { "3 行", "5 行", "8 行" };
        static readonly string[] OverlayAreaLabels = { "1/4 屏", "半屏", "全屏" };
        static readonly string[] OpacityLabels = { "低", "中", "高" };
        static readonly string[] SpeedLabels = { "慢", "适中", "快" };
        static readonly string[] SizeLabels = { "小", "中", "大" };
        static readonly string[] ShieldLabels = { "关闭", "适中", "严格" };

        TopBarPanelView topBar;
        DanmakuController controller;
        MyVulkanSurfacePlugin player;
        FloatingOverlayHost host;
        RectTransform front;

        Button toggleButton, dualWingModeButton, overlayModeButton;
        TMP_Text toggleLabel, countReadout, statusHint, laneRowLabel, speedRowLabel;
        readonly Button[] laneButtons = new Button[3];
        readonly TMP_Text[] laneButtonLabels = new TMP_Text[3];
        readonly Button[] opacityButtons = new Button[3];
        readonly Button[] speedButtons = new Button[3];
        readonly Button[] sizeButtons = new Button[3];
        Button blockTopButton, blockBottomButton, blockColorButton;
        readonly Button[] shieldButtons = new Button[3];
        bool lastStereoHint;
        bool lastPanoHint;

        public bool IsOpen => host != null && host.IsOpen;
        public bool IsHovered => host != null && host.IsHovered;
        public RectTransform Front => front;
        public BoxCollider HitCollider => host?.HitCollider;

        internal void Initialize(CatalogAppearance style, Transform sharedUiParent,
            TopBarPanelView owner, DanmakuController danmakuController)
        {
            topBar = owner;
            controller = danmakuController;
            player = MyVulkanSurfacePlugin.Instance;
            var resolvedStyle = style ? style : CatalogAppearance.Active;

            host = new FloatingOverlayHost(
                "Danmaku popup root", "Danmaku popup",
                PanelSize, PanelSize,
                sortingOrderOffset: 23,
                captureLayer: OverlayCaptureLayers.PlaybackPopover,
                style: resolvedStyle,
                sharedUiParent: sharedUiParent,
                owner: topBar);
            front = host.Front;

            BuildBody(resolvedStyle);
            if (controller) controller.Changed += RefreshVisuals;
            RefreshVisuals();
        }

        void BuildBody(CatalogAppearance style)
        {
            const float padX = 28f, controlX = 128f;
            float w = PanelSize.x;

            var heading = PanelText(front, "Danmaku heading", "弹幕设置", 22f, style.ink);
            heading.font = style.cardTemplate.Title.font;
            heading.fontStyle = FontStyles.Bold;
            Box(heading.rectTransform, padX, 20f, 240f, 34f);

            var closeBtn = PillButton(front, "× 关闭", () => { Haptics.Click(); Close(); }, style, false, false, 16.5f);
            closeBtn.name = "关闭";
            Box((RectTransform)closeBtn.transform, w - padX - 96f, 18f, 96f, 36f);

            var divider = Rect(front, "Header divider");
            Box(divider, padX, 64f, w - padX * 2f, 1.5f);
            Surface(divider, new Color(1f, 1f, 1f, .22f), false, null);

            // Row 1: Toggle + Loaded count
            float y = 80f;
            RowLabel(front, "弹幕开关", padX, y + 4f);
            toggleButton = PillButton(front, "弹幕已开", () => { Haptics.Click(); controller?.SetEnabled(!controller.Enabled); }, style, true, false, 16.5f);
            toggleButton.name = "弹幕开关";
            toggleLabel = toggleButton.GetComponentInChildren<TMP_Text>(true);
            Box((RectTransform)toggleButton.transform, controlX, y, 132f, 38f);

            countReadout = PanelText(front, "Danmaku count", "", 15.5f, style.muted);
            Box(countReadout.rectTransform, controlX + 146f, y + 5f, w - padX - (controlX + 146f), 28f);

            // Row 2: Display style (双翼弹幕 / 常规弹幕)
            y = 134f;
            RowLabel(front, "显示样式", padX, y + 4f);
            dualWingModeButton = PillButton(front, "双翼弹幕", () => { Haptics.Click(); controller?.SetDisplayMode(DanmakuDisplayMode.DualWing); }, style, false, false, 16.5f);
            dualWingModeButton.name = "弹幕样式_双翼";
            Box((RectTransform)dualWingModeButton.transform, controlX, y, 255f, 38f);

            overlayModeButton = PillButton(front, "常规弹幕", () => { Haptics.Click(); controller?.SetDisplayMode(DanmakuDisplayMode.Overlay); }, style, false, false, 16.5f);
            overlayModeButton.name = "弹幕样式_常规";
            Box((RectTransform)overlayModeButton.transform, controlX + 267f, y, 255f, 38f);

            // Row 3: Dual-wing rows per side (3 / 5 / 8) OR Overlay display area (1/4 屏 / 半屏 / 全屏)
            y = 188f;
            laneRowLabel = RowLabel(front, "每侧行数", padX, y + 4f);
            for (int i = 0; i < DualWingLaneLabels.Length; i++)
            {
                int lanes = DanmakuController.LaneChoices[i];
                var btn = PillButton(front, DualWingLaneLabels[i], () => { Haptics.Click(); controller?.SetLaneCount(lanes); }, style, false, false, 16.5f);
                btn.name = "弹幕行数_" + lanes;
                Box((RectTransform)btn.transform, controlX + i * 178f, y, 166f, 38f);
                laneButtons[i] = btn;
                laneButtonLabels[i] = btn.GetComponentInChildren<TMP_Text>(true);
            }

            // Row 4: Opacity (低 / 中 / 高)
            y = 242f;
            RowLabel(front, "不透明度", padX, y + 4f);
            for (int i = 0; i < OpacityLabels.Length; i++)
            {
                int tier = i;
                var btn = PillButton(front, OpacityLabels[i], () => { Haptics.Click(); controller?.SetOpacityTier(tier); }, style, false, false, 16.5f);
                btn.name = "弹幕透明度_" + OpacityLabels[i];
                Box((RectTransform)btn.transform, controlX + i * 178f, y, 166f, 38f);
                opacityButtons[i] = btn;
            }

            // Row 5: Refresh cadence / scroll speed (慢 / 适中 / 快)
            y = 296f;
            speedRowLabel = RowLabel(front, "刷新节奏", padX, y + 4f);
            for (int i = 0; i < SpeedLabels.Length; i++)
            {
                int tier = i;
                var btn = PillButton(front, SpeedLabels[i], () => { Haptics.Click(); controller?.SetSpeedTier(tier); }, style, false, false, 16.5f);
                btn.name = "弹幕速度_" + SpeedLabels[i];
                Box((RectTransform)btn.transform, controlX + i * 178f, y, 166f, 38f);
                speedButtons[i] = btn;
            }

            // Row 6: Font size (小 / 中 / 大)
            y = 350f;
            RowLabel(front, "字号", padX, y + 4f);
            for (int i = 0; i < SizeLabels.Length; i++)
            {
                int tier = i;
                var btn = PillButton(front, SizeLabels[i], () => { Haptics.Click(); controller?.SetFontSizeTier(tier); }, style, false, false, 16.5f);
                btn.name = "弹幕字号_" + SizeLabels[i];
                Box((RectTransform)btn.transform, controlX + i * 178f, y, 166f, 38f);
                sizeButtons[i] = btn;
            }

            // Row 7: Type filters (屏蔽顶部 / 屏蔽底部 / 屏蔽彩色)
            y = 404f;
            RowLabel(front, "屏蔽类型", padX, y + 4f);
            blockTopButton = PillButton(front, "屏蔽顶部", () => { Haptics.Click(); controller?.SetBlockTop(!controller.BlockTop); }, style, false, false, 16f);
            blockTopButton.name = "屏蔽顶部";
            Box((RectTransform)blockTopButton.transform, controlX, y, 166f, 38f);

            blockBottomButton = PillButton(front, "屏蔽底部", () => { Haptics.Click(); controller?.SetBlockBottom(!controller.BlockBottom); }, style, false, false, 16f);
            blockBottomButton.name = "屏蔽底部";
            Box((RectTransform)blockBottomButton.transform, controlX + 178f, y, 166f, 38f);

            blockColorButton = PillButton(front, "屏蔽彩色", () => { Haptics.Click(); controller?.SetBlockColor(!controller.BlockColor); }, style, false, false, 16f);
            blockColorButton.name = "屏蔽彩色";
            Box((RectTransform)blockColorButton.transform, controlX + 356f, y, 166f, 38f);

            // Row 8: Smart cloud shield weight (关闭 / 适中 / 严格)
            y = 458f;
            RowLabel(front, "云屏蔽", padX, y + 4f);
            for (int i = 0; i < ShieldLabels.Length; i++)
            {
                int weight = DanmakuController.ShieldWeightValues[i];
                var btn = PillButton(front, ShieldLabels[i], () => { Haptics.Click(); controller?.SetSmartShieldWeight(weight); }, style, false, false, 16f);
                btn.name = "云屏蔽_" + ShieldLabels[i];
                Box((RectTransform)btn.transform, controlX + i * 178f, y, 166f, 38f);
                shieldButtons[i] = btn;
            }

            // Bottom divider + spatial note
            var bottomDivider = Rect(front, "Bottom divider");
            Box(bottomDivider, padX, 512f, w - padX * 2f, 1.5f);
            Surface(bottomDivider, new Color(1f, 1f, 1f, .16f), false, null);

            statusHint = PanelText(front, "Danmaku hint", "", 15f, new Color(1f, 1f, 1f, .86f));
            Box(statusHint.rectTransform, padX, 524f, w - padX * 2f, 34f);
        }

        static TMP_Text RowLabel(RectTransform parent, string text, float x, float y)
        {
            var lbl = PanelText(parent, text + " label", text, 17f, new Color(1f, 1f, 1f, .92f));
            lbl.fontStyle = FontStyles.Bold;
            Box(lbl.rectTransform, x, y, 92f, 30f);
            return lbl;
        }

        public void Open(Transform customAnchor = null, bool placeAbove = false)
        {
            if (host == null) return;
            RefreshVisuals();
            host.Open(this, player, customAnchor, placeAbove);
        }

        public void Close() => host?.Close(this);

        void LateUpdate()
        {
            if (!IsOpen) return;
            host.PlaceAtAnchor(player);
            if (controller)
            {
                bool stereoNow = controller.IsStereoVideoActive;
                bool panoNow = player && player.IsPanoMode.Value;
                if (stereoNow != lastStereoHint || panoNow != lastPanoHint)
                    RefreshVisuals();
            }
        }

        void RefreshVisuals()
        {
            if (!controller) return;
            bool isOverlay = controller.IsOverlayMode;
            SetPillSelected(toggleButton, controller.Enabled);
            if (toggleLabel) toggleLabel.text = controller.Enabled ? "弹幕已开" : "弹幕已关";

            SetPillSelected(dualWingModeButton, !isOverlay);
            SetPillSelected(overlayModeButton, isOverlay);

            if (laneRowLabel) laneRowLabel.text = isOverlay ? "显示区域" : "每侧行数";
            if (speedRowLabel) speedRowLabel.text = isOverlay ? "滚动速度" : "刷新节奏";

            if (countReadout)
            {
                if (!controller.IsSupportedFeed)
                    countReadout.text = "当前片源不支持弹幕";
                else if (controller.IsClosed)
                    countReadout.text = "UP主已关闭弹幕";
                else if (controller.LoadedCount > 0)
                    countReadout.text = $"已加载 {controller.LoadedCount} 条" + (controller.IsLoading ? " · 预载中…" : "");
                else if (controller.IsLoading)
                    countReadout.text = "正在拉取弹幕…";
                else
                    countReadout.text = controller.Enabled ? "暂无弹幕" : "已关闭";
            }

            var activeLaneLabels = isOverlay ? OverlayAreaLabels : DualWingLaneLabels;
            for (int i = 0; i < laneButtons.Length; i++)
            {
                SetPillSelected(laneButtons[i], controller.LaneCount == DanmakuController.LaneChoices[i]);
                if (laneButtonLabels[i]) laneButtonLabels[i].text = activeLaneLabels[i];
            }
            for (int i = 0; i < opacityButtons.Length; i++)
                SetPillSelected(opacityButtons[i], controller.OpacityTier == i);
            for (int i = 0; i < speedButtons.Length; i++)
                SetPillSelected(speedButtons[i], controller.SpeedTier == i);
            for (int i = 0; i < sizeButtons.Length; i++)
                SetPillSelected(sizeButtons[i], controller.FontSizeTier == i);

            SetPillSelected(blockTopButton, controller.BlockTop);
            SetPillSelected(blockBottomButton, controller.BlockBottom);
            SetPillSelected(blockColorButton, controller.BlockColor);

            int activeShieldTier = controller.SmartShieldWeight >= 5 ? 2 : (controller.SmartShieldWeight >= 2 ? 1 : 0);
            for (int i = 0; i < shieldButtons.Length; i++)
                SetPillSelected(shieldButtons[i], activeShieldTier == i);

            bool inPano = player && player.IsPanoMode.Value;
            bool inStereo = controller.IsStereoVideoActive;
            lastPanoHint = inPano;
            lastStereoHint = inStereo;
            if (statusHint)
            {
                if (isOverlay)
                {
                    statusHint.text = inPano
                        ? "全景常规弹幕：前方弧面横向滚动与顶底固定，懒惰跟随视野"
                        : (inStereo
                            ? "常规弹幕（3D前浮）：已前浮至立体画面前方并按视锥对齐屏宽"
                            : "常规弹幕：横向滚动与顶底固定，微浮于画面前方不遮挡 UI");
                }
                else
                {
                    statusHint.text = inPano
                        ? "全景模式：弹幕列于视野两侧弧翼，空闲自动呼吸消隐"
                        : "直播间式双翼弹幕：贴近屏幕左右外侧自下而上浮现，空闲自动消隐";
                }
            }
        }

        void OnDestroy()
        {
            if (controller) controller.Changed -= RefreshVisuals;
            host?.Dispose();
        }
    }
}
