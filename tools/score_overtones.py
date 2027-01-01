"""Compare detected lead attacks in matching held and picked takes."""

import argparse
import json
import zipfile
from collections import Counter, defaultdict
from pathlib import Path

from score_parts import assignment, at_attack, load, read_notes


def judge(ref, folder):
    lead = ref["lead"]
    notes = [at_attack(n) for n in read_notes(folder, "lead")]
    found = assignment(lead, notes)
    stats = Counter(
        hits=len(found), extra=len(notes) - len(found), missed=len(lead) - len(found)
    )
    success = []
    for t in ref["targets"]:
        start, turn, p = t["attack"], t["turn"], t["pitch"]
        low = next(
            i for i, n in enumerate(lead) if n["time"] == start and n["pitch"] == t["root"]
        )
        stop = start + lead[low]["length"]
        upper = [n for n in notes if n["pitch"] == p and start - 0.05 < n["time"] < stop - 0.05]
        sustain = low in found and notes[found[low]]["time"] + notes[found[low]][
            "length"
        ] >= start + 0.8 * (stop - start)
        stats["root"] += 1
        stats["rootOK"] += int(sustain)
        if ref["picked"]:
            target = next(
                i for i, n in enumerate(lead) if n["time"] == turn and n["pitch"] == p
            )
            good = target in found
            stats["picked"] += 1
            stats["hitsUpper"] += int(good)
            if t["level"] <= -9:
                stats["soft"] += 1
                stats["hitsSoft"] += int(good)
            success.append(good and len(upper) == 1 and sustain)
        else:
            stats["ring"] += 1
            stats["falseUpper"] += int(bool(upper))
            success.append(not upper and sustain)
    return stats, success


def evaluate(cases):
    results = defaultdict(Counter)
    for n, read, path in cases:
        a, b = (read(n + "-" + s) for s in ("ring", "strike"))
        if (
            a["targets"] != b["targets"]
            or a["rhythm"] != b["rhythm"]
            or a["picked"]
            or not b["picked"]
        ):
            raise ValueError("Expected matched exercises")
        stats, ring = judge(a, path(n + "-ring"))
        more, played = judge(b, path(n + "-strike"))
        stats.update(more)
        stats["pairs"] += len(ring)
        stats["both"] += sum(x and y for x, y in zip(ring, played, strict=True))
        for label in ("all", n, *n.split("-")[1:]):
            results[label].update(stats)
    if not results:
        raise ValueError("No pairs available")
    return results


def compare(root):
    return {
        stage: evaluate(
            (
                name,
                lambda n: load(root / n / "ref.json"),
                lambda n, stage=stage: root / n / stage,
            )
            for name in load(root / "cases.json")
        )
        for stage in ("before", "after")
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path, help="Original exercises or score ZIP")
    parser.add_argument("predictions", nargs="?", type=Path)
    parser.add_argument("--output", type=Path)
    options = parser.parse_args()
    if options.source.is_dir():
        if not options.predictions:
            parser.error("Specify the directory containing the predictions")
        scores = evaluate(
            (
                f.stem.removesuffix("-ring"),
                lambda n: load(options.source / (n + ".json")),
                lambda n: options.predictions / n,
            )
            for f in sorted(options.source.glob("partials-*-ring.json"))
        )
    else:
        with zipfile.ZipFile(options.source) as archive:
            scores = compare(zipfile.Path(archive))
    text = json.dumps(scores, ensure_ascii=False, indent=2)
    print(text)
    if options.output:
        options.output.write_text(text, encoding="utf-8")
