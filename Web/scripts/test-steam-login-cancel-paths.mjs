import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import { openCodeStep } from './integration-sign-in-page.mjs';
import { waitFor } from './tab-page.mjs';
import {
  bindLifted,
  browserTest,
  collectNodes,
  liftConstArrow,
  parseSource,
  settle,
  translator
} from './transpile-module.mjs';

/**
 * The two ways a Steam sign-in is abandoned without the server being told.
 *
 * The phone-approval wait outlives the request that started it. While it runs the account is marked
 * as signing in and every later attempt is refused with "a Steam sign-in is already in progress",
 * for up to two minutes. Dismissing the modal and the setup wizard send the cancel. Switching to
 * manual code entry is not an abandon: the typed code goes into the phone wait's own sign-in.
 * The cases in a browser need a build and `PLAYWRIGHT_PATH`.
 */

const translate = translator('en');

const MODAL_PATH = 'src/components/modals/auth/SteamAuthModal.tsx';
const WIZARD_STEP_PATH = 'src/components/initialization/steps/SteamPicsAuthStep.tsx';

/** The switch-to-manual-code handler as the modal runs it. */
const runSwitchToManualCode = () => {
  const calls = { cancelRequest: 0, cancelLogin: 0, actions: [] };
  const record =
    (name) =>
    (...args) =>
      calls.actions.push([name, ...args]);

  bindLifted(liftConstArrow(MODAL_PATH, 'handleSwitchToManualCode'), {
    state: {},
    cancelPendingRequest: () => {
      calls.cancelRequest += 1;
    },
    onCancelLogin: () => {
      calls.cancelLogin += 1;
    },
    actions: {
      setWaitingForMobileConfirmation: record('setWaitingForMobileConfirmation'),
      setNeedsTwoFactor: record('setNeedsTwoFactor'),
      setUseManualCode: record('setUseManualCode'),
      setTwoFactorCode: record('setTwoFactorCode')
    }
  })();

  return calls;
};

// The phone approval keeps waiting while the code is typed: the code goes into the same Steam
// sign-in, so ending that sign-in here makes the server refuse the code as expired.
test('switching to manual code entry keeps the phone wait the code is typed into', () => {
  const calls = runSwitchToManualCode();
  assert.equal(calls.cancelLogin, 0, 'the switch ended the sign-in the code is meant for');
});

test('switching to manual code entry still opens the code box', () => {
  assert.deepEqual(runSwitchToManualCode().actions, [
    ['setWaitingForMobileConfirmation', false],
    ['setNeedsTwoFactor', true],
    ['setUseManualCode', true],
    ['setTwoFactorCode', '']
  ]);
});

test('switching to manual code entry ends no sign-in through the hook or the prop', () => {
  let hookCancels = 0;
  let propCancels = 0;
  const noop = () => undefined;

  bindLifted(liftConstArrow(MODAL_PATH, 'handleSwitchToManualCode'), {
    state: { canAuthenticate: true },
    cancelPendingRequest: noop,
    onCancelLogin: () => {
      propCancels += 1;
    },
    actions: {
      cancelLogin: () => {
        hookCancels += 1;
      },
      setWaitingForMobileConfirmation: noop,
      setNeedsTwoFactor: noop,
      setUseManualCode: noop,
      setTwoFactorCode: noop
    }
  })();

  assert.equal(hookCancels, 0, 'the switch ended the sign-in through the hook');
  assert.equal(propCancels, 0, 'the switch ended the sign-in through the prop');
});

test('a sign-in that succeeded does not cancel itself', async () => {
  let cancelLogins = 0;
  let closes = 0;
  const submitting = [];

  const handleSubmit = bindLifted(liftConstArrow(MODAL_PATH, 'handleSubmit'), {
    state: {},
    isSubmitting: false,
    loading: false,
    inputMissing: false,
    setIsSubmitting: (value) => submitting.push(value),
    handleAuthenticate: async () => true,
    onClose: () => {
      closes += 1;
    },
    onCancelLogin: () => {
      cancelLogins += 1;
    }
  });

  await handleSubmit();

  assert.equal(closes, 1);
  assert.equal(cancelLogins, 0);
  assert.deepEqual(submitting, [true, false]);
});

