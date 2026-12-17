using System;
using ABPlayer.Models;
using UnityEngine;

namespace ABPlayer
{
    public partial class VideoPlayerManager
    {
        internal const string FlatPreferenceKey = "abp.pref.3d_enabled";
        public static bool Flat3DEnabled => PlayerPrefs.GetInt(FlatPreferenceKey, 0) == 1;
        [SerializeField, Min(0)] float flatRestoreDelay = .4f;
        [SerializeField, Min(0)] float decoderRestoreDelay = .15f;
        const double CloseGuardSeconds = .8;

        // Movie choices survive a decoder restart. The session/track pair below
        // is replaced for every decoder and for a presented secondary track.
        bool pendingExplicit3D, play3DClick, depthFailed, sourcePanorama, depthPending, retriedOriginal, resolutionBlockedPreviously;
        ManualFormat manualFormat;
        long lastValidMs;
        static readonly Func<bool> ReadPreference = () => Flat3DEnabled;
        int decoderMovie, attemptedGeneration, pendingDepthGeneration, conversionEpoch, notified8kBlockGeneration = -1;
        string decoderSession, decoderTrack;
        double stableAfter = double.PositiveInfinity, suppressReadyUntil;
        float currentDelay;
        public int DecoderGeneration { get; private set; }
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        public int DepthRequests { get; private set; }
        public bool DepthFailedForMovie => depthFailed;
#endif
        public bool InCloseGuard => Time.realtimeSinceStartupAsDouble < suppressReadyUntil;
        public bool IsFlatPlayback => inFeed && CurrentPlayingFeed != null && plugin && !sourcePanorama &&
            !Panoramic(CurrentPlayingFeed.view_type) && !Panoramic(CurrentPlayingFeed.catalogMedia?.Projection) &&
            !Panoramic(originalDescriptor?.ViewType) && plugin.Projection == MyVulkanSurfacePlugin.VideoProjection.Flat &&
            !plugin.IsPanoMode.Value;
        internal static bool Panoramic(string view) => !string.IsNullOrWhiteSpace(view) &&
            (view.IndexOf("180", StringComparison.OrdinalIgnoreCase) >= 0 ||
             view.IndexOf("360", StringComparison.OrdinalIgnoreCase) >= 0 ||
             view.IndexOf("equirect", StringComparison.OrdinalIgnoreCase) >= 0);

        bool HasCurrentFrame => inFeed && plugin && plugin.HasFrame && plugin.PlaybackError == null &&
            decoderMovie == PlaybackSessionGeneration && !string.IsNullOrEmpty(decoderTrack) &&
            decoderTrack == plugin.CurrentTrackId && decoderSession == plugin.currentTrackedPlaySessionId &&
            plugin.currentTrackedContentId == CurrentPlayingFeed?.uuid;

        void BeginMovie(Feed feed, bool requested2D, bool requested3D)
        {
            play3DClick = !requested2D && requested3D;
            sourcePanorama = Panoramic(feed?.view_type) || Panoramic(feed?.catalogMedia?.Projection);
            manualStereoOverride = manualProjectionOverride = false;
            var kind = SourceKind(feed, feed?.catalogMedia?.Native == true, Layout(feed?.catalogMedia?.Layout));
            var start = PlaybackDecision.Transition(default, PlaybackEvent.OpenFlat + (int)kind);
            if (requested2D) start = PlaybackDecision.Transition(start, PlaybackEvent.Watch2D);
            ResetPart(start);
        }

        void BeginPart() => ResetPart(PlaybackDecision.Transition(Input(false), PlaybackEvent.Part));

        void ResetPart(PlaybackInput state)
        {
            explicitForce2D = state.First2D;
            manualFormat = state.Manual;
            retriedOriginal = depthFailed = depthPending = autoFallback2DUsed = resolutionBlockedPreviously = false;
            lastValidMs = state.LastValidMs;
            suppressReadyUntil = 0;
            decoderTrack = null;
            notified8kBlockGeneration = -1;
            conversionEpoch++;
        }

