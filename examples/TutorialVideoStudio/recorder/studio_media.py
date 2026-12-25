"""
Shared deterministic media engine for TutorialVideoStudio (used by both MAF .NET and LangGraph Python):
  • render-voiceover : Foundry, local speech, or a timed silent track -> .m4a + ffprobe duration
  • record-diagram   : Playwright headless Chrome 1280x720 recording of animated HTML5/SVG + muxed voiceover -> .mp4
  • record-screen    : Playwright headless Chrome 1280x720 live walkthrough of app_url + muxed voiceover -> .mp4
  • inspect-clips    : ffprobe + mid-frame visual check for VideoQAAgent
  • assemble-final   : ffmpeg concat of all scene_*.mp4 into final QuickTime/web-compatible H.264/AAC MP4
"""
from __future__ import annotations

import argparse
import hashlib
from html.parser import HTMLParser
from http.client import IncompleteRead
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.parse import urljoin, urlparse
from urllib.request import Request, urlopen


def _scene_sort_key(path: Path) -> tuple[int, str]:
    m = re.search(r"(\d+)", path.stem)
    return (int(m.group(1)) if m else 9999, path.stem)


class _PageExtractor(HTMLParser):
    def __init__(self, base_url: str):
        super().__init__()
        self.base_url = base_url
        self._skip_depth = 0
        self.text_chunks: list[str] = []
        self.links: list[tuple[str, str]] = []
        self._cur_href: str | None = None
        self._cur_link_text: list[str] = []

    def handle_starttag(self, tag: str, attrs: list[tuple[str, str | None]]) -> None:
        t = tag.lower()
        if t in ("script", "style", "noscript", "svg"):
            self._skip_depth += 1
        elif t == "a" and self._skip_depth == 0:
            href = dict(attrs).get("href")
            if href and not href.startswith(("#", "mailto:", "javascript:")):
                self._cur_href = urljoin(self.base_url, href)
                self._cur_link_text = []

    def handle_endtag(self, tag: str) -> None:
        t = tag.lower()
        if t in ("script", "style", "noscript", "svg") and self._skip_depth > 0:
            self._skip_depth -= 1
        elif t == "a" and self._cur_href is not None:
            label = " ".join("".join(self._cur_link_text).split())
            self.links.append((self._cur_href, label or self._cur_href))
            self._cur_href = None
            self._cur_link_text = []
        elif t in ("p", "h1", "h2", "h3", "h4", "li", "pre", "tr", "div", "section"):
            self.text_chunks.append("\n")

    def handle_data(self, data: str) -> None:
        if self._skip_depth > 0:
            return
        if self._cur_href is not None:
            self._cur_link_text.append(data)
        self.text_chunks.append(data)


def _read_page(url: str) -> tuple[str, str, str]:
    req = Request(url, headers={"User-Agent": "AutoOrg-TutorialVideoStudio/0.2"})
    with urlopen(req, timeout=20) as resp:
        ctype = (resp.headers.get("Content-Type") or "").lower()
        raw = resp.read(300_000).decode("utf-8", errors="replace")
        return resp.geturl(), ctype, raw


def _page_error(url: str, exc: URLError | TimeoutError | IncompleteRead) -> str:
    error = {"url": url, "message": str(exc)}
    if isinstance(exc, HTTPError):
        exc.close()
        return json.dumps({"error": "HTTP_ERROR", "status": exc.code, **error})
    return json.dumps({"error": "NETWORK_ERROR", **error})


def fetch_page(url: str) -> str:
    url = url.strip()
    if urlparse(url).scheme not in ("http", "https"):
        return f"UNSUPPORTED_URL_SCHEME: {url} (only http/https supported)"
    try:
        final_url, ctype, raw = _read_page(url)
    except (URLError, TimeoutError, IncompleteRead) as exc:
        return _page_error(url, exc)
    if "html" in ctype or "<html" in raw[:500].lower():
        ext = _PageExtractor(final_url)
        ext.feed(raw)
        lines = [" ".join(ln.split()) for ln in "".join(ext.text_chunks).splitlines()]
        clean = "\n".join(ln for ln in lines if ln)
        return clean[:16000]
    return raw[:16000]


