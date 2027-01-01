"""Guitar-specific pitch and attack estimator using short/long spectra and per-note attention."""

import torch
import torch.nn.functional as F
from torch import nn

P = 49


def layer(a, b, k=(3, 3), stride=(1, 1), dil=(1, 1)):
    return nn.Sequential(
        nn.Conv2d(
            a,
            b,
            k,
            stride,
            tuple(d * (n // 2) for d, n in zip(dil, k)),
            dilation=dil,
            bias=False,
        ),
        nn.BatchNorm2d(b),
        nn.SiLU(),
    )


class Spectra(nn.Module):
    def __init__(self):
        super().__init__()
        z = torch.arange(288) / 3 + 28
        pos = (440 * 2 ** ((z - 69) / 12) * 2048 / 16000).clamp(max=1023.999)
        self.register_buffer("index", pos.long())
        self.register_buffer("w", (pos - pos.floor()).view(1, 1, -1))
        self.register_buffer(
            "win",
            torch.stack(
                [
                    torch.hann_window(2048),
                    F.pad(torch.hann_window(640), (704, 704)) * 2.4,
                ]
            ),
        )

    def forward(self, x):
        z = F.pad(x, (1024, 704)).unfold(1, 2048, 320)
        y = torch.fft.rfft(z[:, None, :, :] * self.win[None, :, None, :]).abs()
        f = (
            y.index_select(3, self.index) * (1 - self.w)
            + y.index_select(3, self.index + 1) * self.w
        )
        return (
            torch.log1p(f * (500 / (f.amax((1, 2, 3), keepdim=True) + 1.0e-5))) * 0.5
            - 1
        )


class Attention(nn.Module):
    def __init__(self, w=48):
        super().__init__()
        self.pre = nn.LayerNorm(w)
        self.qkv = nn.Linear(w, w * 3)
        self.proj = nn.Linear(w, w)
        self.ff = nn.Sequential(
            nn.LayerNorm(w), nn.Linear(w, w * 2), nn.GELU(), nn.Linear(w * 2, w)
        )
        self.pos = nn.Conv1d(w, w, 5, padding=2, groups=w)

    def forward(self, x):
        x = x + self.pos(x.transpose(1, 2)).transpose(1, 2)
        b, t, c = x.shape
        q, k, v = (
            self.qkv(self.pre(x))
            .reshape(b, t, 3, 3, 16)
            .permute(2, 0, 3, 1, 4)
            .unbind(0)
        )
        a = F.scaled_dot_product_attention(q, k, v)
        x = x + self.proj(a.transpose(1, 2).reshape(b, t, c))
        return x + self.ff(x)


class Residual(nn.Module):
    def __init__(self, c, d):
        super().__init__()
        self.body = nn.Sequential(
            layer(c, c, dil=(d, 1)),
            nn.Conv2d(c, c, 3, padding=1, bias=False),
            nn.BatchNorm2d(c),
        )

    def forward(self, x):
        return F.silu(x + self.body(x))


class Pickup(nn.Module):
    def __init__(self):
        super().__init__()
        self.encoder = nn.Sequential(
            layer(2, 16, (5, 7), (1, 3)), layer(16, 16), Residual(16, 1)
        )
        # Align each candidate with subharmonic, fundamental and five partials.
        idx = torch.cat(
            [torch.arange(P) + 12 + h for h in [-12, 0, 12, 19, 24, 28, 31]]
        )
        self.register_buffer("idx", idx)
        self.net = nn.Sequential(
            layer(16 * 7, 48, (1, 1)), Residual(48, 1), Residual(48, 2)
        )
        self.compress = layer(48, 48, (5, 1), (4, 1))
        self.attention = nn.Sequential(Attention(), Attention())
        self.pool = layer(48, 16, (1, 1))
        self.head = nn.Sequential(layer(112, 48), Residual(48, 1), nn.Conv2d(48, 4, 1))

    def forward(self, x):
        b, _, t, _ = x.shape
        h = self.encoder(x)
        p = (
            h.index_select(3, self.idx)
            .reshape(b, 16, t, 7, P)
            .transpose(2, 3)
            .reshape(b, 112, t, P)
        )
        h = self.net(p)
        q = self.compress(h).permute(0, 3, 2, 1).reshape(b * P, t // 4, 48)
        a = self.attention(q).reshape(b, P, t // 4, 48).permute(0, 3, 2, 1)
        a = F.interpolate(a, scale_factor=(4, 1), mode="nearest")
        s = self.pool(h.mean(3, keepdim=True)).expand(-1, -1, -1, P)
        return self.head(torch.cat([h, a, s], 1))
