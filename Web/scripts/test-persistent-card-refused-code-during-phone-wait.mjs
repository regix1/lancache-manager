import assert from 'node:assert/strict';
import test from 'node:test';
import { turn } from './component-hooks.mjs';
import {
  challenge,
  codeDuringPhoneWait,
  deferred,
  persistent,
  sendCode
} from './login-hook-drivers.mjs';
import { cardOn, SERVICE } from './scheduled-containers.mjs';
import { MemoryStorage } from './transpile-module.mjs';

/**
 * A scheduled-prefill Steam container signs in with the phone approval, and its daemon asks for a
 * Steam Guard code beside the wait. The person types a code that Steam refuses, and the daemon asks
 * again while the phone approval keeps waiting. The sign-in window says the code did not work; the
 * container's card behind it still shows the sign-in running and must not also say it failed.
 */

const CODE_REFUSED = 'modals.steamAuth.errors.codeRejected';

test('a code refused beside the phone approval leaves the container card showing the sign-in still running', async () => {
  const flow = await persistent(new MemoryStorage(), SERVICE);
  try {
    flow.reply = { ...challenge('first', 'device-confirmation'), sessionId: 'session' };
    await flow.start();
    const card = cardOn(flow);
    flow.handlers.get(`challenge:${SERVICE}`)({
      sessionId: 'session',
      challenge: { ...codeDuringPhoneWait('code'), sessionId: 'session' }
    });
    await turn();

    // The person opens the code box beside the phone wait and sends a code.
    flow.render().actions.switchToManualCode();
    await turn();
    const sending = sendCode(flow, '2fa');
    await turn();
    // Steam refused it: the daemon asks again, and the phone approval keeps waiting.
    flow.handlers.get(`challenge:${SERVICE}`)({
      sessionId: 'session',
      challenge: { ...codeDuringPhoneWait('code-again'), sessionId: 'session' }
    });
    await turn();
    await sending;
    await turn();

    const window = flow.render().state;
    const shown = card();
    assert.ok(
      flow.calls.some(([name]) => name === 'submit'),
      'the code typed beside the phone wait was never sent'
    );
    assert.equal(
      window.error,
      CODE_REFUSED,
      'the sign-in window does not say the code did not work'
    );
    assert.ok(shown.authenticating, 'the card no longer shows the sign-in running');
    assert.equal(
      shown.failedAlerts.length,
      0,
      `the card shows "Steam sign-in failed" (${JSON.stringify(
        shown.failedAlerts.map((alert) => alert.props.children)
      )}) while the same sign-in still waits on the phone`
    );
  } finally {
    flow.close();
  }
});

const NO_RESULT = 'prefill.persistent.errors.noResult';

test('the card leaves a sign-in failure to the open sign-in dialog and shows it again once it closes', async () => {
  const flow = await persistent(new MemoryStorage(), SERVICE);
  try {
    flow.startReply = async () => ({});
    await flow.start();
    await turn();
    const card = cardOn(flow);
    assert.equal(card().failedAlerts.length, 1, 'the failed start is on the card');
    assert.equal(
      card({ loginDialogOpen: true }).failedAlerts.length,
      0,
      'the failure is read out twice: by the sign-in dialog and by the card behind it'
    );
    const back = card().failedAlerts;
    assert.deepEqual(
      back.map((alert) => alert.props.children),
      [NO_RESULT]
    );
  } finally {
    flow.close();
  }
});

test('a retry that fails with the same text draws a new card alert, and keeps the old one while it runs', async () => {
  const flow = await persistent(new MemoryStorage(), SERVICE);
  try {
    flow.startReply = async () => ({});
    await flow.start();
    await turn();
    const card = cardOn(flow);
    const [first] = card().failedAlerts;
    assert.equal(first.props.children, NO_RESULT);

    const held = deferred();
    flow.startReply = () => held.promise;
    const retry = flow.start();
    await turn();
    const running = card();
    assert.ok(running.authenticating, 'the retry runs');
    assert.deepEqual(
      running.failedAlerts.map((alert) => [alert.key, alert.props.children]),
      [[first.key, NO_RESULT]],
      'the last failure stays drawn, as the same alert, while the retry runs'
    );

    held.resolve({});
    await retry;
    await turn();
    const [again] = card().failedAlerts;
    assert.equal(again.props.children, NO_RESULT);
    assert.notEqual(
      again.key,
      first.key,
      'the same alert stays, so a screen reader reads nothing for the second failure'
    );
  } finally {
    flow.close();
  }
});

test('a repeat action or saved sign-in failure with the same text draws a new card alert', async () => {
  const flow = await persistent(new MemoryStorage(), SERVICE);
  try {
    const card = cardOn(flow);
    const failure = (attempt) => ({ text: 'offline', attempt });
    const keys = (shown) => shown.untitledAlerts.map((alert) => alert.key);
    const first = keys(card({ actionError: failure(1), integrationLoginError: failure(1) }));
    const again = keys(card({ actionError: failure(2), integrationLoginError: failure(2) }));
    assert.equal(first.length, 2);
    assert.equal(again.length, 2);
    assert.ok(
      first.every((key, index) => key !== null && key !== again[index]),
      `the alerts stay the same nodes (${JSON.stringify([first, again])}), so the second failure is not read out`
    );
  } finally {
    flow.close();
  }
});
