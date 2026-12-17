package com.abplayer.xr;

import android.content.Context;
import android.hardware.HardwareBuffer;
import android.media.Image;
import android.media.ImageReader;
import android.net.Uri;
import android.os.*;
import android.util.Log;
import android.view.Surface;
import androidx.media3.common.*;
import androidx.media3.common.text.Cue;
import androidx.media3.common.text.CueGroup;
import androidx.media3.database.StandaloneDatabaseProvider;
import androidx.media3.datasource.*;
import androidx.media3.datasource.cache.*;
import androidx.media3.datasource.okhttp.OkHttpDataSource;
import androidx.media3.exoplayer.DefaultLoadControl;
import androidx.media3.exoplayer.ExoPlayer;
import androidx.media3.exoplayer.SeekParameters;
import androidx.media3.exoplayer.source.ConcatenatingMediaSource2;
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory;
import androidx.media3.exoplayer.source.FilteringMediaSource;
import androidx.media3.exoplayer.source.MediaSource;
import androidx.media3.exoplayer.source.MergingMediaSource;
import androidx.media3.exoplayer.source.SingleSampleMediaSource;
import androidx.media3.exoplayer.upstream.DefaultLoadErrorHandlingPolicy;
import androidx.media3.exoplayer.upstream.LoadErrorHandlingPolicy;
import com.unity3d.player.UnityPlayer;
import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.*;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import okhttp3.*;
import org.json.JSONArray;
import org.json.JSONObject;

/**
 * Unity JNI entry points, Media3 1.4.1 dual-track / durl / sidecar-subtitle playback,
 * per-track per-hop header scoping, cache isolation, and primary/spare decoder lifecycle.
 */
public final class PlayerAPI implements VideoOutput.Events {
    static { System.loadLibrary("vulkansurface"); }
    private native boolean SendHardwareBufferToNative(HardwareBuffer buffer, int resourceId);
    private volatile boolean disposed;

    private static final class Lease {
        final ImageReader reader; final Image image; final HardwareBuffer buffer;
        Lease(ImageReader reader, Image image, HardwareBuffer buffer) {
            this.reader = reader; this.image = image; this.buffer = buffer;
        }
    }
    private static final Map<Integer, Lease> leases = new HashMap<>();
    private static final Set<ImageReader> retiredReaders = new HashSet<>();
    private static int nextResource;
    private static int submittedId;
    private static String submitted;

    static synchronized boolean awaitingTextureCallback() {
        return awaitingTextureCallback(null, HardwareFrames.MAX_IMAGES);
    }
    static synchronized boolean awaitingTextureCallback(ImageReader reader, int maxImages) {
        if (submittedId != 0) return true;
        int limit = Math.max(2, maxImages - 1);
        if (reader == null) return leases.size() >= limit;
        int count = 0;
        for (Lease lease : leases.values()) if (lease.reader == reader) count++;
        return count >= limit;
    }
    static synchronized void clearSubmitted() { submitted = null; submittedId = 0; }
    public static synchronized String ConsumeTextureTag(int id) {
        if (id == 0 || id != submittedId) return "";
        String tag = submitted; clearSubmitted(); return tag;
    }
    boolean submitBuffer(String tag, ImageReader reader, Image image, HardwareBuffer buffer) {
        return submitBuffer(tag, reader, image, buffer, HardwareFrames.MAX_IMAGES);
    }
    boolean submitBuffer(String tag, ImageReader reader, Image image, HardwareBuffer buffer, int maxImages) {
        int id;
        synchronized (PlayerAPI.class) {
            if (disposed || awaitingTextureCallback(reader, maxImages)) { image.close(); buffer.close(); return false; }
            do { id = ++nextResource; } while (id == 0 || leases.containsKey(id));
            leases.put(id, new Lease(reader, image, buffer));
            submitted = tag; submittedId = id;
        }
        try {
            if (!SendHardwareBufferToNative(buffer, id)) {
                releaseSpecificResource(id);
                return false;
            }
            return true;
        }
        catch (RuntimeException | LinkageError e) {
            releaseSpecificResource(id); throw e;
        }
    }
    static synchronized void retireReader(ImageReader reader) {
        for (Lease lease : leases.values()) if (lease.reader == reader) { retiredReaders.add(reader); return; }
        retiredReaders.remove(reader); reader.close();
    }
    public static synchronized void releaseSpecificResource(int id) {
        if (id == submittedId) clearSubmitted();
        Lease lease = leases.remove(id);
        if (lease == null) return;
        lease.image.close(); lease.buffer.close();
        if (retiredReaders.contains(lease.reader)) retireReader(lease.reader);
    }

    private static final long VIDEO_CACHE_MAX_BYTES = 1073741824L;
    private static final int MAX_FAILOVER_ATTEMPTS = 6;
    private static final OkHttpClient SHARED_HTTP = new OkHttpClient.Builder()
        .connectTimeout(8, TimeUnit.SECONDS)
        .readTimeout(12, TimeUnit.SECONDS)
        .writeTimeout(15, TimeUnit.SECONDS)
        .build();
    private static final LoadErrorHandlingPolicy FAST_FAILOVER_POLICY = new DefaultLoadErrorHandlingPolicy() {
        @Override
        public long getRetryDelayMsFor(LoadErrorInfo loadErrorInfo) {
            if (loadErrorInfo != null) {
                for (Throwable t = loadErrorInfo.exception; t != null; t = t.getCause()) {
                    if (t instanceof HttpDataSource.InvalidResponseCodeException) {
                        int code = ((HttpDataSource.InvalidResponseCodeException) t).responseCode;
                        if (code == 403 || code == 404 || code == 410) {
                            return C.TIME_UNSET;
                        }
                    }
                }
                if (loadErrorInfo.errorCount > 1) {
                    return C.TIME_UNSET;
                }
            }
            long baseDelay = super.getRetryDelayMsFor(loadErrorInfo);
            return baseDelay == C.TIME_UNSET ? C.TIME_UNSET : 300L;
        }

        @Override
        public int getMinimumLoadableRetryCount(int dataType) {
            return 2;
        }
    };
    private static final Object CACHE_LOCK = new Object();
    private static volatile SimpleCache videoCache;
    private static volatile boolean videoCacheUnavailable;
    private static volatile boolean cacheWarmStarted;

    private static void warmVideoCacheAsync(Context context) {
        if (cacheWarmStarted || videoCache != null || videoCacheUnavailable || context == null) return;
        cacheWarmStarted = true;
        Context app = context.getApplicationContext();
        Thread t = new Thread(() -> ensureVideoCache(app), "ABPlayerCacheWarm");
        t.setDaemon(true);
        t.start();
    }
    private static SimpleCache ensureVideoCache(Context context) {
        if (videoCache != null || videoCacheUnavailable || context == null) return videoCache;
        synchronized (CACHE_LOCK) {
            if (videoCache == null && !videoCacheUnavailable) {
                try {
                    File dir = new File(context.getCacheDir(), "hls_video_cache");
                    videoCache = new SimpleCache(dir, new LeastRecentlyUsedCacheEvictor(VIDEO_CACHE_MAX_BYTES), new StandaloneDatabaseProvider(context));
                    Log.i("PlayerAPI", "video_cache_ready path=" + dir.getAbsolutePath() + " bytes=" + videoCache.getCacheSpace());
                } catch (Exception e) {
                    videoCacheUnavailable = true;
                    Log.w("PlayerAPI", "Video cache unavailable, using direct network", e);
                }
            }
            return videoCache;
        }
    }
    private static SimpleCache getVideoCacheIfReady(Context context) {
        SimpleCache ready = videoCache;
        if (ready != null) return ready;
        if (!videoCacheUnavailable) warmVideoCacheAsync(context);
        return null;
    }

    private static String shortHash(String input) {
        try {
            byte[] digest = MessageDigest.getInstance("SHA-256").digest((input == null ? "" : input).getBytes(StandardCharsets.UTF_8));
            StringBuilder hex = new StringBuilder(16);
            for (int i = 0; i < 8; i++) hex.append(String.format(Locale.ROOT, "%02x", digest[i] & 255));
            return hex.toString();
        } catch (Exception e) {
            return Integer.toHexString((input == null ? "" : input).hashCode());
        }
    }

    private static String authCacheScope(String origin, Map<String, String> headers) {
        if (headers == null || headers.isEmpty()) return "";
        List<String> names = new ArrayList<>(headers.keySet());
        Collections.sort(names);
        StringBuilder sb = new StringBuilder();
        if (origin != null) sb.append(origin);
        for (String name : names) sb.append('\n').append(name).append('=').append(headers.get(name));
        return shortHash(sb.toString());
    }

    private static boolean isLoopbackHost(String rawUrl) {
        if (rawUrl == null || rawUrl.isEmpty()) return false;
        HttpUrl url = HttpUrl.parse(rawUrl);
        return isLoopbackHost(url);
    }

    private static boolean isLoopbackHost(HttpUrl url) {
        if (url == null) return false;
        String host = url.host();
        return "127.0.0.1".equals(host) || "localhost".equalsIgnoreCase(host) || "::1".equals(host);
    }

    private static final long HIGH_BITRATE_BPS = 25_000_000L;
    private static final long LOCAL_HIGH_BITRATE_BPS = 18_000_000L;
    private static final long MEDIUM_BITRATE_BPS = 10_000_000L;
    private static final int HIGH_BITRATE_TARGET_BYTES = 96 * 1024 * 1024;
    private static final int LOCAL_TARGET_BYTES = 64 * 1024 * 1024;

    private static boolean isLocalNetworkUrl(String rawUrl) {
        if (rawUrl == null || rawUrl.trim().isEmpty()) return false;
        String trimmed = rawUrl.trim();
        if (trimmed.regionMatches(true, 0, "file://", 0, 7)) return true;
        HttpUrl url = HttpUrl.parse(trimmed);
        if (url == null) return false;
        String host = url.host().toLowerCase(Locale.ROOT);
        if ("localhost".equals(host) || "::1".equals(host) || host.endsWith(".local")
                || host.startsWith("127.") || host.startsWith("10.") || host.startsWith("192.168.")) {
            return true;
        }
        if (host.startsWith("172.")) {
            String[] parts = host.split("\\.");
            if (parts.length == 4) {
                try {
                    int second = Integer.parseInt(parts[1]);
                    return second >= 16 && second <= 31;
                } catch (NumberFormatException ignored) {
                    return false;
                }
            }
        }
        return false;
    }

