package com.abplayer.xr;

import android.app.Activity;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.ResultReceiver;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyPermanentlyInvalidatedException;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import android.util.Log;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URI;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.security.Key;
import java.security.KeyStore;
import java.util.Arrays;
import java.util.Iterator;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Future;
import java.util.concurrent.RejectedExecutionException;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;
import java.util.concurrent.atomic.AtomicReference;
import javax.crypto.AEADBadTagException;
import javax.crypto.BadPaddingException;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;
import org.json.JSONArray;
import org.json.JSONObject;

/**
 * Direct HTTPS + Android Keystore encrypted cookie bridge for Douyin, plus 2D login panel handoff.
 * Replaces the offscreen VirtualDisplay WebView scraper (DouyinVrService) so feeds, search,
 * live rooms, and playback resolve via pooled background HTTP requests without stalling Unity.
 */
public final class DouyinVrBridge {
    private static final String TAG = "DouyinVrBridge";
    private static final String KEYSTORE_PROVIDER = "AndroidKeyStore";
    private static final String COOKIE_ALIAS = "com.abplayer.xr.douyin.cookies.v1";
    private static final String PREFS_NAME = "abplayer_douyin_account_v1";
    private static final String PREFS_KEY_COOKIES = "cookie_header_enc";
    private static final String TRANSFORMATION = "AES/GCM/NoPadding";
    private static final int GCM_IV_LENGTH = 12;
    private static final int GCM_TAG_BITS = 128;
    private static final int CONNECT_TIMEOUT_MS = 7000;
    private static final int READ_TIMEOUT_MS = 10000;
    private static final int MAX_BODY_BYTES = 4 * 1024 * 1024;
    private static final long RESULT_TTL_MS = 60_000L;

    public static final String COOKIES_CLEARED_SENTINEL = "__CLEARED__";

    private static final Object KEY_LOCK = new Object();
    private static final AtomicReference<String> panel = new AtomicReference<>("");
    private static final AtomicReference<String> panelCookies = new AtomicReference<>("");
    private static final AtomicInteger session = new AtomicInteger();
    private static final AtomicLong NEXT_REQ_ID = new AtomicLong(1L);

    private static final class RequestState {
        final long createdAtMs;
        final AtomicBoolean cancelled = new AtomicBoolean(false);
        volatile Future<?> future;
        volatile HttpURLConnection activeConn;
        volatile String resultJson;
        volatile boolean done;

        RequestState(long createdAtMs) {
            this.createdAtMs = createdAtMs;
        }
    }

    private static final ConcurrentHashMap<Long, RequestState> REQUESTS = new ConcurrentHashMap<>();
    private static final ConcurrentHashMap<Long, byte[]> WEBP_JOBS = new ConcurrentHashMap<>();
    private static final ExecutorService HTTP_POOL = new ThreadPoolExecutor(
            6, 6, 30L, TimeUnit.SECONDS,
            new ArrayBlockingQueue<>(64),
            r -> {
                Thread t = new Thread(r, "douyin-http");
                t.setDaemon(true);
                return t;
            });

    private DouyinVrBridge() {}

    public static void openPanel(Activity owner, int section) {
        if (owner == null) return;
        final int id = session.incrementAndGet();
        panel.set("");
        panelCookies.set("");
        ResultReceiver result = new ResultReceiver(new Handler(Looper.getMainLooper())) {
            @Override
            protected void onReceiveResult(int tab, Bundle data) {
                if (id != session.get()) return;
                if (data != null) {
                    boolean cleared = data.getBoolean("cleared", false);
                    String exportedCookies = data.getString("cookies", "");
                    if (cleared) {
                        panelCookies.set(COOKIES_CLEARED_SENTINEL);
                    } else if (exportedCookies != null && !exportedCookies.isEmpty()) {
                        panelCookies.set(exportedCookies);
                    }
                    if (data.getBoolean("cookiesOnly", false)) {
                        return;
                    }
                }
                String items = data == null ? "" : data.getString("items", "");
                panel.set(tab >= 0 && tab < 3 && items != null && items.startsWith("[{")
                        ? tab + items
                        : "return");
            }
        };
        Intent intent = new Intent(owner, DouyinPanelActivity.class);
        intent.setAction(Intent.ACTION_MAIN).addCategory("com.oculus.intent.category.2D");
        intent.putExtra("section", DouyinRoutes.valid(section)).putExtra("catalogReceiver", result);
        owner.startActivity(intent);
    }

