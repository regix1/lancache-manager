import assert from 'node:assert/strict';
import test from 'node:test';
import { turn } from './component-hooks.mjs';
import { challenge, deferred, messages, persistent } from './login-hook-drivers.mjs';
import { MemoryStorage } from './transpile-module.mjs';

/**
 * A scheduled-prefill Steam start that fails before the service asks for anything has ended: its
 * clock stops, so the next Log in sends a start with a window of its own. An ask that answers a
 * start is that start's answer, so the card no longer reads the ended attempt as "Login failed".
 */

const starts = (flow) => flow.calls.filter(([name]) => name === 'start').length;

test('a Steam start that is refused ends its clock, and the next start gets its own window', async () => {
  const flow = await persistent(new MemoryStorage());
  try {
    const refused = deferred();
    flow.startReply = () => refused.promise;
    const first = flow.start();
    await turn();
    const firstDeadline = flow.store.getPersistentLoginState('Steam').loginDeadline;
    assert.notEqual(firstDeadline, null, 'the start runs on a clock');
    refused.reject(new Error('refused start'));
    await first;
    await turn();
    assert.equal(flow.view().error, 'refused start');
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, null);

    // Time passes before the person tries again.
    await new Promise((resolve) => setTimeout(resolve, 5));
    flow.startReply = async () => ({ ...challenge('next-ask', 'username'), sessionId: 'session' });
    await flow.start();
    await turn();
    assert.equal(starts(flow), 2, 'the second Log in sent a start');
    const next = flow.store.getPersistentLoginState('Steam');
    assert.equal(next.pendingChallenge?.challengeId, 'next-ask');
    assert.ok(
      next.loginDeadline > firstDeadline,
      'the new attempt kept the refused attempt clock instead of its own'
    );
  } finally {
    flow.close();
  }
});

test('the username ask that answers a start clears the ended attempt failure from the card', async () => {
  const flow = await persistent(new MemoryStorage());
  try {
    flow.reply = { ...challenge('first-ask', 'username'), sessionId: 'session' };
    await flow.start();
    flow.store.armPersistentLoginTimeout('Steam', Date.now() - 1, messages);
    await turn();
    const ended = flow.store.getPersistentLoginState('Steam');
    assert.equal(flow.store.getPersistentLoginFailure(ended), messages.timedOut);

    flow.reply = { ...challenge('fresh-ask', 'username'), sessionId: 'session' };
    await flow.start();
    await turn();
    const asked = flow.store.getPersistentLoginState('Steam');
    assert.equal(asked.pendingChallenge?.challengeId, 'fresh-ask');
    assert.equal(
      flow.store.getPersistentLoginFailure(asked),
      null,
      'the card reads "Login failed" while the new sign-in asks for the username'
    );
  } finally {
    flow.close();
  }
});
