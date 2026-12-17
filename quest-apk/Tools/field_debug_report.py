"""Parse a pulled FieldDebug session bundle and build a synced VrApi + MP4 HTML report."""
from __future__ import annotations

import argparse
from datetime import datetime
import html
import json
from pathlib import Path
import re
import sys
from typing import Any


LOGCAT_LINE_RE = re.compile(
    r"^\s*(\d+\.\d+)\s+(\d+)\s+(\d+)\s+([VDIWEFA])\s+(.+?)\s*:\s?(.*)$"
)
VRAPI_FPS_RE = re.compile(r"FPS=(\d+)/(\d+)")
VRAPI_STALE_HIST_RE = re.compile(r"Stale2/5/10/max=(\d+)/(\d+)/(\d+)/(\d+)")
VRAPI_CPUGPU_LVL_RE = re.compile(r"CPU\d*/GPU=(\d+)/(\d+),(\d+)/(\d+)MHz")
VRAPI_TEMP_RE = re.compile(r"Temp=([\d.]+)C/([\d.]+)C")
VRAPI_CPU_PCT_RE = re.compile(r"CPU%=([\d.]+)\(W([\d.]+)\)")
VRAPI_LCNT_RE = re.compile(r"LCnt=(\d+)\(DR(\d+),LM(\d+)\)")
VRAPI_KV_RE = re.compile(
    r"\b(Prd|Tear|Early|Stale|Lat|Fov|Mem|Free|PLS|TW|App|GD|SPC|CPU&GPU|GPU%|ICFLp95|SF|Preempt)=(-?[\d.]+)"
)


def parse_vrapi_msg(msg: str) -> dict[str, Any] | None:
    m_fps = VRAPI_FPS_RE.search(msg)
    if not m_fps:
        return None
    rec: dict[str, Any] = {
        "fps": int(m_fps.group(1)),
        "target_fps": int(m_fps.group(2)),
    }
    if m := VRAPI_STALE_HIST_RE.search(msg):
        rec["stale2"] = int(m.group(1))
        rec["stale5"] = int(m.group(2))
        rec["stale10"] = int(m.group(3))
        rec["stale_max"] = int(m.group(4))
    if m := VRAPI_CPUGPU_LVL_RE.search(msg):
        rec["cpu_lvl"] = int(m.group(1))
        rec["gpu_lvl"] = int(m.group(2))
        rec["cpu_mhz"] = int(m.group(3))
        rec["gpu_mhz"] = int(m.group(4))
    if m := VRAPI_TEMP_RE.search(msg):
        rec["temp_soc"] = float(m.group(1))
        rec["temp_skin"] = float(m.group(2))
    if m := VRAPI_CPU_PCT_RE.search(msg):
        rec["cpu_pct"] = float(m.group(1))
        rec["cpu_worst"] = float(m.group(2))
    if m := VRAPI_LCNT_RE.search(msg):
        rec["lcnt"] = int(m.group(1))
        rec["dr"] = int(m.group(2))
        rec["lm"] = int(m.group(3))

    key_map = {
        "Prd": ("prd_ms", float),
        "Tear": ("tear", int),
        "Early": ("early", int),
        "Stale": ("stale", int),
        "Lat": ("lat", int),
        "Fov": ("fov", int),
        "Mem": ("mem_mhz", int),
        "Free": ("free_mb", int),
        "PLS": ("pls", int),
        "TW": ("tw_ms", float),
        "App": ("app_ms", float),
        "GD": ("gd_ms", float),
        "SPC": ("spc_ms", float),
        "CPU&GPU": ("cpu_gpu_ms", float),
        "GPU%": ("gpu_pct", float),
        "ICFLp95": ("icfl_p95", float),
        "SF": ("sf", float),
        "Preempt": ("preempt", int),
    }
    for k, v in VRAPI_KV_RE.findall(msg):
        if k in key_map:
            out_k, cast = key_map[k]
            try:
                rec[out_k] = cast(v)
            except ValueError:
                pass
    return rec


def _as_float(val: Any, default: float = 0.0) -> float:
    try:
        if val is None or isinstance(val, bool):
            return default
        return float(val)
    except (TypeError, ValueError):
        return default


