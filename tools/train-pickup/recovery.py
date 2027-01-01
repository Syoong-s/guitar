"""Use both the original song and a real local separation to confirm attacks.

The network sees the guitar stem, guitar with effects, residual effects and
the original mix. The clean target is used only during training.
"""

import argparse

import numpy as np
import torch
import torch.nn.functional as F
from pickup import Residual, Spectra, layer
from torch import nn
from tracking import Tracking


class MixtureSpectra(Spectra):
    def forward(self, y):
        g, effects, _, mix = y[:, :4].unbind(1)
        broad = g + effects
        waves = torch.stack((g, broad, effects, mix), 1)
        z = F.pad(waves, (1024, 704)).unfold(2, 2048, 320)
        raw = torch.fft.rfft(
            z[:, :, None, :, :] * self.win[None, None, :, None, :]
        ).abs()
        f = (
            raw.index_select(4, self.index) * (1 - self.w)
            + raw.index_select(4, self.index + 1) * self.w
        )
        peak = f.amax((2, 3, 4), keepdim=True)
        scale = 500 / (peak + 0.08 * peak.amax(1, keepdim=True) + 1.0e-5)
        return (torch.log1p(f * scale) * 0.5 - 1).flatten(1, 2)


class Contrast(nn.Module):
    """Preserve the clean-instrument encoder and learn a residual on all views."""

    def __init__(self, central):
        super().__init__()
        self.central = central
        self.multi = nn.Sequential(
            layer(8, 32, (5, 7), (1, 3)),
            Residual(32, 1),
            Residual(32, 2),
            nn.Conv2d(32, 16, 3, padding=1, bias=False),
            nn.BatchNorm2d(16),
        )
        nn.init.constant_(self.multi[-1].weight, 0.085)

    def forward(self, x):
        return self.central(x[:, :2]) + self.multi(x)


def make(path=None):
    net = Tracking()
    if path:
        state = torch.load(path, weights_only=True, map_location="cpu")
        net.load_state_dict(
            {k: v for k, v in state.items() if not k.startswith("fingering.")}
        )
    net.encoder = Contrast(net.encoder)
    old = net.fine[0][0]
    net.fine[0][0] = layer(8, 16, (3, 7), (1, 3))[0]
    with torch.no_grad():
        net.fine[0][0].weight.copy_(
            torch.cat([old.weight * x for x in (0.7, 0.17, 0.08, 0.05)], 1)
        )
    return net


class Verifier(nn.Module):
    """Estimate whether an attack occurred in this window and on this frame."""

    def __init__(self):
        super().__init__()
        self.spectral = nn.Sequential(
            layer(8, 24, (3, 7), (1, 3)), Residual(24, 1), layer(24, 8, (3, 1))
        )
        self.chord = nn.Sequential(layer(56, 32, (1, 1)), Residual(32, 1))
        self.embed = layer(10, 16)
        self.merge = nn.Sequential(
            layer(48, 32),
            Residual(32, 1),
            Residual(32, 3),
            Residual(32, 1),
            layer(32, 24),
            nn.Conv2d(24, 2, 1),
        )

    def forward(self, x, z, idx):
        b, _, t, _ = x.shape
        v = (
            self.spectral(x)
            .index_select(3, idx)
            .reshape(b, 8, t, 7, 49)
            .transpose(2, 3)
            .reshape(b, 56, t, 49)
        )
        return self.merge(torch.cat([self.chord(v), self.embed(z)], 1))


def verification_loss(logits, target, z):
    # Predict an event anywhere in a +/-40ms neighbourhood and give
    # extra weight to false repetitions while the same string rings.
    y = target[:, 0:1]
    choose = F.max_pool2d(y, (5, 1), 1, (2, 0))
    event = (choose / 0.75).clamp(max=1)
    on = (y / 0.72).clamp(max=1)
    prediction = z[:, 0:1].sigmoid()
    live = z[:, 1:2].sigmoid()
    prior = F.pad(live[:, :, :-5], (0, 0, 5, 0))
    hard = 0.23 + prediction * (1.1 + 0.77 * prior)
    likely = F.binary_cross_entropy_with_logits(logits[:, 0:1], event, reduction="none")
    onset = F.binary_cross_entropy_with_logits(logits[:, 1:2], on, reduction="none")
    return (hard * (likely + 0.9 * onset)).mean() * 12


def load(path):
    model = make()
    model.load_state_dict(torch.load(path, map_location="cpu", weights_only=True))
    return model.requires_grad_(False).eval()


class Recovery(nn.Module):
    def __init__(self, base, post):
        super().__init__()
        self.original = load(base)
        self.post = Verifier()
        self.post.load_state_dict(
            torch.load(post, map_location="cpu", weights_only=True)
        )

    def forward(self, x):
        z = self.original(x)
        return torch.cat((z[:, :2], self.post(x, z, self.original.idx)), 1)


def export(base, post, out):
    import onnx
    import onnxruntime as ort

    torch.manual_seed(619)
    model = Recovery(base, post).eval()
    with torch.no_grad():
        x = MixtureSpectra()(torch.randn(1, 4, 40960))
        y = model(x)
        torch.onnx.export(
            model,
            (x,),
            out,
            input_names=["spectrum"],
            output_names=["logits"],
            opset_version=17,
            dynamo=False,
        )
    onnx.checker.check_model(onnx.load(out))
    options = ort.SessionOptions()
    options.intra_op_num_threads = 2
    session = ort.InferenceSession(out, options, providers=["CPUExecutionProvider"])
    z = session.run(None, {"spectrum": x.numpy()})[0]
    if z.shape != (1, 4, 128, 49) or not np.isfinite(z).all():
        raise ValueError("Expected four finite pitch maps")
    print("shape", z.shape, "max error", np.max(abs(y.numpy() - z)))
    np.testing.assert_allclose(y.numpy(), z, rtol=5e-4, atol=5e-4)


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("base")
    p.add_argument("post")
    p.add_argument("out")
    a = p.parse_args()
    export(a.base, a.post, a.out)
