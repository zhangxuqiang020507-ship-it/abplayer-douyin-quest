using System;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    public sealed class CatalogCard : MonoBehaviour, IPointerDownHandler, IPointerUpHandler, IPointerEnterHandler, IPointerExitHandler
    {
        CatalogHomeView home;
        CatalogAppearance style;
        CatalogMedia media;
        SpatialCacheItem cache;
        RectTransform groupFace;
        RawImage groupPicture;
        TMP_Text groupTitle, groupSubtitle;
        [SerializeField] RawImage cover, avatar;
        [SerializeField] TMP_Text title, author, duration;
        [SerializeField] Button shortPress;
        [SerializeField] GameObject projectionIcon;
        TMP_Text projectionLabel;
        static Texture2D cachedNavAtlas;
        Texture2D defaultAvatar;
        Material defaultCoverMaterial;
        float defaultCoverRadius = 30f;
        AutoRawImageCropper defaultCropper;
        RoundedCoverCropper customCropper;
        ButtonHoverAlphaEffect hoverAlpha;
        MarqueeTextEffect titleMarquee;
        Image shortPressImage;
        Sprite defaultHoverSprite;
        Image.Type defaultHoverType;
        float defaultHoverPpu;
        PillShape hoverPillShape;
        GameObject highlightBackdrop;
        Image highlightBackdropImage;
        CoverBackdropRounder highlightBackdropRounder;
        Vector2 baseButtonPos, baseTitlePos, baseTitleSize, baseVrPos, baseUserDataSize, baseUserNamePos, baseUserNameSize;
        float layoutW = -1f, layoutH = -1f;
        bool layoutCustom, layoutHideAvatar, layoutShowVr, holdingVisual;
        Image rim, hold;
        Image authorHitSurface;
        Button authorButton;
        ButtonHoverColorEffect authorHoverFx;
        Color defaultAuthorColor;
        bool cardPressed;
        TMP_Text status;
        Image badge;
        PointerEventData pointer;
        float started;
        bool consumed;
        static readonly int PanelSizeId = Shader.PropertyToID("_PanelSize");
        static readonly int ProgressId = Shader.PropertyToID("_Progress");
        static readonly int FillStrengthId = Shader.PropertyToID("_FillStrength");
        public CatalogMedia Media => media;
        public RawImage Cover => cover;
        public RawImage Avatar => avatar;
        public TMP_Text Title => title;
        public Button OpenButton => shortPress;
        public Button AuthorButton => authorButton;
        string previousState;
        float fadeStart;
        public static CatalogCard Create(Transform parent,CatalogHomeView owner)
        {
            var card=Instantiate(owner.Style.cardTemplate,parent,false);
            card.home=owner; card.style=owner.Style; card.Build((RectTransform)card.transform);
            return card;
        }
        void Build(RectTransform root)
        {
            baseButtonPos=((RectTransform)shortPress.transform).anchoredPosition;
            hoverAlpha=shortPress.GetComponent<ButtonHoverAlphaEffect>();
            titleMarquee=shortPress.GetComponent<MarqueeTextEffect>();
            shortPressImage=shortPress.targetGraphic as Image;
            if(shortPressImage)
            {
                defaultHoverSprite=shortPressImage.sprite; defaultHoverType=shortPressImage.type; defaultHoverPpu=shortPressImage.pixelsPerUnitMultiplier;
                var c = shortPressImage.color;
                shortPressImage.color = new Color(c.r, c.g, c.b, 0f);
            }
            if(hoverAlpha)
            {
                hoverAlpha.useExternalVisual = true;
                hoverAlpha.ExternalHoverChanged = OnCardHoverChanged;
            }
            // External halo owns both hover and pressed brightness; disable Button ColorTint so
            // pressing/releasing the alpha=0 hit plate never mutates CanvasRenderer tint or dirties UIParent.
            if(shortPress) shortPress.transition = Selectable.Transition.None;
            var hbd=(cover ? cover.transform.Find("highLightBackdrop") : null) ?? root.Find("highLightBackdrop");
            if(hbd)
            {
                highlightBackdrop=hbd.gameObject;
                highlightBackdropImage=hbd.GetComponent<Image>();
                if(highlightBackdropImage)
                    highlightBackdropRounder=highlightBackdrop.GetComponent<CoverBackdropRounder>() ?? highlightBackdrop.AddComponent<CoverBackdropRounder>();
            }
            var titleMask=(RectTransform)title.transform.parent;
            baseTitlePos=titleMask.anchoredPosition; baseTitleSize=titleMask.sizeDelta;
            if(projectionIcon) baseVrPos=((RectTransform)projectionIcon.transform).anchoredPosition;
            var userData=(RectTransform)author.transform.parent;
            baseUserDataSize=userData.sizeDelta;
            var userName=(RectTransform)author.transform;
            baseUserNamePos=userName.anchoredPosition; baseUserNameSize=userName.sizeDelta;
            defaultCoverMaterial=cover.material;
            if(defaultCoverMaterial && defaultCoverMaterial.HasProperty("_Radius"))
                defaultCoverRadius=defaultCoverMaterial.GetFloat("_Radius");
            defaultCropper=cover.GetComponent<AutoRawImageCropper>();

            title.richText=author.richText=false;
            title.overflowMode=SafeEllipsis(title.font);
            author.overflowMode=SafeEllipsis(author.font);
            title.fontSize=style.titleSize; author.fontSize=duration.fontSize=style.smallSize;
            defaultAvatar=avatar.texture as Texture2D;
            foreach(var graphic in GetComponentsInChildren<Graphic>(true))
                if(graphic!=shortPress.targetGraphic) graphic.raycastTarget=false;
            defaultAuthorColor = author.color;
            var authorHitRect = Rect(userData, "AuthorHit");
            authorHitRect.SetAsFirstSibling();
            Stretch(authorHitRect);
            authorHitRect.offsetMin = new Vector2(-6f, -3f);
            authorHitRect.offsetMax = new Vector2(4f, 3f);
            authorHitSurface = RoundedSurface(authorHitRect, Color.clear, 10f, true);
            authorButton = AttachButton(authorHitRect, authorHitSurface);
            authorHoverFx = authorHitRect.gameObject.AddComponent<ButtonHoverColorEffect>();
            authorHoverFx.normalColor = Color.clear;
            authorHoverFx.hoverColor = new Color(1f, 1f, 1f, 0.14f);
            authorHoverFx.fadeDuration = 0.08f;
            authorHoverFx.useExternalVisual = true;
            authorHoverFx.ExternalHoverChanged = OnAuthorHoverChanged;
            authorButton.onClick.AddListener(() =>
            {
                if (media != null && CanOpenUploader(media))
                    home.OpenBilibiliUploader(media);
            });
            shortPress.gameObject.AddComponent<CatalogCardPress>().Card=this;
            shortPress.onClick.AddListener(() => { if (!consumed && media!=null) home.Open(media); consumed=false; });
            var frame=Rect(root,"Optical frame");
            rim=frame.gameObject.AddComponent<Image>(); rim.raycastTarget=false;
            var badgeRect=Rect(root,"Status"); Box(badgeRect,15,14,160,30); badge=Surface(badgeRect,new Color(1,1,1,.82f),false,style.labelSprite);
            status=Text(badgeRect,"Text","",style.smallSize,Color.white,true); Stretch(status.rectTransform);
            hold=Rect(root,"Hold feedback").gameObject.AddComponent<Image>();
            Box(hold.rectTransform,15,14,35,35); hold.sprite=style.circleSprite; hold.type=Image.Type.Filled; hold.fillMethod=Image.FillMethod.Radial360;
            hold.color=Color.white; hold.raycastTarget=false; hold.enabled=false;
            ApplyLayout(home.ActiveCellWidth,home.ActiveCoverHeight,home.IsAvmGrid,false,false);
        }
        void ApplyLayout(float w,float h,bool customAspect,bool hideEmptyAvatar,bool showVrIcon)
        {
            if(Mathf.Approximately(w,layoutW) && Mathf.Approximately(h,layoutH) && customAspect==layoutCustom && hideEmptyAvatar==layoutHideAvatar && showVrIcon==layoutShowVr) return;
            layoutW=w; layoutH=h; layoutCustom=customAspect; layoutHideAvatar=hideEmptyAvatar; layoutShowVr=showVrIcon;
            titleMarquee?.ResetImmediate();
            var root=(RectTransform)transform;
            root.sizeDelta=new Vector2(w,h+style.captionHeight);
            var buttonRect=(RectTransform)shortPress.transform;

            var titleMask=(RectTransform)title.transform.parent;
            var userData=(RectTransform)author.transform.parent;
            var userName=(RectTransform)author.transform;
            float titleW=showVrIcon ? Mathf.Max(160f,w-68f) : Mathf.Max(160f,w-4f);
            if(!customAspect)
            {
                buttonRect.anchoredPosition=baseButtonPos;
                var btnSize=new Vector2(w,h+1.375f);
                buttonRect.sizeDelta=btnSize;
                if(hoverAlpha) hoverAlpha.SetBaseSize(btnSize);
                if(shortPressImage)
                {
                    if(hoverPillShape) hoverPillShape.enabled=false;
                    shortPressImage.sprite=defaultHoverSprite;
                    shortPressImage.type=defaultHoverType;
                    shortPressImage.pixelsPerUnitMultiplier=defaultHoverPpu;
                }
                titleMask.sizeDelta=new Vector2(titleW,baseTitleSize.y);
                titleMask.anchoredPosition=new Vector2(-w*.5f+titleW*.5f,baseTitlePos.y);
                if(projectionIcon) ((RectTransform)projectionIcon.transform).anchoredPosition=new Vector2(w*.5f-29.25f,baseVrPos.y);
                userData.sizeDelta=new Vector2(w,baseUserDataSize.y);
                userName.sizeDelta=new Vector2(Mathf.Max(140f,w-42f),baseUserNameSize.y);
                userName.anchoredPosition=new Vector2(38f+userName.sizeDelta.x*.5f,baseUserNamePos.y);
                avatar.gameObject.SetActive(true);
            }
            else
            {
                // Align hover highlight box & corners pixel-for-pixel onto the 3:2 AVM cover.
                buttonRect.anchoredPosition=new Vector2(0f,36.375f);
                var btnSize=new Vector2(w,h);
                buttonRect.sizeDelta=btnSize;
                if(hoverAlpha) hoverAlpha.SetBaseSize(btnSize);
                if(shortPressImage)
                {
                    shortPressImage.sprite=style.Pill;
                    shortPressImage.type=Image.Type.Sliced;
                    if(!hoverPillShape) hoverPillShape=shortPressImage.gameObject.AddComponent<PillShape>();
                    hoverPillShape.enabled=true;
                    hoverPillShape.Bind(shortPressImage,18f);
                }
                titleMask.sizeDelta=new Vector2(titleW,baseTitleSize.y);
                titleMask.anchoredPosition=new Vector2(-w*.5f+titleW*.5f,baseTitlePos.y);
                if(projectionIcon) ((RectTransform)projectionIcon.transform).anchoredPosition=new Vector2(w*.5f-29.25f,baseVrPos.y);
                userData.sizeDelta=new Vector2(w,baseUserDataSize.y);
                avatar.gameObject.SetActive(!hideEmptyAvatar);
                float left=hideEmptyAvatar ? 0f : 38f;
                float nameW=Mathf.Max(140f,w-left-4f);
                userName.sizeDelta=new Vector2(nameW,baseUserNameSize.y);
                userName.anchoredPosition=new Vector2(left+nameW*.5f,baseUserNamePos.y);
            }
            title.rectTransform.anchoredPosition=Vector2.zero;
            title.overflowMode=SafeEllipsis(title.font);

            if(customAspect)
            {
                if(defaultCropper) defaultCropper.enabled=false;
                if(!customCropper) customCropper=cover.gameObject.AddComponent<RoundedCoverCropper>();
                customCropper.enabled=true;
                customCropper.Bind(cover,defaultCoverMaterial,18f,1.5f,0.72f);
            }
            else
            {
                if(customCropper) customCropper.enabled=false;
                cover.material=defaultCoverMaterial;
                cover.uvRect=new Rect(0f,0f,1f,1f);
                if(defaultCropper) { defaultCropper.enabled=true; defaultCropper.UpdateCrop(); }
            }
            if(highlightBackdropImage)
            {
                highlightBackdropImage.material=customAspect
                    ? (home ? home.AvmBackdropMaterial(defaultCoverMaterial) : defaultCoverMaterial)
                    : defaultCoverMaterial;
                if(highlightBackdropRounder && cover)
                    highlightBackdropRounder.Bind(cover.rectTransform,highlightBackdropImage);
            }

            float pad=home.FramePadding;
            Box((RectTransform)rim.transform,-pad,-pad,w+2*pad,h+2*pad);
        }
        public void Bind(CatalogMedia value)
        {
            bool same=media!=null && media.Key==value.Key;
            titleMarquee?.ResetImmediate();
            media=value;
            title.overflowMode=SafeEllipsis(title.font);
            title.alignment=TextAlignmentOptions.MidlineLeft;
            title.rectTransform.anchoredPosition=Vector2.zero;
            title.text=media.Title ?? "";
            author.text=media.Author ?? "";
            if(!same)
            {
                cardPressed=false;
                RemoveCardHaloImmediate();
                RemoveAuthorHaloImmediate();
                CancelHold(); consumed=false; previousState=null; fadeStart=0f;
            }
            bool group=media.Group!=null;
            bool canOpenUploader = CanOpenUploader(media);
            if (authorButton) authorButton.interactable = canOpenUploader;
            if (authorHitSurface) authorHitSurface.raycastTarget = canOpenUploader;
            if (author.color != defaultAuthorColor) author.color = defaultAuthorColor;
            bool custom=home.IsAvmGrid && !group;
            bool isVr360=!group && string.Equals(media.Projection,"VR360",StringComparison.OrdinalIgnoreCase);
            bool showVr=isVr360 || (!group && string.Equals(media.Projection,"VR180",StringComparison.OrdinalIgnoreCase));
            ApplyLayout(home.ActiveCellWidth,home.ActiveCoverHeight,custom,custom && string.IsNullOrEmpty(media.Avatar),showVr);
            var seconds=Mathf.FloorToInt(media.Duration);
            duration.text=TimeSpan.FromSeconds(Math.Max(0,seconds)).ToString(seconds>=3600 ? @"h\:mm\:ss" : @"m\:ss");
            duration.transform.parent.gameObject.SetActive(seconds>0);
            if(highlightBackdrop) highlightBackdrop.SetActive(!group && (seconds>0 || !custom));
            cover.gameObject.SetActive(!group);
            title.transform.parent.gameObject.SetActive(!group); author.transform.parent.gameObject.SetActive(!group);
            if(projectionIcon)
            {
                projectionIcon.SetActive(showVr);
                if(showVr)
                {
                    if(!projectionLabel) projectionLabel=projectionIcon.GetComponentInChildren<TMP_Text>(true);
                    if(projectionLabel) projectionLabel.text=isVr360 ? "VR360" : "VR180";
                }
            }
            if(group) BindGroup();
            else {
                if(groupFace) groupFace.gameObject.SetActive(false);
                home.Network.BindCover(cover,media.Cover,null);
                if(avatar.gameObject.activeSelf) home.Network.BindCover(avatar,media.Avatar,defaultAvatar);
            }
            if(!group && DouyinClient.NeedsMetadataEnrichment(media))
                home.RequestDouyinMetadataEnrichment(media);
            Refresh();
            if (hoverAlpha && hoverAlpha.isHovering) ShowCardHalo();
            else if (authorHoverFx && authorHoverFx.isHovering)
            {
                if (canOpenUploader) ShowAuthorHalo();
                else HideAuthorHalo();
            }
        }
        internal void RefreshMetadata()
        {
            if(media==null || media.Group!=null) return;
            title.text=media.Title ?? "";
            author.text=media.Author ?? "";
            var seconds=Mathf.FloorToInt(media.Duration);
            duration.text=TimeSpan.FromSeconds(Math.Max(0,seconds)).ToString(seconds>=3600 ? @"h\:mm\:ss" : @"m\:ss");
            duration.transform.parent.gameObject.SetActive(seconds>0);
            if(!string.IsNullOrEmpty(media.Cover) && cover)
                home.Network.BindCover(cover,media.Cover,null);
            if(!string.IsNullOrEmpty(media.Avatar) && avatar && avatar.gameObject.activeSelf)
                home.Network.BindCover(avatar,media.Avatar,defaultAvatar);
        }
        void BindGroup()
        {
            bool person=media.Group=="actresses";
            float w=home.ActiveCellWidth,h=home.ActiveCoverHeight,side=Mathf.Min(w,h)*.74f;
            if(!groupFace){
                groupFace=Rect(transform,"Library group");Stretch(groupFace);
                groupPicture=Rect(groupFace,"Artwork").gameObject.AddComponent<RawImage>();groupPicture.raycastTarget=false;
                groupTitle=PanelText(groupFace,"Name","",style.titleSize,style.ink,true);groupTitle.font=title.font;
                groupSubtitle=PanelText(groupFace,"Details","",style.smallSize,style.muted,true);
            }
            groupFace.gameObject.SetActive(true);
            Box(groupPicture.rectTransform,(w-side)/2,(h-side)/2,side,side);
            groupPicture.material=person ? avatar.material : null;
            if(person){groupPicture.uvRect=new UnityEngine.Rect(0,0,1,1);home.Network.BindCover(groupPicture,media.Cover,defaultAvatar);}
            else{
                if(!cachedNavAtlas) cachedNavAtlas=Resources.Load<Texture2D>("CatalogNavigation");
                home.Network.BindCover(groupPicture,null,cachedNavAtlas);
                groupPicture.uvRect=new UnityEngine.Rect(.4f,0,.2f,1);
            }
            groupTitle.text=media.Title;groupSubtitle.text=media.Author;
            Box(groupTitle.rectTransform,12,h,w-24,36);Box(groupSubtitle.rectTransform,12,h+36,w-24,32);
        }
        public void Refresh()
        {
            if(media==null) return;
            cache=home.Repository.Find(media);
            string state=cache?.State ?? "";
            bool native=media.Native || cache?.Media.Native==true;
            bool stereoReady=native || cache?.Full==true;
            string label=native ? (cache?.Full==true ? "原生 3D ✓" : (media.Source=="local" ? "原生 3D" : "原生 3D · 在线")) : state switch {
                "ready_full" when cache.Full => "3D ✓", "ready_partial" or "buffering" => $"3D 准备中 {Mathf.Min(99,Mathf.FloorToInt(cache.Progress*100))}%",
                "queued" => "等待 3D", "error" => "失败 · 可重试", "paused" => "已暂停", _ => cache?.HasOriginal==true ? "2D 已缓存" : "" };
            badge.gameObject.SetActive(label!=""); status.text=label;
            var material=native ? null : home.MaterialFor(cache);
            if (previousState!=state && state=="ready_full" && previousState!=null) fadeStart=Time.unscaledTime;
            previousState=state;
            if(!holdingVisual) { rim.enabled=material; if(material) rim.material=material; }
        }
        void CancelHold()
        {
            pointer=null;
            if(hold) hold.enabled=false;
            if(holdingVisual)
            {
                holdingVisual=false;
                bool native=media!=null && (media.Native || cache?.Media.Native==true);
                var material=native ? null : home.MaterialFor(cache);
                rim.enabled=material; if(material) rim.material=material;
            }
        }
        public void OnPointerEnter(PointerEventData e){ }
        public void OnPointerExit(PointerEventData e){ cardPressed=false; if(pointer!=null) consumed=true; CancelHold(); }
        public void OnPointerDown(PointerEventData e)
        {
            consumed=false;
            cardPressed=true;
            if (hoverAlpha && hoverAlpha.isHovering) ShowCardHalo();
            if(media==null || media.Source=="douyin" || media.Group!=null || media.Native || cache?.Full==true || cache?.Active==true ||
               home.Repository.Busy(media) || !home.Repository.Capabilities.CanUseRtx3D) return;
            pointer=e; started=Time.unscaledTime;
        }
        public void OnPointerUp(PointerEventData e)
        {
            cardPressed=false;
            if (hoverAlpha && hoverAlpha.isHovering) ShowCardHalo();
            CancelHold();
        }
        bool CanOpenUploader(CatalogMedia m) =>
            m != null && m.Group == null &&
            string.Equals(m.Source, "bilibili", StringComparison.OrdinalIgnoreCase) &&
            !BilibiliClient.IsPgcUri(m.Uri) &&
            !(home && home.InUploaderSpace && m.AuthorMid > 0 && m.AuthorMid == home.ActiveUploaderMid);

        RectTransform CardHaloTarget => (media != null && media.Group != null)
            ? (RectTransform)shortPress.transform
            : (cover ? cover.rectTransform : (RectTransform)shortPress.transform);

        void ShowCardHalo()
        {
            var halo = home ? home.HoverHalo : null;
            if (!halo || !shortPress) return;
            var clip = home.Grid ? home.Grid.viewport : null;
            if (media != null && media.Group != null)
                halo.ShowPill((RectTransform)shortPress.transform, clip, 18f, cardPressed ? 0.24f : 0.16f);
            else
                halo.ShowCard(CardHaloTarget, clip, layoutCustom ? 18f : defaultCoverRadius, cardPressed);
        }

        void HideCardHalo()
        {
            var halo = home ? home.HoverHalo : null;
            if (!halo) return;
            if (cover) halo.Hide(cover.rectTransform);
            if (shortPress) halo.Hide((RectTransform)shortPress.transform);
        }

        void RemoveCardHaloImmediate()
        {
            var halo = home ? home.HoverHalo : null;
            if (!halo) return;
            if (cover) halo.RemoveImmediate(cover.rectTransform);
            if (shortPress) halo.RemoveImmediate((RectTransform)shortPress.transform);
        }

        void ShowAuthorHalo()
        {
            var halo = home ? home.HoverHalo : null;
            if (!halo || !authorHitSurface || !authorButton || !authorButton.interactable) return;
            var clip = home.Grid ? home.Grid.viewport : null;
            halo.ShowPill(authorHitSurface.rectTransform, clip, 10f, 0.16f);
        }

        void HideAuthorHalo()
        {
            var halo = home ? home.HoverHalo : null;
            if (halo && authorHitSurface) halo.Hide(authorHitSurface.rectTransform);
        }

        void RemoveAuthorHaloImmediate()
        {
            var halo = home ? home.HoverHalo : null;
            if (halo && authorHitSurface) halo.RemoveImmediate(authorHitSurface.rectTransform);
        }

        void OnCardHoverChanged(bool hovered)
        {
            if (hovered) ShowCardHalo();
            else { cardPressed = false; HideCardHalo(); }
        }

        void OnAuthorHoverChanged(bool hovered)
        {
            if (hovered) ShowAuthorHalo();
            else HideAuthorHalo();
        }

        void OnDisable()
        {
            cardPressed = false;
            RemoveCardHaloImmediate();
            RemoveAuthorHaloImmediate();
            titleMarquee?.ResetImmediate();
            CancelHold();
            if (author && author.color != defaultAuthorColor) author.color = defaultAuthorColor;
        }
        void Update()
        {
            if(!holdingVisual)
            {
                if(rim.enabled && previousState=="ready_full"){
                    float opacity=fadeStart>0 ? Mathf.Clamp01((Time.unscaledTime-fadeStart)/Mathf.Max(.01f,style.completeFade)) : 1;
                    if(rim.color.a!=opacity) rim.color=new Color(1,1,1,opacity);
                } else if(rim.color.a!=1) rim.color=Color.white;
            }
            if(pointer==null) return;
            float dragLimit=Mathf.Max(style.dragThreshold, EventSystem.current ? EventSystem.current.pixelDragThreshold : 48f);
            if((pointer.position-pointer.pressPosition).sqrMagnitude>dragLimit*dragLimit) { consumed=true; CancelHold(); return; }
            float elapsed=Time.unscaledTime-started;
            const float grace=0.08f;
            if(elapsed<grace) return;
            float p=Mathf.Clamp01((elapsed-grace)/Mathf.Max(.18f,style.holdSeconds-grace));
            var holdMat=home.HoldFrameMaterial(layoutW,layoutH,p);
            if(holdMat)
            {
                holdingVisual=true;
                rim.enabled=true;
                rim.color=Color.white;
                if(rim.material!=holdMat) rim.material=holdMat;
                var rendered=rim.materialForRendering;
                if(rendered && rendered!=holdMat)
                {
                    float pad=home.FramePadding;
                    rendered.SetVector(PanelSizeId,new Vector4(layoutW+2*pad,layoutH+2*pad,0,0));
                    rendered.SetFloat(ProgressId,p);
                    rendered.SetFloat(FillStrengthId,Mathf.Lerp(0f,.22f,p));
                }
            }
            else if(hold) { hold.enabled=true; hold.fillAmount=p; }
            if(p<1f) return;
            consumed=true; CancelHold(); Haptics.Confirm(); home.Queue(media);
        }
    }
    internal sealed class CatalogCardPress : MonoBehaviour, IPointerDownHandler, IPointerUpHandler
    {
        public CatalogCard Card;
        public void OnPointerDown(PointerEventData e)=>Card.OnPointerDown(e);
        public void OnPointerUp(PointerEventData e)=>Card.OnPointerUp(e);
    }

    /// <summary>
    /// Writes parent cover-space normalized UV (TEXCOORD1) and cover half-size (TEXCOORD2) onto the
    /// bottom gradient strip so RoundedFeatherRect clips its bottom corners flush with the rounded cover.
    /// </summary>
    internal sealed class CoverBackdropRounder : MonoBehaviour, IMeshModifier
    {
        RectTransform coverRect;
        Graphic targetGraphic;

        public void Bind(RectTransform cover, Graphic graphic)
        {
            coverRect = cover;
            targetGraphic = graphic;
            EnsureCanvasChannels();
            if (targetGraphic) targetGraphic.SetVerticesDirty();
        }

        void OnEnable()
        {
            EnsureCanvasChannels();
            if (targetGraphic) targetGraphic.SetVerticesDirty();
        }

        void OnTransformParentChanged() => EnsureCanvasChannels();

        void OnRectTransformDimensionsChange()
        {
            if (targetGraphic) targetGraphic.SetVerticesDirty();
        }

        void EnsureCanvasChannels()
        {
            if (!targetGraphic) return;
            const AdditionalCanvasShaderChannels needed =
                AdditionalCanvasShaderChannels.TexCoord1 | AdditionalCanvasShaderChannels.TexCoord2;
            var canvas = targetGraphic.canvas;
            if (canvas && (canvas.additionalShaderChannels & needed) != needed)
                canvas.additionalShaderChannels |= needed;
            var root = canvas ? canvas.rootCanvas : null;
            if (root && root != canvas && (root.additionalShaderChannels & needed) != needed)
                root.additionalShaderChannels |= needed;
        }

        public void ModifyMesh(Mesh mesh) { }

        public void ModifyMesh(VertexHelper vh)
        {
            if (!enabled || vh == null || !coverRect) return;
            Rect cr = coverRect.rect;
            if (cr.width <= 1f || cr.height <= 1f) return;

            var selfRect = (RectTransform)transform;
            bool directChild = selfRect.parent == coverRect && selfRect.localRotation == Quaternion.identity;
            Vector3 localOffset = selfRect.localPosition;
            Vector3 localScale = selfRect.localScale;
            Matrix4x4 toCover = directChild ? Matrix4x4.identity : coverRect.worldToLocalMatrix * selfRect.localToWorldMatrix;

            float halfW = cr.width * 0.5f;
            float halfH = cr.height * 0.5f;
            float invW = 1f / cr.width;
            float invH = 1f / cr.height;

            UIVertex v = default;
            int count = vh.currentVertCount;
            for (int i = 0; i < count; i++)
            {
                vh.PopulateUIVertex(ref v, i);
                Vector3 p = directChild
                    ? new Vector3(
                        localOffset.x + v.position.x * localScale.x,
                        localOffset.y + v.position.y * localScale.y,
                        localOffset.z + v.position.z * localScale.z)
                    : toCover.MultiplyPoint3x4(v.position);
                v.uv1 = new Vector2((p.x - cr.xMin) * invW, (p.y - cr.yMin) * invH);
                v.uv2 = new Vector2(halfW, halfH);
                vh.SetUIVertex(v, i);
            }
        }
    }
}
