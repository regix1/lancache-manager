import assert from 'node:assert/strict';
import test from 'node:test';
import { OPERATION, completed, failReset, rereadsAfter } from './reset-readers.mjs';

/**
 * A database reset deletes Epic and Xbox mappings and cached game artwork that open pages still
 * show. The mapping catalogs read again when a reset finishes or fails after naming their tables.
 * The banners read again only when the reset cleared the artwork table: a reset of other tables
 * leaves every banner URL as it was, so nothing on screen reloads.
 */

/** The progress report of one table the reset cleared, sent before its commit. */
const cleared = (tableName) => ({
  operationId: OPERATION,
  isProcessing: true,
  percentComplete: 50,
  status: 'running',
  stageKey: 'signalr.dbReset.clearedTable',
  context: { tableName, count: 3 },
  resetTables: null
});

/** How often the catalog read itself again after `send`. */
const catalogReads = async (send) => {
  let reads = 0;
  const values = {
    updateEvent: 'EpicGameMappingsUpdated',
    refreshCatalogRef: {
      current: () => {
        reads += 1;
      }
    }
  };
  await rereadsAfter(
    {
      file: 'src/components/features/management/game-mappings/GameMappingsCatalog.tsx',
      values,
      rereads: []
    },
    send
  );
  return reads;
};

/** Whether the banners' image version moved after `send`. */
const bannerBumps = async (send) => {
  const seen = await rereadsAfter(
    {
      file: 'src/components/AppProviders.tsx',
      values: { gameImagesCleared: { current: false } },
      rereads: ['setImageCacheVersion']
    },
    send
  );
  return seen.asked.length;
};

test('an open mapping catalog reads its rows again after a reset', async () => {
  assert.ok(
    (await catalogReads((socket) => socket.deliver('EpicGameMappingsUpdated', {}))) > 0,
    'the catalog does not read again on its own update event, so the check cannot see a read'
  );
  assert.equal(
    await catalogReads((socket) => socket.deliver('DatabaseResetProgress', completed)),
    1,
    'a finished reset leaves the deleted mappings on screen'
  );
  for (const table of ['EpicGameMappings', 'XboxGameMappings']) {
    assert.equal(
      await catalogReads((socket) => failReset(socket, [table])),
      1,
      `a failed reset of ${table}, whose delete can have committed, leaves the mappings on screen`
    );
  }
  assert.equal(
    await catalogReads((socket) => failReset(socket, ['Events'])),
    0,
    'a failed reset of Events, which holds no mapping, reads the catalog again'
  );
});

test('banners read again only after a reset that cleared the artwork table', async () => {
  assert.equal(
    await bannerBumps((socket) => {
      socket.deliver('DatabaseResetProgress', cleared('GameImages'));
      socket.deliver('DatabaseResetProgress', completed);
    }),
    1,
    'a finished reset of GameImages leaves the deleted artwork in the banner list'
  );
  assert.equal(
    await bannerBumps((socket) => socket.deliver('DatabaseResetProgress', cleared('GameImages'))),
    0,
    'the banners read again on the cleared report, before the delete is committed'
  );
  assert.equal(
    await bannerBumps((socket) => {
      socket.deliver('DatabaseResetProgress', cleared('Events'));
      socket.deliver('DatabaseResetProgress', completed);
    }),
    0,
    'a finished reset of Events reloads every banner'
  );
  assert.equal(
    await bannerBumps((socket) => failReset(socket, ['GameImages'])),
    1,
    'a failed reset of GameImages, whose delete can have committed, leaves the artwork listed'
  );
  assert.equal(
    await bannerBumps((socket) => failReset(socket, ['Events'])),
    0,
    'a failed reset of Events reloads every banner'
  );
});
