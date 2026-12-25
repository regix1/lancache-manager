import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { eventHub, hookStore, quietConsole, turn } from './component-hooks.mjs';
import { elementsIn, inert } from './component-tree.mjs';
import { guestPane, guestProps } from './guest-pane.mjs';
import {
  DEFAULT_PREFERENCES,
  PREFILL_SERVICES,
  mountSessionPreferencesPane
} from './session-preferences-pane.mjs';
import { reply } from './sign-out-auth-service.mjs';

/**
 * When an admin drafts an edit in `SessionPreferences` or `GuestConfiguration` and a server read or
 * SignalR push updates the underlying stored value to equal the drafted value, the matching draft
 * entry must be pruned so the SaveBar returns to `dirty === false` instead of staying dirty for a
 * no-op save.
 */

const SHARP_CORNERS = 'user.guest.preferences.sharpCorners.label';
const TIME_FORMATS = 'user.panes.prefs.timeFormats';
const SIGN_IN = 'user.panes.prefs.newGuestsCanSignIn';

const GUEST_SESSION = {
  id: 'guest-1',
  sessionType: 'guest',
  isCurrentSession: false,
  ...Object.fromEntries(PREFILL_SERVICES.map((service) => [service.sessionEnabledField, false]))
};

const storedSessionPrefs = (overrides = {}) => ({
  ...DEFAULT_PREFERENCES,
  steamMaxThreadCount: null,
  epicMaxThreadCount: null,
  xboxMaxThreadCount: null,
  battleNetMaxThreadCount: null,
  riotMaxThreadCount: null,
  ...overrides
});

