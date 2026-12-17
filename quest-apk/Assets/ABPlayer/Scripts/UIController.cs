using System;
using Oculus.Interaction;
using UnityEngine;

namespace ABPlayer
{
    public class UIController : MonoBehaviour
    {
        public MyVulkanSurfacePlugin myVulkanSurfacePlugin;
        public Transform LeftTabPanelTransform, SizeControllerTransform, LeftSizeControllerTransform;
        public Transform TopbarTransform, PositionControllerTransform;
        public bool isFirstVideoLoaded;
        public RayInteractor leftRayInteractor, rightRayInteractor;

        [NonSerialized] public bool isImmersiveUIMode;
        public event Action OnControllerPositionsUpdated;
        static UIController instance;
        IDisposable viewSubscription, feedSubscription, aspectSubscription;
        ABPlayer.Interaction.InputDetector detector;
        Transform[] chrome;
        PositionController positionController;
        SizeController[] sizeControllers;
        CanvasGroup[] groups;
        RayInteractable[][] surfaces;
        Vector3[] standard;
        readonly Tween fade = new();
        bool inFeed, photoViewing, pressedOnUI, pressedOnScreen, suppressNextPinchClick;
        bool settingsOverlay, restoreChrome;
        bool screenSwipeTracking, screenSwipeHasStartLocal, swipeHasStartWorldHand, swipeWasArmed;
        Vector2 screenSwipeStartLocal, screenSwipeHandDelta;
        Vector3 swipeStartWorldHand;
        Vector3 swipePlaneOrigin, swipePlaneRight, swipePlaneUp, swipePlaneNormal;
        Vector2 swipePlaneScale = Vector2.one;
        int screenSwipePreviewDir, screenSwipePreloadDir;
        bool hasRestScreenPose, swipeTiltActive;
        Vector3 restScreenLocalPos;
        Quaternion restScreenLocalRot = Quaternion.identity;
        Transform cachedFlatPreset, cachedGlowMesh;
        Vector3 restFlatLocalPos, restGlowLocalPos, flatWorldRelPos, glowWorldRelPos;
        Quaternion restFlatLocalRot = Quaternion.identity, restGlowLocalRot = Quaternion.identity;
        Quaternion flatWorldRelRot = Quaternion.identity, glowWorldRelRot = Quaternion.identity;
        Vector3 swipeTargetPos, currentTiltPos;
        Quaternion swipeTargetRot = Quaternion.identity, currentTiltRot = Quaternion.identity;
        float swipeTargetAlpha = 1f, currentTiltAlpha = 1f;
        const float ScreenSwipeLocalThreshold = 0.14f;
        const float ScreenSwipeVertLocalThreshold = 0.125f;
        const float ScreenSwipeHandThreshold = 0.10f;
        const float ScreenSwipePreloadRatio = 0.35f;
        TopBarPanelView topBar;
        RayInteractable topbarHoverSurface;
        readonly Tween topbarFade = new();
        readonly System.Collections.Generic.Dictionary<CanvasGroup, Tween> handleFades = new();
        public bool ChromeVisible { get; private set; } = true;
        public float ChromeAlpha { get; private set; } = 1f;
        public bool IsPhotoViewing => photoViewing;
        bool InMediaView => inFeed || photoViewing;
        public Vector3 CurrentSwipeTiltOffset => currentTiltPos;
        public Quaternion CurrentSwipeTiltRotation => currentTiltRot;
        internal bool IsTrackingScreenSwipe => screenSwipeTracking;

        public static UIController GetInstance() => instance ? instance : FindFirstObjectByType<UIController>(FindObjectsInactive.Include);
        public void NotifyControllerPositionsUpdated() => OnControllerPositionsUpdated?.Invoke();

        void Awake()
        {
            instance = this;
            positionController = FindFirstObjectByType<PositionController>(FindObjectsInactive.Include);
            sizeControllers = FindObjectsByType<SizeController>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            if (!myVulkanSurfacePlugin) myVulkanSurfacePlugin = FindFirstObjectByType<MyVulkanSurfacePlugin>(FindObjectsInactive.Include);
            chrome = new[] { LeftTabPanelTransform, SizeControllerTransform, LeftSizeControllerTransform, TopbarTransform, PositionControllerTransform };
            topbarHoverSurface = TopbarTransform ? TopbarTransform.GetComponent<RayInteractable>() : null;
            standard = new Vector3[chrome.Length];
            groups = new CanvasGroup[chrome.Length];
            surfaces = new RayInteractable[chrome.Length][];
            for (int i = 0; i < chrome.Length; i++)
            {
                if (!chrome[i]) continue;
                standard[i] = chrome[i].localPosition;
                groups[i] = chrome[i].GetComponent<CanvasGroup>();
                if (groups[i] && (chrome[i] == SizeControllerTransform || chrome[i] == LeftSizeControllerTransform || chrome[i] == PositionControllerTransform))
                    handleFades[groups[i]] = new Tween();
                surfaces[i] = Array.FindAll(chrome[i].GetComponentsInChildren<RayInteractable>(true), ray => ray.enabled);
            }
        }

