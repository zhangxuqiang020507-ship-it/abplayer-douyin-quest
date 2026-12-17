using System.IO;
using UnityEditor;
using UnityEngine;

namespace ABPlayer.Editor
{
    /// <summary>
    /// Deterministic Wave 4 editor setup utility: attaches plugin adapters to migrated
    /// environment prefabs, renders crisp thumbnails, and writes VirtualEnvironmentCatalog
    /// + descriptor ScriptableObjects under Assets/Resources/Environments/.
    /// </summary>
    public static class VirtualEnvironmentSetup
    {
        const string CatalogAssetPath = "Assets/Resources/Environments/VirtualEnvironmentCatalog.asset";
        const string DescriptorsFolder = "Assets/Resources/Environments/Descriptors";
        const string ThumbnailsFolder = "Assets/Resources/Environments/Thumbnails";
        const string CrystalGrottoPrefabPath = "Assets/Resources/Environments/CrystalGrotto/CrystalGrotto.prefab";
        const string CloudSeaPrefabPath = "Assets/Resources/Environments/CloudSea/CloudSea.prefab";
        const string ObsidianLakePrefabPath = "Assets/Resources/Environments/ObsidianLake/ObsidianLake.prefab";
        const string MistMeadowWheatPrefabPath = "Assets/Resources/Environments/MistMeadowWheat/MistMeadowWheat.prefab";
        const string MistMeadowPrefabPath = "Assets/Resources/Environments/MistMeadow/MistMeadow.prefab";

