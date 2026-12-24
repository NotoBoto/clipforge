"""Download frames of docs/stage01/05_video.md ("Рамки варианта 1"), as pure functions.

Decides from the output of `TwitchDownloaderCLI info --format raw` whether a recording may be
downloaded and with which -q. Makes no requests. Self-check: python frames.py
"""
import base64
import json
import re
from datetime import datetime, timedelta, timezone

BANNED = ("best", "source", "chunked", "worst", "audio")  # keywords of the tool's -q parsing
NAME_RE = re.compile(r"\d{3,4}p\d{2,3}")  # the tool's ResolutionFramerateRegex
MUTED_RE = re.compile(r"-muted-\w+\.m3u8$")  # the tool's MutedHighlightRegex
# Up to this age the tool asks for muted segments with their original sound. Not a refusal since 24.12.2026 (user
# decision, exception in rule 2 of docs/INVARIANTS.md): the scripts only warn and record it.
UNMUTE_AGE = timedelta(hours=24)
# Measurement error: the tool counts the age from #ID3-EQUIV-TDTG of the playlist, this script from
# createdAt + length; the two were compared on one recording only (3 s apart), and the PC clock can be off.
TOLERANCE = timedelta(minutes=30)
# The tool writes the same line about an ordinary segment of a fresh recording, hence "-muted" in the name.
UNMUTE_REFUSED_RE = re.compile(r"when trying to unmute \S*-muted")
# The tool still exits with 0 after these: a stub stands in place of a segment, or the segment is missing.
STUB_MARKS = ("using stubs instead", "will be missing from the finalized video", "Failed to emit part stubs")
# The second and last pass over bad segments starts with this line. An error before it is still repaired; a segment
# with an error after it is given up, and if it is partly downloaded the tool puts no stub and even reports success.
SECOND_PASS = "parts were missing or corrupt and will be redownloaded"
TIME_RE = re.compile(r"\d\d:\d\d:\d\d")  # the only form of -b / -e the scripts pass to the tool
ATTR_RE = re.compile(r'([A-Z0-9_-]+)=("[^"]*"|[^,]*)')
UNAVAILABLE = "com.amazon.ivs.unavailable-media"


def parse_raw(text: str):
    """-> (video dict, chapters dict or None, master playlist text)."""
    lines = text.splitlines()
    i = next(k for k, line in enumerate(lines) if line.startswith("{"))
    video = json.loads(lines[i])["data"]["video"]
    chapters = json.loads(lines[i + 1]) if len(lines) > i + 1 else None
    return video, chapters, "\n".join(lines[i + 2:])


def _attrs(s: str) -> dict:
    return {k: v.strip('"') for k, v in ATTR_RE.findall(s)}


def _stream(a: dict, url: str, real: bool) -> dict:
    res = a.get("RESOLUTION", "")
    return {
        "sid": a.get("STABLE-VARIANT-ID", ""),
        "height": int(res.split("x")[1]) if "x" in res else 0,
        "fps": float(a.get("FRAME-RATE") or 0),
        "ivs_name": a.get("IVS-NAME", a.get("IVS_NAME", "")),
        "groups": a.get("IVS-GROUPS", ""),
        "bandwidth": int(a.get("BANDWIDTH") or 0),
        "url": url,
        "real": real,
    }


def streams(playlist: str) -> list:
    """Real qualities plus the ones the tool builds from the unavailable-media list."""
    lines = [line.strip() for line in playlist.splitlines() if line.strip()]
    real = []
    for i, line in enumerate(lines):
        if line.startswith("#EXT-X-STREAM-INF:"):
            url = next(x for x in lines[i + 1:] if not x.startswith("#"))
            real.append(_stream(_attrs(line.split(":", 1)[1]), url, True))
    built = []
    for line in lines:
        if line.startswith("#EXT-X-SESSION-DATA:") and UNAVAILABLE in line and real:
            for m in json.loads(base64.b64decode(_attrs(line.split(":", 1)[1])["VALUE"])) or []:
                a = {k: ",".join(v) if isinstance(v, list) else str(v) for k, v in m.items() if v is not None}
                parts = real[0]["url"].split("/")
                parts[-2] = a.get("STABLE-VARIANT-ID", "")
                s = _stream(a, "/".join(parts), False)
                if all(s["url"] != r["url"] for r in real):
                    built.append(s)
    return built + real


def _audio(s: dict) -> bool:
    return "/audio_only/" in s["url"].lower() or "audio" in s["sid"].lower() or "audio" in s["ivs_name"].lower()