def list_links(url: str) -> str:
    url = url.strip()
    if urlparse(url).scheme not in ("http", "https"):
        return "[]"
    try:
        final_url, _, raw = _read_page(url)
    except (URLError, TimeoutError, IncompleteRead) as exc:
        return _page_error(url, exc)
    parsed = urlparse(final_url)
    ext = _PageExtractor(final_url)
    ext.feed(raw)
    seen: set[str] = set()
    adjacent = []
    for href, label in ext.links:
        hp = urlparse(href)
        if hp.scheme not in ("http", "https"):
            continue
        clean_url = f"{hp.scheme}://{hp.netloc}{hp.path}"
        if clean_url in seen or clean_url.rstrip("/") == f"{parsed.scheme}://{parsed.netloc}{parsed.path}".rstrip("/"):
            continue
        if hp.netloc == parsed.netloc:
            seen.add(clean_url)
            adjacent.append({"url": clean_url, "label": label[:80]})
    return json.dumps(adjacent[:25], indent=2)


def _run(cmd: list[str], timeout: int = 120) -> tuple[int, str, str]:
    p = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout)
    return p.returncode, p.stdout.strip(), p.stderr.strip()


def _ffprobe_duration(path: Path) -> float:
    rc, out, _ = _run([
        "ffprobe", "-v", "error", "-show_entries", "format=duration",
        "-of", "default=noprint_wrappers=1:nokey=1", str(path),
    ])
    if rc != 0 or not out:
        return 0.0
    return round(float(out), 2)


def _load_tts_config() -> dict:
    cfg = {
        "backend": "macos_say",
        "endpoint": "",
        "deployment": "gpt-4o-mini-tts",
        "voice": "nova",
        "instructions": "Clear, warm, energetic developer-advocate tutorial narration.",
    }
    bindings = Path(__file__).resolve().parents[1] / "bindings" / "aorg.dev.toml"
    if bindings.exists():
        import tomllib
        dotenv: dict[str, str] = {}
        cur = bindings.parent
        while True:
            cand = cur / ".env"
            if cand.is_file():
                for raw in cand.read_text(encoding="utf-8").splitlines():
                    ln = raw.strip()
                    if not ln or ln.startswith("#") or "=" not in ln:
                        continue
                    if ln.startswith("export "):
                        ln = ln[7:].strip()
                    ek, ev = ln.split("=", 1)
                    ev = ev.strip()
                    if len(ev) >= 2 and ((ev[0] == '"' and ev[-1] == '"') or (ev[0] == "'" and ev[-1] == "'")):
                        ev = ev[1:-1]
                    dotenv[ek.strip()] = ev
                break
            if (cur / ".git").exists() or cur.parent == cur:
                break
            cur = cur.parent
        data = tomllib.loads(bindings.read_text(encoding="utf-8"))
        for k, v in (data.get("tts") or {}).items():
            if isinstance(v, str) and "${" in v:
                v = re.sub(r"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", lambda m: os.environ.get(m.group(1)) or dotenv.get(m.group(1), ""), v)
            cfg[k] = v
    if os.environ.get("TTS_BACKEND"):
        cfg["backend"] = os.environ["TTS_BACKEND"]
    if os.environ.get("FOUNDRY_TTS_ENDPOINT"):
        cfg["endpoint"] = os.environ["FOUNDRY_TTS_ENDPOINT"]
    if os.environ.get("FOUNDRY_TTS_DEPLOYMENT"):
        cfg["deployment"] = os.environ["FOUNDRY_TTS_DEPLOYMENT"]
    if os.environ.get("FOUNDRY_TTS_VOICE"):
        cfg["voice"] = os.environ["FOUNDRY_TTS_VOICE"]
    return cfg


