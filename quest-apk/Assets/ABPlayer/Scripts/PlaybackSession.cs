using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Video;

namespace ABPlayer
{
    public partial class MyVulkanSurfacePlugin
    {
        public bool HasFrame { get; private set; }
        public string PlaybackError { get; private set; }
        public string LastPlaybackErrorCode { get; private set; } = "";
        public long PositionMs { get; private set; }
        public float PlaybackVolume { get; private set; } = 1f;
        public const string SpeedPrefsKey = "ABPlayer.Playback.Speed";
        public float PlaybackSpeed { get; private set; } = 1f;
        public PlaybackSourceDescriptor ActiveDescriptor { get; private set; }
        public string CurrentNativeSubtitleText { get; private set; } = "";
        public bool HasNativeSubtitleTrack { get; private set; }
        public event Action<float> VolumeChanged;
        public event Action SpeedChanged;
        public event Action<string, string> PlaybackRequested;
        public event Action<string> NativeSubtitleCuesChanged;
        public event Action<bool> NativeSubtitleAvailabilityChanged;

        DesktopTrack primaryDesktop, secondaryDesktop, retiringDesktop;
        public void SetPlaybackVolume(float value)
        {
            if (!float.IsFinite(value)) return;
            PlaybackVolume = Mathf.Clamp01(value);
            if (IsAndroidPlayer) CallPlayerApi("SetPlaybackVolume", PlaybackVolume);
            else
            {
                primaryDesktop?.ApplyVolume();
                secondaryDesktop?.ApplyVolume();
                retiringDesktop?.ApplyVolume();
            }
            VolumeChanged?.Invoke(PlaybackVolume);
        }

        public void SetPlaybackSpeed(float speed, bool persist = false)
        {
            if (!float.IsFinite(speed)) return;
            PlaybackSpeed = Mathf.Round(Mathf.Clamp(speed, 0.25f, 3.0f) * 100f) / 100f;
            if (persist && CanPersistPictureSettings())
            {
                PlayerPrefs.SetFloat(SpeedPrefsKey, PlaybackSpeed);
                PlayerPrefs.Save();
            }
            if (IsAndroidPlayer) CallPlayerApi("SetPlaybackSpeed", PlaybackSpeed);
            else
            {
                primaryDesktop?.ApplySpeed();
                secondaryDesktop?.ApplySpeed();
                retiringDesktop?.ApplySpeed();
            }
            SpeedChanged?.Invoke();
        }

        void LoadSpeedPreference()
        {
            if (!CanPersistPictureSettings()) return;
            float saved = PlayerPrefs.GetFloat(SpeedPrefsKey, 1f);
            if (!float.IsFinite(saved)) return;
            PlaybackSpeed = Mathf.Round(Mathf.Clamp(saved, 0.25f, 3.0f) * 100f) / 100f;
            if (IsAndroidPlayer && Mathf.Abs(PlaybackSpeed - 1f) >= 0.005f)
                CallPlayerApi("SetPlaybackSpeed", PlaybackSpeed);
        }
        VideoPlayer desktopPlayer => primaryDesktop?.Player;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        DesktopHls desktopHls => primaryDesktop?.Hls;
#endif
        Texture2D nativeTexture;
        public string CurrentTrackId { get; private set; }
        public string SecondaryTrackId => secondaryTrack;
        public bool SecondaryReady { get; private set; }
        public long SecondaryPositionMs { get; private set; } = -1;
        public string SecondaryError { get; private set; }
        public event Action<string,string,string> SecondaryTrackReady, TrackSwitchCommitted;
        string secondaryTrack;
        PlaybackSourceDescriptor secondaryDescriptor;
        int secondaryLayout;
        bool switchPending, cancelRequested;
        float blendSeconds;
        double switchDeadline, fadeStart;
        double nextDesktopAlignment;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        public string SecondaryClockSample => secondaryDesktop == null ? "no desktop spare" : secondaryDesktop.ClockSample;
#endif
        public bool CanSeek { get; private set; } = true;
        public float MaxSeekProgress { get; private set; } = 1f;
        public bool HasPartialSeekCap => CanSeek && MaxSeekProgress < 0.999f;
        public float ClampSeekProgress(float normalizedProgress) => Mathf.Clamp(normalizedProgress, 0f, MaxSeekProgress);
        public void SetSeekAvailable(bool available) => SetSeekLimit(available, 1f);
        public void SetSeekLimit(bool available, float maxNormalized)
        {
            CanSeek = available;
            MaxSeekProgress = available ? Mathf.Clamp01(maxNormalized) : 0f;
            _videoProgressController?.SetSeekAvailable(available);
            _panoModeController?.SetSeekAvailable(available);
        }

