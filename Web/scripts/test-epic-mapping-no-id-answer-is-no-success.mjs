import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import { complete, mount, settle, startServer } from './epic-mapping-run.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * After the Epic code is accepted, a schedule status answer that names no mapping is no proof the
 * mapping finished well, so the sign-in dialog and the setup step must not report it as done:
 * - a mapping that failed while the socket was down leaves the server idle, the same answer a
 *   finished one leaves, and the page never saw how it ended;
 * - an answer to a read sent before the code was accepted (during the code exchange) says nothing
 *   about the mapping the acceptance handed off, which still runs;
 * - when the page already holds that mapping's failed ending, that ending is what it shows.
 * Each case whose steps can land in either order runs every order.
 */

// Four rounds of reads and draws, enough for the run to read every answer and draw it.
const pass = async (run) => {
  for (let tick = 0; tick < 4; tick += 1) {
    await settle();
    run.render();
  }
};

test('an Epic status answer with no mapping after the code is accepted is not shown as a finished mapping', async () => {
  const wrong = [];

  // A mapping that starts and fails while the socket is down; the code's accepting answer and the
  // reconnect read both find the server idle.
  {
    const server = startServer();
    const run = await mount();
    run.arm(true);
    globalThis.__socketLive = false;
    run.render();
    server.schedule = { isProcessing: false, progressPercent: 0 };
    server.auth = { isAuthenticated: true, gamesDiscovered: 0 };
    run.accept(true);
    await pass(run);
    globalThis.__socketLive = true;
    run.render();
    await pass(run);
    if (run.phase() === 'done')
      wrong.push(
        'a mapping that failed while the socket was down reads "done", so the setup step reports success and moves on'
      );
  }

  // A read sent during the code exchange answers after the acceptance, beside the read the acceptance sent.
  const READS = ['read sent before acceptance answers', 'read sent after acceptance answers'];
  for (const order of ordersOf(READS)) {
    const server = startServer({ isProcessing: true });
    const run = await mount();
    run.arm(true);
    const before = deferred();
    server.scheduleGate = before.promise;
    await run.reconnect();
    // The code is accepted and its mapping started; the start event did not reach the page.
    server.schedule = { isProcessing: true, operationId: 'm1', progressPercent: 10 };
    server.tracked = { id: 'm1', active: true, status: 'running' };
    const after = deferred();
    server.scheduleGate = after.promise;
    run.accept(true);
    await settle();
    for (const step of order) {
      (step === READS[0] ? before : after).resolve();
      await pass(run);
    }
    const phase = run.phase();
    if (phase !== 'running')
      wrong.push(
        `${order.join(', then ')}: the mapping still runs but the run reads "${phase}"${phase === 'done' ? ', so the setup step reports success and moves on' : ''}`
      );
  }

  // The page holds the mapping's failed ending, then the code is accepted, in either order.
  const STEPS = ['mapping fails', 'code accepted'];
  for (const order of ordersOf(STEPS)) {
    const server = startServer();
    const run = await mount();
    run.arm(true);
    // The socket drops while mapping m1 starts, so its start event is lost.
    globalThis.__socketLive = false;
    run.render();
    server.schedule = { isProcessing: true, operationId: 'm1', progressPercent: 5 };
    server.scheduleFailing = true;
    await quietConsole(async () => {
      // The socket is back; the read it sends fails once.
      globalThis.__socketLive = true;
      run.render();
      await settle();
    });
    server.scheduleFailing = false;
    for (const step of order) {
      if (step === 'mapping fails') {
        server.schedule = { isProcessing: false, progressPercent: 0 };
        // The server keeps an ended run's status for a few minutes.
        server.tracked = { id: 'm1', active: false, status: 'failed' };
        globalThis.__emit('EpicMappingComplete', complete('m1', 'failed'));
      } else {
        run.accept(true);
      }
      await pass(run);
    }
    const phase = run.phase();
    if (phase !== 'failed')
      wrong.push(
        `${order.join(', then ')}: the page holds m1's failed ending but the run reads "${phase}"${phase === 'done' ? ', so the setup step reports success and moves on' : ''}`
      );
  }

  assert.deepEqual(wrong, [], wrong.join('\n'));
});
