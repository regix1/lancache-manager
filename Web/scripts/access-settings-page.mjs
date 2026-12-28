import { answers, openTab, waitFor } from './tab-page.mjs';
import { builtAppOrigin, server, settle, stripNulls, translator } from './transpile-module.mjs';

/** The access settings of the built app, opened at `?accessSetup=1`, for the tests of that form. */

const t = translator('en');
export const FORM = '.access-setup';

/**
 * Runs `steps` on the access settings of a server whose sign-in status has `status` over it.
 * `accountExists` is what its setup status says, and `signIn` answers the sign-in of the form.
 */
export const onAccessSettings = async (
  browser,
  { status, accountExists = true, signIn },
  steps
) => {
  const stub = answers();
  stub['/api/system/setup'] = { ...stub['/api/system/setup'], accountExists };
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

export const press = async (page, key) => {
  await page.getByRole('button', { name: t(key), exact: true }).click();
  await page.evaluate(settle);
};

export const allowedBox = (page) => page.locator(`${FORM} textarea[name="allowed-subjects"]`);
export const nameBox = (page) => page.locator(`${FORM} input[name="connection-name"]`);

/** Types the installation key into the access settings form. */
export const typeInstallationKey = (page) =>
  page.locator(`${FORM} input[name="installation-key"]`).fill('installation-key');

/** Types all but the optional settings of the service. */
export const typeCredentials = async (page, issuer) => {
  const form = page.locator(FORM);
  await typeInstallationKey(page);
  if (issuer) await form.getByLabel(t('accessSetup.issuer')).fill(issuer);
  await form.getByLabel(t('accessSetup.clientId')).fill('new-client');
  await form.locator('input[name="oauth-client-secret"]').fill('new-secret');
};

/** Opens the optional settings of the service when the form keeps them closed. */
export const showOptional = async (page) => {
  if ((await nameBox(page).count()) === 0) await press(page, 'accessSetup.advanced');
};

/** Presses Test connection and gives the service settings the page sent. */
export const sentLogin = async (page, app) => {
  await press(page, 'accessSetup.testConnection');
  await waitFor(() => app.saves.length > 0, 'the page sent no new credentials');
  return app.saves[0].login;
};
