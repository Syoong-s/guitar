"""Check the paired local follow-mode reports and recompute their aggregate counts."""
import csv
from collections import defaultdict
from pathlib import Path
from statistics import median


DATA = Path(__file__).resolve().parents[1] / 'docs' / 'benchmarks'
VERSIONS = ('1.1.0', '1.2.0')


def rows(filename):
    with (DATA / (filename + '.csv')).open(encoding='utf-8', newline='') as f:
        yield from csv.DictReader(f)


def total(group, key):
    return sum(int(r[key]) for r in group)


def check_turns(row):
    turns = int(row['turns'])
    counts = [int(row[key]) for key in ('on_time', 'early', 'late', 'missing')]
    if sum(counts) != turns or min(counts) < 0:
        raise ValueError(f'Inconsistent turns in {row}')
    text = row.get('deltas_ms', row.get('turn_deltas_ms'))
    if text is None:
        return
    values = text.split()
    if len(values) != turns or values.count('NA') != counts[-1]:
        raise ValueError(f'Incomplete delays in {row}')
    # The test uses unrounded seconds. An exported ±500 ms can be
    # on either side of the half-second boundary after rounding.
    for sign, count in zip((-1, 1), counts[1:3]):
        deltas = [sign * int(x) for x in values if x != 'NA']
        if not sum(x > 500 for x in deltas) <= count <= sum(x >= 500 for x in deltas):
            raise ValueError(f'Inconsistent delays in {row}')


def summary(filename, keys, identity=('clip',), versions=VERSIONS):
    groups = defaultdict(dict)
    for row in rows(filename):
        if filename not in ('restart', 'alternate'):
            check_turns(row)
        labels = tuple(row[k] for k in keys)
        item = tuple(row[k] for k in identity)
        pair = groups[labels].setdefault(item, {})
        if row['version'] in pair:
            raise ValueError(f'Duplicate {labels} {item}')
        pair[row['version']] = row
    if not groups:
        raise ValueError(f'No data in {filename}')
    print('  |  '.join([f'\n{filename}', 'cases', *versions]))
    for labels, pairs in groups.items():
        for item, pair in pairs.items():
            if set(pair) != set(versions):
                raise ValueError(f'Unpaired {labels} {item}')
            if len({r.get('turns') for r in pair.values()}) > 1:
                raise ValueError(f'Different targets for {labels} {item}')
            if filename == 'windows' and pair['1.3.0']['mode'] == 'recorded':
                # Independent of the display clock. The integrated board should not
                # change any transitions produced by the previous audio engine.
                for key, value in pair['1.2.0'].items():
                    if key != 'version' and value != pair['1.3.0'][key]:
                        raise ValueError(f'Changed {key} for {labels} {item}')
        results = []
        for version in versions:
            group = [pair[version] for pair in pairs.values()]
            if filename in ('restart', 'alternate'):
                times = [int(r['return_ms']) for r in group if int(r['return_ms']) >= 0]
                delay = f'{median(times) / 1000:.3f}s' if times else 'n/a'
                results.append(f'{len(times)}/{len(group)} in {delay} (median)')
                continue
            result = f"{total(group, 'on_time')}/{total(group, 'turns')}"
            if 'within_beat' in group[0]:
                result += f" {total(group, 'within_beat') / total(group, 'samples'):.2%}"
            results.append(result)
        print('  |  '.join([' '.join(labels), str(len(pairs)), *results]))


def primer():
    groups = defaultdict(dict)
    for row in rows('primer'):
        check_turns(row)
        speed = int(row['play_percent'])
        initial = int(row['start_percent'])
        if speed not in (60, 75, 100, 125) or initial not in (speed, 100):
            raise ValueError(f'Unexpected tempo in {row}')
        label = row['source'], speed, initial
        if row['clip'] in groups[label] or int(row['turns']) != 5:
            raise ValueError(f'Unexpected primer trial {row}')
        groups[label][row['clip']] = row
    print('\nprimer  |  performed %  |  initial %  |  on time')
    for source in ('player', 'video'):
        for speed in (60, 75, 100, 125):
            expected = {f"{speed:03}_room{pause}_{seed}" for seed in range(8) for pause in ('', '_pause')}
            for initial in dict.fromkeys((100, speed)):
                group = groups[source, speed, initial]
                if set(group) != expected:
                    raise ValueError(f'Incomplete primer trials at {speed}%')
                print(f"{source}  |  {speed}  |  {initial}  |  {total(group.values(), 'on_time')}/80")


def profile():
    groups = defaultdict(list)
    for row in rows('profile'):
        groups[row['version'], row['case']].append(row)
    print('\nprofile  |  trials  |  median of per-run mean (us)  |  p95 (us)  |  max allocated (B)')
    for label, group in sorted(groups.items()):
        mean = median(float(r['mean_us']) for r in group)
        p95 = median(float(r['p95_us']) for r in group)
        allocated = max(int(r['allocated_bytes']) for r in group)
        print(f"{' '.join(label)}  |  {len(group)}  |  {mean:.2f}  |  {p95:.2f}  |  {allocated}")


if __name__ == '__main__':
    summary('windows', ('dataset', 'mode', 'hz', 'channels'), versions=(*VERSIONS, '1.3.0'))
    summary('following', ('dataset', 'scenario'))
    summary('speed', ('factor',))
    summary('restart', ('split', 'scenario'))
    summary('alternate', ('piece', 'scenario'), ('clip', 'second'))
    summary('synthetic', ('pattern',), ('seed', 'bpm', 'speed'))
    profile()
    primer()
