using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;

namespace ABPlayer
{
    public class BrightnessController : UnityEngine.MonoBehaviour
    {
        public UnityEngine.UI.Slider brightnessSlider;
        public UnityEngine.UI.Button brightnessButton;
        public UnityEngine.UI.Button topBarBackButton;
        public UnityEngine.GameObject[] elementsToHide;
        public UnityEngine.UI.Image brightnessIcon;
        public UnityEngine.RectTransform topBarBackGround;
        public UnityEngine.BoxCollider topbarBoxCollider;
        public UnityEngine.UI.Button backButton;
        public bool brightnessMode;
        public UnityEngine.Light directionalLight;
        public float maxLightIntensity = 1f;

        public const string BRIGHTNESS_PREFS_KEY = "ABPlayer.EnvironmentBrightness";
        public const float DEFAULT_BRIGHTNESS = 0.4f;
        public const float BrightnessModeTopBarWidth = 600f;
        public const float StandardTopBarWidth = 950f;
        public const float BrightnessModeColliderWidth = .96f;
        public const float ExpandedColliderWidth = 1.8f;

        public event Action<bool> OnBrightnessModeChanged;

        private ABPlayer.ViewModel _viewModel;
        private ABPlayer.UIController _uiController;
        private Coroutine _widthAnimationCoroutine;
        private double saveAt = -1;
        private float pendingBrightness;
        private float _currentBrightness = DEFAULT_BRIGHTNESS;
        private UnityEngine.UI.Button _immersiveRelightButton;
        private UnityEngine.UI.Button _featherModeButton;
        private TMP_Text _featherModeLabel;
        private UnityEngine.UI.Button _featherLink3DButton;
        private TMP_Text _featherLink3DLabel;
        private TMP_Text _brightnessFeedbackLabel;
        private float _brightnessFeedbackUntil;
        private bool _sliderLayoutAdjusted;

        public UnityEngine.UI.Button ImmersiveRelightButton => _immersiveRelightButton;
        public UnityEngine.UI.Button FeatherModeButton => _featherModeButton;
        public UnityEngine.UI.Button FeatherLink3DButton => _featherLink3DButton;

        private void Start()
        {
            if (maxLightIntensity <= 0f) maxLightIntensity = 1f;
            if (brightnessButton != null)
            {
                brightnessButton.onClick.RemoveListener(ToggleBrightnessMode);
                brightnessButton.onClick.AddListener(ToggleBrightnessMode);
            }
            if (brightnessSlider != null)
            {
                brightnessSlider.onValueChanged.RemoveListener(OnBrightnessSliderValueChanged);
                brightnessSlider.onValueChanged.AddListener(OnBrightnessSliderValueChanged);
            }
            if (backButton != null)
            {
                backButton.onClick.RemoveListener(OnBackButtonClick);
                backButton.onClick.AddListener(OnBackButtonClick);
            }

            _viewModel = ABPlayer.PlayerApp.GetViewModel();
            _uiController = ABPlayer.PlayerApp.GetUIController();

            Relighted.OnImmersiveRelightModeChanged -= OnImmersiveRelightModeChanged;
            Relighted.OnImmersiveRelightModeChanged += OnImmersiveRelightModeChanged;
            Relighted.OnOutwardFeatherModeChanged -= OnOutwardFeatherModeChanged;
            Relighted.OnOutwardFeatherModeChanged += OnOutwardFeatherModeChanged;
            Relighted.OnFeatherLink3DChanged -= OnFeatherLink3DChanged;
            Relighted.OnFeatherLink3DChanged += OnFeatherLink3DChanged;
            FixedVenueAdapter.SeatChanged -= RefreshFeatherControlsVisual;
            FixedVenueAdapter.SeatChanged += RefreshFeatherControlsVisual;

            LoadBrightness();
            EnsureImmersiveRelightToggle();
            ApplyCurrentTopBarWidth();
            ApplyCurrentColliderWidth();
        }

        public void OnBackButtonClick()
        {
            if (brightnessSlider != null && brightnessSlider.gameObject.activeSelf)
            {
                ToggleBrightnessMode();
            }
        }