    private static DefaultLoadControl buildLoadControl(Descriptor d) {
        long bw = (d != null && d.videoTrack != null) ? Math.max(0L, d.videoTrack.bandwidth) : 0L;
        boolean isLocal = d != null && ("local".equalsIgnoreCase(d.source) || isLocalNetworkUrl(d.primaryUrl()));
        int minMs;
        int maxMs;
        int playMs;
        int rebufferMs;
        int targetBytes;
        boolean prioritizeTime;
        if (bw >= HIGH_BITRATE_BPS || (isLocal && bw >= LOCAL_HIGH_BITRATE_BPS)) {
            minMs = 8000;
            maxMs = 25000;
            playMs = 1200;
            rebufferMs = 3000;
            targetBytes = HIGH_BITRATE_TARGET_BYTES;
            prioritizeTime = false;
        } else if (isLocal || bw >= MEDIUM_BITRATE_BPS) {
            minMs = 5000;
            maxMs = 18000;
            playMs = 1000;
            rebufferMs = 2500;
            targetBytes = LOCAL_TARGET_BYTES;
            prioritizeTime = false;
        } else {
            minMs = 2500;
            maxMs = 10000;
            playMs = 800;
            rebufferMs = 2000;
            targetBytes = C.LENGTH_UNSET;
            prioritizeTime = true;
        }
        Log.i("PlayerAPI", "buffer_profile bw=" + bw + " local=" + isLocal
            + " minMs=" + minMs + " maxMs=" + maxMs + " targetMB=" + (targetBytes > 0 ? targetBytes / (1024 * 1024) : -1));
        DefaultLoadControl.Builder builder = new DefaultLoadControl.Builder()
            .setBufferDurationsMs(minMs, maxMs, playMs, rebufferMs)
            .setPrioritizeTimeOverSizeThresholds(prioritizeTime);
        if (targetBytes > 0) {
            builder.setTargetBufferBytes(targetBytes);
        }
        return builder.build();
    }

    private static boolean isHttpUri(Uri uri) {
        if (uri == null) return false;
        String scheme = uri.getScheme();
        return "http".equalsIgnoreCase(scheme) || "https".equalsIgnoreCase(scheme);
    }

    private static final class TrackSpec {
        final List<String> urls = new ArrayList<>();
        final Map<String, String> headers = new LinkedHashMap<>();
        String mimeType = "";
        String cacheKey = "";
        boolean bypassCache = true;
        boolean strictOriginHeaders = false;
        String headerScopeOrigin = "";
        long durationMs = 0L;
        long bandwidth = 0L;

        String urlAt(int idx) {
            if (urls.isEmpty()) return "";
            int clamped = Math.max(0, Math.min(idx, urls.size() - 1));
            return urls.get(clamped);
        }
    }

    private static final class SubtitleSpec {
        String uri = "";
        String label = "";
        String language = "";
        String mimeType = "";
        final Map<String, String> headers = new LinkedHashMap<>();
    }

    private static final class Descriptor {
        String contentKey = "";
        String source = "";
        long aid;
        long cid;
        int partPage = 1;
        int avmFileId;
        String mimeType = "";
        boolean seekable = true;
        boolean bypassCache = true;
        boolean isExternalLaunch;
        int deliveryId;
        int authVersion;
        String activeQuality = "";
        TrackSpec videoTrack;
        TrackSpec audioTrack;
        final List<TrackSpec> durlSegments = new ArrayList<>();
        final List<SubtitleSpec> subtitles = new ArrayList<>();

        String primaryUrl() {
            if (videoTrack != null && !videoTrack.urls.isEmpty()) return videoTrack.urls.get(0);
            if (!durlSegments.isEmpty() && !durlSegments.get(0).urls.isEmpty()) return durlSegments.get(0).urls.get(0);
            return "";
        }

        boolean hasAudioTrack() {
            return audioTrack != null && !audioTrack.urls.isEmpty();
        }

        boolean isDurl() {
            return (videoTrack == null || videoTrack.urls.isEmpty()) && !durlSegments.isEmpty();
        }

        String signature() {
            StringBuilder sb = new StringBuilder(256);
            sb.append(contentKey).append('|').append(source).append('|')
              .append(cid).append('|').append(avmFileId).append('|')
              .append(activeQuality).append('|').append(authVersion).append('|')
              .append(deliveryId).append('|').append(primaryUrl()).append('|');
            if (videoTrack != null) sb.append(authCacheScope(videoTrack.headerScopeOrigin, videoTrack.headers));
            sb.append('|');
            if (audioTrack != null && !audioTrack.urls.isEmpty()) {
                sb.append(audioTrack.urls.get(0)).append(':').append(authCacheScope(audioTrack.headerScopeOrigin, audioTrack.headers));
            }
            sb.append('|');
            for (TrackSpec seg : durlSegments) {
                if (!seg.urls.isEmpty()) sb.append(seg.urls.get(0)).append(';');
            }
            sb.append('|');
            for (SubtitleSpec sub : subtitles) {
                sb.append(sub.uri).append(';');
            }
            return shortHash(sb.toString());
        }

        static Descriptor fromLegacy(String url, String content, String headersJson) {
            Descriptor d = new Descriptor();
            d.contentKey = content == null ? "" : content;
            d.seekable = true;
            d.bypassCache = false;
            TrackSpec v = new TrackSpec();
            if (url != null && !url.trim().isEmpty()) v.urls.add(url.trim());
            v.bypassCache = false;
            v.strictOriginHeaders = true;
            v.headers.putAll(parseHeadersJsonObject(headersJson));
            d.videoTrack = v;
            return d;
        }

        static Descriptor fromJson(String descriptorJson) throws Exception {
            JSONObject root = new JSONObject(descriptorJson == null || descriptorJson.trim().isEmpty() ? "{}" : descriptorJson);
            Descriptor d = new Descriptor();
            d.contentKey = root.optString("contentKey", "");
            d.source = root.optString("source", "");
            d.aid = root.optLong("aid", 0L);
            d.cid = root.optLong("cid", 0L);
            d.partPage = root.optInt("partPage", 1);
            d.avmFileId = root.optInt("avmFileId", 0);
            d.mimeType = root.optString("mimeType", "");
            d.seekable = root.optBoolean("seekable", true);
            d.bypassCache = root.optBoolean("bypassCache", true);
            d.isExternalLaunch = root.optBoolean("isExternalLaunch", false);
            d.deliveryId = root.optInt("deliveryId", 0);
            d.authVersion = root.optInt("authVersion", 0);
            d.activeQuality = root.optString("activeQuality", "");

            JSONObject videoObj = root.optJSONObject("videoTrack");
            if (videoObj != null) {
                TrackSpec v = parseTrack(videoObj, d.bypassCache, d.mimeType);
                if (!v.urls.isEmpty()) d.videoTrack = v;
            }
            JSONObject audioObj = root.optJSONObject("audioTrack");
            if (audioObj != null) {
                TrackSpec a = parseTrack(audioObj, d.bypassCache, "");
                if (!a.urls.isEmpty()) d.audioTrack = a;
            }
            JSONArray durlArr = root.optJSONArray("durlSegments");
            if (durlArr != null) {
                for (int i = 0; i < durlArr.length(); i++) {
                    JSONObject segObj = durlArr.optJSONObject(i);
                    if (segObj == null) continue;
                    TrackSpec seg = parseTrack(segObj, d.bypassCache, d.mimeType);
                    if (!seg.urls.isEmpty()) d.durlSegments.add(seg);
                }
            }
            JSONArray subArr = root.optJSONArray("subtitles");
            if (subArr != null) {
                for (int i = 0; i < subArr.length(); i++) {
                    JSONObject subObj = subArr.optJSONObject(i);
                    if (subObj == null) continue;
                    String uri = subObj.optString("uri", "").trim();
                    if (uri.isEmpty()) continue;
                    SubtitleSpec sub = new SubtitleSpec();
                    sub.uri = uri;
                    sub.label = subObj.optString("label", "");
                    sub.language = subObj.optString("language", "");
                    sub.mimeType = subObj.optString("mimeType", "");
                    JSONObject subHeaders = subObj.optJSONObject("headers");
                    if (subHeaders != null) sub.headers.putAll(parseHeadersFromJsonObject(subHeaders));
                    d.subtitles.add(sub);
                }
            }
            return d;
        }

        private static TrackSpec parseTrack(JSONObject obj, boolean defaultBypassCache, String fallbackMime) {
            TrackSpec t = new TrackSpec();
            JSONArray urlsArr = obj.optJSONArray("urls");
            if (urlsArr != null) {
                for (int i = 0; i < urlsArr.length(); i++) {
                    String u = urlsArr.optString(i, "").trim();
                    if (!u.isEmpty()) t.urls.add(u);
                }
            }
            JSONObject headersObj = obj.optJSONObject("headers");
            if (headersObj != null) {
                t.headers.putAll(parseHeadersFromJsonObject(headersObj));
            }
            t.mimeType = obj.optString("mimeType", fallbackMime == null ? "" : fallbackMime);
            t.cacheKey = obj.optString("cacheKey", "");
            t.bypassCache = obj.optBoolean("bypassCache", defaultBypassCache);
            t.strictOriginHeaders = obj.optBoolean("strictOriginHeaders", false);
            t.headerScopeOrigin = obj.optString("headerScopeOrigin", "");
            t.durationMs = obj.optLong("durationMs", 0L);
            t.bandwidth = obj.optLong("bandwidth", 0L);
            return t;
        }
    }

    private static Map<String, String> parseHeadersJsonObject(String jsonStr) {
        if (jsonStr == null || jsonStr.trim().isEmpty()) return Collections.emptyMap();
        try {
            return parseHeadersFromJsonObject(new JSONObject(jsonStr));
        } catch (Exception e) {
            return Collections.emptyMap();
        }
    }

    private static Map<String, String> parseHeadersFromJsonObject(JSONObject json) {
        Map<String, String> raw = new LinkedHashMap<>();
        if (json == null) return raw;
        for (Iterator<String> it = json.keys(); it.hasNext(); ) {
            String name = it.next();
            if (name == null) continue;
            Object val = json.opt(name);
            if (val != null && val != JSONObject.NULL) {
                raw.put(name, String.valueOf(val));
            }
        }
        return ExternalLaunchParser.sanitizeHeaders(raw);
    }

    final Handler main = new Handler(Looper.getMainLooper());
    private final Context context = UnityPlayer.currentActivity.getApplicationContext();
    final VideoOutput output = new VideoOutput(context, this, this);
    private String receiver = "MyVulkanSurfacePlugin";
    Slot active, spare, fading;
    private float playbackVolume = 1f;
    private float playbackSpeed = 1f;
    private boolean wantPlay, flat = true, pano, sendTime = true, sendProgress = true;
    private int routeVersion;

