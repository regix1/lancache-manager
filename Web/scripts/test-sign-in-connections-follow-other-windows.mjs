import assert from 'node:assert/strict';
import test from 'node:test';
import { mountAuthWindow, signedInAnswer, unmountAuthWindow } from './auth-provider-window.mjs';
import { turn } from './component-hooks.mjs';

/** A sign-in connection removed in one window leaves the list of another open window as well. */
test('a removed sign-in connection leaves the other open window', async () => {
  const connection = { id: 'github', kind: 'github', displayName: 'GitHub', environmentFields: [] };
  const answer = { ...signedInAnswer('session-a', true), isMainAdmin: true };
  const tab = await mountAuthWindow({ ...answer, loginServices: [connection] }, 200);
  try {
    assert.deepEqual(tab.auth().loginServices, [connection]);
    tab.signalRHandlers.get('SignInConnectionsChanged')?.();
    await turn();
    assert.equal(tab.statusReads.length, 1, 'the window did not read its sign-in status again');
    tab.statusReads.shift()({ ...answer, loginServices: [] });
    await turn();
    await turn();
    assert.deepEqual(tab.auth().loginServices, []);
  } finally {
    unmountAuthWindow();
  }
});