def load_json(path: Path) -> dict[str, Any]:
    if not path.is_file():
        return {}
    try:
        data = json.loads(path.read_text(encoding="utf-8", errors="replace"))
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def recover_anchors_from_events(session_dir: Path) -> tuple[float, float, float]:
    """Recover (start_epoch, video_start_epoch, video_end_epoch) from events.jsonl if meta.json is absent."""
    path = session_dir / "events.jsonl"
    if not path.is_file():
        return 0.0, 0.0, 0.0
    start_epoch = 0.0
    video_start_epoch = 0.0
    video_end_epoch = 0.0
    for raw in path.read_text(encoding="utf-8", errors="replace").splitlines():
        if not raw.strip():
            continue
        try:
            ev = json.loads(raw)
        except ValueError:
            continue
        if not isinstance(ev, dict):
            continue
        kind = ev.get("kind", "")
        t_rel = _as_float(ev.get("t"), 0.0)
        ep = _as_float(ev.get("epoch"), 0.0)
        data = ev.get("data") if isinstance(ev.get("data"), dict) else {}
        if start_epoch <= 0.0 and ep > 0.0:
            start_epoch = round(ep - t_rel, 3)
        if kind == "screen_rec":
            st = str(data.get("status") or "")
            vse = _as_float(data.get("videoStartedEpoch"), 0.0)
            if vse > 0.0 and video_start_epoch <= 0.0:
                video_start_epoch = vse
            elif st == "recording" and ep > 0.0 and video_start_epoch <= 0.0:
                video_start_epoch = ep
            elif (st.startswith("stopped") or "stopped" in st or "failed" in st or (video_start_epoch > 0.0 and st not in ("recording", "awaiting_permission"))) and ep > 0.0:
                video_end_epoch = ep
        elif kind == "session_stop":
            vse = _as_float(data.get("videoStartedEpoch"), 0.0)
            if vse > 0.0 and video_start_epoch <= 0.0:
                video_start_epoch = vse
            if ep > 0.0 and video_end_epoch <= 0.0:
                video_end_epoch = ep
    return start_epoch, video_start_epoch, video_end_epoch


def compute_mp4_offset(epoch: float, video_start_epoch: float, video_end_epoch: float) -> tuple[float | None, str]:
    """Return (mp4_s, mp4_state) where mp4_state is 'in', 'before', 'after', or 'none'."""
    if video_start_epoch <= 0.0 or epoch <= 0.0:
        return None, "none"
    delta = round(epoch - video_start_epoch, 2)
    if delta < 0.0:
        return None, "before"
    if video_end_epoch > video_start_epoch and epoch > video_end_epoch + 0.5:
        return None, "after"
    return delta, "in"


def parse_events(session_dir: Path, start_epoch: float, video_start_epoch: float, video_end_epoch: float) -> list[dict[str, Any]]:
    path = session_dir / "events.jsonl"
    if not path.is_file():
        return []
    out: list[dict[str, Any]] = []
    for raw in path.read_text(encoding="utf-8", errors="replace").splitlines():
        if not raw.strip():
            continue
        try:
            ev = json.loads(raw)
        except ValueError:
            continue
        if not isinstance(ev, dict):
            continue
        kind = str(ev.get("kind") or "")
        if kind in ("perf_1s", "video_pos"):
            continue
        t_rel = _as_float(ev.get("t"), 0.0)
        epoch = _as_float(ev.get("epoch"), 0.0) or (start_epoch + t_rel if start_epoch > 0 else 0.0)
        mp4_s, mp4_state = compute_mp4_offset(epoch, video_start_epoch, video_end_epoch)
        data = ev.get("data") if isinstance(ev.get("data"), dict) else {}
        summary = summarize_event(kind, data)
        if not summary:
            continue
        out.append({
            "t": round(t_rel, 2),
            "epoch": round(epoch, 3),
            "mp4_s": mp4_s,
            "mp4_state": mp4_state,
            "ts": str(ev.get("ts") or ""),
            "kind": kind,
            "summary": summary,
            "data": data,
        })
    return out


