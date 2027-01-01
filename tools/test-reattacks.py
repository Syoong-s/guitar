"""Paired challenge for soft attacks vs continuous electric-guitar notes.

Use the bundled practice samples only. Timing, the backing guitar and
the volume dip stay fixed. The central note either restarts on the
same fret, continues at reduced volume or simply sustains. This checks
the consequences of treating a regular pattern as proof of an onset.
"""

import argparse
import hashlib
import json
import struct
from collections import defaultdict
from pathlib import Path

import numpy as np
import soundfile as sf

RATE = 22050


def bank(assets, timbre):
    tones = defaultdict(list)
    data = (assets / (timbre + ".bin")).read_bytes()
    pos = 0
    while pos < len(data):
        n, m = struct.unpack_from("<ii", data, pos)
        pos += 8
        x = np.frombuffer(data, dtype="<i2", count=m, offset=pos).astype("f4")
        pos += 2 * m
        tones[n].append(x / np.max(np.abs(x)))
    return tones


def case(assets, timbre, wide, kind):
    """Render and label 12 lines with independent tempi, dynamics and pitches."""
    lead = bank(assets, timbre)
    bed = bank(assets, "clean")
    periods = [
        0.13,
        0.173,
        0.204,
        0.118,
        0.188,
        0.142,
        0.225,
        0.148,
        0.183,
        0.122,
        0.17,
        0.212,
    ]
    pitches = [64, 71, 77, 67, 74, 55, 72, 80, 59, 85, 61, 71]
    output = np.zeros((RATE * 26, 2), dtype="f4")
    ref = {"lead": [], "rhythm": [], "targets": []}

    def play(role, p, t, duration, level, i, dip=None):
        n = round(duration * RATE)
        at = round(t * RATE)
        if role == "lead":
            bank = lead
            side = -0.64 if wide else -0.10
        else:
            bank = bed
            side = 0.39 if wide else 0.08
        x = bank[p][i % 2][:n].copy()
        fade = min(249, n // 5)
        x[-fade:] *= np.linspace(1, 0, fade, dtype="f4")
        if dip:
            where, db = dip
            x *= 1 - (1 - 10 ** (db / 20)) * np.clip(
                (np.arange(n) / RATE - where + 0.006) / 0.012, 0, 1
            )
        output[at : at + n] += (
            x[:, None] * np.sqrt([1 - side, 1 + side]) * 10 ** (level / 20)
        )
        ref[role].append(
            {"pitch": p, "time": round(t, 6), "length": round(duration, 6), "level": level}
        )

    start = 0.39
    for index, (dt, p) in enumerate(zip(periods, pitches, strict=True)):
        quiet = (-10, -14, -18, -22)[index % 4]
        # Use an otherwise identical run in all three conditions.
        for j in range(10):
            if j == 5 and kind != "repick":
                continue
            held = j == 4 and kind != "repick"
            dip = (dt, quiet) if held and kind == "drop" else None
            play(
                "lead",
                p,
                start + j * dt,
                (2 if held else 1) * dt - 0.008,
                quiet if j == 5 else 0,
                index + j,
                dip,
            )
        ref["targets"].append({"time": round(start + 5 * dt, 6), "pitch": p, "level": quiet})
        for j in (0, 3, 6, 8):
            for i, q in enumerate(
                [(40, 48, 55), (45, 52, 59), (48, 55, 64)][index % 3]
            ):
                play(
                    "rhythm",
                    q,
                    start + 0.007 * i + dt * j,
                    dt * 1.76,
                    -6 - 1.5 * i,
                    i + j,
                )
        start += 10 * dt + 0.227
    output = output[: round((start + 0.10) * RATE)]
    output += np.pad(output[:-817] * 0.09, ((817, 0), (0, 0)))
    return np.int16(np.rint(np.tanh(output * 0.9) * 26700)), ref


def build(assets, out):
    out.mkdir(exist_ok=True, parents=True)
    cases = []
    for sound in ("clean", "drive"):
        for pan in (True, False):
            for mode in ("hold", "drop", "repick"):
                name = f"stroke-{sound}-{'wide' if pan else 'near'}-{mode}"
                x, ref = case(assets, sound, pan, mode)
                p = out / (name + ".flac")
                sf.write(p, x, RATE, subtype="PCM_16")
                ref.update(
                    name=name,
                    mode=mode,
                    pcm_sha256=hashlib.sha256(x.astype("<i2").tobytes()).hexdigest(),
                )
                cases.append(ref)
    (out / "cases.json").write_text(
        json.dumps(cases, ensure_ascii=False), encoding="utf-8"
    )


if __name__ == "__main__":
    a = argparse.ArgumentParser(description=__doc__)
    a.add_argument("output", type=Path)
    a.add_argument(
        "--assets",
        type=Path,
        default=Path(__file__).resolve().parents[1] / "src/FretStudio.Core/Assets",
    )
    args = a.parse_args()
    build(args.assets, args.output)
