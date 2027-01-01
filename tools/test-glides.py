"""Short descents, fast ascending slides, re-picked steps, holds and bends.

Generate controlled electric-guitar technique exercises using the client's
existing sample packs. Every take has a time-aligned contour in cents.
"""

import argparse
import hashlib
import json
import runpy
from pathlib import Path

import numpy as np
import soundfile as sf

RATE = 22050


def exercise(bank, group, texture, gesture):
    rng = np.random.default_rng(54072 if group == "a" else 3850)
    lead = np.zeros((32 * RATE, 2))
    backing = np.zeros_like(lead)
    notes = []
    targets = []

    def play(track, color, t, p, d, gain, pan, path, i):
        tone = bank[color]
        fret = min(tone, key=lambda q: abs(q - p))
        x = tone[fret][i % 2]
        samples = np.arange(round(RATE * d)) / RATE
        offset = np.interp(samples, np.arange(len(path)) / 100, path)
        source = np.cumsum(2 ** ((p + offset / 100 - fret) / 12))
        assert source[-1] < len(x)
        y = np.interp(source, np.arange(len(x)), x)
        y[-160:] *= np.linspace(1, 0, 160)
        start = round(t * RATE)
        track[start : start + len(y)] += (
            y[:, None] * 10 ** (gain / 20) * np.sqrt([1 - pan, 1 + pan])
        )
        notes.append({"time": t, "pitch": p, "length": d, "lead": track is lead})

    t = 0.52
    color = "clean" if texture == "clean" else "drive"
    rising = gesture in ("rise", "leap", "landing")
    pitches = np.arange(50, 74, 2) if rising else np.arange(55, 79, 2)
    for i, key in enumerate(rng.permutation(pitches)):
        p = int(key)
        pan = (-0.37 if group == "a" else 0.41) if texture == "pair" else 0.0
        if texture == "pair":
            low = p - 19 if p >= 60 else max(40, p - 12)
            for k, pitch in enumerate((low, low + 7, low + 12)):
                play(backing, "clean", t - 0.16 + k * 0.01, pitch, 1.72, -9, -pan, [0], i + k)
        depth = (2, 3, 2, 1)[i % 4]
        duration = round(float(rng.uniform(0.86, 1.38)), 2)
        move = round(float(rng.uniform(0.075, 0.165)), 2)
        rest = round(float(rng.uniform(0.05, 0.11)), 2)
        end = duration - rest
        start = end - move
        if rising:
            depth = (5, 8, 7, 9, 6, 10)[i % 6]
            start = round(float(rng.uniform(0.055, 0.135)), 2)
            move = round(float(rng.uniform(0.10, 0.245)), 2)
            end = start + move
            rest = round(float(rng.uniform(0.21, 0.52)), 2)
            duration = end + rest
        speed = float(rng.uniform(4.2, 6.5))
        level = float(rng.uniform(6, 19))
        dt = np.arange(round(100 * duration) + 1) / 100
        path = level * np.sin(2 * np.pi * speed * dt)
        if gesture == "slide":
            x = np.clip((dt - start) / move, 0, 1)
            path -= 100 * depth * (0.5 - 0.5 * np.cos(np.pi * x))
        elif gesture in ("rise", "landing"):
            x = np.clip((dt - start) / move, 0, 1)
            path += 100 * depth * (0.5 - 0.5 * np.cos(np.pi * x))
        elif gesture == "leap":
            start = end - 0.055
            path = path[: round(start * 100) + 1]
        elif gesture == "bend":
            start = round(duration * 0.18, 2)
            rise = np.clip((dt - start) / move, 0, 1)
            fall = np.clip((end - dt) / move, 0, 1)
            path += (100 * depth + 9) * np.minimum(rise, fall)
        elif gesture == "picked":
            path = path[: round(start * 100) + 1]
        path = list(map(int, np.rint(path)))
        length = start if gesture in ("picked", "leap") else duration
        play(lead, color, t, p, length, -2, pan, path, i)
        targets.append(
            {
                "time": t,
                "pitch": p,
                "length": length,
                "depth": depth,
                "start": start,
                "end": end,
                "path": path,
            }
        )
        if gesture == "picked":
            play(lead, color, t + end, p - depth, rest + 0.31, -3, pan, [0], i + 1)
        elif gesture == "leap":
            play(lead, color, t + end, p + depth, rest + 0.1, -3, pan, [0], i + 1)
        elif gesture == "landing":
            play(lead, color, t + duration, p + depth, 0.28, -3, pan, [0], i + 1)
        # Leave space before the next independent pick.
        play(lead, color, t + duration + 0.39, p + 2, 0.17, -3, pan, [0], i)
        play(lead, color, t + duration + 0.62, p - 2, 0.20, -4, pan, [0], i + 1)
        t += duration + 1.02

    total = lead + backing
    if texture != "clean":
        pre = round((0.219 if group == "a" else 0.16) * RATE)
        total[pre:] += 0.195 * lead[:-pre, ::-1]
    total = total[: round(t * RATE)]
    assert abs(total).max() < 6.3
    pcm = np.rint(total * 5100).astype("<i2")
    return pcm, {
        "targets": targets,
        "gesture": gesture,
        "texture": texture,
        "notes": notes,
        "pcm_sha256": hashlib.sha256(pcm.tobytes()).hexdigest(),
    }


def generate(assets, dest, groups):
    load = runpy.run_path(str(Path(__file__).with_name("test-reattacks.py")))["bank"]
    bank = {k: load(assets, k) for k in ("clean", "drive")}
    dest.mkdir(parents=True, exist_ok=True)
    for group in groups:
        for texture in ("clean", "echo", "pair"):
            for gesture in ("slide", "picked", "bend", "hold", "rise", "leap", "landing"):
                name = f"glide-{group}-{texture}-{gesture}"
                y, truth = exercise(bank, group, texture, gesture)
                truth["name"] = name
                sf.write(dest / (name + ".flac"), y, RATE)
                (dest / (name + ".json")).write_text(json.dumps(truth), encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dest", type=Path)
    parser.add_argument("--group", default="ab", choices=["a", "b", "ab"])
    parser.add_argument(
        "--assets",
        type=Path,
        default=Path(__file__).resolve().parents[1] / "src" / "FretStudio.Core" / "Assets",
    )
    args = parser.parse_args()
    generate(args.assets, args.dest, args.group)
