"""Tests of check 17 without the network: python stage01/check17_zernio_direct/test_check17.py
The transport, the browser, the clock, the video, the folders and labels.json are replaced; nothing leaves the machine."""
import contextlib
import copy
import io
import json
import sys
import tempfile
import uuid
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run  # noqa: E402

c16 = run.c16
KEY = "fake-" + uuid.uuid4().hex  # made here: no real key is ever near the tests
NAME = "expected_" + uuid.uuid4().hex[:6]
tmp = Path(tempfile.mkdtemp())
c16.SECRETS_DIR, run.OUT = tmp / "secrets", tmp / "data"
c16.OUT = tmp / "never"  # nothing of check 17 may land in the folder of check 16
c16.SECRETS_DIR.mkdir()
assert all(tmp in p.parents for p in (run.state_path(), *run.marks()))  # the real state and marks are out of reach
(c16.SECRETS_DIR / "zernio.json").write_text(json.dumps({"api_key": KEY}), encoding="utf-8")
c16.labels = lambda: {c16.ACCOUNT_LABEL: "@" + NAME}
opened = []
c16.OPEN = opened.append
c16.BROWSERS = [(sys.executable, "--inprivate")]

now = [1_800_000_000.0]
sleeps = []


def sleep(s):
    sleeps.append(s)
    now[0] += s


run.SLEEP, run.CLOCK = sleep, lambda: now[0]


def fake_video(counter=1234, content=b"not a video"):
    run.OUT.mkdir(exist_ok=True)
    path = run.OUT / f"bars_{counter}.mp4"
    path.write_bytes(content)
    return path, counter


real_make_video, run.make_video = run.make_video, fake_video

sent = []  # every request that reached the "network"
replies = {}  # (method, path without the query) -> (status, answer), an exception, or a list of them in order


def transport(method, url, headers, data, timeout=None):
    sent.append((method, url, dict(headers), data))
    if (method, url) == ("POST", run.API + "/posts"):
        assert run.mark_path().exists(), "the mark must be on the disk before the POST"
    reply = replies.get((method, url.split("?")[0].removeprefix(run.API)), (200, {"id": "some_id_1"}))
    if isinstance(reply, list):
        reply = reply.pop(0) if len(reply) > 1 else reply[0]
    if isinstance(reply, BaseException):
        raise reply
    return reply[0], {"X-RateLimit-Remaining": "59"}, json.dumps(reply[1]).encode()


run.TRANSPORT = transport


def cli(*argv) -> tuple[int, str]:
    buf = io.StringIO()
    with contextlib.redirect_stdout(buf), contextlib.redirect_stderr(buf):
        code = run.main(list(argv))
    return code, buf.getvalue()


def way(start: int) -> list:
    return [(s[0], s[1].removeprefix(run.API)) for s in sent[start:]]


def posts() -> int:
    return way(0).count(("POST", "/posts"))


def on_disk() -> str:
    return "".join(p.read_text(encoding="utf-8") for p in run.OUT.rglob("*.json"))


# ── nothing without --confirm ────────────────────────────────────────────────
for cmd in run.COMMANDS:
    code, out = cli(cmd)
    assert code == 0 and "ничего не отправлено" in out and sent == [], (cmd, out)
assert cli("send", "--publish-to-everyone")[0] == 0 and sent == []

# ── 17.4 ─────────────────────────────────────────────────────────────────────
LINK = "https://login.invalid/auth?state=" + uuid.uuid4().hex
PROBE = {"id": "prof_778899", "name": "probe-aa11bb22", "effectiveContentRetention": "none"}
PAGE = {"nextCursor": None, "hasMore": False}
replies[("GET", run.API_V1 + "/connect/tiktok")] = (200, {"authUrl": LINK, "state": "prof_778899-1.posting-ct_aa11"})
state_file = run.state_path()
for rows, page, text in (([], PAGE, "профилей пробы: 0"), ([PROBE, {**PROBE, "id": "p2"}], PAGE, "профилей пробы: 2"),
                         ([{**PROBE, "name": "main"}], PAGE, "профилей пробы: 0"),
                         ([{**PROBE, "effectiveContentRetention": "standard"}], PAGE, "не режим без хранения"),
                         ([PROBE], {"hasMore": True}, "неполный"), ([PROBE], None, "неполный"), (None, PAGE, "неполный")):
    replies[("GET", "/profiles")] = (200, {"data": rows, "pagination": page})
    n = len(sent)
    code, out = cli("connect", "--confirm")
    assert code == 1 and text in out and way(n) == [("GET", "/profiles")] and not state_file.exists(), out
replies[("GET", "/profiles")] = (200, {"data": [{**PROBE, "name": "main", "id": "p0"}, PROBE], "pagination": PAGE})
n = len(sent)
code, out = cli("connect", "--confirm")
assert code == 0 and "ДО СОГЛАСИЯ" in out, out
assert way(n) == [("GET", "/profiles"), ("GET", run.API_V1 + "/connect/tiktok?profileId=prof_778899&scopes=posting")]
assert opened == [[sys.executable, "--inprivate", LINK]] and LINK not in out + on_disk() and "ct_aa11" not in on_disk()

# ── 17.5 ─────────────────────────────────────────────────────────────────────
account = {"id": "acc_112233", "platform": "tiktok", "status": "connected", "username": NAME.upper(),
           "requestedScopeAreas": ["posting"], "permissions": ["user.info.basic", "video.publish"]}


def check_stops(rows, text):
    replies[("GET", "/accounts")] = (200, {"data": rows})
    code, out = cli("check", "--confirm")
    assert code == 1 and text in out and "accountId" not in state_file.read_text(encoding="utf-8"), out


def check_passes():
    replies[("GET", "/accounts")] = (200, {"data": [account]})
    n = len(sent)
    code, out = cli("check", "--confirm")
    assert code == 0 and "аккаунт: совпал" in out and len(sent) == n + 1, out
    assert NAME not in out + on_disk() and NAME.upper() not in out + on_disk() and "acc_112233" not in out + on_disk()


