"""Tests of the Twitch client and of checks 2 and 4 without the network: python stage01/common/test_twitch_api.py"""
import contextlib
import importlib.util
import io
import json
import os
import sys
import tempfile
import urllib.error
import uuid
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from common import twitch_api as t  # noqa: E402


def load(name: str):
    spec = importlib.util.spec_from_file_location(name, ROOT / name / "run.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


c2, c4 = load("check02_stream_end"), load("check04_viewer_clips")
SECRET, TOKEN = "fake-" + uuid.uuid4().hex, "fake-" + uuid.uuid4().hex  # made here: no real key near the tests
os.environ["CLIPFORGE_SECRETS"] = tempfile.mkdtemp()  # the real key is out of reach
(Path(os.environ["CLIPFORGE_SECRETS"]) / "twitch.json").write_text(json.dumps({"client_id": "app", "client_secret": SECRET}))

now, sleeps, script, asked = [1_800_000_000.0], [], [], []


def sleep(s):
    sleeps.append(s)
    now[0] += s


def urlopen(req, timeout):
    asked.append(req.full_url)
    if req.full_url == t.TOKEN_URL:
        body, headers = {"access_token": TOKEN}, {}
    else:
        status, body, headers = script.pop(0)
        if status is None:
            raise urllib.error.URLError("down")
        if status != 200:
            raise urllib.error.HTTPError(req.full_url, status, "", headers, io.BytesIO(json.dumps(body).encode()))
    r = io.BytesIO(json.dumps(body).encode())
    r.headers = headers
    return r


t.time = type("T", (), {"time": staticmethod(lambda: now[0]), "sleep": staticmethod(sleep)})
t.urllib.request.urlopen = urlopen

# pages, and an item met twice is taken once
api = t.Twitch()
script[:] = [(200, {"data": [{"id": "1"}, {"id": "2"}], "pagination": {"cursor": "x"}}, {}), (200, {"data": [{"id": "2"}, {"id": "3"}], "pagination": {}}, {})]
assert [x["id"] for x in api.every("videos", user_id=["7", "8"])] == ["1", "2", "3"]
assert "user_id=7&user_id=8" in asked[1] and "after=x" in asked[2]
# 429 waits for the reset it names; a network error is repeated
sleeps.clear()
script[:] = [(429, {}, {"Ratelimit-Reset": str(now[0] + 40)}), (None, {}, {}), (200, {"data": []}, {})]
api.get("streams")
assert any(38 <= s <= 41 for s in sleeps) and not script
# a page instead of JSON is an error of the API, not a crash
script[:] = [(200, "x", {})] * t.TRIES
real_loads, t.json = t.json.loads, type("J", (), {"loads": staticmethod(lambda b: real_loads(b if b != b'"x"' else b"<html>"))})
try:
    api.get("streams")
    raise AssertionError("must fail")
except t.ApiError as e:
    assert e.status is None
t.json = json
# an almost empty bucket: wait before the next request
sleeps.clear()
script[:] = [(200, {"data": []}, {"Ratelimit-Limit": "800", "Ratelimit-Remaining": "3", "Ratelimit-Reset": str(now[0] + 30)})]
api.get("streams")
assert max(sleeps) > 25 and api.lowest == 3
# an expired token is renewed once; a second 401 is an error, and it carries neither the key nor the token
script[:] = [(401, {"message": "Invalid OAuth token"}, {}), (200, {"data": []}, {})]
api.get("streams")
script[:] = [(401, {"message": "no"}, {}), (401, {"message": "no"}, {})]
try:
    api.get("streams")
    raise AssertionError("must fail")
except t.ApiError as e:
    assert e.status == 401 and SECRET not in str(e) and TOKEN not in str(e)
assert not any(SECRET in u or TOKEN in u for u in asked)
assert [t.seconds(x) for x in ("3m21s", "1h0m5s", "2h")] == [201, 3605, 7200]


class Fake:
    """Answers of the API at one moment."""
    live, videos, clips, down = [], [], [], False

    def get(self, path, **p):
        if self.down:
            raise t.ApiError(None, "down")
        return {"data": self.live if path == "streams" else self.videos}

    def every(self, path, started_at, **p):
        return [c for c in self.clips if c["created_at"] >= started_at]


T0 = 1_800_000_000.0
f, state, ids = Fake(), {}, {"7": "К2"}
stream = {"id": "s1", "user_id": "7", "started_at": t.rfc(T0)}
video = {"id": "v1", "stream_id": "s1", "created_at": t.rfc(T0 + 5), "duration": "1m0s", "thumbnail_url": "x/processing.png"}
clip = {"id": "c1", "created_at": t.rfc(T0 + 90), "vod_offset": None, "video_id": ""}
f.live = [stream]
c2.poll(state, f, ids, T0 + 60)
f.videos, f.clips = [video], [clip]
c2.poll(state, f, ids, T0 + 120)
x = state["streams"]["s1"]
assert x["video"]["seen"] == T0 + 120 and x["clips"]["c1"] == {"created": T0 + 90, "seen": T0 + 120, "bound": None}
f.clips = [{**clip, "vod_offset": 40}]
c2.poll(state, f, ids, T0 + 150)
assert x["clips"]["c1"]["bound"] is None  # a place, but no recording
f.live, f.clips = [], [{**clip, "vod_offset": 40, "video_id": "v1"}]
c2.poll(state, f, ids, T0 + 180)
assert x["offline"] == T0 + 180 and x["last_live"] == T0 + 150 and x["clips"]["c1"]["bound"] == T0 + 180
# the same stream comes back: the end is taken off; a new id is another stream
f.live = [stream]
c2.poll(state, f, ids, T0 + 240)
assert "offline" not in x and x["returns"] == 1
f.live = [{**stream, "id": "s2", "started_at": t.rfc(T0 + 250)}]
f.clips = [{**clip, "id": "c2", "created_at": t.rfc(T0 + 260)}, {**clip, "id": "c3", "video_id": "older"}]
c2.poll(state, f, ids, T0 + 300)
assert x["offline"] == T0 + 300 and set(state["streams"]) == {"s1", "s2"}
# clips of the next stream and of other recordings are not counted as clips of the first one
assert set(x["clips"]) == {"c1"} and "c2" in state["streams"]["s2"]["clips"]
# an old clip gets its place at a wide look only; a clip that turns out to be of another recording is dropped
y = {"started": T0, "video": {"id": "v1"}, "clips": {i: {"created": T0 + 90, "seen": T0 + 120, "bound": None} for i in ("c1", "c4")}}
f.clips = [{**clip, "vod_offset": 40, "video_id": "v1"}, {**clip, "id": "c4", "vod_offset": 7, "video_id": "older"}]
c2.look_clips(y, f, "7", T0 + 9000, float("inf"), False)
assert y["clips"]["c1"]["bound"] is None and len(y["clips"]) == 2
c2.look_clips(y, f, "7", T0 + 9000, float("inf"), True)
assert y["clips"] == {"c1": {"created": T0 + 90, "seen": T0 + 120, "bound": T0 + 9000}}
f.clips = []
# trouble with one stream does not stop the others or make a gap
real = c2.look_video
def broken(x, sid, *rest):
    if sid == "s1":
        raise t.ApiError(503, "")
    real(x, sid, *rest)
c2.look_video = broken
c2.poll(state, f, ids, T0 + 330)
c2.look_video = real
assert x["misses"] == 1 and state["last"] == T0 + 330
# a poll that failed does not count: the pause becomes a gap; the state survives a restart
f.down = True
try:
    c2.poll(state, f, ids, T0 + 360)
    raise AssertionError("must fail")
except t.ApiError:
    pass
f.down, state = False, json.loads(json.dumps(state))
c2.poll(state, f, ids, T0 + 900)
assert state["gaps"] == [[T0 + 330, T0 + 900]]
# a recording that has left the list is noticed
f.videos = []
c2.poll(state, f, ids, T0 + 960)
assert state["streams"]["s1"]["video"]["gone"] == T0 + 960
state |= {"requests": 1, "most": 1}  # watch() counts these
with contextlib.redirect_stdout(io.StringIO()) as out:
    c2.show(state)
assert "GONE" in out.getvalue() and "s1" not in out.getvalue()

# check 4: where a clip belongs
v = {"id": "v", "created": T0, "length": 1000}
c = {"length": 30.0, "views": 1}
d = {"videos": [v], "clips": [{**c, "id": "a", "video": "v", "offset": 100, "created": T0 + 140},
                              {**c, "id": "b", "video": "", "offset": None, "created": T0 + 500},
                              {**c, "id": "c", "video": "", "offset": None, "created": T0 + 90000},
                              {**c, "id": "d", "video": "h", "offset": 5, "created": T0 + 500}]}
s = c4.sort_out(d)
assert [[x["id"] for x in a] for a in (s["placed"]["v"], s["by_time"]["v"], s["nowhere"], s["other_video"])] == [["a"], ["b"], ["c"], ["d"]]
assert c4.lag(v, s["placed"]["v"][0]) == 10
assert [len(g) for g in c4.groups([{"created": T0}, {"created": T0 + 60}, {"created": T0 + 90000}])] == [2, 1]
# a pass sees only a part of the clips: the next one adds to the file and loses nothing
class Part:
    clips = ["1", "2"]

    def every(self, path, **p):
        return [] if path == "videos" else [{"id": i, "video_id": "v", "vod_offset": 1, "duration": 30.0,
                                             "created_at": t.rfc(T0), "view_count": 1} for i in self.clips]

    def get(self, path, **p):
        return {"data": []}


c4.OUT, c4.own_api = Path(tempfile.mkdtemp()), Part
with contextlib.redirect_stdout(io.StringIO()):
    c4.get(Part(), "7", "К2", 720)
    Part.clips = ["2", "3"]
    c4.get(Part(), "7", "К2", 720)
assert [x["id"] for x in json.loads((c4.OUT / "К2.json").read_text(encoding="utf-8"))["clips"]] == ["1", "2", "3"]

print("twitch api, check 2 and check 4 tests ok")
