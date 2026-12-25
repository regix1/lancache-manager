import assert from 'node:assert/strict';
import {
  existsSync,
  mkdirSync,
  mkdtempSync,
  readdirSync,
  readFileSync,
  rmSync,
  writeFileSync
} from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { runSetup } from './shell-script.mjs';

for (const { name, secondHoldsDatabase } of [
  { name: 'and /var/lib/postgresql/data holds a database', secondHoldsDatabase: true },
  { name: 'and /var/lib/postgresql/data is not there', secondHoldsDatabase: false }
]) {
  test(`a start that cannot check /data/postgresql for a database ${name} ends, says why and opens or makes none`, () => {
    const disk = mkdtempSync(join(tmpdir(), 'lcm-pg-disk-'));
    const second = join(disk, 'var/lib/postgresql/data');
    try {
      mkdirSync(join(disk, 'data'));
      mkdirSync(join(disk, 'var/lib/postgresql'), { recursive: true });
      // A path below a file answers "Not a directory", for root too.
      writeFileSync(join(disk, 'data/postgresql'), '');
      if (secondHoldsDatabase) {
        mkdirSync(second);
        writeFileSync(join(second, 'PG_VERSION'), '17\n');
      }

      const { run } = runSetup({ pgCtl: '#!/bin/sh\necho "pg_ctl ran"\n', disk });

      assert.match(
        run.stdout,
        /ERROR: could not check \S*\/data\/postgresql for an existing database: .*Not a directory/
      );
      assert.match(run.stdout, /No database was created or changed/);
      assert.equal(run.status, 1, run.stdout + run.stderr);
      assert.doesNotMatch(run.stdout, /pg_ctl ran|Using existing data|Creating an empty one/);
      assert.deepEqual(readdirSync(join(disk, 'data')), ['postgresql']);
      assert.equal(readFileSync(join(disk, 'data/postgresql'), 'utf8'), '');
      assert.equal(existsSync(second), secondHoldsDatabase);
      if (secondHoldsDatabase) {
        assert.deepEqual(readdirSync(second), ['PG_VERSION']);
      }
    } finally {
      rmSync(disk, { recursive: true, force: true });
    }
  });
}
