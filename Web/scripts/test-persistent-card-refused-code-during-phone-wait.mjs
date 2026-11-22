import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { failedAttempt } from './failure-attempt.mjs';
import { challenge, codeDuringPhoneWait, deferred, persistent } from './login-hook-drivers.mjs';
import { compileTree, make, MemoryStorage, moduleUrl } from './transpile-module.mjs';

/**
 * A scheduled-prefill Steam container signs in with the phone approval, and its daemon asks for a
 * Steam Guard code beside the wait. The person types a code that Steam refuses, and the daemon asks
 * again while the phone approval keeps waiting. The sign-in window says the code did not work; the
 * container's card behind it still shows the sign-in running and must not also say it failed.
 */

const CARD =
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillPersistentCard.tsx';
const SIGN_IN_FAILED = 'common.errors.signInFailed';
const CODE_REFUSED = 'modals.steamAuth.errors.codeRejected';
const SERVICE = 'Steam';

// The status rules are the shipped ones; the service icons they name draw nothing here.
const icons = Object.fromEntries(
  ['BlizzardIcon', 'EpicIcon', 'RiotIcon', 'SteamIcon', 'XboxIcon'].map((name) => [
    `@components/ui/${name}`,
    moduleUrl(`export const ${name} = () => null;`)
  ])
);
const platformUi = await import(
  await compileTree(
    '../src/components/features/management/schedules/scheduled-prefill/scheduledPrefillPlatformUi.ts',
    icons
  )
);
const t = (key) => key;
const noop = () => undefined;

/** The container's card, drawn on the sign-in driver's store, as its dialog draws it. */
const cardOn = (flow) => {
  const store = hookStore();
  const Card = make(
    CARD,
    'ScheduledPrefillPersistentCard',
    withStubs(CARD, {
      // The card draws with the automatic JSX runtime, so it imports no React of its own.
      React,
      ...store.hooks,
      useTranslation: () => ({ t }),
      useFormattedDateTime: () => '',
      useCountdownTimer: () => 0,
      formatTimeRemaining: () => '',
      loginAttemptTimeoutMs: () => 600_000,
      SCHEDULED_PREFILL_BUTTON_SIZE: 'sm',
      SCHEDULED_PREFILL_PLATFORM_UI: platformUi.SCHEDULED_PREFILL_PLATFORM_UI,
      getPersistentServiceId: platformUi.getPersistentServiceId,
      getScheduledPrefillServiceStatus: platformUi.getScheduledPrefillServiceStatus,
      getScheduledPrefillStatusFact: platformUi.getScheduledPrefillStatusFact,
      isScheduledPrefillAnonymousService: platformUi.isScheduledPrefillAnonymousService,
      getPersistentLoginFailure: flow.store.getPersistentLoginFailure,
      isPersistentLoginIntegrationReuse: flow.store.isPersistentLoginIntegrationReuse,
      usePersistentLoginCanceling: flow.store.usePersistentLoginCanceling,
      usePersistentLoginStoreState: flow.store.usePersistentLoginStoreState,
      getIntegrationReasonKey: (reason) => `errors.integration.${reason}`,
      failedAttempt
    })
  );
  // `loginDialogOpen` is what the container dialog passes while the sign-in dialog is over it; the
  // two failures are the container dialog's last action failure and saved sign-in read failure.
  return ({ loginDialogOpen = false, actionError, integrationLoginError } = {}) => {
    // The dialog marks the account as signing in while its sign-in runs and was not dismissed.
    const authenticating =
      flow.store.hasActivePersistentLogin(SERVICE) &&
      !flow.store.isPersistentLoginDismissed(SERVICE);
    // React draws a component again at once when its draw sets its own state; the store does not,
    // so the card is drawn twice and the second drawing is the one React would show.
    const draw = () =>
      store.draw(() =>
        Card({
          serviceKey: 'steam',
          container: {
            isRunning: true,
            isAuthenticated: false,
            activeRunCount: 0,
            sessionId: 'session'
          },
          listLoaded: true,
          listFailed: false,
          loginDialogOpen,
          actionError,
          integrationLoginError,
          authenticating,
          onStart: noop,
          onStop: noop,
          onLogout: noop,
          onLogin: noop
        })
      );
    draw();
    const drawn = elementsIn(draw());
    return {
      authenticating,
      failedAlerts: drawn.filter(
        (element) => element.type.name === 'Alert' && element.props.title === SIGN_IN_FAILED
      ),
      untitledAlerts: drawn.filter(
        (element) => element.type.name === 'Alert' && element.props.title === undefined
      )
    };
  };
};

