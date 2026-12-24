"""Tests of check 16 without the network: python stage01/check16_zernio/test_check16.py
The transport, the browser, the pause, the folders and labels.json are replaced; nothing leaves the machine."""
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

KEY = "fake-" + uuid.uuid4().hex  # made here: no real key is ever near the tests
NAME = "expected_" + uuid.uuid4().hex[:6]
tmp = Path(tempfile.mkdtemp())
run.SECRETS_DIR, run.OUT = tmp / "secrets", tmp / "data"
run.SECRETS_DIR.mkdir()
run.OUT.mkdir()
(run.SECRETS_DIR / "zernio.json").write_text(json.dumps({"api_key": KEY}), encoding="utf-8")
(run.OUT / "bars_1234.mp4").write_bytes(b"not a video")
run.labels = lambda: {run.ACCOUNT_LABEL: "@" + NAME}
run.SLEEP = lambda s: None
opened = []
run.OPEN = opened.append
run.BROWSERS = [(sys.executable, "--inprivate")]  # any file that exists: the tests need no browser

sent = []  # every request that reached the "network"
replies = {}  # (method, path without the query) -> (status, answer) or an exception to raise


def transport(method, url, headers, data, timeout=None):
    sent.append((method, url, dict(headers), data))
    reply = replies.get((method, url.split("?")[0].removeprefix(run.API)), (200, {"id": "some_id_1"}))
    if isinstance(reply, Exception):
        raise reply
    return reply[0], {"X-RateLimit-Remaining": "59", "Server": "x"}, json.dumps(reply[1]).encode()


run.TRANSPORT = transport


def cli(*argv) -> tuple[int, str]:
    """Runs a command; returns its exit code and everything it printed, stdout and stderr together."""
    buf = io.StringIO()
    with contextlib.redirect_stdout(buf), contextlib.redirect_stderr(buf):
        code = run.main(list(argv))
    return code, buf.getvalue()


def posts() -> list:
    return [s for s in sent if s[0] == "POST" and s[1] == run.API + "/posts"]


def on_disk() -> str:
    return "".join(p.read_text(encoding="utf-8") for p in (run.OUT / "answers").glob("*.json"))


GOOD = {"content": "test 1", "mediaItems": [{"type": "video", "url": "https://media.invalid/v.mp4"}],
        "platforms": [{"platform": "tiktok", "accountId": "acc_112233", "platformOptions": {
            "draft": True, "privacyLevel": "SELF_ONLY", "allowComment": False, "allowDuet": False,
            "allowStitch": False, "contentPreviewConfirmed": True, "expressConsentGiven": True}}],
        "publishNow": True}
HEAD = {"Idempotency-Key": "k"}


def refused(change, path="/posts", headers=HEAD) -> str:
    """The refusal text for GOOD after `change`; the gate itself must raise and nothing may be sent."""
    body = copy.deepcopy(GOOD)
    change(body)
    before = len(sent)
    try:
        run.call("t", "POST", path, body, headers)
    except run.Stop as e:
        assert len(sent) == before
        return str(e)
    raise AssertionError("not refused")


def options(body):
    return body["platforms"][0]["platformOptions"]


# ── condition 4: the body ────────────────────────────────────────────────────
assert run.post_refusals("/posts", GOOD, HEAD) == [] and run.post_refusals("/posts/validations", GOOD, {}) == []
assert "draft не равен true" in refused(lambda b: options(b).pop("draft"))  # «флага нет»
assert "draft не равен true" in refused(lambda b: options(b).update(draft=False))  # «флаг false»
assert "draft не равен true" in refused(lambda b: options(b).update(draft="true"))  # a string is not the boolean
assert "не на своём месте" in refused(lambda b: b.update(draft=True))  # «флаг не там»: the root
assert "не на своём месте" in refused(lambda b: b["platforms"][0].update(draft=True))  # outside platformOptions
moved = refused(lambda b: b["platforms"][0].update(draft=options(b).pop("draft")))
assert "draft не равен true" in moved and "не на своём месте" in moved
assert "tiktokSettings" in refused(lambda b: b.update(tiktokSettings={"draft": True}))  # «тело версии v1»
assert "platformSpecificData" in refused(lambda b: b["platforms"][0].update(platformSpecificData={}))
assert "privacy_level" in refused(lambda b: options(b).update(privacy_level="SELF_ONLY"))
assert "isDraft" in refused(lambda b: b.update(isDraft=False))  # «есть isDraft»
assert "scheduledFor" in refused(lambda b: b.update(scheduledFor="2027-01-01T00:00:00Z"))  # «есть scheduledFor»
assert "scheduledFor" in refused(lambda b: b["platforms"][0].update(scheduledFor="2027-01-01T00:00:00Z"))
assert "queuedFromProfile" in refused(lambda b: b.update(queuedFromProfile="p"))
assert "queueId" in refused(lambda b: b.update(queueId="q"))
assert "publishNow" in refused(lambda b: b.pop("publishNow"))  # «нет publishNow»
assert "publishNow" in refused(lambda b: b.update(publishNow=False))
public = refused(lambda b: options(b).update(privacyLevel="PUBLIC_TO_EVERYONE"))  # «PUBLIC_TO_EVERYONE»
assert "не равен SELF_ONLY" in public and "PUBLIC_TO_EVERYONE" in public
assert "PUBLIC_TO_EVERYONE" in refused(lambda b: b.update(note="PUBLIC_TO_EVERYONE"))  # anywhere in the body
assert "не равен SELF_ONLY" in refused(lambda b: options(b).pop("privacyLevel"))  # «поля видимости нет по пути»
assert "не равен SELF_ONLY" in refused(lambda b: b.update(privacyLevel=options(b).pop("privacyLevel")))
assert "не ровно один" in refused(lambda b: b["platforms"].append(copy.deepcopy(b["platforms"][0])))
assert "не ровно один" in refused(lambda b: b.update(platforms=[]))
assert "не tiktok" in refused(lambda b: b["platforms"][0].update(platform="instagram"))
assert "Idempotency-Key" in refused(lambda b: None, headers={})
assert "адрес не из двух" in refused(lambda b: None, path="/posts/drafts")  # «адрес не из двух разрешённых»
assert "адрес не из двух" in refused(lambda b: None, path="/profiles")  # a post body to an allowed address of another kind
assert "draft не равен true" in refused(lambda b: options(b).pop("draft"), path="/posts/validations",
                                        headers={})  # «тело проверки без флага черновика»
