"""Adapt lead/rhythm assignment using time-aligned pairs and synthetic amps.

Use the GuitarSet 00-04 training sources, withhold one fifth of those pairs
for development, and do not load any player 05 takes or the evaluation mixes.
"""

import argparse
import os
import time
from pathlib import Path

import numpy as np
import torch
from electric import Strings
from phrasing import Phrases
from players import RATE, ROOT, Players
from signals import N, T, norm, sr
from studio import TILE, DynamicStudio, Separator, Studio

SHARD = 48


class Overdub(torch.utils.data.Dataset):
    def __init__(self, first, count):
        self.bank = Players(True)
        self.synth = Phrases()
        self.synth.electric = Strings()
        self.dynamics = DynamicStudio()
        self.original = Studio()
        names = [
            p.stem for p in sorted(ROOT.glob("*.npy")) if not p.name.startswith("05_")
        ]
        players = dict(zip(names, self.bank.audio, strict=True))
        self.pairs = []
        for i in range(5):
            tracks = sorted(
                k[:-5]
                for k in players
                if k.startswith(f"0{i}_") and k.endswith("_solo")
            )
            for j, k in enumerate(tracks):
                if j % 5 != i:
                    self.pairs.append((players[k + "_solo"], players[k + "_comp"]))
        if len(self.pairs) != 120:
            raise ValueError("expected 120 training pairs")
        self.first, self.count = first, count

    def __len__(self):
        return self.count

    def layered(self, rng):
        # Similar stereo positions, varying gain and articulation. Alternate
        # between one chord player and a full rhythm section. Keep the
        # held string active while the other part strikes a new chord.
        u, r, i = rng.uniform, rng.random, rng.integers
        pulse, key = u(0.12, 0.44), i(40, 55)
        pair = self.pairs[i(len(self.pairs))]
        shift = int(rng.choice([-2, -1, 0, 0, 0, 0, 1, 2, 3, 4]))
        tune = u(-0.22, 0.22)
        speed = 2 ** ((shift + tune) / 12)
        offset = u(-0.065, min(len(c[0]) for c in pair) / RATE - speed * N / sr + 0.044)
        center = u(-0.26, 0.26) if r() < 0.5 else u(-0.043, 0.043)
        side = (1 if r() < 0.5 else -1) * (
            u(0.02, 0.25) if r() < 0.63 else u(0.24, 0.86)
        )
        if r() < 0.15:
            side = 0
        ratio = u(-7, 10) if r() < 0.85 else u(-17, 17)
        take = r()
        x = np.zeros((3, 2, N), dtype="f4")
        y = np.zeros((8, T, 49), dtype="f4")
        missing = r()
        for role in range(2):
            if (role == 0 and missing < 0.058) or (role == 1 and missing > 0.95):
                continue
            p = np.clip(center + (1 - 2 * role) * side + u(-0.04, 0.04), -0.93, 0.93)
            if take < 0.48 or role == 1 and take < 0.61:
                mono, t = self.bank.fragment(
                    rng, pair[role], offset, shift, tune, amp=r() < 0.81
                )
            elif take < 0.70 and r() < 0.59:
                clips = self.bank.exercises[role]
                clip = clips[i(len(clips))]
                first = clip[1][i(len(clip[1])), 0] - u(0.14, 2.39)
                mono, t = self.bank.fragment(
                    rng, clip, first, shift, tune, amp=r() < 0.84
                )
            else:
                gestures = self.dynamics if r() < 0.52 else None
                hits = (
                    gestures.gestures(not role, rng, pulse, key)
                    if gestures
                    else self.synth.phrase(not role, pulse, key, rng)
                )
                mono, t = self.synth.render_part(hits, not role, rng)
            if r() < 0.62:
                stereo = mono[None] * np.sqrt(
                    np.array([1 - p, 1 + p], dtype="f")[:, None]
                )
                for _ in range(i(2, 10)):
                    delay = i(68, 2350)
                    gain = u(-0.076, 0.11)
                    width = u(-1.0, 1.0)
                    stereo[0, delay:] += mono[:-delay] * gain * (1 - width)
                    stereo[1, delay:] += mono[:-delay] * gain * (1 + width)
            else:
                stereo = self.dynamics.space(mono, p, rng)
            if r() < 0.22:
                delay = i(1670, 6740)
                repeats = i(1, 5)
                volume = u(0.1, 0.54)
                for j in range(1, repeats + 1):
                    stereo[:, delay * j :] += stereo[:, 0 : -delay * j] * volume**j
            x[role] = norm(stereo) * 10 ** ((1 - 2 * role) * ratio / 40.0)
            y[4 + role * 2 : 6 + role * 2] = t[:2]
            y[3] = np.where((t[1] > 0) & (t[2] >= y[2]), t[3], y[3])
            np.maximum(y[:3], t[:3], out=y[:3])
        x[:2] /= max(0.12, x[:2].sum(0).std())
        if r() < 0.81:
            x[2] += self.dynamics.band(rng) * 10 ** u(-0.45, 0.40)
        if r() < 0.22:
            x[2] += self.dynamics.bleed(rng) * 10 ** u(-1.2, 0.05)
        x[2] += rng.standard_normal((2, N), dtype="f") * 10 ** u(-4.1, -2.08)
        if r() < 0.09:
            x[:] = x.mean(axis=1, keepdims=True)
        x *= u(0.42, 0.985) / max(0.01, np.abs(x.sum(0)).max())
        return x, y

    def __getitem__(self, index):
        rng = np.random.default_rng(260496033 + self.first + index)
        u, r, i = rng.uniform, rng.random, rng.integers
        if self.first + index >= 62400:
            return self.layered(rng)
        replay = self.first + index >= 38400
        if replay and r() < 0.2:
            return self.original.draw(141011 + self.first + index)
        if r() < (0.46 if replay else 0.32):
            return self.dynamics.draw(1180440 + self.first + index)
        x = np.zeros((3, 2, N), dtype="f4")
        target = np.zeros((8, T, 49), dtype="f4")
        pulse, key = u(0.11, 0.53), i(40, 54)
        choice = self.pairs[i(len(self.pairs))]
        shift = int(rng.choice([-3, -2, -1, 0, 0, 0, 0, 1, 2, 3, 4]))
        tune = u(-0.14, 0.14)
        speed = 2 ** ((shift + tune) / 12)
        offset = u(-0.12, min(len(c[0]) for c in choice) / RATE - speed * N / sr + 0.1)
        pan = u(-0.77, 0.77)
        across = -pan if r() < 0.76 else u(-0.81, 0.81)
        if r() < 0.2:
            across = pan + u(-0.071, 0.071)
        across = np.clip(across + u(-0.13, 0.13), -0.92, 0.92)
        ratio = 10 ** u(-0.56, 0.58)
        use = r()
        # Allow single-instrument sections as well as overlap.
        missing = r()
        for role, direction in enumerate((pan, across)):
            if (
                (role == 0 and missing < 0.09)
                or (role == 1 and 0.09 <= missing < 0.18)
                or missing > 0.982
            ):
                continue
            if replay:
                if r() < (0.18 if role == 0 else 0.32):
                    kind = self.bank.exercises[role]
                    source = kind[i(len(kind))]
                    time0 = source[1][i(len(source[1])), 0] - u(0.15, 2.3)
                    sound, t = self.bank.fragment(rng, source, time0, 0, tune)
                else:
                    if r() < 0.57:
                        gestures = self.dynamics.gestures(role == 0, rng, pulse, key)
                    else:
                        gestures = self.synth.phrase(role == 0, pulse, key, rng)
                    sound, t = self.synth.render_part(gestures, role == 0, rng)
            elif use < 0.54 or use < 0.73 and r() < 0.5:
                source = choice[role]
                sound, t = self.bank.fragment(rng, source, offset, shift, tune)
            elif use < 0.82 and r() < 0.43:
                kind = self.bank.exercises[0 if not role else 1]
                source = kind[i(len(kind))]
                time0 = source[1][i(len(source[1])), 0] - u(0.15, 2.3)
                sound, t = self.bank.fragment(rng, source, time0, shift, tune)
            else:
                gestures = self.synth.phrase(role == 0, pulse, key, rng)
                sound, t = self.synth.render_part(gestures, role == 0, rng)
            stereo = self.synth.space(sound, direction, rng)
            if r() < 0.19:
                duplicate = np.roll(sound, i(84, 560))
                duplicate[:580] = 0
                stereo += self.synth.space(duplicate, -direction, rng) * u(0.1, 0.6)
            x[role] = norm(stereo) * (ratio ** (0.5 if not role else -0.5))
            target[4 + 2 * role : 6 + 2 * role] = t[:2]
            target[3] = np.where((t[1] > 0) & (t[2] >= target[2]), t[3], target[3])
            np.maximum(target[:3], t[:3], out=target[:3])
        scale = x[:2].sum(0).std()
        x[:2] /= max(0.2, scale)
        if r() < 0.75:
            x[2] += self.dynamics.band(rng) * 10 ** u(-0.85, 0.51)
        if r() < 0.35:
            x[2] += self.dynamics.bleed(rng) * 10 ** u(-1.28, 0.14)
        x[2] += rng.standard_normal((2, N), dtype="f4") * 10 ** u(-3.8, -1.82)
        if r() < 0.21:
            x[:] = x.mean(1, keepdims=True)
        x *= u(0.46, 0.97) / max(0.01, np.abs(x.sum(0)).max())
        return x, target


