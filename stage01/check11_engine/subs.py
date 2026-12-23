"""Check 11, subtitles: word subtitles on the same segments and words by three ways (docs/stage01/11_subtitles.md).

  own         our ASS by words (this file), burned by our ffmpeg run
  openshorts  the subtitle module of OpenShorts called apart from the engine; its ASS burned by the same ffmpeg run
  autoclip    `autoclip ingest --srt` + `autoclip render --plan` (phrases), and the word mode of AutoClip,
              which the command does not reach: it is switched on from a caller script

  python subs.py material    segments of check 9 + words of check 6 -> check11/subs/work/
  python subs.py own | openshorts | autoclip    clips -> check11/subs/<way>_<segment>.mp4
  python subs.py check       size, rate, length; where the subtitles are in the frame -> work/result.json
  python subs.py selfcheck

Every clip is rendered twice: from the material and from a black copy of it. The black one shows only the
subtitles, so their place in the frame is measured the same way for every way (ffmpeg bbox).
Processor only, software encoding, 30 frames a second, below normal priority. A clip that exists is not
rendered again: delete it to render anew. After a new `material` delete the clips and work/autoclip_*.
Needs numpy and fontTools: use the python of the OpenShorts environment, as checks 9 and 10 do.
"""
import itertools
import json
import os
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.append(str(Path(__file__).resolve().parents[1] / "check09_frame"))  # after this folder: check 9 has its own run.py
from common.paths import DATA, TOOLS  # noqa: E402

import scene as sc  # noqa: E402
from run import engine_env, material_plan, probe  # noqa: E402

OUT = DATA / "check11" / "subs"
WORK = OUT / "work"
MATERIAL, BLACK = WORK / "material.mp4", WORK / "black.mp4"
# segments of check 9 with scenes the detector got right: a scene change and quick speech; quick speech and
# long words; long words on a full-frame face; a 7 s pause
SEGMENTS = ["04", "08", "10", "13"]
SEG_LEN = 30
CODEC = ["-r", "30", "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-c:a", "aac", "-b:a", "160k"]
BELOW_NORMAL = getattr(subprocess, "BELOW_NORMAL_PRIORITY_CLASS", 0)  # the user works at the PC
W, H = sc.OUT_W, sc.OUT_H

# our subtitles: one line, the spoken word in yellow. Numbers are pixels of the 1080x1920 frame.
FONT_FILE, FONT_NAME, FONT_SIZE, OUTLINE = "Montserrat-ExtraBold.ttf", "Montserrat ExtraBold", 100, 6
SIDE, BOTTOM = 120, 680  # margins: the text ends 680 px above the bottom edge
BUDGET = W - 2 * SIDE - 2 * OUTLINE
GAP, HOLD = 0.7, 2.0  # a pause longer than GAP ends the line; a line stays no longer than HOLD
# TikTok interface zones for 1080x1920 as (left, top, right, bottom) of the free area. Third-party readings
# of the TikTok ad templates, they disagree; not checked on a phone (docs/stage01/11_subtitles.md).
ZONES = {"set1": (120, 240, 960, 1260), "set2": (65, 192, 929, 1382)}  # margins 120/240/120/660 and 65/192/151/538

OPENSHORTS = {  # clip name -> (segments, changes to the default style of the module)
    "openshorts": (SEGMENTS, {"font_name": "Montserrat ExtraBold"}),  # the default font, Anton, has no Cyrillic
    "openshorts-anton": (["08"], {}),
}

AUTOCLIP_WORDS = """
import contextlib, json, sys
job = json.loads(open(sys.argv[1], encoding="utf-8").read())
with contextlib.redirect_stdout(sys.stderr):
    from backend.services import zero_key_pipeline
    from backend.services.publish_export import find_source_srt
    from backend.services.studio import models
    from backend.utils.word_timing import write_word_timing
    write_word_timing(find_source_srt(job["project"]), job["cues"], language="ru")
    pack = models.Packaging(template="podcast_en", audience_language="ru", source_language="ru",
                            cues=[{k: c[k] for k in ("start", "end", "text")} for c in job["cues"]])

    class WordsDraft(models.Draft):  # the plan of `render --plan` has no field for this
        packaging: models.Packaging | None = pack

    models.Draft = WordsDraft
    result = zero_key_pipeline.render_from_plan(job["project"], job["plan"], export_kits=False)
print(json.dumps(result, ensure_ascii=False))
"""


