import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn } from './component-tree.mjs';
import { mountHistory, scanRow } from './removal-managers.mjs';

/**
 * Deleting a saved corruption scan removes its row locally right after the DELETE succeeds. If a
 * history list fetch started before that delete is still in flight, its older answer must not put
 * the deleted row back, and retiring that read starts one replacement read so a newer scan carried
 * by the retired read is not dropped. Deleting when no read is in flight sends no extra read.
 */

const SCAN_DELETE = scanRow('11111111-1111-4111-8111-111111111111', '2026-10-04T20:00:00Z', true);

const SCAN_KEEP = scanRow('22222222-2222-4222-8222-222222222222', '2026-10-03T20:00:00Z', false);

const SCAN_NEW = scanRow('33333333-3333-4333-8333-333333333333', '2026-10-05T20:00:00Z', true);

const SCAN_IDLE_DELETE = scanRow(
  '44444444-4444-4444-8444-444444444444',
  '2026-10-02T20:00:00Z',
  false
);

test('confirmDelete retires an in-flight history read, drops stale rows, and starts one replacement read for newer rows', async () => {
  const renderedRows = (view) =>
    elementsIn(view.draw()).filter(
      (element) => element.props?.entry && typeof element.props?.onDelete === 'function'
    );

  const confirmDeleteFor = async (view, scanId) => {
    const row = renderedRows(view).find((candidate) => candidate.props.entry.scanId === scanId);
    assert.ok(row, `scan row ${scanId} rendered`);
    row.props.onDelete();
    await view.settle();

    const modal = elementsIn(view.draw()).find(
      (element) => element.type === view.ConfirmationModal
    );
    assert.ok(modal && modal.props.opened, 'confirmation modal opened for the selected scan');
    modal.props.onConfirm();
    await view.settle();

    assert.equal(view.deletes.length, 1, 'delete request sent');
    const sent = view.deletes.shift();
    assert.equal(sent.scanId, scanId);
    return sent;
  };

  // Case 1: idle delete sends no extra read; deleting while a pre-delete read is in flight
  // drops the stale answer and starts one replacement read.
  const staleView = mountHistory();
  try {
    staleView.draw();
    await staleView.settle();
    assert.equal(staleView.reads.length, 1, 'initial history read started');
    staleView.reads.shift().resolve({ scans: [SCAN_DELETE, SCAN_KEEP, SCAN_IDLE_DELETE] });
    await staleView.settle();

    // No read in flight: deleting removes the row locally and sends no extra history read.
    const idleDelete = await confirmDeleteFor(staleView, SCAN_IDLE_DELETE.scanId);
    idleDelete.resolve({ message: 'deleted' });
    await staleView.settle();
    assert.equal(staleView.reads.length, 0, 'no extra history read when none was in flight');
    assert.deepEqual(
      renderedRows(staleView).map((row) => row.props.entry.scanId),
      [SCAN_DELETE.scanId, SCAN_KEEP.scanId],
      'idle delete removed only the selected row'
    );

    // Start a second history read before deleting (e.g. a refreshKey bump).
    staleView.props.refreshKey = 1;
    staleView.draw();
    await staleView.settle();
    assert.equal(staleView.reads.length, 1, 'overlapping history read started');
    const staleRead = staleView.reads.shift();

    // Open delete confirmation for the first (newest) row and confirm it.
    const sentDelete = await confirmDeleteFor(staleView, SCAN_DELETE.scanId);
    sentDelete.resolve({ message: 'deleted' });
    await staleView.settle();

    assert.deepEqual(
      renderedRows(staleView).map((row) => row.props.entry.scanId),
      [SCAN_KEEP.scanId],
      'deleted row is removed locally'
    );
    assert.equal(
      staleView.reads.length,
      1,
      'retiring an in-flight history read starts one replacement read'
    );
    const replacementRead = staleView.reads.shift();

    // The pre-delete list fetch now answers with both scans; it must be dropped.
    staleRead.resolve({ scans: [SCAN_DELETE, SCAN_KEEP] });
    await staleView.settle();

    assert.deepEqual(
      renderedRows(staleView).map((row) => row.props.entry.scanId),
      [SCAN_KEEP.scanId],
      'stale pre-delete history answer must not restore the deleted scan row'
    );

    replacementRead.resolve({ scans: [SCAN_KEEP] });
    await staleView.settle();
    assert.deepEqual(
      renderedRows(staleView).map((row) => row.props.entry.scanId),
      [SCAN_KEEP.scanId],
      'replacement read settles on the kept scan row'
    );
  } finally {
    staleView.unmount();
  }

  // Case 2: retiring an in-flight read carrying a newer scan starts one replacement read so
  // the newer scan lands without restoring the deleted row.
  const newerView = mountHistory();
  try {
    newerView.draw();
    await newerView.settle();
    assert.equal(newerView.reads.length, 1, 'initial history read started');
    newerView.reads.shift().resolve({ scans: [SCAN_DELETE, SCAN_KEEP] });
    await newerView.settle();

    // A refreshKey bump starts an overlapping read that carries a newly finished scan.
    newerView.props.refreshKey = 1;
    newerView.draw();
    await newerView.settle();
    assert.equal(newerView.reads.length, 1, 'overlapping history read started');
    const retiredRead = newerView.reads.shift();

    const sentDelete = await confirmDeleteFor(newerView, SCAN_DELETE.scanId);
    sentDelete.resolve({ message: 'deleted' });
    await newerView.settle();

    assert.deepEqual(
      renderedRows(newerView).map((row) => row.props.entry.scanId),
      [SCAN_KEEP.scanId],
      'deleted row is removed locally right after the delete answers'
    );
    assert.equal(
      newerView.reads.length,
      1,
      'retiring an in-flight read must start exactly one replacement history read'
    );
    const replacementRead = newerView.reads.shift();

    // The retired pre-delete read answers with the newer scan and the deleted scan; it is dropped.
    retiredRead.resolve({ scans: [SCAN_NEW, SCAN_DELETE, SCAN_KEEP] });
    await newerView.settle();
    assert.deepEqual(
      renderedRows(newerView).map((row) => row.props.entry.scanId),
      [SCAN_KEEP.scanId],
      'retired read is dropped even when it carries a newer scan alongside the deleted row'
    );

    // The post-delete replacement read answers with the newer scan and the kept scan.
    replacementRead.resolve({ scans: [SCAN_NEW, SCAN_KEEP] });
    await newerView.settle();
    assert.deepEqual(
      renderedRows(newerView).map((row) => row.props.entry.scanId),
      [SCAN_NEW.scanId, SCAN_KEEP.scanId],
      'replacement read lands the newer scan without restoring the deleted row'
    );
  } finally {
    newerView.unmount();
  }
});
