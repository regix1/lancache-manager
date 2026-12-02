import assert from 'node:assert/strict';
import test from 'node:test';
import { describeEpicMappingRun, mount, started, startServer } from './epic-mapping-run.mjs';
import { appTranslator as translator } from './transpile-module.mjs';

/**
 * A scheduled Epic refresh with no Epic sign-in ends skipped. When the end event was lost while the socket was down,
 * the reconnect read of that run says so, and the run reads as skipped, never as a failed mapping.
 */

test('a skipped run read after a reconnect is shown as skipped, not as a failed mapping', async () => {
  const server = startServer();
  const run = await mount();
  run.arm(true);
  globalThis.__emit('EpicMappingStarted', started('x'));
  assert.equal(run.phase(), 'running');
  server.tracked = { id: 'x', active: false, status: 'skipped' };

  await run.reconnect();

  assert.deepEqual(server.trackedReads, ['x']);
  const ended = run.render().run;
  assert.equal(
    describeEpicMappingRun(ended, translator.t),
    'Epic catalog refresh skipped - not signed in to Epic',
    'the skipped run is worded as skipped'
  );
  assert.notEqual(ended.phase, 'failed', 'the skipped run does not end as a failure');
});
