"""Check real re-picks, false re-picks on held strings and missing first attacks."""

import argparse
import json
import zipfile
from collections import Counter
from pathlib import Path

from score_parts import assignment, at_attack, load, read_notes


def measure(item, path, role):
    notes = [at_attack(v) for v in read_notes(path, role)]
    ref = item["lead"]
    matches = assignment(ref, notes, 0.05)
    c = Counter(
        cases=1, expected=len(ref), matched=len(matches), empty=int(len(notes) == 0)
    )
    repick = item["mode"] == "repick"
    for target in item["targets"]:
        p = target["pitch"]
        t = target["time"]
        idx = next(
            i
            for i, n in enumerate(ref)
            if n["pitch"] == p
            and n["time"] < t - 0.05
            and n["time"] + n["length"] >= t - 0.04
        )
        hit = idx in matches
        new = any(n["pitch"] == p and abs(n["time"] - t) <= 0.05 for n in notes)
        c["targets"] += 1
        c["first"] += int(hit)
        c["second"] += int(new)
        c["truePair" if repick else "unbroken"] += int(hit and new == repick)
        if repick:
            label = f"level{target['level']}"
            c[label] += 1
            c[label + "Correct"] += int(hit and new)
        elif hit:
            v = notes[matches[idx]]
            c["heldPast"] += int(not new and v["time"] + v["length"] >= t + 0.055)
    return c


def compare(base):
    result = {}
    cases = load(base / "cases.json")
    for side in ("before", "after"):
        for role in ("lead", "mix"):
            stats = {m: Counter() for m in ("hold", "drop", "repick")}
            for item in cases:
                p = base / item["name"] / side
                row = measure(item, p, role)
                stats[item["mode"]].update(row)
            if any(stats.values()):
                result[side + "." + role] = stats
    return result


if __name__ == "__main__":
    a = argparse.ArgumentParser(description=__doc__)
    a.add_argument("bundle", type=Path)
    a.add_argument("--output", type=Path)
    args = a.parse_args()
    with zipfile.ZipFile(args.bundle) as archive:
        data = compare(zipfile.Path(archive))
    text = json.dumps(data, ensure_ascii=False, indent=2)
    print(text)
    if args.output:
        args.output.write_text(text, encoding="utf-8")
