"""Can a rhythm guitarist re-strum the high string or leave it ringing?

Match notes in the rhythm TAB once, then compare the two renditions of
each example. The lead performance is fixed across each pair.
"""

import argparse
import json
import zipfile
from collections import Counter, defaultdict
from pathlib import Path

from score_parts import assignment, at_attack, load, peak, read_notes


def judge(ref, folder):
    chords = ref["rhythm"]
    notes = [at_attack(n) for n in read_notes(folder, "rhythm")]
    pairs = assignment(chords, notes)
    matched = {i: notes[j] for i, j in pairs.items()}
    stats = Counter(
        attacks=len(pairs), extra=len(notes) - len(pairs), missed=len(chords) - len(pairs)
    )
    roll = ref["top"] == "strum"
    results = []
    for event in ref["targets"]:
        p = event["pitch"]
        rows = [
            i
            for i, n in enumerate(chords)
            if p == n["pitch"] and event["time"] - 0.05 < n["time"] < event["turn"] + 0.05
        ]
        if len(rows) != (2 if roll else 1):
            raise ValueError("Unexpected top-string annotation")
        start = chords[rows[0]]["time"]
        stop = chords[rows[-1]]["time"] + chords[rows[-1]]["length"]
        extra = [n for n in notes if p == n["pitch"] and start + 0.08 < n["time"] < stop - 0.08]
        good = all(i in matched and peak(matched[i]) < 65 for i in rows)
        if roll:
            stats["strum"] += 1
            stats["lostSecond"] += int(rows[1] not in matched)
            good = good and len(extra) == 1
            stats["strumOK"] += int(good)
        else:
            stats["ring"] += 1
            stats["falseSecond"] += int(bool(extra))
            if good:
                note = matched[rows[0]]
                good = not extra and note["time"] + note["length"] >= start + 0.8 * (
                    stop - start
                )
            stats["ringOK"] += int(good)
        results.append(good)
    return results, stats


def evaluate(cases):
    outcomes = defaultdict(Counter)
    for name, ref, prediction in cases:
        a, b = (ref(name + "-" + kind) for kind in ("strum", "ring"))
        if a["lead"] != b["lead"] or a["targets"] != b["targets"]:
            raise ValueError("The lead and times must be identical across the pair")
        correct, base = judge(a, prediction(name + "-strum"))
        sustained, second = judge(b, prediction(name + "-ring"))
        base.update(second)
        base["pairs"] += len(correct)
        base["both"] += sum(x and y for x, y in zip(correct, sustained, strict=True))
        group, profile, action = name.split("-")[1:]
        for key in (name, "all", group, profile, action):
            outcomes[key].update(base)
    if not outcomes:
        raise ValueError("No paired predictions")
    return outcomes


def compare(root):
    labels = load(root / "cases.json")
    return {
        key: evaluate(
            (name, lambda n: load(root / n / "ref.json"), lambda n, key=key: root / n / key)
            for name in labels
        )
        for key in ("before", "after")
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path, help="Exercise directory or comparison ZIP")
    parser.add_argument("predictions", nargs="?", type=Path)
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    if args.source.is_dir():
        if not args.predictions or not args.predictions.is_dir():
            parser.error("Pass the directory of predictions as the second argument")
        results = evaluate(
            (
                p.stem.removesuffix("-strum"),
                lambda n: load(args.source / (n + ".json")),
                lambda n: args.predictions / n,
            )
            for p in sorted(args.source.glob("top-*-strum.json"))
        )
    else:
        with zipfile.ZipFile(args.source) as archive:
            results = compare(zipfile.Path(archive))
    text = json.dumps(results, ensure_ascii=False, indent=2)
    print(text)
    if args.output:
        args.output.write_text(text, encoding="utf8")
