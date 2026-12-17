using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using UnityEngine.Rendering;
using System.Runtime.InteropServices;
using TMPro;

namespace ABPlayer
{
    [DefaultExecutionOrder(95)]
    public partial class MyVulkanSurfacePlugin : UnityEngine.MonoBehaviour
    {
        public UnityEngine.Texture VideoTexture;
        public UnityEngine.Events.UnityEvent<UnityEngine.Texture> ExternalTextureCreatedEvent;
        public bool _isPlyaingByAndroid;
        public UnityEngine.Events.UnityEvent PlayingStatusChanged;
        public bool IsLoading;
        public UnityEngine.Events.UnityEvent LoadingStatusChanged;
        public UnityEngine.Events.UnityEvent OnPlayedFiveSecondsEvent;
        public UnityEngine.Events.UnityEvent OnPlayedOneMinuteEvent;
        public UnityEngine.Events.UnityEvent OnPlaybackEndedEvent;
        public float panoOverlayFadeInDuration;
        public float panoOverlayFadeOutDuration;
        public string TargetVideoId;
        public OVROverlay flatOverlayPreset;
        public float FlatJavaCornerR;

        [DllImport("vulkansurface")]
        private static extern IntPtr GetUpdateTextureFunction();
        [DllImport("vulkansurface")]
        private static extern int GetSurfaceEventBase();
        [DllImport("vulkansurface")]
        private static extern int TryTakeSurfaceFrame(out NativeFrame frame);
        [StructLayout(LayoutKind.Sequential)]
        struct NativeFrame { public IntPtr texture; public int width, height, id; }

        public static MyVulkanSurfacePlugin Instance { get; private set; }

        public ABPlayer.ReactiveProperty<bool> IsPlaying { get; } = new ABPlayer.ReactiveProperty<bool>(false);
        public ABPlayer.ReactiveProperty<float> AspectRatio { get; } = new ABPlayer.ReactiveProperty<float>(1.7777778f);
        public ABPlayer.ReactiveProperty<int> HighestBitrate { get; } = new ABPlayer.ReactiveProperty<int>(0);
        public ABPlayer.ReactiveProperty<int> HighestResolutionWidth { get; } = new ABPlayer.ReactiveProperty<int>(0);
        public ABPlayer.ReactiveProperty<int> HighestResolutionP { get; } = new ABPlayer.ReactiveProperty<int>(0);
        public int ActiveVideoWidth { get; private set; }
        public int ActiveVideoHeight { get; private set; }
        public static bool SupportsOnDevice3DFrameSize(int width, int height)
        {
            if (width <= 0 || height <= 0) return true;
            if (width < 64 || height < 64) return false;
            long uvW = (width + 1) / 2;
            long uvH = (height + 1) / 2;
            long frameBytes = (long)width * height + 2L * uvW * uvH;
            return (260L * 1024L * 1024L / Math.Max(1L, frameBytes)) >= 8L;
        }
        public bool IsOnDevice3DResolutionUnsupported =>
            IsAndroidPlayer && !SupportsOnDevice3DFrameSize(ActiveVideoWidth, ActiveVideoHeight);
        public ABPlayer.ReactiveProperty<bool> IsPanoMode { get; } = new ABPlayer.ReactiveProperty<bool>(false);

        [System.NonSerialized] public string currentTrackedContentId = string.Empty;
        [System.NonSerialized] public string currentTrackedPlaySessionId = string.Empty;
        [System.NonSerialized] public long currentTrackedDurationMs;
        public long NativeReportedDurationMs { get; private set; }
        public int ManualSeekCount { get; private set; }
        [System.NonSerialized] public bool resumeTransitionActive;
        [System.NonSerialized] public bool isFlatOverlayModeActive;

        private AndroidJavaObject _playerAPI;
        IntPtr renderUpdate;
        int surfaceEvent, boundResource;
        CommandBuffer surfaceCommands;
        public int NativeBuffersThisSelection { get; private set; }
#if DEVELOPMENT_BUILD || UNITY_EDITOR
        public int NativeCreates { get; private set; }
        public int NativeChanges { get; private set; }
#endif
        float nextResolutionReport;
        private bool _playerApiInitialized;
        private VideoProgressController _videoProgressController;
        private PanoModeController _panoModeController;
        private OVROverlay _flatOverlay;
        private GameObject _flatOverlayGameObject;
        private OVROverlay panoOverlay;
        private bool flatBound, flatFrameReady, unityRgbFrameReady, panoRequested;
        private bool panoSurfaceRouted, panoDeadlineArmed, panoFrameReady;
        private OnDeviceDepthController onDeviceDepth;
        private bool onDevice3DRequested, onDevice3DExiting, onDevice3DPausedRetried;
        private int onDevice3DMeshSettleFrames;
        private double onDevice3DExitDeadline = double.PositiveInfinity;
        private double onDevice3DWarmupDeadline = double.PositiveInfinity;
        private double onDevice3DPausedRetryAt = double.PositiveInfinity;
        private long lastNativeFrameSeq, lastNativeFramePtsMs = -1L, desktopFrameSeq;
        private int lastNativeFrameGen, desktopGeneration = 1;
        private bool lastNativeFrameFullRgb;
        public const int FlatOverlaySurfaceWidth = 5120;
        public const int FlatOverlaySurfaceHeight = 2160;
        public const int FlatOverlayFallbackWidth = 3840;
        public const int FlatOverlayFallbackHeight = 2160;
        private bool flatOverlayFallbackTo3840;
        private double flatSurfaceFallbackDeadline = double.PositiveInfinity;
        private bool flatUsesMonoHalfRects;
        private bool flatMonoHalfSentAllowed;
        private int flatStereoAckEpoch;
        private bool waitingForFlatStereoPackingAck;
        private double flatStereoPackingAckDeadline = double.PositiveInfinity;
        public OnDeviceDepthController OnDeviceDepth => onDeviceDepth;
        public bool IsOnDevice3DRequested => onDevice3DRequested;
        public bool OnDevice3DOverlayActive { get; private set; }
        public bool OnDevice3DMeshActive { get; private set; }
        private bool onDevice3DOverlayPresenting;
        private bool stereoUpgradeHandoffActive;
        public bool OnDevice3DActive => OnDevice3DOverlayActive || OnDevice3DMeshActive;
        public static bool ComputeShouldUseFlatMonoHalf(
            bool isAndroid, bool flatOverlayModeActive, bool isFlatProjection, int stereoLayout,
            bool onDevice3DRequested, bool onDevice3DOverlayActive, bool onDevice3DExiting,
            bool stereoUpgradeHandoff, bool secondaryStereoSwitchPending) =>
            isAndroid && flatOverlayModeActive && isFlatProjection && stereoLayout == 0 &&
            !onDevice3DRequested && !onDevice3DOverlayActive && !onDevice3DExiting &&
            !stereoUpgradeHandoff && !secondaryStereoSwitchPending;
        public static bool ComputeOnDevice3DVisuallyActive(
            bool overlayActive, bool meshActive, bool exiting, bool stereoUpgradeHandoff = false) =>
            overlayActive || meshActive || exiting || stereoUpgradeHandoff;
        public static bool ShouldPreserveStereoUpgradeFeather(
            bool preserveRequested, bool hadVisual3D, bool secondaryReady, bool cancelRequested, int secondaryLayout) =>
            preserveRequested && hadVisual3D && secondaryReady && !cancelRequested && secondaryLayout != 0;
        public static bool ApplyNativeDepthOverlayState(
            string state,
            bool requested,
            bool canPresentFlatMono,
            ref bool overlayActive,
            ref bool overlayPresenting,
            ref bool exiting,
            out bool shouldAbortError,
            out bool shouldSyncOverlayGeometry)
        {
            shouldAbortError = false;
            shouldSyncOverlayGeometry = false;
            if (string.Equals(state, "ready", StringComparison.Ordinal))
            {
                if (!requested || !canPresentFlatMono) return false;
                bool changed = !overlayActive || exiting;
                overlayActive = true;
                overlayPresenting = true;
                exiting = false;
                shouldSyncOverlayGeometry = true;
                return changed;
            }
            if (string.Equals(state, "paused", StringComparison.Ordinal))
            {
                // Seek/discontinuity temporarily rebuilds native depth while 3D remains active.
                // Keep overlayActive and 3D-linked feathering steady so seeking never flashes hard 2D edges.
                overlayPresenting = false;
                return false;
            }
            if (string.Equals(state, "error", StringComparison.Ordinal))
            {
                if (!requested) return false;
                shouldAbortError = true;
                return false;
            }
            if (string.Equals(state, "off", StringComparison.Ordinal))
            {
                if (requested) return false;
                bool changed = overlayActive || overlayPresenting || exiting;
                overlayActive = false;
                overlayPresenting = false;
                exiting = false;
                shouldSyncOverlayGeometry = true;
                return changed;
            }
            return false;
        }
        public bool OnDevice3DVisuallyActive =>
            ComputeOnDevice3DVisuallyActive(OnDevice3DOverlayActive, OnDevice3DMeshActive, onDevice3DExiting, stereoUpgradeHandoffActive);
        public bool UsingMeshVideoOutput => !IsAndroidPlayer || OnDevice3DMeshActive;
        public event Action OnDevice3DStateChanged;
        private Quaternion panoAnchorRotation = Quaternion.identity;
        private Quaternion panoOrientation = Quaternion.identity;
        private Vector3 panoAnchorPosition;
        int panoVersion;
        double panoDeadline = double.PositiveInfinity;
        public const float PanoZoomMin = 0.60f;
        public const float PanoZoomMax = 2.00f;
        public const float PanoDisparityMin = -0.02f;
        public const float PanoDisparityMax = 0.02f;
        public float PanoZoom { get; private set; } = 1f;
        public float PanoDisparity { get; private set; } = 0f;
        public Quaternion PanoramaRotation => panoOrientation;
        public Quaternion PanoramaAnchorRotation => panoAnchorRotation;
        internal Vector3 PanoramaEyePosition
        {
            get
            {
                Transform eye = ResolvePanoEye();
                return eye ? eye.position : panoAnchorPosition;
            }
        }
        internal Vector4 ToneGain => toneGain;
        internal Vector4 ToneOffset => toneOffset;
        public event Action PanoramaOrientationChanged;
        public bool FlatOverlayVisible { get; private set; }
#if DEVELOPMENT_BUILD || UNITY_EDITOR
        public bool PanoSurfaceVisible => !IsAndroidPlayer || (panoOverlay && panoOverlay.externalSurfaceObject != IntPtr.Zero && panoOverlay.colorScale.w >= .99f);
#endif
        public OVROverlay FlatOverlay => _flatOverlay ? _flatOverlay : flatOverlayPreset;
        public int StereoLayout { get; private set; } = 1;
        public enum PlaybackQualityTier
        {
            Auto = 0,
            Uhd4K = 1,
            Qhd2K = 2,
            Fhd1080 = 3,
            Hd720 = 4,
            Fhd1080P60 = 5,
            Sd480 = 6,
            Ld360 = 7,
            Uhd8K = 8,
            Hd720P60 = 9
        }
        public const string QualityPrefsKey = "ABPlayer.Playback.QualityTier";
        public const string QualityKeyPrefsKey = "ABPlayer.Playback.QualityKey";
        public PlaybackQualityTier PreferredQuality { get; private set; } = PlaybackQualityTier.Auto;
        public string PreferredQualityKey { get; private set; } = "auto";
        public event Action<PlaybackQualityTier> QualityChanged;
        public event Action FormatChanged;
        float lastNativeAspect = 16f / 9f;

        public string CurrentQualityApiParam => QualityApiParam(PreferredQuality);
        public string CurrentQualityKey => string.IsNullOrEmpty(PreferredQualityKey) ? QualityKeyForTier(PreferredQuality) : PreferredQualityKey;

        public static string QualityApiParam(PlaybackQualityTier tier) => tier switch
        {
            PlaybackQualityTier.Uhd8K => "4320p",
            PlaybackQualityTier.Uhd4K => "2160p",
            PlaybackQualityTier.Qhd2K => "1440p",
            PlaybackQualityTier.Fhd1080P60 => "1080p60",
            PlaybackQualityTier.Fhd1080 => "1080p",
            PlaybackQualityTier.Hd720P60 => "720p60",
            PlaybackQualityTier.Hd720 => "720p",
            PlaybackQualityTier.Sd480 => "480p",
            PlaybackQualityTier.Ld360 => "360p",
            _ => ""
        };