        void Start()
        {
            detector = ABPlayer.Interaction.CommonData.GetInputDetector();
            if (detector)
            {
                detector.OnPinchStart.AddListener(RememberTarget);
                detector.OnDragged.AddListener(OnPinchDragged);
                detector.OnPinchEnd.AddListener(OnPinchEnd);
                detector.OnPinchClick.AddListener(OnPinchClick);
                detector.OnControllerAButtonPressed.AddListener(OnControllerClick);
                detector.GestureCancelled += CancelScreenSwipe;
            }
            viewSubscription = PlayerApp.GetViewModel()?.CurrentView.Subscribe(OnViewChanged);
            feedSubscription = PlayerApp.GetAppModel()?.CurrentFeed.Subscribe(OnFeedUpdated);
            if (myVulkanSurfacePlugin) aspectSubscription = myVulkanSurfacePlugin.AspectRatio.Subscribe(ApplyAspect);
            EnvironmentDockButton.EnsureCreated(this);
        }

        void OnDestroy()
        {
            ResetTiltImmediate();
            viewSubscription?.Dispose();
            feedSubscription?.Dispose();
            aspectSubscription?.Dispose();
            if (detector)
            {
                detector.OnPinchStart.RemoveListener(RememberTarget);
                detector.OnDragged.RemoveListener(OnPinchDragged);
                detector.OnPinchEnd.RemoveListener(OnPinchEnd);
                detector.OnPinchClick.RemoveListener(OnPinchClick);
                detector.OnControllerAButtonPressed.RemoveListener(OnControllerClick);
                detector.GestureCancelled -= CancelScreenSwipe;
            }
            if (instance == this) instance = null;
        }

        public void OnViewChanged(ViewModel.PlayerView view)
        {
            if (view == null) return;
            inFeed = view.IsFeedStream;
            if (inFeed) photoViewing = false;
            FixedVenueAdapter.OnFeed(inFeed);
            if (inFeed)
            {
                if (myVulkanSurfacePlugin) ApplyAspect(myVulkanSurfacePlugin.AspectRatio.Value);
            }
            else if (!photoViewing)
            {
                CancelScreenSwipe();
                ResetTiltImmediate();
                isImmersiveUIMode = false;
                for (int i = 0; i < chrome.Length; ++i)
                    if (chrome[i] && (chrome[i]!=TopbarTransform || !CatalogHomeView.Instance)) chrome[i].localPosition = standard[i];
                NotifyControllerPositionsUpdated();
            }
            ShowChrome(!InMediaView || !isImmersiveUIMode, 0f);
        }

        internal void SetPhotoViewing(bool active, float aspect = 0f)
        {
            if (photoViewing == active)
            {
                if (active && aspect > 0f) ApplyPhotoAspect(aspect);
                return;
            }
            CancelScreenSwipe();
            ResetTiltImmediate();
            hasRestScreenPose = false;
            photoViewing = active;
            FixedVenueAdapter.OnPhoto(active);
            if (active)
            {
                isImmersiveUIMode = false;
                if (aspect > 0f) ApplyPhotoAspect(aspect);
                ShowChrome(true, 0f);
            }
            else if (!inFeed)
            {
                isImmersiveUIMode = false;
                for (int i = 0; i < chrome.Length; ++i)
                    if (chrome[i] && (chrome[i] != TopbarTransform || !CatalogHomeView.Instance)) chrome[i].localPosition = standard[i];
                NotifyControllerPositionsUpdated();
                ShowChrome(true, 0f);
            }
        }

        internal void OnPhotoSwitched()
        {
            if (!photoViewing) return;
            CancelScreenSwipe();
            ResetTiltImmediate();
            hasRestScreenPose = false;
        }

        internal void ApplyPhotoAspect(float aspect)
        {
            if (!photoViewing || !float.IsFinite(aspect) || aspect <= 0f) return;
            FixedVenueAdapter.Fit(aspect);
            PhotoViewerRules.ComputePhotoDisplaySize(aspect, out float w, out float h);
            CatalogHomeView.Instance?.ApplyPhotoScreenScale(w, h);
            PhotoViewerRules.ComputePhotoHandleHalfExtents(w, h, out float handleHalfW, out float handleHalfH);
            SetXY(SizeControllerTransform, handleHalfW - PhotoViewerRules.HandleCornerInsetX, -handleHalfH - .031f);
            SetXY(LeftSizeControllerTransform, -handleHalfW + PhotoViewerRules.HandleCornerInsetX, -handleHalfH - .031f);
            var presentation = CatalogHomeView.Instance?.Presentation;
            float barH = FixedVenueAdapter.IsSeated ? 1.08f : h;
            if (presentation) presentation.SetPhotoHeight(barH);
            else SetXY(TopbarTransform, standard[3].x, .5f * barH + .265f);
            SetXY(PositionControllerTransform, 0, -handleHalfH - .06f);
            NotifyControllerPositionsUpdated();
        }

        public void OnFeedUpdated(Models.Feed feed)
        {
            if (isImmersiveUIMode) ExitImmersiveUIMode();
        }

        internal void RefreshTopbarSurfaces()
        {
            if (chrome == null || surfaces == null || chrome.Length <= 3 || !chrome[3]) return;
            surfaces[3] = Array.FindAll(chrome[3].GetComponentsInChildren<RayInteractable>(true), ray => ray.enabled);
        }

