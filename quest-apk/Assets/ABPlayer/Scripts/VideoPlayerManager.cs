using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEngine;
using ABPlayer.Models;

namespace ABPlayer
{
    public partial class VideoPlayerManager : MonoBehaviour
    {
        public ReactiveProperty<bool> isCurrentVideoReadyAndPlaying { get; } = new ReactiveProperty<bool>(false);
        public Feed CurrentPlayingFeed { get; private set; }
        public int CurrentPlayingIndex { get; private set; } = -1;
        public bool PreferFlatPreviewForCurrentFeed { get; set; }
        public int PlaybackSessionGeneration { get; private set; }
        public PlaybackSourceDescriptor ActiveSourceDescriptor => originalDescriptor;
        public IReadOnlyList<PlaybackQualityOption> AvailableQualities => originalDescriptor?.Qualities;
        bool HasAvmParts => ticket?.Parts != null && ticket.Parts.Count > 0;
        public int CurrentPartIndex => HasAvmParts
            ? (ticket.Index >= 0 && ticket.Index < ticket.Parts.Count ? ticket.Index : -1)
            : (onlinePartIndex >= 0 && onlinePartIndex < onlineParts.Count ? onlinePartIndex : -1);
        public int SelectedPartIndex => (pendingPartIndex >= 0 && pendingPartIndex < PartCount)
            ? pendingPartIndex : CurrentPartIndex;
        public int CurrentFileId => ticket?.CurrentFileId ?? 0;
        public long CurrentPartCid => (onlinePartIndex >= 0 && onlinePartIndex < onlineParts.Count)
            ? onlineParts[onlinePartIndex].Cid
            : (originalDescriptor?.Cid ?? CurrentPlayingFeed?.bilibiliCid ?? 0L);
        public int CurrentPartPage => (onlinePartIndex >= 0 && onlinePartIndex < onlineParts.Count)
            ? Math.Max(1, onlineParts[onlinePartIndex].Page)
            : (originalDescriptor != null && originalDescriptor.PartPage > 0
                ? originalDescriptor.PartPage
                : (CurrentPlayingFeed != null && CurrentPlayingFeed.requestedPart > 0 ? CurrentPlayingFeed.requestedPart : 1));
        public int PartCount => HasAvmParts ? ticket.Parts.Count : onlineParts.Count;
        public string CurrentPartLabel => HasAvmParts
            ? (CurrentPartIndex >= 0 ? FormatPartLabel(CurrentPartIndex) : "")
            : (onlinePartIndex >= 0 && onlinePartIndex < onlineParts.Count
                ? FormatOnlinePartLabel(onlineParts[onlinePartIndex], onlinePartIndex)
                : "");
        public string SelectedPartLabel
        {
            get
            {
                int idx = SelectedPartIndex;
                if (idx < 0) return "";
                return HasAvmParts
                    ? FormatPartLabel(idx)
                    : (idx < onlineParts.Count ? FormatOnlinePartLabel(onlineParts[idx], idx) : "");
            }
        }
        readonly List<string> partLabels = new();
        readonly List<PlaybackPartInfo> onlineParts = new();
        int onlinePartIndex = -1;
        int pendingPartIndex = -1;
        public IReadOnlyList<string> PartLabels => partLabels;
        public IReadOnlyList<PlaybackPartInfo> OnlineParts => onlineParts;
        public event Action PartsChanged;

        MyVulkanSurfacePlugin plugin;
        int selection;
        bool inFeed;
        bool resolving;
        bool reachedEnd;
        NetworkManager.AvmPlayback ticket;
        double watchedSeconds, nextSave, nextHeartbeatAt, resumeSeconds;
        Coroutine compatMonitor;
        double pendingCompatResumeSeconds;
        bool activeCompatProgressive;
        TopBarPanelView topBar;
        IDisposable viewSubscription;
        readonly Dictionary<string, double> recentPositions = new();
        bool currentPartNative, currentPartMonoOverride;
        int nativeStereoLayout = 1;
        bool explicitForce2D, pendingExplicitForce2D;
        bool manualProjectionOverride, manualStereoOverride;
        int autoReResolveCount;
        bool forceRefreshNextResolve;
        double originalDescriptorResolvedAt = -1d;
        string lastAppliedQualityKey = "auto";
        int autoPanoSettleFrames;
        bool autoPanoEvaluated;