        public static string QualityKeyForTier(PlaybackQualityTier tier) => tier switch
        {
            PlaybackQualityTier.Uhd8K => "8k",
            PlaybackQualityTier.Uhd4K => "4k",
            PlaybackQualityTier.Qhd2K => "2k",
            PlaybackQualityTier.Fhd1080P60 => "1080p60",
            PlaybackQualityTier.Fhd1080 => "1080p",
            PlaybackQualityTier.Hd720P60 => "720p60",
            PlaybackQualityTier.Hd720 => "720p",
            PlaybackQualityTier.Sd480 => "480p",
            PlaybackQualityTier.Ld360 => "360p",
            _ => "auto"
        };

        public static PlaybackQualityTier TierForQualityKey(string key)
        {
            string k = NormalizeQualityKey(key);
            return k switch
            {
                "8k" => PlaybackQualityTier.Uhd8K,
                "4k" => PlaybackQualityTier.Uhd4K,
                "2k" => PlaybackQualityTier.Qhd2K,
                "1080p60" => PlaybackQualityTier.Fhd1080P60,
                "1080p" => PlaybackQualityTier.Fhd1080,
                "720p60" => PlaybackQualityTier.Hd720P60,
                "720p" => PlaybackQualityTier.Hd720,
                "480p" => PlaybackQualityTier.Sd480,
                "360p" => PlaybackQualityTier.Ld360,
                _ => PlaybackQualityTier.Auto
            };
        }

        public static string NormalizeQualityKey(string key)
        {
            string k = (key ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(k) || k == "auto") return "auto";
            if (k == "4320p" || k == "8k") return "8k";
            if (k == "2160p" || k == "4k" || k == "uhd") return "4k";
            if (k == "1440p" || k == "2k" || k == "qhd") return "2k";
            if (k == "1080p60" || k == "1080p+" || k == "1080p_60" || k == "fhd60") return "1080p60";
            if (k == "1080p" || k == "fhd") return "1080p";
            if (k == "720p60" || k == "720p_60" || k == "hd60") return "720p60";
            if (k == "720p" || k == "hd") return "720p";
            if (k == "480p" || k == "sd") return "480p";
            if (k == "360p" || k == "ld") return "360p";
            return k;
        }

        void LoadQualityPreference()
        {
            if (!CanPersistPictureSettings()) return;
            string savedKey = PlayerPrefs.GetString(QualityKeyPrefsKey, "");
            if (!string.IsNullOrWhiteSpace(savedKey))
            {
                PreferredQualityKey = NormalizeQualityKey(savedKey);
                PreferredQuality = TierForQualityKey(PreferredQualityKey);
                return;
            }
            int saved = PlayerPrefs.GetInt(QualityPrefsKey, 0);
            PreferredQuality = Enum.IsDefined(typeof(PlaybackQualityTier), saved)
                ? (PlaybackQualityTier)saved : PlaybackQualityTier.Auto;
            PreferredQualityKey = QualityKeyForTier(PreferredQuality);
        }

        public void SetPreferredQuality(PlaybackQualityTier tier, bool persist = true)
        {
            string key = QualityKeyForTier(tier);
            bool changed = PreferredQuality != tier || !string.Equals(PreferredQualityKey, key, StringComparison.OrdinalIgnoreCase);
            PreferredQuality = tier;
            PreferredQualityKey = key;
            if (persist && CanPersistPictureSettings())
            {
                PlayerPrefs.SetInt(QualityPrefsKey, (int)tier);
                PlayerPrefs.SetString(QualityKeyPrefsKey, key);
                PlayerPrefs.Save();
            }
            ApplyQualityBitrateHint(tier);
            if (changed) QualityChanged?.Invoke(tier);
        }

        public void SetPreferredQualityKey(string key, bool persist = true)
        {
            string normalized = NormalizeQualityKey(key);
            var tier = TierForQualityKey(normalized);
            bool changed = PreferredQuality != tier || !string.Equals(PreferredQualityKey, normalized, StringComparison.OrdinalIgnoreCase);
            PreferredQuality = tier;
            PreferredQualityKey = normalized;
            if (persist && CanPersistPictureSettings())
            {
                PlayerPrefs.SetInt(QualityPrefsKey, (int)tier);
                PlayerPrefs.SetString(QualityKeyPrefsKey, normalized);
                PlayerPrefs.Save();
            }
            ApplyQualityBitrateHint(tier);
            if (changed) QualityChanged?.Invoke(tier);
        }

        void ApplyQualityBitrateHint(PlaybackQualityTier tier)
        {
            if (tier == PlaybackQualityTier.Hd720 || tier == PlaybackQualityTier.Sd480 || tier == PlaybackQualityTier.Ld360)
                SetBitrateToLowest();
            else
                SetBitrateToHighest();
        }

        public enum PictureTone { Original, Warm, Cool }
        public PictureTone Tone { get; private set; }
        public const int PictureMin = -50, PictureMax = 50;
        public const string PicturePrefsKey = "ABPlayer.Picture.Settings";
        readonly int[] pictureValues = new int[4]; // [0]=Brightness, [1]=Contrast, [2]=Temp, [3]=Tint
        Vector4 toneGain = Vector4.one;
        Vector4 toneOffset = Vector4.zero;
        public event Action PictureSettingsChanged;

        public int GetPictureValue(int channel) => (uint)channel < 4 ? pictureValues[channel] : 0;
        public bool IsPictureNeutral => pictureValues[0] == 0 && pictureValues[1] == 0 && pictureValues[2] == 0 && pictureValues[3] == 0;
        public bool MatchesTonePreset(PictureTone preset) => preset switch
        {
            PictureTone.Warm => pictureValues[0] == 0 && pictureValues[1] == 0 && pictureValues[2] == 40 && pictureValues[3] == 0,
            PictureTone.Cool => pictureValues[0] == 0 && pictureValues[1] == 0 && pictureValues[2] == -40 && pictureValues[3] == 0,
            _ => IsPictureNeutral
        };

