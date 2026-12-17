using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer
{
    public class LightController : MonoBehaviour
    {
        const int RoomWindowGlowQueue = 2885;
        static readonly int GlowSrcBlendId = Shader.PropertyToID("_GlowSrcBlend");
        static readonly int GlowDstBlendId = Shader.PropertyToID("_GlowDstBlend");
        static readonly int GlowZWriteId = Shader.PropertyToID("_GlowZWrite");
        static readonly int PortalMaskId = Shader.PropertyToID("_PortalMask");
        static readonly int PortalCompId = Shader.PropertyToID("_PortalComp");

        public float fixedHorizontalDisparityAdjustment;
        public UnityEngine.Light directionalLight;

        Relighted scene;
        MeshRenderer screen;
        MeshRenderer glow;
        MyVulkanSurfacePlugin player;
        PassThroughRelight relight;
        string lightingSession;
        Texture lastVideoTexture;
        int lastNativeBuffers = -1;
        int lastStereoLayout = -1;
        long lastDesktopPosMs = long.MinValue;
        float nextDesktopSampleAt;
        bool upstreamInitialized, pendingSmooth32, pendingDoubleSmooth32;
        bool glowBlendInitialized;
        bool lastGlowRoomWindows;

        void Start()
        {
            scene = Relighted.Instance;
            player = MyVulkanSurfacePlugin.Instance;
            if (scene) relight = scene.GetComponentInChildren<PassThroughRelight>(true);
            if (scene && scene.screenTransform) screen = scene.screenTransform.GetComponent<MeshRenderer>();
            if (scene && scene.glowingMesh) glow = scene.glowingMesh.GetComponent<MeshRenderer>();
        }

        void LateUpdate()
        {
            if (directionalLight && relight)
            {
                var color = relight.SmoothedColor;
                var current = directionalLight.color;
                if (Mathf.Abs(current.r - color.r) > .005f || Mathf.Abs(current.g - color.g) > .005f ||
                    Mathf.Abs(current.b - color.b) > .005f) directionalLight.color = color;
            }
            if (!scene || !player) return;
            bool roomWindows = VirtualEnvironmentManager.RoomWindowsVisible;
            SyncGlowBlendMode(Relighted.GetSptialVideoGlowingMaterial(), roomWindows);
            if (!glow && scene.glowingMesh) glow = scene.glowingMesh.GetComponent<MeshRenderer>();
            if (scene.syncShaderVariable) scene.syncShaderVariable.SycHorizontalDisparityAdjustment(fixedHorizontalDisparityAdjustment);
            bool visible = player.HasFrame && !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying() && !player.IsPanoMode.Value;
            if (screen) screen.enabled = visible && (player.UsingMeshVideoOutput && !player.FlatOverlayVisible);
            if (!visible || !player.VideoTexture)
            {
                if (glow) glow.enabled = false;
                return;
            }
            var near = scene.nearSampleBarTexture;
            var filtered = scene.filteredsmooth32Texture;
            var previous = scene.prevFilteredsmooth32Texture;
            if (!near || !near.material || !scene.smooth32Texture || !scene.doubleSmooth32Texture || !filtered || !previous)
            {
                if (glow) glow.enabled = false;
                return;
            }
            bool historyRecreated = EnsureCreated(previous) | EnsureCreated(filtered);
            bool rtRecreated = historyRecreated
                | EnsureCreated(near)
                | EnsureCreated(scene.smooth32Texture)
                | EnsureCreated(scene.doubleSmooth32Texture);
            bool sessionChanged = lightingSession != player.currentTrackedPlaySessionId;
            if (sessionChanged || historyRecreated)
            {
                // The external texture can keep the same native pointer across selections,
                // and recreated history RTs start with undefined contents. Clear them to black.
                lightingSession = player.currentTrackedPlaySessionId;
                Graphics.Blit(Texture2D.blackTexture, previous);
                Graphics.Blit(Texture2D.blackTexture, filtered);
                upstreamInitialized = false;
                pendingSmooth32 = false;
                pendingDoubleSmooth32 = false;
                lastVideoTexture = null;
                lastNativeBuffers = -1;
                lastStereoLayout = -1;
                lastDesktopPosMs = long.MinValue;
                nextDesktopSampleAt = 0f;
            }
            bool textureChanged = lastVideoTexture != player.VideoTexture;
            bool sourceDirty = PassThroughRelight.ShouldRefreshVideoLighting(
                Application.platform == RuntimePlatform.Android,
                rtRecreated,
                upstreamInitialized,
                sessionChanged || textureChanged,
                player.StereoLayout, lastStereoLayout,
                player.NativeBuffersThisSelection, lastNativeBuffers,
                player.IsPlaying.Value, player.PositionMs, lastDesktopPosMs,
                Time.unscaledTime, nextDesktopSampleAt);
            bool runSmooth32 = pendingSmooth32;
            bool runDoubleSmooth32 = pendingDoubleSmooth32;
            pendingSmooth32 = false;
            pendingDoubleSmooth32 = false;
            if (runDoubleSmooth32)
                scene.doubleSmooth32Texture.Update();
            if (runSmooth32)
            {
                scene.smooth32Texture.Update();
                pendingDoubleSmooth32 = true;
            }
            if (sourceDirty)
            {
                near.Update();
                if (rtRecreated || !upstreamInitialized)
                {
                    scene.smooth32Texture.Update();
                    scene.doubleSmooth32Texture.Update();
                }
                pendingSmooth32 = true;
                upstreamInitialized = true;
                lastVideoTexture = player.VideoTexture;
                lastNativeBuffers = player.NativeBuffersThisSelection;
                lastStereoLayout = player.StereoLayout;
                lastDesktopPosMs = player.PositionMs;
                nextDesktopSampleAt = Time.unscaledTime + PassThroughRelight.LightingSampleIntervalSeconds;
            }
            if ((Time.frameCount & 1) == 0) filtered.Update();
            else Graphics.Blit(filtered, previous);
            // Keep filteredSmooth32Texture alive in virtual environments and when 2D feathering is suppressed
            // (used by EnvironmentScreenHole ambient halo, room relighting, and instant 3D/passthrough return).
            // In MR room-window environments (e.g. pelagic-mr), GlowingMesh stays active strictly outside portal
            // windows (Stencil != 64, OneMinusDstAlpha One, queue 2885) so passthrough walls retain full
            // original/outward feathering while ocean windows stay owned by EnvironmentScreenHole.
            if (glow) glow.enabled = ShouldEnableGlowingMesh(
                VirtualEnvironmentManager.RequiresUnderlayHolePunch, roomWindows, Relighted.IsVideoFeatherEnabled());
        }

        public static bool ShouldEnableGlowingMesh(bool requiresUnderlayHolePunch, bool roomWindowsVisible, bool featherEnabled) =>
            (!requiresUnderlayHolePunch || roomWindowsVisible) && featherEnabled;

        void SyncGlowBlendMode(Material glowMat, bool roomWindows)
        {
            if (!glowMat) return;
            if (glowBlendInitialized && roomWindows == lastGlowRoomWindows) return;
            glowBlendInitialized = true;
            lastGlowRoomWindows = roomWindows;
            if (roomWindows)
            {
                glowMat.renderQueue = RoomWindowGlowQueue;
                glowMat.SetFloat(GlowSrcBlendId, (float)BlendMode.OneMinusDstAlpha);
                glowMat.SetFloat(GlowDstBlendId, (float)BlendMode.One);
                glowMat.SetFloat(GlowZWriteId, 0f);
                glowMat.SetFloat(PortalMaskId, 64f);
                glowMat.SetFloat(PortalCompId, (float)CompareFunction.NotEqual);
            }
            else
            {
                glowMat.renderQueue = -1;
                glowMat.SetFloat(GlowSrcBlendId, (float)BlendMode.One);
                glowMat.SetFloat(GlowDstBlendId, (float)BlendMode.Zero);
                glowMat.SetFloat(GlowZWriteId, 1f);
                glowMat.SetFloat(PortalMaskId, 0f);
                glowMat.SetFloat(PortalCompId, (float)CompareFunction.Always);
            }
        }

        static bool EnsureCreated(CustomRenderTexture texture)
        {
            if (texture.IsCreated()) return false;
            texture.Create();
            return true;
        }
    }
}
