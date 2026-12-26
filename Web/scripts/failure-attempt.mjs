import { compileTree, declaredValue, moduleUrl } from './transpile-module.mjs';

/** The shipped `ApiError`, `assertOk`, and `assertOkOrGone`, so a handler's `instanceof ApiError`, `kind`, and HTTP failure checks read the real module. */
export const { ApiError, assertOk, assertOkOrGone } = await import(
  await compileTree('../src/services/apiError.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);

/** The shipped error helpers, sharing the `ApiError` class loaded above. */
export const {
  changeFailure,
  isAbortError,
  isErrorWithoutReason,
  isTimeoutError,
  isUnansweredError
} = await import(
  await compileTree('../src/utils/error.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);

/**
 * The shipped `ApiService` with `i18nUrl` as its `@/i18n`. With the same `i18nUrl` it throws the
 * same `ApiError` class that the shipped error helpers know. The service icons are drawings, the
 * interaction tracker listens to DOM events and the antiforgery header reads a page cookie, so
 * stand-ins take their place.
 */
export const loadApiService = async (i18nUrl) => {
  const { default: ApiService } = await import(
    await compileTree('../src/services/api.service.ts', {
      ...Object.fromEntries(
        ['SteamIcon', 'EpicIcon', 'BlizzardIcon', 'RiotIcon', 'XboxIcon'].map((name) => [
          `@components/ui/${name}`,
          moduleUrl(`export const ${name} = () => null;`)
        ])
      ),
      '@/i18n': i18nUrl,
      '../utils/userInteractionTracker': moduleUrl(
        'export const hasRecentUserInteraction = () => false;'
      ),
      '../utils/antiforgery': moduleUrl('export const antiforgeryHeaders = () => ({});'),
      '@services/auth.service': moduleUrl('export default { sessionId: null };')
    })
  );
  return ApiService;
};

/**
 * Stand-ins for the upgrade fields read by a lifted `loadConfig`. Returns fresh refs on each call
 * so repeated runs do not share state that changes.
 */
export const upgradeBindings = () => ({
  setUpgradeState: () => undefined,
  upgradeStateRef: { current: null },
  upgradeDeadlineRef: { current: null },
  scheduleUpgradePoll: () => undefined,
  DATABASE_UPGRADE_RUNNING_CODE: 'databaseUpgradeRunning',
  DATABASE_UPGRADE_FAILED_CODE: 'databaseUpgradeFailed',
  UPGRADE_UNANSWERED_LIMIT_MS: 120_000,
  ApiError,
  isAbortError,
  isErrorWithoutReason
});

/** The shipped `failedWith`, for a lifted handler that shows a failure of several fields. */
export const failedWith = declaredValue('src/utils/failureAttempt.ts', 'failedWith');

/** The shipped `failedAttempt`, for a lifted handler that shows a failure through it. */
export const failedAttempt = declaredValue('src/utils/failureAttempt.ts', 'failedAttempt', {
  failedWith
});

/**
 * The text a shown-failure state holds after `update`: a `failedAttempt` updater, applied to an
 * empty state, or the plain value a clear passes.
 */
export const shownText = (update) => (typeof update === 'function' ? update(null).text : update);

/**
 * A React state slot whose setter takes a value or an updater, as `useState`'s does, and keeps
 * every value it was set to in `writes`, so a test can tell whether a failure was ever emptied.
 */
export const slot = (initial) => {
  const box = { value: initial, writes: [] };
  box.set = (next) => {
    box.value = typeof next === 'function' ? next(box.value) : next;
    box.writes.push(box.value);
  };
  return box;
};

/** A map of shown failures with each entry reduced to its text, for a test that reads the text. */
export const shownTexts = (failures) =>
  Object.fromEntries(Object.entries(failures).map(([key, failure]) => [key, failure?.text]));
