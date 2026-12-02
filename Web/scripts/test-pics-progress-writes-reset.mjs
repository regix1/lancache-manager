import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { mountProgress, running } from './pics-step.mjs';

/**
 * Each progress read must record only pushes that arrive after that read starts. Reusing a prior
 * read's push queue across overlapping reads or after `dropProgressReads` replays older progress
 * events onto a newer server snapshot.
 */

const answer = (body) => ({ ok: true, json: async () => body });

test('overlapping and post-drop progress reads do not replay older pushes onto a newer snapshot', async () => {
  const overlapping = mountProgress({ ...running });
  try {
    overlapping.shown();
    assert.equal(overlapping.reads.length, 1);

    overlapping.hub.deliver('DepotMappingProgress', {
      status: 'running',
      percentComplete: 45,
      processedApps: 2250,
      totalApps: 5000,
      processedBatches: 5,
      totalBatches: 10,
      depotMappingsFound: 1250
    });

    const refresh = overlapping.shown().refreshProgress();
    assert.equal(overlapping.reads.length, 2);

    overlapping.reads[1].resolve(
      answer({
        ...running,
        progressPercent: 80,
        processedApps: 4000,
        processedBatches: 8,
        depotMappingsFound: 1600
      })
    );
    await refresh;
    await turns(4);

    const shown = overlapping.shown();
    assert.equal(
      shown.progress.progressPercent,
      80,
      'newer read snapshot must not be overwritten by a push that arrived before the read started'
    );
    assert.equal(shown.progress.processedApps, 4000);
  } finally {
    overlapping.unmount();
  }

  const afterDrop = mountProgress({ ...running });
  try {
    afterDrop.shown();
    assert.equal(afterDrop.reads.length, 1);

    afterDrop.shown().dropProgressReads();
    afterDrop.hub.deliver('DepotMappingProgress', {
      status: 'running',
      percentComplete: 30,
      processedApps: 1500,
      totalApps: 5000,
      processedBatches: 3,
      totalBatches: 10,
      depotMappingsFound: 1100
    });

    const refresh = afterDrop.shown().refreshProgress();
    assert.equal(afterDrop.reads.length, 2);

    afterDrop.reads[1].resolve(
      answer({
        ...running,
        progressPercent: 90,
        processedApps: 4500,
        processedBatches: 9,
        depotMappingsFound: 1800
      })
    );
    await refresh;
    await turns(4);

    const shown = afterDrop.shown();
    assert.equal(
      shown.progress.progressPercent,
      90,
      'a read started after dropProgressReads must not replay pushes received while no read was out'
    );
    assert.equal(shown.progress.processedApps, 4500);
  } finally {
    afterDrop.unmount();
  }
});
