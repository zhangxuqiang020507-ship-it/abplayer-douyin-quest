using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using TMPro;
using ABPlayer;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;
using UnityEngine.XR.OpenXR.Features.Extensions.PerformanceSettings;
using UnityEngine.XR.OpenXR.Features.Interactions;
using UnityEngine.XR.OpenXR.Features.MetaQuestSupport;

namespace ABPlayer.Editor
{
    public static class StaticVerifierAndApkBuilder
    {
        private static readonly string ProjectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        private static string DistributionId => (string)Newtonsoft.Json.Linq.JObject.Parse(
            File.ReadAllText(Path.Combine(ProjectRoot, "..", "contracts", "schema_version.json")))["android_package"];
        internal static string VerificationDir
        {
            get
            {
                string configured = Environment.GetEnvironmentVariable("ABPLAYER_VERIFY_SCRATCH");
                string directory = Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
                    ? Path.Combine(Path.GetTempPath(), "ab-player-verification") : configured);
                string scratch = directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string project = ProjectRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (scratch.StartsWith(project, StringComparison.OrdinalIgnoreCase) || project.StartsWith(scratch, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Choose a dedicated ABPLAYER_VERIFY_SCRATCH outside the project");
                return directory;
            }
        }
        static string BuildDir => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ABPLAYER_VERIFY_SCRATCH"))
            ? Path.Combine(ProjectRoot, "Build") : Path.Combine(VerificationDir, "Build");
        internal const string ScenePath = "Assets/Scenes/ABPlayer.unity";

        private static string SafeName(UnityEngine.Object obj)
        {
            return obj != null ? obj.name : "null";
        }

        [MenuItem("ABPlayer/Verify Static Project & Render Editor Previews")]
        public static void VerifyAndRenderStaticPreviews()
        {
            if (PlayerSettings.companyName != "ABPlayer" || PlayerSettings.productName != "AB Player" ||
                PlayerSettings.GetApplicationIdentifier(NamedBuildTarget.Android) != DistributionId)
                throw new InvalidDataException("Unexpected AB Player project identity");
            if (Directory.Exists("Assets/Extracted") || File.Exists("Assets/Extracted.meta"))
                throw new InvalidDataException("Complete the asset migration and recycle Assets/Extracted and its meta before verification.");
            var binarySourceExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".so", ".dll", ".aar", ".jar", ".dex", ".png", ".jpg", ".jpeg", ".webp",
                ".ttf", ".otf", ".onnx", ".sentis", ".tflite", ".bytes", ".asset", ".cubemap", ".exr"
            };
            foreach (var root in new[] { "Tools", "Assets/Modules", "Assets/ABPlayer", "Assets/Plugins/Android" })
            {
                if (!Directory.Exists(root)) continue;
                foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    string norm = path.Replace('\\', '/');
                    if (norm.Contains("/__pycache__/") || norm == "Assets/ABPlayer/Scripts/DevDefaults.cs" ||
                        binarySourceExts.Contains(Path.GetExtension(norm)))
                        continue;
                    SceneBindings.CheckPrivateAddresses(File.ReadAllText(path), path);
                }
            }
            AssetVerifier.Verify();
            var preview = EditorSceneManager.OpenPreviewScene(ScenePath);
            try { InspectStatic(preview); }
            finally { EditorSceneManager.ClosePreviewScene(preview); }
            // The standalone batch gate has finished. PlayMode and combined build callers continue in the same editor.
            if (Application.isBatchMode && Environment.GetCommandLineArgs().Contains(
                typeof(StaticVerifierAndApkBuilder).FullName + "." + nameof(VerifyAndRenderStaticPreviews)))
                EditorApplication.Exit(0);
        }

        internal static void InspectStatic(Scene scene, bool writePreviews = true)
        {

            CheckAndroidXrSettings();
            string[] prefabPaths = AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" })
                .Select(AssetDatabase.GUIDToAssetPath).OrderBy(p => p, StringComparer.Ordinal).ToArray();

            int totalPrefabNodes = 0;
            int totalPrefabMissingScripts = 0;
            int prefabPersistentCalls = 0;
            var prefabStats = new List<object>();

            foreach (string path in prefabPaths)
            {
                GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null)
                    throw new Exception($"Unreadable prefab: {path}");
                string pName = prefab.name;
                CheckNoReplayComponents(prefab);
                prefabPersistentCalls += SceneBindings.CheckEvents(prefab);
                Transform[] allTrs = prefab.GetComponentsInChildren<Transform>(true);
                int missing = 0;
                foreach (var tr in allTrs)
                {
                    missing += GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(tr.gameObject);
                }

                totalPrefabNodes += allTrs.Length;
                totalPrefabMissingScripts += missing;
                prefabStats.Add(new { name = pName, path, nodeCount = allTrs.Length, missingScripts = missing });
                Debug.Log($"[Verifier] Prefab '{pName}': {allTrs.Length} nodes, {missing} missing scripts.");
            }

            // 2. Open Assets/Scenes/ABPlayer.unity in Static Editor mode (Application.isPlaying == false)
            List<GameObject> allSceneGos = new List<GameObject>();
            int scenePersistentCalls = 0;
            foreach (var root in scene.GetRootGameObjects())
            {
                CheckNoReplayComponents(root);
                scenePersistentCalls += SceneBindings.CheckEvents(root);
                foreach (var tr in root.GetComponentsInChildren<Transform>(true))
                    allSceneGos.Add(tr.gameObject);
            }

            int sceneMissingScripts = allSceneGos.Sum(GameObjectUtility.GetMonoBehavioursWithMissingScriptCount);
            int slicedImagesWith9SliceBorder = 0;
            foreach (var go in allSceneGos)
            {
                Image img = go.GetComponent<Image>();
                if (img != null && img.type == Image.Type.Sliced && img.sprite != null && img.sprite.border != Vector4.zero)
                    slicedImagesWith9SliceBorder++;
            }

