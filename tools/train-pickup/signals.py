"""Procedural pickup and interference probes. No songs, scores or labelled evaluation data."""

import struct
from pathlib import Path

import numpy as np
import scipy.signal as sp
import soundfile as sf

sr = 16000
T = 128
hop = 320
N = T * hop


def pitch(s):
    name = s.stem.split("_")[0]
    return 12 * (int(name[-1]) + 1) + [
        "C",
        "C#",
        "D",
        "D#",
        "E",
        "F",
        "F#",
        "G",
        "G#",
        "A",
        "A#",
        "B",
    ].index(name[:-1])


def norm(x):
    return x / (np.sqrt((x * x).mean()) + 1e-7)


def note_bank():
    notes = []
    for kind in ["clean", "direct"]:
        for idx in [1, 2]:
            path = Path(kind)
            group = {}
            for item in sorted(path.glob(f"*0{idx}.*")):
                x, s = sf.read(item, always_2d=True, frames=4 * 48000)
                k = pitch(item)
                x = sp.resample_poly(x.mean(1), sr, s)
                i = np.argmax(np.abs(x) > np.max(abs(x)) * 0.085)
                group[k] = x[max(0, i - 25) :]
            notes.append(group)
    group = {}
    with open(
        Path(__file__).resolve().parents[2] / "src/FretStudio.Core/Assets/nylon.bin",
        "rb",
    ) as f:
        while b := f.read(8):
            k, l = struct.unpack("<ii", b)
            x = np.frombuffer(f.read(l * 2), "<i2").astype("f4")
            x = sp.resample_poly(x, sr, 22050)
            i = np.argmax(np.abs(x) > np.max(abs(x)) * 0.085)
            group[k] = x[max(0, i - 25) :]
    notes.append(group)
    bank = []
    for g in notes:
        row = []
        for j in range(36, 91):
            k = min(g, key=lambda i: abs(i - j))
            x = g[k]
            x = x / (np.sqrt((x[:2200] ** 2).mean()) + 1e-8)
            d = np.arange(N + 4000) * 2 ** ((j - k) / 12)
            row.append(np.interp(d, np.arange(len(x)), x, right=0).astype("f4"))
        bank.append(row)
    return np.array(bank)


