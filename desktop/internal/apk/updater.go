package apk

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"ab-player-desktop/internal/config"
	"github.com/avast/apkverifier"
)

// ReleaseCertSHA256 comes exclusively from the desktop build. The downloaded
// manifest must never be allowed to choose the trusted signing key.
var ReleaseCertSHA256 string

var repoFormat = regexp.MustCompile(`^[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9_][A-Za-z0-9_.-]*$`)
var apkName = regexp.MustCompile(`^[a-zA-Z0-9][a-zA-Z0-9_+.-]*\.apk$`)
var exeName = regexp.MustCompile(`^[a-zA-Z0-9][a-zA-Z0-9_+.-]*\.exe$`)

type ReleaseAsset struct {
	Name        string `json:"filename"`
	Version     string `json:"version"`
	VersionCode int    `json:"versionCode"`
	SHA256      string `json:"sha256"`
	Size        int64  `json:"size,omitempty"`
}

// ReleaseInfo summarizes the latest GitHub Release for Quest APK and desktop EXE.
type ReleaseInfo struct {
	Repo         string
	TagName      string
	HTMLURL      string
	APKAsset     *ReleaseAsset
	DesktopAsset *ReleaseAsset
}

func (r *ReleaseInfo) NewerThan(code int) bool {
	return r != nil && r.APKAsset != nil && r.APKAsset.VersionCode > code
}

func (r *ReleaseInfo) DesktopNewerThan(code int) bool {
	return r != nil && r.DesktopAsset != nil && code > 0 && r.DesktopAsset.VersionCode > code
}

// LocalAPK describes a local built or downloaded APK ready for ADB installation.
type LocalAPK struct {
	Path     string
	Name     string
	Size     int64
	ModTime  time.Time
	Adjacent bool // true when found beside the running ABPlayer-Desktop executable
}

const (
	maxAPKDownloadBytes   = 2 << 30
	defaultAPKChunkSize   = 8 << 20
	defaultAPKChunkMin    = 4 << 20
	defaultAPKConcurrency = 4
	defaultAPKStallLimit  = 45 * time.Second
	defaultAPKRetryDelay  = 500 * time.Millisecond
	apkDownloadUserAgent  = "ABPlayer-Desktop/1.2"
)

var errRangeUnsupported = errors.New("server does not support byte ranges")

type Updater struct {
	HTTP           *http.Client
	origin         string
	certPin        string
	signer         func(string) (string, error)
	chunkSize      int64
	chunkThreshold int64
	concurrency    int
	stallTimeout   time.Duration
	retryBaseDelay time.Duration
}

func NewUpdater() *Updater {
	tr := http.DefaultTransport.(*http.Transport).Clone()
	tr.MaxIdleConnsPerHost = 8
	tr.TLSHandshakeTimeout = 20 * time.Second
	tr.ResponseHeaderTimeout = 30 * time.Second
	return &Updater{
		HTTP: &http.Client{
			Transport: tr,
			CheckRedirect: func(req *http.Request, via []*http.Request) error {
				if len(via) >= 10 || (via[0].URL.Scheme == "https" && req.URL.Scheme != "https") {
					return errors.New("更新重定向无效")
				}
				return nil
			},
		},
		origin:         "https://github.com",
		certPin:        ReleaseCertSHA256,
		signer:         verifiedSigner,
		chunkSize:      defaultAPKChunkSize,
		chunkThreshold: defaultAPKChunkMin,
		concurrency:    defaultAPKConcurrency,
		stallTimeout:   defaultAPKStallLimit,
		retryBaseDelay: defaultAPKRetryDelay,
	}
}

func (u *Updater) effectiveChunkSize() int64 {
	if u.chunkSize > 0 {
		return u.chunkSize
	}
	return defaultAPKChunkSize
}

func (u *Updater) effectiveChunkThreshold() int64 {
	if u.chunkThreshold > 0 {
		return u.chunkThreshold
	}
	return defaultAPKChunkMin
}

func (u *Updater) effectiveConcurrency() int {
	if u.concurrency > 0 {
		return u.concurrency
	}
	return defaultAPKConcurrency
}

func (u *Updater) effectiveStallTimeout() time.Duration {
	if u.stallTimeout > 0 {
		return u.stallTimeout
	}
	return defaultAPKStallLimit
}

