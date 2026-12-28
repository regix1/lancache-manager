import assert from 'node:assert/strict';
import test from 'node:test';
import { advanceSeconds, quietConsole } from './component-hooks.mjs';
import { hubServer, leavePage, mountPage, sessionNamed } from './prefill-page.mjs';

/**
 * Prefill start recovery:
 * 1. After a start goes unanswered until the page gives up (or after empty GetStart answers follow
 *    unanswered polls), an answer from the server restores `isConnected` so `canStart` is enabled
 *    and the next start does not claim the connection is lost.
 * 2. When the page adopts a session discovered via GetStart while following a start and the
 *    subscribe call is refused on an open connection, the page rebuilds to re-subscribe or shows
 *    the connection box with Retry after bounded attempts.
 */

const SESSION = sessionNamed('s1', 'Active');
const NEVER = () => new Promise(() => undefined);

const buildScriptedHub = (invokeHandler) => {
  const base = hubServer();
  const scripted = { connections: [] };
  scripted.build = () => {
    const connection = base.build();
    const index = scripted.connections.length;
    connection.invoke = (method, ...args) => invokeHandler(connection, method, args, index);
    scripted.connections.push(connection);
    return connection;
  };
  return scripted;
};

const noop = () => undefined;

const waitSeconds = (t, page, seconds) => advanceSeconds(t, seconds, noop, () => page.settle());

test('retrying after a silent start gave up and empty start answers both restore connected state', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'] });
  const failures = [];

  await quietConsole(async () => {
    // Path 1: silent server until give-up (120 s), then Retry finds the active session.
    {
      let silent = false;
      let listed = [];
      const srv = buildScriptedHub((connection, method) => {
        if (silent) return NEVER();
        if (method === 'GetMySessions') return Promise.resolve(listed);
        if (method === 'OpenSessionAsync') return NEVER();
        if (method === 'SubscribeToSessionAsync') {
          connection.deliver('SessionSubscribed', SESSION);
          return Promise.resolve();
        }
        return Promise.resolve(method === 'GetStart' ? { step: null, session: null } : undefined);
      });
      const page = await mountPage(srv);
      try {
        void page.shown.createSession(() => undefined);
        await page.settle();
        silent = true;
        await waitSeconds(t, page, 130);
        assert.equal(page.shown.hubConnectFailed, true, 'precondition: silent start must give up');
        assert.equal(
          page.shown.isConnected,
          false,
          'precondition: isConnected clears during silence'
        );

        silent = false;
        listed = [SESSION];
        void page.shown.retryConnection();
        await page.settle();
        await waitSeconds(t, page, 5);

        if (
          page.shown.session?.id !== SESSION.id ||
          page.shown.isConnected !== true ||
          page.shown.canStart !== true
        ) {
          failures.push(
            `retry after give-up: expected session=${SESSION.id} isConnected=true canStart=true, got session=${page.shown.session?.id ?? null} isConnected=${page.shown.isConnected} canStart=${page.shown.canStart}`
          );
        }
      } finally {
        leavePage(page);
      }
    }

    // Path 2: two unanswered GetStart polls clear isConnected, then empty GetStart answers arrive.
    {
      let silent = false;
      const srv = buildScriptedHub((_connection, method) => {
        if (silent) return NEVER();
        if (method === 'GetMySessions') return Promise.resolve([]);
        if (method === 'OpenSessionAsync') return NEVER();
        if (method === 'GetStart') return Promise.resolve({ step: null, session: null });
        return Promise.resolve(undefined);
      });
      const page = await mountPage(srv);
      try {
        void page.shown.createSession(() => undefined);
        await page.settle();
        silent = true;
        await waitSeconds(t, page, 30);
        assert.equal(
          page.shown.isConnected,
          false,
          'precondition: two unanswered GetStart calls must clear isConnected'
        );

        silent = false;
        await waitSeconds(t, page, 20);
        assert.equal(
          page.shown.startResultLost,
          true,
          'precondition: two empty GetStart answers must show startResultLost'
        );
        if (page.shown.isConnected !== true) {
          failures.push(
            `empty GetStart answer after unanswered polls: expected isConnected=true, got isConnected=${page.shown.isConnected}`
          );
        }
      } finally {
        leavePage(page);
      }
    }
  });

  assert.deepEqual(failures, []);
});

test('a session found while following a start recovers when subscribe is refused', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'] });
  const failures = [];

  await quietConsole(async () => {
    for (const scenario of [
      { name: 'one transient refusal', maxRefusals: 1 },
      { name: 'persistent refusals', maxRefusals: 99 }
    ]) {
      let startCalls = 0;
      let made = false;
      let subscribeCalls = 0;
      let subscribeSucceeded = 0;

      const srv = buildScriptedHub((connection, method) => {
        if (method === 'GetMySessions') return Promise.resolve(made ? [SESSION] : []);
        if (method === 'GetStart') {
          startCalls += 1;
          if (startCalls === 1) {
            return Promise.resolve({
              step: 'StartingContainer',
              downloadedBytes: null,
              session: null
            });
          }
          made = true;
          return Promise.resolve({ step: null, session: SESSION });
        }
        if (method === 'SubscribeToSessionAsync') {
          subscribeCalls += 1;
          if (subscribeCalls <= scenario.maxRefusals) {
            return Promise.reject(new Error('subscribe refused'));
          }
          subscribeSucceeded += 1;
          connection.deliver('SessionSubscribed', SESSION);
          return Promise.resolve();
        }
        return Promise.resolve(undefined);
      });

      const page = await mountPage(srv);
      try {
        await waitSeconds(t, page, 60);
        if (scenario.maxRefusals === 1) {
          if (
            page.shown.session?.id !== SESSION.id ||
            subscribeCalls < 2 ||
            subscribeSucceeded < 1 ||
            page.shown.hubConnectFailed !== false
          ) {
            failures.push(
              `${scenario.name}: expected session=${SESSION.id} subscribed after retry with no box, got session=${page.shown.session?.id ?? null} subscribeCalls=${subscribeCalls} subscribeSucceeded=${subscribeSucceeded} hubConnectFailed=${page.shown.hubConnectFailed}`
            );
          }
        } else if (
          page.shown.hubConnectFailed !== true ||
          subscribeCalls < 2 ||
          subscribeCalls > 3
        ) {
          failures.push(
            `${scenario.name}: expected hubConnectFailed=true after bounded retries (2-3 attempts), got hubConnectFailed=${page.shown.hubConnectFailed} subscribeCalls=${subscribeCalls}`
          );
        }
      } finally {
        leavePage(page);
      }
    }
  });

  assert.deepEqual(failures, []);
});
