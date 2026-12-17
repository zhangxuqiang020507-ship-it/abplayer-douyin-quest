using System;
using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Extensible plugin manager for AB Player virtual environments.
    /// Coordinates on-demand prefab instantiation/unloading, smooth dome-veil transitions,
    /// passthrough/MRUK/boundary/glow exclusion, film atmosphere sampling, 360-deg frosted
    /// glass background capture, spatial audio reverb, and automatic hide/restore in VR180/360 pano.
    /// </summary>
    [DefaultExecutionOrder(85)]
    public sealed class VirtualEnvironmentManager : MonoBehaviour
    {
        public const int EnvironmentRenderLayer = 20;
        public const string ActiveEnvPrefsKey = "ABPlayer.VirtualEnvironment.ActiveId";
        public const string FilmLinkPrefsKey = "ABPlayer.VirtualEnvironment.FilmLinkEnabled";

        static VirtualEnvironmentManager instance;
        public static VirtualEnvironmentManager Instance => instance;

        public static event Action<VirtualEnvironmentDescriptor> EnvironmentChanged;
        public static event Action<bool> FilmLinkChanged;

        VirtualEnvironmentCatalog catalog;
        List<VirtualEnvironmentDescriptor> orderedEntries = new List<VirtualEnvironmentDescriptor>();
        VirtualEnvironmentDescriptor activeDescriptor;
        VirtualEnvironmentDescriptor targetDescriptor;
        string lastFreeScreenEnvironmentId = VirtualEnvironmentDescriptor.PassthroughId;

        VirtualEnvironmentDescriptor loadingDescriptor;
        ResourceRequest prefabLoad;
        bool persistOnArrival;
        const string CodeRainKey = "ABPlayer.VirtualEnvironment.CodeRain";
        public bool CodeRainEnabled { get; private set; }

        GameObject activeEnvironmentInstance;
        VirtualEnvironmentAdapter activeAdapter;
        EnvironmentFilmSampler filmSampler;
        EnvironmentScreenHole screenHole;
        VirtualEnvironmentTransition transition;
        VirtualEnvironmentGlassCapture glassCapture;
        bool glassSuppressedForWindows;

        MyVulkanSurfacePlugin player;
        PassThroughRelight passthroughRelight;
        Camera mainCamera;
        int mainCameraAddedLayerMask;
        bool filmLinkEnabled = true;
        bool hiddenForPano;
        bool initialized;
        int lastGlassConsumerFrame = -100;

        public VirtualEnvironmentCatalog Catalog => catalog;
        public IReadOnlyList<VirtualEnvironmentDescriptor> Entries => orderedEntries;
        public VirtualEnvironmentDescriptor ActiveDescriptor => activeDescriptor;
        public VirtualEnvironmentDescriptor TargetDescriptor => targetDescriptor ? targetDescriptor : activeDescriptor;
        public string LastFreeScreenEnvironmentId => lastFreeScreenEnvironmentId;
        public bool IsTargetFixedVenue => IsFixedVenueDescriptor(TargetDescriptor);
        public bool IsTransitioning => targetDescriptor != activeDescriptor || (transition && transition.IsTransitioning);

        public static bool IsFixedVenueDescriptor(VirtualEnvironmentDescriptor desc)
        {
            if (!desc || desc.isPassthrough) return false;
            if (instance && desc == instance.activeDescriptor && instance.activeAdapter)
                return instance.activeAdapter is FixedVenueAdapter;
            if (FixedVenueAdapter.IsFixedVenueId(desc.id)) return true;
            return !string.IsNullOrEmpty(desc.subtitle) && desc.subtitle.Contains("固定银幕");
        }
        // Loading and the six outgoing captures keep the old film live. Only
        // suppress presentation once a sweep actually moves the video surface.
        bool replacingScreen;
        public static bool ScreenHiddenForTransition => instance && instance.replacingScreen && !instance.hiddenForPano;

        void SetScreenReplacement(bool active)
        {
            if (replacingScreen == active) return;
            replacingScreen = active;
            if (Relighted.Instance) Relighted.Instance.ApplyFlatVideoVisualAlpha();
        }
        internal static bool RoomWindowsRequested => IsVirtualEnvironmentEffectivelyVisible &&
            instance.activeDescriptor.usesRoomWindows;
        internal static bool RoomWindowsVisible => RoomWindowsRequested &&
            (instance.activeAdapter is not PelagicAdapter sea || sea.WindowsVisible);
        internal static bool KeepPassthroughVisible => instance && !instance.hiddenForPano &&
            (RoomWindowsVisible || (instance.transition && instance.transition.NeedsPassthrough) ||
             (instance.targetDescriptor && (instance.targetDescriptor.isPassthrough ||
                (instance.targetDescriptor != instance.activeDescriptor && instance.targetDescriptor.usesRoomWindows))));
        public bool FilmLinkEnabled => filmLinkEnabled;
        public bool IsHiddenForPano => hiddenForPano;
        public GameObject ActiveEnvironmentInstance => activeEnvironmentInstance;
        public VirtualEnvironmentAdapter ActiveAdapter => activeAdapter;
        internal EnvironmentScreenHole ScreenHole => screenHole;
        public bool HasScreenHole => screenHole != null;
        public bool ScreenHolePunchingActive => screenHole && screenHole.IsPunchingActive;
        public float ScreenHoleFeatherNorm => screenHole ? screenHole.CurrentFeatherNorm : 0f;
        public float ScreenHoleOutwardPadNorm => screenHole ? screenHole.CurrentOutwardPadNorm : 0f;
        public static void ComputeScreenHoleFeatherMetrics(
            float localScreenHeight, float aspect, float relightBlend, float externalIntensity,
            bool featherEnabled, bool outwardFeatherPreference,
            out float cornerNorm, out float featherNorm, out bool outwardActive)
            => EnvironmentScreenHole.ComputeHoleFeatherMetrics(
                localScreenHeight, aspect, relightBlend, externalIntensity,
                featherEnabled, outwardFeatherPreference,
                out cornerNorm, out featherNorm, out outwardActive);
        internal VirtualEnvironmentGlassCapture GlassCapture => glassCapture;

        /// <summary>
        /// True when the user's selected environment is a virtual environment (not passthrough).
        /// </summary>
        public static bool IsVirtualEnvironmentSelected =>
            instance != null && instance.activeDescriptor != null && !instance.activeDescriptor.isPassthrough;

        /// <summary>
        /// True when a virtual environment is currently rendered and replacing passthrough.
        /// </summary>
        public static bool IsVirtualEnvironmentEffectivelyVisible =>
            instance != null &&
            instance.activeDescriptor != null &&
            !instance.activeDescriptor.isPassthrough &&
            instance.activeEnvironmentInstance != null &&
            instance.activeEnvironmentInstance.activeSelf &&
            !instance.hiddenForPano;

        public bool IsTransitioningInStage(int stageIndex) =>
            transition && transition.IsTransitioning && transition.StageIndex == stageIndex;

        public float TransitionProgress => transition ? transition.NormalizedProgress : 0f;

        /// <summary>
        /// True whenever eye-buffer content (virtual environment or transition veil) sits in front of
        /// FlatScreenUnderlay and requires the alpha=0 rounded hole punch.
        /// </summary>
        public static bool RequiresUnderlayHolePunch =>
            instance != null &&
            !instance.hiddenForPano &&
            (IsVirtualEnvironmentEffectivelyVisible || (instance.transition && instance.transition.IsTransitioning));

        public static int CurrentGlassCaptureEpoch =>
            instance != null && instance.glassCapture ? instance.glassCapture.CaptureEpoch : 0;

        public static bool TryGetEnvironmentGlassFeed(
            out RenderTexture equirect,
            out Vector3 eyePos,
            out int version)
        {
            if (instance != null &&
                IsVirtualEnvironmentEffectivelyVisible && !RoomWindowsVisible &&
                instance.glassCapture)
            {
                instance.lastGlassConsumerFrame = Time.frameCount;
                if (instance.glassCapture.HasValidCapture)
                {
                    equirect = instance.glassCapture.EquirectTexture;
                    eyePos = instance.glassCapture.CaptureEyePosition;
                    version = instance.glassCapture.Version;
                    return equirect != null;
                }
            }
            equirect = null;
            eyePos = Vector3.zero;
            version = -1;
            return false;
        }

        internal static VirtualEnvironmentManager EnsureCreated(Transform parent)
        {
            if (instance) return instance;
            var host = new GameObject("ABPlayer Virtual Environments");
            if (parent) host.transform.SetParent(parent, false);
            var mgr = host.AddComponent<VirtualEnvironmentManager>();
            mgr.Initialize();
            return mgr;
        }

        void Awake()
        {
            if (instance && instance != this)
            {
                Destroy(gameObject);
                return;
            }
            instance = this;
        }

        internal void Initialize()
        {
            if (initialized) return;
            initialized = true;

            catalog = VirtualEnvironmentCatalog.LoadOrCreateFallback();
            orderedEntries = catalog.GetOrderedEntries();
            activeDescriptor = catalog.GetDefaultPassthrough();
            targetDescriptor = activeDescriptor;

            filmSampler = new EnvironmentFilmSampler();

            var holeGo = new GameObject("EnvironmentScreenHole");
            holeGo.transform.SetParent(transform, false);
            screenHole = holeGo.AddComponent<EnvironmentScreenHole>();
            screenHole.Initialize();

            var transGo = new GameObject("EnvironmentTransitionDome");
            transGo.transform.SetParent(transform, false);
            transition = transGo.AddComponent<VirtualEnvironmentTransition>();
            transition.Initialize();

            var glassGo = new GameObject("EnvironmentGlassCapture");
            glassGo.transform.SetParent(transform, false);
            glassCapture = glassGo.AddComponent<VirtualEnvironmentGlassCapture>();
            glassCapture.Initialize(EnvironmentRenderLayer);

            AttachEnvironmentLayerToMainCamera();

            bool isPreview = IsPreviewSession();
            CodeRainEnabled = !isPreview && PlayerPrefs.GetInt(CodeRainKey, 0) == 1;
            filmLinkEnabled = isPreview || PlayerPrefs.GetInt(FilmLinkPrefsKey, 1) != 0;

            if (!isPreview)
            {
                string savedId = PlayerPrefs.GetString(ActiveEnvPrefsKey, VirtualEnvironmentDescriptor.PassthroughId);
                var saved = catalog.FindById(savedId);
                if (saved && !saved.isPassthrough)
                    SelectEnvironment(saved.id, immediate: true, persist: false);
            }
        }

        public void SetCodeRainEnabled(bool enabled)
        {
            CodeRainEnabled = enabled;
            if (!IsPreviewSession()) PlayerPrefs.SetInt(CodeRainKey, enabled ? 1 : 0);
        }

        // Only the hovered destination is warmed. Dropping a request reference never
        // gives the old request permission to change the visible scene.
        public void WarmEnvironment(VirtualEnvironmentDescriptor next)
        {
            if (!next || next.isPassthrough || next == activeDescriptor || IsTransitioning) return;
            RequestPrefab(next);
        }

        void RequestPrefab(VirtualEnvironmentDescriptor next)
        {
            if (loadingDescriptor == next && prefabLoad != null) return;
            loadingDescriptor = next;
            prefabLoad = next && !next.isPassthrough && !string.IsNullOrEmpty(next.resourcesPrefabPath)
                ? Resources.LoadAsync<GameObject>(next.resourcesPrefabPath) : null;
        }

        public bool SelectEnvironment(string id, bool immediate = false, bool persist = true)
        {
            if (!initialized) Initialize();
            var next = catalog.FindById(id);
            if (!next)
            {
                Debug.LogWarning($"[ABPlayerEnv] Unknown virtual environment id '{id}', falling back to passthrough.");
                next = catalog.GetDefaultPassthrough();
            }

            if (targetDescriptor == next && (!immediate || !IsTransitioning)) return false;
            if (IsFixedVenueDescriptor(next) && activeDescriptor && !IsFixedVenueDescriptor(activeDescriptor))
                lastFreeScreenEnvironmentId = activeDescriptor.id;
            targetDescriptor = next;
            persistOnArrival = persist && !IsPreviewSession();

            if (immediate || IsInPanoMode() || !transition || !Application.isPlaying)
            {
                if (transition) transition.Stop();
                RequestPrefab(null);
                if (next != activeDescriptor)
                    ApplyEnvironmentCore(next, next.isPassthrough ? null : Resources.Load<GameObject>(next.resourcesPrefabPath));
                FinishSelection();
                return true;
            }

            if (next == activeDescriptor && !transition.IsTransitioning)
            {
                transition.DiscardSource();
                RequestPrefab(null);
                FinishSelection();
                return true;
            }
            if (!transition.IsTransitioning && next.isPassthrough) transition.DiscardSource();
            RequestPrefab(next == activeDescriptor ? null : next);
            EnvironmentChanged?.Invoke(activeDescriptor);
            return true;
        }

        void FinishSelection()
        {
            SetScreenReplacement(false);
            if (persistOnArrival && targetDescriptor == activeDescriptor)
            {
                PlayerPrefs.SetString(ActiveEnvPrefsKey, activeDescriptor.id);
                persistOnArrival = false;
            }
            EnvironmentChanged?.Invoke(activeDescriptor);
        }

        // One owner for the requested, displayed and in-flight destinations. A new
        // click during a sweep replaces the queued destination, never its completion.
        bool TickTransition()
        {
            if (transition.IsTransitioning)
            {
                var destination = transition.Destination;
                if (!transition.Advance(destination != targetDescriptor)) return false;
                if (destination.isPassthrough && destination == targetDescriptor) ApplyEnvironmentCore(destination, null);
                if (activeDescriptor == targetDescriptor) FinishSelection();
                else SetScreenReplacement(false); // A queued destination may still be loading.
                return false;
            }

            var next = targetDescriptor;
            if (next == activeDescriptor) return false;
            if (prefabLoad != null && !prefabLoad.isDone) return false;
            var prefab = prefabLoad?.asset as GameObject;
            if (!next.isPassthrough && !prefab)
            {
                Debug.LogError($"[ABPlayerEnv] Failed to load '{next.id}'. Keeping '{activeDescriptor.id}'.");
                targetDescriptor = activeDescriptor;
                transition.DiscardSource();
                RequestPrefab(null);
                FinishSelection();
                return false;
            }

            if (!next.isPassthrough && !activeDescriptor.isPassthrough && !activeDescriptor.usesRoomWindows &&
                !transition.PrepareSource(glassCapture, ResolveEyePosition())) return true;

            RequestPrefab(null);
            float transitionFloorY = ResolveFloorY(prefab);
            bool started = transition.Begin(activeDescriptor, next,
                ResolveTransitionOriginDirection(), transitionFloorY, CodeRainEnabled);
            if (started && (activeAdapter is FixedVenueAdapter ||
                (prefab && prefab.TryGetComponent<FixedVenueAdapter>(out _))))
                SetScreenReplacement(true);
            // During a return the live world remains under the mask until it is
            // completely transparent. Enter and cross reveal the real target at once.
            if (!next.isPassthrough || !started) ApplyEnvironmentCore(next, prefab);
            if (!started) FinishSelection();
            return true;
        }

        float ResolveFloorY(GameObject targetPrefab = null)
        {
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            Transform head = rig && rig.centerEyeAnchor ? rig.centerEyeAnchor : (Camera.main ? Camera.main.transform : null);
            Transform trackingSpace = rig ? rig.trackingSpace : null;
            Vector3 headPos = head ? head.position : new Vector3(0f, 1.55f, 0f);
            float floorY = trackingSpace && (headPos.y - trackingSpace.position.y) > 0.65f
                ? trackingSpace.position.y
                : headPos.y - 1.55f;
            if (targetPrefab && targetPrefab.TryGetComponent(out VirtualEnvironmentAdapter targetAdapter) &&
                targetAdapter.MinimumEyeHeight > 0f)
            {
                floorY = Mathf.Min(floorY, headPos.y - targetAdapter.MinimumEyeHeight);
            }
            return floorY;
        }

        Vector3 ResolveTransitionOriginDirection()
        {
            Vector3 eyePos = ResolveEyePosition();
            var screen = Relighted.GetScreenTransform();
            bool screenShown = player && player.HasFrame && !player.IsPanoMode.Value &&
                !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying();
            if (screen && screenShown)
            {
                Vector3 toScreen = screen.position - eyePos;
                if (toScreen.sqrMagnitude > 0.04f)
                    return toScreen.normalized;
            }

            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            Transform head = rig && rig.centerEyeAnchor ? rig.centerEyeAnchor : (Camera.main ? Camera.main.transform : null);
            if (head && head.forward.sqrMagnitude > 1e-4f)
                return head.forward.normalized;
            return Vector3.forward;
        }

        public void SetFilmLinkEnabled(bool enabled, bool persist = true)
        {
            if (filmLinkEnabled == enabled) return;
            filmLinkEnabled = enabled;
            if (persist && !IsPreviewSession())
            {
                PlayerPrefs.SetInt(FilmLinkPrefsKey, enabled ? 1 : 0);
                PlayerPrefs.Save();
            }
            if (!enabled)
                filmSampler?.ReleaseMirror();
            if (activeAdapter)
                activeAdapter.OnFilmLinkChanged(enabled);
            FilmLinkChanged?.Invoke(enabled);
        }

        public bool ReturnToFreeScreen(bool immediate = false, bool persist = true)
        {
            if (!initialized) Initialize();
            if (!IsTargetFixedVenue && !FixedVenueAdapter.IsSeated && !FixedVenueAdapter.Current)
                return false;
            var target = !string.IsNullOrEmpty(lastFreeScreenEnvironmentId)
                ? catalog.FindById(lastFreeScreenEnvironmentId)
                : null;
            if (!target || IsFixedVenueDescriptor(target))
                target = catalog.GetDefaultPassthrough();
            return SelectEnvironment(target.id, immediate, persist);
        }

        public bool ReturnToPassthrough(bool immediate = false, bool persist = true) =>
            SelectEnvironment(VirtualEnvironmentDescriptor.PassthroughId, immediate, persist);

        public void RefreshAnchorToCurrentViewer()
        {
            if (!activeEnvironmentInstance) return;
            PositionEnvironmentUnderViewer(activeEnvironmentInstance.transform, useViewerForward: true);
            if (glassCapture && IsVirtualEnvironmentEffectivelyVisible && !RoomWindowsVisible && activeDescriptor)
                glassCapture.BeginRefresh(ResolveEyePosition());
        }

        void ApplyEnvironmentCore(VirtualEnvironmentDescriptor next, GameObject prefab)
        {
            if (!next.isPassthrough && !prefab)
            {
                Debug.LogError($"[ABPlayerEnv] Missing prefab for '{next.id}'. Keeping '{activeDescriptor.id}'.");
                targetDescriptor = activeDescriptor;
                return;
            }

            // Carry the recentered seat across rooms. Each room owns its screen pose.
            Pose? seat = null;
            if (activeAdapter is FixedVenueAdapter previous && FixedVenueAdapter.IsSeated &&
                prefab && prefab.TryGetComponent<FixedVenueAdapter>(out _))
            {
                previous.SwitchingSeats = true;
                seat = new Pose(previous.transform.position, previous.transform.rotation);
            }
            UnloadActiveInstance();
            activeDescriptor = next;
            hiddenForPano = IsInPanoMode();

            if (next.isPassthrough)
            {
                lastFreeScreenEnvironmentId = VirtualEnvironmentDescriptor.PassthroughId;
                filmSampler?.ReleaseMirror();
                glassCapture?.ReleaseRenderTextures();
                SpatialAudioBridge.ClearEnvironmentReverb();
                Debug.Log($"[ABPlayerEnv] Active: {next.id} (passthrough=True)");
                return;
            }
            if (!prefab.TryGetComponent<FixedVenueAdapter>(out _))
                lastFreeScreenEnvironmentId = next.id;

            if (!next.requiresFilmMirrorTexture) filmSampler?.ReleaseMirror();
            AttachEnvironmentLayerToMainCamera();

            activeEnvironmentInstance = Instantiate(prefab, transform);
            activeEnvironmentInstance.name = "Env_" + next.id;
            if (seat is Pose anchor)
                activeEnvironmentInstance.transform.SetPositionAndRotation(anchor.position, anchor.rotation);
            else
                PositionEnvironmentUnderViewer(activeEnvironmentInstance.transform);

            activeAdapter = activeEnvironmentInstance.GetComponent<VirtualEnvironmentAdapter>();
            if (!activeAdapter)
                activeAdapter = activeEnvironmentInstance.GetComponentInChildren<VirtualEnvironmentAdapter>(true);
            if (!activeAdapter)
                activeAdapter = activeEnvironmentInstance.AddComponent<GenericVirtualEnvironmentAdapter>();

            activeAdapter.NormalizeRenderQueuesAndLayers(EnvironmentRenderLayer);

            var ctx = new EnvironmentEnterContext(next, activeEnvironmentInstance.transform, this);
            activeAdapter.OnEnvironmentEnter(in ctx);
            activeAdapter.OnFilmLinkChanged(filmLinkEnabled);
            Debug.Log($"[ABPlayerEnv] Active: {next.id} (passthrough=False)");

            if (hiddenForPano)
            {
                activeEnvironmentInstance.SetActive(false);
                activeAdapter.OnEnvironmentPausedForPano(true);
            }

            if (next.TryGetReverbProfile(out var reverb))
                SpatialAudioBridge.SetEnvironmentReverb(reverb);
            else
                SpatialAudioBridge.ClearEnvironmentReverb();

            glassSuppressedForWindows = RoomWindowsVisible;
            if (!hiddenForPano && glassCapture && !glassSuppressedForWindows)
                glassCapture.BeginEnvironmentCapture(ResolveEyePosition());
            else if (glassCapture && glassSuppressedForWindows)
                glassCapture.ReleaseRenderTextures();
        }

        void UnloadActiveInstance()
        {
            if (activeAdapter)
            {
                try { activeAdapter.OnEnvironmentExit(); }
                catch (Exception ex) { Debug.LogException(ex); }
                activeAdapter = null;
            }
            if (activeEnvironmentInstance)
            {
                activeEnvironmentInstance.SetActive(false);
                if (Application.isPlaying) Destroy(activeEnvironmentInstance);
                else DestroyImmediate(activeEnvironmentInstance);
                activeEnvironmentInstance = null;
            }
        }

        void Update()
        {
            if (!initialized) return;
            if (!player) player = MyVulkanSurfacePlugin.Instance;
            if (!passthroughRelight && Relighted.Instance)
                passthroughRelight = Relighted.Instance.GetComponentInChildren<PassThroughRelight>(true);

            bool inPano = IsInPanoMode();
            if (inPano != hiddenForPano)
            {
                hiddenForPano = inPano;
                if (inPano && IsTransitioning)
                    SelectEnvironment(targetDescriptor.id, immediate: true, persist: persistOnArrival);

                if (activeEnvironmentInstance)
                    activeEnvironmentInstance.SetActive(!inPano);
                if (activeAdapter)
                    activeAdapter.OnEnvironmentPausedForPano(inPano);

                if (inPano)
                {
                    filmSampler?.ReleaseMirror();
                    glassCapture?.ReleaseRenderTextures();
                }
                else if (IsVirtualEnvironmentEffectivelyVisible && !RoomWindowsVisible && glassCapture && activeDescriptor)
                {
                    glassCapture.BeginEnvironmentCapture(ResolveEyePosition());
                }
            }
        }

        void LateUpdate()
        {
            if (!initialized || hiddenForPano) return;
            bool captureBusy = IsTransitioning && TickTransition();
            if (!IsVirtualEnvironmentEffectivelyVisible || !activeDescriptor) return;

            if (!player) player = MyVulkanSurfacePlugin.Instance;
            if (!passthroughRelight && Relighted.Instance)
                passthroughRelight = Relighted.Instance.GetComponentInChildren<PassThroughRelight>(true);

            var screen = Relighted.GetScreenTransform();
            bool hasVideo = player && player.HasFrame && player.VideoTexture &&
                !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying();
            if (!hasVideo && CatalogHomeView.Instance?.IsPhotoOpen == true)
            {
                screen = FixedVenueAdapter.IsSeated
                    ? FixedVenueAdapter.Screen
                    : CatalogHomeView.Instance.PhotoScreenTransform;
            }

            RenderTexture mirror = null;
            int mirrorWidth = 0;
            float mirrorAverageLod = 0f;

            if (hasVideo && filmLinkEnabled && activeDescriptor.supportsFilmLink && activeDescriptor.requiresFilmMirrorTexture)
            {
                if (filmSampler != null && filmSampler.Sample(player, activeDescriptor.filmMirrorSize))
                {
                    mirror = filmSampler.Texture;
                    mirrorWidth = filmSampler.Width;
                    mirrorAverageLod = filmSampler.AverageLod;
                }
            }
            else if (!filmLinkEnabled || !hasVideo)
            {
                // Keep allocated mirror only while video is actively feeding it? Releasing only on exit avoids churn on seek/pause.
            }

            Color ambient = passthroughRelight ? passthroughRelight.AmbientTint : Color.black;
            float luma = hasVideo && filmLinkEnabled
                ? (passthroughRelight ? passthroughRelight.VideoEnergy : (0.2126f * ambient.r + 0.7152f * ambient.g + 0.0722f * ambient.b))
                : 0f;

            Vector3 center = Vector3.zero;
            Vector3 rightHalf = Vector3.right;
            Vector3 upHalf = Vector3.up;
            if (screen)
            {
                Vector3 lossy = screen.lossyScale;
                center = screen.position;
                rightHalf = screen.right * (lossy.x * 0.5f);
                upHalf = screen.up * (lossy.y * 0.5f);
            }

            var sync = Relighted.GetSyncShaderVariable();
            bool immersiveRelight = Relighted.GetImmersiveRelightMode();
            float relightBlend = sync ? Mathf.Clamp01(sync.CurrentRelightBlend) : (immersiveRelight ? 1f : 0f);
            float envBrightness = Mathf.Clamp01(Relighted.GetExternalIntensity());
            if (!hasVideo && CatalogHomeView.Instance?.IsPhotoOpen == true && !FixedVenueAdapter.IsSeated && sync)
                envBrightness *= Mathf.Lerp(1f, 0.55f, Mathf.Clamp01(sync.CurrentImmersive));

            var frame = new EnvironmentFilmFrame
            {
                HasVideo = hasVideo,
                FilmLinkEnabled = filmLinkEnabled && activeDescriptor.supportsFilmLink,
                FilmMirrorTexture = mirror,
                FilmMirrorWidth = mirrorWidth,
                FilmMirrorAverageLod = mirrorAverageLod,
                ScreenTransform = screen,
                ScreenCenter = center,
                ScreenRightHalf = rightHalf,
                ScreenUpHalf = upHalf,
                AmbientColor = ambient,
                Luminance = luma,
                EnvironmentBrightness = envBrightness,
                ImmersiveRelightEnabled = immersiveRelight,
                ArrivalProgress = transition && transition.Destination == activeDescriptor
                    ? transition.NormalizedProgress : 1f,
                ImmersiveRelightBlend = relightBlend
            };

            if (activeAdapter)
                activeAdapter.OnEnvironmentFrame(in frame);

            // A delayed room scan can swap the dome and passthrough without an environment change.
            bool showingWindows = RoomWindowsVisible;
            if (glassCapture && showingWindows != glassSuppressedForWindows)
            {
                glassSuppressedForWindows = showingWindows;
                if (showingWindows) glassCapture.ReleaseRenderTextures();
                else glassCapture.BeginEnvironmentCapture(ResolveEyePosition());
            }
            if (glassCapture && !captureBusy && !showingWindows)
            {
                var fixedRoom = activeAdapter as FixedVenueAdapter;
                if (fixedRoom && IsTransitioning) return;
                bool hasConsumer = (Time.frameCount - lastGlassConsumerFrame) <= 2;
                bool allowSteady = hasConsumer && !PassthroughFrostedPanel.IsHeadMovingNow();
                bool dynamicLight = hasVideo && filmLinkEnabled && activeDescriptor.supportsFilmLink;
                glassCapture.Tick(ResolveEyePosition(), activeDescriptor.glassExposure, allowSteady, dynamicLight,
                    fixedRoom ? fixedRoom.SteadyExposure : -1f);
            }
        }

        void PositionEnvironmentUnderViewer(Transform envRoot, bool useViewerForward = false)
        {
            if (!envRoot) return;
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            Transform head = rig && rig.centerEyeAnchor ? rig.centerEyeAnchor : (Camera.main ? Camera.main.transform : null);
            Transform trackingSpace = rig ? rig.trackingSpace : null;

            Vector3 headPos = head ? head.position : new Vector3(0f, 1.55f, 0f);
            float floorY = trackingSpace && (headPos.y - trackingSpace.position.y) > 0.65f
                ? trackingSpace.position.y
                : headPos.y - 1.55f;

            Vector3 forward = !useViewerForward && transition && transition.IsTransitioning
                ? ResolveTransitionOriginDirection() : (head ? head.forward : Vector3.forward);
            Vector3 flatForward = Vector3.ProjectOnPlane(forward, Vector3.up);
            if (flatForward.sqrMagnitude < 1e-4f) flatForward = Vector3.forward;
            Quaternion yaw = Quaternion.LookRotation(flatForward.normalized, Vector3.up);

            if (envRoot.TryGetComponent(out FixedVenueAdapter venue)) floorY = headPos.y - FixedVenueAdapter.EyeHeight;
            else if (envRoot.TryGetComponent(out VirtualEnvironmentAdapter envAdapter) && envAdapter.MinimumEyeHeight > 0f)
                floorY = Mathf.Min(floorY, headPos.y - envAdapter.MinimumEyeHeight);
            envRoot.SetPositionAndRotation(new Vector3(headPos.x, floorY, headPos.z), yaw);
            if (venue) venue.AlignControls();
            envRoot.localScale = Vector3.one;
        }

        Vector3 ResolveEyePosition()
        {
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (rig && rig.centerEyeAnchor) return rig.centerEyeAnchor.position;
            return Camera.main ? Camera.main.transform.position : new Vector3(0f, 1.55f, 0f);
        }

        void AttachEnvironmentLayerToMainCamera()
        {
            if (!mainCamera)
            {
                var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
                if (rig && rig.centerEyeAnchor) mainCamera = rig.centerEyeAnchor.GetComponent<Camera>();
                if (!mainCamera) mainCamera = Camera.main;
            }
            if (!mainCamera) return;
            int bit = 1 << EnvironmentRenderLayer;
            if ((mainCamera.cullingMask & bit) == 0)
            {
                mainCamera.cullingMask |= bit;
                mainCameraAddedLayerMask |= bit;
            }
        }

        bool IsInPanoMode() => player && player.IsPanoMode != null && player.IsPanoMode.Value;

        static bool IsPreviewSession()
        {
            var net = PlayerApp.GetNetworkManager();
            return net != null && net.Connections != null && net.Connections.IsPreview;
        }

        void OnDestroy()
        {
            SetScreenReplacement(false);
            UnloadActiveInstance();
            filmSampler?.Dispose();
            filmSampler = null;
            if (mainCamera && mainCameraAddedLayerMask != 0)
            {
                mainCamera.cullingMask &= ~mainCameraAddedLayerMask;
                mainCameraAddedLayerMask = 0;
            }
            if (instance == this)
            {
                SpatialAudioBridge.ClearEnvironmentReverb();
                instance = null;
            }
        }

        /// <summary>
        /// Fallback adapter for purely static virtual environments without film linkage scripts.
        /// </summary>
        sealed class GenericVirtualEnvironmentAdapter : VirtualEnvironmentAdapter { }
    }
}
