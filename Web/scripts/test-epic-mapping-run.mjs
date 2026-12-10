import assert from 'node:assert/strict';
import test from 'node:test';
import {
  complete,
  describeEpicMappingRun,
  mount,
  progress,
  settle,
  started,
  startServer
} from './epic-mapping-run.mjs';
import { appTranslator as translator } from './transpile-module.mjs';

/**
 * The Epic mapping run the sign-in dialog and the setup step show. The hook runs for real against a stub React, a
 * stub hub and a stub api: it follows one operation by id, keeps an ending until the form clears it, and reads the
 * run's state after a reconnect.
 */

test('a run found running at mount follows its own events to the end', async () => {
  startServer({ isProcessing: true, operationId: 'x', progressPercent: 40 });
  const run = await mount();
  assert.equal(run.phase(), 'running');

  globalThis.__emit('EpicMappingProgress', progress('y', 10));
  globalThis.__emit('EpicMappingProgress', progress('x', 80));
  globalThis.__emit('EpicMappingComplete', complete('x', 'done'));

  assert.equal(run.phase(), 'done');
});

test('a run that ended before the status read answered shows that ending', async () => {
  const server = startServer({ isProcessing: true, operationId: 'x', progressPercent: 90 });
  let open;
  server.scheduleGate = new Promise((resolve) => {
    open = resolve;
  });
  const run = await mount();
  globalThis.__emit('EpicMappingComplete', complete('x', 'failed'));
  open();
  await settle();

  assert.equal(run.phase(), 'failed');
});

test('a busy status with no operation id follows the run a later read names after it starts', async () => {
  const server = startServer({ isProcessing: true, progressPercent: 0 });
  const run = await mount();
  assert.equal(run.phase(), 'none');

  globalThis.__emit('EpicMappingProgress', progress('z', 30));
  globalThis.__emit('EpicMappingComplete', complete('z', 'failed'));
  assert.equal(run.phase(), 'none');
  assert.equal(server.scheduleReads, 1);

  server.schedule = { isProcessing: true, operationId: 'w', progressPercent: 0 };
  globalThis.__emit('EpicMappingStarted', started('w'));
  await settle();
  assert.equal(server.scheduleReads, 2);
  assert.equal(run.phase(), 'running');

  globalThis.__emit('EpicMappingProgress', progress('w', 60));
  assert.equal(run.phase(), 'running');
  globalThis.__emit('EpicMappingComplete', complete('w', 'done'));
  assert.equal(run.phase(), 'done');
});

test('a run started while the busy status read was out is followed once a second read names it', async () => {
  const server = startServer({ isProcessing: true, progressPercent: 0 });
  let open;
  server.scheduleGate = new Promise((resolve) => {
    open = resolve;
  });
  const run = await mount();
  globalThis.__emit('EpicMappingStarted', started('w'));
  server.schedule = { isProcessing: true, operationId: 'w', progressPercent: 10 };
  open();
  await settle();
  await settle();

  assert.equal(server.scheduleReads, 2);
  assert.equal(run.phase(), 'running');
  globalThis.__emit('EpicMappingComplete', complete('w', 'done'));
  assert.equal(run.phase(), 'done');
});

test('a busy status with no operation id that ends with no run stays idle', async () => {
  const server = startServer({ isProcessing: true, progressPercent: 0 });
  const run = await mount();

  server.schedule = { isProcessing: false, progressPercent: 0 };
  await run.reconnect();
  assert.equal(run.phase(), 'none');
  assert.deepEqual(server.trackedReads, []);

  server.schedule = { isProcessing: true, operationId: 'w', progressPercent: 50 };
  globalThis.__emit('EpicMappingStarted', started('w'));
  await settle();
  assert.equal(server.scheduleReads, 2);
  assert.equal(run.phase(), 'none');
});

test('a cleared run stops waiting for the busy run to be named', async () => {
  const server = startServer({ isProcessing: true, progressPercent: 0 });
  const run = await mount();
  run.clear();

  server.schedule = { isProcessing: true, operationId: 'w', progressPercent: 0 };
  globalThis.__emit('EpicMappingStarted', started('w'));
  await settle();

  assert.equal(server.scheduleReads, 1);
  assert.equal(run.phase(), 'none');
});

test('a start the form cleared away does not make the read that was out name its run', async () => {
  const server = startServer({ isProcessing: true, progressPercent: 0 });
  let open;
  server.scheduleGate = new Promise((resolve) => {
    open = resolve;
  });
  const run = await mount();
  globalThis.__emit('EpicMappingStarted', started('s'));
  run.clear();
  server.schedule = { isProcessing: true, operationId: 's', progressPercent: 10 };
  open();
  await settle();
  await settle();

  assert.equal(server.scheduleReads, 1);
  assert.equal(run.phase(), 'none');
});

