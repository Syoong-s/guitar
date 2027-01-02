"""Test sparse picks and effect-only controls without distributing recordings.

Use the electric guitar samples in the desktop player. The two artificial
backgrounds and the clean reference are shared across matching trials.
"""

import argparse
import json
import runpy
from pathlib import Path

import numpy as np
import soundfile as sf

ROOT = Path(__file__).resolve().parents[1]
RATE = 22050
LENGTH = 22
TOLERANCE = 0.085
MODES = ("quick", "separated", "professional")
CHANNELS = ("left", "right", "side")


def backgrounds(t, rng):
    # Multiple inharmonic resonances with independent decays. The position
    # of the strongest ring changes between the left and right channels.
    bells = np.zeros((len(t), 2))
    for i, frequency in enumerate((952, 1829, 2713, 4937, 5537, 7026)):
        age = (t + 0.13 * i) % (0.94 + 0.09 * i)
        env = (1 - np.exp(-age * 1400)) * np.exp(-age * (1.4 + i * 0.25))
        pan = (1, 0.58) if i % 2 else (0.61, 1)
        bells += (np.sin(2 * np.pi * frequency * t) * env)[:, None] * pan
    # Low impulses with an octave and weak upper partials inside the
    # guitar range. There is no guitar in either control.
    age = t % 0.79
    attack = np.exp(-8 * age) + 0.65 * np.exp(-10 * ((t - 0.315) % 0.79))
    phase = 2 * np.pi * (39.7 * t - 0.9 * attack)
    pulse = (0.14 + attack) * (
        np.sin(phase) + 0.28 * np.sin(2 * phase) + 0.13 * np.sin(4 * phase)
    )
    thumps = pulse[:, None] + 0.002 * rng.standard_normal(bells.shape)
    return {"bell": bells, "pulse": thumps}


def octave_controls(directory, seed, bank):
    """Measure entry after pulses, with and without a centered bass."""
    trials = {}
    duration = 2.32
    t = np.arange(round(RATE * duration)) / RATE
    for i, (tone, pitch) in enumerate((("clean", 40), ("drive", 40), ("clean", 45), ("drive", 45))):
        at = 4.87 + 0.08 * i
        age = np.arange(round(at * RATE)) / RATE
        prelude = backgrounds(age, np.random.default_rng(seed + i))["pulse"] * 0.12
        prelude[-420:] *= np.linspace(1, 0, 420)[:, None]
        # Keep the guitar audible in both channels and in their difference.
        # The centered bass has a partial exactly at the guitar pitch.
        take = i // 2
        wave = bank[tone][pitch][take].copy()
        wave /= np.max(np.abs(wave))
        guitar = np.column_stack((wave[:len(t)], -0.73 * wave[:len(t)])) * 0.46
        frequency = 440 * 2 ** ((pitch - 69) / 12) / 2
        phase = 2 * np.pi * frequency * t
        bass = np.exp(-0.32 * t) * (1 - np.exp(-450 * t)) * (
            np.sin(phase) + 0.18 * np.sin(2 * phase) + 0.11 * np.sin(3 * phase)
        )
        bass = np.broadcast_to(bass[:, None] * 0.39, guitar.shape)
        for kind, signal in (("solo", guitar), ("both", guitar + bass), ("control", bass)):
            name = f"{tone}-{pitch}-{kind}"
            audio = np.vstack((prelude, signal))
            audio[-660:] *= np.linspace(1, 0, 660)[:, None]
            sf.write(directory / (name + ".wav"), audio, RATE, "PCM_16")
            cues = [] if kind == "control" else [
                dict(at=len(age) / RATE, pitch=pitch, duration=len(t) / RATE, tone=tone,
                     take=take, durationTolerance=TOLERANCE)
            ]
            trials[name] = dict.fromkeys(CHANNELS, cues)
    return trials


def generate(directory, seed, channels=False, overlap=False, octaves=False):
    directory.mkdir(parents=True, exist_ok=True)
    if any(directory.iterdir()):
        raise ValueError("Use a new output directory to keep trials separate.")
    rng = np.random.default_rng(seed)
    reader = runpy.run_path(str(ROOT / "tools/test-reattacks.py"))["bank"]
    bank = {k: reader(ROOT / "src/FretStudio.Core/Assets", k) for k in ("clean", "drive")}
    if octaves:
        trials = octave_controls(directory, seed, bank)
    else:
        trials = background_controls(directory, rng, bank, channels, overlap)
    (directory / "labels.json").write_text(
        json.dumps(dict(seed=seed, trials=trials), indent=2), encoding="utf-8"
    )


