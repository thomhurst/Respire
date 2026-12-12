import os
import shutil
import subprocess
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

import yaml


ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / 'scripts/workflows/install-apt-packages.sh'
BASH = shutil.which('bash')


def write_stub(directory, name, body):
    path = directory / name
    path.write_text('#!/usr/bin/env bash\n' + body + '\n', encoding='utf-8', newline='\n')
    path.chmod(0o755)


@unittest.skipIf(BASH is None, 'bash is not available')
class InstallAptPackagesTests(unittest.TestCase):
    def run_script(
        self,
        *arguments,
        tools=(),
        headers=(),
        apt_update_results=('0',),
        apt_install_results=('0',),
        install_provides_tools=(),
        install_provides_headers=(),
        unavailable=(),
    ):
        with TemporaryDirectory() as temp:
            temp = Path(temp)
            bin_dir = temp / 'bin'
            include_dir = temp / 'include'
            bin_dir.mkdir()
            include_dir.mkdir()
            log = temp / 'apt.log'

            # Each apt-get subcommand takes its exit codes, one per call, from its own outcomes file.
            for subcommand, outcomes in (('update', apt_update_results), ('install', apt_install_results)):
                (temp / f'{subcommand}-results').write_text('\n'.join(outcomes) + '\n', encoding='utf-8', newline='\n')

            # A successful install creates these, as a real package would.
            provides = []

            for tool in install_provides_tools:
                path = (bin_dir / tool).as_posix()
                provides += [f'echo "exit 0" > "{path}"', f'chmod +x "{path}"']

            provides += [f': > "{(include_dir / header).as_posix()}"' for header in install_provides_headers]

            for header in headers:
                (include_dir / header).write_text('', encoding='utf-8')

            for tool in tools:
                write_stub(bin_dir, tool, 'exit 0')

            write_stub(bin_dir, 'sudo', '"$@"')
            write_stub(
                bin_dir,
                'apt-get',
                f'echo "apt-get $*" >> "{log.as_posix()}"\n'
                f'results="{temp.as_posix()}/$1-results"\n'
                'status="$(head -n 1 "$results")"\n'
                # Portable across GNU and BSD: BSD sed -i needs a suffix argument.
                'tail -n +2 "$results" > "$results.next" && mv "$results.next" "$results"\n'
                'if [ "$1" = install ] && [ "${status:-0}" = 0 ]; then\n'
                + ''.join(f'  {line}\n' for line in provides)
                + '  :\n'
                'fi\n'
                'exit "${status:-0}"',
            )
            write_stub(
                bin_dir,
                'apt-cache',
                'case " ' + ' '.join(unavailable) + ' " in *" $2 "*) exit 100 ;; esac\nexit 0',
            )

            environment = dict(os.environ)
            environment['PATH'] = bin_dir.as_posix() + os.pathsep + '/usr/bin' + os.pathsep + '/bin'
            environment['APT_PACKAGES_INCLUDE_DIR'] = include_dir.as_posix()
            completed = subprocess.run(
                [BASH, SCRIPT.as_posix(), *arguments],
                capture_output=True,
                text=True,
                env=environment,
                check=False,
            )
            calls = log.read_text(encoding='utf-8').splitlines() if log.exists() else []
            return completed, calls

    def test_skips_apt_when_image_provides_commands_and_headers(self):
        completed, calls = self.run_script(
            '--command', 'clang', '--header', 'zlib.h', 'clang', 'zlib1g-dev',
            tools=('clang',),
            headers=('zlib.h',),
        )

        self.assertEqual(completed.returncode, 0, completed.stdout + completed.stderr)
        self.assertEqual(calls, [])
        self.assertIn('skipping apt-get', completed.stdout)

    def test_installs_when_header_is_missing(self):
        completed, calls = self.run_script(
            '--command', 'clang', '--header', 'zlib.h', 'clang', 'zlib1g-dev',
            tools=('clang',),
        )

        # The stub install cannot create the header, so the post-install check reports it.
        self.assertEqual(completed.returncode, 1)
        self.assertEqual(calls, ['apt-get update', 'apt-get install -y clang zlib1g-dev'])
        self.assertIn('::error::Installing clang zlib1g-dev did not provide header zlib.h.', completed.stdout)

    def test_retries_update_once_after_failed_install(self):
        # The tool name must not exist on the host, which can already have strace (Git for Windows ships it).
        completed, calls = self.run_script(
            '--command', 'apt-test-missing-tool', 'apt-test-package',
            apt_install_results=('100', '0'),
        )

        # The stub cannot put the tool on PATH, so the post-install check still fails.
        self.assertEqual(
            calls,
            [
                'apt-get update',
                'apt-get install -y apt-test-package',
                'apt-get update',
                'apt-get install -y apt-test-package',
            ],
        )
        self.assertIn('retrying once', completed.stdout)
        self.assertIn('did not provide command apt-test-missing-tool', completed.stdout)

    def test_names_unavailable_package_when_retry_fails(self):
        completed, calls = self.run_script(
            '--command', 'clang', '--header', 'zlib.h', 'clang', 'zlib1g-dev',
            apt_install_results=('100', '100'),
            unavailable=('clang',),
        )

        self.assertEqual(completed.returncode, 1)
        self.assertEqual(len(calls), 4)
        self.assertIn('::error::apt-get cannot find package(s) clang.', completed.stdout)
        self.assertNotIn('zlib1g-dev. The runner', completed.stdout)

    def test_succeeds_when_install_provides_missing_requirements(self):
        completed, calls = self.run_script(
            '--command', 'apt-test-missing-tool', '--header', 'apt-test.h', 'apt-test-package',
            install_provides_tools=('apt-test-missing-tool',),
            install_provides_headers=('apt-test.h',),
        )

        self.assertEqual(completed.returncode, 0, completed.stdout + completed.stderr)
        self.assertEqual(calls, ['apt-get update', 'apt-get install -y apt-test-package'])
        self.assertNotIn('::error::', completed.stdout)

    def test_retries_after_failed_update_then_succeeds(self):
        completed, calls = self.run_script(
            '--command', 'apt-test-missing-tool', 'apt-test-package',
            apt_update_results=('100', '0'),
            install_provides_tools=('apt-test-missing-tool',),
        )

        self.assertEqual(completed.returncode, 0, completed.stdout + completed.stderr)
        self.assertEqual(calls, ['apt-get update', 'apt-get update', 'apt-get install -y apt-test-package'])
        self.assertIn('retrying once', completed.stdout)
        self.assertNotIn('::error::', completed.stdout)

    def test_fails_with_error_when_update_fails_twice(self):
        completed, calls = self.run_script(
            '--command', 'apt-test-missing-tool', 'apt-test-package',
            apt_update_results=('100', '100'),
            unavailable=('apt-test-package',),
        )

        self.assertEqual(completed.returncode, 1)
        self.assertEqual(calls, ['apt-get update', 'apt-get update'])
        self.assertIn('::error::apt-get cannot find package(s) apt-test-package.', completed.stdout)

    def test_rejects_option_without_value(self):
        for option in ('--command', '--header'):
            with self.subTest(option=option):
                completed, calls = self.run_script('clang', option)

                self.assertEqual(completed.returncode, 2)
                self.assertEqual(calls, [])
                self.assertIn(f'::error::install-apt-packages.sh option {option} needs a value', completed.stdout)

    def test_installs_unconditionally_without_checks(self):
        completed, calls = self.run_script('strace')

        self.assertEqual(completed.returncode, 0, completed.stdout + completed.stderr)
        self.assertEqual(calls, ['apt-get update', 'apt-get install -y strace'])


class InstallAptPackagesWorkflowTests(unittest.TestCase):
    def test_workflows_install_apt_packages_through_the_script(self):
        for path in (ROOT / '.github/workflows').glob('*.yml'):
            workflow = yaml.load(path.read_text(encoding='utf-8'), Loader=yaml.BaseLoader)
            for job in workflow.get('jobs', {}).values():
                for step in job.get('steps', []):
                    with self.subTest(workflow=path.name, step=step.get('name')):
                        self.assertNotIn('apt-get install', step.get('run', ''))


if __name__ == '__main__':
    unittest.main()