        void DecoderOpened(string content, string session)
        {
            if (!inFeed || CurrentPlayingFeed?.uuid != content) return;
            currentDelay = decoderTrack != null && decoderMovie == PlaybackSessionGeneration
                ? decoderRestoreDelay : flatRestoreDelay;
            DecoderGeneration++;
            decoderMovie = PlaybackSessionGeneration;
            decoderTrack = plugin.CurrentTrackId;
            decoderSession = session;
            stableAfter = double.PositiveInfinity;
            depthPending = false;
            resolutionBlockedPreviously = false;
            conversionEpoch++;
        }

        DepthMode PresentedMode => PlaybackDecision.Presented(plugin.OnDevice3DActive,
            plugin.StereoLayout, stereoFromConvertedTrack, plugin.NativeEyeFlatten >= 1f);

        MovieKind SourceKind(Feed feed, bool native, int layout)
        {
            if (sourcePanorama || Panoramic(feed?.view_type) || Panoramic(feed?.catalogMedia?.Projection))
                return (feed?.view_type ?? feed?.catalogMedia?.Projection ?? "").Contains("360")
                    ? MovieKind.Vr360 : MovieKind.Vr180;
            return !native ? MovieKind.Flat : layout == 2 ? MovieKind.Ou : MovieKind.Sbs;
        }

        PlaybackInput Input(bool pcReady)
        {
            MovieKind kind = SourceKind(CurrentPlayingFeed, IsCurrentMediaNative, nativeStereoLayout);
            return new PlaybackInput {
                Kind = kind, Manual = manualFormat, First2D = explicitForce2D,
                PanoramaStereo = (kind == MovieKind.Vr180 || kind == MovieKind.Vr360) && IsCurrentMediaNative,
                Current = PresentedMode, Warming = IsOnDevice3DWarming,
                PcReady = pcReady, DeviceAvailable = !depthFailed, NoOriginal = stereoFromConvertedTrack && !HasOriginal2DSource,
                PositionMs = plugin.PlaybackError == null ? plugin.EffectivePositionMs : 0,
                LastValidMs = lastValidMs > 0 ? lastValidMs : Math.Max(plugin.PositionMs, (long)(requestedResume * 1000d))
            };
        }

        PlaybackDecision Presentation => PlaybackDecision.Observe(new PlaybackInput {
            Kind = SourceKind(CurrentPlayingFeed, IsCurrentMediaNative, nativeStereoLayout),
            Manual = manualFormat, Current = PresentedMode });
        public bool OrdinaryFlat => IsFlatPlayback && Presentation.ButtonEnabled;
        // Intentionally omits plugin.IsLoading so transient initial buffering during the 0.4s flatRestoreDelay
        // never flashes 3D-linked feathering off and back on while opening a video with 3D preference enabled.
        internal bool IsExpectingAutoOnDevice3D =>
            OrdinaryFlat && HasCurrentFrame && !depthFailed && !explicitForce2D &&
            suspended == Suspension.None && !resolving && !switching && !plugin.resumeTransitionActive &&
            !IsOnDevice3DActive && CanUseOnDevice3DForCurrentFeed &&
            attemptedGeneration != DecoderGeneration &&
            PlaybackDecision.Decide(Input(false), PlaybackEvent.Sync, ReadPreference).Mode == DepthMode.Device;

        // Only explicit 3D controls enter here. Format corrections and asynchronous callbacks never persist.
        internal static PlaybackDecision FlatButtonDecision(PlaybackInput input)
        {
            var decision = PlaybackDecision.Decide(input, PlaybackEvent.Click, ReadPreference);
            if (decision.WritePreference is bool enabled)
            {
                PlayerPrefs.SetInt(FlatPreferenceKey, enabled ? 1 : 0);
                PlayerPrefs.Save();
            }
            return decision;
        }

