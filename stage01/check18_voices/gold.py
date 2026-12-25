"""Check 18: the page where the user marks who speaks, and the score of a run against these marks (docs/stage01/18_voices.md,
"Эталон"). Pure functions and the HTML; the steps are in run.py: mark, score.

An answer of the page: {"lines": [[index of the first word, label], ...], "missed": speech that the transcript lacks, "done",
"rev": number of the state}; the page sends "was" with it, the number of the state it changed.
"""
from collections import Counter
from functools import cache

VOICES = [f"ГОЛОС {n}" for n in range(1, 7)]
LABELS = [*VOICES, "ДОНАТ", "НЕЯСНО"]  # keys 1-8 of the page
NOBODY = {"ДОНАТ", "НЕЯСНО", "БЕЗ МЕТКИ", "donation", None}  # not a voice, both in a reference and in a run


def valid(answer: dict, n: int) -> bool:
    """An answer about an excerpt of n words; a line left without a label is allowed until "done"."""
    lines = answer.get("lines")
    if not isinstance(lines, list) or not lines or not all(isinstance(x, list) and len(x) == 2 for x in lines):
        return False
    at = [x[0] for x in lines]
    return (all(type(i) is int for i in at) and at[0] == 0 and at[-1] < n and all(a < b for a, b in zip(at, at[1:]))
            and all(x[1] in [*LABELS, *([] if answer.get("done") else ["БЕЗ МЕТКИ"])] for x in lines)
            and type(answer.get("rev")) is int and isinstance(answer.get("missed"), bool) and isinstance(answer.get("done"), bool))


def accept(stored: dict | None, answer: dict) -> dict | None:
    """What to store, or None: the page has not seen the stored state (it was changed in another tab)."""
    new = {k: answer[k] for k in ("lines", "missed", "done", "rev")}
    return new if answer.get("was") == (stored["rev"] if stored else 0) or new == stored else None  # the same again: a repeat


def by_word(lines: list, n: int) -> list[str]:
    ends = [x[0] for x in lines[1:]] + [n]
    return [label for (i, label), j in zip(lines, ends) for _ in range(j - i)]


def match(gold: list, got: list) -> dict:
    """{voice of the run: voice of the reference}, one to one, with the most words in common."""
    both = Counter((a, b) for a, b in zip(gold, got) if b not in NOBODY)
    mine, theirs = sorted({b for _, b in both}), sorted({a for a, _ in both})

    @cache
    def best(k: int, used: int) -> tuple:
        if k == len(mine):
            return 0, ()
        ways = [best(k + 1, used)]
        for j, a in enumerate(theirs):
            if not used >> j & 1 and both[a, mine[k]]:
                n, pairs = best(k + 1, used | 1 << j)
                ways.append((n + both[a, mine[k]], ((mine[k], a), *pairs)))
        return max(ways, key=lambda w: w[0])
    return dict(best(0, 0)[1])


def measure(gold: list, got: list) -> dict | None:
    """One excerpt, a label for every word on both sides. Words that the reference gives to nobody are not counted.

    clean: every reply is with the right voice. The only thing forgiven is a border one word off: the first or the last word of
    a reply went to the neighbour. Not more than one word of a reply and one word at a border; a reply is never lost whole."""
    pairs = [(a, b) for a, b in zip(gold, got, strict=True) if a not in NOBODY]
    if not pairs:
        return None
    gold, got = map(list, zip(*pairs))
    names = match(gold, got)
    said = [names.get(b) for b in got]
    starts = [i for i in range(len(gold)) if not i or gold[i] != gold[i - 1]] + [len(gold)]
    clean, moved = True, []  # moved: borders already forgiven
    for i, j in zip(starts, starts[1:]):
        wrong = [k for k in range(i, j) if said[k] != gold[k]]
        if not wrong:
            continue
        k = wrong[0]
        border = i if k == i > 0 and said[k] == gold[i - 1] else j if k == j - 1 and j < len(gold) and said[k] == gold[j] else None
        clean = clean and len(wrong) == 1 < j - i and border is not None and border not in moved
        moved.append(border)
    mine = {b for b in got if b not in NOBODY}
    main_gold = [Counter(a for a, b in pairs if b == v).most_common(1)[0][0] for v in mine]
    main_got = [c.most_common(1)[0][0] for v in set(gold) if (c := Counter(b for a, b in pairs if a == v and b not in NOBODY))]
    return {"words": len(gold), "right": sum(a == b for a, b in zip(gold, said)), "clean": clean, "many": len(set(gold)) > 1,
            "extra": len(set(main_gold)) < len(main_gold),  # two voices of the run are mostly one person
            "merged": len(set(main_got)) < len(main_got)}  # two people are mostly one voice of the run


