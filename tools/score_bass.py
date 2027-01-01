"""Score lower strings on otherwise identical electric guitar chords.

Measure the actual duration left after the player has reused a string.
No detection, a short attack and an uninterrupted sustain are three distinct
answers, each tested against a separate recording of the same upper notes.
"""

import argparse
import json
import zipfile
from collections import Counter, defaultdict
from pathlib import Path

from score_parts import assignment, at_attack, load, read_notes


def measure(case, folder):
    notes = [at_attack(n) for n in read_notes(folder)]
    ref = case["notes"]
    hits = assignment(ref, notes)
    counts = Counter(
        cases=1,
        empty=int(not notes),
        expected=len(ref),
        predicted=len(notes),
        matched=len(hits),
    )
    for target in case["targets"]:
        t, p = target["time"], target["pitch"]
        end = t + 0.8 * target["length"]
        attacks = [n for n in notes if n["pitch"] == p and abs(n["time"] - t) <= 0.08]
        later = any(n["pitch"] == p and t + 0.08 < n["time"] < end for n in notes)
        held = any(n["time"] + n["length"] >= end for n in attacks)
        cut = len(attacks) == 1 and 0.04 <= attacks[0]["length"] < 0.4
        if case["style"] == "absent":
            # A whole file rejected for lack of guitar is not a successful mute.
            right = (
                bool(notes)
                and not attacks
                and not later
                and not any(
                    n["pitch"] == p
                    and n["time"] < t
                    and n["time"] + n["length"] > t + 0.08
                    for n in notes
                )
            )
        elif case["style"] == "hold":
            right = held and len(attacks) == 1 and not later
        else:
            assert case["style"] == "short"
            right = cut and not later
        counts["targets"] += 1
        counts["attacked"] += int(bool(attacks))
        counts["held"] += int(held)
        counts["extra"] += int(len(attacks) > 1 or later)
        counts["correct"] += int(right)
    return counts


def evaluate(cases):
    stats = defaultdict(Counter)
    for case, folder in cases:
        row = measure(case, folder)
        for key in ("total", case["name"], case["style"]):
            stats[key].update(row)
    if not stats:
        raise ValueError("No bass exercises found")
    return stats


def compare(base):
    cases = load(base / "cases.json")
    return {
        side: evaluate((c, base / c["name"] / side) for c in cases)
        for side in ("before", "after")
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "source", type=Path, help="Exercise directory or comparison ZIP"
    )
    parser.add_argument("predictions", nargs="?", type=Path, help="Desktop test output")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    if args.source.is_dir():
        if not args.predictions or not args.predictions.is_dir():
            parser.error("Supply the folder containing predictions")
        results = evaluate(
            (load(p), args.predictions / p.stem)
            for p in sorted(args.source.glob("bass-*.json"))
        )
    else:
        with zipfile.ZipFile(args.source) as archive:
            results = compare(zipfile.Path(archive))
    text = json.dumps(results, indent=2)
    print(text)
    if args.output:
        args.output.write_text(text, encoding="utf8")
