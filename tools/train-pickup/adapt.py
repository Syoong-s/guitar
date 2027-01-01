"""Adapt the stereo pickup to real separator artifacts using labelled exercises only.

Three synchronized observations can disagree after separation. One includes the
effects bus, one is just the separated guitar, one is the original mono mix.
The network must still predict the original attacks and pitch curves.
"""

import argparse
import copy
import math
import os
import time
from pathlib import Path

import numpy as np
import torch
from parts import Parts, Stereo
from pickup import Attention, P, layer
from torch import nn
from torch.nn import functional as F


class Detail(nn.Module):
    """Zero-init residual path. Preserve the earlier pitch and mask estimates."""

    def __init__(self, channels, dilation):
        super().__init__()
        self.onset = nn.Sequential(
            layer(channels, 64, dil=(dilation, 1)),
            nn.Conv2d(64, channels, (5, 1), padding=(2, 0), bias=False),
            nn.BatchNorm2d(channels),
        )
        nn.init.zeros_(self.onset[-1].weight)

    def forward(self, x):
        return x + self.onset(x)


class Arrangement(nn.Module):
    """Carry evidence between simultaneous notes and back through time."""

    def __init__(self):
        super().__init__()
        self.pitch = nn.Sequential(Attention(), Attention())
        self.time = nn.Sequential(Attention(), Attention())
        self.fuse = nn.Linear(48, 48)
        nn.init.zeros_(self.fuse.weight)
        nn.init.zeros_(self.fuse.bias)

    def forward(self, x):
        m, t, w = x.shape
        y = x.reshape(m // P, P, t, w).transpose(1, 2).reshape(-1, P, w)
        y = self.pitch(y).reshape(m // P, t, P, w).transpose(1, 2).reshape(m, t, w)
        return x + self.fuse(self.time(y))


class Views(Parts):
    def __init__(self, focus=False):
        super().__init__()
        self.focus = focus
        self.encoder[0] = layer(10, 16, (5, 7), (1, 3))
        if focus:
            self.reconstruct[-1] = torch.nn.Conv2d(32, 6, 1)

    def expand(self, phase=False):
        if phase:
            self.widen()

        self.net.append(Detail(48, 3))
        self.attention.append(Arrangement())
        self.head[1] = nn.Sequential(self.head[1], Detail(48, 1))
        self.reconstruct[2] = nn.Sequential(self.reconstruct[2], Detail(32, 2))

    @torch.no_grad()
    def widen(self):
        w = self.encoder[0][0]
        bigger = nn.Conv2d(16, 16, (5, 7), stride=(1, 3), padding=(2, 3), bias=False)
        bigger.weight.zero_()
        bigger.weight[:, :10].copy_(w.weight)
        self.encoder[0][0] = bigger

    @torch.no_grad()
    def transfer(self, path):
        previous = torch.load(path, weights_only=True, map_location="cpu")
        for name, w in self.state_dict().items():
            v = previous[name]
            if w.shape == v.shape:
                w.copy_(v)
            else:
                w.zero_()
                w[tuple(slice(0, n) for n in v.shape)].copy_(v)


class Features(Stereo):
    def __init__(self, phase=False):
        super().__init__()
        self.phase = phase
        if not phase:
            return
        # Keep the spectrum encoder intact. Use the actual advance of
        # each partial over 20 ms to resolve new plucks under a held tone.
        k = self.index + (self.w.view(-1) >= 0.5).long()
        angle = k.double() * (-math.tau * 320 / 2048)
        self.register_buffer("near", k)
        self.register_buffer(
            "rotation", torch.polar(torch.ones_like(angle), angle).to(torch.complex64)
        )

    def observed(self, x):
        z = F.pad(x, (1024, 704)).unfold(-1, 2048, 320)
        y = torch.fft.rfft(z.unsqueeze(-3) * self.win[:, None, :])
        a = y.abs()
        m = (
            a.index_select(-1, self.index) * (1 - self.w)
            + a.index_select(-1, self.index + 1) * self.w
        )

        def track(wave):
            # Use ordinary STFT bins. Phase cannot be interpolated across
            # adjacent bins because their centres are offset by pi.
            z = wave.index_select(-1, self.near)
            prod = (z[:, :, :, 1:] * z[:, :, :, :-1].conj()).mean(dim=1)
            power = (z.real.square() + z.imag.square()).mean(dim=1)
            floor = power.amax(dim=(1, 2, 3), keepdim=True) * 0.000016 + 1e-11
            total = power[:, :, 1:] + power[:, :, :-1] + floor
            step = prod * (2 * self.rotation) / total
            return F.pad(torch.cat([step.real, step.imag], dim=1), (0, 0, 1, 0))

        body = track(y[:, :2])
        mix = track(y[:, 4:5, 1:2])
        return m, body, mix

    @staticmethod
    def stereo(a):
        mean = a.mean(1)
        gain = 500 / (mean.amax((1, 2, 3), keepdim=True) + 1e-5)
        power = 1 + mean * gain
        return torch.cat(
            [0.5 * power.log() - 1, (a[:, 1] - a[:, 0]) * gain / (2 * power)], 1
        )

    def eligibility(self, effect, missing):
        # Best real-valued amount of the effects return to restore in
        # each band, jointly across stereo channels. A keyed instrument
        # or a cymbal in the return should not enter the guitar.
        z = F.pad(torch.cat([effect, missing], 1), (1024, 704)).unfold(-1, 2048, 320)
        v = torch.fft.rfft(z * self.win[0])
        u = v.index_select(-1, self.index)
        w = v.index_select(-1, self.index + 1)
        projection = (u[:, :2] * u[:, 2:].conj()).real * (1 - self.w) + (
            w[:, :2] * w[:, 2:].conj()
        ).real * self.w
        energy = (
            u[:, :2].abs().square() * (1 - self.w) + w[:, :2].abs().square() * self.w
        )
        strength = energy.mean(1)
        target = (projection.mean(1) / (strength + 1e-7)).clamp(0, 1)
        level = strength.sqrt()
        scale = 500 / (level.amax((1, 2), keepdim=True) + 1e-4)
        weight = torch.log1p(level * scale).square()
        return target, weight

    def forward(self, x, augment, focus=False, isolated=False):
        size = len(x)
        direct = x[:, :2]
        band = direct + x[:, 2:4]
        full = x[:, 5:6]
        truth = x[:, 6:]
        if augment:

            def draw():
                return torch.rand((size, 1, 1), device="cuda")

            # Vary how the separator assigns a processed guitar to other.
            blend = draw()
            clean = truth[:, :2] + truth[:, 2:]
            direct = torch.where(blend < (0.26 if isolated else 0.085), clean, direct)
            band = torch.where(blend < 0.10, full.expand_as(band), band)
            band = torch.where(blend > 0.947, direct, band)
            # Mono or narrow stages, swapped stereo pairs, keyboard leakage.
            band = band + torch.where(draw() < 0.23, x[:, 4:5] * draw(), 0.0)
            direction = torch.where(draw() > 0.5, 1.0, -1.0)
            width = torch.where(draw() < 0.10, 0.0, 0.87 + 0.26 * draw()) * direction

            def spatial(y):
                center = y.mean(1, keepdim=True)
                return center + width * (y - center)

            direct = spatial(direct)
            band = spatial(band)
            if focus:
                truth = torch.cat([spatial(truth[:, :2]), spatial(truth[:, 2:])], 1)
        if isolated:
            features = self.stereo(self.raw(direct))
        else:
            source = torch.cat([band, direct, full], 1)
            if self.phase:
                y, phase, trans = self.observed(source)
            else:
                y = self.raw(source)
            mono = y[:, 4]
            mono = (
                mono * (500 / (mono.amax((1, 2, 3), keepdim=True) + 1.0e-5))
            ).log1p() * 0.5 - 1
            features = torch.cat(
                [self.stereo(y[:, :2]), self.stereo(y[:, 2:4]), mono], 1
            )
            if self.phase:
                features = torch.cat([features, phase, trans], 1)
        if augment:
            atten = F.interpolate(
                torch.rand((size, 3, 8, 12), device="cuda"),
                scale_factor=(16, 24),
                mode="bilinear",
            )
            depth = torch.rand((size, 3, 1, 1), device="cuda").pow(3) * 0.55
            for j in range(1 if isolated else 3):
                region = features[:, 4 * j : 4 * j + 2]
                region.sub_((1 + region) * depth[:, j : j + 1] * atten[:, j : j + 1])
            if not isolated:
                # Train the model to ignore individual missing views.
                missing = draw().unsqueeze(-1)
                features[:, 4:8] *= missing > 0.084
                features[:, 8:10] *= missing < 0.926
                if self.phase:
                    features[:, 14:] *= missing < 0.926
                    features[:, 10:] *= draw().unsqueeze(-1) > 0.06
        target = self.raw(truth)[:, :, 0].view(size, 2, 2, 128, 288).mean(2)
        mask = target[:, 0].square() / (target.square().sum(1) + 1e-9)
        level = target.sum(1)
        power = torch.log1p(
            level * (500 / (level.amax((1, 2), keepdim=True) + 1e-5))
        ).square()
        if not focus:
            return features.contiguous(memory_format=torch.channels_last), mask, power
        fx_mask, return_level = self.eligibility(
            band - direct, truth[:, :2] + truth[:, 2:] - direct
        )
        # Equalise both training objectives, even on a quiet effects bus.
        return_level = return_level * (
            power.mean() * 0.57 / return_level.mean().clamp_min(0.02)
        )
        return (
            features.contiguous(memory_format=torch.channels_last),
            torch.stack([mask, fx_mask], 1),
            torch.stack([power, return_level], 1),
        )


class Exercises(torch.utils.data.Dataset):
    def __init__(self, folder, total, batch, steps, seed):
        if total <= 384 or total % 48 or batch <= 0 or 48 % batch:
            raise ValueError("Use full 48-item blocks, reserving eight for validation")
        self.folder = folder
        # Read each block in one pass to keep the working set bounded.
        rng = np.random.default_rng(seed)
        self.order = []
        while len(self.order) < steps:
            for block in rng.permutation(np.arange(384, total, 48)):
                for ids in rng.permutation(48).reshape(-1, batch):
                    self.order.append((block, ids))
        self.order = self.order[:steps]

    def get(self, block, ids):
        path = self.folder / str(block)
        x = np.load(path.with_suffix(".npy"), mmap_mode="r")[ids]
        with np.load(path.with_suffix(".npz")) as data:
            y = data["y"][ids].astype("f")
        return torch.from_numpy(x.copy()), torch.from_numpy(y)

    def __len__(self):
        return len(self.order)

    def __getitem__(self, j):
        return self.get(*self.order[j])


def train(a):
    torch.manual_seed(9215)
    torch.backends.cudnn.allow_tf32 = True
    torch.set_float32_matmul_precision("high")
    if a.isolated:
        net = Parts()
        net.load_state_dict(torch.load(a.source, weights_only=True, map_location="cpu"))
    else:
        net = Views(a.focus)
        net.transfer(a.source)
    pretrained = {id(p) for p in net.parameters()}
    if a.expanded:
        teacher = (
            copy.deepcopy(net)
            .eval()
            .requires_grad_(False)
            .cuda()
            .to(memory_format=torch.channels_last)
        )
        net.expand(a.phase)
    net.cuda().to(memory_format=torch.channels_last)
    ema = copy.deepcopy(net).eval().requires_grad_(False)
    if a.focus:
        head = (
            [p for p in net.parameters() if id(p) not in pretrained]
            if a.expanded
            else list(net.reconstruct[-1].parameters())
        )
        names = {id(v) for v in head}
        opt = torch.optim.AdamW(
            [
                {"params": [v for v in net.parameters() if id(v) not in names]},
                {"params": head},
            ],
            lr=0.00022,
            weight_decay=0.012,
            fused=True,
        )
    else:
        opt = torch.optim.AdamW(
            net.parameters(), lr=0.00022, weight_decay=0.012, fused=True
        )
    spec = Features(a.phase).cuda()
    dataset = Exercises(a.input, a.limit, a.batch, a.steps, 3541 + a.start)
    completed = 0
    progress = Path(a.name + ".last.pt")
    if a.resume and progress.is_file():
        state = torch.load(progress, map_location="cpu", weights_only=True)
        if state["settings"] != {k: str(v) for k, v in vars(a).items()}:
            raise ValueError("Use a new name for a different training run")
        net.load_state_dict(state["net"])
        ema.load_state_dict(state["ema"])
        opt.load_state_dict(state["opt"])
        torch.cuda.set_rng_state(state["random"])
        completed = state["step"]
        del dataset.order[:completed]
        del state
    batches = torch.utils.data.DataLoader(
        dataset, batch_size=None, pin_memory=True, num_workers=3
    )

    def prep(batch, training):
        data, y = batch
        x, mask, weight = spec(
            data.cuda(non_blocking=True).float() / 32768, training, a.focus, a.isolated
        )
        return x, y.cuda(non_blocking=True), mask, weight

    valid = [prep(dataset.get(48 * k, slice(0, a.batch)), False) for k in range(8)]
    pos = torch.tensor([11, 4, 6, 1, 11, 4, 11, 4], device="cuda").view(1, -1, 1, 1)
    weights = torch.tensor([1, 0.5, 0.45, 0, 1, 0.45, 1, 0.45], device="cuda").view(
        1, -1, 1, 1
    )
    t0 = time.monotonic()

    @torch.no_grad()
    def test(x, y, mask, power):
        out, raw = ema(x)

        def peaks(z, p):
            return (
                (z == F.max_pool2d(z, (7, 1), stride=1, padding=(3, 0))) & (z > p)
            ).float()

        truth = peaks(y[:, [0, 4, 6]], 0.6)
        picked = peaks(out[:, [0, 4, 6]].sigmoid(), 0.85)
        hit = picked * F.max_pool2d(truth, (5, 1), stride=1, padding=(2, 0))
        err = (8.5 * out[:, 3].sigmoid() - 4.25 - y[:, 3]).abs() * y[:, 2]
        return torch.cat(
            [torch.stack([v[:, 0].sum(), v[:, 1:].sum()]) for v in (truth, picked, hit)]
            + [
                torch.stack(
                    [
                        err.sum(),
                        y[:, 2].sum(),
                        ((raw.sigmoid() - mask).abs() * power).sum(),
                        power.sum(),
                    ]
                )
            ]
        )

    def report(i, loss):
        n, m, p, q, t, u, z, b, d, e = (
            torch.stack([test(*v) for v in valid]).sum(0).tolist()
        )
        print(
            f"{i + a.start} {time.monotonic() - t0:.1f}s loss {loss:.4f} combined F1 {2 * t / (n + p):.4f} roles F1 {2 * u / (m + q):.4f} P {u / max(q, 1):.4f} R {u / m:.4f} bend {100 * z / b:.1f} mask {d / e:.4f} mem {torch.cuda.max_memory_allocated() // 2**20}",
            flush=True,
        )

    report(completed, 0)
    if completed == a.steps:
        torch.save(ema.state_dict(), f"{a.name}-{a.start + completed}.pt")
    for j, batch in enumerate(batches, completed + 1):
        x, y, mask, power = prep(batch, True)
        opt.param_groups[0]["lr"] = 0.000026 + a.rate * min(1, j / 195) * (
            0.5 + 0.5 * math.cos(math.pi * j / a.steps)
        )
        if a.focus:
            opt.param_groups[1]["lr"] = opt.param_groups[0]["lr"] * (
                (3.4 + 1.6 * max(0.0, 1 - j / 5500))
                if a.expanded
                else min(11, 1.4 + 1800 / max(1, j))
            )
        opt.zero_grad(set_to_none=True)
        with torch.autocast("cuda", dtype=torch.bfloat16):
            z, m = net(x)
            diff = F.smooth_l1_loss(
                8.5 * z[:, 3].float().sigmoid() - 4.25,
                y[:, 3],
                reduction="none",
                beta=0.135,
            )
            contour = (
                (0.105 if a.expanded else 0.078)
                * (diff * (1 + 3 * y[:, 2]) * y[:, 1]).sum()
                / y[:, 1].sum().clamp(min=1)
            )
            labels = y.clone()
            labels[:, 3] = 0
            positive = F.binary_cross_entropy_with_logits(
                z, labels, pos_weight=pos, reduction="none"
            )
            attack = (positive * weights).sum(1).mean()
            split = (
                F.binary_cross_entropy_with_logits(m, mask, reduction="none") * power
            ).sum() / power.sum().clamp(min=1)
            if a.focus or a.isolated:
                # Penalize missing a light stroke between two louder strokes.
                target = labels[:, [0, 4, 6]]
                confidence = z[:, [0, 4, 6]].sigmoid()
                error = (target - confidence).abs()
                focus = (error.square() * (1 + 10 * target)).sum(1).mean()
                loss = (
                    contour
                    + attack
                    + (0.56 if a.expanded else 0.48) * focus
                    + (0.46 if a.expanded else 0.37) * split
                )
            else:
                loss = contour + attack + 0.26 * split
            if a.expanded:
                # Keep the original supervision for loud distorted tones and
                # single-instrument passages with a frozen previous model.
                with torch.no_grad():
                    ref, tf = teacher(
                        x[:, :10].contiguous(memory_format=torch.channels_last)
                    )
                    soft = ref.float().sigmoid()
                    active = soft[:, 1]
                    band_ref = tf.float().sigmoid()
                    known = F.max_pool2d(
                        labels[:, [1, 5, 7]], (3, 1), stride=1, padding=(1, 0)
                    )
                    moves = labels[:, 2].amax(2, keepdim=True).amax(1, keepdim=True)
                    # Dampen adaptation where the old teacher already explains the part.
                    agree = (known * soft[:, [1, 5, 7]]).sum((1, 2, 3)) / known.sum(
                        (1, 2, 3)
                    ).clamp_min(1)
                    scale = (
                        torch.clamp(1.15 * (agree - 0.42), 0.08, 0.78)
                        + 0.55 * moves.flatten()
                    )
                delta = F.binary_cross_entropy_with_logits(
                    z.float(), soft, reduction="none"
                )
                note = (delta * weights * (1 + 2 * soft)).sum(1).mean((1, 2))
                reg = (active * (z[:, 3].float().sigmoid() - soft[:, 3]).abs()).sum(
                    (1, 2)
                ) / active.sum((1, 2)).clamp_min(1)
                prior = F.binary_cross_entropy_with_logits(
                    m.float(), band_ref, reduction="none"
                )
                parts = (prior * power).flatten(1).sum(1) / power.flatten(1).sum(
                    1
                ).clamp_min(1)
                loss = (
                    loss
                    + a.stability * ((note + 0.20 * parts + reg * 0.65) * scale).mean()
                )
        loss.backward()
        torch.nn.utils.clip_grad_norm_(net.parameters(), 2)
        opt.step()
        with torch.no_grad():
            torch._foreach_lerp_(
                list(ema.parameters()), list(net.parameters()), max(0.013, 2 / (j + 2))
            )
            for first, last in zip(ema.buffers(), net.buffers()):
                first.copy_(last)
        if j % 250 == 0 or j in (10, 50, 100, a.steps):
            report(j, loss.item())
            if not math.isfinite(loss.item()):
                raise ValueError("Non-finite training loss")
        if a.resume and (j % 250 == 0 or j == a.steps):
            tmp = progress.with_suffix(".tmp")
            torch.save(
                {
                    "settings": {k: str(v) for k, v in vars(a).items()},
                    "net": net.state_dict(),
                    "ema": ema.state_dict(),
                    "opt": opt.state_dict(),
                    "random": torch.cuda.get_rng_state(),
                    "step": j,
                },
                tmp,
            )
            os.replace(tmp, progress)
        if j % 1000 == 0 or j == a.steps:
            torch.save(ema.state_dict(), f"{a.name}-{a.start + j}.pt")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("source", type=Path)
    parser.add_argument("--name", default="views")
    parser.add_argument("--input", default=Path("studio"), type=Path)
    parser.add_argument("--limit", default=24000, type=int)
    parser.add_argument("--steps", default=8000, type=int)
    parser.add_argument("--batch", default=12, type=int)
    parser.add_argument("--rate", default=0.00022, type=float)
    parser.add_argument("--start", default=0, type=int)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument(
        "--isolated",
        action="store_true",
        help="Adapt the four-channel model to the separated guitar alone",
    )
    mode.add_argument(
        "--focus",
        action="store_true",
        help="Use the dynamics curriculum and auxiliary effects loss",
    )
    parser.add_argument(
        "--resume",
        action="store_true",
        help="Save optimizer state and resume an interrupted run",
    )
    parser.add_argument(
        "--expanded",
        action="store_true",
        help="Refine on paired performances with a frozen teacher",
    )
    parser.add_argument("--stability", type=float, default=0.39)
    parser.add_argument(
        "--phase",
        action="store_true",
        help="Add six phase-difference channels to the expanded model",
    )
    args = parser.parse_args()
    if args.expanded and not args.focus:
        parser.error("--expanded requires --focus")
    if args.phase and not args.expanded:
        parser.error("--phase requires --expanded")
    train(args)
