using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace ABPlayer
{
    public sealed class CatalogMedia
    {
        public string Source, Uri, Title, Author, Cover, Avatar, Layout, Projection, Group, Value;
        public int MovieId;
        public string LibraryId;
        public int FileId;
        [JsonIgnore] public bool IsPcFile => Source == "local" && MovieId >= AvmFolderBrowser.FirstFileId && MovieId == FileId;
        [JsonIgnore] public bool IsDesktopLocalFile => Source == "local" && MovieId <= 0;
        [JsonIgnore] public bool IsPcLocalSource => IsPcFile || IsDesktopLocalFile;
        [JsonIgnore] public long FileBytes;
        internal int PhotoId;
        internal bool FolderOffline;
        public float Duration;
        public bool Native;
        [JsonIgnore] public bool? LibraryFavorite;
        [JsonIgnore] public double ResumeSeconds;
        [JsonIgnore] public long BilibiliCid;
        public long AuthorMid;
        // Only used while sampling the short-video feed. Never part of a cache key or service request.
        internal int ShortTag;
        internal long ShortUploader;
        internal string ShortBvid;
        [JsonIgnore] string cachedKey, cachedSource, cachedUri;
        [JsonIgnore] public string Key => (cachedKey != null && cachedSource == Source && cachedUri == Uri)
            ? cachedKey : (cachedKey = (cachedSource = Source) + "|" + (cachedUri = Uri));
        [JsonIgnore] public string CanonicalKey => CanonicalKeyOf(Source, Uri);

        static readonly System.Text.RegularExpressions.Regex BiliBvRe =
            new System.Text.RegularExpressions.Regex(@"\b(BV[0-9A-Za-z]{10})\b", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex BiliPageRe =
            new System.Text.RegularExpressions.Regex(@"[?&]p=(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        public static bool IsUnsupportedSource(string source, string uri = null)
        {
            string s = (source ?? "").Trim().ToLowerInvariant();
            if (s == "youtube" || s == "yt") return true;
            if (!string.IsNullOrEmpty(uri))
            {
                string u = uri.Trim();
                if (u.IndexOf("youtube.com", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    u.IndexOf("youtu.be", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        public static string AvmPartUri(int movieId, int fileId) =>
            movieId <= 0 ? "" : (fileId > 0 ? $"avm:{movieId}:{fileId}" : $"avm:{movieId}");

        public static bool TryParseAvmUri(string uri, out int movieId, out int fileId)
        {
            movieId = 0;
            fileId = 0;
            if (string.IsNullOrEmpty(uri) || !uri.StartsWith("avm:", StringComparison.OrdinalIgnoreCase))
                return false;
            string rest = uri.Substring(4).Trim();
            if (rest.StartsWith("//", StringComparison.Ordinal)) rest = rest.Substring(2);
            if (rest.StartsWith("movie/", StringComparison.OrdinalIgnoreCase)) rest = rest.Substring(6);
            int colon = rest.IndexOf(':');
            if (colon < 0)
                return int.TryParse(rest, out movieId) && movieId > 0;
            if (!int.TryParse(rest.Substring(0, colon), out movieId) || movieId <= 0)
            {
                movieId = 0;
                return false;
            }
            if (int.TryParse(rest.Substring(colon + 1), out int parsedFile) && parsedFile > 0)
                fileId = parsedFile;
            return true;
        }

        public static string CanonicalBilibiliUri(string uri, int explicitPartPage = 0)
        {
            string u = (uri ?? "").Trim();
            var bv = BiliBvRe.Match(u);
            if (!bv.Success) return u;
            int p = explicitPartPage;
            if (p <= 0)
            {
                var pm = BiliPageRe.Match(u);
                if (pm.Success && int.TryParse(pm.Groups[1].Value, out int parsed) && parsed > 0)
                    p = parsed;
            }
            string suffix = p > 1 ? "?p=" + p : "";
            return "https://www.bilibili.com/video/" + bv.Groups[1].Value + suffix;
        }

        public static string CanonicalKeyOf(string source, string uri)
        {
            string s = (source ?? "").Trim().ToLowerInvariant();
            string u = (uri ?? "").Trim();
            if (u.Length == 0) return s + "|";
            if (s == "local" && TryParseAvmUri(u, out int avmMovieId, out int avmFileId))
                return "local|" + AvmPartUri(avmMovieId, avmFileId);
            if (s == "bilibili" || (s != "local" && u.IndexOf("bilibili.com", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                var bv = BiliBvRe.Match(u);
                if (bv.Success)
                    return "bilibili|" + CanonicalBilibiliUri(u);
                if (BilibiliClient.TryExtractPgcId(u, out long epId, out long seasonId))
                {
                    if (epId > 0) return "bilibili|https://www.bilibili.com/bangumi/play/ep" + epId;
                    if (seasonId > 0) return "bilibili|https://www.bilibili.com/bangumi/play/ss" + seasonId;
                }
            }
            return s + "|" + u;
        }

        public static bool Flag(JToken value) => value != null && (value.Type == JTokenType.Boolean ? (bool)value :
            value.ToString() == "1" || string.Equals(value.ToString(), "true", StringComparison.OrdinalIgnoreCase));

        public static CatalogMedia Online(JObject row, string source, string origin)
        {
            var uri = (string)row["uri"] ?? (string)row["source_uri"];
            if (string.IsNullOrEmpty(uri) || (string)row["source"] != source || IsUnsupportedSource(source, uri)) return null;
            return new CatalogMedia
            {
                Source = source,
                Uri = uri,
                Title = (string)row["title"] ?? uri,
                Author = (string)row["creator"],
                Cover = CatalogTransport.Url(origin, (string)row["cover_url"]),
                Avatar = CatalogTransport.Url(origin, (string)row["creator_avatar_url"] ?? (string)row["avatar_url"]),
                Duration = (float?)row["duration_seconds"] ?? 0,
                Native = Flag(row["is_native_3d"]),
                Layout = NetworkManager.NormalizeStereo((string)row["suggested_stereo_mode"] ?? (string)row["stereo_mode"]),
                Projection = ProjectionFrom(row, "flat")
            };
        }

        public static CatalogMedia Local(JObject row, string origin)
        {
            int id = (int?)row["movie_id"] ?? (int?)row["id"] ?? 0;
            if (id <= 0) return null;
            bool vr = Flag(row["vr"]) || Flag(row["is_vr"]);
            return new CatalogMedia
            {
                Source = "local",
                MovieId = id,
                LibraryId = (string)row["library_id"],
                Uri = "avm:" + id,
                Title = (string)row["title"] ?? (string)row["display_code"] ?? (string)row["code"] ?? id.ToString(),
                Author = (string)row["display_code"] ?? (string)row["code"] ?? (string)row["studio"],
                Cover = CatalogTransport.Url(origin, "/api/cover/" + id + "?w=480"),
                Native = vr || Flag(row["is_native_3d"]) || NetworkManager.NormalizeStereo((string)row["stereo_mode"]) != "mono",
                LibraryFavorite = row["favorite"] == null ? null : Flag(row["favorite"]),
                Duration = 60 * ((float?)row["runtime"] ?? 0),
                Layout = NetworkManager.NormalizeStereo((string)row["stereo_mode"] ?? (vr ? "sbs" : "mono")),
                Projection = ProjectionFrom(row, vr ? "VR180" : "flat")
            };
        }

        static string ProjectionFrom(JObject row, string fallback)
        {
            string view = (string)row["view_type"], projection = (string)row["projection"];
            if (VideoPlayerManager.Panoramic(view)) return view;
            return projection ?? view ?? fallback;
        }
    }

    public sealed class SpatialCacheItem
    {
        public string Id, State, Stage, Error, QualityPreset, Hls, Layout, LibraryId, IngestMode;
        public string RealtimeHls, ScrubUrl;
        public bool Realtime => State == "ready_partial" && !string.IsNullOrEmpty(RealtimeHls);
        public string PlaybackHls => Realtime ? RealtimeHls : Hls;
        public CatalogMedia Media;
        public bool Retained, HasRetention, HasOriginal, HasDownloadProgress, HasDownloadDone, ServerDownloadDone;
        public float Progress, DownloadProgress = 1f, Buffered, Duration;
        public double RealtimeFactor;
        public long CacheBytes;
        public bool Full => State == "ready_full" && !string.IsNullOrEmpty(Hls);
        public bool Active => State == "queued" || State == "buffering" || State == "ready_partial";
        public bool DownloadDone => Full || Realtime ||
            (HasDownloadDone
                ? ServerDownloadDone
                : (HasDownloadProgress
                    ? DownloadProgress >= 0.999f
                    : (Stage != "downloading" && Stage != "weak_net_caching")));

        public static SpatialCacheItem Read(JObject row, string origin)
        {
            string id = (string)row["id"], source = (string)row["source"] ?? "local";
            var uri = (string)row["source_uri"];
            if (string.IsNullOrEmpty(id) || CatalogMedia.IsUnsupportedSource(source, uri)) return null;
            var media = CatalogMedia.Online(row, source, origin) ?? new CatalogMedia
            {
                Source = source,
                Uri = uri ?? "",
                Title = (string)row["title"] ?? id,
                Cover = CatalogTransport.Url(origin, (string)row["cover_url"]),
                Author = (string)row["creator"],
                Duration = (float?)row["duration_seconds"] ?? 0
            };
            if (source == "local" && CatalogMedia.TryParseAvmUri(media.Uri, out int movieId, out int fileId))
            {
                media.MovieId = movieId;
                media.FileId = fileId;
                media.LibraryId = (string)row["library_id"];
            }
            if (string.IsNullOrEmpty(media.Uri)) media.Uri = "spatial:" + id;
            // Realtime variants and previews must stay on the paired Spatial origin.
            string realtime = "/api/spatial/media/" + CatalogTransport.Q(id) + "/realtime/index.m3u8";
            var dlToken = row["download_progress"];
            bool hasDlProgress = dlToken != null && (dlToken.Type == JTokenType.Float || dlToken.Type == JTokenType.Integer);
            return new SpatialCacheItem
            {
                Id = id,
                LibraryId = (string)row["library_id"],
                State = (string)row["status"],
                Stage = (string)row["stage"] ?? "",
                IngestMode = (string)row["ingest_mode"] ?? "",
                Error = (string)row["error"] ?? "",
                QualityPreset = ((string)row["quality_preset"] ?? "").Trim().ToLowerInvariant(),
                CacheBytes = (long?)row["cache_bytes"] ?? 0,
                Media = media,
                Hls = CatalogTransport.Url(origin, (string)row["hls_url"]),
                RealtimeHls = (string)row["realtime_hls_url"] == realtime ? CatalogTransport.Url(origin, realtime) : "",
                ScrubUrl = CatalogMedia.Flag(row["scrub_preview"])
                    ? CatalogTransport.Url(origin, realtime.Replace("index.m3u8", "preview.jpg")) : "",
                Layout = NetworkManager.NormalizeStereo((string)row["stereo_mode"] ?? "sbs"),
                Progress = Mathf.Clamp01((float?)row["progress"] ?? 0),
                HasDownloadProgress = hasDlProgress,
                HasDownloadDone = row["download_done"]?.Type == JTokenType.Boolean,
                ServerDownloadDone = CatalogMedia.Flag(row["download_done"]),
                DownloadProgress = hasDlProgress ? Mathf.Clamp01((float?)dlToken ?? 1f) : 1f,
                Buffered = (float?)row["buffered_seconds"] ?? 0,
                RealtimeFactor = (double?)(row["metrics"] as JObject)?["realtime_factor"] ?? 0,
                Duration = media.Duration,
                HasRetention = row["retained"]?.Type == JTokenType.Boolean,
                Retained = CatalogMedia.Flag(row["retained"]),
                HasOriginal = CatalogMedia.Flag(row["source_cached"]) || CatalogMedia.Flag(row["has_2d_cache"])
            };
        }
    }

    public sealed class CatalogPage
    {
        public readonly List<CatalogMedia> Items = new();
        public string Next = "", Message = "";
    }

    public sealed class CatalogTransport
    {
        public const string CacheFull = "缓存空间不足，请在电脑的缓存管理中清理";
        readonly NetworkManager network;
        public CatalogTransport(NetworkManager network) { this.network = network; }

        public static string Url(string origin, string path)
        {
            string trimmed = BilibiliClient.NormalizeImageUrl(path);
            if (trimmed.Length == 0) return "";

            if (System.Uri.TryCreate(trimmed, UriKind.Absolute, out var direct) &&
                (direct.Scheme == "http" || direct.Scheme == "https"))
                return direct.AbsoluteUri;
            if (string.IsNullOrWhiteSpace(origin)) return "";
            if (!System.Uri.TryCreate(origin, UriKind.Absolute, out var root) ||
                !System.Uri.TryCreate(root, trimmed, out var url) || (url.Scheme != "http" && url.Scheme != "https")) return "";
            return url.AbsoluteUri;
        }

        public static string Q(string value) => System.Uri.EscapeDataString(value ?? "");

        public IEnumerator Request(bool avm, string path, Action<JObject, long> done, string method = "GET", JObject body = null)
        {
            string origin = avm ? network.avmOrigin : network.spatialOrigin;
            if (string.IsNullOrWhiteSpace(origin)) { done(null, -1); yield break; }
            string url = Url(origin, path);
            if (url.Length == 0) { done(null, 0); yield break; }
            bool probe = path is "/api/health" or "/api/spatial/health" or "/api/spatial/items";
            using var request = new UnityWebRequest(url, method) { downloadHandler = new DownloadHandlerBuffer(), timeout = probe ? 4 : 20 };
            if (body != null)
            {
                request.uploadHandler = new UploadHandlerRaw(System.Text.Encoding.UTF8.GetBytes(body.ToString(Formatting.None)));
                request.SetRequestHeader("Content-Type", "application/json");
            }
            string token = network.Connections.TokenForRequest(network.avmOrigin, url);
            if (token.Length > 0) { request.redirectLimit = 0; request.SetRequestHeader("X-Access-Token", token); }
#if ABPLAYER_FIELD_DEBUG
            long startedMs = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            yield return request.SendWebRequest();
            JObject result = null;
            if (request.result == UnityWebRequest.Result.Success)
            {
                try { result = string.IsNullOrWhiteSpace(request.downloadHandler.text) ? new JObject() : JObject.Parse(request.downloadHandler.text); }
                catch (JsonException) { }
            }
#if ABPLAYER_FIELD_DEBUG
            long elapsedMs = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - startedMs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            FieldDebug.FieldDebugRecorder.RecordHttp(avm, method, path, request.responseCode, elapsedMs,
                request.result == UnityWebRequest.Result.Success && result != null, request.error);
#endif
            done(result, request.responseCode);
        }

        public static string Error(long code) => code switch
        {
            -1 => "请先在连接设置中填写地址",
            401 or 403 => "请到设置检查登录或访问令牌",
            400 or 404 or 405 => "当前服务端尚未支持此操作",
            409 or 507 => CacheFull,
            _ => "连接失败，点此重试"
        };
    }

    public sealed class MediaCatalogRepository : IPlaybackSourceResolver
    {
        readonly NetworkManager network;
        public readonly SpatialClient Spatial;
        public readonly AvmClient Avm;
        public readonly BilibiliClient Bilibili;
        public readonly DouyinClient Douyin = new();

        readonly Dictionary<string, SpatialCacheItem> jobs = new();
        readonly Dictionary<string, SpatialCacheItem> jobsByKey = new();
        readonly Dictionary<string, SpatialCacheItem> jobsByCanonicalKey = new();
        readonly Dictionary<string, SpatialCacheItem> jobsByCanonicalPreset = new();
        readonly Dictionary<int, SpatialCacheItem> jobsByAvmMovie = new();
        readonly Dictionary<int, bool> localFavorites = new();
        readonly HashSet<string> pending = new();

        ServiceAvailability avmStatus = ServiceAvailability.Unconfigured;
        ServiceAvailability spatialStatus = ServiceAvailability.Unconfigured;
        int spatialConsecutiveFailures;
        int avmConsecutiveFailures;
        const int OfflineAfter = 3;
        int refreshSequence;
        bool bilingualTranslate;
        string translatorReason = "";
        string conversionError = "";
        float nextHealthAt;
        ServiceCapabilitySnapshot capabilities;
        string lastCapabilitySig = "";

        CatalogFavorites favorites;
        CatalogFavorites Bookmarks => favorites ??= new CatalogFavorites(
            network.Connections.IsPreview,
            CatalogFavorites.DefaultPrefsKey,
            "ABPlayer.Catalog.Favorites." + network.spatialOrigin + "|" + network.avmOrigin);
        PcFolderRecentHistory pcFolderRecent;
        PcFolderRecentHistory PcRecent => pcFolderRecent ??= new PcFolderRecentHistory(network.Connections.IsPreview);
        public IReadOnlyList<CatalogMedia> PcFolderRecentItems => PcRecent.ToMediaList();
        public void RecordPcFolderRecent(CatalogMedia media) { if (PcRecent.Record(media)) Changed?.Invoke(); }
        public bool RemovePcFolderRecent(int fileId, string libraryId = null) { bool removed = PcRecent.Remove(fileId, libraryId); if (removed) Changed?.Invoke(); return removed; }
        public void ClearPcFolderRecent() { if (PcRecent.Clear()) Changed?.Invoke(); }

        public ServiceCapabilitySnapshot Capabilities => capabilities ??= BuildCapabilitySnapshot();
        public event Action<ServiceCapabilitySnapshot> CapabilitiesChanged;

        public IEnumerator ResolveOnlineSource(CatalogMedia media, int partPage, string preferredQuality, Action<PlaybackSourceDescriptor> done, bool forceRefresh = false)
        {
            if (media?.Source == "local")
            {
                string url = media.MovieId == 0 ? Spatial.Stream2DUrl("local", media.Uri) : "";
                done(string.IsNullOrEmpty(url) ? null :
                    PlaybackSourceDescriptor.FromSingleUrl(media.CanonicalKey, "local", url, seekable: true, bypassCache: true));
                yield break;
            }
            if(media?.Source=="douyin"){
                yield return Douyin.ResolveOnlineSource(media,done,forceRefresh);
                yield break;
            }
            yield return Bilibili.ResolveOnlineSource(media, partPage, preferredQuality, done, forceRefresh);
        }

        public IEnumerator ResolveBilibiliParts(CatalogMedia media, Action<List<PlaybackPartInfo>, string> done) =>
            Bilibili.ResolveBilibiliParts(media, done);

        ServiceCapabilitySnapshot BuildCapabilitySnapshot() => new()
        {
            AvmStatus = avmStatus,
            SpatialStatus = spatialStatus,
            IsAvmConfigured = !string.IsNullOrWhiteSpace(network.avmOrigin),
            AvmEnabled = network.Connections.AvmEnabled,
            IsSpatialConfigured = !string.IsNullOrWhiteSpace(network.spatialOrigin),
            BilingualTranslate = bilingualTranslate,
            TranslatorReason = translatorReason,
            ConversionError = conversionError,
            BilibiliLoggedIn = Bilibili.LoggedIn,
            BilibiliUserName = Bilibili.UserName ?? "",
            BilibiliMid = Bilibili.Mid
        };

        void PublishCapabilitiesIfChanged(bool alsoNotifyCatalogChanged = false)
        {
            var snap = BuildCapabilitySnapshot();
            string sig = $"{(int)snap.AvmStatus}|{(int)snap.SpatialStatus}|{snap.IsAvmConfigured}|{snap.AvmEnabled}|{snap.IsSpatialConfigured}|{snap.BilibiliLoggedIn}|{snap.BilibiliMid}|{snap.BilibiliUserName}|{bilingualTranslate}|{translatorReason}|{conversionError}";
            if (sig == lastCapabilitySig) return;
            lastCapabilitySig = sig;
            capabilities = snap;
            CapabilitiesChanged?.Invoke(snap);
            if (alsoNotifyCatalogChanged) Changed?.Invoke();
        }

        internal void NotifyAvmEnabledChanged() => PublishCapabilitiesIfChanged(alsoNotifyCatalogChanged: true);

        internal void SyncInitialAvailability()
        {
            avmStatus = string.IsNullOrWhiteSpace(network.avmOrigin) ? ServiceAvailability.Unconfigured : ServiceAvailability.Probing;
            spatialStatus = string.IsNullOrWhiteSpace(network.spatialOrigin) ? ServiceAvailability.Unconfigured : ServiceAvailability.Probing;
            spatialConsecutiveFailures = 0;
            avmConsecutiveFailures = 0;
            PublishCapabilitiesIfChanged();
        }

        internal void ReportAvmRequestResult(bool ok, long code)
        {
            if (string.IsNullOrWhiteSpace(network.avmOrigin))
            {
                if (avmStatus != ServiceAvailability.Unconfigured)
                {
                    avmStatus = ServiceAvailability.Unconfigured;
                    PublishCapabilitiesIfChanged(alsoNotifyCatalogChanged: true);
                }
                return;
            }
            // Auth, missing optional endpoints and data conflicts are application responses.
            if (ok || (code >= 400 && code < 500 && code != 408))
            {
                avmConsecutiveFailures = 0;
                if (avmStatus != ServiceAvailability.Online)
                {
                    avmStatus = ServiceAvailability.Online;
                    PublishCapabilitiesIfChanged(alsoNotifyCatalogChanged: true);
                }
            }
            else
            {
                avmConsecutiveFailures = Math.Min(avmConsecutiveFailures + 1, 10);
                if (avmConsecutiveFailures >= OfflineAfter && avmStatus != ServiceAvailability.Offline)
                {
                    avmStatus = ServiceAvailability.Offline;
                    PublishCapabilitiesIfChanged(alsoNotifyCatalogChanged: true);
                }
                network.EnsureAvmRecoveryProbe();
            }
        }

        CatalogMedia WithCurrentOrigins(CatalogMedia media)
        {
            if (media == null) return null;
            string origin = media.Source == "local" ? network.avmOrigin : network.spatialOrigin;
            string cover = CatalogFavorites.RewriteServiceUrl(media.Cover, origin);
            string avatar = CatalogFavorites.RewriteServiceUrl(media.Avatar, origin);
            if (string.Equals(cover, media.Cover, StringComparison.Ordinal) &&
                string.Equals(avatar, media.Avatar, StringComparison.Ordinal))
                return media;
            // Return a non-mutating copy so stored bookmark entries are never altered in-place.
            return new CatalogMedia
            {
                Source = media.Source,
                Uri = media.Uri,
                Title = media.Title,
                Author = media.Author,
                Cover = cover,
                Avatar = avatar,
                Layout = media.Layout,
                Projection = media.Projection,
                Group = media.Group,
                Value = media.Value,
                MovieId = media.MovieId,
                FileId = media.FileId,
                LibraryId = media.LibraryId,
                Duration = media.Duration,
                Native = media.Native,
                LibraryFavorite = media.LibraryFavorite
            };
        }

        internal void SyncLocalFavorite(CatalogMedia media, bool? value)
        {
            if (media == null || media.Source != "local" || media.MovieId <= 0 || !value.HasValue) return;
            localFavorites[media.MovieId] = value.Value;
            media.LibraryFavorite = value.Value;
            if (!value.Value)
            {
                if (Bookmarks.Contains(media)) Bookmarks.Set(media, false);
            }
        }

        public bool IsFavorite(CatalogMedia media)
        {
            if (media == null || media.IsPcLocalSource || CatalogMedia.IsUnsupportedSource(media.Source, media.Uri)) return false;
            if (media.Source == "local" && media.MovieId > 0)
            {
                if (localFavorites.TryGetValue(media.MovieId, out bool known)) return known;
                if (media.LibraryFavorite.HasValue) return media.LibraryFavorite.Value;
            }
            return Bookmarks.Contains(media);
        }

        public IEnumerable<CatalogMedia> Favorites => Bookmarks.Entries.Select(b => WithCurrentOrigins(b.Media))
            .Where(m => m != null && !m.IsPcLocalSource && !CatalogMedia.IsUnsupportedSource(m.Source, m.Uri))
            .GroupBy(m => m.CanonicalKey).Select(g => g.First());

        public IEnumerable<SpatialCacheItem> Jobs => jobs.Values;
        public int ActiveCount => jobs.Values.Count(j => j.Active);
        public string Capacity { get; private set; }
        public double UsedBytes { get; private set; }
        public double LimitBytes { get; private set; }
        public double RetainedBytes { get; private set; }
        public bool HasCapacity { get; private set; }
        public string ConnectionMessage { get; private set; }
        public event Action Changed;
        internal event Action CacheRefreshed;

        int generation;
        int avmGeneration;
        int revision;
        string lastPollSignature;

        public MediaCatalogRepository(NetworkManager network)
        {
            this.network = network;
            var http = new CatalogTransport(network);
            Spatial = new SpatialClient(network, http);
            Avm = new AvmClient(network, http);
            Bilibili = new BilibiliClient(network);
            Bilibili.AuthChanged += () => PublishCapabilitiesIfChanged(alsoNotifyCatalogChanged: true);
            avmStatus = string.IsNullOrWhiteSpace(network.avmOrigin) ? ServiceAvailability.Unconfigured : ServiceAvailability.Probing;
            spatialStatus = string.IsNullOrWhiteSpace(network.spatialOrigin) ? ServiceAvailability.Unconfigured : ServiceAvailability.Probing;
        }

        public void ResetAvm()
        {
            avmGeneration++;
            localFavorites.Clear();
            avmConsecutiveFailures = 0;
            avmStatus = string.IsNullOrWhiteSpace(network.avmOrigin)
                ? ServiceAvailability.Unconfigured
                : ServiceAvailability.Probing;
            PublishCapabilitiesIfChanged();
            Changed?.Invoke();
        }

        public void ResetSpatial()
        {
            generation++;
            revision++;
            lastPollSignature = null;
            jobs.Clear();
            jobsByKey.Clear();
            jobsByCanonicalKey.Clear();
            jobsByCanonicalPreset.Clear();
            jobsByAvmMovie.Clear();
            pending.Clear();
            CacheRefreshed?.Invoke();
            Capacity = ConnectionMessage = "";
            UsedBytes = LimitBytes = RetainedBytes = 0;
            HasCapacity = false;
            spatialConsecutiveFailures = 0;
            bilingualTranslate = false;
            translatorReason = "";
            conversionError = "";
            nextHealthAt = 0;
            spatialStatus = string.IsNullOrWhiteSpace(network.spatialOrigin)
                ? ServiceAvailability.Unconfigured
                : ServiceAvailability.Probing;
            PublishCapabilitiesIfChanged();
            Changed?.Invoke();
        }

        public void Reset()
        {
            favorites = null;
            ResetAvm();
            ResetSpatial();
        }

        static string PresetCompositeKey(string canonicalKey, string preset) =>
            (canonicalKey ?? "") + "#preset=" + (preset ?? "");

        static bool MatchesPreset(SpatialCacheItem item, string requiredPreset)
        {
            if (item == null) return false;
            string req = (requiredPreset ?? "").Trim().ToLowerInvariant();
            if (req.Length == 0) return true;
            string actual = (item.QualityPreset ?? "").Trim().ToLowerInvariant();
            if (req == "quality")
                return actual != "fast"; // Reject existing 'fast' jobs when high-quality RTX is requested.
            return string.Equals(actual, req, StringComparison.OrdinalIgnoreCase);
        }

        public SpatialCacheItem Find(CatalogMedia media) => FindWithPreset(media, null);

        public SpatialCacheItem FindJob(string id) =>
            !string.IsNullOrEmpty(id) && jobs.TryGetValue(id, out var job) ? job : null;

        public SpatialCacheItem FindWithPreset(CatalogMedia media, string requiredPreset)
        {
            if (media == null) return null;
            string req = (requiredPreset ?? "").Trim().ToLowerInvariant();
            string canonical = media.CanonicalKey;
            if (!string.IsNullOrEmpty(req) && !string.IsNullOrEmpty(canonical))
            {
                if (jobsByCanonicalPreset.TryGetValue(PresetCompositeKey(canonical, req), out var exactPreset))
                    return exactPreset;
                if (req == "quality" && jobsByCanonicalPreset.TryGetValue(PresetCompositeKey(canonical, ""), out var legacyPreset))
                    return legacyPreset;
            }
            if (jobsByKey.TryGetValue(media.Key, out var exact) && MatchesPreset(exact, req)) return exact;
            if (!string.IsNullOrEmpty(canonical) && jobsByCanonicalKey.TryGetValue(canonical, out var item) && MatchesPreset(item, req)) return item;
            if (media.Source == "local" && media.MovieId > 0 && media.FileId <= 0 &&
                jobsByAvmMovie.TryGetValue(media.MovieId, out var avmJob) && MatchesPreset(avmJob, req))
                return avmJob;
            return null;
        }

        public SpatialCacheItem FindForPart(CatalogMedia media, int fileId, int partIndex = 0, int partCount = 1) =>
            FindForPartWithPreset(media, fileId, partIndex, partCount, null);

        public SpatialCacheItem FindForPartWithPreset(CatalogMedia media, int fileId, int partIndex, int partCount, string requiredPreset)
        {
            var item = LookupPart(media, fileId, partIndex, partCount, requiredPreset);
            if (string.IsNullOrEmpty(media?.LibraryId) || item?.LibraryId == media.LibraryId) return item;
            return jobs.Values.Where(x => x.LibraryId == media.LibraryId && x.Media.MovieId == media.MovieId &&
                    x.Media.FileId == fileId && MatchesPreset(x, requiredPreset))
                .OrderByDescending(JobPriority).FirstOrDefault();
        }

        SpatialCacheItem LookupPart(CatalogMedia media, int fileId, int partIndex, int partCount, string requiredPreset)
        {
            if (media == null) return null;
            string req = (requiredPreset ?? "").Trim().ToLowerInvariant();
            if (media.Source != "local" || media.MovieId <= 0) return FindWithPreset(media, req);
            if (fileId > 0)
            {
                string scopedKey = "local|" + CatalogMedia.AvmPartUri(media.MovieId, fileId);
                if (!string.IsNullOrEmpty(req))
                {
                    if (jobsByCanonicalPreset.TryGetValue(PresetCompositeKey(scopedKey, req), out var scopedPreset))
                        return scopedPreset;
                    if (req == "quality" && jobsByCanonicalPreset.TryGetValue(PresetCompositeKey(scopedKey, ""), out var scopedLegacyPreset))
                        return scopedLegacyPreset;
                }
                if (jobsByKey.TryGetValue(scopedKey, out var scoped) && MatchesPreset(scoped, req)) return scoped;
                if (jobsByCanonicalKey.TryGetValue(scopedKey, out var scopedCanon) && MatchesPreset(scopedCanon, req)) return scopedCanon;
            }
            if (fileId <= 0 || partCount <= 1 || partIndex == 0)
            {
                string legacyKey = "local|" + CatalogMedia.AvmPartUri(media.MovieId, 0);
                if (!string.IsNullOrEmpty(req))
                {
                    if (jobsByCanonicalPreset.TryGetValue(PresetCompositeKey(legacyKey, req), out var legPreset) && IsLegacyCompatible(legPreset, fileId))
                        return legPreset;
                    if (req == "quality" && jobsByCanonicalPreset.TryGetValue(PresetCompositeKey(legacyKey, ""), out var legUnset) && IsLegacyCompatible(legUnset, fileId))
                        return legUnset;
                }
                if (jobsByKey.TryGetValue(legacyKey, out var legacy) && IsLegacyCompatible(legacy, fileId) && MatchesPreset(legacy, req))
                    return legacy;
                if (jobsByCanonicalKey.TryGetValue(legacyKey, out var legacyCanon) && IsLegacyCompatible(legacyCanon, fileId) && MatchesPreset(legacyCanon, req))
                    return legacyCanon;
                if (fileId <= 0 && jobsByAvmMovie.TryGetValue(media.MovieId, out var movieJob) &&
                    (partCount <= 1 || movieJob.Media == null || movieJob.Media.FileId <= 0) &&
                    MatchesPreset(movieJob, req))
                    return movieJob;
            }
            return null;
        }

        static bool IsLegacyCompatible(SpatialCacheItem item, int fileId)
        {
            if (item == null) return false;
            int itemFileId = item.Media?.FileId ?? 0;
            if (itemFileId <= 0 && item.Media != null && CatalogMedia.TryParseAvmUri(item.Media.Uri, out _, out int parsed))
                itemFileId = parsed;
            return fileId <= 0 || itemFileId == fileId;
        }

        static int JobPriority(SpatialCacheItem item)
        {
            if (item == null) return -1;
            int statusRank = item.State == "error" ? 0
                : item.Full ? 4
                : item.Active ? 3
                : item.HasOriginal ? 2
                : 1;
            int presetBonus = item.QualityPreset == "quality" ? 2 : string.IsNullOrEmpty(item.QualityPreset) ? 1 : 0;
            return statusRank * 10 + presetBonus;
        }

        static void IndexPreferred(Dictionary<string, SpatialCacheItem> map, string key, SpatialCacheItem item)
        {
            if (string.IsNullOrEmpty(key) || item == null) return;
            // Server returns /api/spatial/items newest-first (created_at DESC): keep the highest-priority
            // record (ready_full > active > original > other > error, quality > fast), and among equal ranks keep the newest.
            if (!map.TryGetValue(key, out var existing) || JobPriority(item) > JobPriority(existing))
                map[key] = item;
        }

        static void IndexPreferredMovie(Dictionary<int, SpatialCacheItem> map, SpatialCacheItem item)
        {
            if (item?.Media == null || item.Media.Source != "local" || item.Media.MovieId <= 0) return;
            int movieId = item.Media.MovieId;
            if (!map.TryGetValue(movieId, out var existing) || JobPriority(item) > JobPriority(existing))
                map[movieId] = item;
        }

        static void IndexMutated(Dictionary<string, SpatialCacheItem> map, string key, SpatialCacheItem item)
        {
            if (string.IsNullOrEmpty(key) || item == null) return;
            if (!map.TryGetValue(key, out var existing) || existing.Id == item.Id || JobPriority(item) >= JobPriority(existing))
                map[key] = item;
        }

        static void IndexMutatedMovie(Dictionary<int, SpatialCacheItem> map, SpatialCacheItem item)
        {
            if (item?.Media == null || item.Media.Source != "local" || item.Media.MovieId <= 0) return;
            int movieId = item.Media.MovieId;
            if (!map.TryGetValue(movieId, out var existing) || existing.Id == item.Id || JobPriority(item) >= JobPriority(existing))
                map[movieId] = item;
        }

        public bool Busy(CatalogMedia media) => media != null && pending.Contains(media.Key);

        static float BackoffDelay(int consecutiveFailures) =>
            consecutiveFailures <= 0 ? 3f : Mathf.Min(60f, 3f * Mathf.Pow(2f, Mathf.Min(consecutiveFailures, 5)));

        public IEnumerator Poll()
        {
            while (!string.IsNullOrWhiteSpace(network.spatialOrigin))
            {
                yield return Refresh();
                if (string.IsNullOrWhiteSpace(network.spatialOrigin)) yield break;
                float delay = spatialStatus == ServiceAvailability.Offline
                    ? BackoffDelay(spatialConsecutiveFailures)
                    : (ActiveCount > 0 ? 3f : 15f);
                yield return new WaitForSecondsRealtime(delay);
            }
        }

        internal IEnumerator ProbeAvmLoop(float initialDelaySeconds = 0f)
        {
            int stamp = avmGeneration;
            if (initialDelaySeconds > 0f)
                yield return new WaitForSecondsRealtime(initialDelaySeconds);

            while (stamp == avmGeneration && !string.IsNullOrWhiteSpace(network.avmOrigin))
            {
                if (avmStatus == ServiceAvailability.Unconfigured)
                {
                    avmStatus = ServiceAvailability.Probing;
                    PublishCapabilitiesIfChanged();
                }

                bool reached = false;
                yield return Avm.Get("/api/health", (json, c) =>
                {
                    reached = json != null || c == 401 || c == 403 || c == 404;
                });

                if (stamp != avmGeneration || string.IsNullOrWhiteSpace(network.avmOrigin))
                    yield break;

                if (reached)
                {
                    // Keep a lightweight foreground heartbeat so desktop stays aware of live Wi-Fi presence
                    // (and Quest auto-recovers after a PC restart) without requiring manual browsing/playback.
                    yield return new WaitForSecondsRealtime(15f);
                    continue;
                }

                float delay = avmConsecutiveFailures < OfflineAfter ? .75f : BackoffDelay(avmConsecutiveFailures - OfflineAfter + 1);
                yield return new WaitForSecondsRealtime(delay);
            }
        }

        public IEnumerator Refresh()
        {
            if (string.IsNullOrWhiteSpace(network.spatialOrigin))
            {
                if (spatialStatus != ServiceAvailability.Unconfigured)
                {
                    spatialStatus = ServiceAvailability.Unconfigured;
                    PublishCapabilitiesIfChanged();
                }
                yield break;
            }
            int stamp = revision, connection = generation, request = ++refreshSequence;
            bool Current() => generation == connection && stamp == revision && request == refreshSequence;
            // A manual refresh can run while the 15 s idle poll is sleeping. Confirm an outage
            // promptly, without counting an older overlapping request against a newer success.
            JObject json = null;
            long code = 0;
            while (Current())
            {
                yield return Spatial.Get("/api/spatial/items", (body, status) => { json = body; code = status; });
                if (!Current()) yield break;
                if (json?["items"] is JArray) break;
                spatialConsecutiveFailures = Math.Min(spatialConsecutiveFailures + 1, 10);
                if (spatialConsecutiveFailures < OfflineAfter)
                {
                    yield return new WaitForSecondsRealtime(.75f);
                    continue;
                }
                spatialStatus = ServiceAvailability.Offline;
                bilingualTranslate = false;
                translatorReason = "";
                string err = CatalogTransport.Error(code);
                bool msgChanged = ConnectionMessage != err;
                ConnectionMessage = err;
                if (msgChanged) lastPollSignature = null;
                PublishCapabilitiesIfChanged();
                if (msgChanged) Changed?.Invoke();
                yield break;
            }
            if (!Current()) yield break;
            spatialConsecutiveFailures = 0;
            bool becameOnline = spatialStatus != ServiceAvailability.Online;
            spatialStatus = ServiceAvailability.Online;
            ConnectionMessage = "";
            ApplyItems(json, becameOnline);
            if (!Current() || (!becameOnline && Time.unscaledTime < nextHealthAt)) yield break;
            yield return Spatial.Get("/api/spatial/health", (health, _) =>
            {
                if (!Current()) return;
                var caps = health?["capabilities"] as JObject;
                if (health != null)
                    conversionError = health["conversion_available"]?.Value<bool>() == false
                        ? "需要 NVIDIA 显卡" : "";
                var translation = caps?["bilingual_translate"];
                bilingualTranslate = translation?.Type == JTokenType.Boolean && (bool)translation;
                translatorReason = caps?["translator_reason"]?.ToString() ?? "";
                nextHealthAt = Time.unscaledTime + (caps == null ? 5f : 30f);
                PublishCapabilitiesIfChanged();
            });
        }

        void ApplyItems(JObject json, bool becameOnline)
        {
            var fresh = ((json["items"] as JArray) ?? new JArray()).OfType<JObject>()
                .Select(row => SpatialCacheItem.Read(row, network.spatialOrigin)).Where(item => item != null).ToList();
            jobs.Clear();
            jobsByKey.Clear();
            jobsByCanonicalKey.Clear();
            jobsByCanonicalPreset.Clear();
            jobsByAvmMovie.Clear();
            foreach (var item in fresh)
            {
                jobs[item.Id] = item;
                IndexPreferred(jobsByKey, item.Media.Key, item);
                IndexPreferred(jobsByCanonicalKey, item.Media.CanonicalKey, item);
                IndexPreferred(jobsByCanonicalPreset, PresetCompositeKey(item.Media.CanonicalKey, item.QualityPreset), item);
                IndexPreferredMovie(jobsByAvmMovie, item);
            }
            var volume = json["cache"] ?? json;
            double? used = (double?)volume["used_bytes"] ?? (double?)volume["cache_used_bytes"];
            double? limit = (double?)volume["limit_bytes"] ?? (double?)volume["cache_limit_bytes"];
            double? retained = (double?)volume["retained_bytes"] ?? (double?)volume["cache_retained_bytes"];
            bool diskConstrained = (bool?)volume["disk_constrained"] == true;
            HasCapacity = used.HasValue && (limit > 0 || diskConstrained);
            UsedBytes = used ?? 0;
            LimitBytes = limit ?? 0;
            RetainedBytes = retained ?? fresh.Where(j => j.Retained && j.CacheBytes > 0).Sum(j => (double)j.CacheBytes);
            Capacity = !HasCapacity ? "服务端未提供容量"
                : (diskConstrained && LimitBytes <= 0 ? "磁盘空间不足（请在电脑更换缓存位置）"
                    : string.Format(CultureInfo.InvariantCulture, "{0:0.0} / {1:0.0} GB", used / 1e9, limit / 1e9));
            PublishCapabilitiesIfChanged();
            CacheRefreshed?.Invoke();
            string sig = $"{HasCapacity}|{UsedBytes:F0}|{LimitBytes:F0}|{RetainedBytes:F0}|" +
                string.Join(";", fresh.Select(i => $"{i.Id}:{i.State}:{i.Stage}:{i.QualityPreset}:{Mathf.RoundToInt(i.Progress * 100)}:{i.Retained}:{i.HasRetention}:{i.HasOriginal}:{i.Error}"));
            if (becameOnline || sig != lastPollSignature)
            {
                lastPollSignature = sig;
                Changed?.Invoke();
            }
        }

        public void Enqueue(CatalogMedia media, Action<string> done, bool focus = false) =>
            EnqueueWithPreset(media, "quality", done, focus);

        public void EnqueueWithPreset(CatalogMedia media, string qualityPreset, Action<string> done, bool focus = false)
        {
            if (media == null) return;
            if (string.IsNullOrWhiteSpace(network.spatialOrigin))
            {
                done?.Invoke("请在连接设置中填写 PC 3D 转换地址");
                return;
            }
            if (spatialStatus == ServiceAvailability.Offline)
            {
                done?.Invoke("PC 3D 转换当前离线，请检查连接");
                return;
            }
            string preset = SpatialClient.NormalizeQualityPreset(qualityPreset, "quality");
            var known = FindWithPreset(media, preset);
            if (known != null && (known.Active || known.Full))
            {
                if (focus && !known.Full) network.StartCoroutine(Spatial.Focus(known));
                done?.Invoke(known.Full ? "3D 已就绪" : "已在任务中");
                return;
            }
            string canonicalUri = media.Source == "bilibili" ? CatalogMedia.CanonicalBilibiliUri(media.Uri) : media.Uri;
            Mutate(media, Spatial.Queue(media, focus, canonicalUri, preset), done,
                focus ? "已提交 PC 3D 优先转换" : "已加入 PC 3D 转换队列");
        }

        public void EnqueueForBilibiliPart(CatalogMedia media, int partPage, Action<string> done, bool focus = false, string qualityPreset = "quality")
        {
            if (media == null) return;
            string partUri = CatalogMedia.CanonicalBilibiliUri(media.Uri, partPage);
            var scoped = new CatalogMedia
            {
                Source = "bilibili",
                Uri = partUri,
                Title = media.Title,
                Author = media.Author,
                AuthorMid = media.AuthorMid,
                Cover = media.Cover,
                Avatar = media.Avatar,
                Layout = media.Layout,
                Projection = media.Projection,
                Duration = media.Duration,
                Native = media.Native
            };
            EnqueueWithPreset(scoped, qualityPreset, done, focus);
        }

        public void EnqueueForPart(CatalogMedia media, int fileId, int partIndex, int partCount, Action<string> done, bool focus = false) =>
            EnqueueForPartWithPreset(media, fileId, partIndex, partCount, "quality", done, focus);

        public void EnqueueForPartWithPreset(CatalogMedia media, int fileId, int partIndex, int partCount, string qualityPreset, Action<string> done, bool focus = false)
        {
            if (media == null) return;
            if (media.Source != "local" || media.MovieId <= 0 || fileId <= 0)
            {
                EnqueueWithPreset(media, qualityPreset, done, focus);
                return;
            }
            if (string.IsNullOrWhiteSpace(network.spatialOrigin))
            {
                done?.Invoke("请在连接设置中填写 PC 3D 转换地址");
                return;
            }
            if (spatialStatus == ServiceAvailability.Offline)
            {
                done?.Invoke("PC 3D 转换当前离线，请检查连接");
                return;
            }
            string preset = SpatialClient.NormalizeQualityPreset(qualityPreset, "quality");
            var known = FindForPartWithPreset(media, fileId, partIndex, partCount, preset);
            if (known != null && (known.Active || known.Full))
            {
                if (focus && !known.Full) network.StartCoroutine(Spatial.Focus(known));
                done?.Invoke(known.Full ? "3D 已就绪" : "已在任务中");
                return;
            }
            string partUri = CatalogMedia.AvmPartUri(media.MovieId, fileId);
            var scopedMedia = new CatalogMedia
            {
                Source = media.Source,
                Uri = partUri,
                Title = media.Title,
                Author = media.Author,
                Cover = media.Cover,
                Avatar = media.Avatar,
                Layout = media.Layout,
                Projection = media.Projection,
                Group = media.Group,
                Value = media.Value,
                MovieId = media.MovieId,
                FileId = fileId,
                LibraryId = media.LibraryId,
                Duration = media.Duration,
                Native = media.Native,
                LibraryFavorite = media.LibraryFavorite
            };
            Mutate(scopedMedia, Spatial.Queue(scopedMedia, focus, partUri, preset), done,
                focus ? "已提交 PC 3D 优先转换" : "已加入 PC 3D 转换队列");
        }

        public void ToggleFavorite(CatalogMedia media, Action<string> done)
        {
            if (media == null || Busy(media)) return;
            if (media.IsPcLocalSource)
            {
                done?.Invoke(media.IsDesktopLocalFile ? "电脑本地视频不支持收藏" : "PC 文件夹不支持收藏");
                return;
            }
            bool value = !IsFavorite(media);
            if (media.Source != "local" || media.MovieId <= 0) { Favorite(media, value, done); return; }
            int stamp = avmGeneration;
            pending.Add(media.Key);
            network.StartCoroutine(ApplyLocal());
            IEnumerator ApplyLocal()
            {
                JObject result = null; long response = 0;
                void Received(JObject json, long code) { result = json; response = code; }
                yield return Avm.Get("/api/movies/" + media.MovieId, Received);
                if (stamp != avmGeneration) { pending.Remove(media.Key); done?.Invoke("连接已重置"); yield break; }
                if (result != null && CatalogMedia.Flag(result["favorite"]) != value)
                    yield return Avm.ToggleFavorite(media.MovieId, Received);
                if (stamp != avmGeneration) { pending.Remove(media.Key); done?.Invoke("连接已重置"); yield break; }
                pending.Remove(media.Key);
                var flag = result?["favorite"] ?? result?["value"];
                if (flag == null || CatalogMedia.Flag(flag) != value)
                {
                    done?.Invoke(result == null ? CatalogTransport.Error(response) : "AVM 片匣未确认收藏状态");
                    Changed?.Invoke();
                    yield break;
                }
                localFavorites[media.MovieId] = value;
                media.LibraryFavorite = value;
                Favorite(media, value, done);
            }
        }

        public void Favorite(CatalogMedia media, bool value, Action<string> done)
        {
            if (media == null || Busy(media)) return;
            if (media.IsPcLocalSource)
            {
                done?.Invoke(media.IsDesktopLocalFile ? "电脑本地视频不支持收藏" : "PC 文件夹不支持收藏");
                return;
            }
            Bookmarks.Set(media, value);
            bool isAvm = media.Source == "local" && media.MovieId > 0;
            done?.Invoke(isAvm
                ? (value ? "已加入 AVM 片匣收藏" : "已取消 AVM 片匣收藏")
                : (value ? "已加入头显本地收藏（不同步 B站账号）" : "已从头显本地收藏移除"));
            Changed?.Invoke();
        }

        public void TaskAction(SpatialCacheItem item, string action, Action<string> done)
        {
            if (item == null) return;
            if (string.IsNullOrWhiteSpace(network.spatialOrigin))
            {
                done?.Invoke("请在连接设置中填写 PC 3D 转换地址");
                return;
            }
            if (spatialStatus == ServiceAvailability.Offline)
            {
                done?.Invoke("PC 3D 转换当前离线，请检查连接");
                return;
            }
            if (item.Retained) { done?.Invoke("请在电脑的缓存管理中取消固定"); return; }
            Mutate(item.Media, Spatial.TaskAction(item, action), done, "已更新任务");
        }

        public void Clean(Action<string> done)
        {
            if (string.IsNullOrWhiteSpace(network.spatialOrigin))
            {
                done?.Invoke("请在连接设置中填写 PC 3D 转换地址");
                return;
            }
            if (spatialStatus == ServiceAvailability.Offline)
            {
                done?.Invoke("PC 3D 转换当前离线，请检查连接");
                return;
            }
            Mutate(new CatalogMedia { Source = "system", Uri = "clean" }, Spatial.Clear(), done, "已清理全部来源的未固定缓存");
        }

        void Mutate(CatalogMedia media, Func<Action<JObject, long>, IEnumerator> operation, Action<string> done, string success)
        {
            if (!pending.Add(media.Key)) { done?.Invoke("操作处理中，请稍候"); return; }
            revision++;
            network.StartCoroutine(Run());
            IEnumerator Run()
            {
                int connection = generation;
                string message = success;
                yield return operation((json, code) =>
                {
                    if (generation != connection) return;
                    if (json == null) message = CatalogTransport.Error(code);
                    else
                    {
                        var item = SpatialCacheItem.Read(json["item"] as JObject ?? json, network.spatialOrigin);
                        if (item != null)
                        {
                            jobs[item.Id] = item;
                            IndexMutated(jobsByKey, item.Media.Key, item);
                            IndexMutated(jobsByCanonicalKey, item.Media.CanonicalKey, item);
                            IndexMutated(jobsByCanonicalPreset, PresetCompositeKey(item.Media.CanonicalKey, item.QualityPreset), item);
                            IndexMutatedMovie(jobsByAvmMovie, item);
                        }
                    }
                });
                if (generation != connection) { pending.Remove(media.Key); done?.Invoke("连接已重置"); yield break; }
                revision++;
                yield return Refresh();
                if (generation != connection) { pending.Remove(media.Key); done?.Invoke("连接已重置"); yield break; }
                pending.Remove(media.Key);
                done?.Invoke(message);
                Changed?.Invoke();
            }
        }
    }
}
