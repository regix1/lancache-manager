import assert from 'node:assert/strict';
import test from 'node:test';
import { bindLifted, compileTree, liftConstArrow } from './transpile-module.mjs';

const serviceNames = await import(await compileTree('../src/utils/serviceDisplayName.ts'));
const liveNames = await import(
  await compileTree('../src/components/features/downloads/liveDownloadPreviews.ts')
);
const gameDetection = await import(await compileTree('../src/utils/gameDetection.ts'));

const groupDownloadsByGame = bindLifted(
  liftConstArrow('src/components/features/events/EventList.tsx', 'groupDownloadsByGame'),
  {
    getServiceFilterKey: serviceNames.getServiceFilterKey,
    getGameDisplayName: liveNames.getGameDisplayName,
    formatDownloadTitle: serviceNames.formatDownloadTitle,
    downloadGameKey: gameDetection.downloadGameKey
  }
);

test('two Xbox editions that share a title stay two groups', () => {
  const groups = groupDownloadsByGame(
    [
      { service: 'xboxlive', gameName: 'Halo', xboxAppId: '9N1', totalBytes: 20 },
      { service: 'xboxlive', gameName: 'Halo', xboxAppId: '9N2', totalBytes: 10 }
    ],
    'Unknown'
  );

  assert.equal(groups.length, 2);
  assert.deepEqual(
    groups.map((group) => group.totalBytes),
    [20, 10]
  );
});

test('one Blizzard game stays one group when its title changed', () => {
  const groups = groupDownloadsByGame(
    [
      { service: 'blizzard', gameName: 'Overwatch', battleNetAppId: 'pro', totalBytes: 10 },
      { service: 'blizzard', gameName: 'Overwatch 2', battleNetAppId: 'pro', totalBytes: 20 }
    ],
    'Unknown'
  );

  assert.equal(groups.length, 1);
  assert.equal(groups[0].count, 2);
  assert.equal(groups[0].totalBytes, 30);
});

test('keyless rows of one service form one group named by no row title', () => {
  const groups = groupDownloadsByGame(
    [
      { service: 'wsus', gameName: 'A', totalBytes: 10 },
      { service: 'wsus', gameName: 'B', totalBytes: 20 }
    ],
    'Unknown'
  );

  assert.equal(groups.length, 1);
  assert.equal(groups[0].count, 2);
  assert.notEqual(groups[0].name, 'A');
  assert.notEqual(groups[0].name, 'B');
});
