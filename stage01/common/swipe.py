"""One rating page for every stage 1 sheet: a card, one move (right or left), a few ready answers.

The page is one HTML with plain JS, nothing is loaded from the network; the server listens on
127.0.0.1 only. A sheet gives:

  form    {"title": page title, "group": word before the group name in the counter,
           "right": text of the right move, "left": text of the left move (no "right": no
           verdict, the questions are shown at once), "closed": text shown when a group is
           done ("{g}" is the group name), "more": text of the button to the next group,
           "sides": (optional, without "right") true: a move left or right picks the first or the second option of the first group,
           "tap": (optional) true: a tap on an answer of a not "multi" group saves the card at once and goes on,
           "tally": (optional) {"key": a "multi" group with "none", "none", "need": size of each set, "enough": text,
                     "harmless": (optional) answers that are not a finding by themselves}:
                     the counter shows how many cards have a finding and how many none; "enough" is shown
                     once, when both sets are full,
           "groups": [{"key", "title", "multi": true|false,
                       "when": true (after right) | false (after left) | absent (always),
                       "need": true (no "next" without an answer),
                       "none": code of the option of a "multi" group that excludes the others,
                       "either": [[code, code], ...] of a "multi" group: one of each list at most,
                       "options": [[code, text], ...]}]}
  cards   () -> [{"id", "group", "video": true|false, "note": text, "lines": [[bold, text], ...],
                  (a line of a video may be [bold, text, start, end] in seconds: it is lit while it sounds)
                  "right", "left": texts of the moves of this card, if not those of the form,
                  "form": (optional) {"right", "left", "sides", "groups", "scroll"} of this card instead of those of the page;
                  "scroll": true: the lines with times go into a box of their own that follows the sound}]
          in the order to show; whatever is put here is all the page can see; "id" goes into
          an address: latin letters, digits, "-" and "_" only
  answers () -> {id: answer} of the cards already rated: they are skipped
  save    (id, answer); answer = {"ok": true|false (only with a verdict),
          <key of a group>: code, or a list of codes for "multi", "other": one line of text}
  media   (id) -> Path of the card's video (only for cards with "video")
  page    another HTML instead of this one, with the same addresses (check 18, gold.py)
"""
import csv
import io
import json
import os
import re
import shutil
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

# every sheet has its own port, so two can be open at once; 8706, 8713 and 8080 are taken by the model servers
PORTS = {"moments": 8707, "frame": 8709, "place": 8710, "place_pairs": 8711, "wordless": 8712, "texts": 8714, "asr": 8716, "voices": 8718, "safety": 8723,
         "donations": 8725, "captions": 8727, "demo": 8729}
# ready answers about a clip, shared by the sheets that ask "is this moment good"
GOOD = [["funny", "смешно"], ["emotion", "эмоция / реакция"], ["story", "интересная мысль или история"],
        ["game", "игровой момент"], ["complete", "законченный эпизод"]]
BAD = [["boring", "скучно / ничего не происходит"], ["context", "непонятно без контекста"],
       ["no_end", "нет завершения"], ["short", "слишком коротко"], ["long", "слишком длинно"],
       ["quality", "плохо слышно / видно"], ["donor", "слова донатера, а не стримера"]]

