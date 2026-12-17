using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer
{
    public class PassThroughRelight : MonoBehaviour
    {
        public float neutralReturnBlendFactor = .02f;
        const int DarkAlbedoLutResolution = 16;
        const float DarkAlbedoMaxValue = 0.58f;
        const float DarkAlbedoGamma = 0.78f;
        const float DarkAlbedoSaturationScale = 0.94f;
        const float LutBlendSpeed = 5.5f;
        internal const float LightingSampleIntervalSeconds = 0.05f;

        OVRPassthroughLayer layer;
        OVRManager ovrManager;
        CustomRenderTexture average;
        MyVulkanSurfacePlugin player;
        OVRPassthroughColorLut darkAlbedoLut;
        Color sample = Color.white, smoothed = Color.white;
        Color ambientTint = Color.white;
        float videoEnergy = 0.5f;
        float currentLutWeight;
        float lastAppliedLutWeight = -1f;
        bool lutChecked, lutSupported, lutActiveOnLayer;
        bool pending, sampled;
        Texture bound, requestedTexture;
        string boundSession, requestedSession;
        int averageSubmittedFrame = -1;
        bool averageInitialized, averageReadbackDirty;
        int lastSampledNativeBuffers = -1;
        int lastSampledStereoLayout = -1;
        long lastSampledDesktopPosMs = long.MinValue;
        float nextDesktopSampleAt;
        int readbackErrorRetries;
        float nextReadbackRetryAt;
        const int MaxReadbackErrorRetries = 5;
        const float FastReadbackRetryDelaySeconds = 0.1f;
        const float SlowReadbackRetryDelaySeconds = 1.0f;

        public static bool ShouldRefreshVideoLighting(
            bool isAndroid,
            bool rtRecreated,
            bool initialized,
            bool textureOrSessionChanged,
            int stereoLayout,
            int lastStereoLayout,
            int nativeBuffers,
            int lastNativeBuffers,
            bool isPlaying,
            long positionMs,
            long lastPositionMs,
            float nowUnscaled,
            float nextDesktopSampleAt)
        {
            if (rtRecreated || !initialized || textureOrSessionChanged || stereoLayout != lastStereoLayout)
                return true;
            if (isAndroid)
                return nativeBuffers != lastNativeBuffers;
            if (!isPlaying)
                return positionMs != lastPositionMs;
            return nowUnscaled >= nextDesktopSampleAt;
        }

        internal Color SmoothedColor => smoothed;
        internal Color AmbientTint => ambientTint;
        internal float VideoEnergy => videoEnergy;
        internal bool UsingDarkAlbedoLut => lutActiveOnLayer && currentLutWeight > 0.002f;
        internal float CurrentLutWeight => currentLutWeight;

        void Start()
        {
            layer = Relighted.GetOVRPassthroughLayer();
            ovrManager = OVRManager.instance ? OVRManager.instance : FindFirstObjectByType<OVRManager>();
            average = Relighted.GetScreenAverageTexture();
            player = FindFirstObjectByType<MyVulkanSurfacePlugin>();
            bool inPano = player && player.IsPanoMode.Value;
            bool inVirtualEnv = VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible;
            if (ovrManager) ovrManager.shouldBoundaryVisibilityBeSuppressed = !inPano && !inVirtualEnv;
            if (!layer) return;
            layer.enabled = true;
            layer.overridePerLayerColorScaleAndOffset = true;
            if (player) layer.hidden = inPano || (inVirtualEnv && !VirtualEnvironmentManager.KeepPassthroughVisible);
        }

        void Update()
        {
            if (!ovrManager) ovrManager = OVRManager.instance;
            if (!player) return;
            bool inPano = player.IsPanoMode.Value;
            bool inVirtualEnv = VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible;
            bool roomVisible = !inPano && (!inVirtualEnv || VirtualEnvironmentManager.KeepPassthroughVisible);
            bool showingRoom = roomVisible && layer && layer.hidden;
            bool suppressBoundary = !inPano && !inVirtualEnv;
            if (ovrManager && ovrManager.shouldBoundaryVisibilityBeSuppressed != suppressBoundary)
                ovrManager.shouldBoundaryVisibilityBeSuppressed = suppressBoundary;
            if (layer && layer.hidden == roomVisible) layer.hidden = !roomVisible;
            if (!roomVisible)
            {
                currentLutWeight = 0f;
                ClearLutFromLayer();
                if (inPano) return;
            }
            if (!average) return;

            Texture source = player.VideoTexture;
            bool playing = source && player.HasFrame && !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying();
            bool sourceChanged = source != bound || boundSession != player.currentTrackedPlaySessionId;
            if (sourceChanged)
            {
                bound = source;
                boundSession = player.currentTrackedPlaySessionId;
                sampled = false;
                averageSubmittedFrame = -1;
                averageInitialized = false;
                averageReadbackDirty = false;
                lastSampledNativeBuffers = -1;
                lastSampledStereoLayout = -1;
                lastSampledDesktopPosMs = long.MinValue;
                nextDesktopSampleAt = 0f;
                readbackErrorRetries = 0;
                nextReadbackRetryAt = 0f;
                if (average.material)
                {
                    average.material.SetTexture("_Tex", source);
                    if (average.material.HasProperty("_SourceIsGamma"))
                        average.material.SetFloat("_SourceIsGamma", Application.platform == RuntimePlatform.Android ? 1f : 0f);
                }
            }
            if (playing && SystemInfo.supportsAsyncGPUReadback && average.material)
            {
                bool rtRecreated = false;
                if (!average.IsCreated())
                {
                    average.Create();
                    rtRecreated = true;
                    averageSubmittedFrame = -1;
                    averageReadbackDirty = false;
                }
                // CustomRenderTexture.Update queues work for the next frame. Read a sample
                // only after a fresh video lighting frame has actually updated on the GPU.
                if (!pending && averageReadbackDirty && averageSubmittedFrame >= 0 &&
                    averageSubmittedFrame != Time.frameCount && Time.unscaledTime >= nextReadbackRetryAt)
                {
                    pending = true;
                    averageReadbackDirty = false;
                    requestedTexture = source;
                    requestedSession = boundSession;
                    AsyncGPUReadback.Request(average, 0, OnReadback);
                }
                bool sourceDirty = ShouldRefreshVideoLighting(
                    Application.platform == RuntimePlatform.Android,
                    rtRecreated,
                    averageInitialized,
                    sourceChanged,
                    player.StereoLayout, lastSampledStereoLayout,
                    player.NativeBuffersThisSelection, lastSampledNativeBuffers,
                    player.IsPlaying.Value, player.PositionMs, lastSampledDesktopPosMs,
                    Time.unscaledTime, nextDesktopSampleAt);
                if (sourceDirty)
                {
                    average.Update();
                    averageSubmittedFrame = Time.frameCount;
                    averageReadbackDirty = true;
                    averageInitialized = true;
                    readbackErrorRetries = 0;
                    nextReadbackRetryAt = 0f;
                    lastSampledNativeBuffers = player.NativeBuffersThisSelection;
                    lastSampledStereoLayout = player.StereoLayout;
                    lastSampledDesktopPosMs = player.PositionMs;
                    nextDesktopSampleAt = Time.unscaledTime + LightingSampleIntervalSeconds;
                }
            }

            bool immersiveRelight = roomVisible && Relighted.GetImmersiveRelightMode();
            float intensity = Mathf.Clamp01(Relighted.GetExternalIntensity());
            float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 20f);

            if (immersiveRelight)
            {
                bool hasLut = EnsureDarkAlbedoLut();
                float dim = 1f - intensity;
                float targetLutWeight = playing && hasLut ? Mathf.Pow(dim, 0.85f) : 0f;
                currentLutWeight = showingRoom ? targetLutWeight : Mathf.MoveTowards(currentLutWeight, targetLutWeight, dt * LutBlendSpeed);
                ApplyLutWeight(currentLutWeight);
            }
            else
            {
                currentLutWeight = 0f;
                ClearLutFromLayer();
            }

            if (!playing)
            {
                var home = CatalogHomeView.Instance;
                var sync = Relighted.GetSyncShaderVariable();
                bool photoVisible = roomVisible && home && home.HasPhotoDisplayed;
                if (photoVisible)
                {
                    float photoImmersive = sync ? Mathf.Clamp01(sync.CurrentImmersive) : 0f;
                    // Monotonic passthrough brightness across the full [0..1] slider range,
                    // with optional immersive dark-backdrop and relight attenuation layered cleanly on top.
                    float baseLevel = PhotoViewerRules.ComputePhotoPassthroughBaseBrightness(intensity, BrightnessController.DEFAULT_BRIGHTNESS);
                    float dimFactor = photoImmersive > 0.002f
                        ? Mathf.Lerp(1.0f, Mathf.Lerp(0.24f, 0.62f, intensity), photoImmersive)
                        : 1.0f;
                    float relightFactor = immersiveRelight ? 0.86f : 1.0f;
                    float targetLevel = Mathf.Clamp(baseLevel * dimFactor * relightFactor, 0.12f, 1.0f);
                    Color photoTint = new Color(targetLevel, targetLevel, targetLevel, 1f);
                    smoothed = showingRoom ? photoTint : Color.Lerp(smoothed, photoTint, targetLevel < 0.995f ? .14f : neutralReturnBlendFactor);
                }
                else
                {
                    smoothed = Color.Lerp(smoothed, Color.white, neutralReturnBlendFactor);
                }
                ambientTint = Color.Lerp(ambientTint, Color.white, neutralReturnBlendFactor);
                videoEnergy = Mathf.Lerp(videoEnergy, 0f, neutralReturnBlendFactor);
            }
            else if (sampled)
            {
                if (inVirtualEnv)
                {
                    // Undo ScreenAverage.shader's ~3x dark boost so virtual environment waves and
                    // film-driven relighting see true dynamic luminance contrast across cuts.
                    Color trueAvg = RecoverTrueAverage(sample);
                    // Preserve the room's mapped brightness throughout the MR blend;
                    // keep the virtual environment's separate unboosted film signal.
                    if (roomVisible)
                    {
                        Color room = immersiveRelight
                            ? MapImmersiveColor(sample, intensity, UsingDarkAlbedoLut, Relighted.HasActiveRoomRelightMesh, out _, out _)
                            : MapColor(sample, intensity);
                        smoothed = showingRoom ? room : Color.Lerp(smoothed, room, .12f);
                    }
                    else smoothed = Color.Lerp(smoothed, sample, .15f);
                    ambientTint = Color.Lerp(ambientTint, trueAvg, .18f);
                    float lum = 0.2126f * trueAvg.r + 0.7152f * trueAvg.g + 0.0722f * trueAvg.b;
                    videoEnergy = Mathf.Lerp(videoEnergy, lum, .22f);
                }
                else if (immersiveRelight)
                {
                    Color target = MapImmersiveColor(sample, intensity, lutSupported && darkAlbedoLut != null && darkAlbedoLut.IsValid,
                        Relighted.HasActiveRoomRelightMesh, out Color pureTint, out float energy);
                    smoothed = Color.Lerp(smoothed, target, .12f);
                    ambientTint = Color.Lerp(ambientTint, pureTint, .12f);
                    videoEnergy = Mathf.Lerp(videoEnergy, energy, .12f);
                }
                else
                {
                    smoothed = Color.Lerp(smoothed, MapColor(sample, intensity), .1f);
                    ambientTint = smoothed;
                    videoEnergy = Mathf.Max(sample.r, Mathf.Max(sample.g, sample.b));
                }
            }
            if (layer && roomVisible)
                layer.colorScale = VirtualEnvironmentManager.RoomWindowsVisible
                    ? new Vector4(smoothed.r * .79f, smoothed.g * .94f, smoothed.b, 1f)
                    : new Vector4(smoothed.r, smoothed.g, smoothed.b, 1f);
        }

        void OnReadback(AsyncGPUReadbackRequest request)
        {
            pending = false;
            if (!this || !isActiveAndEnabled || !player ||
                requestedTexture != player.VideoTexture || requestedSession != player.currentTrackedPlaySessionId) return;
            if (request.hasError)
            {
                ScheduleReadbackRetry();
                return;
            }
            var pixels = request.GetData<Color32>();
            if (pixels.Length == 0)
            {
                ScheduleReadbackRetry();
                return;
            }
            readbackErrorRetries = 0;
            nextReadbackRetryAt = 0f;
            sample = pixels[0];
            sampled = true;
        }

        void ScheduleReadbackRetry()
        {
            float delay = readbackErrorRetries < MaxReadbackErrorRetries
                ? FastReadbackRetryDelaySeconds
                : SlowReadbackRetryDelaySeconds;
            if (readbackErrorRetries < MaxReadbackErrorRetries)
                readbackErrorRetries++;
            averageReadbackDirty = true;
            nextReadbackRetryAt = Time.unscaledTime + delay;
        }

        bool EnsureDarkAlbedoLut()
        {
            if (darkAlbedoLut != null && darkAlbedoLut.IsValid) return true;
            if (lutChecked && !lutSupported) return false;

            if (Application.platform != RuntimePlatform.Android)
            {
                lutChecked = true;
                lutSupported = false;
                return false;
            }

            var caps = OVRManager.GetPassthroughCapabilities();
            if (caps == null)
            {
                // Passthrough runtime may still be initializing; retry on a later frame.
                return false;
            }

            lutChecked = true;
            if (caps.MaxColorLutResolution < DarkAlbedoLutResolution)
            {
                lutSupported = false;
                return false;
            }

            try
            {
                var table = BuildDarkAlbedoLutTable(DarkAlbedoLutResolution);
                darkAlbedoLut = new OVRPassthroughColorLut(table, OVRPassthroughColorLut.ColorChannels.Rgb);
                lutSupported = darkAlbedoLut.IsValid;
                return lutSupported;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PassThroughRelight] Failed to create dark albedo LUT, using colorScale fallback: {ex.Message}");
                lutSupported = false;
                DisposeLut();
                return false;
            }
        }

        public static Color32[] BuildDarkAlbedoLutTable(int resolution)
        {
            var colors = new Color32[resolution * resolution * resolution];
            float invMax = 1f / (resolution - 1);
            for (int b = 0; b < resolution; b++)
            {
                float bf = b * invMax;
                for (int g = 0; g < resolution; g++)
                {
                    float gf = g * invMax;
                    for (int r = 0; r < resolution; r++)
                    {
                        float rf = r * invMax;
                        Color.RGBToHSV(new Color(rf, gf, bf, 1f), out float h, out float s, out float v);
                        // Preserve object hue/albedo while compressing bright room lamps/walls into a soft dark base.
                        float vCompressed = v <= 0f ? 0f : Mathf.Pow(v, DarkAlbedoGamma) * DarkAlbedoMaxValue;
                        float sOut = Mathf.Clamp01(s * DarkAlbedoSaturationScale);
                        Color mapped = Color.HSVToRGB(h, sOut, Mathf.Clamp01(vCompressed), true);
                        int idx = b * resolution * resolution + g * resolution + r;
                        colors[idx] = new Color32(
                            (byte)Mathf.RoundToInt(Mathf.Clamp01(mapped.r) * 255f),
                            (byte)Mathf.RoundToInt(Mathf.Clamp01(mapped.g) * 255f),
                            (byte)Mathf.RoundToInt(Mathf.Clamp01(mapped.b) * 255f),
                            255);
                    }
                }
            }
            return colors;
        }

        void ApplyLutWeight(float weight)
        {
            if (!layer || darkAlbedoLut == null || !darkAlbedoLut.IsValid) return;
            if (weight <= 0.002f)
            {
                ClearLutFromLayer();
                return;
            }
            if (!lutActiveOnLayer || Mathf.Abs(weight - lastAppliedLutWeight) >= 0.004f)
            {
                layer.SetColorLut(darkAlbedoLut, Mathf.Clamp01(weight));
                lutActiveOnLayer = true;
                lastAppliedLutWeight = weight;
            }
        }

        void ClearLutFromLayer()
        {
            if (!lutActiveOnLayer) return;
            if (layer)
            {
                layer.DisableColorMap();
                layer.SetStyleDirty();
            }
            lutActiveOnLayer = false;
            lastAppliedLutWeight = -1f;
        }

        void DisposeLut()
        {
            ClearLutFromLayer();
            if (darkAlbedoLut != null)
            {
                darkAlbedoLut.Dispose();
                darkAlbedoLut = null;
            }
        }

        void OnDisable()
        {
            ClearLutFromLayer();
            averageInitialized = false;
            averageReadbackDirty = false;
            averageSubmittedFrame = -1;
            readbackErrorRetries = 0;
            nextReadbackRetryAt = 0f;
        }
        void OnDestroy() => DisposeLut();

        static float Logistic(float x) => 1f / (1f + Mathf.Exp(-8f * x));

        public static Color MapColor(Color color, float intensity)
        {
            Color.RGBToHSV(color, out float hue, out float saturation, out float value);
            float power = 1.2f + .4f * (Logistic(intensity - .85f) - .00111254f) / -.767412f;
            saturation *= (power + 1f - Mathf.Pow(saturation, power)) / (power + 1f);
            float slope = -8f * (Logistic(intensity - .4f) - .0391657f);
            float shift = Logistic(intensity - .8f) - .0016588f;
            value = 1f / (1f + Mathf.Exp(slope * (value - (.2f - .1f * shift))))
                  - 1f / (1f + Mathf.Exp(slope * (-.2f - shift)));
            return Color.HSVToRGB(hue, saturation, Mathf.Max(0, value), true);
        }

        public static Color RecoverTrueAverage(Color boosted)
        {
            float y = Mathf.Clamp01(Mathf.Max(boosted.r, Mathf.Max(boosted.g, boosted.b)));
            if (y <= 1e-5f) return Color.black;
            // Invert ScreenAverage.shader's y = x * (1 + 2 * (1 - x)^2), strictly increasing on [0, 1].
            float m = y / 3f;
            for (int i = 0; i < 6; i++)
            {
                float d = 1f - m;
                float f = m * (1f + 2f * d * d) - y;
                float df = 1f + 2f * d * d - 4f * m * d;
                m = Mathf.Clamp01(m - f / Mathf.Max(df, 0.1f));
            }
            float dFinal = 1f - m;
            float boost = 1f + 2f * dFinal * dFinal;
            return new Color(
                Mathf.Clamp01(boosted.r / boost),
                Mathf.Clamp01(boosted.g / boost),
                Mathf.Clamp01(boosted.b / boost),
                1f);
        }

        public static Color MapImmersiveColor(Color color, float intensity, bool hasLut, bool hasRoomMesh,
            out Color pureTint, out float energy)
        {
            // Recover true linear screen-average radiance (undoing ScreenAverage.shader's ~3x dark boost)
            // so a pure black frame yields 0 and a small bright title on black adds only its real average light.
            Color trueAvg = RecoverTrueAverage(color);
            float trueLuma = 0.2126f * trueAvg.r + 0.7152f * trueAvg.g + 0.0722f * trueAvg.b;
            float truePeak = Mathf.Max(trueAvg.r, Mathf.Max(trueAvg.g, trueAvg.b));
            // Equal luma/peak weighting keeps red/blue primary scenes illuminating comparably to cyan/white.
            float rawLight = 0.50f * trueLuma + 0.50f * truePeak;
            if (rawLight <= 0.002f) rawLight = 0f;

            // Smooth linear toe near zero (pure black = 0, tiny text on black stays subtle) transitioning
            // into perceptual exposure lift so dim/medium scenes genuinely illuminate the room.
            if (rawLight <= 0f)
            {
                energy = 0f;
            }
            else
            {
                float toe = rawLight / (rawLight + 0.045f);
                float linearPart = rawLight * 2.8f;
                float perceptual = Mathf.Pow(rawLight, 0.62f);
                energy = Mathf.Clamp01(Mathf.Lerp(linearPart, perceptual, toe));
            }

            Color.RGBToHSV(trueAvg, out float hue, out float saturation, out _);
            // Illumination > tinting: cap full-room passthrough chroma so non-dominant channels stay alive
            // and room geometry reads as lit rather than viewed through a saturated color filter.
            float passthroughSat = saturation > 0.001f ? Mathf.Clamp01(Mathf.Pow(saturation, 0.90f) * 0.46f) : 0f;
            // 3D directional room bounce carries richer screen hue onto nearby walls, desk, and ceiling.
            float spatialSat = saturation > 0.001f ? Mathf.Clamp01(Mathf.Pow(saturation, 0.80f) * 0.72f) : 0f;
            pureTint = energy <= 0f ? Color.black : Color.HSVToRGB(hue, spatialSat, energy, true);

            // Slider 0 = room's own white light stripped, illuminated purely by real screen light (black => pure black).
            // Slider 0.5 = half-dimmed room + screen light; Slider 1 = bright room with gentle screen-color overlay.
            float darkGain = hasLut ? (hasRoomMesh ? 0.94f : 0.98f) : (hasRoomMesh ? 0.55f : 0.62f);
            Color darkLit = energy <= 0f
                ? Color.black
                : Color.HSVToRGB(hue, passthroughSat, energy * darkGain, true);
            Color brightOverlay = Color.HSVToRGB(hue, passthroughSat * 0.42f * energy, Mathf.Lerp(0.88f, 1.00f, energy), true);

            float t = Mathf.Pow(Mathf.Clamp01(intensity), 1.35f);
            return Color.Lerp(darkLit, brightOverlay, t);
        }
    }
}
