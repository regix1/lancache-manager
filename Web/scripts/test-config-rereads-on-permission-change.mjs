import assert from 'node:assert/strict';
import test from 'node:test';
import { mountConfigContext, turns } from './component-hooks.mjs';
import { answers } from './tab-page.mjs';

/**
 * A datasource row read while its log folder stalled says the folder is not answering. The server announces the end
 * of a stall with DirectoryPermissionsChanged, the event it also sends when a folder's write access changes, and the
 * config carries each folder's write access too. So the config provider has to read the config again on that event,
 * or the row keeps saying "not answering" until the page is reloaded.
 */

const configWith = (logsNotAnswering) => {
  const base = answers()['/api/system/config'];
  return { ...base, dataSources: [{ ...base.dataSources[0], logsNotAnswering }] };
};

test('a permission change event makes the config provider read the config again', async () => {
  const { hub, requests, render, unmount } = mountConfigContext();
  try {
    render();
    await turns(2);
    assert.equal(requests.length, 1, 'the first load asks for the config');
    requests[0].resolve({ ok: true, body: configWith(true) });
    await turns(4);
    assert.equal(render().props.value.config.dataSources[0].logsNotAnswering, true);

    hub.deliver('DirectoryPermissionsChanged', { timestamp: new Date().toISOString() });
    await turns(2);
    assert.equal(
      requests.length,
      2,
      'DirectoryPermissionsChanged did not make the config provider ask for the config again, so a row that read' +
        ' "log folder not answering" keeps saying it after the folder answers'
    );

    requests[1].resolve({ ok: true, body: configWith(false) });
    await turns(4);
    assert.equal(render().props.value.config.dataSources[0].logsNotAnswering, false);
  } finally {
    unmount();
  }
});