        void ApplyAspect(float aspect)
        {
            if (!inFeed || !float.IsFinite(aspect) || aspect <= 0f) return;
            // Keep the floating screen ready when returning to a free environment.
            var screen = Relighted.Instance ? Relighted.Instance.screenTransform : null;
            FixedVenueAdapter.Fit(aspect);
            if (!screen) return;
            float ratio = Mathf.Clamp(aspect, .2f, 5f);
            float h = 2.232f / (1f + .6f * ratio), w = ratio * h;
            screen.localScale = new Vector3(w, h, screen.localScale.z);
            SetXY(SizeControllerTransform, .5f * w - .05f, -.5f * h - .031f);
            SetXY(LeftSizeControllerTransform, -.5f * w + .05f, -.5f * h - .031f);
            var presentation=CatalogHomeView.Instance?.Presentation;
            if (FixedVenueAdapter.IsSeated) h = 1.08f;
            if(presentation) presentation.SetVideoHeight(h);
            else SetXY(TopbarTransform, standard[3].x, .5f*h+.265f);
            SetXY(PositionControllerTransform, 0, -.5f * h - .06f);
            myVulkanSurfacePlugin.HandleScreenTransformUpdated();
            NotifyControllerPositionsUpdated();
        }

        static void SetXY(Transform target, float x, float y)
        {
            if (target) target.localPosition = new Vector3(x, y, target.localPosition.z);
        }

        public bool PointingAtUI()
        {
            static bool OnUI(RayInteractor ray) => ray && ray.isActiveAndEnabled && ray.HasCandidate;
            var common = ABPlayer.Interaction.CommonData.Instance;
            return OnUI(leftRayInteractor) || OnUI(rightRayInteractor) ||
                   (common && (OnUI(common.leftHandRayInteractor) || OnUI(common.rightHandRayInteractor)));
        }

        Transform ResolveActiveMediaScreen()
        {
            if (photoViewing)
                return FixedVenueAdapter.IsSeated ? FixedVenueAdapter.Screen : CatalogHomeView.Instance?.PhotoScreenTransform;
            return Relighted.GetScreenTransform();
        }

        public bool PointingAtScreen(RayInteractor preferredRay = null)
        {
            var screen = ResolveActiveMediaScreen();
            if (!screen || !screen.gameObject.activeInHierarchy) return false;
            if (preferredRay && preferredRay.isActiveAndEnabled) return RayHitsScreen(preferredRay.Ray, screen);
            var common = ABPlayer.Interaction.CommonData.Instance;
            if (rightRayInteractor && rightRayInteractor.isActiveAndEnabled && RayHitsScreen(rightRayInteractor.Ray, screen)) return true;
            if (leftRayInteractor && leftRayInteractor.isActiveAndEnabled && RayHitsScreen(leftRayInteractor.Ray, screen)) return true;
            if (common && common.rightHandRayInteractor && common.rightHandRayInteractor.isActiveAndEnabled && RayHitsScreen(common.rightHandRayInteractor.Ray, screen)) return true;
            if (common && common.leftHandRayInteractor && common.leftHandRayInteractor.isActiveAndEnabled && RayHitsScreen(common.leftHandRayInteractor.Ray, screen)) return true;
            return false;
        }

        public static bool RayHitsScreen(Ray ray, Transform screen)
        {
            return TryProjectRayOnScreenPlane(ray, screen, out Vector2 local) &&
                   Mathf.Abs(local.x) <= 0.5f && Mathf.Abs(local.y) <= 0.5f;
        }

        static bool TryProjectRayOnScreenPlane(Ray ray, Transform screen, out Vector2 localXY)
        {
            localXY = Vector2.zero;
            if (!screen) return false;
            Vector3 dir = ray.direction;
            if (dir.sqrMagnitude < 1e-6f) return false;
            Vector3 normal = screen.forward;
            float denom = Vector3.Dot(dir, normal);
            if (Mathf.Abs(denom) < 1e-4f) return false;
            float t = Vector3.Dot(screen.position - ray.origin, normal) / denom;
            if (t <= 0.05f || t > 25f) return false;
            Vector3 local = screen.InverseTransformPoint(ray.origin + dir * t);
            localXY = new Vector2(local.x, local.y);
            return true;
        }

        internal void ResetForVenue()
        {
            CancelScreenSwipe();
            ResetTiltImmediate();
            hasRestScreenPose = false;
            if (photoViewing)
                ApplyPhotoAspect(CatalogHomeView.Instance ? CatalogHomeView.Instance.PhotoAspect : 16f / 9f);
            else if (myVulkanSurfacePlugin)
                ApplyAspect(myVulkanSurfacePlugin.AspectRatio.Value);
            if (!FixedVenueAdapter.IsSeated) RestoreFreeScreenHandles();
        }

        void RestoreFreeScreenHandles()
        {
            if (positionController) positionController.ResetAfterVenueExit();
            if (sizeControllers != null)
            {
                for (int i = 0; i < sizeControllers.Length; i++)
                    if (sizeControllers[i]) sizeControllers[i].ResetAfterVenueExit();
            }
            if (groups == null || surfaces == null || chrome == null) return;
            for (int i = 0; i < groups.Length; i++)
            {
                if (!groups[i] || !handleFades.ContainsKey(groups[i])) continue;
                bool visible = !settingsOverlay && ChromeVisible;
                groups[i].blocksRaycasts = groups[i].interactable = visible;
                FadeHandle(groups[i], visible, 0f);
                if (surfaces[i] != null)
                {
                    foreach (var ray in surfaces[i])
                        if (ray) ray.enabled = !settingsOverlay && (visible || ray.transform == chrome[i]);
                }
            }
        }

