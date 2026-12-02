import assert from 'node:assert/strict';
import test from 'node:test';
import { mountSessions, prefillServiceConfig } from './user-sessions-hook.mjs';

/**
 * The Users page reads its whole session list, and three pushes change rows in place: a deleted
 * session, a session's last-seen time and a guest's prefill access. A list read that left before
 * such a push answers with the older row, so it must not put that row back. The rows the push did
 * not touch still come from a read, and the list's loading state still ends.
 */

const steam = prefillServiceConfig('steam');

const guestRow = (id, fields = {}) => ({
  id,
  sessionType: 'guest',
  lastSeenAt: '2026-11-24T10:00:00Z',
  [steam.sessionEnabledField]: false,
  [steam.sessionExpiresAtField]: null,
  ...fields
});

const rowOf = (state, id) => state.sessions.find((row) => row.id === id);

test('a deletion pushed during the first read keeps the row gone, and loading ends', async () => {
  const page = mountSessions();
  page.server.sessions = [guestRow('guest-a'), guestRow('guest-b')];
  page.shown();
  await page.settle();
  assert.equal(page.shown().loading, true);

  // An admin deletes guest A while the first read is out.
  page.server.sessions = [guestRow('guest-b')];
  page.hub.deliver('UserSessionDeleted', { sessionId: 'guest-a', sessionType: 'guest' });
  await page.settle();
  await page.answerAll();

  const state = page.shown();
  const wrong = [];
  if (rowOf(state, 'guest-a')) wrong.push('the deleted guest is back on the list');
  if (!rowOf(state, 'guest-b')) wrong.push('guest B did not load');
  if (state.loading) wrong.push('the list still shows its loading state');
  if (!state.loaded) wrong.push('the list never counted as loaded');
  if (state.loadError !== null) wrong.push(`the list shows an error: ${state.loadError}`);
  assert.deepEqual(wrong, [], wrong.join('; '));
});

test('a pushed last-seen time beats an older list read', async () => {
  const page = mountSessions();
  await page.loadedThenReading([guestRow('guest-a'), guestRow('guest-b')]);

  page.server.sessions = [
    guestRow('guest-a', { lastSeenAt: '2026-11-24T10:01:00Z' }),
    guestRow('guest-b')
  ];
  page.hub.deliver('SessionLastSeenUpdated', {
    sessionId: 'guest-a',
    lastSeenAt: '2026-11-24T10:01:00Z'
  });
  await page.settle();
  await page.answerAll();

  const state = page.shown();
  assert.equal(rowOf(state, 'guest-a')?.lastSeenAt, '2026-11-24T10:01:00Z');
  assert.ok(rowOf(state, 'guest-b'), 'guest B left the list');
  assert.equal(state.loading, false);
});

test("a pushed prefill grant beats an older list read, and the read's other rows land", async () => {
  const page = mountSessions();
  await page.loadedThenReading([guestRow('guest-a'), guestRow('guest-b')]);

  // While the read is out, guest B is renamed and guest A is granted prefill; only the grant is
  // pushed, so the rename reaches the list through a read.
  page.server.sessions = [
    guestRow('guest-a', { [steam.sessionEnabledField]: true }),
    guestRow('guest-b', { deviceName: 'Living Room PC' })
  ];
  page.hub.deliver('GuestPrefillPermissionChanged', {
    sessionId: 'guest-a',
    enabled: true,
    service: 'steam',
    prefillExpiresAt: '2026-11-24T12:00:00Z'
  });
  await page.settle();
  await page.answerAll();

  const state = page.shown();
  assert.equal(rowOf(state, 'guest-a')?.[steam.sessionEnabledField], true);
  assert.equal(rowOf(state, 'guest-b')?.deviceName, 'Living Room PC');
  assert.equal(state.loading, false);
});
