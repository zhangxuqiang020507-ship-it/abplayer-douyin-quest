using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer
{
    /// <summary>
    /// Low-cost 360-degree cubemap -> equirectangular background capture of the active
    /// virtual environment (isolated to EnvironmentRenderLayer). Feeds PassthroughFrostedPanel's
    /// existing spherical glass reprojection pipeline so floating panels and popups refract
    /// the real surrounding virtual world instead of the hidden physical room camera.
    /// </summary>
    internal sealed class VirtualEnvironmentGlassCapture : MonoBehaviour
    {
        const string ConvertShaderPath = "Shaders/ABPlayerEnvCubemapToEquirect";
        const int CubemapResolution = 128;
        const int EquirectWidth = 512;
        const int EquirectHeight = 256;
        const float SteadyFaceIntervalActiveSeconds = 0.25f;
        const float SteadyFaceIntervalIdleSeconds = 1.50f;

        static readonly int EnvCubeId = Shader.PropertyToID("_EnvCube");
        static readonly int ExposureId = Shader.PropertyToID("_Exposure");
        static readonly int GlassCaptureId = Shader.PropertyToID("_ABPlayerGlassCapture");

        Camera captureCamera;
        RenderTexture cubemap;
        RenderTexture equirect;
        Material convertMaterial;
        int nextFaceIndex;
        int facesRenderedSinceConvert;
        float nextFaceAt;
        float currentExposure = 1f;
        bool hasValidCapture;
        int pendingFaces;
        bool automaticRefresh;
        int pendingEpoch;
        Vector3 refreshEye;

        public RenderTexture EquirectTexture => hasValidCapture ? equirect : null;
        public Vector3 CaptureEyePosition { get; private set; }
        public int Version { get; private set; }
        public int CaptureEpoch { get; private set; }
        public bool HasValidCapture => hasValidCapture && equirect && equirect.IsCreated();

        internal void Initialize(int environmentLayer)
        {
            var go = new GameObject("ABPlayer Env Glass Camera");
            go.transform.SetParent(transform, false);
            captureCamera = go.AddComponent<Camera>();
            captureCamera.enabled = false;
            captureCamera.cullingMask = 1 << environmentLayer;
            captureCamera.clearFlags = CameraClearFlags.SolidColor;
            captureCamera.backgroundColor = Color.black;
            captureCamera.nearClipPlane = 0.1f;
            captureCamera.farClipPlane = 900f;
            captureCamera.allowHDR = false;
            captureCamera.allowMSAA = false;
            captureCamera.stereoTargetEye = StereoTargetEyeMask.None;
            captureCamera.useOcclusionCulling = false;
        }

        public bool CaptureFace(RenderTexture target, Vector3 eyePosition, int face, bool simplifyForGlass = false)
        {
            if (!captureCamera || !target || !target.IsCreated()) return false;
            captureCamera.transform.SetPositionAndRotation(eyePosition, Quaternion.identity);
            if (!simplifyForGlass)
                return captureCamera.RenderToCubemap(target, 1 << face);
            Shader.SetGlobalFloat(GlassCaptureId, 1f);
            try
            {
                return captureCamera.RenderToCubemap(target, 1 << face);
            }
            finally
            {
                Shader.SetGlobalFloat(GlassCaptureId, 0f);
            }
        }

        // Keep the previous equirect intact while collecting a complete new set.
        public void BeginRefresh(Vector3 eyePosition)
        {
            refreshEye = eyePosition;
            pendingFaces = 6;
            automaticRefresh = false;
            nextFaceIndex = 0;
            facesRenderedSinceConvert = 0;
        }

        public void BeginEnvironmentCapture(Vector3 eyePosition)
        {
            pendingEpoch++;
            BeginRefresh(eyePosition);
        }

        float capturedExposure = -1f;

        public void Tick(Vector3 eyePosition, float exposure, bool allowSteadyRefresh = true, bool dynamicLighting = true, float roomLevel = -1f)
        {
            currentExposure = Mathf.Clamp(exposure, 0.25f, 2.5f);
            float now = Time.unscaledTime;
            bool coldOrExplicit = !HasValidCapture || !cubemap || !cubemap.IsCreated() || (pendingFaces != 0 && !automaticRefresh);
            if (!coldOrExplicit)
            {
                if (!allowSteadyRefresh) return;
                if (roomLevel >= 0f)
                {
                    if (pendingFaces == 0)
                    {
                        if (Mathf.Abs(capturedExposure - roomLevel) < .12f) return;
                        BeginRefresh(eyePosition);
                        automaticRefresh = true;
                    }
                }
                else if (now < nextFaceAt)
                {
                    return;
                }
            }
            if (!EnsureResources()) return;
            if (!hasValidCapture && pendingFaces == 0) BeginRefresh(eyePosition);
            if (roomLevel >= 0f && (pendingFaces >= 5 || !HasValidCapture)) capturedExposure = roomLevel;
            Vector3 origin = pendingFaces != 0 ? refreshEye : eyePosition;
            if (!CaptureFace(cubemap, origin, nextFaceIndex, simplifyForGlass: true)) return;
            nextFaceIndex = (nextFaceIndex + 1) % 6;
            if (pendingFaces != 0 && --pendingFaces != 0) return;
            bool completedBatch = coldOrExplicit || automaticRefresh;
            automaticRefresh = false;
            facesRenderedSinceConvert++;
            float interval = dynamicLighting ? SteadyFaceIntervalActiveSeconds : SteadyFaceIntervalIdleSeconds;
            nextFaceAt = now + interval;

            // Convert on cold/explicit/automatic batch completion, or once a full 6-face steady cycle finishes
            // (3 faces when dynamic film lighting is active). Updating CaptureEyePosition only on
            // conversion prevents partial faces from churning frosted panel geometry every tick.
            int convertEvery = completedBatch ? 1 : (dynamicLighting ? 3 : 6);
            if (completedBatch || facesRenderedSinceConvert >= convertEvery || nextFaceIndex == 0)
            {
                facesRenderedSinceConvert = 0;
                CaptureEyePosition = origin;
                ConvertCubemapToEquirect();
                hasValidCapture = true;
                CaptureEpoch = pendingEpoch;
                Version++;
            }
        }

        void ConvertCubemapToEquirect()
        {
            if (!convertMaterial || !cubemap || !equirect) return;
            convertMaterial.SetTexture(EnvCubeId, cubemap);
            convertMaterial.SetFloat(ExposureId, currentExposure);
            var prev = RenderTexture.active;
            try
            {
                Graphics.Blit(null, equirect, convertMaterial, 0);
            }
            finally
            {
                RenderTexture.active = prev;
            }
        }

        bool EnsureResources()
        {
            if (!captureCamera) return false;
            if ((cubemap && !cubemap.IsCreated()) || (equirect && !equirect.IsCreated()))
                ReleaseRenderTextures();
            if (!convertMaterial)
            {
                var shader = Resources.Load<Shader>(ConvertShaderPath);
                if (!shader) return false;
                convertMaterial = new Material(shader) { hideFlags = HideFlags.DontSave };
            }
            if (!cubemap)
            {
                cubemap = new RenderTexture(CubemapResolution, CubemapResolution, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
                {
                    name = "ABPlayer Env Glass Cubemap",
                    dimension = TextureDimension.Cube,
                    useMipMap = false,
                    filterMode = FilterMode.Bilinear,
                    hideFlags = HideFlags.DontSave
                };
                if (!cubemap.Create())
                {
                    ReleaseRenderTextures();
                    return false;
                }
            }
            if (!equirect)
            {
                var fmt = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf)
                    ? RenderTextureFormat.ARGBHalf
                    : RenderTextureFormat.ARGB32;
                equirect = new RenderTexture(EquirectWidth, EquirectHeight, 0, fmt)
                {
                    name = "ABPlayer Env Glass Equirect",
                    wrapModeU = TextureWrapMode.Repeat,
                    wrapModeV = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear,
                    hideFlags = HideFlags.DontSave
                };
                if (!equirect.Create())
                {
                    ReleaseRenderTextures();
                    return false;
                }
            }
            return true;
        }

        public void ReleaseRenderTextures()
        {
            hasValidCapture = false;
            pendingFaces = 0;
            automaticRefresh = false;
            facesRenderedSinceConvert = 0;
            capturedExposure = -1f;
            if (cubemap)
            {
                if (RenderTexture.active == cubemap) RenderTexture.active = null;
                cubemap.Release();
                DestroyObj(cubemap);
                cubemap = null;
            }
            if (equirect)
            {
                if (RenderTexture.active == equirect) RenderTexture.active = null;
                equirect.Release();
                DestroyObj(equirect);
                equirect = null;
            }
        }

        static void DestroyObj(Object obj)
        {
            if (!obj) return;
            if (Application.isPlaying) Destroy(obj);
            else DestroyImmediate(obj);
        }

        void OnDestroy()
        {
            ReleaseRenderTextures();
            DestroyObj(convertMaterial);
            convertMaterial = null;
        }
    }
}
