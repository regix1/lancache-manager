import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { ask, openTabOn } from './login-hook-drivers.mjs';

/**
 * After the password goes out, the sign-in of the Prefill page waits for Steam's next ask. A refused
 * password brings none, so its ending must end the submit at once, or the dialog stays busy.
 */

const openPage = async (t) => {
  const flow = await openTabOn(t);
  return { flow, page: await flow.sessionDriver() };
};

/** Submits name and password as sign-in `loginAttempt`, up to the wait after the password. */
const reachPasswordWait = async ({ flow, page }, loginAttempt, password) => {
  const prompt = (type) => ask(`${type}-${loginAttempt}`, type, { attempt: loginAttempt });
  flow.startReply = async () => prompt('username');
  page.render().actions.setUsername('user');
  page.render().actions.setPassword(password);
  const submit = page.render().actions.handleAuthenticate();
  await turns(3);
  page.prompt(prompt('password'));
  await turns(2);
  assert.equal(page.sent('submit').at(-1)[3], password);
  assert.equal(page.render().state.loading, true);
  return { submit };
};

const refuse = async (side, loginAttempt) => {
  const { submit } = await reachPasswordWait(side, loginAttempt, 'wrong');
  side.page.session({
    authState: 'NotAuthenticated',
    loginAttempt,
    loginEnding: { loginAttempt, status: 'failed', stageKey: 'prefill.auth.signInRefused' }
  });
  assert.equal(await submit, false);
  const { state } = side.page.render();
  assert.equal(state.error, 'prefill.auth.signInRefused');
  assert.equal(state.loading, false);
  assert.equal(state.password, '');
};

const succeed = async (side, loginAttempt) => {
  const { submit } = await reachPasswordWait(side, loginAttempt, 'right');
  side.page.state('Authenticated', loginAttempt);
  assert.equal(await submit, true);
  const { state } = side.page.render();
  assert.equal(state.error, null);
  assert.equal(state.loading, false);
  assert.equal(state.authenticated, true);
};

test('a refused password ends the submit without waiting for another ask', async (t) => {
  await refuse(await openPage(t), 7);
});

test('a refused password followed by a retry ends signed in with separate attempt numbers', async (t) => {
  const side = await openPage(t);
  await refuse(side, 7);
  await succeed(side, 8);
  assert.equal(side.page.sent('start').length, 2);
});

test('three refused passwords followed by a success end signed in with separate attempt numbers', async (t) => {
  const side = await openPage(t);
  await refuse(side, 7);
  await refuse(side, 8);
  await refuse(side, 9);
  await succeed(side, 10);
  assert.equal(side.page.sent('start').length, 4);
});