def render_voiceover(
    work_dir: Path, scene_id: str, text: str, *,
    backend_override: str | None = None, voice_override: str | None = None,
) -> dict:
    audio_dir = work_dir / "audio"
    audio_dir.mkdir(parents=True, exist_ok=True)
    out_m4a = audio_dir / f"{scene_id}.m4a"

    tts = _load_tts_config()
    backend = str(backend_override or tts["backend"]).strip().lower()
    endpoint = str(tts.get("endpoint", "")).strip()
    voice = voice_override or str(tts.get("voice", "nova"))
    say_voice = (voice_override if backend == "macos_say" else None) or os.environ.get("MACOS_SAY_VOICE", "Samantha")
    if backend not in ("foundry", "macos_say", "silence"):
        raise ValueError(f"Unsupported TTS backend: {backend!r}")
    if backend == "macos_say" or (backend == "foundry" and not endpoint):
        backend = "macos_say" if shutil.which("say") else "espeak_ng" if shutil.which("espeak-ng") else "silence"

    with tempfile.TemporaryDirectory() as temp_dir:
        if backend == "silence":
            voice = ""
            duration = max(1.0, len(text.split()) / 2.5)
            inputs = ["-f", "lavfi", "-i", "anullsrc=channel_layout=stereo:sample_rate=44100", "-t", f"{duration:.2f}"]
        else:
            scratch = Path(temp_dir)
            if backend == "foundry":
                from azure.identity import DefaultAzureCredential, get_bearer_token_provider
                from openai import OpenAI
                tp = get_bearer_token_provider(DefaultAzureCredential(), "https://cognitiveservices.azure.com/.default")
                client = OpenAI(base_url=f"{endpoint.rstrip('/')}/openai/v1/", api_key=tp)
                audio = scratch / "voice.mp3"
                kwargs = {
                    "model": str(tts.get("deployment", "gpt-4o-mini-tts")),
                    "voice": voice,
                    "input": text,
                    "response_format": "mp3",
                }
                if tts.get("instructions"):
                    kwargs["instructions"] = str(tts["instructions"])
                audio.write_bytes(client.audio.speech.create(**kwargs).read())
            else:
                narration = scratch / "narration.txt"
                narration.write_text(text, encoding="utf-8")
                if backend == "macos_say":
                    audio = scratch / "voice.aiff"
                    voice = say_voice
                    rate = os.environ.get("MACOS_SAY_RATE", "182")
                    cmd = ["say", "-v", voice, "-r", rate, "-o", str(audio), "-f", str(narration)]
                else:
                    audio = scratch / "voice.wav"
                    voice = "en"
                    cmd = ["espeak-ng", "-v", voice, "-w", str(audio), "-f", str(narration)]
                rc, _, err = _run(cmd)
                if rc != 0:
                    raise RuntimeError(f"{backend} failed: {err}")
            inputs = ["-i", str(audio)]
        rc, _, err = _run(["ffmpeg", "-y", *inputs, "-c:a", "aac", "-ar", "44100", "-ac", "2", "-b:a", "128k", str(out_m4a)])
        if rc != 0:
            raise RuntimeError(f"ffmpeg audio render failed ({backend}): {err}")

    dur = _ffprobe_duration(out_m4a)
    return {"scene_id": scene_id, "audio_path": str(out_m4a), "duration_sec": dur, "backend": backend, "voice": voice}


def _inject_caption_overlay_js(caption: str) -> str:
    safe_cap = json.dumps(caption or "")
    return f"""
    (() => {{
      const txt = {safe_cap};
      if (!txt) return;
      const old = document.getElementById('aorg-studio-caption');
      if (old) old.remove();
      const bar = document.createElement('div');
      bar.id = 'aorg-studio-caption';
      bar.textContent = txt;
      Object.assign(bar.style, {{
        position: 'fixed', left: '50%', bottom: '20px', transform: 'translateX(-50%)',
        background: 'rgba(9, 14, 26, 0.88)', color: '#f8fafc', padding: '10px 22px',
        borderRadius: '999px', border: '1px solid rgba(56, 189, 248, 0.55)',
        fontFamily: '-apple-system, BlinkMacSystemFont, Inter, sans-serif',
        fontSize: '18px', fontWeight: '600', zIndex: '999999',
        boxShadow: '0 8px 30px rgba(0,0,0,0.55)', maxWidth: '88%', textAlign: 'center',
        pointerEvents: 'none'
      }});
      document.body.appendChild(bar);
    }})();
    """


