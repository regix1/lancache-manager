import assert from 'node:assert/strict';
import test from 'node:test';
import { mountNicknames } from './nickname-context.mjs';

/**
 * Signing out to a guest without nicknames clears the client nicknames. Signing in again on the
 * same page reads them from nothing, so the list reports loading until they land, the way it does
 * on the first read: the Clients page then draws its placeholders instead of a list with no
 * nicknames that changes when they arrive.
 */

const LOUNGE = { id: 3, nickname: 'Lounge', memberIps: ['10.0.0.5'] };

test('client nicknames read after signing in again report loading until they land', async () => {
  const auth = { authMode: 'authenticated', isLoading: false };
  const { reads, shown, settle, answer, unmount } = mountNicknames(auth, {
    prefs: { showClientNicknames: false }
  });

  shown();
  await settle();
  assert.equal(reads.length, 1, 'the signed-in page did not read the nicknames');
  await answer([reads[0]], [LOUNGE]);
  assert.deepEqual(
    shown().clientGroups.map((group) => group.nickname),
    ['Lounge']
  );
  assert.equal(shown().loading, false);

  // Signed out to a guest who may not see nicknames: the list is cleared.
  auth.authMode = 'guest';
  await settle();
  assert.deepEqual(shown().clientGroups, []);
  assert.equal(shown().loading, false, 'a guest without nicknames is left with a spinner');

  // Signed in again on the same page; the nickname read is held.
  auth.authMode = 'authenticated';
  await settle();
  assert.equal(reads.length, 1, 'signing in again did not read the nicknames');
  assert.equal(
    shown().loading,
    true,
    'after signing in again the cleared nickname list reported loaded while its read was out'
  );

  await answer([reads[0]], [LOUNGE]);
  assert.equal(shown().loading, false);
  assert.deepEqual(
    shown().clientGroups.map((group) => group.nickname),
    ['Lounge']
  );
  unmount();
});