test('SessionPreferences and GuestConfiguration prune draft entries when a server read or push matches the draft', async () => {
  const shippedFetch = globalThis.fetch;
  const wrong = [];

  try {
    // 1. SessionPreferences: draft sharpCorners, allowedTimeFormats, and Steam thread limit; then a
    //    UserPreferencesUpdated reload brings those exact values from the server.
    const serverSession = { stored: storedSessionPrefs({ sharpCorners: false }) };
    const api = {
      getFetchOptions: () => ({}),
      getSessionPreferences: async () => ({ ...serverSession.stored })
    };
    const sessionPane = await mountSessionPreferencesPane({
      session: GUEST_SESSION,
      viewer: 'admin',
      api
    });
    await sessionPane.settle();

    const saveBarOfSession = (tree) =>
      elementsIn(tree).find(
        (el) => el.type === sessionPane.SaveBar && el.props.label === 'common.save'
      )?.props;
    const rowControl = (tree, label, controlType) => {
      const row = elementsIn(tree).find(
        (el) => el.type === sessionPane.PaneSettingRow && el.props.label === label
      );
      assert.ok(row, `SessionPreferences missing row ${label}`);
      return elementsIn(row).find((el) => el.type === controlType)?.props;
    };
    const steamThreadDropdown = (tree) =>
      elementsIn(tree).find(
        (el) =>
          el.type === sessionPane.EnhancedDropdown &&
          el.props.triggerAriaLabel === 'user.panes.prefs.threadsFor'
      )?.props;
    const steamAccessToggle = (tree) =>
      elementsIn(tree).find(
        (el) => el.type === sessionPane.ToggleSwitch && el.props.value === 'off'
      )?.props;

    rowControl(sessionPane.view(), SHARP_CORNERS, sessionPane.ToggleSwitch).onChange('on');
    rowControl(sessionPane.view(), TIME_FORMATS, sessionPane.MultiSelectDropdown).onChange(['utc']);
    steamThreadDropdown(sessionPane.view()).onChange('16');
    steamAccessToggle(sessionPane.view()).onChange('on');
    await sessionPane.settle();
    assert.equal(saveBarOfSession(sessionPane.view())?.dirty, true, 'drafts marked SaveBar dirty');

    // Server updates session preferences and session prefill access to match all drafted values.
    serverSession.stored = storedSessionPrefs({
      sharpCorners: true,
      allowedTimeFormats: ['utc'],
      steamMaxThreadCount: 16
    });
    GUEST_SESSION[PREFILL_SERVICES[0].sessionEnabledField] = true;
    sessionPane.hub.deliver('UserPreferencesUpdated', {
      sessionId: GUEST_SESSION.id,
      preferences: { ...serverSession.stored }
    });
    await sessionPane.settle();

    if (saveBarOfSession(sessionPane.view())?.dirty !== false) {
      wrong.push(
        'SessionPreferences: SaveBar stayed dirty after server reload/session update matched every drafted value'
      );
    }
    GUEST_SESSION[PREFILL_SERVICES[0].sessionEnabledField] = false;

    // 2. GuestConfiguration: draft host setting, default preferences (both push and reload), and
    //    prefill config (both push and reload); then stored state arrives matching each drafted value.
    let reconnectGuest = null;
    const guestStore = hookStore();
    const guestHub = eventHub();
    const ToggleSwitch = inert('ToggleSwitch');
    const MultiSelectDropdown = inert('MultiSelectDropdown');
    const EnhancedDropdown = inert('EnhancedDropdown');
    const PaneSettingRow = inert('PaneSettingRow');
    const SaveBar = inert('SaveBar');

    let defaultPrefsBody = {
      useLocalTimezone: false,
      useUtcTimezone: false,
      use24HourFormat: true,
      sharpCorners: false,
      disableTooltips: false,
      showDatasourceLabels: true,
      showClientNicknames: false,
      allowedTimeFormats: ['server-24h']
    };
    const steamService = PREFILL_SERVICES[0];
    let steamConfigBody = { enabledByDefault: false, durationHours: 2, maxThreadCount: null };
    globalThis.fetch = async (url) => {
      if (url === '/api/system/default-guest-preferences') {
        return { ok: true, status: 200, json: async () => ({ ...defaultPrefsBody }) };
      }
      if (url === steamService.guestConfigPath) {
        return { ok: true, status: 200, json: async () => ({ ...steamConfigBody }) };
      }
      return {
        ok: true,
        status: 200,
        json: async () => ({ enabledByDefault: false, durationHours: 2, maxThreadCount: null })
      };
    };

    const GuestPane = guestPane(guestStore.hooks, (key) => key, {
      useSignalR: () => ({ on: guestHub.on, off: guestHub.off, isConnected: true }),
      useReconnectRefetch: (_connected, refetch) => {
        reconnectGuest = refetch;
      },
      ToggleSwitch,
      MultiSelectDropdown,
      EnhancedDropdown,
      PaneSettingRow,
      SaveBar
    });

    const hostProps = guestProps({ durationHours: 6, source: 'ui', envVarValue: 6 });
    const drawGuest = () => guestStore.draw(() => GuestPane(hostProps));
    const settleGuest = async () => {
      for (let step = 0; step < 8; step += 1) {
        await turn();
        drawGuest();
      }
    };

    drawGuest();
    await settleGuest();

    const guestSaveBar = (tree) =>
      elementsIn(tree).find((el) => el.type === SaveBar && el.props.label === 'common.save')?.props;
    const guestRowSwitch = (tree, label) => {
      let found = null;
      const walk = (node, currentLabel) => {
        if (Array.isArray(node)) {
          node.forEach((child) => walk(child, currentLabel));
          return;
        }
        if (!React.isValidElement(node)) return;
        const nextLabel = node.type === PaneSettingRow ? node.props.label : currentLabel;
        if (node.type === ToggleSwitch && nextLabel === label) found = node.props;
        Object.values(node.props).forEach((val) => walk(val, nextLabel));
      };
      walk(tree, null);
      assert.ok(found, `GuestConfiguration missing switch ${label}`);
      return found;
    };
    const guestFormatsDropdown = (tree) =>
      elementsIn(tree).find((el) => el.type === MultiSelectDropdown)?.props;
    const guestPrefillSwitches = (tree) =>
      elementsIn(tree)
        .filter((el) => el.type === ToggleSwitch)
        .map((el) => el.props);

    // 2a. SignalR pushes + host prop updates match every drafted value.
    guestRowSwitch(drawGuest(), SIGN_IN).onChange('off');
    guestRowSwitch(drawGuest(), SHARP_CORNERS).onChange('on');
    guestFormatsDropdown(drawGuest()).onChange(['utc']);
    guestPrefillSwitches(drawGuest())[1].onChange('on');
    await settleGuest();
    assert.equal(
      guestSaveBar(drawGuest())?.dirty,
      true,
      'GuestConfiguration drafts marked SaveBar dirty'
    );

    hostProps.guestModeLocked = true;
    guestHub.deliver('DefaultGuestPreferencesChanged', { key: 'sharpCorners', value: true });
    guestHub.deliver('AllowedTimeFormatsChanged', { formats: ['utc'] });
    guestHub.deliver(steamService.guestConfigChangedEvent, {
      enabledByDefault: true,
      durationHours: 2,
      [steamService.configEventThreadField]: null
    });
    await settleGuest();

    if (guestSaveBar(drawGuest())?.dirty !== false) {
      wrong.push(
        'GuestConfiguration (pushes): SaveBar stayed dirty after host props and SignalR pushes matched every drafted value'
      );
    }

    // 2b. Reconnect reads (`loadDefaultGuestPreferences` + `loadPrefillConfigs`) match drafted values.
    guestRowSwitch(drawGuest(), 'activeSessions.preferencesModal.tooltips').onChange('off');
    guestPrefillSwitches(drawGuest())[1].onChange('off');
    await settleGuest();
    assert.equal(
      guestSaveBar(drawGuest())?.dirty,
      true,
      'GuestConfiguration reconnect drafts marked SaveBar dirty'
    );

    defaultPrefsBody = {
      ...defaultPrefsBody,
      sharpCorners: true,
      disableTooltips: true,
      allowedTimeFormats: ['utc']
    };
    steamConfigBody = { enabledByDefault: false, durationHours: 2, maxThreadCount: null };
    reconnectGuest();
    await settleGuest();

    if (guestSaveBar(drawGuest())?.dirty !== false) {
      wrong.push(
        'GuestConfiguration (reads): SaveBar stayed dirty after reconnect reads matched every drafted value'
      );
    }

    guestStore.unmount();
  } finally {
    globalThis.fetch = shippedFetch;
  }

  assert.deepEqual(
    wrong,
    [],
    `draft entries whose values matched newly stored server values stayed dirty on SaveBar: ${wrong.join('; ')}`
  );
});