    static final class Slot {
        final VideoOutput.Input input;
        final String url, headers;
        final Descriptor descriptor;
        final String descriptorSignature;
        final boolean adjacent;
        final List<OkHttpClient> clients = new ArrayList<>();
        OkHttpClient client;
        ExoPlayer player;
        boolean ready, firstFlat, firstPano, firstUnityRgb, five, minute, exposedToSwitch, forceCommitted, holdingRendezvous;
        boolean endedSent;
        Boolean lastReportedSeekable;
        String lastCueText = "";
        int videoUrlIndex;
        int audioUrlIndex;
        final int[] durlUrlIndices;
        int failoverAttempts;
        volatile String lastFailedTrackRole;
        volatile int lastFailedHttpCode;
        long initialSeekMs;
        long resumeMs = -1, commitAt, lastAlign;
        int alignAttempts;
        float transition, gain, speed = 1f;
        volatile long[] periodOffsetsUs;
        volatile long[] periodDurationsUs;
        volatile int activePeriodIndex;
        volatile int periodResetEpoch;
        int renderResetEpoch = -1;
        int renderPeriodIndex;
        long lastRenderRawPtsUs = -1L;

        Slot(Descriptor descriptor, String content, String session, String track, long position, int layout, String headers, boolean adjacent) {
            this.descriptor = descriptor;
            this.url = descriptor.primaryUrl();
            this.headers = headers == null ? "{}" : headers;
            this.descriptorSignature = descriptor.signature();
            this.adjacent = adjacent;
            this.durlUrlIndices = new int[descriptor.durlSegments.size()];
            this.initialSeekMs = Math.max(0L, position);
            this.input = new VideoOutput.Input(track, content, session, position, layout);
            if (descriptor.durlSegments.size() > 1) {
                int n = descriptor.durlSegments.size();
                long[] offs = new long[n];
                long[] durs = new long[n];
                long accUs = 0L;
                for (int i = 0; i < n; i++) {
                    offs[i] = accUs;
                    long segMs = Math.max(0L, descriptor.durlSegments.get(i).durationMs);
                    long segUs = segMs > 0L ? segMs * 1000L : C.TIME_UNSET;
                    durs[i] = segUs;
                    if (segUs > 0L) accUs += segUs;
                }
                this.periodOffsetsUs = offs;
                this.periodDurationsUs = durs;
            }
        }

        synchronized long toWindowPtsUs(long rawPtsUs) {
            long[] offs = this.periodOffsetsUs;
            if (offs == null || offs.length <= 1) return rawPtsUs;
            int epoch = this.periodResetEpoch;
            if (epoch != renderResetEpoch) {
                renderResetEpoch = epoch;
                renderPeriodIndex = Math.max(0, Math.min(this.activePeriodIndex, offs.length - 1));
                lastRenderRawPtsUs = -1L;
            } else {
                int mainIdx = Math.max(0, Math.min(this.activePeriodIndex, offs.length - 1));
                if (mainIdx > renderPeriodIndex) {
                    renderPeriodIndex = mainIdx;
                } else if (renderPeriodIndex + 1 < offs.length && lastRenderRawPtsUs > 1_000_000L && rawPtsUs + 1_000_000L < lastRenderRawPtsUs) {
                    long[] durs = this.periodDurationsUs;
                    long curDur = (durs != null && renderPeriodIndex < durs.length) ? durs[renderPeriodIndex] : C.TIME_UNSET;
                    if (curDur == C.TIME_UNSET || lastRenderRawPtsUs >= curDur - 1_500_000L) {
                        renderPeriodIndex++;
                    }
                }
            }
            lastRenderRawPtsUs = rawPtsUs;
            return rawPtsUs + offs[renderPeriodIndex];
        }

        void recordTrackFailure(String role, int httpCode) {
            if (role == null || role.isEmpty()) return;
            this.lastFailedTrackRole = role;
            this.lastFailedHttpCode = httpCode;
        }

        void clearTrackFailure() {
            this.lastFailedTrackRole = null;
            this.lastFailedHttpCode = 0;
        }
    }

    public void InitializePlayer(String objectName) {
        warmVideoCacheAsync(context);
        main.post(() -> receiver = objectName);
    }
    private void send(Slot s, String method, String value) {
        if (s != null && (s == active || s == spare)) {
            String safeVal = value == null ? "" : value.replace('\u001f', ' ');
            UnityPlayer.UnitySendMessage(receiver, method, s.input.tag(safeVal));
        }
    }
    private Slot find(VideoOutput.Input i) {
        return active != null && active.input == i ? active : spare != null && spare.input == i ? spare : null;
    }
    private void cancelSlotCalls(Slot slot) {
        if (slot == null) return;
        for (OkHttpClient c : slot.clients) {
            if (c == null) continue;
            for (Call call : c.dispatcher().queuedCalls())
                if (call.request().tag(Slot.class) == slot) call.cancel();
            for (Call call : c.dispatcher().runningCalls())
                if (call.request().tag(Slot.class) == slot) call.cancel();
        }
        slot.clients.clear();
        slot.client = null;
    }
    private void release(Slot slot) {
        if (slot == null) return;
        slot.input.live = false;
        cancelSlotCalls(slot);
        if (slot.player != null) { slot.player.release(); slot.player = null; }
        output.close(slot.input);
    }
    private void clearSpare() { main.removeCallbacks(syncTick); Slot old = spare; spare = null; release(old); }
    private static float clampSpeed(float speed) {
        return Float.isFinite(speed) ? Math.max(0.25f, Math.min(3.0f, speed)) : 1f;
    }
    private void setSpeed(Slot slot, float speed) {
        if (slot == null || slot.player == null) return;
        float clamped = clampSpeed(speed);
        if (slot == active) SpatialAudio.setSyncSpeed(clamped);
        if (Math.abs(slot.speed - clamped) < 0.005f) return;
        slot.speed = clamped;
        slot.player.setPlaybackParameters(new PlaybackParameters(clamped));
    }
    public void SetPlaybackSpeed(float speed) {
        float clamped = clampSpeed(speed);
        SpatialAudio.setSyncSpeed(clamped);
        main.post(() -> {
            playbackSpeed = clamped;
            if (active != null) setSpeed(active, playbackSpeed);
            if (fading != null) setSpeed(fading, playbackSpeed);
            if (spare != null && spare.exposedToSwitch) syncSpare();
        });
    }
    private void setGain(Slot slot, float gain) {
        if (slot == null) return;
        slot.gain = gain;
        if (slot.player != null) slot.player.setVolume(playbackVolume * gain);
    }
    public void SetPlaybackVolume(float value) {
        main.post(() -> {
            playbackVolume = Math.max(0f, Math.min(1f, value));
            if (active != null) setGain(active, active.gain);
            if (fading != null) setGain(fading, fading.gain);
        });
    }
    private void clearFading() {
        Slot old = fading; fading = null; release(old);
        if (old != null) setGain(active, 1f);
    }
    private void clearActive() {
        main.removeCallbacks(clock); main.removeCallbacks(syncTick); clearFading(); clearSubmitted();
        Slot old = active; active = null; release(old);
    }
    public void BeginSelection(String content) {
        main.post(() -> {
            clearActive();
            if (spare != null && (!spare.adjacent || !spare.input.content.equals(content))) clearSpare();
        });
    }
    private Runnable createStopTask() {
        return () -> {
            wantPlay = false; clearActive(); clearSpare(); pano = false; flat = true; routeVersion++;
            output.setOnDevice3D(false, true, 0f, NativeDepthPipeline.DEFAULT_CONVERGENCE);
            output.modes(false, true); output.bind(null, true);
        };
    }
    public void StopSession() {
        Runnable stop = createStopTask();
        if (Looper.myLooper() == main.getLooper()) { stop.run(); return; }
        main.post(stop);
    }
    private void stopSessionSync() {
        Runnable stop = createStopTask();
        if (Looper.myLooper() == main.getLooper()) { stop.run(); return; }
        CountDownLatch stopped = new CountDownLatch(1);
        main.post(() -> { try { stop.run(); } finally { stopped.countDown(); } });
        try { stopped.await(); } catch (InterruptedException e) { Thread.currentThread().interrupt(); throw new IllegalStateException(e); }
    }
    public void Dispose() { disposed = true; stopSessionSync(); output.dispose(); }

    public void PlayItem(String url, String content, String session, String track, String headers, int layout) {
        PlayItemAt(url, content, session, track, headers, layout, 0L);
    }
    public void PlayItemAt(String url, String content, String session, String track, String headers, int layout, long startMs) {
        Descriptor descriptor = Descriptor.fromLegacy(url, content, headers);
        startSlot(descriptor, content, session, track, headers, layout, startMs);
    }

    /** Structured JSON descriptor playback entrypoint with explicit session/track/layout tracking. */
    public void PlayDescriptorAt(String descriptorJson, String content, String session, String track, int layout, long startMs) {
        Descriptor descriptor;
        try {
            descriptor = Descriptor.fromJson(descriptorJson);
        } catch (Exception e) {
            Log.e("PlayerAPI", "Invalid descriptor JSON", e);
            main.post(() -> {
                clearActive();
                clearSpare();
                Slot temp = new Slot(Descriptor.fromLegacy("", content, "{}"), content, session, track, 0L, layout, "{}", false);
                active = temp;
                failSlot(temp, "InvalidDescriptor");
                active = null;
            });
            return;
        }
        startSlot(descriptor, content, session, track, "{}", layout, startMs);
    }

    private void startSlot(Descriptor descriptor, String content, String session, String track, String headers, int layout, long startMs) {
        long clampedStart = Math.max(0L, startMs);
        String sig = descriptor.signature();
        main.post(() -> {
            clearActive(); wantPlay = true; sendProgress = sendTime = true;
            if (clampedStart == 0L && spare != null && spare.ready && spare.adjacent
                    && spare.player != null
                    && spare.descriptorSignature.equals(sig)
                    && spare.input.track.equals(track)
                    && spare.input.content.equals(content)
                    && spare.input.session.equals(session)) {
                active = spare; spare = null; active.input.layout = layout;
                output.promoteAdjacent(active.input); setGain(active, 1f); setSpeed(active, playbackSpeed);
                if (active.player != null) {
                    active.player.play();
                    output.setPlaying(active.player.isPlaying());
                    reportSize(active);
                    reportSeekableIfKnown(active);
                    reportTextTrackAvailability(active, active.player.getCurrentTracks());
                }
            } else {
                clearSpare();
                active = new Slot(descriptor, content, session, track, clampedStart, layout, headers, false);
                output.open(active.input, true);
            }
            Log.i("PlayerAPI", "playback_request content_id=" + content
                + " start_ms=" + clampedStart
                + " dual=" + descriptor.hasAudioTrack()
                + " durl=" + descriptor.durlSegments.size()
                + " subs=" + descriptor.subtitles.size());
            main.post(clock);
        });
    }

