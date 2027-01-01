"""Joint training on independently generated guitar layers."""

import copy
import math
import os
import time

import torch
from duets import Duets
from parts import Parts, Stereo
from torch.nn import functional as F


class Data(torch.utils.data.Dataset):
    def __init__(self, seed, length):
        self.seed = seed
        self.length = length
        self.bank = Duets()

    def __len__(self):
        return self.length

    def __getitem__(self, index):
        return self.bank.create(self.seed + index)


def run():
    torch.manual_seed(8319)
    torch.backends.cudnn.allow_tf32 = True
    torch.set_float32_matmul_precision("high")
    print(torch.__version__, torch.cuda.get_device_name())
    b = 12
    total = int(os.getenv("COUNT", "36000"))
    start = int(os.getenv("BEGIN", "0"))
    prefix = os.getenv("RUN", "parts")
    net = Parts()
    if start:
        net.load_state_dict(
            torch.load(f"{prefix}-{start}.pt", weights_only=True, map_location="cpu")
        )
    else:
        net.init_weights()
    net.cuda().to(memory_format=torch.channels_last)
    print(sum(w.numel() for w in net.parameters()), flush=True)
    spec = Stereo().cuda()
    opt = torch.optim.AdamW(net.parameters(), lr=0.0008, weight_decay=0.01, fused=True)
    ema = copy.deepcopy(net).eval()
    ema.requires_grad_(False)

    def inputs(batch, train):
        audio, labels = (a.cuda(non_blocking=True) for a in batch)
        features, mask, power = spec(audio)
        if train:
            # Low-resolution losses simulate soft separation artifacts.
            atten = torch.rand((b, 1, 16, 18), device="cuda")
            depth = torch.rand((b, 1, 1, 1), device="cuda")
            damp = F.interpolate(atten, scale_factor=(8, 16), mode="bilinear")
            features[:, :2] -= (1 + features[:, :2]) * damp * depth.pow(3) * 0.84
        return (
            features.contiguous(memory_format=torch.channels_last),
            labels,
            mask,
            power,
        )

    valid = [
        inputs(x, False)
        for x in torch.utils.data.DataLoader(
            Data(28900403, 12 * b), batch_size=b, num_workers=3
        )
    ]
    data = torch.utils.data.DataLoader(
        Data(6741009 + start * b, (total - start) * b),
        batch_size=b,
        num_workers=7,
        pin_memory=True,
    )
    pos = torch.tensor([14, 4, 6, 1, 12, 4, 12, 4], device="cuda").view(1, -1, 1, 1)
    weight = torch.tensor(
        [1, 0.5, 0.48, 0, 0.86, 0.45, 0.86, 0.45], device="cuda"
    ).view(1, -1, 1, 1)
    t0 = time.monotonic()

    @torch.no_grad()
    def diagnostics(features, y, mask, power):
        out, raw = ema(features)

        def peaks(z, p):
            return (
                (z == F.max_pool2d(z, (7, 1), stride=1, padding=(3, 0))) & (z > p)
            ).float()

        truth = peaks(y[:, [0, 4, 6]], 0.6)
        pred = peaks(out[:, [0, 4, 6]].sigmoid(), 0.86)
        hit = pred * F.max_pool2d(truth, (5, 1), stride=1, padding=(2, 0))
        err = (8.5 * out[:, 3].sigmoid() - 4.25 - y[:, 3]).abs() * y[:, 2]
        return torch.cat(
            [torch.stack([x[:, 0].sum(), x[:, 1:].sum()]) for x in [truth, pred, hit]]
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

    stop = int(os.getenv("STOP", total))
    for step, batch in enumerate(data, start + 1):
        opt.param_groups[0]["lr"] = 0.000052 + float(
            os.getenv("RATE", "0.00072")
        ) * min(1, (step - start) / 360) * (
            0.5 + 0.5 * math.cos(math.pi * (step - start) / (total - start))
        )
        x, y, mask, power = inputs(batch, True)
        opt.zero_grad(set_to_none=True)
        with torch.autocast("cuda", dtype=torch.bfloat16):
            z, m = net(x)
            diff = F.smooth_l1_loss(
                8.5 * z[:, 3].float().sigmoid() - 4.25,
                y[:, 3],
                reduction="none",
                beta=0.16,
            )
            pitch = (
                0.069
                * (diff * (1 + 3 * y[:, 2]) * y[:, 1]).sum()
                / y[:, 1].sum().clamp(min=1)
            )
            labels = y.clone()
            labels[:, 3] = 0
            notes = (
                (
                    F.binary_cross_entropy_with_logits(
                        z, labels, pos_weight=pos, reduction="none"
                    )
                    * weight
                )
                .sum(1)
                .mean()
            )
            mix = (
                F.binary_cross_entropy_with_logits(m, mask, reduction="none") * power
            ).sum() / power.sum().clamp(min=1)
            loss = pitch + notes + 0.22 * mix
        loss.backward()
        torch.nn.utils.clip_grad_norm_(net.parameters(), 2)
        opt.step()
        with torch.no_grad():
            torch._foreach_lerp_(
                list(ema.parameters()),
                list(net.parameters()),
                max(0.012, 2 / (step - start + 2)),
            )
            for a, c in zip(ema.buffers(), net.buffers()):
                a.copy_(c)
        if step % 250 == 0 or step - start in (1, 20, 100) or step in (total, stop):
            mix_n, dual_n, mix_p, dual_p, mix_h, dual_h, cents, bends, delta, level = (
                torch.stack([diagnostics(*v) for v in valid]).sum(0).tolist()
            )
            print(
                f"{step} {time.monotonic() - t0:.2f}s loss {loss.item():.4f} P {mix_h / max(1, mix_p):.3f} R {mix_h / max(1, mix_n):.3f} parts P {dual_h / max(1, dual_p):.3f} R {dual_h / max(1, dual_n):.3f} bend {100 * cents / max(1, bends):.1f} mask {delta / max(1, level):.3f} mem {torch.cuda.max_memory_allocated() // 2**20}",
                flush=True,
            )
            if not math.isfinite(loss.item()):
                raise ValueError("non-finite loss")
            if step % 1000 == 0 or step in (total, stop):
                torch.save(ema.state_dict(), f"{prefix}-{step}.pt")
        if step >= stop:
            break


if __name__ == "__main__":
    run()
