import assert from 'node:assert/strict';
import { chmodSync, mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { delimiter, join, resolve } from 'node:path';
import { spawnSync } from 'node:child_process';

export const bash =
  process.platform === 'win32' ? join(process.env.ProgramFiles, 'Git', 'bin', 'bash.exe') : 'bash';

export const bashPath = (path) => {
  const normalized = path.replaceAll('\\', '/');
  const drivePath = /^([A-Za-z]):\/(.*)$/.exec(normalized);
  return drivePath ? `/${drivePath[1].toLowerCase()}/${drivePath[2]}` : normalized;
};

export const shimmedPath = (bin) => `${bin}${delimiter}${process.env.PATH ?? ''}`;

export const runScript = (script, args, { bin, input, env = {} } = {}) => {
  const command = [bashPath(script), ...args];
  const bashArgs =
    process.platform === 'win32' && bin
      ? ['-c', 'PATH="$1:$PATH"; shift; exec "$@"', 'test-shell', bashPath(bin), ...command]
      : command;
  const childEnv = { ...process.env, ...env };
  if (bin && process.platform !== 'win32') childEnv.PATH = shimmedPath(bin);
  return spawnSync(bash, bashArgs, { encoding: 'utf8', input, env: childEnv });
};

export const executable = (path, contents) => {
  writeFileSync(path, contents);
  chmodSync(path, 0o755);
};

const repositoryRoot = resolve(import.meta.dirname, '../..');
const setupScriptPath = join(repositoryRoot, 'scripts/postgres-setup.sh');
const originalConfigLine = 'PG_CONFIG="/data/config/postgres-credentials.json"';

// Without fileContents there is no credentials file. With refuseFolder its folder refuses root as well: a file
// test answers "no" and only the read says why. No file mode stops root, so a `cat` on the PATH refuses.
// With pgCtl, the text of a stand-in pg_ctl, the script starts the embedded server on an existing cluster: its
// folders move under the temporary root, and su, chown, pg_isready and psql answer as they do on a running server.
// With disk, a folder of the test that outlives one start, /data and /var/lib/postgresql/data lie in it as the test
// left them, and a stand-in initdb makes a new cluster where the script asks for one.
export const runSetup = ({
  fileContents,
  refuseFolder = false,
  failRead = false,
  failReadOutput = '',
  withJq = false,
  jqValidJson = true,
  jqUsername = '',
  jqPassword = '',
  jqHost = '',
  jqPort = '',
  jqDatabase = '',
  pgCtl,
  disk,
  envOverrides = {},
  unsetVars = [],
  printVars = []
}) => {
  const root = mkdtempSync(join(tmpdir(), 'lcm-pg-setup-'));
  const bin = join(root, 'bin');
  const configPath = join(root, 'postgres-credentials.json');
  const setupCopy = join(root, 'postgres-setup.sh');
  const harness = join(root, 'source-setup.sh');
  const jqMarker = join(root, 'jq-called.txt');
  mkdirSync(bin);
  if (refuseFolder) {
    executable(
      join(bin, 'cat'),
      `#!/bin/sh
for path in "$@"; do :; done
printf 'cat: %s: Permission denied\\n' "$path" >&2
exit 1
`
    );
  } else if (fileContents !== undefined) {
    writeFileSync(configPath, fileContents);
  }

  const source = readFileSync(setupScriptPath, 'utf8');
  assert.equal(
    source.split(originalConfigLine).length - 1,
    1,
    'expected exactly one PG_CONFIG assignment line in scripts/postgres-setup.sh'
  );
  let setup = source.replace(originalConfigLine, `PG_CONFIG="${bashPath(configPath)}"`);
  if (pgCtl !== undefined) {
    const cluster = join(root, 'cluster');
    const programs = join(root, 'postgresql');
    if (disk === undefined) {
      mkdirSync(cluster);
      writeFileSync(join(cluster, 'PG_VERSION'), '17\n');
    }
    mkdirSync(join(programs, '17/bin'), { recursive: true });
    executable(join(programs, '17/bin/pg_ctl'), pgCtl);
    executable(join(programs, '17/bin/initdb'), '#!/bin/sh\necho 17 > "$2/PG_VERSION"\n');
    executable(join(bin, 'su'), '#!/bin/bash\nexec bash -c "$4"\n');
    executable(join(bin, 'chown'), '#!/bin/sh\nexit 0\n');
    executable(join(bin, 'pg_isready'), '#!/bin/sh\nexit 0\n');
    executable(join(bin, 'psql'), '#!/bin/sh\nwhile read -r line; do :; done\nexit 0\n');
    for (const [shipped, moved] of [
      ...(disk === undefined
        ? [['PGDATA_PRIMARY="/data/postgresql"', `PGDATA_PRIMARY="${bashPath(cluster)}"`]]
        : [
            ['"/data', `"${bashPath(join(disk, 'data'))}`],
            ['"/var/lib/postgresql', `"${bashPath(join(disk, 'var/lib/postgresql'))}`]
          ]),
      ['PG_LOG="/var/log/postgresql.log"', `PG_LOG="${bashPath(join(root, 'postgresql.log'))}"`],
      ['/usr/lib/postgresql/', `${bashPath(programs)}/`]
    ]) {
      assert.ok(setup.includes(shipped), `scripts/postgres-setup.sh no longer has ${shipped}`);
      setup = setup.replaceAll(shipped, moved);
    }
  }
  writeFileSync(setupCopy, setup);

  const prelude = [];
  for (const name of unsetVars) {
    prelude.push(`unset ${name}`);
  }
  if (failRead) {
    prelude.push(`cat() { printf '%s\\n' '${failReadOutput}'; return 1; }`);
  }
  if (!withJq) {
    prelude.push(
      'command() { if [ "$1" = "-v" ] && [ "$2" = "jq" ]; then return 1; fi; builtin command "$@"; }'
    );
  } else {
    executable(
      join(bin, 'jq'),
      `#!/bin/sh
printf '%s\\n' "$*" >> "$JQ_MARKER"
if [ "$1" = "-e" ] && [ "$2" = "." ]; then
  [ "$JQ_VALID_JSON" = "1" ] && exit 0 || exit 1
fi
case "$2" in
  ".username // empty") [ -n "$JQ_USERNAME" ] && printf '%s\\n' "$JQ_USERNAME" ;;
  ".password // empty") [ -n "$JQ_PASSWORD" ] && printf '%s\\n' "$JQ_PASSWORD" ;;
  ".host // empty") [ -n "$JQ_HOST" ] && printf '%s\\n' "$JQ_HOST" ;;
  ".port // empty") [ -n "$JQ_PORT" ] && printf '%s\\n' "$JQ_PORT" ;;
  ".database // empty") [ -n "$JQ_DATABASE" ] && printf '%s\\n' "$JQ_DATABASE" ;;
esac
exit 0
`
    );
  }

  const epilogue = printVars.map(
    (name) =>
      `if [ -n "\${${name}+x}" ]; then printf 'ENV:%s=%s\\n' '${name}' "$${name}"; else printf 'ENV:%s=<UNSET>\\n' '${name}'; fi`
  );

  writeFileSync(
    harness,
    `#!/bin/bash
${prelude.join('\n')}
source "${bashPath(setupCopy)}"
${epilogue.join('\n')}
`
  );

  try {
    const run = runScript(harness, [], {
      bin,
      env: {
        POSTGRES_MODE: pgCtl === undefined ? 'external' : 'embedded',
        POSTGRES_PASSWORD: '',
        POSTGRES_HOST: '',
        POSTGRES_USER: '',
        POSTGRES_PORT: '',
        POSTGRES_DB: '',
        JQ_MARKER: jqMarker,
        JQ_VALID_JSON: jqValidJson ? '1' : '0',
        JQ_USERNAME: jqUsername,
        JQ_PASSWORD: jqPassword,
        JQ_HOST: jqHost,
        JQ_PORT: jqPort,
        JQ_DATABASE: jqDatabase,
        ...envOverrides
      }
    });
    const jqCalled = withJq
      ? (() => {
          try {
            return readFileSync(jqMarker, 'utf8').length > 0;
          } catch {
            return false;
          }
        })()
      : false;
    return { run, jqCalled };
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
};

/**
 * A disk with `/data` and `/var/lib/postgresql`, and the two folders the database can be in;
 * `start` runs the setup script on it with `pgCtl`. Moved from
 * `test-postgres-setup-failing-second-folder.mjs`.
 */
export const withDisk = (pgCtl, check) => {
  const disk = mkdtempSync(join(tmpdir(), 'lcm-pg-disk-'));
  const first = join(disk, 'data/postgresql');
  const second = join(disk, 'var/lib/postgresql/data');
  mkdirSync(join(disk, 'data'));
  mkdirSync(join(disk, 'var/lib/postgresql'), { recursive: true });
  const start = () => runSetup({ pgCtl, disk }).run;
  try {
    check({ disk, first, second, start });
  } finally {
    rmSync(disk, { recursive: true, force: true });
  }
};
