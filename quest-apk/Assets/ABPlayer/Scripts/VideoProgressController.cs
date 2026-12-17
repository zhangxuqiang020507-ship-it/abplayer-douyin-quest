using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Networking;
using UnityEngine.Events;
using TMPro;

namespace ABPlayer
{
    public class VideoProgressController : UnityEngine.MonoBehaviour
    {
        public class VideoPauseState
        {
        }

        public UnityEngine.UI.Slider videoProgressSlider;
        public UnityEngine.RectTransform videoProgressSliderCanvas;
        public UnityEngine.CanvasGroup videoProgressSliderCanvasGroup;
        public UnityEngine.BoxCollider videoProgressSliderBoxCollider;
        public UnityEngine.Transform videoProgressSliderTransform;
        public Oculus.Interaction.InteractableUnityEventWrapper videoProgressSliderInteractable;
        public TMPro.TextMeshProUGUI playbackTime;
        public UnityEngine.CanvasGroup playbackTimeCanvasGroup;
        public UnityEngine.UI.Button playButton;
        public UnityEngine.Sprite play_fill;
        public UnityEngine.Sprite pause_fill;
        public UnityEngine.UI.Image playButtonImage;
        public float targetProgress;
        public long totalDurationOfCurrentVideo;
        public UnityEngine.UI.Image FillImage;
        public UnityEngine.UI.Image BackgroundImage;
        public BrightnessController brightnessController;
        public UnityEngine.GameObject handle;
        public bool hoveringOnVideoProgressSlider;

        [System.NonSerialized] public bool isDraggingSlider;
        private MyVulkanSurfacePlugin _vulkanPlugin;
        private IDisposable _playStatusSub;
        readonly Tween timeFade = new();
        float smoothVelocity;
        float lastCapFeedbackAt = -10f;
        TMP_Text elapsedClock, durationClock;
        RawImage scrubPreview;
        UnityWebRequest previewRequest;
        string dragTrack, loadedSheet, requestedSheet;
        (string Url, string Bvid, long Cid) previewSource;
        BilibiliClient.VideoShots shots;
        Coroutine shotLookup;
        float nextPreviewAt, previewRequestedAt, lastPointerMoveAt, lastStaleAbortAt = -10f;
        long previewMs = -1, loadedPreviewMs = -1, lastScrubMs = -1;
        bool wasSliderHidden;
        float smoothedProgress;
        bool hasSmoothedProgress;
        internal bool ShowingScrubPreview => scrubPreview && scrubPreview.enabled && scrubPreview.texture;

        internal void BindToolbarClocks(TMP_Text elapsed, TMP_Text duration)
        {
            elapsedClock = elapsed;
            durationClock = duration;
            playbackTimeCanvasGroup.gameObject.SetActive(false);
            DisplayTime(_vulkanPlugin ? _vulkanPlugin.PositionMs : 0);
        }

