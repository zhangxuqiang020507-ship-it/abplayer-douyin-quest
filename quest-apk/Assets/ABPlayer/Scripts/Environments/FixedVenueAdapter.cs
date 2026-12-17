using ABPlayer.Interaction;
using UnityEngine;

namespace ABPlayer
{
    // The floating player still owns the decoder, material and user preferences.
    // Only the destination quad and the control layout belong to the seat.
    public sealed class FixedVenueAdapter : VirtualEnvironmentAdapter
    {
        public const float EyeHeight = 1.25f;
        public const float Width = 4.32f, Height = 2.43f, Distance = 4.05f, CenterY = 1.81f;
        // The window is at the viewer's table. Only the exterior and its display
        // are enlarged around the seated eye, preserving the centred field of view.
        public const float StreetScale = 2.65f;
        public static bool IsFixedVenueId(string id) =>
            id == "exhibit-07" || id == "table-08" || id == "on-air" || id == "rain-crossing" ||
            id == "lecture-301" || id == "starsea" || id == "emberlake";
        public static float ScreenScaleFor(string id) => id switch
        {
            "starsea" => 5f,
            "rain-crossing" => StreetScale,
            "emberlake" => 1.5f,
            _ => 1f
        };
        public static Vector3 ScreenCenterFor(string id)
        {
            if (id == "lecture-301") return new Vector3(0f, 2.17f, 4.56f);
            if (id == "starsea") return new Vector3(0f, 7.125f, 18.8f);
            float scale = ScreenScaleFor(id);
            return new Vector3(0f, EyeHeight + (CenterY - EyeHeight) * scale, Distance * scale);
        }
        public const float ControlsDistance = 1.02f;
        public const float ControlsScale = .68f * ControlsDistance / 1.32f;
        public MeshRenderer room;
        public MeshRenderer panel;
        public static FixedVenueAdapter Current { get; private set; }
        internal static event System.Action SeatChanged;
        internal bool SwitchingSeats { get; set; }
        internal float SteadyExposure { get; private set; }
        public static bool IsSeated => Current && Current.seated;
        internal static float ActiveScreenScale => IsSeated ? Current.screenScale : 1f;
        internal static bool ProtectUI => Current && !Current.paused && Current.isActiveAndEnabled;
        public static Transform Screen => IsSeated ? Current.panel.transform : null;

        static readonly int Lighting = Shader.PropertyToID("_VenueLighting");
        static readonly int BroadcastLive = Shader.PropertyToID("_BroadcastLive");
        static readonly int DepthTest = Shader.PropertyToID("_ScreenZTest");
        Material video;
        Material photoMaterial;
        float originalTest;
        float originalPhotoTest;
        bool hasPhotoTestBackup;
        MaterialPropertyBlock lighting;
        UIController ui;
        MyVulkanSurfacePlugin player;
        Transform parent;
        Renderer floating;
        FixedVenueControls controls;
        bool seated, seatedPhoto, paused, feed, photo, wasHidden, studio, concert, camp;
        bool MediaActive => feed || photo;
        Vector3 position, scale;
        Quaternion rotation;
        Transform[] handles;
        bool[] active;
        float level = 1f;
        float screenScale = 1f;
        Color tint = Color.black;

        public override void OnEnvironmentEnter(in EnvironmentEnterContext context)
        {
            Current = this;
            screenScale = ScreenScaleFor(context.Descriptor.id);
            studio = context.Descriptor.id == "on-air";
            concert = context.Descriptor.id == "starsea";
            camp = context.Descriptor.id == "emberlake";
            if (camp) tint = Color.black;
            lighting = new MaterialPropertyBlock();
            panel.gameObject.layer = 0;
            panel.enabled = false;
            var properties = new MaterialPropertyBlock();
            properties.SetFloat("_FixedVenue", 1f);
            panel.SetPropertyBlock(properties);
            player = MyVulkanSurfacePlugin.Instance;
            feed = PlayerApp.GetViewModel()?.CurrentView.Value?.IsFeedStream == true;
            photo = CatalogHomeView.Instance?.IsPhotoOpen == true;
            paused = player && player.IsPanoMode.Value;
            Bind();
        }

        public static void OnFeed(bool playingView)
        {
            if (!Current) return;
            Current.feed = playingView;
            Current.Bind();
        }

        public static void OnPhoto(bool photoOpen)
        {
            if (!Current) return;
            Current.photo = photoOpen;
            Current.Bind();
        }

        public static void SyncPhotoPresentation(Material mat, float aspect, bool visible)
        {
            if (!Current || !Current.seated || !Current.seatedPhoto) return;
            Current.BindPhotoMaterial(mat);
            Fit(aspect);
            if (Current.panel)
                Current.panel.enabled = visible && !VirtualEnvironmentManager.ScreenHiddenForTransition;
        }