func (u *Updater) effectiveRetryDelay() time.Duration {
	if u.retryBaseDelay > 0 {
		return u.retryBaseDelay
	}
	return defaultAPKRetryDelay
}

func verifiedSigner(path string) (string, error) {
	res, err := apkverifier.Verify(path, nil)
	if err != nil {
		return "", fmt.Errorf("APK 签名验证失败: %w", err)
	}
	if res.SigningSchemeId < 2 || len(res.SignerCerts) != 1 || len(res.SignerCerts[0]) == 0 {
		return "", errors.New("APK 需要一个有效的 v2 或更高版本签名")
	}
	return fmt.Sprintf("%x", sha256.Sum256(res.SignerCerts[0][0].Raw)), nil
}

func validDigest(s string) bool {
	b, err := hex.DecodeString(s)
	return err == nil && len(b) == sha256.Size
}

func (u *Updater) doRequest(ctx context.Context, repo, filename, rangeHeader string) (*http.Response, error) {
	if !repoFormat.MatchString(repo) {
		return nil, errors.New("GitHub 仓库格式需为 owner/repo")
	}
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, u.origin+"/"+repo+"/releases/latest/download/"+filename, nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("User-Agent", apkDownloadUserAgent)
	if rangeHeader != "" {
		req.Header.Set("Range", rangeHeader)
	}
	return u.HTTP.Do(req)
}

func (u *Updater) get(ctx context.Context, repo, filename string) (*http.Response, error) {
	var lastErr error
	for attempt := 0; attempt < 2; attempt++ {
		if attempt > 0 {
			if err := sleepWithContext(ctx, min(u.effectiveRetryDelay(), 250*time.Millisecond)); err != nil {
				return nil, err
			}
		}
		resp, err := u.doRequest(ctx, repo, filename, "")
		if err != nil {
			lastErr = err
			if ctx.Err() != nil {
				return nil, err
			}
			continue
		}
		if resp.StatusCode == http.StatusOK {
			return resp, nil
		}
		code := resp.StatusCode
		resp.Body.Close()
		lastErr = fmt.Errorf("获取 %s 失败 HTTP %d", filename, code)
		if !isRetryableHTTPStatus(code) {
			return nil, lastErr
		}
	}
	return nil, lastErr
}

func (u *Updater) FetchLatest(ctx context.Context, repo string) (*ReleaseInfo, error) {
	repo = config.ReleaseRepo(repo)
	ctx, cancel := context.WithTimeout(ctx, 20*time.Second)
	defer cancel()
	resp, err := u.get(ctx, repo, "latest.json")
	if err != nil {
		return nil, err
	}
	defer resp.Body.Close()
	var manifest struct {
		APK ReleaseAsset  `json:"apk"`
		AVM *ReleaseAsset `json:"avm"`
	}
	const limit = 64 << 10
	data, err := io.ReadAll(io.LimitReader(resp.Body, limit+1))
	if err != nil {
		return nil, err
	}
	if len(data) > limit || json.Unmarshal(data, &manifest) != nil {
		return nil, errors.New("latest.json 格式错误")
	}
	a := manifest.APK
	if !apkName.MatchString(a.Name) || !filepath.IsLocal(a.Name) || !validDigest(a.SHA256) || strings.TrimSpace(a.Version) == "" || a.VersionCode <= 0 {
		return nil, errors.New("latest.json 中的 APK 条目无效")
	}
	var desktop *ReleaseAsset
	if manifest.AVM != nil {
		d := *manifest.AVM
		if !exeName.MatchString(d.Name) || !filepath.IsLocal(d.Name) || !validDigest(d.SHA256) || strings.TrimSpace(d.Version) == "" || d.VersionCode <= 0 {
			return nil, errors.New("latest.json 中的桌面端条目无效")
		}
		desktop = &d
	}
	return &ReleaseInfo{Repo: repo, TagName: a.Version, HTMLURL: u.origin + "/" + repo + "/releases/latest", APKAsset: &a, DesktopAsset: desktop}, nil
}

