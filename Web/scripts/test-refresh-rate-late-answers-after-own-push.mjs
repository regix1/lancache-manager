import assert from 'node:assert/strict';
import test from 'node:test';
import { ADMIN, GUEST, RATES, announceOwn, mountWindow } from './refresh-rate-window.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Answers that reach a window after the push its own save caused. A reconnect read the server answered
 * before the save was stored carries the older rate, and an older pick's push can arrive after a newer
 * pick went out; neither is newer than the pick the server now holds, so the window stays on that pick.
 */

const shippedFetch = globalThis.fetch;
const shippedWindow = globalThis.window;
test.afterEach(() => {
  globalThis.fetch = shippedFetch;
  globalThis.window = shippedWindow;
});

const STANDARD_SERVER = { systemRate: 'STANDARD', guestDefault: 'STANDARD' };

test("an admin's reconnect read answered before its save was stored never outranks that save", async () => {
  const wrong = [];
  for (const order of ordersOf(['push', 'answer', 'read answer'])) {
    const server = { ...STANDARD_SERVER };
    const own = { row: null };
    const client = await mountWindow({ auth: ADMIN, own, server });
    await client.settle();
    void client.value().setRefreshRate('RELAXED');
    const [save] = client.saves.splice(0);

    // The socket comes back while the save is out; the server answers the read with STANDARD, the
    // rate it held before the save was stored, and that answer is held on the wire.
    const heldReads = [];
    const windowFetch = globalThis.fetch;
    globalThis.fetch = (url, options) =>
      (options?.method ?? 'GET') === 'GET' && url === '/api/system/refresh-rate'
        ? new Promise((resolve) => heldReads.push(resolve))
        : windowFetch(url, options);
    client.value().reload();
    await client.settle();
    assert.equal(heldReads.length, 1, 'the reconnect read went out');

    for (const step of order) {
      if (step === 'push') announceOwn(client, own, server, ADMIN, 'RELAXED', save);
      else if (step === 'answer') await client.answer(save, 200);
      else heldReads[0](Response.json({ refreshRate: 'STANDARD' }));
      await client.settle();
    }
    const ended = await client.shown();
    if (ended.shown !== 'RELAXED' || ended.pollEveryMs !== RATES.RELAXED)
      wrong.push(`${order.join(', ')}: shows ${ended.shown}`);
  }
  assert.deepEqual(
    wrong,
    [],
    `the server holds RELAXED, yet the window drew the read's older rate: ${wrong.join('; ')}`
  );
});

test("an older pick's push that arrives after a newer pick went out never outranks the newer pick", async () => {
  const wrong = [];
  for (const [role, auth] of [
    ['admin', ADMIN],
    ['guest', GUEST]
  ]) {
    // Pick LIVE, then SLOW; the server stores LIVE, then SLOW. LIVE's answer, SLOW going out, LIVE's
    // push and SLOW's answer cross in every order allowed when SLOW waits for LIVE's answer.
    const orders = ordersOf(['live answer', 'pick slow', 'live push', 'slow answer']).filter(
      (order) =>
        order.indexOf('pick slow') < order.indexOf('slow answer') &&
        order.indexOf('live answer') < order.indexOf('slow answer')
    );
    for (const order of orders) {
      const server = { ...STANDARD_SERVER };
      const own = { row: { refreshRate: null, refreshRateLocked: false } };
      const client = await mountWindow({ auth, own, server });
      await client.settle();
      void client.value().setRefreshRate('LIVE');
      const [live] = client.saves.splice(0);
      let slow = null;
      for (const step of order) {
        if (step === 'live answer') {
          await client.answer(live, 200);
          if (!slow && client.saves.length > 0) [slow] = client.saves.splice(0);
        } else if (step === 'pick slow') {
          void client.value().setRefreshRate('SLOW');
          await client.settle();
          if (client.saves.length > 0) [slow] = client.saves.splice(0);
        } else if (step === 'live push') {
          announceOwn(client, own, server, auth, 'LIVE', live);
        } else {
          server.systemRate = 'SLOW';
          await client.answer(slow, 200);
        }
        await client.settle();
      }
      const ended = await client.shown();
      if (ended.shown !== 'SLOW' || ended.pollEveryMs !== RATES.SLOW)
        wrong.push(`${role}, ${order.join(', ')}: shows ${ended.shown}`);
    }
  }
  assert.deepEqual(
    wrong,
    [],
    `the server holds SLOW, yet the window drew the older LIVE pick: ${wrong.join('; ')}`
  );
});