class Probes:
    expressive = False

    def __init__(self, path="trainbank.npy"):
        self.bank = np.load(path, mmap_mode="r")
        self.time = (np.arange(N + 1) / sr).astype("f4")

    def create(self, idx):
        rng = np.random.default_rng(idx)
        rand = rng.random
        un = rng.uniform
        ri = rng.integers
        choice = rng.choice
        tm = self.time
        kind = int(
            choice(
                [0, 1, 2, 3, 4, 4, 4, 5, 6, 6, 7, 8]
                if len(self.bank) > 5
                else [0, 1, 2, 3, 4, 4, 4, 5, 6]
            )
        )
        if self.expressive:
            kind = int(choice([0, 0, 1, 2, 2, 3, 4, 4, 4, 5, 6, 6, 7, 8]))
        muted = rand() < 0.18
        islead = rand() < 0.29
        if self.expressive:
            islead = rand() < 0.48
        noise = rand() < 0.91
        amount = 10 ** un(-1.8, 0.26 if len(self.bank) == 5 else -0.12) if noise else 0
        detune = un(-0.18, 0.18)
        y = np.zeros((T, 49, 4), "f4")
        # Keep the RNG stream of the original pickup training run.
        rand()
        wet = un(0.1, 3.2) if rand() < 0.62 else 0
        delay = un(0.07, 0.46) if rand() < 0.52 else 0
        if self.expressive and rand() < 0.5:
            delay = un(0.12, 0.58)
            wet = un(0.18, 3.3)

        def oscillator(k, t, ty=0):
            f = 440 * 2 ** ((k - 69) / 12)
            theta = 2 * np.pi * f * t
            x = np.zeros_like(t)
            phase = un(0, 6.28)
            if ty == 2:
                return np.sin(theta + un(0, 1.6) * np.sin(t * un(20, 50))) + un(
                    0.17, 0.65
                ) * np.sin(2 * theta + phase)
            pluck = un(0.09, 0.34)
            pick = un(0.07, 0.34)
            dec = un(0.4, 2.5)
            power = un(0.45, 1.45)
            for j in range(1, min(16, int(7450 / f))):
                v = un(0.45, 1.35) * j ** (-power)
                if ty == 0:
                    v *= np.sin(pluck * np.pi * j) * np.sin(pick * np.pi * j)
                x += (
                    v
                    * np.sin(theta * (j + (j**3) * un(0.000007, 0.000035)) + un(-1, 1))
                    * np.exp(-t * (dec + j * un(0.25, 1.5)))
                )
            return x

        grid = int(ri(6, 24))
        root = int(ri(40, 67))
        repeat = rand() < 0.30
        if self.expressive and rand() < 0.38:
            repeat = True
            grid = int(ri(5, 30))
        step = ri(-15, 12)
        last = int(ri(40, 80))
        items = []
        while step < T:
            n = 1 if islead or rand() < 0.49 else int(choice([2, 2, 3, 3, 3, 4, 5, 6]))
            pitches = [0, 3 if rand() < 0.4 else 4, 7, 12, 16, 19, 24, 28]
            pitches = sorted(choice(pitches, min(n, len(pitches)), replace=False))
            if n == 1:
                mid = (
                    last
                    if repeat and rand() < 0.66
                    else int(
                        ri(40, 89)
                        if rand() < 0.28
                        else np.clip(root + int(choice(pitches)), 40, 88)
                    )
                )
                pitches = [mid]
            else:
                if root > 59:
                    root = ri(40, 59)
                pitches = [
                    int(min(88, root + p + ri(-1, 2) * (rand() < 0.13)))
                    for p in pitches
                ]
            if rand() < 0.43:
                pitches.reverse()
            last = pitches[-1]
            spread = un(0, 0.016)
            for j, k in enumerate(pitches):
                end = (
                    un(0.07, 0.24)
                    if muted
                    else min(un(0.14, 1.55), grid * 0.02 * un(0.63, 2.1))
                )
                if islead and rand() < 0.26:
                    end = un(0.36, 1.8)
                if self.expressive:
                    if islead and rand() < 0.45:
                        end = un(0.4, 2.38)
                    elif rand() < 0.23:
                        end = un(0.14, 1.8)
                items.append(
                    [
                        int(step * hop + sr * (j * spread + un(-0.004, 0.005))),
                        k,
                        end,
                        un(0.55, 1.28),
                    ]
                )
            step += grid if rand() < 0.74 else int(ri(6, 34))
            if rand() < 0.39:
                root = int(ri(40, 74 if islead else 66))
        endmap = {}
        signal = np.zeros(N, "f4")
        for start, k, duration, gain in reversed(items):
            k = int(k)
            end = min(endmap.get(k, N), int(start + sr * duration), N)
            endmap[k] = start
            if end <= max(start, 0) + 300:
                continue
            length = end - start
            t = tm[:length]
            if not len(t):
                continue
            slip = rand() < (0.29 if islead else 0.038)
            if self.expressive:
                slip = duration > 0.18 and rand() < (0.52 if islead else 0.06)
            curve = np.zeros_like(t)
            if slip and self.expressive:
                up = un(0.025, 0.26)
                travel = un(0.06, 0.42)
                target = choice([1, 2, 2, 2, -1, 1, -2, 2.5])
                curve += np.clip((t - up) / travel, 0, 1) * target
                if rand() < 0.65:
                    curve *= 1 - np.clip(
                        (t - up - travel - un(0.04, 0.92)) / un(0.06, 0.39), 0, 1
                    )
            elif slip:
                curve += np.clip((t - un(0.016, 0.14)) / un(0.04, 0.26), 0, 1) * choice(
                    [1, 2, 2, -1, -2, 3]
                )
                if rand() < 0.35:
                    curve *= 1 - np.clip((t - 0.29) / 0.16, 0, 1)
            if rand() < 0.43:
                curve += np.sin(un(23, 46) * t) * un(0.03, 0.36) * np.minimum(t * 6, 1)
            if self.expressive and rand() < 0.27:
                curve += np.sin(un(20, 45) * t) * un(0.08, 0.44) * np.minimum(t * 5, 1)
            if kind < len(self.bank):
                sample = self.bank[kind, k - 36]
                idx = np.cumsum(2 ** ((curve + detune) / 12)) - 1
                ip = idx.astype(np.int32)
                if self.expressive:
                    ip = ip.clip(0, len(sample) - 2)
                    idx = idx.clip(0, len(sample) - 1.01)
                x = sample[ip] + (idx - ip) * (sample[ip + 1] - sample[ip])
                x = x.astype("f4")
            else:
                x = oscillator(k + detune, np.cumsum(2 ** (curve / 12)) / sr)
                x = x / (np.std(x[: min(1800, len(x))]) + 1.0e-6)
            x *= np.minimum((length / sr - t) * un(25, 120), 1) * np.minimum(
                t * un(230, 3000), 1
            )
            if muted:
                x *= np.exp(-t * un(9, 34))
            if rand() < 0.50:
                count = min(len(x), 320)
                x[:count] += rng.normal(0, un(0.01, 0.22), count) * np.exp(
                    -240 * t[:count]
                )
            signal[max(0, start) : end] += x[max(0, -start) :] * gain
            j = k - 40
            onset = start / hop
            a = max(0, int(onset) - 2)
            b = min(T, int(onset) + 4)
            if a < b:
                y[a:b, j, 0] = np.maximum(
                    y[a:b, j, 0], np.exp(-0.5 * ((np.arange(a, b) - onset) / 0.74) ** 2)
                )
            a = max(0, int(np.ceil(onset)))
            b = min(T, int(np.ceil(end / hop)))
            if b > a:
                y[a:b, j, 1] = 1
                if slip:
                    y[a:b, j, 2] = 1
                if self.expressive:
                    y[a:b, j, 3] = curve[
                        (np.arange(a, b) * hop - start).clip(0, len(curve) - 1)
                    ].clip(-3, 3)
        signal = norm(signal)
        if wet:
            signal = np.tanh(signal * wet)
            signal = norm(signal)
        if delay:
            original = signal.copy()
            tap = int(sr * un(0.065, 0.31))
            for j in range(1, 4):
                d = tap * j
                signal[d:] += original[:-d] * delay**j
        if rand() < 0.35:
            signal *= np.interp(tm[:N], np.arange(-0.2, 3.1, 0.21), un(0.35, 1.42, 16))
        signal = sp.sosfilt(
            sp.butter(
                2, (un(45, 245), un(1660, 7550)), btype="bandpass", fs=sr, output="sos"
            ),
            signal,
        ).astype("f4")
        if rand() < 0.27:
            # Random time/frequency attenuation and frequency-selective leakage.
            freq, ti, z = sp.stft(signal, fs=sr, nperseg=1024, noverlap=768)
            mask = rng.uniform(0, 1, (33, 21))
            z *= np.clip(
                mask[
                    np.arange(len(freq))[:, None] // 16,
                    np.arange(len(ti))[None, :] // 8,
                ]
                * 1.45,
                0.015,
                1,
            )
            signal = sp.istft(z, fs=sr, nperseg=1024, noverlap=768)[1][:N]
        signal = norm(signal)
        if rand() < 0.055:
            signal[:] = 0
            y[:] = 0
            amount = 1
        if noise:
            interference = np.zeros_like(signal)
            for j in range(int(ri(2, 16))):
                start = int(ri(0, N - 100))
                k = int(ri(28, 85))
                n = min(N - start, int(sr * un(0.12, 0.95)))
                t = tm[:n]
                typ = 1 if rand() < 0.53 else 2
                s = oscillator(k + un(-0.30, 0.30), t, typ)
                s *= np.minimum(t * un(5, 66), 1) * np.minimum((n / sr - t) * 22, 1)
                interference[start : start + n] += norm(s) * un(0.22, 1.26)
                if not self.expressive and 40 <= k <= 88:
                    y[int(start / hop) : int((start + n) / hop), k - 40, 3] = 1
            for j in range(int(ri(3, 15))):
                start = int(ri(N - 100))
                t = tm[: min(3000, N - start)]
                noiseburst = rng.standard_normal(len(t), dtype="f4")
                interference[start : start + len(t)] += (
                    noiseburst * un(0.1, 2.3) + np.sin(t * un(300, 700)) * un(0, 2.8)
                ) * np.exp(-t * un(24, 86))
            signal += amount * norm(interference)
        if rand() < 0.48:
            signal += rng.standard_normal(N, dtype="f4") * 10 ** un(-3, -1)
        return (signal / max(abs(signal).max(), 0.0001)).astype("f4"), y.transpose(
            2, 0, 1
        ).copy()
