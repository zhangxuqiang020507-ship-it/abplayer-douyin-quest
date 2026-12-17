package com.abplayer.xr.debugrec;

import android.app.Activity;
import android.content.Context;
import android.content.Intent;
import android.os.Build;
import android.util.Log;

import java.io.File;

/**
 * Modular Android MediaProjection screen recorder bridge for ABPlayer Field Debug.
 * Excluded cleanly from builds when ABPLAYER_FIELD_DEBUG is disabled.
 */
public final class ScreenRecorder {
    static final String TAG = "ABPlayerFieldDebugRec";

    public static final int STATE_IDLE = 0;
    public static final int STATE_REQUESTING = 1;
    public static final int STATE_RECORDING = 2;
    public static final int STATE_STOPPING = 3;

    private static final Object LOCK = new Object();
    private static volatile int state = STATE_IDLE;
    private static volatile long activeSessionToken = 0L;
    private static volatile String lastError = "";
    private static volatile String lastOutputPath = "";
    private static volatile String recordedResolution = "";
    private static volatile long startedAtMs = 0L;
    private static volatile long startedEpochMs = 0L;

    static volatile String pendingOutputPath = "";
    static volatile int pendingMaxWidth = 640;
    static volatile int pendingMaxHeight = 360;
    static volatile int pendingFps = 30;
    static volatile int pendingBitrate = 1_500_000;

    private static Context appContext;

    private ScreenRecorder() {}

    public static boolean start(Activity unityActivity, String outputPath, int maxWidth, int maxHeight, int fps, int bitrate) {
        if (unityActivity == null || outputPath == null || outputPath.isEmpty()) {
            lastError = "invalid_arguments";
            return false;
        }
        long token;
        synchronized (LOCK) {
            if (state != STATE_IDLE) {
                lastError = "already_active";
                return false;
            }
            appContext = unityActivity.getApplicationContext();
            File outFile = new File(outputPath);
            File parent = outFile.getParentFile();
            if (parent != null && !parent.exists() && !parent.mkdirs()) {
                lastError = "mkdir_failed";
                return false;
            }
            pendingOutputPath = outputPath;
            pendingMaxWidth = Math.max(320, maxWidth);
            pendingMaxHeight = Math.max(240, maxHeight);
            pendingFps = Math.max(15, Math.min(60, fps));
            pendingBitrate = Math.max(1_000_000, Math.min(20_000_000, bitrate));
            lastError = "";
            lastOutputPath = outputPath;
            recordedResolution = "";
            startedAtMs = 0L;
            startedEpochMs = 0L;
            token = ++activeSessionToken;
            state = STATE_REQUESTING;
        }

        try {
            Intent intent = new Intent(unityActivity, ScreenRecordActivity.class);
            intent.addFlags(Intent.FLAG_ACTIVITY_NO_ANIMATION);
            intent.putExtra(ScreenRecordService.EXTRA_SESSION_TOKEN, token);
            unityActivity.startActivity(intent);
            return true;
        } catch (Throwable t) {
            Log.e(TAG, "Failed to launch screen capture consent activity", t);
            fail(token, "launch_consent_failed:" + t.getClass().getSimpleName());
            return false;
        }
    }

    public static void stop() {
        Context ctx;
        long stopToken;
        synchronized (LOCK) {
            if (state == STATE_IDLE || state == STATE_STOPPING) return;
            if (state == STATE_REQUESTING) {
                // Invalidate any in-flight consent/service startup immediately so a late startForegroundService
                // cannot resurrect recording after the user already cancelled.
                activeSessionToken++;
                state = STATE_IDLE;
                lastError = "cancelled_while_requesting";
                return;
            }
            stopToken = activeSessionToken;
            state = STATE_STOPPING;
            ctx = appContext;
        }
        if (ctx != null) {
            try {
                Intent stopIntent = new Intent(ctx, ScreenRecordService.class);
                stopIntent.setAction(ScreenRecordService.ACTION_STOP);
                stopIntent.putExtra(ScreenRecordService.EXTRA_SESSION_TOKEN, stopToken);
                ctx.startService(stopIntent);
            } catch (Throwable t) {
                Log.e(TAG, "Failed to dispatch stop intent", t);
                ScreenRecordService.stopActiveNow(stopToken);
            }
        } else {
            ScreenRecordService.stopActiveNow(stopToken);
        }
    }

