import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { openCodeStep } from './integration-sign-in-page.mjs';
import { containerAtCodeStep, pageAtCodeStep, persistent } from './login-hook-drivers.mjs';
import { drawSignInDialog } from './steam-auth-modal.mjs';
import { settle, MemoryStorage, translator, withBrowser } from './transpile-module.mjs';

/**
 * Enter in an empty Epic code box sends nothing and reports no failed sign-in, in every place that asks for the code:
 * the Prefill page, a container's dialog, Management > Integrations and the setup wizard.
 */

const AUTH_URL = { authUrl: 'https://epic.example/auth' };

/** The code box the shipped dialog draws for `state` and `actions`. */
const codeBox = ({ state, actions }) => {
  const tree = drawSignInDialog('EpicAuthModal', { state, actions, dismissBehavior: 'hide' });
  return elementsIn(tree, {}).find((element) => element.type === 'input');
};

for (const [name, open] of [
  ['the Prefill page', pageAtCodeStep],
  ['a container', containerAtCodeStep]
]) {
  test(`Epic on ${name}: Enter in an empty code box sends nothing and reports no failure`, async () => {
    const flow = await persistent(new MemoryStorage(), 'Epic');
    const { render: view, unmount } = await open(flow, 'Epic', 'authorization-url', AUTH_URL);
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
      // A page is unmounted with its flow.
      unmount?.();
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