            T Find<T>() where T : Component => scene.GetRootGameObjects().SelectMany(o => o.GetComponentsInChildren<T>(true)).FirstOrDefault();
            if (sceneMissingScripts != 0 || totalPrefabMissingScripts != 0)
                throw new Exception("Missing scripts in scene or prefabs: " + string.Join(", ", allSceneGos.Where(g =>
                    GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(g) > 0).Select(g => g.name)));
            var home = Find<CatalogHomeView>();
            if (!home) throw new Exception("The startup scene needs the catalog router");
            var panels = Find<SharedPanelTransitionManager>()?.panels;
            if ((int)ViewModel.PlayerViewType.FeedStream != 0 || panels == null || panels.Length != 2 ||
                !panels.Any(p => p?.viewType == ViewModel.PlayerViewType.Search && (int)p.viewType == 4 &&
                    p.panel && p.panel.name == "SearchPanel" && p.panel.activeSelf && p.content && p.content.IsChildOf(p.panel.transform)) ||
                !panels.Any(p => p?.viewType == ViewModel.PlayerViewType.Settings && (int)p.viewType == 5 &&
                    p.panel && p.panel.name == "SettingsPanel" && p.content && p.content.IsChildOf(p.panel.transform)))
                throw new InvalidDataException("Invalid serialized Search or Settings transition panel binding");
            var bindings = new SerializedObject(home);
            var discoveryCanvas = bindings.FindProperty("mainCanvas").objectReferenceValue as Canvas;
            var railCanvas = bindings.FindProperty("railCanvas").objectReferenceValue as Canvas;
            var appearance = bindings.FindProperty("appearance").objectReferenceValue as CatalogAppearance;
            var roomRelightShader = Resources.Load<Shader>("Shaders/ABPlayerRoomRelight");
            if (!roomRelightShader || ShaderUtil.ShaderHasError(roomRelightShader))
                throw new Exception("ABPlayerRoomRelight shader is missing or failed to compile");
            foreach (string wave3Shader in new[] { "Unlit/SpatialVideo", "ABPlayer/SpatialVideoDepthTransition" })
            {
                var sh = Shader.Find(wave3Shader);
                if (!sh || ShaderUtil.ShaderHasError(sh))
                    throw new Exception(wave3Shader + " shader is missing or failed to compile");
            }
            foreach (string wave3ResShader in new[] { "Shaders/ABPlayerOnDeviceDepthPreprocess", "Shaders/ABPlayerOnDeviceDepthPost" })
            {
                var sh = Resources.Load<Shader>(wave3ResShader);
                if (!sh || ShaderUtil.ShaderHasError(sh))
                    throw new Exception(wave3ResShader + " shader is missing or failed to compile");
            }
            foreach (string wave4ResShader in new[]
            {
                "Shaders/ABPlayerEnvironmentFilmCopy",
                "Shaders/ABPlayerEnvironmentScreenHole",
                "Shaders/ABPlayerFixedScreenHole",
                "Shaders/ABPlayerPhotoEnvironmentSkirt",
                "Shaders/ABPlayerEnvCubemapToEquirect",
                "Shaders/ABPlayerEnvironmentTransition"
            })
            {
                var sh = Resources.Load<Shader>(wave4ResShader);
                if (!sh || ShaderUtil.ShaderHasError(sh))
                {
                    string details = "";
                    if (sh)
                    {
                        var msgs = ShaderUtil.GetShaderMessages(sh);
                        if (msgs != null && msgs.Length > 0)
                            details = ": " + string.Join(" | ", msgs.Select(m => $"L{m.line}({m.platform}): {m.message}"));
                    }
                    throw new Exception(wave4ResShader + " shader is missing or failed to compile" + details);
                }
            }
            {
                var holeMat = new Material(Resources.Load<Shader>("Shaders/ABPlayerEnvironmentScreenHole"));
                try
                {
                    if (holeMat.FindPass("HolePunch") < 0 || holeMat.FindPass("OutwardSkirt") < 0 || holeMat.FindPass("AmbientHalo") < 0)
                        throw new Exception("ABPlayerEnvironmentScreenHole missing expected named passes");
                }
                finally { UnityEngine.Object.DestroyImmediate(holeMat); }
                if (!Mathf.Approximately(EnvironmentScreenHole.ComputeEffectivePadRatio(false, false, 0.45f), 0f) ||
                    !Mathf.Approximately(EnvironmentScreenHole.ComputeEffectivePadRatio(true, false, 0.45f), 0.16f) ||
                    !Mathf.Approximately(EnvironmentScreenHole.ComputeEffectivePadRatio(false, true, 0.40f), 0.45f))
                    throw new Exception("EnvironmentScreenHole.ComputeEffectivePadRatio contract mismatch");
                if (!SharedOVROverlayCanvas.ShouldAllowDirtyRedraw(false, 3072 * 2304, false, 1, 0, 10, 10, true) ||
                    !SharedOVROverlayCanvas.ShouldAllowDirtyRedraw(true, 3072 * 2304, false, 1, 0, 10, int.MinValue, false) ||
                    !SharedOVROverlayCanvas.ShouldAllowDirtyRedraw(true, 3072 * 2304, false, 1, 0, 11, 10, false) ||
                    !SharedOVROverlayCanvas.ShouldAllowDirtyRedraw(true, 3072 * 2304, false, 1, 0, 15, 10, true) ||
                    SharedOVROverlayCanvas.ShouldAllowDirtyRedraw(true, 3072 * 2304, false, 2, 0, 11, 10, false) ||
                    !SharedOVROverlayCanvas.ShouldAllowDirtyRedraw(true, 3072 * 2304, false, 2, 0, 12, 10, false))
                    throw new Exception("SharedOVROverlayCanvas.ShouldAllowDirtyRedraw pacing contract mismatch");
                if (PassThroughRelight.ShouldRefreshVideoLighting(true, false, true, false, 0, 0, 12, 12, true, 1000, 1000, 5f, 4f) ||
                    !PassThroughRelight.ShouldRefreshVideoLighting(true, false, true, false, 0, 0, 13, 12, true, 1000, 1000, 5f, 6f) ||
                    !PassThroughRelight.ShouldRefreshVideoLighting(true, false, true, false, 1, 0, 12, 12, true, 1000, 1000, 5f, 6f) ||
                    PassThroughRelight.ShouldRefreshVideoLighting(false, false, true, false, 0, 0, 0, 0, false, 1000, 1000, 5f, 4f) ||
                    !PassThroughRelight.ShouldRefreshVideoLighting(false, false, true, false, 0, 0, 0, 0, true, 1000, 1000, 5.05f, 5.05f))
                    throw new Exception("PassThroughRelight.ShouldRefreshVideoLighting dedup contract mismatch");
                if (!MyVulkanSurfacePlugin.ComputeShouldUseFlatMonoHalf(true, true, true, 0, false, false, false, false, false) ||
                    MyVulkanSurfacePlugin.ComputeShouldUseFlatMonoHalf(false, true, true, 0, false, false, false, false, false) ||
                    MyVulkanSurfacePlugin.ComputeShouldUseFlatMonoHalf(true, true, true, 1, false, false, false, false, false) ||
                    MyVulkanSurfacePlugin.ComputeShouldUseFlatMonoHalf(true, true, true, 0, true, false, false, false, false) ||
                    MyVulkanSurfacePlugin.ComputeShouldUseFlatMonoHalf(true, true, true, 0, false, false, true, false, false) ||
                    MyVulkanSurfacePlugin.ComputeShouldUseFlatMonoHalf(true, true, true, 0, false, false, false, false, true))
                    throw new Exception("MyVulkanSurfacePlugin.ComputeShouldUseFlatMonoHalf gating contract mismatch");
            }
            var envCatalog = Resources.Load<VirtualEnvironmentCatalog>(VirtualEnvironmentCatalog.ResourcesPath);
            string[] requiredEnvIds =
            {
                VirtualEnvironmentDescriptor.PassthroughId,
                "crystal-grotto",
                "cloud-sea",
                "obsidian-lake",
                "mist-meadow-wheat",
                "mist-meadow",
                "pelagic",
                "pelagic-mr",
                "exhibit-07",
                "table-08",
                "on-air",
                "rain-crossing",
                "lecture-301",
                "starsea",
                "emberlake"
            };
            if (!envCatalog || envCatalog.environments == null || envCatalog.environments.Count < requiredEnvIds.Length)
                throw new Exception("VirtualEnvironmentCatalog is missing required Wave 4 entries");
            foreach (string reqId in requiredEnvIds)
            {
                if (envCatalog.FindById(reqId) == null)
                    throw new Exception($"VirtualEnvironmentCatalog is missing required environment '{reqId}'");
            }
            foreach (var envDesc in envCatalog.environments)
            {
                if (!envDesc || envDesc.isPassthrough) continue;
                if (!envDesc.thumbnail)
                    throw new Exception($"Virtual environment '{envDesc.id}' is missing its thumbnail sprite");
                var envPrefab = Resources.Load<GameObject>(envDesc.resourcesPrefabPath);
                if (!envPrefab)
                    throw new Exception($"Virtual environment '{envDesc.id}' missing Resources prefab '{envDesc.resourcesPrefabPath}'");
                if (!envPrefab.GetComponentInChildren<VirtualEnvironmentAdapter>(true))
                    throw new Exception($"Virtual environment '{envDesc.id}' prefab is missing a VirtualEnvironmentAdapter component");
                if (envDesc.id == "emberlake")
                {
                    var camp = envPrefab.GetComponent<FixedVenueAdapter>();
                    if (!camp || !camp.panel || !camp.room || envDesc.requiresFilmMirrorTexture ||
                        !envDesc.usesAmbientFilmTint || !envDesc.supportsFilmLink ||
                        Vector3.Distance(camp.panel.transform.localPosition, new Vector3(0,2.09f,6.075f)) > .001f ||
                        Vector3.Distance(camp.panel.transform.localScale, new Vector3(6.48f,3.645f,1)) > .001f)
                        throw new Exception("Invalid Emberlake seat, screen or film link");
                    var mesh = camp.room.GetComponent<MeshFilter>().sharedMesh;
                    var materials = camp.room.sharedMaterials;
                    if (!mesh || mesh.vertexCount >= 65536 || mesh.subMeshCount != materials.Length ||
                        !mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.TexCoord1) ||
                        materials.Any(m => !m || !m.shader || m.shader.name != "ABPlayer/Emberlake" ||
                            !m.mainTexture || m.renderQueue >= VirtualEnvironmentAdapter.ForbiddenQueueThreshold) ||
                        !materials.Any(m => m.GetFloat("_Style")==1 && m.GetTexture("_Detail") &&
                            m.GetTexture("_Detail").width==2048 && !m.GetTexture("_Detail").isDataSRGB) ||
                        !materials.Any(m => m.GetFloat("_Style")==4 && m.GetTexture("_Detail")) ||
                        !materials.Any(m => m.GetFloat("_Style")==6 && !m.mainTexture.isDataSRGB &&
                            m.GetFloat("_Write")==0 && m.GetFloat("_Add")==1))
                        throw new Exception("Invalid Emberlake mesh, shadow map, water or flames");
                }
                if (envDesc.id == "starsea")
                {
                    var arena = envPrefab.GetComponent<FixedVenueAdapter>();
                    if (!arena || !arena.panel || !arena.room || envDesc.requiresFilmMirrorTexture ||
                        Vector3.Distance(arena.panel.transform.localPosition, new Vector3(0,7.125f,18.8f)) > .001f ||
                        Vector3.Distance(arena.panel.transform.localScale, new Vector3(21.6f,12.15f,1)) > .001f)
                        throw new Exception("Invalid Starsea seat or screen");
                    var mesh = arena.room.GetComponent<MeshFilter>().sharedMesh;
                    var materials = arena.room.sharedMaterials;
                    if (!mesh || mesh.subMeshCount != materials.Length || !mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.TexCoord1) ||
                        materials.Any(m => !m || !m.shader || m.shader.name != "ABPlayer/Starsea" ||
                            m.renderQueue >= VirtualEnvironmentAdapter.ForbiddenQueueThreshold) ||
                        !materials.Any(m => m.GetFloat("_Style")==3 && m.mainTexture && m.mainTexture.width==4096) ||
                        !materials.Any(m => m.GetFloat("_Style")==6 && m.mainTexture) ||
                        !materials.Any(m => m.GetFloat("_Style")==4 && m.GetFloat("_Write")==0))
                        throw new Exception("Invalid Starsea batches, light masks or seating maps");
                }
                if (envDesc.id is "on-air" or "rain-crossing" or "lecture-301")
                {
                    var venue = envPrefab.GetComponent<FixedVenueAdapter>();
                    if (!venue || !venue.room || !venue.panel || venue.room.sharedMaterials.Length != 1)
                        throw new Exception($"Invalid fixed venue assembly for {envDesc.id}");
                    var material = venue.room.sharedMaterial;
                    if (envDesc.id == "lecture-301")
                    {
                        if (!material || !material.shader || material.shader.name != "ABPlayer/Lecture" ||
                            !material.mainTexture || !material.GetTexture("_Boards") || !material.GetTexture("_SunDepth") ||
                            material.GetTexture("_SunDepth").width != 2048 || envDesc.requiresFilmMirrorTexture ||
                            Vector3.Distance(venue.panel.transform.localPosition,new Vector3(0,2.17f,4.56f)) > .001f)
                            throw new Exception("Invalid lecture room daylight or display");
                    }
                    else if (!material || !material.shader || material.shader.name != "ABPlayer/RegisteredVenue" ||
                        !material.GetTexture("_SeatLight") || !material.GetTexture("_Walls") || !material.GetTexture("_SeatDepth") ||
                        material.GetVector("_Projection").x <= 0 || envDesc.requiresFilmMirrorTexture)
                        throw new Exception($"Invalid seat projection for {envDesc.id}");
                }
                foreach (var tr in envPrefab.GetComponentsInChildren<Transform>(true))
                {
                    if (GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(tr.gameObject) > 0)
                        throw new Exception($"Virtual environment '{envDesc.id}' prefab has missing script on '{tr.name}'");
                }
                foreach (var rend in envPrefab.GetComponentsInChildren<Renderer>(true))
                {
                    foreach (var mat in rend.sharedMaterials)
                    {
                        if (!mat) continue;
                        if (!mat.shader || ShaderUtil.ShaderHasError(mat.shader))
                            throw new Exception($"Virtual environment '{envDesc.id}' material '{mat.name}' has broken shader");
                        if (mat.shader.renderQueue >= VirtualEnvironmentAdapter.ForbiddenQueueThreshold)
                            throw new Exception($"Virtual environment '{envDesc.id}' shader '{mat.shader.name}' renderQueue {mat.shader.renderQueue} must be < {VirtualEnvironmentAdapter.ForbiddenQueueThreshold}");
                    }
                }
            }
            if (!discoveryCanvas || !railCanvas || !appearance || !appearance.cardTemplate || !appearance.tagTemplate || !appearance.searchTemplate ||
                !appearance.railTemplate || !appearance.frameShader || !appearance.desktopDepthShader ||
                ShaderUtil.ShaderHasError(appearance.frameShader) || ShaderUtil.ShaderHasError(appearance.desktopDepthShader) ||
                appearance.toolbarGap < 16 || appearance.toolbarGap > 20 || appearance.drawerDepthMetres < .08f || appearance.drawerDepthMetres > .12f)
                throw new Exception("Catalog surfaces, foreground spacing or V2 shaders are invalid");
            ABPlayer.TopBarPanelView tbpv = Find<ABPlayer.TopBarPanelView>();
            var backgroundView = Find<SharedBackgroundPanelView>();
            var pfp = backgroundView && backgroundView.sharedBackgroundPanel
                ? backgroundView.sharedBackgroundPanel.GetComponent<PassthroughFrostedPanel>() : null;
            bool UsableShader(Material material) => material && material.shader && !ShaderUtil.ShaderHasError(material.shader);
            VideoProgressController vpc = Find<VideoProgressController>();
            PositionController posCtrl = Find<PositionController>();
            SizeController sizeCtrl = Find<SizeController>();
            if (!tbpv || !tbpv.TopBarPanel || !tbpv.TopBarTittle || !tbpv.videoProgressController ||
                !vpc || !vpc.videoProgressSlider || !posCtrl || !posCtrl.UIParent || !sizeCtrl || !sizeCtrl.UIParent)
                throw new Exception("Missing a core scene binding for navigation, playback, composition or panel interaction");
            if (!pfp || !UsableShader(pfp.frostedMaterialTemplate) || !UsableShader(pfp.gaussianBlurMaterialTemplate) ||
                !UsableShader(pfp.windowHistoryMaterialTemplate) || !Find<PassthroughCameraCaptureManager>() ||
                !UIThemeManager.IsFrostedTheme)
                throw new Exception("Missing shared passthrough glass material or camera capture");
            var retiredNodes = new HashSet<string>(StringComparer.Ordinal)
            {
                "themeSettings", "EnableFrostedGlassUIPanel", "SwitchEnvManager",
                "LeftSecretButton", "RightSecretButton", "BackToProduction",
                "LoginManager", "FeedManager", "LocalStorageManager", "UserActionManager",
                "DiscoverySserActionManager", "MyVideoManager", "EffectsController"
            };
            var lingering = allSceneGos.Where(g => retiredNodes.Contains(g.name)).Select(g => g.name).ToArray();
            if (lingering.Length > 0)
                throw new InvalidDataException("Retired scene GameObjects still present: " + string.Join(", ", lingering));
            var catalog = Find<ABPlayer.NetworkManager>();
            if (!catalog || catalog.avmOrigin != "" || catalog.spatialOrigin != "")
                throw new InvalidDataException("The startup scene must have empty AVM and spatial origins");
            SceneBindings.CheckPrivateAddresses(File.ReadAllText(ScenePath), ScenePath);
            if (PlayerSettings.SplashScreen.show || PlayerSettings.SplashScreen.showUnityLogo)
                throw new Exception("Disable the Unity startup screen and logo");

            Debug.Log($"[Verifier] ABPlayer.unity: total GameObjects={allSceneGos.Count}, missingScripts={sceneMissingScripts}, 9-slice Image bindings={slicedImagesWith9SliceBorder}");
            Debug.Log($"[Verifier] TopBarPanelView: topBarPanel={SafeName(tbpv != null ? tbpv.TopBarPanel : null)}, title={SafeName(tbpv != null ? tbpv.TopBarTittle : null)}, progressCtrl={SafeName(tbpv != null ? tbpv.videoProgressController : null)}");
            Debug.Log($"[Verifier] PassthroughFrostedPanel: frostedMat={SafeName(pfp != null ? pfp.frostedMaterialTemplate : null)} (shader={SafeName(pfp != null && pfp.frostedMaterialTemplate != null ? pfp.frostedMaterialTemplate.shader : null)})");

            var ray = Find<ABPlayer.Interaction.CommonData>()?.rightControllerRayInteractor;
            if (!ray || Quaternion.Angle(ray.transform.localRotation, Quaternion.identity) > 0.01f)
                throw new Exception("Unexpected right controller ray rest rotation");
            var sharedUi = posCtrl.UIParent.GetComponent<SharedOVROverlayCanvas>();
            var placement = Find<PlaceOnStart>();
            var rig = Find<OVRCameraRig>();
            var manager = Find<OVRManager>();
            var trackingSpace = rig ? rig.transform.Find("TrackingSpace") : null;
            if (!trackingSpace || !manager || !placement || placement.panel != posCtrl.UIParent || posCtrl.UIParent.parent != null ||
                placement.camerarig != rig.transform || placement.CenterEye != posCtrl.CenterEye || sizeCtrl.UIParent != placement.panel ||
                posCtrl.UIParent.IsChildOf(rig.transform) || !placement.CenterEye || !placement.CenterEye.CompareTag("MainCamera") ||
                !placement.CenterEye.TryGetComponent<Camera>(out var panelEye) || !panelEye.enabled ||
                new SerializedObject(manager).FindProperty("_trackingOriginType").intValue != (int)OVRManager.TrackingOrigin.FloorLevel)
                throw new Exception("World-rooted panel placement and Floor tracking origin must use the scene camera rig");
            var oculusConfig = AssetDatabase.LoadMainAssetAtPath("Assets/Oculus/OculusProjectConfig.asset");
            if (!manager.shouldBoundaryVisibilityBeSuppressed || !oculusConfig ||
                (new SerializedObject(oculusConfig).FindProperty("boundaryVisibilitySupport")?.intValue ?? 0) == 0)
                throw new Exception("Contextual boundary visibility must be enabled in OculusProjectConfig and suppressed by default in Passthrough startup");
            if (!sharedUi || sharedUi.sourceCanvases == null || sharedUi.sourceCanvases.Length != 10 ||
                sharedUi.sourceCanvases.Any(c => !c) || sharedUi.sourceCanvases.Distinct().Count() != 10 ||
                sharedUi.sourceRenderers == null || sharedUi.sourceRenderers.Length != 1 || sharedUi.sourceRenderers.Any(r => !r) ||
                sharedUi.textureResolution != new Vector2Int(3072, 2304) ||
                new SerializedObject(sharedUi).FindProperty("viewer").objectReferenceValue != placement.CenterEye.GetComponent<Camera>())
                throw new Exception("Shared UI composition inputs or capture resolution are invalid");
            if (!sharedUi.sourceCanvases.Contains(discoveryCanvas) || !sharedUi.sourceCanvases.Contains(railCanvas)) throw new Exception("Catalog canvases must share the authored UI layer");
            var video = Find<MyVulkanSurfacePlugin>();
            if (!video || video.VideoTexture || !Find<VideoPlayerManager>() || !Find<ViewModel>())
                throw new Exception("The catalog needs a bound playback manager, router and empty decoder");
            if (!discoveryCanvas || (discoveryCanvas.transform.localScale - Vector3.one * 0.001f).sqrMagnitude > 1e-12f)
                throw new Exception("Discovery canvas world scale must be 0.001");
            var danmakuFont = AssetDatabase.LoadAssetAtPath<TMPro.TMP_FontAsset>("Assets/Resources/DanmakuFont.asset");
            if (!danmakuFont || danmakuFont.atlasPopulationMode != TMPro.AtlasPopulationMode.Static ||
                danmakuFont.atlasTextureCount != 1 || danmakuFont.atlasWidth != 2048 || danmakuFont.atlasHeight != 2048 ||
                danmakuFont.characterTable == null || danmakuFont.characterTable.Count < 3000 ||
                !danmakuFont.material || !danmakuFont.material.shader ||
                danmakuFont.material.shader.name != "TextMeshPro/Mobile/Distance Field" ||
                !danmakuFont.material.IsKeywordEnabled("OUTLINE_ON"))
                throw new Exception($"Baked static DanmakuFont.asset check failed (glyphs={danmakuFont?.characterTable?.Count ?? 0}, outline={danmakuFont?.material?.IsKeywordEnabled("OUTLINE_ON")})");

            if (!writePreviews) return;
            Directory.CreateDirectory(VerificationDir);
            if (SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                RenderStaticSceneScreenshot(scene);
            }

            var report = new
            {
                passed = true,
                isPlaying = Application.isPlaying,
                unityVersion = Application.unityVersion,
                prefabCount = prefabPaths.Length,
                totalPrefabNodes,
                totalPrefabMissingScripts,
                prefabs = prefabStats,
                scenePath = ScenePath,
                scenePersistentCalls, prefabPersistentCalls,
                sceneTotalGameObjects = allSceneGos.Count,
                sceneMissingScripts,
                slicedImagesWith9SliceBorder,
                rightRayRestAngle = Quaternion.Angle(ray.transform.localRotation, Quaternion.identity),
                compositor = new { canvases = sharedUi.sourceCanvases.Length, renderers = sharedUi.sourceRenderers.Length,
                    width = sharedUi.textureResolution.x, height = sharedUi.textureResolution.y, depth = sharedUi.compositionDepth },
                emptyVideoTextureAtStartup = video.VideoTexture == null,
                discoveryCanvasScale = discoveryCanvas.transform.localScale.x,
                runtimeReport = "breakpoints_closed_loop_report.json",
                catalog = new { rail = railCanvas.name, columns = appearance.columns, gap = appearance.toolbarGap, drawerDepthMetres = appearance.drawerDepthMetres, frame = appearance.frameShader.name, desktopDepth = appearance.desktopDepthShader.name },
                inspectorBindings = new
                {
                    topBarPanel = SafeName(tbpv != null ? tbpv.TopBarPanel : null),
                    passthroughFrostedMaterial = SafeName(pfp != null ? pfp.frostedMaterialTemplate : null),
                    passthroughFrostedShader = SafeName(pfp != null && pfp.frostedMaterialTemplate != null ? pfp.frostedMaterialTemplate.shader : null),
                    passthroughBlurShader = pfp.gaussianBlurMaterialTemplate.shader.name,
                    passthroughHistoryShader = pfp.windowHistoryMaterialTemplate.shader.name,
                    videoProgressSlider = SafeName(vpc != null ? vpc.videoProgressSlider : null),
                    positionControllerUIParent = SafeName(posCtrl != null ? posCtrl.UIParent : null),
                    sizeControllerUIParent = SafeName(sizeCtrl != null ? sizeCtrl.UIParent : null)
                }
            };

            string reportPath = Path.Combine(VerificationDir, "static_verification_report.json");
            File.WriteAllText(reportPath, JsonConvert.SerializeObject(report, Formatting.Indented));
            Debug.Log($"[Verifier] Wrote verification report to {reportPath}");
        }

        private static void RenderStaticSceneScreenshot(Scene scene)
        {
            GameObject uiParent = scene.GetRootGameObjects().FirstOrDefault(g => g.name == "UIParent");
            if (uiParent == null) return;

            // Ensure all world-space canvases under UIParent render in world space with normal UI/Default material for camera capture
            Canvas.ForceUpdateCanvases();

            GameObject camGo = new GameObject("__StaticPreviewCamera");
            try
            {
                Camera cam = camGo.AddComponent<Camera>();
                SceneManager.MoveGameObjectToScene(camGo, scene);
                cam.scene = scene;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.08f, 0.09f, 0.12f, 1f);
                cam.cullingMask = ~0;
                cam.nearClipPlane = 0.05f;
                cam.farClipPlane = 50f;
                cam.fieldOfView = 45f;

                // UIParent is at (0, 0, 2.5) with scale ~0.001 on world canvases (1920x1080 -> ~1.92m x 1.08m)
                Vector3 uiPos = uiParent.transform.position;
                float scaleRatio = Mathf.Max(0.25f, uiParent.transform.localScale.x / 1.25f);
                camGo.transform.position = uiPos + new Vector3(-0.08f, 0.05f, -2.15f) * scaleRatio;
                camGo.transform.rotation = Quaternion.identity;

                int width = 1920;
                int height = 1080;
                RenderTexture rt = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32);
                cam.targetTexture = rt;
                cam.Render();

                RenderTexture.active = rt;
                Texture2D tex = new Texture2D(width, height, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                tex.Apply();
                RenderTexture.active = null;
                cam.targetTexture = null;

                string outPath = Path.Combine(VerificationDir, "EditorStaticPreview_ABPlayerScene.png");
                File.WriteAllBytes(outPath, tex.EncodeToPNG());
                UnityEngine.Object.DestroyImmediate(tex);
                UnityEngine.Object.DestroyImmediate(rt);
                Debug.Log($"[Verifier] Rendered static Editor scene screenshot to {outPath}");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(camGo);
            }
        }


        [MenuItem("ABPlayer/Verify & Build Quest 3 APK")]
        public static void VerifyAndBuildQuest3Apk()
        {
            VerifyAndRenderStaticPreviews();
            BuildQuest3ApkOnly();
        }

        [MenuItem("ABPlayer/Build Quest 3 APK Only")]
        public static void BuildQuest3ApkOnly()
        {
            BuildQuest3(false);
            if (Application.isBatchMode) EditorApplication.Exit(0);
        }

        [MenuItem("ABPlayer/Build Quest 3 with XR Replay")]
        public static void BuildQuest3Debug()
        {
            BuildQuest3(true);
            if (Application.isBatchMode) EditorApplication.Exit(0);
        }

        internal static void BuildQuest3(bool development)
        {
            CheckAndroidXrSettings();

            Directory.CreateDirectory(BuildDir);
            string apkPath = Path.Combine(BuildDir, development ? "ABPlayer-Debug.apk" : "ABPlayer.apk");

            EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Android, BuildTarget.Android);
            PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel29;
            PlayerSettings.Android.targetSdkVersion = (AndroidSdkVersions)34;
            PlayerSettings.SetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Android, ScriptingImplementation.IL2CPP);
            PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, new[] { UnityEngine.Rendering.GraphicsDeviceType.Vulkan });

            BuildPlayerOptions opts = new BuildPlayerOptions
            {
                scenes = new[] { ScenePath },
                locationPathName = apkPath,
                target = BuildTarget.Android,
                options = BuildOptions.StrictMode | (development ? BuildOptions.Development : BuildOptions.None)
            };

            var android = UnityEditor.Build.NamedBuildTarget.Android;
            string originalId = PlayerSettings.GetApplicationIdentifier(android);
            string originalName = PlayerSettings.productName;
            string packageId = Environment.GetEnvironmentVariable("ABPLAYER_ANDROID_PACKAGE_ID");
            string label = Environment.GetEnvironmentVariable("ABPLAYER_ANDROID_APP_LABEL");
            bool overrideIdentity = !string.IsNullOrWhiteSpace(packageId);
            if (overrideIdentity != !string.IsNullOrWhiteSpace(label))
                throw new ArgumentException("Set both ABPLAYER_ANDROID_PACKAGE_ID and ABPLAYER_ANDROID_APP_LABEL for a side-by-side APK.");
            if (originalId != DistributionId || (overrideIdentity && packageId != originalId))
                throw new InvalidDataException("Android package does not match contracts/schema_version.json");
            int originalVersion = PlayerSettings.Android.bundleVersionCode;
            string originalVersionName = PlayerSettings.bundleVersion;
            string versionName = Environment.GetEnvironmentVariable("ABPLAYER_VERSION_NAME");
            if (versionName != null && (string.IsNullOrWhiteSpace(versionName) || versionName.Any(char.IsControl)))
                throw new ArgumentException("Invalid ABPLAYER_VERSION_NAME");
            int version = originalVersion;
            string requestedVersion = Environment.GetEnvironmentVariable("ABPLAYER_VERSION_CODE");
            if (requestedVersion != null && !int.TryParse(requestedVersion, out version))
                throw new ArgumentException("ABPLAYER_VERSION_CODE must be an integer");
            if (version < 1 || version > 2100000000)
                throw new ArgumentOutOfRangeException("ABPLAYER_VERSION_CODE");
            BuildReport report;
            try
            {
                if (version != originalVersion)
                    PlayerSettings.Android.bundleVersionCode = version;
                if (versionName != null)
                    PlayerSettings.bundleVersion = versionName;
                if (overrideIdentity)
                {
                    PlayerSettings.SetApplicationIdentifier(android, packageId);
                    PlayerSettings.productName = label;
                }
                // Recycle any prior APK and Gradle zipflinger incremental APK state so removed assets never leave multi-MB tombstones.
                RecycleExistingPath(apkPath);
                string gradleLauncherBuild = Path.Combine(ProjectRoot, "Library/Bee/Android/Prj/IL2CPP/Gradle/launcher/build");
                string variant = development ? "debug" : "release";
                string capVariant = development ? "Debug" : "Release";
                RecycleExistingPath(Path.Combine(gradleLauncherBuild, "outputs/apk", variant));
                RecycleExistingPath(Path.Combine(gradleLauncherBuild, "intermediates/incremental", "package" + capVariant));
                Debug.Log($"[ApkBuilder] Building {PlayerSettings.GetApplicationIdentifier(android)} -> {apkPath}");
                report = BuildPipeline.BuildPlayer(opts);
            }
            finally
            {
                if (version != originalVersion)
                    PlayerSettings.Android.bundleVersionCode = originalVersion;
                if (versionName != null)
                    PlayerSettings.bundleVersion = originalVersionName;
                if (overrideIdentity)
                {
                    PlayerSettings.SetApplicationIdentifier(android, originalId);
                    PlayerSettings.productName = originalName;
                }
            }
            Debug.Log($"[ApkBuilder] Build result: {report.summary.result}, totalSize={report.summary.totalSize} bytes, totalTime={report.summary.totalTime}");
            if (report.summary.result != BuildResult.Succeeded)
            {
                throw new Exception($"APK build failed with result: {report.summary.result}");
            }
        }

        internal static void RecycleExistingPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path))) return;
            string full = Path.GetFullPath(path);
            var psi = new System.Diagnostics.ProcessStartInfo("pwsh")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add("$ErrorActionPreference='Stop'; Add-Type -AssemblyName Microsoft.VisualBasic; " +
                "$resolved = (Resolve-Path -LiteralPath $env:ABPLAYER_RECYCLE_TARGET).ProviderPath; " +
                "if (Test-Path -LiteralPath $resolved -PathType Container) { " +
                "  [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory($resolved, 'OnlyErrorDialogs', 'SendToRecycleBin') " +
                "} elseif (Test-Path -LiteralPath $resolved -PathType Leaf) { " +
                "  [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteFile($resolved, 'OnlyErrorDialogs', 'SendToRecycleBin') " +
                "}");
            psi.Environment["ABPLAYER_RECYCLE_TARGET"] = full;
            using var proc = System.Diagnostics.Process.Start(psi);
            string err = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            if (proc.ExitCode != 0 || File.Exists(full) || Directory.Exists(full))
                throw new IOException($"Failed to recycle existing build artifact {full}: {err}");
        }

        public static void VerifyReleaseApkOnly()
        {
            ABPlayerVulkanSurfaceBuild.Compile();
            VerifyPackagedPlayer(Path.Combine(BuildDir, "ABPlayer.apk"), false, Array.Empty<string>());
        }

        internal static void VerifyPackagedPlayer(string apkPath, bool development, IEnumerable<string> secrets)
        {
            const string native = "arm64-v8a/libvulkansurface.so";
            string plugins = Path.Combine(Application.dataPath, "Plugins/Android");
            using var apk = ZipFile.OpenRead(apkPath);
            using var sha = SHA256.Create();
            byte[] Hash(ZipArchiveEntry entry) { using var stream = entry.Open(); return sha.ComputeHash(stream); }
            byte[] FileHash(string relative) { using var stream = File.OpenRead(Path.Combine(plugins, relative)); return sha.ComputeHash(stream); }
            var so = apk.GetEntry("lib/" + native);
            var shader = apk.GetEntry("assets/abplayer/FlatVideo.frag");
            var notices = apk.GetEntry("assets/THIRD_PARTY_NOTICES.txt")
                ?? throw new InvalidDataException("Missing APK third-party notices");
            using (var source = File.OpenRead(Path.Combine(Application.streamingAssetsPath, notices.Name)))
            using (var reader = new StreamReader(notices.Open(), new UTF8Encoding(false, true)))
            {
                string text = reader.ReadToEnd();
                string[] terms = { "Twemoji", "Twitter, Inc.", "jdecked/twemoji", "CC BY 4.0",
                    "https://creativecommons.org/licenses/by/4.0/", "72-pixel icons to 60 pixels", "sprite atlas",
                    "Inter Project Authors", "Jost Project Authors", "Roboto Project Authors", "SIL OPEN FONT LICENSE Version 1.1",
                    "ISC License", "Lucide Icons and Contributors", "Permission to use, copy, modify, and/or distribute",
                    "LiteRT", "Depth Anything V2", "Apache License" };
                if (terms.Any(term => !text.Contains(term)) || !Hash(notices).SequenceEqual(sha.ComputeHash(source)))
                    throw new InvalidDataException("Incomplete or stale APK third-party notices");
            }
            if (so == null || !Hash(so).SequenceEqual(FileHash(Path.GetFileName(ABPlayerVulkanSurfaceBuild.AssetPath))) ||
                shader == null || !Hash(shader).SequenceEqual(FileHash("ABPlayerMedia3~/FlatVideo.frag")))
                throw new InvalidDataException("APK does not match the Vulkan ABI library or source-controlled video shader");
            foreach (string depthSoName in new[] { "libLiteRt.so", "libLiteRtClGlAccelerator.so", "libabplayer_depth.so" })
            {
                var depthSo = apk.GetEntry("lib/arm64-v8a/" + depthSoName);
                if (depthSo == null || !Hash(depthSo).SequenceEqual(FileHash(depthSoName)))
                    throw new InvalidDataException("APK missing or stale ARM64 LiteRT depth library: " + depthSoName);
            }
            foreach (string modelFile in new[] { OnDeviceDepthController.LandscapeModelFile, OnDeviceDepthController.PortraitModelFile })
            {
                var modelEntry = apk.GetEntry("assets/Depth/" + modelFile);
                string modelSource = Path.Combine(Application.streamingAssetsPath, "Depth", modelFile);
                if (modelEntry == null || !File.Exists(modelSource))
                    throw new InvalidDataException("APK missing Depth Anything V2 model: " + modelFile);
                if (modelEntry.CompressedLength != modelEntry.Length)
                    throw new InvalidDataException($"APK depth model must be stored uncompressed (noCompress tflite) for zero-copy openFd: {modelFile} (compressed={modelEntry.CompressedLength}, raw={modelEntry.Length})");
                using var ms = File.OpenRead(modelSource);
                if (!Hash(modelEntry).SequenceEqual(sha.ComputeHash(ms)))
                    throw new InvalidDataException("APK depth model differs from StreamingAssets source: " + modelFile);
            }
            if (apk.Entries.Any(e => e.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                e.FullName.IndexOf("x86_64", StringComparison.OrdinalIgnoreCase) >= 0 ||
                e.FullName.IndexOf("midas_v21_small_256", StringComparison.OrdinalIgnoreCase) >= 0))
                throw new InvalidDataException("Unexpected Windows DLL, x86_64 plugin, or retired MiDaS asset leaked into Android APK");
            var requiredPlayer = new HashSet<string> { "Lcom/abplayer/xr/PlayerAPI;", "Lcom/abplayer/xr/VideoOutput;",
                "Lcom/abplayer/xr/HardwareFrames;", "Lcom/abplayer/xr/NativeDepthPipeline;",
                "Lcom/abplayer/xr/AbPlayerActivity;", "Lcom/abplayer/xr/ExternalLaunchParser;", "Lcom/abplayer/xr/BiliAccountBridge;",
                "Lcom/abplayer/xr/BiliWebLoginBridge;",
                "Lcom/abplayer/xr/SpatialAudio;", "Lcom/abplayer/xr/SpatialAudioProcessor;",
                "Lcom/abplayer/xr/SpatialDsp;",
                "Landroidx/media3/exoplayer/ExoPlayer;", "Landroidx/media3/exoplayer/hls/HlsMediaSource;",
                "Landroidx/media3/exoplayer/dash/DashMediaSource;",
                "Landroidx/media3/exoplayer/source/MergingMediaSource;", "Landroidx/media3/exoplayer/source/ConcatenatingMediaSource2;",
                "Landroidx/media3/exoplayer/source/FilteringMediaSource;", "Landroidx/media3/exoplayer/source/SingleSampleMediaSource;",
                "Landroidx/media3/datasource/okhttp/OkHttpDataSource;" };
            if (development) requiredPlayer.Add("Lcom/abplayer/xr/OutputProbe;");
            var legacy = new[] {"Lcom/interdime/photon/PhotonPlaybackObserver;", "Lcom/interdime/myplayer/FlatFeatherRenderer;",
                "Lcom/interdime/myplayer/PlaybackMonitor;", "photon-myplayer-media3.dex"};
            string abiPath = Path.GetDirectoryName(so.FullName).Replace('\\', '/') + "/";
            if (apk.Entries.Any(e => e.Name == "libOculusXRPlugin.so") ||
                new[] {"libUnityOpenXR.so", "libopenxr_loader.so", "libOVRPlugin.so", "libmrutilitykitshared.so"}
                    .Any(name => apk.GetEntry(abiPath + name) == null))
                throw new InvalidDataException("APK XR libraries do not match the OpenXR, Meta and passthrough camera configuration");

            const string dataRoot = "assets/bin/Data/";
            var metadata = apk.GetEntry(dataRoot + "Managed/Metadata/global-metadata.dat");
            var resources = apk.GetEntry(dataRoot + "globalgamemanagers");
            var initialization = apk.GetEntry(dataRoot + "RuntimeInitializeOnLoads.json");
            var manifest = apk.GetEntry("AndroidManifest.xml");
            var scene = apk.GetEntry(dataRoot + "level0");
            if (metadata == null || resources == null || initialization == null || manifest == null || scene == null)
                throw new InvalidDataException("Cannot inspect the APK's Unity resource table, IL2CPP metadata, startup list or manifest");
            byte[][] Markers(IEnumerable<string> values) => values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct()
                .SelectMany(v => new[] {Encoding.UTF8.GetBytes(v), Encoding.Unicode.GetBytes(v)}).ToArray();
            // Historical identifiers are deliberately retained only as package rejection criteria.
            string androidDefines = PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Android);
            bool allowDevDefaultHost = development && androidDefines.Split(';').Select(s => s.Trim()).Contains("ABPLAYER_DEV_DEFAULTS", StringComparer.Ordinal);
            var forbidden = Markers(secrets.Concat(new[] {"9665b416-312a-4c41-85fc-b1742d1b523b", "interdime", "Interdime",
                "photon.pure", "PhotonPure", "PhotonUnity", "PhotonStudio", "photon-xr", "photon-unity-pure",
                "photon/FlatVideo.frag"})
                .Concat(development ? Array.Empty<string>() : new[] {"192.168.1.57", ":18791", ":18792", "abplayer-loopback-fixture"}));
            var devDefaultMarkers = Markers(new[] {"192.168.1.57"});
            var bannedResources = Markers(new[] {"devagentsettings", "oculusplatformsettings", "voicesdk_texts_en-us", "witai_texts_en-us", "uithemes/classicui", "performancetestruninfo", "performancetestrunsettings"});
            var unusedTracking = Markers(new[] {"FACE_TRACKING", "oculus.software.face_tracking",
                "com.oculus.permission.EYE_TRACKING", "oculus.software.eye_tracking"});
            var roomManifestEntries = new[] { "com.oculus.permission.BOUNDARY_VISIBILITY", "passthrough-contextual" };
            var replayNames = new[] {"XrReplay", "ReplayInput", "ReplayProbe"};
            var retiredManagedTypes = new[] {"UIThemeToggle", "UIThemeGraphicStyle", "UIThemeSpriteStyle", "EnableFrostedGlassUIPanelView", "SwitchEnvironmentManager"};
            bool Contains(byte[] data, byte[] value) => data.AsSpan().IndexOf(value) >= 0;
            foreach (var entry in apk.Entries.Where(e => e.Length > 0))
            {
                using var stream = entry.Open();
                using var buffer = new MemoryStream(checked((int)entry.Length));
                stream.CopyTo(buffer);
                var bytes = buffer.GetBuffer();
                if (entry.Name.EndsWith(".dex", StringComparison.Ordinal))
                {
                    if (legacy.Any(marker => Contains(bytes, Encoding.ASCII.GetBytes(marker))) ||
                        !development && Contains(bytes, Encoding.ASCII.GetBytes("OutputProbe")))
                        throw new InvalidDataException("Retired player or development probe in " + entry.FullName);
                    foreach (string name in DefinedDexClasses(bytes)) requiredPlayer.Remove(name);
                }
                if (entry == scene) SceneBindings.CheckPrivateAddresses(Encoding.ASCII.GetString(bytes), entry.FullName);
                byte[] memberName = Encoding.UTF8.GetBytes(entry.FullName);
                if (forbidden.Any(marker => Contains(bytes, marker) || Contains(memberName, marker)))
                    throw new InvalidDataException("Private configuration or fixture marker in APK member " + entry.FullName);
                bool devDefaultMember = allowDevDefaultHost && (entry == metadata || entry.FullName == abiPath + "libil2cpp.so");
                byte[] devScanBytes = bytes;
                if (development && entry.FullName == dataRoot + "boot.config")
                {
                    string filtered = System.Text.RegularExpressions.Regex.Replace(
                        Encoding.UTF8.GetString(bytes, 0, checked((int)entry.Length)),
                        @"(?m)^player-connection-ip=[^\r\n]*$", "");
                    devScanBytes = Encoding.UTF8.GetBytes(filtered);
                }
                if (!devDefaultMember && devDefaultMarkers.Any(marker => Contains(devScanBytes, marker) || Contains(memberName, marker)))
                    throw new InvalidDataException("Development default LAN address leaked into APK member " + entry.FullName);
                if (entry == resources && bannedResources.Any(marker => Contains(bytes, marker)))
                    throw new InvalidDataException("A removed Resources asset was shipped");
                if (entry == manifest && unusedTracking.Any(marker => Contains(bytes, marker)))
                    throw new InvalidDataException("APK still declares face or eye tracking");
                if (entry == manifest && Markers(new[] {"vrglasses"}).Any(marker => Contains(bytes, marker)))
                    throw new InvalidDataException("Android manifest still targets VR Glasses");
                if (entry == manifest && roomManifestEntries.Any(name => !Markers(new[] { name }).Any(marker => Contains(bytes, marker))))
                    throw new InvalidDataException("Android manifest is missing contextual BOUNDARY_VISIBILITY permission or loading-background declaration");
                if (entry == manifest && Markers(new[] { "com.oculus.feature.BOUNDARYLESS_APP" }).Any(marker => Contains(bytes, marker)))
                    throw new InvalidDataException("Android manifest must not declare global BOUNDARYLESS_APP alongside immersive VR360 mode");
                if (entry == manifest && Markers(new[] { "com.unity3d.player.appui.AppUIActivity" }).Any(marker => Contains(bytes, marker)))
                    throw new InvalidDataException("Unused transitive AppUIActivity leaked into AndroidManifest.xml");
                if (entry == manifest && new[] { "libOpenCL.so", "libvndksupport.so" }.Any(name => !Markers(new[] { name }).Any(marker => Contains(bytes, marker))))
                    throw new InvalidDataException("Android manifest is missing <uses-native-library> declarations for LiteRT OpenCL (libOpenCL.so / libvndksupport.so)");
                if (entry == metadata && replayNames.Any(n => Contains(bytes, Encoding.UTF8.GetBytes(n)) != development))
                    throw new InvalidDataException("APK replay type metadata does not match the requested build");
                if (entry == metadata && retiredManagedTypes.Any(n => Contains(bytes, Encoding.UTF8.GetBytes(n))))
                    throw new InvalidDataException("Retired theme or environment type present in IL2CPP metadata");
                if (entry == metadata && (!Contains(bytes, Encoding.UTF8.GetBytes("OnDeviceDepthController")) ||
                    !Contains(bytes, Encoding.UTF8.GetBytes("OnTrackedUnityFrame")) ||
                    !Contains(bytes, Encoding.UTF8.GetBytes("OnNativeDepthStateChanged"))))
                    throw new InvalidDataException("Wave 3 OnDeviceDepthController, OnTrackedUnityFrame, or OnNativeDepthStateChanged stripped from IL2CPP metadata");
                if (entry == initialization && Contains(bytes, Encoding.UTF8.GetBytes("XrReplay")) != development)
                    throw new InvalidDataException("APK replay startup registration does not match the requested build");
            }
            if (requiredPlayer.Count != 0) throw new InvalidDataException("Missing packaged class definitions: " + string.Join(", ", requiredPlayer));
            Debug.Log($"[ApkBuilder] Packaged resource, permission, telemetry, replay, Media3 and Vulkan checks passed ({(development ? "Debug" : "Release")}).");
        }

        static IEnumerable<string> DefinedDexClasses(byte[] dex)
        {
            int At(int offset) => BitConverter.ToInt32(dex, offset);
            int strings = At(60), types = At(68), count = At(96), classes = At(100);
            for (int i = 0; i < count; i++) {
                int type = At(classes + i*32), text = At(strings + At(types + type*4)*4);
                while ((dex[text++] & 128) != 0) { }
                yield return Encoding.UTF8.GetString(dex, text, Array.IndexOf(dex, (byte)0, text)-text);
            }
        }

        static void CheckNoReplayComponents(GameObject root)
        {
            foreach (var behaviour in root.GetComponentsInChildren<MonoBehaviour>(true))
                if (behaviour && (behaviour is XrReplay || behaviour is ReplayProbe))
                    throw new InvalidDataException("Authored replay component on " + behaviour.name);
        }

        static void CheckAndroidXrSettings()
        {
            string generalKey = UnityEngine.XR.Management.XRGeneralSettings.k_SettingsKey;
            var general = AssetDatabase.LoadAssetAtPath<UnityEditor.XR.Management.XRGeneralSettingsPerBuildTarget>("Assets/XR/XRGeneralSettingsPerBuildTarget.asset");
            var loader = AssetDatabase.LoadAssetAtPath<OpenXRLoader>("Assets/XR/Loaders/OpenXRLoader.asset");
            var android = general ? general.SettingsForBuildTarget(BuildTargetGroup.Android) : null;
            var manager = android ? android.AssignedSettings : null;
            if (!manager || !loader || !android.InitManagerOnStart || !manager.activeLoaders.SequenceEqual(new[] {loader}) ||
                !EditorBuildSettings.TryGetConfigObject(generalKey, out UnityEditor.XR.Management.XRGeneralSettingsPerBuildTarget bound) || bound != general)
                throw new InvalidDataException("Android must start the configured OpenXR loader");
            var settings = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Android);
            if (!settings || AssetDatabase.GetAssetPath(settings) != "Assets/XR/Settings/OpenXRPackageSettings.asset")
                throw new InvalidDataException("Missing Android OpenXR settings");
            T RequireFeature<T>() where T : OpenXRFeature
            {
                var feature = settings.GetFeature<T>();
                if (!feature || !feature.enabled) throw new InvalidDataException("Enable Android OpenXR feature " + typeof(T).Name);
                return feature;
            }
            var quest = RequireFeature<MetaQuestFeature>();
            RequireFeature<Meta.XR.MetaXRFeature>();
            RequireFeature<Meta.XR.MetaXRFoveationFeature>();
            RequireFeature<OculusTouchControllerProfile>();
            RequireFeature<MetaQuestTouchPlusControllerProfile>();
            RequireFeature<XrPerformanceSettingsFeature>();
            CheckAndroidRenderSettings(settings, quest);
        }

        static void CheckAndroidRenderSettings(OpenXRSettings settings, MetaQuestFeature quest)
        {
            // Some OpenXR public getters report the running Editor loader. Check the data Android will build.
            using var render = new SerializedObject(settings);
            using var meta = new SerializedObject(quest);
            static void RequireMode(SerializedObject owner, string field, Enum expected)
            {
                if (owner.FindProperty(field)?.intValue != Convert.ToInt32(expected))
                    throw new InvalidDataException($"{owner.targetObject.name}.{field} must be {expected}");
            }
            static void RequireEnabled(SerializedObject owner, params string[] fields)
            {
                foreach (string field in fields)
                    if (owner.FindProperty(field)?.boolValue != true)
                        throw new InvalidDataException($"{owner.targetObject.name}.{field} must be enabled");
            }
            RequireMode(render, "m_renderMode", OpenXRSettings.RenderMode.SinglePassInstanced);
            RequireMode(render, "m_depthSubmissionMode", OpenXRSettings.DepthSubmissionMode.None);
            RequireMode(render, "m_latencyOptimization", OpenXRSettings.LatencyOptimization.PrioritizeInputPolling);
            RequireMode(render, "m_foveatedRenderingApi", OpenXRSettings.BackendFovationApi.Legacy);
            RequireEnabled(render, "m_autoColorSubmissionMode", "m_symmetricProjection", "m_optimizeBufferDiscards");
            RequireMode(meta, "foveatedRenderingApi", OpenXRSettings.BackendFovationApi.Legacy);
            RequireEnabled(meta, "symmetricProjection", "optimizeBufferDiscards");
        }


    }

    /// <summary>
    /// Runs before com.unity.dt.app-ui's AppUIBuildSetup (callbackOrder=0), which is pulled in transitively
    /// by com.unity.ai.inference but never used at runtime. Forces editorOnly=true so AppUI never writes
    /// Assets/Plugins/Android/AndroidManifest.xml (AppUIActivity) or embeds unused AppUI shaders in Quest builds.
    /// </summary>
    public sealed class SuppressUnusedAppUiBuildSetup : IPreprocessBuildWithReport
    {
        public int callbackOrder => -100;

        public void OnPreprocessBuild(BuildReport report)
        {
            if (report.summary.platform != BuildTarget.Android) return;
            try
            {
                var appUiType = Type.GetType("Unity.AppUI.Core.AppUI, Unity.AppUI");
                var settingsType = Type.GetType("Unity.AppUI.Core.AppUISettings, Unity.AppUI");
                if (appUiType == null || settingsType == null) return;
                var settingsProp = appUiType.GetProperty("settings", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (settingsProp == null) return;
                var settings = settingsProp.GetValue(null) as ScriptableObject;
                if (settings == null)
                {
                    settings = ScriptableObject.CreateInstance(settingsType);
                    settingsProp.GetSetMethod(nonPublic: true)?.Invoke(null, new object[] { settings });
                }
                settingsType.GetProperty("editorOnly")?.SetValue(settings, true);
                settingsType.GetProperty("autoOverrideAndroidManifest")?.SetValue(settings, false);
                settingsType.GetProperty("includeShadersInPlayerBuild")?.SetValue(settings, false);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ApkBuilder] Could not configure transitive AppUISettings editorOnly guard: {e.Message}");
            }
        }
    }

    public sealed class AndroidBuildChecks : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        // The Meta DevAgent build processor writes its token and IP at order 1.
        public int callbackOrder => 10;
        static readonly List<string> privateValues = new List<string>();
        public void OnPreprocessBuild(BuildReport report)
        {
            if (report.summary.platform != BuildTarget.Android) return;
            ABPlayerVulkanSurfaceBuild.Compile();
            privateValues.Clear();
            const string devPath = "Assets/Resources/DevAgentSettings.asset";
            var asset = AssetDatabase.LoadMainAssetAtPath(devPath);
            if (asset)
            {
                var serialized = new SerializedObject(asset);
                foreach (string key in new[] {"accessToken", "serverAddress"})
                {
                    var field = serialized.FindProperty(key) ?? throw new BuildFailedException("Unknown DevAgent settings schema");
                    string value = field.stringValue;
                    bool checkAddress = (report.summary.options & BuildOptions.Development) == 0 &&
                        !(System.Net.IPAddress.TryParse(value, out var ip) && System.Net.IPAddress.IsLoopback(ip));
                    if (!string.IsNullOrEmpty(value) && (key == "accessToken" || checkAddress))
                        privateValues.Add(value);
                    field.stringValue = "";
                }
                serialized.ApplyModifiedPropertiesWithoutUndo();
                AssetDatabase.SaveAssetIfDirty(asset);
                if (!AssetDatabase.MoveAssetToTrash(devPath)) throw new BuildFailedException("Could not recycle generated DevAgent settings");
            }
            // Transitive com.unity.test-framework.performance (pulled by com.unity.ai.inference) writes
            // host command-line args & build metadata into Resources at callbackOrder=0; recycle before packing.
            foreach (string perfPath in new[]
            {
                "Assets/Resources/PerformanceTestRunInfo.json",
                "Assets/Resources/PerformanceTestRunSettings.json"
            })
            {
                if (File.Exists(perfPath) && !AssetDatabase.MoveAssetToTrash(perfPath))
                    throw new BuildFailedException("Could not recycle generated performance test resource " + perfPath);
            }
            var runtime = new SerializedObject(AssetDatabase.LoadMainAssetAtPath("Assets/Resources/oculusruntimesettings.asset"));
            if (runtime.FindProperty("requestsVisualFaceTracking").boolValue || runtime.FindProperty("requestsAudioFaceTracking").boolValue)
                throw new BuildFailedException("Face tracking requests must be disabled");
            var preview = EditorSceneManager.OpenPreviewScene(StaticVerifierAndApkBuilder.ScenePath);
            try { StaticVerifierAndApkBuilder.InspectStatic(preview, false); }
            finally { EditorSceneManager.ClosePreviewScene(preview); }
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            if (report.summary.platform != BuildTarget.Android || !report.summary.outputPath.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                StaticVerifierAndApkBuilder.VerifyPackagedPlayer(report.summary.outputPath,
                    (report.summary.options & BuildOptions.Development) != 0, privateValues);
            }
            finally { privateValues.Clear(); }
        }
    }

    public sealed class Media3Gradle : UnityEditor.Android.IPostGenerateGradleAndroidProject
    {
        public int callbackOrder => 999;
        public void OnPostGenerateGradleAndroidProject(string library)
        {
            string source = Path.Combine(Application.dataPath, "Plugins/Android/ABPlayerMedia3~");
            string assets = Path.Combine(library, "src/main/assets/abplayer");
            Directory.CreateDirectory(assets);
            File.Copy(Path.Combine(source, "FlatVideo.frag"), Path.Combine(assets, "FlatVideo.frag"), true);
            File.Copy(Path.Combine(source, "media3.gradle"), Path.Combine(library, "abplayer-media3.gradle"), true);
            File.Copy(Path.Combine(source, "proguard-user.txt"), Path.Combine(library, "proguard-abplayer-player.txt"), true);
            string debugSource = Path.Combine(library, "src/debug/java/com/abplayer/xr");
            Directory.CreateDirectory(debugSource);
            File.Copy(Path.Combine(source, "OutputProbe.java"), Path.Combine(debugSource, "OutputProbe.java"), true);
            string gradle = Path.Combine(library, "build.gradle");
            const string apply = "apply from: 'abplayer-media3.gradle'";
            if (!File.ReadAllText(gradle).Contains(apply)) File.AppendAllText(gradle, "\n" + apply + "\n");

            // Incremental Unity exports can retain the launcher hook from Stage 1.
            string gradleRoot = Directory.GetParent(library).FullName;
            string launcher = Path.Combine(gradleRoot, "launcher/build.gradle");
            // Media3 1.6 needs API 35 at compile time. Leave the Quest target
            // and minimum runtime levels under the existing Unity settings.
            const string compile = "android.compileSdk = Math.max(android.compileSdk, 35)";
            if (!File.ReadAllText(gradle).Contains(compile)) File.AppendAllText(gradle, compile + "\n");
            string text = File.ReadAllText(launcher);
            if (!text.Contains(compile)) text = text.TrimEnd() + "\n" + compile + "\n";
            var hook = System.Text.RegularExpressions.Regex.Match(text, @"(?m)^// BEGIN (\w+) Media3 player");
            if (hook.Success) {
                string end = "// END " + hook.Groups[1].Value + " Media3 player";
                int last = text.IndexOf(end, hook.Index, StringComparison.Ordinal);
                if (last < 0) throw new InvalidDataException("Incomplete legacy player export");
                text = text.Remove(hook.Index, last + end.Length - hook.Index);
            }
            const string minify = "android.buildTypes.release.minifyEnabled = true";
            if (!text.Contains(minify)) text = text.TrimEnd() + "\n" + minify + "\n";
            const string noCompressTflite = "android.androidResources.noCompress += '.tflite'";
            if (!text.Contains(noCompressTflite)) text = text.TrimEnd() + "\n" + noCompressTflite + "\n";
            const string keepPrestrippedDepth = "android.packaging.jniLibs.keepDebugSymbols.addAll(['**/libLiteRt.so', '**/libLiteRtClGlAccelerator.so', '**/libabplayer_depth.so'])";
            if (!text.Contains(keepPrestrippedDepth)) text = text.TrimEnd() + "\n" + keepPrestrippedDepth + "\n";
            File.WriteAllText(launcher, text);
        }
    }
}
