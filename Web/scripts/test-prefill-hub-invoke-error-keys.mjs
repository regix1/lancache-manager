import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import { challenge, guest } from './login-hook-drivers.mjs';
import { mountPanel } from './prefill-panel.mjs';

/**
 * SignalR hub `invoke` catches in `PrefillPanel` and `usePrefillSteamAuth` must surface translated
 * i18n keys (`prefill.log.failedClearTempCache`, `prefill.auth.errors.confirmationSendFailed`,
 * `prefill.auth.errors.signInStepFailed`) rather than raw `Error.message` text, while preserving
 * structured `BeginLoginAsync` stage-key refusals and shipping all 6 active locale keys in `en`
 * and `zh`.
 */

const HUB_FAULT = 'hub_invoke_exception_detail';
const EXPECTED_LOCALE_KEYS = [
  'management.auth.errors.keySaveFailed',
  'prefill.log.failedClearTempCache',
  'prefill.auth.errors.confirmationSendFailed',
  'prefill.auth.errors.signInStepFailed',
  'management.themes.notifications.previewFailed',
  'management.themes.notifications.restoreFailed'
];

const readLocaleKey = (locale, dottedKey) => {
  const root = JSON.parse(
    readFileSync(new URL(`../src/i18n/locales/${locale}.json`, import.meta.url), 'utf8')
  );
  return dottedKey.split('.').reduce((node, segment) => node?.[segment], root);
};

test('PrefillPanel clear-temp and all 7 usePrefillSteamAuth hub invoke catches surface i18n keys while keeping structured refusals', async () => {
  const failures = [];

  {
    const panel = await mountPanel({
      signalR: {
        session: { id: 'session-1', status: 'Active', loginAttempt: null, maxConcurrentRuns: 1 },
        hubConnection: {
          current: {
            invoke: async () => {
              throw new Error(HUB_FAULT);
            }
          }
        }
      }
    });
    try {
      await quietConsole(() => panel.propsOf('PrefillCommandButtons').onCommandClick('clear-temp'));
      await panel.settle();
      const errorEntries = panel.logs.filter((entry) => entry.type === 'error');
      if (
        errorEntries.length !== 1 ||
        errorEntries[0].message !== 'prefill.log.failedClearTempCache'
      ) {
        failures.push(
          `PrefillPanel clear-temp expected prefill.log.failedClearTempCache, got: ${JSON.stringify(errorEntries)}`
        );
      }
    } finally {
      panel.unmount();
    }
  }

  {
    const flow = guest(undefined, 'steam');
    try {
      await flow.start();
      flow.provide = async () => {
        throw new Error(HUB_FAULT);
      };
      const onChallenge = flow.socket.handlers.get('CredentialChallenge');
      await quietConsole(async () => {
        const pending = onChallenge({
          sessionId: 'session',
          challenge: challenge('confirm-1', 'device-confirmation')
        });
        await new Promise((resolve) => setTimeout(resolve, 320));
        await pending;
      });
      await turns(2);
      const shown = flow.render();
      if (shown.state.error !== 'prefill.auth.errors.confirmationSendFailed') {
        failures.push(
          `device-confirmation ack catch expected prefill.auth.errors.confirmationSendFailed, got: ${JSON.stringify(shown.state.error)}`
        );
      }
    } finally {
      flow.unmount();
    }
  }

  {
    const flow = guest(undefined, 'steam');
    try {
      flow.reply = challenge('twofa-1', '2fa');
      await flow.start();
      flow.provide = async () => {
        throw new Error(HUB_FAULT);
      };
      let current = flow.render();
      current.actions.setTwoFactorCode('123456');
      current = flow.render();
      await quietConsole(() => current.actions.handleAuthenticate());
      const shown = flow.render();
      if (shown.state.error !== 'prefill.auth.errors.signInStepFailed') {
        failures.push(
          `2FA submit catch expected prefill.auth.errors.signInStepFailed, got: ${JSON.stringify(shown.state.error)}`
        );
      }
    } finally {
      flow.unmount();
    }
  }

  {
    const flow = guest(undefined, 'steam');
    try {
      flow.reply = challenge('email-1', 'steamguard');
      await flow.start();
      flow.provide = async () => {
        throw new Error(HUB_FAULT);
      };
      let current = flow.render();
      current.actions.setEmailCode('654321');
      current = flow.render();
      await quietConsole(() => current.actions.handleAuthenticate());
      const shown = flow.render();
      if (shown.state.error !== 'prefill.auth.errors.signInStepFailed') {
        failures.push(
          `email-code submit catch expected prefill.auth.errors.signInStepFailed, got: ${JSON.stringify(shown.state.error)}`
        );
      }
    } finally {
      flow.unmount();
    }
  }

  {
    const flow = guest(undefined, 'epic');
    try {
      flow.reply = {
        ...challenge('epic-url-1', 'authorization-url'),
        authUrl: 'https://epic.example'
      };
      let current = flow.render();
      await current.actions.handleAuthenticate();
      current = flow.render();
      current.actions.setAuthorizationCode('epic-code');
      flow.provide = async () => {
        throw new Error(HUB_FAULT);
      };
      current = flow.render();
      await quietConsole(() => current.actions.handleAuthenticate());
      const shown = flow.render();
      if (shown.state.error !== 'prefill.auth.errors.signInStepFailed') {
        failures.push(
          `Epic authorization-code catch expected prefill.auth.errors.signInStepFailed, got: ${JSON.stringify(shown.state.error)}`
        );
      }
    } finally {
      flow.unmount();
    }
  }

  for (const serviceId of ['epic', 'xbox', 'steam']) {
    const faultFlow = guest(undefined, serviceId);
    try {
      const rejected = Promise.reject(new Error(HUB_FAULT));
      rejected.catch(() => undefined);
      faultFlow.reply = rejected;
      let current = faultFlow.render();
      if (serviceId === 'steam') {
        current.actions.setUsername('player');
        current.actions.setPassword('secret');
        current = faultFlow.render();
      }
      await quietConsole(() => current.actions.handleAuthenticate());
      const shown = faultFlow.render();
      if (shown.state.error !== 'prefill.auth.errors.signInStepFailed') {
        failures.push(
          `${serviceId} start catch expected prefill.auth.errors.signInStepFailed, got: ${JSON.stringify(shown.state.error)}`
        );
      }
    } finally {
      faultFlow.unmount();
    }

    const refusalFlow = guest(undefined, serviceId);
    try {
      refusalFlow.refusal = {
        challenge: null,
        stageKey: 'errors.prefill.loginAlreadyActive',
        context: null
      };
      let current = refusalFlow.render();
      if (serviceId === 'steam') {
        current.actions.setUsername('player');
        current.actions.setPassword('secret');
        current = refusalFlow.render();
      }
      await quietConsole(() => current.actions.handleAuthenticate());
      const shown = refusalFlow.render();
      if (shown.state.error !== 'errors.prefill.loginAlreadyActive') {
        failures.push(
          `${serviceId} structured refusal expected errors.prefill.loginAlreadyActive, got: ${JSON.stringify(shown.state.error)}`
        );
      }
    } finally {
      refusalFlow.unmount();
    }
  }

  for (const locale of ['en', 'zh']) {
    for (const key of EXPECTED_LOCALE_KEYS) {
      const value = readLocaleKey(locale, key);
      if (typeof value !== 'string' || value.trim().length === 0) {
        failures.push(`missing ${locale} locale entry for ${key}`);
      }
    }
  }

  assert.deepEqual(failures, []);
});
