import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { reactUrl, stubTimeout } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, errorAlertsIn, ofType, withStubs } from './component-tree.mjs';
import { failedAttempt } from './failure-attempt.mjs';
import {
  getIntegrationReasonKey,
  mount,
  setup,
  startEndingIn,
  useWaitingEpicMappingAuth,
  useXboxMappingAuth,
  waitingAliases
} from './integration-sign-in.mjs';
import { EPIC_WINDOW_MS, settle } from './sign-in-ending.mjs';
import { compileToUrl, loadApi, make, ordersOf } from './transpile-module.mjs';

/**
 * The Epic and Xbox steps of the setup wizard on their shipped sign-in hooks. A sign-in the server
 * accepts and never answers ends by itself, says so, and leaves the step usable. The Epic screen of
 * a failed mapping says why its Retry did not start a sign-in.
 */

const { useCallback, useEffect, useMemo, useRef, useState } = await import(reactUrl);
const hooks = { useCallback, useEffect, useMemo, useRef, useState };

const EPIC = {
  platform: 'Epic',
  file: 'src/components/initialization/steps/EpicAuthStep.tsx',
  hookName: 'useEpicMappingAuth',
  hook: useWaitingEpicMappingAuth,
  keys: 'initialization.epicAuth'
};
const XBOX = {
  platform: 'Xbox',
  file: 'src/components/initialization/steps/XboxAuthStep.tsx',
  hookName: 'useXboxMappingAuth',
  hook: useXboxMappingAuth,
  keys: 'initialization.xboxAuth'
};
const NO_ANSWER = 'common.errors.changeNoAnswer';
const RETRY = 'common.retry';
const noop = () => undefined;

