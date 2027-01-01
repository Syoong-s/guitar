"""Score professional tabs and source separation against local overdub exercises.

Each subdirectory in 'recordings' is produced by test-parts.py. Run the
desktop test host with <output>/<case> compare <mix.wav> professional audio.
The previous professional version exported high/low candidate tabs and a
single guitar stem. Those tabs can be compared with the same command.
"""

import argparse
import hashlib
import io
import json
import zipfile
from collections import Counter, defaultdict
from pathlib import Path

import numpy as np
import soundfile as sf
from scipy.optimize import linear_sum_assignment
from scipy.signal import resample_poly
from score_transcription import OPEN, load

ROLES = {"lead": "主音吉他", "rhythm": "节奏吉他", "mix": ""}


def read_notes(folder, role="mix"):
    """Reconstruct PerformanceMap including tempo changes and string steals."""
    name = ROLES[role]
    path = folder / ("professional" + ("-" + name if name else "") + ".fret")
    info = load(folder / "professional.json")
    if "error" in info or not path.exists():
        return []
    song = load(path)
    size = song["numerator"] * 16 // song["denominator"]
    ticks = [info["origin"]]
    for bar in song["bars"]:
        ticks.append(
            ticks[-1] + size * 15 / (song["bpm"] * (bar.get("tempoRatio") or 1))
        )

    def at(step):
        j = min(len(ticks) - 2, int(step // size))
        return ticks[j] + (ticks[j + 1] - ticks[j]) * (step / size - j)

    notes = []
    for i, bar in enumerate(song["bars"]):
        for hit in bar["hits"]:
            played = {p["string"]: p for p in (hit.get("performance") or [])}
            for tone in hit["notes"]:
                string = tone["string"]
                p = played.get(string, {})
                step = i * size + hit["step"]
                start = max(0, step + p.get("offset", 0))
                end = min(
                    start + p.get("length", hit["length"]), size * len(song["bars"])
                )
                notes.append(
                    {
                        "pitch": OPEN[string] + tone["fret"] + song.get("capo", 0),
                        "fret": tone["fret"],
                        "string": string,
                        "time": at(start),
                        "grid": at(step),
                        "length": at(end) - at(start),
                        "velocity": p.get("velocity", hit["velocity"]),
                        "curve": p.get("slide") or p.get("cents") or [],
                        "slide": bool(p.get("slide")),
                    }
                )
    notes.sort(key=lambda p: p["time"])
    ends = {}
    for n in reversed(notes):
        end = ends.get(n["string"], np.inf)
        original = n["length"]
        if end < n["time"] + original:
            n["length"] = max(0, end - n["time"])
            count = round(len(n["curve"]) * n["length"] / original)
            n["curve"] = n["curve"][:count] if count > 1 else []
        ends[n["string"]] = n["time"]
    if role == "mix":
        if len(notes) != info["candidates"][0]["count"]:
            raise ValueError(f"Missing score notes in {folder}")
        if info.get("performed"):
            for a, b in zip(notes, info["performed"], strict=True):
                if (
                    a["pitch"] != b["pitch"]
                    or a["string"] != b["string"]
                    or abs(a["time"] - b["at"]) > 1e-5
                    or abs(a["length"] - b["duration"]) > 1e-5
                ):
                    raise ValueError(f"Score playback mismatch in {folder}")
    return notes


def assignment(ref, pred, tolerance=0.08):
    """Maximum cardinality, minimum onset error, no reusing a detection."""

    def index(notes):
        grouped = defaultdict(list)
        for i, n in enumerate(notes):
            grouped[n["pitch"]].append(i)
        return grouped

    left, right = index(ref), index(pred)
    pairs = {}
    for pitch, truth in left.items():
        heard = right[pitch]
        if not heard:
            continue
        at = lambda notes, ids: np.array([notes[i]["time"] for i in ids])
        gap = np.abs(at(ref, truth)[:, None] - at(pred, heard))
        eligible = gap <= tolerance + 1e-9
        rows, cols = linear_sum_assignment(np.where(eligible, gap, 1e6))
        pairs.update(
            {
                truth[i]: heard[j]
                for i, j in zip(rows, cols, strict=True)
                if eligible[i, j]
            }
        )
    return pairs


def peak(note):
    return max(map(abs, note.get("curve", [])), default=0)


def at_attack(note):
    """Exercises name the first sounding pitch, a tab names the physical fret.

    Represent a pre-bent note in the same coordinates as the reference.
    Every point keeps its original absolute pitch. Ignore neither the
    release nor any re-bend and leave the stored fingering untouched.
    """
    curve = note.get("curve")
    if not curve or curve[0] < 65 or note.get("slide"):
        return note
    shift = round(curve[0] / 100)
    return dict(
        note,
        pitch=note["pitch"] + shift,
        curve=[value - 100 * shift for value in curve],
    )


def score_notes(ref, pred):
    pred = [at_attack(n) for n in pred]
    pairs = assignment(ref, pred)
    stats = Counter(hits=len(pairs), predicted=len(pred), expected=len(ref))
    for j, n in enumerate(pred):
        if j not in pairs.values() and peak(n) >= 65:
            stats["extraBend"] += 1
    for i, truth in enumerate(ref):
        if truth.get("level", 0) <= -10:
            stats["quiet"] += 1
            stats["quietHit"] += int(i in pairs)
        if truth.get("style") == "mute":
            stats["mute"] += 1
            stats["muteHit"] += int(i in pairs)
        bend = peak(truth) >= 65
        if bend:
            stats["bend"] += 1
        vibrato = truth.get("style") == "vibrato"
        if vibrato:
            stats["vibrato"] += 1
        if i not in pairs:
            continue
        n = pred[pairs[i]]
        stats["onsetError"] += abs(truth["time"] - n["time"])
        stats["lengthError"] += abs(truth["length"] - n["length"])
        is_bend = peak(n) >= 65
        if not bend and is_bend:
            stats["falseBend"] += 1
        if not bend and not vibrato:
            continue
        # Sample the score at the reference's original times. A cut-off
        # tail or a missing bend contributes zero displacement, no warping.
        curve = n["curve"] or [0, 0]
        t = np.arange(len(truth["curve"])) * 0.01 + truth["time"] - n["time"]
        y = np.interp(
            t, np.linspace(0, n["length"], len(curve)), curve, left=0, right=0
        )
        error = abs(y - truth["curve"])
        kind = "bend" if bend else "vibrato"
        stats[kind + "Paired"] += 1
        stats[kind + "Error"] += float(error.sum())
        stats[kind + "Frames"] += len(error)
        if bend:
            stats["bendHit"] += int(is_bend)
            stats["bendOK"] += int(is_bend and error.mean() < 40)
    return stats


def summary(values):
    counts = Counter()
    for row in values:
        counts.update(row)
    tp, p, r = counts["hits"], counts["predicted"], counts["expected"]

    def ratio(a, b):
        return counts[a] / counts[b] if counts[b] else None

    return {
        **counts,
        "extra": p - tp,
        "missed": r - tp,
        "precision": ratio("hits", "predicted"),
        "recall": ratio("hits", "expected"),
        "f1": 2 * tp / (p + r) if p + r else None,
        "weakRecall": ratio("quietHit", "quiet"),
        "muteRecall": ratio("muteHit", "mute"),
        "bendMAE": ratio("bendError", "bendFrames"),
        "vibratoMAE": ratio("vibratoError", "vibratoFrames"),
        "onsetMAE": ratio("onsetError", "hits"),
        "durationMAE": ratio("lengthError", "hits"),
    }


def si_sdr(estimate, reference):
    """One scale factor over the stereo image. No channel or time alignment."""
    if estimate.shape != reference.shape or not np.any(reference):
        raise ValueError("Empty or unaligned reference")
    estimate = estimate - estimate.mean(axis=0)
    reference = reference - reference.mean(axis=0)
    target = reference * ((reference * estimate).sum() / (reference * reference).sum())
    return float(
        10
        * np.log10(
            max(1e-12, (target * target).sum())
            / max(1e-12, ((estimate - target) ** 2).sum())
        )
    )


def score_audio(folder, source, pair):
    path = folder / "professional-guitar.wav"
    if not path.exists():
        return {}
    bus, rate = sf.read(path, always_2d=True, dtype="int16")
    if rate != 22050 or bus.shape[1] != 2:
        raise ValueError("Unexpected PCM format")

    def signal(role, pcm):
        ref, hz = sf.read(source / (role + ".flac"), always_2d=True)
        if hz != 44100:
            raise ValueError("Unexpected ground-truth sample rate")
        return si_sdr(pcm.astype(float) / 32768, resample_poly(ref, 1, 2, axis=0))

    stems = ("lead", "rhythm")
    result = {"bus_" + role: signal(role, bus) for role in stems}
    if pair.exists():
        with zipfile.ZipFile(pair) as z:
            total = np.zeros_like(bus, dtype=np.int32)
            for role in stems:
                x, sr = sf.read(
                    io.BytesIO(z.read(ROLES[role] + ".wav")),
                    always_2d=True,
                    dtype="int16",
                )
                if sr != rate or x.shape != bus.shape:
                    raise ValueError("Stem misalignment")
                total += x
                result[role] = signal(role, x)
            if not np.array_equal(total, bus):
                raise ValueError("Non-complementary stems")
    return result


def evaluate(recordings, output):
    folders = sorted(recordings.glob("*/truth.json"))
    if not folders:
        raise ValueError(f"No exercises in {recordings}")
    rows = []
    for f in folders:
        ref = load(f)
        if (
            hashlib.sha256((f.parent / "mix.wav").read_bytes()).hexdigest()
            != ref["sha256"]
        ):
            raise ValueError(f"Audio hash mismatch in {f.parent}")
        folder = output / ref["name"]
        expected = ref.get("expectPair", True)
        pair = folder / "professional-双轨.zip"
        meta = load(folder / "professional.json")
        if "stems" in meta and not pair.exists():
            raise ValueError(
                f"Missing dual export for {folder}. Pass audio to the test host."
            )
        row = {
            "name": ref["name"],
            "group": ref["group"],
            "title": ref["title"],
            "expectedPair": expected,
            "paired": pair.exists(),
            "scores": {},
        }
        for role in ROLES:
            truth = ref["lead"] + ref["rhythm"] if role == "mix" else ref[role]
            row["scores"][role] = score_notes(truth, read_notes(folder, role))
        if expected:
            row["audio"] = score_audio(folder, f.parent, pair)
        rows.append(row)
    return rows


def combine(rows):
    paired = [r for r in rows if r["expectedPair"]]
    data = {
        "lead": summary(r["scores"]["lead"] for r in paired),
        "rhythm": summary(r["scores"]["rhythm"] for r in paired),
        "both": summary(r["scores"][k] for r in paired for k in ("lead", "rhythm")),
        "mix": summary(r["scores"]["mix"] for r in rows),
        "pairs": sum(r["paired"] for r in paired),
        "expectedPairs": len(paired),
        "falseSplits": sum(r["paired"] for r in rows if not r["expectedPair"]),
    }
    audio = defaultdict(list)
    for r in paired:
        for key, value in r["audio"].items():
            audio[key].append(value)
    data["meanSI_SDR"] = {key: float(np.mean(values)) for key, values in audio.items()}
    return data


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("recordings", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--save", type=Path)
    args = parser.parse_args()
    rows = evaluate(args.recordings, args.output)
    totals = {"all": combine(rows)}
    for group in sorted({r["group"] for r in rows}):
        totals[group] = combine([r for r in rows if r["group"] == group])
    print(json.dumps(totals, indent=2, ensure_ascii=False))
    if args.save:
        args.save.write_text(
            json.dumps({"groups": totals, "cases": rows}, ensure_ascii=False, indent=2),
            encoding="utf-8",
        )


if __name__ == "__main__":
    main()
