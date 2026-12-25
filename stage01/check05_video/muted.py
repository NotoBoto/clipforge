"""Step 5.4: has a recording muted parts? Seen by "-muted-" in the addresses of its playlist.

  python muted.py К1-З1 К1-З3    named recordings of labels.json (to check the sign itself)
  python muted.py last           the 5 last finished recordings of every channel
  python muted.py show           numbers, labels only

Only `info` of the tool, once a recording, no login, one at a time with the pause of twitch_turn; nothing is
downloaded. A refusal is written down as "not checked" and not worked around; two in a row stop the run. The next
run asks again only for recordings without an answer.
Results: check05/muted.json; the answer of the tool itself is not kept.
"""
import json
import re
import subprocess
import sys
import time
from datetime import datetime, timezone

import run
from common.paths import labels
from common.swipe import write_json
from common.twitch_api import Twitch, channels, seconds
from common.twitch_turn import twitch_turn
from frames import MUTED_RE, age_of, finished, parse_raw, streams

FILE = run.OUT / "muted.json"
LAST = 5
SHORT = 600  # seconds: shorter recordings are tests and drops of the stream, as in check 4


def judge(raw: str, now: datetime) -> dict:
    """What the output of `info --format raw` says."""
    try:
        return _judge(raw, now)
    except (KeyError, TypeError, ValueError, AttributeError, StopIteration):  # an error of the API, a cut-off answer
        return {"why": "refused: unreadable answer"}


def _judge(raw: str, now: datetime) -> dict:
    if "{" not in raw:
        return {"why": "refused: no answer"}
    video, _, playlist = parse_raw(raw)
    if not video or "#EXTM3U" not in playlist:
        return {"why": "refused: no playlist without login"}
    if not finished(video):
        return {"why": "the stream is not finished"}
    signs = [bool(MUTED_RE.search(s["url"].split("?")[0])) for s in streams(playlist) if s["real"]]
    if not signs or any(signs) != all(signs):
        return {"why": f"unclear: {sum(signs)} of {len(signs)} addresses"}
    return {"muted": signs[0], "created": video["createdAt"], "length": video["lengthSeconds"],
            "age_h": round(age_of(video, now)[0].total_seconds() / 3600, 1)}


def ask(video_id: str) -> dict:
    with twitch_turn():
        if not run.tls_ok():
            sys.exit("TLS to usher.ttvnw.net fails (frame 4)")
        try:
            r = subprocess.run([str(run.CLI), "info", "-u", video_id, "--format", "raw", "--banner", "false",
                                "--log-level", "Error"], capture_output=True, timeout=run.INFO_TIMEOUT)
        except subprocess.TimeoutExpired:  # caught so that no traceback prints the id
            return {"why": "refused: timed out"}
    if r.returncode:
        return {"why": f"refused: exit code {r.returncode}"}
    return judge(r.stdout.decode("utf-8", "replace"), datetime.now(timezone.utc))


def last_ones() -> list[tuple[str, str]]:
    api, out = Twitch(), []
    ids = channels(api)
    live = {s["id"] for s in api.get("streams", user_id=list(ids))["data"]}
    for uid, label in sorted(ids.items(), key=lambda x: x[1]):
        videos = [v for v in api.every("videos", user_id=uid, type="archive")
                  if v["stream_id"] not in live and seconds(v["duration"]) >= SHORT]
        out += [(label, v["id"]) for v in sorted(videos, key=lambda v: v["created_at"], reverse=True)[:LAST]]
    return out


def main(what: list[str]) -> None:
    done = json.loads(FILE.read_text(encoding="utf-8")) if FILE.exists() else {}
    if what == ["show"]:
        return show(done)
    if what == ["last"]:
        todo = last_ones()
        for x in done.values():
            x["last"] = False  # "last" of an earlier run
    else:
        todo = [(k.split("-")[0], re.search(r"\d{6,}", labels()[k]).group()) for k in what]
    names = {re.search(r"\d{6,}", v).group(): k for k, v in labels().items() if "-З" in k}
    refused = 0
    for n, (label, video_id) in enumerate(todo, 1):
        if "muted" not in done.get(video_id, {}):  # an answer is asked once, also after a restart; a refusal again
            done[video_id] = {"channel": label, "name": names.get(video_id), "asked": time.time(), **ask(video_id)}
        x = done[video_id]
        x["last"] = x.get("last", False) or what == ["last"]
        write_json(FILE, done)
        print(n, "of", len(todo), names.get(video_id, label), x.get("why") or f"muted={x['muted']} age={x['age_h']} h", flush=True)
        refused = refused + 1 if x.get("why", "").startswith("refused") else 0
        if refused == 2:
            sys.exit("two refusals in a row: stopped")


def show(done: dict) -> None:
    for label in sorted({x["channel"] for x in done.values()}):
        a = [x for x in done.values() if x["channel"] == label and x["last"]]
        ok = sorted((x for x in a if "muted" in x), key=lambda x: x["age_h"])
        print(f"{label}: muted {sum(x['muted'] for x in ok)} of {len(ok)} checked, not checked {len(a) - len(ok)}; age h / length h / muted:",
              ", ".join(f"{x['age_h']:.0f}/{x['length'] / 3600:.1f}/{'yes' if x['muted'] else 'no'}" for x in ok), *(x["why"] for x in a if "why" in x))


def _selfcheck():
    def raw(status, *paths):
        v = {"data": {"video": {"status": status, "createdAt": "2026-12-20T00:00:00Z", "lengthSeconds": 3600}}}
        return "\n".join([json.dumps(v), '{"data":null}', "#EXTM3U",
                          *(f'#EXT-X-STREAM-INF:BANDWIDTH=1,STABLE-VARIANT-ID="a"\nhttps://cdn.invalid/x/{p}.m3u8?t=-muted-1.m3u8' for p in paths)])
    now = datetime(2026, 12, 20, 11, tzinfo=timezone.utc)
    assert judge(raw("RECORDED", "index-muted-AB1", "index-muted-AB1"), now) == {
        "muted": True, "created": "2026-12-20T00:00:00Z", "length": 3600, "age_h": 10.0}
    assert judge(raw("RECORDED", "index-dvr"), now)["muted"] is False
    assert "unclear" in judge(raw("RECORDED", "index-muted-AB1", "index-dvr"), now)["why"]
    assert "not finished" in judge(raw("RECORDING", "index-dvr"), now)["why"]
    assert judge("error", now)["why"].startswith("refused")
    for bad in ('{"data":null}', '{"errors":[]}', "x {", "{", raw("RECORDED", "index-dvr").rsplit("\n", 1)[0]):
        assert judge(bad, now) == {"why": "refused: unreadable answer"}, bad
    assert judge('{"data":{"video":null}}\n{"data":null}\n', now)["why"].startswith("refused")


if __name__ == "__main__":
    _selfcheck()
    main(sys.argv[1:])