check_passes()  # and an account that stops matching does not stay in the state
check_stops([], "аккаунтов у профиля пробы: 0")
check_stops([account, account], "нужен ровно один")
check_stops([{**account, "username": "another_one"}], "не совпал")
check_stops([{**account, "platform": "instagram"}], "не ожидаемый")
check_stops([{**account, "status": "disconnected"}], "не connected")
check_stops([{**account, "permissions": None}], "сверить их нечем")
check_stops([{**account, "permissions": ["video.publish", "message.list.send"]}], "message.list.send")
check_stops([{**account, "requestedScopeAreas": None}], "запрошенные области")
code, out = cli("prepare", "--confirm")
assert code == 1 and "нет сверенного аккаунта" in out
check_passes()

# ── 17.6 and condition 6 ─────────────────────────────────────────────────────
MEDIA = "https://media.invalid/files/" + uuid.uuid4().hex + ".mp4"
PUT = "https://storage.invalid/put?signature=" + uuid.uuid4().hex
replies[("POST", "/media/uploads")] = (201, {"id": "upl_998877", "uploadUrl": PUT, "url": MEDIA})
replies[("POST", "/media/uploads/upl_998877/complete")] = (200, {"id": "upl_998877", "url": MEDIA})
DIRECT = {"canPublish": True, "alreadyPostedToday": None, "reason": "Business account, no daily limit."}


def verdict(direct=DIRECT, **over) -> tuple:
    return 200, {"valid": True, "issues": [], "destinations": [
        {"platform": "tiktok", "accountId": "acc_112233", "tiktokDirectPost": direct}], **over}


BAD_VERDICTS = [
    (verdict(valid=False), "valid не true"), (verdict(valid="true"), "valid не true"), (verdict(valid=1), "valid не true"),
    (verdict(issues=[{"severity": "warning", "code": "c", "message": "see " + MEDIA}]), "замечания"),
    (verdict(issues=None), "замечания"), (verdict(destinations=[]), "не ровно одно"), (verdict(destinations=None), "не ровно одно"),
    (verdict(destinations=["x"]), "не ровно одно"), (verdict(destinations=verdict()[1]["destinations"] * 2), "не ровно одно"),
    *((verdict(x), "не объект") for x in (True, False, None, "yes", [DIRECT])),
    *((verdict({**DIRECT, "canPublish": x}), "canPublish не true") for x in (False, None, "true", 1)),
    *((verdict({**DIRECT, "reason": x}), "reason — не текст") for x in (None, "", " ", ["x"])),
    (verdict({**DIRECT, "reason": "Draft (Creator Inbox) — not subject to the daily limit."}), "черновиком"),
    (verdict({**DIRECT, "reason": "saved as DRAFT"}), "черновиком"),
    ((200, None), "valid не true"), ((200, []), "valid не true"),
    ((400, {"error": {"code": "unknown_field", "message": "bad", "requestId": "req_1"}}), "unknown_field"),
    ((503, {}), "ответ 503"), (TimeoutError("t " + MEDIA), "ответа нет")]
for reply, text in BAD_VERDICTS:
    replies[("POST", "/posts/validations")] = reply
    code, out = cli("prepare", "--confirm")
    assert code == 1 and text in out and MEDIA not in out and "acc_112233" not in out and "req_1" not in out, (text, out)
    n = len(sent)
    code, out = cli("send", "--confirm", "--publish-to-everyone", "--clip", "1234")  # a body that did not pass is never sent
    assert code == 1 and "17.6 не пройдена" in out and len(sent) == n, out
replies[("POST", "/posts/validations")] = verdict({**DIRECT, "canPublish": False})
assert '"reason": "Business account, no daily limit."' in cli("prepare", "--confirm")[1]  # the answer to decide by
STORE = ("PUT", PUT.split("?")[0])
for place, reply in ((STORE, (403, {})), (STORE, OSError("x")), (("POST", "/media/uploads"), (201, {"id": "u"}))):
    good = replies.get(place)
    replies[place] = reply
    n = len(sent)
    assert cli("prepare", "--confirm")[0] == 1 and ("POST", "/posts/validations") not in way(n)
    replies.pop(place) if good is None else replies.update({place: good})

replies[("POST", "/posts/validations")] = verdict()
n = len(sent)
code, out = cli("prepare", "--confirm")
assert code == 0 and "«Проверка видео 1234»" in out and str(run.OUT / "bars_1234.mp4") in out, out
assert "Номер ролика: 1234" in out and "--clip 1234" in out and f"reason: «{DIRECT['reason']}»" in out, out
assert way(n) == [("POST", "/media/uploads"), ("PUT", PUT), ("POST", "/media/uploads/upl_998877/complete"),
                  ("POST", "/posts/validations")]
assert "Authorization" not in sent[n + 1][2] and sent[n + 1][3] == b"not a video"  # the key does not go to the storage
BODY = json.loads(sent[n + 3][3])
assert BODY == {"content": "Проверка видео 1234", "mediaItems": [{"type": "video", "url": MEDIA}], "platforms": [
    {"platform": "tiktok", "accountId": "acc_112233", "platformOptions": {
        "draft": False, "privacyLevel": "PUBLIC_TO_EVERYONE", "allowComment": False, "allowDuet": False, "allowStitch": False,
        "contentPreviewConfirmed": True, "expressConsentGiven": True}}], "publishNow": True}
prepared_state = state_file.read_text(encoding="utf-8")

# ── condition 5: the gate itself ─────────────────────────────────────────────
HEAD = {"Idempotency-Key": "k"}