for (const place of ['integrations', 'wizard']) {
  browserTest(
    `${place}: Cancel ends a sign-in at once while the page still asks what became of its code`,
    async (browser) => {
      for (const width of [1440, 390]) {
        const opened = await openCodeStep(browser, width, { place });
        const { context, page, server, dialog, back, button, sendCode } = opened;
        try {
          const attempt = server.attemptId;
          server.holdReads = true;
          await sendCode();
          server.code.resolve('lost');
          await waitFor(
            () => server.reads.some((read) => read.asksEnding),
            'the page never asked how the sign-in ended'
          );
          const label = `${width} px`;
          assert.equal(await back.isEnabled(), true, `${label}: Cancel is off`);
          // Two presses, the second one before the dialog has faded out.
          await back.evaluate(async (cancel) => {
            cancel.click();
            await new Promise((resolve) => globalThis.setTimeout(resolve));
            if (!cancel.isConnected) throw new Error('the dialog was gone before the second press');
            cancel.click();
          });
          await waitFor(() => server.cancels.length > 0, 'the sign-in was never canceled');
          await page
            .getByText(translate('modals.steamAuth.emailVerification.title'))
            .waitFor({ state: 'detached' });
          await page.evaluate(settle);
          assert.deepEqual(server.cancels, [attempt], `${label}: cancels sent`);

          // The held read of the canceled sign-in keeps nothing off in the next one.
          if (place === 'integrations') {
            await page.locator('.steam-integration .mgmt-row__actions button').first().click();
            await dialog.locator('input[type="text"]').fill('alice');
            await dialog.locator('input[type="password"]').fill('secret');
            assert.equal(
              await button('modals.steamAuth.actions.login').isEnabled(),
              true,
              `${label}: the next sign-in cannot start`
            );
          }
        } finally {
          await context.close();
        }
      }
    }
  );
}

test('the setup wizard hands the modal a cancel of its own', () => {
  const sourceFile = parseSource(WIZARD_STEP_PATH, ts.ScriptKind.TSX);
  const modals = collectNodes(
    sourceFile,
    (node) =>
      ts.isJsxSelfClosingElement(node) && node.tagName.getText(sourceFile) === 'SteamAuthModal'
  );

  assert.equal(modals.length, 1, `expected exactly one SteamAuthModal in ${WIZARD_STEP_PATH}`);
  const attributes = modals[0].attributes.properties.map((property) =>
    property.name?.getText(sourceFile)
  );
  assert.ok(
    attributes.includes('onCancelLogin'),
    'the wizard runs the same in-process sign-in, so its dismiss has to reach the server too'
  );
});

test('the wizard cancel calls the endpoint the dismiss path already uses', () => {
  let cancels = 0;

  bindLifted(liftConstArrow(WIZARD_STEP_PATH, 'handleCancelLogin'), {
    actions: {
      cancelLogin: async () => {
        cancels += 1;
      }
    },
    getErrorMessage: (err) => String(err)
  })();

  assert.equal(cancels, 1);
});

test('closing the Steam dialog while it waits closes it in one click', () => {
  const parents = [
    'src/components/features/management/steam/SteamLoginManager.tsx',
    WIZARD_STEP_PATH
  ];

  for (const path of parents) {
    const calls = [];
    const record =
      (name) =>
      (...args) =>
        calls.push([name, ...args]);

    bindLifted(liftConstArrow(path, 'handleCloseModal'), {
      state: { loading: true },
      setShowAuthModal: record('setShowAuthModal'),
      setSelectedMode: record('setSelectedMode'),
      actions: { resetAuthForm: record('resetAuthForm') }
    })();

    assert.ok(
      calls.some(([name, value]) => name === 'setShowAuthModal' && value === false),
      `${path} must close the dialog even while a sign-in waits`
    );
  }
});