        [MenuItem("ABPlayer/Environments/Build Full Catalog & Bindings")]
        public static void BuildAllEnvironmentsCatalogAndBindings()
        {
            EnsureFolder("Assets/Resources");
            EnsureFolder("Assets/Resources/Environments");
            EnsureFolder(DescriptorsFolder);
            EnsureFolder(ThumbnailsFolder);

            BindEnvironmentAdapter<CrystalGrottoAdapter>(CrystalGrottoPrefabPath);
            BindEnvironmentAdapter<CloudSeaAdapter>(CloudSeaPrefabPath);
            BindEnvironmentAdapter<ObsidianLakeAdapter>(ObsidianLakePrefabPath);
            BindEnvironmentAdapter<MistMeadowWheatAdapter>(MistMeadowWheatPrefabPath);
            BindEnvironmentAdapter<MistMeadowAdapter>(MistMeadowPrefabPath);

            Sprite grottoThumb = RenderEnvironmentThumbnail(
                CrystalGrottoPrefabPath,
                ThumbnailsFolder + "/crystal-grotto.png",
                new Vector3(0f, 1.6f, 0f),
                Quaternion.Euler(4f, 0f, 0f),
                new Color(0.015f, 0.035f, 0.06f, 1f),
                inst =>
                {
                    var glow = inst.GetComponentInChildren<CrystalGrotto.GrottoGlow>(true);
                    if (glow) glow.Pose(3.5f, 0.25f, 0.22f, 2.2f, 0.55f);
                });

            Sprite cloudThumb = RenderEnvironmentThumbnail(
                CloudSeaPrefabPath,
                ThumbnailsFolder + "/cloud-sea.png",
                new Vector3(0f, 1.65f, 0f),
                Quaternion.Euler(9f, 48f, 0f),
                new Color(0.18f, 0.14f, 0.22f, 1f),
                inst =>
                {
                    var sky = inst.GetComponentInChildren<CloudSea.CloudSky>(true);
                    if (sky) sky.Publish(14f);
                });

            Sprite lakeThumb = RenderEnvironmentThumbnail(
                ObsidianLakePrefabPath,
                ThumbnailsFolder + "/obsidian-lake.png",
                new Vector3(0f, 1.6f, 0f),
                Quaternion.Euler(-6f, 12f, 0f),
                new Color(0.01f, 0.02f, 0.035f, 1f),
                inst =>
                {
                    var lake = inst.GetComponentInChildren<ObsidianLake.LakeSky>(true);
                    if (lake) lake.Render(22f);
                });

            var (wheatThumb, meadowThumb) = RenderMeadows();

            var passthrough = UpsertDescriptor(DescriptorsFolder + "/passthrough.asset", d =>
            {
                d.id = VirtualEnvironmentDescriptor.PassthroughId;
                d.displayName = "透视空间";
                d.subtitle = "真实房间 · MR 沉浸染光";
                d.isPassthrough = true;
                d.sortOrder = 0;
                d.accentColor = new Color(0.86f, 0.91f, 0.99f, 1f);
                d.transitionVeilColor = new Color(0.05f, 0.07f, 0.11f, 1f);
                d.thumbnail = null;
                d.resourcesPrefabPath = "";
                d.supportsFilmLink = false;
                d.requiresFilmMirrorTexture = false;
                d.usesAmbientFilmTint = false;
                d.glassExposure = 1.0f;
                d.hasReverb = false;
            });

            var grotto = UpsertDescriptor(DescriptorsFolder + "/crystal-grotto.asset", d =>
            {
                d.id = "crystal-grotto";
                d.displayName = "生物荧光晶洞";
                d.subtitle = "潭水倒影 · 晶簇光波";
                d.isPassthrough = false;
                d.sortOrder = 10;
                d.accentColor = new Color(0.24f, 0.85f, 0.92f, 1f);
                d.transitionVeilColor = new Color(0.025f, 0.065f, 0.105f, 1f);
                d.thumbnail = grottoThumb;
                d.resourcesPrefabPath = "Environments/CrystalGrotto/CrystalGrotto";
                d.supportsFilmLink = true;
                d.requiresFilmMirrorTexture = true;
                d.filmMirrorSize = new Vector2Int(256, 144);
                d.usesAmbientFilmTint = false;
                d.glassExposure = 1.65f;
                d.hasReverb = true;
                d.reverbName = "生物荧光晶洞";
                d.reverbRoomDb = -10.5f;
                d.reverbDecay = 2.05f;
                d.reverbDampHz = 4600f;
                d.reverbSize = 1.35f;
            });

            var cloudSea = UpsertDescriptor(DescriptorsFolder + "/cloud-sea.asset", d =>
            {
                d.id = "cloud-sea";
                d.displayName = "无边晚霞云海";
                d.subtitle = "暮色流云 · 浮石映光";
                d.isPassthrough = false;
                d.sortOrder = 20;
                d.accentColor = new Color(0.98f, 0.68f, 0.44f, 1f);
                d.transitionVeilColor = new Color(0.13f, 0.08f, 0.10f, 1f);
                d.thumbnail = cloudThumb;
                d.resourcesPrefabPath = "Environments/CloudSea/CloudSea";
                d.supportsFilmLink = true;
                d.requiresFilmMirrorTexture = true;
                d.filmMirrorSize = new Vector2Int(256, 144);
                d.usesAmbientFilmTint = false;
                d.glassExposure = 1.05f;
                d.hasReverb = true;
                d.reverbName = "无边晚霞云海";
                d.reverbRoomDb = -18.0f;
                d.reverbDecay = 1.35f;
                d.reverbDampHz = 6200f;
                d.reverbSize = 1.75f;
            });

            var obsidianLake = UpsertDescriptor(DescriptorsFolder + "/obsidian-lake.asset", d =>
            {
                d.id = "obsidian-lake";
                d.displayName = "黑曜石极光湖";
                d.subtitle = "极光星穹 · 镜面水影";
                d.isPassthrough = false;
                d.sortOrder = 30;
                d.accentColor = new Color(0.28f, 0.92f, 0.68f, 1f);
                d.transitionVeilColor = new Color(0.018f, 0.045f, 0.055f, 1f);
                d.thumbnail = lakeThumb;
                d.resourcesPrefabPath = "Environments/ObsidianLake/ObsidianLake";
                d.supportsFilmLink = true;
                d.requiresFilmMirrorTexture = true;
                d.filmMirrorSize = new Vector2Int(384, 216);
                d.usesAmbientFilmTint = false;
                d.glassExposure = 1.85f;
                d.hasReverb = true;
                d.reverbName = "黑曜石极光湖";
                d.reverbRoomDb = -14.5f;
                d.reverbDecay = 1.85f;
                d.reverbDampHz = 5400f;
                d.reverbSize = 1.65f;
            });

            var mistMeadowWheat = UpsertDescriptor(DescriptorsFolder + "/mist-meadow-wheat.asset", d =>
            {
                d.id = "mist-meadow-wheat";
                d.displayName = "雾气麦浪草原";
                d.subtitle = "晨风金浪 · 远山薄雾";
                d.isPassthrough = false;
                d.sortOrder = 40;
                d.accentColor = new Color(0.92f, 0.82f, 0.36f, 1f);
                d.transitionVeilColor = new Color(0.11f, 0.15f, 0.14f, 1f);
                d.thumbnail = wheatThumb;
                d.resourcesPrefabPath = "Environments/MistMeadowWheat/MistMeadowWheat";
                d.supportsFilmLink = true;
                d.requiresFilmMirrorTexture = false;
                d.usesAmbientFilmTint = true;
                d.glassExposure = 0.85f;
                d.hasReverb = true;
                d.reverbName = "雾气麦浪草原";
                d.reverbRoomDb = -19.5f;
                d.reverbDecay = 0.95f;
                d.reverbDampHz = 6800f;
                d.reverbSize = 1.45f;
            });

            var mistMeadow = UpsertDescriptor(DescriptorsFolder + "/mist-meadow.asset", d =>
            {
                d.id = "mist-meadow";
                d.displayName = "雾气草原";
                d.subtitle = "阴天晨露 · 贴地白雾";
                d.isPassthrough = false;
                d.sortOrder = 50;
                d.accentColor = new Color(0.58f, 0.82f, 0.60f, 1f);
                d.transitionVeilColor = new Color(0.09f, 0.12f, 0.12f, 1f);
                d.thumbnail = meadowThumb;
                d.resourcesPrefabPath = "Environments/MistMeadow/MistMeadow";
                d.supportsFilmLink = true;
                d.requiresFilmMirrorTexture = false;
                d.usesAmbientFilmTint = true;
                d.glassExposure = 0.88f;
                d.hasReverb = true;
                d.reverbName = "雾气草原";
                d.reverbRoomDb = -19.0f;
                d.reverbDecay = 1.05f;
                d.reverbDampHz = 5800f;
                d.reverbSize = 1.40f;
            });

            var catalog = AssetDatabase.LoadAssetAtPath<VirtualEnvironmentCatalog>(CatalogAssetPath);
            if (!catalog)
            {
                catalog = ScriptableObject.CreateInstance<VirtualEnvironmentCatalog>();
                AssetDatabase.CreateAsset(catalog, CatalogAssetPath);
            }
            catalog.environments.Clear();
            catalog.environments.Add(passthrough);
            catalog.environments.Add(grotto);
            catalog.environments.Add(cloudSea);
            catalog.environments.Add(obsidianLake);
            catalog.environments.Add(mistMeadowWheat);
            catalog.environments.Add(mistMeadow);
            PelagicBuilder.Append(catalog);
            FixedVenueBuilder.AppendVenues(catalog);
            EditorUtility.SetDirty(catalog);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log($"[VirtualEnvironmentSetup] Built full catalog ({catalog.environments.Count} entries) at {CatalogAssetPath}");
        }

