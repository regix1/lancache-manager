import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { mountCorruptionPage, REMOVING } from './removal-managers.mjs';

/**
 * An admin starts Remove All on the Corruption page, the socket drops, and the session ends while it
 * is down. On reconnect the page reads the run's state to catch up, and the server refuses that read
 * because the session has ended (401 Unauthorized, or 403 Forbidden for a session that lost the
 * role). Reading again cannot get a different answer, so the page must send no further read of the
 * run. Timers the page arms are held and fired by the test, never waited on.
 */

test('the Remove All catch-up read stops once the server answers that the session has ended', async () => {
  for (const status of [401, 403]) {
    const { page, timers, render, removeAllItem, unmount } = mountCorruptionPage(() => ({
      ok: false,
      status,
      json: async () => ({})
    }));
    try {
      render();
      await turns(4);
      const item = removeAllItem();
      assert.ok(item, 'the Remove All item must be drawn');
      item.props.onClick();
      await turns(2);
      const modal = elementsIn(render()).find(
        (el) => el.type?.name === 'ConfirmationModal' && el.props.opened === true
      );
      assert.ok(modal, 'Remove All must open its confirmation dialog');
      modal.props.onConfirm();
      await turns(4);
      assert.equal(removeAllItem().props.children, REMOVING, 'Remove All must read Removing');

      page.isConnected = false;
      render();
      await turns(2);
      page.isConnected = true;
      render();
      await turns(6);
      for (let firing = 0; firing < 5; firing += 1) {
        timers.fireAll();
        await turns(6);
        render();
      }

      assert.ok(page.reads >= 1, `${status}: the reconnect must read the run's state`);
      assert.equal(
        page.reads,
        1,
        `${status}: the server refused the catch-up read because the session ended, yet the page read the run again (${page.reads} reads sent)`
      );
    } finally {
      unmount();
    }
  }
});
