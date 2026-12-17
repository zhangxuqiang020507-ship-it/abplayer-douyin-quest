using System;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;
namespace ABPlayer
{
    public class TopBarPanelView : UnityEngine.MonoBehaviour
    {
        public UnityEngine.UI.Button TopBarBackButton;
        public UnityEngine.UI.Button TopBarLikeButton;
        public UnityEngine.UI.RawImage TopBarCreatorAvatar;
        public TMPro.TextMeshProUGUI TopBarCreatorName;
        public TMPro.TextMeshProUGUI TopBarTittle;
        public UnityEngine.Sprite LikeSprite;
        public UnityEngine.Sprite DislikeSprite;
        public UnityEngine.Texture DefaultCreatorAvator;
        public UnityEngine.GameObject TopBarPanel;
        public UnityEngine.UI.Button MoreButton;
        public UnityEngine.CanvasGroup topbarCanvasGroup;
        public Oculus.Interaction.InteractableUnityEventWrapper topbarInteractable;
        public Oculus.Interaction.InteractableUnityEventWrapper titleInteractable;
        public UnityEngine.UI.Image TopBarLikeButtonImage;
        public VideoProgressController videoProgressController;
        public BrightnessController brightnessController;

        private IDisposable _feedSub;
        private IDisposable _viewSub;
        PlaybackToolbar toolbar;
        internal bool Adjusting => toolbar?.AdjustingTone==true || toolbar?.AdjustingFormat==true || toolbar?.AdjustingSubtitle==true || toolbar?.AdjustingDanmaku==true || toolbar?.AdjustingParts==true || (brightnessController && brightnessController.brightnessMode);
        public PlaybackTonePopup TonePopup => toolbar?.TonePopup;
        public PlaybackFormatPopup FormatPopup => toolbar?.FormatPopup;
        public PlaybackSubtitlePopup SubtitlePopup => toolbar?.SubtitlePopup;
        public SubtitleController SubtitleController => toolbar?.SubtitleController;
        public PlaybackDanmakuPopup DanmakuPopup => toolbar?.DanmakuPopup;
        public DanmakuController DanmakuController => toolbar?.DanmakuController;
        public PlaybackPartsPopup PartsPopup => toolbar?.PartsPopup;
        internal void ToggleFormatPopup(Transform customAnchor = null, bool placeAbove = false) =>
            toolbar?.SetFormatMenu(!(toolbar?.AdjustingFormat == true), customAnchor, placeAbove);
        internal void CloseFormatPopup() => toolbar?.SetFormatMenu(false);
        internal void ToggleTonePopup(Transform customAnchor = null, bool placeAbove = false) =>
            toolbar?.SetToneMenu(!(toolbar?.AdjustingTone == true), customAnchor, placeAbove);
        internal void CloseTonePopup() => toolbar?.SetToneMenu(false);
        internal void ToggleSubtitlePopup(Transform customAnchor = null, bool placeAbove = false) =>
            toolbar?.SetSubtitleMenu(!(toolbar?.AdjustingSubtitle == true), customAnchor, placeAbove);
        internal void CloseSubtitlePopup() => toolbar?.SetSubtitleMenu(false);
        internal void ToggleDanmakuPopup(Transform customAnchor = null, bool placeAbove = false) =>
            toolbar?.SetDanmakuMenu(!(toolbar?.AdjustingDanmaku == true), customAnchor, placeAbove);
        internal void CloseDanmakuPopup() => toolbar?.SetDanmakuMenu(false);
        internal void TogglePartsPopup(Transform customAnchor = null, bool placeAbove = false) =>
            toolbar?.SetPartsMenu(!(toolbar?.AdjustingParts == true), customAnchor, placeAbove);
        internal void ClosePartsPopup() => toolbar?.SetPartsMenu(false);
        internal void ShowFeedback(string message, float seconds = 2.4f)
        {
            var home = CatalogHomeView.Instance;
            if (home && home.IsPhotoOpen)
            {
                home.ShowPhotoFeedback(message, seconds);
                return;
            }
            if (toolbar != null)
            {
                toolbar.ShowFeedback(message, seconds);
                return;
            }
            var pano = PlayerApp.GetPanoModeController();
            if (pano && MyVulkanSurfacePlugin.Instance && MyVulkanSurfacePlugin.Instance.IsPanoMode.Value)
                pano.ShowToast(message, seconds);
        }

        internal void RefreshToolbar()
        {
            if (CatalogHomeView.Instance?.IsPhotoOpen == true)
            {
                CatalogHomeView.Instance.RefreshPhotoToolbar();
                return;
            }
            if (TopBarPanel && TopBarPanel.activeInHierarchy) toolbar?.Refresh();
        }

