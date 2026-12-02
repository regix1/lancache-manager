import assert from 'node:assert/strict';
import test from 'node:test';
import { ACCOUNT, ADMIN, GUEST, RATES, announceOwn, mountWindow } from './refresh-rate-window.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Once a window's own save has answered, the window draws and polls at the rate the server holds
 * for it, whatever else the server announced while that save was out and in whatever order the
 * answer and the announcements arrive. The server sends a save's announcement before it answers the
 * save, but the two travel on different connections, so either can land first.
 *
 * Two quick picks: the newest pick is what the server holds once it saved, so the window never
 * draws the older pick, also when the older pick's announcement lands while a save is out. An
 * admin's change while a guest or user-role window saves its own pick: the
 * window's own rate wins over the guest default and the install-wide rate, so the window never
 * draws the admin's change once its own pick saved.
 */

const shippedFetch = globalThis.fetch;
const shippedWindow = globalThis.window;
test.afterEach(() => {
  globalThis.fetch = shippedFetch;
  globalThis.window = shippedWindow;
});

/** What an admin changes while the window's own LIVE save is out, and what the server sends. */
const ADMIN_CHANGES = [
  {
    change: 'the admin sets the guest default to SLOW',
    auth: GUEST,
    send: (client, server) => {
      server.guestDefault = 'SLOW';
      client.hub.deliver('DefaultGuestRefreshRateChanged', { refreshRate: 'SLOW' });
    }
  },
  {
    change: 'the admin unlocks the guest rate',
    auth: GUEST,
    send: (client) => client.hub.deliver('GuestRefreshRateLockChanged', { locked: false })
  },
  {
    change: 'the admin sets the install-wide rate to SLOW',
    auth: ACCOUNT,
    send: (client, server) => {
      server.systemRate = 'SLOW';
      client.hub.deliver('SystemRefreshRateChanged', { refreshRate: 'SLOW' });
    }
  }
];

test("a window's own save answer never draws a rate the server does not hold for it", async () => {
  const wrong = [];
  let runs = 0;

  const quickPicks = ordersOf([
    'LIVE saves',
    'LIVE is announced',
    'SLOW saves',
    'SLOW is announced'
  ]).filter(
    // One socket carries both announcements in the server's order, and the older pick's
    // announcement lands while a save is still out (once both answered, it reads as any window's
    // newer pick).
    (order) =>
      order.indexOf('LIVE is announced') < order.indexOf('SLOW is announced') &&
      order.indexOf('LIVE is announced') <
        Math.max(order.indexOf('LIVE saves'), order.indexOf('SLOW saves'))
  );
  for (const [role, auth] of [
    ['an admin', ADMIN],
    ['a guest', GUEST],
    ['a user-role account', ACCOUNT]
  ]) {
    for (const order of quickPicks) {
      const own = {
        row: auth === ADMIN ? null : { refreshRate: 'RELAXED', refreshRateLocked: false }
      };
      const server = { systemRate: 'STANDARD', guestDefault: 'STANDARD' };
      const client = await mountWindow({ auth, own, server });
      await client.settle();
      void client.value().setRefreshRate('LIVE');
      void client.value().setRefreshRate('SLOW');
      const pending = {};
      [pending.LIVE, pending.SLOW] = client.saves.splice(0);
      for (const step of order) {
        const [rate, outcome] = step.split(' ');
        if (outcome === 'saves') await client.answer(pending[rate], 200);
        else announceOwn(client, own, server, auth, rate, pending[rate]);
        const drawn = await client.shown();
        if (drawn.shown !== 'SLOW' || drawn.pollEveryMs !== RATES.SLOW)
          wrong.push(
            `${role}, two quick picks LIVE then SLOW, after "${step}" in ${order.join(', ')}: ` +
              `shows ${drawn.shown}, polls every ${drawn.pollEveryMs} ms`
          );
      }
      runs += 1;
    }
  }

  const ownSave = ordersOf([
    "the admin's change is announced",
    'the LIVE save answers',
    'the LIVE save is announced'
  ]);
  for (const { change, auth, send } of ADMIN_CHANGES) {
    for (const order of ownSave) {
      const own = { row: { refreshRate: null, refreshRateLocked: false } };
      const server = { systemRate: 'RELAXED', guestDefault: 'ULTRA' };
      const client = await mountWindow({ auth, own, server });
      await client.settle();
      void client.value().setRefreshRate('LIVE');
      const [save] = client.saves.splice(0);
      for (const step of order) {
        if (step === 'the LIVE save answers') await client.answer(save, 200);
        else if (step === 'the LIVE save is announced')
          announceOwn(client, own, server, auth, 'LIVE', save);
        else send(client, server);
        const drawn = await client.shown();
        if (drawn.shown !== 'LIVE' || drawn.pollEveryMs !== RATES.LIVE)
          wrong.push(
            `${change} while the window's own LIVE save is out, after "${step}" in ` +
              `${order.join(', ')}: shows ${drawn.shown}, polls every ${drawn.pollEveryMs} ms`
          );
      }
      runs += 1;
    }
  }

  assert.ok(runs > 0, 'no order of the steps was run');
  assert.deepEqual(
    wrong,
    [],
    'after its own save answered, the window drew and polled at a rate the server does not hold for it:\n' +
      wrong.join('\n')
  );
});