    public void PrepareSecondaryTrack(String url, String content, String session, String track, long at, int layout, String headers, boolean adjacent) {
        Descriptor descriptor = Descriptor.fromLegacy(url, content, headers);
        prepareSpareSlot(descriptor, content, session, track, at, layout, headers, adjacent);
    }

    /** Structured JSON descriptor secondary/prewarm entrypoint with full tracking. */
    public void PrepareSecondaryDescriptor(String descriptorJson, String content, String session, String track, long at, int layout, boolean adjacent) {
        Descriptor descriptor;
        try {
            descriptor = Descriptor.fromJson(descriptorJson);
        } catch (Exception e) {
            Log.e("PlayerAPI", "Invalid secondary descriptor JSON", e);
            return;
        }
        prepareSpareSlot(descriptor, content, session, track, at, layout, "{}", adjacent);
    }

    private void prepareSpareSlot(Descriptor descriptor, String content, String session, String track, long at, int layout, String headers, boolean adjacent) {
        long clampedAt = Math.max(0L, at);
        main.post(() -> {
            if (active == null || (!adjacent && (!active.input.content.equals(content) || !active.input.session.equals(session)))) return;
            clearSpare(); clearFading();
            spare = new Slot(descriptor, content, session, track, clampedAt, layout, headers, adjacent);
            output.open(spare.input, false);
        });
    }

    public void CancelSecondaryTrack() {
        main.post(() -> {
            if (spare != null && spare.exposedToSwitch) output.cancelCommit(spare.input, "switch_cancelled");
            else if (spare != null) failSlot(spare, "switch_cancelled");
        });
    }
    public void CommitTrackSwitch(String track, float duration) {
        main.post(() -> {
            if (spare == null || !spare.ready || spare.adjacent || !spare.input.track.equals(track) || active == null) return;
            spare.transition = duration; spare.commitAt = SystemClock.uptimeMillis(); spare.exposedToSwitch = true;
            spare.alignAttempts = 0; spare.forceCommitted = false; spare.holdingRendezvous = false;
            syncSpare();
            output.commit(spare.input, duration);
            main.removeCallbacks(syncTick);
            main.postDelayed(syncTick, 40);
        });
    }
    private long slotPosMs(Slot s) {
        if (s == null) return -1;
        long f = s.input.frameMs;
        if (f >= 0) return f;
        return s.player != null ? s.player.getCurrentPosition() : -1;
    }
    private void syncSpare() {
        if (active == null || spare == null || !spare.exposedToSwitch || active.player == null || spare.player == null) return;
        long now = SystemClock.uptimeMillis();
        long aMs = slotPosMs(active);
        long sMs = slotPosMs(spare);
        if (aMs < 0 || sMs < 0) return;
        long diff = sMs - aMs;
        if (!wantPlay) {
            spare.holdingRendezvous = false;
            setSpeed(spare, playbackSpeed);
            spare.player.setPlayWhenReady(false);
            if (Math.abs(diff) > 45 && spare.alignAttempts < 3 && now - spare.lastAlign > 350) {
                spare.alignAttempts++;
                spare.player.seekTo(aMs);
                spare.lastAlign = now;
            }
            return;
        }
        int spareState = spare.player.getPlaybackState();
        if (spare.holdingRendezvous) {
            if (diff > 80 && diff <= 1800) {
                setSpeed(spare, playbackSpeed);
                spare.player.setPlayWhenReady(false);
                return;
            }
            if (diff >= -70 && diff <= 80) {
                spare.holdingRendezvous = false;
                setSpeed(spare, playbackSpeed);
                spare.player.setPlayWhenReady(true);
                return;
            }
            spare.holdingRendezvous = false;
        }
        if ((diff < -350 || diff > 1400) && spareState == Player.STATE_READY && spare.alignAttempts < 3 && now - spare.lastAlign > 450) {
            spare.alignAttempts++;
            spare.lastAlign = now;
            spare.holdingRendezvous = true;
            setSpeed(spare, playbackSpeed);
            spare.player.setPlayWhenReady(false);
            spare.player.seekTo(aMs + 500);
            return;
        }
        if (diff > 260 && diff <= 1400 && !spare.player.getPlayWhenReady()) {
            spare.holdingRendezvous = true;
            setSpeed(spare, playbackSpeed);
            return;
        }
        spare.player.setPlayWhenReady(true);
        if (Math.abs(diff) <= 30) setSpeed(spare, playbackSpeed);
        else if (diff > 30) setSpeed(spare, clampSpeed(playbackSpeed * (diff > 160 ? 0.85f : 0.93f)));
        else setSpeed(spare, clampSpeed(playbackSpeed * (diff < -160 ? 1.18f : 1.08f)));
    }
    private final Runnable syncTick = new Runnable() {
        public void run() {
            if (spare == null || !spare.exposedToSwitch) return;
            syncSpare();
            main.postDelayed(this, 40);
        }
    };

    /**
     * Builds a track-scoped DataSource.Factory with per-hop OkHttp header enforcement,
     * Host/Range stripping, strict origin gating for auth headers, DefaultDataSource
     * (preserving content:// and file:// direct streaming), and per-DataSpec cache isolation.
     */
    private DataSource.Factory buildTrackDataSourceFactory(
            Slot s,
            String trackRole,
            String activeUrl,
            Map<String, String> rawHeaders,
            boolean bypassCache,
            boolean strictOriginHeaders,
            String headerScopeOrigin,
            String explicitCacheKey) {
        final Map<String, String> sanitized = ExternalLaunchParser.sanitizeHeaders(rawHeaders);
        final boolean effectiveStrict = strictOriginHeaders || ExternalLaunchParser.containsSensitiveAuthHeader(sanitized);
        final String allowedOrigin = (headerScopeOrigin != null && !headerScopeOrigin.trim().isEmpty())
            ? ExternalLaunchParser.extractOrigin(headerScopeOrigin)
            : ExternalLaunchParser.extractOrigin(activeUrl);

        OkHttpClient.Builder clientBuilder = SHARED_HTTP.newBuilder()
            .addNetworkInterceptor(chain -> {
                Request request = chain.request();
                String targetUrl = request.url().toString();
                Request.Builder next = request.newBuilder();
                for (String name : sanitized.keySet()) {
                    next.removeHeader(name);
                }
                for (Map.Entry<String, String> entry : sanitized.entrySet()) {
                    String name = entry.getKey();
                    if (ExternalLaunchParser.isHeaderAllowedForTarget(name, effectiveStrict, allowedOrigin, targetUrl)) {
                        next.header(name, entry.getValue());
                    }
                }
                return chain.proceed(next.build());
            });
        if (trackRole != null && !trackRole.isEmpty()) {
            clientBuilder.addInterceptor(chain -> {
                try {
                    Response response = chain.proceed(chain.request());
                    int code = response.code();
                    if (code >= 400) {
                        s.recordTrackFailure(trackRole, code);
                    }
                    return response;
                } catch (IOException ioEx) {
                    if (!chain.call().isCanceled()) {
                        s.recordTrackFailure(trackRole, 0);
                    }
                    throw ioEx;
                }
            });
        }
        OkHttpClient trackClient = clientBuilder.build();
        s.clients.add(trackClient);
        if (s.client == null) s.client = trackClient;

        Call.Factory taggedFactory = request ->
            trackClient.newCall(request.newBuilder().tag(Slot.class, s).build());
        DefaultDataSource.Factory upstream = new DefaultDataSource.Factory(context, new OkHttpDataSource.Factory(taggedFactory));

        HttpUrl parsed = activeUrl == null ? null : HttpUrl.parse(activeUrl);
        if (bypassCache || parsed == null || isLoopbackHost(parsed)) {
            return upstream;
        }
        // Non-blocking read on Main Looper: if SimpleCache is still warming on ABPlayerCacheWarm,
        // start playback immediately over direct network rather than stalling UI / frame submission.
        SimpleCache cache = getVideoCacheIfReady(context);
        if (cache == null) return upstream;

        final String authScope = authCacheScope(allowedOrigin, sanitized);
        final String pinnedKey = explicitCacheKey == null ? "" : explicitCacheKey.trim();
        CacheDataSource.Factory cachedFactory = new CacheDataSource.Factory()
            .setCache(cache)
            .setUpstreamDataSourceFactory(upstream)
            .setCacheKeyFactory(spec -> {
                String specId = spec.key != null ? spec.key : (spec.uri != null ? spec.uri.toString() : "");
                String base;
                if (!pinnedKey.isEmpty()) {
                    base = (spec.uri != null && spec.uri.toString().equals(activeUrl))
                        ? pinnedKey
                        : pinnedKey + "|" + specId;
                } else {
                    base = specId;
                }
                return authScope.isEmpty() ? base : base + "#auth=" + authScope;
            })
            .setFlags(CacheDataSource.FLAG_IGNORE_CACHE_ON_ERROR);

        return () -> new DataSource() {
            private final List<TransferListener> listeners = new ArrayList<>(2);
            private DataSource direct;
            private DataSource cached;
            private DataSource current;

            private DataSource getOrCreate(boolean bypass) {
                DataSource ds = bypass ? direct : cached;
                if (ds == null) {
                    ds = bypass ? upstream.createDataSource() : cachedFactory.createDataSource();
                    for (int i = 0; i < listeners.size(); i++) {
                        ds.addTransferListener(listeners.get(i));
                    }
                    if (bypass) direct = ds;
                    else cached = ds;
                }
                return ds;
            }

            @Override public void addTransferListener(TransferListener l) {
                if (l == null || listeners.contains(l)) return;
                listeners.add(l);
                if (direct != null) direct.addTransferListener(l);
                if (cached != null) cached.addTransferListener(l);
            }
            @Override public long open(DataSpec spec) throws IOException {
                boolean bypass = spec == null || spec.uri == null || !isHttpUri(spec.uri);
                if (!bypass) {
                    String specUrl = spec.uri.toString();
                    if (isLoopbackHost(specUrl)) {
                        bypass = true;
                    } else {
                        String path = spec.uri.getPath();
                        String lower = path == null ? "" : path.toLowerCase(Locale.ROOT);
                        bypass = lower.endsWith(".m3u8") || lower.endsWith(".mpd");
                    }
                }
                current = getOrCreate(bypass);
                return current.open(spec);
            }
            @Override public int read(byte[] buffer, int offset, int length) throws IOException {
                return current.read(buffer, offset, length);
            }
            @Override public Uri getUri() { return current == null ? null : current.getUri(); }
            @Override public Map<String, List<String>> getResponseHeaders() {
                return current == null ? Collections.emptyMap() : current.getResponseHeaders();
            }
            @Override public void close() throws IOException {
                if (current != null) {
                    try { current.close(); } finally { current = null; }
                }
            }
        };
    }

