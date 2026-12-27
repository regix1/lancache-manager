import assert from 'node:assert/strict';
import {
  chmodSync,
  copyFileSync,
  mkdtempSync,
  mkdirSync,
  readFileSync,
  rmSync,
  writeFileSync
} from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import test from 'node:test';
import { executable, runScript } from './shell-script.mjs';

const repositoryRoot = resolve(import.meta.dirname, '../..');
const sourceScript = join(repositoryRoot, 'scripts/reset-main-admin-password.sh');
const entrypoint = readFileSync(join(repositoryRoot, 'entrypoint.sh'), 'utf8');
const dockerfile = readFileSync(join(repositoryRoot, 'Dockerfile'), 'utf8');
const englishGuide = readFileSync(
  join(repositoryRoot, 'docs-site/content/password-recovery.en.md'),
  'utf8'
);
const chineseGuide = readFileSync(
  join(repositoryRoot, 'docs-site/content/password-recovery.zh.md'),
  'utf8'
);

const localLayout = (curlBody) => {
  const root = mkdtempSync(join(tmpdir(), 'lcm-password-recovery-local-'));
  const data = join(root, 'data');
  const scripts = join(data, 'scripts');
  const security = join(data, 'security');
  const bin = join(root, 'bin');
  mkdirSync(scripts, { recursive: true });
  mkdirSync(security);
  mkdirSync(bin);
  const script = join(scripts, 'reset-main-admin-password.sh');
  copyFileSync(sourceScript, script);
  chmodSync(script, 0o755);
  writeFileSync(join(security, 'api_key.txt'), 'key-that-must-not-be-printed\n');
  writeFileSync(join(security, 'recovery_token.txt'), `${'a'.repeat(64)}\n`);
  // Drains stdin before answering, the way jq does when it reads its inputs. Without the drain the
  // shim exits while the script is still writing the payload, and the SIGPIPE that kills the writer
  // becomes the pipeline's status under `set -o pipefail` even though the request itself succeeded.
  executable(join(bin, 'jq'), '#!/bin/sh\ncat >/dev/null\nprintf "{}\\n"\n');
  executable(join(bin, 'curl'), curlBody);
  return { root, script, bin };
};

