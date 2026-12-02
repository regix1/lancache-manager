import assert from 'node:assert/strict';
import { mock, test } from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import {
  REBUILD_AFTER_MS,
  hubServer,
  leavePage,
  mountPage,
  sessionNamed
} from './prefill-page.mjs';

/**
 * A held prefill session can end in an error or be terminated while the page's socket is down, so
 * the push that says so never arrives. The connection the page builds again lists the session with
 * its new status; the page shows the session with that status and keeps its Activity Log, instead
 * of going on as if it were still active.
 */

for (const status of ['Error', 'Terminated']) {
  test(`a held session the rebuilt connection lists as ${status} is shown as ${status}`, async () => {
    const server = hubServer({ listed: [sessionNamed('held-session', 'Active')] });
    const page = await mountPage(server);
    mock.timers.enable({ apis: ['setTimeout'] });
    try {
      assert.equal(page.shown.session?.status, 'Active', 'the page never adopted the session');
      const linesBefore = [...page.activityLog];

      server.listed = [sessionNamed('held-session', status)];
      await quietConsole(async () => {
        server.connections.at(-1).closeFromServer();
        await page.settle();
        mock.timers.tick(REBUILD_AFTER_MS);
        await page.settle();
      });
      assert.equal(server.connections.length, 2, 'the page never built the connection again');

      assert.equal(page.shown.session?.id, 'held-session', 'the listed session was dropped');
      assert.equal(page.shown.session?.status, status, 'the page still shows the old status');
      assert.deepEqual(
        linesBefore.filter((line) => !page.activityLog.includes(line)),
        [],
        'the Activity Log lost lines'
      );
    } finally {
      mock.timers.reset();
      leavePage(page);
    }
  });
}
