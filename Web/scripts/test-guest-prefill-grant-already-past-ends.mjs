import assert from 'node:assert/strict';
import test, { mock } from 'node:test';
import {
  SERVICES,
  SESSION,
  guestAnswer,
  mountAuthWindow,
  unmountAuthWindow
} from './auth-provider-window.mjs';
import { turn } from './component-hooks.mjs';

/**
 * An admin grants a guest prefill for one service. The guest's browser clock runs a few seconds
 * ahead of the server's, so a grant near its end reaches the window with an end time the browser
 * already reads as past, while the server still answers it as granted. The grant reaches the window
 * either in a status answer or in a GuestPrefillPermissionChanged push followed by the status read
 * the push starts. Once the server's own clock passes the end time too, the server refuses every
 * prefill action for that service, so the window must no longer offer it, with no further read,
 * event or click. Checked for each of the five services, with both ways the grant arrives. Any
 * status read the window starts is answered with what the server holds at that moment. The clock
 * is Node's mocked clock, moved by the test.
 */

const TRIGGERS = ['status read', 'permission push'];
const BROWSER_NOW_MS = Date.parse('2026-12-09T12:00:00Z');
// How far the browser clock runs ahead of the server's.
const AHEAD_MS = 3000;
// The grant ends 1 s before the browser's now, which is 2 s after the server's now.
const ENDS_MS = BROWSER_NOW_MS - 1000;

test('a guest prefill grant whose end the browser already reads as past is not offered once the server ends it', async () => {
  assert.ok(SERVICES.length > 0, 'no prefill service was checked');
  const wrong = [];
  const expiresAt = new Date(ENDS_MS).toISOString();
  for (const service of SERVICES) {
    for (const trigger of TRIGGERS) {
      const flag = `${service}PrefillEnabled`;
      const serverAnswer = () =>
        guestAnswer(service, Date.now() - AHEAD_MS < ENDS_MS ? expiresAt : null);
      const answerReads = async (tab) => {
        for (let step = 0; step < 10; step += 1) {
          await turn();
          while (tab.statusReads.length > 0) tab.statusReads.shift()(serverAnswer());
          tab.auth();
        }
      };
      mock.timers.enable({ apis: ['setTimeout', 'Date'], now: BROWSER_NOW_MS });
      try {
        const tab = await mountAuthWindow(
          trigger === 'status read' ? serverAnswer() : guestAnswer(service, null),
          200
        );
        assert.equal(
          tab.auth().authMode,
          'guest',
          `${service}: the window is not signed in as a guest`
        );
        if (trigger === 'permission push')
          tab.signalRHandlers.get('GuestPrefillPermissionChanged')({
            sessionId: SESSION,
            enabled: true,
            service,
            prefillExpiresAt: expiresAt
          });
        await answerReads(tab);

        // The server's clock passes the end time as well; nothing else happens on the page.
        mock.timers.tick(AHEAD_MS);
        await answerReads(tab);

        const after = tab.auth();
        if (after[flag] || after.prefillEnabled)
          wrong.push(
            `${service}, ${trigger}: after the server ended the grant the window still offers prefill (${flag} ${after[flag]}, prefillEnabled ${after.prefillEnabled})`
          );
      } finally {
        unmountAuthWindow();
        mock.timers.reset();
      }
    }
  }
  assert.deepEqual(
    wrong,
    [],
    'a guest window kept offering a grant that arrived already past its end'
  );
});
