import json
from pathlib import Path

import numpy as np
import scipy.signal as sp
import soundfile as sf
from signals import N, Probes, hop, norm, sr


def bank():
    target = Path("augmented.npz")
    if target.exists():
        return
    sources = json.loads(Path(__file__).with_name("timbre.json").read_text())
    arrays = {}
    for i, (v, key, p, url, digest) in enumerate(sources):
        x, s = sf.read(p, always_2d=True, frames=48000 * 4, dtype="float32")
        x = sp.resample_poly(x.mean(1), sr, s)
        start = max(0, np.argmax(np.abs(x) > 0.08 * np.max(np.abs(x))) - 36)
        x = x[start:]
        if "bass" in v:
            f = np.argmax(abs(np.fft.rfft(x[:16000], n=32000))[:300])
            if f > 51:
                k = round(69 + 12 * np.log2(f / 880))
                if abs(k - key) % 12 <= 1:
                    key = k
        x /= np.sqrt(np.mean(x[:2000] ** 2)) + 0.0001
        arrays[f"{v}:{key}:{i}"] = x[: N + 4000]
    np.savez(target, **arrays)


class Adversarial(Probes):
    def __init__(self):
        super().__init__()
        self.other = {}
        with np.load("augmented.npz") as v:
            for key in v.files:
                name, k, _ = key.split(":")
                self.other.setdefault(name, []).append((int(k), v[key]))
        self.guitars = ["electric-guitar-FSBS-dist1", "electric-guitar-FSBS-jazz"]
        more = []
        for name in self.guitars:
            row = []
            for j in range(36, 91):
                k, x = min(self.other[name], key=lambda a: abs(a[0] - j))
                d = np.arange(N + 4000) * 2 ** ((j - k) / 12)
                row.append(np.interp(d, np.arange(len(x)), x, right=0).astype("f4"))
            more.append(row)
        self.bank = np.concatenate([self.bank, np.asarray(more)])

    def create(self, idx):
        x, y = super().create(idx)
        rng = np.random.default_rng(2 * idx + 19)
        r = rng.random
        u = rng.uniform
        ri = rng.integers
        choice = rng.choice
        if r() < (0.48 if self.expressive else 0.14):
            return x, y
        # Dense plucks can coincide with more regular attacks from an independent, louder keyboard.
        if r() < 0.10:
            x[:] = 0
            y[:] = 0
        x = norm(x)
        if r() < 0.28:
            short = np.arange(N) / sr
            amp = np.interp(short, np.linspace(0, 2.56, 9), u(0.5, 1.4, 9))
            x *= amp
        inst = np.zeros(N, "f4")
        piano = choice(["fm-piano1", "upright-piano-KW", "old-piano-FB"])
        key = int(ri(38, 69))
        for part in range(6):
            if (part == 0 and r() < 0.24) or (part > 0 and r() < 0.38):
                continue
            name = (
                piano
                if part == 0
                else "electric-bass-YR"
                if part == 1
                else "synthesizer-percussion"
                if part == 2
                else choice(
                    [
                        "synth-pad-choir",
                        "synth-strings-1",
                        "synth-brass-2",
                        "synth-bass-1",
                        piano,
                    ]
                )
            )
            a = np.zeros(N, "f4")
            tick = int(ri(5, 47) * hop)
            start = int(ri(-N // 4, tick))
            while start < N:
                num = int(ri(1, 5)) if part == 0 else 1
                for _ in range(num):
                    k, z = self.other[name][int(ri(len(self.other[name])))]
                    delta = u(-2.8, 2.8)
                    if part == 0:
                        t = int(ri(-8, 18) + key)
                        k, z = min(self.other[name], key=lambda a: abs(a[0] - t))
                        delta = t - k + u(-0.10, 0.10)
                    length = min(
                        N - start,
                        int(sr * u(0.10, 1.7)),
                        int((len(z) - 2) / 2 ** (delta / 12)),
                    )
                    if length <= max(0, -start) + 64:
                        continue
                    p = np.arange(length, dtype="f4") * 2 ** (delta / 12)
                    if part > 2 and r() < 0.5:
                        p *= 1 + u(-0.008, 0.008) * np.sin(p * u(0.0006, 0.0021))
                    ids = p.astype(np.int32).clip(0, len(z) - 2)
                    b = z[ids] + (p - ids).clip(0, 1) * (z[ids + 1] - z[ids])
                    b[-min(360, length) :] *= np.linspace(1, 0, min(360, length))
                    a[max(0, start) : start + length] += b[max(0, -start) :] * u(
                        0.35, 1.25
                    )
                    j = round(k + delta) - 40
                    if not self.expressive and 0 <= j < 49:
                        y[3, max(0, start // hop) : (start + length) // hop, j] = 1
                start += tick if r() < 0.73 else int(tick * u(0.55, 2.1))
            if np.any(a):
                gain = 10 ** u(-0.85, 0.4)
                inst += norm(a) * gain
        if np.any(inst):
            inst = norm(inst)
            if r() < 0.32:
                z = inst.copy()
                for _ in range(3):
                    d = ri(230, 4300)
                    inst[d:] += z[:-d] * u(0.08, 0.32)
            if r() < 0.42:
                # Partial separation, random spectral holes, center channel cancellation.
                f, t, a = sp.stft(inst, fs=sr, nperseg=1024, noverlap=768)
                a *= rng.uniform(0.03, 1, (33, 21))[
                    np.arange(len(f))[:, None] // 16, np.arange(len(t))[None, :] // 8
                ]
                inst = norm(sp.istft(a, fs=sr, nperseg=1024, noverlap=768)[1][:N])
            x += inst * 10 ** u(-1.2, 0.55)
        if r() < 0.32:
            x = sp.sosfilt(
                sp.butter(
                    2,
                    [u(62, 255), u(2400, 7900)],
                    fs=sr,
                    btype="bandpass",
                    output="sos",
                ),
                x,
            )
        if r() < 0.2:
            x = np.tanh(x * u(0.15, 1.1))
        return (x / max(abs(x).max(), 0.0001)).astype("f4"), y