func (u *Updater) DownloadReleaseAPK(ctx context.Context, rel *ReleaseInfo, destDir string, progress func(int64, int64, float64)) (string, error) {
	if rel == nil || rel.APKAsset == nil || !apkName.MatchString(rel.APKAsset.Name) || !filepath.IsLocal(rel.APKAsset.Name) {
		return "", errors.New("无效的 APK 文件名")
	}
	if !validDigest(u.certPin) {
		return "", errors.New("此桌面包未配置正式 APK 签名证书指纹")
	}
	a := rel.APKAsset
	if !validDigest(a.SHA256) {
		return "", errors.New("APK SHA256 清单无效")
	}
	if err := os.MkdirAll(destDir, 0755); err != nil {
		return "", err
	}

	dest := filepath.Join(destDir, a.Name)
	if info, err := os.Stat(dest); err == nil && !info.IsDir() && info.Size() > 0 {
		if sum, err := sha256File(dest); err == nil && strings.EqualFold(sum, a.SHA256) {
			if cert, err := u.signer(dest); err == nil && strings.EqualFold(cert, u.certPin) {
				if progress != nil {
					progress(info.Size(), info.Size(), 0)
				}
				return dest, nil
			}
		}
	}

	hashKey := strings.ToLower(a.SHA256)[:16]
	partPath := filepath.Join(destDir, fmt.Sprintf("%s.%s.part", a.Name, hashKey))
	statePath := partPath + ".ranges"
	cleanupStaleParts(destDir, a.Name, filepath.Base(partPath), filepath.Base(statePath))

	var progressMu sync.Mutex
	var lastReport atomic.Int64
	started := time.Now()
	emitProgress := func(got, total, sessionBytes int64, force bool) {
		if progress == nil {
			return
		}
		now := time.Now()
		if !force {
			prev := lastReport.Load()
			if prev != 0 && now.Sub(time.Unix(0, prev)) < 120*time.Millisecond {
				return
			}
		}
		lastReport.Store(now.UnixNano())
		bps := float64(0)
		if elapsed := now.Sub(started).Seconds(); elapsed > 0 && sessionBytes > 0 {
			bps = float64(sessionBytes) / elapsed
		}
		progressMu.Lock()
		progress(got, total, bps)
		progressMu.Unlock()
	}

	if err := u.downloadResumable(ctx, rel.Repo, a, partPath, statePath, emitProgress); err != nil {
		return "", err
	}
	return u.verifyAndFinalizeAPK(partPath, statePath, dest, a)
}

func (u *Updater) downloadResumable(ctx context.Context, repo string, a *ReleaseAsset, partPath, statePath string, emit func(got, total, session int64, force bool)) error {
	// Probe byte-range support with a 1-byte Range GET; if the server ignores Range
	// and responds 200 OK, stream that open response immediately with zero extra round trips.
	var (
		probeCtx    context.Context
		cancelProbe context.CancelFunc
		probeResp   *http.Response
		probeErr    error
	)
	for attempt := 0; attempt < 4; attempt++ {
		if attempt > 0 {
			if err := sleepWithContext(ctx, retryBackoff(u.effectiveRetryDelay(), attempt)); err != nil {
				return err
			}
		}
		reqCtx, cancel := context.WithCancel(ctx)
		resp, err := u.doRequest(reqCtx, repo, a.Name, "bytes=0-0")
		if err == nil {
			if isRetryableHTTPStatus(resp.StatusCode) {
				code := resp.StatusCode
				resp.Body.Close()
				cancel()
				probeErr = fmt.Errorf("获取 %s 失败 HTTP %d", a.Name, code)
				continue
			}
			probeCtx, cancelProbe, probeResp, probeErr = reqCtx, cancel, resp, nil
			break
		}
		cancel()
		probeErr = err
		if ctx.Err() != nil {
			return ctx.Err()
		}
	}
	if probeErr != nil {
		return probeErr
	}
	defer cancelProbe()

	switch probeResp.StatusCode {
	case http.StatusPartialContent:
		start, end, total, ok := parseContentRange(probeResp.Header.Get("Content-Range"))
		_, _ = io.CopyN(io.Discard, probeResp.Body, 1)
		probeResp.Body.Close()
		cancelProbe()
		if !ok || start != 0 || end != 0 || total <= 0 {
			return errors.New("服务器返回了无效的 Content-Range")
		}
		if total > maxAPKDownloadBytes {
			return errors.New("APK 文件过大")
		}
		if a.Size > 0 && total != a.Size {
			return fmt.Errorf("APK 大小与清单不符 (%d != %d)", total, a.Size)
		}
		if total >= u.effectiveChunkThreshold() {
			err := u.downloadChunked(ctx, repo, a.Name, partPath, statePath, total, emit)
			if !errors.Is(err, errRangeUnsupported) {
				return err
			}
			// Remove sparse pre-truncated chunked staging files before falling back to sequential prefix resume.
			os.Remove(statePath)
			os.Remove(partPath)
		}
		return u.downloadSequentialRange(ctx, repo, a.Name, partPath, statePath, total, emit)

	case http.StatusOK:
		os.Remove(statePath)
		err := u.streamWholeResponse(probeCtx, cancelProbe, probeResp, partPath, a.Size, emit)
		probeResp.Body.Close()
		cancelProbe()
		if err == nil || ctx.Err() != nil {
			return err
		}
		return u.downloadWholeWithRetry(ctx, repo, a.Name, partPath, a.Size, emit)

	default:
		code := probeResp.StatusCode
		probeResp.Body.Close()
		cancelProbe()
		return fmt.Errorf("获取 %s 失败 HTTP %d", a.Name, code)
	}
}

