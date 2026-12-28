import assert from 'node:assert/strict';
import test from 'node:test';
import { createComponent, reactUrl, turn } from './component-hooks.mjs';
import { deferred, permissions } from './login-hook-drivers.mjs';
import { running } from './pics-step.mjs';
import { bindLifted, compileToUrl, liftConstArrow, moduleUrl } from './transpile-module.mjs';

/**
 * A read started again while an older one is still out leaves two answers on their way. Only the
 * newest may write what it read and lower the loading flag: an older read that answers later
 * carries what the newer read already replaced, and lowering the flag for it would offer an action
 * while the newest answer is still unknown. Both orders of the two answers are driven against the
 * shipped depot progress read and the shipped directory permissions check.
 */

const ORDERS = [
  ['older', 'newer'],
  ['newer', 'older']
];

const fetchProgressSource = liftConstArrow('src/contexts/PicsProgressContext.tsx', 'fetchProgress');

/** A progress answer that has seen `processedApps` apps. */
const progressAnswer = (processedApps) => ({
  ok: true,
  json: async () => ({ ...running, processedApps, progressPercent: processedApps / 50 })
});

/** The provider's progress read with two requests held; each write it makes is recorded. */
const startTwoProgressReads = () => {
  const reads = [];
  const written = { progress: [], cached: [], loadingLowered: 0 };
  const fetchProgress = bindLifted(fetchProgressSource, {
    mockMode: false,
    authLoading: false,
    hasAccess: true,
    fetch: () => {
      const answer = deferred();
      reads.push(answer);
      return answer.promise;
    },
    ApiService: { getFetchOptions: () => ({}) },
    setProgress: (next) => written.progress.push(next.processedApps),
    setIsProgressKnown: () => undefined,
    sessionStore: {
      setItem: (_key, value) => written.cached.push(JSON.parse(value).processedApps)
    },
    setIsLoading: (loading) => {
      if (loading === false) written.loadingLowered += 1;
    },
    progressRequestRef: { current: 0 },
    writesSinceReadRef: { current: null },
    console
  });
  const older = fetchProgress();
  const newer = fetchProgress();
  return { reads, written, settled: Promise.all([older, newer]) };
};

for (const order of ORDERS) {
  test(`only the newest depot progress read writes (${order.join(' answers, then ')} answers)`, async () => {
    const { reads, written, settled } = startTwoProgressReads();
    assert.equal(reads.length, 2, 'two reads are out');
    const [olderRead, newerRead] = reads;
    for (const step of order) {
      if (step === 'older') olderRead.resolve(progressAnswer(100));
      else newerRead.resolve(progressAnswer(900));
      await turn();
      await turn();
    }
    await settled;

    assert.deepEqual(written.progress, [900], 'the progress drawn is the newest read');
    assert.deepEqual(written.cached, [900], 'the next page load starts from the newest read');
    assert.equal(written.loadingLowered, 1, 'the loading flag is lowered by the newest read only');
  });
}

const permissionReads = [];
globalThis.__newestPermissionRead = () => {
  const answer = deferred();
  permissionReads.push(answer);
  return answer.promise;
};
const { useDirectoryPermissions } = await import(
  await compileToUrl('../src/hooks/useDirectoryPermissions.ts', {
    react: reactUrl,
    '@services/api.service': moduleUrl(
      'export default { getFetchOptions: (options) => options ?? {} };'
    ),
    '@services/apiError': moduleUrl('export const assertOk = async () => {};'),
    '@/i18n': moduleUrl('export default { t: (key) => key };'),
    '@contexts/SignalRContext/useSignalR': moduleUrl(
      'const on = () => {}; const off = () => {}; export const useSignalR = () => ({ on, off, isConnected: true });'
    ),
    '@hooks/useReconnectRefetch': moduleUrl('export const useReconnectRefetch = () => {};')
  })
);

test('an older permissions check that ends first leaves the check running until the newest ends', async () => {
  globalThis.fetch = globalThis.__newestPermissionRead;
  permissionReads.length = 0;
  const component = createComponent();
  const draw = () => component.render(() => useDirectoryPermissions());
  const falls = [];
  let wasChecking = draw().checkingPermissions;
  const drawAndCount = () => {
    const shown = draw();
    if (wasChecking && !shown.checkingPermissions) falls.push(shown.cacheWritable);
    wasChecking = shown.checkingPermissions;
    return shown;
  };
  void drawAndCount().reload();
  try {
    assert.equal(permissionReads.length, 2, 'the mount check and Recheck are out');
    const [olderRead, newerRead] = permissionReads;

    olderRead.resolve(permissions(true));
    await turn();
    await turn();
    assert.equal(
      drawAndCount().checkingPermissions,
      true,
      'the newest check has not answered, so the controls it gates stay held'
    );

    newerRead.resolve(permissions(true));
    await turn();
    await turn();
    assert.equal(drawAndCount().checkingPermissions, false, 'the newest check has answered');
    assert.deepEqual(falls, [true], 'the check ends once, on the newest answer');
  } finally {
    component.unmount();
  }
});
