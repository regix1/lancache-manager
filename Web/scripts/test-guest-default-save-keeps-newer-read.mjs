import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import {
  EDGE_HOOK,
  eventHub,
  heldPage,
  hookStore,
  mount,
  quietConsole,
  reconnectHub
} from './component-hooks.mjs';
import { elementsIn, inert, ofType } from './component-tree.mjs';
import { send } from './grafana-card.mjs';
import { guestPane, guestProps } from './guest-pane.mjs';
import { PREFILL_SERVICES } from './session-preferences-pane.mjs';
import { make, ordersOf } from './transpile-module.mjs';
import { USERS } from './users-page.mjs';

/**
 * Users > Guest access. The admin saves a guest-default setting; the server stores it at once but
 * its answer is slow. The socket drops, so this page hears no change event, and another admin saves
 * a different value. The socket comes back and the page reads the guest defaults again, so that
 * read carries the other admin's value. The page must end on what the server holds, the other
 * admin's value, in every order of the other admin's save, the read's send, the read's answer and
 * the slow save's answer. Both the five host saves in UserTab and the three default-preference
 * reply paths in GuestConfiguration are checked.
 */

const STEPS = ['other admin saved', 'read sent', 'read answered', 'save answered'];
// Only a read sent after the other admin's save can carry it, and a read is answered only after it was sent.
const ORDERS = ordersOf(STEPS).filter(
  (order) =>
    order.indexOf('other admin saved') < order.indexOf('read sent') &&
    order.indexOf('read sent') < order.indexOf('read answered')
);

const USER_TAB_READS = [
  'getGuestConfig',
  'getGuestSessionDuration',
  'getGuestThemePreference',
  'getDefaultGuestRefreshRate'
];

/**
 * Each guest-default save in UserTab: the callback prop handed to GuestConfiguration, the ApiService
 * method it calls, the values before, saved and written by the other admin, and how to read the
 * value UserTab passes back to GuestConfiguration.
 */
const USER_TAB_SAVES = [
  {
    name: 'UserTab guest session duration',
    saveApi: 'setGuestSessionDuration',
    before: 6,
    saved: 24,
    other: 12,
    setServer: (server, value) => {
      server.duration = { durationHours: value, source: 'ui', envVarValue: 6 };
    },
    invoke: (paneProps) => paneProps.onDurationChange(24),
    reply: () => ({ durationHours: 24, source: 'ui', envVarValue: 6 }),
    shown: (paneProps) => paneProps.guestDuration?.durationHours
  },
  {
    name: 'UserTab guest mode lock',
    saveApi: 'setGuestConfigLock',
    before: false,
    saved: true,
    other: false,
    setServer: (server, value) => {
      server.guestLock = value;
    },
    invoke: (paneProps) => paneProps.onToggleGuestLock(true),
    reply: () => undefined,
    shown: (paneProps) => paneProps.guestModeLocked
  },
  {
    name: 'UserTab default guest theme',
    saveApi: 'setGuestThemePreference',
    before: 'dark-default',
    saved: 'graphite',
    other: 'light-default',
    setServer: (server, value) => {
      server.theme = value;
    },
    invoke: (paneProps) => paneProps.onGuestThemeChange('graphite'),
    reply: () => undefined,
    shown: (paneProps) => paneProps.defaultGuestTheme
  },
  {
    name: 'UserTab default guest refresh rate',
    saveApi: 'setDefaultGuestRefreshRate',
    before: 'STANDARD',
    saved: 'FAST',
    other: 'LIVE',
    setServer: (server, value) => {
      server.refreshRate = value;
    },
    invoke: (paneProps) => paneProps.onGuestRefreshRateChange('FAST'),
    reply: () => undefined,
    shown: (paneProps) => paneProps.defaultGuestRefreshRate
  },
  {
    name: 'UserTab guest refresh rate lock',
    saveApi: 'setGuestRefreshRateLock',
    before: false,
    saved: true,
    other: false,
    setServer: (server, value) => {
      server.refreshRateLock = value;
    },
    invoke: (paneProps) => paneProps.onGuestRefreshRateLockChange(true),
    reply: () => undefined,
    shown: (paneProps) => paneProps.guestRefreshRateLocked
  }
];

