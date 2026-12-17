import assert from 'node:assert/strict';
import test from 'node:test';
import { runTestFile } from './run-test-file.mjs';
import { moduleUrl } from './transpile-module.mjs';

/**
 * test-service-removal-reloads-detection.mjs schedules the detector's cached detection reload on a
 * real 10 ms timer while it answers reads one event-loop turn at a time. Under the parallel
 * `npm test` load that timer can fall due at any of those turns, so the check must pass wherever it
 * fires. Each run below loads the check in its own process with every 10 ms timer held and fired
 * after a set number of turns (and before any longer timer), once per number in the range.
 */

const CHECK = 'test-service-removal-reloads-detection.mjs';
// The reload delay detectorOn (removal-managers.mjs) binds for CACHED_DETECTION_RELOAD_DELAY_MS.
const RELOAD_MS = 10;
const LATEST_TURN = 12;

const holdReloadTimers = moduleUrl(`
const after = Number(process.env.RELOAD_AFTER_TURNS);
const { setTimeout: wait, clearTimeout: stop, setImmediate: immediate } = globalThis;
let turnsRun = 0;
const held = new Set();
const fireDue = (all) => {
  for (const timer of [...held]) {
    if (all || timer.due <= turnsRun) {
      held.delete(timer);
      timer.callback(...timer.args);
    }
  }
};
globalThis.setTimeout = (callback, delay, ...args) => {
  if (delay !== ${RELOAD_MS}) {
    return wait((...given) => {
      fireDue(true);
      callback(...given);
    }, delay, ...args);
  }
  const timer = { callback, args, due: turnsRun + after };
  held.add(timer);
  return timer;
};
globalThis.clearTimeout = (timer) => (held.has(timer) ? held.delete(timer) : stop(timer));
globalThis.setImmediate = (callback, ...args) =>
  immediate(() => {
    turnsRun += 1;
    fireDue(false);
    callback(...args);
  });
`);

test('the service removal reload check passes whichever turn its reload timer fires on', () => {
  const failed = [];
  for (let turnsBeforeFire = 0; turnsBeforeFire <= LATEST_TURN; turnsBeforeFire += 1) {
    const run = runTestFile(CHECK, {
      NODE_OPTIONS: `--import=${holdReloadTimers}`,
      RELOAD_AFTER_TURNS: String(turnsBeforeFire)
    });
    if (run.status !== 0) {
      const reason = run.output.split('\n').find((line) => /Error|expected a follow-up/.test(line));
      failed.push(
        `fired after ${turnsBeforeFire} turns: ${reason?.trim() ?? `exit ${run.status}`}`
      );
    }
  }
  assert.deepEqual(failed, [], `${CHECK} fails when its reload timer fires at some turns`);
});
