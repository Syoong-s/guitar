"""Optional asset rebuild. Requires onnx and numpy, not needed for a normal build."""
from pathlib import Path
from hashlib import sha256
from urllib.request import urlopen
import sys
import numpy as np
import onnx

url = 'https://raw.githubusercontent.com/spotify/basic-pitch/fa5997af0a8210982619003269994a1be25eddf3/basic_pitch/saved_models/icassp_2022/nmp.onnx'
data = Path(sys.argv[1]).read_bytes() if len(sys.argv)>1 else urlopen(url,timeout=60).read()
assert sha256(data).hexdigest() == '2c3c1d144bfa61ad236e92e169c13535c880469a12a047d4e73451f2c059a0ec'
model = onnx.load_from_string(data)
tensors = {t.name: onnx.numpy_helper.to_array(t) for t in model.graph.initializer}
def arg(node,i=1):
    return tensors[model.graph.node[node].input[i]]
target = Path(__file__).resolve().parents[1]/'src/FretStudio.Core/Assets/pitch.bin'
with target.open('wb') as out:
    def put(array):
        out.write(np.asarray(array, dtype='<f4').tobytes())
    for index in (6,10,17):
        assert np.all(arg(index,2)==0)
    for index in (6,10,17,185):
        put(arg(index))
    # First two-dimensional filters produce 8 or 32 channels in parallel.
    # Store features adjacent to one another for SIMD across output channels.
    for index in (230,231,233,238,240,245):
        weights=arg(index)
        put(weights.transpose(2,3,1,0))
        put(arg(index,2))
print(target, target.stat().st_size)