    public static String takePanelResult() {
        return panel.getAndSet("");
    }

    public static String takePanelCookies() {
        return panelCookies.getAndSet("");
    }

    public static void prewarm(Activity owner) {
        // Direct API mode needs no offscreen WebView process prewarm.
    }

    public static void close() {
        // No persistent background WebView service to tear down.
    }

    public static boolean saveCookies(Context context, String cookieHeader) {
        if (context == null) return false;
        if (cookieHeader == null || cookieHeader.trim().isEmpty()) {
            return clearCookies(context);
        }
        for (int attempt = 0; attempt < 2; attempt++) {
            try {
                SecretKey key = getOrCreateSecretKey(COOKIE_ALIAS);
                Cipher cipher = Cipher.getInstance(TRANSFORMATION);
                cipher.init(Cipher.ENCRYPT_MODE, key);
                byte[] iv = cipher.getIV();
                if (iv == null || iv.length != GCM_IV_LENGTH) return false;
                byte[] plainBytes = cookieHeader.getBytes(StandardCharsets.UTF_8);
                byte[] cipherBytes = cipher.doFinal(plainBytes);
                byte[] combined = new byte[GCM_IV_LENGTH + cipherBytes.length];
                System.arraycopy(iv, 0, combined, 0, GCM_IV_LENGTH);
                System.arraycopy(cipherBytes, 0, combined, GCM_IV_LENGTH, cipherBytes.length);
                String encoded = Base64.encodeToString(combined, Base64.NO_WRAP);
                SharedPreferences prefs = context.getApplicationContext()
                        .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
                return prefs.edit().putString(PREFS_KEY_COOKIES, encoded).commit();
            } catch (Exception ex) {
                Log.w(TAG, "saveCookies_failed attempt=" + attempt + " err=" + ex.getClass().getSimpleName());
                if (attempt == 0 && isPermanentKeyInvalidation(ex)) {
                    deleteSecretKey(COOKIE_ALIAS);
                    continue;
                }
                return false;
            }
        }
        return false;
    }

    public static String loadCookies(Context context) {
        if (context == null) return "";
        SharedPreferences prefs = context.getApplicationContext()
                .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
        String encoded = prefs.getString(PREFS_KEY_COOKIES, null);
        if (encoded == null || encoded.isEmpty()) return "";
        byte[] combined;
        try {
            combined = Base64.decode(encoded, Base64.NO_WRAP);
        } catch (IllegalArgumentException ex) {
            clearCookies(context);
            return "";
        }
        if (combined.length <= GCM_IV_LENGTH + 16) {
            clearCookies(context);
            return "";
        }
        byte[] iv = new byte[GCM_IV_LENGTH];
        byte[] cipherBytes = new byte[combined.length - GCM_IV_LENGTH];
        System.arraycopy(combined, 0, iv, 0, GCM_IV_LENGTH);
        System.arraycopy(combined, GCM_IV_LENGTH, cipherBytes, 0, cipherBytes.length);
        for (int attempt = 0; attempt < 2; attempt++) {
            try {
                SecretKey key = loadExistingSecretKey(COOKIE_ALIAS);
                if (key != null) {
                    Cipher cipher = Cipher.getInstance(TRANSFORMATION);
                    cipher.init(Cipher.DECRYPT_MODE, key, new GCMParameterSpec(GCM_TAG_BITS, iv));
                    byte[] plainBytes = cipher.doFinal(cipherBytes);
                    return new String(plainBytes, StandardCharsets.UTF_8);
                }
            } catch (Exception ex) {
                if (isPermanentKeyInvalidation(ex)) {
                    clearCookies(context);
                    deleteSecretKey(COOKIE_ALIAS);
                    return "";
                }
                if (isPermanentCipherCorruption(ex)) {
                    clearCookies(context);
                    return "";
                }
                Log.w(TAG, "loadCookies_transient attempt=" + attempt + " err=" + ex.getClass().getSimpleName());
            }
            if (attempt == 0) {
                try {
                    Thread.sleep(40L);
                } catch (InterruptedException ie) {
                    Thread.currentThread().interrupt();
                    return "";
                }
            }
        }
        return "";
    }

