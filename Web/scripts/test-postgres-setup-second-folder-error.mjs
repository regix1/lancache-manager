import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { runSetup } from './shell-script.mjs';

test('a start that cannot check /var/lib/postgresql/data for a database ends, says why and leaves /data empty', () => {
  const disk = mkdtempSync(join(tmpdir(), 'lcm-pg-disk-'));
  try {
    mkdirSync(join(disk, 'data'));
    mkdirSync(join(disk, 'var/lib/postgresql'), { recursive: true });
    // A path below a file answers "Not a directory", for root too.
    writeFileSync(join(disk, 'var/lib/postgresql/data'), '');

    const { run } = runSetup({ pgCtl: '#!/bin/sh\necho "pg_ctl ran"\n', disk });

    assert.equal(run.status, 1, run.stdout + run.stderr);
    assert.match(
      run.stdout,
      /ERROR: could not check \S*\/var\/lib\/postgresql\/data for an existing database: .*Not a directory/
    );
    assert.match(run.stdout, /No database was created or changed/);
    assert.doesNotMatch(run.stdout, /pg_ctl ran/);
    assert.deepEqual(readdirSync(join(disk, 'data')), []);
  } finally {
    rmSync(disk, { recursive: true, force: true });
  }
});
