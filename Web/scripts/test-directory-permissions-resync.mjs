import assert from 'node:assert/strict';
import test from 'node:test';
import { createComponent, reactUrl } from './component-hooks.mjs';
import { compileToUrl, moduleUrl } from './transpile-module.mjs';

/**
 * These permissions decide whether a write is offered at all, and the only thing that moves them is
 * a DirectoryPermissionsChanged that a disconnected client never receives. So the hook is run for
 * real here - compiled and driven through a sequence of renders with a stub server behind it -
 * across the three sequences that matter: a mount into a live socket, which must fetch once and
 * only once; a mount before the socket came up, whose fetch missed the subscription window; and a
 * drop, a change made server-side while it was down, and the recovery that has to notice.
 */

/**
 * The connection flag the caller reads is swapped between renders, so the hook sees a transition.
 * A data-URL module cannot close over anything here, so the flag travels on the global.
 */
const signalRStubUrl = moduleUrl(`
const on = () => {};
const off = () => {};
export const useSignalR = () => ({ on, off, isConnected: globalThis.__socketLive });
`);

const apiStubUrl = moduleUrl(`
export default { getFetchOptions: (options) => options ?? {} };
`);
const apiErrorStubUrl = moduleUrl(`export const assertOk = async () => {};`);
const i18nStubUrl = moduleUrl(`export default { t: (key) => key };`);

const reconnectUrl = await compileToUrl('../src/hooks/useReconnectRefetch.ts', {
  react: reactUrl
});

const { useDirectoryPermissions } = await import(
  await compileToUrl('../src/hooks/useDirectoryPermissions.ts', {
    react: reactUrl,
    '@services/api.service': apiStubUrl,
    '@services/apiError': apiErrorStubUrl,
    '@contexts/SignalRContext/useSignalR': signalRStubUrl,
    '@hooks/useReconnectRefetch': reconnectUrl,
    '@/i18n': i18nStubUrl
  })
);

/** What the stub server currently answers with, and how many times it has been asked. */
const startServer = (cacheWritable) => {
  const server = { cacheWritable, requests: 0 };
  globalThis.fetch = async () => {
    server.requests += 1;
    return {
      ok: true,
      json: async () => ({
        logs: { readOnly: false, exists: true, writable: true, path: '/logs' },
        cache: { readOnly: false, exists: true, writable: server.cacheWritable, path: '/cache' },
        dockerSocket: { available: true }
      })
    };
  };
  return server;
};

/** Lets the fetch promise chain inside the hook settle before the next render reads its state. */
const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

const mount = (connectedAtMount) => {
  globalThis.__socketLive = connectedAtMount;
  const component = createComponent();
  let permissions = null;
  const render = (isConnected) => {
    globalThis.__socketLive = isConnected;
    permissions = component.render(() => useDirectoryPermissions());
    return permissions;
  };
  render(connectedAtMount);
  return { render, read: () => permissions };
};

test('a mount into a live socket asks once, not twice', async () => {
  const server = startServer(true);
  const caller = mount(true);
  await settle();

  assert.equal(server.requests, 1, 'the mount fetch already had the subscription up');
  assert.equal(caller.render(true).cacheWritable, true);
  assert.equal(server.requests, 1, 'a re-render at the same connection state asks nothing');
});

test('a socket that comes up after the mount fetch replaces what that fetch could have missed', async () => {
  const server = startServer(false);
  const caller = mount(false);
  await settle();

  assert.equal(server.requests, 1, 'the mount fetch runs whether or not the socket is up');

  // The change lands in the window between that fetch and the subscription going live, which is
  // exactly the window no event covers.
  server.cacheWritable = true;

  caller.render(true);
  await settle();

  assert.equal(server.requests, 2);
  assert.equal(caller.render(true).cacheWritable, true, 'the write is offered again');
});

test('a drop, a change made while it was down, and the recovery that notices', async () => {
  const server = startServer(true);
  const caller = mount(true);
  await settle();
  assert.equal(caller.render(true).cacheWritable, true);

  caller.render(false);
  await settle();
  assert.equal(server.requests, 1, 'a drop asks for nothing');

  // The cache directory is remounted read-only while this client cannot hear about it.
  server.cacheWritable = false;

  caller.render(true);
  await settle();

  assert.equal(server.requests, 2);
  assert.equal(
    caller.render(true).cacheWritable,
    false,
    'a write offered here starts and then fails server-side'
  );
});