def tool_name(s: dict) -> str:
    """The name the tool gives a quality (GetResolutionFramerateString + BuildM3U8Name)."""
    if _audio(s):
        name = s["ivs_name"]
    elif NAME_RE.search(s["sid"]):
        name = s["sid"]
    else:
        url_id = s["url"].split("/")[-2] if s["url"].count("/") >= 2 else ""
        if (not s["height"] or not s["fps"]) and NAME_RE.search(url_id):
            name = url_id
        elif not s["fps"]:
            name = f"{s['height']}p"
        else:
            name = f"{s['height']}p{int(round(s['fps'] / 10) * 10)}"
    name = re.sub("portrait", "Portrait", name, flags=re.I)
    groups = s["groups"].lower().split(",")
    portrait = not _audio(s) and "landscape" not in groups and (
        "portrait" in groups or re.search(r"[\dp]-portrait/", s["url"]) or "-portrait" in s["sid"].lower())
    return name + "-Portrait" if portrait and "portrait" not in name.lower() else name


def final_names(all_streams: list) -> list:
    """Duplicate names all become name-1, name-2... (the tool's BuildQualityList)."""
    names = [tool_name(s) for s in all_streams]
    seen, out = {}, []
    for n in names:
        if names.count(n) == 1:
            out.append(n)
        else:
            seen[n] = seen.get(n, 0) + 1
            out.append(f"{n}-{seen[n]}")
    return out


def pick_quality(playlist: str):
    """-> (stream, None) or (None, reason). Conditions (а)-(в) of place 1.

    A -muted- playlist address no longer refuses the recording (user decision of 21.12.2026): the stream
    carries "muted_address", and a download whose log says "Attempting workaround" must not be used."""
    all_streams = streams(playlist)
    if not all_streams:
        return None, "no qualities in the playlist"
    names = final_names(all_streams)
    ok = []
    for s, name in zip(all_streams, names):
        q = s["sid"]
        if not s["real"] or _audio(s):
            continue
        if any(w in q.lower() for w in BANNED):  # (а)
            continue
        if not NAME_RE.fullmatch(q) or name.lower() != q.lower():  # (б)
            continue
        clash = any(  # (в)
            o is not s and (o["sid"].lower() == q.lower() or (
                o["height"] == s["height"] and (not o["fps"] or not s["fps"] or abs(o["fps"] - s["fps"]) < 10)))
            for o in all_streams)
        if not clash:
            ok.append(s)
    if not ok:
        return None, "no quality meets conditions (а)-(в): quality names clash or have another form"
    best = max(ok, key=lambda s: (s["height"], s["fps"]))
    return dict(best, muted_address=bool(MUTED_RE.search(best["url"].split("?")[0]))), None


def finished(video: dict) -> bool:
    """The stream is over. Fails closed: only RECORDED passes, any other or missing status is refused."""
    return video.get("status") == "RECORDED"


def age_of(video: dict, now: datetime):
    """-> (time since createdAt + length, whether the tool may ask for muted segments with sound)."""
    created = datetime.fromisoformat(video["createdAt"].replace("Z", "+00:00"))
    age = now - (created + timedelta(seconds=video["lengthSeconds"]))
    return age, age <= UNMUTE_AGE + TOLERANCE


def judge_log(text: str):
    """-> (whether the log allows using the file, counts for runs.jsonl)."""
    counts = {
        "workaround_lines": text.count("Attempting workaround"),
        "stub_lines": sum(any(m in line for m in STUB_MARKS) for line in text.splitlines()),
        "given_up_lines": text.partition(SECOND_PASS)[2].count("Error while downloading"),
        # Segments Twitch refused to give with sound (403): the tool then takes the muted segment, the file is good.
        # It logs nothing on success, so the number of attempts and of segments that came with sound is unknown.
        "unmute_refused": len(UNMUTE_REFUSED_RE.findall(text)),
    }
    return not (counts["workaround_lines"] or counts["stub_lines"] or counts["given_up_lines"]), counts


