import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { eventHub, heldPage, hookStore, loadLifecycle, quietConsole } from './component-hooks.mjs';
import { inert as stub, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * Turning mock mode on swaps the nickname list for generated groups. A real read that failed before
 * the switch, or one still out when it happens, belongs to the real list: the generated groups must
 * not sit under the real list's "failed to load" box, and a real answer that lands after the switch
 * must not replace them.
 *
 * The shipped provider runs here with the shipped load lifecycle inside it, on a small hook store that
 * keeps effect and callback dependencies, and every real read is held until the test answers it. The
 * test reads the `error` and `clientGroups` the provider hands the screens.
 */

const GROUPS = 'src/contexts/ClientGroupContext.tsx';
const MESSAGE = 'The read failed';
const MOCK_GROUPS = [{ id: 1, nickname: 'Generated', memberIps: ['10.0.0.1'] }];
const SERVER_GROUPS = [{ id: 7, nickname: 'Office', memberIps: ['192.168.1.20'] }];

/** The nickname provider for a signed-in admin, with mock mode the test switches. */
const mountGroups = () => {
  const { hooks, draw, unmount } = hookStore();
  const reads = [];
  const mock = { mockMode: false };
  const hub = eventHub();
  const scheduled = [];
  const schedule = (run) => scheduled.push(run);
  let reconnect;
  const managerLoading = {
    isLoading: false,
    beginLoad: () => undefined,
    markLoaded: () => undefined,
    markFailed: () => undefined,
    clearLoaded: () => undefined
  };
  const Groups = make(
    GROUPS,
    'ClientGroupProvider',
    withStubs(GROUPS, {
      React: { ...React, ...hooks },
      ...hooks,
      useAuth: () => ({ authMode: 'authenticated', isLoading: false }),
      useDefaultGuestPreferences: () => ({ prefs: { showClientNicknames: false } }),
      useMockMode: () => mock,
      useSignalR: () => hub,
      useReconnectRefetch: (_connected, refetch) => {
        reconnect = refetch;
      },
      useManagerLoading: () => managerLoading,
      useTimeoutCallback: () => schedule,
      MockDataService: { generateMockClientGroups: () => MOCK_GROUPS },
      ApiService: {
        getClientGroups: (signal) =>
          new Promise((resolve, reject) => {
            signal?.addEventListener('abort', () => {
              const aborted = new Error('aborted');
              aborted.name = 'AbortError';
              reject(aborted);
            });
            reads.push({ succeed: resolve, fail: (message) => reject(new Error(message)) });
          })
      },
      ClientGroupContext: { Provider: stub('ClientGroupContext') },
      useLoadLifecycle: loadLifecycle(hooks)
    })
  );
  const shown = () => draw(() => Groups({ children: null })).props.value;
  // A read here also ends when its signal aborts, so only the page's settle is shared.
  const { settle } = heldPage(shown, unmount);
  return {
    shown,
    reads,
    settle,
    hub,
    reconnect: () => reconnect(),
    /** Runs what a group change planned for a second later. */
    runScheduled: async () => {
      for (const run of scheduled.splice(0)) run();
      await settle();
    },
    setMockMode: async (on) => {
      mock.mockMode = on;
      await settle();
    }
  };
};

test('turning mock mode on drops the real list failure and any real read still out', async () => {
  const wrong = [];
  await quietConsole(async () => {
    // A real read fails, then mock mode turns on.
    const failed = mountGroups();
    failed.shown();
    await failed.settle();
    assert.equal(failed.reads.length, 1, 'the signed-in admin started no read');
    failed.reads.shift().fail(MESSAGE);
    await failed.settle();
    assert.equal(failed.shown().error, MESSAGE, 'the failed read shows no failure');
    await failed.setMockMode(true);
    const afterFailure = failed.shown();
    if (afterFailure.error !== null)
      wrong.push(`after a failed read, the generated groups show "${afterFailure.error}"`);
    if (afterFailure.clientGroups !== MOCK_GROUPS)
      wrong.push('after a failed read, the generated groups are not the list shown');

    // A real read is still out when mock mode turns on, and answers after the switch.
    const pending = mountGroups();
    pending.shown();
    await pending.settle();
    assert.equal(pending.reads.length, 1, 'the signed-in admin started no read');
    const outstanding = pending.reads.shift();
    await pending.setMockMode(true);
    outstanding.succeed(SERVER_GROUPS);
    await pending.settle();
    const afterAnswer = pending.shown();
    if (afterAnswer.clientGroups !== MOCK_GROUPS)
      wrong.push(
        `a real read that answered after the switch replaced the generated groups with ${JSON.stringify(afterAnswer.clientGroups)}`
      );
  });

  assert.deepEqual(wrong, [], `mock mode kept the real list's state: ${wrong.join('; ')}`);
});

test('no read of the real list starts while mock mode is on, and leaving it reads the list', async () => {
  const groups = mountGroups();
  groups.shown();
  await groups.settle();
  groups.reads.shift().succeed(SERVER_GROUPS);
  await groups.settle();

  groups.hub.deliver('ClientGroupUpdated', {});
  await groups.setMockMode(true);
  await groups.runScheduled();
  assert.equal(groups.reads.length, 0, 'a change from before the switch reads the real list');
  groups.hub.deliver('ClientGroupUpdated', {});
  await groups.runScheduled();
  assert.equal(groups.reads.length, 0, 'a change during mock mode reads the real list');
  groups.reconnect();
  await groups.settle();
  assert.equal(groups.reads.length, 0, 'a reconnect during mock mode reads the real list');
  assert.equal(groups.shown().clientGroups, MOCK_GROUPS);

  await groups.setMockMode(false);
  assert.equal(groups.reads.length, 1, 'leaving mock mode reads the real list once');
  groups.reads.shift().succeed(SERVER_GROUPS);
  await groups.settle();
  assert.deepEqual(groups.shown().clientGroups, SERVER_GROUPS);
});
