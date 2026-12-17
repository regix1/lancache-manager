import assert from 'node:assert/strict';
import test from 'node:test';
import { mountConfigContext, quietConsole, turns } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { serverSends } from './live-refetch-harness.mjs';
import { answers } from './tab-page.mjs';

/**
 * Verifies the live nginx reopen config refresh contract:
 * 1. The event broadcast by StoreDatasourceAvailability causes ConfigProvider to re-read
 *    GET /api/system/config without a page reload.
 * 2. A refresh started while the first config load is still running never discards the first
 *    load's good answer and never replaces it with StartupErrorCard if the refresh fails.
 * 3. After a failed first load shows StartupErrorCard, a reconnect refetch recovers the app.
 */

const makeConfig = (datasourceOverrides = {}) => {
  const base = answers()['/api/system/config'];
  return {
    ...base,
    dataSources: [
      {
        ...base.dataSources[0],
        layout: 'monolithic',
        nginxReopenAvailable: false,
        nginxReopenRequirement: 'unknown',
        nginxReopenCheckOnAction: true,
        nginxReopenHint: null,
        ...datasourceOverrides
      }
    ]
  };
};

test('server nginx reopen event triggers a config refetch and updates the rendered config', async () => {
  const sent = serverSends(
    'Infrastructure/Services/Logs/NginxLogRotationService.cs',
    'StoreDatasourceAvailability'
  );
  assert.equal(sent.length, 1, 'StoreDatasourceAvailability sends one SignalR event');
  const [eventName, body] = sent[0];
  assert.equal(body, null, 'the config-changed event carries no payload');

  const { hub, requests, render, unmount } = mountConfigContext();
  try {
    render();
    await turns(2);
    assert.equal(requests.length, 1, 'initial mount requests /api/system/config');
    assert.equal(requests[0].url, '/api/system/config');

    requests[0].resolve({ ok: true, body: makeConfig() });
    await turns(4);

    const initial = render();
    assert.equal(initial.type, 'ConfigContext.Provider');
    assert.equal(initial.props.value.config.dataSources[0].nginxReopenHint, null);
    assert.equal(initial.props.value.config.dataSources[0].nginxReopenCheckOnAction, true);

    hub.deliver(eventName, body);
    await turns(2);
    assert.equal(requests.length, 2, `${eventName} must request /api/system/config again`);
    assert.equal(requests[1].url, '/api/system/config');

    requests[1].resolve({
      ok: true,
      body: makeConfig({
        nginxReopenAvailable: false,
        nginxReopenRequirement: 'required',
        nginxReopenCheckOnAction: false,
        nginxReopenHint: 'useLinuxManager'
      })
    });
    await turns(4);

    const updated = render();
    assert.equal(updated.type, 'ConfigContext.Provider');
    assert.equal(updated.props.value.config.dataSources[0].nginxReopenHint, 'useLinuxManager');
    assert.equal(updated.props.value.config.dataSources[0].nginxReopenCheckOnAction, false);
    assert.equal(updated.props.value.config.dataSources[0].nginxReopenRequirement, 'required');
  } finally {
    unmount();
  }
});

test('a refresh started during the first config load that fails afterward keeps the first answer', async () => {
  await quietConsole(async () => {
    const { requests, render, reconnect, unmount } = mountConfigContext();
    try {
      render();
      await turns(2);
      assert.equal(requests.length, 1, 'initial load is in flight');

      // Start a refresh (via the reconnect path) while the first load has not answered yet.
      await reconnect();

      // The first load answers well BEFORE the refresh fails.
      const firstAnswer = makeConfig();
      requests[0].resolve({ ok: true, body: firstAnswer });
      await turns(4);

      assert.equal(requests.length, 2, 'refresh request ran');
      requests[1].reject(new Error('refresh failed'));
      await turns(4);

      const rendered = render();
      assert.equal(
        rendered.type,
        'ConfigContext.Provider',
        'the first load answer must stay rendered instead of StartupErrorCard'
      );
      assert.equal(
        elementsIn(rendered).some((element) => element.type === 'StartupErrorCard'),
        false
      );
      assert.deepEqual(rendered.props.value.config, firstAnswer);
    } finally {
      unmount();
    }
  });
});

test('a reconnect refetch after a failed first load recovers from StartupErrorCard', async () => {
  await quietConsole(async () => {
    const { requests, render, reconnect, unmount } = mountConfigContext();
    try {
      render();
      await turns(2);
      assert.equal(requests.length, 1);

      requests[0].reject(new Error('backend unavailable'));
      await turns(4);

      const failed = render();
      assert.equal(failed.type, 'StartupErrorCard');

      await reconnect();
      assert.equal(requests.length, 2, 'connect refetch runs while StartupErrorCard is up');

      const recoveredAnswer = makeConfig();
      requests[1].resolve({ ok: true, body: recoveredAnswer });
      await turns(4);

      const recovered = render();
      assert.equal(recovered.type, 'ConfigContext.Provider');
      assert.deepEqual(recovered.props.value.config, recoveredAnswer);
    } finally {
      unmount();
    }
  });
});