for method, path in (("GET", "/posts"), ("PUT", "/posts/abc"), ("POST", "/posts/abc/platform-deletions"),
                     ("PATCH", "/profiles/abc"), ("GET", "/../v1/posts"), ("POST", "/connections")):
    try:
        run.call("t", method, path)
        raise AssertionError("not refused")
    except run.Stop as e:
        assert "не из списка" in str(e)
assert sent == []
# no parameter turns the refusals off: the command line has the command and three confirmations, nothing else;
# --public-level-confirmed lets through one value in one place and only with draft: true (decision of 24.12.2026)
ap_flags = [line for line in Path(run.__file__).read_text(encoding="utf-8").splitlines() if "add_argument(" in line]
assert len(ap_flags) == 4, "a new command line switch: make sure it cannot turn a refusal off"
run.PUBLIC_DRAFT = True
ok_public = copy.deepcopy(GOOD)
options(ok_public)["privacyLevel"] = run.PUBLIC
assert run.post_refusals("/posts", ok_public, HEAD) == [] and run.post_refusals("/posts", GOOD, HEAD) == []
no_draft = refused(lambda b: options(b).update(privacyLevel=run.PUBLIC, draft=False))  # PUBLIC without draft: true
assert "draft не равен true" in no_draft and "не равен SELF_ONLY" in no_draft and "в теле есть PUBLIC" in no_draft
assert "не равен SELF_ONLY" in refused(lambda b: (options(b).update(privacyLevel=run.PUBLIC), options(b).pop("draft")))
assert "не на своём месте" in refused(lambda b: (options(b).update(privacyLevel=run.PUBLIC), b.update(note=run.PUBLIC)))
assert "в теле есть PUBLIC" in refused(lambda b: b.update(note=run.PUBLIC))  # the flag frees one place, not the body
for other in ("MUTUAL_FOLLOW_FRIENDS", "FOLLOWER_OF_CREATOR", "public_to_everyone", None):
    assert "не равен SELF_ONLY" in refused(lambda b: options(b).update(privacyLevel=other))
assert "tiktokSettings" in refused(lambda b: (options(b).update(privacyLevel=run.PUBLIC), b.update(tiktokSettings={})))
run.PUBLIC_DRAFT = False
assert run.post_refusals("/posts", ok_public, HEAD) != [] and sent == []

# ── condition 4: the answer ──────────────────────────────────────────────────
leg = {"platform": "tiktok", "status": "published", "platformPostUrl": None, "platformOptions": {"draft": True}}
assert run.answer_refusals({"platforms": [leg]}) == []
assert run.answer_refusals({"platforms": [{**leg, "platformOptions": None, "platformSpecificData": {"isDraft": True}}]}) == []
assert "публичный адрес" in run.answer_refusals({"platforms": [{**leg, "platformPostUrl": "https://x.invalid/1"}]})[0]
assert "нет признака черновика" in run.answer_refusals({"platforms": [{**leg, "platformOptions": {}}]})[0]
assert "нет признака черновика" in run.answer_refusals({"platforms": [{**leg, "platformOptions": {"draft": "true"}}]})[0]
assert run.answer_refusals({}) and run.answer_refusals({"platforms": []}) and run.answer_refusals(None)
assert "нет признака черновика" in run.answer_refusals({"platforms": ["published"]})[0]  # a leg that is not an object
assert any("tiktok.com" in r for r in run.answer_refusals({"platforms": [leg], "x": "https://www.tiktok.com/@a/video/1"}))

