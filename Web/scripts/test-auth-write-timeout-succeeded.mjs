import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import {
  guestAnswer,
  mountAuthWindow,
  signedInAnswer,
  unmountAuthWindow
} from './auth-provider-window.mjs';
import { hookStore, quietConsole, turns } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, errorAlertsIn, withStubs } from './component-tree.mjs';
import { slot } from './failure-attempt.mjs';
import { english, saveHarness, shippedUtils } from './lifted-handlers.mjs';
import { mountSignInPane } from './sign-in-pane.mjs';
import { loadAuthService, noAnswer, reply } from './sign-out-auth-service.mjs';
import {
  bindLifted,
  compileToUrl,
  compileTree,
  liftConstArrow,
  make,
  moduleUrl
} from './transpile-module.mjs';

const TIMEOUT_TEXT = english('errors.http.timeout');
const NO_ANSWER_TEXT = english('common.errors.changeNoAnswer');
const AUTHENTICATE_TAB = 'src/components/features/auth/AuthenticateTab.tsx';
const AUTHENTICATION_MANAGER = 'src/components/features/management/steam/AuthenticationManager.tsx';
const SERVICE_ID = 'service-1';
const STORED_SERVICE = {
  id: SERVICE_ID,
  kind: 'oidc',
  displayName: 'Company sign-in',
  environmentFields: []
};

const { requiresApiKey, usesOidc } = await import(await compileTree('../src/utils/accountMode.ts'));
const { signInServices } = await import(await compileTree('../src/utils/loginService.ts'));
const i18n = moduleUrl('export default { t: (key) => key };');
const { isAccountHolder } = await import(
  await compileToUrl('../src/services/auth.service.ts', {
    '@/i18n': i18n,
    '@utils/constants': moduleUrl(
      "export const getApiUrl = () => ''; export const APP_EVENTS = { SHOW_TOAST: 'show-toast' };"
    ),
    '@utils/antiforgery': moduleUrl('export const antiforgeryHeaders = () => ({});'),
    '@utils/error': await compileTree('../src/utils/error.ts', { '@/i18n': i18n }),
    '@utils/userInteractionTracker': moduleUrl(
      'export const hasRecentUserInteraction = () => false;'
    ),
    './apiError': moduleUrl(
      'export class ApiError extends Error {} export const assertOk = async (response) => response; export const assertOkOrGone = assertOk;'
    )
  })
);

const deadline = () => {
  throw new DOMException('The operation timed out.', 'TimeoutError');
};

const authStatus = (overrides = {}) => ({
  ...signedInAnswer('session-under-test', true),
  isMainAdmin: true,
  loginServices: [],
  incompleteLoginServices: [],
  ownerLoginServices: [],
  loginSetupPending: false,
  oidcPending: false,
  pendingLoginKind: null,
  ...overrides
});

/** `nextStatus` null: no status read after the write gets an answer. */
const withWindow = async (initialStatus, nextStatus, writePath, run, answerWrite = deadline) => {
  const tab = await mountAuthWindow(initialStatus, null);
  let written = false;
  try {
    globalThis.window.location = { reload: () => undefined, assign: () => undefined };
    globalThis.fetch = async (url) => {
      const address = String(url);
      if (address.endsWith('/api/auth/status')) {
        if (nextStatus === null && written) return noAnswer();
        return reply(200, nextStatus ?? initialStatus);
      }
      if (address.includes(writePath)) {
        written = true;
        return answerWrite();
      }
      throw new Error(`unexpected request: ${address}`);
    };
    const authService = await loadAuthService('en');
    return await quietConsole(() => run({ tab, authService }));
  } finally {
    unmountAuthWindow();
  }
};

function Alert({ children, ...props }) {
  return React.createElement('div', props, children);
}

function Button({ children, ...props }) {
  return React.createElement('button', props, children);
}

function ConfirmationModal({ children, ...props }) {
  return React.createElement('div', props, children);
}

function PasswordField() {
  return null;
}

function CredentialFields() {
  return null;
}