def _mux_video_and_audio(webm_path: Path, audio_path: Path | None, out_mp4: Path, target_sec: float) -> dict:
    out_mp4.parent.mkdir(parents=True, exist_ok=True)
    dur = max(3.5, target_sec + 0.4)
    if audio_path and audio_path.exists():
        audio_dur = _ffprobe_duration(audio_path)
        dur = max(dur, audio_dur + 0.5)
        cmd = [
            "ffmpeg", "-y",
            "-i", str(webm_path),
            "-i", str(audio_path),
            "-filter_complex",
            f"[0:v]scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:(ow-iw)/2:(oh-ih)/2:color=#0b101d,fps=30,format=yuv420p,tpad=stop_mode=clone:stop_duration=3[v];"
            f"[1:a]apad=pad_dur=0.6[a]",
            "-map", "[v]", "-map", "[a]",
            "-t", f"{dur:.2f}",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-ar", "44100", "-ac", "2", "-b:a", "128k",
            "-movflags", "+faststart",
            str(out_mp4),
        ]
    else:
        cmd = [
            "ffmpeg", "-y", "-i", str(webm_path),
            "-f", "lavfi", "-i", "anullsrc=channel_layout=stereo:sample_rate=44100",
            "-vf", "scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:(ow-iw)/2:(oh-ih)/2:color=#0b101d,fps=30,format=yuv420p",
            "-t", f"{dur:.2f}",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-ar", "44100", "-ac", "2", "-b:a", "128k",
            "-movflags", "+faststart",
            str(out_mp4),
        ]
    rc, _, err = _run(cmd, timeout=180)
    if rc != 0:
        raise RuntimeError(f"ffmpeg mux failed for {out_mp4.name}: {err[-600:]}")
    return {"clip_path": str(out_mp4), "duration_sec": _ffprobe_duration(out_mp4), "bytes": out_mp4.stat().st_size}


def record_animated_diagram(work_dir: Path, scene_id: str, html_content: str, duration_sec: float, caption: str) -> dict:
    from playwright.sync_api import sync_playwright

    html_dir = work_dir / "html"
    clips_dir = work_dir / "clips"
    html_dir.mkdir(parents=True, exist_ok=True)
    clips_dir.mkdir(parents=True, exist_ok=True)
    html_file = html_dir / f"{scene_id}.html"
    html_file.write_text(html_content, encoding="utf-8")

    rec_tmp = Path(tempfile.mkdtemp(prefix=f"aorg-diag-{scene_id}-"))
    try:
        with sync_playwright() as p:
            browser = p.chromium.launch(channel="chrome", headless=True)
            ctx = browser.new_context(viewport={"width": 1280, "height": 720}, record_video_dir=str(rec_tmp), record_video_size={"width": 1280, "height": 720})
            page = ctx.new_page()
            page.goto(html_file.resolve().as_uri(), wait_until="load")
            page.evaluate(_inject_caption_overlay_js(caption))
            wait_ms = int(max(4.0, duration_sec + 0.8) * 1000)
            page.wait_for_timeout(wait_ms)
            video_path = Path(page.video.path())
            ctx.close()
            browser.close()

        audio_path = work_dir / "audio" / f"{scene_id}.m4a"
        out_mp4 = clips_dir / f"{scene_id}.mp4"
        res = _mux_video_and_audio(video_path, audio_path if audio_path.exists() else None, out_mp4, duration_sec)
        res["scene_id"] = scene_id
        res["kind"] = "diagram"
        return res
    finally:
        shutil.rmtree(rec_tmp, ignore_errors=True)