        internal static bool CanPersistPictureSettings()
        {
            var net = ABPlayer.PlayerApp.GetNetworkManager();
            if (net != null && net.Connections.IsPreview) return false;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (!string.IsNullOrEmpty(XrReplay.FixtureOrigin) ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ABPLAYER_PREVIEW_ORIGIN")))
                return false;
#endif
            return true;
        }

        void LoadPictureSettings()
        {
            if (!CanPersistPictureSettings()) return;
            string saved = PlayerPrefs.GetString(PicturePrefsKey, "");
            if (string.IsNullOrEmpty(saved)) return;
            string[] parts = saved.Split(',');
            if (parts.Length != 4) return;
            for (int i = 0; i < 4; i++)
                if (int.TryParse(parts[i], out int val))
                    pictureValues[i] = Mathf.Clamp(val, PictureMin, PictureMax);
        }

        void SavePictureSettings()
        {
            if (!CanPersistPictureSettings()) return;
            PlayerPrefs.SetString(PicturePrefsKey, $"{pictureValues[0]},{pictureValues[1]},{pictureValues[2]},{pictureValues[3]}");
        }

        public void SetPictureValue(int channel, int value, bool persist = true)
        {
            if ((uint)channel >= 4) return;
            int clamped = Mathf.Clamp(value, PictureMin, PictureMax);
            if (pictureValues[channel] == clamped) return;
            pictureValues[channel] = clamped;
            SyncToneEnum();
            ApplyPictureTone();
            if (persist) SavePictureSettings();
            PictureSettingsChanged?.Invoke();
        }

        public void SetPictureSettings(int brightness, int contrast, int temperature, int tint, bool persist = true)
        {
            pictureValues[0] = Mathf.Clamp(brightness, PictureMin, PictureMax);
            pictureValues[1] = Mathf.Clamp(contrast, PictureMin, PictureMax);
            pictureValues[2] = Mathf.Clamp(temperature, PictureMin, PictureMax);
            pictureValues[3] = Mathf.Clamp(tint, PictureMin, PictureMax);
            SyncToneEnum();
            ApplyPictureTone();
            if (persist) SavePictureSettings();
            PictureSettingsChanged?.Invoke();
        }

        public void ResetPictureSettings() => SetPictureTone(PictureTone.Original);

        public void SetPictureTone(PictureTone value)
        {
            switch (value)
            {
                case PictureTone.Warm:
                    SetPictureSettings(0, 0, 40, 0);
                    break;
                case PictureTone.Cool:
                    SetPictureSettings(0, 0, -40, 0);
                    break;
                default:
                    SetPictureSettings(0, 0, 0, 0);
                    break;
            }
        }

        void SyncToneEnum()
        {
            Tone = MatchesTonePreset(PictureTone.Warm) ? PictureTone.Warm
                : MatchesTonePreset(PictureTone.Cool) ? PictureTone.Cool
                : PictureTone.Original;
        }

        void ApplyToneToVideoMaterial()
        {
            var material = Relighted.GetSpaitalVideoMaterial();
            if (!material) return;
            if (material.HasProperty("_VideoToneGain")) material.SetVector("_VideoToneGain", toneGain);
            if (material.HasProperty("_VideoToneOffset")) material.SetVector("_VideoToneOffset", toneOffset);
        }

        void ApplyPictureTone()
        {
            float b = pictureValues[0] / 10f;
            float c = pictureValues[1] / 10f;
            float t = pictureValues[2] / 10f;
            float g = pictureValues[3] / 10f;
            float contrast = 1f + 0.07f * c;
            float rMul = t >= 0f ? 1f + 0.015f * t : 1f + 0.055f * t;
            float bMul = t >= 0f ? 1f - 0.055f * t : 1f - 0.015f * t;
            float gMul = 1f - 0.035f * g;
            toneGain = new Vector4(
                Mathf.Max(0.2f, contrast * rMul),
                Mathf.Max(0.2f, contrast * gMul),
                Mathf.Max(0.2f, contrast * bMul),
                1f);
            float off = 0.5f * (1f - contrast) + 0.035f * b;
            toneOffset = new Vector4(off, off, off, 0f);
            ApplyToneToVideoMaterial();
            ApplyResolutionPaywallFlatAlpha();
            if (panoOverlay)
            {
                float w = panoOverlay.colorScale.w;
                panoOverlay.colorScale = toneGain * w;
                panoOverlay.colorOffset = toneOffset * w;
            }
        }
        private float _resolutionPaywallFlatAlpha = 1f;
        private float _controllerDragFlatAlpha = 1f;
        private float _videoSwitchFlatAlpha = 1f;
        private float _flatAlphaTarget = 1f;
        private float _flatAlphaSmoothed = 1f;
        private Coroutine _resolutionPaywallFlatFadeCoroutine;

        public AndroidJavaObject PlayerAPI
        {
            get
            {
                if (_playerAPI == null && Application.platform == RuntimePlatform.Android && !_playerApiInitialized)
                {
                    _playerApiInitialized = true;
                    try
                    {
                        _playerAPI = new AndroidJavaObject("com.abplayer.xr.PlayerAPI");
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[MyVulkanSurfacePlugin] Failed to instantiate com.abplayer.xr.PlayerAPI: {e.Message}");
                    }
                }
                return _playerAPI;
            }
        }

        private void Awake()
        {
            Instance = this;
            if (ExternalTextureCreatedEvent == null)
                ExternalTextureCreatedEvent = new UnityEvent<Texture>();
            if (PlayingStatusChanged == null)
                PlayingStatusChanged = new UnityEvent();
            if (LoadingStatusChanged == null)
                LoadingStatusChanged = new UnityEvent();
            if (OnPlayedFiveSecondsEvent == null)
                OnPlayedFiveSecondsEvent = new UnityEvent();
            if (OnPlayedOneMinuteEvent == null)
                OnPlayedOneMinuteEvent = new UnityEvent();
            if (OnPlaybackEndedEvent == null)
                OnPlaybackEndedEvent = new UnityEvent();
            if (panoOverlayFadeInDuration <= 0f)
                panoOverlayFadeInDuration = 0.25f;
            if (FlatJavaCornerR <= 0f)
                FlatJavaCornerR = 0.08f;
            if (IsAndroidPlayer)
            {
                if (flatOverlayPreset) flatOverlayPreset.enabled = false;
                InitializePlayer();
                renderUpdate = GetUpdateTextureFunction();
                surfaceEvent = GetSurfaceEventBase();
                surfaceCommands = new CommandBuffer { name = "ABPlayer hardware video frame" };
            }
        }

        private void Start()
        {
            _videoProgressController = UnityEngine.Object.FindFirstObjectByType<VideoProgressController>(FindObjectsInactive.Include);
            _panoModeController = UnityEngine.Object.FindFirstObjectByType<PanoModeController>(FindObjectsInactive.Include);
            onDeviceDepth = GetComponent<OnDeviceDepthController>();
            if (!onDeviceDepth) onDeviceDepth = gameObject.AddComponent<OnDeviceDepthController>();
            LoadPictureSettings();
            LoadQualityPreference();
            LoadSpeedPreference();
            SyncToneEnum();
            SyncStereoLayoutToMaterials();
            ApplyPictureTone();
            if (IsAndroidPlayer) InitFlatOverlay();
        }

        private void Update()
        {
            TickPlayback();
            if (IsAndroidPlayer && panoRequested && panoSurfaceRouted && !panoDeadlineArmed &&
                !double.IsPositiveInfinity(panoDeadline) && HasFrame && !IsLoading)
            {
                panoDeadline = Math.Min(panoDeadline, Time.realtimeSinceStartupAsDouble + 3.0);
                panoDeadlineArmed = true;
            }
            if (Time.realtimeSinceStartupAsDouble >= panoDeadline)
            {
                panoDeadline = double.PositiveInfinity;
                panoDeadlineArmed = false;
                panoSurfaceRouted = false;
                _panoModeController?.TryExitPanoMode();
                if (panoRequested) DisablePanoMode();
                CallPlayerApi("ExitPano", ++panoVersion);
                FinishPanoExit();
            }
            if (IsAndroidPlayer && !flatOverlayFallbackTo3840 && !flatBound &&
                Time.realtimeSinceStartupAsDouble >= flatSurfaceFallbackDeadline)
            {
                flatSurfaceFallbackDeadline = double.PositiveInfinity;
                Debug.LogWarning("[MyVulkanSurfacePlugin] 5120x2160 flat OVROverlay timed out, falling back to 3840x2160");
                FallbackFlatOverlayTo3840();
            }
            if (IsAndroidPlayer && flatBound)
            {
                TickOnDevice3DAndroid();
                bool meshOwnsFlat = OnDevice3DMeshActive && !onDevice3DExiting;
                bool useFlat = !meshOwnsFlat && (!panoRequested || !panoOverlay || panoOverlay.colorScale.w < .99f);
                if (useFlat && !isFlatOverlayModeActive) EnableFlatOverlayMode();
                else if (!useFlat && isFlatOverlayModeActive)
                {
                    if (!meshOwnsFlat || onDevice3DMeshSettleFrames >= 2)
                        DisableFlatOverlayMode();
                }
                SetFlatOverlayVisible(!meshOwnsFlat && flatFrameReady && HasFrame && useFlat && !resumeTransitionActive &&
                    ABPlayer.PlayerApp.GetViewModel()?.CurrentView.Value?.IsFeedStream == true);
            }
            else if (!IsAndroidPlayer)
            {
                TickOnDevice3DDesktop();
            }
            if (surfaceCommands != null) TickNativeSurface();
            if (IsAndroidPlayer && wantsPlay && HighestResolutionWidth.Value == 0 && Time.unscaledTime >= nextResolutionReport)
            {
                nextResolutionReport = Time.unscaledTime + 1f;
                CallPlayerApi("ReportVideoHighestResolution");
            }
            if (isFlatOverlayModeActive)
            {
                _flatAlphaSmoothed = Mathf.MoveTowards(_flatAlphaSmoothed, _flatAlphaTarget, Time.unscaledDeltaTime * 4f);
                SyncFlatOverlayGeometryParameters(false);
                SyncFlatOverlayImmersiveParameters(false);
            }
        }

        private bool CallPlayerApi(string methodName, params object[] args)
        {
            var api = PlayerAPI;
            if (api == null) return false;
            try
            {
                if (args == null || args.Length == 0)
                    api.Call(methodName);
                else
                    api.Call(methodName, args);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[MyVulkanSurfacePlugin] PlayerAPI.{methodName} failed: {e.Message}");
                return false;
            }
        }

        public void InitializePlayer()
        {
            CallPlayerApi("InitializePlayer", gameObject.name);
            if (Mathf.Abs(PlaybackSpeed - 1f) >= 0.005f)
                CallPlayerApi("SetPlaybackSpeed", PlaybackSpeed);
        }

        public void Play()
        {
            if (string.IsNullOrEmpty(currentTrackedPlaySessionId) || PlaybackError != null) return;
            if (!wantsPlay && resumeTransitionActive) resumeDeadline = Time.realtimeSinceStartupAsDouble + (resumeGoal >= 0 ? 12 : 25);
            wantsPlay = true;
            deadline = Time.realtimeSinceStartupAsDouble + 25;
            if (IsAndroidPlayer) CallPlayerApi("Play");
            else { primaryDesktop?.SetPlaying(true); if (switchPending) secondaryDesktop?.SetPlaying(true); }
        }

        public void Pause()
        {
            wantsPlay = false;
            if (IsAndroidPlayer && !string.IsNullOrEmpty(currentTrackedPlaySessionId)) CallPlayerApi("Pause");
            else { primaryDesktop?.SetPlaying(false); secondaryDesktop?.SetPlaying(false); retiringDesktop?.SetPlaying(false); }
            _isPlyaingByAndroid = false;
            SetPlaybackState(false, false);
        }

        public void TogglePlayPause()
        {
            if (wantsPlay) Pause();
            else Play();
        }

        public void StopAndReleaseDecoder() => StopSession();

        public void PlaySingleItem(string url, string contentId, string playSessionId)
        {
            StartPlayback(url, contentId, playSessionId);
        }

        public void PlaySingleItem(string url, string contentId, string playSessionId, IReadOnlyDictionary<string,string> headers)
            => StartPlayback(url, contentId, playSessionId, headers);

        public void PlaySingleItem(string url, string contentId, string playSessionId, IReadOnlyDictionary<string,string> headers, long startPositionMs)
            => StartPlayback(url, contentId, playSessionId, headers, startPositionMs);

        public void PlaySingleItemForQuest3Below(string url, string contentId, string playSessionId)
        {
            PlaySingleItem(url, contentId, playSessionId);
        }

        public void PlayDescriptor(PlaybackSourceDescriptor descriptor, string contentId, string playSessionId, long startPositionMs = 0)
            => StartPlaybackDescriptor(descriptor, contentId, playSessionId, startPositionMs);

        private static void BindVideoTextureToMaterials(Texture tex)
        {
            float sourceIsGamma = IsAndroidPlayer ? 1f : 0f;
            Material spatialMat = Relighted.GetSpaitalVideoMaterial();
            if (spatialMat != null)
            {
                var inst = Instance;
                Texture screenTex = (inst != null && inst.OnDevice3DMeshActive && inst.onDeviceDepth != null &&
                                     inst.onDeviceDepth.ActiveSyncedRgbTexture != null)
                    ? inst.onDeviceDepth.ActiveSyncedRgbTexture
                    : tex;
                spatialMat.mainTexture = screenTex;
                if (spatialMat.HasProperty("_SourceIsGamma"))
                    spatialMat.SetFloat("_SourceIsGamma", sourceIsGamma);
            }
            var border = Relighted.GetNearSampleBarTexture();
            if (border && border.material)
            {
                border.material.SetTexture("_Tex", tex);
                if (border.material.HasProperty("_SourceIsGamma"))
                    border.material.SetFloat("_SourceIsGamma", sourceIsGamma);
            }
            var average = Relighted.GetScreenAverageTexture();
            if (average && average.material && average.material.HasProperty("_SourceIsGamma"))
                average.material.SetFloat("_SourceIsGamma", sourceIsGamma);
            if (IsAndroidPlayer)
            {
                var sampleBar = Relighted.GetSampleBarTexture();
                if (sampleBar && sampleBar.material && sampleBar.material.HasProperty("_SourceIsGamma"))
                    sampleBar.material.SetFloat("_SourceIsGamma", sourceIsGamma);
            }
            Material glowMat = Relighted.GetGlowingMeshMaterial();
            if (glowMat && glowMat.HasProperty("_MainTex")) glowMat.mainTexture = tex;
        }

        public void StartSendingProgress() => CallPlayerApi("startSendingProgress");
        public void StopSendingProgress() => CallPlayerApi("stopSendingProgress");

        double lastSeekAt;
        long pendingSeekTargetMs = -1;
        public long EffectivePositionMs =>
            pendingSeekTargetMs >= 0 && Time.realtimeSinceStartupAsDouble - lastSeekAt < 2.0
                ? pendingSeekTargetMs
                : PositionMs;

        bool AcceptDecoderPosition(long positionMs)
        {
            if (pendingSeekTargetMs < 0) return true;
            if (Math.Abs(positionMs - pendingSeekTargetMs) > 350 && Time.realtimeSinceStartupAsDouble - lastSeekAt < .6)
                return false;
            pendingSeekTargetMs = -1;
            return true;
        }

        public bool StepSeekSeconds(float deltaSeconds)
        {
            if (!CanSeek || !HasFrame || resumeTransitionActive || PlaybackError != null ||
                currentTrackedDurationMs <= 0 || !float.IsFinite(deltaSeconds) || Mathf.Abs(deltaSeconds) < .001f)
                return false;
            if ((_videoProgressController && _videoProgressController.isDraggingSlider) ||
                (_panoModeController && _panoModeController.isDraggingSlider)) return false;
            double now = Time.realtimeSinceStartupAsDouble;
            long baseMs = pendingSeekTargetMs >= 0 && now - lastSeekAt < .6 ? pendingSeekTargetMs : PositionMs;
            long targetMs = Math.Clamp(baseMs + (long)Math.Round(deltaSeconds * 1000d), 0L, currentTrackedDurationMs);
            float targetNorm = (float)((double)targetMs / currentTrackedDurationMs);
            if (HasPartialSeekCap && deltaSeconds > 0f)
            {
                float baseNorm = (float)((double)baseMs / currentTrackedDurationMs);
                if (baseNorm >= MaxSeekProgress - 0.002f)
                {
                    var mgr = ABPlayer.PlayerApp.GetVideoPlayerManager();
                    string tip = mgr != null && mgr.CurrentDisplayMode == PlaybackDisplayMode.PcRtx3D
                        ? "3D 转换中，已到达当前已转进度（切 2D 可快进）"
                        : "兼容流正在生成，已到达当前可拖动进度";
                    UnityEngine.Object.FindFirstObjectByType<ABPlayer.TopBarPanelView>(FindObjectsInactive.Include)
                        ?.ShowFeedback(tip, 2.0f);
                    return false;
                }
                targetNorm = Mathf.Min(targetNorm, MaxSeekProgress);
            }
            SeekToPosition(targetNorm);
            return true;
        }

        public void SeekToPosition(float normalizedProgress)
        {
            if (!CanSeek || PlaybackError != null || !float.IsFinite(normalizedProgress)) return;
            ManualSeekCount++;
            ClearNativeSubtitleCues();
            if (!IsAndroidPlayer) desktopGeneration++;
            onDeviceDepth?.NotifySeekOrDiscontinuity();
            if (IsAndroidPlayer && (onDevice3DRequested || OnDevice3DOverlayActive))
                CallPlayerApi("NotifyOnDevice3DDiscontinuity");
            float clamped = ClampSeekProgress(normalizedProgress);
            if (currentTrackedDurationMs > 0)
            {
                pendingSeekTargetMs = (long)Math.Round((double)clamped * currentTrackedDurationMs);
                lastSeekAt = Time.realtimeSinceStartupAsDouble;
                NotifySecondaryOfPrimarySeek(pendingSeekTargetMs);
                // Preview the requested time. PositionMs stays on the decoder clock until the seek lands.
                _videoProgressController?.UpdateTimeDisplay(pendingSeekTargetMs,currentTrackedDurationMs);
                _panoModeController?.UpdateTimeDisplay(pendingSeekTargetMs,currentTrackedDurationMs);
            }
            if (IsAndroidPlayer)
            {
                if (HasPartialSeekCap && pendingSeekTargetMs >= 0) CallPlayerApi("SeekToPositionMs", pendingSeekTargetMs);
                else CallPlayerApi("SeekToPosition", clamped);
            }
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            else if (desktopHls != null)
            {
                if (HasPartialSeekCap && pendingSeekTargetMs >= 0) desktopHls.SeekSeconds(pendingSeekTargetMs / 1000d);
                else desktopHls.Seek(clamped);
            }
#endif
            else if (desktopPlayer && desktopPlayer.canSetTime && desktopPlayer.length > 0)
                desktopPlayer.time = desktopPlayer.length * clamped;
            if (_videoProgressController != null)
            {
                _videoProgressController.UpdateProgressFromNative(clamped);
            }
            if (_panoModeController != null)
            {
                _panoModeController.UpdateProgressFromNative(clamped);
            }
        }

        public void SeekToPositionMs(long targetMs)
        {
            if (!CanSeek || PlaybackError != null || targetMs < 0) return;
            ClearNativeSubtitleCues();
            if (!IsAndroidPlayer) desktopGeneration++;
            onDeviceDepth?.NotifySeekOrDiscontinuity();
            if (IsAndroidPlayer && (onDevice3DRequested || OnDevice3DOverlayActive))
                CallPlayerApi("NotifyOnDevice3DDiscontinuity");
            long clampedMs = currentTrackedDurationMs > 0 ? Math.Clamp(targetMs, 0L, currentTrackedDurationMs) : targetMs;
            pendingSeekTargetMs = clampedMs;
            lastSeekAt = Time.realtimeSinceStartupAsDouble;
            NotifySecondaryOfPrimarySeek(pendingSeekTargetMs);
            if (currentTrackedDurationMs > 0)
            {
                _videoProgressController?.UpdateTimeDisplay(clampedMs, currentTrackedDurationMs);
                _panoModeController?.UpdateTimeDisplay(clampedMs, currentTrackedDurationMs);
                float norm = Mathf.Clamp01((float)((double)clampedMs / currentTrackedDurationMs));
                _videoProgressController?.UpdateProgressFromNative(norm);
                _panoModeController?.UpdateProgressFromNative(norm);
            }
            if (IsAndroidPlayer) CallPlayerApi("SeekToPositionMs", clampedMs);
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            else if (desktopHls != null) desktopHls.SeekSeconds(clampedMs / 1000d);
#endif
            else if (desktopPlayer && desktopPlayer.canSetTime)
                desktopPlayer.time = clampedMs / 1000d;
        }

        public void SeekToPositionForResume(float normalizedProgress)
        {
            if (!resumeTransitionActive || !CanSeek || resumeGoal >= 0 || !float.IsFinite(normalizedProgress)) return;
            resumeGoal = Mathf.Clamp01(normalizedProgress);
            resumeDeadline = Time.realtimeSinceStartupAsDouble + 12;
            if (IsAndroidPlayer)
            {
                if (!CallPlayerApi("SeekToPositionForResume", resumeGoal)) FailResume("failed");
            }
            else SeekToPosition(resumeGoal);
        }

        public void StartSendingTimeUpdate() => CallPlayerApi("startSendingTimeUpdate");
        public void StopSendingTimeUpdate() => CallPlayerApi("stopSendingTimeUpdate");
        public void SetBitrateToHighest() => CallPlayerApi("SetBitrateToHighest");
        public void SetBitrateToLowest() => CallPlayerApi("SetBitrateToLowest");
        public enum VideoProjection { Flat, Equirect180, Equirect360 }
        public VideoProjection Projection { get; private set; }
        bool vr180Preview => Projection != VideoProjection.Flat;
        Rect PanoDestination => Projection == VideoProjection.Equirect360 ? new Rect(0, 0, 1, 1) : new Rect(.25f, 0, .5f, 1);
        float lastFlatHeight = -1f, lastFlatAspect = -1f, lastFlatImmersive = -1f, lastFlatSlider = -1f, lastFlatRelightBlend = -1f, lastFlatOutwardPad = -1f;
        bool lastFlatEnvHoleMode, lastFlatRoomWindows, lastFlatFixed, lastFlatFeatherEnabled;
        bool flatEnvHoleModeInitialized;
        public void SetVr180FlatPreviewEnabled(bool enabled) => SetProjection(enabled ? VideoProjection.Equirect180 : VideoProjection.Flat);

        public void SetProjection(VideoProjection projection)
        {
            if (projection != VideoProjection.Flat && (onDevice3DRequested || OnDevice3DActive))
                RequestOnDevice3D(false, immediateExit: true);
            Projection = projection;
            if (vr180Preview) AspectRatio.Value = 14f / 9f;
            else if (lastNativeAspect > 0.01f && float.IsFinite(lastNativeAspect)) AspectRatio.Value = lastNativeAspect;
            CallPlayerApi("SetProjection", (int)projection);
            ApplyPanoEyeRects();
            FormatChanged?.Invoke();
        }

        public static Quaternion RollFreeRotation(Vector3 forward, Quaternion fallback, float pitchLimitDeg = 85f)
        {
            if (forward.sqrMagnitude < 1e-6f) return fallback;
            Vector3 dir = forward.normalized;
            float horiz = Mathf.Sqrt(dir.x * dir.x + dir.z * dir.z);
            float pitchDeg;
            float yawDeg;
            if (horiz < Mathf.Cos(pitchLimitDeg * Mathf.Deg2Rad) + 1e-5f)
            {
                Vector3 fbFwd = fallback * Vector3.forward;
                float fbHoriz = Mathf.Sqrt(fbFwd.x * fbFwd.x + fbFwd.z * fbFwd.z);
                yawDeg = fbHoriz > 1e-4f ? Mathf.Atan2(fbFwd.x, fbFwd.z) * Mathf.Rad2Deg : 0f;
                pitchDeg = Mathf.Sign(dir.y) * pitchLimitDeg;
            }
            else
            {
                yawDeg = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
                pitchDeg = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(dir.y, -1f, 1f)) * Mathf.Rad2Deg, -pitchLimitDeg, pitchLimitDeg);
            }
            return Quaternion.Euler(-pitchDeg, yawDeg, 0f);
        }

