import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { heldPage, hookStore, loadLifecycle, quietConsole } from './component-hooks.mjs';
import { inert as stub, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * The client-hostname settings and the nickname list each show a "failed to load" box while their
 * last read failed. When that viewer signs out and someone signs in with a password on the same page,
 * the new session starts its own read, and the failure the previous session saw is not this
 * session's: until the new read answers, neither surface may show the old box.
 *
 * The shipped providers run here on a small hook store that keeps effect and callback dependencies,
 * with the shipped load lifecycle inside the nickname provider and every read held until the test
 * answers it. The test reads the `error` each provider hands the screens that draw the box.
 */

const HOSTNAMES = 'src/contexts/ClientHostnameContext.tsx';
const GROUPS = 'src/contexts/ClientGroupContext.tsx';
const MESSAGE = 'The read failed';

/**
 * Mounts one provider for a viewer whose sign-in state the test changes.
 *
 * @param {string} path The provider's source file.
 * @param {string} name The provider component.
 * @param {(hooks: object, reads: object) => object} bindings The names that file needs beyond the
 *   shared ones, given the provider's hooks and its held reads.
 * @returns {{ shown: () => Record<string, unknown>, reads: Array<{ resolve: Function, reject: Function }>,
 *   signIn: (mode: string) => Promise<void> }} What the provider hands the screens after a fresh
 *   draw, the reads still out, and a change of who is signed in.
 */
const mountContext = (path, name, bindings) => {
  const { hooks, draw, unmount } = hookStore();
  let page;
  const heldRead = (...args) => page.held(name)(...args);
  const auth = { authMode: 'authenticated', isLoading: false };
  const signalR = { on: () => undefined, off: () => undefined, isConnected: false };
  const Context = make(
    path,
    name,
    withStubs(path, {
      React: { ...React, ...hooks },
      ...hooks,
      useAuth: () => auth,
      // The guest nickname switch is off, its default, so a guest session reads no nicknames.
      useDefaultGuestPreferences: () => ({ prefs: { showClientNicknames: false } }),
      useMockMode: () => ({ mockMode: false }),
      useSignalR: () => signalR,
      useReconnectRefetch: () => undefined,
      getErrorMessage: (error) => error.message,
      ...bindings(hooks, heldRead)
    })
  );
  const shown = () => draw(() => Context({ children: null })).props.value;
  page = heldPage(shown, unmount);
  return {
    shown,
    reads: page.reads,
    settle: page.settle,
    signIn: async (mode) => {
      auth.authMode = mode;
      await page.settle();
    }
  };
};

const managerLoading = {
  isLoading: false,
  beginLoad: () => undefined,
  markLoaded: () => undefined,
  markFailed: () => undefined,
  clearLoaded: () => undefined
};
const scheduleReload = () => undefined;

const SURFACES = {
  'the client-hostname settings': () =>
    mountContext(HOSTNAMES, 'ClientHostnameProvider', (_hooks, heldRead) => ({
      ApiService: { getClientHostnames: heldRead },
      ClientHostnameContext: { Provider: stub('ClientHostnameContext') }
    })),
  'the nickname list': () =>
    mountContext(GROUPS, 'ClientGroupProvider', (hooks, heldRead) => ({
      ApiService: { getClientGroups: heldRead },
      ClientGroupContext: { Provider: stub('ClientGroupContext') },
      useManagerLoading: () => managerLoading,
      useTimeoutCallback: () => scheduleReload,
      useLoadLifecycle: loadLifecycle(hooks)
    }))
};

test('after a failed read, a sign-out and a password sign-in, neither surface shows the old failure', async () => {
  const stale = [];
  await quietConsole(async () => {
    for (const [surface, mount] of Object.entries(SURFACES)) {
      const page = mount();
      page.shown();
      await page.settle();

      // The signed-in viewer's read fails, so the surface shows its "failed to load" box.
      assert.equal(page.reads.length, 1, `${surface}: the signed-in viewer started no read`);
      page.reads.shift().reject(new Error(MESSAGE));
      await page.settle();
      assert.equal(page.shown().error, MESSAGE, `${surface}: the failed read shows no failure`);

      // That viewer signs out, and a password sign-in follows on the same page.
      await page.signIn('unauthenticated');
      await page.signIn('authenticated');
      assert.equal(page.reads.length, 1, `${surface}: the new session started no read of its own`);

      const whileReading = page.shown().error;
      if (whileReading !== null)
        stale.push(`${surface} shows "${whileReading}" while the new session's first read is out`);
    }
  });

  assert.deepEqual(
    stale,
    [],
    `the previous session's failure is still on screen after the sign-in: ${stale.join('; ')}`
  );
});

test('a guest never asks for nicknames, and a later account sign-in shows the list loading', async () => {
  const consoleError = console.error;
  const logged = [];
  console.error = (...args) => logged.push(args.join(' '));
  const handlers = new Map();
  const asked = [];
  try {
    const page = mountContext(GROUPS, 'ClientGroupProvider', (hooks, heldRead) => ({
      ApiService: {
        getClientGroups: (signal) => {
          asked.push(signal);
          return heldRead();
        }
      },
      ClientGroupContext: { Provider: stub('ClientGroupContext') },
      useManagerLoading: make('src/hooks/useManagerLoading.ts', 'useManagerLoading', hooks),
      // The debounce fires at once, so an event's reload is asked for inside the same turn.
      useTimeoutCallback: () => (fire) => fire(),
      useSignalR: () => ({
        on: (name, handler) => handlers.set(name, handler),
        off: () => undefined,
        isConnected: false
      }),
      useLoadLifecycle: loadLifecycle(hooks)
    }));
    await page.signIn('guest');

    assert.equal(asked.length, 0, 'the server refuses the nickname list to a guest session');
    const guestView = page.shown();
    assert.deepEqual(guestView.clientGroups, []);
    assert.equal(guestView.error, null);
    assert.equal(guestView.loading, false);

    handlers.get('ClientGroupUpdated')();
    await page.settle();
    assert.equal(asked.length, 0, 'a nickname event during a guest session sends nothing');

    await page.signIn('authenticated');
    assert.equal(asked.length, 1, 'an account holder loads the nickname list once');
    assert.equal(page.shown().loading, true, 'the first account load shows the loading state');
    page.reads.shift().resolve([]);
    await page.settle();
    assert.equal(page.shown().loading, false);
    assert.deepEqual(
      logged.filter((line) => line.includes('Failed to fetch client groups')),
      [],
      'no refused nickname read is logged'
    );
  } finally {
    console.error = consoleError;
  }
});

test('signing out or enabling mock mode clears the loaded state of client hostnames', async () => {
  await quietConsole(async () => {
    const mock = { mockMode: false };
    const page = mountContext(HOSTNAMES, 'ClientHostnameProvider', (_hooks, heldRead) => ({
      useMockMode: () => mock,
      ApiService: { getClientHostnames: heldRead },
      ClientHostnameContext: { Provider: stub('ClientHostnameContext') }
    }));
    page.shown();
    await page.settle();

    assert.equal(page.shown().loaded, false, 'not loaded before the first read answers');
    page.reads.shift().resolve({ enabled: true, hostnames: {}, reason: 'none', settings: null });
    await page.settle();
    assert.equal(page.shown().loaded, true, 'loaded after a good read');

    await page.signIn('unauthenticated');
    assert.equal(page.shown().loaded, false, 'sign-out clears loaded');
    await page.signIn('authenticated');
    page.reads.shift().reject(new Error(MESSAGE));
    await page.settle();
    assert.equal(page.shown().loaded, false, 'failed read after sign-out stays unloaded');

    void page.shown().refreshHostnames();
    await page.settle();
    page.reads.shift().resolve({ enabled: true, hostnames: {}, reason: 'none', settings: null });
    await page.settle();
    assert.equal(page.shown().loaded, true, 'loaded again after a good read');

    mock.mockMode = true;
    await page.settle();
    assert.equal(page.shown().loaded, false, 'mock mode clears loaded');

    mock.mockMode = false;
    await page.settle();
    page.reads.shift().reject(new Error(MESSAGE));
    await page.settle();
    assert.equal(page.shown().loaded, false, 'failed read after leaving mock mode stays unloaded');
  });
});
