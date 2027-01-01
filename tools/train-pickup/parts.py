"""Stereo harmonic analysis and simultaneous time-frequency assignment."""

import torch
import torch.nn.functional as F
from pickup import Attention, P, Pickup, Residual, Spectra, layer
from torch import nn


class Stereo(Spectra):
    def raw(self, x):
        z = F.pad(x, (1024, 704)).unfold(-1, 2048, 320)
        y = torch.fft.rfft(z.unsqueeze(-3) * self.win[:, None, :]).abs()
        return (
            y.index_select(-1, self.index) * (1 - self.w)
            + y.index_select(-1, self.index + 1) * self.w
        )

    def forward(self, x):
        m = self.raw(x.sum(1))
        mid = m.mean(1)
        gain = 500 / (mid.amax((1, 2, 3), keepdim=True) + 1.0e-5)
        side = (m[:, 1] - m[:, 0]) * gain / (2 * mid * gain + 2)
        features = torch.cat([0.5 * torch.log1p(mid * gain) - 1, side], 1)
        # Supervise the mask with the isolated parts, never with a threshold
        # on pitch. Ignore bins occupied only by non-guitar instruments.
        e = (
            self.raw(x[:, :2].flatten(1, 2))[:, :, 0]
            .view(len(x), 2, 2, 128, 288)
            .mean(2)
        )
        target = e[:, 0].square() / (e.square().sum(1) + 1e-9)
        weight = torch.log1p(e.sum(1) * gain[:, 0]).square()
        return features, target, weight


class Parts(Pickup):
    def __init__(self):
        super().__init__()
        self.focus = False
        self.encoder[0] = layer(4, 16, (5, 7), (1, 3))
        self.head[-1] = nn.Conv2d(48, 8, 1)
        self.position = nn.Parameter(torch.randn(1, P, 48) * 0.11)
        self.notes = nn.Sequential(Attention(), Attention())
        self.inject = nn.Linear(48, 48)
        self.stem = layer(48, 8, (1, 1))
        # Copy the per-fret evidence back to the corresponding harmonics.
        self.reconstruct = nn.Sequential(
            layer(16 + 6 * 8, 32), Residual(32, 2), Residual(32, 1), nn.Conv2d(32, 3, 1)
        )

    @torch.no_grad()
    def init_weights(self):
        seed = torch.load("model-54500.pt", weights_only=True, map_location="cpu")
        for name, w in self.state_dict().items():
            if name not in seed:
                continue
            if w.shape == seed[name].shape:
                w.copy_(seed[name])
            elif name.startswith("encoder"):
                w[:, :2].copy_(seed[name])
                w[:, 2:].zero_()
            elif name.startswith("head"):
                w[:4].copy_(seed[name])
                w[3] *= 0.64
                w[4:6].copy_(seed[name][:2])
                w[6:].copy_(seed[name][:2])
        self.inject.weight.mul_(0.2)
        self.inject.bias.zero_()

    def forward(self, x):
        b, _, t, _ = x.shape
        enc = self.encoder(x)
        p = (
            enc.index_select(3, self.idx)
            .reshape(b, 16, t, 7, P)
            .transpose(2, 3)
            .reshape(b, 112, t, P)
        )
        h = self.net(p)
        q = self.compress(h).permute(0, 3, 2, 1).reshape(b * P, t // 4, 48)
        across = (
            self.attention(q)
            .reshape(b, P, t // 4, 48)
            .transpose(1, 2)
            .reshape(-1, P, 48)
        )
        group = across + self.inject(self.notes(across + self.position))
        a = group.reshape(b, t // 4, P, 48).permute(0, 3, 1, 2)
        a = F.interpolate(a, scale_factor=(4, 1), mode="nearest")
        s = self.pool(h.mean(3, keepdim=True)).expand(-1, -1, -1, P)
        v = self.head[1](self.head[0](torch.cat([h, a, s], 1)))
        heads = self.head[2](v)
        projection = self.stem(v)
        rows = [
            F.pad(projection, (low, 96 - P - low)) for low in (12, 24, 31, 36, 40, 43)
        ]
        bins = self.reconstruct(torch.cat([enc, *rows], 1)).permute(0, 2, 3, 1)
        if self.focus:
            mask = (
                bins.reshape(b, t, 96, 2, 3)
                .transpose(2, 3)
                .reshape(b, t, 2, 288)
                .transpose(1, 2)
            )
        else:
            mask = bins.reshape(b, t, 288)
        return heads, mask