# ── API v1: one call only ────────────────────────────────────────────────────
V1_LINK = run.API_V1 + "/connect/tiktok"
run.check_call("GET", "/connect/tiktok", None, {}, "?profileId=p1&scopes=posting", run.API_V1)
for method, path, body, query in (
        ("GET", "/connect/tiktok", None, "?profileId=p1"),  # «без scopes=posting — отказ»
        ("GET", "/connect/tiktok", None, "?profileId=p1&scopes=posting,messaging"),
        ("GET", "/connect/tiktok", None, "?profileId=p1&scopes=posting&scopes=analytics"),
        ("GET", "/connect/tiktok", None, "?profileId=p1&scopes="),
        ("GET", "/connect/tiktok", None, "?profileId=p1&scopes=posting&headless=true"),
        ("GET", "/connect/instagram", None, "?profileId=p1&scopes=posting"),  # «любой другой адрес v1 — отказ»
        ("GET", "/accounts", None, ""), ("GET", "/posts/abc", None, ""), ("GET", "/profiles", None, ""),
        ("POST", "/connect/tiktok", None, "?profileId=p1&scopes=posting"),
        ("POST", "/posts", GOOD, ""), ("POST", "/posts", {"tiktokSettings": {"draft": True}}, ""),
        ("POST", "/media/presign", {"filename": "a"}, "")):
    try:
        run.call("t", method, path, body, HEAD, query, run.API_V1)
        raise AssertionError("not refused: " + path + query)
    except run.Stop as e:
        assert "по v1 разрешён один вызов" in str(e) or "scopes не равен posting" in str(e)
try:
    run.call("t", "GET", "/connect/tiktok", None, {}, "?profileId=p1&scopes=posting", "https://example.invalid/api/v1")
    raise AssertionError("another host was not refused")
except run.Stop:
    pass
assert sent == []

# ── what is hidden ───────────────────────────────────────────────────────────
dirty = {"open_id": "o-1", "union_id": "u-1", "publish_id": "p-1", "email": "a@b.invalid", "accountIds": ["a-1"],
         "displayName": "D N", "display_name": "D N", "avatar_url": "x", "createdBy": "c-1", "id": "i-1",
         "valid": True, "hidden": True, "status": "published", "platformPostUrl": None, "nested": [{"userId": "n-1"}]}
assert run.clean(dirty) == {**{k: "<скрыто>" for k in dirty}, "valid": True, "hidden": True, "status": "published",
                            "platformPostUrl": None, "nested": [{"userId": "<скрыто>"}]}

# ── commands: nothing without --confirm ──────────────────────────────────────
for cmd in ("connect", "check", "send", "read", "repeat", "revoke"):
    code, out = cli(cmd)
    assert code == 0 and "ничего не отправлено" in out and sent == [], cmd

# ── 16.5: the profile, then the login link by the one v1 call ────────────────
LINK = "https://login.invalid/auth?state=" + uuid.uuid4().hex
state_file = run.state_path()
replies[("POST", "/profiles")] = (201, {"name": "probe", "effectiveContentRetention": "none"})
code, out = cli("connect", "--confirm")  # an answer without an id: nothing is saved, no second profile later
assert code == 1 and "нет идентификатора" in out and len(sent) == 1 and not state_file.exists()
sent.clear()
replies[("POST", "/profiles")] = (201, {"id": "prof_778899", "name": "probe", "effectiveContentRetention": "none"})
STATE = "prof_778899-1798070833670.posting-ct_aa11-sg_1798081633_bb22-af_business"  # the shape of the real one
replies[("GET", run.API_V1 + "/connect/tiktok")] = (200, {"authUrl": LINK, "state": STATE})
code, out = cli("connect", "--confirm")
assert code == 0, out
assert [(s[0], s[1]) for s in sent] == [("POST", run.API + "/profiles"),
                                        ("GET", V1_LINK + "?profileId=prof_778899&scopes=posting")]  # exactly this address
assert json.loads(sent[0][3]) == {"name": json.loads(sent[0][3])["name"], "contentRetention": "none"}
assert sent[1][3] is None and sent[1][2]["Authorization"] == "Bearer " + KEY and NAME not in sent[1][1]
assert opened == [[sys.executable, "--inprivate", LINK]]
assert LINK not in out and "login.invalid" not in out and LINK not in on_disk()  # the link is not printed or stored
assert "prof_778899" not in out and "prof_778899" not in on_disk()
assert "ct_aa11" not in on_disk() and "sg_1798081633" not in on_disk() and '"state": "<скрыто>"' in on_disk()  # hidden whole
run.BROWSERS = []
n = len(sent)
code, out = cli("connect", "--confirm")  # no private window: the link is neither opened nor printed
assert code == 1 and "не найден браузер" in out and LINK not in out and len(opened) == 1
assert [s[1].split("?")[0] for s in sent[n:]] == [V1_LINK]  # the profile is not created twice
replies[("GET", run.API_V1 + "/connect/tiktok")] = (302, {})
code, out = cli("connect", "--confirm")  # a redirect is not a success
assert code == 1 and "ответ 302" in out and len(opened) == 1
replies[("GET", run.API_V1 + "/connect/tiktok")] = (200, {"authUrl": LINK})

