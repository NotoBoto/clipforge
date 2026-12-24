"""Check 4, step 4.1, and check 5, step 5.4: recordings and viewers' clips of the channels, metadata only.

  python run.py get К1 К2     ask the official API; a file per channel: check04/<label>.json (channels can go in parallel)
  python run.py show          numbers, labels only

Nothing is downloaded but the lists. Nicknames, titles and links of clips are not kept.
"""
import argparse
import json
import re
import statistics
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common.paths import DATA, labels  # noqa: E402
from common.swipe import write_json  # noqa: E402
from common.twitch_api import Twitch, channels, rfc, seconds, when  # noqa: E402

OUT = DATA / "check04"
DAYS = 60  # how far back clips are asked; the oldest recordings in the lists are about that old
STEP = 3 * 86400  # one window of the question
FULL = 900  # the API gives about 1000 clips of a window at most: a window this full is split
EARLY = -90  # seconds: a clip may end up to about a minute after its "created" time (seen on every recording of К1)
BREAK = 3 * 3600  # clips outside recordings: a longer silence starts another stream


def clips_between(api: Twitch, uid: str, a: float, b: float) -> list[dict]:
    got = api.every("clips", broadcaster_id=uid, started_at=rfc(a), ended_at=rfc(b))
    if len(got) < FULL or b - a < 3600:
        return got
    return clips_between(api, uid, a, (a + b) / 2) + clips_between(api, uid, (a + b) / 2, b)


def get(api: Twitch, uid: str, label: str) -> None:
    now = time.time()
    videos = [{"id": v["id"], "created": when(v["created_at"]), "length": seconds(v["duration"]),
               "muted": v["muted_segments"], "viewable": v["viewable"]}
              for v in api.every("videos", user_id=uid, type="archive")]
    live = {s["started_at"] for s in api.get("streams", user_id=uid)["data"]}
    clips, t = {}, now - DAYS * 86400
    while t < now:
        for c in clips_between(api, uid, t, min(t + STEP, now)):
            clips[c["id"]] = {"id": c["id"], "video": c["video_id"], "offset": c["vod_offset"], "length": c["duration"],
                              "created": when(c["created_at"]), "views": c["view_count"]}
        t += STEP
    OUT.mkdir(parents=True, exist_ok=True)
    write_json(OUT / f"{label}.json", {"at": now, "live": [when(s) for s in live], "videos": videos, "clips": list(clips.values())})
    print(label, "recordings", len(videos), "clips", len(clips), "requests", api.requests, "lowest bucket", api.lowest)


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
    for f in sorted(OUT.glob("К*.json")):
        d = json.loads(f.read_text(encoding="utf-8"))
        s, done = sort_out(d), [v for v in d["videos"] if not any(abs(v["created"] - t) < 600 for t in d["live"])]
        per = sorted(len(s["placed"][v["id"]]) for v in done)
        first = min((v["created"] for v in d["videos"]), default=None)
        print(f"{f.stem}: recordings {len(d['videos'])} (finished {len(done)}), {sum(v['length'] for v in d['videos']) / 3600:.0f} h, "
              f"oldest {(d['at'] - first) / 86400:.0f} days" if first else f"{f.stem}: no recordings",
              f"| muted given {sum(v['muted'] is not None for v in d['videos'])}, not public {sum(v['viewable'] != 'public' for v in d['videos'])}")
        print(f"   clips {len(d['clips'])}: placed {sum(map(len, s['placed'].values()))}, by time only {sum(map(len, s['by_time'].values()))}, "
              f"other video {len(s['other_video'])}, nowhere {len(s['nowhere'])}")
        if per:
            print(f"   placed per finished recording: min {per[0]}, median {statistics.median(per)}, max {per[-1]}; "
                  f"with 0: {per.count(0)}, under 10: {sum(p < 10 for p in per)}")
        lags = [lag(v, c) for v in d["videos"] for c in s["placed"][v["id"]]]
        if lags:
            live = sorted(x for x in lags if EARLY <= x <= 300)
            print(f"   made live {len(live)}, later {sum(x > 300 for x in lags)}, before their place {sum(x < EARLY for x in lags)}; "
                  f"lag of live ones, s: median {statistics.median(live):.0f}, 5-95% {live[len(live) // 20]:.0f}..{live[-1 - len(live) // 20]:.0f}")
        lost = [g for g in groups([c for c in s["nowhere"] + s["other_video"] if first and c["created"] > first]) if len(g) >= 3]
        print(f"   groups of 3+ clips outside the listed recordings since the oldest one: {len(lost)}, sizes {[len(g) for g in lost]}")
        for v in d["videos"]:
            if v["id"] in named:
                print(f"   {named[v['id']]}: {v['length'] / 3600:.2f} h, placed {len(s['placed'][v['id']])}, by time only {len(s['by_time'][v['id']])}")


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("what", choices=["get", "show"])
    p.add_argument("labels", nargs="*")
    a = p.parse_args()
    if a.what == "show":
        show()
    else:
        api = Twitch()
        for uid, label in channels(api).items():
            if label in a.labels:
                get(api, uid, label)