test('a status read that failed leaves the run unknown', async () => {
  const server = startServer();
  server.scheduleFailing = true;
  const run = await mount();

  assert.equal(run.phase(), 'unknown');
});

test('an ended run the form clears is gone, also one found at mount', async () => {
  startServer({ isProcessing: true, operationId: 'x', progressPercent: 40 });
  const run = await mount();
  globalThis.__emit('EpicMappingComplete', complete('x', 'failed'));
  assert.equal(run.phase(), 'failed');

  run.clear();

  assert.equal(run.phase(), 'none');
});

test('another operation does not reopen a finished run', async () => {
  startServer();
  const run = await mount();
  run.arm(true);
  globalThis.__emit('EpicMappingStarted', started('x'));
  globalThis.__emit('EpicMappingComplete', {
    ...complete('x', 'done'),
    stageKey: 'signalr.epicMapping.mappingDone'
  });
  globalThis.__emit('EpicMappingStarted', started('y'));
  globalThis.__emit('EpicMappingProgress', progress('y', 20));

  assert.equal(run.phase(), 'done');
});

test('after a reconnect the run reads its ending from the server', async () => {
  for (const tracked of [
    { id: 'x', active: false, status: 'failed', error: 'boom' },
    { id: 'x', active: false, status: null }
  ]) {
    const server = startServer();
    const run = await mount();
    run.arm(true);
    globalThis.__emit('EpicMappingStarted', started('x'));
    assert.equal(run.phase(), 'running');
    server.tracked = tracked;

    await run.reconnect();

    assert.deepEqual(server.trackedReads, ['x']);
    assert.equal(run.phase(), 'failed');
  }
});

test('a failed ending read after a reconnect is worded without a missing error detail', async () => {
  const server = startServer();
  const run = await mount();
  run.arm(true);
  globalThis.__emit('EpicMappingStarted', started('x'));
  server.tracked = { id: 'x', active: false, status: 'failed', error: 'boom' };

  await run.reconnect();

  assert.equal(describeEpicMappingRun(run.render().run, translator.t), 'Epic game mapping failed');
});

test('a signed-out scheduled run read after a reconnect ends done, not failed', async () => {
  const server = startServer();
  const run = await mount();
  run.arm(true);
  globalThis.__emit('EpicMappingStarted', started('x'));
  server.tracked = { id: 'x', active: false, status: 'skipped' };

  await run.reconnect();

  const ended = run.render().run;
  assert.equal(ended.phase, 'done');
  assert.equal(ended.stageKey, 'signalr.epicMapping.skippedNotSignedIn');
});

const reconnectToCompletedRun = async (configure) => {
  const server = startServer();
  configure(server);
  const run = await mount();
  run.arm(true);
  globalThis.__emit('EpicMappingStarted', started('x'));
  server.tracked = { id: 'x', active: false, status: 'completed' };
  await run.reconnect();
  await settle();
  return { server, ended: run.render().run };
};

test('a completed run read after a reconnect shows the games the signed-in account mapped', async () => {
  const { server, ended } = await reconnectToCompletedRun((server) => {
    server.auth = { isAuthenticated: true, gamesDiscovered: 36 };
  });

  assert.equal(server.authReads, 1);
  assert.equal(ended.phase, 'done');
  assert.equal(ended.stageKey, 'signalr.epicMapping.mappingDone');
  assert.deepEqual(ended.context, { count: 36 });
  assert.equal(describeEpicMappingRun(ended, translator.t), 'Done. Games mapped: 36');
});

test('a completed run read after a reconnect while signed out shows no count', async () => {
  const { ended } = await reconnectToCompletedRun((server) => {
    server.auth = { isAuthenticated: false, gamesDiscovered: 0 };
  });

  assert.equal(ended.phase, 'done');
  assert.equal(ended.stageKey, 'signalr.epicMapping.completed');
  assert.equal(ended.context, null);
});

test('a completed run whose account read fails after a reconnect still ends without a count', async () => {
  const { ended } = await reconnectToCompletedRun((server) => {
    server.authFailing = true;
  });

  assert.equal(ended.phase, 'done');
  assert.equal(ended.stageKey, 'signalr.epicMapping.completed');
  assert.equal(ended.context, null);
});

test('a reconnect answer for a run the form cleared meanwhile changes nothing', async () => {
  const server = startServer();
  const run = await mount();
  run.arm(true);
  globalThis.__emit('EpicMappingStarted', started('x'));
  server.tracked = { id: 'x', active: false, status: null };
  let open;
  server.trackedGate = new Promise((resolve) => {
    open = resolve;
  });
  await run.reconnect();
  assert.deepEqual(server.trackedReads, ['x']);

  run.arm(false);
  run.clear();
  open();
  await settle();

  assert.equal(run.phase(), 'none');
});