PAGE = """<!doctype html><html lang="ru"><meta charset="utf-8"><title>Оценка</title>
<style>
body{font:17px/1.35 system-ui;max-width:1000px;margin:0 auto;padding:8px 16px;background:#15171a;color:#eee}
#bar{padding:4px 0;color:#bbb}
#card{touch-action:none;user-select:none;cursor:grab;text-align:center}
video{width:100%;max-height:52vh;background:#000;border-radius:10px;display:block}
body.ask video{max-height:32vh}
#ctl{display:flex;gap:8px;align-items:center}
#seek{flex:1;margin:2px 0}
#speed{font:inherit;color:inherit;background:#2a2d33;border:2px solid #555;border-radius:8px;padding:2px 6px}
#lines{font-size:1.1em;margin:6px 0;text-align:left}
#lines .now{background:#246;border-radius:6px}
.scroll{max-height:24vh;overflow-y:auto;border:1px solid #555;border-radius:6px;padding:4px}
#lines.big{font-size:1.5em;padding:6vh 0}
#hint,.hint{color:#bbb;font-size:.85em;margin:4px 0}
button{font:inherit;color:inherit;background:#2a2d33;border:2px solid #555;border-radius:8px;padding:6px 12px;margin:3px;cursor:pointer}
button:focus-visible,input:focus-visible,select:focus-visible,summary:focus-visible{outline:3px solid #6cf}
#verdict{display:flex;gap:8px}
#verdict button{flex:1;font-size:1.3em;padding:14px}#verdict #back{flex:0 0 auto;font-size:1em}
#left[aria-pressed=true]{background:#a33;border-color:#f88}#right[aria-pressed=true]{background:#283;border-color:#8f8}
fieldset{border:0;border-left:4px solid transparent;margin:4px 0;padding:0 0 0 8px}
fieldset.act{border-left-color:#6cf}legend{padding:0;color:#bbb}
fieldset button{padding:4px 9px;font-size:.92em}
fieldset button[aria-pressed=true]{background:#246;border-color:#6cf}
kbd{font:inherit;color:#9cf;margin-right:4px}
#other{width:100%;font:inherit;box-sizing:border-box}
#next,#more{font-size:1.2em;padding:10px 28px;background:#246;border-color:#6cf}
#err{color:#f88;font-weight:600}
[hidden]{display:none!important}
</style>
<div id="bar" role="status" aria-live="polite"></div>
<main id="main">
<div id="card"><video id="v" loop playsinline></video><div id="lines"></div></div>
<div id="ctl"><input id="seek" type="range" min="0" max="1000" value="0" aria-label="Перемотка клипа"><select id="speed" aria-label="Скорость клипа"></select></div>
<p id="hint" hidden>Звук запускается только после нажатия: нажмите пробел или щёлкните по видео.</p>
<div id="verdict"><button id="left" type="button"></button><button id="back" type="button">Назад (Backspace)</button><button id="right" type="button"></button></div>
<div id="ask" hidden><div id="qs"></div>
<details><summary>Другое (необязательно)</summary><input id="other" type="text" aria-label="Другое, одной строкой"></details>
<button id="next" type="button">Дальше (Enter)</button>
<p class="hint" id="keys">цифры — варианты · ↓ ↑ — другой вопрос · Enter или пробел — дальше · Backspace — назад · &gt; и &lt; (Shift + . и ,) — скорость клипа</p></div>
</main>
<section id="done" hidden><h1 id="donetext"></h1><button id="more" type="button"></button> <button id="back2" type="button">Назад (Backspace)</button></section>
<p id="err" role="alert"></p>
<script>
const $ = id => document.getElementById(id);
const esc = s => String(s).replace(/[&<>"]/g, c => ({'&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;'}[c]));
const firstFree = (items, marks) => items.findIndex(i => !(i.id in marks));
let form, items, marks, pos, m, step, free, since, busy = false;  // busy: an answer is on its way to the server; since: when the card was shown
const KEYS = $('keys').textContent;
const v = $('v'), other = $('other'), speed = $('speed'), SPEEDS = [1, 1.25, 1.5, 1.75, 2, 2.5, 3];
speed.innerHTML = SPEEDS.map(s => `<option value="${s}">×${String(s).replace('.', ',')}</option>`).join('');
function setSpeed(s) {  // kept for the next clips and the next visit; the pitch of the sound stays (the browser's default)
  speed.value = SPEEDS.includes(+s) ? +s : 1;
  v.defaultPlaybackRate = v.playbackRate = +speed.value;  // the default one too: a new clip starts with it
  try { localStorage.swipeSpeed = speed.value; } catch (e) {}
}
try { setSpeed(localStorage.swipeSpeed); } catch (e) { setSpeed(1); }
speed.addEventListener('change', () => { setSpeed(speed.value); speed.blur(); });
const own = () => items[pos].form || form;  // the questions of this card
const groups = () => own().groups.filter(g => !('when' in g) || g.when === m.ok);
const asking = () => !own().right || 'ok' in m;

function tally() {  // of the cards answered so far: with a finding and without
  const t = form.tally, got = t ? items.filter(i => i.id in marks).map(i => marks[i.id][t.key]) : [];
  const no = got.filter(a => a.every(x => x === t.none || (t.harmless || []).includes(x))).length, yes = got.length - no;
  return t ? {full: Math.min(yes, no) >= t.need, text: ` · с опасным ${yes} (нужно ${t.need}) · без опасного ${no} (нужно ${t.need})`}
    : {full: false, text: ''};
}
function draw() {
  const it = items[pos], of = items.filter(i => i.group === it.group);
  $('bar').textContent = `${form.group || ''} ${it.group}: ${of.indexOf(it) + 1} из ${of.length} · оценено ${of.filter(i => i.id in marks).length}` +
    ` · всего ${items.filter(i => i.id in marks).length} из ${items.length}` + (it.note ? ` · ${it.note}` : '') + tally().text;
  $('left').setAttribute('aria-pressed', m.ok === false);
  $('right').setAttribute('aria-pressed', m.ok === true);
  $('ask').hidden = !asking();
  document.body.classList.toggle('ask', asking() && (groups().length > 1 || !!own().scroll));  // one question: the video stays big, unless there is a text to read
  step = Math.min(step, groups().length - 1);
  $('qs').innerHTML = groups().map((g, n) => `<fieldset class="${n === step ? 'act' : ''}"><legend>${esc(g.title)}${g.multi ? ' (можно несколько)' : ''}</legend>` +
    g.options.map(([code, text], k) => `<button type="button" data-g="${n}" data-k="${k}" aria-pressed="${g.multi ? (m[g.key] || []).includes(code) : m[g.key] === code}">` +
      `<kbd>${k + 1}</kbd>${esc(text)}</button>`).join('') + '</fieldset>').join('');
}
function load(p) {
  pos = p; step = 0; since = Date.now();
  const it = items[pos];
  m = structuredClone(marks[it.id] || {});
  other.value = m.other || '';
  other.blur();  // or the keys of the next card would go into the text field
  other.parentNode.open = !!m.other;
  $('done').hidden = true; $('main').hidden = false; $('err').textContent = '';
  v.hidden = $('ctl').hidden = !it.video;
  $('lines').className = it.video ? '' : 'big';
  const html = a => a.map(([b, t, s, e]) => `<div${e === undefined ? '' : ` data-s="${+s}" data-e="${+e}"`}><b>${esc(b)}</b> ${esc(t)}</div>`).join(''), all = it.lines || [];
  $('lines').innerHTML = own().scroll ? html(all.filter(l => l.length < 4)) + `<div class="scroll" tabindex="0">${html(all.filter(l => l.length > 3))}</div>` : html(all);
  $('hint').hidden = true;
  $('left').textContent = '← ' + (it.left || own().left || ''); $('right').textContent = (it.right || own().right || '') + ' →';
  $('left').hidden = $('right').hidden = !own().right;
  $('keys').textContent = (own().sides ? '← → — левая или правая · ' : '') + (own().right ? '← → — оценка · ' + KEYS : KEYS.replace('Enter или пробел', 'Enter'));
  if (it.video) { v.src = '/clip/' + it.id; v.play().catch(e => $('hint').hidden = e.name !== 'NotAllowedError'); } else v.removeAttribute('src');
  draw();
}
function rate(ok) { if (own().sides && $('done').hidden) pick(0, ok ? 1 : 0, true); else if (own().right && $('done').hidden) { m.ok = ok; step = 0; draw(); } }
function pick(n, k, key) {
  const g = groups()[n];
  if (!g || !g.options[k] || form.tap && Date.now() - since < 400) return;  // the second half of a double tap is not for the next card
  $('err').textContent = '';
  const code = g.options[k][0];
  if (g.multi) {
    const pair = (g.either || []).find(p => p.includes(code)) || [];
    const a = (m[g.key] || []).includes(code) ? m[g.key].filter(c => c !== code) : [...(m[g.key] || []).filter(c => !pair.includes(c)), code];
    m[g.key] = 'none' in g ? a.filter(c => (c === g.none) === (code === g.none)) : a;  // "nothing" and the rest exclude each other
  } else { m[g.key] = code; if (key) n++; }  // one answer by key: the next question is next
  step = n; draw();
  if (form.tap && !g.multi) next();
}
async function next() {
  if (!asking() || !$('done').hidden) return;
  const it = items[pos], miss = groups().find(g => g.need && ![].concat(m[g.key] ?? []).length);
  if (miss) return void ($('err').textContent = 'Выберите вариант: ' + miss.title);
  if (other.value || 'other' in m) m.other = other.value;
  for (const g of own().groups) if ('when' in g && g.when !== m.ok) delete m[g.key];
  busy = true;
  try {
    const r = await fetch('/rate', {method: 'POST', body: JSON.stringify({id: it.id, answer: m})});
    if (!r.ok) throw r.status;
  } catch (e) {
    $('err').textContent = 'Оценка не сохранилась (' + e + '). Проверьте, что сервер запущен, и нажмите «Дальше» ещё раз.';
    return;
  } finally { busy = false; }
  const was = tally().full;
  marks[it.id] = m;
  free = firstFree(items, marks);
  const p = items.findIndex(i => i.group === it.group && !(i.id in marks));
  if (tally().full && !was) finish(it.group, form.tally.enough);
  else if (p !== -1) load(p); else finish(it.group);  // a group done: a place to stop
}
function finish(group, text) {
  v.pause();
  $('main').hidden = true; $('done').hidden = false;
  $('donetext').textContent = free === -1 ? 'Всё оценено. Спасибо!' : text || (form.closed || '{g}: всё оценено, можно остановиться').replace('{g}', group);
  $('more').hidden = free === -1;
  $('bar').textContent = `Всего оценено ${items.filter(i => i.id in marks).length} из ${items.length}` + tally().text;
}
function back() { if (!$('done').hidden) load(pos); else if (pos > 0) load(pos - 1); }
function toggle() { $('hint').hidden = true; v.paused ? v.play() : v.pause(); }

document.addEventListener('click', e => {
  const b = e.target.closest('button');
  if (e.target.closest('summary')) setTimeout(() => other.focus());  // opened by mouse: type at once
  if (!b || busy) return;
  if (e.detail) b.blur();  // after a mouse click Enter must mean "next", not this button again
  if (b.id === 'left' || b.id === 'right') rate(b.id === 'right');
  else if (b.id === 'back' || b.id === 'back2') back();
  else if (b.id === 'next') next();
  else if (b.id === 'more') load(free);
  else if (b.dataset.g) pick(+b.dataset.g, +b.dataset.k, false);
});
document.addEventListener('keydown', e => {
  if (e.ctrlKey || e.altKey || e.metaKey) return;
  if (busy || e.repeat && (e.key === 'Enter' || e.key === ' ' || form.tap && e.target !== other && e.key >= '1' && e.key <= '9')) return e.preventDefault();  // a held key must not run through cards
  const k = e.key, go = k === 'Enter' || k === ' ';
  if (e.target === speed) {  // the list of speeds keeps the keys that move in it; any other key is for the card again
    if (['ArrowUp', 'ArrowDown', 'Enter', ' ', 'Escape'].includes(k)) return;
    speed.blur();
  }
  if (e.shiftKey && (e.code === 'Period' || e.code === 'Comma') && e.target !== other) {  // by the key, not the letter: any layout
    const s = SPEEDS[SPEEDS.indexOf(+speed.value) + (e.code === 'Period' ? 1 : -1)];
    if (s) setSpeed(s);
    return e.preventDefault();
  }
  if (e.target === other) { if (k === 'Enter') next(); return; }
  if ((k === 'ArrowUp' || k === 'ArrowDown') && e.target.closest('.scroll')) return;  // they scroll the text
  if (go && e.target.closest('button, summary')) return;  // a focused button does its own job
  if (k === 'Backspace') back();
  else if (!$('done').hidden) { if (go && free !== -1) load(free); else return; }
  else if (k === 'ArrowRight' || k === 'ArrowLeft') rate(k === 'ArrowRight');
  else if (!asking()) { if (k === ' ' && items[pos].video) toggle(); else return; }
  else if (k === ' ' && !own().right && items[pos].video) toggle();  // no verdict: the questions are open at once, space still plays
  else if (go) next();
  else if (k === 'ArrowDown' || k === 'ArrowUp') { step = Math.max(0, Math.min(groups().length - 1, step + (k === 'ArrowDown' ? 1 : -1))); draw(); }
  else if (k >= '1' && k <= '9' && k.length === 1) pick(step, k - 1, true);
  else return;
  e.preventDefault();
});
let x0 = null;
const card = $('card');
card.addEventListener('pointerdown', e => { if (busy || e.target.closest('.scroll')) return; x0 = e.clientX; card.setPointerCapture(e.pointerId); });
card.addEventListener('pointermove', e => { if (x0 !== null) card.style.transform = `translateX(${e.clientX - x0}px) rotate(${(e.clientX - x0) / 40}deg)`; });
card.addEventListener('pointerup', e => {
  if (x0 === null) return;
  const dx = e.clientX - x0;
  x0 = null; card.style.transform = '';
  if (Math.abs(dx) > 80) rate(dx > 0); else if (Math.abs(dx) < 5 && items[pos].video) toggle();
});
card.addEventListener('pointercancel', () => { x0 = null; card.style.transform = ''; });
v.addEventListener('timeupdate', () => {
  if (v.duration) $('seek').value = 1000 * v.currentTime / v.duration;
  for (const d of document.querySelectorAll('#lines [data-e]')) {
    const now = v.currentTime >= +d.dataset.s && v.currentTime < +d.dataset.e, box = d.closest('.scroll');
    if (now && box && !d.classList.contains('now')) box.scrollTop += d.getBoundingClientRect().top - box.getBoundingClientRect().top - 60;
    d.classList.toggle('now', now);
  }
});
$('seek').addEventListener('input', () => { if (v.duration) v.currentTime = $('seek').value / 1000 * v.duration; });
$('seek').addEventListener('change', () => $('seek').blur());

(async () => {
  ({form, items, marks} = await (await fetch('/items')).json());
  document.title = form.title || document.title;
  $('more').textContent = form.more || 'Дальше';
  if (!items.length) return void ($('bar').textContent = 'Оценивать нечего: список пуст.');
  free = firstFree(items, marks);
  if (free === -1) { pos = items.length - 1; m = {}; finish(''); } else load(free);
})();
</script></html>"""


