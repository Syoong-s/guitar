"""Prepare electric exercise recordings from Guitar-TECHS (CC BY 4.0).

H. E. Pedroza Villalobos, T. Taheri, W. Abreu, R. Corey, I. R. Roman (2025).
https://doi.org/10.5281/zenodo.14963133
Only isolated strings and exercises by P1/P2. Never use P3 music.
"""

import argparse
import hashlib
import io
from pathlib import Path
from zipfile import ZipFile

import mido
import numpy as np
import scipy.io.wavfile as wav
import scipy.signal as sp
from signals import sr

FILES = {
    "P2_scales.zip": "d5efc7134764bd8124a712fd301d020d143a6e589eb8e1f2e0ddcbf94524ff17",
    "P1_scales.zip": "79d7e9d148820867a9095697c9521e40a4b11c198384edfce1951de7219b3509",
    "P2_chords.zip": "9d4a46261cc840d6a66412ad0ebffcfba1fbce579bec0205127190b7bd7a4bce",
    "P1_singlenotes.zip": "130592ae5555476ea8e4070c0f3421794ef8b5e252dfa780745d07eedd0eb4a4",
    "P1_chords.zip": "de4aa76ef4b86ce981496161b741dc39bd22dec5250da351e5e68a44da249326",
    "P2_singlenotes.zip": "d6b54e40d22113d6c0a663165cb2af63735897a35bb45fc6d0ed49c944b548d9",
}
ROOT = Path("electric")
OPEN = (40, 45, 50, 55, 59, 64)


def midi(data):
    clock = 0
    pending = {}
    notes = []
    for m in mido.MidiFile(file=io.BytesIO(data)):
        clock += m.time
        if m.type not in ("note_on", "note_off") or m.channel > 5:
            continue
        key = (m.channel, m.note)
        if key in pending:
            notes[pending.pop(key)][1] = clock
        if m.type == "note_on" and m.velocity:
            pending[key] = len(notes)
            notes.append([clock, clock + 0.14, m.note, 5 - m.channel])
    return np.asarray(notes, dtype="f4").reshape(-1, 4)


def decode(data, rate=sr):
    hz, x = wav.read(io.BytesIO(data))
    if x.ndim == 2:
        x = x[:, 0]
    if x.dtype.kind == "i":
        x = x.astype("f4") / (np.iinfo(x.dtype).max + 1.0)
    x = sp.resample_poly(x.astype("f4"), rate, hz)
    return sp.sosfilt(sp.butter(2, 54, "highpass", fs=rate, output="sos"), x).astype(
        "f4"
    )


def tune(x, pitch):
    # Estimate the fundamental from several upper partials. A distorted
    # amp often has very little energy on the fundamental.
    base = 440 * 2 ** ((pitch - 69) / 12.0)
    harmonics = np.arange(1, 9)
    cents = np.arange(-55, 56)
    grid = base * 2 ** (cents[:, None] / 1200) * harmonics
    a = x[1190:13190]
    v = np.abs(np.fft.rfft(a * np.hanning(len(a)), 32768))
    y = np.interp(grid, np.fft.rfftfreq(32768, 1 / sr), v)
    quality = y.sum(1) / v.max().clip(1e-6)
    return cents[quality.argmax()], quality.max()


