"""Check 17: direct posts of an artificial video, visible to everyone, into the test TikTok account through Zernio
(plan/STAGE_01.md, check 17; docs/stage01/17_zernio_direct.md — what the documentation says). Two posts at most: the first
(done on 24.12.2026) and, with --second, one more with comments, duets and stitches on. Each has its own mark; no third.

Every command only lists its calls; it makes them with --confirm, and only after the user's "yes" the plan names.
The key, links, ids and the account name never reach the output.

  python run.py connect [--confirm]   step 17.4: find the trial profile, login link in a private window
  python run.py check   [--confirm]   step 17.5: the connected account is the expected one, no extra permissions
  python run.py prepare [--confirm]   step 17.6: a new video, upload, check of the body without creating a post
  python run.py send    [--confirm --publish-to-everyone --clip NNNN]
                                      step 17.8 (NNNN: the clip the user said yes to, printed by `prepare`):
                                      limits, the check again, ONE public post, up to five reads. Runs for
                                      up to 10 minutes: its output must be watched live, it says when to close the account
  python run.py revoke  [--confirm]   step 17.10: delete or hide the records of both posts, disconnect with purge

The second post (steps 17.6-2 and 17.8-2), only after the first:
  python run.py prepare --second [--confirm]
  python run.py send    --second [--confirm --publish-to-everyone --clip NNNN]

Tests, no network: python stage01/check17_zernio_direct/test_check17.py
"""
import argparse
import contextlib
import hashlib
import json
import os
import re
import subprocess
import sys
import time
import urllib.parse
import uuid
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from check16_zernio import run as c16  # noqa: E402
from check16_zernio.run import API, API_V1, ID, PUBLIC, V1_CONNECT, Stop, field, need_id  # noqa: E402
from common.paths import DATA  # noqa: E402
from common.swipe import write_json  # noqa: E402

OUT = DATA / "check17"
ALLOWED = [("GET", "/profiles"), ("GET", "/accounts"), ("GET", f"/accounts/{ID}/publishing-limits"),
           ("POST", "/media/uploads"), ("POST", f"/media/uploads/{ID}/complete"),
           ("POST", "/posts/validations"), ("POST", "/posts"), ("GET", f"/posts/{ID}"),
           ("POST", f"/posts/{ID}/hide"), ("DELETE", f"/posts/{ID}"), ("DELETE", f"/accounts/{ID}")]
READS = (30, 60, 180, 300, 600)  # seconds after the POST
LIMIT = 15 * 60  # condition 3: the account is closed by then whatever happened
PUBLISH = False  # set by `send --publish-to-everyone` only
SECOND = False  # set by `prepare --second` and `send --second` only: the second post, comments, duets and stitches on
NAME_KNOWN = True  # False: the account name was not read, so it cannot be hidden in the texts of the service

TRANSPORT = c16._http  # replaced in the tests
SLEEP = time.sleep
CLOCK = time.time

NOT_SENT = ("В этом запуске POST не отправлен и исключение не использовано. Если аккаунт TikTok уже открыт — закройте его "
            "СЕЙЧАС. Дальше — по условию 8: доклад диспетчеру, решение пользователя.")
SENT = ("ЧТО ДЕЛАТЬ СЕЙЧАС (условие 8): 1) закройте аккаунт TikTok, не дожидаясь предела; 2) ролик появился — удалите "
        "его, в том числе из «Недавно удалённых»; 3) сразу отзыв доступа (команда revoke); 4) посмотрите профиль "
        "через 10 минут и завтра: поздно появившийся ролик удалите. Повторной отправки не будет.")
NO_FLAG = ("В этом запуске POST не отправлен: первая публикация уже сделана, вторая — только с флагом --second. Если аккаунт "
           "TikTok уже открыт — закройте его СЕЙЧАС. Дальше — доклад диспетчеру.")


class Refused(Stop):
    """The service answered 4xx: it did not do what was asked."""


