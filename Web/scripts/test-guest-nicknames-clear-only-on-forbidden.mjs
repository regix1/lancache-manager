import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { heldPage, hookStore, loadLifecycle, quietConsole } from './component-hooks.mjs';
import { inert, withStubs } from './component-tree.mjs';
import { compileToUrl, make, moduleUrl } from './transpile-module.mjs';

/**
 * When a guest has client nicknames enabled and loaded, a transient reload failure (such as HTTP 503
 * or a network drop) must keep the guest's drawn client nicknames on screen, clearing them only when
 * the server refuses the guest with 403 `ApiError` (`kind === 'forbidden'`).
 */

const GROUPS = 'src/contexts/ClientGroupContext.tsx';
const DRAWN_GROUPS = [{ id: 3, nickname: 'Living Room PC', memberIps: ['192.168.1.30'] }];

const { ApiError } = await import(
  await compileToUrl('../src/services/apiError.ts', {
    '@utils/constants': moduleUrl(
      `export const APP_EVENTS = { AUTH_STATE_CHANGED: 'auth-state-changed' };`
    ),
    '@/i18n': moduleUrl(`export default { t: (key) => key };`)
  })
);

const mountGuestGroups = () => {
  const { hooks, draw, unmount } = hookStore();
  const reads = [];
  let reconnect = null;
  const Groups = make(
    GROUPS,
    'ClientGroupProvider',
    withStubs(GROUPS, {
      React: { ...React, ...hooks },
      ...hooks,
      ApiError,
      useAuth: () => ({ authMode: 'guest', isLoading: false }),
      useDefaultGuestPreferences: () => ({ prefs: { showClientNicknames: true } }),
      useMockMode: () => ({ mockMode: false }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useReconnectRefetch: (_isConnected, refetch) => {
        reconnect = refetch;
      },
      useManagerLoading: make('src/hooks/useManagerLoading.ts', 'useManagerLoading', hooks),
      useTimeoutCallback: () => () => undefined,
      ApiService: {
        getClientGroups: () =>
          new Promise((resolve, reject) => {
            reads.push({ resolve, reject });
          })
      },
      ClientGroupContext: { Provider: inert('ClientGroupContext') },
      useLoadLifecycle: loadLifecycle(hooks)
    })
  );
  const shown = () => draw(() => Groups({ children: null })).props.value;
  const { settle } = heldPage(shown, unmount);
  return { shown, reads, settle, unmount, triggerReconnect: () => reconnect() };
};

test('a guest reload failure keeps drawn nicknames on 503 or network drop and clears them only on 403 forbidden', async () => {
  const wrong = [];
  await quietConsole(async () => {
    for (const [label, failure, shouldClear] of [
      [
        'HTTP 503 server restart',
        new ApiError({ status: 503, kind: 'http', body: null, message: 'HTTP 503: Unavailable' }),
        false
      ],
      ['network drop', new TypeError('Failed to fetch'), false],
      [
        'HTTP 403 forbidden',
        new ApiError({
          status: 403,
          kind: 'forbidden',
          body: null,
          message: 'HTTP 403: Forbidden'
        }),
        true
      ]
    ]) {
      const guest = mountGuestGroups();
      try {
        guest.shown();
        await guest.settle();
        assert.equal(guest.reads.length, 1, `${label}: initial guest read started`);
        guest.reads.shift().resolve(DRAWN_GROUPS);
        await guest.settle();
        assert.deepEqual(guest.shown().clientGroups, DRAWN_GROUPS);

        guest.triggerReconnect();
        await guest.settle();
        assert.equal(guest.reads.length, 1, `${label}: reload started`);
        guest.reads.shift().reject(failure);
        await guest.settle();

        const groupsAfter = guest.shown().clientGroups;
        if (shouldClear && groupsAfter.length !== 0) {
          wrong.push(`${label}: kept ${groupsAfter.length} group(s) after server forbade guest`);
        }
        if (!shouldClear && groupsAfter.length === 0) {
          wrong.push(`${label}: cleared drawn guest nicknames on a non-forbidden failure`);
        }
      } finally {
        guest.unmount();
      }
    }
  });

  assert.deepEqual(
    wrong,
    [],
    `guest client nicknames cleared on non-forbidden reload failures: ${wrong.join('; ')}`
  );
});
