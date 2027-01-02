"""Rebuild the static DirectML Basic Pitch graph using the existing packed
weights. No training or downloads. See third-party/Attribution.txt.
"""
from pathlib import Path

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper

ROOT = Path(__file__).resolve().parents[1] / "src"
WEIGHTS = ROOT / "FretStudio.Core/Assets/pitch.bin"
TARGET = ROOT / "FretStudio/Assets/pitch-gpu.onnx"


def build():
    weights = np.fromfile(WEIGHTS, dtype="<f4")
    nodes, constants = [], []
    pos = 0

    def take(*shape):
        nonlocal pos
        count = int(np.prod(shape))
        pos += count
        return weights[pos - count:pos].reshape(shape)

    def const(data, dtype=np.float32):
        key = f"c{len(constants)}"
        constants.append(numpy_helper.from_array(np.asarray(data, dtype=dtype), name=key))
        return key

    def op(kind, *args, name=None, **attr):
        result = name or f"x{len(nodes)}"
        nodes.append(helper.make_node(kind, list(args), [result], name=result, **attr))
        return result

    def crop(value, axis, left, right):
        starts, ends, axes = (const([i], np.int64) for i in (left, right, axis))
        return op("Slice", value, starts, ends, axes)

    # Match PitchNetwork.Spectrum. Reuse one bank of complex filters at
    # nine sample rates. A 4-D tensor keeps all convolutions on DirectML.
    imag, real = take(36, 1, 1, 256), take(36, 1, 1, 256)
    kernel = const(np.concatenate([real, imag]))
    decimate = const(take(1, 1, 1, 256))
    scale = const(take(1, 1, 1, 309))
    reflect = const([0, 0, 0, 128, 0, 0, 0, 128], np.int64)
    audio = "audio"
    octaves = []
    for octave in range(9):
        padded = op("Pad", audio, reflect, mode="reflect")
        bands = op("Conv", padded, kernel, strides=[1, 256 >> octave])
        power = op("Mul", bands, bands)
        energy = op("Add", crop(power, 1, 0, 36), crop(power, 1, 36, 72))
        octaves.append(op("Transpose", energy, perm=[0, 2, 3, 1]))
        if octave < 8:
            audio = op("Conv", audio, decimate, pads=[0, 127, 0, 127], strides=[1, 2])
    energy = crop(op("Concat", *reversed(octaves), axis=3), 3, 15, 324)
    mag = op("Mul", op("Mul", energy, scale), scale)
    db = op("Log", op("Add", mag, const([1e-10])))
    lo = op("ReduceMin", db, keepdims=1)
    hi = op("ReduceMax", db, keepdims=1)
    span = op("Max", op("Sub", hi, lo), const([1e-10]))
    normalized = op("Mul", op("Sub", db, lo), op("Div", const([2.480741]), span))
    cqt = op("Sub", normalized, const([.8769183]))
    padded = op("Pad", cqt, const([0, 0, 0, 36, 0, 0, 0, 56], np.int64))
    offsets = [-36, 0, 36, 57, 72, 84, 93, 101]
    stacked = op("Concat", *(crop(padded, 3, 36 + n, 300 + n) for n in offsets), axis=1)

    def layer(x, inputs, outputs, height, width, stride, pad, name=None):
        params = take(height, width, inputs, outputs).transpose(3, 2, 0, 1)
        bias = take(outputs)
        y = op("Conv", x, const(params), const(bias), strides=[1, stride],
               pads=[height // 2, pad, height // 2, pad])
        return op("Sigmoid" if outputs == 1 else "Relu", y, name=name)

    onset = layer(stacked, 8, 32, 5, 5, 3, 1)
    y = layer(stacked, 8, 8, 3, 39, 1, 19)
    y = layer(y, 8, 1, 5, 5, 1, 2)
    y = layer(y, 1, 32, 7, 7, 3, 2)
    notes = layer(y, 32, 1, 7, 3, 1, 1, "notes")
    layer(op("Concat", notes, onset, axis=1), 33, 1, 3, 3, 1, 1, "onsets")
    assert pos == weights.size
    source = helper.make_tensor_value_info("audio", TensorProto.FLOAT, [1, 1, 1, 43844])
    targets = [helper.make_tensor_value_info(key, TensorProto.FLOAT, [1, 1, 172, 88])
               for key in ("notes", "onsets")]
    graph = helper.make_graph(nodes, "FretStudio.BasicPitch", [source], targets, constants)
    model = helper.make_model(graph, opset_imports=[helper.make_opsetid("", 17)], ir_version=8)
    onnx.checker.check_model(model, full_check=True)
    onnx.save_model(model, TARGET)


if __name__ == "__main__":
    build()
