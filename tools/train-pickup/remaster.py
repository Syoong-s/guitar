"""Generate locally supervised separation errors for the professional decoder.

The input is a custom two-guitar render with time-aligned note labels. Background
parts are drawn separately from the instruments in Studio. No benchmark song,
cached stem, IDMT material or user file participates in training.
"""

import argparse
import os
import time
from pathlib import Path

import numpy as np
import torch
from electric import Strings
from phrasing import Phrases
from players import Players
from signals import N, norm
from studio import TILE, Separator, Studio


class Performances(Phrases, torch.utils.data.Dataset):
    def __init__(self, start, count, calibrate=False):
        super().__init__()
        self.start = start
        self.calibrate = calibrate
        self.count = count
        self.players = Players(True)
        self.electric = Strings()

    def __len__(self):
        return self.count

    def __getitem__(self, index):
        rng = np.random.default_rng(67413053 + self.start + index)
        r, u, i = rng.random, rng.uniform, rng.integers
        pulse, key = u(0.108, 0.48), i(40, 54)
        mono = r() < 0.3
        melody = r() < 0.53
        pan = u(-0.91, 0.91) if r() < 0.71 else 0
        parts = np.zeros((3, 2, N), dtype="f4")

        def play(lead, position):
            if self.calibrate and r() < 0.55:
                x, y = self.players.render(rng, strings=True)
            else:
                notes = self.phrase(lead, pulse, key, rng)
                x, y = self.render_part(notes, lead, rng)
            sound = self.space(x, position, rng) if r() < 0.86 else x[None]
            return sound, y

        parts[0], target = play(melody, pan)
        if r() < (0.27 if self.calibrate else 0.39):
            second, b = play(not melody if r() < 0.86 else melody, -pan)
            parts[1] = second * 10 ** u(-0.58, 0.59)
            a = target
            a[4] = np.where(a[0] > b[0], a[4], b[4])
            a[3] = np.where((a[1] > 0) & (a[2] >= b[2]), a[3], b[3])
            np.maximum(a[:3], b[:3], out=a[:3])
            np.maximum(a[5:10], b[5:10], out=a[5:10])
            a[10] = np.where((a[10] > 0) & (b[10] > 0), 0, np.maximum(a[10], b[10]))
        if r() < 0.075:
            parts[:2] = 0
            target[:] = 0
        else:
            parts[:2] /= max(0.01, float(parts[:2].sum(0).std()))
        band = Studio.band(self, rng)
        if r() < 0.57:
            band = norm(band + self.bleed(rng) * 10 ** u(-0.97, 0.38))
        if self.calibrate:
            parts[2] = band * 10 ** u(-0.29, 0.68) if r() < 0.96 else 0
        else:
            parts[2] = band * 10 ** u(-0.88, 0.73) if r() < 0.94 else 0
        parts[2] += rng.standard_normal((2, N), dtype="f4") * 10 ** u(-4.4, -1.72)
        if mono:
            parts[:] = parts.mean(1, keepdims=True)
        parts *= u(0.52, 0.97) / max(np.max(abs(parts.sum(0))), 0.001)
        return parts, target


SHARD = 48


def build(start, stop, root, workers, calibrate=False):
    if start % SHARD or stop % SHARD or stop <= start:
        raise ValueError("Expected an increasing range of multiples of 48")
    root.mkdir(exist_ok=True, parents=True)
    while start < stop and (root / f"{start}.npz").is_file():
        start += SHARD
    if start == stop:
        return
    dataset = Performances(start, stop - start, calibrate)
    loader = torch.utils.data.DataLoader(
        dataset, batch_size=TILE, pin_memory=True, num_workers=workers
    )
    data = iter(loader)
    separator = Separator()
    now = time.perf_counter()
    samples, labels = [], []
    for j, (x, y) in enumerate(data, 1):
        with torch.no_grad():
            z = separator(x.cuda())
            if not torch.isfinite(z).all() or not torch.isfinite(y).all():
                raise ValueError("Nonfinite training data")
            # Preserve original levels. Save guitar, effects, keys, full mix
            # and the clean target for listening / ablations.
            audio = torch.stack(
                [
                    z[:, :2].mean(1),
                    z[:, 2:4].mean(1),
                    z[:, 4],
                    z[:, 5],
                    (z[:, 6:8] + z[:, 8:10]).mean(1),
                ],
                1,
            )
            samples.append(
                (audio * 32768).round().clip(-32768, 32767).short().cpu().numpy()
            )
            labels.append(y.numpy())
        n = j * TILE
        if n % SHARD:
            continue
        dest = root / str(start + n - SHARD)
        np.save(dest.with_suffix(".npy"), np.concatenate(samples))
        with dest.with_suffix(".tmp").open("wb") as output:
            np.savez_compressed(output, y=np.concatenate(labels).astype(np.float16))
        os.replace(dest.with_suffix(".tmp"), dest.with_suffix(".npz"))
        samples.clear()
        labels.clear()
        elapsed = time.perf_counter() - now
        print(start + n, f"{elapsed:.1f}s {elapsed / j:.3f}s/block", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--start", type=int, default=0)
    parser.add_argument("--stop", type=int, default=48000)
    parser.add_argument("--root", type=Path, default=Path("remix"))
    parser.add_argument("--workers", type=int, default=4)
    parser.add_argument("--calibrate", action="store_true")
    opt = parser.parse_args()
    build(opt.start, opt.stop, opt.root, opt.workers, opt.calibrate)
