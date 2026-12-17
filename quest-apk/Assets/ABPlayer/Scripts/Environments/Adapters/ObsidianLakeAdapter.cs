using ObsidianLake;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Plugin adapter bridging AB Player's shared EnvironmentFilmFrame to ObsidianLake's
    /// aurora sky hue rotation and glossy obsidian lake water reflections.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class ObsidianLakeAdapter : VirtualEnvironmentAdapter
    {
        [SerializeField, Range(0f, 2f)] float filmBrightness = 1.05f;
        [SerializeField, Range(0f, 1f)] float baseHalo = 0.35f;

        static readonly int ScreenTexId = Shader.PropertyToID("_LakeScreenTex");
        static readonly int CenterId = Shader.PropertyToID("_LakeScreenCenter");
        static readonly int RightId = Shader.PropertyToID("_LakeScreenRight");
        static readonly int UpId = Shader.PropertyToID("_LakeScreenUp");
        static readonly int ParamsId = Shader.PropertyToID("_LakeScreenParams");
        static readonly int ArrivalId = Shader.PropertyToID("_LakeArrival");

        LakeSky lakeSky;
        bool linkEnabled = true;

        public override void OnEnvironmentEnter(in EnvironmentEnterContext context)
        {
            lakeSky = GetComponentInChildren<LakeSky>(true);
            ClearFilmGlobals();
        }

        public override void OnFilmLinkChanged(bool enabled)
        {
            linkEnabled = enabled;
            if (!enabled) ClearFilmGlobals();
        }

        public override void OnEnvironmentPausedForPano(bool paused)
        {
            if (paused) ClearFilmGlobals();
        }

        public override void OnEnvironmentFrame(in EnvironmentFilmFrame frame)
        {
            Shader.SetGlobalFloat(ArrivalId, frame.ArrivalProgress);
            float envBright = Mathf.Clamp01(frame.EnvironmentBrightness);
            float relight = frame.ImmersiveRelightBlend;
            bool filmActive = linkEnabled && frame.FilmLinkEnabled && frame.HasVideo && frame.FilmMirrorTexture != null;

            float auroraScale = Mathf.Lerp(0.26f, 1.40f, envBright) * Mathf.Lerp(1f, filmActive ? 0.62f : 0.84f, relight);
            float auroraFilmTint = filmActive ? Mathf.Lerp(0.42f, 0.88f, relight) : 0f;

            if (!filmActive)
            {
                ClearFilmGlobals();
                if (lakeSky)
                {
                    lakeSky.SetHeadMoving(PassthroughFrostedPanel.IsHeadMovingNow());
                    lakeSky.SetRuntimeAtmosphere(auroraScale, 0f);
                }
                return;
            }

            float effectiveFilmBrightness = filmBrightness * Mathf.Lerp(1.0f, 1.75f, relight);
            float effectiveHalo = Mathf.Lerp(baseHalo, Mathf.Min(0.65f, baseHalo + 0.24f), relight);
            Vector4 centre = new Vector4(frame.ScreenCenter.x, frame.ScreenCenter.y, frame.ScreenCenter.z, 1f);
            Shader.SetGlobalTexture(ScreenTexId, frame.FilmMirrorTexture);
            Shader.SetGlobalVector(CenterId, centre);
            Shader.SetGlobalVector(RightId, frame.ScreenRightHalf);
            Shader.SetGlobalVector(UpId, frame.ScreenUpHalf);
            Shader.SetGlobalVector(ParamsId, new Vector4(
                effectiveFilmBrightness,
                frame.FilmMirrorAverageLod,
                effectiveHalo,
                Mathf.Max(16, frame.FilmMirrorWidth)));

            if (lakeSky)
            {
                lakeSky.SetHeadMoving(PassthroughFrostedPanel.IsHeadMovingNow());
                lakeSky.SetRuntimeAtmosphere(auroraScale, auroraFilmTint);
            }
        }

        public override void OnEnvironmentExit()
        {
            Shader.SetGlobalFloat(ArrivalId, 0f);
            ClearFilmGlobals();
            if (lakeSky) lakeSky.ResetRuntimeAtmosphere();
        }

        void ClearFilmGlobals()
        {
            Shader.SetGlobalVector(CenterId, Vector4.zero);
        }
    }
}
