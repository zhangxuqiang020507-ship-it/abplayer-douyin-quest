using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;

namespace ABPlayer
{
    public sealed class CoverTextureCache
    {
        const int Limit = 96;
        const long MaxBytes = 64L * 1024L * 1024L;
        const int MaxConcurrentLoads = 6;
        const float FailureRetryDelaySeconds = 60f;
        readonly NetworkManager network;
        readonly Dictionary<string, Texture2D> textures = new();
        readonly Dictionary<string, long> textureBytes = new();
        readonly Dictionary<string, LinkedListNode<string>> order = new();
        readonly LinkedList<string> recent = new();
        readonly Dictionary<RawImage, string> targets = new();
        readonly Dictionary<RawImage, Texture2D> placeholders = new();
        readonly struct PendingLoad
        {
            public readonly string CacheUrl;
            public readonly string RawUrl;
            public PendingLoad(string cacheUrl, string rawUrl) { CacheUrl = cacheUrl; RawUrl = rawUrl; }
        }
        readonly HashSet<string> loading = new();
        readonly Queue<PendingLoad> queue = new();
        readonly Dictionary<string, float> failedUntil = new();
        readonly List<RawImage> deadTargets = new();
        long totalBytes;
        int generation, trimEpoch, activeLoads, bindCounter;
        public int EvictionEpoch { get; private set; }

        public CoverTextureCache(NetworkManager owner) { network = owner; }

        public Texture2D Get(string url)
        {
            if (string.IsNullOrEmpty(url) || !textures.TryGetValue(url, out var image)) return null;
            if (!image)
            {
                textures.Remove(url);
                RemoveByteAccounting(url);
                if (order.TryGetValue(url, out var deadNode)) { recent.Remove(deadNode); order.Remove(url); }
                return null;
            }
            recent.Remove(order[url]);
            recent.AddFirst(order[url]);
            return image;
        }

        public void Unbind(RawImage target)
        {
            if (target != null)
            {
                targets.Remove(target);
                placeholders.Remove(target);
            }
        }

        internal void UnbindTree(Transform root)
        {
            if (!root) return;
            deadTargets.Clear();
            foreach (var pair in targets)
                if (!pair.Key || pair.Key.transform.IsChildOf(root)) deadTargets.Add(pair.Key);
            foreach (var target in deadTargets)
            {
                if (target) target.texture = null;
                targets.Remove(target);
                placeholders.Remove(target);
            }
            deadTargets.Clear();
        }

        internal bool HasDemand(string url)
        {
            foreach (var pair in targets)
                if (pair.Value == url && pair.Key && pair.Key.isActiveAndEnabled) return true;
            return false;
        }

        static bool IsBilibiliImageHost(string url)
        {
            if (!System.Uri.TryCreate(url, System.UriKind.Absolute, out var uri)) return false;
            string host = (uri.Host ?? "").ToLowerInvariant();
            return host == "hdslb.com" || host.EndsWith(".hdslb.com", System.StringComparison.Ordinal) ||
                   host == "bilibili.com" || host.EndsWith(".bilibili.com", System.StringComparison.Ordinal);
        }

        static bool IsDouyinImageHost(string url)
        {
            if (!System.Uri.TryCreate(url, System.UriKind.Absolute, out var uri)) return false;
            string host = (uri.Host ?? "").ToLowerInvariant();
            return host.EndsWith(".douyinpic.com", System.StringComparison.Ordinal) ||
                   host.EndsWith(".byteimg.com", System.StringComparison.Ordinal) ||
                   host.EndsWith(".douyinstatic.com", System.StringComparison.Ordinal) ||
                   host.EndsWith(".pstatp.com", System.StringComparison.Ordinal);
        }

        static long EstimateTextureBytes(Texture2D tex)
        {
            if (!tex) return 0L;
            int bpp = tex.format switch
            {
                TextureFormat.RGB24 => 3,
                TextureFormat.RGB565 => 2,
                TextureFormat.Alpha8 => 1,
                TextureFormat.R8 => 1,
                _ => 4
            };
            long baseBytes = (long)Mathf.Max(1, tex.width) * Mathf.Max(1, tex.height) * bpp;
            return tex.mipmapCount > 1 ? (baseBytes * 4L + 2L) / 3L : baseBytes;
        }

