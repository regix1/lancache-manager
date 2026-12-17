import assert from 'node:assert/strict';
import test from 'node:test';
import { mountConfigContext, turns } from './component-hooks.mjs';
import { answers } from './tab-page.mjs';

/**
 * When a setting save runs updateConfig while a broadcast config refresh is still in flight,
 * retiring the stale refresh must not drop the broadcast's changes (such as a mount stall clearing):
 * ConfigProvider sends a replacement refresh once the save is applied, and when no refresh is in
 * flight updateConfig sends no extra request.
 */

test('updateConfig retires an in-flight refresh and starts a replacement refresh that keeps both changes', async () => {
  const { hub, requests, render, unmount } = mountConfigContext();
  const base = answers()['/api/system/config'];
  const makeConfig = (cacheDeleteMode, logsNotAnswering) => ({
    ...base,
    cacheDeleteMode,
    dataSources: [
      {
        ...base.dataSources[0],
        logsNotAnswering
      }
    ]
  });

  try {
    render();
    await turns(2);
    assert.equal(requests.length, 1);
    requests[0].resolve({ ok: true, body: makeConfig('preserve', true) });
    await turns(4);
    assert.equal(render().props.value.config.cacheDeleteMode, 'preserve');
    assert.equal(render().props.value.config.dataSources[0].logsNotAnswering, true);

    // No refresh in flight: a local patch sends no extra /api/system/config read.
    render().props.value.updateConfig({ cacheDeleteMode: 'rsync' });
    await turns(2);
    assert.equal(requests.length, 1, 'no extra refresh when none was in flight');
    assert.equal(render().props.value.config.cacheDeleteMode, 'rsync');

    // A broadcast starts a background refresh whose answer carries the cleared stall and pre-save mode.
    hub.deliver('DirectoryPermissionsChanged', null);
    await turns(2);
    assert.equal(requests.length, 2, 'broadcast starts a background refresh');

    // Saving a new mode while that refresh is in flight retires request 2 and triggers a replacement.
    render().props.value.updateConfig({ cacheDeleteMode: 'full' });
    await turns(2);
    assert.equal(
      requests.length,
      3,
      'retiring an in-flight refresh starts a replacement refresh so broadcast updates are not lost'
    );

    // The stale pre-save read answers first and is dropped.
    requests[1].resolve({ ok: true, body: makeConfig('rsync', false) });
    await turns(4);
    assert.equal(render().props.value.config.cacheDeleteMode, 'full');

    // The replacement post-save read answers with both the saved mode and the cleared stall.
    requests[2].resolve({ ok: true, body: makeConfig('full', false) });
    await turns(4);
    assert.equal(render().props.value.config.cacheDeleteMode, 'full');
    assert.equal(render().props.value.config.dataSources[0].logsNotAnswering, false);
  } finally {
    unmount();
  }
});
