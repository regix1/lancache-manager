import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import test from 'node:test';
import { bashPath, executable, runScript } from './shell-script.mjs';

const repositoryRoot = resolve(import.meta.dirname, '../..');
const hookPath = join(repositoryRoot, 'Web/scripts/git-hooks/pre-push');
const zeroSha = '0'.repeat(40);
const baseSha = '1'.repeat(40);
const headSha = '2'.repeat(40);

const runInTempRepo = (prepare) => {
  const root = mkdtempSync(join(tmpdir(), 'lcm-pre-push-'));
  const repo = join(root, 'repo');
  const bin = join(root, 'bin');
  const log = join(root, 'calls.log');
  const shRunner = join(root, 'run-sh.sh');
  mkdirSync(join(repo, 'Web'), { recursive: true });
  mkdirSync(bin);
  executable(shRunner, '#!/bin/sh\nexec sh "$@"\n');
  for (const tool of ['dotnet', 'npm', 'node', 'pwsh']) {
    executable(join(bin, tool), `#!/bin/sh\nprintf '${tool} %s\\n' "$*" >> "$CALL_LOG"\nexit 0\n`);
  }

  try {
    const { args, input, env = {} } = prepare({ root, repo, bin });
    const run = runScript(shRunner, args, {
      bin,
      input,
      env: { CALL_LOG: log, ...env }
    });
    const calls = readFileSync(log, 'utf8').trim().split('\n').filter(Boolean);
    return { run, calls };
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
};

const runWithStubs = ({ input, changedFiles = [], diffExit = 0, drainStdinInNpm = false }) =>
  runInTempRepo(({ root, repo, bin }) => {
    const diffOutput = join(root, 'diff.txt');
    writeFileSync(diffOutput, changedFiles.length > 0 ? `${changedFiles.join('\n')}\n` : '');
    executable(
      join(bin, 'git'),
      `#!/bin/sh
printf 'git %s\\n' "$*" >> "$CALL_LOG"
if [ "$1" = "rev-parse" ] && [ "$2" = "--show-toplevel" ]; then
  printf '%s\\n' "$FAKE_REPO"
  exit 0
fi
for arg in "$@"; do
  if [ "$arg" = "diff" ]; then
    cat "$DIFF_OUTPUT"
    exit "$DIFF_EXIT"
  fi
done
exit 1
`
    );
    if (drainStdinInNpm) {
      executable(
        join(bin, 'npm'),
        '#!/bin/sh\ncat >/dev/null\nprintf \'npm %s\\n\' "$*" >> "$CALL_LOG"\nexit 0\n'
      );
    }
    return {
      args: [bashPath(hookPath), 'origin', 'made-up'],
      input,
      env: {
        FAKE_REPO: bashPath(repo),
        DIFF_OUTPUT: diffOutput,
        DIFF_EXIT: String(diffExit)
      }
    };
  });

const runWithRealGit = (prepare) =>
  runInTempRepo(({ repo }) => {
    const git = (...args) => {
      const result = spawnSync(
        'git',
        [
          '-C',
          repo,
          '-c',
          'user.name=Test User',
          '-c',
          'user.email=test@example.com',
          '-c',
          'commit.gpgsign=false',
          ...args
        ],
        { encoding: 'utf8' }
      );
      assert.equal(result.status, 0, result.stderr || result.stdout);
      return result.stdout.trim();
    };

    const init = spawnSync('git', ['init', repo], { encoding: 'utf8' });
    assert.equal(init.status, 0, init.stderr || init.stdout);
    // Keeps git's file watcher out of this short-lived repository, whatever the computer has set.
    git('config', 'core.fsmonitor', 'false');
    const { fromSha, toSha } = prepare({ repo, git });
    return {
      args: [
        '-c',
        'cd "$1" && shift && exec sh "$@"',
        'hook-runner',
        bashPath(repo),
        bashPath(hookPath),
        'origin',
        'made-up'
      ],
      input: refLine(toSha, fromSha)
    };
  });

const assertSkipped = (run, calls) => {
  assert.equal(run.status, 0, run.stderr);
  assert.equal(calls.filter((line) => line.startsWith('pwsh ')).length, 1);
  assert.equal(calls.filter((line) => line.startsWith('dotnet ')).length, 0);
  assert.match(run.stdout, /pre-push:.*skip.*no C#/i);
};

const assertFullCheck = (run, calls) => {
  assert.equal(run.status, 0, run.stderr);
  assert.equal(calls.filter((line) => line.startsWith('pwsh ')).length, 1);
  assert.equal(calls.filter((line) => line.startsWith('dotnet restore ')).length, 1);
  assert.equal(calls.filter((line) => line.startsWith('dotnet run ')).length, 1);
};

const refLine = (localSha = headSha, remoteSha = baseSha, ref = 'refs/heads/main') =>
  `${ref} ${localSha} ${ref} ${remoteSha}\n`;

test('H1 skips dotnet restore and cancellation check for a markdown-only push', () => {
  const { run, calls } = runWithStubs({
    input: refLine(),
    changedFiles: ['README.md']
  });
  assertSkipped(run, calls);
});

test('H2 runs the full check for a C# file change', () => {
  const { run, calls } = runWithStubs({
    input: refLine(),
    changedFiles: ['Api/LancacheManager/Example.cs']
  });
  assertFullCheck(run, calls);
});

test('H3 to H6 run the full check for every project and checker path', () => {
  const paths = [
    'Api/LancacheManager/LancacheManager.csproj',
    'lancache-manager.sln',
    'Directory.Build.props',
    'Directory.Build.targets',
    '.editorconfig',
    'global.json',
    'scripts/cancellation-allowlist.txt',
    'scripts/check-cancellation-tokens/Program.cs',
    'scripts/check-cancellation-tokens/rules.json'
  ];
  for (const path of paths) {
    const { run, calls } = runWithStubs({
      input: refLine(),
      changedFiles: [path]
    });
    assertFullCheck(run, calls);
  }
});

test('H7 runs the full check when any pushed branch contains C#', () => {
  const { run, calls } = runWithStubs({
    input:
      refLine(headSha, baseSha, 'refs/heads/one') + refLine(headSha, baseSha, 'refs/heads/two'),
    changedFiles: ['README.md', 'Tests/Example.cs']
  });
  assertFullCheck(run, calls);
});

test('H8 runs the full check for a new branch push', () => {
  const { run, calls } = runWithStubs({
    input: refLine(headSha, zeroSha),
    changedFiles: ['README.md']
  });
  assertFullCheck(run, calls);
});

test('H9 runs the full check for a branch deletion', () => {
  const { run, calls } = runWithStubs({
    input: refLine(zeroSha, baseSha),
    changedFiles: ['README.md']
  });
  assertFullCheck(run, calls);
});

test('H10 runs the full check and continues when git diff fails', () => {
  const { run, calls } = runWithStubs({
    input: refLine(),
    diffExit: 128
  });
  assertFullCheck(run, calls);
});

test('H11 runs the full check when stdin is empty', () => {
  const { run, calls } = runWithStubs({
    input: ''
  });
  assertFullCheck(run, calls);
});

test('H12 keeps the same decision even when npm drains stdin', () => {
  const skipped = runWithStubs({
    input: refLine(),
    changedFiles: ['README.md'],
    drainStdinInNpm: true
  });
  assertSkipped(skipped.run, skipped.calls);

  const checked = runWithStubs({
    input: refLine(),
    changedFiles: ['Api/LancacheManager/Example.cs'],
    drainStdinInNpm: true
  });
  assertFullCheck(checked.run, checked.calls);
});

test('H13 runs the full check when real git renames a C# file to another extension', () => {
  const { run, calls } = runWithRealGit(({ repo, git }) => {
    writeFileSync(join(repo, 'Foo.cs'), 'namespace Demo;\n\npublic sealed class Foo {}\n');
    git('add', 'Foo.cs');
    git('commit', '-m', 'add foo');
    const fromSha = git('rev-parse', 'HEAD');

    git('mv', 'Foo.cs', 'Foo.txt');
    git('commit', '-m', 'rename foo');
    const toSha = git('rev-parse', 'HEAD');
    return { fromSha, toSha };
  });
  assertFullCheck(run, calls);
});

test('H14 runs the full check when real git changes a C# file with a non-ASCII name', () => {
  const { run, calls } = runWithRealGit(({ repo, git }) => {
    writeFileSync(join(repo, 'README.md'), 'init\n');
    git('add', 'README.md');
    git('commit', '-m', 'init');
    const fromSha = git('rev-parse', 'HEAD');

    mkdirSync(join(repo, 'Api'), { recursive: true });
    writeFileSync(join(repo, 'Api', 'Café.cs'), 'namespace Demo;\n');
    git('add', 'Api/Café.cs');
    git('commit', '-m', 'add non-ascii cs');
    const toSha = git('rev-parse', 'HEAD');
    return { fromSha, toSha };
  });
  assertFullCheck(run, calls);
});
