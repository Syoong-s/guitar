"""Create local Windows 11 releases using the .NET SDK and Python's standard library."""
import argparse
import hashlib
import os
import platform
import shutil
import struct
import subprocess
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZIP_STORED, ZipFile

ROOT = Path(__file__).resolve().parents[1]
ART = ROOT / 'artifacts'
DIST = ROOT / 'dist'
VERSION = ET.parse(ROOT / 'Directory.Build.props').findtext('.//Version')
ARCHES = {'win-x64': 0x8664, 'win-arm64': 0xAA64}
PREFIX = f'FretStudio-{VERSION}'
WIN = os.name == 'nt'


def run(*command, cwd=ROOT):
    command = [str(c) for c in command]
    print('+', ' '.join(command), flush=True)
    subprocess.run(command, cwd=cwd, check=True)


def build():
    run('dotnet', 'restore', 'FretStudio.slnx', '--locked-mode')
    run('dotnet', 'build', 'FretStudio.slnx', '-c', 'Release', '--no-restore')
    run('dotnet', 'run', '--project', 'tests/FretStudio.Tests', '-c', 'Release', '--no-build')
    if WIN:
        screens = ART / 'screens'
        screens.mkdir(parents=True, exist_ok=True)
        shutil.copytree(ROOT / 'samples', ART / 'samples', dirs_exist_ok=True)
        run('dotnet', 'run', '--project', 'tests/FretStudio.DesktopTests',
            '-c', 'Release', '--no-build', '--', screens)
        run('dotnet', 'run', '--project', 'tests/FretStudio.DesktopTests',
            '-c', 'Release', '--no-build', '--', screens, 'primer')
        run('dotnet', 'run', '--project', 'tests/FretStudio.DesktopTests',
            '-c', 'Release', '--no-build', '--', screens, 'shifts')
    for rid in ARCHES:
        run('dotnet', 'publish', 'src/FretStudio', '-c', 'Release', '-r', rid,
            '--self-contained', 'true', '-o', ART / rid, '-p:RestoreLockedMode=true')
        if WIN and rid == ('win-arm64' if platform.machine().lower() in {'aarch64', 'arm64'} else 'win-x64'):
            run('pwsh', '-NoProfile', '-File', 'tests/Smoke.ps1', '-Executable',
                ART / rid / 'FretStudio.exe')
    if not WIN:
        print('Cross-compile only. Run the desktop tests and tests/Smoke.ps1 on Windows before distribution.')


def check_pe(exe, machine):
    with exe.open('rb') as stream:
        if stream.read(2) != b'MZ':
            raise ValueError(f'Invalid Windows executable {exe}')
        stream.seek(0x3c)
        stream.seek(struct.unpack('<I', stream.read(4))[0])
        if stream.read(4) != b'PE\0\0' or struct.unpack('<H', stream.read(2))[0] != machine:
            raise ValueError(f'Unexpected CPU target {exe}')


def digest(path):
    checksum = hashlib.sha256()
    with path.open('rb') as stream:
        for data in iter(lambda: stream.read(1 << 20), b''):
            checksum.update(data)
    return checksum.hexdigest()


def sources():
    # Never bundle an active library, local user settings, the .git directory or build outputs.
    for name in ['.gitattributes', '.gitignore', '.editorconfig', '.csharpierrc.json', 'Directory.Build.props',
                 'FretStudio.slnx', 'global.json', 'LICENSE', 'README.md']:
        yield ROOT / name
    for directory in ['.github/workflows', 'docs', 'samples', 'src', 'tests', 'third-party', 'tools']:
        for file in sorted((ROOT / directory).rglob('*')):
            if not file.is_file() or file.is_symlink():
                continue
            if set(file.relative_to(ROOT).parts) & {'bin', 'obj', '__pycache__', '.vs', '.idea'}:
                continue
            if file.parent == ROOT / 'docs/media' and file.suffix.lower() in {'.gif', '.mp4'}:
                yield file
                continue
            if file.suffix.lower() in {'.cs', '.xaml', '.csproj', '.onnx', '.bin', '.otf', '.png', '.ico', '.manifest',
                                       '.py', '.ps1', '.yml', '.txt', '.md', '.mp3', '.mid', '.musicxml', '.fret',
                                       '.csv'} or file.name in {'icons.json', 'packages.lock.json',
                                                                'electric-sources.json', 'timbre.json'}:
                yield file


def package(directory, *, zip_only=False):
    for rid, machine in ARCHES.items():
        source = ART / rid / 'FretStudio.exe'
        check_pe(source, machine)
        target = directory / f'{PREFIX}-{rid}.exe'
        if not zip_only:
            shutil.copy2(source, target)
        with ZipFile(target.with_suffix('.zip'), 'w', ZIP_DEFLATED) as package:
            package.write(source, 'FretStudio.exe', compress_type=ZIP_STORED)
            package.write(ROOT / 'LICENSE', 'LICENSE')
            package.write(ROOT / 'docs/QuickStart.md', '快速上手.md')
            package.write(ROOT / 'docs/Transcription.md', '电吉他识谱.md')
            package.writestr('便携启动.cmd', '@echo off\r\nstart "" "%~dp0FretStudio.exe" --portable\r\n')
            for example in ('海岸晨光.mp3', '海岸晨光.fret', '海岸晨光.mid', '海岸晨光.musicxml',
                            '微光练习曲.fret', '越岭练习曲.fret'):
                package.write(ROOT / 'samples' / example, '示例/' + example)
            for file in sorted((ROOT / 'third-party').glob('*.txt')):
                package.write(file, 'third-party/' + file.name)
    with ZipFile(directory / f'{PREFIX}-source.zip', 'w', ZIP_DEFLATED) as archive:
        for file in sources():
            archive.write(file, 'fret-studio/' + file.relative_to(ROOT).as_posix())
    for file in directory.glob('*.zip'):
        with ZipFile(file) as archive:
            if archive.testzip() is not None:
                raise ValueError(f'Archive verification failed: {file}')
    sums = [digest(file) + '  ' + file.name for file in sorted(directory.iterdir())]
    (directory / 'SHA256SUMS.txt').write_text('\n'.join(sums) + '\n', encoding='ascii')
    DIST.mkdir(exist_ok=True)
    for file in directory.iterdir():
        file.replace(DIST / file.name)
    print(f'Local output: {DIST}')
    print(*sums, sep='\n')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--package-only', action='store_true',
                        help='Package already verified builds in artifacts/win-*.')
    parser.add_argument('--zip-only', action='store_true',
                        help='Skip duplicate standalone executable copies in dist.')
    args = parser.parse_args()
    if not args.package_only:
        build()
    ART.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ART) as stage:
        package(Path(stage), zip_only=args.zip_only)


if __name__ == '__main__':
    main()