test('a code refused beside the phone approval leaves the container card showing the sign-in still running', async () => {
  const flow = await persistent(new MemoryStorage(), SERVICE);
  try {
    flow.reply = { ...challenge('first', 'device-confirmation'), sessionId: 'session' };
    await flow.start();
    const card = cardOn(flow);
    flow.handlers.get(`challenge:${SERVICE}`)({
      sessionId: 'session',
      challenge: { ...codeDuringPhoneWait('code'), sessionId: 'session' }
    });
    await turn();

    // The person opens the code box beside the phone wait and sends a code.
    flow.render().actions.switchToManualCode();
    await turn();
    flow.render().actions.setTwoFactorCode('ABCDE');
    const sending = flow.render().actions.handleAuthenticate();
    await turn();
    // Steam refused it: the daemon asks again, and the phone approval keeps waiting.
    flow.handlers.get(`challenge:${SERVICE}`)({
      sessionId: 'session',
      challenge: { ...codeDuringPhoneWait('code-again'), sessionId: 'session' }
    });
    await turn();
    await sending;
    await turn();

    const window = flow.render().state;
    const shown = card();
    assert.ok(
      flow.calls.some(([name]) => name === 'submit'),
      'the code typed beside the phone wait was never sent'
    );
    assert.equal(
      window.error,
      CODE_REFUSED,
      'the sign-in window does not say the code did not work'
    );
    assert.ok(shown.authenticating, 'the card no longer shows the sign-in running');
    assert.equal(
      shown.failedAlerts.length,
      0,
      `the card shows "Steam sign-in failed" (${JSON.stringify(
        shown.failedAlerts.map((alert) => alert.props.children)
      )}) while the same sign-in still waits on the phone`
    );
  } finally {
    flow.close();
  }
});

const NO_RESULT = 'prefill.persistent.errors.noResult';

test('the card leaves a sign-in failure to the open sign-in dialog and shows it again once it closes', async () => {
  const flow = await persistent(new MemoryStorage(), SERVICE);
  try {
    flow.startReply = async () => ({});
    await flow.start();
    await turn();
    const card = cardOn(flow);
    assert.equal(card().failedAlerts.length, 1, 'the failed start is on the card');
    assert.equal(
      card({ loginDialogOpen: true }).failedAlerts.length,
      0,
      'the failure is read out twice: by the sign-in dialog and by the card behind it'
    );
    const back = card().failedAlerts;
    assert.deepEqual(
      back.map((alert) => alert.props.children),
      [NO_RESULT]
    );
  } finally {
    flow.close();
  }
});

test('a retry that fails with the same text draws a new card alert, and keeps the old one while it runs', async () => {
  const flow = await persistent(new MemoryStorage(), SERVICE);
  try {
    flow.startReply = async () => ({});
    await flow.start();
    await turn();
    const card = cardOn(flow);
    const [first] = card().failedAlerts;
    assert.equal(first.props.children, NO_RESULT);

    const held = deferred();
    flow.startReply = () => held.promise;
    const retry = flow.start();
    await turn();
    const running = card();
    assert.ok(running.authenticating, 'the retry runs');
    assert.deepEqual(
      running.failedAlerts.map((alert) => [alert.key, alert.props.children]),
      [[first.key, NO_RESULT]],
      'the last failure stays drawn, as the same alert, while the retry runs'
    );

    held.resolve({});
    await retry;
    await turn();
    const [again] = card().failedAlerts;
    assert.equal(again.props.children, NO_RESULT);
    assert.notEqual(
      again.key,
      first.key,
      'the same alert stays, so a screen reader reads nothing for the second failure'
    );
  } finally {
    flow.close();
  }
});

test('a repeat action or saved sign-in failure with the same text draws a new card alert', async () => {
  const flow = await persistent(new MemoryStorage(), SERVICE);
  try {
    const card = cardOn(flow);
    const failure = (attempt) => ({ text: 'offline', attempt });
    const keys = (shown) => shown.untitledAlerts.map((alert) => alert.key);
    const first = keys(card({ actionError: failure(1), integrationLoginError: failure(1) }));
    const again = keys(card({ actionError: failure(2), integrationLoginError: failure(2) }));
    assert.equal(first.length, 2);
    assert.equal(again.length, 2);
    assert.ok(
      first.every((key, index) => key !== null && key !== again[index]),
      `the alerts stay the same nodes (${JSON.stringify([first, again])}), so the second failure is not read out`
    );
  } finally {
    flow.close();
  }
});