def errors(gold: list, got: list, crowd: list[bool]) -> Counter:
    """Wrong words of one excerpt by the first cause that fits; crowd: two people talk at the time of the word."""
    keep = [i for i, a in enumerate(gold) if a not in NOBODY]
    gold, got, crowd = ([x[i] for i in keep] for x in (gold, got, crowd))
    names = match(gold, got)
    said, out = [names.get(b) for b in got], Counter()
    wrong = [a != b for a, b in zip(gold, said)]
    for i in (i for i, w in enumerate(wrong) if w):
        a = b = i  # the row of wrong words of one reply around this one
        while a and wrong[a - 1] and gold[a - 1] == gold[i]:
            a -= 1
        while b + 1 < len(gold) and wrong[b + 1] and gold[b + 1] == gold[i]:
            b += 1
        near = {gold[k] for k in (a - 1, b + 1) if 0 <= k < len(gold) and gold[k] != gold[i]}
        out["no voice" if got[i] in NOBODY else "overlap" if crowd[i] else
            "border" if b - a < 3 and near and all(x in near for x in said[a:b + 1]) else
            "extra voice" if said[i] is None else "another person"] += 1
    return out


def total(rows: list[dict]) -> str:
    n, words = len(rows), sum(r["words"] for r in rows)
    if not n:
        return "no excerpts"
    count = lambda key: sum(r[key] for r in rows)  # noqa: E731
    return (f"words with the right voice {count('right')} of {words} ({count('right') / words:.1%}); excerpts without an error "
            f"{count('clean')} of {n}; with an extra voice {count('extra')}, with merged voices {count('merged')}")