    public static boolean clearCookies(Context context) {
        if (context == null) return false;
        try {
            SharedPreferences prefs = context.getApplicationContext()
                    .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
            return prefs.edit().remove(PREFS_KEY_COOKIES).commit();
        } catch (Exception ignored) {
            return false;
        }
    }

    public static long startHttpRequest(
            String method,
            String urlStr,
            String cookieHeader,
            String userAgent,
            String referer,
            String contentType,
            String body,
            String extraHeadersJson,
            int timeoutMs,
            boolean followRedirects) {
        pruneExpiredRequests();
        final long reqId = NEXT_REQ_ID.getAndIncrement();
        final RequestState state = new RequestState(System.currentTimeMillis());
        REQUESTS.put(reqId, state);
        try {
            state.future = HTTP_POOL.submit(() -> {
                if (state.cancelled.get()) {
                    REQUESTS.remove(reqId, state);
                    return;
                }
                String resultJson = executeHttpRequest(
                        state, method, urlStr, cookieHeader, userAgent, referer,
                        contentType, body, extraHeadersJson, timeoutMs, followRedirects);
                synchronized (state) {
                    if (state.cancelled.get()) {
                        REQUESTS.remove(reqId, state);
                        return;
                    }
                    state.resultJson = resultJson;
                    state.done = true;
                }
            });
            return reqId;
        } catch (RejectedExecutionException ex) {
            REQUESTS.remove(reqId, state);
            return 0L;
        }
    }

    public static String pollHttpResult(long reqId) {
        RequestState state = REQUESTS.get(reqId);
        if (state == null) return "";
        synchronized (state) {
            if (!state.done || state.cancelled.get()) return "";
            REQUESTS.remove(reqId, state);
            String res = state.resultJson;
            state.resultJson = null;
            return res != null ? res : "";
        }
    }

    public static void cancelHttpRequest(long reqId) {
        if (reqId <= 0) return;
        RequestState state = REQUESTS.remove(reqId);
        if (state == null) return;
        HttpURLConnection connToClose;
        Future<?> futToCancel;
        synchronized (state) {
            state.cancelled.set(true);
            state.resultJson = null;
            connToClose = state.activeConn;
            state.activeConn = null;
            futToCancel = state.future;
        }
        if (futToCancel != null) futToCancel.cancel(true);
        if (connToClose != null) {
            try { connToClose.disconnect(); } catch (Exception ignored) { }
        }
    }

    /** Fire-and-forget lightweight HEAD request to warm DNS + TCP + TLS keep-alive pool for CDN playback. */
    public static void prewarmHead(String urlStr, String userAgent, String referer) {
        if (urlStr == null || !isAllowedPrewarmUrl(urlStr)) return;
        try {
            HTTP_POOL.execute(() -> {
                HttpURLConnection conn = null;
                try {
                    URL url = new URL(urlStr);
                    conn = (HttpURLConnection) url.openConnection();
                    conn.setRequestMethod("HEAD");
                    conn.setConnectTimeout(4000);
                    conn.setReadTimeout(4000);
                    conn.setInstanceFollowRedirects(true);
                    conn.setUseCaches(false);
                    if (userAgent != null && !userAgent.isEmpty()) conn.setRequestProperty("User-Agent", userAgent);
                    if (referer != null && !referer.isEmpty()) conn.setRequestProperty("Referer", referer);
                    conn.getResponseCode();
                    InputStream is = conn.getErrorStream();
                    if (is != null) {
                        try { is.close(); } catch (IOException ignored) { }
                    }
                } catch (Exception ignored) {
                } finally {
                    if (conn != null) {
                        try { conn.disconnect(); } catch (Exception ignored) { }
                    }
                }
            });
        } catch (RejectedExecutionException ignored) { }
    }

    private static void pruneExpiredRequests() {
        long now = System.currentTimeMillis();
        for (Map.Entry<Long, RequestState> entry : REQUESTS.entrySet()) {
            RequestState st = entry.getValue();
            if (st == null || (now - st.createdAtMs) > RESULT_TTL_MS) {
                cancelHttpRequest(entry.getKey());
            }
        }
    }

