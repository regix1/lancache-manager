import assert from 'node:assert/strict';
import test, { mock } from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import {
  REBUILD_AFTER_MS,
  hubServer,
  leavePage,
  mountPage,
  sessionNamed
} from './prefill-page.mjs';

/**
 * The Prefill page keeps the session it holds, and what it shows about that session, when its hub
 * connection drops and comes back.
 *
 * - A new session whose subscribe fails because the hub dropped (or the server's reply failed) is
 *   created and kept, and the reconnect subscribes it again, so the page must not go on showing
 *   "Failed to create session" over it.
 * - A held session whose status is Failed stays on screen when the server closes the connection and
 *   the page builds it again, so the page must not empty the Activity Log that explains it.
 *
 * The shipped `usePrefillSignalR` runs with its real event handlers on the shared hook runtime,
 * against a stand-in hub whose connections the test drops, reconnects and closes the way
 * `@microsoft/signalr` does. The Activity Log stands in for `PrefillContext`: `addLog` appends a
 * line and saves the log under `prefill_activity_log`, and `clearAllPrefillStorage` removes the
 * stored keys and empties the log (`clearAllPrefillStorage` in `PrefillContext.tsx`). The 10 s rebuild after a close
 * runs on a mocked `setTimeout`.
 */

// `@microsoft/signalr` rejects every open invocation when the socket closes, before it starts the
// reconnect (`dist/esm/HubConnection.js:645` runs before `:653`), so the failed subscribe always
// settles before the reconnect subscribes again. The two causes differ in when the drop comes.
for (const cause of ['the hub dropped during the subscribe', 'the server failed the subscribe']) {
  test(`a created session whose subscribe failed because ${cause} shows no create failure once the reconnect subscribes it again`, async () => {
    const firstSubscribe = Promise.withResolvers();
    const server = hubServer({
      subscribe: (count) => (count === 1 ? firstSubscribe.promise : Promise.resolve())
    });
    server.created = sessionNamed('created-session', 'Active');
    const page = await mountPage(server);
    try {
      await quietConsole(async () => {
        const connection = server.connections.at(-1);
        const creating = page.shown.createSession(() => undefined);
        await page.settle();
        assert.deepEqual(
          server.subscribed,
          ['created-session'],
          'Start never subscribed the new session'
        );

        if (cause === 'the hub dropped during the subscribe') {
          connection.drop();
          firstSubscribe.reject(
            new Error('Invocation canceled due to the underlying connection being closed.')
          );
        } else {
          firstSubscribe.reject(new Error('An unexpected error occurred invoking the method.'));
        }
        await creating;
        await page.settle();
        if (cause === 'the server failed the subscribe') {
          connection.drop();
          await page.settle();
        }

        await connection.restore();
        await page.settle();
      });

      assert.equal(
        page.shown.session?.id,
        'created-session',
        'the page let go of the created session'
      );
      assert.deepEqual(
        server.subscribed,
        ['created-session', 'created-session'],
        'the reconnect never subscribed the created session again, so the test proves nothing'
      );
      assert.equal(
        page.shown.createSessionError,
        null,
        `the page shows "${page.shown.createSessionError}" over the session the reconnect subscribed again`
      );
    } finally {
      leavePage(page);
    }
  });
}

// The session turns Failed and the server closes the connection, in either order; both end with the
// failed session on screen after the page has built the connection again.
for (const order of ['failed before the rebuild', 'failed after the rebuild']) {
  test(`a held session that turns Failed keeps its Activity Log when the hub connection is built again (${order})`, async () => {
    const server = hubServer({ listed: [sessionNamed('held-session', 'Active')] });
    const page = await mountPage(server);
    mock.timers.enable({ apis: ['setTimeout'] });
    try {
      assert.equal(page.shown.session?.id, 'held-session', 'the page never adopted the session');
      assert.ok(
        page.activityLog.length > 0,
        'the adoption wrote no log line, so the test proves nothing'
      );
      const linesBefore = [...page.activityLog];
      const turnError = async () => {
        server.listed = [sessionNamed('held-session', 'Failed')];
        server.connections.at(-1).deliver('DaemonSessionUpdated', server.listed[0]);
        await page.settle();
      };

      if (order === 'failed before the rebuild') await turnError();
      await quietConsole(async () => {
        server.connections.at(-1).closeFromServer();
        await page.settle();
        mock.timers.tick(REBUILD_AFTER_MS);
        await page.settle();
      });
      assert.equal(server.connections.length, 2, 'the page never built the connection again');
      if (order === 'failed after the rebuild') await turnError();

      assert.equal(page.shown.session?.status, 'Failed', 'the errored session is not on screen');
      const lost = linesBefore.filter((line) => !page.activityLog.includes(line));
      assert.deepEqual(
        lost,
        [],
        `the Activity Log lost ${lost.length} of its ${linesBefore.length} lines while the errored session stays on screen`
      );
    } finally {
      mock.timers.reset();
      leavePage(page);
    }
  });
}
