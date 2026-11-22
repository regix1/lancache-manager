import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { eventHub, heldPage, hookStore, quietConsole } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { failReset, signalRTypes } from './reset-readers.mjs';
import { compileTree, make } from './transpile-module.mjs';

/**
 * A database reset that names `UserPreferences` and then reports failed may have deleted the rows
 * (the commit's reply was lost) or not (it failed before the commit), so the session preferences
 * provider reads them again. While that read runs, and after it fails, the preferences already on
 * screen stay: the clock menu does not jump to the defaults and back, a failed read does not leave
 * it empty, and an open Users pane for another session keeps its clock.
 *
 * The shipped provider runs on a hook store with its pure helpers compiled as they ship. Its
 * preference reads are held until the test answers them, in each case the reset can leave behind.
 */

const SESSION_PREFERENCES = 'src/contexts/SessionPreferencesContext.tsx';
const OWN = 'session-own';
const OTHER = 'session-other';

const real = async (file) => import(await compileTree(file));
const pending = await real('../src/utils/pendingPreferences.ts');
const guestGate = await real('../src/utils/guestDefaultPreferenceGate.ts');
const preferenceTypes = await real('../src/types/userPreferences.ts');

/** A session's saved preferences with its clock picked: UTC, 12-hour. */
const saved = (allowedTimeFormats) => ({
  selectedTheme: 'dark-default',
  sharpCorners: false,
  disableFocusOutlines: true,
  disableTooltips: false,
  picsAlwaysVisible: false,
  disableStickyNotifications: false,
  showDatasourceLabels: true,
  useLocalTimezone: false,
  useUtcTimezone: true,
  use24HourFormat: false,
  refreshRate: null,
  refreshRateLocked: null,
  allowedTimeFormats
});
const OWN_SAVED = saved(['server-24h', 'utc']);
const OTHER_SAVED = saved(['utc']);
/** What the server holds once the reset's delete committed: no row, so the defaults. */
const AFTER_COMMIT = {};

/** The clock a reader shows for `prefs`, or null when the provider holds none for the session. */
const clockOf = (prefs) =>
  prefs === null || prefs === undefined
    ? null
    : {
        useUtcTimezone: prefs.useUtcTimezone,
        use24HourFormat: prefs.use24HourFormat,
        allowedTimeFormats: prefs.allowedTimeFormats
      };

const answer = (body) => ({
  ok: true,
  status: 200,
  json: async () => body,
  text: async () => JSON.stringify(body)
});

/** The provider for the signed-in admin of `OWN`, with every preference read held. */
const mountSessionPreferences = () => {
  const { hooks, draw, unmount } = hookStore();
  const socket = eventHub();
  let page;
  const SessionPreferences = make(
    SESSION_PREFERENCES,
    'SessionPreferencesProvider',
    withStubs(SESSION_PREFERENCES, {
      ...signalRTypes,
      ...pending,
      ...guestGate,
      ...preferenceTypes,
      React: { ...React, ...hooks },
      ...hooks,
      useSignalR: () => socket,
      useAuth: () => ({ isAdmin: true, hasSession: true, sessionId: OWN, isLoading: false }),
      useReconnectRefetch: () => undefined,
      ApiService: { getFetchOptions: () => ({}) },
      assertOk: async (response) => response,
      getErrorMessage: (error) => error.message,
      getCachedDefaultGuestPreferences: () => ({}),
      APP_EVENTS: { PREFERENCE_CHANGED: 'preference-changed' },
      SessionPreferencesContext: { Provider: 'Provider' }
    })
  );
  const shown = () => draw(() => SessionPreferences({ children: null })).props.value;
  page = heldPage(shown, unmount);
  const shipped = globalThis.fetch;
  globalThis.fetch = (url) => page.held('fetch')(String(url));
  return {
    ...page,
    socket,
    shown,
    unmount: () => {
      unmount();
      globalThis.fetch = shipped;
    }
  };
};

/** The saved preferences the server answers for a read of `url`. */
const savedFor = (url) => (url.endsWith(encodeURIComponent(OTHER)) ? OTHER_SAVED : OWN_SAVED);

const CASES = [
  { name: 'the reset failed before its commit, and the read answers', reread: 'unchanged' },
  { name: 'the reset failed after its commit, and the read answers', reread: 'reset' },
  { name: 'the read fails', reread: 'fails' }
];

test('a failed preferences reset keeps the shown clocks until its read answers', async () => {
  const wrong = [];
  await quietConsole(async () => {
    for (const { name, reread } of CASES) {
      const page = mountSessionPreferences();
      try {
        page.drawOnce();
        await page.settle();
        void page.shown().loadSessionPreferences(OTHER);
        await page.settle();
        for (const read of page.reads.splice(0)) read.resolve(answer(savedFor(read.args[0])));
        await page.settle();
        const clocks = () => ({
          own: clockOf(page.shown().currentPreferences),
          other: clockOf(page.shown().getSessionPreferences(OTHER))
        });
        assert.deepEqual(
          clocks(),
          { own: clockOf(OWN_SAVED), other: clockOf(OTHER_SAVED) },
          `${name}: the first load shows both sessions' clocks`
        );

        failReset(page.socket, ['UserPreferences']);
        await page.settle();
        const during = clocks();
        if (
          during.own === null ||
          JSON.stringify(during.own) !== JSON.stringify(clockOf(OWN_SAVED))
        )
          wrong.push(
            `${name}: while the read runs the own clock reads ${JSON.stringify(during.own)} ` +
              `instead of ${JSON.stringify(clockOf(OWN_SAVED))}`
          );
        if (during.other === null)
          wrong.push(`${name}: while the read runs the other session's pane has no clock`);

        for (let round = 0; round < 4 && page.reads.length > 0; round += 1) {
          for (const read of page.reads.splice(0)) {
            if (reread === 'fails') read.reject(new Error('Failed to fetch'));
            else read.resolve(answer(reread === 'reset' ? AFTER_COMMIT : savedFor(read.args[0])));
          }
          await page.settle();
        }
        const after = clocks();
        if (reread === 'fails' && JSON.stringify(after.own) !== JSON.stringify(clockOf(OWN_SAVED)))
          wrong.push(
            `${name}: after the failed read the own clock reads ${JSON.stringify(after.own)} ` +
              `instead of keeping ${JSON.stringify(clockOf(OWN_SAVED))}`
          );
        if (reread !== 'fails' && after.own === null)
          wrong.push(`${name}: after the read answered the own clock is empty`);
        if (after.other === null)
          wrong.push(`${name}: after the read the other session's pane has no clock`);
      } finally {
        page.unmount();
      }
    }
  });
  assert.deepEqual(wrong, [], 'a failed preferences reset leaves the shown clocks in place');
});