replies[("POST", "/profiles")] = (201, {"id": "prof_000001", "effectiveContentRetention": "standard"})
saved = state_file.read_text(encoding="utf-8")
state_file.unlink()
n = len(sent)
code, out = cli("connect", "--confirm")  # condition 7: the mode did not switch on -> stop before the link
assert code == 1 and "не включился" in out and len(sent) == n + 1
state_file.write_text(saved, encoding="utf-8")

# ── 16.6 ─────────────────────────────────────────────────────────────────────
GRANTED = ["user.info.basic", "video.upload", "video.publish", "video.list"]
account = {"id": "acc_112233", "platform": "tiktok", "status": "connected", "username": NAME.upper(),
           "displayName": "Some Name", "requestedScopeAreas": ["posting"], "permissions": GRANTED,
           "profileUrl": "https://www.tiktok.com/@" + NAME}
replies[("GET", "/accounts")] = (200, {"data": [account], "pagination": {"nextCursor": None}})
replies[("GET", "/accounts/acc_112233/publishing-limits")] = (200, {"platform": "tiktok", "creator": {"nickname": "Nick Name"},
                                                                     "privacyLevels": [{"value": "SELF_ONLY"}]})
n = len(sent)
code, out = cli("check", "--confirm")
assert code == 0 and "аккаунт: совпал" in out and "video.publish" in out and len(sent) == n + 2, out
assert sent[n][1] == run.API + "/accounts?profileId=prof_778899&include=permissions"
for secret in (NAME, NAME.upper(), "acc_112233", "prof_778899", "Some Name", "Nick Name", KEY):
    assert secret not in out and secret not in on_disk(), secret
assert "tiktok.com" not in on_disk() and "X-RateLimit" not in on_disk() and '"x-ratelimit-remaining": "59"' in on_disk()


def check_stops(change: dict, text: str) -> str:
    """`check` on the account after `change` stops with `text` and does not keep the account for `send`."""
    st = json.loads(state_file.read_text(encoding="utf-8"))
    st.pop("accountId", None)
    run.write_json(state_file, st)
    replies[("GET", "/accounts")] = (200, {"data": [{**account, **change}]})
    code, out = cli("check", "--confirm")
    assert code == 1 and text in out and "accountId" not in state_file.read_text(encoding="utf-8"), out
    return out


assert "another_one" not in check_stops({"username": "another_one"}, "аккаунт: не совпал")
check_stops({"requestedScopeAreas": None}, "не только «публикация»")  # null = every area was asked for
check_stops({"requestedScopeAreas": ["posting", "messaging"]}, "не только «публикация»")
check_stops({"permissions": GRANTED + ["message.list.send"]}, "шире «публикации»: message.list.send")
check_stops({"status": "disconnected"}, "не в состоянии connected")
for shape in ([{"name": "video.upload"}], "video.upload,video.publish", {"video.upload": True}, [1], 0):
    check_stops({"permissions": shape}, "не списком строк")  # a shape nobody can compare is a stop, not a remark
replies[("GET", "/accounts")] = (200, {"data": [account, {**account, "id": "acc_999999"}]})
code, out = cli("check", "--confirm")
assert code == 1 and "нужен ровно один" in out
replies[("GET", "/accounts")] = (200, {"data": [{k: v for k, v in account.items() if k != "permissions"}]})
replies[("GET", "/accounts/acc_112233/publishing-limits")] = (200, {"privacyLevels": [{"value": "PUBLIC_TO_EVERYONE"}]})
code, out = cli("check", "--confirm")  # the service shows no granted permissions: said, not a stop
# no SELF_ONLY but PUBLIC_TO_EVERYONE (what step 16.6 showed): not a stop any more; the levels are kept for `send`
assert code == 0 and "ответ не показывает" in out and "SELF_ONLY сервис не предлагает" in out, out
assert json.loads(state_file.read_text(encoding="utf-8"))["privacyLevels"] == ["PUBLIC_TO_EVERYONE"]
for none_of_two in ([{"value": "FOLLOWER_OF_CREATOR"}], [], None):
    replies[("GET", "/accounts/acc_112233/publishing-limits")] = (200, {"privacyLevels": none_of_two})
    code, out = cli("check", "--confirm")
    assert code == 1 and "ни SELF_ONLY, ни PUBLIC_TO_EVERYONE" in out, out
    n = len(sent)
    code, out = cli("send", "--confirm", "--account-private-confirmed", "--public-level-confirmed")
    assert code == 1 and "ни SELF_ONLY, ни PUBLIC_TO_EVERYONE" in out and len(sent) == n  # the flag picks nothing itself

