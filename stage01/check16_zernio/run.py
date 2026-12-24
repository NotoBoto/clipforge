"""Check 16: trial of an intermediary (Zernio, API v2) — a draft of an artificial video into the test TikTok
account (plan/STAGE_01.md, check 16; docs/stage01/16_zernio.md, section 16.1 — where every path below comes from).

Every network command only lists its calls; it makes them with --confirm, and each --confirm needs the user's
own "yes" for that step of the plan. The key, links, ids and the account name never reach the output.

  python run.py video                 artificial video (bars and a frame counter) -> data folder, no network
  python run.py connect [--confirm]   step 16.5: profile without content retention, login link (the one call of
                                      API v1, scopes=posting) in a private window
  python run.py check   [--confirm]   step 16.6: the connected account is the expected one; what it may publish
  python run.py send    [--confirm --account-private-confirmed [--public-level-confirmed]]
                                      step 16.7: upload, check without creating, ONE draft post, one read
  python run.py read    [--confirm]   one read of the post, when `send` stopped before its own read
  python run.py repeat  [--confirm]   step 16.9: the same request with the same idempotency key, one read
  --public-level-confirmed            send only: the service offers no SELF_ONLY, so the draft goes with
                                      PUBLIC_TO_EVERYONE (the user's decision of 24.12.2026: one test draft, only
                                      together with draft: true). `repeat` never sends such a body
  python run.py revoke  [--confirm]   step 16.11: hide or delete the post record, disconnect with purge

Tests, no network: python stage01/check16_zernio/test_check16.py
"""
import argparse
import json
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common.paths import DATA, DEV, labels  # noqa: E402
from common.swipe import write_json  # noqa: E402

API = "https://api.zernio.com/v2"
OUT = DATA / "check16"
SECRETS_DIR = Path(os.environ.get("CLIPFORGE_SECRETS") or DEV / "secrets")
ACCOUNT_LABEL = "тестовый аккаунт"  # key of labels.json: the name of the test TikTok account
W, H = 720, 1280  # condition 2: not larger than 1080x1920
# The one call of API v1 (the user's decision of 24.12.2026, "Старым вызовом v1"): the login link with the
# permissions narrowed to "posting" — v2 documents no field for that. GET only, this path only, scopes=posting only.
API_V1 = "https://zernio.com/api/v1"
V1_CONNECT = "/connect/tiktok"
# What TikTok may show on the consent screen for scopes=posting (16.1); anything else granted stops `check`.
PERMISSIONS = {"video.publish", "video.upload", "user.info.basic", "user.info.username", "user.info.profile",
               "user.account.type", "video.list"}

ID = r"[A-Za-z0-9_-]+"
ALLOWED = [("POST", "/profiles"), ("GET", "/accounts"), ("GET", f"/accounts/{ID}/publishing-limits"),
           ("POST", "/media/uploads"), ("POST", f"/media/uploads/{ID}/complete"),
           ("POST", "/posts/validations"), ("POST", "/posts"), ("GET", f"/posts/{ID}"),
           ("POST", f"/posts/{ID}/hide"), ("DELETE", f"/posts/{ID}"), ("DELETE", f"/accounts/{ID}")]
POST_PATHS = ("/posts", "/posts/validations")  # the only two addresses a post body may go to
# Fields never shown or stored, by the last word of the name in snake_case ("valid" and "hidden" are not ids).
HIDE = re.compile(r"(^|_)(ids?|ur[li]|[a-z]*name|picture|avatar|token|key|email|phone|handle|by)$")


def hidden(key: str) -> bool:
    return bool(HIDE.search(re.sub(r"(?<=[a-z0-9])(?=[A-Z])", "_", key).lower()))
LIMIT_HEADERS = ("x-ratelimit-limit", "x-ratelimit-remaining", "x-ratelimit-reset", "retry-after")

PUBLIC = "PUBLIC_TO_EVERYONE"
PUBLIC_DRAFT = False  # set by `send --public-level-confirmed` only: the one test draft may carry PUBLIC (decision of 24.12.2026)
LOOK = (" Уровень в запросе — «для всех»: СРАЗУ посмотрите на телефоне входящие И ПРОФИЛЬ тестового аккаунта. "
        "Ролик опубликован — сразу удалите его на телефоне и скажите сессии: она останавливается и докладывает.")


