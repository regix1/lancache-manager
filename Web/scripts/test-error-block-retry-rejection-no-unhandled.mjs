import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { EDGE_HOOK, hookStore, turns } from './component-hooks.mjs';
import { buttonLabeled, errorBlockOn } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * When `ErrorBlock`'s `onRetry` returns a promise that rejects (and the caller already handles its
 * own side or returns the rejected read), `ErrorBlock`'s busy-clearing continuation must not create
 * a second unhandled derived promise rejection via `void read.finally(...)`, while still clearing
 * `running` so Retry leaves its loading state and accepts another click.
 */

if (process.env.ERROR_BLOCK_PROBE === '1') {
  const unhandled = [];
  process.on('unhandledRejection', (reason) => {
    unhandled.push(reason instanceof Error ? reason.message : String(reason));
  });

  const store = hookStore();
  const ErrorBlock = errorBlockOn(store.hooks, {
    useReconnectRefetch: make(EDGE_HOOK, 'useReconnectRefetch', store.hooks)
  });

  let currentRead = null;
  const props = {
    title: 'Failed to load',
    message: 'Server unavailable',
    retryLabel: 'Retry',
    onRetry: () => {
      const { promise, reject } = Promise.withResolvers();
      promise.catch(() => undefined);
      currentRead = { promise, reject };
      return promise;
    }
  };

  const draw = () => store.draw(() => ErrorBlock(props));
  const initialRetry = buttonLabeled(draw(), 'Retry');
  initialRetry.props.onClick();
  const busyWhileRunning = buttonLabeled(draw(), 'Retry').props.loading;

  currentRead.reject(new Error('HTTP 503: Service Unavailable'));
  await turns(6);
  await new Promise((resolve) => setTimeout(resolve, 20));

  const loadingAfterReject = buttonLabeled(draw(), 'Retry').props.loading;
  store.unmount();

  process.stdout.write(
    JSON.stringify({
      busyWhileRunning,
      loadingAfterReject,
      unhandled
    })
  );
  process.exit(0);
}

test('a rejecting onRetry promise clears ErrorBlock busy without creating an unhandled derived rejection', () => {
  const run = spawnSync(
    process.execPath,
    ['--unhandled-rejections=warn', fileURLToPath(import.meta.url)],
    {
      env: { ...process.env, ERROR_BLOCK_PROBE: '1' },
      encoding: 'utf8'
    }
  );
  assert.equal(run.status, 0, `probe exited ${run.status}: ${run.stderr}`);
  const outcome = JSON.parse(run.stdout);
  const wrong = [];
  if (outcome.busyWhileRunning !== true) {
    wrong.push(`Retry did not show loading while running (${outcome.busyWhileRunning})`);
  }
  if (outcome.loadingAfterReject !== false) {
    wrong.push(`Retry stayed loading=${outcome.loadingAfterReject} after rejection`);
  }
  if (outcome.unhandled.length > 0) {
    wrong.push(
      `created ${outcome.unhandled.length} unhandledRejection event(s): ${outcome.unhandled.join(', ')}`
    );
  }

  assert.deepEqual(
    wrong,
    [],
    `ErrorBlock onRetry rejection leaked an unhandled derived promise rejection: ${wrong.join('; ')}`
  );
});
