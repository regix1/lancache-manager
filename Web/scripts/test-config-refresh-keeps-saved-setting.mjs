import assert from 'node:assert/strict';
import test from 'node:test';
import { mountConfigContext, turns } from './component-hooks.mjs';
import { answers } from './tab-page.mjs';

/**
 * A setting save (the cache delete mode here) writes the confirmed value into the shared config the
 * moment its PUT answers. A background config read (sent on a permission or nginx broadcast, or on a
 * reconnect) can be on its way at that moment, carrying what the server held before the save. Every
 * order of the three steps (the read is sent, the save lands, the read answers) must leave the saved
 * value in the config the app reads. The server here answers a read with what it held when the read
 * was sent.
 */

const ORDERS = [
  ['read sent', 'save', 'read answers'],
  ['read sent', 'read answers', 'save'],
  ['save', 'read sent', 'read answers']
];

for (const order of ORDERS) {
  test(`the saved delete mode stays in the config when the steps run: ${order.join(', ')}`, async () => {
    const { hub, requests, render, unmount } = mountConfigContext();
    const server = { ...answers()['/api/system/config'], cacheDeleteMode: 'preserve' };
    try {
      render();
      await turns(2);
      assert.equal(requests.length, 1, 'the first config read is sent');
      requests[0].resolve({ ok: true, body: { ...server } });
      await turns(4);
      assert.equal(render().props.value.config.cacheDeleteMode, 'preserve');

      let read = null;
      const steps = {
        'read sent': async () => {
          hub.deliver('DirectoryPermissionsChanged', null);
          await turns(2);
          assert.equal(requests.length, 2, 'the broadcast sends a background config read');
          read = { request: requests[1], body: { ...server } };
        },
        save: async () => {
          server.cacheDeleteMode = 'full';
          render().props.value.updateConfig({ cacheDeleteMode: 'full' });
          await turns(2);
        },
        'read answers': async () => {
          read.request.resolve({ ok: true, body: read.body });
          await turns(4);
        }
      };
      for (const step of order) await steps[step]();

      assert.equal(
        render().props.value.config.cacheDeleteMode,
        'full',
        `after ${order.join(', ')} the config shows the delete mode from before the save`
      );
    } finally {
      unmount();
    }
  });
}
