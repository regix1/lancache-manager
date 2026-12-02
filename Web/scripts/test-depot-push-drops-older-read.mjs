import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { mountProgress, running } from './pics-step.mjs';
import { reply } from './sign-out-auth-service.mjs';

/**
 * A depot crawl's progress read and its pushes race. A read sent before `DepotMappingComplete`
 * can answer after it with the server's earlier "running" snapshot; that older answer must not put
 * the finished crawl back to running, and the wait the read would have ended still ends. When the
 * page holds no progress yet, the push has nothing to write onto, so a fresh read replaces the
 * one it overtook and that read's answer is what the page shows.
 */

const completed = {
  serviceKey: 'depotMapping',
  operationId: '6d1f0c3e-2b7a-4f7e-9a51-0b8c2d4e6f10',
  success: true,
  canceled: false,
  status: 'completed',
  stageKey: 'signalr.depotMapping.finalized',
  context: {},
  percentComplete: 100,
  totalApps: 5000,
  totalBatches: 10,
  depotMappingsFound: 1300,
  error: null
};

test('a read answered after the crawl finished leaves the crawl finished and ends the wait', async () => {
  const page = mountProgress({ ...running });
  try {
    assert.equal(page.shown().isLoading, true, 'the mount read is out');
    assert.equal(page.reads.length, 1);

    page.hub.deliver('DepotMappingComplete', { ...completed });
    page.reads[0].resolve(reply(200, { ...running }));
    await turns(4);

    const shown = page.shown();
    assert.equal(shown.progress.isProcessing, false, 'the finished crawl stays finished');
    assert.equal(shown.progress.status, 'completed');
    assert.equal(shown.isLoading, false, 'the wait the dropped read owned has ended');
  } finally {
    page.unmount();
  }
});

test('a push during the first read lays onto its answer, and a push with no read out starts one', async () => {
  const page = mountProgress(null);
  try {
    page.shown();
    assert.equal(page.reads.length, 1, 'the mount read is out');

    page.hub.deliver('DepotMappingComplete', { ...completed });
    page.shown();
    assert.equal(page.reads.length, 1, 'the push joins the mount read instead of duplicating it');

    page.reads[0].resolve(reply(200, { ...running }));
    await turns(4);

    const shown = page.shown();
    assert.equal(shown.progress.isProcessing, false, 'the completion push replays over the read');
    assert.equal(shown.progress.status, 'completed');
    assert.equal(shown.progress.depotMappingsFound, 1300);
    assert.equal(shown.isLoading, false, 'the mount read ends the wait');
  } finally {
    page.unmount();
  }

  const cold = mountProgress(null);
  try {
    cold.shown();
    cold.reads[0].resolve({ ok: false });
    await turns(4);
    assert.equal(cold.shown().progress, null);

    cold.hub.deliver('DepotMappingComplete', { ...completed });
    cold.shown();
    assert.equal(
      cold.reads.length,
      2,
      'with no progress and no read out, the push sends a fresh read'
    );

    cold.reads[1].resolve(reply(200, { ...running }));
    await turns(4);

    const shown = cold.shown();
    assert.equal(shown.progress.isProcessing, false, 'the push replays over the fresh read');
    assert.equal(shown.progress.depotMappingsFound, 1300);
    assert.equal(shown.isLoading, false);
  } finally {
    cold.unmount();
  }
});
