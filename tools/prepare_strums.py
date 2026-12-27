"""Prepare local Klangio GST-MM recordings for the follow benchmarks.

Supply the dataset directory containing recording_NNNN.strums and the
corresponding recording_NNNN_phone.wav files (or _line.wav when using
--pickup). No download is performed.
The strum timestamps remain separate from the estimated nominal score.
"""
from argparse import ArgumentParser
from collections import Counter
from pathlib import Path
from statistics import median
import math
import shutil

# Standard tuning, low E first. A shape represents a playable reference,
# not the performer's measured frets or picking direction.
OPEN = [40, 45, 50, 55, 59, 64]
SHAPES = {
    'C-major': 'x32010', 'G-major': '320003', 'A-major': 'x02220',
    'D-major': 'xx0232', 'E-major': '022100', 'F-major': '133211',
    'Bb-major': 'x13331', 'B-major': 'x24442', 'C#-major': 'x46664',
    'F#-major': '244322', 'A-minor': 'x02210', 'B-minor': 'x24432',
}


def read_strums(source):
    stamps, chords, lengths = [], [], []
    start = 0
    for line in source.read_text(encoding='utf-8').splitlines():
        if not line.strip():
            continue
        seconds, _, chord = line.split()
        stamp = float(seconds)
        if (not math.isfinite(stamp) or stamp < 0 or
                (stamps and stamp <= stamps[-1]) or chord not in SHAPES):
            raise ValueError(f'Invalid annotation in {source}: {line}')
        if chords and chord != chords[-1]:
            lengths.append(len(chords) - start)
            start = len(chords)
        stamps.append(stamp)
        chords.append(chord)
    return stamps, chords, lengths


def reference(stamps, chords, counts):
    if not counts:
        raise ValueError('Also supply the other takes of this rhythm pattern.')
    n = Counter(counts).most_common(1)[0][0]
    # Estimate one repeating cycle from chord changes. Express longer
    # cycles over multiple measures. Quantize the usual position of each
    # stroke, retaining deviations in the timestamps for evaluation only.
    duration = median(b - a for a, b in zip(stamps, stamps[n:]))
    bars = max(1, round(duration / 2.7)) if duration >= 4.35 else 1
    bpm = round(240 * bars / duration / 5) * 5
    offsets = [
        round(median((b - a) * 16 * bars / duration
                     for a, b in zip(stamps[::n], stamps[i::n])))
        for i in range(n)
    ]
    if any(b <= a for a, b in zip(offsets, offsets[1:] + [16 * bars])):
        raise ValueError('Multiple strokes quantized to the same step.')
    lines = [f'{bpm} 4 4']
    for i, (stamp, chord) in enumerate(zip(stamps, chords)):
        pitches = [base + int(fret) for base, fret in zip(OPEN, SHAPES[chord])
                   if fret != 'x']
        step = (i // n) * 16 * bars + offsets[i % n]
        lines.append(' '.join(map(str, [step, stamp, *pitches])))
    return '\n'.join(lines) + '\n'


def main():
    parser = ArgumentParser(description=__doc__)
    parser.add_argument('dataset', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--pickup', action='store_true', help='Use pickup takes instead of phone audio.')
    parser.add_argument('--group', choices=('development', 'held'), help='Export one split only.')
    args = parser.parse_args()
    recordings = sorted(args.dataset.glob('recording_[0-9][0-9][0-9][0-9].strums'))
    if not recordings:
        parser.error('No recording_NNNN.strums files found.')
    takes = {p.stem[-4:]: read_strums(p) for p in recordings}
    totals = Counter()
    for code, (stamps, chords, lengths) in takes.items():
        group = 'development' if code[0] == '1' else 'held'
        if args.group and group != args.group:
            continue
        folder = args.output / group
        folder.mkdir(parents=True, exist_ok=True)
        if not lengths:
            lengths = [x for key, (_, _, spans) in takes.items()
                       if key[-2:] == code[-2:] for x in spans]
        text = reference(stamps, chords, lengths)
        channel = 'line' if args.pickup else 'phone'
        source = args.dataset / f'recording_{code}_{channel}.wav'
        with source.open('rb') as src, (folder / f'{code}.wav').open('xb') as dst:
            shutil.copyfileobj(src, dst)
        with (folder / f'{code}.grid').open('x', encoding='utf-8', newline='\n') as grid:
            grid.write(text)
        totals[group] += len(stamps)
    if not totals:
        parser.error('No takes found in the requested group.')
    print(f'Strokes per group: {dict(totals)}')


if __name__ == '__main__':
    main()
