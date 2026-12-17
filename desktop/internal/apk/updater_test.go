package apk

import (
	"bytes"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

// The release gate runs the same verifier as the downloaded-APK path, in
// addition to Android's apksigner. Fixture tests below do not need a keystore.
func TestSignedReleaseAPK(t *testing.T) {
	path := os.Getenv("ABPLAYER_TEST_SIGNED_APK")
	if path == "" {
		t.Skip("signed APK supplied only during release")
	}
	pin := NewUpdater().certPin
	got, err := verifiedSigner(path)
	if err != nil || !validDigest(pin) || !strings.EqualFold(got, pin) {
		t.Fatalf("desktop verifier rejected release: signer=%q err=%v", got, err)
	}
}

func TestLatestDownloads(t *testing.T) {
	payload := []byte("test bytes")
	pin := strings.Repeat("1", 64)
	for _, tc := range []string{"new", "current", "older", "hash", "certificate", "network", "signature", "traversal", "missing-pin"} {
		t.Run(tc, func(t *testing.T) {
			const prefix = "/qy4747/abplayer-monorepo/releases/latest/download/"
			a := ReleaseAsset{Version: "1.0+8", VersionCode: 8, Name: "ABPlayer-Release.apk", SHA256: fmt.Sprintf("%x", sha256.Sum256(payload))}
			if tc == "hash" {
				a.SHA256 = strings.Repeat("2", 64)
			}
			if tc == "traversal" {
				a.Name = "../other.apk"
			}
			s := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				switch r.URL.Path {
				case prefix + "latest.json", prefix + a.Name:
					http.Redirect(w, r, "/assets/"+filepath.Base(r.URL.Path), 302)
				case "/assets/latest.json":
					json.NewEncoder(w).Encode(map[string]any{"apk": a})
				case "/assets/" + a.Name:
					w.Write(payload)
				default:
					http.NotFound(w, r)
				}
			}))
			defer s.Close()
			u := NewUpdater()
			u.origin = s.URL
			u.certPin = pin
			if tc == "missing-pin" {
				u.certPin = ""
			}
			if tc == "network" {
				s.Close()
			}
			if tc != "signature" {
				u.signer = func(path string) (string, error) {
					if tc == "hash" {
						t.Fatal("signature check before SHA256")
					}
					if tc == "certificate" {
						return strings.Repeat("0", 64), nil
					}
					return pin, nil
				}
			}
			rel, err := u.FetchLatest(t.Context(), "")
			if tc == "network" || tc == "traversal" {
				if err == nil {
					t.Fatal("invalid manifest accepted")
				}
				return
			}
			if err != nil {
				t.Fatal(err)
			}
			if tc == "current" || tc == "older" {
				if rel.NewerThan(8) || rel.NewerThan(9) {
					t.Fatal("unexpected update")
				}
				return
			}
			if !rel.NewerThan(7) {
				t.Fatal("missing update")
			}
			dir := t.TempDir()
			path, err := u.DownloadReleaseAPK(t.Context(), rel, dir, nil)
			if tc == "new" {
				got, e := os.ReadFile(path)
				if err != nil || e != nil || string(got) != string(payload) {
					t.Fatal(err, e)
				}
			} else {
				files, _ := os.ReadDir(dir)
				if err == nil || len(files) != 0 {
					t.Fatal(err, files)
				}
			}
		})
	}
}

func TestSignedAPK(t *testing.T) {
	path := os.Getenv("ABPLAYER_SIGNED_TEST_APK")
	if path == "" {
		t.Skip("optional local signed APK")
	}
	got, err := verifiedSigner(path)
	if err != nil || !validDigest(got) {
		t.Fatal(err)
	}
	if want := os.Getenv("ABPLAYER_TEST_CERT_SHA256"); want != "" && !strings.EqualFold(got, want) {
		t.Fatal("signer mismatch")
	}
}

