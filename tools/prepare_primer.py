"""Make optional local following tests from our 40 s beginner exercise.

The normal build and client do not use this script. Run the 'primer-trials'
desktop test to synthesize the four tempi. An optional 'primer-movie' video
can supply the same music with codec and time-stretch artifacts.
"""
import argparse
import json
from pathlib import Path
import subprocess
import wave

import numpy as np
from scipy.signal import oaconvolve


RATE = 44100
LEAD = .65
SCORE = Path(__file__).resolve().parents[1] / 'samples' / '微光练习曲.fret'


def grid():
    song = json.loads(SCORE.read_text(encoding='utf-8'))
    if (song['bpm'], song['numerator'], song['denominator'], song['capo'], len(song['bars'])) != (72, 4, 4, 0, 12):
        raise ValueError('Expected the original 12 bar exercise')
    strings = (0, 64, 59, 55, 50, 45, 40)
    for bar_no, bar in enumerate(song['bars']):
        for hit in bar['hits']:
            step = bar_no * 16 + hit['step']
            pitches = ' '.join(str(strings[n['string']] + n['fret']) for n in hit['notes'])
            yield step, step * 15 / 72, pitches


def room(audio, speed, trial, gap):
    # Use the same eight deterministic impulse responses in both groups.
    rng = np.random.default_rng(8000 + trial)
    impulse = np.zeros(RATE // 3)
    impulse[0] = 1
    for delay, gain in [(.019, .33), (.035, -.18), (.056, .18), (.074, -.1), (.152, .07)]:
        impulse[round(RATE * delay)] = gain
    time = np.arange(len(impulse)) / RATE
    tail = rng.normal(0, 1, len(impulse)) * np.exp(-time * 18)
    tail[:round(RATE * .028)] = 0
    impulse += .26 * tail / np.linalg.norm(tail)
    wet = oaconvolve(audio.astype('float64'), impulse)[:len(audio)]
    # Put the break in the decaying 6th bar, before the new chord.
    cut = round((20 / speed - .135) * RATE)
    if gap:
        fade = round(.04 * RATE)
        wet[cut - fade:cut] *= np.linspace(1, 0, fade)
        wet[cut:cut + fade] *= np.linspace(0, 1, fade)
    mix = np.concatenate([np.zeros(round(LEAD * RATE)), wet[:cut], np.zeros(RATE * gap), wet[cut:], np.zeros(RATE)])
    mix *= .25
    mix += rng.normal(0, np.sqrt(np.mean(mix * mix)) / (10 ** (24 / 20)), len(mix))
    if not np.max(np.abs(mix)) < .95:
        raise ValueError('Unexpected peak level')
    return np.rint(mix * 32767).astype('<i2').tobytes()


def prepare(source, data, output, percent):
    audio = np.frombuffer(data, dtype='<f4')
    speed = percent / 100
    if abs(len(audio) / RATE - 40 / speed) > .13:
        raise ValueError('Expected the complete exercise')
    folder = output / f'{source}-{percent:03}'
    folder.mkdir(parents=True, exist_ok=False)
    marks = list(grid())
    for trial in range(8):
        for gap in (0, 2):
            name = f'{percent:03}_room' + ('_pause' if gap else '') + f'_{trial}'
            with wave.open(str(folder / (name + '.wav')), 'wb') as wav:
                wav.setparams((1, 2, RATE, 0, 'NONE', 'not compressed'))
                wav.writeframes(room(audio, speed, trial, gap))
            lines = ['72 4 4']
            for step, t, pitches in marks:
                stamp = LEAD + t / speed + (gap if t >= 20 else 0)
                lines.append(f'{step} {stamp:.6f} {pitches}')
            (folder / (name + '.grid')).write_text('\n'.join(lines) + '\n', encoding='ascii')
    print(folder, flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('renders', type=Path, help='directory produced by primer-trials')
    parser.add_argument('output', type=Path, help='fresh output directory')
    parser.add_argument('--video', type=Path, help='optional 40 s exercise video')
    parser.add_argument('--ffmpeg', default='ffmpeg')
    args = parser.parse_args()
    for speed in (60, 75, 100, 125):
        prepare('player', (args.renders / f'{speed}.f32').read_bytes(), args.output, speed)
        if args.video:
            effect = f'atempo={speed / 100}' if speed != 100 else 'anull'
            data = subprocess.check_output([args.ffmpeg, '-nostdin', '-v', 'error', '-i', str(args.video),
                                            '-map', '0:a:0', '-af', effect, '-ar', str(RATE), '-ac', '1',
                                            '-f', 'f32le', '-'])
            prepare('video', data, args.output, speed)


if __name__ == '__main__':
    main()
