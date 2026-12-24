"""Check 5: download recordings with TwitchDownloader strictly inside the frames of
docs/stage01/05_video.md. Everything goes to the data folder; names come from labels.json.

  python run.py info  К1-З1                     frames verdict only (4 requests of the tool)
  python run.py tdtg  К1-З4                     the ONE own playlist request allowed by the user
  python run.py video К1-З1                     whole recording
  python run.py video К1-З1 -b 01:00:00 -e 01:10:00 --tag cut1    a piece by time
"""
import argparse
import json
import shutil
import subprocess
import sys
import time
import urllib.request
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import frames  # noqa: E402
from common.paths import DATA, TOOLS, labels  # noqa: E402
from common.twitch_turn import twitch_turn  # noqa: E402

CLI = TOOLS / "TwitchDownloaderCLI-1db4f1b" / "TwitchDownloaderCLI.exe"
OUT = DATA / "check05"
KEEP_FREE = 20 * 2**30  # bytes that must stay free after a download
INFO_TIMEOUT = 120  # seconds
VIDEO_TIMEOUT = 6 * 3600  # a hang is a failure: stop and report
TDTG_MARK = OUT / "own_playlist_request.json"


def tls_ok() -> bool:
    """Frame 4: the tool falls back to a third-party proxy on a TLS error to usher.ttvnw.net.
    Checked with the Windows TLS stack (the one .NET uses), no HTTP request is sent."""
    ps = ("$c=New-Object Net.Sockets.TcpClient('usher.ttvnw.net',443);"
          "$s=New-Object Net.Security.SslStream($c.GetStream());"
          "$s.AuthenticateAsClient('usher.ttvnw.net');$c.Close()")
    return subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True).returncode == 0


def check_frames(label: str):
    """TLS check, `info --format raw`, frames. -> (video, stream) or exits with the reason."""
    folder = OUT / label
    folder.mkdir(parents=True, exist_ok=True)
    if not tls_ok():
        sys.exit(f"{label}: REFUSED - TLS to usher.ttvnw.net fails (frame 4)")
    try:
        r = subprocess.run([str(CLI), "info", "-u", labels()[label], "--format", "raw", "--banner", "false",
                            "--log-level", "Error"], capture_output=True, timeout=INFO_TIMEOUT)
    except subprocess.TimeoutExpired:  # caught so that no traceback prints the command with the link
        sys.exit(f"{label}: REFUSED - info timed out")
    raw = r.stdout.decode("utf-8", "replace")
    (folder / f"info_{time.strftime('%Y%m%d_%H%M%S')}.txt").write_bytes(r.stdout)
    if r.returncode != 0 or "{" not in raw:
        sys.exit(f"{label}: REFUSED - info failed, exit code {r.returncode}")
    video, _, playlist = frames.parse_raw(raw)
    if not video or "#EXTM3U" not in playlist:
        sys.exit(f"{label}: REFUSED - not available without login (no playlist)")
    if not frames.finished(video):  # length and age mean nothing while the stream is going
        sys.exit(f"{label}: REFUSED - the stream is not finished: status {video.get('status')!r}, not 'RECORDED'")
    age, may_unmute = frames.age_of(video, datetime.now(timezone.utc))
    print(f"{label}: length {video['lengthSeconds'] / 3600:.2f} h, ended {age.total_seconds() / 3600:.1f} h ago")
    if may_unmute:
        print(f"{label}: WARNING - about a day old or less: a video download may ask for the segments muted by "
              "Twitch with their original sound, copyrighted music included (exception in rule 2)")
    all_streams = frames.streams(playlist)
    for s, name in zip(all_streams, frames.final_names(all_streams)):
        print(f"  {'real ' if s['real'] else 'built'} sid={s['sid']!r} tool name={name!r} "
              f"{s['height']}p fps={s['fps']:g} {s['bandwidth'] // 1000} kbps "
              f"muted-address={bool(frames.MUTED_RE.search(s['url'].split('?')[0]))}")
    stream, why = frames.pick_quality(playlist)
    if not stream:
        sys.exit(f"{label}: REFUSED - {why} (frame 1)")
    print(f"{label}: in frames, -q {stream['sid']}, muted address: {stream['muted_address']}")
    return video, stream


def tdtg(label: str):
    if TDTG_MARK.exists():
        sys.exit("the one allowed own playlist request has already been made")
    video, stream = check_frames(label)
    TDTG_MARK.write_text(json.dumps({"label": label, "at": time.strftime("%Y-%m-%d %H:%M:%S")}), encoding="utf-8")
    with urllib.request.urlopen(stream["url"], timeout=30) as resp:  # the one request
        text = resp.read().decode("utf-8", "replace")
    (OUT / label / "quality_playlist.m3u8").write_text(text, encoding="utf-8")
    lines = text.splitlines()
    segs = [x for x in lines if x and not x.startswith("#")]
    print("createdAt:", video["createdAt"], "lengthSeconds:", video["lengthSeconds"])
    print("TDTG:", [x for x in lines if x.startswith("#ID3-EQUIV-TDTG")])
    print("now (UTC):", datetime.now(timezone.utc).isoformat(timespec="seconds"))
    print("segments:", len(segs), "muted:", sum("-muted" in x for x in segs),
          "target duration:", [x for x in lines if x.startswith("#EXT-X-TARGETDURATION")])


