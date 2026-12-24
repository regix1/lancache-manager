import assert from 'node:assert/strict';
import test from 'node:test';
import { mount, quietConsole, stubTimeout, turns } from './component-hooks.mjs';
import { ofType } from './component-tree.mjs';
import {
  DISPLAY,
  DISPLAY_EVENTS,
  pendingStore,
  SERVER_ROW,
  SWITCHES
} from './display-preferences-card.mjs';
import { loseSteamAnswer } from './integration-sign-in.mjs';
import { ownPane } from './session-preferences-pane.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { customTheme, themePage, withBrowserGlobals } from './theme-page.mjs';
import { declaredValue, preferencesServiceUrl } from './transpile-module.mjs';

/**
 * A server that stops answering, with every request held until the page gives it up. A display
 * switch says after the save's time limit that the server has not answered, the Users page then
 * sends its next save, and a Steam sign-in whose answer was lost reads its status again.
 */

const LIMIT_MS = declaredValue('src/utils/saveQueue.ts', 'SAVE_TIMEOUT_MS');

/** A request nothing answers: it ends only when the page's own time limit aborts it. */
const unanswered = (options = {}) =>
  new Promise((_, reject) => {
    options.signal?.addEventListener('abort', () => reject(options.signal.reason));
  });

/** Lets the page's time limit pass, for a limit held by a timer and one held by `AbortSignal.timeout`. */
const passLimit = async (t, { timeouts, controllers }) => {
  t.mock.timers.tick(LIMIT_MS);
  controllers.forEach((controller, index) => {
    if (timeouts[index] <= LIMIT_MS)
      controller.abort(new DOMException('The operation timed out.', 'TimeoutError'));
  });
  await turns(20);
};

/** What the server does with the save before it stops answering; the read after it gets no answer. */
const SAVES = [
  ['the save got no answer', (options) => unanswered(options)],
  ['the save was refused', async () => reply(500, { error: 'The database is unavailable' })]
];

/** The shipped theme service on the shipped preferences service, over a server that goes silent. */
const silentServer = async (answerSave) => {
  const preferencesUrl = await preferencesServiceUrl();
  const page = await themePage({
    '@utils/constants': DISPLAY_EVENTS,
    './preferences.service': preferencesUrl
  });
  globalThis.window = new EventTarget();
  globalThis.document = { documentElement: { setAttribute: () => undefined } };
  globalThis.fetch = (_url, options) =>
    options?.method === 'PATCH' ? answerSave(options) : unanswered(options);
  page.themeService.initializePreferences(SERVER_ROW);
  page.themeService.currentTheme = customTheme('dark-default');
  const { default: preferencesService } = await import(preferencesUrl);
  return { themeService: page.themeService, preferencesService };
};

/** Flips the switch of `member` on the Display Preferences card and returns the notices shown. */
const flipOnCard = async (t, limits, member, answerSave) => {
  const { themeService, preferencesService } = await silentServer(answerSave);
  const notices = [];
  const view = mount(DISPLAY, 'DisplayPreferences', {
    useTranslation: () => ({ t: (key) => key }),
    useSessionPreferences: () => ({
      currentPreferences: SERVER_ROW,
      setOptimisticPreference: () => undefined,
      error: null,
      resyncPreferences: () => undefined
    }),
    useErrorHandler: () => ({ notifyError: (message) => notices.push(message) }),
    themeService,
    preferencesService,
    APP_EVENTS: { PREFERENCE_CHANGED: 'preference-changed' },
    setPendingPreference: pendingStore.setPendingPreference,
    dropPendingPreference: pendingStore.dropPendingPreference,
    getPendingValue: pendingStore.getPendingValue
  });
  view.draw({});
  await turns(2);
  const row = ofType(view.draw({}), 'SettingRow').find(
    (element) => element.props.label === member.label
  );
  assert.ok(row, `the card draws no ${member.key} switch`);
  void row.props.onChange(!row.props.checked);
  await turns(5);
  await passLimit(t, limits);
  view.unmount();
  return notices;
};

test('a display switch says that its save did not go through when the server stops answering', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const limits = stubTimeout(t);
  assert.ok(SWITCHES.length > 0, 'no switch was checked');
  const wrong = [];
  await withBrowserGlobals(() =>
    quietConsole(async () => {
      for (const member of SWITCHES) {
        for (const [label, answerSave] of SAVES) {
          const notices = await flipOnCard(t, limits, member, answerSave);
          if (notices.length !== 1)
            wrong.push(
              `card, ${member.key}, ${label}: ${notices.length} notices after ${LIMIT_MS / 1000} seconds, not 1`
            );
          else if (
            (notices[0] === 'common.errors.changeNoAnswer') !==
            (label === 'the save got no answer')
          )
            wrong.push(`card, ${member.key}, ${label}: the notice says ${notices[0]}`);
        }
      }

      const ownSwitches = SWITCHES.filter((member) => member.held !== null);
      assert.ok(ownSwitches.length > 0, 'no switch goes through the theme service');
      for (const { key } of ownSwitches) {
        for (const [label, answerSave] of SAVES) {
          const { themeService } = await silentServer(answerSave);
          const pane = ownPane(async () => true, themeService);
          pane.savePreference(key, true);
          // This row's save goes to another route, which the server still answers.
          pane.savePreference('showDatasourceLabels', false);
          await turns(5);
          await passLimit(t, limits);
          if (pane.notices.length !== 1)
            wrong.push(
              `Users page, ${key}, ${label}: ${pane.notices.length} notices after ${LIMIT_MS / 1000} seconds, not 1`
            );
          if (pane.server.current.showDatasourceLabels !== false)
            wrong.push(`Users page, ${key}, ${label}: the next save never went out`);
        }
      }
    })
  );
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

test('a Steam sign-in whose answer was lost reads its status again when the first read gets no answer', async (t) => {
  const limits = stubTimeout(t);
  const signedIn = {
    attemptId: null,
    isAuthenticated: true,
    canManage: true,
    loginEnding: {
      attemptId: 'attempt-1',
      status: 'completed',
      stageKey: 'signalr.steamAuth.completed'
    }
  };
  await withBrowserGlobals(() =>
    quietConsole(async () => {
      const opening = loseSteamAnswer(t, [unanswered, signedIn]);
      await turns(10);
      await passLimit(t, limits);
      const dialog = await Promise.race([opening, turns(20).then(() => null)]);
      assert.notEqual(
        dialog,
        null,
        `the sign-in still waits for its first status read after ${LIMIT_MS / 1000} seconds`
      );
      try {
        await turns(10);
        dialog.view.render();
        await turns(10);
        assert.deepEqual(
          dialog.successes,
          ['modals.steamAuth.success.authenticatedAs'],
          'the dialog never learned that the sign-in was saved'
        );
      } finally {
        dialog.restore();
      }
    })
  );
});
