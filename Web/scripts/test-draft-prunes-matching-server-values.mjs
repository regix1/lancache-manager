import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { eventHub, hookStore, turn } from './component-hooks.mjs';
import { elementsIn, inert } from './component-tree.mjs';
import { guestPane, guestProps } from './guest-pane.mjs';
import {
  DEFAULT_PREFERENCES,
  PREFILL_SERVICES,
  mountSessionPreferencesPane
} from './session-preferences-pane.mjs';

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
