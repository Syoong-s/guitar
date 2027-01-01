"""Optional performance adaptation from GuitarSet 1.1.0, CC BY 4.0.

Q. Xi, R. M. Bittner, J. Pauwels, X. Ye, J. P. Bello (ISMIR 2018).
https://doi.org/10.5281/zenodo.3371780
Pickup mix only. The sixth musician is excluded before building the cache.
"""

import argparse
import hashlib
import io
import json
from pathlib import Path
from zipfile import ZipFile

import numpy as np
import scipy.io.wavfile as wav
import scipy.signal as sp
from signals import N, T, hop, norm, sr

FILES = {
    "annotation.zip": "8daa02e6417ccca1685feb44b135e95928ad7037e5032ecb326b5791856fda99",
    "audio_mono-pickup_mix.zip": "8cd6af47282b15e51d82fc9657adb3d585defb55ebc473958c145ccec3907336",
}
ROOT = Path("players")
RATE = 24000
FINE = 200


def annotation(data, seconds):
    curves = np.full((6, int(np.ceil(seconds * FINE)) + 2), np.nan, np.float32)
    notes = []
    for fields in data["annotations"]:
        if fields["namespace"] != "pitch_contour":
            continue
        s = int(fields["annotation_metadata"]["data_source"])
        f = fields["data"]
        frequency = np.array([sample["frequency"] for sample in f["value"]])
        times = np.array(f["time"])
        good = frequency > 35
        if not good.any():
            continue
        pos = np.arange(curves.shape[1]) / FINE
        curves[s] = np.interp(
            pos, times[good], 69 + 12 * np.log2(frequency[good] / 440)
        )
    for fields in data["annotations"]:
        if fields["namespace"] != "note_midi":
            continue
        s = int(fields["annotation_metadata"]["data_source"])
        for n in fields["data"]:
            if n["duration"] < 0.022:
                continue
            start, end = n["time"], n["time"] + n["duration"]
            pitch = n["value"]
            notes.append([start, end, pitch, s])
    return np.array(sorted(notes), dtype="f4"), curves


def build(labels_only):
    ROOT.mkdir(exist_ok=True)
    for file, digest in FILES.items():
        if labels_only and file != "annotation.zip":
            continue
        with open(file, "rb") as handle:
            if hashlib.file_digest(handle, "sha256").hexdigest() != digest:
                raise ValueError(file)
    with ZipFile("annotation.zip") as z:
        for name in sorted(z.namelist()):
            if not name.endswith(".jams") or name.startswith("05_"):
                continue
            key = Path(name).stem
            path = ROOT / (key + ".npz")
            if path.exists():
                continue
            data = json.loads(z.read(name))
            notes, pitch = annotation(data, data["file_metadata"]["duration"])
            np.savez(path, notes=notes, pitch=pitch)
    if labels_only:
        return
    with ZipFile("audio_mono-pickup_mix.zip") as z:
        for name in sorted(z.namelist()):
            if not name.endswith("_mix.wav") or name.startswith("05_"):
                continue
            key = name[:-8]
            assert (ROOT / (key + ".npz")).exists()
            rate, x = wav.read(io.BytesIO(z.read(name)))
            assert rate == 44100 and x.ndim == 1
            audio = sp.resample_poly(x.astype("f4") / 32768, 80, 147)
            np.save(ROOT / (key + ".npy"), audio)
    if len(list(ROOT.glob("*.npy"))) != 300:
        raise ValueError("incomplete GuitarSet pickup cache")


