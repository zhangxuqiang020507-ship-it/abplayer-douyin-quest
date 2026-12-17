package uiapp

import (
	"ab-player-desktop/internal/config"
	"fmt"

	"github.com/egoist/mygo/ui"
)

// Never conflate a failed or skipped package query with an uninstalled APK.
func (a *App) headsetStatusLocked() string {
	dev := a.primaryDeviceLocked()
	if dev != nil {
		if dev.Installed {
			return fmt.Sprintf("已安装 %s (%d)", dev.AppVer, dev.AppCode)
		}
		if dev.PackageChecked {
			return "未安装"
		}
		return "未检测"
	}
	hasOtherOnline := false
	for _, d := range a.devices {
		if d.IsWireless() {
			continue
		}
		if serial := a.settings.TargetDeviceSerial; serial != "" && d.Serial != serial {
			if d.OnlineQuest() {
				hasOtherOnline = true
			}
			continue
		}
		if d.State == "unauthorized" {
			return "未授权"
		}
		if d.OnlineQuest() {
			return "未检测 · 请选择头显"
		}
	}
	if hasOtherOnline {
		return "未检测 · 请选择头显"
	}
	if !a.adbEnumerated {
		return "未检测"
	}
	return "未连接"
}

// renderApkSection renders the compact Quest APK GitHub Release + local ADB installer card inside 账号同步.
func (a *App) renderApkSection(c *ui.Context, pal Palette) {
	a.mu.Lock()
	repo := config.ReleaseRepo(a.settings.GitHubRepo)
	rel := a.releaseInfo
	relLoading := a.releaseLoading
	relErr := a.releaseErr
	locAPK := a.localAPK
	busy := a.apkBusy
	canCancel := a.apkCancel != nil
	pairing := a.pushBusy
	stage := a.apkStage
	prog := a.apkProgress
	speed := a.apkSpeed
	lastRes := a.apkLastResult
	dev := a.primaryDeviceLocked()
	wirelessReady := a.wirelessReadyLocked()
	localVer := a.headsetStatusLocked()
	desktopUpdate := a.desktopUpdateAvailableLocked()
	desktopRemoteVer := ""
	if desktopUpdate {
		desktopRemoteVer = rel.DesktopAsset.Version
	}
	a.mu.Unlock()

	questOn := dev != nil
	remoteVer := "未检测"
	hasRemoteAPK := rel != nil && rel.APKAsset != nil
	if rel != nil && rel.TagName != "" {
		remoteVer = rel.TagName
		if dev != nil && dev.Installed && !rel.NewerThan(dev.AppCode) {
			remoteVer += " · 已是最新"
			hasRemoteAPK = false
		}
	}

	surfaceCard(c.Key("apk-compact-card"), pal, 12, 14, 18).FillWidth().Gap(10).Children(func() {
		ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(14).Children(func() {
			ui.Column(c).Grow(1).Gap(3).Children(func() {
				ui.Row(c).AlignItems(ui.Center).Gap(8).Children(func() {
					ui.Text(c, "安装头显应用").FontSize(14).FontWeight(600).TextColor(pal.TextPrimary)
					verCol := pal.TextMuted
					verWeight := 500
					verLabel := "头显 " + localVer
					if dev != nil && dev.Installed {
						verCol, verWeight = pal.StatusOK, 600
					} else if wirelessReady {
						verLabel = "无线模式（插线可安装/更新）"
					}
					ui.Text(c, verLabel).FontSize(12).FontWeight(verWeight).TextColor(verCol).SingleLine()
					if relLoading {
						ui.Text(c, "· 正在连通 GitHub…").FontSize(11.5).FontWeight(500).TextColor(pal.Accent).SingleLine()
					} else {
						ui.Text(c, "· GH "+remoteVer).FontSize(11.5).TextColor(pal.TextMuted).SingleLine()
					}
				})
				sub := repo
				subCol := pal.TextSecondary
				if busy {
					sub = stage
					if speed != "" {
						sub += " · " + speed
					}
				} else if relLoading {
					sub = "正在连通 GitHub 检查桌面端与头显最新版本…"
					subCol = pal.Accent
				} else if lastRes != "" {
					sub = lastRes
				} else if relErr != "" {
					sub = relErr
					subCol = pal.StatusWarn
				} else if locAPK != nil {
					sub = fmt.Sprintf("本地包就绪：%s (%s)", locAPK.Name, humanBytes(locAPK.Size))
				}
				ui.Text(c, sub).FontSize(12).TextColor(subCol).SingleLine().Tooltip(sub)
			})

			ui.Row(c).Gap(6).AlignItems(ui.Center).Children(func() {
				if busy && canCancel {
					if pillButton(c, "apk-gh-cancel", pal, iconStop, "取消下载", false, false) {
						a.CancelAPKDownload()
					}
				} else if pillButton(c, "apk-gh-install", pal, iconCloud, "GH 更新", hasRemoteAPK, busy || pairing || !hasRemoteAPK || !questOn) {
					a.DownloadAndInstallReleaseAPK()
				}
				if locAPK != nil {
					if pillButton(c, "apk-install-local", pal, iconApk, "本地直装", false, busy || pairing || !questOn) {
						a.InstallLocalAPK(locAPK.Path)
					}
				} else {
					if pillButton(c, "apk-pick-local", pal, iconFolder, "选包安装", false, busy || pairing || !questOn) {
						a.PickLocalAPKAndInstall()
					}
				}
				checkTip := "检查桌面端与头显更新"
				if relLoading {
					checkTip = "正在连通 GitHub 检查更新…"
				}
				if spinIconGhostButton(c, "apk-check", pal, iconRefresh, checkTip, pal.Accent, relLoading, relLoading) {
					a.CheckAPKReleaseManual()
				}
				if rel != nil && rel.HTMLURL != "" {
					if iconGhostButton(c, "apk-open-gh", pal, iconExternal, "打开 GitHub Release", pal.Accent, false) {
						a.openExternal(rel.HTMLURL)
					}
				}
			})
		})

		if desktopUpdate {
			msg := fmt.Sprintf("主应用有新版（%s），请前往 GitHub 下载新 EXE 覆盖安装；建议先更新桌面端再更头显 APK", desktopRemoteVer)
			ui.Row(c.Key("desktop-update-row")).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
				ui.Text(c, msg).Grow(1).FontSize(12).TextColor(pal.StatusWarn).SingleLine().Tooltip(msg)
				if rel != nil && rel.HTMLURL != "" {
					if pillButton(c, "desktop-open-gh", pal, iconExternal, "前往 GitHub", true, false) {
						a.openExternal(rel.HTMLURL)
					}
				}
			})
		}

		if busy || prog > 0 {
			ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(12).Children(func() {
				ui.Column(c).Grow(1).Children(func() {
					drawDualLinearBar(c, "apk-prog-bar", pal, 0, float32(prog), busy, 6, pal.Accent)
				})
				ui.Text(c, fmt.Sprintf("%.0f%%", clamp01(float32(prog))*100)).FontSize(12).FontWeight(600).TextColor(pal.Accent).SingleLine()
			})
		}
	})
}
