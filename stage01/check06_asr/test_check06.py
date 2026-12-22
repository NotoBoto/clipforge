"""Self-check of the check 6 helpers: python stage01/check06_asr/test_check06.py (needs numpy: use the asr-venv)."""
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from compare import STOCK, compare, diff, norm, repeat_words  # noqa: E402
from samples import ass_events, ass_time, pick  # noqa: E402


def w(start, word):
    return (start, start + 0.3, norm(word))


assert norm("Ёлка,") == "елка" and norm("—") == ""

ref = [w(0, "раз"), w(1, "два"), w(2, "три"), w(3, "четыре")]
assert diff(ref, ref) == (0, [0, 0, 0, 0])
errors, shifts = diff(ref, [w(0.1, "раз"), w(1, "два"), w(2, "тли")])  # one replaced, one missing
assert errors == 2 and [round(s, 2) for s in shifts] == [0.1, 0]
assert diff([], ref)[0] == 4 and diff(ref, [])[0] == 4

r = compare(ref + [w(301, "пять")], ref)  # second window is missing in the other variant
assert r["disagree_pct"] == 20.0 and r["shift_median_s"] == 0
assert compare([], [])["disagree_pct"] == 0.0

assert repeat_words("а б в г".split()) == 0
assert repeat_words("да да да".split()) == 0 and repeat_words("ну да да да да вот".split()) == 4
assert repeat_words("и раз два три раз два три раз два три раз два три".split()) == 12
assert repeat_words("раз два раз два раз два".split()) == 0  # three times is still speech
assert STOCK.search("Продолжение следует...") and not STOCK.search("включи субтитры")

assert ass_time(0) == "0:00:00.00" and ass_time(3723.456) == "1:02:03.46" and ass_time(-1) == "0:00:00.00"
ev = ass_events([{"s": 10.0, "e": 10.4, "w": "раз"}, {"s": 10.5, "e": 13.0, "w": "два"}], t0=10.0)
assert len(ev) == 2
assert ev[0].startswith("Dialogue: 0,0:00:00.00,0:00:00.50,") and ev[0].endswith("{\\c&H00FFFF&}раз{\\c&HFFFFFF&} два")
assert ",0:00:00.50,0:00:01.50," in ev[1]  # the last word of a line is capped at 1 s

cands = [{"rec": r_, "start": 30.0 * i, "words": 20 + i, "loud": -40 + i, "burst": i % 7, "peak": -30 + i, "differs": 0}
         for r_ in ("A", "B") for i in range(40)]
picks = pick(cands)
assert len(picks) == 10 and len({(p["rec"], p["start"]) for p in picks}) == 10
assert {p["rec"] for p in picks} == {"A", "B"}
print("ok")
