using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    [DefaultExecutionOrder(-30)]
    public sealed partial class CatalogHomeView : MonoBehaviour
    {
        [SerializeField] Canvas mainCanvas, railCanvas;
        [SerializeField] CatalogAppearance appearance;
        public CatalogAppearance Style => appearance;
        public NetworkManager Network { get; private set; }
        public MediaCatalogRepository Repository => Network.Catalog;
        public float CellWidth => (Style.panel.x - 2*(Style.gridInset+Style.cellInset) - (Style.columns-1)*Style.gutter) / Style.columns;
        bool IsGroupTab => Source=="local" && (State.Tab=="actresses" || (State.Tab=="collections" && string.IsNullOrEmpty(State.Collection)));
        public bool IsAvmGrid => Source=="local" && !InTasks && !IsGroupTab;
        public bool InPcFolders => Source == AvmFolderBrowser.Tab && !InTasks;
        public bool InUploaderSpace => !InTasks && Source == "bilibili" && State.Tab == "uploader" && State.UploaderMid > 0;
        public long ActiveUploaderMid => InUploaderSpace ? State.UploaderMid : 0L;
        bool InPhotos => InPcFolders && State.Tab == AvmFolderBrowser.Photos;
        bool InPcRecent => InPcFolders && State.Tab == AvmFolderBrowser.Recent;
        bool UsesAvm => Source == "local" || Source == AvmFolderBrowser.Tab;
        public bool HasPopupOpen => popover != null;
        public int ActiveColumns => IsAvmGrid ? 4 : Style.columns;
        public float ActiveGutter => IsAvmGrid ? 30f : Style.gutter;
        public float ActiveCoverAspect => IsAvmGrid ? 1.488f : Style.coverAspect;
        public float ActiveCellWidth => (Style.panel.x - 2*(Style.gridInset+Style.cellInset) - (ActiveColumns-1)*ActiveGutter) / ActiveColumns;
        public float ActiveCoverHeight => ActiveCellWidth / ActiveCoverAspect;
        public float FramePadding => Mathf.Max(18,Style.halo+6);
        public string Source { get; private set; }
        public CatalogBrowseState State => states[Source + "/" + tabs[Source]];
        public OptimizedLoopVerticalScrollRect Grid { get; private set; }
        public CardHoverHaloOverlay HoverHalo { get; private set; }
        public bool InTasks { get; private set; }
        public RectTransform MainRoot => main;
        public RectTransform ToolbarRoot => header;
        public CatalogPlaybackTransition Presentation { get; private set; }
        public CatalogDetailDrawer Drawer { get; private set; }
        public static CatalogHomeView Instance { get; private set; }
        readonly Dictionary<string,CatalogBrowseState> states = new();
        readonly Dictionary<string,string> tabs = new() { {"bilibili","recommend"},{"douyin","recommend"},{"local","movies"},{AvmFolderBrowser.Tab,AvmFolderBrowser.Tab} };
        readonly Material[] frames=new Material[4];
        readonly Material[] avmFrames=new Material[4];
        readonly Material[] taskFrames=new Material[4];
        readonly Material[] drawerFrames=new Material[4];
        Material holdFrameMat, avmBackdropMat, avmBackdropSource;
        RectTransform main, header, body, pool, popover, popoverBackdrop, tasksRoot, toastBox;
        CanvasGroup toastGroup, popoverGroup;
        readonly Tween toastFade = new(), popoverFade = new();
        GridLayoutGroup layout;
        TMP_InputField search;
        TMP_Text info, toast;
        Button retryButton, serviceRetry;
        bool avmWasOffline;
        float toastUntil, nextAppendRetryAt;
        int autoChainCount;
        int lastBiliAuthVersion = -1;
        bool lastBiliLoggedIn;
        long lastBiliMid;
        string uploaderReturnTab = "recommend";
        float uploaderReturnOffset;
        int uploaderResolveVersion;
        RawImage uploaderHeaderAvatar;
        TMP_Text uploaderHeaderTitle;
        IDisposable viewSubscription;
        bool visible, ready, rebuildOnReturn, pendingAutoStartShortRandom;
        int pendingSource;
        CatalogRail rail;
        Cells cells;
        public float Offset => Grid && Grid.m_Content ? Grid.m_Content.anchoredPosition.y : 0;
        public IEnumerable<CatalogCard> VisibleCards => Grid.m_Content.GetComponentsInChildren<CatalogCard>(false);

        void Awake()
        {
            Instance=this;
            if (!appearance) appearance=CatalogAppearance.Active;
            Network=PlayerApp.GetNetworkManager();
            if (!appearance || !mainCanvas || !railCanvas || !Network) { enabled=false; Debug.LogError("Catalog scene bindings are missing"); return; }
            _ = Network.Connections;
            _ = Network.Catalog;
            Source=PlayerPrefs.GetString("ABPlayer.Catalog.Source","bilibili");
            if(!tabs.ContainsKey(Source)) Source="bilibili";
            if(Source=="local" && !Repository.Capabilities.CanShowAvmLibrary)
                Source=Repository.Capabilities.CanBrowsePcFolders ? AvmFolderBrowser.Tab : "bilibili";
            else if(Source==AvmFolderBrowser.Tab && !Repository.Capabilities.CanBrowsePcFolders)
                Source="bilibili";
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (!string.IsNullOrEmpty(XrReplay.FixtureOrigin) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ABPLAYER_PREVIEW_ORIGIN"))) Source="bilibili";
#endif
            EnsureState();
            var canvasRect=(RectTransform)mainCanvas.transform; canvasRect.sizeDelta=Style.panel;
            var box=mainCanvas.transform.parent.GetComponentInChildren<BoxCollider>(true); if(box) box.size=new Vector3(Style.panel.x*.001f,Style.panel.y*.001f,.00001f);
            main=Rect(mainCanvas.transform,"Catalog"); Stretch(main);
            body=Rect(main,"Main panel");
            Presentation=gameObject.AddComponent<CatalogPlaybackTransition>();
            header=Presentation.Initialize(this,canvasRect);
            pool=Rect(main,"Card pool"); pool.gameObject.SetActive(false);
            BuildGrid(); BuildMaterials();
            info=PanelText(body,"List status","",Style.titleSize,Style.muted,true);
            Stretch(info.rectTransform); info.gameObject.SetActive(false);
            retryButton=PillButton(body,"重试",OnEmptyActionClicked,Style,true,false,Style.labelSize);
            retryButton.name="List retry";
            var retryRect=(RectTransform)retryButton.transform;
            retryRect.anchorMin=retryRect.anchorMax=retryRect.pivot=new Vector2(.5f,.5f);
            retryRect.anchoredPosition=new Vector2(0f,-72f);
            retryRect.sizeDelta=new Vector2(168f,48f);
            retryButton.gameObject.SetActive(false);
            serviceRetry = PillButton(main,"",RetryOfflineService,Style,true,false,Style.labelSize);
            serviceRetry.name = "Retry service";
            Box((RectTransform)serviceRetry.transform, Style.panel.x * .5f - 190, Style.panel.y - 74, 380, 50);
            serviceRetry.gameObject.SetActive(false);
            rail=new CatalogRail(this,railCanvas); rail.Build();
            Drawer=gameObject.AddComponent<CatalogDetailDrawer>(); Drawer.Initialize(this,mainCanvas);
            toastBox=Rect(main,"Feedback"); Box(toastBox,Style.panel.x*.25f,Style.panel.y-90,Style.panel.x*.5f,62);
            toastGroup=toastBox.gameObject.AddComponent<CanvasGroup>();
            toastGroup.blocksRaycasts=false; toastGroup.interactable=false;
            RoundedSurface(toastBox,Style.surface,31f,false); toast=Text(toastBox,"Text","",Style.labelSize,Color.white,true);
            Stretch(toast.rectTransform); toastBox.gameObject.SetActive(false);
            ready=true;
        }
        void Start()
        {
            if(!ready) return;
            lastBiliAuthVersion = Repository.Bilibili.AuthVersion;
            lastBiliLoggedIn = Repository.Bilibili.LoggedIn;
            lastBiliMid = Repository.Bilibili.Mid;
            Network.ServiceConnectionsChanged+=OnServiceConnectionsChanged;
            Repository.Changed+=JobsChanged;
            Repository.CapabilitiesChanged+=OnCapabilitiesChanged;
            Repository.Bilibili.AuthChanged+=OnBilibiliAuthChanged;
            viewSubscription=PlayerApp.GetViewModel().CurrentView.Subscribe(OnView);
            var stick=FindFirstObjectByType<ScrollViewJoystickController>(FindObjectsInactive.Include);
            if(stick) stick.DiscoveryScrollView=Grid;
        }
        void OnDestroy()
        {
            if(Network)Repository?.Douyin.Cancel();
            CloseSearchSuggestions();
            ClosePhoto(false);
            DisposePhotoResources();
            viewSubscription?.Dispose();
            if(Network){Network.ServiceConnectionsChanged-=OnServiceConnectionsChanged; Repository.Changed-=JobsChanged; Repository.CapabilitiesChanged-=OnCapabilitiesChanged; Repository.Bilibili.AuthChanged-=OnBilibiliAuthChanged;}
            foreach(var m in frames) if(m) Destroy(m);
            foreach(var m in avmFrames) if(m) Destroy(m);
            foreach(var m in taskFrames) if(m) Destroy(m);
            foreach(var m in drawerFrames) if(m) Destroy(m);
            if(holdFrameMat) Destroy(holdFrameMat);
            if(avmBackdropMat) Destroy(avmBackdropMat);
            if(HoverHalo) Destroy(HoverHalo.gameObject);
            if(Instance==this) Instance=null;
        }
        void Update()
        {
            if(!ready) return;
            PollDouyinPanel();
            if (IsPhotoOpen) TickPhoto();
            else rail.Tick();
            if(toastBox.gameObject.activeSelf && Time.unscaledTime>toastUntil) toastBox.gameObject.SetActive(false);
        }
        void EnsureState()
        {
            string tabKey = tabs[Source];
            string key = Source + "/" + tabKey;
            if (!states.ContainsKey(key))
            {
                bool isUploader = Source == "bilibili" && tabKey.StartsWith("uploader:", StringComparison.Ordinal);
                long upMid = 0L;
                if (isUploader)
                    long.TryParse(tabKey.Substring("uploader:".Length), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out upMid);
                states[key] = new CatalogBrowseState
                {
                    Tab = isUploader ? "uploader" : tabKey,
                    UploaderMid = upMid
                };
            }
        }
        void Remember(bool preserveFeed=false)
        {
            if (Source=="douyin" && !preserveFeed) {
                Repository.Douyin.Cancel();
                if(State.Loading){State.Loading=false;State.Version++;}
            }
            CloseSearchSuggestions();
            ClosePhoto(false);
            if(visible && !InTasks && Grid) State.Offset=Offset;
            if(search && search.isFocused) search.DeactivateInputField();
            rail?.ClearHover();
            HoverHalo?.Clear();
            ClosePopup(); Drawer?.Close();
        }
        void OnView(ViewModel.PlayerView view)
        {
            bool next=view?.ViewType==ViewModel.PlayerViewType.Search;
            if(!next && visible) Remember(view?.IsFeedStream==true);
            visible=next;
            if(visible)
            {
                if(header.childCount==0 || rebuildOnReturn) Show();
                else if(InTasks) RefreshTasks();
                else
                {
                    if(IsCacheTab) UpdateCached();
                    DrawGrid(true);
                    if(!IsCacheTab && !State.Loaded && !State.Loading) Fetch(false);
                }
                rebuildOnReturn=false;
            }
            rail.Refresh();
            UpdateServiceHint(Repository.Capabilities);
        }
        public void Navigate(string route)
        {
            if (visible && route == "bilibili" && InUploaderSpace)
            {
                ExitUploaderSpace();
                return;
            }
            pendingAutoStartShortRandom = false;
            Remember();
            var vm=PlayerApp.GetViewModel();
            if(route=="settings"){ vm.SwitchToSettingsView(); return; }
            var caps = Repository.Capabilities;
            if(route=="tasks" && !caps.CanShowTasks) route="bilibili";
            if(route=="local" && !caps.CanShowAvmLibrary)
                route=caps.CanBrowsePcFolders ? AvmFolderBrowser.Tab : "bilibili";
            if(route==AvmFolderBrowser.Tab && !caps.CanBrowsePcFolders) route="bilibili";
            InTasks=route=="tasks";
            if(!InTasks)
            {
                Source=tabs.ContainsKey(route) ? route : "bilibili"; EnsureState();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                if(string.IsNullOrEmpty(XrReplay.FixtureOrigin) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ABPLAYER_PREVIEW_ORIGIN")))
                {
#endif
                PlayerPrefs.SetString("ABPlayer.Catalog.Source",Source);
                PlayerPrefs.Save();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                }
#endif
            }
            if(vm.CurrentView.Value?.ViewType!=ViewModel.PlayerViewType.Search) {rebuildOnReturn=true;vm.SwitchToSearchView();}
            else Show();
        }
        public void SelectTab(string tab)
        {
            if (InPcFolders) return;
            pendingAutoStartShortRandom = false;
            var caps = Repository.Capabilities;
            if (!caps.CanShowTasks && ((Source == "bilibili" && tab == "cache") || (Source == "local" && tab == "converted")))
                tab = Source == "local" ? "movies" : "recommend";
            bool sameCollections = Source == "local" && tabs[Source] == "collections" && tab == "collections" && !string.IsNullOrEmpty(State.Collection);
            Remember();
            tabs[Source]=tab;
            EnsureState();
            if (sameCollections) State.Invalidate(resetCollection: true);
            Show();
        }
        internal void InvalidateBilibiliStates(bool resetFavFolder = false)
        {
            foreach (var pair in states)
                if (pair.Key.StartsWith("bilibili/", StringComparison.Ordinal))
                    pair.Value.Invalidate(resetFavFolder: resetFavFolder);
            if (!InTasks && Source == "bilibili")
            {
                if (visible) Show();
                else rebuildOnReturn = true;
            }
        }
        void OnBilibiliAuthChanged()
        {
            if (!ready) return;
            var bili = Repository.Bilibili;
            bool identityChanged = bili.AuthVersion != lastBiliAuthVersion ||
                                   bili.LoggedIn != lastBiliLoggedIn ||
                                   bili.Mid != lastBiliMid;
            lastBiliAuthVersion = bili.AuthVersion;
            lastBiliLoggedIn = bili.LoggedIn;
            lastBiliMid = bili.Mid;
            if (identityChanged)
                InvalidateBilibiliStates(resetFavFolder: true);
        }
        void OnServiceConnectionsChanged(bool avmChanged, bool spatialChanged)
        {
            if (avmChanged || spatialChanged) ClosePhoto(false);
            if (avmChanged)
            {
                reconnectVersion++;
                loadingTags=loadingFacets=false;
                nextTagsRetry=0f;
                foreach (var pair in states)
                    if (pair.Key.StartsWith("local/", StringComparison.Ordinal) ||
                        pair.Value.Tab is AvmFolderBrowser.Tab or AvmFolderBrowser.Photos)
                        pair.Value.Invalidate(resetCollection: true);
                Facets=null; pinnedTags=null;
            }
            ApplyCapabilityFolding(Repository.Capabilities, forceRefreshIfVisible: avmChanged || spatialChanged);
        }
        void OnCapabilitiesChanged(ServiceCapabilitySnapshot caps)
        {
            if (!ready) return;
            bool recovered = avmWasOffline && caps.IsAvmOnline;
            avmWasOffline = caps.AvmStatus == ServiceAvailability.Offline;
            ApplyCapabilityFolding(caps, forceRefreshIfVisible: false);
            UpdateServiceHint(caps);
            if (recovered && visible && !InTasks && UsesAvm && !IsCacheTab &&
                !State.Loaded && !State.Loading && State.Items.Count == 0) Fetch(false);
        }
        bool UsesSpatialList => InTasks || State.Tab is "cache" or "converted";
        void UpdateServiceHint(ServiceCapabilitySnapshot caps)
        {
            if (!serviceRetry) return;
            bool spatial = UsesSpatialList;
            bool show = visible && (spatial ? caps.SpatialStatus == ServiceAvailability.Offline :
                UsesAvm && caps.AvmStatus == ServiceAvailability.Offline);
            if (show)
            {
                serviceRetry.GetComponentInChildren<TMP_Text>(true).text =
                    spatial ? "PC 3D 转换已离线 · 重试" : (InPcFolders ? "电脑连接已离线 · 重试" : "AVM 片匣已离线 · 重试");
            }
            serviceRetry.gameObject.SetActive(show);
            Drawer?.UpdateServiceHint(caps);
        }
        internal void RetryOfflineService()
        {
            bool spatial = UsesSpatialList && Drawer?.IsOpen != true;
            Network.RetryService(spatial);
            Feedback(spatial ? "正在重新连接 PC 3D 转换…" : (InPcFolders ? "正在重新连接电脑…" : "正在重新连接 AVM 片匣…"));
        }
        void ApplyCapabilityFolding(ServiceCapabilitySnapshot caps, bool forceRefreshIfVisible)
        {
            if (caps == null) return;
            bool viewChanged = false;
            if (InTasks && !caps.CanShowTasks)
            {
                InTasks = false;
                if (Source == "local" && !caps.CanShowAvmLibrary)
                    Source = caps.CanBrowsePcFolders ? AvmFolderBrowser.Tab : "bilibili";
                else if (Source == AvmFolderBrowser.Tab && !caps.CanBrowsePcFolders)
                    Source = "bilibili";
                EnsureState();
                viewChanged = true;
            }
            else if (!InTasks && Source == "local" && !caps.CanShowAvmLibrary)
            {
                Drawer?.Close();
                Source = caps.CanBrowsePcFolders ? AvmFolderBrowser.Tab : "bilibili";
                EnsureState();
                viewChanged = true;
            }
            else if (!InTasks && Source == AvmFolderBrowser.Tab && !caps.CanBrowsePcFolders)
            {
                Drawer?.Close();
                Source = "bilibili";
                EnsureState();
                viewChanged = true;
            }
            bool taskFilterReset = NormalizeTaskSourceFilter(caps);
            bool taskToolbarStale = InTasks && header && header.childCount > 0 &&
                lastTasksShowAvmSource != ShouldShowTaskAvmSource(caps);
            if (InTasks && (taskFilterReset || taskToolbarStale))
                forceRefreshIfVisible = true;
            if (!InTasks && Source == "bilibili" && State.Tab == "cache" && !caps.CanShowTasks)
            {
                tabs["bilibili"] = "recommend";
                EnsureState();
                viewChanged = true;
            }
            else if (!InTasks && Source == "local" && State.Tab == "converted" && !caps.CanShowTasks)
            {
                tabs["local"] = "movies";
                EnsureState();
                viewChanged = true;
            }

            rail?.Refresh();
            bool toolbarStale = (!InTasks && header && header.childCount > 0 && ToolbarNeedsRebuildForCapabilities(caps))
                || taskToolbarStale;
            if (!visible)
            {
                if (viewChanged || forceRefreshIfVisible || toolbarStale)
                    rebuildOnReturn = true;
                return;
            }
            if (viewChanged || forceRefreshIfVisible)
            {
                Show();
                return;
            }
            if (toolbarStale)
            {
                Clear(header);
                BuildToolbar();
            }
        }
        void BuildGrid()
        {
            var scroll=Rect(body,"Video grid"); Grid=scroll.gameObject.AddComponent<OptimizedLoopVerticalScrollRect>();
            var hitSurface=HitPlate(scroll);
            hitSurface.raycastPadding=new Vector4(-Style.gridInset,-12f,-Style.gridInset,-12f);
            Grid.recycleCellsInPlace=true; Grid.m_Horizontal=false;
            Grid.m_MovementType=LoopScrollRectBase.MovementType.Clamped; Grid.m_ScrollSensitivity=40;
            var area=Rect(scroll,"Viewport"); Stretch(area);
            var areaClip=area.gameObject.AddComponent<RectMask2D>(); areaClip.softness=new Vector2Int(0,12);
            var content=Rect(area,"Cards"); content.anchorMin=new Vector2(0,1); content.anchorMax=content.pivot=new Vector2(1,1); content.sizeDelta=Vector2.zero;
            layout=content.gameObject.AddComponent<GridLayoutGroup>(); layout.constraint=GridLayoutGroup.Constraint.FixedColumnCount;
            layout.constraintCount=Style.columns; layout.spacing=new Vector2(Style.gutter,Style.rowGap); layout.cellSize=new Vector2(CellWidth,CellWidth/Style.coverAspect+Style.captionHeight);
            layout.padding=new RectOffset(Style.cellInset,Style.cellInset,15,20);
            var fitter=content.gameObject.AddComponent<ContentSizeFitter>(); fitter.verticalFit=ContentSizeFitter.FitMode.PreferredSize;
            Grid.content=content; Grid.viewport=area; cells=new Cells(this); Grid.prefabSource=cells; Grid.dataSource=cells;
            Grid.m_OnValueChanged.AddListener(p=>{ if(visible && !InTasks && p.y<.14f && State.Next!="" && !State.Loading && Time.unscaledTime>=nextAppendRetryAt) { autoChainCount=0; Fetch(true); } });
            Grid.onScrollPastEnd=()=>{ if(visible && !InTasks && State.Next!="" && !State.Loading && Time.unscaledTime>=nextAppendRetryAt) { autoChainCount=0; Fetch(true); } };
            HoverHalo = CardHoverHaloOverlay.Create(() =>
                visible && !InTasks && !IsPhotoOpen && !HasPopupOpen && !suggestBar && (Drawer == null || !Drawer.IsOpen));
        }
        sealed class Cells : BaseLoopScrollDataSource
        {
            readonly CatalogHomeView home;
            public Cells(CatalogHomeView home) : base(home,null,home.pool) { this.home=home; }
            public override GameObject GetObject(int index) => pool.Count>0 ? base.GetObject(index) : CatalogCard.Create(parentPool,home).gameObject;
            public override void ProvideData(Transform cell,int index) { if(index>=0 && index<home.State.Items.Count) cell.GetComponent<CatalogCard>().Bind(home.State.Items[index]); }
        }
        void BuildMaterials()
        {
            if(!Style.frameShader) return;
            FillFrameBuckets(frames,"Catalog frame ",CellWidth,CellWidth/Style.coverAspect,FramePadding,Style.halo,Style.stroke,18f);
            float avmW=(Style.panel.x - 2*(Style.gridInset+Style.cellInset) - 3*30f) / 4f;
            FillFrameBuckets(avmFrames,"Avm frame ",avmW,avmW/1.488f,FramePadding,Style.halo,Style.stroke,18f);
            FillFrameBuckets(taskFrames,"Task frame ",206f,116f,12f,10f,3.5f,12f);
            FillFrameBuckets(drawerFrames,"Drawer frame ",480f,324f,16f,12f,4f,16f);
            holdFrameMat=new Material(Style.frameShader){name="Card hold V2 prism"};
            holdFrameMat.SetFloat("_GlowPadding",FramePadding);
            holdFrameMat.SetFloat("_GlowWidthPixels",Style.halo+2f);
            holdFrameMat.SetFloat("_PanelStrokeWidthPixels",Style.stroke+.5f);
            holdFrameMat.SetFloat("_PanelCornerRadiusPixels",18f);
            holdFrameMat.SetFloat("_Speed",Style.orbitSpeed*1.35f);
            holdFrameMat.SetFloat("_Activity",1f);
            holdFrameMat.SetFloat("_Complete",0f);
            holdFrameMat.SetFloat("_TrackLevel",.26f);
            holdFrameMat.SetFloat("_ArcLevel",1f);
            holdFrameMat.SetFloat("_GlowLevel",1.25f);
            holdFrameMat.SetColor("_ColorBusy",Style.preparingFrame);
        }
        internal Material HoldFrameMaterial(float w,float h,float progress)
        {
            if(!holdFrameMat) return null;
            float pad=FramePadding;
            holdFrameMat.SetVector("_PanelSize",new Vector4(w+2*pad,h+2*pad,0,0));
            holdFrameMat.SetFloat("_Progress",Mathf.Clamp01(progress));
            holdFrameMat.SetFloat("_FillStrength",Mathf.Lerp(0f,.22f,Mathf.Clamp01(progress)));
            return holdFrameMat;
        }
        internal Material AvmBackdropMaterial(Material template)
        {
            if(!template) return null;
            if(avmBackdropMat && avmBackdropSource==template) return avmBackdropMat;
            if(avmBackdropMat) Destroy(avmBackdropMat);
            avmBackdropSource=template;
            avmBackdropMat=new Material(template){name="AVM Card Backdrop Rounded"};
            avmBackdropMat.SetFloat("_Radius",18f);
            avmBackdropMat.SetFloat("_Feather",1.5f);
            avmBackdropMat.SetFloat("_UVRectX",0f);
            avmBackdropMat.SetFloat("_UVRectY",0f);
            avmBackdropMat.SetFloat("_UVRectW",1f);
            avmBackdropMat.SetFloat("_UVRectH",1f);
            avmBackdropMat.SetFloat("_UseUV1Rect",1f);
            return avmBackdropMat;
        }
        void FillFrameBuckets(Material[] target,string prefix,float w,float h,float pad,float halo,float stroke,float corner)
        {
            var colors=new[]{Style.queuedFrame,Style.preparingFrame,Style.readyFrame,Style.failedFrame};
            for(int i=0;i<target.Length;i++){
                var mat=target[i]=new Material(Style.frameShader){name=prefix+i};
                mat.SetVector("_PanelSize",new Vector4(w+2*pad,h+2*pad,0,0));
                mat.SetFloat("_GlowPadding",pad); mat.SetFloat("_GlowWidthPixels",halo);
                mat.SetFloat("_PanelStrokeWidthPixels",stroke); mat.SetFloat("_PanelCornerRadiusPixels",corner);
                mat.SetFloat("_Speed",Style.orbitSpeed); mat.SetFloat("_Activity",i==1 ? 1 : 0); mat.SetFloat("_Complete",i==2 ? 1 : 0);
                mat.SetFloat("_TrackLevel",i==0 ? .14f : i==3 ? .55f : .24f);
                mat.SetColor("_ColorBusy",colors[i]); if(i==2) mat.SetColor("_ColorDone",colors[i]);
            }
        }
        static Material PickFrame(Material[] bucket,SpatialCacheItem cache) => cache?.State switch {
            "queued"=>bucket[0], "buffering" or "ready_partial"=>bucket[1], "ready_full" when cache.Full=>bucket[2], "error"=>bucket[3], _=>null };
        public Material MaterialFor(SpatialCacheItem cache) => PickFrame(IsAvmGrid ? avmFrames : frames,cache);
        internal Material TaskMaterialFor(SpatialCacheItem cache) => PickFrame(taskFrames,cache);
        internal Material DrawerMaterialFor(SpatialCacheItem cache) => PickFrame(drawerFrames,cache);
        void Show()
        {
            string postSubmitSuggest = pendingPostSubmitSuggestQuery;
            pendingPostSubmitSuggestQuery = "";
            CloseSearchSuggestions();
            ClosePhoto(false);
            ClosePopup(); Clear(header);
            bool twoRowHeader = !InTasks && (UsesAvm || (Source == "bilibili" && State.Tab == "short"));
            Presentation.SetHeaderHeight(twoRowHeader ? Style.localHeader : Style.onlineHeader);
            Stretch(body);
            Box((RectTransform)Grid.transform,Style.gridInset,12,Style.panel.x-2*Style.gridInset,Style.panel.y-24);
            Grid.gameObject.SetActive(!InTasks); toastBox.SetAsLastSibling();
            if (tasksRoot)
            {
                savedTasksOffset = tasksScroll.content.anchoredPosition.y;
                tasksScroll.ClearCells();
                tasksRoot.gameObject.SetActive(false);
                Destroy(tasksRoot.gameObject);
                tasksRoot = null;
                tasksScroll = null;
                taskCells = null;
                capacityBar = null;
            }
            if(InTasks){info.gameObject.SetActive(false); if(retryButton) retryButton.gameObject.SetActive(false); BuildTasks();}
            else{
                ConfigureBrowserCells();
                BuildToolbar();
                if (!string.IsNullOrEmpty(postSubmitSuggest) && Source == "bilibili" &&
                    string.Equals(postSubmitSuggest, State.Search ?? "", StringComparison.OrdinalIgnoreCase))
                    RequestSearchSuggestions(postSubmitSuggest, delaySeconds: 0f);
                if(IsCacheTab) UpdateCached();
                else if(Source=="douyin" && !State.Loaded && State.Items.Count==0) TryHydrateDouyinCache(State);
                DrawGrid(true);
                if(!IsCacheTab && !State.Loaded && !State.Loading) Fetch(false);
            }
            rail.Refresh();
            UpdateServiceHint(Repository.Capabilities);
            ScheduleDouyinPrewarm();
        }
        bool IsCacheTab => State.Tab=="cache" || State.Tab=="favorites" || State.Tab=="converted" || State.Tab==AvmFolderBrowser.Recent;
        void UpdateCached()
        {
            var state=State;
            if (state.Tab == AvmFolderBrowser.Recent)
            {
                int before = state.Items.Count;
                state.Items.Clear();
                state.Items.AddRange(Repository.PcFolderRecentItems);
                state.Loaded = true;
                state.Message = "";
                if (visible && !InTasks && InPcRecent && !popover && header && header.childCount > 0 && before != state.Items.Count)
                {
                    Clear(header);
                    BuildToolbar();
                }
                return;
            }
            var rows=State.Tab=="favorites" ? Repository.Favorites :
                Repository.Jobs.Where(j=>State.Tab=="converted" ? j.Full : j.Full||j.HasOriginal).Select(j=>j.Media);
            state.Items.Clear(); state.Items.AddRange(rows.Where(m=>m.Source==Source && !m.IsPcLocalSource && AvmClient.Contains(m.Title+" "+m.Author,State.Search)).OrderBy(m=>m.Title)); state.Loaded=true;
            state.Message = State.Tab == "favorites" ? ""
                : !string.IsNullOrEmpty(Repository.ConnectionMessage) ? Repository.ConnectionMessage
                : (string.IsNullOrEmpty(Network.spatialOrigin) ? CatalogTransport.Error(-1) : "");
        }
        void JobsChanged()
        {
            if(!ready) return;
            rail.Refresh();
            if(Drawer && Drawer.IsOpen) Drawer.RefreshLiveState();
            if(!visible) return;
            if(InTasks){RefreshTasks(); return;}
            if(IsCacheTab){UpdateCached();DrawGrid(false);}
            else if (!InPcFolders) foreach(var card in VisibleCards) card.Refresh();
        }
        void DrawGrid(bool restore)
        {
            if(!visible || InTasks) return;
            Grid.totalCount=State.Items.Count;
            if(restore){Canvas.ForceUpdateCanvases(); Grid.RefillCells(0,false,State.Offset);}
            else Grid.RefreshItemCount();
            bool empty=State.Items.Count==0;
            bool hasMorePages=!empty ? false : (!State.Loading && string.IsNullOrEmpty(State.Message) && !string.IsNullOrEmpty(State.Next));
            info.rectTransform.SetAsLastSibling(); info.gameObject.SetActive(empty);
            info.text=State.Loading ? "正在载入…" : !string.IsNullOrEmpty(State.Message) ? State.Message :
                InPcRecent ? "暂无 PC 文件夹最近播放记录\n在「视频查看」中播放 PC 视频后会自动记录在这里" :
                InPcFolders ? State.Folders.EmptyMessage :
                hasMorePages ? "前几页暂无匹配内容" :
                State.Tab=="favorites" ? "头显本地收藏为空" : State.Tab=="favorite" ? "当前 B站账号收藏夹为空" : State.Tab=="history" ? "暂无观看历史" : State.Tab=="toview" ? "稍后再看为空" : State.Tab=="uploader" ? "该 UP主暂无公开投稿" : IsCacheTab ? "暂无可用缓存" : "没有匹配内容";
            if(retryButton)
            {
                bool showRetry=empty && !State.Loading && !string.IsNullOrEmpty(State.Message);
                bool showAction=showRetry || hasMorePages;
                retryButton.gameObject.SetActive(showAction);
                if(showAction)
                {
                    var btnLabel=retryButton.GetComponentInChildren<TMP_Text>(true);
                    if(btnLabel) btnLabel.text=hasMorePages ? "继续查找" : "重试";
                    retryButton.transform.SetAsLastSibling();
                }
            }
        }
        void OnEmptyActionClicked()
        {
            if (UsesSpatialList && Repository.Capabilities.SpatialStatus == ServiceAvailability.Offline)
            {
                RetryOfflineService();
                return;
            }
            if(!State.Loading && State.Items.Count==0 && string.IsNullOrEmpty(State.Message) && !string.IsNullOrEmpty(State.Next))
            {
                autoChainCount=0;
                Fetch(true);
                return;
            }
            Reload();
        }
        internal void RequestMoreShorts(CatalogBrowseState state)
        {
            if (!InTasks && Source == "bilibili" && state == State && state.Tab == "short" &&
                !state.Loading && !string.IsNullOrEmpty(state.Next) && Time.unscaledTime >= nextAppendRetryAt)
                Fetch(true);
        }

        void Fetch(bool append)
        {
            var state=State; if(state.Loading) return;
            if(!append) autoChainCount=0;
            var source=Source; int version=++state.Version; state.Loading=true;
            string cursor=append ? state.Next : "";
            DrawGrid(false); StartCoroutine(Load());
            IEnumerator Load()
            {
                CatalogPage page=null;
                string category=state.Tab;
                if(source=="local" || source == AvmFolderBrowser.Tab) yield return Repository.Avm.Browse(state,cursor,p=>page=p);
                else if(source=="douyin") yield return Repository.Douyin.Browse(state,append,p=>page=p);
                else yield return Repository.Bilibili.Browse(state,cursor,p=>page=p);
                if(state.Version!=version) yield break;
                if(page==null) page=new CatalogPage { Message="加载失败，点此重试" };
                state.Loading=false;
                bool failed=!string.IsNullOrEmpty(page.Message);
                if(append && failed)
                {
                    if (state == State && category == "short") pendingAutoStartShortRandom = false;
                    // Preserve already-loaded items and pagination cursor on transient page 2+ errors.
                    state.Loaded=true;
                    nextAppendRetryAt=Time.unscaledTime+2.5f;
                    if(source=="douyin")PlayerApp.GetVideoPlayerManager()?.OnDouyinPageAppended(state,0);
                    if(visible && !InTasks && state==State)
                    {
                        DrawGrid(false);
                        Feedback(page.Message);
                    }
                    yield break;
                }
                state.Loaded=!failed; state.Message=page.Message;
                bool resetScrollToTop=false;
                int added=0;
                List<string> updatedKeys=null;
                if(!append && source=="douyin" && !failed && page.Items.Count>0)
                {
                    bool wasManualRefresh=pendingDouyinScrollTop;
                    var previousItems=new List<CatalogMedia>(state.Items);
                    if(state.Tab=="recommend" && previousItems.Count>0)
                        DouyinClient.RememberExposedIds(previousItems);
                    var prevByKey=new Dictionary<string,CatalogMedia>(StringComparer.Ordinal);
                    foreach(var oldItem in previousItems)
                        if(oldItem!=null && !string.IsNullOrEmpty(oldItem.CanonicalKey))
                            prevByKey[oldItem.CanonicalKey]=oldItem;
                    var rebuilt=new List<CatalogMedia>();
                    var seenKeys=new HashSet<string>(StringComparer.Ordinal);
                    foreach(var freshItem in page.Items)
                    {
                        if(freshItem==null || string.IsNullOrEmpty(freshItem.CanonicalKey) || !seenKeys.Add(freshItem.CanonicalKey))
                            continue;
                        if(prevByKey.TryGetValue(freshItem.CanonicalKey,out var existingOld))
                            DouyinClient.MergeMedia(freshItem,existingOld);
                        else
                            added++;
                        rebuilt.Add(freshItem);
                    }
                    if(state.Tab=="recommend" && rebuilt.Count<16)
                    {
                        foreach(var oldItem in previousItems)
                        {
                            if(rebuilt.Count>=36) break;
                            if(oldItem==null || string.IsNullOrEmpty(oldItem.CanonicalKey) || !seenKeys.Add(oldItem.CanonicalKey))
                                continue;
                            if(DouyinClient.IsWatched(oldItem.Uri)) continue;
                            rebuilt.Add(oldItem);
                        }
                    }
                    state.Items.Clear();
                    state.Items.AddRange(rebuilt);
                    if(state.Items.Count>0) DouyinClient.SaveDiskCache(state.Tab,state.Items);
                    if(wasManualRefresh || state.Offset<=120f)
                    {
                        state.Offset=0f;
                        resetScrollToTop=true;
                    }
                    pendingDouyinScrollTop=false;
                    if(wasManualRefresh && visible && !InTasks && state==State)
                        Feedback(added>0 ? $"已刷新 {added} 条新作品" : "已刷新最新列表");
                }
                else
                {
                    if(!append && !(source=="douyin" && state.Items.Count>0)) state.Items.Clear();
                    if(source=="douyin" && !append) pendingDouyinScrollTop=false;
                    var byKey=new Dictionary<string,CatalogMedia>(StringComparer.Ordinal);
                    foreach(var existing in state.Items) byKey[existing.CanonicalKey]=existing;
                    foreach(var item in page.Items)
                    {
                        if(byKey.TryGetValue(item.CanonicalKey,out var existing))
                        {
                            if(source=="douyin" && DouyinClient.MergeMedia(existing,item))
                            {
                                updatedKeys??=new List<string>();
                                updatedKeys.Add(existing.CanonicalKey);
                            }
                            continue;
                        }
                        byKey[item.CanonicalKey]=item;
                        state.Items.Add(item);
                        added++;
                    }
                    if(updatedKeys!=null && visible && !InTasks && state==State)
                    {
                        var changedSet=new HashSet<string>(updatedKeys,StringComparer.Ordinal);
                        foreach(var card in VisibleCards)
                            if(card && card.Media!=null && changedSet.Contains(card.Media.CanonicalKey))
                                card.RefreshMetadata();
                        if(source=="douyin")
                            foreach(var key in updatedKeys)
                                if(byKey.TryGetValue(key,out var merged))
                                    OnDouyinMetadataUpdated(DouyinClient.VideoId(merged.Uri));
                    }
                }
                state.Next=(append && added==0 && page.Items.Count>0) ? "" : page.Next;
                if(append && source=="douyin"){
                    state.Next="more";
                    if(state.Items.Count>0) DouyinClient.SaveDiskCache(state.Tab,state.Items);
                    if(added==0)nextAppendRetryAt=Time.unscaledTime+3;
                    PlayerApp.GetVideoPlayerManager()?.OnDouyinPageAppended(state,added);
                }
                if (append && source == "bilibili" && category == "short")
                    PlayerApp.GetVideoPlayerManager()?.OnShortPageAppended(state, added);
                if(visible && !InTasks && state==State)
                {
                    if(!append && source=="bilibili" && category=="favorite" && Repository.Bilibili.FavoriteFolders.Count>0 && !popover && (!search || !search.isFocused))
                    {
                        bool folderValid = !string.IsNullOrEmpty(state.FavFolderId) &&
                            Repository.Bilibili.FavoriteFolders.Any(f => f.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) == state.FavFolderId);
                        if(!folderValid)
                            state.FavFolderId=Repository.Bilibili.FavoriteFolders[0].Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        Clear(header);
                        BuildToolbar();
                    }
                    if (source == "bilibili" && category == "uploader")
                    {
                        UpdateUploaderToolbarHeader();
                    }
                    if (source == AvmFolderBrowser.Tab)
                    {
                        Clear(header);
                        BuildToolbar();
                    }
                    DrawGrid(resetScrollToTop || (InPcFolders && state.Offset > 0));
                    if(source=="douyin") EnrichVisibleDouyinCards();
                    if(failed && (state.Items.Count>0 || page.Message!=CatalogTransport.Error(-1)))
                        Feedback(page.Message);
                    if(pendingAutoStartShortRandom && source=="bilibili" && category=="short")
                    {
                        if(!failed && state.Items.Count>0)
                        {
                            StartShortRandomStream();
                            yield break;
                        }
                        if (failed || string.IsNullOrEmpty(state.Next) || autoChainCount >= 3)
                            pendingAutoStartShortRandom = false;
                    }
                    // Prevent client-side filter pagination deadlock when fewer than one viewport of matches fit page 1.
                    if(!failed && !string.IsNullOrEmpty(state.Next) && state.Items.Count<ActiveColumns*2
                        && (source!="douyin" || added>0) && autoChainCount<3 && !state.Loading)
                    {
                        autoChainCount++;
                        Fetch(true);
                    }
                }
            }
        }
        public void Reload(){pendingAutoStartShortRandom=false; Drawer?.Close(); State.Invalidate(); Show();}
        internal void RefreshLocalFavorites()
        {
            foreach(var state in states.Where(pair=>pair.Key.StartsWith("local/")).Select(pair=>pair.Value))
                if(state.Selected("flags","favorite")) state.Invalidate();
            if(visible && Source=="local" && !State.Loaded && !State.Loading) Fetch(false);
        }
        public void OpenBilibiliUploader(CatalogMedia media)
        {
            if (media == null || media.Group != null ||
                !string.Equals(media.Source, "bilibili", StringComparison.OrdinalIgnoreCase))
                return;
            CloseSearchSuggestions();
            if (media.AuthorMid > 0)
            {
                OpenBilibiliUploader(media.AuthorMid, BilibiliClient.CleanAuthorDisplayName(media.Author), media.Avatar);
                return;
            }
            if (BilibiliClient.IsPgcUri(media.Uri))
            {
                Feedback("番剧/影视内容无 UP主投稿主页");
                return;
            }
            int resolveVer = ++uploaderResolveVersion;
            if (visible) Feedback("正在获取 UP主信息…");
            StartCoroutine(ResolveAndOpenUploader(media, resolveVer));
        }

        IEnumerator ResolveAndOpenUploader(CatalogMedia media, int resolveVer)
        {
            long mid = 0L;
            string name = "", avatar = "", err = "";
            yield return Repository.Bilibili.ResolveAuthorIdentity(media, (m, n, a, e) => { mid = m; name = n; avatar = a; err = e; });
            if (resolveVer != uploaderResolveVersion) yield break;
            if (mid <= 0)
            {
                Feedback(string.IsNullOrEmpty(err) ? "无法识别该视频的 UP主信息" : err);
                yield break;
            }
            OpenBilibiliUploader(mid, name, avatar);
        }

        public void OpenBilibiliUploader(long mid, string authorName, string avatarUrl)
        {
            if (mid <= 0) return;
            uploaderResolveVersion++;
            pendingAutoStartShortRandom = false;

            if (!InUploaderSpace)
            {
                if (Source == "bilibili" && !InTasks &&
                    tabs.TryGetValue("bilibili", out var curTab) && !string.IsNullOrEmpty(curTab) &&
                    !curTab.StartsWith("uploader:", StringComparison.Ordinal))
                {
                    uploaderReturnTab = curTab;
                    uploaderReturnOffset = visible && Grid ? Offset : (states.TryGetValue("bilibili/" + curTab, out var ps) ? ps.Offset : 0f);
                }
                else if (tabs.TryGetValue("bilibili", out var savedBiliTab) && !string.IsNullOrEmpty(savedBiliTab) &&
                         !savedBiliTab.StartsWith("uploader:", StringComparison.Ordinal))
                {
                    uploaderReturnTab = savedBiliTab;
                    uploaderReturnOffset = states.TryGetValue("bilibili/" + savedBiliTab, out var ps) ? ps.Offset : 0f;
                }
                else
                {
                    uploaderReturnTab = "recommend";
                    uploaderReturnOffset = 0f;
                }
            }

            Remember();
            InTasks = false;
            Source = "bilibili";
            string tabKey = "uploader:" + mid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            tabs["bilibili"] = tabKey;
            EnsureState();
            var upState = State;
            upState.Tab = "uploader";
            upState.UploaderMid = mid;
            if (string.IsNullOrEmpty(upState.UploaderOrder))
                upState.UploaderOrder = "pubdate";
            string cleanName = BilibiliClient.CleanAuthorDisplayName(authorName);
            if (!string.IsNullOrEmpty(cleanName) && string.IsNullOrEmpty(upState.UploaderName))
                upState.UploaderName = cleanName;
            if (!string.IsNullOrEmpty(avatarUrl) && string.IsNullOrEmpty(upState.UploaderAvatar))
                upState.UploaderAvatar = avatarUrl;

            var vm = PlayerApp.GetViewModel();
            if (vm != null && vm.CurrentView.Value?.ViewType != ViewModel.PlayerViewType.Search)
            {
                rebuildOnReturn = true;
                if (vm.CurrentView.Value?.IsFeedStream == true)
                {
                    vm.NavigateBack();
                    if (vm.CurrentView.Value?.ViewType != ViewModel.PlayerViewType.Search)
                        vm.SwitchToSearchView();
                }
                else
                {
                    vm.SwitchToSearchView();
                }
            }
            else
            {
                Show();
            }

            StartCoroutine(FetchUploaderCardForState(upState));
        }

        IEnumerator FetchUploaderCardForState(CatalogBrowseState upState)
        {
            if (upState == null || upState.UploaderMid <= 0) yield break;
            long mid = upState.UploaderMid;
            BilibiliUploaderCard card = null;
            yield return Repository.Bilibili.FetchUploaderCard(mid, c => card = c);
            if (card == null || upState.UploaderMid != mid) yield break;

            if (!string.IsNullOrEmpty(card.Name))
                upState.UploaderName = card.Name;
            if (!string.IsNullOrEmpty(card.Avatar))
            {
                upState.UploaderAvatar = card.Avatar;
                for (int i = 0; i < upState.Items.Count; i++)
                {
                    if (upState.Items[i] != null && upState.Items[i].AuthorMid == mid)
                        upState.Items[i].Avatar = card.Avatar;
                }
            }
            if (card.ArchiveCount >= 0)
                upState.UploaderArchiveCount = card.ArchiveCount;

            if (visible && InUploaderSpace && State == upState)
            {
                UpdateUploaderToolbarHeader();
                foreach (var c in VisibleCards)
                    if (c && c.Media != null && c.Media.AuthorMid == mid)
                        Network.BindCover(c.Avatar, upState.UploaderAvatar, Style.cardTemplate.Avatar.texture as Texture2D);
            }
        }

        public void ExitUploaderSpace()
        {
            if (!InUploaderSpace) return;
            uploaderResolveVersion++;
            Remember();
            string targetTab = string.IsNullOrEmpty(uploaderReturnTab) ||
                               uploaderReturnTab.StartsWith("uploader:", StringComparison.Ordinal)
                ? "recommend"
                : uploaderReturnTab;
            tabs["bilibili"] = targetTab;
            EnsureState();
            State.Offset = uploaderReturnOffset;
            Show();
        }

        public void Open(CatalogMedia media)
        {
            CloseSearchSuggestions();
            if (media.Source == AvmFolderBrowser.Photos)
            {
                if (InPhotos && media.PhotoId > 0 && State.Items.Contains(media)) OpenPhoto(media);
                return;
            }
            if (media.Group == AvmFolderBrowser.Tab)
            {
                if (InPcFolders && State.Folders.Enter(media, Offset)) Reload();
                return;
            }
            if(media.Group=="actresses"){SetDetailFilter("actress",media.Value); return;}
            if(media.Group=="collections"){State.Collection=media.Value; Reload(); return;}
            if (media.IsPcFile)
            {
                Play(media, part: media.FileId);
                return;
            }
            if(media.Source=="local" && media.MovieId>0){Drawer.Open(media); return;}
            Play(media);
        }
        public void StartShortRandomStream()
        {
            if (Source != "bilibili") Navigate("bilibili");
            if (State.Tab != "short") SelectTab("short");
            if (State.Items.Count > 0)
            {
                var history = Repository.Bilibili.ShortHistory;
                var pick = history.Pick(State.Items);
                if (!history.Seen(pick) || (string.IsNullOrEmpty(State.Next) &&
                    (pendingAutoStartShortRandom || State.Shorts == null)))
                {
                    Play(pick);
                    return;
                }
                if (!State.Loading && string.IsNullOrEmpty(State.Next)) State.Invalidate();
            }
            pendingAutoStartShortRandom = true;
            Feedback("正在按所选标签准备随机片单…");
            if (!State.Loading) Fetch(!string.IsNullOrEmpty(State.Next));
        }
        public void Play(CatalogMedia media,bool force2D=false,int part=-1,SpatialCacheItem explicitCache=null,bool force3D=false)
        {
            CloseSearchSuggestions();
            pendingAutoStartShortRandom = false;
            var item=explicitCache ?? Repository.Find(media);
            bool shortRandom = !InTasks && Source == "bilibili" && State?.Tab == "short";
            IReadOnlyList<CatalogMedia> playlist = InTasks
                ? VisiblePlayableTaskPlaylist()
                : State?.Items;
            PlayerApp.GetVideoPlayerManager().PlaySingleMedia(
                media, item, force2D, part, playlist,
                randomMode: shortRandom,
                randomBrowseState: shortRandom ? State : null, force3D: force3D,
                douyinState: Source=="douyin" && !InTasks && State.Next=="more" ? State : null);
        }
        public void Queue(CatalogMedia media)
        {
            if (!Repository.Capabilities.CanUseRtx3D)
            {
                Feedback(Repository.Capabilities.IsSpatialOnline ? Repository.Capabilities.ConversionError :
                    string.IsNullOrWhiteSpace(Network.spatialOrigin) ? "未配置 PC 3D 转换，可在设置中开启" : "PC 3D 转换当前离线");
                return;
            }
            Repository.Enqueue(media, Feedback);
        }
        public void Favorite(CatalogMedia media)
        {
            ToggleFavorite(media,Feedback);
        }
        internal void ToggleFavorite(CatalogMedia media,Action<string> done) =>
            Repository.ToggleFavorite(media,message=>{
                if(media!=null && media.Source=="local" && !media.IsPcLocalSource) RefreshLocalFavorites();
                done?.Invoke(message);
            });
        public void Feedback(string message)
        {
            if(!toast || string.IsNullOrEmpty(message)) return;
            if(visible && message==CatalogTransport.CacheFull)
            {
                if(Drawer!=null && Drawer.IsOpen) Drawer.Close();
                var panel=Popup("缓存空间不足",200);
                var prompt=PanelText(panel,"Capacity",message,Style.labelSize,Style.ink);
                Box(prompt.rectTransform,32,18,Style.panel.x-240,66);
                At(panel,"查看任务",()=>{ClosePopup();Navigate("tasks");},32,102,174,60,true);
                return;
            }
            toast.text=message; toastUntil=Time.unscaledTime+3;
            bool wasActive=toastBox.gameObject.activeSelf;
            toastBox.gameObject.SetActive(true); toastBox.SetAsLastSibling();
            if(!wasActive && toastGroup)
            {
                toastGroup.alpha=0f;
                toastFade.PlaySmooth(this, 0.14f, t => { if(toastGroup) toastGroup.alpha=t; });
            }
        }
        public bool CloseTopOverlay()
        {
            if (photo != null) { ClosePhoto(true); return true; }
            if (suggestBar) { DismissSearchSuggestions(); return true; }
            if(popover){ ClosePopup(); return true; }
            if(Drawer!=null && Drawer.DismissStep()) return true;
            if (visible && InPcFolders && State.Folders != null && !State.Folders.IsRoot)
            {
                BackToParentFolder();
                return true;
            }
            if(visible && !InTasks && Source=="local" && State.Tab=="collections" && !string.IsNullOrEmpty(State.Collection))
            {
                State.Collection="";
                Reload();
                return true;
            }
            if (visible && InUploaderSpace)
            {
                ExitUploaderSpace();
                return true;
            }
            if(visible && InTasks)
            {
                Navigate(Source);
                return true;
            }
            return false;
        }
        public void ClosePopup()
        {
            popoverFade.Stop(this);
            if(popoverBackdrop){ popoverBackdrop.gameObject.SetActive(false); Destroy(popoverBackdrop.gameObject); popoverBackdrop=null; }
            if(!popover)return;
            popover.gameObject.SetActive(false); Destroy(popover.gameObject); popover=null;
        }
        internal void BlockGrid(bool block)
        {
            var ray=mainCanvas.transform.parent.GetComponent<Oculus.Interaction.RayInteractable>(); if(ray) ray.enabled=!block;
            Grid.enabled=!block;
            Presentation.SetDrawerOpen(block);
        }
    }
}