def bank(archive, paths, notes, dest):
    for kind, source in paths.items():
        track = decode(archive.read(source))
        waves = {}
        for begin, stop, pitch, s in notes:
            p, k = int(pitch), int(s)
            # P1's single-note file uses a single MIDI channel. Both
            # musicians traverse frets 0..22 on each string every four
            # seconds. Require an exact pitch match with the exercise.
            slot = round(float(begin) / 4)
            key, fret = divmod(slot, 23)
            if not 0 <= key < 6 or p != OPEN[key] + fret:
                continue
            if dest.startswith("P1"):
                k = key
            if k != key:
                continue
            if not 0 <= p - OPEN[k] <= 24 or stop - begin < 0.8:
                continue
            i = max(0, int((begin - 0.11) * sr))
            amp = np.abs(track[i : i + sr // 4]).reshape(-1, 32).max(1)
            j = np.argmax(amp > 0.15 * amp.max())
            start = i + max(0, j - 1) * 32
            x = track[start : start + 3 * sr]
            if len(x) < 3 * sr or x[:1600].std() < 1e-6:
                continue
            shift, quality = tune(x, p)
            if quality < 0.68:
                continue
            z = np.arange(int(2.9 * sr)) * 2 ** (-shift / 1200)
            x = np.interp(z, np.arange(len(x)), x).astype("f4")
            waves[f"{k}_{p}"] = x / (x[:1600].std() + 1e-7)
        if len(waves) < 105:
            raise ValueError((kind, len(waves)))
        print(dest, kind, len(waves), flush=True)
        np.savez(ROOT / f"{dest}-{kind}.npz", **waves)


def exercises(archive, names, stem):
    from players import RATE

    folder = ROOT / stem
    folder.mkdir(exist_ok=True)
    takes = events = 0
    for p in sorted(names):
        if not p.lower().endswith(".mid"):
            continue
        name = Path(p).stem[5:]
        rows = midi(archive.read(p))
        threshold = 0.17 if "chords" in stem else 0.064
        rows = rows[rows[:, 1] - rows[:, 0] >= threshold]
        pitch = rows[:, 2]
        fret = pitch - np.array(OPEN)[rows[:, 3].astype(int)]
        rows = rows[(fret >= 0) & (fret <= 24)]
        if len(rows) < 5:
            continue
        if np.unique(rows[:, 3]).size < 2:
            continue
        for source in ("micamp", "directinput"):
            s = f"{stem}/audio/{source}/{source}_{name}.wav"
            if s not in names:
                continue
            dest = folder / (source + "_" + name + ".npy")
            if not dest.exists():
                wave = decode(archive.read(s), RATE)
                if rows[-1, 1] > len(wave) / RATE + 0.4:
                    continue
                np.save(dest, wave)
            np.save(dest.with_suffix(".labels.npy"), rows)
            takes += 1
            events += len(rows)
    print(
        stem,
        takes,
        "takes",
        events,
        "annotations, including paired signals",
        flush=True,
    )
    if not takes:
        raise ValueError(stem)


def build(files):
    ROOT.mkdir(exist_ok=True)
    for file in files:
        with open(file, "rb") as f:
            if hashlib.file_digest(f, "sha256").hexdigest() != FILES[file]:
                raise ValueError(file)
        stem = Path(file).stem
        with ZipFile(file) as z:
            names = [p for p in z.namelist() if p.startswith(stem + "/")]
            if "singlenotes" in stem:
                label = next(p for p in names if p.lower().endswith(".mid"))
                tracks = {
                    p.split("/")[2]: p
                    for p in names
                    if p.endswith(".wav")
                    and p.split("/")[2] in ("directinput", "micamp")
                }
                bank(z, tracks, midi(z.read(label)), stem)
            else:
                exercises(z, names, stem)


class Strings:
    def __init__(self, group=None):
        self.voices = []
        for path in sorted(ROOT.glob("P[12]_singlenotes-*.npz")):
            if group and not path.name.startswith(group):
                continue
            with np.load(path) as data:
                self.voices.append(
                    {tuple(map(int, k.split("_"))): data[k] for k in data.files}
                )
        if not self.voices:
            raise ValueError("Run electric.py first")

    def instrument(self, rng):
        return self.voices[rng.integers(len(self.voices))], int(
            rng.choice([0, 2, 3, 4, 5, 5, 7, 8, 9, 10, 12, 13, 15, 17, 19, 21])
        )

    def choose(self, instrument, pitch, rng):
        bank, position = instrument
        candidates = [k for k in range(6) if (k, pitch) in bank]
        if not candidates:
            return None, None
        s = min(
            candidates,
            key=lambda k: abs(pitch - OPEN[k] - position + rng.uniform(-2.2, 2.2)),
        )
        return bank[s, pitch], s


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("files", nargs="*", default=list(FILES))
    build(parser.parse_args().files)
