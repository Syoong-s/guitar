"""Compose two pitch heads and one independent stereo mask into the stage model.

Use the exported networks, without tensors from a local music library.
The stereo mask must be the original unblended mask. Otherwise an
improvement to attack decisions can also move the reference audio.
"""

import argparse
from pathlib import Path

import numpy as np
import onnx
import onnxruntime as ort
from onnx import TensorProto, compose, helper, numpy_helper


def tensor(name, shape):
    return helper.make_tensor_value_info(name, TensorProto.FLOAT, shape)


def build(phase, level, stereo):
    arrays = []
    nodes = []
    heads = []
    inputs = [tensor("spectrum", [1, 16, 128, 288])]
    for name, value in zip(("starts", "ends", "axes"), (0, 10, 1), strict=True):
        arrays.append(numpy_helper.from_array(np.array([value], np.int64), name=name))
    nodes.append(
        helper.make_node("Slice", ["spectrum", "starts", "ends", "axes"], ["ten"])
    )
    for i, (path, weight) in enumerate(((phase, 0.60), (level, 0.40), (stereo, 0))):
        graph = onnx.load(path)
        width = graph.graph.input[0].type.tensor_type.shape.dim[1].dim_value
        if width != (16 if i == 0 else 10):
            raise ValueError(f"Unexpected number of features in {path}: {width}")
        output = "logits" if weight else "mask"
        part = onnx.utils.Extractor(graph).extract_model(["spectrum"], [output])
        prefix = f"n{i}/"
        branch = compose.add_prefix(part, prefix)
        for node in branch.graph.node:
            for j, key in enumerate(node.input):
                if key == prefix + "spectrum":
                    node.input[j] = "ten" if width == 10 else "spectrum"
        nodes.extend(branch.graph.node)
        arrays.extend(branch.graph.initializer)
        if weight:
            arrays.append(
                numpy_helper.from_array(np.array(weight, np.float32), name=prefix + "w")
            )
            nodes.append(
                helper.make_node(
                    "Mul", [prefix + "logits", prefix + "w"], [prefix + "a"]
                )
            )
            heads.append(prefix + "a")
        else:
            nodes.append(helper.make_node("Identity", [prefix + "mask"], ["mask"]))
    nodes.append(helper.make_node("Sum", heads, ["logits"]))
    outputs = [tensor("logits", [1, 8, 128, 49]), tensor("mask", [1, 128, 288])]
    model = helper.make_model(
        helper.make_graph(nodes, "GuitarStage", inputs, outputs, initializer=arrays),
        opset_imports=[helper.make_opsetid("", 17)],
        ir_version=8,
    )
    onnx.checker.check_model(model)
    return model


def verify(model, phase, level, stereo):
    options = ort.SessionOptions()
    options.intra_op_num_threads = 2

    def session(path):
        return ort.InferenceSession(path, options, providers=["CPUExecutionProvider"])

    runner = session(model.SerializeToString())
    high, low, mask = map(session, (phase, level, stereo))
    for seed in (125, 1):
        x = np.random.default_rng(seed).normal(0, 0.4, (1, 16, 128, 288)).astype("f4")
        full = {"spectrum": x}
        power = {"spectrum": x[:, :10]}
        a, b = runner.run(None, full)
        expect = (
            0.6 * high.run(["logits"], full)[0] + 0.4 * low.run(["logits"], power)[0]
        )
        ref = mask.run(["mask"], power)[0]
        np.testing.assert_allclose(a, expect, rtol=0.00001, atol=0.00005)
        np.testing.assert_allclose(b, ref, rtol=0.00001, atol=0.00005)
        print(f"seed {seed} max error", np.max(abs(a - expect)), np.max(abs(b - ref)))


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("phase", type=Path)
    p.add_argument("level", type=Path)
    p.add_argument("stereo", type=Path)
    p.add_argument("target", type=Path)
    args = p.parse_args()
    paths = (args.phase, args.level, args.stereo)
    if any(s.resolve() == args.target.resolve() for s in paths):
        p.error("Use a separate file for the combined model")
    combined = build(*paths)
    verify(combined, *paths)
    onnx.save_model(combined, args.target)
