#!/usr/bin/env python3
"""Check both configurations against a matching release and temporary certificates."""
import pathlib
import shutil
import subprocess
import tempfile
import unittest

STACK = pathlib.Path(__file__).resolve().parents[1] / 'deploy/compose/monolith-networked'


class AppsEdgeTests(unittest.TestCase):
    def test_disabled_and_enabled(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            stack = root / 'stack'
            shutil.copytree(STACK, stack)
            origin = root / 'data/origin-pull'
            origin.mkdir(parents=True)
            for name, common_name in [('ca', 'Local Test CA'), ('apps-origin', '*.example.test')]:
                subprocess.run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
                                '-subj', f'/CN={common_name}', '-keyout', str(origin / f'{name}.key'),
                                '-out', str(origin / f'{name}.pem')], check=True, capture_output=True)
            env = stack / '.env'
            baseline = '\n'.join(f'{key}={"a" * 64}' for key in (
                'STUDIO_API_DIGEST', 'STUDIO_WEB_DIGEST', 'STUDIO_EDGE_DIGEST',
                'STUDIO_OPERATIONS_SERVER_DIGEST', 'STUDIO_OPERATIONS_AGENT_DIGEST')) + '\n'
            baseline += (f'STUDIO_DATA_DIR={origin.parent}\nSTUDIO_CADDYFILE=./Caddyfile.cloudflare\n'
                         'STUDIO_PUBLIC_CLOUDFLARE_EDGE=true\nSTUDIO_ACCESS_AUTH_URL=https://access.example.test\n'
                         'STUDIO_ACCESS_MFA_ENFORCED=true\n')
            env.write_text(baseline)

            def check():
                return subprocess.run(['bash', str(stack / 'check-edge-config.sh'), str(STACK)],
                                      capture_output=True, text=True)

            result = check()
            self.assertEqual(0, result.returncode, result.stderr)
            enabled = ('STUDIO_APPS_ENABLED=true\nSTUDIO_APPS_DOMAIN=example.test\n'
                       'STUDIO_APPS_UPSTREAM=unix//run/studio-apps/edge.sock\n'
                       'STUDIO_APPS_SOCKET_DIR=/run/studio-apps\n')
            env.write_text(baseline + enabled)
            result = check()
            self.assertEqual(0, result.returncode, result.stderr)
            env.write_text(baseline + enabled.replace('example.test', 'wrong.test'))
            self.assertNotEqual(0, check().returncode)
            env.write_text(baseline + enabled)
            shutil.copy2(origin / 'ca.key', origin / 'apps-origin.key')
            self.assertNotEqual(0, check().returncode)
            (origin / 'apps-origin.key').unlink()
            self.assertNotEqual(0, check().returncode)


if __name__ == '__main__':
    unittest.main()
