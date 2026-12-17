import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn } from './component-tree.mjs';
import { mountHistory, scanRow } from './removal-managers.mjs';

/**
 * A saved-scan delete that gets no answer in 30 s may still be done: the server takes no request
 * token for it. So the history says there was no answer, not that the delete failed, and reads the
 * list again, which shows whether the row is gone.
 */

const SCAN = scanRow('55555555-5555-4555-8555-555555555555', '2026-10-04T20:00:00Z', false);

test('a saved-scan delete nothing answers says so and reads the list again', async () => {
  const view = mountHistory();
  try {
    view.draw();
    await view.settle();
    view.reads.shift().resolve({ scans: [SCAN] });
    await view.settle();

    const row = elementsIn(view.draw()).find(
      (element) => element.props?.entry?.scanId === SCAN.scanId
    );
    row.props.onDelete();
    await view.settle();
    elementsIn(view.draw())
      .find((element) => element.type === view.ConfirmationModal)
      .props.onConfirm();
    await view.settle();

    // What `AbortSignal.timeout` makes the request reject with once its 30 s are up.
    view.deletes.shift().reject(new DOMException('The operation timed out.', 'TimeoutError'));
    await view.settle();

    assert.deepEqual(
      view.notified,
      ['common.errors.changeNoAnswer'],
      'a delete nothing answered was not told apart from a refused one'
    );
    assert.equal(
      view.reads.length,
      1,
      'the list was not read again after the delete got no answer'
    );

    // The server did the delete after all, so the read leaves the row out.
    view.reads.shift().resolve({ scans: [] });
    await view.settle();
    assert.equal(
      elementsIn(view.draw()).some(
        (element) =>
          element.props?.entry?.scanId === SCAN.scanId &&
          typeof element.props.onDelete === 'function'
      ),
      false,
      'the row the server deleted is still listed'
    );
  } finally {
    view.unmount();
  }
});
