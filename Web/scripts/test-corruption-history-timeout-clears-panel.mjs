import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn } from './component-tree.mjs';
import { ApiError } from './failure-attempt.mjs';
import { mountHistory, scanRow } from './removal-managers.mjs';

/**
 * When deleting the current saved corruption scan times out after 30 s, the server may still
 * delete that scan either before or after the history reread lands. Either way, the history list
 * must close the confirmation dialog, remove the deleted row, and notify the parent panel via
 * `onCurrentSnapshotDeleted` so the loaded results and Remove buttons are cleared.
 */

const SCAN = scanRow('66666666-6666-4666-8666-666666666666', '2026-10-04T20:00:00Z', true);

const rowIn = (view) =>
  elementsIn(view.draw()).find(
    (element) =>
      element.props?.entry?.scanId === SCAN.scanId && typeof element.props.onDelete === 'function'
  );

const dialogIn = (view) =>
  elementsIn(view.draw()).find((element) => element.type === view.ConfirmationModal);

test('a timed-out delete of the current scan clears the parent panel in both completion orders', async () => {
  const issues = [];

  for (const order of ['deletedBeforeRead', 'deletedAfterRead']) {
    const panelTold = [];
    const view = mountHistory({
      onCurrentSnapshotDeleted: (scanId, detectionMethod) => {
        panelTold.push({ scanId, detectionMethod });
      }
    });
    try {
      view.draw();
      await view.settle();
      view.reads.shift().resolve({ scans: [SCAN] });
      await view.settle();

      rowIn(view).props.onDelete();
      await view.settle();
      dialogIn(view).props.onConfirm();
      await view.settle();

      view.deletes.shift().reject(new DOMException('The operation timed out.', 'TimeoutError'));
      await view.settle();

      if (view.reads.length !== 1) {
        issues.push(`${order}: expected 1 history reread after timeout, got ${view.reads.length}`);
        continue;
      }

      if (order === 'deletedBeforeRead') {
        view.reads.shift().resolve({ scans: [] });
        await view.settle();
      } else {
        view.reads.shift().resolve({ scans: [SCAN] });
        await view.settle();
        dialogIn(view).props.onConfirm();
        await view.settle();
        view.deletes.shift().reject(
          new ApiError({
            message: 'Corruption scan not found',
            status: 404,
            kind: 'http',
            body: {
              stageKey: 'errors.corruption.scanNotFound',
              message: 'Corruption scan not found'
            }
          })
        );
        await view.settle();
      }

      const rowStillListed = Boolean(rowIn(view));
      const dialogStillOpen = Boolean(dialogIn(view)?.props?.opened);
      if (panelTold.length !== 1) {
        issues.push(
          `${order}: panel notified ${panelTold.length} time(s) instead of once (rowStillListed=${rowStillListed}, dialogStillOpen=${dialogStillOpen})`
        );
      } else if (
        panelTold[0].scanId !== SCAN.scanId ||
        panelTold[0].detectionMethod !== SCAN.detectionMethod
      ) {
        issues.push(
          `${order}: panel notified with ${JSON.stringify(panelTold[0])} instead of ${SCAN.scanId}/${SCAN.detectionMethod}`
        );
      }
      if (rowStillListed) {
        issues.push(`${order}: deleted scan row stayed listed`);
      }
      if (dialogStillOpen) {
        issues.push(`${order}: delete confirmation dialog stayed open`);
      }
    } finally {
      view.unmount();
    }
  }

  assert.deepEqual(issues, []);
});
