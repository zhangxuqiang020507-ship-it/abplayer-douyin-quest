package com.abplayer.xr.debugrec;

import android.os.Build;
import android.os.Process;
import android.util.Log;

import java.io.BufferedReader;
import java.io.BufferedWriter;
import java.io.File;
import java.io.FileOutputStream;
import java.io.InputStreamReader;
import java.io.OutputStreamWriter;
import java.nio.charset.StandardCharsets;
import java.util.Locale;
import java.util.concurrent.TimeUnit;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * Lightweight own-PID logcat collector for Quest 3 VrApi 1Hz telemetry and native playback/3D logs.
 * Each recording session owns an isolated Session instance so stale/slow threads can never mutate
 * a subsequent session's metrics, files, or lifecycle status.
 */
final class VrApiLogcatCollector {
    private static final String TAG = ScreenRecorder.TAG;
    private static final Pattern EPOCH_RE = Pattern.compile("^\\s*(\\d+\\.\\d+)\\s+\\d+\\s+\\d+\\s+[VDIWEFA]\\s+([^:]+?)\\s*:\\s?(.*)$");
    private static final Pattern FPS_RE = Pattern.compile("FPS=(\\d+)/(\\d+)");
    private static final Pattern STALE_RE = Pattern.compile("\\bStale=(\\d+)");
    private static final Pattern STALE_HIST_RE = Pattern.compile("Stale2/5/10/max=\\d+/\\d+/\\d+/(\\d+)");
    private static final Pattern TEAR_RE = Pattern.compile("\\bTear=(\\d+)");
    private static final Pattern APP_RE = Pattern.compile("\\bApp=([\\d.]+)");
    private static final Pattern GPU_RE = Pattern.compile("\\bGPU%=([\\d.]+)");
    private static final Pattern FREE_RE = Pattern.compile("\\bFree=(\\d+)");

    private static final class Session {
        volatile boolean running = true;
        volatile boolean stopRequested = false;
        volatile String status = "starting";
        volatile int vrapiCount;
        volatile int nativeCount;
        volatile int fpsMin = Integer.MAX_VALUE;
        volatile long fpsSum;
        volatile int targetFps;
        volatile int staleTotal;
        volatile int staleMaxBurst;
        volatile int tearTotal;
        volatile double appMsSum;
        volatile double gpuPctSum;
        volatile int freeMbMin = Integer.MAX_VALUE;
        volatile double lastSampleEpoch;
        volatile int exitCode = Integer.MIN_VALUE;
        volatile String firstDiagLine = "";

        java.lang.Process process;
        Thread thread;

        void accumulateVrApi(double epoch, String msg) {
            Matcher mFps = FPS_RE.matcher(msg);
            if (!mFps.find()) return;
            try {
                int fps = Integer.parseInt(mFps.group(1));
                int tgt = Integer.parseInt(mFps.group(2));
                vrapiCount++;
                lastSampleEpoch = epoch;
                fpsSum += fps;
                if (fps < fpsMin) fpsMin = fps;
                if (tgt > 0) targetFps = tgt;

                Matcher mStale = STALE_RE.matcher(msg);
                if (mStale.find()) staleTotal += Integer.parseInt(mStale.group(1));
                Matcher mHist = STALE_HIST_RE.matcher(msg);
                if (mHist.find()) {
                    int burst = Integer.parseInt(mHist.group(1));
                    if (burst > staleMaxBurst) staleMaxBurst = burst;
                }
                Matcher mTear = TEAR_RE.matcher(msg);
                if (mTear.find()) tearTotal += Integer.parseInt(mTear.group(1));
                Matcher mApp = APP_RE.matcher(msg);
                if (mApp.find()) appMsSum += Double.parseDouble(mApp.group(1));
                Matcher mGpu = GPU_RE.matcher(msg);
                if (mGpu.find()) gpuPctSum += Double.parseDouble(mGpu.group(1));
                Matcher mFree = FREE_RE.matcher(msg);
                if (mFree.find()) {
                    int freeMb = Integer.parseInt(mFree.group(1));
                    if (freeMb < freeMbMin) freeMbMin = freeMb;
                }
            } catch (NumberFormatException ignored) {}
        }

