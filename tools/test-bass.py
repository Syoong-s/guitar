"""Compare the same electric guitar chords with a soft sustained bass
string, a short muted bass attack, or no bass note. No recordings needed.
"""

import argparse
import hashlib
import json
import runpy
from pathlib import Path

import numpy as np
import soundfile as sf

rate = 22050
bank = runpy.run_path(str(Path(__file__).with_name("test-reattacks.py")))["bank"]


def generate(tones, variant, colors, style):
    varied = variant >= 2
    rng = np.random.default_rng(20486 + variant * 14049)
    out = np.zeros((28 * rate, 2))
    strings = "drive" if colors == "drive" else "clean"
    tone = tones[strings]
    notes = []
    targets = []

    def play(p, t, duration, amplitude, pan, index, early=0):
        take = min(tone, key=lambda q: abs(p - q))
        x = tone[take][index % 2]
        pos = np.arange(round(duration * rate)) * 2 ** ((p - take + tuning) / 12)
        assert pos[-1] < len(x) - 1
        y = np.interp(pos, np.arange(len(x)), x)
        y[-224:] *= np.linspace(1, 0, 224)
        if early:
            y *= 1 - early * np.exp(-np.arange(len(y)) / (rate * 0.105))
        a = round(t * rate)
        out[a : a + len(y)] += (
            y[:, None] * np.sqrt([1 - pan, 1 + pan]) * 10 ** (amplitude / 20)
        )
        notes.append({"pitch": p, "time": round(t, 6), "length": duration})

    time = 0.42
    for j, root in enumerate(rng.permutation(np.arange(40, 52))):
        low = int(root)
        sustain = float(rng.uniform(1.44, 1.92))
        level = [-4, -9, -14, -18][(j + variant) % 4]
        if colors == "wide":
            lower, upper = 0.48, -0.45
        else:
            lower, upper = 0.12, 0.02
        tuning = 0
        gap = 0.008
        short = 0.18
        soften = 0.8
        offsets = (0, 7, 12, 19)
        if varied:
            # Use the same draws for all three recordings, even on the
            # muted string. The upper voices must be sample identical.
            tuning = float(rng.uniform(-0.12, 0.12))
            level = float(rng.uniform(-20, -4))
            gap = float(rng.uniform(0.003, 0.012))
            short = float(rng.uniform(0.105, 0.31))
            soften = float(rng.uniform(0.2, 0.95))
            if j % 3:
                offsets = (0, 7, 12, 15 + j % 2, 19)
            if j % 4 in (1, 2):
                offsets = tuple(reversed(offsets))
            if variant == 3:
                lower, upper = -lower, -upper

        # Move a chord along the neck. Switch which
        # string is muted. The other strings stay identical in each trio.
        target = low if j % 2 == 0 else low + 7
        for k, offset in enumerate(offsets):
            n = low + offset
            start = time + k * gap
            if n == target:
                targets.append({"time": start, "pitch": n, "length": sustain, "level": level})
                if style != "absent":
                    play(
                        n,
                        start,
                        sustain if style == "hold" else short,
                        level,
                        lower,
                        j + k,
                        soften,
                    )
            else:
                play(n, start, sustain, -3 + k % 3, upper, j + k)
        # Short answer after the chord has been damped.
        play(low + 17, time + sustain + 0.07, 0.18, -3, upper, j)
        play(low + 19, time + sustain + 0.29, 0.13, -4, upper, j + 1)
        time += sustain + 0.53
    out = out[: round(time * rate)]
    delay = 1589 if varied else 1183
    out[delay:] += out[:-delay, ::-1] * (0.13 if varied else 0.08)
    if varied:
        out += rng.normal(0, 0.0013, out.shape)
    y = np.rint(out * 5500).astype("<i2")
    assert np.abs(out).max() * 5500 < 32767
    return y, {"notes": notes, "targets": targets, "style": style}


def render(assets, path, varied=False):
    tones = {k: bank(assets, k) for k in ("drive", "clean")}
    path.mkdir(parents=True, exist_ok=True)
    for j in (2, 3) if varied else (0, 1):
        label = "abcd"[j]
        for color in ("clean", "wide", "drive"):
            for mode in ("absent", "hold", "short"):
                name = f"bass-{label}-{color}-{mode}"
                x, ref = generate(tones, j, color, mode)
                ref["name"] = name
                ref["pcm_sha256"] = hashlib.sha256(x.tobytes()).hexdigest()
                sf.write(path / (name + ".flac"), x, rate, subtype="PCM_16")
                (path / (name + ".json")).write_text(json.dumps(ref), encoding="utf8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument(
        "--assets",
        type=Path,
        default=Path(__file__).resolve().parents[1] / "src/FretStudio.Core/Assets",
    )
    parser.add_argument(
        "--varied",
        action="store_true",
        help="Use different chords, tuning, strum directions, timing and background noise.",
    )
    args = parser.parse_args()
    render(args.assets, args.output, args.varied)
