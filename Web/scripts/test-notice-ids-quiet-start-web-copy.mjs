import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, symlinkSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { ApiError, isAbortError, isUnansweredError } from './failure-attempt.mjs';
import { LOST_ANSWERS, refusedChange } from './lost-answers.mjs';
import { bindLifted, liftHookCallback } from './transpile-module.mjs';

/**
 * Three edges next to the notice, detection-start and stage-key gate paths: each notice id is its
 * own, a start whose answer was lost says that no answer came,
 * and the stage-key gate still passes in the Docker web stage, which copies Web/ alone.
 */

const CONTEXT = 'src/contexts/notifications/NotificationsContext.tsx';
const DETECTOR = 'src/components/features/management/game-detection/GameCacheDetector.tsx';
const WEB = fileURLToPath(new URL('..', import.meta.url));

test('two generic notices get two ids, so updating one never reaches the other', () => {
  const localRef = { current: [] };
  const addNotification = bindLifted(
    liftHookCallback(CONTEXT, 'useCallback', 'notification_${Date.now()}'),
    {
      localRef,
      isTerminalNotificationStatus: () => false,
      scheduleAutoDismiss: () => undefined,
      commit: () => undefined
    }
  );

  const first = addNotification({ type: 'generic', status: 'running', message: '正在移除密钥' });
  const second = addNotification({ type: 'generic', status: 'running', message: '正在保存主题' });

  assert.notEqual(first, second, 'two notices of equal length share one id');
  assert.deepEqual(
    localRef.current.map((card) => card.id),
    [first, second]
  );
});

test('a detection start says whether the server refused it or gave no answer', async () => {
  const tWithValues = (key, values) => (values ? `${key} ${JSON.stringify(values)}` : key);
  const quickTitle = tWithValues('common.notifications.runNameWithTarget', {
    title: 'management.gameDetection.quick',
    target: 'management.gameDetection.titleShort'
  });
  for (const [failure, shown] of [
    [refusedChange, ['management.gameDetection.errors.startFailed']],
    ...Object.values(LOST_ANSWERS).map((lost) => [
      lost,
      [quickTitle, 'common.errors.changeNoAnswer']
    ])
  ]) {
    const notices = [];
    const startDetection = bindLifted(
      liftHookCallback(DETECTOR, 'useCallback', 'startGameCacheDetection'),
      {
        mockMode: false,
        loading: false,
        detectionInFlightRef: { current: false },
        setIsStartingDetection: () => undefined,
        setScanType: () => undefined,
        t: tWithValues,
        addNotification: (notification) => notices.push([notification.message]),
        notifyError: (message, error) =>
          notices.push(error === 'common.errors.changeNoAnswer' ? [message, error] : [message]),
        ApiService: {
          startGameCacheDetection: async () => {
            throw failure();
          }
        },
        ApiError,
        isAbortError,
        isUnansweredError,
        console: { ...console, error: () => undefined, warn: () => undefined }
      }
    );

    await startDetection(false, 'incremental');

    assert.deepEqual(notices, [shown], String(failure()));
  }
});

test('the stage-key gate passes in a web-only copy, as the Docker web stage builds it', (t) => {
  // The Docker stage copies Web/ into /app, so the folder above it holds no solution file and no
  // Rust or API sources.
  const root = mkdtempSync(join(tmpdir(), 'stage-key-web-copy-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  mkdirSync(join(root, 'app', 'scripts'), { recursive: true });
  // The gate and the shared scripts it imports, directly or through source-contracts.mjs.
  for (const script of [
    'validate-stage-keys.mjs',
    'source-contracts.mjs',
    'transpile-module.mjs'
  ]) {
    copyFileSync(join(WEB, 'scripts', script), join(root, 'app', 'scripts', script));
  }
  copyFileSync(join(WEB, 'package.json'), join(root, 'app', 'package.json'));
  symlinkSync(join(WEB, 'src'), join(root, 'app', 'src'), 'junction');
  symlinkSync(join(WEB, 'node_modules'), join(root, 'app', 'node_modules'), 'junction');

  const run = spawnSync(
    process.execPath,
    [join(root, 'app', 'scripts', 'validate-stage-keys.mjs')],
    { cwd: join(root, 'app'), encoding: 'utf8' }
  );

  assert.equal(run.status, 0, `the gate failed in the web-only copy:\n${run.stderr.slice(0, 400)}`);
});
