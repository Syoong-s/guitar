"""Build local, labelled overdub exercises from the third DI take.

Run in a sample work directory. Optionally pass two locally supplied backing
loops (at least 22 s each). No networking or training code is involved.
"""

import argparse
import hashlib
import json
from pathlib import Path

import numpy as np
import scipy.signal as sp
import soundfile as sf

RATE = 44100
SECONDS = 22
N = RATE * SECONDS
# label, lead pan, rhythm pan, relative dB, lead drive, rhythm drive, reflection
PROBES = [
    ("错位扫弦", -0.55, 0.44, 0, 0.82, 0.52, 0.08),
    ("反向声像", 0.65, -0.57, -3, 1.18, 0.42, 0.18),
    ("高音分解", 0.28, -0.72, 1, 1.3, 0.33, 0.12),
    ("低把位主音", -0.42, 0.54, 2, 1.1, 0.46, 0.1),
    ("弱主音", 0.36, -0.48, -10, 0.59, 0.42, 0.18),
    ("弱节奏", -0.31, 0.64, 9, 0.54, 0.34, 0.13),
    ("双失真", 0.5, -0.4, -3, 2.9, 1.61, 0.29),
    ("重叠同音", -0.64, 0.57, -1, 1.31, 0.36, 0.11),
    ("居中双轨", 0.0, 0.0, -1, 0.7, 0.29, 0),
    ("长延迟", -0.29, 0.38, 0, 0.53, 0.57, 0.52),
    ("闷音轮拨", 0.48, -0.25, 0, 0.98, 1.03, 0.1),
    ("单声道分解", 0.0, 0.0, 2, 0.44, 0.59, 0),
]


def rms(x):
    return max(np.mean(x * x) ** 0.5, 1e-7)