func (u *Updater) downloadChunked(ctx context.Context, repo, filename, partPath, statePath string, total int64, emit func(got, total, session int64, force bool)) error {
	block := u.effectiveChunkSize()
	if block <= 0 {
		block = defaultAPKChunkSize
	}
	numChunks := int((total + block - 1) / block)
	f, err := os.OpenFile(partPath, os.O_CREATE|os.O_RDWR, 0600)
	if err != nil {
		return err
	}
	defer f.Close()

	ready := make([]byte, numChunks)
	if info, err := f.Stat(); err == nil && info.Size() == total {
		if saved, err := os.ReadFile(statePath); err == nil && len(saved) == numChunks && validChunkBitmap(saved) {
			copy(ready, saved)
		}
	}
	if err := f.Truncate(total); err != nil {
		return err
	}
	if err := os.WriteFile(statePath, ready, 0600); err != nil {
		return err
	}

	var doneBytes atomic.Int64
	var sessionBytes atomic.Int64
	initialReady := append([]byte(nil), ready...)
	for i, complete := range initialReady {
		if complete == 1 {
			doneBytes.Add(min(block, total-int64(i)*block))
		}
	}
	if cur := doneBytes.Load(); cur > 0 {
		emit(cur, total, 0, true)
	}

	dlCtx, cancel := context.WithCancelCause(ctx)
	defer cancel(nil)

	var nextIdx atomic.Int64
	var stateMu sync.Mutex
	var wg sync.WaitGroup

	workers := min(u.effectiveConcurrency(), numChunks)
	if workers < 1 {
		workers = 1
	}

	onBytes := func(n int64) {
		got := doneBytes.Add(n)
		sess := sessionBytes.Add(n)
		emit(got, total, sess, false)
	}

	const (
		maxStalledFailures = 6
		maxChunkAttempts   = 24
	)
	for range workers {
		wg.Go(func() {
			for dlCtx.Err() == nil {
				idx := int(nextIdx.Add(1) - 1)
				if idx >= numChunks {
					return
				}
				if initialReady[idx] == 1 {
					continue
				}
				start := int64(idx) * block
				end := min(start+block, total) - 1
				cursor := start
				stalledFailures := 0
				var lastErr error

				for attempt := 0; attempt < maxChunkAttempts && cursor <= end; attempt++ {
					n, retryable, err := u.downloadRangeSlice(dlCtx, repo, filename, f, cursor, end, total, onBytes)
					cursor += n
					if err == nil && cursor > end {
						lastErr = nil
						break
					}
					lastErr = err
					if dlCtx.Err() != nil {
						return
					}
					if !retryable {
						cancel(err)
						return
					}
					if n > 0 {
						stalledFailures = 0
						if err := sleepWithContext(dlCtx, u.effectiveRetryDelay()/2); err != nil {
							return
						}
						continue
					}
					stalledFailures++
					if stalledFailures >= maxStalledFailures {
						cancel(lastErr)
						return
					}
					if err := sleepWithContext(dlCtx, retryBackoff(u.effectiveRetryDelay(), stalledFailures)); err != nil {
						return
					}
				}
				if cursor <= end {
					if lastErr == nil {
						lastErr = io.ErrUnexpectedEOF
					}
					cancel(lastErr)
					return
				}
				stateMu.Lock()
				ready[idx] = 1
				if err := os.WriteFile(statePath, ready, 0600); err != nil {
					stateMu.Unlock()
					cancel(err)
					return
				}
				stateMu.Unlock()
				emit(doneBytes.Load(), total, sessionBytes.Load(), false)
			}
		})
	}

	wg.Wait()
	if err := context.Cause(dlCtx); err != nil {
		return err
	}
	if err := f.Close(); err != nil {
		return err
	}
	emit(doneBytes.Load(), total, sessionBytes.Load(), true)
	return nil
}