test('the recovery script runs from the image and the start removes the copy in the data folder', () => {
  assert.match(dockerfile, /COPY scripts\/ \/scripts\//);
  assert.match(
    entrypoint,
    /\[ -L \/data\/scripts \] \|\| rm -f \/data\/scripts\/reset-main-admin-password\.sh/
  );
  assert.doesNotMatch(entrypoint, /\b(install|cp|mv|chown)\b[^\n]*\/data\/scripts/);
});

test('the host-side script restarts and enters the selected container', () => {
  const root = mkdtempSync(join(tmpdir(), 'lcm-password-recovery-host-'));
  const bin = join(root, 'bin');
  const log = join(root, 'docker.log');
  mkdirSync(bin);
  executable(join(bin, 'docker'), `#!/bin/sh\nprintf '%s\\n' "$*" >> "$DOCKER_LOG"\nexit 0\n`);

  try {
    const run = runScript(sourceScript, ['--container', 'custom-lcm'], {
      bin,
      env: { DOCKER_LOG: log }
    });

    assert.equal(run.status, 0, run.stderr);
    assert.deepEqual(readFileSync(log, 'utf8').trim().split('\n'), [
      'inspect custom-lcm',
      'restart custom-lcm',
      'exec -it custom-lcm /scripts/reset-main-admin-password.sh --inside-container'
    ]);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test('the host-side script forwards the username and pipes the password in', () => {
  const root = mkdtempSync(join(tmpdir(), 'lcm-password-recovery-host-args-'));
  const bin = join(root, 'bin');
  const log = join(root, 'docker.log');
  mkdirSync(bin);
  executable(join(bin, 'docker'), `#!/bin/sh\nprintf '%s\\n' "$*" >> "$DOCKER_LOG"\nexit 0\n`);

  try {
    const run = runScript(
      sourceScript,
      ['--container', 'custom-lcm', '--username', 'owner', '--password-stdin'],
      { bin, env: { DOCKER_LOG: log } }
    );

    assert.equal(run.status, 0, run.stderr);
    assert.deepEqual(readFileSync(log, 'utf8').trim().split('\n'), [
      'inspect custom-lcm',
      'restart custom-lcm',
      'exec -i custom-lcm /scripts/reset-main-admin-password.sh --inside-container --username owner --password-stdin'
    ]);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test('partial command credentials are refused before recovery starts', () => {
  for (const args of [
    ['--local', '--username', 'owner'],
    ['--local', '--password-stdin']
  ]) {
    const run = runScript(sourceScript, args, { input: 'NewPassword-2026\n' });

    assert.equal(run.status, 2);
    assert.match(
      run.stderr,
      /--username and --password-stdin must be used together\. Omit both to finish in the browser\./
    );
    assert.doesNotMatch(run.stdout, /Waiting for LANCache Manager/);
  }
});

test('local recovery without credentials opens the window and leaves the prompt to the app', () => {
  const { root, script, bin } = localLayout(
    `#!/bin/sh\ncase "$*" in\n  *"/health"*) exit 0 ;;\n  *"/open-main-admin-recovery"*) cat >/dev/null; printf '{"success":true}\\n' ;;\n  *) echo unexpected >&2; exit 1 ;;\nesac\n`
  );

  try {
    const run = runScript(script, ['--local', '--url', 'http://127.0.0.1:8080'], { bin });

    assert.equal(run.status, 0, run.stderr);
    assert.match(run.stdout, /The recovery window is open for one hour\./);
    assert.match(run.stdout, /Open LANCache Manager in your browser\./);
    assert.doesNotMatch(run.stdout, /Main administrator username/);
    assert.doesNotMatch(run.stdout, /"success":true/);
    assert.doesNotMatch(run.stdout + run.stderr, /key-that-must-not-be-printed/);
    assert.equal((run.stdout + run.stderr).includes('a'.repeat(64)), false);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test('local recovery refuses to proceed without the host token file', () => {
  const { root, script, bin } = localLayout('#!/bin/sh\nexit 0\n');
  try {
    rmSync(join(root, 'data', 'security', 'recovery_token.txt'));
    const run = runScript(script, ['--local', '--url', 'http://127.0.0.1:8080'], { bin });
    assert.equal(run.status, 1);
    assert.match(run.stderr, /host recovery token could not be read/);
    assert.doesNotMatch(run.stdout + run.stderr, /key-that-must-not-be-printed/);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test('local recovery takes the username in the command and the password on stdin', () => {
  const { root, script, bin } = localLayout(
    `#!/bin/sh\ncase "$*" in\n  *"/health"*) exit 0 ;;\n  *"/open-main-admin-recovery"*) cat >/dev/null; printf '{"success":true}\\n' ;;\n  *"/recover-main-admin"*) cat >/dev/null; printf '{"success":true,"message":"Password reset"}\\n' ;;\n  *) echo unexpected >&2; exit 1 ;;\nesac\n`
  );

  try {
    const run = runScript(
      script,
      ['--local', '--url', 'http://127.0.0.1:8080', '--username', 'owner', '--password-stdin'],
      {
        bin,
        input: 'NewPassword-2026\n'
      }
    );

    assert.equal(run.status, 0, run.stderr);
    assert.doesNotMatch(run.stdout, /Open LANCache Manager in your browser/);
    assert.match(run.stdout, /"success":true/);
    assert.match(run.stdout, /Password reset\. Sign in with the new password\./);
    assert.doesNotMatch(run.stdout + run.stderr, /key-that-must-not-be-printed/);
    assert.doesNotMatch(run.stdout + run.stderr, /NewPassword-2026/);
    assert.equal((run.stdout + run.stderr).includes('a'.repeat(64)), false);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test('both guides send omitted credentials to the browser', () => {
  for (const guide of [englishGuide, chineseGuide]) {
    assert.match(guide, /docker restart lancache-manager/);
    assert.match(
      guide,
      /docker exec -it lancache-manager \/scripts\/reset-main-admin-password\.sh/
    );
    assert.match(
      guide,
      /docker exec -i my-lancache-manager \/scripts\/reset-main-admin-password\.sh --username admin --password-stdin/
    );
    assert.match(
      guide,
      /--local --url http:\/\/127\.0\.0\.1:8080 --username admin --password-stdin/
    );
    assert.match(
      guide,
      /docker exec -i lancache-manager \/scripts\/reset-main-admin-password\.sh --username admin --password-stdin/
    );
    assert.doesNotMatch(guide, /--password(?!-stdin)/);
    assert.doesNotMatch(guide, /LCM_API_KEY|LCM_USERNAME|LCM_PASSWORD/);
    assert.doesNotMatch(guide, /never placed in the command line/);
    assert.doesNotMatch(guide, /the script prompts for them/);
  }

  assert.match(englishGuide, /setup screen/);
  assert.match(chineseGuide, /设置屏幕/);
});

const statusJqShim = `#!/bin/sh
body="$(cat)"
case "$*" in
  *".status"*)
    printf '%s' "$body" | sed -n 's/.*"status":"\\([^"]*\\)".*/\\1/p'
    ;;
  *)
    printf '{}\\n'
    ;;
esac
`;

test('local recovery waits while the database upgrade is running without spending retry rounds', () => {
  const { root, script, bin } = localLayout(
    `#!/bin/sh
case "$*" in
  *"/health"*)
    count=0
    if [ -f "$HEALTH_COUNT" ]; then count="$(cat "$HEALTH_COUNT")"; fi
    count=$((count + 1))
    printf '%s' "$count" > "$HEALTH_COUNT"
    if [ "$count" -le 61 ]; then
      printf '{"status":"running"}\\n'
    else
      printf '{"status":"healthy"}\\n'
    fi
    ;;
  *"/open-main-admin-recovery"*)
    cat >/dev/null
    count=0
    if [ -f "$HEALTH_COUNT" ]; then count="$(cat "$HEALTH_COUNT")"; fi
    if [ "$count" -le 61 ]; then
      printf '{"code":"databaseUpgradeRunning"}\\n' >&2
      exit 22
    fi
    printf '{"success":true}\\n'
    ;;
  *)
    echo unexpected >&2
    exit 1
    ;;
esac
`
  );
  executable(join(bin, 'jq'), statusJqShim);
  executable(join(bin, 'sleep'), '#!/bin/sh\nexit 0\n');
  const healthCount = join(root, 'health.count');

  try {
    const run = runScript(script, ['--local', '--url', 'http://127.0.0.1:8080'], {
      bin,
      env: { HEALTH_COUNT: healthCount }
    });

    assert.equal(run.status, 0, run.stderr);
    assert.equal(readFileSync(healthCount, 'utf8'), '62');
    assert.match(run.stdout, /The recovery window is open for one hour\./);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test('local recovery stops with one sentence when the database upgrade failed', () => {
  const { root, script, bin } = localLayout(
    `#!/bin/sh
case "$*" in
  *"/health"*) printf '{"status":"failed"}\\n' ;;
  *"/open-main-admin-recovery"*) echo unexpected >&2; exit 1 ;;
  *) echo unexpected >&2; exit 1 ;;
esac
`
  );
  executable(join(bin, 'jq'), statusJqShim);

  try {
    const run = runScript(script, ['--local', '--url', 'http://127.0.0.1:8080'], { bin });

    assert.equal(run.status, 1);
    assert.match(run.stderr, /database upgrade failed/i);
    assert.doesNotMatch(run.stderr, /unexpected/);
    assert.doesNotMatch(run.stdout, /The recovery window is open/);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});