const runAuthenticateTab = async (nextStatus) =>
  withWindow(
    authStatus({ isAuthenticated: false, sessionType: null, accountId: null, isMainAdmin: false }),
    nextStatus,
    '/api/auth/login',
    async ({ tab, authService }) => {
      const originalSetTimeout = globalThis.setTimeout;
      const originalClearTimeout = globalThis.clearTimeout;
      const pendingTimers = [];
      let reloaded = 0;
      globalThis.window.location = {
        reload: () => {
          reloaded += 1;
        },
        assign: () => undefined
      };
      globalThis.setTimeout = (callback, ms, ...args) => {
        if (ms === 1500) {
          pendingTimers.push(() => callback(...args));
          return pendingTimers.length;
        }
        return originalSetTimeout(callback, ms, ...args);
      };
      globalThis.clearTimeout = (id) => {
        if (typeof id === 'number' && id <= pendingTimers.length) return;
        originalClearTimeout(id);
      };

      const notices = [];
      const utils = await shippedUtils(AUTHENTICATE_TAB);
      const { hooks, draw, unmount } = hookStore();
      try {
        const Tab = make(
          AUTHENTICATE_TAB,
          'AuthenticateTab',
          withStubs(AUTHENTICATE_TAB, {
            React: { ...React, ...hooks },
            ...hooks,
            useTranslation: () => ({ t: english }),
            useAuth: () => tab.auth(),
            useErrorHandler: () => ({ notifyError: () => undefined }),
            useNotifySuccess: () => ({ notifySuccess: (message) => notices.push(message) }),
            authService,
            requiresApiKey,
            usesOidc,
            signInServices,
            isAccountHolder,
            getErrorMessage: utils('getErrorMessage'),
            failedAttempt: utils('failedAttempt'),
            Alert,
            Button,
            CredentialFields
          })
        );
        const renderRaw = () => draw(() => Tab({}));
        let raw = renderRaw();
        let tree = elementsIn(raw);
        const fields = tree.find((element) => element.type === CredentialFields);
        fields.props.onChange('apiKey', 'key');
        fields.props.onChange('username', 'admin');
        fields.props.onChange('password', 'Password-1');
        raw = renderRaw();
        tree = elementsIn(raw);
        const form = tree.find((element) => element.type === 'form');
        form.props.onSubmit({ preventDefault: () => undefined });
        await turns(12);
        raw = renderRaw();
        return {
          alerts: errorAlertsIn(raw).map((element) => element.props.children),
          notices,
          reloadScheduled: pendingTimers.length > 0 || reloaded > 0
        };
      } finally {
        unmount();
        globalThis.setTimeout = originalSetTimeout;
        globalThis.clearTimeout = originalClearTimeout;
      }
    }
  );

const runSignInPaneRemove = async (nextStatus, answerWrite) =>
  withWindow(
    authStatus({ loginServices: [STORED_SERVICE] }),
    nextStatus,
    '/api/auth/login-services/',
    async ({ tab, authService }) => {
      const utils = await shippedUtils('src/components/features/user/SignInPane.tsx');
      const pane = mountSignInPane(() => tab.auth(), {
        Alert,
        Button,
        ConfirmationModal,
        PasswordField,
        authService,
        changeFailure: utils('changeFailure')
      });
      try {
        let raw = pane.drawOnce();
        let tree = elementsIn(raw);
        const removeButton = buttonLabeled(tree, 'accessSetup.remove');
        assert.ok(removeButton, 'expected remove button on SignInPane');
        removeButton.props.onClick();
        raw = pane.drawOnce();
        tree = elementsIn(raw);

        const passwordField = tree.find((element) => element.type === PasswordField);
        passwordField.props.onChange({ target: { value: 'key' } });
        raw = pane.drawOnce();
        tree = elementsIn(raw);

        const modal = tree.find(
          (element) =>
            element.type === ConfirmationModal &&
            String(element.props.title).includes('accessSetup.removeService')
        );
        assert.equal(modal?.props.opened, true, 'remove dialog must open');
        modal.props.onConfirm();
        await turns(12);
        raw = pane.drawOnce();
        tree = elementsIn(raw);

        const afterModal = tree.find(
          (element) =>
            element.type === ConfirmationModal &&
            String(element.props.title).includes('accessSetup.removeService')
        );
        return {
          opened: afterModal?.props.opened,
          alerts: errorAlertsIn(raw).map((element) => element.props.children)
        };
      } finally {
        pane.unmount();
      }
    },
    answerWrite
  );