def summarize_event(kind: str, data: Any) -> str:
    if not isinstance(data, dict):
        return str(data)
    if kind == "env_state":
        return f"env={data.get('envId')} pt={data.get('passthrough')} seated={data.get('seated')} hole={data.get('holePunch')} fov={data.get('foveation')}"
    if kind == "video_state":
        return (
            f"play={data.get('playing')} {data.get('vidW', 0)}x{data.get('vidH', 0)} "
            f"3D(req={data.get('req3D')},ovl={data.get('overlay3D')},stereo={data.get('displaysStereo')}) "
            f"flat={data.get('flatVisible')} content={str(data.get('content') or '')[-24:]}"
        )
    if kind == "head_motion":
        return "head_moving=ON" if data.get("moving") else "head_moving=OFF"
    if kind == "hitch":
        return f"HITCH {data.get('dtMs')}ms route={data.get('route')} loading={data.get('loading')}"
    if kind == "screen_rec":
        reason = data.get("reason")
        res = data.get("resolution", "")
        tail = f" ({reason})" if reason else (f" {res}" if res else "")
        return f"rec={data.get('status')}{tail}".strip()
    if kind == "ui_state":
        return f"route={data.get('route')} src={data.get('source')} tab={data.get('tab')} drawer={data.get('drawerOpen')} off={data.get('offset')}"
    if kind == "ray_state":
        return ""
    if kind == "http":
        if data.get("ok"):
            return ""
        return f"HTTP FAIL {data.get('service')} {data.get('method')} {data.get('path')} -> {data.get('code')} ({data.get('ms')}ms)"
    if kind in ("session_start", "session_stop", "vrapi_telemetry", "video_seek_or_jump", "app_lifecycle"):
        return json.dumps(data, ensure_ascii=False)[:140]
    return ""


def parse_native_events(session_dir: Path, start_epoch: float, video_start_epoch: float, video_end_epoch: float) -> list[dict[str, Any]]:
    path = session_dir / "native.log"
    if not path.is_file():
        return []
    out: list[dict[str, Any]] = []
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        m = LOGCAT_LINE_RE.match(line)
        if not m:
            continue
        epoch = float(m.group(1))
        tag = m.group(5).strip()
        msg = m.group(6).strip()
        if not any(k in msg for k in (
            "playback_request", "onVideoSizeChanged", "Overlay3DSync", "Enabled Android native Overlay 3D",
            "Sync VSync timing", "Bound flat surface", "Release ", "Init ", "Screen recording"
        )):
            continue
        t_rel = round(epoch - start_epoch, 2) if start_epoch > 0 else 0.0
        mp4_s, mp4_state = compute_mp4_offset(epoch, video_start_epoch, video_end_epoch)
        out.append({
            "t": t_rel,
            "epoch": round(epoch, 3),
            "mp4_s": mp4_s,
            "mp4_state": mp4_state,
            "ts": datetime.fromtimestamp(epoch).strftime("%H:%M:%S.%f")[:-3],
            "kind": f"native:{tag}",
            "summary": msg[:180],
            "data": {},
        })
    return out


def parse_vrapi_log(session_dir: Path, start_epoch: float, video_start_epoch: float, video_end_epoch: float) -> list[dict[str, Any]]:
    path = session_dir / "vrapi.log"
    if not path.is_file():
        return []
    samples: list[dict[str, Any]] = []
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        m = LOGCAT_LINE_RE.match(line)
        if not m:
            continue
        epoch = float(m.group(1))
        rec = parse_vrapi_msg(m.group(6))
        if not rec:
            continue
        base_epoch = start_epoch if start_epoch > 0 else epoch
        if start_epoch <= 0:
            start_epoch = epoch
        mp4_s, mp4_state = compute_mp4_offset(epoch, video_start_epoch, video_end_epoch)
        rec["epoch"] = round(epoch, 3)
        rec["rel_s"] = round(epoch - base_epoch, 2)
        rec["mp4_s"] = mp4_s
        rec["mp4_state"] = mp4_state
        rec["clock"] = datetime.fromtimestamp(epoch).strftime("%H:%M:%S")
        samples.append(rec)
    return samples


def detect_stutter_episodes(samples: list[dict[str, Any]], max_gap_s: float = 2.5) -> list[dict[str, Any]]:
    episodes: list[dict[str, Any]] = []
    cur: list[dict[str, Any]] = []
    for s in samples:
        target = s.get("target_fps", 90) or 90
        bad = (
            s.get("fps", target) < target - 4
            or s.get("stale", 0) >= 6
            or s.get("stale_max", 0) >= 4
            or s.get("tear", 0) >= 2
        )
        if cur and (s.get("epoch", 0.0) - cur[-1].get("epoch", 0.0)) > max_gap_s:
            episodes.append(summarize_episode(cur))
            cur = []
        if bad:
            cur.append(s)
        elif cur:
            episodes.append(summarize_episode(cur))
            cur = []
    if cur:
        episodes.append(summarize_episode(cur))
    return episodes


