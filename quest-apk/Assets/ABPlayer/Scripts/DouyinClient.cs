using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace ABPlayer
{
    // Direct Douyin web JSON API client powered by local a_bogus signing (ported from margbug01/MyDouyin,
    // Apache-2.0) and Android pooled HTTPS + Keystore-encrypted cookie persistence via DouyinVrBridge.
    // Replaces the offscreen VirtualDisplay WebView DOM scraper for sub-second feed/live/search loads.
    public sealed class DouyinClient
    {
        const string Agent = "Mozilla/5.0 (Linux; Android 12; Quest 2) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Mobile Safari/537.36";
        internal const string DesktopAgent = DouyinABogus.DefaultUserAgent;
        const string MobileLiveAgent = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1";
        const string DouyinReferer = "https://www.douyin.com/";
        const string LiveReferer = "https://live.douyin.com/";
        const string LiveAcNonce = "__ac_nonce=0123407cc00a9e438deb4";
        const string TtwidRegisterUrl = "https://ttwid.bytedance.com/ttwid/union/register/";
        const string TtwidRegisterBody = "{\"region\":\"cn\",\"aid\":1768,\"needFid\":false,\"service\":\"www.ixigua.com\",\"migrate_info\":{\"ticket\":\"\",\"source\":\"node\"},\"cbUrlProtocol\":\"https\",\"union\":true}";
        const string LiveReflowBaseUrl = "https://webcast.amemv.com/webcast/room/reflow/info/";

        const string Unavailable = "该作品没有可用的公开分享视频，可能为图文、已下架或需要授权";
        const string LiveUnavailable = "该直播间暂未开播或未能取得公开直播流，可点「登录 / 网页」在网页观看";
        internal const string FallbackTitle = "无标题";
        internal const string FallbackAuthor = "未知作者";

        const int MaxMetaCacheEntries = 512;
        const int MaxWatchedHistory = 300;
        const int MaxExposedHistory = 400;
        const int MaxEnrichConcurrency = 4;
        const float FailedMetaCooldownSeconds = 30f;
        const float VodPlayCacheTtlSeconds = 300f;
        const float LivePlayCacheTtlSeconds = 90f;
        const float LiveTtwidTtlSeconds = 1800f;
        const float GeneralSearchCooldownSeconds = 600f;
        const int PrewarmListHeadCount = 3;

        internal readonly struct DouyinMeta
        {
            public readonly string Id, Title, Author, Cover, Avatar;
            public readonly float Duration;
            public DouyinMeta(string id, string title, string author, string cover, float duration, string avatar = "")
            {
                Id = id ?? ""; Title = title ?? ""; Author = author ?? "";
                Cover = cover ?? ""; Duration = duration; Avatar = avatar ?? "";
            }
            public bool HasUsefulData => !IsPlaceholderTitle(Title) || !IsPlaceholderAuthor(Author) ||
                !string.IsNullOrEmpty(Cover) || !string.IsNullOrEmpty(Avatar) || Duration > 0f;
        }

        readonly struct CachedPlay
        {
            public readonly PlaybackSourceDescriptor Desc;
            public readonly CatalogMedia Card;
            public readonly float ExpiresAt;
            public CachedPlay(PlaybackSourceDescriptor d, CatalogMedia c, float exp) { Desc = d; Card = c; ExpiresAt = exp; }
        }

        readonly struct LiveRoomMeta
        {
            public readonly string RoomId;
            public readonly string SecUid;
            public LiveRoomMeta(string roomId, string secUid) { RoomId = roomId ?? ""; SecUid = secUid ?? ""; }
        }

        sealed class HttpResult
        {
            public bool Ok;
            public long StatusCode;
            public string Body = "";
            public string Location = "";
            public string VerifyHeader = "";
            public string Error = "";
            public readonly List<string> SetCookies = new();
        }

        static readonly object cacheLock = new();
        static readonly Dictionary<string, DouyinMeta> metaCache = new(StringComparer.Ordinal);
        static readonly Queue<string> metaCacheOrder = new();
        static readonly Dictionary<string, float> failedMetaUntil = new(StringComparer.Ordinal);
        static readonly Dictionary<string, CachedPlay> playCache = new(StringComparer.Ordinal);
        static readonly Dictionary<string, CachedPlay> liveCache = new(StringComparer.Ordinal);
        static readonly Dictionary<string, LiveRoomMeta> liveRoomMeta = new(StringComparer.Ordinal);
        static readonly HashSet<string> prewarmedHostsOrUrls = new(StringComparer.Ordinal);
        static readonly HashSet<string> watchedIds = new(StringComparer.Ordinal);
        static readonly Queue<string> watchedOrder = new();
        static readonly HashSet<string> exposedIds = new(StringComparer.Ordinal);
        static readonly Queue<string> exposedOrder = new();
        static bool seenHistoryLoaded;
        static readonly DouyinABogus signer = new(DesktopAgent);

        static string cachedLiveTtwid = "";
        static float cachedLiveTtwidExpiresAt;
        static string cachedAnonTtwid = "";
        static long cachedAnonExpiresUnix;
        static DouyinCookieSession userSession;
        static bool identityLoaded;

#if !UNITY_ANDROID || UNITY_EDITOR
        static readonly HttpClient editorHttp = CreateEditorHttpClient();
        static HttpClient CreateEditorHttpClient()
        {
            var handler = new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        }
#endif

        readonly HashSet<string> inFlightMeta = new(StringComparer.Ordinal);
        readonly Queue<string> pendingMetaIds = new();
        readonly HashSet<string> queuedMetaIds = new(StringComparer.Ordinal);
        Action<string> enrichCallback;
        int activeEnrichCount;
        int generation;

        // Per-tab API pagination state.
        int recommendRefreshIndex;
        long followCursor;
        bool followHasMore = true;
        long collectionCursor;
        bool collectionHasMore = true;
        string lastSearchKeyword = "";
        int searchOffset;
        string searchLogId = "";
        bool searchUseVideoEndpoint;
        bool searchHasMore = true;
        float generalSearchBlockedUntil;
        string lastAppliedPanelCookies = "";

        public bool IsLoggedIn
        {
            get
            {
                EnsureIdentityLoaded();
                return userSession.LoggedIn;
            }
        }

        internal static string VideoId(string input)
        {
            if (string.IsNullOrEmpty(input)) return "";
            var match = Regex.Match(input.Trim(), @"^(?:https://(?:www\.douyin\.com/video/|www\.iesdouyin\.com/share/video/))?([0-9]{17,20})/?(?:[?#].*)?$");
            return match.Success ? match.Groups[1].Value : "";
        }

        internal static string LiveRoomId(string input)
        {
            if (string.IsNullOrEmpty(input)) return "";
            var match = Regex.Match(input.Trim(), @"^(?:live:|https://live\.douyin\.com/)([0-9]{6,19})/?(?:[?#].*)?$");
            return match.Success ? match.Groups[1].Value : "";
        }

        static string SafeLiveStreamUrl(string raw)
        {
            if (string.IsNullOrEmpty(raw) || raw.Length > 4096 || !Uri.TryCreate(raw, UriKind.Absolute, out var u)
                || (u.Scheme != "https" && u.Scheme != "http") || u.UserInfo.Length != 0) return "";
            string h = u.IdnHost.ToLowerInvariant();
            bool allowedHost = h.EndsWith(".douyincdn.com", StringComparison.Ordinal)
                || h.EndsWith(".bytefcdnrd.com", StringComparison.Ordinal)
                || h.EndsWith(".bytedance.com", StringComparison.Ordinal)
                || h.EndsWith(".douyinvod.com", StringComparison.Ordinal)
                || h.EndsWith(".bytecdn.cn", StringComparison.Ordinal)
                || h.EndsWith(".snssdk.com", StringComparison.Ordinal);
            if (!allowedHost) return "";
            string path = u.AbsolutePath.ToLowerInvariant();
            if (!path.Contains(".m3u8") && !path.Contains(".flv")) return "";
            return u.Scheme == "http" ? "https://" + raw.Substring(7) : raw;
        }

        static bool IsUnsupportedImageFormat(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string p = path.ToLowerInvariant();
            return p.EndsWith(".avif", StringComparison.Ordinal)
                || p.EndsWith(".heic", StringComparison.Ordinal);
        }

        static bool IsWebpImageUrl(string url)
        {
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
            return (u.AbsolutePath ?? "").EndsWith(".webp", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsBlurCover(string url) => !string.IsNullOrEmpty(url) && url.IndexOf("gaosi:", StringComparison.OrdinalIgnoreCase) >= 0;

        static string PickBestImage(JArray urls)
        {
            if (urls == null) return "";
            string bestWebp = "";
            string fallback = "";
            foreach (var u in urls.Values<string>())
            {
                string safe = SafeUrl(u, true);
                if (safe.Length == 0) continue;
                if (!IsBlurCover(safe))
                {
                    if (!IsWebpImageUrl(safe)) return safe;
                    if (bestWebp.Length == 0) bestWebp = safe;
                    continue;
                }
                if (fallback.Length == 0) fallback = safe;
            }
            return bestWebp.Length > 0 ? bestWebp : fallback;
        }

        static string SafeUrl(string raw, bool image)
        {
            if (string.IsNullOrEmpty(raw) || raw.Length > 4096 || !Uri.TryCreate(raw, UriKind.Absolute, out var u)
                || u.Scheme != "https" || !u.IsDefaultPort || u.UserInfo.Length != 0) return "";
            if (image && IsUnsupportedImageFormat(u.AbsolutePath)) return "";
            string h = u.IdnHost.ToLowerInvariant();
            bool allowed = image
                ? h.EndsWith(".douyinpic.com", StringComparison.Ordinal)
                  || h.EndsWith(".byteimg.com", StringComparison.Ordinal)
                  || h.EndsWith(".douyinstatic.com", StringComparison.Ordinal)
                  || h.EndsWith(".pstatp.com", StringComparison.Ordinal)
                : ((h == "aweme.snssdk.com" || h == "www.douyin.com") && u.AbsolutePath.StartsWith("/aweme/v1/play", StringComparison.Ordinal))
                  || h.EndsWith(".douyinvod.com", StringComparison.Ordinal)
                  || h.EndsWith(".douyincdn.com", StringComparison.Ordinal)
                  || h.EndsWith(".bytevcloud.com", StringComparison.Ordinal)
                  || h.EndsWith(".zjcdn.com", StringComparison.Ordinal)
                  || h.EndsWith(".toutiaovod.com", StringComparison.Ordinal)
                  || h.EndsWith(".amemv.com", StringComparison.Ordinal)
                  || h.EndsWith(".ixigua.com", StringComparison.Ordinal);
            return allowed ? raw : "";
        }

        static string NormalizeHttps(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            raw = raw.Trim();
            if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                return "https://" + raw.Substring(7);
            return raw;
        }

        static string Clip(string text, int limit)
        {
            string s = Regex.Replace((text ?? "").Trim(), @"\s+", " ");
            return s.Length > limit ? s.Substring(0, limit) : s;
        }

        static string CleanAuthor(string raw)
        {
            string s = Clip(raw, 50).TrimStart('@').Trim();
            return IsPlaceholderAuthor(s) ? "" : s;
        }

        static string CleanTitle(string raw)
        {
            string s = Clip(raw, 150);
            return IsPlaceholderTitle(s) ? "" : s;
        }

        internal static bool IsPlaceholderTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return true;
            string s = title.Trim();
            if (s == FallbackTitle || s == "抖音" || s == "抖音视频" || s == "视频" || s == "封面" || s == "视频封面" || s == "作品封面" || s == "未命名视频") return true;
            if (Regex.IsMatch(s, @"^(?:抖音作品\s*)?[0-9]{17,20}$")) return true;
            return false;
        }

        internal static bool IsPlaceholderAuthor(string author)
        {
            if (string.IsNullOrWhiteSpace(author)) return true;
            string s = author.Trim().TrimStart('@').Trim();
            return s.Length == 0 || s == FallbackAuthor || s == "抖音" || s == "关注" || s == "已关注" || s == "互相关注" || s == "作者" || s == "登录";
        }

        internal static bool NeedsMetadataEnrichment(CatalogMedia media) =>
            media != null && string.Equals(media.Source, "douyin", StringComparison.OrdinalIgnoreCase) &&
            VideoId(media.Uri).Length > 0 && (IsPlaceholderTitle(media.Title) || IsPlaceholderAuthor(media.Author) || string.IsNullOrEmpty(media.Avatar) || string.IsNullOrEmpty(media.Cover) || IsBlurCover(media.Cover));

        internal static void ClearMetaCacheForTests()
        {
            lock (cacheLock)
            {
                metaCache.Clear(); metaCacheOrder.Clear(); failedMetaUntil.Clear();
                playCache.Clear(); liveCache.Clear(); liveRoomMeta.Clear();
                prewarmedHostsOrUrls.Clear();
                watchedIds.Clear(); watchedOrder.Clear();
                exposedIds.Clear(); exposedOrder.Clear();
                seenHistoryLoaded = true;
            }
        }

        internal static void CacheMetadata(string id, string title, string author, string cover, float duration = 0f, string avatar = "")
        {
            id = VideoId(id);
            if (id.Length == 0) return;
            string t = CleanTitle(title);
            string a = CleanAuthor(author);
            string c = SafeUrl(cover, true);
            string av = SafeUrl(avatar, true);
            lock (cacheLock)
            {
                if (metaCache.TryGetValue(id, out var prev))
                {
                    if (t.Length == 0) t = prev.Title;
                    if (a.Length == 0) a = prev.Author;
                    if (c.Length == 0) c = prev.Cover;
                    if (av.Length == 0) av = prev.Avatar;
                    if (duration <= 0f) duration = prev.Duration;
                }
                else
                {
                    metaCacheOrder.Enqueue(id);
                    while (metaCacheOrder.Count > MaxMetaCacheEntries)
                    {
                        string oldest = metaCacheOrder.Dequeue();
                        metaCache.Remove(oldest);
                    }
                }
                var merged = new DouyinMeta(id, t, a, c, duration, av);
                if (merged.HasUsefulData) metaCache[id] = merged;
            }
        }

        internal static bool TryGetCachedMetadata(string id, out DouyinMeta meta)
        {
            id = VideoId(id);
            lock (cacheLock)
            {
                if (id.Length > 0 && metaCache.TryGetValue(id, out meta)) return true;
            }
            meta = default;
            return false;
        }

        internal static bool MergeMetadata(CatalogMedia target, string title, string author, string cover, float duration = 0f, bool authoritative = false)
            => MergeMetadata(target, title, author, cover, duration, authoritative, "");

        internal static bool MergeMetadata(CatalogMedia target, string title, string author, string cover, float duration, bool authoritative, string avatar)
        {
            if (target == null) return false;
            bool changed = false;
            string cleanTitle = CleanTitle(title);
            if (cleanTitle.Length > 0 && (IsPlaceholderTitle(target.Title) || (authoritative && !string.Equals(target.Title, cleanTitle, StringComparison.Ordinal))))
            {
                target.Title = cleanTitle; changed = true;
            }
            else if (string.IsNullOrWhiteSpace(target.Title) && string.Equals(target.Source, "douyin", StringComparison.OrdinalIgnoreCase))
            {
                target.Title = FallbackTitle; changed = true;
            }
            string cleanAuthor = CleanAuthor(author);
            if (cleanAuthor.Length > 0 && (IsPlaceholderAuthor(target.Author) || (authoritative && !string.Equals(target.Author, cleanAuthor, StringComparison.Ordinal))))
            {
                target.Author = cleanAuthor; changed = true;
            }
            else if (string.IsNullOrWhiteSpace(target.Author) && string.Equals(target.Source, "douyin", StringComparison.OrdinalIgnoreCase))
            {
                target.Author = FallbackAuthor; changed = true;
            }
            string safeCover = SafeUrl(cover, true);
            if (safeCover.Length > 0 && (string.IsNullOrEmpty(target.Cover) || (IsBlurCover(target.Cover) && !IsBlurCover(safeCover)) || (authoritative && !IsBlurCover(safeCover) && !string.Equals(target.Cover, safeCover, StringComparison.Ordinal))))
            {
                target.Cover = safeCover; changed = true;
            }
            string safeAvatar = SafeUrl(avatar, true);
            if (safeAvatar.Length > 0 && (string.IsNullOrEmpty(target.Avatar) || (authoritative && !string.Equals(target.Avatar, safeAvatar, StringComparison.Ordinal))))
            {
                target.Avatar = safeAvatar; changed = true;
            }
            if (duration > 0f && (target.Duration <= 0f || (authoritative && Math.Abs(target.Duration - duration) > 0.5f)))
            {
                target.Duration = duration; changed = true;
            }
            if (string.Equals(target.Source, "douyin", StringComparison.OrdinalIgnoreCase))
            {
                CacheMetadata(target.Uri, target.Title, target.Author, target.Cover, target.Duration, target.Avatar);
            }
            return changed;
        }

        internal static bool MergeMedia(CatalogMedia target, CatalogMedia incoming, bool authoritative = false)
        {
            if (target == null || incoming == null || ReferenceEquals(target, incoming)) return false;
            return MergeMetadata(target, incoming.Title, incoming.Author, incoming.Cover, incoming.Duration, authoritative, incoming.Avatar);
        }

        static string ExtractAuthorAvatar(JObject authorObj)
        {
            if (authorObj == null) return "";
            foreach (string field in new[] { "avatar_thumb", "avatar_medium", "avatar_larger" })
            {
                var urls = (authorObj[field] as JObject)?["url_list"] as JArray;
                if (urls == null) continue;
                string picked = PickBestImage(urls);
                if (picked.Length > 0) return picked;
            }
            return "";
        }

        static CatalogMedia Card(string id, string title, string author, string cover, float duration = 0, string avatar = "")
        {
            string t = CleanTitle(title);
            string a = CleanAuthor(author);
            string c = SafeUrl(cover, true);
            string av = SafeUrl(avatar, true);
            if (TryGetCachedMetadata(id, out var cached))
            {
                if (t.Length == 0) t = cached.Title;
                if (a.Length == 0) a = cached.Author;
                if (c.Length == 0) c = cached.Cover;
                if (av.Length == 0) av = cached.Avatar;
                if (duration <= 0f) duration = cached.Duration;
            }
            CacheMetadata(id, t, a, c, duration, av);
            return new CatalogMedia
            {
                Source = "douyin",
                Uri = "https://www.douyin.com/video/" + id,
                Title = t.Length > 0 ? t : FallbackTitle,
                Author = a.Length > 0 ? a : FallbackAuthor,
                Cover = c,
                Avatar = av,
                Duration = duration,
                Projection = "flat",
                Layout = "mono"
            };
        }

        static CatalogMedia LiveCard(string rid, string title, string author, string cover, string avatar = "")
        {
            string t = CleanTitle(title);
            string a = CleanAuthor(author);
            string c = SafeUrl(cover, true);
            string av = SafeUrl(avatar, true);
            return new CatalogMedia
            {
                Source = "douyin",
                Uri = "https://live.douyin.com/" + rid,
                Title = t.Length > 0 ? t : "抖音直播 " + rid,
                Author = a.Length > 0 ? a : "抖音主播",
                Cover = c,
                Avatar = av,
                Duration = 0f,
                Projection = "flat",
                Layout = "mono"
            };
        }

        internal static CatalogPage Cards(string json)
        {
            var page = new CatalogPage();
            var byId = new Dictionary<string, CatalogMedia>(StringComparer.Ordinal);
            try
            {
                foreach (var row in JArray.Parse(json).OfType<JObject>().Take(48))
                {
                    string rawId = (string)row["id"] ?? "";
                    string liveRid = LiveRoomId(rawId);
                    string title = (string)row["title"];
                    string author = (string)row["author"];
                    string cover = (string)row["cover"];
                    string avatar = (string)row["avatar"];
                    float dur = (float?)row["duration"] ?? 0f;
                    if (liveRid.Length > 0)
                    {
                        string key = "live:" + liveRid;
                        if (byId.TryGetValue(key, out var existingLive))
                        {
                            MergeMetadata(existingLive, title, author, cover, 0f, false, avatar);
                            continue;
                        }
                        var liveCard = LiveCard(liveRid, title, author, cover, avatar);
                        byId[key] = liveCard;
                        page.Items.Add(liveCard);
                        continue;
                    }
                    string id = VideoId(rawId);
                    if (id == "") continue;
                    if (byId.TryGetValue(id, out var existing))
                    {
                        MergeMetadata(existing, title, author, cover, dur, false, avatar);
                        continue;
                    }
                    var card = Card(id, title, author, cover, dur, avatar);
                    byId[id] = card;
                    page.Items.Add(card);
                }
            }
            catch (Exception) { page.Items.Clear(); }
            return page;
        }

        // ---------------------------------------------------------------------
        // Direct JSON API Parsing (Aweme / Video / Live Room)
        // ---------------------------------------------------------------------

        static List<string> CollectSafeVideoUrls(JArray rawUrls)
        {
            var playEndpoints = new List<string>();
            var fallbackCdns = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (rawUrls == null) return playEndpoints;
            foreach (var raw in rawUrls.Values<string>())
            {
                string safe = SafeUrl(NormalizeHttps(raw), false);
                if (safe.Length == 0 || !seen.Add(safe)) continue;
                if (safe.IndexOf("/aweme/v1/play", StringComparison.OrdinalIgnoreCase) >= 0)
                    playEndpoints.Add(safe);
                else
                    fallbackCdns.Add(safe);
            }
            // Prefer /aweme/v1/play first (matches MyDouyin): raw *-web-prime.douyinvod.com URLs
            // frequently return 403 while /aweme/v1/play 302-redirects to a signed regional edge node (HTTP 206).
            playEndpoints.AddRange(fallbackCdns);
            return playEndpoints;
        }

        static List<string> SelectBestVideoUrls(JObject videoObj)
        {
            if (videoObj == null) return null;
            List<string> best1080H264 = null; long best1080Size = long.MaxValue;
            List<string> best720H264 = null; long best720Size = long.MaxValue;
            List<string> best540H264 = null; long best540Size = long.MaxValue;
            List<string> bestHevc = null; long bestHevcSize = long.MaxValue;

            if (videoObj["bit_rate"] is JArray gears)
            {
                foreach (var g in gears.OfType<JObject>())
                {
                    string format = ((string)g["format"] ?? "").ToLowerInvariant();
                    if (format == "dash") continue; // Video-only track without audio.
                    string gearName = ((string)g["gear_name"] ?? "").ToLowerInvariant();
                    bool isH265 = ((int?)g["is_h265"] ?? 0) != 0 || ((int?)g["is_bytevc1"] ?? 0) != 0;
                    if (!isH265 && gearName.StartsWith("adapt", StringComparison.Ordinal)) continue;

                    var addr = g["play_addr"] as JObject;
                    var urls = CollectSafeVideoUrls(addr?["url_list"] as JArray);
                    if (urls.Count == 0) continue;

                    int w = (int?)addr["width"] ?? 0;
                    int h = (int?)addr["height"] ?? 0;
                    int shortEdge = Math.Min(w, h);
                    long size = (long?)addr["data_size"] ?? 0L;
                    long rankSize = size > 0 ? size : long.MaxValue - 1;

                    if (!isH265)
                    {
                        if (shortEdge >= 1080 && shortEdge <= 1440 && rankSize < best1080Size)
                        {
                            best1080H264 = urls; best1080Size = rankSize;
                        }
                        else if (shortEdge >= 720 && shortEdge < 1080 && rankSize < best720Size)
                        {
                            best720H264 = urls; best720Size = rankSize;
                        }
                        else if (shortEdge >= 540 && rankSize < best540Size)
                        {
                            best540H264 = urls; best540Size = rankSize;
                        }
                    }
                    else if (format == "mp4" || format.Length == 0)
                    {
                        if (shortEdge >= 720 && shortEdge <= 2160 && rankSize < bestHevcSize)
                        {
                            bestHevc = urls; bestHevcSize = rankSize;
                        }
                    }
                }
            }

            var topUrls = CollectSafeVideoUrls((videoObj["play_addr"] as JObject)?["url_list"] as JArray);
            var chosen = best1080H264 ?? best720H264 ?? bestHevc ?? best540H264 ?? topUrls;
            if (chosen == null || chosen.Count == 0) return topUrls;
            if (topUrls != null && topUrls.Count > 0 && !ReferenceEquals(chosen, topUrls))
            {
                var seen = new HashSet<string>(chosen, StringComparer.Ordinal);
                foreach (var u in topUrls)
                {
                    if (seen.Add(u) && chosen.Count < 6) chosen.Add(u);
                }
            }
            return chosen;
        }

        static PlaybackSourceDescriptor BuildVodDescriptor(CatalogMedia card, List<string> urls, string userAgent = DesktopAgent, bool includeReferer = true)
        {
            if (card == null || urls == null || urls.Count == 0) return null;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["User-Agent"] = userAgent
            };
            if (includeReferer) headers["Referer"] = DouyinReferer;

            var result = PlaybackSourceDescriptor.FromSingleUrl(
                card.CanonicalKey, "douyin", urls[0], headers,
                seekable: true, bypassCache: false, mimeType: "video/mp4");
            if (result.VideoTrack != null)
            {
                for (int i = 1; i < urls.Count; i++)
                {
                    if (!result.VideoTrack.Urls.Contains(urls[i]))
                        result.VideoTrack.Urls.Add(urls[i]);
                }
            }
            result.AllowPcRtx3D = false;
            result.DurationSeconds = card.Duration;
            result.Title = card.Title;
            result.Author = card.Author;
            result.CoverUrl = card.Cover;
            result.AuthorAvatarUrl = card.Avatar;
            result.ViewType = "flat";
            result.StereoMode = "mono";
            return result;
        }

        static bool TryParseAwemeObject(JObject item, float nowRealtime, out CatalogMedia card, out PlaybackSourceDescriptor desc, bool skipAds = true)
        {
            card = null; desc = null;
            if (item == null) return false;

            // Live room embedded inside recommend/follow feed.
            var cellRoom = item["cell_room"] as JObject;
            string rawRoom = (string)cellRoom?["rawdata"];
            if (!string.IsNullOrWhiteSpace(rawRoom))
            {
                try
                {
                    var roomObj = JObject.Parse(rawRoom);
                    return TryParseLiveRoomObject(roomObj, fallbackWebRid: "", onAirHint: false, nowRealtime, out card, out desc);
                }
                catch (Exception) { return false; }
            }

            if (skipAds && ((bool?)item["is_ads"] ?? false)) return false;
            string id = VideoId((string)item["aweme_id"]);
            if (id.Length == 0) return false;
            if (item["images"] is JArray images && images.Count > 0) return false; // Photo album not supported as video.

            var video = item["video"] as JObject;
            var urls = SelectBestVideoUrls(video);
            if (urls == null || urls.Count == 0) return false;

            var authorObj = item["author"] as JObject;
            string title = (string)item["desc"] ?? "";
            string author = (string)authorObj?["nickname"] ?? "";
            string avatar = ExtractAuthorAvatar(authorObj);
            string cover = PickBestImage((video["cover"] as JObject)?["url_list"] as JArray);
            if (cover.Length == 0) cover = PickBestImage((video["origin_cover"] as JObject)?["url_list"] as JArray);
            if (cover.Length == 0) cover = PickBestImage((video["universal_cover_horizontal169_big"] as JObject)?["url_list"] as JArray);
            float duration = ((float?)video["duration"] ?? 0f) / 1000f;

            card = Card(id, title, author, cover, duration, avatar);
            desc = BuildVodDescriptor(card, urls, DesktopAgent, includeReferer: true);
            if (desc != null && desc.HasVideo)
            {
                lock (cacheLock)
                    playCache[id] = new CachedPlay(desc, card, nowRealtime + VodPlayCacheTtlSeconds);
                return true;
            }
            return false;
        }

        static List<string> ExtractLiveStreamUrls(JObject streamUrlObj, out bool isHls)
        {
            isHls = true;
            var hlsUrls = new List<string>();
            var flvUrls = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (streamUrlObj == null) return hlsUrls;

            void AddUrl(string raw, bool hls)
            {
                string safe = SafeLiveStreamUrl(raw);
                if (safe.Length == 0 || !seen.Add(safe)) return;
                if (hls) hlsUrls.Add(safe);
                else flvUrls.Add(safe);
            }

            // 1. Structured live_core_sdk_data.pull_data.stream_data (contains main & backup HLS/FLV).
            string sdkStr = (string)streamUrlObj["live_core_sdk_data"]?["pull_data"]?["stream_data"];
            if (!string.IsNullOrWhiteSpace(sdkStr))
            {
                try
                {
                    var sdkData = JObject.Parse(sdkStr)["data"] as JObject;
                    if (sdkData != null)
                    {
                        foreach (string q in new[] { "origin", "uhd", "hd", "sd", "ld", "md" })
                        {
                            if (sdkData[q] is not JObject entry) continue;
                            var main = entry["main"] as JObject;
                            var backup = entry["backup"] as JObject;
                            AddUrl((string)main?["hls"], true);
                            AddUrl((string)backup?["hls"], true);
                            AddUrl((string)main?["flv"], false);
                            AddUrl((string)backup?["flv"], false);
                        }
                    }
                }
                catch (Exception) { }
            }

            // 2. hls_pull_url_map / hls_pull_url / flv_pull_url.
            if (streamUrlObj["hls_pull_url_map"] is JObject hlsMap)
            {
                foreach (string q in new[] { "FULL_HD1", "HD1", "ORIGIN", "SD1", "SD2" })
                    AddUrl((string)hlsMap[q], true);
                foreach (var prop in hlsMap.Properties())
                    AddUrl((string)prop.Value, true);
            }
            AddUrl((string)streamUrlObj["hls_pull_url"], true);

            if (streamUrlObj["flv_pull_url"] is JObject flvMap)
            {
                foreach (string q in new[] { "FULL_HD1", "HD1", "ORIGIN", "SD1", "SD2" })
                    AddUrl((string)flvMap[q], false);
                foreach (var prop in flvMap.Properties())
                    AddUrl((string)prop.Value, false);
            }

            if (hlsUrls.Count > 0)
            {
                isHls = true;
                return hlsUrls;
            }
            isHls = false;
            return flvUrls;
        }

        static bool TryParseLiveRoomObject(JObject roomObj, string fallbackWebRid, bool onAirHint, float nowRealtime, out CatalogMedia card, out PlaybackSourceDescriptor desc)
        {
            card = null; desc = null;
            if (roomObj == null) return false;
            int status = (int?)roomObj["status"] ?? 0;
            if (status != 2 && !(onAirHint && status == 0)) return false;

            var owner = roomObj["owner"] as JObject;
            string roomId = (string)roomObj["id_str"] ?? "";
            string webRid = (string)owner?["web_rid"] ?? "";
            string rid = LiveRoomId("live:" + webRid);
            if (rid.Length == 0) rid = LiveRoomId("live:" + fallbackWebRid);
            if (rid.Length == 0) rid = LiveRoomId("live:" + roomId);
            if (rid.Length == 0) return false;

            string secUid = (string)owner?["sec_uid"] ?? "";
            if (roomId.Length > 0)
            {
                lock (cacheLock) liveRoomMeta[rid] = new LiveRoomMeta(roomId, secUid);
            }

            var streamObj = roomObj["stream_url"] as JObject ?? roomObj["web_stream_url"] as JObject;
            var streamUrls = ExtractLiveStreamUrls(streamObj, out bool isHls);
            if (streamUrls.Count == 0) return false;

            string title = (string)roomObj["title"] ?? "";
            string author = (string)owner?["nickname"] ?? "";
            string cover = PickBestImage((roomObj["cover"] as JObject)?["url_list"] as JArray);
            string avatar = ExtractAuthorAvatar(owner);

            card = LiveCard(rid, title, author, cover, avatar);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["User-Agent"] = DesktopAgent,
                ["Referer"] = LiveReferer
            };
            desc = PlaybackSourceDescriptor.FromSingleUrl(
                card.CanonicalKey, "douyin", streamUrls[0], headers,
                seekable: false, bypassCache: true,
                mimeType: isHls ? "application/x-mpegURL" : "video/x-flv");
            if (desc.VideoTrack != null)
            {
                for (int i = 1; i < streamUrls.Count && i < 5; i++)
                    desc.VideoTrack.Urls.Add(streamUrls[i]);
            }
            desc.AllowPcRtx3D = false;
            desc.DurationSeconds = 0d;
            desc.Title = card.Title;
            desc.Author = card.Author;
            desc.CoverUrl = card.Cover;
            desc.AuthorAvatarUrl = card.Avatar;
            desc.ViewType = "flat";
            desc.StereoMode = "mono";

            lock (cacheLock)
                liveCache[rid] = new CachedPlay(desc, card, nowRealtime + LivePlayCacheTtlSeconds);
            return true;
        }

        // ---------------------------------------------------------------------
        // Legacy / Fallback Share-Page & Live HTML Parsers (kept for fallback + test_native.ps1)
        // ---------------------------------------------------------------------

        static JObject FindShareItem(string html, string id)
        {
            if (string.IsNullOrEmpty(html) || VideoId(id) != id || id.Length == 0) return null;
            try
            {
                var mark = Regex.Match(html, @"window\._ROUTER_DATA\s*=\s*");
                if (!mark.Success) return null;
                using var reader = new JsonTextReader(new StringReader(html.Substring(mark.Index + mark.Length)))
                {
                    DateParseHandling = DateParseHandling.None,
                    MaxDepth = 80
                };
                var loaders = JObject.Load(reader)["loaderData"] as JObject;
                if (loaders == null) return null;
                foreach (var node in loaders.Properties())
                {
                    if (node.Value is not JObject entry || entry["videoInfoRes"] is not JObject info ||
                        info["item_list"] is not JArray items || (int?)info["status_code"] != 0) continue;
                    foreach (var item in items.OfType<JObject>())
                    {
                        if ((string)item["aweme_id"] == id) return item;
                    }
                }
            }
            catch (Exception) { }
            return null;
        }

        internal static bool TryParseShareMetadata(string html, string id, out DouyinMeta meta)
        {
            meta = default;
            var item = FindShareItem(html, id);
            if (item == null) return false;
            string desc = CleanTitle((string)item["desc"]);
            var authorObj = item["author"] as JObject;
            string author = CleanAuthor((string)authorObj?["nickname"]);
            string avatar = ExtractAuthorAvatar(authorObj);
            var video = item["video"] as JObject;
            string cover = PickBestImage((video?["cover"] as JObject)?["url_list"] as JArray);
            if (cover.Length == 0) cover = PickBestImage((video?["origin_cover"] as JObject)?["url_list"] as JArray);
            float duration = ((float?)video?["duration"] ?? 0f) / 1000f;
            meta = new DouyinMeta(id, desc, author, cover, duration, avatar);
            if (meta.HasUsefulData) CacheMetadata(id, desc, author, cover, duration, avatar);
            return meta.HasUsefulData;
        }

        internal static PlaybackSourceDescriptor ParseShare(string html, string id, out CatalogMedia card)
        {
            card = null;
            var error = new PlaybackSourceDescriptor { Source = "douyin", Error = Unavailable };
            var item = FindShareItem(html, id);
            if (item == null) return error;
            try
            {
                var authorObj = item["author"] as JObject;
                string author = (string)authorObj?["nickname"];
                string avatar = ExtractAuthorAvatar(authorObj);
                var video = item["video"] as JObject;
                string cover = PickBestImage((video?["cover"] as JObject)?["url_list"] as JArray);
                if (cover.Length == 0) cover = PickBestImage((video?["origin_cover"] as JObject)?["url_list"] as JArray);
                float duration = ((float?)video?["duration"] ?? 0f) / 1000f;
                CacheMetadata(id, (string)item["desc"], author, cover, duration, avatar);
                if (item["images"] is JArray images && images.Count > 0)
                    return new PlaybackSourceDescriptor { Source = "douyin", Error = "该作品为抖音图文内容，暂不支持视频播放" };
                if (video == null || video["play_addr"] is not JObject addr || addr["url_list"] is not JArray urls) return error;
                var safeUrls = urls.Values<string>().Select(s => SafeUrl(s, false)).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToList();
                if (safeUrls.Count == 0) return error;
                card = Card(id, (string)item["desc"], author, cover, duration, avatar);
                return BuildVodDescriptor(card, safeUrls, Agent, includeReferer: false);
            }
            catch (Exception) { card = null; }
            return error;
        }

        internal static PlaybackSourceDescriptor ParseLiveRoom(string html, string rid, out CatalogMedia card)
        {
            card = null;
            var error = new PlaybackSourceDescriptor { Source = "douyin", Error = LiveUnavailable };
            if (string.IsNullOrEmpty(html) || LiveRoomId("live:" + rid) != rid) return error;
            try
            {
                string clean = html.Replace("\\\"", "\"").Replace("\\/", "/").Replace("\\u0026", "&");
                string streamUrl = "";
                bool isHls = false;
                foreach (string quality in new[] { "FULL_HD1", "HD1", "SD1", "SD2", "ORIGIN" })
                {
                    var m = Regex.Match(clean, @"""" + quality + @"""\s*:\s*""(https?://[^""]+?\.m3u8[^""]*)""");
                    if (m.Success)
                    {
                        string cand = SafeLiveStreamUrl(m.Groups[1].Value);
                        if (cand.Length > 0) { streamUrl = cand; isHls = true; break; }
                    }
                }
                if (streamUrl.Length == 0)
                {
                    var m = Regex.Match(clean, @"""hls_pull_url""\s*:\s*""(https?://[^""]+?\.m3u8[^""]*)""");
                    if (m.Success)
                    {
                        string cand = SafeLiveStreamUrl(m.Groups[1].Value);
                        if (cand.Length > 0) { streamUrl = cand; isHls = true; }
                    }
                }
                if (streamUrl.Length == 0)
                {
                    foreach (Match m in Regex.Matches(clean, @"https?://[^""'\s<>\\]+?\.m3u8[^""'\s<>\\]*"))
                    {
                        string cand = SafeLiveStreamUrl(m.Value);
                        if (cand.Length > 0) { streamUrl = cand; isHls = true; break; }
                    }
                }
                if (streamUrl.Length == 0)
                {
                    foreach (Match m in Regex.Matches(clean, @"https?://[^""'\s<>\\]+?\.flv[^""'\s<>\\]*"))
                    {
                        string cand = SafeLiveStreamUrl(m.Value);
                        if (cand.Length > 0) { streamUrl = cand; isHls = false; break; }
                    }
                }
                if (streamUrl.Length == 0) return error;
                var titleMatch = Regex.Match(clean, @"""title""\s*:\s*""([^""]{1,120})""");
                var nickMatch = Regex.Match(clean, @"""nickname""\s*:\s*""([^""]{1,50})""");
                var avMatch = Regex.Match(clean, @"""avatar_thumb""\s*:\s*\{[^{}]{0,400}?""url_list""\s*:\s*\[\s*""(https://[^""]+)""");
                string title = titleMatch.Success ? titleMatch.Groups[1].Value : "";
                string author = nickMatch.Success ? nickMatch.Groups[1].Value : "";
                string avatar = avMatch.Success ? SafeUrl(avMatch.Groups[1].Value, true) : "";
                card = LiveCard(rid, title, author, "", avatar);
                var headers = new Dictionary<string, string> { { "User-Agent", DesktopAgent }, { "Referer", LiveReferer } };
                var result = PlaybackSourceDescriptor.FromSingleUrl(card.CanonicalKey, "douyin", streamUrl,
                    headers, seekable: false, bypassCache: true, mimeType: isHls ? "application/x-mpegURL" : "video/x-flv");
                result.AllowPcRtx3D = false;
                result.DurationSeconds = 0d;
                result.Title = card.Title; result.Author = card.Author; result.CoverUrl = card.Cover;
                result.AuthorAvatarUrl = card.Avatar;
                result.ViewType = "flat"; result.StereoMode = "mono";
                return result;
            }
            catch (Exception) { card = null; }
            return error;
        }

        // ---------------------------------------------------------------------
        // Cookie & Anonymous Device Persistence
        // ---------------------------------------------------------------------

        static string DeviceCachePath()
        {
            try { return Path.Combine(Application.persistentDataPath, "douyin_device.json"); }
            catch (Exception) { return ""; }
        }

        static string EditorCookiePath()
        {
            try { return Path.Combine(Application.persistentDataPath, "douyin_cookies_editor.json"); }
            catch (Exception) { return ""; }
        }

        static void EnsureIdentityLoaded()
        {
            if (identityLoaded) return;
            identityLoaded = true;
            try
            {
                string rawCookies = "";
#if UNITY_ANDROID && !UNITY_EDITOR
                using (var unity = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (var activity = unity.GetStatic<AndroidJavaObject>("currentActivity"))
                using (var bridge = new AndroidJavaClass("com.abplayer.xr.DouyinVrBridge"))
                {
                    if (activity != null)
                        rawCookies = bridge.CallStatic<string>("loadCookies", activity) ?? "";
                }
#else
                string path = EditorCookiePath();
                if (path.Length > 0 && File.Exists(path))
                    rawCookies = File.ReadAllText(path);
#endif
                if (!string.IsNullOrWhiteSpace(rawCookies))
                    userSession = DouyinABogus.ParseCookieHeader(rawCookies);
            }
            catch (Exception) { }

            try
            {
                string devPath = DeviceCachePath();
                if (devPath.Length > 0 && File.Exists(devPath))
                {
                    var obj = JObject.Parse(File.ReadAllText(devPath));
                    string tw = (string)obj["ttwid"] ?? "";
                    long exp = (long?)obj["expires"] ?? 0L;
                    long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    if (tw.Length > 0 && exp > nowUnix + 86400L)
                    {
                        cachedAnonTtwid = tw;
                        cachedAnonExpiresUnix = exp;
                    }
                }
            }
            catch (Exception) { }
        }

        static void PersistUserCookies(string rawCookie)
        {
            try
            {
#if UNITY_ANDROID && !UNITY_EDITOR
                using var unity = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unity.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge = new AndroidJavaClass("com.abplayer.xr.DouyinVrBridge");
                if (activity != null)
                {
                    if (string.IsNullOrWhiteSpace(rawCookie))
                        bridge.CallStatic<bool>("clearCookies", activity);
                    else
                        bridge.CallStatic<bool>("saveCookies", activity, rawCookie);
                }
#else
                string path = EditorCookiePath();
                if (path.Length == 0) return;
                if (string.IsNullOrWhiteSpace(rawCookie))
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                else
                {
                    File.WriteAllText(path, rawCookie);
                }
#endif
            }
            catch (Exception) { }
        }

        static void PersistAnonDevice(string ttwid, long expiresUnix)
        {
            if (string.IsNullOrEmpty(ttwid)) return;
            cachedAnonTtwid = ttwid;
            cachedAnonExpiresUnix = expiresUnix;
            string path = DeviceCachePath();
            if (path.Length == 0) return;
            try
            {
                var obj = new JObject { ["ttwid"] = ttwid, ["expires"] = expiresUnix };
                File.WriteAllText(path, obj.ToString(Formatting.None));
            }
            catch (Exception) { }
        }

        public bool ApplyWebPanelCookies(string rawCookie, bool cleared = false)
        {
            EnsureIdentityLoaded();
            if (cleared)
            {
                lastAppliedPanelCookies = "";
                userSession = default;
                PersistUserCookies("");
                ResetPaginationState();
                return true;
            }
            if (string.IsNullOrWhiteSpace(rawCookie)) return false;
            if (string.Equals(rawCookie, lastAppliedPanelCookies, StringComparison.Ordinal)) return false;
            var parsed = DouyinABogus.ParseCookieHeader(rawCookie);
            if (string.IsNullOrEmpty(parsed.CookieHeader)) return false;
            bool changed = !string.Equals(userSession.CookieHeader, parsed.CookieHeader, StringComparison.Ordinal);
            userSession = parsed;
            lastAppliedPanelCookies = rawCookie;
            PersistUserCookies(parsed.CookieHeader);
            if (changed) ResetPaginationState();
            return changed;
        }

        void ResetPaginationState()
        {
            recommendRefreshIndex = 0;
            followCursor = 0;
            followHasMore = true;
            collectionCursor = 0;
            collectionHasMore = true;
            searchOffset = 0;
            searchLogId = "";
            searchUseVideoEndpoint = false;
            searchHasMore = true;
            generalSearchBlockedUntil = 0f;
        }

        DouyinCookieSession EffectiveSession()
        {
            EnsureIdentityLoaded();
            if (!string.IsNullOrEmpty(userSession.CookieHeader))
                return userSession;
            if (!string.IsNullOrEmpty(cachedAnonTtwid))
                return DouyinABogus.ParseCookieHeader("ttwid=" + cachedAnonTtwid);
            return default;
        }

        static string ExtractSetCookieValue(List<string> setCookies, string targetName, out long expiresUnix)
        {
            expiresUnix = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds();
            if (setCookies == null) return "";
            foreach (string raw in setCookies)
            {
                if (string.IsNullOrEmpty(raw)) continue;
                var m = Regex.Match(raw, @"(?:^|,\s*|\s)" + Regex.Escape(targetName) + @"=([^;\s,]+)");
                if (!m.Success) continue;
                var maxAge = Regex.Match(raw, @"Max-Age=([0-9]+)", RegexOptions.IgnoreCase);
                if (maxAge.Success && long.TryParse(maxAge.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long sec) && sec > 0)
                    expiresUnix = DateTimeOffset.UtcNow.AddSeconds(sec).ToUnixTimeSeconds();
                return m.Groups[1].Value;
            }
            return "";
        }

        // ---------------------------------------------------------------------
        // Pooled Non-Blocking HTTP Transport
        // ---------------------------------------------------------------------

        IEnumerator SendHttp(
            string method,
            string url,
            string cookieHeader,
            string userAgent,
            string referer,
            string contentType,
            string body,
            Dictionary<string, string> extraHeaders,
            int timeoutMs,
            bool followRedirects,
            int ticket,
            Action<HttpResult> done)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            long reqId = 0L;
            string extraJson = extraHeaders != null && extraHeaders.Count > 0 ? JsonConvert.SerializeObject(extraHeaders) : "";
            try
            {
                using var bridge = new AndroidJavaClass("com.abplayer.xr.DouyinVrBridge");
                reqId = bridge.CallStatic<long>(
                    "startHttpRequest",
                    method, url, cookieHeader ?? "", userAgent ?? "", referer ?? "",
                    contentType ?? "", body ?? "", extraJson, timeoutMs, followRedirects);
            }
            catch (Exception ex)
            {
                done(new HttpResult { Ok = false, Error = ex.GetType().Name });
                yield break;
            }
            if (reqId <= 0L)
            {
                done(new HttpResult { Ok = false, Error = "http_queue_full" });
                yield break;
            }

            float deadline = Time.realtimeSinceStartup + Math.Max(3f, timeoutMs / 1000f + 2f);
            string rawWrapper = "";
            using (var bridge = new AndroidJavaClass("com.abplayer.xr.DouyinVrBridge"))
            {
                while (string.IsNullOrEmpty(rawWrapper) && Time.realtimeSinceStartup < deadline)
                {
                    if (ticket > 0 && ticket != generation)
                    {
                        try { bridge.CallStatic("cancelHttpRequest", reqId); } catch (Exception) { }
                        done(new HttpResult { Ok = false, Error = "cancelled" });
                        yield break;
                    }
                    yield return null;
                    try { rawWrapper = bridge.CallStatic<string>("pollHttpResult", reqId) ?? ""; }
                    catch (Exception) { rawWrapper = ""; break; }
                }
                if (string.IsNullOrEmpty(rawWrapper))
                {
                    try { bridge.CallStatic("cancelHttpRequest", reqId); } catch (Exception) { }
                    done(new HttpResult { Ok = false, Error = "timeout" });
                    yield break;
                }
            }

            var parseTask = Task.Run(() =>
            {
                var res = new HttpResult();
                try
                {
                    var obj = JObject.Parse(rawWrapper);
                    res.Ok = (bool?)obj["ok"] == true;
                    res.StatusCode = (long?)obj["statusCode"] ?? 0L;
                    res.Body = (string)obj["body"] ?? "";
                    res.Location = (string)obj["location"] ?? "";
                    res.VerifyHeader = (string)obj["verifyHeader"] ?? "";
                    res.Error = (string)obj["error"] ?? "";
                    if (obj["setCookies"] is JArray arr)
                    {
                        foreach (var c in arr.Values<string>())
                            if (!string.IsNullOrEmpty(c)) res.SetCookies.Add(c);
                    }
                }
                catch (Exception ex)
                {
                    res.Ok = false;
                    res.Error = ex.GetType().Name;
                }
                return res;
            });
            while (!parseTask.IsCompleted) yield return null;
            done(parseTask.Result);
#else
            var task = Task.Run(async () =>
            {
                var res = new HttpResult();
                try
                {
                    using var cts = new CancellationTokenSource(Math.Max(2000, timeoutMs));
                    string currentUrl = url;
                    string currentMethod = method;
                    int hops = 0;
                    while (true)
                    {
                        using var req = new HttpRequestMessage(new HttpMethod(currentMethod), currentUrl);
                        if (!string.IsNullOrEmpty(userAgent)) req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                        if (!string.IsNullOrEmpty(referer)) req.Headers.TryAddWithoutValidation("Referer", referer);
                        if (!string.IsNullOrEmpty(cookieHeader)) req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                        if (extraHeaders != null)
                        {
                            foreach (var kv in extraHeaders)
                                if (!string.IsNullOrEmpty(kv.Key) && !string.IsNullOrEmpty(kv.Value))
                                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                        }
                        if (currentMethod == "POST")
                        {
                            string ct = string.IsNullOrEmpty(contentType) ? "application/x-www-form-urlencoded" : contentType;
                            string mediaType = ct.Split(';')[0].Trim();
                            req.Content = new StringContent(body ?? "", Encoding.UTF8, mediaType);
                        }

                        using var resp = await editorHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                        int code = (int)resp.StatusCode;
                        if (followRedirects && (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                            && hops < 4 && resp.Headers.Location != null)
                        {
                            var nextUri = resp.Headers.Location.IsAbsoluteUri
                                ? resp.Headers.Location
                                : new Uri(new Uri(currentUrl), resp.Headers.Location);
                            currentUrl = nextUri.AbsoluteUri;
                            if (code == 303) currentMethod = "GET";
                            hops++;
                            continue;
                        }

                        res.StatusCode = code;
                        res.Ok = code >= 200 && code < 300;
                        if (resp.Headers.Location != null)
                            res.Location = resp.Headers.Location.IsAbsoluteUri
                                ? resp.Headers.Location.AbsoluteUri
                                : new Uri(new Uri(currentUrl), resp.Headers.Location).AbsoluteUri;
                        if (resp.Headers.TryGetValues("Set-Cookie", out var scValues))
                            res.SetCookies.AddRange(scValues);
                        if (resp.Headers.TryGetValues("X-Vc-Bdturing-Parameters", out var verifyVals))
                            res.VerifyHeader = verifyVals.FirstOrDefault() ?? "";
                        if (currentMethod != "HEAD")
                            res.Body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        break;
                    }
                }
                catch (Exception ex)
                {
                    res.Ok = false;
                    res.Error = ex.GetType().Name;
                }
                return res;
            });
            while (!task.IsCompleted)
            {
                if (ticket > 0 && ticket != generation)
                {
                    done(new HttpResult { Ok = false, Error = "cancelled" });
                    yield break;
                }
                yield return null;
            }
            done(task.Result);
#endif
        }

        IEnumerator EnsureAnonymousTtwid(bool forceRefresh, int ticket)
        {
            EnsureIdentityLoaded();
            if (!forceRefresh && !string.IsNullOrEmpty(userSession.CookieHeader)) yield break;
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!forceRefresh && !string.IsNullOrEmpty(cachedAnonTtwid) && cachedAnonExpiresUnix > nowUnix + 86400L)
                yield break;

            HttpResult res = null;
            yield return SendHttp("POST", TtwidRegisterUrl, "", DesktopAgent, DouyinReferer,
                "application/json", TtwidRegisterBody, null, 8000, false, ticket, r => res = r);
            if (res == null) yield break;
            string tw = ExtractSetCookieValue(res.SetCookies, "ttwid", out long expUnix);
            if (tw.Length > 0) PersistAnonDevice(tw, expUnix);
        }

        IEnumerator EnsureLiveAnonCookie(bool forceRefresh, int ticket, Action<string> done)
        {
            EnsureIdentityLoaded();
            float now = Time.realtimeSinceStartup;
            if (!forceRefresh && !string.IsNullOrEmpty(cachedLiveTtwid) && now < cachedLiveTtwidExpiresAt)
            {
                done("ttwid=" + cachedLiveTtwid + "; " + LiveAcNonce);
                yield break;
            }
            if (!forceRefresh && !string.IsNullOrEmpty(cachedAnonTtwid) && !DouyinABogus.HasLoggedInOrTicketGuardCookie(EffectiveSession().CookieHeader))
            {
                cachedLiveTtwid = cachedAnonTtwid;
                cachedLiveTtwidExpiresAt = now + LiveTtwidTtlSeconds;
                done("ttwid=" + cachedLiveTtwid + "; " + LiveAcNonce);
                yield break;
            }

            foreach (string method in new[] { "HEAD", "GET" })
            {
                HttpResult res = null;
                yield return SendHttp(method, LiveReferer, "", DesktopAgent, "", "", "", null, 5000, false, ticket, r => res = r);
                if (ticket > 0 && ticket != generation) { done(""); yield break; }
                string tw = ExtractSetCookieValue(res?.SetCookies, "ttwid", out _);
                if (tw.Length > 0)
                {
                    cachedLiveTtwid = tw;
                    cachedLiveTtwidExpiresAt = Time.realtimeSinceStartup + LiveTtwidTtlSeconds;
                    done("ttwid=" + tw + "; " + LiveAcNonce);
                    yield break;
                }
            }
            done(!string.IsNullOrEmpty(cachedLiveTtwid) ? "ttwid=" + cachedLiveTtwid + "; " + LiveAcNonce : LiveAcNonce);
        }

        IEnumerator SendSignedWebApi(string method, string path, string extraQuery, string formBody, int ticket, Action<HttpResult> done)
        {
            yield return EnsureAnonymousTtwid(forceRefresh: false, ticket);
            if (ticket > 0 && ticket != generation) { done(new HttpResult { Error = "cancelled" }); yield break; }

            var session = EffectiveSession();
            string signedQuery = signer.BuildSignedWebQuery(extraQuery, formBody, session);
            string url = "https://www.douyin.com" + path + "?" + signedQuery;
            Dictionary<string, string> extra = null;
            if (!string.IsNullOrEmpty(session.Uifid))
            {
                extra = new Dictionary<string, string>(2)
                {
                    ["uifid"] = session.Uifid,
                    ["x-tt-argus"] = "1"
                };
            }

            HttpResult res = null;
            yield return SendHttp(method, url, session.CookieHeader, DesktopAgent, DouyinReferer,
                "application/x-www-form-urlencoded; charset=UTF-8", formBody, extra, 10000, false, ticket, r => res = r);

            // If anonymous ttwid expired/refused with empty reply, refresh anonymous device once and retry.
            if (res != null && (res.Ok && string.IsNullOrWhiteSpace(res.Body) || res.StatusCode == 403)
                && !session.LoggedIn && string.IsNullOrEmpty(res.VerifyHeader)
                && (ticket <= 0 || ticket == generation))
            {
                yield return EnsureAnonymousTtwid(forceRefresh: true, ticket);
                var refreshed = EffectiveSession();
                string retryQuery = signer.BuildSignedWebQuery(extraQuery, formBody, refreshed);
                yield return SendHttp(method, "https://www.douyin.com" + path + "?" + retryQuery,
                    refreshed.CookieHeader, DesktopAgent, DouyinReferer,
                    "application/x-www-form-urlencoded; charset=UTF-8", formBody, null, 10000, false, ticket, r => res = r);
            }

            done(res ?? new HttpResult { Ok = false, Error = "network" });
        }

        public static void PrewarmMediaUrl(string videoUrl, string referer = DouyinReferer)
        {
            if (string.IsNullOrEmpty(videoUrl)) return;
            lock (cacheLock)
            {
                if (prewarmedHostsOrUrls.Count > 256) prewarmedHostsOrUrls.Clear();
                if (!prewarmedHostsOrUrls.Add(videoUrl)) return;
            }
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var bridge = new AndroidJavaClass("com.abplayer.xr.DouyinVrBridge");
                bridge.CallStatic("prewarmHead", videoUrl, DesktopAgent, referer);
            }
            catch (Exception) { }
#endif
        }

        static void PrewarmPageHead(List<CatalogMedia> items)
        {
            if (items == null || items.Count == 0) return;
            int warmed = 0;
            for (int i = 0; i < items.Count && warmed < PrewarmListHeadCount; i++)
            {
                string id = VideoId(items[i]?.Uri);
                if (id.Length == 0) continue;
                CachedPlay hit;
                bool found;
                lock (cacheLock) found = playCache.TryGetValue(id, out hit);
                if (found && hit.Desc != null && hit.Desc.HasVideo)
                {
                    PrewarmMediaUrl(hit.Desc.PrimaryVideoUrl, DouyinReferer);
                    warmed++;
                }
            }
        }

        public static void PrewarmVideoById(string videoUriOrId)
        {
            string id = VideoId(videoUriOrId);
            if (id.Length == 0) return;
            CachedPlay hit;
            bool found;
            lock (cacheLock) found = playCache.TryGetValue(id, out hit);
            if (found && hit.Desc != null && hit.Desc.HasVideo)
                PrewarmMediaUrl(hit.Desc.PrimaryVideoUrl, DouyinReferer);
        }

        // ---------------------------------------------------------------------
        // Direct Playback Resolution (VOD + Live)
        // ---------------------------------------------------------------------

        IEnumerator Resolve(string id, bool forceRefresh, Action<PlaybackSourceDescriptor, CatalogMedia> done)
        {
            if (id.Length == 0)
            {
                done(new PlaybackSourceDescriptor { Source = "douyin", Error = "抖音作品编号无效" }, null);
                yield break;
            }
            CachedPlay hit = default;
            bool hasHit;
            lock (cacheLock) hasHit = !forceRefresh && playCache.TryGetValue(id, out hit);
            if (hasHit && Time.realtimeSinceStartup < hit.ExpiresAt && hit.Desc != null && hit.Desc.HasVideo)
            {
                done(hit.Desc, hit.Card);
                yield break;
            }

            // 1. Primary: fast signed JSON detail API (/aweme/v1/web/aweme/detail/).
            HttpResult apiRes = null;
            yield return SendSignedWebApi("GET", "/aweme/v1/web/aweme/detail/", "aweme_id=" + Uri.EscapeDataString(id), "", 0, r => apiRes = r);
            if (apiRes != null && apiRes.Ok && !string.IsNullOrWhiteSpace(apiRes.Body))
            {
                float now = Time.realtimeSinceStartup;
                var parseTask = Task.Run(() =>
                {
                    try
                    {
                        var root = JObject.Parse(apiRes.Body);
                        if (((int?)root["status_code"] ?? -1) != 0) return (false, (CatalogMedia)null, (PlaybackSourceDescriptor)null, false);
                        var detail = root["aweme_detail"] as JObject;
                        if (detail == null) return (false, (CatalogMedia)null, (PlaybackSourceDescriptor)null, false);
                        if (detail["images"] is JArray imgs && imgs.Count > 0)
                            return (false, (CatalogMedia)null, new PlaybackSourceDescriptor { Source = "douyin", Error = "该作品为抖音图文内容，暂不支持视频播放" }, true);
                        bool ok = TryParseAwemeObject(detail, now, out var parsedCard, out var parsedDesc, skipAds: false);
                        return (ok, parsedCard, parsedDesc, false);
                    }
                    catch (Exception) { return (false, (CatalogMedia)null, (PlaybackSourceDescriptor)null, false); }
                });
                while (!parseTask.IsCompleted) yield return null;
                var (ok, detailCard, detailDesc, isPhotoAlbum) = parseTask.Result;
                if (isPhotoAlbum && detailDesc != null) { done(detailDesc, null); yield break; }
                if (ok && detailDesc != null && detailDesc.HasVideo)
                {
                    done(detailDesc, detailCard);
                    yield break;
                }
            }

            // 2. Fallback: public mobile share page (single-pass background parse).
            HttpResult shareRes = null;
            yield return SendHttp("GET", "https://www.iesdouyin.com/share/video/" + id + "/", "", Agent, "", "", "", null, 10000, true, 0, r => shareRes = r);
            if (shareRes == null || !shareRes.Ok || string.IsNullOrEmpty(shareRes.Body))
            {
                done(new PlaybackSourceDescriptor { Source = "douyin", Error = "无法读取抖音视频，请检查网络或更换作品" }, null);
                yield break;
            }
            var shareTask = Task.Run(() =>
            {
                var d = ParseShare(shareRes.Body, id, out var c);
                return (d, c);
            });
            while (!shareTask.IsCompleted) yield return null;
            var (descriptor, card) = shareTask.Result;
            if (descriptor != null && descriptor.HasVideo && card != null)
            {
                lock (cacheLock)
                    playCache[id] = new CachedPlay(descriptor, card, Time.realtimeSinceStartup + VodPlayCacheTtlSeconds);
            }
            done(descriptor, card);
        }

        IEnumerator ResolveLive(string rid, bool forceRefresh, Action<PlaybackSourceDescriptor, CatalogMedia> done)
        {
            if (rid.Length == 0)
            {
                done(new PlaybackSourceDescriptor { Source = "douyin", Error = LiveUnavailable }, null);
                yield break;
            }
            CachedPlay hit = default;
            bool hasHit;
            lock (cacheLock) hasHit = !forceRefresh && liveCache.TryGetValue(rid, out hit);
            if (hasHit && Time.realtimeSinceStartup < hit.ExpiresAt && hit.Desc != null && hit.Desc.HasVideo)
            {
                done(hit.Desc, hit.Card);
                yield break;
            }

            // 1. Primary: fast live.douyin.com JSON API (/webcast/room/web/enter/).
            string discoveredRoomId = "";
            string discoveredSecUid = "";
            lock (cacheLock)
            {
                if (liveRoomMeta.TryGetValue(rid, out var cachedMeta))
                {
                    discoveredRoomId = cachedMeta.RoomId;
                    discoveredSecUid = cachedMeta.SecUid;
                }
            }

            for (int attempt = 0; attempt < 2; attempt++)
            {
                string liveCookie = "";
                yield return EnsureLiveAnonCookie(forceRefresh: attempt > 0, 0, c => liveCookie = c);
                string extra = "enter_from=web_live&cookie_enabled=true&screen_width=1920&screen_height=1080" +
                    "&browser_language=zh-CN&browser_platform=Win32&browser_name=Chrome&browser_version=130.0.0.0" +
                    "&web_rid=" + Uri.EscapeDataString(rid);
                string url = "https://live.douyin.com/webcast/room/web/enter/?" + signer.BuildSignedLiveQuery(extra);

                HttpResult res = null;
                yield return SendHttp("GET", url, liveCookie, DesktopAgent, LiveReferer + rid, "", "", null, 8000, false, 0, r => res = r);
                if (res != null && res.Ok && string.IsNullOrWhiteSpace(res.Body) && attempt == 0)
                    continue;

                if (res != null && res.Ok && !string.IsNullOrWhiteSpace(res.Body))
                {
                    float now = Time.realtimeSinceStartup;
                    var task = Task.Run(() =>
                    {
                        try
                        {
                            var root = JObject.Parse(res.Body);
                            if (((int?)root["status_code"] ?? -1) != 0) return (false, false, "", "", (CatalogMedia)null, (PlaybackSourceDescriptor)null);
                            var data = root["data"] as JObject;
                            if (((int?)data?["room_status"] ?? 0) != 0) return (false, true, "", "", (CatalogMedia)null, (PlaybackSourceDescriptor)null);
                            var arr = data?["data"] as JArray;
                            if (arr == null || arr.Count == 0 || arr[0] is not JObject roomObj)
                                return (false, false, "", "", (CatalogMedia)null, (PlaybackSourceDescriptor)null);
                            string rId = (string)roomObj["id_str"] ?? "";
                            string sUid = (string)roomObj["owner"]?["sec_uid"] ?? (string)data["user"]?["sec_uid"] ?? "";
                            if (((int?)roomObj["status"] ?? 0) != 2)
                                return (false, true, rId, sUid, (CatalogMedia)null, (PlaybackSourceDescriptor)null);
                            bool ok = TryParseLiveRoomObject(roomObj, rid, onAirHint: true, now, out var c, out var d);
                            return (ok, false, rId, sUid, c, d);
                        }
                        catch (Exception) { return (false, false, "", "", (CatalogMedia)null, (PlaybackSourceDescriptor)null); }
                    });
                    while (!task.IsCompleted) yield return null;
                    var (ok, ended, rId, sUid, card, desc) = task.Result;
                    if (!string.IsNullOrEmpty(rId)) discoveredRoomId = rId;
                    if (!string.IsNullOrEmpty(sUid)) discoveredSecUid = sUid;
                    if (ended)
                    {
                        done(new PlaybackSourceDescriptor { Source = "douyin", Error = "该直播间已下播" }, null);
                        yield break;
                    }
                    if (ok && desc != null && desc.HasVideo)
                    {
                        done(desc, card);
                        yield break;
                    }
                }
                break;
            }

            // 2. Fallback 1: no-login, no-signature app share reflow API (handles viewer-on-mic rooms too).
            if (!string.IsNullOrEmpty(discoveredRoomId))
            {
                string reflowUrl = LiveReflowBaseUrl + "?type_id=0&live_id=1&version_code=99.99.99&app_id=1128&room_id=" + Uri.EscapeDataString(discoveredRoomId);
                if (!string.IsNullOrEmpty(discoveredSecUid))
                    reflowUrl += "&sec_user_id=" + Uri.EscapeDataString(discoveredSecUid);
                HttpResult reflowRes = null;
                yield return SendHttp("GET", reflowUrl, "", MobileLiveAgent, "", "", "", null, 8000, false, 0, r => reflowRes = r);
                if (reflowRes != null && reflowRes.Ok && !string.IsNullOrWhiteSpace(reflowRes.Body))
                {
                    float now = Time.realtimeSinceStartup;
                    var task = Task.Run(() =>
                    {
                        try
                        {
                            var root = JObject.Parse(reflowRes.Body);
                            if (((int?)root["status_code"] ?? -1) != 0) return (false, (CatalogMedia)null, (PlaybackSourceDescriptor)null);
                            var roomObj = root["data"]?["room"] as JObject;
                            bool ok = TryParseLiveRoomObject(roomObj, rid, onAirHint: true, now, out var c, out var d);
                            return (ok, c, d);
                        }
                        catch (Exception) { return (false, (CatalogMedia)null, (PlaybackSourceDescriptor)null); }
                    });
                    while (!task.IsCompleted) yield return null;
                    var (ok, card, desc) = task.Result;
                    if (ok && desc != null && desc.HasVideo)
                    {
                        done(desc, card);
                        yield break;
                    }
                }
            }

            // 3. Fallback 2: live room HTML regex parser.
            string fallbackCookie = "";
            yield return EnsureLiveAnonCookie(forceRefresh: false, 0, c => fallbackCookie = c);
            HttpResult htmlRes = null;
            yield return SendHttp("GET", LiveReferer + rid, fallbackCookie, DesktopAgent, LiveReferer, "", "", null, 10000, true, 0, r => htmlRes = r);
            if (htmlRes == null || !htmlRes.Ok || string.IsNullOrEmpty(htmlRes.Body))
            {
                done(new PlaybackSourceDescriptor { Source = "douyin", Error = LiveUnavailable }, null);
                yield break;
            }
            var htmlTask = Task.Run(() =>
            {
                var d = ParseLiveRoom(htmlRes.Body, rid, out var c);
                return (d, c);
            });
            while (!htmlTask.IsCompleted) yield return null;
            var (fallbackDesc, fallbackCard) = htmlTask.Result;
            if (fallbackDesc != null && fallbackDesc.HasVideo && fallbackCard != null)
            {
                lock (cacheLock)
                    liveCache[rid] = new CachedPlay(fallbackDesc, fallbackCard, Time.realtimeSinceStartup + LivePlayCacheTtlSeconds);
            }
            done(fallbackDesc, fallbackCard);
        }

        public IEnumerator ResolveOnlineSource(CatalogMedia media, Action<PlaybackSourceDescriptor> done, bool forceRefresh = false)
        {
            string liveRid = LiveRoomId(media?.Uri);
            if (liveRid.Length > 0)
            {
                yield return ResolveLive(liveRid, forceRefresh, (result, card) =>
                {
                    if (card != null)
                    {
                        MergeMedia(media, card, authoritative: true);
                        if (result != null)
                        {
                            if (!IsPlaceholderTitle(media.Title)) result.Title = media.Title;
                            if (!IsPlaceholderAuthor(media.Author)) result.Author = media.Author;
                        }
                    }
                    done(result);
                });
                yield break;
            }
            yield return Resolve(VideoId(media?.Uri), forceRefresh, (result, card) =>
            {
                if (card != null)
                {
                    MergeMedia(media, card, authoritative: true);
                    if (result != null)
                    {
                        if (!IsPlaceholderTitle(media.Title)) result.Title = media.Title;
                        if (!IsPlaceholderAuthor(media.Author)) result.Author = media.Author;
                        if (!string.IsNullOrEmpty(media.Cover)) result.CoverUrl = media.Cover;
                        if (!string.IsNullOrEmpty(media.Avatar)) result.AuthorAvatarUrl = media.Avatar;
                    }
                }
                done(result);
            });
        }

        // ---------------------------------------------------------------------
        // Metadata Enrichment (only triggers for sparse legacy cached cards)
        // ---------------------------------------------------------------------

        public void EnrichVisible(MonoBehaviour host, IEnumerable<CatalogMedia> visibleItems, Action<string> onUpdated)
        {
            if (!host || visibleItems == null) return;
            enrichCallback = onUpdated;
            float now = Time.realtimeSinceStartup;
            foreach (var item in visibleItems)
            {
                if (!NeedsMetadataEnrichment(item)) continue;
                string id = VideoId(item.Uri);
                if (id.Length == 0) continue;
                if (TryGetCachedMetadata(id, out var cached))
                {
                    if (MergeMetadata(item, cached.Title, cached.Author, cached.Cover, cached.Duration, false, cached.Avatar))
                        onUpdated?.Invoke(id);
                    if (!NeedsMetadataEnrichment(item)) continue;
                }
                if (inFlightMeta.Contains(id) || queuedMetaIds.Contains(id)) continue;
                if (failedMetaUntil.TryGetValue(id, out float until) && now < until) continue;
                queuedMetaIds.Add(id);
                pendingMetaIds.Enqueue(id);
            }
            PumpEnrichQueue(host);
        }

        void PumpEnrichQueue(MonoBehaviour host)
        {
            if (!host || !host.isActiveAndEnabled) return;
            while (activeEnrichCount < MaxEnrichConcurrency && pendingMetaIds.Count > 0)
            {
                string id = pendingMetaIds.Dequeue();
                queuedMetaIds.Remove(id);
                if (inFlightMeta.Contains(id)) continue;
                inFlightMeta.Add(id);
                activeEnrichCount++;
                host.StartCoroutine(FetchShareMetadata(host, id));
            }
        }

        IEnumerator FetchShareMetadata(MonoBehaviour host, string id)
        {
            bool ok = false;
            try
            {
                // Single-pass resolution (reuses fast detail API with share-page fallback, parsed off main thread).
                PlaybackSourceDescriptor resolvedDesc = null;
                CatalogMedia resolvedCard = null;
                yield return Resolve(id, forceRefresh: false, (d, c) => { resolvedDesc = d; resolvedCard = c; });
                ok = resolvedCard != null && TryGetCachedMetadata(id, out var m) && m.HasUsefulData;
            }
            finally
            {
                inFlightMeta.Remove(id);
                activeEnrichCount = Math.Max(0, activeEnrichCount - 1);
                if (ok)
                {
                    failedMetaUntil.Remove(id);
                    enrichCallback?.Invoke(id);
                }
                else
                {
                    failedMetaUntil[id] = Time.realtimeSinceStartup + FailedMetaCooldownSeconds;
                }
                PumpEnrichQueue(host);
            }
        }

        // ---------------------------------------------------------------------
        // Prewarm & Cancel
        // ---------------------------------------------------------------------

        public void Prewarm()
        {
            EnsureIdentityLoaded();
        }

        public IEnumerator PrewarmAsync()
        {
            EnsureIdentityLoaded();
            if (!userSession.LoggedIn)
                yield return EnsureAnonymousTtwid(forceRefresh: false, 0);
        }

        public void Cancel()
        {
            generation++;
        }

        // ---------------------------------------------------------------------
        // Direct Feed / Follow / Collection / Live / Search Browsing
        // ---------------------------------------------------------------------

        public IEnumerator Browse(CatalogBrowseState state, bool append, Action<CatalogPage> done)
        {
            EnsureIdentityLoaded();
            int ticket = ++generation;
            var page = new CatalogPage();
            string tab = state?.Tab ?? "recommend";
            string q = tab == "lookup" ? (state?.Search ?? "").Trim() : "";

            if (tab == "lookup" && q.Length == 0)
            {
                page.Message = "在上方输入关键词、作品编号、直播间链接或抖音分享链接";
                done(page);
                yield break;
            }

            if (q.Length > 0)
            {
                string liveRid = LiveRoomId(q);
                if (liveRid == "") liveRid = LiveRoomId(Regex.Match(q, @"https://live\.douyin\.com/[0-9]{6,19}").Value);
                if (liveRid != "")
                {
                    yield return ResolveLive(liveRid, forceRefresh: false, (d, m) => { if (m != null) page.Items.Add(m); else page.Message = d.Error; });
                    if (ticket == generation) done(page);
                    yield break;
                }
                string id = VideoId(q);
                if (id == "") id = VideoId(Regex.Match(q, @"https://(?:www\.douyin\.com/video/|www\.iesdouyin\.com/share/video/)[0-9]{17,20}").Value);
                var shortLink = Regex.Match(q, @"https://v\.douyin\.com/[a-zA-Z0-9_-]{3,48}/?");
                if (id == "" && shortLink.Success)
                {
                    HttpResult jumpRes = null;
                    yield return SendHttp("GET", shortLink.Value, "", Agent, "", "", "", null, 7000, false, ticket, r => jumpRes = r);
                    if (ticket != generation) yield break;
                    string loc = jumpRes?.Location ?? "";
                    id = VideoId(loc);
                    if (id == "") id = VideoId(Regex.Match(loc, @"/(?:video|share/video)/([0-9]{17,20})").Groups[1].Value);
                }
                if (id != "")
                {
                    yield return Resolve(id, forceRefresh: false, (d, m) => { if (m != null) page.Items.Add(m); else page.Message = d.Error; });
                    if (ticket == generation) done(page);
                    yield break;
                }
                if (q.Contains("://") || q.Length > 60)
                {
                    page.Message = "请使用抖音作品/直播链接、编号或 60 字以内关键词";
                    done(page);
                    yield break;
                }
            }

            switch (tab)
            {
                case "following":
                    yield return BrowseFollowing(append, ticket, page);
                    break;
                case "collection":
                    yield return BrowseCollection(append, ticket, page);
                    break;
                case "live":
                    yield return BrowseLive(ticket, page);
                    break;
                case "lookup":
                    yield return BrowseSearch(q, append, ticket, page);
                    break;
                default:
                    yield return BrowseRecommend(append, ticket, page);
                    break;
            }

            if (ticket != generation) yield break;
            if (page.Items.Count > 0)
            {
                if (!append && (tab == "recommend" || tab == "following" || tab == "collection" || tab == "live"))
                    SaveDiskCache(tab, page.Items);
                PrewarmPageHead(page.Items);
            }
            done(page);
        }

        IEnumerator BrowseRecommend(bool append, int ticket, CatalogPage page)
        {
            int idx = ++recommendRefreshIndex;
            int pullType = (!append && idx > 1) ? 1 : 0;
            string extra = $"count=10&refresh_index={idx}&video_type_select=1&aweme_pc_rec_raw_data=%7B%7D&globalwid=&pull_type={pullType}";

            HttpResult res = null;
            yield return SendSignedWebApi("GET", "/aweme/v1/web/tab/feed/", extra, "", ticket, r => res = r);
            if (ticket != generation) yield break;

            if (!CheckApiResponse(res, page, "推荐")) yield break;

            EnsureSeenLoaded();
            float now = Time.realtimeSinceStartup;
            var parseTask = Task.Run(() =>
            {
                var items = new List<CatalogMedia>();
                string err = "";
                try
                {
                    var root = JObject.Parse(res.Body);
                    int code = (int?)root["status_code"] ?? -1;
                    if (code != 0) return (items, $"抖音推荐返回异常（{code}），请重试");
                    if (root["aweme_list"] is JArray list)
                    {
                        foreach (var a in list.OfType<JObject>())
                        {
                            if (TryParseAwemeObject(a, now, out var card, out _))
                                items.Add(card);
                        }
                    }
                }
                catch (Exception) { err = "解析抖音推荐数据失败，请重试"; }
                return (items, err);
            });
            while (!parseTask.IsCompleted) yield return null;
            if (ticket != generation) yield break;

            var (parsed, parseErr) = parseTask.Result;
            if (!string.IsNullOrEmpty(parseErr)) { page.Message = parseErr; yield break; }
            var fresh = new List<CatalogMedia>();
            var seenOnce = new List<CatalogMedia>();
            foreach (var m in parsed)
            {
                if (IsWatched(m.Uri)) continue;
                if (IsExposed(m.Uri)) seenOnce.Add(m);
                else fresh.Add(m);
            }
            if (fresh.Count >= 4)
            {
                page.Items.AddRange(fresh);
                if (fresh.Count < 8) page.Items.AddRange(seenOnce);
            }
            else if (fresh.Count + seenOnce.Count > 0)
            {
                page.Items.AddRange(fresh);
                page.Items.AddRange(seenOnce);
            }
            else
            {
                page.Items.AddRange(parsed);
            }
            page.Next = "more";
            if (page.Items.Count == 0)
                page.Message = "暂未刷到可播视频，请点「刷新」重试";
        }

        IEnumerator BrowseFollowing(bool append, int ticket, CatalogPage page)
        {
            if (!userSession.LoggedIn)
            {
                page.Message = "请点上方「登录 / 网页」登录（若网页内已登录，点左上角「返回」即可自动同步）";
                yield break;
            }
            if (!append) { followCursor = 0; followHasMore = true; }
            if (append && !followHasMore)
            {
                page.Next = "";
                yield break;
            }

            string extra = $"cursor={followCursor}&level=1&count=20&pull_type=0&aweme_ids=&room_ids=&webcast_sdk_version=170400&webcast_version_code=170400";
            HttpResult res = null;
            yield return SendSignedWebApi("GET", "/aweme/v1/web/follow/feed/", extra, "", ticket, r => res = r);
            if (ticket != generation) yield break;

            if (!CheckApiResponse(res, page, "关注", requireLoginHint: true)) yield break;

            float now = Time.realtimeSinceStartup;
            long curCursor = followCursor;
            var parseTask = Task.Run(() =>
            {
                var items = new List<CatalogMedia>();
                long nextCursor = curCursor;
                bool hasMore = false;
                string err = "";
                try
                {
                    var root = JObject.Parse(res.Body);
                    int code = (int?)root["status_code"] ?? -1;
                    if (code == 8) return (items, nextCursor, false, "抖音登录已失效，请重新点「登录 / 网页」登录");
                    if (code != 0) return (items, nextCursor, false, $"获取关注列表失败（{code}）");
                    nextCursor = (long?)root["cursor"] ?? curCursor;
                    hasMore = ((int?)root["has_more"] ?? 0) != 0 && nextCursor != curCursor;
                    if (root["data"] is JArray list)
                    {
                        foreach (var entry in list.OfType<JObject>())
                        {
                            var aweme = entry["aweme"] as JObject;
                            if (aweme != null)
                            {
                                if (TryParseAwemeObject(aweme, now, out var card, out _))
                                    items.Add(card);
                            }
                            else if (entry["cell_room"] is JObject cr)
                            {
                                var wrapper = new JObject { ["cell_room"] = cr };
                                if (TryParseAwemeObject(wrapper, now, out var liveCard, out _))
                                    items.Add(liveCard);
                            }
                        }
                    }
                }
                catch (Exception) { err = "解析关注列表失败，请重试"; }
                return (items, nextCursor, hasMore, err);
            });
            while (!parseTask.IsCompleted) yield return null;
            if (ticket != generation) yield break;

            var (parsed, nextCur, more, parseErr) = parseTask.Result;
            if (!string.IsNullOrEmpty(parseErr)) { page.Message = parseErr; yield break; }
            followCursor = nextCur;
            followHasMore = more;
            page.Items.AddRange(parsed);
            page.Next = more ? "more" : "";
            if (!append && page.Items.Count == 0)
                page.Message = "关注列表暂无新视频，可点「刷新」或「登录 / 网页」查看";
        }

        IEnumerator BrowseCollection(bool append, int ticket, CatalogPage page)
        {
            if (!userSession.LoggedIn)
            {
                page.Message = "请点上方「登录 / 网页」登录（若网页内已登录，点左上角「返回」即可自动同步）";
                yield break;
            }
            if (!append) { collectionCursor = 0; collectionHasMore = true; }
            if (append && !collectionHasMore)
            {
                page.Next = "";
                yield break;
            }

            string formBody = $"count=10&cursor={collectionCursor}";
            HttpResult res = null;
            yield return SendSignedWebApi("POST", "/aweme/v1/web/aweme/listcollection/", "publish_video_strategy_type=2", formBody, ticket, r => res = r);
            if (ticket != generation) yield break;

            if (!CheckApiResponse(res, page, "收藏", requireLoginHint: true)) yield break;

            float now = Time.realtimeSinceStartup;
            long curCursor = collectionCursor;
            var parseTask = Task.Run(() =>
            {
                var items = new List<CatalogMedia>();
                long nextCursor = curCursor;
                bool hasMore = false;
                string err = "";
                try
                {
                    var root = JObject.Parse(res.Body);
                    int code = (int?)root["status_code"] ?? -1;
                    if (code == 8) return (items, nextCursor, false, "抖音登录已失效，请重新点「登录 / 网页」登录");
                    if (code != 0) return (items, nextCursor, false, $"获取收藏列表失败（{code}）");
                    nextCursor = (long?)root["cursor"] ?? curCursor;
                    hasMore = ((int?)root["has_more"] ?? 0) != 0 && nextCursor != curCursor;
                    if (root["aweme_list"] is JArray list)
                    {
                        foreach (var a in list.OfType<JObject>())
                        {
                            if (TryParseAwemeObject(a, now, out var card, out _, skipAds: false))
                                items.Add(card);
                        }
                    }
                }
                catch (Exception) { err = "解析收藏列表失败，请重试"; }
                return (items, nextCursor, hasMore, err);
            });
            while (!parseTask.IsCompleted) yield return null;
            if (ticket != generation) yield break;

            var (parsed, nextCur, more, parseErr) = parseTask.Result;
            if (!string.IsNullOrEmpty(parseErr)) { page.Message = parseErr; yield break; }
            collectionCursor = nextCur;
            collectionHasMore = more;
            page.Items.AddRange(parsed);
            page.Next = more ? "more" : "";
            if (!append && page.Items.Count == 0)
                page.Message = "当前抖音账号收藏夹为空";
        }

        IEnumerator BrowseLive(int ticket, CatalogPage page)
        {
            string extra = "app_name=douyin_web&live_id=1&request_tag_from=web&need_map=1&liveid=1&is_draw=1" +
                "&inner_from_drawer=0&custom_count=30&action=load_more&action_type=loadmore" +
                "&enter_source=web_homepage_hot_web_live_card&source_key=web_homepage_hot_web_live_card&maxtime=0";
            HttpResult res = null;
            yield return SendSignedWebApi("GET", "/webcast/feed/", extra, "", ticket, r => res = r);
            if (ticket != generation) yield break;

            if (!CheckApiResponse(res, page, "直播")) yield break;

            float now = Time.realtimeSinceStartup;
            var parseTask = Task.Run(() =>
            {
                var items = new List<CatalogMedia>();
                var seenIds = new HashSet<string>(StringComparer.Ordinal);
                string err = "";
                try
                {
                    var root = JObject.Parse(res.Body);
                    int code = (int?)root["status_code"] ?? -1;
                    if (code != 0) return (items, $"获取抖音直播失败（{code}）");
                    if (root["data"] is JArray list)
                    {
                        foreach (var entry in list.OfType<JObject>())
                        {
                            if (((int?)entry["type"] ?? 0) != 1 || ((bool?)entry["is_pseudo_living"] ?? false)) continue;
                            if (entry["data"] is not JObject roomObj) continue;
                            if (TryParseLiveRoomObject(roomObj, "", onAirHint: true, now, out var card, out _)
                                && seenIds.Add(card.CanonicalKey))
                            {
                                items.Add(card);
                            }
                        }
                    }
                }
                catch (Exception) { err = "解析抖音直播列表失败，请重试"; }
                return (items, err);
            });
            while (!parseTask.IsCompleted) yield return null;
            if (ticket != generation) yield break;

            var (parsed, parseErr) = parseTask.Result;
            if (!string.IsNullOrEmpty(parseErr)) { page.Message = parseErr; yield break; }
            page.Items.AddRange(parsed);
            page.Next = "more";
            if (page.Items.Count == 0)
                page.Message = "直播大厅暂未拉到可播房间，请点「刷新」重试";
        }

        IEnumerator BrowseSearch(string keyword, bool append, int ticket, CatalogPage page)
        {
            bool freshQuery = !append || !string.Equals(keyword, lastSearchKeyword, StringComparison.Ordinal);
            if (freshQuery)
            {
                lastSearchKeyword = keyword;
                searchOffset = 0;
                searchLogId = "";
                searchHasMore = true;
                searchUseVideoEndpoint = Time.realtimeSinceStartup < generalSearchBlockedUntil;
            }
            if (!freshQuery && !searchHasMore)
            {
                page.Next = "";
                yield break;
            }

            for (int fallbackPass = 0; fallbackPass < 2; fallbackPass++)
            {
                bool useGeneral = !searchUseVideoEndpoint;
                string path = useGeneral ? "/aweme/v1/web/general/search/single/" : "/aweme/v1/web/search/item/";
                string extra = useGeneral
                    ? $"search_channel=aweme_general&enable_history={(searchOffset == 0 ? 1 : 0)}&keyword={Uri.EscapeDataString(keyword)}&search_source=normal_search&query_correct_type=1&is_filter_search=0&from_group_id=&offset={searchOffset}&count=10&need_filter_settings={(searchOffset == 0 ? 1 : 0)}&list_type=single"
                    : $"search_channel=aweme_video_web&keyword={Uri.EscapeDataString(keyword)}&search_source=normal_search&query_correct_type=1&is_filter_search=0&offset={searchOffset}&count=10";
                if (!string.IsNullOrEmpty(searchLogId))
                    extra += "&search_id=" + Uri.EscapeDataString(searchLogId);

                HttpResult res = null;
                yield return SendSignedWebApi("GET", path, extra, "", ticket, r => res = r);
                if (ticket != generation) yield break;

                bool hitVerify = res != null && !string.IsNullOrEmpty(res.VerifyHeader);
                if (hitVerify && useGeneral)
                {
                    generalSearchBlockedUntil = Time.realtimeSinceStartup + GeneralSearchCooldownSeconds;
                    searchUseVideoEndpoint = true;
                    searchOffset = 0;
                    searchLogId = "";
                    continue;
                }
                if (res == null || !res.Ok || string.IsNullOrWhiteSpace(res.Body))
                {
                    if (useGeneral && fallbackPass == 0)
                    {
                        searchUseVideoEndpoint = true;
                        searchOffset = 0;
                        searchLogId = "";
                        continue;
                    }
                    CheckApiResponse(res, page, "搜索", requireLoginHint: !userSession.LoggedIn);
                    yield break;
                }

                float now = Time.realtimeSinceStartup;
                int curOffset = searchOffset;
                string curLogId = searchLogId;
                var parseTask = Task.Run(() => ParseSearchResponse(res.Body, now, curOffset, curLogId));
                while (!parseTask.IsCompleted) yield return null;
                if (ticket != generation) yield break;

                var parsed = parseTask.Result;
                if (parsed.NeedVerify && useGeneral)
                {
                    generalSearchBlockedUntil = Time.realtimeSinceStartup + GeneralSearchCooldownSeconds;
                    searchUseVideoEndpoint = true;
                    searchOffset = 0;
                    searchLogId = "";
                    continue;
                }
                if (parsed.NeedLogin)
                {
                    page.Message = "抖音搜索需要登录，请先点上方「登录 / 网页」登录账号";
                    yield break;
                }
                if (parsed.NeedVerify)
                {
                    page.Message = "抖音搜索触发安全验证，可点「登录 / 网页」通过验证后重试，或直接粘贴作品链接";
                    yield break;
                }
                if (!string.IsNullOrEmpty(parsed.Error))
                {
                    if (useGeneral && fallbackPass == 0)
                    {
                        searchUseVideoEndpoint = true;
                        searchOffset = 0;
                        searchLogId = "";
                        continue;
                    }
                    page.Message = parsed.Error;
                    yield break;
                }
                if (parsed.Items.Count == 0 && useGeneral && freshQuery && fallbackPass == 0)
                {
                    searchUseVideoEndpoint = true;
                    searchOffset = 0;
                    searchLogId = "";
                    continue;
                }

                searchOffset = parsed.NextOffset;
                if (!string.IsNullOrEmpty(parsed.LogId)) searchLogId = parsed.LogId;
                searchHasMore = parsed.HasMore;
                page.Items.AddRange(parsed.Items);
                page.Next = parsed.HasMore ? "more" : "";
                if (freshQuery && page.Items.Count == 0)
                    page.Message = "未搜到相关抖音视频，可换关键词或粘贴分享链接";
                yield break;
            }
        }

        sealed class SearchParseResult
        {
            public readonly List<CatalogMedia> Items = new();
            public int NextOffset;
            public string LogId = "";
            public bool HasMore;
            public bool NeedLogin;
            public bool NeedVerify;
            public string Error = "";
        }

        static SearchParseResult ParseSearchResponse(string body, float now, int curOffset, string curLogId)
        {
            var result = new SearchParseResult { NextOffset = curOffset, LogId = curLogId };
            try
            {
                var root = JObject.Parse(body);
                int code = (int?)root["status_code"] ?? -1;
                if (code == 2483 || code == 8) { result.NeedLogin = true; return result; }
                if (code != 0) { result.Error = $"抖音搜索失败（{code}）"; return result; }

                string nilType = (string)root["search_nil_info"]?["search_nil_type"] ?? "";
                string nilItem = (string)root["search_nil_info"]?["search_nil_item"] ?? "";
                if (nilType == "verify_check" || nilItem == "verify_check") { result.NeedVerify = true; return result; }
                if (nilType == "need_login") { result.NeedLogin = true; return result; }

                int cursor = (int?)root["cursor"] ?? curOffset;
                bool hasMore = ((int?)root["has_more"] ?? 0) != 0 && cursor > curOffset;
                result.NextOffset = cursor;
                result.HasMore = hasMore;
                string logId = (string)root["extra"]?["logid"] ?? "";
                if (string.IsNullOrEmpty(result.LogId) && !string.IsNullOrEmpty(logId)) result.LogId = logId;

                var seen = new HashSet<string>(StringComparer.Ordinal);
                void TryAddAweme(JObject a)
                {
                    if (a == null) return;
                    if (TryParseAwemeObject(a, now, out var card, out _) && seen.Add(card.CanonicalKey))
                        result.Items.Add(card);
                }

                if (root["data"] is JArray data)
                {
                    foreach (var entry in data.OfType<JObject>())
                    {
                        TryAddAweme(entry["aweme_info"] as JObject);
                        if (entry["aweme_list"] is JArray awList)
                            foreach (var a in awList.OfType<JObject>()) TryAddAweme(a);
                        if (entry["aweme_mix_info"]?["mix_items"] is JArray mixList)
                            foreach (var a in mixList.OfType<JObject>()) TryAddAweme(a);
                        if (entry["sub_card_list"] is JArray subCards)
                            foreach (var sc in subCards.OfType<JObject>())
                                TryAddAweme(sc["card_info"]?["aweme_info"] as JObject);
                    }
                }
            }
            catch (Exception)
            {
                result.Error = "解析抖音搜索结果失败，请重试";
            }
            return result;
        }

        static bool CheckApiResponse(HttpResult res, CatalogPage page, string tabLabel, bool requireLoginHint = false)
        {
            if (res == null)
            {
                page.Message = $"读取抖音{tabLabel}失败，请检查网络";
                return false;
            }
            if (!string.IsNullOrEmpty(res.VerifyHeader))
            {
                page.Message = "抖音要求完成安全验证，请点上方「登录 / 网页」通过验证后重试";
                return false;
            }
            if (res.StatusCode == 403)
            {
                page.Message = requireLoginHint
                    ? "抖音拒绝访问，请重新点「登录 / 网页」登录账号"
                    : "抖音接口暂拒绝访问（403），可点「登录 / 网页」登录或稍后重试";
                return false;
            }
            if (!res.Ok)
            {
                page.Message = res.StatusCode > 0
                    ? $"抖音{tabLabel}请求失败（HTTP {res.StatusCode}），请重试"
                    : $"抖音{tabLabel}网络连接失败，请检查网络";
                return false;
            }
            if (string.IsNullOrWhiteSpace(res.Body))
            {
                page.Message = requireLoginHint
                    ? "登录态可能已过期，请点上方「登录 / 网页」重新登录"
                    : $"抖音{tabLabel}返回为空，请点「刷新」重试或先登录账号";
                return false;
            }
            return true;
        }

        // ---------------------------------------------------------------------
        // Disk Cache (Async-Friendly Snapshot)
        // ---------------------------------------------------------------------

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static string GetPersistentDataDirCore() => Application.persistentDataPath;

        static string GetPersistentDataDirSafe()
        {
            try { return GetPersistentDataDirCore(); }
            catch (Exception) { return ""; }
        }

        static string CachePath(string tab)
        {
            if (tab != "recommend" && tab != "following" && tab != "collection" && tab != "live") return "";
            string dir = GetPersistentDataDirSafe();
            return dir.Length > 0 ? Path.Combine(dir, "douyin_cache_" + tab + ".json") : "";
        }

        static string SeenHistoryPath()
        {
            string dir = GetPersistentDataDirSafe();
            return dir.Length > 0 ? Path.Combine(dir, "douyin_seen_ids.json") : "";
        }

        static void EnqueueRing(HashSet<string> set, Queue<string> queue, string id, int cap)
        {
            if (string.IsNullOrEmpty(id) || set.Contains(id)) return;
            set.Add(id);
            queue.Enqueue(id);
            while (queue.Count > cap)
                set.Remove(queue.Dequeue());
        }

        static void EnsureSeenLoaded()
        {
            lock (cacheLock)
            {
                if (seenHistoryLoaded) return;
                seenHistoryLoaded = true;
            }
            string path = SeenHistoryPath();
            if (path.Length == 0 || !File.Exists(path)) return;
            try
            {
                var root = JObject.Parse(File.ReadAllText(path));
                lock (cacheLock)
                {
                    if (root["watched"] is JArray wArr)
                    {
                        foreach (var t in wArr.Values<string>())
                        {
                            string id = VideoId(t);
                            if (id.Length > 0) EnqueueRing(watchedIds, watchedOrder, id, MaxWatchedHistory);
                        }
                    }
                    if (root["exposed"] is JArray eArr)
                    {
                        foreach (var t in eArr.Values<string>())
                        {
                            string id = VideoId(t);
                            if (id.Length > 0) EnqueueRing(exposedIds, exposedOrder, id, MaxExposedHistory);
                        }
                    }
                }
            }
            catch (Exception) { }
        }

        static void SaveSeenHistory()
        {
            string path = SeenHistoryPath();
            if (path.Length == 0) return;
            try
            {
                string payload;
                lock (cacheLock)
                {
                    var root = new JObject
                    {
                        ["watched"] = new JArray(watchedOrder),
                        ["exposed"] = new JArray(exposedOrder)
                    };
                    payload = root.ToString(Formatting.None);
                }
                Task.Run(() =>
                {
                    try
                    {
                        string tmp = path + ".tmp";
                        File.WriteAllText(tmp, payload);
                        if (File.Exists(path)) File.Delete(path);
                        File.Move(tmp, path);
                    }
                    catch (Exception) { }
                });
            }
            catch (Exception) { }
        }

        internal static void MarkVideoWatched(string uriOrId)
        {
            string id = VideoId(uriOrId);
            if (id.Length == 0) return;
            EnsureSeenLoaded();
            bool added = false;
            lock (cacheLock)
            {
                if (!watchedIds.Contains(id))
                {
                    EnqueueRing(watchedIds, watchedOrder, id, MaxWatchedHistory);
                    added = true;
                }
            }
            if (added) SaveSeenHistory();
        }

        internal static void RememberExposedIds(IEnumerable<CatalogMedia> items)
        {
            if (items == null) return;
            EnsureSeenLoaded();
            bool added = false;
            lock (cacheLock)
            {
                foreach (var m in items)
                {
                    if (m == null) continue;
                    string id = VideoId(m.Uri);
                    if (id.Length > 0 && !exposedIds.Contains(id))
                    {
                        EnqueueRing(exposedIds, exposedOrder, id, MaxExposedHistory);
                        added = true;
                    }
                }
            }
            if (added) SaveSeenHistory();
        }

        internal static bool IsWatched(string uriOrId)
        {
            string id = VideoId(uriOrId);
            if (id.Length == 0) return false;
            EnsureSeenLoaded();
            lock (cacheLock) return watchedIds.Contains(id);
        }

        internal static bool IsExposed(string uriOrId)
        {
            string id = VideoId(uriOrId);
            if (id.Length == 0) return false;
            EnsureSeenLoaded();
            lock (cacheLock) return exposedIds.Contains(id);
        }

        internal static void SaveDiskCache(string tab, IReadOnlyList<CatalogMedia> items)
        {
            string path = CachePath(tab);
            if (path.Length == 0 || items == null || items.Count == 0) return;
            try
            {
                var arr = new JArray();
                for (int i = 0; i < items.Count && arr.Count < 24; i++)
                {
                    var m = items[i];
                    if (m == null) continue;
                    string liveRid = LiveRoomId(m.Uri);
                    if (liveRid.Length > 0 && string.IsNullOrEmpty(m.Cover)) continue;
                    string id = liveRid.Length > 0 ? "live:" + liveRid : VideoId(m.Uri);
                    if (id.Length == 0) continue;
                    arr.Add(new JObject
                    {
                        ["id"] = id,
                        ["title"] = IsPlaceholderTitle(m.Title) ? "" : m.Title,
                        ["author"] = IsPlaceholderAuthor(m.Author) ? "" : m.Author,
                        ["cover"] = m.Cover ?? "",
                        ["avatar"] = m.Avatar ?? "",
                        ["duration"] = m.Duration
                    });
                }
                if (arr.Count == 0) return;
                string payload = arr.ToString(Formatting.None);
                Task.Run(() =>
                {
                    try
                    {
                        string tmp = path + ".tmp";
                        File.WriteAllText(tmp, payload);
                        if (File.Exists(path)) File.Delete(path);
                        File.Move(tmp, path);
                    }
                    catch (Exception) { }
                });
            }
            catch (Exception) { }
        }

        internal static List<CatalogMedia> LoadDiskCache(string tab)
        {
            string path = CachePath(tab);
            if (path.Length == 0 || !File.Exists(path)) return null;
            try
            {
                var page = Cards(File.ReadAllText(path));
                if (page.Items.Count == 0) return null;
                if (tab == "live")
                {
                    var withCover = page.Items.Where(m => m != null && !string.IsNullOrEmpty(m.Cover)).ToList();
                    return withCover.Count > 0 ? withCover : null;
                }
                if (tab == "recommend")
                {
                    EnsureSeenLoaded();
                    var fresh = new List<CatalogMedia>();
                    var older = new List<CatalogMedia>();
                    foreach (var m in page.Items)
                    {
                        if (m == null) continue;
                        if (IsWatched(m.Uri)) older.Add(m);
                        else fresh.Add(m);
                    }
                    if (fresh.Count >= 4) return fresh;
                    fresh.AddRange(older);
                    return fresh.Count > 0 ? fresh : null;
                }
                return page.Items;
            }
            catch (Exception) { return null; }
        }
    }
}