def write_json(path: Path, data) -> None:
    """Through a temporary file: a crash in the middle must not spoil what is already there."""
    tmp = path.with_suffix(".tmp")
    with open(tmp, "w", encoding="utf-8") as f:
        f.write(json.dumps(data, ensure_ascii=False, indent=1))
        f.flush()
        os.fsync(f.fileno())  # or a power cut after the rename could leave the file empty
    os.replace(tmp, path)


def backup(path: Path) -> None:
    """Before the first answer of the page: the file as it was, next to it."""
    before = path.with_name(path.stem + ".before_swipe" + path.suffix)
    if path.exists() and not before.exists():
        shutil.copy2(path, before)


def read_csv(path: Path) -> list[list[str]]:
    """All rows of a sheet, the header too; a sheet saved by Excel comes back in the Windows code page."""
    raw = path.read_bytes()
    try:
        text = raw.decode("utf-8-sig")
    except UnicodeDecodeError:
        text = raw.decode("cp1251")
    return [r for r in csv.reader(io.StringIO(text, newline=""), delimiter=";") if r]


def write_csv(path: Path, rows: list[list[str]]) -> None:
    """Like write_json: through a temporary file."""
    tmp = path.with_suffix(".tmp")
    with open(tmp, "w", encoding="utf-8-sig", newline="") as f:
        csv.writer(f, delimiter=";").writerows(rows)
        f.flush()
        os.fsync(f.fileno())
    os.replace(tmp, path)


