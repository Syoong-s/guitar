"""Rebuild the two electric pickup banks from pinned CC0 single notes.

Usage: python tools/pack-electric.py [local-download-directory]
Only the offline asset build needs scipy, numpy and soundfile.
"""

import json
import struct
import sys
from hashlib import sha256
from io import BytesIO
from pathlib import Path
from urllib.request import urlopen

import numpy as np
import soundfile as sf
from scipy import signal
from scipy.ndimage import uniform_filter1d

HERE = Path(__file__).resolve().parent
ASSETS = HERE.parent / "src/FretStudio.Core/Assets"


def sustain(x, drive):
    """Find a phase-matched tail and store one guard sample for interpolation."""
    rate = 22050
    start = 3 * rate // 2  # shared with Instrument.Voice
    width = int(0.216 * rate)
    # Retain the transient and initial decay. The player can continue this
    # steady part for slow practice without replaying the pick or its noise.
    rms = np.sqrt(np.maximum(1e-9, uniform_filter1d(x * x, 4420)))
    target = np.median(rms[:5100]) * (0.67 if drive else 0.51)
    blend = np.clip((np.arange(len(x)) / rate - 0.32) / 0.86, 0, 1)
    x *= 1 + blend * (np.clip(target / rms, 0.35, 4.0) - 1)
    end = int(2.98 * rate)
    first = int(2.39 * rate)
    ref = x[start - width : start]
    tail = x[first - width : end]
    power = np.cumsum(np.r_[0.0, tail * tail])
    corr = signal.correlate(tail, ref, "valid", method="fft")
    corr /= np.sqrt((power[width:] - power[:-width]) * (ref @ ref) + 1e-12)
    stop = first + int(corr.argmax())
    ramp = 0.5 - 0.5 * np.cos(np.linspace(0, np.pi, width))
    x[stop - width : stop] = (1 - ramp) * x[stop - width : stop] + ramp * ref
    x[stop] = x[start]
    return x[: stop + 1]


def sample(filename, url, digest, drive):
    data = (
        (Path(sys.argv[1]) / filename).read_bytes()
        if len(sys.argv) > 1
        else urlopen(url, timeout=90).read()
    )
    if sha256(data).hexdigest() != digest:
        raise ValueError(filename)
    x, rate = sf.read(BytesIO(data), frames=8 * 48000, always_2d=True)
    assert rate == 48000
    x = x.mean(1)
    # Remove the different lead-in times. Keep the pick noise and the attack.
    first = max(0, np.argmax(abs(x) > 0.085 * abs(x).max()) - 96)
    x = x[first : first + int(rate * 3.4)]
    if len(x) < rate * 3.1:
        raise ValueError(f"Not enough steady sustain in {filename}")
    t = np.arange(len(x)) / rate
    x = signal.sosfilt(signal.butter(2, 61, "high", fs=rate, output="sos"), x)
    x /= np.sqrt(np.mean(x[:7200] ** 2))
    # Gentle feed-forward compression preserves the decay of high frets.
    power = np.maximum(uniform_filter1d(x * x, 3840), 0.00001)
    x *= np.clip(power ** (-0.25 if drive else -0.18), 0.6, 7 if drive else 4.2)

    def tone(x, hz, kind="low", order=1):
        return signal.sosfilt(signal.butter(order, hz, kind, fs=rate, output="sos"), x)

    # The attack keeps its high frequencies. Round off the bridge pickup
    # resonance during long notes. Avoid harsh upper partials on high bends.
    x = tone(x, 7550, order=2)
    edge = tone(x, 1360, "high")
    x -= 0.16 * signal.lfilter(*signal.iirpeak(160, 0.93, fs=rate), x)
    if drive:
        stage = tone(0.65 * tone(x, 255, "high") + 0.44 * x, 2360)
        tube = np.tanh(stage * 1.32 + 0.18) - np.tanh(0.18)
        x = tone(0.84 * tube + 0.18 * stage, 90, "high", 2)
    x -= 0.29 * signal.lfilter(*signal.iirpeak(1500, 0.68, fs=rate), x)
    pulse = np.exp(-29 * t)
    x = tone(x, 3210 if drive else 2880, order=2) + 0.64 * pulse * edge
    x *= 0.69 + 0.25 * np.exp(-7 * t) + 0.24 * pulse
    # Short cabinet and room reflections. Baked in so the player needs
    # neither a live effects chain nor a delay line for every string.
    early = tone(x, 3050)
    for delay, decay in [
        (0.0107, 0.094),
        (0.01783, -0.078),
        (0.0262, 0.065),
        (0.043, -0.042),
        (0.059, 0.03),
    ]:
        at = round(delay * rate)
        x[at:] += decay * early[:-at]
    x = signal.resample_poly(x, 147, 320)
    x = sustain(x, drive)
    x /= max(abs(x).max(), np.sqrt(np.mean(x[:6500] ** 2)) * 5.55)
    x[:30] *= np.linspace(0, 1, 30)
    return np.round(x * 32765).astype("<i2")


def main():
    files = json.loads((HERE / "electric-sources.json").read_text())
    for kind in ("clean", "direct"):
        output = ASSETS / ("drive.bin" if kind == "direct" else "clean.bin")
        with output.open("wb") as f:
            for key, filename, url, digest in files:
                if filename.split("/")[0] == kind and not filename.endswith("_03.wav"):
                    pcm = sample(filename, url, digest, kind == "direct")
                    f.write(struct.pack("<ii", key, len(pcm)))
                    f.write(pcm.tobytes())
        print(output, output.stat().st_size, sha256(output.read_bytes()).hexdigest())


if __name__ == "__main__":
    main()
