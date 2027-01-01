"""Prepare frozen multi-model evidence for role/onset training, never on music library files."""

import argparse
import os
import time
from pathlib import Path

import numpy as np
import torch
from adapt import Features, Views
from parts import Parts
from pickup import Pickup, Spectra
from recovery import MixtureSpectra, Recovery


def frozen(net, path):
    net.load_state_dict(torch.load(path, weights_only=True, map_location="cpu"))
    return net.eval().requires_grad_(False).cuda().to(memory_format=torch.channels_last)


class Files(torch.utils.data.Dataset):
    def __init__(self, base, finished, first, stop):
        self.source = base
        self.order = [
            k for k in range(first, stop, 48) if not (finished / f"{k}.npy").is_file()
        ]

    def __len__(self):
        return len(self.order)

    def __getitem__(self, i):
        k = self.order[i]
        a = np.load(self.source / f"{k}.npy")
        return k, torch.from_numpy(a)


def stamp(a):
    torch.manual_seed(8723)
    a.out.mkdir(exist_ok=True, parents=True)
    data = Files(a.input, a.out, a.start, a.stop)
    loading = torch.utils.data.DataLoader(
        data, num_workers=2, pin_memory=True, batch_size=None
    )
    if not len(data):
        return
    parts = frozen(Parts(), a.parts)
    stage = frozen(Views(True), a.stage)
    tech = frozen(Pickup(), a.technique)
    verify = (
        Recovery(a.recovery, a.check)
        .eval()
        .requires_grad_(False)
        .cuda()
        .to(memory_format=torch.channels_last)
    )
    spec = Spectra().cuda()
    stereo = Features().cuda()
    rec = MixtureSpectra().cuda()
    backup = frozen(Views(True), a.backup) if a.backup else None
    t = time.monotonic()
    for j, (index, x) in enumerate(loading):
        rows = []
        for block in x.split(12):
            v = block.cuda(non_blocking=True).float() / 32768
            g = v[:, :2]
            dry = g.mean(1)
            fx = v[:, 2:4].mean(1)
            keys = v[:, 4]
            mix = v[:, 5]
            band = dry + fx
            broad = band + keys
            narrow = stereo.stereo(stereo.raw(g))
            wide = stereo.stereo(stereo.raw(g + v[:, 2:4]))
            unison = spec(torch.stack([band, dry, broad, mix], 1).flatten(0, 1))
            stems = torch.cat([wide, narrow, unison[3::4]], 1)
            recovery = rec(torch.stack([dry, fx, keys, mix], 1))
            with torch.autocast(device_type="cuda", dtype=torch.bfloat16):
                z, _ = stage(stems)
                isolated, _ = parts(narrow)
                shifts = tech(unison)
                verified = verify(recovery)
                bank = [z, isolated, verified, shifts.reshape(len(v), 16, 128, 49)]
                if backup:
                    base, _ = backup(stems)
                    bank.append(base)
            out = torch.cat([item.float() for item in bank], 1)
            if not torch.isfinite(out).all():
                raise ValueError("nonfinite heads")
            rows.append((out.sigmoid() * 255).round().byte().cpu())
        target = a.out / f"{index}.npy"
        tmp = target.with_suffix(".tmp")
        with tmp.open("wb") as f:
            np.save(f, torch.cat(rows).numpy())
        os.replace(tmp, target)
        if j % 20 == 0 or j == len(data) - 1:
            print(
                index,
                j + 1,
                len(data),
                round(time.monotonic() - t, 1),
                torch.cuda.max_memory_allocated() // 2**20,
                flush=True,
            )


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("--input", type=Path, default=Path("overdubs"))
    p.add_argument("--out", type=Path, default=Path("stamps"))
    p.add_argument("--stage", type=Path, default="duoFit-8400.pt")
    p.add_argument("--backup", type=Path)
    p.add_argument("--parts", type=Path, default="parts-36000.pt")
    p.add_argument("--recovery", type=Path, default="wide76/recovery-12200.pt")
    p.add_argument("--check", type=Path, default="holdpass/calibration-5400.pt")
    p.add_argument("--technique", type=Path, default="model-54500.pt")
    p.add_argument("--start", type=int, default=0)
    p.add_argument("--stop", type=int, default=62400)
    with torch.inference_mode():
        stamp(p.parse_args())
