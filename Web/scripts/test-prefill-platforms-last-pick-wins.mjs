import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { featureTree, inert } from './component-tree.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * On the Prefill page an admin changes the platform list, then changes it again before the first
 * save answers. The last pick is what the admin asked for: once it is made, the platform picker must
 * show it after every server answer, and the server must end up storing it, whatever order the server
 * answers the saves in. Each stored save makes the server broadcast PrefillDefaultsChanged, and the
 * page reads its defaults again. The shipped prefill page is drawn on a hook store; the test reads the
 * platform list the picker is handed and picks through the picker's own change prop, with every save
 * held until the test answers it.
 */

const PANEL = 'src/components/features/prefill/PrefillPanel.tsx';

/** Every element of a drawn tree, depth first. */
const elementsOf = (node, out = []) => {
  if (Array.isArray(node)) {
    for (const child of node) elementsOf(child, out);
    return out;
  }
  if (!React.isValidElement(node)) return out;
  out.push(node);
  for (const value of Object.values(node.props)) elementsOf(value, out);
  return out;
};

const typeName = (element) =>
  typeof element.type === 'string' ? element.type : (element.type?.name ?? '');

/** A server call that never answers: the page's other reads stay pending and change nothing. */
const never = () => new Promise(() => undefined);

const mountPage = async () => {
  const { hooks, draw } = hookStore();
  const server = { stored: ['windows'], sent: [], pending: [] };
  const broadcasts = new Map();
  const signalR = {
    session: { id: 'session-1', loginAttempt: null, maxConcurrentRuns: 1 },
    runs: [],
    runErrors: {},
    canStart: true,
    isConnected: true,
    isConnecting: false,
    isCreating: false,
    isInitializing: false,
    isLoggedIn: true,
    isPrefillActive: false,
    hubConnectFailed: false,
    createSessionError: null,
    timeRemaining: 3600,
    hubConnection: { current: null },
    expectedAppCountRef: { current: 0 },
    cancelPrefill: never,
    createSession: never,
    refreshRuns: never,
    setIsLoggedIn: () => undefined,
    setSession: () => undefined,
    setTimeRemaining: () => undefined
  };
  const ApiService = new Proxy(
    {
      getPrefillDefaults: async () => ({
        operatingSystems: server.stored,
        maxConcurrency: 'auto',
        maxThreadLimit: null,
        autoMaxConcurrency: 16
      }),
      updatePrefillDefaults: (body) =>
        new Promise((resolve) => {
          const save = { index: server.sent.length, body, resolve };
          server.sent.push(save);
          server.pending.push(save);
        })
    },
    { get: (target, name) => (name in target ? target[name] : never) }
  );
  const featureStubs = Object.fromEntries(
    [
      'ActivityLog',
      'GameSelectionModal',
      'NetworkStatusSection',
      'PrefillHomePage',
      'PrefillLoadingState',
      'PrefillProgressCard',
      'PrefillCommandButtons'
    ].map((name) => [name, inert(name)])
  );
  const { Root, draw: drawTree } = await featureTree(PANEL, 'ServicePrefillPanel', {
    React: { ...React, ...hooks },
    ...hooks,
    ...featureStubs,
    useTranslation: () => ({
      t: (key, values) => (values ? `${key} ${JSON.stringify(values)}` : key)
    }),
    usePrefillContext: () => ({
      logEntries: [],
      addLog: () => undefined,
      clearLogs: () => undefined,
      runCompletions: [],
      isRunCompletionDismissed: () => false,
      clearAllPrefillStorage: () => undefined
    }),
    useAuth: () => ({
      isAdmin: true,
      sessionType: 'admin',
      steamPrefillEnabled: true,
      epicPrefillEnabled: false,
      battlenetPrefillEnabled: false,
      riotPrefillEnabled: false,
      xboxPrefillEnabled: false
    }),
    useSignalR: () => ({
      on: (event, handler) => broadcasts.set(event, handler),
      off: (event, handler) => {
        if (broadcasts.get(event) === handler) broadcasts.delete(event);
      },
      isConnected: true
    }),
    useErrorHandler: () => ({ notifyError: () => undefined }),
    useReconnectRefetch: () => undefined,
    usePrefillSignalR: () => signalR,
    usePrefillSteamAuth: () => ({
      state: {},
      actions: {},
      loginDeadline: null,
      loginAttemptRef: { current: null },
      trigger2FAPrompt: () => undefined,
      triggerEmailPrompt: () => undefined
    }),
    ApiService,
    assertOk: () => undefined,
    // The service table imports the service icons, which the harness does not compile from a .ts file.
    prefillServiceConfig: () => ({
      hubPath: '/hubs/prefill',
      guestConfigChangedEvent: 'SteamGuestConfigChanged',
      icon: inert('SteamIcon'),
      iconBgClass: 'steam',
      prefillCommands: [],
      serviceBasePath: '/api/prefill-admin',
      serviceNameKey: 'steam',
      supportedOperatingSystems: ['windows', 'linux', 'macos']
    }),
    // These helpers read the app's translations module, which the harness does not load.
    getErrorMessage: (error) => error.message,
    formatBytes: (bytes) => `${bytes} B`,
    formatTimeRemaining: (seconds) => `${seconds} s`
  });
  const props = {
    onSessionEnd: () => undefined,
    hubPath: '/hubs/prefill',
    serviceId: 'steam',
    pendingService: null,
    onPendingServiceHandled: () => undefined,
    onServiceStart: () => undefined
  };
  let drawn = [];
  const render = () => {
    drawn = elementsOf(draw(() => drawTree(Root(props))));
  };
  const settle = async () => {
    for (let pass = 0; pass < 8; pass += 1) {
      await turn();
      render();
    }
  };
  const picker = () => {
    const pickers = drawn.filter((element) => typeName(element) === 'PrefillCommandButtons');
    assert.equal(pickers.length, 1, `expected one platform picker, found ${pickers.length}`);
    return pickers[0].props;
  };
  render();
  await settle();
  return {
    server,
    shows: () => picker().selectedOS.join('+'),
    pick: async (platforms) => {
      picker().onSelectedOSChange(platforms);
      await settle();
    },
    /** The server stores the save, answers it and broadcasts PrefillDefaultsChanged. */
    answer: async (save) => {
      server.pending.splice(server.pending.indexOf(save), 1);
      server.stored = save.body.operatingSystems;
      save.resolve(undefined);
      await settle();
      await broadcasts.get('PrefillDefaultsChanged')?.();
      await settle();
    }
  };
};

