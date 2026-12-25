import assert from 'node:assert/strict';
import test from 'node:test';
import { buttonLabeled, elementsIn } from './component-tree.mjs';
import { drawLogRemoval } from './removal-managers.mjs';

/**
 * Deleting a log file needs no free space and is how a full logs disk gets space back, so the
 * Delete Log File button stays available on a full logs disk, while a log removal, which writes
 * each log anew, says the disk is full instead of calling the folder read-only.
 */

const DELETE_LABEL = 'management.logRemoval.buttons.deleteLogFile';

const row = (logsWritable, logsDiskFull) => ({
  datasource: 'alpha',
  logsPath: '/logs',
  enabled: true,
  logsWritable,
  logsDiskFull,
  countFailed: false,
  serviceCounts: { steam: 12 },
  unreadableLogs: []
});

test('a full logs disk keeps Delete Log File available and names the full disk on a removal row', async () => {
  const full = await drawLogRemoval([row(false, true)]);
  const deleteButton = buttonLabeled(full, DELETE_LABEL);
  assert.ok(deleteButton, 'the Delete Log File button must be drawn');
  assert.equal(
    deleteButton.props.disabled,
    false,
    'Delete Log File was disabled on a full logs disk, though a delete frees space'
  );
  const serviceRow = elementsIn(full).find((element) => element.type?.name === 'ServiceRow');
  assert.equal(
    serviceRow?.props.clearTooltip,
    'errors.cache.diskFull',
    'a log removal row on a full logs disk must say the disk is full, not that the folder is read-only'
  );
});

test('a read-only logs folder still disables Delete Log File', async () => {
  const denied = await drawLogRemoval([row(false, false)]);
  assert.equal(buttonLabeled(denied, DELETE_LABEL)?.props.disabled, true);
  assert.equal(
    elementsIn(denied).find((element) => element.type?.name === 'ServiceRow')?.props.clearTooltip,
    'management.directoryNotice.logsReadOnlyTitle'
  );
});
