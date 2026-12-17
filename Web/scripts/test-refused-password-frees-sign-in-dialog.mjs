import assert from 'node:assert/strict';
import test from 'node:test';
import { challenge, deferred, guest } from './login-hook-drivers.mjs';

/**
 * After the password goes out, the prefill sign-in waits on the server for Steam's next ask. That
 * wait ends only on a new ask or its own minute-long timeout, so a refused password used to hold the
 * dialog's submit, and with it Cancel and the close button, until the wait ran out. The refusal
 * must end the submit at once.
 */

const settles = (promise, ms) =>
  new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error(`still waiting after ${ms} ms`)), ms);
    promise.then(
      (value) => {
        clearTimeout(timer);
        resolve(value);
      },
      (error) => {
        clearTimeout(timer);
        reject(error);
      }
    );
  });

test('a refused password ends the submit without waiting for the server wait to time out', async () => {
  const flow = guest();
  try {
    const heldWait = deferred();
    flow.reply = challenge('user', 'username');
    flow.wait(challenge('pass', 'password'), heldWait.promise);

    let auth = flow.render();
    auth.actions.setUsername('user');
    auth.actions.setPassword('wrong');
    auth = flow.render();
    const submit = auth.actions.handleAuthenticate();

    const waits = () => flow.calls.filter(([name]) => name === 'WaitForChallengeAsync').length;
    for (let turn = 0; turn < 50 && waits() < 2; turn++) {
      await new Promise((resolve) => setImmediate(resolve));
    }
    assert.equal(waits(), 2, 'the sign-in reached the wait after the password');

    flow.socket.handlers.get('AuthStateChanged')({
      sessionId: 'session',
      authState: 'NotAuthenticated',
      loginAttempt: 7
    });

    assert.equal(await settles(submit, 1000), false);
    const after = flow.render();
    assert.equal(after.state.error, 'prefill.auth.signInRefused');
    assert.equal(after.state.loading, false);
    assert.equal(after.state.password, '');
  } finally {
    flow.unmount();
  }
});
