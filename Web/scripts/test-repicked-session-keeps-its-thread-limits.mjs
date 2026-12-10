import assert from 'node:assert/strict';
import test from 'node:test';
import { mountSessionPreferences } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import {
  DEFAULT_PREFERENCES,
  PREFILL_SERVICES,
  mountSessionPreferencesPane
} from './session-preferences-pane.mjs';

/**
 * Users > a guest session: the pane draws first from the preferences the app already read for that
 * session, then from its own read. A session whose Steam prefill is limited to 8 threads shows 8 and
 * its Use default button while the pane's own read is out, and still does when that read fails, so
 * an admin re-picking the session never sees the limit drawn as the default.
 *
 * The shipped preferences provider reads the session's row over a fake fetch; the shipped pane is
 * then drawn from what the provider holds, with its own read held or failed by the test.
 */

const ADMIN_SESSION_ID = 'admin-1';
const SESSION = {
  id: 'guest-1',
  sessionType: 'guest',
  isCurrentSession: false,
  ...Object.fromEntries(PREFILL_SERVICES.map((service) => [service.sessionEnabledField, true]))
};
const STEAM_LIMIT = 8;
const STEAM = PREFILL_SERVICES.find(
  (service) => service.preferenceThreadField === 'steamMaxThreadCount'
);
const ROW = { ...DEFAULT_PREFERENCES, steamMaxThreadCount: STEAM_LIMIT };

/** What the shipped preferences context holds for the session once it has read the session's row. */
const storedCopy = async () => {
  const preferences = await mountSessionPreferences(ADMIN_SESSION_ID);
  try {
    preferences.drawOnce();
    await preferences.settle();
    void preferences.shown().loadSessionPreferences(SESSION.id);
    await preferences.settle();
    for (const read of preferences.reads.splice(0))
      read.resolve(
        Response.json(read.args[0].endsWith(`/${SESSION.id}`) ? ROW : DEFAULT_PREFERENCES)
      );
    await preferences.settle();
    return preferences.shown().getSessionPreferences(SESSION.id);
  } finally {
    preferences.unmount();
  }
};

/** The Steam thread limit the shipped pane draws from `cached`, with its own read answered by `ownRead`. */
const steamLimitDrawn = async (cached, ownRead) => {
  const pane = await mountSessionPreferencesPane({
    session: SESSION,
    viewer: 'admin',
    cached,
    api: {
      getFetchOptions: () => ({}),
      getSessionPreferences: ownRead,
      updateSessionPreference: () => new Promise(() => undefined),
      setSessionRefreshRate: () => new Promise(() => undefined)
    },
    t: (key, options) => (options?.service === undefined ? key : `${key}:${options.service}`)
  });
  await pane.settle();
  const dropdown = elementsIn(pane.view()).filter(
    (element) =>
      element.type === pane.EnhancedDropdown &&
      element.props.triggerAriaLabel === `user.panes.prefs.threadsFor:${STEAM.displayName}`
  )[0];
  assert.ok(dropdown, 'the pane draws no Steam thread limit');
  return dropdown.props.value;
};

test("a re-picked session drawn from the app's copy shows its own thread limit until and after its read", async () => {
  const shippedFetch = globalThis.fetch;
  try {
    const cached = await storedCopy();
    assert.ok(cached, 'the provider holds nothing for the session it read');
    const wrong = [];
    const reads = [
      { name: 'after its own read answered', read: () => Promise.resolve({ ...ROW }) },
      { name: 'while its own read is out', read: () => new Promise(() => undefined) },
      {
        name: 'after its own read failed',
        read: () => Promise.reject(new Error('The read failed'))
      }
    ];
    for (const { name, read } of reads) {
      const threads = await steamLimitDrawn(cached, read);
      if (threads !== String(STEAM_LIMIT))
        wrong.push(`${name} the Steam limit read "${threads}", not "${STEAM_LIMIT}"`);
    }
    assert.deepEqual(wrong, [], wrong.join('; '));
  } finally {
    globalThis.fetch = shippedFetch;
  }
});
