"""Restore pre-strategy dispatch in an isolated benchmark checkout, failing on drift.

ReadySendStrategy.patch restores direct primary dispatch from before
445869b2f3284ee82c7fcf40537eb4f498b104e2, written against current production code.
It contains only that dispatch: the shared primary send in RespireClient.ReadySend.cs
and its three typed callers in RespireClient.cs. Every other helper stays in place,
so the patch changes only when the primary dispatch itself changes. Apply the patch
in reverse to keep the baseline's runtime, dependencies, transport and other code
identical to the merge's first parent. If the candidate's patch does not match, try
the one committed with that parent so a reformat can still be benchmarked against
the previous source layout.
"""

import hashlib
import json
import os
import subprocess
import sys
from pathlib import Path

PATCH_NAME = 'ReadySendStrategy.patch'
CLIENT = 'src/Respire/RespireClient.cs'
STRATEGY = 'src/Respire/RespireClient.ReadySend.cs'
# The strategy's shared entry point: a sender type parameter replaces the three typed copies.
STRATEGY_ENTRY = 'SendOnReadyPrimaryAsync<TCommand, TResult, TSend>'


def git_environment() -> dict[str, str]:
    """Keep Git commands scoped to their explicit checkout, including from hooks."""
    return {key: value for key, value in os.environ.items()
            if key not in ('GIT_DIR', 'GIT_WORK_TREE', 'GIT_INDEX_FILE')}


def prepare(checkout: Path, evidence: Path) -> None:
    checkout = checkout.resolve()
    patches = (
        ('candidate', Path(__file__).resolve().parent / PATCH_NAME),
        ('baseline', checkout / 'scripts/benchmarks' / PATCH_NAME),
    )
    environment = git_environment()

    def git(*arguments: str) -> str:
        return subprocess.check_output(['git', '-C', str(checkout), *arguments],
                                       text=True, env=environment).strip()

    if Path(git('rev-parse', '--show-toplevel')).resolve() != checkout:
        raise RuntimeError('The baseline must be a separate checkout root.')
    if git('status', '--porcelain'):
        raise RuntimeError('The baseline checkout must be clean before applying the control.')

    paths = {CLIENT, STRATEGY}

    def hashes() -> dict[str, str | None]:
        return {path: hashlib.sha256((checkout / path).read_bytes()).hexdigest()
                if (checkout / path).exists() else None for path in sorted(paths)}

    before = hashes()
    patch = None
    for source, control_patch in patches:
        if not control_patch.is_file():
            continue
        check = subprocess.run(['git', '-C', str(checkout), 'apply', '--reverse', '--check', str(control_patch)],
                               capture_output=True, text=True, env=environment)
        if check.returncode == 0:
            patch = control_patch
            patch_source = source
            break
    if patch is None:
        raise RuntimeError(
            'ReadySendStrategy.patch no longer matches the baseline. In a separate clean checkout '
            'of the new baseline, manually restore only the pre-strategy dispatch from '
            '445869b2f3284ee82c7fcf40537eb4f498b104e2^: a direct send in each of the three typed '
            'callers in RespireClient.cs, and a raw-only SendOnReadyPrimaryAsync in '
            'RespireClient.ReadySend.cs. Leave every other helper unchanged. Save '
            'git diff -U1 --inter-hunk-context=30 -R for the two production paths, without its '
            'index lines, as the replacement patch. Build and validate the control and inspect the '
            'recorded source hashes before accepting it; do not copy an entire historical client file.'
        )
    git('apply', '--reverse', str(patch))
    if set(git('diff', '--name-only').splitlines()) != paths:
        raise RuntimeError('The control changed an unexpected set of production files.')
    # A baseline's own older control may delete the strategy file.
    if any((checkout / path).exists() and STRATEGY_ENTRY in (checkout / path).read_text() for path in paths):
        raise RuntimeError('The control still contains the shared strategy dispatch.')
    git('diff', '--check')
    evidence.write_text(json.dumps({
        'baseline_commit': git('rev-parse', 'HEAD'),
        'control': 'pre-strategy dispatch; reversed production-only patch',
        'patch_file': patch.name,
        'patch_source': patch_source,
        'patch_sha256': hashlib.sha256(patch.read_bytes()).hexdigest(),
        'before_sha256': before,
        'after_sha256': hashes(),
    }, indent=2) + '\n')
    evidence.with_suffix('.patch').write_text(git('diff', '--binary') + '\n')


if __name__ == '__main__':
    prepare(Path(sys.argv[1]), Path(sys.argv[2]))
