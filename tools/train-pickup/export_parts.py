"""Export the attack and separation branches together and verify in ONNX Runtime."""

import argparse
from pathlib import Path

import numpy as np
import onnx
import onnxruntime as ort
import torch
from adapt import Features, Views
from parts import Parts, Stereo


class Stage(torch.nn.Module):
    """Use the note head trained on overdubs and the mask trained for stereo fidelity."""

    def __init__(self, score, stereo):
        super().__init__()
        self.score = score
        self.stereo = stereo

    def forward(self, x):
        notes, _ = self.score(x)
        _, mask = self.stereo(x[:, :10])
        return notes, mask


def network(path):
    state = torch.load(path, weights_only=True, map_location="cpu")
    channels = state["encoder.0.0.weight"].shape[1]
    if channels == 4:
        model = Parts()
    elif channels in (10, 16):
        model = Views()
        if any(k.startswith("head.1.1.onset.") for k in state):
            model.expand(phase=channels == 16)
        if state["reconstruct.3.weight"].shape[0] == 6:
            # Effects supervision is a training-only auxiliary loss.
            # Export just the three sub-bins used by the audio splitter.
            for name in ("reconstruct.3.weight", "reconstruct.3.bias"):
                state[name] = state[name][:3].clone()
    else:
        raise ValueError("Unknown encoder layout")
    model.load_state_dict(state)
    return model.eval(), channels


def export(checkpoint, target, stereo=None):
    torch.manual_seed(345)
    model, channels = network(checkpoint)
    if stereo:
        mask, features = network(stereo)
        if channels < 10 or features != 10:
            raise ValueError("The stereo branch requires the ten-channel checkpoint")
        model = Stage(model, mask).eval()
    if channels == 4:
        x = Stereo()(torch.randn(1, 3, 2, 40960) * 0.12)[0]
    else:
        x = Features(phase=channels == 16)(torch.randn(1, 10, 40960) * 0.12, False)[0]
    with torch.no_grad():
        example = model(x)
        torch.onnx.export(
            model,
            (x,),
            target,
            input_names=["spectrum"],
            output_names=["logits", "mask"],
            opset_version=17,
            dynamo=False,
        )
    graph = onnx.load(str(target))
    onnx.checker.check_model(graph)
    options = ort.SessionOptions()
    options.intra_op_num_threads = 2
    runner = ort.InferenceSession(
        str(target), sess_options=options, providers=["CPUExecutionProvider"]
    )
    for value, ref in zip(
        runner.run(None, {"spectrum": x.numpy()}), example, strict=True
    ):
        delta = np.abs(value - ref.numpy())
        print(value.shape, "max error", delta.max())
        np.testing.assert_allclose(value, ref.numpy(), rtol=0.001, atol=0.001)
    print("bytes", Path(target).stat().st_size)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("checkpoint", type=Path)
    parser.add_argument("target", type=Path)
    parser.add_argument("--stereo", type=Path)
    export(**vars(parser.parse_args()))
