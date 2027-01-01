import sys
from pathlib import Path

import numpy as np
import onnx
import onnxruntime as ort
import torch
from pickup import Pickup, Spectra


def export(step, path):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    torch.manual_seed(1030)
    model = Pickup().eval()
    model.load_state_dict(
        torch.load("model-" + step + ".pt", weights_only=True, map_location="cpu")
    )
    a = Spectra()(torch.rand(1, 40960) * 0.9 - 0.45)
    with torch.no_grad():
        y = model(a)
        torch.onnx.export(
            model,
            (a,),
            path,
            input_names=["spectrum"],
            output_names=["logits"],
            opset_version=17,
            dynamo=False,
        )
    m = onnx.load(path)
    onnx.checker.check_model(m)
    opts = ort.SessionOptions()
    opts.intra_op_num_threads = 4
    s = ort.InferenceSession(
        str(path), sess_options=opts, providers=["CPUExecutionProvider"]
    )
    z = s.run(["logits"], {"spectrum": a.numpy()})[0]
    print("export", Path(path).stat().st_size, "max error", abs(z - y.numpy()).max())
    np.testing.assert_allclose(z, y.numpy(), rtol=5.0e-4, atol=5.0e-4)


if __name__ == "__main__":
    export(*sys.argv[1:3])