    private static String executeHttpRequest(
            RequestState state,
            String rawMethod,
            String urlStr,
            String cookieHeader,
            String userAgent,
            String referer,
            String contentType,
            String body,
            String extraHeadersJson,
            int timeoutMs,
            boolean followRedirects) {
        JSONObject out = new JSONObject();
        HttpURLConnection conn = null;
        try {
            if (state.cancelled.get()) {
                return "{\"ok\":false,\"statusCode\":0,\"error\":\"cancelled\",\"body\":\"\",\"setCookies\":[]}";
            }
            String method = rawMethod == null ? "GET" : rawMethod.trim().toUpperCase(Locale.ROOT);
            if (!"GET".equals(method) && !"POST".equals(method) && !"HEAD".equals(method)) {
                return errorJson("method_not_allowed");
            }
            if (!isAllowedApiUrl(urlStr)) {
                return errorJson("endpoint_not_allowed");
            }
            int clampedReadMs = Math.max(2000, Math.min(25000, timeoutMs > 0 ? timeoutMs : READ_TIMEOUT_MS));
            int clampedConnectMs = Math.min(clampedReadMs, CONNECT_TIMEOUT_MS);

            String currentUrl = urlStr;
            int status = 0;
            int redirects = 0;
            while (true) {
                if (state.cancelled.get()) {
                    return errorJson("cancelled");
                }
                URL url = new URL(currentUrl);
                conn = (HttpURLConnection) url.openConnection();
                synchronized (state) {
                    if (state.cancelled.get()) {
                        conn.disconnect();
                        return errorJson("cancelled");
                    }
                    state.activeConn = conn;
                }
                conn.setRequestMethod(method);
                conn.setConnectTimeout(clampedConnectMs);
                conn.setReadTimeout(clampedReadMs);
                conn.setInstanceFollowRedirects(false);
                conn.setUseCaches(false);
                if (userAgent != null && !userAgent.isEmpty()) {
                    conn.setRequestProperty("User-Agent", userAgent);
                }
                if (referer != null && !referer.isEmpty()) {
                    conn.setRequestProperty("Referer", referer);
                }
                if (cookieHeader != null && !cookieHeader.isEmpty() && isAllowedCookieHost(currentUrl)) {
                    conn.setRequestProperty("Cookie", cookieHeader);
                }
                if (extraHeadersJson != null && !extraHeadersJson.isEmpty() && isAllowedCookieHost(currentUrl)) {
                    try {
                        JSONObject extra = new JSONObject(extraHeadersJson);
                        Iterator<String> keys = extra.keys();
                        while (keys.hasNext()) {
                            String k = keys.next();
                            String v = extra.optString(k, "");
                            if (k != null && !k.isEmpty() && !v.isEmpty()) {
                                conn.setRequestProperty(k, v);
                            }
                        }
                    } catch (Exception ignored) { }
                }
                if ("POST".equals(method)) {
                    byte[] postBytes = (body != null ? body : "").getBytes(StandardCharsets.UTF_8);
                    conn.setDoOutput(true);
                    conn.setRequestProperty("Content-Type",
                            (contentType != null && !contentType.isEmpty())
                                    ? contentType
                                    : "application/x-www-form-urlencoded; charset=UTF-8");
                    conn.setFixedLengthStreamingMode(postBytes.length);
                    try (OutputStream os = conn.getOutputStream()) {
                        os.write(postBytes);
                        os.flush();
                    }
                }
                status = conn.getResponseCode();
                if (followRedirects && (status == 301 || status == 302 || status == 303 || status == 307 || status == 308)
                        && redirects < 4) {
                    String nextLoc = conn.getHeaderField("Location");
                    if (nextLoc != null && !nextLoc.isEmpty()) {
                        URI resolved = URI.create(currentUrl).resolve(nextLoc);
                        String nextUrl = resolved.toString();
                        if (isAllowedApiUrl(nextUrl)) {
                            conn.disconnect();
                            currentUrl = nextUrl;
                            if (status == 303) method = "GET";
                            redirects++;
                            continue;
                        }
                    }
                }
                break;
            }

            boolean truncated = false;
            byte[] rawBytes = null;
            if (!"HEAD".equals(method)) {
                InputStream stream = (status >= 200 && status < 400) ? conn.getInputStream() : conn.getErrorStream();
                BoundedBytes bounded = readStreamBytesBounded(stream, MAX_BODY_BYTES);
                rawBytes = bounded.bytes;
                truncated = bounded.truncated;
            }

            JSONArray setCookies = new JSONArray();
            Map<String, List<String>> headers = conn.getHeaderFields();
            if (headers != null) {
                for (Map.Entry<String, List<String>> entry : headers.entrySet()) {
                    if (entry.getKey() != null && entry.getKey().equalsIgnoreCase("Set-Cookie") && entry.getValue() != null) {
                        for (String rawCookie : entry.getValue()) {
                            if (rawCookie != null && !rawCookie.isEmpty()) {
                                setCookies.put(rawCookie);
                            }
                        }
                    }
                }
            }

            boolean ok = status >= 200 && status < 300 && !truncated;
            out.put("ok", ok);
            out.put("statusCode", status);
            if (truncated) {
                out.put("error", "body_too_large");
                out.put("body", "");
            } else {
                out.put("body", rawBytes != null && rawBytes.length > 0
                        ? new String(rawBytes, StandardCharsets.UTF_8) : "");
            }
            out.put("setCookies", setCookies);
            String location = conn.getHeaderField("Location");
            if (location != null) out.put("location", location);
            String verifyParam = conn.getHeaderField("X-Vc-Bdturing-Parameters");
            if (verifyParam != null && !verifyParam.isEmpty()) out.put("verifyHeader", verifyParam);
            return out.toString();
        } catch (Exception ex) {
            return errorJson(state.cancelled.get() ? "cancelled" : ex.getClass().getSimpleName());
        } finally {
            synchronized (state) {
                if (state.activeConn == conn) state.activeConn = null;
            }
            if (conn != null) {
                try { conn.disconnect(); } catch (Exception ignored) { }
            }
        }
    }

