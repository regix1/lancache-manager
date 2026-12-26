import assert from 'node:assert/strict';
import React from 'react';
import { elementsIn, ofType, withStubs } from './component-tree.mjs';
import { FORMS, GITHUB, KEY, onForm, openDialog, OWNER } from './sign-in-forms.mjs';
import { attributesOf, parseSource, shippedTsx } from './source-contracts.mjs';
import { canPress, waitFor } from './tab-page.mjs';
import { browserTest, compileToUrl, english, make, settle } from './transpile-module.mjs';

/**
 * Enter in the API key box, with the API key and single sign-on. With one sign-in service connected
 * it starts that service, as the one button does. With two or more it does nothing, since only the
 * person knows which one. With none left the boxes ask for a password, and Enter signs in with it.
 * It never sends the key without a password, which the server refuses and the page then calls a
 * wrong key, and it never presses the guest button of the same form. Checked on every screen that
 * draws the shared boxes in the mode of the installation.
 * Runs only with PLAYWRIGHT_PATH set, on the built app (run `npm run build` first).
 */

const MODE = 'apiKeyOidc';
const BOXES = 'src/components/ui/CredentialFields.tsx';
const { requiresApiKey, usesOidc } = await import(
  await compileToUrl('../src/utils/accountMode.ts')
);
const GOOGLE = { ...GITHUB, id: 'google', kind: 'google', displayName: 'Google' };

const login = ({ username, password }) => `password sign-in as "${username}" with "${password}"`;
const start = (id, key) => `start of ${id} with "${key}"`;
const CASES = [
  { services: [], expected: [login(OWNER)] },
  { services: [GITHUB], expected: [start('github', KEY)] },
  { services: [GITHUB, GOOGLE], expected: [] }
];

const requestOf = ({ pathname, body }) => {
  if (pathname === '/api/auth/login') return login(body);
  if (pathname === '/api/auth/login/start') return start(body.loginId, body.apiKey);
  return pathname;
};

/** Presses Enter in `form` of the built app and returns what that sent and pressed. */
const enterOnForm =
  (form, offersGuest = false) =>
  async (browser, { services, expected }) => {
    let done;
    await onForm(
      browser,
      { ...form, mode: MODE, loginServices: services },
      async (shown, page, sent) => {
        const guest = page.getByRole('button', {
          name: english('modals.auth.guestMode.continueButton', { count: 6 }),
          exact: true
        });
        if (offersGuest) {
          await waitFor(() => canPress(guest), 'the page offers no guest mode');
          await guest.evaluate((button) =>
            button.addEventListener('click', () => button.setAttribute('data-pressed', ''))
          );
        }
        const key = shown.locator('input[name="installation-key"]');
        await key.fill(KEY);
        if (services.length === 0) {
          await shown.locator('input[name="username"]').fill(OWNER.username);
          await shown.locator('input[name="password"]').fill(OWNER.password);
        }
        await key.press('Enter');
        if (expected.length > 0) await waitFor(() => sent.length > 0, 'Enter sent nothing');
        await page.evaluate(settle);
        const pressed = offersGuest && (await guest.getAttribute('data-pressed')) !== null;
        done = pressed ? ['press of the guest button'] : [];
        if (expected.length === 0) {
          // The page sends its requests in order, so one that Enter sent goes out before this one.
          const last = services.at(-1);
          const started = start(last.id, KEY);
          await shown.locator(`.login-service-button--${last.kind}`).click();
          await waitFor(
            () => sent.some((request) => requestOf(request) === started),
            'the button of the service started no sign-in'
          );
          done.push(...sent.map(requestOf).filter((request) => request !== started));
        } else {
          done.push(...sent.map(requestOf));
        }
      }
    );
    return done;
  };

/** The same Enter in the Management dialog, which has no form around its boxes. */
const enterInDialog = async (_browser, { services }) => {
  const { content, sent } = await openDialog(MODE, services);
  const boxes = async () => ofType(await content(), 'CredentialFields')[0].props;
  const typed = services.length === 0 ? { apiKey: KEY, ...OWNER } : { apiKey: KEY };
  for (const [field, value] of Object.entries(typed)) (await boxes()).onChange(field, value);
  const Boxes = make(
    BOXES,
    'CredentialFields',
    withStubs(BOXES, {
      React,
      requiresApiKey,
      usesOidc,
      noAutofill: {},
      useTranslation: () => ({ t: (text) => text })
    })
  );
  const key = elementsIn(Boxes(await boxes()), {}).find(
    (element) => element.props.name === 'installation-key'
  );
  assert.equal(key.props.value, KEY, 'the dialog did not take the key');
  key.props.onKeyDown({ key: 'Enter', preventDefault: () => undefined });
  await content();
  return sent.map(([call, ...values]) =>
    call === 'login'
      ? login({ username: values[1], password: values[2] })
      : start(values[0], values[1])
  );
};

const [SIGN_IN_PAGE, GUEST_TAB] = FORMS;
/** How to press Enter on each screen that draws the boxes, by the screen's file. */
const SCREENS = {
  'Web/src/components/modals/auth/AuthenticationModal.tsx': enterOnForm(SIGN_IN_PAGE, true),
  'Web/src/components/features/auth/AuthenticateTab.tsx': enterOnForm(GUEST_TAB),
  'Web/src/components/features/management/steam/AuthenticationManager.tsx': enterInDialog
};

/** The files that draw the boxes, but for those that always draw them for a password. */
const callers = () =>
  shippedTsx()
    .filter(({ shown, text }) =>
      attributesOf(parseSource(shown, text), 'CredentialFields').some(
        ({ accountMode }) => accountMode !== '"password"'
      )
    )
    .map(({ shown }) => shown);

browserTest(
  'Enter in the API key box starts the one connected service, and nothing when there are more',
  async (browser) => {
    const found = callers();
    assert.ok(found.length > 0, 'no screen draws the sign-in boxes');
    const wrong = [];
    for (const file of found) {
      assert.ok(SCREENS[file], `${file} draws the sign-in boxes and this test does not open it`);
      for (const step of CASES) {
        const done = await SCREENS[file](browser, step);
        if (JSON.stringify(done) !== JSON.stringify(step.expected))
          wrong.push(
            `${file}, ${step.services.length} services: Enter did [${done.join(', ')}], ` +
              `not [${step.expected.join(', ')}]`
          );
      }
    }
    assert.deepEqual(wrong, [], wrong.join('\n'));
  }
);
