"""Compare electric-guitar contours in the default playable score.

Use the written pitches and actual string playback times directly. No
time warping or pitch shifting. Missing frames count against coverage.
"""

import argparse
import json
import zipfile
from collections import Counter, defaultdict
from pathlib import Path

import numpy as np
from score_parts import assignment, at_attack, load, read_notes


def judge(target, gesture, notes):
    p = target["pitch"]
    t = target["time"]
    length = target["length"]
    result = Counter(targets=1)
    main = [n for n in notes if n["pitch"] == p and abs(n["time"] - t) <= 0.08]
    repick = gesture in ("picked", "leap")
    # Score every ten milliseconds, including the final pitch of the
    # movement but avoiding the last 20 ms of the string damper.
    ref = np.asarray(target["path"])
    pos = np.arange(len(ref)) / 100
    moving = (pos >= (0 if gesture in ("picked", "leap", "hold") else target["start"])) & (
        pos <= length - 0.02
    )
    time = t + pos[moving]
    result["frames"] = len(time)
    if not main:
        return result
    result["found"] = 1
    n = min(main, key=lambda a: abs(a["time"] - t))
    heard = n["curve"] or [0]
    rel = time - n["time"]
    path = np.interp(rel, np.linspace(0, n["length"], len(heard)), heard)
    match = (rel >= 0) & (rel < n["length"]) & (abs(path - ref[moving]) <= 50)
    result["covered"] = int(match.sum())
    extra = [
        a
        for a in notes
        if a != n and abs(a["pitch"] - p) <= 4 and t - 0.07 <= a["time"] < t + length
    ]
    last = t + target["end"]
    dest = p - target["depth"] if gesture == "picked" else p + target["depth"]
    separate = [
        a
        for a in notes
        if a["pitch"] == dest and abs(a["time"] - last) <= 0.08
    ]
    continuous = len(main) == 1 and not extra
    result["split"] = int(not continuous)
    if repick:
        sound = bool(separate) and abs(n["time"] + n["length"] - t - length) < 0.12
        movement = max(map(abs, heard)) < 80
    elif gesture in ("rise", "landing"):
        destination = [a for a in notes if a["pitch"] == dest]
        arrival = t + length
        repicks = sum(abs(a["time"] - arrival) < 0.08 for a in destination)
        premature = any(t - 0.05 <= a["time"] < arrival - 0.08 for a in destination)
        sound = (
            np.any(match & (time >= last - 0.02))
            and not premature
            and (gesture != "landing" or repicks == 1)
        )
        movement = n["slide"]
    elif gesture == "hold":
        sound = n["time"] + n["length"] >= t + length - 0.08
        movement = max(map(abs, heard)) < 80
    elif gesture == "slide":
        sound = np.any(
            match & (time >= last - 0.02) & (path < -target["depth"] * 100 + 50)
        )
        movement = n["slide"]
    else:
        assert gesture == "bend"
        sound = max(heard) >= target["depth"] * 100 - 45 and np.any(
            match & (time >= last - 0.02) & (abs(path) < 50)
        )
        movement = not n["slide"]
    right = continuous and sound and match.mean() >= 0.8
    result["sound"] = int(right)
    result["technique"] = int(right and movement)
    return result


def measure(case, folder):
    notes = [at_attack(n) for n in read_notes(folder)]
    ref = case["notes"]
    stats = Counter(
        cases=1,
        empty=int(not notes),
        expected=len(ref),
        predicted=len(notes),
        matched=len(assignment(ref, notes)),
    )
    for target in case["targets"]:
        stats.update(judge(target, case["gesture"], notes))
    return stats


def evaluate(cases):
    stats = defaultdict(Counter)
    for case, folder in cases:
        row = measure(case, folder)
        for key in ("total", case["gesture"], case["texture"], case["name"]):
            stats[key].update(row)
    if not stats:
        raise ValueError("No exercises found")
    return stats


def compare(base):
    cases = load(base / "cases.json")
    return {
        side: evaluate((c, base / c["name"] / side) for c in cases)
        for side in ("before", "after")
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path, help="Exercise directory or comparison ZIP")
    parser.add_argument("predictions", nargs="?", type=Path, help="Desktop test output")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    if args.source.is_dir():
        if not args.predictions or not args.predictions.is_dir():
            parser.error("Supply the folder containing predictions")
        results = evaluate(
            (load(p), args.predictions / p.stem)
            for p in sorted(args.source.glob("glide-*.json"))
        )
    else:
        with zipfile.ZipFile(args.source) as archive:
            results = compare(zipfile.Path(archive))
    text = json.dumps(results, indent=2)
    print(text)
    if args.output:
        args.output.write_text(text, encoding="utf8")