func TestDiscoverLocalAPK(t *testing.T) {
	dir := t.TempDir()
	buildDir := filepath.Join(dir, "Build")
	if err := os.MkdirAll(buildDir, 0o755); err != nil {
		t.Fatal(err)
	}
	apkFile := filepath.Join(buildDir, "ABPlayer.apk")
	if err := os.WriteFile(apkFile, []byte("PK\x03\x04"), 0o644); err != nil {
		t.Fatal(err)
	}
	found := DiscoverLocalAPK(dir, "")
	if found == nil || found.Name != "ABPlayer.apk" || found.Size != 4 || found.Adjacent {
		t.Fatalf("unexpected local APK discovery: %+v", found)
	}

	exeDir := t.TempDir()
	sib := filepath.Join(exeDir, "ABPlayer-Release.apk")
	if err := os.WriteFile(sib, []byte("PK\x03\x04release"), 0o644); err != nil {
		t.Fatal(err)
	}
	oldPicked := filepath.Join(t.TempDir(), "old.apk")
	if err := os.WriteFile(oldPicked, []byte("PK\x03\x04old"), 0o644); err != nil {
		t.Fatal(err)
	}
	foundSib := discoverLocalAPKIn(exeDir, dir, oldPicked)
	if foundSib == nil || foundSib.Path != sib || foundSib.Name != "ABPlayer-Release.apk" || !foundSib.Adjacent {
		t.Fatalf("expected sibling release APK to take priority: %+v", foundSib)
	}
}

func TestLatestDesktopEntry(t *testing.T) {
	const prefix = "/qy4747/abplayer-monorepo/releases/latest/download/"
	apkAsset := ReleaseAsset{Version: "1.2.1+6", VersionCode: 6, Name: "ABPlayer-Release.apk", SHA256: strings.Repeat("a", 64)}
	for _, tc := range []struct {
		name      string
		avm       *ReleaseAsset
		wantErr   bool
		wantNewer bool
	}{
		{"newer", &ReleaseAsset{Version: "1.13.3", VersionCode: 1013003, Name: "ABPlayer-Desktop.exe", SHA256: strings.Repeat("b", 64)}, false, true},
		{"current", &ReleaseAsset{Version: "1.13.2", VersionCode: 1013002, Name: "ABPlayer-Desktop.exe", SHA256: strings.Repeat("b", 64)}, false, false},
		{"traversal", &ReleaseAsset{Version: "1.13.3", VersionCode: 1013003, Name: "../ABPlayer-Desktop.exe", SHA256: strings.Repeat("b", 64)}, true, false},
		{"bad-hash", &ReleaseAsset{Version: "1.13.3", VersionCode: 1013003, Name: "ABPlayer-Desktop.exe", SHA256: "not-a-hash"}, true, false},
	} {
		t.Run(tc.name, func(t *testing.T) {
			s := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				if r.URL.Path != prefix+"latest.json" {
					http.NotFound(w, r)
					return
				}
				json.NewEncoder(w).Encode(map[string]any{"apk": apkAsset, "avm": tc.avm})
			}))
			defer s.Close()
			u := NewUpdater()
			u.origin = s.URL
			rel, err := u.FetchLatest(t.Context(), "")
			if tc.wantErr {
				if err == nil {
					t.Fatal("invalid desktop manifest accepted")
				}
				return
			}
			if err != nil {
				t.Fatal(err)
			}
			if rel.DesktopAsset == nil {
				t.Fatal("missing desktop asset")
			}
			if got := rel.DesktopNewerThan(1013002); got != tc.wantNewer {
				t.Fatalf("DesktopNewerThan=%v want %v", got, tc.wantNewer)
			}
			if rel.DesktopNewerThan(0) {
				t.Fatal("unknown local version should not trigger desktop update")
			}
		})
	}
}

func testPayloadBytes(n int) []byte {
	b := make([]byte, n)
	for i := range b {
		b[i] = byte((i*31 + 17) & 0xff)
	}
	return b
}

func parseTestRangeHeader(h string, total int) (int, int, bool) {
	body, ok := strings.CutPrefix(h, "bytes=")
	if !ok {
		return 0, 0, false
	}
	a, b, ok := strings.Cut(body, "-")
	if !ok {
		return 0, 0, false
	}
	start, err1 := strconv.Atoi(a)
	if err1 != nil || start < 0 || start >= total {
		return 0, 0, false
	}
	end := total - 1
	if b != "" {
		var err2 error
		end, err2 = strconv.Atoi(b)
		if err2 != nil || end < start {
			return 0, 0, false
		}
		if end >= total {
			end = total - 1
		}
	}
	return start, end, true
}

