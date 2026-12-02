import React from 'react';
import { eventHub, hookStore, turn } from './component-hooks.mjs';
import { featureTree, inert } from './component-tree.mjs';

/**
 * The shipped refresh-rate provider in one window, on a hook store. Moved unchanged from
 * `test-refresh-rate-window-follows-the-server.mjs`; its hub is the shared `eventHub`.
 */

export const RATES = {
  LIVE: 1000,
  ULTRA: 2000,
  REALTIME: 5000,
  STANDARD: 10000,
  RELAXED: 30000,
  SLOW: 60000
};
export const ADMIN = { authMode: 'authenticated', sessionId: 'admin-1', sessionType: 'admin' };
export const GUEST = { authMode: 'guest', sessionId: 'guest-1', sessionType: 'guest' };
export const ACCOUNT = { authMode: 'authenticated', sessionId: 'account-1', sessionType: 'user' };

/**
 * The shipped provider in one window. `server` holds the install-wide rate and the guest default the
 * reads answer with; `own` is what the window's preferences provider hands it (its own row, the
 * error of that row's read, and the re-read). Saves wait in `saves` until `answer`.
 */
export const mountWindow = async ({ auth, own, server }) => {
  const { hooks, draw } = hookStore();
  const hub = eventHub();
  const saves = [];
  globalThis.window = { dispatchEvent: () => true };
  globalThis.fetch = (url, options) => {
    const method = options?.method ?? 'GET';
    if (method === 'GET' && url === '/api/system/refresh-rate')
      return Promise.resolve(Response.json({ refreshRate: server.systemRate }));
    if (method === 'GET' && url === '/api/system/default-guest-refresh-rate')
      return Promise.resolve(Response.json({ locked: false, refreshRate: server.guestDefault }));
    return new Promise((resolve) =>
      saves.push({ url, method, body: JSON.parse(options?.body ?? 'null'), resolve })
    );
  };
  const ContextValue = inert('ContextValue');
  const { Root: RefreshRates } = await featureTree(
    'src/contexts/RefreshRateContext.tsx',
    'RefreshRateProvider',
    {
      React: { ...React, ...hooks },
      ...hooks,
      i18n: { t: (key) => key },
      APP_EVENTS: { SHOW_TOAST: 'show-toast' },
      REFRESH_RATES: RATES,
      ApiService: {
        getJsonFetchOptions: (body, init) => ({ ...init, body: JSON.stringify(body) })
      },
      assertOk: async (response) => {
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
      },
      getErrorMessage: (error) => error.message,
      useSignalR: () => hub,
      useReconnectRefetch: () => undefined,
      useAuth: () => auth,
      useSessionPreferences: () => ({
        currentPreferences: own.row,
        error: own.error ?? null,
        resyncPreferences: own.resync ?? (() => undefined)
      }),
      RefreshRateContext: { Provider: ContextValue }
    }
  );
  const value = () => draw(() => RefreshRates({ children: null }))?.props.value;
  const settle = async () => {
    for (let step = 0; step < 6; step += 1) {
      value();
      await turn();
    }
    return value();
  };
  const shown = async () => {
    const current = await settle();
    return { shown: current?.refreshRate, pollEveryMs: current?.getRefreshInterval() };
  };
  const answer = async (save, status) => {
    save.resolve(
      new Response(JSON.stringify({}), {
        status,
        headers: { 'Content-Type': 'application/json' }
      })
    );
    await settle();
  };
  return { value, settle, shown, answer, saves, hub };
};

/**
 * What a save sent beside its rate: the admin save's body fields other than the rate, and the own-row
 * save's query string. The server copies these into that save's push, so a window can know its own
 * echo; a push from another writer carries none of this window's.
 */
export const sentWith = (save) => {
  const body = save.body !== null && typeof save.body === 'object' ? { ...save.body } : {};
  delete body.refreshRate;
  const query = Object.fromEntries(new URL(save.url, 'http://lancache.test').searchParams);
  return { ...body, ...query };
};

/** What the server sends after this window's own `save` of `rate` is stored. */
export const announceOwn = (client, own, server, auth, rate, save) => {
  if (auth === ADMIN) {
    server.systemRate = rate;
    client.hub.deliver('SystemRefreshRateChanged', { refreshRate: rate, ...sentWith(save) });
  } else {
    // UserPreferencesUpdated for this session (`UserPreferencesController.SetSessionRefreshRate`), on the hub the
    // provider listens on, and stored as the window's row as the preferences provider stores it.
    const preferences = { ...own.row, refreshRate: rate, refreshRateLocked: false };
    own.row = preferences;
    client.hub.deliver('UserPreferencesUpdated', {
      sessionId: auth.sessionId,
      preferences,
      ...sentWith(save)
    });
  }
};
