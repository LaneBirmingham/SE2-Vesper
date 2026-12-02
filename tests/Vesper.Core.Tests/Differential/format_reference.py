"""Reference values for Py.Format (str.format with keywords, as Vesper's name patterns use it): writes
Data/py_format.json, [template, n, result or {"error": type, "message": text}], from CPython.

Run from the repository root: `uv run python tests/Vesper.Core.Tests/Differential/format_reference.py`.
"""
import json
import random
from pathlib import Path

OUT = Path(__file__).resolve().parent.parent / "Data" / "py_format.json"
KW = {"name": "Battery 1.5 m", "type": "é☃", "thrust": "", "facing": "Up"}
NS = [0, 5, -1234, 1234567, 255, 65]

FIELDS = [
    "{n", "{n:d", "{n!r", "{n!", "{n!r:", "{n:{", "{n:>{w}}", "{n:", "{n[0]", "{n.x", "{:d}", "a{n:d}b{", "{n:d}}",
    "{{n", "{n!x}", "{n!rr}", "{n:{w}", "{ n}", "{a{b}}", "{n:{n}{n}}", "{n:{n:{n}}}", "{n!r:>{n}}", "{type!a}",
    "{type!r}", "{name!s:>20}", "{n[}", "{n]}", "{n:}", "{n!}", "{!r}", "{n:{}}", "{0:{}}", "{0}", "{}", "{name[0]}",
    "{name[x]}", "{name[99]}", "{name[1]x}", "{name.}", "{n.real}", "{n.imag}", "{n.denominator}", "{n.numerator:>4}",
    "{n.foo}", "{name.foo}", "{n[0]}", "{facing}{thrust}{n}", "Thruster {facing} {n}", "}", "{", "x}}y{{z", "{nope}",
    "{name:{nope}}", "{nope:{n:{n}}}", "{n:{w:{w}}}", "{name!r:{n}}", "{n!c}", "{n!\u00e9}", "{n!\t}", "{n:\u0663}",
    "{n:.\u0663f}", "{\u0663}", "{name[\u0661]}", "{n:99999999999999999999}", "{99999999999999999999}",
]

SPEC_PARTS = [
    ["", "", "", "<", ">", "^", "=", "*<", "0>", "x^", "==", "{<", "}>"],
    ["", "", "+", "-", " "],
    ["", "", "", "z"],
    ["", "", "#"],
    ["", "", "0"],
    ["", "", "1", "5", "08", "12"],
    ["", "", "", ",", "_", ",_", "_,", ",,"],
    ["", "", "", ".0", ".1", ".3", ".", ".12"],
    ["", "", "d", "x", "X", "o", "b", "c", "n", "s", "e", "E", "f", "F", "g", "G", "%", "q", "dd"],
]


def run(template: str, n: int):
    try:
        return template.format(n=n, w=3, **KW)
    except (KeyError, IndexError, ValueError, TypeError, AttributeError, OverflowError) as e:
        t = type(e).__name__
        msg = e.args[0] if isinstance(e, KeyError) and e.args else str(e)
        return {"error": "TypeError" if t == "AttributeError" else t, "message": str(msg)}


def main() -> None:
    rng = random.Random(2026)
    cases = []
    for t in FIELDS:
        for n in (5, 0):
            cases.append([t, n, run(t, n)])
    specs = {"".join(rng.choice(p) for p in SPEC_PARTS) for _ in range(1200)}
    for spec in sorted(specs):
        for field in ("n", "name"):
            t = "{" + field + ":" + spec.replace("{", "{{").replace("}", "}}") + "}"
            if "{{" in t or "}}" in t:
                continue  # a brace in the spec is a nested field, covered above
            ns = [0] if field == "name" else NS if not isinstance(run(t, 5), dict) else [5]  # every n where it formats
            for n in ns:
                cases.append([t, n, run(t, n)])
    OUT.write_text("[\n" + ",\n".join(json.dumps(c, ensure_ascii=False) for c in cases) + "\n]\n", encoding="utf-8")
    errors = sum(1 for c in cases if isinstance(c[2], dict))
    print(f"{len(cases)} cases ({errors} errors) -> {OUT}")


if __name__ == "__main__":
    main()