        internal void PlaceInToolbar(RectTransform shell, float inset, float row)
        {
            var host = videoProgressSliderTransform;
            var center = host.parent.InverseTransformPoint(shell.TransformPoint(new Vector3(shell.rect.center.x,shell.rect.yMax-row)));
            center.z = host.localPosition.z;
            host.localPosition = center;
            var slider = (RectTransform)videoProgressSlider.transform;
            var span = shell.TransformVector(Vector3.right * (shell.rect.width-2*inset));
            float width = slider.InverseTransformVector(span).magnitude;
            slider.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal,width);
            BackgroundImage.rectTransform.parent.GetComponent<RectTransform>().SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal,width);
            videoProgressSlider.fillRect.parent.GetComponent<RectTransform>().SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal,width);
            videoProgressSliderCanvas.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal,videoProgressSliderCanvas.InverseTransformVector(span).magnitude);
            var hit=videoProgressSliderBoxCollider;
            hit.size = new Vector3(hit.transform.InverseTransformVector(span).magnitude,hit.size.y,hit.size.z);
        }

        bool IsSliderVisuallyHidden()
        {
            if (isDraggingSlider || hoveringOnVideoProgressSlider) return false;
            if (videoProgressSliderCanvasGroup && videoProgressSliderCanvasGroup.alpha <= 0.001f) return true;
            var topBar = ResolveTopBar();
            return topBar && topBar.topbarCanvasGroup && topBar.topbarCanvasGroup.alpha <= 0.001f;
        }

        void Update()
        {
            if (isDraggingSlider)
            {
                if (!_vulkanPlugin || dragTrack != _vulkanPlugin.CurrentTrackId) CancelSliderInteraction();
                else if (previewSource != default) UpdateScrubPreview();
                if (videoProgressSlider)
                {
                    smoothedProgress = videoProgressSlider.value;
                    hasSmoothedProgress = true;
                }
                return;
            }
            if (videoProgressSlider)
            {
                bool hidden = IsSliderVisuallyHidden();
                if (hidden)
                {
                    // Skip 90Hz UGUI layout/mesh rebuilds while the bar is hidden; snap cleanly once visible.
                    wasSliderHidden = true;
                    smoothVelocity = 0f;
                    return;
                }
                if (wasSliderHidden)
                {
                    wasSliderHidden = false;
                    smoothVelocity = 0f;
                    smoothedProgress = targetProgress;
                    hasSmoothedProgress = true;
                    if (Mathf.Abs(videoProgressSlider.value - targetProgress) > 0.00001f)
                        videoProgressSlider.SetValueWithoutNotify(targetProgress);
                    return;
                }
                if (!hasSmoothedProgress)
                {
                    smoothedProgress = videoProgressSlider.value;
                    hasSmoothedProgress = true;
                }
                float diffToTarget = Mathf.Abs(smoothedProgress - targetProgress);
                if (diffToTarget > 0.00001f)
                {
                    if (diffToTarget <= 0.0005f)
                    {
                        smoothedProgress = targetProgress;
                        smoothVelocity = 0f;
                    }
                    else
                    {
                        smoothedProgress = Mathf.SmoothDamp(smoothedProgress, targetProgress, ref smoothVelocity, .2f);
                        if (Mathf.Abs(smoothedProgress - targetProgress) <= 0.0005f)
                        {
                            smoothedProgress = targetProgress;
                            smoothVelocity = 0f;
                        }
                    }
                }
                float shownDiff = Mathf.Abs(smoothedProgress - videoProgressSlider.value);
                bool hitFinal = Mathf.Abs(smoothedProgress - targetProgress) <= 0.00001f && shownDiff > 0.00001f;
                if (shownDiff >= 0.0006f || hitFinal)
                    videoProgressSlider.SetValueWithoutNotify(smoothedProgress);
            }
        }

        void UpdateScrubPreview()
        {
            if (!elapsedClock || !videoProgressSlider || totalDurationOfCurrentVideo <= 0) return;
            var manager = PlayerApp.GetVideoPlayerManager();
            if (!manager || manager.ScrubSource != previewSource)
            {
                ClearScrubPreview();
                return;
            }
            float value = videoProgressSlider.value;
            long ms = Math.Min((long)(value * totalDurationOfCurrentVideo), Math.Max(0, totalDurationOfCurrentVideo - 150));
            long staleToleranceMs = Math.Max(2000L, totalDurationOfCurrentVideo / 100L);
            float now = Time.unscaledTime;
            if (lastScrubMs < 0 || Math.Abs(ms - lastScrubMs) >= 100)
            {
                lastScrubMs = ms;
                lastPointerMoveAt = now;
            }
            bool bili = previewSource.Cid > 0;
            if (bili && shots == null) return;
            Rect uv = new Rect(0, 0, 1, 1);
            string sheet = bili ? shots.Locate(ms, out uv) : null;
            // Coalesce pointer samples. One JPEG request or one Bilibili sheet can be in flight.
            if (previewRequest is { isDone: true })
            {
                using var completed = previewRequest;
                previewRequest = null;
                bool matched = bili
                    ? requestedSheet == sheet
                    : previewMs >= 0 && Math.Abs(ms - previewMs) <= staleToleranceMs;
                if (completed.result == UnityWebRequest.Result.Success && matched)
                {
                    var texture = DownloadHandlerTexture.GetContent(completed);
                    if (!scrubPreview)
                    {
                        var host = new GameObject("Seek preview", typeof(RectTransform), typeof(RawImage));
                        host.layer = elapsedClock.gameObject.layer;
                        scrubPreview = host.GetComponent<RawImage>();
                        scrubPreview.raycastTarget = false;
                        var rect = scrubPreview.rectTransform;
                        rect.SetParent(elapsedClock.transform.parent, false);
                        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(.5f, 1);
                        rect.sizeDelta = new Vector2(96, 54);
                    }
                    if (scrubPreview.texture) Destroy(scrubPreview.texture);
                    scrubPreview.texture = texture;
                    loadedSheet = requestedSheet;
                    loadedPreviewMs = bili ? -1 : previewMs;
                    scrubPreview.enabled = true;
                }
                else if (completed.result == UnityWebRequest.Result.Success)
                {
                    // Stale response after the pointer moved far away: drop it and refetch immediately.
                    if (!bili)
                    {
                        previewMs = -1;
                        nextPreviewAt = 0;
                    }
                }
                else
                {
                    if (completed.responseCode != 429)
                    {
                        loadedPreviewMs = -1;
                        if (scrubPreview) scrubPreview.enabled = false;
                    }
                    nextPreviewAt = now + (completed.responseCode == 429 ? .2f : .5f);
                    previewMs = -1;
                }
            }
            // If an in-flight non-Bilibili FFmpeg extraction is far behind the current pointer,
            // abort it (rate-limited so we don't saturate the server's 2-slot preview limiter)
            // once the pointer pauses or the stale request has lingered.
            if (!bili && previewRequest != null && previewMs >= 0 && Math.Abs(ms - previewMs) > staleToleranceMs &&
                now - lastStaleAbortAt >= .4f && (now - lastPointerMoveAt >= .15f || now - previewRequestedAt >= .45f))
            {
                previewRequest.Abort();
                previewRequest.Dispose();
                previewRequest = null;
                previewMs = -1;
                nextPreviewAt = 0;
                lastStaleAbortAt = now;
            }
            if (scrubPreview)
            {
                if (bili) scrubPreview.enabled = loadedSheet == sheet && scrubPreview.texture;
                else scrubPreview.enabled = scrubPreview.texture && loadedPreviewMs >= 0 && Math.Abs(ms - loadedPreviewMs) <= staleToleranceMs;
                if (scrubPreview.uvRect != uv) scrubPreview.uvRect = uv;
                var parent = (RectTransform)scrubPreview.rectTransform.parent;
                var slider = (RectTransform)videoProgressSlider.transform;
                float x = parent.InverseTransformPoint(slider.TransformPoint(
                    new Vector3(Mathf.Lerp(slider.rect.xMin, slider.rect.xMax, value), 0))).x - parent.rect.center.x;
                float half = Mathf.Max(0, parent.rect.width * .5f - 52);
                scrubPreview.rectTransform.anchoredPosition = new Vector2(Mathf.Clamp(x, -half, half), -2);
            }
            if (previewRequest != null || now < nextPreviewAt) return;
            if (bili ? loadedSheet == sheet : previewMs >= 0 && Math.Abs(ms - previewMs) < 100) return;
            previewMs = ms;
            previewRequestedAt = now;
            nextPreviewAt = now + .125f;
            requestedSheet = sheet;
            if (bili)
                previewRequest = BilibiliClient.RequestVideoSheet(sheet);
            else
            {
                string url = previewSource.Url + "?ms=" + ms;
                previewRequest = UnityWebRequestTexture.GetTexture(url, nonReadable: true);
                var network = PlayerApp.GetNetworkManager();
                var token = network.Connections.TokenForRequest(network.avmOrigin, url);
                if (!string.IsNullOrEmpty(token)) previewRequest.SetRequestHeader("X-Access-Token", token);
            }
            previewRequest.redirectLimit = 0;
            previewRequest.timeout = 3;
            previewRequest.SendWebRequest();
        }

        void ClearScrubPreview()
        {
            if (shotLookup != null) StopCoroutine(shotLookup);
            shotLookup = null;
            shots = null;
            requestedSheet = loadedSheet = null;
            previewSource = default;
            nextPreviewAt = previewRequestedAt = lastPointerMoveAt = 0;
            lastStaleAbortAt = -10f;
            previewMs = loadedPreviewMs = lastScrubMs = -1;
            previewRequest?.Abort();
            previewRequest?.Dispose();
            previewRequest = null;
            if (!scrubPreview) return;
            scrubPreview.enabled = false;
            if (scrubPreview.texture) Destroy(scrubPreview.texture);
            scrubPreview.texture = null;
        }

        void SetHoverVisual(bool hovered, float duration)
        {
            static void Alpha(Image image, float a)
            {
                if (!image) return;
                var c = image.color;
                if (Mathf.Abs(c.a - a) <= 1e-4f) return;
                c.a = a;
                image.color = c;
            }
            Alpha(FillImage, hovered ? 1f : .9f);
            Alpha(BackgroundImage, hovered ? .72f : .55f);
            bool canSeek = _vulkanPlugin == null || _vulkanPlugin.CanSeek;
            bool showHandle = canSeek && (hovered || isDraggingSlider);
            if (handle && handle.activeSelf != showHandle) handle.SetActive(showHandle);
            if (playbackTimeCanvasGroup && !elapsedClock)
            {
                float from = playbackTimeCanvasGroup.alpha;
                float target = hovered ? 1f : 0f;
                if (Mathf.Abs(from - target) <= 1e-4f)
                {
                    timeFade.Stop(this);
                    playbackTimeCanvasGroup.alpha = target;
                }
                else
                {
                    timeFade.Play(this, duration, t => playbackTimeCanvasGroup.alpha = Mathf.Lerp(from, target, t));
                }
            }
        }

        private void Awake()
        {
            SetHoverVisual(false, 0f);
            _vulkanPlugin = UnityEngine.Object.FindFirstObjectByType<MyVulkanSurfacePlugin>(FindObjectsInactive.Include);
            if (videoProgressSliderInteractable != null)
            {
                videoProgressSliderInteractable.WhenHover.AddListener(OnSliderHover);
                videoProgressSliderInteractable.WhenUnhover.AddListener(OnSliderUnhover);
            }
        }

        private void Start()
        {
            if (playButton != null)
            {
                playButton.onClick.RemoveListener(OnPlayButtonClick);
                playButton.onClick.AddListener(OnPlayButtonClick);
            }
            if (videoProgressSlider != null)
            {
                videoProgressSlider.onValueChanged.RemoveListener(OnSliderValueChanged);
                videoProgressSlider.onValueChanged.AddListener(OnSliderValueChanged);
            }
            if (_vulkanPlugin == null)
            {
                _vulkanPlugin = UnityEngine.Object.FindFirstObjectByType<MyVulkanSurfacePlugin>(FindObjectsInactive.Include);
            }
            if (_vulkanPlugin != null && _vulkanPlugin.IsPlaying != null)
            {
                _playStatusSub = _vulkanPlugin.IsPlaying.Subscribe(UpdatePlayButtonIcon);
            }
        }

        private void OnDisable()
        {
            hoveringOnVideoProgressSlider = false;
            wasSliderHidden = false;
            hasSmoothedProgress = false;
            smoothVelocity = 0f;
            CancelSliderInteraction();
            SetHoverVisual(false, 0f);
        }

        private void OnDestroy()
        {
            ClearScrubPreview();
            if (scrubPreview) Destroy(scrubPreview.gameObject);
            if (playButton) playButton.onClick.RemoveListener(OnPlayButtonClick);
            if (videoProgressSlider) videoProgressSlider.onValueChanged.RemoveListener(OnSliderValueChanged);
            if (videoProgressSliderInteractable)
            {
                videoProgressSliderInteractable.WhenHover.RemoveListener(OnSliderHover);
                videoProgressSliderInteractable.WhenUnhover.RemoveListener(OnSliderUnhover);
            }
            _playStatusSub?.Dispose();
        }

        public void OnPlayButtonClick()
        {
            var vpm = ABPlayer.PlayerApp.GetVideoPlayerManager();
            if (vpm != null)
            {
                vpm.TogglePlayPause();
            }
            else if (_vulkanPlugin != null)
            {
                _vulkanPlugin.TogglePlayPause();
            }
        }

        public void UpdatePlayButtonIcon(bool isPlaying)
        {
            if (playButtonImage != null)
            {
                Sprite sp = isPlaying ? pause_fill : play_fill;
                if (sp != null) playButtonImage.sprite = sp;
            }
        }

        TopBarPanelView cachedTopBar;
        TopBarPanelView ResolveTopBar() => cachedTopBar ? cachedTopBar : (cachedTopBar = UnityEngine.Object.FindFirstObjectByType<ABPlayer.TopBarPanelView>(FindObjectsInactive.Include));

        public void OnSliderHover()
        {
            hoveringOnVideoProgressSlider = true;
            SetHoverVisual(true, .15f);
            ResolveTopBar()?.RefreshHoverState();
        }

        public void OnSliderUnhover()
        {
            hoveringOnVideoProgressSlider = false;
            SetHoverVisual(false, .15f);
            ResolveTopBar()?.RefreshHoverState();
        }

        public void OnSliderBeginInteract()
        {
            if (isDraggingSlider || _vulkanPlugin?.CanSeek != true) return;
            isDraggingSlider = true;
            dragTrack = _vulkanPlugin.CurrentTrackId;
            previewSource = PlayerApp.GetVideoPlayerManager()?.ScrubSource ?? default;
            if (previewSource.Cid > 0)
            {
                var source = previewSource;
                shotLookup = StartCoroutine(PlayerApp.GetNetworkManager().Catalog.Bilibili.FetchVideoShots(
                    source.Bvid, source.Cid, result => { if (source == previewSource) shots = result; }));
            }
            smoothVelocity = 0f;
            _vulkanPlugin?.StopSendingProgress();
            _vulkanPlugin?.StopSendingTimeUpdate();
            if (handle != null) handle.SetActive(true);
            ResolveTopBar()?.RefreshHoverState();
        }

        public void OnSliderEndInteract()
        {
            if (!isDraggingSlider) return;
            if (!_vulkanPlugin || dragTrack != _vulkanPlugin.CurrentTrackId) { CancelSliderInteraction(); return; }
            ClearScrubPreview();
            isDraggingSlider = false;
            if (!hoveringOnVideoProgressSlider && handle != null) handle.SetActive(false);
            if (videoProgressSlider != null)
            {
                float val = videoProgressSlider.value;
                if (_vulkanPlugin != null && _vulkanPlugin.HasPartialSeekCap && val > _vulkanPlugin.MaxSeekProgress)
                {
                    val = _vulkanPlugin.MaxSeekProgress;
                    videoProgressSlider.SetValueWithoutNotify(val);
                }
                targetProgress = val;
                smoothedProgress = val;
                hasSmoothedProgress = true;
                smoothVelocity = 0f;
                if (_vulkanPlugin != null)
                {
                    _vulkanPlugin.SeekToPosition(targetProgress);
                }
            }
            if (_vulkanPlugin) { _vulkanPlugin.StartSendingProgress(); _vulkanPlugin.StartSendingTimeUpdate(); }
            ResolveTopBar()?.RefreshHoverState();
        }

        public void CancelSliderInteraction()
        {
            if (!isDraggingSlider) return;
            ClearScrubPreview();
            isDraggingSlider = false;
            if (handle) handle.SetActive(false);
            if (_vulkanPlugin) { _vulkanPlugin.StartSendingProgress(); _vulkanPlugin.StartSendingTimeUpdate(); }
            ResolveTopBar()?.RefreshHoverState();
        }

        public void SetSeekAvailable(bool available)
        {
            if (!available)
            {
                CancelSliderInteraction();
                if (handle) handle.SetActive(false);
            }
            if (videoProgressSlider) videoProgressSlider.interactable = available;
        }

        private void OnSliderValueChanged(float val)
        {
            if (_vulkanPlugin != null && !_vulkanPlugin.CanSeek)
            {
                if (videoProgressSlider) videoProgressSlider.SetValueWithoutNotify(targetProgress);
                return;
            }
            if (_vulkanPlugin != null && _vulkanPlugin.HasPartialSeekCap && val > _vulkanPlugin.MaxSeekProgress)
            {
                val = _vulkanPlugin.MaxSeekProgress;
                if (videoProgressSlider) videoProgressSlider.SetValueWithoutNotify(val);
                if (Time.unscaledTime - lastCapFeedbackAt > 1.8f)
                {
                    lastCapFeedbackAt = Time.unscaledTime;
                    ResolveTopBar()?.ShowFeedback("3D 转换中，仅支持回拖已转进度（切 2D 可快进）", 2.0f);
                }
            }
            targetProgress = val;
            if ((isDraggingSlider || hoveringOnVideoProgressSlider) && totalDurationOfCurrentVideo > 0)
            {
                long curMs = (long)(val * totalDurationOfCurrentVideo);
                DisplayTime(curMs);
            }
        }

        public void SetTotalDuration(long durationMs)
        {
            totalDurationOfCurrentVideo = durationMs;
            UpdateTimeDisplay(0, durationMs);
        }

        public void UpdateProgressFromNative(float normalizedProgress)
        {
            if (isDraggingSlider) return;
            targetProgress = Mathf.Clamp01(normalizedProgress);
            if (targetProgress == 0f && videoProgressSlider)
            {
                smoothVelocity = 0;
                smoothedProgress = 0f;
                hasSmoothedProgress = true;
                videoProgressSlider.SetValueWithoutNotify(0);
            }
        }

        public void UpdateTimeDisplay(long currentMs, long durationMs)
        {
            if (durationMs > 0)
            {
                totalDurationOfCurrentVideo = durationMs;
            }
            if (!isDraggingSlider) DisplayTime(currentMs);
        }

        void DisplayTime(long currentMs)
        {
            string curText = FormatTimeMs(currentMs);
            if (elapsedClock)
            {
                if (elapsedClock.text != curText) elapsedClock.text = curText;
                string durText = totalDurationOfCurrentVideo > 0 ? FormatTimeMs(totalDurationOfCurrentVideo) : "–:––";
                if (durationClock && durationClock.text != durText) durationClock.text = durText;
                return;
            }
            if (playbackTime != null)
            {
                string combined = $"{curText} / {FormatTimeMs(totalDurationOfCurrentVideo)}";
                if (playbackTime.text != combined) playbackTime.text = combined;
            }
        }

        public static string FormatTimeMs(long ms)
        {
            if (ms < 0) ms = 0;
            long totalSec = ms / 1000;
            long mins = totalSec / 60;
            long secs = totalSec % 60;
            return mins >= 60 ? $"{mins / 60:D2}:{mins % 60:D2}:{secs:D2}" : $"{mins:D2}:{secs:D2}";
        }
    }
}
