"""Replace the Market image of an existing public release; launcher packages stay untouched.

The launcher only reads Sidecar updates from signed catalogs inside a launcher
release. This rewrites exactly the Market images, the six catalogs and
SHA256SUMS of that release, signs them with the publisher key and leaves every
other published byte (installers, portable packages, Nexa-Release.json and the
differential index) as it is.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess

from manifest import release_channel
from market_ci import PACKAGE as MARKET, built_lock
from sidecar_catalog import RIDS
from sign import FINGERPRINT, gpg, import_public, keyring, sign_files

ROOT = Path(__file__).resolve().parents[2]
SOURCE = 'Nexa-MC/NexaCL'
SUMS = 'SHA256SUMS'


def catalog_name(rid):
    return f'Nexa-Sidecars-{rid}.json'


def image_name(rid):
    return f'{MARKET}-{rid}.nsc'


def refreshable():
    """Assets a Market refresh may replace in a published release."""
    names = {SUMS} | {catalog_name(rid) for rid in RIDS} | {image_name(rid) for rid in RIDS}
    return names | {name + '.asc' for name in names}


def published_inputs():
    """The published assets the refresh reads before it writes anything."""
    names = {SUMS} | {catalog_name(rid) for rid in RIDS}
    return names | {name + '.asc' for name in names}


def runtime_version(value):
    if not isinstance(value, str) or not re.fullmatch(r'[0-9]+\.[0-9]+\.[0-9]+', value):
        raise ValueError('Market refresh requires a plain runtime version')
    return tuple(int(part) for part in value.split('.'))


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def verify_files(directory, names, public, fingerprint):
    with keyring() as home:
        import_public(home, public, fingerprint)
        for name in sorted(names):
            status = gpg(home, '--status-fd', '1', '--verify', str(directory / (name + '.asc')), str(directory / name))
            signers = [line.split()[2].decode('ascii') for line in status.splitlines() if line.startswith(b'[GNUPG:] VALIDSIG ')]
            if signers != [fingerprint]:
                raise ValueError('Published asset was not signed by the pinned publisher')


def read_sums(path):
    sums = {}
    for line in path.read_text(encoding='utf-8').splitlines():
        match = re.fullmatch(r'([0-9a-f]{64})  ([A-Za-z0-9._-]{1,240})', line)
        if not match or match[2] in sums:
            raise ValueError('Invalid published checksum list')
        sums[match[2]] = match[1]
    return sums


def refresh(directory, images, version, lock, public, private, passphrase, fingerprint=FINGERPRINT):
    """Rewrite the Market entries in `directory`; return the names to upload."""
    release_channel(version)
    present = {path.name for path in directory.iterdir()}
    if present != published_inputs():
        raise ValueError('Refresh expects exactly the published catalogs and checksum list')
    verify_files(directory, {SUMS} | {catalog_name(rid) for rid in RIDS}, public, fingerprint)
    sums = read_sums(directory / SUMS)
    new_version = runtime_version(lock['runtimeVersion'])
    changed = {SUMS}
    for rid in RIDS:
        image = images / image_name(rid)
        artifact = lock['artifacts'][rid]
        if image.is_symlink() or not image.is_file() or image.stat().st_size != artifact['size'] or digest(image) != artifact['sha256']:
            raise ValueError('Market image differs from this run\'s reviewed build')
        if image_name(rid) not in sums or catalog_name(rid) not in sums:
            raise ValueError('Release does not publish Market as an independent update')
        path = directory / catalog_name(rid)
        catalog = json.loads(path.read_text(encoding='utf-8'))
        if catalog.get('schema') != 1 or catalog.get('rid') != rid or catalog.get('release') != version:
            raise ValueError('Published catalog identity mismatch')
        entries = [entry for entry in catalog['packages'] if entry.get('id') == MARKET]
        if len(entries) != 1:
            raise ValueError('Published catalog has no Market entry')
        if runtime_version(entries[0].get('version')) >= new_version:
            raise ValueError('Market refresh must raise the published runtime version')
        release_channel(lock['minimumHostVersion'])
        entries[0].update(version=lock['runtimeVersion'], sha256=artifact['sha256'], size=artifact['size'],
                          minimumHostVersion=lock['minimumHostVersion'])
        catalog['packages'].sort(key=lambda entry: entry['id'])
        path.write_text(json.dumps(catalog, indent=2) + '\n', encoding='utf-8')
        target = directory / image_name(rid)
        shutil.copyfile(image, target)
        sums[catalog_name(rid)] = digest(path)
        sums[image_name(rid)] = artifact['sha256']
        changed |= {catalog_name(rid), image_name(rid)}
    (directory / SUMS).write_text(''.join(f'{sums[name]}  {name}\n' for name in sorted(sums)), encoding='utf-8')
    for name in changed:
        (directory / (name + '.asc')).unlink(missing_ok=True)
    sign_files(directory, changed, public, private, passphrase, fingerprint)
    verify_files(directory, changed, public, fingerprint)
    names = changed | {name + '.asc' for name in changed}
    if not names <= refreshable():
        raise ValueError('Refresh touched an unexpected asset')
    return names


def upload_order(names):
    """Images first, catalogs last: a catalog never names bytes that are not yet published."""
    def rank(name):
        stem = name.removesuffix('.asc')
        group = 0 if stem.endswith('.nsc') else 1 if stem == SUMS else 2
        # Within a catalog pair the signature goes first; the client fetches the catalog first.
        return group, stem, 0 if name.endswith('.asc') else 1
    return sorted(names, key=rank)


def gh(*arguments, capture=False):
    result = subprocess.run(['gh', *map(str, arguments)], capture_output=True, text=True, check=False)
    if result.returncode:
        raise RuntimeError('GitHub release operation failed; check repository access and workflow permissions')
    return result.stdout


def published(tag):
    release = json.loads(gh('api', f'repos/{SOURCE}/releases/tags/{tag}'))
    version = tag.removeprefix('v')
    if (release.get('tag_name') != tag or release.get('draft') is not False
            or release.get('prerelease') is not (release_channel(version) != 'stable')):
        raise ValueError('Refresh requires an existing public launcher release')
    return version, {asset['name']: asset.get('digest') for asset in release['assets']}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--tag', required=True)
    parser.add_argument('--images', required=True, type=Path)
    parser.add_argument('--provenance', required=True, type=Path)
    parser.add_argument('--work', required=True, type=Path)
    args = parser.parse_args()
    if not re.fullmatch(r'v[0-9A-Za-z.]{1,64}', args.tag):
        raise ValueError('Invalid release tag')
    version, before = published(args.tag)
    if not refreshable() <= before.keys():
        raise ValueError('Release does not publish the complete Market update set')
    lock = built_lock(args.provenance, RIDS)
    args.work.mkdir(parents=True, exist_ok=False)
    for name in sorted(published_inputs()):
        gh('release', 'download', args.tag, '--repo', SOURCE, '--pattern', name, '--dir', args.work)
    names = refresh(args.work, args.images, version, lock, (ROOT / 'GPG-PUBLIC-KEY.asc').read_bytes(),
                    os.environ.get('GPG_PRIVATE_KEY', ''), os.environ.get('GPG_PASSPHRASE', ''))
    for name in upload_order(names):
        gh('release', 'upload', args.tag, '--repo', SOURCE, '--clobber', args.work / name)
    _, after = published(args.tag)
    expected = {name: 'sha256:' + digest(args.work / name) for name in names}
    if any(after.get(name) != value for name, value in expected.items()) or after.keys() != before.keys():
        raise ValueError('Published release does not match the refreshed assets')
    if any(after[name] != before[name] for name in before.keys() - names):
        raise ValueError('Refresh changed an asset outside the Market update set')
    print(f'Refreshed Market {lock["runtimeVersion"]} in {SOURCE} {args.tag}')


if __name__ == '__main__':
    main()
