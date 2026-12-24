import assert from 'node:assert/strict';
import {
  existsSync,
  mkdirSync,
  mkdtempSync,
  renameSync,
  rmSync,
  symlinkSync,
  unlinkSync,
  writeFileSync
} from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { runSetup } from './shell-script.mjs';

// Says which database the server opens: only the one the user already has holds the downloads file.
const pgCtl = `#!/bin/bash
if [ -f "$2/downloads" ]; then echo "opens the user's database"; else echo "opens an empty database"; fi
`;

const withDisk = (check) => {
  const disk = mkdtempSync(join(tmpdir(), 'lcm-pg-disk-'));
  const first = join(disk, 'data/postgresql');
  const second = join(disk, 'var/lib/postgresql/data');
  mkdirSync(join(disk, 'data'));
  mkdirSync(join(disk, 'var/lib/postgresql'), { recursive: true });
  const start = () => runSetup({ pgCtl, disk }).run;
  try {
    check({ first, second, start });
  } finally {
    rmSync(disk, { recursive: true, force: true });
  }
};

const createDatabase = (folder) => {
  mkdirSync(folder);
  writeFileSync(join(folder, 'PG_VERSION'), '17\n');
  writeFileSync(join(folder, 'downloads'), 'three years of downloads\n');
};

// A link to itself answers every read with an error that is not "No such file or directory", for root too.
const whileAnsweringWithAnError = (path, action) => {
  const aside = `${path}.aside`;
  renameSync(path, aside);
  symlinkSync(path, path, 'junction');
  try {
    return action();
  } finally {
    unlinkSync(path);
    renameSync(aside, path);
  }
};

for (const { name, failing } of [
  { name: 'the folder', failing: '' },
  { name: 'the version file in the folder', failing: 'PG_VERSION' }
]) {
  test(`a database in /var/lib/postgresql/data is still the one in use after a start at which ${name} answered with an error`, () => {
    withDisk(({ first, second, start }) => {
      createDatabase(second);
      const before = start();
      assert.equal(before.status, 0, before.stderr);
      assert.match(before.stdout, /opens the user's database/);

      const refused = whileAnsweringWithAnError(join(second, failing), start);
      const createdEmpty = existsSync(join(first, 'PG_VERSION'));
      const after = start();

      assert.match(
        after.stdout,
        /opens the user's database/,
        `the folder answers again, and the app still gets another database: ${after.stdout}${after.stderr}`
      );
      assert.equal(
        createdEmpty,
        false,
        `a new empty database was made while the old one could not be read: ${refused.stdout}`
      );
      assert.doesNotMatch(refused.stdout, /opens an empty database/);
    });
  });
}

test('a new install still gets a database in /data, and a database there opens whatever the other folder answers', () => {
  for (const secondIsThere of [false, true]) {
    withDisk(({ first, second, start }) => {
      if (secondIsThere) mkdirSync(second);
      const run = start();
      assert.equal(run.status, 0, run.stderr);
      assert.match(run.stdout, /opens an empty database/);
      assert.ok(existsSync(join(first, 'PG_VERSION')), run.stdout);
    });
  }

  withDisk(({ first, second, start }) => {
    createDatabase(first);
    mkdirSync(second);
    const run = whileAnsweringWithAnError(second, start);
    assert.equal(run.status, 0, run.stderr);
    assert.match(run.stdout, /opens the user's database/);
  });
});
