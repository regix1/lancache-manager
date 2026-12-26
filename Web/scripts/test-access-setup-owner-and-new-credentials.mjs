import assert from 'node:assert/strict';
import { answers, openTab, waitFor } from './tab-page.mjs';
import {
  browserTest,
  builtAppOrigin,
  server,
  settle,
  stripNulls,
  translator
} from './transpile-module.mjs';

/**
 * The access settings of the built app (run `npm run build` first), opened at `?accessSetup=1` the
 * way a sign-in test returns to them. The form asks for the primary administrator, so it says so
 * when another account signs in there. And it asks for new credentials of a service that is already
 * connected: who may sign in through it and what its button is called are settings of their own, so
 * the form shows both and a save keeps them unless the owner changed them.
 * Runs only with PLAYWRIGHT_PATH set.
 */

const t = translator('en');
const FORM = '.access-setup';
const ISSUER = 'https://login.example.test';
const ALLOWED = ['anna-id', 'ben-id'];
const BUTTON_NAME = 'Company sign-in';

const connected = (changes = {}) => ({
  id: 'customOidc',
  kind: 'customOidc',
  displayName: BUTTON_NAME,
  environmentFields: [],
  allowedSubjects: ALLOWED,
  ...changes
});

/** Runs `steps` on the access settings of a server whose sign-in status has `status` over it. */
const onAccessSettings = async (browser, { status, signIn }, steps) => {
  const stub = answers();
  const app = {
    status: { ...stub['/api/auth/status'], ownerPasswordEnabled: true, ...status },
    saves: []
  };
  const rest = server(stub);
  const { context, page } = await openTab(browser, {
    width: 1440,
    language: 'en',
    tab: 'dashboard',
    route: async (route) => {
      const request = route.request();
      switch (`${request.method()} ${new URL(request.url()).pathname}`) {
        case 'GET /api/auth/status':
          return route.fulfill({ json: stripNulls(app.status) });
        case 'POST /api/auth/login':
          return signIn(route, app);
        case 'POST /api/auth/setup':
          app.saves.push(request.postDataJSON());
          return route.fulfill({
            json: {
              success: true,
              requiresOidcTest: true,
              requiresLoginTest: true,
              pendingLoginId: app.saves.at(-1).login.kind,
              callbackUrls: []
            }
          });
        default:
          return rest(route);
      }
    }
  });
  try {
    await page.goto(`${builtAppOrigin}/?accessSetup=1`);
    await page.locator(FORM).waitFor();
    await page.evaluate(settle);
    await steps(page, app);
  } finally {
    await context.close();
  }
};

const press = async (page, key) => {
  await page.getByRole('button', { name: t(key), exact: true }).click();
  await page.evaluate(settle);
};

// Signing in as the primary administrator

const MEMBER = {
  isMainAdmin: false,
  sessionType: 'user',
  accountId: 'account-member',
  sessionId: 'session-member'
};
const OTHER_ADMIN = {
  isMainAdmin: false,
  sessionType: 'admin',
  accountId: 'account-other-admin',
  sessionId: 'session-other-admin'
};
const OWNER = {
  isMainAdmin: true,
  sessionType: 'admin',
  accountId: 'account-admin',
  sessionId: 'session-owner'
};

/** The server accepts the credentials and starts a session of `account`. */
const signsIn = (account) => (route, app) => {
  app.status = { ...app.status, ...account };
  return route.fulfill({ json: { success: true, sessionType: account.sessionType } });
};

/** The password box of the form's own sign-in, which it draws only while it asks for the owner. */
const ownerPassword = (page) => page.locator(`${FORM} input[autocomplete="current-password"]`);

/** Types the owner's three fields and presses the sign-in button of the form. */
const signInOnTheForm = async (page) => {
  const form = page.locator(FORM);
  await form.locator('input[name="installation-key"]').fill('installation-key');
  await form.locator('input[autocomplete="username"]').fill('someone');
  await ownerPassword(page).fill('Correct-horse-7');
  const answered = page.waitForEvent('requestfinished', {
    predicate: (request) => request.url().endsWith('/api/auth/status')
  });
  await press(page, 'accessSetup.ownerSignInButton');
  await answered;
  await page.evaluate(settle);
};

/** The error message the form shows, or an empty text. */
const formError = async (page) =>
  (await page.locator(`${FORM} [role="alert"]:visible`).allInnerTexts()).join('\n').trim();

const saysWhy = async (page) => {
  await waitFor(
    async () => (await formError(page)) !== '',
    'the form took the credentials of an account that is not the primary administrator, asks for them again and says nothing'
  );
  assert.ok(
    await ownerPassword(page).isVisible(),
    'the form no longer offers the sign-in of the primary administrator'
  );
};

const WRONG_ACCOUNTS = {
  'a user in password mode': {
    status: { ...MEMBER, sessionId: 'session-earlier', accountMode: 'password' },
    signIn: signsIn(MEMBER)
  },
  'another administrator in API key and password mode': {
    status: { ...MEMBER, accountMode: 'apiKeyPassword' },
    signIn: signsIn(OTHER_ADMIN)
  },
  'an account whose sign-in got no answer': {
    status: { ...MEMBER, accountMode: 'password' },
    signIn: (route) => route.abort()
  }
};

for (const [account, scene] of Object.entries(WRONG_ACCOUNTS)) {
  browserTest(`the owner form says why ${account} is not enough`, (browser) =>
    onAccessSettings(browser, scene, async (page) => {
      await press(page, 'accessSetup.continue');
      await signInOnTheForm(page);
      await saysWhy(page);
    })
  );
}

