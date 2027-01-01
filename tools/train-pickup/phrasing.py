"""Train on audible pitch, independently of which fret began the gesture.

No source songs or benchmark recordings. Fresh fretting, timing, cabinet
response and intonation are drawn for every example. See README.md.
"""

import numpy as np
import scipy.signal as sp
from duets import Duets
from signals import N, T, hop, norm, sr


class Phrases(Duets):
    def __init__(self):
        super().__init__()
        self.positions = np.arange(5 * 49, dtype="f4")
        # Add a bank of virtual pickups. Their comb notches can attenuate
        # the fundamental or the second partial by tens of dB. This also
        # changes the relative level of overtones as the player moves.
        rng = np.random.default_rng(2033219)
        self.waves = {}
        self.mics = rng.uniform([0.035, 0.07, 0.4], [0.285, 0.46, 1.5], (14, 3))
        self.bins = np.arange(1, 26, dtype="f4")
        self.ax = np.arange(N // 2 + 1, dtype="f4") / (N / sr)

    def virtual(self, instrument, pitch):
        key = instrument, pitch
        if key not in self.waves:
            rng = np.random.default_rng(92389 + 500 * instrument + pitch)
            pickup, pluck, slope = self.mics[instrument]
            f = 440 * 2 ** ((pitch - 69) / 12)
            h = self.bins[self.bins * f < 7500]
            a = np.sin(np.pi * h * pickup * rng.uniform(0.92, 1.16))
            a *= np.sin(np.pi * h * pluck * rng.uniform(0.85, 1.15))
            a *= rng.lognormal(0, 0.7, len(h)) * h ** (-slope)
            b = h * (1 + rng.uniform(0, 0.000046) * h * h)
            theta = rng.uniform(-2, 2, len(h)).astype("f4")
            age = self.seconds[: N + 4000, None]
            decay = rng.uniform(0.37, 1.28) + h * rng.uniform(0.06, 0.88)
            v = np.sin(age * (2 * np.pi * f * b) + theta) * np.exp(-age * decay)
            audio = v @ a
            self.waves[key] = audio / (audio[:1600].std() + 1e-5)
        return self.waves[key]

    def phrase(self, melody, pulse, key, rng):
        r, u, i, pick = rng.random, rng.uniform, rng.integers, rng.choice
        if not melody or r() < 0.46:
            notes = self.gestures(melody, rng, pulse, key)
            # Split a block chord into a broken chord with independently
            # ringing strings, or an imperfectly synchronized up/down stroke.
            if not melody and r() < 0.42:
                age = i(1800, 18200)
                notes = [
                    (s, p, max(e, s + age), a, m) if not m else (s, p, e, a, m)
                    for s, p, e, a, m in notes
                ]
            return notes
        events = []
        grid = u(0.061, 0.234)
        t = u(-0.38, 0.26)
        k = i(47, 86)
        while t < N / sr:
            length = grid * pick([1, 1, 1, 1.5, 2, 3, 4, 6, 8])
            if r() < 0.19:
                length = u(0.45, 1.96)
            k = int(
                np.clip(
                    k + pick([-7, -5, -3, -2, -2, -1, 0, 0, 1, 2, 2, 3, 5, 7]), 40, 88
                )
            )
            end = t + length * (u(0.94, 1.10) if r() < 0.8 else u(0.48, 1.01))
            events.append((int(sr * t), k, int(sr * end), 10 ** u(-0.48, 0.18), False))
            if r() < 0.096 and k > 50:
                events.append(
                    (
                        int(sr * t),
                        k - int(pick([3, 4, 5, 7])),
                        int(sr * end),
                        u(0.3, 1.15),
                        False,
                    )
                )
            t += length + (u(0, 0.32) if r() < 0.1 else 0)
        return events

    def contour_at(self, t, melody, rng):
        r, u, pick = rng.random, rng.uniform, rng.choice
        if melody and r() < 0.39 and t[-1] > 0.092:
            # Includes a pitch rising immediately after the pick, moving
            # targets at the end of a release, and a delayed second push.
            width = float(pick([-3, -2, -1, 1, 1, 1.5, 2, 2, 2, 2.5, 3, 3.5])) + u(
                -0.15, 0.15
            )
            start = u(0.002, 0.061)
            dur = min(t[-1] * 0.67, u(0.038, 0.158))
            y = width * np.clip((t - start) / dur, 0, 1)
            if t[-1] > start + dur + 0.07 and r() < 0.74:
                release = u(start + dur, t[-1] - 0.05)
                y -= width * np.clip((t - release) / u(0.051, 0.154), 0, 1)
            y += u(0.05, 0.48) * np.sin(t * u(21, 51)) * np.minimum(t * 6, 1)
            return y, True
        return self.contour(t, melody, rng)

    def render_part(self, hits, melody, rng):
        strings = hasattr(self, "electric")
        if hasattr(self, "players") and rng.random() < (
            0.59 if strings and self.players.exercises else 0.45 if strings else 0.34
        ):
            return self.players.render(rng, strings)
        r, u, i, pick = rng.random, rng.uniform, rng.integers, rng.choice
        x = np.zeros(N, "f4")
        labels = np.zeros((5, T, 49), "f4")
        peaks = np.zeros((T, 245), "f4")
        kind = (
            int(pick([0, 1, 2, 2, 3, 3, 4, 5, 6, 5, 6]))
            if r() < 0.69
            else 7 + int(i(14))
        )
        tuning = u(-0.246, 0.246)
        light = melody and r() < 0.51
        ends = {}
        if strings:
            wires = np.zeros((1, T, 49), "f4")
            instrument = self.electric.instrument(rng) if r() < 0.72 else None
        for start, k, end, gain, mute in sorted(hits, reverse=True):
            stop = min(N, end, ends.get(k, N))
            ends[k] = start
            n = stop - start
            if stop <= max(0, start) + 140:
                continue
            t = self.seconds[:n]
            curve, bend = self.contour_at(t, melody, rng)
            offset = tuning + u(-0.053, 0.053)
            curve = curve + offset + u(-0.11, 0.20) * np.exp(-t * u(17, 54))
            sample = self.bank[kind, k - 36] if kind < 7 else self.virtual(kind - 7, k)
            if strings and instrument is not None:
                recorded, string = self.electric.choose(instrument, k, rng)
                if recorded is not None:
                    sample = recorded
            # Hammer-ons and pull-offs have no loud pick transient.
            skip = i(280, 2480) if light and r() < 0.6 else 0
            z = np.cumsum(np.exp2(curve / 12)) - 1 + skip
            z = z.clip(0, len(sample) - 1.1)
            idx = z.astype(np.int32)
            sig = sample[idx] + (z - idx).astype("f4") * (sample[idx + 1] - sample[idx])
            sig *= np.minimum(1, t * u(55, 1900)) * np.minimum(
                1, (n / sr - t) * u(24, 140)
            )
            if mute:
                sig *= np.exp(-t * u(9, 27))
            if not skip and r() < 0.62:
                j = min(n, 420)
                sig[:j] += (
                    rng.standard_normal(j, dtype="f4")
                    * u(0.01, 0.32)
                    * np.exp(-160 * t[:j])
                )
            x[max(0, start) : stop] += sig[max(0, -start) :] * gain
            pitch = k - 40
            on = start / hop
            offsets = self.beats - on
            onset = np.exp(-0.5 * (offsets / 0.73) ** 2)
            replace = onset > labels[0, :, pitch]
            labels[0, replace, pitch] = onset[replace]
            labels[4, replace, pitch] = -offsets[replace].clip(-2, 2)
            a, b = max(0, -(-start // hop)), -(-stop // hop)
            if b <= a:
                continue
            if strings and instrument is not None and string is not None:
                wires[0, a:b, pitch] = 6 - string
            f = curve[np.arange(a, b) * hop - start]
            labels[1, a:b, pitch] = 1
            labels[2, a:b, pitch] = float(bend)
            labels[3, a:b, pitch] = f
            center = 5 * pitch + 2 + 5 * f
            lo = max(0, int(center.min()) - 4)
            hi = min(245, int(center.max()) + 6)
            if hi > lo:
                d = self.positions[lo:hi] - center[:, None]
                v = peaks[a:b, lo:hi]
                np.maximum(v, np.exp(-0.5 * (d / 0.82) ** 2), out=v)
        x = norm(x)
        if r() < 0.72:
            x = norm(np.tanh(x * 10 ** u(-0.58, 0.78) + u(-0.085, 0.085)))
        if r() < 0.71:
            # Random resonant body / speaker response and microphone position.
            bands = 10 ** u(-0.83, 0.76, 21)
            hz = np.geomspace(72, 8000, len(bands))
            a = np.interp(self.ax, hz, bands)
            x = np.fft.irfft(np.fft.rfft(x) * a).astype("f4")
        x = sp.lfilter(
            *sp.butter(2, (u(35, 257), u(1560, 7710)), btype="bandpass", fs=sr), x
        ).astype("f4")
        dry = x.copy()
        for _ in range(i(0, 6)):
            delay = i(7, 2470)
            x[delay:] += dry[:-delay] * u(-0.31, 0.34)
        if r() < 0.56:
            delay = i(1160, 8260)
            fb = u(0.082, 0.6)
            for m in range(1, 5):
                x[m * delay :] += dry[: -m * delay] * fb**m
        if r() < 0.33:
            # The chorus effect adds another copy with changing pitch.
            z = self.samples[:N]
            w = z - u(38, 440) + np.sin(z * u(0.00023, 0.0011)) * u(2, 19)
            x += np.interp(w, z, dry, left=0) * u(0.14, 0.88)
        p = peaks.reshape(T, 49, 5).transpose(2, 0, 1)
        return norm(x), np.concatenate((labels, p, wires) if strings else (labels, p))

    def create(self, idx):
        rng = np.random.default_rng(idx)
        r, u, i = rng.random, rng.uniform, rng.integers
        key, pulse = int(i(40, 54)), u(0.123, 0.51)
        melody = r() < 0.54
        hits = self.phrase(melody, pulse, key, rng)
        x, y = self.render_part(hits, melody, rng)
        # Second training stage: mimic an imperfect mask. Faint, unrelated
        # fragments in a separated stem must not turn into full-volume chords.
        exposed = getattr(self, "exposed", False)
        leak = exposed and r() < 0.41
        if leak:
            competitor = self.phrase(not melody, pulse, key, rng)
            backing, _ = self.render_part(competitor, not melody, rng)
            _, _, s = sp.stft(np.stack([x, backing]), nperseg=1024, noverlap=768)
            energy = np.abs(s) ** 2
            mask = energy[0] / (energy[0] + energy[1] + 1e-10)
            mask = 0.035 + mask ** u(0.28, 1.6)
            leak_gain = 10 ** u(-1.9, -0.70)
            spectrum = mask * (s[0] + s[1] * u(0.02, 0.52)) + leak_gain * s[1]
            x = sp.istft(spectrum, nperseg=1024, noverlap=768)[1][:N].astype("f4")
        elif r() < 0.49:
            if r() < 0.22:
                shift = int(rng.choice([-7, -4, -3, 3, 4, 5, 7, 12]))
                hits = [
                    (s + int(i(-220, 260)), k + shift, e, g, m)
                    for s, k, e, g, m in hits
                    if 40 <= k + shift <= 88
                ]
                other = melody
            else:
                other = not melody if r() < 0.76 else melody
                hits = self.phrase(other, pulse, key, rng)
            a, b = self.render_part(hits, other, rng)
            x += a * 10 ** u(-0.69, 0.71)
            # The attack and instantaneous pitch targets are unions. For
            # two unisons use the larger event's own timing and movement.
            y[4] = np.where(y[0] > b[0], y[4], b[4])
            y[3] = np.where((y[1] > 0) & (y[2] >= b[2]), y[3], b[3])
            np.maximum(y[:3], b[:3], out=y[:3])
            np.maximum(y[5:10], b[5:10], out=y[5:10])
            if y.shape[0] > 10:
                # An ambiguous unison on two guitars has no single string.
                y[10] = np.where((y[10] > 0) & (b[10] > 0), 0, np.maximum(y[10], b[10]))
        x = norm(x)
        if r() < 0.4:
            if r() < 0.09:
                x *= 0
                y *= 0
            x += self.bleed(rng).mean(0) * 10 ** u(-1.81, -0.43)
        x += rng.standard_normal(N, dtype="f4") * 10 ** u(-3.86, -1.28)
        return x, y