# ── 16.7: timeout and 5xx never cause a second POST ──────────────────────────
MEDIA = "https://media.invalid/files/" + uuid.uuid4().hex + ".mp4"
PUT = "https://storage.invalid/put?signature=" + uuid.uuid4().hex
replies[("POST", "/media/uploads")] = (201, {"id": "upl_998877", "uploadUrl": PUT, "url": MEDIA, "expiresIn": 3600})
replies[("POST", "/media/uploads/upl_998877/complete")] = (200, {"id": "upl_998877", "url": MEDIA, "status": "completed"})
replies[("POST", "/posts/validations")] = (200, {"valid": True, "issues": [], "destinations": []})
code, out = cli("send", "--confirm")
assert code == 1 and "--account-private-confirmed" in out and not any("/media" in s[1] for s in sent)


def fresh_state(levels=("SELF_ONLY", "PUBLIC_TO_EVERYONE")):
    run.write_json(state_file, {"profileId": "prof_778899", "accountId": "acc_112233", "privacyLevels": list(levels)})


for failure in (TimeoutError("timed out at " + run.API + " with Bearer " + KEY), ConnectionResetError("reset"),
                (503, {"error": {"code": "temporarily_unavailable", "message": "later", "retryable": True}}),
                (500, {"error": {"code": "internal_error", "message": "x"}})):
    fresh_state()
    replies[("POST", "/posts")] = failure
    n = len(posts())
    code, out = cli("send", "--confirm", "--account-private-confirmed")
    assert code == 1 and "не повторяется" in out and len(posts()) == n + 1, out
    assert KEY not in out and "Traceback" not in out and run.API not in out  # «ключ не попадает в вывод и в трассировку»
    code, out = cli("send", "--confirm", "--account-private-confirmed")  # a rerun does not send either
    assert code == 1 and "отправка уже была" in out and len(posts()) == n + 1

replies[("POST", "/posts/validations")] = (200, {"valid": False, "issues": [{"severity": "error", "code": "c", "message": "m"}]})
fresh_state()
n = len(posts())
code, out = cli("send", "--confirm", "--account-private-confirmed")
assert code == 1 and "не прошла" in out and len(posts()) == n
replies[("POST", "/posts/validations")] = (200, {"valid": True, "issues": []})

# ── 16.7: the answer is checked ──────────────────────────────────────────────
PUBLIC = "https://www.tiktok.com/@" + NAME + "/video/7000000000000000001"
created = {"id": "post_334455", "status": "published", "platforms": [
    {"id": "leg_1", "accountId": "acc_112233", "username": NAME, "platform": "tiktok", "status": "published",
     "platformPostId": None, "platformPostUrl": None, "platformOptions": {"draft": True, "privacyLevel": "SELF_ONLY"}}]}
for bad, text in (({**created, "platforms": [{**created["platforms"][0], "platformPostUrl": PUBLIC}]}, "публичный адрес"),
                  ({**created, "platforms": [{**created["platforms"][0], "platformOptions": None}]}, "нет признака черновика")):
    fresh_state()
    replies[("POST", "/posts")] = (202, bad)
    n = len(sent)
    code, out = cli("send", "--confirm", "--account-private-confirmed")  # «в ответе публичный адрес поста», «…нет признака черновика»
    assert code == 1 and "ОСТАНОВКА" in out and text in out and "на телефоне" in out and "для всех" not in out, out
    assert sent[-1][1] == run.API + "/posts" and PUBLIC not in out and NAME not in out  # stopped right after the POST

# ── 16.7 to 16.11: the whole way ─────────────────────────────────────────────
fresh_state()
replies[("POST", "/posts")] = (202, created)
replies[("GET", "/posts/post_334455")] = (200, created)
n = len(sent)
code, out = cli("send", "--confirm", "--account-private-confirmed")
assert code == 0, out
way = [(s[0], s[1]) for s in sent[n:]]
assert way == [("POST", run.API + "/media/uploads"), ("PUT", PUT), ("POST", run.API + "/media/uploads/upl_998877/complete"),
               ("POST", run.API + "/posts/validations"), ("POST", run.API + "/posts"),
               ("GET", run.API + "/posts/post_334455?include=platformOptions")]
put, validation, create = sent[n + 1], sent[n + 3], sent[n + 4]
assert "Authorization" not in put[2] and put[3] == b"not a video"  # the key does not go to the storage
assert json.loads(validation[3]) == json.loads(create[3]) and run.post_refusals("/posts", json.loads(create[3]), create[2]) == []
assert json.loads(sent[n][3])["filename"] == "video.mp4" and create[2]["Authorization"] == "Bearer " + KEY
first_key = create[2]["Idempotency-Key"]
for secret in (KEY, NAME, MEDIA, PUT, "media.invalid", "storage.invalid", "acc_112233", "post_334455", "upl_998877", first_key):
    assert secret not in out and secret not in on_disk(), secret  # «в записанном ответе нет адресов и идентификаторов»
assert '"platformPostUrl": null' in on_disk() and '"draft": true' in on_disk()  # what the result needs stays readable
assert not list(run.OUT.rglob("zernio_state*")) and state_file.parent == run.SECRETS_DIR  # ids live outside the data folder

n = len(sent)
code, out = cli("repeat", "--confirm")
assert code == 0 and "запись та же: да" in out and len(sent) == n + 2, out
assert sent[n][2]["Idempotency-Key"] == first_key and sent[n][3] == create[3]  # the same key and the same body

