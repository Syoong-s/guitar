"""Train the audible pitch tracker on generated gestures and isolated notes."""

import argparse
import copy
import math
import time

import torch
import torch.nn.functional as F
from phrasing import Phrases
from pickup import Spectra
from tracking import Tracking


class Dataset(torch.utils.data.Dataset):
    def __init__(self, start, count, exposed=False, players=False, electric=False):
        self.start = start
        self.n = count
        self.examples = Phrases()
        self.examples.exposed = exposed
        if players:
            from players import Players

            self.examples.players = Players(electric == "both")
        if electric:
            from electric import Strings

            self.examples.electric = Strings("P2" if electric == "first" else None)

    def __len__(self):
        return self.n

    def __getitem__(self, i):
        return self.examples.create(self.start + i)


def loss(logits, y):
    binary = F.binary_cross_entropy_with_logits
    attack = binary(logits[:, 0], y[:, 0], pos_weight=logits.new_tensor(14.0))
    ring = binary(logits[:, 1], y[:, 1], pos_weight=logits.new_tensor(3.7))
    motion = binary(logits[:, 2], y[:, 2], pos_weight=logits.new_tensor(6.0))
    shift = F.smooth_l1_loss(
        8.5 * (logits[:, 3].sigmoid() - 0.5), y[:, 3], reduction="none", beta=0.14
    )
    shift = ((1 + 2 * y[:, 2]) * shift * y[:, 1]).sum() / y[:, 1].sum().clamp(min=1)
    delay = F.smooth_l1_loss(
        4 * (logits[:, 4].sigmoid() - 0.5), y[:, 4], reduction="none", beta=0.26
    )
    delay = (delay * y[:, 0]).sum() / y[:, 0].sum().clamp(min=1)
    pitch = binary(logits[:, 5:10], y[:, 5:10], pos_weight=logits.new_tensor(8.0))
    total = (
        attack
        + 0.60 * ring
        + 0.25 * motion
        + 0.078 * shift
        + 0.052 * delay
        + 1.4 * pitch
    )
    if logits.shape[1] > 10:
        labels = y[:, 10].long()
        strings = F.nll_loss(
            logits[:, 10:].clamp_min(1e-8).log(),
            labels - 1,
            ignore_index=-1,
            reduction="sum",
        )
        total += 0.08 * strings / (labels > 0).sum().clamp(min=1)
    return total


def check(net, valid):
    out = torch.cat([net(x) for x, _ in valid]).sigmoid()
    y = torch.cat([v for _, v in valid])

    def maxima(v, threshold):
        return (F.max_pool2d(v, (7, 1), 1, padding=(3, 0)) == v) & (v >= threshold)

    def close(v):
        return F.max_pool2d(v.float(), (5, 1), 1, padding=(2, 0)) > 0.5

    a = maxima(out[:, :1], 0.75)
    b = maxima(y[:, :1], 0.50)
    precision = (a & close(b)).sum() / a.sum().clamp(min=1)
    recall = (b & close(a)).sum() / b.sum().clamp(min=1)
    f = out[:, 5:10] > 0.72
    g = y[:, 5:] > 0.40
    acc = 2 * (f & g).sum() / (f.sum() + g.sum()).clamp(min=1)
    err = (4 * (out[:, 4] - 0.5) - y[:, 4]).abs()[b[:, 0]].mean() * 20
    return [round(float(v), 4) for v in (precision, recall, acc, err)]


