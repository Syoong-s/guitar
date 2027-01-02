"""Check the technique labels shown by TAB and the neck, including negative controls.

Generate disconnected test tones from the bundled electric guitar samples.
Read back the saved scores through the client's C# performance map.
"""

import argparse
import hashlib
import json
import runpy
import subprocess
from pathlib import Path

import numpy as np
import soundfile as sf

ROOT = Path(__file__).resolve().parents[1]
RATE = 22050
TESTS = ROOT / "tests/FretStudio.Tests/bin/Release/net10.0/FretStudio.Tests.dll"
KINDS = (
    "hold", "tune", "vibrato", "quarter", "bend", "return",
    "hammer", "pull", "down", "separate", "separatedown",
)


def ramp(x):
    return (1 - np.cos(np.pi * np.clip(x, 0, 1))) / 2


def exercise(bank, texture, seed):
    audio = np.zeros((110 * RATE, 2))
    rng = np.random.default_rng(seed)
    labels = []

    def add(start, pitch, seconds, curve, color, pan=0, gain=1):
        tones = bank[color]
        key = min(tones, key=lambda k: abs(k - pitch))
        samples = tones[key][int(rng.integers(2))]
        t = np.arange(int(RATE * seconds)) / RATE
        index = np.cumsum(2 ** ((curve(t) / 100 + pitch - key) / 12))
        src = samples[: int(index[-1]) + 2]
        assert index[-1] < len(src)
        voice = np.interp(index, np.arange(len(src)), src)
        voice[-281:] *= np.linspace(1, 0, 281)
        begin = round(start * RATE)
        audio[begin : begin + len(t)] += voice[:, None] * gain * np.sqrt([1 - pan, 1 + pan])

    arm = texture == "arm"
    kinds = ("tremolo", "hold", "double", "bend") if arm else KINDS
    pitches = [45, 48, 52, 55, 60, 63] if arm else [57, 62, 66, 71, 75, 79]
    cases = [(kind, pitch) for pitch in pitches for kind in kinds]
    rng.shuffle(cases)
    at = 0.43
    for kind, p in cases:
        length = round(rng.uniform(0.75, 1.05), 2)
        mid = round(rng.uniform(0.23, 0.35), 2)
        width = float(rng.choice([0.008, 0.013, 0.021]))
        drift = rng.uniform(-4, 4)

        def curve(t):
            if kind in ("tremolo", "double"):
                move = -185 * ramp((t - mid) / 0.156) * ramp((mid + 0.385 - t) / 0.156)
            elif kind == "vibrato":
                move = 40 * np.sin(np.pi * 12.2 * t) * ramp((t - 0.07) / 0.10)
            elif kind == "quarter":
                move = 55 * ramp((t - mid) / 0.205)
            elif kind == "bend":
                move = 200 * ramp((t - mid) / 0.17)
            elif kind == "return":
                move = 200 * ramp((t - mid) / 0.158) * ramp((mid + 0.417 - t) / 0.158)
            elif kind in ("hammer", "pull"):
                move = (200 if kind == "hammer" else -200) * ramp((t - mid) / width)
            elif kind == "down":
                move = -200 * ramp((t - (length - 0.230)) / 0.145)
            else:
                move = 28 if kind == "tune" else 0
            return drift + move + t * 0

        def fixed(t):
            return t * 0

        if arm:
            # Move three, two, one or none of three strings. A bridge dip
            # should be suggested only for the common three-string motion.
            count = {"tremolo": 3, "double": 2, "bend": 1, "hold": 0}[kind]
            for i, delta in enumerate((0, 4, 7)):
                def shifted(t, delay=0.008 * i):
                    return curve(t + delay)

                change = shifted if i >= 3 - count or kind == "hold" else fixed
                add(at + 0.008 * i, p + delta, length, change, "clean", gain=1 - 0.06 * i)
        else:
            color = "clean" if texture == "clean" else "drive"
            pan = 0
            if texture == "wide":
                pan = -0.52
                low = p - (21 if p > 62 else 15)
                for i, delta in enumerate((0, 7, 12)):
                    add(at - 0.065 + 0.012 * i, low + delta, length, fixed, "clean", 0.42, 0.25)
            if kind.startswith("separate"):
                delta = 2 if kind == "separate" else -2
                add(at, p, mid, curve, color, pan)
                add(at + mid, p + delta, length - mid, curve, color, pan, 0.78)
            else:
                add(at, p, length, curve, color, pan)
        labels.append(dict(start=at, length=length, kind=kind, pitch=p, mid=mid, width=width))
        at += length + float(rng.uniform(0.185, 0.315))

    audio = audio[: round(at * RATE)]
    if texture == "wide":
        lag = int(0.162 * RATE)
        audio[lag:] += 0.09 * audio[:-lag, ::-1]
    return np.rint(audio * 23400 / np.max(abs(audio))).astype("<i2"), labels