def load():
    sounds = {}
    data = json.loads(Path(__file__).with_name("electric-sources.json").read_text())
    for note, name, _, digest in data:
        if not name.endswith("_03.wav"):
            continue
        if hashlib.sha256(Path(name).read_bytes()).hexdigest() != digest:
            raise ValueError(name)
        x, rate = sf.read(name, always_2d=True)
        x = x.mean(1)
        first = max(0, np.argmax(abs(x) > abs(x).max() * 0.082) - 57)
        x = sp.resample_poly(x[first : first + rate * 4], RATE, rate)
        sounds[note] = x / rms(x[: RATE // 6])
    if not sounds:
        raise ValueError("missing _03 DI samples")
    return sounds


def pitch_path(style, t):
    z = np.zeros_like(t)
    if style == "vibrato":
        z = np.minimum(t * 3, 1) * 38 * np.sin(33 * t)
    elif style == "late":
        z = np.interp(t, [0, 0.55, 0.75, 1.14, 1.34], [0, 0, 200, 200, 0])
    elif style == "wide":
        z = np.interp(t, [0, 0.12, 0.32, 0.89, 1.19], [0, 0, 330, 330, 0])
    elif style == "dip":
        z = np.interp(
            t, [0, 0.13, 0.31, 0.56, 0.75, 1.06, 1.28], [0, 0, 200, 200, 76, 245, 0]
        )
    elif style == "release":
        # Release from an already bent sounding pitch. The target is the
        # displacement from that pitch, not an assumed original fret.
        z = np.interp(
            t, [0, 0.23, 0.4, 0.68, 0.86, 1.11, 1.36], [0, 0, -200, -200, 0, 0, -200]
        )
    elif style == "half":
        z = np.interp(
            t,
            [0, 0.06, 0.18, 0.39, 0.52, 0.81, 1.02, 1.29],
            [0, 0, 96, 96, 0, 0, 137, 0],
        )
    elif style == "shake":
        z = np.interp(t, [0, 0.12, 0.34, 1.22, 1.45], [0, 0, 196, 196, 0])
        z += np.clip((t - 0.23) * 4, 0, 1) * 32 * np.sin(35 * t)
    return z


def tone(bank, track, notes, position, pitch, length, style, gain_db, tune):
    start, count = round(position * RATE), round(length * RATE)
    nearest = min(bank, key=lambda k: abs(k - pitch))
    t = np.arange(count) / RATE
    shift = pitch_path(style, t)
    index = np.cumsum(np.exp2((pitch - nearest + (shift + tune) / 100) / 12))
    raw = bank[nearest]
    x = np.interp(index, np.arange(len(raw)), raw, right=0.0)
    x *= np.minimum(1, (length - t) * 42)
    if style == "mute":
        x *= np.exp(-17 * t)
    track[start : start + count] += x * 10 ** (gain_db / 20)
    notes.append(
        {
            "pitch": int(pitch),
            "time": round(position, 5),
            "length": round(length, 5),
            "style": style,
            "level": float(gain_db),
            "curve": np.rint(shift[::441]).astype(int).tolist(),
        }
    )


def channel(x, pan, drive, wet, reverse):
    x = sp.sosfilt(sp.butter(2, 73, btype="highpass", fs=RATE, output="sos"), x)
    x = np.tanh(drive * x)
    x = sp.sosfilt(sp.butter(2, 5400 if reverse else 3850, fs=RATE, output="sos"), x)
    z = x[:, None] * np.sqrt([1 - pan, 1 + pan])
    if wet:
        for j, delay in enumerate([0.017, 0.043, 0.219, 0.438, 0.657]):
            p = round(delay * RATE)
            z[p:, j % 2] += (
                x[:-p] * wet ** max(1, j - 1) * ([0.44, 0.28, 1, 0.78, 0.57][j])
            )
    return z / rms(z)


def exercise(bank, index, blind, backing, root):
    label, pan1, pan2, relative, d1, d2, wet = PROBES[index]
    name = f"duet-{'b' if blind else 'a'}{index + 1:02}"
    folder = root / name
    folder.mkdir(parents=True, exist_ok=True)
    rng = np.random.default_rng(4630118 + index + 6400 * blind)
    if blind:
        pan1, pan2 = -pan1, -pan2
    lead = np.zeros(N)
    rhythm = np.zeros(N)
    left, right = [], []
    actions = ["late", "wide", "dip", "half", "release", "shake", "vibrato", "hold"]
    rng.shuffle(actions)
    for j in range(10):
        t = 0.51 + j * 2
        base = int(rng.integers(44, 54))
        if index == 3:
            base += 4
        chord = [base, base + 7, base + 12, base + int(rng.choice([15, 16, 17]))]
        if index == 3:
            chord = [0, 5, 9, 12]
            chord = [base + 12 + sec for sec in chord]
        pulse = 0.25 if index in (2, 10, 11) else 0.5
        for stroke in range(round(2 / pulse)):
            start = t + pulse * stroke
            if index in (2, 11):
                play = [chord[[0, 1, 3, 2, 1, 2, 3, 1][stroke]]]
                ring = [0.82, 0.63, 0.68, 0.42, 0.63, 0.64, 0.38, 0.22][stroke]
            elif index == 10:
                play = [chord[0]] if stroke % 4 else chord[:2]
                ring = 0.17
            else:
                play = chord[: 4 if stroke % 2 == 0 else 3]
                if index == 6:
                    play = play[:3]
                if index in (0, 4):
                    start += 0.081
                if stroke % 2:
                    play = play[::-1]
                ring = 0.335 if stroke % 2 else 0.44
            for l, k in enumerate(play):
                db = -13 if (stroke + 2 * j + l) % 9 == 4 else -1.7 * l
                tone(
                    bank,
                    rhythm,
                    right,
                    start + 0.008 * l,
                    k,
                    ring,
                    "mute" if index == 10 else "chord",
                    db,
                    4 if blind else -2,
                )
        main = int(rng.integers(62, 81))
        if index == 3:
            main = int(rng.integers(48, 61))
        if index == 7:
            main = chord[-1]
        if j < 8:
            style = actions[j]
            tone(bank, lead, left, t, main, 1.54, style, 0, -4 if blind else 1)
            tone(bank, lead, left, t + 1.625, main - 3, 0.144, "soft", -13, -3)
            tone(bank, lead, left, t + 1.805, main + 2, 0.147, "pick", -1, 2)
        else:
            k = main
            for pos in range(12):
                if j == 8 and pos % 2 == 1:
                    k = main + int(rng.integers(-5, 6))
                v = -15 if pos % 4 == 2 else -2
                tone(
                    bank,
                    lead,
                    left,
                    t + 0.15625 * pos,
                    k,
                    0.148,
                    "soft" if v == -15 else "pick",
                    v,
                    0,
                )
    a = channel(lead, pan1, d1, wet, False) * 10 ** (relative / 40)
    b = channel(rhythm, pan2, d2, wet, True) * 10 ** (-relative / 40)
    z = a + b
    if backing is not None:
        bed, rate = sf.read(backing, always_2d=True)
        if rate != RATE:
            bed = sp.resample_poly(bed, RATE, rate, axis=0)
        if len(bed) < len(z):
            raise ValueError("22 s backing required")
        bed = bed[: len(z), :2]
        z = z + bed / rms(bed) * rms(z) * 0.86
    scale = 0.91 / max(np.max(abs(x)) for x in (a, b, z))
    sf.write(folder / "mix.wav", z * scale, RATE, subtype="PCM_16")
    for part, x in [("lead", a), ("rhythm", b)]:
        sf.write(folder / (part + ".flac"), x * scale, RATE, subtype="PCM_16")
    meta = {
        "name": name,
        "group": "blind" if blind else "development",
        "title": label,
        "relative": relative,
        "pan": [pan1, pan2],
        "backing": backing.name if backing else None,
        "sha256": hashlib.sha256((folder / "mix.wav").read_bytes()).hexdigest(),
    }
    (folder / "truth.json").write_text(
        json.dumps(dict(**meta, lead=left, rhythm=right), ensure_ascii=False),
        encoding="utf8",
    )
    return meta


SCENES = [
    "真八度双音",
    "单弦失真泛音",
    "错开独奏和扫弦",
    "带延迟的单把分解",
    "左侧主音",
    "右侧主音",
    "居中同位",
    "双重节奏铺底",
    "大动态弱主音",
    "大动态弱伴奏",
    "上下声区交叉",
    "三轨叠录",
]


def scene(bank, index, backing, root):
    """Control for false role splits and leakage when a part rests."""
    name = f"scene-{index:02}"
    dest = root / name
    dest.mkdir(parents=True, exist_ok=True)
    rng = np.random.default_rng(2930114 + index)
    a, b = np.zeros(N), np.zeros(N)
    lead, rhythm = [], []
    solo = index < 4
    rng_gain = lambda: float(rng.uniform(-4, 0))
    for j in range(10):
        t = 0.38 + 2.06 * j
        k = int(rng.integers(40, 56))
        if index == 10:
            k += 10
        if index in (0, 1):
            for h in range(5):
                mid = int(rng.integers(40, 69))
                tone(bank, b, rhythm, t + 0.397 * h, mid, 0.35, "hold", rng_gain(), -4)
                if index == 0:
                    tone(
                        bank,
                        b,
                        rhythm,
                        t + 0.397 * h + 0.006,
                        mid + 12,
                        0.34,
                        "hold",
                        rng_gain(),
                        5,
                    )
            continue
        if index == 2 and j % 2 or not solo and j >= 3:
            start = int(rng.integers(57, 80) if index != 10 else rng.integers(46, 59))
            run = ["vibrato", "dip", "release", "wide", "shake", "late"]
            if j % 3 == 1:
                for z in range(12):
                    p = start + int(rng.integers(-3, 4))
                    tone(bank, a, lead, t + 0.163 * z, p, 0.131, "pick", rng_gain(), -1)
            else:
                tone(bank, a, lead, t + 0.03, start, 1.57, run[j % len(run)], 0.0, -4)
                tone(bank, a, lead, t + 1.65, start - 3, 0.25, "soft", -12, 4)
        if index == 2 and j % 2 or not solo and 3 <= j < 5:
            continue
        chord = [k, k + 7, k + 12, k + int(rng.choice([15, 16]))]
        if index in (2, 7, 9, 11):
            for i in range(4):
                for s, m in enumerate(chord):
                    tone(
                        bank,
                        b,
                        rhythm,
                        t + 0.488 * i + 0.007 * s,
                        m,
                        0.341,
                        "chord",
                        rng_gain(),
                        -4,
                    )
        else:
            for i, s in enumerate([0, 2, 1, 3, 0, 2, 3, 1]):
                tone(
                    bank,
                    b,
                    rhythm,
                    t + 0.246 * i,
                    chord[s],
                    0.621 if i < 6 else 0.24,
                    "chord",
                    rng_gain(),
                    3,
                )
    pan = [0.0, 0.0, 0.04, 0.32, -0.38, 0.48, 0, 0.22, -0.47, -0.42, 0.53, -0.44][index]
    left = channel(a, pan, 0.87, 0.07 if solo else 0.18, False)
    right = channel(
        b,
        pan if solo else -0.84 * pan,
        2.7 if index == 1 else 0.48,
        0.58 if index == 3 else 0.073,
        True,
    )
    # A third performance doubles the same rhythm figure, on a different
    # amp and with independent detune, dynamics, strum spread and placement.
    if index in (7, 11):
        c = np.zeros(N)
        for event in rhythm:
            tone(
                bank,
                c,
                [],
                event["time"] + rng.uniform(0.002, 0.021),
                event["pitch"],
                event["length"] * 0.91,
                event["style"],
                rng_gain(),
                rng.uniform(4, 11),
            )
        right += channel(c, 0.7 if index == 7 else -0.73, 1.54, 0.11, False) * 0.72
        right /= rms(right)
    if index == 8:
        left *= 0.264
    if index == 9:
        right *= 0.255
    total = left + right
    if backing:
        bed, rate = sf.read(backing, always_2d=True)
        if rate != RATE:
            bed = sp.resample_poly(bed, RATE, rate, axis=0)
        total += bed[:N, :2] / rms(bed[:N, :2]) * rms(total) * 0.73
    scale = 0.9 / max(np.max(abs(x)) for x in (left, right, total))
    for path, wav in [("mix.wav", total), ("lead.flac", left), ("rhythm.flac", right)]:
        sf.write(dest / path, wav * scale, RATE, subtype="PCM_16")
    meta = {
        "name": name,
        "title": SCENES[index],
        "group": "sections",
        "expectPair": not solo,
        "sha256": hashlib.sha256((dest / "mix.wav").read_bytes()).hexdigest(),
    }
    (dest / "truth.json").write_text(
        json.dumps(dict(**meta, lead=lead, rhythm=rhythm), ensure_ascii=False),
        encoding="utf8",
    )
    return meta


def main():
    p = argparse.ArgumentParser()
    p.add_argument("dest", type=Path)
    p.add_argument("--backing", nargs=2, type=Path)
    p.add_argument(
        "--scenes",
        action="store_true",
        help="Build the activity and octave controls only",
    )
    options = p.parse_args()
    bank = load()
    recipes = []
    if options.scenes:
        for i in range(len(SCENES)):
            bed = options.backing[i % 2] if options.backing else None
            recipes.append(scene(bank, i, bed, options.dest))
    for blind in () if options.scenes else (False, True):
        for k in range(len(PROBES)):
            bed = options.backing[(k + blind) % 2] if options.backing else None
            recipes.append(exercise(bank, k, blind, bed, options.dest))
    (options.dest / "sets.json").write_text(
        json.dumps(recipes, ensure_ascii=False, indent=2), encoding="utf8"
    )


if __name__ == "__main__":
    main()