    private static String normalizePlayableMimeType(String mimeType) {
        String trimmed = mimeType == null ? "" : mimeType.trim();
        int semi = trimmed.indexOf(';');
        if (semi >= 0) trimmed = trimmed.substring(0, semi).trim();
        String lower = trimmed.toLowerCase(Locale.ROOT);
        if (lower.equals("application/vnd.apple.mpegurl")
                || lower.equals("application/x-mpegurl")
                || lower.equals("audio/mpegurl")
                || lower.equals("audio/x-mpegurl")
                || lower.equals("application/mpegurl")) {
            return MimeTypes.APPLICATION_M3U8;
        }
        if (lower.equals("application/dash+xml")) {
            return MimeTypes.APPLICATION_MPD;
        }
        // Only apply concrete container/manifest MIME hints; ignore wildcards and generic octet-stream.
        if (trimmed.isEmpty() || trimmed.endsWith("/*") || lower.equals("application/octet-stream")) {
            return "";
        }
        return trimmed;
    }

    private static MediaItem buildMediaItem(String url, String mimeType) {
        MediaItem.Builder b = new MediaItem.Builder().setUri(Uri.parse(url));
        String normalized = normalizePlayableMimeType(mimeType);
        if (!normalized.isEmpty()) {
            b.setMimeType(normalized);
        }
        return b.build();
    }

    private boolean isPrivateAppFile(Uri uri) {
        if (uri == null || !"file".equalsIgnoreCase(uri.getScheme())) return false;
        String rawPath = uri.getPath();
        if (ExternalLaunchParser.isRestrictedLocalFilePath(rawPath)) return true;
        try {
            String canonical = new File(rawPath).getCanonicalPath();
            if (ExternalLaunchParser.isRestrictedLocalFilePath(canonical)) return true;
            String dataDir = context.getApplicationInfo().dataDir;
            if (dataDir != null && !dataDir.isEmpty()) {
                String canonicalData = new File(dataDir).getCanonicalPath();
                if (canonical.equals(canonicalData) || canonical.startsWith(canonicalData + File.separator)) {
                    return true;
                }
            }
        } catch (Exception e) {
            return true;
        }
        return false;
    }

    private void requireSafePlayableUri(String rawUrl) {
        if (rawUrl == null || rawUrl.trim().isEmpty()) {
            throw new IllegalArgumentException("Empty media URL");
        }
        Uri uri = Uri.parse(rawUrl.trim());
        String scheme = uri.getScheme();
        if (scheme == null || scheme.isEmpty()) {
            throw new IllegalArgumentException("Missing URI scheme");
        }
        if ("file".equalsIgnoreCase(scheme) && isPrivateAppFile(uri)) {
            throw new SecurityException("Blocked private file URI");
        }
    }

    private static void syncSlotPeriodMapping(Slot s, boolean resetEpoch) {
        if (s == null || s.player == null) return;
        Timeline tl = s.player.getCurrentTimeline();
        if (tl != null && !tl.isEmpty()) {
            int pCount = tl.getPeriodCount();
            if (pCount > 1) {
                long[] offs = new long[pCount];
                long[] durs = new long[pCount];
                Timeline.Period p = new Timeline.Period();
                for (int i = 0; i < pCount; i++) {
                    tl.getPeriod(i, p, false);
                    offs[i] = Math.max(0L, p.getPositionInWindowUs());
                    durs[i] = p.durationUs > 0 ? p.durationUs : C.TIME_UNSET;
                }
                s.periodOffsetsUs = offs;
                s.periodDurationsUs = durs;
            } else {
                s.periodOffsetsUs = null;
                s.periodDurationsUs = null;
            }
            s.activePeriodIndex = Math.max(0, s.player.getCurrentPeriodIndex());
        }
        if (resetEpoch) s.periodResetEpoch++;
    }

    private boolean isSubtitleUriReadable(Uri uri) {
        if (uri == null) return false;
        String scheme = uri.getScheme();
        if (scheme == null || scheme.isEmpty()) return false;
        if ("http".equalsIgnoreCase(scheme) || "https".equalsIgnoreCase(scheme)) {
            String host = uri.getHost();
            return host != null && !host.isEmpty();
        }
        if ("file".equalsIgnoreCase(scheme)) {
            String path = uri.getPath();
            return path != null && !path.isEmpty() && !isPrivateAppFile(uri);
        }
        if ("content".equalsIgnoreCase(scheme)) {
            String authority = uri.getAuthority();
            return authority != null && !authority.isEmpty();
        }
        return false;
    }

    private String resolveSubtitleMimeType(SubtitleSpec sub, Uri uri) {
        String mime = sub.mimeType == null ? "" : sub.mimeType.trim();
        if (mime.isEmpty()) mime = ExternalLaunchParser.inferSubtitleMimeType(sub.uri);
        if (mime.isEmpty() && sub.label != null && !sub.label.isEmpty()) {
            mime = ExternalLaunchParser.inferSubtitleMimeType(sub.label);
        }
        if (mime.isEmpty() && uri != null && "content".equalsIgnoreCase(uri.getScheme())) {
            try {
                String resolved = context.getContentResolver().getType(uri);
                if (resolved != null) {
                    String lower = resolved.toLowerCase(Locale.ROOT);
                    if (lower.contains("vtt")) mime = MimeTypes.TEXT_VTT;
                    else if (lower.contains("subrip") || lower.contains("srt")) mime = MimeTypes.APPLICATION_SUBRIP;
                    else if (lower.contains("ssa") || lower.contains("ass")) mime = MimeTypes.TEXT_SSA;
                    else if (lower.contains("ttml") || lower.contains("xml")) mime = MimeTypes.APPLICATION_TTML;
                }
            } catch (RuntimeException ignored) { }
        }
        return mime.isEmpty() ? MimeTypes.APPLICATION_SUBRIP : mime;
    }

    private MediaSource buildSlotMediaSource(Slot s) throws Exception {
        cancelSlotCalls(s);
        s.clearTrackFailure();
        Descriptor d = s.descriptor;
        MediaSource mainSource;

        if (d.isDurl()) {
            List<MediaSource> segSources = new ArrayList<>(d.durlSegments.size());
            List<Long> segDurations = new ArrayList<>(d.durlSegments.size());
            for (int i = 0; i < d.durlSegments.size(); i++) {
                TrackSpec seg = d.durlSegments.get(i);
                int idx = i < s.durlUrlIndices.length ? s.durlUrlIndices[i] : 0;
                String segUrl = seg.urlAt(idx);
                if (segUrl.isEmpty()) continue;
                requireSafePlayableUri(segUrl);
                DataSource.Factory segFactory = buildTrackDataSourceFactory(
                    s, "durl:" + i, segUrl, seg.headers,
                    d.bypassCache || seg.bypassCache,
                    seg.strictOriginHeaders, seg.headerScopeOrigin, seg.cacheKey);
                MediaSource segSource = new DefaultMediaSourceFactory(segFactory)
                    .setLoadErrorHandlingPolicy(FAST_FAILOVER_POLICY)
                    .createMediaSource(buildMediaItem(segUrl, seg.mimeType));
                segSources.add(segSource);
                segDurations.add(seg.durationMs);
            }
            if (segSources.isEmpty()) throw new IllegalArgumentException("No playable durl segment URLs");
            if (segSources.size() == 1) {
                mainSource = segSources.get(0);
            } else {
                ConcatenatingMediaSource2.Builder concat = new ConcatenatingMediaSource2.Builder();
                for (int i = 0; i < segSources.size(); i++) {
                    long durMs = segDurations.get(i);
                    concat.add(segSources.get(i), durMs > 0L ? durMs : 1000L);
                }
                mainSource = concat.build();
            }
        } else {
            if (d.videoTrack == null || d.videoTrack.urls.isEmpty()) {
                throw new IllegalArgumentException("No playable video URL");
            }
            String videoUrl = d.videoTrack.urlAt(s.videoUrlIndex);
            requireSafePlayableUri(videoUrl);
            DataSource.Factory videoFactory = buildTrackDataSourceFactory(
                s, "video", videoUrl, d.videoTrack.headers,
                d.bypassCache || d.videoTrack.bypassCache,
                d.videoTrack.strictOriginHeaders, d.videoTrack.headerScopeOrigin, d.videoTrack.cacheKey);
            MediaSource videoSource = new DefaultMediaSourceFactory(videoFactory)
                .setLoadErrorHandlingPolicy(FAST_FAILOVER_POLICY)
                .createMediaSource(buildMediaItem(videoUrl, d.videoTrack.mimeType));

            if (d.hasAudioTrack()) {
                String audioUrl = d.audioTrack.urlAt(s.audioUrlIndex);
                requireSafePlayableUri(audioUrl);
                DataSource.Factory audioFactory = buildTrackDataSourceFactory(
                    s, "audio", audioUrl, d.audioTrack.headers,
                    d.bypassCache || d.audioTrack.bypassCache,
                    d.audioTrack.strictOriginHeaders, d.audioTrack.headerScopeOrigin, d.audioTrack.cacheKey);
                MediaSource audioSource = new DefaultMediaSourceFactory(audioFactory)
                    .setLoadErrorHandlingPolicy(FAST_FAILOVER_POLICY)
                    .createMediaSource(buildMediaItem(audioUrl, d.audioTrack.mimeType));

                // Strip any embedded audio from the primary file so explicit dual-track audio never doubles up.
                Set<Integer> allowedVideoTypes = new HashSet<>();
                allowedVideoTypes.add(C.TRACK_TYPE_VIDEO);
                allowedVideoTypes.add(C.TRACK_TYPE_TEXT);
                MediaSource videoOnly = new FilteringMediaSource(videoSource, allowedVideoTypes);
                MediaSource audioOnly = new FilteringMediaSource(audioSource, C.TRACK_TYPE_AUDIO);

                mainSource = new MergingMediaSource(
                    /* adjustPeriodTimeOffsets= */ true,
                    /* clipDurations= */ true,
                    videoOnly,
                    audioOnly);
            } else {
                mainSource = videoSource;
            }
        }

        // Attach readable external sidecar subtitles (never failing video playback on permission/IO error).
        if (!d.subtitles.isEmpty() && d.durlSegments.size() <= 1) {
            List<MediaSource> subSources = new ArrayList<>();
            for (SubtitleSpec sub : d.subtitles) {
                if (sub == null || sub.uri == null || sub.uri.isEmpty()) continue;
                try {
                    Uri subUri = Uri.parse(sub.uri);
                    if (!isSubtitleUriReadable(subUri)) continue;
                    String subMime = resolveSubtitleMimeType(sub, subUri);
                    boolean inheritedVideoHeaders = sub.headers.isEmpty() && d.videoTrack != null;
                    Map<String, String> subHeaders = inheritedVideoHeaders
                        ? d.videoTrack.headers : sub.headers;
                    String subScopeOrigin = inheritedVideoHeaders
                        ? (!d.videoTrack.headerScopeOrigin.isEmpty()
                            ? d.videoTrack.headerScopeOrigin
                            : d.videoTrack.urlAt(s.videoUrlIndex))
                        : sub.uri;
                    DataSource.Factory subFactory = buildTrackDataSourceFactory(
                        s, null, sub.uri, subHeaders,
                        /* bypassCache= */ true,
                        /* strictOriginHeaders= */ true,
                        subScopeOrigin, "");
                    MediaItem.SubtitleConfiguration.Builder cfg = new MediaItem.SubtitleConfiguration.Builder(subUri)
                        .setMimeType(subMime)
                        .setSelectionFlags(subSources.isEmpty() ? C.SELECTION_FLAG_DEFAULT : 0);
                    if (sub.language != null && !sub.language.isEmpty()) cfg.setLanguage(sub.language);
                    if (sub.label != null && !sub.label.isEmpty()) cfg.setLabel(sub.label);
                    MediaSource subSource = new SingleSampleMediaSource.Factory(subFactory)
                        .setTreatLoadErrorsAsEndOfStream(true)
                        .createMediaSource(cfg.build(), C.TIME_UNSET);
                    subSources.add(subSource);
                } catch (Exception subEx) {
                    Log.w("PlayerAPI", "Skipping external subtitle due to error: " + subEx.getClass().getSimpleName());
                }
            }
            if (!subSources.isEmpty()) {
                MediaSource[] mergedAll = new MediaSource[1 + subSources.size()];
                mergedAll[0] = mainSource;
                for (int i = 0; i < subSources.size(); i++) mergedAll[i + 1] = subSources.get(i);
                mainSource = new MergingMediaSource(
                    /* adjustPeriodTimeOffsets= */ false,
                    /* clipDurations= */ false,
                    mergedAll);
            }
        }

        return mainSource;
    }

