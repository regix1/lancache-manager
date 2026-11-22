import assert from 'node:assert/strict';
import test from 'node:test';
import { bindLifted, compileTree, liftHookCallback, moduleUrl } from './transpile-module.mjs';

/**
 * A game-detection start the server fails with a server error, before the scan's run row exists,
 * leaves no card behind it. The person who pressed the scan button must still be told it failed.
 * The shipped start handler of GameCacheDetector runs with its free names bound; the start request
 * answers 500, and the test reads every notice the handler raised.
 */

const DETECTOR = 'src/components/features/management/game-detection/GameCacheDetector.tsx';
const i18nStub = moduleUrl('export default { t: (key) => key };');
const { ApiError } = await import(
  await compileTree('../src/services/apiError.ts', { '@/i18n': i18nStub })
);
const { isAbortError } = await import(
  await compileTree('../src/utils/error.ts', { '@/i18n': i18nStub })
);
const { isConfirmedScanRefusalStatus } = await import(
  await compileTree('../src/components/features/management/game-detection/scanAdmission.ts')
);

test('a detection start the server fails with a server error shows the person an error', async () => {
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
          throw new ApiError({
            message: 'Internal Server Error',
            status: 500,
            kind: 'http',
            body: { error: 'Internal Server Error' }
          });
        }
      },
      ApiError,
      isAbortError,
      isConfirmedScanRefusalStatus,
      console: { ...console, error: () => undefined, warn: () => undefined }
    }
  );

  await startDetection(true, 'full');

  assert.ok(
    notices.length > 0,
    'the full scan start failed with a server error (500) and the person was shown nothing'
  );
});