        void SetByteAccounting(string url, long bytes)
        {
            if (textureBytes.TryGetValue(url, out long prev)) totalBytes -= prev;
            textureBytes[url] = bytes;
            totalBytes += bytes;
            if (totalBytes < 0L) totalBytes = 0L;
        }

        void RemoveByteAccounting(string url)
        {
            if (textureBytes.TryGetValue(url, out long prev))
            {
                totalBytes -= prev;
                textureBytes.Remove(url);
                if (totalBytes < 0L) totalBytes = 0L;
            }
        }

        static string ResizeBilibiliThumbnailUrl(string url)
        {
            if (string.IsNullOrEmpty(url) || url.IndexOf('@') >= 0 || url.IndexOf('?') >= 0 || url.IndexOf('#') >= 0)
                return url;
            if (!System.Uri.TryCreate(url, System.UriKind.Absolute, out var uri)) return url;
            string host = (uri.Host ?? "").ToLowerInvariant();
            if (host != "hdslb.com" && !host.EndsWith(".hdslb.com", System.StringComparison.Ordinal))
                return url;
            string path = uri.AbsolutePath ?? "";
            if (!path.StartsWith("/bfs/", System.StringComparison.OrdinalIgnoreCase)) return url;
            int dot = path.LastIndexOf('.');
            if (dot < 0 || dot >= path.Length - 1) return url;
            string ext = path.Substring(dot).ToLowerInvariant();
            if (ext != ".jpg" && ext != ".jpeg" && ext != ".png") return url;
            int width = path.IndexOf("/bfs/face/", System.StringComparison.OrdinalIgnoreCase) >= 0 ? 160 : 672;
            string outExt = ext == ".png" ? ".png" : ".jpg";
            return url + "@" + width + "w" + outExt;
        }

        static string TryDeriveRawBilibiliUrl(string cacheUrl)
        {
            if (string.IsNullOrEmpty(cacheUrl) || !IsBilibiliImageHost(cacheUrl)) return null;
            int at = cacheUrl.LastIndexOf('@');
            if (at <= 0) return null;
            string suffix = cacheUrl.Substring(at);
            if (suffix == "@672w.jpg" || suffix == "@672w.png" || suffix == "@160w.jpg" || suffix == "@160w.png")
                return cacheUrl.Substring(0, at);
            return null;
        }

        public void Bind(RawImage target, string url, Texture2D placeholder)
        {
            if (!target) return;
            string rawUrl = BilibiliClient.NormalizeImageUrl(url);
            string cacheUrl = ResizeBilibiliThumbnailUrl(rawUrl);
            if (++bindCounter >= 32 || targets.Count > 128)
            {
                bindCounter = 0;
                PruneDeadTargets();
            }
            targets[target] = cacheUrl ?? "";
            if (placeholder) placeholders[target] = placeholder;
            else placeholders.Remove(target);
            var image = Get(cacheUrl);
            Set(target, image ? image : placeholder ? placeholder : Texture2D.grayTexture);
            if (!image && !string.IsNullOrEmpty(cacheUrl) && Application.isPlaying && network && network.isActiveAndEnabled)
            {
                if (failedUntil.TryGetValue(cacheUrl, out float retryAt) && Time.unscaledTime < retryAt) return;
                if (loading.Add(cacheUrl))
                {
                    queue.Enqueue(new PendingLoad(cacheUrl, cacheUrl != rawUrl ? rawUrl : null));
                    PumpQueue();
                }
            }
        }

        void PruneDeadTargets()
        {
            deadTargets.Clear();
            foreach (var pair in targets)
                if (!pair.Key) deadTargets.Add(pair.Key);
            for (int i = 0; i < deadTargets.Count; i++)
            {
                targets.Remove(deadTargets[i]);
                placeholders.Remove(deadTargets[i]);
            }
            deadTargets.Clear();
        }

        void RestorePlaceholder(RawImage target)
        {
            if (!target) return;
            placeholders.TryGetValue(target, out var ph);
            Set(target, ph ? ph : Texture2D.grayTexture);
        }

