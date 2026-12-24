"""Official Twitch API (Helix) with the app key: https://dev.twitch.tv/docs/api/guide/

The key and the token stay in memory: they are never printed, logged or put into an error.
"""
import http.client
import json
import os
import time
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime, timezone
from pathlib import Path

from common.paths import labels

TOKEN_URL = "https://id.twitch.tv/oauth2/token"
API = "https://api.twitch.tv/helix/"
PAUSE = 0.25  # seconds between requests of one client; several at once share the bucket (800 seen), SPARE and 429 hold it
SPARE = 20  # points left in the bucket at which we wait for it to refill
TRIES = 4
DROPPED = {"К7", "К9"}  # no recordings there, dropped by the user 24.12.2026; the labels stay, reports refer to them


class ApiError(Exception):
    """status is None when there was no answer at all (network)."""

    def __init__(self, status: int | None, text: str):
        super().__init__(f"Twitch API: {status or 'no answer'} {text}")
        self.status = status


def _message(e: urllib.error.HTTPError) -> str:
    try:
        return str(json.loads(e.read())["message"])[:200]
    except (ValueError, KeyError, TypeError, OSError, http.client.HTTPException):
        return ""


class Twitch:
    def __init__(self):
        self.token = ""
        self.last = 0.0
        self.requests = 0
        self.limit = self.remaining = self.lowest = None  # points of the bucket, from the answers

    def _login(self) -> None:
        key = json.loads((Path(os.environ["CLIPFORGE_SECRETS"]) / "twitch.json").read_text(encoding="utf-8-sig"))
        self.client_id = key["client_id"].strip()
        body = urllib.parse.urlencode({"client_id": self.client_id, "client_secret": key["client_secret"].strip(),
                                       "grant_type": "client_credentials"}).encode()
        self.token = self._send(urllib.request.Request(TOKEN_URL, data=body))["access_token"]

    def _send(self, req: urllib.request.Request) -> dict:
        """One request with pauses; 429 waits for the reset, 5xx and network errors are repeated (503 once, as the guide says)."""
        for n in range(1, TRIES + 1):
            time.sleep(max(0.0, self.last + PAUSE - time.time()))
            self.requests += 1
            try:
                with urllib.request.urlopen(req, timeout=30) as r:
                    data = json.loads(r.read())
                    self._bucket(r.headers)
                    return data
            except urllib.error.HTTPError as e:
                status, text, wait = e.code, _message(e), 2 ** n
                if status == 429:
                    wait = max(1.0, float(e.headers.get("Ratelimit-Reset") or time.time() + 60) - time.time())
                elif status < 500:
                    raise ApiError(status, text) from None
            except (OSError, http.client.HTTPException, ValueError) as e:  # ValueError: a page instead of JSON
                status, text, wait = None, type(e).__name__, 2 ** n
            finally:
                self.last = time.time()
            if status == 503 and n > 1:
                break
            if n < TRIES:
                time.sleep(min(wait, 120))
        raise ApiError(status, text)

    def _bucket(self, headers) -> None:
        if "Ratelimit-Remaining" not in headers:
            return  # the token endpoint has none
        self.limit, self.remaining = int(headers["Ratelimit-Limit"]), int(headers["Ratelimit-Remaining"])
        self.lowest = self.remaining if self.lowest is None else min(self.lowest, self.remaining)
        if self.remaining < SPARE:
            time.sleep(min(120.0, max(0.0, float(headers["Ratelimit-Reset"]) - time.time())))

    def get(self, path: str, **params) -> dict:
        """Lists in params become repeated parameters."""
        url = API + path + "?" + urllib.parse.urlencode(params, doseq=True)
        for fresh in (False, True):
            if fresh or not self.token:
                self._login()
            try:
                return self._send(urllib.request.Request(
                    url, headers={"Authorization": "Bearer " + self.token, "Client-Id": self.client_id}))
            except ApiError as e:
                if e.status != 401 or fresh:  # 401: the token has expired or was revoked, one new one
                    raise

    def every(self, path: str, **params) -> list[dict]:
        """All pages; an item that moved between pages while we read is taken once."""
        found, cursor = {}, None
        while True:
            page = self.get(path, first=100, **params, **({"after": cursor} if cursor else {}))
            found.update((x["id"], x) for x in page["data"])
            cursor = page.get("pagination", {}).get("cursor")
            if not cursor:
                return list(found.values())


def channels(api: Twitch) -> dict[str, str]:
    """{user id: label} of the channels in labels.json (labels К1, К2...: no dash)."""
    login = {v.rstrip("/").split("/")[-1].lstrip("@").lower(): k for k, v in labels().items()
             if k.startswith("К") and k[1:].isdigit() and k not in DROPPED}
    ids = {u["id"]: login[u["login"].lower()] for u in api.get("users", login=list(login))["data"]}
    missing = sorted(set(login.values()) - set(ids.values()))
    if missing:
        print("not found by the API:", *missing)
    return ids


def when(text: str) -> float:
    return datetime.fromisoformat(text.replace("Z", "+00:00")).timestamp()


def rfc(t: float) -> str:
    return datetime.fromtimestamp(t, timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def seconds(duration: str) -> int:
    """'1h0m5s' -> 3605"""
    total = n = 0
    for c in duration:
        if c.isdigit():
            n = n * 10 + int(c)
        else:
            total, n = total + n * {"h": 3600, "m": 60, "s": 1}[c], 0
    return total