def probe(path: Path) -> dict:
    out = subprocess.run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries",
                          "stream=height,avg_frame_rate:format=duration,size", "-of", "json", str(path)],
                         capture_output=True, text=True, check=True).stdout
    j = json.loads(out)
    num, den = j["streams"][0]["avg_frame_rate"].split("/")
    return {"height": j["streams"][0]["height"], "fps": float(num) / float(den or 1),
            "duration": float(j["format"]["duration"]), "size": int(j["format"]["size"])}


def video(label: str, begin: str, end: str, tag: str):
    for t in (begin, end):  # before any request: a bad form costs four requests for nothing
        if t and not frames.TIME_RE.fullmatch(t):
            sys.exit(f"-b / -e must look like 01:10:00, got {t!r}")
    info, stream = check_frames(label)
    target = OUT / label / f"{label}_{tag}.mp4"
    if target.exists():
        sys.exit(f"{target.name} already exists")
    whole = info["lengthSeconds"] * stream["bandwidth"] / 8
    need = 0 if begin or end else 2 * whole  # the tool keeps segments and the result side by side
    free = shutil.disk_usage(OUT).free
    if free - need < KEEP_FREE:
        sys.exit(f"{label}: REFUSED - disk: free {free / 2**30:.0f} GB, needed about {need / 2**30:.0f} GB")
    if not tls_ok():
        sys.exit(f"{label}: REFUSED - TLS to usher.ttvnw.net fails (frame 4)")
    cmd = [str(CLI), "videodownload", "-u", labels()[label], "-o", str(target), "-q", stream["sid"], "-t", "1",
           "--collision", "Exit", "--banner", "false", "--temp-path", str(DATA / "tmp"),
           "--log-level", "Status,Info,Warning,Error,Verbose"]
    cmd += (["-b", begin] if begin else []) + (["-e", end] if end else [])
    log = OUT / label / f"{label}_{tag}_{time.strftime('%Y%m%d_%H%M%S')}.log"
    started = time.time()
    with open(log, "wb") as f:
        try:
            code = subprocess.run(cmd, stdout=f, stderr=subprocess.STDOUT, timeout=VIDEO_TIMEOUT).returncode
        except subprocess.TimeoutExpired:
            code = -1
    seconds = time.time() - started
    text = log.read_text(encoding="utf-8", errors="replace")
    age, may_unmute = frames.age_of(info, datetime.fromtimestamp(started, timezone.utc))
    row = {"label": label, "tag": tag, "q": stream["sid"], "muted_address": stream["muted_address"], "at": time.strftime("%Y-%m-%d %H:%M:%S"),
           "seconds": round(seconds), "exit": code, "log": log.name,
           "workaround_lines": text.count("Attempting workaround"),
           "age_hours": round(age.total_seconds() / 3600, 1), "may_unmute": may_unmute,
           # Segments Twitch refused to give with sound (403). The tool logs nothing on success, so the
           # number of attempts and of segments that did come with sound is unknown.
           "unmute_refused": len(frames.UNMUTE_REFUSED_RE.findall(text)),
           "error_lines": sum(1 for x in text.splitlines() if "[ERROR]" in x),
           "warning_lines": sum(1 for x in text.splitlines() if "[WARNING]" in x)}
    if code == 0 and target.exists():
        p = probe(target)
        # after the fact only: by now the requests have already been made
        p["matches_order"] = p["height"] == stream["height"] and abs(p["fps"] - stream["fps"]) <= 2
        row.update(p)
    good = code == 0 and row.get("matches_order") and not row["workaround_lines"]
    if not good and target.exists():  # so that no later session picks the file up by its normal name
        target.rename(target.with_suffix(".rejected.mp4"))
        row["renamed_to"] = target.with_suffix(".rejected.mp4").name
    with open(OUT / "runs.jsonl", "a", encoding="utf-8") as f:
        f.write(json.dumps(row, ensure_ascii=False) + "\n")
    print(json.dumps(row, ensure_ascii=False))
    if may_unmute:
        print(f"{label}: refused to unmute: {row['unmute_refused']} segments; how many came with sound is unknown, "
              "the tool does not log it")
    if not good:
        sys.exit(f"{label}: FAILED or outside the frames - see the row above; the file must not be used")


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("mode", choices=["info", "tdtg", "video"])
    ap.add_argument("label")
    ap.add_argument("-b", default="")
    ap.add_argument("-e", default="")
    ap.add_argument("--tag", default="full")
    a = ap.parse_args()
    with twitch_turn():
        if a.mode == "info":
            check_frames(a.label)
        elif a.mode == "tdtg":
            tdtg(a.label)
        else:
            video(a.label, a.b, a.e, a.tag)