replies[("GET", "/posts/post_334455")] = (200, {**created, "platforms": [{**created["platforms"][0], "platformPostUrl": PUBLIC}]})
code, out = cli("read", "--confirm")
assert code == 1 and "публичный адрес" in out and PUBLIC not in out and PUBLIC not in on_disk()

# ── 16.7 and 16.9 with PUBLIC_TO_EVERYONE: only when the service offers no SELF_ONLY, only with the flag ──
replies[("GET", "/posts/post_334455")] = (200, created)
run.write_json(state_file, {"profileId": "prof_778899", "accountId": "acc_112233"})  # the state of the stopped `check`
n = len(sent)
code, out = cli("send", "--confirm", "--account-private-confirmed", "--public-level-confirmed")
assert code == 1 and "уровней видимости в состоянии нет" in out and len(sent) == n, out
fresh_state(["PUBLIC_TO_EVERYONE"])
code, out = cli("send")
assert code == 0 and "НЕ ВЫБРАН" in out and "--public-level-confirmed" in out and len(sent) == n
code, out = cli("send", "--public-level-confirmed")
assert code == 0 and "privacyLevel PUBLIC_TO_EVERYONE (уровень видимости в запросе — «для всех»)" in out and len(sent) == n
code, out = cli("send", "--confirm", "--account-private-confirmed")  # no flag: refused before the upload
assert code == 1 and "--public-level-confirmed" in out and len(sent) == n, out
PUBLIC_SEND = ("send", "--confirm", "--account-private-confirmed", "--public-level-confirmed")
LOOK = "И ПРОФИЛЬ тестового аккаунта"
# the check without creating a post: tiktokDirectPost is read before the POST
DRAFT = {"canPublish": True, "alreadyPostedToday": None,  # the real answer of 24.12.2026
         "reason": "Draft (Creator Inbox) \u2014 not subject to the daily limit."}
NO_SIGN = "не показала признак черновика"
for shown, levels, text in (([{"tiktokDirectPost": True}], ["SELF_ONLY"], "tiktokDirectPost: true"),  # any level
                            ([{"tiktokDirectPost": True}], ["PUBLIC_TO_EVERYONE"], "tiktokDirectPost: true"),
                            ([{"platform": "tiktok"}], ["PUBLIC_TO_EVERYONE"], NO_SIGN),
                            ([], ["PUBLIC_TO_EVERYONE"], NO_SIGN),
                            ([{"tiktokDirectPost": None}], ["PUBLIC_TO_EVERYONE"], NO_SIGN),
                            ([{"tiktokDirectPost": False}, "x"], ["PUBLIC_TO_EVERYONE"], NO_SIGN),
                            ([{"tiktokDirectPost": DRAFT}, {"tiktokDirectPost": None}], ["PUBLIC_TO_EVERYONE"], NO_SIGN),
                            ([{"tiktokDirectPost": DRAFT}, {"tiktokDirectPost": True}], ["SELF_ONLY"], "tiktokDirectPost: true"),
                            # anything but the exact sign stops SELF_ONLY too
                            *(([{"tiktokDirectPost": DRAFT}, {"tiktokDirectPost": other}], [level], NO_SIGN)
                              for level in ("PUBLIC_TO_EVERYONE", "SELF_ONLY")
                              for other in ({}, [], [DRAFT], "", "false", 0, DRAFT["reason"],
                                            {**DRAFT, "canPublish": False}, {**DRAFT, "canPublish": None},
                                            {**DRAFT, "canPublish": "true"}, {**DRAFT, "canPublish": 1},
                                            {"reason": DRAFT["reason"]}, {"canPublish": True},
                                            {**DRAFT, "reason": None}, {**DRAFT, "reason": ""},
                                            {**DRAFT, "reason": [DRAFT["reason"]]},
                                            {**DRAFT, "reason": "Direct post"},
                                            {**DRAFT, "reason": "Draft (Creator Inbox)"},
                                            {**DRAFT, "reason": "Draft (Creator Inbox) unavailable, will be posted directly"},
                                            {**DRAFT, "reason": DRAFT["reason"] + " Posted directly."},
                                            {**DRAFT, "reason": DRAFT["reason"].replace("\u2014", "-")},
                                            {**DRAFT, "reason": DRAFT["reason"].lower()},
                                            {**DRAFT, "reason": " " + DRAFT["reason"]},
                                            {**DRAFT, "reason": "Not a " + DRAFT["reason"]}))):
    fresh_state(levels)
    replies[("POST", "/posts/validations")] = (200, {"valid": True, "issues": [], "destinations": shown})
    n = len(posts())
    code, out = cli(*PUBLIC_SEND)
    assert code == 1 and text in out and "POST не отправлен" in out and len(posts()) == n, out
    assert "tiktokDirectPost в ответе проверки:" in out and '"sent"' not in state_file.read_text(encoding="utf-8")