        void PumpQueue()
        {
            if (!network || !network.isActiveAndEnabled) return;
            while (activeLoads < MaxConcurrentLoads && queue.Count > 0)
            {
                var item = queue.Dequeue();
                string nextUrl = item.CacheUrl;
                // A queued URL may outlive its drawer, filter or recycled card. Other visible
                // consumers can still share the download; otherwise release the dedup slot.
                if (string.IsNullOrEmpty(nextUrl) || textures.ContainsKey(nextUrl) || !HasDemand(nextUrl))
                {
                    loading.Remove(nextUrl);
                    continue;
                }
                activeLoads++;
                network.StartCoroutine(Load(nextUrl, item.RawUrl, generation, trimEpoch));
            }
        }

        static void Set(RawImage target, Texture texture)
        {
            target.texture = texture;
            if (target.TryGetComponent<AspectRatioFitter>(out var fit) && texture.height > 0)
                fit.aspectRatio = (float)texture.width / texture.height;
            target.GetComponent<AutoRawImageCropper>()?.UpdateCrop();
            target.GetComponent<RoundedCoverCropper>()?.Sync();
        }

        static bool IsWebpUrl(string url)
        {
            if (string.IsNullOrEmpty(url) || !System.Uri.TryCreate(url, System.UriKind.Absolute, out var uri))
                return false;
            return (uri.AbsolutePath ?? "").EndsWith(".webp", System.StringComparison.OrdinalIgnoreCase);
        }

        static bool HasWebpMagic(byte[] data)
        {
            return data != null && data.Length >= 12 &&
                   data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F' &&
                   data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P';
        }

        UnityWebRequest CreateRequest(string url, bool includeBiliReferer, out bool isBiliImage, out bool rawBytesMode)
        {
            rawBytesMode = false;
#if UNITY_ANDROID && !UNITY_EDITOR
            rawBytesMode = IsWebpUrl(url);
#endif
            UnityWebRequest request;
            if (rawBytesMode)
            {
                request = UnityWebRequest.Get(url);
            }
            else
            {
                var options = DownloadedTextureParams.Default;
                options.readable = false; options.mipmapChain = true;
                request = UnityWebRequestTexture.GetTexture(url, options);
            }
            try
            {
                string token = network.Connections.TokenForRequest(network.avmOrigin, url);
                isBiliImage = false;
                if (token.Length > 0)
                {
                    request.redirectLimit = 0;
                    request.SetRequestHeader("X-Access-Token", token);
                }
                else if (IsBilibiliImageHost(url))
                {
                    isBiliImage = true;
                    request.SetRequestHeader("User-Agent", BilibiliClient.DefaultUserAgent);
                    if (includeBiliReferer)
                        request.SetRequestHeader("Referer", "https://www.bilibili.com/");
                }
                else if (IsDouyinImageHost(url))
                {
                    request.SetRequestHeader("User-Agent", DouyinClient.DesktopAgent);
                    request.SetRequestHeader("Referer", "https://www.douyin.com/");
                }
                request.timeout = 10;
                return request;
            }
            catch
            {
                request.Dispose();
                throw;
            }
        }

