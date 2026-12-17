using System;
using Meta.XR;
using UnityEngine;
using UnityEngine.Android;

namespace ABPlayer
{
    public class PassthroughCameraCaptureManager : MonoBehaviour
    {
        const string CameraPermission = "horizonos.permission.HEADSET_CAMERA";
        const int TargetCameraFramerate = 12;
        const float IdlePauseSeconds = 2.5f;
        const int MaxStartRetries = 3;
        const float RetryDelaySeconds = 2f;
        public static PassthroughCameraCaptureManager Instance { get; private set; }
        public static event Action PermissionChanged;

        static volatile bool requestPending;
        static volatile bool refreshPending;
        static volatile bool lastRequestDenied;

        readonly PassthroughCameraAccess[] eyes = new PassthroughCameraAccess[2];
        bool captureActive;
        float lastDemandAt = -999f;
        int startRetryCount;
        float nextRetryAt;
        public PassthroughCameraAccess Eye(int index) => eyes[index];
        static bool OnQuest => Application.platform == RuntimePlatform.Android;
        public static bool CanUseCameras => OnQuest && PassthroughCameraAccess.IsSupported &&
            Permission.HasUserAuthorizedPermission(CameraPermission);
        public static bool NeedsPermission => OnQuest && PassthroughCameraAccess.IsSupported &&
            !Permission.HasUserAuthorizedPermission(CameraPermission);
        public static bool LastRequestDenied => lastRequestDenied && NeedsPermission;

        void OnEnable()
        {
            Instance = this;
            lastDemandAt = Time.unscaledTime;
            RefreshCaptureState();
        }

        void OnDisable()
        {
            SetCaptureActive(false);
            if (Instance == this) Instance = null;
        }

        void Update()
        {
            if (refreshPending)
            {
                refreshPending = false;
                lastDemandAt = Time.unscaledTime;
                RefreshCaptureState();
                PermissionChanged?.Invoke();
            }
            if (captureActive)
            {
                if (Time.unscaledTime - lastDemandAt > IdlePauseSeconds)
                {
                    SetCaptureActive(false);
                }
                else
                {
                    // Meta SDK TryPlayOrDisable() sets enabled = false only when CameraPlay() fails
                    // (not while awaiting first frame). Check cheap C# flag first to avoid per-frame JNI in CanUseCameras.
                    bool anyDisabled = false;
                    for (int i = 0; i < eyes.Length; i++)
                        if (eyes[i] && !eyes[i].enabled) { anyDisabled = true; break; }
                    if (!anyDisabled)
                    {
                        startRetryCount = 0;
                        nextRetryAt = 0f;
                    }
                    else if (startRetryCount < MaxStartRetries && CanUseCameras)
                    {
                        if (nextRetryAt <= 0f)
                            nextRetryAt = Time.unscaledTime + RetryDelaySeconds;
                        else if (Time.unscaledTime >= nextRetryAt)
                        {
                            startRetryCount++;
                            nextRetryAt = 0f;
                            for (int i = 0; i < eyes.Length; i++)
                                if (eyes[i] && !eyes[i].enabled) eyes[i].enabled = true;
                        }
                    }
                }
            }
        }

        public void MarkCameraNeeded()
        {
            lastDemandAt = Time.unscaledTime;
            if (!captureActive && isActiveAndEnabled && CanUseCameras)
            {
                startRetryCount = 0;
                nextRetryAt = 0f;
                SetCaptureActive(true);
            }
        }

        void OnApplicationFocus(bool focused)
        {
            if (focused && isActiveAndEnabled)
            {
                requestPending = false;
                startRetryCount = 0;
                nextRetryAt = 0f;
                if (CanUseCameras) lastRequestDenied = false;
                RefreshCaptureState();
                PermissionChanged?.Invoke();
            }
        }

        public static void RequestCameraPermission()
        {
            if (!NeedsPermission)
            {
                requestPending = false;
                lastRequestDenied = false;
                if (Instance) Instance.RefreshCaptureState();
                PermissionChanged?.Invoke();
                return;
            }
            if (requestPending) return;
            requestPending = true;
            lastRequestDenied = false;
            var callbacks = new PermissionCallbacks();
            // AndroidJavaProxy callbacks run on Android's UI thread; defer Unity API calls to Update().
            callbacks.PermissionGranted += _ =>
            {
                requestPending = false;
                lastRequestDenied = false;
                refreshPending = true;
            };
            callbacks.PermissionDenied += _ =>
            {
                requestPending = false;
                lastRequestDenied = true;
                refreshPending = true;
            };
            Permission.RequestUserPermission(CameraPermission, callbacks);
        }

        void RefreshCaptureState()
        {
            bool shouldStream = CanUseCameras && (lastDemandAt < 0f || Time.unscaledTime - lastDemandAt <= IdlePauseSeconds);
            SetCaptureActive(shouldStream);
        }

        void SetCaptureActive(bool stream)
        {
            captureActive = stream;
            if (!stream)
            {
                startRetryCount = 0;
                nextRetryAt = 0f;
            }
            for (int i = 0; i < eyes.Length; i++)
            {
                if (stream && !eyes[i])
                {
                    var host = new GameObject(i == 0 ? "Left frosted glass camera" : "Right frosted glass camera");
                    host.SetActive(false);
                    host.transform.SetParent(transform, false);
                    var access = host.AddComponent<PassthroughCameraAccess>();
                    // PassthroughCameraAccess.MaxFramerate checks component .enabled (default true even on inactive GO).
                    access.enabled = false;
                    access.CameraPosition = (PassthroughCameraAccess.CameraPositionType)i;
                    access.RequestedResolution = new Vector2Int(640, 480);
                    access.MaxFramerate = TargetCameraFramerate;
                    access.TargetMaterial = null;
                    access.enabled = true;
                    eyes[i] = access;
                }
                if (eyes[i])
                {
                    if (stream && !eyes[i].enabled) eyes[i].enabled = true;
                    eyes[i].gameObject.SetActive(stream);
                }
            }
        }
    }
}
