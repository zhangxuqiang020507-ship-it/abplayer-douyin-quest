using System;
using System.Collections.Generic;
using UnityEngine;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    public sealed partial class CatalogHomeView
    {
        static readonly (string key,string title,float width)[] DouyinTabs={
            ("recommend","推荐",96),("following","关注",96),("live","直播",96),
            ("collection","收藏",96)
        };
        bool returningFromDouyinLogin;
        bool douyinPrewarmScheduled;
        bool pendingDouyinScrollTop;
        float nextDouyinPanelPoll;
        float douyinDiskCacheFlushAt = -1f;
        string douyinDiskCacheFlushTab = "";

        internal void ScheduleDouyinPrewarm()
        {
            if(douyinPrewarmScheduled) return;
            douyinPrewarmScheduled=true;
            StartCoroutine(PrewarmDouyinDelayed());
        }
        System.Collections.IEnumerator PrewarmDouyinDelayed()
        {
            yield return new WaitForSecondsRealtime(0.4f);
            if(Repository?.Douyin!=null) yield return Repository.Douyin.PrewarmAsync();
        }

        void BuildDouyinBar()
        {
            float x=Style.inset,y=Style.toolbarCenterY-28;
            foreach(var tab in DouyinTabs){
                string key=tab.key;
                At(header,tab.title,()=>SelectTab(key),x,y,tab.width,56,State.Tab==key);
                x+=tab.width+12;
            }
            At(header,"刷新",RefreshDouyin,x,y,88,56);
            At(header,"登录 / 网页",()=>OpenDouyinPanel(State.Tab=="following"?1:State.Tab=="collection"?2:State.Tab=="live"?4:3),x+100,y,148,56);
            float left=x+264;
            search=CatalogWidgets.Input(header,State.Tab=="lookup"?State.Search:"",
                "搜作品或粘贴抖音分享链接",Style,query=>{
                    if(string.IsNullOrWhiteSpace(query))return;
                    Remember();
                    tabs["douyin"]="lookup";EnsureState();
                    State.Search=query.Trim();State.Invalidate();
                    Show();
                });
            Box((RectTransform)search.transform,left,Style.toolbarCenterY-Style.searchSize.y/2,
                Style.panel.x-Style.inset-left,Style.searchSize.y);
        }
        void RefreshDouyin()
        {
            if(State==null) return;
            pendingDouyinScrollTop=true;
            if(State.Loading)
            {
                Repository?.Douyin?.Cancel();
                State.Loading=false;
                State.Version++;
            }
            if(State.Items.Count>0)
            {
                Feedback("正在刷新…");
                Fetch(false);
                return;
            }
            Reload();
        }
        internal void TryHydrateDouyinCache(CatalogBrowseState state)
        {
            if(state==null || state.Items.Count>0 || state.Loaded) return;
            var cached=DouyinClient.LoadDiskCache(state.Tab);
            if(cached==null || cached.Count==0) return;
            state.Items.AddRange(cached);
            state.Next="more";
        }
        internal void RequestDouyinMetadataEnrichment(CatalogMedia media)
        {
            if(Repository?.Douyin==null || !DouyinClient.NeedsMetadataEnrichment(media)) return;
            Repository.Douyin.EnrichVisible(this, new[]{media}, OnDouyinMetadataUpdated);
        }
        internal void EnrichVisibleDouyinCards()
        {
            if(!visible || InTasks || Source!="douyin" || Repository?.Douyin==null) return;
            var targets=new List<CatalogMedia>();
            foreach(var card in VisibleCards){
                if(card && card.Media!=null && DouyinClient.NeedsMetadataEnrichment(card.Media))
                    targets.Add(card.Media);
            }
            if(targets.Count==0 && State!=null && State.Items.Count>0){
                int count=Math.Min(State.Items.Count, 12);
                for(int i=0;i<count;i++){
                    var item=State.Items[i];
                    if(DouyinClient.NeedsMetadataEnrichment(item)) targets.Add(item);
                }
            }
            if(targets.Count>0) Repository.Douyin.EnrichVisible(this, targets, OnDouyinMetadataUpdated);
        }
        internal void OnDouyinMetadataUpdated(string videoId)
        {
            string id=DouyinClient.VideoId(videoId);
            if(id.Length==0 || !DouyinClient.TryGetCachedMetadata(id, out var cached)) return;
            CatalogMedia latest=null;
            foreach(var pair in states){
                if(!pair.Key.StartsWith("douyin/",StringComparison.Ordinal)) continue;
                var items=pair.Value?.Items;
                if(items==null) continue;
                for(int i=0;i<items.Count;i++){
                    var item=items[i];
                    if(item!=null && DouyinClient.VideoId(item.Uri)==id){
                        DouyinClient.MergeMetadata(item,cached.Title,cached.Author,cached.Cover,cached.Duration,false,cached.Avatar);
                        if(latest==null) latest=item;
                    }
                }
            }
            if(visible && !InTasks && Source=="douyin"){
                foreach(var card in VisibleCards){
                    if(card && card.Media!=null && DouyinClient.VideoId(card.Media.Uri)==id){
                        DouyinClient.MergeMetadata(card.Media,cached.Title,cached.Author,cached.Cover,cached.Duration,false,cached.Avatar);
                        card.RefreshMetadata();
                        if(latest==null) latest=card.Media;
                    }
                }
                if(State!=null && State.Items.Count>0)
                {
                    douyinDiskCacheFlushTab = State.Tab;
                    douyinDiskCacheFlushAt = Time.realtimeSinceStartup + 1.2f;
                }
            }
            PlayerApp.GetVideoPlayerManager()?.SyncDouyinMetadata(id, cached, latest);
        }
        internal bool RequestMoreDouyin(CatalogBrowseState state)
        {
            if(InTasks || Source!="douyin" || state!=State || state.Next!="more")return false;
            if(!state.Loading)Fetch(true);
            return true;
        }
        void MoreDouyin(){
            if(State.Loading){Feedback("正在加载，请稍候");return;}
            if(!RequestMoreDouyin(State))Feedback("请先打开推荐、关注、抖音收藏或搜索作品");
            else Feedback("正在追加作品…");
        }
        void OpenDouyinLogin()=>OpenDouyinPanel(3);
        void OpenDouyinPanel(int section)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try{
                Repository.Douyin.Cancel();
                if(State.Loading)State.Invalidate();
                using var player=new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity=player.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge=new AndroidJavaClass("com.abplayer.xr.DouyinVrBridge");
                bridge.CallStatic("openPanel",activity,section);
                returningFromDouyinLogin=true;
                nextDouyinPanelPoll=Time.realtimeSinceStartup+.4f;
            }catch(Exception){returningFromDouyinLogin=false;Feedback("暂时无法打开登录窗口");}
#else
            Feedback("请在头显中登录抖音");
#endif
        }
        // Quest can keep the 2D panel and Unity resumed at the same time.
        void PollDouyinPanel()
        {
            if (douyinDiskCacheFlushAt > 0f && Time.realtimeSinceStartup >= douyinDiskCacheFlushAt)
            {
                douyinDiskCacheFlushAt = -1f;
                if (State != null && Source == "douyin" && State.Tab == douyinDiskCacheFlushTab && State.Items.Count > 0)
                    DouyinClient.SaveDiskCache(State.Tab, State.Items);
            }
#if UNITY_ANDROID && !UNITY_EDITOR
            if(!returningFromDouyinLogin || Time.realtimeSinceStartup<nextDouyinPanelPoll)return;
            nextDouyinPanelPoll=Time.realtimeSinceStartup+.4f;
            string data;
            string exportedCookies="";
            try{
                using var bridge=new AndroidJavaClass("com.abplayer.xr.DouyinVrBridge");
                exportedCookies=bridge.CallStatic<string>("takePanelCookies")??"";
                data=bridge.CallStatic<string>("takePanelResult")??"";
            }catch(Exception){returningFromDouyinLogin=false;Feedback("未接到栏目结果，请刷新");return;}

            bool cookiesChanged=false;
            if(!string.IsNullOrEmpty(exportedCookies)){
                bool cleared=string.Equals(exportedCookies,"__CLEARED__",StringComparison.Ordinal);
                cookiesChanged=Repository.Douyin.ApplyWebPanelCookies(cleared?"":exportedCookies,cleared);
                if(cookiesChanged){
                    foreach(var pair in states)if(pair.Key.StartsWith("douyin/",StringComparison.Ordinal))pair.Value.Invalidate();
                    if(string.IsNullOrEmpty(data) && visible && Source=="douyin" && !InTasks){
                        Show();
                        Feedback(cleared?"已清除抖音登录状态":"已同步抖音登录状态");
                    }
                }
            }
            if(string.IsNullOrEmpty(data))return;
            returningFromDouyinLogin=false;
            Repository.Douyin.Cancel();
            foreach(var pair in states)if(pair.Key.StartsWith("douyin/",StringComparison.Ordinal))pair.Value.Invalidate();
            if(data.Length>1 && data[0]>='0' && data[0]<='2'){
                var page=DouyinClient.Cards(data.Substring(1));
                if(page.Items.Count>0){
                    string tab=data[0]=='1'?"following":data[0]=='2'?"collection":"recommend";
                    DouyinClient.SaveDiskCache(tab, page.Items);
                    var result=new CatalogBrowseState{Tab=tab,Loaded=true,Next="more"};
                    result.Items.AddRange(page.Items);
                    tabs["douyin"]=tab;
                    states["douyin/"+tab]=result;
                    if(visible && Source=="douyin" && !InTasks){
                        Show();
                        EnrichVisibleDouyinCards();
                        Feedback("已同步 "+page.Items.Count+" 条作品");
                    }
                    return;
                }
            }
            if(visible && Source=="douyin" && !InTasks)
            {
                Show();
                if(cookiesChanged) Feedback(Repository.Douyin.IsLoggedIn?"已同步抖音登录状态":"已清除抖音登录状态");
            }
#endif
        }
    }
}
