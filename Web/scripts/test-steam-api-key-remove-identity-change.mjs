import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { isUnansweredError } from './failure-attempt.mjs';
import { make } from './transpile-module.mjs';

/**
 * Removing the Steam Web API key creates a running notification. If the signed-in identity changes
 * while the DELETE request is in flight, the handler must clear or finish that notification rather
 * than returning early and leaving it running indefinitely.
 */

const STATUS_FILE = 'src/components/features/management/steam/SteamWebApiStatus.tsx';

const shippedFetch = globalThis.fetch;
test.afterEach(() => {
  globalThis.fetch = shippedFetch;
});

test('confirmRemoveApiKey clears its running notification when identity changes mid-request', async () => {
  const notifications = new Map();
  let nextId = 1;
  const addNotification = (note) => {
    const id = `note-${nextId++}`;
    notifications.set(id, { ...note, id });
    return id;
  };
  const updateNotification = (id, patch) => {
    const current = notifications.get(id);
    if (current) notifications.set(id, { ...current, ...patch });
  };
  const removeNotification = (id) => {
    notifications.delete(id);
  };

  let authState = {
    authenticationEnabled: true,
    authMode: 'authenticated',
    accountId: 'acc-1',
    sessionId: 'admin-1',
    isLoading: false
  };
  let resolveFetch;
  globalThis.fetch = () =>
    new Promise((resolve) => {
      resolveFetch = resolve;
    });

  const Button = (props) => React.createElement('button', props);
  const ConfirmationModal = (props) =>
    React.createElement('div', { 'data-confirm-modal': true, ...props });

  const { hooks, draw } = hookStore();
  const SteamWebApiStatus = make(STATUS_FILE, 'SteamWebApiStatus', {
    ...withStubs(STATUS_FILE, {}),
    React: { ...React, ...hooks },
    ...hooks,
    Button,
    ConfirmationModal,
    useTranslation: () => ({ t: (key) => key }),
    useAuth: () => authState,
    useNotifications: () => ({
      addNotification,
      updateNotification,
      removeNotification,
      scheduleAutoDismiss: () => undefined
    }),
    useSteamWebApiStatus: () => ({
      status: {
        version: 'V1WithKey',
        hasApiKey: true,
        isFullyOperational: true,
        canManage: true,
        lastChecked: '2026-11-29T00:00:00Z'
      },
      loading: false,
      error: null,
      refresh: async () => undefined
    }),
    usePicsProgress: () => ({ updateProgress: () => undefined }),
    useFormattedDateTime: () => '2026-11-29',
    ApiService: {
      getFetchOptions: (opts) => opts,
      handleResponse: async () => undefined
    },
    getErrorMessage: (err) => String(err),
    isUnansweredError
  });

  const render = () => draw(() => SteamWebApiStatus({}));
  let tree = render();
  await turn();

  // Open the remove confirmation modal by clicking the Remove Key button.
  const removeButton = elementsIn(tree).find(
    (el) => el.type === Button && el.props.color === 'destructive'
  );
  assert.ok(removeButton, 'expected Remove Key button to be rendered');
  removeButton.props.onClick();
  await turn();
  tree = render();
  await turn();

  // Confirm removal via ConfirmationModal.
  const confirmModal = elementsIn(tree).find(
    (el) => el.type === ConfirmationModal && el.props.opened
  );
  assert.ok(confirmModal, 'expected ConfirmationModal to be opened');
  const removePromise = confirmModal.props.onConfirm();
  await turn();

  assert.equal(notifications.size, 1, 'expected one running notification for key removal');
  const [cardId] = [...notifications.keys()];
  assert.equal(notifications.get(cardId)?.status, 'running');

  // Identity changes while the DELETE request is in flight.
  authState = {
    authenticationEnabled: true,
    authMode: 'unauthenticated',
    accountId: null,
    sessionId: null,
    isLoading: false
  };
  render();
  await turn();

  // Now the DELETE request finishes.
  resolveFetch({ ok: true, status: 200 });
  await removePromise;
  await turn();

  const finalNote = notifications.get(cardId);
  assert.ok(
    finalNote === undefined || finalNote.status !== 'running',
    `expected running notification ${cardId} to be removed or finished after identity change, but status is still "${finalNote?.status}"`
  );
});

test('confirmRemoveApiKey reports changeNoAnswer without an error line on timeout', async () => {
  const notifications = new Map();
  let nextId = 1;
  const addNotification = (note) => {
    const id = `note-${nextId++}`;
    notifications.set(id, { ...note, id });
    return id;
  };
  const updateNotification = (id, patch) => {
    const current = notifications.get(id);
    if (current) notifications.set(id, { ...current, ...patch });
  };
  globalThis.fetch = async () => {
    throw new DOMException('The operation timed out.', 'TimeoutError');
  };

  const Button = (props) => React.createElement('button', props);
  const ConfirmationModal = (props) =>
    React.createElement('div', { 'data-confirm-modal': true, ...props });
  const { hooks, draw } = hookStore();
  const SteamWebApiStatus = make(STATUS_FILE, 'SteamWebApiStatus', {
    ...withStubs(STATUS_FILE, {}),
    React: { ...React, ...hooks },
    ...hooks,
    Button,
    ConfirmationModal,
    useTranslation: () => ({ t: (key) => key }),
    useAuth: () => ({
      authenticationEnabled: true,
      authMode: 'authenticated',
      accountId: 'acc-1',
      sessionId: 'admin-1',
      isLoading: false
    }),
    useNotifications: () => ({
      addNotification,
      updateNotification,
      removeNotification: (id) => notifications.delete(id),
      scheduleAutoDismiss: () => undefined
    }),
    useSteamWebApiStatus: () => ({
      status: {
        version: 'V1WithKey',
        hasApiKey: true,
        isFullyOperational: true,
        canManage: true,
        lastChecked: '2026-11-29T00:00:00Z'
      },
      loading: false,
      error: null,
      refresh: async () => undefined
    }),
    usePicsProgress: () => ({ updateProgress: () => undefined }),
    useFormattedDateTime: () => '2026-11-29',
    ApiService: {
      getFetchOptions: (opts) => opts,
      handleResponse: async () => undefined
    },
    getErrorMessage: (err) => String(err),
    isUnansweredError
  });

  const render = () => draw(() => SteamWebApiStatus({}));
  let tree = render();
  await turn();
  elementsIn(tree)
    .find((el) => el.type === Button && el.props.color === 'destructive')
    .props.onClick();
  await turn();
  tree = render();
  await turn();
  await elementsIn(tree)
    .find((el) => el.type === ConfirmationModal && el.props.opened)
    .props.onConfirm();
  await turn();

  const [finalNote] = [...notifications.values()];
  assert.equal(finalNote.status, 'failed');
  assert.equal(finalNote.message, 'management.steamWebApi.removeModal.title');
  assert.equal(finalNote.error, 'common.errors.changeNoAnswer');
});
