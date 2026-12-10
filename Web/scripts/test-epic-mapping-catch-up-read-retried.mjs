import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import { mount, settle, started, startServer } from './epic-mapping-run.mjs';

/**
 * The setup step follows an Epic mapping that ends while the socket is down, so its end event is
 * never replayed. The catch-up read sent on reconnect fails once; the server answers again right
 * after. The step must still leave its progress screen (it has no control there) without waiting
 * for another reconnect or a reload: the run reads its ending once the server can answer.
 */

/**
 * Timers with a delay are held until the test lets time pass; a zero delay runs on the next turn,
 * as the harness's `settle` needs.
 */
const heldClock = () => {
  const real = { setTimeout: globalThis.setTimeout, clearTimeout: globalThis.clearTimeout };
  const held = new Map();
  let next = 1;
  globalThis.setTimeout = (callback, delay, ...args) => {
    if (!delay) return real.setTimeout(callback, 0, ...args);
    const id = `held-${next++}`;
    held.set(id, () => callback(...args));
    return id;
  };
  globalThis.clearTimeout = (id) => (held.has(id) ? held.delete(id) : real.clearTimeout(id));
  return {
    pass: () => {
      const due = [...held.values()];
      held.clear();
      due.forEach((callback) => callback());
      return due.length;
    },
    restore: () => Object.assign(globalThis, real)
  };
};

test('a followed Epic mapping whose catch-up read failed once still reads its ending without another reconnect', async () => {
  const clock = heldClock();
  try {
    const server = startServer();
    const run = await mount();
    run.arm(true);
    globalThis.__emit('EpicMappingStarted', started('x'));
    assert.equal(run.phase(), 'running', 'the step follows the mapping it started');

    // The mapping ends while the socket is down; its end event is lost.
    server.tracked = { id: 'x', active: false, status: 'completed' };
    server.auth = { isAuthenticated: true, gamesDiscovered: 12 };
    server.trackedGate = Promise.reject(new Error('operation read unavailable'));
    server.trackedGate.catch(() => undefined);
    await quietConsole(async () => {
      await run.reconnect();
      await settle();
    });
    assert.deepEqual(server.trackedReads, ['x'], 'the reconnect sent one catch-up read');

    // The server answers again; time passes, with no reconnect and no reload.
    server.trackedGate = null;
    for (let tick = 0; tick < 6; tick += 1) {
      clock.pass();
      await settle();
      run.render();
      await settle();
    }

    const phase = run.phase();
    assert.equal(
      phase,
      'done',
      `after the catch-up read failed once, the run is "${phase}" with ${server.trackedReads.length} read(s) sent, so the setup step did not reach its finished state`
    );
  } finally {
    clock.restore();
  }
});
