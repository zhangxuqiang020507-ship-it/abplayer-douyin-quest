using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace ABPlayer
{
    // The Android profile supplies a bounded list of displayed works. Playback only
    // uses the unmodified, public mobile share rendition, without account headers.
    public sealed class DouyinClient
    {
        const string Agent="Mozilla/5.0 (Linux; Android 12; Quest 2) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Mobile Safari/537.36";
        const string DesktopAgent="Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36";
        const string Unavailable="该作品没有可用的公开分享视频，可能为图文、已下架或需要授权";
        const string LiveUnavailable="该直播间暂未开播或未能取得公开直播流，可点「打开栏目」在网页观看";
        internal const string FallbackTitle="无标题";
        internal const string FallbackAuthor="未知作者";
        const int MaxMetaCacheEntries=512;
        const int MaxEnrichConcurrency=5;
        const float FailedMetaCooldownSeconds=30f;
        static string cachedLiveTtwid="";

        internal readonly struct DouyinMeta
        {
            public readonly string Id, Title, Author, Cover, Avatar;
            public readonly float Duration;
            public DouyinMeta(string id,string title,string author,string cover,float duration,string avatar="")
            {
                Id=id??"";Title=title??"";Author=author??"";Cover=cover??"";Duration=duration;Avatar=avatar??"";
            }
            public bool HasUsefulData => !IsPlaceholderTitle(Title) || !IsPlaceholderAuthor(Author) || !string.IsNullOrEmpty(Cover) || !string.IsNullOrEmpty(Avatar) || Duration>0f;
        }

        static readonly Dictionary<string,DouyinMeta> metaCache=new(StringComparer.Ordinal);
        static readonly Queue<string> metaCacheOrder=new();
        static readonly Dictionary<string,float> failedMetaUntil=new(StringComparer.Ordinal);
        readonly struct CachedPlay{ public readonly PlaybackSourceDescriptor Desc; public readonly CatalogMedia Card; public readonly float ExpiresAt; public CachedPlay(PlaybackSourceDescriptor d,CatalogMedia c,float exp){Desc=d;Card=c;ExpiresAt=exp;} }
        static readonly Dictionary<string,CachedPlay> playCache=new(StringComparer.Ordinal);
        readonly HashSet<string> inFlightMeta=new(StringComparer.Ordinal);
        readonly Queue<string> pendingMetaIds=new();
        readonly HashSet<string> queuedMetaIds=new(StringComparer.Ordinal);
        Action<string> enrichCallback;
        int activeEnrichCount;
        int generation;
        internal static string VideoId(string input)
        {
            if(string.IsNullOrEmpty(input))return "";
            var match=Regex.Match(input.Trim(),@"^(?:https://(?:www\.douyin\.com/video/|www\.iesdouyin\.com/share/video/))?([0-9]{17,20})/?(?:[?#].*)?$");
            return match.Success?match.Groups[1].Value:"";
        }
        internal static string LiveRoomId(string input)
        {
            if(string.IsNullOrEmpty(input))return "";
            var match=Regex.Match(input.Trim(),@"^(?:live:|https://live\.douyin\.com/)([0-9]{6,15})/?(?:[?#].*)?$");
            return match.Success?match.Groups[1].Value:"";
        }
        static string SafeLiveStreamUrl(string raw)
        {
            if(string.IsNullOrEmpty(raw)||raw.Length>4096||!Uri.TryCreate(raw,UriKind.Absolute,out var u)
                ||(u.Scheme!="https" && u.Scheme!="http")||u.UserInfo.Length!=0)return "";
            string h=u.IdnHost.ToLowerInvariant();
            bool allowedHost=h.EndsWith(".douyincdn.com",StringComparison.Ordinal)
                ||h.EndsWith(".bytefcdnrd.com",StringComparison.Ordinal)
                ||h.EndsWith(".bytedance.com",StringComparison.Ordinal)
                ||h.EndsWith(".douyinvod.com",StringComparison.Ordinal);
            if(!allowedHost)return "";
            string path=u.AbsolutePath.ToLowerInvariant();
            if(!path.Contains(".m3u8") && !path.Contains(".flv"))return "";
            return u.Scheme=="http" ? "https://"+raw.Substring(7) : raw;
        }
        static bool IsUnsupportedImageFormat(string path)
        {
            if(string.IsNullOrEmpty(path))return false;
            string p=path.ToLowerInvariant();
            return p.EndsWith(".webp",StringComparison.Ordinal)
                || p.EndsWith(".avif",StringComparison.Ordinal)
                || p.EndsWith(".heic",StringComparison.Ordinal);
        }
        static bool IsBlurCover(string url) => !string.IsNullOrEmpty(url) && url.IndexOf("gaosi:",StringComparison.OrdinalIgnoreCase)>=0;
        static string PickBestImage(JArray urls)
        {
            if(urls==null)return "";
            string fallback="";
            foreach(var u in urls.Values<string>()){
                string safe=SafeUrl(u,true);
                if(safe.Length==0)continue;
                if(!IsBlurCover(safe))return safe;
                if(fallback.Length==0)fallback=safe;
            }
            return fallback;
        }
        static string SafeUrl(string raw,bool image)
        {
            if(string.IsNullOrEmpty(raw)||raw.Length>4096||!Uri.TryCreate(raw,UriKind.Absolute,out var u)
                ||u.Scheme!="https"||!u.IsDefaultPort||u.UserInfo.Length!=0)return "";
            if(image && IsUnsupportedImageFormat(u.AbsolutePath))return "";
            string h=u.IdnHost.ToLowerInvariant();
            bool allowed=image
                ? h.EndsWith(".douyinpic.com",StringComparison.Ordinal)
                  || h.EndsWith(".byteimg.com",StringComparison.Ordinal)
                  || h.EndsWith(".douyinstatic.com",StringComparison.Ordinal)
                  || h.EndsWith(".pstatp.com",StringComparison.Ordinal)
                : (h=="aweme.snssdk.com" && u.AbsolutePath.StartsWith("/aweme/v1/play",StringComparison.Ordinal))
                  || h.EndsWith(".douyinvod.com",StringComparison.Ordinal)
                  || h.EndsWith(".douyincdn.com",StringComparison.Ordinal)
                  || h.EndsWith(".bytevcloud.com",StringComparison.Ordinal)
                  || h.EndsWith(".zjcdn.com",StringComparison.Ordinal)
                  || h.EndsWith(".toutiaovod.com",StringComparison.Ordinal)
                  || h.EndsWith(".amemv.com",StringComparison.Ordinal)
                  || h.EndsWith(".ixigua.com",StringComparison.Ordinal);
            return allowed?raw:"";
        }
        static string Clip(string text,int limit)
        {
            string s=Regex.Replace((text??"").Trim(),@"\s+"," ");
            return s.Length>limit?s.Substring(0,limit):s;
        }
        static string CleanAuthor(string raw)
        {
            string s=Clip(raw,50).TrimStart('@').Trim();
            return IsPlaceholderAuthor(s)?"":s;
        }
        static string CleanTitle(string raw)
        {
            string s=Clip(raw,150);
            return IsPlaceholderTitle(s)?"":s;
        }
        internal static bool IsPlaceholderTitle(string title)
        {
            if(string.IsNullOrWhiteSpace(title))return true;
            string s=title.Trim();
            if(s==FallbackTitle||s=="抖音"||s=="抖音视频"||s=="视频"||s=="封面"||s=="视频封面"||s=="作品封面"||s=="未命名视频")return true;
            if(Regex.IsMatch(s,@"^(?:抖音作品\s*)?[0-9]{17,20}$"))return true;
            return false;
        }
        internal static bool IsPlaceholderAuthor(string author)
        {
            if(string.IsNullOrWhiteSpace(author))return true;
            string s=author.Trim().TrimStart('@').Trim();
            return s.Length==0||s==FallbackAuthor||s=="抖音"||s=="关注"||s=="已关注"||s=="互相关注"||s=="作者"||s=="登录";
        }
        internal static bool NeedsMetadataEnrichment(CatalogMedia media) =>
            media!=null && string.Equals(media.Source,"douyin",StringComparison.OrdinalIgnoreCase) &&
            VideoId(media.Uri).Length>0 && (IsPlaceholderTitle(media.Title) || IsPlaceholderAuthor(media.Author) || string.IsNullOrEmpty(media.Avatar) || string.IsNullOrEmpty(media.Cover) || IsBlurCover(media.Cover));
        internal static void ClearMetaCacheForTests()
        {
            metaCache.Clear();metaCacheOrder.Clear();failedMetaUntil.Clear();playCache.Clear();
        }
        internal static void CacheMetadata(string id,string title,string author,string cover,float duration=0f,string avatar="")
        {
            id=VideoId(id);
            if(id.Length==0)return;
            string t=CleanTitle(title);
            string a=CleanAuthor(author);
            string c=SafeUrl(cover,true);
            string av=SafeUrl(avatar,true);
            if(metaCache.TryGetValue(id,out var prev)){
                if(t.Length==0)t=prev.Title;
                if(a.Length==0)a=prev.Author;
                if(c.Length==0)c=prev.Cover;
                if(av.Length==0)av=prev.Avatar;
                if(duration<=0f)duration=prev.Duration;
            }else{
                metaCacheOrder.Enqueue(id);
                while(metaCacheOrder.Count>MaxMetaCacheEntries){
                    string oldest=metaCacheOrder.Dequeue();
                    metaCache.Remove(oldest);
                }
            }
            var merged=new DouyinMeta(id,t,a,c,duration,av);
            if(merged.HasUsefulData)metaCache[id]=merged;
        }
        internal static bool TryGetCachedMetadata(string id,out DouyinMeta meta)
        {
            id=VideoId(id);
            if(id.Length>0 && metaCache.TryGetValue(id,out meta))return true;
            meta=default;
            return false;
        }
        internal static bool MergeMetadata(CatalogMedia target,string title,string author,string cover,float duration=0f,bool authoritative=false)
            => MergeMetadata(target,title,author,cover,duration,authoritative,"");
        internal static bool MergeMetadata(CatalogMedia target,string title,string author,string cover,float duration,bool authoritative,string avatar)
        {
            if(target==null)return false;
            bool changed=false;
            string cleanTitle=CleanTitle(title);
            if(cleanTitle.Length>0 && (IsPlaceholderTitle(target.Title) || (authoritative && !string.Equals(target.Title,cleanTitle,StringComparison.Ordinal)))){
                target.Title=cleanTitle;changed=true;
            }else if(string.IsNullOrWhiteSpace(target.Title) && string.Equals(target.Source,"douyin",StringComparison.OrdinalIgnoreCase)){
                target.Title=FallbackTitle;changed=true;
            }
            string cleanAuthor=CleanAuthor(author);
            if(cleanAuthor.Length>0 && (IsPlaceholderAuthor(target.Author) || (authoritative && !string.Equals(target.Author,cleanAuthor,StringComparison.Ordinal)))){
                target.Author=cleanAuthor;changed=true;
            }else if(string.IsNullOrWhiteSpace(target.Author) && string.Equals(target.Source,"douyin",StringComparison.OrdinalIgnoreCase)){
                target.Author=FallbackAuthor;changed=true;
            }
            string safeCover=SafeUrl(cover,true);
            if(safeCover.Length>0 && (string.IsNullOrEmpty(target.Cover) || (IsBlurCover(target.Cover) && !IsBlurCover(safeCover)) || (authoritative && !IsBlurCover(safeCover) && !string.Equals(target.Cover,safeCover,StringComparison.Ordinal)))){
                target.Cover=safeCover;changed=true;
            }
            string safeAvatar=SafeUrl(avatar,true);
            if(safeAvatar.Length>0 && (string.IsNullOrEmpty(target.Avatar) || (authoritative && !string.Equals(target.Avatar,safeAvatar,StringComparison.Ordinal)))){
                target.Avatar=safeAvatar;changed=true;
            }
            if(duration>0f && (target.Duration<=0f || (authoritative && Math.Abs(target.Duration-duration)>0.5f))){
                target.Duration=duration;changed=true;
            }
            if(string.Equals(target.Source,"douyin",StringComparison.OrdinalIgnoreCase)){
                CacheMetadata(target.Uri,target.Title,target.Author,target.Cover,target.Duration,target.Avatar);
            }
            return changed;
        }
        internal static bool MergeMedia(CatalogMedia target,CatalogMedia incoming,bool authoritative=false)
        {
            if(target==null||incoming==null||ReferenceEquals(target,incoming))return false;
            return MergeMetadata(target,incoming.Title,incoming.Author,incoming.Cover,incoming.Duration,authoritative,incoming.Avatar);
        }
        static string ExtractAuthorAvatar(JObject authorObj)
        {
            if(authorObj==null)return "";
            foreach(string field in new[]{"avatar_thumb","avatar_medium","avatar_larger"}){
                var urls=(authorObj[field] as JObject)?["url_list"] as JArray;
                if(urls==null)continue;
                foreach(var u in urls.Values<string>()){
                    string safe=SafeUrl(u,true);
                    if(safe.Length>0)return safe;
                }
            }
            return "";
        }
        static CatalogMedia Card(string id,string title,string author,string cover,float duration=0,string avatar="")
        {
            string t=CleanTitle(title);
            string a=CleanAuthor(author);
            string c=SafeUrl(cover,true);
            string av=SafeUrl(avatar,true);
            if(TryGetCachedMetadata(id,out var cached)){
                if(t.Length==0)t=cached.Title;
                if(a.Length==0)a=cached.Author;
                if(c.Length==0)c=cached.Cover;
                if(av.Length==0)av=cached.Avatar;
                if(duration<=0f)duration=cached.Duration;
            }
            CacheMetadata(id,t,a,c,duration,av);
            return new CatalogMedia{Source="douyin",Uri="https://www.douyin.com/video/"+id,
                Title=t.Length>0?t:FallbackTitle,
                Author=a.Length>0?a:FallbackAuthor,Cover=c,
                Avatar=av,Duration=duration,Projection="flat",Layout="mono"};
        }
        static CatalogMedia LiveCard(string rid,string title,string author,string cover,string avatar="")
        {
            string t=CleanTitle(title);
            string a=CleanAuthor(author);
            string c=SafeUrl(cover,true);
            string av=SafeUrl(avatar,true);
            return new CatalogMedia{Source="douyin",Uri="https://live.douyin.com/"+rid,
                Title=t.Length>0?t:"抖音直播 "+rid,
                Author=a.Length>0?a:"抖音主播",Cover=c,
                Avatar=av,Duration=0f,Projection="flat",Layout="mono"};
        }
        internal static CatalogPage Cards(string json)
        {
            var page=new CatalogPage();
            var byId=new Dictionary<string,CatalogMedia>(StringComparer.Ordinal);
            try{
                foreach(var row in JArray.Parse(json).OfType<JObject>().Take(48)){
                    string rawId=(string)row["id"]??"";
                    string liveRid=LiveRoomId(rawId);
                    string title=(string)row["title"];
                    string author=(string)row["author"];
                    string cover=(string)row["cover"];
                    string avatar=(string)row["avatar"];
                    if(liveRid.Length>0){
                        string key="live:"+liveRid;
                        if(byId.TryGetValue(key,out var existingLive)){
                            MergeMetadata(existingLive,title,author,cover,0f,false,avatar);
                            continue;
                        }
                        var liveCard=LiveCard(liveRid,title,author,cover,avatar);
                        byId[key]=liveCard;
                        page.Items.Add(liveCard);
                        continue;
                    }
                    string id=VideoId(rawId);
                    if(id=="")continue;
                    if(byId.TryGetValue(id,out var existing)){
                        MergeMetadata(existing,title,author,cover,0f,false,avatar);
                        continue;
                    }
                    var card=Card(id,title,author,cover,0f,avatar);
                    byId[id]=card;
                    page.Items.Add(card);
                }
            }catch(Exception){page.Items.Clear();}
            return page;
        }
        static JObject FindShareItem(string html,string id)
        {
            if(string.IsNullOrEmpty(html)||VideoId(id)!=id||id.Length==0)return null;
            try{
                var mark=Regex.Match(html,@"window\._ROUTER_DATA\s*=\s*");
                if(!mark.Success)return null;
                using var reader=new JsonTextReader(new StringReader(html.Substring(mark.Index+mark.Length))){
                    DateParseHandling=DateParseHandling.None,MaxDepth=80};
                var loaders=JObject.Load(reader)["loaderData"] as JObject;
                if(loaders==null)return null;
                foreach(var node in loaders.Properties()){
                    if(node.Value is not JObject entry || entry["videoInfoRes"] is not JObject info ||
                        info["item_list"] is not JArray items || (int?)info["status_code"]!=0)continue;
                    foreach(var item in items.OfType<JObject>()){
                        if((string)item["aweme_id"]==id)return item;
                    }
                }
            }catch(Exception){}
            return null;
        }
        internal static bool TryParseShareMetadata(string html,string id,out DouyinMeta meta)
        {
            meta=default;
            var item=FindShareItem(html,id);
            if(item==null)return false;
            string desc=CleanTitle((string)item["desc"]);
            var authorObj=item["author"] as JObject;
            string author=CleanAuthor((string)authorObj?["nickname"]);
            string avatar=ExtractAuthorAvatar(authorObj);
            var video=item["video"] as JObject;
            var covers=(video?["cover"] as JObject)?["url_list"] as JArray;
            string cover=PickBestImage(covers);
            if(cover.Length==0) cover=PickBestImage((video?["origin_cover"] as JObject)?["url_list"] as JArray);
            float duration=((float?)video?["duration"]??0f)/1000f;
            meta=new DouyinMeta(id,desc,author,cover,duration,avatar);
            if(meta.HasUsefulData)CacheMetadata(id,desc,author,cover,duration,avatar);
            return meta.HasUsefulData;
        }
        internal static PlaybackSourceDescriptor ParseShare(string html,string id,out CatalogMedia card)
        {
            card=null;
            var error=new PlaybackSourceDescriptor{Source="douyin",Error=Unavailable};
            var item=FindShareItem(html,id);
            if(item==null)return error;
            try{
                var authorObj=item["author"] as JObject;
                string author=(string)authorObj?["nickname"];
                string avatar=ExtractAuthorAvatar(authorObj);
                var video=item["video"] as JObject;
                var covers=(video?["cover"] as JObject)?["url_list"] as JArray;
                string cover=PickBestImage(covers);
                if(cover.Length==0) cover=PickBestImage((video?["origin_cover"] as JObject)?["url_list"] as JArray);
                float duration=((float?)video?["duration"]??0f)/1000f;
                CacheMetadata(id,(string)item["desc"],author,cover,duration,avatar);
                if(item["images"] is JArray images && images.Count>0)
                    return new PlaybackSourceDescriptor{Source="douyin",Error="该作品为抖音图文内容，暂不支持视频播放"};
                if(video==null || video["play_addr"] is not JObject addr || addr["url_list"] is not JArray urls)return error;
                var src=urls.Values<string>().Select(s=>SafeUrl(s,false)).FirstOrDefault(s=>s.Length>0);
                if(string.IsNullOrEmpty(src))return error;
                card=Card(id,(string)item["desc"],author,cover,duration,avatar);
                var result=PlaybackSourceDescriptor.FromSingleUrl(card.CanonicalKey,"douyin",src,
                    new Dictionary<string,string>{{"User-Agent",Agent}},seekable:true,bypassCache:true,mimeType:"video/mp4");
                result.AllowPcRtx3D=false;
                result.DurationSeconds=card.Duration;
                result.Title=card.Title;result.Author=card.Author;result.CoverUrl=card.Cover;
                result.AuthorAvatarUrl=card.Avatar;
                result.ViewType="flat";result.StereoMode="mono";
                return result;
            }catch(Exception){card=null;}
            return error;
        }
        static IEnumerator Resolve(string id,Action<PlaybackSourceDescriptor,CatalogMedia> done)
        {
            if(id.Length==0){done(new PlaybackSourceDescriptor{Source="douyin",Error="抖音作品编号无效"},null);yield break;}
            if(playCache.TryGetValue(id,out var hit) && Time.realtimeSinceStartup<hit.ExpiresAt && hit.Desc!=null && hit.Desc.HasVideo){
                done(hit.Desc,hit.Card);
                yield break;
            }
            using var request=UnityWebRequest.Get("https://www.iesdouyin.com/share/video/"+id+"/");
            request.timeout=10;request.redirectLimit=4;
            request.SetRequestHeader("User-Agent",Agent);
            yield return request.SendWebRequest();
            if(request.result!=UnityWebRequest.Result.Success || request.downloadedBytes>3000000){
                done(new PlaybackSourceDescriptor{Source="douyin",Error="无法读取抖音公开分享页，请检查网络或更换作品"},null);
                yield break;
            }
            var descriptor=ParseShare(request.downloadHandler.text,id,out var card);
            if(descriptor!=null && descriptor.HasVideo && card!=null)
                playCache[id]=new CachedPlay(descriptor,card,Time.realtimeSinceStartup+180f);
            done(descriptor,card);
        }
        internal static PlaybackSourceDescriptor ParseLiveRoom(string html,string rid,out CatalogMedia card)
        {
            card=null;
            var error=new PlaybackSourceDescriptor{Source="douyin",Error=LiveUnavailable};
            if(string.IsNullOrEmpty(html)||LiveRoomId("live:"+rid)!=rid)return error;
            try{
                string clean=html.Replace("\\\"","\"").Replace("\\/","/").Replace("\\u0026","&");
                string streamUrl="";
                bool isHls=false;
                foreach(string quality in new[]{"FULL_HD1","HD1","SD1","SD2","ORIGIN"}){
                    var m=Regex.Match(clean,@""""+quality+@"""\s*:\s*""(https?://[^""]+?\.m3u8[^""]*)""");
                    if(m.Success){
                        string cand=SafeLiveStreamUrl(m.Groups[1].Value);
                        if(cand.Length>0){streamUrl=cand;isHls=true;break;}
                    }
                }
                if(streamUrl.Length==0){
                    var m=Regex.Match(clean,@"""hls_pull_url""\s*:\s*""(https?://[^""]+?\.m3u8[^""]*)""");
                    if(m.Success){
                        string cand=SafeLiveStreamUrl(m.Groups[1].Value);
                        if(cand.Length>0){streamUrl=cand;isHls=true;}
                    }
                }
                if(streamUrl.Length==0){
                    foreach(Match m in Regex.Matches(clean,@"https?://[^""'\s<>\\]+?\.m3u8[^""'\s<>\\]*")){
                        string cand=SafeLiveStreamUrl(m.Value);
                        if(cand.Length>0){streamUrl=cand;isHls=true;break;}
                    }
                }
                if(streamUrl.Length==0){
                    foreach(Match m in Regex.Matches(clean,@"https?://[^""'\s<>\\]+?\.flv[^""'\s<>\\]*")){
                        string cand=SafeLiveStreamUrl(m.Value);
                        if(cand.Length>0){streamUrl=cand;isHls=false;break;}
                    }
                }
                if(streamUrl.Length==0)return error;
                var titleMatch=Regex.Match(clean,@"""title""\s*:\s*""([^""]{1,120})""");
                var nickMatch=Regex.Match(clean,@"""nickname""\s*:\s*""([^""]{1,50})""");
                var avMatch=Regex.Match(clean,@"""avatar_thumb""\s*:\s*\{[^{}]{0,400}?""url_list""\s*:\s*\[\s*""(https://[^""]+)""");
                string title=titleMatch.Success?titleMatch.Groups[1].Value:"";
                string author=nickMatch.Success?nickMatch.Groups[1].Value:"";
                string avatar=avMatch.Success?SafeUrl(avMatch.Groups[1].Value,true):"";
                card=LiveCard(rid,title,author,"",avatar);
                var headers=new Dictionary<string,string>{{"User-Agent",DesktopAgent},{"Referer","https://live.douyin.com/"}};
                var result=PlaybackSourceDescriptor.FromSingleUrl(card.CanonicalKey,"douyin",streamUrl,
                    headers,seekable:false,bypassCache:true,mimeType:isHls?"application/x-mpegURL":"video/x-flv");
                result.AllowPcRtx3D=false;
                result.DurationSeconds=0d;
                result.Title=card.Title;result.Author=card.Author;result.CoverUrl=card.Cover;
                result.AuthorAvatarUrl=card.Avatar;
                result.ViewType="flat";result.StereoMode="mono";
                return result;
            }catch(Exception){card=null;}
            return error;
        }
        static IEnumerator EnsureLiveTtwid()
        {
            if(!string.IsNullOrEmpty(cachedLiveTtwid))yield break;
            using var req=UnityWebRequest.Get("https://live.douyin.com/");
            req.timeout=8;
            req.SetRequestHeader("User-Agent",DesktopAgent);
            yield return req.SendWebRequest();
            string setCookie=req.GetResponseHeader("Set-Cookie")??"";
            var m=Regex.Match(setCookie,@"ttwid=([^;\s]+)");
            if(m.Success)cachedLiveTtwid=m.Groups[1].Value;
        }
        static IEnumerator ResolveLive(string rid,Action<PlaybackSourceDescriptor,CatalogMedia> done)
        {
            if(rid.Length==0){done(new PlaybackSourceDescriptor{Source="douyin",Error=LiveUnavailable},null);yield break;}
            yield return EnsureLiveTtwid();
            using var req=UnityWebRequest.Get("https://live.douyin.com/"+rid);
            req.timeout=10;
            req.SetRequestHeader("User-Agent",DesktopAgent);
            req.SetRequestHeader("Referer","https://live.douyin.com/");
            if(!string.IsNullOrEmpty(cachedLiveTtwid))
                req.SetRequestHeader("Cookie","ttwid="+cachedLiveTtwid);
            yield return req.SendWebRequest();
            if(req.result!=UnityWebRequest.Result.Success || req.downloadedBytes>4000000){
                done(new PlaybackSourceDescriptor{Source="douyin",Error=LiveUnavailable},null);
                yield break;
            }
            var desc=ParseLiveRoom(req.downloadHandler.text,rid,out var card);
            done(desc,card);
        }
        public IEnumerator ResolveOnlineSource(CatalogMedia media,Action<PlaybackSourceDescriptor> done)
        {
            string liveRid=LiveRoomId(media?.Uri);
            if(liveRid.Length>0){
                yield return ResolveLive(liveRid,(result,card)=>{
                    if(card!=null){
                        MergeMedia(media,card,authoritative:true);
                        if(result!=null){
                            if(!IsPlaceholderTitle(media.Title))result.Title=media.Title;
                            if(!IsPlaceholderAuthor(media.Author))result.Author=media.Author;
                        }
                    }
                    done(result);
                });
                yield break;
            }
            yield return Resolve(VideoId(media.Uri),(result,card)=>{
                if(card!=null){
                    MergeMedia(media,card,authoritative:true);
                    if(result!=null){
                        if(!IsPlaceholderTitle(media.Title))result.Title=media.Title;
                        if(!IsPlaceholderAuthor(media.Author))result.Author=media.Author;
                        if(!string.IsNullOrEmpty(media.Cover))result.CoverUrl=media.Cover;
                        if(!string.IsNullOrEmpty(media.Avatar))result.AuthorAvatarUrl=media.Avatar;
                    }
                }
                done(result);
            });
        }
        public void EnrichVisible(MonoBehaviour host,IEnumerable<CatalogMedia> visibleItems,Action<string> onUpdated)
        {
            if(!host || visibleItems==null)return;
            enrichCallback=onUpdated;
            float now=Time.realtimeSinceStartup;
            foreach(var item in visibleItems){
                if(!NeedsMetadataEnrichment(item))continue;
                string id=VideoId(item.Uri);
                if(id.Length==0)continue;
                if(TryGetCachedMetadata(id,out var cached)){
                    if(MergeMetadata(item,cached.Title,cached.Author,cached.Cover,cached.Duration,false,cached.Avatar)){
                        onUpdated?.Invoke(id);
                    }
                    if(!NeedsMetadataEnrichment(item))continue;
                }
                if(inFlightMeta.Contains(id)||queuedMetaIds.Contains(id))continue;
                if(failedMetaUntil.TryGetValue(id,out float until) && now<until)continue;
                queuedMetaIds.Add(id);
                pendingMetaIds.Enqueue(id);
            }
            PumpEnrichQueue(host);
        }
        void PumpEnrichQueue(MonoBehaviour host)
        {
            if(!host || !host.isActiveAndEnabled)return;
            while(activeEnrichCount<MaxEnrichConcurrency && pendingMetaIds.Count>0){
                string id=pendingMetaIds.Dequeue();
                queuedMetaIds.Remove(id);
                if(inFlightMeta.Contains(id))continue;
                inFlightMeta.Add(id);
                activeEnrichCount++;
                host.StartCoroutine(FetchShareMetadata(host,id));
            }
        }
        IEnumerator FetchShareMetadata(MonoBehaviour host,string id)
        {
            bool ok=false;
            try{
                using var request=UnityWebRequest.Get("https://www.iesdouyin.com/share/video/"+id+"/");
                request.timeout=8;request.redirectLimit=4;
                request.SetRequestHeader("User-Agent",Agent);
                yield return request.SendWebRequest();
                if(request.result==UnityWebRequest.Result.Success && request.downloadedBytes<=3000000){
                    string html=request.downloadHandler.text;
                    ok=TryParseShareMetadata(html,id,out _);
                    var desc=ParseShare(html,id,out var playCard);
                    if(desc!=null && desc.HasVideo && playCard!=null)
                        playCache[id]=new CachedPlay(desc,playCard,Time.realtimeSinceStartup+180f);
                }
            }finally{
                inFlightMeta.Remove(id);
                activeEnrichCount=Math.Max(0,activeEnrichCount-1);
                if(ok){
                    failedMetaUntil.Remove(id);
                    enrichCallback?.Invoke(id);
                }else{
                    failedMetaUntil[id]=Time.realtimeSinceStartup+FailedMetaCooldownSeconds;
                }
                PumpEnrichQueue(host);
            }
        }
        public void Prewarm()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try{
                using var unity=new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity=unity.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge=new AndroidJavaClass("com.abplayer.xr.DouyinVrBridge");
                bridge.CallStatic("prewarm",activity);
            }catch(Exception){}
#endif
        }
        public void Cancel(){
            generation++;
#if UNITY_ANDROID && !UNITY_EDITOR
            try{using var bridge=new AndroidJavaClass("com.abplayer.xr.DouyinVrBridge");bridge.CallStatic("close");}
            catch(Exception){}
#endif
        }
        public IEnumerator Browse(CatalogBrowseState state,bool append,Action<CatalogPage> done)
        {
            int section=state.Tab=="following"?1:state.Tab=="collection"?2:state.Tab=="lookup"?3:state.Tab=="live"?4:0;
            int ticket=++generation;
            var page=new CatalogPage();
            var q=state.Tab=="lookup"?(state.Search??"").Trim():"";
            if(state.Tab=="lookup" && q.Length==0){
                page.Message="在上方输入关键词、作品编号、直播间链接或抖音分享链接";done(page);yield break;
            }
            if(q.Length>0){
                string liveRid=LiveRoomId(q);
                if(liveRid=="")liveRid=LiveRoomId(Regex.Match(q,@"https://live\.douyin\.com/[0-9]{6,15}").Value);
                if(liveRid!=""){
                    yield return ResolveLive(liveRid,(d,m)=>{if(m!=null)page.Items.Add(m);else page.Message=d.Error;});
                    if(ticket==generation)done(page);
                    yield break;
                }
                string id=VideoId(q);
                if(id=="")id=VideoId(Regex.Match(q,@"https://(?:www\.douyin\.com/video/|www\.iesdouyin\.com/share/video/)[0-9]{17,20}").Value);
                var shortLink=Regex.Match(q,@"https://v\.douyin\.com/[a-zA-Z0-9_-]{3,48}/?");
                if(id=="" && shortLink.Success){
                    using var jump=UnityWebRequest.Get(shortLink.Value);
                    jump.timeout=7;jump.redirectLimit=0;jump.SetRequestHeader("User-Agent",Agent);
                    yield return jump.SendWebRequest();
                    if(ticket!=generation)yield break;
                    id=VideoId(jump.GetResponseHeader("Location"));
                }
                if(id!=""){
                    yield return Resolve(id,(d,m)=>{if(m!=null)page.Items.Add(m);else page.Message=d.Error;});
                    if(ticket==generation)done(page);
                    yield break;
                }
                if(q.Contains("://")||q.Length>60){page.Message="请使用抖音作品/直播链接、编号或 60 字以内关键词";done(page);yield break;}
            }
            string response="";
#if UNITY_ANDROID && !UNITY_EDITOR
            using var bridge=new AndroidJavaClass("com.abplayer.xr.DouyinVrBridge");
            try{
                using var unity=new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity=unity.GetStatic<AndroidJavaObject>("currentActivity");
                string prior=append ? string.Join(",",state.Items.Skip(Math.Max(0,state.Items.Count-256))
                    .Select(item=>{string lr=LiveRoomId(item.Uri);return lr.Length>0?"live:"+lr:VideoId(item.Uri);})
                    .Where(id=>id.Length>0)) : "";
                bridge.CallStatic("browse",activity,section,q,prior);
            }catch(Exception){response="bridge";}
            float deadline=Time.realtimeSinceStartup+(append?20:28);
            while(ticket==generation && string.IsNullOrEmpty(response) && Time.realtimeSinceStartup<deadline){
                yield return new WaitForSecondsRealtime(.18f);
                if(ticket!=generation)yield break;
                try{response=bridge.CallStatic<string>("result");}catch(Exception){response="error";}
            }
            if(ticket!=generation)yield break;
#endif
            if(response?.StartsWith("[",StringComparison.Ordinal)==true)page=Cards(response);
            if(page.Items.Count>0){
                if(!append && (state.Tab=="recommend"||state.Tab=="following"||state.Tab=="collection"||state.Tab=="live"))
                    SaveDiskCache(state.Tab,page.Items);
                page.Next="more";
                done(page);yield break;
            }
            Cancel();
            if(response=="stalled"){
                page.Message="暂未刷到新作品，稍后点「加载更多」重试";
                done(page);yield break;
            }
            if(page.Items.Count==0){
                string detail=response switch{
                    "featured"=>"官网转到了精选，未混入推荐",
                    "route"=>"官网跳到了其他栏目",
                    "login"=>"此页面仍显示登录提示",
                    "verify"=>"官网要求完成验证",
                    "network"=>"抖音网页加载失败，请检查网络",
                    "empty"=>section==4?"直播大厅已打开，暂未识别到开播卡片":"页面已打开，未识别到作品",
                    "script"=>"无法识别当前页面",
                    "error" or "bridge"=>"抖音读取服务未连接",
                    _ when response!=null && response.StartsWith("http")=>"网页请求失败 "+response,
                    _=>"读取抖音超时，请重试"
                };
                page.Message=detail+(section<3||section==4?"，可点「打开栏目」查看":"，可粘贴分享链接");
            }
            done(page);
        }
        static string CachePath(string tab)
        {
            if(tab!="recommend" && tab!="following" && tab!="collection" && tab!="live") return "";
            try{return Path.Combine(Application.persistentDataPath,"douyin_cache_"+tab+".json");}
            catch(Exception){return "";}
        }
        internal static void SaveDiskCache(string tab,IReadOnlyList<CatalogMedia> items)
        {
            string path=CachePath(tab);
            if(path.Length==0 || items==null || items.Count==0) return;
            try{
                var arr=new JArray();
                int count=Math.Min(items.Count,24);
                for(int i=0;i<count;i++){
                    var m=items[i];
                    if(m==null) continue;
                    string liveRid=LiveRoomId(m.Uri);
                    string id=liveRid.Length>0?"live:"+liveRid:VideoId(m.Uri);
                    if(id.Length==0) continue;
                    arr.Add(new JObject{
                        ["id"]=id,
                        ["title"]=IsPlaceholderTitle(m.Title)?"":m.Title,
                        ["author"]=IsPlaceholderAuthor(m.Author)?"":m.Author,
                        ["cover"]=m.Cover??"",
                        ["avatar"]=m.Avatar??""
                    });
                }
                if(arr.Count>0) File.WriteAllText(path,arr.ToString(Formatting.None));
            }catch(Exception){}
        }
        internal static List<CatalogMedia> LoadDiskCache(string tab)
        {
            string path=CachePath(tab);
            if(path.Length==0 || !File.Exists(path)) return null;
            try{
                var page=Cards(File.ReadAllText(path));
                return page.Items.Count>0 ? page.Items : null;
            }catch(Exception){return null;}
        }
    }
}
