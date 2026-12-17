package uiapp

import (
	"bytes"
	"encoding/json"
	"io"
	"net/http"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"github.com/egoist/mygo/ui"

	"ab-player-desktop/internal/apk"
	"ab-player-desktop/internal/config"
)

type roundTripFunc func(*http.Request) (*http.Response, error)

func (f roundTripFunc) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }

func waitReleaseIdle(t *testing.T, a *App) {
	t.Helper()
	deadline := time.Now().Add(3 * time.Second)
	for time.Now().Before(deadline) {
		a.mu.Lock()
		loading := a.releaseLoading
		a.mu.Unlock()
		if !loading {
			return
		}
		time.Sleep(10 * time.Millisecond)
	}
	t.Fatal("timed out waiting for release check")
}

func TestDailyUpdateCheckAndDesktopPrompt(t *testing.T) {
	t.Setenv("ABPLAYER_DATA_DIR", t.TempDir())
	var hits atomic.Int32
	manifest, _ := json.Marshal(map[string]any{
		"apk": apk.ReleaseAsset{
			Name:        "ABPlayer-Release.apk",
			Version:     "1.2.1+6",
			VersionCode: 6,
			SHA256:      strings.Repeat("a", 64),
		},
		"avm": apk.ReleaseAsset{
			Name:        "ABPlayer-Desktop.exe",
			Version:     "1.13.3",
			VersionCode: 1013003,
			SHA256:      strings.Repeat("b", 64),
		},
	})

	now := time.Unix(1797120000, 0)
	a := NewApp()
	t.Cleanup(a.Shutdown)
	a.settings.OnboardingDone = true
	a.desktopVersion = "1.13.2"
	a.desktopVersionCode = 1013002
	a.nowFunc = func() time.Time { return now }
	a.apkUpdater.HTTP = &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		hits.Add(1)
		return &http.Response{
			StatusCode: http.StatusOK,
			Header:     make(http.Header),
			Body:       io.NopCloser(bytes.NewReader(manifest)),
		}, nil
	})}

	// First daily check runs and persists timestamp.
	a.checkReleaseIfDue()
	waitReleaseIdle(t, a)
	a.saves.Wait()
	if hits.Load() != 1 {
		t.Fatalf("expected 1 check, got %d", hits.Load())
	}
	saved, err := config.Load()
	if err != nil || saved.LastUpdateCheck != now.Unix() {
		t.Fatalf("LastUpdateCheck not persisted: %+v err=%v", saved, err)
	}

	// Within 24h: skipped.
	now = now.Add(23 * time.Hour)
	a.checkReleaseIfDue()
	if hits.Load() != 1 {
		t.Fatalf("unexpected re-check within 24h: hits=%d", hits.Load())
	}

	// After 24h: runs again.
	now = now.Add(2 * time.Hour)
	a.checkReleaseIfDue()
	waitReleaseIdle(t, a)
	if hits.Load() != 2 {
		t.Fatalf("expected daily re-check after 24h, got hits=%d", hits.Load())
	}

	// Both landing tab top banner and Sync tab card prompt render with GitHub link.
	var opened string
	a.openURL = func(u string) error { opened = u; return nil }
	a.tab = TabPCFolders
	tester := ui.NewTester(a.View(), 960, 650)
	tester.Frame()
	if !tester.HasText("覆盖安装") {
		t.Fatal("expected top banner desktop update prompt on landing tab")
	}
	click(t, tester, "前往 GitHub")
	if !strings.HasSuffix(opened, "/releases/latest") {
		t.Fatalf("expected release URL open, got %q", opened)
	}

	// Dismissing top banner hides it on PC tab, while Sync card still shows it.
	click(t, tester, "关闭更新提示")
	tester.Frame()
	if tester.HasText("覆盖安装") {
		t.Fatal("top banner did not dismiss")
	}

	a.tab = TabSync
	tester.Frame()
	if !tester.HasText("覆盖安装") {
		t.Fatal("expected desktop update prompt in Sync APK card")
	}

	// Manual check un-dismisses banner and emits a warn notice.
	a.CheckAPKReleaseManual()
	waitReleaseIdle(t, a)
	a.mu.Lock()
	dismissed, notice := a.desktopUpdateDismissed, a.notice
	a.mu.Unlock()
	if dismissed || !strings.Contains(notice, "覆盖安装") {
		t.Fatalf("manual check did not reset banner or set notice: dismissed=%v notice=%q", dismissed, notice)
	}

	// Staging mode skips automatic daily check.
	a.mu.Lock()
	a.settings.StagingID = "stage-1"
	a.settings.LastUpdateCheck = 0
	a.lastReleaseAttempt = time.Time{}
	a.mu.Unlock()
	a.checkReleaseIfDue()
	if hits.Load() != 3 {
		t.Fatalf("staging mode triggered auto-check: hits=%d", hits.Load())
	}
}

