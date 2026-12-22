"""Check 7: the blind rating sheet (plan/STAGE_01.md, 5.1). Clips never leave the data folder.

  python sheet.py build К1-З2 К1-З3      top clips of every run -> one shuffled list per recording, clips cut
                                         by ffmpeg; recordings go to the sheet in the order given
  python sheet.py serve      the sheet on http://127.0.0.1:8707 ; marks go to check07/ratings.json
  python sheet.py selftest

Clips of different runs with the same borders (2 s each side) are one item; run, model and score
are not shown. ratings.json: {item id: {"ok": true|false, "bounds": "ok|start|end|both",
"captions": {"0": true|false, ...}, "why": "text"}}; captions are numbered as in sheet.json.
"""
import argparse
import hashlib
import json
import random
import re
import subprocess
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common.paths import DATA  # noqa: E402
from run import OUT, TOP, low_priority  # noqa: E402

SHEET, RATINGS = OUT / "sheet.json", OUT / "ratings.json"
PORT = 8707
WRITE = threading.Lock()  # requests come in threads; two marks at once must not lose one
SAME = 2.0  # seconds: clips of different runs closer than this on both sides are one clip

PAGE = """<!doctype html><html lang="ru"><meta charset="utf-8"><title>Оценочный лист — моменты</title>
<style>
body{font:16px/1.4 system-ui;max-width:900px;margin:1em auto;padding:0 1em}
.item{border:1px solid #999;border-radius:8px;padding:12px;margin:16px 0}
.item.done{border-color:#2a7;background:#2a71}
video{width:100%;max-height:60vh;background:#000}
fieldset{border:0;padding:0;margin:8px 0}legend{font-weight:600;padding:0}
label{margin-right:1em;white-space:nowrap}input[type=text]{width:100%;font:inherit}
.cap{border-left:3px solid #999;padding-left:8px;margin:8px 0}
#bar{position:sticky;top:0;background:Canvas;padding:6px 0;border-bottom:1px solid #999;z-index:1}
</style>
<h1>Оценочный лист: моменты</h1>
<p>У каждого клипа отметьте: годится ли он для публикации, верны ли границы и годится ли подпись
с цепляющей строкой. Если не годится — коротко почему. Оценки сохраняются сразу.</p>
<p>Записи идут по порядку важности: начните с первой. Оценивать можно частями — каждая запись
считается отдельно, и запись, оценённая целиком, уже идёт в счёт.</p>
<div id="bar" role="status" aria-live="polite"></div><main id="list"></main>
<script>
const R = (name, id, val, text, cur) => `<label><input type="radio" name="${name}-${id}"
  data-id="${id}" data-k="${name}" value="${val}" ${String(cur) === String(val) ? 'checked' : ''}> ${text}</label>`;
const esc = s => s.replace(/[&<>"]/g, c => ({'&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;'}[c]));
let items, marks;
function bar() {
  const n = items.filter(i => marks[i.id] && 'ok' in marks[i.id]).length;
  const recs = [...new Set(items.map(i => i.rec))].map(r => {
    const of = items.filter(i => i.rec === r);
    return `${r}: ${of.filter(i => marks[i.id] && 'ok' in marks[i.id]).length} из ${of.length}`;
  });
  document.getElementById('bar').textContent = `Оценено ${n} из ${items.length} (${recs.join(' · ')})`;
  for (const i of items) document.getElementById(i.id).classList.toggle('done', !!(marks[i.id] && 'ok' in marks[i.id]));
}
async function save(id) {
  try {
    const r = await fetch('/rate', {method: 'POST', body: JSON.stringify({id, mark: marks[id]})});
    if (!r.ok) alert('Оценка не сохранилась: сервер ответил ' + r.status);
  } catch (e) {
    alert('Оценка не сохранилась: сервер листа не отвечает. Запустите его снова и, не перезагружая страницу, переключите отметку на другую и обратно.');
  }
  bar();
}
(async () => {
  ({items, marks} = await (await fetch('/items')).json());
  let html = '', rec = '';
  items.forEach((it, n) => {
    const m = marks[it.id] || {};
    if (it.rec !== rec) html += `<h2>Запись ${esc(rec = it.rec)}</h2>`;
    html += `<section class="item" id="${it.id}"><h3>Клип ${n + 1} · ${Math.round(it.e - it.s)} с</h3>
      <video controls preload="none" src="/clip/${it.id}"></video>
      <fieldset><legend>Клип</legend>${R('ok', it.id, true, 'годится', m.ok)}${R('ok', it.id, false, 'не годится', m.ok)}</fieldset>
      <fieldset><legend>Границы</legend>${R('bounds', it.id, 'ok', 'верные', m.bounds)}
        ${R('bounds', it.id, 'start', 'обрезано начало', m.bounds)}${R('bounds', it.id, 'end', 'обрезан конец', m.bounds)}
        ${R('bounds', it.id, 'both', 'обрезаны начало и конец', m.bounds)}</fieldset>` +
      it.captions.map((c, k) => `<div class="cap"><div>Цепляющая строка: <b>${esc(c.hook)}</b></div>
        <div>Подпись: ${esc(c.caption)}</div>
        <fieldset><legend>Подпись и строка</legend>${R('cap' + k, it.id, true, 'годится', (m.captions || {})[k])}
        ${R('cap' + k, it.id, false, 'не годится', (m.captions || {})[k])}</fieldset></div>`).join('') +
      `<label for="why-${it.id}">Почему не годится (необязательно)</label>
      <input type="text" id="why-${it.id}" data-id="${it.id}" data-k="why" value="${esc(m.why || '')}"></section>`;
  });
  document.getElementById('list').innerHTML = html;
  bar();
  document.getElementById('list').addEventListener('change', e => {
    const {id, k} = e.target.dataset;
    if (!id) return;
    const m = marks[id] = marks[id] || {}, v = e.target.value;
    if (k === 'why') m.why = v;
    else if (k === 'bounds') m.bounds = v;
    else if (k === 'ok') m.ok = v === 'true';
    else (m.captions = m.captions || {})[k.slice(3)] = v === 'true';
    save(id);
  });
})();
</script></html>"""