        IEnumerator Load(string url, string rawFallbackUrl, int version, int loadTrimEpoch)
        {
            Texture2D image = null;
            bool ok = false;
            bool canceledRetry = false;
            string requestUrl = url;
            bool includeReferer = false;
            bool triedRawFallback = false;
            bool triedReferer = false;
            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    UnityWebRequest request;
                    bool isBiliImage;
                    bool rawBytesMode;
                    try
                    {
                        request = CreateRequest(requestUrl, includeBiliReferer: includeReferer, out isBiliImage, out rawBytesMode);
                    }
                    catch (System.Exception)
                    {
                        break;
                    }

                    long responseCode = 0;
                    byte[] rawBytes = null;
                    bool httpSuccess = false;
                    try
                    {
                        yield return request.SendWebRequest();
                        responseCode = request.responseCode;
                        if (version == generation && request.result == UnityWebRequest.Result.Success)
                        {
                            httpSuccess = true;
                            if (rawBytesMode)
                            {
                                rawBytes = request.downloadHandler?.data;
                            }
                            else
                            {
                                image = DownloadHandlerTexture.GetContent(request);
                                ok = image != null;
                            }
                        }
                    }
                    finally
                    {
                        request.Dispose();
                    }

                    if (httpSuccess && rawBytesMode && version == generation && rawBytes != null && rawBytes.Length > 16)
                    {
#if UNITY_ANDROID && !UNITY_EDITOR
                        if (HasWebpMagic(rawBytes))
                        {
                            long jobId = 0;
                            try
                            {
                                using var bridge = new AndroidJavaClass("com.abplayer.xr.DouyinVrBridge");
                                jobId = bridge.CallStatic<long>("submitWebpToJpeg", rawBytes);
                            }
                            catch (System.Exception)
                            {
                                jobId = 0;
                            }
                            if (jobId > 0)
                            {
                                byte[] converted = null;
                                float deadline = Time.unscaledTime + 3.0f;
                                while (version == generation && Time.unscaledTime < deadline)
                                {
                                    yield return null;
                                    try
                                    {
                                        using var bridge = new AndroidJavaClass("com.abplayer.xr.DouyinVrBridge");
                                        converted = bridge.CallStatic<byte[]>("takeWebpResult", jobId);
                                    }
                                    catch (System.Exception)
                                    {
                                        converted = System.Array.Empty<byte>();
                                    }
                                    if (converted != null) break;
                                }
                                rawBytes = converted;
                            }
                        }
#endif
                        if (version == generation && rawBytes != null && rawBytes.Length > 16 && !HasWebpMagic(rawBytes))
                        {
                            var tex = new Texture2D(2, 2, TextureFormat.RGB24, mipChain: true);
                            if (tex.LoadImage(rawBytes, markNonReadable: true))
                            {
                                image = tex;
                                ok = true;
                            }
                            else
                            {
                                Object.Destroy(tex);
                            }
                        }
                    }

                    if (ok || version != generation || !isBiliImage)
                        break;
                    if (responseCode == 403 && !triedReferer)
                    {
                        if (!HasDemand(url)) { canceledRetry = true; break; }
                        triedReferer = true;
                        includeReferer = true;
                        continue;
                    }
                    if ((responseCode == 400 || responseCode == 404) && !triedRawFallback &&
                        !string.IsNullOrEmpty(rawFallbackUrl) && rawFallbackUrl != requestUrl)
                    {
                        if (!HasDemand(url)) { canceledRetry = true; break; }
                        triedRawFallback = true;
                        requestUrl = rawFallbackUrl;
                        continue;
                    }
                    break;
                }
            }
            finally
            {
                if (version == generation)
                {
                    activeLoads = Mathf.Max(0, activeLoads - 1);
                    loading.Remove(url);
                }
            }

            if (version != generation)
            {
                if (image) Object.Destroy(image);
                yield break;
            }

            if (!ok)
            {
                if (!canceledRetry)
                    failedUntil[url] = Time.unscaledTime + FailureRetryDelaySeconds;
                PumpQueue();
                yield break;
            }

            if (loadTrimEpoch != trimEpoch && !HasDemand(url))
            {
                Object.Destroy(image);
                PumpQueue();
                yield break;
            }

            failedUntil.Remove(url);
            image.filterMode = FilterMode.Trilinear; image.wrapMode = TextureWrapMode.Clamp;
            Texture2D overwrittenTex = null;
            if (textures.TryGetValue(url, out var existingTex) && existingTex != image)
                overwrittenTex = existingTex;
            textures[url] = image;
            SetByteAccounting(url, EstimateTextureBytes(image));
            if (order.TryGetValue(url, out var existingNode))
                recent.Remove(existingNode);
            order[url] = recent.AddFirst(url);
            deadTargets.Clear();
            foreach (var binding in targets)
            {
                if (!binding.Key) deadTargets.Add(binding.Key);
                else if (binding.Value == url) Set(binding.Key, image);
            }
            for (int i = 0; i < deadTargets.Count; i++)
            {
                targets.Remove(deadTargets[i]);
                placeholders.Remove(deadTargets[i]);
            }
            deadTargets.Clear();
            if (overwrittenTex) Object.Destroy(overwrittenTex);

