"""Check 2 (and step 4.2): watch the channels of labels.json through the official API only.

  python run.py watch --hours 72    poll once a minute; safe to stop and start again
  python run.py show                numbers so far, labels only

State: check02/state.json in the data folder, written after every poll. A pause in polling (the PC
slept, the script was stopped, the API did not answer) is kept in "gaps": times inside it are unknown.
"""
import argparse
import json
import socket
import statistics
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common.paths import DATA  # noqa: E402
from common.swipe import write_json  # noqa: E402
from common.twitch_api import DROPPED, ApiError, Twitch, channels, rfc, seconds, when  # noqa: E402

OUT = DATA / "check02"
STATE = OUT / "state.json"
STEP = 60  # seconds between polls
GAP = 3 * STEP  # a longer pause is a hole in the observation
HOT = 3600  # after the end of a stream its recording is asked at every poll this long
WARM = 24 * 3600  # then every tenth poll this long
CLIP_WINDOW = 1800  # clips created this recently are asked at every poll
CLIP_BACK = 3 * 3600  # and this recently at every tenth: a clip that appears later still is not timed
WRONG = (400, 401, 403)  # the key or the request is wrong: repeating will not help
ONE_COPY = 8702  # a local port held while watching: two copies would spoil the state


def poll(state: dict, api: Twitch, ids: dict[str, str], now: float) -> None:
    """One pass: who is live, then recordings and clips of the streams that need them."""
    last = state.get("last")
    if last and now - last > GAP:
        state.setdefault("gaps", []).append([last, now])
    live = {s["id"]: s for s in api.get("streams", user_id=list(ids), first=100)["data"] if s["user_id"] in ids}
    streams = state.setdefault("streams", {})
    for sid, s in live.items():
        x = streams.setdefault(sid, {"channel": ids[s["user_id"]], "started": when(s["started_at"]),
                                     "first_live": now, "video": None, "clips": {}})
        x["last_live"] = now
        if x.pop("offline", None):  # it was only a short loss of the signal, or a glitch of the list
            x["returns"] = x.get("returns", 0) + 1
    n = state["polls"] = state.get("polls", 0) + 1
    by_label = {label: uid for uid, label in ids.items()}
    for sid, x in streams.items():
        uid = by_label.get(x["channel"])
        if not uid:
            continue  # not watched any more: its end is unknown, not "now"
        if sid not in live:
            x.setdefault("offline", now)
        after = now - x.get("offline", now)
        if after < HOT or after < WARM and n % 10 == 0:
            after_it = min((y["started"] for y in streams.values() if y["channel"] == x["channel"] and y["started"] > x["started"]),
                           default=float("inf"))
            try:
                look_video(x, sid, api, uid, now)
                look_clips(x, api, uid, now, after_it, n % 10 == 0)
            except ApiError as e:  # one stream in trouble must not stop the watch over the others
                if e.status in WRONG:
                    raise
                x["misses"] = x.get("misses", 0) + 1
    state["last"] = now  # only a poll that went through to the end counts


def look_video(x: dict, sid: str, api: Twitch, uid: str, now: float) -> None:
    v = next((v for v in api.get("videos", user_id=uid, type="archive", first=20)["data"] if v["stream_id"] == sid), None)
    if not v:
        if x["video"]:
            x["video"].setdefault("gone", now)
        return
    if not x["video"]:
        x["video"] = {"id": v["id"], "seen": now, "created": when(v["created_at"]), "changes": []}
    x["video"].pop("gone", None)
    x["video"]["checked"] = now
    thumb = v["thumbnail_url"]
    look = [seconds(v["duration"]), "none" if not thumb else "processing" if "processing" in thumb else "ready"]
    if not x["video"]["changes"] or x["video"]["changes"][-1][1:] != look:
        x["video"]["changes"].append([now, *look])


def look_clips(x: dict, api: Twitch, uid: str, now: float, after_it: float, wide: bool) -> None:
    """after_it: the start of the next stream of the channel, its clips are not ours.
    wide: look further back for clips that appeared late, and to the oldest clip without a place, to see if
    it has got one; asked by its id a clip never shows its recording and place (seen 24.12.2026)."""
    start = now - CLIP_WINDOW
    if wide:
        start = min([now - CLIP_BACK, *(c["created"] - 60 for c in x["clips"].values() if x["video"] and not c["bound"])])
    for c in api.every("clips", broadcaster_id=uid, started_at=rfc(max(x["started"], start)), ended_at=rfc(now + 60)):
        if when(c["created_at"]) >= after_it:
            continue
        if c["video_id"] and c["video_id"] != (x["video"] or {}).get("id"):
            x["clips"].pop(c["id"], None)  # made now, but from another recording
            continue
        k = x["clips"].setdefault(c["id"], {"created": when(c["created_at"]), "seen": now, "bound": None})
        if not k["bound"] and c["video_id"] and c["vod_offset"] is not None:  # a place comes without a recording too
            k["bound"] = now