# `send` after such a stop is not blocked; the address an older run left in the state is not used: a new upload
replies[("POST", "/posts/validations")] = (200, {"valid": True, "issues": [], "destinations": [{"tiktokDirectPost": DRAFT}]})
replies[("POST", "/posts")] = (202, created)
fresh_state(["PUBLIC_TO_EVERYONE"])
run.write_json(state_file, {**json.loads(state_file.read_text(encoding="utf-8")), "mediaUrl": "https://media.invalid/old.mp4"})
n = len(sent)
code, out = cli(*PUBLIC_SEND)
assert code == 0 and DRAFT["reason"] in out, out
assert [(s[0], s[1].removeprefix(run.API)) for s in sent[n:]] == [
    ("POST", "/media/uploads"), ("PUT", PUT), ("POST", "/media/uploads/upl_998877/complete"),
    ("POST", "/posts/validations"), ("POST", "/posts"), ("GET", "/posts/post_334455?include=platformOptions")]
assert [json.loads(sent[n + i][3])["mediaItems"][0]["url"] for i in (3, 4)] == [MEDIA, MEDIA]
code, out = cli(*PUBLIC_SEND)
assert code == 1 and "отправка уже была" in out and len(sent) == n + 6  # refused before the network
replies[("POST", "/posts/validations")] = (200, {"valid": True, "issues": [], "destinations": [{"tiktokDirectPost": False}]})
# the public level: "look at the profile, delete" is said on every way out after the POST
for failure in (TimeoutError("t"), (503, {"error": {"code": "temporarily_unavailable", "message": "later"}})):
    fresh_state(["PUBLIC_TO_EVERYONE"])
    replies[("POST", "/posts")] = failure
    code, out = cli(*PUBLIC_SEND)  # no answer or 5xx: the post may have gone
    assert code == 1 and "не повторяется" in out and LOOK in out and "удалите" in out, out
fresh_state(["PUBLIC_TO_EVERYONE"])
replies[("POST", "/posts")] = (202, {**created, "platforms": [{**created["platforms"][0], "platformOptions": None}]})
n = len(sent)
code, out = cli(*PUBLIC_SEND)  # the stop right after the POST (the answer has no platformOptions)
assert code == 1 and "ОСТАНОВКА" in out and out.count(LOOK) == 2 and sent[-1][1] == run.API + "/posts", out
assert out.index(LOOK) < out.index("ОСТАНОВКА")  # said at once, then again in the stop text
replies[("POST", "/posts")] = (202, created)
replies[("GET", "/posts/post_334455")] = (200, {**created, "platforms": [{**created["platforms"][0], "platformPostUrl": PUBLIC}]})
fresh_state(["PUBLIC_TO_EVERYONE"])
code, out = cli(*PUBLIC_SEND)  # the read shows a public address: the publication itself
assert code == 1 and "публичный адрес" in out and out.count(LOOK) == 2 and out.index(LOOK) < out.index("Одно чтение"), out
code, out = cli("read", "--confirm")  # the same from the separate read
assert code == 1 and "публичный адрес" in out and LOOK in out and "удалите" in out, out
replies[("GET", "/posts/post_334455")] = (200, created)
fresh_state(["PUBLIC_TO_EVERYONE"])
n = len(sent)
code, out = cli(*PUBLIC_SEND)
assert code == 0 and out.count(LOOK) == 1 and out.index(LOOK) < out.index("Одно чтение") and len(sent) == n + 6, out
assert '"tiktokDirectPost": false' in on_disk()  # the value stays in the recorded answer
validation, create = json.loads(sent[n + 3][3]), json.loads(sent[n + 4][3])
assert validation == create and options(create)["privacyLevel"] == "PUBLIC_TO_EVERYONE" and options(create)["draft"] is True
assert sent[n + 3][3].count(b"PUBLIC_TO_EVERYONE") == 1
n = len(sent)
for flags in ((), ("--public-level-confirmed",)):  # a repeat with the public level never leaves, flag or not
    code, out = cli("repeat", "--confirm", *flags)
    assert code == 1 and "только по новому решению пользователя" in out and len(sent) == n, out
real_look, run.look = run.look, lambda body: ""  # without the refusal of `repeat` itself the gate still stops the body
code, out = cli("repeat", "--confirm", "--public-level-confirmed")
assert code == 1 and "отказ, в сеть ничего не ушло" in out and "не равен SELF_ONLY" in out and len(sent) == n, out
run.look = real_look
fresh_state()  # SELF_ONLY offered: it is taken even with the flag, and nothing about the public level is said
n = len(sent)
code, out = cli(*PUBLIC_SEND)
assert code == 0 and LOOK not in out and "для всех" not in out, out
assert b"PUBLIC_TO_EVERYONE" not in sent[n + 4][3] and options(json.loads(sent[n + 4][3]))["privacyLevel"] == "SELF_ONLY"

# ── 16.11: the disconnect does not depend on the post step ───────────────────
GONE = (202, {"id": "job_1", "status": "queued", "result": {"purged": True}})
REFUSED = (400, {"error": {"code": "invalid_resource_state", "message": "published"}})
replies[("DELETE", "/accounts/acc_112233")] = GONE


