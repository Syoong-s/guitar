import copy
import math
import os
import time

import torch
from enhance import Adversarial
from pickup import Pickup, Spectra
from signals import Probes
from torch.nn import functional as F


class Dataset(torch.utils.data.Dataset):
    def __init__(self, offset, steps):
        self.offset = offset
        self.probes = Adversarial() if os.getenv("HARD") else Probes()
        self.probes.expressive = bool(os.getenv("CURVE"))
        self.steps = steps

    def __len__(self):
        return self.steps

    def __getitem__(self, i):
        return self.probes.create(i + self.offset)


def run():
    torch.manual_seed(2631)
    torch.backends.cudnn.allow_tf32 = True
    torch.set_float32_matmul_precision("high")
    print(torch.__version__, torch.cuda.get_device_name())
    b = 12
    total = int(os.getenv("COUNT", "10500"))
    start = int(os.getenv("BEGIN", "0"))
    net = Pickup().cuda().to(memory_format=torch.channels_last)
    spec = Spectra().cuda()
    opt = torch.optim.AdamW(net.parameters(), lr=0.0015, weight_decay=0.01, fused=True)
    if start:
        net.load_state_dict(torch.load(f"model-{start}.pt", weights_only=True))
    curve = bool(os.getenv("CURVE"))
    if curve and start <= 25500:
        with torch.no_grad():
            net.head[-1].weight[3:] = 0
            net.head[-1].bias[3:] = 0
    print(sum(p.numel() for p in net.parameters()), flush=True)
    val = iter(
        torch.utils.data.DataLoader(
            Dataset(18775500, 8 * b), batch_size=b, num_workers=3
        )
    )
    valid = [
        (spec(x.cuda()).contiguous(memory_format=torch.channels_last), y.cuda())
        for x, y in val
    ]
    data = iter(
        torch.utils.data.DataLoader(
            Dataset(93170 + start * b, (total - start) * b),
            batch_size=b,
            num_workers=7,
            pin_memory=True,
        )
    )
    start_time = time.monotonic()
    ema = copy.deepcopy(net).eval()
    for w in ema.parameters():
        w.requires_grad = False
    pos = torch.tensor([16.0, 4.0, 6.0, 3.0], device="cuda").view(1, 4, 1, 1)
    weight = torch.tensor([1.0, 0.45, 0.28, 0.15], device="cuda").view(1, 4, 1, 1)
    stop = int(os.getenv("STOP", total))
    for step, (x, y) in enumerate(data, start + 1):
        lr = 0.00008 + (
            0
            if curve and start > 25500
            else 0.00059
            if curve
            else 0.00088
            if start
            else 0.00150
        ) * min(1.0, (step - start) / 220) * (
            0.5 + 0.5 * math.cos(math.pi * (step - start) / (total - start))
        )
        opt.param_groups[0]["lr"] = lr
        x = spec(x.cuda(non_blocking=True)).contiguous(
            memory_format=torch.channels_last
        )
        y = y.cuda(non_blocking=True)
        opt.zero_grad(set_to_none=True)
        with torch.autocast("cuda", dtype=torch.bfloat16):
            z = net(x)
            if curve:
                loss = (
                    (
                        F.binary_cross_entropy_with_logits(
                            z[:, :3], y[:, :3], pos_weight=pos[:, :3], reduction="none"
                        )
                        * weight[:, :3]
                    )
                    .sum(1)
                    .mean()
                )
                err = F.smooth_l1_loss(
                    6 * z[:, 3].float().sigmoid() - 3,
                    y[:, 3],
                    reduction="none",
                    beta=0.19,
                )
                loss += (
                    0.058
                    * ((1 + 3 * y[:, 2]) * err * y[:, 1]).sum()
                    / y[:, 1].sum().clamp(min=1)
                )
            else:
                loss = (
                    (
                        F.binary_cross_entropy_with_logits(
                            z, y, pos_weight=pos, reduction="none"
                        )
                        * weight
                    )
                    .sum(1)
                    .mean()
                )
        loss.backward()
        torch.nn.utils.clip_grad_norm_(net.parameters(), 2.0)
        opt.step()
        with torch.no_grad():
            alpha = max(0.015, 2 / (step - start + 2))
            torch._foreach_lerp_(list(ema.parameters()), list(net.parameters()), alpha)
            for u, v in zip(ema.buffers(), net.buffers()):
                u.copy_(v)
        if step % 200 == 0 or step in (1, 20, 60, 100, total, stop):
            with torch.no_grad():

                def metric(x, y):
                    y = y[:, 0].unsqueeze(1)
                    a = ema(x)[:, 0].unsqueeze(1).sigmoid()

                    def peaks(a, threshold):
                        return (
                            (F.max_pool2d(a, (7, 1), stride=1, padding=(3, 0)) == a)
                            & (a >= threshold)
                        ).float()

                    def dilate(a):
                        return F.max_pool2d(a, (5, 1), stride=1, padding=(2, 0))

                    ref = peaks(y, 0.59)
                    pred = peaks(a, 0.60)
                    return torch.stack(
                        [
                            pred.sum(),
                            ref.sum(),
                            (pred * dilate(ref)).sum(),
                            (ref * dilate(pred)).sum(),
                        ]
                    )

                pred, ref, m, n = (
                    torch.stack([metric(a, bx) for a, bx in valid]).sum(0).tolist()
                )
                print(
                    step,
                    f"{time.monotonic() - start_time:.3f} sec {loss.item():.4f} loss "
                    f"P {m / max(pred, 1):.4f} R {n / max(ref, 1):.4f} "
                    f"pred {pred:.0f} ref {ref:.0f} "
                    f"mem {torch.cuda.max_memory_allocated() // 2**20}",
                    flush=True,
                )
                if step % 1000 == 0 or step in (total, stop):
                    torch.save(ema.state_dict(), f"model-{step}.pt")
        if step >= stop:
            break


if __name__ == "__main__":
    run()