        public void ToggleBrightnessMode()
        {
            brightnessMode = !brightnessMode;
            EnsureImmersiveRelightToggle();

            if (brightnessSlider != null)
                brightnessSlider.gameObject.SetActive(brightnessMode);
            if (backButton != null)
                backButton.gameObject.SetActive(brightnessMode);
            if (_immersiveRelightButton != null)
            {
                _immersiveRelightButton.gameObject.SetActive(brightnessMode);
                RefreshImmersiveRelightVisual();
            }
            if (_featherModeButton != null)
            {
                _featherModeButton.gameObject.SetActive(brightnessMode);
                RefreshFeatherModeVisual();
            }
            if (_featherLink3DButton != null)
            {
                _featherLink3DButton.gameObject.SetActive(brightnessMode);
                RefreshFeatherLink3DVisual();
            }
            if (!brightnessMode && _brightnessFeedbackLabel != null)
            {
                _brightnessFeedbackUntil = 0f;
                _brightnessFeedbackLabel.gameObject.SetActive(false);
            }
            if (!brightnessMode)
                CatalogHomeView.Instance?.Presentation?.ShowBrightnessStatus(false);

            if (topBarBackButton != null)
            {
                bool isFeed = _viewModel?.CurrentView.Value?.IsFeedStream == true;
                bool showTopBack = !brightnessMode && (_viewModel == null || _viewModel.NavigationDepth >= 1 || isFeed);
                topBarBackButton.gameObject.SetActive(showTopBack);
            }

            if (elementsToHide != null)
            {
                for (int i = 0; i < elementsToHide.Length; i++)
                {
                    if (elementsToHide[i] != null)
                        elementsToHide[i].SetActive(!brightnessMode);
                }
            }

            float targetWidth = brightnessMode ? BrightnessModeTopBarWidth : GetExpandedTopBarWidth();
            StartWidthAnimation(targetWidth);
            ApplyCurrentColliderWidth();

            if (_uiController != null && _uiController.isImmersiveUIMode)
            {
                _uiController.ExitImmersiveUIMode();
            }

            OnBrightnessModeChanged?.Invoke(brightnessMode);
            if (!brightnessMode)
                FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include)?.RefreshHoverState();
        }

        public float GetExpandedTopBarWidth() => StandardTopBarWidth;

        public void ApplyCurrentTopBarWidth()
        {
            if (topBarBackGround == null) return;
            if (ABPlayer.CatalogHomeView.Instance?.Presentation?.DrivesBarSize == true) return;
            float w = brightnessMode ? BrightnessModeTopBarWidth : GetExpandedTopBarWidth();
            Vector2 sd = topBarBackGround.sizeDelta;
            sd.x = w;
            topBarBackGround.sizeDelta = sd;
        }

        public void ApplyCurrentColliderWidth()
        {
            if (topbarBoxCollider == null) return;
            if (ABPlayer.CatalogHomeView.Instance?.Presentation != null) return;
            topbarBoxCollider.size = new Vector3(brightnessMode ? BrightnessModeColliderWidth : ExpandedColliderWidth,
                topBarBackGround.rect.height*topBarBackGround.localScale.y,.00001f);
        }

        private void StartWidthAnimation(float targetWidth)
        {
            if (_widthAnimationCoroutine != null)
                StopCoroutine(_widthAnimationCoroutine);
            _widthAnimationCoroutine = StartCoroutine(AnimateSliderWidth(targetWidth));
        }

        private System.Collections.IEnumerator AnimateSliderWidth(float targetWidth)
        {
            if (topBarBackGround == null) { _widthAnimationCoroutine = null; yield break; }
            float startW = topBarBackGround.sizeDelta.x;
            float duration = .2f;
            float elapsed = 0f;
            while (elapsed < duration)
            {
                if(ABPlayer.CatalogHomeView.Instance?.Presentation?.DrivesBarSize==true)
                {
                    _widthAnimationCoroutine = null;
                    yield break;
                }
                elapsed += Time.unscaledDeltaTime;
                float t = Mathf.Clamp01(elapsed / duration);
                Vector2 sd = topBarBackGround.sizeDelta;
                sd.x = Mathf.Lerp(startW, targetWidth, t);
                topBarBackGround.sizeDelta = sd;
                yield return null;
            }
            Vector2 finalSd = topBarBackGround.sizeDelta;
            finalSd.x = targetWidth;
            topBarBackGround.sizeDelta = finalSd;
            _widthAnimationCoroutine = null;
        }

        public void OnBrightnessSliderValueChanged(float value)
        {
            ApplyBrightness(value);
            pendingBrightness = value;
            saveAt = Time.realtimeSinceStartupAsDouble + .35;
        }

