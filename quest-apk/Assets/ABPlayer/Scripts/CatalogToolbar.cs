using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    public sealed partial class CatalogHomeView
    {
        static readonly (string id,string label)[] BiliTabs={("recommend","推荐"),("popular","热门"),("short","短视频"),("dynamic","动态"),("partition","分区"),("mine","我的")};
        static readonly (string id,string label)[] PersonalTabs={("history","历史"),("toview","稍后再看"),("favorite","B站账号收藏"),("cache","已缓存"),("favorites","头显本地收藏")};
        static readonly (string id,string label)[] LocalTabs={("movies","全部影片"),("recent","最近与续播"),("actresses","女优墙"),("collections","片单"),("converted","已转 3D")};
        static readonly (string id,string label)[] Flags={("favorite","收藏"),("unwatched","未看"),("subtitle","中字"),("uncensored","无码"),("hd4k","4K"),("vr","VR")};
        static readonly (string id,string label)[] Sorts={("added_desc","最近入库"),("date_desc","发行日期"),("rating_desc","评分最高"),("play_desc","播放最多"),("code_asc","番号升序"),("size_desc","体积最大"),("random","随机")};
        static readonly (string id,string label,string key)[] Dimensions={("actress","女优","actresses"),("genre","类型","genres"),("tag","标签","tags"),("series","系列","series"),("studio","片商","studios")};
        static readonly (string id,string label)[] Partitions={("129","舞蹈"),("3","音乐"),("1","动画"),("119","鬼畜"),("4","游戏"),("36","知识"),("188","科技"),("160","生活"),("155","时尚"),("211","美食"),("217","动物圈"),("181","影视"),("13","番剧")};
        public static readonly (string id,string label)[] ShortTags={("129","舞蹈"),("3","音乐"),("119","搞笑鬼畜"),("4","游戏"),("1","动画"),("217","萌宠"),("36","知识科技"),("160","生活美食")};
        static readonly (string id,string label)[] TaskFilters={("all","全部"),("active","进行中"),("rotating","自动回收"),("retained","已固定"),("error","失败")};
        static readonly (string id,string label)[] TaskSources={("all","全部来源"),("bilibili","B站"),("pc_folder","PC 文件夹"),("local","AVM 片匣")};
        static readonly (string id,string label)[] UploaderOrders={("pubdate","最新"),("click","最多播放"),("stow","最多收藏")};

        string[] pinnedTags;
        JObject Facets;
        bool loadingTags,loadingFacets;
        int facetIndex,facetPage,reconnectVersion;
        float nextTagsRetry;
        string taskStatusFilter="all", taskSourceFilter="all";
        OptimizedLoopVerticalScrollRect tasksScroll;
        float savedTasksOffset;
        TaskCells taskCells;
        TMP_Text taskEmpty;
        (int all, int active, int rotating, int retained, int error) taskCounts;
        bool? lastTasksShowAvmSource;
        CapacityBarHandle capacityBar;

        sealed class CapacityBarHandle
        {
            public Image bg;
            public TMP_Text title, subtitle, legend;
            public RectTransform retSeg, rotSeg;
            public float barW;
        }

        sealed class TaskRowHandle
        {
            public RectTransform root;
            public SpatialCacheItem job;
            public Image rim, status;
            public RawImage coverImg;
            public TMP_Text source, title, badge, detailTxt, pctTxt;
            public RectTransform progressTrack, progressFill;
            public readonly Button[] actions = new Button[3];
            public readonly TMP_Text[] labels = new TMP_Text[3];
            public float barW;
            public bool favorite;
        }

        sealed class TaskCells : BaseLoopScrollDataSource
        {
            readonly CatalogHomeView home;
            readonly Dictionary<Transform, TaskRowHandle> rows = new();
            public List<SpatialCacheItem> Items;
            public TaskCells(CatalogHomeView home, Transform poolRoot) : base(home,null,poolRoot) => this.home = home;

            public override GameObject GetObject(int index)
            {
                if (pool.Count != 0) return base.GetObject(index);
                var row = home.BuildTaskRow(parentPool);
                rows.Add(row.root, row);
                return row.root.gameObject;
            }

            public override void ProvideData(Transform cell, int index) =>
                home.BindTaskRow(rows[cell], Items[index]);

            public override void ReturnObject(Transform cell)
            {
                var row = rows[cell];
                home.Network.Covers.Unbind(row.coverImg);
                row.coverImg.texture = null;
                foreach (var action in row.actions) action.onClick.RemoveAllListeners();
                row.root.name = "Recycled task";
                row.job = null;
                base.ReturnObject(cell);
            }
        }

        Button At(Transform parent,string label,Action action,float x,float y,float w,float h,bool chosen=false)
        {
            var button=Button(parent,label,action,Style,chosen);
            Box((RectTransform)button.transform,x,y,w,h);return button;
        }
        bool lastToolbarCanShowTasks;

        bool ToolbarNeedsRebuildForCapabilities(ServiceCapabilitySnapshot caps) =>
            caps != null && caps.CanShowTasks != lastToolbarCanShowTasks;

        const float ChevronWidth = 12f, ChevronGap = 8f;

        void AddDropdownChevron(Button button, float width)
        {
            var label = button.GetComponentInChildren<TMP_Text>(true);
            float span = ChevronWidth + ChevronGap;
            label.rectTransform.offsetMax = new Vector2(-span, 0f);
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.overflowMode = SafeEllipsis(label.font);
            // Centre the label and its icon as one unit, including the selected folder name.
            var rect = Rect(button.transform, "DropdownChevron");
            rect.anchorMin = rect.anchorMax = new Vector2(.5f, .5f);
            rect.sizeDelta = new Vector2(ChevronWidth, ChevronWidth);
            rect.anchoredPosition = new Vector2((Mathf.Min(label.preferredWidth, width - span) + ChevronGap) * .5f, 0f);
            var icon = Surface(rect, label.color, false, Style.dropdownChevron);
            icon.preserveAspect = true;
            label.GetComponent<CatalogTagInk>().BindChevron(icon);
        }

        void BuildToolbar()
        {
            bool local=Source=="local";
            bool canShowTasks=Repository.Capabilities.CanShowTasks;
            lastToolbarCanShowTasks=canShowTasks;
            var rawEntries=local?LocalTabs:BiliTabs;
            var entries=rawEntries.Where(t => canShowTasks || (t.id != "cache" && t.id != "converted")).ToArray();
            float x=Style.inset, height=Style.tabSize.y, y=Style.toolbarCenterY-height/2;
            float debugReserve=0f;
#if ABPLAYER_FIELD_DEBUG
            debugReserve=FieldDebug.FieldDebugTopBarWidget.BrowseRightReserve;
#endif
            uploaderHeaderAvatar = null;
            uploaderHeaderTitle = null;
            if(Source=="douyin"){BuildDouyinBar();return;}
            if (InPcFolders)
            {
                search = null;
                BuildFolderToolbar(y, height, debugReserve);
                return;
            }
            if (InUploaderSpace)
            {
                search = null;
                BuildUploaderToolbar(y, height, debugReserve);
                return;
            }
            float searchW=local ? Style.searchSize.x*2/3 : Style.searchSize.x;
            float localActions=local ? 2*(Style.tabSize.x+Style.tabGap) : 0;
            float searchX=Style.panel.x-Style.inset-debugReserve-searchW-localActions;
            float tabGap = Style.tabGap;
            float tabFontSize = Style.labelSize;
            float minTabW = Style.tabSize.x;
            float tabPad = 30f;
            var personal = PersonalTabs.FirstOrDefault(t => t.id == State.Tab);

            var displayLabels = new string[entries.Length];
            var desiredWidths = new float[entries.Length];
            float totalDesired = 0f;
            for (int i = 0; i < entries.Length; i++)
            {
                var tab = entries[i];
                string displayLabel = tab.label;
                if (!local && tab.id == "partition")
                {
                    string pName = State.Tab == "partition" ? Partitions.FirstOrDefault(p => p.id == State.Partition).label : null;
                    displayLabel = string.IsNullOrEmpty(pName) ? "分区" : "分区·" + pName;
                }
                else if (!local && tab.id == "mine")
                {
                    string item = personal.label;
                    if (State.Tab == "favorite" && Repository.Bilibili.FavoriteFolders.Count > 0)
                    {
                        var folder = Repository.Bilibili.FavoriteFolders.FirstOrDefault(f =>
                            f.Id.ToString(CultureInfo.InvariantCulture) == State.FavFolderId) ?? Repository.Bilibili.FavoriteFolders[0];
                        if (!string.IsNullOrEmpty(folder?.Title))
                            item = "B站收藏·" + (folder.Title.Length > 4 ? folder.Title.Substring(0, 4) : folder.Title);
                    }
                    displayLabel = item == null ? "我的" : "我的·" + item;
                }
                displayLabels[i] = displayLabel;
                float arrow = tab.id is "partition" or "mine" ? ChevronWidth + ChevronGap : 0f;
                float dw = Mathf.Max(minTabW, displayLabel.Length * tabFontSize + tabPad + arrow);
                desiredWidths[i] = dw;
                totalDesired += dw;
            }

            bool switchFolders = !local && State.Tab == "favorite" && Repository.Bilibili.FavoriteFolders.Count > 1;
            float reservedWidth = switchFolders ? 182f + tabGap : 0f;
            float totalBudget = Mathf.Max(200f, searchX - x - tabGap * entries.Length - reservedWidth);
            float widthScale = totalDesired > totalBudget ? (totalBudget / totalDesired) : 1f;
            for (int i = 0; i < entries.Length; i++)
            {
                var tab = entries[i];
                string displayLabel = displayLabels[i];
                float w = desiredWidths[i] * widthScale;
                var tabBtn = At(header, displayLabel, () =>
                {
                    if (tab.id == "partition")
                    {
                        Choose("选择分区", Partitions, State.Tab == "partition" ? State.Partition : "", v => SelectPersonalPage("partition",v));
                        return;
                    }
                    if (tab.id == "mine")
                    {
                        var pages = PersonalTabs.Where(p => p.id != "cache" || Repository.Capabilities.CanShowTasks).ToArray();
                        Choose("我的", pages, State.Tab, page =>
                        {
                            if (page == "favorite" && Repository.Bilibili.FavoriteFolders.Count > 1) ChooseAccountFolder();
                            else SelectTab(page);
                        });
                        return;
                    }
                    SelectTab(tab.id);
                }, x, y, w, height, State.Tab == tab.id || (tab.id == "mine" && personal.id != null));
                tabBtn.name = tab.label;
                if ((tab.id is "partition" or "mine") && Style.dropdownChevron) AddDropdownChevron(tabBtn, w);
                x += w + tabGap;
            }
            if (switchFolders)
                At(header,"切换 B站收藏夹",ChooseAccountFolder,x,y,182f,height);
            string hint=State.Tab=="favorites" ? "搜索头显本地收藏" : State.Tab=="favorite" ? "搜索 B站账号收藏" : State.Tab=="cache" ? "搜索已缓存" : local ? "番号、片名或女优" : "搜 B站（支持拼音联想）或贴 BV 号";
            search=Input(header,State.Search,hint,Style,OnSearchSubmitted);
            if (!local)
            {
                search.onValueChanged.AddListener(OnBiliSearchValueChanged);
                search.onEndEdit.AddListener(OnBiliSearchEndEdit);
            }
            Box((RectTransform)search.transform,searchX,Style.toolbarCenterY-Style.searchSize.y/2,searchW,Style.searchSize.y);
            if (!string.IsNullOrEmpty(State.Search))
            {
                var clearBtn = PillButton(search.transform, "×", () => { ClearSearchSuggestions(clearSuppressed: true); State.Search = ""; Reload(); }, Style, false, true, 20f);
                clearBtn.name = "清除搜索";
                var cr = (RectTransform)clearBtn.transform;
                cr.anchorMin = cr.anchorMax = cr.pivot = new Vector2(1f, 0.5f);
                cr.anchoredPosition = new Vector2(-64f, 0f);
                cr.sizeDelta = new Vector2(40f, 40f);
            }
            Presentation.SetCancelPosition((RectTransform)search.transform);
            if(local)
            {
                float sortX=searchX+searchW+Style.tabGap;
                At(header,"排序",()=>Choose("排序",Sorts,State.Sort,v=>{if(State.Tab!="movies")SelectTab("movies");State.Sort=v;Reload();}),sortX,y,Style.tabSize.x,height);
                At(header,"筛选",()=>{facetPage=0;OpenFacets();},sortX+Style.tabSize.x+Style.tabGap,y,Style.tabSize.x,height);
                float flagsLeft=Style.panel.x-Style.inset-Flags.Length*110f;
                x=Style.inset;
                if (State.Tab == "collections" && !string.IsNullOrEmpty(State.Collection))
                {
                    const float backW = 148f;
                    var backCol = At(header, "← 返回片单", () => { State.Invalidate(resetCollection: true); Show(); }, x, 105, backW, height, true);
                    backCol.name = "返回片单";
                    x += backW + 14f;
                }
                // Surface any active detail/facet filters (actress, studio, series, genre, tag, and unlisted flags like leak) with one-click clear.
                foreach(var pair in State.Filters.ToArray())
                {
                    string fKey=pair.Key;
                    string prefix=fKey=="flags" ? "属性" : (Dimensions.FirstOrDefault(d=>d.id==fKey).label ?? fKey);
                    foreach(var val in pair.Value.ToArray())
                    {
                        if(fKey=="flags" && Flags.Any(fl=>fl.id==val)) continue;
                        string fVal=val;
                        string display=fKey=="flags" && val=="leak" ? "流出" : fVal;
                        string chipText=$"{prefix}:{display} ×";
                        float cw=Mathf.Clamp(chipText.Length*14f+26f,112f,220f);
                        if(x+cw>flagsLeft-14f) break;
                        var cb=At(header,chipText,()=>ToggleFilter(fKey,fVal),x,105,cw,height,true);
                        cb.GetComponentInChildren<TMP_Text>().fontSize=Style.smallSize-1f;
                        x+=cw+10f;
                    }
                }
                foreach(var tag in pinnedTags ?? Array.Empty<string>())
                {
                    if(State.Selected("tag",tag)) continue;
                    if(x+118f>flagsLeft-14f) break;
                    var b=At(header,tag,()=>ToggleFilter("tag",tag),x,105,118,height,false);
                    b.GetComponentInChildren<TMP_Text>().fontSize=Style.smallSize; x+=128;
                }
                float right=Style.panel.x-Style.inset;
                for(int i=Flags.Length-1;i>=0;i--){var flag=Flags[i];right-=110; At(header,flag.label,()=>ToggleFilter("flags",flag.id),right,105,Style.tabSize.x,height,State.Selected("flags",flag.id));}
                if(pinnedTags==null && !loadingTags && !string.IsNullOrWhiteSpace(Network.avmOrigin) && Time.unscaledTime>=nextTagsRetry)StartCoroutine(LoadTags());
            }
            else if (State.Tab == "short")
            {
                const float randomBtnW = 158f;
                float randomBtnX = Style.panel.x - Style.inset - randomBtnW;
                var startRandomBtn = At(header, "开始随机刷", StartShortRandomStream, randomBtnX, 105, randomBtnW, height, true);
                startRandomBtn.name = "开始随机刷";

                bool allSelected = !State.Filters.TryGetValue("short_tag", out var activeTags) || activeTags.Count == 0;
                float tagBudget = Mathf.Max(320f, randomBtnX - Style.inset - 18f);
                const float tagGap = 10f;
                var pillSpecs = new (string id, string label, bool chosen, float desiredW)[ShortTags.Length + 1];
                pillSpecs[0] = ("all", "随心刷", allSelected, 104f);
                float desiredSum = pillSpecs[0].desiredW;
                for (int i = 0; i < ShortTags.Length; i++)
                {
                    var st = ShortTags[i];
                    float dw = Mathf.Clamp(st.label.Length * 18.5f + 34f, 88f, 128f);
                    pillSpecs[i + 1] = (st.id, st.label, State.Selected("short_tag", st.id), dw);
                    desiredSum += dw;
                }
                float availForWidths = Mathf.Max(200f, tagBudget - tagGap * (pillSpecs.Length - 1));
                float pillScale = desiredSum > availForWidths ? (availForWidths / desiredSum) : 1f;
                float tx = Style.inset;
                for (int i = 0; i < pillSpecs.Length; i++)
                {
                    var sp = pillSpecs[i];
                    float pw = sp.desiredW * pillScale;
                    string tagId = sp.id;
                    var tb = At(header, sp.label, () =>
                    {
                        if (tagId == "all")
                        {
                            State.Filters.Remove("short_tag");
                        }
                        else
                        {
                            State.Toggle("short_tag", tagId);
                        }
                        Reload();
                    }, tx, 105, pw, height, sp.chosen);
                    tb.name = "标签_" + sp.label;
                    var lbl = tb.GetComponentInChildren<TMP_Text>(true);
                    if (lbl) lbl.fontSize = Style.smallSize;
                    tx += pw + tagGap;
                }
            }
#if ABPLAYER_FIELD_DEBUG
            FieldDebug.FieldDebugTopBarWidget.AttachBrowse(header,Style,y,height);
#endif
        }

        static string FormatUploaderHeaderText(CatalogBrowseState state)
        {
            string name = string.IsNullOrWhiteSpace(state?.UploaderName)
                ? (state != null && state.UploaderMid > 0 ? $"UP主 {state.UploaderMid}" : "UP主投稿")
                : state.UploaderName.Trim();
            int count = state != null ? state.UploaderArchiveCount : -1;
            return count >= 0 ? $"{name}  ·  共 {count} 个投稿" : name;
        }

        void UpdateUploaderToolbarHeader()
        {
            if (!InUploaderSpace) return;
            if (uploaderHeaderTitle)
                uploaderHeaderTitle.text = FormatUploaderHeaderText(State);
            if (uploaderHeaderAvatar && !string.IsNullOrEmpty(State.UploaderAvatar))
                Network.BindCover(uploaderHeaderAvatar, State.UploaderAvatar, Style.cardTemplate.Avatar.texture as Texture2D);
        }

        void BuildUploaderToolbar(float y, float height, float reserve)
        {
            float left = Style.inset;
            float right = Style.panel.x - Style.inset - reserve;

            var backBtn = At(header, "← 返回", ExitUploaderSpace, left, y, 118f, height, false);
            backBtn.name = "返回UP主列表";
            left += 134f;

            const float avatarSize = 42f;
            var avatarRect = Rect(header, "Uploader avatar");
            Box(avatarRect, left, Style.toolbarCenterY - avatarSize * 0.5f, avatarSize, avatarSize);
            uploaderHeaderAvatar = avatarRect.gameObject.AddComponent<RawImage>();
            uploaderHeaderAvatar.raycastTarget = false;
            if (Style.cardTemplate && Style.cardTemplate.Avatar)
                uploaderHeaderAvatar.material = Style.cardTemplate.Avatar.material;
            Network.BindCover(uploaderHeaderAvatar, State.UploaderAvatar, Style.cardTemplate ? Style.cardTemplate.Avatar.texture as Texture2D : null);
            left += avatarSize + 14f;

            const float sortGap = 12f;
            float[] sortWidths = { 94f, 126f, 126f };
            float sortTotalW = sortWidths[0] + sortWidths[1] + sortWidths[2] + sortGap * 2f;
            float sortX = right - sortTotalW;

            uploaderHeaderTitle = PanelText(header, "Uploader header", FormatUploaderHeaderText(State), Style.headingSize, Style.ink);
            if (Style.cardTemplate && Style.cardTemplate.Title)
                uploaderHeaderTitle.font = Style.cardTemplate.Title.font;
            uploaderHeaderTitle.textWrappingMode = TextWrappingModes.NoWrap;
            uploaderHeaderTitle.overflowMode = SafeEllipsis(uploaderHeaderTitle.font);
            Box(uploaderHeaderTitle.rectTransform, left, y - 4f, Mathf.Max(180f, sortX - left - 18f), height + 8f);

            string activeOrder = string.IsNullOrEmpty(State.UploaderOrder) ? "pubdate" : State.UploaderOrder;
            float sx = sortX;
            for (int i = 0; i < UploaderOrders.Length; i++)
            {
                var ord = UploaderOrders[i];
                float w = sortWidths[i];
                var btn = At(header, ord.label, () =>
                {
                    if (!InUploaderSpace || State.UploaderOrder == ord.id) return;
                    State.UploaderOrder = ord.id;
                    State.Invalidate();
                    Show();
                }, sx, y, w, height, activeOrder == ord.id);
                btn.name = "排序_" + ord.label;
                sx += w + sortGap;
            }
#if ABPLAYER_FIELD_DEBUG
            FieldDebug.FieldDebugTopBarWidget.AttachBrowse(header, Style, y, height);
#endif
        }
        IEnumerator LoadTags()
        {
            int stamp=reconnectVersion;
            loadingTags=true;
            JObject response=null;
            yield return Repository.Avm.Get("/api/tags",(json,_)=>response=json);
            if(stamp!=reconnectVersion) yield break;
            loadingTags=false;
            if(response==null) { nextTagsRetry=Time.unscaledTime+15f; yield break; }
            pinnedTags=(response["items"] as JArray ?? new JArray()).Select(v=>v.Type==JTokenType.String?(string)v:(string)v["name"]).Where(v=>!string.IsNullOrEmpty(v)).Take(8).ToArray();
            if(visible && Source=="local" && !InTasks && !popover && (!Drawer || !Drawer.IsOpen) && (!search || (!search.isFocused && search.text == (State.Search ?? "")))){Clear(header);BuildToolbar();}
        }
        void ChooseAccountFolder()
        {
            var choices = Repository.Bilibili.FavoriteFolders
                .Select(f => (f.Id.ToString(CultureInfo.InvariantCulture), $"{f.Title} ({f.MediaCount})")).ToArray();
            string current = State.Tab == "favorite" ? State.FavFolderId : "";
            Choose("选择 B站账号收藏夹", choices, current, id => SelectPersonalPage("favorite", id));
        }

        void SelectPersonalPage(string tab, string value)
        {
            // Resolve the choice before showing the page. Do not fetch the default category first.
            string key = "bilibili/" + tab;
            if (!states.TryGetValue(key, out var state)) states[key] = state = new CatalogBrowseState { Tab = tab };
            if (tab == "partition" ? state.Partition != value : state.FavFolderId != value)
            {
                state.Invalidate();
                if (tab == "partition") state.Partition = value;
                else
                {
                    state.FavFolderId = value;
                    state.Search = "";
                }
                if (state == State) { ClosePopup(); Show(); return; }
            }
            SelectTab(tab);
        }

        internal void SetDetailFilter(string field,string value)
        {
            Drawer.Close();
            if(Source!="local") { Source="local"; InTasks=false; }
            tabs["local"]="movies";
            EnsureState();
            State.Search="";
            State.Filters.Clear();
            State.Toggle(field,value);
            Reload();
        }
        void ToggleFilter(string field,string value)
        {
            if(State.Tab!="movies") { tabs[Source]="movies"; EnsureState(); }
            State.Toggle(field,value); Reload();
        }
        RectTransform Popup(string name,float h)
        {
            CloseSearchSuggestions();
            ClosePopup();
            popoverBackdrop=Rect(main,name+"遮罩");
            Stretch(popoverBackdrop);
            var scrim=Surface(popoverBackdrop,new Color(0f,0f,0f,.28f),true,null);
            var scrimBtn=AttachButton(popoverBackdrop,scrim);
            scrimBtn.onClick.AddListener(ClosePopup);
            popover=Rect(main,name);
            Box(popover,Style.inset,12,Style.panel.x-2*Style.inset,h);MenuSurface(popover,Style);
            popoverGroup=popover.gameObject.AddComponent<CanvasGroup>();
            popoverGroup.alpha=0f;
            popoverFade.PlaySmooth(this,0.14f,t=>{if(popoverGroup)popoverGroup.alpha=t;});
            At(popover,"关闭",ClosePopup,Style.panel.x-2*Style.inset-139,14,120,51);
            return popover;
        }
        void Choose(string name,(string id,string label)[] values,string selected,Action<string> use)
        {
            int maxLen = values.Length > 0 ? values.Max(v => (v.label ?? "").Length) : 0;
            int cols = maxLen > 7 ? 5 : 8;
            float panelInnerW = Style.panel.x - 2 * Style.inset - 48f;
            float cellPitch = panelInnerW / cols;
            float cellW = cellPitch - 18f;
            float pitch=Style.tabSize.y+14;
            var panel=Popup(name,80+Mathf.Max(1,Mathf.CeilToInt((float)values.Length/cols))*pitch);
            var label=PanelText(panel,"Title",name,Style.labelSize,Style.ink);Box(label.rectTransform,24,12,500,48);
            for(int i=0;i<values.Length;i++){var option=values[i];At(panel,option.label,()=>use(option.id),24+(i%cols)*cellPitch,68+(i/cols)*pitch,cellW,Style.tabSize.y,selected==option.id);}
        }
        void OpenFacets()
        {
            if(State.Tab!="movies")SelectTab("movies");
            if(Facets==null){
                var loading=Popup("筛选",100);
                var label=PanelText(loading,"State","正在读取筛选项…",Style.labelSize,Style.muted);
                Box(label.rectTransform,24,17,600,50);
                if(!loadingFacets)StartCoroutine(LoadFacets());
                return;
            }
            var dim=Dimensions[facetIndex];
            var values=(Facets[dim.key] as JArray ?? new JArray()).Select(v=>v.Type==JTokenType.Object?(string)v["name"]:(string)v).Where(v=>!string.IsNullOrEmpty(v)).ToList();
            const int batch=24;facetPage=Mathf.Clamp(facetPage,0,Mathf.Max(0,(values.Count-1)/batch));
            int count=Math.Min(batch,values.Count-facetPage*batch);
            var applied=State.Filters.SelectMany(pair=>pair.Value.Select(value=>(pair.Key,value))).ToList();
            float height=Style.tabSize.y,pitch=height+15;
            float selectionY=79+Mathf.Max(1,Mathf.CeilToInt(count/8f))*pitch;
            float footer=selectionY+(applied.Count>0?pitch:0)+8;
            var panel=Popup("筛选",footer+height+24);
            for(int i=0;i<Dimensions.Length;i++){int k=i;At(panel,Dimensions[i].label,()=>{facetIndex=k;facetPage=0;OpenFacets();},24+i*126,18,Style.tabSize.x,height,i==facetIndex);}
            if(count==0){
                var empty=PanelText(panel,"State","暂无可选"+dim.label,Style.smallSize,Style.muted);
                Box(empty.rectTransform,24,74,600,height);
            }
            float cell=(panel.rect.width-48)/8;
            for(int i=0;i<count;i++){
                string value=values[facetPage*batch+i];
                At(panel,value,()=>{State.Toggle(dim.id,value);OpenFacets();},24+i%8*cell,75+i/8*pitch,cell-15,height,State.Selected(dim.id,value));
            }
            if(applied.Count>0){
                var clip=Rect(panel,"已选条件");Box(clip,24,selectionY,panel.rect.width-48,height);
                Surface(clip,Color.clear);clip.gameObject.AddComponent<RectMask2D>();
                var row=Rect(clip,"选项");Box(row,0,0,clip.rect.width,height);
                var scroll=clip.gameObject.AddComponent<ScrollRect>();scroll.viewport=clip;scroll.content=row;scroll.vertical=false;
                scroll.movementType=ScrollRect.MovementType.Clamped;
                float x=0;
                foreach(var option in applied){
                    float width=Mathf.Clamp((option.value.Length+2)*Style.smallSize+35,95,260);
                    At(row,option.value+" ×",()=>{State.Toggle(option.Key,option.value);OpenFacets();},x,0,width,height,true);x+=width+12;
                }
                row.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal,Mathf.Max(x,clip.rect.width));
            }
            if(values.Count>batch){
                At(panel,"上一页",()=>{facetPage--;OpenFacets();},24,footer,123,height).interactable=facetPage>0;
                At(panel,"下一页",()=>{facetPage++;OpenFacets();},165,footer,123,height).interactable=(facetPage+1)*batch<values.Count;
            }
            At(panel,"清空条件",()=>{State.Filters.Clear();OpenFacets();},panel.rect.width-345,footer,146,height).interactable=applied.Count>0;
            At(panel,"应用筛选",Reload,panel.rect.width-174,footer,150,height,true);
        }
        IEnumerator LoadFacets()
        {
            int stamp=reconnectVersion;
            loadingFacets=true;
            string error=null;
            JObject loaded=null;
            yield return Repository.Avm.Get("/api/facets?limit=-1",(json,code)=>{loaded=json;if(json==null)error=CatalogTransport.Error(code);});
            if(stamp!=reconnectVersion) yield break;
            loadingFacets=false;
            Facets=loaded;
            if(!popover || popover.name!="筛选")yield break;
            if(Facets!=null){OpenFacets();yield break;}
            var panel=Popup("筛选",104);
            var label=PanelText(panel,"State",error,Style.labelSize,Style.muted);Box(label.rectTransform,24,18,panel.rect.width-380,52);
            At(panel,"重试",OpenFacets,panel.rect.width-265,19,105,Style.tabSize.y);
        }

        // ---------------- Global Tasks Page (Compressed Single-Row TopBar + Rotation/Retention Model) ----------------
        void BuildTasks()
        {
            taskCounts = default;
            lastTasksShowAvmSource = null;
            capacityBar=null;
            float width = Style.panel.x - 2 * Style.inset;
            const float listTop = 104f;
            float height = Style.panel.y - 52f;
            tasksRoot = Rect(body, "Task list");
            Box(tasksRoot, Style.inset, 26f, width, height);
            var hidden = Rect(tasksRoot, "Task pool");
            hidden.gameObject.SetActive(false);
            var vp = Rect(tasksRoot, "Tasks viewport");
            Box(vp, 0, listTop, width, height - listTop);
            Surface(vp, Color.clear, true);
            vp.gameObject.AddComponent<RectMask2D>().softness = new Vector2Int(0,10);
            tasksScroll = vp.gameObject.AddComponent<OptimizedLoopVerticalScrollRect>();
            tasksScroll.m_MovementType = LoopScrollRectBase.MovementType.Clamped;
            tasksScroll.m_ScrollSensitivity = 40f;
            tasksScroll.visibleRowsOnly = tasksScroll.recycleCellsInPlace = true;
            tasksScroll.viewport = vp;
            var content = Rect(vp, "Tasks content");
            content.anchorMin = new Vector2(0,1);
            content.anchorMax = content.pivot = new Vector2(1,1);
            content.sizeDelta = Vector2.zero;
            var grid = content.gameObject.AddComponent<GridLayoutGroup>();
            grid.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
            grid.constraintCount = 1;
            grid.cellSize = new Vector2(width,144f);
            grid.spacing = new Vector2(0,12f);
            grid.padding = new RectOffset(0,0,0,24);
            content.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            tasksScroll.content = content;
            taskCells = new TaskCells(this,hidden);
            tasksScroll.prefabSource = taskCells;
            tasksScroll.dataSource = taskCells;
            taskEmpty = PanelText(vp, "Empty", "", Style.titleSize, Style.muted, true);
            Box(taskEmpty.rectTransform, 0, 180f, width, 80f);
            RefreshTasks(rebuild: true);
        }

        bool IsTaskRetained(SpatialCacheItem j) => j.HasRetention && j.Retained;
        bool HasAnyAvmTasks(IEnumerable<SpatialCacheItem> jobs = null) =>
            (jobs ?? Repository.Jobs).Any(j => j.Media != null && j.Media.Source == "local" && !j.Media.IsPcLocalSource);
        bool ShouldShowTaskAvmSource(ServiceCapabilitySnapshot caps = null, IEnumerable<SpatialCacheItem> jobs = null) =>
            (caps ?? Repository.Capabilities).AvmEnabled || HasAnyAvmTasks(jobs);
        bool NormalizeTaskSourceFilter(ServiceCapabilitySnapshot caps = null, IEnumerable<SpatialCacheItem> jobs = null)
        {
            if (taskSourceFilter == "local" && !ShouldShowTaskAvmSource(caps, jobs))
            {
                taskSourceFilter = "all";
                savedTasksOffset = 0f;
                return true;
            }
            return false;
        }

        void BuildTaskTopBar()
        {
            Clear(header);
            var (allCount,activeCount,rotCount,retCount,errCount) = taskCounts;

            float x=Style.inset, h=Style.tabSize.y, y=Style.toolbarCenterY-h/2;
            foreach(var filter in TaskFilters)
            {
                int cnt=filter.id switch { "active"=>activeCount, "rotating"=>rotCount, "retained"=>retCount, "error"=>errCount, _=>allCount };
                string text=cnt>0 ? $"{filter.label} {cnt}" : filter.label;
                float w=Mathf.Clamp(text.Length*18f+36f,102f,164f);
                string fid=filter.id;
                var tab=At(header,text,()=>{taskStatusFilter=fid;savedTasksOffset=0;RefreshTasks(rebuild:true);},x,y,w,h,taskStatusFilter==fid);
                tab.name=filter.label;
                x+=w+18f;
            }

            float debugReserve=0f;
#if ABPLAYER_FIELD_DEBUG
            debugReserve=FieldDebug.FieldDebugTopBarWidget.BrowseRightReserve;
#endif
            float right=Style.panel.x-Style.inset-debugReserve;
            const float cleanW=286f, srcW=148f;
            var clean=At(header,"清理全部来源的未固定缓存",()=>Confirm(
                "清理全部来源的未固定缓存？\n此操作会清理所有来源（含 B站、PC 文件夹、AVM 片匣）的未固定 3D 缓存，不受当前来源筛选影响。\n已固定的缓存、观看历史、收藏与电脑原文件都会保留。",
                ()=>Repository.Clean(Feedback)),
                right-cleanW,y,cleanW,h);
            Presentation.SetCancelPosition((RectTransform)clean.transform);

            bool showAvmSource = ShouldShowTaskAvmSource();
            NormalizeTaskSourceFilter();
            lastTasksShowAvmSource = showAvmSource;
            var availableSources = showAvmSource ? TaskSources : TaskSources.Where(s => s.id != "local").ToArray();
            string srcLabel=availableSources.FirstOrDefault(s=>s.id==taskSourceFilter).label ?? "全部来源";
            var srcBtn=At(header,srcLabel,()=>Choose("任务来源",availableSources,taskSourceFilter,v=>{
                taskSourceFilter=v;savedTasksOffset=0;ClosePopup();RefreshTasks(rebuild:true);}),
                right-cleanW-18f-srcW,y,srcW,h,taskSourceFilter!="all");
            srcBtn.name="来源筛选";
#if ABPLAYER_FIELD_DEBUG
            FieldDebug.FieldDebugTopBarWidget.AttachBrowse(header,Style,y,h);
#endif
        }

        internal void ScrollTasksBy(float delta)
        {
            if(!tasksScroll || !tasksScroll.content) return;
            tasksScroll.velocity=Vector2.zero;
            tasksScroll.ScrollByDelta(new Vector2(0,delta));
            savedTasksOffset=tasksScroll.content.anchoredPosition.y;
        }

        void Confirm(string title,Action apply)
        {
            var panel=Popup(title,248);var label=PanelText(panel,"Action",title,Style.titleSize,Style.ink);
            label.textWrappingMode=TextWrappingModes.Normal; Box(label.rectTransform,32,16,1200,120);
            At(panel,"确认",()=>{ClosePopup();apply();},32,152,155,58,true);
            At(panel,"取消",ClosePopup,205,152,155,58);
        }

        TaskFilterProjection ProjectTask(SpatialCacheItem j) => new(
            source: j?.Media?.Source,
            isPcLocalSource: j?.Media?.IsPcLocalSource == true,
            state: j?.State,
            active: j?.Active == true,
            full: j?.Full == true,
            retained: j != null && IsTaskRetained(j),
            title: j?.Media?.Title);

        public List<CatalogMedia> VisiblePlayableTaskPlaylist()
        {
            var visible = taskCells?.Items ?? TaskPlaylistRules.FilterAndSort(Repository.Jobs, ProjectTask, taskStatusFilter, taskSourceFilter);
            return TaskPlaylistRules.BuildVisiblePlayablePlaylist(visible, ProjectTask, j => j.Media);
        }

        void RefreshTasks(bool rebuild = false)
        {
            if (!tasksScroll || taskCells == null) return;
            if (!rebuild) savedTasksOffset=tasksScroll.content.anchoredPosition.y;
            var allJobs=Repository.Jobs.ToList();
            bool showAvmSource = ShouldShowTaskAvmSource(jobs: allJobs);
            if (NormalizeTaskSourceFilter(jobs: allJobs)) rebuild = true;
            var filtered=TaskPlaylistRules.FilterAndSort(allJobs, ProjectTask, taskStatusFilter, taskSourceFilter);

            int activeCount = allJobs.Count(j => j.Active);
            int rotCount = allJobs.Count(j => j.Full && !IsTaskRetained(j));
            int retCount = allJobs.Count(j => j.Full && IsTaskRetained(j));
            int errCount = allJobs.Count(j => j.State == "error");
            var counts = (allJobs.Count, activeCount, rotCount, retCount, errCount);
            if (rebuild || counts != taskCounts || lastTasksShowAvmSource != showAvmSource)
            {
                taskCounts = counts;
                BuildTaskTopBar();
            }
            bool capacityVisible = Repository.HasCapacity && Repository.LimitBytes > 0;
            if (capacityBar == null || (capacityBar.barW > 0f) != capacityVisible)
            {
                if (capacityBar?.bg)
                {
                    capacityBar.bg.gameObject.SetActive(false);
                    Destroy(capacityBar.bg.gameObject);
                }
                BuildCapacityStrip(tasksRoot,Style.panel.x-2*Style.inset,allJobs);
            }
            else UpdateCapacityStripInPlace(allJobs);
            taskEmpty.gameObject.SetActive(filtered.Count == 0);
            if(filtered.Count==0)
            {
                taskEmpty.text=!string.IsNullOrEmpty(Repository.ConnectionMessage) ? Repository.ConnectionMessage
                    : string.IsNullOrEmpty(Network.spatialOrigin) ? CatalogTransport.Error(-1)
                    : allJobs.Count==0 ? "暂无转换任务与 3D 缓存"
                    : "当前筛选条件下暂无任务";
            }
            taskCells.Items = filtered;
            bool countChanged = tasksScroll.totalCount != filtered.Count;
            tasksScroll.totalCount = filtered.Count;
            if (rebuild || countChanged) tasksScroll.RefillCells(0,false,savedTasksOffset);
            else tasksScroll.RefreshCells();
        }

        void BuildCapacityStrip(RectTransform parent,float width,List<SpatialCacheItem> allJobs)
        {
            var strip=Rect(parent,"Capacity bar");
            Box(strip,0f,0f,width,86f);
            bool nearFull=Repository.HasCapacity && Repository.LimitBytes>0 && (Repository.RetainedBytes/Repository.LimitBytes)>.88;
            var bg = RoundedSurface(strip,nearFull ? new Color(.55f,.18f,.16f,.36f) : new Color(0f,0f,0f,.20f),22f,false);

            int activeCount=allJobs.Count(j=>j.Active);
            var title=PanelText(strip,"Capacity","PC 3D 缓存  "+(Repository.Capacity ?? "读取中…"),22f,Style.ink);
            title.font=Style.cardTemplate.Title.font;
            title.fontStyle=FontStyles.Bold;
            Box(title.rectTransform,22f,12f,540f,32f);

            string sub=nearFull
                ? "固定缓存接近容量上限，请在电脑的缓存管理中释放空间"
                : $"{activeCount} 个活跃转换 · 未固定的缓存会自动回收，可在电脑上固定";
            var subTxt=PanelText(strip,"Capacity subtitle",sub,16f,Style.muted);
            Box(subTxt.rectTransform,22f,48f,720f,26f);

            capacityBar = new CapacityBarHandle { bg = bg, title = title, subtitle = subTxt };

            if(Repository.HasCapacity && Repository.LimitBytes>0)
            {
                float barW=Mathf.Min(640f,width-780f);
                float barX=width-barW-24f;
                float retRatio=Mathf.Clamp01((float)(Repository.RetainedBytes/Repository.LimitBytes));
                float usedRatio=Mathf.Clamp01((float)(Repository.UsedBytes/Repository.LimitBytes));
                float rotRatio=Mathf.Max(0f,usedRatio-retRatio);

                var track=Rect(strip,"Capacity track");
                Box(track,barX,24f,barW,12f);
                Surface(track,new Color(1f,1f,1f,.22f),false,Style.Pill);
                var retSeg=Rect(track,"Retained segment");
                Box(retSeg,0f,0f,Mathf.Max(12f,barW*retRatio),12f);
                Surface(retSeg,Style.readyFrame,false,Style.Pill);
                retSeg.gameObject.SetActive(retRatio>.001f);

                var rotSeg=Rect(track,"Rotating segment");
                Box(rotSeg,barW*retRatio,0f,Mathf.Max(12f,barW*rotRatio),12f);
                Surface(rotSeg,Style.preparingFrame,false,Style.Pill);
                rotSeg.gameObject.SetActive(rotRatio>.001f);

                double rotBytes=Math.Max(0,Repository.UsedBytes-Repository.RetainedBytes);
                double freeBytes=Math.Max(0,Repository.LimitBytes-Repository.UsedBytes);
                string legend=string.Format(CultureInfo.InvariantCulture,
                    "固定缓存 {0:0.0} GB   ·   自动回收 {1:0.0} GB   ·   剩余 {2:0.0} GB",
                    Repository.RetainedBytes/1e9,rotBytes/1e9,freeBytes/1e9);
                var legTxt=PanelText(strip,"Capacity legend",legend,16f,Style.muted);
                legTxt.alignment=TextAlignmentOptions.MidlineRight;
                Box(legTxt.rectTransform,barX,46f,barW,26f);

                capacityBar.barW = barW;
                capacityBar.retSeg = retSeg;
                capacityBar.rotSeg = rotSeg;
                capacityBar.legend = legTxt;
            }
        }

        void UpdateCapacityStripInPlace(List<SpatialCacheItem> allJobs)
        {
            if (capacityBar == null) return;
            bool nearFull = Repository.HasCapacity && Repository.LimitBytes > 0 && (Repository.RetainedBytes / Repository.LimitBytes) > .88;
            if (capacityBar.bg) capacityBar.bg.color = nearFull ? new Color(.55f, .18f, .16f, .36f) : new Color(0f, 0f, 0f, .20f);
            if (capacityBar.title) capacityBar.title.text = "PC 3D 缓存  " + (Repository.Capacity ?? "读取中…");
            if (capacityBar.subtitle)
            {
                int activeCount = allJobs.Count(j => j.Active);
                capacityBar.subtitle.text = nearFull
                    ? "固定缓存接近容量上限，请在电脑的缓存管理中释放空间"
                    : $"{activeCount} 个活跃转换 · 未固定的缓存会自动回收，可在电脑上固定";
            }
            if (Repository.HasCapacity && Repository.LimitBytes > 0 && capacityBar.barW > 0f)
            {
                float retRatio = Mathf.Clamp01((float)(Repository.RetainedBytes / Repository.LimitBytes));
                float usedRatio = Mathf.Clamp01((float)(Repository.UsedBytes / Repository.LimitBytes));
                float rotRatio = Mathf.Max(0f, usedRatio - retRatio);
                if (capacityBar.retSeg)
                {
                    capacityBar.retSeg.gameObject.SetActive(retRatio > .001f);
                    Box(capacityBar.retSeg, 0f, 0f, Mathf.Max(12f, capacityBar.barW * retRatio), 12f);
                }
                if (capacityBar.rotSeg)
                {
                    capacityBar.rotSeg.gameObject.SetActive(rotRatio > .001f);
                    Box(capacityBar.rotSeg, capacityBar.barW * retRatio, 0f, Mathf.Max(12f, capacityBar.barW * rotRatio), 12f);
                }
                if (capacityBar.legend)
                {
                    double rotBytes = Math.Max(0, Repository.UsedBytes - Repository.RetainedBytes);
                    double freeBytes = Math.Max(0, Repository.LimitBytes - Repository.UsedBytes);
                    capacityBar.legend.text = string.Format(CultureInfo.InvariantCulture,
                        "固定缓存 {0:0.0} GB   ·   自动回收 {1:0.0} GB   ·   剩余 {2:0.0} GB",
                        Repository.RetainedBytes / 1e9, rotBytes / 1e9, freeBytes / 1e9);
                }
            }
        }

        void BindTaskRow(TaskRowHandle handle, SpatialCacheItem job)
        {
            bool retained = IsTaskRetained(job);
            bool fav = Repository.IsFavorite(job.Media);
            var prev = handle.job;
            handle.job = job;
            if (prev == null || prev.Media.Cover != job.Media.Cover || !handle.coverImg.texture ||
                handle.coverImg.texture == Texture2D.grayTexture)
                Network.BindCover(handle.coverImg, job.Media.Cover, null);
            handle.title.text = job.Media.Title;
            handle.source.text = job.Media.IsPcFile ? "PC 文件夹"
                : job.Media.IsDesktopLocalFile ? "电脑本地"
                : SourceName(job.Media.Source);
            handle.detailTxt.text = JobDetail(job, retained, fav);
            if (prev == null || prev.Id != job.Id || prev.State != job.State || prev.Full != job.Full ||
                prev.Realtime != job.Realtime ||
                prev.HasOriginal != job.HasOriginal || prev.HasRetention != job.HasRetention ||
                prev.Retained != job.Retained || handle.favorite != fav)
            {
                handle.root.name = "Task " + job.Id;
                handle.favorite = fav;
                LayoutTaskRow(handle, job, retained, fav);
            }
            if (handle.progressTrack.gameObject.activeSelf)
            {
                Box(handle.progressFill, 0f, 0f, Mathf.Max(10f, handle.barW * Mathf.Clamp01(job.Progress)), 10f);
                handle.pctTxt.text = $"{Mathf.FloorToInt(job.Progress * 100)}%";
            }
        }

        TaskRowHandle BuildTaskRow(Transform parent)
        {
            var row=Rect(parent,"Task");
            RoundedSurface(row,new Color(0f,0f,0f,.18f),22f,false);

            // Left: 16:9 Cover with native rounded material, V2 prism status frame, and source pill
            const float coverX=18f, coverY=14f, coverW=206f, coverH=116f;
            var coverHost=Rect(row,"Cover host");
            Box(coverHost,coverX,coverY,coverW,coverH);
            var rim=Rect(coverHost,"Optical frame");
            Box(rim,-12f,-12f,coverW+24f,coverH+24f);
            var rimImg=rim.gameObject.AddComponent<Image>();
            rimImg.raycastTarget=false;
            var coverImg=Rect(coverHost,"Cover").gameObject.AddComponent<RawImage>();
            Stretch(coverImg.rectTransform);
            coverImg.raycastTarget=false;
            coverImg.gameObject.AddComponent<RoundedCoverCropper>().Bind(coverImg,Style.cardTemplate.Cover.material,12f,1.5f);

            var srcBadge=Rect(coverHost,"Source badge");
            Box(srcBadge,8f,8f,92f,26f);
            Surface(srcBadge,new Color(1f,1f,1f,.84f),false,Style.labelSprite);
            var srcTxt=Text(srcBadge,"Text","",14f,Color.white,true);
            srcTxt.fontStyle=FontStyles.Bold;
            Stretch(srcTxt.rectTransform);

            var handle = new TaskRowHandle { root=row, coverImg=coverImg, source=srcTxt, rim=rimImg };
            handle.title = PanelText(row,"Title","",22f,Style.ink);
            handle.title.font = Style.cardTemplate.Title.font;
            handle.title.fontStyle = FontStyles.Bold;
            var stRect = Rect(row,"Status pill");
            handle.status = Surface(stRect,Color.white,false,Style.Pill);
            handle.badge = Text(stRect,"Text","",15f,Color.white,true);
            handle.badge.fontStyle = FontStyles.Bold;
            Stretch(handle.badge.rectTransform);
            handle.detailTxt = PanelText(row,"Detail","",17f,Color.white);
            handle.progressTrack = Rect(row,"Progress track");
            Surface(handle.progressTrack,new Color(1f,1f,1f,.22f),false,Style.Pill);
            handle.progressFill = Rect(handle.progressTrack,"Progress fill");
            Surface(handle.progressFill,Style.preparingFrame,false,Style.Pill);
            handle.pctTxt = PanelText(row,"Progress pct","",17f,Style.ink);
            handle.pctTxt.fontStyle = FontStyles.Bold;
            for (int i = 0; i < handle.actions.Length; ++i)
            {
                var button = PillButton(row, "Action", null, Style, false, false, 18f);
                handle.actions[i] = button;
                handle.labels[i] = button.GetComponentInChildren<TMP_Text>(true);
            }
            return handle;
        }

        void LayoutTaskRow(TaskRowHandle handle, SpatialCacheItem job, bool retained, bool fav)
        {
            handle.rim.material = TaskMaterialFor(job);
            handle.rim.enabled = TaskMaterialFor(job) != null;
            float actRight=Style.panel.x - 2 * Style.inset - 20f;
            const float actH=44f, actY=(144f-44f)*.5f, actGap=10f;
            int used = 0;
            foreach (var button in handle.actions) button.onClick.RemoveAllListeners();
            void AddRightBtn(string caption,float btnW,UnityEngine.Events.UnityAction onClick,bool selected=false)
            {
                actRight-=btnW;
                var b=handle.actions[used];
                b.gameObject.SetActive(true);
                b.name = caption;
                handle.labels[used++].text = caption;
                SetPillSelected(b,selected);
                b.onClick.AddListener(onClick);
                Box((RectTransform)b.transform,actRight,actY,btnW,actH);
                actRight-=actGap;
            }

            if(job.Active)
            {
                if (!job.Retained) AddRightBtn("取消任务",118f,()=>Repository.TaskAction(handle.job,"cancel",Feedback));
                AddRightBtn("先看 2D",106f,()=>Play(handle.job.Media,true,handle.job.Media.FileId,handle.job));
                if (job.Realtime)
                    AddRightBtn("边转边看 3D",148f,()=>Play(handle.job.Media,false,handle.job.Media.FileId,handle.job,force3D:true),true);
            }
            else if(job.State=="error")
            {
                if (!job.Retained) AddRightBtn("删除",88f,()=>Confirm("删除这条失败记录？",()=>Repository.TaskAction(job,"delete",Feedback)));
                AddRightBtn("重试",96f,()=>Repository.Enqueue(handle.job.Media,Feedback),true);
            }
            else
            {
                // Freeze the target when opening confirmation, even if the row is recycled before confirmation.
                if (!retained) AddRightBtn("删除",88f,()=>Confirm(
                    job.Media.IsPcLocalSource
                        ? "删除这部视频的 3D 缓存？\n不影响电脑原文件。"
                        : "删除这部视频的 3D 缓存？\n不影响账号收藏、头显本地收藏与 AVM 片匣原文件。",
                    ()=>Repository.TaskAction(job,"delete",Feedback)));
                if(!job.Media.IsPcLocalSource && (job.Full || job.HasOriginal))
                {
                    bool isAvm = job.Media.Source == "local" && job.Media.MovieId > 0;
                    string favCaption = isAvm ? (fav ? "已收藏" : "收藏") : (fav ? "已本地收藏" : "本地收藏");
                    AddRightBtn(favCaption, isAvm ? 122f : 136f, ()=>Favorite(handle.job.Media), fav);
                }
                if(job.Full)
                    AddRightBtn("播放 3D",118f,()=>Play(handle.job.Media,false,handle.job.Media.FileId,handle.job,force3D:true),true);
            }
            for (; used < handle.actions.Length; ++used)
            {
                handle.actions[used].name = "Action";
                handle.actions[used].gameObject.SetActive(false);
            }

            // Middle: Title + Status Badge + Stage/Error Details + Progress Bar
            const float midX=18f+206f+24f;
            float midW=Mathf.Max(260f,actRight-midX-18f);

            string stText=JobBadge(job,retained,fav);
            // Status pill lives at a fixed slot on the detail line: measuring the title with
            // GetPreferredValues before TMP has laid out (CJK fallback fonts) returned short widths and
            // dropped the pill on top of the title text.
            float badgeW=Mathf.Clamp(stText.Length*15f+32f,96f,210f);
            Box(handle.title.rectTransform,midX,18f,midW,34f);
            Box(handle.status.rectTransform,midX,61f,badgeW,28f);
            handle.status.color=job.State=="error" ? new Color(.88f,.26f,.22f,.72f)
                : job.Full ? (retained ? new Color(.06f,.78f,.56f,.68f) : new Color(.22f,.56f,.96f,.58f))
                : job.State is "buffering" or "ready_partial" ? new Color(.18f,.50f,1f,.66f)
                : new Color(1f,1f,1f,.22f);
            handle.badge.text=stText;
            handle.detailTxt.color = job.State=="error" ? new Color(1f,.72f,.68f,1f) : new Color(1f,1f,1f,.90f);
            Box(handle.detailTxt.rectTransform,midX+badgeW+14f,60f,Mathf.Max(120f,midW-badgeW-14f),30f);
            bool showProgress = job.State is "buffering" or "ready_partial";
            handle.progressTrack.gameObject.SetActive(showProgress);
            handle.pctTxt.gameObject.SetActive(showProgress);
            if(showProgress)
            {
                float barW=Mathf.Min(560f,midW-76f);
                Box(handle.progressTrack,midX,102f,barW,10f);
                Box(handle.pctTxt.rectTransform,midX+barW+14f,94f,62f,26f);
                handle.barW = barW;
            }
        }

        internal static string SourceName(string source) => source switch
        {
            "local" => "AVM 片匣",
            "bilibili" => "B站",
            "external" => "外部",
            _ => "其他"
        };

        static string JobBadge(SpatialCacheItem item,bool retained,bool fav)=>item.State switch {
            "queued"=>"等待 3D",
            "ready_partial" when item.Realtime=>"可边转边看 3D",
            "ready_partial" or "buffering"=>"3D 准备中",
            "ready_full"=>retained ? "缓存 3D ✓ · 已固定" : (item.HasRetention ? "缓存 3D ✓ · 自动回收" : "缓存 3D ✓"),
            "error"=>"准备失败",
            "paused"=>"已暂停",
            _=>item.State ?? ""
        };

        static string JobDetail(SpatialCacheItem item,bool retained,bool fav)
        {
            if(item.State=="error")
                return string.IsNullOrEmpty(item.Error) ? "转换失败，点击右侧重试或删除记录" : "失败原因：" + item.Error;
            if(item.Full)
            {
                string mode=retained ? "电脑已固定缓存" : (item.HasRetention ? "满容后自动回收" : "电脑未提供固定状态");
                var parts=new List<string> { mode };
                if(!string.IsNullOrEmpty(item.Layout)) parts.Add(item.Layout.ToUpperInvariant());
                if(!string.IsNullOrEmpty(item.QualityPreset)) parts.Add(item.QualityPreset=="quality" ? "精修画质" : "流畅边播");
                if(item.CacheBytes>0) parts.Add(string.Format(CultureInfo.InvariantCulture,"{0:0.0} GB",item.CacheBytes/1e9));
                return string.Join("  ·  ",parts);
            }
            string stage=item.Stage switch {
                "downloading"=>"下载源流中",
                "weak_net_caching"=>"弱网缓冲中",
                "rendering_prebuffer"=>"3D 预热中",
                "prewarmed"=>"已预热",
                "rendering_full"=>"完整转换中",
                "queued"=>"排队等待 GPU",
                _=>item.State=="queued" ? "排队等待前序任务" : "3D 转换处理中"
            };
            if(item.Duration>0 && item.Buffered>0)
                return $"{stage}  ·  已缓冲 {FormatDuration(item.Buffered)} / {FormatDuration(item.Duration)}";
            return stage;
        }

        static string FormatDuration(float seconds)
        {
            var span=TimeSpan.FromSeconds(Math.Max(0,Mathf.FloorToInt(seconds)));
            return span.TotalHours>=1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"m\:ss");
        }
    }
}
