#if ABPLAYER_FIELD_DEBUG
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Oculus.Interaction;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Profiling;
using UnityEngine.UI;

namespace ABPlayer.FieldDebug
{
    public enum FieldDebugState
    {
        Idle,
        RequestingPermission,
        Recording,
        Finalizing
    }

    /// <summary>
    /// Modular on-device diagnostic recorder: pairs Android MediaProjection screen recording
    /// with full runtime logs, HTTP traces, raycast/UI state diffs, playback/3D telemetry,
    /// frame-time hitch alerts, and sanitized PlayerPrefs/job snapshots.
    /// Completely excluded when ABPLAYER_FIELD_DEBUG is undefined or this module folder is removed.
    /// </summary>
    public sealed class FieldDebugRecorder : MonoBehaviour
    {
        public static FieldDebugRecorder Instance { get; private set; }
        public static FieldDebugState CurrentState => Instance ? Instance.state : FieldDebugState.Idle;
        public static float ElapsedSeconds => Instance && Instance.state == FieldDebugState.Recording
            ? Mathf.Max(0f, Time.realtimeSinceStartup - Instance.recordStartedRealtime) : 0f;
        public static bool VideoActive => Instance && Instance.nativeState == NativeRecState.Recording;
        public static event Action StateChanged;

        FieldDebugState state = FieldDebugState.Idle;
        NativeRecState nativeState = NativeRecState.Idle;
        string sessionId = "";
        string sessionDir = "";
        string mp4Path = "";
        string videoStatus = "not_started";
        string videoResolution = "";
        double startedEpochSec;
        double videoStartedEpochSec;
        float recordStartedRealtime;
        DateTime startedUtc;

        StreamWriter unityLogWriter;
        StreamWriter eventsWriter;
        readonly ConcurrentQueue<string> pendingUnityLogs = new();
        readonly List<float> secondFrameMs = new(128);
        readonly List<string> failedHttpSummaries = new();
        readonly List<string> topErrorSummaries = new();

        int errorCount, warningCount, exceptionCount, hitchCount, httpCount, httpFailCount;
        float worstFrameMs, nextPerfAt, nextFlushAt, nextStatePollAt, nextVideoPosAt;
        long lastLoggedVideoPosMs = -10000;
        long lastPerfRenderCount, lastPerfCursorRenderCount;

