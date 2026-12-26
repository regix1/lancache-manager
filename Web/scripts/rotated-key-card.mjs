import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { inert as stub, withStubs } from './component-tree.mjs';
import { make, translator } from './transpile-module.mjs';
import { failedAttempt, isUnansweredError } from './failure-attempt.mjs';

/**
 * The shipped Settings card that rotates the API key, and the shipped new-key dialog it opens.
 * `mountCard`, `settle` and their stand-ins were moved unchanged from
 * `test-rotated-key-dismiss-without-refused-sign-out.mjs`; `drawDialog` and `textOf` from
 * `test-rotated-key-names-kept-accounts.mjs`.
 */

const COMPONENT = 'src/components/features/management/steam/AuthenticationManager.tsx';
const DIALOG = 'src/components/modals/auth/ApiKeyRotatedModal.tsx';
export const ROTATE_URL = '/api/api-keys/regenerate';
/** The answer key of a rotation that could not end every session (`ApiKeysController.cs`). */
export const SESSIONS_KEPT = 'management.auth.rotatedModal.sessionsKept';

export const ConfirmationModal = stub('ConfirmationModal');
export const ApiKeyRotatedModal = stub('ApiKeyRotatedModal');
export const Modal = stub('Modal');
export const Button = stub('Button');

/**
 * The shipped card on its own hook store, reading the provider through `auth`.
 *
 * @param {() => Record<string, unknown>} auth What the provider hands the app now.
 * @returns {(type: Function) => Record<string, unknown>[]} Draws the card, runs the effects whose
 *   dependencies changed, and returns the props of every element of `type` it drew.
 */
export const mountCard = (auth) => {
  const { hooks, draw } = hookStore();
  const Card = make(COMPONENT, 'AuthenticationManager', {
    ...withStubs(COMPONENT, {}),
    React: { ...React, ...hooks },
    ...hooks,
    ConfirmationModal,
    ApiKeyRotatedModal,
    Modal,
    Button,
    failedAttempt,
    useTranslation: () => ({ t: (key) => key }),
    useGuestConfig: () => ({ guestDurationHours: 6 }),
    useAuth: auth,
    useHeldValue: (value) => value,
    authService: {
      checkAuth: async () => ({ reachable: true, hasData: true, hasBeenInitialized: true })
    },
    requiresApiKey: () => false,
    usesOidc: () => false,
    signInServices: () => [],
    formatSessionTimeRemaining: () => null,
    getErrorMessage: (error) => String(error),
    getChangeErrorMessage: (error) => String(error),
    isUnansweredError,
    LONG_CHANGE_TIMEOUT_MS: 120000,
    ApiService: {
      getFetchOptions: (init) => init,
      handleResponse: async (response) => {
        if (!response.ok) throw new Error(`answered ${response.status}`);
        return response.json();
      }
    }
  });

  return (type) => {
    const tree = draw(() => Card({ onError: () => undefined, onSuccess: () => undefined }));
    const found = [];
    const walk = (node) => {
      if (Array.isArray(node)) {
        node.forEach(walk);
        return;
      }
      if (!React.isValidElement(node)) return;
      if (node.type === type) found.push(node.props);
      Object.values(node.props).forEach(walk);
    };
    walk(tree);
    return found;
  };
};

/**
 * Runs `action` while drawing the card each turn and answering every status read the provider
 * starts with `readAnswer`.
 *
 * @param {{ statusReads: Function[] }} tab The mounted window.
 * @param {(type: Function) => Record<string, unknown>[]} draw The mounted card.
 * @param {() => Promise<unknown>} action What the person does.
 * @param {Record<string, unknown>} readAnswer The answer to every status read until `action` ends.
 */
export const settle = async (tab, draw, action, readAnswer) => {
  let done = false;
  const running = action().finally(() => {
    done = true;
  });
  for (let step = 0; !done && step < 200; step += 1) {
    await turn();
    draw(Modal);
    while (tab.statusReads.length > 0) tab.statusReads.shift()(readAnswer);
  }
  await running;
};

/** Every string in an element tree, children and element-valued props alike. */
const textOf = (node) => {
  if (node === null || node === undefined || typeof node === 'boolean') return [];
  if (typeof node === 'string' || typeof node === 'number') return [String(node)];
  if (Array.isArray(node)) return node.flatMap(textOf);
  if (typeof node === 'object' && node.props)
    return Object.values(node.props).flatMap((value) =>
      typeof value === 'function' ? [] : textOf(value)
    );
  return [];
};

export const drawDialog = (locale, stageKey) => {
  const { hooks, draw } = hookStore();
  const Dialog = make(DIALOG, 'ApiKeyRotatedModal', {
    React: { ...React, ...hooks },
    useState: hooks.useState,
    useTranslation: () => ({ t: translator(locale) }),
    Key: stub('Key'),
    Modal: stub('Modal'),
    Button: stub('Button'),
    Alert: stub('Alert'),
    useCopyFeedback: () => [false, () => undefined],
    copyText: async () => true
  });
  return textOf(
    draw(() => Dialog({ opened: true, apiKey: 'lm_new', stageKey, onClose: () => undefined }))
  );
};
