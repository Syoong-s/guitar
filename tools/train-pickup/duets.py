"""Two independently performed guitar parts and off-instrument leakage.
This module only reads the isolated note banks prepared by prepare.py.
"""

import numpy as np
import scipy.signal as sp
from enhance import Adversarial
from signals import N, T, hop, norm, sr


class Duets(Adversarial):
    def __init__(self):
        super().__init__()
        self.samples = np.arange(2 * N, dtype="f4")
        self.seconds = self.samples / sr
        self.beats = np.arange(T, dtype="f4")

    def gestures(self, melody, rng, pulse, key):
        """Build an independent list of gestures. Register and chord membership
        are deliberately ambiguous. Include crossing parts and double stops.
        """
        r, u, i, pick = rng.random, rng.uniform, rng.integers, rng.choice
        interval = pulse * pick([0.5, 1, 1, 1, 2]) if r() < 0.86 else u(0.1, 0.52)
        interval = max(interval, 0.097)
        offset = u(-0.4, 0.18) if r() < 0.35 else u(-0.014, 0.014)
        x = offset
        if r() < 0.23:
            x += u(0.15, 1.8)
        if melody and r() < 0.27:
            interval = u(0.48, 1.65)
        regular = r() < (0.32 if melody else 0.81)
        arp, mutes = r() < 0.30, r() < 0.32
        root = min(key + (12 if r() < 0.15 else 0), 59)
        mid = int(i(57, 85) if r() < 0.78 else i(40, 79))
        riff = r() < 0.2
        hits = []
        chord = []
        j = 0
        while x < N / sr:
            gap = interval if regular or r() < 0.36 else u(0.11, 0.55)
            t = x + u(-0.006, 0.006)
            if r() < 0.085:
                x += gap
                continue
            if melody:
                if not riff or r() < 0.31:
                    mid = int(
                        np.clip(
                            mid
                            + pick([-7, -5, -3, -2, -2, -1, 0, 1, 2, 2, 3, 4, 5, 7]),
                            40,
                            88,
                        )
                    )
                ks = [mid]
                if mid > 51 and r() < 0.10:
                    ks.append(mid - int(pick([3, 4, 5, 7])))
                if r() < 0.24:
                    gap = u(0.38, 1.8)
                length = gap * u(0.48, 1.02) if r() < 0.3 else gap * u(0.96, 1.07)
            else:
                if not chord or r() < 0.21:
                    if chord:
                        root = int(
                            np.clip(root + pick([-7, -5, -3, 2, 3, 5, 7]), 40, 59)
                        )
                    shape = [0, 7, 12, int(pick([15, 16, 16, 17])), 19, 24]
                    if r() < 0.37:
                        shape = [0, int(pick([3, 4])), 7, 12, 16, 19]
                    chord = [v + root for v in shape[: int(i(2, 7))]]
                if riff:
                    ks = [chord[0]]
                elif arp or r() < 0.14:
                    ks = [chord[j % len(chord)] if r() < 0.72 else int(pick(chord))]
                else:
                    ks = chord[:]
                    if len(ks) > 2 and r() < 0.52:
                        ks = sorted(pick(ks, int(i(2, len(ks))), replace=False))
                    if r() < 0.40:
                        ks.reverse()
                length = min(2.31, gap * u(1.7, 5.35)) if arp else gap * u(0.55, 1.52)
            mute = (mutes and r() < 0.57) or r() < 0.052
            if mute:
                length = u(0.065, 0.19)
            gain = u(0.68, 1.34)
            spread = min(gap / 6, u(0, 0.021))
            for idx, k in enumerate(ks):
                level = gain * (10 ** u(-1.03, -0.36) if r() < 0.17 else u(0.61, 1.14))
                a = int((t + idx * spread + u(-0.002, 0.002)) * sr)
                hits.append(
                    (a, int(k), int(a + length * sr * u(0.92, 1.05)), level, mute)
                )
            x += gap
            j += 1
        return hits

    def contour(self, t, melody, rng):
        r, u, pick = rng.random, rng.uniform, rng.choice
        d = float(t[-1])
        bend = d > 0.175 and r() < (0.61 if melody else 0.018)
        c = np.zeros_like(t)
        if bend:
            wait = min(d * 0.48, u(0.028, 0.26) if r() < 0.69 else u(0.32, 0.92))
            travel = max(0.047, min((d - wait) * 0.66, u(0.055, 0.387)))
            amount = float(pick([1, 1, 2, 2, 2, 2, 3, 3, -1, -2, -3, 1.5, 3.6])) + u(
                -0.18, 0.18
            )
            end = wait + travel
            c += np.clip((t - wait) / travel, 0, 1) * amount
            if end < d - 0.1 and r() < 0.68:
                rel = end + u(0.025, (d - end) * 0.66)
                fall = max(0.05, min(d - rel, u(0.052, 0.39)))
                c *= 1 - np.clip((t - rel) / fall, 0, 1) * (
                    u(0.31, 0.86) if r() < 0.33 else 1
                )
                if rel + fall < d - 0.13 and r() < 0.59:
                    c += (amount - c[-1]) * np.clip(
                        (t - rel - fall - 0.04) / u(0.06, 0.21), 0, 1
                    )
        if r() < (0.67 if melody else 0.21):
            c += (
                np.sin(t * u(21, 50))
                * u(0.055, 0.47 if melody else 0.22)
                * np.clip((t - u(0, 0.25)) * 7, 0, 1)
            )
        return c, bend

    def render(self, hits, melody, rng):
        r, u, i, pick = rng.random, rng.uniform, rng.integers, rng.choice
        sig = np.zeros(N, "f4")
        y = np.zeros((4, T, 49), "f4")
        kind = int(pick([0, 1, 2, 3, 0, 1, 2, 3, 4, 5, 6, 5, 6]))
        detune = u(-0.17, 0.17)
        ends = {}
        for start, k, end, gain, mute in sorted(hits, reverse=True):
            stop = min(N, ends.get(k, N), end)
            ends[k] = start
            if stop <= max(start, 0) + 180:
                continue
            n = stop - start
            t = self.seconds[:n]
            sample = self.bank[kind, k - 36]
            curve, bend = self.contour(t, melody, rng)
            z = np.cumsum(np.exp2((curve + detune + u(-0.046, 0.046)) / 12)) - 1
            z = z.clip(0, len(sample) - 1.1)
            ids = z.astype(np.int32)
            x = sample[ids] + (z - ids).astype("f4") * (sample[ids + 1] - sample[ids])
            x *= np.minimum(1, t * u(84, 2200)) * np.minimum(
                1, (n / sr - t) * u(19, 122)
            )
            if mute:
                x *= np.exp(-u(8, 26) * t)
            if r() < 0.43:
                count = min(400, n)
                x[:count] += (
                    rng.standard_normal(count, dtype="f4")
                    * u(0.01, 0.24)
                    * np.exp(-150 * t[:count])
                )
            sig[max(start, 0) : stop] += x[max(-start, 0) :] * gain
            j = k - 40
            on = start / hop
            y[0, :, j] = np.maximum(
                y[0, :, j], np.exp(-0.5 * ((self.beats - on) / 0.74) ** 2)
            )
            a, b = max(0, -(-start // hop)), -(-stop // hop)
            if b > a:
                y[1, a:b, j] = 1
                y[2, a:b, j] = float(bend)
                y[3, a:b, j] = curve[np.arange(a, b) * hop - start]
        sig = norm(sig)
        if r() < 0.73:
            sig = norm(np.tanh(sig * 10 ** u(-0.85, 0.75) + u(-0.075, 0.075)))
        sig = sp.lfilter(
            *sp.butter(2, (u(42, 218), u(1780, 7760)), btype="bandpass", fs=sr), sig
        ).astype("f4")
        if r() < 0.62:
            p = i(int(sr * 0.067), int(sr * 0.455))
            feedback = u(0.09, 0.6)
            dry = sig.copy()
            for m in range(1, 4):
                sig[m * p :] += dry[: -m * p] * feedback**m
        if r() < 0.55:
            sig *= np.interp(
                self.seconds[:N], np.linspace(0, N / sr, 9), u(0.19, 1.39, 9)
            )
        return norm(sig), y

    def space(self, dry, pan, rng):
        r, u, i = rng.random, rng.uniform, rng.integers
        pair = np.stack([(1 - pan) * dry, (1 + pan) * dry]).astype("f4")
        if r() < 0.68:
            for ch in range(2):
                for _ in range(int(i(1, 6))):
                    shift = i(7, 2178)
                    pair[ch, shift:] += u(-0.21, 0.27) * dry[:-shift]
        if r() < 0.24:
            ch = i(2)
            at = i(1, 51)
            pair[ch, at:] = pair[ch, :-at]
            pair[ch, :at] = 0
        return norm(pair)

    def bleed(self, rng):
        r, u, i, pick = rng.random, rng.uniform, rng.integers, rng.choice
        out = np.zeros((2, N), "f4")
        for _ in range(i(1, 5)):
            name = pick(
                [
                    "fm-piano1",
                    "upright-piano-KW",
                    "old-piano-FB",
                    "electric-bass-YR",
                    "synthesizer-percussion",
                    "synth-pad-choir",
                    "synth-strings-1",
                    "synth-brass-2",
                    "synth-bass-1",
                ]
            )
            part = np.zeros(N, "f4")
            tick = i(5, 42) * hop
            for start in range(int(i(tick)), N, tick):
                if r() < 0.25:
                    continue
                _, sample = self.other[name][i(len(self.other[name]))]
                a = u(0.8, 1.26)
                length = min(
                    int(sr * u(0.08, 1.12)), N - start, int((len(sample) - 1) / a)
                )
                segment = sample[(self.samples[:length] * a).astype(np.int32)].copy()
                segment[-min(270, length) :] *= np.linspace(1, 0, min(270, length))
                part[start : start + length] += segment * u(0.34, 1.29)
            out += self.space(norm(part), u(-0.42, 0.42), rng) * u(0.1, 1)
        return norm(out)

    def create(self, seed):
        rng = np.random.default_rng(seed)
        r, u, i = rng.random, rng.uniform, rng.integers
        pulse = u(0.145, 0.48)
        key = i(40, 54)
        a = u(-0.84, 0.84) if r() < 0.65 else u(-0.14, 0.14)
        b = (-np.sign(a) if r() < 0.78 else np.sign(a)) * u(0.14, 0.96)
        if r() < 0.21:
            b = a + u(-0.079, 0.079)
        ratio = 10 ** u(-0.84, 0.76)
        missing = r()
        stems, labels = [], []
        for role, pan, gain in [(0, a, ratio**0.5), (1, b, ratio**-0.5)]:
            if (
                (role == 0 and missing < 0.13)
                or (role == 1 and 0.13 <= missing < 0.25)
                or missing > 0.98
            ):
                stems.append(np.zeros((2, N), "f4"))
                labels.append(np.zeros((4, T, 49), "f4"))
                continue
            hits = self.gestures(role == 0, rng, pulse, key)
            dry, y = self.render(hits, role == 0, rng)
            pair = self.space(dry, pan, rng)
            if r() < 0.16:
                other, _ = self.render(hits, role == 0, rng)
                pair += self.space(other, -pan, rng) * u(0.38, 0.87)
            stems.append(pair * gain)
            labels.append(y)
        leak = (
            self.bleed(rng) * 10 ** u(-1.71, 0.14)
            if r() < 0.63 or missing > 0.98
            else np.zeros((2, N), "f4")
        )
        leak += rng.standard_normal(leak.shape, dtype="f4") * 10 ** u(-3.15, -1.21)
        x = np.stack([*stems, leak])
        if r() < 0.21:
            x[:] = x.mean(1, keepdims=True)
        a, b = labels
        union = np.maximum(a, b)
        union[3] = np.where(a[1] > 0, a[3], b[3])
        y = np.concatenate([union, a[:2], b[:2]])
        return x, y