def merge(runs: list[dict]) -> list[dict]:
    """Top clips of every run of one recording -> items; same borders within SAME seconds are one item."""
    items = []
    for run in runs:
        for c in sorted(run["clips"], key=lambda c: -c["score"])[:TOP]:
            src = {"run": run["run"]["run"], "model": run["run"]["model"], "score": c["score"],
                   "hook": c["hook"], "caption": c["caption"], "reason": c["reason"]}
            same = next((i for i in items if abs(i["s"] - c["s"]) <= SAME and abs(i["e"] - c["e"]) <= SAME), None)
            if same:
                same["sources"].append(src)
            else:
                items.append({"s": c["s"], "e": c["e"], "sources": [src]})
    return items


def build(a) -> None:
    sheet = []
    for rec in a.recs:
        folder = OUT / rec
        runs = [json.loads(p.read_text(encoding="utf-8")) for p in sorted(folder.glob("*.json")) if "first" not in p.name]
        items = merge(runs)
        random.Random(rec).shuffle(items)  # blind: the order says nothing about run or score
        video = DATA / "check05" / rec / f"{rec}_full.mp4"
        for it in items:
            it["rec"] = rec
            it["id"] = hashlib.sha1(f"{rec}|{it['s']}|{it['e']}".encode()).hexdigest()[:10]
            clip = folder / "clips" / f"{it['id']}.mp4"
            if not clip.exists():
                clip.parent.mkdir(exist_ok=True)
                # re-encoded, not stream copy: a copy starts at a key frame and the borders are what is rated
                part = clip.with_suffix(".part.mp4")  # a clip cut halfway must not pass for a finished one
                subprocess.run(["ffmpeg", "-v", "error", "-y", "-ss", str(it["s"]), "-to", str(it["e"]),
                                "-i", str(video), "-vf", "scale=-2:720", "-c:v", "libx264", "-preset", "veryfast",
                                "-crf", "23", "-c:a", "aac", "-movflags", "+faststart", str(part)], check=True)
                part.replace(clip)
        sheet += items
    SHEET.write_text(json.dumps(sheet, ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"{len(sheet)} clips in the sheet")


class Handler(BaseHTTPRequestHandler):
    def send(self, code: int, body: bytes = b"", ctype: str = "application/json", extra: dict | None = None) -> None:
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        for k, v in (extra or {}).items():
            self.send_header(k, v)
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self) -> None:
        sheet = json.loads(SHEET.read_text(encoding="utf-8"))
        if self.path == "/":
            return self.send(200, PAGE.encode(), "text/html; charset=utf-8")
        if self.path == "/items":
            shown = [{"id": i["id"], "rec": i["rec"], "s": i["s"], "e": i["e"],
                      "captions": [{"hook": s["hook"], "caption": s["caption"]} for s in i["sources"]]} for i in sheet]
            marks = json.loads(RATINGS.read_text(encoding="utf-8")) if RATINGS.exists() else {}
            return self.send(200, json.dumps({"items": shown, "marks": marks}).encode())
        item = next((i for i in sheet if self.path == f"/clip/{i['id']}"), None)  # only clips of the sheet
        if not item:
            return self.send(404)
        data = (OUT / item["rec"] / "clips" / f"{item['id']}.mp4").read_bytes()
        m = re.match(r"bytes=(\d+)-(\d*)", self.headers.get("Range", ""))  # the player seeks with ranges
        if not m:
            return self.send(200, data, "video/mp4", {"Accept-Ranges": "bytes"})
        a, b = int(m[1]), min(int(m[2] or len(data) - 1), len(data) - 1)
        self.send(206, data[a:b + 1], "video/mp4", {"Content-Range": f"bytes {a}-{b}/{len(data)}"})

    def do_POST(self) -> None:
        if self.path != "/rate" or self.headers.get("Sec-Fetch-Site", "same-origin") != "same-origin":
            return self.send(403)  # only the sheet page itself may write marks
        got = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        ids = {i["id"] for i in json.loads(SHEET.read_text(encoding="utf-8"))}
        if got.get("id") not in ids or not isinstance(got.get("mark"), dict):
            return self.send(400)
        with WRITE:
            marks = json.loads(RATINGS.read_text(encoding="utf-8")) if RATINGS.exists() else {}
            marks[got["id"]] = got["mark"]
            tmp = RATINGS.with_suffix(".tmp")  # a crash in the middle must not lose the marks already given
            tmp.write_text(json.dumps(marks, ensure_ascii=False, indent=1), encoding="utf-8")
            tmp.replace(RATINGS)
        self.send(200, b"{}")

    def log_message(self, *_) -> None:
        pass


