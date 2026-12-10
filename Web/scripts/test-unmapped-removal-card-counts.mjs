import assert from 'node:assert/strict';
import test from 'node:test';
import {
  loadNotificationModules,
  MemoryStorage,
  moduleUrl,
  operationRunRow,
  pushRun
} from './transpile-module.mjs';
import { renderItem, textOf } from './status-word-mounts.mjs';

globalThis.localStorage = new MemoryStorage();
globalThis.sessionStorage = new MemoryStorage();
const modules = await loadNotificationModules(
  moduleUrl("export default { t: (key) => key, exists: (key) => key.startsWith('signalr.') };")
);

const unmappedRow = (id, overrides) =>
  operationRunRow(id, {
    operationType: 'unmappedFileRemoval',
    name: 'Unmapped File Removal',
    target: 'wsus',
    filesDeleted: 8,
    bytesFreed: 4096,
    ...overrides
  });

test('a reloaded Completed unmapped removal card that Keep Notifications Visible keeps draws the files and bytes from its row', () => {
  const kept = modules.applySnapshot(
    modules.createRunStoreState(),
    {
      runs: [unmappedRow('unmapped-reload', { status: 'completed', retained: false })],
      revision: 500
    },
    { keepSuccessVisible: true, localCards: [], requestSeq: 1, issuedSeq: 1, sessionId: null }
  ).next;
  const [card] = modules.deriveNotifications(kept, []);

  assert.equal(card.type, 'unmapped_file_removal');
  assert.equal(card.details.filesDeleted, 8);
  assert.equal(card.details.bytesFreed, 4096);
  const text = textOf(renderItem(card));
  assert.match(text, /common\.notifications\.cacheFilesDeleted/);
  assert.match(text, /4096 B/);
});

test('a Canceled unmapped removal card draws no count even when its row carries one', () => {
  const state = pushRun(
    modules,
    modules.createRunStoreState(),
    unmappedRow('unmapped-canceled', { status: 'canceled', retained: true })
  );
  const [card] = modules.deriveNotifications(state, []);

  assert.equal(card.status, 'canceled');
  assert.equal(card.details.filesDeleted, 8);
  assert.doesNotMatch(textOf(renderItem(card)), /common\.notifications\.cacheFilesDeleted/);
});
