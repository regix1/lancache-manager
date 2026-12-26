import assert from 'node:assert/strict';
import { countReads } from './live-refetch-harness.mjs';
import { browserTest } from './transpile-module.mjs';

/**
 * The end of a Cache Size scan is told to every open page, a guest's too, but only an account may
 * read the new size. An account's page reads it again; a guest's page sends no request, because the
 * server would refuse it. Needs a build and `PLAYWRIGHT_PATH`.
 */

const SIZE = '/api/cache/size';

browserTest('a guest does not read the cache size when a scan ends', async (browser) => {
  const readsAfterScan = async (guest) => {
    const { after } = await countReads(browser, {
      tab: 'dashboard',
      shown: 'button[aria-label="Time Range"]',
      path: SIZE,
      answer: { available: false },
      guest,
      act: (hub) => hub.send('CacheScanComplete', {})
    });
    return after;
  };
  assert.equal(await readsAfterScan(false), 1, "an account's page does not read the new size once");
  assert.equal(
    await readsAfterScan(true),
    0,
    `a guest's page asks for ${SIZE}, which the server refuses`
  );
});