        PlaybackDecision ButtonDecision(PlaybackInput input)
        {
            var decision = FlatButtonDecision(input);
            if (decision.WritePreference is bool enabled)
            {
                explicitForce2D = decision.State.First2D;
                if (enabled) depthFailed = false;
                else suppressReadyUntil = Time.realtimeSinceStartupAsDouble + CloseGuardSeconds;
            }
            return decision;
        }

        long RecoveryMs => PlaybackDecision.Decide(Input(false), PlaybackEvent.Error, ReadPreference).TargetMs;

        void PcFailed(PlaybackEvent failure = PlaybackEvent.PcFailed)
        {
            if (!OrdinaryFlat) return;
            string pcLabel = IsPcRealtimePlayback ? "电脑实时 3D" : "缓存 3D";
            autoFallback2DUsed = true;
            switching = converting = false;
            plugin.CancelSecondaryTrack();
            var fallback = PlaybackDecision.Decide(Input(false), failure, ReadPreference);
            if (stereoFromConvertedTrack && HasOriginal2DSource)
                SwitchDirectlyTo2D(fallback.TargetMs / 1000d,
                    fallback.Mode == DepthMode.Device && !depthFailed
                        ? $"{pcLabel} 中断，已回退原片并尝试端侧 3D"
                        : $"{pcLabel} 中断，已自动回退 2D 原片");
            else if (fallback.Mode == DepthMode.Device && !IsOnDevice3DActive)
            {
                attemptedGeneration = -1;
                if (CanUseOnDevice3DForCurrentFeed && RequestDevice(true))
                    topBar?.ShowFeedback($"{pcLabel} 不可用，已自动回退端侧 3D", 3f);
            }
        }

        void ClearLocalConversion()
        {
            conversionEpoch++;
            if (monitor != null) { StopCoroutine(monitor); monitor = null; }
            plugin?.CancelSecondaryTrack();
            converting = switching = false;
            conversionMessage = "";
            ClearJumpStartHint();
            topBar?.FormatPopup?.DismissRestart();
        }

        void DepthInitializationFailed()
        {
            depthPending = false;
            string lastErr = plugin && plugin.OnDeviceDepth ? plugin.OnDeviceDepth.LastError : "";
            bool blocked8k = IsOnDevice3DBlockedByResolution ||
                (!string.IsNullOrEmpty(lastErr) && lastErr.IndexOf("video too large", StringComparison.OrdinalIgnoreCase) >= 0);
            if (blocked8k)
            {
                resolutionBlockedPreviously = true;
                attemptedGeneration = DecoderGeneration;
                notified8kBlockGeneration = DecoderGeneration;
                topBar?.ShowFeedback("8K 视频开销过大，暂不支持端侧实时 3D（请切至 4K 及以下）", 3.2f);
                return;
            }
            depthFailed = true;
            topBar?.ShowFeedback("端侧 3D 初始化失败，已自动回退 2D 播放", 3f);
        }