        String toSummaryJson() {
            int n = vrapiCount;
            double avgFps = n > 0 ? (double) fpsSum / n : 0.0;
            int minFps = n > 0 && fpsMin != Integer.MAX_VALUE ? fpsMin : 0;
            double avgAppMs = n > 0 ? appMsSum / n : 0.0;
            double avgGpuPct = n > 0 ? (gpuPctSum / n) * 100.0 : 0.0;
            int minFree = n > 0 && freeMbMin != Integer.MAX_VALUE ? freeMbMin : 0;
            String safeStatus = sanitizeJson(status);
            String safeDiag = sanitizeJson(firstDiagLine);
            return String.format(
                    Locale.US,
                    "{\"status\":\"%s\",\"vrapiSamples\":%d,\"nativeLines\":%d,\"targetFps\":%d,\"avgFps\":%.1f,\"minFps\":%d,\"staleTotal\":%d,\"staleMaxBurst\":%d,\"tearTotal\":%d,\"avgAppMs\":%.2f,\"avgGpuPct\":%.1f,\"minFreeMb\":%d,\"lastSampleEpoch\":%.3f,\"exitCode\":%d,\"diag\":\"%s\"}",
                    safeStatus, n, nativeCount, targetFps, avgFps, minFps, staleTotal, staleMaxBurst, tearTotal,
                    avgAppMs, avgGpuPct, minFree, lastSampleEpoch, exitCode == Integer.MIN_VALUE ? 0 : exitCode, safeDiag
            );
        }
    }

    private static final Object LOCK = new Object();
    private static volatile Session activeSession;
    private static volatile Session lastSession;

    private VrApiLogcatCollector() {}

    static boolean start(String sessionDirPath) {
        stop();
        Session session = new Session();
        if (sessionDirPath == null || sessionDirPath.isEmpty()) {
            session.running = false;
            session.status = "error:empty_session_dir";
            synchronized (LOCK) { lastSession = session; }
            return false;
        }
        File dir = new File(sessionDirPath);
        if (!dir.exists() && !dir.mkdirs()) {
            session.running = false;
            session.status = "error:mkdir_failed";
            synchronized (LOCK) { lastSession = session; }
            return false;
        }

        final File vrapiFile = new File(dir, "vrapi.log");
        final File nativeFile = new File(dir, "native.log");
        final double startEpochSec = System.currentTimeMillis() / 1000.0;
        final int pid = Process.myPid();

        java.lang.Process proc = null;
        try {
            ProcessBuilder pb = new ProcessBuilder(
                    "/system/bin/logcat",
                    "-b", "main",
                    "-v", "epoch",
                    "-T", "1",
                    "--pid=" + pid,
                    "-s",
                    "VrApi:I",
                    "ABPlayerDepth:I",
                    "VideoOutput:I",
                    "PlayerAPI:I",
                    "ExoPlayerImpl:I",
                    "ABPlayerVulkan:I",
                    "ABPlayerLighting:W",
                    "ABPlayerFieldDebugRec:I"
            );
            pb.redirectErrorStream(true);
            proc = pb.start();
            session.process = proc;
            session.status = "active";

            final java.lang.Process startedProc = proc;
            Thread t = new Thread(() -> runLoop(session, startedProc, vrapiFile, nativeFile, startEpochSec), "ABPlayerFieldDebugVrApi");
            t.setDaemon(true);
            session.thread = t;
            synchronized (LOCK) {
                activeSession = session;
                lastSession = session;
            }
            t.start();
            return true;
        } catch (Throwable ex) {
            Log.w(TAG, "Failed to start own-PID VrApi logcat collector", ex);
            session.running = false;
            session.status = "error:" + ex.getClass().getSimpleName() + ":" + ex.getMessage();
            if (proc != null) {
                destroyProcess(proc);
            }
            synchronized (LOCK) {
                if (activeSession == session) activeSession = null;
                lastSession = session;
            }
            return false;
        }
    }

    static void stop() {
        Session session;
        java.lang.Process proc;
        Thread t;
        synchronized (LOCK) {
            session = activeSession;
            activeSession = null;
            if (session == null) return;
            session.stopRequested = true;
            session.running = false;
            proc = session.process;
            t = session.thread;
        }
        if (proc != null) {
            destroyProcess(proc);
        }
        if (t != null && t != Thread.currentThread()) {
            // Bounded wait (250ms) so Unity main thread never stalls noticeably;
            // Session isolation guarantees a slow thread cannot touch any future session.
            try { t.join(250); } catch (InterruptedException ignored) { Thread.currentThread().interrupt(); }
        }
        if ("active".equals(session.status) || "starting".equals(session.status)) {
            session.status = "stopped";
        }
    }

    static String getStatus() {
        Session s = latestSession();
        return s != null && s.status != null ? s.status : "idle";
    }