def look(body) -> str:
    """What the user must do at once when this body carried the public level; empty otherwise."""
    return LOOK * (PUBLIC in json.dumps(body))

SECRET_VALUES: set[str] = set()  # the key, ids, addresses, the account name: replaced in everything printed


class Stop(Exception):
    """The script refuses or stops; the text is for the user and holds nothing secret."""


# ── nothing secret in the output or on the disk ──────────────────────────────

def scrub(text: str) -> str:
    for s in sorted(SECRET_VALUES, key=len, reverse=True):
        text = text.replace(s, "<скрыто>")
    return re.sub(r"https?://\S+", "<адрес>", text)


def say(*parts) -> None:
    print(scrub(" ".join(str(p) for p in parts)))


def remember(obj) -> None:
    """Every id, address and name of an answer or of the state becomes a value `scrub` replaces."""
    if isinstance(obj, dict):
        for k, v in obj.items():
            for s in (v if isinstance(v, list) else [v]):
                if hidden(k) and isinstance(s, str) and len(s) >= 4:
                    SECRET_VALUES.add(s)
            remember(v)
    elif isinstance(obj, list):
        for v in obj:
            remember(v)


def clean(obj, key: str = ""):
    """An answer as it may be written to the disk: no ids, names or addresses; empty stays empty (a null
    platformPostUrl must stay visible)."""
    if hidden(key) and obj:
        return "<скрыто>"
    if isinstance(obj, dict):
        return {k: clean(v, k) for k, v in obj.items()}
    if isinstance(obj, list):
        return [clean(v) for v in obj]
    return scrub(obj) if isinstance(obj, str) else obj


def api_key() -> str:
    try:
        key = json.loads((SECRETS_DIR / "zernio.json").read_text(encoding="utf-8"))["api_key"]
    except Exception:
        raise Stop("файл ключа zernio.json в папке секретов не читается или в нём нет поля api_key") from None
    if not isinstance(key, str) or not key:
        raise Stop("поле api_key в zernio.json пустое")
    SECRET_VALUES.add(key)
    return key


def state_path() -> Path:
    return SECRETS_DIR / "zernio_state.json"  # ids, the media address and the idempotency key: not for the data folder


def load_state() -> dict:
    st = json.loads(state_path().read_text(encoding="utf-8")) if state_path().exists() else {}
    remember(st)
    return st


def save_state(st: dict) -> None:
    remember(st)
    write_json(state_path(), st)


# ── refusals (condition 4): pure functions ───────────────────────────────────

def find(obj, key: str, path: tuple = ()) -> list[tuple]:
    """Paths of every `key` in a JSON tree."""
    out = []
    if isinstance(obj, dict):
        for k, v in obj.items():
            out += [path + (k,)] * (k == key) + find(v, key, path + (k,))
    elif isinstance(obj, list):
        for i, v in enumerate(obj):
            out += find(v, key, path + (i,))
    return out


def post_refusals(path: str, body, headers: dict) -> list[str]:
    """Why this post body may not go to the network; empty when it may. There is no switch that turns it off."""
    r = []
    if path not in POST_PATHS:
        r.append("адрес не из двух разрешённых (POST /v2/posts, POST /v2/posts/validations)")
    if not isinstance(body, dict):
        return r + ["тело запроса — не объект"]
    legs = body.get("platforms")
    if not isinstance(legs, list) or len(legs) != 1 or not isinstance(legs[0], dict):
        return r + ["в platforms не ровно один элемент"]
    options = legs[0].get("platformOptions")
    options = options if isinstance(options, dict) else {}
    if legs[0].get("platform") != "tiktok":
        r.append("площадка не tiktok")
    if options.get("draft") is not True:
        r.append("platforms[0].platformOptions.draft не равен true")
    if find(body, "draft") not in ([], [("platforms", 0, "platformOptions", "draft")]):
        r.append("поле draft стоит не на своём месте")
    for key in ("tiktokSettings", "platformSpecificData", "privacy_level"):
        if find(body, key):
            r.append(f"признак версии v1: {key}")
    for key in ("isDraft", "scheduledFor", "queuedFromProfile", "queueId"):
        if find(body, key):
            r.append(f"запрещённое поле {key}")
    if body.get("publishNow") is not True:
        r.append("publishNow не равен true")
    public = PUBLIC_DRAFT and options.get("privacyLevel") == PUBLIC and options.get("draft") is True
    if options.get("privacyLevel") != "SELF_ONLY" and not public:
        r.append("platforms[0].platformOptions.privacyLevel не равен SELF_ONLY (PUBLIC_TO_EVERYONE — только с "
                 "--public-level-confirmed и только при draft: true)")
    if json.dumps(body).count(PUBLIC) > public:  # with the flag: once, in its own place; without it: nowhere
        r.append("в теле есть PUBLIC_TO_EVERYONE" + " не на своём месте" * public)
    if path == "/posts" and not headers.get("Idempotency-Key"):
        r.append("у отправки нет заголовка Idempotency-Key")
    return r