func TestDownloadReleaseAPKChunkedResumeAndRedirect(t *testing.T) {
	payload := testPayloadBytes(64 * 1024)
	pin := strings.Repeat("1", 64)
	sha := fmt.Sprintf("%x", sha256.Sum256(payload))
	const prefix = "/qy4747/abplayer-monorepo/releases/latest/download/"

	var (
		mu             sync.Mutex
		droppedOnce    = map[int]bool{}
		returned503    = map[int]bool{}
		redirectedHits atomic.Int32
	)

	s := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == prefix+"ABPlayer-Release.apk" {
			redirectedHits.Add(1)
			http.Redirect(w, r, "/cdn/ABPlayer-Release.apk", http.StatusFound)
			return
		}
		if r.URL.Path != "/cdn/ABPlayer-Release.apk" {
			http.NotFound(w, r)
			return
		}
		start, end, ok := parseTestRangeHeader(r.Header.Get("Range"), len(payload))
		if !ok {
			w.WriteHeader(http.StatusRequestedRangeNotSatisfiable)
			return
		}
		// Inject transient 503 on chunk #1 and mid-stream unexpected EOF on chunks #0 and #2.
		if !(start == 0 && end == 0) {
			chunkIdx := start / (16 * 1024)
			mu.Lock()
			do503 := chunkIdx == 1 && !returned503[chunkIdx]
			if do503 {
				returned503[chunkIdx] = true
			}
			doDrop := !do503 && (chunkIdx == 0 || chunkIdx == 2) && !droppedOnce[chunkIdx]
			if doDrop {
				droppedOnce[chunkIdx] = true
			}
			mu.Unlock()
			if do503 {
				w.WriteHeader(http.StatusServiceUnavailable)
				return
			}
			if doDrop {
				// Advertise full chunk Content-Length, write half, then hijack/close TCP to trigger unexpected EOF.
				w.Header().Set("Content-Range", fmt.Sprintf("bytes %d-%d/%d", start, end, len(payload)))
				w.Header().Set("Content-Length", strconv.Itoa(end-start+1))
				w.WriteHeader(http.StatusPartialContent)
				half := (end - start + 1) / 2
				_, _ = w.Write(payload[start : start+half])
				if f, ok := w.(http.Flusher); ok {
					f.Flush()
				}
				if hj, ok := w.(http.Hijacker); ok {
					if conn, _, err := hj.Hijack(); err == nil {
						conn.Close()
					}
				}
				return
			}
		}
		w.Header().Set("Accept-Ranges", "bytes")
		w.Header().Set("Content-Range", fmt.Sprintf("bytes %d-%d/%d", start, end, len(payload)))
		w.Header().Set("Content-Length", strconv.Itoa(end-start+1))
		w.WriteHeader(http.StatusPartialContent)
		_, _ = w.Write(payload[start : end+1])
	}))
	defer s.Close()

	u := NewUpdater()
	u.origin = s.URL
	u.certPin = pin
	u.signer = func(string) (string, error) { return pin, nil }
	u.chunkSize = 16 * 1024
	u.chunkThreshold = 32 * 1024
	u.concurrency = 4
	u.retryBaseDelay = 5 * time.Millisecond

	rel := &ReleaseInfo{
		Repo: "qy4747/abplayer-monorepo",
		APKAsset: &ReleaseAsset{
			Name:        "ABPlayer-Release.apk",
			Version:     "1.2.3+24",
			VersionCode: 24,
			SHA256:      sha,
			Size:        int64(len(payload)),
		},
	}

	dir := t.TempDir()
	// Plant an old-version stale part that must be cleaned up automatically.
	stale := filepath.Join(dir, "ABPlayer-Release.apk.0000000000000000.part")
	if err := os.WriteFile(stale, []byte("stale"), 0600); err != nil {
		t.Fatal(err)
	}

	var maxGot int64
	path, err := u.DownloadReleaseAPK(t.Context(), rel, dir, func(got, total int64, _ float64) {
		if total != int64(len(payload)) {
			t.Errorf("unexpected total=%d want %d", total, len(payload))
		}
		if got > maxGot {
			maxGot = got
		}
	})
	if err != nil {
		t.Fatalf("DownloadReleaseAPK failed: %v", err)
	}
	gotBytes, err := os.ReadFile(path)
	if err != nil || !bytes.Equal(gotBytes, payload) {
		t.Fatalf("downloaded bytes mismatch: err=%v len=%d", err, len(gotBytes))
	}
	if maxGot != int64(len(payload)) {
		t.Fatalf("final progress=%d want %d", maxGot, len(payload))
	}
	if redirectedHits.Load() < 5 {
		t.Fatalf("expected redirected probe + chunk requests, got %d", redirectedHits.Load())
	}
	if _, err := os.Stat(stale); !os.IsNotExist(err) {
		t.Fatalf("stale part file was not cleaned up")
	}

	// Second call reuses the already verified APK on disk with zero additional HTTP requests.
	hitsBefore := redirectedHits.Load()
	path2, err := u.DownloadReleaseAPK(t.Context(), rel, dir, nil)
	if err != nil || path2 != path || redirectedHits.Load() != hitsBefore {
		t.Fatalf("expected verified cache hit: path2=%q err=%v hits=%d->%d", path2, err, hitsBefore, redirectedHits.Load())
	}
}

