"""Score the shared pitch independently on each guitar, including missing parts."""

import argparse
import json
import zipfile
from collections import Counter, defaultdict
from pathlib import Path

import numpy as np
from score_parts import assignment, at_attack, load, peak, read_notes


def measure(ref, folder):
    counts = Counter()
    tracks = {}
    for role in ("lead", "rhythm"):
        pred = [at_attack(n) for n in read_notes(folder, role)]
        matching = assignment(ref[role], pred)
        counts[role + "Hits"] += len(matching)
        counts[role + "Extra"] += len(pred) - len(matching)
        counts[role + "Missed"] += len(ref[role]) - len(matching)
        tracks[role] = pred, {i: pred[j] for i, j in matching.items()}
    pred, lead = tracks["lead"]
    _, rhythm = tracks["rhythm"]
    for target in ref["targets"]:
        t, p = target["time"], target["pitch"]
        end, turn = target["end"], target["turn"]
        first = next(
            j for j, n in enumerate(ref["lead"]) if abs(n["time"] - t) < 0.001
        )
        chords = [
            j
            for j, n in enumerate(ref["rhythm"])
            if n["pitch"] == p and t - 0.05 < n["time"] < turn + 0.05
        ]
        assert len(chords) == 2
        backing = all(j in rhythm and peak(rhythm[j]) < 65 for j in chords)
        repeats = [
            n for n in pred if n["pitch"] == p and t + 0.08 < n["time"] < end - 0.08
        ]
        counts["targets"] += 1
        counts["leadAttack"] += int(first in lead)
        counts["chordPair"] += int(backing)
        counts["chordBent"] += int(
            any(j in rhythm and peak(rhythm[j]) >= 65 for j in chords)
        )
        if first not in lead:
            counts["lateStart"] += int(bool(repeats))
            continue
        if ref["action"] != "repick":
            counts["falseRepick"] += int(bool(repeats))
        entry = lead[first]
        if ref["action"] == "repick":
            right = (
                first + 1 in lead
                and len(repeats) == 1
                and peak(lead[first + 1]) < 65
            )
            good = right and peak(entry) < 65
        elif ref["action"] == "hold":
            long = entry["time"] + entry["length"] >= t + 0.8 * (end - t)
            good = not repeats and peak(entry) < 65 and long
        else:
            truth = ref["lead"][first]["curve"]
            motion = entry["curve"] or [0, 0]
            when = np.arange(len(truth)) * 0.01 + t - entry["time"]
            trace = np.interp(
                when, np.linspace(0, entry["length"], len(motion)), motion, left=0, right=0
            )
            error = np.abs(trace - truth).mean()
            # A missing release must not pass solely because a long,
            # stationary onset reduces the average error.
            late = entry["time"] + entry["length"] >= end - 0.18
            returned = abs(motion[-1]) <= 48
            counts["followed"] += int(peak(entry) >= 65 and error < 40)
            good = not repeats and peak(entry) >= 65 and error < 40 and late and returned
        counts["leadOK"] += int(good)
        counts["bothOK"] += int(good and backing)
    return counts


def evaluate(cases):
    stats = defaultdict(Counter)
    for name, ref, folder in cases:
        row = measure(ref, folder)
        for key in (name, ref["action"], name.split("-")[1] + "." + ref["action"]):
            stats[key].update(row)
    if not stats:
        raise ValueError("No unison exercises")
    return stats


def compare(base):
    output = {}
    cases = load(base / "cases.json")
    for side in ("before", "after"):
        output[side] = evaluate(
            (name, load(base / name / "ref.json"), base / name / side)
            for name in cases
        )
    return output


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path, help="Exercise directory or comparison ZIP")
    parser.add_argument("predictions", nargs="?", type=Path, help="Desktop test output")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    if args.source.is_dir():
        if not args.predictions or not args.predictions.is_dir():
            parser.error("Pass the directory of predictions as the second argument")
        results = evaluate(
            (p.stem, load(p), args.predictions / p.stem)
            for p in sorted(args.source.glob("unison-*.json"))
        )
    else:
        with zipfile.ZipFile(args.source) as archive:
            results = compare(zipfile.Path(archive))
    text = json.dumps(results, ensure_ascii=False, indent=2)
    print(text)
    if args.output:
        args.output.write_text(text, encoding="utf8")
