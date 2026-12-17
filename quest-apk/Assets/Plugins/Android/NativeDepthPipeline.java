package com.abplayer.xr;

import android.content.Context;
import android.content.res.AssetFileDescriptor;
import android.opengl.GLES11Ext;
import android.opengl.GLES30;
import android.util.Log;
import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.Buffer;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.FloatBuffer;
import java.nio.ShortBuffer;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

import static android.opengl.GLES20.*;

/**
 * Android GLES 3.0 on-device 2D->3D depth pipeline running exclusively on VideoOutput's GL thread.
 *
 * V14 Architecture (CPU ZipDepth + Forward-Displaced Smooth Mesh):
 *  - Depth inference runs off the saturated Adreno GPU on 3 ARM64 CPU XNNPACK threads via LiteRT 2.4.1
 *    using ZipDepth-Base-NPU WI8 (320x192 landscape / 192x320 portrait, ~13.6 ms on Quest 3).
 *  - Strict frame-exact alignment against VideoOutput's 120 ms HeldFrames queue: stale/out-of-ring
 *    inferences are dropped rather than paired with a mismatched RGB frame.
 *  - Lightweight model-res depth conditioning (<0.12 ms GPU): motion-gated temporal EMA, mild 3x3
 *    foreground dilation, and Zhang & Tam separable asymmetric Gaussian smoothing (sigma_x=3.0, sigma_y=4.5)
 *    with smooth border convergence taper.
 *  - Forward-displaced 192x108 vertex grid + 16-bit hardware Z-buffer rendered directly into _flatOverlay
 *    (3840x2160 / 5120x2160 SBS OVROverlay) with 1-tap full-res held Y/CbCr sampling and zero sawtooth tearing.
 */
final class NativeDepthPipeline {
    private static final String TAG = "ABPlayerDepth";

    static final int STATE_INITIALIZING = 0;
    static final int STATE_READY = 1;
    static final int STATE_ERROR = 2;
    static final int STATE_SHUTDOWN = 3;

    static final String LANDSCAPE_MODEL = "zipdepth_192x320_wi8.tflite";
    static final String PORTRAIT_MODEL = "zipdepth_320x192_wi8.tflite";
    static final int LANDSCAPE_W = 320;
    static final int LANDSCAPE_H = 192;
    static final int PORTRAIT_W = 192;
    static final int PORTRAIT_H = 320;

    private static final int CPU_THREADS = 3;
    private static final int MESH_LANDSCAPE_COLS = 192;
    private static final int MESH_LANDSCAPE_ROWS = 108;
    private static final int MESH_PORTRAIT_COLS = 108;
    private static final int MESH_PORTRAIT_ROWS = 192;

    static final float DEFAULT_STRENGTH = 0.018f;
    static final float MIN_STRENGTH = 0.006f;
    static final float MAX_STRENGTH = 0.030f;
    static final float DEFAULT_CONVERGENCE = 0.50f;
    private static final float DEFAULT_FG_DILATION = 0.45f;
    private static final float DEFAULT_BORDER_TAPER_X = 0.04f;
    // Top/bottom edges have zero vertical parallax (no stereo window violation); tapering Y pulls
    // bottom subtitles sharply toward convergence and bends vertical strokes into a boomerang curve.
    private static final float DEFAULT_BORDER_TAPER_Y = 0.0f;