def summarize_episode(chunk: list[dict[str, Any]]) -> dict[str, Any]:
    span_s = round(max(1.0, chunk[-1]["epoch"] - chunk[0]["epoch"] + 1.0), 1) if len(chunk) > 1 else 1.0
    return {
        "start_s": chunk[0]["rel_s"],
        "end_s": chunk[-1]["rel_s"],
        "mp4_s": chunk[0].get("mp4_s"),
        "mp4_state": chunk[0].get("mp4_state", "none"),
        "samples": len(chunk),
        "duration_s": span_s,
        "min_fps": min(s.get("fps", 0) for s in chunk),
        "stale_sum": sum(s.get("stale", 0) for s in chunk),
        "stale_max": max(s.get("stale_max", 0) for s in chunk),
        "tear_sum": sum(s.get("tear", 0) for s in chunk),
        "max_app_ms": round(max(s.get("app_ms", 0.0) for s in chunk), 2),
        "max_gpu_pct": round(max(s.get("gpu_pct", 0.0) for s in chunk) * 100.0, 1),
        "max_cpu_pct": round(max(s.get("cpu_pct", 0.0) for s in chunk) * 100.0, 1),
    }


def compute_sampling_stats(samples: list[dict[str, Any]], meta: dict[str, Any]) -> dict[str, Any]:
    if not samples:
        return {"samples": 0, "gaps": 0, "coveragePct": 0.0}
    gaps = 0
    for i in range(1, len(samples)):
        if samples[i]["epoch"] - samples[i - 1]["epoch"] > 2.5:
            gaps += 1
    meta_dur = _as_float(meta.get("durationSeconds"), 0.0)
    span = max(meta_dur, samples[-1]["epoch"] - samples[0]["epoch"] + 1.0, float(len(samples)))
    cov = round(min(100.0, (len(samples) / span) * 100.0), 1) if span > 0 else 0.0
    return {"samples": len(samples), "gaps": gaps, "coveragePct": cov}


def compute_env_breakdown(samples: list[dict[str, Any]], events: list[dict[str, Any]]) -> list[dict[str, Any]]:
    env_timeline = [(e["epoch"], e["data"].get("envId", "unknown")) for e in events if e["kind"] == "env_state" and e.get("epoch")]
    vid_timeline = [
        (
            e["epoch"],
            bool(e["data"].get("playing")),
            int(_as_float(e["data"].get("vidW"), 0)),
            int(_as_float(e["data"].get("vidH"), 0)),
            bool(e["data"].get("overlay3D") or e["data"].get("active3D")),
        )
        for e in events if e["kind"] == "video_state" and e.get("epoch") and isinstance(e.get("data"), dict)
    ]
    env_timeline.sort(key=lambda x: x[0])
    vid_timeline.sort(key=lambda x: x[0])

    buckets: dict[str, list[dict[str, Any]]] = {}
    for s in samples:
        ep = s["epoch"]
        env = "unknown"
        for t, eid in env_timeline:
            if t <= ep + 0.25:
                env = eid
            else:
                break
        vid_label = "IDLE"
        for t, playing, vw, vh, is3d in vid_timeline:
            if t <= ep + 0.25:
                if playing and vw > 0:
                    tier = "8K" if vw >= 7000 else ("4K" if vw >= 3500 else f"{vh}p")
                    vid_label = f"{tier} {'3D' if is3d else '2D'}"
                else:
                    vid_label = "IDLE"
            else:
                break
        key = f"{env} | {vid_label}"
        buckets.setdefault(key, []).append(s)

    rows: list[dict[str, Any]] = []
    for key, chunk in buckets.items():
        n = len(chunk)
        rows.append({
            "segment": key,
            "seconds": n,
            "avg_fps": round(sum(s.get("fps", 0) for s in chunk) / n, 1),
            "min_fps": min(s.get("fps", 0) for s in chunk),
            "stale_per_s": round(sum(s.get("stale", 0) for s in chunk) / n, 1),
            "stale_max": max(s.get("stale_max", 0) for s in chunk),
            "tear_sum": sum(s.get("tear", 0) for s in chunk),
            "avg_app_ms": round(sum(s.get("app_ms", 0.0) for s in chunk) / n, 2),
            "avg_gpu_pct": round(sum(s.get("gpu_pct", 0.0) for s in chunk) * 100.0 / n, 1),
            "avg_gpu_mhz": int(round(sum(s.get("gpu_mhz", 0) for s in chunk) / n)),
            "avg_cpu_pct": round(sum(s.get("cpu_pct", 0.0) for s in chunk) * 100.0 / n, 1),
            "avg_preempt": round(sum(s.get("preempt", 0) for s in chunk) / n, 0),
        })
    return rows


