#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ABPlayer;
using ABPlayer.Models;
using TMPro;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityEngine.Video;

namespace ABPlayer.Editor
{
    public static partial class PlayVerification
    {
        static IEnumerator VerifyScrub(VideoProgressController bar, string tag, bool bili)
        {
            yield return Until(tag + " scrub ready", () => bar.videoProgressSlider.interactable &&
                bar.totalDurationOfCurrentVideo >= 7000, 8);
            bar.OnSliderBeginInteract();
            Require(bar.isDraggingSlider, tag + " could not start dragging");
            bar.videoProgressSlider.value = 300f / bar.totalDurationOfCurrentVideo;
            RawImage image = null;
            yield return Until(tag + " preview", () => {
                image = UnityEngine.Object.FindObjectsByType<RawImage>(FindObjectsSortMode.None)
                    .FirstOrDefault(i => i.name == "Seek preview" && i.isActiveAndEnabled && i.texture);
                return image;
            }, 8);
            Require(!image.raycastTarget && image.uvRect == (bili ? new Rect(0, .5f, .5f, .5f) : new Rect(0, 0, 1, 1)),
                tag + " invalid preview");
            var first = image.texture;
            bar.videoProgressSlider.value = 3200f / bar.totalDurationOfCurrentVideo;
            if (bili)
            {
                yield return Until(tag + " local crop", () => image.uvRect == new Rect(0, 0, .5f, .5f));
                Require(image.texture == first, tag + " redundant sheet request");
                bar.videoProgressSlider.value = 6200f / bar.totalDurationOfCurrentVideo;
            }
            yield return Until(tag + " new image", () => image.enabled && image.texture && image.texture != first, 6);
            bar.CancelSliderInteraction();
            Require(!image.enabled && !image.texture && !bar.isDraggingSlider, tag + " preview remained after cancel");
            checks[tag] = true;
        }

        static IEnumerator CaptureLiveHome()
        {
            var home=Find<CatalogHomeView>();
            yield return Until("live home covers",()=>home.State.Items.Count>=6 &&
                home.VisibleCards.Take(9).Count(c=>c.Media!=null && c.Cover.texture?.width>64)>=Math.Min(9,home.State.Items.Count),60);
            Canvas.ForceUpdateCanvases();
            CheckVisibleDiscovery(home);
            var shared=Find<PositionController>().UIParent.GetComponent<SharedOVROverlayCanvas>();
            var flags=BindingFlags.Instance|BindingFlags.NonPublic;
            var preview=shared.GetType().GetField("previewCapture",flags);
            preview.SetValue(shared,true);
            try
            {
                yield return null;
                shared.SendMessage("LateUpdate");
                var surface=(RenderTexture)shared.GetType().GetProperty("CapturedUI",flags).GetValue(shared);
                Require(surface && surface.width==3072 && surface.height==2304,"shared UI preview");
                SaveCatalogCapture(surface,"CatalogHome");
            }
            finally {preview.SetValue(shared,false);}
            CaptureHandoffFrame(home,"Library");
            if(Environment.GetEnvironmentVariable("ABPLAYER_PREVIEW_HANDOFF")=="1")
            {
                var visible=home.VisibleCards.Where(c=>c.Media!=null).ToArray();
                var titles=(Environment.GetEnvironmentVariable("ABPLAYER_PREVIEW_TITLES") ?? "").Split('|');
                var card=titles.Where(t=>t.Length>0).Select(t=>visible.FirstOrDefault(c=>
                    c.Media.Title.IndexOf(t,StringComparison.OrdinalIgnoreCase)>=0)).FirstOrDefault(c=>c) ?? visible[0];
                Click(card.OpenButton);
                yield return CheckOpening(home,true);
                var decoder=Find<MyVulkanSurfacePlugin>();
                yield return Until("playing live sample with timecode",()=>decoder.currentTrackedDurationMs>0 &&
                    decoder.PositionMs>=Math.Min(4200,decoder.currentTrackedDurationMs/4),16);
                CaptureHandoffFrame(home,"Playback");
                var top=Find<TopBarPanelView>();
                Click(Named(home.Presentation.PlayControls,"色调"));
                CaptureHandoffFrame(home,"PictureTone");
                Click(top.TopBarBackButton);
                Find<ViewModel>().NavigateBack();
                yield return Until("catalog returns after live sample",()=>home.Presentation.State==CatalogPlaybackTransition.Phase.Library);
            }
        }

        // A fixed orthographic camera at the library plane sees both the real screen mesh
        // and world-space canvases. Its lens, framing and render target are identical in every shot.
        static void CaptureHandoffFrame(CatalogHomeView home,string name)
        {
            var aperture=home.MainRoot;
            var camera=new GameObject("Catalog transition verification").AddComponent<Camera>();
            var target=RenderTexture.GetTemporary(2048,1536,24,RenderTextureFormat.ARGB32);
            try
            {
                camera.enabled=false; camera.stereoTargetEye=StereoTargetEyeMask.None;
                camera.orthographic=true; camera.aspect=4f/3f;
                camera.orthographicSize=aperture.TransformVector(Vector3.up*819).magnitude;
                camera.transform.SetPositionAndRotation(aperture.TransformPoint(new Vector3(-90,62,0))-aperture.forward,aperture.rotation);
                camera.nearClipPlane=.82f;camera.farClipPlane=1.15f;
                camera.clearFlags=CameraClearFlags.SolidColor;camera.backgroundColor=Camera.main.backgroundColor;
                camera.targetTexture=target;Canvas.ForceUpdateCanvases();camera.Render();
                SaveCatalogCapture(target,name);
                if(name=="Playback") CheckRenderedAuthor(camera);
            }
            finally {camera.targetTexture=null;RenderTexture.ReleaseTemporary(target);UnityEngine.Object.Destroy(camera.gameObject);}
        }

        static void CheckRenderedAuthor(Camera camera)
        {
            var author=Find<TopBarPanelView>().TopBarCreatorName;
            if(string.IsNullOrWhiteSpace(author.text)) return;
            var corners=new Vector3[4];author.rectTransform.GetWorldCorners(corners);
            var lower=camera.WorldToScreenPoint(corners[0]);
            var upper=camera.WorldToScreenPoint(corners[2]);
            var area=new Rect(Mathf.Ceil(lower.x),Mathf.Ceil(lower.y),Mathf.Floor(upper.x-lower.x)-1,Mathf.Floor(upper.y-lower.y)-1);
            var pixel=new Texture2D((int)area.width,(int)area.height,TextureFormat.RGBA32,false);
            var previous=RenderTexture.active;
            author.ForceMeshUpdate();
            string evidence=$"characters={author.textInfo.characterCount} firstOverflow={author.firstOverflowCharacterIndex} "+
                $"preferred={author.preferredWidth:F1}x{author.preferredHeight:F1} rect={author.rectTransform.rect} bounds={author.textBounds}";
            Color32[] Read()
            {
                RenderTexture.active=camera.targetTexture;pixel.ReadPixels(area,0,0);pixel.Apply();
                return pixel.GetPixels32();
            }
            try
            {
                var ink=Read();
                author.gameObject.SetActive(false);Canvas.ForceUpdateCanvases();camera.Render();
                var background=Read();
                int changed=0;
                for(int i=0;i<ink.Length;i++)
                    if(Math.Abs(ink[i].g-background[i].g)>18)changed++;
                Require(changed>=10,"author text produced no visible ink: "+author.text+" in "+area+" "+evidence);
                checks["visibleAuthorPixels"]=changed;
            }
            finally {author.gameObject.SetActive(true);RenderTexture.active=previous;UnityEngine.Object.Destroy(pixel);}
        }

        static float ToolbarGap(CatalogHomeView home)
        {
            var shell=home.Presentation.Shell;
            return home.MainRoot.InverseTransformPoint(shell.TransformPoint(new Vector3(shell.rect.center.x,shell.rect.yMin))).y-home.MainRoot.rect.yMax;
        }

        static void CheckToolbarDensity(CatalogHomeView home,string source)
        {
            var group=home.MainRoot.GetComponentInParent<SharedOVROverlayCanvas>();
            var toolbar=home.Presentation.Shell.GetComponentInParent<Canvas>();
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
            var preview=group.GetType().GetField("previewCapture",flags);
            bool original=(bool)preview.GetValue(group);
            float PixelDensity()
            {
                Canvas.ForceUpdateCanvases();group.SendMessage("LateUpdate");
                var capture=(Camera)group.GetType().GetProperty("CaptureCamera",flags).GetValue(group);
                return capture.targetTexture.height/(2*capture.orthographicSize);
            }
            Vector2 GridPixel()
            {
                var camera=(Camera)group.GetType().GetProperty("CaptureCamera",flags).GetValue(group);
                return Vector2.Scale(camera.WorldToViewportPoint(home.MainRoot.position),group.textureResolution);
            }
            try
            {
                preview.SetValue(group,true);
                toolbar.enabled=false;
                float baseline=PixelDensity();
                var oldPixel=GridPixel();
                toolbar.enabled=true;
                float current=PixelDensity(),gap=ToolbarGap(home);
                float pixelShift=Vector2.Distance(oldPixel,GridPixel());
                Require(group.textureResolution==new Vector2Int(3072,2304) && current>=baseline-.05f,
                    $"shared UI lost texels per metre, original {baseline:F2}, external toolbar {current:F2}");
                Require(pixelShift<.1f,"floating toolbar shifted the original capture grid by "+pixelShift+" texels");
                Require(gap>=15.99f && gap<=20.01f && group.sourceCanvases.Contains(toolbar),"floating toolbar mount: "+gap);
                Physics.SyncTransforms();
                var collider=Find<BrightnessController>().topbarBoxCollider;
                bool Hit(Vector3 point)=>collider.Raycast(new Ray(point-toolbar.transform.forward*.05f,toolbar.transform.forward),out _,.1f);
                var field=home.ToolbarRoot.GetComponentInChildren<TMP_InputField>();
                var rightControl=field ? (RectTransform)field.transform : (RectTransform)home.ToolbarRoot.GetComponentsInChildren<Button>().Last().transform;
                var button=(RectTransform)home.ToolbarRoot.GetComponentInChildren<Button>().transform;
                Require(Hit(rightControl.TransformPoint(rightControl.rect.center)) && Hit(button.TransformPoint(button.rect.center)) &&
                    !Hit(home.MainRoot.TransformPoint(new Vector3(0,home.MainRoot.rect.yMax+gap/2))),
                    "toolbar collider must cover both ends and leave the physical gap open");
                checks["toolbarDensity_"+source]=new {gapPx=gap,baselinePixelsPerMetre=baseline,currentPixelsPerMetre=current,pixelShift,width=3072,height=2304};
            }
            finally {toolbar.enabled=true;preview.SetValue(group,original);}
        }

        static void CheckPlaybackDensity(CatalogHomeView home,string state)
        {
            var shell=home.Presentation.Shell;
            var canvas=(RectTransform)shell.GetComponentInParent<Canvas>().transform;
            var group=canvas.GetComponentInParent<SharedOVROverlayCanvas>();
            var seek=Find<VideoProgressController>().videoProgressSliderCanvas;
            var originalSize=canvas.sizeDelta; var originalPosition=canvas.position;
            var seekSize=seek.sizeDelta; var seekPosition=seek.position;
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
            var field=group.GetType().GetField("previewCapture",flags);
            bool original=(bool)field.GetValue(group);
            float Density()
            {
                Canvas.ForceUpdateCanvases(); group.SendMessage("LateUpdate");
                var camera=(Camera)group.GetType().GetProperty("CaptureCamera",flags).GetValue(group);
                return camera.targetTexture.height/(2*camera.orthographicSize);
            }
            try
            {
                field.SetValue(group,true);
                float current=Density();
                float stockHeight=68*shell.localScale.y;
                canvas.position+=canvas.TransformVector(Vector3.down*(originalSize.y-stockHeight)/2);
                canvas.sizeDelta=new Vector2(originalSize.x,stockHeight);
                seek.sizeDelta=new Vector2(1.34f,.02f);
                seek.position=canvas.TransformPoint(new Vector3(0,-.05188f,-.005f));
                float baseline=Density();
                Require(group.textureResolution==new Vector2Int(3072,2304) && current>=baseline-.05f,
                    $"playback {state} density {current:F2} below original {baseline:F2}");
                checks["playbackDensity_"+state]=new {current,baseline};
            }
            finally
            {
                canvas.sizeDelta=originalSize; canvas.position=originalPosition;
                seek.sizeDelta=seekSize; seek.position=seekPosition;
                field.SetValue(group,original);
            }
        }

        static IEnumerator CheckOpening(CatalogHomeView home,bool capture)
        {
            var seam=home.Presentation;
            var player=Find<MyVulkanSurfacePlugin>();
            var shell=seam.Shell;
            var bottom=shell.TransformPoint(new Vector3(shell.rect.center.x,shell.rect.yMin));
            Require(seam.State==CatalogPlaybackTransition.Phase.WaitingForFrame && seam.Blend==0 && home.MainRoot.gameObject.activeInHierarchy &&
                !seam.PlayControls.gameObject.activeSelf && !player.HasFrame,"catalog handoff did not enter cancelable waiting state");
            yield return Until("opening dissolve with decoded frame",()=>seam.State==CatalogPlaybackTransition.Phase.Opening &&
                seam.PlayControls.GetComponent<CanvasGroup>().alpha>.05f && seam.Blend<.98f,40);
            Require(player.HasFrame && !player.resumeTransitionActive &&
                home.MainRoot.GetComponent<CanvasGroup>().alpha<.1f &&
                seam.PlayControls.GetComponent<CanvasGroup>().alpha>0 && home.ToolbarRoot.GetComponent<CanvasGroup>().alpha==0 &&
                Find<VideoUIManager>().VideoAlpha>.2f &&
                home.ToolbarRoot.GetComponentInParent<Canvas>()==seam.PlayControls.GetComponentInParent<Canvas>(),
                "opening dissolve must fade catalog out cleanly while decoded video fades in on shared bar");
            if(capture) CaptureHandoffFrame(home,"Dissolve");
            yield return Until("playback controls settled",()=>seam.State==CatalogPlaybackTransition.Phase.Playing);
            var end=shell.TransformPoint(new Vector3(shell.rect.center.x,shell.rect.yMin));
            float portraitLift=Mathf.Max(0,Relighted.GetScreenTransform().localScale.y*.5f-home.MainRoot.rect.height*.0005f);
            var expected=bottom+home.MainRoot.TransformVector(Vector3.up*(1000*portraitLift));
            Require(Vector3.Distance(end,expected)<.0005f && !home.MainRoot.gameObject.activeInHierarchy &&
                Find<VideoUIManager>().VideoAlpha>=.99f &&
                Find<TopBarPanelView>().TopBarBackButton.transform.IsChildOf(seam.PlayControls),"floating toolbar moved or video did not reach full visibility on playback");
            if(capture) CaptureHandoffFrame(home,"Playback");
        }
        static void SaveCatalogCapture(RenderTexture surface,string name,Action<Texture2D> inspect = null)
        {
            var previous=RenderTexture.active;
            var pixels=new Texture2D(surface.width,surface.height,TextureFormat.RGBA32,false);
            try{
                RenderTexture.active=surface;pixels.ReadPixels(new Rect(0,0,surface.width,surface.height),0,0);pixels.Apply();
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(StaticVerifierAndApkBuilder.VerificationDir,name+".png"),pixels.EncodeToPNG());
                inspect?.Invoke(pixels);
            } finally {RenderTexture.active=previous;UnityEngine.Object.Destroy(pixels);}
        }
        static void CapturePanel(RectTransform panel,string name)
        {
            var camera=new GameObject("Catalog visual verification").AddComponent<Camera>();
            var surface=RenderTexture.GetTemporary(Mathf.RoundToInt(panel.rect.width),Mathf.RoundToInt(panel.rect.height),24);
            try {
                camera.enabled=false;camera.stereoTargetEye=StereoTargetEyeMask.None;camera.orthographic=true;
                camera.transform.SetPositionAndRotation(panel.TransformPoint(panel.rect.center)-panel.forward,panel.rotation);
                camera.orthographicSize=panel.TransformVector(Vector3.up*panel.rect.height/2).magnitude;
                camera.aspect=(float)surface.width/surface.height;camera.targetTexture=surface;
                camera.clearFlags=CameraClearFlags.SolidColor;camera.backgroundColor=Color.clear;
                camera.nearClipPlane=.97f;camera.farClipPlane=1.03f;
                Canvas.ForceUpdateCanvases();camera.Render();
                SaveCatalogCapture(surface,name);
            } finally {camera.targetTexture=null;RenderTexture.ReleaseTemporary(surface);UnityEngine.Object.Destroy(camera.gameObject);}
        }
        static Button Named(Transform root, string name) =>
            root.GetComponentsInChildren<Button>(false).FirstOrDefault(b => b.name == name);

        static TMP_Text BarLabel(Transform root,string name) =>
            root.GetComponentsInChildren<TMP_Text>(true).Single(t=>t.name==name);

        static Color ReadPictureWhite()
        {
            var material=new Material(Relighted.GetSpaitalVideoMaterial());
            var rt=RenderTexture.GetTemporary(4,4,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Linear);
            var pixel=new Texture2D(1,1,TextureFormat.RGBA32,false,true);
            var previous=RenderTexture.active;
            try
            {
                Graphics.Blit(Texture2D.whiteTexture,rt,material);
                RenderTexture.active=rt;
                pixel.ReadPixels(new Rect(2,2,1,1),0,0); pixel.Apply();
                return pixel.GetPixel(0,0);
            }
            finally {RenderTexture.active=previous;RenderTexture.ReleaseTemporary(rt);UnityEngine.Object.Destroy(pixel);UnityEngine.Object.Destroy(material);}
        }
        static void VerifyStereoPhoto(Material source, bool onDevice = false)
        {
            var material = new Material(source);
            var rt = RenderTexture.GetTemporary(256, 144, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var pixels = new Texture2D(256, 144, TextureFormat.RGBA32, false, true);
            var previous = RenderTexture.active;
            Color32[] leftEye = null;
            try
            {
                for (int eye = 0; eye < 2; eye++)
                {
                    material.SetFloat("_StereoEyeOverride", eye);
                    RenderTexture.active = rt;
                    GL.Clear(true, true, Color.clear);
                    Graphics.Blit(source.mainTexture, rt, material);
                    RenderTexture.active = rt;
                    pixels.ReadPixels(new Rect(0, 0, 256, 144), 0, 0);
                    pixels.Apply();
                    Color center = pixels.GetPixel(128, 72);
                    if (!onDevice)
                        Require(eye == 0 ? center.r > .8f && center.b < .1f : center.b > .8f && center.r < .1f,
                            "Photo eye order or SBS sampling failed: " + center);
                    else if (eye == 0) leftEye = pixels.GetPixels32();
                    else
                    {
                        var rightEye = pixels.GetPixels32();
                        int changed = 0;
                        for (int i = 0; i < rightEye.Length; ++i)
                            if (Mathf.Abs(leftEye[i].r - rightEye[i].r) > 3) ++changed;
                        Require(changed > 40, "Device photo showed identical views");
                    }
                    Require(center.a > .95f && pixels.GetPixel(0, 0).a < .1f && pixels.GetPixel(128, 0).a < .95f,
                        "Photo feather did not fade into the border");
                }
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
                UnityEngine.Object.Destroy(pixels);
                UnityEngine.Object.Destroy(material);
            }
        }

        static void VerifyVirtualEnvFeatherShaders()
        {
            var holeShader = Resources.Load<Shader>("Shaders/ABPlayerEnvironmentScreenHole");
            var skirtShader = Resources.Load<Shader>("Shaders/ABPlayerPhotoEnvironmentSkirt");
            var photoShader = Shader.Find("Unlit/SpatialVideo");
            Require(holeShader && skirtShader && photoShader, "Missing feather shaders for pixel parity check");

            const int size = 512;
            var prevActive = RenderTexture.active;
            var rtVideo = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var rtPhoto = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var texVideo = new Texture2D(size, size, TextureFormat.RGBA32, false, true);
            var texPhoto = new Texture2D(size, size, TextureFormat.RGBA32, false, true);
            Texture2D MakeSolid(Color c)
            {
                var t = new Texture2D(4, 4, TextureFormat.RGBA32, false, true);
                var arr = new Color[16];
                for (int i = 0; i < arr.Length; i++) arr[i] = c;
                t.SetPixels(arr);
                t.Apply();
                return t;
            }
            var whiteTex = MakeSolid(Color.white);
            var edgeCol = new Color(0.95f, 0.22f, 0.12f, 1f);
            var mediaCol = new Color(0.12f, 0.88f, 0.24f, 1f);
            var envCol = new Color(0.10f, 0.20f, 0.42f, 1f);
            var edgeTex = MakeSolid(edgeCol);
            var mediaTex = MakeSolid(mediaCol);

            var holeMat = new Material(holeShader);
            var skirtMat = new Material(skirtShader);
            var photoMat = new Material(photoShader);
            try
            {
                float aspect = 16f / 9f;
                float cornerOut = Relighted.OutwardMeanCornerMetres / 1.08f;
                float featherOut = Relighted.OutwardMeanInwardMetres / 1.08f;

                // 1. S2-4 check: Pass 1 + Pass 2 white conservation across straight edges and 45-deg corners.
                holeMat.SetFloat("_ScreenAspect", aspect);
                holeMat.SetVector("_QuadScale", new Vector4(1f, 1f, 0f, 0f));
                holeMat.SetFloat("_CornerRNorm", cornerOut);
                holeMat.SetFloat("_FeatherWidth", featherOut);
                holeMat.SetFloat("_OutwardPad", 1f);
                holeMat.SetFloat("_HoleAlpha", 1f);
                holeMat.SetTexture("_FilteredSmooth32Tex", whiteTex);
                holeMat.SetFloat("_GlowStrength", 0f);

                RenderTexture.active = rtVideo;
                GL.Clear(true, true, Color.white);
                Graphics.Blit(whiteTex, rtVideo, holeMat, 0);
                Graphics.Blit(whiteTex, rtVideo, holeMat, 1);
                texVideo.ReadPixels(new Rect(0, 0, size, size), 0, 0);
                texVideo.Apply();
                float minWhiteFinal = 1f;
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        Color eye = texVideo.GetPixel(x, y);
                        float finalLum = (1f - eye.a) + eye.r;
                        if (finalLum < minWhiteFinal) minWhiteFinal = finalLum;
                    }
                }
                Require(minWhiteFinal >= 0.985f,
                    $"EnvironmentScreenHole Pass 1+2 lost white brightness at corner (minFinal={minWhiteFinal:F4})");

                // 2. S2-2 & S2-3 & center-purity check: direct pixel-by-pixel composite parity between
                // Video (EnvironmentScreenHole Pass 1+2 + underlay) and Photo (PhotoEnvironmentSkirt Pass 1 + SpatialVideo)
                // using distinct non-white Env, EdgeMean, and Media colors at BOTH alpha=1.0 and translucent alpha=0.75.
                skirtMat.SetFloat("_ScreenAspect", aspect);
                skirtMat.SetVector("_QuadScale", new Vector4(1f, 1f, 0f, 0f));
                skirtMat.SetFloat("_CornerRNorm", cornerOut);
                skirtMat.SetFloat("_FeatherWidth", featherOut);
                skirtMat.SetFloat("_OutwardPad", 1f);
                skirtMat.SetTexture("_FilteredSmooth32Tex", edgeTex);
                skirtMat.SetFloat("_GlowStrength", 0f);

                holeMat.SetTexture("_FilteredSmooth32Tex", edgeTex);

                photoMat.mainTexture = mediaTex;
                photoMat.SetFloat("_StereoLayout", 0f);
                photoMat.SetFloat("_OnDevice3D", 0f);
                photoMat.SetFloat("_PhotoFeather", 1f);
                photoMat.SetFloat("_VirtualEnvFeather", 1f);
                photoMat.SetFloat("_ScreenAspect", aspect);
                photoMat.SetFloat("_CornerRNorm", cornerOut);
                photoMat.SetFloat("_FeatherWidth", featherOut);
                photoMat.SetFloat("_OutwardFeatherMode", 1f);
                photoMat.SetFloat("_PremultiplyAlpha", 0f);
                photoMat.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                photoMat.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                photoMat.SetFloat("_SrcBlendAlpha", (float)UnityEngine.Rendering.BlendMode.One);
                photoMat.SetFloat("_DstBlendAlpha", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);

                foreach (float alpha in new[] { 1.0f, 0.75f })
                {
                    holeMat.SetFloat("_HoleAlpha", alpha);
                    skirtMat.SetFloat("_HoleAlpha", alpha);
                    photoMat.SetFloat("_ResolutionPaywallAlpha", alpha);

                    RenderTexture.active = rtVideo;
                    GL.Clear(true, true, envCol);
                    Graphics.Blit(whiteTex, rtVideo, holeMat, 0);
                    Graphics.Blit(whiteTex, rtVideo, holeMat, 1);
                    texVideo.ReadPixels(new Rect(0, 0, size, size), 0, 0);
                    texVideo.Apply();

                    RenderTexture.active = rtPhoto;
                    GL.Clear(true, true, envCol);
                    Graphics.Blit(whiteTex, rtPhoto, skirtMat, 0);
                    Graphics.Blit(mediaTex, rtPhoto, photoMat, 0);
                    texPhoto.ReadPixels(new Rect(0, 0, size, size), 0, 0);
                    texPhoto.Apply();

                    float maxChannelDiff = 0f;
                    for (int y = 0; y < size; y++)
                    {
                        for (int x = 0; x < size; x++)
                        {
                            Color eyeV = texVideo.GetPixel(x, y);
                            float hole = 1f - eyeV.a;
                            float vr = hole * mediaCol.r + eyeV.r;
                            float vg = hole * mediaCol.g + eyeV.g;
                            float vb = hole * mediaCol.b + eyeV.b;
                            Color p = texPhoto.GetPixel(x, y);
                            float d = Mathf.Max(Mathf.Abs(vr - p.r), Mathf.Max(Mathf.Abs(vg - p.g), Mathf.Abs(vb - p.b)));
                            if (d > maxChannelDiff) maxChannelDiff = d;
                        }
                    }
                    Require(maxChannelDiff < 0.025f,
                        $"Virtual-env video and photo composites diverged at alpha={alpha:F2} (maxChannelDiff={maxChannelDiff:F4})");

                    // Center pixel must equal pure alpha * Media + (1 - alpha) * Env with ZERO EdgeMean tinting.
                    Color centerEyeV = texVideo.GetPixel(size / 2, size / 2);
                    float cHole = 1f - centerEyeV.a;
                    float cvr = cHole * mediaCol.r + centerEyeV.r;
                    Color centerP = texPhoto.GetPixel(size / 2, size / 2);
                    float expectedR = alpha * mediaCol.r + (1f - alpha) * envCol.r;
                    Require(Mathf.Abs(cvr - expectedR) < 0.015f && Mathf.Abs(centerP.r - expectedR) < 0.015f,
                        $"Translucent center pixel contaminated by skirt at alpha={alpha:F2} (videoR={cvr:F4}, photoR={centerP.r:F4}, expectedR={expectedR:F4})");
                }
                // Verify virtual-env underlay avoids A^2 double-attenuation while passthrough still modulates normally.
                Require(Mathf.Abs(MyVulkanSurfacePlugin.ComputeFlatOverlayColorScaleFactor(true, 0.75f, true) - 1f) < 0.001f &&
                    Mathf.Abs(MyVulkanSurfacePlugin.ComputeFlatOverlayColorScaleFactor(true, 0.75f, false) - 0.75f) < 0.001f &&
                    MyVulkanSurfacePlugin.ComputeFlatOverlayColorScaleFactor(true, 0f, true) == 0f &&
                    MyVulkanSurfacePlugin.ComputeFlatOverlayColorScaleFactor(false, 0.75f, true) == 0f,
                    "Underlay colorScale must stay 1.0 under EnvironmentScreenHole to avoid A^2 double dimming");

                // Verify high-bitrate dynamic buffer tiers & compat HLS preview URL derivation.
                var profOnline = PlaybackSourceDescriptor.ComputeLoadControlProfile("bilibili", "https://cdn.example.com/v.m4s", 4_000_000L);
                var profLan = PlaybackSourceDescriptor.ComputeLoadControlProfile("local", "http://192.168.1.5:8770/api/quest/media/t1", 8_000_000L);
                var profHigh = PlaybackSourceDescriptor.ComputeLoadControlProfile("local", "http://192.168.1.5:8770/api/quest/media/t1", 45_000_000L);
                Require(profOnline.MinBufferMs == 2500 && profOnline.MaxBufferMs == 10000 && profOnline.PrioritizeTimeOverSize &&
                    profLan.MinBufferMs == 5000 && profLan.MaxBufferMs == 18000 && profLan.TargetBufferBytes == 64 * 1024 * 1024 && !profLan.PrioritizeTimeOverSize &&
                    profHigh.MinBufferMs == 8000 && profHigh.MaxBufferMs == 25000 && profHigh.TargetBufferBytes == 96 * 1024 * 1024 && !profHigh.PrioritizeTimeOverSize,
                    "ComputeLoadControlProfile tiers did not match expected high-bitrate/LAN/online buffer bounds");
                Require(NetworkManager.BuildCompatSafePreviewUrl("http://192.168.1.5:8770/api/quest/media/abc/compat/index.m3u8") ==
                        "http://192.168.1.5:8770/api/quest/media/abc/preview.jpg" &&
                    NetworkManager.BuildCompatSafePreviewUrl("http://192.168.1.5:8770/api/quest/media/abc") ==
                        "http://192.168.1.5:8770/api/quest/media/abc/preview.jpg",
                    "BuildCompatSafePreviewUrl failed to preserve ticket preview path across compat HLS URLs");
                Require(VideoPlayerManager.ComputeCompatSeekCap(0d, 5400d, false) == 0f &&
                    VideoPlayerManager.ComputeCompatSeekCap(20d, 5400d, false) > 0f &&
                    VideoPlayerManager.ComputeCompatSeekCap(20d, 5400d, false) < 0.01f &&
                    VideoPlayerManager.ComputeCompatSeekCap(5399d, 5400d, false) <= 0.99f &&
                    VideoPlayerManager.ComputeCompatSeekCap(20d, 5400d, true) == 1f,
                    "ComputeCompatSeekCap failed progressive HLS seek bound checks");
            }
            finally
            {
                RenderTexture.active = prevActive;
                RenderTexture.ReleaseTemporary(rtVideo);
                RenderTexture.ReleaseTemporary(rtPhoto);
                UnityEngine.Object.Destroy(texVideo);
                UnityEngine.Object.Destroy(texPhoto);
                UnityEngine.Object.Destroy(whiteTex);
                UnityEngine.Object.Destroy(edgeTex);
                UnityEngine.Object.Destroy(mediaTex);
                UnityEngine.Object.Destroy(holeMat);
                UnityEngine.Object.Destroy(skirtMat);
                UnityEngine.Object.Destroy(photoMat);
            }
        }

        static void CheckToolbarHit(Selectable control,BoxCollider collider)
        {
            Canvas.ForceUpdateCanvases();
            var rect=(RectTransform)control.transform;
            var canvas=control.GetComponentInParent<Canvas>();
            var center=rect.TransformPoint(rect.rect.center);
            var worldRay=new Ray(center-canvas.transform.forward*.05f,canvas.transform.forward);
            Physics.SyncTransforms();
            Require(collider.Raycast(worldRay,out _,.1f),"physical toolbar miss: "+control.name);
            var raycaster=canvas.GetComponent<GraphicRaycaster>();
            var savedCam=canvas.worldCamera;
            if(savedCam && savedCam.name=="PointableCanvasModule") canvas.worldCamera=Camera.main;
            try
            {
                var camera=raycaster.eventCamera ?? Camera.main;
                var pointer=new PointerEventData(EventSystem.current) {position=camera.WorldToScreenPoint(center)};
                var hits=new List<RaycastResult>();
                raycaster.Raycast(pointer,hits);
                Require(hits.Count>0 && hits[0].gameObject.GetComponentInParent<Selectable>()==control,
                    $"graphic toolbar miss: {control.name} hit {(hits.Count>0 ? hits[0].gameObject.name : "nothing")} " +
                    $"center={center} screen={pointer.position} cam={(camera ? camera.name : "null")} dot={Vector3.Dot(camera.transform.forward, canvas.transform.forward):F2}");
            }
            finally { canvas.worldCamera=savedCam; }
        }

        static IEnumerator CheckPlaybackToolbar(CatalogHomeView home, TopBarPanelView top, MyVulkanSurfacePlugin player)
        {
            var root=home.Presentation.PlayControls;
            var manager=Find<VideoPlayerManager>();
            var brightness=top.brightnessController;
            var controls=top.videoProgressController;
            var decoder=player.GetComponentsInChildren<VideoPlayer>().Single(p=>p.isPrepared);
            var detector=Find<ABPlayer.Interaction.InputDetector>();
            var mode=BarLabel(root,"Mode");
            var elapsed=BarLabel(root,"Elapsed time");
            var duration=BarLabel(root,"Duration");
            var session=player.currentTrackedPlaySessionId;
            var center=Vector2.zero;
            void Center() => detector.SampleThumbsticks(center,center,true);
            yield return Until("author avatar and decoder clock",()=>top.TopBarCreatorAvatar.texture?.width==320 &&
                top.TopBarCreatorName.text==manager.CurrentPlayingFeed.author && duration.text=="00:28");
            Require(top.TopBarTittle.text==manager.CurrentPlayingFeed.title && mode.text=="2D" && elapsed.isActiveAndEnabled,"playback identity");
            CheckPlaybackDensity(home,"ordinary");
            Require(Named(root,"转 3D") != null && Named(root,"格式") != null,
                "ordinary playback must expose both 3D and spatial format controls");
            foreach(var button in new[]{top.TopBarBackButton,controls.playButton,Named(root,"转 3D"),Named(root,"弹幕"),Named(root,"字幕"),Named(root,"色调"),brightness.brightnessButton,Named(root,"收藏")})
                CheckToolbarHit(button,brightness.topbarBoxCollider);
            var favCorners=new Vector3[4]; ((RectTransform)Named(root,"收藏").transform).GetWorldCorners(favCorners);
            var durCorners=new Vector3[4]; duration.rectTransform.GetWorldCorners(durCorners);
            var shellCorners=new Vector3[4]; home.Presentation.Shell.GetWorldCorners(shellCorners);
            Require(favCorners[0].y > durCorners[1].y && favCorners[2].x < shellCorners[2].x,
                "favorite icon must sit cleanly above the duration clock and inside the TopBar pill");
            var immersive=root.GetComponentsInChildren<Toggle>().Single();
            CheckToolbarHit(immersive,brightness.topbarBoxCollider);
            CheckToolbarHit(controls.videoProgressSlider,controls.videoProgressSliderBoxCollider);
            Click(controls.playButton);
            yield return Until("pause toolbar",()=>!player.IsPlaying.Value && !decoder.isPlaying);
            var ev=new PointerEventData(EventSystem.current){button=PointerEventData.InputButton.Left};
            ExecuteEvents.Execute(immersive.gameObject,ev,ExecuteEvents.pointerClickHandler);
            Require(immersive.isOn && Relighted.GetSyncShaderVariable()._Immersive==1,"room immersion on");
            ExecuteEvents.Execute(immersive.gameObject,ev,ExecuteEvents.pointerClickHandler);
            Require(!immersive.isOn && Relighted.GetSyncShaderVariable()._Immersive==0,"room immersion off");
            var original=ReadPictureWhite();
            var tonePopup=top.TonePopup;
            Require(tonePopup!=null && !tonePopup.IsOpen,"tone popup starts closed");
            Click(Named(root,"色调"));
            yield return null;
            Require(tonePopup.IsOpen && tonePopup.Front.GetComponent<PlayerOverlayCanvas>()?.Depth==-5,"tone popup opened on underlay -5");
            CapturePanel(tonePopup.Front,"TonePopup");
            foreach(var preset in new[]{"暖色","冷色","原色"})
            {
                var choice=Named(tonePopup.Front,preset);
                Require(choice!=null,"missing tone preset "+preset);
                CheckToolbarHit(choice,tonePopup.HitCollider);Click(choice);
                var sampled=ReadPictureWhite();
                Require(preset=="暖色" ? sampled.r-sampled.b>.18f : preset=="冷色" ? sampled.b-sampled.r>.15f :
                    ((Vector4)(sampled-original)).sqrMagnitude<.0001f,"white balance pixel "+preset+" "+sampled);
            }
            var brightPlus=Named(tonePopup.Front,"亮度+");
            CheckToolbarHit(brightPlus,tonePopup.HitCollider);
            Click(brightPlus); Click(brightPlus);
            Require(player.GetPictureValue(0)==10 && !player.IsPictureNeutral,"brightness step failed");
            var resetTone=Named(tonePopup.Front,"恢复默认");
            CheckToolbarHit(resetTone,tonePopup.HitCollider);
            Click(resetTone);
            Require(player.IsPictureNeutral && ((Vector4)(ReadPictureWhite()-original)).sqrMagnitude<.0001f,"tone reset failed");
            Click(Named(tonePopup.Front,"关闭"));
            Require(!tonePopup.IsOpen,"tone popup close failed");
            Click(brightness.brightnessButton);
            yield return Until("brightness adjustment replaces transport",()=>brightness.brightnessMode && !Named(root,"色调") &&
                !duration.isActiveAndEnabled && !controls.videoProgressSlider.isActiveAndEnabled);
            float before=player.PlaybackVolume;
            detector.SampleThumbsticks(Vector2.down,center,true);Center();
            Require(player.PlaybackVolume==before,"brightness edit leaked volume");
            Click(brightness.backButton);
            yield return Until("restore playback bar width",()=>Mathf.Abs(home.Presentation.Shell.rect.width-BrightnessController.StandardTopBarWidth)<.1f);
            Canvas.ForceUpdateCanvases();
            var rail=controls.videoProgressSlider;
            var raycaster=rail.GetComponentInParent<GraphicRaycaster>();
            var railRect=controls.BackgroundImage.rectTransform;
            var cursor=new PointerEventData(EventSystem.current){button=PointerEventData.InputButton.Left};
            Vector2 RailPoint(float fraction) => raycaster.eventCamera.WorldToScreenPoint(
                railRect.TransformPoint(Rect.NormalizedToPoint(railRect.rect,new Vector2(fraction,.5f))));
            cursor.position=RailPoint(.25f);
            var railHits=new List<RaycastResult>();
            raycaster.Raycast(cursor,railHits);
            Require(railHits.Count>0 && railHits[0].gameObject.GetComponentInParent<Slider>()==rail,"seek drag did not hit original rail");
            cursor.pointerPressRaycast=railHits[0];cursor.pointerCurrentRaycast=railHits[0];
            ExecuteEvents.Execute(rail.gameObject,cursor,ExecuteEvents.pointerDownHandler);
            ExecuteEvents.Execute(rail.gameObject,cursor,ExecuteEvents.beginDragHandler);
            cursor.position=RailPoint(.125f);
            ExecuteEvents.Execute(rail.gameObject,cursor,ExecuteEvents.dragHandler);
            Require(controls.isDraggingSlider && Mathf.Abs(rail.normalizedValue-.125f)<.006f,
                $"seek drag value={rail.normalizedValue:F4} dragging={controls.isDraggingSlider} enabled={rail.IsInteractable()} " +
                $"background={railRect.rect} handleContainer={((RectTransform)rail.handleRect.parent).rect} ray={railHits[0].gameObject.name}");
            ExecuteEvents.Execute(rail.gameObject,cursor,ExecuteEvents.pointerUpHandler);
            ExecuteEvents.Execute(rail.gameObject,cursor,ExecuteEvents.endDragHandler);
            double seekDeadline=Time.realtimeSinceStartupAsDouble+5;
            bool AtDragTarget()=>Math.Abs(decoder.time-3.5)<.32 && Math.Abs(player.PositionMs-3500)<350 && elapsed.text=="00:03";
            while (!AtDragTarget() && Time.realtimeSinceStartupAsDouble<seekDeadline) yield return null;
            Require(AtDragTarget(),$"paused drag decoder={decoder.time:F3}s position={player.PositionMs}ms display={elapsed.text} rail={rail.normalizedValue:F4}");
            long start=player.PositionMs;
            detector.SampleThumbsticks(center,new Vector2(.90f,.65f),true);Center();
            yield return Until("seek right reaches decoder",()=>Math.Abs(decoder.time*1000-(start+10000))<500);
            detector.SampleThumbsticks(Vector2.left,center,true);Center();
            yield return Until("seek left reaches decoder",()=>Math.Abs(decoder.time*1000-start)<500);
            Require(Mathf.Approximately(player.PlaybackVolume,before),"diagonal seek also adjusted volume");
            detector.SampleThumbsticks(new Vector2(.62f,-.90f),center,true);Center();
            Require(Mathf.Abs(decoder.GetDirectAudioVolume(0)-(before-.05f))<.005f && player.currentTrackedPlaySessionId==session,
                "vertical stick did not change decoder volume");
            detector.SampleThumbsticks(center,Vector2.up,true);Center();
            Require(Mathf.Abs(decoder.GetDirectAudioVolume(0)-before)<.005f && Math.Abs(decoder.time*1000-start)<500,
                "volume up changed playhead or missed decoder");
            var grab=Find<PositionController>();
            Require(ABPlayer.Interaction.CommonData.TryBeginPanelGrab(grab,null,grab.transform,out _),"start distance grab");
            try {detector.SampleThumbsticks(Vector2.down,center,true);}
            finally {ABPlayer.Interaction.CommonData.ReleasePanelGrab(grab);}
            detector.SampleThumbsticks(Vector2.down,center,true);Center();
            detector.SampleThumbsticks(Vector2.down,center,false);Center();
            Require(Mathf.Abs(decoder.GetDirectAudioVolume(0)-before)<.005f,"panel distance or browsing leaked volume");
            for(int i=0;i<6;i++){detector.SampleThumbsticks(Vector2.down,center,true);Center();}
            Require(Mathf.Abs(decoder.GetDirectAudioVolume(0)-.70f)<.005f,"volume steps");
            yield return Until("volume feedback",()=>BarLabel(root,"Playback status").text=="音量 70%");
            yield return null;
            CheckPlaybackDensity(home,"status");
            Click(controls.playButton);
            // VideoPlayer.Play() can set isPlaying synchronously. The plugin publishes the
            // resumed state on its next update, which must precede the settings continuity test.
            yield return Until("toolbar resumes decoder",()=>decoder.isPlaying && player.HasFrame && player.IsPlaying.Value);
            checks["playbackToolbar"]=new {twoClocks=true,realAvatar=true,rayTargets=true,mode="2D",tonePixelReadback=true,
                pausedRailDrag=true,seekSeconds=10,volumeStepPercent=5,decoderVolume=decoder.GetDirectAudioVolume(0),grabSuppressesVolume=true};
        }
        static IEnumerator Fixture(string route)
        {
            using var request = UnityWebRequest.PostWwwForm(Find<NetworkManager>().spatialOrigin + "/__verification/" + route, "");
            var op = request.SendWebRequest();
            yield return Until(route, () => op.isDone);
            Require(request.result == UnityWebRequest.Result.Success, route);
        }
        static void CheckTaskRecycling(CatalogHomeView home, Transform taskList)
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            var repo = home.Repository;
            var jobs = (Dictionary<string,SpatialCacheItem>)repo.GetType().GetField("jobs", fields).GetValue(repo);
            var saved = jobs.ToArray();
            var scroll = taskList.GetComponentInChildren<OptimizedLoopVerticalScrollRect>();
            var refresh = home.GetType().GetMethod("RefreshTasks", fields);
            void Refresh() => refresh.Invoke(home, new object[]{true});
            // Do not yield while substituting the in-memory list. No calls to the task service.
            try
            {
                jobs.Clear();
                for (int i=0; i<120; ++i)
                {
                    string id = $"window-{i:D3}";
                    jobs.Add(id, new SpatialCacheItem { Id=id, State="queued",
                        Media=new CatalogMedia { Source="local", Uri="spatial:"+id, Title=id } });
                }
                Refresh();
                Require(scroll.totalCount==120 && scroll.GetFirstItem(out _)==0 &&
                    scroll.content.GetChild(0).name=="Task window-000", "task first row missing");
                var firstRows = scroll.content.Cast<Transform>().ToArray();
                scroll.verticalNormalizedPosition = 0;
                scroll.RefreshItemCount();
                int count = taskList.GetComponentsInChildren<RawImage>(true).Length;
                Require(scroll.GetLastItem(out _)==119 && scroll.content.GetChild(scroll.content.childCount-1).name=="Task window-119" &&
                    firstRows.Any(row=>row.parent==scroll.content) && count<=Mathf.CeilToInt(scroll.viewport.rect.height/156f)+1,
                    $"task list did not recycle visible rows (last={scroll.GetLastItem(out _)}, covers={count})");
                Require(!Named(scroll.content,"播放 3D") && Named(scroll.content,"取消任务"), "stale actions on recycled tasks");
                var last = jobs["window-119"];
                jobs[last.Id] = new SpatialCacheItem { Id=last.Id, State="ready_full", Hls="fixture", Media=last.Media };
                refresh.Invoke(home, new object[]{false});
                var updated = scroll.content.GetChild(scroll.content.childCount-1);
                Require(updated.name=="Task window-119" && Named(updated,"播放 3D") && !Named(updated,"取消任务"),
                    "visible row did not update after conversion completed");
                Require(Named(home.ToolbarRoot, "清理全部来源的未固定缓存") != null, "missing explicit all-sources clean button");

                // Regression: mixed-source task filtering, realtime 3D entry, and single-item boundary
                var statusField = home.GetType().GetField("taskStatusFilter", fields);
                var sourceField = home.GetType().GetField("taskSourceFilter", fields);
                jobs.Clear();
                jobs.Add("mix-a", new SpatialCacheItem { Id = "mix-a", State = "ready_full", Hls = "http://127.0.0.1/a.m3u8", Layout = "sbs", HasRetention = true, Retained = true,
                    Media = new CatalogMedia { Source = "bilibili", Uri = "https://www.bilibili.com/video/BV1m1x000001", Title = "Alpha Bili" } });
                jobs.Add("mix-b", new SpatialCacheItem { Id = "mix-b", State = "ready_full", Hls = "http://127.0.0.1/b.m3u8", Layout = "sbs",
                    Media = new CatalogMedia { Source = "local", MovieId = 17, Uri = "avm:17", Title = "Beta Avm" } });
                jobs.Add("mix-c", new SpatialCacheItem { Id = "mix-c", State = "ready_partial", Hls = "http://127.0.0.1/c.m3u8", RealtimeHls = "http://127.0.0.1/c-rt.m3u8", Layout = "sbs",
                    Media = new CatalogMedia { Source = "bilibili", Uri = "https://www.bilibili.com/video/BV1m1x000003", Title = "Charlie Bili RT" } });
                const int pcFirstId = 1 << 30;
                jobs.Add("mix-d", new SpatialCacheItem { Id = "mix-d", State = "ready_full", Hls = "http://127.0.0.1/d.m3u8", Layout = "sbs",
                    Media = new CatalogMedia { Source = "local", MovieId = pcFirstId + 1, FileId = pcFirstId + 1, Uri = CatalogMedia.AvmPartUri(pcFirstId + 1, pcFirstId + 1), Title = "Delta Pc.mp4" } });
                jobs.Add("mix-e", new SpatialCacheItem { Id = "mix-e", State = "error",
                    Media = new CatalogMedia { Source = "bilibili", Uri = "https://www.bilibili.com/video/BV1m1x000005", Title = "Error Bili" } });
                statusField.SetValue(home, "all");
                sourceField.SetValue(home, "bilibili");
                Refresh();
                var biliPlaylist = home.VisiblePlayableTaskPlaylist();
                Require(biliPlaylist.Count == 2 && biliPlaylist[0].Uri.EndsWith("BV1m1x000003") && biliPlaylist[1].Uri.EndsWith("BV1m1x000001"),
                    $"Filtered bilibili task playlist leaked non-bilibili or error items (count={biliPlaylist.Count})");
                var rtRow = scroll.content.Cast<Transform>().FirstOrDefault(t => t.name == "Task mix-c");
                Require(rtRow != null && Named(rtRow, "边转边看 3D") != null && Named(rtRow, "先看 2D") != null,
                    "Realtime playable task row must show both 边转边看 3D and 先看 2D");
                var mgr = Find<VideoPlayerManager>();
                mgr.SetActivePlaylist(biliPlaylist, biliPlaylist[0]);
                Require(mgr.ActivePlaylist.Count == 2 && mgr.ActivePlaylist[1].Uri.EndsWith("BV1m1x000001"),
                    "ActivePlaylist did not match filtered task list");
                statusField.SetValue(home, "retained");
                Refresh();
                var singlePlaylist = home.VisiblePlayableTaskPlaylist();
                Require(singlePlaylist.Count == 1 && singlePlaylist[0].Uri.EndsWith("BV1m1x000001"),
                    "Single retained bilibili filter must yield 1 playable item");
                Require(!TaskPlaylistRules.TryStepIndex(singlePlaylist.Count, 0, 1, out _, out string singleHint) &&
                    singleHint == TaskPlaylistRules.SingleItemBoundaryHint,
                    "Single-item task playlist must report single-item boundary");
                statusField.SetValue(home, "all");
                sourceField.SetValue(home, "pc_folder");
                Refresh();
                var pcPlaylist = home.VisiblePlayableTaskPlaylist();
                Require(pcPlaylist.Count == 1 && pcPlaylist[0].IsPcFile, "PC folder source filter must isolate PC files from AVM");
                sourceField.SetValue(home, "local");
                Refresh();
                var avmPlaylist = home.VisiblePlayableTaskPlaylist();
                Require(avmPlaylist.Count == 1 && avmPlaylist[0].MovieId == 17 && !avmPlaylist[0].IsPcFile,
                    "AVM source filter must isolate AVM library items from PC files");
                statusField.SetValue(home, "all");
                sourceField.SetValue(home, "all");
                checks["taskWindow"] = new { items=120, covers=count, last=119, filteredTaskSlicing=true, realtimeEntry=true };
            }
            finally
            {
                home.GetType().GetField("taskStatusFilter", fields).SetValue(home, "all");
                home.GetType().GetField("taskSourceFilter", fields).SetValue(home, "all");
                jobs.Clear();
                foreach (var job in saved) jobs.Add(job.Key, job.Value);
                scroll.verticalNormalizedPosition = 1;
                Refresh();
            }
        }

        static void CheckConversionRing(TopBarPanelView top, VideoPlayerManager manager)
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            var toolbar = top.GetType().GetField("toolbar", fields).GetValue(top);
            var refresh = toolbar.GetType().GetMethod("Refresh");
            var counter = toolbar.GetType().GetProperty("ConversionRingWrites", BindingFlags.Static | BindingFlags.NonPublic);
            var converting = manager.GetType().GetField("converting", fields);
            bool saved = manager.IsConverting;
            int Writes() => (int)counter.GetValue(null);
            try
            {
                int start = Writes();
                converting.SetValue(manager, true);
                refresh.Invoke(toolbar, null);
                int first = Writes();
                for (int i=0; i<90; ++i) refresh.Invoke(toolbar, null);
                Require(first-start==7 && Writes()==first, "steady conversion rewrote progress material");
                checks["conversionRing"] = new { initialWrites=first-start, steadyWrites=Writes()-first };
            }
            finally
            {
                converting.SetValue(manager,saved);
                refresh.Invoke(toolbar,null);
            }
        }

        static IEnumerator CheckCatalogScene()
        {
            string suite=Environment.GetEnvironmentVariable("ABPLAYER_VERIFY_SUITE")??"all";
            CheckOptionalOrigins();
            if(suite!="catalog"){VerifyUiCaptureAlpha(); CheckStereoSeams();}
            var home = Find<CatalogHomeView>();
            var repo = home.Repository;
            var net = home.Network;
            var vm = Find<ViewModel>();
            var manager = Find<VideoPlayerManager>();
            var player = Find<MyVulkanSurfacePlugin>();
            var top = Find<TopBarPanelView>();
            var sessions = new List<string>();
            player.PlaybackRequested += (_, session) => sessions.Add(session);
            Require(net.spatialOrigin == Environment.GetEnvironmentVariable("ABPLAYER_PREVIEW_ORIGIN"), "isolated origin");
            yield return Until("three-column startup feed", () => home.Source == "bilibili" && home.VisibleCards.Any(c=>c.Media != null) && repo.Jobs.Any(j=>j.Full));
            if (suite != "appearance") yield return CheckDesktopPairing(net);
            Require(vm.CurrentView.Value.ViewType == ViewModel.PlayerViewType.Search && !player.HasFrame && manager.CurrentPlayingFeed==null, "cold startup created a player");
            CatalogCard Card(string slug) => home.VisibleCards.First(c=>c.Media.Uri.EndsWith("/"+slug, StringComparison.Ordinal));
            var plain=Card("plain").Media;
            var ready=Card("ready").Media;
            yield return Until("decoded cover",()=>Card("plain").Cover.texture?.width==320);
            Require(home.Grid.m_Content.GetComponent<GridLayoutGroup>().constraintCount==3 && home.State.Items.Count==24,"catalog layout");
            var gridHit = home.Grid.GetComponent<Image>();
            Require(gridHit && gridHit.raycastTarget && gridHit.color.a <= 0.001f &&
                !gridHit.canvasRenderer.cullTransparentMesh && gridHit.depth >= 0 &&
                ExecuteEvents.GetEventHandler<IDragHandler>(gridHit.gameObject) == home.Grid.gameObject &&
                ExecuteEvents.GetEventHandler<IInitializePotentialDragHandler>(gridHit.gameObject) == home.Grid.gameObject,
                "catalog grid empty-space raycast surface must forward drags to OptimizedLoopVerticalScrollRect");
            var original=home.Style.cardTemplate;
            var rendered=Card("plain");
            var stockRect=(RectTransform)original.transform;
            var panel=Find<PositionController>().UIParent;
            Require(panel.Find("SharedBackgroundPanel/Canvas/bg").GetComponent<Image>().isActiveAndEnabled &&
                !home.MainRoot.Find("Main panel").GetComponent<Graphic>() && !home.ToolbarRoot.IsChildOf(home.MainRoot) &&
                home.Presentation.Shell==panel.Find("TopBar/Canvas/Background"),
                "catalog obscures the original shared panel");
            Require(!rendered.GetComponent<Graphic>() && ((RectTransform)rendered.transform).rect.size==stockRect.rect.size &&
                rendered.Cover.material==original.Cover.material && rendered.Title.font==original.Title.font &&
                rendered.transform.Find("userData/userAvatar").GetComponent<RawImage>().texture &&
                Named(home.ToolbarRoot,"推荐").image.sprite==home.Style.tagTemplate.GetComponent<Image>().sprite &&
                home.ToolbarRoot.GetComponentInChildren<TMP_InputField>().image.sprite==home.Style.searchTemplate.GetComponent<Image>().sprite,
                "authored card, avatar, search or tab styling changed");
            var nav=panel.Find("LeftBar/Canvas").GetComponentInChildren<Button>(true).transform.parent.parent as RectTransform;
            Require(nav && nav.rect.size==new Vector2(68,240) && Mathf.Abs(nav.localScale.x-.0016f)<.00001f,
                "authored navigation rail geometry");
            checks["originalDiscoveryStyle"]=new { cell=stockRect.rect.size.ToString(), nativeCard=true, nativeToolbar=true, sharedPanel=true };
            CheckToolbarDensity(home,"online");
            foreach (var entry in new[]{"推荐","热门","短视频","动态","分区","我的"})
                Require(Named(home.ToolbarRoot,entry), "missing home entry "+entry);
            foreach (var entry in new[]{"分区","我的"})
            {
                var tab = Named(home.ToolbarRoot, entry);
                var label = tab.GetComponentInChildren<TMP_Text>();
                var arrow = tab.transform.Find("DropdownChevron")?.GetComponent<Image>();
                Require(label.text == entry && arrow && arrow.sprite && arrow.sprite == home.Style.dropdownChevron &&
                    !arrow.raycastTarget && arrow.color == label.color, "missing or interactive dropdown icon on "+entry);
            }
            Require(!Named(home.ToolbarRoot,"历史") && !Named(home.ToolbarRoot,"已缓存"), "personal entries leaked into top row");
            Click(Named(home.ToolbarRoot,"我的"));
            foreach (var page in new[]{"历史","稍后再看","B站账号收藏","已缓存","头显本地收藏"})
                Require(Named(home.MainRoot,page), "missing personal page "+page);
            home.ClosePopup();
            Click(Named(home.ToolbarRoot,"分区"));
            Require(Named(home.MainRoot,"舞蹈") && home.State.Tab=="recommend", "first click must open partition picker");
            home.ClosePopup();
            checks["homePickers"] = true;
            if(suite!="catalog"){
            CheckVisibleDiscovery(home);
            yield return CheckLifecycleRegressions();
            yield return CheckHandles();
            CheckWorldLockedPlacement();
            var title=Card("plain").Title;
            var titleMask=Card("plain").transform.Find("TitleMask") as RectTransform;
            Require(titleMask && titleMask.rect.width>=500f && title.rectTransform.anchoredPosition==Vector2.zero,
                $"Bilibili TitleMask width too narrow or scrolled off ({titleMask?.rect.width:F1}, pos={title.rectTransform.anchoredPosition})");
            CheckClosePanelText(title);
            CheckLibraryCursorPixels();
            string saved=title.text;
            title.text="澪凪髙體（）"; title.ForceMeshUpdate();
            Require(title.textInfo.characterInfo.Take(title.textInfo.characterCount).Select(c=>c.textElement.unicode)
                .SequenceEqual(new uint[]{0x6faa,0x51ea,0x9ad9,0x9ad4,0xff08,0xff09}),"CJK title mesh");
            title.text=saved;
            home.Navigate("tasks");yield return null;
            CheckToolbarDensity(home,"tasks");
            var taskList=home.MainRoot.GetComponentsInChildren<Transform>().First(t=>t.name=="Task list");
            var taskCover=taskList.GetComponentInChildren<RawImage>();
            var taskTemplateMat=home.Style.cardTemplate.Cover.material;
            Require(taskCover && taskCover.material && taskTemplateMat && taskCover.material.shader==taskTemplateMat.shader,"task-row cover rounded shader");
            CapturePanel(home.MainRoot,"Tasks");
            CaptureHandoffFrame(home,"TasksFull");
            CheckTaskRecycling(home,taskList);
            home.Navigate("bilibili");yield return null;
            }
            if(suite=="appearance") yield break;
            checks["catalogStartup"]=new { columns=3, count=home.State.Items.Count, coldSessions=sessions.Count };
            void Back() { vm.NavigateBack(); }
            IEnumerator Closed()
            {
                yield return Until("session destroyed and list restored",()=>home.Grid.isActiveAndEnabled && vm.CurrentView.Value.IsPanelView &&
                    manager.CurrentPlayingFeed==null && !player.HasFrame && !player.IsPlaying.Value &&
                    string.IsNullOrEmpty(player.currentTrackedPlaySessionId) && string.IsNullOrEmpty(player.SecondaryTrackId));
                yield return Until("list accepts input",()=>home.Presentation.State==CatalogPlaybackTransition.Phase.Library &&
                    home.Grid.GetComponentInParent<CanvasGroup>()?.blocksRaycasts!=false);
            }
            home.Navigate("youtube");
            Require(home.Source=="bilibili","removed YouTube route should fall back to bilibili");
            home.Navigate("bilibili"); home.SelectTab("partition");
            yield return Until("Bilibili partition",()=>home.State.Loaded && home.State.Items.Count>0);
            home.SelectTab("recommend");
            Click(Card("plain").OpenButton);
            var cancelBtn=Named(home.Presentation.Shell,"正在打开 · 取消");
            Require(cancelBtn!=null,"missing 正在打开 · 取消 button");
            var cancelRect=(RectTransform)cancelBtn.transform;
            Vector3 cancelWorldCenter=cancelRect.TransformPoint(cancelRect.rect.center);
            Vector3 shellWorldCenter=home.Presentation.Shell.TransformPoint(home.Presentation.Shell.rect.center);
            Require(Vector3.Distance(cancelWorldCenter,shellWorldCenter)<.02f,
                $"正在打开 · 取消 must be centered in TopBar Shell (dist={Vector3.Distance(cancelWorldCenter,shellWorldCenter):F4})");
            Click(cancelBtn);
            yield return Closed();
            vm.SwitchToFeedStreamView();
            manager.PlayFeed(new Feed{uuid="no-playable-url",title="无法播放的校准片"});
            yield return Closed();
            CaptureHandoffFrame(home,"Library");
            Click(Card("plain").OpenButton);
            yield return CheckOpening(home,true);
            yield return Until("stream2d first frame",()=>player.HasFrame && player.IsPlaying.Value,36);
            Require(player.StereoLayout==0 && repo.Find(plain)==null && !repo.IsFavorite(plain),"opening a video created a conversion or favorite");
            yield return CheckPlaybackToolbar(home,top,player);
            CheckConversionRing(top,manager);
            {
                var feed = manager.CurrentPlayingFeed;
                int depth = vm.NavigationDepth, decoder = manager.DecoderGeneration, starts = sessions.Count;
                long openedAt = player.PositionMs;
                string Continuity() => $"view={vm.CurrentView.Value} depth={vm.NavigationDepth}/{depth} sameFeed={manager.CurrentPlayingFeed==feed} " +
                    $"decoder={manager.DecoderGeneration}/{decoder} sessions={sessions.Count}/{starts} frame={player.HasFrame} playing={player.IsPlaying.Value}";
                Click(Named(nav,"设置"));
                yield return Until("playback settings opened",()=>vm.SettingsOverlayOpen.Value &&
                    SettingsPanelView.Instance && SettingsPanelView.Instance.versionCode.gameObject.activeInHierarchy);
                Require(vm.CurrentView.Value.IsFeedStream && vm.NavigationDepth==depth && manager.CurrentPlayingFeed==feed &&
                    manager.DecoderGeneration==decoder && player.HasFrame && player.IsPlaying.Value, "settings interrupted playback "+Continuity());
                yield return Until("playhead advances under settings",()=>vm.SettingsOverlayOpen.Value && player.PositionMs>=openedAt+200,5);
                long elapsedMs = player.PositionMs-openedAt;
                Click(SettingsPanelView.Instance.backButton);
                yield return null;
                Require(!vm.SettingsOverlayOpen.Value && vm.CurrentView.Value.IsFeedStream && vm.NavigationDepth==depth &&
                    manager.CurrentPlayingFeed==feed && manager.DecoderGeneration==decoder && sessions.Count==starts &&
                    player.HasFrame && player.IsPlaying.Value, "settings Back rebuilt decoder or popped playback "+Continuity());
                checks["settingsOverlay"] = new { decoder, depth, starts, elapsedMs };
            }
            // Verify Quality & Speed inside TonePopup ("画质与色调"), 3D/VR FormatPopup + localized "进入 3D 世界" button
            {
                var tonePopup=top.TonePopup;
                var formatPopup=top.FormatPopup;
                var panoCtrlLocal=Find<PanoModeController>();
                Require(panoCtrlLocal?.enterPanoModeButton != null &&
                    panoCtrlLocal.enterPanoModeButton.GetComponentInChildren<TMP_Text>(true)?.text == "进入 3D 世界",
                    "Enter Pano Mode center button must be localized to 进入 3D 世界");
                Require(tonePopup!=null && !tonePopup.IsOpen && formatPopup!=null && !formatPopup.IsOpen,"popups start closed");

                // Exercise 3D/VR spatial FormatPopup directly (and confirm flat preview exposes 进入 3D 世界)
                Click(Named(home.Presentation.PlayControls, "格式"));
                yield return null;
                Require(formatPopup.IsOpen && formatPopup.Front.GetComponent<PlayerOverlayCanvas>()?.Depth==-5,"format popup opened on underlay -5");
                foreach(var label in new[]{"VR 180°","VR 360°","平面窗口","平面","左右 3D","上下 3D","2D"})
                {
                    var choice=Named(formatPopup.Front,label);
                    Require(choice!=null,"missing format choice "+label);
                    CheckToolbarHit(choice,formatPopup.HitCollider);
                    Click(choice);
                    yield return null;
                    if(label=="VR 180°") Require(player.Projection==MyVulkanSurfacePlugin.VideoProjection.Equirect180 && player.IsPanoMode.Value,"VR180 switch failed");
                    else if(label=="VR 360°") Require(player.Projection==MyVulkanSurfacePlugin.VideoProjection.Equirect360 && player.IsPanoMode.Value,"VR360 switch failed");
                    else if(label=="平面窗口") Require(!player.IsPanoMode.Value && player.Projection==MyVulkanSurfacePlugin.VideoProjection.Equirect360 &&
                        panoCtrlLocal.panoModeButtonTransform != null && panoCtrlLocal.panoModeButtonTransform.gameObject.activeSelf,"flat preview or 进入 3D 世界 button failed");
                    else if(label=="平面") Require(player.Projection==MyVulkanSurfacePlugin.VideoProjection.Flat && !player.IsPanoMode.Value,"flat projection restore failed");
                    else if(label=="左右 3D") Require(player.StereoLayout==1 && BarLabel(home.Presentation.PlayControls,"Mode").text=="3D","SBS switch failed");
                    else if(label=="上下 3D") Require(player.StereoLayout==2 && BarLabel(home.Presentation.PlayControls,"Mode").text=="3D OU","OU switch failed");
                    else if(label=="2D") Require(player.StereoLayout==0 && BarLabel(home.Presentation.PlayControls,"Mode").text=="2D","2D restore failed");
                }
                Click(Named(formatPopup.Front,"关闭"));
                Require(!formatPopup.IsOpen,"format popup close failed");

                // Open 画质与色调 ("色调") on TopBar to verify dynamic Quality & Speed
                Click(Named(home.Presentation.PlayControls,"色调"));
                yield return null;
                Require(tonePopup.IsOpen,"tone/quality popup open failed");
                var q1080p60=Named(tonePopup.Front,"清晰度_1080P60");
                var q1080=Named(tonePopup.Front,"清晰度_1080P");
                var qAuto=Named(tonePopup.Front,"清晰度_自动");
                Require(q1080p60!=null && q1080!=null && qAuto!=null,"missing dynamic quality buttons in TonePopup (1080P60/1080P/自动)");
                Require(manager.PartCount>=2,"Bilibili multi-P parts not resolved into player");
                CheckToolbarHit(q1080p60,tonePopup.HitCollider);
                Click(q1080p60);
                yield return Until("1080P60 reload frame",()=>player.PreferredQuality==MyVulkanSurfacePlugin.PlaybackQualityTier.Fhd1080P60 &&
                    manager.CurrentPlayingFeed?.sourceDescriptor?.ActiveQuality=="1080p60" &&
                    player.HasFrame && !player.resumeTransitionActive,24);
                CheckToolbarHit(q1080,tonePopup.HitCollider);
                Click(q1080);
                yield return Until("1080P reload frame",()=>player.PreferredQuality==MyVulkanSurfacePlugin.PlaybackQualityTier.Fhd1080 &&
                    manager.CurrentPlayingFeed?.sourceDescriptor?.ActiveQuality=="1080p" &&
                    player.HasFrame && !player.resumeTransitionActive,24);
                CheckToolbarHit(qAuto,tonePopup.HitCollider);
                Click(qAuto);
                yield return Until("auto quality reload frame",()=>player.PreferredQuality==MyVulkanSurfacePlugin.PlaybackQualityTier.Auto &&
                    manager.CurrentPlayingFeed?.sourceDescriptor?.ActiveQuality=="4k" &&
                    player.HasFrame && !player.resumeTransitionActive,24);
                Require(manager.CurrentPlayingFeed?.sourceDescriptor?.PrimaryVideoUrl?.EndsWith("/120.mp4") == true,
                    $"M1 regression: auto 4K must reject DV(126)/HDR(125) and pick SDR 120.mp4, got {manager.CurrentPlayingFeed?.sourceDescriptor?.PrimaryVideoUrl}");
                var speed15 = Named(tonePopup.Front, "倍速_1.5x");
                var speed10 = Named(tonePopup.Front, "倍速_1.0x");
                Require(speed15 != null && speed10 != null, "missing playback speed buttons in TonePopup");
                CheckToolbarHit(speed15, tonePopup.HitCollider);
                Click(speed15);
                Require(Mathf.Abs(player.PlaybackSpeed - 1.5f) < 0.01f, $"playback speed 1.5x failed: {player.PlaybackSpeed}");
                Click(speed10);
                Require(Mathf.Abs(player.PlaybackSpeed - 1.0f) < 0.01f, $"playback speed 1.0x restore failed: {player.PlaybackSpeed}");
                Click(Named(tonePopup.Front,"关闭"));
                Require(!tonePopup.IsOpen,"tone popup close failed");

                // Verify on-device Bilibili CC/AI subtitles (loaded directly from /x/player/wbi/v2)
                var subCtrl = top.SubtitleController;
                yield return Until("on-device Bilibili subtitle tracks loaded", () =>
                    subCtrl != null && subCtrl.AvailableBilibiliTracks != null && subCtrl.AvailableBilibiliTracks.Count >= 2 &&
                    subCtrl.ActiveTrack != null && subCtrl.ActiveTrack.Cues.Count >= 2, 16);
                Require(subCtrl.ActiveTrack.Cues[0].Text.Contains("B站端侧官方中文字幕校准"),
                    $"unexpected on-device Bilibili subtitle cue: {subCtrl.ActiveTrack.Cues[0].Text}");

                // Verify Above-Screen Spatial Danmaku (Protobuf seg.so load + strictly above screen + 0 OVROverlays + popup controls)
                var dmCtrl = top.DanmakuController;
                var dmPopup = top.DanmakuPopup;
                Require(dmCtrl != null && dmPopup != null, "DanmakuController or DanmakuPopup missing");
                yield return Until("danmaku protobuf segment loaded and active above screen", () =>
                    dmCtrl.LoadedCount >= 6 && dmCtrl.ActiveCount > 0 && dmCtrl.LastFlatBandBottomOffsetAboveScreen > 0.005f, 16);
                Require(dmCtrl.MeshRenderer != null && dmCtrl.MeshRenderer.Transform != null &&
                    dmCtrl.MeshRenderer.Transform.GetComponentsInChildren<OVROverlay>(true).Length == 0 &&
                    dmCtrl.MeshRenderer.ActiveDrawCallCount <= 3 && dmCtrl.MeshRenderer.ActiveQuadCount > 0 &&
                    dmCtrl.MeshRenderer.ActiveBubbleCount > 0,
                    $"DanmakuMeshRenderer invariant failed (drawCalls={dmCtrl.MeshRenderer?.ActiveDrawCallCount}, quads={dmCtrl.MeshRenderer?.ActiveQuadCount}, bubbles={dmCtrl.MeshRenderer?.ActiveBubbleCount})");
                Click(Named(home.Presentation.PlayControls, "弹幕"));
                yield return null;
                Require(dmPopup.IsOpen && dmPopup.Front.GetComponent<PlayerOverlayCanvas>()?.Depth == -5, "danmaku popup opened on underlay -5");
                var lanes8 = Named(dmPopup.Front, "弹幕行数_8");
                var lanes5 = Named(dmPopup.Front, "弹幕行数_5");
                Require(lanes8 != null && lanes5 != null, "missing danmaku lane buttons");
                CheckToolbarHit(lanes8, dmPopup.HitCollider);
                Click(lanes8);
                Require(dmCtrl.LaneCount == 8, "danmaku 8-lane switch failed");
                Click(lanes5);
                Require(dmCtrl.LaneCount == 5, "danmaku 5-lane restore failed");
                var dmSmall = Named(dmPopup.Front, "弹幕字号_小");
                var dmMid = Named(dmPopup.Front, "弹幕字号_中");
                var dmLarge = Named(dmPopup.Front, "弹幕字号_大");
                Require(dmSmall != null && dmMid != null && dmLarge != null, "missing danmaku font size buttons");
                Click(dmSmall);
                yield return null;
                var dmMeshFilter = dmCtrl.MeshRenderer.Transform.GetComponent<MeshFilter>();
                var smallVerts = dmMeshFilter && dmMeshFilter.sharedMesh ? dmMeshFilter.sharedMesh.vertices : Array.Empty<Vector3>();
                float smallQuadH = smallVerts.Length >= 4 ? Mathf.Abs(smallVerts[1].y - smallVerts[0].y) : 0f;
                Click(dmLarge);
                yield return null;
                var largeVerts = dmMeshFilter && dmMeshFilter.sharedMesh ? dmMeshFilter.sharedMesh.vertices : Array.Empty<Vector3>();
                float largeQuadH = largeVerts.Length >= 4 ? Mathf.Abs(largeVerts[1].y - largeVerts[0].y) : 0f;
                Require(smallQuadH > 0.008f && largeQuadH > smallQuadH * 1.70f && largeVerts.All(v => Mathf.Abs(v.x) > 0.35f),
                    $"danmaku dual-wing bubble placement or live font scaling failed (smallH={smallQuadH:F4}, largeH={largeQuadH:F4})");
                Click(dmMid);
                yield return null;
                var dmStyleOverlay = Named(dmPopup.Front, "弹幕样式_常规");
                var dmStyleDualWing = Named(dmPopup.Front, "弹幕样式_双翼");
                var dmShieldStrict = Named(dmPopup.Front, "云屏蔽_严格");
                Require(dmStyleOverlay != null && dmStyleDualWing != null && dmShieldStrict != null, "missing danmaku display style or shield buttons");
                CheckToolbarHit(dmStyleOverlay, dmPopup.HitCollider);
                CheckToolbarHit(dmShieldStrict, dmPopup.HitCollider);
                Click(dmStyleOverlay);
                yield return Until("danmaku switched to Z-floated overlay mode", () =>
                    dmCtrl.DisplayMode == DanmakuDisplayMode.Overlay && dmCtrl.ActiveCount > 0 &&
                    dmCtrl.MeshRenderer.ActiveQuadCount > 0, 8);
                var ovVerts = dmMeshFilter && dmMeshFilter.sharedMesh ? dmMeshFilter.sharedMesh.vertices : Array.Empty<Vector3>();
                float ovHalfW = dmCtrl.LastOverlayBandWidthMeters * 0.5f + 0.015f;
                var ovScreenTx = (player.FlatOverlay && player.FlatOverlayVisible) ? player.FlatOverlay.transform : Relighted.GetScreenTransform();
                float ovPullDist = ovScreenTx ? Vector3.Dot(ovScreenTx.position - dmCtrl.MeshRenderer.Transform.position, ovScreenTx.forward) : 0f;
                Require(dmCtrl.MeshRenderer.Transform.GetComponentsInChildren<OVROverlay>(true).Length == 0 &&
                    dmCtrl.MeshRenderer.ActiveDrawCallCount <= 2 &&
                    dmCtrl.MeshRenderer.ActiveBubbleCount == 0 &&
                    dmCtrl.LastOverlayPullMeters >= 0.025f &&
                    ovPullDist >= 0.024f &&
                    ovVerts.Length >= 4 && ovVerts.All(v => Mathf.Abs(v.x) <= ovHalfW),
                    $"danmaku overlay mode invariant failed (drawCalls={dmCtrl.MeshRenderer.ActiveDrawCallCount}, bubbles={dmCtrl.MeshRenderer.ActiveBubbleCount}, pull={dmCtrl.LastOverlayPullMeters:F3}/{ovPullDist:F3}, halfW={ovHalfW:F3}, verts={ovVerts.Length})");
                Click(dmStyleDualWing);
                yield return Until("danmaku restored to dual-wing mode", () =>
                    dmCtrl.DisplayMode == DanmakuDisplayMode.DualWing && dmCtrl.ActiveCount > 0 &&
                    dmCtrl.MeshRenderer.ActiveBubbleCount > 0, 8);
                Click(Named(dmPopup.Front, "关闭"));
                Require(!dmPopup.IsOpen, "danmaku popup close failed");

                // Verify Multi-P Parts selector popup, clean non-duplicated P labels, per-part bookmark & per-CID subtitle rebind
                var partsPopup = top.PartsPopup;
                Require(partsPopup != null && !partsPopup.IsOpen, "parts popup starts closed");
                Require(!manager.CurrentPartLabel.StartsWith("P1 P1", StringComparison.Ordinal),
                    $"M4 double-prefix regression in CurrentPartLabel: {manager.CurrentPartLabel}");
                player.SeekToPosition(0.25f);
                yield return Until("P1 seek before part switch", () => player.PositionMs >= 5000, 12);
                string p1SessionBeforeSwitch = player.currentTrackedPlaySessionId;
                long p1CidBeforeSwitch = manager.CurrentPartCid;
                Click(Named(home.Presentation.PlayControls, "分段"));
                yield return null;
                Require(partsPopup.IsOpen && partsPopup.Front.GetComponent<PlayerOverlayCanvas>()?.Depth == -5, "parts popup opened on underlay -5");
                var partRow2 = Named(partsPopup.Front, "PartRow_2");
                Require(partRow2 != null, "missing PartRow_2 in PartsPopup");
                Click(partRow2);
                yield return Until("parts popup switched to P2 with new session and CID", () =>
                    manager.CurrentPartPage == 2 && manager.CurrentPartCid == 3000000 &&
                    player.HasFrame && player.currentTrackedPlaySessionId != p1SessionBeforeSwitch &&
                    !player.resumeTransitionActive, 24);
                Require(!partsPopup.IsOpen, "parts popup should close after selection");
                yield return Until("P2 subtitle rebound to target CID", () =>
                    subCtrl.ActiveTrack != null && subCtrl.ActiveTrack.Cues.Count > 0 &&
                    subCtrl.ActiveTrack.Cues[0].Text.Contains("P2副校准段专属端侧中文字幕"), 12);
                string p2SessionBeforeRestore = player.currentTrackedPlaySessionId;
                manager.SwitchPart(0);
                yield return Until("parts popup restored P1 with preserved bookmark", () =>
                    manager.CurrentPartPage == 1 && manager.CurrentPartCid == p1CidBeforeSwitch &&
                    player.HasFrame && player.currentTrackedPlaySessionId != p2SessionBeforeRestore &&
                    !player.resumeTransitionActive && player.PositionMs >= 4500, 24);
                yield return Until("P1 subtitle rebound back to P1 CID", () =>
                    subCtrl.ActiveTrack != null && subCtrl.ActiveTrack.Cues.Count > 0 &&
                    subCtrl.ActiveTrack.Cues[0].Text.Contains("B站端侧官方中文字幕校准"), 12);
                player.SeekToPosition(0.02f);
                yield return Until("rewind P1 for subsequent HLS test", () => player.PositionMs < 2000, 12);

                var inputDet=Find<ABPlayer.Interaction.InputDetector>();
                string beforeKey=manager.CurrentPlayingFeed.catalogMedia.Key;
                inputDet.SampleThumbsticks(Vector2.zero,Vector2.right,true,switchModifierHeld:true);
                inputDet.SampleThumbsticks(Vector2.zero,Vector2.zero,true,switchModifierHeld:false);
                yield return Until("right-trigger+stick switches to next video",()=>manager.CurrentPlayingFeed?.catalogMedia?.Key!=beforeKey && player.HasFrame && !player.resumeTransitionActive,30);
                inputDet.SampleThumbsticks(Vector2.zero,Vector2.left,true,switchModifierHeld:true);
                inputDet.SampleThumbsticks(Vector2.zero,Vector2.zero,true,switchModifierHeld:false);
                yield return Until("right-trigger+stick switches back to previous video",()=>manager.CurrentPlayingFeed?.catalogMedia?.Key==beforeKey && player.HasFrame && !player.resumeTransitionActive,30);
                inputDet.SampleThumbsticks(Vector2.zero,Vector2.down,true,switchModifierHeld:true);
                inputDet.SampleThumbsticks(Vector2.zero,Vector2.zero,true,switchModifierHeld:false);
                yield return Until("vertical trigger+stick down switches to next video",()=>manager.CurrentPlayingFeed?.catalogMedia?.Key!=beforeKey && player.HasFrame && !player.resumeTransitionActive,30);
                inputDet.SampleThumbsticks(Vector2.zero,Vector2.up,true,switchModifierHeld:true);
                inputDet.SampleThumbsticks(Vector2.zero,Vector2.zero,true,switchModifierHeld:false);
                yield return Until("vertical trigger+stick up switches back to previous video",()=>manager.CurrentPlayingFeed?.catalogMedia?.Key==beforeKey && player.HasFrame && !player.resumeTransitionActive,30);
                {
                    var commonData = Find<ABPlayer.Interaction.CommonData>();
                    var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
                    var screenTr = Relighted.GetScreenTransform();
                    if (commonData && rig && rig.centerEyeAnchor && screenTr)
                    {
                        using var wakeReplay = new ReplayInput(commonData, rig.centerEyeAnchor, useLeft: false);
                        wakeReplay.Target = screenTr.position;
                        wakeReplay.Tracked = false;
                        wakeReplay.Tick();
                        yield return null;
                        yield return null;
                        // User squeezes trigger while tracking is lost to wake/reactivate controller.
                        wakeReplay.Trigger(true);
                        yield return null;
                        // Tracking relocks while trigger is still held and pose snaps by 22 cm.
                        wakeReplay.Tracked = true;
                        wakeReplay.Tick();
                        yield return null;
                        wakeReplay.HandOffset = Vector3.left * 0.22f;
                        wakeReplay.Tick();
                        yield return null;
                        yield return null;
                        wakeReplay.Trigger(false);
                        yield return null;
                        yield return null;
                        Require(manager.CurrentPlayingFeed?.catalogMedia?.Key == beforeKey,
                            "wake-up trigger press during controller tracking recovery must not switch videos");
                    }
                }
                checks["formatPopupAndPlaylistSwitch"]=new {vr180=true,vr360=true,stereoLayouts=true,qualityReload=true,triggerStickSwitch=true,verticalTriggerStickSwitch=true,centeredCancel=true,wakeTriggerGuard=true};
            }
            string firstSession=player.currentTrackedPlaySessionId; Click(top.TopBarBackButton);
            Require(!player.HasFrame && string.IsNullOrEmpty(player.currentTrackedPlaySessionId) &&
                home.Presentation.State==CatalogPlaybackTransition.Phase.Returning && panel.Find("Returning video frame"),
                "return must release the decoder and retain only the displayed image");
            yield return Closed();
            Require(!panel.Find("Returning video frame") || !panel.Find("Returning video frame").gameObject.activeSelf,"return frame survived transition");
            checks["catalogPlaybackHandoff"]=new {cancelDuringOpen=true,firstDecodedFrame=true,sharedBar=true,reverse=true,sessionReleasedOnBack=true};
            Click(Card("plain").OpenButton);
            yield return Until("reopen same title in new decoder",()=>player.HasFrame && player.currentTrackedPlaySessionId!=firstSession,32);
            yield return Until("reopened playback controls",()=>home.Presentation.State==CatalogPlaybackTransition.Phase.Playing);
            var playBar=home.Presentation.PlayControls;
            var depthButton=Named(playBar,"转 3D");
            Click(top.videoProgressController.playButton);
            Require(Named(playBar, "升级 PC 3D") == null, "Upgrade PC 3D pill must stay hidden when 3D is off");
            Click(depthButton);
            yield return Until("explicit 3D click starts on-device 3D without PC preemption", () =>
                VideoPlayerManager.Flat3DEnabled && manager.IsOnDevice3DActive && Named(playBar, "升级 PC 3D") != null, 16);
            Require(repo.Find(plain) == null && !repo.Busy(plain), "main 3D toggle must not auto-enqueue PC 3D");
            var upgradePcButton = Named(playBar, "升级 PC 3D");
            yield return null;
            CheckToolbarHit(upgradePcButton, top.brightnessController.topbarBoxCollider);
            Click(upgradePcButton);
            yield return Until("manual upgrade PC 3D enqueued",()=>repo.Find(plain)?.Active==true && !repo.Busy(plain));
            Require(VideoPlayerManager.Flat3DEnabled && manager.IsOnDevice3DActive, "manual PC upgrade must keep device depth while the PC works");
            home.Queue(plain);
            Require(player.StereoLayout==0 && player.CanSeek && !repo.Find(plain).Retained && !repo.IsFavorite(plain),"conversion locked or switched automatically");
            yield return Fixture("finish-queued");
            yield return Until("prewarmed stereo",()=>player.SecondaryReady,36);
            Require(player.StereoLayout==0 && player.HasFrame,"changed track before confirmation");
            yield return Until("switch action available", () =>
                depthButton.IsInteractable() && Named(playBar, "升级 PC 3D") != null &&
                BarLabel(playBar, "UpgradeLabel")?.text == "切换 PC 3D");
            Click(Named(playBar, "格式"));
            yield return Until("PC switch in format popup", () => top.FormatPopup.IsOpen &&
                Named(top.FormatPopup.Front, "PC 3D 转换")?.IsInteractable() == true);
            Click(Named(top.FormatPopup.Front, "PC 3D 转换"));
            yield return Until("manual stereo commit",()=>player.StereoLayout==1 && !player.SecondaryReady && !manager.IsOnDevice3DActive,18);
            Require(Named(playBar, "升级 PC 3D") == null, "Upgrade PC 3D pill must hide once already in PC 3D");
            Click(Named(top.FormatPopup.Front, "关闭"));
            yield return Until("closed format after PC switch", () => !top.FormatPopup.IsOpen);
            yield return Until("presented PC track enabled preference",()=>VideoPlayerManager.Flat3DEnabled);
            yield return Until("HLS keeps playback volume through fade",()=>player.GetComponentsInChildren<VideoPlayer>().Any(p=>
                p.isPrepared && p.audioTrackCount>0 && !p.url.Contains("stream2d") && !p.url.Contains("bili-media") && Mathf.Abs(p.GetDirectAudioVolume(0)-.7f)<.005f) &&
                BarLabel(playBar,"Mode").text=="缓存 3D");
            Click(depthButton);
            yield return Until("manual mono commit",()=>player.StereoLayout==0 && !player.SecondaryReady,24);
            Require(!VideoPlayerManager.Flat3DEnabled && Named(playBar, "升级 PC 3D") == null,"closing PC 3D must disable preference and hide Upgrade PC 3D");
            Require(manager.CurrentPlayingFeed?.sourceDescriptor!=null && manager.CurrentPlayingFeed.sourceDescriptor.IsDualTrack,
                "3D->2D fallback lost Bilibili dual-track PlaybackSourceDescriptor");
            Require(manager.PartCount>=2,"Bilibili multi-P parts missing");
            manager.SwitchPart(1);
            yield return Until("Bilibili P2 switch frame",()=>manager.CurrentPartPage==2 && player.HasFrame && !player.resumeTransitionActive,24);
            Require(manager.CurrentPlayingFeed.catalogMedia.Uri.EndsWith("?p=2") &&
                manager.CurrentPlayingFeed.spatialCache == null && manager.CurrentLiveCache == null, "P1 cache leaked into P2");
            yield return VerifyScrub(top.videoProgressController, "scrubBiliP2", true);
            manager.SwitchPart(0);
            yield return Until("Bilibili P1 restore frame",()=>manager.CurrentPartPage==1 && player.HasFrame && !player.resumeTransitionActive,24);
            Require(manager.CurrentPlayingFeed.catalogMedia.CanonicalKey == plain.CanonicalKey &&
                manager.CurrentLiveCache?.Id == repo.Find(plain)?.Id, "wrong P1 identity after returning from P2");
            yield return VerifyScrub(top.videoProgressController, "scrubBiliP1", true);
            Require(VideoPlayerManager.Covered(100,10,95,1.3) && VideoPlayerManager.Covered(600,0,8,1.3) &&
                !VideoPlayerManager.Covered(600,0,8,1.10) && !VideoPlayerManager.Covered(100,80,81,.6) &&
                !VideoPlayerManager.Covered(100,80,79,6),"partial coverage formula");
            Require(UnityEngine.Object.FindObjectsByType<Oculus.Interaction.Input.ScrollInputProvider>(FindObjectsInactive.Include,FindObjectsSortMode.None)
                .All(p=>!p.enabled),"Meta ScrollInputProvider must be suppressed for linear joystick scrolling");
            var favorite=Named(playBar,"收藏");
            Click(favorite);
            yield return Until("favorite changes bookmark only",()=>repo.IsFavorite(plain) && repo.Find(plain)?.Retained==false &&
                favorite.IsInteractable() && top.TopBarLikeButtonImage.sprite==top.LikeSprite);
            yield return Fixture("desktop-pin");
            home.Network.StartCoroutine(repo.Refresh());
            yield return Until("desktop pin visible",()=>repo.Find(plain)?.Retained == true);
            Click(top.TopBarBackButton); yield return Closed();
            Require(player.StereoLayout==0 && !manager.DisplaysStereo,"stereo state leaked after leaving playback");
            checks["manualDepthSwitch"]=new { originalSession=firstSession, firstFrame=true, userConfirmedBothDirections=true };
            string receipt=null;
            home.SelectTab("favorites");
            Require(home.State.Items.Count==1 && home.State.Items[0].CanonicalKey==plain.CanonicalKey, "favorites list");
            receipt=null;repo.Clean(m=>receipt=m);
            yield return Until("rotation preserves favorite",()=>receipt!=null && repo.Find(plain)?.Full==true);
            Click(home.VisibleCards.Single().OpenButton);
            yield return Until("open from favorites",()=>home.Presentation.State==CatalogPlaybackTransition.Phase.Playing && player.HasFrame);
            Require(player.StereoLayout==0 && !manager.IsOnDevice3DActive && repo.Find(plain).Full,
                "global off must suppress a complete PC cache");
            Click(Named(playBar,"收藏"));
            yield return Until("unfavorite leaves desktop pin intact",()=>repo.Find(plain)?.Retained==true && !repo.IsFavorite(plain) &&
                top.TopBarLikeButtonImage.sprite==top.DislikeSprite);
            Click(top.TopBarBackButton); yield return Closed();
            Require(player.StereoLayout==0 && !manager.DisplaysStereo,"stereo state leaked after leaving playback");
            yield return Fixture("desktop-unpin");
            receipt=null;repo.Clean(m=>receipt=m);
            yield return Until("rotation removes ordinary cache",()=>receipt!=null && repo.Find(plain)==null);
            home.SelectTab("recommend");
            var legacy=repo.Find(Card("legacy").Media);
            Require(legacy!=null && !legacy.HasRetention && !legacy.Retained,"missing retained field");
            repo.Favorite(legacy.Media,true,m=>receipt=m);
            Require(receipt.Contains("收藏") && repo.IsFavorite(legacy.Media) && !legacy.Retained,"legacy bookmark failed");
            repo.Favorite(legacy.Media,false,null);
            checks["cacheRotation"]=new { independentBookmark=true, desktopPinSurvivesCleanup=true, desktopUnpinThenRotated=true, oldServerFallback=true };
            var explicitReady = Card("ready").Media;
            home.Play(explicitReady, explicitCache:repo.Find(explicitReady), force3D:true);
            yield return Until("complete cached HLS first frame",()=>player.HasFrame && player.IsPlaying.Value,32);
            Require(player.StereoLayout==1 && RelightedMaterialMatches(player.VideoTexture),"stereo or glow binding");
            yield return Until("stereo controls visible",()=>home.Presentation.State==CatalogPlaybackTransition.Phase.Playing);
            CheckStereo(player.VideoTexture,"spatialStereo",true);
            var progress=top.videoProgressController;
            CheckFlatSeekRail(progress);
            yield return Until("full stereo duration",()=>player.currentTrackedDurationMs>6500 && player.CanSeek);
            string fullSession=player.currentTrackedPlaySessionId;
            player.SeekToPosition(.5f);
            yield return Until("seek",()=>player.PositionMs>3100 && player.PositionMs<6000);
            var detector=Find<ABPlayer.Interaction.InputDetector>();detector.SampleThumbsticks(Vector2.left,Vector2.zero,true);detector.SampleThumbsticks(Vector2.zero,Vector2.zero,true);
            yield return Until("thumbstick seeks without changing title",()=>player.PositionMs<1500 && player.currentTrackedPlaySessionId==fullSession);
            Back();yield return Closed();
            home.Grid.verticalNormalizedPosition=0;
            yield return Until("virtualized final row",()=>home.Grid.GetLastItem(out _)==23);
            float offset=home.Offset;
            var last=home.VisibleCards.Last();string lastId=last.Media.Key;
            Click(last.OpenButton);
            yield return Until("last item",()=>player.HasFrame && player.currentTrackedContentId==lastId,32);
            Back();yield return Closed();
            Require(home.State.Tab=="recommend" && Mathf.Abs(offset-home.Offset)<2 && home.VisibleCards.Any(c=>c.Media.Key==lastId),
                $"list restoration for {lastId}, offset {offset:F1} -> {home.Offset:F1}, saved {home.State.Offset:F1}");
            checks["reopenAndRestore"]=new { sameTitle=true, differentTitle=true, offset, lastId };
            home.Navigate("local");
            yield return Until("local catalog",()=>home.State.Loaded && home.VisibleCards.Any(c=>c.Media.MovieId==17));
            yield return Until("local grid cover decoded",()=>home.VisibleCards.First().Cover.texture && home.VisibleCards.First().Cover.texture.width>64);
            var avmCard=home.VisibleCards.First();
            var avmBtnRect=(RectTransform)avmCard.OpenButton.transform;
            Require(Mathf.Abs(avmBtnRect.rect.width-avmCard.Cover.rectTransform.rect.width)<2f &&
                Mathf.Abs(avmBtnRect.rect.height-avmCard.Cover.rectTransform.rect.height)<2f,"AVM hover target must match 3:2 cover bounds");
            CheckToolbarDensity(home,"local");
            CaptureHandoffFrame(home,"LocalGrid");
            var shared=Find<PositionController>().UIParent.GetComponent<SharedOVROverlayCanvas>();
            var capture=shared.GetType().GetField("previewCapture",BindingFlags.NonPublic|BindingFlags.Instance);
            bool previous=(bool)capture.GetValue(shared);
            Bounds BoundsNow(){shared.SendMessage("LateUpdate");return (Bounds)shared.GetType().GetProperty("LastBounds",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(shared);}
            capture.SetValue(shared,true);
            try
            {
                var before=BoundsNow();
                Click(Named(home.ToolbarRoot,"筛选"));
                yield return Until("five-dimensional filter",()=>Named(home.MainRoot,"应用筛选")!=null);
                Click(Named(home.MainRoot,"类型"));
                Click(Named(home.MainRoot,"风景"));
                Require(Named(home.MainRoot,"风景 ×"),"selected facet must use a removable ABPlayer tag");
                Click(Named(home.MainRoot,"风景 ×"));
                Require(!Named(home.MainRoot,"风景 ×"),"removing one facet chip");
                var after=BoundsNow();
                SaveCatalogCapture((RenderTexture)shared.GetType().GetProperty("CapturedUI",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(shared),"LocalFilters");
                Require(before.size.y>0 && Mathf.Abs(before.size.y-after.size.y)<.0001f,"expanded filters increased shared bounds");
                checks["filterBounds"]=new { before=before.size.y,after=after.size.y };
                Click(Named(home.MainRoot,"应用筛选"));
            }
            finally {capture.SetValue(shared,previous);}
            yield return Until("local detail card",()=>home.VisibleCards.Any(c=>c.Media.MovieId==17));
            Click(home.VisibleCards.First().OpenButton);
            yield return Until("foreground drawer parts",()=>home.Drawer.IsOpen && Named(home.Drawer.Front,"Part 2") && Named(home.Drawer.Front,"Cover"));
            var front=home.Drawer.Front;
            yield return Until("drawer cover decoded",()=>front.Find("Details body/Cover/Cover image")?.GetComponent<RawImage>()?.texture?.width>64);
            {
                var report = repo.GetType().GetMethod("ReportAvmRequestResult",BindingFlags.Instance|BindingFlags.NonPublic);
                void Report(long http) => report.Invoke(repo,new object[]{http==200,http});
                float drawerOffset = home.Offset;
                var railButton = Named(nav,"AVM 片匣");
                var railPosition = railButton.transform.parent.localPosition;
                Report(200);
                Report(503); Report(503);
                Require(repo.Capabilities.IsAvmOnline, "transient outage collapsed the media library");
                Report(503);
                Require(repo.Capabilities.AvmStatus==ServiceAvailability.Offline && repo.Capabilities.CanBrowseAvm &&
                    home.Source=="local" && home.Drawer.IsOpen && Named(front,"Retry drawer connection") &&
                    railButton.isActiveAndEnabled && railButton.transform.parent.localPosition==railPosition &&
                    Mathf.Abs(home.Offset-drawerOffset)<.01f, "confirmed outage lost drawer, retry or scroll position");
                Report(200);
                Require(repo.Capabilities.IsAvmOnline && home.Drawer.IsOpen && !Named(front,"Retry drawer connection") &&
                    Mathf.Abs(home.Offset-drawerOffset)<.01f, "recovery changed the current page");
                checks["offlineDrawer"] = new { failures=3, drawerOffset };
            }
            CapturePanel(front,"LocalDetails");
            Click(Named(front,"Cover"));
            var lightbox=front.Find("剧照灯箱");
            var picture=lightbox.GetComponentInChildren<RawImage>();
            yield return Until("full still resolution",()=>picture.texture && picture.texture.width>64);
            Require(Mathf.Abs(picture.GetComponent<AspectRatioFitter>().aspectRatio-(float)picture.texture.width/picture.texture.height)<.001f,"lightbox changed the photo proportions");
            Click(Named(lightbox,"关闭"));
            var drawerOverlay=front.GetComponent<PlayerOverlayCanvas>();
            Require(!home.Grid.enabled && drawerOverlay && drawerOverlay.Placement==OVROverlay.OverlayType.Underlay &&
                drawerOverlay.Depth==-5 && !player.HasFrame &&
                Mathf.Abs(Vector3.Dot(home.MainRoot.position-front.position,home.MainRoot.forward)-home.Style.drawerDepthMetres)<.002f,"drawer separation or input capture");
            Click(Named(front,"风景"));
            yield return Until("drawer tag filters local catalog",()=>!home.Drawer.IsOpen && home.State.Filters.TryGetValue("genre",out var gs) && gs.Contains("风景") && Named(home.ToolbarRoot,"类型:风景 ×")!=null);
            Click(Named(home.ToolbarRoot,"类型:风景 ×"));
            yield return Until("cleared tag filter",()=>home.State.Loaded && !home.State.Filters.ContainsKey("genre") && home.VisibleCards.Any(c=>c.Media.MovieId==17));
            Click(home.VisibleCards.First().OpenButton);
            yield return Until("reopened detail drawer",()=>home.Drawer.IsOpen && Named(home.Drawer.Front,"播放 3D")!=null);
            Require(!CatalogDetailDrawer.HasRichDetail(null) &&
                !CatalogDetailDrawer.HasRichDetail(Newtonsoft.Json.Linq.JObject.Parse("{\"id\":99,\"title\":\"raw.mp4\",\"files\":[{\"id\":1}]}")) &&
                CatalogDetailDrawer.HasRichDetail(Newtonsoft.Json.Linq.JObject.Parse("{\"id\":17,\"display_code\":\"QC-017\"}")) &&
                CatalogDetailDrawer.HasRichDetail(Newtonsoft.Json.Linq.JObject.Parse("{\"id\":18,\"files\":[{\"id\":1},{\"id\":2}]}")),
                "local detail rich-metadata fallback gate");
            checks["details"]=new { overlay=true, underlayDepth=drawerOverlay.Depth, parts=true, tagFilter=true, emptyDirectPlayGate=true, depth=home.Style.drawerDepthMetres };
            Click(Named(front,"播放 3D"));
            yield return Until("decoded authenticated AVM",()=>player.HasFrame && manager.isCurrentVideoReadyAndPlaying.Value,32);
            CheckStereo(player.VideoTexture,"avmStereo",false);
            yield return Until("AVM ticket bookmark",()=>player.PositionMs>=1400 && player.PositionMs<3600);
            string partSession=player.currentTrackedPlaySessionId;
            yield return Until("native 3D controls",()=>home.Presentation.State==CatalogPlaybackTransition.Phase.Playing);
            var ovrMgr = UnityEngine.Object.FindFirstObjectByType<OVRManager>();
            var panoCtrl=PlayerApp.GetPanoModeController();
            yield return Until("vr180 auto-entered pano mode",()=>player.IsPanoMode.Value && panoCtrl && panoCtrl.ControlsVisible,8);
            var ptLayer=Relighted.GetOVRPassthroughLayer();
            Require(!ptLayer || ptLayer.hidden,"180 pano mode should hide passthrough layer");
            var panoGlass = panoCtrl.panoModeParentUI ? panoCtrl.panoModeParentUI.GetComponent<PassthroughFrostedPanel>() : null;
            Require(panoGlass != null, "panoModeParentUI missing PassthroughFrostedPanel");
            yield return Until("vr180 frosted glass sampled live VR panorama background", () =>
            {
                var bgImg = panoCtrl.panoModeParentUI.GetComponentInChildren<Canvas>(true)?.transform.GetChild(0).GetComponent<Image>();
                return panoGlass.IsSamplingPanoBackground && bgImg && bgImg.material &&
                    bgImg.material.GetFloat("_HasWindowHistory") > 0.5f &&
                    bgImg.material.GetTexture("_WindowHistory") is RenderTexture;
            }, 4);
            var panoBgImg = panoCtrl.panoModeParentUI.GetComponentInChildren<Canvas>(true).transform.GetChild(0).GetComponent<Image>();
            var panoHistTex = (RenderTexture)panoBgImg.material.GetTexture("_WindowHistory");
            var prevRt = RenderTexture.active;
            var probeTex = new Texture2D(8, 8, TextureFormat.RGBA32, false);
            try
            {
                RenderTexture.active = panoHistTex;
                probeTex.ReadPixels(new Rect(panoHistTex.width / 2 - 4, panoHistTex.height / 2 - 4, 8, 8), 0, 0);
                probeTex.Apply();
                float maxChannel = probeTex.GetPixels().Max(c => Mathf.Max(c.r, Mathf.Max(c.g, c.b)));
                Require(maxChannel > 0.02f, $"vr180 frosted glass _WindowHistory rendered all black (maxChannel={maxChannel:F4})");
            }
            finally
            {
                RenderTexture.active = prevRt;
                UnityEngine.Object.Destroy(probeTex);
            }
            var panoFmtBtn = Named(panoCtrl.panoModeParentUI.transform, "全景格式");
            Require(panoFmtBtn != null, "panoModeParentUI missing 全景格式 button");
            Click(panoFmtBtn);
            yield return Until("vr180 format popup frosted glass sampled live VR background", () =>
            {
                var popGlass = top.FormatPopup != null && top.FormatPopup.IsOpen
                    ? UnityEngine.Object.FindObjectsByType<PassthroughFrostedPanel>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                        .FirstOrDefault(p => p != panoGlass && p.IsSamplingPanoBackground)
                    : null;
                return popGlass != null;
            }, 3);
            Click(panoFmtBtn);
            Require(ovrMgr && !ovrMgr.shouldBoundaryVisibilityBeSuppressed, "Immersive pano mode must restore Quest boundary visibility");
            Require(!manager.CanSwitchAdjacentMedia && !manager.SwitchAdjacentMedia(1),"180 pano mode should disable adjacent video switching");
            Require(manager.PartCount>=2 && manager.CurrentPartIndex>=0,$"multi-part AVM state missing (parts={manager.PartCount}, idx={manager.CurrentPartIndex})");
            Require(Mathf.Abs(ABPlayer.Interaction.ScreenSpatialLimits.DefaultDistance-1.15f)<.001f &&
                Mathf.Abs(ABPlayer.Interaction.ScreenSpatialLimits.DefaultScale-0.58f)<.001f,"default panel should be compact 1.15m / 0.58x");
            player.SetPanoZoom(0.60f); Require(Mathf.Abs(player.PanoZoom-0.60f)<.001f,"pano zoom min should reach 0.60x");
            player.SetPanoZoom(2.00f); Require(Mathf.Abs(player.PanoZoom-2.00f)<.001f,"pano zoom max should reach 2.00x");
            player.SetPanoZoom(1.00f);
            manager.SetPanoramicView(false);
            yield return Until("exited pano to flat preview",()=>!player.IsPanoMode.Value && (!ptLayer || !ptLayer.hidden),6);
            Require(ovrMgr && ovrMgr.shouldBoundaryVisibilityBeSuppressed, "Exiting pano back to Passthrough flat mode must suppress boundary visibility");
            var nativeTrack=player.CurrentTrackId;
            Click(top.videoProgressController.playButton);
            bool flatPreference = VideoPlayerManager.Flat3DEnabled;
            manager.ConversionClick();
            Require(!manager.IsFlatPlayback && manager.ShouldShowDepthButton && !manager.CanChangeDepth &&
                !depthButton.IsInteractable() && !manager.SetOnDevice3DEnabled(true) &&
                player.StereoLayout == 1 && VideoPlayerManager.Flat3DEnabled == flatPreference &&
                Relighted.GetSpaitalVideoMaterial().GetFloat("_Flatten")<.001f,"VR180 flat preview affected by flat 3D");
            Require(player.CurrentTrackId==nativeTrack && player.currentTrackedPlaySessionId==partSession,"native eye toggle replaced decoder");
            Require(panoCtrl && (!panoCtrl.leftControllerVisual || !panoCtrl.leftControllerVisual.activeSelf) &&
                (!panoCtrl.rightControllerVisual || !panoCtrl.rightControllerVisual.activeSelf), "virtual controller visuals should stay hidden");
            Require(player.flatOverlayPreset && player.flatOverlayPreset.externalSurfaceWidth==5120 &&
                player.flatOverlayPreset.externalSurfaceHeight==2160 && !player.flatOverlayPreset.useAutomaticFiltering &&
                player.flatOverlayPreset.useEfficientSupersample && !player.flatOverlayPreset.useEfficientSharpen &&
                !player.flatOverlayPreset.isDynamic, "flat overlay preset stereo shimmer settings");
            var screenTf=Relighted.GetScreenTransform();
            Require(screenTf && UIController.RayHitsScreen(new Ray(screenTf.position - screenTf.forward * 1.2f, screenTf.forward), screenTf) &&
                !UIController.RayHitsScreen(new Ray(screenTf.position - screenTf.forward * 1.2f + screenTf.right * 4f, screenTf.forward), screenTf),
                "flat screen ray hit detection for trigger pause");
            Require(CatalogMedia.CanonicalKeyOf("bilibili", "https://www.bilibili.com/video/BV1GJ411x7h7?spm=1&p=2") ==
                "bilibili|https://www.bilibili.com/video/BV1GJ411x7h7?p=2",
                "bilibili canonical cache key normalization");
            var topTitleMask = top.TopBarTittle.transform.parent as RectTransform;
            string savedTopTitle = top.TopBarTittle.text;
            top.TopBarTittle.text = "价格差4000倍的古筝，听起来有什么区别？";
            top.TopBarTittle.ForceMeshUpdate(true, true);
            Require(topTitleMask && topTitleMask.rect.height >= 32f && top.TopBarTittle.textInfo.characterCount > 0,
                $"playback TopBar CJK title rendered (maskH={topTitleMask?.rect.height:F1}, chars={top.TopBarTittle.textInfo.characterCount})");
            top.TopBarTittle.text = savedTopTitle;
            var rayVisuals = UnityEngine.Object.FindObjectsByType<Oculus.Interaction.RayInteractorRayVisual>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            var hideField = typeof(Oculus.Interaction.RayInteractorRayVisual).GetField("_hideWhenNoInteractable", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Require(rayVisuals.Length >= 4 && hideField != null && rayVisuals.All(rv => !(bool)hideField.GetValue(rv)),
                $"all RayInteractorRayVisual keep ray visible over screen (count={rayVisuals.Length})");
            player.SetSeekLimit(true, 0.35f);
            Require(player.HasPartialSeekCap && Mathf.Approximately(player.ClampSeekProgress(0.8f), 0.35f) &&
                Mathf.Approximately(player.ClampSeekProgress(0.15f), 0.15f), "partial-3D backward-only seek clamp");
            player.SetSeekAvailable(true);
            Require(VideoPlayerManager.Covered(120, 10, 18.5, 1.30) && !VideoPlayerManager.Covered(120, 10, 16.5, 1.30) &&
                !VideoPlayerManager.Covered(120, 10, 18.5, 1.10),
                "1.25x realtime 3D startup 8s lead threshold");
            var localMedia=manager.CurrentPlayingFeed.catalogMedia;
            Click(Named(playBar,"收藏"));
            yield return Until("local AVM and player bookmark",()=>localMedia.LibraryFavorite==true && repo.Favorites.Any(m=>m.Key==localMedia.Key));
            Click(Named(playBar,"收藏"));
            yield return Until("local AVM favorite removed",()=>localMedia.LibraryFavorite==false && !repo.Favorites.Any(m=>m.Key==localMedia.Key));
            checks["nativeToolbar"]=new {singleEye=true,retainedSession=true,localFavoriteRoundTrip=true};
            {
                var bright=top.brightnessController;
                Require(bright && !Relighted.GetImmersiveRelightMode(),"immersive relight should default off");
                Color BoostAvg(Color raw) { float m=Mathf.Max(raw.r,Mathf.Max(raw.g,raw.b)); float d=1f-m; float b=1f+2f*d*d; return new Color(raw.r*b,raw.g*b,raw.b*b,1f); }
                Color pureBlack=PassThroughRelight.MapImmersiveColor(Color.black,0f,true,false,out Color blackTint,out float blackEnergy);
                Require(Mathf.Max(pureBlack.r,Mathf.Max(pureBlack.g,pureBlack.b))<0.001f && blackEnergy==0f && blackTint==Color.black,
                    $"pure black scene at slider 0 must be pitch black (rgb={pureBlack}, e={blackEnergy})");
                var textOnBlackRaw=new Color(0.01f,0.01f,0.01f,1f);
                Color textRecovered=PassThroughRelight.RecoverTrueAverage(BoostAvg(textOnBlackRaw));
                Require(Mathf.Abs(textRecovered.r-0.01f)<0.002f,$"ScreenAverage inverse accurate (got {textRecovered.r:F4})");
                Color textOnBlack=PassThroughRelight.MapImmersiveColor(BoostAvg(textOnBlackRaw),0f,true,false,out _,out float textEnergy);
                Require(textOnBlack.r>0.015f && textOnBlack.r<0.07f && textEnergy<0.07f,
                    $"bright text on black should add only subtle average light (r={textOnBlack.r:F3}, e={textEnergy:F3})");
                var vividRed=BoostAvg(new Color(0.55f,0.07f,0.05f,1f));
                Color origZero=PassThroughRelight.MapColor(vividRed,0f);
                Color immZero=PassThroughRelight.MapImmersiveColor(vividRed,0f,true,false,out _,out _);
                Color immHalf=PassThroughRelight.MapImmersiveColor(vividRed,0.5f,true,false,out _,out _);
                Color immFull=PassThroughRelight.MapImmersiveColor(vividRed,1f,true,false,out _,out _);
                Require(Mathf.Max(origZero.r,Mathf.Max(origZero.g,origZero.b))<0.02f,"original MapColor at 0 should remain black");
                Require(immZero.r>0.48f && immZero.r<0.78f && immZero.g>immZero.r*0.40f && immZero.r>immZero.g*1.35f,
                    $"immersive relight at 0 must illuminate without heavy red-filter choke (rgb={immZero})");
                Require(immHalf.r>immZero.r && immFull.r>0.90f && immFull.g>immZero.g,"immersive relight slider should transition smoothly from dark-lit to bright-overlay");
                var lut=PassThroughRelight.BuildDarkAlbedoLutTable(16);
                Require(lut.Length==4096 && lut[0].r==0 && lut[0].g==0 && lut[0].b==0 && lut[4095].r>=142 && lut[4095].r<=154,
                    $"dark albedo LUT endpoints unexpected (black={lut[0].r}, white={lut[4095].r})");
                PlayerPrefs.DeleteKey(Relighted.FEATHER_LINK_3D_PREFS_KEY);
                bright.LoadBrightness();
                Click(bright.brightnessButton);
                yield return Until("brightness mode opened with immersive toggle",()=>bright.brightnessMode &&
                    bright.ImmersiveRelightButton && bright.ImmersiveRelightButton.gameObject.activeInHierarchy &&
                    bright.FeatherModeButton && bright.FeatherModeButton.gameObject.activeInHierarchy &&
                    bright.FeatherLink3DButton && bright.FeatherLink3DButton.gameObject.activeInHierarchy &&
                    Mathf.Abs(bright.topBarBackGround.sizeDelta.x-BrightnessController.BrightnessModeTopBarWidth)<0.5f,3);
                Require(Mathf.Abs(bright.topbarBoxCollider.size.x-BrightnessController.BrightnessModeColliderWidth)<0.001f,"brightness collider preserved");
                CheckToolbarHit(bright.FeatherModeButton, bright.topbarBoxCollider);
                CheckToolbarHit(bright.FeatherLink3DButton, bright.topbarBoxCollider);
                CheckToolbarHit(bright.ImmersiveRelightButton, bright.topbarBoxCollider);
                Require(!Relighted.GetOutwardFeatherMode(),"outward feather comparison mode must default off (original Photon/early-port feel)");
                Require(!Relighted.GetFeatherLink3D(),"feather-3D linkage must default off");
                Require(Relighted.ShouldFeatherFor3DState(false) && Relighted.ShouldFeatherFor3DState(true),
                    "unlinked feather mode must stay active in both 2D and 3D");
                CaptureHandoffFrame(home,"BrightnessRelightOff");
                Click(bright.FeatherModeButton);
                Require(Relighted.GetOutwardFeatherMode(),"feather mode toggle should enable mean-color outward mode");
                var glowMat=Relighted.GetSptialVideoGlowingMaterial();
                yield return Until("outward feather mode updates SpatialVideoGlowing shader",()=>glowMat &&
                    glowMat.GetFloat("_OutwardFeatherMode")>0.5f && glowMat.GetFloat("_OutwardPadMetres")>0.015f,2);
                CaptureHandoffFrame(home,"BrightnessOutwardFeatherOn");
                Click(bright.FeatherLink3DButton);
                Require(Relighted.GetFeatherLink3D(),"feather-3D link toggle should turn on");
                Require(!Relighted.ShouldFeatherFor3DState(false) && Relighted.ShouldFeatherFor3DState(true),
                    "linked feather mode must disable feather in 2D and enable feather in 3D");
                {
                    // State-machine regression: On-Device 3D ready -> paused (seek) -> ready -> disable/off,
                    // plus async On-Device 3D -> PC 3D upgrade handoff must never flash unfeathered 2D edges.
                    bool oActive = false, oPresenting = false, oExiting = false;
                    bool ch1 = MyVulkanSurfacePlugin.ApplyNativeDepthOverlayState("ready", true, true,
                        ref oActive, ref oPresenting, ref oExiting, out bool abort1, out bool sync1);
                    Require(ch1 && !abort1 && sync1 && oActive && oPresenting && !oExiting &&
                        MyVulkanSurfacePlugin.ComputeOnDevice3DVisuallyActive(oActive, false, oExiting),
                        "first native depth ready must activate 3D feather linkage");
                    bool ch2 = MyVulkanSurfacePlugin.ApplyNativeDepthOverlayState("paused", true, true,
                        ref oActive, ref oPresenting, ref oExiting, out bool abort2, out bool sync2);
                    Require(!ch2 && !abort2 && !sync2 && oActive && !oPresenting && !oExiting &&
                        MyVulkanSurfacePlugin.ComputeOnDevice3DVisuallyActive(oActive, false, oExiting),
                        "seek paused callback must keep 3D feather linkage active");
                    bool ch3 = MyVulkanSurfacePlugin.ApplyNativeDepthOverlayState("ready", true, true,
                        ref oActive, ref oPresenting, ref oExiting, out bool abort3, out bool sync3);
                    Require(!ch3 && !abort3 && sync3 && oActive && oPresenting && !oExiting &&
                        MyVulkanSurfacePlugin.ComputeOnDevice3DVisuallyActive(oActive, false, oExiting),
                        "post-seek ready recovery must preserve 3D feather linkage without redundant format change");
                    // Simulate smooth user disable while active/seek-racing -> exiting keeps feather until native off.
                    oActive = false; oPresenting = false; oExiting = true;
                    Require(MyVulkanSurfacePlugin.ComputeOnDevice3DVisuallyActive(oActive, false, oExiting),
                        "smooth 3D fade-out must keep feather engaged until native off");
                    bool ch4 = MyVulkanSurfacePlugin.ApplyNativeDepthOverlayState("off", false, true,
                        ref oActive, ref oPresenting, ref oExiting, out bool abort4, out bool sync4);
                    Require(ch4 && !abort4 && sync4 && !oActive && !oPresenting && !oExiting &&
                        !MyVulkanSurfacePlugin.ComputeOnDevice3DVisuallyActive(oActive, false, oExiting),
                        "native off callback must cleanly disable 3D feather linkage");
                    // Async On-Device 3D -> PC 3D upgrade handoff qualification:
                    // only preserves feather if 3D was already active/requested and a stereo secondary track is ready.
                    Require(MyVulkanSurfacePlugin.ShouldPreserveStereoUpgradeFeather(true, hadVisual3D: true, secondaryReady: true, cancelRequested: false, secondaryLayout: 1),
                        "active or requested on-device 3D upgrading to ready PC stereo track must preserve feather across async commit");
                    Require(!MyVulkanSurfacePlugin.ShouldPreserveStereoUpgradeFeather(true, hadVisual3D: false, secondaryReady: true, cancelRequested: false, secondaryLayout: 1),
                        "pure 2D playback (no active/requested/exiting on-device 3D) must not prematurely enable feather during PC 3D upgrade");
                    Require(!MyVulkanSurfacePlugin.ShouldPreserveStereoUpgradeFeather(true, hadVisual3D: true, secondaryReady: true, cancelRequested: true, secondaryLayout: 1) &&
                        !MyVulkanSurfacePlugin.ShouldPreserveStereoUpgradeFeather(true, hadVisual3D: true, secondaryReady: false, cancelRequested: false, secondaryLayout: 1) &&
                        !MyVulkanSurfacePlugin.ShouldPreserveStereoUpgradeFeather(true, hadVisual3D: true, secondaryReady: true, cancelRequested: false, secondaryLayout: 0),
                        "cancelled, unready, or mono secondary track must not preserve stereo upgrade feather");
                    Require(MyVulkanSurfacePlugin.ComputeOnDevice3DVisuallyActive(false, false, false, stereoUpgradeHandoff: true) &&
                        !MyVulkanSurfacePlugin.ComputeOnDevice3DVisuallyActive(false, false, false, stereoUpgradeHandoff: false),
                        "async stereo upgrade handoff flag must bridge feather until cleared on commit/cancel/fail/timeout");
                    // Return-frame dissolve material must preserve feathered, virtual-env, outward, or clean anti-aliased rounded corners (never 90-degree square quad),
                    // and start from the live visual opacity without jumping back to 1.0.
                    Require(Mathf.Abs(CatalogPlaybackTransition.ComputeReturnStillAlpha(0.35f, 0.8f, 0.8f) - 0.35f) < 0.001f &&
                        Mathf.Abs(CatalogPlaybackTransition.ComputeReturnStillAlpha(0.35f, 0.8f, 0.4f) - 0.175f) < 0.001f &&
                        CatalogPlaybackTransition.ComputeReturnStillAlpha(0.35f, 0.8f, 0f) == 0f,
                        "return-frame alpha must normalize from live visual opacity without jumping to 1.0");
                    var testStillMat = new Material(Relighted.GetSpaitalVideoMaterial());
                    try
                    {
                        CatalogPlaybackTransition.ApplyReturnFrameCornerAndFeather(
                            testStillMat, new Vector3(1.6f, 0.9f, 1f),
                            featherEnabled: true, virtualEnv: false, outwardFeatherPref: false,
                            rawImm: 0f, slider: 0.61f, relight: 0f, extIntensity: 0.7f);
                        Require(testStillMat.GetFloat("_PhotoFeather") > 0.5f &&
                            testStillMat.GetFloat("_CornerRNorm") > 0.05f &&
                            testStillMat.GetFloat("_FeatherWidth") > 0.05f &&
                            testStillMat.GetFloat("_OutwardFeatherMode") < 0.5f &&
                            testStillMat.GetFloat("_VirtualEnvFeather") < 0.5f,
                            "feathered return-frame still must enable _PhotoFeather with matching rounded feather uniforms");
                        CatalogPlaybackTransition.ApplyReturnFrameCornerAndFeather(
                            testStillMat, new Vector3(1.6f, 0.9f, 1f),
                            featherEnabled: true, virtualEnv: true, outwardFeatherPref: true,
                            rawImm: 0.5f, slider: 0.61f, relight: 0.5f, extIntensity: 0.4f);
                        Require(testStillMat.GetFloat("_PhotoFeather") > 0.5f &&
                            testStillMat.GetFloat("_VirtualEnvFeather") > 0.5f &&
                            testStillMat.GetFloat("_OutwardFeatherMode") > 0.5f &&
                            testStillMat.GetFloat("_Immersive") < 0.001f &&
                            testStillMat.GetFloat("_FeatherWidth") > 0.01f,
                            "virtual-env outward return-frame still must preserve virtual-env + outward uniforms");
                        CatalogPlaybackTransition.ApplyReturnFrameCornerAndFeather(
                            testStillMat, new Vector3(1.6f, 0.9f, 1f),
                            featherEnabled: false, virtualEnv: false, outwardFeatherPref: true,
                            rawImm: 0f, slider: 0.61f, relight: 0f, extIntensity: 0.7f);
                        Require(testStillMat.GetFloat("_PhotoFeather") > 0.5f &&
                            testStillMat.GetFloat("_CornerRNorm") > 0.01f &&
                            testStillMat.GetFloat("_FeatherWidth") < 0.0001f &&
                            testStillMat.GetFloat("_OutwardFeatherMode") < 0.5f,
                            "unfeathered 2D return-frame still must keep clean anti-aliased rounded corners");
                        // Real GPU pixel verification of return-frame rounded-corner alpha + Android _SourceIsGamma decode.
                        var grayTex = new Texture2D(16, 16, TextureFormat.RGBA32, false, linear: true);
                        var rt = RenderTexture.GetTemporary(128, 128, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                        var rb = new Texture2D(128, 128, TextureFormat.RGBA32, false, linear: true);
                        var prevStillRt = RenderTexture.active;
                        try
                        {
                            var fill = Enumerable.Repeat(new Color(0.5f, 0.5f, 0.5f, 1f), 16 * 16).ToArray();
                            grayTex.SetPixels(fill);
                            grayTex.Apply(false, false);
                            OnDeviceDepthController.ResetScreenMaterialTo2D(testStillMat);
                            CatalogPlaybackTransition.ApplyReturnFrameCornerAndFeather(
                                testStillMat, new Vector3(1.6f, 0.9f, 1f),
                                featherEnabled: false, virtualEnv: false, outwardFeatherPref: false,
                                rawImm: 0f, slider: 0.61f, relight: 0f, extIntensity: 0.7f);
                            testStillMat.SetFloat("_StereoLayout", 0f);
                            testStillMat.SetFloat("_ResolutionPaywallAlpha", 1f);
                            testStillMat.SetVector("_VideoToneGain", Vector4.one);
                            testStillMat.SetVector("_VideoToneOffset", Vector4.zero);
                            testStillMat.SetFloat("_SourceIsGamma", 0f);
                            RenderTexture.active = rt;
                            GL.Clear(false, true, Color.clear);
                            Graphics.Blit(grayTex, rt, testStillMat);
                            rb.ReadPixels(new Rect(0, 0, 128, 128), 0, 0);
                            rb.Apply();
                            Color linCenter = rb.GetPixel(64, 64);
                            Color linCorner = rb.GetPixel(0, 0);
                            Require(linCenter.r > 0.44f && linCenter.r < 0.56f && linCenter.a > 0.98f && linCorner.a < 0.02f,
                                $"return-frame GPU render must preserve mid-gray and clip rounded corner (center={linCenter}, corner={linCorner})");
                            testStillMat.SetFloat("_SourceIsGamma", 1f);
                            GL.Clear(false, true, Color.clear);
                            Graphics.Blit(grayTex, rt, testStillMat);
                            rb.ReadPixels(new Rect(0, 0, 128, 128), 0, 0);
                            rb.Apply();
                            Color gammaDecoded = rb.GetPixel(64, 64);
                            Require(gammaDecoded.r > 0.16f && gammaDecoded.r < 0.28f,
                                $"return-frame _SourceIsGamma=1 must decode sRGB 0.5 to linear ~0.214 (got {gammaDecoded.r:F3})");
                        }
                        finally
                        {
                            RenderTexture.active = prevStillRt;
                            RenderTexture.ReleaseTemporary(rt);
                            UnityEngine.Object.DestroyImmediate(grayTex);
                            UnityEngine.Object.DestroyImmediate(rb);
                        }
                    }
                    finally { UnityEngine.Object.DestroyImmediate(testStillMat); }
                }
                yield return null;
                {
                    var fbTr = bright.topBarBackGround ? bright.topBarBackGround.Find("BrightnessFeedback") as RectTransform : null;
                    Require(fbTr != null && fbTr.gameObject.activeInHierarchy,
                        "video brightness mode must display BrightnessFeedback when toggling FeatherLink3D");
                    float shellH = bright.topBarBackGround.rect.height;
                    float fbBottomFromTop = -fbTr.anchoredPosition.y + fbTr.sizeDelta.y;
                    Require(fbBottomFromTop <= shellH + 1f && -fbTr.anchoredPosition.y >= 0f,
                        $"BrightnessFeedback must sit inside Shell RectMask2D bounds (shellH={shellH:F1}, fbTop={-fbTr.anchoredPosition.y:F1}, fbBottom={fbBottomFromTop:F1})");
                }
                {
                    // Regression guard: hover tooltip capsule must NEVER overlap title text across 2D, 3D+UpgradePC, and multi-part layouts.
                    TopBarPanelView.ComputeTitleAndTooltipLayout(950f, 122f, 539f, 535f, true, 84f,
                        out float tipW2d, out float effTitleR2d, out bool showTitle2d);
                    Require(showTitle2d && tipW2d >= 100f && effTitleR2d >= 535f + tipW2d + 10f - 0.01f,
                        $"2D hover tip overlapped title (tipW={tipW2d}, effTitleR={effTitleR2d}, showTitle={showTitle2d})");
                    TopBarPanelView.ComputeTitleAndTooltipLayout(950f, 122f, 641f, 637f, true, 84f,
                        out float tipW3d, out float effTitleR3d, out bool showTitle3d);
                    Require(effTitleR3d >= 637f + tipW3d + 10f - 0.01f && (!showTitle3d || (950f - 122f - effTitleR3d) >= 72f - 0.01f),
                        $"3D+UpgradePC hover tip overlapped title (tipW={tipW3d}, effTitleR={effTitleR3d}, showTitle={showTitle3d})");
                    TopBarPanelView.ComputeTitleAndTooltipLayout(950f, 122f, 731f, 727f, true, 84f,
                        out float tipWPart, out float effTitleRPart, out bool showTitlePart);
                    Require(!showTitlePart && (950f - 727f - tipWPart) >= 122f - 0.01f,
                        $"3D+UpgradePC+Part hover tip must hide cramped title and stay clear of avatar (tipW={tipWPart}, showTitle={showTitlePart})");
                    TopBarPanelView.ComputeTitleAndTooltipLayout(950f, 122f, 539f, 535f, false, 0f,
                        out float tipWOff, out float effTitleROff, out bool showTitleOff);
                    Require(showTitleOff && tipWOff == 0f && Mathf.Approximately(effTitleROff, 539f),
                        "inactive hover tip must restore full title width");
                    TopBarPanelView.ComputeTitleAndTooltipLayout(950f, 122f, 800f, 795f, true, 84f,
                        out float tipWCramped, out float effTitleRCramped, out bool showTitleCramped);
                    Require(tipWCramped == 0f && (950f - 122f - effTitleRCramped) >= 0f,
                        $"cramped debug toolbar must suppress hover tip instead of colliding with avatar (tipW={tipWCramped}, effTitleR={effTitleRCramped}, showTitle={showTitleCramped})");
                }
                Click(bright.FeatherLink3DButton);
                Require(!Relighted.GetFeatherLink3D(),"feather-3D link toggle should turn off cleanly");
                Click(bright.FeatherModeButton);
                Require(!Relighted.GetOutwardFeatherMode(),"feather mode toggle should return cleanly to original mode");
                yield return Until("restoring original feather mode zeroes outward pad",()=>glowMat &&
                    glowMat.GetFloat("_OutwardFeatherMode")<0.5f && glowMat.GetFloat("_OutwardPadMetres")<0.001f,2);
                // Verify PlayerPrefs persistence reload round-trip cleanly (PlayVerification.Finish guarantees full PlayerPrefs restoration).
                try
                {
                    PlayerPrefs.SetInt(Relighted.FEATHER_LINK_3D_PREFS_KEY, 1);
                    PlayerPrefs.SetInt(Relighted.OUTWARD_FEATHER_PREFS_KEY, 1);
                    Relighted.SetFeatherLink3D(false, persist: false);
                    Relighted.SetOutwardFeatherMode(false, persist: false);
                    bright.LoadBrightness();
                    Require(Relighted.GetFeatherLink3D(), "LoadBrightness must restore saved FeatherLink3D=1");
                    Require(Relighted.GetOutwardFeatherMode(), "LoadBrightness must restore saved OutwardFeatherMode=1");
                    // Regression guard: SyncShaderVariable.Sync() invoked before its Start() (e.g. from BrightnessController.Start())
                    // must still use valid static shader property IDs and never poison _last* caches with ID=0 no-ops.
                    Relighted.SetFeatherLink3D(false, persist: false);
                    var preStartHost = new GameObject("PreStartSyncProbe");
                    try
                    {
                        preStartHost.SetActive(false);
                        var preSync = preStartHost.AddComponent<SyncShaderVariable>();
                        glowMat.SetFloat("_OutwardFeatherMode", 0f);
                        preSync.Sync();
                        Require(glowMat.GetFloat("_OutwardFeatherMode") > 0.5f,
                            "SyncShaderVariable.Sync() before Start() must write _OutwardFeatherMode via valid static property ID");
                    }
                    finally
                    {
                        UnityEngine.Object.DestroyImmediate(preStartHost);
                    }
                    // Regression guard: forcing shader resync across video switches must keep user-enabled outward feather.
                    Relighted.SetFeatherLink3D(false, persist: false);
                    Relighted.SetOutwardFeatherMode(true, persist: false);
                    var syncVar = Relighted.GetSyncShaderVariable();
                    if (syncVar && glowMat)
                    {
                        glowMat.SetFloat("_OutwardFeatherMode", 0f);
                        glowMat.SetFloat("_OutwardPadMetres", 0f);
                        syncVar.ForceSync();
                        Require(Relighted.GetOutwardFeatherMode() &&
                            glowMat.GetFloat("_OutwardFeatherMode") > 0.5f &&
                            glowMat.GetFloat("_OutwardPadMetres") > 0.015f,
                            "ForceSync after video switch must keep outward feather enabled on glow material");
                    }
                }
                finally
                {
                    PlayerPrefs.DeleteKey(Relighted.FEATHER_LINK_3D_PREFS_KEY);
                    PlayerPrefs.DeleteKey(Relighted.OUTWARD_FEATHER_PREFS_KEY);
                    Relighted.SetFeatherLink3D(false, persist: false);
                    Relighted.SetOutwardFeatherMode(false, persist: false);
                }
                Click(bright.ImmersiveRelightButton);
                Require(Relighted.GetImmersiveRelightMode(),"immersive relight toggle should turn on");
                yield return Until("immersive relight softens outer glow peak via _RelightBlend",()=>glowMat &&
                    Mathf.Abs(glowMat.GetFloat("_RelightBlend")-1f)<0.02f,2);
                CaptureHandoffFrame(home,"BrightnessRelightOn");
                Click(bright.ImmersiveRelightButton);
                Require(!Relighted.GetImmersiveRelightMode(),"immersive relight toggle should turn off cleanly");
                yield return Until("turning off immersive relight restores original edge glow",()=>glowMat &&
                    Mathf.Abs(glowMat.GetFloat("_RelightBlend"))<0.02f,2);
                Click(bright.backButton);
                yield return Until("brightness mode closed",()=>!bright.brightnessMode && !bright.ImmersiveRelightButton.gameObject.activeSelf && !bright.FeatherModeButton.gameObject.activeSelf &&
                    !bright.FeatherLink3DButton.gameObject.activeSelf &&
                    Mathf.Abs(bright.topBarBackGround.sizeDelta.x-bright.GetExpandedTopBarWidth())<1f,3);
                // Real runtime hover regression test on video PlaybackToolbar: tooltip must never overlap title RectTransform.
                {
                    var playTransport = home.Presentation.PlayControls.Find("Transport") as RectTransform;
                    var hoverDepth = Named(home.Presentation.PlayControls, "转 3D");
                    var hoverTitleMask = top.TopBarTittle ? top.TopBarTittle.transform.parent as RectTransform : null;
                    var hoverTip = playTransport ? playTransport.Find("Action hover tip") as RectTransform : null;
                    Require(hoverDepth && hoverTitleMask && hoverTip, "missing PlaybackToolbar hover verification targets");
                    float baseTitleWidth = hoverTitleMask.rect.width;
                    var ev = new UnityEngine.EventSystems.PointerEventData(UnityEngine.EventSystems.EventSystem.current);
                    UnityEngine.EventSystems.ExecuteEvents.Execute(hoverDepth.gameObject, ev, UnityEngine.EventSystems.ExecuteEvents.pointerEnterHandler);
                    yield return Until("video hover tooltip becomes visible", () => hoverTip.gameObject.activeInHierarchy, 2);
                    var titleCorners = new Vector3[4];
                    var tipCorners = new Vector3[4];
                    hoverTitleMask.GetWorldCorners(titleCorners);
                    hoverTip.GetWorldCorners(tipCorners);
                    float titleMaxX = playTransport.InverseTransformPoint(titleCorners[2]).x;
                    float tipMinX = playTransport.InverseTransformPoint(tipCorners[0]).x;
                    Require(!top.TopBarTittle.enabled || titleMaxX <= tipMinX - 8f,
                        $"real video hover tooltip overlapped title (titleMaxX={titleMaxX:F1}, tipMinX={tipMinX:F1}, titleEnabled={top.TopBarTittle.enabled})");
                    UnityEngine.EventSystems.ExecuteEvents.Execute(hoverDepth.gameObject, ev, UnityEngine.EventSystems.ExecuteEvents.pointerExitHandler);
                    yield return Until("video hover tooltip hides and restores title width", () =>
                        !hoverTip.gameObject.activeSelf && top.TopBarTittle.enabled &&
                        Mathf.Abs(hoverTitleMask.rect.width - baseTitleWidth) < 1f, 2);
                }
                // Verify real GPU pixel conservation & parity for EnvironmentScreenHole, PhotoEnvironmentSkirt, and SpatialVideo.
                VerifyVirtualEnvFeatherShaders();
                checks["immersiveRelight"]=new { defaultOff=true, pureBlack=pureBlack.r, textOnBlack=textOnBlack.r, zeroRed=immZero.r, zeroGreen=immZero.g, fullRed=immFull.r, lutWhite=lut[4095].r, relightBlendRoundTrip=true, outwardFeatherRoundTrip=true, featherLink3DRoundTrip=true, shaderPixelParity=true, toggleRoundTrip=true };
            }
            {
                var fallbackFonts = TMP_Settings.fallbackFontAssets;
                var bakedFaces = fallbackFonts.Where(f => f && f.atlasPopulationMode == AtlasPopulationMode.Static).ToArray();
                string[] baked = bakedFaces.Select(f => f.name).ToArray();
                Require(baked.SequenceEqual(new[] { "NotoSansSC-Regular" }) && bakedFaces[0].faceInfo.pointSize == 64 && bakedFaces[0].atlasPadding == 8,
                    "Unexpected static CJK fallback face or atlas resolution: " + string.Join(",", baked));
                var extensions = fallbackFonts.Where(f => f && f.atlasPopulationMode == AtlasPopulationMode.Dynamic).ToArray();
                var subtitleFonts = Resources.Load<SubtitleFont>("SubtitleFont");
                var catalogFont = Resources.Load<Font>("CatalogChinese");
                var scFace = extensions.Single(f => f.sourceFontFile == catalogFont);
                Require(!UnityEditor.EditorUtility.IsPersistent(scFace),
                    "Runtime dynamic CJK fallback must be session-local");
                Require(bakedFaces[0].HasCharacters("设置版本空间音频模式本地片库地址正在载入电", out _, false, false),
                    "Static 64pt NotoSansSC-Regular must directly contain core UI Chinese characters");
                const string scSamples = "汉體澪凪髙あア（）脑";
                foreach (char ch in scSamples)
                    Require(scFace.HasCharacter(ch, false, true), "Runtime SC/TC/JP dynamic glyph fallback failed for " + ch);
                checks["subtitleFallbacks"] = new { bakedFaces = baked, bakedPointSize = bakedFaces[0].faceInfo.pointSize, bakedChars = bakedFaces[0].characterTable.Count, runtimeSamples = scSamples };
                var g = StereoSubtitleGeometry.Defaults;
                var cue = new SubtitleCue { Id = "c1", StartMs = 0, EndMs = 600, Text = "测试字幕", Translation = "Test" };
                var plan2d = SubtitlePlanner.PlanCue(cue, null, new Vector4(.18f, .78f, .82f, .96f), g, false);
                Require(plan2d.InPicture && plan2d.Reason == "2d-screen", "2D subtitle should sit on screen plane");
                var nearFrames = new[] {
                    new SubtitleDepthFrame { PtsMs = 0, Shot = 1, Units = "disparity", Confidence = 0.95f, Cols = 2, Rows = 2, Values = new float?[] { 0.001f, 0.001f, 0.002f, 0.002f } },
                    new SubtitleDepthFrame { PtsMs = 300, Shot = 1, Units = "disparity", Confidence = 0.95f, Cols = 2, Rows = 2, Values = new float?[] { 0.001f, 0.002f, 0.002f, 0.002f } },
                    new SubtitleDepthFrame { PtsMs = 550, Shot = 1, Units = "disparity", Confidence = 0.95f, Cols = 2, Rows = 2, Values = new float?[] { 0.001f, 0.001f, 0.002f, 0.002f } },
                };
                var planAdapted = SubtitlePlanner.PlanCue(cue, nearFrames, new Vector4(.18f, .78f, .82f, .96f), g, true);
                Require(planAdapted.InPicture && planAdapted.Reason == "adapted" && planAdapted.ZM < g.ScreenM && planAdapted.ZM >= g.NearM,
                    $"3D adapted stereo subtitle depth unexpected (inPic={planAdapted.InPicture}, reason={planAdapted.Reason}, z={planAdapted.ZM})");
                var extremeFrames = new[] {
                    new SubtitleDepthFrame { PtsMs = 0, Shot = 1, Units = "metres", Confidence = 0.95f, Cols = 2, Rows = 2, Values = new float?[] { 0.45f, 0.45f, 0.45f, 0.45f } },
                    new SubtitleDepthFrame { PtsMs = 300, Shot = 1, Units = "metres", Confidence = 0.95f, Cols = 2, Rows = 2, Values = new float?[] { 0.45f, 0.45f, 0.45f, 0.45f } },
                    new SubtitleDepthFrame { PtsMs = 550, Shot = 1, Units = "metres", Confidence = 0.95f, Cols = 2, Rows = 2, Values = new float?[] { 0.45f, 0.45f, 0.45f, 0.45f } },
                };
                var planLimit = SubtitlePlanner.PlanCue(cue, extremeFrames, new Vector4(.18f, .78f, .82f, .96f), g, true);
                Require(!planLimit.InPicture && planLimit.Reason == "limit", "extreme near foreground must fall back to fixed band");
                var fixedGeom = g; fixedGeom.Mode = SubtitlePlacementMode.Fixed;
                var planFixed = SubtitlePlanner.PlanCue(cue, nearFrames, new Vector4(.18f, .78f, .82f, .96f), fixedGeom, true);
                Require(!planFixed.InPicture && planFixed.Reason == "fixed", "explicit fixed band choice must be preserved");
                var overlapTrack = new SubtitleTrack();
                overlapTrack.Cues.Add(new SubtitleCue { Id = "a", StartMs = 100, EndMs = 900, Text = "A" });
                overlapTrack.Cues.Add(new SubtitleCue { Id = "b", StartMs = 400, EndMs = 1200, Text = "B" });
                overlapTrack.RebuildIndex();
                var overlapList = new System.Collections.Generic.List<SubtitleCue>();
                overlapTrack.GetActiveCues(500, overlapList);
                Require(overlapList.Count == 2 && overlapList[0].Id == "a" && overlapList[1].Id == "b", "overlapping subtitle cues query");

                var subCtrl = top.SubtitleController;
                var subPopup = top.SubtitlePopup;
                Require(subCtrl && subPopup, "subtitle controller and popup must be initialized");
                yield return Until("live subtitle track loaded and displayed", () => subCtrl.HasTrack && subCtrl.IsShowingCue && !string.IsNullOrEmpty(subCtrl.ActiveText), 8);
                Require(subCtrl.ActiveText.Contains("立体字幕") && subCtrl.ActiveTranslation.Contains("Stereo subtitle"),
                    $"bilingual subtitle text mismatch ({subCtrl.ActiveText} / {subCtrl.ActiveTranslation})");
                Click(Named(playBar, "字幕"));
                yield return Until("subtitle popup opened", () => subPopup.IsOpen, 3);
                Require(!repo.Capabilities.CanTranslate && !Named(subPopup.Front,"双语翻译").interactable &&
                    !string.IsNullOrEmpty(subCtrl.TranslationUnavailableReason), "missing translator must disable bilingual request and explain why");
                CaptureHandoffFrame(home, "SubtitlePopup");
                Click(Named(subPopup.Front, "固定字幕带"));
                Require(subCtrl.PlacementMode == SubtitlePlacementMode.Fixed, "fixed placement toggle");
                Click(Named(subPopup.Front, "智能立体"));
                Require(subCtrl.PlacementMode == SubtitlePlacementMode.Auto, "auto placement toggle");
                Click(Named(subPopup.Front, "字号大"));
                Require(subCtrl.SizeTier == 2, "subtitle size tier large");
                Click(Named(subPopup.Front, "字号标准"));
                Require(subCtrl.SizeTier == 1, "subtitle size tier standard");
                Click(Named(subPopup.Front, "字幕开关"));
                yield return Until("subtitle hidden when toggled off", () => !subCtrl.Enabled && !subCtrl.IsShowingCue, 3);
                Click(Named(subPopup.Front, "字幕开关"));
                yield return Until("subtitle restored when toggled on", () => subCtrl.Enabled && subCtrl.IsShowingCue, 3);
                Click(Named(subPopup.Front, "关闭"));
                yield return Until("subtitle popup closed", () => !subPopup.IsOpen, 3);
                checks["subtitles"] = new { plannerAdaptedZ = planAdapted.ZM, limitFallback = true, overlapCount = overlapList.Count,
                    liveText = subCtrl.ActiveText, liveTranslation = subCtrl.ActiveTranslation, popupRoundTrip = true };
            }
            Click(top.videoProgressController.playButton);
            // Verify AVM A (file 17, index 1) -> B (file 18, index 2) -> A (file 17, index 1) fresh session & state_path isolation
            player.SeekToPosition(.38f);
            yield return Until("AVM part A position > 2.5s before A->B->A switch", () => player.PositionMs >= 2500, 12);
            string avmSessionA1 = player.currentTrackedPlaySessionId;
            Require(manager.SwitchPart(2), "AVM A->B switch rejected");
            yield return Until("AVM switched to part B (file 18)", () =>
                manager.CurrentPartIndex == 2 && manager.SelectedPartIndex == 2 &&
                player.HasFrame && player.currentTrackedPlaySessionId != avmSessionA1 &&
                !player.resumeTransitionActive, 24);
            string avmSessionB = player.currentTrackedPlaySessionId;
            yield return VerifyScrub(top.videoProgressController, "scrubAvmPartB", false);
            Require(manager.SwitchPart(1), "AVM B->A switch rejected");
            yield return Until("AVM switched back to part A (file 17) with fresh ticket & preserved resume", () =>
                manager.CurrentPartIndex == 1 && manager.SelectedPartIndex == 1 &&
                player.HasFrame && player.currentTrackedPlaySessionId != avmSessionB &&
                !player.resumeTransitionActive && player.PositionMs >= 2200, 24);
            partSession = player.currentTrackedPlaySessionId;
            yield return VerifyScrub(top.videoProgressController, "scrubAvmPartA", false);
            player.SeekToPosition(.88f);
            yield return Until("next part",()=>player.HasFrame && player.currentTrackedPlaySessionId!=partSession,24);
            CheckStereo(player.VideoTexture,"lastPartStereo",true);
            player.SeekToPosition(.88f);
            yield return Until("playlist finished",()=>!player.IsPlaying.Value && !player.IsLoading);
            manager.SetPanoramicView(true);
            yield return Until("re-entered pano before exit",()=>player.IsPanoMode.Value,4);
            Back();yield return Closed();
            Require(!player.IsPanoMode.Value && home.Presentation.State==CatalogPlaybackTransition.Phase.Library &&
                (vm.CurrentView.Value==null || !vm.CurrentView.Value.IsFeedStream),
                "exiting pano playback should return directly to library selection page");
            {
                // Regression: false-positive VR180/VR360 detection & recovery via "2D 播放" or manual 平面 + 2D switch.
                var detectProj = typeof(BilibiliClient).GetMethod("DetectProjection", BindingFlags.Static | BindingFlags.NonPublic);
                Require(detectProj != null, "BilibiliClient.DetectProjection missing");
                Require((string)detectProj.Invoke(null, new object[] { "烤箱180度烤鸡翅", "" }) == "flat" &&
                    (string)detectProj.Invoke(null, new object[] { "普通视频", "剧情180°大反转" }) == "flat" &&
                    (string)detectProj.Invoke(null, new object[] { "360度无死角评测", "" }) == "flat" &&
                    (string)detectProj.Invoke(null, new object[] { "180度全景海滩", "" }) == "VR180" &&
                    (string)detectProj.Invoke(null, new object[] { "360°全景漫游", "" }) == "VR360",
                    "BilibiliClient.DetectProjection false positive / missed VR keyword");
                var inferAvm = typeof(VideoPlayerManager).GetMethod("InferAvmFormat", BindingFlags.Static | BindingFlags.NonPublic);
                Require(inferAvm != null, "VideoPlayerManager.InferAvmFormat missing");
                object[] inferArgs1 = { new Feed { title = "ABC-123 180度開脚.mp4", catalogMedia = new CatalogMedia { Source = "local", Projection = "flat", Layout = "mono" } },
                    new NetworkManager.AvmPlayback { IsVr = false, Filename = "ABC-123 180度開脚.mp4" }, null, null, false };
                inferAvm.Invoke(null, inferArgs1);
                Require((string)inferArgs1[2] == "flat" && (string)inferArgs1[3] == "mono" && !(bool)inferArgs1[4],
                    $"InferAvmFormat false positive on 180度 filename: {inferArgs1[2]}/{inferArgs1[3]}/{inferArgs1[4]}");
                object[] inferArgs2 = { new Feed { title = "VR movie", catalogMedia = new CatalogMedia { Source = "local", Native = true, Projection = "VR180", Layout = "sbs" } },
                    new NetworkManager.AvmPlayback { IsVr = true, Filename = "ABC-123-2D.mp4" }, null, null, false };
                inferAvm.Invoke(null, inferArgs2);
                Require((string)inferArgs2[2] == "flat" && (string)inferArgs2[3] == "mono" && !(bool)inferArgs2[4],
                    $"InferAvmFormat should treat explicit -2D part as flat/mono: {inferArgs2[2]}/{inferArgs2[3]}/{inferArgs2[4]}");

                // 1) Click "2D 播放" on VR-flagged AVM movie -> must start directly in Flat + full-frame mono (no pano, no half-frame flatten).
                yield return Until("local card visible for 2D play regression", () => home.VisibleCards.Any(c => c.Media.MovieId == 17));
                Click(home.VisibleCards.First(c => c.Media.MovieId == 17).OpenButton);
                yield return Until("drawer reopened for 2D 播放 check", () => home.Drawer.IsOpen && Named(home.Drawer.Front, "2D 播放") != null);
                Click(Named(home.Drawer.Front, "2D 播放"));
                yield return Until("2D 播放 first frame", () => player.HasFrame && home.Presentation.State == CatalogPlaybackTransition.Phase.Playing, 32);
                yield return null;
                yield return null;
                Require(player.Projection == MyVulkanSurfacePlugin.VideoProjection.Flat &&
                    player.StereoLayout == 0 && !player.IsPanoMode.Value && !manager.IsNativeStereoMedia &&
                    manager.TopBarModeLabel() == "2D" &&
                    Relighted.GetSpaitalVideoMaterial().GetFloat("_Flatten") < 0.001f,
                    $"2D 播放 on VR-flagged AVM movie failed to play flat 2D (proj={player.Projection}, layout={player.StereoLayout}, pano={player.IsPanoMode.Value}, native={manager.IsNativeStereoMedia}, mode={manager.TopBarModeLabel()})");
                yield return VerifyScrub(top.videoProgressController, "scrubAvm2D", false);
                Back(); yield return Closed();

                // 2) Open VR-flagged AVM movie via "播放 3D" -> manual FormatPopup 平面 + 2D must genuinely restore StereoLayout=0 & persist across part switch.
                yield return Until("local card visible for manual 2D recovery", () => home.VisibleCards.Any(c => c.Media.MovieId == 17));
                Click(home.VisibleCards.First(c => c.Media.MovieId == 17).OpenButton);
                yield return Until("drawer reopened for 播放 3D recovery", () => home.Drawer.IsOpen && Named(home.Drawer.Front, "播放 3D") != null);
                Click(Named(home.Drawer.Front, "播放 3D"));
                yield return Until("VR180 entered pano before manual recovery", () =>
                    player.HasFrame && player.IsPanoMode.Value && player.Projection == MyVulkanSurfacePlugin.VideoProjection.Equirect180 &&
                    player.StereoLayout == 1 && manager.IsNativeStereoMedia, 32);
                var fmtPopup = top.FormatPopup;
                Click(Named(panoCtrl.panoModeParentUI.transform, "全景格式"));
                yield return Until("format popup open in pano for manual recovery", () => fmtPopup && fmtPopup.IsOpen, 4);
                Click(Named(fmtPopup.Front, "平面"));
                yield return Until("manual 平面 exited pano", () => !player.IsPanoMode.Value && player.Projection == MyVulkanSurfacePlugin.VideoProjection.Flat, 6);
                Click(Named(fmtPopup.Front, "2D"));
                yield return null;
                Require(player.StereoLayout == 0 && !manager.IsNativeStereoMedia &&
                    manager.TopBarModeLabel() == "2D" &&
                    Relighted.GetSpaitalVideoMaterial().GetFloat("_Flatten") < 0.001f,
                    $"Manual 平面+2D on VR-flagged media left half-frame stereo active (layout={player.StereoLayout}, native={manager.IsNativeStereoMedia}, mode={manager.TopBarModeLabel()})");
                int targetPart = manager.CurrentPartIndex == 1 ? 2 : 1;
                string beforeSwitchSession = player.currentTrackedPlaySessionId;
                Require(manager.SwitchPart(targetPart), "Part switch after manual flat 2D override rejected");
                yield return Until("part switch preserved manual flat 2D", () =>
                    manager.CurrentPartIndex == targetPart && player.HasFrame &&
                    player.currentTrackedPlaySessionId != beforeSwitchSession && !player.resumeTransitionActive, 24);
                Require(player.Projection == MyVulkanSurfacePlugin.VideoProjection.Flat &&
                    player.StereoLayout == 0 && !player.IsPanoMode.Value && !manager.IsNativeStereoMedia,
                    $"Part switch lost manual flat 2D override (proj={player.Projection}, layout={player.StereoLayout}, pano={player.IsPanoMode.Value}, native={manager.IsNativeStereoMedia})");
                {
                    // Live PlayMode check on an active Flat video: StereoLayout + NativeEyeFlatten update 3D-linked feathering immediately.
                    int prevLayout = player.StereoLayout;
                    float prevFlatten = player.NativeEyeFlatten;
                    bool prevLink3D = Relighted.GetFeatherLink3D();
                    try
                    {
                        Relighted.SetFeatherLink3D(true, persist: false);
                        Require(!Relighted.IsActiveVideoFlat3D() && !Relighted.IsVideoFeatherEnabled(),
                            "live flat 2D playback with FeatherLink3D must disable feathering");
                        player.SetStereoLayout(1);
                        player.SetNativeEyeFlatten(0f);
                        Require(Relighted.IsActiveVideoFlat3D() && Relighted.IsVideoFeatherEnabled(),
                            "live flat PC/native SBS 3D must enable linked feathering");
                        player.SetNativeEyeFlatten(1f);
                        Require(!Relighted.IsActiveVideoFlat3D() && !Relighted.IsVideoFeatherEnabled(),
                            "live flat 2D single-eye comparison must disable linked feathering");
                        player.SetNativeEyeFlatten(0f);
                        Require(Relighted.IsActiveVideoFlat3D() && Relighted.IsVideoFeatherEnabled(),
                            "restoring stereo from single-eye must re-enable linked feathering");
                    }
                    finally
                    {
                        player.SetNativeEyeFlatten(prevFlatten);
                        player.SetStereoLayout(prevLayout);
                        Relighted.SetFeatherLink3D(prevLink3D, persist: false);
                    }
                }
                fmtPopup.Close();
                Back(); yield return Closed();
                checks["misidentifiedVr180Recovery"] = new { keywordGuards = true, play2DDirectFlatMono = true, manualFlat2DFromPano = true, partSwitchPreserved = true };
            }
            {
                Click(Named(nav,"PC 文件夹"));
                bool AtRoots() => home.InPcFolders && home.State.Loaded && home.State.Items.Count == 2 &&
                    Named(home.MainRoot, "PC folder 1") && !Named(home.ToolbarRoot, "上一级");
                bool AtLastPage() => home.State.Loaded && home.State.Items.Count == 1 &&
                    home.State.Items[0].Title == "Day 61" && Named(home.ToolbarRoot, "上一页") &&
                    !Named(home.ToolbarRoot, "下一页") && Named(home.MainRoot, "PC folder 0");
                yield return Until("two PC roots", AtRoots);
                Require(!home.VisibleCards.Any() && !Named(home.ToolbarRoot, "筛选") &&
                    !home.Grid.m_Content.GetComponentInChildren<RawImage>() && !home.Drawer.IsOpen,
                    "PC folder browser mixed in library artwork or filters");
                Click(Named(home.MainRoot,"PC folder 1"));
                yield return Until("offline PC volume", () => home.State.Message.Contains("磁盘离线"));
                Require(home.CloseTopOverlay(), "back should go up from an offline PC folder");
                yield return Until("back at PC roots", AtRoots);
                Click(Named(home.MainRoot,"PC folder 0"));
                yield return Until("virtual PC list", () => home.State.Loaded && home.State.Items.Count == 60 &&
                    home.Grid.m_Content.childCount > 0 && home.Grid.m_Content.childCount < 60 && Named(home.ToolbarRoot, "下一页"));
                Click(Named(home.ToolbarRoot, "下一页"));
                yield return Until("last page of PC folder", AtLastPage);
                Click(Named(home.MainRoot, "PC folder 0"));
                yield return Until("PC files without detail drawer", () => home.State.Loaded &&
                    home.State.Items.Count == 2 && home.State.Items.All(m => m.IsPcFile) && Named(home.MainRoot, "PC file 1"));
                Click(Named(home.MainRoot, "PC file 1"));
                yield return Until("PC playback from selected file ticket", () => player.HasFrame && player.PositionMs > 700 &&
                    manager.CurrentFileId == (1 << 30) + 2 && manager.CurrentPlayingFeed?.catalogMedia?.IsPcFile == true &&
                    home.Presentation.State == CatalogPlaybackTransition.Phase.Playing, 32);
                yield return VerifyScrub(top.videoProgressController, "scrubPcFile", false);
                Back(); yield return Closed();
                Require(home.InPcFolders && Named(home.MainRoot, "PC file 1") && !home.Drawer.IsOpen && !home.VisibleCards.Any(),
                    "PC playback did not return to the clean file list");
                Click(Named(home.ToolbarRoot, "上一级"));
                yield return Until("return to same parent page", AtLastPage);
                Click(Named(home.ToolbarRoot, "根目录"));
                yield return Until("jump to PC roots", AtRoots);
                Click(Named(home.ToolbarRoot, "刷新"));
                yield return Until("refresh PC roots", AtRoots);
                Click(Named(home.ToolbarRoot, "最近播放"));
                yield return Until("pc recent recorded played file", () => home.InPcFolders && home.State.Tab == "pc_recent" &&
                    home.State.Items.Count >= 1 && home.State.Items[0].Title == "Trip-2-SBS.mp4");
                Require(repo.PcFolderRecentItems.Count >= 1 && repo.PcFolderRecentItems[0].FileBytes == 5_000_000_000L,
                    $"pc recent initial FileBytes mismatch: {(repo.PcFolderRecentItems.Count > 0 ? repo.PcFolderRecentItems[0].FileBytes : -1)}");
                // Replaying a PC folder video from Tasks provides FileBytes=0; Record must preserve known FileBytes.
                var taskReplayPc = new CatalogMedia
                {
                    Source = "local",
                    LibraryId = home.State.Items[0].LibraryId,
                    MovieId = (1 << 30) + 2,
                    FileId = (1 << 30) + 2,
                    Title = "Trip-2-SBS.mp4",
                    Uri = CatalogMedia.AvmPartUri((1 << 30) + 2, (1 << 30) + 2),
                    FileBytes = 0
                };
                repo.RecordPcFolderRecent(taskReplayPc);
                Require(repo.PcFolderRecentItems[0].FileId == (1 << 30) + 2 && repo.PcFolderRecentItems[0].FileBytes == 5_000_000_000L,
                    $"pc recent task replay zeroed FileBytes: {repo.PcFolderRecentItems[0].FileBytes}");
                // Record a stale unshared PC file id (404 on backend) and verify opening it cleans up the stale entry.
                var stalePc = new CatalogMedia
                {
                    Source = "local",
                    LibraryId = home.State.Items[0].LibraryId,
                    MovieId = (1 << 30) + 999,
                    FileId = (1 << 30) + 999,
                    Title = "Removed-Stale.mp4",
                    Uri = CatalogMedia.AvmPartUri((1 << 30) + 999, (1 << 30) + 999)
                };
                repo.RecordPcFolderRecent(stalePc);
                yield return Until("stale pc entry visible at top of recent", () => home.State.Items.Count >= 2 && home.State.Items[0].FileId == stalePc.FileId);
                Click(Named(home.MainRoot, "PC file 0"));
                yield return Until("404 stale pc file toast and auto-removal", () =>
                    home.InPcFolders && home.State.Tab == "pc_recent" &&
                    vm.CurrentView.Value?.ViewType == ViewModel.PlayerViewType.Search &&
                    !repo.PcFolderRecentItems.Any(m => m.FileId == stalePc.FileId) &&
                    !home.State.Items.Any(m => m.FileId == stalePc.FileId) &&
                    home.State.Items.Count >= 1 && home.State.Items[0].Title == "Trip-2-SBS.mp4" &&
                    home.MainRoot.Find("Feedback/Text")?.GetComponent<TMP_Text>()?.text?.Contains("已取消共享或不存在") == true, 12);
                yield return Closed();
                Click(Named(home.ToolbarRoot, "图片查看"));
                yield return Until("photo roots", () => Named(home.MainRoot, "Photo folder 0"));
                Click(Named(home.MainRoot, "Photo folder 0"));
                yield return Until("virtual photo previews", () => home.State.Loaded && home.State.Items.Count == 60 &&
                    home.Grid.m_Content.childCount < 60 && Named(home.MainRoot, "Photo file 0") &&
                    Named(home.MainRoot, "Photo file 0").GetComponentInChildren<RawImage>().texture?.width == 320);
                int beforePhotos = PlayerPrefs.GetInt(FlatPref, 0);
                PlayerPrefs.SetInt(FlatPref, 0);
                Click(Named(home.MainRoot, "Photo file 0"));
                var sharedBackingView = UnityEngine.Object.FindFirstObjectByType<SharedBackgroundPanelView>(FindObjectsInactive.Include);
                var uiCtrl = UIController.GetInstance();
                var photoBar = home.Presentation.PhotoControls;
                Material PhotoMaterial() => home.PhotoScreenTransform ? home.PhotoScreenTransform.GetComponent<MeshRenderer>()?.sharedMaterial : null;
                yield return Until("mono photo", () => PhotoMaterial()?.mainTexture?.width == 320);
                var photoRenderer = home.PhotoScreenTransform ? home.PhotoScreenTransform.GetComponent<MeshRenderer>() : null;
                Require(home.PhotoScreenTransform && home.PhotoScreenTransform.parent == Relighted.GetUIParentTransform() &&
                    home.PhotoScreenTransform.gameObject.activeInHierarchy && photoRenderer && photoRenderer.enabled,
                    "photo screen must be parented under active UIParent with enabled MeshRenderer");
                Require(PhotoMaterial().GetFloat("_ResolutionPaywallAlpha") > 0.99f,
                    "photo viewer must not inherit zero video switch alpha");
                Require(!sharedBackingView || !sharedBackingView.sharedBackgroundPanel.activeSelf,
                    "photo viewer should hide SharedBackgroundPanel outer frame");
                var leftRailGroup = uiCtrl && uiCtrl.LeftTabPanelTransform ? uiCtrl.LeftTabPanelTransform.GetComponent<CanvasGroup>() : null;
                Require(leftRailGroup != null && leftRailGroup.alpha < 0.01f && !leftRailGroup.interactable,
                    "photo viewer should hide left navigation rail");
                var originalPhoto = PhotoMaterial().mainTexture;
                Click(Named(photoBar, "图片 3D"));
                Require(VideoPlayerManager.Flat3DEnabled, "photo enable did not use flat preference");
                Click(Named(photoBar, "图片 3D"));
                yield return new WaitForSecondsRealtime(.25f);
                Require(!VideoPlayerManager.Flat3DEnabled && PhotoMaterial().GetFloat("_StereoLayout") == 0,
                    "cancelled photo conversion came back");
                Click(Named(photoBar, "图片 3D"));
                yield return Until("stereo photo", () => PhotoMaterial()?.mainTexture?.width == 640);
                VerifyStereoPhoto(PhotoMaterial());
                var stereoPhoto = PhotoMaterial().mainTexture;
                Require(BarLabel(photoBar,"PhotoMeta").text.Contains("精细 V3"), "missing PC model label");
                Click(Named(photoBar, "图片 3D"));
                Require(!VideoPlayerManager.Flat3DEnabled && PhotoMaterial().mainTexture == originalPhoto &&
                    PhotoMaterial().GetFloat("_StereoLayout") == 0, "2D comparison did not restore the original");
                Relighted.SetFeatherLink3D(true, persist: false);
                yield return null;
                Require(PhotoMaterial().GetFloat("_FeatherWidth") < 0.0001f && PhotoMaterial().GetFloat("_CornerRNorm") > 0.005f,
                    "2D photo with feather-3D link enabled must drop feather while keeping clean rounded corners");
                Click(Named(photoBar, "图片 3D"));
                Require(VideoPlayerManager.Flat3DEnabled && PhotoMaterial().mainTexture == stereoPhoto &&
                    PhotoMaterial().GetFloat("_StereoLayout") == 1, "3D comparison did not reuse the stereo pair");
                yield return null;
                Require(PhotoMaterial().GetFloat("_FeatherWidth") > 0.01f,
                    "3D photo with feather-3D link enabled must re-enable feathering");
                var photoEnvMgr = VirtualEnvironmentManager.Instance;
                var photoBright = Find<BrightnessController>();
                if (photoBright && photoBright.brightnessButton)
                {
                    Click(Named(photoBar, "亮度与羽化"));
                    yield return Until("photo brightness bar opened", () => photoBright.brightnessMode &&
                        photoBright.FeatherLink3DButton && photoBright.FeatherLink3DButton.gameObject.activeInHierarchy &&
                        Mathf.Abs(photoBright.topBarBackGround.sizeDelta.x - BrightnessController.BrightnessModeTopBarWidth) < 0.5f, 3);
                    CheckToolbarHit(photoBright.FeatherModeButton, photoBright.topbarBoxCollider);
                    CheckToolbarHit(photoBright.FeatherLink3DButton, photoBright.topbarBoxCollider);
                    CheckToolbarHit(photoBright.ImmersiveRelightButton, photoBright.topbarBoxCollider);
                    Click(photoBright.backButton);
                    yield return Until("photo brightness bar closed", () => !photoBright.brightnessMode &&
                        photoBar.gameObject.activeInHierarchy &&
                        Mathf.Abs(photoBright.topBarBackGround.sizeDelta.x - BrightnessController.StandardTopBarWidth) < 1f &&
                        Named(photoBar, "图片 3D") != null, 3);
                }
                // Real runtime hover regression test on PhotoToolbar: tooltip must never overlap photo title RectTransform.
                {
                    var photoTransport = photoBar.Find("PhotoTransport") as RectTransform;
                    var photoDepthBtn = Named(photoBar, "图片 3D");
                    var photoTitleMask = photoTransport ? photoTransport.Find("PhotoTitleMask") as RectTransform : null;
                    var photoHoverTip = photoTransport ? photoTransport.Find("PhotoHoverTip") as RectTransform : null;
                    var photoTitleLbl = BarLabel(photoBar, "PhotoTitle");
                    Require(photoTransport && photoDepthBtn && photoTitleMask && photoHoverTip && photoTitleLbl, "missing PhotoToolbar hover verification targets");
                    Canvas.ForceUpdateCanvases();
                    float basePhotoTitleW = photoTitleMask.rect.width;
                    var pev = new UnityEngine.EventSystems.PointerEventData(UnityEngine.EventSystems.EventSystem.current);
                    UnityEngine.EventSystems.ExecuteEvents.Execute(photoDepthBtn.gameObject, pev, UnityEngine.EventSystems.ExecuteEvents.pointerEnterHandler);
                    yield return Until("photo hover tooltip becomes visible", () => photoHoverTip.gameObject.activeInHierarchy, 2);
                    var pTitleCorners = new Vector3[4];
                    var pTipCorners = new Vector3[4];
                    photoTitleMask.GetWorldCorners(pTitleCorners);
                    photoHoverTip.GetWorldCorners(pTipCorners);
                    float pTitleMaxX = photoTransport.InverseTransformPoint(pTitleCorners[2]).x;
                    float pTipMinX = photoTransport.InverseTransformPoint(pTipCorners[0]).x;
                    Require(!photoTitleLbl.enabled || pTitleMaxX <= pTipMinX - 8f,
                        $"real photo hover tooltip overlapped title (titleMaxX={pTitleMaxX:F1}, tipMinX={pTipMinX:F1}, titleEnabled={photoTitleLbl.enabled})");
                    UnityEngine.EventSystems.ExecuteEvents.Execute(photoDepthBtn.gameObject, pev, UnityEngine.EventSystems.ExecuteEvents.pointerExitHandler);
                    yield return Until("photo hover tooltip hides and restores title width", () =>
                        !photoHoverTip.gameObject.activeSelf && photoTitleLbl.enabled &&
                        Mathf.Abs(photoTitleMask.rect.width - basePhotoTitleW) < 1f, 2);
                }
                if (photoEnvMgr)
                {
                    bool prevPhotoOutward = Relighted.GetOutwardFeatherMode();
                    photoEnvMgr.SelectEnvironment("crystal-grotto", immediate: true, persist: false);
                    Relighted.SetOutwardFeatherMode(true, persist: false);
                    yield return null;
                    Require(PhotoMaterial().GetFloat("_VirtualEnvFeather") > 0.5f &&
                        PhotoMaterial().GetFloat("_OutwardFeatherMode") > 0.5f &&
                        home.PhotoEnvSkirtObject && home.PhotoEnvSkirtObject.activeInHierarchy &&
                        home.PhotoEnvSkirtMaterial && home.PhotoEnvSkirtMaterial.GetFloat("_OutwardPad") > 0.5f,
                        "3D photo in virtual environment must enable unified outward skirt and _VirtualEnvFeather when outward mode is active");
                    Click(Named(photoBar, "图片 3D"));
                    yield return null;
                    Require(PhotoMaterial().GetFloat("_FeatherWidth") < 0.0001f &&
                        (!home.PhotoEnvSkirtObject || !home.PhotoEnvSkirtObject.activeSelf),
                        "2D photo in virtual environment with feather-3D link enabled must disable feather and env skirt");
                    Click(Named(photoBar, "图片 3D"));
                    yield return null;
                    Relighted.SetOutwardFeatherMode(prevPhotoOutward, persist: false);
                    photoEnvMgr.SelectEnvironment("passthrough", immediate: true, persist: false);
                    yield return null;
                }
                Relighted.SetFeatherLink3D(false, persist: false);
                yield return null;
                Require(home.PhotoBackdropObject && home.PhotoBackdropObject.activeInHierarchy,
                    "passthrough photo in original feather mode (non-immersive, non-outward) must keep SpatialVideoGlowing backdrop active");
                Relighted.SetFeatherLink3D(true, persist: false);
                Click(Named(photoBar, "图片 3D"));
                yield return null;
                Require(!home.PhotoBackdropObject || !home.PhotoBackdropObject.activeSelf,
                    "2D passthrough photo with feather-3D link enabled must hide SpatialVideoGlowing backdrop");
                Click(Named(photoBar, "图片 3D"));
                Relighted.SetFeatherLink3D(false, persist: false);
                yield return null;
                bool LocalPhoto(int w, int h) => PhotoMaterial() && PhotoMaterial().GetFloat("_OnDevice3D") == 1 &&
                    PhotoMaterial().GetFloat("_StereoLayout") == 0 && PhotoMaterial().GetTexture("_DepthTex")?.width == w &&
                    PhotoMaterial().GetTexture("_DepthTex")?.height == h;
                var videoMaterial = Relighted.GetSpaitalVideoMaterial();
                var videoMain = videoMaterial.mainTexture;
                Click(Named(photoBar, "端侧"));
                Click(Named(photoBar, "电脑"));
                yield return new WaitForSecondsRealtime(.25f);
                Require(PhotoMaterial().mainTexture == stereoPhoto, "late device switch replaced PC pair");
                Click(Named(photoBar, "端侧"));
                yield return Until("single frame landscape depth", () => LocalPhoto(320, 192), 20);
                var depthController = home.PhotoScreenTransform.GetComponent<OnDeviceDepthController>();
                var firstDepth = PhotoMaterial().GetTexture("_DepthTex");
                Require(PhotoMaterial().mainTexture == originalPhoto && !depthController.enabled,
                    "device photo must render full source and stop inference");
                VerifyStereoPhoto(PhotoMaterial(), true);
                Click(Named(photoBar, "图片 3D"));
                Require(PhotoMaterial().GetFloat("_OnDevice3D") == 0 && !VideoPlayerManager.Flat3DEnabled,
                    "device photo 2D switch failed");
                Click(Named(photoBar, "图片 3D"));
                Require(LocalPhoto(320, 192) && PhotoMaterial().GetTexture("_DepthTex") == firstDepth &&
                    depthController.CompletedInferences == 1, "device comparison reran inference");
                Click(Named(photoBar, "电脑"));
                Require(PhotoMaterial().mainTexture == stereoPhoto && PhotoMaterial().GetFloat("_OnDevice3D") == 0,
                    "device to PC did not restore cached pair");
                Click(Named(photoBar, "下一张"));
                yield return Until("portrait and busy GPU fallback", () => PhotoMaterial()?.mainTexture?.width == 180 &&
                    PhotoMaterial().GetFloat("_StereoLayout") == 0 && BarLabel(photoBar,"PhotoMeta").text.Contains("正忙"), 25);
                Require(home.PhotoScreenTransform.localScale.x < home.PhotoScreenTransform.localScale.y,
                    "portrait displayed as landscape");
                Require(VideoPlayerManager.Flat3DEnabled, "busy GPU must not change flat preference");
                Click(Named(photoBar, "端侧"));
                yield return Until("portrait depth after busy PC", () => LocalPhoto(192, 320), 20);
                Require(PhotoMaterial().mainTexture.width == 180 && !firstDepth, "portrait retained stale depth or RGB");
                Click(Named(photoBar, "下一张"));
                yield return Until("next photo follows device preference", () => LocalPhoto(320, 192), 20);
                Require(videoMaterial.mainTexture == videoMain && PlayerPrefs.GetInt(PhotoDevicePref) == 1,
                    "photo changed video material or lost source choice");
                var closingScreen = home.PhotoScreenTransform;
                Relighted.SetSwipeTiltVisualAlpha(0.75f);
                Require(home.CloseTopOverlay(), "back failed to close the photo");
                yield return Until("photo grid restored", () => Named(home.MainRoot,"Photo file 1") &&
                    !home.PhotoScreenTransform && !closingScreen && !depthController);
                Require(Relighted.GetCurrentPhotoVisualAlpha() > 0.99f,
                    "closing photo mid-swipe must reset shared swipe visual alpha");
                Require(!sharedBackingView || sharedBackingView.sharedBackgroundPanel.activeSelf,
                    "closing photo viewer should restore SharedBackgroundPanel");
                Require(leftRailGroup != null && leftRailGroup.alpha > 0.99f && leftRailGroup.interactable,
                    "closing photo viewer should restore left navigation rail");
                Require(!depthController && videoMaterial.mainTexture == videoMain, "closing album leaked photo controller");
                Click(Named(home.ToolbarRoot, "下一页"));
                yield return Until("last photo page", () => home.State.Loaded && home.State.Items.Count == 1 && Named(home.MainRoot,"Photo file 0"));
                Click(Named(home.MainRoot, "Photo file 0"));
                yield return Until("device source persisted", () => LocalPhoto(320, 192), 20);
                Click(Named(photoBar, "电脑"));
                yield return Until("automatic photo 3D with desktop model", () => PhotoMaterial()?.mainTexture?.width == 640 &&
                    BarLabel(photoBar,"PhotoMeta").text.Contains("标准 V2"));
                Click(Named(photoBar, "图片 3D"));
                Click(Named(photoBar, "上一张"));
                yield return Until("previous photo across page boundary", () => home.State.Items.Count == 60 &&
                    BarLabel(photoBar,"PhotoTitle").text == "Photo 60.jpg" && PhotoMaterial()?.mainTexture?.width == 320);
                Click(Named(photoBar, "返回相册"));
                Click(Named(home.ToolbarRoot, "视频查看"));
                yield return Until("separate PC roots restored", AtRoots);
                PlayerPrefs.SetInt(FlatPref, beforePhotos);
                checks["photos"] = new { virtualGrid=true, eyeOrder=true, feather=true, fallback=true, crossPage=true,
                    flatPreference=true, compareOriginal=true, desktopModel=true, deviceInference=true, singleFrame=true };
                Click(Named(nav, "AVM 片匣"));
                yield return Until("AVM cards restored", () => home.Source == "local" && home.VisibleCards.Any(c=>c.Media?.MovieId == 17));
                checks["pcFolders"] = new { roots=2, virtualRows=true, offline=true, selectedFilePlayback=true, restoredPage=true, localRecent=true, stale404Removed=true };
            }
            yield return Fixture("publish-progressive");
            net.StartCoroutine(repo.Refresh());
            yield return Until("published progressive items",()=>repo.Jobs.Any(j=>j.Id=="event") && repo.Jobs.Any(j=>j.Id=="broken-cache"));
            Feed Partial(string id)
            {
                var entry=repo.Jobs.Single(j=>j.Id==id);
                return new Feed {uuid="spatial:"+id,title=id,video_url=entry.Hls,seekable=false,duration=8,stereo_mode="sbs"};
            }
            vm.SwitchToFeedStreamView(); manager.PlayFeed(Partial("event"));
            yield return Until("growing EVENT first frame",()=>player.HasFrame && player.PositionMs>0,32);
            yield return Until("partial status",()=>manager.CurrentPlayingFeed.cacheProgress>=.39f);
            yield return Until("partial playback status and lock",()=>BarLabel(playBar,"Playback status").text.Contains("暂不可跳转") &&
                BarLabel(playBar,"Playback status").transform.Find("Seek locked").gameObject.activeInHierarchy);
            Require(!player.CanSeek && !progress.videoProgressSlider.interactable && top.TopBarTittle.text=="event","partial seeking");
            player.SeekToPosition(.9f);yield return Fixture("advance-event");
            yield return Until("advancing EVENT",()=>player.PositionMs>2800 && player.IsPlaying.Value && player.CanSeek,32);
            manager.PlayFeed(Partial("broken-cache"));
            yield return Until("partial error",()=>player.PlaybackError=="空间视频缓存失败" && !player.CanSeek);
            manager.PlayFeed(new Feed{uuid="invalid",title="Invalid"});
            Require(!player.HasFrame && player.PlaybackError!=null,"invalid media reports ready");
            Back();yield return Closed();
            checks["growingEvent"]=new { firstFrameBeforePublication=true, partialLocked=true, fullSeek=true, terminalError=true };
            {
                vm.SwitchToSettingsView();
                var settingsView = UnityEngine.Object.FindFirstObjectByType<SettingsPanelView>(FindObjectsInactive.Include);
                Require(settingsView && settingsView.versionCode, "SettingsPanelView missing");
                var settingsRoot = settingsView.versionCode.transform.parent.parent;
                var settingsCanvasGroup = settingsRoot.GetComponentInParent<CanvasGroup>();
                yield return Until("settings audio controls built", () =>
                    settingsRoot.GetComponentsInChildren<Button>(true).Any(b => b.name == "AudioModeSpatial" && b.isActiveAndEnabled && b.IsInteractable()) &&
                    (!settingsCanvasGroup || settingsCanvasGroup.alpha >= 0.99f), 5);
                var settingsTexts = settingsRoot.GetComponentsInChildren<TMP_Text>(true);
                Require(settingsTexts.Any(t => t.text == "设置") && settingsTexts.Any(t => t.text == "版本"),
                    "Settings panel header and version labels must be unified in Chinese");
                Require(!GameObject.Find("themeSettings") && !GameObject.Find("EnableFrostedGlassUIPanel") && UIThemeManager.IsFrostedTheme,
                    "Classic theme switch and permission modal must be removed");
                var permBtn = settingsRoot.GetComponentsInChildren<Button>(true).FirstOrDefault(b => b.name == "EnablePassthroughGlassPermission");
                Require(permBtn && !permBtn.gameObject.activeSelf, "Passthrough permission button must exist and stay hidden when permission is not needed");
                var anchoredBtn = settingsRoot.GetComponentsInChildren<Button>(true).First(b => b.name == "AudioModeAnchored");
                var anchoredTint = anchoredBtn.targetGraphic.canvasRenderer.GetColor();
                Require(anchoredTint.r >= 0.99f && anchoredTint.a >= 0.99f,
                    $"Settings PillButton CanvasRenderer tint stuck at {anchoredTint} instead of white");
                CaptureHandoffFrame(home, "SettingsAudio");
                Button SettingsBtn(string n) => settingsRoot.GetComponentsInChildren<Button>(true).First(b => b.name == n);
                int savedMode = SpatialAudioBridge.Mode;
                int savedPreset = SpatialAudioBridge.Preset;
                bool savedFollow = SpatialAudioBridge.FollowSceneReverb;
                Click(SettingsBtn("AudioModeSpatial"));
                Require(SpatialAudioBridge.Mode == SpatialAudioBridge.ModeSpatial, "spatial audio mode switch");
                Click(SettingsBtn("AudioModeOff"));
                Require(SpatialAudioBridge.Mode == SpatialAudioBridge.ModeOff, "passthrough audio mode switch");
                Click(SettingsBtn("AudioModeAnchored"));
                Require(SpatialAudioBridge.Mode == SpatialAudioBridge.ModeAnchored, "anchored audio mode switch");
                Click(SettingsBtn("AudioPresetCinema"));
                Require(SpatialAudioBridge.Preset == 1, "cinema audio preset switch");
                Click(SettingsBtn("AudioPresetStandard"));
                Require(SpatialAudioBridge.Preset == 0, "standard audio preset switch");
                Click(SettingsBtn("AudioFollowSceneReverb"));
                Require(SpatialAudioBridge.FollowSceneReverb == !savedFollow, "follow scene reverb toggle");
                Click(SettingsBtn("AudioFollowSceneReverb"));
                Require(SpatialAudioBridge.FollowSceneReverb == savedFollow, "follow scene reverb restore");
                SpatialAudioBridge.SetEnvironmentReverb(new SpatialAudioBridge.EnvironmentReverbProfile("CrystalGrotto", -10f, 0.68f, 6500f, 2.0f));
                Require(SpatialAudioBridge.ActiveEnvironmentReverb.HasValue && SpatialAudioBridge.ActiveEnvironmentReverb.Value.Name == "CrystalGrotto",
                    "scene environment reverb hook");
                SpatialAudioBridge.ClearEnvironmentReverb();
                Require(!SpatialAudioBridge.ActiveEnvironmentReverb.HasValue, "scene environment reverb cleared");
                SpatialAudioBridge.SetMode(savedMode);
                SpatialAudioBridge.SetPreset(savedPreset);
                // Verify AVM 片匣 visibility toggle in Settings hides only AVM 片匣 (preserving PC 文件夹 & Tasks) and smoothly folds active local view.
                vm.NavigateBack();
                home.Navigate("local");
                yield return Until("on local before hiding AVM library", () => home.Source == "local" && !home.InTasks, 6);
                vm.SwitchToSettingsView();
                yield return Until("ToggleAvmLibrary button ready", () =>
                    SettingsBtn("ToggleAvmLibrary").isActiveAndEnabled && SettingsBtn("ToggleAvmLibrary").IsInteractable() &&
                    (!settingsCanvasGroup || settingsCanvasGroup.alpha >= 0.99f), 5);
                Click(SettingsBtn("ToggleAvmLibrary"));
                Require(!repo.Capabilities.AvmEnabled && !repo.Capabilities.CanShowAvmLibrary && repo.Capabilities.CanBrowsePcFolders && repo.Capabilities.CanShowTasks,
                    "Disabling AVM library must hide AVM library while keeping PC folders and tasks");
                Require(Named(nav, "AVM 片匣") == null && Named(nav, "PC 文件夹") != null,
                    "Nav rail must hide AVM 片匣 while keeping PC 文件夹 visible");
                vm.NavigateBack();
                yield return Until("hiding AVM library folded smoothly to PC folders", () => !home.InTasks && home.InPcFolders, 6);
                vm.SwitchToSettingsView();
                yield return Until("ToggleAvmLibrary ready to re-enable", () =>
                    SettingsBtn("ToggleAvmLibrary").isActiveAndEnabled && SettingsBtn("ToggleAvmLibrary").IsInteractable() &&
                    (!settingsCanvasGroup || settingsCanvasGroup.alpha >= 0.99f), 5);
                Click(SettingsBtn("ToggleAvmLibrary"));
                Require(repo.Capabilities.AvmEnabled && repo.Capabilities.CanShowAvmLibrary && Named(nav, "AVM 片匣") != null,
                    "Re-enabling AVM library in Settings did not restore rail entry immediately");
                vm.NavigateBack();
                // P1 regression: toggling AvmEnabled (away from Tasks, via Settings while on Tasks, and in-place on Tasks)
                // must keep taskSourceFilter and the "来源筛选" dropdown options synchronized when no AVM tasks remain.
                Transform ActiveTaskSourcePopup()
                {
                    for (int i = 0; i < home.MainRoot.childCount; i++)
                    {
                        var child = home.MainRoot.GetChild(i);
                        if (child.name == "任务来源" && child.gameObject.activeSelf) return child;
                    }
                    return null;
                }
                Require(!repo.Jobs.Any(j => j.Media != null && j.Media.Source == "local" && !j.Media.IsPcLocalSource),
                    "Fixture must have 0 AVM jobs before P1 task source filter sync check");
                bool Ready(Button b) => b && b.isActiveAndEnabled && b.IsInteractable();
                home.Navigate("tasks");
                yield return Until("tasks open for P1 filter sync", () =>
                    home.InTasks && Ready(Named(home.ToolbarRoot, "来源筛选")) && home.VisiblePlayableTaskPlaylist().Count > 0, 6);
                int allPlayableTasks = home.VisiblePlayableTaskPlaylist().Count;
                Click(Named(home.ToolbarRoot, "来源筛选"));
                yield return Until("task source picker shows AVM initially", () =>
                {
                    var p = ActiveTaskSourcePopup();
                    return p != null && Ready(Named(p, "AVM 片匣"));
                }, 4);
                Click(Named(ActiveTaskSourcePopup(), "AVM 片匣"));
                yield return Until("task filtered to local yields 0 playable", () =>
                    home.VisiblePlayableTaskPlaylist().Count == 0 &&
                    Named(home.ToolbarRoot, "来源筛选")?.GetComponentInChildren<TMP_Text>(true)?.text == "AVM 片匣", 4);
                // Scenario A: leave Tasks -> disable AVM in Settings -> return to Tasks.
                home.Navigate("bilibili");
                yield return Until("left tasks to bilibili before hiding AVM", () => !home.InTasks && home.Source == "bilibili", 6);
                vm.SwitchToSettingsView();
                yield return Until("ToggleAvmLibrary ready for P1 off", () =>
                    Ready(SettingsBtn("ToggleAvmLibrary")) &&
                    (!settingsCanvasGroup || settingsCanvasGroup.alpha >= 0.99f), 5);
                Click(SettingsBtn("ToggleAvmLibrary"));
                Require(!repo.Capabilities.AvmEnabled, "P1 failed to disable AvmEnabled in Settings");
                vm.NavigateBack();
                yield return Until("returned to bilibili after P1 disable", () => !home.InTasks && home.Source == "bilibili", 6);
                home.Navigate("tasks");
                yield return Until("tasks normalized to all after returning with AVM disabled", () =>
                    home.InTasks && Ready(Named(home.ToolbarRoot, "来源筛选")) &&
                    Named(home.ToolbarRoot, "来源筛选").GetComponentInChildren<TMP_Text>(true).text == "全部来源" &&
                    home.VisiblePlayableTaskPlaylist().Count == allPlayableTasks, 6);
                Click(Named(home.ToolbarRoot, "来源筛选"));
                yield return Until("task source picker opened without AVM", () =>
                {
                    var p = ActiveTaskSourcePopup();
                    return p != null && Ready(Named(p, "全部来源"));
                }, 4);
                Require(Named(ActiveTaskSourcePopup(), "AVM 片匣") == null,
                    "Task source picker must omit AVM 片匣 when AvmEnabled is false and no AVM tasks exist");
                home.ClosePopup(); yield return null;
                // Scenario B1: stay on Tasks -> re-enable AVM in Settings -> return to Tasks rebuilds source picker.
                vm.SwitchToSettingsView();
                yield return Until("ToggleAvmLibrary ready for P1 on from tasks", () =>
                    Ready(SettingsBtn("ToggleAvmLibrary")) &&
                    (!settingsCanvasGroup || settingsCanvasGroup.alpha >= 0.99f), 5);
                Click(SettingsBtn("ToggleAvmLibrary"));
                Require(repo.Capabilities.AvmEnabled, "P1 failed to re-enable AvmEnabled in Settings");
                vm.NavigateBack();
                yield return Until("tasks rebuilt on return from settings", () => home.InTasks && Ready(Named(home.ToolbarRoot, "来源筛选")), 6);
                Click(Named(home.ToolbarRoot, "来源筛选"));
                yield return Until("task source picker restored AVM after settings return", () =>
                {
                    var p = ActiveTaskSourcePopup();
                    return p != null && Ready(Named(p, "AVM 片匣"));
                }, 4);
                home.ClosePopup(); yield return null;
                // Scenario B2: stay visible on Tasks -> toggle AvmEnabled in-place (pairing / live change).
                net.SetAvmEnabled(false);
                yield return Until("tasks topbar ready after in-place disable", () => home.InTasks && Ready(Named(home.ToolbarRoot, "来源筛选")), 4);
                Click(Named(home.ToolbarRoot, "来源筛选"));
                yield return Until("task source picker hid AVM after in-place disable", () =>
                {
                    var p = ActiveTaskSourcePopup();
                    return p != null && Ready(Named(p, "全部来源"));
                }, 4);
                Require(Named(ActiveTaskSourcePopup(), "AVM 片匣") == null,
                    "In-place AvmEnabled=false on Tasks left stale AVM option in source picker");
                home.ClosePopup(); yield return null;
                net.SetAvmEnabled(true);
                yield return Until("tasks topbar ready after in-place enable", () => home.InTasks && Ready(Named(home.ToolbarRoot, "来源筛选")), 4);
                Click(Named(home.ToolbarRoot, "来源筛选"));
                yield return Until("task source picker restored AVM after in-place enable", () =>
                {
                    var p = ActiveTaskSourcePopup();
                    return p != null && Ready(Named(p, "AVM 片匣"));
                }, 4);
                home.ClosePopup(); yield return null;
                // Round 3 regressions:
                // 1) Desktop-submitted local video (Source="local", MovieId=0) must classify on PC side, never as AVM,
                //    must show badge "电脑本地", hide task/toolbar favorite, block ToggleFavorite, and never pollute PcFolderRecentHistory.
                // 2) Adjacent switching from realtime 3D to another realtime-ready task preserves realtime 3D;
                //    switching after manual return to 2D or from explicit "先看 2D" does not auto-pull realtime 3D.
                {
                    yield return Fixture("publish-round3");
                    net.StartCoroutine(repo.Refresh());
                    yield return Until("round3 desktop-local and realtime jobs loaded", () =>
                        repo.FindJob("desktop-local") != null && repo.FindJob("rt-a") != null && repo.FindJob("rt-b") != null, 8);
                    var desktopJob = repo.FindJob("desktop-local");
                    Require(desktopJob?.Media != null && desktopJob.Media.Source == "local" && desktopJob.Media.MovieId == 0 &&
                        !desktopJob.Media.IsPcFile && desktopJob.Media.IsDesktopLocalFile && desktopJob.Media.IsPcLocalSource,
                        "desktop-local job media classification mismatch");

                    net.SetAvmEnabled(false);
                    yield return Until("tasks topbar ready with AvmEnabled=false and desktop-local present", () =>
                        home.InTasks && Ready(Named(home.ToolbarRoot, "来源筛选")), 6);
                    Click(Named(home.ToolbarRoot, "来源筛选"));
                    yield return Until("source picker opened with desktop-local present", () =>
                    {
                        var p = ActiveTaskSourcePopup();
                        return p != null && Ready(Named(p, "PC 文件夹"));
                    }, 4);
                    Require(Named(ActiveTaskSourcePopup(), "AVM 片匣") == null,
                        "Desktop-submitted local video must not trigger AVM 片匣 source filter when AvmEnabled is false");
                    Click(Named(ActiveTaskSourcePopup(), "PC 文件夹"));
                    Transform FindTaskRow(string jobId)
                    {
                        var list = home.MainRoot.Find("Main panel/Task list");
                        if (!list) return null;
                        var sc = list.GetComponentInChildren<OptimizedLoopVerticalScrollRect>(true);
                        if (!sc || !sc.content) return null;
                        for (int i = 0; i < sc.content.childCount; i++)
                        {
                            var row = sc.content.GetChild(i);
                            if (row.name == "Task " + jobId && row.gameObject.activeInHierarchy) return row;
                        }
                        return null;
                    }
                    yield return Until("pc_folder filter shows desktop-local and realtime rows", () =>
                    {
                        var pl = home.VisiblePlayableTaskPlaylist();
                        return pl.Count == 3 &&
                            pl[0].Title == "Realtime A" && pl[1].Title == "Realtime B" && pl[2].Title == "Desktop Local Clip" &&
                            FindTaskRow("desktop-local") != null && FindTaskRow("rt-a") != null;
                    }, 6);
                    var desktopRow = FindTaskRow("desktop-local");
                    string badgeText = desktopRow.Find("Cover host/Source badge/Text")?.GetComponent<TMP_Text>()?.text;
                    Require(badgeText == "电脑本地", $"desktop-local source badge expected 电脑本地, got '{badgeText}'");
                    Require(Named(desktopRow, "收藏") == null && Named(desktopRow, "本地收藏") == null &&
                        Named(desktopRow, "已收藏") == null && Named(desktopRow, "已本地收藏") == null,
                        "desktop-local task row must not show any favorite button");
                    string desktopFavMsg = null;
                    repo.ToggleFavorite(desktopJob.Media, m => desktopFavMsg = m);
                    Require(desktopFavMsg == "电脑本地视频不支持收藏" && !repo.IsFavorite(desktopJob.Media) &&
                        !repo.Favorites.Any(m => m.CanonicalKey == desktopJob.Media.CanonicalKey),
                        $"ToggleFavorite on desktop-local leaked into favorites (msg='{desktopFavMsg}')");

                    IEnumerator TasksClosed()
                    {
                        yield return Until("task playback session destroyed", () => home.InTasks && vm.CurrentView.Value.IsPanelView &&
                            manager.CurrentPlayingFeed == null && !player.HasFrame && !player.IsPlaying.Value &&
                            string.IsNullOrEmpty(player.currentTrackedPlaySessionId) && string.IsNullOrEmpty(player.SecondaryTrackId));
                        yield return Until("tasks accepts input", () => home.Presentation.State == CatalogPlaybackTransition.Phase.Library);
                    }
                    int recentBefore = repo.PcFolderRecentItems.Count;
                    Click(Named(desktopRow, "播放 3D"));
                    yield return Until("desktop-local playback started", () =>
                        player.HasFrame && manager.CurrentPlayingFeed?.catalogMedia?.IsDesktopLocalFile == true &&
                        home.Presentation.State == CatalogPlaybackTransition.Phase.Playing, 24);
                    var playFavBtn = Named(playBar, "收藏");
                    Require(playFavBtn != null && !playFavBtn.IsInteractable(),
                        "Playback toolbar favorite button must be non-interactable for desktop-local video");
                    Require(repo.PcFolderRecentItems.Count == recentBefore &&
                        !repo.PcFolderRecentItems.Any(m => m.Title == "Desktop Local Clip"),
                        "Desktop-local playback must not pollute PcFolderRecentHistory");
                    Back(); yield return TasksClosed();

                    int savedFlatPref = PlayerPrefs.GetInt(FlatPref, 0);
                    PlayerPrefs.SetInt(FlatPref, 0);
                    yield return Until("tasks returned with rt-a realtime button ready", () =>
                        home.InTasks && FindTaskRow("rt-a") != null && Ready(Named(FindTaskRow("rt-a"), "边转边看 3D")), 6);
                    Click(Named(FindTaskRow("rt-a"), "边转边看 3D"));
                    yield return Until("rt-a started in realtime 3D", () =>
                        player.HasFrame && manager.CurrentPlayingFeed?.spatialCache?.Id == "rt-a" &&
                        manager.DisplaysStereo && manager.IsPcRealtimePlayback &&
                        home.Presentation.State == CatalogPlaybackTransition.Phase.Playing, 24);
                    int genBefore = manager.DecoderGeneration;
                    Require(manager.SwitchAdjacentMedia(1), "Failed to switch next from rt-a (realtime 3D) to rt-b");
                    yield return Until("rt-b inherited realtime 3D on adjacent switch", () =>
                        manager.DecoderGeneration > genBefore && player.HasFrame &&
                        manager.CurrentPlayingFeed?.spatialCache?.Id == "rt-b" &&
                        home.Presentation.State == CatalogPlaybackTransition.Phase.Playing, 24);
                    Require(manager.DisplaysStereo && manager.IsPcRealtimePlayback && player.StereoLayout == 1,
                        $"Adjacent switch from realtime 3D to realtime-ready rt-b lost realtime 3D (stereo={manager.DisplaysStereo}, rt={manager.IsPcRealtimePlayback}, layout={player.StereoLayout})");

                    // Manual switch back to 2D: switching immediately during async 2D prep (IsSwitching == true)
                    // must NOT inherit realtime 3D and must NOT flip Flat3DEnabled back to true.
                    genBefore = manager.DecoderGeneration;
                    manager.ConversionClick();
                    Require(!VideoPlayerManager.Flat3DEnabled, "ConversionClick from realtime 3D must clear Flat3DEnabled immediately");
                    Require(manager.SwitchAdjacentMedia(-1), "Failed to switch prev during manual 2D return from rt-b to rt-a");
                    yield return Until("rt-a stayed 2D after manual 2D return", () =>
                        manager.DecoderGeneration > genBefore && player.HasFrame &&
                        manager.CurrentPlayingFeed?.catalogMedia?.Title == "Realtime A" &&
                        home.Presentation.State == CatalogPlaybackTransition.Phase.Playing, 24);
                    Require(!manager.DisplaysStereo && !manager.IsPcRealtimePlayback && player.StereoLayout == 0 && !VideoPlayerManager.Flat3DEnabled,
                        "Switching to realtime-ready task during/after manual 2D return must not auto-pull realtime 3D or restore Flat3DEnabled");
                    Back(); yield return TasksClosed();

                    // Explicit "先看 2D" on rt-a -> switch next to rt-b must stay 2D (no auto-pull realtime 3D).
                    PlayerPrefs.SetInt(FlatPref, 0);
                    yield return Until("tasks returned with rt-a watch-2d button ready", () =>
                        home.InTasks && FindTaskRow("rt-a") != null && Ready(Named(FindTaskRow("rt-a"), "先看 2D")), 6);
                    Click(Named(FindTaskRow("rt-a"), "先看 2D"));
                    yield return Until("rt-a started in explicit 2D", () =>
                        player.HasFrame && manager.CurrentPlayingFeed?.catalogMedia?.Title == "Realtime A" &&
                        !manager.DisplaysStereo && !manager.IsPcRealtimePlayback &&
                        home.Presentation.State == CatalogPlaybackTransition.Phase.Playing, 24);
                    genBefore = manager.DecoderGeneration;
                    Require(manager.SwitchAdjacentMedia(1), "Failed to switch next from explicit 2D rt-a to rt-b");
                    yield return Until("rt-b stayed 2D after explicit watch-2d switch", () =>
                        manager.DecoderGeneration > genBefore && player.HasFrame &&
                        manager.CurrentPlayingFeed?.catalogMedia?.Title == "Realtime B" &&
                        home.Presentation.State == CatalogPlaybackTransition.Phase.Playing, 24);
                    Require(!manager.DisplaysStereo && !manager.IsPcRealtimePlayback && player.StereoLayout == 0,
                        "Adjacent switch from explicit 先看 2D to realtime-ready rt-b must not auto-pull realtime 3D");
                    Back(); yield return TasksClosed();

                    PlayerPrefs.SetInt(FlatPref, savedFlatPref);
                    net.SetAvmEnabled(true);
                    yield return Until("tasks topbar ready to restore all filter", () =>
                        home.InTasks && Ready(Named(home.ToolbarRoot, "来源筛选")), 6);
                    Click(Named(home.ToolbarRoot, "来源筛选"));
                    yield return Until("source picker ready to reset to all", () =>
                    {
                        var p = ActiveTaskSourcePopup();
                        return p != null && Ready(Named(p, "全部来源"));
                    }, 4);
                    Click(Named(ActiveTaskSourcePopup(), "全部来源"));
                    yield return Fixture("clear-round3");
                    net.StartCoroutine(repo.Refresh());
                    yield return Until("round3 jobs cleared", () =>
                        repo.FindJob("desktop-local") == null && repo.FindJob("rt-a") == null && repo.FindJob("rt-b") == null, 8);
                    checks["round3DesktopLocalAndAdjacentRealtime3D"] = new { desktopLocalPcSide = true, adjacentRealtime3DInherited = true, adjacentFrom2DStayed2D = true };
                }
                // Verify Settings capability folding while Catalog is hidden (!visible) cleanly rebuilds Catalog on return
                home.Navigate("tasks");
                yield return Until("tasks view opened before settings fold check", () =>
                    home.InTasks && home.MainRoot.Find("Main panel/Task list") != null && !home.Grid.gameObject.activeSelf, 6);
                string savedAvmOrigin = net.avmOrigin;
                string savedSpatialOrigin = net.spatialOrigin;
                vm.SwitchToSettingsView();
                Require(net.TryUpdateConnectionSettings("", "", "", out _), "failed to temporarily clear services");
                vm.NavigateBack();
                yield return Until("catalog rebuilt cleanly after folding tasks and local in settings", () =>
                    !home.InTasks && home.Source == "bilibili" && home.Grid != null &&
                    home.Grid.gameObject.activeInHierarchy &&
                    (home.MainRoot.Find("Main panel/Task list") == null || !home.MainRoot.Find("Main panel/Task list").gameObject.activeSelf), 8);
                Require(net.TryUpdateConnectionSettings(savedAvmOrigin, savedSpatialOrigin, "abplayer-loopback-fixture", out _), "failed to restore services");
                yield return Until("spatial and AVM service capabilities restored", () => repo.Capabilities.CanShowTasks && repo.Capabilities.CanBrowseAvm, 12);
                checks["spatialAudioSettings"] = new { modeRoundTrip = true, presetRoundTrip = true, sceneReverbHook = true, settingsFoldRebuild = true };
            }
            // Wave 2A: External launch hot delivery, deliveryId dedupe, cross-origin credential stripping & subtitle session reset.
            {
                ExternalPlaybackBridge.ResetTestState();
                Require(NetworkManager.VerifySpatialHeaders(), "Spatial HLS segments must receive only same-origin X-Access-Token");
                var crossOriginCheck = new ExternalLaunchRequest
                {
                    DeliveryId = 500,
                    StartPositionMs = 4500,
                    HasExplicitAudioHeaders = false,
                    VideoUrl = "https://origin-a.example/v.mp4",
                    AudioUrl = "https://origin-b.example/a.m4a",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-Access-Token"] = "secret-a",
                        ["X-Api-Key"] = "custom-video-key",
                        ["Referer"] = "https://origin-a.example/"
                    }
                }.ToDescriptor();
                Require(!crossOriginCheck.AllowPcRtx3D && crossOriginCheck.VideoTrack.StrictOriginHeaders &&
                    crossOriginCheck.StartPositionMs == 4500 &&
                    !crossOriginCheck.AudioTrack.Headers.ContainsKey("X-Access-Token") &&
                    !crossOriginCheck.AudioTrack.Headers.ContainsKey("X-Api-Key") &&
                    crossOriginCheck.AudioTrack.Headers.ContainsKey("Referer"),
                    "ExternalLaunchRequest M6/M7 cross-origin header stripping or StartPositionMs failed");

                // Wave 2.1/2.2: Verify WBI %20 encoding, baked Static DanmakuFont, Protobuf bounds safety, and Bangumi PGC resolution
                Require(BilibiliWbiSigner.FormUrlEncode("VR 180 测试").Contains("%20") &&
                    !BilibiliWbiSigner.FormUrlEncode("VR 180 测试").Contains("+"),
                    "WBI FormUrlEncode must encode spaces as %20");
                var dmFont = Resources.Load<TMPro.TMP_FontAsset>("DanmakuFont");
                Require(dmFont != null && dmFont.atlasPopulationMode == TMPro.AtlasPopulationMode.Static &&
                    dmFont.atlasWidth == 2048 && dmFont.atlasHeight == 2048 && dmFont.characterTable.Count >= 3000 &&
                    dmFont.material != null && dmFont.material.IsKeywordEnabled("OUTLINE_ON"),
                    $"Baked DanmakuFont.asset invalid or missing OUTLINE_ON: glyphs={dmFont?.characterTable?.Count ?? 0}");
                var truncated = BilibiliDanmakuProtobuf.DecodeSegReply(new byte[] { 0x0A, 0x7F, 0x08, 0x01 });
                Require(truncated != null, "Protobuf decoder threw or returned null on truncated input");
                // Verify PGC episode-2 selection with partPage=0 (never forced back to episode 1!)
                PlaybackSourceDescriptor pgcDesc = null;
                net.StartCoroutine(repo.Bilibili.ResolveOnlineSource(
                    new CatalogMedia { Source = "bilibili", Uri = "https://www.bilibili.com/bangumi/play/ep78002", Title = "测试番剧" },
                    0, "auto", d => pgcDesc = d, forceRefresh: true));
                yield return Until("Bangumi PGC ep2 resolve", () => pgcDesc != null, 12);
                Require(pgcDesc != null && string.IsNullOrEmpty(pgcDesc.Error) && pgcDesc.IsPgc &&
                    pgcDesc.BilibiliEpisodeId == 78002 && pgcDesc.PartPage == 2 && pgcDesc.Parts.Count >= 3 && pgcDesc.HasVideo,
                    $"Bangumi PGC ep2 resolution failed: err={pgcDesc?.Error}, ep={pgcDesc?.BilibiliEpisodeId}, page={pgcDesc?.PartPage}");
                // Verify PGC section OVA episode (ep78099) resolves and missing ep99999 fails explicitly instead of falling back to ep1
                PlaybackSourceDescriptor ovaDesc = null;
                net.StartCoroutine(repo.Bilibili.ResolveOnlineSource(
                    new CatalogMedia { Source = "bilibili", Uri = "https://www.bilibili.com/bangumi/play/ep78099", Title = "测试番剧OVA", ResumeSeconds = 9.0 },
                    0, "auto", d => ovaDesc = d, forceRefresh: true));
                yield return Until("Bangumi PGC OVA ep78099 resolve", () => ovaDesc != null, 12);
                Require(ovaDesc != null && string.IsNullOrEmpty(ovaDesc.Error) && ovaDesc.IsPgc &&
                    ovaDesc.BilibiliEpisodeId == 78099 && ovaDesc.Cid == 6000099 && ovaDesc.PartPage == 3 && ovaDesc.StartPositionMs == 9000,
                    $"Bangumi PGC OVA resolution failed: err={ovaDesc?.Error}, ep={ovaDesc?.BilibiliEpisodeId}, startMs={ovaDesc?.StartPositionMs}");
                PlaybackSourceDescriptor missingPgc = null;
                net.StartCoroutine(repo.Bilibili.ResolveOnlineSource(
                    new CatalogMedia { Source = "bilibili", Uri = "https://www.bilibili.com/bangumi/play/ep99999", Title = "缺失番剧集" },
                    0, "auto", d => missingPgc = d, forceRefresh: true));
                yield return Until("Bangumi PGC missing ep99999 error", () => missingPgc != null, 12);
                Require(missingPgc != null && !string.IsNullOrEmpty(missingPgc.Error) && !missingPgc.HasVideo,
                    $"Missing Bangumi ep99999 should return explicit error instead of episode 1: err={missingPgc?.Error}, ep={missingPgc?.BilibiliEpisodeId}");
                // Verify Bilibili ?p=2 & CID cloud resume resolution
                PlaybackSourceDescriptor p2Desc = null;
                net.StartCoroutine(repo.Bilibili.ResolveOnlineSource(
                    new CatalogMedia { Source = "bilibili", Uri = "https://www.bilibili.com/video/BV1p1a1n0001", Title = "多P云端续播", BilibiliCid = 3000000, ResumeSeconds = 4.5 },
                    0, "auto", d => p2Desc = d, forceRefresh: true));
                yield return Until("Bilibili CID+cloud resume resolve", () => p2Desc != null, 12);
                Require(p2Desc != null && string.IsNullOrEmpty(p2Desc.Error) && p2Desc.PartPage == 2 && p2Desc.Cid == 3000000 && p2Desc.StartPositionMs == 4500,
                    $"Bilibili CID+cloud resume resolution failed: err={p2Desc?.Error}, page={p2Desc?.PartPage}, cid={p2Desc?.Cid}, startMs={p2Desc?.StartPositionMs}");

                string ext1 = "{\"deliveryId\":501,\"action\":\"DEEP_LINK\",\"videoUrl\":\"" + net.spatialOrigin + "/media/a.mp4\",\"title\":\"外部双轨测试1\",\"headers\":{\"Authorization\":\"Bearer demo\"}}";
                Require(ExternalPlaybackBridge.InjectTestLaunchJson(ext1), "External launch 501 rejected");
                yield return Until("external launch 501 frame", () =>
                    manager.CurrentPlayingFeed != null && manager.CurrentPlayingFeed.isExternalLaunch &&
                    manager.CurrentPlayingFeed.externalDeliveryId == 501 && player.HasFrame, 24);
                Require(manager.CurrentPlayingFeed.sourceDescriptor != null && !manager.CurrentPlayingFeed.sourceDescriptor.AllowPcRtx3D,
                    "External authenticated launch must disable PC RTX 3D");
                int genAfter501 = manager.PlaybackSessionGeneration;
                Require(!ExternalPlaybackBridge.InjectTestLaunchJson(ext1), "Duplicate external deliveryId 501 was not deduped");
                string ext2 = "{\"deliveryId\":502,\"action\":\"ACTION_VIEW\",\"videoUrl\":\"" + net.spatialOrigin + "/media/b.mp4\",\"title\":\"外部热切测试2\"}";
                Require(ExternalPlaybackBridge.InjectTestLaunchJson(ext2), "External hot switch 502 rejected");
                yield return Until("external hot switch 502 frame", () =>
                    manager.CurrentPlayingFeed != null && manager.CurrentPlayingFeed.externalDeliveryId == 502 &&
                    manager.PlaybackSessionGeneration > genAfter501 && player.HasFrame, 24);
                Back(); yield return Closed();
                ExternalPlaybackBridge.ResetTestState();
                checks["wave2ExternalLaunch"] = new { crossOriginCredStripped = true, deliveryDedupe = true, hotSwitch = true, bilibiliMultiP = true };

                // Post-Wave2 edge regressions: offline unfavorite sync (#6), >4-page sparse filter (#5), mid-prep spare seek (#2), async quality vs 3D & live seek (#1/#3)
                home.Navigate("bilibili");
                home.SelectTab("recommend");
                yield return Until("recommend loaded for edge regression checks", () =>
                    home.State.Loaded && home.State.Items.Any(m => m.Title.StartsWith("Ready ", StringComparison.Ordinal)), 12);
                var readyMedia = home.State.Items.First(m => m.Title.StartsWith("Ready ", StringComparison.Ordinal));
                string favReceipt = null;
                yield return Fixture("desktop-pin");
                net.StartCoroutine(repo.Refresh());
                yield return Until("pinned title loaded",()=>repo.Find(readyMedia)?.Retained == true);
                Require(!repo.IsFavorite(readyMedia), "desktop pin became a favorite");
                repo.Favorite(readyMedia, true, m => favReceipt = m);
                yield return Until("favorite coexists with desktop pin", () =>
                    favReceipt != null && repo.Find(readyMedia)?.Retained == true && repo.IsFavorite(readyMedia), 10);
                yield return Fixture("spatial-offline");
                net.StartCoroutine(repo.Refresh());
                yield return Until("spatial marked offline while retaining stale jobs snapshot", () =>
                    !repo.Capabilities.CanUseRtx3D && repo.Find(readyMedia)?.Retained == true, 10);
                favReceipt = null;
                repo.Favorite(readyMedia, false, m => favReceipt = m);
                Require(!repo.IsFavorite(readyMedia) && !repo.Favorites.Any(m => m.CanonicalKey == readyMedia.CanonicalKey) &&
                    favReceipt != null && favReceipt.Contains("已从头显本地收藏移除"),
                    $"offline unfavorite failed to hide stale Retained snapshot: isFav={repo.IsFavorite(readyMedia)}, msg={favReceipt}");
                yield return Fixture("spatial-online");
                net.StartCoroutine(repo.Refresh());
                yield return Until("reconnect preserves desktop pin", () =>
                    repo.Capabilities.CanUseRtx3D && repo.Find(readyMedia)?.Retained == true && !repo.IsFavorite(readyMedia), 12);
                yield return Fixture("desktop-unpin");
                net.StartCoroutine(repo.Refresh());
                yield return Until("desktop released title",()=>repo.Find(readyMedia)?.Retained == false);

                home.Navigate("local");
                yield return Until("local catalog ready for sparse filter check", () => home.Source == "local" && !home.State.Loading, 10);
                home.State.Search = "sparse filter";
                home.State.Filters["studio"] = new HashSet<string> { "Studio MatchA", "Studio MatchB" };
                home.Reload();
                yield return Until("sparse filter stopped after 4 empty pages with Next=5", () =>
                    !home.State.Loading && home.State.Items.Count == 0 && home.State.Next == "5", 12);
                var emptyActionBtn = home.MainRoot.Find("Main panel/List retry")?.GetComponent<Button>();
                Require(emptyActionBtn != null && emptyActionBtn.gameObject.activeInHierarchy &&
                    emptyActionBtn.GetComponentInChildren<TMP_Text>(true)?.text == "继续查找",
                    "empty 4-page sparse filter must expose 继续查找 button");
                Click(emptyActionBtn);
                yield return Until("sparse filter loaded page 5 match and stopped at Next=9", () =>
                    !home.State.Loading && home.State.Items.Count == 1 && home.State.Items[0].MovieId == 3505 && home.State.Next == "9", 12);
                home.Grid.ScrollByDelta(new Vector2(0f, 48f));
                yield return Until("underfilled 1-item grid overscroll loaded page 9 match", () =>
                    !home.State.Loading && home.State.Items.Count == 2 && home.State.Items[1].MovieId == 3509, 12);
                home.State.Search = "";
                home.State.Filters.Clear();
                home.Navigate("bilibili");
                yield return Until("returned to bilibili catalog after sparse filter check", () => home.Source == "bilibili" && home.State.Loaded, 10);

                var plainMedia = home.State.Items.First(m => m.Title.StartsWith("Plain ", StringComparison.Ordinal));
                home.Play(plainMedia, force2D: true);
                yield return Until("plain 2D opened for async race & spare seek checks", () => player.HasFrame && !player.resumeTransitionActive, 24);
                Require(player.PrepareSecondaryTrack(net.spatialOrigin + "/media/a.m3u8", player.currentTrackedContentId, player.currentTrackedPlaySessionId, 1000, 1),
                    "prepare secondary track for mid-prep seek check");
                player.SeekToPosition(0.16f);
                yield return Until("secondary track retargeted and became ready after mid-prep seek", () =>
                    player.SecondaryReady && player.PositionMs >= 3800, 24);
                player.CancelSecondaryTrack();

                repo.Bilibili.InvalidateDashCache("BV1p1a1n0001", 2000000);
                player.SetPreferredQualityKey("720p", persist: false);
                string trackBeforeQuality = player.CurrentTrackId;
                Require(manager.ReloadWithPreferredQuality("1080p"), "async quality reload rejected");
                Require(!manager.CanChangeDepth, "CanChangeDepth must be false while quality reload is resolving");
                player.SeekToPosition(0.36f);
                yield return Until("async quality reload opened new decoder at live mid-resolve seek position", () =>
                    player.HasFrame && player.CurrentTrackId != trackBeforeQuality && !player.resumeTransitionActive && player.PositionMs >= 9000, 24);

                repo.Bilibili.InvalidateDashCache("BV1p1a1n0001", 2000000);
                player.SetPreferredQualityKey("1080p", persist: false);
                Require(manager.ReloadWithPreferredQuality("720p"), "second async quality reload rejected");
                player.SetStereoLayout(1);
                player.PlaySingleItem(net.spatialOrigin + "/media/a.m3u8", player.currentTrackedContentId, Guid.NewGuid().ToString("N"));
                string switched3DTrack = player.CurrentTrackId;
                yield return Until("switched 3D HLS track rendered frame", () => player.HasFrame && player.StereoLayout == 1, 24);
                yield return new WaitForSecondsRealtime(0.4f);
                Require(player.CurrentTrackId == switched3DTrack && player.StereoLayout == 1 &&
                    string.Equals(player.CurrentQualityKey, "720p", StringComparison.OrdinalIgnoreCase),
                    $"stale async quality response overwrote switched 3D track (track={player.CurrentTrackId}, layout={player.StereoLayout}, q={player.CurrentQualityKey})");
                player.SetPreferredQualityKey("auto", persist: true);
                Back(); yield return Closed();

                // Short-video multi-tag random stream + adjacent preload + watch-history stack rollback
                home.SelectTab("short");
                yield return Until("short tab loaded with multi-tag pills and random button", () =>
                    home.State.Loaded && home.State.Items.Count >= 3 &&
                    Named(home.ToolbarRoot, "开始随机刷") != null &&
                    Named(home.ToolbarRoot, "标签_舞蹈") != null &&
                    Named(home.ToolbarRoot, "标签_搞笑鬼畜") != null, 12);
                Click(Named(home.ToolbarRoot, "标签_舞蹈"));
                yield return Until("short tag 舞蹈 selected and reloaded", () =>
                    !home.State.Loading && home.State.Loaded && home.State.Selected("short_tag", "129") && home.State.Items.Count >= 3, 12);
                Require(home.State.Items.Take(18).All(m => m.Uri.Contains("BV1s1004")), "dance must use the current ranking channel");
                Click(Named(home.ToolbarRoot, "标签_搞笑鬼畜"));
                yield return Until("short tag 搞笑鬼畜 multi-selected and reloaded", () =>
                    !home.State.Loading && home.State.Loaded &&
                    home.State.Selected("short_tag", "129") && home.State.Selected("short_tag", "119") &&
                    home.State.Items.Count >= 3, 12);
                var mixed = home.State.Items.Take(18).ToArray();
                Require(mixed.Count(m => m.Uri.Contains("BV1s1004")) == 9 &&
                    mixed.Count(m => m.Uri.Contains("BV1s1007")) == 9,
                    "two full short-video tags must each supply half of page one");
                Click(Named(home.ToolbarRoot, "开始随机刷"));
                yield return Until("started short random stream playback", () =>
                    manager.IsRandomStreamMode && player.HasFrame && !player.resumeTransitionActive &&
                    home.Presentation.State == CatalogPlaybackTransition.Phase.Playing, 24);
                string firstRandomKey = manager.CurrentPlayingFeed.catalogMedia.CanonicalKey;
                yield return Until("background page merged into the current stream", () => manager.ActivePlaylist.Count >= 36, 12);
                Require(manager.ActivePlaylist.Select(m => m.CanonicalKey).Distinct().Count() == manager.ActivePlaylist.Count,
                    "repeated short-video IDs across pages");
                yield return Until("next random video preloaded after the first frame", () =>
                    manager.HasPreloadedAdjacentDescriptor && !string.IsNullOrEmpty(manager.PreloadedAdjacentMediaKey) &&
                    manager.PreloadedAdjacentMediaKey != firstRandomKey, 12);
                string preloadedNextKey = manager.PreloadedAdjacentMediaKey;
                manager.PreloadAdjacentMedia(1);
                Require(manager.PreloadedAdjacentMediaKey == preloadedNextKey, "swipe preview rerolled preloaded short");
                Require(manager.SwitchAdjacentMedia(1), "short random next switch failed");
                yield return Until("short random next consumed preloaded descriptor", () =>
                    manager.CurrentPlayingFeed?.catalogMedia?.CanonicalKey == preloadedNextKey &&
                    !manager.HasPreloadedAdjacentDescriptor && player.HasFrame && !player.resumeTransitionActive, 24);
                Require(manager.SwitchAdjacentMedia(-1), "short random history step-back failed");
                yield return Until("short random prev stepped back to exact history item", () =>
                    manager.CurrentPlayingFeed?.catalogMedia?.CanonicalKey == firstRandomKey &&
                    manager.RandomHistoryCursor == 0 && player.HasFrame && !player.resumeTransitionActive, 24);
                Require(manager.SwitchAdjacentMedia(-1), "short random prev at history top failed");
                yield return Until("short random prev at history top drew fresh unseen item", () =>
                    manager.CurrentPlayingFeed?.catalogMedia?.CanonicalKey != firstRandomKey &&
                    manager.CurrentPlayingFeed?.catalogMedia?.CanonicalKey != preloadedNextKey &&
                    manager.RandomHistoryCursor == 0 && manager.RandomHistoryCount == 3 &&
                    player.HasFrame && !player.resumeTransitionActive, 24);
                string thirdRandomKey = manager.CurrentPlayingFeed.catalogMedia.CanonicalKey;
                yield return null;
                Back(); yield return Closed();
                home.Reload();
                yield return Until("short feed rebuilt with the selected tags", () => home.State.Loaded && !home.State.Loading, 12);
                Require(home.State.Items.Count >= 18 && !home.State.Items.Any(m =>
                    m.CanonicalKey == firstRandomKey || m.CanonicalKey == preloadedNextKey || m.CanonicalKey == thirdRandomKey),
                    "recently played shorts returned after reloading");
                Click(Named(home.ToolbarRoot, "标签_搞笑鬼畜"));
                Click(Named(home.ToolbarRoot, "标签_音乐"));
                yield return Until("short music fallback after rapid filter changes", () =>
                    !home.State.Loading && home.State.Loaded && home.State.Selected("short_tag", "3"), 12);
                var fallback = home.State.Items.Take(18).ToArray();
                Require(fallback.Count(m => m.Uri.Contains("BV1s1004")) == 9 &&
                    fallback.Count(m => m.Uri.Contains("BV1s0003")) == 9,
                    "an empty ranking must not lose a selected tag or resurrect the previous filter");
                home.SelectTab("recommend");
                yield return Until("restored recommend tab after short random check", () => home.State.Loaded, 12);

                // Verify Settings in-headset Bilibili WebView/SMS login tabs + CompleteCookieHeaderLogin round-trip
                home.Navigate("settings");
                yield return Until("opened settings for Bilibili web login check", () =>
                    SettingsPanelView.Instance?.versionCode != null &&
                    Named(SettingsPanelView.Instance.versionCode.transform.parent.parent, "LoginBilibili")?.IsInteractable() == true, 8);
                var settingsRoot = SettingsPanelView.Instance.versionCode.transform.parent.parent;
                Click(Named(settingsRoot, "LoginBilibili"));
                yield return null;
                var webTab = Named(settingsRoot, "WebLoginTab");
                var qrTab = Named(settingsRoot, "QrLoginTab");
                Require(webTab != null && qrTab != null, "Settings login modal missing WebLoginTab or QrLoginTab");
                Click(webTab);
                yield return null;
                var webKbInput = settingsRoot.GetComponentsInChildren<TMP_InputField>(false).FirstOrDefault(f => f.name == "WebLoginKeyboardInput");
                Require(webKbInput != null,
                    "WebLoginTab must expose WebLoginKeyboardInput for Quest overlay keyboard");
                Require(!webKbInput.restoreOriginalTextOnEscape,
                    "WebLoginKeyboardInput must set restoreOriginalTextOnEscape=false so Horizon OS keyboard cancel never wipes typed login fields");
                Require(SettingsPanelView.Instance.DismissModal(), "Settings login modal dismiss failed");
                home.Navigate("bilibili");
                yield return Until("returned to bilibili home after settings login UI check", () => home.Source == "bilibili", 8);

                yield return repo.Bilibili.EnsureVisitorCookies();
                Require(repo.Bilibili.GetVisitorCookieSeedHeader().Contains("buvid3="),
                    "GetVisitorCookieSeedHeader must include buvid3 for offscreen WebView risk-control seeding");
                BilibiliQrPollResult webAuthRes = null;
                net.StartCoroutine(repo.Bilibili.CompleteCookieHeaderLogin(
                    "SESSDATA=fixture_web_sess,1790000000,abcd*11; bili_jct=fixture_csrf; DedeUserID=111111; DedeUserID__ckMd5=stale", r => webAuthRes = r));
                yield return Until("CompleteCookieHeaderLogin verified via /x/web-interface/nav", () => webAuthRes != null, 10);
                Require(webAuthRes.LoggedIn && repo.Bilibili.LoggedIn && repo.Bilibili.IsVip && repo.Bilibili.Mid == 9527001 &&
                    repo.Bilibili.GetPersistedDedeUserIdForTest() == "9527001" &&
                    repo.Bilibili.UserName == "Quest直登测试员",
                    $"CompleteCookieHeaderLogin failed: status={webAuthRes?.Status}, msg={webAuthRes?.Message}, uid={repo.Bilibili.GetPersistedDedeUserIdForTest()}");
                // Verify VIP 4K supplement fetch (valid 12-char BV, omits try_look when logged in, supplements missing qn=120 SDR 4K -> 120-sup.mp4)
                PlaybackSourceDescriptor vip4kDesc = null;
                net.StartCoroutine(repo.Bilibili.ResolveOnlineSource(
                    new CatalogMedia { Source = "bilibili", Uri = "https://www.bilibili.com/video/BV1v1p4k0001", Title = "VIP 4K 补拉验证" },
                    1, "auto", d => vip4kDesc = d, forceRefresh: true));
                yield return Until("VIP 4K supplement resolve", () => vip4kDesc != null, 12);
                Require(vip4kDesc != null && string.IsNullOrEmpty(vip4kDesc.Error) &&
                    vip4kDesc.ActiveQuality == "4k" &&
                    vip4kDesc.PrimaryVideoUrl?.EndsWith("/120-sup.mp4") == true &&
                    vip4kDesc.Qualities.Any(q => q.Key == "4k" && q.Available && q.Qn == 120),
                    $"VIP 4K supplement failed: err={vip4kDesc?.Error}, active={vip4kDesc?.ActiveQuality}, url={vip4kDesc?.PrimaryVideoUrl}");
                // Verify PiliPlus /x/v3/fav/folder/created/list multi-page pagination + /x/v3/fav/resource/list account favorites
                CatalogPage favPage = null;
                var favState = new CatalogBrowseState { Tab = "favorite" };
                net.StartCoroutine(repo.Bilibili.Browse(favState, "", p => favPage = p));
                yield return Until("Bilibili account favorites browse", () => favPage != null, 12);
                Require(favPage != null && string.IsNullOrEmpty(favPage.Message) &&
                    repo.Bilibili.FavoriteFolders.Count >= 2 && favPage.Items.Count >= 1,
                    $"Bilibili account favorites failed: msg={favPage?.Message}, folders={repo.Bilibili.FavoriteFolders.Count}, items={favPage?.Items.Count}");

                // Verify VerifyPersistedSession never wipes cookies on risk-control (-352/412), captive-portal JSON
                // (missing or non-int code), or a transient -101 that recovers on confirmation (even back-to-back without
                // resetting nav cache), verifies Feed -101 confirmation preserves login when /nav is healthy, and asserts
                // exact /nav request counts (2 calls for transient recovery and 2 calls before clearing on revocation).
                IEnumerator SetModeEndpoint(string endpoint, string mode)
                {
                    using var modeReq = UnityWebRequest.Get(repo.Bilibili.ResolveApiOrigin() + endpoint + "?mode=" + Uri.EscapeDataString(mode));
                    var op = modeReq.SendWebRequest();
                    yield return Until($"set {endpoint}={mode}", () => op.isDone, 8);
                    Require(modeReq.result == UnityWebRequest.Result.Success, $"set {endpoint}={mode} failed: {modeReq.error}");
                }
                IEnumerator ReadBiliCounts(Action<int, int, int> got)
                {
                    using var cntReq = UnityWebRequest.Get(repo.Bilibili.ResolveApiOrigin() + "/__verification/bili_counts");
                    var op = cntReq.SendWebRequest();
                    yield return Until("read bili_counts", () => op.isDone, 8);
                    Require(cntReq.result == UnityWebRequest.Result.Success, $"read bili_counts failed: {cntReq.error}");
                    var obj = Newtonsoft.Json.Linq.JObject.Parse(cntReq.downloadHandler.text);
                    got?.Invoke((int?)obj["bili_nav"] ?? -1, (int?)obj["bili_dup_cookie"] ?? -1, (int?)obj["bili_toview"] ?? -1);
                }
                IEnumerator RunVerifyPersisted(string label)
                {
                    bool verifyDone = false;
                    IEnumerator Inner()
                    {
                        yield return repo.Bilibili.VerifyPersistedSession();
                        verifyDone = true;
                    }
                    net.StartCoroutine(Inner());
                    yield return Until($"VerifyPersistedSession({label})", () => verifyDone, 12);
                }
                bool verificationModesDirty = false;
                try
                {
                    verificationModesDirty = true;
                    foreach (string preserveMode in new[] { "risk_352", "captive_json", "captive_str_code", "http_412" })
                    {
                        yield return SetModeEndpoint("/__verification/bili_nav_mode", preserveMode);
                        int navBefore = 0, dupBefore = 0, navAfter = 0, dupAfter = 0;
                        yield return ReadBiliCounts((n, d, _) => { navBefore = n; dupBefore = d; });
                        yield return RunVerifyPersisted(preserveMode);
                        yield return ReadBiliCounts((n, d, _) => { navAfter = n; dupAfter = d; });
                        Require(navAfter - navBefore == 1 && dupAfter == 0,
                            $"VerifyPersistedSession({preserveMode}) unexpected counts: deltaNav={navAfter - navBefore}, dupCookie={dupAfter}");
                        Require(repo.Bilibili.LoggedIn && repo.Bilibili.IsVip && repo.Bilibili.Mid == 9527001,
                            $"VerifyPersistedSession wiped valid login under mode={preserveMode}");
                    }

                    // Transient -101 followed by healthy confirmation must execute 2 /nav calls and preserve login.
                    // Immediately repeating once_unauth_then_ok WITHOUT ResetNavCacheForTest proves stale -101 is never cached.
                    for (int repeat = 0; repeat < 2; repeat++)
                    {
                        yield return SetModeEndpoint("/__verification/bili_nav_mode", "once_unauth_then_ok");
                        int navBefore = 0, navAfter = 0, dupAfter = 0;
                        yield return ReadBiliCounts((n, _, __) => navBefore = n);
                        yield return RunVerifyPersisted($"once_unauth_then_ok#{repeat + 1}");
                        yield return ReadBiliCounts((n, d, _) => { navAfter = n; dupAfter = d; });
                        Require(navAfter - navBefore == 2 && dupAfter == 0,
                            $"once_unauth_then_ok#{repeat + 1} expected 2 /nav calls (probe+confirm), got {navAfter - navBefore}, dup={dupAfter}");
                        Require(repo.Bilibili.LoggedIn && repo.Bilibili.IsVip && repo.Bilibili.Mid == 9527001,
                            $"VerifyPersistedSession wiped login on transient -101 repeat #{repeat + 1}");
                    }

                    // Feed -101 confirmation: /x/v2/history/toview/web returns -101 once while /nav stays healthy -> must preserve login.
                    yield return SetModeEndpoint("/__verification/bili_nav_mode", "normal");
                    yield return SetModeEndpoint("/__verification/bili_toview_mode", "unauth_once");
                    int feedNavBefore = 0, feedNavAfter = 0, feedDupAfter = 0, tvBefore = 0, tvAfter = 0;
                    yield return ReadBiliCounts((n, _, tv) => { feedNavBefore = n; tvBefore = tv; });
                    CatalogPage watchLaterTransientPage = null;
                    net.StartCoroutine(repo.Bilibili.Browse(new CatalogBrowseState { Tab = "toview" }, "", p => watchLaterTransientPage = p));
                    yield return Until("watch_later transient -101 confirmation", () => watchLaterTransientPage != null, 12);
                    yield return ReadBiliCounts((n, d, tv) => { feedNavAfter = n; feedDupAfter = d; tvAfter = tv; });
                    Require(tvAfter - tvBefore == 1 && feedNavAfter - feedNavBefore == 1 && feedDupAfter == 0,
                        $"Feed -101 confirmation expected 1 toview + 1 /nav confirm call, got tv={tvAfter - tvBefore}, nav={feedNavAfter - feedNavBefore}, dup={feedDupAfter}");
                    Require(repo.Bilibili.LoggedIn && repo.Bilibili.IsVip && repo.Bilibili.Mid == 9527001,
                        $"Feed -101 transient response wiped valid login: msg={watchLaterTransientPage?.Message}");

                    // Feed captive-portal non-int code: /x/v2/history/toview/web returns string code -> must not throw or wipe login.
                    yield return SetModeEndpoint("/__verification/bili_toview_mode", "captive_str_code");
                    int tvPortalBefore = 0, tvPortalAfter = 0;
                    yield return ReadBiliCounts((_, __, tv) => tvPortalBefore = tv);
                    CatalogPage watchLaterPortalPage = null;
                    net.StartCoroutine(repo.Bilibili.Browse(new CatalogBrowseState { Tab = "toview" }, "", p => watchLaterPortalPage = p));
                    yield return Until("toview captive_str_code safety", () => watchLaterPortalPage != null, 12);
                    yield return ReadBiliCounts((_, __, tv) => tvPortalAfter = tv);
                    Require(tvPortalAfter - tvPortalBefore == 1 && repo.Bilibili.LoggedIn && repo.Bilibili.IsVip && repo.Bilibili.Mid == 9527001,
                        $"Feed captive_str_code failed: tvDelta={tvPortalAfter - tvPortalBefore}, logged={repo.Bilibili.LoggedIn}");

                    // Concurrent stale confirm race (P1-A): Verify A receives -101 and starts delayed confirm A2 (-101);
                    // while A2 is in-flight, Verify B receives healthy code=0/isLogin=true for the same Mid.
                    // When stale A2 returns -101, navVerifiedEpoch has advanced and MUST NOT wipe login.
                    yield return SetModeEndpoint("/__verification/bili_nav_mode", "concurrent_stale_confirm");
                    int raceNavBefore = 0, raceNavAfter = 0, raceDupAfter = 0;
                    yield return ReadBiliCounts((n, _, __) => raceNavBefore = n);
                    bool raceADone = false, raceBDone = false;
                    IEnumerator RunRaceA() { yield return repo.Bilibili.VerifyPersistedSession(); raceADone = true; }
                    IEnumerator RunRaceB() { yield return repo.Bilibili.VerifyPersistedSession(); raceBDone = true; }
                    net.StartCoroutine(RunRaceA());
                    double raceStart = Time.realtimeSinceStartupAsDouble;
                    yield return Until("wait for delayed confirm in-flight", () => Time.realtimeSinceStartupAsDouble - raceStart >= 0.12, 5);
                    net.StartCoroutine(RunRaceB());
                    yield return Until("concurrent stale confirm race B", () => raceBDone, 12);
                    yield return Until("concurrent stale confirm race A", () => raceADone, 12);
                    yield return ReadBiliCounts((n, d, _) => { raceNavAfter = n; raceDupAfter = d; });
                    Require(raceNavAfter - raceNavBefore >= 3 && raceDupAfter == 0,
                        $"Concurrent stale confirm race expected >=3 /nav calls, got {raceNavAfter - raceNavBefore}, dup={raceDupAfter}");
                    Require(repo.Bilibili.LoggedIn && repo.Bilibili.IsVip && repo.Bilibili.Mid == 9527001,
                        "Stale concurrent confirmation -101 wiped newer verified login for same Mid");

                    // Confirmed revocation: WITHOUT ResetNavCacheForTest, VerifyPersistedSession must still bypass cached /nav
                    // and execute 2 /nav calls (probe + confirm) before clearing auth state.
                    yield return SetModeEndpoint("/__verification/bili_nav_mode", "unauth");
                    int unauthNavBefore = 0, unauthNavAfter = 0, unauthDupAfter = 0;
                    yield return ReadBiliCounts((n, _, __) => unauthNavBefore = n);
                    yield return RunVerifyPersisted("unauth");
                    yield return ReadBiliCounts((n, d, _) => { unauthNavAfter = n; unauthDupAfter = d; });
                    Require(unauthNavAfter - unauthNavBefore == 2 && unauthDupAfter == 0,
                        $"Confirmed unauth expected 2 /nav calls before clearing, got {unauthNavAfter - unauthNavBefore}, dup={unauthDupAfter}");
                    Require(!repo.Bilibili.LoggedIn && !repo.Bilibili.IsVip && repo.Bilibili.Mid == 0 && repo.Bilibili.LastPersistClearSucceeded,
                        "VerifyPersistedSession did not cleanly clear login/store on confirmed -101 revocation");

                    yield return SetModeEndpoint("/__verification/bili_nav_mode", "normal");
                    yield return SetModeEndpoint("/__verification/bili_toview_mode", "normal");
                    verificationModesDirty = false;
                }
                finally
                {
                    if (verificationModesDirty)
                    {
                        string origin = repo.Bilibili.ResolveApiOrigin();
                        try
                        {
                            using var hc1 = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                            hc1.GetAsync(origin + "/__verification/bili_nav_mode?mode=normal").GetAwaiter().GetResult();
                        }
                        catch { }
                        try
                        {
                            using var hc2 = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                            hc2.GetAsync(origin + "/__verification/bili_toview_mode?mode=normal").GetAwaiter().GetResult();
                        }
                        catch { }
                    }
                }
                BilibiliQrPollResult webReLoginRes = null;
                net.StartCoroutine(repo.Bilibili.CompleteCookieHeaderLogin(
                    "SESSDATA=fixture_web_sess,1790000000,abcd*11; bili_jct=fixture_csrf; DedeUserID=9527001", r => webReLoginRes = r));
                yield return Until("re-login after confirmed revocation check", () => webReLoginRes != null, 10);
                Require(webReLoginRes.LoggedIn && repo.Bilibili.LoggedIn, "re-login after confirmed revocation failed");

                // Verify Bilibili Uploader Space drill-down from BOTH CatalogCard author row and PlaybackToolbar topbar,
                // sort switching (pubdate -> click -> stow), CloseTopOverlay() return, and guest HTTP 412 prompt.
                yield return Until("recommend loaded before uploader drill-down", () =>
                    !home.InTasks && home.Source == "bilibili" && home.State.Tab == "recommend" &&
                    home.State.Loaded && home.VisibleCards.Any(c => c.Media != null && c.Media.AuthorMid == 9000), 12);
                var uploaderEntryCard = home.VisibleCards.First(c => c.Media != null && c.Media.AuthorMid == 9000);
                Require(uploaderEntryCard.AuthorButton != null && uploaderEntryCard.AuthorButton.interactable,
                    "CatalogCard author button must be interactable for Bilibili UGC card");
                Click(uploaderEntryCard.AuthorButton);
                yield return Until("uploader space loaded from card author click", () =>
                    home.InUploaderSpace && home.ActiveUploaderMid == 9000 &&
                    home.State.Loaded && home.State.Items.Count == 3 &&
                    home.State.UploaderArchiveCount == 3, 12);
                Require(home.State.Items[0].Title == "UP最新投稿1",
                    $"Uploader default pubdate sort mismatch: first={home.State.Items[0].Title}");
                var upHeaderLbl = BarLabel(home.ToolbarRoot, "Uploader header");
                Require(upHeaderLbl != null && upHeaderLbl.text.Contains("影像校准组") && upHeaderLbl.text.Contains("共 3 个投稿"),
                    $"Uploader header text unexpected: {upHeaderLbl?.text}");
                var selfCardInSpace = home.VisibleCards.FirstOrDefault(c => c.Media != null && c.Media.AuthorMid == 9000);
                Require(selfCardInSpace != null && selfCardInSpace.AuthorButton != null && !selfCardInSpace.AuthorButton.interactable,
                    "Cards of the same uploader inside their own space should disable redundant author click");

                Click(Named(home.ToolbarRoot, "排序_最多播放"));
                yield return Until("uploader click sort loaded", () =>
                    home.InUploaderSpace && home.State.Loaded && home.State.UploaderOrder == "click" &&
                    home.State.Items.Count == 3 && home.State.Items[0].Title == "UP最多播放第一", 12);

                Click(Named(home.ToolbarRoot, "排序_最多收藏"));
                yield return Until("uploader stow sort loaded", () =>
                    home.InUploaderSpace && home.State.Loaded && home.State.UploaderOrder == "stow" &&
                    home.State.Items.Count == 3 && home.State.Items[0].Title == "UP最多收藏第一", 12);

                Require(home.CloseTopOverlay(), "CloseTopOverlay should exit uploader space");
                yield return Until("returned to recommend tab from uploader space", () =>
                    !home.InUploaderSpace && home.State.Tab == "recommend" && home.State.Loaded, 10);

                // Second entry point: open playback and click PlaybackToolbar creator row ("Author line").
                var playbackCard = home.VisibleCards.First(c => c.Media != null && c.Media.AuthorMid == 9000);
                home.Open(playbackCard.Media);
                yield return Until("playback opened for uploader entry test", () =>
                    home.Presentation.State == CatalogPlaybackTransition.Phase.Playing &&
                    manager.CurrentPlayingFeed?.catalogMedia?.AuthorMid == 9000 &&
                    top.TopBarCreatorAvatar && top.TopBarCreatorAvatar.isActiveAndEnabled, 15);
                var topCreatorBtn = Named(home.Presentation.PlayControls, "Author line");
                Require(topCreatorBtn != null && topCreatorBtn.interactable,
                    "PlaybackToolbar Author line button must be interactable for Bilibili video");
                Click(topCreatorBtn);
                yield return Until("uploader space opened from playback creator click", () =>
                    home.InUploaderSpace && home.ActiveUploaderMid == 9000 && home.State.Loaded &&
                    home.Presentation.State == CatalogPlaybackTransition.Phase.Library, 15);
                Click(Named(home.ToolbarRoot, "返回UP主列表"));
                yield return Until("returned from uploader space via back button", () =>
                    !home.InUploaderSpace && home.State.Tab == "recommend" && home.State.Loaded, 10);
                yield return Closed();

                repo.Bilibili.Logout();
                Require(!repo.Bilibili.LoggedIn && !repo.Bilibili.IsVip && repo.Bilibili.Mid == 0 && repo.Bilibili.LastPersistClearSucceeded && !repo.Bilibili.HasPendingPersistedClear, "Bilibili Logout after web login check failed");
                CatalogPage guest412Page = null;
                net.StartCoroutine(repo.Bilibili.Browse(new CatalogBrowseState { Tab = "uploader", UploaderMid = 99999 }, "", p => guest412Page = p));
                yield return Until("guest uploader HTTP 412 prompt", () => guest412Page != null, 12);
                Require(guest412Page.Message == "查看 UP主投稿请先登录 B站账号",
                    $"Guest uploader 412 prompt mismatch: {guest412Page?.Message}");
                yield return Until("recommend reloaded after web login round-trip", () => home.State.Loaded, 12);
                checks["asyncPlaybackAndCatalogEdges"] = new { offlineUnfavoriteSync = true, sparsePagination = true, midPrepSpareSeek = true, liveQualityResume = true, staleQualityAbortedOn3D = true, shortMultiTagRandomAndPreload = true, inHeadsetWebLogin = true, verifyPersistedAntiWipe = true, uploaderSpaceDrillDown = true };
            }
            yield return CheckFlatPersistence(home, player, manager, Back, Closed);
            yield return CheckWave3OnDevice3D(home, top, player, manager, repo, net, Back, Closed);
            yield return CheckWave4VirtualEnvironments(home, player, top);
            yield return XrReplay.VerifyPlayerContract(player,net.spatialOrigin,(key,value)=>checks[key]=value);
            yield return Until("desktop decoders released",()=>!player.GetComponentInChildren<VideoPlayer>(true));
        }

        static IEnumerator CheckFlatPersistence(CatalogHomeView home, MyVulkanSurfacePlugin player,
            VideoPlayerManager manager, Action back, Func<IEnumerator> closed)
        {
            bool Ready() => player.HasFrame && !manager.IsLoadingVisual && !manager.IsSwitching &&
                home.Presentation.State == CatalogPlaybackTransition.Phase.Playing;
            IEnumerator Settle()
            {
                double start = Time.realtimeSinceStartupAsDouble;
                yield return Until("beyond restore delay", () => Time.realtimeSinceStartupAsDouble - start > .7);
            }
            IEnumerator Reopen()
            {
                int decoder = manager.DecoderGeneration;
                string old = player.CurrentTrackId;
                Require(manager.ReloadWithPreferredQuality(), "quality reload refused");
                yield return Until("new valid decoder", () => Ready() && manager.DecoderGeneration > decoder, 24);
                Require(manager.DecoderGeneration == decoder + 1 && old != player.CurrentTrackId, "decoder generation mismatch");
                yield return Settle();
            }
            PlayerPrefs.SetInt(FlatPref, 0);
            foreach (string layout in new[]{"sbs","tb"})
            {
                home.Play(new CatalogMedia { Source = "local", Uri = "flat/" + layout, Layout = layout,
                    Native = true, Projection = "flat", Title = "Native " + layout });
                yield return Until("native eye", Ready, 24);
                Require(player.StereoLayout == (layout == "tb" ? 2 : 1) && manager.DisplaysStereo &&
                    Relighted.GetSpaitalVideoMaterial().GetFloat("_Flatten") < .001f, "native stereo flattened " + layout);
                string track = player.CurrentTrackId;
                manager.ConversionClick();
                yield return Settle();
                Require(player.CurrentTrackId == track && player.NativeEyeFlatten < .001f && !manager.CanChangeDepth &&
                    manager.ShouldShowDepthButton && manager.DisplaysStereo && !VideoPlayerManager.Flat3DEnabled &&
                    !Named(home.Presentation.PlayControls, "转 3D").IsInteractable(), "native 2.5D control must stay disabled");
                back(); yield return closed();
            }
            var plain = new CatalogMedia { Source = "local", Uri = "flat/plain", Title = "Mono", Projection = "flat", Layout = "mono" };
            PlayerPrefs.SetInt(FlatPref, 1);
            int count = manager.DepthRequests;
            var series = home.State.Items.First(m => m.Title.StartsWith("Plain ", StringComparison.Ordinal));
            home.Play(series, force2D: true);
            yield return Until("explicit 2D multi-part original", () => Ready() && manager.PartCount >= 2, 24);
            foreach (int part in new[] { 1, 0 })
            {
                int generation = manager.DecoderGeneration;
                Require(manager.SwitchPart(part), "explicit 2D page change refused");
                yield return Until("explicit 2D page frame", () => Ready() && manager.DecoderGeneration > generation &&
                    manager.CurrentPartPage == part + 1, 24);
                yield return Settle();
                Require(!manager.DisplaysStereo && manager.DepthRequests == count &&
                    VideoPlayerManager.Flat3DEnabled, "changing a page cleared the movie's 2D choice");
            }
            back(); yield return closed();
            home.Play(plain, force2D:true);
            yield return Until("explicit mono", Ready, 24);
            yield return Settle();
            yield return Reopen();
            Require(!manager.IsOnDevice3DActive && manager.DepthRequests == count && VideoPlayerManager.Flat3DEnabled,
                "explicit 2D lost on decoder rebuild");
            foreach (int layout in new[]{1, 2})
            {
                manager.SetManualStereoLayout(layout);
                manager.ConversionClick();
                Require(player.StereoLayout == layout && manager.DisplaysStereo && !manager.CanChangeDepth &&
                    VideoPlayerManager.Flat3DEnabled, "manual stereo leaked into preference");
            }
            manager.SetManualStereoLayout(0);
            Require(!manager.DisplaysStereo && manager.CanChangeDepth && VideoPlayerManager.Flat3DEnabled,
                "manual mono lost the movie's 2D choice");
            Require(manager.SetOnDevice3DEnabled(true) && manager.IsOnDevice3DWarming, "missing warmup");
            manager.ConversionClick();
            yield return Reopen();
            Require(!manager.IsOnDevice3DActive && manager.DepthRequests == count + 1 && !VideoPlayerManager.Flat3DEnabled,
                "cancelled initialization restarted");
            back(); yield return closed();
            PlayerPrefs.SetInt(FlatPref, 1);
            home.Play(plain);
            yield return Until("automatic warmup", () => manager.IsOnDevice3DWarming, 24);
            player.OnDeviceDepth.Deactivate();
            yield return Until("warmup failure", () => manager.DepthFailedForMovie);
            yield return Reopen();
            Require(!manager.IsOnDevice3DActive && manager.DepthRequests == count + 2 && VideoPlayerManager.Flat3DEnabled,
                "initialization failure retried or reset preference");
            back(); yield return closed();
            home.Play(plain);
            yield return Until("next movie depth", () => Ready() && player.OnDevice3DActive, 24);
            yield return Reopen();
            yield return Until("rebuilt decoder depth", () => player.OnDevice3DActive, 24);
            Require(manager.DepthRequests == count + 4, "not one depth request per decoder");
            manager.ConversionClick();
            yield return Until("closed after rebuild", () => !manager.IsOnDevice3DActive && !VideoPlayerManager.Flat3DEnabled);
            back(); yield return closed();
            checks["wave2FlatPlayback"] = new { explicit2D = true, nativeStereo = true, manualFormat = true, failureSuppressed = true,
                cancelSuppressed = true, manager.DecoderGeneration, manager.DepthRequests };
        }

        static IEnumerator CheckWave3OnDevice3D(CatalogHomeView home, TopBarPanelView top, MyVulkanSurfacePlugin player,
            VideoPlayerManager manager, MediaCatalogRepository repo, NetworkManager net, Action back, Func<IEnumerator> closed)
        {
            // 1. Native LiteRT 2.4.1 Depth Anything V2 Small self-test (finite [0,1], correct near > far sign)
            var depthCtrl = player.OnDeviceDepth ?? player.GetComponent<OnDeviceDepthController>() ?? player.gameObject.AddComponent<OnDeviceDepthController>();
            Require(depthCtrl.RunSelfTest(out string selfSummary), "Wave 3 OnDeviceDepthController.RunSelfTest failed: " + selfSummary);
            Require(selfSummary.Contains("backend=LiteRT_"), $"Wave 3 expected LiteRT backend, got: {selfSummary}");

            // 2. Live video playback + FormatPopup On-Device 3D toggle + live disparity control
            var plainMedia = home.State.Items.First(m => m.Title.StartsWith("Plain ", StringComparison.Ordinal));
            home.Play(plainMedia, force2D: true);
            yield return Until("plain 2D opened for Wave 3 on-device 3D check", () =>
                player.HasFrame && !player.resumeTransitionActive && home.Presentation.State == CatalogPlaybackTransition.Phase.Playing, 24);
            var playBar = home.Presentation.PlayControls;
            Require(manager.CurrentDisplayMode == PlaybackDisplayMode.Flat2D && !player.OnDevice3DMeshActive,
                "Wave 3 should start in Flat2D mode");

            var formatPopup = top.FormatPopup;
            var tonePopup = top.TonePopup;
            Require(formatPopup != null && tonePopup != null, "FormatPopup or TonePopup missing for Wave 3 check");
            // Reach FormatPopup via real TopBar UI path (色调 -> 空间格式 -> 端侧实时 3D) even while PC RTX is online.
            Click(Named(playBar, "色调"));
            yield return null;
            Require(tonePopup.IsOpen, "TonePopup failed to open for Wave 3 UI path");
            var openFormatBtn = Named(tonePopup.Front, "空间格式");
            Require(openFormatBtn != null, "TonePopup missing 空间格式 button for reaching On-Device 3D while online");
            CheckToolbarHit(openFormatBtn, tonePopup.HitCollider);
            Click(openFormatBtn);
            yield return null;
            Require(!tonePopup.IsOpen && formatPopup.IsOpen, "空间格式 did not hand off from TonePopup to FormatPopup");
            var onDeviceBtn = Named(formatPopup.Front, "端侧实时 3D");
            var rtxBtn = Named(formatPopup.Front, "PC 3D 转换");
            Require(onDeviceBtn != null && rtxBtn != null && rtxBtn.gameObject.activeSelf, "FormatPopup missing AI 3D row (端侧实时 3D / PC 3D 转换) while RTX online");
            CheckToolbarHit(onDeviceBtn, formatPopup.HitCollider);
            Click(onDeviceBtn);
            yield return Until("Wave 3 on-device 3D active with live depth inference", () =>
                player.OnDevice3DMeshActive &&
                manager.CurrentDisplayMode == PlaybackDisplayMode.OnDevice3D &&
                depthCtrl.IsActive && depthCtrl.HasValidDepth &&
                depthCtrl.CompletedInferences >= 1 && depthCtrl.ActiveDepthTexture != null, 24);
            Require(manager.TopBarModeLabel() == "端侧 3D" && BarLabel(playBar, "Mode").text == "端侧 3D" && Named(playBar, "格式") != null,
                $"Wave 3 TopBar label mismatch: label={manager.TopBarModeLabel()} mode={BarLabel(playBar, "Mode").text}");
            string activeBackend = depthCtrl.ActiveBackendName;
            Require(activeBackend != null && activeBackend.StartsWith("LiteRT_", StringComparison.Ordinal),
                $"Wave 3 live session expected LiteRT_* backend, got {activeBackend}");
            // Verify RunSelfTest is isolated and safe even while live inference is active
            Require(depthCtrl.RunSelfTest(out string liveSelfSummary), "RunSelfTest failed while live OnDevice3D active: " + liveSelfSummary);
            Require(depthCtrl.IsActive && player.OnDevice3DMeshActive, "RunSelfTest disturbed active OnDevice3D state");

            // Exercise mid-inference seek discontinuity (verifies native mailbox resets cleanly without breaking inference)
            int infBeforeSeek = depthCtrl.CompletedInferences;
            player.SeekToPosition(0.35f);
            yield return Until("Wave 3 post-seek depth inference recovered", () =>
                depthCtrl.IsActive && depthCtrl.HasValidDepth && depthCtrl.CompletedInferences > infBeforeSeek, 16);

            // Verify renderQueue is strictly below Queue=Transparent (3000) so Quest Underlays (subtitles/popups/cursor) are never occluded,
            // and verify frame-synced RGB ring slot is bound to SpatialVideo material so RGB and depth share exact frameSeq.
            var screenMat = Relighted.GetSpaitalVideoMaterial();
            Require(screenMat != null && screenMat.renderQueue < 3000, $"SpatialVideo renderQueue must be < 3000 for Underlay hole-punch safety, got {screenMat?.renderQueue}");
            Require(depthCtrl.ActiveSyncedRgbTexture != null && screenMat.mainTexture == depthCtrl.ActiveSyncedRgbTexture,
                $"SpatialVideo mainTexture must be paired to ActiveSyncedRgbTexture during OnDevice3D (synced={depthCtrl.ActiveSyncedRgbTexture}, mat={screenMat.mainTexture})");

            // Exercise live 3D disparity adjustment controls inside FormatPopup
            float baseStrength = depthCtrl.StereoStrength;
            var dispPlus = Named(formatPopup.Front, "视差+");
            var dispMinus = Named(formatPopup.Front, "视差-");
            var dispReset = Named(formatPopup.Front, "视差复位");
            Require(dispPlus != null && dispMinus != null && dispReset != null, "FormatPopup missing 3D 视差 controls during OnDevice3D");
            CheckToolbarHit(dispPlus, formatPopup.HitCollider);
            Click(dispPlus);
            Require(depthCtrl.StereoStrength > baseStrength + 0.001f, $"OnDevice3D 视差+ did not increase StereoStrength ({baseStrength} -> {depthCtrl.StereoStrength})");
            Click(dispReset);
            Require(Mathf.Abs(depthCtrl.StereoStrength - OnDeviceDepthController.DefaultStereoStrength) < 0.0005f,
                $"OnDevice3D 视差复位 did not restore default ({depthCtrl.StereoStrength})");
            Click(Named(formatPopup.Front, "关闭"));
            Require(!formatPopup.IsOpen, "FormatPopup failed to close after Wave 3 check");

            // 3. Objective Unity GPU Stereo Shader & Disparity Sign / Bleed Verification + Visual Artifacts
            var stereoStats = VerifyUnityGpuOnDeviceStereo(player, depthCtrl);

            // 3b. Regression: On-Device 3D + concurrent PC RTX transcode & SecondaryReady priority
            //     Primary TopBar button shows "切回 2D" and MUST remain clickable while PC converts AND exit to 2D
            //     (NOT switch into RTX 3D) even after SecondaryReady becomes true.
            var convertingField = typeof(VideoPlayerManager).GetField("converting",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Require(convertingField != null, "Expected VideoPlayerManager.converting field for regression check");
            bool prevConverting = (bool)convertingField.GetValue(manager);
            try
            {
                convertingField.SetValue(manager, true);
                Require(manager.ConversionLabel == "切回 2D" && manager.CanChangeDepth,
                    $"TopBar 切回 2D must stay enabled during background PC RTX conversion (label={manager.ConversionLabel}, canChange={manager.CanChangeDepth})");
            }
            finally { convertingField.SetValue(manager, prevConverting); }

            Require(player.PrepareSecondaryTrack(net.spatialOrigin + "/media/a.m3u8",
                    player.currentTrackedContentId, player.currentTrackedPlaySessionId, 1000, 1),
                "Failed to prepare secondary RTX track while OnDevice3D active");
            yield return Until("PC RTX secondary track ready while staying in OnDevice3D", () =>
                player.SecondaryReady && player.OnDevice3DMeshActive && manager.IsOnDevice3DActive, 24);
            Require(manager.ConversionLabel == "切回 2D" && manager.CanChangeDepth,
                $"TopBar label expected 切回 2D when SecondaryReady under OnDevice3D, got {manager.ConversionLabel}");
            string oldTag = string.Join(((char)31).ToString(),player.SecondaryTrackId,player.currentTrackedContentId,player.currentTrackedPlaySessionId,"");
            manager.ConversionClick();
            player.OnSecondaryTrackReady(oldTag + "0");
            player.OnTrackSwitchCommitted(oldTag + "1,1.77,0");
            yield return Until("TopBar 切回 2D exited OnDevice3D to Flat2D instead of jumping to RTX 3D", () =>
                !player.OnDevice3DMeshActive && manager.CurrentDisplayMode == PlaybackDisplayMode.Flat2D &&
                player.StereoLayout == 0 && !depthCtrl.IsActive, 8);
            Require(!player.SecondaryReady && !VideoPlayerManager.Flat3DEnabled && manager.ConversionLabel != "切换 3D",
                "closing 3D must retire local preloads and suppress ready highlight");
            player.CancelSecondaryTrack();

            // 3c. Regression: Fault Deactivate() while OnDevice3D is live MUST detach Screen Mesh back to valid
            //     VideoTexture BEFORE destroying ring-slot RenderTextures (no dangling/black frame during handoff).
            Require(manager.SetOnDevice3DEnabled(true), "Failed to re-enable OnDevice3D for fault-rollback regression");
            yield return Until("Wave 3 re-enabled for fault-rollback check", () =>
                player.OnDevice3DMeshActive && depthCtrl.IsActive && depthCtrl.HasValidDepth &&
                depthCtrl.ActiveSyncedRgbTexture != null && screenMat.mainTexture == depthCtrl.ActiveSyncedRgbTexture, 24);
            depthCtrl.Deactivate();
            Require(screenMat.mainTexture != null && screenMat.mainTexture == player.VideoTexture,
                $"Fault Deactivate() left Screen Mesh with dangling/wrong texture (mat={screenMat.mainTexture}, video={player.VideoTexture})");
            Require(screenMat.GetFloat("_OnDevice3D") < 0.5f,
                "Fault Deactivate() did not clear _OnDevice3D immediately on Screen material");
            yield return Until("MyVulkanSurfacePlugin rolled back cleanly to Flat2D after fault Deactivate()", () =>
                !player.OnDevice3DMeshActive && manager.CurrentDisplayMode == PlaybackDisplayMode.Flat2D &&
                !depthCtrl.IsActive && depthCtrl.ActiveDepthTexture == null, 8);
            Require(screenMat.mainTexture == player.VideoTexture, "Screen Mesh mainTexture not kept on VideoTexture after fault rollback");

            // 4. Offline 1-click TopBar toggle & paused toggle

            yield return Fixture("spatial-offline");
            net.StartCoroutine(repo.Refresh());
            yield return Until("spatial server marked offline for Wave 3 1-click TopBar test", () => !repo.Capabilities.CanUseRtx3D, 10);
            // Verify AGENTS.md contract: when PC RTX is offline, FormatPopup hides PC 3D 转换 completely
            formatPopup.Open();
            yield return null;
            Require(Named(formatPopup.Front, "PC 3D 转换") == null && Named(formatPopup.Front, "端侧实时 3D") != null &&
                Named(formatPopup.Front, "合成层分辨率") == null,
                "FormatPopup must hide PC 3D 转换 when PC RTX server is offline and omit the removed 3840/5120 toggle");
            Click(Named(formatPopup.Front, "关闭"));
            Require(manager.ConversionLabel == "端侧 3D", $"Offline TopBar conversion label expected 端侧 3D, got {manager.ConversionLabel}");
            var depthBtn = Named(playBar, "转 3D");
            Require(depthBtn != null && depthBtn.IsInteractable(), "Offline TopBar 转 3D button must stay interactable for on-device 3D");
            Click(depthBtn);
            yield return Until("offline 1-click TopBar activated on-device 3D", () =>
                player.OnDevice3DMeshActive && manager.CurrentDisplayMode == PlaybackDisplayMode.OnDevice3D &&
                depthCtrl.CompletedInferences >= 1, 24);
            Require(Named(playBar, "升级 PC 3D") == null, "Offline on-device 3D must keep Upgrade PC 3D hidden");
            yield return CheckFixedVenues(player, manager);
            // Verify direct OnDevice3D -> manual SBS switch exits cleanly without split-frame overlap
            manager.SetManualStereoLayout(1);
            Require(!player.OnDevice3DMeshActive && !depthCtrl.IsActive && player.StereoLayout == 1,
                "Direct OnDevice3D -> SBS switch did not exit OnDevice3D synchronously");
            yield return Until("SBS keeps 2.5D visible but disabled", () => depthBtn.gameObject.activeSelf &&
                !depthBtn.IsInteractable() && manager.DisplaysStereo && !manager.CanChangeDepth);
            Require(VideoPlayerManager.Flat3DEnabled, "Manual SBS changed the flat preference");
            manager.SetManualStereoLayout(0);
            Require(player.StereoLayout == 0 && !player.OnDevice3DMeshActive, "Failed to return to 2D after SBS switch");
            yield return Until("Manual 2D follows the saved 2.5D preference again", () =>
                depthBtn.IsInteractable() && player.OnDevice3DMeshActive && VideoPlayerManager.Flat3DEnabled, 24);
            Click(depthBtn);
            yield return Until("explicitly close automatic restore before paused toggle", () =>
                !player.OnDevice3DMeshActive && !VideoPlayerManager.Flat3DEnabled && !depthCtrl.IsActive);
            yield return CheckVenuePanoRestore(player);
            // Verify paused toggle works cleanly
            Click(top.videoProgressController.playButton);
            yield return Until("paused before Wave 3 paused-toggle check", () => !player.IsPlaying.Value, 6);
            Click(depthBtn);
            yield return Until("paused 1-click TopBar activated on-device 3D", () =>
                player.OnDevice3DMeshActive && manager.CurrentDisplayMode == PlaybackDisplayMode.OnDevice3D &&
                depthCtrl.CompletedInferences >= 1, 24);
            Click(depthBtn);
            yield return Until("paused 1-click TopBar returned to Flat2D", () =>
                !player.OnDevice3DMeshActive && manager.CurrentDisplayMode == PlaybackDisplayMode.Flat2D &&
                !depthCtrl.IsActive, 8);
            Click(top.videoProgressController.playButton);

            yield return Fixture("spatial-online");
            net.StartCoroutine(repo.Refresh());
            yield return Until("spatial server restored online after Wave 3 test", () => repo.Capabilities.CanUseRtx3D, 12);
            back();
            yield return closed();
            Require(!depthCtrl.IsActive && !player.OnDevice3DMeshActive, "OnDevice3D leaked after exiting playback");

            checks["wave3OnDevice3D"] = new
            {
                selfTest = selfSummary,
                backend = activeBackend,
                offlineTopBarToggle = true,
                formatPopupToggleAndStrength = true,
                gpuStereo = stereoStats
            };
        }

        static IEnumerator CheckVenuePanoRestore(MyVulkanSurfacePlugin player)
        {
            var mgr = VirtualEnvironmentManager.Instance;
            var ui = Relighted.GetUIParentTransform();
            var position = ui.position;
            var rotation = ui.rotation;
            var scale = ui.localScale;
            var pano = PlayerApp.GetPanoModeController();
            // Desktop uses mesh video. Exercise the Android presentation state on
            // an inactive layer without requesting a native compositor surface.
            var layerField = typeof(MyVulkanSurfacePlugin).GetField("_flatOverlay",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var previousLayer = layerField.GetValue(player);
            bool wasVisible = player.FlatOverlayVisible;
            var probe = new GameObject("Flat underlay probe");
            probe.SetActive(false);
            try
            {
                var layer = probe.AddComponent<OVROverlay>();
                layerField.SetValue(player, layer);
                player.SetFlatOverlayVisible(true);
                var gain = layer.colorScale;
                Require(!layer.hidden && gain.w > 0, "Flat underlay failed to initialize");
                mgr.SelectEnvironment("lecture-301", persist:false);
                yield return Until("Flat classroom entry", () => mgr.IsTransitioningInStage(1), 9);
                Require(player.FlatOverlayVisible && layer.hidden && layer.colorScale == Vector4.zero &&
                    layer.colorOffset == Vector4.zero, "Flat underlay leaked during seat transition");
                yield return Until("Flat classroom arrival", () => !mgr.IsTransitioning, 9);
                Require(!layer.hidden && layer.colorScale == gain && player.FlatOverlayVisible &&
                    FixedVenueAdapter.IsSeated && Vector3.Distance(layer.transform.position, FixedVenueAdapter.Screen.position) < .001f,
                    "Flat underlay did not recover on the classroom display");
                mgr.SelectEnvironment("starsea", persist:false);
                yield return Until("Concert underlay switch", () => mgr.IsTransitioningInStage(1), 9);
                Require(layer.hidden && layer.colorScale == Vector4.zero, "Old underlay visible over concert entrance");
                yield return Until("Concert underlay arrival", () => !mgr.IsTransitioning && mgr.ActiveDescriptor.id=="starsea", 9);
                var screen = FixedVenueAdapter.Screen;
                Require(screen && !layer.hidden && layer.colorScale == gain && player.FlatOverlayVisible &&
                    Vector3.Distance(layer.transform.position, screen.position) < .001f &&
                    Quaternion.Angle(layer.transform.rotation, screen.rotation) < .05f &&
                    Vector3.Distance(layer.transform.localScale, screen.lossyScale) < .001f,
                    "Flat underlay did not match concert screen pose and size");
                checks["fixedFlatOverlaySweep"] = true;
            }
            finally
            {
                layerField.SetValue(player, previousLayer);
                player.SetFlatOverlayVisible(wasVisible);
                UnityEngine.Object.DestroyImmediate(probe);
            }
            mgr.SelectEnvironment("table-08", immediate:true, persist:false);
            yield return null;
            Require(FixedVenueAdapter.IsSeated, "Missing seat before real pano entry");
            var controls = UIController.GetInstance().PositionControllerTransform.parent.Find("FixedVenueTransport");
            var toggle = Named(controls,"播放");
            Require(toggle && Named(controls,"进 10 秒") && Named(controls,"退 10 秒"), "Venue transport keys missing");
            Click(toggle);
            yield return Until("Venue pause", () => !player.IsPlaying.Value, 5);
            Click(toggle);
            yield return Until("Venue resume", () => player.IsPlaying.Value, 5);
            pano.EnterPanoMode();
            yield return Until("Pano releases venue controls", () =>
                player.IsPanoMode.Value && mgr.IsHiddenForPano && !FixedVenueAdapter.IsSeated, 6);
            pano.ExitPanoMode();
            yield return Until("Seat returns after real pano", () =>
                !mgr.IsHiddenForPano && !player.IsPanoMode.Value && FixedVenueAdapter.IsSeated, 6);
            mgr.SelectEnvironment("passthrough", immediate:true, persist:false);
            yield return null;
            Require(ui.position == position && Quaternion.Angle(ui.rotation,rotation)<.05f && ui.localScale == scale,
                "Pano overwrote the free screen with the seat transform");
            checks["fixedVenuePanoController"] = true;
        }

        static void CheckSquareAperture()
        {
            var shader = Resources.Load<Shader>("Shaders/ABPlayerFixedScreenHole");
            Require(shader && shader.isSupported, "Fixed screen aperture shader unavailable");
            var material = new Material(shader);
            var rt = RenderTexture.GetTemporary(64,36,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Linear);
            var old = RenderTexture.active;
            var image = new Texture2D(64,36,TextureFormat.RGBA32,false,true);
            try
            {
                foreach(float alpha in new[]{ 0f, .5f, 1f })
                {
                    RenderTexture.active = rt;
                    GL.Clear(false,true,Color.white);
                    material.SetFloat("_HoleAlpha",alpha);
                    Graphics.Blit(Texture2D.whiteTexture,rt,material);
                    RenderTexture.active = rt;
                    image.ReadPixels(new Rect(0,0,64,36),0,0);
                    image.Apply();
                    foreach(var pixel in image.GetPixels32())
                        Require(Mathf.Abs(pixel.a/255f - (1f-alpha))<.01f && Mathf.Abs(pixel.r-pixel.a)<=1,
                            "Underlay must clear RGB and alpha uniformly through all four corners");
                }
            }
            finally
            {
                RenderTexture.active = old;
                RenderTexture.ReleaseTemporary(rt);
                UnityEngine.Object.DestroyImmediate(material);
                UnityEngine.Object.DestroyImmediate(image);
            }
        }

        // The Editor normally draws the UI directly. Exercise the captured
        // Android mask against opaque depth as well, with the actual toolbar
        // texture, controls, dock position and the fallback eye material.
        static void CheckSeatMask(FixedVenueAdapter venue, Transform transport, Transform dock)
        {
            var shared = transport.GetComponentInParent<SharedOVROverlayCanvas>();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var preview = shared.GetType().GetField("previewCapture",flags);
            var activate = shared.GetType().GetMethod("ActivateEyeSurface",flags);
            var oldPreview = preview.GetValue(shared);
            var old = RenderTexture.active;
            const int w=900,h=450;
            var rt=RenderTexture.GetTemporary(w,h,24,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Linear);
            var image=new Texture2D(w,h,TextureFormat.RGBA32,false,true);
            var cam=new GameObject("Seat mask probe").AddComponent<Camera>();
            var wall=new GameObject("Opaque depth probe");
            var blue=new Material(Shader.Find("Unlit/Color")) { color=Color.blue };
            MeshRenderer mask=null;
            Material original=null;
            int layer=0;
            bool enabled=false;
            try
            {
                preview.SetValue(shared,true);
                Canvas.ForceUpdateCanvases();
                shared.SendMessage("LateUpdate");
                mask=(MeshRenderer)shared.GetType().GetField("hole",flags).GetValue(shared);
                Require(mask,"Missing UI cutout mesh");
                layer=mask.gameObject.layer;
                original=mask.sharedMaterial;
                enabled=mask.enabled;
                mask.gameObject.layer=wall.layer=31;
                wall.AddComponent<MeshFilter>().sharedMesh=Resources.GetBuiltinResource<Mesh>("Quad.fbx");
                wall.AddComponent<MeshRenderer>().sharedMaterial=blue;
                wall.transform.SetParent(venue.transform,false);
                wall.transform.localPosition=new Vector3(0,FixedVenueAdapter.EyeHeight,.5f);
                wall.transform.localScale=Vector3.one*2;
                cam.enabled=false;
                cam.targetTexture=rt;
                cam.cullingMask=1<<31;
                cam.fieldOfView=52;
                cam.nearClipPlane=.02f;
                cam.clearFlags=CameraClearFlags.SolidColor;
                cam.backgroundColor=Color.green;
                cam.transform.SetParent(venue.transform,false);
                cam.transform.localRotation=Quaternion.Euler(14,0,0);
                foreach(bool submitted in new[]{true,false})
                {
                    mask.enabled=false;
                    Require((bool)activate.Invoke(shared,new object[]{submitted}) && mask.enabled &&
                        mask.sharedMaterial.shader.name=="ABPlayer/VenueUI", "Venue UI material not active");
                    foreach(float x in new[]{-.16f,0f,.16f})
                    foreach(float eye in new[]{-.032f,.032f})
                    {
                        cam.transform.localPosition=new Vector3(x+eye,FixedVenueAdapter.EyeHeight-.08f,0);
                        cam.Render();
                        RenderTexture.active=rt;
                        image.ReadPixels(new Rect(0,0,w,h),0,0);
                        image.Apply();
                        Color Sample(Vector3 target)
                        {
                            var local=mask.transform.InverseTransformPoint(target);
                            var p=cam.WorldToViewportPoint(mask.transform.TransformPoint(local.x,local.y,0));
                            Require(p.z>0 && p.x>0 && p.x<1 && p.y>0 && p.y<1,"Control outside probe");
                            return image.GetPixelBilinear(p.x,p.y);
                        }
                        foreach(float dx in new[] {-.239f,-.082f,.075f,.232f})
                        {
                            var target=transport.TransformPoint(dx,0,0);
                            var c=Sample(target);
                            Require(submitted ? c.a<.45f : c.a>.95f && (c.b<.88f || c.r>.07f),
                                $"Seat control hidden at {dx}, eye {x+eye}, submitted={submitted}, {c}");
                        }
                        var dot=Sample(dock.position);
                        Require(submitted ? dot.a<.45f : dot.a>.95f && (dot.b<.88f || dot.r>.07f),
                            $"Dock bubble cutout or colour lost, submitted={submitted}, {dot}");
                        var gap=Sample(transport.TransformPoint(0,.16f,0));
                        Require(gap.a>.98f && gap.b>.98f, "Transparent UI padding hid the scene");
                    }
                }
            }
            finally
            {
                preview.SetValue(shared,oldPreview);
                if(mask) { mask.gameObject.layer=layer; mask.enabled=enabled; mask.sharedMaterial=original; }
                cam.targetTexture=null;
                RenderTexture.active=old;
                RenderTexture.ReleaseTemporary(rt);
                UnityEngine.Object.DestroyImmediate(cam.gameObject);
                UnityEngine.Object.DestroyImmediate(wall);
                UnityEngine.Object.DestroyImmediate(blue);
                UnityEngine.Object.DestroyImmediate(image);
            }
        }

        static IEnumerator CheckFixedVenues(MyVulkanSurfacePlugin player, VideoPlayerManager playback)
        {
            CheckSquareAperture();
            var mgr = VirtualEnvironmentManager.Instance;
            var ui = UIController.GetInstance();
            var dock = EnvironmentDockButton.Instance;
            var free = Relighted.GetScreenTransform();
            var parent = Relighted.GetUIParentTransform();
            var position = parent.position;
            var rotation = parent.rotation;
            var scale = parent.localScale;
            bool outward = Relighted.GetOutwardFeatherMode();
            var depthTest = Relighted.GetSpaitalVideoMaterial().GetFloat("_ScreenZTest");
            float aspect = player.AspectRatio.Value;
            string[] ids = { "exhibit-07", "table-08", "on-air", "rain-crossing", "starsea", "emberlake", "lecture-301" };
            float MaterialAlpha() => Relighted.GetSpaitalVideoMaterial().GetFloat("_ResolutionPaywallAlpha");
            bool Restored() => !VirtualEnvironmentManager.ScreenHiddenForTransition && MaterialAlpha() > .001f &&
                Mathf.Abs(MaterialAlpha() - Relighted.GetCurrentFlatVideoVisualAlpha()) < .001f;
            Pose? previousSeat = null;
            foreach (string id in ids)
            {
                if (!dock.IsPopupOpen) dock.OnDotClicked();
                var button = Named(dock.Popup.Front, "EnvCard_" + id);
                Require(button != null, "Fixed venue picker card missing for " + id);
                Click(button);
                yield return Until("Fixed screen sweep " + id, () =>
                    mgr.IsTransitioningInStage(1) && mgr.ActiveDescriptor.id == id, 9);
                Require(VirtualEnvironmentManager.ScreenHiddenForTransition && FixedVenueAdapter.Current &&
                    !FixedVenueAdapter.Current.panel.enabled && MaterialAlpha() < .001f &&
                    player.OnDevice3DMeshActive, "Screen was exposed or depth was stopped during sweep " + id);
                yield return Until("Fixed venue arrival " + id, () =>
                    !mgr.IsTransitioning && mgr.ActiveDescriptor.id == id && FixedVenueAdapter.IsSeated, 9);
                Require(Restored(), "Screen presentation was not restored for " + id);
                var room = FixedVenueAdapter.Current;
                var screen = Relighted.GetScreenTransform();
                float sceneScale = id=="starsea" ? 5f : id=="rain-crossing" ? 2.65f : id=="emberlake" ? 1.5f : 1f;
                if (previousSeat is Pose pose)
                    Require(Vector3.Distance(room.transform.position, pose.position) < .001f &&
                        Quaternion.Angle(room.transform.rotation, pose.rotation) < .05f, "Venue switch moved recentered viewer");
                var expected = id == "starsea" ? new Vector3(0,7.125f,18.8f) :
                    id == "lecture-301" ? new Vector3(0,2.17f,4.56f) :
                    Vector3.up*1.25f + new Vector3(0,.56f,4.05f)*sceneScale;
                Require(Vector3.Distance(screen.localPosition,expected)<.001f &&
                    Quaternion.Angle(room.transform.rotation,screen.rotation)<.05f,"Changed centred viewing angle");
                Require(screen != free && screen == room.panel.transform && screen.parent == room.transform &&
                    room.room.gameObject.layer == VirtualEnvironmentManager.EnvironmentRenderLayer &&
                    screen.gameObject.layer == 0 && room.panel.enabled &&
                    room.panel.sharedMaterial == Relighted.GetSpaitalVideoMaterial() &&
                    free.GetComponent<Renderer>().forceRenderingOff, "Independent venue renderer was not bound");
                Require(player.OnDevice3DMeshActive && playback.CurrentDisplayMode == PlaybackDisplayMode.OnDevice3D,
                    "Environment switch disrupted live depth");
                Require(!ui.PositionControllerTransform.gameObject.activeSelf && !ui.SizeControllerTransform.gameObject.activeSelf &&
                    !ui.LeftSizeControllerTransform.gameObject.activeSelf, "Free controls visible in venue");
                var transport = ui.PositionControllerTransform.parent.Find("FixedVenueTransport");
                Require(transport && transport.gameObject.activeSelf && Named(transport,"回正") != null, "Venue transport missing");
                var transportBox = transport.GetComponentInChildren<BoxCollider>(true);
                Physics.SyncTransforms();
                Require(transportBox != null && !dock.HitCollider.bounds.Intersects(transportBox.bounds),
                    $"Seated dock collider overlaps FixedVenueTransport ({dock.HitCollider.bounds} vs {transportBox?.bounds})");
                var props = new MaterialPropertyBlock();
                room.panel.GetPropertyBlock(props);
                Require(props.GetFloat("_FixedVenue") == 1 && Relighted.ComputeCurrentOutwardPadNorm() == 0 &&
                    mgr.ScreenHoleOutwardPadNorm == 0 && !mgr.ActiveDescriptor.requiresFilmMirrorTexture, "Fixed edge policy");
                Require(room.panel.sharedMaterial.GetFloat("_ScreenZTest")==8f, "Chair can obscure screen edge");
                if (id is "starsea" or "emberlake")
                {
                    room.room.GetPropertyBlock(props);
                    Require(props.GetFloat("_BroadcastLive")>.5f,"Venue screen in idle state during playback: " + id);
                }
                if (id is "on-air" or "starsea" or "emberlake" or "lecture-301")
                {
                    ui.ExitImmersiveUIMode();
                    yield return Until("Seat chrome visible",()=>ui.ChromeAlpha>.99f,2);
                    yield return null;
                    CheckSeatMask(room,transport,dock.transform);
                    checks["venueUiMask"]=true;
                }
                if (id == "on-air")
                {
                    bool Live()
                    {
                        room.room.GetPropertyBlock(props);
                        return props.GetFloat("_BroadcastLive") > .5f;
                    }
                    var play = Named(transport,"播放");
                    yield return Until("Broadcast tally on", () => player.IsPlaying.Value && Live(), 5);
                    Click(play);
                    yield return Until("Broadcast tally off on pause", () => !player.IsPlaying.Value && !Live(), 5);
                    Click(play);
                    yield return Until("Broadcast tally resumes", () => player.IsPlaying.Value && Live(), 5);
                    checks["broadcastTally"] = true;
                }
                var brightFixed = Find<BrightnessController>();
                bool link3DFixed = Relighted.GetFeatherLink3D();
                brightFixed.ToggleOutwardFeatherMode();
                brightFixed.ToggleFeatherLink3D();
                Require(Relighted.GetOutwardFeatherMode()==outward,"Fixed screen changed feather preference");
                Require(Relighted.GetFeatherLink3D()==link3DFixed,"Fixed screen changed feather-3D link preference");
                var anchor = screen.localPosition;
                foreach (float ratio in new[] { 2.39f, 9f/16, 16f/9, aspect })
                {
                    player.AspectRatio.Value = ratio;
                    var size = screen.localScale;
                    Require(Mathf.Abs(size.x/size.y - ratio) < .001f && size.x <= FixedVenueAdapter.Width*sceneScale+.001f &&
                        size.y <= FixedVenueAdapter.Height*sceneScale+.001f && screen.localPosition == anchor &&
                        (Mathf.Abs(size.x-FixedVenueAdapter.Width*sceneScale)<.001f || Mathf.Abs(size.y-FixedVenueAdapter.Height*sceneScale)<.001f),
                        "Bad fit at " + ratio);
                }
                Click(Named(transport,"回正"));
                yield return null;
                Require(screen.localPosition == anchor, "Recenter detached screen from room");
                player.IsPanoMode.Value = true;
                yield return Until("Pano suspends venue", () => mgr.IsHiddenForPano && Relighted.GetScreenTransform() == free, 4);
                player.IsPanoMode.Value = false;
                yield return Until("Pano restores seat", () => !mgr.IsHiddenForPano && Relighted.GetScreenTransform() == screen, 4);
                yield return Until("Pano restores on-device 3D", () =>
                    player.OnDevice3DMeshActive && playback.CurrentDisplayMode == PlaybackDisplayMode.OnDevice3D, 24);
                yield return null;
                if (!previousSeat.HasValue)
                {
                    // Simulate a seat recentered at a different spot from the free screen.
                    room.transform.position += room.transform.right * .14f;
                    room.transform.Rotate(0, 17, 0);
                }
                // Each recenter establishes a new departure pose for the next switch.
                previousSeat = new Pose(room.transform.position, room.transform.rotation);
            }
            // Verify fixed-screen header actions while seated in lecture-301.
            if (!dock.IsPopupOpen) dock.OnDotClicked();
            yield return Until("Seated picker opened in lecture-301", () => dock.IsPopupOpen, 4);
            var seatFreeBtn = Named(dock.Popup.Front, "EnvReturnFreeScreenButton");
            var seatPtBtn = Named(dock.Popup.Front, "EnvQuickPassthroughButton");
            var seatRecenterBtn = Named(dock.Popup.Front, "EnvRecenterButton");
            Require(seatFreeBtn != null && seatFreeBtn.interactable &&
                seatFreeBtn.GetComponentInChildren<TMP_Text>()?.text == "返回自由屏幕",
                "Missing or inactive 返回自由屏幕 button in fixed venue picker");
            Require(seatPtBtn != null && seatPtBtn.interactable &&
                seatPtBtn.GetComponentInChildren<TMP_Text>()?.text == "返回透视",
                "Missing or inactive 返回透视 button in fixed venue picker");
            Require(seatRecenterBtn != null && seatRecenterBtn.interactable &&
                seatRecenterBtn.GetComponentInChildren<TMP_Text>()?.text == "回正",
                "Unified 回正 button missing in fixed venue picker");
            dock.ClosePopup();
            mgr.SelectEnvironment("passthrough", persist: false);
            yield return Until("Leaving classroom", () => mgr.IsTransitioningInStage(1), 5);
            Require(VirtualEnvironmentManager.ScreenHiddenForTransition && !FixedVenueAdapter.Current.panel.enabled,
                "Classroom screen still visible during exit");
            mgr.SelectEnvironment("lecture-301", persist: false);
            yield return Until("Cancelled classroom exit", () => !mgr.IsTransitioning, 5);
            Require(Restored() && FixedVenueAdapter.IsSeated &&
                FixedVenueAdapter.Current.panel.enabled && mgr.ActiveDescriptor.id == "lecture-301",
                "Cancelling a sweep lost the seated video");
            mgr.SelectEnvironment("cloud-sea", persist: false);
            yield return Until("Floating player sweep", () => mgr.IsTransitioningInStage(1), 9);
            Require(VirtualEnvironmentManager.ScreenHiddenForTransition && MaterialAlpha() < .001f,
                "Premature floating video during seat release");
            mgr.SelectEnvironment("obsidian-lake", persist: false);
            yield return Until("Retargeted floating sweep", () =>
                mgr.ActiveDescriptor.id == "obsidian-lake" && mgr.IsTransitioningInStage(1), 9);
            Require(Restored(), "Seat release blanked an unrelated floating transition");
            checks["fixedScreenSweep"] = true;
            mgr.SelectEnvironment("passthrough", immediate: true, persist: false);
            yield return null;
            Require(!FixedVenueAdapter.Current && Relighted.GetScreenTransform() == free &&
                !free.GetComponent<Renderer>().forceRenderingOff && ui.PositionControllerTransform.gameObject.activeSelf &&
                ui.SizeControllerTransform.gameObject.activeSelf && ui.LeftSizeControllerTransform.gameObject.activeSelf &&
                parent.position == position && Quaternion.Angle(parent.rotation,rotation)<.05f && parent.localScale == scale &&
                Relighted.GetSpaitalVideoMaterial().GetFloat("_ScreenZTest")==depthTest &&
                outward == Relighted.GetOutwardFeatherMode(), "Free screen state was not restored");

            // Verify narrow vertical aspect ratios (9:16 and 9:20) dynamically clear LeftSizeController collider,
            // and widescreen restores LeftSizeController to its original collider width.
            var leftSizeBox = ui.LeftSizeControllerTransform.GetComponentInChildren<BoxCollider>(true);
            var posBarBox = ui.PositionControllerTransform.GetComponentInChildren<BoxCollider>(true);
            Require(leftSizeBox != null && posBarBox != null, "LeftSizeController or PositionControllerBar BoxCollider missing");
            foreach (float portraitRatio in new[] { 9f / 16f, 9f / 20f, 1f / 3f })
            {
                player.AspectRatio.Value = portraitRatio;
                Physics.SyncTransforms();
                Require(!dock.HitCollider.bounds.Intersects(leftSizeBox.bounds) &&
                    !dock.HitCollider.bounds.Intersects(posBarBox.bounds) &&
                    !leftSizeBox.bounds.Intersects(posBarBox.bounds),
                    $"Bottom controls overlap at aspect {portraitRatio:F3} (dock={dock.HitCollider.bounds}, left={leftSizeBox.bounds}, bar={posBarBox.bounds})");
            }
            player.AspectRatio.Value = aspect;
            Physics.SyncTransforms();
            Require(leftSizeBox.size.x >= 0.299f && !dock.HitCollider.bounds.Intersects(leftSizeBox.bounds),
                $"LeftSizeController collider failed to restore on widescreen (size.x={leftSizeBox.size.x:F3})");

            // Round-trip check: immersive floating -> fixed venue (lecture-301) -> cancelled exit keeps cloud-sea memory
            // -> 返回自由屏幕 -> lecture-301 -> 返回透视, preserving current video, PositionMs continuity, playback state
            // and full free-screen handle interactivity (CanvasGroup + RayInteractable).
            string contentBefore = player.currentTrackedContentId;
            string sessionBefore = player.currentTrackedPlaySessionId;
            bool playingBefore = player.IsPlaying.Value;
            long posBefore = player.PositionMs;
            long durMs = player.currentTrackedDurationMs;
            bool canAssertContinuousMs = posBefore > 0 && (durMs <= 0 || posBefore < durMs - 4000);
            bool HandlesInteractive()
            {
                foreach (var handle in new[] { ui.PositionControllerTransform, ui.SizeControllerTransform, ui.LeftSizeControllerTransform })
                {
                    if (!handle || !handle.gameObject.activeSelf) return false;
                    var cg = handle.GetComponent<CanvasGroup>();
                    var ray = handle.GetComponent<Oculus.Interaction.RayInteractable>();
                    if (!cg || !cg.interactable || !cg.blocksRaycasts || !ray || !ray.enabled) return false;
                }
                return true;
            }
            ui.ExitImmersiveUIMode();
            mgr.SelectEnvironment("cloud-sea", immediate: true, persist: false);
            yield return null;
            mgr.SelectEnvironment("lecture-301", immediate: true, persist: false);
            yield return null;
            Require(FixedVenueAdapter.IsSeated, "Failed to enter lecture-301 for free-screen return check");
            // Mid-sweep return to passthrough cancelled back into lecture-301 must not overwrite cloud-sea memory.
            mgr.SelectEnvironment("passthrough", persist: false);
            yield return Until("Started passthrough exit before cancel", () => mgr.TransitionProgress > 0f, 4);
            mgr.SelectEnvironment("lecture-301", persist: false);
            yield return Until("Cancelled passthrough exit kept lecture-301", () =>
                !mgr.IsTransitioning && mgr.ActiveDescriptor.id == "lecture-301", 6);
            Require(mgr.LastFreeScreenEnvironmentId == "cloud-sea",
                $"Cancelled exit overwrote LastFreeScreenEnvironmentId (got '{mgr.LastFreeScreenEnvironmentId}')");

            if (!dock.IsPopupOpen) dock.OnDotClicked();
            yield return Until("Picker opened for free-screen return", () => dock.IsPopupOpen, 4);
            Click(Named(dock.Popup.Front, "EnvReturnFreeScreenButton"));
            yield return Until("Returned from lecture-301 to previous free-screen environment", () =>
                !mgr.IsTransitioning && !FixedVenueAdapter.IsSeated && mgr.ActiveDescriptor.id == "cloud-sea", 9);
            yield return null;
            Require(player.currentTrackedContentId == contentBefore &&
                player.currentTrackedPlaySessionId == sessionBefore &&
                player.IsPlaying.Value == playingBefore &&
                (!canAssertContinuousMs || (player.PositionMs > 0 && player.PositionMs >= posBefore - 250)) &&
                Relighted.GetScreenTransform() == free && !free.GetComponent<Renderer>().forceRenderingOff &&
                HandlesInteractive(),
                $"返回自由屏幕 did not preserve playback or restore free-screen controls (posBefore={posBefore}, posNow={player.PositionMs})");

            long posBeforePt = player.PositionMs;
            bool canAssertPtMs = posBeforePt > 0 && (durMs <= 0 || posBeforePt < durMs - 4000);
            mgr.SelectEnvironment("lecture-301", immediate: true, persist: false);
            yield return null;
            if (!dock.IsPopupOpen) dock.OnDotClicked();
            yield return Until("Picker opened for quick passthrough return", () => dock.IsPopupOpen, 4);
            Click(Named(dock.Popup.Front, "EnvQuickPassthroughButton"));
            yield return Until("Returned from lecture-301 to passthrough via quick action", () =>
                !mgr.IsTransitioning && !FixedVenueAdapter.IsSeated && mgr.ActiveDescriptor.id == "passthrough", 9);
            yield return null;
            Require(player.currentTrackedContentId == contentBefore &&
                player.currentTrackedPlaySessionId == sessionBefore &&
                player.IsPlaying.Value == playingBefore &&
                (!canAssertPtMs || (player.PositionMs > 0 && player.PositionMs >= posBeforePt - 250)) &&
                !FixedVenueAdapter.Current && Relighted.GetScreenTransform() == free &&
                HandlesInteractive() &&
                parent.position == position && Quaternion.Angle(parent.rotation, rotation) < .05f &&
                parent.localScale == scale,
                $"返回透视 did not preserve playback or restore free-screen placement (posBefore={posBeforePt}, posNow={player.PositionMs})");
            // Use the actual picker with a live depth session, including its free-screen shortcut.
            mgr.SelectEnvironment(PelagicAdapter.GalleryId, immediate:true, persist:false);
            yield return null;
            if (!dock.IsPopupOpen) dock.OnDotClicked();
            Click(Named(dock.Popup.Front, "EnvCard_starsea"));
            yield return Until("Ocean to concert", () => !mgr.IsTransitioning && mgr.ActiveDescriptor.id=="starsea", 9);
            Require(FixedVenueAdapter.IsSeated && mgr.LastFreeScreenEnvironmentId==PelagicAdapter.GalleryId &&
                !SpatialAudioBridge.ActiveEnvironmentReverb.HasValue && player.OnDevice3DMeshActive,
                "Concert lost the previous ocean, retained its reverb or interrupted depth");
            if (!dock.IsPopupOpen) dock.OnDotClicked();
            Click(Named(dock.Popup.Front, "EnvReturnFreeScreenButton"));
            yield return Until("Concert back to ocean", () => !mgr.IsTransitioning && mgr.ActiveDescriptor.id==PelagicAdapter.GalleryId, 9);
            yield return null;
            Require(!FixedVenueAdapter.Current && Relighted.GetScreenTransform()==free && HandlesInteractive() &&
                player.currentTrackedContentId==contentBefore && player.currentTrackedPlaySessionId==sessionBefore &&
                player.OnDevice3DMeshActive && player.IsPlaying.Value==playingBefore,
                "Concert round trip changed playback or did not restore free-screen controls");
            mgr.ReturnToPassthrough(immediate:true,persist:false);
            yield return null;
            checks["fixedVenues"] = new { ids, liveDepth = true, fit = true, stableAnchor = true, panoRestore = true, freeControls = true, quickExit = true, portraitClearance = true, oceanConcertRoundTrip = true };
        }

        static void CheckEnvironmentRows(VirtualEnvironmentManager manager, Transform popup)
        {
            var grid = popup.Find("CardsGrid") as RectTransform;
            Require(grid && grid.childCount == manager.Entries.Count, "Missing environment cards");
            var rows = new List<int>();
            float lastY = float.PositiveInfinity, right = 0;
            bool fixedRow = false;
            foreach (var entry in manager.Entries)
            {
                var card = grid.Find("EnvCard_" + entry.id) as RectTransform;
                Require(card && card.GetComponent<Button>().interactable, "Missing picker target " + entry.id);
                if (entry.id == "starsea" || entry.id == "emberlake" || entry.id == PelagicAdapter.GalleryId)
                {
                    var image = card.Find("PreviewBanner").GetComponent<RawImage>();
                    Require(image && image.texture == entry.thumbnail.texture && !image.raycastTarget,
                        "Missing environment thumbnail " + entry.id);
                    var uv = image.uvRect;
                    var banner = image.rectTransform.rect;
                    float aspect = (image.texture.width * uv.width) / (image.texture.height * uv.height);
                    Require(Mathf.Abs(aspect - banner.width / banner.height) < .001f &&
                        (uv.center - Vector2.one * .5f).sqrMagnitude < .0001f, "Distorted thumbnail " + entry.id);
                }
                var pos = card.anchoredPosition;
                if (pos.y < lastY)
                {
                    rows.Add(0);
                    lastY = pos.y;
                    right = 0;
                    fixedRow = VirtualEnvironmentManager.IsFixedVenueDescriptor(entry);
                }
                Require(fixedRow == VirtualEnvironmentManager.IsFixedVenueDescriptor(entry) &&
                    Mathf.Approximately(pos.y,lastY) && pos.x >= right && pos.x + card.rect.width <= grid.rect.width + .1f &&
                    card.rect.height-pos.y <= grid.rect.height + .1f, "Misplaced environment card " + entry.id);
                right = pos.x + card.rect.width;
                rows[rows.Count-1]++;
            }
            if (manager.Entries.Count == 15)
                Require(rows.SequenceEqual(new[]{4,4,4,3}), "Expected two free rows and two fixed venue rows");
            checks["environmentCardRows"] = rows;
        }

        static IEnumerator CheckWave4VirtualEnvironments(CatalogHomeView home, MyVulkanSurfacePlugin player, TopBarPanelView top)
        {
            var mgr = VirtualEnvironmentManager.Instance;
            var dock = EnvironmentDockButton.Instance;
            Require(mgr != null && mgr.Entries != null && mgr.Entries.Count >= 11,
                $"VirtualEnvironmentManager expected >= 11 catalog entries, got {(mgr?.Entries?.Count ?? 0)}");
            Require(dock != null && dock.Popup != null && dock.HitCollider != null,
                "Wave 4 EnvironmentDockButton or popup missing");
            Require(dock.LabelText != null && dock.LabelText.text == "环境" &&
                dock.IconImage != null && dock.IconImage.texture != null &&
                dock.HitCollider.size.x >= 0.12f && dock.HitRect != null && dock.HitRect.sizeDelta.x >= 120f,
                "Wave 4 EnvironmentDockButton big bubble (icon + 环境 label + expanded hit region) missing");

            // 1. Verify dock dot sits to the left of PositionControllerBar with strictly non-overlapping collider.
            var uiCtrl = UIController.GetInstance();
            Require(uiCtrl != null && uiCtrl.PositionControllerTransform != null, "PositionControllerTransform missing for Wave 4 dock check");
            var barTr = uiCtrl.PositionControllerTransform;
            var barBox = barTr.GetComponentInChildren<BoxCollider>(true);
            Require(barBox != null, "PositionControllerBar BoxCollider missing");
            Require(dock.transform.localPosition.x < barTr.localPosition.x - 0.10f,
                $"Wave 4 dock dot not placed left of drag bar (dot={dock.transform.localPosition.x:F3}, bar={barTr.localPosition.x:F3})");
            Require(!dock.HitCollider.bounds.Intersects(barBox.bounds),
                $"Wave 4 dock dot collider overlaps PositionControllerBar collider ({dock.HitCollider.bounds} vs {barBox.bounds})");

            // 2. Open bubble via dock dot click & switch to CrystalGrotto via animated transition.
            dock.OnDotClicked();
            yield return Until("Wave 4 environment picker bubble opened", () => dock.IsPopupOpen, 4);
            CheckEnvironmentRows(mgr, dock.Popup.Front);
            var grottoBtn = Named(dock.Popup.Front, "EnvCard_crystal-grotto");
            Require(grottoBtn != null, "Wave 4 EnvCard_crystal-grotto button missing in picker bubble");
            Click(grottoBtn);
            yield return Until("Wave 4 transition into crystal-grotto started", () =>
                mgr.IsTransitioning, 4);
            yield return Until("Wave 4 transition into crystal-grotto finished", () =>
                !mgr.IsTransitioning && VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible &&
                mgr.ActiveDescriptor != null && mgr.ActiveDescriptor.id == "crystal-grotto", 8);
            yield return null;
            yield return null;
            Require(!dock.IsPopupOpen, $"The picker should fade away after selection (enabled={dock.Popup.isActiveAndEnabled}, hovered={dock.Popup.IsHovered})");
            dock.OnDotClicked();
            yield return Until("Wave 4 picker reopens", () => dock.IsPopupOpen, 4);
            yield return Until("Wave 4 picker fade in", () => dock.Popup.Front.GetComponent<CanvasGroup>().alpha > .95f, 3);
            var wave4Recenter = Named(dock.Popup.Front, "EnvRecenterButton");
            var wave4QuickPt = Named(dock.Popup.Front, "EnvQuickPassthroughButton");
            Require(wave4Recenter != null && wave4Recenter.GetComponentInChildren<TMP_Text>()?.text == "回正",
                "Wave 4 EnvironmentPickerPopup recenter label must be unified as 回正");
            Require(wave4QuickPt != null && wave4QuickPt.GetComponentInChildren<TMP_Text>()?.text == "返回透视",
                "Wave 4 EnvironmentPickerPopup quick passthrough button missing in virtual environment");
            Require(Named(dock.Popup.Front, "EnvReturnFreeScreenButton") == null,
                "Wave 4 返回自由屏幕 should remain hidden when already on a floating free screen");
            // Verify closing the picker via its internal × 关闭 button resets the dock bubble open highlight.
            Require(dock.OuterRim != null, "Wave 4 EnvironmentDockButton OuterRim missing");
            float openRimAlpha = dock.OuterRim.color.a;
            var closeBtn = Named(dock.Popup.Front, "EnvCloseButton");
            Require(closeBtn != null, "Wave 4 EnvCloseButton missing");
            Click(closeBtn);
            yield return null;
            Require(!dock.IsPopupOpen && dock.OuterRim.color.a < openRimAlpha - 0.10f,
                $"Wave 4 dock bubble stayed highlighted after EnvCloseButton (open={openRimAlpha:F2}, closed={dock.OuterRim.color.a:F2})");
            dock.OnDotClicked();
            yield return Until("Wave 4 picker reopened after EnvCloseButton check", () => dock.IsPopupOpen, 4);
            yield return Until("Wave 4 picker fade in after reopen", () => dock.Popup.Front.GetComponent<CanvasGroup>().alpha > .95f, 3);

            // 3. Verify layer isolation, render queue normalization, passthrough/boundary/glow exclusion, reverb & frosted glass capture.
            var envInst = mgr.ActiveEnvironmentInstance;
            Require(envInst != null && envInst.activeInHierarchy, "Wave 4 CrystalGrotto instance missing after switch");
            int maxEnvQueue = 0;
            foreach (var tr in envInst.GetComponentsInChildren<Transform>(true))
                Require(tr.gameObject.layer == VirtualEnvironmentManager.EnvironmentRenderLayer,
                    $"Wave 4 environment node '{tr.name}' not isolated to layer {VirtualEnvironmentManager.EnvironmentRenderLayer}");
            foreach (var rend in envInst.GetComponentsInChildren<Renderer>(true))
                foreach (var mat in rend.sharedMaterials)
                    if (mat) maxEnvQueue = Mathf.Max(maxEnvQueue, mat.renderQueue);
            Require(maxEnvQueue < VirtualEnvironmentAdapter.ForbiddenQueueThreshold,
                $"Wave 4 environment material exceeded safe renderQueue (<2850): max={maxEnvQueue}");

            var passthrough = Relighted.GetOVRPassthroughLayer();
            var ovrMgr = OVRManager.instance ? OVRManager.instance : UnityEngine.Object.FindFirstObjectByType<OVRManager>();
            if (passthrough) Require(passthrough.hidden, "Wave 4 passthrough layer must be hidden inside virtual environment");
            if (ovrMgr) Require(!ovrMgr.shouldBoundaryVisibilityBeSuppressed, "Wave 4 boundary suppression must be off inside virtual environment");

            var reverb = SpatialAudioBridge.ActiveEnvironmentReverb;
            Require(reverb.HasValue && reverb.Value.Name == "生物荧光晶洞",
                $"Wave 4 expected crystal-grotto reverb profile, got: {(reverb.HasValue ? reverb.Value.Name : "none")}");

            Require(VirtualEnvironmentManager.TryGetEnvironmentGlassFeed(out var glassEquirect, out _, out int glassVer) &&
                glassEquirect != null && glassVer > 0,
                "Wave 4 360-degree environment frosted glass capture feed did not produce a valid texture");
            var frostedPanels = UnityEngine.Object.FindObjectsByType<PassthroughFrostedPanel>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            yield return Until("Wave 4 frosted panel switched to virtual environment background sampling", () =>
                frostedPanels.Any(p => p && p.isActiveAndEnabled && p.IsSamplingEnvironmentBackground), 6);
            CapturePanel(dock.Popup.Front, "Wave4_EnvPickerPopup");
            SaveCatalogCapture(glassEquirect, "Wave4_CrystalGrotto_EnvEquirect");
            CapturePanel(dock.Popup.Front, "Wave4_EnvPickerPopup_WithGlass");

            // 3b. Verify top-bar brightness slider & Immersive Relight toggle dynamically drive the virtual environment
            // without falsely activating passthrough MRUK room mesh inside a virtual environment.
            var grottoGlow = envInst.GetComponentInChildren<CrystalGrotto.GrottoGlow>(true);
            Require(grottoGlow != null, "Wave 4 GrottoGlow missing on CrystalGrotto instance");
            bool savedRelight = Relighted.GetImmersiveRelightMode();
            float savedIntensity = Relighted.GetExternalIntensity();
            Relighted.SetImmersiveRelightMode(false, persist: false);
            Relighted.SetExternalIntensity(0.85f);
            yield return null;
            yield return null;
            float brightGlow = grottoGlow.EffectiveGlowBrightness;
            Relighted.SetExternalIntensity(0.15f);
            Relighted.SetImmersiveRelightMode(true, persist: false);
            yield return Until("Wave 4 immersive relight blend settled in virtual environment", () =>
            {
                var s = Relighted.GetSyncShaderVariable();
                return s == null || s.CurrentRelightBlend > 0.9f;
            }, 4);
            yield return null;
            float dimRelightGlow = grottoGlow.EffectiveGlowBrightness;
            Require(dimRelightGlow < brightGlow * 0.75f,
                $"Wave 4 virtual environment did not respond to brightness/relight controls (bright={brightGlow:F3}, dimRelight={dimRelightGlow:F3})");
            Require(!Relighted.HasActiveRoomRelightMesh, "Wave 4 MRUK room mesh must stay inactive inside virtual environments");
            if (mgr.HasScreenHole)
            {
                VirtualEnvironmentManager.ComputeScreenHoleFeatherMetrics(1.08f, 16f / 9f, 0f, 0.4f, true, false,
                    out float origCorner, out float origFeather, out bool origOutward);
                Require(!origOutward && Mathf.Abs(origCorner - (0.08f / 1.08f)) < 0.001f &&
                    Mathf.Abs(origFeather - (0.068f / 1.08f)) < 0.001f,
                    $"Wave 4 original hole metrics must use screen-local height (corner={origCorner:F4}, feather={origFeather:F4})");
                VirtualEnvironmentManager.ComputeScreenHoleFeatherMetrics(1.08f, 16f / 9f, 1f, 0.4f, true, false,
                    out _, out float immFeather, out _);
                Require(immFeather > origFeather && immFeather < 0.090f,
                    $"Wave 4 immersive hole feather must stay bounded in local screen units (immFeather={immFeather:F4})");
                VirtualEnvironmentManager.ComputeScreenHoleFeatherMetrics(1.08f, 16f / 9f, 0f, 0.4f, false, true,
                    out float cleanCorner, out float cleanFeather, out bool cleanOutward);
                Require(!cleanOutward && cleanFeather == 0f && Mathf.Abs(cleanCorner - (Relighted.CleanCornerMetres / 1.08f)) < 0.001f,
                    $"Wave 4 unfeathered 2D hole metrics must keep clean corner with zero feather (corner={cleanCorner:F4}, feather={cleanFeather:F4})");

                bool savedOutward = Relighted.GetOutwardFeatherMode();
                bool savedLink3D = Relighted.GetFeatherLink3D();
                Relighted.SetFeatherLink3D(false, persist: false);
                Relighted.SetOutwardFeatherMode(false, persist: false);
                yield return null;
                Require(Relighted.ComputeCurrentOutwardPadNorm() < 0.001f,
                    "Wave 4 outward pad must be zero in original mode");
                if (!player.UsingMeshVideoOutput)
                {
                    Require(mgr.ScreenHoleOutwardPadNorm < 0.001f, "Wave 4 ScreenHole must have zero outward pad in original mode");
                    var uiParentTr = Relighted.GetUIParentTransform();
                    if (uiParentTr && mgr.ScreenHolePunchingActive)
                    {
                        float baseFeatherNorm = mgr.ScreenHoleFeatherNorm;
                        Vector3 savedUiScale = uiParentTr.localScale;
                        uiParentTr.localScale = Vector3.one * 0.35f;
                        yield return null;
                        float smallFeatherNorm = mgr.ScreenHoleFeatherNorm;
                        uiParentTr.localScale = savedUiScale;
                        yield return null;
                        Require(Mathf.Abs(smallFeatherNorm - baseFeatherNorm) < 0.0015f && baseFeatherNorm < 0.11f,
                            $"Wave 4 ScreenHole original feather must stay scale-invariant in local screen units (base={baseFeatherNorm:F4}, small={smallFeatherNorm:F4})");
                    }
                }
                Relighted.SetOutwardFeatherMode(true, persist: false);
                yield return null;
                float computedPad = Relighted.ComputeCurrentOutwardPadNorm();
                Require(computedPad > 0.5f,
                    $"Wave 4 computed outward mode flag did not activate (got {computedPad:F4})");
                if (!player.UsingMeshVideoOutput)
                    Require(mgr.ScreenHoleOutwardPadNorm > 0.5f,
                        $"Wave 4 ScreenHole outward mode did not activate (got {mgr.ScreenHoleOutwardPadNorm:F4})");
                if (!Relighted.IsActiveVideoFlat3D())
                {
                    Relighted.SetFeatherLink3D(true, persist: false);
                    yield return null;
                    Require(Relighted.ComputeCurrentOutwardPadNorm() < 0.001f,
                        "Wave 4 outward pad must deactivate on 2D video when feather-3D link is enabled");
                    if (!player.UsingMeshVideoOutput && mgr.ScreenHolePunchingActive)
                        Require(mgr.ScreenHoleFeatherNorm < 0.0005f && mgr.ScreenHoleOutwardPadNorm < 0.001f,
                            "Wave 4 ScreenHole must switch to clean corner (zero feather/outward) on 2D video when linked to 3D");
                }
                Relighted.SetFeatherLink3D(savedLink3D, persist: false);
                Relighted.SetOutwardFeatherMode(savedOutward, persist: false);
                yield return null;
            }
            Relighted.SetImmersiveRelightMode(savedRelight, persist: false);
            Relighted.SetExternalIntensity(savedIntensity);

            // 3c. Cycle through all remaining 4 migrated environments verifying transition, layer isolation,
            // render-queue safety, reverb linkage, and brightness/relight runtime atmosphere response.
            var verifiedIds = new List<string> { "crystal-grotto" };
            string[] extraEnvIds = { "cloud-sea", "obsidian-lake", "mist-meadow-wheat", "mist-meadow" };
            bool capturedDissolve = false;
            Require(!mgr.CodeRainEnabled, "The default transition should be natural");
            foreach (string envId in extraEnvIds)
            {
                if (!dock.IsPopupOpen)
                {
                    dock.OnDotClicked();
                    yield return Until($"Wave 4 picker reopened for {envId}", () => dock.IsPopupOpen, 4);
                }
                var cardBtn = Named(dock.Popup.Front, "EnvCard_" + envId);
                Require(cardBtn != null, $"Wave 4 EnvCard_{envId} button missing in picker bubble");
                Click(cardBtn);
                if (envId == "obsidian-lake")
                {
                    yield return Until("Wave 4 reflection arrives", () =>
                        mgr.IsTransitioningInStage(0) && mgr.TransitionProgress >= 0.14f, 4);
                    float beforeSky = CaptureMainEnvironmentView("Wave4_Lake_Reflection");
                    yield return Until("Wave 4 changing sky", () =>
                        mgr.IsTransitioningInStage(1) && mgr.TransitionProgress >= 0.42f, 4);
                    CaptureMainEnvironmentView("Wave4_Lake_Horizon");
                    yield return Until("Wave 4 aurora revealed", () =>
                        mgr.IsTransitioningInStage(2) && mgr.TransitionProgress >= 0.72f, 4);
                    float afterSky = CaptureMainEnvironmentView("Wave4_Lake_Aurora");
                    Require(Mathf.Abs(beforeSky - afterSky) > .01f, "Cloud and aurora captures have the same sky");
                    capturedDissolve = true;
                }
                yield return Until($"Wave 4 transition into {envId} finished", () =>
                    !mgr.IsTransitioning && VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible &&
                    mgr.ActiveDescriptor != null && mgr.ActiveDescriptor.id == envId, 8);
                yield return null;
                yield return null;

                var inst = mgr.ActiveEnvironmentInstance;
                Require(inst != null && inst.activeInHierarchy, $"Wave 4 {envId} instance missing after switch");
                foreach (var tr in inst.GetComponentsInChildren<Transform>(true))
                    Require(tr.gameObject.layer == VirtualEnvironmentManager.EnvironmentRenderLayer,
                        $"Wave 4 {envId} node '{tr.name}' not on layer {VirtualEnvironmentManager.EnvironmentRenderLayer}");
                foreach (var rend in inst.GetComponentsInChildren<Renderer>(true))
                    foreach (var mat in rend.sharedMaterials)
                        if (mat) maxEnvQueue = Mathf.Max(maxEnvQueue, mat.renderQueue);
                Require(maxEnvQueue < VirtualEnvironmentAdapter.ForbiddenQueueThreshold,
                    $"Wave 4 {envId} material exceeded safe renderQueue (<2850): max={maxEnvQueue}");

                var envReverb = SpatialAudioBridge.ActiveEnvironmentReverb;
                Require(envReverb.HasValue && envReverb.Value.Name == mgr.ActiveDescriptor.reverbName,
                    $"Wave 4 {envId} reverb mismatch: got '{(envReverb.HasValue ? envReverb.Value.Name : "none")}'");

                // Quick brightness/relight linkage probe per environment controller.
                Relighted.SetImmersiveRelightMode(false, persist: false);
                Relighted.SetExternalIntensity(0.90f);
                yield return null;
                float brightMetric = ReadEnvAtmosphereMetric(envId, inst);
                Relighted.SetExternalIntensity(0.15f);
                Relighted.SetImmersiveRelightMode(true, persist: false);
                yield return null;
                yield return null;
                float dimMetric = ReadEnvAtmosphereMetric(envId, inst);
                Require(dimMetric < brightMetric * 0.80f,
                    $"Wave 4 {envId} failed brightness/relight response (bright={brightMetric:F3}, dim={dimMetric:F3})");
                Require(!Relighted.HasActiveRoomRelightMesh, $"Wave 4 {envId} must keep MRUK room mesh inactive");

                verifiedIds.Add(envId);
            }
            Relighted.SetImmersiveRelightMode(savedRelight, persist: false);
            Relighted.SetExternalIntensity(savedIntensity);

            // Retarget while the old implementation used to lose the new callback.
            if (!dock.IsPopupOpen) dock.OnDotClicked();
            var codeRain = Named(dock.Popup.Front, "EnvCodeRainToggle");
            Click(codeRain);
            Require(mgr.CodeRainEnabled, "Code rain opt-in failed");
            Click(Named(dock.Popup.Front, "EnvCard_cloud-sea"));
            yield return Until("Wave 4 code rain", () => mgr.IsTransitioningInStage(1), 5);
            CaptureMainEnvironmentView("Wave4_CodeRain", codeRain: true);
            mgr.SelectEnvironment("crystal-grotto", persist: false);
            mgr.SelectEnvironment("obsidian-lake", persist: false);
            yield return Until("Wave 4 latest selection wins", () =>
                !mgr.IsTransitioning && mgr.ActiveDescriptor.id == "obsidian-lake" &&
                mgr.TargetDescriptor == mgr.ActiveDescriptor, 6);
            if (!dock.IsPopupOpen) dock.OnDotClicked();
            Click(codeRain);
            Require(!mgr.CodeRainEnabled, "Code rain opt-out failed");
            var lake = mgr.ActiveEnvironmentInstance;
            mgr.SelectEnvironment("passthrough", persist: false);
            yield return Until("Wave 4 partially revealed MR exit", () => mgr.TransitionProgress > .48f, 4);
            float exitProgress = mgr.TransitionProgress;
            mgr.SelectEnvironment("obsidian-lake", persist: false);
            yield return Until("Wave 4 retracting MR mask", () =>
                mgr.TransitionProgress > 0f && mgr.TransitionProgress < exitProgress, 3);
            yield return Until("Wave 4 cancelled exit", () => !mgr.IsTransitioning, 4);
            Require(lake && lake == mgr.ActiveEnvironmentInstance, "Cancelling the MR exit replaced the live environment");
            if (passthrough) yield return Until("Wave 4 cancelled exit hides real room", () => passthrough.hidden, 3);

            // Re-capture active envInstance reference for pano hide/restore check below.
            envInst = mgr.ActiveEnvironmentInstance;

            // 4. Verify VR180/360 pano auto-hide and automatic restore on exit.
            player.IsPanoMode.Value = true;
            yield return Until("Wave 4 virtual environment hidden during pano", () =>
                mgr.IsHiddenForPano && !VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible && !envInst.activeSelf, 4);
            player.IsPanoMode.Value = false;
            yield return Until("Wave 4 virtual environment restored after pano", () =>
                !mgr.IsHiddenForPano && VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible && envInst.activeSelf, 4);

            // 5. Re-open bubble (it closed automatically upon entering pano) & switch back to passthrough.
            Require(!dock.IsPopupOpen, "Wave 4 picker bubble should auto-close when entering pano");
            dock.OnDotClicked();
            yield return Until("Wave 4 picker bubble reopened after pano", () => dock.IsPopupOpen, 4);
            var ptBtn = Named(dock.Popup.Front, "EnvCard_passthrough");
            Require(ptBtn != null, "Wave 4 EnvCard_passthrough button missing");
            Click(ptBtn);
            yield return Until("Wave 4 return to passthrough started", () =>
                mgr.TransitionProgress > 0f, 4);
            if (passthrough) Require(!passthrough.hidden, "Real surroundings must be visible during the return");
            yield return Until("Wave 4 returned to passthrough", () =>
                !mgr.IsTransitioning && !VirtualEnvironmentManager.IsVirtualEnvironmentSelected &&
                mgr.ActiveEnvironmentInstance == null, 8);
            yield return null;
            Require(!SpatialAudioBridge.ActiveEnvironmentReverb.HasValue, "Wave 4 reverb not cleared after returning to passthrough");
            if (passthrough) Require(!passthrough.hidden, "Wave 4 passthrough layer not restored after exit");
            if (ovrMgr) Require(ovrMgr.shouldBoundaryVisibilityBeSuppressed, "Wave 4 boundary suppression not restored in passthrough");
            Require(!dock.IsPopupOpen, "Wave 4 picker should dismiss after returning to passthrough");
            dock.OnDotClicked();
            Require(dock.ClosePopup(), "Wave 4 picker bubble should close cleanly");

            // Both scenes use a free screen. Exercise the real picker and the mixed
            // transition in both directions without assuming that a room is scanned.
            foreach (var id in new[] { PelagicAdapter.WindowId, PelagicAdapter.GalleryId, PelagicAdapter.WindowId })
            {
                if (!dock.IsPopupOpen) dock.OnDotClicked();
                yield return Until("Ocean picker opened", () => dock.IsPopupOpen, 4);
                Click(Named(dock.Popup.Front, "EnvCard_" + id));
                yield return Until("Ocean environment ready " + id, () =>
                    !mgr.IsTransitioning && mgr.ActiveDescriptor.id == id, 8);
                yield return null;
                bool windows = id == PelagicAdapter.WindowId;
                var sea = mgr.ActiveAdapter as PelagicAdapter;
                Require(sea && sea.gallery.gameObject.activeSelf && !sea.WindowsVisible &&
                    !mgr.IsTargetFixedVenue && !FixedVenueAdapter.IsSeated, "Incorrect ocean room or screen binding");
                if (passthrough) Require(passthrough.hidden, "No-room dome left passthrough active");
                if (windows)
                {
                    var portals = sea.PreviewWindows;
                    Require(portals != null && portals.Openings == 0, "Fabricated an aperture without a scan");
                    yield return Until("Dome glass ready", () =>
                        VirtualEnvironmentManager.TryGetEnvironmentGlassFeed(out _,out _,out _), 4);
                    portals.Begin();
                    portals.Opening(Matrix4x4.TRS(new Vector3(0,1.52f,2.45f),Quaternion.Euler(0,180,0),Vector3.one),
                        new Rect(-1.92f,-.88f,3.84f,1.95f));
                    portals.Finish();
                    yield return Until("Scan enables passthrough", () =>
                        sea.WindowsVisible && !sea.gallery.gameObject.activeSelf && (!passthrough || !passthrough.hidden), 4);
                    yield return null;
                    Require(!VirtualEnvironmentManager.TryGetEnvironmentGlassFeed(out _,out _,out _),
                        "Mixed room must not sample a black virtual backdrop");
                    Require(sea.transform.Find("Ocean windows/Apertures").GetComponent<MeshFilter>().sharedMesh.vertexCount > 0,
                        "Scanned wall did not produce an aperture");
                    // Regression guard: MR room-window mode (pelagic-mr) must preserve flat underlay feathering
                    // and portal-masked GlowingMesh so passthrough walls retain original & outward feathering.
                    Require(!MyVulkanSurfacePlugin.ComputeFlatUnderlayUsesOpaqueMask(false, true, true) &&
                        MyVulkanSurfacePlugin.ComputeFlatUnderlayUsesOpaqueMask(false, true, false) &&
                        MyVulkanSurfacePlugin.ComputeFlatUnderlayUsesOpaqueMask(true, true, true) &&
                        LightController.ShouldEnableGlowingMesh(true, true, true) &&
                        !LightController.ShouldEnableGlowingMesh(true, false, true) &&
                        !LightController.ShouldEnableGlowingMesh(true, true, false),
                        "MR room-window underlay/glow feathering gates broken");
                    var mrGlowMat = Relighted.GetSptialVideoGlowingMaterial();
                    Require(mrGlowMat && mrGlowMat.renderQueue == 2885 &&
                        Mathf.Approximately(mrGlowMat.GetFloat("_GlowSrcBlend"), (float)UnityEngine.Rendering.BlendMode.OneMinusDstAlpha) &&
                        Mathf.Approximately(mrGlowMat.GetFloat("_GlowDstBlend"), (float)UnityEngine.Rendering.BlendMode.One) &&
                        Mathf.Approximately(mrGlowMat.GetFloat("_GlowZWrite"), 0f) &&
                        Mathf.Approximately(mrGlowMat.GetFloat("_PortalMask"), 64f) &&
                        Mathf.Approximately(mrGlowMat.GetFloat("_PortalComp"), (float)UnityEngine.Rendering.CompareFunction.NotEqual),
                        $"MR room-window GlowingMesh material state mismatch (queue={mrGlowMat?.renderQueue})");
                    // First pass loses the room, second pass keeps its window across a panorama.
                    if (!verifiedIds.Contains(id))
                    {
                        portals.Begin();
                        portals.Finish();
                        yield return Until("Lost room restores dome", () =>
                            !sea.WindowsVisible && sea.gallery.gameObject.activeSelf && (!passthrough || passthrough.hidden) &&
                            VirtualEnvironmentManager.TryGetEnvironmentGlassFeed(out _,out _,out _), 4);
                        yield return null;
                        Require(mrGlowMat && mrGlowMat.renderQueue == 2000 &&
                            Mathf.Approximately(mrGlowMat.GetFloat("_GlowSrcBlend"), (float)UnityEngine.Rendering.BlendMode.One) &&
                            Mathf.Approximately(mrGlowMat.GetFloat("_GlowDstBlend"), (float)UnityEngine.Rendering.BlendMode.Zero) &&
                            Mathf.Approximately(mrGlowMat.GetFloat("_GlowZWrite"), 1f) &&
                            Mathf.Approximately(mrGlowMat.GetFloat("_PortalMask"), 0f) &&
                            Mathf.Approximately(mrGlowMat.GetFloat("_PortalComp"), (float)UnityEngine.Rendering.CompareFunction.Always),
                            $"Restored full dome did not reset GlowingMesh material state (queue={mrGlowMat?.renderQueue})");
                    }
                }
                var pos = sea.whale.localPosition;
                yield return null;
                yield return null;
                Require((sea.whale.localPosition-pos).sqrMagnitude>0, "Frozen whale");
                if (!verifiedIds.Contains(id)) verifiedIds.Add(id);
            }
            player.IsPanoMode.Value = true;
            yield return Until("Ocean hidden for panorama", () => mgr.IsHiddenForPano &&
                !mgr.ActiveEnvironmentInstance.activeSelf && (!passthrough || passthrough.hidden), 4);
            player.IsPanoMode.Value = false;
            yield return Until("Ocean windows restored", () => !mgr.IsHiddenForPano &&
                mgr.ActiveEnvironmentInstance.activeSelf && (!passthrough || !passthrough.hidden), 4);
            // The open wall has no outgoing cubemap. Its passthrough and stencil must
            // be released while the concert backdrop and its idle screen come up.
            mgr.SelectEnvironment("starsea", persist:false);
            yield return Until("Window to concert", () => !mgr.IsTransitioning && mgr.ActiveDescriptor.id=="starsea" &&
                (!passthrough || passthrough.hidden), 9);
            var concert = mgr.ActiveAdapter as FixedVenueAdapter;
            var idle = new MaterialPropertyBlock();
            Require(concert && !concert.panel.enabled && !FixedVenueAdapter.IsSeated &&
                mgr.LastFreeScreenEnvironmentId==PelagicAdapter.WindowId, "Incorrect idle concert binding after MR");
            concert.room.GetPropertyBlock(idle);
            Require(idle.GetFloat("_BroadcastLive")==0 && !Relighted.HasActiveRoomRelightMesh,
                "Idle concert covered by a stale film or room relight");
            mgr.ReturnToFreeScreen(persist:false);
            yield return Until("Concert back to room windows", () => !mgr.IsTransitioning &&
                mgr.ActiveDescriptor.id==PelagicAdapter.WindowId && mgr.ActiveAdapter is PelagicAdapter, 9);
            mgr.ReturnToPassthrough(immediate:true, persist:false);
            Require(!mgr.ActiveEnvironmentInstance && !mgr.ActiveAdapter, "Ocean did not release its windows");

            checks["wave4VirtualEnvironments"] = new
            {
                catalogCount = mgr.Entries.Count,
                verifiedEnvironments = verifiedIds.ToArray(),
                dockNonOverlapping = true,
                animatedTransitions = true,
                environmentDissolve = capturedDissolve,
                retargetDuringCodeRain = true,
                maxEnvRenderQueue = maxEnvQueue,
                glassCaptureVersion = glassVer,
                frostedEnvSampling = true,
                reverbLinked = true,
                panoAutoHideRestore = true,
                cleanUnloadToPassthrough = true
            };
        }

        static float CaptureMainEnvironmentView(string captureName, bool codeRain = false)
        {
            var cam = Camera.main;
            Require(cam, "Wave 4 main camera unavailable");
            var dome = VirtualEnvironmentManager.Instance.transform.Find("EnvironmentTransitionDome").GetComponent<MeshRenderer>();
            Require(dome && dome.enabled && dome.gameObject.activeInHierarchy, "Wave 4 transition dome missing");
            var mat = dome.sharedMaterial;
            Require(mat && mat.shader.isSupported && mat.IsKeywordEnabled("ABP_CODE_RAIN") == codeRain,
                "Wave 4 transition shader mode mismatch");
            var outgoing = mat.GetTexture("_SourceCube") as RenderTexture;
            Require(outgoing && outgoing.IsCreated(), "Wave 4 outgoing environment missing");
            const int w = 960, h = 540;
            var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            rt.Create();
            var prevTarget = cam.targetTexture;
            var prevMask = cam.cullingMask;
            int domeLayer = dome.gameObject.layer;
            var prevActive = RenderTexture.active;
            try
            {
                // Layer zero also contains the editor's emulated UI. Isolate the dome
                // and scenery for this synchronous capture and restore before yielding.
                dome.gameObject.layer = VirtualEnvironmentManager.EnvironmentRenderLayer;
                cam.cullingMask = 1 << VirtualEnvironmentManager.EnvironmentRenderLayer;
                cam.targetTexture = rt;
                cam.Render();
                float sky = 0f;
                Color32[] withCode = null;
                SaveCatalogCapture(rt, captureName, pixels =>
                {
                    if (codeRain) withCode = pixels.GetPixels32();
                    for (int j = 0; j < 16; j++)
                        sky += pixels.GetPixelBilinear((j + .5f)/16f, .80f).grayscale / 16f;
                });
                Require(sky > .001f, captureName + " rendered a black sky");
                if (codeRain)
                {
                    // Compare both shader variants without advancing simulation time.
                    mat.DisableKeyword("ABP_CODE_RAIN");
                    cam.Render();
                    var skyOnly = new Texture2D(w, h/2, TextureFormat.RGBA32, false);
                    try
                    {
                        RenderTexture.active = rt;
                        skyOnly.ReadPixels(new Rect(0, h/2, w, h/2), 0, 0);
                        var withoutCode = skyOnly.GetPixels32();
                        int greenPixels = 0;
                        for (int k = 0; k < withoutCode.Length; k++)
                        {
                            var on = withCode[k + w*h/2];
                            var off = withoutCode[k];
                            if (on.g - off.g > 8 && on.g - off.g > on.r - off.r + 4) greenPixels++;
                        }
                        Require(greenPixels > 100, $"Code rain did not render in the sky ({greenPixels} pixels)");
                    }
                    finally { UnityEngine.Object.DestroyImmediate(skyOnly); }
                }
                return sky;
            }
            finally
            {
                if (codeRain) mat.EnableKeyword("ABP_CODE_RAIN");
                dome.gameObject.layer = domeLayer;
                RenderTexture.active = prevActive;
                cam.targetTexture = prevTarget;
                cam.cullingMask = prevMask;
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
            }
        }

        static float ReadEnvAtmosphereMetric(string envId, GameObject inst)
        {
            switch (envId)
            {
                case "cloud-sea":
                    var cs = inst.GetComponentInChildren<CloudSea.CloudSky>(true);
                    Require(cs != null, "CloudSky missing on cloud-sea instance");
                    return cs.EffectiveSkyExposure;
                case "obsidian-lake":
                    var ol = inst.GetComponentInChildren<ObsidianLake.LakeSky>(true);
                    Require(ol != null, "LakeSky missing on obsidian-lake instance");
                    return ol.EffectiveAuroraBrightness;
                case "mist-meadow-wheat":
                    var mw = inst.GetComponentInChildren<MistMeadowWheat.WheatMeadowController>(true);
                    Require(mw != null, "WheatMeadowController missing on mist-meadow-wheat instance");
                    return mw.EffectiveExposure;
                case "mist-meadow":
                    var mm = inst.GetComponentInChildren<MistMeadow.MeadowFogSettings>(true);
                    Require(mm != null, "MeadowFogSettings missing on mist-meadow instance");
                    return mm.EffectiveExposure;
                default:
                    throw new Exception("Unhandled envId: " + envId);
            }
        }

        static object VerifyUnityGpuOnDeviceStereo(MyVulkanSurfacePlugin player, OnDeviceDepthController depthCtrl)
        {
            var baseMat = Relighted.GetSpaitalVideoMaterial();
            Require(baseMat != null && baseMat.shader != null, "SpatialVideo material missing for Wave 3 GPU stereo check");

            // A. Save live video depth map & Unity GPU L/R anaglyph
            Texture liveRgb = depthCtrl.ActiveSyncedRgbTexture != null ? (Texture)depthCtrl.ActiveSyncedRgbTexture : player.VideoTexture;
            if (liveRgb != null && depthCtrl.ActiveDepthTexture != null)
            {
                SaveCatalogCapture(depthCtrl.ActiveDepthTexture, "Wave3_LiveDepth");
                var liveMat = new Material(baseMat);
                try
                {
                    liveMat.SetTexture("_MainTex", liveRgb);
                    liveMat.SetTexture("_DepthTex", depthCtrl.ActiveDepthTexture);
                    liveMat.SetFloat("_StereoLayout", 0f);
                    liveMat.SetFloat("_OnDevice3D", 1f);
                    liveMat.SetFloat("_DepthStrength", OnDeviceDepthController.DefaultStereoStrength);
                    liveMat.SetFloat("_DepthConvergence", OnDeviceDepthController.DefaultConvergence);
                    liveMat.SetFloat("_DepthMix", 1f);
                    liveMat.SetFloat("_CornerRNorm", 0f);
                    liveMat.SetFloat("_FeatherWidth", 0f);
                    liveMat.SetFloat("_ResolutionPaywallAlpha", 1f);
                    var liveL = BlitEyePixels(liveRgb, liveMat, 512, 288, 0f);
                    var liveR = BlitEyePixels(liveRgb, liveMat, 512, 288, 1f);
                    SaveStereoAnaglyphComposite(liveL, liveR, 512, 288, "Wave3_LiveStereoAnaglyph");
                }
                finally { UnityEngine.Object.Destroy(liveMat); }
            }

            // B. Deterministic synthetic foreground/background test through the exact runtime shader
            const int W = 512, H = 288;
            var synthRgb = new Texture2D(W, H, TextureFormat.RGBA32, false, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            var synthDepth = new Texture2D(256, 256, TextureFormat.RGBA32, false, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            var mat = new Material(baseMat);
            try
            {
                var rgbPx = new Color[W * H];
                for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    bool fg = x >= 200 && x < 312 && y >= 56 && y < 232;
                    bool bgStripe = x >= 410 && x < 426 && y >= 40 && y < 248;
                    if (fg) rgbPx[y * W + x] = new Color(0.95f, 0.18f, 0.10f, 1f);
                    else if (bgStripe) rgbPx[y * W + x] = new Color(0.10f, 0.92f, 0.16f, 1f);
                    else rgbPx[y * W + x] = new Color(0.08f, 0.12f, 0.22f, 1f);
                }
                synthRgb.SetPixels(rgbPx);
                synthRgb.Apply(false, false);

                var dPx = new Color[256 * 256];
                for (int y = 0; y < 256; y++)
                for (int x = 0; x < 256; x++)
                {
                    float u = (x + 0.5f) / 256f;
                    float v = (y + 0.5f) / 256f;
                    bool fg = u >= (200f / W) && u < (312f / W) && v >= (56f / H) && v < (232f / H);
                    float d = fg ? 0.92f : 0.20f;
                    dPx[y * 256 + x] = new Color(d, d, d, 1f);
                }
                synthDepth.SetPixels(dPx);
                synthDepth.Apply(false, false);

                mat.SetTexture("_MainTex", synthRgb);
                mat.SetTexture("_DepthTex", synthDepth);
                mat.SetFloat("_SourceIsGamma", 0f);
                mat.SetFloat("_StereoLayout", 0f);
                mat.SetFloat("_OnDevice3D", 1f);
                mat.SetFloat("_DepthStrength", 0.024f);
                mat.SetFloat("_DepthConvergence", 0.58f);
                mat.SetFloat("_DepthMix", 1f);
                mat.SetVector("_VideoToneGain", Vector4.one);
                mat.SetVector("_VideoToneOffset", Vector4.zero);
                mat.SetFloat("_ResolutionPaywallAlpha", 1f);
                mat.SetFloat("_CornerRNorm", 0f);
                mat.SetFloat("_FeatherWidth", 0f);

                Color[] left = BlitEyePixels(synthRgb, mat, W, H, 0f);
                Color[] right = BlitEyePixels(synthRgb, mat, W, H, 1f);
                SaveStereoAnaglyphComposite(left, right, W, H, "Wave3_UnityGpuStereo_Check");

                (float cx, float cy, int count) Centroid(Color[] img, Func<Color, bool> mask)
                {
                    double sx = 0, sy = 0; int n = 0;
                    for (int y = 0; y < H; y++)
                    for (int x = 0; x < W; x++)
                    {
                        if (!mask(img[y * W + x])) continue;
                        sx += x; sy += y; n++;
                    }
                    return n > 0 ? ((float)(sx / n), (float)(sy / n), n) : (0f, 0f, 0);
                }

                bool IsFg(Color c) => c.r > 0.65f && c.g < 0.35f;
                bool IsBgStripe(Color c) => c.g > 0.65f && c.r < 0.35f;

                var fgL = Centroid(left, IsFg);
                var fgR = Centroid(right, IsFg);
                var bgL = Centroid(left, IsBgStripe);
                var bgR = Centroid(right, IsBgStripe);

                float fgDispPx = fgL.cx - fgR.cx;
                float bgDispPx = bgL.cx - bgR.cx;
                float vertDispPx = Mathf.Abs(fgL.cy - fgR.cy);

                // Measure foreground bleed in disoccluded strip (x=200 in Left eye where fg shifted right by ~2.1 px)
                int disoccChecked = 0, disoccBleed = 0;
                for (int y = 76; y < 212; y++)
                {
                    disoccChecked++;
                    if (left[y * W + 200].r > 0.45f) disoccBleed++;
                }
                float bleedRate = disoccChecked > 0 ? (float)disoccBleed / disoccChecked : 0f;

                Require(fgL.count > 12000 && fgR.count > 12000, $"Wave 3 GPU stereo lost foreground pixels (L={fgL.count}, R={fgR.count})");
                Require(fgDispPx > 2.5f && fgDispPx < 6.5f, $"Wave 3 GPU foreground disparity out of expected crossed range: {fgDispPx:F2}px (L={fgL.cx:F2}, R={fgR.cx:F2})");
                Require(bgDispPx < -2.5f && bgDispPx > -7.0f, $"Wave 3 GPU background disparity out of expected uncrossed range: {bgDispPx:F2}px (L={bgL.cx:F2}, R={bgR.cx:F2})");
                Require(vertDispPx < 0.25f, $"Wave 3 GPU stereo vertical disparity detected: {vertDispPx:F3}px");
                Require(bleedRate < 0.15f, $"Wave 3 GPU stereo foreground rubber-sheet bleed detected in disoccluded strip: {bleedRate:P1}");

                // C. Regression: curved high-contrast silhouette conditioned through ABPlayerOnDeviceDepthPost
                //    through the actual photo shader (Unlit/SpatialVideo) must satisfy the horizontal slope
                //    bound, produce zero green holes/sawtooth on both aligned and inset depth silhouettes,
                //    and preserve both positive foreground and negative background stereo disparity.
                var photoShader = Shader.Find("Unlit/SpatialVideo");
                Require(photoShader != null, "Missing Unlit/SpatialVideo shader for photo tearing regression");
                var photoBaseMat = new Material(photoShader);
                try
                {
                    foreach (bool portrait in new[] { false, true })
                    foreach (float depthRadius in new[] { 1.00f, 0.95f })
                        VerifyConditionedSilhouetteZeroTearing(photoBaseMat, portrait, depthRadius);
                }
                finally { UnityEngine.Object.Destroy(photoBaseMat); }

                return new
                {
                    shader = baseMat.shader.name,
                    fgDisparityPx = Math.Round(fgDispPx, 3),
                    bgDisparityPx = Math.Round(bgDispPx, 3),
                    verticalDisparityPx = Math.Round(vertDispPx, 4),
                    disoccBleedRate = Math.Round(bleedRate, 4)
                };
            }
            finally
            {
                UnityEngine.Object.Destroy(mat);
                UnityEngine.Object.Destroy(synthRgb);
                UnityEngine.Object.Destroy(synthDepth);
            }
        }

        static void VerifyConditionedSilhouetteZeroTearing(Material baseMat, bool isPortrait, float depthRadius)
        {
            int W = isPortrait ? 320 : 512;
            int H = isPortrait ? 512 : 320;
            int DW = isPortrait ? OnDeviceDepthController.PortraitWidth : OnDeviceDepthController.LandscapeWidth;
            int DH = isPortrait ? OnDeviceDepthController.PortraitHeight : OnDeviceDepthController.LandscapeHeight;
            var postShader = Resources.Load<Shader>("Shaders/ABPlayerOnDeviceDepthPost");
            Require(postShader != null, "Missing Shaders/ABPlayerOnDeviceDepthPost for tearing regression");
            var postMat = new Material(postShader);
            var rgbTex = new Texture2D(W, H, TextureFormat.RGBA32, false, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            var rawDepthTex = new Texture2D(DW, DH, TextureFormat.RGBA32, false, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            var depthReadTex = new Texture2D(DW, DH, TextureFormat.RGBA32, false, true);
            var depthFmt = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RHalf) ? RenderTextureFormat.RHalf : RenderTextureFormat.ARGBHalf;
            var dilatedRt = new RenderTexture(DW, DH, 0, depthFmt, RenderTextureReadWrite.Linear) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var blurTmpRt = new RenderTexture(DW, DH, 0, depthFmt, RenderTextureReadWrite.Linear) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var outRt = new RenderTexture(DW, DH, 0, depthFmt, RenderTextureReadWrite.Linear) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var depthReadRt = new RenderTexture(DW, DH, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var mat = new Material(baseMat);
            var prevActive = RenderTexture.active;
            try
            {
                dilatedRt.Create();
                blurTmpRt.Create();
                outRt.Create();
                depthReadRt.Create();

                float cx = 0.5f, cy = 0.5f;
                float rx = isPortrait ? 0.26f : 0.16f;
                float ry = isPortrait ? 0.16f : 0.26f;
                var rgbPx = new Color[W * H];
                for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    float u = (x + 0.5f) / W, v = (y + 0.5f) / H;
                    float dx = (u - cx) / rx, dy = (v - cy) / ry;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    float fg = Mathf.Clamp01((1f - dist) * 28f + 0.5f);
                    bool bgBar = u >= 0.09f && u <= 0.13f && v >= 0.35f && v <= 0.65f;
                    Color bg = bgBar ? new Color(0.92f, 0.10f, 0.90f, 1f) : new Color(0.45f, 0.56f, 0.22f, 1f);
                    bool visor = Mathf.Abs(dx) < 0.35f && Mathf.Abs(dy) < 0.35f;
                    Color head = visor ? new Color(0.06f, 0.08f, 0.10f, 1f) : new Color(0.95f, 0.96f, 0.97f, 1f);
                    rgbPx[y * W + x] = Color.Lerp(bg, head, fg);
                }
                rgbTex.SetPixels(rgbPx);
                rgbTex.Apply(false, false);

                float r2 = depthRadius * depthRadius;
                var dPx = new Color[DW * DH];
                for (int y = 0; y < DH; y++)
                for (int x = 0; x < DW; x++)
                {
                    float u = (x + 0.5f) / DW, v = (y + 0.5f) / DH;
                    float dx = (u - cx) / rx, dy = (v - cy) / ry;
                    float d = (dx * dx + dy * dy <= r2) ? 0.95f : 0.05f;
                    dPx[y * DW + x] = new Color(d, d, d, 1f);
                }
                rawDepthTex.SetPixels(dPx);
                rawDepthTex.Apply(false, false);

                OnDeviceDepthController.ConditionDepthForDisplay(
                    postMat, rawDepthTex, dilatedRt, blurTmpRt, outRt, isPortrait, OnDeviceDepthController.DefaultConvergence);

                // 1. Direct horizontal depth-slope bound on conditioned GPU output (ensures stretch < 1.80 < 1.85 at MaxStereoStrength).
                Graphics.Blit(outRt, depthReadRt);
                RenderTexture.active = depthReadRt;
                depthReadTex.ReadPixels(new Rect(0, 0, DW, DH), 0, 0);
                depthReadTex.Apply(false, false);
                RenderTexture.active = prevActive;
                Color[] condDepth = depthReadTex.GetPixels();
                float maxAbsDx = 0f;
                for (int y = 0; y < DH; y++)
                for (int x = 1; x < DW; x++)
                {
                    float diff = Mathf.Abs(condDepth[y * DW + x].r - condDepth[y * DW + x - 1].r);
                    if (diff > maxAbsDx) maxAbsDx = diff;
                }
                float maxStretchExcess = 0.5f * OnDeviceDepthController.MaxStereoStrength * DW * maxAbsDx;
                Require(maxStretchExcess < 0.80f,
                    $"Conditioned depth slope exceeded safe stretch margin (portrait={isPortrait}, r={depthRadius:F2}, maxAbsDx={maxAbsDx:F4}, excess={maxStretchExcess:F3})");

                mat.SetTexture("_MainTex", rgbTex);
                mat.SetTexture("_DepthTex", outRt);
                mat.SetFloat("_SourceIsGamma", 0f);
                mat.SetFloat("_StereoLayout", 0f);
                mat.SetFloat("_OnDevice3D", 1f);
                mat.SetFloat("_DepthStrength", OnDeviceDepthController.MaxStereoStrength);
                mat.SetFloat("_DepthConvergence", OnDeviceDepthController.DefaultConvergence);
                mat.SetFloat("_DepthMix", 1f);
                mat.SetVector("_VideoToneGain", Vector4.one);
                mat.SetVector("_VideoToneOffset", Vector4.zero);
                mat.SetFloat("_ResolutionPaywallAlpha", 1f);
                mat.SetFloat("_CornerRNorm", 0f);
                mat.SetFloat("_FeatherWidth", 0f);

                Color[] left = BlitEyePixels(rgbTex, mat, W, H, 0f);
                Color[] right = BlitEyePixels(rgbTex, mat, W, H, 1f);

                // 2. Check upper-left contour (Left eye disocclusion side) and upper-right contour (Right eye)
                //    for both interior green holes and scanline sawtooth steps.
                int yStart = Mathf.RoundToInt((cy + 0.20f * ry) * H);
                int yEnd = Mathf.RoundToInt((cy + 0.80f * ry) * H);
                int xMin = Mathf.Max(8, Mathf.RoundToInt((cx - 1.4f * rx) * W));
                int xMax = Mathf.Min(W - 8, Mathf.RoundToInt((cx + 1.4f * rx) * W));
                int xMid = W / 2;
                int prevLeftEdge = -1, maxLeftStep = 0, interiorHoles = 0;
                int prevRightEdge = -1, maxRightStep = 0;
                for (int y = yStart; y < yEnd; y++)
                {
                    int firstWhiteL = -1;
                    for (int x = xMin; x < xMid; x++)
                    {
                        Color c = left[y * W + x];
                        if (c.r > 0.78f && c.g > 0.78f && c.b > 0.78f)
                        {
                            if (firstWhiteL < 0) firstWhiteL = x;
                        }
                        else if (firstWhiteL >= 0 && x >= firstWhiteL + 2 && c.g > c.b + 0.15f)
                        {
                            interiorHoles++;
                        }
                    }
                    Require(firstWhiteL > 0, $"Conditioned curved silhouette missing foreground at row {y} (portrait={isPortrait}, r={depthRadius:F2})");
                    if (prevLeftEdge >= 0) maxLeftStep = Mathf.Max(maxLeftStep, Mathf.Abs(firstWhiteL - prevLeftEdge));
                    prevLeftEdge = firstWhiteL;

                    int lastWhiteR = -1;
                    for (int x = xMax; x > xMid; x--)
                    {
                        Color c = right[y * W + x];
                        if (c.r > 0.78f && c.g > 0.78f && c.b > 0.78f)
                        {
                            if (lastWhiteR < 0) lastWhiteR = x;
                        }
                        else if (lastWhiteR >= 0 && x <= lastWhiteR - 2 && c.g > c.b + 0.15f)
                        {
                            interiorHoles++;
                        }
                    }
                    Require(lastWhiteR > 0, $"Conditioned curved silhouette missing right-eye foreground at row {y} (portrait={isPortrait}, r={depthRadius:F2})");
                    if (prevRightEdge >= 0) maxRightStep = Mathf.Max(maxRightStep, Mathf.Abs(lastWhiteR - prevRightEdge));
                    prevRightEdge = lastWhiteR;
                }
                Require(interiorHoles == 0,
                    $"OnDeviceDepthPost silhouette tearing (portrait={isPortrait}, r={depthRadius:F2}): {interiorHoles} green background holes punched into foreground");
                Require(maxLeftStep <= 3 && maxRightStep <= 3,
                    $"OnDeviceDepthPost silhouette sawtooth jump exceeded 3px (portrait={isPortrait}, r={depthRadius:F2}, L={maxLeftStep}, R={maxRightStep})");

                // 3. Verify BOTH foreground positive (crossed) disparity AND background negative (uncrossed) disparity
                //    so a flat/constant depth map can never false-pass.
                double fgSumLx = 0, fgSumRx = 0, bgSumLx = 0, bgSumRx = 0;
                int fgCntL = 0, fgCntR = 0, bgCntL = 0, bgCntR = 0;
                int vy0 = Mathf.RoundToInt((cy - 0.5f * ry) * H), vy1 = Mathf.RoundToInt((cy + 0.5f * ry) * H);
                int vx0 = Mathf.RoundToInt((cx - 0.8f * rx) * W), vx1 = Mathf.RoundToInt((cx + 0.8f * rx) * W);
                for (int y = vy0; y < vy1; y++)
                for (int x = vx0; x < vx1; x++)
                {
                    Color cl = left[y * W + x];
                    if (cl.r < 0.08f && cl.g < 0.08f && cl.b < 0.08f) { fgSumLx += x; fgCntL++; }
                    Color cr = right[y * W + x];
                    if (cr.r < 0.08f && cr.g < 0.08f && cr.b < 0.08f) { fgSumRx += x; fgCntR++; }
                }
                int by0 = Mathf.RoundToInt(0.36f * H), by1 = Mathf.RoundToInt(0.64f * H);
                int bx0 = Mathf.RoundToInt(0.055f * W), bx1 = Mathf.RoundToInt(0.18f * W);
                for (int y = by0; y < by1; y++)
                for (int x = bx0; x < bx1; x++)
                {
                    Color cl = left[y * W + x];
                    if (cl.r > 0.65f && cl.b > 0.65f && cl.g < 0.25f) { bgSumLx += x; bgCntL++; }
                    Color cr = right[y * W + x];
                    if (cr.r > 0.65f && cr.b > 0.65f && cr.g < 0.25f) { bgSumRx += x; bgCntR++; }
                }
                float expectedFgDisp = OnDeviceDepthController.MaxStereoStrength * (0.95f - OnDeviceDepthController.DefaultConvergence) * W;
                float expectedBgDisp = OnDeviceDepthController.MaxStereoStrength * (0.05f - OnDeviceDepthController.DefaultConvergence) * W;
                float fgDispPx = (float)(fgSumLx / Mathf.Max(1, fgCntL) - fgSumRx / Mathf.Max(1, fgCntR));
                float bgDispPx = (float)(bgSumLx / Mathf.Max(1, bgCntL) - bgSumRx / Mathf.Max(1, bgCntR));
                Require(fgCntL > 100 && fgCntR > 100 && fgDispPx > expectedFgDisp * 0.75f,
                    $"Conditioned foreground interior lost stereo disparity (portrait={isPortrait}, r={depthRadius:F2}, got={fgDispPx:F2}px, expected~={expectedFgDisp:F2}px)");
                Require(bgCntL > 100 && bgCntR > 100 && bgDispPx < expectedBgDisp * 0.75f,
                    $"Conditioned background marker lost uncrossed disparity (portrait={isPortrait}, r={depthRadius:F2}, got={bgDispPx:F2}px, expected~={expectedBgDisp:F2}px)");
            }
            finally
            {
                RenderTexture.active = prevActive;
                UnityEngine.Object.Destroy(mat);
                UnityEngine.Object.Destroy(postMat);
                UnityEngine.Object.Destroy(rgbTex);
                UnityEngine.Object.Destroy(rawDepthTex);
                UnityEngine.Object.Destroy(depthReadTex);
                dilatedRt.Release(); UnityEngine.Object.Destroy(dilatedRt);
                blurTmpRt.Release(); UnityEngine.Object.Destroy(blurTmpRt);
                outRt.Release(); UnityEngine.Object.Destroy(outRt);
                depthReadRt.Release(); UnityEngine.Object.Destroy(depthReadRt);
            }
        }

        static Color[] BlitEyePixels(Texture src, Material mat, int width, int height, float eye)
        {
            mat.SetFloat("_StereoEyeOverride", eye);
            var rt = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var tex = new Texture2D(width, height, TextureFormat.RGBA32, false, true);
            var previous = RenderTexture.active;
            try
            {
                RenderTexture.active = rt;
                GL.Clear(true, true, Color.black);
                Graphics.Blit(src, rt, mat);
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                tex.Apply(false, false);
                return tex.GetPixels();
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
                UnityEngine.Object.Destroy(tex);
            }
        }

        static void SaveStereoAnaglyphComposite(Color[] left, Color[] right, int w, int h, string name)
        {
            var outTex = new Texture2D(w * 2, h, TextureFormat.RGB24, false, false);
            try
            {
                var px = new Color[w * 2 * h];
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    Color l = left[y * w + x];
                    Color r = right[y * w + x];
                    // Left half: Red-Cyan Anaglyph; Right half: 3x |L-R| disparity map
                    px[y * (w * 2) + x] = new Color(Mathf.LinearToGammaSpace(l.r), Mathf.LinearToGammaSpace(r.g), Mathf.LinearToGammaSpace(r.b), 1f);
                    px[y * (w * 2) + (w + x)] = new Color(
                        Mathf.Clamp01(Mathf.Abs(l.r - r.r) * 3f),
                        Mathf.Clamp01(Mathf.Abs(l.g - r.g) * 3f),
                        Mathf.Clamp01(Mathf.Abs(l.b - r.b) * 3f), 1f);
                }
                outTex.SetPixels(px);
                outTex.Apply(false, false);
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(StaticVerifierAndApkBuilder.VerificationDir, name + ".png"), outTex.EncodeToPNG());
            }
            finally { UnityEngine.Object.Destroy(outTex); }
        }
    }
}
#endif
