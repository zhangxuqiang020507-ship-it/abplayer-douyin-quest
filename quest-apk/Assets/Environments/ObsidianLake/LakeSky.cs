using UnityEngine;

namespace ObsidianLake
{
    // Owns the aurora sky texture shared by the sky dome and the lake reflections.
    // Runs after VirtualEnvironmentManager.LateUpdate (order 85) so head-motion deferral
    // uses the current frame's movement state before triggering periodic aurora blits.
    [ExecuteAlways, DisallowMultipleComponent, DefaultExecutionOrder(90)]
    public sealed class LakeSky : MonoBehaviour
    {
        [SerializeField] Material auroraPass;
        [SerializeField, Range(0f, 3f)] float auroraBrightness = 1f;
        [SerializeField, Range(0f, 1f), Tooltip("How far the aurora colour leans toward the film's average colour.")]
        float filmTint = 0.45f;
        [SerializeField, Tooltip("Degrees per minute the aurora turns around the zenith.")]
        float auroraTurn = 6f;
        [SerializeField, Tooltip("Degrees per minute the stars and Milky Way turn around the pole.")]
        float starTurn = 2f;
        [SerializeField, Range(8f, 60f), Tooltip("Aurora texture refreshes per second. The lake ripples still move every frame.")]
        float refreshRate = 12f;

        const int Width = 512, Height = 128;
        static readonly Vector3 Pole = new Vector3(0f, Mathf.Sin(50f * Mathf.Deg2Rad), -Mathf.Cos(50f * Mathf.Deg2Rad));
        static readonly int SkyTex = Shader.PropertyToID("_LakeSkyTex");
        static readonly int LakeTime = Shader.PropertyToID("_LakeTime");
        static readonly int Celestial = Shader.PropertyToID("_LakeCelestial");
        static readonly int Brightness = Shader.PropertyToID("_AuroraBrightness");
        static readonly int FilmTint = Shader.PropertyToID("_AuroraFilmTint");
        static readonly int AuroraAngle = Shader.PropertyToID("_AuroraAngle");
        static readonly int AuroraClock = Shader.PropertyToID("_AuroraClock");

        RenderTexture sky;
        Material pass;
        float clock, sinceRefresh;
        float runtimeBrightnessScale = 1f;
        float runtimeFilmTint = -1f;
        bool hasRuntimeAtmosphereRender;
        bool deferPeriodicRefresh;

        public float EffectiveAuroraBrightness => auroraBrightness * runtimeBrightnessScale;

        public void SetHeadMoving(bool moving) => deferPeriodicRefresh = moving;

        float EffectiveRefreshRate()
        {
            float rate = Application.platform == RuntimePlatform.Android
                ? Mathf.Min(refreshRate, 12f)
                : refreshRate;
            return Mathf.Max(rate, 1f);
        }

        float CurrentRefreshInterval()
        {
            float interval = 1f / EffectiveRefreshRate();
            // Defer periodic aurora blits briefly (up to 4x interval ~= 0.33s, <0.03 deg drift)
            // during active head translation so lateral movement stays free of blit spikes.
            return deferPeriodicRefresh ? interval * 4f : interval;
        }

        public void SetRuntimeAtmosphere(float brightnessScale, float filmTintOverride)
        {
            float nextScale = Mathf.Clamp(brightnessScale, 0.1f, 1.8f);
            float nextTint = filmTintOverride < 0f ? -1f : Mathf.Clamp01(filmTintOverride);
            bool changed = Mathf.Abs(nextScale - runtimeBrightnessScale) > 0.015f ||
                           Mathf.Abs(nextTint - runtimeFilmTint) > 0.015f;
            runtimeBrightnessScale = nextScale;
            runtimeFilmTint = nextTint;
            if (!changed || !isActiveAndEnabled) return;
            // Sync immediately on EditMode, cold start, or the first runtime atmosphere push after OnEnable
            // (so the opening frame never flashes default 1.0 brightness); throttle subsequent smooth fades
            // to the strict CurrentRefreshInterval() cadence.
            if (!Application.isPlaying || !sky || !hasRuntimeAtmosphereRender || sinceRefresh >= CurrentRefreshInterval())
            {
                hasRuntimeAtmosphereRender = true;
                Render(clock);
            }
        }

        public void ResetRuntimeAtmosphere()
        {
            runtimeBrightnessScale = 1f;
            runtimeFilmTint = -1f;
            hasRuntimeAtmosphereRender = false;
            deferPeriodicRefresh = false;
        }

        void OnEnable()
        {
            hasRuntimeAtmosphereRender = false;
            Render(clock);
        }

        void OnDisable()
        {
            ResetRuntimeAtmosphere();
            Shader.SetGlobalTexture(SkyTex, Texture2D.blackTexture);
            if (sky) { sky.Release(); DestroyImmediate(sky); }
            if (pass) DestroyImmediate(pass);
        }

        void Update()
        {
            if (!Application.isPlaying) return;
            clock += Time.deltaTime;
            sinceRefresh += Time.deltaTime;
            Shader.SetGlobalFloat(LakeTime, clock);
        }

        void LateUpdate()
        {
            if (!Application.isPlaying) return;
            if (sinceRefresh >= CurrentRefreshInterval())
                Render(clock);
        }

        public void Render(float time)
        {
            if (!auroraPass) return;
            if (!sky)
            {
                var format = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf)
                    ? RenderTextureFormat.ARGBHalf : RenderTextureFormat.ARGB32;
                sky = new RenderTexture(Width, Height, 0, format, RenderTextureReadWrite.Linear)
                {
                    name = "Obsidian Lake sky", useMipMap = true, autoGenerateMips = true,
                    wrapModeU = TextureWrapMode.Repeat, wrapModeV = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Trilinear, hideFlags = HideFlags.DontSave,
                };
                sky.Create();
            }
            // A private copy keeps per-frame values out of the material asset.
            if (!pass) pass = new Material(auroraPass) { hideFlags = HideFlags.DontSave };
            clock = time;
            sinceRefresh = 0f;
            Shader.SetGlobalFloat(LakeTime, time);
            Shader.SetGlobalMatrix(Celestial, Matrix4x4.Rotate(Quaternion.AngleAxis(-time * starTurn / 60f, Pole)));
            pass.SetFloat(Brightness, auroraBrightness * runtimeBrightnessScale);
            pass.SetFloat(FilmTint, runtimeFilmTint >= 0f ? runtimeFilmTint : filmTint);
            pass.SetFloat(AuroraAngle, time * auroraTurn / 60f * Mathf.Deg2Rad);
            pass.SetFloat(AuroraClock, time);
            Graphics.Blit(Texture2D.blackTexture, sky, pass);
            Shader.SetGlobalTexture(SkyTex, sky);
        }

#if UNITY_EDITOR
        void OnValidate()
        {
            UnityEditor.EditorApplication.delayCall -= Refresh;
            UnityEditor.EditorApplication.delayCall += Refresh;
        }

        void Refresh()
        {
            if (this && isActiveAndEnabled) Render(clock);
        }
#endif
    }
}