def background_controls(directory, rng, bank, channels, overlap):
    t = np.arange(RATE * LENGTH) / RATE
    dry = np.zeros((len(t), 2))
    cues = []
    pattern = ((40, 0.7), (45, 0.56), (52, 0.48), (40, 0.88), (45, 0.64))
    for i, (pitch, duration) in enumerate(pattern):
        tone = "drive" if i % 2 else "clean"
        start = round((3 + 3.8 * i + rng.uniform(-0.09, 0.09)) * RATE)
        take = int(rng.integers(2))
        wave = bank[tone][pitch][take][:round(duration * RATE)].copy()
        wave[-800:] *= np.linspace(1, 0, 800)
        dry[start:start + len(wave)] = wave[:, None]
        cues.append(dict(at=start / RATE, pitch=pitch, duration=len(wave) / RATE, tone=tone, take=take))

    def write(name, signal):
        sf.write(directory / (name + ".wav"), 0.7 * signal / np.max(np.abs(signal)), RATE, "PCM_16")

    trials = {}
    if not channels:
        write("dry", dry)
        trials["dry"] = cues
    effects = backgrounds(t, rng)
    if overlap:
        # Match average power before mixing, so that neither band is a
        # reliable proxy for total energy. Retain the exact same dry picks.
        bell = effects["bell"]
        pulse = effects["pulse"]
        bell /= np.sqrt(np.mean(bell**2))
        pulse /= np.sqrt(np.mean(pulse**2))
        angle = np.linspace(0, np.pi / 2, len(t))[:, None]
        effects = {
            "overlap": bell + pulse,
            "crossfade": bell * np.cos(angle) + pulse * np.sin(angle),
        }
    for name, fx in effects.items():
        fx /= np.max(np.abs(fx))
        if channels:
            # Keep the difference signal constant for all three pans.
            # The channel with no guitar is also a negative control.
            for label, pan in (("none", (0, 0)), ("left", (1, 0)), ("right", (0, -1)), ("wide", (0.5, -0.5))):
                title = name + "-" + label
                write(title, dry * pan + 0.45 * fx)
                trials[title] = {
                    mode: cues if level else []
                    for mode, level in zip(CHANNELS, (*pan, pan[0] - pan[1]))
                }
            continue
        write(name, fx)
        write(name + "-picks", dry + 0.45 * fx)
        trials[name] = []
        trials[name + "-picks"] = cues
    return trials


def score(directory):
    labels = json.loads((directory / "labels.json").read_text(encoding="utf-8"))
    print("seed", labels["seed"], "tolerance", TOLERANCE, "s")
    failures = 0
    for name, expected in labels["trials"].items():
        cases = expected if isinstance(expected, dict) else dict.fromkeys(MODES, expected)
        for mode, cues in cases.items():
            def early_signal(time):
                return time is not None and (not cues or time < cues[0]["at"] - TOLERANCE)

            path = directory / name / (mode + ".json")
            data = json.loads(path.read_text(encoding="utf-8-sig"))
            if "error" in data:
                if not cues and data["error"].startswith(("检测到持续的背景声", "没有找到可信", "未检测到清晰音高")):
                    print(name, mode, "no guitar")
                    continue
                print(name, mode, "could not transcribe", data["error"])
                failures += 1
                continue
            if data["device"] != "DirectML" or not data.get("gpuName"):
                raise ValueError(f"{path} did not use DirectML")
            notes = list(data["performed"])
            errors = []
            wrong_duration = 0
            for cue in cues:
                near = [
                    (abs(note["at"] - cue["at"]), i)
                    for i, note in enumerate(notes)
                    if note["pitch"] == cue["pitch"]
                ]
                if near and min(near)[0] <= TOLERANCE:
                    note = notes.pop(min(near)[1])
                    error = abs(note["duration"] - cue["duration"])
                    errors.append(error)
                    if "durationTolerance" in cue and error > cue["durationTolerance"]:
                        wrong_duration += 1
            missing = len(cues) - len(errors)
            early = sum(early_signal(c["firstAttackSeconds"]) for c in data["candidates"])
            stems = data.get("stems") or {}
            signals = (data.get("firstSignalSeconds"), stems.get("leadSignalSeconds"), stems.get("rhythmSignalSeconds"))
            leak = any(map(early_signal, signals))
            failures += int(bool(missing or notes or early or leak or wrong_duration or not cues))
            if wrong_duration:
                print(name, mode, "durations beyond tolerance", wrong_duration)
            print(
                name, mode, "hits", len(errors), "missed", missing, "extra", len(notes),
                "early scores", early, "early signal", leak,
                "duration MAE ms", round(1000 * np.mean(errors), 1) if errors else "-",
            )
    print("trials with discrepancies", failures)
    return int(failures != 0)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("generate", "score"))
    parser.add_argument("directory", type=Path)
    parser.add_argument("--seed", type=int, default=147831)
    parser.add_argument("--channels", action="store_true", help="generate left, right and side controls")
    parser.add_argument("--overlap", action="store_true", help="mix bells and pulses at equal power or crossfade")
    parser.add_argument("--octaves", action="store_true", help="test low strings with simultaneous centered bass in channels mode")
    args = parser.parse_args()
    if args.octaves and (args.channels or args.overlap):
        parser.error("--octaves is a separate set of channel controls")
    if args.command == "generate":
        generate(args.directory, args.seed, args.channels, args.overlap, args.octaves)
    else:
        raise SystemExit(score(args.directory))