def make(root, start, stop, workers):
    if start % SHARD or stop % SHARD or stop <= start:
        raise ValueError("expected increasing multiples of 48")
    root.mkdir(parents=True, exist_ok=True)
    while start < stop and (root / f"{start}.npz").is_file():
        start += SHARD
    if start == stop:
        return
    dataset = Overdub(start, stop - start)
    loader = iter(
        torch.utils.data.DataLoader(
            dataset, batch_size=TILE, num_workers=workers, pin_memory=True
        )
    )
    model = Separator()
    samples, labels = [], []
    begin = time.monotonic()
    with torch.inference_mode():
        for j, (x, y) in enumerate(loader, 1):
            out = model(x.cuda())
            if not torch.isfinite(out).all() or not torch.isfinite(y).all():
                raise ValueError("invalid samples")
            samples.append(
                (out * 32768).round().clip(-32768, 32767).short().cpu().numpy()
            )
            labels.append(y.numpy())
            n = j * TILE
            if n % SHARD:
                continue
            path = root / str(start + n - SHARD)
            np.save(path.with_suffix(".npy"), np.concatenate(samples))
            with path.with_suffix(".tmp").open("wb") as f:
                np.savez_compressed(f, y=np.concatenate(labels).astype("f2"))
            os.replace(path.with_suffix(".tmp"), path.with_suffix(".npz"))
            elapsed = time.monotonic() - begin
            samples.clear()
            labels.clear()
            print(start + n, f"{elapsed:.2f}s {elapsed / j:.4f}s/block", flush=True)


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--out", type=Path, default=Path("overdubs"))
    p.add_argument("--start", type=int, default=0)
    p.add_argument("--stop", type=int, default=38400)
    p.add_argument("--workers", type=int, default=4)
    args = p.parse_args()
    make(args.out, args.start, args.stop, args.workers)
