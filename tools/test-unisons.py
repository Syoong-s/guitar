"""Controlled, original exercises for two electric guitars.

Both players land on a common note. A second chord is strummed while
the soloist either bends the sustained note, holds it, or re-picks it.
Within each triplet only the solo gesture changes. No input songs or
model predictions are used in the synthesis.
"""

import argparse
import hashlib
import json
import runpy
from pathlib import Path

import numpy as np
import soundfile as sf

RATE = 22050
PROFILES = {
    "wide": ("drive", "clean", -0.57, 0.53, 0.0),
    "close": ("clean", "clean", 0.14, -0.08, 0.0),
    "delay": ("drive", "drive", 0.28, -0.26, 0.17),
}


# Extra fixed draws. C/D form the additional development set. E/F hold
# the two picking patterns but change timing, detuning, levels and pan.
# Each row contains seed, picking pattern, close pans, delay pans and
# feedback, wide pans, then independent tuning offsets in semitones.
EXTRA = {
    "c": (584071, 1, (-0.12, 0.09), (0.39, -0.31, 0.12), (-0.49, 0.41), (-0.041, 0.049)),
    "d": (903619, 0, (0.08, -0.09), (-0.31, 0.34, 0.23), (0.63, -0.45), (-0.024, 0.029)),
    "e": (241097, 1, (-0.15, 0.13), (0.29, -0.33, 0.18), (-0.57, 0.56), (-0.033, 0.019)),
    "f": (78137, 0, (0.11, -0.12), (-0.37, 0.27, 0.12), (0.42, -0.47), (-0.049, 0.024)),
}