def refused(change=lambda b: None, path="/posts", headers=HEAD) -> str:
    body = copy.deepcopy(BODY)
    body = change(body) or body
    n = len(sent)
    try:
        run.call("t", "POST", path, body, headers)
    except run.Stop as e:
        assert len(sent) == n and not run.mark_path().exists()
        return str(e)
    raise AssertionError("not refused")


def options(b):
    return b["platforms"][0]["platformOptions"]


assert "нет флага" in refused()
run.PUBLISH = True
run.check_call("POST", "/posts", BODY, HEAD)
for change in (lambda b: options(b).update(draft=True), lambda b: options(b).pop("draft"), lambda b: options(b).update(draft=0),
               lambda b: options(b).update(privacyLevel="SELF_ONLY"), lambda b: options(b).update(allowComment=True),
               lambda b: options(b).update(allowDuet=True), lambda b: options(b).update(allowStitch=True),
               lambda b: options(b).pop("expressConsentGiven"), lambda b: options(b).update(isAdsOnly=True),
               lambda b: b.update(publishNow=1), lambda b: b.update(scheduledFor="2027-01-01T00:00:00Z"),
               lambda b: b.update(content="Проверка видео 1235"), lambda b: b.update(content=b["content"] + " #x"),
               lambda b: b["platforms"].append(b["platforms"][0]), lambda b: b["platforms"][0].update(accountId="acc_other"),
               lambda b: b["mediaItems"][0].update(url="https://media.invalid/other.mp4"), lambda b: [b], lambda b: {"x": 1}):
    for path in ("/posts", "/posts/validations"):
        text = refused(change, path)
        assert "отличается от эталона" in text and "хэш тела" in text, text
assert "Idempotency-Key" in refused(headers={})
assert "не на один из двух" in refused(path="/posts/abc/retries") and "не из списка" in refused(path="/posts/abc/retries")
assert "не на один из двух" in refused(path="/media/uploads")
(run.OUT / "bars_1234.mp4").write_bytes(b"another video")
assert "хэш файла" in refused()
(run.OUT / "bars_1234.mp4").unlink()
assert "хэш файла" in refused()
fake_video()
for change, text in ((lambda s: s["prepared"].update(bodyHash="0"), "хэш тела"), (lambda s: s["prepared"].pop("valid"), "17.6 не пройдена"),
                     (lambda s: s.pop("prepared"), "нет сверенного"), (lambda s: s.pop("accountId"), "нет сверенного")):
    st = json.loads(prepared_state)
    change(st)
    run.write_json(state_file, st)
    assert text in refused()
state_file.write_text(prepared_state, encoding="utf-8")
for method, path, base in (("GET", "/posts", run.API), ("POST", "/posts/abc/retries", run.API), ("POST", "/profiles", run.API),
                           ("PATCH", "/posts/abc", run.API), ("GET", "/accounts", run.API_V1), ("POST", "/posts", run.API_V1)):
    n = len(sent)
    try:
        run.call("t", method, path, base=base)
        raise AssertionError("not refused")
    except run.Stop:
        assert len(sent) == n
run.PUBLISH = False

# ── 17.8: stops before the POST do not use the exception ─────────────────────
SEND = ("send", "--confirm", "--publish-to-everyone", "--clip", "1234")
LIMITS = (200, {"canPostMore": True, "privacyLevels": [{"value": "PUBLIC_TO_EVERYONE"}]})
n = len(sent)
for argv in (SEND[:3], (*SEND[:4], "5678"), (*SEND[:4], ""), (*SEND[:4], "123")):  # the yes was for another clip, or no clip named
    code, out = cli(*argv)
    assert code == 1 and "отказ" in out and "подготовлен ролик 1234" in out and "закройте его СЕЙЧАС" in out and len(sent) == n, out
newer = json.loads(prepared_state)  # `prepare` ran once more after the yes: everything in the state agrees, only the clip is new
newer["prepared"].update(counter=5678, file="bars_5678.mp4")
(run.OUT / "bars_5678.mp4").write_bytes(b"not a video")
newer["prepared"]["bodyHash"] = run.body_hash(run.reference(newer["prepared"], newer["accountId"]))
run.write_json(state_file, newer)
code, out = cli(*SEND)
assert code == 1 and "подготовлен ролик 5678" in out and len(sent) == n, out
state_file.write_text(prepared_state, encoding="utf-8")
for argv in (("send",), SEND):  # what will be published is in the list, with --confirm or without
    replies[("GET", "/accounts/acc_112233/publishing-limits")] = (200, None)
    out = cli(*argv)[1]
    assert "«Проверка видео 1234»" in out and "bars_1234.mp4" in out and DIRECT["reason"] in out, out
real_record, n = run.record, len(sent)
run.record = lambda name, data: (_ for _ in ()).throw(OSError("disk"))
code, out = cli(*SEND)
assert code == 1 and "остановка: OSError" in out and len(sent) == n + 1, out  # before the POST a failed write still stops
run.record = real_record
n = len(sent)
code, out = cli("send", "--confirm", "--clip", "1234")  # no flag of its own: refused before the first call
assert code == 1 and "нет флага" in out and "закройте его СЕЙЧАС" in out and len(sent) == n, out
for bad in ({**LIMITS[1], "canPostMore": False}, {**LIMITS[1], "canPostMore": None}, {**LIMITS[1], "privacyLevels": None},
            {**LIMITS[1], "privacyLevels": [{"value": "SELF_ONLY"}]}, None):
    replies[("GET", "/accounts/acc_112233/publishing-limits")] = (200, bad)
    n = len(sent)
    code, out = cli(*SEND)
    assert code == 1 and "закройте его СЕЙЧАС" in out and len(sent) == n + 1, out
replies[("GET", "/accounts/acc_112233/publishing-limits")] = LIMITS
for reply, text in BAD_VERDICTS:
    replies[("POST", "/posts/validations")] = reply
    code, out = cli(*SEND)
    assert code == 1 and text in out and "закройте его СЕЙЧАС" in out and MEDIA not in out, out
