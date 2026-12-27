import assert from 'node:assert/strict';
import test from 'node:test';
import { ApiError, CONFIRM_KEY, PASSWORD, english, openForm } from './lifted-handlers.mjs';

/**
 * An owner without a local password who picks a password mode saves with two requests: one stores
 * the password, one switches the mode. When the second one is refused the password is stored
 * already, so the form must stop asking for it and the next Save must send the second request
 * alone. Each Save here is the shipped one, started from the values the form holds at that click,
 * against a server that refuses to store a password twice.
 */

const UNAVAILABLE = 'The database is unavailable';
const STORED = english('accessSetup.passwordStoredBeforeChange', { username: 'owner' });

const saved = { requiresLoginTest: false, requiresOidcTest: false };

/** Refuses the first switch of the mode with `refusal`, after `typing` ran, and takes the next. */
const refusedOnce =
  (refusal, typing = () => undefined) =>
  (attempt, type) => {
    if (attempt > 1) return saved;
    typing(type);
    throw refusal;
  };

test('after a refused second request the next Save sends only that request', async () => {
  const form = openForm({ switchMode: refusedOnce(new Error(UNAVAILABLE)) });

  await form.save();
  assert.deepEqual(form.requests, [
    ['password', 'owner'],
    ['mode', undefined]
  ]);
  assert.equal(form.shown.error, UNAVAILABLE);

  await form.save();
  assert.deepEqual(form.requests.slice(2), [['mode', undefined]], 'the next Save sent nothing');
  assert.equal(form.asksForPassword(), false, 'the form still asks for the stored password');
  assert.equal(form.closed(), 1);
});

test('a password typed again after the refusal is not sent a second time', async () => {
  const form = openForm({ switchMode: refusedOnce(new Error(UNAVAILABLE)) });

  await form.save();
  form.type({ localPassword: PASSWORD, localConfirm: PASSWORD });
  await form.save();

  assert.notEqual(
    form.shown.error,
    'Local credentials are already set; to change the password, restart the container and run docker exec -it lancache-manager /scripts/reset-main-admin-password.sh on the host'
  );
  assert.deepEqual(form.requests.slice(2), [['mode', undefined]]);
  assert.equal(form.closed(), 1);
});

test('a second request without an answer also leaves only itself to send', async () => {
  const form = openForm({
    switchMode: refusedOnce(new DOMException('timed out', 'TimeoutError'))
  });

  await form.save();
  assert.equal(form.asksForPassword(), false);
  await form.save();
  assert.deepEqual(form.requests.slice(2), [['mode', undefined]]);
});

test('a password stored before the account count is confirmed is not asked for again', async () => {
  const form = openForm({
    switchMode: refusedOnce(
      new ApiError({
        stageKey: CONFIRM_KEY,
        error: 'Turning sign-in off deletes all 3 accounts. Confirm to continue',
        context: { count: 3 }
      })
    )
  });

  await form.save();
  assert.equal(form.shown.wipeCount, 3);
  assert.equal(form.shown.error, null);
  assert.equal(form.asksForPassword(), false, 'the form still asks for the stored password');

  await form.save(3);
  assert.deepEqual(form.requests.slice(2), [['mode', 3]]);
  assert.equal(form.closed(), 1);
});

test('a refused first request keeps asking for the password', async () => {
  const form = openForm({
    storePassword: () => {
      throw new ApiError({ error: 'That username is already taken' });
    },
    switchMode: () => assert.fail('the mode was switched without a password')
  });

  await form.save();

  assert.equal(form.shown.error, 'That username is already taken');
  assert.equal(form.asksForPassword(), true);
});

test('a password typed during the refused second request: the error, then which password is stored', async () => {
  const form = openForm({
    switchMode: refusedOnce(new Error(UNAVAILABLE), (type) =>
      type({ localPassword: 'Another-horse-8', localConfirm: 'Another-horse-8' })
    )
  });

  await form.save();

  assert.equal(form.shown.error, `${UNAVAILABLE}\n${STORED}`);
  assert.equal(form.server.password, PASSWORD);
});

test('a first request without an answer names the stored password when the form changed', async () => {
  const form = openForm({
    storePassword: (type, server) => {
      type({ localUsername: 'someone' });
      server.password = PASSWORD;
      throw new DOMException('timed out', 'TimeoutError');
    },
    switchMode: () => assert.fail('the mode was switched after an unanswered request')
  });

  await form.save();

  assert.ok(form.shown.error.endsWith(`\n${STORED}`), form.shown.error);
});

test('another field changed during the refused second request shows the error alone', async () => {
  const form = openForm({
    switchMode: refusedOnce(new Error(UNAVAILABLE), (type) => type({ displayName: 'New' }))
  });

  await form.save();

  assert.equal(form.shown.error, UNAVAILABLE);
});

test('a sign-in state that cannot be read shows the error alone', async () => {
  const form = openForm({
    status: null,
    switchMode: refusedOnce(new Error(UNAVAILABLE), (type) => type({ localPassword: 'Other' }))
  });

  await form.save();

  assert.equal(form.shown.error, UNAVAILABLE);
});