const runManagerLogin = async (nextStatus) =>
  withWindow(
    authStatus({ isAuthenticated: false, sessionType: null, accountId: null, isMainAdmin: false }),
    nextStatus,
    '/api/auth/login',
    async ({ tab, authService }) => {
      const utils = await shippedUtils(AUTHENTICATION_MANAGER);
      const failure = slot(null);
      const succeeded = [];
      let modalOpen = true;
      const handleAuthenticate = bindLifted(
        liftConstArrow(AUTHENTICATION_MANAGER, 'handleAuthenticate'),
        {
          authenticateInProgressRef: { current: false },
          accountMode: 'apiKeyPassword',
          apiKey: 'key',
          accountUsername: 'admin',
          password: 'Password-1',
          setAuthError: failure.set,
          setAuthLoading: () => undefined,
          authService,
          isAccountHolder,
          refreshAuth: () => tab.auth().refreshAuth(),
          setShowAuthModal: (open) => {
            modalOpen = open;
          },
          clearCredentials: () => undefined,
          onSuccess: (message) => succeeded.push(message),
          t: english
        },
        {},
        utils
      );
      await handleAuthenticate();
      await turns(6);
      return {
        error: failure.value?.text ?? null,
        modalOpen,
        succeeded
      };
    }
  );

const runManagerGuest = async (nextStatus) =>
  withWindow(
    authStatus({ isAuthenticated: false, sessionType: null, accountId: null, isMainAdmin: false }),
    nextStatus,
    '/api/auth/guest',
    async ({ tab }) => {
      const utils = await shippedUtils(AUTHENTICATION_MANAGER);
      const failure = slot(null);
      const succeeded = [];
      const errors = [];
      let modalOpen = true;
      const handleStartGuestMode = bindLifted(
        liftConstArrow(AUTHENTICATION_MANAGER, 'handleStartGuestMode'),
        {
          startGuestSession: () => tab.auth().startGuestSession(),
          setAuthError: failure.set,
          onError: (title, message) => errors.push({ title, message }),
          setShowAuthModal: (open) => {
            modalOpen = open;
          },
          clearCredentials: () => undefined,
          onSuccess: (message) => succeeded.push(message),
          guestDurationHours: 6,
          t: english
        },
        {},
        utils
      );
      await handleStartGuestMode();
      await turns(6);
      return {
        error: failure.value?.text ?? null,
        modalOpen,
        succeeded,
        errors
      };
    }
  );

const runAccessSetupSave = async (
  nextStatus,
  confirmedCount = undefined,
  { initialStatus, answerWrite, ...bindings } = {}
) =>
  withWindow(
    initialStatus ?? authStatus({ accountMode: 'apiKeyPassword', authenticationEnabled: true }),
    nextStatus,
    '/api/auth/setup',
    async ({ tab, authService }) => {
      const utils = await shippedUtils('src/components/initialization/AccessSetup.tsx');
      const { save, calls } = saveHarness(
        () => ({}),
        {
          accountMode: 'apiKeyPassword',
          authService,
          refreshAuth: () => tab.auth().refreshAuth(),
          refreshSetupStatus: async () => undefined,
          showToast: () => undefined,
          getErrorMessage: utils('getErrorMessage'),
          getChangeErrorMessage: utils('getChangeErrorMessage'),
          t: english,
          ...bindings
        },
        utils
      );
      await save(confirmedCount);
      await turns(6);
      return {
        error: calls.errors.at(-1),
        wipeError: calls.wipeErrors.at(-1),
        wipeCount: calls.wipeCounts.at(-1),
        closed: calls.closed
      };
    },
    answerWrite
  );

/**
 * When a sign-in, guest start, connection removal, or access save times out on the browser side
 * while the server still finishes it, each screen must accept the refreshed state instead of
 * showing a timeout error.
 */
