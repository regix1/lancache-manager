import assert from 'node:assert/strict';
import { FORMS, GITHUB, KEY, onForm, OWNER } from './sign-in-forms.mjs';
import { browserTest } from './transpile-module.mjs';

/**
 * The sign-in forms of the built app (run `npm run build` first) in single sign-on, after the only
 * service came from environment variables that are gone. The server still takes the password of the
 * main administrator, so both forms offer it: the page of a visitor who is signed out and the tab
 * where a guest signs in. While a service is left, they offer that service.
 * Runs only with PLAYWRIGHT_PATH set.
 */

const MODES = [
  { mode: 'oidc', keyBoxes: 0 },
  { mode: 'apiKeyOidc', keyBoxes: 1 }
];

/** Runs `act`, which sends a sign-in request, and waits for the answer. */
const sending = async (page, act) => {
  const answered = page.waitForEvent('requestfinished', {
    predicate: (request) => request.method() === 'POST' && request.url().includes('/api/auth/'),
    timeout: 5000
  });
  await act();
  await answered;
};

for (const { place, visitor, tab, form } of FORMS) {
  for (const { mode, keyBoxes } of MODES) {
    browserTest(`${place} takes the owner's password in ${mode} with no service`, (browser) =>
      onForm(
        browser,
        { visitor, tab, form, mode, loginServices: [] },
        async (shown, page, sent) => {
          const key = shown.locator('input[name="installation-key"]');
          const username = shown.locator('input[autocomplete="username"]');
          const password = shown.locator('input[autocomplete="current-password"]');
          assert.deepEqual(
            {
              key: await key.count(),
              username: await username.count(),
              password: await password.count()
            },
            { key: keyBoxes, username: 1, password: 1 },
            `${place} draws the wrong boxes: ${await shown.innerText()}`
          );

          if (keyBoxes > 0) await key.fill(KEY);
          await username.fill(OWNER.username);
          await password.fill(OWNER.password);
          await sending(page, () => password.press('Enter'));

          assert.deepEqual(
            sent.map((request) => request.pathname),
            ['/api/auth/login']
          );
          const { body } = sent[0];
          assert.deepEqual(
            { username: body.username, password: body.password, apiKey: body.apiKey || '' },
            { ...OWNER, apiKey: keyBoxes > 0 ? KEY : '' }
          );
        }
      )
    );

    browserTest(`${place} offers the service that is left in ${mode}`, (browser) =>
      onForm(
        browser,
        { visitor, tab, form, mode, loginServices: [GITHUB] },
        async (shown, page, sent) => {
          if (keyBoxes > 0) await shown.locator('input[name="installation-key"]').fill(KEY);
          await sending(page, () => shown.locator('.login-service-button--github').click());
          assert.deepEqual(
            sent.map((request) => [request.pathname, request.body.loginId, request.body.apiKey]),
            [['/api/auth/login/start', 'github', keyBoxes > 0 ? KEY : '']]
          );
        }
      )
    );
  }
}
