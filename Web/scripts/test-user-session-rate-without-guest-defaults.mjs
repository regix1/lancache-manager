import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn, saveBar } from './component-tree.mjs';
import {
  DEFAULT_PREFERENCES,
  guestSession,
  mountSessionPreferencesPane,
  rowFor
} from './session-preferences-pane.mjs';

/**
 * A user-role session's refresh rate compares with the install-wide system rate, not the guest
 * defaults, so the row must stay visible when guest defaults failed to load. A guest session's
 * refresh rate row and both sessions' theme rows still wait for guest defaults, and a locked rate
 * stays hidden from its own user-role viewer.
 */

const RATE_LABEL = 'user.panes.prefs.refreshRate';
const THEME_LABEL = 'activeSessions.labels.theme';

test('with guest defaults unread, the refresh rate row is drawn for a user-role session and can save', async () => {
  const savedRates = [];
  const userSession = { id: 'user-1', sessionType: 'user', isCurrentSession: false };
  const pane = await mountSessionPreferencesPane({
    session: userSession,
    viewer: 'admin',
    guestDefaultsLoaded: false,
    systemRate: 'RELAXED',
    api: {
      getSessionPreferences: async () => ({ ...DEFAULT_PREFERENCES }),
      setSessionRefreshRate: async (id, rate) => {
        savedRates.push({ id, rate });
      },
      updateSessionPreference: async () => undefined,
      toggleGuestPrefillService: async () => undefined
    }
  });
  await pane.settle();
  const tree = pane.view();
  const rateRow = rowFor(pane.PaneSettingRow, tree, RATE_LABEL);
  assert.ok(rateRow, 'the refresh rate row must render for a user-role session');
  assert.equal(
    rowFor(pane.PaneSettingRow, tree, THEME_LABEL),
    undefined,
    'the theme row still waits for guest defaults'
  );

  const dropdown = elementsIn(rateRow).find((element) => element.type === pane.EnhancedDropdown);
  assert.equal(dropdown?.props.value, 'RELAXED', 'uses the install-wide system rate');
  dropdown.props.onChange('ULTRA');
  await pane.settle();
  assert.equal(saveBar(pane.SaveBar, pane.view())?.dirty, true, 'changing the rate lights up Save');
  await saveBar(pane.SaveBar, pane.view()).onSave();
  await pane.settle();
  assert.deepEqual(savedRates, [{ id: 'user-1', rate: 'ULTRA' }]);
  pane.unmount();
});

test('with guest defaults unread, a locked user-role rate stays hidden from its user', async () => {
  const userSession = { id: 'user-2', sessionType: 'user', isCurrentSession: true };
  const pane = await mountSessionPreferencesPane({
    session: userSession,
    viewer: 'user',
    guestDefaultsLoaded: false,
    api: {
      getSessionPreferences: async () => ({ ...DEFAULT_PREFERENCES, refreshRateLocked: true }),
      setSessionRefreshRate: async () => undefined,
      updateSessionPreference: async () => undefined,
      toggleGuestPrefillService: async () => undefined
    }
  });
  await pane.settle();
  assert.equal(
    rowFor(pane.PaneSettingRow, pane.view(), RATE_LABEL),
    undefined,
    'a locked rate stays hidden from its own user'
  );
  pane.unmount();
});

test('with guest defaults unread, the refresh rate row stays hidden for a guest session', async () => {
  const pane = await mountSessionPreferencesPane({
    session: guestSession(),
    viewer: 'admin',
    guestDefaultsLoaded: false,
    api: {
      getSessionPreferences: async () => ({ ...DEFAULT_PREFERENCES }),
      setSessionRefreshRate: async () => undefined,
      updateSessionPreference: async () => undefined,
      toggleGuestPrefillService: async () => undefined
    }
  });
  await pane.settle();
  const tree = pane.view();
  assert.equal(
    rowFor(pane.PaneSettingRow, tree, RATE_LABEL),
    undefined,
    'a guest session compares against defaultGuestRefreshRate and waits for guest defaults'
  );
  assert.equal(
    rowFor(pane.PaneSettingRow, tree, THEME_LABEL),
    undefined,
    'the theme row waits for guest defaults'
  );
  pane.unmount();
});
