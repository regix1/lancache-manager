import assert from 'node:assert/strict';
import test from 'node:test';
import { holdFetch } from './component-hooks.mjs';
import { heldReads } from './loading-pieces-harness.mjs';
import { ACCOUNT, announceOwn, GUEST, mountWindow } from './refresh-rate-window.mjs';
import { answers, canPress, openUsers, pickOption, readBy, settingRow } from './tab-page.mjs';
import { browserTest, ordersOf, server, settle, translator } from './transpile-module.mjs';

/**
 * A user-role account follows the install-wide refresh rate until its session has a rate of its own.
 * The push that announces a new rate of the session says nothing about the install-wide one, so a
 * read of that rate that is out when the push lands still counts. Without it the page never learns
 * the default: on Users, "Use default" beside the rate stays a loading bar. A guest's window reads
 * the default rate of guests and their lock the same way, and starts locked, so a read lost to a
 * push or to the guest's own pick leaves the guest locked, or without the default rate.
 * The first test runs only with PLAYWRIGHT_PATH set, on the built app (run `npm run build` first).
 */

const t = translator('en');
const DEFAULT_RATE = '/api/system/refresh-rate';
const GUEST_DEFAULTS = '/api/system/default-guest-refresh-rate';
const READ = 'the default is read';
const PUSH = 'the server announces the change';
const PICK = 'the person picks a rate';
const SAVE = 'the save answers';

const shippedWindow = globalThis.window;
const shippedFetch = globalThis.fetch;
test.afterEach(() => {
  globalThis.window = shippedWindow;
  globalThis.fetch = shippedFetch;
});

/** The answers for a user-role account whose own session is on RELAXED and an install on SLOW. */
const accountAnswers = () => {
  const stub = readBy(answers(), {
    sessionType: 'user',
    accountId: 'account-user',
    isMainAdmin: false
  });
  const [own] = stub['/api/sessions'].sessions;
  Object.assign(own, { sessionType: 'user', accountId: 'account-user', username: 'uitest-user' });
  stub['/api/accounts'] = [];
  stub[DEFAULT_RATE] = { refreshRate: 'SLOW' };
  const row = `/api/user-preferences/session/${own.id}`;
  const store = (refreshRate) => {
    for (const path of ['/api/user-preferences', row])
      stub[path] = { ...stub[path], refreshRate, refreshRateLocked: false };
  };
  store('RELAXED');
  return { stub, store, sessionId: own.id };
};

