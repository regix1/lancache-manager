import React from 'react';
import { heldPage, hookStore, loadLifecycle } from './component-hooks.mjs';
import { inert, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

const GROUPS = 'src/contexts/ClientGroupContext.tsx';

/**
 * The nickname context for `viewer`, its reads held. `prefs` are the guest defaults, `ApiError` is
 * the class of a refusal, and `mockGroups` are the groups mock mode shows. Moved from
 * `test-failed-read-keeps-page.mjs`.
 */
export const mountNicknames = (
  viewer,
  { prefs = { showClientNicknames: true }, ApiError = class extends Error {}, mockGroups = [] } = {}
) => {
  const { hooks, draw, unmount } = hookStore();
  const mock = { mockMode: false };
  let reconnect;
  let page;
  const Groups = make(
    GROUPS,
    'ClientGroupProvider',
    withStubs(GROUPS, {
      React: { ...React, ...hooks },
      ...hooks,
      ApiError,
      useAuth: () => viewer,
      useDefaultGuestPreferences: () => ({ prefs }),
      useMockMode: () => mock,
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useReconnectRefetch: (_connected, refetch) => {
        reconnect = refetch;
      },
      useManagerLoading: make('src/hooks/useManagerLoading.ts', 'useManagerLoading', hooks),
      useLoadLifecycle: loadLifecycle(hooks),
      useTimeoutCallback: () => () => undefined,
      MockDataService: { generateMockClientGroups: () => mockGroups },
      ApiService: { getClientGroups: (...args) => page.held('nicknames')(...args) },
      ClientGroupContext: { Provider: inert('ClientGroupContext') }
    })
  );
  const shown = () => draw(() => Groups({ children: null })).props.value;
  page = heldPage(shown, unmount);
  return { ...page, shown, mock, reconnect: () => reconnect(), ApiError };
};
