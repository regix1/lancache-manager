import assert from 'node:assert/strict';
import {
  FORM,
  allowedBox,
  onAccessSettings,
  press,
  sentLogin,
  showOptional,
  typeCredentials
} from './access-settings-page.mjs';
import { browserTest, settle, translator } from './transpile-module.mjs';

/**
 * The access settings of the built app (run `npm run build` first), opened at `?accessSetup=1`. A
 * list of the people allowed to sign in can be stored on the server without the sign-in status
 * naming it; `allowedSubjectsHidden` on the service then says that there is one. The page says so in
 * place of the box, which would look like an empty list. A person who types new credentials then and
 * leaves the list alone must not replace it: a list in the save is one the page showed or the person
 * typed.
 * Runs only with PLAYWRIGHT_PATH set.
 */

const t = translator('en');

// Connected, and the status does not say who may sign in through it.
const connected = { id: 'github', kind: 'github', displayName: 'GitHub', environmentFields: [] };
const withHiddenList = { ...connected, allowedSubjectsHidden: true };
const nobodySignedIn = {
  isAuthenticated: false,
  isMainAdmin: false,
  sessionType: undefined,
  sessionId: undefined,
  accountId: undefined,
  expiresAt: undefined
};

// `told` is what the status answers when it says that a list is stored.
const UNNAMED_LISTS = {
  'sign-in is off and the server could not read the accounts': {
    accountExists: false,
    told: { loginServices: [withHiddenList] },
    status: {
      authenticationEnabled: false,
      accountMode: 'unauthenticated',
      isMainAdmin: false,
      accountId: undefined,
      loginServices: [connected]
    }
  },
  'single sign-on is on and every account was deleted': {
    accountExists: false,
    told: { loginServices: [withHiddenList] },
    status: { ...nobodySignedIn, accountMode: 'oidc', loginServices: [connected] }
  },
  'the stored service lost its secret': {
    accountExists: true,
    told: { incompleteLoginServices: [withHiddenList] },
    status: { accountMode: 'password', ownerPasswordEnabled: true }
  },
  'the stored service lost its secret and keeps another variable': {
    accountExists: true,
    told: { incompleteLoginServices: [{ ...withHiddenList, environmentFields: ['displayName'] }] },
    status: {
      accountMode: 'password',
      ownerPasswordEnabled: true,
      incompleteLoginServices: [{ ...connected, environmentFields: ['displayName'] }]
    }
  }
};

const NOTHING_STORED = {
  'the first setup': {
    accountExists: false,
    status: { ...nobodySignedIn, accountMode: 'oidc' }
  },
  'a connected service without a list': {
    accountExists: true,
    status: {
      accountMode: 'oidc',
      loginServices: [{ ...connected, allowedSubjects: [], allowedSubjectsHidden: false }],
      ownerLoginServices: ['github']
    }
  }
};

/** Opens the settings, types new GitHub credentials, runs `more` and gives the service the page sent. */
const savedService = async (browser, { status, accountExists }, more) => {
  let login;
  const scene = { accountExists, status: { ownerPasswordEnabled: false, ...status } };
  await onAccessSettings(browser, scene, async (page, app) => {
    const form = page.locator(FORM);
    await form.locator('input[name="account-mode"][value="oidc"]').check({ force: true });
    await press(page, 'accessSetup.continue');
    await form.locator('input[name="login-kind"][value="github"]').check({ force: true });
    await page.evaluate(settle);
    if (status.loginServices) await press(page, 'accessSetup.reconfigure');
    await typeCredentials(page);
    await more?.(page);
    login = await sentLogin(page, app);
    assert.equal(login.clientId, 'new-client');
  });
  return login;
};

for (const [when, scene] of Object.entries(UNNAMED_LISTS)) {
  browserTest(`the save leaves the allowed users alone when ${when}`, async (browser) => {
    const login = await savedService(browser, scene);
    assert.ok(
      !('allowedSubjects' in login),
      `the page was not told who is allowed and nobody typed a list, yet the save replaces the stored one with ${JSON.stringify(login.allowedSubjects)}`
    );
  });
}

for (const [when, { accountExists, status, told }] of Object.entries(UNNAMED_LISTS)) {
  browserTest(`the page says that a list is stored when ${when}`, async (browser) => {
    const scene = { accountExists, status: { ...status, ...told } };
    const login = await savedService(browser, scene, async (page) => {
      await showOptional(page);
      assert.equal(
        await allowedBox(page).count(),
        0,
        'a list of allowed users is stored, and the page shows an empty box for it'
      );
      assert.ok(
        await page
          .locator(FORM)
          .getByText(t('accessSetup.allowedSubjectsHidden'), { exact: true })
          .isVisible(),
        'the page shows no box and does not say that a list is stored'
      );
    });
    assert.ok(
      !('allowedSubjects' in login),
      `the list was left alone, yet the save replaces the stored one with ${JSON.stringify(login.allowedSubjects)}`
    );
  });
}

for (const [when, scene] of Object.entries(NOTHING_STORED)) {
  browserTest(`the empty box shows and a list typed in it is sent: ${when}`, async (browser) => {
    const login = await savedService(browser, scene, async (page) => {
      await showOptional(page);
      assert.equal(await allowedBox(page).inputValue(), '');
      await allowedBox(page).fill('anna-id\nben-id');
    });
    assert.deepEqual(login.allowedSubjects, ['anna-id', 'ben-id']);
  });
}
