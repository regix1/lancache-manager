import assert from 'node:assert/strict';
import { getEventListeners } from 'node:events';
import test from 'node:test';
import { quietConsole, stubTimeout, turns } from './component-hooks.mjs';
import { loadApi } from './transpile-module.mjs';

const ApiService = await loadApi('save-limit-listener-cleanup');

const CALLERS = [
  {
    name: 'startXboxMappingLogin',
    invoke: (signal) => ApiService.startXboxMappingLogin(signal)
  },
  {
    name: 'startEpicMappingLogin',
    invoke: (signal) => ApiService.startEpicMappingLogin(signal)
  },
  {
    name: 'completeEpicMappingAuth',
    invoke: (signal) => ApiService.completeEpicMappingAuth('code', signal)
  },
  {
    name: 'getSchedules',
    invoke: (signal) => ApiService.getSchedules(signal)
  },
  {
    name: 'getPersistentPrefillContainers',
    invoke: (signal) => ApiService.getPersistentPrefillContainers(signal)
  }
];

const jsonReply = () =>
  Promise.resolve(new Response('[]', { headers: { 'Content-Type': 'application/json' } }));

const waitForAbort = (_url, { signal }) =>
  new Promise((_resolve, reject) => {
    if (signal.aborted) {
      reject(signal.reason);
      return;
    }
    signal.addEventListener('abort', () => reject(signal.reason), { once: true });
  });

const settleOutcome = async (promise) =>
  promise.then(
    () => ({ status: 'fulfilled' }),
    (reason) => ({ status: 'rejected', reason })
  );

test('withSaveLimit removes abort listeners after answered and failed calls', async (t) => {
  const { controllers } = stubTimeout(t);
  let respond = jsonReply;
  t.mock.method(globalThis, 'fetch', () => respond());

  for (const caller of CALLERS) {
    const dialog = new AbortController();

    respond = jsonReply;
    const first = await caller.invoke(dialog.signal);
    const firstTimeout = controllers.at(-1);
    assert.ok(first === undefined || Array.isArray(first), `${caller.name}: answered call`);
    assert.equal(
      getEventListeners(dialog.signal, 'abort').length,
      0,
      `${caller.name}: caller signal listener leaked after first answered call`
    );
    assert.equal(
      getEventListeners(firstTimeout.signal, 'abort').length,
      0,
      `${caller.name}: timeout signal listener leaked after first answered call`
    );

    const second = await caller.invoke(dialog.signal);
    const secondTimeout = controllers.at(-1);
    assert.ok(second === undefined || Array.isArray(second), `${caller.name}: repeated call`);
    assert.equal(
      getEventListeners(dialog.signal, 'abort').length,
      0,
      `${caller.name}: caller signal listener leaked after repeated answered call`
    );
    assert.equal(
      getEventListeners(secondTimeout.signal, 'abort').length,
      0,
      `${caller.name}: timeout signal listener leaked after repeated answered call`
    );

    const failure = new TypeError('Failed to fetch');
    respond = () => Promise.reject(failure);
    const outcome = await quietConsole(() => settleOutcome(caller.invoke(dialog.signal)));
    const failedTimeout = controllers.at(-1);
    assert.equal(outcome.status, 'rejected', `${caller.name}: failed call rejects`);
    assert.equal(outcome.reason, failure, `${caller.name}: failed call keeps original error`);
    assert.equal(
      getEventListeners(dialog.signal, 'abort').length,
      0,
      `${caller.name}: caller signal listener leaked after failed call`
    );
    assert.equal(
      getEventListeners(failedTimeout.signal, 'abort').length,
      0,
      `${caller.name}: timeout signal listener leaked after failed call`
    );
  }
});

test('withSaveLimit ignores already-aborted caller signals and cleans up on timeout or cancel', async (t) => {
  const { controllers } = stubTimeout(t);
  t.mock.method(globalThis, 'fetch', waitForAbort);

  for (const caller of CALLERS) {
    const preAborted = new AbortController();
    const preReason = new DOMException('Already closed', 'AbortError');
    preAborted.abort(preReason);
    const preOutcome = await quietConsole(() => settleOutcome(caller.invoke(preAborted.signal)));
    const preTimeout = controllers.at(-1);
    assert.equal(preOutcome.status, 'rejected', `${caller.name}: pre-aborted rejects`);
    assert.equal(preOutcome.reason, preReason, `${caller.name}: pre-aborted keeps reason`);
    assert.equal(
      getEventListeners(preAborted.signal, 'abort').length,
      0,
      `${caller.name}: listener attached to already-aborted caller signal`
    );
    assert.equal(
      getEventListeners(preTimeout.signal, 'abort').length,
      0,
      `${caller.name}: listener attached to timeout signal when caller was already aborted`
    );

    const timedDialog = new AbortController();
    const timeoutReason = new DOMException('Timed out', 'TimeoutError');
    const timeoutPromise = quietConsole(() => settleOutcome(caller.invoke(timedDialog.signal)));
    await turns(2);
    const activeTimeout = controllers.at(-1);
    activeTimeout.abort(timeoutReason);
    const timeoutOutcome = await timeoutPromise;
    assert.equal(timeoutOutcome.status, 'rejected', `${caller.name}: timeout rejects`);
    assert.equal(timeoutOutcome.reason, timeoutReason, `${caller.name}: timeout keeps reason`);
    assert.equal(
      getEventListeners(timedDialog.signal, 'abort').length,
      0,
      `${caller.name}: caller signal listener leaked after timeout`
    );
    assert.equal(
      getEventListeners(activeTimeout.signal, 'abort').length,
      0,
      `${caller.name}: timeout signal listener leaked after timeout`
    );

    const canceledDialog = new AbortController();
    const cancelReason = new DOMException('Canceled', 'AbortError');
    const cancelPromise = quietConsole(() => settleOutcome(caller.invoke(canceledDialog.signal)));
    await turns(2);
    const cancelTimeout = controllers.at(-1);
    canceledDialog.abort(cancelReason);
    const cancelOutcome = await cancelPromise;
    assert.equal(cancelOutcome.status, 'rejected', `${caller.name}: cancel rejects`);
    assert.equal(cancelOutcome.reason, cancelReason, `${caller.name}: cancel keeps reason`);
    assert.equal(
      getEventListeners(canceledDialog.signal, 'abort').length,
      0,
      `${caller.name}: caller signal listener leaked after cancel`
    );
    assert.equal(
      getEventListeners(cancelTimeout.signal, 'abort').length,
      0,
      `${caller.name}: timeout signal listener leaked after cancel`
    );
  }
});