        void BindPhotoMaterial(Material mat)
        {
            if (photoMaterial == mat)
            {
                if (panel && mat && panel.sharedMaterial != mat) panel.sharedMaterial = mat;
                return;
            }
            RestorePhotoMaterialTest();
            photoMaterial = mat;
            if (panel) panel.sharedMaterial = photoMaterial;
            if (photoMaterial && photoMaterial.HasProperty(DepthTest))
            {
                originalPhotoTest = photoMaterial.GetFloat(DepthTest);
                hasPhotoTestBackup = true;
                photoMaterial.SetFloat(DepthTest, (float)UnityEngine.Rendering.CompareFunction.Always);
            }
        }

        void RestorePhotoMaterialTest()
        {
            if (photoMaterial && hasPhotoTestBackup && photoMaterial.HasProperty(DepthTest))
                photoMaterial.SetFloat(DepthTest, originalPhotoTest);
            hasPhotoTestBackup = false;
            photoMaterial = null;
        }

        void Bind()
        {
            bool wantSeated = MediaActive && !paused;
            bool wantPhoto = photo && !feed;
            if (seated == wantSeated && (!seated || seatedPhoto == wantPhoto)) return;
            if (!wantSeated) { Release(); return; }
            if (seated && seatedPhoto != wantPhoto) Release();
            var scene = Relighted.Instance;
            ui = UIController.GetInstance();
            if (!player) player = MyVulkanSurfacePlugin.Instance;
            if (!scene || !scene.uIParentTransform || !scene.screenTransform || !ui || !player ||
                !ui.PositionControllerTransform) return;

            if (CommonData.IsPanelGrabActive) CommonData.CancelPanelInteraction();
            SizeController.CancelPendingReturn();
            CommonData.GetPositionController()?.CancelDistanceReturn();
            parent = scene.uIParentTransform;
            RememberPlacement();
            seatedPhoto = wantPhoto;
            if (seatedPhoto)
            {
                floating = null;
                var home = CatalogHomeView.Instance;
                home?.SetPhotoFloatingSuppressed(true);
                BindPhotoMaterial(home ? home.PhotoMaterial : null);
            }
            else
            {
                floating = scene.screenTransform.GetComponent<Renderer>();
                wasHidden = floating.forceRenderingOff;
                floating.forceRenderingOff = true;
                video = Relighted.GetSpaitalVideoMaterial();
                panel.sharedMaterial = video;
                if (video && video.HasProperty(DepthTest))
                {
                    // Match the hard underlay aperture even if a chair crosses a corner when leaning.
                    originalTest = video.GetFloat(DepthTest);
                    video.SetFloat(DepthTest,(float)UnityEngine.Rendering.CompareFunction.Always);
                }
            }
            handles = new[] { ui.PositionControllerTransform, ui.SizeControllerTransform, ui.LeftSizeControllerTransform };
            active = new bool[handles.Length];
            seated = true;
            for (int i = 0; i < handles.Length; ++i)
            {
                if (!handles[i]) continue;
                active[i] = handles[i].gameObject.activeSelf;
                handles[i].gameObject.SetActive(false);
            }
            Fit(seatedPhoto ? (CatalogHomeView.Instance ? CatalogHomeView.Instance.PhotoAspect : 16f / 9f) : player.AspectRatio.Value);
            AlignControls();
            ui.ResetForVenue();
            controls = seatedPhoto ? FixedVenueControls.CreateForPhoto(ui) : FixedVenueControls.Create(ui, player);
            SeatChanged?.Invoke();
            EnvironmentDockButton.Instance?.SyncPosition();
        }

        void RememberPlacement()
        {
            position = parent.localPosition;
            rotation = parent.localRotation;
            scale = parent.localScale;
        }

        public static void OnRecenter()
        {
            if (!Current) return;
            if (IsSeated) Current.RememberPlacement();
            VirtualEnvironmentManager.Instance?.RefreshAnchorToCurrentViewer();
        }

        internal void AlignControls()
        {
            if (!seated || !parent) return;
            parent.SetPositionAndRotation(transform.TransformPoint(0f, EyeHeight, ControlsDistance), transform.rotation);
            parent.localScale = Vector3.one * ControlsScale;
            player.SyncFlatTransform();
        }

        internal static void Fit(float aspect)
        {
            if (!IsSeated || !(aspect > 0) || !float.IsFinite(aspect)) return;
            float height = Mathf.Min(Height, Width / aspect) * Current.screenScale;
            Screen.localScale = new Vector3(height * aspect, height, 1f);
        }

