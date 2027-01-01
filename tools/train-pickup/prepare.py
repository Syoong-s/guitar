"""Build training caches from pinned CC0 single-note samples."""

import argparse
import json
from hashlib import sha256
from pathlib import Path
from urllib.request import urlopen

import numpy as np
from enhance import bank
from signals import note_bank

HERE = Path(__file__).resolve().parent


def manifest():
    for _, filename, url, digest in json.loads(
        (HERE.parent / "electric-sources.json").read_text()
    ):
        if not filename.endswith("_03.wav"):
            yield filename, url, digest
    for _, _, filename, url, digest in json.loads((HERE / "timbre.json").read_text()):
        yield filename, url, digest


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--download", action="store_true", help="fetch missing instrument samples"
    )
    args = parser.parse_args()
    for filename, url, digest in manifest():
        path = Path(filename)
        if not path.resolve().is_relative_to(Path.cwd()) or not url.startswith(
            "https://raw.githubusercontent.com/freepats/"
        ):
            raise ValueError(filename)
        if path.exists():
            data = path.read_bytes()
        elif args.download:
            with urlopen(url, timeout=90) as stream:
                data = stream.read()
        else:
            raise FileNotFoundError(
                f"Missing {filename}. To fetch pinned samples, add --download."
            )
        if sha256(data).hexdigest() != digest:
            raise ValueError(f"Bad SHA-256 for {filename}")
        if not path.exists():
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)
    np.save("trainbank.npy", note_bank())
    bank()
    print("Prepared trainbank.npy and augmented.npz")


if __name__ == "__main__":
    main()
