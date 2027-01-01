"""Exercise CLI activation against isolated legacy and emergency-install layouts."""
import hashlib
import json
import subprocess
import tarfile
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


class CliAdoptionTests(unittest.TestCase):
    def exercise(self, layout, fail_restart=False, agy=None, wrong_checksum=False, onboard=False):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            local_bin = root / 'local-bin'
            usr_bin = root / 'usr-bin'
            local_bin.mkdir()
            usr_bin.mkdir()
            original = {}
            for name in ('codex', 'claude'):
                old = root / f'old-{name}'
                old.write_text('previous launcher')
                locations = [usr_bin] if layout == 'legacy' else [local_bin, usr_bin]
                for directory in locations:
                    launcher = directory / name
                    launcher.symlink_to(old)
                    original[launcher] = str(old)
            # The operator's emergency prefix is a valid previous launcher target.
            if layout == 'emergency':
                codex = root / 'releases/codex-0.166.0/node_modules/@openai/codex/bin/codex.js'
                codex.parent.mkdir(parents=True)
                codex.write_text('emergency codex')
                (usr_bin / 'codex').unlink()
                (usr_bin / 'codex').symlink_to(codex)
                original[usr_bin / 'codex'] = str(codex)
            if agy == 'legacy':
                old = root / 'old-agy'
                old.write_text('previous agy launcher')
                (usr_bin / 'agy').symlink_to(old)
                original[usr_bin / 'agy'] = str(old)
            if agy == 'wrapper':
                (local_bin / 'agy').write_text('custom agy wrapper')
            if agy is None:
                # The two-argument path must leave even a regular agy launcher alone.
                (local_bin / 'agy').write_text('untouched agy wrapper')
            archive = root / 'agy.tar.gz'
            payload = root / 'antigravity'
            payload.write_text('#!/bin/sh\n[ "$AGY_CLI_DISABLE_AUTO_UPDATE" = true ] || exit 1\n'
                               '[ "$1" = --version ] || exit 1\nprintf "1.5.30\\n"\n')
            payload.chmod(0o755)
            with tarfile.open(archive, 'w:gz') as stream:
                stream.add(payload, arcname='antigravity')
            pin = root / 'agy-release.json'
            pinned = json.loads((ROOT.parent / 'agy/agy-release.json').read_text())
            if not wrong_checksum:
                pinned['linux_amd64']['sha512'] = hashlib.sha512(archive.read_bytes()).hexdigest()
            pin.write_text(json.dumps(pinned))
            curl = local_bin / 'curl'
            curl.write_text(f'#!/bin/sh\nwhile [ "$1" != --output ]; do shift; done\ncp "{archive}" "$2"\n')
            curl.chmod(0o755)
            # Fake the user switch in this isolated test, keeping the real env and version probe.
            runuser = local_bin / 'runuser'
            runuser.write_text(f'#!/bin/sh\n[ "$1 $2 $3" = "-u nobody --" ] || exit 1\n'
                               f'touch "{root / "agy-probed"}"\nshift 3\nexec "$@"\n')
            runuser.chmod(0o755)
            npm = root / 'npm'
            npm.write_text('''#!/bin/bash
set -eu
mkdir -p "$3/node_modules/.bin"
for name in codex claude; do
  printf '#!/bin/sh\\nexit 0\\n' >"$3/node_modules/.bin/$name"
  chmod +x "$3/node_modules/.bin/$name"
done
''')
            npm.chmod(0o755)
            source = (ROOT / 'agent-runner-deploy').read_text()
            source = source.replace('-o root -g root ', '')
            source = source.replace('export PATH="', f'export PATH="{local_bin}:', 1)
            source = source.replace('readonly service_user="agent"', 'readonly service_user="nobody"')
            source = source.replace('readonly agy_pin="/etc/agent-host/agy-release.json"', f'readonly agy_pin="{pin}"')
            installer = ROOT.parent / 'agy/install-image-cli.sh'
            source = source.replace('readonly agy_installer="/usr/local/libexec/agent-runner-install-agy"',
                                    f'readonly agy_installer="{installer}"')
            source = source.replace('readonly cli_root="/opt/agent-cli"', f'readonly cli_root="{root}/managed"')
            source = source.replace('readonly npm_binary="/usr/bin/npm"', f'readonly npm_binary="{npm}"')
            source = source.replace('cli_launcher_dirs=(/usr/local/bin /usr/bin)', f'cli_launcher_dirs=("{local_bin}" "{usr_bin}")')
            self.assertNotIn('/usr/local/bin /usr/bin', source)
            helper = root / 'helper'
            helper.write_text(source)
            restart = 'return 1' if fail_restart else 'return 0'
            target = ' agy=1.5.30' if agy else ''
            command = 'install_onboarded_agy nobody' if onboard else f'update_clis 0.166.0 2.1.305{target}'
            harness = f'''set -euo pipefail
source {helper}
probe_staged_cli() {{ :; }}
assert_review_restart_is_safe() {{ :; }}
unit_main_pid() {{ echo 42; }}
restart_unit_and_wait_for_new_main_pid() {{ :; }}
best_effort_replace_unit() {{ :; }}
logger() {{ :; }}
chown() {{ :; }}
systemctl() {{ [[ "$1" != daemon-reload ]] || return 0; {restart}; }}
{command}
'''
            result = subprocess.run(['bash', '-c', harness], text=True, capture_output=True)
            if wrong_checksum or agy == 'wrapper':
                self.assertNotEqual(0, result.returncode, result.stdout)
                self.assertFalse((root / 'agy-probed').exists())
                self.assertFalse((root / 'managed/releases/agy-1.5.30').exists())
                self.assertFalse((root / 'managed/current').is_symlink())
                self.assertEqual([], list((root / 'managed/releases').glob('.staging.*')))
                for launcher, target in original.items():
                    self.assertEqual(target, str(launcher.readlink()))
                if agy == 'wrapper':
                    self.assertEqual('custom agy wrapper', (local_bin / 'agy').read_text())
                else:
                    self.assertIn('checksum', result.stderr.lower())
                return

            self.assertEqual(2 if fail_restart else 0, result.returncode, result.stderr)
            if onboard:
                self.assertTrue((root / 'agy-probed').exists())
                self.assertEqual(root / 'managed/releases/agy-1.5.30/agy', (local_bin / 'agy').readlink())
                self.assertFalse((root / 'managed/current').exists())
                return
            if agy:
                self.assertTrue((root / 'agy-probed').exists())
                installed = root / 'managed/releases/agy-1.5.30/agy'
                self.assertTrue(installed.is_file())
                if not fail_restart:
                    self.assertEqual(installed, (local_bin / 'agy').readlink())
                    if agy == 'legacy':
                        self.assertEqual(installed, (usr_bin / 'agy').readlink())
                    # The next agy update can reuse the same npm prefix.
                    repeat = subprocess.run(['bash', '-c', harness], text=True, capture_output=True)
                    self.assertEqual(0, repeat.returncode, repeat.stderr)
            if not fail_restart:
                for launcher in original:
                    if launcher.name != 'agy':
                        self.assertEqual(str(root / f'managed/current/node_modules/.bin/{launcher.name}'), str(launcher.readlink()))
                rollbacks = sorted((root / 'managed').glob('rollback-*.sh'), key=lambda path: path.stat().st_mtime_ns)
                for rollback in reversed(rollbacks):
                    self.assertEqual(0o600, rollback.stat().st_mode & 0o777)
                    subprocess.run(['bash', str(rollback)], check=True)
            for launcher, target in original.items():
                self.assertEqual(target, str(launcher.readlink()))
            if agy:
                self.assertFalse((local_bin / 'agy').is_symlink())
            else:
                self.assertEqual('untouched agy wrapper', (local_bin / 'agy').read_text())
            self.assertFalse((root / 'managed/current').is_symlink())

    def test_fresh_onboarding_installs_the_pin_without_switching_npm_packages(self):
        self.exercise('legacy', agy='new', onboard=True)

    def test_agy_install_adopts_symlinks_and_reuses_the_npm_release(self):
        self.exercise('legacy', agy='legacy')

    def test_agy_launcher_is_removed_if_restart_fails_after_first_install(self):
        self.exercise('legacy', agy='new', fail_restart=True)

    def test_agy_regular_launcher_is_refused(self):
        self.exercise('legacy', agy='wrapper')

    def test_agy_checksum_mismatch_preserves_launchers(self):
        self.exercise('legacy', agy='new', wrong_checksum=True)

    def test_legacy_usr_bin_launchers_are_adopted_and_rollback_restores_them(self):
        self.exercise('legacy')

    def test_emergency_prefix_and_both_launcher_locations_are_preserved(self):
        self.exercise('emergency')

    def test_failed_restart_restores_exact_previous_launchers(self):
        self.exercise('emergency', fail_restart=True)

    def test_regular_launcher_is_refused_before_install(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / 'codex').write_text('custom wrapper')
            source = (ROOT / 'agent-runner-deploy').read_text().replace('cli_launcher_dirs=(/usr/local/bin /usr/bin)', f'cli_launcher_dirs=("{root}")')
            helper = root / 'helper'
            helper.write_text(source)
            result = subprocess.run(['bash', '-c', f'source {helper}; cli_launchers codex'], capture_output=True, text=True)
            self.assertEqual(2, result.returncode)
            self.assertIn('must be a symbolic link', result.stderr)
            self.assertEqual('custom wrapper', (root / 'codex').read_text())

    def test_review_guard_uses_compatibility_agent_host_on_pre_release_layout(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            legacy = root / 'agent-runner'
            legacy.mkdir()
            (legacy / 'agent-host').write_text('#!/bin/sh\n')
            (legacy / 'agent-host').chmod(0o755)
            source = (ROOT / 'agent-runner-deploy').read_text()
            source = source.replace('readonly product_root="/opt/agent-host"', f'readonly product_root="{root}/agent-host"')
            source = source.replace('readonly compatibility_link="/opt/agent-runner"', f'readonly compatibility_link="{legacy}"')
            helper = root / 'helper'
            helper.write_text(source)
            probe = f'source {helper}; installed_agent_host_binary'
            result = subprocess.run(['bash', '-c', probe], capture_output=True, text=True, check=True)
            self.assertEqual(f'{legacy}/agent-host', result.stdout.strip())
            current = root / 'agent-host/current'
            current.mkdir(parents=True)
            (current / 'agent-host').write_text('#!/bin/sh\n')
            (current / 'agent-host').chmod(0o755)
            result = subprocess.run(['bash', '-c', probe], capture_output=True, text=True, check=True)
            self.assertEqual(f'{current}/agent-host', result.stdout.strip())
