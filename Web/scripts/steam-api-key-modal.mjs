import assert from 'node:assert/strict';
import React from 'react';
import { createComponent, reactUrl, turn } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, ofType, passThrough, withStubs } from './component-tree.mjs';
import { compileToUrl, compileTree, make, moduleUrl } from './transpile-module.mjs';

const MODAL_FILE = 'src/components/modals/setup/SteamWebApiKeyModal.tsx';
const SAVE_LABEL = 'modals.steamWebApi.actions.saveApiKey';
const STEP_FILE = 'src/components/initialization/steps/SteamApiKeyStep.tsx';
const STEP_SAVE_LABEL = 'initialization.steamWebApiKey.saveAndContinue';
const STEP_TEST_LABEL = 'initialization.steamWebApiKey.testConnection';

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
  saveSteamApiKey: (key) => {
    let resolve;
    let reject;
    const promise = new Promise((done, fail) => { resolve = done; reject = fail; });
    state.saves.push({ key, resolve, reject });
    return promise;
  }
};`),
    '@utils/error': moduleUrl(
      `export { isUnansweredError } from '${errorUrl}'; export const getErrorMessage = (error) => error.message;`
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

/**
 * The key dialog, or with `step` the setup wizard's key step, on the shipped hook. `closed` counts
 * how often the dialog closed or the wizard went on.
 */
const mountKeyModal = (options = {}) => {
  const saveLabel = options.step ? STEP_SAVE_LABEL : SAVE_LABEL;
  harness.saves = [];
  harness.cards = new Map();
  harness.nextCardId = 1;
  harness.refreshes = 0;
  harness.testReply = options.testReply ?? (async () => ({ valid: true }));
  let closed = 0;
  let isOpen = true;
  const component = createComponent();
  const file = options.step ? STEP_FILE : MODAL_FILE;
  const Form = make(
    file,
    options.step ? 'SteamApiKeyStep' : 'SteamWebApiKeyModal',
    withStubs(file, {
      React: { ...React, useEffect: forwarded.useEffect, useRef: forwarded.useRef },
      useEffect: forwarded.useEffect,
      useRef: forwarded.useRef,
      useMemo: forwarded.useMemo,
      useHeldValue: make('src/hooks/useHeldValue.ts', 'useHeldValue', {
        useState: forwarded.useState
      }),
      useTranslation: () => ({ t: (key) => key }),
      noAutofill: {},
      ModalScrollLayout: ({ children, actions }) =>
        React.createElement('div', null, children, actions),
      FormField: passThrough,
      storage: { removeItem: () => undefined },
      useSteamApiKey
    })
  );
  const countEnd = () => {
    closed += 1;
  };
  const render = () =>
    component.render(() =>
      Form({ isOpen, statusNotifications: true, onClose: countEnd, onComplete: countEnd })
    );
  const input = () => {
    const field = elementsIn(render(), {}).find((el) => el.type === 'input');
    assert.ok(field, 'API key input was not drawn');
    return field;
  };
  const type = (value) => {
    input().props.onChange({ target: { value } });
    render();
  };
  const saveButton = () => {
    const button = buttonLabeled(render(), saveLabel);
    assert.ok(button, 'Save button was not drawn');
    return button;
  };
  const save = async () => {
    const before = harness.saves.length;
    // The wizard offers Save only for a key its Test called valid.
    if (options.step) {
      await buttonLabeled(render(), STEP_TEST_LABEL).props.onClick();
      await turn();
    }
    const button = saveButton();
    assert.equal(button.props.disabled || button.props.loading, false, 'Save is off');
    const pending = button.props.onClick();
    await turn();
    assert.equal(harness.saves.length, before + 1, 'saveSteamApiKey was not called');
    return { pending };
  };
  const startSave = () => {
    type('KEY');
    return save();
  };
  return {
    render,
    input,
    type,
    save,
    startSave,
    saves: harness.saves,
    unmount: component.unmount,
    closed: () => closed,
    // What the page behind the dialog does with it. The dialog stays mounted and drawn either way.
    setOpen: (open) => {
      isOpen = open;
      return render();
    },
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
