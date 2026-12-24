"""Check 4, step 4.1, and check 5, step 5.4: recordings and viewers' clips of the channels, metadata only.

  python run.py get К1 К2     ask the official API; a file per channel: check04/<label>.json (run it again to find more clips)
  python run.py show          numbers, labels only

Nothing is downloaded but the lists. Nicknames, titles and links of clips are not kept.
"""
import argparse
import json
import re
import statistics
import sys
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common.paths import DATA, labels  # noqa: E402
from common.swipe import write_json  # noqa: E402
from common.twitch_api import Twitch, channels, rfc, seconds, when  # noqa: E402

OUT = DATA / "check04"
DAYS = 60  # how far back clips are asked; the oldest recordings in the lists are about that old
THREADS = 4
CAP = 900  # the API gives about 1000 results of one question at most, the least viewed clips are lost
THREAD = threading.local()
STREAM = 10  # so many clips in a group outside recordings: surely a stream, not late clips of an old one
EARLY = -90  # seconds: a clip may end up to about a minute after its "created" time (seen on every recording of К1)
BREAK = 3 * 3600  # clips outside recordings: a longer silence starts another stream


def own_api() -> Twitch:
    """A client per thread: it is not made for sharing."""
    if not hasattr(THREAD, "api"):
        THREAD.api = Twitch()
    return THREAD.api