def tell(*parts) -> None:
    """A line that must not break anything: a closed output goes to stderr, and if that is closed too, is dropped."""
    try:
        c16.say(*parts)
    except (OSError, ValueError):
        with contextlib.suppress(OSError, ValueError):
            print(c16.scrub(" ".join(str(p) for p in parts)), file=sys.stderr)


def say(*parts) -> None:
    """Before the POST a failed print stops (the limit must be seen); after it nothing may hide the outcome."""
    (tell if mark_path().exists() else c16.say)(*parts)


# ── own state and the mark "the exception is used" ───────────────────────────

def state_path() -> Path:
    return c16.SECRETS_DIR / "zernio_direct_state.json"  # ids and the media address: not for the data folder


def load_state() -> dict:
    st = json.loads(state_path().read_text(encoding="utf-8")) if state_path().exists() else {}
    c16.remember(st)
    return st


def save_state(st: dict) -> None:
    c16.remember(st)
    write_json(state_path(), st)


def slot(key: str) -> str:
    """The state keeps the clip and the record of the second post beside those of the first: `revoke` needs both records."""
    return key + "2" if SECOND else key


def marks() -> tuple[Path, Path]:
    return OUT / "exception_used.json", OUT / "exception_used_2.json"  # no command deletes them


def mark_path() -> Path:
    return marks()[SECOND]


def mark_refusals() -> list[str]:
    first, second = (m.exists() for m in marks())
    if SECOND and not first:
        return ["отметки первой публикации нет, а вторая бывает только после первой"]
    if second or (first and not SECOND):
        return ["исключение уже использовано"]
    st = load_state()  # a lost mark does not give the exception back: the record of the post is in the state too
    if st.get("post2") or (st.get("post") and not SECOND):
        return ["исключение уже использовано: отметки нет, но запись публикации есть в состоянии"]
    return []


def settings() -> str:
    return "Комментарии, дуэты и сшивки " + (
        "ВКЛЮЧЕНЫ: пока ролик виден, посторонние могут его комментировать и использовать, их видео удалить нельзя."
        if SECOND else "выключены.")


def use_exception() -> None:
    """Condition 7: written before the POST; "x" lets only one writer through, even with two runs at once."""
    try:
        OUT.mkdir(parents=True, exist_ok=True)
        with open(mark_path(), "x", encoding="utf-8") as f:
            f.write(json.dumps({"used": time.strftime("%Y-%m-%d %H:%M:%S")}))
            f.flush()
            os.fsync(f.fileno())
    except OSError as e:
        raise Stop(f"отметка «исключение использовано» не записалась ({type(e).__name__}): POST не отправлен") from None


# ── refusals (condition 5) ───────────────────────────────────────────────────

def reference(prepared: dict, account_id: str) -> dict:
    """The only post body there is; the second post differs in the clip, its number and the three settings."""
    return {"content": f"Проверка видео {prepared['counter']}",
            "mediaItems": [{"type": "video", "url": prepared["mediaUrl"]}],
            "platforms": [{"platform": "tiktok", "accountId": account_id, "platformOptions": {
                "draft": False, "privacyLevel": PUBLIC, "allowComment": SECOND, "allowDuet": SECOND,
                "allowStitch": SECOND, "contentPreviewConfirmed": True, "expressConsentGiven": True}}],
            "publishNow": True}


def body_hash(body) -> str:
    return hashlib.sha256(json.dumps(body).encode("utf-8")).hexdigest()