        Transform ResolvePanoEye()
        {
            if (_panoModeController && _panoModeController.centerEyeAnchor) return _panoModeController.centerEyeAnchor;
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (rig && rig.centerEyeAnchor) return rig.centerEyeAnchor;
            return Camera.main ? Camera.main.transform : null;
        }

        public void SetPanoZoom(float zoom)
        {
            if (!float.IsFinite(zoom)) return;
            float clamped = Mathf.Clamp(zoom, PanoZoomMin, PanoZoomMax);
            if (Mathf.Abs(PanoZoom - clamped) < 0.0005f) return;
            PanoZoom = clamped;
            CallPlayerApi("SetPanoZoom", PanoZoom);
            ApplyPanoEyeRects();
            FormatChanged?.Invoke();
        }

        public void SetPanoDisparity(float disparity)
        {
            if (!float.IsFinite(disparity)) return;
            float clamped = Mathf.Clamp(disparity, PanoDisparityMin, PanoDisparityMax);
            bool changed = Mathf.Abs(PanoDisparity - clamped) >= 0.00001f;
            PanoDisparity = clamped;
            CallPlayerApi("SetPanoDisparity", PanoDisparity);
            CallPlayerApi("SetPanoZoom", PanoZoom);
            // Keep flat 3D disparity in sync from one single source of truth so resets & switches never leak.
            SetFlatHorizontalDisparityAdjustment(Mathf.Clamp(0.015f + PanoDisparity, 0f, 0.05f));
            if (changed) FormatChanged?.Invoke();
        }

        void ApplyPanoEyeRects()
        {
            if (!panoOverlay || !panoRequested) return;
            if (IsAndroidPlayer && !panoFrameReady) return;
            // True 3D ray-sphere distance zoom runs inside FlatVideo.frag (uPanoZoom);
            // keep full-resolution per-eye equirect rects intact for distortion-free projection.
            Rect baseDest = PanoDestination;
            panoOverlay.SetSrcDestRects(new Rect(0f, 0f, 0.5f, 1f), new Rect(0.5f, 0f, 0.5f, 1f), baseDest, baseDest);
        }

        // The input router can pass successive controller rays without moving the
        // decoder or its surface. Rebuild from forward/up so repeated drags retain zero roll.
        [UnityEngine.Scripting.Preserve]
        public void RotatePanorama(Vector3 previousRay, Vector3 currentRay)
        {
            if (!panoRequested || previousRay.sqrMagnitude < .0001f || currentRay.sqrMagnitude < .0001f) return;
            Vector3 heading = Quaternion.FromToRotation(previousRay.normalized, currentRay.normalized) * (panoOrientation * Vector3.forward);
            panoOrientation = RollFreeRotation(heading, panoOrientation, 85f);
            if (panoOverlay) panoOverlay.transform.rotation = panoOrientation;
            PanoramaOrientationChanged?.Invoke();
        }

        public void NudgePanorama(float yawDeg, float pitchDeg)
        {
            if (!panoRequested || !float.IsFinite(yawDeg) || !float.IsFinite(pitchDeg)) return;
            Vector3 fwd = panoOrientation * Vector3.forward;
            float horiz = Mathf.Sqrt(fwd.x * fwd.x + fwd.z * fwd.z);
            float curYaw = horiz > 1e-4f ? Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg : 0f;
            float curPitch = Mathf.Asin(Mathf.Clamp(fwd.y, -1f, 1f)) * Mathf.Rad2Deg;
            float nextYaw = curYaw + yawDeg;
            float nextPitch = Mathf.Clamp(curPitch + pitchDeg, -85f, 85f);
            panoOrientation = Quaternion.Euler(-nextPitch, nextYaw, 0f);
            if (panoOverlay) panoOverlay.transform.rotation = panoOrientation;
            PanoramaOrientationChanged?.Invoke();
        }

        public void ResetPanoramaDirection()
        {
            panoOrientation = panoAnchorRotation;
            if (panoOverlay) panoOverlay.transform.rotation = panoOrientation;
            PanoramaOrientationChanged?.Invoke();
        }

        readonly Tween panoFade = new();
        public void AlignPanoToGaze(Transform eye)
        {
            if (!eye) return;
            panoAnchorPosition = eye.position;
            panoAnchorRotation = RollFreeRotation(eye.forward, panoAnchorRotation, 85f);
            panoOrientation = panoAnchorRotation;
            if (panoOverlay) panoOverlay.transform.SetPositionAndRotation(panoAnchorPosition, panoOrientation);
            PanoramaOrientationChanged?.Invoke();
        }

        public void AlignPanoForward(Transform eye) => AlignPanoToGaze(eye);

        public void EnablePanoMode()
        {
            if (onDevice3DRequested || OnDevice3DActive) ForceAbortOnDevice3D();
            if (panoRequested) return;
            panoRequested = true;
            panoVersion++;
            panoSurfaceRouted = false;
            panoDeadlineArmed = false;
            panoFrameReady = false;
            IsPanoMode.Value = true;
            Transform eye = ResolvePanoEye();
            if (eye) AlignPanoToGaze(eye);
            FormatChanged?.Invoke();
            if (!IsAndroidPlayer) return;
            // Allow generous initial decode/buffering time; once HasFrame && !IsLoading && routed, enforce 3s surface deadline.
            panoDeadline = Time.realtimeSinceStartupAsDouble + 20.0;
            panoFade.Stop(this);
            CallPlayerApi("SetPanoDisparity", PanoDisparity);
            CallPlayerApi("SetPanoZoom", PanoZoom);
            if (panoOverlay)
            {
                panoOverlay.transform.SetPositionAndRotation(panoAnchorPosition, panoOrientation);
                if (panoOverlay.externalSurfaceObject != IntPtr.Zero) BindPano(panoOverlay);
                return;
            }
            var host = new GameObject("PanoModeOverlay");
            host.SetActive(false);
            host.transform.SetParent(transform, false);
            host.transform.SetPositionAndRotation(panoAnchorPosition, panoOrientation);
            var layer = host.AddComponent<OVROverlay>();
            panoOverlay = layer;
            layer.currentOverlayType = OVROverlay.OverlayType.Underlay;
            layer.currentOverlayShape = OVROverlay.OverlayShape.Equirect;
            layer.isExternalSurface = true;
            layer.externalSurfaceWidth = 7680;
            layer.externalSurfaceHeight = 3840;
            layer.compositionDepth = -1;
            layer.overrideTextureRectMatrix = true;
            layer.overridePerLayerColorScaleAndOffset = true;
            layer.colorScale = Vector4.zero;
            layer.SetSrcDestRects(Rect.zero, Rect.zero, Rect.zero, Rect.zero);
            layer.externalSurfaceObjectCreated += () => BindPano(layer);
            host.SetActive(true);
        }

        public void DisablePanoMode()
        {
            panoRequested = false;
            panoSurfaceRouted = false;
            panoDeadlineArmed = false;
            panoFrameReady = false;
            IsPanoMode.Value = false;
            FormatChanged?.Invoke();
            if (!IsAndroidPlayer) return;
            int version = ++panoVersion;
            panoDeadline = Time.realtimeSinceStartupAsDouble + Math.Max(.5f, panoOverlayFadeOutDuration) + 1;
            if (!panoOverlay) { CallPlayerApi("ExitPano", version); return; }
            var layer = panoOverlay;
            float from = layer.colorScale.w;
            panoFade.Play(this, panoOverlayFadeOutDuration, t =>
            {
                if (!layer) return;
                float a = Mathf.Lerp(from, 0f, t);
                layer.colorScale = toneGain * a;
                layer.colorOffset = toneOffset * a;
                if (t >= 1f && !panoRequested && version == panoVersion) CallPlayerApi("ExitPano", version);
            });
        }

        void BindPano(OVROverlay layer)
        {
            if (!panoRequested || layer != panoOverlay || layer.externalSurfaceObject == IntPtr.Zero) return;
            using var surface = new AndroidJavaObject(layer.externalSurfaceObject);
            CallPlayerApi("RoutePano", surface, panoVersion);
            panoSurfaceRouted = true;
            if (HasFrame && !IsLoading)
            {
                panoDeadline = Time.realtimeSinceStartupAsDouble + 3.0;
                panoDeadlineArmed = true;
            }
        }