        private void ApplyBrightness(float value)
        {
            _currentBrightness = value;
            Relighted.SetExternalIntensity(value);
            bool immersive = Relighted.GetImmersiveRelightMode();
            float visualLevel = immersive ? Mathf.Lerp(0.45f, 1f, Mathf.Clamp01(value)) : value;
            SetBrightnessIconAlpha(visualLevel);
            if (directionalLight != null)
            {
                directionalLight.intensity = maxLightIntensity * visualLevel;
            }
        }

        private void EnsureImmersiveRelightToggle()
        {
            if (_immersiveRelightButton != null || brightnessSlider == null) return;
            var style = ABPlayer.CatalogAppearance.Active;
            var parent = brightnessSlider.transform.parent;
            if (style == null || parent == null) return;

            if (!_sliderLayoutAdjusted && brightnessSlider.transform is RectTransform sliderRt)
            {
                // BrightnessModeTopBarWidth = 600px (0.96m collider at 0.0016 scale); back button ends at -542px.
                // Slider is 182px wide (455 * 0.4, spanning [-530, -348]), followed on the right by:
                // "羽化:原版/外扩" ([-336, -234]), "羽化随3D" ([-226, -130]), and "沉浸染光" ([-122, -14]).
                sliderRt.sizeDelta = new Vector2(455f, sliderRt.sizeDelta.y);
                sliderRt.anchoredPosition = new Vector2(-439f, sliderRt.anchoredPosition.y);
                _sliderLayoutAdjusted = true;
            }

            var featherBtn = ABPlayer.CatalogWidgets.PillButton(
                parent, "羽化:原版", ToggleOutwardFeatherMode, style,
                Relighted.GetOutwardFeatherMode(), false, 14.5f);
            featherBtn.name = "羽化模式";
            var featherRt = (RectTransform)featherBtn.transform;
            featherRt.localScale = Vector3.one;
            featherRt.anchorMin = featherRt.anchorMax = new Vector2(1f, 0.5f);
            featherRt.pivot = new Vector2(1f, 0.5f);
            featherRt.anchoredPosition = new Vector2(-234f, 0f);
            featherRt.sizeDelta = new Vector2(102f, 36f);
            _featherModeLabel = featherBtn.GetComponentInChildren<TMP_Text>(true);
            featherBtn.gameObject.SetActive(brightnessMode);
            _featherModeButton = featherBtn;
            RefreshFeatherModeVisual();

            var link3DBtn = ABPlayer.CatalogWidgets.PillButton(
                parent, "羽化随3D", ToggleFeatherLink3D, style,
                Relighted.GetFeatherLink3D(), false, 14.5f);
            link3DBtn.name = "羽化联动3D";
            var link3DRt = (RectTransform)link3DBtn.transform;
            link3DRt.localScale = Vector3.one;
            link3DRt.anchorMin = link3DRt.anchorMax = new Vector2(1f, 0.5f);
            link3DRt.pivot = new Vector2(1f, 0.5f);
            link3DRt.anchoredPosition = new Vector2(-130f, 0f);
            link3DRt.sizeDelta = new Vector2(96f, 36f);
            _featherLink3DLabel = link3DBtn.GetComponentInChildren<TMP_Text>(true);
            link3DBtn.gameObject.SetActive(brightnessMode);
            _featherLink3DButton = link3DBtn;
            RefreshFeatherLink3DVisual();

            var btn = ABPlayer.CatalogWidgets.PillButton(
                parent, "沉浸染光", ToggleImmersiveRelightMode, style,
                Relighted.GetImmersiveRelightMode(), false, 14.5f);
            btn.name = "沉浸染光";
            var rt = (RectTransform)btn.transform;
            rt.localScale = Vector3.one;
            rt.anchorMin = rt.anchorMax = new Vector2(1f, 0.5f);
            rt.pivot = new Vector2(1f, 0.5f);
            rt.anchoredPosition = new Vector2(-14f, 0f);
            rt.sizeDelta = new Vector2(108f, 36f);

            var label = btn.GetComponentInChildren<TMP_Text>(true);
            var relightTex = Resources.Load<Texture2D>("RelightIcon");
            if (relightTex != null)
            {
                var iconRt = ABPlayer.CatalogWidgets.Rect(rt, "Icon");
                iconRt.anchorMin = iconRt.anchorMax = new Vector2(0f, 0.5f);
                iconRt.pivot = new Vector2(0.5f, 0.5f);
                iconRt.anchoredPosition = new Vector2(20f, 0f);
                iconRt.sizeDelta = new Vector2(17f, 17f);
                var iconImg = iconRt.gameObject.AddComponent<RawImage>();
                iconImg.texture = relightTex;
                iconImg.color = Color.white;
                iconImg.raycastTarget = false;
                if (label != null)
                {
                    label.rectTransform.offsetMin = new Vector2(31f, 0f);
                    label.rectTransform.offsetMax = new Vector2(-8f, 0f);
                }
                if (btn.TryGetComponent<ABPlayer.PillVisual>(out var pill))
                    pill.BindIcon(iconImg);
            }

            btn.gameObject.SetActive(brightnessMode);
            _immersiveRelightButton = btn;
            RefreshImmersiveRelightVisual();
        }