def file_hash(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def second_refusals(st: dict) -> list[str]:
    """The record of the first post must stay known to `revoke`, and its clip never goes again."""
    if not SECOND:
        return []
    first, new = st.get("prepared"), st.get("prepared2")
    if not first or not field(st, "post", "id"):
        return ["в состоянии нет ролика или записи первой публикации"]
    if new and any(new[k] == first[k] for k in ("counter", "fileHash", "mediaUrl")):
        return ["это ролик первой публикации, второй раз он не уходит"]
    return []


def post_refusals(path: str, body, headers: dict) -> list[str]:
    """Why this post body may not go to the network. The state is read from the disk, not taken from the caller."""
    st = load_state()
    prepared, account_id = st.get(slot("prepared")), st.get("accountId")
    if path not in c16.POST_PATHS:
        return ["тело поста — не на один из двух разрешённых адресов"]
    if not prepared or not account_id:
        return ["нет сверенного аккаунта или подготовки (шаги 17.5 и 17.6)"]
    r = second_refusals(st)
    # texts, not dicts: for Python False == 0 and True == 1
    if json.dumps(body) != json.dumps(reference(prepared, account_id)):
        r.append("тело отличается от эталона")
    if body_hash(body) != prepared["bodyHash"]:
        r.append("хэш тела не совпал с сохранённым в шаге 17.6")
    video = OUT / prepared["file"]
    if not video.exists() or file_hash(video) != prepared["fileHash"]:
        r.append("хэш файла не совпал с сохранённым в шаге 17.6")
    if path == "/posts":
        if not PUBLISH:
            r.append("нет флага --publish-to-everyone")
        if prepared.get("valid") is not True:
            r.append("проверка шага 17.6 не пройдена")
        if not headers.get("Idempotency-Key"):
            r.append("нет заголовка Idempotency-Key")
        r += mark_refusals()
    return r


def check_call(method: str, path: str, body, headers: dict, query: str = "", base: str = API) -> None:
    """The one gate every call to the service passes."""
    if base != API:
        return c16.check_call(method, path, body, headers, query, base)  # v1: the login link with scopes=posting only
    r = []
    if not any(m == method and re.fullmatch(p, path) for m, p in ALLOWED):
        r.append(f"вызов {method} {path} не из списка шагов плана")
    if (method == "POST" and path in c16.POST_PATHS) or (isinstance(body, dict) and "platforms" in body):
        r += post_refusals(path, body, headers)
    if r:
        raise Stop("отказ, в сеть ничего не ушло: " + "; ".join(r))


# ── answers ──────────────────────────────────────────────────────────────────

def cleaned(ans):
    return c16.clean(ans) if NAME_KNOWN else "<скрыто: имя аккаунта не прочиталось>"


def shown(ans) -> str:
    return json.dumps(cleaned(ans), ensure_ascii=False)


def validation_refusals(ans) -> list[str]:
    """Condition 6. The documentation does not describe the answer for a direct post: anything unclear stops."""
    r = []
    if field(ans, "valid") is not True:
        r.append("valid не true")
    if field(ans, "issues") != []:
        r.append("в issues есть замечания или это не список")
    legs = field(ans, "destinations")
    if not isinstance(legs, list) or len(legs) != 1 or field(legs[0], "platform") != "tiktok":
        return r + ["назначений не ровно одно (tiktok)"]
    direct = field(legs[0], "tiktokDirectPost")
    if not isinstance(direct, dict):
        return r + ["tiktokDirectPost — не объект"]
    if direct.get("canPublish") is not True:
        r.append("canPublish не true")
    reason = direct.get("reason")
    if not isinstance(reason, str) or not reason.strip():
        r.append("reason — не текст")
    elif "draft" in reason.lower():
        r.append("reason называет запрос черновиком")
    return r


def validate(body: dict) -> dict:
    """Returns tiktokDirectPost as the user is shown it, without the field that changes by itself."""
    _, ans = call("post_validation", "POST", "/posts/validations", body)
    say("ответ проверки без создания поста:", shown(ans))  # the decision after a stop is made by this line
    r = validation_refusals(ans)
    if r:
        raise Stop("проверка без создания поста (условие 6): " + "; ".join(r) + " — остановка")
    direct = ans["destinations"][0]["tiktokDirectPost"]
    return {k: v for k, v in direct.items() if k != "alreadyPostedToday"}


def progress(ans, sent_at: float) -> bool:
    """Says what an answer about the post shows. True: published and the address is there. Stops by condition 8."""
    legs = field(ans, "platforms")
    legs = [x for x in legs if isinstance(x, dict)] if isinstance(legs, list) else []
    statuses = [field(ans, "status")] + [x.get("status") for x in legs]
    has = {k: "есть" if any(x.get(k) for x in legs) else "нет" for k in ("platformPostId", "platformPostUrl")}
    say(f"  +{CLOCK() - sent_at:.0f} с: запись {statuses[0]}, назначение {', '.join(map(str, statuses[1:])) or 'не показано'}, "
        f"publishedAt {', '.join(str(x.get('publishedAt')) for x in legs)}, адрес: {has['platformPostUrl']}, "
        f"platformPostId: {has['platformPostId']}")
    # `hold` is the second kind of waiting the documentation names: the leg waits for the account and goes by itself
    if any(x.get("deferral") is not None or x.get("hold") is not None for x in legs):
        raise Stop("ОСТАНОВКА: назначение ждёт и опубликуется само, без предела по времени: "
                   + shown([{k: x.get(k) for k in ("deferral", "hold")} for x in legs]))
    if "failed" in statuses or "cancelled" in statuses:
        raise Stop("ОСТАНОВКА: публикация не удалась: " + shown([x.get("error") for x in legs])
                   + " По документации ролик при этом всё же может выйти: проверьте профиль.")
    return "published" in statuses[1:] and has["platformPostUrl"] == "есть"


# ── network: one attempt per call ────────────────────────────────────────────

def record(name: str, data: dict) -> None:
    folder = OUT / "answers"
    folder.mkdir(parents=True, exist_ok=True)
    write_json(folder / f"{time.strftime('%Y%m%d_%H%M%S')}_{name}.json", data)


def call(name: str, method: str, path: str, body=None, headers: dict | None = None, query: str = "", base: str = API):
    """One call to the service. Returns (status, answer). The answer is on the disk already cleaned."""
    headers = dict(headers or {})
    check_call(method, path, body, headers, query, base)
    headers["Authorization"] = "Bearer " + c16.api_key()
    if method != "GET":
        headers.setdefault("Idempotency-Key", str(uuid.uuid4()))
    data = None
    if body is not None:
        data = json.dumps(body).encode("utf-8")
        headers["Content-Type"] = "application/json"
    posting = (method, path) == ("POST", "/posts")
    if posting:
        use_exception()  # here, so that no way to the POST goes round the mark

    def attempt(what: str, write, *args) -> None:
        """After the POST a failed write is reported: it must not hide the outcome."""
        try:
            write(*args)
        except Exception as e:
            if not posting:
                raise
            say(f"  {name}: {what} не записался на диск ({type(e).__name__}), работа продолжается")

    started = time.monotonic()
    try:
        status, resp_headers, raw = TRANSPORT(method, base + path + query, headers, data)
    except Exception as e:  # the text of a network error can hold the address: only its kind is shown
        attempt("исход", record, name, {"call": name, "error": type(e).__name__})
        raise Stop(f"{name}: ответа нет ({type(e).__name__}). Вызов не повторяется.") from None
    ms = round((time.monotonic() - started) * 1000)
    try:
        ans = json.loads(raw) if raw else None
    except ValueError:
        ans = None
    c16.remember(ans)
    if posting and isinstance(field(ans, "id"), str) and ans["id"]:  # first of all: `revoke` deletes the record by it
        attempt("идентификатор записи", lambda: save_state(
            {**load_state(), slot("post"): {"id": ans["id"], "status": field(ans, "status")}}))
    limits = {k.lower(): v for k, v in resp_headers.items() if k.lower() in c16.LIMIT_HEADERS}
    attempt("ответ", record, name, {"call": name, "status": status, "ms": ms, "limits": limits, "answer": cleaned(ans)})
    say(f"  {name}: {status}, {ms} мс")
    if not 200 <= status < 300:
        raise (Refused if 400 <= status < 500 else Stop)(f"{name}: ответ {status}, вызов не повторяется: {shown(ans)}")
    return status, ans


# ── commands ─────────────────────────────────────────────────────────────────

def cmd_connect(a) -> None:
    if not c16.planned(a, "Шаг 17.4. Аккаунт TikTok закрыт; в TikTok эти вызовы ничего не отправляют:", [
            "GET /v2/profiles — найти профиль пробы (probe-…) в режиме без хранения; новый не создаётся",
            "GET /v1/connect/tiktok?profileId=…&scopes=posting — ссылка входа с правами только «публикация»; "
            "открывается в приватном окне и не печатается"]):
        return
    _, ans = call("profiles", "GET", "/profiles")
    rows = field(ans, "data")
    if not isinstance(rows, list) or field(ans, "pagination", "hasMore") is not False:
        raise Stop("список профилей неполный или непонятный — остановка")
    probes = [x for x in rows if str(field(x, "name")).startswith("probe-")]
    if len(probes) != 1:
        raise Stop(f"профилей пробы: {len(probes)}, нужен ровно один — остановка, новый не создаётся")
    if field(probes[0], "effectiveContentRetention") != "none":
        raise Stop("у профиля пробы не режим без хранения содержимого — остановка")
    st = {"profileId": need_id(probes[0], "профиль")}
    save_state(st)
    query = "?" + urllib.parse.urlencode({"profileId": st["profileId"], "scopes": "posting"})
    _, ans = call("connect_link", "GET", V1_CONNECT, query=query, base=API_V1)
    c16.open_private(field(ans, "authUrl"))
    say("Открыто приватное окно. ОСТАНОВИТЕСЬ ДО СОГЛАСИЯ: сверьте имя аккаунта и скажите сессии, чья это страница, "
        "какое приложение и какие права названы (без имени аккаунта). Соглашаться — только после второго «да». Не "
        "TikTok, не тот аккаунт, лишние права, перевод аккаунта в бизнес — закройте окно; дальше отзыв (revoke).")


def profile_accounts(st: dict) -> list:
    if not st.get("profileId"):
        raise Stop("профиля пробы в состоянии нет: шаг 17.4 не начинался")
    query = "?" + urllib.parse.urlencode({"profileId": st["profileId"], "include": "permissions"})
    _, ans = call("accounts", "GET", "/accounts", query=query)
    rows = field(ans, "data")
    if not isinstance(rows, list):
        raise Stop("список аккаунтов не пришёл — остановка")
    return rows


def cmd_check(a) -> None:
    if not c16.planned(a, "Шаг 17.5. Только чтение:", [
            "GET /v2/accounts?profileId=…&include=permissions — аккаунт профиля пробы: имя и выданные права"]):
        return
    expected = c16.hide_account_name()
    st = load_state()
    st.pop("accountId", None)  # an account that stops matching must not stay usable for `send`
    save_state(st)
    accounts = profile_accounts(st)
    if len(accounts) != 1:
        raise Stop(f"аккаунтов у профиля пробы: {len(accounts)}, нужен ровно один — остановка")
    acc = accounts[0]
    same = str(field(acc, "username") or "").lstrip("@").lower() == expected.lower()
    say("аккаунт:", "совпал" if same else "не совпал")
    if not same or field(acc, "platform") != "tiktok" or field(acc, "status") != "connected":
        raise Stop("подключён не ожидаемый тестовый аккаунт или он не connected — остановка, отзыв (revoke)")
    granted = field(acc, "permissions")
    if not isinstance(granted, list) or not all(isinstance(x, str) for x in granted):
        raise Stop("выданные права не показаны списком: сверить их нечем — остановка")
    say("выданные права:", ", ".join(granted))
    extra = sorted(set(granted) - c16.PERMISSIONS)
    if extra or field(acc, "requestedScopeAreas") != ["posting"]:
        raise Stop("права шире «публикации»: " + (", ".join(extra) or "запрошенные области") + " — остановка, отзыв (revoke)")
    st["accountId"] = need_id(acc, "аккаунт")
    save_state(st)
    say("Посмотрите на телефоне: есть ли сервис в списке приложений TikTok и под каким именем.")


def make_video() -> tuple[Path, int]:
    OUT.mkdir(parents=True, exist_ok=True)
    counter = int(time.time()) % 9000 + 1000  # four digits: condition 4
    out = OUT / f"bars_{counter}.mp4"
    subprocess.run(c16.video_cmd(out, counter), check=True)
    return out, counter


def cmd_prepare(a) -> None:
    if not c16.planned(a, f"Шаг 17.6{'-2, вторая публикация' * SECOND}. Аккаунт TikTok закрыт; в TikTok эти вызовы "
                          "ничего не отправляют (сначала локально создаётся новый ролик: полосы, счётчик кадров, тишина):", [
            "POST /v2/media/uploads — адрес загрузки (имя файла video.mp4)",
            "PUT файла в хранилище сервиса — файл получает публичный адрес",
            "POST /v2/media/uploads/{id}/complete — подтверждение загрузки",
            "POST /v2/posts/validations — проверка тела будущего поста без его создания. " + settings()]):
        return
    st = load_state()
    st.pop(slot("prepared"), None)
    if not st.get("accountId"):
        raise Stop("нет сверенного аккаунта: сначала шаг 17.5")
    if r := second_refusals(st):
        raise Stop("отказ, в сеть ничего не ушло: " + "; ".join(r))
    save_state(st)
    video, counter = make_video()
    _, up = call("upload_start", "POST", "/media/uploads",
                 {"filename": "video.mp4", "contentType": "video/mp4", "size": video.stat().st_size})
    target = field(up, "uploadUrl")
    if not isinstance(target, str) or not target.startswith("https://"):
        raise Stop("в ответе нет адреса загрузки")
    try:  # the storage is another host: no key goes there
        status, _, _ = TRANSPORT("PUT", target, {"Content-Type": "video/mp4"}, video.read_bytes())
    except Exception as e:
        raise Stop(f"PUT файла: ответа нет ({type(e).__name__}). Ничего не повторяется.") from None
    say(f"  upload_put: {status}")
    if not 200 <= status < 300:
        raise Stop(f"PUT файла: ответ {status} — остановка")
    _, done = call("upload_complete", "POST", f"/media/uploads/{need_id(up, 'загрузка')}/complete")
    media_url = field(done, "url") or field(up, "url")
    if not isinstance(media_url, str) or not media_url.startswith("https://"):
        raise Stop("в ответе нет адреса файла")
    prepared = {"file": video.name, "fileHash": file_hash(video), "counter": counter, "mediaUrl": media_url}
    body = reference(prepared, st["accountId"])
    p = st[slot("prepared")] = {**prepared, "bodyHash": body_hash(body)}
    save_state(st)
    p["direct"] = validate(body)
    p["valid"] = True
    save_state(st)
    say(f"Готово. Номер ролика: {counter} (в команде send — {'--second ' * SECOND}--clip {counter}). Посмотрите ролик: {video}\n"
        f"Описание: «{body['content']}». Уровень: «для всех». {settings()} reason: «{p['direct']['reason']}». "
        f"Дальше — шаг 17.7{'-2' * SECOND}: профиль глазами постороннего и "
        f"{'отдельное' if SECOND else 'третье'} «да».")


def cmd_send(a) -> None:
    st = load_state()
    p = st.get(slot("prepared"))
    clip = (f"описание «{reference(p, '')['content']}», файл {p['file']}, reason из шага 17.6: "
            f"{shown(field(p, 'direct', 'reason'))}") if p else "ролика нет: шаг 17.6 не сделан"
    if not c16.planned(a, f"Шаг 17.8{'-2, вторая публикация' * SECOND}. Публикует ТОЛЬКО вызов 3: ролик сразу увидят все:", [
            "GET /v2/accounts/{id}/publishing-limits — предлагает ли сервис уровень «для всех»",
            "POST /v2/posts/validations — проверка того же тела для открытого аккаунта",
            f"POST /v2/posts — ОДИН раз: {clip}; draft false, privacyLevel PUBLIC_TO_EVERYONE («для всех»), publishNow true, "
            f"allowComment, allowDuet и allowStitch {str(SECOND).lower()}. {settings()} "
            "contentPreviewConfirmed и expressConsentGiven true (отметки согласия от имени пользователя)",
            "GET /v2/posts/{id} — до пяти чтений: через 30 секунд, 1, 3, 5 и 10 минут"]):
        return
    if not p or not st.get("accountId"):
        raise Stop("нет сверенного аккаунта или подготовки (шаги 17.5 и 17.6)")
    if a.clip != str(p["counter"]):  # the third yes is for one clip, not for whatever was prepared last
        raise Stop(f"--clip {a.clip or 'не задан'}, а подготовлен ролик {p['counter']}: «да» дано не на него — отказ, "
                   "в сеть ничего не ушло")
    body, headers = reference(p, st["accountId"]), {"Idempotency-Key": str(uuid.uuid4())}
    check_call("POST", "/posts", body, headers)  # every refusal before the first call, and again at the POST itself
    _, lim = call("publishing_limits", "GET", f"/accounts/{st['accountId']}/publishing-limits", query="?mediaType=video")
    levels = field(lim, "privacyLevels")
    levels = [field(x, "value") for x in levels] if isinstance(levels, list) else []
    say("уровни видимости:", ", ".join(map(str, levels)) or "нет", "| canPostMore:", field(lim, "canPostMore"))
    if PUBLIC not in levels or field(lim, "canPostMore") is not True:
        raise Stop("сервис не предлагает PUBLIC_TO_EVERYONE или canPostMore не true — остановка")
    direct, approved = validate(body), p.get("direct")
    if json.dumps(direct, sort_keys=True) != json.dumps(approved, sort_keys=True):  # the third yes named the old one
        raise Stop(f"tiktokDirectPost изменился после шага 17.6: было {shown(approved)}, стало {shown(direct)} — остановка")
    sent_at = CLOCK()
    look = " Убедитесь на телефоне, что все три включены." * SECOND
    say(f"POST: {time.strftime('%H:%M:%S', time.localtime(sent_at))}. ПРЕДЕЛ: "
        f"{time.strftime('%H:%M:%S', time.localtime(sent_at + LIMIT))} — к этому времени (или раньше, по таймеру на "
        "телефоне) закройте аккаунт ПРИ ЛЮБОМ исходе, даже если ролика нет или он не удаляется.\n"
        f"{settings()}{look}\n"
        "Ролик появился — проверьте его (шаг 17.9), СРАЗУ удалите, в том числе из «Недавно удалённых», и закройте "
        "аккаунт. Чтений скрипта и адреса не ждите.")
    _, ans = call("post_create", "POST", "/posts", body, headers)
    # saved in call() already; once more, in case that write failed
    post = st[slot("post")] = {"id": need_id(ans, "запись поста"), "status": field(ans, "status")}
    save_state(st)
    done = progress(ans, sent_at)
    for offset in READS:
        if done:
            break
        SLEEP(max(0, sent_at + offset - CLOCK()))
        try:
            _, ans = call("post_read", "GET", f"/posts/{post['id']}")
        except Stop as e:  # a failed read changes nothing at TikTok: the next one comes at its own time
            say(e)
            continue
        post["status"] = field(ans, "status")
        save_state(st)
        done = progress(ans, sent_at)
    if post["status"] != "published":
        raise Stop("чтения кончились, сервис не вернул published")
    apps = ("потом опишите сессии список приложений TikTok (есть ли сервис, под каким именем), и только после этого"
            if SECOND else "и сразу")
    say("Сервис вернул published" + ("." if done else ", адрес за 10 минут не пришёл.")
        + f" {settings()} Ролик удалите, аккаунт закройте, если ещё не сделали, {apps} отзыв доступа (команда revoke).")


def drop_record(post: dict) -> None:
    """Deletes the post record; a published one cannot be deleted, only hidden."""
    if post.get("status") != "published":
        try:
            _, ans = call("post_delete", "DELETE", f"/posts/{post['id']}")
            return say("запись удалена:", shown(field(ans, "deleted")))
        except Refused as e:
            say(e)
    _, ans = call("post_hide", "POST", f"/posts/{post['id']}/hide")
    say("запись скрыта:", shown(field(ans, "hidden")))


def cmd_revoke(a) -> None:
    st = load_state()
    posts = [k for k in ("post", "post2") if st.get(k)]  # the records of the first and of the second post
    calls = ["DELETE /v2/posts/{id} — удалить запись поста; опубликованная не удаляется — тогда POST /v2/posts/{id}/hide, "
             "скрыть (необратимо). Сбой этого шага отключение не отменяет"] * len(posts)
    if not st.get("accountId"):
        calls.append("GET /v2/accounts?profileId=… — найти подключённый аккаунт (шаг 17.5 его не сохранил)")
    calls += ["DELETE /v2/accounts/{id}?purge=true — отключить аккаунт с немедленным удалением",
              "локально: удалить zernio_direct_state.json в папке секретов; отметки «исключение использовано» остаются"]
    if not c16.planned(a, "Шаг 17.10. Отзыв доступа (список приложений TikTok пользователь смотрит до и сразу после):", calls):
        return
    for key in posts:
        try:
            drop_record(st[key])
            del st[key]  # a rerun after a failed disconnect does not call it again
            save_state(st)
        except Exception as e:
            say(f"Запись {'второй' if key == 'post2' else 'первой'} публикации не удалена и не скрыта —", e,
                "Отключение аккаунта всё равно выполняется.")
    ids = [st["accountId"]] if st.get("accountId") else [need_id(x, "аккаунт") for x in profile_accounts(st)]
    if not ids:
        say("У профиля пробы подключённых аккаунтов нет: отключать нечего.")
    for account_id in ids:
        status, ans = call("account_disconnect", "DELETE", f"/accounts/{account_id}", query="?purge=true")
        say(f"отключение: ответ {status}, задание {shown(field(ans, 'status'))}")
    state_path().unlink(missing_ok=True)
    say("Файл состояния удалён. Пользователь: сразу посмотрите список приложений TikTok (остался сервис — уберите руками и "
        "скажите сессии), отзовите ключ в кабинете, удалите zernio.json, через 10 минут посмотрите профиль.")


COMMANDS = {"connect": cmd_connect, "check": cmd_check, "prepare": cmd_prepare, "send": cmd_send, "revoke": cmd_revoke}


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=list(COMMANDS))
    ap.add_argument("--confirm", action="store_true", help="make the listed calls (after the user's yes)")
    ap.add_argument("--publish-to-everyone", action="store_true", help="send: the third yes, one post visible to everyone")
    ap.add_argument("--clip", metavar="NNNN", help="send: the number of the clip the third yes was given for")
    ap.add_argument("--second", action="store_true",
                    help="prepare, send: the second post, with comments, duets and stitches on")
    a = ap.parse_args(argv)
    global PUBLISH, SECOND, NAME_KNOWN
    NAME_KNOWN = True
    PUBLISH = a.publish_to_everyone and a.cmd == "send"
    SECOND = a.second and a.cmd in ("prepare", "send")
    no_flag = not SECOND and [m.exists() for m in marks()] == [True, False]
    if hasattr(sys.stdout, "reconfigure"):  # line by line: "close the account" must not wait in a buffer for 10 minutes
        sys.stdout.reconfigure(encoding="utf-8", line_buffering=True)
    try:
        if a.confirm or a.cmd == "send":  # the list of `send` shows a text of the service too
            try:
                c16.hide_account_name()
            except Stop as e:
                if a.confirm and a.cmd != "revoke":
                    raise
                NAME_KNOWN = False  # the revocation does not need the name, only its hiding
                tell(f"ВНИМАНИЕ: {e}. Тексты ответов сервиса поэтому не показываются.")
        if a.confirm:
            if a.cmd != "revoke" and (r := mark_refusals()):
                raise Stop(f"{r[0]}: новая попытка — только по новому решению пользователя; "
                           "разрешён только отзыв (revoke)" + "; вторая публикация — с флагом --second" * no_flag)
        COMMANDS[a.cmd](a)
    except BaseException as e:  # Ctrl+C too; no traceback: it could show an address or the key
        tell(str(e) if isinstance(e, Stop) else f"остановка: {type(e).__name__}: {e}")
        if a.cmd == "send" and a.confirm:
            tell(NO_FLAG if no_flag else f"{SENT} {settings()}" if mark_path().exists() else NOT_SENT)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
