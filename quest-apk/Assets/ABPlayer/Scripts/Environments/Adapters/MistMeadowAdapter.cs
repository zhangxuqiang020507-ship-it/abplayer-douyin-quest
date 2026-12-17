using MistMeadow;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Plugin adapter bridging AB Player's ambient color, brightness slider, and immersive
    /// relight state into MistMeadow with zero extra film render-texture copies.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class MistMeadowAdapter : VirtualEnvironmentAdapter
    {
        MeadowFogSettings fogSettings;
        static readonly int ArrivalId = Shader.PropertyToID("_MeadowArrivalMist");
        bool linkEnabled = true;

        public override float MinimumEyeHeight => 1.52f;

        public override void OnEnvironmentEnter(in EnvironmentEnterContext context)
        {
            fogSettings = GetComponentInChildren<MeadowFogSettings>(true);
            if (fogSettings) fogSettings.ResetRuntimeAtmosphere();
        }

        public override void OnFilmLinkChanged(bool enabled)
        {
            linkEnabled = enabled;
            if (!enabled && fogSettings)
            {
                fogSettings.SetRuntimeAtmosphere(fogSettings.EffectiveExposure, Color.black, 0f);
                fogSettings.SetScreenLight(Vector3.zero, Vector3.right, Vector3.up, 0f, null);
            }
        }

        public override void OnEnvironmentPausedForPano(bool paused)
        {
            if (paused && fogSettings)
            {
                fogSettings.SetRuntimeAtmosphere(fogSettings.EffectiveExposure, Color.black, 0f);
                fogSettings.SetScreenLight(Vector3.zero, Vector3.right, Vector3.up, 0f, null);
            }
        }

        public override void OnEnvironmentFrame(in EnvironmentFilmFrame frame)
        {
            float p = frame.ArrivalProgress;
            float mist = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0f, .26f, p)) *
                Mathf.SmoothStep(1f, 0f, Mathf.InverseLerp(.26f, .98f, p));
            Shader.SetGlobalFloat(ArrivalId, mist);
            if (!fogSettings) return;
            float envBright = Mathf.Clamp01(frame.EnvironmentBrightness);
            float relight = frame.ImmersiveRelightBlend;
            bool filmActive = linkEnabled && frame.FilmLinkEnabled && frame.HasVideo;

            float exposure = Mathf.Lerp(0.18f, 1.08f, envBright) * Mathf.Lerp(1f, filmActive ? 0.56f : 0.80f, relight);
            Color linearTint = filmActive ? frame.AmbientColor.linear : Color.black;
            float tintWeight = filmActive ? Mathf.Lerp(0.22f, 0.78f, relight) : 0f;
            fogSettings.SetRuntimeAtmosphere(exposure, linearTint, tintWeight);
            float screenLightStrength = filmActive
                ? Mathf.Lerp(0.45f, 1.45f, relight) * Mathf.Lerp(0.65f, 1.25f, 1f - envBright)
                : 0f;
            fogSettings.SetScreenLight(frame.ScreenCenter, frame.ScreenRightHalf, frame.ScreenUpHalf,
                screenLightStrength, Relighted.GetFilteredSmooth32Texture());
        }

        public override void OnEnvironmentExit()
        {
            Shader.SetGlobalFloat(ArrivalId, 0f);
            if (fogSettings) fogSettings.ResetRuntimeAtmosphere();
        }
    }
}