browserTest(
  '"Use default" beside the refresh rate can be pressed once the install-wide rate is read',
  async (browser) => {
    const wrong = [];
    for (const order of ordersOf([READ, PUSH, SAVE])) {
      const { stub, store, sessionId } = accountAnswers();
      const saved = Promise.withResolvers();
      const rest = server(stub);
      const reads = heldReads(stub, [DEFAULT_RATE], async (route) => {
        const request = route.request();
        const { pathname } = new URL(request.url());
        if (request.method() !== 'PATCH' || pathname !== `/api/sessions/${sessionId}/refresh-rate`)
          return rest(route);
        store(request.postDataJSON().refreshRate);
        saved.resolve(route);
      });
      const { context, page, hub } = await openUsers(browser, {
        width: 1440,
        language: 'en',
        route: reads.route
      });
      try {
        const row = settingRow(page, t, 'user.panes.prefs.refreshRate');
        await pickOption(page, row.locator('.ed-trigger'), t('user.guest.refreshRates.LIVE'));
        await page.getByRole('button', { name: t('common.save'), exact: true }).click();
        const save = await saved.promise;
        const steps = {
          [READ]: () => reads.end('answered'),
          [PUSH]: () => hub.send('GuestRefreshRateUpdated', { sessionId, refreshRate: 'LIVE' }),
          [SAVE]: () => save.fulfill({ json: { success: true } })
        };
        for (const step of order) {
          await steps[step]();
          await page.evaluate(settle);
        }
        const useDefault = row.getByRole('button', { name: t('actions.useDefault'), exact: true });
        await useDefault.waitFor({ timeout: 3000 }).catch(() => null);
        if (!(await canPress(useDefault)))
          wrong.push(
            `${order.join(', then ')}: ${await row.locator('.skeleton-shimmer').count()} loading bar(s)`
          );
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(
      wrong,
      [],
      `every answer is in, and "Use default" still cannot be pressed:\n${wrong.join('\n')}`
    );
  }
);

/** The steps of the window's own pick of LIVE: the pick, and its save stored, announced and answered. */
const pickSteps = ({ client, own, defaults, auth }) => ({
  [PICK]: () => void client.value().setRefreshRate('LIVE'),
  [SAVE]: async () => {
    const [save] = client.saves;
    assert.ok(save, 'the pick was not sent');
    announceOwn(client, own, defaults, auth, 'LIVE', save);
    await client.answer(save, 200);
  }
});

/** The orders of `steps`, kept in their order, with the read's answer at every place between them. */
const readAmong = (steps) =>
  [...steps, null].map((_, at) => [...steps.slice(0, at), READ, ...steps.slice(at)]);

test("a rate pushed for the session, or the account's own pick, leaves a read of the install-wide rate standing", async (t) => {
  const wrong = [];
  // A push without a rate is what "Use default" sends.
  for (const { changes, pushed, shown } of [
    { changes: [PUSH], pushed: 'LIVE', shown: 'LIVE' },
    { changes: [PUSH], pushed: null, shown: 'SLOW' },
    { changes: [PICK, SAVE, PUSH], pushed: null, shown: 'SLOW' }
  ]) {
    for (const order of readAmong(changes)) {
      const own = { row: { refreshRate: 'RELAXED', refreshRateLocked: false } };
      const defaults = { systemRate: 'STANDARD', guestDefault: 'STANDARD' };
      const client = await mountWindow({ auth: ACCOUNT, own, server: defaults });
      const before = await client.settle();
      assert.equal(before.systemRate, 'STANDARD', 'the first read of the install-wide rate failed');
      // The connection was away while an administrator set SLOW, so the window reads the rate again.
      const requests = holdFetch(t, DEFAULT_RATE, globalThis.fetch);
      before.reload();
      await client.settle();
      assert.equal(requests.length, 1, 'the window did not read the install-wide rate again');
      const steps = {
        [READ]: () => requests[0].resolve(Response.json({ refreshRate: 'SLOW' })),
        [PUSH]: () => {
          own.row = { ...own.row, refreshRate: pushed };
          client.hub.deliver('GuestRefreshRateUpdated', {
            sessionId: ACCOUNT.sessionId,
            refreshRate: pushed
          });
        },
        ...pickSteps({ client, own, defaults, auth: ACCOUNT })
      };
      for (const step of order) {
        await steps[step]();
        await client.settle();
        // A read the window sends again is answered at once.
        for (const request of requests.slice(1))
          request.resolve(Response.json({ refreshRate: 'SLOW' }));
      }
      const after = await client.settle();
      const seen = { installWide: after.systemRate, shown: after.refreshRate };
      if (seen.installWide !== 'SLOW' || seen.shown !== shown)
        wrong.push(`session rate ${pushed}, ${order.join(', then ')}: ${JSON.stringify(seen)}`);
      t.mock.restoreAll();
    }
  }
  assert.deepEqual(
    wrong,
    [],
    `the server holds SLOW for the installation, and the window kept STANDARD:\n${wrong.join('\n')}`
  );
});

test("a push or the guest's own pick during the first read of the guest defaults loses neither the default rate nor the lock", async (t) => {
  const wrong = [];
  // What an administrator changes, or that the guest picks a rate itself, which its own unlocked row
  // allows; what the server held before; and the rate the guest then has.
  for (const { event, change, held, shown } of [
    { event: PICK, held: { locked: false, refreshRate: 'SLOW' }, shown: 'LIVE' },
    {
      event: 'GuestRefreshRateUpdated',
      change: { sessionId: GUEST.sessionId, refreshRate: 'LIVE' },
      held: { locked: false, refreshRate: 'SLOW' },
      shown: 'LIVE'
    },
    {
      event: 'DefaultGuestRefreshRateChanged',
      change: { refreshRate: 'RELAXED' },
      held: { locked: false, refreshRate: 'SLOW' },
      shown: 'RELAXED'
    },
    {
      event: 'GuestRefreshRateLockChanged',
      change: { locked: false },
      held: { locked: true, refreshRate: 'SLOW' },
      shown: 'SLOW'
    }
  ]) {
    for (const order of readAmong(event === PICK ? [PICK, SAVE] : [PUSH])) {
      const own = {
        row: { refreshRate: null, refreshRateLocked: event === PICK ? false : null }
      };
      const defaults = { systemRate: 'STANDARD', guestDefault: 'STANDARD' };
      const client = await mountWindow({ auth: GUEST, own, server: defaults });
      const requests = holdFetch(t, GUEST_DEFAULTS, globalThis.fetch);
      await client.settle();
      assert.equal(requests.length, 1, 'the guest did not read the guest defaults');
      let current = held;
      const steps = {
        // The server wrote this answer before the change, also when it arrives after the push.
        [READ]: () => requests[0].resolve(Response.json(held)),
        [PUSH]: () => {
          if ('sessionId' in change) own.row = { ...own.row, refreshRate: change.refreshRate };
          else current = { ...current, ...change };
          client.hub.deliver(event, change);
        },
        ...pickSteps({ client, own, defaults, auth: GUEST })
      };
      /** Draws the window; a read it sent again is answered with what the server holds now. */
      const drawn = async () => {
        await client.settle();
        for (const request of requests.slice(1)) request.resolve(Response.json(current));
        const { isControlledByAdmin, refreshRate } = await client.settle();
        return { locked: isControlledByAdmin, shown: refreshRate };
      };
      const check = (seen, expected, when) => {
        if (seen.locked || seen.shown !== expected)
          wrong.push(`${event}, ${order.join(', then ')}${when}: ${JSON.stringify(seen)}`);
      };
      for (const step of order) {
        await steps[step]();
        await drawn();
      }
      check(await drawn(), shown, '');
      // The administrator takes the session's own rate and lock away, so the defaults apply.
      own.row = { refreshRate: null, refreshRateLocked: null };
      client.hub.deliver('GuestRefreshRateUpdated', {
        sessionId: GUEST.sessionId,
        refreshRate: null
      });
      check(await drawn(), current.refreshRate, ', then back to the defaults');
      t.mock.restoreAll();
    }
  }
  assert.deepEqual(
    wrong,
    [],
    `the server lets guests change their rate, and the guest's window differs:\n${wrong.join('\n')}`
  );
});