        void Update()
        {
            if (CatalogHomeView.Instance?.IsPhotoOpen == true) return;
            if(TopBarPanel && TopBarPanel.activeInHierarchy) toolbar?.Refresh();
        }

        bool barHovered, titleHovered;
        Coroutine pendingHide;
        void OnEnable()
        {
            if (topbarInteractable)
            {
                topbarInteractable.WhenHover.AddListener(HoverBar);
                topbarInteractable.WhenUnhover.AddListener(LeaveBar);
            }
            if (titleInteractable)
            {
                titleInteractable.WhenHover.AddListener(HoverTitle);
                titleInteractable.WhenUnhover.AddListener(LeaveTitle);
            }
        }
        void OnDisable()
        {
            if (topbarInteractable)
            {
                topbarInteractable.WhenHover.RemoveListener(HoverBar);
                topbarInteractable.WhenUnhover.RemoveListener(LeaveBar);
            }
            if (titleInteractable)
            {
                titleInteractable.WhenHover.RemoveListener(HoverTitle);
                titleInteractable.WhenUnhover.RemoveListener(LeaveTitle);
            }
            if (pendingHide != null) StopCoroutine(pendingHide);
            pendingHide = null;
            barHovered = titleHovered = false;
        }
        void HoverBar() { barHovered = true; RefreshHover(); }
        void LeaveBar() { barHovered = false; RefreshHover(); }
        void HoverTitle() { titleHovered = true; RefreshHover(); }
        void LeaveTitle() { titleHovered = false; RefreshHover(); }
        internal bool IsBarHovered => barHovered || titleHovered;
        internal void RefreshHoverState() => RefreshHover();
        bool SliderBusy => videoProgressController &&
            (videoProgressController.hoveringOnVideoProgressSlider || videoProgressController.isDraggingSlider);
        bool PhotoFeedbackBusy => CatalogHomeView.Instance?.IsPhotoFeedbackPeeking == true;
        void RefreshHover()
        {
            if (!isActiveAndEnabled) return;
            if (pendingHide != null) StopCoroutine(pendingHide);
            pendingHide = null;
            if (barHovered || titleHovered || SliderBusy || PhotoFeedbackBusy || (toolbar != null && toolbar.IsPopupHoveredOrOpen))
                PlayerApp.GetUIController()?.PeekTopbar(true);
            else pendingHide = StartCoroutine(HideAfterLeave());
        }
        System.Collections.IEnumerator HideAfterLeave()
        {
            yield return new WaitForSecondsRealtime(.1f);
            pendingHide = null;
            if (!barHovered && !titleHovered && !SliderBusy && !PhotoFeedbackBusy && !(toolbar != null && toolbar.IsPopupHoveredOrOpen))
                PlayerApp.GetUIController()?.PeekTopbar(false);
        }

        private void Start()
        {
            if (TopBarBackButton != null)
            {
                TopBarBackButton.onClick.RemoveListener(OnBackButtonClick);
                TopBarBackButton.onClick.AddListener(OnBackButtonClick);
            }
            toolbar = new PlaybackToolbar(this, CatalogHomeView.Instance);

            var am = PlayerApp.GetAppModel();
            if (am != null)
            {
                _feedSub = am.CurrentFeed.Subscribe(UpdateFeedInfo);
            }

            var vm = PlayerApp.GetViewModel();
            if (vm != null)
            {
                _viewSub = vm.CurrentView.Subscribe(OnViewChanged);
            }
        }

        private void OnDestroy()
        {
            _feedSub?.Dispose();
            _viewSub?.Dispose();
            toolbar?.Dispose();
        }

        private void OnViewChanged(ViewModel.PlayerView view)
        {
            if (view == null) return;
            bool isFeed = view.IsFeedStream;
            if (!isFeed)
            {
                toolbar?.SetToneMenu(false);
                toolbar?.SetFormatMenu(false);
                toolbar?.SetSubtitleMenu(false);
                toolbar?.SetDanmakuMenu(false);
                toolbar?.SetPartsMenu(false);
            }
            if (TopBarBackButton != null)
            {
                var vm = PlayerApp.GetViewModel();
                bool showBack = vm == null || vm.NavigationDepth >= 1 || isFeed;
                if (brightnessController == null || !brightnessController.brightnessMode)
                {
                    TopBarBackButton.gameObject.SetActive(showBack);
                }
            }
        }

