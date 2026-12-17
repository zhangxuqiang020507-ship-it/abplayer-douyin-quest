package com.abplayer.xr;

import android.content.Context;
import android.graphics.SurfaceTexture;
import android.hardware.display.DisplayManager;
import android.opengl.*;
import android.os.Handler;
import android.os.HandlerThread;
import android.util.Log;
import android.view.Choreographer;
import android.view.Display;
import android.view.Surface;
import java.io.*;
import java.nio.*;
import java.util.ArrayDeque;
import java.util.concurrent.atomic.AtomicBoolean;
import static android.opengl.EGL14.*;
import static android.opengl.GLES20.*;

/** One EGL owner for both compositor windows. Each decoder has its own OES texture. */
final class VideoOutput {
    interface Events {
        void inputReady(Input input, Surface surface);
        void prepared(Input input);
        void presented(Input input, boolean pano, long mediaMs, boolean switched);
        void presentedUnityRgb(Input input, long mediaMs, boolean switched);
        void depthStateChanged(Input owner, String state, String backend, String profile, String detail);
        void flatStereoPackingReady(int epoch);
        void failed(Input input, String reason);
    }
    static final class Input {
        final String track, content, session;
        volatile long requestedMs;
        volatile int layout, width, height;
        volatile float pixelRatio = 1;
        private final ArrayDeque<long[]> times = new ArrayDeque<>();
        int texture;
        private SurfaceTexture decoder;
        private Surface surface;
        final float[] matrix = new float[16];
        volatile long frameMs = -1;
        volatile long frameSeq = 0;
        volatile long frameReleaseNs = 0L;
        volatile boolean live = true;
        private boolean ready;
        private boolean awaitingSeekFrame;
        private boolean playerBuffering;
        private long seekBaselineSeq = -1L;
        private long seekTargetMs = -1L;
        private long seekStartedNs = 0L;
        private long seekReadyNs = 0L;

        Input(String track, String content, String session, long position, int layout) {
            this.track = track;
            this.content = content;
            this.session = session;
            requestedMs = position;
            this.layout = layout;
        }
        String tag(String value) { return track + '\u001f' + content + '\u001f' + session + '\u001f' + value; }
        synchronized void metadata(long releaseNs, long ptsUs) {
            if (times.size() == 32) times.removeFirst();
            times.addLast(new long[] {releaseNs, ptsUs / 1000});
        }
        synchronized void retargetRequestedMs(long positionMs) {
            requestedMs = Math.max(0L, positionMs);
            times.clear();
        }
        synchronized void beginSeek(long targetMs) {
            awaitingSeekFrame = true;
            seekBaselineSeq = frameSeq;
            seekTargetMs = targetMs >= 0L ? targetMs : -1L;
            seekStartedNs = System.nanoTime();
            seekReadyNs = 0L;
        }
        synchronized void markDiscontinuity() {
            long now = System.nanoTime();
            // Preserve a fresh exact seek target if seek() already armed one.
            if (awaitingSeekFrame && seekTargetMs >= 0L && seekStartedNs > 0L && (now - seekStartedNs) < 500_000_000L) {
                return;
            }
            awaitingSeekFrame = true;
            seekBaselineSeq = frameSeq;
            seekTargetMs = -1L;
            seekStartedNs = now;
            seekReadyNs = 0L;
        }
        synchronized void clearPendingSeek() {
            awaitingSeekFrame = false;
            seekTargetMs = -1L;
            seekStartedNs = 0L;
            seekReadyNs = 0L;
        }
        synchronized void setPlayerBuffering(boolean buffering) {
            playerBuffering = buffering;
            if (buffering) {
                // Re-entering BUFFERING invalidates any earlier READY timestamp.
                seekReadyNs = 0L;
            }
        }
        synchronized void onPlayerReady() {
            playerBuffering = false;
            if (awaitingSeekFrame && seekReadyNs == 0L) {
                seekReadyNs = System.nanoTime();
            }
        }
        private boolean hasSeekTimedOut(long nowNs) {
            // Never expire protection while Media3 is actively buffering a seek target.
            if (playerBuffering) return false;
            if (seekStartedNs <= 0L) return false;
            if (seekReadyNs > 0L) return (nowNs - seekReadyNs) > 500_000_000L;
            return (nowNs - seekStartedNs) > 1_500_000_000L;
        }
        synchronized boolean isAwaitingSeekFrame(long nowNs) {
            if (!awaitingSeekFrame) return false;
            // Unblock only when not buffering (e.g. no-op paused seek or coarse keyframe after STATE_READY).
            if (hasSeekTimedOut(nowNs)) {
                awaitingSeekFrame = false;
                seekTargetMs = -1L;
                seekReadyNs = 0L;
                return false;
            }
            return true;
        }
        synchronized void onFrameConsumed(long mediaMs, long nowNs) {
            frameMs = mediaMs;
            frameSeq++;
            if (!awaitingSeekFrame) return;
            if (frameSeq <= seekBaselineSeq) return;
            // Target-proximity allow-list: rejects both pre-seek frames AND delayed frames from
            // intermediate rapid seeks (e.g. 10s -> 40s -> 90s) until a frame near the latest target lands.
            if (seekTargetMs >= 0L && Math.abs(mediaMs - seekTargetMs) > 2000L && !hasSeekTimedOut(nowNs)) {
                return;
            }
            awaitingSeekFrame = false;
            seekTargetMs = -1L;
            seekReadyNs = 0L;
        }
        synchronized long takeTime(long timestamp) {
            // MediaCodec timestamps a timed surface release in nanoseconds. Some
            // codecs use media PTS for the immediate first (possibly paused) frame.
            long[] nearest = null;
            long error = Long.MAX_VALUE;
            for (long[] t : times) {
                long d = Math.min(Math.abs(timestamp-t[0]), Math.abs(timestamp-t[1]*1000000));
                if (d < error) { nearest = t; error = d; }
            }
            if (nearest == null || error > 50000000 && times.size() != 1) return -1;
            while (times.removeFirst() != nearest) { /* earlier codec frames were superseded */ }
            long now = System.nanoTime();
            long relNs = nearest[0];
            frameReleaseNs = (relNs > 0L && Math.abs(now - relNs) <= 1_000_000_000L) ? relNs : now;
            return nearest[1];
        }
        float aspect() {
            return width * pixelRatio / Math.max(1, height) * (layout == 1 ? .5f : layout == 2 ? 2f : 1f);
        }
    }

    private final Events events;
    private final Context context;
    final Handler gl;
    private final HandlerThread thread = new HandlerThread("ABPlayer video GL", android.os.Process.THREAD_PRIORITY_DISPLAY);
    private final PlayerAPI bridge;
    private final FloatBuffer quad = ByteBuffer.allocateDirect(32).order(ByteOrder.nativeOrder()).asFloatBuffer();
    private EGLDisplay display = EGL_NO_DISPLAY;
    private EGLContext egl = EGL_NO_CONTEXT;
    private EGLConfig config;
    private boolean isEs3;
    private boolean hasDepthBuffer;
    private EGLSurface idle = EGL_NO_SURFACE, flat = EGL_NO_SURFACE, pano = EGL_NO_SURFACE, light = EGL_NO_SURFACE;
    private int flatWidth, flatHeight, panoWidth, panoHeight;
    private HardwareFrames lighting;
    private NativeDepthPipeline depthPipeline;
    private final int[] uniform = new int[35];
    private static final String[] NAMES = {"uTexture","uAspectRatio","uCornerRNorm","uFeatherWidth","uCrop","uLayout",
        "uTexel","uTransform","uTransition","uOutput","uImmersive","uSliderValue","uPreviewMode","uPreviewHorizontalFov","uFlatten","uFxOriginOffset","uPanoDisparity","uPanoZoom","uRelightBlend",
        "uWarpMapTex","uCutGuardTex","uOnDevice3D","uDepthMix","uWarpScale","uWarpBias","uWarpTexSize",
        "uHeldFrame","uHeldY","uHeldUV","uSyncPulse","uSyncWave","uOutwardPad","uAlphaA","uAlphaB","uMonoHalf"};
    private int program, position, blurLocation;
    private Input active, candidate;
    private Input depthOwner;
    private boolean panoMode, flatEnabled, unityRgbEnabled, unityRgbHighRes;
    private boolean flatMonoHalfAllowed, flatLastDrawnMonoHalf;
    private int pendingStereoPackingEpoch = -1;
    private int unityRgbMaxW = 1280, unityRgbMaxH = 720;
    private int outputGeneration = 1;
    private int projection;
    private float corner=.08f, feather=.084f, crop=.015f, panoDisparity=0f, panoZoom=1.0f, immersive, slider=.61146724f, relightBlend=0f, outwardPad=0f, blur, screenAspect;
    private long transitionStart, transitionNs, requestedTransitionNs;
    private boolean unfolding;
    private float nativeEyeFlatten;
    private long foldingStart;
    private boolean forceCommitPending;
    private long lastPresentNs;
    private long lastFlatSwapNs;
    private long lastLightingExportNs;
    private float observedFlatHz;
    private boolean geometryDrawScheduled;
    private boolean depthPumpScheduled;
    private long depthPumpDueNs;
    private static final long GEOMETRY_REDRAW_INTERVAL_NS = 33_000_000L;
    private static final long FLAT_LIGHTING_EXPORT_INTERVAL_NS = 50_000_000L;
    private static final long DEFAULT_VSYNC_PERIOD_NS = 11_111_111L;
    private static final long DEFAULT_SYNC_DELAY_MS = 122L;
    private static final long VSYNC_GPU_PHASE_OFFSET_MS = 3L;
    private static final long HOLD_TOLERANCE_NS = 3_000_000L;
    private static final long PULSE_RISE_NS = 55_000_000L;
    private static final long PULSE_HOLD_MAX_NS = 150_000_000L;
    private static final long PULSE_FALL_NS = 180_000_000L;
    private static final long PULSE_WAVE_NS = 360_000_000L;
    private static final long IDLE_3D_RESOURCE_TTL_MS = 20_000L;
    private float displayRefreshHz = 90f;
    private long vsyncPeriodNs = DEFAULT_VSYNC_PERIOD_NS;
    private int syncDelayMs = (int) DEFAULT_SYNC_DELAY_MS;
    private long syncDelayNs = 11L * DEFAULT_VSYNC_PERIOD_NS;
    private Choreographer choreographer;
    private boolean heldVsyncScheduled;
    private boolean heldPhaseDelayed;
    private long pendingVsyncRefNs;
    private long lastVsyncCallbackNs;
    private long vsyncIntervalSumNs;
    private int vsyncIntervalSamples;
    private boolean vsyncRateLogged;
    private HeldFrames held;
    private boolean syncActive;
    private boolean syncPlaying = true;
    private long syncPausedAtNs;
    private int displayedSlot = -1;
    private long lastArrivedMs = -1L;
    private float syncPulse;
    private float syncWave;
    private int pulsePhase;
    private long pulseStartNs;
    private long pulsePeakNs;
    private long pulseFadeStartNs;
    private boolean pulsePeakDone;
    private boolean heldPresentScheduled;
    private boolean syncPulseScheduled;
    private boolean idle3DReleaseScheduled;
    private long syncPresentedCount, syncDroppedCount, syncOverflowCount;
    private final AtomicBoolean depthWakeupPending = new AtomicBoolean(false);
    private final Runnable geometryRedraw = () -> {
        geometryDrawScheduled = false;
        drawActive(false);
    };
    private final Runnable depthPump = () -> {
        depthPumpScheduled = false;
        depthPumpDueNs = 0L;
        tickDepthPipeline();
    };
    private final Runnable depthWakeupTask = () -> {
        depthWakeupPending.set(false);
        tickDepthPipeline();
    };
    private final Runnable depthWakeupBridge = this::onDepthWakeupFromWorker;
    private void onDepthWakeupFromWorker() {
        if (depthWakeupPending.compareAndSet(false, true)) {
            gl.post(depthWakeupTask);
        }
    }
    private final Runnable presentHeld = () -> {
        heldPresentScheduled = false;
        onPresentHeld(System.nanoTime());
    };
    private final Runnable presentHeldPhased = () -> {
        heldPhaseDelayed = false;
        onPresentHeld(pendingVsyncRefNs);
    };
    private final Choreographer.FrameCallback heldVsyncCallback = frameTimeNanos -> {
        heldVsyncScheduled = false;
        onHeldVsync(frameTimeNanos);
    };
    private final Runnable syncPulseTick = () -> {
        syncPulseScheduled = false;
        onSyncPulseTick();
    };
    private final Runnable releaseIdle3DResources = () -> {
        idle3DReleaseScheduled = false;
        if (!syncActive && (depthPipeline == null || !depthPipeline.isActiveOrExiting())) {
            if (held != null) held.release();
            if (depthPipeline != null) depthPipeline.releaseIdleResources();
        }
    };
    private void cancelIdle3DRelease() {
        if (idle3DReleaseScheduled) {
            gl.removeCallbacks(releaseIdle3DResources);
            idle3DReleaseScheduled = false;
        }
    }
    private void scheduleIdle3DRelease() {
        cancelIdle3DRelease();
        idle3DReleaseScheduled = true;
        gl.postDelayed(releaseIdle3DResources, IDLE_3D_RESOURCE_TTL_MS);
    }
    // Captured only while a frame is actually queued to the compositor.
    interface PresentedFrameListener { void onFrame(Input input, int width, int height, boolean switched); }
    PresentedFrameListener frameListener;