def exercise(tones, group, profile, action, *, ring_top=False, alternating=False):
    solo, backing, left, right, echo = PROFILES[profile]
    variant = int(group == "b")
    seed = 18175 + 3011 * variant
    tuning = (0.023, -0.019)
    period, motion, offset = (0.418, 0.574), (-0.028, 0.038), (-0.016, 0.016)
    drop = 1
    if group in EXTRA:
        seed, variant, close, delayed, wide, tuning = EXTRA[group]
        left, right, echo = {"close": (*close, 0.0), "wide": (*wide, 0.0), "delay": delayed}[
            profile
        ]
        period, motion, offset = (0.388, 0.530), (-0.044, 0.04), (-0.021, 0.021)
        drop = 2
    rng = np.random.default_rng(seed)
    tracks = {role: np.zeros((24 * RATE, 2), dtype="f4") for role in ("lead", "rhythm")}
    ref = {"lead": [], "rhythm": [], "targets": [], "action": action}

    def play(role, p, at, length, level, take, turn=None, depth=0):
        lead = role == "lead"
        pan = left if lead else right
        voice = tones[solo if lead else backing]
        sample = min(voice, key=lambda x: abs(x - p))
        x = voice[sample][take % 2]
        t = np.arange(round(length * RATE)) / RATE
        pitch = np.zeros_like(t)
        if turn is not None:
            rise = np.clip((t - turn) / 0.165, 0, 1)
            fall = np.clip((length - 0.07 - t) / 0.225, 0, 1)
            pitch = np.minimum(rise, fall) * (depth + 11 * np.sin(34 * (t - turn)))
        speed = 2 ** ((p - sample + pitch / 100 + tuning[0 if lead else 1]) / 12)
        cursor = np.cumsum(speed) - speed
        assert cursor[-1] < len(x) - 1
        wave = np.interp(cursor, np.arange(len(x)), x)
        wave[-220:] *= np.linspace(1, 0, 220)
        first = round(at * RATE)
        tracks[role][first : first + len(t)] += (
            wave[:, None] * np.sqrt([1 - pan, 1 + pan]) * 10 ** (level / 20)
        )
        cents = np.interp(np.arange(0, length - 1e-6, 0.01), t, pitch).round().astype(int)
        ref[role].append(
            {
                "pitch": p,
                "time": round(at, 6),
                "length": round(length, 6),
                "level": level,
                "curve": cents.tolist(),
            }
        )

    start = 0.33
    # A short answering phrase after each landing establishes the
    # soloist's tone and location independently of the target event.
    for i, pitch in enumerate(rng.permutation(np.arange(65, 75))):
        p = int(pitch)
        dt = float(rng.uniform(*period))
        length = 2.56 * dt
        gain = [0, -4, -8, -10, -2][(i + variant) % 5]
        second = start + dt
        move = second + float(rng.uniform(*motion))
        lag = float(rng.uniform(*offset))
        attack = start + lag
        depth = 100 if (i + variant) % 3 == 0 else 200
        # D, G and B strings. Even the widest grip spans only three frets.
        # K/L keep each high string on the beat. Alternate the direction
        # and width of the sweep without overlapping two strokes on one
        # string. Both members of a pair still share identical low notes.
        strokes = (start, second, start + 2.03 * dt)
        if alternating:
            sign = 1 if (i + variant) % 2 == 0 else -1
            speeds = (
                sign * (0.0065 + 0.002 * (i % 5)),
                -sign * (0.012 - 0.002 * (i % 4)),
                sign * 0.008,
            )
        else:
            speeds = (0.011,) * 3
        for j, chord in enumerate(strokes):
            low = p - (12 if j < 2 else 14)
            for k, note in enumerate([low, low + 7, low + 12]):
                if ring_top and k == 2 and j == 1:
                    continue
                onset = chord + (k - 2) * speeds[j]
                duration = (2 * dt if ring_top and k == 2 and j == 0 else dt) - 0.028
                level = -3 - 1.3 * k + j % 2
                if alternating:
                    muted = 0.015 + 0.004 * ((i + j) % 4)
                    if ring_top and k == 2 and j == 0:
                        duration = strokes[2] - onset - 0.02
                    elif j < 2:
                        duration = strokes[j + 1] + (k - 2) * speeds[j + 1] - onset - muted
                    if j == 1:
                        level += (i % 4) - 2.5
                play(
                    "rhythm",
                    note,
                    onset,
                    duration,
                    level,
                    i + j + 1,
                )
        if action == "repick":
            play("lead", p, attack, move - attack - 0.012, gain, i)
            play("lead", p, move, attack + length - move, gain - drop, i + 1)
        elif action == "bend":
            play("lead", p, attack, length, gain, i, move - attack, depth)
        else:
            play("lead", p, attack, length, gain, i)
        ref["targets"].append(
            {"time": attack, "pitch": p, "turn": move, "end": attack + length, "level": gain}
        )
        for j, step in enumerate((3, 5, 7, 3, 2)):
            play("lead", p + step, attack + (2.64 + 0.31 * j) * dt, dt * 0.28, -2, j)
        start += 4.55 * dt
    signal = sum(tracks.values())
    if echo:
        delay = round(RATE * (0.193 if variant else 0.254))
        signal[delay:] += tracks["lead"][:-delay, ::-1] * echo
    # Use the same absolute gain across the three conditions.
    assert abs(signal).max() < 7
    y = np.rint(signal * 4600).astype("<i2")
    ref["pcm_sha256"] = hashlib.sha256(y.tobytes()).hexdigest()
    return y, ref


def build(assets, out, groups):
    load = runpy.run_path(str(Path(__file__).with_name("test-reattacks.py")))["bank"]
    tones = {key: load(assets, key) for key in ("drive", "clean")}
    out.mkdir(parents=True, exist_ok=True)
    for group in groups:
        for profile in PROFILES:
            for action in ("bend", "hold", "repick"):
                y, ref = exercise(tones, group, profile, action)
                name = f"unison-{group}-{profile}-{action}"
                sf.write(out / (name + ".flac"), y, RATE)
                (out / (name + ".json")).write_text(json.dumps(ref), encoding="utf8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("out", type=Path)
    parser.add_argument(
        "--group",
        default="ab",
        choices=[*"abcdef", "ab", "cd", "ef", "cdef", "abcdef"],
    )
    parser.add_argument(
        "--assets",
        type=Path,
        default=Path(__file__).resolve().parents[1] / "src" / "FretStudio.Core" / "Assets",
    )
    args = parser.parse_args()
    build(args.assets, args.out, args.group)
