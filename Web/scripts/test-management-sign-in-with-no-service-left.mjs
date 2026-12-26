import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { elementsIn, ofType, textsIn, withStubs } from './component-tree.mjs';
import { compileToUrl, make } from './transpile-module.mjs';

/**
 * Management > Settings, signed out in single sign-on, after the only sign-in service came from
 * environment variables that are gone. The dialog asks the primary administrator for the password
 * the server still takes. While a service is left, the dialog offers that service.
 */

const COMPONENT = 'src/components/features/management/steam/AuthenticationManager.tsx';
const accountModeUrl = await compileToUrl('../src/utils/accountMode.ts');
const { requiresApiKey, usesOidc } = await import(accountModeUrl);
const { signInMode, signInServices, signInTextKey } = await import(
  await compileToUrl('../src/utils/loginService.ts', { './accountMode': accountModeUrl })
);
const GITHUB = { id: 'github', kind: 'github', displayName: 'GitHub', environmentFields: [] };

const openDialog = async (accountMode, loginServices) => {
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
      signInMode,
      signInServices,
      signInTextKey,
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
        startOidc: async () => {
          sent.push(['startOidc']);
          return { url: '' };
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

for (const [mode, boxes, key] of [
  ['oidc', 'password', ''],
  ['apiKeyOidc', 'apiKeyPassword', 'installation-key']
]) {
  test(`the dialog takes the owner's password in ${mode} with no service`, async () => {
    const { content, sent } = await openDialog(mode, []);
    const fields = ofType(await content(), 'CredentialFields')[0].props;
    assert.equal(fields.accountMode, boxes, 'the dialog draws the wrong boxes');
    const [intro] = elementsIn(await content()).filter((element) => element.type === 'p');
    assert.equal(intro.props.children, 'accessSetup.login.noService');

    if (key) fields.onChange('apiKey', key);
    fields.onChange('username', 'owner');
    fields.onChange('password', 'Correct-horse-7');
    const submit = ofType(await content(), 'Button').find((button) =>
      textsIn(button).includes('management.auth.authenticate')
    );
    assert.ok(submit, 'the dialog draws no sign-in button');
    assert.equal(submit.props.disabled, false, 'the filled form cannot be sent');
    await submit.props.onClick();
    assert.deepEqual(sent, [['login', key, 'owner', 'Correct-horse-7']]);
  });

  test(`the dialog offers the service that is left in ${mode}`, async () => {
    const { content } = await openDialog(mode, [GITHUB]);
    const tree = await content();
    assert.equal(ofType(tree, 'CredentialFields')[0].props.accountMode, mode);
    assert.deepEqual(ofType(tree, 'LoginServiceButtons')[0].props.services, [GITHUB]);
    const [intro] = elementsIn(tree).filter((element) => element.type === 'p');
    assert.equal(intro.props.children, `accessSetup.login.${mode}`);
  });
}
