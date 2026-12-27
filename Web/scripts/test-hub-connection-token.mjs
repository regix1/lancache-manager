import assert from 'node:assert/strict';
import test from 'node:test';
import { HttpTransportType, HubConnectionBuilder, LogLevel } from '@microsoft/signalr';
import { compileToUrl, loadApi, moduleUrl } from './transpile-module.mjs';

const origin = 'http://lancache.test';
const record = String.fromCharCode(30);

// Answers in place of the server: a new token for each request, and as much of the hub protocol over
// long polling as one connection needs.
const hubServer = () => {
  const requests = [];
  let tokens = 0;
  let polls = 0;
  const answer = async (address, { method, headers, signal } = {}) => {
    const path = new URL(address).pathname;
    if (path === '/api/auth/hub-token') {
      tokens += 1;
      return Response.json({ token: `token-${tokens}` });
    }
    requests.push({ method, path, headers: new Headers(headers) });
    if (path.endsWith('/negotiate')) {
      polls = 0;
      return Response.json({
        connectionId: 'connection',
        connectionToken: 'connection-token',
        negotiateVersion: 1,
        availableTransports: [{ transport: 'LongPolling', transferFormats: ['Text'] }]
      });
    }
    if (method === 'GET') {
      polls += 1;
      if (polls === 2) return new Response(`{}${record}`);
      if (polls > 2) {
        await new Promise((resolve, reject) => {
          signal.addEventListener('abort', () => reject(signal.reason), { once: true });
        });
      }
    }
    return new Response('');
  };
  return { answer, requests, tokensGiven: () => tokens };
};

test('every connect asks for a token and sends it beside the password of a proxy', async (t) => {
  const { answer, requests, tokensGiven } = hubServer();
  t.mock.method(globalThis, 'fetch', answer);
  globalThis.hubConnectionApi = await loadApi('hub-connection-token');
  t.after(() => delete globalThis.hubConnectionApi);
  const { hubConnectionOptions } = await import(
    await compileToUrl('../src/services/hubConnection.ts', {
      '@microsoft/signalr': import.meta.resolve('@microsoft/signalr'),
      './api.service': moduleUrl('export default globalThis.hubConnectionApi;'),
      '@utils/constants': moduleUrl(`export const API_BASE = '${origin}/api';`),
      '@utils/saveQueue': moduleUrl('export const SAVE_TIMEOUT_MS = 5000;')
    })
  );
  const connection = new HubConnectionBuilder()
    .withUrl(`${origin}/hubs/downloads`, {
      ...hubConnectionOptions,
      transport: HttpTransportType.LongPolling
    })
    .configureLogging(LogLevel.None)
    .build();

  for (const token of ['token-1', 'token-2']) {
    requests.length = 0;
    await connection.start();
    await connection.stop();

    assert.deepEqual(
      [...new Set(requests.map((request) => request.method))].sort(),
      ['DELETE', 'GET', 'POST'],
      'the connection did not poll'
    );
    for (const { method, path, headers } of requests) {
      assert.equal(headers.get('X-Hub-Token'), token, `${method} ${path} came without its token`);
      assert.equal(
        headers.get('Authorization'),
        null,
        `${method} ${path} replaces the password the browser sends to a proxy`
      );
    }
  }
  assert.equal(tokensGiven(), 2, 'a connect did not ask for a token of its own');
});