def render_html(
    session_dir: Path,
    meta: dict[str, Any],
    samples: list[dict[str, Any]],
    events: list[dict[str, Any]],
    episodes: list[dict[str, Any]],
    breakdown: list[dict[str, Any]],
    sampling: dict[str, Any],
) -> str:
    has_video = (session_dir / "screen.mp4").is_file() and (session_dir / "screen.mp4").stat().st_size > 1024
    payload = json.dumps({
        "meta": meta,
        "samples": samples,
        "events": events,
        "episodes": episodes,
        "breakdown": breakdown,
        "sampling": sampling,
        "hasVideo": has_video,
    }, ensure_ascii=False).replace("</", "<\\/")
    title = html.escape(f"ABPlayer FieldDebug Report - {meta.get('sessionId', session_dir.name)}")
    return f"""<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>{title}</title>
<style>
  :root {{ --bg:#0d1117; --card:#161b22; --bd:#30363d; --tx:#e6edf3; --sub:#8b949e; --ok:#3fb950; --warn:#d29922; --bad:#f85149; --acc:#58a6ff; }}
  * {{ box-sizing:border-box; }}
  body {{ margin:0; padding:16px; background:var(--bg); color:var(--tx); font:13px/1.5 -apple-system,BlinkMacSystemFont,"Segoe UI",sans-serif; }}
  h1,h2 {{ margin:0 0 10px; font-weight:600; }}
  h1 {{ font-size:18px; }} h2 {{ font-size:14px; color:var(--acc); }}
  .grid {{ display:grid; grid-template-columns:repeat(auto-fit,minmax(160px,1fr)); gap:10px; margin-bottom:14px; }}
  .card {{ background:var(--card); border:1px solid var(--bd); border-radius:8px; padding:12px; margin-bottom:14px; }}
  .kpi .v {{ font-size:20px; font-weight:700; }} .kpi .k {{ color:var(--sub); font-size:12px; }}
  .split {{ display:grid; grid-template-columns:minmax(320px,420px) 1fr; gap:14px; align-items:start; }}
  @media (max-width:980px) {{ .split {{ grid-template-columns:1fr; }} }}
  video {{ width:100%; border-radius:6px; background:#000; display:block; }}
  canvas {{ width:100%; height:220px; display:block; background:#0b0f14; border-radius:6px; cursor:crosshair; }}
  table {{ width:100%; border-collapse:collapse; font-size:12px; }}
  th,td {{ border-bottom:1px solid var(--bd); padding:5px 7px; text-align:left; vertical-align:top; }}
  th {{ color:var(--sub); position:sticky; top:0; background:var(--card); }}
  .scroll {{ max-height:320px; overflow:auto; }}
  .seek {{ color:var(--acc); cursor:pointer; text-decoration:underline; white-space:nowrap; }}
  .bad {{ color:var(--bad); font-weight:600; }} .warn {{ color:var(--warn); font-weight:600; }} .ok {{ color:var(--ok); }}
  .mono {{ font-family:ui-monospace,Consolas,monospace; }}
</style>
</head>
<body>
<h1>{title}</h1>
<div class="grid" id="kpis"></div>
<div class="split">
  <div class="card">
    <h2>同步录屏（点击任意曲线/事件可跳转）</h2>
    <div id="videoWrap"></div>
    <div id="cursorInfo" class="mono" style="margin-top:8px;color:var(--sub);font-size:12px;"></div>
  </div>
  <div class="card">
    <h2>FPS / Stale / App GPU(ms) / GPU% 时间线（点击跳转 MP4）</h2>
    <canvas id="chartFps"></canvas>
    <div style="height:10px"></div>
    <canvas id="chartGpu"></canvas>
  </div>
</div>
<div class="card">
  <h2>按环境 / 播放状态分段统计</h2>
  <div class="scroll"><table id="tblBreakdown"></table></div>
</div>
<div class="card">
  <h2>卡顿片段（Stutter Episodes）</h2>
  <div class="scroll"><table id="tblEpisodes"></table></div>
</div>
<div class="card">
  <h2>事件时间线（环境切换 / 视频状态 / 3D / 头动 / Hitch）</h2>
  <div class="scroll"><table id="tblEvents"></table></div>
</div>
<script>
const D = {payload};
const esc = (v) => String(v == null ? '' : v).replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/"/g,'&quot;').replace(/'/g,'&#39;');
const vidEl = (() => {{
  const wrap = document.getElementById('videoWrap');
  if (!D.hasVideo) {{ wrap.innerHTML = '<div style="color:var(--sub)">无 screen.mp4</div>'; return null; }}
  const v = document.createElement('video');
  v.src = 'screen.mp4'; v.controls = true; v.preload = 'metadata';
  wrap.appendChild(v);
  return v;
}})();

function seekMp4(sec) {{
  if (!vidEl || sec == null || isNaN(sec) || sec < 0) return;
  if (isFinite(vidEl.duration) && vidEl.duration > 0 && sec > vidEl.duration + 0.5) return;
  vidEl.currentTime = Math.max(0, sec);
  vidEl.play().catch(() => {{}});
}}

const S = D.samples || [];
const samp = D.sampling || {{samples:S.length, gaps:0, coveragePct:0}};
const avg = (arr, fn) => arr.length ? arr.reduce((a,x)=>a+fn(x),0)/arr.length : 0;
const kpis = [
  ['版本', `${{D.meta.appVersion || ''}}`],
  ['录屏规格', `${{D.meta.videoResolution || D.meta.videoStatus || '-'}}`],
  ['VrApi 采样 / 覆盖率', `${{S.length}} 样本 (${{samp.coveragePct || 0}}%, 断采 ${{samp.gaps || 0}})`],
  ['平均 / 最低 FPS', S.length ? `${{avg(S,x=>x.fps||0).toFixed(1)}} / ${{Math.min(...S.map(x=>x.fps||0))}}` : '-'],
  ['Stale 总数 / 最大连丢', S.length ? `${{S.reduce((a,x)=>a+(x.stale||0),0)}} / ${{Math.max(...S.map(x=>x.stale_max||0))}}` : '-'],
  ['Tear 总数', S.length ? `${{S.reduce((a,x)=>a+(x.tear||0),0)}}` : '-'],
  ['平均 AppT / GPU%', S.length ? `${{avg(S,x=>x.app_ms||0).toFixed(2)}}ms / ${{(avg(S,x=>x.gpu_pct||0)*100).toFixed(0)}}%` : '-'],
  ['最低可用内存', S.length ? `${{Math.min(...S.map(x=>x.free_mb||9999))}} MB` : '-'],
];
document.getElementById('kpis').innerHTML = kpis.map(([k,v])=>`<div class="card kpi"><div class="k">${{esc(k)}}</div><div class="v">${{esc(v)}}</div></div>`).join('');

function drawChart(canvasId, series, yMax, budgetLine) {{
  const c = document.getElementById(canvasId);
  const dpr = window.devicePixelRatio || 1;
  const W = c.clientWidth || 720, H = c.clientHeight || 220;
  c.width = W * dpr; c.height = H * dpr;
  const ctx = c.getContext('2d'); ctx.scale(dpr, dpr);
  const pad = {{l:42, r:14, t:18, b:24}};
  const pw = W - pad.l - pad.r, ph = H - pad.t - pad.b;
  ctx.fillStyle = '#0b0f14'; ctx.fillRect(0,0,W,H);
  if (!S.length) {{ ctx.fillStyle='#8b949e'; ctx.fillText('No VrApi samples', 20, 40); return; }}
  const tMin = S[0].rel_s, tMax = Math.max(tMin + 1, S[S.length-1].rel_s);
  const xOf = t => pad.l + ((t - tMin) / (tMax - tMin)) * pw;
  const yOf = v => pad.t + ph - Math.max(0, Math.min(1, v / yMax)) * ph;

  ctx.strokeStyle = '#21262d'; ctx.lineWidth = 1;
  for (let i=0;i<=4;i++) {{
    const y = pad.t + (ph*i/4);
    ctx.beginPath(); ctx.moveTo(pad.l, y); ctx.lineTo(W-pad.r, y); ctx.stroke();
    ctx.fillStyle = '#8b949e'; ctx.font = '11px monospace';
    ctx.fillText((yMax*(1-i/4)).toFixed(0), 4, y+4);
  }}
  if (budgetLine != null) {{
    const yb = yOf(budgetLine);
    ctx.strokeStyle = '#d29922aa'; ctx.setLineDash([4,4]);
    ctx.beginPath(); ctx.moveTo(pad.l, yb); ctx.lineTo(W-pad.r, yb); ctx.stroke();
    ctx.setLineDash([]);
  }}
  for (const ev of D.events) {{
    if (ev.kind === 'env_state' || ev.kind === 'video_state') {{
      const xe = xOf(ev.t);
      ctx.strokeStyle = ev.kind === 'env_state' ? '#a371f744' : '#58a6ff44';
      ctx.beginPath(); ctx.moveTo(xe, pad.t); ctx.lineTo(xe, H-pad.b); ctx.stroke();
    }}
  }}
  series.forEach((sr, idx) => {{
    ctx.strokeStyle = sr.color; ctx.lineWidth = 1.8;
    ctx.beginPath();
    S.forEach((s, i) => {{
      const x = xOf(s.rel_s), y = yOf(sr.fn(s));
      if (i===0) ctx.moveTo(x,y); else ctx.lineTo(x,y);
    }});
    ctx.stroke();
    ctx.fillStyle = sr.color; ctx.font = '11px sans-serif';
    ctx.fillText(sr.name, pad.l + idx*125, 13);
  }});
  c.onclick = (e) => {{
    const r = c.getBoundingClientRect();
    const frac = Math.max(0, Math.min(1, (e.clientX - r.left - pad.l) / pw));
    const t = tMin + frac * (tMax - tMin);
    let best = S[0], bd = 1e9;
    for (const s of S) {{ const d = Math.abs(s.rel_s - t); if (d < bd) {{ bd = d; best = s; }} }}
    const mp4Label = best.mp4_s != null ? '+' + best.mp4_s + 's' : (best.mp4_state === 'before' ? '录屏开始前' : best.mp4_state === 'after' ? '录屏结束后' : '-');
    document.getElementById('cursorInfo').textContent =
      `t=+${{best.rel_s}}s (MP4 ${{mp4Label}}) | FPS=${{best.fps}}/${{best.target_fps}} Stale=${{best.stale}}(max ${{best.stale_max||0}}) App=${{best.app_ms}}ms GPU=${{Math.round((best.gpu_pct||0)*100)}}%@${{best.gpu_mhz}}MHz Fov=${{best.fov}} LCnt=${{best.lcnt}} Pre=${{best.preempt}}`;
    if (best.mp4_s != null) seekMp4(best.mp4_s);
  }};
}}

drawChart('chartFps', [
  {{name:'FPS', color:'#3fb950', fn:s=>s.fps||0}},
  {{name:'Stale/s', color:'#f85149', fn:s=>s.stale||0}},
], 100, 90);
drawChart('chartGpu', [
  {{name:'AppT (ms x5)', color:'#58a6ff', fn:s=>(s.app_ms||0)*5}},
  {{name:'GPU %', color:'#d29922', fn:s=>(s.gpu_pct||0)*100}},
  {{name:'CPU %', color:'#a371f7', fn:s=>(s.cpu_pct||0)*100}},
], 100, 55.55);

const fmtSeek = (mp4s, state) => {{
  if (!D.hasVideo) return '-';
  if (mp4s != null && mp4s >= 0) return `<span class="seek mono" onclick="seekMp4(${{mp4s}})">MP4 +${{mp4s.toFixed(1)}}s</span>`;
  if (state === 'before') return '<span style="color:var(--sub)">录屏开始前</span>';
  if (state === 'after') return '<span style="color:var(--sub)">录屏结束后</span>';
  return '-';
}};

document.getElementById('tblBreakdown').innerHTML =
  '<tr><th>场景 | 视频</th><th>样本数</th><th>Avg FPS</th><th>Min FPS</th><th>Stale/s</th><th>Max连丢</th><th>Tear</th><th>Avg AppT</th><th>GPU% @ MHz</th><th>CPU%</th><th>Preempt</th></tr>' +
  (D.breakdown||[]).map(r => `<tr>
    <td class="mono">${{esc(r.segment)}}</td><td>${{esc(r.seconds)}}</td>
    <td class="${{r.avg_fps<85?'bad':r.avg_fps<88.5?'warn':'ok'}}">${{esc(r.avg_fps)}}</td>
    <td>${{esc(r.min_fps)}}</td><td>${{esc(r.stale_per_s)}}</td><td>${{esc(r.stale_max)}}</td><td>${{esc(r.tear_sum)}}</td>
    <td>${{esc(r.avg_app_ms)}} ms</td><td>${{esc(r.avg_gpu_pct)}}% @ ${{esc(r.avg_gpu_mhz)}}</td><td>${{esc(r.avg_cpu_pct)}}%</td><td>${{esc(r.avg_preempt)}}</td>
  </tr>`).join('');

document.getElementById('tblEpisodes').innerHTML =
  '<tr><th>时间段</th><th>录屏定位</th><th>跨度/样本</th><th>Min FPS</th><th>Stale总/连丢</th><th>Tear</th><th>Max AppT</th><th>Max GPU%</th><th>Max CPU%</th></tr>' +
  (D.episodes||[]).map(ep => `<tr>
    <td class="mono">+${{esc(ep.start_s)}}s .. +${{esc(ep.end_s)}}s</td><td>${{fmtSeek(ep.mp4_s, ep.mp4_state)}}</td><td>${{esc(ep.duration_s)}}s (${{esc(ep.samples || 0)}})</td>
    <td class="bad">${{esc(ep.min_fps)}}</td><td>${{esc(ep.stale_sum)}} / ${{esc(ep.stale_max)}}</td><td>${{esc(ep.tear_sum)}}</td>
    <td>${{esc(ep.max_app_ms)}} ms</td><td>${{esc(ep.max_gpu_pct)}}%</td><td>${{esc(ep.max_cpu_pct)}}%</td>
  </tr>`).join('');

document.getElementById('tblEvents').innerHTML =
  '<tr><th>t</th><th>录屏定位</th><th>时钟</th><th>类型</th><th>详情</th></tr>' +
  (D.events||[]).map(ev => `<tr>
    <td class="mono">+${{esc(ev.t)}}s</td><td>${{fmtSeek(ev.mp4_s, ev.mp4_state)}}</td><td class="mono">${{esc(ev.ts)}}</td>
    <td class="mono">${{esc(ev.kind)}}</td><td class="mono">${{esc(ev.summary)}}</td>
  </tr>`).join('');
</script>
</body>
</html>
"""