/** Mounts UserTab with held guest-default reads and saves and a SignalR reconnect trigger. */
const openUserTab = () => {
  const server = {
    duration: { durationHours: 6, source: 'ui', envVarValue: 6 },
    guestLock: false,
    theme: 'dark-default',
    refreshRate: 'STANDARD',
    refreshRateLock: false
  };
  const hub = eventHub();
  let page = null;
  const read = (api, snapshot) => () => {
    const answer = page.held(api)();
    page.reads.at(-1).value = snapshot();
    return answer;
  };
  const save =
    (api) =>
    (...args) =>
      page.held(api)(...args);
  const view = mount(USERS, 'UserTab', {
    useTranslation: () => ({ t: (key) => key }),
    useAuth: () => ({
      accountId: 'admin',
      isMainAdmin: true,
      authenticationEnabled: true,
      accountMode: true,
      sessionType: 'admin'
    }),
    useIsDesktop: () => true,
    useSignalR: () => hub,
    useUserSessions: () => ({
      sessions: [],
      historySessions: [],
      loading: false,
      loaded: true,
      loadError: null,
      reload: async () => undefined,
      getSessionStatus: () => 'active'
    }),
    useUserAccounts: () => ({
      accounts: [],
      loading: false,
      loaded: true,
      loadError: null,
      reload: async () => undefined,
      saveAccount: async () => undefined,
      deleteAccount: async () => undefined,
      setAccountDisabled: async () => undefined,
      disablingAccountId: null
    }),
    useGuestThreadDefaults: () => ({
      values: {},
      error: null,
      retrying: false,
      retry: async () => undefined
    }),
    storage: {
      getJSON: () => null,
      setJSON: () => undefined,
      removeItem: () => undefined
    },
    getErrorMessage: (error) => error.message,
    themeService: {
      loadThemes: async () => ({
        themes: [
          { meta: { id: 'dark-default', name: 'Dark' } },
          { meta: { id: 'graphite', name: 'Graphite' } },
          { meta: { id: 'light-default', name: 'Light' } }
        ],
        loadError: null
      })
    },
    ApiService: {
      getGuestConfig: read('getGuestConfig', () => ({ isLocked: server.guestLock })),
      getGuestSessionDuration: read('getGuestSessionDuration', () => ({ ...server.duration })),
      getGuestThemePreference: read('getGuestThemePreference', () => ({ themeId: server.theme })),
      getDefaultGuestRefreshRate: read('getDefaultGuestRefreshRate', () => ({
        refreshRate: server.refreshRate,
        locked: server.refreshRateLock
      })),
      setGuestSessionDuration: save('setGuestSessionDuration'),
      setGuestConfigLock: save('setGuestConfigLock'),
      setGuestThemePreference: save('setGuestThemePreference'),
      setDefaultGuestRefreshRate: save('setDefaultGuestRefreshRate'),
      setGuestRefreshRateLock: save('setGuestRefreshRateLock')
    }
  });
  page = heldPage(() => view.draw({}), view.unmount);
  const hasRead = () =>
    USER_TAB_READS.every((api) => page.reads.some((entry) => entry.api === api));
  /** Answers the oldest loadGuestDefaults batch of four reads with what each snapshotted when sent. */
  const answerRead = async () => {
    for (const api of USER_TAB_READS) {
      const index = page.reads.findIndex((entry) => entry.api === api);
      assert.notEqual(index, -1, `no ${api} request is out`);
      const [entry] = page.reads.splice(index, 1);
      entry.resolve(entry.value);
    }
    await page.settle();
  };
  const reconnect = () => reconnectHub(hub, page);
  const guestPaneProps = () => {
    const found = ofType(page.drawOnce(), 'GuestConfiguration');
    assert.equal(found.length, 1, `UserTab drew ${found.length} GuestConfiguration panes`);
    return found[0].props;
  };
  return { server, page, hasRead, answerRead, reconnect, guestPaneProps };
};