        // Backwards-compatible entrypoint alias.
        public static void BuildPilotCatalogAndBindings() => BuildAllEnvironmentsCatalogAndBindings();

        static void BindEnvironmentAdapter<TAdapter>(string prefabPath) where TAdapter : VirtualEnvironmentAdapter
        {
            var root = PrefabUtility.LoadPrefabContents(prefabPath);
            if (!root) throw new FileNotFoundException("Missing environment prefab at " + prefabPath);
            try
            {
                if (!root.GetComponent<TAdapter>())
                    root.AddComponent<TAdapter>();
                PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        static VirtualEnvironmentDescriptor UpsertDescriptor(string path, System.Action<VirtualEnvironmentDescriptor> configure)
        {
            var asset = AssetDatabase.LoadAssetAtPath<VirtualEnvironmentDescriptor>(path);
            if (!asset)
            {
                asset = ScriptableObject.CreateInstance<VirtualEnvironmentDescriptor>();
                AssetDatabase.CreateAsset(asset, path);
            }
            configure(asset);
            EditorUtility.SetDirty(asset);
            return asset;
        }

        internal static (Sprite, Sprite) RenderMeadows()
        {
            Sprite wheatThumb = RenderEnvironmentThumbnail(
                MistMeadowWheatPrefabPath,
                ThumbnailsFolder + "/mist-meadow-wheat.png",
                new Vector3(0f, 1.6f, 0f),
                Quaternion.Euler(6f, 22f, 0f),
                new Color(0.32f, 0.52f, 0.66f, 1f),
                inst =>
                {
                    var wheat = inst.GetComponentInChildren<MistMeadowWheat.WheatMeadowController>(true);
                    if (wheat)
                    {
                        wheat.ResetRuntimeAtmosphere();
                        wheat.SetManualTime(6f);
                        wheat.ApplyGlobals();
                    }
                });

            Sprite meadowThumb = RenderEnvironmentThumbnail(
                MistMeadowPrefabPath,
                ThumbnailsFolder + "/mist-meadow.png",
                new Vector3(0f, 1.55f, 0f),
                Quaternion.Euler(8f, 18f, 0f),
                new Color(0.45f, 0.52f, 0.54f, 1f),
                inst =>
                {
                    var fog = inst.GetComponentInChildren<MistMeadow.MeadowFogSettings>(true);
                    if (fog) fog.ResetRuntimeAtmosphere();
                });
            return (wheatThumb, meadowThumb);
        }

        static Sprite RenderEnvironmentThumbnail(
            string prefabPath,
            string pngAssetPath,
            Vector3 eyePos,
            Quaternion eyeRot,
            Color clearBg,
            System.Action<GameObject> beforeRender)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            if (!prefab) return null;

            int scale = prefabPath == MistMeadowPrefabPath || prefabPath == MistMeadowWheatPrefabPath ? 3 : 1;
            int w = 320 * scale;
            int h = 140 * scale;
            const int tempLayer = VirtualEnvironmentManager.EnvironmentRenderLayer;

            var previewScene = UnityEditor.SceneManagement.EditorSceneManager.NewPreviewScene();
            GameObject instance = null;
            GameObject camGo = null;
            Camera cam = null;
            RenderTexture rt = null;
            Texture2D tex = null;
            try
            {
                instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, previewScene);
                instance.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                VirtualEnvironmentAdapter.SetLayerRecursively(instance, tempLayer);

                beforeRender?.Invoke(instance);

                camGo = new GameObject("ThumbnailCam");
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(camGo, previewScene);
                camGo.transform.SetPositionAndRotation(eyePos, eyeRot);
                cam = camGo.AddComponent<Camera>();
                cam.scene = previewScene;
                cam.cullingMask = 1 << tempLayer;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = clearBg;
                cam.fieldOfView = 62f;
                cam.nearClipPlane = 0.1f;
                cam.farClipPlane = 950f;
                cam.allowHDR = false;

                rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                rt.Create();
                cam.targetTexture = rt;
                cam.Render();

                var prev = RenderTexture.active;
                RenderTexture.active = rt;
                tex = new Texture2D(w, h, TextureFormat.RGB24, false, false);
                tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                tex.Apply();
                RenderTexture.active = prev;

                byte[] png = tex.EncodeToPNG();
                string diskPath = Path.GetFullPath(pngAssetPath);
                Directory.CreateDirectory(Path.GetDirectoryName(diskPath));
                File.WriteAllBytes(diskPath, png);
            }
            finally
            {
                if (cam) cam.targetTexture = null;
                if (tex) Object.DestroyImmediate(tex);
                if (rt) { rt.Release(); Object.DestroyImmediate(rt); }
                if (camGo) Object.DestroyImmediate(camGo);
                if (instance) Object.DestroyImmediate(instance);
                UnityEditor.SceneManagement.EditorSceneManager.ClosePreviewScene(previewScene);
            }

            AssetDatabase.ImportAsset(pngAssetPath, ImportAssetOptions.ForceUpdate);
            var importer = AssetImporter.GetAtPath(pngAssetPath) as TextureImporter;
            if (importer)
            {
                importer.textureType = TextureImporterType.Sprite;
                importer.spriteImportMode = SpriteImportMode.Single;
                importer.mipmapEnabled = false;
                importer.sRGBTexture = true;
                importer.textureCompression = TextureImporterCompression.Compressed;
                importer.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<Sprite>(pngAssetPath);
        }

        static void EnsureFolder(string assetPath)
        {
            if (AssetDatabase.IsValidFolder(assetPath)) return;
            string parent = Path.GetDirectoryName(assetPath).Replace('\\', '/');
            string leaf = Path.GetFileName(assetPath);
            if (!AssetDatabase.IsValidFolder(parent)) EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, leaf);
        }
    }
}
