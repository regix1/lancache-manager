import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import {
  hubServer,
  leavePage,
  mountPage,
  RUN_ID,
  runningRun,
  runningSession
} from './prefill-page.mjs';
import { bindLifted, liftHookCallback } from './transpile-module.mjs';

const hookPath = 'src/components/features/prefill/hooks/usePrefillSignalR.ts';
const noop = () => undefined;

// Runs the mount-time session lookup against a connection whose subscribe call throws, and reports
// whether the connection box with Retry was shown and which errors were logged.
const showsConnectionBox = async (connectToHub) => {
  let failed = false;
  const logged = [];
  const initializeSession = bindLifted(
    liftHookCallback(hookPath, 'useCallback', "'GetMySessions'"),
    {
      initializationAttempted: { current: false },
      initGenerationRef: { current: 0 },
      acceptedConnectionRef: { current: null },
      sessionRef: { current: null },
      startStopPollingRef: { current: false },
      startFollowingRef: { current: false },
      startGenerationRef: { current: 0 },
      startEmptyCountRef: { current: 0 },
      START_CALL_TIMEOUT_MS: 10000,
      invokeWithin: (connection, method, args) => connection.invoke(method, ...args),
      stopStartTracking: noop,
      takeCreatedSession: noop,
      followStart: noop,
      setStart: noop,
      setIsCreating: noop,
      setHubConnectFailed: (value) => {
        failed = value;
      },
      setIsConnected: noop,
      setIsInitializing: noop,
      connectToHub,
      addLog: noop,
      t: (key) => key,
      HubConnectionState: { Connected: 'Connected', Disconnected: 'Disconnected' },
      getErrorMessage: (error) => String(error),
      console: {
        error: (...args) => {
          logged.push(args.join(' '));
        },
        warn: noop,
        log: noop
      }
    }
  );
  await initializeSession();
  return { failed, logged };
};

const connectionIn = (state) => {
  const connection = {
    state,
    invoked: [],
    invoke: async (name) => {
      connection.invoked.push(name);
      if (name === 'GetMySessions') {
        return [{ id: 'session-a', status: 'Active', authState: 'Authenticated' }];
      }
      throw new Error('subscribe refused');
    }
  };
  return connection;
};

test('an error from a connection that is no longer connected is an expected close, whatever its text', async () => {
  const connection = connectionIn('Disconnected');
  const { failed, logged } = await showsConnectionBox(async () => connection);
  assert.deepEqual(
    connection.invoked,
    ['GetMySessions', 'SubscribeToSessionAsync'],
    'the lookup stopped before it subscribed to the running session'
  );
  assert.deepEqual(logged, [], 'an expected close was logged as a failure');
  assert.equal(failed, false);
});

test('an error from a connection that is still connected shows the connection box', async () => {
  const connection = connectionIn('Connected');
  const { failed, logged } = await showsConnectionBox(async () => connection);
  assert.equal(logged.length, 1, `expected one logged failure, got ${JSON.stringify(logged)}`);
  assert.match(
    logged[0],
    /subscribe refused/,
    `the logged failure is not the subscribe error: ${logged[0]}`
  );
  assert.equal(failed, true);
});

test('a throw before any connection exists shows the connection box', async () => {
  const { failed, logged } = await showsConnectionBox(async () => {
    throw new Error('connect refused');
  });
  assert.equal(logged.length, 1, `expected one logged failure, got ${JSON.stringify(logged)}`);
  assert.match(
    logged[0],
    /connect refused/,
    `the logged failure is not the connect error: ${logged[0]}`
  );
  assert.equal(failed, true);
});

const NO_ANSWER = 'common.errors.changeNoAnswer';
const noAnswer = () => new DOMException('The operation timed out.', 'TimeoutError');

/**
 * The Prefill page with one run going. `list` sets what the server lists of that run, `read` and `push`
 * bring that list to the page, and `cancel` and `end` click the button and end its request with `error`,
 * after `meanwhile` ran.
 */