const PICKS = [
  [['linux'], ['macos']],
  [['windows', 'linux'], ['linux'], ['windows', 'linux']]
];

test('the last platform list picked wins on screen and on the server, whichever save answers first', async () => {
  const wrong = [];
  for (const picks of PICKS) {
    for (const order of ordersOf(picks.map((_, at) => at))) {
      const page = await mountPage();
      for (const platforms of picks) await page.pick(platforms);
      const last = picks[picks.length - 1].join('+');
      const label = `picks ${picks.map((platforms) => platforms.join('+')).join(', ')}, saves answered in the order ${order.map((at) => `${picks[at].join('+')} (pick ${at + 1})`).join(', ')}`;
      const shown = [page.shows()];
      // Answer the saves the page has sent in this order; a save sent later goes after them.
      for (let step = 0; step < 10 && page.server.pending.length > 0; step += 1) {
        const rank = (save) => {
          const at = order.indexOf(save.index);
          return at === -1 ? order.length + save.index : at;
        };
        const next = [...page.server.pending].sort((a, b) => rank(a) - rank(b))[0];
        await page.answer(next);
        shown.push(page.shows());
      }
      if (shown.some((value) => value !== last))
        wrong.push(
          `${label}: after the last pick (${last}) the picker showed ${shown.join(' -> ')} as the saves answered`
        );
      if (page.server.stored.join('+') !== last)
        wrong.push(
          `${label}: the server stores ${page.server.stored.join('+')}, not the last pick ${last}`
        );
    }
  }
  assert.deepEqual(wrong, [], `an older platform pick won: ${wrong.join('; ')}`);
});
