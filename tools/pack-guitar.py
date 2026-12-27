"""Build a small mono PCM sample bank from the CC0 nylon guitar notes by j_e_f_f_g."""
from pathlib import Path
from urllib.request import urlopen
import sys, io, struct
import numpy as np
import soundfile as sf
from scipy.signal import resample_poly

samples = [(39,'NSFYFRHJNKRV8JX07H'), (45,'QKE9MRQR64DWM8H7J7'), (48,'NDFMABKJZN9MKZXACA'),
           (51,'WJEZYS97G712NYKMTT'), (54,'VQEVHA3KPZZ9H0FZ6A'), (69,'SVEJ9RT99JKYJ8N78Q'),
           (72,'0JFPNVZB1BGRN026G2'), (81,'0VE3JTGNMBQPKZFR3F')]
target=Path(__file__).resolve().parents[1]/'src/FretStudio.Core/Assets/nylon.bin'
with target.open('wb') as stream:
    for i,(pitch,slug) in enumerate(samples):
        url='https://files.sample.cloud/p/a/ast_01M8Z74'+('5' if i<6 else '6')+slug+'/r1/preview.mp3'
        src=Path(sys.argv[1])/f'guitar-{i}.mp3' if len(sys.argv)>1 else io.BytesIO(urlopen(url,timeout=60).read())
        x,rate=sf.read(src,always_2d=True)
        x=resample_poly(x.mean(axis=1),22050,rate)
        x-=x.mean()
        # Match the energy of the attacks, with headroom for strums.
        x/=max(abs(x).max(),np.sqrt(np.mean(x[:4400]**2))*5.0)
        x[:20]*=np.linspace(0,1,20)
        x[-1200:]*=np.linspace(1,0,1200)**2
        stream.write(struct.pack('<ii',pitch,len(x)))
        stream.write(np.round(x*32765).astype('<i2').tobytes())
print(target, target.stat().st_size)
