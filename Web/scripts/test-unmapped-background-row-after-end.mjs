import assert from 'node:assert/strict';
import test from 'node:test';
import { notice, renderItem, textOf } from './status-word-mounts.mjs';

test('a scoped unmapped removal kept in the background still names its service after it completes', () => {
  const completed = renderItem({
    ...notice('unmapped-background-done'),
    type: 'unmapped_file_removal',
    controlOnly: true,
    status: 'completed',
    detailMessage: 'Wsus',
    details: { operationId: 'u4', service: 'wsus', filesDeleted: 6, bytesFreed: 4096 }
  });

  assert.match(textOf(completed), /Wsus/);
  assert.match(textOf(completed), /common\.notifications\.cacheFilesDeleted/);
});