const SESSION_LENGTH = 'user.panes.prefs.sessionLength';

/**
 * The Guest access pane on `props`, which a test changes as the page around it would, with `fetch`
 * answering its requests. `deliver` hands it a server push and `reconnect` runs its read after a
 * reconnect. `row` finds the control `type` of the row `label`, and `save` the Save bar.
 */
const mountGuestPane = (props, fetch) => {
  const store = hookStore();
  const Row = inert('PaneSettingRow');
  const Bar = inert('SaveBar');
  const Dropdown = inert('EnhancedDropdown');
  const Formats = inert('MultiSelectDropdown');
  const Button = inert('Button');
  const socket = eventHub();
  let reconnect;
  const Pane = guestPane(store.hooks, (key) => key, {
    useSignalR: () => socket,
    useReconnectRefetch: (_connected, onReconnect) => {
      reconnect = onReconnect;
    },
    PaneSettingRow: Row,
    SaveBar: Bar,
    EnhancedDropdown: Dropdown,
    MultiSelectDropdown: Formats,
    Button,
    fetch
  });
  const draw = () => store.draw(() => Pane(props));
  const settle = async () => {
    for (let step = 0; step < 8; step += 1) {
      await turn();
      draw();
    }
  };
  const row = (label, type) =>
    elementsIn(
      elementsIn(draw()).find((element) => element.type === Row && element.props.label === label)
    ).find((element) => element.type === type)?.props;
  return {
    settle,
    unmount: store.unmount,
    deliver: socket.deliver,
    reconnect: () => reconnect(),
    length: () => row(SESSION_LENGTH, Dropdown),
    reset: () => row(SESSION_LENGTH, Button),
    formats: () => elementsIn(draw()).find((element) => element.type === Formats)?.props,
    save: () =>
      elementsIn(draw()).find(
        (element) => element.type === Bar && element.props.label === 'common.save'
      ).props
  };
};

const LOST_ANSWERS = {
  'its time ran out': () => new DOMException('The operation timed out.', 'TimeoutError'),
  'the connection dropped': () => new TypeError('Failed to fetch')
};
const prefillAnswer = { enabledByDefault: false, durationHours: 2, maxThreadCount: null };

test('a waiting Reset of the guest length names a default the server changed meanwhile', async () => {
  const props = guestProps({ durationHours: 12, source: 'ui', envVarValue: 6 });
  const pane = mountGuestPane(props, async () => reply(200, prefillAnswer));
  await pane.settle();
  pane.reset().onClick();
  assert.equal(pane.length().value, '6');
  props.guestDuration = { durationHours: 12, source: 'ui', envVarValue: 24 };
  await pane.settle();
  assert.equal(pane.length().value, '24');
  assert.equal(pane.save().dirty, true, 'the Reset still waits for Save');
  pane.unmount();
});

