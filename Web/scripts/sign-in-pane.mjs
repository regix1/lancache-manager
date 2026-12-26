import React from 'react';
import { heldPage, hookStore } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { compileTree, make, moduleUrl } from './transpile-module.mjs';
import { changeFailure, failedAttempt, failedWith, isTimeoutError } from './failure-attempt.mjs';

const { usesOidc } = await import(await compileTree('../src/utils/accountMode.ts'));
const { getChangeErrorMessage } = await import(
  await compileTree('../src/utils/error.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);

/**
 * The Sign-in pane of the Users page drawn by hand: the shipped `SignInPane` on the shared hook
 * store, every component it draws a stand-in whose props a test reads.
 */

const SIGN_IN_PANE = 'src/components/features/user/SignInPane.tsx';

/**
 * The shipped Sign-in pane, reading the auth provider through `useAuth`.
 *
 * @param {() => Record<string, unknown>} useAuth What the auth provider hands the app now.
 * @param {Record<string, unknown>} [bindings] Stand-ins a test reads or answers (the components it
 *   finds by type, the services it holds); each takes the place of the default for its name.
 * @returns {object} The `heldPage` of the pane: `drawOnce()` draws it once and returns its tree,
 *   `held(api)` holds a request until the test answers it in `reads`, and `settle()` lets answered
 *   requests run and draws again.
 */
export const mountSignInPane = (useAuth, bindings = {}) => {
  const { hooks, draw, unmount } = hookStore();
  const Pane = make(
    SIGN_IN_PANE,
    'SignInPane',
    withStubs(SIGN_IN_PANE, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      useErrorHandler: () => ({ notifyError: () => undefined }),
      useHeldValue: (value) => value,
      useAuth,
      usesOidc,
      changeFailure,
      getChangeErrorMessage,
      isTimeoutError,
      SAVE_TIMEOUT_MS: 30000,
      failedAttempt,
      failedWith,
      API_BASE: '/api',
      ...bindings
    })
  );
  return heldPage(() => draw(() => Pane({})), unmount);
};
