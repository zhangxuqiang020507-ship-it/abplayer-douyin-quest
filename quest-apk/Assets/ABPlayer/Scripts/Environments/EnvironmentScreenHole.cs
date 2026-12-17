using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer
{
    /// <summary>
    /// Punches a rounded, softly feathered alpha=0 hole in the eye buffer strictly after
    /// virtual environments (<=2750) and transition dome (2860) when FlatScreenUnderlay
    /// is presenting 2D / native SBS / native OU video inside a virtual environment.
    /// </summary>
    [DefaultExecutionOrder(105)]
    public sealed class EnvironmentScreenHole : MonoBehaviour
    {
        const string HoleShaderResourcePath = "Shaders/ABPlayerEnvironmentScreenHole";
        const float BaseCornerRadiusMetres = 0.08f;
        const float BaseFeatherMetres = 0.068f;
        const float ImmersiveFeatherMetres = 0.095f;
        const float HaloPadRatioOfHeight = 0.90f;

        static readonly int AspectId = Shader.PropertyToID("_ScreenAspect");
        static readonly int QuadScaleId = Shader.PropertyToID("_QuadScale");
        static readonly int CornerId = Shader.PropertyToID("_CornerRNorm");
        static readonly int FeatherId = Shader.PropertyToID("_FeatherWidth");
        static readonly int OutwardPadId = Shader.PropertyToID("_OutwardPad");
        static readonly int AlphaId = Shader.PropertyToID("_HoleAlpha");
        static readonly int FilteredSmooth32TexId = Shader.PropertyToID("_FilteredSmooth32Tex");
        static readonly int GlowStrengthId = Shader.PropertyToID("_GlowStrength");
        static readonly int GlowReachId = Shader.PropertyToID("_GlowReach");
        static readonly int PortalMaskId = Shader.PropertyToID("_PortalMask");
        static readonly int PortalCompId = Shader.PropertyToID("_PortalComp");

        Mesh quadMesh;
        Material holeMaterial, hardMaterial;
        MeshRenderer holeRenderer;
        MyVulkanSurfacePlugin player;

        public bool IsPunchingActive => holeRenderer && holeRenderer.enabled;
        public float CurrentFeatherNorm => !FixedVenueAdapter.IsSeated && holeMaterial ? holeMaterial.GetFloat(FeatherId) : 0f;
        public float CurrentOutwardPadNorm => !FixedVenueAdapter.IsSeated && holeMaterial ? holeMaterial.GetFloat(OutwardPadId) : 0f;
        public float CurrentGlowStrength => !FixedVenueAdapter.IsSeated && holeMaterial ? holeMaterial.GetFloat(GlowStrengthId) : 0f;
        public float CurrentGlowReach => !FixedVenueAdapter.IsSeated && holeMaterial ? holeMaterial.GetFloat(GlowReachId) : 0f;
        public float CurrentPortalMask => holeMaterial ? holeMaterial.GetFloat(PortalMaskId) : 0f;
        public float CurrentPortalComp => holeMaterial ? holeMaterial.GetFloat(PortalCompId) : 0f;
        public static float HaloPadRatio => HaloPadRatioOfHeight;

        public static float ComputeEffectivePadRatio(bool outwardPassEnabled, bool haloPassEnabled, float glowReach)
        {
            if (haloPassEnabled)
                return Mathf.Clamp(glowReach + 0.05f, 0.16f, HaloPadRatioOfHeight);
            if (outwardPassEnabled)
                return 0.16f;
            return 0f;
        }

        internal static void ComputeHoleFeatherMetrics(
            float localScreenHeight, float aspect, float relightBlend, float externalIntensity,
            bool featherEnabled, bool outwardFeatherPreference,
            out float cornerNorm, out float featherNorm, out bool outwardActive)
        {
            float localH = Mathf.Max(0.05f, Mathf.Abs(localScreenHeight));
            float dim = 1f - Mathf.Clamp01(externalIntensity);
            float featherMetres = Mathf.Lerp(BaseFeatherMetres, ImmersiveFeatherMetres,
                Mathf.Clamp01(relightBlend) * Mathf.Lerp(0.45f, 1f, dim));
            outwardActive = featherEnabled && outwardFeatherPreference;
            cornerNorm = !featherEnabled
                ? Mathf.Min(Relighted.CleanCornerMetres / localH, Mathf.Min(0.5f * aspect, 0.5f) * 0.45f)
                : outwardActive
                    ? Mathf.Min(Relighted.OutwardMeanCornerMetres / localH, Mathf.Min(0.5f * aspect, 0.5f) * 0.45f)
                    : Mathf.Min(BaseCornerRadiusMetres / localH, Mathf.Min(0.5f * aspect, 0.5f) * 0.95f);
            featherNorm = !featherEnabled
                ? 0f
                : outwardActive
                    ? (Relighted.OutwardMeanInwardMetres / localH)
                    : (featherMetres / localH);
        }

        internal void Initialize()
        {
            gameObject.layer = 0; // Default layer: visible to main eye camera, invisible to env glass capture (layer 20)
            var shader = Resources.Load<Shader>(HoleShaderResourcePath);
            if (!shader)
            {
                Debug.LogWarning("[ABPlayerEnv] Missing shader Resources/" + HoleShaderResourcePath);
                return;
            }

            quadMesh = new Mesh { name = "ABPlayer Environment Screen Hole", hideFlags = HideFlags.DontSave };
            quadMesh.vertices = new[]
            {
                new Vector3(-0.5f, -0.5f, 0f),
                new Vector3(-0.5f,  0.5f, 0f),
                new Vector3( 0.5f,  0.5f, 0f),
                new Vector3( 0.5f, -0.5f, 0f)
            };
            quadMesh.uv = new[]
            {
                new Vector2(0f, 0f),
                new Vector2(0f, 1f),
                new Vector2(1f, 1f),
                new Vector2(1f, 0f)
            };
            quadMesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            quadMesh.RecalculateBounds();

            var filter = gameObject.AddComponent<MeshFilter>();
            filter.sharedMesh = quadMesh;

            holeMaterial = new Material(shader) { hideFlags = HideFlags.DontSave };
            holeRenderer = gameObject.AddComponent<MeshRenderer>();
            holeRenderer.sharedMaterial = holeMaterial;
            holeRenderer.shadowCastingMode = ShadowCastingMode.Off;
            holeRenderer.receiveShadows = false;
            holeRenderer.lightProbeUsage = LightProbeUsage.Off;
            holeRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            holeRenderer.enabled = false;
        }

        void LateUpdate()
        {
            if (!holeRenderer || !holeMaterial) return;
            if (!player) player = MyVulkanSurfacePlugin.Instance;
            var screen = Relighted.GetScreenTransform();

            bool envBlocksUnderlay = VirtualEnvironmentManager.RequiresUnderlayHolePunch;
            bool flatOverlayShown = player && player.HasFrame && player.FlatOverlayVisible &&
                !player.UsingMeshVideoOutput && !player.IsPanoMode.Value &&
                !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying();

            if (!envBlocksUnderlay || !flatOverlayShown || !screen || VirtualEnvironmentManager.ScreenHiddenForTransition)
            {
                if (holeRenderer.enabled) holeRenderer.enabled = false;
                return;
            }

            Vector3 lossy = screen.lossyScale;
            if (FixedVenueAdapter.IsSeated)
            {
                if (!hardMaterial)
                    hardMaterial = new Material(Resources.Load<Shader>("Shaders/ABPlayerFixedScreenHole")) { hideFlags = HideFlags.DontSave };
                if (holeRenderer.sharedMaterial != hardMaterial) holeRenderer.sharedMaterial = hardMaterial;
                transform.SetPositionAndRotation(screen.position, screen.rotation);
                transform.localScale = lossy;
                hardMaterial.SetFloat(AlphaId, Relighted.GetCurrentFlatVideoVisualAlpha());
                holeRenderer.enabled = true;
                return;
            }
            if (holeRenderer.sharedMaterial != holeMaterial) holeRenderer.sharedMaterial = holeMaterial;
            float w = Mathf.Max(0.05f, Mathf.Abs(lossy.x));
            float h = Mathf.Max(0.05f, Mathf.Abs(lossy.y));
            float aspect = Mathf.Clamp(w / h, 0.2f, 5f);

            var sync = Relighted.GetSyncShaderVariable();
            float relightBlend = sync ? Mathf.Clamp01(sync.CurrentRelightBlend) : (Relighted.GetImmersiveRelightMode() ? 1f : 0f);
            float intensity = Mathf.Clamp01(Relighted.GetExternalIntensity());
            float dim = 1f - intensity;
            float visualAlpha = Relighted.GetCurrentFlatVideoVisualAlpha();

            bool featherEnabled = Relighted.IsVideoFeatherEnabled();
            // Unify both original and outward feather geometry in screen-local scale (matching FlatVideo.frag,
            // SpatialVideoGlowing, and CatalogPhotos) so UIParent's default 0.58 scale or shrinking the screen
            // never inflates normalized corner/feather ratios.
            ComputeHoleFeatherMetrics(
                screen.localScale.y, aspect, relightBlend, intensity,
                featherEnabled, Relighted.GetOutwardFeatherMode(),
                out float cornerNorm, out float effectiveFeatherNorm, out bool outwardMode);

            var envMgr = VirtualEnvironmentManager.Instance;
            bool allowHalo = featherEnabled && envMgr != null && envMgr.FilmLinkEnabled && VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible;
            var filteredTex = Relighted.GetFilteredSmooth32Texture();
            float glowStrength = allowHalo && filteredTex
                ? Mathf.Lerp(0.06f, 0.16f, relightBlend) * Mathf.Lerp(0.75f, 1.10f, dim)
                : 0f;
            float glowReach = Mathf.Lerp(0.34f, 0.54f, relightBlend);
            bool enableOutwardPass = outwardMode && visualAlpha > 0.001f;
            bool enableHaloPass = glowStrength > 0.001f && visualAlpha > 0.001f;

            // Tighten the quad pad to the active shader reach (0 when neither skirt nor halo runs)
            // and skip unused passes so Adreno avoids full-quad transparent overdraw on Pass 1/2/3.
            float pad = h * ComputeEffectivePadRatio(enableOutwardPass, enableHaloPass, glowReach);
            float padScaleX = (w + 2f * pad) / w;
            float padScaleY = (h + 2f * pad) / h;

            Transform tr = transform;
            tr.SetPositionAndRotation(screen.position, screen.rotation);
            tr.localScale = new Vector3(lossy.x * padScaleX, lossy.y * padScaleY, lossy.z);

            holeMaterial.SetShaderPassEnabled("OutwardSkirt", enableOutwardPass);
            holeMaterial.SetShaderPassEnabled("AmbientHalo", enableHaloPass);
            holeMaterial.SetFloat(AspectId, aspect);
            holeMaterial.SetVector(QuadScaleId, new Vector4(padScaleX, padScaleY, 0f, 0f));
            holeMaterial.SetFloat(CornerId, cornerNorm);
            holeMaterial.SetFloat(FeatherId, effectiveFeatherNorm);
            holeMaterial.SetFloat(OutwardPadId, outwardMode ? 1f : 0f);
            holeMaterial.SetFloat(AlphaId, visualAlpha);
            if (filteredTex) holeMaterial.SetTexture(FilteredSmooth32TexId, filteredTex);
            bool roomWindows = VirtualEnvironmentManager.RoomWindowsVisible;
            holeMaterial.SetFloat(GlowStrengthId, glowStrength);
            holeMaterial.SetFloat(GlowReachId, glowReach);
            holeMaterial.SetFloat(PortalMaskId, roomWindows ? 64f : 0f);
            holeMaterial.SetFloat(PortalCompId, (float)(roomWindows ? CompareFunction.Equal : CompareFunction.Always));

            if (!holeRenderer.enabled) holeRenderer.enabled = true;
        }

        void OnDestroy()
        {
            if (hardMaterial)
            {
                if (Application.isPlaying) Destroy(hardMaterial);
                else DestroyImmediate(hardMaterial);
            }
            if (holeMaterial)
            {
                if (Application.isPlaying) Destroy(holeMaterial);
                else DestroyImmediate(holeMaterial);
                holeMaterial = null;
            }
            if (quadMesh)
            {
                if (Application.isPlaying) Destroy(quadMesh);
                else DestroyImmediate(quadMesh);
                quadMesh = null;
            }
        }
    }
}