func (u *Updater) downloadRangeSlice(ctx context.Context, repo, filename string, file *os.File, start, end, total int64, onBytes func(int64)) (int64, bool, error) {
	reqCtx, cancelReq := context.WithCancel(ctx)
	defer cancelReq()

	rangeHeader := fmt.Sprintf("bytes=%d-%d", start, end)
	resp, err := u.doRequest(reqCtx, repo, filename, rangeHeader)
	if err != nil {
		return 0, ctx.Err() == nil, err
	}
	defer resp.Body.Close()

	if resp.StatusCode == http.StatusOK {
		return 0, false, errRangeUnsupported
	}
	if isRetryableHTTPStatus(resp.StatusCode) {
		return 0, true, fmt.Errorf("获取 %s 失败 HTTP %d", filename, resp.StatusCode)
	}
	wantRange := fmt.Sprintf("bytes %d-%d/%d", start, end, total)
	if resp.StatusCode != http.StatusPartialContent || resp.Header.Get("Content-Range") != wantRange {
		return 0, false, fmt.Errorf("分片响应无效 HTTP %d (%s)", resp.StatusCode, resp.Header.Get("Content-Range"))
	}

	want := end - start + 1
	written, stalled, readErr := copyWithStallWatchdog(reqCtx, cancelReq, resp.Body, io.NewOffsetWriter(file, start), want, u.effectiveStallTimeout(), onBytes)
	if readErr == nil && written == want {
		return written, false, nil
	}
	if stalled && ctx.Err() == nil {
		return written, true, errors.New("下载连接超时无响应")
	}
	if readErr == nil && written < want {
		return written, true, io.ErrUnexpectedEOF
	}
	return written, ctx.Err() == nil, readErr
}