replies[("POST", "/posts/validations")] = verdict()
# an answer that passes condition 6 but is not the one the user was shown in 17.6
for other in ({**DIRECT, "reason": "Queued for later."}, {**DIRECT, "note": "x"}):
    replies[("POST", "/posts/validations")] = verdict(other)
    code, out = cli(*SEND)
    assert code == 1 and "изменился после шага 17.6" in out and "закройте его СЕЙЧАС" in out and posts() == 0, out
    assert DIRECT["reason"] in out.split("стало")[0] and str(list(other.values())[-1]) in out.split("стало")[1]  # both are printed
st = json.loads(prepared_state)
del st["prepared"]["direct"]
run.write_json(state_file, st)
replies[("POST", "/posts/validations")] = verdict()
assert "изменился после шага 17.6" in cli(*SEND)[1] and posts() == 0  # nothing saved: nothing to compare with
state_file.write_text(prepared_state, encoding="utf-8")
assert not run.mark_path().exists()
real_open, run.open = open, lambda *a, **k: (_ for _ in ()).throw(PermissionError("no"))
code, out = cli(*SEND)  # the mark cannot be written: no POST
assert code == 1 and "не записалась" in out and "закройте его СЕЙЧАС" in out and posts() == 0, out
del run.open

replies[("POST", "/posts/validations")] = verdict({**DIRECT, "alreadyPostedToday": False})  # changes by itself: not compared

# ── 17.8: after the POST ─────────────────────────────────────────────────────
URL = "https://www.tiktok.com/@" + NAME + "/video/7000000000000000001"


def answer(status, **leg) -> tuple:
    return 200, {"id": "post_334455", "status": status, "platforms": [
        {"id": "leg_1", "platform": "tiktok", "status": status, "platformPostId": None, "platformPostUrl": None,
         "publishedAt": None, "error": None, "deferral": None, **leg}]}


def attempt(create, *reads) -> tuple[int, str, list, list]:
    """One `send` from the prepared state as if the exception were still there; always at most one POST."""
    run.mark_path().unlink(missing_ok=True)  # only the tests delete it
    state_file.write_text(prepared_state, encoding="utf-8")
    replies[("POST", "/posts")] = create
    replies[("GET", "/posts/post_334455")] = list(reads) or [answer("scheduled")]
    sleeps.clear()
    n = len(sent)
    code, out = cli(*SEND)
    calls = way(n)
    assert calls[:3] == [("GET", "/accounts/acc_112233/publishing-limits?mediaType=video"), ("POST", "/posts/validations"),
                         ("POST", "/posts")] and calls.count(("POST", "/posts")) == 1 and len(calls) <= 8, calls
    assert run.mark_path().exists() and "post_334455" not in run.mark_path().read_text(encoding="utf-8")
    for secret in (KEY, NAME, "tiktok.com", MEDIA, "acc_112233", "post_334455", "7000000000000000001"):
        assert secret not in out and secret not in on_disk(), secret
    assert URL not in state_file.read_text(encoding="utf-8")
    assert "ПРЕДЕЛ" in out.split("post_create")[0] and "Traceback" not in out  # said before the POST
    again = len(sent)  # whatever happened, there is no second POST
    code2, out2 = cli(*SEND)
    assert code2 == 1 and "исключение уже использовано" in out2 and len(sent) == again, out2
    return code, out, calls[3:], list(sleeps)


ACT = "закройте аккаунт TikTok, не дожидаясь предела"
for failure in (TimeoutError("t"), ConnectionResetError("r"), KeyboardInterrupt(), (503, {"error": {"code": "x"}}), (500, None),
                (422, {"error": {"code": "account_restricted"}}), (302, {}), (202, {"status": "scheduled"}), (202, None)):
    code, out, rest, slept = attempt(failure)  # no id of the record: no reads
    assert code == 1 and ACT in out and "revoke" in out and rest == [] and slept == [], out
WAIT = {"reason": "tiktok_daily_cap", "queuePosition": 1, "estimatedPublishAt": "2026-12-25T10:00:00Z"}
for bad, text in ((answer("scheduled", deferral=WAIT), "tiktok_daily_cap"), (answer("scheduled", deferral={}), "опубликуется само"),
                  (answer("scheduled", hold={"reason": "account_parked"}), "account_parked"),
                  (answer("failed", error={"message": "bad " + URL}), "не удалась"), (answer("cancelled"), "не удалась")):
    code, out, rest, slept = attempt((202, bad[1]))  # in the answer to the POST itself
    assert code == 1 and text in out and ACT in out and rest == [] and slept == [], out
    code, out, rest, slept = attempt((202, answer("scheduled")[1]), answer("publishing"), bad)  # and in a read
    assert code == 1 and text in out and ACT in out and len(rest) == 2 and slept == [30, 30], out

LIVE = answer("published", platformPostId="7000000000000000001", publishedAt="2026-12-24T10:00:20Z")
DONE = answer("published", platformPostId="7000000000000000001", platformPostUrl=URL)
code, out, rest, slept = attempt((202, answer("scheduled")[1]), answer("publishing"), LIVE, DONE)  # the good way
assert code == 0 and "вернул published." in out and "и сразу отзыв доступа" in out, out
assert rest == [("GET", "/posts/post_334455")] * 3 and slept == [30, 30, 120]
assert "адрес: нет, platformPostId: есть" in out and "адрес: есть" in out and "2026-12-24T10:00:20Z" in out
assert [json.loads(s[3]) for s in sent[-6:] if s[0] == "POST"] == [BODY, BODY]  # what was checked is what was sent
code, out, rest, slept = attempt((202, answer("scheduled")[1]), LIVE)
assert code == 0 and "адрес за 10 минут не пришёл" in out and len(rest) == 5 and slept == [30, 30, 120, 120, 300], out
code, out, rest, slept = attempt((202, answer("scheduled")[1]))
assert code == 1 and "не вернул published" in out and ACT in out and len(rest) == 5, out
code, out, rest, slept = attempt((202, answer("scheduled")[1]), TimeoutError("t"), (503, None), (200, None), DONE)
assert code == 0 and len(rest) == 4, out  # a failed or empty read is not repeated and does not end the reads
run.SLEEP = lambda s: (_ for _ in ()).throw(KeyboardInterrupt())
code, out, rest, slept = attempt((202, answer("scheduled")[1]))
assert code == 1 and ACT in out and rest == [], out
run.SLEEP = sleep