def serve(_a) -> None:
    print(f"http://127.0.0.1:{PORT}  (Ctrl+C to stop)")
    ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()  # localhost only


def selftest(_a) -> None:
    clip = {"hook": "h", "caption": "c", "reason": "r"}
    a = {"run": {"run": "A", "model": "m1"}, "clips": [{"s": 10.0, "e": 40.0, "score": s, **clip} for s in range(12)]}
    b = {"run": {"run": "A", "model": "m2"}, "clips": [{"s": 11.5, "e": 39.0, "score": 70, **clip},
                                                       {"s": 14.0, "e": 40.0, "score": 60, **clip}]}
    a["clips"] = [{**c, "s": 100.0 * k, "e": 100.0 * k + 30} for k, c in enumerate(a["clips"])]
    b["clips"][0].update(s=1101.5, e=1129.0)  # within 2 s of the best clip of the first run
    b["clips"][1].update(s=1104.0, e=1130.0)  # 4 s off at the start: a separate item
    items = merge([a, b])
    assert len(items) == TOP + 1, len(items)  # 10 best of the first run, one shared, one new
    assert [len(i["sources"]) for i in items if i["s"] == 1100.0] == [2]
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    for name, fn in (("build", build), ("serve", serve), ("selftest", selftest)):
        sub.add_parser(name).set_defaults(fn=fn)
    sub.choices["build"].add_argument("recs", nargs="+")
    args = ap.parse_args()
    low_priority()
    args.fn(args)