def run(args):
    if args.stop is None:
        args.stop = args.steps
    if not args.start < args.stop <= args.steps:
        raise ValueError("require start < stop <= steps")
    if args.fingering_only and not args.electric:
        raise ValueError("fingering-only requires --electric")
    torch.manual_seed(1949 + args.start)
    torch.backends.cudnn.allow_tf32 = True
    torch.set_float32_matmul_precision("high")
    print(torch.__version__, torch.cuda.get_device_name(), args, flush=True)
    net = Tracking(bool(args.electric))
    if args.start:
        state = torch.load(
            f"tracking-{args.start}.pt", map_location="cpu", weights_only=True
        )
        missing, extra = net.load_state_dict(state, strict=not args.fingering_only)
        if extra or any(not x.startswith("fingering.") for x in missing):
            raise ValueError("unexpected checkpoint")
    else:
        net.initialize()
    net = net.cuda().to(memory_format=torch.channels_last)
    if args.fingering_only:
        net.eval().requires_grad_(False)
        net.fingering.train().requires_grad_(True)
    ema = copy.deepcopy(net).eval().requires_grad_(False)
    if args.electric and not args.fingering_only:
        body = [v for k, v in net.named_parameters() if not k.startswith("fingering.")]
        opt = torch.optim.AdamW(
            [{"params": body}, {"params": net.fingering.parameters(), "factor": 2.4}],
            lr=args.rate,
            fused=True,
        )
    else:
        opt = torch.optim.AdamW(net.parameters(), lr=args.rate, fused=True)
    print("parameters", sum(p.numel() for p in net.parameters()), flush=True)
    b = args.batch
    spectra = Spectra().cuda()

    def features(wave):
        return spectra(wave.cuda(non_blocking=True)).contiguous(
            memory_format=torch.channels_last
        )

    tests = torch.utils.data.DataLoader(
        Dataset(24102050, b * 10), batch_size=b, num_workers=3
    )
    valid = [(features(w), y.cuda()) for w, y in tests]
    data = torch.utils.data.DataLoader(
        Dataset(
            5910000 + args.start * b,
            (args.stop - args.start) * b,
            args.exposed,
            args.players,
            args.electric,
        ),
        batch_size=b,
        num_workers=args.workers,
        pin_memory=True,
    )
    start = time.monotonic()
    for step, (w, y) in enumerate(data, args.start + 1):
        frac = (step - args.start) / (args.steps - args.start)
        rate = (
            args.rate
            * min(1, (step - args.start) / 220)
            * (0.12 + 0.44 * (1 + math.cos(math.pi * frac)))
        )
        for group in opt.param_groups:
            group["lr"] = rate * group.get("factor", 1.0)
        x = features(w)
        y = y.cuda(non_blocking=True)
        opt.zero_grad(set_to_none=True)
        with torch.autocast("cuda", dtype=torch.bfloat16):
            z = net(x)
        value = loss(z.float(), y)
        value.backward()
        torch.nn.utils.clip_grad_norm_(net.parameters(), 2.0)
        opt.step()
        with torch.no_grad():
            alpha = max(0.012, 2 / (step - args.start + 2))
            torch._foreach_lerp_(list(ema.parameters()), list(net.parameters()), alpha)
            for f, h in zip(ema.buffers(), net.buffers()):
                f.copy_(h)
            if (
                step % 250 == 0
                or step - args.start in [1, 30, 100]
                or step == args.stop
            ):
                print(
                    step,
                    round(time.monotonic() - start, 1),
                    round(float(value), 5),
                    *check(ema, valid),
                    flush=True,
                )
            if step % 1000 == 0 or step == args.stop:
                torch.save(ema.state_dict(), f"tracking-{step}.pt")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--start", type=int, default=0)
    parser.add_argument("--exposed", action="store_true")
    parser.add_argument("--players", action="store_true")
    parser.add_argument("--electric", choices=("first", "both"))
    parser.add_argument("--fingering-only", action="store_true")
    parser.add_argument("--steps", type=int, default=32000)
    parser.add_argument(
        "--stop", type=int, help="Stop early without shortening the cosine schedule."
    )
    parser.add_argument("--rate", type=float, default=0.00069)
    parser.add_argument("--workers", type=int, default=7)
    parser.add_argument("--batch", type=int, default=12)
    run(parser.parse_args())
