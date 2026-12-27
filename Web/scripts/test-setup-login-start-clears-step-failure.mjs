import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { heldPage, hookStore } from './component-hooks.mjs';
import { elementsIn, retryOn, textsIn, withStubs } from './component-tree.mjs';
import { failedAttempt } from './failure-attempt.mjs';
import { make } from './transpile-module.mjs';

/**
 * The Epic and Xbox setup steps keep the last failure on screen until the next sign-in request
 * answers: a request the server accepts takes it away, and one that fails leaves it shown. The
 * shipped steps run on the shared hook store with their sign-in hook a stand-in whose requests the
 * test holds and answers.
 */

const EPIC_STEP = 'src/components/initialization/steps/EpicAuthStep.tsx';
const XBOX_STEP = 'src/components/initialization/steps/XboxAuthStep.tsx';

/**
 * Mounts a setup step with its sign-in hook standing in.
 *
 * @param {string} file The step's path, relative to `Web/`.
 * @param {string} name The component the file declares.
 * @param {string} hookName The sign-in hook the step reads.
 * @param {Record<string, unknown>} state The sign-in state the hook hands the step.
 * @returns {object} The step's `heldPage`, plus `fail(message)` that reports a failure the way the
 *   hook does and draws again, and `shown()` / `click(label)` that read and press the drawn step.
 */
const mountStep = (file, name, hookName, state) => {
  const { hooks, draw, unmount } = hookStore();
  let reportError;
  let page;
  const Step = make(
    file,
    name,
    withStubs(file, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      failedAttempt,
      useRetry: retryOn(hooks),
      [hookName]: ({ onError }) => {
        reportError = onError;
        return {
          state: { canAuthenticate: true, loading: false, ...state },
          actions: { handleAuthenticate: page.held('handleAuthenticate') },
          startLogin: page.held('startLogin'),
          cancelLogin: async () => undefined,
          authStatus: null,
          identity: 'account-a',
          refreshStatus: async () => undefined
        };
      }
    })
  );
  let tree;
  page = heldPage(() => {
    tree = draw(() => Step({ onComplete: () => undefined, onSkip: () => undefined }));
    return tree;
  }, unmount);
  page.drawOnce();
  return {
    ...page,
    fail: (message) => {
      reportError(message);
      page.drawOnce();
    },
    shown: () => textsIn(elementsIn(tree).filter((element) => element.type.name === 'Alert')),
    click: (label) =>
      elementsIn(tree)
        .find((element) => [element.props.children].flat().includes(label))
        .props.onClick()
  };
};

const cases = [
  {
    step: 'Epic sign-in start',
    mount: () => mountStep(EPIC_STEP, 'EpicAuthStep', 'useEpicMappingAuth', {}),
    label: 'initialization.epicAuth.connectButton',
    request: 'startLogin'
  },
  {
    step: 'Epic code submit',
    mount: () =>
      mountStep(EPIC_STEP, 'EpicAuthStep', 'useEpicMappingAuth', {
        needsAuthorizationCode: true,
        authorizationUrl: 'https://epic.test/login',
        authorizationCode: 'code-1'
      }),
    label: 'initialization.epicAuth.submitCode',
    request: 'handleAuthenticate'
  },
  {
    step: 'Xbox sign-in start',
    mount: () => mountStep(XBOX_STEP, 'XboxAuthStep', 'useXboxMappingAuth', {}),
    label: 'initialization.xboxAuth.connectButton',
    request: 'startLogin'
  }
];

test('Epic: the code screen opens without the failure of an earlier Retry', async () => {
  const state = { authorizationCode: '' };
  const view = mountStep(EPIC_STEP, 'EpicAuthStep', 'useEpicMappingAuth', state);
  view.fail('The sign-in service did not answer');
  // A Retry starts the sign-in inside the hook, so the step learns of its success from this state.
  state.needsAuthorizationCode = true;
  await view.settle();
  assert.deepEqual(view.shown(), []);

  view.fail('The code was refused');
  await view.settle();
  assert.deepEqual(view.shown(), ['The code was refused'], 'a failure of the open step stays');
  view.unmount();
});

for (const { step, mount, label, request } of cases) {
  test(`${step}: a request the server accepts takes the earlier failure away`, async () => {
    const view = mount();
    view.fail('The sign-in service did not answer');
    assert.deepEqual(view.shown(), ['The sign-in service did not answer']);

    const done = view.click(label);
    await view.settle();
    assert.equal(view.reads.length, 1);
    assert.equal(view.reads[0].api, request);
    assert.deepEqual(
      view.shown(),
      ['The sign-in service did not answer'],
      'the failure stays while the request waits'
    );

    view.reads[0].resolve(true);
    await done;
    await view.settle();
    assert.deepEqual(view.shown(), []);
    view.unmount();
  });

  test(`${step}: a request that fails leaves the earlier failure shown`, async () => {
    const view = mount();
    view.fail('The sign-in service did not answer');

    const done = view.click(label);
    await view.settle();
    view.reads[0].resolve(false);
    await done;
    await view.settle();
    assert.deepEqual(view.shown(), ['The sign-in service did not answer']);
    view.unmount();
  });
}
