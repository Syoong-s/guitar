"""Paired strums. Change only the top string of the backing guitar.

One take re-picks all three notes. In the other take two lower strings
are picked again while the same high note is still ringing. G/H are for
development. I/J change tuning, timing, pan, echo and the sample order.
K/L also alternate between upstrokes and downstrokes of varying widths.
"""

import argparse
import json
import runpy
from pathlib import Path

import soundfile as sf

# See test-unisons.py for the draw structure. Both conditions use the same
# sequence of RNG calls and have the same original lead performance.
DRAWS = {
    "g": (116091, 0, (0.19, -0.08), (-0.32, 0.34, 0.21), (0.61, -0.49), (0.044, -0.032)),
    "h": (557191, 1, (-0.16, 0.09), (0.38, -0.28, 0.12), (-0.48, 0.52), (-0.025, 0.022)),
    "i": (652297, 0, (-0.09, 0.14), (0.33, -0.34, 0.23), (-0.56, 0.46), (-0.038, 0.033)),
    "j": (359339, 1, (0.11, -0.13), (-0.30, 0.37, 0.14), (0.50, -0.57), (0.027, -0.042)),
    "k": (390411, 1, (0.12, -0.10), (-0.25, 0.32, 0.14), (-0.53, 0.43), (0.016, -0.028)),
    "l": (626023, 0, (-0.15, 0.06), (0.41, -0.29, 0.19), (0.41, -0.45), (-0.029, 0.039)),
}


def build(assets, out, groups):
    here = Path(__file__).resolve().parent
    generator = runpy.run_path(str(here / "test-unisons.py"))
    generator["EXTRA"].update(DRAWS)
    load = runpy.run_path(str(here / "test-reattacks.py"))["bank"]
    tones = {k: load(assets, k) for k in ("drive", "clean")}
    out.mkdir(parents=True, exist_ok=True)
    for group in groups:
        for profile in generator["PROFILES"]:
            for action in ("bend", "hold", "repick"):
                for ring in (False, True):
                    data, ref = generator["exercise"](
                        tones,
                        group,
                        profile,
                        action,
                        ring_top=ring,
                        alternating=group in "kl",
                    )
                    kind = "ring" if ring else "strum"
                    name = f"top-{group}-{profile}-{action}-{kind}"
                    ref["top"] = kind
                    sf.write(out / (name + ".flac"), data, generator["RATE"])
                    (out / (name + ".json")).write_text(json.dumps(ref), encoding="utf8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("out", type=Path)
    parser.add_argument(
        "--group", choices=[*DRAWS, "gh", "ij", "kl", "ghij", "ghijkl"], default="ghijkl"
    )
    parser.add_argument(
        "--assets",
        type=Path,
        default=Path(__file__).resolve().parents[1] / "src" / "FretStudio.Core" / "Assets",
    )
    args = parser.parse_args()
    build(args.assets, args.out, args.group)