# ── the id of the record and the outcome survive a failed write or print ─────
CREATED = (202, answer("scheduled")[1])


def saved_id():
    return json.loads(state_file.read_text(encoding="utf-8")).get("post", {}).get("id")


def failing_record(error, seen):
    def record(name, data):
        if name == "post_create":
            seen.append(saved_id())  # what is in the state at the moment of the failure
            raise error
        real_record(name, data)
    return record


for error, create, code_expected, reads in ((OSError("disk"), CREATED, 0, 1), (KeyboardInterrupt(), CREATED, 1, 0),
                                            (OSError("disk"), (503, CREATED[1]), 1, 0)):
    seen = []
    run.record = failing_record(error, seen)
    code, out, rest, slept = attempt(create, DONE)
    assert code == code_expected and len(rest) == reads and seen == [saved_id()] == ["post_334455"], (out, seen)
    assert isinstance(error, KeyboardInterrupt) or "ответ не записался на диск (OSError)" in out, out
run.record = failing_record(OSError("disk"), [])
code, out, rest, slept = attempt(TimeoutError("t"))
assert code == 1 and "исход не записался" in out and "ответа нет (TimeoutError)" in out and ACT in out, out
run.record = real_record
real_save, failures = run.save_state, [PermissionError("busy")]


def save_once_failing(st):
    if "post" in st and failures:
        raise failures.pop()
    real_save(st)


run.save_state = save_once_failing
code, out, rest, slept = attempt(CREATED, DONE)
assert code == 0 and "идентификатор записи не записался" in out and saved_id() == "post_334455", out
failures.append(PermissionError("busy"))
code, out, rest, slept = attempt((202, answer("scheduled", deferral=WAIT)[1]))  # the second write does not wait for a read
assert code == 1 and rest == [] and saved_id() == "post_334455", out
run.save_state = real_save


class Closed(io.StringIO):
    """An output that closes when a line with `at` comes."""
    def __init__(self, at, error):
        super().__init__()
        self.at, self.error, self.closed_now = at, error, False

    def write(self, s):
        self.closed_now = self.closed_now or self.at in s
        if self.closed_now:
            raise self.error
        return super().write(s)


def closed_output(at, error, create, *reads, err=None) -> tuple[int, str, list]:
    run.mark_path().unlink(missing_ok=True)
    state_file.write_text(prepared_state, encoding="utf-8")
    replies[("POST", "/posts")], replies[("GET", "/posts/post_334455")] = create, list(reads)
    n, err = len(sent), err or io.StringIO()
    with contextlib.redirect_stdout(Closed(at, error)), contextlib.redirect_stderr(err):
        code = run.main(list(SEND))
    return code, err.getvalue(), way(n)[2:]


for error in (BrokenPipeError("closed"), ValueError("I/O operation on closed file")):
    code, err, rest = closed_output("post_create", error, CREATED, DONE)
    assert code == 0 and saved_id() == "post_334455" and "вернул published" in err and len(rest) == 2, err
    assert "post_334455" not in err and URL not in err
    code, err, rest = closed_output("post_create", error, CREATED, answer("failed"))
    assert code == 1 and "не удалась" in err and ACT in err and saved_id() == "post_334455", err
    code, err, rest = closed_output("ПРЕДЕЛ", error, CREATED)  # the limit was not seen: no POST
    assert code == 1 and rest == [] and not run.mark_path().exists() and "закройте его СЕЙЧАС" in err, err
code, err, rest = closed_output("post_create", OSError("o"), CREATED, DONE, err=Closed("", OSError("e")))
assert code == 0 and saved_id() == "post_334455" and len(rest) == 2  # both outputs closed: the work goes on
attempt(CREATED, DONE)  # leaves the mark for the tests below

# ── 17.10 ────────────────────────────────────────────────────────────────────
OFF = ("DELETE", "/accounts/acc_112233?purge=true")
DEL, HIDE = ("DELETE", "/posts/post_334455"), ("POST", "/posts/post_334455/hide")
base = {k: v for k, v in json.loads(prepared_state).items()}
replies[("DELETE", "/accounts/acc_112233")] = (202, {"id": "job_1", "status": "queued", "result": None})
old_check16_state = c16.state_path()
old_check16_state.write_text("{}", encoding="utf-8")


def revoke(state, expect, code_expected=0) -> str:
    run.write_json(state_file, state)
    n = len(sent)
    code, out = cli("revoke", "--confirm")
    assert code == code_expected and way(n) == expect, (out, way(n))
    assert state_file.exists() == bool(code_expected) and run.mark_path().exists() and old_check16_state.exists()
    return out


post = {"id": "post_334455", "status": "scheduled"}
replies[DEL] = (200, {"deleted": True})
revoke({**base, "post": post}, [DEL, OFF])
revoke({**base, "post": {**post, "status": "published"}}, [HIDE, OFF])
replies[DEL] = (400, {"error": {"code": "invalid_resource_state"}})
revoke({**base, "post": post}, [DEL, HIDE, OFF])
for failure in (TimeoutError("t"), (503, None)):  # not a refusal: the record may still wait, hiding would not cancel it
    replies[DEL] = failure
    assert "всё равно выполняется" in revoke({**base, "post": post}, [DEL, OFF])