        string lastUiSig = "", lastRaySig = "", lastVideoSig = "", lastJobsSig = "", lastSelectedGo = "", lastEnvSig = "";
        bool lastHeadMoving;
        bool hasLastHeadMoving;
        static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        static readonly Regex SecretQueryPattern = new(
            @"((?:^|[?&;\s,""'`])(?:token|access_token|auth|key|qrcode_key|cookie|sessdata|bili_jct|refresh_token|dedeuserid|dedeuserid__ckmd5|password|secret)\s*=\s*)([^&\s;,""'`]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex SecretHeaderPattern = new(
            @"(\b(?:Cookie|Set-Cookie|Authorization|X-Access-Token)\s*:\s*)([^\r\n]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex SecretJsonFieldPattern = new(
            @"(""(?:qrcode_key|SESSDATA|bili_jct|DedeUserID|DedeUserID__ckMd5|Cookie|Set-Cookie|Authorization|X-Access-Token|access_token|refresh_token|password|secret)""\s*:\s*"")([^""]*)("")",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Bootstrap()
        {
            if (Instance) return;
            var go = new GameObject("ABPlayerFieldDebugRecorder");
            DontDestroyOnLoad(go);
            Instance = go.AddComponent<FieldDebugRecorder>();
        }

        public static void Toggle()
        {
            if (!Instance) Bootstrap();
            if (!Instance) return;
            if (Instance.state == FieldDebugState.Idle) Instance.StartSession();
            else if (Instance.state == FieldDebugState.Recording || Instance.state == FieldDebugState.RequestingPermission)
                Instance.StopSession("user_toggle");
        }

        public static void RecordHttp(bool avm, string method, string path, long statusCode, long elapsedMs, bool ok, string error)
        {
            RecordHttp(avm ? "avm" : "spatial", method, path, statusCode, elapsedMs, ok, error);
        }

        public static void RecordHttp(string service, string method, string path, long statusCode, long elapsedMs, bool ok, string error)
        {
            if (!Instance || Instance.state == FieldDebugState.Idle) return;
            Instance.OnHttpCompleted(string.IsNullOrEmpty(service) ? "http" : service, method, path, statusCode, elapsedMs, ok, error);
        }

        public static void RecordCustomEvent(string kind, object payload)
        {
            if (!Instance || Instance.state == FieldDebugState.Idle) return;
            Instance.WriteEvent(kind, payload);
        }

        void StartSession()
        {
            if (state != FieldDebugState.Idle) return;

            startedUtc = DateTime.UtcNow;
            string rootDir = Path.Combine(Application.persistentDataPath, "FieldDebug");
            string baseId = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
            sessionId = baseId;
            sessionDir = Path.Combine(rootDir, sessionId);
            int suffix = 2;
            while (Directory.Exists(sessionDir))
            {
                sessionId = $"{baseId}_{suffix++}";
                sessionDir = Path.Combine(rootDir, sessionId);
            }
            mp4Path = Path.Combine(sessionDir, "screen.mp4");

            try
            {
                Directory.CreateDirectory(sessionDir);
                unityLogWriter = new StreamWriter(Path.Combine(sessionDir, "unity.log"), false, Utf8NoBom) { AutoFlush = false };
                eventsWriter = new StreamWriter(Path.Combine(sessionDir, "events.jsonl"), false, Utf8NoBom) { AutoFlush = false };
            }
            catch (Exception ex)
            {
                Debug.LogError("[FieldDebug] Failed to create session directory: " + ex);
                CatalogHomeView.Instance?.Feedback("诊断目录创建失败：" + ex.Message);
                CloseWriters();
                return;
            }

            errorCount = warningCount = exceptionCount = hitchCount = httpCount = httpFailCount = 0;
            worstFrameMs = 0f;
            failedHttpSummaries.Clear();
            topErrorSummaries.Clear();
            secondFrameMs.Clear();
            while (pendingUnityLogs.TryDequeue(out _)) { }
            lastUiSig = lastRaySig = lastVideoSig = lastJobsSig = lastSelectedGo = lastEnvSig = "";
            lastHeadMoving = false;
            hasLastHeadMoving = false;
            lastLoggedVideoPosMs = -10000;
            lastPerfRenderCount = SharedOVROverlayCanvas.RenderCount;
            lastPerfCursorRenderCount = SharedOVROverlayCanvas.CursorRenderCount;
            SharedOVROverlayCanvas.ConsumeUiDirtySummary();
            videoStatus = "requesting";
            videoResolution = "";
            startedEpochSec = Math.Round(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0, 3);
            videoStartedEpochSec = 0.0;

            recordStartedRealtime = Time.realtimeSinceStartup;
            nextPerfAt = recordStartedRealtime + 1f;
            nextFlushAt = recordStartedRealtime + 1f;
            nextStatePollAt = recordStartedRealtime;
            nextVideoPosAt = recordStartedRealtime + 2f;

            Application.logMessageReceivedThreaded += OnUnityLog;
            SetState(FieldDebugState.RequestingPermission);

            bool telemetryStarted = FieldDebugAndroidBridge.StartTelemetry(sessionDir);
            WriteEvent("session_start", BuildSnapshot("start"));
            WriteEvent("vrapi_telemetry", new
            {
                started = telemetryStarted,
                status = FieldDebugAndroidBridge.GetTelemetryStatus()
            });

            // Low-overhead diagnostic profile: 640x360 @ 30fps, 1.5 Mbps H.264 saved locally on headset
            // so visual judder/scroll jumps correlate cleanly with VrApi without saturating Quest 3 GPU.
            bool startedNative = FieldDebugAndroidBridge.Start(mp4Path, 640, 360, 30, 1_500_000);
            nativeState = FieldDebugAndroidBridge.GetState();
            if (!startedNative)
            {
                videoStatus = "start_failed:" + FieldDebugAndroidBridge.GetLastError();
                WriteEvent("screen_rec", new { status = videoStatus });
                SetState(FieldDebugState.Recording);
                CatalogHomeView.Instance?.Feedback("录屏未启动（" + videoStatus + "），已开启 VrApi + 全量运行日志");
            }
            else if (nativeState == NativeRecState.Recording)
            {
                videoResolution = FieldDebugAndroidBridge.GetRecordedResolution();
                long epochMs = FieldDebugAndroidBridge.GetStartedEpochMs();
                if (epochMs > 0) videoStartedEpochSec = Math.Round(epochMs / 1000.0, 3);
                videoStatus = "recording";
                WriteEvent("screen_rec", new { status = videoStatus, resolution = videoResolution, videoStartedEpoch = videoStartedEpochSec });
                SetState(FieldDebugState.Recording);
                CatalogHomeView.Instance?.Feedback($"开始轻量诊断录制（{videoResolution} + VrApi + 日志）");
            }
            else
            {
                WriteEvent("screen_rec", new { status = "awaiting_permission" });
                CatalogHomeView.Instance?.Feedback("请在系统弹窗中确认允许录屏…");
            }
            FlushWriters();
        }

        void StopSession(string reason)
        {
            if (state == FieldDebugState.Idle || state == FieldDebugState.Finalizing) return;
            SetState(FieldDebugState.Finalizing);
            WriteEvent("session_stopping", new { reason, elapsedSec = Math.Round(Time.realtimeSinceStartup - recordStartedRealtime, 2) });
            FieldDebugAndroidBridge.Stop();
            StartCoroutine(FinalizeRoutine(reason));
        }

        IEnumerator FinalizeRoutine(string reason)
        {
            float deadline = Time.realtimeSinceStartup + 2.0f;
            while (FieldDebugAndroidBridge.GetState() != NativeRecState.Idle && Time.realtimeSinceStartup < deadline)
                yield return null;
            CompleteFinalize(reason, true);
        }

        void CompleteFinalize(string reason, bool showToast)
        {
            if (state == FieldDebugState.Idle) return;

            DrainUnityLogs();
            Application.logMessageReceivedThreaded -= OnUnityLog;
            FieldDebugAndroidBridge.StopTelemetry();

            string nativeErr = FieldDebugAndroidBridge.GetLastError();
            string telemetryStatus = FieldDebugAndroidBridge.GetTelemetryStatus();
            int vrapiCount = FieldDebugAndroidBridge.GetVrApiCount();
            int nativeLogCount = FieldDebugAndroidBridge.GetNativeLogCount();
            string telemetrySummaryRaw = FieldDebugAndroidBridge.GetTelemetrySummaryJson();
            JObject telemetrySummary = null;
            if (!string.IsNullOrEmpty(telemetrySummaryRaw))
            {
                try { telemetrySummary = JObject.Parse(telemetrySummaryRaw); }
                catch { }
            }
            if (videoStartedEpochSec <= 0.0)
            {
                long epochMs = FieldDebugAndroidBridge.GetStartedEpochMs();
                if (epochMs > 0) videoStartedEpochSec = Math.Round(epochMs / 1000.0, 3);
            }
            double endedEpochSec = Math.Round(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0, 3);
            long mp4Bytes = File.Exists(mp4Path) ? new FileInfo(mp4Path).Length : 0L;
            if (mp4Bytes > 1024)
            {
                videoStatus = string.IsNullOrEmpty(nativeErr) ? "saved" : "saved_with_note:" + nativeErr;
            }
            else if (!videoStatus.StartsWith("permission_", StringComparison.Ordinal) &&
                     !videoStatus.StartsWith("start_failed", StringComparison.Ordinal))
            {
                videoStatus = string.IsNullOrEmpty(nativeErr) ? "no_video_file" : nativeErr;
            }

            double durationSec = Math.Round(Math.Max(0f, Time.realtimeSinceStartup - recordStartedRealtime), 2);
            WriteEvent("session_stop", new
            {
                reason,
                durationSec,
                videoStatus,
                videoResolution,
                videoStartedEpoch = videoStartedEpochSec,
                mp4Bytes,
                telemetryStatus,
                vrapiSamples = vrapiCount,
                nativeLogLines = nativeLogCount,
                errorCount,
                exceptionCount,
                warningCount,
                hitchCount,
                worstFrameMs = Math.Round(worstFrameMs, 1),
                httpCount,
                httpFailCount,
                finalSnapshot = BuildSnapshot("stop")
            });

            FlushWriters();
            CloseWriters();

            try
            {
                var meta = new JObject
                {
                    ["sessionId"] = sessionId,
                    ["startedUtc"] = startedUtc.ToString("O"),
                    ["endedUtc"] = DateTime.UtcNow.ToString("O"),
                    ["startedEpoch"] = startedEpochSec,
                    ["videoStartedEpoch"] = videoStartedEpochSec,
                    ["endedEpoch"] = endedEpochSec,
                    ["durationSeconds"] = durationSec,
                    ["stopReason"] = reason,
                    ["appIdentifier"] = Application.identifier,
                    ["appVersion"] = Application.version,
                    ["unityVersion"] = Application.unityVersion,
                    ["deviceModel"] = SystemInfo.deviceModel,
                    ["operatingSystem"] = SystemInfo.operatingSystem,
                    ["videoStatus"] = videoStatus,
                    ["videoResolution"] = videoResolution,
                    ["mp4Bytes"] = mp4Bytes,
                    ["telemetryStatus"] = telemetryStatus,
                    ["vrapiSamples"] = vrapiCount,
                    ["nativeLogLines"] = nativeLogCount,
                    ["vrapiSummary"] = telemetrySummary,
                    ["errorCount"] = errorCount,
                    ["exceptionCount"] = exceptionCount,
                    ["warningCount"] = warningCount,
                    ["hitchCount"] = hitchCount,
                    ["worstFrameMs"] = Math.Round(worstFrameMs, 2),
                    ["httpCount"] = httpCount,
                    ["httpFailCount"] = httpFailCount,
                    ["devicePath"] = sessionDir
                };
                File.WriteAllText(Path.Combine(sessionDir, "meta.json"), meta.ToString(Formatting.Indented), Utf8NoBom);

                var sb = new StringBuilder();
                sb.AppendLine($"ABPlayer Field Debug Report: {sessionId}");
                sb.AppendLine($"Duration: {durationSec:0.0}s | StopReason: {reason}");
                sb.AppendLine($"Device: {SystemInfo.deviceModel} | OS: {SystemInfo.operatingSystem}");
                sb.AppendLine($"Screen MP4: {videoStatus} ({videoResolution}, {mp4Bytes / 1024f:0.0} KB)");
                if (telemetrySummary != null && vrapiCount > 0)
                {
                    sb.AppendLine($"VrApi: {vrapiCount}s | avg {telemetrySummary["avgFps"]} / min {telemetrySummary["minFps"]} FPS | Stale {telemetrySummary["staleTotal"]} (maxBurst {telemetrySummary["staleMaxBurst"]}) | Tear {telemetrySummary["tearTotal"]} | avg App {telemetrySummary["avgAppMs"]}ms | GPU {telemetrySummary["avgGpuPct"]}% | minFree {telemetrySummary["minFreeMb"]}MB");
                }
                else
                {
                    sb.AppendLine($"VrApi: {telemetryStatus} (samples={vrapiCount}, nativeLines={nativeLogCount})");
                }
                sb.AppendLine($"Logs: {exceptionCount} exceptions, {errorCount} errors, {warningCount} warnings");
                sb.AppendLine($"Perf: {hitchCount} hitches (>22ms), worst frame = {worstFrameMs:0.0} ms");
                sb.AppendLine($"HTTP: {httpCount} total, {httpFailCount} failed");
                if (failedHttpSummaries.Count > 0)
                {
                    sb.AppendLine("--- Failed HTTP ---");
                    foreach (var line in failedHttpSummaries) sb.AppendLine("  " + line);
                }
                if (topErrorSummaries.Count > 0)
                {
                    sb.AppendLine("--- Top Errors / Exceptions ---");
                    foreach (var line in topErrorSummaries) sb.AppendLine("  " + line);
                }
                sb.AppendLine("Files: screen.mp4, vrapi.log, native.log, events.jsonl, unity.log, meta.json, summary.txt");
                sb.AppendLine("Path: " + sessionDir);
                File.WriteAllText(Path.Combine(sessionDir, "summary.txt"), sb.ToString(), Utf8NoBom);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[FieldDebug] Failed to write meta/summary: " + ex.Message);
            }

            nativeState = NativeRecState.Idle;
            SetState(FieldDebugState.Idle);

            if (showToast)
            {
                string mediaNote = mp4Bytes > 1024 ? $"录屏 {mp4Bytes / 1048576f:0.1}MB + 日志" : "全量日志";
                CatalogHomeView.Instance?.Feedback($"诊断包已保存（{mediaNote}）：FieldDebug/{sessionId}");
            }
        }

        void Update()
        {
            if (state == FieldDebugState.Idle || state == FieldDebugState.Finalizing) return;

            float now = Time.realtimeSinceStartup;
            DrainUnityLogs();

            // 1. Poll Android MediaProjection consent / active state
            var curNative = FieldDebugAndroidBridge.GetState();
            if (curNative != nativeState)
            {
                var prev = nativeState;
                nativeState = curNative;
                if (curNative == NativeRecState.Recording)
                {
                    videoResolution = FieldDebugAndroidBridge.GetRecordedResolution();
                    long epochMs = FieldDebugAndroidBridge.GetStartedEpochMs();
                    if (epochMs > 0) videoStartedEpochSec = Math.Round(epochMs / 1000.0, 3);
                    videoStatus = "recording";
                    WriteEvent("screen_rec", new { status = "recording", resolution = videoResolution, videoStartedEpoch = videoStartedEpochSec });
                    if (state == FieldDebugState.RequestingPermission)
                    {
                        SetState(FieldDebugState.Recording);
                        CatalogHomeView.Instance?.Feedback($"轻量诊断录屏已开始（{videoResolution} + VrApi + 日志）");
                    }
                    else StateChanged?.Invoke();
                }
                else if (curNative == NativeRecState.Idle && prev == NativeRecState.Requesting)
                {
                    string err = FieldDebugAndroidBridge.GetLastError();
                    videoStatus = string.IsNullOrEmpty(err) ? "permission_denied" : err;
                    WriteEvent("screen_rec", new { status = videoStatus });
                    SetState(FieldDebugState.Recording);
                    CatalogHomeView.Instance?.Feedback("录屏未授权，已继续记录全量运行日志");
                }
                else if (curNative == NativeRecState.Idle && prev == NativeRecState.Recording)
                {
                    string err = FieldDebugAndroidBridge.GetLastError();
                    string stopReason = string.IsNullOrEmpty(err) ? "stopped_externally" : err;
                    videoStatus = stopReason;
                    WriteEvent("screen_rec", new { status = "stopped", reason = stopReason });
                    StateChanged?.Invoke();
                }
            }

            if (state != FieldDebugState.Recording && state != FieldDebugState.RequestingPermission) return;

            // 2. Frame-time & hitch detection (> 22ms = >2 frames at 90Hz)
            float dtMs = Time.unscaledDeltaTime * 1000f;
            secondFrameMs.Add(dtMs);
            if (dtMs > worstFrameMs) worstFrameMs = dtMs;
            if (dtMs >= 22f && state == FieldDebugState.Recording)
            {
                hitchCount++;
                var home = CatalogHomeView.Instance;
                var player = MyVulkanSurfacePlugin.Instance;
                WriteEvent("hitch", new
                {
                    dtMs = Math.Round(dtMs, 1),
                    frame = Time.frameCount,
                    route = PlayerApp.GetViewModel()?.CurrentView.Value?.ViewType.ToString(),
                    source = home ? home.Source : null,
                    transition = home && home.Presentation ? home.Presentation.State.ToString() : null,
                    drawerOpen = home && home.Drawer && home.Drawer.IsOpen,
                    loading = player && player.IsLoading,
                    monoMb = Math.Round(Profiler.GetMonoUsedSizeLong() / 1048576d, 1)
                });
            }

            // 3. 10Hz high-signal UI / Raycast / Playback / Jobs state diff capture
            if (now >= nextStatePollAt)
            {
                nextStatePollAt = now + 0.1f;
                SampleRuntimeDiffs(now);
            }

            // 4. 1Hz performance summary
            if (now >= nextPerfAt)
            {
                nextPerfAt = now + 1f;
                if (secondFrameMs.Count > 0)
                {
                    secondFrameMs.Sort();
                    int n = secondFrameMs.Count;
                    float sum = 0f;
                    int over13_5ms = 0;
                    for (int i = 0; i < n; i++)
                    {
                        float ms = secondFrameMs[i];
                        sum += ms;
                        if (ms >= 13.5f) over13_5ms++;
                    }
                    float avg = sum / n;
                    float p95 = secondFrameMs[Mathf.Clamp((int)(n * 0.95f), 0, n - 1)];
                    float max = secondFrameMs[n - 1];
                    long curRender = SharedOVROverlayCanvas.RenderCount;
                    long curCursor = SharedOVROverlayCanvas.CursorRenderCount;
                    long cursorDelta = Math.Max(0L, curCursor - lastPerfCursorRenderCount);
                    long uiDelta = Math.Max(0L, (curRender - lastPerfRenderCount) - cursorDelta);
                    string dirtySources = SharedOVROverlayCanvas.ConsumeUiDirtySummary();
                    lastPerfRenderCount = curRender;
                    lastPerfCursorRenderCount = curCursor;
                    var player = MyVulkanSurfacePlugin.Instance;
                    WriteEvent("perf_1s", new
                    {
                        fps = n,
                        avgMs = Math.Round(avg, 1),
                        p95Ms = Math.Round(p95, 1),
                        maxMs = Math.Round(max, 1),
                        over13_5ms,
                        uiRedraws = uiDelta,
                        cursorRedraws = cursorDelta,
                        lastDirty = uiDelta > 0 ? SharedOVROverlayCanvas.LastUiDirtySource : "",
                        dirtySources = uiDelta > 0 ? dirtySources : "",
                        monoMb = Math.Round(Profiler.GetMonoUsedSizeLong() / 1048576d, 1),
                        allocMb = Math.Round(Profiler.GetTotalAllocatedMemoryLong() / 1048576d, 1),
                        posMs = player && player.HasFrame ? player.PositionMs : -1L,
                        rec = nativeState.ToString()
                    });
                    secondFrameMs.Clear();
                }
            }

            // 5. Periodic flush so unexpected crashes still retain recent logs
            if (now >= nextFlushAt)
            {
                nextFlushAt = now + 1.5f;
                FlushWriters();
            }
        }

        void SampleRuntimeDiffs(float now)
        {
            var vm = PlayerApp.GetViewModel();
            var home = CatalogHomeView.Instance;
            var route = vm?.CurrentView.Value?.ViewType.ToString() ?? "";

            // UI Route / Catalog / Drawer diff
            string filtersDesc = home?.State != null && home.State.Filters.Count > 0
                ? string.Join(",", home.State.Filters.Select(kv => kv.Key + "=" + string.Join("|", kv.Value)))
                : "";
            bool drawerOpen = home && home.Drawer && home.Drawer.IsOpen;
            string transState = home && home.Presentation ? home.Presentation.State.ToString() : "";
            int itemCount = home?.State?.Items?.Count ?? 0;
            int scrollBucket = home ? Mathf.RoundToInt(home.Offset / 120f) : 0;
            string uiSig = $"{route}|{home?.Source}|{home?.InTasks}|{home?.State?.Tab}|{home?.State?.Sort}|{home?.State?.Search}|{filtersDesc}|{drawerOpen}|{transState}|{itemCount}|{scrollBucket}";
            if (uiSig != lastUiSig)
            {
                lastUiSig = uiSig;
                WriteEvent("ui_state", new
                {
                    route,
                    source = home?.Source,
                    inTasks = home?.InTasks ?? false,
                    tab = home?.State?.Tab,
                    sort = home?.State?.Sort,
                    search = home?.State?.Search,
                    filters = filtersDesc,
                    items = itemCount,
                    loading = home?.State?.Loading ?? false,
                    drawerOpen,
                    transition = transState,
                    offset = home ? Math.Round(home.Offset, 0) : 0
                });
            }

            // Raycast & UGUI selection diff (catches ray misses/steals immediately)
            var common = ABPlayer.Interaction.CommonData.Instance;
            string RayTag(RayInteractor r)
            {
                if (!r || !r.isActiveAndEnabled) return "-";
                string hit = r.Interactable ? r.Interactable.name : "none";
                return r.State + ":" + hit;
            }
            string raySig = common
                ? $"L={RayTag(common.leftControllerRayInteractor)}|R={RayTag(common.rightControllerRayInteractor)}|LH={RayTag(common.leftHandRayInteractor)}|RH={RayTag(common.rightHandRayInteractor)}"
                : "";
            string selectedGo = EventSystem.current && EventSystem.current.currentSelectedGameObject
                ? EventSystem.current.currentSelectedGameObject.name : "";
            if (raySig != lastRaySig || selectedGo != lastSelectedGo)
            {
                lastRaySig = raySig;
                lastSelectedGo = selectedGo;
                WriteEvent("ray_state", new { rays = raySig, selected = selectedGo });
            }

            // Virtual Environment, Foveation & Head-Motion diff
            var envMgr = VirtualEnvironmentManager.Instance;
            string envId = envMgr && envMgr.ActiveDescriptor ? envMgr.ActiveDescriptor.id : "passthrough";
            string targetEnvId = envMgr && envMgr.TargetDescriptor ? envMgr.TargetDescriptor.id : "";
            bool envPassthrough = !VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible || VirtualEnvironmentManager.KeepPassthroughVisible;
            bool seated = FixedVenueAdapter.IsSeated;
            bool holePunch = VirtualEnvironmentManager.RequiresUnderlayHolePunch;
            string fovMode = Application.platform == RuntimePlatform.Android && OVRManager.display != null
                ? $"{OVRManager.foveatedRenderingLevel}:{(OVRManager.useDynamicFoveatedRendering ? "D" : "S")}"
                : "none";
            string envSig = $"{envId}|{targetEnvId}|{envPassthrough}|{seated}|{holePunch}|{fovMode}";
            if (envSig != lastEnvSig)
            {
                lastEnvSig = envSig;
                WriteEvent("env_state", new
                {
                    envId,
                    targetEnvId,
                    passthrough = envPassthrough,
                    seated,
                    holePunch,
                    foveation = fovMode
                });
            }

            bool headMoving = PassthroughFrostedPanel.IsHeadMovingNow();
            if (!hasLastHeadMoving || headMoving != lastHeadMoving)
            {
                hasLastHeadMoving = true;
                lastHeadMoving = headMoving;
                WriteEvent("head_motion", new { moving = headMoving });
            }

            // Video Player & 2D<->3D conversion diff
            var player = MyVulkanSurfacePlugin.Instance;
            var mgr = PlayerApp.GetVideoPlayerManager();
            if (player)
            {
                string vSig = $"{player.currentTrackedContentId}|{player.currentTrackedPlaySessionId}|{player.HasFrame}|{player.IsPlaying.Value}|{player.IsLoading}|{player.StereoLayout}|{mgr?.DisplaysStereo}|{player.CanSeek}|{player.SecondaryReady}|{mgr?.ConversionLabel}|{mgr?.ConversionMessage}|{player.PlaybackError}|{player.FlatOverlayVisible}|{player.ActiveVideoWidth}x{player.ActiveVideoHeight}|{player.IsOnDevice3DRequested}|{player.OnDevice3DOverlayActive}|{player.OnDevice3DActive}|{player.IsPanoMode.Value}";
                if (vSig != lastVideoSig)
                {
                    lastVideoSig = vSig;
                    lastLoggedVideoPosMs = player.PositionMs;
                    nextVideoPosAt = now + 2f;
                    WriteEvent("video_state", new
                    {
                        content = player.currentTrackedContentId,
                        session = player.currentTrackedPlaySessionId,
                        hasFrame = player.HasFrame,
                        playing = player.IsPlaying.Value,
                        loading = player.IsLoading,
                        posMs = player.PositionMs,
                        durMs = player.currentTrackedDurationMs,
                        vidW = player.ActiveVideoWidth,
                        vidH = player.ActiveVideoHeight,
                        stereoLayout = player.StereoLayout,
                        displaysStereo = mgr?.DisplaysStereo ?? false,
                        req3D = player.IsOnDevice3DRequested,
                        overlay3D = player.OnDevice3DOverlayActive,
                        active3D = player.OnDevice3DActive,
                        pano = player.IsPanoMode.Value,
                        canSeek = player.CanSeek,
                        secondaryReady = player.SecondaryReady,
                        convLabel = mgr?.ConversionLabel,
                        convMsg = mgr?.ConversionMessage,
                        error = player.PlaybackError,
                        flatVisible = player.FlatOverlayVisible,
                        aspect = Math.Round(player.AspectRatio.Value, 3)
                    });
                }
                else if (player.HasFrame && (now >= nextVideoPosAt || Math.Abs(player.PositionMs - lastLoggedVideoPosMs) > 2500))
                {
                    bool jumped = Math.Abs(player.PositionMs - lastLoggedVideoPosMs) > 2500;
                    lastLoggedVideoPosMs = player.PositionMs;
                    nextVideoPosAt = now + 2f;
                    WriteEvent(jumped ? "video_seek_or_jump" : "video_pos", new
                    {
                        posMs = player.PositionMs,
                        durMs = player.currentTrackedDurationMs,
                        playing = player.IsPlaying.Value,
                        stereo = mgr?.DisplaysStereo ?? false
                    });
                }
            }

            // Spatial Repository jobs diff
            var repo = home?.Repository;
            if (repo != null)
            {
                var jobsList = repo.Jobs.ToList();
                string jSig = $"{jobsList.Count}|{repo.ActiveCount}|{repo.ConnectionMessage}|" +
                    string.Join(";", jobsList.Select(j => $"{j.Id}:{j.State}:{Mathf.FloorToInt(j.Progress * 20)}:{j.Retained}:{j.HasRetention}:{j.Error}"));
                if (jSig != lastJobsSig)
                {
                    lastJobsSig = jSig;
                    WriteEvent("jobs_state", new
                    {
                        count = jobsList.Count,
                        active = repo.ActiveCount,
                        capacity = repo.Capacity,
                        connMsg = repo.ConnectionMessage,
                        items = jobsList.Take(20).Select(j => new
                        {
                            id = j.Id,
                            src = j.Media?.Source,
                            state = j.State,
                            stage = j.Stage,
                            pct = Mathf.RoundToInt(j.Progress * 100),
                            retained = j.Retained,
                            hasLock = j.HasRetention,
                            err = j.Error
                        }).ToArray()
                    });
                }
            }
        }

        void OnHttpCompleted(string service, string method, string path, long statusCode, long elapsedMs, bool ok, string error)
        {
            httpCount++;
            string cleanPath = SanitizeRoutePath(path);
            string cleanError = string.IsNullOrEmpty(error) ? null : SanitizeUrl(error);
            if (!ok)
            {
                httpFailCount++;
                if (failedHttpSummaries.Count < 30)
                    failedHttpSummaries.Add($"{service.ToUpperInvariant()} {method} {cleanPath} -> HTTP {statusCode} ({elapsedMs}ms) {cleanError}");
            }
            WriteEvent("http", new
            {
                service,
                method,
                path = cleanPath,
                code = statusCode,
                ms = elapsedMs,
                ok,
                error = cleanError
            });
        }

        void OnUnityLog(string condition, string stackTrace, LogType type)
        {
            string stamp = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            string cleanCondition = SanitizeUrl(condition);
            if (type == LogType.Exception) exceptionCount++;
            else if (type == LogType.Error || type == LogType.Assert) errorCount++;
            else if (type == LogType.Warning) warningCount++;

            if ((type == LogType.Exception || type == LogType.Error) && topErrorSummaries.Count < 25)
            {
                string firstLine = cleanCondition.Split('\n')[0];
                topErrorSummaries.Add($"[{stamp}] {type}: {firstLine}");
            }

            var sb = new StringBuilder(256);
            sb.Append('[').Append(stamp).Append("] [").Append(type).Append("] ").Append(cleanCondition);
            if (type != LogType.Log && !string.IsNullOrEmpty(stackTrace))
            {
                sb.Append('\n').Append(SanitizeUrl(stackTrace.TrimEnd()));
            }
            pendingUnityLogs.Enqueue(sb.ToString());
        }

        void DrainUnityLogs()
        {
            if (unityLogWriter == null) return;
            while (pendingUnityLogs.TryDequeue(out string line))
            {
                unityLogWriter.WriteLine(line);
            }
        }

        void WriteEvent(string kind, object data)
        {
            if (eventsWriter == null) return;
            try
            {
                var entry = new JObject
                {
                    ["t"] = Math.Round(Mathf.Max(0f, Time.realtimeSinceStartup - recordStartedRealtime), 3),
                    ["epoch"] = Math.Round(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0, 3),
                    ["ts"] = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
                    ["kind"] = kind,
                    ["data"] = data != null ? JToken.FromObject(data) : JValue.CreateNull()
                };
                eventsWriter.WriteLine(SanitizeUrl(entry.ToString(Formatting.None)));
            }
            catch { }
        }

        object BuildSnapshot(string phase)
        {
            var home = CatalogHomeView.Instance;
            var net = PlayerApp.GetNetworkManager();
            var repo = home?.Repository;
            var envMgr = VirtualEnvironmentManager.Instance;
            var player = MyVulkanSurfacePlugin.Instance;
            return new
            {
                phase,
                app = Application.identifier,
                version = Application.version,
                unity = Application.unityVersion,
                device = SystemInfo.deviceModel,
                os = SystemInfo.operatingSystem,
                screen = $"{Screen.width}x{Screen.height}",
                envId = envMgr && envMgr.ActiveDescriptor ? envMgr.ActiveDescriptor.id : "passthrough",
                seated = FixedVenueAdapter.IsSeated,
                vidW = player ? player.ActiveVideoWidth : 0,
                vidH = player ? player.ActiveVideoHeight : 0,
                req3D = player && player.IsOnDevice3DRequested,
                overlay3D = player && player.OnDevice3DOverlayActive,
                spatialOrigin = net ? net.spatialOrigin : null,
                avmOrigin = net ? net.avmOrigin : null,
                frostedTheme = UIThemeManager.IsFrostedTheme,
                passthroughCameraAuthorized = PassthroughCameraCaptureManager.CanUseCameras,
                source = home?.Source,
                inTasks = home?.InTasks ?? false,
                tab = home?.State?.Tab,
                drawerOpen = home && home.Drawer && home.Drawer.IsOpen,
                favoritesCount = repo != null ? repo.Favorites.Count() : 0,
                jobsCount = repo != null ? repo.Jobs.Count() : 0,
                capacity = repo?.Capacity,
                relight = Relighted.GetRelightDiagnostics(),
                prefs = ReadSanitizedPrefs()
            };
        }

        static Dictionary<string, string> ReadSanitizedPrefs()
        {
            var dict = new Dictionary<string, string>();
            void AddStr(string k) { if (PlayerPrefs.HasKey(k)) dict[k] = PlayerPrefs.GetString(k, ""); }
            void AddInt(string k) { if (PlayerPrefs.HasKey(k)) dict[k] = PlayerPrefs.GetInt(k).ToString(CultureInfo.InvariantCulture); }
            void AddFloat(string k) { if (PlayerPrefs.HasKey(k)) dict[k] = PlayerPrefs.GetFloat(k).ToString("0.###", CultureInfo.InvariantCulture); }

            AddStr("spatial_origin");
            AddStr("avm_origin");
            AddStr("ABPlayer.Catalog.Source");
            AddStr("ABPlayer.Catalog.ResumeIndex");
            AddFloat("ABPlayer.EnvironmentBrightness");
            AddInt(Relighted.IMMERSIVE_RELIGHT_PREFS_KEY);
            AddInt(Relighted.OUTWARD_FEATHER_PREFS_KEY);
            AddInt(Relighted.FEATHER_LINK_3D_PREFS_KEY);
            AddStr("ABPlayer.Picture.Settings");

            if (PlayerPrefs.HasKey(CatalogFavorites.DefaultPrefsKey))
                dict["favorites.len"] = PlayerPrefs.GetString(CatalogFavorites.DefaultPrefsKey, "").Length.ToString(CultureInfo.InvariantCulture);
            return dict;
        }

        static string SanitizeRoutePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string trimmed = path.Trim();
            string routeOnly = trimmed;
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var abs))
                routeOnly = abs.AbsolutePath ?? "/";
            else
            {
                int qIdx = trimmed.IndexOf('?');
                if (qIdx >= 0) routeOnly = trimmed.Substring(0, qIdx);
            }
            // Auth/login endpoints record ONLY safe route names without any query parameters.
            if (routeOnly.IndexOf("/passport-login/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                routeOnly.IndexOf("/auth/bilibili/", StringComparison.OrdinalIgnoreCase) >= 0)
                return routeOnly;
            return SanitizeUrl(trimmed);
        }

        internal static string SanitizeUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return "";
            string s = SecretQueryPattern.Replace(url, "$1[REDACTED]");
            s = SecretHeaderPattern.Replace(s, "$1[REDACTED]");
            s = SecretJsonFieldPattern.Replace(s, "$1[REDACTED]$3");
            return s;
        }

