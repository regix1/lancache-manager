import path from 'node:path';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import {
  attributesOf,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';
import { make } from './transpile-module.mjs';

const MODAL = 'src/components/modals/auth/SteamAuthModal.tsx';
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

/**
 * Draws the modal as `mount` draws it, with `state` and `actions`, and says what it offers; `elements` is
 * every element it drew, so a test can press its controls.
 */
const drawModal = (mount, state, actions) => {
  const store = hookStore();
  const Modal = make(
    MODAL,
    'SteamAuthModal',
    withStubs(MODAL, {
      // The modal calls some hooks through `React.`, so those come from the same store.
      React: { ...React, ...store.hooks },
      ...store.hooks,
      useTranslation: () => ({ t: (key) => key }),
      useSignalR: () => ({ on: noop, off: noop })
    })
  );
  const elements = elementsIn(
    store.draw(() =>
      Modal({
        opened: true,
        onClose: noop,
        state,
        actions,
        dismissBehavior: mount.props.dismissBehavior?.replace(/^"(.*)"$/, '$1'),
        disableAutoLogoutClose: mount.props.disableAutoLogoutClose === true,
        onCancelLogin: noop
      })
    ),
    // FormField hands its input the field props through a render-prop child.
    {}
  );
  store.unmount();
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
      getIntegrationReasonKey: (reason) => reason,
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

export { CODE_BUTTON, CODE_INPUT, drawModal, integrationFlow, mounts };
