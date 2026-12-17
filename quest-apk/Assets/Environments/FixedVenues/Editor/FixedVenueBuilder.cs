using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ABPlayer.Editor
{
    public static partial class FixedVenueBuilder
    {
        const string Art = "Assets/Environments/FixedVenues/";
        const string Library = "Assets/Resources/Environments/";
        static readonly string[] Ids = { "exhibit-07", "table-08", "on-air", "rain-crossing", "lecture-301", "starsea", "emberlake" };

        public static void AppendVenues(VirtualEnvironmentCatalog catalog)
        {
            foreach (var id in Ids)
            {
                var d = AssetDatabase.LoadAssetAtPath<VirtualEnvironmentDescriptor>(Library+"Descriptors/"+id+".asset");
                if (!d) throw new InvalidOperationException("Rebuild fixed venues before rebuilding the catalog");
                if (!catalog.environments.Contains(d)) catalog.environments.Add(d);
            }
        }

        [MenuItem("ABPlayer/Environments/Rebuild fixed venues")]
        public static void Build()
        {
            var surfaces = MaterialFor("Surfaces");
            var drape = MaterialFor("Drape");
            foreach (var id in Ids)
            {
                if (id=="starsea") BakeStarsea();
                else if (id=="emberlake") BakeEmberlake();
                else Bake(id, surfaces, drape);
            }
            var catalog = AssetDatabase.LoadAssetAtPath<VirtualEnvironmentCatalog>(Library+"VirtualEnvironmentCatalog.asset");
            AppendVenues(catalog);
            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssets();
            Debug.Log("[FixedVenue] Catalog saved");
            if (Application.isBatchMode) EditorApplication.Exit(0);
        }

        static Texture2D TextureFor(string name, int size)
        {
            var path = Art+name+".jpg";
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.maxTextureSize = size;
            importer.textureType = TextureImporterType.Default;
            // Android fell back to RGBA32 for mipmapped non-power-of-two photos
            // even with an ASTC override. UVs are normalized, so resampling each
            // axis independently keeps the screen and the prop silhouettes aligned.
            bool front = name.EndsWith("Light",StringComparison.Ordinal) || name=="LectureBoards";
            bool projected = front || name.EndsWith("Desk",StringComparison.Ordinal) || name.EndsWith("Walls",StringComparison.Ordinal);
            importer.npotScale = front ? TextureImporterNPOTScale.ToLarger : TextureImporterNPOTScale.ToNearest;
            importer.sRGBTexture = true;
            importer.wrapMode = TextureWrapMode.Clamp;
            importer.mipmapEnabled = true;
            importer.isReadable = false;
            importer.anisoLevel = projected ? 4 : 2;
            if (projected) importer.mipmapFilter = TextureImporterMipFilter.KaiserFilter;
            var android = importer.GetPlatformTextureSettings("Android");
            android.overridden = true;
            android.format = projected ? TextureImporterFormat.ASTC_6x6 : TextureImporterFormat.ASTC_8x8;
            android.maxTextureSize = size;
            importer.SetPlatformTextureSettings(android);
            importer.SaveAndReimport();
            var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (!texture || !Mathf.IsPowerOfTwo(texture.width) || !Mathf.IsPowerOfTwo(texture.height))
                throw new InvalidDataException("Fixed venue texture must have power-of-two dimensions: " + path);
            Debug.Log($"[FixedVenue] {name} {texture.width}x{texture.height} {texture.format}");
            return texture;
        }

        static Material MaterialFor(string name, bool registered=false)
        {
            bool lecture = name == "Lecture301";
            var texture = lecture ? TextureFor("LectureSurfaces",2048) :
                registered ? AssetDatabase.LoadAssetAtPath<Texture2D>(Art+"Surfaces.jpg") :
                TextureFor(name=="WeddingSurfaces" ? "Surfaces" : name, name=="Banquet" ? 1024 : 2048);
            var asset = Art+name+".mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(asset);
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(Art+(lecture?"Lecture":registered?"RegisteredVenue":"Venue")+".shader");
            if (!shader) throw new Exception("Missing venue shader for "+name);
            if (ShaderUtil.ShaderHasError(shader))
                throw new Exception(shader.name+" failed: "+string.Join("\n",Array.ConvertAll(
                    ShaderUtil.GetShaderMessages(shader),m=>m.platform+" "+m.line+" "+m.message)));
            if (!mat)
            {
                mat = new Material(shader);
                AssetDatabase.CreateAsset(mat,asset);
            }
            mat.shader = shader;
            mat.mainTexture = texture;
            if (lecture)
            {
                mat.SetTexture("_Boards",TextureFor("LectureBoards",4096));
                var sun = AssetDatabase.LoadAssetAtPath<Texture2D>(Art+name+".abvenue");
                if (!sun) throw new InvalidDataException("Missing classroom sunlight bake");
                mat.SetTexture("_SunDepth",sun);
                mat.SetVector("_Window",VenueGeometry.WindowProjection);
            }
            EditorUtility.SetDirty(mat);
            return mat;
        }

        static MeshRenderer AddMesh(GameObject go,Mesh mesh)
        {
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.lightProbeUsage = LightProbeUsage.Off;
            renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            renderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            return renderer;
        }

        static void Bake(string id,Material surfaces,Material drape)
        {
            var plate = VenuePlate.For(id);
            bool wedding = id=="table-08";
            var (name,title,subtitle,order,accent,veil,reverb,db,decay,size) = id switch
            {
                "exhibit-07" => ("Exhibit07","证物 07","休庭期间",60,new Color(1,.79f,.5f),new Color(.12f,.075f,.047f),"审判庭",-21,.98f,.94f),
                "table-08" => ("Table08","八号桌","婚宴厅",70,new Color(1,.53f,.29f),new Color(.16f,.021f,.034f),"婚宴厅",-19,1.38f,1.14f),
                "on-air" => ("OnAir","ON AIR","直播总控室",80,new Color(1,.26f,.19f),new Color(.058f,.068f,.088f),"直播总控室",-30,.32f,.46f),
                "rain-crossing" => ("RainCrossing","对街巨幕","雨夜商圈",90,new Color(.39f,.77f,1),new Color(.046f,.087f,.12f),"临窗餐座",-25,.54f,.64f),
                "lecture-301" => ("Lecture301","三教 301","多媒体教室",100,new Color(.41f,.84f,.75f),new Color(.078f,.115f,.10f),"多媒体教室",-23,.74f,.83f),
                _ => throw new InvalidDataException(id)
            };
            string path = Art+name+".abvenue";
            AssetDatabase.ImportAsset(path,ImportAssetOptions.ForceSynchronousImport|ImportAssetOptions.ForceUpdate);
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            if (!mesh) throw new InvalidDataException(path);
            int triangles=0;
            for (int i=0;i<mesh.subMeshCount;i++) triangles+=(int)mesh.GetIndexCount(i)/3;
            Debug.Log($"[FixedVenue] {id} {mesh.vertexCount} verts {triangles} triangles {mesh.subMeshCount} opaque draws");
            var scene = EditorSceneManager.NewPreviewScene();
            try
            {
                var room = new GameObject(name);
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(room,scene);
                var adapter = room.AddComponent<FixedVenueAdapter>();
                adapter.room = AddMesh(room,mesh);
                if (id=="lecture-301")
                    adapter.room.sharedMaterial = MaterialFor(name);
                else
                {
                    string prefix = plate.Valid ? name : wedding ? "Banquet" : "Exhibit";
                    var light = TextureFor(prefix+"Light",4096);
                    var desk = plate.Valid ? null : TextureFor(prefix+"Desk",4096);
                    var depth = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                    if (!light || !depth || (!plate.Valid && !desk)) throw new InvalidDataException("Missing lighting bake for "+id);
                    var materials = plate.Valid ? new[]{MaterialFor(name,true)} :
                        wedding ? new[]{MaterialFor("WeddingSurfaces"),drape,MaterialFor("Banquet")} : new[]{surfaces};
                    foreach (var mat in materials)
                    {
                        mat.SetTexture("_SeatLight",light);
                        if (plate.Valid)
                        {
                            mat.SetVector("_Projection",plate.Projection);
                            mat.SetFloat("_Street",plate.Studio ? 0f : 1f);
                            mat.SetTexture("_Walls",TextureFor(name+"Walls",4096));
                        }
                        else mat.SetTexture("_DeskLight",desk);
                        mat.SetTexture("_SeatDepth",depth);
                        EditorUtility.SetDirty(mat);
                    }
                    adapter.room.sharedMaterials = materials;
                }
                var screen = new GameObject("FixedScreen");
                screen.transform.SetParent(room.transform,false);
                float scale = FixedVenueAdapter.ScreenScaleFor(id);
                screen.transform.localPosition = FixedVenueAdapter.ScreenCenterFor(id);
                screen.transform.localScale = new Vector3(FixedVenueAdapter.Width * scale, FixedVenueAdapter.Height * scale,1);
                adapter.panel = AddMesh(screen,Resources.GetBuiltinResource<Mesh>("Quad.fbx"));
                adapter.panel.enabled = false;
                adapter.panel.sharedMaterials = Array.Empty<Material>();
                string folder = Library+name;
                if (!AssetDatabase.IsValidFolder(folder)) AssetDatabase.CreateFolder(Library.TrimEnd('/'),name);
                PrefabUtility.SaveAsPrefabAsset(room,folder+"/"+name+".prefab",out bool saved);
                if (!saved) throw new IOException(folder);

                var cam = new GameObject("Seated preview").AddComponent<Camera>();
                cam.transform.SetParent(room.transform,false);
                cam.scene = scene;
                cam.transform.localPosition = Vector3.up * FixedVenueAdapter.EyeHeight;
                cam.enabled = false;
                cam.nearClipPlane = .04f;
                cam.farClipPlane = 40f;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = Color.black;
                string thumbPath = Library+"Thumbnails/"+id+".png";
                Capture(cam,thumbPath,528,174,47,-4f);
                var thumb = Thumbnail(thumbPath);
                var descriptorPath = Library+"Descriptors/"+id+".asset";
                var d = AssetDatabase.LoadAssetAtPath<VirtualEnvironmentDescriptor>(descriptorPath);
                if (!d)
                {
                    d = ScriptableObject.CreateInstance<VirtualEnvironmentDescriptor>();
                    AssetDatabase.CreateAsset(d,descriptorPath);
                }
                d.id = id;
                d.displayName = title;
                d.subtitle = subtitle+" · 固定银幕";
                d.thumbnail = thumb;
                d.sortOrder = order;
                d.accentColor = accent;
                d.transitionVeilColor = veil;
                d.resourcesPrefabPath = "Environments/"+name+"/"+name;
                d.usesAmbientFilmTint = d.supportsFilmLink = true;
                d.requiresFilmMirrorTexture = false;
                d.hasReverb = true;
                d.reverbName = reverb;
                d.reverbRoomDb = db;
                d.reverbDecay = decay;
                d.reverbDampHz = wedding?4300:5100;
                d.reverbSize = size;
                EditorUtility.SetDirty(d);
                Preview(cam,adapter,name,plate);
            }
            finally { EditorSceneManager.ClosePreviewScene(scene); }
        }

        static void Preview(Camera cam,FixedVenueAdapter venue,string name,VenuePlate plate)
        {
            var dir = Environment.GetEnvironmentVariable("ABPLAYER_VERIFY_SCRATCH");
            if (string.IsNullOrEmpty(dir)) return;
            Directory.CreateDirectory(dir);
            string frame = Environment.GetEnvironmentVariable("ABPLAYER_VENUE_FRAME");
            var texture = new Texture2D(2,2);
            var material = new Material(Shader.Find("Unlit/Texture"));
            try
            {
                if (!string.IsNullOrEmpty(frame) && texture.LoadImage(File.ReadAllBytes(frame)))
                {
                    material.mainTexture = texture;
                    // Optional source rectangle in pixels, measured from the bottom left.
                    string rect = Environment.GetEnvironmentVariable("ABPLAYER_VENUE_FRAME_RECT");
                    if (!string.IsNullOrEmpty(rect))
                    {
                        int[] r = Array.ConvertAll(rect.Split(','),int.Parse);
                        material.mainTextureOffset = new Vector2((float)r[0]/texture.width,(float)r[1]/texture.height);
                        material.mainTextureScale = new Vector2((float)r[2]/texture.width,(float)r[3]/texture.height);
                    }
                    venue.panel.sharedMaterial = material;
                    venue.panel.enabled = true;
                }
                var props = new MaterialPropertyBlock();
                props.SetVector("_VenueLighting",new Vector4(.025f,.075f,.13f,.61f));
                if (plate.Studio) props.SetFloat("_BroadcastLive",1);
                venue.room.SetPropertyBlock(props);
                if (plate.Valid || name=="Lecture301")
                {
                    if (plate.Valid)
                    {
                        cam.projectionMatrix=plate.ReferenceCamera(cam.nearClipPlane,cam.farClipPlane);
                        Capture(cam,Path.Combine(dir,name+"-reference.png"),1360,764,75,0);
                        cam.ResetProjectionMatrix();
                    }
                    else Capture(cam,Path.Combine(dir,name+"-window.png"),1200,800,80,4,-67);
                    Capture(cam,Path.Combine(dir,name+"-rear.png"),1200,800,80,4,180);
                    Capture(cam,Path.Combine(dir,name+"-side.png"),1200,800,80,4,67);
                    if (Environment.GetEnvironmentVariable("ABPLAYER_CAPTURE_WALLS")=="1")
                    {
                        props.SetFloat("_UseWalls",0);
                        venue.room.SetPropertyBlock(props);
                        for (int face=1;face<=3;face++)
                            Capture(cam,Path.Combine(dir,name+"-wall"+face+".png"),960,1200,102.68038f,0,90f*face);
                        props.SetFloat("_UseWalls",1);
                        venue.room.SetPropertyBlock(props);
                    }
                }
                Capture(cam,Path.Combine(dir,name+".png"),1800,1200,80,1.3f);
                Capture(cam,Path.Combine(dir,name+"-desk.png"),1400,900,72,29f);
                cam.transform.localPosition += new Vector3(.16f,.065f,0);
                Capture(cam,Path.Combine(dir,name+"-lean.png"),1400,900,81,4f);
                cam.transform.localPosition = new Vector3(-.032f,FixedVenueAdapter.EyeHeight,0);
                Capture(cam,Path.Combine(dir,name+"-left.png"),1200,800,80,1.3f);
                cam.transform.localPosition = new Vector3(.032f,FixedVenueAdapter.EyeHeight,0);
                Capture(cam,Path.Combine(dir,name+"-right.png"),1200,800,80,1.3f);
                foreach (var (suffix,delta) in new[] { ("west",new Vector3(-.16f,0,0)),
                    ("east", new Vector3(.16f,0,0)), ("high",new Vector3(0,.12f,.08f)),
                    ("low",new Vector3(0,-.10f,-.06f)) })
                {
                    cam.transform.localPosition = Vector3.up * FixedVenueAdapter.EyeHeight + delta;
                    Capture(cam,Path.Combine(dir,name+"-"+suffix+".png"),1440,900,75,24f);
                }
            }
            finally
            {
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(texture);
            }
        }

        static void Capture(Camera cam,string path,int w,int h,float fov,float pitch,float yaw=0)
        {
            var old = RenderTexture.active;
            var rt = RenderTexture.GetTemporary(w,h,24,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Default,4);
            var tex = new Texture2D(w,h,TextureFormat.RGB24,false);
            try
            {
                cam.targetTexture = rt;
                cam.aspect = (float)w/h;
                cam.fieldOfView = fov;
                cam.transform.localRotation = Quaternion.Euler(pitch,yaw,0);
                cam.Render();
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0,0,w,h),0,0);
                tex.Apply();
                File.WriteAllBytes(path,tex.EncodeToPNG());
            }
            finally
            {
                cam.targetTexture = null;
                RenderTexture.active = old;
                RenderTexture.ReleaseTemporary(rt);
                Object.DestroyImmediate(tex);
            }
        }

        static Sprite Thumbnail(string path)
        {
            AssetDatabase.ImportAsset(path,ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.mipmapEnabled = false;
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Sprite>(path);
        }
    }
}
