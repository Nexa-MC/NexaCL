import hashlib
import json
from pathlib import Path
import shutil
import tempfile
import unittest
from unittest.mock import patch

import publish_updates
import test_sign
from refresh_sidecars import (MARKET, RIDS, SUMS, catalog_name, image_name, published_inputs,
                              read_sums, refresh, refreshable, upload_order)
from sign import sign_distribution, verify_signatures
from verify import expected_names

VERSION = '2.0.0.alpha.33'
PLUGIN = 'Nexa.Plugin.Sidecar'


def identity(path):
    return dict(sha256=hashlib.sha256(path.read_bytes()).hexdigest(), size=path.stat().st_size)


@unittest.skipUnless(shutil.which('gpg'), 'GnuPG required')
class MarketRefreshTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        test_sign.SigningTests.setUpClass()
        cls.keys = test_sign.SigningTests

    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        root = Path(self.temporary.name)
        self.release, self.work, self.images = root / 'release', root / 'work', root / 'images'
        for directory in (self.release, self.work, self.images):
            directory.mkdir()
        for name in expected_names(VERSION):
            (self.release / name).write_bytes(b'launcher package ' + name.encode())
        self.lock = dict(runtimeVersion='1.1.0', minimumHostVersion='2.0.0.alpha.20', artifacts={})
        for rid in RIDS:
            packages = []
            for package, text in ((MARKET, 'old market '), (PLUGIN, 'plugin ')):
                image = self.release / f'{package}-{rid}.nsc'
                image.write_bytes((text + rid).encode() * 8)
                packages.append(dict(id=package, version='1.0.2', minimumHostVersion='2.0.0.alpha.20', **identity(image)))
            (self.release / catalog_name(rid)).write_text(json.dumps(dict(schema=1, rid=rid, release=VERSION, packages=packages)))
            fresh = self.images / image_name(rid)
            fresh.write_bytes(('new market ' + rid).encode() * 8)
            self.lock['artifacts'][rid] = identity(fresh)
        sign_distribution(self.release, VERSION, self.keys.public, self.keys.private, '', self.keys.fingerprint)
        for name in published_inputs():
            shutil.copy2(self.release / name, self.work / name)

    def tearDown(self):
        self.temporary.cleanup()

    def run_refresh(self):
        return refresh(self.work, self.images, VERSION, self.lock, self.keys.public, self.keys.private, '', self.keys.fingerprint)

    def test_refresh_replaces_only_market_and_keeps_the_release_verifiable(self):
        before = read_sums(self.release / SUMS)
        names = self.run_refresh()
        self.assertEqual(refreshable(), names)
        for name in names:
            shutil.copy2(self.work / name, self.release / name)
        # The update repository re-verifies the complete distribution exactly like this.
        verify_signatures(self.release, VERSION, self.keys.public, self.keys.fingerprint)
        after = read_sums(self.release / SUMS)
        self.assertEqual(before.keys(), after.keys())
        for name in before.keys() - {n.removesuffix('.asc') for n in names}:
            self.assertEqual(before[name], after[name])
        catalog = json.loads((self.release / catalog_name('linux-x64')).read_text())
        market, plugin = catalog['packages']
        self.assertEqual((MARKET, '1.1.0'), (market['id'], market['version']))
        self.assertEqual(self.lock['artifacts']['linux-x64']['sha256'], market['sha256'])
        self.assertEqual((PLUGIN, '1.0.2'), (plugin['id'], plugin['version']))

    def test_downgrade_tampering_and_unsigned_inputs_are_rejected(self):
        self.lock['runtimeVersion'] = '1.0.2'
        with self.assertRaisesRegex(ValueError, 'raise'):
            self.run_refresh()
        self.lock['runtimeVersion'] = '1.1.0'
        image = self.images / image_name('osx-arm64')
        image.write_bytes(image.read_bytes() + b'!')
        with self.assertRaisesRegex(ValueError, 'reviewed build'):
            self.run_refresh()
        image.write_bytes(image.read_bytes()[:-1])
        catalog = self.work / catalog_name('win-x64')
        catalog.write_text(catalog.read_text().replace('1.0.2', '0.0.1'))
        with self.assertRaises(ValueError):
            self.run_refresh()

    def test_catalogs_are_published_after_the_bytes_they_name(self):
        order = upload_order(refreshable())
        last_image = max(i for i, name in enumerate(order) if '.nsc' in name)
        first_catalog = min(i for i, name in enumerate(order) if name.startswith('Nexa-Sidecars-'))
        self.assertLess(last_image, order.index(SUMS))
        self.assertLess(order.index(SUMS + '.asc'), first_catalog)
        self.assertLess(order.index(catalog_name('win-x64') + '.asc'), order.index(catalog_name('win-x64')))

    def mirror(self, changed):
        tag = 'v' + VERSION
        def row(path, value=None):
            return {'name': path.name, 'size': path.stat().st_size,
                    'digest': value or 'sha256:' + hashlib.sha256(path.read_bytes()).hexdigest(),
                    'browser_download_url': f'https://github.com/{publish_updates.DESTINATION}/releases/download/{tag}/{path.name}'}
        remote = {'tag_name': tag, 'draft': False,
                  'assets': [row(p, 'sha256:' + '0' * 64 if p.name in changed else None) for p in self.release.iterdir()]}
        uploads = []
        def command(*arguments):
            uploads.append(Path(arguments[-1]).name)
            remote['assets'] = [row(p) if p.name == uploads[-1] else a for a, p in zip(remote['assets'], self.release.iterdir())]
        with patch.object(publish_updates, 'api', side_effect=lambda *_: remote), patch.object(publish_updates, 'gh', side_effect=command):
            result = publish_updates.refresh_sidecars(publish_updates.DESTINATION, tag, self.release, VERSION)
        return result, uploads

    def test_update_repository_mirrors_only_the_market_update_set(self):
        changed = {catalog_name('linux-x64'), image_name('linux-x64'), SUMS}
        result, uploads = self.mirror(changed)
        self.assertTrue(result)
        self.assertEqual(sorted(changed), sorted(uploads))
        self.assertEqual((False, []), self.mirror(set()))
        with self.assertRaisesRegex(ValueError, 'refusing overwrite'):
            self.mirror({f'Nexa-{VERSION}-linux-x64.AppImage'})


if __name__ == '__main__':
    unittest.main()
