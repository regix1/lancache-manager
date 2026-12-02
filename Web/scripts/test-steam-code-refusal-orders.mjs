import assert from 'node:assert/strict';
import test from 'node:test';
import { turn } from './component-hooks.mjs';
import { codeDuringPhoneWait, deferred, guest, useGuest } from './login-hook-drivers.mjs';

/**
 * Steam asking for a code again right after one went in means it refused that code, and the
 * prefill sign-in window says so. The ask can land while the code send is still on its way, or
 * after the 30-second wait that follows it broke off. A send that never reached the server sent
 * no code, so a later ask in that sign-in is a plain ask, not a refusal.
 */

const REFUSED = 'modals.steamAuth.errors.codeRejected';

/** A promise-like answer to the wait that fails when it is read, so nothing rejects unread. */
const brokenWait = (message) => ({ then: (_resolve, reject) => reject(new Error(message)) });

/** A prefill sign-in waiting for the phone approval with the code box open and a code typed. */
const codeTyped = async () => {
  const flow = guest(useGuest, 'steam');
  await flow.start();
  await flow.socket.handlers.get('CredentialChallenge')({
    sessionId: 'session',
    challenge: codeDuringPhoneWait()
  });
  await turn();
  flow.render().actions.switchToManualCode();
  flow.render().actions.setTwoFactorCode('ABCDE');
  return flow;
};

/** The daemon asks for the code again, as it does when Steam refused the last one. */
const askAgain = async (flow) => {
  await flow.socket.handlers.get('CredentialChallenge')({
    sessionId: 'session',
    challenge: codeDuringPhoneWait('code-again')
  });
  await turn();
  return flow.render().state.error;
};

test('an ask that lands while the code is still being sent reads as a refused code', async () => {
  const flow = await codeTyped();
  const send = deferred();
  flow.provide = () => send.promise;
  try {
    const sending = flow.render().actions.handleAuthenticate();
    await turn();
    assert.equal(await askAgain(flow), REFUSED);
    send.resolve();
    await sending;
  } finally {
    flow.unmount();
  }
});

test('a code send that failed leaves a later ask a plain ask', async () => {
  const flow = await codeTyped();
  flow.provide = async () => {
    throw new Error('send failed');
  };
  try {
    await flow.render().actions.handleAuthenticate();
    assert.notEqual(await askAgain(flow), REFUSED);
  } finally {
    flow.unmount();
  }
});

test('a code that went in before the wait broke off still reads as refused when asked again', async () => {
  const flow = await codeTyped();
  flow.wait(brokenWait('connection closed'));
  try {
    await flow.render().actions.handleAuthenticate();
    assert.equal(await askAgain(flow), REFUSED);
  } finally {
    flow.unmount();
  }
});