func TestDownloadReleaseAPKResumesAcrossRuns(t *testing.T) {
	payload := testPayloadBytes(48 * 1024)
	pin := strings.Repeat("2", 64)
	sha := fmt.Sprintf("%x", sha256.Sum256(payload))

	var (
		failTail  atomic.Bool
		chunkHits [3]atomic.Int32
	)
	failTail.Store(true)

	s := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		start, end, ok := parseTestRangeHeader(r.Header.Get("Range"), len(payload))
		if !ok {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		if !(start == 0 && end == 0) {
			idx := start / (16 * 1024)
			chunkHits[idx].Add(1)
			if idx == 2 && failTail.Load() {
				w.WriteHeader(http.StatusServiceUnavailable)
				return
			}
		}
		w.Header().Set("Accept-Ranges", "bytes")
		w.Header().Set("Content-Range", fmt.Sprintf("bytes %d-%d/%d", start, end, len(payload)))
		w.Header().Set("Content-Length", strconv.Itoa(end-start+1))
		w.WriteHeader(http.StatusPartialContent)
		_, _ = w.Write(payload[start : end+1])
	}))
	defer s.Close()

	u := NewUpdater()
	u.origin = s.URL
	u.certPin = pin
	u.signer = func(string) (string, error) { return pin, nil }
	u.chunkSize = 16 * 1024
	u.chunkThreshold = 32 * 1024
	u.concurrency = 2
	u.retryBaseDelay = 2 * time.Millisecond

	rel := &ReleaseInfo{
		Repo: "qy4747/abplayer-monorepo",
		APKAsset: &ReleaseAsset{
			Name:        "ABPlayer-Release.apk",
			Version:     "1.2.3+24",
			VersionCode: 24,
			SHA256:      sha,
			Size:        int64(len(payload)),
		},
	}

	dir := t.TempDir()
	if _, err := u.DownloadReleaseAPK(t.Context(), rel, dir, nil); err == nil {
		t.Fatal("expected first run to fail while final chunk returns 503")
	}
	c0AfterRun1, c1AfterRun1 := chunkHits[0].Load(), chunkHits[1].Load()
	if c0AfterRun1 == 0 || c1AfterRun1 == 0 {
		t.Fatalf("expected chunks 0 and 1 to complete in run 1, hits=%d,%d", c0AfterRun1, c1AfterRun1)
	}

	// Now unblock chunk 2 and verify run 2 resumes without re-downloading chunks 0 and 1.
	failTail.Store(false)
	path, err := u.DownloadReleaseAPK(t.Context(), rel, dir, nil)
	if err != nil {
		t.Fatalf("second run failed: %v", err)
	}
	got, err := os.ReadFile(path)
	if err != nil || !bytes.Equal(got, payload) {
		t.Fatalf("resumed APK mismatch: err=%v len=%d", err, len(got))
	}
	if chunkHits[0].Load() != c0AfterRun1 || chunkHits[1].Load() != c1AfterRun1 {
		t.Fatalf("finished chunks were re-downloaded on resume: chunk0 %d->%d chunk1 %d->%d",
			c0AfterRun1, chunkHits[0].Load(), c1AfterRun1, chunkHits[1].Load())
	}
}

