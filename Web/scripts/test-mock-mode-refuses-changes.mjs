import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, quietConsole, turns } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, inert, withStubs } from './component-tree.mjs';
import { declaredValue, loadApi, make } from './transpile-module.mjs';

/**
 * While demo mode is on, `ApiService.getFetchOptions` refuses every request that changes something
 * on the server, and every read whose caller marks it with `startsWork`. A plain read is still sent.
 * The Steam Web API box shows both kinds: its first read is plain, its Refresh and Retry force a
 * check on the server.
 */

const STEAM_CARD = 'src/components/features/management/steam/SteamWebApiStatus.tsx';
const STEAM_STATUS = 'src/hooks/useSteamWebApiStatus.ts';
const ERROR_BLOCK = 'src/components/ui/ErrorBlock.tsx';
const IMPORT_FORM = 'src/components/features/management/data/DatabaseImportForm.tsx';
const NOTIFICATIONS = 'src/components/common/UniversalNotificationBar.tsx';
const REFUSED = /management\.sections\.settings\.mockModeActive/;

test('demo mode refuses a change and a read that starts work, and lets a plain read through', async () => {
  const api = await loadApi('mock-mode-refuses');
  const requests = [
    ...['POST', 'put', 'PATCH', 'DELETE'].map((method) => ({ method })),
    { startsWork: true }
  ];
  for (const request of requests) assert.doesNotThrow(() => api.getFetchOptions(request));

  api.mockMode = true;
  for (const request of requests) {
    assert.throws(() => api.getFetchOptions(request), REFUSED, JSON.stringify(request));
  }
  assert.doesNotThrow(() => api.getFetchOptions());
  assert.doesNotThrow(() => api.getFetchOptions({ startsWork: false }));
  const sent = api.getFetchOptions({ method: 'POST', allowedInMockMode: true });
  assert.equal(sent.method, 'POST');
  assert.equal('allowedInMockMode' in sent, false, 'the mark itself went into the fetch options');
});

test('the Steam Web API status is read in demo mode, and a forced check is not sent', async () => {
  const api = await loadApi('mock-mode-steam-status');
  const shippedFetch = globalThis.fetch;
  const sent = [];
  globalThis.fetch = async (url) => {
    sent.push(url);
    return new Response(JSON.stringify({ message: 'down' }), { status: 500 });
  };
  try {
    const { hooks, draw } = hookStore();
    const useStatus = make(STEAM_STATUS, 'useSteamWebApiStatusState', {
      ...hooks,
      ApiService: api,
      assertOk: async (response) => {
        if (!response.ok) throw new Error('down');
      },
      useAuth: () => ({
        authMode: 'authenticated',
        authenticationEnabled: true,
        accountId: 1,
        sessionId: 'session-1',
        isLoading: false
      }),
      useSignalR: () => ({ isConnected: true, on: () => undefined, off: () => undefined }),
      useReconnectRefetch: () => undefined,
      getErrorMessage: (error) => error.message
    });
    await quietConsole(async () => {
      api.mockMode = true;
      draw(useStatus);
      await turns(4);
      const read = draw(useStatus);
      assert.deepEqual(sent, ['/api/steam-api-keys/status?forceRefresh=false']);
      assert.equal(read.error, 'down');

      await read.refresh();
      assert.equal(sent.length, 1, 'demo mode sent the forced check');

      api.mockMode = false;
      await draw(useStatus).refresh();
      assert.equal(sent[1], '/api/steam-api-keys/status?forceRefresh=true');
    });
  } finally {
    globalThis.fetch = shippedFetch;
  }
});

test('Retry in the Steam Web API error box is off in demo mode and live without it', () => {
  const Button = inert('Button');
  const ErrorBlock = inert('ErrorBlock');
  const retryOff = (mockMode) => {
    const card = hookStore({ effects: false });
    const SteamWebApiStatus = make(
      STEAM_CARD,
      'SteamWebApiStatus',
      withStubs(STEAM_CARD, {
        React: { ...React, ...card.hooks },
        ...card.hooks,
        ErrorBlock,
        useTranslation: () => ({ t: (key) => key }),
        useMockMode: () => ({ mockMode }),
        useSteamWebApiStatus: () => ({
          status: null,
          loading: false,
          error: 'down',
          refresh: async () => undefined
        }),
        useAuth: () => ({ authenticationEnabled: false, isLoading: false }),
        usePicsProgress: () => ({ updateProgress: () => undefined }),
        useNotifications: () => ({}),
        useFormattedDateTime: () => ''
      })
    );
    const [box] = elementsIn(card.draw(() => SteamWebApiStatus({}))).filter(
      (element) => element.type === ErrorBlock
    );
    const block = hookStore({ effects: false });
    const ShippedErrorBlock = make(
      ERROR_BLOCK,
      'ErrorBlock',
      withStubs(ERROR_BLOCK, {
        React: { ...React, ...block.hooks },
        ...block.hooks,
        Button,
        useConnectionLost: () => false,
        useReconnectRefetch: () => undefined
      })
    );
    const [retry] = elementsIn(block.draw(() => ShippedErrorBlock(box.props))).filter(
      (element) => element.type === Button
    );
    return retry.props.disabled;
  };
  assert.equal(retryOff(true), true);
  assert.equal(retryOff(false), false);
});

test('the database import form turns Validate and Import off when its page says so', async () => {
  const { hooks, draw } = hookStore();
  const DatabaseImportForm = make(
    IMPORT_FORM,
    'DatabaseImportForm',
    withStubs(IMPORT_FORM, {
      React: { ...React, ...hooks },
      ...hooks,
      ApiService: { validateMigrationConnection: async () => ({ valid: true, recordCount: 3 }) },
      useSignalR: () => ({ on: () => undefined, off: () => undefined }),
      useTranslation: () => ({ t: (key) => key })
    })
  );
  const buttons = (disabled) => {
    const tree = draw(() => DatabaseImportForm({ onImportComplete: () => undefined, disabled }));
    return [
      'initialization.importHistorical.validate',
      'management.dataImporter.buttons.importRecords'
    ].map((label) => buttonLabeled(tree, label));
  };
  const off = (disabled) => buttons(disabled).map((button) => button.props.disabled);

  // Import waits for a connection check that passed.
  await buttons(false)[0].props.onClick();
  assert.deepEqual(off(false), [false, false]);
  assert.deepEqual(off(true), [true, true]);
});

test('the notification cards offer an admin no Cancel and no Retry in demo mode', () => {
  const mayChangeRuns = (sessionType, mockMode) =>
    declaredValue(NOTIFICATIONS, 'mayChangeRuns', { sessionType, mockMode });
  assert.equal(mayChangeRuns('admin', false), true);
  assert.equal(mayChangeRuns('admin', true), false);
  assert.equal(mayChangeRuns('user', false), false);
});