func (u *Updater) downloadSequentialRange(ctx context.Context, repo, filename, partPath, statePath string, total int64, emit func(got, total, session int64, force bool)) error {
	if _, err := os.Stat(statePath); err == nil {
		// Never treat a sparse chunked staging file as a valid contiguous prefix.
		os.Remove(statePath)
		os.Remove(partPath)
	}
	f, err := os.OpenFile(partPath, os.O_CREATE|os.O_RDWR, 0600)
	if err != nil {
		return err
	}
	defer f.Close()

	var offset int64
	if info, err := f.Stat(); err == nil {
		if info.Size() > 0 && info.Size() <= total {
			offset = info.Size()
		} else if info.Size() > total {
			if err := f.Truncate(0); err != nil {
				return err
			}
		}
	}
	if offset > 0 {
		emit(offset, total, 0, true)
	}

	var sessionBytes int64
	stalledFailures := 0
	const (
		maxStalledFailures = 6
		maxAttempts        = 24
	)
	for attempt := 0; attempt < maxAttempts && offset < total; attempt++ {
		reqCtx, cancelReq := context.WithCancel(ctx)
		rangeHeader := fmt.Sprintf("bytes=%d-%d", offset, total-1)
		resp, err := u.doRequest(reqCtx, repo, filename, rangeHeader)
		if err != nil {
			cancelReq()
			if ctx.Err() != nil {
				return ctx.Err()
			}
			stalledFailures++
			if stalledFailures >= maxStalledFailures {
				return err
			}
			if err := sleepWithContext(ctx, retryBackoff(u.effectiveRetryDelay(), stalledFailures)); err != nil {
				return err
			}
			continue
		}

		if resp.StatusCode == http.StatusRequestedRangeNotSatisfiable {
			resp.Body.Close()
			cancelReq()
			if offset == 0 {
				return fmt.Errorf("获取 %s 失败 HTTP 416", filename)
			}
			if err := f.Truncate(0); err != nil {
				return err
			}
			offset = 0
			continue
		}
		if isRetryableHTTPStatus(resp.StatusCode) {
			code := resp.StatusCode
			resp.Body.Close()
			cancelReq()
			stalledFailures++
			if stalledFailures >= maxStalledFailures {
				return fmt.Errorf("获取 %s 失败 HTTP %d", filename, code)
			}
			if err := sleepWithContext(ctx, retryBackoff(u.effectiveRetryDelay(), stalledFailures)); err != nil {
				return err
			}
			continue
		}

		writeOffset := offset
		want := total - offset
		if resp.StatusCode == http.StatusOK {
			if err := f.Truncate(0); err != nil {
				resp.Body.Close()
				cancelReq()
				return err
			}
			offset = 0
			writeOffset = 0
			want = total
		} else {
			wantRange := fmt.Sprintf("bytes %d-%d/%d", offset, total-1, total)
			if resp.StatusCode != http.StatusPartialContent || resp.Header.Get("Content-Range") != wantRange {
				code, cr := resp.StatusCode, resp.Header.Get("Content-Range")
				resp.Body.Close()
				cancelReq()
				return fmt.Errorf("续传响应无效 HTTP %d (%s)", code, cr)
			}
		}

		written, stalled, readErr := copyWithStallWatchdog(reqCtx, cancelReq, resp.Body, io.NewOffsetWriter(f, writeOffset), want, u.effectiveStallTimeout(), func(n int64) {
			offset += n
			sessionBytes += n
			emit(offset, total, sessionBytes, false)
		})
		resp.Body.Close()
		cancelReq()

		if readErr == nil && written == want {
			emit(offset, total, sessionBytes, true)
			return f.Close()
		}
		if ctx.Err() != nil {
			return ctx.Err()
		}
		if written > 0 {
			stalledFailures = 0
			if err := sleepWithContext(ctx, u.effectiveRetryDelay()/2); err != nil {
				return err
			}
			continue
		}
		stalledFailures++
		if stalledFailures >= maxStalledFailures {
			if stalled {
				return errors.New("下载连接超时无响应")
			}
			if readErr != nil {
				return readErr
			}
			return io.ErrUnexpectedEOF
		}
		if err := sleepWithContext(ctx, retryBackoff(u.effectiveRetryDelay(), stalledFailures)); err != nil {
			return err
		}
	}
	if offset < total {
		return io.ErrUnexpectedEOF
	}
	return f.Close()
}

func (u *Updater) downloadWholeWithRetry(ctx context.Context, repo, filename, partPath string, expectedSize int64, emit func(got, total, session int64, force bool)) error {
	var lastErr error
	for attempt := 1; attempt <= 4; attempt++ {
		if err := sleepWithContext(ctx, retryBackoff(u.effectiveRetryDelay(), attempt)); err != nil {
			return err
		}
		reqCtx, cancelReq := context.WithCancel(ctx)
		resp, err := u.doRequest(reqCtx, repo, filename, "")
		if err != nil {
			cancelReq()
			lastErr = err
			if ctx.Err() != nil {
				return ctx.Err()
			}
			continue
		}
		if resp.StatusCode != http.StatusOK {
			code := resp.StatusCode
			resp.Body.Close()
			cancelReq()
			lastErr = fmt.Errorf("获取 %s 失败 HTTP %d", filename, code)
			if !isRetryableHTTPStatus(code) {
				return lastErr
			}
			continue
		}
		err = u.streamWholeResponse(reqCtx, cancelReq, resp, partPath, expectedSize, emit)
		resp.Body.Close()
		cancelReq()
		if err == nil {
			return nil
		}
		lastErr = err
		if ctx.Err() != nil {
			return ctx.Err()
		}
	}
	if lastErr == nil {
		lastErr = io.ErrUnexpectedEOF
	}
	return lastErr
}