def record_screen_demo(work_dir: Path, scene_id: str, app_url: str, actions_json: str, duration_sec: float, caption: str) -> dict:
    from playwright.sync_api import sync_playwright

    clips_dir = work_dir / "clips"
    clips_dir.mkdir(parents=True, exist_ok=True)
    try:
        actions = json.loads(actions_json) if actions_json.strip() else []
    except json.JSONDecodeError:
        actions = []

    rec_tmp = Path(tempfile.mkdtemp(prefix=f"aorg-scr-{scene_id}-"))
    frames_dir = work_dir / "frames"
    frames_dir.mkdir(parents=True, exist_ok=True)
    executed = 0
    action_errors: list[str] = []
    try:
        with sync_playwright() as p:
            browser = p.chromium.launch(channel="chrome", headless=True)
            ctx = browser.new_context(viewport={"width": 1280, "height": 720}, record_video_dir=str(rec_tmp), record_video_size={"width": 1280, "height": 720})
            page = ctx.new_page()
            t0 = time.monotonic()
            # Use `domcontentloaded` (NEVER `networkidle`) so SSE/WebSocket apps like `aorg viz` never time out!
            page.goto(app_url, wait_until="domcontentloaded", timeout=20000)
            page.wait_for_timeout(1000)
            page.evaluate(_inject_caption_overlay_js(caption))
            page.wait_for_timeout(500)

            for idx, act in enumerate(actions):
                if not isinstance(act, dict):
                    continue
                kind = str(act.get("action", "")).lower()
                sel = str(act.get("selector", ""))
                try:
                    if kind == "wait":
                        page.wait_for_timeout(min(8000, max(100, int(act.get("ms", 1000)))))
                    elif kind == "click" and sel:
                        page.locator(sel).first.click(timeout=6000)
                        executed += 1
                    elif kind == "click_text" and act.get("text"):
                        page.get_by_text(str(act["text"]), exact=False).first.click(timeout=6000)
                        executed += 1
                    elif kind in ("fill", "type") and sel:
                        page.locator(sel).first.fill(str(act.get("value", "")), timeout=6000)
                        executed += 1
                    elif kind == "press" and sel:
                        page.locator(sel).first.press(str(act.get("key", "Enter")), timeout=6000)
                        executed += 1
                    elif kind == "highlight" and sel:
                        page.locator(sel).first.evaluate("el => { el.scrollIntoView({block:'center',behavior:'smooth'}); el.style.outline = '3px solid #38bdf8'; el.style.outlineOffset = '3px'; }")
                        executed += 1
                    elif kind == "scroll":
                        page.mouse.wheel(0, int(act.get("dy", 250)))
                        executed += 1
                    elif kind == "screenshot":
                        sname = str(act.get("name") or f"{scene_id}_step_{idx + 1}")
                        safe_s = "".join(c if (c.isalnum() or c in "-_") else "_" for c in sname)
                        page.screenshot(path=str(frames_dir / f"{safe_s}.png"))
                        executed += 1
                except Exception as exc:
                    action_errors.append(f"action[{idx}] {kind}({sel or act.get('text','')}): {str(exc).splitlines()[0]}")

            # Always capture a crisp PNG frame of the recorded screen demo for inspection
            try:
                page.screenshot(path=str(frames_dir / f"{scene_id}_demo.png"))
            except Exception:
                pass

            elapsed = time.monotonic() - t0
            remaining = max(1.0, (duration_sec + 0.8) - elapsed)
            page.wait_for_timeout(int(remaining * 1000))
            video_path = Path(page.video.path())
            ctx.close()
            browser.close()

        audio_path = work_dir / "audio" / f"{scene_id}.m4a"
        out_mp4 = clips_dir / f"{scene_id}.mp4"
        res = _mux_video_and_audio(video_path, audio_path if audio_path.exists() else None, out_mp4, duration_sec)
        res["scene_id"] = scene_id
        res["kind"] = "screen_demo"
        res["actions_executed"] = executed
        if action_errors:
            res["action_errors"] = action_errors
        return res
    finally:
        shutil.rmtree(rec_tmp, ignore_errors=True)


