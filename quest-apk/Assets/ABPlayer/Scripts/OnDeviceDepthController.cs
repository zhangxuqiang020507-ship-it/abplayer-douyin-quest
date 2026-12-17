using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace ABPlayer
{
    public enum PlaybackDisplayMode
    {
        Flat2D = 0,
        NativeStereo = 1,
        OnDevice3D = 2,
        PcRtx3D = 3
    }

    /// <summary>
    /// On-device monocular depth inference using LiteRT and dual-aspect ZipDepth WI8.
    ///
    /// Key invariants:
    ///   1. Strict Vulkan FOREIGN_EXT safety: copies the active AHB video texture on Unity's
    ///      graphics queue into a Unity-owned ring slot BEFORE the AHB frame can be retired.
    ///   2. Model compilation and inference execute on a dedicated native worker thread.
    ///   3. Zero moving-silhouette tearing: a 4-slot pinned RGB ring buffer pairs the displayed
    ///      screen RGB texture and depth texture strictly to the EXACT same frameSeq.
    ///   4. Choose landscape (320x192) or portrait (192x320) by source orientation.
    /// </summary>
    public sealed class OnDeviceDepthController : MonoBehaviour
    {
        public const string LandscapeModelFile = "zipdepth_192x320_wi8.tflite";
        public const string PortraitModelFile = "zipdepth_320x192_wi8.tflite";
        public const int LandscapeWidth = 320;
        public const int LandscapeHeight = 192;
        public const int PortraitWidth = 192;
        public const int PortraitHeight = 320;
        public const int MaxRingRgbWidth = 1280;
        public const int MaxRingRgbHeight = 720;

        public const float DefaultStereoStrength = 0.018f;
        public const float MinStereoStrength = 0.006f;
        public const float MaxStereoStrength = 0.030f;
        public const float DefaultConvergence = 0.50f;
        public const float DefaultInferenceHz = 30f;
        public const string StrengthPrefsKey = "ABPlayer.OnDevice3D.Strength.v2";

        // 4 slots give clean separation across displayed / inFlight / readback / latestWrite
        // (and headroom for future overlapped readback without overwriting pinned displayed RGB).
        const int RingSlotCount = 4;
        const float DefaultFgDilation = 0.45f;
        const float LandscapeSigmaX = 3.0f;
        const float LandscapeSigmaY = 4.5f;
        const float PortraitSigmaX = 2.2f;
        const float PortraitSigmaY = 6.5f;
        const int PostPassDilate = 0;
        const int PostPassBlurX = 1;
        const int PostPassBlurYAndTaper = 2;
        const int PostPassTemporalEma = 3;

        // Native plugin P/Invoke bindings (libabplayer_depth.so on Android ARM64, abplayer_depth.dll on Win64)
        static class Native
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            const string LibName = "abplayer_depth";
#else
            const string LibName = "abplayer_depth";
#endif
            public const int StateInitializing = 0;
            public const int StateReady = 1;
            public const int StateError = 2;
            public const int StateShutdown = 3;

            [StructLayout(LayoutKind.Sequential)]
            public struct ResultMeta
            {
                public long frame_seq;
                public long media_pts_ms;
                public int generation;
                public int width;
                public int height;
                public int scene_cut;
                public float inference_ms;
                public float raw_min;
                public float raw_max;
                public float confidence;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct EngineInfo
            {
                public int state;
                public int input_width;
                public int input_height;
                public int output_width;
                public int output_height;
                public int using_gpu;
                public int fully_gpu_accelerated;
                public float init_ms;
                public int completed_frames;
            }

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr abp_depth_create_async(
                [MarshalAs(UnmanagedType.LPUTF8Str)] string modelPath,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string runtimeLibDir,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string cacheDir,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string cacheKey,
                int useGpu,
                int gpuPriorityLow,
                int kernelBatchSize);

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr abp_depth_create_from_fd_async(
                int fd,
                long offset,
                long length,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string runtimeLibDir,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string cacheDir,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string cacheKey,
                int useGpu,
                int gpuPriorityLow,
                int kernelBatchSize);

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
            public static extern void abp_depth_destroy(IntPtr engine);

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern int abp_depth_get_info(
                IntPtr engine,
                out EngineInfo outInfo,
                StringBuilder backendBuf,
                int backendCap,
                StringBuilder errBuf,
                int errCap);

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
            public static extern int abp_depth_submit_rgba(
                IntPtr engine,
                [In] byte[] rgba,
                int width,
                int height,
                long frameSeq,
                long mediaPtsMs,
                int generation,
                int flipY);

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
            public static extern void abp_depth_reset_temporal(IntPtr engine, int newGeneration);

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
            public static extern int abp_depth_try_acquire_r16(
                IntPtr engine,
                [Out] ushort[] outR16,
                int outCapElements,
                out ResultMeta outMeta);

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern int abp_depth_run_selftest(
                [MarshalAs(UnmanagedType.LPUTF8Str)] string modelPath,
                int fd,
                long offset,
                long length,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string runtimeLibDir,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string cacheDir,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string cacheKey,
                int useGpu,
                StringBuilder summaryBuf,
                int summaryCap);
        }

        sealed class FrameSlot
        {
            public RenderTexture rgbFull;
            public RenderTexture rgbSmall;
            public long frameSeq = -1L;
            public long mediaPtsMs = -1L;
            public int generation = -1;
            public string sessionId = "";
            public bool hasData;
        }

        // Shader property IDs
        static readonly int PropSourceIsGamma = Shader.PropertyToID("_SourceIsGamma");
        static readonly int PropStereoLayout = Shader.PropertyToID("_StereoLayout");
        static readonly int PropRgbTex = Shader.PropertyToID("_RgbTex");
        static readonly int PropPrevDepthTex = Shader.PropertyToID("_PrevDepthTex");
        static readonly int PropPrevRgbTex = Shader.PropertyToID("_PrevRgbTex");
        static readonly int PropConvergence = Shader.PropertyToID("_Convergence");
        static readonly int PropFgDilation = Shader.PropertyToID("_FgDilation");
        static readonly int PropInvTwoSigma2 = Shader.PropertyToID("_InvTwoSigma2");
        static readonly int PropBorderTaperX = Shader.PropertyToID("_BorderTaperX");
        static readonly int PropBorderTaperY = Shader.PropertyToID("_BorderTaperY");
        static readonly int PropResetTemporal = Shader.PropertyToID("_ResetTemporal");

        static readonly int PropOnDevice3D = Shader.PropertyToID("_OnDevice3D");
        static readonly int PropDepthTex = Shader.PropertyToID("_DepthTex");
        static readonly int PropDepthStrength = Shader.PropertyToID("_DepthStrength");
        static readonly int PropDepthConvergence = Shader.PropertyToID("_DepthConvergence");
        static readonly int PropDepthMix = Shader.PropertyToID("_DepthMix");
        static readonly int PropScreenAspect = Shader.PropertyToID("_ScreenAspect");
        static readonly int PropCornerRNorm = Shader.PropertyToID("_CornerRNorm");
        static readonly int PropFeatherWidth = Shader.PropertyToID("_FeatherWidth");
        static readonly int PropImmersive = Shader.PropertyToID("_Immersive");
        static readonly int PropSliderValue = Shader.PropertyToID("_SliderValue");
        static readonly int PropRelightBlend = Shader.PropertyToID("_RelightBlend");
        static readonly int PropOutwardFeatherMode = Shader.PropertyToID("_OutwardFeatherMode");
        static readonly int PropSrcBlend = Shader.PropertyToID("_SrcBlend");
        static readonly int PropDstBlend = Shader.PropertyToID("_DstBlend");
        static readonly int PropSrcBlendAlpha = Shader.PropertyToID("_SrcBlendAlpha");
        static readonly int PropDstBlendAlpha = Shader.PropertyToID("_DstBlendAlpha");
        static readonly int PropPremultiplyAlpha = Shader.PropertyToID("_PremultiplyAlpha");

        public bool IsActive { get; private set; }
        public bool HasValidDepth { get; private set; }
        public bool UsingAndroidNativeOverlay { get; private set; }
        public string ActiveBackendName { get; private set; } = "None";
        public string ActiveModelProfile { get; private set; } = "None";
        public string LastError { get; private set; } = "";
        public int CompletedInferences { get; private set; }
        public float LastInferenceMs { get; private set; }
        public float ObservedDepthHz { get; private set; }
        public float DepthAgeSeconds => HasValidDepth ? Mathf.Max(0f, Time.unscaledTime - lastDepthCompletedAt) : float.PositiveInfinity;
        public RenderTexture ActiveDepthTexture => HasValidDepth ? currentOutputDepthRt : null;
        public RenderTexture ActiveSyncedRgbTexture =>
            (HasValidDepth && displayedSlot >= 0 && displayedSlot < RingSlotCount) ? slots[displayedSlot].rgbFull : null;

        public float TargetInferenceHz { get; set; } = DefaultInferenceHz;
        public float StereoStrength { get; private set; } = DefaultStereoStrength;
        public float Convergence { get; set; } = DefaultConvergence;
        public float DepthMix => currentDepthMix;

        public event Action StateChanged;

        IntPtr engineHandle = IntPtr.Zero;
        int engineState = Native.StateShutdown;
        bool activeIsPortrait;
        bool photoInput;
        int modelWidth = LandscapeWidth;
        int modelHeight = LandscapeHeight;

        readonly FrameSlot[] slots = new FrameSlot[RingSlotCount];
        int displayedSlot = -1;
        int inFlightSlot = -1;
        int readbackSlot = -1;
        int latestWriteSlot = -1;
        int readbackToken;

        Material preprocessMat;
        Material postMat;
        Texture2D rawDepthTex;
        bool rawDepthUsesR16 = true;
        ushort[] rawDepthBuffer;
        byte[] rawDepthRgba32Buffer;
        byte[] readbackStagingBytes;
        RenderTexture prevSmallRgbRt;
        RenderTexture dilatedDepthRt;
        RenderTexture blurTmpDepthRt;
        RenderTexture refinedDepthRt;
        RenderTexture emaDepthA;
        RenderTexture emaDepthB;
        RenderTexture currentOutputDepthRt;
        bool emaPingPong;

        string currentSessionId = "";
        int currentGeneration;
        int nativeGeneration = 1;
        long currentFrameSeq;
        long currentMediaPtsMs = -1L;
        bool currentFrameFullRgb;
        Texture latestVideoTexture;

        long lastSubmittedFrameSeq = -1L;
        long lastSubmittedPtsMs = -1L;
        string completedSessionId = "";
        int completedGeneration = -1;
        float lastDepthCompletedAt = -10f;
        float nextSubmitAt;
        bool needsTemporalReset = true;
        float currentDepthMix;
        float targetDepthMix;

        readonly StringBuilder nativeBackendSb = new StringBuilder(64);
        readonly StringBuilder nativeErrSb = new StringBuilder(256);

        void Awake()
        {
            for (int i = 0; i < RingSlotCount; i++) slots[i] = new FrameSlot();
            LoadSavedStrength();
        }

        void LoadSavedStrength()
        {
            if (PlayerPrefs.HasKey(StrengthPrefsKey))
            {
                float saved = PlayerPrefs.GetFloat(StrengthPrefsKey, DefaultStereoStrength);
                if (float.IsFinite(saved))
                    StereoStrength = Mathf.Clamp(saved, MinStereoStrength, MaxStereoStrength);
            }
        }

        bool IsMeshActive => MyVulkanSurfacePlugin.Instance != null && MyVulkanSurfacePlugin.Instance.OnDevice3DMeshActive;

        bool IsRingSlotTexture(Texture tex)
        {
            if (!tex) return false;
            for (int i = 0; i < RingSlotCount; i++)
            {
                if (slots[i] != null && (ReferenceEquals(slots[i].rgbFull, tex) || ReferenceEquals(slots[i].rgbSmall, tex)))
                    return true;
            }
            return false;
        }

        void DetachMeshFromRingTextures()
        {
            if (photoInput) return;
            Material screenMat = Relighted.GetSpaitalVideoMaterial();
            if (!screenMat) return;
            ResetScreenMaterialTo2D(screenMat);
            Texture fallback = latestVideoTexture != null
                ? latestVideoTexture
                : (MyVulkanSurfacePlugin.Instance != null ? MyVulkanSurfacePlugin.Instance.VideoTexture : null);
            if (fallback != null)
            {
                screenMat.mainTexture = fallback;
            }
            else if (IsRingSlotTexture(screenMat.mainTexture))
            {
                screenMat.mainTexture = null;
            }
        }

        public void SyncAndroidNativeState(bool active, bool ready, string backend, string profile, string error)
        {
            UsingAndroidNativeOverlay = active;
            IsActive = active;
            HasValidDepth = active && ready;
            ActiveBackendName = string.IsNullOrEmpty(backend) ? (active ? "Initializing" : "None") : backend;
            ActiveModelProfile = string.IsNullOrEmpty(profile) ? (active ? "NativeOverlay" : "None") : profile;
            LastError = error ?? "";
            currentDepthMix = HasValidDepth ? 1f : 0f;
            targetDepthMix = currentDepthMix;
            StateChanged?.Invoke();
        }

        public void SetStereoStrength(float strength, bool persist = true)
        {
            if (!float.IsFinite(strength)) return;
            float clamped = Mathf.Clamp(strength, MinStereoStrength, MaxStereoStrength);
            if (Mathf.Abs(clamped - StereoStrength) < 0.0001f) return;
            StereoStrength = clamped;
            if (persist && MyVulkanSurfacePlugin.CanPersistPictureSettings())
            {
                PlayerPrefs.SetFloat(StrengthPrefsKey, StereoStrength);
                PlayerPrefs.Save();
            }
            if (Application.platform == RuntimePlatform.Android && MyVulkanSurfacePlugin.Instance != null)
            {
                MyVulkanSurfacePlugin.Instance.SyncAndroidOnDevice3DParams(StereoStrength, Convergence);
            }
            else
            {
                ApplyMaterialState(Relighted.GetSpaitalVideoMaterial(), IsMeshActive);
            }
            StateChanged?.Invoke();
        }

        public void ResetStereoStrength(bool persist = true) => SetStereoStrength(DefaultStereoStrength, persist);

        public bool IsReadyForDisplay(string sessionId) =>
            IsActive && HasValidDepth && currentOutputDepthRt != null && ActiveSyncedRgbTexture != null &&
            !string.IsNullOrEmpty(sessionId) &&
            string.Equals(completedSessionId, sessionId, StringComparison.Ordinal) &&
            completedGeneration == currentGeneration &&
            currentFrameFullRgb;

        // The album owns a separate controller. Retain the compiled model across
        // photos of the same orientation, never the previous frame's depth.
        internal void ClearPhoto()
        {
            if (!photoInput) return;
            enabled = false;
            if (IsActive) InvalidateDepthForDiscontinuity();
            HasValidDepth = false;
            currentOutputDepthRt = null;
            displayedSlot = -1;
        }

        internal bool SubmitPhoto(Texture image)
        {
            photoInput = true;
            if (!Activate("photo", image.height > image.width, out _)) return false;
            enabled = true;
            CaptureFrameToRing(image, ++currentFrameSeq, 0, currentGeneration, currentSessionId, 0,
                QualitySettings.activeColorSpace == ColorSpace.Gamma);
            return true;
        }

        public bool Activate(string sessionId, out string error) =>
            Activate(sessionId, DetectInitialPortrait(), out error);

        bool Activate(string sessionId, bool wantPortrait, out string error)
        {
            error = "";
            LastError = "";

            if (IsActive && engineHandle != IntPtr.Zero)
            {
                if (wantPortrait != activeIsPortrait)
                {
                    if (!RecreateEngineForOrientation(wantPortrait, out error))
                    {
                        LastError = error;
                        Deactivate();
                        return false;
                    }
                }
                if (!string.Equals(currentSessionId, sessionId ?? "", StringComparison.Ordinal))
                {
                    currentSessionId = sessionId ?? "";
                    InvalidateDepthForDiscontinuity();
                }
                return true;
            }

            try
            {
                EnsureShadersAndMaterials();
                if (!StartNativeEngine(wantPortrait, out error))
                    throw new InvalidOperationException(error);

                EnsureDepthResources();

                IsActive = true;
                currentSessionId = sessionId ?? "";
                currentGeneration = 0;
                nativeGeneration = 1;
                currentFrameSeq = 0;
                currentMediaPtsMs = -1L;
                currentFrameFullRgb = false;
                completedSessionId = "";
                completedGeneration = -1;
                lastSubmittedFrameSeq = -1L;
                lastSubmittedPtsMs = -1L;
                HasValidDepth = false;
                needsTemporalReset = true;
                displayedSlot = -1;
                inFlightSlot = -1;
                readbackSlot = -1;
                latestWriteSlot = -1;
                readbackToken++;
                currentDepthMix = 0f;
                targetDepthMix = 1f;
                nextSubmitAt = 0f;
                CompletedInferences = 0;
                ObservedDepthHz = 0f;
                LastInferenceMs = 0f;

                Debug.Log($"[OnDeviceDepth] Activated LiteRT 2.4.1 async engine profile={ActiveModelProfile}, strength={StereoStrength:F3}, conv={Convergence:F2}");
                StateChanged?.Invoke();
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                LastError = e.Message;
                Debug.LogError($"[OnDeviceDepth] Activation failed, rolling back to 2D: {e}");
                Deactivate();
                return false;
            }
        }

        public void Deactivate()
        {
            bool wasActive = IsActive || engineHandle != IntPtr.Zero || HasValidDepth;
            // Detach visible Screen Mesh from ring-slot RTs BEFORE clearing latestVideoTexture or destroying RTs,
            // so fault rollbacks (StateError / post-process exception) never sample a destroyed texture during Android's 0.45s Overlay handoff.
            DetachMeshFromRingTextures();
            UsingAndroidNativeOverlay = false;
            IsActive = false;
            HasValidDepth = false;
            readbackToken++;
            displayedSlot = -1;
            inFlightSlot = -1;
            readbackSlot = -1;
            latestWriteSlot = -1;
            latestVideoTexture = null;
            currentOutputDepthRt = null;
            currentDepthMix = 0f;
            targetDepthMix = 0f;
            completedSessionId = "";
            completedGeneration = -1;
            currentFrameFullRgb = false;
            ActiveBackendName = "None";
            ActiveModelProfile = "None";
            engineState = Native.StateShutdown;

            if (engineHandle != IntPtr.Zero)
            {
                Native.abp_depth_destroy(engineHandle);
                engineHandle = IntPtr.Zero;
            }

            ReleaseDepthResources();

            if (wasActive) StateChanged?.Invoke();
        }

        public void NotifySeekOrDiscontinuity()
        {
            if (!IsActive) return;
            InvalidateDepthForDiscontinuity();
        }

        void InvalidateDepthForDiscontinuity()
        {
            needsTemporalReset = true;
            currentDepthMix = 0f;
            nextSubmitAt = 0f;
            lastSubmittedFrameSeq = -1L;
            lastSubmittedPtsMs = -1L;
            readbackToken++;
            readbackSlot = -1;
            inFlightSlot = -1;
            latestWriteSlot = -1;
            nativeGeneration++;
            if (engineHandle != IntPtr.Zero)
                Native.abp_depth_reset_temporal(engineHandle, nativeGeneration);
            if (!photoInput) ApplyMaterialState(Relighted.GetSpaitalVideoMaterial(), IsMeshActive);
        }

        /// <summary>
        /// Called on Unity's main thread immediately after MyVulkanSurfacePlugin binds a new video frame.
        /// Copies the active video texture into a pinned Unity-owned ring slot BEFORE the AHB can be
        /// retired, preserving Vulkan FOREIGN_EXT queue safety and guaranteeing exact RGB+Depth frame lock.
        /// </summary>
        public void OnVideoFrameReceived(
            Texture videoTexture,
            long frameSeq,
            long mediaPtsMs,
            int generation,
            bool isFullRgb,
            string sessionId,
            int stereoLayout,
            bool sourceIsGamma)
        {
            if (!IsActive || UsingAndroidNativeOverlay || engineHandle == IntPtr.Zero || !videoTexture) return;

            bool sessionChanged = !string.Equals(currentSessionId, sessionId ?? "", StringComparison.Ordinal);
            bool genChanged = generation != currentGeneration;
            bool largePtsJump = currentMediaPtsMs >= 0 && mediaPtsMs >= 0 && Math.Abs(mediaPtsMs - currentMediaPtsMs) > 650L;

            currentSessionId = sessionId ?? "";
            currentGeneration = generation;
            currentFrameSeq = frameSeq;
            currentMediaPtsMs = mediaPtsMs;
            currentFrameFullRgb = isFullRgb;
            latestVideoTexture = videoTexture;

            if (sessionChanged || genChanged || largePtsJump)
            {
                needsTemporalReset = true;
                nativeGeneration++;
                if (engineHandle != IntPtr.Zero)
                    Native.abp_depth_reset_temporal(engineHandle, nativeGeneration);
                readbackToken++;
                readbackSlot = -1;
                inFlightSlot = -1;
                latestWriteSlot = -1;
                lastSubmittedFrameSeq = -1L;
                lastSubmittedPtsMs = -1L;
                if (sessionChanged || genChanged)
                {
                    HasValidDepth = false;
                    displayedSlot = -1;
                    currentDepthMix = 0f;
                    DetachMeshFromRingTextures();
                }
                else
                {
                    currentDepthMix = Mathf.Min(currentDepthMix, 0.15f);
                }
                nextSubmitAt = 0f;
            }

            if (!isFullRgb) return;

            // Detect orientation switch (e.g., 16:9 landscape -> 9:16 portrait vertical video)
            bool incomingPortrait = videoTexture.height > videoTexture.width;
            if (incomingPortrait != activeIsPortrait && videoTexture.width >= 64 && videoTexture.height >= 64)
            {
                if (!RecreateEngineForOrientation(incomingPortrait, out string orientErr))
                {
                    Debug.LogError($"[OnDeviceDepth] Orientation switch failed: {orientErr}");
                    LastError = orientErr;
                    Deactivate();
                    return;
                }
            }

            CaptureFrameToRing(videoTexture, frameSeq, mediaPtsMs, generation, sessionId ?? "", stereoLayout, sourceIsGamma);
            TryDispatchReadback();
        }

        void CaptureFrameToRing(
            Texture videoTexture,
            long frameSeq,
            long mediaPtsMs,
            int generation,
            string sessionId,
            int stereoLayout,
            bool sourceIsGamma)
        {
            int writeIdx = PickFreeWriteSlot();
            if (writeIdx < 0) return;

            var slot = slots[writeIdx];
            var prevActive = RenderTexture.active;
            try
            {
                if (photoInput)
                {
                    // The original sRGB texture remains available for display at full resolution.
                    if (!slot.rgbSmall)
                        slot.rgbSmall = CreateRt(modelWidth, modelHeight, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                }
                else
                {
                    GetClampedRingDimensions(videoTexture.width, videoTexture.height, out int fullW, out int fullH);
                    EnsureSlotTextures(slot, fullW, fullH, modelWidth, modelHeight);
                    Graphics.Blit(videoTexture, slot.rgbFull);
                }

                // Preprocess into the chosen model's dimensions, sRGB [0,1] in Linear ARGB32.
                preprocessMat.SetFloat(PropSourceIsGamma, sourceIsGamma ? 1f : 0f);
                preprocessMat.SetFloat(PropStereoLayout, stereoLayout);
                Graphics.Blit(videoTexture, slot.rgbSmall, preprocessMat, 0);
            }
            finally
            {
                RenderTexture.active = prevActive;
            }

            slot.frameSeq = frameSeq;
            slot.mediaPtsMs = mediaPtsMs;
            slot.generation = generation;
            slot.sessionId = sessionId;
            slot.hasData = true;
            latestWriteSlot = writeIdx;
        }

        int PickFreeWriteSlot()
        {
            // Prefer overwriting an unpinned latestWriteSlot if nothing has promoted it yet.
            if (latestWriteSlot >= 0 && latestWriteSlot != displayedSlot &&
                latestWriteSlot != inFlightSlot && latestWriteSlot != readbackSlot)
                return latestWriteSlot;

            for (int i = 0; i < RingSlotCount; i++)
            {
                if (i != displayedSlot && i != inFlightSlot && i != readbackSlot)
                    return i;
            }
            return -1;
        }

        void TryDispatchReadback()
        {
            if (!IsActive || engineHandle == IntPtr.Zero || engineState != Native.StateReady) return;
            if (readbackSlot >= 0 || inFlightSlot >= 0) return;
            if (latestWriteSlot < 0 || !slots[latestWriteSlot].hasData) return;

            var slot = slots[latestWriteSlot];
            bool needFirst = !HasValidDepth || completedGeneration != currentGeneration ||
                             !string.Equals(completedSessionId, currentSessionId, StringComparison.Ordinal);
            bool isNewFrame = slot.frameSeq != lastSubmittedFrameSeq || slot.mediaPtsMs != lastSubmittedPtsMs;
            bool dueByRate = Time.unscaledTime >= nextSubmitAt && isNewFrame;
            if (!needFirst && !dueByRate) return;

            int chosenSlot = latestWriteSlot;
            latestWriteSlot = -1;
            readbackSlot = chosenSlot;
            int token = readbackToken;
            int submitNativeGen = nativeGeneration;

            AsyncGPUReadback.Request(slots[chosenSlot].rgbSmall, 0, TextureFormat.RGBA32, req =>
                OnSmallRgbReadback(req, chosenSlot, token, submitNativeGen));
        }

        void OnSmallRgbReadback(AsyncGPUReadbackRequest req, int slotIdx, int token, int submitNativeGen)
        {
            if (!IsActive || engineHandle == IntPtr.Zero || token != readbackToken || readbackSlot != slotIdx)
                return;

            readbackSlot = -1;
            if (req.hasError)
            {
                Debug.LogWarning("[OnDeviceDepth] AsyncGPUReadback failed for frame slot " + slotIdx);
                return;
            }

            var slot = slots[slotIdx];
            if (!slot.hasData || !string.Equals(slot.sessionId, currentSessionId, StringComparison.Ordinal) ||
                slot.generation != currentGeneration)
                return;

            NativeArray<byte> data = req.GetData<byte>();
            int expectedBytes = modelWidth * modelHeight * 4;
            if (!data.IsCreated || data.Length < expectedBytes) return;

            if (readbackStagingBytes == null || readbackStagingBytes.Length != expectedBytes)
                readbackStagingBytes = new byte[expectedBytes];
            NativeArray<byte>.Copy(data, 0, readbackStagingBytes, 0, expectedBytes);

            int accepted = Native.abp_depth_submit_rgba(
                engineHandle, readbackStagingBytes, modelWidth, modelHeight,
                slot.frameSeq, slot.mediaPtsMs, submitNativeGen, flipY: 1);
            if (accepted == 1)
            {
                inFlightSlot = slotIdx;
                lastSubmittedFrameSeq = slot.frameSeq;
                lastSubmittedPtsMs = slot.mediaPtsMs;
                nextSubmitAt = Time.unscaledTime + (1f / Mathf.Clamp(TargetInferenceHz, 4f, 30f));
            }
        }

        void Update()
        {
            if (!IsActive || UsingAndroidNativeOverlay || engineHandle == IntPtr.Zero) return;

            PollEngineState();
            if (!IsActive) return;

            PollCompletedDepth();
            if (photoInput)
            {
                if (IsActive && !HasValidDepth) TryDispatchReadback();
                return;
            }

            // Re-capture latest texture if paused or awaiting first frame when engine transitions to Ready
            if (engineState == Native.StateReady && readbackSlot < 0 && inFlightSlot < 0)
            {
                if (latestWriteSlot < 0 && latestVideoTexture != null && currentFrameFullRgb && !HasValidDepth)
                {
                    var p = MyVulkanSurfacePlugin.Instance;
                    bool isAndroid = Application.platform == RuntimePlatform.Android;
                    CaptureFrameToRing(latestVideoTexture, currentFrameSeq, currentMediaPtsMs,
                        currentGeneration, currentSessionId, p ? p.StereoLayout : 0, isAndroid);
                }
                TryDispatchReadback();
            }

            var player = MyVulkanSurfacePlugin.Instance;
            bool playing = player && player.IsPlaying.Value;
            bool stale = HasValidDepth && playing && DepthAgeSeconds > 0.85f;
            targetDepthMix = (!HasValidDepth || stale) ? 0f : 1f;
            float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 20f);
            float rate = targetDepthMix > currentDepthMix ? 4.0f : 5.0f;
            currentDepthMix = Mathf.MoveTowards(currentDepthMix, targetDepthMix, dt * rate);

            if (HasValidDepth)
                ApplyMaterialState(Relighted.GetSpaitalVideoMaterial(), player != null && player.OnDevice3DMeshActive);
        }

        void PollEngineState()
        {
            nativeBackendSb.Clear();
            nativeErrSb.Clear();
            int st = Native.abp_depth_get_info(engineHandle, out var info, nativeBackendSb, nativeBackendSb.Capacity, nativeErrSb, nativeErrSb.Capacity);
            if (st != engineState)
            {
                engineState = st;
                ActiveBackendName = nativeBackendSb.Length > 0 ? nativeBackendSb.ToString() : "None";
                if (st == Native.StateReady)
                {
                    Debug.Log($"[OnDeviceDepth] Native engine ready: backend={ActiveBackendName} fullGpu={info.fully_gpu_accelerated} in={info.input_width}x{info.input_height} init={info.init_ms:F1}ms");
                    StateChanged?.Invoke();
                }
                else if (st == Native.StateError)
                {
                    LastError = nativeErrSb.Length > 0 ? nativeErrSb.ToString() : "Native LiteRT engine error";
                    Debug.LogError($"[OnDeviceDepth] Native engine failed, rolling back to 2D: {LastError}");
                    Deactivate();
                }
            }
        }

        void PollCompletedDepth()
        {
            if (engineState != Native.StateReady || rawDepthBuffer == null || rawDepthTex == null) return;
            int got = Native.abp_depth_try_acquire_r16(engineHandle, rawDepthBuffer, rawDepthBuffer.Length, out var meta);
            if (got != 1) return;

            int matchedSlot = inFlightSlot;
            inFlightSlot = -1;

            if (meta.generation != nativeGeneration || meta.width != modelWidth || meta.height != modelHeight)
                return;

            // Locate the exact RGB ring slot matching meta.frame_seq (strict zero-tearing lockstep!)
            if (matchedSlot < 0 || !slots[matchedSlot].hasData || slots[matchedSlot].frameSeq != meta.frame_seq)
            {
                matchedSlot = -1;
                for (int i = 0; i < RingSlotCount; i++)
                {
                    if (slots[i].hasData && slots[i].frameSeq == meta.frame_seq &&
                        slots[i].generation == currentGeneration &&
                        string.Equals(slots[i].sessionId, currentSessionId, StringComparison.Ordinal))
                    {
                        matchedSlot = i;
                        break;
                    }
                }
            }
            if (matchedSlot < 0) return;

            try
            {
                // 1. Upload 131 KB R16 depth map (or RGBA32 fallback if GPU lacks R16) to Unity GPU texture.
                if (rawDepthUsesR16)
                {
                    rawDepthTex.SetPixelData(rawDepthBuffer, 0);
                }
                else
                {
                    int n = rawDepthBuffer.Length;
                    for (int i = 0; i < n; i++)
                    {
                        byte q = (byte)(rawDepthBuffer[i] >> 8);
                        int o = i * 4;
                        rawDepthRgba32Buffer[o + 0] = q;
                        rawDepthRgba32Buffer[o + 1] = q;
                        rawDepthRgba32Buffer[o + 2] = q;
                        rawDepthRgba32Buffer[o + 3] = 255;
                    }
                    rawDepthTex.SetPixelData(rawDepthRgba32Buffer, 0);
                }
                rawDepthTex.Apply(false, false);

                var slot = slots[matchedSlot];

                // 2. For video, lock static pixels via temporal EMA before spatial conditioning (mirrors NativeDepthPipeline V14).
                // 3. V14 spatial depth conditioning: 3x3 foreground dilation + Zhang & Tam asymmetric Gaussian + border taper.
                //    Keeps horizontal depth slope below the relief warp's stretch cutoff within [MinStereoStrength, MaxStereoStrength].
                var prevActive = RenderTexture.active;
                try
                {
                    Texture conditionSrc = rawDepthTex;
                    if (!photoInput)
                    {
                        RenderTexture prevDepth = emaPingPong ? emaDepthB : emaDepthA;
                        RenderTexture nextDepth = emaPingPong ? emaDepthA : emaDepthB;
                        bool resetEma = needsTemporalReset || !HasValidDepth || meta.scene_cut != 0;
                        postMat.SetTexture(PropPrevDepthTex, prevDepth);
                        postMat.SetTexture(PropRgbTex, slot.rgbSmall);
                        postMat.SetTexture(PropPrevRgbTex, prevSmallRgbRt);
                        postMat.SetFloat(PropResetTemporal, resetEma ? 1f : 0f);
                        Graphics.Blit(rawDepthTex, nextDepth, postMat, PostPassTemporalEma);
                        Graphics.Blit(slot.rgbSmall, prevSmallRgbRt);
                        emaPingPong = !emaPingPong;
                        needsTemporalReset = false;
                        conditionSrc = nextDepth;
                    }

                    ConditionDepthForDisplay(
                        postMat, conditionSrc, dilatedDepthRt, blurTmpDepthRt, refinedDepthRt,
                        activeIsPortrait, Convergence);
                }
                finally
                {
                    RenderTexture.active = prevActive;
                }

                currentOutputDepthRt = refinedDepthRt;
                if (photoInput)
                {
                    LastInferenceMs = meta.inference_ms;
                    HasValidDepth = true;
                    CompletedInferences++;
                    enabled = false;
                    return;
                }

                displayedSlot = matchedSlot;

                float now = Time.unscaledTime;
                if (HasValidDepth && now > lastDepthCompletedAt + 0.001f)
                {
                    float instantHz = 1f / (now - lastDepthCompletedAt);
                    ObservedDepthHz = ObservedDepthHz <= 0.01f ? instantHz : Mathf.Lerp(ObservedDepthHz, instantHz, 0.25f);
                }

                HasValidDepth = true;
                completedSessionId = slot.sessionId;
                completedGeneration = slot.generation;
                lastDepthCompletedAt = now;
                LastInferenceMs = meta.inference_ms;
                CompletedInferences++;

                var player = MyVulkanSurfacePlugin.Instance;
                if (player != null && player.OnDevice3DMeshActive)
                    ApplyMaterialState(Relighted.GetSpaitalVideoMaterial(), true);
            }
            catch (Exception e)
            {
                Debug.LogError($"[OnDeviceDepth] Depth upload/post-process failed, rolling back to 2D: {e}");
                LastError = e.Message;
                Deactivate();
            }
        }

        public static void ConditionDepthForDisplay(
            Material postMaterial,
            Texture sourceDepth,
            RenderTexture dilatedRt,
            RenderTexture blurTmpRt,
            RenderTexture outputRt,
            bool isPortrait,
            float convergence)
        {
            var prevActive = RenderTexture.active;
            try
            {
                float sigmaX = isPortrait ? PortraitSigmaX : LandscapeSigmaX;
                float sigmaY = isPortrait ? PortraitSigmaY : LandscapeSigmaY;
                postMaterial.SetFloat(PropFgDilation, DefaultFgDilation);
                Graphics.Blit(sourceDepth, dilatedRt, postMaterial, PostPassDilate);
                postMaterial.SetFloat(PropInvTwoSigma2, 0.5f / (sigmaX * sigmaX));
                Graphics.Blit(dilatedRt, blurTmpRt, postMaterial, PostPassBlurX);
                postMaterial.SetFloat(PropInvTwoSigma2, 0.5f / (sigmaY * sigmaY));
                postMaterial.SetFloat(PropConvergence, convergence);
                postMaterial.SetFloat(PropBorderTaperX, 0.04f);
                postMaterial.SetFloat(PropBorderTaperY, 0.0f);
                Graphics.Blit(blurTmpRt, outputRt, postMaterial, PostPassBlurYAndTaper);
            }
            finally
            {
                RenderTexture.active = prevActive;
            }
        }

        public static void ResetScreenMaterialTo2D(Material mat)
        {
            if (!mat) return;
            if (mat.HasProperty(PropOnDevice3D)) mat.SetFloat(PropOnDevice3D, 0f);
            if (mat.HasProperty(PropCornerRNorm)) mat.SetFloat(PropCornerRNorm, 0f);
            if (mat.HasProperty(PropFeatherWidth)) mat.SetFloat(PropFeatherWidth, 0f);
            if (mat.HasProperty(PropOutwardFeatherMode)) mat.SetFloat(PropOutwardFeatherMode, 0f);
            if (mat.HasProperty(PropSrcBlend)) mat.SetFloat(PropSrcBlend, (float)BlendMode.SrcAlpha);
            if (mat.HasProperty(PropDstBlend)) mat.SetFloat(PropDstBlend, (float)BlendMode.OneMinusSrcAlpha);
            if (mat.HasProperty(PropSrcBlendAlpha)) mat.SetFloat(PropSrcBlendAlpha, (float)BlendMode.One);
            if (mat.HasProperty(PropDstBlendAlpha)) mat.SetFloat(PropDstBlendAlpha, (float)BlendMode.OneMinusSrcAlpha);
            if (mat.HasProperty(PropPremultiplyAlpha)) mat.SetFloat(PropPremultiplyAlpha, 0f);
        }

        /// <summary>
        /// Atomically binds the frame-matched RGB texture, matching depth texture, disparity parameters,
        /// and FlatVideo.frag-equivalent rounded corner feather + Porter-Duff DstOver blending onto Screen.
        /// </summary>
        public void ApplyMaterialState(Material screenMat, bool meshActive)
        {
            if (!screenMat) return;
            RenderTexture syncedRgb = ActiveSyncedRgbTexture;
            bool enable3D = meshActive && IsActive && HasValidDepth && currentOutputDepthRt != null && syncedRgb != null;
            if (!enable3D)
            {
                ResetScreenMaterialTo2D(screenMat);
                return;
            }

            // Lockstep bind: displayed RGB and Depth ALWAYS originate from the exact same frameSeq.
            screenMat.mainTexture = syncedRgb;
            if (screenMat.HasProperty(PropOnDevice3D)) screenMat.SetFloat(PropOnDevice3D, 1f);
            if (screenMat.HasProperty(PropDepthTex)) screenMat.SetTexture(PropDepthTex, currentOutputDepthRt);
            if (screenMat.HasProperty(PropDepthStrength)) screenMat.SetFloat(PropDepthStrength, StereoStrength);
            if (screenMat.HasProperty(PropDepthConvergence)) screenMat.SetFloat(PropDepthConvergence, Convergence);
            if (screenMat.HasProperty(PropDepthMix)) screenMat.SetFloat(PropDepthMix, currentDepthMix);
            if (screenMat.HasProperty(PropSourceIsGamma))
                screenMat.SetFloat(PropSourceIsGamma, Application.platform == RuntimePlatform.Android ? 1f : 0f);

            Transform screenTr = Relighted.GetScreenTransform();
            if (screenTr && Application.platform == RuntimePlatform.Android)
            {
                Vector3 scale = screenTr.localScale;
                float h = Mathf.Max(0.001f, scale.y);
                float aspect = scale.x / h;
                float cornerR = MyVulkanSurfacePlugin.Instance ? MyVulkanSurfacePlugin.Instance.FlatJavaCornerR : 0.08f;
                if (screenMat.HasProperty(PropScreenAspect)) screenMat.SetFloat(PropScreenAspect, aspect);
                if (screenMat.HasProperty(PropCornerRNorm)) screenMat.SetFloat(PropCornerRNorm, cornerR / h);
                if (screenMat.HasProperty(PropFeatherWidth)) screenMat.SetFloat(PropFeatherWidth, 0.084f / h);
                if (screenMat.HasProperty(PropSrcBlend)) screenMat.SetFloat(PropSrcBlend, (float)BlendMode.OneMinusDstAlpha);
                if (screenMat.HasProperty(PropDstBlend)) screenMat.SetFloat(PropDstBlend, (float)BlendMode.One);
                if (screenMat.HasProperty(PropSrcBlendAlpha)) screenMat.SetFloat(PropSrcBlendAlpha, (float)BlendMode.OneMinusDstAlpha);
                if (screenMat.HasProperty(PropDstBlendAlpha)) screenMat.SetFloat(PropDstBlendAlpha, (float)BlendMode.One);
                if (screenMat.HasProperty(PropPremultiplyAlpha)) screenMat.SetFloat(PropPremultiplyAlpha, 1f);
                Material glowMat = Relighted.GetSptialVideoGlowingMaterial();
                if (glowMat)
                {
                    if (screenMat.HasProperty(PropImmersive) && glowMat.HasProperty("_Immersive"))
                        screenMat.SetFloat(PropImmersive, glowMat.GetFloat("_Immersive"));
                    if (screenMat.HasProperty(PropSliderValue) && glowMat.HasProperty("_SliderValue"))
                        screenMat.SetFloat(PropSliderValue, glowMat.GetFloat("_SliderValue"));
                    if (screenMat.HasProperty(PropRelightBlend) && glowMat.HasProperty("_RelightBlend"))
                        screenMat.SetFloat(PropRelightBlend, glowMat.GetFloat("_RelightBlend"));
                }
                if (screenMat.HasProperty(PropOutwardFeatherMode))
                    screenMat.SetFloat(PropOutwardFeatherMode, Relighted.ComputeCurrentOutwardPadNorm());
            }
            else
            {
                if (screenMat.HasProperty(PropCornerRNorm)) screenMat.SetFloat(PropCornerRNorm, 0f);
                if (screenMat.HasProperty(PropFeatherWidth)) screenMat.SetFloat(PropFeatherWidth, 0f);
                if (screenMat.HasProperty(PropSrcBlend)) screenMat.SetFloat(PropSrcBlend, (float)BlendMode.SrcAlpha);
                if (screenMat.HasProperty(PropDstBlend)) screenMat.SetFloat(PropDstBlend, (float)BlendMode.OneMinusSrcAlpha);
                if (screenMat.HasProperty(PropSrcBlendAlpha)) screenMat.SetFloat(PropSrcBlendAlpha, (float)BlendMode.One);
                if (screenMat.HasProperty(PropDstBlendAlpha)) screenMat.SetFloat(PropDstBlendAlpha, (float)BlendMode.OneMinusSrcAlpha);
                if (screenMat.HasProperty(PropPremultiplyAlpha)) screenMat.SetFloat(PropPremultiplyAlpha, 0f);
            }
        }

        /// <summary>
        /// Isolated synchronous diagnostic check usable on Quest 3 Release builds and Editor PlayMode.
        /// Creates a temporary LiteRT instance so it never interferes with an active playback session.
        /// </summary>
        [UnityEngine.Scripting.Preserve]
        public bool RunSelfTest(out string summary)
        {
            summary = "";
            try
            {
                var sb = new StringBuilder(256);
                string cacheDir = EnsureCacheDir();
                int ok;
                if (Application.platform == RuntimePlatform.Android)
                {
                    string libDir = GetAndroidNativeLibDir();
                    if (TryOpenAndroidAssetFd("Depth/" + LandscapeModelFile, out AndroidJavaObject afd, out int fd, out long off, out long len))
                    {
                        try
                        {
                            ok = Native.abp_depth_run_selftest("", fd, off, len, libDir, cacheDir, "zipdepth_192x320_wi8_v2", 0, sb, sb.Capacity);
                        }
                        finally { CloseAndroidAfd(afd); }
                    }
                    else
                    {
                        string extracted = EnsureAndroidExtractedModel(LandscapeModelFile);
                        ok = Native.abp_depth_run_selftest(extracted, -1, 0, 0, libDir, cacheDir, "zipdepth_192x320_wi8_v2", 0, sb, sb.Capacity);
                    }
                }
                else
                {
                    string modelPath = Path.Combine(Application.streamingAssetsPath, "Depth", LandscapeModelFile);
                    if (!File.Exists(modelPath))
                    {
                        summary = "missing_model:" + modelPath;
                        return false;
                    }
                    ok = Native.abp_depth_run_selftest(modelPath, -1, 0, 0, "", "", "", 0, sb, sb.Capacity);
                }

                summary = sb.ToString();
                return ok == 1;
            }
            catch (Exception e)
            {
                summary = "exception:" + e.Message;
                return false;
            }
        }

        bool DetectInitialPortrait()
        {
            var player = MyVulkanSurfacePlugin.Instance;
            if (player != null)
            {
                Texture vt = player.VideoTexture;
                if (vt != null && vt.width >= 64 && vt.height >= 64 && Application.platform != RuntimePlatform.Android)
                    return vt.height > vt.width;
                float aspect = player.AspectRatio.Value;
                if (float.IsFinite(aspect) && aspect > 0.1f && aspect < 10f)
                    return aspect < 1.0f;
            }
            return false;
        }

        bool RecreateEngineForOrientation(bool wantPortrait, out string error)
        {
            error = "";
            // Detach screen material from ring RTs BEFORE releasing them so Screen Mesh never samples destroyed RTs.
            DetachMeshFromRingTextures();
            if (engineHandle != IntPtr.Zero)
            {
                Native.abp_depth_destroy(engineHandle);
                engineHandle = IntPtr.Zero;
            }
            readbackToken++;
            displayedSlot = -1;
            inFlightSlot = -1;
            readbackSlot = -1;
            latestWriteSlot = -1;
            HasValidDepth = false;
            currentOutputDepthRt = null;
            needsTemporalReset = true;
            lastSubmittedFrameSeq = -1L;
            lastSubmittedPtsMs = -1L;
            nativeGeneration++;

            ReleaseDepthResources();
            if (!StartNativeEngine(wantPortrait, out error))
                return false;
            EnsureDepthResources();
            StateChanged?.Invoke();
            return true;
        }

        bool StartNativeEngine(bool portrait, out string error)
        {
            error = "";
            activeIsPortrait = portrait;
            modelWidth = portrait ? PortraitWidth : LandscapeWidth;
            modelHeight = portrait ? PortraitHeight : LandscapeHeight;
            string modelFile = portrait ? PortraitModelFile : LandscapeModelFile;
            string cacheKey = portrait ? "zipdepth_320x192_wi8_v2" : "zipdepth_192x320_wi8_v2";
            ActiveModelProfile = portrait ? $"Portrait {PortraitWidth}x{PortraitHeight}" : $"Landscape {LandscapeWidth}x{LandscapeHeight}";

            string cacheDir = EnsureCacheDir();
            if (Application.platform == RuntimePlatform.Android)
            {
                string libDir = GetAndroidNativeLibDir();
                if (TryOpenAndroidAssetFd("Depth/" + modelFile, out AndroidJavaObject afd, out int fd, out long off, out long len))
                {
                    try
                    {
                        engineHandle = Native.abp_depth_create_from_fd_async(
                            fd, off, len, libDir, cacheDir, cacheKey,
                            useGpu: 0, gpuPriorityLow: 0, kernelBatchSize: 3);
                    }
                    finally { CloseAndroidAfd(afd); }
                }
                else
                {
                    string extracted = EnsureAndroidExtractedModel(modelFile);
                    engineHandle = Native.abp_depth_create_async(
                        extracted, libDir, cacheDir, cacheKey,
                        useGpu: 0, gpuPriorityLow: 0, kernelBatchSize: 3);
                }
            }
            else
            {
                string modelPath = Path.Combine(Application.streamingAssetsPath, "Depth", modelFile);
                if (!File.Exists(modelPath))
                {
                    error = "Missing StreamingAssets depth model: " + modelPath;
                    return false;
                }
                engineHandle = Native.abp_depth_create_async(
                    modelPath, "", "", "",
                    useGpu: 0, gpuPriorityLow: 0, kernelBatchSize: 3);
            }

            if (engineHandle == IntPtr.Zero)
            {
                error = "abp_depth_create_async returned null for " + modelFile;
                return false;
            }
            engineState = Native.StateInitializing;
            ActiveBackendName = "Initializing";
            return true;
        }

        static string GetAndroidPrivateCacheRoot()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                using var codeCache = activity.Call<AndroidJavaObject>("getCodeCacheDir");
                string path = codeCache?.Call<string>("getAbsolutePath");
                if (!string.IsNullOrEmpty(path)) return path;
                using var cache = activity.Call<AndroidJavaObject>("getCacheDir");
                path = cache?.Call<string>("getAbsolutePath");
                if (!string.IsNullOrEmpty(path)) return path;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[OnDeviceDepth] Failed to query Android private cache dir: " + e.Message);
            }
#endif
            return Application.temporaryCachePath;
        }

        static string EnsureCacheDir()
        {
            string root = Application.platform == RuntimePlatform.Android
                ? GetAndroidPrivateCacheRoot()
                : Application.persistentDataPath;
            string dir = Path.Combine(root, "depth_cache");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }

        static string GetAndroidNativeLibDir()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                using var appInfo = activity.Call<AndroidJavaObject>("getApplicationInfo");
                return appInfo.Get<string>("nativeLibraryDir") ?? "";
            }
            catch (Exception e)
            {
                Debug.LogWarning("[OnDeviceDepth] Failed to query nativeLibraryDir: " + e.Message);
            }
