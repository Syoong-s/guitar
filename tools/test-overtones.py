"""Held electric guitar notes vs a new pluck an octave, a twelfth or two octaves up.

Keep the lower take, harmonic emphasis and accompaniment identical. Only
the independent top note changes. Include high frets and quiet attacks.
"""

import argparse
import hashlib
import json
import runpy
from pathlib import Path

import numpy as np
import soundfile as sf
from scipy import signal

RATE = 22050


def exercise(tones, seed, voice, wide, picked):
    rng = np.random.default_rng(seed)
    output = np.zeros((RATE * 24, 2), dtype=np.float64)
    ref = {"lead": [], "rhythm": [], "targets": [], "picked": picked}
    pan = (-0.52, 0.50) if wide else (0.11, -0.09)
    detune = float(rng.uniform(-0.036, 0.033))

    def play(lead, pitch, start, duration, db, take, emphasis=None):
        bank = tones[voice if lead else "clean"]
        sample = min(bank, key=lambda k: abs(k - pitch))
        x = bank[sample][take % 2]
        t = np.arange(round(RATE * duration)) / RATE
        speed = 2 ** ((pitch - sample + (detune if lead else -detune)) / 12)
        cursor = t * RATE * speed
        assert cursor[-1] < len(x) - 1
        audio = np.interp(cursor, np.arange(len(x)), x)
        if emphasis is not None:
            target, gain = emphasis
            # Boost the lower note's own partial with a fixed filter.
            # The held note receives no automation at the test time.
            hz = 440 * 2 ** ((target + detune - 69) / 12)
            b, a = signal.iirpeak(hz, 25, fs=RATE)
            audio += (10 ** (gain / 20) - 1) * signal.lfilter(b, a, audio)
            audio /= max(1.0, float(np.max(np.abs(audio))))
        audio[-195:] *= np.linspace(1, 0, 195)
        offset = round(RATE * start)
        side = pan[0 if lead else 1]
        output[offset : offset + len(audio)] += (
            audio[:, None] * 10 ** (db / 20) * np.sqrt([1 - side, 1 + side])
        )
        ref["lead" if lead else "rhythm"].append(
            {"pitch": pitch, "time": round(start, 6), "length": round(duration, 6), "level": db}
        )

    # Same-fret pairs on strings 6 and 1 are possible through fret 24.
    # For the twelfth use strings 5 and 1. Octaves fit strings 4 and 2.
    cases = [
        (p, delta, db)
        for delta in (12, 19, 24)
        for p, db in zip((61, 59, 64, 62), (-9, -3, -6, -13), strict=True)
    ]
    start = 0.4
    for i, ident in enumerate(rng.permutation(len(cases))):
        p, delta, level = cases[int(ident)]
        high = p + delta
        turn = start + float(rng.uniform(0.32, 0.54))
        gain = (4, 9, 13, 16)[(i + seed) % 4]
        play(True, p, start, 1.12, 0, i, (high, gain))
        if picked:
            play(True, high, turn, start + 1.06 - turn, level, i + 1)
        ref["targets"].append(
            {
                "pitch": high,
                "root": p,
                "attack": round(start, 6),
                "turn": round(turn, 6),
                "emphasis": gain,
                "level": level,
            }
        )
        for j, at in enumerate([start - 0.025, turn + 0.009, start + 1.08]):
            for k, pitch in enumerate([(43, 50, 55), (45, 52, 57), (40, 47, 52)][i % 3]):
                play(False, pitch, at + 0.009 * k, (0.29, 0.45, 0.54)[j], -5 - k, i + j)
        for j in range(4):
            play(True, p + (7, 10, 9, 4)[j], start + 1.19 + j * 0.148, 0.137, -2, j)
        start += 1.94

    assert np.max(np.abs(output)) < 6.5
    pcm = np.rint(output * 5000).astype("<i2")
    ref["pcm_sha256"] = hashlib.sha256(pcm.tobytes()).hexdigest()
    return pcm, ref


def build(assets, out):
    script = Path(__file__).resolve().with_name("test-reattacks.py")
    bank = runpy.run_path(str(script))["bank"]
    tones = {k: bank(assets, k) for k in ("drive", "clean")}
    out.mkdir(parents=True, exist_ok=True)
    for seed in (71093, 542116, 913352):
        for voice in ("clean", "drive"):
            for wide in (True, False):
                for picked in (True, False):
                    audio, ref = exercise(tones, seed, voice, wide, picked)
                    layout = "wide" if wide else "close"
                    action = "strike" if picked else "ring"
                    name = f"partials-{seed}-{voice}-{layout}-{action}"
                    sf.write(out / (name + ".flac"), audio, RATE)
                    (out / (name + ".json")).write_text(json.dumps(ref), encoding="utf8")


if __name__ == "__main__":
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument("out", type=Path)
    args.add_argument(
        "--assets",
        type=Path,
        default=Path(__file__).resolve().parents[1] / "src" / "FretStudio.Core" / "Assets",
    )
    parsed = args.parse_args()
    build(parsed.assets, parsed.out)