def check_call(method: str, path: str, body, headers: dict, query: str = "", base: str = API) -> None:
    """The one gate every call to the service passes."""
    r = []
    if base != API:  # API v1: nothing but the login link with scopes=posting
        asked = urllib.parse.parse_qs(query.lstrip("?"), keep_blank_values=True)
        if (base, method, path, body) != (API_V1, "GET", V1_CONNECT, None) or set(asked) != {"profileId", "scopes"}:
            r.append("по v1 разрешён один вызов: GET /v1/connect/tiktok с profileId и scopes")
        elif asked["scopes"] != ["posting"]:
            r.append("scopes не равен posting")
    elif not any(m == method and re.fullmatch(p, path) for m, p in ALLOWED):
        r.append(f"вызов {method} {path} не из списка шагов плана")
    if path in POST_PATHS or (isinstance(body, dict) and "platforms" in body):
        r += post_refusals(path, body, headers)
    if r:
        raise Stop("отказ, в сеть ничего не ушло: " + "; ".join(r))


def answer_refusals(ans) -> list[str]:
    """What in an answer about the post means "look at the phone now". The draft sign of v2 by the
    documentation: the request option echoed in the leg (GET ...?include=platformOptions); the v1 name is
    accepted too."""
    legs = ans.get("platforms") if isinstance(ans, dict) else None
    if not isinstance(legs, list) or not legs:
        return ["в ответе нет назначений (platforms)"]
    r = []
    for leg in legs:
        if not isinstance(leg, dict):
            r.append("в ответе нет признака черновика (назначение — не объект)")
            continue
        if leg.get("platformPostUrl"):
            r.append("в ответе есть публичный адрес поста (platformPostUrl)")
        if not ((leg.get("platformOptions") or {}).get("draft") is True
                or (leg.get("platformSpecificData") or {}).get("isDraft") is True):
            r.append("в ответе нет признака черновика (platformOptions.draft)")
    if "tiktok.com/" in json.dumps(ans):
        r.append("в ответе есть адрес на tiktok.com")
    return r


DRAFT_REASON = "Draft (Creator Inbox)"  # the service's words of 24.12.2026; the user's decision: enough for the one test draft


def draft_sign(direct) -> bool:
    """tiktokDirectPost of one destination of the check without creating says "a draft": a promise, not a proof."""
    return direct is False or (isinstance(direct, dict) and direct.get("canPublish") is True
                               and isinstance(direct.get("reason"), str) and direct["reason"].startswith(DRAFT_REASON))


def check_answer(ans, body=None) -> None:
    r = answer_refusals(ans)
    if r:
        raise Stop("ОСТАНОВКА: " + "; ".join(r) + ". Сразу посмотрите тестовый аккаунт на телефоне: "
                   "что лежит во входящих и нет ли ролика в профиле. Дальше — только после слов пользователя."
                   + look(body))


# ── network: one attempt per call, never a second POST ───────────────────────

class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *a, **k):  # a redirect would carry the key to another host
        return None


def _http(method: str, url: str, headers: dict, data: bytes | None, timeout: float = 120):
    req = urllib.request.Request(url, data=data, method=method, headers=headers)
    try:
        with urllib.request.build_opener(_NoRedirect).open(req, timeout=timeout) as resp:
            return resp.status, dict(resp.headers), resp.read()
    except urllib.error.HTTPError as e:
        return e.code, dict(e.headers), e.read()


