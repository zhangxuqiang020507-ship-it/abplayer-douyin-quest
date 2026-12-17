#if ABPLAYER_FIELD_DEBUG
using System;
using System.IO;
using UnityEngine;

namespace ABPlayer.FieldDebug
{
    internal enum NativeRecState
    {
        Idle = 0,
        Requesting = 1,
        Recording = 2,
        Stopping = 3
    }

    internal static class FieldDebugAndroidBridge
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        const string ClassName = "com.abplayer.xr.debugrec.ScreenRecorder";
        static AndroidJavaClass recorderClass;

        static AndroidJavaClass RecorderClass => recorderClass ??= new AndroidJavaClass(ClassName);

        static AndroidJavaObject CurrentActivity()
        {
            using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            return player.GetStatic<AndroidJavaObject>("currentActivity");
        }

        public static bool Start(string outputPath, int maxWidth = 640, int maxHeight = 360, int fps = 30, int bitrate = 1_500_000)
        {
            try
            {
                using var activity = CurrentActivity();
                if (activity == null) return false;
                return RecorderClass.CallStatic<bool>("start", activity, outputPath, maxWidth, maxHeight, fps, bitrate);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[FieldDebug] Android MediaProjection start failed: " + ex.Message);
                return false;
            }
        }

        public static void Stop()
        {
            try { RecorderClass.CallStatic("stop"); }
            catch (Exception ex) { Debug.LogWarning("[FieldDebug] Android MediaProjection stop failed: " + ex.Message); }
        }

        public static NativeRecState GetState()
        {
            try { return (NativeRecState)RecorderClass.CallStatic<int>("getState"); }
            catch { return NativeRecState.Idle; }
        }

        public static string GetLastError()
        {
            try { return RecorderClass.CallStatic<string>("getLastError") ?? ""; }
            catch { return ""; }
        }

        public static string GetRecordedResolution()
        {
            try { return RecorderClass.CallStatic<string>("getRecordedResolution") ?? ""; }
            catch { return ""; }
        }

        public static long GetStartedEpochMs()
        {
            try { return RecorderClass.CallStatic<long>("getStartedEpochMs"); }
            catch { return 0L; }
        }

        public static bool StartTelemetry(string sessionDir)
        {
            try { return RecorderClass.CallStatic<bool>("startTelemetry", sessionDir); }
            catch (Exception ex)
            {
                Debug.LogWarning("[FieldDebug] Native VrApi telemetry start failed: " + ex.Message);
                return false;
            }
        }

        public static void StopTelemetry()
        {
            try { RecorderClass.CallStatic("stopTelemetry"); }
            catch (Exception ex) { Debug.LogWarning("[FieldDebug] Native VrApi telemetry stop failed: " + ex.Message); }
        }

        public static string GetTelemetryStatus()
        {
            try { return RecorderClass.CallStatic<string>("getTelemetryStatus") ?? ""; }
            catch { return ""; }
        }

        public static int GetVrApiCount()
        {
            try { return RecorderClass.CallStatic<int>("getVrApiCount"); }
            catch { return 0; }
        }

        public static int GetNativeLogCount()
        {
            try { return RecorderClass.CallStatic<int>("getNativeLogCount"); }
            catch { return 0; }
        }

        public static string GetTelemetrySummaryJson()
        {
            try { return RecorderClass.CallStatic<string>("getTelemetrySummaryJson") ?? ""; }
            catch { return ""; }
        }
#else
        static NativeRecState editorState = NativeRecState.Idle;
        static string editorError = "";
        static string editorOutput = "";
        static long editorStartedEpochMs = 0L;

        public static bool Start(string outputPath, int maxWidth = 640, int maxHeight = 360, int fps = 30, int bitrate = 1_500_000)
        {
            editorOutput = outputPath ?? "";
            editorError = "editor_no_media_projection";
            editorStartedEpochMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            editorState = NativeRecState.Recording;
            return true;
        }

        public static void Stop()
        {
            editorState = NativeRecState.Idle;
            if (!string.IsNullOrEmpty(editorOutput))
            {
                try
                {
                    string marker = Path.ChangeExtension(editorOutput, ".editor.txt");
                    File.WriteAllText(marker, "Desktop Editor session (Android MediaProjection runs on Quest 3 device).\n");
                }
                catch { }
            }
        }

        public static NativeRecState GetState() => editorState;
        public static string GetLastError() => editorError;
        public static string GetRecordedResolution() => "editor-sim";
        public static long GetStartedEpochMs() => editorStartedEpochMs;
        public static bool StartTelemetry(string sessionDir) => false;
        public static void StopTelemetry() { }
        public static string GetTelemetryStatus() => "editor_unavailable";
        public static int GetVrApiCount() => 0;
        public static int GetNativeLogCount() => 0;
        public static string GetTelemetrySummaryJson() => "{\"status\":\"editor_unavailable\",\"vrapiSamples\":0,\"nativeLines\":0}";
#endif
    }
}
#endif