browserTest('the owner form says why another account cannot go on with a waiting test', (browser) =>
  onAccessSettings(
    browser,
    {
      status: {
        ...MEMBER,
        accountMode: 'password',
        loginSetupPending: true,
        oidcPending: true,
        pendingLoginKind: 'customOidc'
      },
      signIn: signsIn(OTHER_ADMIN)
    },
    async (page) => {
      await page.locator(`${FORM} input[name="installation-key"]`).fill('installation-key');
      await press(page, 'accessSetup.testConnection');
      await signInOnTheForm(page);
      await saysWhy(page);
    }
  )
);

browserTest('the owner form goes on without a message for the primary administrator', (browser) =>
  onAccessSettings(
    browser,
    { status: { ...MEMBER, accountMode: 'password' }, signIn: signsIn(OWNER) },
    async (page) => {
      await press(page, 'accessSetup.continue');
      await signInOnTheForm(page);
      await ownerPassword(page).waitFor({ state: 'detached' });
      assert.equal(await formError(page), '');
    }
  )
);

// New credentials for a connected service

const allowedBox = (page) => page.locator(`${FORM} textarea[name="allowed-subjects"]`);
const nameBox = (page) => page.locator(`${FORM} input[name="connection-name"]`);

/** Opens the new credentials of the connected "Other" service and types all but the optional ones. */
const enterNewCredentials = async (page, issuer = ISSUER) => {
  await press(page, 'accessSetup.continue');
  await page.locator(`${FORM} input[name="login-kind"][value="customOidc"]`).check({ force: true });
  await press(page, 'accessSetup.reconfigure');
  await typeCredentials(page, issuer);
};

const typeCredentials = async (page, issuer) => {
  const form = page.locator(FORM);
  await form.locator('input[name="installation-key"]').fill('installation-key');
  if (issuer) await form.getByLabel(t('accessSetup.issuer')).fill(issuer);
  await form.getByLabel(t('accessSetup.clientId')).fill('new-client');
  await form.locator('input[name="oauth-client-secret"]').fill('new-secret');
};

/** Opens the optional settings of the service when the form keeps them closed. */
const showOptional = async (page) => {
  if ((await nameBox(page).count()) === 0) await press(page, 'accessSetup.advanced');
};

/** Presses Test connection and gives the service settings the page sent. */
const sentLogin = async (page, app) => {
  await press(page, 'accessSetup.testConnection');
  await waitFor(() => app.saves.length > 0, 'the page sent no new credentials');
  return app.saves[0].login;
};

/** The primary administrator of an installation whose "Other" service is `service`. */
const ownerWith = (service) => ({
  status: { accountMode: 'oidc', loginServices: [service], ownerLoginServices: [service.id] }
});

browserTest('new credentials show who is allowed and keep an untouched list', (browser) =>
  onAccessSettings(browser, ownerWith(connected()), async (page, app) => {
    await enterNewCredentials(page);
    assert.ok(
      await allowedBox(page).isVisible(),
      'the form opens without showing that the service has a list of allowed users'
    );
    assert.equal(
      await allowedBox(page).inputValue(),
      ALLOWED.join('\n'),
      'the box does not hold the users who are allowed now'
    );
    const login = await sentLogin(page, app);
    assert.equal(login.clientId, 'new-client');
    // Sent back, the list would allow an account again that was deleted while the form was open.
    assert.ok(!('allowedSubjects' in login), 'the untouched list was sent as if it had been typed');
  })
);

browserTest('new credentials show the name of the sign-in button and keep it', (browser) =>
  onAccessSettings(browser, ownerWith(connected()), async (page, app) => {
    await enterNewCredentials(page);
    await showOptional(page);
    assert.equal(
      await nameBox(page).inputValue(),
      BUTTON_NAME,
      'the box does not hold the name the button has now'
    );
    const login = await sentLogin(page, app);
    assert.equal(login.displayName, BUTTON_NAME, 'the save loses the name of the button');
  })
);

for (const [change, typed, sent] of [
  ['an emptied list', '', []],
  ['a shorter list', 'anna-id\n', ['anna-id']]
]) {
  browserTest(`new credentials send ${change}`, (browser) =>
    onAccessSettings(browser, ownerWith(connected()), async (page, app) => {
      await enterNewCredentials(page);
      await showOptional(page);
      assert.equal(await allowedBox(page).inputValue(), ALLOWED.join('\n'));
      await allowedBox(page).fill(typed);
      const login = await sentLogin(page, app);
      assert.deepEqual(login.allowedSubjects, sent);
    })
  );
}

/** No user of the stored list is in what the page sent. */
const namesNobody = (login) =>
  assert.ok(
    !ALLOWED.some((subject) => JSON.stringify(login).includes(subject)),
    `the page sent the users of the old list: ${JSON.stringify(login.allowedSubjects)}`
  );

browserTest('new credentials at another issuer do not take the old users along', (browser) =>
  onAccessSettings(browser, ownerWith(connected()), async (page, app) => {
    await enterNewCredentials(page, 'https://elsewhere.example.test');
    namesNobody(await sentLogin(page, app));
  })
);

browserTest('a list the environment sets is not sent with new credentials', (browser) =>
  onAccessSettings(
    browser,
    ownerWith(connected({ environmentFields: ['allowedSubjects'] })),
    async (page, app) => {
      await enterNewCredentials(page);
      namesNobody(await sentLogin(page, app));
    }
  )
);

browserTest('another service does not get the users of the connected one', (browser) =>
  onAccessSettings(browser, ownerWith(connected()), async (page, app) => {
    await enterNewCredentials(page);
    await page.locator(`${FORM} input[name="login-kind"][value="github"]`).check({ force: true });
    await page.evaluate(settle);
    await typeCredentials(page);
    const login = await sentLogin(page, app);
    assert.equal(login.kind, 'github');
    namesNobody(login);
  })
);
