import assert from 'node:assert/strict';
import test from 'node:test';
import { hookStore, turns } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { heldTimers, mountCorruptionPage, REMOVING } from './removal-managers.mjs';
import { make } from './transpile-module.mjs';

/**
 * An admin starts Remove All on the Corruption page and the socket drops while it runs, so its
 * completion event is lost. The run ends while the socket is down. On reconnect the page reads the
 * run's state once to catch up, and that one read fails (an error answer, or no answer at all).
 * Every later read says the run has ended. Remove All must leave "Removing" and give the removal
 * controls back, without the socket dropping again or the page being left. Timers the page arms
 * are held and fired by the test, never waited on.
 */

test('Remove All leaves Removing once its run has ended, though the first catch-up read after a reconnect failed', async () => {
  const failures = [
    ['an error answer', () => ({ ok: false, status: 500, json: async () => ({}) })],
    [
      'no answer',
      () => {
        throw new TypeError('Failed to fetch');
      }
    ]
  ];
  for (const [label, failedRead] of failures) {
    const { page, timers, render, removeAllItem, unmount } = mountCorruptionPage(failedRead);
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

      assert.ok(page.reads >= 1, `${label}: the reconnect must read the run's state`);
      assert.notEqual(
        removeAllItem().props.children,
        REMOVING,
        `${label}: the run has ended, but after one failed catch-up read Remove All still reads Removing (${page.reads} read(s) sent)`
      );
    } finally {
      unmount();
    }
  }
});

/**
 * The page can be left while its catch-up read is out. When that read then fails, a retry handed to
 * the page's timer hook after it has left must arm nothing, or the closed page keeps reading the
 * run's state on every tick. The page case cannot fail before a retry exists, so the shared hook a
 * retry is scheduled through is checked here: `schedule` called after unmount.
 */
test('a timeout scheduled after the component has left never fires', async () => {
  const { hooks, draw, unmount } = hookStore();
  const timers = heldTimers();
  const useTimeoutCallback = make('src/hooks/useTimeoutCallback.ts', 'useTimeoutCallback', {
    ...hooks,
    setTimeout: timers.setTimeout,
    clearTimeout: timers.clearTimeout
  });
  const schedule = draw(() => useTimeoutCallback(2000));
  unmount();

  let reads = 0;
  schedule(() => {
    reads += 1;
  });
  timers.fireAll();
  await turns(2);

  assert.equal(
    reads,
    0,
    `a retry scheduled after the page was left still ran ${reads} time(s), so the closed page sends another read`
  );
});
