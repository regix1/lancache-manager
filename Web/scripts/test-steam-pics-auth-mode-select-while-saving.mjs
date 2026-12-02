import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { failedAttempt } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { make, ordersOf } from './transpile-module.mjs';

/**
 * While `SteamPicsAuthStep` is saving anonymous mode (`setSteamAuthMode` + `refreshSteamAuth`),
 * `handleModeSelect` must ignore clicks on the Steam account card across every step ordering so
 * `SteamAuthModal` cannot open over an in-flight anonymous save.
 */

const STEP = 'src/components/initialization/steps/SteamPicsAuthStep.tsx';

const mountAuthModeStep = () => {
  const { hooks, draw, unmount } = hookStore();
  const setModeCall = deferred();
  const refreshCall = deferred();
  const completed = [];
  let setModeCount = 0;

  const Step = make(
    STEP,
    'SteamPicsAuthStep',
    withStubs(STEP, {
      React: { ...React, ...hooks },
      ...hooks,
      failedAttempt,
      useTranslation: () => ({ t: (key) => key }),
      useSteamAuth: () => ({
        access: { canManage: true, canCancel: false, ownershipReason: null },
        refreshSteamAuth: () => refreshCall.promise
      }),
      useAuth: () => ({
        authenticationEnabled: true,
        authMode: 'authenticated',
        accountId: 'admin-1',
        sessionId: 'session-1'
      }),
      useSteamAuthentication: () => ({
        state: { canAuthenticate: true },
        actions: { resetAuthForm: () => undefined, cancelLogin: () => undefined },
        loginDeadline: null
      }),
      ApiService: {
        setSteamAuthMode: () => {
          setModeCount += 1;
          return setModeCall.promise;
        }
      }
    })
  );

  const shown = () =>
    draw(() =>
      Step({
        onComplete: (usingSteamAuth) => {
          completed.push(usingSteamAuth);
        }
      })
    );

  const cardFor = (tree, value) =>
    elementsIn(tree).find((el) => el.type?.name === 'SelectableCard' && el.props.value === value);
  const modalOf = (tree) => elementsIn(tree).find((el) => el.type?.name === 'SteamAuthModal');
  const continueButton = (tree) => elementsIn(tree).find((el) => el.type?.name === 'Button');

  return {
    shown,
    cardFor,
    modalOf,
    continueButton,
    setModeCall,
    refreshCall,
    completed,
    setModeCount: () => setModeCount,
    unmount
  };
};

test('selecting the Steam account card while anonymous mode is saving is ignored across every step order', async () => {
  for (const order of ordersOf(['clickAccount', 'resolveSetMode', 'resolveRefresh'])) {
    const step = mountAuthModeStep();
    try {
      const initial = step.shown();
      const savePromise = step.continueButton(initial).props.onClick();
      step.shown();

      for (const item of order) {
        if (item === 'clickAccount') {
          const savingInFlight = step.completed.length === 0;
          step.cardFor(step.shown(), 'account').props.onChange();
          const afterClick = step.shown();
          if (savingInFlight) {
            assert.equal(
              step.modalOf(afterClick).props.opened,
              false,
              `order ${order.join('->')}: clicking the account card while anonymous save is in flight must not open SteamAuthModal`
            );
            assert.equal(
              step.cardFor(afterClick, 'anonymous').props.checked,
              true,
              `order ${order.join('->')}: anonymous mode must remain selected while its save is in flight`
            );
          } else {
            assert.equal(
              step.modalOf(afterClick).props.opened,
              true,
              `order ${order.join('->')}: clicking the account card once saving has settled opens SteamAuthModal`
            );
          }
        } else if (item === 'resolveSetMode') {
          step.setModeCall.resolve({});
          await turns(3);
          step.shown();
        } else {
          step.refreshCall.resolve({});
          await turns(3);
          step.shown();
        }
      }

      await savePromise;
      assert.equal(step.setModeCount(), 1);
      assert.deepEqual(step.completed, [false]);
    } finally {
      step.unmount();
    }
  }
});
