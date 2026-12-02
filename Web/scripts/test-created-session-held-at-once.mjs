import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { hubServer, leavePage, mountPage, sessionNamed } from './prefill-page.mjs';

/**
 * The page's event handlers match every session event against the session the page holds. A
 * session Start just created is the held one from the moment the server hands it back, so an event
 * for it that arrives before the page draws again (while the subscribe is still on its way) is
 * that session's event, not a stranger's.
 */

test('an event for a just-created session is taken before the page draws again', async () => {
  const subscribe = deferred();
  const server = hubServer({ subscribe: () => subscribe.promise });
  server.created = sessionNamed('created-session', 'Active');
  const page = await mountPage(server);
  try {
    assert.equal(page.shown.session, null, 'the page started with a session');
    const creating = page.shown.createSession(() => undefined);
    await turns(4);
    assert.deepEqual(server.subscribed, ['created-session'], 'the subscribe is not out');

    server.connections.at(-1).deliver('SessionEnded', {
      sessionId: 'created-session',
      reasonKey: 'prefill.reasons.stopped'
    });
    await page.settle();
    assert.equal(
      page.shown.session,
      null,
      'the end of the created session was taken for another session'
    );

    subscribe.resolve();
    await creating;
  } finally {
    leavePage(page);
  }
});