        void TickFlatPlayback()
        {
            if (HasCurrentFrame && !plugin.resumeTransitionActive && plugin.EffectivePositionMs > 0)
                lastValidMs = plugin.EffectivePositionMs;
            if (!OrdinaryFlat)
            {
                if (IsOnDevice3DActive) plugin.ForceAbortOnDevice3D();
                depthPending = false;
                attemptedGeneration = -1;
                stableAfter = double.PositiveInfinity;
                return;
            }
            if (!HasCurrentFrame || suspended != Suspension.None || resolving ||
                plugin.resumeTransitionActive || switching || plugin.IsLoading)
            {
                stableAfter = double.PositiveInfinity;
                return;
            }
            if (depthPending && pendingDepthGeneration == DecoderGeneration)
            {
                if (plugin.OnDevice3DActive) depthPending = false;
                else if (!plugin.IsOnDevice3DRequested) DepthInitializationFailed();
                return;
            }
            if (IsOnDevice3DBlockedByResolution)
            {
                resolutionBlockedPreviously = true;
                if (Flat3DEnabled && !explicitForce2D && !IsOnDevice3DActive && !stereo &&
                    notified8kBlockGeneration != DecoderGeneration)
                {
                    notified8kBlockGeneration = DecoderGeneration;
                    topBar?.ShowFeedback("8K 视频开销过大，暂不支持端侧实时 3D（请切至 4K 及以下）", 3.2f);
                }
            }
            else if (resolutionBlockedPreviously)
            {
                resolutionBlockedPreviously = false;
                // Adaptive stream stepped back to <=4K within the same decoder: allow one clean auto-restore.
                if (attemptedGeneration == DecoderGeneration && !explicitForce2D && !depthFailed)
                {
                    attemptedGeneration = -1;
                    stableAfter = double.PositiveInfinity;
                }
            }
            if (attemptedGeneration == DecoderGeneration || depthFailed || explicitForce2D ||
                IsOnDevice3DActive || !CanUseOnDevice3DForCurrentFeed) return;
            double now = Time.realtimeSinceStartupAsDouble;
            if (double.IsPositiveInfinity(stableAfter)) stableAfter = now + currentDelay;
            if (now < stableAfter) return;
            attemptedGeneration = DecoderGeneration;
            // Automatic playback stays on-device and never hijacks into PC 3D or enqueues jobs.
            var decision = PlaybackDecision.Decide(Input(false), PlaybackEvent.Sync, ReadPreference);
            if (decision.Mode == DepthMode.Device) RequestDevice(true);
        }

        bool UsableFull(SpatialCacheItem item) => item?.Full == true && Layout(item.Layout) != 0 &&
            !sourcePanorama && MatchesIdentity(item) &&
            observedCache?.Capabilities.CanUseRtx3D == true;

        bool UsableRealtime(SpatialCacheItem item) => item?.Realtime == true && Layout(item.Layout) != 0 &&
            !sourcePanorama && MatchesIdentity(item) &&
            observedCache?.Capabilities.CanUseRtx3D == true;

        void ConfigureFlatStart(Feed feed, bool native, string layout, SpatialCacheItem cache, bool resolved = true,
            bool allowPcWithoutOriginal = false)
        {
            sourcePanorama |= (!manualProjectionOverride && Panoramic(feed.view_type)) || Panoramic(feed.catalogMedia?.Projection);
            currentPartNative = native;
            currentPartMonoOverride = !native;
            if (native) nativeStereoLayout = Layout(layout) == 2 ? 2 : 1;
            // Defer preference access until the AVM file or online descriptor identifies its format.
            // PC 3D starts only when explicitly requested (Tasks / Detail 3D button) or when no 2D original exists.
            bool pcAllowed = play3DClick || allowPcWithoutOriginal;
            bool ready = resolved && !native && !sourcePanorama && !autoFallback2DUsed && pcAllowed &&
                (UsableFull(cache) || (play3DClick && UsableRealtime(cache)));
            var input = Input(ready);
            input.Current = DepthMode.Mono;
            input.Warming = input.NoOriginal = false;
            if (!resolved) input.First2D = true;
            var decision = resolved && play3DClick ? ButtonDecision(input)
                : PlaybackDecision.Decide(input, PlaybackEvent.Sync, ReadPreference);
            if (resolved) play3DClick = false;
            stereoFromConvertedTrack = decision.Mode == DepthMode.Pc;
            stereo = stereoFromConvertedTrack || decision.Mode == DepthMode.Native;
            feed.startStereo = stereo;
            feed.stereo_mode = stereoFromConvertedTrack ? cache.Layout : !stereo ? "mono" :
                manualFormat == ManualFormat.Ou || (manualFormat == ManualFormat.Auto && nativeStereoLayout == 2) ? "tb" : "sbs";
            SetStereo(feed.stereo_mode);
            plugin.SetNativeEyeFlatten(0f);
        }
    }
}
