import assert from 'node:assert/strict';
import test from 'node:test';
import { createComponent, turn } from './component-hooks.mjs';
import { challenge, codeDuringPhoneWait, persistent } from './login-hook-drivers.mjs';
import { MemoryStorage } from './transpile-module.mjs';

/**
 * A Steam sign-in waits for the phone approval. The window acknowledges the phone wait, and that
 * acknowledgment is a credential the server answers by emptying its pending challenge
 * (`PrefillDaemonServiceBase.ProvideCredentialAsync`). A daemon that takes a code beside the phone approval
 * then asks for one, and the server caches that ask alone, flagged `duringPhoneApproval`
 * (`PrefillDaemonServiceBase.OnCredentialChallengeAsync`). A reload or a reopened window rereads
 * the sign-in and gets that ask: the persistent window from `GET .../challenge`
 * (`PersistentPrefillController.GetChallengeAsync`), the prefill window as the answer to its next sign-in
 * (the cached-challenge resume in `PrefillDaemonServiceBase.StartLoginCoreAsync`). The sign-in still waits on the phone, so each
 * window must show the phone wait with a deadline and offer the code beside it.
 */

const SERVICE = 'Steam';

/** What the reread answers once the phone wait was acknowledged and the code ask arrived. */
const reread = () => ({ ...codeDuringPhoneWait('code-during-phone-wait'), sessionId: 'session' });

/** What a Steam window shows: the phone wait, the code it offers, and the deadline it counts down. */
const seen = ({ state, actions }, deadline) => ({
  phoneWait: state.waitingForMobileConfirmation === true,
  // The modal draws its "Enter a 2FA Code" button only when the window hands it this action.
  codeOffered: typeof actions.switchToManualCode === 'function' || state.needsTwoFactor === true,
  deadline
});

/** The persistent-container window, reloaded after the code ask arrived. */
const persistentWindow = async () => {
  const storage = new MemoryStorage();
  let flow = await persistent(storage, SERVICE);
  try {
    flow.reply = { ...challenge('phone-wait', 'device-confirmation'), sessionId: 'session' };
    await flow.start();
    flow.handlers.get(`challenge:${SERVICE}`)({ sessionId: 'session', challenge: reread() });
    await turn();
    const before = flow.store.getPersistentLoginState(SERVICE).loginDeadline;
    assert.notEqual(before, null, 'the phone wait had no deadline before the reload');

    flow.hide();
    flow.depart();
    flow = await persistent(storage, SERVICE);
    flow.poll = async () => reread();
    await flow.restore();
    await turn();
    const steam = await flow.steamHook();
    const window = createComponent();
    const shown = seen(
      window.render(() => steam.usePersistentSteamAuth()),
      flow.store.getPersistentLoginState(SERVICE).loginDeadline
    );
    window.unmount();
    return { shown, expectedDeadline: before };
  } finally {
    flow.close();
  }
};

/** The prefill window, opened again after the code ask arrived: its sign-in resumes the pending challenge. */
const prefillWindow = async () => {
  const flow = await persistent(new MemoryStorage(), SERVICE);
  try {
    flow.startReply = async () => ({ ...reread(), sessionId: 'page' });
    const page = await flow.sessionDriver();
    await page.logIn();
    return { shown: seen(page.render(), page.entry.loginDeadline), expectedDeadline: null };
  } finally {
    flow.close();
  }
};

test('a Steam window reread after the code ask beside the phone wait still shows the wait, its deadline and the code', async () => {
  const windows = {
    'persistent window, reloaded': persistentWindow,
    'prefill window, reopened': prefillWindow
  };
  assert.ok(Object.keys(windows).length > 0);
  const broken = [];
  for (const [name, open] of Object.entries(windows)) {
    const { shown, expectedDeadline } = await open();
    const deadlineKept =
      shown.deadline !== null && (expectedDeadline === null || shown.deadline === expectedDeadline);
    if (!shown.phoneWait || !shown.codeOffered || !deadlineKept)
      broken.push(
        `${name}: phone wait ${shown.phoneWait ? 'shown' : 'not shown'}, code ${shown.codeOffered ? 'offered' : 'not offered'}, ` +
          `deadline ${shown.deadline === null ? 'none' : new Date(shown.deadline).toISOString()}` +
          (expectedDeadline === null
            ? ''
            : ` (the sign-in's was ${new Date(expectedDeadline).toISOString()})`)
      );
  }
  assert.deepEqual(
    broken,
    [],
    'a reloaded or reopened Steam window loses the phone wait it is still in once the daemon asked for a code beside it'
  );
});