def inspect_clips(work_dir: Path) -> dict:
    clips_dir = work_dir / "clips"
    frames_dir = work_dir / "frames"
    frames_dir.mkdir(parents=True, exist_ok=True)
    clips = sorted(clips_dir.glob("scene_*.mp4"), key=_scene_sort_key) if clips_dir.exists() else []
    report = []
    for c in clips:
        rc, out, _ = _run([
            "ffprobe", "-v", "error", "-show_streams", "-show_format", "-of", "json", str(c),
        ])
        info = json.loads(out) if rc == 0 and out else {}
        streams = info.get("streams", [])
        v_stream = next((s for s in streams if s.get("codec_type") == "video"), None)
        a_stream = next((s for s in streams if s.get("codec_type") == "audio"), None)
        dur = round(float(info.get("format", {}).get("duration", 0.0)), 2)

        # Extract mid-point PNG frame to verify visual content is non-blank!
        mid = max(0.5, dur / 2.0)
        png_path = frames_dir / f"{c.stem}_mid.png"
        _run(["ffmpeg", "-y", "-ss", f"{mid:.2f}", "-i", str(c), "-frames:v", "1", str(png_path)])
        png_bytes = png_path.stat().st_size if png_path.exists() else 0

        report.append({
            "scene_id": c.stem,
            "duration_sec": dur,
            "has_video": v_stream is not None,
            "resolution": f"{v_stream.get('width')}x{v_stream.get('height')}" if v_stream else "none",
            "has_audio": a_stream is not None,
            "mid_frame_png_bytes": png_bytes,
            "visual_non_blank": png_bytes > 8000,
        })
    return {"clip_count": len(report), "clips": report}


def compute_assets_hash(work_dir: Path) -> str:
    h = hashlib.sha256()
    for sub in ["research.md", "storyboard.json", "script.json"]:
        p = work_dir / sub
        if p.exists():
            h.update(sub.encode("utf-8"))
            h.update(p.read_bytes())
    clips_dir = work_dir / "clips"
    if clips_dir.exists():
        for c in sorted(clips_dir.glob("scene_*.mp4"), key=_scene_sort_key):
            h.update(c.name.encode("utf-8"))
            h.update(c.read_bytes())
    return h.hexdigest()[:12]


def compute_script_hash(work_dir: Path) -> str:
    script_path = work_dir / "script.json"
    if not script_path.exists():
        raise FileNotFoundError(f"Script not found: {script_path}")
    h = hashlib.sha256()
    h.update(b"script.json")
    h.update(script_path.read_bytes())
    return h.hexdigest()[:12]


def assemble_final_mp4(work_dir: Path, out_mp4: Path) -> dict:
    clips_dir = work_dir / "clips"
    clips = sorted(clips_dir.glob("scene_*.mp4"), key=_scene_sort_key)
    if not clips:
        raise RuntimeError("No rendered scene_*.mp4 clips found to assemble.")
    out_mp4.parent.mkdir(parents=True, exist_ok=True)

    inputs: list[str] = []
    f_parts: list[str] = []
    for idx, c in enumerate(clips):
        inputs.extend(["-i", str(c)])
        f_parts.append(f"[{idx}:v:0][{idx}:a:0]")
    filter_str = "".join(f_parts) + f"concat=n={len(clips)}:v=1:a=1[outv][outa]"

    cmd = [
        "ffmpeg", "-y", *inputs,
        "-filter_complex", filter_str,
        "-map", "[outv]", "-map", "[outa]",
        "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p",
        "-c:a", "aac", "-ar", "44100", "-ac", "2", "-b:a", "128k",
        "-movflags", "+faststart",
        str(out_mp4),
    ]
    rc, _, err = _run(cmd, timeout=240)
    if rc != 0:
        raise RuntimeError(f"ffmpeg concat failed: {err[-600:]}")
    return {
        "output_mp4": str(out_mp4),
        "scene_count": len(clips),
        "total_duration_sec": _ffprobe_duration(out_mp4),
        "bytes": out_mp4.stat().st_size,
    }


