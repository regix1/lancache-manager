import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { buttonLabeled, inert, ofType, withStubs } from './component-tree.mjs';
import { shippedUtils } from './lifted-handlers.mjs';
import { make } from './transpile-module.mjs';

/**
 * A sign-in button stays busy while the page leaves for the identity service. Back can show the
 * page the browser kept, with that busy state still in it, and the button then never works again.
 * These cases draw the four places that leave this way, start the sign-in, and show the page again.
 */

const google = { id: 'google', kind: 'google', displayName: 'Google', environmentFields: [] };

/** A sign-in form's service button: which service it shows as starting, and its click. */
const serviceButton = {
  busy: (tree) => ofType(tree, 'LoginServiceButtons')[0].props.starting !== null,
  click: (tree) => ofType(tree, 'LoginServiceButtons')[0].props.onStart(google)
};

const PLACES = [
  {
    place: 'the guest sign-in tab',
    file: 'src/components/features/auth/AuthenticateTab.tsx',
    name: 'AuthenticateTab',
    ...serviceButton
  },
  {
    place: 'the sign-in page',
    file: 'src/components/modals/auth/AuthenticationModal.tsx',
    name: 'AuthenticationModal',
    ...serviceButton
  },
  {
    place: 'the sign-in card in Management',
    file: 'src/components/features/management/steam/AuthenticationManager.tsx',
    name: 'AuthenticationManager',
    ...serviceButton
  },
  {
    place: 'the connection test of the access setup',
    file: 'src/components/initialization/AccessSetup.tsx',
    name: 'AccessSetup',
    busy: (tree) => buttonLabeled(tree, 'accessSetup.testConnection').props.loading,
    click: (tree) =>
      buttonLabeled(tree, 'accessSetup.testConnection').props.onClick({
        preventDefault: () => undefined
      })
  }
];

/** The component at `place`, drawn on a page of its own; `left` holds each address it left for. */
const openPlace = async ({ file, name, busy, click }) => {
  const { hooks, draw, unmount } = hookStore();
  const left = [];
  const listeners = { count: 0 };
  class Page extends EventTarget {
    location = {
      href: 'https://lancache.test/',
      origin: 'https://lancache.test',
      protocol: 'https:',
      hostname: 'lancache.test',
      search: '',
      assign: (url) => left.push(url)
    };
    history = { state: null, replaceState: () => undefined };
    isSecureContext = true;
    addEventListener(type, ...rest) {
      if (type === 'pageshow') listeners.count += 1;
      super.addEventListener(type, ...rest);
    }
    removeEventListener(type, ...rest) {
      if (type === 'pageshow') listeners.count -= 1;
      super.removeEventListener(type, ...rest);
    }
  }
  const window = new Page();
  const utils = await shippedUtils(file);
  const Component = make(file, name, {
    ...withStubs(
      file,
      {
        React: { ...React, ...hooks },
        ...hooks,
        window,
        useKeptPageShown: make('src/hooks/useKeptPageShown.ts', 'useKeptPageShown', {
          ...hooks,
          window
        }),
        useTranslation: () => ({ t: (key) => key }),
        useHeldValue: (value) => value,
        useTimeoutCallback: () => () => undefined,
        useAuth: () => ({
          accountMode: 'oidc',
          authMode: 'unauthenticated',
          authenticationEnabled: true,
          loginServices: [google],
          incompleteLoginServices: [],
          ownerLoginServices: [],
          loginSetupPending: true,
          pendingLoginKind: 'google',
          refreshAuth: async () => null
        }),
        useSetupStatus: () => ({ setupStatus: null, isSetupStatusKnown: false }),
        useGuestConfig: () => ({ guestDurationHours: 6, guestModeLocked: false }),
        useErrorHandler: () => ({ notifyError: assert.fail }),
        useNotifySuccess: () => ({ notifySuccess: () => undefined }),
        authService: {
          checkAuth: async () => ({ reachable: true, hasData: true }),
          startLogin: async () => ({ url: 'https://identity.test/' })
        },
        getApiUrl: () => ''
      },
      (local) => (/^[A-Z]/.test(local) ? inert(local) : utils(local))
    )
  });
  const tree = () => draw(() => Component({ opened: true, onAuthComplete: assert.fail }));
  tree();
  await turn();
  tree();
  return {
    left,
    listeners,
    busy: () => busy(tree()),
    signIn: async () => {
      click(tree());
      await turn();
    },
    show: (persisted) => window.dispatchEvent(Object.assign(new Event('pageshow'), { persisted })),
    unmount
  };
};

for (const at of PLACES) {
  test(`${at.place}: the button works again on a page the browser kept`, async () => {
    const page = await openPlace(at);
    await page.signIn();
    assert.deepEqual(page.left, ['https://identity.test/']);
    assert.equal(page.busy(), true, 'the button must stay busy while the page leaves');

    page.show(true);

    assert.equal(page.busy(), false, 'the button stayed busy after Back');
    await page.signIn();
    assert.equal(page.left.length, 2, 'the next click did not start the sign-in');
    assert.equal(page.listeners.count, 1);
    page.unmount();
    assert.equal(page.listeners.count, 0);
  });

  test(`${at.place}: a page shown for the first time leaves the button as it is`, async () => {
    const page = await openPlace(at);
    page.show(false);
    assert.equal(page.busy(), false);
    await page.signIn();
    page.show(false);
    assert.equal(page.busy(), true);
    page.unmount();
  });
}
