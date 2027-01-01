"""Optional reproducible rebuild of the bundled six-stem model (onnx==1.24.0).

Usage: python tools/pack-separator.py [path/to/htdemucs_6s_fp16weights.onnx]
The Windows client never runs this script or downloads models.
"""
import sys
from hashlib import sha256
from pathlib import Path
from urllib.request import urlopen

import onnx
from onnx import TensorProto, helper

URL = ('https://huggingface.co/StemSplitio/htdemucs-6s-onnx/resolve/'
       '49df9b6989cf2150840ea65b0bef77a2e471b678/htdemucs_6s_fp16weights.onnx')
SOURCE = '7ce55792e2231c93fbf92de95f5fd5b3a5e6c89f7db690dfd693e8f1dce56869'
PACKED = 'fe454ce36a54028b7d3c07a8cee6c07cfb9a808b39e9f34bf8654dce083b8cc5'


def separate_transforms(graph):
    # The large DFT convolutions and unrolled overlap-add are implemented by
    # HybridBlock instead. Keep the full trained dual-domain network.
    inputs = {'mix': [1, 2, 343980], '/Cast_1_output_0': [1, 4, 2048, 336]}
    outputs = {'/Add_4_output_0': [1, 6, 2, 343980], '/Add_3_output_0': [1, 6, 4, 2048, 336]}
    names = {'/Cast_1_output_0': 'spectrum', '/Add_4_output_0': 'wave', '/Add_3_output_0': 'bands'}
    required = set(outputs)
    keep = []
    for node in reversed(graph.node):
        if not required.intersection(node.output) or set(node.output).intersection(inputs):
            continue
        required.update(node.input)
        keep.append(node)
        for values in (node.input, node.output):
            for i, value in enumerate(values):
                values[i] = names.get(value, value)
    for field in ('node', 'value_info', 'input', 'output'):
        del getattr(graph, field)[:]
    graph.node.extend(reversed(keep))
    for i in reversed(range(len(graph.initializer))):
        if graph.initializer[i].name not in required:
            del graph.initializer[i]
    for tensors, target in [(inputs, graph.input), (outputs, graph.output)]:
        for key, shape in tensors.items():
            target.append(helper.make_tensor_value_info(names.get(key, key), TensorProto.FLOAT, shape))


def tile_attention(graph):
    # Queries are independent. Keep every key and the entire softmax axis
    # intact while avoiding a full sequence-length-squared activation.
    indices = [i for i, node in enumerate(graph.node) if node.op_type == 'Softmax']
    for i in reversed(indices):
        first, soft, last = graph.node[i-1:i+2]
        if first.op_type != 'MatMul' or last.op_type != 'MatMul' or soft.attribute[0].i != -1:
            raise ValueError('Unexpected attention layout')
        prefix = soft.name + '/Split'
        count = 4 if '/layers_t.' in soft.name else 8
        parts = [prefix + str(n) for n in range(count)]
        nodes = [helper.make_node('Split', [first.input[0]], parts, axis=1, name=prefix)]
        for p in parts:
            nodes.extend([
                helper.make_node('MatMul', [p, first.input[1]], [p+'q'], name=p+'S'),
                helper.make_node('Softmax', [p+'q'], [p+'m'], axis=-1, name=p+'M'),
                helper.make_node('MatMul', [p+'m', last.input[1]], [p+'v'], name=p+'V')
            ])
        nodes.append(helper.make_node('Concat', [p+'v' for p in parts], list(last.output),
                                      axis=1, name=prefix+'Concat'))
        del graph.node[i-1:i+2]
        for node in reversed(nodes):
            graph.node.insert(i-1, node)


if __name__ == '__main__':
    if len(sys.argv) > 1:
        data = Path(sys.argv[1]).read_bytes()
    else:
        with urlopen(URL, timeout=180) as stream:
            data = stream.read()
    if sha256(data).hexdigest() != SOURCE:
        raise ValueError('Unexpected source file')
    model = onnx.load_from_string(data)
    separate_transforms(model.graph)
    tile_attention(model.graph)
    onnx.checker.check_model(model)
    blob = model.SerializeToString(deterministic=True)
    if sha256(blob).hexdigest() != PACKED:
        raise ValueError('Unexpected packed model')
    output = Path(__file__).resolve().parents[1] / 'src/FretStudio/Assets/htdemucs_6s.onnx'
    output.write_bytes(blob)
    print(output, len(blob), PACKED)