replies[HIDE] = TimeoutError("t")
revoke({**base, "post": {**post, "status": "published"}}, [HIDE, OFF])
FIND = ("GET", "/accounts?profileId=prof_778899&include=permissions")
revoke({"profileId": "prof_778899"}, [FIND, OFF])
replies[("GET", "/accounts")] = (200, {"data": []})
assert "отключать нечего" in revoke({"profileId": "prof_778899"}, [FIND])
replies[DEL] = (200, {"deleted": True})
replies[("DELETE", "/accounts/acc_112233")] = (503, None)
revoke({**base, "post": post}, [DEL, OFF], 1)  # the disconnect failed: the state stays, a rerun only disconnects
assert "post" not in json.loads(state_file.read_text(encoding="utf-8"))
replies[("DELETE", "/accounts/acc_112233")] = (202, {"status": "queued"})
revoke(json.loads(state_file.read_text(encoding="utf-8")), [OFF])

# the account name is not in labels.json: the revocation works, the texts of the service are not shown or stored
real_labels, c16.labels = c16.labels, lambda: {}
WORDS = "text naming somebody"
replies[DEL] = (400, {"error": {"code": "x", "message": WORDS}})
replies[HIDE] = (200, {"hidden": WORDS})
replies[("DELETE", "/accounts/acc_112233")] = (202, {"status": WORDS})
out = revoke({**base, "post": post}, [DEL, HIDE, OFF])
assert "ВНИМАНИЕ" in out and "labels.json" in out and WORDS not in out + on_disk(), out
replies[("DELETE", "/accounts/acc_112233")] = (503, {"message": WORDS})
out = revoke(base, [OFF], 1)
assert "ответ 503" in out and WORDS not in out + on_disk(), out
run.write_json(state_file, base)
code, out = cli("send")  # only the list: works, the saved text of the service is not shown
assert code == 0 and "«Проверка видео 1234»" in out and DIRECT["reason"] not in out, out
mark = run.mark_path().read_text(encoding="utf-8")
run.mark_path().unlink()
for cmd in ("connect", "check", "prepare", "send"):  # the others still refuse
    n = len(sent)
    code, out = cli(cmd, "--confirm", *SEND[2:] * (cmd == "send"))
    assert code == 1 and "labels.json" in out and len(sent) == n, out
run.mark_path().write_text(mark, encoding="utf-8")
c16.labels = real_labels
replies[("DELETE", "/accounts/acc_112233")] = (202, {"status": WORDS})
assert WORDS in revoke(base, [OFF])  # with the name read the texts are shown again

# ── nothing is sent after the revoke, with the mark or without it ────────────
for cmd in ("connect", "check", "prepare", "send"):
    n = len(sent)
    code, out = cli(cmd, "--confirm", *["--publish-to-everyone"] * (cmd == "send"))
    assert code == 1 and "исключение уже использовано" in out and len(sent) == n, out
run.write_json(state_file, base)
run.PUBLISH = True
try:
    run.call("t", "POST", "/posts", BODY, HEAD)  # the gate knows the mark too, without the check of the command line
    raise AssertionError("not refused")
except run.Stop as e:
    assert "исключение уже использовано" in str(e) and len(sent) == n
try:
    run.use_exception()
    raise AssertionError("the mark was written twice")
except run.Stop:
    pass
run.mark_path().unlink()
state_file.unlink()
code, out = cli(*SEND)  # revoked before any POST: no mark, but no state either
assert code == 1 and "нет сверенного аккаунта" in out and len(sent) == n, out

# ── the second post: comments, duets and stitches on ─────────────────────────
SEND2 = ("send", "--second", "--confirm", "--publish-to-everyone", "--clip", "4321")
PREPARE2 = ("prepare", "--second", "--confirm")
MEDIA2 = "https://media.invalid/files/" + uuid.uuid4().hex + ".mp4"
CHECKS = ("POST", "/posts/validations")
replies[CHECKS] = verdict()
ON = "дуэты и сшивки ВКЛЮЧЕНЫ"


def no_calls(*argv) -> str:
    n = len(sent)
    code, out = cli(*argv)
    assert code == 1 and len(sent) == n, out
    return out


def second_media(url=MEDIA2):
    replies[("POST", "/media/uploads")] = (201, {"id": "upl_665544", "uploadUrl": PUT, "url": url})
    replies[("POST", "/media/uploads/upl_665544/complete")] = (200, {"id": "upl_665544", "url": url})


second_media()
run.make_video = lambda: fake_video(4321, b"the second video")
state_file.write_text(prepared_state, encoding="utf-8")
for argv in (PREPARE2, SEND2):  # not before the first
    assert "отметки первой публикации нет" in no_calls(*argv)

# the state and the mark exactly as the first post leaves them
code, out, rest, slept = attempt(CREATED, DONE)
assert code == 0 and "выключены" in out and ON not in out, out
FIRST_KEY = next(s[2]["Idempotency-Key"] for s in reversed(sent) if s[:2] == ("POST", run.API + "/posts"))
after_first, first_mark = state_file.read_text(encoding="utf-8"), run.marks()[0].read_text(encoding="utf-8")
assert json.loads(after_first)["post"] == {"id": "post_334455", "status": "published"}
assert set(json.loads(after_first)) == {"profileId", "accountId", "prepared", "post"}  # what the code of the first post saved

for argv in (("prepare", "--confirm"), SEND, SEND2[:1] + SEND2[2:], ("connect", "--second", "--confirm"), ("check", "--second", "--confirm")):
    out = no_calls(*argv)
    assert "исключение уже использовано" in out and "с флагом --second" in out, out
    assert (run.NO_FLAG in out) == (argv[0] == "send") and "сразу отзыв" not in out, out