class Players:
    def __init__(self, electric=False):
        self.audio = []
        self.exercises = []
        for f in sorted(ROOT.glob("*.npy")):
            if f.name.startswith("05_"):
                continue
            with np.load(f.with_suffix(".npz")) as data:
                self.audio.append(
                    (np.load(f, mmap_mode="r"), data["notes"], data["pitch"])
                )
        if len(self.audio) != 300:
            raise ValueError("run players.py first")
        if electric:
            for style in ("scales", "chords"):
                takes = []
                for f in sorted(
                    Path("electric").glob("P[12]_" + style + "/*.labels.npy")
                ):
                    audio = f.with_name(f.name.replace(".labels.npy", ".npy"))
                    takes.append((np.load(audio, mmap_mode="r"), np.load(f), None))
                if len(takes) < 24:
                    raise ValueError("run electric.py first")
                self.exercises.append(takes)
        self.positions = np.arange(245, dtype="f4")
        self.time = np.arange(N, dtype="f4")
        self.beats = np.arange(T, dtype="f4")
        self.ax = np.arange(N // 2 + 1, dtype="f4") * (sr / N)

    def render(self, rng, strings=False):
        u, r = rng.uniform, rng.random
        library = self.audio
        if self.exercises and r() < 0.53:
            library = self.exercises[int(r() > 0.57)]
        samples, notes, frequencies = library[rng.integers(len(library))]
        shift = int(rng.choice([-3, -2, -1, 0, 0, 0, 0, 1, 2, 3, 4, 5]))
        if strings and r() < 0.7:
            shift = 0
        tune = u(-0.19, 0.19)
        speed = 2 ** ((shift + tune) / 12)
        offset = u(-0.20, len(samples) / RATE - speed * N / sr + 0.15)
        if frequencies is None and r() < 0.58:
            offset = notes[rng.integers(len(notes)), 0] - speed * u(0.05, 2.08)
        return self.fragment(
            rng, (samples, notes, frequencies), offset, shift, tune, strings
        )

    def fragment(self, rng, take, offset, shift, tune, strings=False, amp=False):
        """Render a chosen span, so two parts may share tempo and timing."""
        u, r = rng.uniform, rng.random
        samples, notes, frequencies = take
        speed = 2 ** ((shift + tune) / 12)
        z = self.time * (RATE * speed / sr) + offset * RATE
        i = z.clip(0, len(samples) - 2).astype("i4")
        x = samples[i] + (z - i).astype("f4") * (samples[i + 1] - samples[i])
        x[(z < 0) | (z + 1 >= len(samples))] = 0
        labels = np.zeros((5, T, 49), "f4")
        f0 = np.zeros((T, 245), "f4")
        wires = np.zeros((1, T, 49), "f4")
        selected = notes[
            (notes[:, 1] > offset) & (notes[:, 0] < offset + speed * N / sr)
        ]
        for start, stop, nominal, string in selected:
            pitch = round(float(nominal)) + shift - 40
            if not 0 <= pitch < 49:
                continue
            t = (start - offset) * sr / (hop * speed)
            d = self.beats - t
            onset = np.exp(-0.5 * (d / 0.8) ** 2)
            new = onset > labels[0, :, pitch]
            labels[0, new, pitch] = onset[new]
            labels[4, new, pitch] = -d[new].clip(-2, 2)
            a = max(0, int(np.ceil(t)))
            b = min(T, int(np.ceil((stop - offset) * sr / (hop * speed))))
            if b <= a:
                continue
            idx = np.rint((offset + speed * hop / sr * self.beats[a:b]) * FINE).astype(
                "i4"
            )
            q = (
                np.full(len(idx), nominal, dtype="f4")
                if frequencies is None
                else frequencies[int(string), np.clip(idx, 0, frequencies.shape[1] - 1)]
            )
            k = q + shift + tune - (pitch + 40)
            k = np.where(np.abs(k) < 1.2, k, nominal - round(float(nominal)) + tune)
            fret = pitch - (0, 5, 10, 15, 19, 24)[int(string)]
            if strings and 0 <= fret <= 24:
                wires[0, a:b, pitch] = 6 - string
            labels[1, a:b, pitch] = 1
            labels[2, a:b, pitch] = float(np.count_nonzero(abs(k) > 0.62) >= 3)
            labels[3, a:b, pitch] = k
            center = 5 * pitch + 2 + 5 * k
            lo = max(0, int(center.min()) - 4)
            hi = min(245, int(center.max()) + 6)
            if hi > lo:
                v = f0[a:b, lo:hi]
                delta = self.positions[lo:hi] - center[:, None]
                np.maximum(v, np.exp(-0.5 * (delta / 0.82) ** 2), out=v)
        x = norm(x)
        if amp:
            # A quieter, coherent cabinet treatment. Keep a range of clean
            # arpeggios, edge-of-breakup chords and compressed lead tones.
            cut = u(36, 145)
            light = x
            x = sp.sosfilt(
                sp.butter(2, cut, btype="highpass", fs=sr, output="sos"), x
            ).astype("f")
            bright = x - sp.lfilter([0.34], [1, -0.66], x).astype("f")
            x += bright * u(-0.33, 1.23)
            gain = 10 ** u(-0.88, 0.24)
            bias = u(-0.093, 0.093)
            if r() < 0.83:
                x = norm(np.tanh(x * gain + bias) - np.tanh(bias))
                if r() < 0.4:
                    x = norm(np.tanh(x * 10 ** u(-0.81, 0.23)))
            x = sp.sosfilt(sp.butter(2, u(2150, 7400), fs=sr, output="sos"), x).astype(
                "f"
            )
            if r() < 0.42:
                x = norm(x) + light * u(0.08, 0.47)
            original = x.copy()
            for _ in range(rng.integers(1, 6)):
                delay = rng.integers(8, 1880)
                x[delay:] += original[:-delay] * u(-0.09, 0.15)
            data = np.concatenate((labels, f0.reshape(T, 49, 5).transpose(2, 0, 1)))
            return norm(x), np.concatenate((data, wires)) if strings else data
        if r() < 0.72:
            x = norm(np.tanh(x * 10 ** u(-0.85, 0.57) + u(-0.07, 0.07)))
        response = 10 ** u(-0.68, 0.72, 17)
        eq = np.interp(self.ax, np.geomspace(72, 8000, len(response)), response)
        x = np.fft.irfft(np.fft.rfft(x) * eq).astype("f4")
        x = sp.lfilter(
            *sp.butter(2, (u(38, 165), u(1980, 7630)), btype="bandpass", fs=sr), x
        ).astype("f4")
        dry = x.copy()
        for _ in range(rng.integers(0, 6)):
            delay = rng.integers(8, 1980)
            x[delay:] += dry[:-delay] * u(-0.28, 0.32)
        for _ in range(rng.integers(0, 3)):
            delay = rng.integers(1740, 6800)
            x[delay:] += dry[:-delay] * u(0.04, 0.38)
        data = np.concatenate((labels, f0.reshape(T, 49, 5).transpose(2, 0, 1)))
        return norm(x), np.concatenate((data, wires)) if strings else data


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--labels-only", action="store_true")
    build(parser.parse_args().labels_only)