        [UnityEngine.Scripting.Preserve]
        public void OnTrackedPlaybackError(string payload)
        {
            if (TryReadUpdate(payload, out string reason) && PlaybackError == null)
            {
                LastPlaybackErrorCode = reason ?? "";
                Fail("视频读取或解码失败，点播放重试");
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnTrackedFlatFrame(string payload)
        {
            if (PlaybackError != null || !IsCurrentEvent(payload) || !isFlatOverlayModeActive || panoRequested) return;
            bool firstFlatFrame = !flatFrameReady;
            flatFrameReady = nativeSessionConfirmed = true;
            if (nativeTexture && NativeBuffersThisSelection > 0) PresentFrame(nativeTexture, true);
            else { HasFrame = true; SetPlaybackState(wantsPlay && _isPlyaingByAndroid, false); }
            if (firstFlatFrame)
            {
                SyncFlatOverlayGeometryParameters(true);
                SyncFlatOverlayImmersiveParameters(true);
                Relighted.GetSyncShaderVariable()?.ForceSync();
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnTrackedUnityFrame(string payload)
        {
            if (PlaybackError != null || !IsCurrentEvent(payload) || panoRequested) return;
            bool firstUnityFrame = !unityRgbFrameReady;
            unityRgbFrameReady = nativeSessionConfirmed = true;
            if (nativeTexture && NativeBuffersThisSelection > 0) PresentFrame(nativeTexture, true);
            else { HasFrame = true; SetPlaybackState(wantsPlay && _isPlyaingByAndroid, false); }
            if (firstUnityFrame)
            {
                if (isFlatOverlayModeActive)
                {
                    SyncFlatOverlayGeometryParameters(true);
                    SyncFlatOverlayImmersiveParameters(true);
                }
                Relighted.GetSyncShaderVariable()?.ForceSync();
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnSeekableChangedByNative(string payload)
        {
            if (!TryReadUpdate(payload, out string value)) return;
            bool seekable = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1";
            if (!seekable)
            {
                SetSeekAvailable(false);
                var feed = PlayerApp.GetVideoPlayerManager()?.CurrentPlayingFeed;
                if (feed != null) feed.seekable = false;
            }
            else if (!HasPartialSeekCap && (ActiveDescriptor == null || ActiveDescriptor.Seekable))
            {
                var feed = PlayerApp.GetVideoPlayerManager()?.CurrentPlayingFeed;
                if (feed == null || feed.seekable)
                {
                    SetSeekAvailable(true);
                }
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnNativeSubtitleCues(string payload)
        {
            if (!TryReadUpdate(payload, out string text)) return;
            text ??= "";
            if (!string.Equals(CurrentNativeSubtitleText, text, StringComparison.Ordinal))
            {
                CurrentNativeSubtitleText = text;
                NativeSubtitleCuesChanged?.Invoke(text);
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnNativeSubtitleAvailable(string payload)
        {
            if (!TryReadUpdate(payload, out string val)) return;
            bool available = string.Equals(val, "true", StringComparison.OrdinalIgnoreCase) || val == "1";
            if (HasNativeSubtitleTrack != available)
            {
                HasNativeSubtitleTrack = available;
                NativeSubtitleAvailabilityChanged?.Invoke(available);
            }
        }

        void ClearNativeSubtitleCues()
        {
            if (!string.IsNullOrEmpty(CurrentNativeSubtitleText))
            {
                CurrentNativeSubtitleText = "";
                NativeSubtitleCuesChanged?.Invoke("");
            }
        }
        bool wantsPlay, nativeSessionConfirmed;
        double resumeDeadline;
        float resumeGoal = -1f;
        public string LastResumeOutcome { get; private set; }
        void FinishResume(string outcome)
        {
            LastResumeOutcome = outcome;
            SetResumeTransitionActive(false);
        }
        double deadline, nextClock;
        static bool IsAndroidPlayer => Application.platform == RuntimePlatform.Android;

        public void StopSession()
        {
            _panoModeController?.TryExitPanoMode();
            if (panoRequested) DisablePanoMode();
            if (panoOverlay) FinishPanoExit();
            if (IsAndroidPlayer && _playerAPI != null) CallPlayerApi("StopSession");
            ClearPlayback();
            SetSeekAvailable(false);
        }

        public void ResetSelection() => StopSession();

        internal void BeginSelection(string content)
        {
            if (panoRequested || panoOverlay) StopSession();
            if (IsAndroidPlayer) CallPlayerApi("BeginSelection", content ?? "");
            ClearPlayback();
        }

        void ClearPlayback()
        {
            ForceAbortOnDevice3D();
            ClearSecondary();
            ActiveDescriptor = null;
            HasNativeSubtitleTrack = false;
            ClearNativeSubtitleCues();
            SetNativeEyeFlatten(0f);
            SetPanoDisparity(0f);
            CurrentTrackId = "";
            lastNativeAspect = 16f / 9f;
            flatEnvHoleModeInitialized = false;
            lastFlatHeight = -1f;
            lastFlatAspect = -1f;
            lastFlatOutwardPad = -1f;
            flatFrameReady = false;
            unityRgbFrameReady = false;
            lastNativeFrameSeq = 0;
            lastNativeFramePtsMs = -1L;
            lastNativeFrameGen = 0;
            lastNativeFrameFullRgb = false;
            desktopGeneration++;
            SetFlatOverlayVisible(false);
            wantsPlay = false;
            SetPlaybackState(false, false);
            ReleaseDesktopPlayback();
            currentTrackedPlaySessionId = currentTrackedContentId = TargetVideoId = "";
            HasFrame = nativeSessionConfirmed = _isPlyaingByAndroid = false;
            SetResumeTransitionActive(false);
            pendingSeekTargetMs = -1;
            NativeBuffersThisSelection = 0;
            ActiveVideoWidth = ActiveVideoHeight = 0;
            HighestResolutionWidth.Value = HighestResolutionP.Value = 0;
            HighestBitrate.Value = 0;
            PlaybackError = LastResumeOutcome = null;
            LastPlaybackErrorCode = "";
            VideoTexture = null;
            BindVideoTextureToMaterials(null);
            DropNativeSurface();
            NativeReportedDurationMs = 0L;
            ShowTime(0, 0);
            _videoProgressController?.SetTotalDuration(0);
            _videoProgressController?.UpdateProgressFromNative(0);
            _panoModeController?.UpdateProgressFromNative(0);
            if (_panoModeController) _panoModeController.totalDurationOfCurrentVideo = 0;
        }

        void StartPlayback(string url, string contentId, string session, IReadOnlyDictionary<string,string> headers = null, long startPositionMs = 0)
        {
            string track = Guid.NewGuid().ToString("N");
            ClearPlayback();
            CurrentTrackId = track;
            SetSeekAvailable(true);
            currentTrackedContentId = TargetVideoId = contentId ?? "";
            currentTrackedPlaySessionId = string.IsNullOrEmpty(session) ? Guid.NewGuid().ToString("N") : session;
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrEmpty(contentId) || contentId.Contains((char)31) || currentTrackedPlaySessionId.Contains((char)31))
            { Fail("此视频没有可用的播放地址或标识"); return; }

            wantsPlay = true;
            deadline = Time.realtimeSinceStartupAsDouble + 25;
            SetPlaybackState(false, true);
            SyncStereoLayoutToMaterials();
            PlaybackRequested?.Invoke(currentTrackedContentId, currentTrackedPlaySessionId);
            if (IsAndroidPlayer)
            {
                PlayerApp.GetNetworkManager()?.Covers?.TrimUnused();
                if (Mathf.Abs(PlaybackSpeed - 1f) >= 0.005f) CallPlayerApi("SetPlaybackSpeed", PlaybackSpeed);
                bool ok = startPositionMs > 0
                    ? CallPlayerApi("PlayItemAt", url, currentTrackedContentId, currentTrackedPlaySessionId, track, HeaderJson(headers), StereoLayout, startPositionMs)
                    : CallPlayerApi("PlayItem", url, currentTrackedContentId, currentTrackedPlaySessionId, track, HeaderJson(headers), StereoLayout);
                if (!ok)
                {
                    Fail("Android 播放器未能打开视频");
                    return;
                }
                return;
            }
            primaryDesktop = new DesktopTrack(this, url, 0, headers, false);
        }

        static string HeaderJson(IReadOnlyDictionary<string,string> headers) => headers == null || headers.Count == 0 ? "{}" : JsonConvert.SerializeObject(headers);

        static IReadOnlyDictionary<string, string> PrimaryHeadersOf(PlaybackSourceDescriptor descriptor)
        {
            if (descriptor == null) return null;
            if (descriptor.VideoTrack?.Headers != null && descriptor.VideoTrack.Headers.Count > 0)
                return descriptor.VideoTrack.Headers;
            if (descriptor.DurlSegments != null && descriptor.DurlSegments.Count > 0 &&
                descriptor.DurlSegments[0]?.Headers != null && descriptor.DurlSegments[0].Headers.Count > 0)
                return descriptor.DurlSegments[0].Headers;
            return null;
        }

        void StartPlaybackDescriptor(PlaybackSourceDescriptor descriptor, string contentId, string session, long startPositionMs = 0)
        {
            string track = Guid.NewGuid().ToString("N");
            ClearPlayback();
            ActiveDescriptor = descriptor;
            CurrentTrackId = track;
            bool allowSeek = descriptor != null && descriptor.Seekable;
            SetSeekAvailable(allowSeek);
            string resolvedContent = !string.IsNullOrEmpty(contentId) ? contentId : (descriptor?.ContentKey ?? "");
            currentTrackedContentId = TargetVideoId = resolvedContent;
            currentTrackedPlaySessionId = string.IsNullOrEmpty(session) ? Guid.NewGuid().ToString("N") : session;
            if (descriptor == null || !descriptor.HasVideo || string.IsNullOrEmpty(resolvedContent) ||
                resolvedContent.Contains((char)31) || currentTrackedPlaySessionId.Contains((char)31))
            { Fail("此视频没有可用的播放地址或标识"); return; }

            wantsPlay = true;
            deadline = Time.realtimeSinceStartupAsDouble + 25;
            SetPlaybackState(false, true);
            SyncStereoLayoutToMaterials();
            PlaybackRequested?.Invoke(currentTrackedContentId, currentTrackedPlaySessionId);
            if (IsAndroidPlayer)
            {
                PlayerApp.GetNetworkManager()?.Covers?.TrimUnused();
                if (Mathf.Abs(PlaybackSpeed - 1f) >= 0.005f) CallPlayerApi("SetPlaybackSpeed", PlaybackSpeed);
                long clampedStart = allowSeek && startPositionMs > 0 ? startPositionMs : 0L;
                bool ok = CallPlayerApi("PlayDescriptorAt", descriptor.ToNativeJson(), currentTrackedContentId,
                    currentTrackedPlaySessionId, track, StereoLayout, clampedStart);
                if (!ok)
                {
                    Fail("Android 播放器未能打开视频");
                    return;
                }
                return;
            }
            string desktopUrl = descriptor.PrimaryVideoUrl;
            long desktopStart = allowSeek && startPositionMs > 0 ? startPositionMs : 0L;
            primaryDesktop = new DesktopTrack(this, desktopUrl, desktopStart, PrimaryHeadersOf(descriptor), false);
        }

        [UnityEngine.Scripting.Preserve]
        public bool PrepareSecondaryTrack(string url, string contentId, string sessionId, long targetPositionMs,
            int stereoLayout, IReadOnlyDictionary<string,string> headers = null)
        {
            if (!HasFrame || switchPending || PlaybackError != null || string.IsNullOrWhiteSpace(url) || targetPositionMs < 0 ||
                stereoLayout < 0 || stereoLayout > 2 || contentId != currentTrackedContentId || sessionId != currentTrackedPlaySessionId) return false;
            ClearSecondary();
            secondaryTrack = Guid.NewGuid().ToString("N");
            secondaryLayout = stereoLayout;
            switchDeadline = Time.realtimeSinceStartupAsDouble + 30;
            if (!IsAndroidPlayer) secondaryDesktop = new DesktopTrack(this, url, targetPositionMs, headers, true);
            else if (!CallPlayerApi("PrepareSecondaryTrack", url, contentId, sessionId, secondaryTrack, targetPositionMs, stereoLayout, HeaderJson(headers), false))
            { ClearSecondary(); return false; }
            return true;
        }

        [UnityEngine.Scripting.Preserve]
        public bool PrepareSecondaryDescriptor(PlaybackSourceDescriptor descriptor, string contentId, string sessionId,
            long targetPositionMs, int stereoLayout)
        {
            if (!HasFrame || switchPending || PlaybackError != null || descriptor == null || !descriptor.HasVideo || targetPositionMs < 0 ||
                stereoLayout < 0 || stereoLayout > 2 || contentId != currentTrackedContentId || sessionId != currentTrackedPlaySessionId) return false;
            ClearSecondary();
            secondaryTrack = Guid.NewGuid().ToString("N");
            secondaryDescriptor = descriptor;
            secondaryLayout = stereoLayout;
            switchDeadline = Time.realtimeSinceStartupAsDouble + 30;
            if (!IsAndroidPlayer)
                secondaryDesktop = new DesktopTrack(this, descriptor.PrimaryVideoUrl, targetPositionMs, PrimaryHeadersOf(descriptor), true);
            else if (!CallPlayerApi("PrepareSecondaryDescriptor", descriptor.ToNativeJson(), contentId, sessionId, secondaryTrack, targetPositionMs, stereoLayout, false))
            { ClearSecondary(); return false; }
            return true;
        }

        [UnityEngine.Scripting.Preserve]
        public bool CommitTrackSwitch(float transitionDurationSec = .25f)
        {
            if (!SecondaryReady || switchPending || !float.IsFinite(transitionDurationSec))
            {
                ClearStereoUpgradeFeatherHandoff();
                return false;
            }
            blendSeconds = Mathf.Clamp(transitionDurationSec, 0f, 2f);
            switchPending = true;
            foldingStart = -1;
            switchDeadline = Time.realtimeSinceStartupAsDouble + 14;
            nextDesktopAlignment = Time.realtimeSinceStartupAsDouble + .6;
            SyncFlatMonoHalfState(false);
            if (IsAndroidPlayer && !CallPlayerApi("CommitTrackSwitch", secondaryTrack, blendSeconds))
            {
                switchPending = false;
                ClearStereoUpgradeFeatherHandoff();
                return false;
            }
            if (secondaryDesktop != null) secondaryDesktop.Align(primaryDesktop.Position, wantsPlay);
            return true;
        }

        public void CancelSecondaryTrack()
        {
            if (IsAndroidPlayer && !string.IsNullOrEmpty(secondaryTrack))
            {
                bool sent = CallPlayerApi("CancelSecondaryTrack");
                if (sent && switchPending && !cancelRequested)
                {
                    // Brief bounded wait so the render thread can resolve a cancellation racing a presented switch.
                    cancelRequested = true;
                    ClearStereoUpgradeFeatherHandoff();
                    switchDeadline = Math.Min(switchDeadline, Time.realtimeSinceStartupAsDouble + 1.5);
                    return;
                }
            }
            ClearSecondary();
        }

        void ClearSecondary(bool syncFeather = true)
        {
            bool hadHandoff = stereoUpgradeHandoffActive;
            stereoUpgradeHandoffActive = false;
            secondaryLayout = 0;
            foldingStart = -1;
            secondaryTrack = null;
            secondaryDescriptor = null;
            SecondaryReady = switchPending = cancelRequested = false;
            SecondaryPositionMs = -1;
            SecondaryError = null;
            secondaryDesktop?.Dispose();
            secondaryDesktop = null;
            if (hadHandoff && syncFeather) SyncFlatOverlayGeometryParameters(false);
        }

        void NotifySecondaryOfPrimarySeek(long targetMs)
        {
            if (string.IsNullOrEmpty(secondaryTrack) || cancelRequested) return;
            if (!switchPending)
                switchDeadline = Math.Max(switchDeadline, Time.realtimeSinceStartupAsDouble + 30);
            if (secondaryDesktop != null && !switchPending)
                secondaryDesktop.Retarget(targetMs);
        }

        [UnityEngine.Scripting.Preserve]
        public void OnSecondaryTrackReady(string payload)
        {
            if (cancelRequested || !ReadTag(payload, secondaryTrack, currentTrackedContentId, currentTrackedPlaySessionId, out var position) || SecondaryReady) return;
            SecondaryPositionMs = long.TryParse(position, out long ms) ? ms : -1;
            SecondaryReady = true;
            SecondaryTrackReady?.Invoke(currentTrackedContentId, currentTrackedPlaySessionId, secondaryTrack);
        }

        [UnityEngine.Scripting.Preserve]
        public void OnSecondaryTrackFailed(string payload)
        {
            if (!ReadTag(payload, secondaryTrack, currentTrackedContentId, currentTrackedPlaySessionId, out string reason)) return;
            ClearSecondary();
            SecondaryError = reason;
        }

        [UnityEngine.Scripting.Preserve]
        public void OnTrackSwitchCommitted(string payload)
        {
            if (!switchPending || cancelRequested || !ReadTag(payload, secondaryTrack, currentTrackedContentId, currentTrackedPlaySessionId, out string value)) return;
            string[] fields = value.Split(',');
            if (fields.Length != 3 || !int.TryParse(fields[0], out int layout) || layout != secondaryLayout ||
                !float.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float aspect) ||
                !float.IsFinite(aspect) || aspect <= 0 || !long.TryParse(fields[2], out long position)) return;
            CurrentTrackId = secondaryTrack;
            ActiveDescriptor = secondaryDescriptor;
            ClearNativeSubtitleCues();
            ClearSecondary(syncFeather: layout == 0);
            lastNativeAspect = aspect;
            SetStereoLayout(layout);
            AspectRatio.Value = vr180Preview ? 14f / 9f : aspect;
            NativeReportedDurationMs = 0L;
            ShowTime(position, currentTrackedDurationMs);
            TrackSwitchCommitted?.Invoke(currentTrackedContentId, currentTrackedPlaySessionId, CurrentTrackId);
        }

        internal static VideoPlayer CreateDesktopDecoder(Transform parent)
        {
            var host = new GameObject("Desktop Video Decoder");
            host.transform.SetParent(parent, false);
            var player = host.AddComponent<VideoPlayer>();
            player.playOnAwake = false;
            player.renderMode = VideoRenderMode.APIOnly;
            player.source = VideoSource.Url;
            player.audioOutputMode = VideoAudioOutputMode.Direct;
            player.waitForFirstFrame = true;
            player.sendFrameReadyEvents = true;
            return player;
        }

        sealed class DesktopTrack : IDisposable
        {
            readonly MyVulkanSurfacePlugin owner;
            internal VideoPlayer Player { get; private set; }
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            internal DesktopHls Hls { get; }
            DesktopHttp media;
#endif
            internal Texture Frame { get; private set; }
            internal double FramePosition { get; private set; } = -1;
            internal double Position
            {
                get {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                    if (Hls != null) return Hls.Position;
#endif
                    return Player ? Math.Max(0, Player.time) : 0;
                }
            }
            double requested;
            float trackGain;
            bool playing, disposed;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            internal string ClockSample => $"target={requested:F3} time={Position:F3} frameTime={FramePosition:F3} frame={Player?.frame} prepared={Player?.isPrepared}";
#endif
            internal DesktopTrack(MyVulkanSurfacePlugin owner, string url, long ms, IReadOnlyDictionary<string,string> headers, bool spare)
            {
                this.owner = owner;
                requested = ms / 1000d;
                playing = !spare;
                trackGain = spare ? 0f : 1f;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (headers != null && headers.Count != 0) media = new DesktopHttp(url, headers);
                if (DesktopHls.Handles(url))
                {
                    Hls = new DesktopHls(url, owner.transform, Received, () => {
                        if (owner.primaryDesktop == this) owner.SetPlaybackState(false, owner.wantsPlay);
                    }, Ended, media);
                    Hls.SetPlaying(playing);
                    ApplyVolume();
                    if (ms > 0) Hls.SeekSeconds(requested);
                    return;
                }
                if (media != null) url = media.Address(new Uri(url));
#endif
                Player = CreateDesktopDecoder(owner.transform);
                Player.url = url;
                Player.playbackSpeed = owner.PlaybackSpeed;
                Player.prepareCompleted += Prepared;
                Player.frameReady += OnFrame;
                Player.seekCompleted += OnSeek;
                Player.loopPointReached += OnEnd;
                Player.errorReceived += OnError;
                Player.Prepare();
            }
            void Prepared(VideoPlayer player)
            {
                if (disposed) return;
                ApplyVolume();
                ApplySpeed();
                // Media Foundation needs its clock running to deliver the first texture
                // after a seek on an APIOnly player. Quiet preroll ends on the actual frame.
                if (playing || owner.secondaryDesktop == this) player.Play();
                if (requested > 0) player.time = requested;
                else if (!playing && owner.secondaryDesktop != this) player.frame = 0;
            }
            void OnFrame(VideoPlayer p, long frame)
            {
                if (frame >= 0 && p.texture) Received(p.texture);
            }
            void OnSeek(VideoPlayer p)
            {
                if (playing || p.frame < 0 || !p.texture) return;
                Received(p.texture);
            }
            void Received(Texture texture)
            {
                if (disposed) return;
                Frame = texture;
                FramePosition = Position;
                if (owner.primaryDesktop == this) owner.PresentFrame(texture, true);
                else if (owner.secondaryDesktop == this && !owner.SecondaryReady && Math.Abs(FramePosition-requested) <= .25)
                {
                    SetPlaying(false);
                    owner.OnSecondaryTrackReady(owner.Tag(owner.secondaryTrack, ((long)(1000 * FramePosition)).ToString(CultureInfo.InvariantCulture)));
                }
            }
            void OnEnd(VideoPlayer _) => Ended();
            void Ended() { if (owner.primaryDesktop == this) owner.OnPlaybackEnded(owner.Tag(owner.CurrentTrackId, "")); }
            void OnError(VideoPlayer _, string error) => Failed();
            internal void Failed()
            {
                if (owner.primaryDesktop == this) owner.Fail("视频读取或解码失败");
                else if (owner.secondaryDesktop == this) owner.OnSecondaryTrackFailed(owner.Tag(owner.secondaryTrack, "视频副轨解码失败"));
            }
            internal void SetPlaying(bool value)
            {
                playing = value;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (Hls != null) { Hls.SetPlaying(value); return; }
#endif
                if (Player && Player.isPrepared) { if (value) Player.Play(); else Player.Pause(); }
            }
            internal void Retarget(long targetMs)
            {
                if (disposed) return;
                requested = Math.Max(0d, targetMs / 1000d);
                FramePosition = -1;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (Hls != null)
                {
                    if (!owner.SecondaryReady) Hls.SetPlaying(true);
                    Hls.SeekSeconds(requested);
                    return;
                }
#endif
                if (Player && Player.isPrepared)
                {
                    if (!owner.SecondaryReady) Player.Play();
                    if (Player.canSetTime) Player.time = requested;
                }
            }
            internal void Align(double seconds, bool value)
            {
                if (Math.Abs(FramePosition-seconds) > .09)
                {
                    FramePosition = -1;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                    if (Hls != null) Hls.SeekSeconds(seconds);
                    else
#endif
                    if (Player) Player.time = seconds;
                }
                SetPlaying(value);
            }
            internal void SetTrackGain(float gain)
            {
                trackGain = gain;
                ApplyVolume();
            }
            internal void ApplyVolume()
            {
                float volume = owner.PlaybackVolume * trackGain;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (Hls != null) { Hls.SetVolume(volume); return; }
#endif
                if (Player && Player.isPrepared && Player.audioTrackCount > 0) Player.SetDirectAudioVolume(0, volume);
            }
            internal void ApplySpeed()
            {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (Hls != null) { Hls.SetPlaybackSpeed(owner.PlaybackSpeed); return; }
#endif
                if (Player && (!Player.isPrepared || Player.canSetPlaybackSpeed))
                    Player.playbackSpeed = owner.PlaybackSpeed;
            }
            public void Dispose()
            {
                disposed = true;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                Hls?.Dispose();
                media?.Dispose();
#endif
                if (!Player) return;
                Player.prepareCompleted -= Prepared; Player.frameReady -= OnFrame; Player.seekCompleted -= OnSeek;
                Player.loopPointReached -= OnEnd; Player.errorReceived -= OnError;
                Player.Stop(); Destroy(Player.gameObject); Player = null; Frame = null;
            }
        }

        double foldingStart = -1;
        bool unfolding;
        public float NativeEyeFlatten { get; private set; }
        public void SetNativeEyeFlatten(float value)
        {
            NativeEyeFlatten = value;
            if (IsAndroidPlayer)
            {
                if (isFlatOverlayModeActive) SyncFlatOverlayGeometryParameters(true);
                else CallPlayerApi("SetNativeEyeFlatten", value);
            }
            else DesktopDepth(value);
        }
        void DesktopDepth(float value)
        {
            var mat = Relighted.GetSpaitalVideoMaterial();
            if (mat && mat.HasProperty("_Flatten")) mat.SetFloat("_Flatten", value);
        }
        void TickDesktopSwitch(double now)
        {
            var next = secondaryDesktop;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            next?.Hls?.Tick(now);
            if (next?.Hls?.Error != null) { next.Failed(); return; }
#endif
            if (switchPending && next != null && primaryDesktop != null && next.Frame &&
                Math.Abs(next.FramePosition-primaryDesktop.Position) <= .15)
            {
                if (StereoLayout != 0 && secondaryLayout == 0 && blendSeconds > 0) {
                    if (foldingStart < 0) foldingStart = now;
                    float folded = Mathf.Clamp01((float)(now-foldingStart)/blendSeconds);
                    DesktopDepth(folded);
                    if (folded < 1) return;
                }
                unfolding = StereoLayout == 0 && secondaryLayout != 0;
                retiringDesktop?.Dispose();
                retiringDesktop = primaryDesktop;
                primaryDesktop = next;
                secondaryDesktop = null;
                float aspect = (float)next.Frame.width / next.Frame.height * (secondaryLayout == 1 ? .5f : secondaryLayout == 2 ? 2f : 1f);
                OnTrackSwitchCommitted(Tag(secondaryTrack, string.Format(CultureInfo.InvariantCulture, "{0},{1},{2}", secondaryLayout, aspect, (long)(next.FramePosition*1000))));
                PresentFrame(next.Frame, true);
                fadeStart = now;
            }
            else if (switchPending && next != null && primaryDesktop != null && next.FramePosition >= 0 && now >= nextDesktopAlignment)
            {
                next.Align(primaryDesktop.Position + (wantsPlay ? .08 : 0), wantsPlay);
                nextDesktopAlignment = now + .65;
            }
            if (retiringDesktop == null) return;
            float t = Mathf.Clamp01((float)(now-fadeStart) / Mathf.Max(.032f, blendSeconds));
            DesktopDepth(unfolding ? 1-t : 0);
            retiringDesktop.SetTrackGain(1-t);
            primaryDesktop.SetTrackGain(t);
            if (t >= 1) { retiringDesktop.Dispose(); retiringDesktop = null; }
        }

        void ReleaseDesktopPlayback()
        {
            if (!IsAndroidPlayer) DesktopDepth(0);
            primaryDesktop?.Dispose(); primaryDesktop = null;
            retiringDesktop?.Dispose(); retiringDesktop = null;
        }

        public void Fail(string message)
        {
            ForceAbortOnDevice3D();
            ClearSecondary();
            HasFrame = false;
            flatFrameReady = false;
            unityRgbFrameReady = false;
            SetFlatOverlayVisible(false);
            _panoModeController?.TryExitPanoMode();
            Pause();
            PlaybackError = message;
            if (IsAndroidPlayer && !string.IsNullOrEmpty(currentTrackedPlaySessionId))
            {
                CallPlayerApi("StopSession");
            }
            SetSeekAvailable(false);
            SetResumeTransitionActive(false);
            ReleaseDesktopPlayback();
            VideoTexture = null;
            BindVideoTextureToMaterials(null);
            DropNativeSurface();
            PlayerApp.GetVideoPlayerManager()?.RefreshPlaybackState();
        }

        void PresentFrame(Texture texture, bool allowPaused = false)
        {
            if ((!wantsPlay && !allowPaused) || !texture || PlaybackError != null) return;
            if (!HasFrame || VideoTexture != texture)
            {
                VideoTexture = texture;
                if (!IsAndroidPlayer && texture.height > 0)
                {
                    lastNativeAspect = (float)texture.width / texture.height * (StereoLayout == 1 ? .5f : StereoLayout == 2 ? 2f : 1f);
                    AspectRatio.Value = vr180Preview ? 14f / 9f : lastNativeAspect;
                }
                BindVideoTextureToMaterials(texture);
                ExternalTextureCreatedEvent?.Invoke(texture);
            }
            if (IsAndroidPlayer && !panoRequested && !flatFrameReady && !unityRgbFrameReady && !OnDevice3DMeshActive) return;
            bool hadFrame = HasFrame;
            HasFrame = true;
            if (!hadFrame) Relighted.GetSyncShaderVariable()?.ForceSync();
            if (!IsAndroidPlayer && onDeviceDepth && onDeviceDepth.IsActive)
            {
                desktopFrameSeq++;
                onDeviceDepth.OnVideoFrameReceived(texture, desktopFrameSeq, PositionMs, desktopGeneration,
                    true, currentTrackedPlaySessionId, StereoLayout, sourceIsGamma: false);
            }
            if (!IsAndroidPlayer && resumeTransitionActive && resumeGoal >= 0 && currentTrackedDurationMs > 0)
            {
                double actual = desktopPlayer ? desktopPlayer.time : 0;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (desktopHls != null) actual = desktopHls.Position;
#endif
                if (Math.Abs(actual - resumeGoal * currentTrackedDurationMs / 1000d) < .55)
                    FinishResume("rendered");
            }
            SetPlaybackState(wantsPlay && (!IsAndroidPlayer || _isPlyaingByAndroid), false);
        }

        void SetPlaybackState(bool playing, bool loading)
        {
            bool changed = IsPlaying.Value != playing || IsLoading != loading;
            if (IsPlaying.Value != playing) { IsPlaying.Value = playing; PlayingStatusChanged?.Invoke(); }
            if (IsLoading != loading) { IsLoading = loading; LoadingStatusChanged?.Invoke(); }
            if (changed) PlayerApp.GetVideoPlayerManager()?.RefreshPlaybackState();
        }

        void ShowTime(long current, long duration)
        {
            if ((!CanSeek || HasPartialSeekCap) && duration > 0)
            {
                var feed = PlayerApp.GetVideoPlayerManager()?.CurrentPlayingFeed;
                if (feed != null) duration = Math.Max(duration, (long)(feed.duration * 1000));
            }
            PositionMs = current;
            currentTrackedDurationMs = duration;
            _videoProgressController?.UpdateTimeDisplay(current, duration);
            _panoModeController?.UpdateTimeDisplay(current, duration);
        }

        void TickPlayback()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            if (secondaryTrack != null && (!SecondaryReady || switchPending) && now > switchDeadline)
            {
                bool wasCancelling = cancelRequested;
                if (IsAndroidPlayer) CallPlayerApi("CancelSecondaryTrack");
                ClearSecondary();
                if (!wasCancelling) SecondaryError = "等待副轨对齐超时";
            }
            if (!IsAndroidPlayer) TickDesktopSwitch(now);
            if (wantsPlay && resumeTransitionActive && now >= resumeDeadline)
            {
                FailResume("timeout");
                return;
            }
            if (wantsPlay && !HasFrame && now >= deadline) { Fail("等待视频首帧超时"); return; }
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (desktopHls != null)
            {
                var session = desktopHls;
                session.Tick(now);
                if (desktopHls != session) return;
                if (session.Error != null) { Fail(session.Error); return; }
                if (session.Duration > 0 && now >= nextClock)
                {
                    nextClock = now + 0.15;
                    UpdateDesktopClock(session.Position, session.Duration);
                }
                return;
            }
#endif
            if (!desktopPlayer || !desktopPlayer.isPrepared || !HasFrame || now < nextClock) return;
            nextClock = now + 0.15;
            double duration = desktopPlayer.length;
            if (duration <= 0 || double.IsNaN(duration) || double.IsInfinity(duration)) return;
            double position = Math.Max(0, desktopPlayer.time);
            UpdateDesktopClock(position, duration);
        }

        void UpdateDesktopClock(double position, double duration)
        {
            // Media Foundation can still report the old frame time at seekCompleted while paused.
            long positionMs = (long)(position * 1000);
            long durMs = (long)(duration * 1000);
            if (durMs > 0) NativeReportedDurationMs = durMs;
            if (!AcceptDecoderPosition(positionMs)) return;
            ShowTime(positionMs, durMs);
            float progress = currentTrackedDurationMs > 0 ? Mathf.Clamp01((float)PositionMs / currentTrackedDurationMs) : 0;
            _videoProgressController?.UpdateProgressFromNative(progress);
            _panoModeController?.UpdateProgressFromNative(progress);
        }

        static bool ReadTag(string payload, string track, string content, string session, out string value)
        {
            value = null;
            if (string.IsNullOrEmpty(track) || string.IsNullOrEmpty(session) || string.IsNullOrEmpty(payload)) return false;
            var fields = payload.Split((char)31);
            if (fields.Length != 4 || fields[0] != track || fields[1] != content || fields[2] != session) return false;
            value = fields[3];
            return true;
        }

        bool TryReadUpdate(string payload, out string value) => ReadTag(payload, CurrentTrackId, currentTrackedContentId, currentTrackedPlaySessionId, out value);
        bool IsCurrentEvent(string payload) => TryReadUpdate(payload, out _);
        string Tag(string track, string value) => string.Join(((char)31).ToString(), track, currentTrackedContentId, currentTrackedPlaySessionId, value);

        void OnDestroy()
        {
            if (Instance != this) return;
            ClearSecondary();
            if (_flatOverlay) _flatOverlay.externalSurfaceObjectCreated -= BindFlat;
            if (panoOverlay) Destroy(panoOverlay.gameObject);
            ReleaseDesktopPlayback();
            if (IsAndroidPlayer && _playerAPI != null)
            {
                CallPlayerApi("Dispose");
                _playerAPI.Dispose();
            }
            if (_flatOverlayGameObject) Destroy(_flatOverlayGameObject);
            BindVideoTextureToMaterials(null);
            DropNativeSurface();
            if (surfaceCommands != null)
            {
                QueueSurfaceEvent(drain: true);
                surfaceCommands.Release();
                surfaceCommands = null;
            }
            Instance = null;
        }
    }
}
