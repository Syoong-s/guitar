"""Learn how much to trust a candidate when the same string is already ringing."""

import argparse
import copy
import math
import os
import time
from pathlib import Path

import numpy as np
import torch
from confidence import Confidence
from torch.nn import functional as F


class Examples(torch.utils.data.Dataset):
    def __init__(self, a):
        self.a = a
        self.order = []
        rng = np.random.default_rng(a.seed)
        while len(self.order) < a.steps:
            for start in rng.permutation(np.arange(384, a.limit, 48)):
                for j in range(4):
                    self.order.append((int(start), j))
        self.order = self.order[: a.steps]

    def __len__(self):
        return len(self.order)

    def __getitem__(self, index):
        return self.load(*self.order[index])

    def load(self, start, j):
        x = np.load(self.a.features / f"{start}.npy", mmap_mode="r")[
            12 * j : 12 * j + 12
        ]
        with np.load(self.a.source / f"{start}.npz") as f:
            y = f["y"][12 * j : 12 * j + 12].astype(np.float32)
        return torch.from_numpy(x.copy()), torch.from_numpy(y)


def prepare(pair, train):
    x, y = [t.cuda(non_blocking=True).float() for t in pair]
    x = x / 255
    if train:
        # Mix developmental checkpoints. At inference, there is only one stage.
        a = torch.rand(len(x), 1, 1, 1, device=x.device)
        u = torch.where(a < 0.17, 1.0, torch.where(a < 0.44, torch.rand_like(a), 0.0))
        x[:, :8] = x[:, :8] * (1 - u) + x[:, 36:44] * u
        gain = torch.rand(len(x), 36, 1, 1, device=x.device) * 0.2 - 0.1
        x = x[:, :36]
        x = (x + 4 * x * (1 - x) * gain).clamp(0, 1)
        keep = torch.rand(len(x), 9, 1, 1, device=x.device) > 0.035
        x = (x.reshape(len(x), 9, 4, 128, 49) * keep[:, :, None]).flatten(1, 2)
    else:
        x = x[:, :36]
    return x.contiguous(memory_format=torch.channels_last), y


def loss(z, y):
    drive = y[:, [0, 4, 6]]
    ring = y[:, [1, 5, 7]]
    weight = (F.max_pool2d(drive, (5, 1), 1, (2, 0)) / 0.78).clamp(max=1)
    target = y.clone()
    target[:, 3] = 0
    target = torch.cat([target, weight], 1)
    pos = z.new_tensor([9, 3, 5, 1, 9, 3, 9, 3, 1.5, 1.5, 1.5]).view(1, -1, 1, 1)
    scale = z.new_tensor([1, 0.42, 0.29, 0, 1, 0.42, 1, 0.42, 0.65, 0.65, 0.65]).view(
        1, -1, 1, 1
    )
    prob = z.sigmoid()
    bend = F.smooth_l1_loss(
        8.5 * prob[:, 3] - 4.25, y[:, 3], reduction="none", beta=0.153
    )
    contour = (bend * ring[:, 0] * (1 + 4 * y[:, 2])).sum() / ring[
        :, 0
    ].sum().clamp_min(1)
    bce = F.binary_cross_entropy_with_logits(
        z, target, pos_weight=pos, reduction="none"
    )
    active = F.pad(ring[:, :, :-5], (0, 0, 5, 0))
    strong = (prob[:, [0, 4, 6]] - drive).square() * (1 + 10 * drive + 0.55 * active)
    return (bce * scale).sum(1).mean() + 0.61 * strong.sum(1).mean() + 0.073 * contour


