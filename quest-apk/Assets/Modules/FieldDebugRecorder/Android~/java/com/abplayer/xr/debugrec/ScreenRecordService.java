package com.abplayer.xr.debugrec;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.Service;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.hardware.display.DisplayManager;
import android.hardware.display.VirtualDisplay;
import android.media.MediaRecorder;
import android.media.projection.MediaProjection;
import android.media.projection.MediaProjectionManager;
import android.os.Build;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.SystemClock;
import android.util.DisplayMetrics;
import android.util.Log;
import android.view.Display;

import java.io.File;

/**
 * Android 14 / Quest 3 compliant MediaProjection ForegroundService.
 * Uses FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION and registers MediaProjection.Callback
 * before VirtualDisplay creation.
 */
public final class ScreenRecordService extends Service {
    static final String ACTION_START = "com.abplayer.xr.debugrec.START";
    static final String ACTION_STOP = "com.abplayer.xr.debugrec.STOP";
    static final String EXTRA_SESSION_TOKEN = "session_token";
    static final String EXTRA_RESULT_CODE = "result_code";
    static final String EXTRA_RESULT_DATA = "result_data";
    static final String EXTRA_OUTPUT_PATH = "output_path";
    static final String EXTRA_MAX_WIDTH = "max_width";
    static final String EXTRA_MAX_HEIGHT = "max_height";
    static final String EXTRA_FPS = "fps";
    static final String EXTRA_BITRATE = "bitrate";

    private static final String CHANNEL_ID = "abplayer_field_debug_record";
    private static final int NOTIFICATION_ID = 48193;

    private static volatile ScreenRecordService activeInstance;

    private final Handler mainHandler = new Handler(Looper.getMainLooper());
    private MediaProjection projection;
    private VirtualDisplay virtualDisplay;
    private MediaRecorder recorder;
    private String currentOutputPath;
    private long currentSessionToken;
    private long startElapsedMs;
    private boolean recording;