        internal bool UsingPlaybackTools => settingsOverlay || (topBar && (topBar.Adjusting ||
            (topBar.videoProgressController && topBar.videoProgressController.isDraggingSlider))) ||
            CatalogHomeView.Instance?.Drawer?.IsOpen == true || EnvironmentDockButton.Instance?.IsPopupOpen == true;

        bool CanRunScreenSwipe()
        {
            if (settingsOverlay) return false;
            if (ABPlayer.Interaction.CommonData.IsPanelGrabActive) return false;
            if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            if (topBar && topBar.Adjusting) return false;
            if (CatalogHomeView.Instance?.Drawer?.IsOpen == true) return false;
            if (EnvironmentDockButton.Instance?.IsPopupOpen == true) return false;
            if (photoViewing)
                return CatalogHomeView.Instance?.IsPhotoOpen == true;
            if (FixedVenueAdapter.IsSeated) return false;
            if (!inFeed || !myVulkanSurfacePlugin || !myVulkanSurfacePlugin.HasFrame || myVulkanSurfacePlugin.IsPanoMode.Value)
                return false;
            if (topBar && topBar.videoProgressController && topBar.videoProgressController.isDraggingSlider) return false;
            return true;
        }

        void CaptureRestPoseIfNeeded(Transform screen)
        {
            if (!screen) return;
            if (photoViewing && FixedVenueAdapter.IsSeated) return;
            if (!hasRestScreenPose)
            {
                restScreenLocalPos = screen.localPosition;
                restScreenLocalRot = screen.localRotation;
                hasRestScreenPose = true;
            }
            if (photoViewing) return;
            var flatTr = myVulkanSurfacePlugin && myVulkanSurfacePlugin.flatOverlayPreset
                ? myVulkanSurfacePlugin.flatOverlayPreset.transform
                : null;
            if (flatTr && flatTr != screen && !flatTr.IsChildOf(screen) && cachedFlatPreset != flatTr)
            {
                cachedFlatPreset = flatTr;
                restFlatLocalPos = flatTr.localPosition;
                restFlatLocalRot = flatTr.localRotation;
                Transform sp = screen.parent;
                Vector3 restWorldPos = sp ? sp.TransformPoint(restScreenLocalPos) : restScreenLocalPos;
                Quaternion restWorldRot = sp ? sp.rotation * restScreenLocalRot : restScreenLocalRot;
                flatWorldRelPos = Quaternion.Inverse(restWorldRot) * (flatTr.position - restWorldPos);
                flatWorldRelRot = Quaternion.Inverse(restWorldRot) * flatTr.rotation;
            }
            var glowTr = Relighted.Instance ? Relighted.Instance.glowingMesh : null;
            if (glowTr && glowTr != screen && !glowTr.IsChildOf(screen) && cachedGlowMesh != glowTr)
            {
                cachedGlowMesh = glowTr;
                restGlowLocalPos = glowTr.localPosition;
                restGlowLocalRot = glowTr.localRotation;
                Transform sp = screen.parent;
                Vector3 restWorldPos = sp ? sp.TransformPoint(restScreenLocalPos) : restScreenLocalPos;
                Quaternion restWorldRot = sp ? sp.rotation * restScreenLocalRot : restScreenLocalRot;
                glowWorldRelPos = Quaternion.Inverse(restWorldRot) * (glowTr.position - restWorldPos);
                glowWorldRelRot = Quaternion.Inverse(restWorldRot) * glowTr.rotation;
            }
        }

        void ApplyTiltPose()
        {
            var screen = photoViewing
                ? CatalogHomeView.Instance?.PhotoScreenTransform
                : (Relighted.Instance ? Relighted.Instance.screenTransform : null);
            if (!screen || !hasRestScreenPose) return;
            Quaternion deltaParentRot = restScreenLocalRot * currentTiltRot * Quaternion.Inverse(restScreenLocalRot);
            Vector3 deltaParentPos = restScreenLocalRot * currentTiltPos;
            screen.localPosition = restScreenLocalPos + deltaParentPos;
            screen.localRotation = restScreenLocalRot * currentTiltRot;

            if (!photoViewing)
            {
                if (cachedFlatPreset)
                {
                    if (cachedFlatPreset.parent == screen.parent)
                    {
                        cachedFlatPreset.localPosition = restScreenLocalPos + deltaParentPos + deltaParentRot * (restFlatLocalPos - restScreenLocalPos);
                        cachedFlatPreset.localRotation = deltaParentRot * restFlatLocalRot;
                    }
                    else
                    {
                        cachedFlatPreset.SetPositionAndRotation(screen.position + screen.rotation * flatWorldRelPos, screen.rotation * flatWorldRelRot);
                    }
                }
                if (cachedGlowMesh)
                {
                    if (cachedGlowMesh.parent == screen.parent)
                    {
                        cachedGlowMesh.localPosition = restScreenLocalPos + deltaParentPos + deltaParentRot * (restGlowLocalPos - restScreenLocalPos);
                        cachedGlowMesh.localRotation = deltaParentRot * restGlowLocalRot;
                    }
                    else
                    {
                        cachedGlowMesh.SetPositionAndRotation(screen.position + screen.rotation * glowWorldRelPos, screen.rotation * glowWorldRelRot);
                    }
                }
            }
            Relighted.SetSwipeTiltVisualAlpha(currentTiltAlpha);
            if (photoViewing) CatalogHomeView.Instance?.SyncPhotoVisualAlphaNow();
        }