def _selfcheck():
    def inf(sid, res, fps, path):
        return (f'#EXT-X-STREAM-INF:BANDWIDTH=1,CODECS="avc1.64002A,mp4a.40.2",RESOLUTION={res},'
                f'FRAME-RATE={fps},STABLE-VARIANT-ID="{sid}",IVS-NAME="{sid}"\nhttps://cdn.invalid/x/{path}/index-dvr.m3u8')

    plain = "#EXTM3U\n" + "\n".join([inf("chunked", "1920x1080", "60.000", "chunked"),
                                      inf("720p60", "1280x720", "60.000", "720p60"),
                                      inf("480p30", "852x480", "30.000", "480p30")])
    s, why = pick_quality(plain)
    assert s["sid"] == "720p60" and why is None, (s, why)  # source is named "chunked": banned

    # a built quality with the same height and frame rate as a real one -> no safe -q at that height
    extra = base64.b64encode(json.dumps([{"STABLE-VARIANT-ID": "720p60-x", "RESOLUTION": "1280x720",
                                          "FRAME-RATE": 60, "CODECS": "a,b", "BANDWIDTH": 1}]).encode()).decode()
    clash = plain + f'\n#EXT-X-SESSION-DATA:DATA-ID="{UNAVAILABLE}",VALUE="{extra}"'
    assert len(streams(clash)) == 4
    assert pick_quality(clash)[0]["sid"] == "480p30"

    only_source = "#EXTM3U\n" + inf("chunked", "1920x1080", "60.000", "chunked")
    assert pick_quality(only_source)[0] is None

    muted = plain.replace("720p60/index-dvr.m3u8", "720p60/index-muted-ABC123.m3u8")
    assert pick_quality(muted)[0]["muted_address"] and not s["muted_address"]

    # two real qualities given one name by the tool: both renamed, neither is safe
    twins = "#EXTM3U\n" + inf("720p60", "1280x720", "60.000", "a") + "\n" + inf("720p60", "1280x720", "60.000", "b")
    assert final_names(streams(twins)) == ["720p60-1", "720p60-2"] and pick_quality(twins)[0] is None

    now = datetime(2026, 12, 21, 12, tzinfo=timezone.utc)
    fresh = {"createdAt": "2026-12-21T10:00:00Z", "lengthSeconds": 3600, "status": "RECORDED"}
    assert finished(fresh) and age_of(fresh, now) == (timedelta(hours=1), True)  # fresh and finished: passes, warned
    assert not finished(dict(fresh, status="RECORDING"))  # the stream is still going
    assert not finished(dict(fresh, status=None)) and not finished({"createdAt": "", "lengthSeconds": 1})
    # the border of the warning: 24 h 30 min still warns (the tool may count the recording as younger)
    assert age_of({"createdAt": "2026-12-20T10:30:00Z", "lengthSeconds": 3600}, now)[1]
    assert not age_of({"createdAt": "2026-12-20T10:29:59Z", "lengthSeconds": 3600}, now)[1]
    # lines as the tool writes them (commit 1db4f1b); a refusal about an ordinary segment is not counted
    good, counts = judge_log("Received 403: Forbidden when trying to unmute 5-muted.ts. Disabling TryUnmute.\n"
                             "Received 403: Forbidden when trying to unmute 6.ts. Disabling TryUnmute.")
    assert good and counts == {"workaround_lines": 0, "stub_lines": 0, "given_up_lines": 0, "unmute_refused": 1}
    for bad in ("Failed to redownload 1 parts, using stubs instead",
                "The following parts could not be downloaded and will be missing from the finalized video: 5-muted.ts",
                "Failed to emit part stubs: disk"):
        good, counts = judge_log("Received 404: NotFound for 5-muted.ts.\n" + bad)
        assert not good and counts["stub_lines"] == 1, bad
    assert not judge_log("Received 403: Forbidden when fetching playlist. Attempting workaround...")[0]
    assert judge_log("")[0]
    error = "Error while downloading 7.ts: 7.ts failed to download after 5 attempts.\n"
    second = "1 parts were missing or corrupt and will be redownloaded.\n"
    success = "Successfully redownloaded missing parts\n"
    assert judge_log(error + second + success)[0] and judge_log(error)[0]  # repaired by the second pass
    good, counts = judge_log(error + second + error + success)  # partly downloaded: "success" is not to be trusted
    assert not good and counts["given_up_lines"] == 1
    assert TIME_RE.fullmatch("01:10:00") and not TIME_RE.fullmatch("1h10m") and not TIME_RE.fullmatch("")
    v, c, p = parse_raw('{"data":{"video":{"lengthSeconds":5}}}\n{"data":null}\n#EXTM3U\n#X')
    assert v["lengthSeconds"] == 5 and p == "#EXTM3U\n#X"
    print("frames: ok")


if __name__ == "__main__":
    _selfcheck()
