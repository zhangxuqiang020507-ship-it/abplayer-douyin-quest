using System;
using System.Collections;
using UnityEngine;
using UnityEngine.XR;

namespace ABPlayer
{
    public class ResolutionManager : UnityEngine.MonoBehaviour
    {
        private const float TargetRefreshHz = 90f;
        private IDisposable _viewSub;
        private Coroutine displaySetup;
        private Camera eye;
        private float playbackNearClip;
        private bool panelMode;
        private OVRManager.FoveatedRenderingLevel priorFoveation;
        private bool priorDynamicFoveation;
        private bool hasPriorFoveation;
        private bool started;

        private void OnEnable()
        {
            VirtualEnvironmentManager.EnvironmentChanged += OnEnvironmentChanged;
            FixedVenueAdapter.SeatChanged += ApplyResolution;
            OVRManager.VrFocusAcquired += ScheduleDisplayTiming;
            OVRManager.HMDMounted += ScheduleDisplayTiming;
            OVRManager.DisplayRefreshRateChanged += OnDisplayRateChanged;
            if (started) SubscribeView();
            ScheduleDisplayTiming();
        }

        private void OnDisable()
        {
            VirtualEnvironmentManager.EnvironmentChanged -= OnEnvironmentChanged;
            FixedVenueAdapter.SeatChanged -= ApplyResolution;
            _viewSub?.Dispose();
            _viewSub = null;
            if (eye && playbackNearClip > 0f) eye.nearClipPlane = playbackNearClip;
            if (hasPriorFoveation && Application.platform == RuntimePlatform.Android && OVRManager.display != null)
            {
                OVRManager.foveatedRenderingLevel = priorFoveation;
                OVRManager.useDynamicFoveatedRendering = priorDynamicFoveation;
                hasPriorFoveation = false;
            }
            OVRManager.VrFocusAcquired -= ScheduleDisplayTiming;
            OVRManager.HMDMounted -= ScheduleDisplayTiming;
            OVRManager.DisplayRefreshRateChanged -= OnDisplayRateChanged;
            if (displaySetup != null) StopCoroutine(displaySetup);
            displaySetup = null;
        }

        private void Start()
        {
            started = true;
            eye = Camera.main;
            if (eye) playbackNearClip = eye.nearClipPlane;
            ApplyFeedMode();
            SubscribeView();
        }

        private void SubscribeView()
        {
            if (_viewSub != null) return;
            var vm = ABPlayer.PlayerApp.GetViewModel();
            if (vm != null)
            {
                _viewSub = vm.CurrentView.ObserveOnCurrentSynchronizationContext().Subscribe(OnViewChanged);
            }
        }

        private void OnDestroy()
        {
            _viewSub?.Dispose();
            _viewSub = null;
        }

        public void OnViewChanged(ABPlayer.ViewModel.PlayerView view)
        {
            if (view == null || !isActiveAndEnabled) return;
            if (view.IsPanelView)
            {
                ApplyPanelMode();
            }
            else
            {
                ApplyFeedMode();
            }
        }

        public void ApplyFeedMode()
        {
            SetViewQuality(false);
        }

        public void ApplyPanelMode()
        {
            SetViewQuality(true);
        }

        private void SetViewQuality(bool panel)
        {
            panelMode = panel;
            if (eye) eye.nearClipPlane = panel ? Mathf.Min(.025f, playbackNearClip) : playbackNearClip;
            ApplyResolution();
            if (Application.platform == RuntimePlatform.Android && OVRManager.display != null) ApplyFoveation();
        }

        // Keep the OpenXR eye swapchain stable at 1.0x across browse and fixed-venue playback.
        // Reallocating 2112x1760 <-> 2304x1972 stalls 8-12 frames while GPU load clamps viewport back to 1.0x.
        private void ApplyResolution()
        {
            if (Application.platform != RuntimePlatform.Android || !isActiveAndEnabled) return;
            var manager = OVRManager.instance;
            if (!manager || !manager.enableDynamicResolution) ApplyGraphicsSettings(1f);
        }

        private void OnEnvironmentChanged(VirtualEnvironmentDescriptor _) => ApplyFoveation();