        void ResetTiltImmediate()
        {
            swipeTargetPos = currentTiltPos = Vector3.zero;
            swipeTargetRot = currentTiltRot = Quaternion.identity;
            swipeTargetAlpha = currentTiltAlpha = 1f;
            // Always restore shared swipe visual alpha even if the photo screen was already cleared/destroyed.
            Relighted.SetSwipeTiltVisualAlpha(1f);
            if (photoViewing) CatalogHomeView.Instance?.SyncPhotoVisualAlphaNow();
            if (hasRestScreenPose) ApplyTiltPose();
            swipeTiltActive = false;
        }

        void Update()
        {
            if (!screenSwipeTracking && !swipeTiltActive) return;
            if (!screenSwipeTracking)
            {
                swipeTargetPos = Vector3.zero;
                swipeTargetRot = Quaternion.identity;
                swipeTargetAlpha = 1f;
            }
            float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 20f);
            float rate = screenSwipeTracking ? 26f : 18f;
            float t = 1f - Mathf.Exp(-rate * dt);
            currentTiltPos = Vector3.Lerp(currentTiltPos, swipeTargetPos, t);
            currentTiltRot = Quaternion.Slerp(currentTiltRot, swipeTargetRot, t);
            currentTiltAlpha = Mathf.Lerp(currentTiltAlpha, swipeTargetAlpha, t);

            if (!screenSwipeTracking &&
                currentTiltPos.sqrMagnitude < 1e-6f &&
                Quaternion.Angle(currentTiltRot, Quaternion.identity) < 0.05f &&
                Mathf.Abs(currentTiltAlpha - 1f) < 0.001f)
            {
                ResetTiltImmediate();
                return;
            }
            ApplyTiltPose();
        }

        bool TryProjectRayOnLockedSwipePlane(Ray ray, out Vector2 normLocalXY)
        {
            normLocalXY = Vector2.zero;
            Vector3 dir = ray.direction;
            if (dir.sqrMagnitude < 1e-6f) return false;
            float denom = Vector3.Dot(dir, swipePlaneNormal);
            if (Mathf.Abs(denom) < 1e-4f) return false;
            float t = Vector3.Dot(swipePlaneOrigin - ray.origin, swipePlaneNormal) / denom;
            if (t <= 0.05f || t > 25f) return false;
            Vector3 offset = (ray.origin + dir * t) - swipePlaneOrigin;
            normLocalXY = new Vector2(
                Vector3.Dot(offset, swipePlaneRight) / Mathf.Max(0.2f, swipePlaneScale.x),
                Vector3.Dot(offset, swipePlaneUp) / Mathf.Max(0.2f, swipePlaneScale.y));
            return true;
        }

        void CancelScreenSwipe()
        {
            screenSwipeTracking = false;
            screenSwipeHasStartLocal = false;
            swipeHasStartWorldHand = false;
            swipeWasArmed = false;
            screenSwipePreviewDir = 0;
            screenSwipePreloadDir = 0;
            screenSwipeHandDelta = Vector2.zero;
            swipeTargetPos = Vector3.zero;
            swipeTargetRot = Quaternion.identity;
            swipeTargetAlpha = 1f;
        }

        void RememberTarget()
        {
            suppressNextPinchClick = false;
            CancelScreenSwipe();
            pressedOnUI = PointingAtUI();
            var activeRay = detector ? detector.ActiveGestureRay : null;
            pressedOnScreen = !pressedOnUI && PointingAtScreen(activeRay);
            if (!pressedOnScreen || !CanRunScreenSwipe()) return;
            var screen = ResolveActiveMediaScreen();
            if (!screen) return;

            CaptureRestPoseIfNeeded(screen);
            if (photoViewing && FixedVenueAdapter.IsSeated)
            {
                swipePlaneOrigin = screen.position;
                Quaternion worldRot = screen.rotation;
                swipePlaneRight = worldRot * Vector3.right;
                swipePlaneUp = worldRot * Vector3.up;
                swipePlaneNormal = worldRot * Vector3.forward;
            }
            else
            {
                Transform parent = screen.parent;
                swipePlaneOrigin = parent ? parent.TransformPoint(restScreenLocalPos) : restScreenLocalPos;
                Quaternion restWorldRot = parent ? parent.rotation * restScreenLocalRot : restScreenLocalRot;
                swipePlaneRight = restWorldRot * Vector3.right;
                swipePlaneUp = restWorldRot * Vector3.up;
                swipePlaneNormal = restWorldRot * Vector3.forward;
            }
            swipePlaneScale = new Vector2(
                Mathf.Max(0.2f, Mathf.Abs(screen.lossyScale.x)),
                Mathf.Max(0.2f, Mathf.Abs(screen.lossyScale.y)));

            if (detector && detector.HasActiveGestureWorldPosition)
            {
                swipeHasStartWorldHand = true;
                swipeStartWorldHand = detector.ActiveGestureWorldPosition;
            }

            screenSwipeTracking = true;
            if (activeRay && activeRay.isActiveAndEnabled && TryProjectRayOnLockedSwipePlane(activeRay.Ray, out Vector2 startLocal))
            {
                screenSwipeStartLocal = startLocal;
                screenSwipeHasStartLocal = true;
            }
        }

