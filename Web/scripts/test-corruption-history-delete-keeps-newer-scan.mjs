import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn } from './component-tree.mjs';
import { mountHistory, scanRow } from './removal-managers.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * A history read can be in flight when a delete of a saved scan answers: a scan finished and bumped
 * refreshKey, or a reconnect resync ran, while the confirm dialog was open. That read carries the
 * newer scan. Whatever order the delete, that read and any later read answer in, the list ends with
 * the newer scan on it and without the deleted one.
 */

const DELETED_ID = '11111111-1111-4111-8111-111111111111';
const KEPT_ID = '22222222-2222-4222-8222-222222222222';
const NEWER_ID = '33333333-3333-4333-8333-333333333333';

const kept = scanRow(KEPT_ID, '2026-10-03T20:00:00Z', false);
// What the server holds when the page first opens.
const FIRST_LIST = { scans: [scanRow(DELETED_ID, '2026-10-04T20:00:00Z', true), kept] };
// What the server held when the in-flight read was answered: the newer scan had been saved.
const BEFORE_DELETE = {
  scans: [
    scanRow(NEWER_ID, '2026-10-05T20:00:00Z', true),
    scanRow(DELETED_ID, '2026-10-04T20:00:00Z', false),
    kept
  ]
};
// What the server holds once the delete is done.
const AFTER_DELETE = { scans: [scanRow(NEWER_ID, '2026-10-05T20:00:00Z', true), kept] };

test('a saved-scan delete that answers while a history read runs keeps the newer scan that read carried', async () => {
  const wrong = [];

  for (const order of ordersOf(['answerDelete', 'answerInFlightRead', 'answerLaterReads'])) {
    const view = mountHistory();
    const rows = () =>
      elementsIn(view.draw()).filter(
        (element) => element.props?.entry && typeof element.props?.onDelete === 'function'
      );
    let deleteAnswered = false;
    const answerLaterReads = async () => {
      while (view.reads.length > 0) {
        view.reads.shift().resolve(deleteAnswered ? AFTER_DELETE : BEFORE_DELETE);
        await view.settle();
      }
    };

    try {
      view.draw();
      await view.settle();
      assert.equal(view.reads.length, 1, 'the first history read started');
      view.reads.shift().resolve(FIRST_LIST);
      await view.settle();

      // A finished scan bumps refreshKey; its read stays in flight.
      view.props.refreshKey = 1;
      view.draw();
      await view.settle();
      assert.equal(view.reads.length, 1, 'the refreshKey bump started a history read');
      const inFlightRead = view.reads.shift();

      const toDelete = rows().find((row) => row.props.entry.scanId === DELETED_ID);
      assert.ok(toDelete, 'the scan to delete is on the list');
      toDelete.props.onDelete();
      await view.settle();
      const modal = elementsIn(view.draw()).find(
        (element) => element.type === view.ConfirmationModal
      );
      assert.ok(modal?.props.opened, 'the delete confirmation opened');
      modal.props.onConfirm();
      await view.settle();
      assert.equal(view.deletes.length, 1, 'the delete was sent');
      const sentDelete = view.deletes.shift();
      assert.equal(sentDelete.scanId, DELETED_ID);

      for (const step of order) {
        if (step === 'answerDelete') {
          deleteAnswered = true;
          sentDelete.resolve({ message: 'deleted' });
          await view.settle();
        } else if (step === 'answerInFlightRead') {
          inFlightRead.resolve(BEFORE_DELETE);
          await view.settle();
        } else {
          await answerLaterReads();
        }
      }
      await answerLaterReads();

      const shown = rows().map((row) => row.props.entry.scanId);
      if (JSON.stringify(shown) !== JSON.stringify([NEWER_ID, KEPT_ID])) {
        wrong.push(`${order.join(' -> ')}: list shows ${JSON.stringify(shown)}`);
      }
    } finally {
      view.unmount();
    }
  }

  assert.deepEqual(
    wrong,
    [],
    `after the delete the list must show the newer scan ${NEWER_ID} and the kept scan, but: ${wrong.join('; ')}`
  );
});