    private static String formatPlaybackErrorReason(Slot s, PlaybackException e) {
        if (e == null) return "UNKNOWN";
        int httpCode = 0;
        for (Throwable t = e; t != null; t = t.getCause()) {
            if (t instanceof HttpDataSource.InvalidResponseCodeException) {
                httpCode = ((HttpDataSource.InvalidResponseCodeException) t).responseCode;
                break;
            }
        }
        if (httpCode <= 0 && s != null && s.lastFailedHttpCode >= 400
                && e.errorCode >= PlaybackException.ERROR_CODE_IO_UNSPECIFIED && e.errorCode < 3000) {
            httpCode = s.lastFailedHttpCode;
        }
        String name = e.getErrorCodeName();
        return httpCode >= 400 ? ("HTTP_" + httpCode + ":" + name) : name;
    }

    private boolean tryBackupUrlFailover(Slot s, PlaybackException error) {
        if (s == null || s.player == null || s.failoverAttempts >= MAX_FAILOVER_ATTEMPTS) return false;
        Descriptor d = s.descriptor;
        if (d == null) return false;

        boolean ioOrHttp = false;
        String failedUrl = null;
        for (Throwable t = error; t != null; t = t.getCause()) {
            if (t instanceof HttpDataSource.HttpDataSourceException) {
                ioOrHttp = true;
                HttpDataSource.HttpDataSourceException httpEx = (HttpDataSource.HttpDataSourceException) t;
                if (httpEx.dataSpec != null && httpEx.dataSpec.uri != null) {
                    failedUrl = httpEx.dataSpec.uri.toString();
                }
                break;
            }
            if (t instanceof IOException) {
                ioOrHttp = true;
            }
        }
        int code = error.errorCode;
        if (!ioOrHttp && code >= PlaybackException.ERROR_CODE_IO_UNSPECIFIED && code < 3000) {
            ioOrHttp = true;
        }
        if (!ioOrHttp) return false;

        String failedRole = null;
        if (failedUrl != null) {
            if (d.isDurl()) {
                for (int i = 0; i < d.durlSegments.size(); i++) {
                    int idx = i < s.durlUrlIndices.length ? s.durlUrlIndices[i] : 0;
                    if (failedUrl.equals(d.durlSegments.get(i).urlAt(idx))) {
                        failedRole = "durl:" + i;
                        break;
                    }
                }
            } else {
                if (d.audioTrack != null && failedUrl.equals(d.audioTrack.urlAt(s.audioUrlIndex))) {
                    failedRole = "audio";
                } else if (d.videoTrack != null && failedUrl.equals(d.videoTrack.urlAt(s.videoUrlIndex))) {
                    failedRole = "video";
                }
            }
        }
        if (failedRole == null) {
            failedRole = s.lastFailedTrackRole;
        }

        boolean advanced = false;
        if (d.isDurl()) {
            if (failedRole != null && failedRole.startsWith("durl:")) {
                int segIndex = -1;
                try {
                    segIndex = Integer.parseInt(failedRole.substring(5));
                } catch (NumberFormatException ignored) { }
                if (segIndex >= 0 && segIndex < d.durlSegments.size() && segIndex < s.durlUrlIndices.length) {
                    TrackSpec seg = d.durlSegments.get(segIndex);
                    if (s.durlUrlIndices[segIndex] + 1 < seg.urls.size()) {
                        s.durlUrlIndices[segIndex]++;
                        advanced = true;
                    } else {
                        return false;
                    }
                } else {
                    return false;
                }
            } else {
                for (int i = 0; i < d.durlSegments.size(); i++) {
                    TrackSpec seg = d.durlSegments.get(i);
                    if (i < s.durlUrlIndices.length && s.durlUrlIndices[i] + 1 < seg.urls.size()) {
                        s.durlUrlIndices[i]++;
                        advanced = true;
                        break;
                    }
                }
            }
        } else {
            if ("audio".equals(failedRole)) {
                if (d.audioTrack != null && s.audioUrlIndex + 1 < d.audioTrack.urls.size()) {
                    s.audioUrlIndex++;
                    advanced = true;
                } else {
                    return false;
                }
            } else if ("video".equals(failedRole)) {
                if (d.videoTrack != null && s.videoUrlIndex + 1 < d.videoTrack.urls.size()) {
                    s.videoUrlIndex++;
                    advanced = true;
                } else {
                    return false;
                }
            } else if (d.videoTrack != null && s.videoUrlIndex + 1 < d.videoTrack.urls.size()) {
                s.videoUrlIndex++;
                advanced = true;
            } else if (d.audioTrack != null && s.audioUrlIndex + 1 < d.audioTrack.urls.size()) {
                s.audioUrlIndex++;
                advanced = true;
            }
        }
        if (!advanced) return false;

        s.failoverAttempts++;
        s.endedSent = false;
        long resumeAt = Math.max(0L, s.player.getCurrentPosition() > 0 ? s.player.getCurrentPosition() : s.initialSeekMs);
        try {
            MediaSource nextSource = buildSlotMediaSource(s);
            Log.w("PlayerAPI", "backup_url_failover attempt=" + s.failoverAttempts
                + " role=" + failedRole
                + " videoIdx=" + s.videoUrlIndex + " audioIdx=" + s.audioUrlIndex
                + " err=" + error.getErrorCodeName());
            s.player.setMediaSource(nextSource, resumeAt);
            s.player.prepare();
            syncSlotPeriodMapping(s, true);
            s.player.setPlayWhenReady(s == active && wantPlay);
            return true;
        } catch (Exception e) {
            Log.e("PlayerAPI", "backup_url_failover rebuild failed", e);
            return false;
        }
    }

    private void reportSeekableIfKnown(Slot s) {
        if (s != active || s.player == null) return;
        Timeline timeline = s.player.getCurrentTimeline();
        if (timeline == null || timeline.isEmpty()) return;
        int idx = s.player.getCurrentMediaItemIndex();
        if (idx < 0 || idx >= timeline.getWindowCount()) return;
        Timeline.Window window = new Timeline.Window();
        timeline.getWindow(idx, window);
        if (window.isPlaceholder) return;
        boolean actualSeekable = s.descriptor.seekable && window.isSeekable && s.player.isCurrentMediaItemSeekable();
        if (s.lastReportedSeekable == null || s.lastReportedSeekable.booleanValue() != actualSeekable) {
            s.lastReportedSeekable = actualSeekable;
            send(s, "OnSeekableChangedByNative", Boolean.toString(actualSeekable));
        }
    }

    private void reportTextTrackAvailability(Slot s, Tracks tracks) {
        if (s != active || tracks == null) return;
        boolean hasText = false;
        for (Tracks.Group group : tracks.getGroups()) {
            if (group.getType() == C.TRACK_TYPE_TEXT && group.length > 0) {
                hasText = true;
                break;
            }
        }
        send(s, "OnNativeSubtitleAvailable", Boolean.toString(hasText));
    }

    private void clearNativeCueText(Slot s) {
        if (s == active && s != null && !s.lastCueText.isEmpty()) {
            s.lastCueText = "";
            send(s, "OnNativeSubtitleCues", "");
        }
    }

