import assert from 'node:assert/strict';
import test from 'node:test';
import { bindLifted, liftHookCallback } from './transpile-module.mjs';

const hookPath = 'src/components/features/prefill/hooks/usePrefillSignalR.ts';
const noop = () => undefined;

// Runs the shipped createSession against a connection whose OpenSessionAsync call throws, after
// leaving the connection in `stateAfterThrow`, and reports what the page and the notice bar got.
const createWithFailingOpen = async (stateAfterThrow) => {
  const shown = [];
  const notified = [];
  const errorsLogged = [];
  const connection = {
    state: 'Connected',
    invoke: async () => {
      connection.state = stateAfterThrow;
      throw new Error('open failed');
    }
  };
  const create = bindLifted(liftHookCallback(hookPath, 'useCallback', "'OpenSessionAsync'"), {
    addLog: (type, message) => {
      if (type === 'error') errorsLogged.push(message);
    },
    t: (key) => key,
    ApiService: { mockMode: false },
    setHubConnectFailed: noop,
    setSession: noop,
    setTimeRemaining: noop,
    setIsLoggedIn: noop,
    formatTimeRemaining: (seconds) => `${seconds}s`,
    serviceId: 'steam',
    serviceNameKey: 'steam',
    setIsCreating: noop,
    setCreateSessionError: (message) => shown.push(message),
    setCreateSessionErrorRetryable: noop,
    NON_RETRYABLE_CREATE_STAGE_KEYS: new Set([
      'errors.prefill.banned',
      'errors.prefill.accessEnded',
      'errors.prefill.sessionStopped'
    ]),
    setStart: noop,
    setStartResultLost: noop,
    startGenerationRef: { current: 0 },
    startFollowingRef: { current: false },
    startStopPollingRef: { current: false },
    startEmptyCountRef: { current: 0 },
    followStart: noop,
    stopStartTracking: noop,
    takeCreatedSession: async () => undefined,
    acceptedConnectionRef: { current: null },
    hubConnection: { current: connection },
    connectToHub: async () => null,
    notifyError: (message) => notified.push(message),
    HubConnectionState: { Connected: 'Connected' }
  });
  await create(noop);
  return { shown, notified, errorsLogged };
};

test('a hub drop during the create raises no create failure, on the page or in the notice bar', async () => {
  const { shown, notified, errorsLogged } = await createWithFailingOpen('Reconnecting');
  assert.deepEqual(shown, [null], 'the page was given a create failure for a dropped hub');
  assert.deepEqual(notified, [], 'a create failure was notified for a dropped hub');
  assert.deepEqual(errorsLogged, [], 'a create failure was logged for a dropped hub');
});

test('a create that fails on a live connection still shows and notifies the failure', async () => {
  const { shown, notified, errorsLogged } = await createWithFailingOpen('Connected');
  assert.deepEqual(shown, [null, 'prefill.errors.failedCreateSession']);
  assert.deepEqual(notified, ['prefill.errors.failedCreateSession']);
  assert.deepEqual(errorsLogged, ['prefill.errors.failedCreateSession']);
});
