import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { challenge, codeDuringPhoneWait, deferred, openTabOn } from './login-hook-drivers.mjs';

/**
 * Steam asking for a code again right after one went in means it refused that code, and the sign-in
 * window of the Prefill page says so. The ask can land while the code send is still on its way, or
 * after the connection dropped. A send that never reached the server sent no code, so a later ask in
 * that sign-in is a plain ask, not a refusal.
 */

const REFUSED = 'modals.steamAuth.errors.codeRejected';

/** A page's sign-in waiting for the phone approval with the code box open and a code typed. */
const codeTyped = async (t) => {
  const flow = await openTabOn(t);
  flow.startReply = async () => ({ ...challenge('phone'), sessionId: 'page' });
  const page = await flow.sessionDriver();
  void page.logIn();
  await turns(3);
  page.prompt(codeDuringPhoneWait());
  page.render().actions.switchToManualCode();
  page.render().actions.setTwoFactorCode('ABCDE');
  return { flow, page };
};

/** The daemon asks for the code again, as it does when Steam refused the last one. */
const askAgain = async (page) => {
  page.prompt(codeDuringPhoneWait('code-again'));
  await turns(2);
  return page.render().state.error;
};

test('an ask that lands while the code is still being sent reads as a refused code', async (t) => {
  const { flow, page } = await codeTyped(t);
  const send = deferred();
  flow.provide = () => send.promise;
  const sending = page.render().actions.handleAuthenticate();
  await turns(1);
  assert.equal(await askAgain(page), REFUSED);
  send.resolve();
  await sending;
  assert.equal(page.render().state.error, REFUSED);
});

test('a code send that failed leaves a later ask a plain ask', async (t) => {
  const { flow, page } = await codeTyped(t);
  flow.provide = async () => {
    throw new TypeError('Failed to fetch');
  };
  await page.render().actions.handleAuthenticate();
  assert.equal(await askAgain(page), 'common.errors.serverUnreachable');
});

test('a code that went in before the connection dropped still reads as refused when the read asks again', async (t) => {
  const { flow, page } = await codeTyped(t);
  void page.render().actions.handleAuthenticate();
  await turns(2);
  flow.poll = async () => codeDuringPhoneWait('code-again');
  await page.read();
  assert.equal(page.render().state.error, REFUSED);
});
