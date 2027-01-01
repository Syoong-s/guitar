"""Compare saved candidate scores to a timed reference .fret file.

Usage: python tools/score_transcription.py reference.fret compare-output
Use a reference aligned to the recording, including leading rests if needed.
"""

import argparse
import json
from pathlib import Path

OPEN = (0, 64, 59, 55, 50, 45, 40)


def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def notes(path, start=0.0, performed=False):
    song = load(path)
    size = song["numerator"] * 16 // song["denominator"]
    result = []
    previous = 0.0
    for bar in song["bars"]:
        step = 15 / (song["bpm"] * (bar.get("tempoRatio") or 1.0))
        for attack in bar["hits"]:
            parts = {item["string"]: item for item in attack.get("performance") or []}
            for note in attack["notes"]:
                pitch = OPEN[note["string"]] + song.get("capo", 0) + note["fret"]
                part = parts.get(note["string"], {})
                # For a pre-bend, the sounding attack is above the fret.
                curve = part.get("cents")
                if curve and curve[0] >= 65:
                    pitch += round(curve[0] / 100)
                pos = attack["step"] + (part.get("offset", 0) if performed else 0)
                result.append((pitch, start + (previous if pos < 0 else step) * pos))
        previous = step
        start += size * step
    return sorted(result)


def matches(reference, predicted, tolerance=0.080):
    """Match the earliest compatible pair for each pitch, using each note once."""
    i = j = hits = 0
    while i < len(reference) and j < len(predicted):
        pitch, time = reference[i]
        candidate, at = predicted[j]
        if pitch < candidate or (pitch == candidate and at > time + tolerance):
            i += 1
        elif pitch > candidate or at < time - tolerance:
            j += 1
        else:
            hits += 1
            i += 1
            j += 1
    return hits


def evaluate(reference, output, mode, performed=False, tolerance=0.080):
    info = load(output / (mode + ".json"))
    # A rejected backing has no predictions, even on a rerun in a folder
    # that still contains an older .fret file.
    prediction = (
        []
        if "error" in info
        else notes(output / (mode + ".fret"), info["origin"], performed)
    )
    hit = matches(reference, prediction, tolerance)
    return {
        "TP": hit,
        "FP": len(prediction) - hit,
        "FN": len(reference) - hit,
        "precision": hit / max(len(prediction), 1),
        "recall": hit / max(len(reference), 1),
        "F1": 2 * hit / max(1, len(prediction) + len(reference)),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("reference", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument(
        "--offset", type=float, default=0.0, help="Reference start in recording seconds"
    )
    parser.add_argument(
        "--performed",
        action="store_true",
        help="Use individual string timing when present",
    )
    parser.add_argument("--tolerance-ms", type=int, default=80)
    args = parser.parse_args()
    if args.tolerance_ms < 0:
        parser.error("Tolerance cannot be negative")
    reference = notes(args.reference, args.offset, args.performed)
    if not reference:
        parser.error("Reference contains no notes")
    found = False
    for mode in ("quick", "separated", "professional"):
        if (args.output / (mode + ".json")).exists():
            result = evaluate(
                reference, args.output, mode, args.performed, args.tolerance_ms / 1000
            )
            print(mode, json.dumps(result))
            found = True
    if not found:
        parser.error("No compare output found")


if __name__ == "__main__":
    main()
