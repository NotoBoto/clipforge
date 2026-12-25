"""Tests of the Twitch client, of checks 2 and 4 and of step 5.4 without the network: python stage01/common/test_twitch_api.py"""
import contextlib
import importlib.util
import io
import json
import os
import socket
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

now, sleeps, script, asked, refuse = [1_800_000_000.0], [], [], [], []


def sleep(s):
    sleeps.append(s)
    now[0] += s


def urlopen(req, timeout):
    asked.append(req.full_url)
    if req.full_url == t.TOKEN_URL:
        if refuse:
            raise urllib.error.HTTPError(req.full_url, refuse[0], "", {}, io.BytesIO(b'{"message": "invalid client secret"}'))
        body, headers = {"access_token": TOKEN}, {}
    else:
        status, body, headers = script.pop(0)
        if status is None:
            raise body or urllib.error.URLError("down")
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



def fails(answers: list, status):
    """The answers come in this order, the request must end in an error, and all of them must be used."""
    script[:] = answers
    try:
        api.get("streams")
    except t.ApiError as e:
        assert e.status == status and not script and SECRET not in str(e) and TOKEN not in str(e), e
        return str(e)
    raise AssertionError("must fail")


OK = (200, {"data": []}, {})
# a pause before every request
sleeps.clear()
script[:] = [OK, OK]
api.get("streams"), api.get("streams")
assert len([s for s in sleeps if s >= 0.2]) >= 2  # a number, not PAUSE: PAUSE = 0 must fail
# 5xx is repeated with a growing pause; 503 once only
sleeps.clear()
script[:] = [(500, {}, {}), (502, {}, {}), OK]
api.get("streams")
assert not script and 2 in sleeps and 4 in sleeps
script[:] = [(503, {}, {}), OK]
api.get("streams")
assert not script
fails([(503, {}, {})] * 2, 503)
fails([(500, {}, {})] * t.TRIES, 500)
# the text of an exception may hold the token ("Invalid header value ..."): only its type gets out
assert "ValueError" in fails([(None, ValueError("Invalid header value " + TOKEN), {})] * t.TRIES, None)
# a refused key: an error at once, without the key in it
for status in (400, 403):
    refuse[:], api.token = [status], ""
    fails([], status)
refuse.clear()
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


# channels taken out of the check are not even asked about
t.labels = lambda: {"К1": "https://x/One", "К7": "https://x/two", "К1-З1": "https://x/3"}
script[:] = [(200, {"data": [{"id": "11", "login": "one"}]}, {})]
assert t.channels(api) == {"11": "К1"} and "two" not in asked[-1]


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

# clips that appear after the short window are found by a wide look, with a recording or without
y = {"started": T0, "video": None, "clips": {}}
f.clips = [clip]
c2.look_clips(y, f, "7", T0 + 90 + 7200, float("inf"), False)
assert not y["clips"]
c2.look_clips(y, f, "7", T0 + 90 + 7200, float("inf"), True)
assert set(y["clips"]) == {"c1"}

# watch() itself, on a state file of its own
c2.OUT = Path(tempfile.mkdtemp())
c2.STATE, c2.time = c2.OUT / "state.json", t.time
c2.ONE_COPY = 0  # any free port: the real watcher may be running


class Api(Fake):
    requests, lowest, limit, status = 3, 700, 800, None

    def get(self, path, **p):
        if self.status:
            raise t.ApiError(self.status, "no")
        return super().get(path, **p)


def run_watch(hours) -> str:
    with contextlib.redirect_stdout(io.StringIO()) as out:
        c2.watch(hours)
    return out.getvalue()


g = Api()
g.live, g.videos, g.clips = [stream], [video], [clip]
c2.Twitch, c2.channels = lambda: g, lambda api: {"7": "К2"}
now[0] = T0 + 100
run_watch(0.05)
one = json.loads(c2.STATE.read_text(encoding="utf-8"))
assert one["polls"] == 3 and one["streams"]["s1"]["first_live"] == T0 + 100
# started again an hour later: the file is read, the old stream goes on, the pause is a gap
now[0] += 3600
run_watch(0.05)
two = json.loads(c2.STATE.read_text(encoding="utf-8"))
assert two["polls"] == 6 and two["streams"]["s1"]["first_live"] == T0 + 100 and two["gaps"] == [[one["last"], one["last"] + 3660]]
# a channel taken out of the check: its stream is left as it was, not "ended"
gone = json.loads(json.dumps(two))
c2.poll(gone, g, {}, two["last"] + 60)
assert gone["streams"] == two["streams"]
# a failed write is told, the watch goes on, and the next write has it all
real_write, left = c2.write_json, [1]
def write(path, data):
    if left:
        left.pop()
        raise PermissionError
    real_write(path, data)
