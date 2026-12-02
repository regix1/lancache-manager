import { compileTree, declaredValue, moduleUrl } from './transpile-module.mjs';

/** The shipped `ApiError`, so a handler's `instanceof ApiError` and `kind` checks read the real class. */
export const { ApiError } = await import(
  await compileTree('../src/services/apiError.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);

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
