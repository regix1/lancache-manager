import assert from 'node:assert/strict';
import test from 'node:test';
import { ACCOUNT, GUEST, RATES, announceOwn, mountWindow } from './refresh-rate-window.mjs';

/**
 * When a guest or user-role window has a newer pick saving after an earlier pick's echo populated
 * `rowSaveIdRef`, a `reload()` (`resyncPreferences`) brings a fresh server row with no
 * `UserPreferencesUpdated` push. If another writer changed the session's rate to match the earlier
 * pick's rate while the socket was down, `reload()` must clear the stale `rowSaveIdRef` so the
 * resynced row is treated as another writer's change rather than this window's own echo.
 */

const shippedFetch = globalThis.fetch;
const shippedWindow = globalThis.window;
test.afterEach(() => {
  globalThis.fetch = shippedFetch;
  globalThis.window = shippedWindow;
});

test('a reload resync row from another writer is not mistaken for an older in-flight pick echo via stale rowSaveIdRef', async () => {
  const wrong = [];

  for (const [roleLabel, auth] of [
    ['guest window', GUEST],
    ['user-role window', ACCOUNT]
  ]) {
    const server = { systemRate: 'STANDARD', guestDefault: 'STANDARD' };
    const own = {
      row: { refreshRate: 'STANDARD', refreshRateLocked: false },
      resync: () => {
        // On reconnect resync, the server holds LIVE written by another window while disconnected.
        own.row = { refreshRate: 'LIVE', refreshRateLocked: false };
      }
    };
    const client = await mountWindow({ auth, own, server });
    await client.settle();

    // First pick: LIVE. Its UserPreferencesUpdated push arrives and records `live`'s saveId in rowSaveIdRef,
    // while its HTTP PATCH response is still in flight.
    void client.value().setRefreshRate('LIVE');
    const [liveSave] = client.saves.splice(0);
    announceOwn(client, own, server, auth, 'LIVE', liveSave);
    await client.settle();

    // Second pick: SLOW waits until LIVE answers, while rowSaveIdRef still holds `liveSave`'s saveId.
    void client.value().setRefreshRate('SLOW');
    await client.settle();
    await client.answer(liveSave, 200);
    const [slowSave] = client.saves.splice(0);
    await client.settle();

    // Suppose `slowSave` already committed on the server, then another window wrote `LIVE` while the
    // socket dropped, and `reload()` runs `resyncPreferences()`, updating `own.row` to a fresh `{ refreshRate: 'LIVE' }`
    // object without firing `UserPreferencesUpdated`.
    client.value().reload();
    await client.settle();
    await client.answer(slowSave, 200);

    const ended = await client.shown();
    if (ended.shown !== 'LIVE' || ended.pollEveryMs !== RATES.LIVE) {
      wrong.push(
        `${roleLabel} (liveAnswers -> slowAnswers): ended on ${ended.shown} (${ended.pollEveryMs} ms) instead of LIVE`
      );
    }
  }

  assert.deepEqual(
    wrong,
    [],
    `stale rowSaveIdRef across reload() caused a resynced row from another writer to be mistaken for an own echo: ${wrong.join('; ')}`
  );
});