const pageWithRun = async (t, fields = {}) => {
  let listed = [{ ...runningRun(), ...fields }];
  t.mock.method(globalThis, 'fetch', async () => listed);
  const requests = {};
  const server = {
    ...hubServer({ listed: [{ ...runningSession(), runs: listed }] }),
    cancelRun: () => requests.cancel.promise,
    endRun: () => requests.end.promise
  };
  const page = await mountPage(server);
  t.after(() => leavePage(page));
  const click = (button, method) =>
    async function clickAndFail(error, meanwhile = async () => undefined) {
      requests[button] = deferred();
      await quietConsole(async () => {
        const clicked = page.shown[method](RUN_ID);
        await page.settle();
        await meanwhile();
        if (error) requests[button].reject(error);
        else requests[button].resolve();
        await clicked;
        await page.settle();
      });
    };
  return {
    list: (next) => {
      const [run] = listed;
      listed = [{ ...run, ...next, snapshot: { ...run.snapshot, ...next.snapshot } }];
    },
    read: async () => {
      await page.shown.refreshRuns();
      await page.settle();
    },
    push: async () => {
      page.shown.hubConnection.current.deliver('DaemonSessionUpdated', {
        ...runningSession(),
        runs: listed
      });
      await page.settle();
    },
    cancel: click('cancel', 'cancelPrefill'),
    end: click('end', 'endReconnectingRun'),
    run: () => page.shown.runs[0],
    error: () => page.shown.runErrors[RUN_ID]
  };
};

for (const way of ['read', 'push'])
  test(`the no-answer text of a cancel goes once the server shows the cancel, by ${way}`, async (t) => {
    const page = await pageWithRun(t);
    await page.cancel(noAnswer());
    assert.equal(page.error(), NO_ANSWER);
    await page[way]();
    assert.equal(page.error(), NO_ANSWER, 'a list without the cancel took the text away');
    page.list({ cancelRequested: true });
    await page[way]();
    assert.equal(page.run().cancelRequested, true);
    assert.equal(page.error(), '');
  });

test('the no-answer text of a cancel the server had accepted before the limit goes by itself', async (t) => {
  const page = await pageWithRun(t);
  await page.cancel(noAnswer(), async () => page.list({ cancelRequested: true }));
  assert.equal(page.run().cancelRequested, true, 'the page did not read the accepted cancel');
  assert.equal(page.error(), '');
});

test('the no-answer text of a cancel is over with its run', async (t) => {
  const page = await pageWithRun(t);
  await page.cancel(noAnswer());
  page.list({ snapshot: { sequence: 2, state: 'completed' } });
  await page.read();
  assert.equal(page.error(), '');
});

test('the text of a refused cancel stays beside a cancel from elsewhere', async (t) => {
  const page = await pageWithRun(t);
  await page.cancel(new Error('refused'));
  page.list({ cancelRequested: true });
  await page.read();
  assert.equal(page.error(), 'prefill.log.failedCancelPrefill');
});

test('a refusal after a cancel without an answer keeps its own text', async (t) => {
  const page = await pageWithRun(t);
  await page.cancel(noAnswer());
  await page.cancel(new Error('refused'));
  page.list({ cancelRequested: true });
  await page.read();
  assert.equal(page.error(), 'prefill.log.failedCancelPrefill');
});

test('the no-answer text of an End stays on a run that reads Canceling until an End is answered', async (t) => {
  const page = await pageWithRun(t, { cancelRequested: true, recovering: true });
  await page.end(noAnswer());
  await page.read();
  await page.push();
  assert.equal(page.run().cancelRequested, true);
  assert.equal(page.error(), NO_ANSWER);
  await page.end(null);
  assert.equal(page.error(), '');
});

test('the no-answer text of an End after a cancel without an answer stays with the cancel shown', async (t) => {
  const page = await pageWithRun(t, { recovering: true });
  await page.cancel(noAnswer());
  await page.end(noAnswer());
  page.list({ cancelRequested: true });
  await page.read();
  assert.equal(page.run().cancelRequested, true);
  assert.equal(page.error(), NO_ANSWER);
});
