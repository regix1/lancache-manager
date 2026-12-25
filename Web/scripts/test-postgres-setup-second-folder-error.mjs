import assert from 'node:assert/strict';
import { readdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import test from 'node:test';
import { withDisk } from './shell-script.mjs';

test('a start that cannot check /var/lib/postgresql/data for a database ends, says why and leaves /data empty', () => {
  withDisk('#!/bin/sh\necho "pg_ctl ran"\n', ({ disk, second, start }) => {
    // A path below a file answers "Not a directory", for root too.
    writeFileSync(second, '');

    const run = start();

    assert.equal(run.status, 1, run.stdout + run.stderr);
    assert.match(
      run.stdout,
      /ERROR: could not check \S*\/var\/lib\/postgresql\/data for an existing database: .*Not a directory/
    );
    assert.match(run.stdout, /No database was created or changed/);
    assert.doesNotMatch(run.stdout, /pg_ctl ran/);
    assert.deepEqual(readdirSync(join(disk, 'data')), []);
  });
});
