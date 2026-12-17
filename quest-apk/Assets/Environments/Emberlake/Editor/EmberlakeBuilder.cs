using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ABPlayer.Editor
{
    public static partial class FixedVenueBuilder
    {
        const string CampArt = "Assets/Environments/Emberlake/";
        const string CampId = "emberlake";

        [MenuItem("ABPlayer/Environments/Rebuild Emberlake only")]
        public static void BuildEmberlake()
        {
            BakeEmberlake();
            var catalog = AssetDatabase.LoadAssetAtPath<VirtualEnvironmentCatalog>(Library+"VirtualEnvironmentCatalog.asset");
            AppendVenues(catalog);
            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssets();
            if (Application.isBatchMode) EditorApplication.Exit(0);
        }

        static void BakeEmberlake()
        {
            foreach (string map in new[] { "surfaces", "soil", "tarn", "forest", "flow", "shadow", "spruce" })
            {
                var tex = (TextureImporter)AssetImporter.GetAtPath(CampArt+map+".png");
                tex.textureType = TextureImporterType.Default;
                tex.sRGBTexture = map != "shadow" && map != "flow";
                tex.alphaSource = map == "spruce" ? TextureImporterAlphaSource.FromInput : TextureImporterAlphaSource.None;
                tex.alphaIsTransparency = map == "spruce";
                tex.wrapMode = map == "flow" ? TextureWrapMode.Repeat :
                               map == "soil" ? TextureWrapMode.Mirror : TextureWrapMode.Clamp;
                tex.mipmapEnabled = true;
                tex.isReadable = false;
                tex.anisoLevel = map is "soil" or "shadow" ? 4 : 2;
                tex.npotScale = TextureImporterNPOTScale.ToLarger;
                // The dome and its reflection share one map. Blend adjacent mips
                // so small stars don't pop between levels as the viewer turns.
                bool panorama = map == "tarn";
                tex.maxTextureSize = panorama ? 8192 : 2048;
                if (panorama) tex.filterMode = FilterMode.Trilinear;
                var android = tex.GetPlatformTextureSettings("Android");
                android.overridden = true;
                android.maxTextureSize = tex.maxTextureSize;
                android.format = panorama ? TextureImporterFormat.ASTC_8x8 :
                                 map == "flow" ? TextureImporterFormat.ASTC_4x4 : TextureImporterFormat.ASTC_6x6;
                tex.SetPlatformTextureSettings(android);
                tex.SaveAndReimport();
            }
            const string source = CampArt+"Emberlake.abshow";
            AssetDatabase.ImportAsset(source, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(source);
            var mats = AssetDatabase.LoadAllAssetsAtPath(source).OfType<Material>().OrderBy(m=>m.name).ToArray();
            if (!mesh || mats.Length != mesh.subMeshCount || mats.Any(m=>!m.shader || ShaderUtil.ShaderHasError(m.shader)))
                throw new InvalidDataException("Invalid Emberlake lighting or mesh");
            var scene = EditorSceneManager.NewPreviewScene();
            try
            {
                var root = new GameObject("Emberlake");
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root,scene);
                var venue = root.AddComponent<FixedVenueAdapter>();
                venue.room = AddMesh(root,mesh);
                venue.room.sharedMaterials = mats;
                var screen = new GameObject("FixedScreen");
                screen.transform.SetParent(root.transform,false);
                float scale = FixedVenueAdapter.ScreenScaleFor(CampId);
                screen.transform.localPosition = FixedVenueAdapter.ScreenCenterFor(CampId);
                screen.transform.localScale = new Vector3(FixedVenueAdapter.Width*scale,FixedVenueAdapter.Height*scale,1);
                venue.panel = AddMesh(screen,Resources.GetBuiltinResource<Mesh>("Quad.fbx"));
                venue.panel.enabled = false;
                venue.panel.sharedMaterials = Array.Empty<Material>();
                if (!AssetDatabase.IsValidFolder(Library+"Emberlake"))
                    AssetDatabase.CreateFolder(Library.TrimEnd('/'),"Emberlake");
                const string prefab = Library+"Emberlake/Emberlake.prefab";
                PrefabUtility.SaveAsPrefabAsset(root,prefab,out bool saved);
                if (!saved) throw new IOException(prefab);

                var cam = new GameObject("Seated preview").AddComponent<Camera>();
                cam.transform.SetParent(root.transform,false);
                cam.scene = scene;
                cam.transform.localPosition = Vector3.up*FixedVenueAdapter.EyeHeight;
                cam.enabled = false;
                cam.nearClipPlane = .045f;
                cam.farClipPlane = 80f;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = Color.black;
                const string thumb = Library+"Thumbnails/emberlake.png";
                var props = new MaterialPropertyBlock();
                props.SetFloat("_CampClock",2.2f);
                venue.room.SetPropertyBlock(props);
                Capture(cam,thumb,528,174,42,12,-32);
                const string path = Library+"Descriptors/emberlake.asset";
                var d = AssetDatabase.LoadAssetAtPath<VirtualEnvironmentDescriptor>(path);
                if (!d)
                {
                    d = ScriptableObject.CreateInstance<VirtualEnvironmentDescriptor>();
                    AssetDatabase.CreateAsset(d,path);
                }
                d.id = CampId;
                d.displayName = "松湖夜火";
                d.subtitle = "湖畔露营 · 固定银幕";
                d.thumbnail = Thumbnail(thumb);
                d.sortOrder = 120;
                d.accentColor = new Color(1f,.58f,.27f);
                d.transitionVeilColor = new Color(.035f,.055f,.088f);
                d.resourcesPrefabPath = "Environments/Emberlake/Emberlake";
                d.usesAmbientFilmTint = d.supportsFilmLink = true;
                d.requiresFilmMirrorTexture = d.hasReverb = false;
                EditorUtility.SetDirty(d);
                CaptureCamp(cam,venue,props);
                Debug.Log($"[Emberlake] {mesh.vertexCount} vertices, {mats.Length} batches");
            }
            finally { EditorSceneManager.ClosePreviewScene(scene); }
        }

        static void CaptureCamp(Camera cam, FixedVenueAdapter venue, MaterialPropertyBlock props)
        {
            string dir = Environment.GetEnvironmentVariable("ABPLAYER_VERIFY_SCRATCH");
            if (string.IsNullOrEmpty(dir)) return;
            Directory.CreateDirectory(dir);
            void Shot(string id,float fov,float pitch,float yaw=0) =>
                Capture(cam,Path.Combine(dir,"Unity-"+id+".png"),1664,936,fov,pitch,yaw);
            Shot("Idle",75,3);
            Shot("Sky",56,-16,5);
            Shot("Hearth",50,19,-39);
            Shot("Pines",78,3,163);
            string frame = Environment.GetEnvironmentVariable("ABPLAYER_VENUE_FRAME");
            if (!File.Exists(frame)) return;
            var sample = new Texture2D(2,2);
            var mat = new Material(Shader.Find("Unlit/Texture"));
            try
            {
                if (!sample.LoadImage(File.ReadAllBytes(frame))) throw new InvalidDataException(frame);
                mat.mainTexture = sample;
                venue.panel.sharedMaterial = mat;
                venue.panel.enabled = true;
                props.SetFloat("_BroadcastLive",1);
                props.SetVector("_VenueLighting",new Vector4(.087f,.13f,.18f,.61f));
                venue.room.SetPropertyBlock(props);
                Shot("Front",72,2);
                Shot("Tent",63,8,-58);
                Shot("Table",61,15,47);
                string checks = Environment.GetEnvironmentVariable("ABPLAYER_CAMP_CHECKS");
                if (!string.IsNullOrEmpty(checks)) CaptureCampLights(cam,venue,checks);
                string movie = Environment.GetEnvironmentVariable("ABPLAYER_CAMP_MOVIE");
                if (!string.IsNullOrEmpty(movie)) CampMovie(cam,venue,props,movie);
            }
            finally { Object.DestroyImmediate(mat); Object.DestroyImmediate(sample); }
        }

        static void CaptureCampLights(Camera cam, FixedVenueAdapter venue,string dir)
        {
            Directory.CreateDirectory(dir);
            var block = new MaterialPropertyBlock();
            block.SetFloat("_BroadcastLive",1);
            void Read(string name, Color c, float t)
            {
                block.SetFloat("_CampClock",t);
                block.SetVector("_VenueLighting",new Vector4(c.r,c.g,c.b,.61f));
                venue.room.SetPropertyBlock(block);
                Capture(cam,Path.Combine(dir,name+".png"),832,468,72,2);
            }
            // Hold time and the screen image fixed so the difference is only
            // bounced light. Sample the first 90 Hz frame and the steady state.
            Read("black",Color.black,2.2f);
            foreach (var (name,target) in new[] { ("white",Color.white),("red",Color.red),("blue",Color.blue) })
            {
                Color c=Color.black;
                for (int i=1;i<=540;++i)
                {
                    c = FixedVenueAdapter.FilterCampLight(c,target,1f/90f);
                    if (i==1 || i==45 || i==540) Read(name+i,c,2.2f);
                }
            }
            for (int i=0;i<72;++i) Read($"fire{i:D2}",Color.black,2.2f+i/30f);
        }

        // Optional deterministic turntable from the same shader and geometry. Stream
        // straight to ffmpeg so the editor never fills the project with frame files.
        static void CampMovie(Camera cam, FixedVenueAdapter venue, MaterialPropertyBlock props,string path)
        {
            const int w=1600, h=900, fps=30;
            var rt = RenderTexture.GetTemporary(w,h,24,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Default,4);
            var texture = new Texture2D(w,h,TextureFormat.RGB24,false);
            var old = RenderTexture.active;
            try
            {
                using var ff = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName="ffmpeg",
                    Arguments=$"-nostdin -hide_banner -loglevel error -y -f rawvideo -s {w}x{h} -r {fps} -pix_fmt rgb24 -i - -vf vflip -an -c:v libx264 -crf 15 -preset fast -pix_fmt yuv420p -movflags +faststart \"{path}\"",
                    UseShellExecute=false, RedirectStandardInput=true, CreateNoWindow=true
                });
                cam.targetTexture=rt;
                cam.aspect=(float)w/h;
                using (var stream=ff.StandardInput.BaseStream)
                {
                    for (int i=0;i<fps*18;++i)
                    {
                        float t=(float)i/fps;
                        float Ease(float a,float b) => Mathf.SmoothStep(0,1,Mathf.InverseLerp(a,b,t));
                        float left=Ease(2,5)-Ease(8,11);
                        float right=Ease(10,13)-Ease(14,17);
                        cam.fieldOfView=72-17*left-8*right;
                        cam.transform.localRotation=Quaternion.Euler(2+15*left+12*right,-46*left+47*right,0);
                        props.SetFloat("_CampClock",2.2f+t);
                        venue.room.SetPropertyBlock(props);
                        cam.Render();
                        RenderTexture.active=rt;
                        texture.ReadPixels(new Rect(0,0,w,h),0,0,false);
                        var pixels=texture.GetRawTextureData();
                        stream.Write(pixels,0,pixels.Length);
                    }
                }
                ff.WaitForExit();
                if (ff.ExitCode!=0) throw new IOException("Camp preview encode failed");
            }
            finally
            {
                cam.targetTexture=null;
                RenderTexture.active=old;
                RenderTexture.ReleaseTemporary(rt);
                Object.DestroyImmediate(texture);
            }
        }
    }
}
