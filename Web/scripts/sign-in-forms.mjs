/**
 * The places a person signs in with the API key, a password or a sign-in service: the two forms of
 * the built app (run `npm run build` first), and the dialog of Management > Settings drawn on its
 * own hook store. Each records the sign-in requests it sends.
 */

import assert from 'node:assert/strict';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { ofType, textsIn, withStubs } from './component-tree.mjs';
import { answers, GUEST, openTab, SIGNED_OUT } from './tab-page.mjs';
import { compileToUrl, make, server, stripNulls } from './transpile-module.mjs';

export const GITHUB = {
  id: 'github',
  kind: 'github',
  displayName: 'GitHub',
  environmentFields: []
};
export const KEY = 'installation-key';
export const OWNER = { username: 'owner', password: 'Correct-horse-7' };

export const FORMS = [
  { place: 'the sign-in page', visitor: SIGNED_OUT, tab: 'dashboard', form: 'form' },
  { place: 'the guest sign-in tab', visitor: GUEST, tab: 'authenticate', form: '.auth-upgrade' }
];

/**
 * Opens the form of `visitor` in `mode` with `loginServices`; `sent` holds every sign-in request, a
 * guest's included.
 */
export const onForm = async (browser, { visitor, tab, form, mode, loginServices }, steps) => {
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
      if (request.method() === 'POST' && /^\/api\/auth\/(login|oidc|guest$)/.test(pathname)) {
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

const COMPONENT = 'src/components/features/management/steam/AuthenticationManager.tsx';
const accountModeUrl = await compileToUrl('../src/utils/accountMode.ts');
const { requiresApiKey, usesOidc } = await import(accountModeUrl);
const loginServiceRules = await import(
  await compileToUrl('../src/utils/loginService.ts', { './accountMode': accountModeUrl })
);

export const openDialog = async (accountMode, loginServices) => {
  const sent = [];
  const { hooks, draw } = hookStore();
  const Card = make(
    COMPONENT,
    'AuthenticationManager',
    withStubs(COMPONENT, {
      React: { ...React, ...hooks },
      ...hooks,
      requiresApiKey,
      usesOidc,
      ...loginServiceRules,
      failedAttempt: (text) => ({ text, attempt: 0 }),
      isAccountHolder: () => true,
      useTranslation: () => ({ t: (key) => key }),
      useGuestConfig: () => ({ guestDurationHours: 6 }),
      useHeldValue: (value) => value,
      useAuth: () => ({
        authMode: 'unauthenticated',
        authenticationEnabled: true,
        accountMode,
        loginServices,
        refreshAuth: async () => null
      }),
      authService: {
        checkAuth: async () => ({ reachable: true, hasData: true, hasBeenInitialized: true }),
        login: async (...credentials) => {
          sent.push(['login', ...credentials]);
          return { success: true };
        },
        // Never answers: the browser leaves the page for the service once it does.
        startLogin: (...service) => {
          sent.push(['startLogin', ...service]);
          return new Promise(() => undefined);
        }
      }
    })
  );
  const drawn = () => draw(() => Card({}));
  const settle = async () => {
    for (let step = 0; step < 4; step += 1) {
      drawn();
      await turns(1);
    }
    return drawn();
  };
  /** The dialog's content as it is drawn now. */
  const content = async () => ofType(await settle(), 'Modal')[0].props.children;
  await settle();
  const open = ofType(drawn(), 'Button').find((button) =>
    textsIn(button).includes('management.auth.authenticate')
  );
  assert.ok(open, 'the card draws no sign-in button');
  open.props.onClick();
  return { content, sent };
};