    private static String errorJson(String err) {
        try {
            JSONObject o = new JSONObject();
            o.put("ok", false);
            o.put("statusCode", 0);
            o.put("error", err != null ? err : "io");
            o.put("body", "");
            o.put("setCookies", new JSONArray());
            return o.toString();
        } catch (Exception ignored) {
            return "{\"ok\":false,\"statusCode\":0,\"error\":\"io\",\"body\":\"\",\"setCookies\":[]}";
        }
    }

    private static final class BoundedBytes {
        final byte[] bytes;
        final boolean truncated;

        BoundedBytes(byte[] bytes, boolean truncated) {
            this.bytes = bytes;
            this.truncated = truncated;
        }
    }

    private static BoundedBytes readStreamBytesBounded(InputStream stream, int maxBytes) throws IOException {
        if (stream == null) return new BoundedBytes(new byte[0], false);
        try (InputStream in = stream; ByteArrayOutputStream baos = new ByteArrayOutputStream(8192)) {
            byte[] buf = new byte[8192];
            int total = 0;
            int n;
            while ((n = in.read(buf)) >= 0) {
                if (n == 0) continue;
                if (total + n > maxBytes) {
                    return new BoundedBytes(new byte[0], true);
                }
                baos.write(buf, 0, n);
                total += n;
            }
            return new BoundedBytes(baos.toByteArray(), false);
        }
    }

    private static boolean isAllowedApiUrl(String rawUrl) {
        if (rawUrl == null || rawUrl.length() > 8192) return false;
        try {
            URI u = URI.create(rawUrl);
            if (!"https".equalsIgnoreCase(u.getScheme()) || u.getHost() == null ||
                    u.getRawUserInfo() != null || (u.getPort() != -1 && u.getPort() != 443)) {
                return false;
            }
            String h = u.getHost().toLowerCase(Locale.ROOT);
            return h.equals("www.douyin.com")
                    || h.equals("live.douyin.com")
                    || h.equals("v.douyin.com")
                    || h.equals("www.iesdouyin.com")
                    || h.equals("ttwid.bytedance.com")
                    || h.equals("webcast.amemv.com");
        } catch (IllegalArgumentException ex) {
            return false;
        }
    }

    private static boolean isAllowedCookieHost(String rawUrl) {
        if (rawUrl == null) return false;
        try {
            URI u = URI.create(rawUrl);
            if (!"https".equalsIgnoreCase(u.getScheme()) || u.getHost() == null) return false;
            String h = u.getHost().toLowerCase(Locale.ROOT);
            return h.equals("www.douyin.com") || h.equals("live.douyin.com");
        } catch (IllegalArgumentException ex) {
            return false;
        }
    }