def generate(folder, seed):
    folder.mkdir(parents=True, exist_ok=True)
    reader = runpy.run_path(str(ROOT / "tools/test-reattacks.py"))["bank"]
    bank = {k: reader(ROOT / "src/FretStudio.Core/Assets", k) for k in ("clean", "drive")}
    for texture in ("clean", "drive", "wide", "arm"):
        audio, cases = exercise(bank, texture, seed)
        name = f"gestures-{texture}-{seed}"
        meta = dict(texture=texture, cases=cases, pcm_sha256=hashlib.sha256(audio.tobytes()).hexdigest())
        sf.write(folder / (name + ".flac"), audio, RATE)
        (folder / (name + ".json")).write_text(json.dumps(meta, indent=2), encoding="utf8")
        print(name, len(cases))


def match(case, notes, arm):
    start, p, kind = case["start"], case["pitch"], case["kind"]
    segment = [n for n in notes if start - 0.08 <= n["at"] < start + case["length"] - 0.01]
    if arm:
        dips = [n for n in segment if n["action"] == "TremoloBar"]
        if kind != "tremolo":
            return not dips
        return (
            len(dips) == 3
            and len({n["line"] for n in dips}) == 3
            and sorted(n["pitch"] for n in dips) == [p, p + 4, p + 7]
        )

    # The extra chord in wide takes is at least three semitones below
    # the test pitch. Keep both possible re-picked pitches in the test.
    hits = [n for n in segment if n["pitch"] >= p - 2]
    if not hits or hits[0]["pitch"] != p or abs(hits[0]["at"] - start) > 0.08:
        return False
    if kind.startswith("separate"):
        return (
            len(hits) == 2
            and hits[1]["pitch"] == p + (2 if kind == "separate" else -2)
            and abs(hits[1]["at"] - start - case["mid"]) <= 0.08
            and all(n["action"] is None for n in hits)
        )
    if len(hits) != 1:
        return False
    note = hits[0]
    if kind in ("hold", "tune"):
        return note["action"] is None
    if kind in ("quarter", "bend", "return", "vibrato"):
        return note["mark"] == {"quarter": "↑0.5", "bend": "↑2", "return": "↑2↓", "vibrato": "≈"}[kind]
    return (note["action"], note["amount"]) == {
        "hammer": ("HammerOn", 200), "pull": ("PullOff", -200), "down": ("Slide", -200)
    }[kind]


def evaluate(folder, output):
    files = sorted(folder.glob("gestures-*.json"))
    if not files:
        raise ValueError(f"No gesture fixtures in {folder}")
    for f in files:
        meta = json.loads(f.read_text(encoding="utf8"))
        pcm, rate = sf.read(f.with_suffix(".flac"), dtype="int16")
        if rate != RATE or hashlib.sha256(pcm.astype("<i2").tobytes()).hexdigest() != meta["pcm_sha256"]:
            raise ValueError(f"Audio does not match labels for {f.stem}")
        result = output / f.stem
        origin = json.loads((result / "professional.json").read_text(encoding="utf-8-sig"))["origin"]
        arm = meta["texture"] == "arm"
        parts = ["professional"]
        if meta["texture"] == "wide":
            parts.append("professional-主音吉他")
        for part in parts:
            path = result / (part + ".fret")
            if not path.is_file():
                raise FileNotFoundError(path)
            data = subprocess.check_output(["dotnet", str(TESTS), "--gestures", str(path)])
            notes = json.loads(data)
            for n in notes:
                n["at"] += origin
            row = []
            groups = sorted({c["kind"] for c in meta["cases"]})
            for kind in groups:
                items = [c for c in meta["cases"] if c["kind"] == kind]
                count = sum(match(c, notes, arm) for c in items)
                row.append(f"{kind} {count}/{len(items)}")
            print(f.stem, part, " ".join(row))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path)
    parser.add_argument("--seed", type=int, default=37393)
    parser.add_argument("--scores", type=Path)
    args = parser.parse_args()
    if args.scores:
        evaluate(args.folder, args.scores)
    else:
        generate(args.folder, args.seed)