func TestDownloadReleaseAPKStallWatchdogAndSequentialFallback(t *testing.T) {
	payload := testPayloadBytes(12 * 1024)
	pin := strings.Repeat("3", 64)
	sha := fmt.Sprintf("%x", sha256.Sum256(payload))

	var stalledOnce atomic.Bool
	s := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		start, end, ok := parseTestRangeHeader(r.Header.Get("Range"), len(payload))
		if !ok {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		w.Header().Set("Accept-Ranges", "bytes")
		w.Header().Set("Content-Range", fmt.Sprintf("bytes %d-%d/%d", start, end, len(payload)))
		w.Header().Set("Content-Length", strconv.Itoa(end-start+1))
		w.WriteHeader(http.StatusPartialContent)
		if !(start == 0 && end == 0) && !stalledOnce.Swap(true) {
			// Write first 4 KiB then stall until client watchdog cancels the request.
			_, _ = w.Write(payload[start : start+4096])
			if f, ok := w.(http.Flusher); ok {
				f.Flush()
			}
			<-r.Context().Done()
			return
		}
		_, _ = w.Write(payload[start : end+1])
	}))
	defer s.Close()

	u := NewUpdater()
	u.origin = s.URL
	u.certPin = pin
	u.signer = func(string) (string, error) { return pin, nil }
	u.chunkThreshold = 64 * 1024 // force sequential range path
	u.stallTimeout = 120 * time.Millisecond
	u.retryBaseDelay = 5 * time.Millisecond

	rel := &ReleaseInfo{
		Repo: "qy4747/abplayer-monorepo",
		APKAsset: &ReleaseAsset{
			Name:        "ABPlayer-Release.apk",
			Version:     "1.2.3+24",
			VersionCode: 24,
			SHA256:      sha,
			Size:        int64(len(payload)),
		},
	}

	path, err := u.DownloadReleaseAPK(t.Context(), rel, t.TempDir(), nil)
	if err != nil {
		t.Fatalf("sequential download did not recover from stall: %v", err)
	}
	got, err := os.ReadFile(path)
	if err != nil || !bytes.Equal(got, payload) {
		t.Fatalf("sequential payload mismatch: err=%v len=%d", err, len(got))
	}
}

func TestDownloadReleaseAPKNoRangeRetryOnUnexpectedEOF(t *testing.T) {
	payload := testPayloadBytes(8 * 1024)
	pin := strings.Repeat("4", 64)
	sha := fmt.Sprintf("%x", sha256.Sum256(payload))

	var dropped atomic.Bool
	s := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		// Server ignores Range and always serves 200 OK; first attempt drops halfway.
		w.Header().Set("Content-Length", strconv.Itoa(len(payload)))
		w.WriteHeader(http.StatusOK)
		if !dropped.Swap(true) {
			_, _ = w.Write(payload[:len(payload)/2])
			if f, ok := w.(http.Flusher); ok {
				f.Flush()
			}
			if hj, ok := w.(http.Hijacker); ok {
				if conn, _, err := hj.Hijack(); err == nil {
					conn.Close()
				}
			}
			return
		}
		_, _ = w.Write(payload)
	}))
	defer s.Close()

	u := NewUpdater()
	u.origin = s.URL
	u.certPin = pin
	u.signer = func(string) (string, error) { return pin, nil }
	u.retryBaseDelay = 5 * time.Millisecond

	rel := &ReleaseInfo{
		Repo: "qy4747/abplayer-monorepo",
		APKAsset: &ReleaseAsset{
			Name:        "ABPlayer-Release.apk",
			Version:     "1.2.3+24",
			VersionCode: 24,
			SHA256:      sha,
			Size:        int64(len(payload)),
		},
	}

	path, err := u.DownloadReleaseAPK(t.Context(), rel, t.TempDir(), nil)
	if err != nil {
		t.Fatalf("200-OK fallback did not recover from unexpected EOF: %v", err)
	}
	got, err := os.ReadFile(path)
	if err != nil || !bytes.Equal(got, payload) {
		t.Fatalf("200-OK payload mismatch: err=%v len=%d", err, len(got))
	}
}

func TestFetchLatestRetriesTransientEOF(t *testing.T) {
	const prefix = "/qy4747/abplayer-monorepo/releases/latest/download/"
	apkAsset := ReleaseAsset{Version: "1.2.3+24", VersionCode: 24, Name: "ABPlayer-Release.apk", SHA256: strings.Repeat("a", 64)}
	var dropped atomic.Bool
	s := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != prefix+"latest.json" {
			http.NotFound(w, r)
			return
		}
		if !dropped.Swap(true) {
			if hj, ok := w.(http.Hijacker); ok {
				if conn, _, err := hj.Hijack(); err == nil {
					conn.Close()
					return
				}
			}
		}
		_ = json.NewEncoder(w).Encode(map[string]any{"apk": apkAsset})
	}))
	defer s.Close()

	u := NewUpdater()
	u.origin = s.URL
	u.retryBaseDelay = 5 * time.Millisecond
	rel, err := u.FetchLatest(t.Context(), "")
	if err != nil {
		t.Fatalf("FetchLatest did not recover from transient EOF: %v", err)
	}
	if rel.APKAsset == nil || rel.APKAsset.Version != "1.2.3+24" {
		t.Fatalf("unexpected release info: %+v", rel)
	}
}