TRANSPORT = _http  # replaced in the tests
OPEN = subprocess.Popen
SLEEP = time.sleep
NO_RETRY = ("Вызов не повторяется. Состоялся ли он, покажут телефон и чтение записи; "
            "повтор отправки — только шагом 16.9 после «да на повтор».")


def record(name: str, data: dict) -> None:
    folder = OUT / "answers"
    folder.mkdir(parents=True, exist_ok=True)
    write_json(folder / f"{time.strftime('%Y%m%d_%H%M%S')}_{name}.json", data)


def call(name: str, method: str, path: str, body=None, headers: dict | None = None, query: str = "",
         base: str = API):
    """One call to the service. Returns (status, answer). The answer is on the disk already cleaned."""
    headers = dict(headers or {})
    check_call(method, path, body, headers, query, base)
    key = api_key()
    if method != "GET":
        headers.setdefault("Idempotency-Key", str(uuid.uuid4()))
    headers["Authorization"] = "Bearer " + key
    data = None
    if body is not None:
        data = json.dumps(body).encode("utf-8")
        headers["Content-Type"] = "application/json"
    started = time.monotonic()
    try:
        status, resp_headers, raw = TRANSPORT(method, base + path + query, headers, data)
    except Exception as e:  # the text of a network error can hold the address: only its kind is shown
        record(name, {"call": name, "error": type(e).__name__})
        raise Stop(f"{name}: ответа нет ({type(e).__name__}). {NO_RETRY}") from None
    ms = round((time.monotonic() - started) * 1000)
    try:
        ans = json.loads(raw) if raw else None
    except ValueError:
        ans = None
    remember(ans)
    limits = {k.lower(): v for k, v in resp_headers.items() if k.lower() in LIMIT_HEADERS}
    record(name, {"call": name, "status": status, "ms": ms, "limits": limits, "answer": clean(ans)})
    say(f"  {name}: {status}, {ms} мс")
    if not 200 <= status < 300:  # a redirect is not followed and is not a success
        err = ans.get("error") if isinstance(ans, dict) else None
        err = err if isinstance(err, dict) else {}
        raise Stop(f"{name}: ответ {status} {err.get('code', '')} — {err.get('message', '')}. "
                   + (NO_RETRY if status >= 500 else "Ничего не повторяется."))
    return status, ans


def field(ans, *path):
    for p in path:
        ans = ans.get(p) if isinstance(ans, dict) else None
    return ans


def need_id(ans, what: str) -> str:
    """An answer without an id is not saved: the next run would create the thing a second time."""
    value = field(ans, "id")
    if not isinstance(value, str) or not value:
        raise Stop(f"в ответе нет идентификатора ({what}) — остановка; повторный запуск создал бы второй. "
                   "Что создано у сервиса, смотрит пользователь в кабинете.")
    return value


def hide_account_name() -> str:
    """The expected name of the test account; from here on it is replaced in everything printed, however short."""
    try:
        name = str(labels()[ACCOUNT_LABEL]).lstrip("@")
    except Exception:
        raise Stop(f"в labels.json нет ключа «{ACCOUNT_LABEL}» с именем тестового аккаунта") from None
    if not name:
        raise Stop("имя тестового аккаунта в labels.json пустое")
    SECRET_VALUES.update({name, name.lower(), name.upper()})
    return name


# ── commands ─────────────────────────────────────────────────────────────────