def selftest() -> None:
    m = lambda a, b: measure(list(a), [None if x == "-" else x for x in b])  # noqa: E731
    flags = lambda a, b: tuple(m(a, b)[k] for k in ("right", "clean", "extra", "merged"))  # noqa: E731
    assert flags("AAABBB", "xxxyyy") == (6, True, False, False)  # the numbers themselves mean nothing
    assert flags("AAABBB", "xxyyyy") == (5, True, False, False)  # a border one word off, to either side
    assert flags("AAABBB", "xxxxyy") == (5, True, False, False)
    assert flags("AAAAABBB", "xxxyyyyy") == (6, False, False, False)  # two words off
    assert flags("AAABAAA", "xxxxxxx") == (6, False, False, True)  # a reply of one word is lost
    assert flags("AAABBAAA", "xxxyxxxx") == (7, True, False, False)
    assert flags("AAABBAAA", "xxxxxxxx") == (6, False, False, True)  # both words of a reply went to the neighbours
    assert flags("AAABBB", "xxyxyy") == (4, False, False, False)  # words swapped over one border
    assert flags("AAABBBAAA", "xxxxyxxxx")[1] is False  # a reply cut from both ends
    assert flags("AAABBBAAA", "xxxxyyyxx")[1] is True  # each border one word off, each reply lost one at most
    assert flags("AAAAAA", "xxyxxx") == (5, False, True, False)  # a jump inside a reply
    assert flags("AAAAAA", "yxxxxx") == (5, False, True, False)  # no neighbour before the first word
    assert flags("AAABBB", "xxzyyy") == (5, False, True, False)  # at the border, but not the neighbour's voice
    assert flags("AAABBB", "xx-yyy") == (5, False, False, False)  # a word without a voice is an error
    assert flags("AABBCC", "xxyyxx") == (4, False, False, True)
    assert flags("AABB", "----") == (0, False, False, False)
    assert m("AAAAAA", "xxxxxx")["many"] is False and m("AB", "xx")["many"] is True
    assert measure(["A", "ДОНАТ", "НЕЯСНО", "БЕЗ МЕТКИ", "B"], ["x", "x", "y", None, "y"])["words"] == 2
    assert measure(["ДОНАТ"], ["x"]) is None and measure(["A", "A"], ["x", "donation"])["right"] == 1
    # the largest voice first would give 3 + 0; the best pairs give 2 + 2
    e = lambda a, b, c="": dict(errors(list(a), [None if x == "-" else x for x in b], [str(i) in c for i in range(len(a))]))  # noqa: E731
    assert e("AAAAABBBBB", "xxxyyyyyyy") == {"border": 2} and e("AAAAABBBBB", "xxxyyyyyyy", "3") == {"border": 1, "overlap": 1}
    assert e("AAAAABBBBBB", "xyyyyyyyyyy") == {"another person": 4}  # too long for a border
    assert e("AAAAA", "xxzxx") == {"extra voice": 1} and e("AAABBB", "xx-yyy") == {"no voice": 1}
    assert e("AAABBB", "xxzyyy") == {"extra voice": 1} and e("AAAABAAAA", "xxxxxxxxx") == {"border": 1}
    assert match(list("AAAAABB"), list("xxxyyxx")) == {"x": "B", "y": "A"}
    assert by_word([[0, "a"], [2, "b"]], 5) == ["a", "a", "b", "b", "b"]
    ok = {"lines": [[0, "ГОЛОС 1"], [2, "НЕЯСНО"]], "missed": False, "done": True, "rev": 2}
    assert valid(ok, 3) and not valid(ok, 2) and not valid({**ok, "done": None}, 3) and not valid({}, 3)
    for lines in ([], [[1, "ГОЛОС 1"]], [[0, "ГОЛОС 7"]], [[0, "ДОНАТ"], [0, "ДОНАТ"]], [[0, "БЕЗ МЕТКИ"]], [["0", "ДОНАТ"]], ["ab"]):
        assert not valid({**ok, "lines": lines}, 3), lines
    assert valid({**ok, "lines": [[0, "БЕЗ МЕТКИ"]], "done": False}, 3)
    assert accept(None, {**ok, "was": 0}) == ok and accept({**ok, "rev": 1}, {**ok, "was": 1}) == ok
    assert accept(ok, {**ok, "was": 1}) == ok  # sent twice
    assert accept(ok, {**ok, "missed": True, "was": 1}) is None and accept(ok, {**ok, "missed": True, "was": 0}) is None
    assert total([m("AAABBB", "xxxyyy"), m("AAABAAA", "xxxxxxx")]) == (
        "words with the right voice 12 of 13 (92.3%); excerpts without an error 1 of 2; with an extra voice 0, with merged voices 1")
    assert total([]) == "no excerpts"