        bool IsCurrentMediaNative => currentPartNative || (CurrentPlayingFeed?.catalogMedia?.Native == true && !currentPartMonoOverride);
        public bool IsLoadingVisual => inFeed && (resolving || (plugin && (plugin.IsLoading || plugin.resumeTransitionActive)));
        bool CanAutoFallbackTo2D() =>
            inFeed && plugin && plugin.PlaybackError != null && OrdinaryFlat && stereoFromConvertedTrack &&
            HasOriginal2DSource;
        bool CanRetryOriginal() => inFeed && plugin && plugin.PlaybackError != null && !resolving &&
            !retriedOriginal && !stereoFromConvertedTrack && lastValidMs > 0 && CurrentPlayingFeed.seekable &&
            HasOriginal2DSource && !IsExpiredOnlineHttpError();
        bool IsExpiredOnlineHttpError()
        {
            string code = plugin ? plugin.LastPlaybackErrorCode : null;
            if (string.IsNullOrEmpty(code)) return false;
            return code.IndexOf("HTTP_403", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   code.IndexOf("HTTP_410", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   code.IndexOf("HTTP_404", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        bool CanAutoReResolveExpiredOnline() =>
            inFeed && plugin && plugin.PlaybackError != null && !resolving &&
            CurrentPlayingFeed?.catalogMedia?.Source == "bilibili" &&
            !CurrentPlayingFeed.isExternalLaunch && PlaybackSourceResolverRegistry.Current != null &&
            autoReResolveCount < 1 && IsExpiredOnlineHttpError();
        public bool HasTerminalPlaybackError =>
            inFeed && plugin && !string.IsNullOrEmpty(plugin.PlaybackError) && !CanAutoFallbackTo2D() &&
            !CanAutoReResolveExpiredOnline() && !CanRetryOriginal();
        static string FormatPartLabel(int index) => $"Part {index + 1}";
        static bool HasPartPagePrefix(string raw, int page)
        {
            if (string.IsNullOrEmpty(raw)) return false;
            return raw.StartsWith($"P{page}", StringComparison.OrdinalIgnoreCase) ||
                   raw.StartsWith($"第{page}", StringComparison.Ordinal);
        }
        static string FormatOnlinePartLabel(PlaybackPartInfo part, int index)
        {
            int page = part != null && part.Page > 0 ? part.Page : (index + 1);
            string raw = part?.Label?.Trim() ?? "";
            if (string.IsNullOrEmpty(raw)) return $"P{page}";
            if (HasPartPagePrefix(raw, page))
                return raw.Length > 14 ? raw.Substring(0, 14) + "…" : raw;
            if (raw.Length > 12) raw = raw.Substring(0, 12) + "…";
            return $"P{page} {raw}";
        }
        public bool GetPartSummary(int index, out string title, out double durationSec)
        {
            title = "";
            durationSec = 0d;
            if (index < 0) return false;
            if (HasAvmParts)
            {
                if (index >= ticket.Parts.Count) return false;
                var part = ticket.Parts[index];
                string file = !string.IsNullOrWhiteSpace(part?.Filename) ? $" · {part.Filename.Trim()}" : "";
                title = FormatPartLabel(index) + file;
                return true;
            }
            if (index < onlineParts.Count)
            {
                var part = onlineParts[index];
                int page = part != null && part.Page > 0 ? part.Page : (index + 1);
                string raw = part?.Label?.Trim() ?? "";
                if (string.IsNullOrEmpty(raw))
                    title = $"P{page}";
                else if (HasPartPagePrefix(raw, page))
                    title = raw;
                else
                    title = $"P{page} {raw}";
                durationSec = part != null && part.DurationSeconds > 0 ? part.DurationSeconds : 0d;
                return true;
            }
            return false;
        }

        void SetOnlineParts(IReadOnlyList<PlaybackPartInfo> parts, long activeCid, int activePage)
        {
            onlineParts.Clear();
            onlinePartIndex = -1;
            pendingPartIndex = -1;
            if (parts != null && parts.Count > 0)
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    if (parts[i] != null) onlineParts.Add(parts[i]);
                }
                if (activeCid > 0)
                    onlinePartIndex = onlineParts.FindIndex(p => p.Cid == activeCid);
                if (onlinePartIndex < 0 && activePage > 0)
                    onlinePartIndex = onlineParts.FindIndex(p => p.Page == activePage);
                if (onlinePartIndex < 0 && onlineParts.Count > 0)
                    onlinePartIndex = 0;
            }
            SyncPartLabelsAndNotify();
        }

        void SyncPartLabelsAndNotify()
        {
            partLabels.Clear();
            if (HasAvmParts)
            {
                for (int i = 0; i < ticket.Parts.Count; i++)
                    partLabels.Add(FormatPartLabel(i));
            }
            else if (onlineParts.Count > 0)
            {
                for (int i = 0; i < onlineParts.Count; i++)
                    partLabels.Add(FormatOnlinePartLabel(onlineParts[i], i));
            }
            PartsChanged?.Invoke();
        }
        static string ResumeKey(string id) => "ABPlayer.Catalog.Resume." + Hash128.Compute(id ?? "");
        string CurrentResumeIdentity(Feed feed, PlaybackSourceDescriptor descriptor = null)
        {
            var desc = descriptor ?? originalDescriptor ?? feed?.sourceDescriptor;
            if (desc != null && !string.IsNullOrWhiteSpace(desc.ContentKey))
            {
                string baseKey = desc.ContentKey.Trim();
                if (desc.Cid > 0) return baseKey + ":cid:" + desc.Cid;
                if (desc.PartPage > 1) return baseKey + ":p:" + desc.PartPage;
                return baseKey;
            }
            if (feed?.catalogMedia != null && !string.IsNullOrWhiteSpace(feed.catalogMedia.CanonicalKey))
            {
                string canonical = feed.catalogMedia.CanonicalKey;
                if (feed.bilibiliCid > 0) return canonical + ":cid:" + feed.bilibiliCid;
                if (feed.requestedPart > 1) return canonical + ":p:" + feed.requestedPart;
                return canonical;
            }
            return feed?.uuid ?? "";
        }
        double requestedResume;
        bool playIntent;
        [Flags] enum Suspension { None = 0, Application = 1, Window = 2, Vr = 4, Input = 8, Unmounted = 16 }
        Suspension suspended;

        void Awake()
        {
            plugin = FindFirstObjectByType<MyVulkanSurfacePlugin>(FindObjectsInactive.Include);
            topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
        }

        void Start()
        {
            plugin.OnPlaybackEndedEvent.AddListener(OnPartEnded);
            plugin.TrackSwitchCommitted += OnTrackCommitted;
            plugin.PlaybackRequested += DecoderOpened;
            viewSubscription = PlayerApp.GetViewModel()?.CurrentView.Subscribe(view =>
            {
                if (view?.IsFeedStream != true && inFeed) PauseOnLeaveFeedView();
            });
        }

        void OnEnable()
        {
            OVRManager.InputFocusLost += InputLost;
            OVRManager.InputFocusAcquired += InputAcquired;
            OVRManager.VrFocusLost += VrLost;
            OVRManager.VrFocusAcquired += VrAcquired;
            OVRManager.HMDUnmounted += Unmounted;
            OVRManager.HMDMounted += Mounted;
        }

        void OnDisable()
        {
            OVRManager.InputFocusLost -= InputLost;
            OVRManager.InputFocusAcquired -= InputAcquired;
            OVRManager.VrFocusLost -= VrLost;
            OVRManager.VrFocusAcquired -= VrAcquired;
            OVRManager.HMDUnmounted -= Unmounted;
            OVRManager.HMDMounted -= Mounted;
        }

        void InputLost() => SetSuspension(Suspension.Input, true);
        void InputAcquired() => SetSuspension(Suspension.Input, false);
        void VrLost() => SetSuspension(Suspension.Vr, true);
        void VrAcquired() => SetSuspension(Suspension.Vr, false);
        void Unmounted() => SetSuspension(Suspension.Unmounted, true);
        void Mounted() => SetSuspension(Suspension.Unmounted, false);
        void OnApplicationPause(bool paused) { if (paused) FlushPendingPrefs(); SetSuspension(Suspension.Application, paused); }
        void OnApplicationFocus(bool focus) => SetSuspension(Suspension.Window, !focus);

        void SetSuspension(Suspension reason, bool active)
        {
            if (Application.platform != RuntimePlatform.Android) return;
            bool wasSuspended = suspended != Suspension.None;
            suspended = active ? suspended | reason : suspended & ~reason;
            bool stop = suspended != Suspension.None;
            if (stop == wasSuspended) return;
            ABPlayer.Interaction.CommonData.GetInputDetector()?.SetSuspended(stop);
            if (!inFeed || !plugin) return;
            if (stop)
            {
                SaveProgress();
                plugin.Pause();
            }
            else if (playIntent && !resolving && !reachedEnd && plugin.PlaybackError == null) plugin.Play();
        }

        const string ResumeIndexKey = "ABPlayer.Catalog.ResumeIndex";
        const int MaxResumeKeys = 60;
        static void TrackResumeKey(string key, bool remove)
        {
            var raw = PlayerPrefs.GetString(ResumeIndexKey, "");
            var list = string.IsNullOrEmpty(raw) ? new List<string>() : new List<string>(raw.Split('\n'));
            list.RemoveAll(s => string.IsNullOrEmpty(s) || s == key);
            if (!remove) list.Add(key);
            while (list.Count > MaxResumeKeys)
            {
                PlayerPrefs.DeleteKey(list[0]);
                list.RemoveAt(0);
            }
            PlayerPrefs.SetString(ResumeIndexKey, string.Join("\n", list));
        }

        void Update()
        {
            if (pendingPrefsFlushAt >= 0 && Time.realtimeSinceStartupAsDouble >= pendingPrefsFlushAt)
                FlushPendingPrefs();
            if (refresh2D != null) return;
            if (inFeed && randomStreamActive) TickShortStream();
            if (inFeed) TickFlatPlayback();
            if (CanAutoFallbackTo2D())
            {
                PcFailed(PlaybackEvent.Error);
                return;
            }
            if (CanRetryOriginal())
            {
                // Re-open at most once per part. Keep its manual layout and bypass the failing PC cache.
                retriedOriginal = autoFallback2DUsed = true;
                resumeSeconds = requestedResume = RecoveryMs / 1000d;
                ClearLocalConversion();
                if (originalDescriptor?.HasVideo == true) OpenOriginalDescriptorWithCompat();
                else OpenDecoder(originalUrl);
                return;
            }
            if (CanAutoReResolveExpiredOnline())
            {
                autoReResolveCount++;
                switching = converting = false;
                ClearJumpStartHint();
                if (monitor != null) { StopCoroutine(monitor); monitor = null; }
                StopCompatMonitor();
                plugin.CancelSecondaryTrack();
                double resumeAt = RecoveryMs / 1000d;
                PlayerApp.GetNetworkManager()?.Catalog?.Bilibili?.InvalidateDashCache(originalDescriptor?.Bvid ?? "", CurrentPartCid);
                CurrentPlayingFeed.sourceDescriptor = null;
                selection++;
                resolving = true;
                RefreshPlaybackState();
                topBar?.ShowFeedback("播放地址已过期，正在自动刷新…", 2.4f);
                StartCoroutine(ReResolveExpiredOnlineSource(selection, CurrentPlayingFeed, CurrentPartPage, plugin.CurrentQualityKey ?? "auto", resumeAt));
                return;
            }
            if (plugin && plugin.PlaybackError != null && (switching || converting))
            {
                switching = converting = false;
                ClearJumpStartHint();
                if (monitor != null) { StopCoroutine(monitor); monitor = null; }
                StopCompatMonitor();
                plugin.CancelSecondaryTrack();
            }
            else if (plugin && plugin.PlaybackError != null && activeCompatProgressive)
            {
                StopCompatMonitor();
            }
            else if (switching && !IsCurrentMediaNative && plugin && plugin.SecondaryError != null)
            {
                ClearLocalConversion();
                PcFailed(PlaybackEvent.TrackFailed);
            }
            if (!inFeed || suspended != Suspension.None || !plugin.HasFrame) return;
            if (!plugin.resumeTransitionActive && !autoPanoEvaluated)
            {
                bool transitionOwnsPano = CatalogHomeView.Instance?.Presentation?.DrivesVideo == true;
                if (!transitionOwnsPano)
                {
                    if (autoPanoSettleFrames++ >= 1)
                    {
                        autoPanoEvaluated = true;
                        var pano = PlayerApp.GetPanoModeController();
                        if (pano && plugin.Projection != MyVulkanSurfacePlugin.VideoProjection.Flat &&
                            !PreferFlatPreviewForCurrentFeed && !plugin.IsPanoMode.Value)
                        {
                            pano.EnterPanoMode();
                        }
                    }
                }
            }
            if (resumeSeconds > 0 && plugin.currentTrackedDurationMs > 0 && plugin.CanSeek)
            {
                plugin.SeekToPositionForResume((float)(resumeSeconds * 1000 / plugin.currentTrackedDurationMs));
                resumeSeconds = 0;
            }
            if (!plugin.IsPlaying.Value || plugin.resumeTransitionActive) return;
            watchedSeconds += Math.Min(Time.unscaledDeltaTime, 1);
            double now = Time.realtimeSinceStartupAsDouble;
            if (now >= nextHeartbeatAt)
            {
                ReportBilibiliHeartbeat();
                nextHeartbeatAt = now + 15d;
            }
            if (now < nextSave) return;
            SaveProgress(flushDisk: false);
            nextSave = now + 5d;
        }

        IEnumerator ReResolveExpiredOnlineSource(int version, Feed feed, int partPage, string preferredQuality, double resumeAtSec)
        {
            var resolver = PlaybackSourceResolverRegistry.Current;
            if (resolver == null || feed?.catalogMedia == null)
            {
                if (version == selection)
                {
                    resolving = false;
                    RefreshPlaybackState();
                }
                yield break;
            }
            PlaybackSourceDescriptor refreshed = null;
            yield return resolver.ResolveOnlineSource(feed.catalogMedia, partPage, preferredQuality, d => refreshed = d, forceRefresh: true);
            if (version != selection || !inFeed || !ReferenceEquals(CurrentPlayingFeed, feed)) yield break;
            resolving = false;
            if (refreshed == null || !string.IsNullOrEmpty(refreshed.Error) || !refreshed.HasVideo)
            {
                plugin?.Fail(refreshed?.Error ?? "刷新播放地址失败");
                RefreshPlaybackState();
                yield break;
            }
            ApplyResolvedDescriptor(feed, refreshed, preserveExistingParts: true);
            resumeSeconds = requestedResume = resumeAtSec > 0.5 ? resumeAtSec : 0d;
            OpenDescriptorDecoder(refreshed);
        }

        void ReportBilibiliHeartbeat(long overridePlayedSeconds = -1L)
        {
            var feed = CurrentPlayingFeed;
            if (feed == null || feed.avmMovieId > 0 || feed.isExternalLaunch || resolving) return;
            if (overridePlayedSeconds < 0L)
            {
                if (!plugin || !plugin.HasFrame || plugin.resumeTransitionActive || resumeSeconds > 0d)
                    return;
                if (watchedSeconds <= 0.2d && plugin.PositionMs <= 0L)
                    return;
            }
            var bili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
            if (bili == null || !bili.LoggedIn) return;
            long aid = originalDescriptor != null && originalDescriptor.Aid > 0L ? originalDescriptor.Aid : feed.bilibiliAid;
            long cid = CurrentPartCid;
            if (aid <= 0L || cid <= 0L) return;
            long epId = originalDescriptor?.BilibiliEpisodeId ?? 0L;
            if (epId <= 0L && onlinePartIndex >= 0 && onlinePartIndex < onlineParts.Count)
                epId = onlineParts[onlinePartIndex].EpisodeId;
            long seasonId = originalDescriptor?.BilibiliSeasonId ?? 0L;
            long playedSec = overridePlayedSeconds >= 0L
                ? overridePlayedSeconds
                : (plugin ? Math.Max(0L, plugin.PositionMs / 1000L) : 0L);
            StartCoroutine(bili.ReportPlaybackHeartbeat(aid, cid, playedSec, epId, seasonId));
        }

        bool resumePrefsDirty;
        double pendingPrefsFlushAt = -1;
        void FlushPendingPrefs()
        {
            pendingPrefsFlushAt = -1;
            if (!resumePrefsDirty) return;
            bool persist = PlayerApp.GetNetworkManager()?.Connections.IsPreview == false;
            if (persist) PlayerPrefs.Save();
            resumePrefsDirty = false;
        }
        double ResolveAvmPositionForSave()
        {
            if (resumeSeconds > 0 || pendingCompatResumeSeconds > 0 ||
                (plugin && (plugin.resumeTransitionActive ||
                    plugin.LastResumeOutcome == "failed" ||
                    plugin.LastResumeOutcome == "timeout")))
                return requestedResume;
            return plugin ? plugin.PositionMs / 1000d : 0d;
        }

        void SaveProgress(bool ended = false, bool finished = false, bool flushDisk = true)
        {
            if (ticket == null)
            {
                if (CurrentPlayingFeed == null || CurrentPlayingFeed.avmMovieId > 0) return;
                if (ended || finished)
                {
                    long finalSec = finished && plugin && plugin.currentTrackedDurationMs > 0
                        ? Math.Max(0L, plugin.currentTrackedDurationMs / 1000L)
                        : -1L;
                    ReportBilibiliHeartbeat(finalSec);
                }
                if (CurrentPlayingFeed.isExternalLaunch) return;
                string resumeId = CurrentResumeIdentity(CurrentPlayingFeed);
                if (string.IsNullOrEmpty(resumeId) || resumeId.StartsWith("ext:", StringComparison.Ordinal)) return;
                string key = ResumeKey(resumeId);
                bool persist = PlayerApp.GetNetworkManager()?.Connections.IsPreview == false;
                if (finished)
                {
                    bool hadKey = persist && PlayerPrefs.HasKey(key);
                    recentPositions.Remove(key);
                    if (hadKey) { PlayerPrefs.DeleteKey(key); TrackResumeKey(key, true); resumePrefsDirty = true; }
                }
                else if (!reachedEnd && plugin.HasFrame && !plugin.resumeTransitionActive && resumeSeconds <= 0 &&
                         plugin.PositionMs > 0 && plugin.PositionMs < plugin.currentTrackedDurationMs)
                {
                    double sec = plugin.PositionMs / 1000d;
                    recentPositions[key] = sec;
                    if (persist) { PlayerPrefs.SetFloat(key, (float)sec); TrackResumeKey(key, false); resumePrefsDirty = true; }
                }
                if (persist && flushDisk && resumePrefsDirty) { PlayerPrefs.Save(); resumePrefsDirty = false; }
                return;
            }
            if (ticket.SessionClosed)
            {
                if (ended)
                {
                    ticket = null;
                    SyncPartLabelsAndNotify();
                }
                return;
            }
            double position = ResolveAvmPositionForSave();
            double watched = watchedSeconds > 0 ? watchedSeconds : (ended && position > 1 ? 0.2 : 0);
            PlayerApp.GetNetworkManager()?.SavePlayback(ticket, position,
                plugin.currentTrackedDurationMs / 1000d, watched, ended, finished);
            if (ended)
            {
                ticket = null;
                SyncPartLabelsAndNotify();
            }
        }

        void CloseCurrentAvmPartSession(bool finishedPart)
        {
            if (ticket == null || ticket.SessionClosed) return;
            double position = ResolveAvmPositionForSave();
            double duration = plugin ? plugin.currentTrackedDurationMs / 1000d : 0d;
            if (finishedPart && duration > 0d) position = duration;
            double watched = watchedSeconds > 0 ? watchedSeconds : (position > 1 ? 0.2 : 0);
            PlayerApp.GetNetworkManager()?.SavePlayback(ticket, position, duration, watched, ended: true, finished: false);
        }

        void OnPartEnded()
        {
            if (HasAvmParts && ticket.Index + 1 < ticket.Parts.Count)
            {
                if (SwitchPartCore(ticket.Index + 1, fromPartEnded: true)) return;
            }
            else if (!HasAvmParts && onlineParts.Count > 0 && onlinePartIndex >= 0 && onlinePartIndex + 1 < onlineParts.Count)
            {
                if (SwitchPartCore(onlinePartIndex + 1, fromPartEnded: true)) return;
            }
            SaveProgress(true, true);
            reachedEnd = true;
        }

        public bool SwitchPart(int index) => SwitchPartCore(index, fromPartEnded: false);

        bool SwitchPartCore(int index, bool fromPartEnded)
        {
            if (!inFeed || CurrentPlayingFeed == null || !plugin)
                return false;
            if (HasAvmParts)
            {
                if (index < 0 || index >= ticket.Parts.Count) return false;
                if (pendingPartIndex >= 0
                    ? index == pendingPartIndex
                    : (index == ticket.Index && !reachedEnd && plugin.PlaybackError == null))
                    return false;

                var part = ticket.Parts[index];
                var catalog = PlayerApp.GetNetworkManager();
                if (part == null || !catalog || CurrentPlayingFeed.avmMovieId <= 0 || part.Id <= 0)
                    return false;

                if (pendingPartIndex < 0 && (fromPartEnded || watchedSeconds > 0 || plugin.HasFrame))
                    CloseCurrentAvmPartSession(finishedPart: fromPartEnded);

                CancelResolution();
                pendingPartIndex = index;
                autoReResolveCount = 0;
                ClearLocalConversion();
                autoFallback2DUsed = false;

                reachedEnd = false;
                playIntent = true;
                resumeSeconds = requestedResume = 0d;
                watchedSeconds = 0d;
                nextSave = Time.realtimeSinceStartupAsDouble + 5d;
                plugin.BeginSelection(CurrentPlayingFeed.uuid);
                plugin.SetSeekAvailable(false);
                resolving = true;
                RefreshPlaybackState();
                SyncPartLabelsAndNotify();
                StartCoroutine(ResolveAndSwitchPart(selection, index, part.Id, fromPartEnded));
                return true;
            }

            if (onlineParts.Count == 0 || index < 0 || index >= onlineParts.Count)
                return false;
            if (pendingPartIndex >= 0
                ? index == pendingPartIndex
                : (index == onlinePartIndex && !reachedEnd && plugin.PlaybackError == null))
                return false;

            var targetPart = onlineParts[index];
            if (targetPart == null) return false;

            if (pendingPartIndex < 0)
            {
                if (fromPartEnded)
                    SaveProgress(ended: true, finished: true, flushDisk: false);
                else if (watchedSeconds > 0 || plugin.HasFrame)
                {
                    ReportBilibiliHeartbeat();
                    SaveProgress(ended: false, finished: false, flushDisk: false);
                }
            }

            CancelResolution();
            pendingPartIndex = index;
            autoReResolveCount = 0;
            ClearLocalConversion();
            autoFallback2DUsed = false;

            currentPartNative = false;
            currentPartMonoOverride = false;
            reachedEnd = false;
            playIntent = true;
            bool keepPc3D = stereoFromConvertedTrack && stereo && !explicitForce2D;
            if (stereoFromConvertedTrack)
            {
                stereo = false;
                stereoFromConvertedTrack = false;
                CurrentPlayingFeed.startStereo = false;
                CurrentPlayingFeed.stereo_mode = "mono";
                plugin.SetStereoLayout(0);
            }
            resumeSeconds = requestedResume = 0d;
            watchedSeconds = 0d;
            nextSave = Time.realtimeSinceStartupAsDouble + 5d;
            nextHeartbeatAt = Time.realtimeSinceStartupAsDouble + 15d;
            plugin.BeginSelection(CurrentPlayingFeed.uuid);
            plugin.SetSeekAvailable(false);
            resolving = true;
            RefreshPlaybackState();
            SyncPartLabelsAndNotify();
            StartCoroutine(ResolveAndSwitchOnlinePart(selection, index, targetPart, fromPartEnded, keepPc3D));
            return true;
        }

        IEnumerator ResolveAndSwitchOnlinePart(int version, int targetIndex, PlaybackPartInfo targetPart, bool fromPartEnded, bool keepPc3D)
        {
            var feed = CurrentPlayingFeed;
            var resolver = PlaybackSourceResolverRegistry.Current;
            PlaybackSourceDescriptor resolved = null;
            int reqPage = targetPart != null && targetPart.Page > 0 ? targetPart.Page : (targetIndex + 1);
            if (resolver != null && feed?.catalogMedia != null)
            {
                yield return resolver.ResolveOnlineSource(feed.catalogMedia, reqPage, plugin?.CurrentQualityKey ?? "auto", d => resolved = d);
            }
            else if (targetPart != null && !string.IsNullOrEmpty(targetPart.Url))
            {
                resolved = PlaybackSourceDescriptor.FromSingleUrl(
                    feed?.uuid ?? "", feed?.catalogMedia?.Source ?? "online", targetPart.Url,
                    bypassCache: true);
                resolved.PartPage = reqPage;
                resolved.Cid = targetPart.Cid;
            }
            if (version != selection || !inFeed || CurrentPlayingFeed == null) yield break;
            resolving = false;
            pendingPartIndex = -1;
            if (resolved == null || !string.IsNullOrEmpty(resolved.Error) || !resolved.HasVideo)
            {
                SyncPartLabelsAndNotify();
                plugin?.Fail(resolved?.Error ?? "分 P 切换失败");
                RefreshPlaybackState();
                yield break;
            }
            PlaybackSessionGeneration++;
            if (!manualProjectionOverride) feed.view_type = feed.catalogMedia?.Projection ?? "flat";
            BeginPart();
            if (keepPc3D) play3DClick = true;
            onlinePartIndex = targetIndex;
            feed.spatialCache = null;
            feed.requestedPart = reqPage;
            feed.bilibiliCid = resolved.Cid > 0 ? resolved.Cid : targetPart.Cid;
            ApplyResolvedDescriptor(feed, resolved, preserveExistingParts: true);
            double startPosSec = !fromPartEnded && resolved.StartPositionMs > 500L ? resolved.StartPositionMs / 1000d : 0d;
            double savedSec = LoadSavedResumeSeconds(feed, resolved);
            watchedSeconds = 0d;
            resumeSeconds = requestedResume = savedSec > 0.5 ? savedSec : startPosSec;
            nextSave = Time.realtimeSinceStartupAsDouble + 5d;
            nextHeartbeatAt = Time.realtimeSinceStartupAsDouble + 15d;
            if (stereoFromConvertedTrack && feed.spatialCache != null) OpenConvertedCacheDecoder(feed.spatialCache);
            else OpenDescriptorDecoder(resolved);
            SyncPartLabelsAndNotify();
        }

        IEnumerator ResolveAndSwitchPart(int version, int targetIndex, int targetFileId, bool fromPartEnded)
        {
            var catalog = PlayerApp.GetNetworkManager();
            if (!catalog || CurrentPlayingFeed == null) yield break;
            var reqFeed = new Feed
            {
                avmMovieId = CurrentPlayingFeed.avmMovieId,
                requestedPart = targetFileId
            };
            NetworkManager.AvmPlayback resolved = null;
            double? requestedStart = fromPartEnded ? 0d : (double?)null;
            yield return catalog.ResolvePlayback(reqFeed, plan => resolved = plan, startAt: requestedStart, populateSiblingParts: false);
            if (version != selection || !inFeed || CurrentPlayingFeed == null || ticket?.Parts == null ||
                targetIndex < 0 || targetIndex >= ticket.Parts.Count)
            {
                if (resolved != null) catalog.SavePlayback(resolved, resolved.ResumeSeconds, 0, 0, ended: true, finished: false);
                yield break;
            }
            resolving = false;
            pendingPartIndex = -1;
            if (resolved == null || !string.IsNullOrEmpty(resolved.Error) || resolved.CurrentPart == null ||
                resolved.CurrentFileId != targetFileId || string.IsNullOrEmpty(resolved.CurrentPart.Url) ||
                (!string.IsNullOrEmpty(ticket.VersionKey) && ticket.VersionKey != resolved.VersionKey) ||
                (!string.IsNullOrEmpty(ticket.LibraryId) && ticket.LibraryId != resolved.LibraryId))
            {
                SyncPartLabelsAndNotify();
                plugin?.Fail(resolved?.Error ?? "分段切换失败");
                RefreshPlaybackState();
                yield break;
            }
            PlaybackSessionGeneration++;
            if (resolved.Parts.Count == 1 && string.IsNullOrEmpty(resolved.VersionKey) && ticket.Parts.Count > 1)
            {
                // A legacy ticket only signs the requested part.
                ticket.Parts[targetIndex] = resolved.CurrentPart;
                ticket.StateUrl = resolved.StateUrl;
                ticket.SessionClosed = false;
                ticket.Index = targetIndex;
            }
            else ticket = resolved;
            CurrentPlayingFeed.requestedPart = targetFileId;
            CurrentPlayingFeed.avmFileId = targetFileId;
            watchedSeconds = 0d;
            resumeSeconds = requestedResume = !fromPartEnded && resolved.ResumeSeconds > 0.5 ? resolved.ResumeSeconds : 0d;
            nextSave = Time.realtimeSinceStartupAsDouble + 5d;
            if (!manualProjectionOverride) CurrentPlayingFeed.view_type = CurrentPlayingFeed.catalogMedia?.Projection ?? "flat";
            bool keepPc3D = stereoFromConvertedTrack && stereo && !explicitForce2D;
            BeginPart();
            if (keepPc3D) play3DClick = true;
            ApplyResolvedAvmPart(CurrentPlayingFeed, ticket, out string urlToOpen);
            OpenAvmPartUrl(urlToOpen);
            SyncPartLabelsAndNotify();
        }

        void OnApplicationQuit() { SaveProgress(true); FlushPendingPrefs(); }

        void OnDestroy()
        {
            StopCompatMonitor();
            FlushPendingPrefs();
            viewSubscription?.Dispose();
            if (plugin) plugin.TrackSwitchCommitted -= OnTrackCommitted;
            if (plugin) plugin.PlaybackRequested -= DecoderOpened;
            if (observedCache != null) observedCache.CacheRefreshed -= InvalidateMissingCache;
            if (plugin && plugin.OnPlaybackEndedEvent != null) plugin.OnPlaybackEndedEvent.RemoveListener(OnPartEnded);
        }

        public void PlayFeed(Feed feed, int index = 0, List<Feed> feedWindow = null)
        {
            if (feed == null) return;
            SaveProgress(ended: true, finished: false, flushDisk: false);
            CancelResolution();
            PlaybackSessionGeneration++;
            bool forceRefresh = forceRefreshNextResolve;
            forceRefreshNextResolve = false;
            autoReResolveCount = 0;
            bool sameMovie = inFeed && ReferenceEquals(CurrentPlayingFeed, feed);
            if (!sameMovie) BeginMovie(feed, pendingExplicitForce2D, pendingExplicit3D);
            pendingExplicit3D = false;
            onlineParts.Clear();
            onlinePartIndex = -1;
            pendingPartIndex = -1;
            pendingExplicitForce2D = false;
            PreferFlatPreviewForCurrentFeed = explicitForce2D && sourcePanorama;
            autoPanoSettleFrames = 0;
            autoPanoEvaluated = false;
            inFeed = true;
            ResetConversion(feed);
            playIntent = true;
            reachedEnd = false;
            resumeSeconds = watchedSeconds = 0;
            nextHeartbeatAt = Time.realtimeSinceStartupAsDouble + 15d;
            CurrentPlayingFeed = feed;
            observedCache = PlayerApp.GetNetworkManager()?.Catalog;
            if (observedCache != null) observedCache.CacheRefreshed += InvalidateMissingCache;
            CurrentPlayingIndex = index;
            plugin.BeginSelection(feed.uuid);
            if (!manualStereoOverride)
            {
                bool native = feed.catalogMedia?.Native ?? (Layout(feed.stereo_mode) != 0);
                ConfigureFlatStart(feed, native, native ? feed.catalogMedia?.Layout ?? feed.stereo_mode : "mono",
                    feed.spatialCache, resolved: false);
            }
            plugin.SetPlaybackSpeed(1.0f, persist: false);
            plugin.SetSeekAvailable(false);
            resolving = true;
            isCurrentVideoReadyAndPlaying.Value = false;
            Relighted.SetCurrentVideoSupportsFloorProjection(feed.SupportsFloorProjection());
            SetStereo(feed.stereo_mode);
            plugin.SetProjection(ProjectionOf(feed));
            topBar?.UpdateFeedInfo(feed);
            PlayerApp.GetPanoModeController()?.UpdateFeedInfo(feed);
            RefreshPlaybackState();
            StartCoroutine(OpenSelected(feed, selection, forceRefresh));
            if (!feed.seekable && feed.uuid != null && feed.uuid.StartsWith("spatial:", StringComparison.Ordinal))
            {
                var catalog = PlayerApp.GetNetworkManager();
                int version = selection;
                if (catalog) StartCoroutine(catalog.WatchSpatialCache(feed, () => version == selection && inFeed, error =>
                {
                    plugin.SetSeekAvailable(feed.seekable);
                    if (error != null) plugin.Fail(error);
                    else UpdateCacheLabel();
                }));
            }
        }

        static readonly Regex Vr360Name = new(
            @"(?:(?<![a-z0-9])vr[\s_-]*360(?![a-z0-9])|(?<![a-z0-9])360(?:[\s_-]*(?:vr|3d|sbs|lr|rl|tb|ou|3dh|3dv|mono|2d|over[\s_-]?under|top[\s_-]?bottom|side[\s_-]?by[\s_-]?side)(?![a-z0-9])|x180(?![a-z0-9])|\s*(?:(?:°|度)\s*(?:全景|vr|3d|sbs|lr|rl|tb|ou)|全景))|(?<![a-z0-9])(?:sbs|lr|rl|tb|ou|3dh|3dv|mono|equirect(?:angular)?|mkx)[\s_-]*360(?![a-z0-9]))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Vr180Name = new(
            @"(?:(?<![a-z0-9])vr[\s_-]*180(?![a-z0-9])|(?<![a-z0-9])180(?:[\s_-]*(?:vr|3d|sbs|lr|rl|tb|ou|3dh|3dv|mono|2d|over[\s_-]?under|top[\s_-]?bottom|side[\s_-]?by[\s_-]?side)(?![a-z0-9])|x180(?![a-z0-9])|\s*(?:(?:°|度)\s*(?:全景|vr|3d|sbs|lr|rl|tb|ou)|全景))|(?<![a-z0-9])(?:sbs|lr|rl|tb|ou|3dh|3dv|mono|half[\s_-]*equirect|equirect(?:angular)?|mkx)[\s_-]*180(?![a-z0-9])|(?<![a-z0-9])(?:mkx200|fisheye190|halfequirect)(?![a-z0-9]))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex OverUnderName = new(
            @"(?:^|[^a-z0-9])(?:ou|tb|3dv|over[\s_-]?under|top[\s_-]?bottom|half[\s_-]?ou|full[\s_-]?ou|half[\s_-]?tb|full[\s_-]?tb)(?=$|[^a-z0-9])|上下",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex SideBySideName = new(
            @"(?:^|[^a-z0-9])(?:sbs|lr|rl|3dh|side[\s_-]?by[\s_-]?side|half[\s_-]?sbs|full[\s_-]?sbs|hsbs|fsbs)(?=$|[^a-z0-9])|左右",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex MonoName = new(
            @"(?:^|[^a-z0-9])(?:mono|2d)(?=$|[^a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static void InferAvmFormat(Feed feed, NetworkManager.AvmPlayback plan, out string viewType, out string stereoMode, out bool isNativeStereo)
        {
            string formatName = plan?.CurrentFilename ?? "";
            if (string.IsNullOrWhiteSpace(formatName)) formatName = feed?.title ?? "";
            bool isVr = (plan != null && plan.IsVr) || Panoramic(feed?.catalogMedia?.Projection);

            bool match180 = !string.IsNullOrEmpty(formatName) && Vr180Name.IsMatch(formatName);
            bool match360 = !string.IsNullOrEmpty(formatName) && Vr360Name.IsMatch(formatName);
            bool matchTb = !string.IsNullOrEmpty(formatName) && OverUnderName.IsMatch(formatName);
            bool matchSbs = !string.IsNullOrEmpty(formatName) && SideBySideName.IsMatch(formatName);
            bool matchMono = !string.IsNullOrEmpty(formatName) && MonoName.IsMatch(formatName);
            bool explicitFlat2DPart = matchMono && !match180 && !match360 && !matchTb && !matchSbs;

            if (match360 && !match180)
                viewType = "360";
            else if (match180)
                viewType = "VR180";
            else if (explicitFlat2DPart)
                viewType = "flat";
            else if (!string.IsNullOrEmpty(feed?.catalogMedia?.Projection) &&
                     !string.Equals(feed.catalogMedia.Projection, "flat", StringComparison.OrdinalIgnoreCase))
                viewType = feed.catalogMedia.Projection;
            else if (isVr)
                viewType = "VR180";
            else
                viewType = "flat";

            if (matchTb)
                stereoMode = "tb";
            else if (matchSbs)
                stereoMode = "sbs";
            else if (matchMono)
                stereoMode = "mono";
            else if (feed?.catalogMedia != null && (feed.catalogMedia.Layout == "sbs" || feed.catalogMedia.Layout == "tb"))
                stereoMode = feed.catalogMedia.Layout;
            else if (isVr || match180 || match360)
                stereoMode = "sbs";
            else
                stereoMode = "mono";

            isNativeStereo = Layout(stereoMode) != 0 && (isVr || match180 || match360 || matchTb || matchSbs || feed?.catalogMedia?.Native == true);
        }

        void ApplyResolvedAvmPart(Feed feed, NetworkManager.AvmPlayback plan, out string urlToOpen)
        {
            var part = plan?.CurrentPart;
            int fileId = part?.Id ?? 0;
            string partUrl = part?.Url ?? "";
            InferAvmFormat(feed, plan, out string viewType, out string inferredStereo, out bool isNativeStereo);

            sourcePanorama |= Panoramic(viewType);
            // The drawer's explicit 2D correction is for mislabeled AVM files.
            // Keep the panorama exclusion even when the user corrects the projection.
            if (sourcePanorama && explicitForce2D)
            {
                manualProjectionOverride = manualStereoOverride = true;
                manualFormat = ManualFormat.Mono;
                feed.view_type = "flat";
                isNativeStereo = false;
                inferredStereo = "mono";
            }
            if (!manualProjectionOverride) feed.view_type = viewType;
            var repo = PlayerApp.GetNetworkManager()?.Catalog;
            SpatialCacheItem partCache = null;
            if (feed.catalogMedia != null) feed.catalogMedia.LibraryId = plan.LibraryId;
            if (!isNativeStereo && repo != null && feed.catalogMedia != null)
                partCache = repo.FindForPart(feed.catalogMedia, fileId, plan.Index, plan.Parts.Count);
            var explicitCache = feed.spatialCache != null && repo != null && !string.IsNullOrEmpty(feed.spatialCache.Id)
                ? (repo.FindJob(feed.spatialCache.Id) ?? feed.spatialCache)
                : feed.spatialCache;
            if (explicitCache?.Media?.FileId == fileId && explicitCache.Media.MovieId == feed.avmMovieId &&
                (explicitCache.Full || (play3DClick && explicitCache.Realtime)) && InLibrary(explicitCache, plan)) partCache = explicitCache;
            if (!InLibrary(partCache, plan)) partCache = null;
            feed.spatialCache = partCache;
            feed.avmFileId = fileId;
            if (part != null && part.DurationSeconds > 0d)
                feed.duration = (float)part.DurationSeconds;
            originalUrl = partUrl;
            originalDescriptor = BuildAvmDescriptor(feed, plan, partUrl);

            ConfigureFlatStart(feed, isNativeStereo, inferredStereo, partCache);
            urlToOpen = stereoFromConvertedTrack ? partCache.PlaybackHls : partUrl;
            feed.seekable = true;
            var projection = ProjectionOf(feed);
            Relighted.SetCurrentVideoSupportsFloorProjection(projection == MyVulkanSurfacePlugin.VideoProjection.Flat);
            plugin?.SetProjection(projection);
            PlayerApp.GetPanoModeController()?.SyncProjectionUI(projection);
        }

        PlaybackSourceDescriptor BuildAvmDescriptor(Feed feed, NetworkManager.AvmPlayback plan, string partUrl)
        {
            if (string.IsNullOrEmpty(partUrl)) return null;
            var network = PlayerApp.GetNetworkManager();
            var headers = network ? network.Connections.MediaHeaders(network.avmOrigin, partUrl) : null;
            var part = plan?.CurrentPart;
            int fileId = plan?.CurrentFileId ?? 0;
            bool isCompatHls = (!string.IsNullOrWhiteSpace(part?.CompatMode) &&
                !string.Equals(part.CompatMode, "direct", StringComparison.OrdinalIgnoreCase)) ||
                partUrl.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
            string mimeType = !string.IsNullOrWhiteSpace(part?.MimeType)
                ? part.MimeType
                : (isCompatHls ? "application/vnd.apple.mpegurl" : "");
            var desc = PlaybackSourceDescriptor.FromSingleUrl(
                contentKey: CatalogMedia.AvmPartUri(feed.avmMovieId, fileId),
                source: "local",
                url: partUrl,
                headers: headers,
                seekable: true,
                bypassCache: isCompatHls,
                cacheKey: "",
                strictOriginHeaders: true,
                mimeType: mimeType);
            if (desc.VideoTrack != null && part != null && part.BitrateBps > 0)
                desc.VideoTrack.Bandwidth = part.BitrateBps;
            desc.AvmMovieId = feed.avmMovieId;
            desc.AvmFileId = fileId;
            desc.Title = feed.title ?? "";
            desc.AllowPcRtx3D = true;
            return desc;
        }

        void OpenConvertedCacheDecoder(SpatialCacheItem item)
        {
            if (item == null) return;
            StopCompatMonitor();
            if (!item.Full && observedCache?.Spatial != null)
                StartCoroutine(observedCache.Spatial.Focus(item));
            OpenDecoder(item.PlaybackHls);
            realtimeTrack = item.Realtime ? plugin.CurrentTrackId : null;
            ApplyPartialOrFullSeekLimit(item);
            if (stereo && !item.Full) monitor = StartCoroutine(WatchFull(item, selection));
        }

        public static float ComputeCompatSeekCap(double readySeconds, double totalSeconds, bool complete)
        {
            if (complete) return 1f;
            if (totalSeconds <= 0.5d) return 0f;
            double safeEnd = Math.Max(0d, readySeconds - 2.0d);
            return Mathf.Clamp((float)(safeEnd / totalSeconds), 0f, 0.99f);
        }

        void StopCompatMonitor()
        {
            if (compatMonitor != null) { StopCoroutine(compatMonitor); compatMonitor = null; }
            pendingCompatResumeSeconds = 0d;
            activeCompatProgressive = false;
        }

        bool IsActiveCompatProgressivePart(NetworkManager.AvmPlayback.Part part) =>
            !stereoFromConvertedTrack && part != null && !string.IsNullOrEmpty(part.CompatStatusUrl) && !part.CompatReady;

        internal bool EnsureCompatMonitorAfter2DCommit()
        {
            var part = ticket?.CurrentPart;
            if (!IsActiveCompatProgressivePart(part) || originalDescriptor == null || !originalDescriptor.HasVideo ||
                !string.Equals(part.Url, originalDescriptor.PrimaryVideoUrl, StringComparison.Ordinal))
                return false;
            StopCompatMonitor();
            activeCompatProgressive = true;
            if (part.DurationSeconds > 0d && CurrentPlayingFeed != null)
                CurrentPlayingFeed.duration = (float)Math.Max(CurrentPlayingFeed.duration, part.DurationSeconds);
            plugin?.SetSeekLimit(true, ComputeCompatSeekCap(
                plugin != null ? plugin.NativeReportedDurationMs / 1000d : 0d,
                CurrentPlayingFeed != null ? CurrentPlayingFeed.duration : part.DurationSeconds,
                complete: false));
            compatMonitor = StartCoroutine(WatchCompatProgress(part, selection));
            return true;
        }

        void OpenOriginalDescriptorWithCompat()
        {
            StopCompatMonitor();
            var part = ticket?.CurrentPart;
            bool progressiveCompat = IsActiveCompatProgressivePart(part) &&
                originalDescriptor != null && originalDescriptor.HasVideo &&
                string.Equals(part.Url, originalDescriptor.PrimaryVideoUrl, StringComparison.Ordinal);
            if (!progressiveCompat)
            {
                OpenDescriptorDecoder(originalDescriptor);
                return;
            }
            // Hold resume outside OpenDescriptorDecoder so an ungenerated progressive HLS range
            // never triggers the 12s black-screen resume failure timeout.
            double deferredResume = resumeSeconds > 0.5d ? resumeSeconds : 0d;
            resumeSeconds = 0d;
            OpenDescriptorDecoder(originalDescriptor);
            activeCompatProgressive = true;
            pendingCompatResumeSeconds = deferredResume;
            plugin.SetSeekLimit(true, 0f);
            compatMonitor = StartCoroutine(WatchCompatProgress(part, selection));
        }

        IEnumerator WatchCompatProgress(NetworkManager.AvmPlayback.Part part, int stamp)
        {
            var net = PlayerApp.GetNetworkManager();
            if (!net || part == null || string.IsNullOrEmpty(part.CompatStatusUrl))
            {
                if (stamp == selection) { compatMonitor = null; activeCompatProgressive = false; }
                yield break;
            }
            // Single-headset UX: strictly enforce the 4s resume grace deadline BEFORE any auto-jump,
            // wait for both server segments and Media3's local timeline to cover the target, and only
            // unlock normalized full-range seek once Media3 has caught up to the full duration.
            double resumeGraceUntil = pendingCompatResumeSeconds > 0.5d ? Time.realtimeSinceStartupAsDouble + 4.0d : -1d;
            int startManualSeeks = plugin ? plugin.ManualSeekCount : 0;
            bool notifiedFallbackFromStart = false;
            double lastResumeSeekAt = -1d;
            bool serverComplete = false;
            double lastReadySec = 0d;
            double lastTotalSec = part.DurationSeconds;
            while (stamp == selection && inFeed && activeCompatProgressive && !stereoFromConvertedTrack &&
                   plugin && plugin.PlaybackError == null)
            {
                JObject json = null;
                bool ok = false;
                if (!serverComplete)
                {
                    yield return net.ReadAvmCompatStatus(part.CompatStatusUrl, (j, success) => { json = j; ok = success; });
                    if (stamp != selection || !inFeed || !activeCompatProgressive || stereoFromConvertedTrack ||
                        !plugin || plugin.PlaybackError != null)
                        yield break;
                }

                double now = Time.realtimeSinceStartupAsDouble;
                double playerDurSec = plugin.NativeReportedDurationMs / 1000d;

                // Evaluate grace deadline and manual user interaction first so a slow HTTP response
                // or paused playback at 00:00 can never trigger a late jump after the 4s window.
                if (pendingCompatResumeSeconds > 0.5d)
                {
                    long targetMs = (long)Math.Round(pendingCompatResumeSeconds * 1000d);
                    if (lastResumeSeekAt > 0d && plugin.HasFrame && Math.Abs(plugin.PositionMs - targetMs) <= 2500L)
                    {
                        pendingCompatResumeSeconds = 0d;
                    }
                    else if (plugin.ManualSeekCount != startManualSeeks || (lastResumeSeekAt < 0d && plugin.PositionMs >= 8000L))
                    {
                        pendingCompatResumeSeconds = 0d;
                    }
                    else if (resumeGraceUntil > 0d && now >= resumeGraceUntil)
                    {
                        pendingCompatResumeSeconds = 0d;
                        if (lastResumeSeekAt < 0d && !notifiedFallbackFromStart)
                        {
                            notifiedFallbackFromStart = true;
                            topBar?.ShowFeedback("兼容流后台生成中，暂从头播放，生成到达后可拖动", 3.2f);
                        }
                    }
                }

                if (ok && json != null)
                {
                    serverComplete = CatalogMedia.Flag(json["complete"]);
                    lastReadySec = Math.Max(lastReadySec, (double?)json["ready_seconds"] ?? 0d);
                    lastTotalSec = Math.Max(lastTotalSec, (double?)json["total_seconds"] ?? 0d);
                    if (lastTotalSec > 0.5d && CurrentPlayingFeed != null)
                        CurrentPlayingFeed.duration = (float)Math.Max(CurrentPlayingFeed.duration, lastTotalSec);
                }

                if (serverComplete || (ok && json != null))
                {
                    // Attempt deferred resume only inside the grace window once BOTH server and local
                    // player timeline cover the target position (prevents ExoPlayer clamping to 3.75s).
                    if (pendingCompatResumeSeconds > 0.5d && plugin.HasFrame)
                    {
                        double targetSec = pendingCompatResumeSeconds;
                        bool serverCovers = serverComplete || lastReadySec >= targetSec + 1.5d;
                        bool playerCovers = playerDurSec >= targetSec + 0.5d ||
                            (serverComplete && lastTotalSec > 0.5d && playerDurSec >= lastTotalSec - 2.0d);
                        if (serverCovers && playerCovers && (lastResumeSeekAt < 0d || now - lastResumeSeekAt >= 0.8d))
                        {
                            lastResumeSeekAt = now;
                            plugin.SeekToPositionMs((long)Math.Round(targetSec * 1000d));
                        }
                    }

                    // Only unlock normalized full-range seek once Media3's local HLS timeline confirms
                    // the full duration; never prematurely unlock on a wall-clock timeout while short.
                    bool localTimelineFull = lastTotalSec <= 1.0d || playerDurSec >= lastTotalSec - 5.0d;
                    if (serverComplete && pendingCompatResumeSeconds <= 0.5d && localTimelineFull)
                    {
                        part.CompatReady = true;
                        activeCompatProgressive = false;
                        plugin.SetSeekAvailable(true);
                        break;
                    }

                    double effectiveReady = playerDurSec > 0.5d ? Math.Min(lastReadySec, playerDurSec) : lastReadySec;
                    plugin.SetSeekLimit(true, ComputeCompatSeekCap(effectiveReady, lastTotalSec, complete: false));
                }
                yield return new WaitForSecondsRealtime(pendingCompatResumeSeconds > 0.5d ? 0.35f : (serverComplete ? 0.5f : 1.0f));
            }
            if (stamp == selection) compatMonitor = null;
        }

        void OpenAvmPartUrl(string urlToOpen)
        {
            if (stereoFromConvertedTrack && CurrentPlayingFeed?.spatialCache != null)
            {
                OpenConvertedCacheDecoder(CurrentPlayingFeed.spatialCache);
                return;
            }
            if (!stereoFromConvertedTrack && originalDescriptor != null && originalDescriptor.HasVideo &&
                string.Equals(urlToOpen, originalDescriptor.PrimaryVideoUrl, StringComparison.Ordinal))
            {
                OpenOriginalDescriptorWithCompat();
            }
            else
            {
                StopCompatMonitor();
                OpenDecoder(urlToOpen);
            }
        }

        double LoadSavedResumeSeconds(Feed feed, PlaybackSourceDescriptor descriptor)
        {
            if (feed == null || !feed.seekable) return 0d;
            string primaryKey = ResumeKey(CurrentResumeIdentity(feed, descriptor));
            if (recentPositions.TryGetValue(primaryKey, out double recent)) return recent;
            bool persist = PlayerApp.GetNetworkManager()?.Connections.IsPreview == false;
            if (persist)
            {
                float saved = PlayerPrefs.GetFloat(primaryKey, 0f);
                if (saved > 0f) return saved;
                // Legacy fallback key for seamless upgrade of pre-Wave-2 saved positions.
                string legacyKey = ResumeKey(feed.uuid ?? "");
                if (!string.Equals(legacyKey, primaryKey, StringComparison.Ordinal))
                {
                    if (recentPositions.TryGetValue(legacyKey, out double legacyRecent)) return legacyRecent;
                    float legacySaved = PlayerPrefs.GetFloat(legacyKey, 0f);
                    if (legacySaved > 0f) return legacySaved;
                }
            }
            return 0d;
        }

        void ApplyResolvedDescriptor(Feed feed, PlaybackSourceDescriptor desc, bool preserveExistingParts = false)
        {
            originalDescriptor = desc;
            originalDescriptorResolvedAt = Time.realtimeSinceStartupAsDouble;
            lastAppliedQualityKey = plugin?.CurrentQualityKey ?? "auto";
            feed.sourceDescriptor = desc;
            originalUrl = desc.PrimaryVideoUrl;
            feed.video_url = originalUrl;
            feed.bilibiliAid = desc.Aid;
            feed.bilibiliCid = desc.Cid;
            feed.seekable = desc.Seekable;
            if (desc.DurationSeconds > 0) feed.duration = (float)desc.DurationSeconds;
            bool isDouyin = string.Equals(desc.Source, "douyin", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(feed.catalogMedia?.Source, "douyin", StringComparison.OrdinalIgnoreCase);
            bool metadataChanged = false;
            bool keyMatches = string.IsNullOrEmpty(desc.ContentKey) || feed.catalogMedia == null ||
                              string.Equals(feed.catalogMedia.CanonicalKey, desc.ContentKey, StringComparison.Ordinal);
            if (keyMatches)
            {
                if (!string.IsNullOrWhiteSpace(desc.Title))
                {
                    bool replaceTitle = string.IsNullOrEmpty(feed.title) ||
                        (isDouyin && (DouyinClient.IsPlaceholderTitle(feed.title) ||
                            (!DouyinClient.IsPlaceholderTitle(desc.Title) && !string.Equals(feed.title, desc.Title, StringComparison.Ordinal))));
                    if (replaceTitle)
                    {
                        feed.title = desc.Title;
                        metadataChanged = true;
                    }
                }
                if (!string.IsNullOrWhiteSpace(desc.Author))
                {
                    bool replaceAuthor = string.IsNullOrEmpty(feed.author) ||
                        (isDouyin && (DouyinClient.IsPlaceholderAuthor(feed.author) ||
                            (!DouyinClient.IsPlaceholderAuthor(desc.Author) && !string.Equals(feed.author, desc.Author, StringComparison.Ordinal))));
                    if (replaceAuthor)
                    {
                        feed.author = desc.Author;
                        feed.user_name = desc.Author;
                        metadataChanged = true;
                    }
                }
                if (isDouyin && feed.catalogMedia != null)
                {
                    DouyinClient.MergeMetadata(feed.catalogMedia, desc.Title, desc.Author, desc.CoverUrl,
                        (float)desc.DurationSeconds, authoritative: true, desc.AuthorAvatarUrl);
                    string dyId = DouyinClient.VideoId(feed.catalogMedia.Uri);
                    if (dyId.Length > 0) CatalogHomeView.Instance?.OnDouyinMetadataUpdated(dyId);
                }
            }
            if (feed.catalogMedia != null)
            {
                if (desc.AuthorMid > 0 && feed.catalogMedia.AuthorMid <= 0)
                    feed.catalogMedia.AuthorMid = desc.AuthorMid;
                if (!string.IsNullOrEmpty(desc.AuthorAvatarUrl) && string.IsNullOrEmpty(feed.catalogMedia.Avatar))
                {
                    feed.catalogMedia.Avatar = desc.AuthorAvatarUrl;
                    metadataChanged = true;
                }
            }
            if (!string.IsNullOrEmpty(desc.AuthorAvatarUrl) && string.IsNullOrEmpty(feed.avatar_url))
            {
                feed.avatar_url = desc.AuthorAvatarUrl;
                metadataChanged = true;
            }
            if (metadataChanged && ReferenceEquals(feed, CurrentPlayingFeed))
            {
                topBar?.RefreshFeedMetadata(feed);
                PlayerApp.GetPanoModeController()?.UpdateFeedInfo(feed);
            }

            if (!manualProjectionOverride && !string.IsNullOrWhiteSpace(desc.ViewType))
            {
                bool descIsFlat = string.Equals(desc.ViewType.Trim(), "flat", StringComparison.OrdinalIgnoreCase);
                bool feedAlreadyPano = ProjectionOf(feed) != MyVulkanSurfacePlugin.VideoProjection.Flat;
                if (!descIsFlat || !feedAlreadyPano)
                    feed.view_type = desc.ViewType;
                var proj = ProjectionOf(feed);
                Relighted.SetCurrentVideoSupportsFloorProjection(proj == MyVulkanSurfacePlugin.VideoProjection.Flat);
                plugin?.SetProjection(proj);
                PlayerApp.GetPanoModeController()?.SyncProjectionUI(proj);
            }

            sourcePanorama |= Panoramic(desc.ViewType);
            if (desc.Parts != null && desc.Parts.Count > 0)
            {
                SetOnlineParts(desc.Parts, desc.Cid, desc.PartPage);
            }
            else if (!preserveExistingParts)
            {
                SyncPartLabelsAndNotify();
            }
            if (feed.spatialCache != null && observedCache != null && !string.IsNullOrEmpty(feed.spatialCache.Id))
                feed.spatialCache = observedCache.FindJob(feed.spatialCache.Id) ?? feed.spatialCache;
            if (feed.catalogMedia?.Source == "bilibili")
            {
                feed.catalogMedia = ResolvePartScopedMedia(feed.catalogMedia);
                if (feed.spatialCache?.Media?.CanonicalKey != feed.catalogMedia.CanonicalKey)
                    feed.spatialCache = observedCache?.Find(feed.catalogMedia);
            }
            if (!preserveExistingParts || decoderTrack == null)
            {
                bool encoded = Layout(desc.StereoMode) != 0;
                bool native = encoded || feed.catalogMedia?.Native == true;
                ConfigureFlatStart(feed, native, encoded ? desc.StereoMode : feed.catalogMedia?.Layout, feed.spatialCache);
            }
            plugin?.NotifyFormatChanged();
        }

        IEnumerator ResolveBilibiliPartsBackground(IPlaybackSourceResolver resolver, CatalogMedia media, int version, long activeCid, int activePage)
        {
            if (resolver == null || media == null) yield break;
            List<PlaybackPartInfo> parts = null;
            yield return resolver.ResolveBilibiliParts(media, (list, _) => parts = list);
            if (version != selection || !inFeed || parts == null || parts.Count == 0) yield break;
            if (originalDescriptor != null && (originalDescriptor.Parts == null || originalDescriptor.Parts.Count == 0))
                originalDescriptor.Parts = parts;
            SetOnlineParts(parts, activeCid, activePage);
        }

        static bool IsDescriptorFreshForCurrentAuth(PlaybackSourceDescriptor desc)
        {
            if (desc == null || !string.Equals(desc.Source, "bilibili", StringComparison.OrdinalIgnoreCase))
                return true;
            var bili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
            return bili == null || desc.AuthVersion == bili.AuthVersion;
        }

        IEnumerator OpenSelected(Feed feed, int version, bool forceRefresh = false)
        {
            // A detached PC cache is encoded SBS/OU, but its source was ordinary flat.
            // Keep the layout while selecting one eye when 2.5D is off.
            if (feed.spatialCache != null && observedCache != null && !string.IsNullOrEmpty(feed.spatialCache.Id))
                feed.spatialCache = observedCache.FindJob(feed.spatialCache.Id) ?? feed.spatialCache;
            if ((feed.spatialCache?.Full == true || (play3DClick && feed.spatialCache?.Realtime == true)) &&
                feed.catalogMedia?.Native != true &&
                feed.catalogMedia?.Uri?.StartsWith("spatial:", StringComparison.Ordinal) == true)
            {
                ConfigureFlatStart(feed, false, "mono", feed.spatialCache, allowPcWithoutOriginal: true);
                stereoFromConvertedTrack = true;
                feed.stereo_mode = feed.spatialCache.Layout;
                SetStereo(feed.stereo_mode);
                resolving = false;
                resumeSeconds = requestedResume = LoadSavedResumeSeconds(feed, null);
                OpenConvertedCacheDecoder(feed.spatialCache);
                if (!stereo) SetConvertedEye(true);
                yield break;
            }
            // 1. Pre-built descriptor (external launch or pre-resolved multi-track source).
            if (!forceRefresh && feed.sourceDescriptor != null && feed.sourceDescriptor.HasVideo &&
                IsDescriptorFreshForCurrentAuth(feed.sourceDescriptor))
            {
                ApplyResolvedDescriptor(feed, feed.sourceDescriptor);
                double extStartSec = feed.sourceDescriptor.StartPositionMs > 500L
                    ? feed.sourceDescriptor.StartPositionMs / 1000d
                    : 0d;
                resumeSeconds = requestedResume = feed.isExternalLaunch
                    ? extStartSec
                    : (extStartSec > 0d ? extStartSec : LoadSavedResumeSeconds(feed, feed.sourceDescriptor));
                nextSave = Time.realtimeSinceStartupAsDouble + 5;
                resolving = false;
                if (stereoFromConvertedTrack && feed.spatialCache != null) OpenConvertedCacheDecoder(feed.spatialCache);
                else OpenDescriptorDecoder(feed.sourceDescriptor);
                yield break;
            }

            string url = feed.GetBestVideoUrl();
            NetworkManager.AvmPlayback resolved = null;
            if (feed.avmMovieId > 0)
            {
                var catalog = PlayerApp.GetNetworkManager();
                if (catalog != null) yield return catalog.ResolvePlayback(feed, plan => resolved = plan);
                url = resolved?.CurrentPart?.Url;
            }
            else if (feed.catalogMedia != null && PlaybackSourceResolverRegistry.Current is IPlaybackSourceResolver resolver)
            {
                int reqPage = feed.requestedPart > 0 ? feed.requestedPart : 0;
                string desiredQuality = plugin?.CurrentQualityKey ?? "auto";
                PlaybackSourceDescriptor onlineDesc = null;
                if (!forceRefresh)
                    yield return TryConsumePreloadedOnlineSource(feed.catalogMedia, reqPage, desiredQuality, d => onlineDesc = d);
                if (version != selection || !inFeed) yield break;
                if (onlineDesc == null)
                    yield return resolver.ResolveOnlineSource(feed.catalogMedia, reqPage, desiredQuality, d => onlineDesc = d, forceRefresh: forceRefresh);
                if (version != selection || !inFeed) yield break;
                if (onlineDesc != null && !IsDescriptorFreshForCurrentAuth(onlineDesc))
                {
                    onlineDesc = null;
                    yield return resolver.ResolveOnlineSource(feed.catalogMedia, reqPage, desiredQuality, d => onlineDesc = d, forceRefresh: true);
                    if (version != selection || !inFeed) yield break;
                    if (onlineDesc != null && !IsDescriptorFreshForCurrentAuth(onlineDesc))
                    {
                        resolving = false;
                        yield break;
                    }
                }
                if (onlineDesc != null && string.IsNullOrEmpty(onlineDesc.Error) && onlineDesc.HasVideo)
                {
                    ApplyResolvedDescriptor(feed, onlineDesc);
                    if (string.Equals(feed.catalogMedia.Source, "bilibili", StringComparison.OrdinalIgnoreCase) &&
                        (onlineDesc.Parts == null || onlineDesc.Parts.Count == 0))
                    {
                        StartCoroutine(ResolveBilibiliPartsBackground(resolver, feed.catalogMedia, version, onlineDesc.Cid, onlineDesc.PartPage));
                    }
                    double startPosSec = onlineDesc.StartPositionMs > 500L ? onlineDesc.StartPositionMs / 1000d : 0d;
                    double savedSec = LoadSavedResumeSeconds(feed, onlineDesc);
                    resumeSeconds = requestedResume = savedSec > 0.5 ? savedSec : startPosSec;
                    nextSave = Time.realtimeSinceStartupAsDouble + 5;
                    resolving = false;
                    if (stereoFromConvertedTrack && (feed.spatialCache?.Full == true || feed.spatialCache?.Realtime == true))
                        OpenConvertedCacheDecoder(feed.spatialCache);
                    else
                        OpenDescriptorDecoder(onlineDesc);
                    yield break;
                }
                if (onlineDesc != null && !string.IsNullOrEmpty(onlineDesc.Error) && string.IsNullOrEmpty(url))
                {
                    ConfigureFlatStart(feed, feed.catalogMedia.Native, feed.catalogMedia.Layout, feed.spatialCache,
                        allowPcWithoutOriginal: true);
                    if (stereoFromConvertedTrack && (feed.spatialCache?.Full == true || feed.spatialCache?.Realtime == true))
                    {
                        // Online Bilibili API is unreachable, but a completed LAN 3D cache exists: play it cleanly.
                        originalUrl = observedCache.Spatial.Stream2DUrl(feed.catalogMedia.Source, feed.catalogMedia.Uri);
                        resumeSeconds = requestedResume = LoadSavedResumeSeconds(feed, null);
                        nextSave = Time.realtimeSinceStartupAsDouble + 5;
                        resolving = false;
                        OpenConvertedCacheDecoder(feed.spatialCache);
                        yield break;
                    }
                    resolving = false;
                    SyncPartLabelsAndNotify();
                    plugin.Fail(onlineDesc.Error);
                    yield break;
                }
            }

            if (version != selection || !inFeed)
            {
                // A ticket can be issued while the user is already on another page.
                if (resolved != null) PlayerApp.GetNetworkManager()?.SavePlayback(resolved, resolved.ResumeSeconds, 0, 0, true, false);
                yield break;
            }
            ticket = resolved;
            resumeSeconds = requestedResume = ticket?.ResumeSeconds ?? LoadSavedResumeSeconds(feed, null);
            nextSave = Time.realtimeSinceStartupAsDouble + 5;
            resolving = false;
            if (!string.IsNullOrEmpty(resolved?.Error))
            {
                if (resolved.Parts.Count > 0) PlayerApp.GetNetworkManager()?.SavePlayback(resolved, 0, 0, 0, true, false);
                ticket = null;
                SyncPartLabelsAndNotify();
                string err = resolved.Error;
                if (feed.catalogMedia?.IsPcFile == true && resolved.HttpStatus == 404)
                {
                    var repo = PlayerApp.GetNetworkManager()?.Catalog;
                    if (repo != null && repo.RemovePcFolderRecent(feed.catalogMedia.FileId, feed.catalogMedia.LibraryId))
                    {
                        err = "该视频已取消共享或不存在，已从最近播放移除";
                        CatalogHomeView.Instance?.Feedback(err);
                    }
                }
                plugin.Fail(err);
                yield break;
            }
            if (feed.avmMovieId > 0 && ticket != null && ticket.Parts.Count > 0)
            {
                SyncPartLabelsAndNotify();
                ApplyResolvedAvmPart(feed, ticket, out string urlToOpen);
                if (feed.catalogMedia?.IsPcFile == true)
                    PlayerApp.GetNetworkManager()?.Catalog?.RecordPcFolderRecent(feed.catalogMedia);
                OpenAvmPartUrl(urlToOpen);
                yield break;
            }
            originalUrl = url;
            ConfigureFlatStart(feed, feed.catalogMedia?.Native ?? currentPartNative,
                feed.catalogMedia?.Layout ?? feed.stereo_mode, feed.spatialCache,
                allowPcWithoutOriginal: string.IsNullOrEmpty(url));
            originalDescriptor = !string.IsNullOrEmpty(url)
                ? PlaybackSourceDescriptor.FromSingleUrl(CurrentResumeIdentity(feed), feed.catalogMedia?.Source ?? "", url,
                    seekable: feed.seekable, bypassCache: false)
                : null;
            if (stereoFromConvertedTrack && (feed.spatialCache?.Full == true || feed.spatialCache?.Realtime == true))
                OpenConvertedCacheDecoder(feed.spatialCache);
            else
                OpenDecoder(url);
        }

        void OpenDescriptorDecoder(PlaybackSourceDescriptor descriptor)
        {
            if (descriptor == null || !descriptor.HasVideo)
            {
                plugin.Fail("此视频没有可用的播放地址");
                return;
            }
            plugin.SetProjection(ProjectionOf(CurrentPlayingFeed));
            bool seekable = CurrentPlayingFeed.seekable && descriptor.Seekable;
            CurrentPlayingFeed.seekable = seekable;
            long directStartMs = Application.platform == RuntimePlatform.Android && seekable && resumeSeconds > 0
                ? (long)Math.Round(resumeSeconds * 1000d) : 0L;
            if (!CurrentPlayingFeed.isExternalLaunch && MediaHeaders(descriptor.PrimaryVideoUrl) is { } headers)
            {
                descriptor.VideoTrack.StrictOriginHeaders = true;
                descriptor.VideoTrack.HeaderScopeOrigin = descriptor.PrimaryVideoUrl;
                descriptor.VideoTrack.Headers["X-Access-Token"] = headers["X-Access-Token"];
            }
            plugin.PlayDescriptor(descriptor, CurrentPlayingFeed.uuid, Guid.NewGuid().ToString("N"), directStartMs);
            if (directStartMs > 0) resumeSeconds = 0;
            plugin.SetNativeEyeFlatten(0f);
            plugin.SetSeekAvailable(seekable);
            if (resumeSeconds > 0 && seekable && plugin.PlaybackError == null) plugin.SetResumeTransitionActive(true);
            if (suspended != Suspension.None || !playIntent) plugin.Pause();
            UpdateCacheLabel();
            RefreshPlaybackState();
        }

        static Dictionary<string,string> MediaHeaders(string url)
        {
            var network = PlayerApp.GetNetworkManager();
            return network ? network.Connections.MediaHeaders(network.avmOrigin, url) : null;
        }

        void OpenDecoder(string url)
        {
            plugin.SetProjection(ProjectionOf(CurrentPlayingFeed));
            var headers = MediaHeaders(url);
            long directStartMs = Application.platform == RuntimePlatform.Android && CurrentPlayingFeed.seekable && resumeSeconds > 0
                ? (long)Math.Round(resumeSeconds * 1000d) : 0L;
            plugin.PlaySingleItem(url, CurrentPlayingFeed.uuid, Guid.NewGuid().ToString("N"), headers, directStartMs);
            if (directStartMs > 0) resumeSeconds = 0;
            plugin.SetNativeEyeFlatten(0f);
            plugin.SetSeekAvailable(CurrentPlayingFeed.seekable);
            if (resumeSeconds > 0 && plugin.PlaybackError == null) plugin.SetResumeTransitionActive(true);
            if (suspended != Suspension.None || !playIntent) plugin.Pause();
            UpdateCacheLabel();
            RefreshPlaybackState();
        }

        void UpdateCacheLabel()
        {
            if (CurrentPlayingFeed == null || plugin.PlaybackError != null) return;
            string title = CurrentPlayingFeed.title ?? "";
            if (!CurrentPlayingFeed.seekable)
                title += " · 3D 缓存中 " + Mathf.Clamp(Mathf.RoundToInt(CurrentPlayingFeed.cacheProgress * 100), 0, 99) + "% · 全缓后可拖动";
            var pano = PlayerApp.GetPanoModeController();
            if (pano && pano.videoTitle) pano.videoTitle.text = title;
        }

        static int Layout(string layout) => layout == "sbs" ? 1 : layout == "tb" ? 2 : 0;
        internal static MyVulkanSurfacePlugin.VideoProjection ProjectionOf(Feed feed)
        {
            string source = feed.view_type ?? "";
            if (source.IndexOf("360", StringComparison.OrdinalIgnoreCase) >= 0 ||
                source.Equals("equirectangular", StringComparison.OrdinalIgnoreCase))
                return MyVulkanSurfacePlugin.VideoProjection.Equirect360;
            return feed.IsVR180() ? MyVulkanSurfacePlugin.VideoProjection.Equirect180 : MyVulkanSurfacePlugin.VideoProjection.Flat;
        }
        static void SetStereo(string layout) => MyVulkanSurfacePlugin.Instance?.SetStereoLayout(Layout(layout));

        void CancelResolution()
        {
            Cancel2DRefresh();
            selection++;
            resolving = false;
            pendingPartIndex = -1;
        }

        public void RefreshPlaybackState()
        {
            bool frame = inFeed && plugin && plugin.HasFrame && !plugin.resumeTransitionActive;
            if (frame && PlayerApp.GetUIController() is UIController controls) controls.isFirstVideoLoaded = true;
            isCurrentVideoReadyAndPlaying.Value = frame && plugin.IsPlaying.Value;
            Relighted.SetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying(!frame);
            var ui = PlayerApp.GetVideoUIManager();
            ui?.SetVideoContentVisible(frame);
            ui?.SetLoading(inFeed && (resolving || (plugin && (plugin.IsLoading || plugin.resumeTransitionActive))));
        }

        public void Play()
        {
            playIntent = true;
            if (!inFeed || CurrentPlayingFeed == null || resolving || suspended != Suspension.None) return;
            if (reachedEnd || plugin.PlaybackError != null || string.IsNullOrEmpty(plugin.currentTrackedPlaySessionId))
            {
                if (plugin.PlaybackError != null &&
                    CurrentPlayingFeed.catalogMedia?.Source == "bilibili" &&
                    !CurrentPlayingFeed.isExternalLaunch &&
                    CurrentPlayingFeed.avmMovieId <= 0)
                {
                    PlayerApp.GetNetworkManager()?.Catalog?.Bilibili?.InvalidateDashCache(originalDescriptor?.Bvid ?? "", CurrentPartCid);
                    CurrentPlayingFeed.sourceDescriptor = null;
                    forceRefreshNextResolve = true;
                }
                pendingExplicitForce2D = explicitForce2D;
                PlayFeed(CurrentPlayingFeed, CurrentPlayingIndex);
            }
            else
            {
                plugin.Play();
            }
        }

        public void Pause()
        {
            playIntent = false;
            ReportBilibiliHeartbeat();
            SaveProgress();
            plugin?.Pause();
        }

        public void TogglePlayPause()
        {
            if (playIntent && !reachedEnd && plugin && plugin.PlaybackError == null) Pause();
            else Play();
        }

        public void PauseOnLeaveFeedView()
        {
            CatalogHomeView.Instance?.Presentation?.CaptureReturnFrame(plugin);
            CancelResolution();
            inFeed = false;
            SaveProgress(ended: true, finished: false, flushDisk: false);
            if (resumePrefsDirty) pendingPrefsFlushAt = Time.realtimeSinceStartupAsDouble + 0.55;
            PlayerApp.GetPanoModeController()?.TryExitPanoMode();
            plugin?.StopSession();
            plugin?.SetPlaybackSpeed(1.0f, persist: false);
            plugin?.SetStereoLayout(0);
            plugin?.SetProjection(MyVulkanSurfacePlugin.VideoProjection.Flat);
            CurrentPlayingFeed = null;
            PreferFlatPreviewForCurrentFeed = false;
            BeginMovie(null, false, false);
            pendingExplicitForce2D = pendingExplicit3D = false;
            manualProjectionOverride = manualStereoOverride = false;
            autoReResolveCount = 0;
            forceRefreshNextResolve = false;
            currentPartNative = currentPartMonoOverride = false;
            onlineParts.Clear();
            onlinePartIndex = -1;
            pendingPartIndex = -1;
            ResetConversion(null);
            SyncPartLabelsAndNotify();
            ResetRandomStreamState();
            ClearAdjacentPreload();
            activePlaylist.Clear();
            activePlaylistIndex = -1;
            CurrentPlayingIndex = -1;
            playIntent = false;
            PlayerApp.GetAppModel()?.SetCurrentFeed(null);
            RefreshPlaybackState();
        }

    }
}