        public void InitFlatOverlay()
        {
            if (!flatOverlayPreset || _flatOverlay) return;
            // MainContentRoot is deactivated on navigation. Its transform is a placement template.
            // The decoder must keep the same native window across Search -> Feed.
            _flatOverlayGameObject = Instantiate(flatOverlayPreset.gameObject);
            _flatOverlayGameObject.name = "ABPlayer Flat Video Surface";
            _flatOverlay = _flatOverlayGameObject.GetComponent<OVROverlay>();
            _flatOverlay.isDynamic = false;
            _flatOverlay.externalSurfaceWidth = flatOverlayFallbackTo3840 ? FlatOverlayFallbackWidth : FlatOverlaySurfaceWidth;
            _flatOverlay.externalSurfaceHeight = flatOverlayFallbackTo3840 ? FlatOverlayFallbackHeight : FlatOverlaySurfaceHeight;
            _flatOverlay.useAutomaticFiltering = false;
            _flatOverlay.useEfficientSharpen = false;
            _flatOverlay.useExpensiveSharpen = false;
            _flatOverlay.useExpensiveSuperSample = false;
            _flatOverlay.useBicubicFiltering = false;
            _flatOverlay.useEfficientSupersample = true;
            _flatOverlay.overrideTextureRectMatrix = true;
            _flatOverlay.overridePerLayerColorScaleAndOffset = true;
            SetEyeRects(_flatOverlay, new Rect(0, 0, 1, 1));
            _flatOverlay.externalSurfaceObjectCreated += BindFlat;
            SetFlatOverlayVisible(false);
            SyncFlatTransform();
            _flatOverlayGameObject.SetActive(true);
            _flatOverlay.enabled = true;
            if (_flatOverlay.externalSurfaceObject != IntPtr.Zero) BindFlat();
            if (IsAndroidPlayer && !flatBound && !flatOverlayFallbackTo3840)
                flatSurfaceFallbackDeadline = Time.realtimeSinceStartupAsDouble + 2.0;
            ApplyResolutionPaywallFlatAlpha();
        }

        void LateUpdate()
        {
            SyncFlatTransform();
            if (panoRequested && panoOverlay)
            {
                Transform eye = ResolvePanoEye();
                if (eye) panoAnchorPosition = eye.position;
                panoOverlay.transform.SetPositionAndRotation(panoAnchorPosition, panoOrientation);
            }
            if (isFlatOverlayModeActive)
            {
                SyncFlatMonoHalfState(false);
                Relighted.Instance?.syncShaderVariable?.Sync();
                SyncFlatOverlayGeometryParameters(false);
                SyncFlatOverlayImmersiveParameters(false);
            }
            else if (flatMonoHalfSentAllowed || flatUsesMonoHalfRects)
            {
                SyncFlatMonoHalfState(false);
            }
        }

        internal void SyncFlatTransform()
        {
            if (!_flatOverlay || !flatOverlayPreset) return;
            var source = FixedVenueAdapter.IsSeated ? FixedVenueAdapter.Screen : flatOverlayPreset.transform;
            _flatOverlay.transform.SetPositionAndRotation(source.position, source.rotation);
            _flatOverlay.transform.localScale = source.lossyScale;
        }

        void SyncStereoLayoutToMaterials()
        {
            foreach (var material in new[] { Relighted.GetSpaitalVideoMaterial(), Relighted.GetSptialVideoGlowingMaterial(), Relighted.GetGlowingMeshMaterial() })
                if (material && material.HasProperty("_StereoLayout")) material.SetFloat("_StereoLayout", StereoLayout);
            ApplyToneToVideoMaterial();
            var border = Relighted.GetNearSampleBarTexture();
            if (border && border.material) border.material.SetFloat("_StereoLayout", StereoLayout);
        }

        public void SetStereoLayout(int mode)
        {
            mode = Mathf.Clamp(mode, 0, 2);
            bool changed = StereoLayout != mode;
            StereoLayout = mode;
            if (mode != 0 && (onDevice3DRequested || OnDevice3DActive))
                RequestOnDevice3D(false, immediateExit: true);
            if (changed && IsAndroidPlayer && !string.IsNullOrEmpty(CurrentTrackId)) CallPlayerApi("SetStereoLayout", CurrentTrackId, mode);
            if (changed && !IsAndroidPlayer && VideoTexture && VideoTexture.height > 0)
            {
                lastNativeAspect = (float)VideoTexture.width / VideoTexture.height * (mode == 1 ? .5f : mode == 2 ? 2f : 1f);
                if (!vr180Preview) AspectRatio.Value = lastNativeAspect;
            }
            SyncStereoLayoutToMaterials();
            SyncFlatMonoHalfState(false);
            if (_flatOverlay) SetEyeRects(_flatOverlay, new Rect(0, 0, 1, 1));
            if (changed && isFlatOverlayModeActive)
            {
                ConfigureFlatSampling();
                SyncFlatOverlayGeometryParameters(false);
            }
            if (changed) ApplyResolutionPaywallFlatAlpha();
            if (panoOverlay && panoRequested)
                ApplyPanoEyeRects();
            if (changed) FormatChanged?.Invoke();
        }

        public void NotifyFormatChanged() => FormatChanged?.Invoke();

        void SetEyeRects(OVROverlay overlay, Rect dest)
        {
            if (overlay == _flatOverlay && flatUsesMonoHalfRects)
                overlay.SetSrcDestRects(new Rect(0, 0, .5f, 1), new Rect(0, 0, .5f, 1), dest, dest);
            else
                overlay.SetSrcDestRects(new Rect(0, 0, .5f, 1), new Rect(.5f, 0, .5f, 1), dest, dest);
        }

        bool WantFlatMonoHalf() => ComputeShouldUseFlatMonoHalf(
            IsAndroidPlayer,
            isFlatOverlayModeActive,
            Projection == VideoProjection.Flat,
            StereoLayout,
            onDevice3DRequested,
            OnDevice3DOverlayActive,
            onDevice3DExiting,
            stereoUpgradeHandoffActive,
            switchPending && secondaryLayout != 0);