test("a slow UserTab guest-default save does not paint over a newer read that carries another admin's save", async () => {
  assert.ok(USER_TAB_SAVES.length > 0);
  const wrong = [];
  for (const member of USER_TAB_SAVES) {
    for (const order of ORDERS) {
      const tab = openUserTab();
      member.setServer(tab.server, member.before);
      tab.page.drawOnce();
      await tab.page.settle();
      await tab.answerRead();
      assert.equal(member.shown(tab.guestPaneProps()), member.before, `${member.name}: loaded`);

      const saving = member.invoke(tab.guestPaneProps());
      await tab.page.settle();
      // The save reached the server and was stored; only its answer is still on the way.
      member.setServer(tab.server, member.saved);

      for (const step of order) {
        if (step === 'other admin saved') member.setServer(tab.server, member.other);
        else if (step === 'read sent') await tab.reconnect();
        else if (step === 'read answered') await tab.answerRead();
        else {
          const index = tab.page.reads.findIndex((entry) => entry.api === member.saveApi);
          assert.notEqual(index, -1, `${member.name}: no ${member.saveApi} request is out`);
          tab.page.reads.splice(index, 1)[0].resolve(member.reply());
          await saving;
          await tab.page.settle();
        }
      }

      const shown = await quietConsole(async () => {
        while (tab.hasRead()) await tab.answerRead();
        return member.shown(tab.guestPaneProps());
      });
      if (shown !== member.other)
        wrong.push(
          `${member.name}, ${order.join(', then ')}: the server holds ${JSON.stringify(member.other)} but UserTab passes ${JSON.stringify(shown)}`
        );
      tab.page.unmount();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

const DEFAULT_PREFS_PATH = '/api/system/default-guest-preferences';
const SHARP_CORNERS_LABEL = 'user.guest.preferences.sharpCorners.label';
const CLOCK_SERVER_24H = { useLocalTimezone: false, useUtcTimezone: false, use24HourFormat: true };
const CLOCK_UTC = { useLocalTimezone: false, useUtcTimezone: true, use24HourFormat: true };
const CLOCK_LOCAL_24H = { useLocalTimezone: true, useUtcTimezone: false, use24HourFormat: true };

/**
 * Mounts GuestConfiguration on a stand-in server whose default-guest-preferences reads and saves
 * and whose prefill config saves are held, while prefill config reads answer immediately.
 */
const openGuestPane = (initialPrefs) => {
  const server = {
    ...CLOCK_SERVER_24H,
    sharpCorners: false,
    disableTooltips: false,
    showDatasourceLabels: true,
    showClientNicknames: false,
    allowedTimeFormats: ['server-24h', 'utc'],
    ...initialPrefs
  };
  const hub = eventHub();
  const store = hookStore();
  const ToggleSwitch = inert('ToggleSwitch');
  const MultiSelectDropdown = inert('MultiSelectDropdown');
  const PaneSettingRow = inert('PaneSettingRow');
  const SaveBar = inert('SaveBar');
  const EnhancedDropdown = inert('EnhancedDropdown');
  let page = null;

  const snapshot = () => ({
    ...server,
    allowedTimeFormats: [...server.allowedTimeFormats]
  });
  globalThis.fetch = (url, options = {}) => {
    const path = String(url);
    const method = options.method ?? 'GET';
    if (path === DEFAULT_PREFS_PATH || path.startsWith(`${DEFAULT_PREFS_PATH}/`)) {
      return send(page, `${method} ${path}`, snapshot, options);
    }
    if (method === 'POST') return send(page, `${method} ${path}`, snapshot, options);
    return Promise.resolve({
      ok: true,
      status: 200,
      json: async () => ({ enabledByDefault: false, durationHours: 2, maxThreadCount: null })
    });
  };

  const Pane = guestPane(store.hooks, (key) => key, {
    useSignalR: () => hub,
    useReconnectRefetch: make(EDGE_HOOK, 'useReconnectRefetch', store.hooks),
    ToggleSwitch,
    MultiSelectDropdown,
    PaneSettingRow,
    SaveBar,
    EnhancedDropdown
  });
  const props = guestProps({ durationHours: 6, source: 'ui', envVarValue: 6 });
  page = heldPage(() => store.draw(() => Pane(props)), store.unmount);

  const ok = (body = {}) => ({ ok: true, status: 200, json: async () => body });
  const hasPrefsRead = () => page.reads.some((entry) => entry.api === `GET ${DEFAULT_PREFS_PATH}`);
  const answerPrefsRead = async () => {
    const index = page.reads.findIndex((entry) => entry.api === `GET ${DEFAULT_PREFS_PATH}`);
    assert.notEqual(index, -1, 'no default-guest-preferences read is out');
    const [entry] = page.reads.splice(index, 1);
    entry.resolve(ok(entry.value));
    await page.settle();
  };
  const answerSave = async (api, body) => {
    const index = page.reads.findIndex((entry) => entry.api === api);
    assert.notEqual(index, -1, `no ${api} request is out`);
    page.reads.splice(index, 1)[0].resolve(ok(body));
    await page.settle();
  };
  const answerPatch = (suffix, body = {}) =>
    answerSave(`PATCH ${DEFAULT_PREFS_PATH}/${suffix}`, body);
  const reconnect = () => reconnectHub(hub, page);
  const rowSwitch = (label) => {
    let found = null;
    const walk = (node, currentLabel) => {
      if (Array.isArray(node)) {
        node.forEach((child) => walk(child, currentLabel));
        return;
      }
      if (!React.isValidElement(node)) return;
      const nextLabel = node.type === PaneSettingRow ? node.props.label : currentLabel;
      if (node.type === ToggleSwitch && nextLabel === label) found = node.props;
      Object.values(node.props).forEach((value) => walk(value, nextLabel));
    };
    walk(page.drawOnce(), null);
    assert.ok(found, `GuestConfiguration missing switch ${label}`);
    return found;
  };
  const formatsDropdown = () => {
    const found = elementsIn(page.drawOnce()).find((el) => el.type === MultiSelectDropdown);
    assert.ok(found, 'GuestConfiguration missing allowed-formats dropdown');
    return found.props;
  };
  /** The prefill row dropdown named `label`, on the first service's row. */
  const prefillDropdown = (label) =>
    elementsIn(page.drawOnce()).find(
      (el) => el.type === EnhancedDropdown && el.props.triggerAriaLabel === label
    ).props;
  const saveBar = () => {
    const found = elementsIn(page.drawOnce()).find(
      (el) => el.type === SaveBar && el.props.label === 'common.save'
    );
    assert.ok(found, 'GuestConfiguration missing SaveBar');
    return found.props;
  };

  return {
    server,
    page,
    hasPrefsRead,
    answerPrefsRead,
    answerSave,
    answerPatch,
    reconnect,
    deliver: hub.deliver,
    rowSwitch,
    formatsDropdown,
    prefillDropdown,
    saveBar
  };
};

/**
 * The three default-preference reply paths in GuestConfiguration: a boolean preference row save,
 * the allowed-formats save, and the follow-up clock save when the old default leaves the allowed
 * list.
 */
const GUEST_PANE_SAVES = [
  {
    name: 'GuestConfiguration preference row (sharpCorners)',
    initial: { sharpCorners: false },
    startSave: async (pane) => {
      pane.rowSwitch(SHARP_CORNERS_LABEL).onChange('on');
      await pane.page.settle();
      pane.saveBar().onSave();
      await pane.page.settle();
      pane.server.sharpCorners = true;
    },
    otherAdminSaves: (server) => {
      server.sharpCorners = false;
    },
    answerSave: (pane) => pane.answerPatch('sharpCorners'),
    readShown: async (pane) => pane.rowSwitch(SHARP_CORNERS_LABEL).value,
    expected: 'off'
  },
  {
    name: 'GuestConfiguration allowed time formats',
    initial: { ...CLOCK_SERVER_24H, allowedTimeFormats: ['server-24h', 'utc'] },
    startSave: async (pane) => {
      pane.formatsDropdown().onChange(['server-24h']);
      await pane.page.settle();
      pane.saveBar().onSave();
      await pane.page.settle();
      pane.server.allowedTimeFormats = ['server-24h'];
    },
    otherAdminSaves: (server) => {
      server.allowedTimeFormats = ['server-24h', 'local-24h'];
    },
    answerSave: (pane) => pane.answerPatch('allowed-time-formats'),
    readShown: async (pane) => pane.formatsDropdown().values,
    expected: ['server-24h', 'local-24h']
  },
  {
    name: 'GuestConfiguration default clock (updateDefaultTimeFormat)',
    initial: { ...CLOCK_SERVER_24H, allowedTimeFormats: ['server-24h', 'utc', 'local-24h'] },
    startSave: async (pane) => {
      // Removing the current default ('server-24h') makes Save follow the allowed-formats PATCH
      // with PATCH .../clock for the first remaining format ('utc').
      pane.formatsDropdown().onChange(['utc', 'local-24h']);
      await pane.page.settle();
      pane.saveBar().onSave();
      await pane.page.settle();
      pane.server.allowedTimeFormats = ['utc', 'local-24h'];
      await pane.answerPatch('allowed-time-formats');
      assert.ok(
        pane.page.reads.some((entry) => entry.api === `PATCH ${DEFAULT_PREFS_PATH}/clock`),
        'removing the current default did not start a clock save'
      );
      Object.assign(pane.server, CLOCK_UTC);
    },
    otherAdminSaves: (server) => {
      Object.assign(server, CLOCK_LOCAL_24H);
    },
    answerSave: (pane) => pane.answerPatch('clock', { clock: CLOCK_UTC }),
    readShown: async (pane) => {
      // Narrowing the allowed list to ['local-24h'] leaves the clock alone only when the pane kept
      // the other admin's 'local-24h' default; any other clock triggers a follow-up clock PATCH.
      pane.formatsDropdown().onChange(['local-24h']);
      await pane.page.settle();
      pane.saveBar().onSave();
      await pane.page.settle();
      await pane.answerPatch('allowed-time-formats');
      return pane.page.reads.some((entry) => entry.api === `PATCH ${DEFAULT_PREFS_PATH}/clock`)
        ? 'rewrote clock'
        : 'local-24h';
    },
    expected: 'local-24h'
  }
];

test("a prefill row saved while another admin's push arrives keeps the pushed row when the save answers", async () => {
  const steam = PREFILL_SERVICES[0];
  const shippedFetch = globalThis.fetch;
  const push = (pane, row) =>
    pane.deliver(steam.guestConfigChangedEvent, {
      enabledByDefault: row.enabledByDefault,
      durationHours: row.durationHours,
      [steam.configEventThreadField]: row.maxThreadCount
    });
  const saved = { enabledByDefault: false, durationHours: 3, maxThreadCount: null };
  const other = { enabledByDefault: false, durationHours: 1, maxThreadCount: 8 };
  try {
    // The server announces each save before it answers it, so the row's own push may come first.
    for (const [pushes, shown] of [
      [[saved, other], { hours: '1', threads: '8' }],
      [[other], { hours: '1', threads: '8' }],
      [[saved], { hours: '3', threads: '' }],
      [[], { hours: '3', threads: '' }]
    ]) {
      const pane = openGuestPane({});
      pane.page.drawOnce();
      await pane.page.settle();
      pane.prefillDropdown('user.panes.prefs.accessLastsFor').onChange('3');
      await pane.page.settle();
      pane.saveBar().onSave();
      await pane.page.settle();
      for (const row of pushes) push(pane, row);
      await pane.page.settle();
      await pane.answerSave(`POST ${steam.guestConfigPath}`, saved);
      assert.deepEqual(
        {
          hours: pane.prefillDropdown('user.panes.prefs.accessLastsFor').value,
          threads: pane.prefillDropdown('user.panes.prefs.threadsFor').value
        },
        shown,
        `after ${pushes.length} pushes`
      );
      assert.equal(pane.saveBar().dirty, false);
      pane.page.unmount();
    }
  } finally {
    globalThis.fetch = shippedFetch;
  }
});

test("a slow GuestConfiguration default-preference save does not paint over a newer read that carries another admin's save", async () => {
  assert.ok(GUEST_PANE_SAVES.length > 0);
  const shippedFetch = globalThis.fetch;
  const wrong = [];
  try {
    for (const member of GUEST_PANE_SAVES) {
      for (const order of ORDERS) {
        const pane = openGuestPane(member.initial);
        pane.page.drawOnce();
        await pane.page.settle();
        await pane.answerPrefsRead();

        await member.startSave(pane);

        for (const step of order) {
          if (step === 'other admin saved') member.otherAdminSaves(pane.server);
          else if (step === 'read sent') await pane.reconnect();
          else if (step === 'read answered') await pane.answerPrefsRead();
          else await member.answerSave(pane);
        }

        const shown = await quietConsole(async () => {
          while (pane.hasPrefsRead()) await pane.answerPrefsRead();
          return member.readShown(pane);
        });
        const matches =
          Array.isArray(member.expected) && Array.isArray(shown)
            ? JSON.stringify(shown) === JSON.stringify(member.expected)
            : shown === member.expected;
        if (!matches)
          wrong.push(
            `${member.name}, ${order.join(', then ')}: the server holds ${JSON.stringify(member.expected)} but the pane shows ${JSON.stringify(shown)}`
          );
        pane.page.unmount();
      }
    }
  } finally {
    globalThis.fetch = shippedFetch;
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