BROWSERS = [(r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", "--inprivate"),
            (r"C:\Program Files\Microsoft\Edge\Application\msedge.exe", "--inprivate"),
            (r"C:\Program Files\Google\Chrome\Application\chrome.exe", "--incognito"),
            (r"C:\Program Files\Mozilla Firefox\firefox.exe", "-private-window")]


def open_private(url) -> None:
    """The login link goes straight into a private window; it is never printed. No private window — no opening."""
    if not isinstance(url, str) or not url.startswith("https://"):
        raise Stop("в ответе нет ссылки подключения")
    SECRET_VALUES.add(url)
    for exe, flag in BROWSERS:
        if Path(exe).exists():
            OPEN([exe, flag, url])
            return
    raise Stop("не найден браузер с приватным окном (Edge, Chrome, Firefox); ссылка не печатается")


def planned(a, title: str, calls: list[str]) -> bool:
    say(title)
    for i, c in enumerate(calls, 1):
        say(f"  {i}) {c}")
    if not a.confirm:
        say("Без --confirm ничего не отправлено. Каждый запуск с --confirm — только после «да» пользователя на этот шаг.")
    return a.confirm


def video_cmd(out: Path, counter: int) -> list[str]:
    """Bars and the frame counter of testsrc2, silence; the counter starts at `counter`, so every file differs."""
    return ["ffmpeg", "-v", "error", "-y", "-f", "lavfi", "-i", f"testsrc2=size={W}x{H}:rate=30",
            "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-ss", f"{counter / 30:.3f}", "-t", "5",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-movflags", "+faststart", str(out)]


def cmd_video(_a) -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    counter = int(time.time()) % 9000 + 300
    out = OUT / f"bars_{counter}.mp4"
    subprocess.run(video_cmd(out, counter), check=True)
    say(f"готово: {out.name}, {out.stat().st_size} байт, счётчик кадров с {counter}")


def newest_video() -> Path:
    files = sorted(OUT.glob("bars_*.mp4"), key=lambda p: p.stat().st_mtime)
    if not files:
        raise Stop("нет тестового видео: сначала python run.py video")
    return files[-1]


def cmd_connect(a) -> None:
    if not planned(a, "Шаг 16.5. В TikTok эти вызовы ничего не отправляют:", [
            'POST /v2/profiles — профиль пробы сразу с contentRetention: "none" (отдельного вызова включения нет)',
            "GET /v1/connect/tiktok?profileId=…&scopes=posting — единственный вызов v1: ссылка входа с правами "
            "только «публикация»; открывается в приватном окне и не печатается"]):
        return
    hide_account_name()
    st = load_state()
    if not st.get("profileId"):
        _, ans = call("profile", "POST", "/profiles", {"name": f"probe-{uuid.uuid4().hex[:8]}",
                                                        "contentRetention": "none"})
        st["profileId"] = need_id(ans, "профиль")
        save_state(st)
        if field(ans, "effectiveContentRetention") != "none":
            raise Stop("режим без хранения содержимого не включился (условие 7): остановка и вопрос пользователю")
    query = "?" + urllib.parse.urlencode({"profileId": st["profileId"], "scopes": "posting"})
    _, ans = call("connect_link", "GET", V1_CONNECT, query=query, base=API_V1)
    open_private(field(ans, "authUrl"))
    say("Открыто приватное окно. До согласия: сверьте имя аккаунта на экране TikTok, назовите сессии приложение "
        "и права (без имени аккаунта). Соглашаться — только после своего «да на согласие». Экран не TikTok, "
        "аккаунт не тот, прав больше, нужен бизнес-аккаунт или отключение приватного режима — закройте окно.")


def profile_accounts(st: dict) -> list[dict]:
    """The accounts connected to the trial profile, with the permissions the service says were granted."""
    if not st.get("profileId"):
        raise Stop("профиля пробы в состоянии нет: шаг 16.5 не начинался")
    query = "?" + urllib.parse.urlencode({"profileId": st["profileId"], "include": "permissions"})
    _, ans = call("accounts", "GET", "/accounts", query=query)
    return [x for x in field(ans, "data") or [] if isinstance(x, dict)]


def cmd_check(a) -> None:
    if not planned(a, "Шаг 16.6. Только чтение:", [
            "GET /v2/accounts?profileId=…&include=permissions — аккаунт профиля пробы: имя, запрошенные области "
            "прав, выданные права",
            "GET /v2/accounts/{id}/publishing-limits — уровни видимости; сервис читает их в TikTok"]):
        return
    expected = hide_account_name()
    st = load_state()
    accounts = profile_accounts(st)
    if len(accounts) != 1:
        raise Stop(f"аккаунтов у профиля пробы: {len(accounts)}, нужен ровно один — остановка")
    acc = accounts[0]
    same = str(field(acc, "username") or "").lstrip("@").lower() == expected.lower()
    say("аккаунт:", "совпал" if same else "не совпал")
    if not same or field(acc, "platform") != "tiktok" or field(acc, "status") != "connected":
        raise Stop("подключён не ожидаемый тестовый аккаунт или он не в состоянии connected — остановка; "
                   "дальше только шаг 16.11")
    if field(acc, "requestedScopeAreas") != ["posting"]:
        raise Stop("запрошенные области прав — не только «публикация» — остановка; дальше только шаг 16.11")
    granted = field(acc, "permissions")
    if granted is None:
        say("Выданные права ответ не показывает: сверены только запрошенные области.")
    elif not isinstance(granted, list) or not all(isinstance(x, str) for x in granted):
        raise Stop("выданные права пришли не списком строк — сверить их с «публикацией» нечем: остановка и "
                   "вопрос пользователю; дальше только шаг 16.11")
    else:
        extra = sorted(x for x in granted if x not in PERMISSIONS)
        say("выданные права:", ", ".join(map(str, granted)))
        if extra:
            raise Stop("выданы права шире «публикации»: " + ", ".join(extra) + " — остановка; дальше только шаг 16.11")
    st["accountId"] = need_id(acc, "аккаунт")
    save_state(st)
    _, lim = call("publishing_limits", "GET", f"/accounts/{st['accountId']}/publishing-limits", query="?mediaType=video")
    levels = [x.get("value") for x in field(lim, "privacyLevels") or [] if isinstance(x, dict)]
    say("уровни видимости:", ", ".join(map(str, levels)))
    st["privacyLevels"] = levels
    save_state(st)
    if "SELF_ONLY" not in levels and PUBLIC not in levels:
        raise Stop("ни SELF_ONLY, ни PUBLIC_TO_EVERYONE среди уровней видимости нет — остановка и вопрос пользователю")
    if "SELF_ONLY" not in levels:
        say("SELF_ONLY сервис не предлагает: черновик шага 16.7 пойдёт с PUBLIC_TO_EVERYONE («для всех») и только "
            "с --public-level-confirmed (решение пользователя 24.12.2026: один тестовый черновик, вместе с draft: true).")
    say("Приватность аккаунта ответы не показывают (поля нет): до шага 16.7 пользователь подтверждает по экрану "
        "приложения, что аккаунт приватный, без подписчиков и без принятых заявок (условие 1в).")


def read_post(st: dict) -> None:
    _, ans = call("post_read", "GET", f"/posts/{st['post']['id']}", query="?include=platformOptions")
    st["post"]["status"] = field(ans, "status")
    save_state(st)
    say("запись:", field(ans, "status"), "| назначение:",
        ", ".join(str(leg.get("status")) for leg in field(ans, "platforms") or []))
    check_answer(ans, st["post"].get("body"))


def send_level(st: dict) -> str:
    """The visibility level of the draft, from what `check` stored: SELF_ONLY when the service offers it."""
    levels = st.get("privacyLevels")
    if not isinstance(levels, list):
        raise Stop("уровней видимости в состоянии нет: сначала (или ещё раз) шаг 16.6, команда check")
    if "SELF_ONLY" in levels:
        return "SELF_ONLY"
    if PUBLIC not in levels:
        raise Stop("сервис не предлагает ни SELF_ONLY, ни PUBLIC_TO_EVERYONE — остановка и вопрос пользователю")
    if not PUBLIC_DRAFT:
        raise Stop("SELF_ONLY сервис не предлагает; с уровнем PUBLIC_TO_EVERYONE («для всех») черновик уходит только "
                   "с --public-level-confirmed — после «да на отправку черновика», в вопросе на которое этот "
                   "уровень назван (решение пользователя 24.12.2026: один тестовый черновик)")
    return PUBLIC


def cmd_send(a) -> None:
    st = load_state()
    try:
        level = send_level(st)
    except Stop as e:
        level = f"НЕ ВЫБРАН ({e})"
    if not planned(a, "Шаг 16.7. В TikTok что-то отправляет только вызов 5:", [
            "POST /v2/media/uploads — адрес загрузки (имя файла video.mp4)",
            "PUT файла в хранилище сервиса — файл получает публичный адрес",
            "POST /v2/media/uploads/{id}/complete — подтверждение загрузки (в v2 обязательно; в плане не названо)",
            "POST /v2/posts/validations — проверка того же тела без создания поста",
            f"POST /v2/posts — ОДИН раз: platformOptions.draft true, privacyLevel {level}"
            + " (уровень видимости в запросе — «для всех»)" * (level == PUBLIC) + ", publishNow true, "
            "contentPreviewConfirmed и expressConsentGiven true (отметки согласия от имени пользователя), Idempotency-Key",
            "GET /v2/posts/{id}?include=platformOptions — одно чтение через минуту"]):
        return
    if not a.account_private_confirmed:
        raise Stop("нужен --account-private-confirmed: пользователь подтвердил по экрану приложения, что аккаунт "
                   "приватный, без подписчиков и без принятых заявок (условие 1в)")
    hide_account_name()
    if not st.get("accountId"):
        raise Stop("нет проверенного аккаунта: сначала шаг 16.6")
    level = send_level(st)
    if field(st, "post", "sent"):
        raise Stop("отправка уже была. Второй POST — только командой repeat (шаг 16.9) после «да на повтор».")
    video = newest_video()
    counter = video.stem.split("_")[1]
    if not st.get("mediaUrl"):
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
        st["mediaUrl"] = field(done, "url") or field(up, "url")
        save_state(st)
    body = {"content": f"test {counter}", "mediaItems": [{"type": "video", "url": st["mediaUrl"]}],
            "platforms": [{"platform": "tiktok", "accountId": st["accountId"], "platformOptions": {
                "draft": True, "privacyLevel": level, "allowComment": False, "allowDuet": False,
                "allowStitch": False, "contentPreviewConfirmed": True, "expressConsentGiven": True}}],
            "publishNow": True}
    _, val = call("post_validation", "POST", "/posts/validations", body)
    if field(val, "valid") is not True:
        st.pop("mediaUrl", None)  # the service deletes an unused file in a day: the next run uploads it anew
        save_state(st)
        raise Stop("проверка без создания поста не прошла: " + json.dumps(field(val, "issues"), ensure_ascii=False))
    # the only sign before the send of how the service is going to treat this body
    direct = [d.get("tiktokDirectPost") if isinstance(d, dict) else None for d in field(val, "destinations") or []]
    say("tiktokDirectPost в ответе проверки:", json.dumps(direct, ensure_ascii=False) if direct else "назначений в ответе нет")
    if True in direct:
        raise Stop("проверка без создания поста показала tiktokDirectPost: true — сервис собирается публиковать "
                   "напрямую, а не класть черновик. POST не отправлен; остановка и вопрос пользователю.")
    # an answer that says something else stops any level; one that says nothing stops the public level
    if (any(x is not None and not draft_sign(x) for x in direct)
            or level == PUBLIC and (not direct or None in direct)):
        raise Stop("проверка без создания поста не показала признак черновика: tiktokDirectPost — false или объект "
                   f"с canPublish: true и reason, который начинается с «{DRAFT_REASON}» (что показала — строкой "
                   "выше). POST не отправлен; остановка и вопрос пользователю.")
    st["post"] = {"body": body, "idempotencyKey": str(uuid.uuid4()), "sent": True}
    save_state(st)  # before the POST: after a timeout a rerun must not send a second one
    try:
        _, ans = call("post_create", "POST", "/posts", body, {"Idempotency-Key": st["post"]["idempotencyKey"]})
    except Stop as e:  # no answer or 5xx: the post may have gone all the same
        raise Stop(str(e) + look(body)) from None
    if look(body):
        say(LOOK.strip())  # at once: before the check of the answer and before the pause
    st["post"].update(id=field(ans, "id"), status=field(ans, "status"))
    save_state(st)
    check_answer(ans, body)
    say("Отправлено. Одно чтение записи через минуту…")
    SLEEP(60)
    read_post(st)
    say("Шаг 16.8: посмотрите на телефоне «Входящие → Системные уведомления». Публиковать — только по условию 6.")


def cmd_read(a) -> None:
    if not planned(a, "Одно чтение записи (если send остановился до своего чтения):",
                   ["GET /v2/posts/{id}?include=platformOptions"]):
        return
    hide_account_name()
    st = load_state()
    if not field(st, "post", "id"):
        raise Stop("идентификатора записи нет: чтение невозможно, смотрите телефон")
    read_post(st)


def cmd_repeat(a) -> None:
    if not planned(a, "Шаг 16.9. Худший исход — второй черновик искусственного видео в тестовом аккаунте:", [
            "POST /v2/posts — то же тело и тот же Idempotency-Key, что в шаге 16.7",
            "GET /v2/posts/{id}?include=platformOptions — одно чтение"]):
        return
    hide_account_name()
    st = load_state()
    if not field(st, "post", "sent") or not field(st, "post", "id"):
        raise Stop("первой отправки с известной записью нет: повторять нечего")
    if look(st["post"].get("body")):  # the decision of 24.12.2026 covers one draft with the public level, not a repeat
        raise Stop("отказ, в сеть ничего не ушло: первая отправка шла с уровнем «для всех» (PUBLIC_TO_EVERYONE). "
                   "Повтор с этим уровнем — только по новому решению пользователя; одного «да на повтор» мало.")
    status, ans = call("post_repeat", "POST", "/posts", st["post"]["body"],
                       {"Idempotency-Key": st["post"]["idempotencyKey"]})
    say(f"ответ {status}; запись та же:", "да" if field(ans, "id") == st["post"]["id"] else "НЕТ")
    check_answer(ans)
    read_post(st)
    say("Посмотрите на телефоне, появился ли второй черновик, и скажите сессии.")


def cmd_revoke(a) -> None:
    st = load_state()
    post = st.get("post") or {}
    calls = ["DELETE /v2/posts/{id} — удалить запись поста; опубликованная не удаляется — тогда "
             "POST /v2/posts/{id}/hide, скрыть (необратимо). Сбой этого шага отключение не отменяет"] * bool(post.get("id"))
    if not st.get("accountId"):
        calls.append("GET /v2/accounts?profileId=… — найти подключённый аккаунт (шаг 16.6 его не сохранил)")
    calls += ["DELETE /v2/accounts/{id}?purge=true — отключить аккаунт с немедленным удалением: "
              "вернуть подключение можно только новым согласием",
              "локально: удалить файл состояния zernio_state.json в папке секретов (вызова нет)"]
    if not planned(a, "Шаг 16.11. Отзыв доступа:", calls):
        return
    hide_account_name()
    if post.get("id"):
        try:
            if post.get("status") == "published":  # known to be published: cannot be deleted, only hidden
                raise Stop("")
            _, ans = call("post_delete", "DELETE", f"/posts/{post['id']}")
            say("запись удалена:", field(ans, "deleted"))
        except Stop:
            try:
                _, ans = call("post_hide", "POST", f"/posts/{post['id']}/hide")
                say("запись скрыта:", field(ans, "hidden"))
            except Stop as e:
                say("Запись поста не удалена и не скрыта —", e, "Отключение аккаунта всё равно выполняется.")
    ids = [st["accountId"]] if st.get("accountId") else [need_id(x, "аккаунт") for x in profile_accounts(st)]
    if not ids:
        say("У профиля пробы подключённых аккаунтов нет: отключать нечего.")
    for account_id in ids:
        status, ans = call("account_disconnect", "DELETE", f"/accounts/{account_id}", query="?purge=true")
        say(f"отключение: ответ {status}, задание «{field(ans, 'status')}», purged: {field(ans, 'result', 'purged')}")
    state_path().unlink(missing_ok=True)
    say("Файл состояния удалён. Дальше пользователь: отозвать доступ приложения в настройках TikTok, удалить "
        "черновики, отозвать ключ в кабинете и удалить zernio.json (шаг 16.11). Профиль пробы остаётся у сервиса.")


COMMANDS = {"video": cmd_video, "connect": cmd_connect, "check": cmd_check, "send": cmd_send,
            "read": cmd_read, "repeat": cmd_repeat, "revoke": cmd_revoke}


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=list(COMMANDS))
    ap.add_argument("--confirm", action="store_true", help="make the listed calls (after the user's yes)")
    ap.add_argument("--account-private-confirmed", action="store_true", help="send: condition 1(в) confirmed by the user")
    ap.add_argument("--public-level-confirmed", action="store_true", help="send: PUBLIC_TO_EVERYONE with draft: true")
    a = ap.parse_args(argv)
    global PUBLIC_DRAFT
    PUBLIC_DRAFT = a.public_level_confirmed and a.cmd == "send"
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")  # the Windows console code page would garble the Russian text
    try:
        COMMANDS[a.cmd](a)
    except Stop as e:
        say(str(e))
        return 1
    except Exception as e:  # no traceback: it could show an address or the key
        say(f"остановка: {type(e).__name__}: {e}")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