        public void OnBackButtonClick()
        {
            if (CloseAdjustment()) return;
            var vm = PlayerApp.GetViewModel();
            if (vm != null)
            {
                vm.NavigateBack();
            }
        }

        internal bool CloseAdjustment()
        {
            if (EnvironmentDockButton.Instance?.ClosePopup() == true) return true;
            if (toolbar?.AdjustingParts==true) { toolbar.SetPartsMenu(false); return true; }
            if (toolbar?.AdjustingDanmaku==true) { toolbar.SetDanmakuMenu(false); return true; }
            if (toolbar?.AdjustingSubtitle==true) { toolbar.SetSubtitleMenu(false); return true; }
            if (toolbar?.AdjustingFormat==true) { toolbar.SetFormatMenu(false); return true; }
            if (toolbar?.AdjustingTone==true) { toolbar.SetToneMenu(false); return true; }
            if (brightnessController && brightnessController.brightnessMode) { brightnessController.ToggleBrightnessMode(); return true; }
            return false;
        }

        internal void CloseAllAdjustments()
        {
            EnvironmentDockButton.Instance?.ClosePopup();
            if (toolbar?.AdjustingParts == true) toolbar.SetPartsMenu(false);
            if (toolbar?.AdjustingDanmaku == true) toolbar.SetDanmakuMenu(false);
            if (toolbar?.AdjustingSubtitle == true) toolbar.SetSubtitleMenu(false);
            if (toolbar?.AdjustingFormat == true) toolbar.SetFormatMenu(false);
            if (toolbar?.AdjustingTone == true) toolbar.SetToneMenu(false);
            if (brightnessController && brightnessController.brightnessMode) brightnessController.ToggleBrightnessMode();
        }

        internal void CloseFlatOnlyAdjustments()
        {
            if (brightnessController && brightnessController.brightnessMode) brightnessController.ToggleBrightnessMode();
        }

        /// <summary>
        /// Computes non-overlapping horizontal insets for the top-bar title/subtitle block and the
        /// right-anchored hover tooltip capsule so tooltip text can never collide with title text or avatar.
        /// When available space is smaller than minTipWidth, tipWidth is returned as 0 (suppress tooltip).
        /// </summary>
        public static void ComputeTitleAndTooltipLayout(
            float barWidth, float titleStart, float baseTitleRight, float tipRight,
            bool tipActive, float preferredTipTextWidth,
            out float tipWidth, out float effectiveTitleRight, out bool showTitleText)
        {
            const float minTipWidth = 64f;
            const float maxTipWidthCap = 164f;
            const float tipHorizontalPadding = 24f;
            const float gapBeforeTip = 10f;
            const float minVisibleTitleWidth = 72f;
            float maxRightBound = Mathf.Max(0f, barWidth - titleStart);
            float clampedBaseRight = Mathf.Clamp(baseTitleRight, 0f, maxRightBound);
            float spaceForTip = Mathf.Max(0f, barWidth - titleStart - tipRight);
            if (!tipActive || spaceForTip < minTipWidth)
            {
                tipWidth = 0f;
                effectiveTitleRight = clampedBaseRight;
                showTitleText = (barWidth - titleStart - clampedBaseRight) >= 16f;
                return;
            }
            float maxTipAllowed = Mathf.Min(maxTipWidthCap, spaceForTip);
            tipWidth = Mathf.Clamp(Mathf.Ceil(Mathf.Max(0f, preferredTipTextWidth)) + tipHorizontalPadding, minTipWidth, maxTipAllowed);
            effectiveTitleRight = Mathf.Clamp(Mathf.Max(clampedBaseRight, tipRight + tipWidth + gapBeforeTip), 0f, maxRightBound);
            float availableTitleWidth = barWidth - titleStart - effectiveTitleRight;
            showTitleText = availableTitleWidth >= minVisibleTitleWidth;
        }

        public void UpdateFeedInfo(ABPlayer.Models.Feed feed)
        {
            toolbar?.BindFeed(feed);
            if (feed == null) return;

            if (videoProgressController != null)
            {
                long durMs = (long)(feed.GetEffectiveDurationSeconds() * 1000f);
                if (durMs > 0)
                {
                    videoProgressController.SetTotalDuration(durMs);
                }
            }
        }

        public void RefreshFeedMetadata(ABPlayer.Models.Feed feed)
        {
            if (feed == null) return;
            toolbar?.RefreshFeedMetadata(feed);
            if (videoProgressController != null)
            {
                long durMs = (long)(feed.GetEffectiveDurationSeconds() * 1000f);
                if (durMs > 0)
                    videoProgressController.SetTotalDuration(durMs);
            }
        }

    }
}