    VideoOutput(Context context, PlayerAPI bridge, Events events) {
        this.context = context;
        this.bridge = bridge;
        this.events = events;
        quad.put(new float[] {-1,-1, 1,-1, -1,1, 1,1}).position(0);
        thread.start();
        gl = new Handler(thread.getLooper());
    }
    private static void check(boolean ok, String action) {
        if (!ok) throw new IllegalStateException(action + " EGL " + Integer.toHexString(eglGetError()));
    }
    private int shader(int type, String source) {
        int id = glCreateShader(type);
        glShaderSource(id, source);
        glCompileShader(id);
        int[] ok = new int[1];
        glGetShaderiv(id, GL_COMPILE_STATUS, ok, 0);
        if (ok[0] == 0) throw new IllegalStateException(glGetShaderInfoLog(id));
        return id;
    }
    private void initialize() throws IOException {
        if (program != 0) return;
        display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
        int[] result = new int[1];
        check(eglInitialize(display, result, 0, result, 0), "initialize");
        EGLConfig[] configs = new EGLConfig[1];
        boolean es3 = eglChooseConfig(display, new int[]{EGL_RENDERABLE_TYPE,EGLExt.EGL_OPENGL_ES3_BIT_KHR,EGL_SURFACE_TYPE,EGL_WINDOW_BIT|EGL_PBUFFER_BIT,
            EGL_RED_SIZE,8,EGL_GREEN_SIZE,8,EGL_BLUE_SIZE,8,EGL_ALPHA_SIZE,8,EGL_DEPTH_SIZE,16,EGL_NONE},0,configs,0,1,result,0) && result[0]>0;
        if (!es3) {
            es3 = eglChooseConfig(display, new int[]{EGL_RENDERABLE_TYPE,EGLExt.EGL_OPENGL_ES3_BIT_KHR,EGL_SURFACE_TYPE,EGL_WINDOW_BIT|EGL_PBUFFER_BIT,
                EGL_RED_SIZE,8,EGL_GREEN_SIZE,8,EGL_BLUE_SIZE,8,EGL_ALPHA_SIZE,8,EGL_NONE},0,configs,0,1,result,0) && result[0]>0;
        }
        if (!es3) {
            check(eglChooseConfig(display, new int[]{EGL_RENDERABLE_TYPE,EGL_OPENGL_ES2_BIT,EGL_SURFACE_TYPE,EGL_WINDOW_BIT|EGL_PBUFFER_BIT,
                EGL_RED_SIZE,8,EGL_GREEN_SIZE,8,EGL_BLUE_SIZE,8,EGL_ALPHA_SIZE,8,EGL_NONE},0,configs,0,1,result,0) && result[0]>0, "config");
        }
        config = configs[0];
        int[] depthBits = new int[1];
        hasDepthBuffer = eglGetConfigAttrib(display, config, EGL_DEPTH_SIZE, depthBits, 0) && depthBits[0] >= 16;
        if (es3) egl = eglCreateContext(display,config,EGL_NO_CONTEXT,new int[]{EGL_CONTEXT_CLIENT_VERSION,3,EGL_NONE},0);
        isEs3 = (egl != EGL_NO_CONTEXT);
        if (egl == EGL_NO_CONTEXT) egl = eglCreateContext(display,config,EGL_NO_CONTEXT,new int[]{EGL_CONTEXT_CLIENT_VERSION,2,EGL_NONE},0);
        check(egl != EGL_NO_CONTEXT, "create context");
        idle = eglCreatePbufferSurface(display,config,new int[]{EGL_WIDTH,1,EGL_HEIGHT,1,EGL_NONE},0);
        current(idle);
        StringBuilder source = new StringBuilder();
        try (BufferedReader reader = new BufferedReader(new InputStreamReader(context.getAssets().open("abplayer/FlatVideo.frag"), "UTF-8"))) {
            for (String line; (line=reader.readLine())!=null;) source.append(line).append('\n');
        }
        int vertex = shader(GL_VERTEX_SHADER,"attribute vec2 aPosition; varying vec2 vTexCoord; void main(){gl_Position=vec4(aPosition,0.,1.); vTexCoord=vec2(aPosition.x,-aPosition.y)*0.5+0.5;}");
        int fragment = shader(GL_FRAGMENT_SHADER,source.toString());
        int linked = glCreateProgram();
        glAttachShader(linked,vertex); glAttachShader(linked,fragment); glLinkProgram(linked);
        glDeleteShader(vertex); glDeleteShader(fragment);
        glGetProgramiv(linked,GL_LINK_STATUS,result,0);
        if (result[0] == 0) throw new IllegalStateException(glGetProgramInfoLog(linked));
        program = linked;
        for (int i=0;i<NAMES.length;i++) uniform[i]=glGetUniformLocation(program,NAMES[i]);
        position=glGetAttribLocation(program,"aPosition");
        blurLocation=glGetUniformLocation(program,"uBlurStrength");
        depthPipeline = new NativeDepthPipeline(context, isEs3, quad, (state, backend, profile, detail) ->
            events.depthStateChanged(depthOwner, state, backend, profile, detail), depthWakeupBridge);
        refreshDisplayTiming();
        try {
            choreographer = Choreographer.getInstance();
        } catch (RuntimeException e) {
            Log.w("VideoOutput", "Choreographer unavailable on GL thread, falling back to Handler pacing", e);
            choreographer = null;
        }
        held = new HeldFrames();
        lighting = new HardwareFrames(bridge, gl);
        light = window(lighting.surface());
    }
    private void refreshDisplayTiming() {
        float hz = 90f;
        try {
            DisplayManager dm = (DisplayManager) context.getSystemService(Context.DISPLAY_SERVICE);
            Display disp = dm != null ? dm.getDisplay(Display.DEFAULT_DISPLAY) : null;
            if (disp != null) {
                float r = disp.getRefreshRate();
                if (Float.isFinite(r) && r >= 55f && r <= 145f) hz = r;
            }
        } catch (RuntimeException ignored) {}
        displayRefreshHz = hz;
        vsyncPeriodNs = Math.max(6_000_000L, Math.round(1_000_000_000.0 / hz));
        // Exact integer multiple of display VSync period near ~122 ms (e.g. 11 ticks = 122.22 ms @ 90 Hz).
        int ticks = Math.max(6, (int) Math.round(0.122 * hz));
        syncDelayNs = ticks * vsyncPeriodNs;
        syncDelayMs = (int) Math.round(syncDelayNs / 1_000_000.0);
    }
    private void cancelHeldCallbacks() {
        if (heldPresentScheduled) {
            gl.removeCallbacks(presentHeld);
            heldPresentScheduled = false;
        }
        if (heldPhaseDelayed) {
            gl.removeCallbacks(presentHeldPhased);
            heldPhaseDelayed = false;
        }
        if (heldVsyncScheduled && choreographer != null) {
            choreographer.removeFrameCallback(heldVsyncCallback);
            heldVsyncScheduled = false;
        }
        lastVsyncCallbackNs = 0L;
    }
    private void current(EGLSurface target) {
        check(eglMakeCurrent(display,target,target,egl),"make current");
    }
    private EGLSurface window(Surface surface) {
        EGLSurface result=eglCreateWindowSurface(display,config,surface,new int[]{EGL_NONE},0);
        check(result != EGL_NO_SURFACE,"window");
        current(result);
        eglSwapInterval(display,0);
        return result;
    }
    private void dropWindow(EGLSurface surface) {
        if (surface != EGL_NO_SURFACE) { current(idle); eglDestroySurface(display,surface); }
    }
    private int dimension(EGLSurface surface, int attr) {
        int[] result = new int[1];
        check(eglQuerySurface(display,surface,attr,result,0),"window size");
        return result[0];
    }
    void bind(Surface surface, boolean spherical) {
        gl.post(() -> {
            try {
                initialize();
                if (spherical) {
                    dropWindow(pano); pano=EGL_NO_SURFACE;
                    if (surface != null) { pano=window(surface); panoWidth=dimension(pano,EGL_WIDTH); panoHeight=dimension(pano,EGL_HEIGHT); }
                } else {
                    dropWindow(flat); flat=EGL_NO_SURFACE; flatWidth=0; flatHeight=0;
                    flatLastDrawnMonoHalf = false;
                    if (surface != null) {
                        flat=window(surface);
                        flatWidth=dimension(flat,EGL_WIDTH);
                        flatHeight=dimension(flat,EGL_HEIGHT);
                        Log.i("VideoOutput", "Bound flat surface: " + flatWidth + "x" + flatHeight);
                    }
                    if (!flatMonoHalfAllowed && pendingStereoPackingEpoch >= 0 &&
                            (surface == null || !flatEnabled || panoMode || active == null || !active.live || active.frameMs < 0)) {
                        int ack = pendingStereoPackingEpoch;
                        pendingStereoPackingEpoch = -1;
                        events.flatStereoPackingReady(ack);
                    }
                }
                drawActive();
            } catch (Exception e) { error(active,e); }
        });
    }
    void unbindFlatSync() {
        final java.util.concurrent.CountDownLatch done = new java.util.concurrent.CountDownLatch(1);
        gl.post(() -> {
            try {
                if (program != 0) {
                    dropWindow(flat);
                    flat = EGL_NO_SURFACE;
                    flatWidth = 0;
                    flatHeight = 0;
                }
                flatLastDrawnMonoHalf = false;
                if (pendingStereoPackingEpoch >= 0) {
                    int ack = pendingStereoPackingEpoch;
                    pendingStereoPackingEpoch = -1;
                    events.flatStereoPackingReady(ack);
                }
            } catch (RuntimeException e) {
                Log.w("VideoOutput", "unbindFlatSync error", e);
            } finally {
                done.countDown();
            }
        });
        try { done.await(250, java.util.concurrent.TimeUnit.MILLISECONDS); }
        catch (InterruptedException e) { Thread.currentThread().interrupt(); }
    }
    void setFlatMonoHalfAllowed(boolean allowed, int stereoAckEpoch) {
        gl.post(() -> {
            flatMonoHalfAllowed = allowed;
            if (allowed) {
                pendingStereoPackingEpoch = -1;
                return;
            }
            if (!flatLastDrawnMonoHalf) {
                pendingStereoPackingEpoch = -1;
                events.flatStereoPackingReady(stereoAckEpoch);
                return;
            }
            pendingStereoPackingEpoch = stereoAckEpoch;
            if (flat != EGL_NO_SURFACE && flatEnabled && !panoMode && active != null && active.live &&
                    active.frameMs >= 0 && active.width > 0 && active.height > 0) {
                drawActive(false);
            } else {
                flatLastDrawnMonoHalf = false;
                pendingStereoPackingEpoch = -1;
                events.flatStereoPackingReady(stereoAckEpoch);
            }
        });
    }
    void modes(boolean spherical, boolean enabled) {
        gl.post(() -> {
            panoMode=spherical; flatEnabled=enabled;
            if (spherical && syncActive) exitSyncImmediate(true);
            drawActive();
        });
    }
    void setUnityRgbOutput(boolean enabled, boolean highRes, int maxWidth, int maxHeight) {
        final int clampedW = Math.max(256, Math.min(1920, maxWidth > 0 ? maxWidth : 1280)) & ~1;
        final int clampedH = Math.max(256, Math.min(1080, maxHeight > 0 ? maxHeight : 720)) & ~1;
        gl.post(() -> {
            boolean changed = unityRgbEnabled != enabled || unityRgbHighRes != highRes
                || unityRgbMaxW != clampedW || unityRgbMaxH != clampedH;
            unityRgbEnabled = enabled;
            unityRgbHighRes = enabled && highRes;
            unityRgbMaxW = clampedW;
            unityRgbMaxH = clampedH;
            if (changed) outputGeneration++;
            if (program != 0) {
                try {
                    recreateLightingSurfaceIfNeeded(active);
                    drawActive(true);
                } catch (RuntimeException e) { error(active, e); }
            }
        });
    }
    void bumpGeneration() {
        gl.post(() -> {
            outputGeneration++;
            if (syncActive) flushSyncQueues(true);
            if (depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                depthPipeline.onDiscontinuity(outputGeneration);
                scheduleDepthPumpIfNeeded();
            }
        });
    }
    void setPlaying(boolean playing) {
        gl.post(() -> {
            if (syncPlaying == playing) return;
            syncPlaying = playing;
            if (!playing) {
                syncPausedAtNs = System.nanoTime();
                cancelHeldCallbacks();
            } else {
                long now = System.nanoTime();
                if (syncActive && held != null && syncPausedAtNs > 0L) {
                    long delta = Math.max(0L, now - syncPausedAtNs);
                    held.shiftQueuedDisplayTimes(delta);
                }
                syncPausedAtNs = 0L;
                if (syncActive) {
                    scheduleHeldPresent();
                }
            }
        });
    }
    void setOnDevice3D(boolean enabled, boolean immediateExit, float strength, float convergence) {
        gl.post(() -> {
            try {
                initialize();
                current(idle);
                if (enabled) {
                    cancelIdle3DRelease();
                    depthOwner = active;
                    if (!isEs3) {
                        exitSyncImmediate(true);
                        depthPipeline.failAndStop("GLES 3.0 required for frame-sync 3D");
                        depthOwner = null;
                        return;
                    }
                    if (active != null && active.width >= 64 && active.height >= 64 &&
                        !canSupportHeldFrameSize(active.width, active.height)) {
                        exitSyncImmediate(true);
                        depthPipeline.failAndStop("video too large for frame sync: " + active.width + "x" + active.height);
                        depthOwner = null;
                        return;
                    }
                    depthPipeline.enable(active, outputGeneration, strength, convergence);
                    updateSyncState();
                    if (active != null && active.live && active.frameMs >= 0) {
                        drawActive(false);
                    }
                } else {
                    boolean immediateDone = depthPipeline.disable(immediateExit);
                    if (immediateDone || immediateExit) depthOwner = null;
                    boolean stateDrew = false;
                    if (immediateExit) {
                        exitSyncImmediate(true);
                    } else {
                        stateDrew = updateSyncState();
                    }
                    if (immediateDone && !stateDrew && !syncActive && active != null && active.live && active.frameMs >= 0) {
                        drawActive(false);
                    }
                }
                scheduleDepthPumpIfNeeded();
            } catch (Exception e) {
                error(active, e);
            }
        });
    }
    void setOnDevice3DParams(float strength, float convergence) {
        gl.post(() -> {
            if (depthPipeline == null) return;
            depthPipeline.setParams(strength, convergence);
            if (depthPipeline.isRenderingActive() && active != null && active.live && active.frameMs >= 0) {
                scheduleGeometryDraw();
            }
        });
    }
    void notifyOnDevice3DDiscontinuity() {
        gl.post(() -> {
            if (syncActive) flushSyncQueues(true);
            if (depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                depthPipeline.onDiscontinuity(outputGeneration);
                scheduleDepthPumpIfNeeded();
            }
        });
    }
    String getOnDevice3DStatusSync() {
        final String[] holder = {"active=0 ready=0 backend=None"};
        final java.util.concurrent.CountDownLatch latch = new java.util.concurrent.CountDownLatch(1);
        gl.post(() -> {
            try {
                if (depthPipeline != null) {
                    holder[0] = depthPipeline.formatStatus(observedFlatHz, flatWidth, flatHeight);
                }
            } finally {
                latch.countDown();
            }
        });
        try { latch.await(500, java.util.concurrent.TimeUnit.MILLISECONDS); }
        catch (InterruptedException e) { Thread.currentThread().interrupt(); }
        return holder[0];
    }
    private void scheduleDepthPumpIfNeeded() {
        if (depthPipeline == null || !depthPipeline.needsPump()) return;
        long delayMs = depthPipeline.recommendedPumpDelayMs();
        long targetDueNs = System.nanoTime() + delayMs * 1_000_000L;
        if (depthPumpScheduled) {
            if (targetDueNs + 2_000_000L < depthPumpDueNs) {
                gl.removeCallbacks(depthPump);
                depthPumpDueNs = targetDueNs;
                gl.postDelayed(depthPump, delayMs);
            }
            return;
        }
        depthPumpScheduled = true;
        depthPumpDueNs = targetDueNs;
        gl.postDelayed(depthPump, delayMs);
    }
    private void tickDepthPipeline() {
        if (program == 0) return;
        if (depthPipeline == null || !depthPipeline.isActiveOrExiting()) {
            if (syncActive) updateSyncState();
            return;
        }
        try {
            current(idle);
            boolean redraw = depthPipeline.pump(active, outputGeneration, lastFlatSwapNs, syncActive && syncPlaying);
            boolean stateDrew = updateSyncState();
            if (redraw && !stateDrew && active != null && active.live && active.frameMs >= 0) {
                drawActive(false);
            }
            scheduleDepthPumpIfNeeded();
        } catch (RuntimeException e) {
            error(active, e);
        }
    }
    void onActiveSizeChanged() {
        gl.post(() -> {
            if (program == 0 || !unityRgbHighRes || active == null || !active.live) return;
            try {
                if (recreateLightingSurfaceIfNeeded(active) && active.frameMs >= 0) drawActive(true);
            } catch (RuntimeException e) { error(active, e); }
        });
    }
    private boolean recreateLightingSurfaceIfNeeded(Input input) {
        int targetW = HardwareFrames.WIDTH;
        int targetH = HardwareFrames.HEIGHT;
        int targetMax = HardwareFrames.MAX_IMAGES;
        if (unityRgbHighRes) {
            targetMax = HardwareFrames.HIGHRES_MAX_IMAGES;
            float aspect = (input != null && input.width > 0 && input.height > 0) ? input.aspect() : (16f / 9f);
            if (!Float.isFinite(aspect) || aspect <= 0.1f || aspect > 10f) aspect = 16f / 9f;
            if (aspect >= 1f) {
                targetW = unityRgbMaxW;
                targetH = Math.round(targetW / aspect);
                if (targetH > unityRgbMaxH) {
                    targetH = unityRgbMaxH;
                    targetW = Math.round(targetH * aspect);
                }
            } else {
                // Portrait video: keep long edge bounded by max(unityRgbMaxW, unityRgbMaxH) and short edge by min(...)
                int longCap = Math.max(unityRgbMaxW, unityRgbMaxH);
                int shortCap = Math.min(unityRgbMaxW, unityRgbMaxH);
                targetH = longCap;
                targetW = Math.round(targetH * aspect);
                if (targetW > shortCap) {
                    targetW = shortCap;
                    targetH = Math.round(targetW / aspect);
                }
            }
            targetW = Math.max(64, targetW & ~1);
            targetH = Math.max(64, targetH & ~1);
        }
        if (lighting != null && lighting.width == targetW && lighting.height == targetH && lighting.maxImages == targetMax) {
            return false;
        }
        dropWindow(light);
        light = EGL_NO_SURFACE;
        if (lighting != null) lighting.close();
        lighting = new HardwareFrames(bridge, gl, targetW, targetH, targetMax);
        light = window(lighting.surface());
        return true;
    }
    void setPanoDisparity(float disparity) {
        final float clamped = (!Float.isNaN(disparity) && !Float.isInfinite(disparity))
            ? Math.max(-0.04f, Math.min(0.04f, disparity)) : 0f;
        gl.post(() -> {
            panoDisparity = clamped;
            if (active != null && active.live && active.frameMs >= 0) {
                drawActive(false);
            }
        });
    }
    void setPanoZoom(float zoom) {
        final float clamped = (!Float.isNaN(zoom) && !Float.isInfinite(zoom))
            ? Math.max(0.55f, Math.min(2.0f, zoom)) : 1.0f;
        gl.post(() -> {
            panoZoom = clamped;
            if (active != null && active.live && active.frameMs >= 0) {
                drawActive(false);
            }
        });
    }
    void geometry(float value, int parameter) {
        gl.post(() -> {
            switch (parameter) {
                case 0: corner=value; break;
                case 1: feather=value; break;
                case 2: crop=value; break;
                case 3: immersive=value; break;
                case 4: slider=value; break;
                case 5: blur=value; break;
                case 6: projection=(int)value; break;
                case 7: screenAspect=value; break;
                case 8: nativeEyeFlatten=value; break;
                case 9: relightBlend=value; break;
                case 10: outwardPad=Math.max(0f,value); break;
                default: throw new IllegalArgumentException("Unknown video geometry parameter");
            }
            scheduleGeometryDraw();
        });
    }
    void flatPresentation(float aspect, float cornerV, float featherV, float outwardPadV,
                          float immersiveV, float sliderV, float relightV, float flattenV) {
        gl.post(() -> {
            screenAspect = aspect;
            corner = cornerV;
            feather = featherV;
            outwardPad = Math.max(0f, outwardPadV);
            immersive = immersiveV;
            slider = sliderV;
            relightBlend = relightV;
            nativeEyeFlatten = flattenV;
            scheduleGeometryDraw();
        });
    }
    private void scheduleGeometryDraw() {
        if (active == null || !active.live || active.frameMs < 0) return;
        long now = System.nanoTime();
        long elapsed = now - lastPresentNs;
        if (elapsed >= GEOMETRY_REDRAW_INTERVAL_NS) {
            if (geometryDrawScheduled) { gl.removeCallbacks(geometryRedraw); geometryDrawScheduled = false; }
            drawActive(false);
            return;
        }
        if (!geometryDrawScheduled) {
            geometryDrawScheduled = true;
            long delayMs = Math.max(1L, (GEOMETRY_REDRAW_INTERVAL_NS - elapsed) / 1_000_000L);
            gl.postDelayed(geometryRedraw, delayMs);
        }
    }
    void open(Input input, boolean primary) {
        gl.post(() -> {
            try {
                initialize();
                current(idle);
                int[] ids=new int[1]; glGenTextures(1,ids,0); input.texture=ids[0];
                int target=GLES11Ext.GL_TEXTURE_EXTERNAL_OES;
                glBindTexture(target,input.texture);
                glTexParameteri(target,GL_TEXTURE_MIN_FILTER,GL_LINEAR); glTexParameteri(target,GL_TEXTURE_MAG_FILTER,GL_LINEAR);
                glTexParameteri(target,GL_TEXTURE_WRAP_S,GL_CLAMP_TO_EDGE); glTexParameteri(target,GL_TEXTURE_WRAP_T,GL_CLAMP_TO_EDGE);
                input.decoder=new SurfaceTexture(input.texture);
                input.surface=new Surface(input.decoder);
                input.decoder.setOnFrameAvailableListener(texture -> frame(input),gl);
                if (primary) { active=input; transitionNs=0; unfolding=false; foldingStart=0; outputGeneration++; }
                events.inputReady(input,input.surface);
            } catch (Exception e) { error(input,e); }
        });
    }
    private void frame(Input input) {
        if (!input.live || input.decoder==null) return;
        try {
            current(idle);
            input.decoder.updateTexImage();
            input.decoder.getTransformMatrix(input.matrix);
            long mediaMs=input.takeTime(input.decoder.getTimestamp());
            if (mediaMs < 0 || input.width <= 0 || input.height <= 0) return;
            input.onFrameConsumed(mediaMs, System.nanoTime());
            if (input != active && !input.ready && Math.abs(mediaMs-input.requestedMs) <= 250) {
                input.ready=true;
                events.prepared(input);
            }
            if (candidate!=null && switchIfAligned()) return;
            if (input == active && input.layout == 0 && !panoMode && flatEnabled && pulsePhase == 0
                    && depthPipeline != null && depthPipeline.isEnabled() && !syncActive) {
                updateSyncState();
            }
            if (syncActive && input == active && input.layout == 0 && !panoMode && flatEnabled) {
                if (queueHeldFrame(input, mediaMs)) {
                    if (depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                        current(idle);
                        depthPipeline.onFrameArrived(input, outputGeneration);
                        updateSyncState();
                        scheduleDepthPumpIfNeeded();
                    } else if (syncActive) {
                        updateSyncState();
                    }
                    return;
                }
            }
            boolean stateDrew = false;
            if (input == active && input.layout == 0 && !panoMode && flatEnabled
                    && depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                current(idle);
                depthPipeline.onFrameArrived(input, outputGeneration);
                stateDrew = updateSyncState();
                scheduleDepthPumpIfNeeded();
            }
            if (input==active && !stateDrew) drawActive();
        } catch (RuntimeException e) { error(input,e); }
    }
    void commit(Input input, float seconds) {
        gl.post(() -> {
            candidate=input;
            foldingStart=0;
            forceCommitPending=false;
            requestedTransitionNs=(long)(seconds*1e9);
            try { switchIfAligned(); } catch (RuntimeException e) { error(input,e); }
        });
    }
    void forceCommit(Input input) {
        gl.post(() -> {
            if (candidate!=input || candidate==null || !candidate.live || !candidate.ready) return;
            forceCommitPending=true;
            try { switchIfAligned(); } catch (RuntimeException e) { error(input,e); }
        });
    }
    void promoteAdjacent(Input input) {
        gl.post(() -> { active=input; candidate=null; transitionNs=0; unfolding=false; foldingStart=0; outputGeneration++; drawActive(); });
    }
    void cancelCommit(Input input, String reason) {
        gl.post(() -> {
            if (active==input || !input.live) return;
            if (candidate==input) { candidate=null; foldingStart=0; forceCommitPending=false; }
            events.failed(input,reason);
        });
    }
    private static final long ALIGN_TOLERANCE_MS = 45L;
    private boolean switchIfAligned() {
        if (candidate==null || !candidate.live || !candidate.ready || active==null || !active.live) return false;
        boolean aligned = candidate.frameMs>=0 && active.frameMs>=0 && Math.abs(candidate.frameMs-active.frameMs) <= ALIGN_TOLERANCE_MS;
        if (foldingStart==0 && !forceCommitPending && !aligned) return false;
        Input next=candidate;
        if (active.layout!=0 && next.layout==0 && requestedTransitionNs>0) {
            if (foldingStart==0) { foldingStart=System.nanoTime(); gl.postDelayed(this::tickDepth,16); }
            if (System.nanoTime()-foldingStart<requestedTransitionNs) return false;
        }
        unfolding=active.layout==0 && next.layout!=0;
        transitionStart=System.nanoTime(); transitionNs=requestedTransitionNs;
        // Publish identity only after the new texture AND its packing have been swapped successfully.
        outputGeneration++;
        if (syncActive) flushSyncQueues(true);
        if (!present(next,true)) return false;
        foldingStart=0;
        forceCommitPending=false;
        active=next; candidate=null;
        if (unfolding) gl.postDelayed(this::tickDepth,16);
        return true;
    }
    private void tickDepth() {
        if (active==null || !active.live) return;
        try {
            if (candidate!=null && foldingStart!=0 && switchIfAligned()) return;
            drawActive();
            if ((candidate!=null && foldingStart!=0) || (unfolding && transitionNs>0)) gl.postDelayed(this::tickDepth,16);
        } catch (RuntimeException e) { error(active,e); }
    }
    private void drawActive() { drawActive(true); }
    private void drawActive(boolean updateLighting) {
        if (active!=null && active.live && active.frameMs>=0) {
            try { present(active,false,updateLighting); } catch (RuntimeException e) { error(active,e); }
        }
    }
    private boolean present(Input input, boolean switched) { return present(input, switched, true); }
    private boolean present(Input input, boolean switched, boolean updateLighting) {
        boolean spherical = panoMode && pano != EGL_NO_SURFACE;
        EGLSurface target = spherical ? pano : flat;
        boolean drawCompositor = target != EGL_NO_SURFACE && (spherical || flatEnabled);
        boolean drawUnityRgb = !spherical && unityRgbEnabled;
        if (!drawCompositor && !drawUnityRgb) return false;
        if (geometryDrawScheduled) { gl.removeCallbacks(geometryRedraw); geometryDrawScheduled = false; }
        HeldFrames.Slot flatHeldSlot = null;
        if (drawCompositor && !spherical && syncActive && input == active && input.layout == 0) {
            current(idle);
            if (displayedSlot < 0) {
                if (!switched && held != null && held.hasQueued()) {
                    return false;
                }
                if (held != null) {
                    try {
                        held.ensure(input.width, input.height);
                        displayedSlot = held.snapshotFromOes(input);
                        if (displayedSlot >= 0) {
                            lastArrivedMs = input.frameMs;
                        }
                    } catch (RuntimeException e) {
                        Log.e("VideoOutput", "Failed to snapshot held frame, rolling back to 2D", e);
                        exitSyncImmediate(true);
                        if (depthPipeline != null) {
                            depthPipeline.failAndStop(e.getMessage() != null ? e.getMessage() : "Frame-sync snapshot failed");
                        }
                    }
                }
            }
            if (syncActive && displayedSlot >= 0 && held != null) {
                flatHeldSlot = held.slots[displayedSlot];
                if (depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                    depthPipeline.prepareDisplay(
                        flatHeldSlot.seq, flatHeldSlot.mediaMs, flatHeldSlot.yTex,
                        held.count, held.queuedCount(),
                        syncPresentedCount, syncDroppedCount, syncOverflowCount,
                        syncDelayMs, SpatialAudio.syncAudioActive
                    );
                }
            }
        }
        if (drawCompositor) {
            int w = spherical ? panoWidth : flatWidth, h = spherical ? panoHeight : flatHeight;
            boolean drewMonoHalf = draw(input, target, w, h, spherical ? 1 : 0, switched, flatHeldSlot);
            if (frameListener != null) frameListener.onFrame(input, w, h, switched);
            check(eglSwapBuffers(display, target), "compositor swap");
            long nowNs = System.nanoTime();
            lastPresentNs = nowNs;
            if (!spherical) {
                flatLastDrawnMonoHalf = drewMonoHalf;
                if (!drewMonoHalf && pendingStereoPackingEpoch >= 0) {
                    int ack = pendingStereoPackingEpoch;
                    pendingStereoPackingEpoch = -1;
                    events.flatStereoPackingReady(ack);
                }
                long prevSwapNs = lastFlatSwapNs;
                if (prevSwapNs > 0L && nowNs > prevSwapNs + 1_000_000L) {
                    float hz = 1e9f / (nowNs - prevSwapNs);
                    if (hz <= 140f) {
                        observedFlatHz = observedFlatHz <= 0.01f ? hz : (observedFlatHz * 0.85f + hz * 0.15f);
                    }
                }
                lastFlatSwapNs = nowNs;
                if (syncActive && depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                    depthPipeline.recordFlatSwap(nowNs, prevSwapNs, flatHeldSlot != null ? flatHeldSlot.displayAtNs : -1L);
                }
            }
            long presentedMs = (flatHeldSlot != null && flatHeldSlot.mediaMs >= 0L) ? flatHeldSlot.mediaMs : input.frameMs;
            events.presented(input, spherical, presentedMs, switched);
        }
        boolean wantUnityExport = (drawCompositor && updateLighting) || drawUnityRgb;
        if (wantUnityExport && drawCompositor && !drawUnityRgb && !switched && input.frameSeq > 3L) {
            // Throttle ambient-lighting AHB export to 20 Hz during active 60fps flat overlay playback so
            // Unity's Vulkan thread + Adreno GPU aren't saturated by 60 redundant 1280x360 imports/sec.
            if ((System.nanoTime() - lastLightingExportNs) < FLAT_LIGHTING_EXPORT_INTERVAL_NS) {
                wantUnityExport = false;
            }
        }
        boolean unitySwapped = false;
        if (wantUnityExport) {
            recreateLightingSurfaceIfNeeded(input);
            boolean unityOnly = !drawCompositor;
            final long framePts = input.frameMs;
            Runnable onPublished = unityOnly
                ? () -> {
                    lastPresentNs = System.nanoTime();
                    events.presentedUnityRgb(input, framePts, switched);
                }
                : null;
            if (lighting != null && light != EGL_NO_SURFACE &&
                lighting.begin(input, input.frameSeq, framePts, outputGeneration, unityRgbHighRes, unityOnly, switched, onPublished)) {
                try {
                    int outMode = spherical ? 3 : (unityRgbHighRes ? 4 : 2);
                    draw(input, light, lighting.width, lighting.height, outMode, false, null);
                    check(eglSwapBuffers(display, light), "lighting swap");
                    lastLightingExportNs = System.nanoTime();
                    unitySwapped = true;
                } catch (RuntimeException e) {
                    lighting.cancelDraw();
                    throw e;
                }
            }
        }
        return drawCompositor || unitySwapped;
    }
    private boolean canUseFlatMonoHalf(int output, Input input, boolean useHeld) {
        return output == 0 && flatMonoHalfAllowed && input != null && input.layout == 0
            && !useHeld && (depthPipeline == null || !depthPipeline.isActiveOrExiting())
            && pulsePhase == 0 && !unfolding && foldingStart == 0 && transitionNs == 0;
    }
    private boolean draw(Input input,EGLSurface target,int w,int h,int output,boolean switched,HeldFrames.Slot heldSlot) {
        if (output == 0 && pulsePhase != 0) {
            sampleSyncPulseValues(System.nanoTime());
        }
        boolean useHeld = output == 0 && syncActive && heldSlot != null && heldSlot.yTex != 0 && heldSlot.uvTex != 0;
        if (useHeld && input.layout == 0 && projection == 0 && depthPipeline != null && depthPipeline.isRenderingActive()) {
            current(target);
            float aspect = screenAspect > 0 ? screenAspect : input.aspect();
            depthPipeline.drawForwardMeshStereo(
                w, h, hasDepthBuffer,
                heldSlot.yTex, heldSlot.uvTex,
                1f / Math.max(1, input.width), 1f / Math.max(1, input.height),
                aspect, corner, feather, crop,
                immersive, slider, relightBlend, outwardPad, blur, syncPulse, syncWave
            );
            return false;
        }
        boolean useMonoHalf = canUseFlatMonoHalf(output, input, useHeld) && w >= 4;
        int drawW = useMonoHalf ? (w / 2) : w;
        current(target); glViewport(0,0,drawW,h); glUseProgram(program);
        glActiveTexture(GL_TEXTURE0); glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES,input.texture);
        glVertexAttribPointer(position,2,GL_FLOAT,false,0,quad); glEnableVertexAttribArray(position);
        glUniform1i(uniform[0],0);
        float aspect=projection!=0 ? 14f/9f : input.aspect();
        glUniform1f(uniform[1],output==0 && screenAspect>0 ? screenAspect : aspect);
        glUniform1f(uniform[2],corner); glUniform1f(uniform[3],feather); glUniform1f(uniform[4],crop);
        glUniform1f(uniform[5],input.layout); glUniform2f(uniform[6],1f/input.width,1f/input.height);
        glUniformMatrix4fv(uniform[7],1,false,input.matrix,0);
        float t=transitionNs>0 ? Math.min(1f,(float)(System.nanoTime()-transitionStart)/transitionNs) : 1f;
        float flatten=foldingStart!=0 && input==active ? Math.min(1f,(float)(System.nanoTime()-foldingStart)/Math.max(1L,requestedTransitionNs)) : unfolding ? 1f-t : 0f;
        glUniform1f(uniform[8],1f); if (t>=1f) { transitionNs=0; unfolding=false; }
        glUniform1f(uniform[14],Math.max(nativeEyeFlatten,output==0 ? flatten : 0f)); glUniform2f(uniform[15],0f,0f);
        glUniform1f(uniform[9],output); glUniform1f(uniform[10],immersive); glUniform1f(uniform[11],slider);
        glUniform1f(uniform[12],projection); glUniform1f(uniform[13],120); glUniform1f(uniform[16],panoDisparity); glUniform1f(uniform[17],panoZoom); glUniform1f(uniform[18],relightBlend); glUniform1f(blurLocation,blur);
        if (uniform[19] >= 0 && depthPipeline != null) {
            glActiveTexture(GL_TEXTURE1);
            glBindTexture(GL_TEXTURE_2D, depthPipeline.activeWarpMapTexture());
            glUniform1i(uniform[19], 1);
        }
        if (uniform[20] >= 0 && depthPipeline != null) {
            glActiveTexture(GL_TEXTURE2);
            glBindTexture(GL_TEXTURE_2D, depthPipeline.cutGuardTexture());
            glUniform1i(uniform[20], 2);
        }
        if (uniform[21] >= 0) glUniform1f(uniform[21], 0f);
        if (uniform[22] >= 0) glUniform1f(uniform[22], 0f);
        if (uniform[23] >= 0) glUniform1f(uniform[23], 1f);
        if (uniform[24] >= 0) glUniform1f(uniform[24], 0f);
        if (uniform[25] >= 0 && depthPipeline != null) glUniform2f(uniform[25], depthPipeline.warpWidth(), depthPipeline.warpHeight());
        int fallbackTex = depthPipeline != null ? depthPipeline.whiteGuardTexture() : 0;
        if (uniform[26] >= 0) glUniform1f(uniform[26], useHeld ? 1f : 0f);
        if (uniform[27] >= 0) {
            glActiveTexture(GL_TEXTURE3);
            glBindTexture(GL_TEXTURE_2D, useHeld ? heldSlot.yTex : fallbackTex);
            glUniform1i(uniform[27], 3);
        }
        if (uniform[28] >= 0) {
            glActiveTexture(GL_TEXTURE4);
            glBindTexture(GL_TEXTURE_2D, useHeld ? heldSlot.uvTex : fallbackTex);
            glUniform1i(uniform[28], 4);
        }
        if (uniform[29] >= 0) glUniform1f(uniform[29], output == 0 ? syncPulse : 0f);
        if (uniform[30] >= 0) glUniform1f(uniform[30], output == 0 ? syncWave : 0f);
        if (uniform[31] >= 0) glUniform1f(uniform[31], output == 0 ? outwardPad : 0f);
        if (uniform[32] >= 0 || uniform[33] >= 0) {
            float imm = Math.max(0f, Math.min(1f, immersive));
            float sl = Math.max(0f, Math.min(1f, slider));
            float rel = Math.max(0f, Math.min(1f, relightBlend));
            float fw = feather;
            float invH = 0.084f / Math.max(fw, 0.001f);
            float alphaK = (16f + ((1.5f + 3.5f * (1f - sl)) - 16f) * imm) * invH;
            float alphaQ = 0.4f + (0.3f - 0.4f) * imm;
            float alphaInnerRatio = (1f - 0.6f * (1f - sl)) * imm;
            float alphaFeather = Math.max((fw + (fw * (0.2f / 0.084f) - fw) * imm) * (1f + (0.64f - 1f) * rel), 0.00001f);
            float alphaSep = -2f * alphaQ / (alphaK * (1f - alphaQ));
            float alphaF0 = 0.26f + (0.34f - 0.26f) * imm;
            float alphaKRel = (18f + ((6f + 6f * (1f - sl)) - 18f) * imm) * invH;
            if (uniform[32] >= 0) glUniform4f(uniform[32], alphaK, alphaQ, alphaFeather, alphaSep);
            if (uniform[33] >= 0) glUniform4f(uniform[33], alphaInnerRatio, alphaF0, alphaKRel, rel);
        }
        if (uniform[34] >= 0) glUniform1f(uniform[34], useMonoHalf ? 1f : 0f);
        glActiveTexture(GL_TEXTURE0);
        glDrawArrays(GL_TRIANGLE_STRIP,0,4);
        if (useMonoHalf && drawW < w) {
            // Clear a 4px transparent guard strip right past the left-half seam so compositor
            // bilinear/supersample filtering at u=0.5 never bleeds untouched right-half memory.
            glEnable(GL_SCISSOR_TEST);
            glScissor(drawW, 0, Math.min(4, w - drawW), h);
            glClearColor(0f, 0f, 0f, 0f);
            glClear(GL_COLOR_BUFFER_BIT);
            glDisable(GL_SCISSOR_TEST);
        }
        return useMonoHalf;
    }
    private void error(Input input, Exception e) {
        Log.e("VideoOutput","Video output failed",e);
        if (input!=null) events.failed(input,e.getClass().getSimpleName());
    }
    void close(Input input) {
        gl.post(() -> {
            if (candidate==input) candidate=null;
            if (active==input) {
                active=null;
                if (geometryDrawScheduled) { gl.removeCallbacks(geometryRedraw); geometryDrawScheduled = false; }
                cancelIdle3DRelease();
                if (syncActive || pulsePhase != 0 || (held != null && held.count > 0)) exitSyncImmediate(true);
                if (depthPipeline != null) depthPipeline.releaseIdleResources();
            }
            if (input.decoder==null) return;
            current(idle);
            input.decoder.setOnFrameAvailableListener(null);
            input.surface.release(); input.decoder.release(); input.decoder=null;
            glDeleteTextures(1,new int[]{input.texture},0);
        });
    }
    void dispose() {
        gl.post(() -> {
            if (geometryDrawScheduled) { gl.removeCallbacks(geometryRedraw); geometryDrawScheduled = false; }
            if (depthPumpScheduled) { gl.removeCallbacks(depthPump); depthPumpScheduled = false; depthPumpDueNs = 0L; }
            gl.removeCallbacks(depthWakeupTask);
            depthWakeupPending.set(false);
            cancelHeldCallbacks();
            cancelIdle3DRelease();
            if (syncPulseScheduled) { gl.removeCallbacks(syncPulseTick); syncPulseScheduled = false; }
            if (egl!=EGL_NO_CONTEXT) {
                current(idle);
                exitSyncImmediate(true);
                if (held != null) { held.releasePrograms(); held = null; }
                if (depthPipeline!=null) { depthPipeline.dispose(); depthPipeline=null; }
                dropWindow(flat); dropWindow(pano); dropWindow(light);
                if (lighting!=null) lighting.close();
                if (program!=0) glDeleteProgram(program);
                eglMakeCurrent(display,EGL_NO_SURFACE,EGL_NO_SURFACE,EGL_NO_CONTEXT);
                eglDestroySurface(display,idle); eglDestroyContext(display,egl); eglTerminate(display);
                eglReleaseThread();
            }
            thread.quitSafely();
        });
    }

    private boolean queueHeldFrame(Input input, long mediaMs) {
        if (held == null) held = new HeldFrames();
        try {
            current(idle);
            if (held.width != input.width || held.height != input.height || held.count < 8) {
                held.ensure(input.width, input.height);
                displayedSlot = -1;
            }
        } catch (RuntimeException e) {
            Log.e("VideoOutput", "HeldFrames alloc failed, rolling back to 2D", e);
            exitSyncImmediate(true);
            if (depthPipeline != null) {
                depthPipeline.failAndStop(e.getMessage() != null ? e.getMessage() : "Frame-sync alloc failed");
            }
            return false;
        }
        if (lastArrivedMs >= 0L && (Math.abs(mediaMs - lastArrivedMs) > 650L || mediaMs < lastArrivedMs - 50L)) {
            flushSyncQueues(false);
        }
        lastArrivedMs = mediaMs;

        int slotIdx = held.acquireFreeSlot();
        if (slotIdx < 0) {
            int oldest = held.oldestQueuedSlot();
            if (oldest >= 0) {
                if (displayedSlot >= 0) {
                    held.slots[displayedSlot].state = HeldFrames.FREE;
                    slotIdx = displayedSlot;
                }
                held.slots[oldest].state = HeldFrames.DISPLAYED;
                displayedSlot = oldest;
                syncOverflowCount++;
                syncPresentedCount++;
                drawActive(true);
                if (slotIdx < 0) {
                    int nextOldest = held.oldestQueuedSlot();
                    if (nextOldest >= 0) {
                        held.slots[nextOldest].state = HeldFrames.FREE;
                        syncDroppedCount++;
                        slotIdx = nextOldest;
                    }
                }
            }
        }
        if (slotIdx < 0) return false;

        current(idle);
        held.copyFromOes(held.slots[slotIdx], input);
        HeldFrames.Slot dst = held.slots[slotIdx];
        dst.seq = input.frameSeq;
        dst.mediaMs = mediaMs;
        long now = System.nanoTime();
        dst.displayAtNs = syncPlaying ? (input.frameReleaseNs + syncDelayNs) : now;
        dst.state = HeldFrames.QUEUED;
        scheduleHeldPresent();
        return true;
    }

    private void scheduleHeldPresent() {
        if (!syncActive || held == null) {
            cancelHeldCallbacks();
            return;
        }
        long minDisplayAt = Long.MAX_VALUE;
        for (int i = 0; i < held.count; i++) {
            HeldFrames.Slot s = held.slots[i];
            if (s.state == HeldFrames.QUEUED && s.displayAtNs < minDisplayAt) {
                minDisplayAt = s.displayAtNs;
            }
        }
        if (minDisplayAt == Long.MAX_VALUE) {
            cancelHeldCallbacks();
            return;
        }
        long now = System.nanoTime();
        if (!syncPlaying) {
            if (minDisplayAt > now + HOLD_TOLERANCE_NS) {
                cancelHeldCallbacks();
                return;
            }
            if (!heldPresentScheduled) {
                heldPresentScheduled = true;
                gl.post(presentHeld);
            }
            return;
        }
        if (choreographer != null) {
            if (heldPresentScheduled) {
                gl.removeCallbacks(presentHeld);
                heldPresentScheduled = false;
            }
            if (heldPhaseDelayed) {
                return;
            }
            if (!heldVsyncScheduled) {
                heldVsyncScheduled = true;
                choreographer.postFrameCallback(heldVsyncCallback);
            }
            return;
        }
        if (heldPresentScheduled) {
            gl.removeCallbacks(presentHeld);
            heldPresentScheduled = false;
        }
        long delayNs = minDisplayAt - now - HOLD_TOLERANCE_NS;
        long delayMs = delayNs > 0L ? (delayNs / 1_000_000L) : 0L;
        heldPresentScheduled = true;
        gl.postDelayed(presentHeld, delayMs);
    }

    private boolean hasDueHeldSlot(long refNs) {
        if (held == null) return false;
        long toleranceNs = (choreographer != null && syncPlaying) ? (vsyncPeriodNs / 2L) : HOLD_TOLERANCE_NS;
        long cutoff = refNs + toleranceNs;
        for (int i = 0; i < held.count; i++) {
            HeldFrames.Slot s = held.slots[i];
            if (s.state == HeldFrames.QUEUED && s.displayAtNs <= cutoff) return true;
        }
        return false;
    }

    private void onHeldVsync(long frameTimeNanos) {
        if (!syncActive || !syncPlaying || held == null) return;
        long now = System.nanoTime();
        long refNs = Math.abs(frameTimeNanos - now) <= 200_000_000L ? frameTimeNanos : now;
        if (!vsyncRateLogged) {
            if (lastVsyncCallbackNs > 0L) {
                long dt = refNs - lastVsyncCallbackNs;
                if (dt >= 5_000_000L && dt <= 18_500_000L) {
                    vsyncIntervalSumNs += dt;
                    vsyncIntervalSamples++;
                    if (vsyncIntervalSamples >= 8) {
                        double avgMs = (vsyncIntervalSumNs / (double) vsyncIntervalSamples) / 1_000_000.0;
                        double obsHz = avgMs > 0.01 ? (1000.0 / avgMs) : 0.0;
                        Log.i("VideoOutput", String.format(java.util.Locale.US,
                            "Sync VSync timing: displayRefreshHz=%.2f vsyncPeriodMs=%.2f observedChoreoMs=%.2f (%.2f Hz) syncDelayMs=%d phaseOffsetMs=%d",
                            displayRefreshHz, vsyncPeriodNs / 1_000_000.0, avgMs, obsHz, syncDelayMs, VSYNC_GPU_PHASE_OFFSET_MS));
                        vsyncRateLogged = true;
                    }
                }
            }
            lastVsyncCallbackNs = refNs;
        }
        if (!hasDueHeldSlot(refNs)) {
            scheduleHeldPresent();
            return;
        }
        // Shift 5120x2160 stereo mesh submission +3ms past VSync start so Adreno GPU completion
        // avoids Unity's VSync+0ms eye-buffer burst and clears OVR::TimeWarp's 50/50 deadline edge.
        pendingVsyncRefNs = refNs;
        if (heldPhaseDelayed) {
            gl.removeCallbacks(presentHeldPhased);
        }
        heldPhaseDelayed = true;
        gl.postDelayed(presentHeldPhased, VSYNC_GPU_PHASE_OFFSET_MS);
    }

    private void onPresentHeld(long refNs) {
        if (!syncActive || held == null) return;
        long now = System.nanoTime();
        long toleranceNs = (choreographer != null && syncPlaying) ? (vsyncPeriodNs / 2L) : HOLD_TOLERANCE_NS;
        long cutoff = refNs + toleranceNs;
        int bestIdx = -1;
        long bestDisplayAt = Long.MIN_VALUE;
        for (int i = 0; i < held.count; i++) {
            HeldFrames.Slot s = held.slots[i];
            if (s.state == HeldFrames.QUEUED && s.displayAtNs <= cutoff) {
                if (s.displayAtNs > bestDisplayAt || (s.displayAtNs == bestDisplayAt && (bestIdx < 0 || s.seq > held.slots[bestIdx].seq))) {
                    bestDisplayAt = s.displayAtNs;
                    bestIdx = i;
                }
            }
        }
        if (bestIdx >= 0) {
            for (int i = 0; i < held.count; i++) {
                HeldFrames.Slot s = held.slots[i];
                if (i != bestIdx && s.state == HeldFrames.QUEUED && s.displayAtNs <= cutoff) {
                    s.state = HeldFrames.FREE;
                    syncDroppedCount++;
                }
            }
            if (displayedSlot >= 0 && displayedSlot != bestIdx) {
                held.slots[displayedSlot].state = HeldFrames.FREE;
            }
            held.slots[bestIdx].state = HeldFrames.DISPLAYED;
            displayedSlot = bestIdx;
            syncPresentedCount++;
            if (pulsePhase == 1 && pulsePeakDone && pulseFadeStartNs == 0L) {
                pulseFadeStartNs = now;
            }
            drawActive(true);
        }
        scheduleHeldPresent();
    }

    private void flushSyncQueues(boolean includeDisplayed) {
        cancelHeldCallbacks();
        if (held != null) {
            if (includeDisplayed) {
                held.flushAll();
                displayedSlot = -1;
                lastArrivedMs = -1L;
            } else {
                held.flushQueued();
            }
        } else if (includeDisplayed) {
            displayedSlot = -1;
            lastArrivedMs = -1L;
        }
        if (depthPipeline != null && includeDisplayed) {
            depthPipeline.onSyncWindowReset();
        }
    }

    private void exitSyncImmediate(boolean clearPulse) {
        exitSync(clearPulse, true);
    }

    private void exitSync(boolean clearPulse, boolean releasePool) {
        syncActive = false;
        SpatialAudio.setSyncDelayMs(0);
        cancelHeldCallbacks();
        lastVsyncCallbackNs = 0L;
        displayedSlot = -1;
        lastArrivedMs = -1L;
        if (releasePool) {
            cancelIdle3DRelease();
            if (held != null) held.release();
        } else {
            if (held != null) held.flushAll();
            scheduleIdle3DRelease();
        }
        if (clearPulse) {
            pulsePhase = 0;
            syncPulse = 0f;
            syncWave = 0f;
            pulsePeakDone = false;
            pulseStartNs = 0L;
            pulsePeakNs = 0L;
            pulseFadeStartNs = 0L;
            if (syncPulseScheduled) {
                gl.removeCallbacks(syncPulseTick);
                syncPulseScheduled = false;
            }
        }
    }

    private void enterSyncNow() {
        cancelIdle3DRelease();
        try {
            current(idle);
            refreshDisplayTiming();
            lastVsyncCallbackNs = 0L;
            vsyncIntervalSumNs = 0L;
            vsyncIntervalSamples = 0;
            vsyncRateLogged = false;
            if (held == null) held = new HeldFrames();
            held.ensure(active.width, active.height);
            syncActive = true;
            SpatialAudio.setSyncDelayMs(syncDelayMs + (choreographer != null ? (int) VSYNC_GPU_PHASE_OFFSET_MS : 0));
            displayedSlot = held.snapshotFromOes(active);
            lastArrivedMs = active.frameMs;
            syncPresentedCount = 0L;
            syncDroppedCount = 0L;
            syncOverflowCount = 0L;
            depthPipeline.onSyncWindowReset();
            // Kick depth inference immediately on the live frame (cuts paused/first-frame latency).
            depthPipeline.onFrameArrived(active, outputGeneration);
            if (!depthPipeline.isActiveOrExiting()) {
                exitSyncImmediate(true);
                return;
            }
            scheduleDepthPumpIfNeeded();
            long now = System.nanoTime();
            pulsePhase = 1;
            pulsePeakDone = true;
            pulseStartNs = now;
            pulsePeakNs = now;
            syncPulse = 1f;
            syncWave = 0f;
            pulseFadeStartNs = syncPlaying ? 0L : now;
            scheduleSyncPulseTick();
        } catch (RuntimeException e) {
            Log.e("VideoOutput", "Failed to enter frame-sync 3D, rolling back to 2D", e);
            exitSyncImmediate(true);
            if (depthPipeline != null) {
                depthPipeline.failAndStop(e.getMessage() != null ? e.getMessage() : "Frame-sync init failed");
            }
            drawActive(false);
        }
    }

    private boolean updateSyncState() {
        if (depthPipeline == null) return false;
        boolean wantEnter = depthPipeline.isEnabled() && !syncActive
            && active != null && active.live && active.frameMs >= 0 && active.layout == 0 && !panoMode && flatEnabled
            && active.width >= 64 && active.height >= 64;
        if (wantEnter) {
            if (!isEs3) {
                depthPipeline.failAndStop("GLES 3.0 required for frame-sync 3D");
                return false;
            }
            enterSyncNow();
            return false;
        }
        if (syncActive && !depthPipeline.isActiveOrExiting()) {
            // depthMix has already faded cleanly to 0; exit frame-sync immediately while retaining
            // the HeldFrames pool for 20s so toggling 2D<->3D incurs zero reallocation stutter.
            exitSync(true, false);
            if (active != null && active.live && active.frameMs >= 0) {
                drawActive(false);
                return true;
            }
            return false;
        }
        if (!syncActive && pulsePhase == 1 && !depthPipeline.isEnabled()) {
            if (!pulsePeakDone) {
                pulsePeakDone = true;
                pulseFadeStartNs = System.nanoTime();
            }
            scheduleSyncPulseTick();
        }
        return false;
    }

    private void scheduleSyncPulseTick() {
        if (syncPulseScheduled || pulsePhase == 0) return;
        syncPulseScheduled = true;
        long intervalMs = (syncActive && syncPlaying) ? 33L : 16L;
        gl.postDelayed(syncPulseTick, intervalMs);
    }

    private void sampleSyncPulseValues(long now) {
        if (pulsePhase == 0) return;
        syncWave = Math.max(0f, Math.min(1f, (float) (now - pulseStartNs) / (float) PULSE_WAVE_NS));
        if (!pulsePeakDone) {
            syncPulse = Math.max(0f, Math.min(1f, (float) (now - pulseStartNs) / (float) PULSE_RISE_NS));
        } else if (pulseFadeStartNs > 0L) {
            float rem = 1f - (float) (now - pulseFadeStartNs) / (float) PULSE_FALL_NS;
            syncPulse = rem <= 0.001f ? 0f : Math.min(1f, rem);
        } else {
            syncPulse = 1f;
        }
    }

    private void onSyncPulseTick() {
        if (pulsePhase == 0) return;
        long now = System.nanoTime();
        syncWave = Math.max(0f, Math.min(1f, (float) (now - pulseStartNs) / (float) PULSE_WAVE_NS));
        if (!pulsePeakDone) {
            float progress = Math.min(1f, (float) (now - pulseStartNs) / (float) PULSE_RISE_NS);
            syncPulse = progress;
            if (progress >= 1f) {
                pulsePeakDone = true;
                pulsePeakNs = now;
                syncPulse = 1f;
                pulseFadeStartNs = now;
            }
        } else {
            if (pulsePhase == 1 && pulseFadeStartNs == 0L && (now - pulsePeakNs) >= PULSE_HOLD_MAX_NS) {
                pulseFadeStartNs = now;
            }
            if (pulseFadeStartNs > 0L) {
                float rem = 1f - (float) (now - pulseFadeStartNs) / (float) PULSE_FALL_NS;
                if (rem <= 0.001f) {
                    syncPulse = 0f;
                    syncWave = 0f;
                    pulsePhase = 0;
                    pulsePeakDone = false;
                } else {
                    syncPulse = Math.min(1f, rem);
                }
            }
        }
        boolean recentlySwapped = syncActive && syncPlaying && (now - lastFlatSwapNs) < 28_000_000L;
        if (active != null && active.live && active.frameMs >= 0 && (!recentlySwapped || pulsePhase == 0)) {
            drawActive(false);
        }
        if (pulsePhase != 0) {
            scheduleSyncPulseTick();
        }
    }

    private static boolean canSupportHeldFrameSize(int w, int h) {
        if (w < 64 || h < 64) return false;
        int uvW = (w + 1) / 2;
        int uvH = (h + 1) / 2;
        long frameBytes = (long) w * h + 2L * uvW * uvH;
        return (HeldFrames.MAX_BYTES / Math.max(1L, frameBytes)) >= HeldFrames.MIN_SLOTS;
    }

    /** ES3 held-frame queue storing Y (R8) + half-res CbCr (RG8) for frame-exact 3D display. */
    private final class HeldFrames {
        static final int FREE = 0;
        static final int QUEUED = 1;
        static final int DISPLAYED = 2;

        static final long MAX_BYTES = 260L * 1024L * 1024L;
        static final int MIN_SLOTS = 8;
        static final int MAX_SLOTS = 14;

        private static final String HELD_QUAD_VS =
            "attribute vec2 aPosition;\n" +
            "varying vec2 vUv;\n" +
            "void main() {\n" +
            "    gl_Position = vec4(aPosition, 0.0, 1.0);\n" +
            "    vUv = aPosition * 0.5 + 0.5;\n" +
            "}\n";
        private static final String COPY_Y_FS =
            "#extension GL_OES_EGL_image_external : require\n" +
            "precision highp float;\n" +
            "uniform samplerExternalOES uOesTex;\n" +
            "uniform mat4 uTransform;\n" +
            "varying vec2 vUv;\n" +
            "void main() {\n" +
            "    vec2 oesUv = (uTransform * vec4(vUv.x, 1.0 - vUv.y, 0.0, 1.0)).xy;\n" +
            "    vec3 rgb = texture2D(uOesTex, oesUv).rgb;\n" +
            "    float y = dot(rgb, vec3(0.2126, 0.7152, 0.0722));\n" +
            "    gl_FragColor = vec4(y, 0.0, 0.0, 1.0);\n" +
            "}\n";
        private static final String COPY_UV_FS =
            "#extension GL_OES_EGL_image_external : require\n" +
            "precision highp float;\n" +
            "uniform samplerExternalOES uOesTex;\n" +
            "uniform mat4 uTransform;\n" +
            "varying vec2 vUv;\n" +
            "void main() {\n" +
            "    // Half-res UV texel centers sit exactly between 2x2 source pixels; hardware GL_LINEAR\n" +
            "    // averages all 4 source texels in 1 tap (4x fewer OES fetches, mathematically identical).\n" +
            "    vec2 oesUv = (uTransform * vec4(vUv.x, 1.0 - vUv.y, 0.0, 1.0)).xy;\n" +
            "    vec3 rgb = texture2D(uOesTex, oesUv).rgb;\n" +
            "    float y = dot(rgb, vec3(0.2126, 0.7152, 0.0722));\n" +
            "    float cb = (rgb.b - y) * (1.0 / 1.8556) + 0.5;\n" +
            "    float cr = (rgb.r - y) * (1.0 / 1.5748) + 0.5;\n" +
            "    gl_FragColor = vec4(clamp(cb, 0.0, 1.0), clamp(cr, 0.0, 1.0), 0.0, 1.0);\n" +
            "}\n";

        final class Slot {
            int yTex, yFbo;
            int uvTex, uvFbo;
            long seq = -1L;
            long mediaMs = -1L;
            long displayAtNs;
            int state = FREE;
        }

        Slot[] slots = new Slot[0];
        int count;
        int width, height, uvWidth, uvHeight;
        private int copyYProg, copyYPos, copyYOes, copyYTransform;
        private int copyUvProg, copyUvPos, copyUvOes, copyUvTransform;
        private final int[] lookupPair = new int[2];

        private void ensurePrograms() {
            if (copyYProg != 0 && copyUvProg != 0) return;
            copyYProg = link(HELD_QUAD_VS, COPY_Y_FS);
            copyYPos = glGetAttribLocation(copyYProg, "aPosition");
            copyYOes = glGetUniformLocation(copyYProg, "uOesTex");
            copyYTransform = glGetUniformLocation(copyYProg, "uTransform");

            copyUvProg = link(HELD_QUAD_VS, COPY_UV_FS);
            copyUvPos = glGetAttribLocation(copyUvProg, "aPosition");
            copyUvOes = glGetUniformLocation(copyUvProg, "uOesTex");
            copyUvTransform = glGetUniformLocation(copyUvProg, "uTransform");
        }

        private int link(String vsSrc, String fsSrc) {
            int vs = shader(GL_VERTEX_SHADER, vsSrc);
            int fs = shader(GL_FRAGMENT_SHADER, fsSrc);
            int p = glCreateProgram();
            glAttachShader(p, vs);
            glAttachShader(p, fs);
            glLinkProgram(p);
            glDeleteShader(vs);
            glDeleteShader(fs);
            int[] ok = new int[1];
            glGetProgramiv(p, GL_LINK_STATUS, ok, 0);
            if (ok[0] == 0) {
                String log = glGetProgramInfoLog(p);
                glDeleteProgram(p);
                throw new IllegalStateException("HeldFrames shader link failed: " + log);
            }
            return p;
        }

        boolean canSupport(int w, int h) {
            return canSupportHeldFrameSize(w, h);
        }

        void ensure(int w, int h) {
            if (w < 64 || h < 64) throw new IllegalStateException("Invalid held video size: " + w + "x" + h);
            if (count >= MIN_SLOTS && width == w && height == h) return;
            release();
            if (!isEs3) throw new IllegalStateException("GLES 3.0 required for frame sync");
            ensurePrograms();

            int uvW = (w + 1) / 2;
            int uvH = (h + 1) / 2;
            long frameBytes = (long) w * h + 2L * uvW * uvH;
            int n = (int) Math.min(MAX_SLOTS, MAX_BYTES / Math.max(1L, frameBytes));
            if (n < MIN_SLOTS) {
                throw new IllegalStateException("video too large for frame sync: " + w + "x" + h);
            }

            while (glGetError() != GL_NO_ERROR) {}
            Slot[] next = new Slot[n];
            int allocated = 0;
            try {
                for (int i = 0; i < n; i++) {
                    Slot s = new Slot();
                    next[i] = s;
                    allocated = i + 1;
                    int[] texIds = new int[2];
                    int[] fboIds = new int[2];
                    glGenTextures(2, texIds, 0);
                    glGenFramebuffers(2, fboIds, 0);
                    s.yTex = texIds[0];
                    s.uvTex = texIds[1];
                    s.yFbo = fboIds[0];
                    s.uvFbo = fboIds[1];

                    glBindTexture(GL_TEXTURE_2D, s.yTex);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
                    glTexImage2D(GL_TEXTURE_2D, 0, GLES30.GL_R8, w, h, 0, GLES30.GL_RED, GL_UNSIGNED_BYTE, null);
                    glBindFramebuffer(GL_FRAMEBUFFER, s.yFbo);
                    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, s.yTex, 0);
                    if (i == 0) {
                        int stY = glCheckFramebufferStatus(GL_FRAMEBUFFER);
                        if (stY != GL_FRAMEBUFFER_COMPLETE) {
                            throw new IllegalStateException("Y FBO incomplete: 0x" + Integer.toHexString(stY));
                        }
                    }

                    glBindTexture(GL_TEXTURE_2D, s.uvTex);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
                    glTexImage2D(GL_TEXTURE_2D, 0, GLES30.GL_RG8, uvW, uvH, 0, GLES30.GL_RG, GL_UNSIGNED_BYTE, null);
                    glBindFramebuffer(GL_FRAMEBUFFER, s.uvFbo);
                    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, s.uvTex, 0);
                    if (i == 0) {
                        int stUv = glCheckFramebufferStatus(GL_FRAMEBUFFER);
                        if (stUv != GL_FRAMEBUFFER_COMPLETE) {
                            throw new IllegalStateException("UV FBO incomplete: 0x" + Integer.toHexString(stUv));
                        }
                    }
                }
                int err = glGetError();
                if (err != GL_NO_ERROR) {
                    throw new IllegalStateException("GL error allocating HeldFrames (" + n + " slots " + w + "x" + h + "): 0x" + Integer.toHexString(err));
                }
            } catch (RuntimeException e) {
                glBindFramebuffer(GL_FRAMEBUFFER, 0);
                glBindTexture(GL_TEXTURE_2D, 0);
                slots = next;
                count = allocated;
                release();
                throw e;
            }
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            glBindTexture(GL_TEXTURE_2D, 0);
            slots = next;
            count = n;
            width = w;
            height = h;
            uvWidth = uvW;
            uvHeight = uvH;
        }

        void copyFromOes(Slot s, Input input) {
            glBindFramebuffer(GL_FRAMEBUFFER, s.yFbo);
            glViewport(0, 0, width, height);
            glUseProgram(copyYProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, input.texture);
            glVertexAttribPointer(copyYPos, 2, GL_FLOAT, false, 0, quad);
            glEnableVertexAttribArray(copyYPos);
            glUniform1i(copyYOes, 0);
            glUniformMatrix4fv(copyYTransform, 1, false, input.matrix, 0);
            glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);

            glBindFramebuffer(GL_FRAMEBUFFER, s.uvFbo);
            glViewport(0, 0, uvWidth, uvHeight);
            glUseProgram(copyUvProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, input.texture);
            glVertexAttribPointer(copyUvPos, 2, GL_FLOAT, false, 0, quad);
            glEnableVertexAttribArray(copyUvPos);
            glUniform1i(copyUvOes, 0);
            glUniformMatrix4fv(copyUvTransform, 1, false, input.matrix, 0);
            glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);

            glBindFramebuffer(GL_FRAMEBUFFER, 0);
        }

        int snapshotFromOes(Input input) {
            int idx = displayedSlot >= 0 && displayedSlot < count ? displayedSlot : acquireFreeSlot();
            if (idx < 0) return -1;
            copyFromOes(slots[idx], input);
            Slot s = slots[idx];
            s.seq = input.frameSeq;
            s.mediaMs = input.frameMs;
            s.displayAtNs = System.nanoTime();
            s.state = DISPLAYED;
            return idx;
        }

        int acquireFreeSlot() {
            for (int i = 0; i < count; i++) {
                if (slots[i].state == FREE) return i;
            }
            return -1;
        }

        int oldestQueuedSlot() {
            int best = -1;
            long bestAt = Long.MAX_VALUE;
            for (int i = 0; i < count; i++) {
                Slot s = slots[i];
                if (s.state == QUEUED) {
                    if (s.displayAtNs < bestAt || (s.displayAtNs == bestAt && (best < 0 || s.seq < slots[best].seq))) {
                        bestAt = s.displayAtNs;
                        best = i;
                    }
                }
            }
            return best;
        }

        boolean hasQueued() {
            for (int i = 0; i < count; i++) {
                if (slots[i].state == QUEUED) return true;
            }
            return false;
        }

        int queuedCount() {
            int q = 0;
            for (int i = 0; i < count; i++) {
                if (slots[i].state == QUEUED) q++;
            }
            return q;
        }

        void flushQueued() {
            for (int i = 0; i < count; i++) {
                Slot s = slots[i];
                if (s.state == QUEUED) {
                    s.state = FREE;
                    s.seq = -1L;
                    s.mediaMs = -1L;
                    s.displayAtNs = 0L;
                }
            }
        }

        void flushAll() {
            for (int i = 0; i < count; i++) {
                Slot s = slots[i];
                s.state = FREE;
                s.seq = -1L;
                s.mediaMs = -1L;
                s.displayAtNs = 0L;
            }
        }

        void shiftQueuedDisplayTimes(long deltaNs) {
            if (deltaNs <= 0L) return;
            for (int i = 0; i < count; i++) {
                Slot s = slots[i];
                if (s.state == QUEUED) s.displayAtNs += deltaNs;
            }
        }

        int[] texturesForSeq(long seq) {
            for (int i = 0; i < count; i++) {
                Slot s = slots[i];
                if (s.state != FREE && s.seq == seq && s.yTex != 0 && s.uvTex != 0) {
                    lookupPair[0] = s.yTex;
                    lookupPair[1] = s.uvTex;
                    return lookupPair;
                }
            }
            return null;
        }

        void release() {
            for (int i = 0; i < count; i++) {
                Slot s = slots[i];
                if (s == null) continue;
                if (s.yFbo != 0) { glDeleteFramebuffers(1, new int[]{s.yFbo}, 0); s.yFbo = 0; }
                if (s.uvFbo != 0) { glDeleteFramebuffers(1, new int[]{s.uvFbo}, 0); s.uvFbo = 0; }
                if (s.yTex != 0) { glDeleteTextures(1, new int[]{s.yTex}, 0); s.yTex = 0; }
                if (s.uvTex != 0) { glDeleteTextures(1, new int[]{s.uvTex}, 0); s.uvTex = 0; }
                s.state = FREE;
                s.seq = -1L;
                s.mediaMs = -1L;
                s.displayAtNs = 0L;
            }
            slots = new Slot[0];
            count = 0;
            width = 0;
            height = 0;
            uvWidth = 0;
            uvHeight = 0;
        }

        void releasePrograms() {
            release();
            if (copyYProg != 0) { glDeleteProgram(copyYProg); copyYProg = 0; }
            if (copyUvProg != 0) { glDeleteProgram(copyUvProg); copyUvProg = 0; }
        }
    }
}
