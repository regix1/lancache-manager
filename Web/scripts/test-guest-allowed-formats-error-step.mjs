// Saving the guests' allowed clock formats is two requests when the current default clock is left out
// of the new list: the list first, then the default moved to the first allowed clock. When only the
// second fails, the server has kept the list, so the page must not say the list failed: its error
// names the default clock it could not move, and the page shows the list the server saved. When the
// first request gets no answer, the list may be stored all the same, so the page reads the stored
// defaults and moves the default clock when they hold the new list. The handler and the clock save
// that ship in GuestConfiguration.tsx run here with the network faked.
import assert from 'node:assert/strict';
import test from 'node:test';
import { clockFromTimeSetting, timeSettingFromClock } from '../src/utils/pendingPreferences.ts';
import { sameStoredValue } from '../src/components/features/user/preferenceDraftUtils.ts';
import { isUnansweredError } from './failure-attempt.mjs';
import { bindLifted, liftConstArrow, translator } from './transpile-module.mjs';

const componentPath = 'src/components/features/user/GuestConfiguration.tsx';
const translate = translator('en');
const listPath = '/api/system/default-guest-preferences/allowed-time-formats';
const defaultsPath = '/api/system/default-guest-preferences';
const clockPath = '/api/system/default-guest-preferences/clock';
const ListFails = 'the allowed formats request fails';
const ClockFails = 'the list is saved and moving the default clock fails';
const ListUnanswered = 'the allowed formats request gets no answer';
const NothingFails = 'the list is saved and the default clock is still allowed';
// The new list leaves out the 12-hour local default whenever the default has to move.
const formats = ['server-24h'];

const saveAllowedFormats = async (outcome, { lost, stored } = {}) => {
  const requests = [];
  const applied = [];
  const answers = {
    [listPath]: () => {
      if (outcome === ListUnanswered) throw lost;
      return outcome === ListFails ? { ok: false, status: 500 } : { ok: true };
    },
    [clockPath]: (body) =>
      outcome === ClockFails
        ? { ok: false, status: 500 }
        : { ok: true, json: async () => ({ clock: JSON.parse(body) }) }
  };
  const shared = {
    defaultPrefsPushesRef: { current: new Map() },
    defaultPrefsRequestRef: { current: 0 },
    fetch: async (path, options) => {
      requests.push(path);
      return { status: 200, ...answers[path](options.body) };
    },
    ApiService: {
      getJsonFetchOptions: (body, options) => ({ ...options, body: JSON.stringify(body) })
    },
    SAVE_TIMEOUT_MS: 30000,
    assertOk: async (response) => {
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
      return response;
    },
    applyDefaultPrefsReply: (reply) => applied.push(reply)
  };
  const updateDefaultTimeFormat = bindLifted(
    liftConstArrow(componentPath, 'updateDefaultTimeFormat'),
    { ...shared, clockFromTimeSetting }
  );
  const handleAllowedFormatsChange = bindLifted(
    liftConstArrow(componentPath, 'handleAllowedFormatsChange'),
    {
      ...shared,
      attempt: bindLifted(liftConstArrow(componentPath, 'attempt'), {}),
      getCurrentDefaultFormat: () => (outcome === NothingFails ? 'server-24h' : 'local-12h'),
      updateDefaultTimeFormat,
      unansweredFormatsRef: { current: null },
      isUnansweredError,
      loadDefaultGuestPreferences: async () => {
        requests.push(defaultsPath);
        return stored;
      },
      sameStoredValue,
      timeSettingFromClock,
      t: translate
    }
  );

  // The failure Save shows above its button, or null when both steps were stored.
  const failure = await handleAllowedFormatsChange(formats);
  const listReplies = applied.filter((reply) => 'allowedTimeFormats' in reply);
  return { requests, failure, listReplies };
};

const listError = translate('user.guest.errors.updateAllowedTimeFormats');
const clockError = translate('user.guest.errors.updateDefaultTimeFormat');

test(`when ${ListFails}, the page says the allowed formats failed`, async () => {
  const { requests, failure, listReplies } = await saveAllowedFormats(ListFails);
  assert.deepEqual(requests, [listPath]);
  assert.equal(failure?.title, listError);
  assert.deepEqual(listReplies, [], 'a list the server refused must not show as saved');
});

test(`when ${ClockFails}, the error names the default clock and the page shows the saved list`, async () => {
  const { requests, failure, listReplies } = await saveAllowedFormats(ClockFails);
  assert.deepEqual(requests, [listPath, clockPath]);
  assert.ok(
    failure?.title === clockError && /default/i.test(failure.title),
    `the page said "${failure?.title}" though the server saved the allowed formats; the error must name the default clock it could not move`
  );
  assert.match(String(failure.reason), /HTTP 500/);
  assert.deepEqual(
    listReplies,
    [{ allowedTimeFormats: ['server-24h'] }],
    'the server saved the allowed formats, but the page did not take the saved list'
  );
});

test(`when ${NothingFails}, nothing is moved and no error is shown`, async () => {
  const { requests, failure, listReplies } = await saveAllowedFormats(NothingFails);
  assert.deepEqual(requests, [listPath]);
  assert.equal(failure, null);
  assert.deepEqual(listReplies, [{ allowedTimeFormats: ['server-24h'] }]);
});

/** The two ways an answer is lost: its time ran out, or the connection dropped. */
const LOST = {
  'its time ran out': new DOMException('The operation timed out.', 'TimeoutError'),
  'the connection dropped': new TypeError('Failed to fetch')
};
const storedDefaults = (allowedTimeFormats, clock) => ({
  allowedTimeFormats,
  ...clockFromTimeSetting(clock)
});

for (const [how, lost] of Object.entries(LOST)) {
  test(`when ${ListUnanswered} (${how}) but the list was stored, the default moves to an allowed clock`, async () => {
    const { requests, failure } = await saveAllowedFormats(ListUnanswered, {
      lost,
      stored: storedDefaults(formats, 'local-12h')
    });
    assert.deepEqual(requests, [listPath, defaultsPath, clockPath]);
    assert.equal(failure, null);
  });

  test(`when ${ListUnanswered} (${how}) and the stored default is allowed already, nothing is moved`, async () => {
    const { requests, failure } = await saveAllowedFormats(ListUnanswered, {
      lost,
      stored: storedDefaults(formats, 'server-24h')
    });
    assert.deepEqual(requests, [listPath, defaultsPath]);
    assert.equal(failure, null);
  });

  test(`when ${ListUnanswered} (${how}) and the list was not stored or cannot be read, the page says the allowed formats failed`, async () => {
    for (const stored of [storedDefaults(['local-12h'], 'local-12h'), null]) {
      const { requests, failure } = await saveAllowedFormats(ListUnanswered, { lost, stored });
      assert.deepEqual(requests, [listPath, defaultsPath]);
      assert.equal(failure?.title, listError);
    }
  });
}