test('timed-out auth writes that succeeded on the server settle as succeeded across all four screens', async () => {
  const failures = [];

  const tabOk = await runAuthenticateTab(authStatus());
  if (tabOk.alerts.length > 0 || !tabOk.reloadScheduled) {
    failures.push(
      `AuthenticateTab (succeeded): alerts=${JSON.stringify(tabOk.alerts)}, reloadScheduled=${tabOk.reloadScheduled}`
    );
  }
  const tabStillOut = await runAuthenticateTab(
    authStatus({ isAuthenticated: false, sessionType: null, accountId: null, isMainAdmin: false })
  );
  if (!tabStillOut.alerts.includes(TIMEOUT_TEXT)) {
    failures.push(
      `AuthenticateTab (still signed out): expected timeout alert, got ${JSON.stringify(tabStillOut.alerts)}`
    );
  }

  const tabGuest = await runAuthenticateTab(guestAnswer('steam', null));
  if (!tabGuest.alerts.includes(TIMEOUT_TEXT) || tabGuest.reloadScheduled) {
    failures.push(
      `AuthenticateTab (guest, not an account): expected timeout alert without reload, got alerts=${JSON.stringify(tabGuest.alerts)}, reloadScheduled=${tabGuest.reloadScheduled}`
    );
  }

  const paneOk = await runSignInPaneRemove(authStatus({ loginServices: [] }));
  if (paneOk.opened !== false || paneOk.alerts.length > 0) {
    failures.push(
      `SignInPane (removed): opened=${paneOk.opened}, alerts=${JSON.stringify(paneOk.alerts)}`
    );
  }
  const paneStillThere = await runSignInPaneRemove(authStatus({ loginServices: [STORED_SERVICE] }));
  if (paneStillThere.opened !== true || !paneStillThere.alerts.includes(NO_ANSWER_TEXT)) {
    failures.push(
      `SignInPane (still listed): expected open dialog with the no-answer alert, got opened=${paneStillThere.opened}, alerts=${JSON.stringify(paneStillThere.alerts)}`
    );
  }
  const paneUnread = await runSignInPaneRemove(null);
  if (paneUnread.opened !== true || !paneUnread.alerts.includes(NO_ANSWER_TEXT)) {
    failures.push(
      `SignInPane (status unread): expected open dialog with the no-answer alert, got opened=${paneUnread.opened}, alerts=${JSON.stringify(paneUnread.alerts)}`
    );
  }
  const paneGone = await runSignInPaneRemove(authStatus({ loginServices: [] }), () =>
    reply(404, { error: 'Login service was not found' })
  );
  if (paneGone.opened !== false || paneGone.alerts.length > 0) {
    failures.push(
      `SignInPane (already gone): opened=${paneGone.opened}, alerts=${JSON.stringify(paneGone.alerts)}`
    );
  }
  const paneRefused = await runSignInPaneRemove(
    authStatus({ loginServices: [STORED_SERVICE] }),
    () => reply(401, { error: 'A valid API key is required' })
  );
  if (paneRefused.opened !== true || paneRefused.alerts.length !== 1) {
    failures.push(
      `SignInPane (wrong key): expected open dialog with one alert, got opened=${paneRefused.opened}, alerts=${JSON.stringify(paneRefused.alerts)}`
    );
  }

  const managerOk = await runManagerLogin(authStatus());
  if (managerOk.error !== null || managerOk.modalOpen || managerOk.succeeded.length !== 1) {
    failures.push(
      `AuthenticationManager login (succeeded): error=${JSON.stringify(managerOk.error)}, modalOpen=${managerOk.modalOpen}, succeeded=${managerOk.succeeded.length}`
    );
  }
  const managerStillOut = await runManagerLogin(
    authStatus({ isAuthenticated: false, sessionType: null, accountId: null, isMainAdmin: false })
  );
  if (
    managerStillOut.error !== TIMEOUT_TEXT ||
    !managerStillOut.modalOpen ||
    managerStillOut.succeeded.length !== 0
  ) {
    failures.push(
      `AuthenticationManager login (still signed out): expected timeout error and open modal, got error=${JSON.stringify(managerStillOut.error)}, modalOpen=${managerStillOut.modalOpen}, succeeded=${managerStillOut.succeeded.length}`
    );
  }
  const managerGuest = await runManagerLogin(guestAnswer('steam', null));
  if (
    managerGuest.error !== TIMEOUT_TEXT ||
    !managerGuest.modalOpen ||
    managerGuest.succeeded.length !== 0
  ) {
    failures.push(
      `AuthenticationManager login (guest, not an account): expected timeout error and open modal, got error=${JSON.stringify(managerGuest.error)}, modalOpen=${managerGuest.modalOpen}, succeeded=${managerGuest.succeeded.length}`
    );
  }

  const guestOk = await runManagerGuest(guestAnswer('steam', null));
  if (guestOk.error !== null || guestOk.modalOpen || guestOk.succeeded.length !== 1) {
    failures.push(
      `AuthenticationManager guest (succeeded): error=${JSON.stringify(guestOk.error)}, modalOpen=${guestOk.modalOpen}, succeeded=${guestOk.succeeded.length}`
    );
  }
  const guestStillOut = await runManagerGuest(
    authStatus({ isAuthenticated: false, sessionType: null, accountId: null, isMainAdmin: false })
  );
  if (
    guestStillOut.error !== TIMEOUT_TEXT ||
    !guestStillOut.modalOpen ||
    guestStillOut.succeeded.length !== 0
  ) {
    failures.push(
      `AuthenticationManager guest (still signed out): expected timeout error and open modal, got error=${JSON.stringify(guestStillOut.error)}, modalOpen=${guestStillOut.modalOpen}, succeeded=${guestStillOut.succeeded.length}`
    );
  }

  const accessOk = await runAccessSetupSave(
    authStatus({ accountMode: 'unauthenticated', authenticationEnabled: false })
  );
  if (accessOk.error !== null || accessOk.closed !== 1) {
    failures.push(
      `AccessSetup save (succeeded): error=${JSON.stringify(accessOk.error)}, closed=${accessOk.closed}`
    );
  }

  const accessFirstSetupOk = await runAccessSetupSave(
    authStatus({
      accountMode: 'apiKeyPassword',
      authenticationEnabled: true,
      authenticationSetupRequired: false
    }),
    undefined,
    {
      initialStatus: authStatus({
        accountMode: 'apiKeyPassword',
        authenticationEnabled: true,
        authenticationSetupRequired: true,
        isAuthenticated: false,
        sessionType: null,
        accountId: null,
        isMainAdmin: false
      }),
      authenticationSetupRequired: true,
      mode: 'apiKeyPassword',
      formValues: { mode: 'apiKeyPassword', apiKey: 'key' },
      formValuesRef: { current: { mode: 'apiKeyPassword', apiKey: 'key' } }
    }
  );
  if (
    accessFirstSetupOk.error !== null ||
    accessFirstSetupOk.wipeError !== null ||
    accessFirstSetupOk.closed !== 1
  ) {
    failures.push(
      `AccessSetup first setup (preselected mode saved): error=${JSON.stringify(accessFirstSetupOk.error)}, wipeError=${JSON.stringify(accessFirstSetupOk.wipeError)}, closed=${accessFirstSetupOk.closed}`
    );
  }

  const accessWipeOk = await runAccessSetupSave(
    authStatus({ accountMode: 'unauthenticated', authenticationEnabled: false }),
    2
  );
  if (
    accessWipeOk.wipeError !== null ||
    accessWipeOk.wipeCount !== null ||
    accessWipeOk.closed !== 1
  ) {
    failures.push(
      `AccessSetup confirmed wipe (succeeded): wipeError=${JSON.stringify(accessWipeOk.wipeError)}, wipeCount=${JSON.stringify(accessWipeOk.wipeCount)}, closed=${accessWipeOk.closed}`
    );
  }

  const accessStillOld = await runAccessSetupSave(
    authStatus({ accountMode: 'apiKeyPassword', authenticationEnabled: true })
  );
  const noAnswerText = english('common.errors.changeNoAnswer');
  if (accessStillOld.error !== noAnswerText || accessStillOld.closed !== 0) {
    failures.push(
      `AccessSetup save (unchanged): expected no-answer error and open wizard, got error=${JSON.stringify(accessStillOld.error)}, closed=${accessStillOld.closed}`
    );
  }

  assert.deepEqual(failures, [], failures.join('\n'));
});

/** A broken connection leaves open whether the server stored the change, as a timeout does. */
test('an access save whose connection broke reads the status again and closes when the server stored it', async () => {
  const stored = authStatus({ accountMode: 'unauthenticated', authenticationEnabled: false });
  const save = await runAccessSetupSave(stored, undefined, { answerWrite: noAnswer });
  assert.deepEqual([save.error, save.closed], [null, 1]);

  const wipe = await runAccessSetupSave(stored, 2, { answerWrite: noAnswer });
  assert.deepEqual([wipe.wipeError, wipe.wipeCount, wipe.closed], [null, null, 1]);

  const unchanged = await runAccessSetupSave(
    authStatus({ accountMode: 'apiKeyPassword', authenticationEnabled: true }),
    undefined,
    { answerWrite: noAnswer }
  );
  assert.deepEqual([unchanged.error, unchanged.closed], [NO_ANSWER_TEXT, 0]);
});