        // Keep Medium dynamic FFR on stereo eye buffers during 3D virtual environments (video screen & UI
        // live on independent OVROverlay compositor quads unaffected by FFR), and Low dynamic FFR during
        // passthrough video playback.
        private void ApplyFoveation()
        {
            if (Application.platform != RuntimePlatform.Android || OVRManager.display == null || !isActiveAndEnabled) return;
            if (!hasPriorFoveation)
            {
                priorFoveation = OVRManager.foveatedRenderingLevel;
                priorDynamicFoveation = OVRManager.useDynamicFoveatedRendering;
                hasPriorFoveation = true;
            }
            var envMgr = VirtualEnvironmentManager.Instance;
            bool envActiveOrEntering = VirtualEnvironmentManager.IsVirtualEnvironmentSelected ||
                (envMgr && envMgr.TargetDescriptor && !envMgr.TargetDescriptor.isPassthrough);
            // Keep Medium static FFR on stereo eye buffers during 3D virtual environments (video screen & UI
            // live on independent OVROverlay compositor quads unaffected by FFR). Dynamic FFR drops to 0D
            // between bursts and leaves zero headroom for single-frame UI redraws or 4K 3D GL preemptions.
            if (envActiveOrEntering)
            {
                OVRManager.foveatedRenderingLevel = OVRManager.FoveatedRenderingLevel.Medium;
                OVRManager.useDynamicFoveatedRendering = false;
            }
            else if (!panelMode)
            {
                OVRManager.foveatedRenderingLevel = OVRManager.FoveatedRenderingLevel.Low;
                OVRManager.useDynamicFoveatedRendering = true;
            }
            else
            {
                OVRManager.foveatedRenderingLevel = OVRManager.FoveatedRenderingLevel.Off;
                OVRManager.useDynamicFoveatedRendering = false;
            }
        }

        public void ApplyGraphicsSettings(float eyeTextureScale)
        {
            if (Application.platform != RuntimePlatform.Android) return;
            if (!Mathf.Approximately(XRSettings.eyeTextureResolutionScale, eyeTextureScale))
                XRSettings.eyeTextureResolutionScale = eyeTextureScale;
        }

        private void OnDisplayRateChanged(float previous, float current)
        {
            if (Mathf.Abs(current - TargetRefreshHz) > .1f) ScheduleDisplayTiming();
        }

        private void ScheduleDisplayTiming()
        {
            if (Application.platform != RuntimePlatform.Android || displaySetup != null) return;
            displaySetup = StartCoroutine(ApplyDisplayTiming());
        }

        private IEnumerator ApplyDisplayTiming()
        {
            var interval = new WaitForSecondsRealtime(.5f);
            int requests = 0;
            // XR focus can arrive before the OpenXR session exposes its refresh rates.
            while (true)
            {
                yield return interval;
                var display = OVRManager.display;
                if (!OVRManager.hasVrFocus || display == null) continue;
                var available = display.displayFrequenciesAvailable;
                float current = display.displayFrequency;
                if (available.Length == 0 || current <= 0f) continue;
                if (requests == 0)
                {
                    ApplyResolution();
                    ApplyFoveation();
                    var player = MyVulkanSurfacePlugin.Instance;
                    bool boostCpu = player != null &&
                        (player.IsOnDevice3DRequested || player.OnDevice3DOverlayActive || player.OnDevice3DActive);
                    OVRManager.suggestedCpuPerfLevel = boostCpu ? OVRManager.ProcessorPerformanceLevel.Boost :
                        OVRManager.ProcessorPerformanceLevel.SustainedHigh;
                    OVRManager.suggestedGpuPerfLevel = OVRManager.ProcessorPerformanceLevel.SustainedHigh;
                }
                // A new session can briefly report the previous application's refresh rate.
                if (Array.IndexOf(available, TargetRefreshHz) < 0 || requests >= 3 ||
                    (requests > 0 && Mathf.Abs(current - TargetRefreshHz) < .1f))
                {
                    Debug.Log($"[ABPlayerDisplay] OpenXR display {current:F0} Hz after {requests} requests.");
                    break;
                }
                display.displayFrequency = TargetRefreshHz;
                requests++;
            }
            displaySetup = null;
        }
    }
}
