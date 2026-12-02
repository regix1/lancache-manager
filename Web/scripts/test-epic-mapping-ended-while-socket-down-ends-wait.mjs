import assert from 'node:assert/strict';
import test from 'node:test';
import { mount, settle, started, startServer } from './epic-mapping-run.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * A code is sent and accepted while the socket is down, and the Epic mapping it starts runs and
 * ends before the socket comes back, so neither its start event nor its end event reaches the page.
 * On reconnect the server says no mapping runs. It gives that same answer after a failed mapping,
 * so the run must not read it as a finished one: the setup step must not report success for an
 * ending the page never saw, and must still leave its progress screen, which has no control. The
 * socket drop and the accepted code are run in both orders.
 */

const STEPS = ['socket drops', 'code accepted'];

// Four rounds of reads and draws, enough for the run to read the server's answer and draw it.
const pass = async (run) => {
  for (let tick = 0; tick < 4; tick += 1) {
    await settle();
    run.render();
  }
};

test('an Epic mapping that started and ended while the socket was down is not reported as a success on reconnect', async () => {
  const wrong = [];
  for (const order of ordersOf(STEPS)) {
    const server = startServer();
    const run = await mount();
    for (const step of order) {
      if (step === 'socket drops') {
        globalThis.__socketLive = false;
        run.render();
      } else {
        // The code is armed when it is sent and accepted when the server answers it.
        run.arm(true);
        run.accept(true);
      }
      await settle();
    }

    // The mapping starts and ends while the socket is down; neither event is replayed.
    server.schedule = { isProcessing: false, progressPercent: 0 };
    server.auth = { isAuthenticated: true, gamesDiscovered: 12 };

    globalThis.__socketLive = true;
    run.render();
    await pass(run);

    // The server's answer is the same after a failed mapping, so an ending the page never saw is no success.
    const phase = run.phase();
    if (phase === 'done')
      wrong.push(
        `${order.join(', then ')}: after the reconnect read the run is "done" (${server.scheduleReads} status read(s)), so an ending the page never saw is reported as success`
      );
    if (phase === 'none')
      wrong.push(
        `${order.join(', then ')}: after the reconnect read the run is "none" (${server.scheduleReads} status read(s)), so the setup step keeps its progress screen with no control`
      );
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

test('a code sent before the socket drops and accepted after it is not reported as a success on reconnect', async () => {
  const server = startServer();
  const run = await mount();
  run.arm(true);
  globalThis.__socketLive = false;
  run.render();
  run.accept(true);
  await pass(run);
  // The mapping started and ended while the socket was down.
  server.schedule = { isProcessing: false, progressPercent: 0 };
  globalThis.__socketLive = true;
  run.render();
  await pass(run);
  assert.notEqual(
    run.phase(),
    'done',
    `the run reads "done" after ${server.scheduleReads} status read(s), so an ending the page never saw is reported as success`
  );
  assert.notEqual(
    run.phase(),
    'none',
    `the run reads "none" after ${server.scheduleReads} status read(s), so the setup step keeps its progress screen with no control`
  );
});

test('a code accepted after its mapping already ended unseen is not reported as a success', async () => {
  const server = startServer();
  const run = await mount();
  run.arm(true);
  // The lost-request path: the answer comes from the server's ending push, with no reconnect after.
  server.schedule = { isProcessing: false, progressPercent: 0 };
  run.accept(true);
  await pass(run);
  assert.notEqual(
    run.phase(),
    'done',
    'the run reads "done" from an answer that names no mapping, so an ending the page never saw is reported as success'
  );
  assert.notEqual(
    run.phase(),
    'none',
    'the run reads "none" after the code was accepted, so the setup step keeps its progress screen with no control'
  );
});

test('a code accepted while the mapping runs joins it by id', async () => {
  const server = startServer({ isProcessing: true, operationId: 'm1', progressPercent: 40 });
  const run = await mount();
  run.arm(true);
  run.accept(true);
  await pass(run);
  assert.equal(run.phase(), 'running');
  globalThis.__emit('EpicMappingStarted', started('m1'));
  assert.equal(run.phase(), 'running');
  assert.ok(server.scheduleReads >= 1);
});

// A code that was only sent may still fail its exchange, so an answer with no mapping is no ending.
test('a code that was only sent keeps the wait when the server runs nothing', async () => {
  startServer();
  const run = await mount();
  run.arm(true);
  await run.reconnect();
  await pass(run);
  assert.equal(run.phase(), 'none');
});
