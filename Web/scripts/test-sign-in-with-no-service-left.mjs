import assert from 'node:assert/strict';
import { answers, GUEST, openTab } from './tab-page.mjs';
import { browserTest, server, stripNulls } from './transpile-module.mjs';

/**
 * The sign-in forms of the built app (run `npm run build` first) in single sign-on, after the only
 * service came from environment variables that are gone. The server still takes the password of the
 * main administrator, so both forms offer it: the page of a visitor who is signed out and the tab
 * where a guest signs in. While a service is left, they offer that service.
 * Runs only with PLAYWRIGHT_PATH set.
 */

const SIGNED_OUT = {
  isAuthenticated: false,
  sessionType: null,
  sessionId: null,
  accountId: null,
  isMainAdmin: false,
  expiresAt: null
};
const GITHUB = { id: 'github', kind: 'github', displayName: 'GitHub', environmentFields: [] };
const OWNER = { username: 'owner', password: 'Correct-horse-7' };
const KEY = 'installation-key';

const FORMS = [
  { place: 'the sign-in page', visitor: SIGNED_OUT, tab: 'dashboard', form: 'form' },
  { place: 'the guest sign-in tab', visitor: GUEST, tab: 'authenticate', form: '.auth-upgrade' }
];
const MODES = [
  { mode: 'oidc', keyBoxes: 0 },
  { mode: 'apiKeyOidc', keyBoxes: 1 }
];

/** Opens the form of `visitor` in `mode` with `loginServices`; `sent` holds every sign-in request. */
const onForm = async (browser, { visitor, tab, form, mode, loginServices }, steps) => {
  const stub = answers();
  const status = stripNulls({
    ...stub['/api/auth/status'],
    ...visitor,
    accountMode: mode,
    loginServices,
    ownerPasswordEnabled: true
  });
  const rest = server(stub);
  const sent = [];
  const { context, page } = await openTab(browser, {
    width: 1440,
    language: 'en',
    tab,
    shown: form,
    route: (route) => {
      const request = route.request();
      const { pathname } = new URL(request.url());
      if (pathname === '/api/auth/status') return route.fulfill({ json: status });
      if (request.method() === 'POST' && /^\/api\/auth\/(login|oidc)/.test(pathname)) {
        sent.push({ pathname, body: request.postDataJSON() });
        return route.fulfill({ status: 401, json: { error: 'Refused' } });
      }
      return rest(route);
    }
  });
  try {
    await steps(page.locator(form), page, sent);
  } finally {
    await context.close();
  }
};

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