assert "нет сверенного аккаунта" in no_calls(*SEND2)  # the clip of the first is not a clip of the second
for spoil in (lambda s: s.pop("post"), lambda s: s["post"].pop("id"), lambda s: s.pop("prepared")):
    st = json.loads(after_first)
    spoil(st)
    run.write_json(state_file, st)
    assert "записи первой публикации" in no_calls(*PREPARE2)
state_file.write_text(after_first, encoding="utf-8")


def lost(marks, *commands):
    """The marks are lost, the state is not: every command refuses before the network and leaves the state as it was."""
    texts, before = [m.read_text(encoding="utf-8") for m in marks], state_file.read_text(encoding="utf-8")
    for m in marks:
        m.unlink()
    for argv in commands:
        out = no_calls(*argv)
        assert "запись публикации есть в состоянии" in out and (run.NOT_SENT in out) == (argv[0] == "send"), out
        assert state_file.read_text(encoding="utf-8") == before and not any(m.exists() for m in marks)
    for m, text in zip(marks, texts):
        m.write_text(text, encoding="utf-8")


FIRST_MODE = (SEND, ("prepare", "--confirm"), ("connect", "--confirm"), ("check", "--confirm"))
lost(run.marks()[:1], *FIRST_MODE)
for video, url in (((1234, b"other"), MEDIA2), ((4321, b"not a video"), MEDIA2), ((4321, b"the second video"), MEDIA)):
    run.make_video, n = lambda: fake_video(*video), len(sent)
    second_media(url)
    code, out = cli(*PREPARE2)  # the number, the file or the address of the first clip
    assert code == 1 and "ролик первой публикации" in out and CHECKS not in way(n), out
    assert "ролик первой публикации" in no_calls(*SEND2[:-1], str(video[0]))
second_media()
fake_video()
run.make_video = lambda: fake_video(4321, b"the second video")
replies[CHECKS] = verdict({**DIRECT, "canPublish": False})
assert cli(*PREPARE2)[0] == 1 and "17.6 не пройдена" in no_calls(*SEND2)

replies[CHECKS] = verdict()
n = len(sent)
code, out = cli("prepare", "--second")
assert code == 0 and len(sent) == n and ON in out and "вторая публикация" in out, out
code, out = cli(*PREPARE2)
assert code == 0 and ON in out and "--second --clip 4321" in out and "«Проверка видео 4321»" in out and "выключены" not in out, out
BODY2 = json.loads(sent[-1][3])
expected = copy.deepcopy(BODY)
expected["content"], expected["mediaItems"][0]["url"] = "Проверка видео 4321", MEDIA2
options(expected).update(allowComment=True, allowDuet=True, allowStitch=True)
assert way(n)[-1] == CHECKS and json.dumps(BODY2) == json.dumps(expected)  # and nothing else differs
prepared2_state = state_file.read_text(encoding="utf-8")
st = json.loads(prepared2_state)
assert st.pop("prepared2")["bodyHash"] == run.body_hash(expected) and st == json.loads(after_first)  # the first is kept whole
assert run.marks()[0].read_text(encoding="utf-8") == first_mark and not run.marks()[1].exists()

# the gate in the second mode
BODY1, BODY = BODY, BODY2
run.SECOND = run.PUBLISH = True
run.check_call("POST", "/posts", BODY2, HEAD)
for change in (*(lambda b, k=k: options(b).update({k: False}) for k in ("allowComment", "allowDuet", "allowStitch")),
               lambda b: options(b).update(draft=True), lambda b: options(b).update(privacyLevel="SELF_ONLY"),
               lambda b: options(b).update(allowComment=1), lambda b: b.update(content="Проверка видео 1234"), lambda b: BODY1):
    for path in ("/posts", "/posts/validations"):
        assert "отличается от эталона" in refused(change, path)
assert "Idempotency-Key" in refused(headers={})
run.PUBLISH = False
assert "нет флага" in refused()
run.PUBLISH = True
run.marks()[0].unlink()
assert "отметки первой публикации нет" in refused()
run.marks()[0].write_text(first_mark, encoding="utf-8")
run.write_json(state_file, {**json.loads(prepared2_state), "post2": {"id": "post_667788"}})
assert "запись публикации есть в состоянии" in refused()  # the second mark is lost: the gate itself knows the record
state_file.write_text(prepared2_state, encoding="utf-8")
run.SECOND = False
for mark_text in (first_mark, None):  # with the first mark and without it
    if mark_text is None:
        run.marks()[0].unlink()
    n = len(sent)
    try:
        run.call("t", "POST", "/posts", BODY1, HEAD)
        raise AssertionError("not refused")
    except run.Stop as e:
        assert "исключение уже использовано" in str(e) and len(sent) == n
run.marks()[0].write_text(first_mark, encoding="utf-8")
run.PUBLISH = False

assert "нет флага" in no_calls("send", "--second", "--confirm", "--clip", "4321")
for argv in ((*SEND2[:-1], "1234"), SEND2[:4]):
    out = no_calls(*argv)
    assert "подготовлен ролик 4321" in out and run.NOT_SENT in out, out
code, out = cli("send", "--second")
assert code == 0 and "allowComment, allowDuet и allowStitch true" in out and ON in out and "bars_4321.mp4" in out, out


def answer2(status, **leg) -> tuple:
    return 200, {**answer(status, **leg)[1], "id": "post_667788"}