c2.write_json = write
assert "state not written: PermissionError" in run_watch(0.05)
assert json.loads(c2.STATE.read_text(encoding="utf-8"))["polls"] == 9
# the network is down: errors are counted and the watch goes on; a refused key ends it at once
g.status = 500
run_watch(0.05)
assert json.loads(c2.STATE.read_text(encoding="utf-8"))["errors"] == 3
for g.status in (400, 401, 403):
    before = now[0]
    try:
        run_watch(1)
        raise AssertionError("must stop")
    except SystemExit as e:
        assert e.code == 1 and now[0] == before
# the second copy does not start
with contextlib.closing(socket.socket()) as busy:
    busy.bind(("127.0.0.1", 0))
    c2.ONE_COPY = busy.getsockname()[1]
    try:
        c2.watch(0.01)
        raise AssertionError("must stop")
    except SystemExit as e:
        assert e.code == "already watching"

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
    clips, video = ["1", "2"], "v"

    def every(self, path, **p):
        return [] if path == "videos" else [{"id": i, "video_id": self.video, "vod_offset": 1 if self.video else None, "duration": 30.0,
                                             "created_at": t.rfc(T0), "view_count": 1} for i in self.clips]

    def get(self, path, **p):
        return {"data": []}


c4.OUT, c4.own_api = Path(tempfile.mkdtemp()), Part
with contextlib.redirect_stdout(io.StringIO()):
    c4.get(Part(), "7", "К2", 720)
    Part.clips, Part.video = ["2", "3"], ""  # and the recording has gone meanwhile
    c4.get(Part(), "7", "К2", 720)
assert [x["id"] for x in json.loads((c4.OUT / "К2.json").read_text(encoding="utf-8"))["clips"]] == ["1", "2", "3"]
# the place that was known is not lost with the recording
assert [(x["video"], x["offset"]) for x in json.loads((c4.OUT / "К2.json").read_text(encoding="utf-8"))["clips"]] == [("v", 1), ("v", 1), ("", None)]
Part.clips = [str(i) for i in range(c4.CAP)]
with contextlib.redirect_stdout(io.StringIO()) as out:
    c4.get(Part(), "7", "К2", 720)
assert "WARNING: 2 windows" in out.getvalue()

# check 2: a stream that ended during a short restart is marked
state = {"last": T0 + 300, "polls": 1, "requests": 1, "most": 1, "gaps": [[T0 + 100, T0 + 170]], "streams": {
    "1": {"channel": "К1", "started": T0, "first_live": T0, "last_live": T0 + 100, "offline": T0 + 171, "video": None, "clips": {}}}}
for start, marked in ((T0 + 100, True), (T0 + 180, False)):
    state["streams"]["1"].update(last_live=start, offline=start + 71)
    with contextlib.redirect_stdout(io.StringIO()) as out:
        c2.show(state)
    assert ("IN A GAP" in out.getvalue()) is marked

# step 5.4: a refusal is asked again, an answer is not; "last" means the last run
sys.path.insert(0, str(ROOT / "check05_video"))
import muted  # noqa: E402

muted._selfcheck()
muted.FILE, muted.labels, calls = Path(tempfile.mkdtemp()) / "muted.json", dict, []
good = {"muted": True, "created": "", "length": 3600, "age_h": 1.0}


def run_last(ids, answer) -> dict:
    calls.clear()
    muted.last_ones = lambda: [("К1", i) for i in ids]
    muted.ask = lambda i: calls.append(i) or answer
    with contextlib.redirect_stdout(io.StringIO()):
        try:
            muted.main(["last"])
        except SystemExit as e:
            assert "two refusals" in e.code
    return json.loads(muted.FILE.read_text(encoding="utf-8"))


run_last(["1", "2", "3"], {"why": "refused: timed out"})
assert calls == ["1", "2"]
run_last(["1", "2", "3"], good)
assert calls == ["1", "2", "3"]
done = run_last(["3", "4"], good)
assert calls == ["4"] and [i for i, x in done.items() if x["last"]] == ["3", "4"] and "why" not in done["1"]

print("twitch api, check 2, check 4 and step 5.4 tests ok")