        Vector2 ResolveSwipeHandPlaneDelta(Vector2 fallbackDelta)
        {
            if (swipeHasStartWorldHand && detector && detector.HasActiveGestureWorldPosition)
            {
                Vector3 worldDelta = detector.ActiveGestureWorldPosition - swipeStartWorldHand;
                return new Vector2(
                    Vector3.Dot(worldDelta, swipePlaneRight),
                    Vector3.Dot(worldDelta, swipePlaneUp));
            }
            return fallbackDelta;
        }

        void EvaluateScreenSwipeState(
            Vector2 handPlaneDelta,
            out Vector2 normXY,
            out int candidateDir,
            out float dominantMag,
            out bool preloadReady,
            out bool commitReady,
            out bool returnedToCenter)
        {
            bool hasScreenDelta = false;
            Vector2 screenDelta = Vector2.zero;
            var activeRay = detector ? detector.ActiveGestureRay : null;
            if (screenSwipeHasStartLocal && activeRay && activeRay.isActiveAndEnabled &&
                TryProjectRayOnLockedSwipePlane(activeRay.Ray, out Vector2 curLocal))
            {
                screenDelta = curLocal - screenSwipeStartLocal;
                hasScreenDelta = true;
            }

            float handNormX = handPlaneDelta.x / ScreenSwipeHandThreshold;
            float handNormY = handPlaneDelta.y / ScreenSwipeHandThreshold;
            float scrNormX = hasScreenDelta ? screenDelta.x / ScreenSwipeLocalThreshold : 0f;
            float scrNormY = hasScreenDelta ? screenDelta.y / ScreenSwipeVertLocalThreshold : 0f;

            float nx = hasScreenDelta && Mathf.Abs(scrNormX) >= Mathf.Abs(handNormX) ? scrNormX : handNormX;
            float ny = hasScreenDelta && Mathf.Abs(scrNormY) >= Mathf.Abs(handNormY) ? scrNormY : handNormY;
            normXY = new Vector2(nx, ny);

            float absX = Mathf.Abs(nx), absY = Mathf.Abs(ny);
            bool horiz = absX >= absY;
            dominantMag = horiz ? absX : absY;
            float orthoMag = horiz ? absY : absX;

            // Page-flip intuition: drag Left (nx < 0) or Up (ny > 0) = Next (+1); drag Right (nx > 0) or Down (ny < 0) = Previous (-1).
            if (dominantMag < 0.04f)
                candidateDir = 0;
            else if (horiz)
                candidateDir = nx < 0f ? 1 : -1;
            else
                candidateDir = ny > 0f ? 1 : -1;

            bool axisClear = dominantMag >= orthoMag * 1.18f;
            preloadReady = candidateDir != 0 && dominantMag >= ScreenSwipePreloadRatio && dominantMag >= orthoMag * 1.12f;
            commitReady = candidateDir != 0 && dominantMag >= 1.0f && axisClear;
            returnedToCenter = dominantMag < 0.30f;
        }

        void UpdateSwipeTiltTarget(Vector2 normXY, float dominantMag, bool hasAdjacentTarget)
        {
            // Keep seated fixed-venue screens stationary while preserving swipe recognition & haptics.
            if (FixedVenueAdapter.IsSeated) return;
            float stiffness = hasAdjacentTarget ? 1f : 0.28f;
            float effX = (normXY.x / (1f + 0.45f * Mathf.Abs(normXY.x))) * stiffness;
            float effY = (normXY.y / (1f + 0.45f * Mathf.Abs(normXY.y))) * stiffness;
            float effMag = Mathf.Clamp01(Mathf.Max(Mathf.Abs(effX), Mathf.Abs(effY)));

            swipeTargetPos = new Vector3(effX * 0.13f, effY * 0.105f, effMag * 0.085f);
            // Leading edge recedes into +Z depth across all 4 swipe directions.
            swipeTargetRot = Quaternion.Euler(effY * 12.5f, -effX * 14.5f, -effX * 2.0f);
            swipeTargetAlpha = Mathf.Lerp(1f, hasAdjacentTarget ? 0.72f : 0.88f, Mathf.Clamp01(dominantMag * 0.85f));
            swipeTiltActive = true;
        }

