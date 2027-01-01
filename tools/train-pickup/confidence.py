"""Calibrate agreement across pickup models, alternate views and octaves."""

import argparse
from pathlib import Path

import numpy as np
import torch
from pickup import Attention, P, Residual, layer
from torch import nn
from torch.nn import functional as F


class Confidence(nn.Module):
    def __init__(self):
        super().__init__()
        self.input = nn.Sequential(layer(36, 32, (5, 1)), Residual(32, 2))
        self.compress = layer(32, 48, (5, 1), (4, 1))
        self.order = nn.Sequential(Attention(), Attention())
        self.voicing = nn.Sequential(Attention(), Attention())
        self.range = nn.Parameter(torch.randn(1, P, 48) * 0.08)
        self.intervals = layer(32, 8, (1, 1))
        self.refine = nn.Sequential(
            layer(112, 32, (3, 1)), Residual(32, 1), nn.Conv2d(32, 11, 1)
        )

    def forward(self, x):
        b, _, t, p = x.shape
        h = self.input(x)
        z = self.compress(h).permute(0, 3, 2, 1).reshape(-1, t // 4, 48)
        z = self.order(z).reshape(b, p, t // 4, 48).transpose(1, 2).reshape(-1, p, 48)
        a = self.voicing(z + self.range).reshape(b, t // 4, p, 48).permute(0, 3, 1, 2)
        a = F.interpolate(a, scale_factor=(4, 1), mode="nearest")
        f = self.intervals(h)
        low = F.pad(f, (19, 12))
        v = torch.cat(
            [
                h,
                a,
                low[:, :, :, :P],
                low[:, :, :, 7 : 7 + P],
                low[:, :, :, 12 : 12 + P],
                low[:, :, :, 31 : 31 + P],
            ],
            1,
        )
        return self.refine(v)


def export(path, dest):
    import onnx
    import onnxruntime as ort

    torch.manual_seed(4016)
    model = Confidence()
    model.load_state_dict(torch.load(path, weights_only=True, map_location="cpu"))
    model.eval()
    x = torch.rand(1, 36, 128, P).pow(4)
    with torch.no_grad():
        y = model(x)
        torch.onnx.export(
            model,
            (x,),
            dest,
            input_names=["evidence"],
            output_names=["logits"],
            opset_version=17,
            dynamo=False,
        )
    onnx.checker.check_model(onnx.load(str(dest)))
    opts = ort.SessionOptions()
    opts.intra_op_num_threads = 2
    actual = ort.InferenceSession(
        str(dest), opts, providers=["CPUExecutionProvider"]
    ).run(None, {"evidence": x.numpy()})[0]
    print(dest.stat().st_size, actual.shape, abs(actual - y.numpy()).max())
    np.testing.assert_allclose(actual, y.numpy(), rtol=0.0005, atol=0.0005)


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("checkpoint", type=Path)
    p.add_argument("export", type=Path)
    a = p.parse_args()
    export(a.checkpoint, a.export)