    private static final int RGB_SLOTS = 6;
    private static final int DEPTH_RING = 10;
    private static final int PBO_COUNT = 2;
    private static final long PBO_TIMEOUT_NS = 250_000_000L;
    private static final long INFLIGHT_TIMEOUT_NS = 500_000_000L;
    private static final long STALE_DEPTH_NS = 900_000_000L;
    private static final long TELEMETRY_INTERVAL_NS = 3_000_000_000L;
    private static final long MAX_DEPTH_INTERP_SPAN_MS = 140L;
    private static final int ALPHA_MASK_SIZE = 1024;
    private static final int[] DEPTH_INVALIDATE_ATTACHMENTS = { GLES30.GL_DEPTH };
    // Never block the GL video render thread waiting for LiteRT CPU worker join during 3D->2D exit.
    private static final ExecutorService DESTROY_EXECUTOR = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "ABPlayerDepthDestroy");
        t.setDaemon(true);
        return t;
    });

    private static final boolean NATIVE_LOADED;
    private static final String NATIVE_LOAD_ERROR;

    static {
        boolean loaded = false;
        String err = "";
        try {
            System.loadLibrary("abplayer_depth");
            loaded = true;
        } catch (Throwable t) {
            err = t.getMessage() != null ? t.getMessage() : t.getClass().getSimpleName();
            Log.e(TAG, "Failed to load libabplayer_depth.so", t);
        }
        NATIVE_LOADED = loaded;
        NATIVE_LOAD_ERROR = err;
    }

    private static native long nativeCreateFromFdAsync(
        int fd, long offset, long length,
        String runtimeLibDir, String cacheDir, String cacheKey,
        int useGpu, int gpuPriorityLow, int kernelBatchSize);

    private static native long nativeCreateAsync(
        String modelPath,
        String runtimeLibDir, String cacheDir, String cacheKey,
        int useGpu, int gpuPriorityLow, int kernelBatchSize);

    private static native void nativeDestroy(long handle);

    private static native int nativeGetInfo(
        long handle, int[] outInts, float[] outFloats, String[] outStrings);

    private static native int nativeSubmitRgba(
        long handle, ByteBuffer rgbaDirect, int width, int height,
        long frameSeq, long mediaPtsMs, int generation, int flipY);

    private static native void nativeResetTemporal(long handle, int newGeneration);

    private static native int nativeTryAcquireDepth(
        long handle, ByteBuffer outDirect, int formatMode,
        long[] outLongs, int[] outInts, float[] outFloats);

    private static native void nativeSetWakeupCallback(long handle, Runnable callback);

    interface Listener {
        void onDepthStateChanged(String state, String backend, String profile, String detail);
    }

    private static final class DepthEntry {
        int depthTex, depthFbo;
        int refTex;
        long seq = -1L;
        long mediaMs = -1L;
        int gen = -1;
        boolean sceneCut;
        boolean valid;
    }

    private final Context context;
    private final Listener listener;
    private final Runnable wakeupCallback;
    private final boolean isEs3;
    private final FloatBuffer quad;
    private boolean wakeupRegistered;

    // Reusable native query scratch buffers (zero per-frame allocations)
    private final int[] infoInts = new int[8];
    private final float[] infoFloats = new float[1];
    private final String[] infoStrings = new String[2];
    private final long[] metaLongs = new long[2];
    private final int[] metaInts = new int[4];
    private final float[] metaFloats = new float[4];

    // Lifecycle & parameters
    private boolean enabled;
    private boolean exiting;
    private boolean activePortrait;
    private int modelW = LANDSCAPE_W;
    private int modelH = LANDSCAPE_H;
    private float strength = DEFAULT_STRENGTH;
    private float convergence = DEFAULT_CONVERGENCE;
    private float depthMix = 0f;
    private float targetDepthMix = 0f;
    private long lastMixNs;

    // Native engine state
    private long engineHandle;
    private int engineState = STATE_SHUTDOWN;
    private int nativeGeneration = 1;
    private String backendName = "None";
    private String modelProfile = "None";
    private String lastError = "";
    private boolean notifiedReady;

    // Tracking & ring state
    private boolean hasValidDepth;
    private boolean needsTemporalReset = true;
    private int lastOutputGen = -1;
    private long lastCapturedSeq = -1L;
    private int lastCapturedGen = -1;
    private int lastCapturedW;
    private int lastCapturedH;
    private long lastVideoPtsMs = -1L;
    private long lastSubmittedSeq = -1L;
    private long lastDepthCompletedNs;
    private long lastTelemetryNs;
    private int completedFrames;
    private float lastInferenceMs;
    private float observedDepthHz;

    // 6-slot small RGB ring (320x192 or 192x320 RGBA8)
    private final int[] rgbSmallTex = new int[RGB_SLOTS];
    private final int[] rgbSmallFbo = new int[RGB_SLOTS];
    private final long[] rgbSmallSeq = new long[RGB_SLOTS];
    private final long[] rgbSmallPts = new long[RGB_SLOTS];
    private final int[] rgbSmallGen = new int[RGB_SLOTS];
    private int currRgbSlot = -1;
    private int depthRefSlot = -1;
    private int inFlightSlot = -1;
    private long inFlightSeq = -1L;
    private long inFlightSubmittedNs;
    private long lastInferKickNs;

    // 2-slot GLES 3.0 PBO readback ring + 1x1 non-blocking cut-guard PBO
    private final int[] pboIds = new int[PBO_COUNT];
    private int pboNextIdx;
    private boolean pboPending;
    private int pboActiveIdx;
    private int pboSlot = -1;
    private long pboFrameSeq = -1L;
    private long pboPtsMs = -1L;
    private int pboGen;
    private long pboIssuedNs;
    private long pboSync;
    private ByteBuffer es2ReadbackBuf;
    private int cutPboId;
    private long cutPboSync;
    private boolean cutPboPending;

    // Depth conditioning textures & 10-slot conditioned depth ring (all at modelW x modelH)
    private boolean useFp16Depth = true;
    private int rawDepthTex;
    private final int[] emaDepthTex = new int[2];
    private final int[] emaDepthFbo = new int[2];
    private boolean emaPingPong;
    private int dilatedDepthTex, dilatedDepthFbo;
    private int blurTmpTex, blurTmpFbo;
    private final DepthEntry[] depthRing = new DepthEntry[DEPTH_RING];
    private int currentDisplayIdx = -1;
    private int currentDisplayNextIdx = -1;
    private float currentDepthLerp = 0f;
    private long lastGuardDisplaySeq = -1L;
    private long lastGuardDepthSeq = -1L;
    private ByteBuffer depthUploadBuf;

    // Pre-baked rounded-corner feather alpha mask (eliminates ~60 ALU ops/pixel on 11 MP 5120x2160 stereo mesh)
    private int alphaMaskTex;
    private int alphaMaskFbo;
    private boolean alphaMaskValid;
    private float bakedMaskAspect = -1f, bakedMaskCorner = -1f, bakedMaskFeather = -1f, bakedMaskCrop = -1f;
    private float bakedMaskImmersive = -1f, bakedMaskSlider = -1f, bakedMaskRelight = -1f, bakedMaskOutwardPad = -1f;

    // Static forward-displaced mesh VBO/IBO (192x108 landscape or 108x192 portrait)
    private int meshVbo;
    private int meshIbo;
    private int meshIndexCount;

    // Sync display & pacing telemetry
    private long syncStatsStartNs;
    private long totalDisplayFrames, totalExactHits, totalAgeSumMs;
    private long winDisplayFrames, winExactHits, winInterpHits, winAgeSumMs, winAgeMaxMs, winGuardLow;
    private long winSwapCount, winDoubleSwapCount, winPaceSamples;
    private double winPaceSumMs, winPaceAbsMaxMs;
    private long lastTelemetryPresented, lastTelemetryDropped, lastTelemetryOverflow;

    // Global 1x1 GPU scene-cut guard & fallback textures
    private int cutGuardTex;
    private int cutGuardFbo;
    private int neutralWarpTex;
    private int whiteGuardTex;

    // GL shader programs & locations
    private boolean shadersReady;
    private boolean sizeResourcesReady;
    private int allocModelW, allocModelH;
    private boolean allocPortrait;
    private int boxProg, boxPos, boxOes, boxTransform, boxOutTexel;
    private int emaProg, emaPos, emaCurr, emaPrev, emaRgb, emaPrevRgb, emaTexel, emaReset;
    private int dilateProg, dilatePos, dilateDepth, dilateTexel, dilateFgDil;
    private int blurXProg, blurXPos, blurXDepth, blurXTexel, blurXInvTwoSig2;
    private int blurYProg, blurYPos, blurYDepth, blurYTexel, blurYInvTwoSig2, blurYConv, blurYTaperX, blurYTaperY;
    private int cutProg, cutPos, cutHeldY, cutRefRgb, cutModelTexel, cutSameFrame;
    private int alphaMaskProg, maskPos, maskAspect, maskCorner, maskFeather, maskCrop;
    private int maskImmersive, maskSlider, maskRelight, maskOutwardPad;
    private int meshProg, meshUvAttr;
    private int meshDepthTex, meshDepthTexNext, meshDepthLerp, meshCutGuardTex, meshEyeSign, meshHalfStrength, meshConv, meshDepthMix;
    private int meshHeldY, meshHeldUV, meshAlphaMaskTex, meshTexel, meshAspect;
    private int meshBlur, meshSyncPulse, meshSyncWave;

    private static final String QUAD_VS =
        "attribute vec2 aPosition;\n" +
        "varying vec2 vUv;\n" +
        "void main() {\n" +
        "    gl_Position = vec4(aPosition, 0.0, 1.0);\n" +
        "    vUv = aPosition * 0.5 + 0.5;\n" +
        "}\n";

    // 4x4 area box-average downsample from OES video into upright top-down model space (vUv.y=0 top, 1 bottom).
    private static final String BOX4_FS =
        "#extension GL_OES_EGL_image_external : require\n" +
        "precision highp float;\n" +
        "uniform samplerExternalOES uOesTex;\n" +
        "uniform mat4 uTransform;\n" +
        "uniform vec2 uOutTexel;\n" +
        "varying vec2 vUv;\n" +
        "void main() {\n" +
        "    vec3 sum = vec3(0.0);\n" +
        "    for (int iy = 0; iy < 4; iy++) {\n" +
        "        float oy = (float(iy) - 1.5) * 0.25 * uOutTexel.y;\n" +
        "        for (int ix = 0; ix < 4; ix++) {\n" +
        "            float ox = (float(ix) - 1.5) * 0.25 * uOutTexel.x;\n" +
        "            vec2 p = clamp(vUv + vec2(ox, oy), vec2(0.0), vec2(1.0));\n" +
        "            vec2 oesUv = (uTransform * vec4(p.x, 1.0 - p.y, 0.0, 1.0)).xy;\n" +
        "            sum += texture2D(uOesTex, oesUv).rgb;\n" +
        "        }\n" +
        "    }\n" +
        "    gl_FragColor = vec4(sum * 0.0625, 1.0);\n" +
        "}\n";

    // Pass 0: Static-locking motion-gated temporal EMA on model-space depth.
    // Locks static subtitles, text, and stationary objects against ZipDepth INT8 noise while
    // tracking moving foreground smoothly and snapping instantaneously on scene cuts.
    private static final String EMA_FS =
        "precision highp float;\n" +
        "uniform sampler2D uCurrDepth;\n" +
        "uniform sampler2D uPrevDepth;\n" +
        "uniform sampler2D uRgbTex;\n" +
        "uniform sampler2D uPrevRgbTex;\n" +
        "uniform vec2 uTexel;\n" +
        "uniform float uResetTemporal;\n" +
        "varying vec2 vUv;\n" +
        "void main() {\n" +
        "    float dCurr = clamp(texture2D(uCurrDepth, vUv).r, 0.0, 1.0);\n" +
        "    if (uResetTemporal > 0.5) {\n" +
        "        gl_FragColor = vec4(dCurr, dCurr, dCurr, 1.0);\n" +
        "        return;\n" +
        "    }\n" +
        "    float dPrev = clamp(texture2D(uPrevDepth, vUv).r, 0.0, 1.0);\n" +
        "    vec3 cDiff = texture2D(uRgbTex, vUv).rgb - texture2D(uPrevRgbTex, vUv).rgb;\n" +
        "    float centerDiff = sqrt(dot(cDiff, cDiff) * 0.3333333);\n" +
        "    float sumDiff = 0.0;\n" +
        "    for (int dy = -1; dy <= 1; dy++) {\n" +
        "        for (int dx = -1; dx <= 1; dx++) {\n" +
        "            vec2 p = clamp(vUv + vec2(float(dx), float(dy)) * uTexel, vec2(0.0), vec2(1.0));\n" +
        "            vec3 diff = texture2D(uRgbTex, p).rgb - texture2D(uPrevRgbTex, p).rgb;\n" +
        "            sumDiff += sqrt(dot(diff, diff) * 0.3333333);\n" +
        "        }\n" +
        "    }\n" +
        "    float motMetric = 0.5 * centerDiff + 0.5 * (sumDiff * 0.1111111);\n" +
        "    float motion = smoothstep(0.025, 0.090, motMetric);\n" +
        "    float delta = dCurr - dPrev;\n" +
        "    float absDelta = abs(delta);\n" +
        "    float deadband = 0.020 * (1.0 - motion);\n" +
        "    float effDelta = sign(delta) * max(0.0, absDelta - deadband);\n" +
        "    float hugeDrift = smoothstep(0.30, 0.55, absDelta);\n" +
        "    float alpha = max(mix(0.04, 1.00, motion), 0.18 * hugeDrift);\n" +
        "    float dOut = clamp(dPrev + alpha * effDelta, 0.0, 1.0);\n" +
        "    gl_FragColor = vec4(dOut, dOut, dOut, 1.0);\n" +
        "}\n";

    // Pass 1: Gentle 3x3 foreground edge dilation so foreground contours never drag background color across edges.
    private static final String DILATE_FS =
        "precision highp float;\n" +
        "uniform sampler2D uDepthTex;\n" +
        "uniform vec2 uTexel;\n" +
        "uniform float uFgDilation;\n" +
        "varying vec2 vUv;\n" +
        "void main() {\n" +
        "    float d = clamp(texture2D(uDepthTex, vUv).r, 0.0, 1.0);\n" +
        "    float maxD = d;\n" +
        "    for (int dy = -1; dy <= 1; dy++) {\n" +
        "        for (int dx = -1; dx <= 1; dx++) {\n" +
        "            vec2 p = clamp(vUv + vec2(float(dx), float(dy)) * uTexel, vec2(0.0), vec2(1.0));\n" +
        "            maxD = max(maxD, clamp(texture2D(uDepthTex, p).r, 0.0, 1.0));\n" +
        "        }\n" +
        "    }\n" +
        "    float dOut = clamp(d + uFgDilation * (maxD - d), 0.0, 1.0);\n" +
        "    gl_FragColor = vec4(dOut, dOut, dOut, 1.0);\n" +
        "}\n";

    // Pass 2: Zhang & Tam asymmetric separable Gaussian (horizontal, sigma_x ~3.0 texels landscape).
    private static final String BLUR_X_FS =
        "precision highp float;\n" +
        "uniform sampler2D uDepthTex;\n" +
        "uniform vec2 uTexel;\n" +
        "uniform float uInvTwoSigma2;\n" +
        "varying vec2 vUv;\n" +
        "void main() {\n" +
        "    float sum = 0.0;\n" +
        "    float wsum = 0.0;\n" +
        "    for (int i = -7; i <= 7; i++) {\n" +
        "        float fi = float(i);\n" +
        "        float w = exp(-(fi * fi) * uInvTwoSigma2);\n" +
        "        vec2 p = clamp(vUv + vec2(fi * uTexel.x, 0.0), vec2(0.0), vec2(1.0));\n" +
        "        sum += texture2D(uDepthTex, p).r * w;\n" +
        "        wsum += w;\n" +
        "    }\n" +
        "    float dOut = clamp(sum / max(wsum, 1e-6), 0.0, 1.0);\n" +
        "    gl_FragColor = vec4(dOut, dOut, dOut, 1.0);\n" +
        "}\n";

    // Pass 3: Zhang & Tam asymmetric separable Gaussian (vertical, sigma_y ~4.5 texels landscape) + border taper.
    private static final String BLUR_Y_FS =
        "precision highp float;\n" +
        "uniform sampler2D uDepthTex;\n" +
        "uniform vec2 uTexel;\n" +
        "uniform float uInvTwoSigma2;\n" +
        "uniform float uConvergence;\n" +
        "uniform float uBorderTaperX;\n" +
        "uniform float uBorderTaperY;\n" +
        "varying vec2 vUv;\n" +
        "void main() {\n" +
        "    float sum = 0.0;\n" +
        "    float wsum = 0.0;\n" +
        "    for (int i = -11; i <= 11; i++) {\n" +
        "        float fi = float(i);\n" +
        "        float w = exp(-(fi * fi) * uInvTwoSigma2);\n" +
        "        vec2 p = clamp(vUv + vec2(0.0, fi * uTexel.y), vec2(0.0), vec2(1.0));\n" +
        "        sum += texture2D(uDepthTex, p).r * w;\n" +
        "        wsum += w;\n" +
        "    }\n" +
        "    float d = clamp(sum / max(wsum, 1e-6), 0.0, 1.0);\n" +
        "    float edgeX = min(vUv.x, 1.0 - vUv.x);\n" +
        "    float edgeY = min(vUv.y, 1.0 - vUv.y);\n" +
        "    float wx = uBorderTaperX > 0.0001 ? smoothstep(0.012, 0.012 + uBorderTaperX, edgeX) : 1.0;\n" +
        "    float wy = uBorderTaperY > 0.0001 ? smoothstep(0.015, 0.015 + uBorderTaperY, edgeY) : 1.0;\n" +
        "    d = clamp(mix(uConvergence, d, wx * wy), 0.0, 1.0);\n" +
        "    gl_FragColor = vec4(d, d, d, 1.0);\n" +
        "}\n";

    // Global 1x1 zero-jelly scene-cut guard comparing the displayed held frame Y vs matched depth ref RGB.
    private static final String CUT_HELD_FS =
        "precision highp float;\n" +
        "uniform sampler2D uHeldY;\n" +
        "uniform sampler2D uRefRgb;\n" +
        "uniform vec2 uModelTexel;\n" +
        "uniform float uSameFrame;\n" +
        "varying vec2 vUv;\n" +
        "void main() {\n" +
        "    if (uSameFrame > 0.5) {\n" +
        "        gl_FragColor = vec4(1.0);\n" +
        "        return;\n" +
        "    }\n" +
        "    float mad = 0.0;\n" +
        "    vec3 lumaW = vec3(0.2126, 0.7152, 0.0722);\n" +
        "    vec2 hx = vec2(0.5 * uModelTexel.x, 0.0);\n" +
        "    vec2 hy = vec2(0.0, 0.5 * uModelTexel.y);\n" +
        "    for (int iy = 0; iy < 6; iy++) {\n" +
        "        float y = (float(iy) + 0.5) / 6.0;\n" +
        "        for (int ix = 0; ix < 8; ix++) {\n" +
        "            float x = (float(ix) + 0.5) / 8.0;\n" +
        "            vec2 p = vec2(x, y);\n" +
        "            float l0 = 0.25 * (\n" +
        "                texture2D(uHeldY, p - hx - hy).r +\n" +
        "                texture2D(uHeldY, p + hx - hy).r +\n" +
        "                texture2D(uHeldY, p - hx + hy).r +\n" +
        "                texture2D(uHeldY, p + hx + hy).r\n" +
        "            );\n" +
        "            float l1 = dot(texture2D(uRefRgb, p).rgb, lumaW);\n" +
        "            mad += abs(l0 - l1);\n" +
        "        }\n" +
        "    }\n" +
        "    mad *= (1.0 / 48.0);\n" +
        "    float guard = 1.0 - smoothstep(0.17, 0.27, mad);\n" +
        "    gl_FragColor = vec4(guard, guard, guard, 1.0);\n" +
        "}\n";

    // GLES 3.0 Forward-Displaced Stereo Mesh Vertex Shader:
    // Left eye (uEyeSign = +1.0): near (d > conv) shifts RIGHT; Right eye (uEyeSign = -1.0): near shifts LEFT.
    // Supports temporal dual-depth PTS interpolation (uDepthTex -> uDepthTexNext) on non-exact frames.
    // Hardware Z-buffer (ndcZ = 0.9 - 1.8 * d, GL_LEQUAL) guarantees foreground cleanly occludes background.
    private static final String MESH_VS =
        "#version 300 es\n" +
        "in vec2 aUv;\n" +
        "uniform sampler2D uDepthTex;\n" +
        "uniform sampler2D uDepthTexNext;\n" +
        "uniform float uDepthLerp;\n" +
        "uniform sampler2D uCutGuardTex;\n" +
        "uniform float uEyeSign;\n" +
        "uniform float uHalfStrength;\n" +
        "uniform float uConvergence;\n" +
        "uniform float uDepthMix;\n" +
        "out vec2 vVideoUv;\n" +
        "out vec2 vScreenUv;\n" +
        "void main() {\n" +
        "    float d = clamp(textureLod(uDepthTex, aUv, 0.0).r, 0.0, 1.0);\n" +
        "    if (uDepthLerp > 0.001) {\n" +
        "        float d1 = clamp(textureLod(uDepthTexNext, aUv, 0.0).r, 0.0, 1.0);\n" +
        "        d = mix(d, d1, uDepthLerp);\n" +
        "    }\n" +
        "    float guard = textureLod(uCutGuardTex, vec2(0.5), 0.0).r;\n" +
        "    float eff = uHalfStrength * clamp(uDepthMix * guard, 0.0, 1.0);\n" +
        "    float edgePin = smoothstep(0.0, 0.015, min(aUv.x, 1.0 - aUv.x));\n" +
        "    float outX = clamp(aUv.x + uEyeSign * eff * (d - uConvergence) * edgePin, 0.0, 1.0);\n" +
        "    float ndcX = outX * 2.0 - 1.0;\n" +
        "    float ndcY = (1.0 - aUv.y) * 2.0 - 1.0;\n" +
        "    float ndcZ = 0.9 - 1.8 * d;\n" +
        "    gl_Position = vec4(ndcX, ndcY, ndcZ, 1.0);\n" +
        "    vVideoUv = aUv;\n" +
        "    vScreenUv = vec2(outX, aUv.y);\n" +
        "}\n";

    // Pre-baked rounded-corner & feather alpha mask shader (runs once per geometry/slider change at 1024x1024).
    private static final String ALPHA_MASK_FS =
        "precision highp float;\n" +
        "uniform float uAspectRatio;\n" +
        "uniform float uCornerRNorm;\n" +
        "uniform float uFeatherWidth;\n" +
        "uniform float uCrop;\n" +
        "uniform float uImmersive;\n" +
        "uniform float uSliderValue;\n" +
        "uniform float uRelightBlend;\n" +
        "uniform float uOutwardPad;\n" +
        "varying vec2 vUv;\n" +
        "float videoAlpha(vec2 eyeUV, float overlapCrop) {\n" +
        "    float halfMaskWidth = max(0.5 * (1.0 - overlapCrop) * uAspectRatio, 0.0);\n" +
        "    float nx = (eyeUV.x - 0.5) * uAspectRatio;\n" +
        "    float ny = eyeUV.y - 0.5;\n" +
        "    float r = uCornerRNorm;\n" +
        "    float dx = abs(nx) - (halfMaskWidth - r);\n" +
        "    float dy = abs(ny) - (0.5 - r);\n" +
        "    float externalDist = length(max(vec2(dx, dy), 0.0)) - r;\n" +
        "    float diff = dx - dy;\n" +
        "    float internalCorner = -0.5 * (sqrt(max(2.0 * r * r - diff * diff, 0.0)) - dx - dy);\n" +
        "    float internalDist = abs(diff) < r ? internalCorner : -min(abs(dx - r), abs(dy - r));\n" +
        "    float dist = externalDist > 0.0 ? externalDist : internalDist;\n" +
        "    float immersive = clamp(uImmersive, 0.0, 1.0);\n" +
        "    float slider = clamp(uSliderValue, 0.0, 1.0);\n" +
        "    float relight = clamp(uRelightBlend, 0.0, 1.0);\n" +
        "    float invHeight = 0.084 / max(uFeatherWidth, 0.001);\n" +
        "    float k = mix(16.0, 1.5 + 3.5 * (1.0 - slider), immersive) * invHeight;\n" +
        "    float q = mix(0.4, 0.3, immersive);\n" +
        "    float innerRatio = (1.0 - 0.6 * (1.0 - slider)) * immersive;\n" +
        "    float feather = mix(uFeatherWidth, uFeatherWidth * (0.2 / 0.084), immersive) * mix(1.0, 0.64, relight);\n" +
        "    float glow = 1.0 - clamp(-dist / max(feather, 0.00001), 0.0, 1.0);\n" +
        "    float screen = 1.0 - (4.0 * glow * glow * glow - 3.0 * glow * glow * glow * glow);\n" +
        "    float separator = -2.0 * q / (k * (1.0 - q));\n" +
        "    float distanceToEdge = dist + separator * innerRatio;\n" +
        "    float outer = (1.0 - q) / (1.0 + k * distanceToEdge);\n" +
        "    float numerator = k * distanceToEdge * (1.0 - q) + 2.0 * q;\n" +
        "    float inner = distanceToEdge < separator ? 1.0 : 1.0 - numerator * numerator / (4.0 * q);\n" +
        "    float totalOrig = clamp(distanceToEdge > 0.0 ? outer : inner, 0.0, 1.0);\n" +
        "    float f0 = mix(0.26, 0.34, immersive);\n" +
        "    float kRel = mix(18.0, 6.0 + 6.0 * (1.0 - slider), immersive) * invHeight;\n" +
        "    float totalRel = dist > 0.0 ? f0 / (1.0 + kRel * dist) : (1.0 - (1.0 - f0) * glow * glow);\n" +
        "    float total = mix(totalOrig, totalRel, relight);\n" +
        "    float passthroughAlpha = (1.0 - screen) * total;\n" +
        "    return clamp(screen * total / max(1.0 - passthroughAlpha, 0.001), 0.0, 1.0);\n" +
        "}\n" +
        "float outwardMeanVideoAlpha(vec2 eyeUV, float overlapCrop) {\n" +
        "    float halfMaskWidth = max(0.5 * (1.0 - overlapCrop) * uAspectRatio, 0.0);\n" +
        "    float nx = (eyeUV.x - 0.5) * uAspectRatio;\n" +
        "    float ny = eyeUV.y - 0.5;\n" +
        "    float invHeight = 0.084 / max(uFeatherWidth, 0.001);\n" +
        "    float r = min(0.022 / invHeight, min(halfMaskWidth, 0.5) * 0.45);\n" +
        "    vec2 qBox = abs(vec2(nx, ny)) - (vec2(halfMaskWidth, 0.5) - vec2(r));\n" +
        "    float dist = length(max(qBox, 0.0)) + min(max(qBox.x, qBox.y), 0.0) - r;\n" +
        "    if (dist >= 0.0) return 0.0;\n" +
        "    float feather = max(0.022 / invHeight, 0.0005);\n" +
        "    if (dist <= -feather) return 1.0;\n" +
        "    float immersive = clamp(uImmersive, 0.0, 1.0);\n" +
        "    float relight = clamp(uRelightBlend, 0.0, 1.0);\n" +
        "    float glow = 1.0 - clamp(-dist / feather, 0.0, 1.0);\n" +
        "    float screen = 1.0 - (4.0 * glow * glow * glow - 3.0 * glow * glow * glow * glow);\n" +
        "    float fEdge = mix(0.76, 0.82, immersive);\n" +
        "    float totalOrig = 1.0 - (1.0 - fEdge) * glow * glow;\n" +
        "    float f0 = mix(0.32, 0.42, immersive);\n" +
        "    float totalRel = 1.0 - (1.0 - f0) * glow * glow;\n" +
        "    float total = mix(totalOrig, totalRel, relight);\n" +
        "    float passthroughAlpha = (1.0 - screen) * total;\n" +
        "    return clamp(screen * total / max(1.0 - passthroughAlpha, 0.001), 0.0, 1.0);\n" +
        "}\n" +
        "float cleanRoundedCornerAlpha(vec2 eyeUV) {\n" +
        "    float halfMaskWidth = max(0.5 * uAspectRatio, 0.0);\n" +
        "    float nx = (eyeUV.x - 0.5) * uAspectRatio;\n" +
        "    float ny = eyeUV.y - 0.5;\n" +
        "    float r = clamp(uCornerRNorm, 0.001, min(halfMaskWidth, 0.5) * 0.45);\n" +
        "    vec2 qBox = abs(vec2(nx, ny)) - (vec2(halfMaskWidth, 0.5) - vec2(r));\n" +
        "    float dist = length(max(qBox, 0.0)) + min(max(qBox.x, qBox.y), 0.0) - r;\n" +
        "    const float safeInset = 0.003;\n" +
        "    const float aa = 0.0045;\n" +
        "    return 1.0 - smoothstep(-(safeInset + aa), -safeInset, dist);\n" +
        "}\n" +
        "void main() {\n" +
        "    bool outwardMean = uOutwardPad > 0.5 && uFeatherWidth > 0.002;\n" +
        "    float a = uFeatherWidth <= 0.0\n" +
        "        ? (uCornerRNorm > 0.001 ? cleanRoundedCornerAlpha(vUv) : 1.0)\n" +
        "        : (outwardMean ? outwardMeanVideoAlpha(vUv, uCrop) : videoAlpha(vUv, uCrop));\n" +
        "    gl_FragColor = vec4(a, a, a, 1.0);\n" +
        "}\n";

    // GLES 3.0 Forward-Displaced Stereo Mesh Fragment Shader:
    // 1-tap full-res held Y/CbCr + 1-tap pre-baked rounded-corner feather mask.
    private static final String MESH_FS =
        "#version 300 es\n" +
        "precision highp float;\n" +
        "in vec2 vVideoUv;\n" +
        "in vec2 vScreenUv;\n" +
        "uniform sampler2D uHeldY;\n" +
        "uniform sampler2D uHeldUV;\n" +
        "uniform sampler2D uAlphaMaskTex;\n" +
        "uniform vec2 uTexel;\n" +
        "uniform float uAspectRatio;\n" +
        "uniform float uBlurStrength;\n" +
        "uniform float uSyncPulse;\n" +
        "uniform float uSyncWave;\n" +
        "out vec4 fragColor;\n" +
        "vec3 heldRgb(vec2 p) {\n" +
        "    float y = texture(uHeldY, p).r;\n" +
        "    vec2 cbcr = texture(uHeldUV, p).rg - vec2(0.5);\n" +
        "    float r = y + 1.5748 * cbcr.y;\n" +
        "    float b = y + 1.8556 * cbcr.x;\n" +
        "    float g = (y - 0.2126 * r - 0.0722 * b) * (1.0 / 0.7152);\n" +
        "    return clamp(vec3(r, g, b), 0.0, 1.0);\n" +
        "}\n" +
        "vec3 tap(vec2 uv, vec2 cMin, vec2 cMax) {\n" +
        "    return heldRgb(clamp(uv, cMin, cMax));\n" +
        "}\n" +
        "vec3 blurred(vec3 centre, vec2 baseUV, vec2 cMin, vec2 cMax, vec2 scale) {\n" +
        "    vec2 d0 = vec2(0.95, 0.0) * scale;\n" +
        "    vec2 d1 = vec2(0.475, 0.823) * scale;\n" +
        "    vec2 d2 = vec2(-0.475, 0.823) * scale;\n" +
        "    return centre * 0.28\n" +
        "        + 0.12 * (tap(baseUV + d0, cMin, cMax) + tap(baseUV - d0, cMin, cMax)\n" +
        "                + tap(baseUV + d1, cMin, cMax) + tap(baseUV - d1, cMin, cMax)\n" +
        "                + tap(baseUV + d2, cMin, cMax) + tap(baseUV - d2, cMin, cMax));\n" +
        "}\n" +
        "void main() {\n" +
        "    vec2 cMin = 0.5 * uTexel;\n" +
        "    vec2 cMax = vec2(1.0) - 0.5 * uTexel;\n" +
        "    float pulse = clamp(uSyncPulse, 0.0, 1.0);\n" +
        "    float radius = max(uBlurStrength, 0.0);\n" +
        "    vec3 rgb = tap(vVideoUv, cMin, cMax);\n" +
        "    if (radius > 0.0001) {\n" +
        "        rgb = blurred(rgb, vVideoUv, cMin, cMax, vec2(radius / max(uAspectRatio, 0.5), radius));\n" +
        "    }\n" +
        "    if (pulse > 0.001) {\n" +
        "        rgb *= (1.0 - 0.06 * pulse);\n" +
        "        vec2 q = (vScreenUv - 0.5) * vec2(uAspectRatio, 1.0);\n" +
        "        float r = length(q);\n" +
        "        float maxR = 0.5 * length(vec2(uAspectRatio, 1.0)) + 0.25;\n" +
        "        float x = clamp((uSyncWave * maxR - r) / 0.22, 0.0, 1.0);\n" +
        "        float d = (x - 0.5) / 0.11;\n" +
        "        float crest = exp(-(d * d)) * pulse;\n" +
        "        rgb = clamp(rgb + vec3(0.46, 0.90, 1.00) * 0.16 * crest, 0.0, 1.0);\n" +
        "    }\n" +
        "    float outA = texture(uAlphaMaskTex, vScreenUv).r;\n" +
        "    fragColor = vec4(rgb, outA);\n" +
        "}\n";

    NativeDepthPipeline(Context context, boolean isEs3, FloatBuffer sharedQuad, Listener listener, Runnable wakeupCallback) {
        this.context = context;
        this.isEs3 = isEs3;
        this.quad = sharedQuad;
        this.listener = listener;
        this.wakeupCallback = wakeupCallback;
        for (int i = 0; i < DEPTH_RING; i++) depthRing[i] = new DepthEntry();
    }

    boolean isEnabled() { return enabled && !exiting; }
    boolean isActiveOrExiting() { return enabled || exiting; }
    boolean isRenderingActive() {
        return isEs3 && (enabled || exiting) && hasValidDepth && currentDisplayIdx >= 0
            && depthRing[currentDisplayIdx].valid && depthRing[currentDisplayIdx].depthTex != 0
            && meshProg != 0 && meshVbo != 0 && meshIbo != 0 && meshIndexCount > 0
            && depthMix > 0.0005f;
    }
    boolean isReady() { return enabled && !exiting && hasValidDepth; }
    boolean isPboPending() { return pboPending; }
    private boolean hasPendingThrottledRgb() {
        return enabled && !exiting && engineState == STATE_READY && !pboPending && inFlightSlot < 0
            && currRgbSlot >= 0 && (!hasValidDepth || rgbSmallSeq[currRgbSlot] != lastSubmittedSeq);
    }
    boolean needsPump() {
        if (!enabled && !exiting) return false;
        if (pboPending) return true;
        if (exiting) return depthMix > 0.001f;
        if (engineState == STATE_INITIALIZING) return true;
        if (!hasValidDepth || inFlightSlot >= 0) return true;
        if (hasPendingThrottledRgb()) return true;
        return Math.abs(depthMix - targetDepthMix) > 0.002f;
    }
    long recommendedPumpDelayMs() {
        if (pboPending) return 2L;
        if (hasPendingThrottledRgb()) {
            long remMs = (MIN_CPU_INFER_INTERVAL_NS - (System.nanoTime() - lastInferKickNs) + 999_999L) / 1_000_000L;
            return Math.max(2L, Math.min(40L, remMs));
        }
        if (exiting || Math.abs(depthMix - targetDepthMix) > 0.002f) return 16L;
        if (wakeupRegistered) {
            if (engineState == STATE_INITIALIZING) return 50L;
            if (inFlightSlot >= 0) return 80L;
            return 100L;
        }
        if (inFlightSlot >= 0) return 4L;
        return 12L;
    }

    float strength() { return strength; }
    float convergence() { return convergence; }
    float depthMix() { return depthMix; }
    int warpWidth() { return modelW; }
    int warpHeight() { return modelH; }

    int activeWarpMapTexture() {
        ensureFallbackTextures();
        return neutralWarpTex;
    }

    int cutGuardTexture() {
        ensureFallbackTextures();
        if (hasValidDepth && currentDisplayIdx >= 0 && cutGuardTex != 0) return cutGuardTex;
        return whiteGuardTex;
    }

    int whiteGuardTexture() {
        ensureFallbackTextures();
        return whiteGuardTex;
    }

    void onSyncWindowReset() {
        syncStatsStartNs = System.nanoTime();
        winDisplayFrames = 0L;
        winExactHits = 0L;
        winInterpHits = 0L;
        winAgeSumMs = 0L;
        winAgeMaxMs = 0L;
        winGuardLow = 0L;
        winSwapCount = 0L;
        winDoubleSwapCount = 0L;
        winPaceSamples = 0L;
        winPaceSumMs = 0.0;
        winPaceAbsMaxMs = 0.0;
    }

    void recordFlatSwap(long nowNs, long prevSwapNs, long displayAtNs) {
        winSwapCount++;
        if (prevSwapNs > 0L && (nowNs - prevSwapNs) < 10_000_000L) {
            winDoubleSwapCount++;
        }
        if (displayAtNs > 0L) {
            double skewMs = (nowNs - displayAtNs) * 1e-6;
            if (Math.abs(skewMs) < 500.0) {
                winPaceSamples++;
                winPaceSumMs += skewMs;
                double absSkew = Math.abs(skewMs);
                if (absSkew > winPaceAbsMaxMs) winPaceAbsMaxMs = absSkew;
            }
        }
    }

    void setParams(float newStrength, float newConvergence) {
        if (Float.isFinite(newStrength)) {
            strength = Math.max(MIN_STRENGTH, Math.min(MAX_STRENGTH, newStrength));
        }
        if (Float.isFinite(newConvergence)) {
            convergence = Math.max(0.1f, Math.min(0.9f, newConvergence));
        }
    }

    void enable(VideoOutput.Input input, int outputGen, float newStrength, float newConvergence) {
        setParams(newStrength, newConvergence);
        if (!NATIVE_LOADED) {
            failAndStop("libabplayer_depth load failed: " + NATIVE_LOAD_ERROR);
            return;
        }
        if (!isEs3) {
            failAndStop("GLES 3.0 required for forward-mesh 3D");
            return;
        }
        boolean wantPortrait = isPortraitInput(input);
        if (enabled && !exiting && engineHandle != 0L && wantPortrait == activePortrait) {
            lastMixNs = System.nanoTime();
            if (hasValidDepth) {
                targetDepthMix = 1f;
                notifiedReady = true;
                notifyState("ready", backendName, modelProfile, "");
            }
            return;
        }
        if (exiting && engineHandle != 0L && wantPortrait == activePortrait) {
            // Re-enabled during smooth 3D->2D fade-out: resume without reloading LiteRT and
            // always re-confirm "ready" so C# re-synchronizes overlay active & feather linkage state.
            exiting = false;
            enabled = true;
            lastMixNs = System.nanoTime();
            if (hasValidDepth) {
                targetDepthMix = 1f;
                notifiedReady = true;
                notifyState("ready", backendName, modelProfile, "");
            } else {
                notifiedReady = false;
            }
            return;
        }

        try {
            ensureFallbackTextures();
            ensureShaders();
            boolean reuseWarmEngine = !enabled && !exiting && engineHandle != 0L
                && wantPortrait == activePortrait
                && (engineState == STATE_READY || engineState == STATE_INITIALIZING);
            if (reuseWarmEngine) {
                cancelPendingPbo();
                cancelCutPbo();
                inFlightSlot = -1;
                inFlightSeq = -1L;
                currRgbSlot = -1;
                depthRefSlot = -1;
                emaPingPong = false;
                currentDisplayIdx = -1;
                currentDisplayNextIdx = -1;
                currentDepthLerp = 0f;
                lastGuardDisplaySeq = -1L;
                lastGuardDepthSeq = -1L;
                ensureSizeResources(modelW, modelH);
                nativeGeneration++;
                nativeResetTemporal(engineHandle, nativeGeneration);
                if (!wakeupRegistered && wakeupCallback != null) {
                    try {
                        nativeSetWakeupCallback(engineHandle, wakeupCallback);
                        wakeupRegistered = true;
                    } catch (UnsatisfiedLinkError ignored) {}
                }
            } else {
                startEngineForOrientation(wantPortrait);
            }
            enabled = true;
            exiting = false;
            hasValidDepth = false;
            notifiedReady = false;
            needsTemporalReset = true;
            depthMix = 0f;
            targetDepthMix = 0f;
            lastMixNs = System.nanoTime();
            lastOutputGen = outputGen;
            lastCapturedSeq = -1L;
            lastCapturedGen = -1;
            lastSubmittedSeq = -1L;
            lastVideoPtsMs = input != null ? input.frameMs : -1L;
            completedFrames = 0;
            observedDepthHz = 0f;
            lastInferenceMs = 0f;
            lastTelemetryNs = lastMixNs;
            syncStatsStartNs = lastMixNs;
            totalDisplayFrames = 0L;
            totalExactHits = 0L;
            totalAgeSumMs = 0L;
            winDisplayFrames = 0L;
            winExactHits = 0L;
            winInterpHits = 0L;
            winAgeSumMs = 0L;
            winAgeMaxMs = 0L;
            winGuardLow = 0L;
            winSwapCount = 0L;
            winDoubleSwapCount = 0L;
            winPaceSamples = 0L;
            winPaceSumMs = 0.0;
            winPaceAbsMaxMs = 0.0;
            lastTelemetryPresented = 0L;
            lastTelemetryDropped = 0L;
            lastTelemetryOverflow = 0L;
            lastError = "";
            Log.i(TAG, (reuseWarmEngine ? "Reused warm" : "Enabled") + " Android native Overlay 3D (CPU ZipDepth + ForwardMesh) profile=" + modelProfile +
                " threads=" + CPU_THREADS + " fp16=" + useFp16Depth + " str=" + strength);
        } catch (RuntimeException e) {
            failAndStop(e.getMessage() != null ? e.getMessage() : e.getClass().getSimpleName());
        }
    }

    boolean disable(boolean immediate) {
        if (!enabled && !exiting) {
            if (immediate && engineHandle != 0L) releaseIdleResources();
            return true;
        }
        if (immediate || !hasValidDepth || depthMix <= 0.01f) {
            shutdownImmediate(true, !immediate);
            return true;
        }
        enabled = false;
        exiting = true;
        notifiedReady = false;
        targetDepthMix = 0f;
        lastMixNs = System.nanoTime();
        return false;
    }

    void onDiscontinuity(int newOutputGen) {
        if (!enabled && !exiting) return;
        lastOutputGen = newOutputGen;
        resetTemporalState(true);
    }

    /**
     * Renders both eyes into the currently bound SBS compositor window surface (_flatOverlay)
     * using the forward-displaced vertex grid + 16-bit hardware Z-buffer.
     */
    void drawForwardMeshStereo(
        int surfaceW, int surfaceH, boolean hasDepthBuffer,
        int heldYTex, int heldUvTex,
        float texelX, float texelY,
        float aspectRatio, float cornerRNorm, float featherWidth, float crop,
        float immersive, float sliderValue, float relightBlend, float outwardPad,
        float blurStrength, float syncPulse, float syncWave
    ) {
        DepthEntry entry = (currentDisplayIdx >= 0 && currentDisplayIdx < DEPTH_RING) ? depthRing[currentDisplayIdx] : null;
        if (entry == null || !entry.valid || entry.depthTex == 0 || meshProg == 0 || meshVbo == 0 || meshIbo == 0) {
            return;
        }
        DepthEntry nextEntry = (currentDisplayNextIdx >= 0 && currentDisplayNextIdx < DEPTH_RING && depthRing[currentDisplayNextIdx].valid && depthRing[currentDisplayNextIdx].depthTex != 0)
            ? depthRing[currentDisplayNextIdx]
            : entry;
        float depthLerpVal = (nextEntry != entry && currentDepthLerp > 0.001f) ? currentDepthLerp : 0f;
        int halfW = surfaceW / 2;
        if (halfW <= 0 || surfaceH <= 0) return;

        try {
            // Ignore any cached feather mask when full opaque quad is requested (fixed venue or virtual env hole).
            boolean hardEdge = featherWidth <= 0f && cornerRNorm <= 0.001f;
            if (!hardEdge) ensureAlphaMaskBaked(aspectRatio, cornerRNorm, featherWidth, crop, immersive, sliderValue, relightBlend, outwardPad);

            glDisable(GL_SCISSOR_TEST);
            glDisable(GL_CULL_FACE);
            glViewport(0, 0, surfaceW, surfaceH);
            glClearColor(0f, 0f, 0f, 0f);
            if (hasDepthBuffer) {
                glDepthMask(true);
                glClearDepthf(1.0f);
                glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT);
                glEnable(GL_DEPTH_TEST);
                glDepthFunc(GL_LEQUAL);
            } else {
                glClear(GL_COLOR_BUFFER_BIT);
            }

            glUseProgram(meshProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GL_TEXTURE_2D, entry.depthTex);
            glUniform1i(meshDepthTex, 0);

            glActiveTexture(GL_TEXTURE1);
            glBindTexture(GL_TEXTURE_2D, cutGuardTexture());
            glUniform1i(meshCutGuardTex, 1);

            glActiveTexture(GL_TEXTURE2);
            glBindTexture(GL_TEXTURE_2D, heldYTex);
            glUniform1i(meshHeldY, 2);

            glActiveTexture(GL_TEXTURE3);
            glBindTexture(GL_TEXTURE_2D, heldUvTex);
            glUniform1i(meshHeldUV, 3);

            glActiveTexture(GL_TEXTURE4);
            glBindTexture(GL_TEXTURE_2D, !hardEdge && alphaMaskTex != 0 ? alphaMaskTex : whiteGuardTexture());
            glUniform1i(meshAlphaMaskTex, 4);

            glActiveTexture(GL_TEXTURE5);
            glBindTexture(GL_TEXTURE_2D, nextEntry.depthTex);
            glUniform1i(meshDepthTexNext, 5);

            glUniform1f(meshDepthLerp, depthLerpVal);
            glUniform1f(meshHalfStrength, 0.5f * strength);
            glUniform1f(meshConv, convergence);
            glUniform1f(meshDepthMix, depthMix);
            glUniform2f(meshTexel, texelX, texelY);
            glUniform1f(meshAspect, aspectRatio);
            glUniform1f(meshBlur, blurStrength);
            glUniform1f(meshSyncPulse, syncPulse);
            glUniform1f(meshSyncWave, syncWave);

            glBindBuffer(GL_ARRAY_BUFFER, meshVbo);
            glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, meshIbo);
            glEnableVertexAttribArray(meshUvAttr);
            glVertexAttribPointer(meshUvAttr, 2, GL_FLOAT, false, 8, 0);

            glEnable(GL_SCISSOR_TEST);
            // Left eye (left half of SBS): near shifts RIGHT (+1.0)
            glViewport(0, 0, halfW, surfaceH);
            glScissor(0, 0, halfW, surfaceH);
            glUniform1f(meshEyeSign, 1.0f);
            glDrawElements(GL_TRIANGLES, meshIndexCount, GL_UNSIGNED_SHORT, 0);

            // Right eye (right half of SBS): near shifts LEFT (-1.0)
            glViewport(halfW, 0, surfaceW - halfW, surfaceH);
            glScissor(halfW, 0, surfaceW - halfW, surfaceH);
            glUniform1f(meshEyeSign, -1.0f);
            glDrawElements(GL_TRIANGLES, meshIndexCount, GL_UNSIGNED_SHORT, 0);
        } finally {
            if (isEs3 && hasDepthBuffer) {
                // Discard on-chip TBDR depth tile so Adreno never writes depth back to DRAM.
                GLES30.glInvalidateFramebuffer(GLES30.GL_FRAMEBUFFER, 1, DEPTH_INVALIDATE_ATTACHMENTS, 0);
            }
            glDisable(GL_DEPTH_TEST);
            glDepthMask(false);
            glDisable(GL_SCISSOR_TEST);
            if (meshUvAttr >= 0) glDisableVertexAttribArray(meshUvAttr);
            glBindBuffer(GL_ARRAY_BUFFER, 0);
            glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, 0);
            glViewport(0, 0, surfaceW, surfaceH);
            glActiveTexture(GL_TEXTURE0);
        }
    }

    /**
     * Runs once per incoming decoded video frame on the GL thread to feed LiteRT CPU depth inference.
     * Assumes an active EGL context (idle surface is fine; offscreen FBOs are used exclusively).
     */
    void onFrameArrived(VideoOutput.Input input, int outputGen) {
        if (!enabled && !exiting) return;
        if (input == null || !input.live || input.width < 64 || input.height < 64 || input.layout != 0) {
            return;
        }

        long nowNs = System.nanoTime();
        try {
            if (enabled && !exiting) {
                // Handle landscape <-> portrait switch seamlessly
                boolean wantPortrait = isPortraitInput(input);
                if (wantPortrait != activePortrait) {
                    boolean wasPresenting = notifiedReady && hasValidDepth;
                    Log.i(TAG, "Orientation switched -> portrait=" + wantPortrait + ", reloading ZipDepth");
                    startEngineForOrientation(wantPortrait);
                    hasValidDepth = false;
                    notifiedReady = false;
                    needsTemporalReset = true;
                    depthMix = 0f;
                    targetDepthMix = 0f;
                    lastCapturedSeq = -1L;
                    lastSubmittedSeq = -1L;
                    if (wasPresenting) {
                        notifyState("paused", backendName, modelProfile, "");
                    }
                }

                // Detect session switch, generation change, or seek discontinuity (>650ms PTS jump)
                boolean genChanged = outputGen != lastOutputGen;
                boolean ptsJump = lastVideoPtsMs >= 0L && input.frameMs >= 0L && Math.abs(input.frameMs - lastVideoPtsMs) > 650L;
                lastOutputGen = outputGen;
                lastVideoPtsMs = input.frameMs;
                if (genChanged || ptsJump) {
                    resetTemporalState(genChanged);
                }

                pollEngineState();
                if (!enabled) return;

                tryDrainPbo(nowNs);
                pollCompletedDepth(input, nowNs);

                boolean blockedBySeek = input.isAwaitingSeekFrame(nowNs);

                // Downsample 4K OES to modelW x modelH whenever worker is ready to accept a new frame.
                boolean workerIdleForCapture = engineState == STATE_READY && !pboPending && inFlightSlot < 0 &&
                    (!hasValidDepth || input.frameSeq != lastSubmittedSeq);
                boolean needCapture = !blockedBySeek && (currRgbSlot < 0 || workerIdleForCapture) &&
                    (input.frameSeq != lastCapturedSeq || outputGen != lastCapturedGen ||
                     input.width != lastCapturedW || input.height != lastCapturedH || currRgbSlot < 0);
                if (needCapture) {
                    int slot = pickFreeRgbSlot();
                    if (slot >= 0) {
                        renderBox4Downsample(input, slot);
                        rgbSmallSeq[slot] = input.frameSeq;
                        rgbSmallPts[slot] = input.frameMs;
                        rgbSmallGen[slot] = outputGen;
                        currRgbSlot = slot;
                        lastCapturedSeq = input.frameSeq;
                        lastCapturedGen = outputGen;
                        lastCapturedW = input.width;
                        lastCapturedH = input.height;
                    }
                }

                maybeKickReadback(input, nowNs);
            }

            advanceDepthMix(nowNs, /*isPlayingFrame=*/true);
        } catch (RuntimeException e) {
            Log.e(TAG, "NativeDepthPipeline error, rolling back to 2D", e);
            failAndStop(e.getMessage() != null ? e.getMessage() : e.getClass().getSimpleName());
        } finally {
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            if (isEs3) GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);
            glActiveTexture(GL_TEXTURE0);
        }
    }

    /**
     * Background GL-thread pump for PBO drain, LiteRT polling, paused-video warmup, and smooth ramp.
     * Returns true ONLY when VideoOutput should redraw _flatOverlay right now.
     */
    boolean pump(VideoOutput.Input input, int outputGen, long lastFlatPresentNs, boolean syncPlayingVideo) {
        if (!enabled && !exiting) return false;
        long nowNs = System.nanoTime();
        boolean shouldRedraw = false;
        try {
            float prevMix = depthMix;
            if (enabled && !exiting) {
                pollEngineState();
                if (!enabled) return true;

                tryDrainPbo(nowNs);
                boolean gotDepth = pollCompletedDepth(input, nowNs);

                if (input != null && input.live && input.layout == 0 && input.width >= 64 && input.height >= 64) {
                    boolean blockedBySeek = input.isAwaitingSeekFrame(nowNs);
                    boolean workerIdle = engineState == STATE_READY && !pboPending && inFlightSlot < 0 &&
                        (!hasValidDepth || input.frameSeq != lastSubmittedSeq);
                    if (!blockedBySeek && (currRgbSlot < 0 || (workerIdle && input.frameSeq != lastCapturedSeq)) && input.frameMs >= 0L) {
                        int slot = pickFreeRgbSlot();
                        if (slot >= 0) {
                            renderBox4Downsample(input, slot);
                            rgbSmallSeq[slot] = input.frameSeq;
                            rgbSmallPts[slot] = input.frameMs;
                            rgbSmallGen[slot] = outputGen;
                            currRgbSlot = slot;
                            lastCapturedSeq = input.frameSeq;
                            lastCapturedGen = outputGen;
                            lastCapturedW = input.width;
                            lastCapturedH = input.height;
                        }
                    }
                    maybeKickReadback(input, nowNs);
                }

                // Only trigger an out-of-band redraw when video is paused or not VSync-paced.
                // During active sync playback, redrawing the displayed frame on depth completion
                // injects phantom back-to-back swaps (<2 ms apart) and causes 11 ms/55 ms cadence judder.
                if (!syncPlayingVideo && gotDepth && (nowNs - lastFlatPresentNs) >= 28_000_000L) {
                    shouldRedraw = true;
                }
            }

            boolean finishedExit = advanceDepthMix(nowNs, /*isPlayingFrame=*/false);
            if (finishedExit) {
                shouldRedraw = true;
            } else if (Math.abs(depthMix - prevMix) > 0.0015f) {
                long minIntervalNs = syncPlayingVideo ? 40_000_000L : 14_000_000L;
                if ((nowNs - lastFlatPresentNs) >= minIntervalNs) {
                    shouldRedraw = true;
                }
            }
        } catch (RuntimeException e) {
            Log.e(TAG, "NativeDepthPipeline pump error, rolling back to 2D", e);
            failAndStop(e.getMessage() != null ? e.getMessage() : e.getClass().getSimpleName());
            return true;
        } finally {
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            if (isEs3) GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);
            glActiveTexture(GL_TEXTURE0);
        }
        return shouldRedraw;
    }

    String formatStatus(float flatVideoHz, int flatWidth, int flatHeight) {
        float exactPct = totalDisplayFrames > 0L ? (100f * totalExactHits / totalDisplayFrames) : 0f;
        float ageAvgMs = totalDisplayFrames > 0L ? ((float) totalAgeSumMs / totalDisplayFrames) : 0f;
        return "active=" + (enabled ? 1 : 0) +
            " ready=" + (hasValidDepth ? 1 : 0) +
            " backend=" + backendName +
            " profile=" + modelProfile +
            " depthHz=" + String.format(java.util.Locale.US, "%.1f", observedDepthHz) +
            " inferMs=" + String.format(java.util.Locale.US, "%.1f", lastInferenceMs) +
            " videoHz=" + String.format(java.util.Locale.US, "%.1f", flatVideoHz) +
            " flatSize=" + flatWidth + "x" + flatHeight +
            " fp16=" + (useFp16Depth ? 1 : 0) +
            " frames=" + completedFrames +
            " mix=" + String.format(java.util.Locale.US, "%.2f", depthMix) +
            " exact=" + String.format(java.util.Locale.US, "%.1f%%", exactPct) +
            " ageAvgMs=" + String.format(java.util.Locale.US, "%.1f", ageAvgMs) +
            " err=" + lastError;
    }

    void dispose() {
        shutdownImmediate(false);
        releaseSizeResources();
        if (cutGuardFbo != 0) { glDeleteFramebuffers(1, new int[]{cutGuardFbo}, 0); cutGuardFbo = 0; }
        if (cutGuardTex != 0) { glDeleteTextures(1, new int[]{cutGuardTex}, 0); cutGuardTex = 0; }
        if (alphaMaskFbo != 0) { glDeleteFramebuffers(1, new int[]{alphaMaskFbo}, 0); alphaMaskFbo = 0; }
        if (alphaMaskTex != 0) { glDeleteTextures(1, new int[]{alphaMaskTex}, 0); alphaMaskTex = 0; }
        alphaMaskValid = false;
        if (neutralWarpTex != 0) { glDeleteTextures(1, new int[]{neutralWarpTex}, 0); neutralWarpTex = 0; }
        if (whiteGuardTex != 0) { glDeleteTextures(1, new int[]{whiteGuardTex}, 0); whiteGuardTex = 0; }
        if (boxProg != 0) { glDeleteProgram(boxProg); boxProg = 0; }
        if (emaProg != 0) { glDeleteProgram(emaProg); emaProg = 0; }
        if (dilateProg != 0) { glDeleteProgram(dilateProg); dilateProg = 0; }
        if (blurXProg != 0) { glDeleteProgram(blurXProg); blurXProg = 0; }
        if (blurYProg != 0) { glDeleteProgram(blurYProg); blurYProg = 0; }
        if (cutProg != 0) { glDeleteProgram(cutProg); cutProg = 0; }
        if (alphaMaskProg != 0) { glDeleteProgram(alphaMaskProg); alphaMaskProg = 0; }
        if (meshProg != 0) { glDeleteProgram(meshProg); meshProg = 0; }
        shadersReady = false;
    }

    // ---- Internal implementation ----

    private static boolean isPortraitInput(VideoOutput.Input input) {
        if (input == null || input.width <= 0 || input.height <= 0) return false;
        return input.aspect() < 1.0f;
    }

    private void startEngineForOrientation(boolean portrait) {
        destroyNativeEngineOnly();
        cancelPendingPbo();
        inFlightSlot = -1;
        inFlightSeq = -1L;
        currRgbSlot = -1;
        depthRefSlot = -1;
        emaPingPong = false;

        activePortrait = portrait;
        modelW = portrait ? PORTRAIT_W : LANDSCAPE_W;
        modelH = portrait ? PORTRAIT_H : LANDSCAPE_H;
        currentDisplayIdx = -1;
        currentDisplayNextIdx = -1;
        currentDepthLerp = 0f;
        lastGuardDisplaySeq = -1L;
        lastGuardDepthSeq = -1L;
        String modelFile = portrait ? PORTRAIT_MODEL : LANDSCAPE_MODEL;
        String cacheKey = portrait ? "zipdepth_320x192_wi8_v2" : "zipdepth_192x320_wi8_v2";
        modelProfile = portrait ? ("Portrait_" + modelW + "x" + modelH) : ("Landscape_" + modelW + "x" + modelH);

        ensureSizeResources(modelW, modelH);

        String libDir = context.getApplicationInfo().nativeLibraryDir;
        if (libDir == null) libDir = "";
        File cacheDirFile = new File(getPrivateCacheRoot(), "depth_cache");
        cacheDirFile.mkdirs();
        String cacheDir = cacheDirFile.getAbsolutePath();

        long h = 0L;
        try (AssetFileDescriptor afd = context.getAssets().openFd("Depth/" + modelFile)) {
            int fd = afd.getParcelFileDescriptor().getFd();
            long off = afd.getStartOffset();
            long len = afd.getLength();
            if (fd >= 0 && len > 0L) {
                h = nativeCreateFromFdAsync(fd, off, len, libDir, cacheDir, cacheKey, 0, 0, CPU_THREADS);
            }
        } catch (IOException e) {
            Log.w(TAG, "openFd failed for Depth/" + modelFile + ", falling back to extraction: " + e.getMessage());
        }

        if (h == 0L) {
            String extracted = extractModelToCache(modelFile);
            h = nativeCreateAsync(extracted, libDir, cacheDir, cacheKey, 0, 0, CPU_THREADS);
        }
        if (h == 0L) {
            throw new IllegalStateException("nativeCreate failed for " + modelFile);
        }

        engineHandle = h;
        engineState = STATE_INITIALIZING;
        backendName = "Initializing";
        nativeGeneration++;
        wakeupRegistered = false;
        if (wakeupCallback != null) {
            try {
                nativeSetWakeupCallback(engineHandle, wakeupCallback);
                wakeupRegistered = true;
            } catch (UnsatisfiedLinkError e) {
                Log.w(TAG, "nativeSetWakeupCallback unavailable, falling back to polling");
            }
        }
    }

    private File getPrivateCacheRoot() {
        File dir = context.getCodeCacheDir();
        if (dir != null) return dir;
        dir = context.getCacheDir();
        return dir != null ? dir : context.getFilesDir();
    }

    private String extractModelToCache(String modelFile) {
        File dir = new File(getPrivateCacheRoot(), "depth_models");
        dir.mkdirs();
        File dst = new File(dir, "v2_" + modelFile);
        if (dst.isFile() && dst.length() > 4_000_000L) return dst.getAbsolutePath();
        File tmp = new File(dir, "v2_" + modelFile + ".tmp");
        try (InputStream in = context.getAssets().open("Depth/" + modelFile);
             FileOutputStream out = new FileOutputStream(tmp)) {
            byte[] buf = new byte[65536];
            int n;
            while ((n = in.read(buf)) > 0) out.write(buf, 0, n);
        } catch (IOException e) {
            throw new IllegalStateException("Failed to extract " + modelFile + ": " + e.getMessage(), e);
        }
        if (dst.exists()) dst.delete();
        if (!tmp.renameTo(dst)) {
            throw new IllegalStateException("Failed to finalize extracted model " + dst);
        }
        return dst.getAbsolutePath();
    }

    private void resetTemporalState(boolean hardReset) {
        needsTemporalReset = true;
        cancelPendingPbo();
        inFlightSlot = -1;
        inFlightSeq = -1L;
        lastInferKickNs = 0L;
        lastSubmittedSeq = -1L;
        lastCapturedSeq = -1L;
        currentDisplayIdx = -1;
        currentDisplayNextIdx = -1;
        currentDepthLerp = 0f;
        lastGuardDisplaySeq = -1L;
        lastGuardDepthSeq = -1L;
        nativeGeneration++;
        if (engineHandle != 0L) {
            nativeResetTemporal(engineHandle, nativeGeneration);
        }
        onSyncWindowReset();
        if (hardReset) {
            boolean wasPresenting = notifiedReady && hasValidDepth;
            hasValidDepth = false;
            notifiedReady = false;
            depthRefSlot = -1;
            currRgbSlot = -1;
            depthMix = 0f;
            targetDepthMix = 0f;
            for (int i = 0; i < DEPTH_RING; i++) {
                depthRing[i].valid = false;
                depthRing[i].seq = -1L;
                depthRing[i].mediaMs = -1L;
                depthRing[i].gen = -1;
            }
            if (wasPresenting && enabled && !exiting) {
                notifyState("paused", backendName, modelProfile, "");
            }
        } else {
            depthMix = Math.min(depthMix, 0.15f);
        }
    }

    private void pollEngineState() {
        if (engineHandle == 0L) return;
        infoStrings[0] = "";
        infoStrings[1] = "";
        int st = nativeGetInfo(engineHandle, infoInts, infoFloats, infoStrings);
        if (st != engineState) {
            engineState = st;
            backendName = (infoStrings[0] != null && !infoStrings[0].isEmpty()) ? infoStrings[0] : "Unknown";
            if (st == STATE_READY) {
                Log.i(TAG, "Native LiteRT ready: backend=" + backendName +
                    " fullGpu=" + infoInts[6] + " in=" + infoInts[1] + "x" + infoInts[2] +
                    " init=" + String.format(java.util.Locale.US, "%.1f", infoFloats[0]) + "ms");
            } else if (st == STATE_ERROR) {
                String err = (infoStrings[1] != null && !infoStrings[1].isEmpty()) ? infoStrings[1] : "LiteRT engine error";
                failAndStop(err);
            }
        }
    }

    private int pickFreeRgbSlot() {
        if (currRgbSlot >= 0 && currRgbSlot != depthRefSlot && currRgbSlot != inFlightSlot && currRgbSlot != pboSlot) {
            return currRgbSlot;
        }
        for (int i = 0; i < RGB_SLOTS; i++) {
            if (i != depthRefSlot && i != inFlightSlot && i != pboSlot) {
                return i;
            }
        }
        return -1;
    }

    private void renderBox4Downsample(VideoOutput.Input input, int slot) {
        glBindFramebuffer(GL_FRAMEBUFFER, rgbSmallFbo[slot]);
        glViewport(0, 0, modelW, modelH);
        glUseProgram(boxProg);
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, input.texture);
        glVertexAttribPointer(boxPos, 2, GL_FLOAT, false, 0, quad);
        glEnableVertexAttribArray(boxPos);
        glUniform1i(boxOes, 0);
        glUniformMatrix4fv(boxTransform, 1, false, input.matrix, 0);
        glUniform2f(boxOutTexel, 1f / modelW, 1f / modelH);
        glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);
    }

    // 38 ms kick-to-kick floor (~26.3 Hz): guarantees 1:1 on 24 fps (41.7 ms) and 25 fps (40.0 ms)
    // without PBO drain latency drift, while keeping 60 fps CPU worker off 100% back-to-back spin.
    private static final long MIN_CPU_INFER_INTERVAL_NS = 38_000_000L;

    private void maybeKickReadback(VideoOutput.Input input, long nowNs) {
        if (engineHandle == 0L || engineState != STATE_READY) return;
        if (currRgbSlot < 0 || pboPending) return;
        if (inFlightSlot >= 0 && (nowNs - inFlightSubmittedNs) > INFLIGHT_TIMEOUT_NS) {
            inFlightSlot = -1;
            inFlightSeq = -1L;
        }
        if (inFlightSlot >= 0) return;

        long seq = rgbSmallSeq[currRgbSlot];
        if (hasValidDepth && seq == lastSubmittedSeq) return;
        if (hasValidDepth && lastInferKickNs > 0L &&
            (nowNs - lastInferKickNs) < MIN_CPU_INFER_INTERVAL_NS) return;

        if (isEs3) {
            int idx = pboNextIdx;
            pboNextIdx ^= 1;
            glBindFramebuffer(GLES30.GL_READ_FRAMEBUFFER, rgbSmallFbo[currRgbSlot]);
            GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, pboIds[idx]);
            glPixelStorei(GLES30.GL_PACK_ALIGNMENT, 1);
            GLES30.glReadPixels(0, 0, modelW, modelH, GL_RGBA, GL_UNSIGNED_BYTE, 0);
            GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            if (pboSync != 0L) {
                GLES30.glDeleteSync(pboSync);
                pboSync = 0L;
            }
            pboSync = GLES30.glFenceSync(GLES30.GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
            glFlush();
            pboPending = true;
            pboActiveIdx = idx;
            pboSlot = currRgbSlot;
            pboFrameSeq = seq;
            pboPtsMs = rgbSmallPts[currRgbSlot];
            pboGen = nativeGeneration;
            pboIssuedNs = nowNs;
        } else {
            int bytes = modelW * modelH * 4;
            if (es2ReadbackBuf == null || es2ReadbackBuf.capacity() != bytes) {
                es2ReadbackBuf = ByteBuffer.allocateDirect(bytes).order(ByteOrder.nativeOrder());
            }
            es2ReadbackBuf.position(0);
            glBindFramebuffer(GL_FRAMEBUFFER, rgbSmallFbo[currRgbSlot]);
            glPixelStorei(GL_PACK_ALIGNMENT, 1);
            glReadPixels(0, 0, modelW, modelH, GL_RGBA, GL_UNSIGNED_BYTE, es2ReadbackBuf);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            int accepted = nativeSubmitRgba(engineHandle, es2ReadbackBuf, modelW, modelH,
                seq, rgbSmallPts[currRgbSlot], nativeGeneration, 0);
            if (accepted == 1) {
                inFlightSlot = currRgbSlot;
                inFlightSeq = seq;
                inFlightSubmittedNs = nowNs;
                lastInferKickNs = nowNs;
                lastSubmittedSeq = seq;
            }
        }
    }

    private void tryDrainPbo(long nowNs) {
        if (!pboPending) return;
        int waitRes = pboSync != 0L
            ? GLES30.glClientWaitSync(pboSync, 0, 0L)
            : GLES30.GL_ALREADY_SIGNALED;
        if (waitRes == GLES30.GL_ALREADY_SIGNALED || waitRes == GLES30.GL_CONDITION_SATISFIED) {
            if (pboSync != 0L) {
                GLES30.glDeleteSync(pboSync);
                pboSync = 0L;
            }
            pboPending = false;
            int slot = pboSlot;
            pboSlot = -1;
            if (engineHandle != 0L && engineState == STATE_READY && pboGen == nativeGeneration && slot >= 0) {
                int byteCount = modelW * modelH * 4;
                GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, pboIds[pboActiveIdx]);
                Buffer mapped = GLES30.glMapBufferRange(
                    GLES30.GL_PIXEL_PACK_BUFFER, 0, byteCount, GLES30.GL_MAP_READ_BIT);
                int accepted = 0;
                if (mapped instanceof ByteBuffer) {
                    accepted = nativeSubmitRgba(
                        engineHandle, (ByteBuffer) mapped, modelW, modelH,
                        pboFrameSeq, pboPtsMs, pboGen, 0);
                }
                GLES30.glUnmapBuffer(GLES30.GL_PIXEL_PACK_BUFFER);
                GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);
                if (accepted == 1) {
                    inFlightSlot = slot;
                    inFlightSeq = pboFrameSeq;
                    inFlightSubmittedNs = nowNs;
                    lastInferKickNs = pboIssuedNs;
                    lastSubmittedSeq = pboFrameSeq;
                }
            }
        } else if (waitRes == GLES30.GL_WAIT_FAILED || (nowNs - pboIssuedNs) > PBO_TIMEOUT_NS) {
            cancelPendingPbo();
        }
    }

    private void cancelPendingPbo() {
        if (pboSync != 0L) {
            if (isEs3) GLES30.glDeleteSync(pboSync);
            pboSync = 0L;
        }
        pboPending = false;
        pboSlot = -1;
    }

    private boolean pollCompletedDepth(VideoOutput.Input input, long nowNs) {
        if (engineHandle == 0L || engineState != STATE_READY || depthUploadBuf == null) return false;
        int got = nativeTryAcquireDepth(
            engineHandle, depthUploadBuf, useFp16Depth ? 1 : 0,
            metaLongs, metaInts, metaFloats);
        if (got != 1) return false;

        int matchedSlot = inFlightSlot;
        long seq = metaLongs[0];
        int gen = metaInts[0];
        int w = metaInts[1];
        int h = metaInts[2];
        int sceneCut = metaInts[3];
        inFlightSlot = -1;
        inFlightSeq = -1L;

        if (gen != nativeGeneration || w != modelW || h != modelH) return false;

        // Strict frame-seq match: NEVER pair a timed-out/stale depth result with currRgbSlot!
        if (matchedSlot < 0 || rgbSmallSeq[matchedSlot] != seq) {
            matchedSlot = -1;
            for (int i = 0; i < RGB_SLOTS; i++) {
                if (rgbSmallSeq[i] == seq && rgbSmallTex[i] != 0) {
                    matchedSlot = i;
                    break;
                }
            }
        }
        if (matchedSlot < 0) return false;

        // 1. Upload 123 KB FP16 (or 61 KB R8) depth map into rawDepthTex (upright top-down)
        depthUploadBuf.position(0);
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GL_TEXTURE_2D, rawDepthTex);
        glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
        if (useFp16Depth) {
            glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, w, h, GLES30.GL_RED, GLES30.GL_HALF_FLOAT, depthUploadBuf);
        } else {
            int uploadFmt = isEs3 ? GLES30.GL_RED : GL_LUMINANCE;
            glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, w, h, uploadFmt, GL_UNSIGNED_BYTE, depthUploadBuf);
        }

        // 2. Pass 0: Motion-gated temporal EMA
        int prevIdx = emaPingPong ? 1 : 0;
        int nextIdx = emaPingPong ? 0 : 1;
        boolean resetEma = needsTemporalReset || !hasValidDepth || sceneCut != 0 || depthRefSlot < 0;
        int prevRgbTexId = (depthRefSlot >= 0 && rgbSmallTex[depthRefSlot] != 0)
            ? rgbSmallTex[depthRefSlot]
            : rgbSmallTex[matchedSlot];

        glBindFramebuffer(GL_FRAMEBUFFER, emaDepthFbo[nextIdx]);
        glViewport(0, 0, w, h);
        glUseProgram(emaProg);
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GL_TEXTURE_2D, rawDepthTex);
        glActiveTexture(GL_TEXTURE1);
        glBindTexture(GL_TEXTURE_2D, emaDepthTex[prevIdx]);
        glActiveTexture(GL_TEXTURE2);
        glBindTexture(GL_TEXTURE_2D, rgbSmallTex[matchedSlot]);
        glActiveTexture(GL_TEXTURE3);
        glBindTexture(GL_TEXTURE_2D, prevRgbTexId);
        glVertexAttribPointer(emaPos, 2, GL_FLOAT, false, 0, quad);
        glEnableVertexAttribArray(emaPos);
        glUniform1i(emaCurr, 0);
        glUniform1i(emaPrev, 1);
        glUniform1i(emaRgb, 2);
        glUniform1i(emaPrevRgb, 3);
        glUniform2f(emaTexel, 1f / w, 1f / h);
        glUniform1f(emaReset, resetEma ? 1f : 0f);
        glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);

        emaPingPong = !emaPingPong;
        int emaOutTex = emaDepthTex[nextIdx];
        depthRefSlot = matchedSlot;
        needsTemporalReset = false;

        // 3. Pass 1: Mild 3x3 foreground edge dilation
        glBindFramebuffer(GL_FRAMEBUFFER, dilatedDepthFbo);
        glViewport(0, 0, w, h);
        glUseProgram(dilateProg);
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GL_TEXTURE_2D, emaOutTex);
        glVertexAttribPointer(dilatePos, 2, GL_FLOAT, false, 0, quad);
        glEnableVertexAttribArray(dilatePos);
        glUniform1i(dilateDepth, 0);
        glUniform2f(dilateTexel, 1f / w, 1f / h);
        glUniform1f(dilateFgDil, DEFAULT_FG_DILATION);
        glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);

        // 4. Pass 2: Zhang & Tam separable asymmetric Gaussian X
        float sigmaX = activePortrait ? 2.2f : 3.0f;
        float sigmaY = activePortrait ? 6.5f : 4.5f;
        glBindFramebuffer(GL_FRAMEBUFFER, blurTmpFbo);
        glViewport(0, 0, w, h);
        glUseProgram(blurXProg);
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GL_TEXTURE_2D, dilatedDepthTex);
        glVertexAttribPointer(blurXPos, 2, GL_FLOAT, false, 0, quad);
        glEnableVertexAttribArray(blurXPos);
        glUniform1i(blurXDepth, 0);
        glUniform2f(blurXTexel, 1f / w, 1f / h);
        glUniform1f(blurXInvTwoSig2, 0.5f / (sigmaX * sigmaX));
        glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);

        // 5. Pass 3: Separable Gaussian Y + screen-border convergence taper directly into oldest ring entry
        int writeIdx = pickDepthWriteSlot();
        DepthEntry entry = depthRing[writeIdx];
        glBindFramebuffer(GL_FRAMEBUFFER, entry.depthFbo);
        glViewport(0, 0, w, h);
        glUseProgram(blurYProg);
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GL_TEXTURE_2D, blurTmpTex);
        glVertexAttribPointer(blurYPos, 2, GL_FLOAT, false, 0, quad);
        glEnableVertexAttribArray(blurYPos);
        glUniform1i(blurYDepth, 0);
        glUniform2f(blurYTexel, 1f / w, 1f / h);
        glUniform1f(blurYInvTwoSig2, 0.5f / (sigmaY * sigmaY));
        glUniform1f(blurYConv, convergence);
        glUniform1f(blurYTaperX, DEFAULT_BORDER_TAPER_X);
        glUniform1f(blurYTaperY, DEFAULT_BORDER_TAPER_Y);
        glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);

        // Copy exact-frame reference RGB into entry.refTex for the 1x1 scene-cut guard
        if (entry.refTex != 0 && rgbSmallFbo[matchedSlot] != 0) {
            glBindFramebuffer(GL_FRAMEBUFFER, rgbSmallFbo[matchedSlot]);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GL_TEXTURE_2D, entry.refTex);
            glCopyTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, 0, 0, w, h);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
        }
        entry.seq = seq;
        entry.mediaMs = rgbSmallPts[matchedSlot];
        entry.gen = nativeGeneration;
        entry.sceneCut = (sceneCut != 0);
        entry.valid = entry.depthTex != 0 && entry.refTex != 0;

        if (hasValidDepth && nowNs > lastDepthCompletedNs + 1_000_000L) {
            float instantHz = 1e9f / (nowNs - lastDepthCompletedNs);
            observedDepthHz = observedDepthHz <= 0.01f ? instantHz : (observedDepthHz * 0.75f + instantHz * 0.25f);
        }
        hasValidDepth = true;
        lastDepthCompletedNs = nowNs;
        lastInferenceMs = metaFloats[0];
        completedFrames++;
        targetDepthMix = 1f;

        if (!notifiedReady) {
            notifiedReady = true;
            notifyState("ready", backendName, modelProfile, "");
        }
        return true;
    }

    private int pickDepthWriteSlot() {
        for (int i = 0; i < DEPTH_RING; i++) {
            if (i != currentDisplayIdx && i != currentDisplayNextIdx && (!depthRing[i].valid || depthRing[i].gen != nativeGeneration)) {
                return i;
            }
        }
        int best = -1;
        long oldestSeq = Long.MAX_VALUE;
        for (int i = 0; i < DEPTH_RING; i++) {
            if (i == currentDisplayIdx || i == currentDisplayNextIdx) continue;
            if (depthRing[i].seq < oldestSeq) {
                oldestSeq = depthRing[i].seq;
                best = i;
            }
        }
        return best >= 0 ? best : 0;
    }

    private void drainCutGuardPbo() {
        if (!cutPboPending || !isEs3 || cutPboId == 0) return;
        int waitRes = cutPboSync != 0L
            ? GLES30.glClientWaitSync(cutPboSync, 0, 0L)
            : GLES30.GL_ALREADY_SIGNALED;
        if (waitRes == GLES30.GL_ALREADY_SIGNALED || waitRes == GLES30.GL_CONDITION_SATISFIED) {
            if (cutPboSync != 0L) {
                GLES30.glDeleteSync(cutPboSync);
                cutPboSync = 0L;
            }
            cutPboPending = false;
            GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, cutPboId);
            Buffer mapped = GLES30.glMapBufferRange(GLES30.GL_PIXEL_PACK_BUFFER, 0, 4, GLES30.GL_MAP_READ_BIT);
            if (mapped instanceof ByteBuffer) {
                ByteBuffer bb = (ByteBuffer) mapped;
                int g = bb.get(0) & 0xFF;
                if (g < 253) winGuardLow++;
            }
            GLES30.glUnmapBuffer(GLES30.GL_PIXEL_PACK_BUFFER);
            GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);
        } else if (waitRes == GLES30.GL_WAIT_FAILED) {
            cancelCutPbo();
        }
    }

    private void cancelCutPbo() {
        if (cutPboSync != 0L) {
            if (isEs3) GLES30.glDeleteSync(cutPboSync);
            cutPboSync = 0L;
        }
        cutPboPending = false;
    }

    private void renderCutGuardHeld(int heldYTex, int refRgbTex, boolean sameFrame) {
        if (heldYTex == 0 || refRgbTex == 0 || cutGuardFbo == 0) return;
        drainCutGuardPbo();
        glBindFramebuffer(GL_FRAMEBUFFER, cutGuardFbo);
        glViewport(0, 0, 1, 1);
        glUseProgram(cutProg);
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GL_TEXTURE_2D, heldYTex);
        glActiveTexture(GL_TEXTURE1);
        glBindTexture(GL_TEXTURE_2D, refRgbTex);
        glVertexAttribPointer(cutPos, 2, GL_FLOAT, false, 0, quad);
        glEnableVertexAttribArray(cutPos);
        glUniform1i(cutHeldY, 0);
        glUniform1i(cutRefRgb, 1);
        glUniform2f(cutModelTexel, 1f / Math.max(1, modelW), 1f / Math.max(1, modelH));
        glUniform1f(cutSameFrame, sameFrame ? 1f : 0f);
        glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);

        if (!sameFrame && isEs3 && cutPboId != 0 && !cutPboPending) {
            GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, cutPboId);
            glPixelStorei(GLES30.GL_PACK_ALIGNMENT, 1);
            GLES30.glReadPixels(0, 0, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, 0);
            GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);
            cutPboSync = GLES30.glFenceSync(GLES30.GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
            cutPboPending = true;
        }
        glBindFramebuffer(GL_FRAMEBUFFER, 0);
    }

    void prepareDisplay(long seq, long mediaMs, int heldYTex, int slotsCount, int queuedCount,
                        long presentedTotal, long droppedTotal, long overflowTotal,
                        int syncDelayMs, boolean audioActive) {
        if (!enabled && !exiting) return;
        drainCutGuardPbo();

        int exactIdx = -1;
        int bestIdx = -1;
        long bestDiff = Long.MAX_VALUE;
        long bestSeq = Long.MAX_VALUE;
        int prevIdx = -1;
        long prevPts = Long.MIN_VALUE;
        int nextIdx = -1;
        long nextPts = Long.MAX_VALUE;
        for (int i = 0; i < DEPTH_RING; i++) {
            DepthEntry e = depthRing[i];
            if (!e.valid || e.gen != nativeGeneration || e.depthTex == 0) continue;
            if (e.seq == seq) {
                exactIdx = i;
                bestIdx = i;
                bestDiff = 0L;
                bestSeq = e.seq;
                break;
            }
            long diff = (mediaMs >= 0L && e.mediaMs >= 0L) ? Math.abs(e.mediaMs - mediaMs) : (Long.MAX_VALUE - 1L);
            if (diff < bestDiff || (diff == bestDiff && e.seq < bestSeq)) {
                bestDiff = diff;
                bestSeq = e.seq;
                bestIdx = i;
            }
            if (mediaMs >= 0L && e.mediaMs >= 0L) {
                if (e.mediaMs <= mediaMs && (e.mediaMs > prevPts || (e.mediaMs == prevPts && (prevIdx < 0 || e.seq > depthRing[prevIdx].seq)))) {
                    prevPts = e.mediaMs;
                    prevIdx = i;
                }
                if (e.mediaMs >= mediaMs && (e.mediaMs < nextPts || (e.mediaMs == nextPts && (nextIdx < 0 || e.seq < depthRing[nextIdx].seq)))) {
                    nextPts = e.mediaMs;
                    nextIdx = i;
                }
            }
        }

        if (exactIdx >= 0) {
            currentDisplayIdx = exactIdx;
            currentDisplayNextIdx = exactIdx;
            currentDepthLerp = 0f;
        } else if (prevIdx >= 0 && nextIdx >= 0 && prevIdx != nextIdx) {
            long spanMs = depthRing[nextIdx].mediaMs - depthRing[prevIdx].mediaMs;
            if (spanMs > 0L && spanMs <= MAX_DEPTH_INTERP_SPAN_MS && !depthRing[nextIdx].sceneCut) {
                currentDisplayIdx = prevIdx;
                currentDisplayNextIdx = nextIdx;
                currentDepthLerp = Math.max(0f, Math.min(1f, (float) (mediaMs - depthRing[prevIdx].mediaMs) / (float) spanMs));
                winInterpHits++;
            } else {
                currentDisplayIdx = bestIdx;
                currentDisplayNextIdx = bestIdx;
                currentDepthLerp = 0f;
            }
        } else {
            currentDisplayIdx = bestIdx;
            currentDisplayNextIdx = bestIdx;
            currentDepthLerp = 0f;
        }

        long nowNs = System.nanoTime();
        if (currentDisplayIdx >= 0) {
            DepthEntry matched = (currentDepthLerp > 0.5f && currentDisplayNextIdx >= 0)
                ? depthRing[currentDisplayNextIdx]
                : depthRing[currentDisplayIdx];
            if (seq != lastGuardDisplaySeq || matched.seq != lastGuardDepthSeq) {
                renderCutGuardHeld(heldYTex, matched.refTex, seq == matched.seq);
                lastGuardDisplaySeq = seq;
                lastGuardDepthSeq = matched.seq;
            }
            long ageMs = (matched.seq == seq) ? 0L : (mediaMs >= 0L && matched.mediaMs >= 0L ? Math.abs(matched.mediaMs - mediaMs) : 0L);
            totalDisplayFrames++;
            winDisplayFrames++;
            if (matched.seq == seq) {
                totalExactHits++;
                winExactHits++;
            }
            totalAgeSumMs += ageMs;
            winAgeSumMs += ageMs;
            if ((nowNs - syncStatsStartNs) >= 1_000_000_000L && ageMs > winAgeMaxMs) {
                winAgeMaxMs = ageMs;
            }
        }

        if (nowNs - lastTelemetryNs >= TELEMETRY_INTERVAL_NS) {
            lastTelemetryNs = nowNs;
            long dPres = Math.max(0L, presentedTotal - lastTelemetryPresented);
            long dDrop = Math.max(0L, droppedTotal - lastTelemetryDropped);
            long dOver = Math.max(0L, overflowTotal - lastTelemetryOverflow);
            lastTelemetryPresented = presentedTotal;
            lastTelemetryDropped = droppedTotal;
            lastTelemetryOverflow = overflowTotal;
            float exactPct = winDisplayFrames > 0L ? (100f * winExactHits / winDisplayFrames) : 0f;
            float ageAvgMs = winDisplayFrames > 0L ? ((float) winAgeSumMs / winDisplayFrames) : 0f;
            double paceAvgMs = winPaceSamples > 0L ? (winPaceSumMs / winPaceSamples) : 0.0;
            Log.i(TAG, "Overlay3DSync: delayMs=" + syncDelayMs +
                " slots=" + slotsCount +
                " queued=" + queuedCount +
                " presented=" + dPres +
                " swaps=" + winSwapCount +
                " dblSwap=" + winDoubleSwapCount +
                " dropped=" + dDrop +
                " overflow=" + dOver +
                " exact=" + String.format(java.util.Locale.US, "%.1f%%", exactPct) +
                " interp=" + winInterpHits +
                " ageAvgMs=" + String.format(java.util.Locale.US, "%.1f", ageAvgMs) +
                " ageMaxMs=" + winAgeMaxMs +
                " paceAvgMs=" + String.format(java.util.Locale.US, "%.1f", paceAvgMs) +
                " paceMaxMs=" + String.format(java.util.Locale.US, "%.1f", winPaceAbsMaxMs) +
                " guardLow=" + winGuardLow +
                " depthHz=" + String.format(java.util.Locale.US, "%.1f", observedDepthHz) +
                " inferMs=" + String.format(java.util.Locale.US, "%.1f", lastInferenceMs) +
                " audioActive=" + (audioActive ? 1 : 0));
            winDisplayFrames = 0L;
            winExactHits = 0L;
            winInterpHits = 0L;
            winAgeSumMs = 0L;
            winAgeMaxMs = 0L;
            winGuardLow = 0L;
            winSwapCount = 0L;
            winDoubleSwapCount = 0L;
            winPaceSamples = 0L;
            winPaceSumMs = 0.0;
            winPaceAbsMaxMs = 0.0;
        }
        glActiveTexture(GL_TEXTURE0);
    }

    private boolean advanceDepthMix(long nowNs, boolean isPlayingFrame) {
        if (lastMixNs == 0L) lastMixNs = nowNs;
        float dt = Math.max(0f, Math.min(0.05f, (nowNs - lastMixNs) * 1e-9f));
        lastMixNs = nowNs;

        if (exiting) {
            targetDepthMix = 0f;
            depthMix = Math.max(0f, depthMix - dt * 5.5f);
            if (depthMix <= 0.001f) {
                shutdownImmediate(true, true);
                return true;
            }
            return false;
        }
        if (!enabled || !hasValidDepth) {
            depthMix = 0f;
            return false;
        }
        boolean stale = isPlayingFrame && lastDepthCompletedNs > 0L && (nowNs - lastDepthCompletedNs) > STALE_DEPTH_NS;
        targetDepthMix = stale ? 0f : 1f;
        float rate = targetDepthMix > depthMix ? 4.0f : 5.0f;
        float step = dt * rate;
        if (depthMix < targetDepthMix) depthMix = Math.min(targetDepthMix, depthMix + step);
        else if (depthMix > targetDepthMix) depthMix = Math.max(targetDepthMix, depthMix - step);
        return false;
    }

    void failAndStop(String reason) {
        lastError = reason != null ? reason : "Unknown depth error";
        Log.e(TAG, "On-device 3D failed, rolling back to 2D: " + lastError);
        shutdownImmediate(false);
        notifyState("error", backendName, modelProfile, lastError);
    }

    private void shutdownImmediate(boolean notifyOff) {
        shutdownImmediate(notifyOff, false);
    }

    private void shutdownImmediate(boolean notifyOff, boolean keepWarmEngine) {
        boolean wasActive = enabled || exiting || notifiedReady || (!keepWarmEngine && engineHandle != 0L);
        enabled = false;
        exiting = false;
        hasValidDepth = false;
        notifiedReady = false;
        depthMix = 0f;
        targetDepthMix = 0f;
        currentDisplayIdx = -1;
        currentDisplayNextIdx = -1;
        currentDepthLerp = 0f;
        lastGuardDisplaySeq = -1L;
        lastGuardDepthSeq = -1L;
        currRgbSlot = -1;
        depthRefSlot = -1;
        inFlightSlot = -1;
        inFlightSeq = -1L;
        lastInferKickNs = 0L;
        lastCapturedSeq = -1L;
        lastSubmittedSeq = -1L;
        for (int i = 0; i < RGB_SLOTS; i++) {
            rgbSmallSeq[i] = -1L;
            rgbSmallPts[i] = -1L;
            rgbSmallGen[i] = -1;
        }
        for (int i = 0; i < DEPTH_RING; i++) {
            depthRing[i].valid = false;
            depthRing[i].seq = -1L;
            depthRing[i].mediaMs = -1L;
            depthRing[i].gen = -1;
        }
        cancelPendingPbo();
        cancelCutPbo();
        boolean keptWarm = keepWarmEngine && engineHandle != 0L
            && (engineState == STATE_READY || engineState == STATE_INITIALIZING);
        if (keptWarm) {
            nativeGeneration++;
            nativeResetTemporal(engineHandle, nativeGeneration);
        } else {
            destroyNativeEngineOnly();
            backendName = "None";
            modelProfile = "None";
            engineState = STATE_SHUTDOWN;
        }
        if (notifyOff && wasActive) {
            notifyState("off", "None", "None", "");
        }
    }

    void releaseIdleResources() {
        if (enabled || exiting) return;
        destroyNativeEngineOnly();
        releaseSizeResources();
        backendName = "None";
        modelProfile = "None";
    }

    private void destroyNativeEngineOnly() {
        wakeupRegistered = false;
        final long handle = engineHandle;
        engineHandle = 0L;
        engineState = STATE_SHUTDOWN;
        if (handle != 0L) {
            try {
                nativeSetWakeupCallback(handle, null);
            } catch (UnsatisfiedLinkError ignored) {}
            DESTROY_EXECUTOR.execute(() -> {
                try {
                    nativeDestroy(handle);
                } catch (Throwable t) {
                    Log.w(TAG, "Async nativeDestroy error", t);
                }
            });
        }
    }

    private void notifyState(String state, String backend, String profile, String detail) {
        if (listener != null) {
            listener.onDepthStateChanged(state, backend, profile, detail);
        }
    }

    // ---- GLES Resource Management ----

    private void ensureFallbackTextures() {
        if (neutralWarpTex == 0) {
            neutralWarpTex = create1x1RgbaTex((byte) 0, (byte) 0, (byte) 0, (byte) 255);
        }
        if (whiteGuardTex == 0) {
            whiteGuardTex = create1x1RgbaTex((byte) 255, (byte) 255, (byte) 255, (byte) 255);
        }
    }

    private static int create1x1RgbaTex(byte r, byte g, byte b, byte a) {
        int[] ids = new int[1];
        glGenTextures(1, ids, 0);
        int id = ids[0];
        glBindTexture(GL_TEXTURE_2D, id);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        ByteBuffer px = ByteBuffer.allocateDirect(4);
        px.put(r).put(g).put(b).put(a).position(0);
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, 1, 1, 0, GL_RGBA, GL_UNSIGNED_BYTE, px);
        return id;
    }

    private void ensureShaders() {
        if (shadersReady) return;
        boxProg = linkProgram(QUAD_VS, BOX4_FS);
        boxPos = glGetAttribLocation(boxProg, "aPosition");
        boxOes = glGetUniformLocation(boxProg, "uOesTex");
        boxTransform = glGetUniformLocation(boxProg, "uTransform");
        boxOutTexel = glGetUniformLocation(boxProg, "uOutTexel");

        emaProg = linkProgram(QUAD_VS, EMA_FS);
        emaPos = glGetAttribLocation(emaProg, "aPosition");
        emaCurr = glGetUniformLocation(emaProg, "uCurrDepth");
        emaPrev = glGetUniformLocation(emaProg, "uPrevDepth");
        emaRgb = glGetUniformLocation(emaProg, "uRgbTex");
        emaPrevRgb = glGetUniformLocation(emaProg, "uPrevRgbTex");
        emaTexel = glGetUniformLocation(emaProg, "uTexel");
        emaReset = glGetUniformLocation(emaProg, "uResetTemporal");

        dilateProg = linkProgram(QUAD_VS, DILATE_FS);
        dilatePos = glGetAttribLocation(dilateProg, "aPosition");
        dilateDepth = glGetUniformLocation(dilateProg, "uDepthTex");
        dilateTexel = glGetUniformLocation(dilateProg, "uTexel");
        dilateFgDil = glGetUniformLocation(dilateProg, "uFgDilation");

        blurXProg = linkProgram(QUAD_VS, BLUR_X_FS);
        blurXPos = glGetAttribLocation(blurXProg, "aPosition");
        blurXDepth = glGetUniformLocation(blurXProg, "uDepthTex");
        blurXTexel = glGetUniformLocation(blurXProg, "uTexel");
        blurXInvTwoSig2 = glGetUniformLocation(blurXProg, "uInvTwoSigma2");

        blurYProg = linkProgram(QUAD_VS, BLUR_Y_FS);
        blurYPos = glGetAttribLocation(blurYProg, "aPosition");
        blurYDepth = glGetUniformLocation(blurYProg, "uDepthTex");
        blurYTexel = glGetUniformLocation(blurYProg, "uTexel");
        blurYInvTwoSig2 = glGetUniformLocation(blurYProg, "uInvTwoSigma2");
        blurYConv = glGetUniformLocation(blurYProg, "uConvergence");
        blurYTaperX = glGetUniformLocation(blurYProg, "uBorderTaperX");
        blurYTaperY = glGetUniformLocation(blurYProg, "uBorderTaperY");

        cutProg = linkProgram(QUAD_VS, CUT_HELD_FS);
        cutPos = glGetAttribLocation(cutProg, "aPosition");
        cutHeldY = glGetUniformLocation(cutProg, "uHeldY");
        cutRefRgb = glGetUniformLocation(cutProg, "uRefRgb");
        cutModelTexel = glGetUniformLocation(cutProg, "uModelTexel");
        cutSameFrame = glGetUniformLocation(cutProg, "uSameFrame");

        alphaMaskProg = linkProgram(QUAD_VS, ALPHA_MASK_FS);
        maskPos = glGetAttribLocation(alphaMaskProg, "aPosition");
        maskAspect = glGetUniformLocation(alphaMaskProg, "uAspectRatio");
        maskCorner = glGetUniformLocation(alphaMaskProg, "uCornerRNorm");
        maskFeather = glGetUniformLocation(alphaMaskProg, "uFeatherWidth");
        maskCrop = glGetUniformLocation(alphaMaskProg, "uCrop");
        maskImmersive = glGetUniformLocation(alphaMaskProg, "uImmersive");
        maskSlider = glGetUniformLocation(alphaMaskProg, "uSliderValue");
        maskRelight = glGetUniformLocation(alphaMaskProg, "uRelightBlend");
        maskOutwardPad = glGetUniformLocation(alphaMaskProg, "uOutwardPad");

        if (isEs3) {
            meshProg = linkProgram(MESH_VS, MESH_FS);
            meshUvAttr = glGetAttribLocation(meshProg, "aUv");
            meshDepthTex = glGetUniformLocation(meshProg, "uDepthTex");
            meshDepthTexNext = glGetUniformLocation(meshProg, "uDepthTexNext");
            meshDepthLerp = glGetUniformLocation(meshProg, "uDepthLerp");
            meshCutGuardTex = glGetUniformLocation(meshProg, "uCutGuardTex");
            meshEyeSign = glGetUniformLocation(meshProg, "uEyeSign");
            meshHalfStrength = glGetUniformLocation(meshProg, "uHalfStrength");
            meshConv = glGetUniformLocation(meshProg, "uConvergence");
            meshDepthMix = glGetUniformLocation(meshProg, "uDepthMix");
            meshHeldY = glGetUniformLocation(meshProg, "uHeldY");
            meshHeldUV = glGetUniformLocation(meshProg, "uHeldUV");
            meshAlphaMaskTex = glGetUniformLocation(meshProg, "uAlphaMaskTex");
            meshTexel = glGetUniformLocation(meshProg, "uTexel");
            meshAspect = glGetUniformLocation(meshProg, "uAspectRatio");
            meshBlur = glGetUniformLocation(meshProg, "uBlurStrength");
            meshSyncPulse = glGetUniformLocation(meshProg, "uSyncPulse");
            meshSyncWave = glGetUniformLocation(meshProg, "uSyncWave");
        }

        shadersReady = true;
    }

    private void ensureAlphaMaskBaked(
        float aspectRatio, float cornerRNorm, float featherWidth, float crop,
        float immersive, float sliderValue, float relightBlend, float outwardPad
    ) {
        if (alphaMaskProg == 0) return;
        if (alphaMaskTex == 0 || alphaMaskFbo == 0) {
            int intFmt = isEs3 ? GLES30.GL_R8 : GL_RGBA;
            int fmt = isEs3 ? GLES30.GL_RED : GL_RGBA;
            alphaMaskTex = create2dTex(ALPHA_MASK_SIZE, ALPHA_MASK_SIZE, intFmt, fmt, GL_UNSIGNED_BYTE);
            int[] fbos = new int[1];
            glGenFramebuffers(1, fbos, 0);
            alphaMaskFbo = fbos[0];
            glBindFramebuffer(GL_FRAMEBUFFER, alphaMaskFbo);
            glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, alphaMaskTex, 0);
            if (glCheckFramebufferStatus(GL_FRAMEBUFFER) != GL_FRAMEBUFFER_COMPLETE) {
                glBindFramebuffer(GL_FRAMEBUFFER, 0);
                glDeleteFramebuffers(1, new int[]{alphaMaskFbo}, 0);
                glDeleteTextures(1, new int[]{alphaMaskTex}, 0);
                alphaMaskFbo = 0;
                alphaMaskTex = 0;
                return;
            }
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            alphaMaskValid = false;
        }
        if (alphaMaskValid
            && Math.abs(aspectRatio - bakedMaskAspect) < 1e-4f
            && Math.abs(cornerRNorm - bakedMaskCorner) < 1e-4f
            && Math.abs(featherWidth - bakedMaskFeather) < 1e-4f
            && Math.abs(crop - bakedMaskCrop) < 1e-4f
            && Math.abs(immersive - bakedMaskImmersive) < 1e-4f
            && Math.abs(sliderValue - bakedMaskSlider) < 1e-4f
            && Math.abs(relightBlend - bakedMaskRelight) < 1e-4f
            && Math.abs(outwardPad - bakedMaskOutwardPad) < 1e-4f) {
            return;
        }
        glDisable(GL_SCISSOR_TEST);
        glDisable(GL_DEPTH_TEST);
        glDepthMask(false);
        glBindFramebuffer(GL_FRAMEBUFFER, alphaMaskFbo);
        glViewport(0, 0, ALPHA_MASK_SIZE, ALPHA_MASK_SIZE);
        glUseProgram(alphaMaskProg);
        glBindBuffer(GL_ARRAY_BUFFER, 0);
        glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, 0);
        glVertexAttribPointer(maskPos, 2, GL_FLOAT, false, 0, quad);
        glEnableVertexAttribArray(maskPos);
        glUniform1f(maskAspect, aspectRatio);
        glUniform1f(maskCorner, cornerRNorm);
        glUniform1f(maskFeather, featherWidth);
        glUniform1f(maskCrop, crop);
        glUniform1f(maskImmersive, immersive);
        glUniform1f(maskSlider, sliderValue);
        glUniform1f(maskRelight, relightBlend);
        glUniform1f(maskOutwardPad, outwardPad);
        glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);
        glDisableVertexAttribArray(maskPos);
        glBindFramebuffer(GL_FRAMEBUFFER, 0);

        bakedMaskAspect = aspectRatio;
        bakedMaskCorner = cornerRNorm;
        bakedMaskFeather = featherWidth;
        bakedMaskCrop = crop;
        bakedMaskImmersive = immersive;
        bakedMaskSlider = sliderValue;
        bakedMaskRelight = relightBlend;
        bakedMaskOutwardPad = outwardPad;
        alphaMaskValid = true;
    }

    private void ensureSizeResources(int w, int h) {
        if (sizeResourcesReady && allocModelW == w && allocModelH == h && allocPortrait == activePortrait) {
            for (int i = 0; i < RGB_SLOTS; i++) {
                rgbSmallSeq[i] = -1L;
                rgbSmallPts[i] = -1L;
                rgbSmallGen[i] = -1;
            }
            for (int i = 0; i < DEPTH_RING; i++) {
                depthRing[i].seq = -1L;
                depthRing[i].mediaMs = -1L;
                depthRing[i].gen = -1;
                depthRing[i].valid = false;
            }
            if (cutGuardFbo != 0) {
                glBindFramebuffer(GL_FRAMEBUFFER, cutGuardFbo);
                glClearColor(1f, 1f, 1f, 1f);
                glClear(GL_COLOR_BUFFER_BIT);
                glBindFramebuffer(GL_FRAMEBUFFER, 0);
            }
            return;
        }
        releaseSizeResources();

        // 1. 6-slot RGBA8 small-RGB ring + 10-slot depth-ring refRgb textures
        glGenTextures(RGB_SLOTS, rgbSmallTex, 0);
        glGenFramebuffers(RGB_SLOTS, rgbSmallFbo, 0);
        for (int i = 0; i < RGB_SLOTS; i++) {
            rgbSmallSeq[i] = -1L;
            rgbSmallPts[i] = -1L;
            rgbSmallGen[i] = -1;
            glBindTexture(GL_TEXTURE_2D, rgbSmallTex[i]);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
            glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, w, h, 0, GL_RGBA, GL_UNSIGNED_BYTE, null);
            glBindFramebuffer(GL_FRAMEBUFFER, rgbSmallFbo[i]);
            glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, rgbSmallTex[i], 0);
            int status = glCheckFramebufferStatus(GL_FRAMEBUFFER);
            if (status != GL_FRAMEBUFFER_COMPLETE) {
                glBindFramebuffer(GL_FRAMEBUFFER, 0);
                throw new IllegalStateException("rgbSmall FBO incomplete: 0x" + Integer.toHexString(status));
            }
        }
        for (int i = 0; i < DEPTH_RING; i++) {
            DepthEntry e = depthRing[i];
            e.refTex = create2dTex(w, h, GL_RGBA, GL_RGBA, GL_UNSIGNED_BYTE);
            e.seq = -1L;
            e.mediaMs = -1L;
            e.gen = -1;
            e.valid = false;
        }

        // 2. Model-res depth conditioning & ring FBOs (prefer GL_R16F, fall back to GL_R8)
        useFp16Depth = isEs3 && tryAllocateDepthTargets(w, h, true);
        if (!useFp16Depth) {
            releaseDepthTargetsOnly();
            if (!tryAllocateDepthTargets(w, h, false)) {
                throw new IllegalStateException("Failed to allocate depth FBOs for " + w + "x" + h);
            }
        }
        int depthBufBytes = w * h * (useFp16Depth ? 2 : 1);
        depthUploadBuf = ByteBuffer.allocateDirect(depthBufBytes).order(ByteOrder.nativeOrder());

        // 3. Static forward-displaced mesh VBO + IBO (192x108 landscape or 108x192 portrait)
        int cols = activePortrait ? MESH_PORTRAIT_COLS : MESH_LANDSCAPE_COLS;
        int rows = activePortrait ? MESH_PORTRAIT_ROWS : MESH_LANDSCAPE_ROWS;
        allocateMeshGrid(cols, rows);

        // 4. Global 1x1 scene-cut guard texture
        allocateLagGuardTarget(1, 1);

        // 5. 2-slot GLES 3.0 PBOs for zero-stall async readback + 4-byte cut-guard PBO
        if (isEs3) {
            GLES30.glGenBuffers(PBO_COUNT, pboIds, 0);
            int pboBytes = w * h * 4;
            for (int i = 0; i < PBO_COUNT; i++) {
                GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, pboIds[i]);
                GLES30.glBufferData(GLES30.GL_PIXEL_PACK_BUFFER, pboBytes, null, GLES30.GL_STREAM_READ);
            }
            int[] cp = new int[1];
            GLES30.glGenBuffers(1, cp, 0);
            cutPboId = cp[0];
            GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, cutPboId);
            GLES30.glBufferData(GLES30.GL_PIXEL_PACK_BUFFER, 4, null, GLES30.GL_STREAM_READ);
            GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);
        }

        glBindFramebuffer(GL_FRAMEBUFFER, 0);
        allocModelW = w;
        allocModelH = h;
        allocPortrait = activePortrait;
        sizeResourcesReady = true;
    }

    private void allocateMeshGrid(int cols, int rows) {
        int vx = cols + 1;
        int vy = rows + 1;
        int vertCount = vx * vy;
        int idxCount = cols * rows * 6;

        FloatBuffer vbuf = ByteBuffer.allocateDirect(vertCount * 8)
            .order(ByteOrder.nativeOrder()).asFloatBuffer();
        float invCols = 1.0f / cols;
        float invRows = 1.0f / rows;
        for (int r = 0; r < vy; r++) {
            float v = r * invRows;
            for (int c = 0; c < vx; c++) {
                vbuf.put(c * invCols);
                vbuf.put(v);
            }
        }
        vbuf.position(0);

        ShortBuffer ibuf = ByteBuffer.allocateDirect(idxCount * 2)
            .order(ByteOrder.nativeOrder()).asShortBuffer();
        for (int r = 0; r < rows; r++) {
            int row0 = r * vx;
            int row1 = (r + 1) * vx;
            for (int c = 0; c < cols; c++) {
                short i00 = (short) (row0 + c);
                short i10 = (short) (row0 + c + 1);
                short i01 = (short) (row1 + c);
                short i11 = (short) (row1 + c + 1);
                ibuf.put(i00); ibuf.put(i01); ibuf.put(i10);
                ibuf.put(i10); ibuf.put(i01); ibuf.put(i11);
            }
        }
        ibuf.position(0);

        int[] bufs = new int[2];
        glGenBuffers(2, bufs, 0);
        meshVbo = bufs[0];
        meshIbo = bufs[1];
        glBindBuffer(GL_ARRAY_BUFFER, meshVbo);
        glBufferData(GL_ARRAY_BUFFER, vertCount * 8, vbuf, GL_STATIC_DRAW);
        glBindBuffer(GL_ARRAY_BUFFER, 0);

        glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, meshIbo);
        glBufferData(GL_ELEMENT_ARRAY_BUFFER, idxCount * 2, ibuf, GL_STATIC_DRAW);
        glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, 0);
        meshIndexCount = idxCount;
    }

    private boolean tryAllocateDepthTargets(int w, int h, boolean fp16) {
        int rawInternalFmt = fp16 ? GLES30.GL_R16F : (isEs3 ? GLES30.GL_R8 : GL_LUMINANCE);
        int rawFmt = isEs3 ? GLES30.GL_RED : GL_LUMINANCE;
        int fboInternalFmt = fp16 ? GLES30.GL_R16F : (isEs3 ? GLES30.GL_R8 : GL_RGBA);
        int fboFmt = isEs3 ? GLES30.GL_RED : GL_RGBA;
        int type = fp16 ? GLES30.GL_HALF_FLOAT : GL_UNSIGNED_BYTE;

        rawDepthTex = create2dTex(w, h, rawInternalFmt, rawFmt, type);
        emaDepthTex[0] = create2dTex(w, h, fboInternalFmt, fboFmt, type);
        emaDepthTex[1] = create2dTex(w, h, fboInternalFmt, fboFmt, type);
        dilatedDepthTex = create2dTex(w, h, fboInternalFmt, fboFmt, type);
        blurTmpTex = create2dTex(w, h, fboInternalFmt, fboFmt, type);

        int[] fbos = new int[4];
        glGenFramebuffers(4, fbos, 0);
        emaDepthFbo[0] = fbos[0];
        emaDepthFbo[1] = fbos[1];
        dilatedDepthFbo = fbos[2];
        blurTmpFbo = fbos[3];

        int[] targets = { emaDepthTex[0], emaDepthTex[1], dilatedDepthTex, blurTmpTex };
        int[] targetFbos = { emaDepthFbo[0], emaDepthFbo[1], dilatedDepthFbo, blurTmpFbo };
        for (int i = 0; i < targets.length; i++) {
            glBindFramebuffer(GL_FRAMEBUFFER, targetFbos[i]);
            glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, targets[i], 0);
            if (glCheckFramebufferStatus(GL_FRAMEBUFFER) != GL_FRAMEBUFFER_COMPLETE) {
                glBindFramebuffer(GL_FRAMEBUFFER, 0);
                return false;
            }
        }

        int[] ringFbos = new int[DEPTH_RING];
        glGenFramebuffers(DEPTH_RING, ringFbos, 0);
        for (int i = 0; i < DEPTH_RING; i++) {
            depthRing[i].depthTex = create2dTex(w, h, fboInternalFmt, fboFmt, type);
            depthRing[i].depthFbo = ringFbos[i];
            glBindFramebuffer(GL_FRAMEBUFFER, depthRing[i].depthFbo);
            glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, depthRing[i].depthTex, 0);
            if (glCheckFramebufferStatus(GL_FRAMEBUFFER) != GL_FRAMEBUFFER_COMPLETE) {
                glBindFramebuffer(GL_FRAMEBUFFER, 0);
                return false;
            }
        }
        glBindFramebuffer(GL_FRAMEBUFFER, 0);
        return true;
    }

    private void allocateLagGuardTarget(int w, int h) {
        if (cutGuardFbo != 0) { glDeleteFramebuffers(1, new int[]{cutGuardFbo}, 0); cutGuardFbo = 0; }
        if (cutGuardTex != 0) { glDeleteTextures(1, new int[]{cutGuardTex}, 0); cutGuardTex = 0; }
        cutGuardTex = create2dTex(w, h, GL_RGBA, GL_RGBA, GL_UNSIGNED_BYTE);
        int[] fbos = new int[1];
        glGenFramebuffers(1, fbos, 0);
        cutGuardFbo = fbos[0];
        glBindFramebuffer(GL_FRAMEBUFFER, cutGuardFbo);
        glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, cutGuardTex, 0);
        glClearColor(1f, 1f, 1f, 1f);
        glClear(GL_COLOR_BUFFER_BIT);
        glBindFramebuffer(GL_FRAMEBUFFER, 0);
    }

    private static int create2dTex(int w, int h, int internalFmt, int fmt, int type) {
        int[] ids = new int[1];
        glGenTextures(1, ids, 0);
        int id = ids[0];
        glBindTexture(GL_TEXTURE_2D, id);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        glTexImage2D(GL_TEXTURE_2D, 0, internalFmt, w, h, 0, fmt, type, null);
        return id;
    }

    private void releaseDepthTargetsOnly() {
        if (emaDepthFbo[0] != 0 || emaDepthFbo[1] != 0) {
            glDeleteFramebuffers(2, emaDepthFbo, 0);
            emaDepthFbo[0] = 0;
            emaDepthFbo[1] = 0;
        }
        if (dilatedDepthFbo != 0) { glDeleteFramebuffers(1, new int[]{dilatedDepthFbo}, 0); dilatedDepthFbo = 0; }
        if (blurTmpFbo != 0) { glDeleteFramebuffers(1, new int[]{blurTmpFbo}, 0); blurTmpFbo = 0; }
        if (rawDepthTex != 0) { glDeleteTextures(1, new int[]{rawDepthTex}, 0); rawDepthTex = 0; }
        if (emaDepthTex[0] != 0 || emaDepthTex[1] != 0) {
            glDeleteTextures(2, emaDepthTex, 0);
            emaDepthTex[0] = 0;
            emaDepthTex[1] = 0;
        }
        if (dilatedDepthTex != 0) { glDeleteTextures(1, new int[]{dilatedDepthTex}, 0); dilatedDepthTex = 0; }
        if (blurTmpTex != 0) { glDeleteTextures(1, new int[]{blurTmpTex}, 0); blurTmpTex = 0; }
        for (int i = 0; i < DEPTH_RING; i++) {
            DepthEntry e = depthRing[i];
            if (e.depthFbo != 0) { glDeleteFramebuffers(1, new int[]{e.depthFbo}, 0); e.depthFbo = 0; }
            if (e.depthTex != 0) { glDeleteTextures(1, new int[]{e.depthTex}, 0); e.depthTex = 0; }
        }
        currentDisplayIdx = -1;
        currentDisplayNextIdx = -1;
        currentDepthLerp = 0f;
    }

    private void releaseSizeResources() {
        cancelPendingPbo();
        cancelCutPbo();
        if (meshVbo != 0 || meshIbo != 0) {
            glDeleteBuffers(2, new int[]{meshVbo, meshIbo}, 0);
            meshVbo = 0;
            meshIbo = 0;
            meshIndexCount = 0;
        }
        for (int i = 0; i < RGB_SLOTS; i++) {
            if (rgbSmallFbo[i] != 0) {
                glDeleteFramebuffers(1, new int[]{rgbSmallFbo[i]}, 0);
                rgbSmallFbo[i] = 0;
            }
            if (rgbSmallTex[i] != 0) {
                glDeleteTextures(1, new int[]{rgbSmallTex[i]}, 0);
                rgbSmallTex[i] = 0;
            }
            rgbSmallSeq[i] = -1L;
            rgbSmallPts[i] = -1L;
            rgbSmallGen[i] = -1;
        }
        if (isEs3) {
            for (int i = 0; i < PBO_COUNT; i++) {
                if (pboIds[i] != 0) {
                    GLES30.glDeleteBuffers(1, new int[]{pboIds[i]}, 0);
                    pboIds[i] = 0;
                }
            }
            if (cutPboId != 0) {
                GLES30.glDeleteBuffers(1, new int[]{cutPboId}, 0);
                cutPboId = 0;
            }
        }
        for (int i = 0; i < DEPTH_RING; i++) {
            DepthEntry e = depthRing[i];
            if (e.refTex != 0) { glDeleteTextures(1, new int[]{e.refTex}, 0); e.refTex = 0; }
            e.seq = -1L;
            e.mediaMs = -1L;
            e.gen = -1;
            e.valid = false;
        }
        releaseDepthTargetsOnly();
        depthUploadBuf = null;
        es2ReadbackBuf = null;
        allocModelW = 0;
        allocModelH = 0;
        sizeResourcesReady = false;
    }

    private static int compileShader(int type, String src) {
        int id = glCreateShader(type);
        glShaderSource(id, src);
        glCompileShader(id);
        int[] ok = new int[1];
        glGetShaderiv(id, GL_COMPILE_STATUS, ok, 0);
        if (ok[0] == 0) {
            String log = glGetShaderInfoLog(id);
            glDeleteShader(id);
            throw new IllegalStateException("Depth shader compile failed: " + log);
        }
        return id;
    }

    private static int linkProgram(String vsSrc, String fsSrc) {
        int vs = compileShader(GL_VERTEX_SHADER, vsSrc);
        int fs = compileShader(GL_FRAGMENT_SHADER, fsSrc);
        int prog = glCreateProgram();
        glAttachShader(prog, vs);
        glAttachShader(prog, fs);
        glLinkProgram(prog);
        glDeleteShader(vs);
        glDeleteShader(fs);
        int[] ok = new int[1];
        glGetProgramiv(prog, GL_LINK_STATUS, ok, 0);
        if (ok[0] == 0) {
            String log = glGetProgramInfoLog(prog);
            glDeleteProgram(prog);
            throw new IllegalStateException("Depth shader link failed: " + log);
        }
        return prog;
    }
}
