import assert from 'node:assert/strict';
import test from 'node:test';
import { turn } from './component-hooks.mjs';
import {
  challenge,
  deferred,
  logoutOf,
  messages,
  persistent,
  persistentCodeStep
} from './login-hook-drivers.mjs';
import { MemoryStorage } from './transpile-module.mjs';

/**
 * The scheduled-prefill Steam sign-in after its last attempt ended: the next start goes out, the
 * fresh username ask is drawn without the ended attempt's failure, and a Logout that could not
 * cancel the sign-in leaves no sign-in failure on the card. Each run drives the shipped store, the
 * persistent sign-in hook and the dialog host on the shared driver.
 */

/** Ways a Steam sign-in comes to show a failure before any ask of the next attempt. */
const endings = [
  {
    name: 'the open-tab clock ran out',
    failure: messages.timedOut,
    async end(flow) {
      flow.reply = { ...challenge('first-ask', 'username'), sessionId: 'session' };
      await flow.start();
      flow.store.armPersistentLoginTimeout('Steam', Date.now() - 1, messages);
      await turn();
    }
  },
  {
    name: 'the last attempt left its failure shown',
    failure: 'shown failure',
    async end(flow) {
      flow.store.updatePersistentLoginState('Steam', (state) => ({
        ...state,
        error: { text: 'shown failure' }
      }));
      await turn();
    }
  },
  {
    name: 'another tab replaced the session',
    failure: 'replaced by another tab',
    async end(flow) {
      flow.store.resetPersistentLoginSessionReplaced('Steam', 'replaced by another tab');
      await turn();
    }
  }
];

test('a fresh username ask after an ended Steam sign-in shows no failure from the ended attempt', async () => {
  const kept = [];
  for (const ending of endings) {
    const flow = await persistent(new MemoryStorage());
    try {
      await ending.end(flow);
      assert.equal(
        flow.view().error,
        ending.failure,
        `${ending.name}: the ending shows its failure`
      );
      flow.reply = { ...challenge('fresh-ask', 'username'), sessionId: 'session' };
      await flow.start();
      await turn();
      const state = flow.store.getPersistentLoginState('Steam');
      assert.equal(
        state.pendingChallenge?.challengeId,
        'fresh-ask',
        `${ending.name}: the ask is up`
      );
      const shown = flow.view().error;
      if (shown !== null) kept.push(`${ending.name}: the dialog draws "${shown}"`);
    } finally {
      flow.close();
    }
  }
  assert.deepEqual(
    kept,
    [],
    'the fresh username and password ask is drawn under a failure of the attempt that ended before it'
  );
});

test('a Logout whose sign-in cancel fails leaves no sign-in failure on the card', async () => {
  const flow = await persistentCodeStep();
  try {
    const canceling = deferred();
    flow.cancel = () => canceling.promise;
    const running = logoutOf(flow)('steam');
    await turn();
    canceling.reject(new Error('offline'));
    await assert.rejects(running, { message: 'prefill.persistent.cancelLoginFailed' });
    await turn();
    const state = flow.store.getPersistentLoginState('Steam');
    assert.equal(flow.store.hasActivePersistentLogin('Steam'), false, 'the sign-in has ended');
    assert.notEqual(
      state.error,
      'shown failure',
      'the card still draws the ended sign-in failure beside the Logout failure'
    );
    assert.notEqual(
      flow.store.getPersistentLoginFailure(state),
      'shown failure',
      'the card status still reads "Login failed" with the ended sign-in failure'
    );
  } finally {
    flow.close();
  }
});

test('a Steam sign-in whose start answered nothing sends the next start', async () => {
  const flow = await persistent(new MemoryStorage());
  try {
    flow.reply = {};
    await flow.start();
    await turn();
    assert.equal(flow.view().error, messages.noResult, 'the failed start shows its failure');
    const starts = () => flow.calls.filter(([name]) => name === 'start').length;
    assert.equal(starts(), 1);
    flow.reply = { ...challenge('next-ask', 'username'), sessionId: 'session' };
    await flow.start();
    await turn();
    assert.equal(
      starts(),
      2,
      'Log in after the failed start sent no request; it waits for the ten-minute clock'
    );
    assert.equal(
      flow.store.getPersistentLoginState('Steam').pendingChallenge?.challengeId,
      'next-ask'
    );
  } finally {
    flow.close();
  }
});
