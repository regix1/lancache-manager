import assert from 'node:assert/strict';
import React from 'react';
import { createComponent, reactUrl, turn } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, ofType, passThrough, withStubs } from './component-tree.mjs';
import { compileToUrl, compileTree, make, moduleUrl } from './transpile-module.mjs';

const MODAL_FILE = 'src/components/modals/setup/SteamWebApiKeyModal.tsx';
const SAVE_LABEL = 'modals.steamWebApi.actions.saveApiKey';

const harness = {
  saves: [],
  cards: new Map(),
  nextCardId: 1,
  refreshes: 0,
  testReply: async () => ({ valid: true })
};
globalThis.__steamKeyCloseState = harness;

const errorUrl = await compileTree('../src/utils/error.ts', {
  '@/i18n': moduleUrl('export default { t: (key) => key };')
});
const forwarded = await import(reactUrl);
const { useSteamApiKey } = await import(
  await compileToUrl('../src/hooks/useSteamApiKey.ts', {
    react: reactUrl,
    'react-i18next': moduleUrl(
      'const t = (key) => key; export const useTranslation = () => ({ t });'
    ),
    '@services/api.service': moduleUrl(`
const state = globalThis.__steamKeyCloseState;
export default {
  testSteamApiKey: (...args) => state.testReply(...args),
  saveSteamApiKey: () => {
    let resolve;
    let reject;
    const promise = new Promise((done, fail) => { resolve = done; reject = fail; });
    state.saves.push({ resolve, reject });
    return promise;
  }
};`),
    '@utils/error': moduleUrl(
      `export { isTimeoutError } from '${errorUrl}'; export const getErrorMessage = (error) => error.message;`
    ),
    '@contexts/useAuth': moduleUrl(
      "const auth = { authenticationEnabled: true, authMode: 'authenticated', accountId: 'owner', sessionId: 's1', isLoading: false }; export const useAuth = () => auth;"
    ),
    '@contexts/useSteamWebApiStatus': moduleUrl(`
const state = globalThis.__steamKeyCloseState;
const status = {
  status: { canManage: true },
  error: null,
  refresh: async () => { state.refreshes += 1; }
};
export const useSteamWebApiStatus = () => status;
`),
    '../types': moduleUrl('export const getIntegrationReasonKey = (reason) => reason;'),
    '@contexts/notifications': moduleUrl(`
const state = globalThis.__steamKeyCloseState;
const notifications = {
  addNotification: (card) => {
    const id = 'card-' + state.nextCardId++;
    state.cards.set(id, { ...card });
    return id;
  },
  updateNotification: (id, patch) => {
    const current = state.cards.get(id);
    if (current) state.cards.set(id, { ...current, ...patch });
  },
  removeNotification: (id) => {
    state.cards.delete(id);
  },
  scheduleAutoDismiss: () => undefined
};
export const useNotifications = () => notifications;
`)
  })
);

const mountKeyModal = (options = {}) => {
  harness.saves = [];
  harness.cards = new Map();
  harness.nextCardId = 1;
  harness.refreshes = 0;
  harness.testReply = options.testReply ?? (async () => ({ valid: true }));
  let closed = 0;
  const component = createComponent();
  const Modal = make(
    MODAL_FILE,
    'SteamWebApiKeyModal',
    withStubs(MODAL_FILE, {
      React: { ...React, useEffect: forwarded.useEffect, useRef: forwarded.useRef },
      useEffect: forwarded.useEffect,
      useRef: forwarded.useRef,
      useTranslation: () => ({ t: (key) => key }),
      noAutofill: {},
      ModalScrollLayout: ({ children, actions }) =>
        React.createElement('div', null, children, actions),
      FormField: passThrough,
      useSteamApiKey
    })
  );
  const render = () =>
    component.render(() =>
      Modal({
        isOpen: true,
        statusNotifications: true,
        onClose: () => {
          closed += 1;
        }
      })
    );
  const startSave = async () => {
    const input = elementsIn(render(), {}).find((el) => el.type === 'input');
    assert.ok(input, 'API key input was not drawn');
    input.props.onChange({ target: { value: 'KEY' } });
    render();
    const saveButton = buttonLabeled(render(), SAVE_LABEL);
    assert.ok(saveButton, 'Save button was not drawn');
    const pending = saveButton.props.onClick();
    await turn();
    assert.equal(harness.saves.length, 1, 'saveSteamApiKey was not called');
    return { pending };
  };
  return {
    render,
    startSave,
    saves: harness.saves,
    unmount: component.unmount,
    closed: () => closed,
    closeModal: () => {
      const [dialog] = ofType(render(), 'Modal');
      assert.ok(dialog, 'Modal was not drawn');
      dialog.props.onClose();
    },
    cards: () => [...harness.cards.values()],
    refreshes: () => harness.refreshes
  };
};

export { harness, mountKeyModal, SAVE_LABEL };
