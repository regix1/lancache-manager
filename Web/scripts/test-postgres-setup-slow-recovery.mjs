import assert from 'node:assert/strict';
import test from 'node:test';
import { runSetup } from './shell-script.mjs';

// Like pg_ctl, it waits 60 seconds for the server unless -t names another limit, and gives up with exit 1 when
// the server needs longer. The time is compared, never waited for.
const pgCtlRecoveringFor = (seconds) => `#!/bin/bash
limit=60
while [ $# -gt 0 ]; do
  if [ "$1" = "-t" ]; then
    limit=$2
    shift
  fi
  shift
done
echo "waiting for server to start...."
if [ "$limit" -lt ${seconds} ]; then
  echo "pg_ctl: server did not start in time"
  exit 1
fi
echo "server started"
`;

test('a database that needs minutes to recover after an unclean stop still starts, and the log says why it takes long', () => {
  // Replaying 931 MB of write-ahead log took 88.4 s on a disk of 20 MB/s and 319.1 s on one of 5 MB/s.
  const silent = [];
  for (const seconds of [15, 89, 320]) {
    const { run } = runSetup({ pgCtl: pgCtlRecoveringFor(seconds) });
    const [beforeTheWait, afterTheWait] = run.stdout.split('waiting for server to start....');
    assert.notEqual(afterTheWait, undefined, `pg_ctl never ran: ${run.stdout}${run.stderr}`);
    assert.equal(
      run.status,
      0,
      `the container ends at the start when the database needs ${seconds} s to recover: ${afterTheWait}`
    );
    assert.match(afterTheWait, /PostgreSQL is ready/);
    if (!/\bminutes\b/.test(beforeTheWait)) silent.push(beforeTheWait);
  }
  assert.deepEqual(
    silent,
    [],
    'nothing in the log before the wait says that a start can take several minutes'
  );
});

test('a server that cannot start still ends the container at once', () => {
  const { run } = runSetup({
    pgCtl: '#!/bin/sh\necho "pg_ctl: could not start server"\nexit 1\n'
  });
  assert.equal(run.status, 1, run.stderr);
  assert.match(run.stdout, /ERROR: pg_ctl could not start the server/);
  assert.doesNotMatch(run.stdout, /PostgreSQL is ready/);
});