    static int getVrApiCount() {
        Session s = latestSession();
        return s != null ? s.vrapiCount : 0;
    }

    static int getNativeLogCount() {
        Session s = latestSession();
        return s != null ? s.nativeCount : 0;
    }

    static String getSummaryJson() {
        Session s = latestSession();
        if (s == null) {
            return "{\"status\":\"idle\",\"vrapiSamples\":0,\"nativeLines\":0}";
        }
        return s.toSummaryJson();
    }

    private static Session latestSession() {
        Session s = activeSession;
        return s != null ? s : lastSession;
    }

    private static void destroyProcess(java.lang.Process proc) {
        try { proc.destroy(); } catch (Throwable ignored) {}
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && proc.isAlive()) {
                proc.destroyForcibly();
            }
        } catch (Throwable ignored) {}
    }

    private static String sanitizeJson(String value) {
        if (value == null) return "";
        return value.replace("\\", "\\\\").replace("\"", "'").replace("\r", " ").replace("\n", " ");
    }

    private static void runLoop(Session session, java.lang.Process proc, File vrapiFile, File nativeFile, double startEpochSec) {
        try {
            Process.setThreadPriority(Process.THREAD_PRIORITY_BACKGROUND);
        } catch (Throwable ignored) {}

        BufferedWriter vrapiWriter = null;
        BufferedWriter nativeWriter = null;
        try {
            vrapiWriter = new BufferedWriter(new OutputStreamWriter(new FileOutputStream(vrapiFile, false), StandardCharsets.UTF_8), 8192);
            nativeWriter = new BufferedWriter(new OutputStreamWriter(new FileOutputStream(nativeFile, false), StandardCharsets.UTF_8), 8192);
            BufferedReader reader = new BufferedReader(new InputStreamReader(proc.getInputStream(), StandardCharsets.UTF_8), 8192);

            long lastFlushMs = System.currentTimeMillis();
            String line;
            while (session.running && (line = reader.readLine()) != null) {
                if (line.isEmpty() || line.startsWith("---------")) continue;
                Matcher m = EPOCH_RE.matcher(line);
                if (!m.matches()) {
                    if (session.firstDiagLine.isEmpty()) {
                        session.firstDiagLine = line.length() > 200 ? line.substring(0, 200) : line;
                    }
                    continue;
                }

                double epoch;
                try {
                    epoch = Double.parseDouble(m.group(1));
                } catch (NumberFormatException ignored) {
                    continue;
                }
                if (epoch < startEpochSec - 1.5) continue;

                String tag = m.group(2).trim();
                String msg = m.group(3);
                if ("VrApi".equals(tag) && msg.contains("FPS=")) {
                    vrapiWriter.write(line);
                    vrapiWriter.newLine();
                    session.accumulateVrApi(epoch, msg);
                } else {
                    nativeWriter.write(line);
                    nativeWriter.newLine();
                    session.nativeCount++;
                }

                long nowMs = System.currentTimeMillis();
                if (nowMs - lastFlushMs >= 1500L) {
                    vrapiWriter.flush();
                    nativeWriter.flush();
                    lastFlushMs = nowMs;
                }
            }

            if (!session.stopRequested) {
                int rc = -1;
                try {
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                        if (proc.waitFor(200, TimeUnit.MILLISECONDS)) {
                            rc = proc.exitValue();
                        }
                    } else {
                        rc = proc.exitValue();
                    }
                } catch (Throwable ignored) {}
                session.exitCode = rc;
                String suffix = session.firstDiagLine.isEmpty() ? "" : (":" + session.firstDiagLine);
                session.status = "exited_early:rc=" + rc + suffix;
                Log.w(TAG, "Own-PID VrApi logcat exited unexpectedly: " + session.status);
            }
        } catch (Throwable ex) {
            if (!session.stopRequested) {
                Log.w(TAG, "VrApi logcat collector terminated with error", ex);
                session.status = "error:" + ex.getClass().getSimpleName() + ":" + ex.getMessage();
            }
        } finally {
            session.running = false;
            if (vrapiWriter != null) {
                try { vrapiWriter.flush(); } catch (Throwable ignored) {}
                try { vrapiWriter.close(); } catch (Throwable ignored) {}
            }
            if (nativeWriter != null) {
                try { nativeWriter.flush(); } catch (Throwable ignored) {}
                try { nativeWriter.close(); } catch (Throwable ignored) {}
            }
            destroyProcess(proc);
            synchronized (LOCK) {
                if (activeSession == session) activeSession = null;
            }
        }
    }
}