def watch(hours: float) -> None:
    lock = socket.socket()
    try:
        lock.bind(("127.0.0.1", ONE_COPY))  # freed by Windows itself if the script dies
    except OSError:
        sys.exit("already watching")
    OUT.mkdir(parents=True, exist_ok=True)
    state = json.loads(STATE.read_text(encoding="utf-8")) if STATE.exists() else {}
    if "last" in state:  # however short, a restart is a pause in the observation
        state.setdefault("gaps", []).append([state["last"], time.time()])
        state["last"] = time.time()
    api, ids, end = Twitch(), None, time.time() + 3600 * hours
    while time.time() < end:
        now = time.time()
        try:
            ids = ids or channels(api)
            poll(state, api, ids, now)
        except ApiError as e:
            state["errors"] = state.get("errors", 0) + 1
            print(rfc(now), e, flush=True)
            if e.status in WRONG:
                write_json(STATE, state)
                sys.exit(1)
        if api.lowest is not None:
            state["lowest"] = min(state.get("lowest", api.lowest), api.lowest)
            state["limit"] = api.limit
        state["requests"] = state.get("requests", 0) + api.requests
        state["most"] = max(state.get("most", 0), api.requests)  # requests of one poll
        api.requests = 0
        try:
            write_json(STATE, state)
        except OSError as e:  # Windows does not replace a file that "show" is reading: the next poll writes it all
            print(rfc(now), "state not written:", type(e).__name__, flush=True)
        time.sleep(max(1.0, now + STEP - time.time()))
    print("done")


def mins(s: float) -> str:
    return f"{s / 60:.1f}"


def show(state: dict) -> None:
    if "last" not in state:
        sys.exit("no poll has gone through yet")
    gaps = state.get("gaps", [])
    print(f"polls {state['polls']}, errors {state.get('errors', 0)}, requests {state['requests']} (at most {state['most']} a poll), "
          f"bucket {state.get('limit')}, lowest left {state.get('lowest')}, gaps {len(gaps)}: {mins(sum(b - a for a, b in gaps))} min")
    for x in sorted(state["streams"].values(), key=lambda x: x["started"]):
        v, off = x["video"], x.get("offline")
        head = f"{x['channel']} start {rfc(x['started'])}, first seen +{mins(x['first_live'] - x['started'])} min"
        if off:
            head += f"; off after {mins(x['last_live'] - x['started'])}-{mins(off - x['started'])} min"
            head += ", IN A GAP" if any(a < off and x["last_live"] < b for a, b in gaps) else ""
        head += ", dropped from the check" if x["channel"] in DROPPED else ""
        print(head + (f", returns {x['returns']}" if "returns" in x else ""))
        if v:
            print(f"   recording: created +{mins(v['created'] - x['started'])} min, seen +{mins(v['seen'] - x['started'])} min"
                  + (", GONE" if "gone" in v else ""))
            t, length, thumb = v["changes"][-1]
            print(f"   length {length} s ({thumb}), last change {mins(t - (off or x['last_live']))} min after the end, "
                  f"checked until {mins(v['checked'] - (off or x['last_live']))}")
            if off:
                print(f"   recording ends {mins(v['created'] + length - x['last_live'])} min from the last poll with the stream")
        else:
            print("   no recording")
        # clips created before we began to look, or during a gap, say nothing about the delay
        own = [c for c in x["clips"].values() if c["created"] > x["first_live"]
               and not any(a < c["seen"] and c["created"] < b for a, b in gaps)]
        seen = [c["seen"] - c["created"] for c in own]
        placed = [c for c in own if c["bound"]]
        bound = [c["bound"] - c["created"] for c in placed if not any(a < c["bound"] and c["created"] < b for a, b in gaps)]
        print(f"   clips {len(x['clips'])}, timed {len(own)}; appear, min: {spread(seen)}; get a place, min: {spread(bound)}; without {len(own) - len(placed)}, "
              f"placed in a gap {len(placed) - len(bound)}; failed looks {x.get('misses', 0)}")


def spread(a: list[float]) -> str:
    return f"median {mins(statistics.median(a))}, most {mins(max(a))}" if a else "-"


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("what", choices=["watch", "show"])
    p.add_argument("--hours", type=float, default=72)
    a = p.parse_args()
    watch(a.hours) if a.what == "watch" else show(json.loads(STATE.read_text(encoding="utf-8")))