    public static int getState() { return state; }
    public static boolean isRecording() { return state == STATE_RECORDING; }
    public static String getLastError() { return lastError != null ? lastError : ""; }
    public static String getLastOutputPath() { return lastOutputPath != null ? lastOutputPath : ""; }
    public static String getRecordedResolution() { return recordedResolution != null ? recordedResolution : ""; }
    public static long getStartedAtMs() { return startedAtMs; }
    public static long getStartedEpochMs() { return startedEpochMs; }

    public static boolean startTelemetry(String sessionDir) { return VrApiLogcatCollector.start(sessionDir); }
    public static void stopTelemetry() { VrApiLogcatCollector.stop(); }
    public static String getTelemetryStatus() { return VrApiLogcatCollector.getStatus(); }
    public static int getVrApiCount() { return VrApiLogcatCollector.getVrApiCount(); }
    public static int getNativeLogCount() { return VrApiLogcatCollector.getNativeLogCount(); }
    public static String getTelemetrySummaryJson() { return VrApiLogcatCollector.getSummaryJson(); }

    static void onConsentGranted(Context context, long token, int resultCode, Intent resultData) {
        synchronized (LOCK) {
            if (token == 0L || token != activeSessionToken || state != STATE_REQUESTING) {
                Log.w(TAG, "Consent returned for stale or cancelled session (token=" + token + ")");
                return;
            }
            appContext = context.getApplicationContext();
        }
        try {
            Intent svc = new Intent(context, ScreenRecordService.class);
            svc.setAction(ScreenRecordService.ACTION_START);
            svc.putExtra(ScreenRecordService.EXTRA_SESSION_TOKEN, token);
            svc.putExtra(ScreenRecordService.EXTRA_RESULT_CODE, resultCode);
            svc.putExtra(ScreenRecordService.EXTRA_RESULT_DATA, resultData);
            svc.putExtra(ScreenRecordService.EXTRA_OUTPUT_PATH, pendingOutputPath);
            svc.putExtra(ScreenRecordService.EXTRA_MAX_WIDTH, pendingMaxWidth);
            svc.putExtra(ScreenRecordService.EXTRA_MAX_HEIGHT, pendingMaxHeight);
            svc.putExtra(ScreenRecordService.EXTRA_FPS, pendingFps);
            svc.putExtra(ScreenRecordService.EXTRA_BITRATE, pendingBitrate);
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(svc);
            } else {
                context.startService(svc);
            }
        } catch (Throwable t) {
            Log.e(TAG, "Failed to start foreground recording service", t);
            fail(token, "start_service_failed:" + t.getClass().getSimpleName() + ":" + t.getMessage());
        }
    }

    static boolean isSessionTokenCurrent(long token) {
        synchronized (LOCK) {
            return token != 0L && token == activeSessionToken && state == STATE_REQUESTING;
        }
    }

    static boolean onRecordingStarted(long token, String resolution, long elapsedMs) {
        synchronized (LOCK) {
            if (token == 0L || token != activeSessionToken || state != STATE_REQUESTING) {
                Log.w(TAG, "Discarding stale ScreenRecordService start after cancellation (token=" + token + ")");
                return false;
            }
            recordedResolution = resolution;
            startedAtMs = elapsedMs;
            startedEpochMs = System.currentTimeMillis();
            lastError = "";
            state = STATE_RECORDING;
        }
        Log.i(TAG, "Screen recording started: " + resolution + " -> " + lastOutputPath);
        return true;
    }

    static void onRecordingStopped(long token, String errorOrEmpty) {
        synchronized (LOCK) {
            if (token != 0L && token != activeSessionToken) {
                return;
            }
            if (errorOrEmpty != null && !errorOrEmpty.isEmpty()) {
                lastError = errorOrEmpty;
            }
            state = STATE_IDLE;
        }
        Log.i(TAG, "Screen recording stopped. error=" + (errorOrEmpty == null ? "" : errorOrEmpty));
    }

    static void fail(long token, String reason) {
        synchronized (LOCK) {
            if (token != 0L && token != activeSessionToken) {
                return;
            }
            lastError = reason != null ? reason : "unknown_error";
            state = STATE_IDLE;
        }
        Log.w(TAG, "Screen recording failed: " + lastError);
    }

    static void fail(String reason) {
        fail(0L, reason);
    }
}
