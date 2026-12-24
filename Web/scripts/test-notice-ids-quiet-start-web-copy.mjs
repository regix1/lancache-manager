import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, symlinkSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { bindLifted, compileTree, liftHookCallback, moduleUrl } from './transpile-module.mjs';

/**
 * Three edges next to the notice, detection-start and stage-key gate paths: each notice id is its
 * own, a start whose request never reached the server says so,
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

test('a detection start that never reached the server says it failed', async () => {
  const i18nStub = moduleUrl('export default { t: (key) => key };');
  const { ApiError } = await import(
    await compileTree('../src/services/apiError.ts', { '@/i18n': i18nStub })
  );
  const { isAbortError, isTimeoutError } = await import(
    await compileTree('../src/utils/error.ts', { '@/i18n': i18nStub })
  );
  const notices = [];
  const startDetection = bindLifted(
    liftHookCallback(DETECTOR, 'useCallback', 'startGameCacheDetection'),
    {
      mockMode: false,
      loading: false,
      detectionInFlightRef: { current: false },
      setIsStartingDetection: () => undefined,
      setScanType: () => undefined,
      t: (key) => key,
      addNotification: (notification) => notices.push(notification.message),
      notifyError: (message) => notices.push(message),
      ApiService: {
        startGameCacheDetection: async () => {
          throw new TypeError('Failed to fetch');
        }
      },
      ApiError,
      isAbortError,
      isTimeoutError,
      console: { ...console, error: () => undefined, warn: () => undefined }
    }
  );

  await startDetection(false, 'incremental');

  assert.deepEqual(notices, ['management.gameDetection.errors.startFailed']);

  const timeoutNotices = [];
  const startTimedOut = bindLifted(
    liftHookCallback(DETECTOR, 'useCallback', 'startGameCacheDetection'),
    {
      mockMode: false,
      loading: false,
      detectionInFlightRef: { current: false },
      setIsStartingDetection: () => undefined,
      setScanType: () => undefined,
      t: (key) => key,
      addNotification: (notification) => timeoutNotices.push(notification.message),
      notifyError: (message) => timeoutNotices.push(message),
      ApiService: {
        startGameCacheDetection: async () => {
          throw new DOMException('timed out', 'TimeoutError');
        }
      },
      ApiError,
      isAbortError,
      isTimeoutError,
      console: { ...console, error: () => undefined, warn: () => undefined }
    }
  );

  await startTimedOut(false, 'incremental');

  assert.deepEqual(timeoutNotices, ['common.errors.changeNoAnswer']);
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