func (u *Updater) streamWholeResponse(reqCtx context.Context, cancelReq context.CancelFunc, resp *http.Response, partPath string, expectedSize int64, emit func(got, total, session int64, force bool)) error {
	f, err := os.OpenFile(partPath, os.O_CREATE|os.O_RDWR|os.O_TRUNC, 0600)
	if err != nil {
		return err
	}
	defer f.Close()

	total := resp.ContentLength
	if total < 0 {
		total = expectedSize
	}
	limit := int64(maxAPKDownloadBytes) + 1
	if total > maxAPKDownloadBytes {
		return errors.New("APK 文件过大")
	}

	var got int64
	written, stalled, readErr := copyWithStallWatchdog(reqCtx, cancelReq, resp.Body, f, limit, u.effectiveStallTimeout(), func(n int64) {
		got += n
		emit(got, total, got, false)
	})
	if written > maxAPKDownloadBytes {
		return errors.New("APK 文件过大")
	}
	if stalled {
		return errors.New("下载连接超时无响应")
	}
	if readErr != nil {
		return readErr
	}
	if resp.ContentLength > 0 && written < resp.ContentLength {
		return io.ErrUnexpectedEOF
	}
	if expectedSize > 0 && written != expectedSize {
		return io.ErrUnexpectedEOF
	}
	emit(got, total, got, true)
	return f.Close()
}

func (u *Updater) verifyAndFinalizeAPK(partPath, statePath, dest string, a *ReleaseAsset) (string, error) {
	sum, err := sha256File(partPath)
	if err != nil {
		os.Remove(partPath)
		os.Remove(statePath)
		return "", err
	}
	if !strings.EqualFold(a.SHA256, sum) {
		os.Remove(partPath)
		os.Remove(statePath)
		return "", errors.New("APK SHA256 不匹配")
	}
	cert, err := u.signer(partPath)
	if err != nil {
		os.Remove(partPath)
		os.Remove(statePath)
		return "", err
	}
	if !strings.EqualFold(cert, u.certPin) {
		os.Remove(partPath)
		os.Remove(statePath)
		return "", errors.New("APK 签名证书指纹不匹配")
	}
	if err := os.Rename(partPath, dest); err != nil {
		return "", err
	}
	os.Remove(statePath)
	return dest, nil
}

func copyWithStallWatchdog(ctx context.Context, cancel context.CancelFunc, src io.Reader, dst io.Writer, maxBytes int64, stallTimeout time.Duration, onBytes func(int64)) (int64, bool, error) {
	var lastActivity atomic.Int64
	lastActivity.Store(time.Now().UnixNano())
	var stalled atomic.Bool

	stopWatch := make(chan struct{})
	watchDone := make(chan struct{})
	if stallTimeout > 0 {
		go func() {
			defer close(watchDone)
			interval := min(max(stallTimeout/3, 25*time.Millisecond), 5*time.Second)
			ticker := time.NewTicker(interval)
			defer ticker.Stop()
			for {
				select {
				case <-stopWatch:
					return
				case <-ctx.Done():
					return
				case <-ticker.C:
					if time.Since(time.Unix(0, lastActivity.Load())) >= stallTimeout {
						stalled.Store(true)
						cancel()
						return
					}
				}
			}
		}()
	} else {
		close(watchDone)
	}
	defer func() {
		close(stopWatch)
		<-watchDone
	}()

	buf := make([]byte, 64*1024)
	var written int64
	for written < maxBytes {
		toRead := len(buf)
		if rem := maxBytes - written; rem < int64(toRead) {
			toRead = int(rem)
		}
		nr, readErr := src.Read(buf[:toRead])
		if nr > 0 {
			lastActivity.Store(time.Now().UnixNano())
			nw, writeErr := dst.Write(buf[:nr])
			if nw > 0 {
				written += int64(nw)
				if onBytes != nil {
					onBytes(int64(nw))
				}
			}
			if writeErr != nil {
				return written, stalled.Load(), writeErr
			}
			if nw != nr {
				return written, stalled.Load(), io.ErrShortWrite
			}
		}
		if readErr == io.EOF {
			return written, stalled.Load(), nil
		}
		if readErr != nil {
			return written, stalled.Load(), readErr
		}
	}
	return written, stalled.Load(), nil
}