# ---- words

def to_material(words, seg_start, offset, seg_len=SEG_LEN):
    """Words of a recording that lie whole inside the segment -> seconds of the material."""
    return [{"s": round(w["s"] - seg_start + offset, 3), "e": round(w["e"] - seg_start + offset, 3), "w": w["w"].strip()}
            for w in words if seg_start <= w["s"] and w["e"] <= seg_start + seg_len and w["w"].strip()]


def clip_words(words, k, seg_len=SEG_LEN):
    """Words of clip k in seconds of the clip."""
    return [{**w, "s": round(w["s"] - k * seg_len, 3), "e": round(w["e"] - k * seg_len, 3)}
            for w in words if k * seg_len <= w["s"] < (k + 1) * seg_len]


def cues(words, max_chars=40, gap=0.6, seg_len=SEG_LEN):
    """Words -> phrases for an SRT file: a new phrase after a pause, a sentence end, a full line or a new segment."""
    out = []
    for w in words:
        w = {**w, "e": max(w["e"], round(w["s"] + 0.05, 3))}  # AutoClip refuses a word without length
        last = out[-1] if out else None
        if (last is None or w["s"] - last["end"] > gap or last["text"][-1] in ".?!…"
                or len(last["text"]) + 1 + len(w["w"]) > max_chars or w["s"] // seg_len != last["start"] // seg_len):
            out.append({"start": w["s"], "end": w["e"], "text": w["w"], "words": []})
        else:
            last["text"] += " " + w["w"]
            last["end"] = max(last["end"], w["e"])
        out[-1]["words"].append({"text": w["w"], "start": w["s"], "end": w["e"]})
    return out  # neighbours may overlap by a few hundredths, as the recognised words do


def _srt_time(t):
    return f"{int(t // 3600):02d}:{int(t // 60 % 60):02d}:{int(t % 60):02d},{round(t % 1 * 1000) % 1000:03d}"


def srt(phrases):
    return "".join(f"{n}\n{_srt_time(c['start'])} --> {_srt_time(c['end'])}\n{c['text']}\n\n" for n, c in enumerate(phrases, 1))


# ---- our subtitles

def font_width(path):
    """width(text) in pixels at FONT_SIZE, by the advance widths of the font file."""
    from fontTools.ttLib import TTFont
    font = TTFont(path)
    cmap, hmtx = font.getBestCmap(), font["hmtx"]
    # libass sizes a face so that usWinAscent + usWinDescent spans the font size
    unit = FONT_SIZE / (font["OS/2"].usWinAscent + font["OS/2"].usWinDescent)
    return lambda text: sum(hmtx[cmap.get(ord(ch), ".notdef")][0] for ch in text) * unit


def blocks(words, width, budget=BUDGET, gap=GAP, hold=HOLD):
    """Words -> lines that fit the budget. A line ends at a pause, at `hold` seconds or when the next word does not fit."""
    out = []
    for w in words:
        line = out[-1] if out else None
        if (line is None or w["s"] - line[-1]["e"] > gap or w["e"] - line[0]["s"] > hold
                or width(" ".join(x["w"] for x in line + [w])) > budget):
            out.append([w])
        else:
            line.append(w)
    return out


def _ass_time(t):
    return f"{int(t // 3600)}:{int(t // 60 % 60):02d}:{t % 60:05.2f}"


def own_ass(words, width):
    """One event per word: the whole line, the spoken word in yellow. A word wider than the line is narrowed."""
    head = (f"[Script Info]\nScriptType: v4.00+\nPlayResX: {W}\nPlayResY: {H}\nWrapStyle: 2\nScaledBorderAndShadow: yes\n\n"
            "[V4+ Styles]\nFormat: Name, Fontname, Fontsize, PrimaryColour, OutlineColour, Bold, BorderStyle, Outline, Shadow, "
            "Alignment, MarginL, MarginR, MarginV\n"
            f"Style: W,{FONT_NAME},{FONT_SIZE},&H00FFFFFF,&H00000000,0,1,{OUTLINE},0,2,{SIDE},{SIDE},{BOTTOM}\n\n"
            "[Events]\nFormat: Layer, Start, End, Style, Text\n")
    events = []
    words = [{**w, "w": w["w"].upper().replace("{", "(").replace("}", ")")} for w in words]
    lines = blocks(words, width)
    for n, line in enumerate(lines):
        limit = lines[n + 1][0]["s"] if n + 1 < len(lines) else float("inf")  # two events at once: libass stacks them in two rows
        wide = width(" ".join(w["w"] for w in line))
        squeeze = f"{{\\fscx{int(100 * BUDGET / wide)}\\fscy{int(100 * BUDGET / wide)}}}" if wide > BUDGET else ""
        for i, w in enumerate(line):
            start = w["s"]
            end = line[i + 1]["s"] if i + 1 < len(line) else min(max(w["e"], start + 0.2), limit)  # a word without length is still shown
            if end <= start:
                continue
            text = " ".join(f"{{\\c&H00E5FF&}}{x['w']}{{\\c&HFFFFFF&}}" if j == i else x["w"] for j, x in enumerate(line))
            events.append(f"Dialogue: 0,{_ass_time(start)},{_ass_time(end)},W,{squeeze}{text}\n")
    return head + "".join(events)


# ---- render

def clip_pieces(plan, k, seg_len=SEG_LEN):
    """Layout pieces of clip k in seconds of the clip; the last one runs past the end, as in check 9."""
    a, b = k * seg_len, (k + 1) * seg_len
    pieces = [{**p, "start": round(max(p["start"], a) - a, 3), "end": round(min(p["end"], b) - a, 3)}
              for p in plan if p["end"] > a and p["start"] < b]
    pieces[-1]["end"] = seg_len + 1
    return pieces


def load(name):
    f = WORK / name
    return json.loads(f.read_text(encoding="utf-8")) if f.exists() else {}


def save(name, data):
    (WORK / name).write_text(json.dumps(data, ensure_ascii=False, indent=1), encoding="utf-8")


def run(cmd, **kw):
    return subprocess.run([str(c) for c in cmd], creationflags=BELOW_NORMAL, **kw)


def burn(way, seg, ass_name):
    """The layout of check 9 and the subtitles in one ffmpeg run; once from the material, once from its black copy."""
    k = SEGMENTS.index(seg)
    graph = sc.filtergraph(clip_pieces(load("plan.json"), k)) + f";[v]ass={ass_name}:fontsdir=fonts[vs]"  # bare names: ffmpeg runs in WORK
    for src, out in ((MATERIAL, OUT / f"{way}_{seg}.mp4"), (BLACK, WORK / f"black_{way}_{seg}.mp4")):
        if out.exists():
            continue
        t0, part = time.perf_counter(), WORK / f"part_{out.name}"  # a killed run leaves no half clip under the final name
        run(["ffmpeg", "-v", "error", "-y", "-ss", k * SEG_LEN, "-t", SEG_LEN, "-i", src, "-filter_complex", graph,
             "-map", "[vs]", "-map", "0:a", *CODEC, part], cwd=WORK, check=True)
        if src == MATERIAL:
            save("times.json", {**load("times.json"), out.name: round(time.perf_counter() - t0, 1)})
        os.replace(part, out)
        print(out.name, flush=True)


def material():
    WORK.mkdir(parents=True, exist_ok=True)
    shutil.copytree(TOOLS / "openshorts" / "fonts", WORK / "fonts", dirs_exist_ok=True)  # fonts under OFL, for libass
    detected = json.loads((DATA / "check09" / "detect.json").read_text(encoding="utf-8"))
    by_id = {s["id"]: s for s in detected}
    cmd, graph, words = ["ffmpeg", "-v", "error", "-y"], "", []
    for k, seg_id in enumerate(SEGMENTS):
        seg = by_id[seg_id]
        assert seg["dur"] == SEG_LEN and seg["scene_ok"], seg_id
        cmd += ["-ss", seg["start"], "-t", SEG_LEN, "-i", DATA / "check05" / seg["rec"] / f"{seg['rec']}_full.mp4"]
        graph += f"[{k}:v][{k}:a]"
        transcript = DATA / "check06" / "transcripts" / f"{seg['rec']}__large-v3__b8.jsonl"
        recorded = [w for line in transcript.read_text(encoding="utf-8").splitlines() for w in json.loads(line)["words"]]
        words += to_material(recorded, seg["start"], k * SEG_LEN)
    # 30 frames a second already here: the engines keep the rate of the source
    run(cmd + ["-filter_complex", graph + f"concat=n={len(SEGMENTS)}:v=1:a=1[v][a]", "-map", "[v]", "-map", "[a]",
               "-map_chapters", "-1", "-map_metadata", "-1",  # chapters and tags of the recordings stay out
               "-r", "30", "-c:v", "libx264", "-preset", "fast", "-crf", "16", "-c:a", "aac", "-b:a", "160k", MATERIAL], check=True)
    run(["ffmpeg", "-v", "error", "-y", "-f", "lavfi", "-i", "color=black:s=1920x1080:r=30", "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
         "-t", SEG_LEN * len(SEGMENTS), "-c:v", "libx264", "-preset", "fast", "-c:a", "aac", BLACK], check=True)
    save("plan.json", material_plan(detected, SEGMENTS, SEG_LEN))
    save("words.json", words)
    print(MATERIAL, len(words), "words")


def own():
    width = font_width(WORK / "fonts" / FONT_FILE)
    for k, seg in enumerate(SEGMENTS):
        (WORK / f"own_{seg}.ass").write_text(own_ass(clip_words(load("words.json"), k), width), encoding="utf-8")
        burn("own", seg, f"own_{seg}.ass")


def openshorts():
    sys.path.insert(0, str(TOOLS / "openshorts"))
    import subtitles  # the module alone: no engine, no models
    engine = sorted(n for n, m in sys.modules.items() if getattr(m, "__file__", None) and Path(m.__file__).parent == TOOLS / "openshorts")
    print("modules of the engine loaded:", engine, flush=True)
    for way, (segments, change) in OPENSHORTS.items():
        s = {**subtitles.AUTO_CAPTION_STYLE, **change}
        s["max_chars"] = subtitles.line_budget(s["font_name"], s["font_size"])
        for seg in segments:
            k = SEGMENTS.index(seg)
            # the module joins a word that has no leading space to the word before it
            words = [{"word": " " + w["w"], "start": w["s"], "end": w["e"]} for w in clip_words(load("words.json"), k)]
            made = subtitles.generate_ass(
                {"segments": [{"words": words}]}, 0, SEG_LEN, str(WORK / f"{way}_{seg}.ass"),
                max_chars=s["max_chars"], max_duration=s["max_duration"], alignment=s["alignment"], fontsize=s["font_size"],
                font_name=s["font_name"], font_color=s["font_color"], border_color=s["border_color"], border_width=s["border_width"],
                highlight_color=s["highlight_color"], effect=s["effect"], base_opacity=s["base_opacity"], uppercase=s["uppercase"])
            assert made, (way, seg)
            burn(way, seg, f"{way}_{seg}.ass")


def autoclip():
    env = engine_env(AUTOCLIP_DATA_DIR=str(WORK / "autoclip_data"), PYTHONUTF8="1")
    phrases = cues(load("words.json"))
    (WORK / "words.srt").write_text(srt(phrases), encoding="utf-8")

    def call(cmd):
        t0 = time.perf_counter()
        res = run(cmd, env=env, capture_output=True, text=True, encoding="utf-8", errors="replace")
        found = re.search(r"\{.*\}", res.stdout, re.S)  # one JSON object, sometimes after log lines
        answer = json.loads(found.group(0)) if found else {}
        if not answer.get("ok"):
            sys.exit(f"autoclip failed: {res.stdout[-800:]} {res.stderr[-1500:]}")
        return answer, round(time.perf_counter() - t0, 1)

    exe = TOOLS / "autoclip-venv" / "Scripts" / "autoclip.exe"
    projects = load("autoclip_projects.json")
    for kind, src in (("clip", MATERIAL), ("black", BLACK)):
        if kind not in projects:
            projects[kind] = call([exe, "ingest", src, "--srt", WORK / "words.srt"])[0]["project_id"]
            save("autoclip_projects.json", projects)
    plan = {"clips": [{"id": f"c{seg}", "title": seg, "start": k * SEG_LEN, "end": (k + 1) * SEG_LEN} for k, seg in enumerate(SEGMENTS)],
            "platforms": ["tiktok"], "subtitles": True, "layout_plan": load("plan.json")}
    save("autoclip_plan.json", plan)
    for way in ("autoclip", "autoclip-words"):
        for kind, folder, prefix in (("clip", OUT, ""), ("black", WORK, "black_")):
            made = [folder / f"{prefix}{way}_{seg}.mp4" for seg in SEGMENTS]
            if all(m.exists() for m in made):
                continue
            if way == "autoclip":  # the command as it is
                answer, seconds = call([exe, "render", projects[kind], "--plan", WORK / "autoclip_plan.json", "--no-kits"])
            else:
                save("autoclip_job.json", {"project": projects[kind], "plan": plan, "cues": phrases})
                answer, seconds = call([TOOLS / "autoclip-venv" / "Scripts" / "python.exe", "-c", AUTOCLIP_WORDS, WORK / "autoclip_job.json"])
            if kind == "clip":
                save("times.json", {**load("times.json"), f"{way}_all": seconds})
            for m, output in zip(made, answer["outputs"]):
                shutil.copyfile(output["video_path"], WORK / f"part_{m.name}")
                os.replace(WORK / f"part_{m.name}", m)
            print(way, kind, seconds, flush=True)


# ---- check

def bbox_stats(log, frames, zones=ZONES):
    """Lines of the ffmpeg bbox filter (one per frame that is not black) -> where the subtitles are."""
    boxes = [tuple(map(int, m)) for m in re.findall(r"x1:(\d+) x2:(\d+) y1:(\d+) y2:(\d+)", log)]
    if not boxes:
        return {"frames": frames, "frames_with_text": 0}
    out = {"frames": frames, "frames_with_text": len(boxes),
           "left": min(b[0] for b in boxes), "right": max(b[1] for b in boxes),
           "top": min(b[2] for b in boxes), "bottom": max(b[3] for b in boxes),
           "widest": max(b[1] - b[0] + 1 for b in boxes), "tallest": max(b[3] - b[2] + 1 for b in boxes),
           "frames_at_frame_edge": sum(b[0] <= 1 or b[1] >= W - 2 for b in boxes)}  # text at the edge: likely cut
    for name, (left, top, right, bottom) in zones.items():
        out[f"frames_outside_{name}"] = sum(b[0] < left or b[1] > right or b[2] < top or b[3] > bottom for b in boxes)
    return out


def ass_stats(text):
    """An ASS file made here or by OpenShorts: lines, lines of one word, lines with a word narrowed to fit.

    Events one after another with the same words are one line: they differ only in the highlighted word."""
    fields = text[text.index("[Events]"):].split("\n")[1].count(",")
    bodies = [e.split(",", fields)[fields] for e in re.findall(r"^Dialogue: (.*)$", text, re.M)]
    lines = []
    for plain, group in itertools.groupby(bodies, key=lambda b: re.sub(r"\{[^}]*\}", "", b)):
        group = list(group)
        # a line of one word has one event: the same word said again is a new line
        lines += [(plain, [b]) for b in group] if len(plain.split()) == 1 else [(plain, group)]
    return {"lines": len(lines), "one_word_lines": sum(len(plain.split()) == 1 for plain, _ in lines),
            "narrowed_words": sum(any(re.search(r"\\fscx(\d+)\\fscy\1\}", b) for b in group) for _, group in lines)}


def check():
    result, times = {}, load("times.json")
    for clip in sorted(OUT.glob("*.mp4")):
        row = probe(clip)
        row["megabytes"] = round(clip.stat().st_size / 1e6, 1)
        res = run(["ffmpeg", "-v", "info", "-i", WORK / f"black_{clip.name}", "-vf", "bbox=min_val=48", "-an", "-f", "null", "-"],
                  capture_output=True, text=True, encoding="utf-8", errors="replace")
        row["subtitles"] = bbox_stats(res.stderr, round(row["seconds"] * 30))
        ass = WORK / f"{clip.stem}.ass"
        if ass.exists():  # AutoClip leaves no subtitle file
            row["lines"] = ass_stats(ass.read_text(encoding="utf-8-sig"))
        result[clip.name] = row
        print(clip.name, row, flush=True)
    for way in sorted({c.split("_")[0] for c in result}):
        clips = [c for c in result if c.split("_")[0] == way]
        spent = times.get(f"{way}_all") or sum(times[c] for c in clips)
        result[f"{way}: seconds per clip minute"] = round(spent / sum(result[c]["seconds"] for c in clips) * 60, 1)
        print(way, result[f"{way}: seconds per clip minute"])
    save("result.json", result)


def _selfcheck():
    rec = [{"s": 99.9, "e": 100.2, "w": " до"}, {"s": 100.5, "e": 100.9, "w": " Привет,"}, {"s": 129.8, "e": 130.3, "w": " после"}]
    assert to_material(rec, 100, 30) == [{"s": 30.5, "e": 30.9, "w": "Привет,"}]  # words across a boundary are left out
    words = [{"s": 0.0, "e": 0.4, "w": "Раз"}, {"s": 0.4, "e": 0.8, "w": "два."}, {"s": 0.85, "e": 1.2, "w": "Три"},
             {"s": 1.18, "e": 1.18, "w": "и"}, {"s": 3.0, "e": 3.5, "w": "четыре"}, {"s": 30.1, "e": 30.6, "w": "пять"}]
    c = cues(words)
    assert [x["text"] for x in c] == ["Раз два.", "Три и", "четыре", "пять"], c  # sentence end, pause, new segment
    assert c[0]["end"] == 0.8 and c[1]["words"][1] == {"text": "и", "start": 1.18, "end": 1.23}
    assert [x["text"] for x in cues(words[:2], max_chars=5)] == ["Раз", "два."]
    assert srt(c[:1]) == "1\n00:00:00,000 --> 00:00:00,800\nРаз два.\n\n" and _srt_time(3725.25) == "01:02:05,250"
    assert clip_words(words, 1) == [{"s": 0.1, "e": 0.6, "w": "пять"}]

    width = lambda text: 50 * len(text)  # noqa: E731  a font where every letter is 50 px wide
    lines = blocks(words[:5], width, budget=500)
    assert [[w["w"] for w in line] for line in lines] == [["Раз", "два."], ["Три", "и"], ["четыре"]], lines  # 10 letters fit, 12 do not
    assert len(blocks(words[:2], width, hold=0.5)) == 2
    text = own_ass(words[:5] + [{"s": 5.0, "e": 5.5, "w": "достопримечательность{}"}], width)
    assert text.count("Dialogue:") == 6 and "Dialogue: 0,0:00:00.40,0:00:00.85,W,РАЗ {\\c&H00E5FF&}ДВА.{\\c&HFFFFFF&} ТРИ И\n" in text, text
    assert "0:00:01.18,0:00:01.38,W,РАЗ ДВА. ТРИ {\\c&H00E5FF&}И" in text  # a word without length gets 0.2 s
    assert "{\\fscx72\\fscy72}{\\c&H00E5FF&}ДОСТОПРИМЕЧАТЕЛЬНОСТЬ()" in text  # 1150 px into 828; braces would be read as tags

    crossing = own_ass([{"s": 0.0, "e": 1.0, "w": "а" * 10}, {"s": 0.9, "e": 1.5, "w": "б" * 10}], width)  # two lines, the words overlap
    assert "0:00:00.00,0:00:00.90,W," in crossing and "0:00:00.90,0:00:01.50,W," in crossing, crossing
    assert ass_stats(text) == {"lines": 3, "one_word_lines": 2, "narrowed_words": 1}
    again = own_ass([{"s": 0.0, "e": 0.4, "w": "да"}, {"s": 2.0, "e": 2.4, "w": "да"}], width)  # the same word after a pause
    assert ass_stats(again)["lines"] == 2

    plan = [{"start": 0, "end": 38.9, "label": "face"}, {"start": 38.9, "end": 60, "label": "screen_cam"}, {"start": 60, "end": 90, "label": "face"}]
    p = clip_pieces(plan, 1)
    assert [(x["start"], x["end"], x["label"]) for x in p] == [(0, 8.9, "face"), (8.9, 31, "screen_cam")], p

    log = "[bbox] n:0 pts:0\n[bbox] n:1 x1:130 x2:950 y1:1100 y2:1240 w:821\n[bbox] n:2 x1:0 x2:1079 y1:1500 y2:1640 w:1080\n"
    s = bbox_stats(log, 3)
    assert s["frames_with_text"] == 2 and (s["left"], s["right"], s["top"], s["bottom"]) == (0, 1079, 1100, 1640) and s["widest"] == 1080
    assert s["frames_at_frame_edge"] == 1 and s["frames_outside_set1"] == 1 and s["frames_outside_set2"] == 2  # 950 is right of 929
    assert bbox_stats("", 3) == {"frames": 3, "frames_with_text": 0}
    print("subs: ok")


if __name__ == "__main__":
    cmd = sys.argv[1] if len(sys.argv) == 2 else ""
    if cmd in ("material", "own", "openshorts", "autoclip", "check"):
        globals()[cmd]()
    elif cmd == "selfcheck":
        _selfcheck()
    else:
        sys.exit(__doc__)
