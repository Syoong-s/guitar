"""Generate and separate training mixtures locally using the shipped separator.
No access to the music library, benchmarks, extracted recordings or scores.
"""

import argparse
import time
from pathlib import Path

import numpy as np
import onnxruntime as ort
import torch
from duets import Duets
from dynamics import Dynamics
from signals import N, norm, sr
from torch.nn import functional as F

LENGTH = 343980
TILE = 3


class Studio(Duets):
    def band(self, rng):
        u, i, r, choose = rng.uniform, rng.integers, rng.random, rng.choice
        beat = int(u(0.315, 0.83) * sr)
        start = i(-beat, beat // 2)
        out = np.zeros((2, N), "f4")
        for part in (
            "electric-bass-YR",
            "synthesizer-percussion",
            choose(
                [
                    "fm-piano1",
                    "upright-piano-KW",
                    "old-piano-FB",
                    "synth-brass-2",
                    "synth-strings-1",
                    "synth-pad-choir",
                ]
            ),
        ):
            if r() < 0.22:
                continue
            sounds = self.other[part]
            drums = part == "synthesizer-percussion"
            bass = part == "electric-bass-YR"
            arp = not (drums or bass) and r() < 0.52
            step = beat // 2 if drums or arp or r() < 0.31 else beat
            pan = u(-0.14, 0.14) if drums or bass else u(-0.86, 0.86)
            track = np.zeros(N, "f4")
            rhythm = i(0, len(sounds), 4)
            for j, first in enumerate(range(start, N, step)):
                if drums and r() < 0.29:
                    continue
                count = 1 if bass or drums or arp else i(1, 5)
                for _ in range(count):
                    k, wav = sounds[rhythm[j % 4] if drums else i(len(sounds))]
                    delta = u(-1.4, 1.4)
                    if not (drums or bass):
                        target = i(35, 81)
                        k, wav = min(sounds, key=lambda e: abs(e[0] - target))
                        delta += target - k
                    pos = first + i(-83, 126)
                    rate = 2 ** (delta / 12)
                    n = min(
                        N - pos,
                        int((len(wav) - 2) / rate),
                        int(step * u(0.6, 1.8 if bass else 3.7)),
                    )
                    if n <= max(0, -pos) + 180:
                        continue
                    v = self.samples[:n] * rate
                    m = v.astype(np.int32)
                    x = wav[m] + (v - m).astype("f4") * (wav[m + 1] - wav[m])
                    x[-180:] *= np.linspace(1, 0, 180)
                    track[max(0, pos) : pos + n] += x[max(0, -pos) :] * u(0.38, 1.25)
            out += self.space(norm(track), pan, rng) * 10 ** u(-0.65, 0.26)
        if r() < 0.57:
            # A non-string, sliding, vibrato-rich harmonic source.
            part = np.zeros(N, "f4")
            pos = 0
            k = i(45, 70)
            while pos < N:
                n = min(N - pos, i(sr // 8, sr))
                t = self.seconds[:n]
                next_note = np.clip(k + i(-7, 8), 42, 78)
                cents = (k - next_note) * np.maximum(0, 1 - t * u(6, 29)) + np.sin(
                    t * u(23, 40)
                ) * u(0.07, 0.45)
                phi = np.cumsum(
                    (2 * np.pi * 440 / sr) * np.exp2((next_note - 69 + cents) / 12)
                )
                v = np.zeros_like(t)
                for h in range(1, 9):
                    v += np.sin(phi * h + u(-1, 1)) * u(0.4, 1.5) * h**-0.84
                v *= np.minimum(1, t * u(12, 88)) * np.minimum(1, (n / sr - t) * 20)
                part[pos : pos + n] += v * u(0.43, 1.57)
                k = next_note
                pos += n + i(0, sr // 13)
            out += self.space(norm(part), u(-0.2, 0.2), rng) * 10 ** u(-0.75, 0.4)
        return norm(out)

    def draw(self, idx):
        x, y = super().create(29040893 + idx)
        rng = np.random.default_rng(7100324 + idx)
        if rng.random() < 0.055:
            x[:2] = 0
            y[:] = 0
        if rng.random() < 0.86 or not y.any():
            x[2] += self.band(rng) * 10 ** rng.uniform(-0.74, 0.48)
        if rng.random() < 0.113:
            x[:] = x.mean(1, keepdims=True)
        total = x.sum(0)
        x *= rng.uniform(0.48, 0.96) / max(np.max(abs(total)), 0.001)
        return x, y


class DynamicStudio(Dynamics, Studio):
    pass


class Examples(torch.utils.data.Dataset):
    def __init__(self, first, count, dynamics=False):
        self.sim = DynamicStudio() if dynamics else Studio()
        self.first = first
        self.count = count

    def __len__(self):
        return self.count

    def __getitem__(self, i):
        return self.sim.draw(i + self.first)


def converter(src, dst, device):
    # Kaiser-windowed fractional-delay interpolation on the device.
    pos = torch.arange(dst, dtype=torch.float64) * (src / dst)
    scale = min(1, dst / src)
    radius = int(11 / scale) + 1
    k = pos.long()[:, None] + torch.arange(-radius, radius + 1)[None]
    d = (pos[:, None] - k) * scale
    window = torch.special.i0(6 * torch.sqrt((1 - (d / 10).square()).clip(0, 1)))
    w = torch.where(abs(d) > 10, 0.0, window * torch.sinc(d))
    w = (w / w.sum(-1, keepdim=True)).to(device, dtype=torch.float32)
    k = k.clamp(0, src - 1).to(device)

    def resample(x):
        return (x[..., k] * w).sum(-1)

    return resample


class Separator:
    """The same planar STFT and fixed 7.8 s windows as HybridBlock."""

    def __init__(self):
        model = (
            Path(__file__).resolve().parents[2]
            / "src/FretStudio/Assets/htdemucs_6s.onnx"
        )
        opts = ort.SessionOptions()
        opts.intra_op_num_threads = 1
        opts.log_severity_level = 3
        self.session = ort.InferenceSession(
            str(model),
            sess_options=opts,
            providers=[
                (
                    "CUDAExecutionProvider",
                    {"cudnn_conv_algo_search": "HEURISTIC", "use_tf32": "0"},
                )
            ],
        )
        if "CUDAExecutionProvider" not in self.session.get_providers():
            raise RuntimeError("Install onnxruntime-gpu with CUDA 12 and cuDNN 9")
        self.hann = torch.hann_window(4096, device="cuda") / 64
        self.n = sr * 78 // 10
        self.pad = (self.n - N * TILE) // 2
        self.up = converter(self.n, LENGTH, "cuda")
        self.down = converter(LENGTH, self.n, "cuda")

    def __call__(self, x):
        m = x.sum(1).transpose(0, 1).reshape(2, -1)
        mix = self.up(F.pad(m, (self.pad, self.pad), "reflect"))[None].contiguous()
        z = F.pad(mix, (1536, 1700), "reflect").unfold(2, 4096, 1024)
        z = torch.fft.rfft(z * self.hann)[..., :2048]
        spectrum = (
            torch.view_as_real(z)
            .permute(0, 1, 4, 3, 2)
            .reshape(1, 4, 2048, 336)
            .contiguous()
        )
        wave = torch.empty((1, 6, 2, LENGTH), device="cuda")
        bands = torch.empty((1, 6, 4, 2048, 336), device="cuda")
        io = self.session.io_binding()
        for name, a in (("mix", mix), ("spectrum", spectrum)):
            io.bind_input(name, "cuda", 0, np.float32, tuple(a.shape), a.data_ptr())
        for name, a in (("wave", wave), ("bands", bands)):
            io.bind_output(name, "cuda", 0, np.float32, tuple(a.shape), a.data_ptr())
        torch.cuda.synchronize()
        self.session.run_with_iobinding(io)
        io.synchronize_outputs()
        wave = wave[0, [4, 2, 5]].view(6, -1)
        z = bands[0, [4, 2, 5]].reshape(6, 2, 2048, 336).permute(0, 3, 2, 1)
        z = torch.view_as_complex(z.contiguous())
        estimate = (
            torch.fft.irfft(F.pad(z, (0, 1)), norm="forward") * self.hann * (2 / 3)
        )
        wave += F.fold(
            estimate.transpose(1, 2), (1, 347136), (1, 4096), stride=(1, 1024)
        )[:, 0, 0, 1536 : 1536 + LENGTH]
        wave = (
            self.down(wave)[:, self.pad : self.pad + TILE * N]
            .reshape(6, TILE, N)
            .transpose(0, 1)
        )
        return torch.cat(
            [
                wave[:, :4],
                wave[:, 4:].mean(1, keepdim=True),
                x.sum(1).mean(1, keepdim=True),
                x[:, 0],
                x[:, 1],
            ],
            1,
        )


def run():
    parser = argparse.ArgumentParser()
    parser.add_argument("--start", type=int, default=0)
    parser.add_argument("--stop", type=int, default=24000)
    parser.add_argument("--dir", default="studio", type=Path)
    parser.add_argument("--dynamics", action="store_true")
    args = parser.parse_args()
    size = 48
    assert args.start % size == args.stop % size == 0 and args.stop > args.start
    args.dir.mkdir(exist_ok=True)
    net = Separator()
    batches = torch.utils.data.DataLoader(
        Examples(args.start, args.stop - args.start, args.dynamics),
        batch_size=TILE,
        num_workers=3,
        pin_memory=True,
    )
    samples, labels = [], []
    t0 = time.perf_counter()
    for j, (x, y) in enumerate(batches, 1):
        w = net(x.cuda())
        if not torch.isfinite(w).all():
            raise RuntimeError("bad separator output")
        samples.append((w * 32768).round().clip(-32768, 32767).short().cpu().numpy())
        labels.append(y.numpy())
        if j * TILE % size == 0:
            name = args.dir / str(args.start + j * TILE - size)
            np.save(name.with_suffix(".npy"), np.concatenate(samples))
            np.savez_compressed(
                name.with_suffix(".npz"), y=np.concatenate(labels).astype(np.float16)
            )
            samples.clear()
            labels.clear()
            elapsed = time.perf_counter() - t0
            if (
                j * TILE % (size * 5) == 0
                or j * TILE <= size * 4
                or j * TILE == args.stop - args.start
            ):
                print(
                    f"{j * TILE + args.start} {elapsed:.1f}s {elapsed / j:.3f}s/block",
                    flush=True,
                )


if __name__ == "__main__":
    run()
