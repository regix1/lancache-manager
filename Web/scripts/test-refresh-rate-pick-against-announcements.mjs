import assert from 'node:assert/strict';
import test from 'node:test';
import {
  ACCOUNT,
  ADMIN,
  GUEST,
  RATES,
  announceOwn,
  mountWindow,
  sentWith
} from './refresh-rate-window.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Which server rate a window ends on when its own picks and other writers' announcements cross. A
 * push names the save that caused it by the id the window sent with that save, so the window tells
 * its own push from another writer's change by that id, never by the rate. Another writer's change
 * outranks this window's newest pick only when it was sent after that pick; a fallback rate and a
 * read answer never outrank a pick.
 */

const shippedFetch = globalThis.fetch;
const shippedWindow = globalThis.window;
test.afterEach(() => {
  globalThis.fetch = shippedFetch;
  globalThis.window = shippedWindow;
});

const STANDARD_SERVER = { systemRate: 'STANDARD', guestDefault: 'STANDARD' };

test("another admin's change sent before this window's newest pick never outranks that pick", async () => {
  const wrong = [];
  for (const ownPushFirst of [false, true]) {
    const server = { ...STANDARD_SERVER };
    const client = await mountWindow({ auth: ADMIN, own: { row: null }, server });
    await client.settle();
    void client.value().setRefreshRate('LIVE');
    const [live] = client.saves.splice(0);
    if (!ownPushFirst) {
      // Another admin window saves RELAXED before this window's second pick goes out.
      client.hub.deliver('SystemRefreshRateChanged', { refreshRate: 'RELAXED', saveId: null });
    }
    void client.value().setRefreshRate('SLOW');
    if (ownPushFirst) {
      // RELAXED, then this window's own LIVE push: the server wrote RELAXED before LIVE, so before SLOW.
      client.hub.deliver('SystemRefreshRateChanged', { refreshRate: 'RELAXED', saveId: null });
      client.hub.deliver('SystemRefreshRateChanged', {
        refreshRate: 'LIVE',
        ...sentWith(live)
      });
    }
    await client.answer(live, 200);
    const [slow] = client.saves.splice(0);
    await client.answer(slow, 200);
    const ended = await client.settle();
    if (ended.refreshRate !== 'SLOW' || ended.systemRate !== 'SLOW')
      wrong.push(
        `${ownPushFirst ? "RELAXED, then this window's LIVE push" : 'RELAXED before SLOW was picked'}: ` +
          `shows ${ended.refreshRate}, install-wide ${ended.systemRate}`
      );
  }
  assert.deepEqual(
    wrong,
    [],
    `the server holds SLOW, yet the window ended elsewhere: ${wrong.join('; ')}`
  );
});

test("another writer's change to the rate of an older pick already saved is not read as that pick's push", async () => {
  const server = { ...STANDARD_SERVER };
  const client = await mountWindow({ auth: ADMIN, own: { row: null }, server });
  await client.settle();
  void client.value().setRefreshRate('LIVE');
  void client.value().setRefreshRate('SLOW');
  const [live] = client.saves.splice(0);
  await client.answer(live, 200);
  const [slow] = client.saves.splice(0);
  // SLOW is written and announced; then another admin window saves LIVE.
  client.hub.deliver('SystemRefreshRateChanged', { refreshRate: 'SLOW', ...sentWith(slow) });
  client.hub.deliver('SystemRefreshRateChanged', {
    refreshRate: 'LIVE',
    saveId: 'another-window-1'
  });
  await client.answer(slow, 200);

  assert.deepEqual(
    await client.shown(),
    { shown: 'LIVE', pollEveryMs: RATES.LIVE },
    "another admin saved LIVE after this window's SLOW, yet the window kept SLOW"
  );
});

test('a fallback that moves while a save fails is what the window goes back to', async () => {
  const wrong = [];
  for (const [role, auth, move] of [
    ['a guest on the guest default', GUEST, 'DefaultGuestRefreshRateChanged'],
    ['a user-role account on the install-wide rate', ACCOUNT, 'SystemRefreshRateChanged']
  ]) {
    const own = { row: { refreshRate: null, refreshRateLocked: false } };
    const client = await mountWindow({ auth, own, server: { ...STANDARD_SERVER } });
    await client.settle();
    void client.value().setRefreshRate('LIVE');
    const [save] = client.saves.splice(0);
    client.hub.deliver(move, { refreshRate: 'SLOW', saveId: null });
    await client.settle();
    await client.answer(save, 500);
    const ended = await client.shown();
    if (ended.shown !== 'SLOW' || ended.pollEveryMs !== RATES.SLOW)
      wrong.push(`${role}: shows ${ended.shown}`);
  }
  assert.deepEqual(
    wrong,
    [],
    `the save failed, so the session has no rate of its own and follows SLOW: ${wrong.join('; ')}`
  );
});

test("an admin's read during its own save, in any order with the save's push and answer, ends on the pick", async () => {
  const wrong = [];
  for (const order of ordersOf(['read', 'push', 'answer'])) {
    const server = { ...STANDARD_SERVER };
    const own = { row: null };
    const client = await mountWindow({ auth: ADMIN, own, server });
    await client.settle();
    void client.value().setRefreshRate('LIVE');
    const [save] = client.saves.splice(0);
    for (const step of order) {
      if (step === 'read') {
        // A reconnect read; it answers STANDARD until the server wrote LIVE.
        client.value().reload();
      } else if (step === 'push') {
        announceOwn(client, own, server, ADMIN, 'LIVE', save);
      } else {
        server.systemRate = 'LIVE';
        await client.answer(save, 200);
      }
      await client.settle();
    }
    const ended = await client.shown();
    if (ended.shown !== 'LIVE') wrong.push(`${order.join(', ')}: shows ${ended.shown}`);
  }
  assert.deepEqual(
    wrong,
    [],
    `the server holds LIVE, yet the window ended elsewhere: ${wrong.join('; ')}`
  );
});

test('a user-role window whose install-wide read answers during its own save ends on the pick', async () => {
  const own = { row: { refreshRate: null, refreshRateLocked: false } };
  const server = { ...STANDARD_SERVER };
  const client = await mountWindow({ auth: ACCOUNT, own, server });
  await client.settle();
  void client.value().setRefreshRate('LIVE');
  const [save] = client.saves.splice(0);
  // Another admin moved the install-wide rate; this window's reconnect read answers it.
  server.systemRate = 'SLOW';
  client.value().reload();
  await client.settle();
  await client.answer(save, 200);

  assert.deepEqual(
    await client.shown(),
    { shown: 'LIVE', pollEveryMs: RATES.LIVE },
    "the session's own LIVE saved, yet the window drew the install-wide rate its read answered"
  );
});
