"""Train a small correction to the isolated pitch tracker on real separation errors."""

import argparse
import copy
import math
import os
import time
from pathlib import Path

import numpy as np
import torch
import torch.nn.functional as F
from recovery import MixtureSpectra, Verifier, load, make, verification_loss
from remaster import SHARD
from train_tracking import loss


class Shards(torch.utils.data.Dataset):
    def __init__(self, root, count, steps, start=0, seed=3180146):
        self.root = root
        if start < 0 or start % SHARD or count <= 384 or count % SHARD:
            raise ValueError("Expected whole output shards of remaster.py")
        rng = np.random.default_rng(seed)
        keys = np.arange(384, count, SHARD) + start
        if start == 0 and count >= 76800:
            # Keep calibration validation shards independent too.
            keys = keys[(keys < 48000) | (keys >= 48384)]
        self.order = []
        while len(self.order) * SHARD < steps:
            self.order.extend(rng.permutation(keys))

    def __len__(self):
        return len(self.order)

    def read(self, k):
        wave = np.load(self.root / f"{k}.npy")
        with np.load(self.root / f"{k}.npz") as data:
            notes = data["y"][:, :10].copy()
        return torch.from_numpy(wave[:, :4].copy()), torch.from_numpy(notes)

    def __getitem__(self, i):
        return self.read(self.order[i])


def quality(y, target):
    def maxima(x, limit):
        return (x >= limit) & (x == F.max_pool2d(x, (7, 1), 1, (3, 0)))

    def near(x):
        return F.max_pool2d(x.float(), (5, 1), 1, (2, 0)) > 0.5

    true = maxima(target[:, :1], 0.5)
    pairs = []
    for limit in (0.45, 0.75, 0.91):
        predicted = maxima(y[:, :1], limit)
        p = (predicted & near(true)).sum() / predicted.sum().clamp_min(1)
        r = (true & near(predicted)).sum() / true.sum().clamp_min(1)
        pairs.append(f"{100 * p:.1f}/{100 * r:.1f}")
    return "  ".join(pairs)