for (const [how, lost] of Object.entries(LOST_ANSWERS)) {
  test(`a Reset of the guest length whose answer was lost (${how}) but which was stored leaves nothing unsaved and no failure`, async () => {
    const props = guestProps({ durationHours: 12, source: 'ui', envVarValue: 6 });
    props.onDurationChange = async () => {
      throw lost();
    };
    const pane = mountGuestPane(props, async () => reply(200, prefillAnswer));
    await pane.settle();
    pane.reset().onClick();
    pane.save().onSave();
    await pane.settle();
    assert.equal(pane.save().dirty, true, 'nothing shows yet that the Reset was stored');
    assert.ok(pane.save().failure, 'the lost answer is told');

    for (const source of ['default', 'config']) {
      props.guestDuration = { durationHours: 6, source, envVarValue: 6 };
      await pane.settle();
      assert.equal(pane.save().dirty, false, `${source}: the stored Reset still shows as unsaved`);
      assert.ok(!pane.save().failure, `${source}: the failure text stays`);
    }
    pane.unmount();
  });

  test(`allowed formats whose answer was lost (${how}) but which were stored move the default clock and leave nothing unsaved`, async () => {
    const DEFAULTS = '/api/system/default-guest-preferences';
    const stored = {
      useLocalTimezone: true,
      useUtcTimezone: false,
      use24HourFormat: false,
      sharpCorners: false,
      disableTooltips: false,
      showDatasourceLabels: true,
      showClientNicknames: false,
      allowedTimeFormats: ['local-12h', 'utc']
    };
    const fetch = async (url, options) => {
      if (url === DEFAULTS) return reply(200, { ...stored });
      if (url === `${DEFAULTS}/allowed-time-formats`) {
        stored.allowedTimeFormats = JSON.parse(options.body).formats;
        throw lost();
      }
      if (url === `${DEFAULTS}/clock`) {
        const clock = JSON.parse(options.body);
        Object.assign(stored, clock);
        return reply(200, { clock });
      }
      return reply(200, prefillAnswer);
    };
    const pane = mountGuestPane(
      guestProps({ durationHours: 6, source: 'default', envVarValue: 6 }),
      fetch
    );
    await pane.settle();
    pane.formats().onChange(['utc']);
    pane.save().onSave();
    await pane.settle();
    assert.equal(stored.useUtcTimezone, true, 'the default clock is one of the allowed ones');
    assert.equal(pane.save().dirty, false, 'the stored formats still show as unsaved');
    assert.ok(!pane.save().failure, 'the failure text stays');
    pane.unmount();
  });
}

/** How the pane learns that the list was stored after its own read could not show it. */
const LEARNS_LATER = {
  'a read after a reconnect': (pane) => pane.reconnect(),
  'the push of the late save': (pane) =>
    pane.deliver('AllowedTimeFormatsChanged', { formats: ['utc'] })
};

for (const [how, learn] of Object.entries(LEARNS_LATER)) {
  test(`allowed formats whose answer was lost and which only ${how} shows as stored move the default clock`, async () => {
    const DEFAULTS = '/api/system/default-guest-preferences';
    const stored = {
      useLocalTimezone: true,
      useUtcTimezone: false,
      use24HourFormat: false,
      sharpCorners: false,
      disableTooltips: false,
      showDatasourceLabels: true,
      showClientNicknames: false,
      allowedTimeFormats: ['local-12h', 'utc']
    };
    let connectionLost = false;
    let clockSaves = 0;
    const pane = mountGuestPane(
      guestProps({ durationHours: 6, source: 'default', envVarValue: 6 }),
      async (url, options) => {
        if (url === `${DEFAULTS}/allowed-time-formats`) {
          connectionLost = true;
          stored.allowedTimeFormats = JSON.parse(options.body).formats;
        }
        if (connectionLost) throw new TypeError('Failed to fetch');
        if (url === DEFAULTS) return reply(200, { ...stored });
        if (url === `${DEFAULTS}/clock`) {
          clockSaves += 1;
          const clock = JSON.parse(options.body);
          Object.assign(stored, clock);
          return reply(200, { clock });
        }
        return reply(200, prefillAnswer);
      }
    );
    await pane.settle();
    pane.formats().onChange(['utc']);
    await quietConsole(async () => {
      pane.save().onSave();
      await pane.settle();
    });
    assert.ok(pane.save().failure, 'the lost answer is told');
    assert.equal(clockSaves, 0, 'nothing shows yet that the list was stored');

    connectionLost = false;
    learn(pane);
    await pane.settle();
    assert.equal(stored.useUtcTimezone, true, 'the default clock is one of the allowed ones');
    assert.equal(clockSaves, 1);
    assert.equal(pane.save().dirty, false, 'the stored formats still show as unsaved');
    assert.ok(!pane.save().failure, 'the failure text stays');
    pane.unmount();
  });
}