    @Override public void inputReady(VideoOutput.Input input, Surface surface) {
        main.post(() -> {
            Slot s = find(input); if (s == null) return;
            try {
                DefaultLoadControl load = buildLoadControl(s.descriptor);
                s.player = new ExoPlayer.Builder(context)
                    .setLoadControl(load)
                    .setRenderersFactory(SpatialAudio.renderersFactory(context))
                    .build();
                s.player.setSeekParameters(SeekParameters.DEFAULT);
                s.player.setVideoSurface(surface);
                s.player.setVideoFrameMetadataListener((pts, release, format, codec) -> {
                    if (format.width > 0 && format.height > 0) {
                        input.width = format.width; input.height = format.height; input.pixelRatio = format.pixelWidthHeightRatio;
                    }
                    input.metadata(release, s.toWindowPtsUs(pts));
                });
                s.player.addListener(new Player.Listener() {
                    @Override public void onPlayerError(PlaybackException e) {
                        Format vf = s.player != null ? s.player.getVideoFormat() : null;
                        String fmtInfo = vf == null ? "none" : (
                            (vf.sampleMimeType != null ? vf.sampleMimeType : "")
                            + " codecs=" + (vf.codecs != null ? vf.codecs : "")
                            + " " + vf.width + "x" + vf.height + "@" + vf.frameRate
                            + (vf.colorInfo != null ? " color=" + vf.colorInfo.toLogString() : "")
                        );
                        StringBuilder causes = new StringBuilder();
                        int depth = 0;
                        for (Throwable t = e; t != null && depth < 6; t = t.getCause(), depth++) {
                            if (causes.length() > 0) causes.append("->");
                            causes.append(t.getClass().getSimpleName());
                        }
                        // Never log raw Throwable message/stack (Media3 parsers may echo signed playlist URI lines).
                        Log.e("PlayerAPI", "player_error slot=" + (s == active ? "active" : "bg")
                            + " reason=" + formatPlaybackErrorReason(s, e)
                            + " code=" + e.errorCode
                            + " failover=" + s.failoverAttempts
                            + " videoIdx=" + s.videoUrlIndex + " audioIdx=" + s.audioUrlIndex
                            + " fmt=[" + fmtInfo + "]"
                            + " causes=[" + causes + "]");
                        if (!tryBackupUrlFailover(s, e)) {
                            failSlot(s, formatPlaybackErrorReason(s, e));
                        }
                    }
                    @Override public void onVideoSizeChanged(VideoSize size) {
                        if (size.width <= 0 || size.height <= 0) return;
                        input.width = size.width; input.height = size.height; input.pixelRatio = size.pixelWidthHeightRatio;
                        if (s == active) {
                            reportSize(s);
                            output.onActiveSizeChanged();
                        }
                    }
                    @Override public void onTracksChanged(Tracks tracks) {
                        syncSlotPeriodMapping(s, false);
                        if (s == active) {
                            reportSize(s);
                            reportTextTrackAvailability(s, tracks);
                            reportSeekableIfKnown(s);
                        }
                    }
                    @Override public void onPositionDiscontinuity(Player.PositionInfo oldPos, Player.PositionInfo newPos, int reason) {
                        syncSlotPeriodMapping(s, reason != Player.DISCONTINUITY_REASON_AUTO_TRANSITION);
                    }
                    @Override public void onCues(CueGroup cueGroup) {
                        if (s != active) return;
                        StringBuilder sb = new StringBuilder();
                        if (cueGroup != null && cueGroup.cues != null) {
                            for (int i = 0; i < cueGroup.cues.size(); i++) {
                                Cue cue = cueGroup.cues.get(i);
                                if (cue != null && cue.text != null) {
                                    String line = cue.text.toString().trim();
                                    if (!line.isEmpty()) {
                                        if (sb.length() > 0) sb.append('\n');
                                        sb.append(line);
                                    }
                                }
                            }
                        }
                        String text = sb.toString();
                        if (!text.equals(s.lastCueText)) {
                            s.lastCueText = text;
                            send(s, "OnNativeSubtitleCues", text);
                        }
                    }
                    @Override public void onIsPlayingChanged(boolean value) {
                        if (s == active) {
                            output.setPlaying(value);
                            send(s, "IsPlayStatusChangedByNative", Boolean.toString(value));
                        }
                    }
                    @Override public void onPlaybackStateChanged(int state) {
                        if (s.input != null) {
                            if (state == Player.STATE_READY) s.input.onPlayerReady();
                            else s.input.setPlayerBuffering(state == Player.STATE_BUFFERING);
                        }
                        if (s != active) return;
                        send(s, "IsLoadingStatusChangedByNative", Boolean.toString(state == Player.STATE_BUFFERING));
                        if (state == Player.STATE_READY) {
                            s.endedSent = false;
                            reportSeekableIfKnown(s);
                        } else if (state == Player.STATE_ENDED) {
                            if (!s.endedSent) {
                                s.endedSent = true;
                                send(s, "OnPlaybackEnded", "");
                            }
                        }
                    }
                    @Override public void onTimelineChanged(Timeline timeline, int reason) {
                        syncSlotPeriodMapping(s, false);
                        if (s == active) reportSeekableIfKnown(s);
                        if (s.player == null) return;
                        long targetMs = s.initialSeekMs;
                        if (targetMs <= 0 || s.player.getDuration() <= targetMs) return;
                        if (s == spare && !s.ready && Math.abs(s.player.getCurrentPosition() - targetMs) > 150) {
                            s.player.seekTo(targetMs);
                            syncSlotPeriodMapping(s, true);
                        } else if (s == active && s.player.getCurrentPosition() < targetMs - 1000) {
                            // Progressive EVENT HLS can reach targetMs only after early frames at t=0 rendered.
                            s.initialSeekMs = 0L;
                            s.player.seekTo(targetMs);
                            syncSlotPeriodMapping(s, true);
                        }
                    }
                });
                setGain(s, s == active ? 1f : 0f);
                if (Math.abs(playbackSpeed - 1f) >= 0.005f) {
                    setSpeed(s, playbackSpeed);
                }
                MediaSource mediaSource = buildSlotMediaSource(s);
                s.player.setMediaSource(mediaSource, s.initialSeekMs);
                s.player.setPlayWhenReady(s == active && wantPlay);
                s.player.prepare();
                syncSlotPeriodMapping(s, true);
            } catch (Exception e) {
                Log.e("PlayerAPI", "inputReady setup failed", e);
                failSlot(s, e.getClass().getSimpleName());
            }
        });
    }

    private void failSlot(Slot s, String reason) {
        if (s == null) return;
        if (s == spare) {
            send(s, s.adjacent ? "OnPreloadFailed" : "OnSecondaryTrackFailed", reason); clearSpare();
        } else if (s == active) { clearFading(); send(s, "OnTrackedPlaybackError", reason); }
    }
    @Override public void failed(VideoOutput.Input i, String reason) { main.post(() -> failSlot(find(i), reason)); }
    @Override public void prepared(VideoOutput.Input i) {
        main.post(() -> {
            if (spare == null || spare.input != i || spare.ready) return;
            spare.ready = true;
            send(spare, spare.adjacent ? "OnPreloadReady" : "OnSecondaryTrackReady",
                    Long.toString(spare.adjacent ? i.requestedMs : slotPosMs(spare)));
        });
    }
    @Override public void presented(VideoOutput.Input i, boolean spherical, long pts, boolean switched) {
        main.post(() -> handlePresented(i, spherical, false, pts, switched));
    }
    @Override public void presentedUnityRgb(VideoOutput.Input i, long pts, boolean switched) {
        main.post(() -> handlePresented(i, false, true, pts, switched));
    }
    @Override public void depthStateChanged(VideoOutput.Input owner, String state, String backend, String profile, String detail) {
        main.post(() -> {
            // The decoder may have changed since the GL thread queued this result.
            if (owner == null || !owner.live || active == null || active.input != owner ||
                    receiver == null || receiver.isEmpty()) return;
            String msg = (state == null ? "" : state) + "|" + (backend == null ? "" : backend)
                + "|" + (profile == null ? "" : profile) + "|" + (detail == null ? "" : detail);
            msg = msg.replace('\u001f', ' ');
            String payload = owner.tag(msg);
            UnityPlayer.UnitySendMessage(receiver, "OnNativeDepthStateChanged", payload);
        });
    }
    @Override public void flatStereoPackingReady(int epoch) {
        main.post(() -> {
            if (receiver == null || receiver.isEmpty()) return;
            UnityPlayer.UnitySendMessage(receiver, "OnFlatStereoPackingReady", Integer.toString(epoch));
        });
    }
    private void handlePresented(VideoOutput.Input i, boolean spherical, boolean unityOnly, long pts, boolean switched) {
            if (switched && spare != null && spare.input == i) {
                main.removeCallbacks(syncTick);
                clearFading(); fading = active; active = spare; spare = null; active.exposedToSwitch = false; active.holdingRendezvous = false;
                setSpeed(active, playbackSpeed);
                if (active.player != null) active.player.setPlayWhenReady(wantPlay);
                send(active, "OnTrackSwitchCommitted", i.layout + "," + i.aspect() + "," + pts);
                rampAudio(fading, active, -1, Math.max(32, (long) (active.transition * 1000)));
                reportSize(active);
                reportSeekableIfKnown(active);
                boolean hadOldCue = fading != null && !fading.lastCueText.isEmpty();
                if (fading != null) fading.lastCueText = "";
                if (hadOldCue || !active.lastCueText.isEmpty()) {
                    active.lastCueText = "";
                    send(active, "OnNativeSubtitleCues", "");
                }
                if (active.player != null) {
                    reportTextTrackAvailability(active, active.player.getCurrentTracks());
                    boolean playingNow = active.player.isPlaying();
                    output.setPlaying(playingNow);
                    send(active, "IsPlayStatusChangedByNative", Boolean.toString(playingNow));
                }
            }
            Slot s = active; if (s == null || s.input != i) return;
            if (!spherical && !unityOnly && !s.firstFlat && !pano) {
                s.firstFlat = true;
                if (s.initialSeekMs <= 0L || pts >= s.initialSeekMs - 1500L) s.initialSeekMs = 0L;
                send(s, "OnTrackedFlatFrame", Long.toString(pts));
            }
            if (unityOnly && !s.firstUnityRgb && !pano) {
                s.firstUnityRgb = true;
                if (s.initialSeekMs <= 0L || pts >= s.initialSeekMs - 1500L) s.initialSeekMs = 0L;
                send(s, "OnTrackedUnityFrame", Long.toString(pts));
            }
            if (spherical && !s.firstPano && pano) {
                s.firstPano = true;
                if (s.initialSeekMs <= 0L || pts >= s.initialSeekMs - 1500L) s.initialSeekMs = 0L;
                send(s, "OnPanoModeEnabled", Integer.toString(routeVersion));
            }
            if (s.resumeMs >= 0 && s.player != null && s.player.getDuration() > 0 && Math.abs(pts - s.resumeMs) <= 250) {
                s.resumeMs = -1;
                send(s, "OnResumeSeekFrameRendered", Double.toString((double) pts / s.player.getDuration()));
            }
    }
    private void rampAudio(Slot old, Slot next, long start, long duration) {
        if (old == null || old != fading || next == null || next != active) return;
        long now = SystemClock.uptimeMillis();
        if (start < 0 && wantPlay && next.player != null && !next.player.isPlaying() && next.player.getPlaybackState() == Player.STATE_BUFFERING) {
            main.postDelayed(() -> rampAudio(old, next, -1, duration), 12);
            return;
        }
        long fadeStart = start < 0 ? now : start;
        float t = Math.min(1f, (float) (now - fadeStart) / duration);
        setGain(old, 1f - t); setGain(next, t);
        if (t >= 1) clearFading(); else main.postDelayed(() -> rampAudio(old, next, fadeStart, duration), 12);
    }
    private final Runnable clock = new Runnable() {
        public void run() {
            Slot s = active; if (s == null) return;
            if (s.player != null) {
                long pos = s.player.getCurrentPosition(), length = s.player.getDuration();
                if (length > 0) {
                    if (sendTime) send(s, "UpdateVideoTime", pos + "/" + length);
                    if (sendProgress) send(s, "UpdateVideoProgressSliderValue", Double.toString((double) pos / length));
                }
                if (!s.five && pos >= 5000) { s.five = true; send(s, "OnPlayedFiveSeconds", ""); }
                if (!s.minute && pos >= 60000) { s.minute = true; send(s, "OnPlayedOneMinute", ""); }
                if (spare != null && spare.exposedToSwitch) {
                    long now = SystemClock.uptimeMillis();
                    if (now - spare.commitAt > 12000) output.cancelCommit(spare.input, "switch_alignment_timeout");
                    else if (!spare.forceCommitted && spare.ready && now - spare.commitAt > 3500) {
                        spare.forceCommitted = true;
                        spare.holdingRendezvous = false;
                        setSpeed(spare, playbackSpeed);
                        if (spare.player != null) spare.player.setPlayWhenReady(wantPlay);
                        output.forceCommit(spare.input);
                    }
                }
            }
            main.postDelayed(this, 150);
        }
    };
    private void reportSize(Slot s) {
        if (s == null || s.input.width <= 0 || s.input.height <= 0) return;
        VideoOutput.Input i = s.input;
        Log.i("PlayerAPI", "onVideoSizeChanged called videoWidth: " + i.width + " videoHeight: " + i.height);
        send(s, "AspectRatioChangedByNative", Float.toString(i.aspect()));
        send(s, "OnVideoDimensionsChanged", i.width + "x" + i.height);
        int edge = Math.min(i.width / (i.layout == 1 ? 2 : 1), i.height / (i.layout == 2 ? 2 : 1)), bitrate = 0;
        if (s.player != null) {
            for (Tracks.Group group : s.player.getCurrentTracks().getGroups()) {
                if (group.getType() != C.TRACK_TYPE_VIDEO) continue;
                for (int n = 0; n < group.length; n++) {
                    if (!group.isTrackSupported(n)) continue;
                    Format f = group.getTrackFormat(n);
                    edge = Math.max(edge, Math.min(f.width / (i.layout == 1 ? 2 : 1), f.height / (i.layout == 2 ? 2 : 1)));
                    bitrate = Math.max(bitrate, f.bitrate);
                }
            }
        }
        send(s, "OnVideoHighestResolutionChanged", Integer.toString(edge));
        send(s, "OnVideoHighestBitrateChanged", Integer.toString(bitrate));
    }
    private void playing(boolean value) {
        main.post(() -> {
            wantPlay = value;
            if (active != null && active.player != null) active.player.setPlayWhenReady(value);
            if (fading != null && fading.player != null) fading.player.setPlayWhenReady(value);
            if (spare != null && spare.exposedToSwitch) {
                if (!value) {
                    spare.holdingRendezvous = false;
                    setSpeed(spare, playbackSpeed);
                    if (spare.player != null) spare.player.setPlayWhenReady(false);
                } else {
                    syncSpare();
                }
            }
        });
    }
    public void Play() { playing(true); }
    public void Pause() { playing(false); }

