import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { createComponent, hookStore, turns } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { openCodeStep } from './integration-sign-in-page.mjs';
import { ask, challenge, persistent } from './login-hook-drivers.mjs';
import { settle, make, MemoryStorage, translator, withBrowser } from './transpile-module.mjs';

/**
 * Enter in an empty Epic code box sends nothing and reports no failed sign-in, in every place that asks for the code:
 * the Prefill page, a container's dialog, Management > Integrations and the setup wizard.
 */

const MODAL = 'src/components/modals/auth/EpicAuthModal.tsx';
const AUTH_URL = { authUrl: 'https://epic.example/auth' };
const LINK = 'authorization-url';

/** The code box the shipped dialog draws for `state` and `actions`. */
const codeBox = ({ state, actions }) => {
  const store = hookStore();
  const Dialog = make(
    MODAL,
    'EpicAuthModal',
    withStubs(MODAL, {
      React: { ...React, ...store.hooks },
      ...store.hooks,
      useTranslation: () => ({ t: (key) => key }),
      useHeldValue: (value) => value
    })
  );
  const tree = store.draw(() =>
    Dialog({ opened: true, onClose: () => undefined, state, actions, dismissBehavior: 'hide' })
  );
  store.unmount();
  return elementsIn(tree, {}).find((element) => element.type === 'input');
};

const openPrefillPage = async (flow) => {
  const page = await flow.sessionDriver('Epic');
  flow.startReply = async () => ask('link-1', LINK, AUTH_URL);
  void page.logIn();
  await turns(3);
  return { view: page.render, close: () => undefined };
};

const openContainer = async (flow) => {
  flow.reply = { ...challenge('link-1', LINK), ...AUTH_URL, sessionId: 'session' };
  await flow.start();
  const epic = await flow.platformHook('../src/hooks/usePersistentEpicAuth.ts');
  const component = createComponent();
  return {
    view: () => component.render(() => epic.usePersistentEpicAuth()),
    close: component.unmount
  };
};

for (const [name, open] of [
  ['the Prefill page', openPrefillPage],
  ['a container', openContainer]
]) {
  test(`Epic on ${name}: Enter in an empty code box sends nothing and reports no failure`, async () => {
    const flow = await persistent(new MemoryStorage(), 'Epic');
    const { view, close } = await open(flow);
    try {
      const sent = () => flow.calls.filter(([call]) => call === 'submit').length;
      assert.equal(view().state.needsAuthorizationCode, true, 'the code step never opened');
      for (const typed of ['', '  ']) {
        view().actions.setAuthorizationCode(typed);
        codeBox(view()).props.onKeyPress({ key: 'Enter' });
        await turns(3);
        assert.equal(sent(), 0);
        assert.equal(view().state.error, null, `with "${typed}" typed`);
      }
      view().actions.setAuthorizationCode('12345');
      codeBox(view()).props.onKeyPress({ key: 'Enter' });
      await turns(3);
      assert.equal(sent(), 1, 'a typed code is not sent with Enter');
    } finally {
      close();
      flow.close();
    }
  });
}

test('Epic on Integrations and in the setup wizard: Enter in an empty code box sends nothing and reports no failure', async () => {
  const failed = translator('en')('common.errors.signInFailed', { platform: 'Epic Games' });
  await withBrowser(async (browser) => {
    for (const place of ['integrations', 'wizard']) {
      const opened = await openCodeStep(browser, 1440, { platform: 'Epic', place });
      const { context, page, server, box } = opened;
      try {
        await box.fill('');
        await box.press('Enter');
        await page.evaluate(settle);
        assert.equal(server.code, null, `${place}: an empty code was sent`);
        assert.equal(await page.getByText(failed).count(), 0, `${place}: a failure is shown`);
      } finally {
        await context.close();
      }
    }
  });
});