def main() -> None:
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="cmd", required=True)

    p_vo = sub.add_parser("render-voiceover")
    p_vo.add_argument("--work-dir", required=True)
    p_vo.add_argument("--scene-id", required=True)
    p_vo.add_argument("--text-file", required=True)
    p_vo.add_argument("--tts-backend")
    p_vo.add_argument("--tts-voice")

    p_dg = sub.add_parser("record-diagram")
    p_dg.add_argument("--work-dir", required=True)
    p_dg.add_argument("--scene-id", required=True)
    p_dg.add_argument("--html-file", required=True)
    p_dg.add_argument("--duration", type=float, required=True)
    p_dg.add_argument("--caption", default="")

    p_sc = sub.add_parser("record-screen")
    p_sc.add_argument("--work-dir", required=True)
    p_sc.add_argument("--scene-id", required=True)
    p_sc.add_argument("--app-url", required=True)
    p_sc.add_argument("--actions-file", required=True)
    p_sc.add_argument("--duration", type=float, required=True)
    p_sc.add_argument("--caption", default="")

    p_mx = sub.add_parser("mux-clip")
    p_mx.add_argument("--work-dir", required=True)
    p_mx.add_argument("--scene-id", required=True)
    p_mx.add_argument("--video-path", required=True)
    p_mx.add_argument("--duration", type=float, required=True)

    p_in = sub.add_parser("inspect-clips")
    p_in.add_argument("--work-dir", required=True)

    p_ha = sub.add_parser("compute-hash")
    p_ha.add_argument("--work-dir", required=True)

    p_sh = sub.add_parser("compute-script-hash")
    p_sh.add_argument("--work-dir", required=True)

    p_as = sub.add_parser("assemble-final")
    p_as.add_argument("--work-dir", required=True)
    p_as.add_argument("--out-mp4", required=True)

    p_fp = sub.add_parser("fetch-page")
    p_fp.add_argument("--url", required=True)

    p_ll = sub.add_parser("list-links")
    p_ll.add_argument("--url", required=True)

    args = parser.parse_args()
    if args.cmd == "fetch-page":
        print(fetch_page(args.url))
        return
    if args.cmd == "list-links":
        print(list_links(args.url))
        return

    wdir = Path(args.work_dir)
    if args.cmd == "render-voiceover":
        res = render_voiceover(
            wdir, args.scene_id, Path(args.text_file).read_text(encoding="utf-8"),
            backend_override=args.tts_backend, voice_override=args.tts_voice,
        )
    elif args.cmd == "record-diagram":
        res = record_animated_diagram(wdir, args.scene_id, Path(args.html_file).read_text(encoding="utf-8"), args.duration, args.caption)
    elif args.cmd == "record-screen":
        res = record_screen_demo(wdir, args.scene_id, args.app_url, Path(args.actions_file).read_text(encoding="utf-8"), args.duration, args.caption)
    elif args.cmd == "mux-clip":
        vp = Path(args.video_path)
        if not vp.is_absolute():
            cand = (wdir / vp) if (wdir / vp).exists() else (wdir.parent / vp)
            vp = cand.resolve()
        if not vp.exists():
            raise FileNotFoundError(f"Recorded video file not found: {vp}")
        audio_p = wdir / "audio" / f"{args.scene_id}.m4a"
        out_mp4 = wdir / "clips" / f"{args.scene_id}.mp4"
        out_mp4.parent.mkdir(parents=True, exist_ok=True)
        res = _mux_video_and_audio(vp, audio_p if audio_p.exists() else None, out_mp4, args.duration)
        res["scene_id"] = args.scene_id
        res["kind"] = "screen_demo"
    elif args.cmd == "inspect-clips":
        res = inspect_clips(wdir)
    elif args.cmd == "compute-hash":
        res = {"assets_hash": compute_assets_hash(wdir)}
    elif args.cmd == "compute-script-hash":
        res = {"script_hash": compute_script_hash(wdir)}
    elif args.cmd == "assemble-final":
        res = assemble_final_mp4(wdir, Path(args.out_mp4))
    else:
        raise ValueError(args.cmd)
    print(json.dumps(res))


if __name__ == "__main__":
    main()
