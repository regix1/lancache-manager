import assert from 'node:assert/strict';
import path from 'node:path';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, retryOn, withStubs } from './component-tree.mjs';
import { mount, setup, steamContext, useSteamAuthentication } from './integration-sign-in.mjs';
import { settle } from './sign-in-ending.mjs';
import {
  attributesOf,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';
import { compileToUrl, make } from './transpile-module.mjs';

const { accessReasonKey, signInRefusalKey } = await import(
  await compileToUrl('../src/components/modals/auth/accessReason.ts', {
    '../../../types': await compileToUrl('../src/types.ts')
  })
);
const { cancelAuthModalLogin, cancelHiddenLogin } = await import(
  await compileToUrl('../src/components/modals/auth/authModalCancel.ts')
);

const LOGIN_FLOW = 'src/hooks/useSteamLoginFlow.ts';
const CODE_BUTTON = 'modals.steamAuth.actions.enterCodeManually';
const CODE_INPUT = 'modals.steamAuth.placeholders.guardCode';
const noop = () => undefined;

/** Every `<SteamAuthModal>` in the shipped web sources, with the file it is in and its literal props. */
const mounts = sourceFiles()
  .filter(({ file }) => file.endsWith('.tsx'))
  .flatMap(({ file, text }) => {
    // The line of each `<SteamAuthModal`, in the order the parser meets them.
    const lines = [...text.matchAll(/<SteamAuthModal\b/g)].map(
      (match) => text.slice(0, match.index).split('\n').length
    );
    return attributesOf(parseSource(file, text), 'SteamAuthModal').map((props, index) => ({
      file: normalizePath(path.relative(repository, file)).replace(/^Web\//, ''),
      line: lines[index],
      props: Object.fromEntries(
        Object.entries(props).map(([name, value]) => [
          name,
          value === null ? true : value.replace(/^\{(.*)\}$/s, '$1')
        ])
      )
    }));
  });

/** The shipped sign-in dialog `name` (Steam, Epic or Xbox) and the hook store it runs on. */
const authModal = (name) => {
  const file = `src/components/modals/auth/${name}.tsx`;
  const store = hookStore();
  const Dialog = make(
    file,
    name,
    withStubs(file, {
      // The dialog calls some hooks through `React.`, so those come from the same store.
      React: { ...React, ...store.hooks },
      ...store.hooks,
      useTranslation: () => ({ t: (key) => key }),
      useSignalR: () => ({ on: noop, off: noop }),
      useHeldValue: make('src/hooks/useHeldValue.ts', 'useHeldValue', store.hooks),
      useRetry: retryOn(store.hooks),
      accessReasonKey,
      useCopyFeedback: () => [false, noop],
      cancelAuthModalLogin,
      cancelHiddenLogin
    })
  );
  return { Dialog, store };
};

/** What the shipped sign-in dialog `name` (Steam, Epic or Xbox) draws while it is open with `props`. */
const drawSignInDialog = (name, props) => {
  const { Dialog, store } = authModal(name);
  const tree = store.draw(() => Dialog({ opened: true, onClose: noop, ...props }));
  store.unmount();
  return tree;
};

/**
 * Draws the modal as `mount` draws it, with `state` and `actions`, and says what it offers; `elements` is
 * every element it drew, so a test can press its controls.
 */
const drawModal = (mount, state, actions) => {
  const tree = drawSignInDialog('SteamAuthModal', {
    state,
    actions,
    dismissBehavior: mount.props.dismissBehavior?.replace(/^"(.*)"$/, '$1'),
    disableAutoLogoutClose: mount.props.disableAutoLogoutClose === true,
    onCancelLogin: noop
  });
  // FormField hands its input the field props through a render-prop child.
  const elements = elementsIn(tree, {});
  return {
    elements,
    phoneWait: state.waitingForMobileConfirmation === true,
    code: elements.some(
      (element) =>
        element.props.children === CODE_BUTTON ||
        (element.type === 'input' && element.props.placeholder === CODE_INPUT)
    )
  };
};

/**
 * The dialog of Management > Integrations with a name and a password typed. The test puts its own `fetch` in place
 * first. `view` is the mounted hook, `drawn` is every element the dialog draws now, `button` finds one by its label,
 * and `press` and `type` act on a button that is on and on the code box.
 */
const openSteamSignIn = async () => {
  setup();
  globalThis.hubConnected = true;
  globalThis.steamSignIn = steamContext({ saved: false });
  const view = await mount(() => useSteamAuthentication());
  const window = mounts.find(({ file }) => file.endsWith('SteamLoginManager.tsx'));
  const drawn = () => {
    const { state, actions } = view.render();
    return drawModal(window, state, actions).elements;
  };
  const button = (label) => buttonLabeled(drawn()[0], label);
  const press = async (label) => {
    const found = button(label);
    assert.ok(found, `the dialog draws no ${label}`);
    assert.ok(!found.props.disabled, `${label} is off`);
    void found.props.onClick();
    await settle(view);
  };
  const type = async (value) => {
    const box = drawn().find(
      (element) => element.type === 'input' && element.props.placeholder === CODE_INPUT
    );
    assert.ok(box, 'the dialog draws no code box');
    box.props.onChange({ target: { value } });
    await settle(view);
  };
  view.read().actions.setUsername('user');
  view.read().actions.setPassword('password');
  view.render();
  return { view, drawn, button, press, type };
};

/**
 * The manager's own sign-in (`useSteamLoginFlow`) on a hook store. Every request it sends is held
 * unless `answer` handles it, and the server's cancel of a sign-in is recorded.
 */
const integrationFlow = (answer) => {
  const store = hookStore();
  const requests = [];
  const cancels = [];
  const fetch = (url, options) => {
    const request = { url, body: JSON.parse(options.body) };
    requests.push(request);
    if (answer) return answer(request, options);
    return new Promise((_resolve, reject) => {
      options.signal?.addEventListener('abort', () =>
        reject(Object.assign(new Error('aborted'), { name: 'AbortError' }))
      );
    });
  };
  const useFlow = make(
    LOGIN_FLOW,
    'useSteamLoginFlow',
    withStubs(LOGIN_FLOW, {
      ...store.hooks,
      useTranslation: () => ({ t: (key) => key }),
      useNotifications: () => ({ addNotification: noop }),
      useSignInEndingWait: noop,
      useEndedAttemptAccess: (access) => ({
        access,
        attemptStarted: noop,
        attemptEnded: noop,
        attemptSaved: noop
      }),
      isOwnSignInSaved: make('src/hooks/useEndedAttemptAccess.ts', 'isOwnSignInSaved', {}),
      ApiService: {
        getFetchOptions: () => ({}),
        getJsonFetchOptions: (body, options) => ({ ...options, body: JSON.stringify(body) }),
        handleResponse: async (response) => response.json(),
        cancelSteamLogin: async (attemptId) => {
          cancels.push(attemptId);
        }
      },
      getErrorMessage: (error) => error.message,
      createUuid: () => 'attempt-1',
      signInRefusalKey,
      STEAM_DEVICE_CONFIRMATION_TIMEOUT_MS: 120000,
      SAVE_TIMEOUT_MS: 30000,
      // The request's own two-minute timer is not what this test waits on.
      setTimeout: () => 0,
      clearTimeout: noop,
      fetch
    })
  );
  const integration = {
    identity: 'admin',
    access: { canSignIn: true },
    refresh: async () => undefined
  };
  const view = () => store.draw(() => useFlow({ loginUrl: '/api/steam-auth/login', integration }));
  return { view, requests, cancels, unmount: store.unmount };
};

export {
  CODE_BUTTON,
  CODE_INPUT,
  authModal,
  drawModal,
  drawSignInDialog,
  integrationFlow,
  mounts,
  openSteamSignIn
};