PAGE = """<!doctype html><html lang="ru"><meta charset="utf-8"><title>Кто говорит</title>
<style>
body{font:17px/1.35 system-ui;max-width:1000px;height:100vh;box-sizing:border-box;margin:0 auto;padding:8px 16px;background:#15171a;color:#eee;display:flex;flex-direction:column}
#bar,.hint{color:#bbb}.hint{font-size:.85em;margin:4px 0}
video{width:100%;height:34vh;background:#000;border-radius:10px;display:block;flex:none}
.row{margin:2px 0;display:flex;gap:8px;align-items:center;flex-wrap:wrap}
#seek{flex:1;margin:2px 0}
#lines{flex:1;min-height:0;overflow-y:auto;margin:6px 0}
.line{display:flex;gap:8px;align-items:flex-start;padding:4px 6px;border-left:4px solid transparent;border-radius:6px;cursor:pointer}
.line.sel{background:#22262c;border-left-color:#6cf}
.text{flex:1}.w{border-left:2px solid transparent;padding-right:3px}
.line.sel .w:not(:first-child):hover{border-left-color:#fc6;cursor:col-resize}
.w.now{background:#2a5a99;border-radius:4px}
button,select{font:inherit;color:inherit;background:#2a2d33;border:2px solid #555;border-radius:8px;padding:4px 10px;cursor:pointer}
.line select,.line button{font-size:.88em;padding:2px 6px}
button:focus-visible,input:focus-visible,select:focus-visible{outline:3px solid #6cf}
button:disabled{opacity:.4;cursor:default}
.v0{border-color:#6cf}.v1{border-color:#fa5}.v2{border-color:#7d7}.v3{border-color:#e7e}.v4{border-color:#ee6}.v5{border-color:#f77}.v-1{border-color:#f00;color:#f99}
#done{background:#246;border-color:#6cf;margin-left:auto}
#err{color:#f88;font-weight:600;margin:0}
</style>
<div id="bar" role="status" aria-live="polite"></div>
<p class="hint">Отметьте, кто говорит. Один номер — один человек внутри отрывка, кто именно, неважно. Короткие «угу» и смех можно в «НЕЯСНО».
Щелчок по строке играет её. Если в строке говорят двое, щёлкните в выбранной строке по первому слову второго: строка разрежется.</p>
<video id="v" playsinline></video>
<div class="row"><button id="play" type="button">Пуск / пауза (пробел)</button><input id="seek" type="range" min="0" max="1000" value="0" aria-label="Перемотка"><select id="speed" aria-label="Скорость"></select></div>
<div id="lines"></div>
<p id="err" role="alert"></p>
<div class="row"><button id="undo" type="button">Отменить (Ctrl+Z)</button><label><input id="missed" type="checkbox"> есть нераспознанная речь</label>
<button id="done" type="button">Готово, дальше (Enter)</button></div>
<div class="row"><button id="prev" type="button">← Предыдущий</button><button id="next" type="button">Следующий →</button>
<span class="hint">1–6 — голос · 7 — донат · 8 — неясно · R — повторить строку · ↑ ↓ — другая строка · &lt; &gt; — скорость</span></div>
<script>
const $ = id => document.getElementById(id), v = $('v'), speed = $('speed'), SPEEDS = [0.5, 0.75, 1, 1.25, 1.5, 1.75, 2, 2.5, 3];
const esc = s => String(s).replace(/[&<>"]/g, c => ({'&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;'}[c]));
let items, marks, labels, pos, cur, undo, sel, stopAt = null, lit = -1;
const unsaved = new Map(), stored = {};  // stored: number of the state the server has, by id
let sending = false;

speed.innerHTML = SPEEDS.map(s => `<option value="${s}">×${String(s).replace('.', ',')}</option>`).join('');
function setSpeed(s) {
  speed.value = SPEEDS.includes(+s) ? +s : 1;
  v.defaultPlaybackRate = v.playbackRate = +speed.value;
  try { localStorage.voicesSpeed = speed.value; } catch (e) {}
}
try { setSpeed(localStorage.voicesSpeed); } catch (e) { setSpeed(1); }
speed.addEventListener('change', () => { setSpeed(speed.value); speed.blur(); });

const words = () => items[pos].words;
const end = i => cur.lines[i + 1]?.[0] ?? words().length;  // the word after the line
const clock = t => `${Math.floor(t / 60)}:${String(Math.floor(t % 60)).padStart(2, '0')}`;

async function flush() {  // one request at a time: an older state must not come after a newer one
  if (sending) return;
  sending = true;
  try {
    while (unsaved.size) {
      const [id, answer] = unsaved.entries().next().value;
      const r = await fetch('/rate', {method: 'POST', body: JSON.stringify({id, answer: {...answer, was: stored[id] || 0}})});
      if (r.status === 409) {
        unsaved.clear();
        alert('Этот отрывок изменён в другой вкладке. Страница обновится; последнее действие здесь не сохранено.');
        return location.reload();
      }
      if (!r.ok) throw r.status;
      stored[id] = answer.rev;
      if (unsaved.get(id) === answer) unsaved.delete(id);
      $('err').textContent = '';
    }
  } catch (e) {
    $('err').textContent = 'Не сохранилось (' + e + '). Не закрывайте страницу и проверьте, что сервер запущен: сохранение повторяется само.';
  } finally { sending = false; }
}
setInterval(flush, 3000);
addEventListener('beforeunload', e => { if (unsaved.size) e.preventDefault(); });
function save() {
  cur.rev = (marks[items[pos].id]?.rev || 0) + 1;
  marks[items[pos].id] = structuredClone(cur);
  unsaved.set(items[pos].id, marks[items[pos].id]);
  $('err').textContent = '';
  flush();
}
function change(fn) {  // every action goes through here: the state before it is kept for "undo"
  undo.push([structuredClone(cur), sel]); fn(); save(); draw();
}

function draw() {
  const ready = items.filter(i => marks[i.id]?.done).length;
  $('bar').textContent = `Отрывок ${pos + 1} из ${items.length}${cur.done ? ' (готов)' : ''} · готово ${ready} из ${items.length}` +
    (ready === items.length ? ' · Всё размечено, спасибо!' : '');
  $('missed').checked = cur.missed;
  $('undo').disabled = !undo.length; $('prev').disabled = !pos; $('next').disabled = pos === items.length - 1;
  $('lines').innerHTML = cur.lines.map(([a, label], i) => `<div class="line${i === sel ? ' sel' : ''}" data-i="${i}">` +
    `<select class="v${labels.indexOf(label)}" aria-label="Кто говорит в строке ${i + 1}">${(labels.includes(label) ? labels : [label, ...labels]).map(x =>
      `<option${x === label ? ' selected' : ''}>${esc(x)}</option>`).join('')}</select>` +
    `<button type="button" aria-label="Играть строку ${i + 1}">▶ ${clock(words()[a][1])}</button><span class="text">` +
    words().slice(a, end(i)).map(([w], k) => `<span class="w" data-w="${a + k}">${esc(w)}</span> `).join('') + '</span></div>').join('');
  lit = -1;
  document.querySelector('.line.sel')?.scrollIntoView({block: 'nearest'});
}
function load(p) {
  pos = p; sel = -1; undo = []; stopAt = null;
  const it = items[pos];
  cur = structuredClone(marks[it.id] || {lines: it.lines, missed: false, done: false});
  v.src = '/clip/' + it.id;
  $('lines').scrollTop = 0;
  draw();
}
const play = () => v.play().catch(() => {});  // stopped by the next click before it began: not an error
function playLine(i) {
  if (!cur.lines[i]) return;
  sel = i;
  const last = words()[end(i) - 1], after = words()[end(i)];
  v.currentTime = words()[cur.lines[i][0]][1];
  stopAt = Math.max(last[2], Math.min(last[2] + .2, after ? after[1] : Infinity));
  play();
  draw();
}
function setLabel(i, label) {
  if (!cur.lines[i] || !label || cur.lines[i][1] === label) return;
  sel = i;
  change(() => cur.lines[i][1] = label);
}
function cut(i, w) {
  change(() => { cur.lines.splice(i + 1, 0, [w, cur.lines[i][1]]); sel = i + 1; });
  playLine(i + 1);  // the new line is chosen: a digit gives it its voice
}
function back() {
  if (!undo.length) return;
  [cur, sel] = undo.pop();  // with the line chosen then: a digit pressed next must not go to another one
  save(); draw();
}
function toggle() { stopAt = null; v.paused ? play() : v.pause(); }
function done() {
  const i = cur.lines.findIndex(l => !labels.includes(l[1]));
  if (i !== -1) { sel = i; draw(); return void ($('err').textContent = 'В выбранной строке не указано, кто говорит.'); }
  cur.done = true; save();
  const order = items.map((_, k) => (pos + 1 + k) % items.length), p = order.find(k => !marks[items[k].id]?.done);
  if (p === undefined) { v.pause(); draw(); } else load(p);
}

document.addEventListener('click', e => {
  const b = e.target.closest('button'), line = e.target.closest('.line'), w = e.target.closest('.w');
  if (e.target.closest('select, label')) return;
  if (b && e.detail) b.blur();  // after a mouse click the keys are for the page, not for this button
  if (line) {
    const i = +line.dataset.i;
    return i === sel && w && +w.dataset.w > cur.lines[i][0] ? cut(i, +w.dataset.w) : playLine(i);
  }
  if (b) ({play: toggle, undo: back, done, prev: () => load(pos - 1), next: () => load(pos + 1)})[b.id]();
});
$('lines').addEventListener('change', e => setLabel(+e.target.closest('.line').dataset.i, e.target.value));
$('lines').addEventListener('focusin', e => {  // a list opened: its line is the chosen one, or the next digit would go to another line
  if (!e.target.matches('select')) return;
  sel = +e.target.closest('.line').dataset.i;  // no draw(): it would close the list
  document.querySelectorAll('.line').forEach((l, i) => l.classList.toggle('sel', i === sel));
});
$('missed').addEventListener('change', e => { change(() => cur.missed = e.target.checked); e.target.blur(); });
v.addEventListener('click', toggle);
v.addEventListener('ended', () => stopAt = null);
$('seek').addEventListener('input', () => { stopAt = null; if (v.duration) v.currentTime = $('seek').value / 1000 * v.duration; });
$('seek').addEventListener('change', () => $('seek').blur());
document.addEventListener('keydown', e => {
  if (!items?.length) return;
  if ((e.ctrlKey || e.metaKey) && e.code === 'KeyZ') { e.preventDefault(); return back(); }  // by the key, not the letter: any layout
  if (e.ctrlKey || e.altKey || e.metaKey) return;
  const k = e.key, go = k === 'Enter' || k === ' ';
  if (e.target.matches('select')) {  // a list keeps the keys that move in it; any other key is for the page
    if (['ArrowUp', 'ArrowDown', 'Escape', 'Tab', 'Shift'].includes(k) || go) return;
    e.target.blur();
  }
  if (go && e.target.closest('button, input')) return;
  if (e.repeat && !k.startsWith('Arrow')) return e.preventDefault();
  if (e.shiftKey && (e.code === 'Period' || e.code === 'Comma')) setSpeed(SPEEDS[SPEEDS.indexOf(+speed.value) + (e.code === 'Period' ? 1 : -1)] ?? speed.value);
  else if (k === ' ') toggle();
  else if (k === 'Enter') done();
  else if (e.code === 'KeyR') playLine(sel);
  else if (k === 'ArrowDown') playLine(Math.min(sel + 1, cur.lines.length - 1));
  else if (k === 'ArrowUp') playLine(Math.max(sel - 1, 0));
  else if (k >= '1' && k <= '8' && k.length === 1) setLabel(sel, labels[k - 1]);
  else return;
  e.preventDefault();
});
setInterval(() => {  // finer than "timeupdate": a line must stop before the next one begins
  if (!items?.length) return;
  const t = v.currentTime;
  if (stopAt !== null && !v.paused && !v.seeking && t >= stopAt) { v.pause(); stopAt = null; }
  if (v.duration && document.activeElement !== $('seek')) $('seek').value = 1000 * t / v.duration;
  const n = words().findIndex(([, s, e]) => s <= t && t < Math.max(e, s + .1));
  if (n === lit) return;
  document.querySelector('.w.now')?.classList.remove('now');
  const el = document.querySelector(`.w[data-w="${n}"]`);
  el?.classList.add('now');
  if (!v.paused) el?.scrollIntoView({block: 'nearest'});
  lit = n;
}, 40);

(async () => {
  let form;
  ({form, items, marks} = await (await fetch('/items')).json());
  labels = form.labels;
  for (const id in marks) stored[id] = marks[id].rev;
  if (!items.length) return void ($('bar').textContent = 'Размечать нечего: список пуст.');
  load(Math.max(0, items.findIndex(i => !marks[i.id]?.done)));
})();
</script></html>"""