#endif
            return "";
        }

        static bool TryOpenAndroidAssetFd(string assetRelPath, out AndroidJavaObject afd, out int fd, out long offset, out long length)
        {
            afd = null;
            fd = -1;
            offset = 0;
            length = 0;
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                using var assets = activity.Call<AndroidJavaObject>("getAssets");
                afd = assets.Call<AndroidJavaObject>("openFd", assetRelPath);
                if (afd == null) return false;
                using var pfd = afd.Call<AndroidJavaObject>("getParcelFileDescriptor");
                fd = pfd.Call<int>("getFd");
                offset = afd.Call<long>("getStartOffset");
                length = afd.Call<long>("getLength");
                if (fd >= 0 && length > 0) return true;
                CloseAndroidAfd(afd);
                afd = null;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[OnDeviceDepth] openFd failed for {assetRelPath} (will fall back to extraction): {e.Message}");
                CloseAndroidAfd(afd);
                afd = null;
            }
#else
            _ = assetRelPath;
#endif
            return false;
        }

        static void CloseAndroidAfd(AndroidJavaObject afd)
        {
            if (afd == null) return;
            try { afd.Call("close"); } catch { }
            afd.Dispose();
        }

        static string EnsureAndroidExtractedModel(string modelFile)
        {
            string dir = Path.Combine(GetAndroidPrivateCacheRoot(), "depth_models");
            Directory.CreateDirectory(dir);
            string versionTag = string.IsNullOrEmpty(Application.version) ? "dev" : Application.version.Replace('/', '_').Replace('\\', '_');
            string dst = Path.Combine(dir, $"v2_{versionTag}_{modelFile}");
            if (File.Exists(dst) && new FileInfo(dst).Length > 4_000_000L)
                return dst;
#if UNITY_ANDROID && !UNITY_EDITOR
            using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
            using var assets = activity.Call<AndroidJavaObject>("getAssets");
            using var stream = assets.Call<AndroidJavaObject>("open", "Depth/" + modelFile);
            string tmp = dst + ".tmp";
            const int ChunkBytes = 65536;
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            {
                byte[] bbuf = new byte[ChunkBytes];
                IntPtr jArr = AndroidJNI.NewSByteArray(ChunkBytes);
                try
                {
                    IntPtr readMid = AndroidJNIHelper.GetMethodID(stream.GetRawClass(), "read", "([B)I");
                    jvalue[] args = { new jvalue { l = jArr } };
                    while (true)
                    {
                        int n = AndroidJNI.CallIntMethod(stream.GetRawObject(), readMid, args);
                        IntPtr exc = AndroidJNI.ExceptionOccurred();
                        if (exc != IntPtr.Zero)
                        {
                            AndroidJNI.ExceptionClear();
                            AndroidJNI.DeleteLocalRef(exc);
                            throw new IOException("Android AssetManager InputStream.read threw exception while extracting " + modelFile);
                        }
                        if (n <= 0) break;
                        sbyte[] chunk = AndroidJNI.FromSByteArray(jArr);
                        Buffer.BlockCopy(chunk, 0, bbuf, 0, n);
                        fs.Write(bbuf, 0, n);
                    }
                }
                finally
                {
                    AndroidJNI.DeleteLocalRef(jArr);
                }
            }
            try { stream.Call("close"); } catch { }
            if (File.Exists(dst)) File.Delete(dst);
            File.Move(tmp, dst);
#endif
            return dst;
        }

        static void GetClampedRingDimensions(int srcW, int srcH, out int outW, out int outH)
        {
            int w = Mathf.Max(64, srcW);
            int h = Mathf.Max(64, srcH);
            int maxLong = Mathf.Max(MaxRingRgbWidth, MaxRingRgbHeight);
            int maxShort = Mathf.Min(MaxRingRgbWidth, MaxRingRgbHeight);
            if (w >= h)
            {
                float s = Mathf.Min(1f, Mathf.Min((float)maxLong / w, (float)maxShort / h));
                outW = Mathf.Max(64, Mathf.RoundToInt(w * s) & ~1);
                outH = Mathf.Max(64, Mathf.RoundToInt(h * s) & ~1);
            }
            else
            {
                float s = Mathf.Min(1f, Mathf.Min((float)maxShort / w, (float)maxLong / h));
                outW = Mathf.Max(64, Mathf.RoundToInt(w * s) & ~1);
                outH = Mathf.Max(64, Mathf.RoundToInt(h * s) & ~1);
            }
        }

        void EnsureShadersAndMaterials()
        {
            if (!preprocessMat)
            {
                var sh = Resources.Load<Shader>("Shaders/ABPlayerOnDeviceDepthPreprocess");
                if (!sh) throw new InvalidOperationException("Missing Resources/Shaders/ABPlayerOnDeviceDepthPreprocess");
                preprocessMat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
            }
            if (!postMat)
            {
                var sh = Resources.Load<Shader>("Shaders/ABPlayerOnDeviceDepthPost");
                if (!sh) throw new InvalidOperationException("Missing Resources/Shaders/ABPlayerOnDeviceDepthPost");
                postMat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
            }
        }

        void EnsureDepthResources()
        {
            rawDepthBuffer = new ushort[modelWidth * modelHeight];
            rawDepthUsesR16 = SystemInfo.SupportsTextureFormat(TextureFormat.R16);
            rawDepthRgba32Buffer = rawDepthUsesR16 ? null : new byte[modelWidth * modelHeight * 4];
            rawDepthTex = new Texture2D(
                modelWidth, modelHeight,
                rawDepthUsesR16 ? TextureFormat.R16 : TextureFormat.RGBA32,
                mipChain: false, linear: true)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };

            RenderTextureFormat depthFmt = ChooseDepthRenderTextureFormat();

            dilatedDepthRt = CreateRt(modelWidth, modelHeight, depthFmt, RenderTextureReadWrite.Linear);
            blurTmpDepthRt = CreateRt(modelWidth, modelHeight, depthFmt, RenderTextureReadWrite.Linear);
            refinedDepthRt = CreateRt(modelWidth, modelHeight, depthFmt, RenderTextureReadWrite.Linear);
            if (photoInput) return;
            prevSmallRgbRt = CreateRt(modelWidth, modelHeight, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            emaDepthA = CreateRt(modelWidth, modelHeight, depthFmt, RenderTextureReadWrite.Linear);
            emaDepthB = CreateRt(modelWidth, modelHeight, depthFmt, RenderTextureReadWrite.Linear);
        }

        void EnsureSlotTextures(FrameSlot slot, int fullW, int fullH, int smallW, int smallH)
        {
            // Preserve exact color-space convention: Android AHB is raw gamma bytes in a Linear RT;
            // Desktop VideoPlayer is hardware sRGB.
            var fullRw = Application.platform == RuntimePlatform.Android
                ? RenderTextureReadWrite.Linear
                : RenderTextureReadWrite.sRGB;

            if (!slot.rgbFull || slot.rgbFull.width != fullW || slot.rgbFull.height != fullH)
            {
                ReleaseRt(ref slot.rgbFull);
                slot.rgbFull = CreateRt(fullW, fullH, RenderTextureFormat.ARGB32, fullRw);
            }
            if (!slot.rgbSmall || slot.rgbSmall.width != smallW || slot.rgbSmall.height != smallH)
            {
                ReleaseRt(ref slot.rgbSmall);
                slot.rgbSmall = CreateRt(smallW, smallH, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            }
        }

        static RenderTextureFormat ChooseDepthRenderTextureFormat()
        {
            const GraphicsFormatUsage required = GraphicsFormatUsage.Render | GraphicsFormatUsage.Linear;
            if (SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RHalf) &&
                SystemInfo.IsFormatSupported(GraphicsFormat.R16_SFloat, required))
                return RenderTextureFormat.RHalf;
            if (SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf) &&
                SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, required))
                return RenderTextureFormat.ARGBHalf;
            return RenderTextureFormat.ARGB32;
        }

        static RenderTexture CreateRt(int w, int h, RenderTextureFormat fmt, RenderTextureReadWrite rw)
        {
            var rt = new RenderTexture(w, h, 0, fmt, rw)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                useMipMap = false,
                autoGenerateMips = false,
                enableRandomWrite = false,
                hideFlags = HideFlags.HideAndDontSave
            };
            if (!rt.Create())
            {
                Destroy(rt);
                throw new InvalidOperationException($"Failed to create {w}x{h} {fmt} RenderTexture");
            }
            return rt;
        }

        void ReleaseDepthResources()
        {
            for (int i = 0; i < RingSlotCount; i++)
            {
                if (slots[i] == null) continue;
                ReleaseRt(ref slots[i].rgbFull);
                ReleaseRt(ref slots[i].rgbSmall);
                slots[i].hasData = false;
                slots[i].frameSeq = -1L;
            }
            ReleaseRt(ref prevSmallRgbRt);
            ReleaseRt(ref dilatedDepthRt);
            ReleaseRt(ref blurTmpDepthRt);
            ReleaseRt(ref refinedDepthRt);
            ReleaseRt(ref emaDepthA);
            ReleaseRt(ref emaDepthB);
            if (rawDepthTex)
            {
                Destroy(rawDepthTex);
                rawDepthTex = null;
            }
            rawDepthBuffer = null;
            rawDepthRgba32Buffer = null;
            readbackStagingBytes = null;
        }

        static void ReleaseRt(ref RenderTexture rt)
        {
            if (!rt) return;
            if (RenderTexture.active == rt) RenderTexture.active = null;
            rt.Release();
            Destroy(rt);
            rt = null;
        }

        void OnDestroy()
        {
            Deactivate();
            if (preprocessMat) { Destroy(preprocessMat); preprocessMat = null; }
            if (postMat) { Destroy(postMat); postMat = null; }
        }
    }
}