        void OnPinchDragged(Vector2 handStep)
        {
            if (!screenSwipeTracking) return;
            if (!CanRunScreenSwipe())
            {
                if (!photoViewing) PlayerApp.GetVideoPlayerManager()?.CancelAdjacentSwipePreview();
                CancelScreenSwipe();
                return;
            }
            screenSwipeHandDelta += handStep;
            Vector2 handPlaneDelta = ResolveSwipeHandPlaneDelta(screenSwipeHandDelta);
            EvaluateScreenSwipeState(
                handPlaneDelta,
                out Vector2 normXY,
                out int candidateDir,
                out float dominantMag,
                out bool preloadReady,
                out bool commitReady,
                out bool returnedToCenter);

            var vpm = photoViewing ? null : PlayerApp.GetVideoPlayerManager();
            var home = photoViewing ? CatalogHomeView.Instance : null;
            CatalogMedia previewTarget = null;
            string boundaryHint = null;
            bool hasTarget = candidateDir != 0 && (photoViewing
                ? (home != null && home.TryPeekAdjacentPhoto(candidateDir, out previewTarget, out boundaryHint))
                : (vpm != null && vpm.TryPeekAdjacentTarget(candidateDir, out previewTarget, out boundaryHint)));

            UpdateSwipeTiltTarget(normXY, dominantMag, hasTarget);

            if (preloadReady && candidateDir != screenSwipePreloadDir)
            {
                screenSwipePreloadDir = candidateDir;
                swipeWasArmed = true;
                if (hasTarget)
                {
                    if (photoViewing) home.PreloadAdjacentPhoto(candidateDir);
                    else vpm.PreloadAdjacentMedia(candidateDir);
                    ShowScreenSwipePreview(candidateDir, committed: false, previewTarget, boundaryHint);
                }
            }

            if (commitReady && candidateDir != screenSwipePreviewDir)
            {
                screenSwipePreviewDir = candidateDir;
                swipeWasArmed = true;
                Haptics.Tick();
                ShowScreenSwipePreview(candidateDir, committed: true, previewTarget, boundaryHint);
            }
            else if (!commitReady && screenSwipePreviewDir != 0 && dominantMag < 0.72f)
            {
                screenSwipePreviewDir = 0;
                if (!returnedToCenter && hasTarget)
                    ShowScreenSwipePreview(candidateDir, committed: false, previewTarget, boundaryHint);
            }

            if (returnedToCenter && (screenSwipePreloadDir != 0 || screenSwipePreviewDir != 0))
            {
                screenSwipePreviewDir = 0;
                screenSwipePreloadDir = 0;
                if (!photoViewing) vpm?.CancelAdjacentSwipePreview();
                topBar?.ShowFeedback(photoViewing ? "已取消切张" : "已取消切集", 0.9f);
            }
        }

        static string FormatSwipeTitle(CatalogMedia media)
        {
            string t = (media?.Title ?? "").Trim();
            if (string.IsNullOrEmpty(t)) return "";
            return t.Length > 18 ? t.Substring(0, 18) + "…" : t;
        }

        void ShowScreenSwipePreview(int dir, bool committed, CatalogMedia previewTarget, string boundaryHint)
        {
            if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            if (!topBar) return;
            if (previewTarget == null)
            {
                if (!string.IsNullOrEmpty(boundaryHint))
                    topBar.ShowFeedback(boundaryHint, 1.2f);
                return;
            }
            string shortTitle = FormatSwipeTitle(previewTarget);
            if (committed)
            {
                string action = photoViewing
                    ? (dir > 0 ? "松手切换下一张" : "松手切换上一张")
                    : (dir > 0 ? "松手切换下一部" : "松手切换上一部");
                topBar.ShowFeedback(string.IsNullOrEmpty(shortTitle) ? action : $"{action}：{shortTitle}", 1.35f);
            }
            else
            {
                string action = photoViewing
                    ? (dir > 0 ? "继续拖切换下一张" : "继续拖回看上一张")
                    : (dir > 0 ? "继续拖切换下一部" : "继续拖回看上一部");
                topBar.ShowFeedback(string.IsNullOrEmpty(shortTitle) ? action : $"{action}：{shortTitle}", 1.15f);
            }
        }

        void OnPinchEnd(Vector2 totalHandDelta)
        {
            if (!screenSwipeTracking) return;
            int dir = screenSwipePreviewDir;
            bool valid = CanRunScreenSwipe();
            if (valid)
            {
                Vector2 handPlaneDelta = ResolveSwipeHandPlaneDelta(totalHandDelta);
                EvaluateScreenSwipeState(
                    handPlaneDelta,
                    out _,
                    out int cand,
                    out float dominantMag,
                    out _,
                    out bool commitReady,
                    out bool returnedToCenter);
                dir = PhotoViewerRules.ResolveSwipeReleaseDirection(
                    screenSwipePreviewDir, cand, dominantMag, commitReady, returnedToCenter);
            }
            else
            {
                dir = 0;
            }
            bool inPhoto = photoViewing;
            CancelScreenSwipe();
            if (valid && dir != 0)
            {
                // Suppress any follow-up OnPinchClick from the same short wrist-flick release.
                suppressNextPinchClick = true;
                if (inPhoto) CatalogHomeView.Instance?.SwitchAdjacentPhoto(dir);
                else PlayerApp.GetVideoPlayerManager()?.SwitchAdjacentMedia(dir);
                return;
            }
            if (!inPhoto)
                PlayerApp.GetVideoPlayerManager()?.CancelAdjacentSwipePreview();
        }

        void OnPinchClick()
        {
            if (suppressNextPinchClick)
            {
                suppressNextPinchClick = false;
                return;
            }
            if (settingsOverlay || pressedOnUI) return;
            if (ABPlayer.Interaction.CommonData.IsPanelGrabActive || PointingAtUI())
                return;
            if (photoViewing)
            {
                if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
                if (topBar && topBar.CloseAdjustment()) return;
                ToggleImmersiveUIMode();
                return;
            }
            if (!inFeed || !myVulkanSurfacePlugin || myVulkanSurfacePlugin.IsPanoMode.Value)
                return;
            if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            if (topBar && topBar.CloseAdjustment()) return;
            if (!myVulkanSurfacePlugin.HasFrame) return;
            if (pressedOnScreen && PointingAtScreen(detector ? detector.ActiveGestureRay : null))
            {
                var vpm = PlayerApp.GetVideoPlayerManager();
                if (vpm != null) vpm.TogglePlayPause();
                else myVulkanSurfacePlugin.TogglePlayPause();
                Haptics.Click();
                return;
            }
            ToggleImmersiveUIMode();
        }