/** The shipped step on its shipped sign-in hook, which reads the server `setup` returned. */
const openStep = async ({ platform, file, hookName, hook }) => {
  globalThis.hubConnected = true;
  const Step = make(
    file,
    `${platform}AuthStep`,
    withStubs(file, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      failedAttempt,
      getIntegrationReasonKey,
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

/**
 * A server that holds the caller's sign-in from the request on and frees it once that sign-in is
 * canceled, and that never answers the shipped request `method`.
 */
const unansweredServer = async (platform, method) => {
  const api = await loadApi(`setup-sign-in-${method}`);
  const server = setup();
  startEndingIn(server, platform, EPIC_WINDOW_MS);
  const free = server.status;
  const starts = [];
  const start = server.api[`start${platform}MappingLogin`];
  server.api[`start${platform}MappingLogin`] = async (signal, request) => {
    starts.push(request.attemptId);
    const answer = await start(signal, request);
    server.status = { ...server.status, ownershipReason: 'login-in-progress' };
    return method.startsWith('start') ? api[method](signal, request) : answer;
  };
  server.api[`cancel${platform}MappingLogin`] = async (attemptId) => {
    if (server.status.attemptId === attemptId) server.status = free;
  };
  if (!method.startsWith('start')) server.api[method] = (...args) => api[method](...args);
  return { starts };
};

/** Runs `body` with every request held until its own signal ends it. */
const withSilentServer = async (body) => {
  const shippedFetch = globalThis.fetch;
  globalThis.fetch = (_url, { signal }) =>
    new Promise((_resolve, reject) => {
      signal?.addEventListener('abort', () => reject(signal.reason));
    });
  try {
    await body();
  } finally {
    globalThis.fetch = shippedFetch;
  }
};

test('a setup sign-in the server never answers ends by itself and leaves the step usable', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { controllers } = stubTimeout(t);
  const passLimits = async (view) => {
    for (const controller of controllers.splice(0))
      controller.abort(new DOMException('The operation timed out.', 'TimeoutError'));
    t.mock.timers.tick(2 * 60 * 1000);
    await settle(view);
  };
  const locked = [];
  await withSilentServer(async () => {
    for (const step of [EPIC, XBOX]) {
      const { starts } = await unansweredServer(step.platform, `start${step.platform}MappingLogin`);
      const page = await openStep(step);
      const connect = `${step.keys}.connectButton`;
      await page.press(connect);
      assert.equal(page.button(connect).loading, true, `${step.platform}: Connect is not busy`);
      await passLimits(page.view);
      const busy = page.button(connect).loading;
      const skipOff = page.button(`${step.keys}.skipNote`).disabled;
      const alerts = page.alerts();
      if (!busy) await page.press(connect);
      if (busy || skipOff || alerts.join() !== NO_ANSWER || starts.length !== 2)
        locked.push(
          `${step.platform} start: Connect ${busy ? 'still spins' : 'is free'}, Skip is ${skipOff ? 'off' : 'on'}, ` +
            `message ${JSON.stringify(alerts)}, a second Connect ${starts.length === 2 ? 'is sent' : 'is not sent'}`
        );
      page.view.unmount();
    }

    await unansweredServer('Epic', 'completeEpicMappingAuth');
    const page = await openStep(EPIC);
    await page.press(`${EPIC.keys}.connectButton`);
    elementsIn(page.view.render(), {})
      .find((element) => element.type === 'input')
      .props.onChange({ target: { value: 'code-1' } });
    await page.press(`${EPIC.keys}.submitCode`);
    const back = `${EPIC.keys}.back`;
    assert.equal(page.button(back).disabled, true, 'Epic code: the code is not being sent');
    await passLimits(page.view);
    if (page.button(back).disabled) locked.push('Epic code: Back is off');
    else {
      await page.press(back);
      if (!page.button(`${EPIC.keys}.connectButton`))
        locked.push('Epic code: Back does not return to Connect');
    }
    page.view.unmount();
  });
  assert.deepEqual(locked, [], `the step stays locked:\n${locked.join('\n')}`);
});

// The Epic sign-in with the shipped mapping run, whose progress the step draws.
const mappedAliases = {
  ...waitingAliases,
  './useEpicMappingRun': await compileToUrl('../src/hooks/useEpicMappingRun.ts', waitingAliases)
};
const { useEpicMappingAuth: useMappedEpicMappingAuth } = await import(
  await compileToUrl('../src/hooks/useEpicMappingAuth.ts', mappedAliases)
);

/**
 * The Epic step whose code answer is lost while the mapping reports progress. `end(server)` sets what
 * the server says about the attempt from then on; `announce` lets an undecided attempt run out.
 */
const loseCodeAnswerWhileMapping = async (end, announce = () => undefined) => {
  const server = setup();
  startEndingIn(server, 'Epic', EPIC_WINDOW_MS);
  // The reason the server gives while the attempt below runs.
  server.status = { ...server.status, ownershipReason: 'login-in-progress' };
  server.api.getEpicScheduleStatus = async () => ({ isProcessing: false, progressPercent: 0 });
  const check = Promise.withResolvers();
  server.api.completeEpicMappingAuth = () => check.promise;
  const page = await openStep({ ...EPIC, hook: useMappedEpicMappingAuth });
  const progress = () =>
    ofType(page.view.render(), 'ProgressBar').map((bar) => bar.props.value)[0] ?? null;
  await page.press(`${EPIC.keys}.connectButton`);
  elementsIn(page.view.render(), {})
    .find((element) => element.type === 'input')
    .props.onChange({ target: { value: 'code-1' } });
  await page.press(`${EPIC.keys}.submitCode`);
  const run = { operationId: 'mapping-1', stageKey: 'signalr.epicMapping.fetching', context: null };
  globalThis.hubEmit('EpicMappingStarted', run);
  globalThis.hubEmit('EpicMappingProgress', { ...run, percentComplete: 40 });
  assert.equal(progress(), 40, 'the step draws no mapping progress');
  end(server);
  check.reject(new TypeError('Failed to fetch'));
  await settle(page.view);
  announce();
  await settle(page.view);
  return { page, progress, run };
};

test('the Epic step draws no mapping progress for a sign-in that ended with an error', async () => {
  const status = { canManage: true, canSignIn: true, isAuthenticated: false, attemptId: null };
  const ending = (fields) => ({ ...status, loginEnding: { attemptId: 'attempt-1', ...fields } });
  const endings = {
    'saved, then signed out': ending({
      status: 'completed',
      stageKey: 'signalr.epicMapping.completed'
    }),
    'canceled with a reason': ending({
      status: 'canceled',
      stageKey: 'errors.integration.attemptExpired'
    }),
    'replaced by another attempt': { ...status, attemptId: 'attempt-other' }
  };
  const wrong = [];
  for (const [name, answer] of Object.entries(endings)) {
    const { page, progress } = await loseCodeAnswerWhileMapping((server) => {
      server.status = answer;
    });
    if (progress() !== null) wrong.push(`${name}: the progress is still drawn`);
    else if (page.alerts().length !== 1)
      wrong.push(`${name}: messages shown ${JSON.stringify(page.alerts())}`);
    else if (page.button(`${EPIC.keys}.connectButton`)?.disabled !== false)
      wrong.push(`${name}: Connect cannot be pressed`);
    page.view.unmount();
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

test('the Epic step keeps the mapping progress of a sign-in whose ending could not be read', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const undecided = {
    'its read failed': [
      (server) => {
        server.api.getEpicMappingAuthStatus = async () => {
          throw new TypeError('Failed to fetch');
        };
      },
      () => globalThis.hubEmit('IntegrationLoginEnded', { attemptId: 'attempt-1' })
    ],
    'the server still ran it at the deadline': [
      () => undefined,
      () => t.mock.timers.tick(EPIC_WINDOW_MS)
    ]
  };
  for (const [name, [end, announce]] of Object.entries(undecided)) {
    const { page, progress, run } = await loseCodeAnswerWhileMapping(end, announce);
    globalThis.hubEmit('EpicMappingProgress', { ...run, percentComplete: 70 });
    assert.equal(progress(), 70, `${name}: the run is not followed`);
    page.view.unmount();
  }
});

const MAPPING_FAILED = 'signalr.epicMapping.mappingFailed';

/** The Epic step of an account that is signed in and whose games were never mapped. */
const openFailedMapping = async () => {
  const server = setup();
  server.status = { ...server.status, isAuthenticated: true, canLogout: true };
  const page = await openStep(EPIC);
  assert.deepEqual(page.alerts(), [MAPPING_FAILED], 'the failed mapping is not on screen');
  return { server, page };
};

test('the failed mapping screen says why its Retry did not sign in', async () => {
  const silent = [];
  const failing = await openFailedMapping();
  const refusal = 'Epic did not accept the sign-in';
  let starts = 0;
  failing.server.api.startEpicMappingLogin = async () => {
    starts += 1;
    throw new Error(refusal);
  };
  await failing.page.press(RETRY);
  assert.equal(starts, 1, 'Retry never asked for a sign-in');
  const alerts = failing.page.alerts();
  failing.page.view.unmount();
  if (!alerts.includes(refusal))
    silent.push(`the start fails: messages shown ${JSON.stringify(alerts)}`);

  // Another sign-in holds Epic; the page can hear of it before Retry is pressed or after.
  const held = 'errors.integration.loginInProgress';
  for (const order of ordersOf(['the page hears of the other sign-in', 'Retry is pressed'])) {
    const { server, page } = await openFailedMapping();
    server.status = { ...server.status, canSignIn: false, ownershipReason: 'login-in-progress' };
    server.api.startEpicMappingLogin = async () => {
      throw new Error(held);
    };
    for (const step of order) {
      if (step === 'Retry is pressed') await page.press(RETRY);
      else {
        globalThis.hubEmit('EpicAuthStatusChanged', {});
        await settle(page.view);
      }
    }
    assert.ok(page.alerts().includes(MAPPING_FAILED), 'the failed mapping left the screen');
    const lines = ofType(page.view.render(), 'SignInReason').map(({ props }) => props.reason);
    page.view.unmount();
    if (!lines.includes(held))
      silent.push(`${order.join(' then ')}: reasons shown ${JSON.stringify(lines)}`);
  }
  assert.deepEqual(silent, [], `Retry gives no reason:\n${silent.join('\n')}`);
});