    private void restartUnseekableFromStart(Slot s) {
        if (s == null || s.player == null) return;
        try {
            s.initialSeekMs = 0L;
            s.endedSent = false;
            clearNativeCueText(s);
            MediaSource restarted = buildSlotMediaSource(s);
            s.player.setMediaSource(restarted, 0L);
            s.player.prepare();
            s.player.setPlayWhenReady(wantPlay);
        } catch (Exception e) {
            failSlot(s, e.getClass().getSimpleName());
        }
    }

    private void retargetSpareOnSeek(long pos) {
        if (spare == null || spare.adjacent || !spare.descriptor.seekable) return;
        spare.initialSeekMs = pos;
        spare.input.retargetRequestedMs(pos);
        if (spare.exposedToSwitch) {
            syncSpare();
            return;
        }
        if (spare.player != null) {
            spare.player.seekTo(pos);
            syncSlotPeriodMapping(spare, true);
        }
    }

    private void seek(float fraction, boolean resume) {
        main.post(() -> {
            Slot s = active;
            if (s == null || s.player == null || s.player.getDuration() <= 0) {
                if (s != null && s.input != null) s.input.clearPendingSeek();
                if (resume) send(s, "OnResumeSeekFailed", "duration");
                return;
            }
            long pos = (long) (s.player.getDuration() * (double) fraction);
            if (!s.descriptor.seekable || !s.player.isCurrentMediaItemSeekable()) {
                if (!resume && (fraction <= 0.03f || pos <= 1500L)) {
                    if (s.input != null) s.input.beginSeek(0L);
                    restartUnseekableFromStart(s);
                } else {
                    if (s.input != null) s.input.clearPendingSeek();
                    if (resume) send(s, "OnResumeSeekFailed", "unseekable");
                }
                return;
            }
            s.initialSeekMs = 0L;
            s.endedSent = false;
            clearNativeCueText(s);
            if (resume) s.resumeMs = pos;
            if (s.input != null) s.input.beginSeek(pos);
            output.bumpGeneration();
            s.player.seekTo(pos);
            syncSlotPeriodMapping(s, true);
            retargetSpareOnSeek(pos);
        });
    }
    public void SeekToPosition(float f) { seek(f, false); }
    public void SeekToPositionForResume(float f) { seek(f, true); }
    public void SeekToPositionMs(long targetMs) {
        main.post(() -> {
            Slot s = active;
            if (s == null || s.player == null) return;
            long dur = s.player.getDuration();
            long pos = Math.max(0L, targetMs);
            if (dur > 0) pos = Math.min(pos, Math.max(0L, dur - 250L));
            if (!s.descriptor.seekable || !s.player.isCurrentMediaItemSeekable()) {
                if (pos <= 1500L) {
                    if (s.input != null) s.input.beginSeek(0L);
                    restartUnseekableFromStart(s);
                } else if (s.input != null) {
                    s.input.clearPendingSeek();
                }
                return;
            }
            s.initialSeekMs = 0L;
            s.endedSent = false;
            clearNativeCueText(s);
            if (s.input != null) s.input.beginSeek(pos);
            output.bumpGeneration();
            s.player.seekTo(pos);
            syncSlotPeriodMapping(s, true);
            retargetSpareOnSeek(pos);
        });
    }
    public void startSendingProgress() { main.post(() -> sendProgress = true); }
    public void stopSendingProgress() { main.post(() -> sendProgress = false); }
    public void startSendingTimeUpdate() { main.post(() -> sendTime = true); }
    public void stopSendingTimeUpdate() { main.post(() -> sendTime = false); }
    public void ReportVideoHighestResolution() { main.post(() -> reportSize(active)); }
    private void bitrate(boolean highest) {
        main.post(() -> {
            if (active != null && active.player != null) active.player.setTrackSelectionParameters(active.player.getTrackSelectionParameters()
                .buildUpon().setForceHighestSupportedBitrate(highest).setForceLowestBitrate(!highest).build());
        });
    }
    public void SetBitrateToHighest() { bitrate(true); }
    public void SetBitrateToLowest() { bitrate(false); }
    public void SetFlatOVRSurface(Surface s) {
        main.post(() -> { if (active != null) active.firstFlat = false; output.bind(s, false); });
    }
    public void ClearFlatOVRSurface() {
        output.unbindFlatSync();
    }
    public void RoutePano(Surface s, int version) {
        main.post(() -> {
            routeVersion = version; pano = true; if (active != null) active.firstPano = false;
            output.setOnDevice3D(false, true, 0f, NativeDepthPipeline.DEFAULT_CONVERGENCE);
            output.bind(s, true); output.modes(true, flat);
        });
    }
    public void ExitPano(int version) {
        main.post(() -> {
            routeVersion = version; pano = false; flat = true;
            if (active != null) active.firstFlat = false;
            output.modes(false, true); output.bind(null, true);
            Slot owner = active;
            output.gl.post(() -> main.post(() -> { if (!pano && routeVersion == version) send(owner, "OnPanoModeDisabled", Integer.toString(version)); }));
        });
    }
    public void EnableFlatOverlayMode() { main.post(() -> { flat = true; if (active != null) active.firstFlat = false; output.modes(pano, true); }); }
    public void DisableFlatOverlayMode() { main.post(() -> { flat = false; output.modes(pano, false); }); }
    public void SetUnityRgbOutput(boolean enabled, boolean highRes, int maxWidth, int maxHeight) {
        main.post(() -> {
            if (active != null) active.firstUnityRgb = false;
            output.setUnityRgbOutput(enabled, highRes, maxWidth, maxHeight);
        });
    }
    public void SetOnDevice3DEnabled(boolean enabled, boolean immediateExit, float strength, float convergence) {
        main.post(() -> output.setOnDevice3D(enabled, immediateExit, strength, convergence));
    }
    public void SetOnDevice3DParams(float strength, float convergence) {
        output.setOnDevice3DParams(strength, convergence);
    }
    public void NotifyOnDevice3DDiscontinuity() {
        main.post(() -> {
            if (active != null && active.input != null) {
                active.input.markDiscontinuity();
            }
            output.notifyOnDevice3DDiscontinuity();
        });
    }
    public String GetOnDevice3DStatus() {
        return output.getOnDevice3DStatusSync();
    }
    public void SetFlatCornerUV(float v) { output.geometry(v, 0); }
    public void SetFlatFeatherWidth(float v) { output.geometry(v, 1); }
    public void SetFlatHorizontalDisparityAdjustment(float v) { output.geometry(v, 2); }
    public void SetFlatImmersive(float v) { output.geometry(v, 3); }
    public void SetFlatSliderValue(float v) { output.geometry(v, 4); }
    public void SetFlatBlur(float v) { output.geometry(v, 5); }
    public void SetProjection(int mode) { output.geometry(mode, 6); }
    public void SetStereoLayout(String track, int layout) {
        main.post(() -> {
            if (active == null || !active.input.track.equals(track) || layout == active.input.layout) return;
            if (layout != 0) output.setOnDevice3D(false, true, 0f, NativeDepthPipeline.DEFAULT_CONVERGENCE);
            active.input.layout = layout;
            if (active.player != null) reportSize(active);
            output.modes(pano, flat);
        });
    }
    public void SetFlatScreenAspectRatio(float v) { output.geometry(v, 7); }
    public void SetNativeEyeFlatten(float v) { output.geometry(v, 8); }
    public void SetFlatRelightBlend(float v) { output.geometry(v, 9); }
    public void SetFlatOutwardPad(float v) { output.geometry(v, 10); }
    public void SetFlatPresentation(float aspect, float corner, float feather, float outwardPad,
                                    float immersive, float slider, float relightBlend, float nativeEyeFlatten) {
        output.flatPresentation(aspect, corner, feather, outwardPad, immersive, slider, relightBlend, nativeEyeFlatten);
    }
    public void SetFlatMonoHalfAllowed(boolean allowed, int stereoAckEpoch) {
        output.setFlatMonoHalfAllowed(allowed, stereoAckEpoch);
    }
    public void SetPanoDisparity(float disparity) { output.setPanoDisparity(disparity); }
    public void SetPanoZoom(float zoom) { output.setPanoZoom(zoom); }
}