def train(args):
    torch.manual_seed(478530)
    torch.backends.cudnn.allow_tf32 = True
    torch.set_float32_matmul_precision("high")
    if min(args.steps, args.batch) <= 0 or SHARD % args.batch:
        raise ValueError("Use positive steps and a batch size dividing 48")
    name = "calibration" if args.verify else "recovery"
    print(name, torch.__version__, torch.cuda.get_device_name(), args, flush=True)
    ds = Shards(
        args.root,
        args.count,
        args.steps * args.batch,
        args.start,
        94161 if args.verify else 3180146,
    )
    if args.verify:
        prior = load(args.initial).to(device="cuda", memory_format=torch.channels_last)
        net = Verifier()
    else:
        prior = None
        if args.refine:
            net = make()
            net.load_state_dict(
                torch.load(args.initial, map_location="cpu", weights_only=True)
            )
        else:
            net = make(args.initial)
    net = net.to(device="cuda", memory_format=torch.channels_last)
    print("parameters", sum(x.numel() for x in net.parameters()), flush=True)
    teacher = copy.deepcopy(net).requires_grad_(False).eval()
    new = [] if args.verify or args.refine else list(net.encoder.multi.parameters())
    new_ids = set(map(id, new))
    pretrained = [p for p in net.parameters() if id(p) not in new_ids]
    opt = torch.optim.AdamW(
        [{"params": new, "factor": 3}, {"params": pretrained, "factor": 1}],
        lr=args.rate,
        fused=True,
    )
    spectra = MixtureSpectra().cuda()
    batch = args.batch

    def features(w):
        return spectra(w.cuda(non_blocking=True).float() / 32768).contiguous(
            memory_format=torch.channels_last
        )

    valid = []
    for j in range(0, 3 * SHARD, SHARD):
        audio, data = ds.read(j + args.start)
        for a, b in zip(audio.split(batch), data.split(batch)):
            valid.append((features(a), b.cuda().float()))
    args.out.mkdir(parents=True, exist_ok=True)
    progress = args.out / "last.pt"
    first = 0
    config = (
        args.steps,
        args.count,
        args.start,
        args.refine,
        args.verify,
        args.batch,
        args.rate,
    )
    if progress.exists():
        state = torch.load(progress, weights_only=True, map_location="cpu")
        if state["config"] != config:
            raise ValueError("use a different output directory for each experiment")
        net.load_state_dict(state["net"])
        teacher.load_state_dict(state["ema"])
        opt.load_state_dict(state["opt"])
        first = state["step"]
        torch.set_rng_state(state["rng"])
        del state
    ds.order = ds.order[first * batch // SHARD :]
    loader = torch.utils.data.DataLoader(
        ds, batch_size=None, pin_memory=True, num_workers=args.workers
    )
    now = time.monotonic()
    step = first
    for w, y in loader:
        for a, b in zip(w.split(batch), y.split(batch)):
            step += 1
            rate = (
                args.rate
                * min(1, step / 180)
                * (0.15 + 0.425 * (1 + math.cos(math.pi * step / args.steps)))
            )
            for group in opt.param_groups:
                group["lr"] = rate * group["factor"]
            x = features(a)
            target = b.cuda(non_blocking=True).float()
            opt.zero_grad(set_to_none=True)
            with torch.autocast("cuda", dtype=torch.bfloat16):
                if prior is None:
                    z = net(x)
                else:
                    raw = prior(x)
                    z = net(x, raw, prior.idx)
            z = z.float()
            if prior is None:
                value = loss(z, target)
                # A shifted or delayed partial can form a clear local maximum
                # even where there is no new pick.
                gap = F.max_pool2d(target[:, :1], (5, 1), 1, (2, 0)) < 0.1
                value += 1.4 * (F.softplus(z[:, :1]) * gap).mean()
            else:
                value = verification_loss(z, target, raw)
            value.backward()
            torch.nn.utils.clip_grad_norm_(net.parameters(), 2.0)
            opt.step()
            with torch.no_grad():
                alpha = max(0.012, 2 / (step + 2))
                torch._foreach_lerp_(
                    list(teacher.parameters()), list(net.parameters()), alpha
                )
                for f, h in zip(teacher.buffers(), net.buffers()):
                    f.copy_(h)
                if step in (1, 40, 100) or step % 250 == 0 or step == args.steps:
                    out = torch.cat(
                        [
                            teacher(x)
                            if prior is None
                            else teacher(x, prior(x), prior.idx)[:, 1:2]
                            for x, _ in valid
                        ]
                    ).sigmoid()
                    score = quality(
                        out[:, :, 12:116],
                        torch.cat([v for _, v in valid])[:, :, 12:116],
                    )
                    print(
                        step,
                        round(time.monotonic() - now, 2),
                        round(float(value), 5),
                        score,
                        flush=True,
                    )
                if step % 1000 == 0 or step == args.steps:
                    torch.save(teacher.state_dict(), args.out / f"{name}-{step}.pt")
            if step == args.steps:
                return
        if step % 500 == 0:
            torch.save(
                {
                    "step": step,
                    "config": config,
                    "net": net.state_dict(),
                    "ema": teacher.state_dict(),
                    "opt": opt.state_dict(),
                    "rng": torch.get_rng_state(),
                },
                progress.with_suffix(".tmp"),
            )
            os.replace(progress.with_suffix(".tmp"), progress)


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    mode = p.add_mutually_exclusive_group()
    mode.add_argument(
        "--refine",
        action="store_true",
        help="Continue training with all channels active",
    )
    mode.add_argument(
        "--verify",
        action="store_true",
        help="Fit the onset verifier with --initial frozen",
    )
    p.add_argument("--start", type=int, default=0)
    p.add_argument("--steps", type=int, default=16000)
    p.add_argument("--count", type=int, default=48000)
    p.add_argument("--initial", type=Path, default=Path("tracking-4926.pt"))
    p.add_argument("--rate", type=float, default=0.00022)
    p.add_argument("--out", type=Path, default=Path("recovery"))
    p.add_argument("--root", type=Path, default=Path("remix"))
    p.add_argument("--batch", type=int, default=12)
    p.add_argument("--workers", type=int, default=3)
    train(p.parse_args())
