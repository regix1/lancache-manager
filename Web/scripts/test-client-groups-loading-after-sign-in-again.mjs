import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { heldPage, hookStore, loadLifecycle } from './component-hooks.mjs';
import { inert, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * Signing out to a guest without nicknames clears the client nicknames. Signing in again on the
 * same page reads them from nothing, so the list reports loading until they land, the way it does
 * on the first read: the Clients page then draws its placeholders instead of a list with no
 * nicknames that changes when they arrive.
 */

const GROUPS = 'src/contexts/ClientGroupContext.tsx';
const LOUNGE = { id: 3, nickname: 'Lounge', memberIps: ['10.0.0.5'] };

test('client nicknames read after signing in again report loading until they land', async () => {
  const auth = { authMode: 'authenticated', isLoading: false };
  const { hooks, draw, unmount } = hookStore();
  const reads = [];
  const Groups = make(
    GROUPS,
    'ClientGroupProvider',
    withStubs(GROUPS, {
      React: { ...React, ...hooks },
      ...hooks,
      useAuth: () => auth,
      useDefaultGuestPreferences: () => ({ prefs: { showClientNicknames: false } }),
      useMockMode: () => ({ mockMode: false }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useReconnectRefetch: () => undefined,
      useManagerLoading: make('src/hooks/useManagerLoading.ts', 'useManagerLoading', hooks),
      useTimeoutCallback: () => () => undefined,
      ApiService: {
        getClientGroups: () =>
          new Promise((resolve) => {
            reads.push(resolve);
          })
      },
      ClientGroupContext: { Provider: inert('ClientGroupContext') },
      useLoadLifecycle: loadLifecycle(hooks)
    })
  );
  const shown = () => draw(() => Groups({ children: null })).props.value;
  const { settle } = heldPage(shown, unmount);

  shown();
  await settle();
  assert.equal(reads.length, 1, 'the signed-in page did not read the nicknames');
  reads.shift()([LOUNGE]);
  await settle();
  assert.deepEqual(
    shown().clientGroups.map((group) => group.nickname),
    ['Lounge']
  );
  assert.equal(shown().loading, false);

  // Signed out to a guest who may not see nicknames: the list is cleared.
  auth.authMode = 'guest';
  await settle();
  assert.deepEqual(shown().clientGroups, []);
  assert.equal(shown().loading, false, 'a guest without nicknames is left with a spinner');

  // Signed in again on the same page; the nickname read is held.
  auth.authMode = 'authenticated';
  await settle();
  assert.equal(reads.length, 1, 'signing in again did not read the nicknames');
  assert.equal(
    shown().loading,
    true,
    'after signing in again the cleared nickname list reported loaded while its read was out'
  );

  reads.shift()([LOUNGE]);
  await settle();
  assert.equal(shown().loading, false);
  assert.deepEqual(
    shown().clientGroups.map((group) => group.nickname),
    ['Lounge']
  );
  unmount();
});