def build_report(session_dir: Path) -> dict[str, Any]:
    meta = load_json(session_dir / "meta.json")
    ev_start, ev_vid_start, ev_vid_end = recover_anchors_from_events(session_dir)
    start_epoch = _as_float(meta.get("startedEpoch"), 0.0) or ev_start
    video_start_epoch = _as_float(meta.get("videoStartedEpoch"), 0.0) or ev_vid_start
    video_end_epoch = ev_vid_end or _as_float(meta.get("endedEpoch"), 0.0)

    samples = parse_vrapi_log(session_dir, start_epoch, video_start_epoch, video_end_epoch)
    if start_epoch <= 0 and samples:
        start_epoch = samples[0]["epoch"]
    events = parse_events(session_dir, start_epoch, video_start_epoch, video_end_epoch)
    events.extend(parse_native_events(session_dir, start_epoch, video_start_epoch, video_end_epoch))
    events.sort(key=lambda e: (e["epoch"] or 0.0, e["t"]))

    if samples:
        (session_dir / "vrapi.jsonl").write_text(
            "\n".join(json.dumps(s, ensure_ascii=False) for s in samples) + "\n",
            encoding="utf-8",
        )

    episodes = detect_stutter_episodes(samples)
    breakdown = compute_env_breakdown(samples, events)
    sampling = compute_sampling_stats(samples, meta)
    html_text = render_html(session_dir, meta, samples, events, episodes, breakdown, sampling)
    report_path = session_dir / "report.html"
    report_path.write_text(html_text, encoding="utf-8")

    summary = {
        "sessionDir": str(session_dir.resolve()),
        "reportPath": str(report_path.resolve()),
        "vrapiSamples": len(samples),
        "sampling": sampling,
        "eventsCount": len(events),
        "episodesCount": len(episodes),
        "breakdown": breakdown,
        "episodes": episodes,
    }
    (session_dir / "report_summary.json").write_text(
        json.dumps(summary, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )
    return summary


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("session_dir", type=Path, help="Pulled FieldDebug session directory")
    args = parser.parse_args()
    summary = build_report(args.session_dir)
    print(f"Generated FieldDebug report -> {summary['reportPath']} (vrapi={summary['vrapiSamples']}s, events={summary['eventsCount']}, episodes={summary['episodesCount']})")
    for row in summary["breakdown"]:
        print(
            f"  {row['segment']:28s} {row['seconds']:3d}s | FPS {row['avg_fps']:4.1f} (min {row['min_fps']:2d}) | "
            f"Stale {row['stale_per_s']:4.1f}/s (max {row['stale_max']:2d}) | App {row['avg_app_ms']:5.2f}ms | "
            f"GPU {row['avg_gpu_pct']:4.1f}%@{row['avg_gpu_mhz']} | CPU {row['avg_cpu_pct']:4.1f}%"
        )
    return 0


if __name__ == "__main__":
    sys.exit(main())