def get(api: Twitch, uid: str, label: str, hours: float) -> None:
    """Clips are added to those of the earlier passes: every question gets only a part of them from the API
    (seen 24.12.2026: 95-138 of 205 in a busy hour, another part for another window), and nothing in the answer says so."""
    now = time.time()
    listed = {v["id"]: {"id": v["id"], "created": when(v["created_at"]), "length": seconds(v["duration"]),
               "muted": v["muted_segments"], "viewable": v["viewable"]}
              for v in api.every("videos", user_id=uid, type="archive")}
    live = {s["started_at"] for s in api.get("streams", user_id=uid)["data"]}
    step = int(hours * 3600)
    path = OUT / f"{label}.json"
    old = json.loads(path.read_text(encoding="utf-8")) if path.exists() else {"videos": [], "clips": []}
    clips = {c["id"]: c for c in old["clips"]}
    # a recording that has left the list since the last pass is kept and marked
    videos = [*listed.values(), *({"gone": now, **v} for v in old["videos"] if v["id"] not in listed)]
    before = len(clips)

    def window(n: int) -> list[dict]:
        end = now + 60 - n * step
        return own_api().every("clips", broadcaster_id=uid, started_at=rfc(end - step - 60), ended_at=rfc(end))

    got = full = 0
    with ThreadPoolExecutor(THREADS) as pool:
        for part in pool.map(window, range(int(DAYS * 86400 // step))):
            got += len(part)
            full += len(part) >= CAP
            for c in part:
                place = {"video": c["video_id"], "offset": c["vod_offset"]}
                if not c["video_id"] and c["id"] in clips:  # the recording is gone: the place we know stays
                    place = {k: clips[c["id"]][k] for k in place}
                clips[c["id"]] = {"id": c["id"], **place, "length": c["duration"], "created": when(c["created_at"]), "views": c["view_count"]}
    OUT.mkdir(parents=True, exist_ok=True)
    write_json(path, {"at": now, "live": [when(s) for s in live], "videos": videos, "clips": list(clips.values())})
    print(label, "recordings", len(listed), "clips", before, "->", len(clips), f"(this pass saw {got}) in {time.time() - now:.0f} s"
          + (f"; WARNING: {full} windows at the cap of the API, take shorter ones" if full else ""))


def sort_out(d: dict) -> dict:
    """Where every clip belongs: to a listed recording by the API, by its time only, or nowhere."""
    videos = {v["id"]: v for v in d["videos"]}
    out = {"placed": {i: [] for i in videos}, "by_time": {i: [] for i in videos}, "other_video": [], "nowhere": []}
    for c in sorted(d["clips"], key=lambda c: c["created"]):
        if c["video"] in videos and c["offset"] is not None:
            out["placed"][c["video"]].append(c)
        elif c["video"] and c["video"] not in videos:
            out["other_video"].append(c)  # a highlight or a recording that is not in the list
        else:
            v = next((v for v in d["videos"] if v["created"] <= c["created"] <= v["created"] + v["length"] + 300), None)
            (out["by_time"][v["id"]] if v else out["nowhere"]).append(c)
    return out


def lag(v: dict, c: dict) -> float:
    """From the end of the clip in the recording to its creation: seconds for a clip made live."""
    return c["created"] - (v["created"] + c["offset"] + c["length"])


def groups(clips: list[dict]) -> list[list[dict]]:
    out = []
    for c in clips:
        if out and c["created"] - out[-1][-1]["created"] < BREAK:
            out[-1].append(c)
        else:
            out.append([c])
    return out


def show() -> None:
    named = {re.search(r"(\d{6,})", v).group(1): k for k, v in labels().items() if re.fullmatch(r"К\d+-З\d+", k)}
    total, all_lags, beyond = [], [], 0
    for f in sorted(OUT.glob("К*.json")):
        d = json.loads(f.read_text(encoding="utf-8"))
        s, done = sort_out(d), [v for v in d["videos"] if v["length"] >= 600 and not any(abs(v["created"] - t) < 600 for t in d["live"])]
        per = sorted(len(s["placed"][v["id"]]) for v in done)
        beyond += sum(c["offset"] > v["length"] for v in d["videos"] for c in s["placed"][v["id"]])
        first = min((v["created"] for v in d["videos"]), default=None)
        print(f"{f.stem}: recordings {len(d['videos'])} (finished, 10 min or longer: {len(done)}), {sum(v['length'] for v in d['videos']) / 3600:.0f} h, "
              f"oldest {(d['at'] - first) / 86400:.0f} days" if first else f"{f.stem}: no recordings",
              f"| left the list between passes {sum('gone' in v for v in d['videos'])}, muted given {sum(v['muted'] is not None for v in d['videos'])}, not public {sum(v['viewable'] != 'public' for v in d['videos'])}")
        print(f"   clips {len(d['clips'])}: placed {sum(map(len, s['placed'].values()))}, by time only {sum(map(len, s['by_time'].values()))}, "
              f"other video {len(s['other_video'])}, nowhere {len(s['nowhere'])}")
        if per:
            print(f"   placed per finished recording: min {per[0]}, median {statistics.median(per)}, max {per[-1]}; "
                  f"under 10: {sum(p < 10 for p in per)}, under 30: {sum(p < 30 for p in per)}")
            total += per
        lags = [lag(v, c) for v in d["videos"] for c in s["placed"][v["id"]]]
        if lags:
            all_lags += lags
            live = sorted(x for x in lags if EARLY <= x <= 300)
            print(f"   made live {len(live)}, later {sum(x > 300 for x in lags)}, before their place {sum(x < EARLY for x in lags)}; "
                  f"lag of live ones, s: median {statistics.median(live):.0f}, 5-95% {live[len(live) // 20]:.0f}..{live[-1 - len(live) // 20]:.0f}")
        since = first or d["at"] - DAYS * 86400
        out = groups(sorted((c for c in s["nowhere"] + s["other_video"] if c["created"] > since), key=lambda c: c["created"]))
        lost = [len(g) for g in out if len(g) >= STREAM]
        print(f"   groups of clips outside the listed recordings, last {(d['at'] - since) / 86400:.0f} days: "
              f"of {STREAM}+ clips {len(lost)} {lost}, smaller {len(out) - len(lost)}")
        for v in d["videos"]:
            if v["id"] in named:
                print(f"   {named[v['id']]}: {v['length'] / 3600:.2f} h, placed {len(s['placed'][v['id']])}, by time only {len(s['by_time'][v['id']])}")
    live = sorted(x for x in all_lags if EARLY <= x <= 300)
    print(f"all: recordings {len(total)}, median {statistics.median(total)}, under 30: {sum(p < 30 for p in total)}; placed {len(all_lags)}, "
          f"live {len(live)}: median {statistics.median(live):.0f}, 5-95% {live[len(live) // 20]:.0f}..{live[-1 - len(live) // 20]:.0f}; "
          f"early {sum(x < EARLY for x in all_lags)}, later {sum(x > 300 for x in all_lags)}, beyond the end {beyond}")


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("what", choices=["get", "show"])
    p.add_argument("labels", nargs="*")
    p.add_argument("--hours", type=float, default=6, help="length of one window; another length finds other clips")
    a = p.parse_args()
    if a.what == "show":
        show()
    else:
        api = Twitch()
        for uid, label in channels(api).items():
            if label in a.labels:
                get(api, uid, label, a.hours)
