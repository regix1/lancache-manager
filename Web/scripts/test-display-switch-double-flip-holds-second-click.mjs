import assert from 'node:assert/strict';
import test from 'node:test';
import { DISPLAY, pendingStore } from './display-preferences-card.mjs';
import {
  bindLifted,
  compileToUrl,
  liftConstArrow,
  liftHookCallback,
  ordersOf
} from './transpile-module.mjs';

/**
 * Management > Display Preferences, one switch flipped on and straight back off before the first
 * save answers. The two saves answer separately, and the first save's broadcast reaches the browser
 * on its own connection, before or after that save's answer. Until the second save answers, the
 * switch has to keep showing the second click: a broadcast carrying the first click's value must not
 * put the switch back to it, whichever of the first answer and the first broadcast lands first.
 * After each step the test settles the row the server now holds (the first click's value), as a
 * broadcast arriving at that moment would carry it.
 *
 * The switch's write handler and the context's broadcast settle are lifted from the files that ship
 * them and run over the shipped pending store.
 */

const preferenceTypesUrl = await compileToUrl('../src/types/userPreferences.ts');
const { OPTIMISTIC_TOGGLE_KEYS } = await import(preferenceTypesUrl);

/** What the context hands the switches when a broadcast row arrives. */
const settlePendingToggles = bindLifted(
  liftConstArrow('src/contexts/SessionPreferencesContext.tsx', 'settlePendingToggles'),
  { ...pendingStore, OPTIMISTIC_TOGGLE_KEYS }
);

/** The server row the first save's broadcast carries: Sharp corners on, everything else off. */
const firstSaveRow = () => ({
  sharpCorners: true,
  disableTooltips: false,
  disableStickyNotifications: false,
  picsAlwaysVisible: false,
  showDatasourceLabels: false,
  selectedTheme: null
});

test('a switch flipped twice keeps the second click until the second save answers', async () => {
  for (const order of ordersOf(['first save answers', 'first broadcast lands'])) {
    const answers = [];
    const writePreference = bindLifted(
      liftHookCallback(DISPLAY, 'useCallback', 'setPendingPreference'),
      {
        ...pendingStore,
        confirmedRef: { current: new Map() },
        setOptimisticPreference: () => undefined,
        notifyError: () => undefined,
        t: (key) => key
      }
    );
    const flip = (checked) =>
      writePreference(
        {
          key: 'sharpCorners',
          previous: !checked,
          setLocal: () => undefined,
          save: () => new Promise((resolve) => answers.push(resolve))
        },
        checked
      );

    // The person turns Sharp corners on, then off again while the first save is on the wire.
    const firstWrite = flip(true);
    const secondWrite = flip(false);

    const shown = [];
    const steps = {
      'first save answers': async () => {
        answers[0]('saved');
        await firstWrite;
      },
      'first broadcast lands': async () => undefined
    };
    for (const step of order) {
      await steps[step]();
      // The first save's broadcast row, as the switch would show it now.
      shown.push(`${step}: ${settlePendingToggles(firstSaveRow()).sharpCorners ? 'on' : 'off'}`);
    }

    assert.deepEqual(
      shown,
      order.map((step) => `${step}: off`),
      `with the second save (off) still unanswered, the switch went back on after ${order.join(' then ')}`
    );

    answers[1]('saved');
    await secondWrite;
  }
});
