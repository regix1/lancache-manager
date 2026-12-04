import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turn, turns } from './component-hooks.mjs';
import { createDialogHarness } from './count-dialog-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { loadApi } from './transpile-module.mjs';

/**
 * Both Count in background requests reach the server, which keeps the count, and both replies are
 * lost on the way back. Wherever the dialog's close falls among those lost replies, closing must
 * leave the kept count running. A request lost before it reached the server kept nothing, so
 * closing the dialog still stops that count.
 */

const DIALOGS = ['game', 'service'];

const CLOSES = [
  'after both replies are lost',
  'between the two lost replies',
  'before the first reply is lost'
];

const json = (status, body) =>
  new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' }
  });

/**
 * The server side of one count, reached through the browser's real API service: the start, the
 * status, "Count in background", the operations cancel route that cancels whatever it is given,
 * and the count's own stop route, which leaves a count it kept in the background running.
 */
const countServer = (operationId, { backgroundReachesServer }) => {
  const server = { kept: false, canceled: false, backgroundReplies: [] };
  server.fetch = (input, init) => {
    const method = init?.method ?? 'GET';
    const path = new URL(String(input), 'http://lancache.test').pathname;
    if (
      method === 'POST' &&
      (path.startsWith('/api/cache/count/game/named/') ||
        path.startsWith('/api/cache/count/service/'))
    ) {
      return Promise.resolve(json(202, { operationId, status: 'running', message: 'Started' }));
    }
    if (method === 'GET' && path === `/api/cache/count/${operationId}/status`) {
      return Promise.resolve(
        json(200, {
          operationId,
          isProcessing: true,
          percentComplete: 10,
          stageKey: 'signalr.gameRemove.cache.sweeping'
        })
      );
    }
    if (method === 'POST' && path === `/api/cache/count/${operationId}/background`) {
      if (backgroundReachesServer) server.kept = true;
      const reply = deferred();
      server.backgroundReplies.push(reply);
      return reply.promise;
    }
    if (method === 'POST' && path === `/api/operations/${operationId}/cancel`) {
      server.canceled = true;
      return Promise.resolve(json(200, {}));
    }
    if (method === 'POST' && path === `/api/cache/count/${operationId}/stop`) {
      if (!server.kept) server.canceled = true;
      return Promise.resolve(new Response(null, { status: 204 }));
    }
    return Promise.resolve(json(404, { error: `No route for ${method} ${path}` }));
  };
  return server;
};

const loseReply = async (server, index) => {
  while (server.backgroundReplies.length <= index) await turn();
  server.backgroundReplies[index].reject(new TypeError('Failed to fetch'));
  await turns(5);
};

const runClose = async ({ dialog, close, backgroundReachesServer, nonce }) => {
  const api = await loadApi(nonce);
  const operationId = `count-${nonce}`;
  const server = countServer(operationId, { backgroundReachesServer });
  const originalFetch = globalThis.fetch;
  globalThis.fetch = server.fetch;
  const harness = createDialogHarness(api, { dialog });
  let cleanup = harness.open();
  const closeDialog = () => {
    harness.modalProps().onClose();
    cleanup();
    cleanup = () => undefined;
  };
  try {
    await quietConsole(async () => {
      await turns(10);
      assert.equal(harness.state.backgroundableId.value, operationId, 'the count is running');

      const click = harness.clickBackground();
      if (close === 'before the first reply is lost') closeDialog();
      await loseReply(server, 0);
      if (close === 'between the two lost replies') closeDialog();
      await loseReply(server, 1);
      await click;
      if (close === 'after both replies are lost') closeDialog();
      await turns(20);
    });
  } finally {
    cleanup();
    globalThis.fetch = originalFetch;
  }
  return server;
};

test('closing the dialog after both Count in background replies were lost leaves the count the server kept running', async () => {
  for (const dialog of DIALOGS) {
    for (const close of CLOSES) {
      const server = await runClose({
        dialog,
        close,
        backgroundReachesServer: true,
        nonce: `${dialog}-kept-${CLOSES.indexOf(close)}`
      });
      assert.equal(server.kept, true, `${dialog} (${close}): the server kept the count`);
      assert.equal(
        server.canceled,
        false,
        `${dialog}: closing the dialog ${close} canceled the count the server kept in the background`
      );
    }
  }
});

test('closing the dialog after both Count in background requests were lost before the server stops the count', async () => {
  for (const dialog of DIALOGS) {
    for (const close of CLOSES) {
      const server = await runClose({
        dialog,
        close,
        backgroundReachesServer: false,
        nonce: `${dialog}-unkept-${CLOSES.indexOf(close)}`
      });
      assert.equal(
        server.canceled,
        true,
        `${dialog}: closing the dialog ${close} left running a count nobody kept`
      );
    }
  }
});
