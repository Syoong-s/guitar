"""Joint fret-of-origin and sounding-pitch model for isolated guitar audio."""

import argparse
from pathlib import Path

import numpy as np
import torch
import torch.nn.functional as F
from pickup import Attention, P, Pickup, Residual, Spectra, layer
from torch import nn


class StringHead(nn.Module):
    """Infer strings jointly across the neighboring notes and their overtones."""

    def __init__(self):
        super().__init__()
        self.pool = layer(112, 32, (1, 1))
        self.local = layer(128, 48, (5, 1), (4, 1))
        self.chord = Attention()
        self.time = Attention()
        self.position = nn.Parameter(torch.randn(1, P, 48) * 0.12)
        positions = torch.arange(P).view(1, 1, 1, P) - torch.tensor(
            [24, 19, 15, 10, 5, 0]
        ).view(1, 6, 1, 1)
        self.register_buffer(
            "mask", torch.where((positions >= 0) & (positions <= 24), 0.0, -40.0)
        )
        self.head = nn.Sequential(layer(48, 32), Residual(32, 1), nn.Conv2d(32, 6, 1))

    def forward(self, overtones, h, a):
        b, c, t, p = h.shape
        x = self.local(torch.cat([self.pool(overtones), h, a], 1))
        y = x.permute(0, 2, 3, 1).reshape(-1, p, c)
        y = self.chord(y + self.position).reshape(b, t // 4, p, c).transpose(1, 2)
        z = (
            self.time(y.reshape(-1, t // 4, c))
            .reshape(b, p, t // 4, c)
            .permute(0, 3, 2, 1)
        )
        scores = (
            F.interpolate(self.head(z), scale_factor=(4, 1), mode="nearest") + self.mask
        )
        return F.softmax(scores, 1)


class Tracking(Pickup):
    """Predict a second activation grid that *moves* with bends and slides.

    First four maps refer to the picked fret, even in a wide bend.
    The fifth gives attack time relative to the predicted local maximum.
    Last five represent simultaneous pitches on a 20-cent lattice.
    """

    def __init__(self, strings=False):
        super().__init__()
        self.head[-1] = nn.Conv2d(48, 5, 1)
        self.embedding = nn.Parameter(torch.randn(1, P, 48) * 0.09)
        self.mixture = nn.Sequential(Attention(), Attention())
        self.inject = nn.Linear(48, 48)
        self.fine = nn.Sequential(layer(2, 16, (3, 7), (1, 3)), Residual(16, 1))
        self.transform = layer(7 * 16, 48, (1, 1))
        self.ridges = nn.Sequential(
            layer(144, 48), Residual(48, 1), Residual(48, 2), nn.Conv2d(48, 5, 1)
        )

        self.fingering = StringHead() if strings else None

    @torch.no_grad()
    def initialize(self):
        data = torch.load("model-54500.pt", map_location="cpu", weights_only=True)
        for name, w in self.state_dict().items():
            if name in data:
                a = data[name]
                if a.shape == w.shape:
                    w.copy_(a)
                else:
                    w[:4].copy_(a)
                    w[3] *= 0.71
                    w[4:].zero_()
        self.inject.weight.mul_(0.16)
        self.inject.bias.zero_()

    def group(self, x):
        b, _, t, _ = x.shape
        return (
            x.index_select(3, self.idx)
            .reshape(b, 16, t, 7, P)
            .transpose(2, 3)
            .reshape(b, 112, t, P)
        )

    def forward(self, x):
        b, _, t, _ = x.shape
        overtones = self.group(self.encoder(x))
        h = self.net(overtones)
        q = self.compress(h).permute(0, 3, 2, 1).reshape(b * P, t // 4, 48)
        s = (
            self.attention(q)
            .reshape(b, P, t // 4, 48)
            .transpose(1, 2)
            .reshape(-1, P, 48)
        )
        pooled = s + self.inject(self.mixture(s + self.embedding))
        across = pooled.reshape(b, t // 4, P, 48).permute(0, 3, 1, 2)
        a = F.interpolate(across, scale_factor=(4, 1), mode="nearest")
        mean = self.pool(h.mean(3, keepdim=True)).expand(-1, -1, -1, P)
        notes = self.head(torch.cat([h, a, mean], 1))
        detail = self.transform(self.group(self.fine(x)))
        pitches = self.ridges(torch.cat([h, detail, a], 1))
        if self.fingering is not None:
            # Decouple this prior from transcription. An improbable fingering
            # must not suppress an otherwise supported note.
            choice = self.fingering(overtones.detach(), h.detach(), a.detach())
            return torch.cat([notes, pitches, choice], 1)
        return torch.cat([notes, pitches], 1)


def blend(weights, adapted, fraction):
    if not 0 <= fraction <= 1:
        raise ValueError("expected fraction between 0 and 1")
    params = torch.load(weights, map_location="cpu", weights_only=True)
    other = torch.load(adapted, map_location="cpu", weights_only=True)
    if params.keys() != other.keys():
        raise ValueError("checkpoints use different heads")
    for name, value in params.items():
        if value.is_floating_point():
            value.lerp_(other[name], fraction)
    return params


def export(weights, destination):
    import onnx
    import onnxruntime as ort

    Path(destination).parent.mkdir(exist_ok=True, parents=True)
    torch.manual_seed(824)
    params = torch.load(weights, map_location="cpu", weights_only=True)
    net = Tracking("fingering.position" in params).eval()
    net.load_state_dict(params)
    x = Spectra()(torch.rand(1, 40960) - 0.5)
    with torch.no_grad():
        y = net(x).numpy()
        torch.onnx.export(
            net,
            (x,),
            destination,
            input_names=["spectrum"],
            output_names=["logits"],
            opset_version=17,
            dynamo=False,
        )
    model = onnx.load(destination)
    onnx.checker.check_model(model)
    opts = ort.SessionOptions()
    opts.intra_op_num_threads = 2
    s = ort.InferenceSession(
        str(destination), sess_options=opts, providers=["CPUExecutionProvider"]
    )
    z = s.run(["logits"], {"spectrum": x.numpy()})[0]
    print(
        Path(destination).stat().st_size,
        "bytes",
        z.shape,
        "max diff",
        float(abs(z - y).max()),
    )
    np.testing.assert_allclose(z, y, rtol=0.0005, atol=0.0005)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("weights")
    parser.add_argument("destination")
    parser.add_argument(
        "--blend",
        metavar="OTHER",
        help="Write a blended .pt checkpoint instead of an ONNX model",
    )
    parser.add_argument(
        "--fraction", type=float, help="Weight assigned to the second checkpoint"
    )
    args = parser.parse_args()
    if args.blend:
        if args.fraction is None or Path(args.destination).suffix != ".pt":
            parser.error("blending requires a .pt destination and --fraction")
        torch.save(blend(args.weights, args.blend, args.fraction), args.destination)
    else:
        if args.fraction is not None:
            parser.error("--fraction requires --blend")
        export(args.weights, args.destination)
