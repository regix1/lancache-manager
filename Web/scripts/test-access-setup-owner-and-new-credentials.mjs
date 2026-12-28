import assert from 'node:assert/strict';
import {
  FORM,
  allowedBox,
  nameBox,
  onAccessSettings,
  press,
  sentLogin,
  showOptional,
  typeCredentials
} from './access-settings-page.mjs';
import { waitFor } from './tab-page.mjs';
import { browserTest, settle, translator } from './transpile-module.mjs';

/**
 * The access settings of the built app (run `npm run build` first), opened at `?accessSetup=1` the
 * way a sign-in test returns to them. The form asks for the primary administrator, so it says so
 * when another account signs in there. And it asks for new credentials of a service that is already
 * connected: who may sign in through it and what its button is called are settings of their own, so
 * the form shows both and a save keeps them unless the owner changed them.
 * Runs only with PLAYWRIGHT_PATH set.
 */

const t = translator('en');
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

// Owner sign-in with single sign-on over plain HTTP

const googleService = {
  id: 'google',
  kind: 'google',
  displayName: 'Google',
  environmentFields: []
};
const appleService = {
  id: 'apple',
  kind: 'apple',
  displayName: 'Apple',
  environmentFields: []
};
const googleHttpsNote = () =>
  t('accessSetup.ssoRequiresHttps', { name: t('accessSetup.services.google.title') });
const ownerSignInButton = (page) =>
  page.getByRole('button', { name: t('accessSetup.ownerSignInButton'), exact: true });
const typeInstallationKey = (page) =>
  page.locator(`${FORM} input[name="installation-key"]`).fill('installation-key');

for (const [label, loginServices] of [
  ['mode oidc with no service', []],
  ['one usable service not linked to the owner', [googleService]]
]) {
  browserTest(
    `an owner with ${label} gets password boxes and can sign in over plain HTTP`,
    (browser) =>
      onAccessSettings(
        browser,
        {
          status: {
            ...MEMBER,
            accountMode: 'oidc',
            loginServices,
            ownerLoginServices: []
          },
          signIn: signsIn(OWNER)
        },
        async (page) => {
          await press(page, 'accessSetup.continue');
          await typeInstallationKey(page);
          assert.equal(
            await ownerPassword(page).count(),
            1,
            'the owner without a usable service did not get password boxes'
          );
          assert.equal(
            await page.getByText(googleHttpsNote(), { exact: true }).count(),
            0,
            'a Google HTTPS warning blocked password sign-in'
          );
          assert.equal(
            await ownerSignInButton(page).isEnabled(),
            true,
            'the sign-in button was disabled for password sign-in'
          );
          await signInOnTheForm(page);
          await ownerPassword(page).waitFor({ state: 'detached' });
          assert.equal(
            await page.getByText(googleHttpsNote(), { exact: true }).count(),
            1,
            'after owner sign-in the picked Google service must be blocked over plain HTTP'
          );
        }
      )
  );
}

for (const [label, pickPassword] of [
  ['staying on single sign-on', false],
  ['switching to username and password', true]
]) {
  browserTest(
    `an owner with Google as their own service stays blocked over plain HTTP when ${label}`,
    (browser) =>
      onAccessSettings(
        browser,
        {
          status: {
            ...MEMBER,
            accountMode: 'oidc',
            loginServices: [googleService],
            ownerLoginServices: [googleService.id]
          }
        },
        async (page) => {
          if (pickPassword) {
            await page.locator(`${FORM} input[name="account-mode"][value="password"]`).check({
              force: true
            });
            await page.evaluate(settle);
          }
          await press(page, 'accessSetup.continue');
          await typeInstallationKey(page);
          assert.equal(
            await ownerPassword(page).count(),
            0,
            'an owner with their own service should see the service sign-in, not password boxes'
          );
          assert.equal(
            await page.getByText(googleHttpsNote(), { exact: true }).count(),
            1,
            'the Google HTTPS warning is missing'
          );
          assert.equal(
            await ownerSignInButton(page).isEnabled(),
            false,
            'the Google sign-in button must stay disabled over plain HTTP'
          );
        }
      )
  );
}