        internal void SyncFlatMonoHalfState(bool force = false)
        {
            if (!IsAndroidPlayer) return;
            bool wantMonoHalf = WantFlatMonoHalf();
            if (wantMonoHalf)
            {
                waitingForFlatStereoPackingAck = false;
                flatStereoPackingAckDeadline = double.PositiveInfinity;
                if (!flatUsesMonoHalfRects)
                {
                    flatUsesMonoHalfRects = true;
                    if (_flatOverlay) SetEyeRects(_flatOverlay, new Rect(0, 0, 1, 1));
                }
                if (force || !flatMonoHalfSentAllowed)
                {
                    if (CallPlayerApi("SetFlatMonoHalfAllowed", true, flatStereoAckEpoch))
                        flatMonoHalfSentAllowed = true;
                }
                return;
            }

            if (force || flatMonoHalfSentAllowed || (flatUsesMonoHalfRects && !waitingForFlatStereoPackingAck))
            {
                flatStereoAckEpoch++;
                bool sent = CallPlayerApi("SetFlatMonoHalfAllowed", false, flatStereoAckEpoch);
                if (sent)
                {
                    flatMonoHalfSentAllowed = false;
                    if (flatUsesMonoHalfRects)
                    {
                        waitingForFlatStereoPackingAck = true;
                        flatStereoPackingAckDeadline = Time.realtimeSinceStartupAsDouble + 0.35;
                    }
                }
                else if (!flatBound)
                {
                    flatMonoHalfSentAllowed = false;
                    waitingForFlatStereoPackingAck = false;
                    flatStereoPackingAckDeadline = double.PositiveInfinity;
                    if (flatUsesMonoHalfRects)
                    {
                        flatUsesMonoHalfRects = false;
                        if (_flatOverlay) SetEyeRects(_flatOverlay, new Rect(0, 0, 1, 1));
                    }
                }
            }

            if (waitingForFlatStereoPackingAck && Time.realtimeSinceStartupAsDouble >= flatStereoPackingAckDeadline)
            {
                // Keep sampling the valid left half until native GL confirms a full-SBS swap;
                // never expose an unrendered right half on timeout.
                flatStereoPackingAckDeadline = Time.realtimeSinceStartupAsDouble + 0.35;
                CallPlayerApi("SetFlatMonoHalfAllowed", false, flatStereoAckEpoch);
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnFlatStereoPackingReady(string payload)
        {
            if (!IsAndroidPlayer) return;
            if (!int.TryParse(payload, out int epoch) || epoch != flatStereoAckEpoch) return;
            if (WantFlatMonoHalf()) return;
            waitingForFlatStereoPackingAck = false;
            flatStereoPackingAckDeadline = double.PositiveInfinity;
            if (flatUsesMonoHalfRects)
            {
                flatUsesMonoHalfRects = false;
                if (_flatOverlay) SetEyeRects(_flatOverlay, new Rect(0, 0, 1, 1));
            }
        }

        void FallbackFlatOverlayTo3840()
        {
            if (flatOverlayFallbackTo3840) return;
            flatOverlayFallbackTo3840 = true;
            if (IsAndroidPlayer && flatOverlayPreset)
            {
                bool wasVisible = FlatOverlayVisible;
                flatUsesMonoHalfRects = false;
                flatMonoHalfSentAllowed = false;
                waitingForFlatStereoPackingAck = false;
                flatStereoPackingAckDeadline = double.PositiveInfinity;
                CallPlayerApi("ClearFlatOVRSurface");
                if (_flatOverlay)
                {
                    _flatOverlay.externalSurfaceObjectCreated -= BindFlat;
                    _flatOverlay.enabled = false;
                }
                if (_flatOverlayGameObject)
                {
                    _flatOverlayGameObject.SetActive(false);
                    Destroy(_flatOverlayGameObject);
                    _flatOverlayGameObject = null;
                }
                _flatOverlay = null;
                flatBound = false;
                flatFrameReady = false;
                flatSurfaceFallbackDeadline = double.PositiveInfinity;
                InitFlatOverlay();
                if (wasVisible)
                    SetFlatOverlayVisible(true);
                if (wasVisible && isFlatOverlayModeActive)
                    ConfigureFlatSampling();
            }
        }

        void BindFlat()
        {
            if (!_flatOverlay || _flatOverlay.externalSurfaceObject == IntPtr.Zero) return;
            using var surface = new AndroidJavaObject(_flatOverlay.externalSurfaceObject);
            flatFrameReady = false;
            flatBound = CallPlayerApi("SetFlatOVRSurface", surface);
            if (flatBound) flatSurfaceFallbackDeadline = double.PositiveInfinity;
            if (flatBound && isFlatOverlayModeActive) EnableFlatOverlayMode();
            SyncFlatMonoHalfState(true);
            ApplyResolutionPaywallFlatAlpha();
        }

        public void EnableFlatOverlayMode()
        {
            isFlatOverlayModeActive = true;
            _flatAlphaTarget = (IsPlaying.Value || HasFrame) ? 1f : 0f;
            _flatAlphaSmoothed = _flatAlphaTarget;
            ConfigureFlatSampling();
            SyncFlatMonoHalfState(false);
            CallPlayerApi("EnableFlatOverlayMode");
        }

        public void DisableFlatOverlayMode()
        {
            if (!isFlatOverlayModeActive) return;
            isFlatOverlayModeActive = false;
            flatFrameReady = false;
            _flatAlphaSmoothed = 0f;
            _flatAlphaTarget = 0f;
            SyncFlatMonoHalfState(false);
            CallPlayerApi("DisableFlatOverlayMode");
        }

        public void SetResumeTransitionActive(bool active)
        {
            if (resumeTransitionActive == active) return;
            resumeTransitionActive = active;
            resumeGoal = -1f;
            resumeDeadline = active ? Time.realtimeSinceStartupAsDouble + 25 : double.PositiveInfinity;
            if (active)
            {
                SetFlatOverlayVisible(false);
            }
            ABPlayer.PlayerApp.GetVideoPlayerManager()?.RefreshPlaybackState();
        }

        public void SetFlatOverlayVisible(bool visible)
        {
            visible &= !resumeTransitionActive;
            FlatOverlayVisible = visible;
            ApplyResolutionPaywallFlatAlpha();
        }

        public void SetResolutionPaywallDimmed(bool dimmed)
        {
            float target = dimmed ? 0.35f : 1f;
            FadeResolutionPaywallFlatAlpha(target, 0.25f);
            Relighted.FadeResolutionPaywallVisualAlpha(target, dimmed ? 0.2f : 1f, 0.25f);
        }

        public void FadeResolutionPaywallFlatAlpha(float targetAlpha, float duration)
        {
            if (_resolutionPaywallFlatFadeCoroutine != null)
            {
                StopCoroutine(_resolutionPaywallFlatFadeCoroutine);
            }
            _resolutionPaywallFlatFadeCoroutine = StartCoroutine(FadeResolutionPaywallFlatAlphaRoutine(Mathf.Clamp01(targetAlpha), duration));
        }

        private System.Collections.IEnumerator FadeResolutionPaywallFlatAlphaRoutine(float targetAlpha, float duration)
        {
            float start = _resolutionPaywallFlatAlpha;
            float elapsed = 0f;
            while (elapsed < duration && duration > 0f)
            {
                elapsed += Time.unscaledDeltaTime;
                _resolutionPaywallFlatAlpha = Mathf.Lerp(start, targetAlpha, Mathf.Clamp01(elapsed / duration));
                ApplyResolutionPaywallFlatAlpha();
                yield return null;
            }
            _resolutionPaywallFlatAlpha = targetAlpha;
            ApplyResolutionPaywallFlatAlpha();
            _resolutionPaywallFlatFadeCoroutine = null;
        }

        public void SetControllerDragFlatVisualAlpha(float alpha)
        {
            _controllerDragFlatAlpha = Mathf.Clamp01(alpha);
            ApplyResolutionPaywallFlatAlpha();
        }

        public void SetVideoSwitchFlatVisualAlpha(float alpha)
        {
            _videoSwitchFlatAlpha = Mathf.Clamp01(alpha);
            ApplyResolutionPaywallFlatAlpha();
        }

        public static bool ComputeFlatUnderlayUsesOpaqueMask(bool seated, bool envHoleMode, bool roomWindows) =>
            seated || (envHoleMode && !roomWindows);

        public static float ComputeFlatOverlayColorScaleFactor(bool present, float visualAlpha, bool envHoleMode)
        {
            if (!present || visualAlpha <= 0.0005f) return 0f;
            // In virtual environments EnvironmentScreenHole owns overall visual opacity A (hole = A * M),
            // so keep underlay colorScale unattenuated (1.0 * toneGain) to prevent A^2 double dimming.
            return envHoleMode ? 1f : Mathf.Clamp01(visualAlpha);
        }

        public void ApplyResolutionPaywallFlatAlpha()
        {
            if (_flatOverlay == null) return;
            bool surfaceReady = !IsAndroidPlayer || flatBound || _flatOverlay.externalSurfaceObject != IntPtr.Zero;
            bool present = FlatOverlayVisible && !VirtualEnvironmentManager.ScreenHiddenForTransition;
            _flatOverlay.hidden = !present && surfaceReady;
            float rawA = present ? Mathf.Clamp01(_resolutionPaywallFlatAlpha * _controllerDragFlatAlpha * _videoSwitchFlatAlpha) : 0f;
            bool holeOwnsOpacity = VirtualEnvironmentManager.RequiresUnderlayHolePunch && !VirtualEnvironmentManager.RoomWindowsVisible;
            float layerMul = ComputeFlatOverlayColorScaleFactor(present, rawA, holeOwnsOpacity);
            _flatOverlay.colorScale = toneGain * layerMul;
            _flatOverlay.colorOffset = toneOffset * layerMul;
        }

        public void SetFlatFeatherPixels(int pixels) => SetFlatFeatherWidth((float)pixels / Mathf.Max(1, FlatOverlay ? FlatOverlay.externalSurfaceHeight : 2160));
        public void SetFlatCornerUV(float uv) => CallPlayerApi("SetFlatCornerUV", uv);
        public void SetFlatFeatherWidth(float width) => CallPlayerApi("SetFlatFeatherWidth", width);
        public void SetFlatRelightBlend(float blend) => CallPlayerApi("SetFlatRelightBlend", blend);
        public void SetFlatOutwardPad(float pad) => CallPlayerApi("SetFlatOutwardPad", Mathf.Max(0f, pad));
        public void SetFlatScreenAspectRatio(float aspect) => CallPlayerApi("SetFlatScreenAspectRatio", aspect);
        public void SetFlatHorizontalDisparityAdjustment(float adj) => CallPlayerApi("SetFlatHorizontalDisparityAdjustment", Mathf.Clamp(adj, 0f, .99f));
        public void SetFlatImmersive(float immersive) => CallPlayerApi("SetFlatImmersive", immersive);
        public void SetFlatSliderValue(float val) => CallPlayerApi("SetFlatSliderValue", val);

        public void HandleScreenTransformUpdated()
        {
            SyncFlatTransform();
            SyncFlatOverlayGeometryParameters(false);
        }

        public void SyncFlatOverlayGeometryParameters(bool force)
        {
            if (!isFlatOverlayModeActive) return;
            Transform screenTr = Relighted.GetScreenTransform();
            if (screenTr == null) return;
            Vector3 scale = screenTr.localScale;
            float h = Mathf.Max(0.001f, scale.y);
            float aspect = scale.x / h;
            bool envHoleMode = VirtualEnvironmentManager.RequiresUnderlayHolePunch;
            bool roomWindows = VirtualEnvironmentManager.RoomWindowsVisible;
            bool featherEnabled = Relighted.IsVideoFeatherEnabled();
            float outwardPad = Relighted.ComputeOutwardPadNormForLocalHeight(h);
            bool square = FixedVenueAdapter.IsSeated;
            bool modeChanged = !flatEnvHoleModeInitialized || envHoleMode != lastFlatEnvHoleMode ||
                roomWindows != lastFlatRoomWindows || square != lastFlatFixed || featherEnabled != lastFlatFeatherEnabled;
            bool padChanged = Mathf.Abs(outwardPad - lastFlatOutwardPad) > 0.0005f;
            if (force || modeChanged || padChanged || Mathf.Abs(h - lastFlatHeight) > .001f || Mathf.Abs(aspect - lastFlatAspect) > .001f)
            {
                lastFlatHeight = h;
                lastFlatAspect = aspect;
                lastFlatEnvHoleMode = envHoleMode;
                lastFlatRoomWindows = roomWindows;
                lastFlatOutwardPad = outwardPad;
                lastFlatFeatherEnabled = featherEnabled;
                flatEnvHoleModeInitialized = true;
                // In fixed venues and full virtual environments, keep FlatScreenUnderlay 100% opaque (feather=0, corner=0)
                // so uCrop never trims left/right edges while EnvironmentScreenHole owns the rounded/feathered mask.
                // In MR room-window environments (pelagic-mr), real room passthrough walls sit at eye-buffer alpha=0,
                // so FlatScreenUnderlay must keep its normal feathered/clean-corner mask to feather against room walls.
                // In 2D passthrough with 3D-linked feathering active, pass feather=0 with clean 2.2cm corner radius.
                lastFlatFixed = square;
                bool opaqueUnderlay = ComputeFlatUnderlayUsesOpaqueMask(square, envHoleMode, roomWindows);
                float featherW = opaqueUnderlay ? 0f : (featherEnabled ? (.084f / h) : 0f);
                float cornerUv = opaqueUnderlay ? 0f : (featherEnabled ? (FlatJavaCornerR / h) : (Relighted.CleanCornerMetres / h));
                float effOutwardPad = opaqueUnderlay || !featherEnabled ? 0f : outwardPad;
                Material glowMat = Relighted.GetSptialVideoGlowingMaterial();
                bool suppressFlatFeather = (envHoleMode && !roomWindows) || !featherEnabled;
                float immersive = suppressFlatFeather || !glowMat ? 0f : glowMat.GetFloat("_Immersive");
                float slider = glowMat ? glowMat.GetFloat("_SliderValue") : (lastFlatSlider >= 0f ? lastFlatSlider : 0.61146724f);
                float relightBlend = suppressFlatFeather || !glowMat
                    ? 0f
                    : (glowMat.HasProperty("_RelightBlend") ? Mathf.Clamp01(glowMat.GetFloat("_RelightBlend")) : 0f);
                lastFlatImmersive = immersive;
                lastFlatSlider = slider;
                lastFlatRelightBlend = relightBlend;
                CallPlayerApi("SetFlatPresentation", aspect, cornerUv, featherW, effOutwardPad,
                    immersive, slider, relightBlend, NativeEyeFlatten);
                if (modeChanged) ApplyResolutionPaywallFlatAlpha();
            }
        }

        public void SyncFlatOverlayImmersiveParameters(bool force)
        {
            if (!isFlatOverlayModeActive) return;
            Material mat = Relighted.GetSptialVideoGlowingMaterial();
            if (mat == null) return;
            bool suppressFlatFeather = (VirtualEnvironmentManager.RequiresUnderlayHolePunch && !VirtualEnvironmentManager.RoomWindowsVisible) || !Relighted.IsVideoFeatherEnabled();
            float immersive = suppressFlatFeather ? 0f : mat.GetFloat("_Immersive");
            float slider = mat.GetFloat("_SliderValue");
            float relightBlend = suppressFlatFeather ? 0f : (mat.HasProperty("_RelightBlend") ? Mathf.Clamp01(mat.GetFloat("_RelightBlend")) : 0f);
            bool immAtEdge = (immersive <= .0005f || immersive >= .9995f) && Mathf.Abs(immersive - lastFlatImmersive) > .0001f;
            if (force || immAtEdge || Mathf.Abs(immersive - lastFlatImmersive) > .004f)
            {
                SetFlatImmersive(immersive);
                lastFlatImmersive = immersive;
            }
            bool sliderAtEdge = (slider <= .0005f || slider >= .9995f) && Mathf.Abs(slider - lastFlatSlider) > .0001f;
            if (force || sliderAtEdge || Mathf.Abs(slider - lastFlatSlider) > .004f)
            {
                SetFlatSliderValue(slider);
                lastFlatSlider = slider;
            }
            bool relightAtEdge = (relightBlend <= .0005f || relightBlend >= .9995f) && Mathf.Abs(relightBlend - lastFlatRelightBlend) > .0001f;
            if (force || relightAtEdge || Mathf.Abs(relightBlend - lastFlatRelightBlend) > .004f)
            {
                SetFlatRelightBlend(relightBlend);
                lastFlatRelightBlend = relightBlend;
            }
        }

        void QueueSurfaceEvent(int retireId = 0, bool drain = false)
        {
            surfaceCommands.Clear();
            surfaceCommands.IssuePluginEventAndData(renderUpdate, drain ? surfaceEvent + 1 : surfaceEvent, new IntPtr(retireId));
            Graphics.ExecuteCommandBuffer(surfaceCommands);
        }
        internal void SyncAndroidOnDevice3DParams(float strength, float convergence)
        {
            if (IsAndroidPlayer && (onDevice3DRequested || OnDevice3DOverlayActive))
                CallPlayerApi("SetOnDevice3DParams", strength, convergence);
        }

        void UpdateQuestGpuBoostForOnDevice3D(bool boost)
        {
            if (!IsAndroidPlayer) return;
            try
            {
                // ZipDepth WI8 runs on ARM64 CPU XNNPACK (3 threads) so the Adreno GPU stays
                // dedicated to Passthrough + 90 Hz UI + 4K60 video. Boost CPU only while 3D is active.
                OVRManager.suggestedCpuPerfLevel = boost
                    ? OVRManager.ProcessorPerformanceLevel.Boost
                    : OVRManager.ProcessorPerformanceLevel.SustainedHigh;
                OVRManager.suggestedGpuPerfLevel = OVRManager.ProcessorPerformanceLevel.SustainedHigh;
            }
            catch { /* Editor/non-OVR fallback */ }
        }

        public bool RequestOnDevice3D(bool enabled, bool immediateExit = false)
        {
            if (!onDeviceDepth)
            {
                onDeviceDepth = GetComponent<OnDeviceDepthController>();
                if (!onDeviceDepth) onDeviceDepth = gameObject.AddComponent<OnDeviceDepthController>();
            }
            if (enabled)
            {
                if (!HasFrame || PlaybackError != null || panoRequested || Projection != VideoProjection.Flat || StereoLayout != 0 ||
                    IsOnDevice3DResolutionUnsupported)
                    return false;
                if (IsAndroidPlayer)
                {
                    bool preserveExiting = onDevice3DExiting;
                    onDevice3DRequested = true;
                    onDevice3DExiting = preserveExiting;
                    OnDevice3DMeshActive = false;
                    onDevice3DPausedRetried = false;
                    onDevice3DMeshSettleFrames = 0;
                    double nowAndroid = Time.realtimeSinceStartupAsDouble;
                    onDevice3DExitDeadline = preserveExiting ? nowAndroid + 0.6 : double.PositiveInfinity;
                    // Cold OpenCL kernel compilation after a fresh APK install can take 12-18s under 4K60 load;
                    // warm launches from cache complete in <0.5s.
                    onDevice3DWarmupDeadline = nowAndroid + 30.0;
                    onDevice3DPausedRetryAt = double.PositiveInfinity;
                    UpdateQuestGpuBoostForOnDevice3D(true);
                    if (flatBound && !isFlatOverlayModeActive) EnableFlatOverlayMode();
                    SyncFlatMonoHalfState(false);
                    if (!CallPlayerApi("SetOnDevice3DEnabled", true, false, onDeviceDepth.StereoStrength, onDeviceDepth.Convergence))
                    {
                        ForceAbortOnDevice3D();
                        return false;
                    }
                    onDeviceDepth.SyncAndroidNativeState(true, OnDevice3DOverlayActive,
                        OnDevice3DOverlayActive ? onDeviceDepth.ActiveBackendName : "Initializing",
                        OnDevice3DOverlayActive ? onDeviceDepth.ActiveModelProfile : "NativeOverlay", "");
                    SyncFlatOverlayGeometryParameters(false);
                    OnDevice3DStateChanged?.Invoke();
                    FormatChanged?.Invoke();
                    return true;
                }
                if (!onDeviceDepth.Activate(currentTrackedPlaySessionId, out _))
                {
                    ForceAbortOnDevice3D();
                    return false;
                }
                onDevice3DRequested = true;
                onDevice3DExiting = false;
                onDevice3DPausedRetried = false;
                onDevice3DMeshSettleFrames = 0;
                onDevice3DExitDeadline = double.PositiveInfinity;
                double now = Time.realtimeSinceStartupAsDouble;
                onDevice3DWarmupDeadline = now + 8.0;
                onDevice3DPausedRetryAt = now + 0.35;
                if (VideoTexture)
                {
                    desktopFrameSeq++;
                    onDeviceDepth.OnVideoFrameReceived(VideoTexture, desktopFrameSeq, PositionMs, desktopGeneration,
                        true, currentTrackedPlaySessionId, StereoLayout, sourceIsGamma: false);
                }
                OnDevice3DStateChanged?.Invoke();
                FormatChanged?.Invoke();
                return true;
            }

            if (IsAndroidPlayer)
            {
                bool wasVisuallyActive = OnDevice3DOverlayActive || onDevice3DOverlayPresenting || onDevice3DExiting;
                bool changed = onDevice3DRequested || OnDevice3DOverlayActive || onDevice3DOverlayPresenting || OnDevice3DMeshActive || onDevice3DExiting || stereoUpgradeHandoffActive;
                onDevice3DRequested = false;
                OnDevice3DOverlayActive = false;
                onDevice3DOverlayPresenting = false;
                stereoUpgradeHandoffActive = false;
                OnDevice3DMeshActive = false;
                onDevice3DWarmupDeadline = double.PositiveInfinity;
                // Keep onDevice3DExiting active during smooth ~182ms native fade-out so 3D-linked feathering
                // stays engaged until the native pipeline emits "off" (or safety deadline expires).
                onDevice3DExiting = !immediateExit && wasVisuallyActive;
                onDevice3DExitDeadline = onDevice3DExiting
                    ? Time.realtimeSinceStartupAsDouble + 0.6
                    : double.PositiveInfinity;
                CallPlayerApi("SetOnDevice3DEnabled", false, immediateExit,
                    onDeviceDepth ? onDeviceDepth.StereoStrength : OnDeviceDepthController.DefaultStereoStrength,
                    onDeviceDepth ? onDeviceDepth.Convergence : OnDeviceDepthController.DefaultConvergence);
                UpdateQuestGpuBoostForOnDevice3D(false);
                onDeviceDepth?.SyncAndroidNativeState(false, false, "None", "None", "");
                SyncFlatOverlayGeometryParameters(false);
                if (changed)
                {
                    OnDevice3DStateChanged?.Invoke();
                    FormatChanged?.Invoke();
                }
                return true;
            }

            if (!onDevice3DRequested && !OnDevice3DMeshActive && !onDevice3DExiting)
            {
                onDeviceDepth.Deactivate();
                return true;
            }

            if (!immediateExit && onDevice3DExiting)
                return true;

            CompleteOnDevice3DExit();
            return true;
        }

        void TickOnDevice3DAndroid()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            if (onDevice3DExiting && now >= onDevice3DExitDeadline)
            {
                onDevice3DExiting = false;
                onDevice3DExitDeadline = double.PositiveInfinity;
                SyncFlatOverlayGeometryParameters(false);
            }
            if (onDevice3DRequested && !OnDevice3DOverlayActive &&
                now >= onDevice3DWarmupDeadline)
            {
                Debug.LogWarning("[OnDeviceDepth] Android native Overlay 3D warmup timed out, rolling back to 2D");
                ForceAbortOnDevice3D();
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnNativeDepthStateChanged(string payload)
        {
            if (!IsAndroidPlayer) return;
            string value = "";
            if (!TryReadUpdate(payload, out value))
            {
                // Allow session-less "off" cleanup when active slot was already cleared.
                int lastSep = string.IsNullOrEmpty(payload) ? -1 : payload.LastIndexOf('\u001f');
                value = lastSep >= 0 ? payload.Substring(lastSep + 1) : (payload ?? "");
                if (!value.StartsWith("off|", StringComparison.Ordinal)) return;
            }
            string[] parts = (value ?? "").Split('|');
            string state = parts.Length > 0 ? parts[0] : "";
            string backend = parts.Length > 1 ? parts[1] : "";
            string profile = parts.Length > 2 ? parts[2] : "";
            string detail = parts.Length > 3 ? parts[3] : "";

            bool overlayActive = OnDevice3DOverlayActive;
            bool overlayPresenting = onDevice3DOverlayPresenting;
            bool exiting = onDevice3DExiting;
            bool canPresentFlatMono = HasFrame && Projection == VideoProjection.Flat && StereoLayout == 0;
            bool changed = ApplyNativeDepthOverlayState(
                state, onDevice3DRequested, canPresentFlatMono,
                ref overlayActive, ref overlayPresenting, ref exiting,
                out bool shouldAbortError, out bool shouldSyncOverlayGeometry);
            OnDevice3DOverlayActive = overlayActive;
            onDevice3DOverlayPresenting = overlayPresenting;
            onDevice3DExiting = exiting;

            if (string.Equals(state, "ready", StringComparison.Ordinal))
            {
                if (!shouldSyncOverlayGeometry) return;
                onDevice3DExitDeadline = double.PositiveInfinity;
                onDevice3DWarmupDeadline = double.PositiveInfinity;
                onDeviceDepth?.SyncAndroidNativeState(true, true, backend, profile, "");
                SyncFlatOverlayGeometryParameters(false);
                if (changed)
                {
                    OnDevice3DStateChanged?.Invoke();
                    FormatChanged?.Invoke();
                }
            }
            else if (shouldAbortError)
            {
                Debug.LogError($"[OnDeviceDepth] Android native Overlay 3D error: {detail}");
                ForceAbortOnDevice3D();
                onDeviceDepth?.SyncAndroidNativeState(false, false, backend, profile, detail);
            }
            else if (string.Equals(state, "off", StringComparison.Ordinal))
            {
                if (!shouldSyncOverlayGeometry) return;
                onDevice3DExitDeadline = double.PositiveInfinity;
                onDeviceDepth?.SyncAndroidNativeState(false, false, "None", "None", "");
                SyncFlatOverlayGeometryParameters(false);
                if (changed)
                {
                    OnDevice3DStateChanged?.Invoke();
                    FormatChanged?.Invoke();
                }
            }
        }

        void TickOnDevice3DDesktop()
        {
            if (onDevice3DRequested && !OnDevice3DMeshActive)
            {
                if (onDeviceDepth == null || !onDeviceDepth.IsActive)
                {
                    ForceAbortOnDevice3D();
                    return;
                }
                if (Time.realtimeSinceStartupAsDouble >= onDevice3DWarmupDeadline)
                {
                    Debug.LogWarning("[OnDeviceDepth] Warmup timed out on Desktop, rolling back to 2D");
                    ForceAbortOnDevice3D();
                    return;
                }
                if (onDeviceDepth.IsReadyForDisplay(currentTrackedPlaySessionId) && VideoTexture)
                {
                    OnDevice3DMeshActive = true;
                    onDevice3DWarmupDeadline = double.PositiveInfinity;
                    onDeviceDepth.ApplyMaterialState(Relighted.GetSpaitalVideoMaterial(), true);
                    OnDevice3DStateChanged?.Invoke();
                    FormatChanged?.Invoke();
                }
            }
            else if (OnDevice3DMeshActive)
            {
                if (onDeviceDepth == null || !onDeviceDepth.IsActive)
                {
                    CompleteOnDevice3DExit();
                    return;
                }
            }
        }

        void CompleteOnDevice3DExit()
        {
            bool changed = onDevice3DRequested || OnDevice3DOverlayActive || onDevice3DOverlayPresenting || OnDevice3DMeshActive || onDevice3DExiting || stereoUpgradeHandoffActive;
            onDevice3DRequested = false;
            onDevice3DExiting = false;
            onDevice3DOverlayPresenting = false;
            stereoUpgradeHandoffActive = false;
            onDevice3DPausedRetried = false;
            onDevice3DMeshSettleFrames = 0;
            onDevice3DExitDeadline = double.PositiveInfinity;
            onDevice3DWarmupDeadline = double.PositiveInfinity;
            onDevice3DPausedRetryAt = double.PositiveInfinity;
            OnDevice3DOverlayActive = false;
            OnDevice3DMeshActive = false;
            unityRgbFrameReady = false;
            if (IsAndroidPlayer)
            {
                CallPlayerApi("SetOnDevice3DEnabled", false, true,
                    onDeviceDepth ? onDeviceDepth.StereoStrength : OnDeviceDepthController.DefaultStereoStrength,
                    onDeviceDepth ? onDeviceDepth.Convergence : OnDeviceDepthController.DefaultConvergence);
                UpdateQuestGpuBoostForOnDevice3D(false);
                CallPlayerApi("SetUnityRgbOutput", false, false, 1280, 720);
                onDeviceDepth?.SyncAndroidNativeState(false, false, "None", "None", "");
                if (flatBound && !panoRequested)
                {
                    if (!isFlatOverlayModeActive) EnableFlatOverlayMode();
                    if (HasFrame && !flatFrameReady) flatFrameReady = true;
                }
            }
            else
            {
                onDeviceDepth?.Deactivate();
                if (VideoTexture) BindVideoTextureToMaterials(VideoTexture);
            }
            if (changed)
            {
                SyncFlatOverlayGeometryParameters(false);
                OnDevice3DStateChanged?.Invoke();
                FormatChanged?.Invoke();
            }
        }

        internal void ClearStereoUpgradeFeatherHandoff()
        {
            if (!stereoUpgradeHandoffActive) return;
            stereoUpgradeHandoffActive = false;
            SyncFlatOverlayGeometryParameters(false);
        }

        internal void ForceAbortOnDevice3D(bool preserveStereoUpgradeFeather = false)
        {
            bool hadVisual3D = OnDevice3DOverlayActive || OnDevice3DMeshActive || onDevice3DExiting || onDevice3DRequested;
            bool handoff = ShouldPreserveStereoUpgradeFeather(
                preserveStereoUpgradeFeather, hadVisual3D, SecondaryReady, cancelRequested, secondaryLayout);
            bool changed = onDevice3DRequested || OnDevice3DOverlayActive || onDevice3DOverlayPresenting || OnDevice3DMeshActive || onDevice3DExiting || (stereoUpgradeHandoffActive != handoff);
            onDevice3DRequested = false;
            onDevice3DExiting = false;
            onDevice3DOverlayPresenting = false;
            stereoUpgradeHandoffActive = handoff;
            onDevice3DPausedRetried = false;
            onDevice3DMeshSettleFrames = 0;
            onDevice3DExitDeadline = double.PositiveInfinity;
            onDevice3DWarmupDeadline = double.PositiveInfinity;
            onDevice3DPausedRetryAt = double.PositiveInfinity;
            OnDevice3DOverlayActive = false;
            OnDevice3DMeshActive = false;
            unityRgbFrameReady = false;
            if (IsAndroidPlayer)
            {
                CallPlayerApi("SetOnDevice3DEnabled", false, true,
                    onDeviceDepth ? onDeviceDepth.StereoStrength : OnDeviceDepthController.DefaultStereoStrength,
                    onDeviceDepth ? onDeviceDepth.Convergence : OnDeviceDepthController.DefaultConvergence);
                UpdateQuestGpuBoostForOnDevice3D(false);
                CallPlayerApi("SetUnityRgbOutput", false, false, 1280, 720);
                onDeviceDepth?.SyncAndroidNativeState(false, false, "None", "None", "");
            }
            else
            {
                onDeviceDepth?.Deactivate();
                if (VideoTexture) BindVideoTextureToMaterials(VideoTexture);
            }
            if (changed)
            {
                SyncFlatOverlayGeometryParameters(false);
                OnDevice3DStateChanged?.Invoke();
                FormatChanged?.Invoke();
            }
        }

        void TickNativeSurface()
        {
            int status = TryTakeSurfaceFrame(out var frame);
            if (status == 0) return;
            int retire = 0;
            try
            {
                if (status < 0) return;
                retire = frame.id;
                if (_playerAPI == null || !TryReadUpdate(_playerAPI.CallStatic<string>("ConsumeTextureTag", frame.id), out string meta)) return;
                ParseNativeFrameMeta(meta);
                if (!nativeTexture || nativeTexture.width != frame.width || nativeTexture.height != frame.height)
                {
                    // The image is RGBA8 UNORM. ABPlayer lighting shaders receive the original encoded channels.
                    var texture = Texture2D.CreateExternalTexture(frame.width, frame.height, TextureFormat.RGBA32, false, true, frame.texture);
                    if (!texture) return;
                    texture.wrapMode = TextureWrapMode.Clamp;
                    texture.filterMode = FilterMode.Bilinear;
                    if (nativeTexture) Destroy(nativeTexture);
                    nativeTexture = texture;
#if DEVELOPMENT_BUILD || UNITY_EDITOR
                    NativeCreates++;
#endif
                }
                else
                {
                    nativeTexture.UpdateExternalTexture(frame.texture);
#if DEVELOPMENT_BUILD || UNITY_EDITOR
                    NativeChanges++;
#endif
                }
                retire = boundResource;
                boundResource = frame.id;
                NativeBuffersThisSelection++;
                if (nativeSessionConfirmed || lastNativeFrameFullRgb || HasFrame)
                    PresentFrame(nativeTexture, allowPaused: HasFrame || onDevice3DRequested || OnDevice3DMeshActive);
                // Graphics-queue-first copy to Unity-owned ring slot happens synchronously while frame.id
                // is bound and BEFORE the previous AHB is retired.
                if (onDeviceDepth && onDeviceDepth.IsActive)
                {
                    onDeviceDepth.OnVideoFrameReceived(nativeTexture, lastNativeFrameSeq, lastNativeFramePtsMs,
                        lastNativeFrameGen, lastNativeFrameFullRgb, currentTrackedPlaySessionId, StereoLayout, sourceIsGamma: true);
                }
            }
            // Enqueue after the wrapper change, in order with Unity's render work.
            finally { QueueSurfaceEvent(retire); }
        }

        void ParseNativeFrameMeta(string meta)
        {
            lastNativeFrameFullRgb = false;
            if (string.IsNullOrEmpty(meta)) return;
            var parts = meta.Split(',');
            if (parts.Length >= 4)
            {
                long.TryParse(parts[0], out lastNativeFrameSeq);
                long.TryParse(parts[1], out lastNativeFramePtsMs);
                int.TryParse(parts[2], out lastNativeFrameGen);
                lastNativeFrameFullRgb = parts[3] == "1";
            }
        }
        void DropNativeSurface()
        {
            if (nativeTexture) Destroy(nativeTexture);
            nativeTexture = null;
            if (boundResource != 0 && surfaceCommands != null) QueueSurfaceEvent(boundResource);
            boundResource = 0;
        }

        [UnityEngine.Scripting.Preserve]
        public void UpdateVideoTime(string payload)
        {
            if (!TryReadUpdate(payload, out string value)) return;
            string[] parts = value.Split('/', ',');
            if (parts.Length == 2 && long.TryParse(parts[0], out long curMs) && long.TryParse(parts[1], out long durMs) && durMs > 0)
            {
                NativeReportedDurationMs = durMs;
                curMs = Math.Max(0, curMs);
                if (AcceptDecoderPosition(curMs)) ShowTime(curMs, durMs);
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void UpdateVideoProgressSliderValue(string payload)
        {
            if (!TryReadUpdate(payload, out string value)) return;
            if (pendingSeekTargetMs >= 0 && Time.realtimeSinceStartupAsDouble - lastSeekAt < .6) return;
            if (float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float progress) && !float.IsNaN(progress) && !float.IsInfinity(progress))
            {
                if (!CanSeek || HasPartialSeekCap) progress = currentTrackedDurationMs > 0 ? (float)PositionMs / currentTrackedDurationMs : 0;
                if (_videoProgressController != null) _videoProgressController.UpdateProgressFromNative(progress);
                if (_panoModeController != null) _panoModeController.UpdateProgressFromNative(progress);
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void IsPlayStatusChangedByNative(string isPlayingStr)
        {
            if (!TryReadUpdate(isPlayingStr, out isPlayingStr)) return;
            bool playing = string.Equals(isPlayingStr, "true", StringComparison.OrdinalIgnoreCase) || isPlayingStr == "1";
            _isPlyaingByAndroid = playing;
            if (wantsPlay && nativeSessionConfirmed) SetPlaybackState(playing && HasFrame, !HasFrame);
        }

        [UnityEngine.Scripting.Preserve]
        public void IsLoadingStatusChangedByNative(string isLoadingStr)
        {
            if (!TryReadUpdate(isLoadingStr, out isLoadingStr)) return;
            bool loading = string.Equals(isLoadingStr, "true", StringComparison.OrdinalIgnoreCase) || isLoadingStr == "1";
            if (wantsPlay && nativeSessionConfirmed) SetPlaybackState(HasFrame && _isPlyaingByAndroid && !loading, loading || !HasFrame);
        }

        [UnityEngine.Scripting.Preserve]
        public void AspectRatioChangedByNative(string aspectStr)
        {
            if (!TryReadUpdate(aspectStr, out aspectStr)) return;
            if (float.TryParse(aspectStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float aspect) && aspect > 0.01f)
            {
                if (float.IsNaN(aspect) || float.IsInfinity(aspect)) return;
                lastNativeAspect = aspect;
                AspectRatio.Value = vr180Preview ? 14f / 9f : aspect;
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnVideoHighestBitrateChanged(string bitrateStr)
        {
            if (!TryReadUpdate(bitrateStr, out bitrateStr)) return;
            if (int.TryParse(bitrateStr, out int br)) HighestBitrate.Value = br;
        }

        [UnityEngine.Scripting.Preserve]
        public void OnVideoDimensionsChanged(string dimsStr)
        {
            if (!TryReadUpdate(dimsStr, out dimsStr) || string.IsNullOrEmpty(dimsStr)) return;
            var parts = dimsStr.Split('x', 'X');
            if (parts.Length != 2 || !int.TryParse(parts[0], out int w) || !int.TryParse(parts[1], out int h)) return;
            if (w <= 0 || h <= 0) return;
            bool wasUnsupported = IsOnDevice3DResolutionUnsupported;
            ActiveVideoWidth = w;
            ActiveVideoHeight = h;
            bool nowUnsupported = IsOnDevice3DResolutionUnsupported;
            if (nowUnsupported && (onDevice3DRequested || OnDevice3DOverlayActive))
            {
                string detail = $"video too large for frame sync: {w}x{h}";
                Debug.LogWarning($"[OnDeviceDepth] Disabling on-device 3D for unsupported video size: {w}x{h}");
                ForceAbortOnDevice3D();
                onDeviceDepth?.SyncAndroidNativeState(false, false, "None", "None", detail);
            }
            if (wasUnsupported != nowUnsupported)
            {
                OnDevice3DStateChanged?.Invoke();
                FormatChanged?.Invoke();
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnVideoHighestResolutionChanged(string resStr)
        {
            if (!TryReadUpdate(resStr, out resStr)) return;
            if (!int.TryParse(resStr, out int eyeEdge))
            {
                var parts = (resStr ?? "").Split('x', 'X');
                if (parts.Length != 2 || !int.TryParse(parts[0], out int w) || !int.TryParse(parts[1], out int h)) return;
                eyeEdge = Mathf.Min(w / 2, h);
            }
            // Media3 reports the shorter per-eye edge. Both legacy fields expose the selected resolution tier.
            int n = Mathf.CeilToInt(eyeEdge * 1.1f);
            int tier = n >= 3800 ? 4320 : n >= 1900 ? 2160 : n >= 1300 ? 1440 : n >= 1080 ? 1080 :
                       n >= 720 ? 720 : n >= 480 ? 480 : n > 0 ? 360 : 0;
            HighestResolutionWidth.Value = HighestResolutionP.Value = tier;
        }

        [UnityEngine.Scripting.Preserve]
        public void OnPlayedFiveSeconds(string payload) { if (IsCurrentEvent(payload)) OnPlayedFiveSecondsEvent?.Invoke(); }
        [UnityEngine.Scripting.Preserve]
        public void OnPlayedOneMinute(string payload) { if (IsCurrentEvent(payload)) OnPlayedOneMinuteEvent?.Invoke(); }
        [UnityEngine.Scripting.Preserve]
        public void OnPlaybackEnded(string payload)
        {
            if (PlaybackError != null || !IsCurrentEvent(payload)) return;
            wantsPlay = false;
            SetPlaybackState(false, false);
            OnPlaybackEndedEvent?.Invoke();
        }
        [UnityEngine.Scripting.Preserve]
        public void OnPanoModeEnabled(string payload)
        {
            if (!panoRequested || !panoOverlay || !TryReadUpdate(payload, out string value) || !int.TryParse(value, out int version) || version != panoVersion) return;
            panoDeadline = double.PositiveInfinity;
            panoDeadlineArmed = false;
            panoFrameReady = true;
            nativeSessionConfirmed = true;
            HasFrame = true;
            SetPlaybackState(wantsPlay && _isPlyaingByAndroid, false);
            panoOverlay.transform.SetPositionAndRotation(panoAnchorPosition, panoOrientation);
            ApplyPanoEyeRects();
            var layer = panoOverlay;
            float from = layer.colorScale.w;
            panoFade.Play(this, panoOverlayFadeInDuration, t =>
            {
                if (!layer) return;
                float a = Mathf.Lerp(from, 1f, t);
                layer.colorScale = toneGain * a;
                layer.colorOffset = toneOffset * a;
            });
        }
        [UnityEngine.Scripting.Preserve]
        public void OnPanoModeDisabled(string payload)
        {
            if (panoRequested || !TryReadUpdate(payload, out string value) || !int.TryParse(value, out int version) || version != panoVersion) return;
            FinishPanoExit();
        }

        void FinishPanoExit()
        {
            panoDeadline = double.PositiveInfinity;
            panoDeadlineArmed = false;
            panoSurfaceRouted = false;
            panoFrameReady = false;
            panoFade.Stop(this);
            if (panoOverlay) Destroy(panoOverlay.gameObject);
            panoOverlay = null;
            if (flatBound)
            {
                isFlatOverlayModeActive = true;
                ConfigureFlatSampling();
                CallPlayerApi("EnableFlatOverlayMode");
            }
        }
        [UnityEngine.Scripting.Preserve]
        public void OnFlatOverlayModeDisabled(string payload)
        {
            if (IsCurrentEvent(payload) && !isFlatOverlayModeActive) { flatFrameReady = false; SetFlatOverlayVisible(false); }
        }
        [UnityEngine.Scripting.Preserve]
        public void OnResumeSeekFrameRendered(string payload)
        {
            if (!resumeTransitionActive || resumeGoal < 0 || string.IsNullOrEmpty(payload) || !IsCurrentEvent(payload)) return;
            if (TryReadUpdate(payload, out string value) &&
                float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float fraction) &&
                float.IsFinite(fraction) && fraction >= 0f && fraction <= 1f && currentTrackedDurationMs > 0 &&
                Math.Abs((fraction - resumeGoal) * currentTrackedDurationMs) <= 750)
            {
                ShowTime((long)(Mathf.Clamp01(fraction) * currentTrackedDurationMs), currentTrackedDurationMs);
                FinishResume("rendered");
            }
        }
        [UnityEngine.Scripting.Preserve]
        public void OnResumeSeekFailed(string payload)
        {
            if (resumeTransitionActive && resumeGoal >= 0 && !string.IsNullOrEmpty(payload) && IsCurrentEvent(payload))
                FailResume("failed");
        }
        void FailResume(string reason)
        {
            LastResumeOutcome = reason;
            Fail("未能恢复上次播放位置，点播放重试");
        }
        [UnityEngine.Scripting.Preserve]
        public void OnFlatOverlayModeEnabled(string payload)
        {
            if (!IsCurrentEvent(payload) || !isFlatOverlayModeActive || panoRequested) return;
            ConfigureFlatSampling();
        }

        void ConfigureFlatSampling()
        {
            SetFlatHorizontalDisparityAdjustment(.015f);
            SyncFlatOverlayGeometryParameters(true);
            SyncFlatOverlayImmersiveParameters(true);
        }
    }
}
