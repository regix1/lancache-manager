import assert from 'node:assert/strict';
import test, { mock } from 'node:test';
import {
  SERVICES,
  guestAnswer,
  mountAuthWindow,
  unmountAuthWindow
} from './auth-provider-window.mjs';
import { turn } from './component-hooks.mjs';

/**
 * An admin grants a guest prefill for one service for a set time. The guest's window reads the
 * grant from its status answer and offers prefill for that service (the Prefill tab and the
 * service's button). When the grant runs out with the window open and the live connection up,
 * nothing else happens on the page: no read, no event, no click. The server then refuses every
 * prefill action for that service (`PrefillDaemonHubBase.cs`, `errors.prefill.accessEnded`, a hub
 * error and not a 401), so the window must stop offering it at the expiry it was told. Checked for
 * each of the five services the status answer grants one by one. Any status read the window starts
 * is answered with what the server holds at that moment. The clock is Node's mocked clock, moved
 * by the test.
 */

const STARTED_MS = Date.parse('2026-12-09T12:00:00Z');
const GRANT_MS = 2 * 60 * 60 * 1000;
const PAST_MS = 1000;

test('a guest prefill grant stops being offered once its time runs out', async () => {
  assert.ok(SERVICES.length > 0, 'no prefill service was checked');
  const wrong = [];
  const expiresAt = new Date(STARTED_MS + GRANT_MS).toISOString();
  for (const service of SERVICES) {
    const flag = `${service}PrefillEnabled`;
    const serverAnswer = () =>
      guestAnswer(service, Date.now() < STARTED_MS + GRANT_MS ? expiresAt : null);
    mock.timers.enable({ apis: ['setTimeout', 'Date'], now: STARTED_MS });
    try {
      const tab = await mountAuthWindow(serverAnswer(), 200);
      const before = tab.auth();
      assert.equal(before.authMode, 'guest', `${service}: the window is not signed in as a guest`);
      assert.equal(before[flag], true, `${service}: the window never offered the granted prefill`);
      assert.equal(before.prefillEnabled, true, `${service}: the Prefill tab was never offered`);

      mock.timers.tick(GRANT_MS + PAST_MS);
      for (let step = 0; step < 10; step += 1) {
        await turn();
        while (tab.statusReads.length > 0) tab.statusReads.shift()(serverAnswer());
        tab.auth();
      }

      const after = tab.auth();
      if (after[flag] || after.prefillEnabled)
        wrong.push(
          `${service}: ${PAST_MS} ms after the grant ended the window still offers prefill (${flag} ${after[flag]}, prefillEnabled ${after.prefillEnabled}) while the server refuses it`
        );
    } finally {
      unmountAuthWindow();
      mock.timers.reset();
    }
  }
  assert.deepEqual(wrong, [], 'a guest window kept offering prefill after its grant ended');
});