    private final MediaProjection.Callback projectionCallback = new MediaProjection.Callback() {
        @Override
        public void onStop() {
            Log.w(ScreenRecorder.TAG, "MediaProjection stopped by system");
            stopRecordingInternal("projection_stopped_by_system");
        }
    };

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent == null) {
            stopSelf();
            return START_NOT_STICKY;
        }
        String action = intent.getAction();
        if (ACTION_STOP.equals(action)) {
            long stopToken = intent.getLongExtra(EXTRA_SESSION_TOKEN, 0L);
            if (stopToken == 0L || currentSessionToken == 0L || stopToken == currentSessionToken) {
                stopRecordingInternal("");
            }
            return START_NOT_STICKY;
        }
        if (ACTION_START.equals(action)) {
            activeInstance = this;
            startRecordingInternal(intent);
        }
        return START_NOT_STICKY;
    }

    static void stopActiveNow(long stopToken) {
        ScreenRecordService inst = activeInstance;
        if (inst != null) {
            inst.mainHandler.post(() -> {
                if (stopToken == 0L || inst.currentSessionToken == 0L || stopToken == inst.currentSessionToken) {
                    inst.stopRecordingInternal("");
                }
            });
        } else {
            ScreenRecorder.onRecordingStopped(stopToken, "");
        }
    }

    private void startRecordingInternal(Intent intent) {
        long token = intent.getLongExtra(EXTRA_SESSION_TOKEN, 0L);
        currentSessionToken = token;
        try {
            promoteToForeground();
        } catch (Throwable t) {
            Log.e(ScreenRecorder.TAG, "startForeground failed", t);
            ScreenRecorder.fail(token, "foreground_failed:" + t.getClass().getSimpleName() + ":" + t.getMessage());
            stopSelf();
            return;
        }

        if (!ScreenRecorder.isSessionTokenCurrent(token)) {
            Log.i(ScreenRecorder.TAG, "Skipping stale ScreenRecordService start (already cancelled)");
            stopRecordingInternal("");
            return;
        }

        int resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, 0);
        Intent resultData = intent.getParcelableExtra(EXTRA_RESULT_DATA);
        String outputPath = intent.getStringExtra(EXTRA_OUTPUT_PATH);
        int maxW = intent.getIntExtra(EXTRA_MAX_WIDTH, 640);
        int maxH = intent.getIntExtra(EXTRA_MAX_HEIGHT, 360);
        int fps = intent.getIntExtra(EXTRA_FPS, 30);
        int bitrate = intent.getIntExtra(EXTRA_BITRATE, 1_500_000);

        if (resultData == null || outputPath == null || outputPath.isEmpty()) {
            cleanupAndFail(token, "missing_capture_extras");
            return;
        }

        try {
            MediaProjectionManager mpm = (MediaProjectionManager) getSystemService(MEDIA_PROJECTION_SERVICE);
            if (mpm == null) {
                cleanupAndFail(token, "no_media_projection_manager");
                return;
            }
            projection = mpm.getMediaProjection(resultCode, resultData);
            if (projection == null) {
                cleanupAndFail(token, "get_media_projection_null");
                return;
            }
            // Required on Android 14 (API 34) BEFORE createVirtualDisplay.
            projection.registerCallback(projectionCallback, mainHandler);

            DisplayMetrics dm = new DisplayMetrics();
            DisplayManager displayManager = (DisplayManager) getSystemService(DISPLAY_SERVICE);
            Display defaultDisplay = displayManager != null ? displayManager.getDisplay(Display.DEFAULT_DISPLAY) : null;
            if (defaultDisplay != null) {
                defaultDisplay.getRealMetrics(dm);
            } else {
                dm = getResources().getDisplayMetrics();
            }
            int srcW = Math.max(640, dm.widthPixels);
            int srcH = Math.max(480, dm.heightPixels);
            if (maxW > maxH && srcW < srcH) {
                int tmp = srcW;
                srcW = srcH;
                srcH = tmp;
            }
            int dpi = Math.max(120, dm.densityDpi);

            float scale = Math.min(1f, Math.min((float) maxW / srcW, (float) maxH / srcH));
            // Align to multiples of 16 for Qualcomm Snapdragon XR2 H.264 hardware encoder compatibility.
            int recW = Math.max(320, ((int) (srcW * scale) / 16) * 16);
            int recH = Math.max(240, ((int) (srcH * scale) / 16) * 16);

            currentOutputPath = outputPath;
            recorder = Build.VERSION.SDK_INT >= 31 ? new MediaRecorder(this) : new MediaRecorder();
            recorder.setVideoSource(MediaRecorder.VideoSource.SURFACE);
            recorder.setOutputFormat(MediaRecorder.OutputFormat.MPEG_4);
            recorder.setVideoEncoder(MediaRecorder.VideoEncoder.H264);
            recorder.setVideoSize(recW, recH);
            recorder.setVideoFrameRate(fps);
            recorder.setVideoEncodingBitRate(bitrate);
            recorder.setOutputFile(outputPath);
            recorder.prepare();

            if (!ScreenRecorder.isSessionTokenCurrent(token)) {
                Log.i(ScreenRecorder.TAG, "Cancelled before VirtualDisplay/recorder.start, releasing cleanly");
                stopRecordingInternal("");
                return;
            }

            virtualDisplay = projection.createVirtualDisplay(
                    "ABPlayerFieldDebug",
                    recW, recH, dpi,
                    DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR,
                    recorder.getSurface(),
                    null,
                    mainHandler);

            recorder.start();
            recording = true;
            startElapsedMs = SystemClock.elapsedRealtime();
            if (!ScreenRecorder.onRecordingStarted(token, recW + "x" + recH, startElapsedMs)) {
                stopRecordingInternal("");
            }
        } catch (Throwable t) {
            Log.e(ScreenRecorder.TAG, "Failed to start MediaRecorder / VirtualDisplay", t);
            cleanupAndFail(token, "recorder_start_failed:" + t.getClass().getSimpleName() + ":" + t.getMessage());
        }
    }

    private void promoteToForeground() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            NotificationManager nm = (NotificationManager) getSystemService(NOTIFICATION_SERVICE);
            if (nm != null && nm.getNotificationChannel(CHANNEL_ID) == null) {
                NotificationChannel ch = new NotificationChannel(
                        CHANNEL_ID,
                        "ABPlayer Field Debug Recording",
                        NotificationManager.IMPORTANCE_LOW);
                ch.setSound(null, null);
                ch.enableVibration(false);
                nm.createNotificationChannel(ch);
            }
        }
        Notification.Builder builder = Build.VERSION.SDK_INT >= Build.VERSION_CODES.O
                ? new Notification.Builder(this, CHANNEL_ID)
                : new Notification.Builder(this);
        int icon = getApplicationInfo().icon != 0 ? getApplicationInfo().icon : android.R.drawable.ic_media_play;
        Notification notification = builder
                .setContentTitle("ABPlayer 诊断录屏中")
                .setContentText("正在记录画面与运行时日志")
                .setSmallIcon(icon)
                .setOngoing(true)
                .build();
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION);
        } else {
            startForeground(NOTIFICATION_ID, notification);
        }
    }

    private void stopRecordingInternal(String reason) {
        String error = reason != null ? reason : "";
        boolean wasRecording = recording;
        recording = false;

        if (virtualDisplay != null) {
            try { virtualDisplay.release(); } catch (Throwable ignored) {}
            virtualDisplay = null;
        }
        if (recorder != null) {
            if (wasRecording) {
                try {
                    recorder.stop();
                } catch (Throwable t) {
                    long elapsed = SystemClock.elapsedRealtime() - startElapsedMs;
                    Log.w(ScreenRecorder.TAG, "MediaRecorder.stop threw after " + elapsed + "ms", t);
                    if (error.isEmpty()) error = "recorder_stop_short_or_failed:" + t.getClass().getSimpleName();
                    if (currentOutputPath != null) {
                        File f = new File(currentOutputPath);
                        if (f.exists() && f.length() < 1024) {
                            //noinspection ResultOfMethodCallIgnored
                            f.delete();
                        }
                    }
                }
            }
            try { recorder.reset(); } catch (Throwable ignored) {}
            try { recorder.release(); } catch (Throwable ignored) {}
            recorder = null;
        }
        if (projection != null) {
            try { projection.unregisterCallback(projectionCallback); } catch (Throwable ignored) {}
            try { projection.stop(); } catch (Throwable ignored) {}
            projection = null;
        }

        if (activeInstance == this) activeInstance = null;
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
                stopForeground(STOP_FOREGROUND_REMOVE);
            } else {
                //noinspection deprecation
                stopForeground(true);
            }
        } catch (Throwable ignored) {}
        ScreenRecorder.onRecordingStopped(currentSessionToken, error);
        stopSelf();
    }

    private void cleanupAndFail(long token, String reason) {
        recording = false;
        if (virtualDisplay != null) {
            try { virtualDisplay.release(); } catch (Throwable ignored) {}
            virtualDisplay = null;
        }
        if (recorder != null) {
            try { recorder.reset(); } catch (Throwable ignored) {}
            try { recorder.release(); } catch (Throwable ignored) {}
            recorder = null;
        }
        if (projection != null) {
            try { projection.unregisterCallback(projectionCallback); } catch (Throwable ignored) {}
            try { projection.stop(); } catch (Throwable ignored) {}
            projection = null;
        }
        if (activeInstance == this) activeInstance = null;
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) stopForeground(STOP_FOREGROUND_REMOVE);
        } catch (Throwable ignored) {}
        ScreenRecorder.fail(token, reason);
        stopSelf();
    }

    @Override
    public void onDestroy() {
        if (recording || projection != null || recorder != null) {
            stopRecordingInternal("service_destroyed");
        }
        if (activeInstance == this) activeInstance = null;
        super.onDestroy();
    }
}
