"""Synthetic stress curriculum: independent tremolo, missing chord members,
unison releases, muted strokes, weak pickups against continuous ringing.
"""

import numpy as np
import scipy.signal as sp
from signals import N, norm, sr


class Dynamics:
    def gestures(self, melody, rng, pulse, key):
        r, u, i, pick = rng.random, rng.uniform, rng.integers, rng.choice
        if r() < 0.21:
            return super().gestures(melody, rng, pulse, key)
        # Deliberately allow a lead under a high chord. Never map stereo
        # position or a fixed pitch range to a specific instrument.
        fast = melody and r() < 0.57
        gap = u(0.088, 0.231) if fast else pulse * pick([1, 1, 1, 2, 2, 0.67])
        grid = gap
        t = u(-0.48, 0.4)
        seq = 0
        mute = r() < 0.31
        repeat = r() < 0.42
        arpeggio = r() < 0.39
        root = int(i(40, 55) if r() < 0.77 else i(52, 65))
        center = int(i(46, 67) if r() < 0.23 else i(60, 83))
        current = center
        tones = ()
        hits = []
        # Start at any subdivision and change intensity mid-phrase.
        period = i(2, 7)
        soft = i(period)
        upper = 0.37 if r() < 0.6 else 0.16
        while t < N / sr:
            t0 = t + u(-0.006, 0.006)
            if melody:
                length = gap * u(0.66, 1.12)
                if not fast and (r() < 0.62 or seq == 0):
                    length = u(0.49, 2.29)
                    gap = length + u(-0.09, 0.17)
                else:
                    gap = grid
                if (not repeat and r() < 0.85) or r() < 0.19:
                    current = int(
                        np.clip(
                            center + pick([-7, -5, -4, -3, -2, 0, 1, 2, 3, 4, 5, 7]),
                            40,
                            87,
                        )
                    )
                notes = [current]
                if r() < 0.053 and current >= 47:
                    notes.append(current - int(pick([3, 4, 5, 7])))
            else:
                if not tones or r() < 0.18:
                    if tones:
                        root = int(
                            np.clip(root + pick([-7, -5, -3, 2, 4, 5, 7]), 40, 63)
                        )
                    shape = [
                        (0, 7, 12, 16, 19),
                        (0, 12),
                        (0, 7),
                        (0, 7, 12),
                        (0, 4, 7, 12),
                        (0, 3, 7, 10),
                        (0, 7, 16, 19),
                        (0, 5, 9),
                        (0, 5, 10, 14),
                        (0, 3, 7, 12, 15, 19),
                        (0, 12, 19, 24),
                        (0, 3, 8, 13),
                        (0, 7, 14, 17),
                    ][i(13)]
                    tones = [root + x for x in shape]
                if arpeggio or r() < 0.17:
                    notes = [tones[i(len(tones))]]
                    length = min(u(0.28, 1.84), gap * u(1.4, 5.1))
                else:
                    notes = [k for k in tones if r() > 0.16] or [tones[0]]
                    if r() < 0.46:
                        notes.reverse()
                    length = gap * u(0.49, 1.12)
            amp = u(0.68, 1.12)
            spread = u(0.0005, 0.018)
            for j, k in enumerate(notes):
                if r() < 0.044:
                    continue
                faint = seq % period == soft and len(notes) == 1 or r() < upper
                damp = r() < 0.71 if mute else r() < 0.066
                gain = amp * (10 ** u(-1.01, -0.44) if faint else u(0.5, 1.1))
                dur = u(0.066, 0.19) if damp else length * u(0.91, 1.05)
                start = int((t0 + spread * j + u(-0.003, 0.003)) * sr)
                hits.append((start, int(k), start + int(sr * dur), gain, damp))
            seq += 1
            t += max(0.083, gap) * (1 if r() < 0.87 else u(0.81, 1.76))
        return hits

    def contour(self, t, melody, rng):
        if not melody or len(t) < 0.69 * sr or rng.random() < 0.64:
            return super().contour(t, melody, rng)
        u, r, pick = rng.uniform, rng.random, rng.choice
        d = float(t[-1])
        first = pick([-3, -2, -2, -1, 1, 1, 1.5, 2, 2, 2.5, 3, 3.5, 3.75])
        second = first * u(0.61, 1.47)
        turning = u(0.02, 0.64) * first
        times = np.sort(u(0.08, 0.94, 7))
        ticks = d * (0.51 * times + 0.49 * np.linspace(0.08, 0.94, 7))
        x = np.interp(
            t,
            ticks,
            [0, first, first, turning, second, second, 0 if r() < 0.68 else first],
        ).clip(-3.94, 3.94)
        x += np.clip((t - u(0, 0.29)) * 6, 0, 1) * u(0, 0.34) * np.sin(t * u(22, 52))
        return x.clip(-4, 4), True

    def space(self, dry, pan, rng):
        if rng.random() < 0.45:
            return super().space(dry, pan, rng)
        pan = np.clip(pan, -0.98, 0.98)
        v = dry[None, :] * np.sqrt(np.array([1 - pan, 1 + pan], "f4")[:, None])
        if rng.random() < 0.76:
            delta = rng.uniform(-0.72, 0.72)
            for k in range(rng.integers(2, 8)):
                delay = rng.integers(45, sr // 15)
                strength = rng.uniform(-0.093, 0.19) * (1 - k / 12)
                channel = rng.integers(2)
                v[channel, delay:] += dry[:-delay] * strength * (1 + delta)
        if rng.random() < 0.55:
            delay = rng.integers(sr // 13, sr // 3)
            gain = rng.uniform(0.1, 0.64)
            for repeater in range(1, rng.integers(2, 6)):
                n = delay * repeater
                v[repeater % 2, n:] += dry[:-n] * gain**repeater
        if rng.random() < 0.39:
            f = rng.uniform(2150, 6440)
            v = sp.sosfilt(sp.butter(3, f, fs=sr, output="sos"), v).astype("f4")
        return norm(v)