def train(a):
    torch.manual_seed(a.seed)
    torch.backends.cudnn.allow_tf32 = True
    torch.set_float32_matmul_precision("high")
    net = Confidence().cuda().to(memory_format=torch.channels_last)
    ema = copy.deepcopy(net).eval().requires_grad_(False)
    opt = torch.optim.AdamW(net.parameters(), lr=0.0004, fused=True, weight_decay=0.017)
    print(a, sum(p.numel() for p in net.parameters()))
    examples = Examples(a)
    completed = 0
    a.out.mkdir(exist_ok=True, parents=True)
    checkpoint = a.out / "last.pt"
    config = {k: str(v) for k, v in vars(a).items()}
    if checkpoint.exists():
        state = torch.load(checkpoint, weights_only=True, map_location="cpu")
        if config != state["settings"]:
            raise ValueError("Output directory already contains different settings")
        opt.load_state_dict(state["opt"])
        net.load_state_dict(state["net"])
        ema.load_state_dict(state["ema"])
        completed = state["step"]
        torch.cuda.set_rng_state(state["gpu"])
        del examples.order[:completed]
        del state
    valid = [prepare(examples.load(k, 0), False) for k in range(0, 384, 48)]
    batches = torch.utils.data.DataLoader(
        examples, num_workers=a.workers, pin_memory=True, batch_size=None
    )
    clock = time.monotonic()

    @torch.no_grad()
    def grade(step):
        counters = []
        for x, y in valid:
            z = ema(x).sigmoid()
            points = z[:, [0, 4, 6]]
            reference = y[:, [0, 4, 6]]

            def peaks(v, l):
                return (v == F.max_pool2d(v, (7, 1), 1, (3, 0))) & (v >= l)

            found = peaks(points, 0.78).float()
            known = peaks(reference, 0.6).float()
            hit = found * F.max_pool2d(known, (5, 1), 1, (2, 0))
            s = lambda m: m.sum((0, 2, 3))
            counters.append(torch.stack([s(found), s(known), s(hit)]))
        pred, expect, correct = torch.stack(counters).sum(0).cpu().numpy()
        f1 = 2 * correct / np.maximum(pred + expect, 1)
        print(
            step,
            round(time.monotonic() - clock, 2),
            np.round(f1, 4),
            np.round(correct / np.maximum(pred, 1), 4),
            torch.cuda.max_memory_allocated() // 2**20,
            flush=True,
        )

    for i, batch in enumerate(batches, completed + 1):
        x, y = prepare(batch, True)
        rate = 0.000038 + a.rate * min(1, i / 290) * (
            0.5 + 0.5 * math.cos(math.pi * i / a.steps)
        )
        opt.param_groups[0]["lr"] = rate
        opt.zero_grad(set_to_none=True)
        with torch.autocast("cuda", dtype=torch.bfloat16):
            out = net(x)
        value = loss(out.float(), y)
        value.backward()
        torch.nn.utils.clip_grad_norm_(net.parameters(), 2.0)
        opt.step()
        with torch.no_grad():
            torch._foreach_lerp_(
                list(ema.parameters()), list(net.parameters()), max(0.012, 2 / (i + 2))
            )
            for p, q in zip(ema.buffers(), net.buffers(), strict=True):
                p.copy_(q)
        if i % 250 == 0 or i == a.steps or i in (25, 100):
            if not math.isfinite(value.item()):
                raise ValueError("Training diverged")
            grade(i)
        if i % 1000 == 0 or i == a.steps:
            torch.save(ema.state_dict(), a.out / f"confidence-{i}.pt")
            tmp = checkpoint.with_suffix(".tmp")
            torch.save(
                {
                    "step": i,
                    "opt": opt.state_dict(),
                    "net": net.state_dict(),
                    "ema": ema.state_dict(),
                    "gpu": torch.cuda.get_rng_state(),
                    "settings": config,
                },
                tmp,
            )
            os.replace(tmp, checkpoint)


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("--features", type=Path, default="stamps")
    p.add_argument("--source", type=Path, default="overdubs")
    p.add_argument("--out", type=Path, default="gate")
    p.add_argument("--limit", type=int, default=62400)
    p.add_argument("--seed", type=int, default=12875)
    p.add_argument("--rate", type=float, default=0.00088)
    p.add_argument("--steps", type=int, default=12000)
    p.add_argument("--workers", type=int, default=2)
    train(p.parse_args())