        void OnControllerClick()
        {
            if (settingsOverlay) return;
            if (ABPlayer.Interaction.CommonData.IsPanelGrabActive || PointingAtUI())
                return;
            if (photoViewing)
            {
                if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
                if (topBar && topBar.CloseAdjustment()) return;
                ToggleImmersiveUIMode();
                return;
            }
            if (!inFeed || !myVulkanSurfacePlugin || myVulkanSurfacePlugin.IsPanoMode.Value)
                return;
            if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            if (topBar && topBar.CloseAdjustment()) return;
            if (myVulkanSurfacePlugin.HasFrame) ToggleImmersiveUIMode();
        }

        public void EnterImmersiveUIMode()
        {
            if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            topBar?.CloseAllAdjustments();
            EnvironmentDockButton.Instance?.ClosePopup();
            isImmersiveUIMode = true;
            ShowChrome(false, .3f);
        }
        public void ExitImmersiveUIMode() { isImmersiveUIMode = false; ShowChrome(true, .3f); }
        public void ToggleImmersiveUIMode() { if (isImmersiveUIMode) ExitImmersiveUIMode(); else EnterImmersiveUIMode(); }

        public void PeekTopbar(bool show)
        {
            if (settingsOverlay || !InMediaView || !isImmersiveUIMode || !groups[3]) return;
            if (!show) topBar?.videoProgressController?.CancelSliderInteraction();
            var bar = groups[3];
            bar.blocksRaycasts = bar.interactable = show;
            foreach (var ray in surfaces[3]) ray.enabled = show || ray == topbarHoverSurface;
            float start = bar.alpha;
            topbarFade.Play(this, .15f, t => bar.alpha = Mathf.Lerp(start, show ? 1f : 0f, t));
        }

        internal void SetSettingsOverlay(bool open)
        {
            if (settingsOverlay == open) return;
            settingsOverlay = open;
            EnvironmentDockButton.Instance?.ClosePopup();
            if (open)
            {
                restoreChrome = ChromeVisible;
                CancelScreenSwipe();
                topBar?.CloseAllAdjustments();
            }
            ShowChrome(!open && restoreChrome, 0f);
        }

        public void ShowChrome(bool visible, float duration)
        {
            visible &= !settingsOverlay;
            ChromeVisible = visible;
            if (!visible) topBar?.videoProgressController?.CancelSliderInteraction();
            topbarFade.Stop(this);
            for (int i = 0; i < groups.Length; i++)
            {
                if (!groups[i]) continue;
                bool hideLeftRailForPhoto = photoViewing && chrome[i] == LeftTabPanelTransform;
                bool itemVisible = visible && !hideLeftRailForPhoto;
                groups[i].blocksRaycasts = groups[i].interactable = itemVisible;
                bool handle = handleFades.ContainsKey(groups[i]);
                if (handle) FadeHandle(groups[i], itemVisible || (positionController && positionController.IsHoveredHandle(groups[i])), duration);
                foreach (var ray in surfaces[i])
                    ray.enabled = !settingsOverlay && !hideLeftRailForPhoto && (itemVisible || (handle && ray.transform == chrome[i]) ||
                        (InMediaView && isImmersiveUIMode && ray == topbarHoverSurface));
            }
            float from = ChromeAlpha;
            float target = visible ? 1f : 0f;
            var groupStarts = new float[groups.Length];
            var groupTargets = new float[groups.Length];
            for (int i = 0; i < groups.Length; i++)
            {
                groupStarts[i] = groups[i] ? groups[i].alpha : from;
                groupTargets[i] = (photoViewing && chrome[i] == LeftTabPanelTransform) ? 0f : target;
            }
            // Drive TopBar alpha exclusively through topbarFade so PeekTopbar never races with ShowChrome fade.
            if (groups.Length > 3 && groups[3])
            {
                float barStart = groups[3].alpha;
                topbarFade.Play(this, duration, t => groups[3].alpha = Mathf.Lerp(barStart, target, t));
            }
            fade.Play(this, duration, t =>
            {
                ChromeAlpha = Mathf.Lerp(from, target, t);
                for (int i = 0; i < groups.Length; i++)
                {
                    if (i != 3 && groups[i] && !handleFades.ContainsKey(groups[i]))
                        groups[i].alpha = Mathf.Lerp(groupStarts[i], groupTargets[i], t);
                }
            });
        }

        internal void FadeHandle(CanvasGroup group, bool show, float duration = .15f)
        {
            if (!group || !handleFades.TryGetValue(group, out var tween)) return;
            float start = group.alpha;
            float target = show ? 1f : 0f;
            if (Mathf.Abs(start - target) <= 1e-4f)
            {
                tween.Stop(this);
                return;
            }
            float dur = PassthroughFrostedPanel.IsHeadMovingNow() ? 0f : duration;
            tween.Play(this, dur, t => group.alpha = Mathf.Lerp(start, target, t));
        }

        internal void RefreshHiddenHandles()
        {
            if (ChromeVisible || !positionController) return;
            foreach (var pair in handleFades)
                FadeHandle(pair.Key, positionController.IsHoveredHandle(pair.Key));
        }
    }
}
