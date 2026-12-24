import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { elementsIn, errorAlertsIn, textsIn, withStubs } from './component-tree.mjs';
import { failedAttempt } from './failure-attempt.mjs';
import { collectLeafPaths } from './source-contracts.mjs';
import {
  appTranslator,
  compileToUrl,
  compileTree,
  locales,
  make,
  moduleUrl
} from './transpile-module.mjs';

/**
 * A proxy in front of the API answers a request it could not pass on with its own HTML page (a 502
 * Bad Gateway), not the API's JSON. The first-admin and recover-main-admin screens of the setup
 * wizard must then show a sentence from the locale file, never the browser's JSON parser message
 * ("Unexpected token '<' ... is not valid JSON"). The shipped step is drawn with the shipped
 * `ApiService`, `getErrorMessage` and translator, and its POST answers with that page.
 */

globalThis.testTranslator = appTranslator;
const i18n = moduleUrl('export default globalThis.testTranslator;');
/** The service icons are drawings; the test only loads ApiService. */
const serviceIcons = Object.fromEntries(
  ['SteamIcon', 'EpicIcon', 'BlizzardIcon', 'RiotIcon', 'XboxIcon'].map((name) => [
    `@components/ui/${name}`,
    moduleUrl(`export const ${name} = () => null;`)
  ])
);
// The interaction tracker listens to DOM events and the antiforgery header reads a page cookie;
// this test has no page.
const { default: ApiService } = await import(
  await compileTree('../src/services/api.service.ts', {
    ...serviceIcons,
    '@/i18n': i18n,
    '../utils/userInteractionTracker': moduleUrl(
      'export const hasRecentUserInteraction = () => false;'
    ),
    '../utils/antiforgery': moduleUrl('export const antiforgeryHeaders = () => ({});'),
    '@services/auth.service': moduleUrl('export default { sessionId: null };')
  })
);
const apiError = await import(await compileTree('../src/services/apiError.ts', { '@/i18n': i18n }));
const { getErrorMessage } = await import(
  await compileTree('../src/utils/error.ts', { '@/i18n': i18n })
);
const { validateAccountCredentials } = await import(
  await compileToUrl('../src/utils/accountCredentials.ts')
);

const STEP = 'src/components/initialization/steps/AdminAccountStep.tsx';
// The step warns about an insecure page only off a secure context.
globalThis.window = { isSecureContext: true };

/** Every string the English locale holds: what a translated sentence reads as. */
const englishSentences = new Set(
  [...collectLeafPaths(locales.en)].map((path) =>
    appTranslator.getResource('en', 'translation', path)
  )
);

const GATEWAY_PAGE = '<html><head><title>502 Bad Gateway</title></head><body>nginx</body></html>';

test('the first-admin and recovery screens read a proxy 502 page as a translated sentence', async () => {
  await appTranslator.changeLanguage('en');
  const t = appTranslator.t.bind(appTranslator);
  const shipped = globalThis.fetch;
  const shown = {};
  try {
    for (const recovering of [false, true]) {
      const posted = [];
      globalThis.fetch = async (url) => {
        posted.push(String(url));
        return new Response(GATEWAY_PAGE, {
          status: 502,
          headers: { 'Content-Type': 'text/html' }
        });
      };
      const { hooks, draw, unmount } = hookStore();
      const Step = make(
        STEP,
        'AdminAccountStep',
        withStubs(STEP, {
          React: { ...React, ...hooks },
          ...hooks,
          ...apiError,
          useTranslation: () => ({ t }),
          useSetupStatus: () => ({
            setupStatus: { mainAdminRecoveryAvailable: recovering },
            refreshSetupStatus: async () => undefined
          }),
          useAuth: () => ({ refreshAuth: async () => undefined }),
          ApiService,
          API_BASE: '/api',
          getErrorMessage,
          getChangeErrorMessage: getErrorMessage,
          validateAccountCredentials,
          failedAttempt,
          noAutofill: {}
        })
      );
      try {
        const view = () => draw(() => Step({}));
        const type = (placeholderKey, value) => {
          const box = elementsIn(view(), {}).find(
            (element) => element.props.placeholder === t(placeholderKey)
          );
          assert.ok(box, `the step draws the ${placeholderKey} box`);
          box.props.onChange({ target: { value } });
        };
        type('initialization.adminAccount.usernamePlaceholder', 'owner');
        type('initialization.adminAccount.passwordPlaceholder', 'Correct-Horse-42-Battery');
        type('initialization.adminAccount.confirmPasswordPlaceholder', 'Correct-Horse-42-Battery');
        type('initialization.adminAccount.apiKeyPlaceholder', 'lm_test_key');

        view().props.onSubmit({ preventDefault: () => undefined });
        await turns(8);

        const screen = recovering ? 'recover-main-admin' : 'first-admin';
        assert.deepEqual(posted, [`/api/account-setup/${screen}`], `the ${screen} form is sent`);
        const alerts = errorAlertsIn(view());
        assert.equal(alerts.length, 1, `the ${screen} screen shows one error box`);
        shown[screen] = textsIn(alerts[0]).join(' ');
      } finally {
        unmount();
      }
    }
  } finally {
    globalThis.fetch = shipped;
  }

  const untranslated = Object.entries(shown)
    .filter(([, text]) => !englishSentences.has(text))
    .map(([screen, text]) => `${screen}: "${text}"`);
  assert.deepEqual(
    untranslated,
    [],
    'a proxy 502 page shows text that is not a sentence from the locale file'
  );
});
