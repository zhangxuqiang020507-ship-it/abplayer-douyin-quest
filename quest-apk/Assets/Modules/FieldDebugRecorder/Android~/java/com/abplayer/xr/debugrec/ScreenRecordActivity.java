package com.abplayer.xr.debugrec;

import android.app.Activity;
import android.content.Intent;
import android.media.projection.MediaProjectionManager;
import android.os.Bundle;
import android.util.Log;

/**
 * Translucent trampoline Activity that requests Android MediaProjection permission
 * without modifying UnityPlayerGameActivity.
 */
public final class ScreenRecordActivity extends Activity {
    private static final int REQUEST_MEDIA_PROJECTION = 48192;
    private boolean handled;
    private long sessionToken;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        overridePendingTransition(0, 0);
        sessionToken = getIntent() != null
                ? getIntent().getLongExtra(ScreenRecordService.EXTRA_SESSION_TOKEN, 0L)
                : 0L;
        try {
            MediaProjectionManager mpm = (MediaProjectionManager) getSystemService(MEDIA_PROJECTION_SERVICE);
            if (mpm == null) {
                ScreenRecorder.fail(sessionToken, "no_media_projection_service");
                finishSilently();
                return;
            }
            Intent captureIntent = mpm.createScreenCaptureIntent();
            startActivityForResult(captureIntent, REQUEST_MEDIA_PROJECTION);
        } catch (Throwable t) {
            Log.e(ScreenRecorder.TAG, "createScreenCaptureIntent failed", t);
            ScreenRecorder.fail(sessionToken, "consent_intent_error:" + t.getClass().getSimpleName());
            finishSilently();
        }
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode != REQUEST_MEDIA_PROJECTION) return;
        handled = true;
        if (resultCode == RESULT_OK && data != null) {
            ScreenRecorder.onConsentGranted(getApplicationContext(), sessionToken, resultCode, data);
        } else {
            ScreenRecorder.fail(sessionToken, "permission_denied");
        }
        finishSilently();
    }

    @Override
    protected void onDestroy() {
        super.onDestroy();
        if (!handled && ScreenRecorder.isSessionTokenCurrent(sessionToken)) {
            ScreenRecorder.fail(sessionToken, "permission_cancelled");
        }
    }

    private void finishSilently() {
        finish();
        overridePendingTransition(0, 0);
    }
}