        void Release()
        {
            if (!seated) return;
            bool wasPhoto = seatedPhoto;
            seated = false;
            seatedPhoto = false;
            if (controls) controls.Dispose();
            if (panel) panel.enabled = false;
            if (wasPhoto)
            {
                RestorePhotoMaterialTest();
                CatalogHomeView.Instance?.SetPhotoFloatingSuppressed(false);
            }
            else
            {
                if (video && video.HasProperty(DepthTest)) video.SetFloat(DepthTest,originalTest);
                if (floating) floating.forceRenderingOff = wasHidden;
            }
            if (parent)
            {
                parent.SetLocalPositionAndRotation(position, rotation);
                parent.localScale = scale;
            }
            for (int i = 0; i < handles.Length; ++i)
                if (handles[i]) handles[i].gameObject.SetActive(active[i]);
            if (SwitchingSeats) return;
            if (CommonData.IsPanelGrabActive) CommonData.CancelPanelInteraction();
            SizeController.CancelPendingReturn();
            CommonData.GetPositionController()?.CancelDistanceReturn();
            if (ui) ui.ResetForVenue();
            if (player) player.HandleScreenTransformUpdated();
            SeatChanged?.Invoke();
            EnvironmentDockButton.Instance?.SyncPosition();
        }

        public override void OnEnvironmentFrame(in EnvironmentFilmFrame frame)
        {
            if (MediaActive && !seated && !paused) Bind();
            bool hasPhoto = seatedPhoto && CatalogHomeView.Instance?.HasPhotoDisplayed == true;
            if (seated)
            {
                if (seatedPhoto)
                {
                    var home = CatalogHomeView.Instance;
                    if (home && home.PhotoMaterial) BindPhotoMaterial(home.PhotoMaterial);
                    bool visible = hasPhoto && !VirtualEnvironmentManager.ScreenHiddenForTransition;
                    if (panel.enabled != visible) panel.enabled = visible;
                }
                else
                {
                    bool visible = frame.HasVideo && player.UsingMeshVideoOutput && !player.FlatOverlayVisible &&
                        !VirtualEnvironmentManager.ScreenHiddenForTransition;
                    if (panel.enabled != visible) panel.enabled = visible;
                }
                controls.Tick();
            }
            bool hasMedia = frame.HasVideo || hasPhoto;
            float k = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 3.5f);
            level = Mathf.Lerp(level, hasMedia && seated ? .61f : 1f, k);
            Color target = frame.HasVideo && frame.FilmLinkEnabled
                ? frame.AmbientColor * Mathf.Clamp01(frame.Luminance) : Color.black;
            tint = camp ? FilterCampLight(tint, target, Time.unscaledDeltaTime) : Color.Lerp(tint, target, k);
            // Preserve the authored key light at the player's default slider level.
            float exposure = frame.EnvironmentBrightness / BrightnessController.DEFAULT_BRIGHTNESS;
            if (exposure > 1f) exposure = 1f + (exposure - 1f) * .36f;
            var sync = Relighted.GetSyncShaderVariable();
            float photoImmersiveDim = seatedPhoto && sync ? Mathf.Lerp(1f, .52f, Mathf.Clamp01(sync.CurrentImmersive)) : 1f;
            SteadyExposure = level * exposure * (1f - .16f * frame.ImmersiveRelightBlend) * photoImmersiveDim;
            float intensity = SteadyExposure * Mathf.Lerp(.18f, 1f, frame.ArrivalProgress);
            lighting.SetVector(Lighting, new Vector4(tint.r, tint.g, tint.b, intensity));
            if (studio)
                lighting.SetFloat(BroadcastLive, seated && ((frame.HasVideo && player && player.IsPlaying.Value) || hasPhoto) ? 1f : 0f);
            if (concert || camp)
                lighting.SetFloat(BroadcastLive, seated && (camp || hasMedia) ? 1f : 0f);
            room.SetPropertyBlock(lighting);
        }

        // Shared by the live player and the editor's deterministic lighting checks.
        public static Color FilterCampLight(Color current, Color target, float elapsed)
        {
            // Keep saturated flashes out of the periphery. A long frame after
            // resume cannot bypass the low pass.
            float luma = target.r*.2126f + target.g*.7152f + target.b*.0722f;
            target = Color.Lerp(target, new Color(luma,luma,luma), .29f);
            target *= .68f / Mathf.Max(1f, target.maxColorComponent);
            float dt = Mathf.Clamp(elapsed,0,.05f);
            return Color.Lerp(current, target, 1f - Mathf.Exp(-dt*1.45f));
        }

        public override void OnEnvironmentPausedForPano(bool value)
        {
            paused = value;
            Bind();
        }

        public override void OnEnvironmentExit()
        {
            if (Current != this) return;
            Release();
            Current = null;
        }

        protected override void OnDestroy()
        {
            OnEnvironmentExit();
            base.OnDestroy();
        }
    }
}
