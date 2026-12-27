import assert from 'node:assert/strict';
import React from 'react';
import { reactUrl } from './component-hooks.mjs';
import { buttonLabeled, errorAlertsIn, ofType, retryOn, withStubs } from './component-tree.mjs';
import { failedAttempt } from './failure-attempt.mjs';
import {
  ApiError,
  getIntegrationReasonKey,
  mount,
  setup,
  useWaitingEpicMappingAuth,
  waitingAliases
} from './integration-sign-in.mjs';
import { settle } from './sign-in-ending.mjs';
import { openSteamSignIn } from './steam-auth-modal.mjs';
import { compileToUrl, make } from './transpile-module.mjs';

/**
 * The Epic and Xbox steps of the setup wizard and the Steam sign-in, each on its shipped hook, after a
 * start the server refused. Moved unchanged from `test-setup-sign-in-failures-shown.mjs`.
 */

const { useCallback, useEffect, useMemo, useRef, useState } = await import(reactUrl);
const hooks = { useCallback, useEffect, useMemo, useRef, useState };
const { useXboxMappingAuth: useWaitingXboxMappingAuth } = await import(
  await compileToUrl('../src/hooks/useXboxMappingAuth.ts', waitingAliases)
);

export const EPIC = {
  platform: 'Epic',
  file: 'src/components/initialization/steps/EpicAuthStep.tsx',
  hookName: 'useEpicMappingAuth',
  hook: useWaitingEpicMappingAuth,
  keys: 'initialization.epicAuth'
};
export const XBOX = {
  platform: 'Xbox',
  file: 'src/components/initialization/steps/XboxAuthStep.tsx',
  hookName: 'useXboxMappingAuth',
  hook: useWaitingXboxMappingAuth,
  keys: 'initialization.xboxAuth'
};
const noop = () => undefined;
const accessReasonKey = make('src/components/modals/auth/accessReason.ts', 'accessReasonKey', {
  getIntegrationReasonKey
});

/** The shipped step on its shipped sign-in hook, which reads the server `setup` returned. */
export const openStep = async ({ platform, file, hookName, hook }) => {
  globalThis.hubConnected = true;
  const Step = make(
    file,
    `${platform}AuthStep`,
    withStubs(file, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      failedAttempt,
      accessReasonKey,
      useRetry: retryOn(hooks),
      [hookName]: hook
    })
  );
  const view = await mount(() => Step({ onComplete: noop, onSkip: noop, onAuthStateChange: noop }));
  await settle(view);
  return {
    view,
    button: (label) => buttonLabeled(view.render(), label)?.props,
    alerts: () => errorAlertsIn(view.render()).map((alert) => alert.props.children),
    press: async (label) => {
      const button = buttonLabeled(view.render(), label);
      assert.ok(button, `the step draws no ${label}`);
      void button.props.onClick();
      await settle(view);
    }
  };
};

export const HELD_STATUS = {
  canManage: false,
  canSignIn: false,
  ownershipReason: 'login-in-progress'
};

export const refusalOf = (stageKey) =>
  new ApiError({ status: 409, kind: 'http', message: stageKey, body: { stageKey } });

/**
 * The step of `platform` after a start the server refused for `stageKey` while somebody else signs
 * in. `hears` tells the page that a sign-in changed, with the status it reads then. `offered` is what
 * the status said before the start, where it differs from a free service.
 */
export const refusedStep = async (step, stageKey, held = HELD_STATUS, offered = {}) => {
  const server = setup();
  server.status = { ...server.status, ...offered };
  const free = server.status;
  const page = await openStep(step);
  server.api[`start${step.platform}MappingLogin`] = async () => {
    server.status = { ...free, ...held };
    throw refusalOf(stageKey);
  };
  await page.press(`${step.keys}.connectButton`);
  assert.deepEqual(page.alerts(), [stageKey], 'the refused start is not on screen');
  const hears = async (status) => {
    server.status = status;
    globalThis.hubEmit(`${step.platform}AuthStatusChanged`, {});
    await settle(page.view);
  };
  const reasons = () => ofType(page.view.render(), 'SignInReason').map(({ props }) => props.reason);
  return { ...page, server, free, hears, reasons };
};

/**
 * The Steam sign-in its two dialogs draw, after a start the server refused for `stageKey`, with what
 * `refusedStep` hands back. `held` null is a status read that fails. `holdStart` keeps the next start
 * waiting until the function it returns refuses it for a key.
 */
export const refusedSteam = async (t, stageKey, held = HELD_STATUS) => {
  const { status: free } = setup();
  const refusal = (key) => Response.json({ error: 'refused', stageKey: key }, { status: 409 });
  let answer = free;
  let startAnswer = async () => refusal(stageKey);
  t.mock.method(globalThis, 'fetch', async (url) => {
    if (url.startsWith('/api/steam-auth/status')) return Response.json(answer ?? free);
    answer = held && { ...free, ...held };
    return startAnswer();
  });
  const { view } = await openSteamSignIn();
  // The hook takes the read of its owner on every draw, so the swapped one counts from the next draw on.
  const steam = globalThis.steamSignIn;
  steam.refreshSteamAuth = async () => {
    Object.assign(
      steam,
      answer ? { access: { ...answer }, error: null } : { access: null, error: 'Failed to fetch' }
    );
  };
  const holdStart = () => {
    const { promise, resolve } = Promise.withResolvers();
    startAnswer = () => promise;
    return (key) => resolve(refusal(key));
  };
  const start = async () => {
    view.read().actions.setUsername('user');
    view.read().actions.setPassword('password');
    view.render();
    void view.read().actions.handleAuthenticate();
    await settle(view);
  };
  await start();
  const alerts = () => [view.render().state.error].filter(Boolean);
  assert.deepEqual(alerts(), [stageKey], 'the refused start is not on screen');
  const hears = async (status) => {
    answer = status;
    await steam.refreshSteamAuth();
    await settle(view);
  };
  return { view, free, start, holdStart, alerts, hears };
};

/** `refusedStep` with the same `start` and `holdStart`; `held` null is a status read that fails. */
export const refusedMapping = (step) => async (_t, stageKey, held) => {
  const page = await refusedStep(step, stageKey, held ?? {});
  const read = page.server.api[`get${step.platform}MappingAuthStatus`];
  const hears = async (status) => {
    page.server.api[`get${step.platform}MappingAuthStatus`] = status
      ? read
      : async () => {
          throw new TypeError('Failed to fetch');
        };
    await page.hears(status);
  };
  if (held === null) await hears(null);
  const holdStart = () => {
    const { promise, reject } = Promise.withResolvers();
    page.server.api[`start${step.platform}MappingLogin`] = () => promise;
    return (key) => reject(refusalOf(key));
  };
  return { ...page, hears, start: () => page.press(`${step.keys}.connectButton`), holdStart };
};

/** How long a refusal stays on screen that a status answer says is over, in milliseconds. */
export const SHOWN_MS = 5_000;

export const pass = async (t, page, ms) => {
  t.mock.timers.tick(ms);
  await settle(page.view);
};