def second(create, *reads) -> tuple[int, str, list]:
    run.marks()[1].unlink(missing_ok=True)  # only the tests delete it
    state_file.write_text(prepared2_state, encoding="utf-8")
    replies[("POST", "/posts")], replies[("GET", "/posts/post_667788")] = create, list(reads) or [answer2("scheduled")]
    n = len(sent)
    code, out = cli(*SEND2)
    calls = way(n)
    assert calls[1:3] == [CHECKS, ("POST", "/posts")] and calls.count(("POST", "/posts")) == 1, calls
    assert run.marks()[1].exists() and run.marks()[0].read_text(encoding="utf-8") == first_mark
    assert json.loads(sent[n + 2][3]) == BODY2 == json.loads(sent[n + 1][3]) and sent[n + 2][2]["Idempotency-Key"] != FIRST_KEY
    before, after = out.split("post_create")[0].split("ПРЕДЕЛ")[1], out.split("post_create")[-1]
    assert ON in before and "все три включены" in before and ON in after and "выключены" not in out, out
    for secret in (KEY, NAME, "tiktok.com", MEDIA2, "acc_112233", "post_334455", "post_667788"):
        assert secret not in out and secret not in on_disk(), secret
    assert json.loads(state_file.read_text(encoding="utf-8"))["post"] == {"id": "post_334455", "status": "published"}
    for argv in (SEND2, SEND, PREPARE2, ("prepare", "--confirm")):  # no third one, in either mode
        assert "исключение уже использовано" in no_calls(*argv)
    run.marks()[0].unlink()  # and none if a mark is lost
    for argv in (SEND2, SEND, PREPARE2, ("prepare", "--confirm")):
        no_calls(*argv)
    run.marks()[0].write_text(first_mark, encoding="utf-8")
    return code, out, calls[3:]


real_open, run.open = open, lambda *a, **k: (_ for _ in ()).throw(PermissionError("no"))
n = posts()
code, out = cli(*SEND2)  # the second mark cannot be written: no POST
assert code == 1 and "не записалась" in out and run.NOT_SENT in out and posts() == n, out
del run.open
for failure in (TimeoutError("t"), (503, None), (202, None)):
    code, out, rest = second(failure)
    assert code == 1 and ACT in out and rest == [] and "3) сразу отзыв" in out and "опишите" not in out, out
run.record = failing_record(KeyboardInterrupt(), [])  # stopped right after the answer: both records are in the state
code, out, rest = second((202, answer2("scheduled")[1]))
st = json.loads(state_file.read_text(encoding="utf-8"))
assert code == 1 and ACT in out and (st["post"]["id"], st["post2"]["id"]) == ("post_334455", "post_667788"), out
run.record = real_record
code, out, rest = second((202, answer2("scheduled")[1]), answer2("failed"))
assert code == 1 and ACT in out and "не удалась" in out, out
code, out, rest = second((202, answer2("scheduled")[1]), answer2("publishing"),
                         answer2("published", platformPostId="7000000000000000001", platformPostUrl=URL))
assert code == 0 and "вернул published." in out and len(rest) == 2, out
assert "опишите сессии список приложений TikTok" in out.split("отзыв доступа")[0] and "сразу отзыв" not in out, out
after_second = json.loads(state_file.read_text(encoding="utf-8"))
lost(run.marks()[1:], SEND2, PREPARE2)
lost(run.marks(), *FIRST_MODE)
only_second = {k: v for k, v in after_second.items() if k != "post"}  # `revoke` removed the first record and then failed
run.write_json(state_file, only_second)
lost(run.marks(), *FIRST_MODE)
assert after_second["post2"] == {"id": "post_667788", "status": "published"}

# the revocation takes both records; the state of the first post alone also fits
HIDE2, DEL2 = ("POST", "/posts/post_667788/hide"), ("DELETE", "/posts/post_667788")
replies[HIDE] = replies[HIDE2] = (200, {"hidden": True})
replies[("DELETE", "/accounts/acc_112233")] = (202, {"status": "queued"})


def revoke_all(state, expect, code_expected=0) -> str:
    kept = [m.read_text(encoding="utf-8") for m in run.marks()]
    out = revoke(state, expect, code_expected)
    assert [m.read_text(encoding="utf-8") for m in run.marks()] == kept
    return out


revoke_all(json.loads(after_first), [HIDE, OFF])
revoke_all(json.loads(prepared2_state), [HIDE, OFF])  # prepared, never sent
revoke_all(after_second, [HIDE, HIDE2, OFF])
for argv in (SEND2, SEND, PREPARE2):
    assert "исключение уже использовано" in no_calls(*argv)
replies[DEL2] = (200, {"deleted": True})
revoke_all({**after_second, "post2": {"id": "post_667788", "status": "scheduled"}}, [HIDE, DEL2, OFF])
replies[HIDE] = TimeoutError("t")  # one record failing stops neither the other nor the disconnect
assert "Запись первой публикации не удалена" in revoke_all(after_second, [HIDE, HIDE2, OFF])
replies[HIDE], replies[HIDE2] = (200, {"hidden": True}), (503, None)
replies[("DELETE", "/accounts/acc_112233")] = (503, None)
assert "Запись второй публикации не удалена" in revoke_all(after_second, [HIDE, HIDE2, OFF], 1)
st = json.loads(state_file.read_text(encoding="utf-8"))
assert "post" not in st and st["post2"]["id"] == "post_667788"  # a rerun comes back to the one that is left
replies[HIDE2], replies[("DELETE", "/accounts/acc_112233")] = (200, {"hidden": True}), (202, {"status": "queued"})
revoke_all(st, [HIDE2, OFF])
run.marks()[1].unlink()  # revoked between the two: nothing to send the second with
assert "нет сверенного аккаунта" in no_calls(*PREPARE2) and "нет сверенного аккаунта" in no_calls(*SEND2)

# ── the output is not held in a buffer; the real video command ───────────────
class Out(io.StringIO):
    def reconfigure(self, **k):
        self.options = k


buf = Out()
with contextlib.redirect_stdout(buf):
    run.main(["send"])
assert buf.options == {"encoding": "utf-8", "line_buffering": True}
commands = []
run.subprocess = type("S", (), {"run": staticmethod(lambda cmd, check: commands.append(cmd))})
path, counter = real_make_video()
assert 1000 <= counter <= 9999 and path == run.OUT / f"bars_{counter}.mp4" and commands == [c16.video_cmd(path, counter)]
assert not c16.OUT.exists()

print("check 17 tests ok")
