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
    reply = replies.get((method, url.split("?")[0].removeprefix(run.API)), (200, {}))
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
                     ("PATCH", "/profiles/abc"), ("GET", "/../v1/posts")):
    try:
        run.call("t", method, path)
        raise AssertionError("not refused")
    except run.Stop as e:
        assert "не из списка" in str(e)
assert sent == []
# no parameter turns a refusal off: the command line has the command and two confirmations, nothing else
ap_flags = [line for line in Path(run.__file__).read_text(encoding="utf-8").splitlines() if "add_argument(" in line]
assert len(ap_flags) == 3, "a new command line switch: make sure it cannot turn a refusal off"

# ── condition 4: the answer ──────────────────────────────────────────────────
leg = {"platform": "tiktok", "status": "published", "platformPostUrl": None, "platformOptions": {"draft": True}}
assert run.answer_refusals({"platforms": [leg]}) == []
assert run.answer_refusals({"platforms": [{**leg, "platformOptions": None, "platformSpecificData": {"isDraft": True}}]}) == []
assert "публичный адрес" in run.answer_refusals({"platforms": [{**leg, "platformPostUrl": "https://x.invalid/1"}]})[0]
assert "нет признака черновика" in run.answer_refusals({"platforms": [{**leg, "platformOptions": {}}]})[0]
assert "нет признака черновика" in run.answer_refusals({"platforms": [{**leg, "platformOptions": {"draft": "true"}}]})[0]
assert run.answer_refusals({}) and run.answer_refusals({"platforms": []}) and run.answer_refusals(None)
assert any("tiktok.com" in r for r in run.answer_refusals({"platforms": [leg], "x": "https://www.tiktok.com/@a/video/1"}))

# ── commands: nothing without --confirm ──────────────────────────────────────
for cmd in ("connect", "check", "send", "read", "repeat", "revoke"):
    code, out = cli(cmd)
    assert code == 0 and "ничего не отправлено" in out and sent == [], cmd
code, out = cli("connect", "--confirm")  # 16.1: no documented way to narrow the permissions -> no call at all
assert code == 1 and "вызовов не было" in out and sent == []

# ── 16.5 and 16.6 with a scopes field the user would have chosen ─────────────
run.CONNECT_SCOPES_FIELD = {"scopes": ["posting"]}
LINK = "https://login.invalid/auth?state=" + uuid.uuid4().hex
replies[("POST", "/profiles")] = (201, {"id": "prof_778899", "name": "probe", "effectiveContentRetention": "none"})
replies[("POST", "/connections")] = (201, {"id": "conn_445566", "status": "awaiting_authorization", "authUrl": LINK})
code, out = cli("connect", "--confirm")
assert code == 0, out
assert [s[1] for s in sent] == [run.API + "/profiles", run.API + "/connections"]
assert json.loads(sent[0][3])["contentRetention"] == "none"
conn = json.loads(sent[1][3])
assert conn["platform"] == "tiktok" and conn["scopes"] == ["posting"] and conn["expectedUsername"] == NAME
assert opened == [[sys.executable, "--inprivate", LINK]]
run.BROWSERS = []
n = len(sent)
code, out = cli("connect", "--confirm")  # no private window: the link is neither opened nor printed
assert code == 1 and "не найден браузер" in out and LINK not in out and len(opened) == 1
assert [s[1] for s in sent[n:]] == [run.API + "/connections"]  # the profile is not created twice
assert LINK not in out and "login.invalid" not in out and LINK not in on_disk()  # the link is not printed or stored

replies[("POST", "/profiles")] = (201, {"id": "prof_000001", "effectiveContentRetention": "standard"})
state_file = run.state_path()
saved = state_file.read_text(encoding="utf-8")
state_file.unlink()
n = len(sent)
code, out = cli("connect", "--confirm")  # condition 7: the mode did not switch on -> stop before the connection
assert code == 1 and "не включился" in out and len(sent) == n + 1
state_file.write_text(saved, encoding="utf-8")

replies[("GET", "/connections/conn_445566")] = (200, {"id": "conn_445566", "status": "connected", "accountIds": ["acc_112233"]})
account = {"id": "acc_112233", "platform": "tiktok", "username": NAME.upper(), "displayName": "Some Name",
           "requestedScopeAreas": ["posting"], "profileUrl": "https://www.tiktok.com/@" + NAME}
replies[("GET", "/accounts/acc_112233")] = (200, account)
replies[("GET", "/accounts/acc_112233/publishing-limits")] = (200, {"platform": "tiktok", "creator": {"nickname": "Nick Name"},
                                                                     "privacyLevels": [{"value": "SELF_ONLY"}]})
n = len(sent)
code, out = cli("check", "--confirm")
assert code == 0 and "аккаунт: совпал" in out and len(sent) == n + 3, out
for secret in (NAME, NAME.upper(), "acc_112233", "conn_445566", "prof_778899", "Some Name", "Nick Name", KEY):
    assert secret not in out and secret not in on_disk(), secret
assert "tiktok.com" not in on_disk() and "X-RateLimit" not in on_disk() and '"x-ratelimit-remaining": "59"' in on_disk()

replies[("GET", "/accounts/acc_112233")] = (200, {**account, "username": "another_one"})
code, out = cli("check", "--confirm")
assert code == 1 and "аккаунт: не совпал" in out and "another_one" not in out
replies[("GET", "/accounts/acc_112233")] = (200, {**account, "requestedScopeAreas": None})  # null = every area
assert cli("check", "--confirm")[0] == 1
replies[("GET", "/accounts/acc_112233")] = (200, account)
replies[("GET", "/accounts/acc_112233/publishing-limits")] = (200, {"privacyLevels": [{"value": "PUBLIC_TO_EVERYONE"}]})
code, out = cli("check", "--confirm")
assert code == 1 and "SELF_ONLY среди уровней видимости нет" in out

# ── 16.7: timeout and 5xx never cause a second POST ──────────────────────────
MEDIA = "https://media.invalid/files/" + uuid.uuid4().hex + ".mp4"
PUT = "https://storage.invalid/put?signature=" + uuid.uuid4().hex
replies[("POST", "/media/uploads")] = (201, {"id": "upl_998877", "uploadUrl": PUT, "url": MEDIA, "expiresIn": 3600})
replies[("POST", "/media/uploads/upl_998877/complete")] = (200, {"id": "upl_998877", "url": MEDIA, "status": "completed"})
replies[("POST", "/posts/validations")] = (200, {"valid": True, "issues": [], "destinations": []})
code, out = cli("send", "--confirm")
assert code == 1 and "--account-private-confirmed" in out and not any("/media" in s[1] for s in sent)


def fresh_state():
    run.write_json(state_file, {"profileId": "prof_778899", "connectionId": "conn_445566", "accountId": "acc_112233"})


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
    assert code == 1 and "ОСТАНОВКА" in out and text in out and "на телефоне" in out, out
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

replies[("POST", "/posts/post_334455/hide")] = (200, {"id": "post_334455", "hidden": True})
replies[("DELETE", "/accounts/acc_112233")] = (202, {"id": "job_1", "status": "queued", "result": {"purged": True}})
n = len(sent)
code, out = cli("revoke", "--confirm")
assert code == 0 and not state_file.exists(), out
assert [(s[0], s[1]) for s in sent[n:]] == [("POST", run.API + "/posts/post_334455/hide"),
                                           ("DELETE", run.API + "/accounts/acc_112233?purge=true")]
assert sent[-1][2].get("Idempotency-Key")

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
