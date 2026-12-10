import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn } from './component-tree.mjs';
import { datasource, drawLogStep } from './log-processing-step.mjs';

/**
 * The setup wizard's log step marks each datasource's cache and logs folders. A folder whose disk
 * is full is named as a full disk, which needs space, not as read-only, which sends the person to
 * fix ownership.
 */

const folderTooltips = (datasource) =>
  elementsIn(drawLogStep([datasource]))
    .filter((element) => element.type?.name === 'Tooltip')
    .map((element) => element.props.content);

test('a full cache or logs disk is named as a full disk on the log step', () => {
  const tooltips = folderTooltips(datasource({ cacheDiskFull: true, logsDiskFull: true }));
  assert.deepEqual(
    tooltips,
    ['errors.cache.diskFull', 'errors.cache.diskFull'],
    'a full disk was shown as a read-only folder'
  );
});

test('a read-only folder is still named read-only on the log step', () => {
  assert.deepEqual(folderTooltips(datasource({})), [
    'initialization.logProcessing.cacheReadOnly',
    'initialization.logProcessing.logsReadOnly'
  ]);
});
