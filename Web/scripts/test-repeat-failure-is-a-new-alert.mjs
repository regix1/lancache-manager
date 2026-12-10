import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { errorAlertsIn, featureTree } from './component-tree.mjs';
import { failedAttempt, failedWith, slot } from './failure-attempt.mjs';
import { bindLifted, liftConstArrow } from './transpile-module.mjs';

/**
 * A failure drawn in a red or error box is read out by a screen reader when the box appears. When
 * the person retries and the retry fails with the same message, the box stays on screen, so React
 * keeps the same element with the same text and nothing is read out, as if the retry had not
 * failed. Each failure carries a count that moves on every failure, and the box is keyed on it, so a
 * repeat failure with the same text draws a new box. Checked on the shared count, on two removal
 * dialogs that get their failure from the screen that opens them, and on a sign-in form that keeps
 * its own.
 */

const CACHE_REMOVAL = 'src/components/modals/cache/CacheRemovalModal.tsx';
const UNMAPPED_REMOVAL = 'src/components/modals/cache/UnmappedRemovalModal.tsx';
const AUTHENTICATE_TAB = 'src/components/features/auth/AuthenticateTab.tsx';

/** Draws `name` from `path` once with `props`, every import a stand-in but the shared ones. */
const drawn = async (path, name, props) => {
  const { hooks, draw } = hookStore();
  const { Root, draw: drawTree } = await featureTree(path, name, {
    React: { ...React, ...hooks },
    ...hooks,
    useTranslation: () => ({ t: (key) => key }),
    useHeldValue: (value) => value,
    formatBytes: (bytes) => `${bytes} B`,
    formatCount: (count) => String(count),
    formatPercent: (value) => `${value}%`,
    formatServiceLabel: (service) => service
  });
  return draw(() => drawTree(Root(props)));
};

test('each failure moves the count on, and keeps its own fields', () => {
  const first = failedAttempt('refused')(null);
  const second = failedAttempt('refused')(first);
  assert.deepEqual(first, { text: 'refused', attempt: 1 });
  assert.deepEqual(second, { text: 'refused', attempt: 2 });

  const titled = failedWith({ key: 'saveFailed', detail: null })(second);
  assert.deepEqual(titled, { key: 'saveFailed', detail: null, attempt: 3 });
  assert.equal(failedWith({ key: 'saveFailed', detail: null })(titled).attempt, 4);
});

test('the cache removal dialog draws a same-text repeat refusal as a new box', async () => {
  const refusal = (attempt) =>
    drawn(CACHE_REMOVAL, 'CacheRemovalModal', {
      target: { type: 'service', data: { service_name: 'steam' } },
      onClose: () => undefined,
      onConfirm: () => undefined,
      fileBytes: null,
      confirming: false,
      error: { text: 'disk is busy', attempt }
    });
  const [first] = errorAlertsIn(await refusal(1));
  const [second] = errorAlertsIn(await refusal(2));
  assert.ok(first && second, 'the refusal is not drawn in a red box');
  assert.notEqual(
    first.key,
    second.key,
    'the second refusal is the same box, so it is not read out'
  );
});

test('the unmapped removal dialog draws a same-text repeat count failure and refusal as new boxes', async () => {
  const dialog = (failures, attempt) =>
    drawn(UNMAPPED_REMOVAL, 'UnmappedRemovalModal', {
      opened: true,
      onClose: () => undefined,
      onConfirm: () => undefined,
      onRetry: () => undefined,
      retryBusy: false,
      files: null,
      bytes: null,
      services: [],
      failed: true,
      failures,
      failureReason: 'the count could not read the disk',
      statusMessage: '',
      confirming: false,
      error: { text: 'disk is busy', attempt }
    });
  const first = errorAlertsIn(await dialog(1, 1));
  const second = errorAlertsIn(await dialog(2, 2));
  assert.equal(first.length, 2, 'the count failure and the refusal are not both drawn');
  assert.notEqual(first[0].key, second[0].key, 'the second count failure is the same box');
  assert.notEqual(first[1].key, second[1].key, 'the second refusal is the same box');
});

test('the sign-in form shows a same-text repeat refusal as a new failure', async () => {
  const authError = slot(null);
  const signIn = bindLifted(liftConstArrow(AUTHENTICATE_TAB, 'handleAuthenticate'), {
    authenticateInProgressRef: { current: false },
    requiresApiKey: () => false,
    usesOidc: () => false,
    accountMode: 'local',
    apiKey: '',
    username: 'admin',
    password: 'wrong',
    setAuthError: authError.set,
    setLoading: () => undefined,
    authService: { login: async () => ({ success: false, message: 'Wrong username or password' }) },
    notifySuccess: () => undefined,
    notifyError: () => undefined,
    refreshAuth: async () => undefined,
    getErrorMessage: (error) => error.message,
    failedAttempt,
    t: (key) => key
  });
  await signIn();
  await signIn();
  assert.deepEqual(
    authError.writes,
    [
      { text: 'Wrong username or password', attempt: 1 },
      { text: 'Wrong username or password', attempt: 2 }
    ],
    'the second refusal is written with the same count, so its box stays the same element'
  );
});