        void FlushWriters()
        {
            DrainUnityLogs();
            try { unityLogWriter?.Flush(); } catch { }
            try { eventsWriter?.Flush(); } catch { }
        }

        void CloseWriters()
        {
            try { unityLogWriter?.Dispose(); } catch { }
            try { eventsWriter?.Dispose(); } catch { }
            unityLogWriter = null;
            eventsWriter = null;
        }

        void SetState(FieldDebugState next)
        {
            if (state == next) return;
            state = next;
            StateChanged?.Invoke();
        }

        void OnApplicationPause(bool paused)
        {
            if (paused && state != FieldDebugState.Idle)
            {
                WriteEvent("app_lifecycle", new { paused = true });
                FlushWriters();
            }
            else if (!paused && state != FieldDebugState.Idle)
            {
                WriteEvent("app_lifecycle", new { paused = false });
            }
        }

        void OnApplicationQuit()
        {
            if (state != FieldDebugState.Idle && state != FieldDebugState.Finalizing)
            {
                FieldDebugAndroidBridge.Stop();
                FieldDebugAndroidBridge.StopTelemetry();
                CompleteFinalize("app_quit", false);
            }
        }

        void OnDestroy()
        {
            if (Instance == this)
            {
                if (state != FieldDebugState.Idle)
                {
                    if (state != FieldDebugState.Finalizing) FieldDebugAndroidBridge.Stop();
                    CompleteFinalize("destroyed", false);
                }
                Instance = null;
            }
        }
    }
}
#endif