def revoke(state: dict, expect: list) -> str:
    run.write_json(state_file, state)
    n = len(sent)
    code, out = cli("revoke", "--confirm")
    assert [(s[0], s[1].removeprefix(run.API)) for s in sent[n:]] == expect, (out, sent[n:])
    assert sent[-1][2].get("Idempotency-Key") and "acc_112233" not in out and NAME not in out
    return out


BASE = {"profileId": "prof_778899", "accountId": "acc_112233"}
DISCONNECT = ("DELETE", "/accounts/acc_112233?purge=true")
out = cli("revoke")[1]
assert "zernio_state.json" in out  # the deletion of the local file is named in the list of the step
# the stored status is old ("processing"), the record has become published: delete is refused -> hide -> disconnect
replies[("DELETE", "/posts/post_334455")] = REFUSED
replies[("POST", "/posts/post_334455/hide")] = (200, {"id": "post_334455", "hidden": True})
out = revoke({**BASE, "post": {"id": "post_334455", "status": "processing", "sent": True}},
             [("DELETE", "/posts/post_334455"), ("POST", "/posts/post_334455/hide"), DISCONNECT])
assert "запись скрыта: True" in out and not state_file.exists()
# both post calls fail: the account is disconnected all the same
replies[("POST", "/posts/post_334455/hide")] = TimeoutError("t")
out = revoke({**BASE, "post": {"id": "post_334455", "status": "processing", "sent": True}},
             [("DELETE", "/posts/post_334455"), ("POST", "/posts/post_334455/hide"), DISCONNECT])
assert "не удалена и не скрыта" in out and "отключение: ответ 202" in out and not state_file.exists()
replies[("POST", "/posts/post_334455/hide")] = (200, {"id": "post_334455", "hidden": True})
revoke({**BASE, "post": {"id": "post_334455", "status": "published", "sent": True}},
       [("POST", "/posts/post_334455/hide"), DISCONNECT])
replies[("DELETE", "/posts/post_334455")] = (200, {"id": "post_334455", "deleted": True})
revoke({**BASE, "post": {"id": "post_334455", "status": "failed", "sent": True}},
       [("DELETE", "/posts/post_334455"), DISCONNECT])
# the user consented, `check` never ran: the account is found through the profile and disconnected
replies[("GET", "/accounts")] = (200, {"data": [account]})
out = revoke({"profileId": "prof_778899"}, [("GET", "/accounts?profileId=prof_778899&include=permissions"), DISCONNECT])
assert not state_file.exists()
# the disconnect itself failed: the state stays for a rerun
replies[("DELETE", "/accounts/acc_112233")] = (503, {"error": {"code": "temporarily_unavailable", "message": "x"}})
revoke(BASE, [DISCONNECT])
assert state_file.exists()
replies[("DELETE", "/accounts/acc_112233")] = GONE

# ── the account name is hidden in every command, however short ───────────────
run.labels = lambda: {run.ACCOUNT_LABEL: "@zq"}
replies[("GET", "/posts/post_334455")] = (404, {"error": {"code": "post_not_found", "message": "no post of zq here"}})
run.write_json(state_file, {**BASE, "post": {"id": "post_334455", "sent": True}})
code, out = cli("read", "--confirm")
assert code == 1 and "post_not_found" in out and "zq" not in out, out
run.labels = lambda: {}
code, out = cli("read", "--confirm")
assert code == 1 and "labels.json" in out
run.labels = lambda: {run.ACCOUNT_LABEL: "@" + NAME}

# ── the key and the traceback ────────────────────────────────────────────────
replies[("GET", "/posts/post_334455")] = RuntimeError("boom " + KEY + " " + LINK)
run.write_json(state_file, {"accountId": "acc_112233", "post": {"id": "post_334455", "sent": True}})
code, out = cli("read", "--confirm")
assert code == 1 and KEY not in out and LINK not in out and "Traceback" not in out and KEY not in on_disk()
run.COMMANDS["read"] = lambda a: (_ for _ in ()).throw(ValueError("unexpected " + KEY + " " + PUBLIC))
run.api_key()
code, out = cli("read")  # an error nobody foresaw: still no key, no address, no traceback
assert code == 1 and "ValueError" in out and KEY not in out and "tiktok.com" not in out and "Traceback" not in out
(run.SECRETS_DIR / "zernio.json").write_text("{not json " + KEY, encoding="utf-8")
try:
    run.api_key()
    raise AssertionError("a broken key file was read")
except run.Stop as e:
    assert KEY not in str(e) and e.__cause__ is None

assert run.scrub("see https://a.invalid/x?y=1 now") == "see <адрес> now"  # an address nobody registered

# ── the video ────────────────────────────────────────────────────────────────
cmd = run.video_cmd(Path("bars_1.mp4"), 300)
assert run.W <= 1080 and run.H <= 1920 and f"testsrc2=size={run.W}x{run.H}:rate=30" in cmd
assert cmd[cmd.index("-movflags") + 1] == "+faststart" and "anullsrc=r=44100:cl=stereo" in cmd

print("check 16 tests ok")