        public void ToggleOutwardFeatherMode()
        {
            if (FixedVenueAdapter.IsSeated) return;
            bool next = !Relighted.GetOutwardFeatherMode();
            Relighted.SetOutwardFeatherMode(next, persist: true);
            ABPlayer.Haptics.Click();
            ShowBrightnessFeedback(next ? "羽化对比：均值外扩（不扩画面）" : "羽化对比：原版（移植初期）", 1.5f);
        }

        private void RefreshFeatherControlsVisual()
        {
            RefreshFeatherModeVisual();
            RefreshFeatherLink3DVisual();
        }

        public void ToggleFeatherLink3D()
        {
            if (FixedVenueAdapter.IsSeated) return;
            bool next = !Relighted.GetFeatherLink3D();
            Relighted.SetFeatherLink3D(next, persist: true);
            ABPlayer.Haptics.Click();
            ShowBrightnessFeedback(next
                ? "羽化随 3D：开（仅 3D 启用羽化，2D 保留干净圆角）"
                : "羽化随 3D：关（2D / 3D 均保持羽化）", 1.8f);
        }

        private void ShowBrightnessFeedback(string message, float seconds)
        {
            var home = CatalogHomeView.Instance;
            if (home && home.IsPhotoOpen)
            {
                home.ShowPhotoFeedback(message, seconds);
                return;
            }
            if (brightnessMode && topBarBackGround != null)
            {
                var style = ABPlayer.CatalogAppearance.Active;
                float statusH = style ? style.playerStatusHeight : 26f;
                float baseH = (home && home.Presentation && home.Presentation.BrightnessBarHeight > 0f)
                    ? home.Presentation.BrightnessBarHeight
                    : topBarBackGround.sizeDelta.y;
                if (_brightnessFeedbackLabel == null)
                {
                    float fontSize = style ? style.playerCaptionSize : 15f;
                    Color ink = style ? style.ink : Color.white;
                    _brightnessFeedbackLabel = ABPlayer.CatalogWidgets.PanelText(
                        topBarBackGround, "BrightnessFeedback", "", fontSize, ink, true);
                    _brightnessFeedbackLabel.raycastTarget = false;
                }
                var rt = _brightnessFeedbackLabel.rectTransform;
                rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 1f);
                rt.anchoredPosition = new Vector2(0f, -(baseH - 4f));
                rt.sizeDelta = new Vector2(BrightnessModeTopBarWidth - 32f, statusH);
                bool show = !string.IsNullOrEmpty(message);
                _brightnessFeedbackLabel.text = message ?? "";
                _brightnessFeedbackLabel.gameObject.SetActive(show);
                _brightnessFeedbackUntil = show ? (Time.unscaledTime + Mathf.Max(0.4f, seconds)) : 0f;
                home?.Presentation?.ShowBrightnessStatus(show);
                return;
            }
            var topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            topBar?.ShowFeedback(message, seconds);
        }

        private void OnFeatherLink3DChanged(bool enabled)
        {
            RefreshFeatherLink3DVisual();
        }

        private void RefreshFeatherLink3DVisual()
        {
            bool linked = Relighted.GetFeatherLink3D();
            if (_featherLink3DLabel != null)
                _featherLink3DLabel.text = "羽化随3D";
            if (_featherLink3DButton != null)
            {
                _featherLink3DButton.interactable = !FixedVenueAdapter.IsSeated;
                ABPlayer.CatalogWidgets.SetPillSelected(_featherLink3DButton, linked && !FixedVenueAdapter.IsSeated);
            }
        }

        private void OnOutwardFeatherModeChanged(bool enabled)
        {
            RefreshFeatherModeVisual();
        }

        private void RefreshFeatherModeVisual()
        {
            bool outward = Relighted.GetOutwardFeatherMode();
            if (_featherModeLabel != null)
                _featherModeLabel.text = FixedVenueAdapter.IsSeated ? "固定银幕" : outward ? "羽化:外扩" : "羽化:原版";
            if (_featherModeButton != null)
            {
                _featherModeButton.interactable = !FixedVenueAdapter.IsSeated;
                ABPlayer.CatalogWidgets.SetPillSelected(_featherModeButton, outward && !FixedVenueAdapter.IsSeated);
            }
        }

        public void ToggleImmersiveRelightMode()
        {
            bool next = !Relighted.GetImmersiveRelightMode();
            Relighted.SetImmersiveRelightMode(next, persist: true);
            ABPlayer.Haptics.Click();
        }

        private void OnImmersiveRelightModeChanged(bool enabled)
        {
            RefreshImmersiveRelightVisual();
            ApplyBrightness(_currentBrightness);
        }

        private void RefreshImmersiveRelightVisual()
        {
            if (_immersiveRelightButton != null)
                ABPlayer.CatalogWidgets.SetPillSelected(_immersiveRelightButton, Relighted.GetImmersiveRelightMode());
        }

        public void SetBrightnessIconAlpha(float value)
        {
            if (brightnessIcon == null) return;
            Color c = brightnessIcon.color;
            c.a = Mathf.Clamp01(value);
            brightnessIcon.color = c;
        }

        public void LoadBrightness()
        {
            float val = PlayerPrefs.GetFloat(BRIGHTNESS_PREFS_KEY, DEFAULT_BRIGHTNESS);
            bool immersiveRelight = PlayerPrefs.GetInt(Relighted.IMMERSIVE_RELIGHT_PREFS_KEY, 0) != 0;
            bool outwardFeather = PlayerPrefs.GetInt(Relighted.OUTWARD_FEATHER_PREFS_KEY, 0) != 0;
            bool featherLink3D = PlayerPrefs.GetInt(Relighted.FEATHER_LINK_3D_PREFS_KEY, 0) != 0;
            Relighted.SetImmersiveRelightMode(immersiveRelight, persist: false);
            Relighted.SetOutwardFeatherMode(outwardFeather, persist: false);
            Relighted.SetFeatherLink3D(featherLink3D, persist: false);
            if (brightnessSlider != null)
            {
                brightnessSlider.SetValueWithoutNotify(val);
            }
            ApplyBrightness(val);
            RefreshImmersiveRelightVisual();
            RefreshFeatherControlsVisual();
        }

        private void Update()
        {
            if (saveAt >= 0 && Time.realtimeSinceStartupAsDouble >= saveAt) FlushBrightness();
            if (_brightnessFeedbackLabel != null && _brightnessFeedbackLabel.gameObject.activeSelf &&
                Time.unscaledTime >= _brightnessFeedbackUntil)
            {
                _brightnessFeedbackLabel.gameObject.SetActive(false);
                CatalogHomeView.Instance?.Presentation?.ShowBrightnessStatus(false);
            }
        }

        private void FlushBrightness()
        {
            if (saveAt >= 0) SaveBrightness(pendingBrightness);
        }

        private void OnEnable()
        {
            RefreshImmersiveRelightVisual();
            RefreshFeatherControlsVisual();
        }

        private void OnDisable() => FlushBrightness();
        private void OnApplicationPause(bool paused) { if (paused) FlushBrightness(); }

        private void OnDestroy()
        {
            FlushBrightness();
            Relighted.OnImmersiveRelightModeChanged -= OnImmersiveRelightModeChanged;
            Relighted.OnOutwardFeatherModeChanged -= OnOutwardFeatherModeChanged;
            Relighted.OnFeatherLink3DChanged -= OnFeatherLink3DChanged;
            FixedVenueAdapter.SeatChanged -= RefreshFeatherControlsVisual;
            if (brightnessSlider) brightnessSlider.onValueChanged.RemoveListener(OnBrightnessSliderValueChanged);
            if (brightnessButton) brightnessButton.onClick.RemoveListener(ToggleBrightnessMode);
            if (backButton) backButton.onClick.RemoveListener(OnBackButtonClick);
        }

        public void SaveBrightness(float value)
        {
            saveAt = -1;
            PlayerPrefs.SetFloat(BRIGHTNESS_PREFS_KEY, value);
            PlayerPrefs.Save();
        }
    }
}
