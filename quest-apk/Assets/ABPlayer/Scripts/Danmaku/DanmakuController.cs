using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using ABPlayer.Models;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Owns Bilibili Protobuf danmaku loading (lazy 6-minute segment fetching + prefetch),
    /// budgeted rare-glyph pre-warming (&lt;= 3 chars/frame), dual-mode scheduling
    /// (default Dual-Wing live-chat bubbles or optional Z-floated Overlay scrolling/fixed danmaku
    /// with frustum width compensation for 2D/3D and curved pano projection),
    /// rendered via a single-mesh batched SDF renderer (zero Canvas, zero extra OVROverlay slots).
    /// </summary>
    [DefaultExecutionOrder(100)] // Follow environment (85) and flat video (95) visibility this frame.
    public sealed class DanmakuController : MonoBehaviour
    {
        const string EnabledPrefsKey = "ABPlayer.Danmaku.Enabled";
        const string DisplayModePrefsKey = "ABPlayer.Danmaku.DisplayMode";
        const string LaneCountPrefsKey = "ABPlayer.Danmaku.LaneCount";
        const string OpacityTierPrefsKey = "ABPlayer.Danmaku.OpacityTier";
        const string SpeedTierPrefsKey = "ABPlayer.Danmaku.SpeedTier";
        const string FontSizeTierPrefsKey = "ABPlayer.Danmaku.FontSizeTier";
        const string BlockTopPrefsKey = "ABPlayer.Danmaku.BlockTop";
        const string BlockBottomPrefsKey = "ABPlayer.Danmaku.BlockBottom";
        const string BlockColorPrefsKey = "ABPlayer.Danmaku.BlockColor";
        const string SmartShieldWeightPrefsKey = "ABPlayer.Danmaku.SmartShieldWeight";

        public static readonly int[] LaneChoices = { 3, 5, 8 };
        public static readonly float[] OpacityValues = { 0.50f, 0.74f, 0.94f };
        public static readonly float[] SpeedValues = { 0.72f, 1.00f, 1.38f };
        // Three tiers stepping downward with previous default (~1.02) as the maximum tier ("大").
        public static readonly float[] FontSizeValues = { 0.54f, 0.74f, 1.02f };
        public static readonly int[] ShieldWeightValues = { 0, 3, 6 };

        const float PanoRadiusMeters = 2.15f;
        const float PanoWingSpanDeg = 22f;
        const float PanoMinElevDeg = -8f;
        const float Overlay2DPullMeters = 0.04f;
        const float Overlay3DPullMeters = 0.14f;
        const float PanoOverlayRadius2DMeters = 2.10f;
        const float PanoOverlayRadius3DMeters = 1.94f;
        const float PanoOverlayHalfAzimuthDeg = 36f;
        const int MaxPrewarmCharsPerFrame = 3;

        CatalogHomeView home;
        MyVulkanSurfacePlugin player;
        VideoPlayerManager manager;
        TopBarPanelView topBar;
        Action<string> feedbackSink;

        readonly DanmakuLayoutEngine layoutEngine = new();
        DanmakuMeshRenderer meshRenderer;

        bool enabledPref = true;
        DanmakuDisplayMode displayMode = DanmakuDisplayMode.DualWing;
        int laneCountPref = 5;
        int opacityTier = 2;
        int speedTier = 1;
        int fontSizeTier = 1;
        bool blockTop;
        bool blockBottom;
        bool blockColor;
        int smartShieldWeight;

        Feed boundFeed;
        string currentBindingKey = "";
        int sessionGeneration;
        bool supportedFeed;
        bool testOverrideActive;
        bool danmakuClosed;
        long currentCid;
        long currentAid;
        long pageSizeMs = 360000L;
        int knownSegmentCount;
        string statusMessage = "等待播放视频";

        const float SegmentRetryCooldownSec = 15f;

        readonly HashSet<int> loadedSegments = new();
        readonly HashSet<int> inFlightSegments = new();
        readonly Dictionary<int, float> failedSegmentsRetryAt = new();
        readonly List<Coroutine> activeRoutines = new();
        readonly Queue<char> prewarmQueue = new();
        readonly HashSet<char> prewarmSeen = new();
        Func<string, float, float> cachedMeasureWidth;

        // Spatial placement state (dual-wing flanks & Z-floated overlay mode)
        float lastBandWidthMeters = 0.52f;
        float lastLaneHeightMeters = 0.068f;
        float lastInnerEdgeOffsetMeters = 0.62f;
        float lastWingBottomOffsetMeters = -0.22f;
        float lastOverlayLanePitchMeters = 0.068f;
        float lastOverlayTopYOffsetMeters = 0.32f;
        float lastOverlayPullMeters;
        float smoothedOverlayPullMeters;
        bool overlayPullInitialized;
        bool lastCurvedMode;
        float lastPanoRadiusMeters = PanoRadiusMeters;
        float lastPanoHalfAzimuthDeg = PanoOverlayHalfAzimuthDeg;
        float lastPanoMinElevDeg = PanoMinElevDeg;
        float lastPanoMaxElevDeg = 14f;
        float panoBandYaw;
        float panoBandDownPitch;
        bool panoAnchorInitialized;
        float lastWingEdgeClearanceMeters;

        public event Action Changed;

        public bool Enabled => enabledPref;
        public DanmakuDisplayMode DisplayMode => displayMode;
        public bool IsOverlayMode => displayMode == DanmakuDisplayMode.Overlay;
        public bool IsStereoVideoActive => (manager && manager.DisplaysStereo) || (player && player.OnDevice3DActive);
        public int LaneCount => laneCountPref;
        public int OpacityTier => opacityTier;
        public int SpeedTier => speedTier;
        public int FontSizeTier => fontSizeTier;
        public bool BlockTop => blockTop;
        public bool BlockBottom => blockBottom;
        public bool BlockColor => blockColor;
        public int SmartShieldWeight => smartShieldWeight;

        public bool IsSupportedFeed => supportedFeed || testOverrideActive;
        public bool IsLoading => inFlightSegments.Count > 0;
        public bool IsClosed => danmakuClosed;
        public int LoadedCount => layoutEngine.LoadedCount;
        public int ActiveCount => layoutEngine.ActiveCount;
        public string StatusMessage => statusMessage;
        public DanmakuLayoutEngine LayoutEngine => layoutEngine;
        public DanmakuMeshRenderer MeshRenderer => meshRenderer;
        public float LastWingEdgeClearanceMeters => lastWingEdgeClearanceMeters;
        public float LastFlatBandBottomOffsetAboveScreen => lastWingEdgeClearanceMeters;
        public float LastOverlayPullMeters => lastOverlayPullMeters;
        public float LastOverlayBandWidthMeters => lastBandWidthMeters;
        public bool IsShowingDanmaku => meshRenderer != null && meshRenderer.Visible && layoutEngine.ActiveCount > 0;

        internal void Initialize(CatalogHomeView catalog, MyVulkanSurfacePlugin videoPlayer,
            VideoPlayerManager playerManager, TopBarPanelView owner, Action<string> onFeedback = null)
        {
            home = catalog;
            player = videoPlayer;
            manager = playerManager;
            topBar = owner;
            feedbackSink = onFeedback;

            LoadPreferences();
            ApplyPreferencesToEngine();

            var pano = PlayerApp.GetPanoModeController();
            Transform commonRoot = pano && pano.flatModeParentUI ? pano.flatModeParentUI.transform.parent : null;
            meshRenderer = new DanmakuMeshRenderer(commonRoot);
            cachedMeasureWidth = MeasureNormalizedWidthForStep;
        }

        float MeasureNormalizedWidthForStep(string txt, float fsMult) =>
            meshRenderer != null ? meshRenderer.MeasureNormalizedWidth(txt, fsMult, lastLaneHeightMeters, lastBandWidthMeters) : 0.08f;

        static bool CanPersist()
        {
            var net = PlayerApp.GetNetworkManager();
            return net == null || net.Connections == null || !net.Connections.IsPreview;
        }

        void LoadPreferences()
        {
            if (!CanPersist()) return;
            enabledPref = PlayerPrefs.GetInt(EnabledPrefsKey, 1) != 0;
            int savedMode = PlayerPrefs.GetInt(DisplayModePrefsKey, (int)DanmakuDisplayMode.DualWing);
            displayMode = savedMode == (int)DanmakuDisplayMode.Overlay
                ? DanmakuDisplayMode.Overlay
                : DanmakuDisplayMode.DualWing;
            int savedLanes = PlayerPrefs.GetInt(LaneCountPrefsKey, 5);
            laneCountPref = savedLanes is 3 or 5 or 8 ? savedLanes : 5;
            opacityTier = Mathf.Clamp(PlayerPrefs.GetInt(OpacityTierPrefsKey, 2), 0, OpacityValues.Length - 1);
            speedTier = Mathf.Clamp(PlayerPrefs.GetInt(SpeedTierPrefsKey, 1), 0, SpeedValues.Length - 1);
            fontSizeTier = Mathf.Clamp(PlayerPrefs.GetInt(FontSizeTierPrefsKey, 1), 0, FontSizeValues.Length - 1);
            blockTop = PlayerPrefs.GetInt(BlockTopPrefsKey, 0) != 0;
            blockBottom = PlayerPrefs.GetInt(BlockBottomPrefsKey, 0) != 0;
            blockColor = PlayerPrefs.GetInt(BlockColorPrefsKey, 0) != 0;
            smartShieldWeight = Mathf.Clamp(PlayerPrefs.GetInt(SmartShieldWeightPrefsKey, 0), 0, 10);
        }

        void SavePreferences()
        {
            if (!CanPersist()) return;
            PlayerPrefs.SetInt(EnabledPrefsKey, enabledPref ? 1 : 0);
            PlayerPrefs.SetInt(DisplayModePrefsKey, (int)displayMode);
            PlayerPrefs.SetInt(LaneCountPrefsKey, laneCountPref);
            PlayerPrefs.SetInt(OpacityTierPrefsKey, opacityTier);
            PlayerPrefs.SetInt(SpeedTierPrefsKey, speedTier);
            PlayerPrefs.SetInt(FontSizeTierPrefsKey, fontSizeTier);
            PlayerPrefs.SetInt(BlockTopPrefsKey, blockTop ? 1 : 0);
            PlayerPrefs.SetInt(BlockBottomPrefsKey, blockBottom ? 1 : 0);
            PlayerPrefs.SetInt(BlockColorPrefsKey, blockColor ? 1 : 0);
            PlayerPrefs.SetInt(SmartShieldWeightPrefsKey, smartShieldWeight);
            PlayerPrefs.Save();
        }

        void ApplyPreferencesToEngine()
        {
            layoutEngine.DisplayMode = displayMode;
            if (displayMode == DanmakuDisplayMode.DualWing)
                layoutEngine.LaneCount = laneCountPref;
            layoutEngine.Opacity = OpacityValues[opacityTier];
            layoutEngine.SpeedMultiplier = SpeedValues[speedTier];
            layoutEngine.FontSizeScale = FontSizeValues[fontSizeTier];
            layoutEngine.AllowTop = !blockTop;
            layoutEngine.AllowBottom = !blockBottom;
            layoutEngine.AllowColor = !blockColor;
            layoutEngine.MinWeight = smartShieldWeight;
        }

        public void SetDisplayMode(DanmakuDisplayMode mode)
        {
            if (displayMode == mode) return;
            displayMode = mode;
            overlayPullInitialized = false;
            lastOverlayPullMeters = 0f;
            ApplyPreferencesToEngine();
            SavePreferences();
            meshRenderer?.ClearMesh();
            RefreshStatusSummary();
            Changed?.Invoke();
        }

        public void SetEnabled(bool value)
        {
            if (enabledPref == value) return;
            enabledPref = value;
            SavePreferences();
            if (!enabledPref)
            {
                prewarmQueue.Clear();
                prewarmSeen.Clear();
                layoutEngine.ClearActive();
                meshRenderer?.ClearMesh();
                if (supportedFeed && !danmakuClosed)
                    statusMessage = "弹幕已关闭";
            }
            else if (supportedFeed && !danmakuClosed)
            {
                failedSegmentsRetryAt.Clear();
                RefreshStatusSummary();
                if (loadedSegments.Count == 0 && inFlightSegments.Count == 0)
                    BeginFetchForCurrentFeed();
            }
            Changed?.Invoke();
        }

        public void SetLaneCount(int lanes)
        {
            int normalized = lanes <= 3 ? 3 : (lanes >= 8 ? 8 : 5);
            if (laneCountPref == normalized) return;
            laneCountPref = normalized;
            ApplyPreferencesToEngine();
            SavePreferences();
            RefreshStatusSummary();
            Changed?.Invoke();
        }

        public void SetOpacityTier(int tier)
        {
            tier = Mathf.Clamp(tier, 0, OpacityValues.Length - 1);
            if (opacityTier == tier) return;
            opacityTier = tier;
            ApplyPreferencesToEngine();
            SavePreferences();
            Changed?.Invoke();
        }

        public void SetSpeedTier(int tier)
        {
            tier = Mathf.Clamp(tier, 0, SpeedValues.Length - 1);
            if (speedTier == tier) return;
            speedTier = tier;
            ApplyPreferencesToEngine();
            SavePreferences();
            Changed?.Invoke();
        }

        public void SetFontSizeTier(int tier)
        {
            tier = Mathf.Clamp(tier, 0, FontSizeValues.Length - 1);
            if (fontSizeTier == tier) return;
            fontSizeTier = tier;
            ApplyPreferencesToEngine();
            SavePreferences();
            Changed?.Invoke();
        }

        public void SetBlockTop(bool value)
        {
            if (blockTop == value) return;
            blockTop = value;
            ApplyPreferencesToEngine();
            SavePreferences();
            Changed?.Invoke();
        }

        public void SetBlockBottom(bool value)
        {
            if (blockBottom == value) return;
            blockBottom = value;
            ApplyPreferencesToEngine();
            SavePreferences();
            Changed?.Invoke();
        }

        public void SetBlockColor(bool value)
        {
            if (blockColor == value) return;
            blockColor = value;
            ApplyPreferencesToEngine();
            SavePreferences();
            Changed?.Invoke();
        }

        public void SetSmartShieldWeight(int weight)
        {
            weight = Mathf.Clamp(weight, 0, 10);
            if (smartShieldWeight == weight) return;
            smartShieldWeight = weight;
            ApplyPreferencesToEngine();
            SavePreferences();
            Changed?.Invoke();
        }

        public void ResetPanoAnchor()
        {
            panoAnchorInitialized = false;
        }

        static bool IsBilibiliFeed(Feed feed)
        {
            if (feed == null || feed.isExternalLaunch || feed.avmMovieId > 0)
                return false;
            if (string.Equals(feed.catalogMedia?.Source, "bilibili", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(feed.sourceDescriptor?.Source, "bilibili", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        string ComputeBindingKey(Feed feed, out string bvid, out long cid, out long aid)
        {
            bvid = "";
            cid = 0L;
            aid = 0L;
            if (feed == null) return "";
            int gen = manager ? manager.PlaybackSessionGeneration : 0;
            string contentKey = feed.sourceDescriptor?.ContentKey ?? "";
            bvid = feed.sourceDescriptor?.Bvid ?? "";
            cid = (feed.sourceDescriptor != null && feed.sourceDescriptor.Cid > 0L)
                ? feed.sourceDescriptor.Cid
                : (manager ? manager.CurrentPartCid : feed.bilibiliCid);
            aid = (feed.sourceDescriptor != null && feed.sourceDescriptor.Aid > 0L)
                ? feed.sourceDescriptor.Aid
                : feed.bilibiliAid;
            return $"{gen}|{contentKey}|{bvid}|{cid}|{aid}|{(feed.isExternalLaunch ? 1 : 0)}";
        }

        public void BindFeed(Feed feed)
        {
            string nextKey = ComputeBindingKey(feed, out _, out long cid, out long aid);
            if (feed == null && string.IsNullOrEmpty(currentBindingKey) && !testOverrideActive)
                return;
            if (feed != null && string.Equals(nextKey, currentBindingKey, StringComparison.Ordinal))
                return;

            CancelActiveRoutines();
            sessionGeneration++;
            boundFeed = feed;
            currentBindingKey = nextKey;
            testOverrideActive = false;
            danmakuClosed = false;
            currentCid = cid;
            currentAid = aid;
            pageSizeMs = 360000L;
            knownSegmentCount = 0;
            loadedSegments.Clear();
            inFlightSegments.Clear();
            failedSegmentsRetryAt.Clear();
            prewarmQueue.Clear();
            prewarmSeen.Clear();
            layoutEngine.Clear();
            meshRenderer?.ClearMesh();
            ResetPanoAnchor();

            if (feed == null)
            {
                supportedFeed = false;
                statusMessage = "等待播放视频";
                Changed?.Invoke();
                return;
            }

            if (!IsBilibiliFeed(feed))
            {
                supportedFeed = false;
                statusMessage = "当前片源不支持弹幕（仅支持 B站视频）";
                Changed?.Invoke();
                return;
            }

            if (cid <= 0L)
            {
                supportedFeed = false;
                statusMessage = "正在解析 B站视频信息…";
                Changed?.Invoke();
                return;
            }

            supportedFeed = true;
            if (!enabledPref)
            {
                statusMessage = "弹幕已关闭";
                Changed?.Invoke();
                return;
            }

            BeginFetchForCurrentFeed();
        }

        /// <summary>
        /// Loads synthetic danmaku items directly for PlayMode integration &amp; spatial placement tests.
        /// </summary>
        public void LoadTestItems(IReadOnlyList<DanmakuItem> items, string statusLabel = "已加载测试弹幕")
        {
            CancelActiveRoutines();
            sessionGeneration++;
            testOverrideActive = true;
            supportedFeed = true;
            danmakuClosed = false;
            loadedSegments.Clear();
            inFlightSegments.Clear();
            failedSegmentsRetryAt.Clear();
            prewarmQueue.Clear();
            prewarmSeen.Clear();
            layoutEngine.Clear();
            meshRenderer?.ClearMesh();

            if (items != null && items.Count > 0)
            {
                layoutEngine.AddItems(items);
                meshRenderer?.EnsureFontsLoaded();
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < items.Count; i++)
                {
                    if (!string.IsNullOrEmpty(items[i]?.Content))
                        sb.Append(items[i].Content);
                }
                meshRenderer?.PrewarmStringImmediate(sb.ToString());
            }
            statusMessage = string.IsNullOrEmpty(statusLabel)
                ? $"已加载 {layoutEngine.LoadedCount} 条测试弹幕"
                : statusLabel;
            Changed?.Invoke();
        }

        void BeginFetchForCurrentFeed()
        {
            if (!supportedFeed || currentCid <= 0L) return;
            var bilibili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
            if (bilibili == null)
            {
                statusMessage = "B站客户端未初始化";
                Changed?.Invoke();
                return;
            }

            statusMessage = "正在加载弹幕…";
            Changed?.Invoke();

            int gen = sessionGeneration;
            StartTrackedCoroutine(FetchViewMetaRoutine(bilibili, currentCid, currentAid, gen));
            long ptsMs = player ? Math.Max(0L, player.PositionMs) : 0L;
            EnsureSegmentsForPts(ptsMs);
        }

        void StartTrackedCoroutine(IEnumerator routine)
        {
            var c = StartCoroutine(routine);
            if (c != null) activeRoutines.Add(c);
        }

        void CancelActiveRoutines()
        {
            for (int i = 0; i < activeRoutines.Count; i++)
            {
                if (activeRoutines[i] != null)
                    StopCoroutine(activeRoutines[i]);
            }
            activeRoutines.Clear();
            inFlightSegments.Clear();
        }

        IEnumerator FetchViewMetaRoutine(BilibiliClient bilibili, long cid, long aid, int gen)
        {
            string origin = bilibili.ResolveApiOrigin();
            if (string.IsNullOrEmpty(origin)) yield break;
            string url = $"{origin}/x/v2/dm/web/view?type=1&oid={cid.ToString(CultureInfo.InvariantCulture)}";
            if (aid > 0L) url += $"&pid={aid.ToString(CultureInfo.InvariantCulture)}";

            byte[] payload = null;
            long statusCode = 0;
            yield return bilibili.SendBinaryGet(url, (bytes, code, _) =>
            {
                payload = bytes;
                statusCode = code;
            }, timeoutSec: 8);

            if (gen != sessionGeneration) yield break;
            if (statusCode < 200 || statusCode >= 300 || payload == null || payload.Length == 0)
                yield break;

            var meta = BilibiliDanmakuProtobuf.DecodeViewReply(payload);
            if (meta.PageSizeMs >= 60000L)
                pageSizeMs = meta.PageSizeMs;
            if (meta.SegmentCount > 0)
                knownSegmentCount = meta.SegmentCount;
            if (meta.Closed)
            {
                danmakuClosed = true;
                prewarmQueue.Clear();
                prewarmSeen.Clear();
                layoutEngine.ClearActive();
                meshRenderer?.ClearMesh();
                statusMessage = "UP主已关闭弹幕";
                Changed?.Invoke();
            }
        }

        void EnsureSegmentsForPts(long ptsMs)
        {
            if (!supportedFeed || testOverrideActive || danmakuClosed || !enabledPref || currentCid <= 0L)
                return;
            var bilibili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
            if (bilibili == null) return;

            long segDurMs = Math.Max(60000L, pageSizeMs);
            int curSeg = (int)(Math.Max(0L, ptsMs) / segDurMs) + 1;
            TryStartSegmentFetch(bilibili, curSeg);

            int nextSeg = curSeg + 1;
            if (knownSegmentCount <= 0 || nextSeg <= knownSegmentCount)
            {
                long segEndMs = curSeg * segDurMs;
                long durMs = player && player.currentTrackedDurationMs > 0
                    ? player.currentTrackedDurationMs
                    : (long)((boundFeed?.GetEffectiveDurationSeconds() ?? 0f) * 1000f);
                if (durMs <= 0L || segEndMs < durMs)
                    TryStartSegmentFetch(bilibili, nextSeg);
            }
        }

        void TryStartSegmentFetch(BilibiliClient bilibili, int segIndex)
        {
            if (segIndex < 1) return;
            if (knownSegmentCount > 0 && segIndex > knownSegmentCount) return;
            if (loadedSegments.Contains(segIndex) || inFlightSegments.Contains(segIndex))
                return;
            if (failedSegmentsRetryAt.TryGetValue(segIndex, out float retryAt) && Time.unscaledTime < retryAt)
                return;

            inFlightSegments.Add(segIndex);
            StartTrackedCoroutine(FetchSegmentRoutine(bilibili, currentCid, currentAid, segIndex, sessionGeneration));
        }

        IEnumerator FetchSegmentRoutine(BilibiliClient bilibili, long cid, long aid, int segIndex, int gen)
        {
            var query = new Dictionary<string, string>
            {
                ["type"] = "1",
                ["oid"] = cid.ToString(CultureInfo.InvariantCulture),
                ["segment_index"] = segIndex.ToString(CultureInfo.InvariantCulture)
            };
            if (aid > 0L)
                query["pid"] = aid.ToString(CultureInfo.InvariantCulture);

            byte[] payload = null;
            long statusCode = 0;
            yield return bilibili.GetWbiBinary(
                "/x/v2/dm/wbi/web/seg.so",
                "/x/v2/dm/web/seg.so",
                query,
                (bytes, code, _) =>
                {
                    payload = bytes;
                    statusCode = code;
                },
                timeoutSec: 10);

            if (gen != sessionGeneration) yield break;
            inFlightSegments.Remove(segIndex);

            if (statusCode >= 200 && statusCode < 300 && payload != null)
            {
                failedSegmentsRetryAt.Remove(segIndex);
                loadedSegments.Add(segIndex);
                if (payload.Length > 0)
                {
                    var decoded = BilibiliDanmakuProtobuf.DecodeSegReply(payload);
                    if (decoded.Count > 0)
                    {
                        layoutEngine.AddItems(decoded);
                        EnqueuePrewarmCharacters(decoded);
                    }
                }
                RefreshStatusSummary();
                Changed?.Invoke();
            }
            else
            {
                failedSegmentsRetryAt[segIndex] = Time.unscaledTime + SegmentRetryCooldownSec;
                if (loadedSegments.Count == 0 && inFlightSegments.Count == 0)
                {
                    statusMessage = statusCode == 412
                        ? "弹幕请求受限，稍后自动重试"
                        : "当前视频暂无可用弹幕";
                    Changed?.Invoke();
                }
            }
        }

        void EnqueuePrewarmCharacters(List<DanmakuItem> items)
        {
            if (meshRenderer == null || items == null) return;
            meshRenderer.EnsureFontsLoaded();
            for (int i = 0; i < items.Count; i++)
            {
                string content = items[i]?.Content;
                if (string.IsNullOrEmpty(content)) continue;
                for (int c = 0; c < content.Length; c++)
                {
                    char ch = content[c];
                    if (char.IsWhiteSpace(ch) || char.IsControl(ch) || char.IsSurrogate(ch)) continue;
                    if (!prewarmSeen.Add(ch)) continue;
                    if (!meshRenderer.HasGlyphLoaded(ch))
                        prewarmQueue.Enqueue(ch);
                }
            }
        }

        static float GetOverlayAreaFraction(int laneChoice) =>
            laneChoice <= 3 ? 0.28f : (laneChoice >= 8 ? 0.84f : 0.50f);

        static string GetOverlayAreaLabel(int laneChoice) =>
            laneChoice <= 3 ? "1/4 屏" : (laneChoice >= 8 ? "全屏" : "半屏");

        void RefreshStatusSummary()
        {
            if (!enabledPref)
            {
                statusMessage = "弹幕已关闭";
                return;
            }
            if (danmakuClosed)
            {
                statusMessage = "UP主已关闭弹幕";
                return;
            }
            if (!supportedFeed && !testOverrideActive)
            {
                statusMessage = "当前片源不支持弹幕（仅支持 B站视频）";
                return;
            }
            if (layoutEngine.LoadedCount > 0)
            {
                statusMessage = displayMode == DanmakuDisplayMode.Overlay
                    ? $"已加载 {layoutEngine.LoadedCount} 条弹幕 · 常规 {GetOverlayAreaLabel(laneCountPref)}"
                    : $"已加载 {layoutEngine.LoadedCount} 条弹幕 · 双翼每侧 {laneCountPref} 行";
            }
            else if (inFlightSegments.Count > 0)
                statusMessage = "正在加载弹幕…";
            else
                statusMessage = "当前时间段暂无弹幕";
        }

        void LateUpdate()
        {
            if (meshRenderer == null) return;

            // Budgeted rare-glyph pre-warming (at most 3 chars/frame ahead of clock) only while enabled.
            if (enabledPref && !danmakuClosed && prewarmQueue.Count > 0)
                meshRenderer.TryPrewarmGlyphs(prewarmQueue, MaxPrewarmCharsPerFrame);

            bool videoVisible = player && player.HasFrame && !VirtualEnvironmentManager.ScreenHiddenForTransition &&
                !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying();
            if (!enabledPref || !videoVisible || (!supportedFeed && !testOverrideActive) || danmakuClosed)
            {
                meshRenderer.ClearMesh();
                return;
            }

            long ptsMs = Math.Max(0L, player.PositionMs);
            if (supportedFeed && !testOverrideActive)
                EnsureSegmentsForPts(ptsMs);

            if (!UpdateWorldPlacement())
            {
                meshRenderer.ClearMesh();
                return;
            }

            var uiCtrl = PlayerApp.GetUIController();
            layoutEngine.ImmersiveQuietMode = uiCtrl != null && uiCtrl.isImmersiveUIMode;

            bool playing = player.IsPlaying.Value && !player.resumeTransitionActive;
            float playbackSpeed = player.PlaybackSpeed > 0.01f ? player.PlaybackSpeed : 1.0f;
            float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 20f);

            float wingW = lastBandWidthMeters;
            float baseRowH = lastLaneHeightMeters;
            var active = layoutEngine.Step(
                ptsMs,
                dt,
                playing,
                playbackSpeed,
                cachedMeasureWidth);

            if (active.Count == 0 || (displayMode == DanmakuDisplayMode.DualWing && layoutEngine.BreathAlpha <= 0.005f))
            {
                meshRenderer.ClearMesh();
                return;
            }

            if (displayMode == DanmakuDisplayMode.Overlay)
            {
                meshRenderer.RebuildOverlayMesh(
                    active,
                    layoutEngine.LaneCount,
                    wingW,
                    lastOverlayLanePitchMeters,
                    baseRowH,
                    lastOverlayTopYOffsetMeters,
                    lastCurvedMode,
                    lastPanoRadiusMeters,
                    lastPanoHalfAzimuthDeg,
                    lastPanoMinElevDeg,
                    lastPanoMaxElevDeg);
            }
            else
            {
                meshRenderer.RebuildMesh(
                    active,
                    layoutEngine.LaneCount,
                    wingW,
                    baseRowH,
                    lastInnerEdgeOffsetMeters,
                    lastWingBottomOffsetMeters,
                    layoutEngine.FontSizeScale,
                    lastCurvedMode,
                    PanoMinElevDeg,
                    lastPanoMaxElevDeg);
            }
        }

        Transform ResolveHead()
        {
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (rig && rig.centerEyeAnchor)
                return rig.centerEyeAnchor;
            return Camera.main ? Camera.main.transform : null;
        }

        Transform ResolveFlatScreen()
        {
            if (player && player.FlatOverlay && player.FlatOverlayVisible)
                return player.FlatOverlay.transform;
            return Relighted.GetScreenTransform();
        }

        /// <summary>
        /// Places the single-mesh danmaku geometry in world space:
        /// - DualWing mode: strictly outside left/right screen edges (Flat) or peripheral arcs (Pano).
        /// - Overlay mode: Z-floated forward of the screen (2D ~4cm, 3D ~14cm) with frustum scaling
        ///   so horizontal width and angular font size match the screen cleanly, or forward curved arc (Pano).
        /// </summary>
        bool UpdateWorldPlacement()
        {
            var meshTx = meshRenderer?.Transform;
            if (!meshTx) return false;

            if (displayMode == DanmakuDisplayMode.Overlay)
            {
                return (player && player.IsPanoMode.Value)
                    ? UpdateOverlayPanoPlacement(meshTx)
                    : UpdateOverlayFlatPlacement(meshTx);
            }

            if (player && player.IsPanoMode.Value)
                return UpdatePanoPlacement(meshTx);

            var screen = ResolveFlatScreen();
            if (!screen) return false;

            float screenW = Mathf.Max(0.4f, Mathf.Abs(screen.lossyScale.x));
            float screenH = Mathf.Max(0.25f, Mathf.Abs(screen.lossyScale.y));

            float venueScale = FixedVenueAdapter.ActiveScreenScale;
            float wingGap = Mathf.Clamp(screenW * 0.042f, 0.042f * venueScale, 0.10f * venueScale);
            float wingW = Mathf.Clamp(screenW * 0.44f, 0.36f * venueScale, 0.80f * venueScale);
            float baseRowH = Mathf.Clamp(screenH * 0.082f, 0.044f * venueScale, 0.108f * venueScale);
            float approxBubblePitch = baseRowH * 1.45f * layoutEngine.FontSizeScale;
            float liveStackH = layoutEngine.LaneCount * approxBubblePitch;
            float wingBottomY = -Mathf.Min(screenH * 0.38f, liveStackH * 0.46f);

            Vector3 origin = screen.position - screen.forward * 0.012f;
            meshTx.SetPositionAndRotation(origin, screen.rotation);

            lastInnerEdgeOffsetMeters = screenW * 0.5f + wingGap;
            lastWingBottomOffsetMeters = wingBottomY;
            lastBandWidthMeters = wingW;
            lastLaneHeightMeters = baseRowH;
            lastOverlayPullMeters = 0f;
            lastCurvedMode = false;
            lastWingEdgeClearanceMeters = wingGap;
            layoutEngine.LaneCount = laneCountPref;
            return true;
        }

        bool UpdateOverlayFlatPlacement(Transform meshTx)
        {
            var screen = ResolveFlatScreen();
            if (!screen) return false;

            float screenW = Mathf.Max(0.4f, Mathf.Abs(screen.lossyScale.x));
            float screenH = Mathf.Max(0.25f, Mathf.Abs(screen.lossyScale.y));
            float venueScale = Mathf.Max(0.5f, FixedVenueAdapter.ActiveScreenScale);
            bool isStereo = IsStereoVideoActive;

            var head = ResolveHead();
            float eyeDist = head
                ? Vector3.Dot(screen.position - head.position, screen.forward)
                : Mathf.Max(1.6f, 2.0f * venueScale);
            if (!float.IsFinite(eyeDist) || eyeDist < 0.45f)
                eyeDist = Mathf.Max(0.45f, head ? Vector3.Distance(head.position, screen.position) : 2.0f * venueScale);

            // Float forward of the video plane (2D ~4cm, 3D ~14cm, scaled gently for large fixed venues)
            // while staying strictly behind a comfortable minimum eye distance.
            float rawTargetPull = (isStereo ? Overlay3DPullMeters : Overlay2DPullMeters) * Mathf.Max(1f, venueScale);
            float maxSafePull = Mathf.Max(0.03f, Mathf.Min(eyeDist * (isStereo ? 0.30f : 0.20f), eyeDist - 0.35f));
            float targetPull = Mathf.Clamp(rawTargetPull, 0.025f, maxSafePull);

            float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 20f);
            if (!overlayPullInitialized)
            {
                smoothedOverlayPullMeters = targetPull;
                overlayPullInitialized = true;
            }
            else
            {
                float lerp = dt > 0f ? (1f - Mathf.Exp(-10f * dt)) : 1f;
                smoothedOverlayPullMeters = Mathf.Lerp(smoothedOverlayPullMeters, targetPull, lerp);
                if (Mathf.Abs(smoothedOverlayPullMeters - targetPull) < 0.0008f)
                    smoothedOverlayPullMeters = targetPull;
            }

            // Frustum compensation so the Z-floated band aligns cleanly with the screen edges
            // and maintains consistent angular font size across 2D and 3D viewing depths.
            float frustumScale = Mathf.Clamp((eyeDist - smoothedOverlayPullMeters) / Mathf.Max(0.45f, eyeDist), 0.65f, 1.0f);
            float effectiveW = screenW * frustumScale * 0.96f;
            float effectiveH = screenH * frustumScale;
            float topInset = effectiveH * 0.03f;
            float areaHeight = Mathf.Max(0.08f, (effectiveH - topInset) * GetOverlayAreaFraction(laneCountPref));

            float baseRowH = Mathf.Clamp(effectiveH * 0.082f, 0.036f * venueScale, 0.115f * venueScale);
            float nominalGlyphH = Mathf.Max(0.011f, baseRowH * 0.72f * Mathf.Clamp(layoutEngine.FontSizeScale, 0.38f, 1.60f));
            float lanePitch = Mathf.Max(0.018f, nominalGlyphH * 1.36f);
            int computedLanes = Mathf.Clamp(Mathf.FloorToInt(areaHeight / lanePitch), 2, DanmakuLayoutEngine.MaxLanes);

            Vector3 origin = screen.position - screen.forward * smoothedOverlayPullMeters;
            meshTx.SetPositionAndRotation(origin, screen.rotation);

            lastBandWidthMeters = effectiveW;
            lastLaneHeightMeters = baseRowH;
            lastOverlayLanePitchMeters = lanePitch;
            lastOverlayTopYOffsetMeters = effectiveH * 0.5f - topInset;
            lastOverlayPullMeters = smoothedOverlayPullMeters;
            lastCurvedMode = false;
            lastWingEdgeClearanceMeters = 0f;
            layoutEngine.LaneCount = computedLanes;
            return true;
        }

        void UpdatePanoHeadAnchor(Transform head)
        {
            Vector3 fwd = head.forward.sqrMagnitude > 1e-6f ? head.forward.normalized : Vector3.forward;
            Vector3 flatFwd = Vector3.ProjectOnPlane(fwd, Vector3.up);
            if (flatFwd.sqrMagnitude < 1e-4f) flatFwd = Vector3.forward;
            float headYaw = Mathf.Atan2(flatFwd.x, flatFwd.z) * Mathf.Rad2Deg;
            float headDownPitch = -Mathf.Asin(Mathf.Clamp(fwd.y, -1f, 1f)) * Mathf.Rad2Deg;
            float desiredDownPitch = Mathf.Clamp(headDownPitch, -30f, 30f);

            if (!panoAnchorInitialized)
            {
                panoBandYaw = headYaw;
                panoBandDownPitch = desiredDownPitch;
                panoAnchorInitialized = true;
            }
            else
            {
                float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 30f);
                float deltaYaw = Mathf.DeltaAngle(panoBandYaw, headYaw);
                if (Mathf.Abs(deltaYaw) > 28f)
                    panoBandYaw = Mathf.MoveTowardsAngle(panoBandYaw, headYaw, Mathf.Abs(deltaYaw) * Mathf.Min(1f, dt * 4.2f));
                float deltaPitch = desiredDownPitch - panoBandDownPitch;
                if (Mathf.Abs(deltaPitch) > 12f)
                    panoBandDownPitch = Mathf.MoveTowards(panoBandDownPitch, desiredDownPitch, Mathf.Abs(deltaPitch) * Mathf.Min(1f, dt * 3.8f));
            }
        }

        bool UpdateOverlayPanoPlacement(Transform meshTx)
        {
            var head = ResolveHead();
            if (!head) return false;

            UpdatePanoHeadAnchor(head);
            bool isStereo = IsStereoVideoActive;
            float radius = isStereo ? PanoOverlayRadius3DMeters : PanoOverlayRadius2DMeters;
            float minElevDeg = laneCountPref <= 3 ? 8f : (laneCountPref >= 8 ? -14f : 0f);
            float maxElevDeg = laneCountPref <= 3 ? 22f : 24f;
            float elevSpanRad = Mathf.Max(0.10f, (maxElevDeg - minElevDeg) * Mathf.Deg2Rad);

            float bandW = radius * (PanoOverlayHalfAzimuthDeg * 2f * Mathf.Deg2Rad);
            float bandH = radius * elevSpanRad;
            float baseRowH = Mathf.Clamp(radius * 0.048f, 0.06f, 0.12f);
            float nominalGlyphH = Mathf.Max(0.014f, baseRowH * 0.72f * Mathf.Clamp(layoutEngine.FontSizeScale, 0.38f, 1.60f));
            float lanePitch = Mathf.Max(0.025f, nominalGlyphH * 1.38f);
            int computedLanes = Mathf.Clamp(Mathf.FloorToInt(bandH / lanePitch), 2, DanmakuLayoutEngine.MaxLanes);
            float fittedPitch = bandH / computedLanes;

            Quaternion bandRot = Quaternion.Euler(panoBandDownPitch, panoBandYaw, 0f);
            meshTx.SetPositionAndRotation(head.position, bandRot);

            lastBandWidthMeters = bandW;
            lastLaneHeightMeters = baseRowH;
            lastOverlayLanePitchMeters = fittedPitch;
            lastOverlayTopYOffsetMeters = bandH;
            lastOverlayPullMeters = isStereo ? Overlay3DPullMeters : Overlay2DPullMeters;
            lastPanoRadiusMeters = radius;
            lastPanoHalfAzimuthDeg = PanoOverlayHalfAzimuthDeg;
            lastPanoMinElevDeg = minElevDeg;
            lastPanoMaxElevDeg = maxElevDeg;
            lastCurvedMode = true;
            lastWingEdgeClearanceMeters = 0f;
            layoutEngine.LaneCount = computedLanes;
            return true;
        }

        bool UpdatePanoPlacement(Transform meshTx)
        {
            var head = ResolveHead();
            if (!head) return false;

            UpdatePanoHeadAnchor(head);
            layoutEngine.LaneCount = laneCountPref;

            float maxElevDeg = Mathf.Clamp(PanoMinElevDeg + layoutEngine.LaneCount * 3.2f, 6f, 20f);
            float elevSpanRad = (maxElevDeg - PanoMinElevDeg) * Mathf.Deg2Rad;

            Quaternion bandRot = Quaternion.Euler(panoBandDownPitch, panoBandYaw, 0f);
            meshTx.SetPositionAndRotation(head.position, bandRot);

            lastInnerEdgeOffsetMeters = 0.85f;
            lastWingBottomOffsetMeters = 0f;
            lastBandWidthMeters = PanoRadiusMeters * (PanoWingSpanDeg * Mathf.Deg2Rad);
            lastLaneHeightMeters = (PanoRadiusMeters * elevSpanRad) / Mathf.Max(1, layoutEngine.LaneCount);
            lastOverlayPullMeters = 0f;
            lastPanoRadiusMeters = PanoRadiusMeters;
            lastPanoMinElevDeg = PanoMinElevDeg;
            lastPanoMaxElevDeg = maxElevDeg;
            lastCurvedMode = true;
            lastWingEdgeClearanceMeters = 0.25f;
            return true;
        }

        void OnDestroy()
        {
            CancelActiveRoutines();
            meshRenderer?.Dispose();
            meshRenderer = null;
        }
    }
}