func parseContentRange(header string) (start, end, total int64, ok bool) {
	body, hasPrefix := strings.CutPrefix(strings.TrimSpace(header), "bytes ")
	if !hasPrefix {
		return 0, 0, 0, false
	}
	span, totalStr, hasSlash := strings.Cut(body, "/")
	if !hasSlash || totalStr == "*" {
		return 0, 0, 0, false
	}
	startStr, endStr, hasDash := strings.Cut(span, "-")
	if !hasDash {
		return 0, 0, 0, false
	}
	s, err1 := strconv.ParseInt(startStr, 10, 64)
	e, err2 := strconv.ParseInt(endStr, 10, 64)
	t, err3 := strconv.ParseInt(totalStr, 10, 64)
	if err1 != nil || err2 != nil || err3 != nil || s < 0 || e < s || t <= e {
		return 0, 0, 0, false
	}
	return s, e, t, true
}

func sha256File(path string) (string, error) {
	f, err := os.Open(path)
	if err != nil {
		return "", err
	}
	defer f.Close()
	h := sha256.New()
	if _, err := io.Copy(h, f); err != nil {
		return "", err
	}
	return hex.EncodeToString(h.Sum(nil)), nil
}

func validChunkBitmap(b []byte) bool {
	for _, v := range b {
		if v != 0 && v != 1 {
			return false
		}
	}
	return true
}

func cleanupStaleParts(destDir, assetName, keepPart, keepState string) {
	entries, err := os.ReadDir(destDir)
	if err != nil {
		return
	}
	prefix := assetName + "."
	for _, e := range entries {
		if e.IsDir() {
			continue
		}
		name := e.Name()
		if name == keepPart || name == keepState {
			continue
		}
		if strings.HasPrefix(name, prefix) && (strings.HasSuffix(name, ".part") || strings.HasSuffix(name, ".part.ranges")) {
			os.Remove(filepath.Join(destDir, name))
		}
	}
}

func isRetryableHTTPStatus(code int) bool {
	return code == http.StatusTooManyRequests || code == http.StatusRequestTimeout || (code >= 500 && code <= 599)
}

func retryBackoff(base time.Duration, attempt int) time.Duration {
	if base <= 0 {
		return 0
	}
	shift := min(max(attempt-1, 0), 3)
	return min(base<<shift, 4*time.Second)
}

func sleepWithContext(ctx context.Context, d time.Duration) error {
	if d <= 0 {
		return ctx.Err()
	}
	t := time.NewTimer(d)
	defer t.Stop()
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-t.C:
		return nil
	}
}

// DiscoverLocalAPK checks sibling APKs beside the running executable first,
// then an explicit remembered path, and finally quest-apk/Build/ABPlayer*.apk.
func DiscoverLocalAPK(abPlayerDir, explicitPath string) *LocalAPK {
	exeDir := ""
	if exe, err := os.Executable(); err == nil {
		exeDir = filepath.Dir(exe)
	}
	return discoverLocalAPKIn(exeDir, abPlayerDir, explicitPath)
}

func discoverLocalAPKIn(exeDir, abPlayerDir, explicitPath string) *LocalAPK {
	type candidate struct {
		path     string
		adjacent bool
	}
	var candidates []candidate
	if dir := strings.TrimSpace(exeDir); dir != "" {
		candidates = append(candidates,
			candidate{filepath.Join(dir, "ABPlayer-Release.apk"), true},
			candidate{filepath.Join(dir, "ABPlayer.apk"), true},
		)
	}
	if p := strings.TrimSpace(explicitPath); p != "" {
		adj := exeDir != "" && strings.EqualFold(filepath.Clean(filepath.Dir(p)), filepath.Clean(exeDir))
		candidates = append(candidates, candidate{p, adj})
	}
	if dir := strings.TrimSpace(abPlayerDir); dir != "" {
		candidates = append(candidates,
			candidate{filepath.Join(dir, "Build", "ABPlayer-Release.apk"), false},
			candidate{filepath.Join(dir, "Build", "ABPlayer.apk"), false},
		)
	}
	for _, cand := range candidates {
		info, err := os.Stat(cand.path)
		if err == nil && !info.IsDir() {
			return &LocalAPK{
				Path:     cand.path,
				Name:     filepath.Base(cand.path),
				Size:     info.Size(),
				ModTime:  info.ModTime(),
				Adjacent: cand.adjacent,
			}
		}
	}
	return nil
}

// NormalizeVersion strips leading "v"/"V" for clean version comparison.
func NormalizeVersion(v string) string {
	return strings.TrimLeft(strings.TrimSpace(v), "vV")
}