browserTest(
  'an owner with Apple alone as their own service sees the Apple address warning over plain HTTP',
  (browser) =>
    onAccessSettings(
      browser,
      {
        status: {
          ...MEMBER,
          accountMode: 'oidc',
          loginServices: [appleService],
          ownerLoginServices: [appleService.id]
        }
      },
      async (page) => {
        await press(page, 'accessSetup.continue');
        await typeInstallationKey(page);
        assert.equal(await ownerPassword(page).count(), 0);
        assert.equal(
          await page.getByText(t('accessSetup.services.apple.addresses'), { exact: true }).count(),
          1,
          'the Apple address warning is missing'
        );
        assert.equal(
          await page.getByText(googleHttpsNote(), { exact: true }).count(),
          0,
          'a Google warning appeared for an Apple-only owner'
        );
        assert.equal(await ownerSignInButton(page).isEnabled(), false);
      }
    )
);

browserTest(
  'a first installation picking single sign-on with Google stays blocked over plain HTTP',
  (browser) =>
    onAccessSettings(
      browser,
      {
        accountExists: false,
        status: { accountMode: 'password', authenticationSetupRequired: true }
      },
      async (page) => {
        await page.locator(`${FORM} input[name="account-mode"][value="oidc"]`).check({
          force: true
        });
        await page.evaluate(settle);
        await press(page, 'accessSetup.continue');
        await typeInstallationKey(page);
        assert.equal(
          await page.getByText(googleHttpsNote(), { exact: true }).count(),
          1,
          'the Google HTTPS warning is missing on a first installation'
        );
        assert.equal(
          await page
            .getByRole('button', { name: t('accessSetup.testConnection'), exact: true })
            .isEnabled(),
          false,
          'Test connection must stay disabled for Google over plain HTTP'
        );
      }
    )
);

// New credentials for a connected service

/** Opens the new credentials of the connected "Other" service and types all but the optional ones. */
const enterNewCredentials = async (page, issuer = ISSUER) => {
  await press(page, 'accessSetup.continue');
  await page.locator(`${FORM} input[name="login-kind"][value="customOidc"]`).check({ force: true });
  await press(page, 'accessSetup.reconfigure');
  await typeCredentials(page, issuer);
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

// The service lost a setting it needs, such as a secret file that cannot be read, so it is not in
// force. Its list and its name are still stored, and typing the missing setting must keep both.
browserTest('a stored service that lacks a setting shows its list and its name', (browser) =>
  onAccessSettings(
    browser,
    { status: { accountMode: 'oidc', incompleteLoginServices: [connected()] } },
    async (page, app) => {
      await press(page, 'accessSetup.continue');
      assert.equal(
        await page.getByText(t('accessSetup.environment.incomplete')).count(),
        0,
        'the page blames environment variables that set nothing'
      );
      await typeCredentials(page, ISSUER);
      await showOptional(page);
      assert.equal(await allowedBox(page).inputValue(), ALLOWED.join('\n'));
      assert.equal(await nameBox(page).inputValue(), BUTTON_NAME);
      const login = await sentLogin(page, app);
      assert.ok(!('allowedSubjects' in login), 'the untouched list was sent as if typed');
      assert.ok(!('displayName' in login), 'the untouched name was sent as if typed');
    }
  )
);

browserTest(
  'a list and a name emptied on a service that lacks a setting are sent empty',
  (browser) =>
    onAccessSettings(
      browser,
      { status: { accountMode: 'oidc', incompleteLoginServices: [connected()] } },
      async (page, app) => {
        await press(page, 'accessSetup.continue');
        await typeCredentials(page, ISSUER);
        await showOptional(page);
        await allowedBox(page).fill('');
        await nameBox(page).fill('');
        const login = await sentLogin(page, app);
        assert.deepEqual([login.allowedSubjects, login.displayName], [[], '']);
      }
    )
);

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
