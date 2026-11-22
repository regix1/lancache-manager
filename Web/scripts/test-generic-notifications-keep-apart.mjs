import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { featureTree, inert } from './component-tree.mjs';
import { MemoryStorage, loadNotificationModules, translator } from './transpile-module.mjs';

/**
 * Two different generic notices are two cards. A Chinese reader gets translated text, so two
 * unrelated generic notices of the same length must both stay on screen; the second must never
 * replace the first. The shipped NotificationsProvider is drawn on a hook store, and the test adds
 * the cards through the `addNotification` it provides and reads the `notifications` it provides.
 */

const NOTIFICATIONS_SOURCE = 'src/contexts/notifications/NotificationsContext.tsx';
const zhText = translator('zh');

/** A server call that never answers: the provider's reads stay pending and change nothing. */
const never = () => new Promise(() => undefined);

const mountNotifications = async () => {
  globalThis.window ??= new EventTarget();
  globalThis.document ??= Object.assign(new EventTarget(), { visibilityState: 'visible' });
  globalThis.localStorage ??= new MemoryStorage();
  globalThis.sessionStorage ??= new MemoryStorage();
  // The provider's run-list read goes through fetch; it never answers here.
  globalThis.fetch = never;
  const { hooks, draw } = hookStore();
  const { Root } = await featureTree(NOTIFICATIONS_SOURCE, 'NotificationsProvider', {
    // The notification modules read the app's translations module, which the harness does not load.
    ...(await loadNotificationModules()),
    ApiError: class ApiError extends Error {},
    React: { ...React, ...hooks },
    ...hooks,
    useSignalR: () => ({
      invoke: never,
      isConnected: false,
      on: () => undefined,
      off: () => undefined
    }),
    useAuth: () => ({ authMode: 'authenticated', isLoading: false, sessionId: 'session-1' }),
    useReconnectRefetch: () => undefined,
    useNotificationHandlers: () => undefined,
    ApiService: new Proxy({}, { get: () => never }),
    themeService: new Proxy({}, { get: () => () => undefined }),
    hasRecentUserInteraction: () => false,
    NotificationsContext: { Provider: inert('NotificationsContextProvider') }
  });
  let value = null;
  const render = () => {
    value = draw(() => Root({ children: null })).props.value;
  };
  render();
  await turn();
  render();
  return {
    add: async (card) => {
      value.addNotification(card);
      await turn();
      render();
    },
    shown: () => value.notifications.map((card) => card.message).sort()
  };
};

test('two different generic notices of the same length both stay on screen', async () => {
  const first = zhText('common.fullAuthRequired');
  const second = zhText('tooltips.resetCardLayout');
  assert.notEqual(first, second);
  assert.equal(first.length, second.length);

  const page = await mountNotifications();
  await page.add({ type: 'generic', status: 'failed', message: first });
  await page.add({ type: 'generic', status: 'failed', message: second });

  assert.deepEqual(
    page.shown(),
    [first, second].sort(),
    `the second generic notice "${second}" replaced the unrelated first one "${first}"`
  );
});
