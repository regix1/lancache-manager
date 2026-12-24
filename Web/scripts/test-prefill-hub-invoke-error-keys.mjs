import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import { challenge, CODE_STEPS, persistent, sendCode } from './login-hook-drivers.mjs';
import { mountPanel } from './prefill-panel.mjs';
import { compileTree, MemoryStorage, moduleUrl } from './transpile-module.mjs';

/**
 * The clear of the temporary cache, a hub call of `PrefillPanel`, and every request of a sign-in on that page
 * show a translated sentence when they fail, never the exception's own text. Each key named here stands in `en`
 * and in `zh`.
 */

const HUB_FAULT = 'hub_invoke_exception_detail';
const REQUEST_FAULT = new TypeError('Failed to fetch');
// The shipped reader of a failure, with each text drawn as its key.
const errorUrl = await compileTree('../src/utils/error.ts', {
  '@/i18n': moduleUrl('export default { t: (key) => key };')
});
const EXPECTED_LOCALE_KEYS = [
  'management.auth.errors.keySaveFailed',
  'prefill.log.failedClearTempCache',
  'prefill.auth.errors.confirmationSendFailed',
  'common.errors.serverUnreachable',
  'management.themes.notifications.previewFailed',
  'management.themes.notifications.restoreFailed'
];

const readLocaleKey = (locale, dottedKey) => {
  const root = JSON.parse(
    readFileSync(new URL(`../src/i18n/locales/${locale}.json`, import.meta.url), 'utf8')
  );
  return dottedKey.split('.').reduce((node, segment) => node?.[segment], root);
};

test('the clear of the temporary cache and each request of a sign-in show a translated sentence when they fail', async () => {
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

  for (const [type, [service]] of Object.entries(CODE_STEPS)) {
    const flow = await persistent(new MemoryStorage(), service, false, errorUrl);
    try {
      const page = await flow.sessionDriver(service);
      flow.startReply = async () => ({ ...challenge('code', type), sessionId: 'page' });
      await page.logIn();
      flow.provide = async () => {
        throw REQUEST_FAULT;
      };
      await sendCode(page, type);
      const { error } = page.render().state;
      if (error !== 'common.errors.serverUnreachable') {
        failures.push(
          `${type} submit expected common.errors.serverUnreachable, got: ${JSON.stringify(error)}`
        );
      }
    } finally {
      flow.close();
    }
  }

  for (const service of ['Epic', 'Xbox', 'Steam']) {
    const flow = await persistent(new MemoryStorage(), service, false, errorUrl);
    try {
      const page = await flow.sessionDriver(service);
      flow.startReply = async () => {
        throw REQUEST_FAULT;
      };
      await page.logIn();
      const { error } = page.render().state;
      if (error !== 'common.errors.serverUnreachable') {
        failures.push(
          `${service} start expected common.errors.serverUnreachable, got: ${JSON.stringify(error)}`
        );
      }
    } finally {
      flow.close();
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
