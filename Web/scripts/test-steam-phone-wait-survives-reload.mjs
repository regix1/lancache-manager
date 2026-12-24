import assert from 'node:assert/strict';
import test from 'node:test';
import { turn } from './component-hooks.mjs';
import { challenge, codeDuringPhoneWait, persistent } from './login-hook-drivers.mjs';
import { MemoryStorage } from './transpile-module.mjs';

/**
 * A daemon that takes a Steam Guard code beside the phone approval asks for one right after the
 * browser acknowledges the phone wait, and that acknowledgment empties the server's pending
 * challenge. From then on a reread after a reload or a reopened window answers only the code ask,
 * flagged `duringPhoneApproval`. Each Steam window must read that ask as the phone wait it belongs
 * to: the wait drawn with its deadline, and the code offered beside it.
 */

const SERVICE = 'Steam';
const CLOCK = `persistent-login-deadline:${SERVICE}`;

test('a reloaded persistent sign-in window still shows the phone wait, its deadline and the code', async () => {
  const storage = new MemoryStorage();
  let flow = await persistent(storage, SERVICE);
  try {
    flow.reply = { ...challenge('phone-wait', 'device-confirmation'), sessionId: 'session' };
    await flow.start();
    flow.handlers.get(`challenge:${SERVICE}`)({
      sessionId: 'session',
      challenge: { ...codeDuringPhoneWait(), sessionId: 'session' }
    });
    await turn();
    const deadline = flow.store.getPersistentLoginState(SERVICE).loginDeadline;
    assert.notEqual(deadline, null, 'the phone wait had no deadline before the reload');

    flow.hide();
    flow.depart();
    flow = await persistent(storage, SERVICE);
    flow.poll = async () => ({ ...codeDuringPhoneWait(), sessionId: 'session' });
    assert.equal(await flow.restore(), 'challenge');

    const view = () => flow.render();
    const shown = {
      phoneWait: view().state.waitingForMobileConfirmation,
      codeBox: view().state.needsTwoFactor,
      codeOffered: view().actions.switchToManualCode !== undefined,
      deadline: flow.store.getPersistentLoginState(SERVICE).loginDeadline
    };
    flow.hide();
    const stored = JSON.parse(storage.getItem(CLOCK) ?? 'null');
    assert.deepEqual(
      { ...shown, storedDeadline: stored?.deadline ?? null },
      { phoneWait: true, codeBox: false, codeOffered: true, deadline, storedDeadline: deadline },
      'after the reload the window shows the phone wait with its deadline and offers the code, and the deadline is kept for the next reload'
    );

    flow.show();
    await flow.render().actions.handleAuthenticate();
    const after = flow.store.getPersistentLoginState(SERVICE);
    assert.equal(
      flow.calls.some(([name]) => name === 'submit'),
      false,
      'the wait sent a credential'
    );
    assert.equal(after.step, null);

    view().actions.switchToManualCode();
    assert.equal(view().state.needsTwoFactor, true, 'opening the code box does not show it');
  } finally {
    flow.close();
  }
});

test('a reopened prefill sign-in window still shows the phone wait, its deadline and the code', async () => {
  const flow = await persistent(new MemoryStorage(), SERVICE);
  try {
    // A reopened window signs in again, and the server resumes the sign-in it holds: the code ask.
    flow.startReply = async () => ({ ...codeDuringPhoneWait(), sessionId: 'page' });
    const page = await flow.sessionDriver();
    await page.logIn();
    const view = page.render();
    assert.deepEqual(
      {
        phoneWait: view.state.waitingForMobileConfirmation,
        codeBox: view.state.needsTwoFactor,
        loading: view.state.loading,
        deadline: typeof page.entry.loginDeadline === 'number',
        codeOffered: view.actions.switchToManualCode !== undefined
      },
      { phoneWait: true, codeBox: false, loading: false, deadline: true, codeOffered: true },
      'the reopened window shows the phone wait with its deadline and offers the code'
    );
    assert.deepEqual(page.sent('submit'), [], 'the code ask was answered as a phone approval');
    view.actions.switchToManualCode();
    assert.equal(page.render().state.needsTwoFactor, true, 'opening the code box does not show it');
  } finally {
    flow.close();
  }
});