            bool evictedAny = false;
            for (var node = recent.Last; node != null && (textures.Count > Limit || totalBytes > MaxBytes);)
            {
                var older = node.Previous;
                string candidateUrl = node.Value;
                if (!HasDemand(candidateUrl))
                {
                    var evictedTex = textures[candidateUrl];
                    foreach (var pair in targets)
                        if (pair.Key && pair.Value == candidateUrl && pair.Key.texture == evictedTex)
                            RestorePlaceholder(pair.Key);
                    Object.Destroy(evictedTex);
                    textures.Remove(candidateUrl);
                    RemoveByteAccounting(candidateUrl);
                    order.Remove(candidateUrl);
                    recent.Remove(node);
                    evictedAny = true;
                }
                node = older;
            }
            if (evictedAny) EvictionEpoch++;
            PumpQueue();
        }

        public void TrimUnused()
        {
            trimEpoch++;
            PruneDeadTargets();
            bool evictedAny = false;
            for (var node = recent.Last; node != null;)
            {
                var older = node.Previous;
                string candidateUrl = node.Value;
                if (!HasDemand(candidateUrl))
                {
                    if (textures.TryGetValue(candidateUrl, out var evictedTex))
                    {
                        foreach (var pair in targets)
                            if (pair.Key && pair.Value == candidateUrl && pair.Key.texture == evictedTex)
                                RestorePlaceholder(pair.Key);
                        if (evictedTex) Object.Destroy(evictedTex);
                        textures.Remove(candidateUrl);
                    }
                    RemoveByteAccounting(candidateUrl);
                    order.Remove(candidateUrl);
                    recent.Remove(node);
                    evictedAny = true;
                }
                node = older;
            }
            if (evictedAny) EvictionEpoch++;
        }

        public void ClearForOrigin(string origin)
        {
            if (string.IsNullOrWhiteSpace(origin)) return;
            string prefix = origin.Trim().TrimEnd('/');
            // Bump generation so any in-flight loads from the cleared origin are discarded on completion.
            generation++;
            activeLoads = 0;
            loading.Clear();
            queue.Clear();

            var toRemove = textures.Keys.Where(u => u.StartsWith(prefix, System.StringComparison.OrdinalIgnoreCase)).ToList();
            for (int i = 0; i < toRemove.Count; i++)
            {
                string url = toRemove[i];
                var tex = textures[url];
                foreach (var pair in targets)
                    if (pair.Key && pair.Value == url && pair.Key.texture == tex)
                        RestorePlaceholder(pair.Key);
                if (tex) Object.Destroy(tex);
                textures.Remove(url);
                RemoveByteAccounting(url);
                if (order.TryGetValue(url, out var node)) { recent.Remove(node); order.Remove(url); }
            }
            var failedKeys = failedUntil.Keys.Where(u => u.StartsWith(prefix, System.StringComparison.OrdinalIgnoreCase)).ToList();
            for (int i = 0; i < failedKeys.Count; i++) failedUntil.Remove(failedKeys[i]);
            EvictionEpoch++;

            // Re-enqueue still-bound targets whose in-flight requests were superseded by generation++,
            // including same-origin covers when the cleared origin is still configured (e.g. token rotation).
            PruneDeadTargets();
            if (Application.isPlaying && network && network.isActiveAndEnabled)
            {
                bool originStillActive =
                    (!string.IsNullOrWhiteSpace(network.avmOrigin) &&
                     string.Equals(network.avmOrigin.Trim().TrimEnd('/'), prefix, System.StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(network.spatialOrigin) &&
                     string.Equals(network.spatialOrigin.Trim().TrimEnd('/'), prefix, System.StringComparison.OrdinalIgnoreCase));
                foreach (var pair in targets)
                {
                    string u = pair.Value;
                    if (!pair.Key || string.IsNullOrEmpty(u)) continue;
                    if (!originStillActive && u.StartsWith(prefix, System.StringComparison.OrdinalIgnoreCase)) continue;
                    if (textures.ContainsKey(u)) continue;
                    if (failedUntil.TryGetValue(u, out float retryAt) && Time.unscaledTime < retryAt) continue;
                    if (loading.Add(u)) queue.Enqueue(new PendingLoad(u, TryDeriveRawBilibiliUrl(u)));
                }
                PumpQueue();
            }
        }

        public void Clear()
        {
            generation++;
            EvictionEpoch++;
            activeLoads = 0;
            foreach (var pair in targets)
                if (pair.Key) RestorePlaceholder(pair.Key);
            foreach (var texture in textures.Values) if (texture) Object.Destroy(texture);
            textures.Clear(); textureBytes.Clear(); totalBytes = 0L; order.Clear(); recent.Clear(); loading.Clear(); queue.Clear(); failedUntil.Clear(); targets.Clear(); placeholders.Clear();
        }
    }
}