func TestAPKManualCheckShowsConnectingSpinnerAndResultFeedback(t *testing.T) {
	t.Setenv("ABPLAYER_DATA_DIR", t.TempDir())
	started := make(chan struct{}, 1)
	release := make(chan struct{})
	failNext := atomic.Bool{}
	manifest, _ := json.Marshal(map[string]any{
		"apk": apk.ReleaseAsset{
			Name:        "ABPlayer-Release.apk",
			Version:     "1.2.1+6",
			VersionCode: 6,
			SHA256:      strings.Repeat("a", 64),
		},
		"avm": apk.ReleaseAsset{
			Name:        "ABPlayer-Desktop.exe",
			Version:     "1.13.2",
			VersionCode: 1013002,
			SHA256:      strings.Repeat("b", 64),
		},
	})

	a := NewApp()
	t.Cleanup(a.Shutdown)
	a.settings.OnboardingDone = true
	a.tab = TabSync
	a.desktopVersion = "1.13.2"
	a.desktopVersionCode = 1013002
	a.apkUpdater.HTTP = &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		select {
		case started <- struct{}{}:
		default:
		}
		<-release
		if failNext.Load() {
			return &http.Response{
				StatusCode: http.StatusBadGateway,
				Header:     make(http.Header),
				Body:       io.NopCloser(strings.NewReader("bad gateway")),
			}, nil
		}
		return &http.Response{
			StatusCode: http.StatusOK,
			Header:     make(http.Header),
			Body:       io.NopCloser(bytes.NewReader(manifest)),
		}, nil
	})}

	frames := 0
	tester := ui.NewTester(func(c *ui.Context) { frames++; a.renderRoot(c) }, 960, 650)
	tester.Frame()
	click(t, tester, "检查桌面端与头显更新")
	select {
	case <-started:
	case <-time.After(2 * time.Second):
		t.Fatal("manual update check did not start HTTP request")
	}

	tester.Frame()
	if !tester.HasText("· 正在连通 GitHub…") || !tester.HasText("正在连通 GitHub 检查桌面端与头显最新版本…") {
		t.Fatalf("missing live connecting feedback while release check is in flight: %v", tester.Texts())
	}
	frames = 0
	tester.Advance(300 * time.Millisecond)
	if frames < 4 {
		t.Fatalf("refresh icon spinner did not animate while loading: frames=%d", frames)
	}
	// Inactive window must stop decorative spinner frames.
	tester.SetWindowActive(false)
	tester.Advance(200 * time.Millisecond)
	frames = 0
	tester.Advance(500 * time.Millisecond)
	if frames != 0 {
		t.Fatalf("inactive window kept spinning refresh icon: frames=%d", frames)
	}
	tester.SetWindowActive(true)

	close(release)
	waitReleaseIdle(t, a)
	a.saves.Wait()
	a.mu.Lock()
	kind, notice := a.noticeKind, a.notice
	a.mu.Unlock()
	if kind != "ok" || !strings.Contains(notice, "已连通 GitHub") {
		t.Fatalf("expected completion toast on manual up-to-date check, got kind=%q notice=%q", kind, notice)
	}
	// Once idle (after toast expires), zero scheduled frames.
	tester.Advance(6 * time.Second)
	frames = 0
	tester.Advance(time.Second)
	if frames != 0 {
		t.Fatalf("idle sync page kept scheduling frames after refresh finished: frames=%d", frames)
	}

	// Failure also shows clear warning toast.
	failNext.Store(true)
	a.CheckAPKReleaseManual()
	waitReleaseIdle(t, a)
	a.mu.Lock()
	kind, notice = a.noticeKind, a.notice
	a.mu.Unlock()
	if kind != "warn" || !strings.Contains(notice, "检查更新失败") {
		t.Fatalf("expected failure toast on manual error check, got kind=%q notice=%q", kind, notice)
	}
}

func TestAPKProgressPercentageNotTruncated(t *testing.T) {
	t.Setenv("ABPLAYER_DATA_DIR", t.TempDir())
	a := NewApp()
	t.Cleanup(a.Shutdown)
	a.settings.OnboardingDone = true
	a.tab = TabSync
	a.mu.Lock()
	a.apkProgress = 0.35
	a.apkLastResult = "下载失败: unexpected EOF"
	a.mu.Unlock()

	tester := ui.NewTester(a.View(), 960, 650)
	tester.Frame()
	pctRect, ok := tester.Find("35%")
	if !ok {
		t.Fatalf("expected 35%% label in APK progress row, texts=%v", tester.Texts())
	}
	if pctRect.W < 22 {
		t.Fatalf("expected untruncated width for 35%% label, got rect=%+v", pctRect)
	}

	a.mu.Lock()
	a.apkProgress = 1.0
	a.mu.Unlock()
	tester.Frame()
	pct100, ok := tester.Find("100%")
	if !ok || pct100.W < 28 {
		t.Fatalf("expected untruncated width for 100%% label, ok=%v rect=%+v", ok, pct100)
	}
}
