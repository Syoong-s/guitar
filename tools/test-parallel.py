"""Generate and score local, labelled double-stop and parallel guitar tests.

Use only the single-note samples shipped with the player. Both players
occasionally rest, independently of the beat. The lowest three strings
in the busy variants compete with the lower line for the same hand.
"""

import argparse
import hashlib
import json
import runpy
from pathlib import Path

import numpy as np
import soundfile as sf

RATE = 22050
ROOT = Path(__file__).resolve().parents[1]
# Upper and lower timbre, pan of the upper note, extra chord strums.
MIXES = [
    ("drive", "drive", 0.61, False),
    ("drive", "clean", -0.48, False),
    ("drive", "drive", -0.62, True),
    ("drive", "drive", 0.10, True),
    ("clean", "clean", 0.55, False),
    ("clean", "drive", -0.47, True),
]


def render(bank, seed, config):
    top, bottom, pan, bed = config
    rng = np.random.default_rng(seed)
    ref = {"lead": [], "rhythm": [], "pauses": [], "pairs": []}
    output = np.zeros((RATE * 22, 2))

    def play(part, at, pitch, seconds, db, assist=False):
        upper = part == "lead"
        tones = bank["clean" if assist else top if upper else bottom]
        key = min(tones, key=lambda k: abs(k - pitch))
        samples = tones[key][int(rng.integers(2))]
        offset = (0.047 if upper else -0.037) + rng.uniform(-0.025, 0.025)
        cursor = np.arange(round(RATE * seconds)) * 2 ** ((pitch - key + offset) / 12)
        src = samples[: int(cursor[-1]) + 2]
        voice = np.interp(cursor, np.arange(len(src)), src, right=0)
        voice[-220:] *= np.linspace(1, 0, 220)
        side = (pan if upper else -pan) * (0.5 if assist else 1)
        begin = round(at * RATE)
        output[begin : begin + len(voice)] += (
            voice[:, None] * 10 ** (db / 20) * np.sqrt([1 - side, 1 + side])
        )
        ref[part].append(dict(pitch=pitch, time=at, length=seconds, level=db, low=assist))

    for group in range(8):
        period = float(rng.choice([0.165, 0.186, 0.228, 0.242]))
        when = 0.47 + 2.6 * group
        previous = 0
        mute = rng.choice(np.arange(1, 9), 2, replace=False)
        for i in range(10):
            start = when + period * i
            upper = int(rng.integers(69, 81))
            while abs(upper - previous) < 2:
                upper = int(rng.integers(69, 81))
            previous = upper
            lower = upper - int(rng.choice([3, 4, 5]))
            if i != mute[0]:
                play("lead", start, upper, period * 0.9, float(rng.uniform(-4, 0)))
            else:
                ref["pauses"].append([start, "lead"])
            if i != mute[1]:
                play("rhythm", start + rng.uniform(-0.013, 0.013), lower,
                     period * 0.88, float(rng.uniform(-5, -1)))
            else:
                ref["pauses"].append([start, "rhythm"])
            if i not in mute:
                ref["pairs"].append([start, upper, lower])
            if bed and i % 2 == 0:
                bass = int(rng.integers(40, 48))
                for k, pitch in enumerate((bass, bass + 7, bass + 12)):
                    play("rhythm", start + 0.008 * k, pitch, period * 1.51, -9 - k, True)
    pcm = np.rint(output * 28340 / np.max(np.abs(output))).astype("<i2")
    return pcm, ref


def generate(folder, seed):
    reader = runpy.run_path(str(ROOT / "tools/test-reattacks.py"))["bank"]
    bank = {k: reader(ROOT / "src/FretStudio.Core/Assets", k) for k in ("drive", "clean")}
    folder.mkdir(parents=True, exist_ok=True)

    def save(name, audio, ref):
        ref["pcm_sha256"] = hashlib.sha256(audio.tobytes()).hexdigest()
        sf.write(folder / (name + ".wav"), audio, RATE)
        (folder / (name + ".json")).write_text(json.dumps(ref), encoding="utf8")

    for i, config in enumerate(MIXES):
        save(f"intervals-{seed}-{i}", *render(bank, seed + i, config))
    # The two pitches now belong to one instrument. Test a single
    # centered source, a panned one and two short stereo reflections.
    for i in range(3):
        audio, _ = render(bank, seed + 793992 + i, ("drive", "drive", 0, False))
        x = audio[:, 0].astype("f")
        if i == 1:
            audio = np.stack([x * 0.49, x * 0.87], axis=1).round().astype("<i2")
        if i == 2:
            a, b = (np.pad(x[:-n], (n, 0)) for n in (243, 427))
            audio = np.stack([0.78 * x + 0.2 * a, 0.78 * x + 0.2 * b], axis=1).round().astype("<i2")
        save(f"intervals-{seed}-one-{i}", audio, {"single": True})


def evaluate(folder, output):
    from score_parts import assignment, read_notes

    cases = sorted(folder.glob("intervals-*.json"))
    if not cases:
        raise ValueError(f"No interval fixtures in {folder}")
    for f in cases:
        path = output / f.stem
        ref = json.loads(f.read_text(encoding="utf8"))
        audio, rate = sf.read(f.with_suffix(".wav"), dtype="int16")
        if rate != RATE or hashlib.sha256(audio.astype("<i2").tobytes()).hexdigest() != ref["pcm_sha256"]:
            raise ValueError(f"Audio does not match labels for {f.stem}")
        status = json.loads((path / "professional.json").read_text(encoding="utf-8-sig"))
        if "error" in status:
            raise ValueError(f"{path} {status['error']}")
        pred = {k: read_notes(path, k) for k in ("lead", "rhythm")}
        split = all(pred.values())
        if ref.get("single"):
            print(f.stem, "false split" if split else "single")
            continue

        def heard(part, t, pitch):
            return any(abs(n["time"] - t) <= 0.08 and n["pitch"] == pitch for n in pred[part])

        correct = sum(
            heard("lead", t, a) and heard("rhythm", t, b) for t, a, b in ref["pairs"]
        )
        # The background chords are below 62. A missing split is a
        # failure, never a perfect score on the silent-voice control.
        extra = sum(
            any(abs(n["time"] - t) <= 0.08 and n["pitch"] >= 62 for n in pred[role])
            for t, role in ref["pauses"]
        )
        matches = " ".join(
            f"{k} {len(assignment(ref[k], pred[k]))}/{len(ref[k])} in {len(pred[k])}"
            for k in pred
        )
        silence = f"{extra}/{len(ref['pauses'])}" if split else "no split"
        print(f.stem, matches, f"pairs {correct}/{len(ref['pairs'])} rest errors {silence}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path)
    parser.add_argument("--seed", type=int, default=75263)
    parser.add_argument("--scores", type=Path)
    args = parser.parse_args()
    if args.scores:
        evaluate(args.folder, args.scores)
    else:
        generate(args.folder, args.seed)