    private static boolean isAllowedPrewarmUrl(String rawUrl) {
        if (rawUrl == null || rawUrl.length() > 4096) return false;
        try {
            URI u = URI.create(rawUrl);
            if (!"https".equalsIgnoreCase(u.getScheme()) || u.getHost() == null ||
                    u.getRawUserInfo() != null || (u.getPort() != -1 && u.getPort() != 443)) {
                return false;
            }
            String h = u.getHost().toLowerCase(Locale.ROOT);
            String p = u.getPath() != null ? u.getPath() : "";
            return (h.equals("www.douyin.com") && p.startsWith("/aweme/v1/play"))
                    || (h.equals("aweme.snssdk.com") && p.startsWith("/aweme/v1/play"))
                    || h.endsWith(".douyinvod.com")
                    || h.endsWith(".douyincdn.com")
                    || h.endsWith(".bytevcloud.com")
                    || h.endsWith(".zjcdn.com")
                    || h.endsWith(".toutiaovod.com")
                    || h.endsWith(".amemv.com")
                    || h.endsWith(".ixigua.com");
        } catch (IllegalArgumentException ex) {
            return false;
        }
    }

    private static SecretKey loadExistingSecretKey(String alias) throws Exception {
        synchronized (KEY_LOCK) {
            KeyStore ks = KeyStore.getInstance(KEYSTORE_PROVIDER);
            ks.load(null);
            if (ks.containsAlias(alias)) {
                Key existing = ks.getKey(alias, null);
                if (existing instanceof SecretKey) {
                    return (SecretKey) existing;
                }
            }
            return null;
        }
    }

    private static SecretKey getOrCreateSecretKey(String alias) throws Exception {
        synchronized (KEY_LOCK) {
            SecretKey existing = loadExistingSecretKey(alias);
            if (existing != null) return existing;
            KeyGenerator kg = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, KEYSTORE_PROVIDER);
            KeyGenParameterSpec spec = new KeyGenParameterSpec.Builder(
                    alias, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                    .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                    .setKeySize(256)
                    .build();
            kg.init(spec);
            return kg.generateKey();
        }
    }

    private static void deleteSecretKey(String alias) {
        synchronized (KEY_LOCK) {
            try {
                KeyStore ks = KeyStore.getInstance(KEYSTORE_PROVIDER);
                ks.load(null);
                if (ks.containsAlias(alias)) ks.deleteEntry(alias);
            } catch (Exception ignored) { }
        }
    }

    private static boolean isPermanentKeyInvalidation(Throwable ex) {
        for (Throwable cur = ex; cur != null; cur = cur.getCause()) {
            if (cur instanceof KeyPermanentlyInvalidatedException) return true;
        }
        return false;
    }

    private static boolean isPermanentCipherCorruption(Throwable ex) {
        for (Throwable cur = ex; cur != null; cur = cur.getCause()) {
            if (cur instanceof AEADBadTagException || cur instanceof BadPaddingException) return true;
        }
        return false;
    }

    public static long submitWebpToJpeg(final byte[] data) {
        if (data == null || data.length < 16) return 0L;
        final long id = NEXT_REQ_ID.getAndIncrement();
        try {
            HTTP_POOL.execute(() -> {
                byte[] encoded = new byte[0];
                Bitmap bmp = null;
                try {
                    bmp = BitmapFactory.decodeByteArray(data, 0, data.length);
                    if (bmp != null) {
                        ByteArrayOutputStream out = new ByteArrayOutputStream(Math.max(4096, data.length));
                        if (bmp.compress(Bitmap.CompressFormat.JPEG, 88, out)) {
                            encoded = out.toByteArray();
                        }
                    }
                } catch (Throwable ignored) {
                } finally {
                    if (bmp != null) bmp.recycle();
                }
                WEBP_JOBS.put(id, encoded);
            });
            return id;
        } catch (RejectedExecutionException ignored) {
            return 0L;
        }
    }

    public static byte[] takeWebpResult(long id) {
        return WEBP_JOBS.remove(id);
    }
}