class Server(ThreadingHTTPServer):
    # Windows would let two pages share one port, and the browser could show the older one; now the second one fails to start
    allow_reuse_address = os.name != "nt"


def server(port: int, form: dict, cards, answers, save, media=None, page: str = PAGE) -> ThreadingHTTPServer:
    write = threading.Lock()  # requests come in threads; two answers at once must not lose one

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
            if self.headers.get("Host", "").split(":")[0] not in ("127.0.0.1", "localhost"):
                return self.send(403)  # a foreign name pointed at this computer (DNS rebinding)
            if self.path == "/":
                return self.send(200, page.encode(), "text/html; charset=utf-8")
            if self.path == "/items":
                return self.send(200, json.dumps({"form": form, "items": cards(), "marks": answers()}).encode())
            card = next((c for c in cards() if self.path == f"/clip/{c['id']}"), None)  # only cards of the sheet
            if not card or not card.get("video") or not media:
                return self.send(404)
            data = media(card["id"]).read_bytes()
            m = re.match(r"bytes=(\d+)-(\d*)", self.headers.get("Range", ""))  # the player seeks with ranges
            if not m:
                return self.send(200, data, "video/mp4", {"Accept-Ranges": "bytes"})
            a, b = int(m[1]), min(int(m[2] or len(data) - 1), len(data) - 1)
            self.send(206, data[a:b + 1], "video/mp4", {"Content-Range": f"bytes {a}-{b}/{len(data)}"})

        def do_POST(self) -> None:
            if self.path != "/rate" or self.headers.get("Sec-Fetch-Site", "same-origin") != "same-origin" \
                    or self.headers.get("Host", "").split(":")[0] not in ("127.0.0.1", "localhost"):
                return self.send(403)  # only the page itself may write answers
            got = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            if got.get("id") not in {c["id"] for c in cards()} or not isinstance(got.get("answer"), dict):
                return self.send(400)
            try:
                with write:
                    save(got["id"], got["answer"])
            except ValueError:
                return self.send(409)  # refused by the sheet
            self.send(200, b"{}")

        def log_message(self, *_) -> None:
            pass

    return Server(("127.0.0.1", port), Handler)  # localhost only


def serve(port: int, form: dict, cards, answers, save, media=None, page: str = PAGE) -> None:
    try:
        srv = server(port, form, cards, answers, save, media, page)
    except OSError as e:
        raise SystemExit(f"port {port} is taken, most likely by a page started earlier: stop it first ({e})")
    print(f"http://127.0.0.1:{port}  (Ctrl+C to stop)")
    srv.serve_forever()
