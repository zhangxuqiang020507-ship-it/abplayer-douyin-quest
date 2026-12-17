using MistMeadowWheat;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Plugin adapter bridging AB Player's ambient color, brightness slider, and immersive
    /// relight state into MistMeadowWheat with zero extra film render-texture copies.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class MistMeadowWheatAdapter : VirtualEnvironmentAdapter
    {
        WheatMeadowController controller;
        static readonly int ArrivalId = Shader.PropertyToID("_WheatArrival");
        bool linkEnabled = true;

        public override float MinimumEyeHeight => 1.58f;

        public override void OnEnvironmentEnter(in EnvironmentEnterContext context)
        {
            controller = GetComponentInChildren<WheatMeadowController>(true);
            if (controller) controller.ResetRuntimeAtmosphere();
        }

        public override void OnFilmLinkChanged(bool enabled)
        {
            linkEnabled = enabled;
            if (!enabled && controller)
            {
                controller.SetScreenTint(Color.white, 0f);
                controller.SetScreenLight(Vector3.zero, Vector3.right, Vector3.up, 0f, null);
            }
        }

        public override void OnEnvironmentPausedForPano(bool paused)
        {
            if (paused && controller)
            {
                controller.SetScreenTint(Color.white, 0f);
                controller.SetScreenLight(Vector3.zero, Vector3.right, Vector3.up, 0f, null);
            }
        }

        public override void OnEnvironmentFrame(in EnvironmentFilmFrame frame)
        {
            Shader.SetGlobalFloat(ArrivalId, frame.ArrivalProgress);
            if (!controller) return;
            float envBright = Mathf.Clamp01(frame.EnvironmentBrightness);
            float relight = frame.ImmersiveRelightBlend;
            bool filmActive = linkEnabled && frame.FilmLinkEnabled && frame.HasVideo;

            float exposure = Mathf.Lerp(0.18f, 1.08f, envBright) * Mathf.Lerp(1f, filmActive ? 0.56f : 0.80f, relight);
            controller.SetRuntimeExposure(exposure);

            if (!filmActive)
            {
                controller.SetScreenTint(Color.white, 0f);
                controller.SetScreenLight(Vector3.zero, Vector3.right, Vector3.up, 0f, null);
                return;
            }

            float tintWeight = Mathf.Lerp(0.24f, 0.82f, relight);
            controller.SetScreenTint(frame.AmbientColor, tintWeight);
            float screenLightStrength = Mathf.Lerp(0.45f, 1.45f, relight) * Mathf.Lerp(0.65f, 1.25f, 1f - envBright);
            controller.SetScreenLight(frame.ScreenCenter, frame.ScreenRightHalf, frame.ScreenUpHalf,
                screenLightStrength, Relighted.GetFilteredSmooth32Texture());
        }

        public override void OnEnvironmentExit()
        {
            Shader.SetGlobalFloat(ArrivalId, 0f);
            if (controller) controller.ResetRuntimeAtmosphere();
        }
    }
}
