import assert from 'node:assert/strict';
import test from 'node:test';
import { bindLifted, liftHookCallback } from './transpile-module.mjs';

/**
 * Prefill page: a "Clear temp cache" the daemon refuses (it is reading app details for the game
 * picker) answers the hub call with a failed result, not a thrown error. The Activity Log shows that
 * refusal as a failure and never says the temporary cache was cleared, since nothing was deleted.
 *
 * The shipped command handler is lifted from the page and run on a stand-in session and hub.
 */

const PANEL = 'src/components/features/prefill/PrefillPanel.tsx';

test('a refused Clear temp cache is logged as a failure, not as cleared', async () => {
  const logs = [];
  const hubCalls = [];
  const session = { id: 'session-1', status: 'Active' };
  const signalR = {
    session,
    timeRemaining: 600,
    isPrefillActive: false,
    runs: [],
    canStart: true,
    hubConnection: {
      current: {
        invoke: (method) => {
          hubCalls.push(method);
          // The hub's answer to the daemon's refusal: a failed result that carries the refusal's key.
          return Promise.resolve({
            success: false,
            message: null,
            stageKey: 'errors.prefill.cacheInUse'
          });
        }
      }
    }
  };
  const executeCommand = bindLifted(
    liftHookCallback(PANEL, 'useCallback', "case 'clear-temp'"),
    {
      signalR,
      hubCommandTurnRef: { current: Promise.resolve() },
      takeTurn: (turnRef, send) => {
        const turn = turnRef.current.then(send);
        turnRef.current = turn.then(
          () => undefined,
          () => undefined
        );
        return turn;
      },
      addLog: (type, message) => logs.push({ type, message }),
      t: (key) => key,
      setIsExecuting: () => undefined,
      getErrorMessage: (error) => error.message
    },
    {},
    () => () => undefined
  );

  await executeCommand('clear-temp');

  assert.deepEqual(hubCalls, ['ClearCacheAsync'], 'the command did not ask the daemon to clear');
  const cleared = logs.filter((entry) => entry.message === 'prefill.log.tempCacheCleared');
  assert.deepEqual(cleared, [], 'the Activity Log said the temporary cache was cleared');
  assert.ok(
    logs.some((entry) => entry.type === 'error' && entry.message === 'errors.prefill.cacheInUse'),
    `the refusal was not logged as a failure with its reason: ${JSON.stringify(logs)}`
  );
});
