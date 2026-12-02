import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { inert as stub, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * Turning mock mode off in Settings starts a real client-hostname read, which waits on reverse DNS
 * and can take seconds (`refreshHostnames` in `Web/src/contexts/ClientHostnameContext.tsx`). Turning mock mode back
 * on before it answers puts the page on generated data, and mock mode never shows real names or a
 * real failure (its `mockModeRef` branch). So whatever that read answers, and whenever it answers, the mock page keeps
 * raw addresses, no "failed to load" box and no spinner.
 *
 * The shipped provider runs on a small hook store that keeps effect and callback dependencies, the
 * way `test-sign-in-clears-previous-load-failure.mjs` mounts it, with every read held until the test
 * answers it. The steps run in both orders: mock mode on before the read answers, and after.
 */

const HOSTNAMES = 'src/contexts/ClientHostnameContext.tsx';
const LAN_ADDRESS = '192.168.1.40';
const LAN_HOSTNAME = 'living-room-pc.lan';
const FAILURE = 'Reverse lookup failed';

const mountHostnames = () => {
  const { hooks, draw } = hookStore();

  const reads = [];
  const mock = { mockMode: true };
  const Hostnames = make(HOSTNAMES, 'ClientHostnameProvider', {
    ...withStubs(HOSTNAMES, {}),
    React: { ...React, ...hooks },
    ...hooks,
    ApiService: {
      getClientHostnames: () =>
        new Promise((resolve, reject) => {
          reads.push({ succeed: resolve, fail: (message) => reject(new Error(message)) });
        })
    },
    useAuth: () => ({ authMode: 'authenticated', isLoading: false }),
    useMockMode: () => mock,
    useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: false }),
    useReconnectRefetch: () => undefined,
    getErrorMessage: (error) => error.message,
    ClientHostnameContext: { Provider: stub('ClientHostnameContext') }
  });

  const shown = () => draw(() => Hostnames({ children: null })).props.value;
  const settle = async () => {
    for (let draw = 0; draw < 6; draw += 1) {
      await turn();
      shown();
    }
  };
  return {
    shown,
    reads,
    settle,
    setMockMode: async (on) => {
      mock.mockMode = on;
      await settle();
    }
  };
};

const ANSWERS = {
  'answers with the real names': (read) =>
    read.succeed({
      enabled: true,
      hostnames: { [LAN_ADDRESS]: LAN_HOSTNAME },
      reason: 'none',
      settings: { resolver: null, guestAccess: false, routerLookup: true, dockerLookup: true }
    }),
  fails: (read) => read.fail(FAILURE)
};

test('a real hostname read that is out when mock mode turns on never lands on the mock page', async () => {
  const consoleError = console.error;
  console.error = () => undefined;
  const wrong = [];
  try {
    for (const [answered, answer] of Object.entries(ANSWERS)) {
      for (const mockOnFirst of [true, false]) {
        const page = mountHostnames();
        page.shown();
        await page.settle();
        assert.equal(page.reads.length, 0, 'the mock page started a real hostname read');

        // Mock mode off in Settings starts the real read.
        await page.setMockMode(false);
        assert.equal(page.reads.length, 1, 'turning mock mode off started no hostname read');
        const read = page.reads.shift();

        const steps = [
          ['mock mode on', () => page.setMockMode(true)],
          [
            `the read ${answered}`,
            async () => {
              answer(read);
              await page.settle();
            }
          ]
        ];
        if (!mockOnFirst) steps.reverse();
        for (const [, run] of steps) await run();

        const after = page.shown();
        const label = `${steps.map(([name]) => name).join(' then ')}`;
        const name = after.getHostnameForIp(LAN_ADDRESS);
        if (name !== null) wrong.push(`${label}: the mock page labels ${LAN_ADDRESS} "${name}"`);
        if (after.enabled !== false)
          wrong.push(`${label}: the mock page shows the lookup ${after.enabled}`);
        if (after.error !== null)
          wrong.push(`${label}: the mock page shows the failure "${after.error}"`);
        if (after.loading !== false) wrong.push(`${label}: the mock page shows a spinner`);
      }
    }
  } finally {
    console.error = consoleError;
  }

  assert.deepEqual(
    wrong,
    [],
    `a real hostname read reached the page after mock mode turned on: ${wrong.join('; ')}`
  );
});
