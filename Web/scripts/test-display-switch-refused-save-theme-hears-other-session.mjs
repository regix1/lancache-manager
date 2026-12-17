import assert from 'node:assert/strict';
import test from 'node:test';
import { mount, mountSessionPreferences, turn } from './component-hooks.mjs';
import { ofType } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import {
  DISPLAY,
  DISPLAY_EVENTS,
  SERVER_ROW,
  SWITCHES,
  pendingStore
} from './display-preferences-card.mjs';
import { DEFAULT_PREFERENCES, ownPane } from './session-preferences-pane.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { customTheme, themePage, withBrowserGlobals } from './theme-page.mjs';
import { moduleUrl, ordersOf } from './transpile-module.mjs';

/**
 * The app's theme service keeps its own copy of the display switches and the theme, and the page
 * draws from that copy (sharp corners, tooltips, sticky and kept notifications, the theme). The
 * session preferences context holds the same row, and the switches show from it. Whenever this
 * window learns what the server holds, both copies must end on it:
 *
 * - Management > Display Preferences: a refused switch save, read again while another window of the
 *   same session saves the same switch.
 * - Users > this admin's own session: the same refusal and read, from the session's pane.
 * - The live connection drops while another window saves, then comes back and the row is read again.
 *
 * Each runs the shipped theme service, the shipped session preferences context and the shipped card
 * or pane, in every order of its steps, for every value the theme service keeps.
 */

const SESSION = 'session-own';

/** The stored row the server holds at the start: the switches at their defaults. */
const STORED = { ...DEFAULT_PREFERENCES, ...SERVER_ROW, selectedTheme: 'dark-default' };

/** The switches whose value the theme service keeps. */
const KEPT_SWITCHES = SWITCHES.filter((member) => member.held);

const REFUSAL_STEPS = [
  'this save is refused',
  'the server answers the theme service read',
  'that answer reaches this window',
  'another window saves the same value'
];

// The theme service sends its read only after the refusal, and its answer reaches this window only
// after the server wrote it.
const REFUSAL_ORDERS = ordersOf(REFUSAL_STEPS).filter(
  (order) =>
    order.indexOf(REFUSAL_STEPS[0]) < order.indexOf(REFUSAL_STEPS[1]) &&
    order.indexOf(REFUSAL_STEPS[1]) < order.indexOf(REFUSAL_STEPS[2])
);

/** Waits out a chain of answers, drawing the window after each turn. */
const settle = async (draw) => {
  for (let step = 0; step < 8; step += 1) {
    await turn();
    draw();
  }
};

/**
 * One window: the shipped theme service holding `STORED`, its switch saves and its server reads held
 * until the test answers them, and the shipped session preferences context of `SESSION`.
 */
const openWindow = async (options) => {
  const saves = [];
  const rereads = [];
  globalThis.__displayPreferenceSave = () => {
    const save = deferred();
    saves.push(save);
    return save.promise;
  };
  globalThis.__displayPreferenceReread = () => {
    const read = deferred();
    rereads.push(read);
    return read.promise;
  };
  const page = await themePage({
    '@utils/constants': DISPLAY_EVENTS,
    './preferences.service': moduleUrl(
      `export default {
        setPreference: (...args) => globalThis.__displayPreferenceSave(...args),
        readPreferences: () => globalThis.__displayPreferenceReread()
      };`
    )
  });
  globalThis.window = new EventTarget();
  globalThis.document = { documentElement: { setAttribute: () => undefined } };
  page.themeService.initializePreferences(STORED);
  page.themeService.currentTheme = customTheme(STORED.selectedTheme);
  page.themeService.setupPreferenceListeners();
  const context = await mountSessionPreferences(SESSION, options);
  /** Every preferences read the context has out gets the row `server` holds now. */
  const answerContextReads = async (server, draw) => {
    for (let step = 0; step < 4 && context.reads.length > 0; step += 1) {
      for (const read of context.reads.splice(0)) read.resolve(reply(200, { ...server }));
      await settle(draw);
    }
  };
  /** Another window saves `changes`; the server broadcasts the row while this window is connected. */
  const anotherWindowSaves = (server, changes) => {
    Object.assign(server, changes);
    if (context.socket.isConnected)
      context.socket.deliver('UserPreferencesUpdated', {
        sessionId: SESSION,
        preferences: { ...server }
      });
  };
  return {
    themeService: page.themeService,
    context,
    saves,
    rereads,
    answerContextReads,
    anotherWindowSaves
  };
};

/**
 * The refusal steps of one switch save on `opened`, a window from `openWindow`: the save is refused,
 * the theme service reads the row again, and another window saves `stored` meanwhile.
 */
const refusalSteps = (opened, server, member, stored) => {
  let readAnswer = null;
  return {
    'this save is refused': () => opened.saves[0].resolve('failed'),
    'the server answers the theme service read': () => {
      assert.ok(opened.rereads[0], `${member.key}: the refused save read nothing again`);
      readAnswer = { ...server };
    },
    'that answer reaches this window': () => opened.rereads[0].resolve(readAnswer),
    'another window saves the same value': () =>
      opened.anotherWindowSaves(server, { [member.key]: stored })
  };
};

/** Runs `run` with the globals the windows replace put back afterwards. */
const inWindows = async (run) => {
  await withBrowserGlobals(async () => {
    try {
      await run();
    } finally {
      delete globalThis.__displayPreferenceSave;
      delete globalThis.__displayPreferenceReread;
    }
  });
};

test('the page draws what another window saved after this window refused save is read again', async () => {
  assert.ok(KEPT_SWITCHES.length > 0, 'no switch the theme service keeps was found');
  const wrong = [];
  await inWindows(async () => {
    for (const member of KEPT_SWITCHES) {
      for (const order of REFUSAL_ORDERS) {
        const server = { ...STORED };
        const opened = await openWindow();
        let shownContext = opened.context.shown();
        const view = mount(DISPLAY, 'DisplayPreferences', {
          useTranslation: () => ({ t: (key) => key }),
          useSessionPreferences: () => shownContext,
          useErrorHandler: () => ({ notifyError: () => undefined }),
          themeService: opened.themeService,
          preferencesService: {
            setPreference: (...args) => globalThis.__displayPreferenceSave(...args)
          },
          APP_EVENTS: { PREFERENCE_CHANGED: 'preference-changed' },
          setPendingPreference: pendingStore.setPendingPreference,
          dropPendingPreference: pendingStore.dropPendingPreference,
          getPendingValue: pendingStore.getPendingValue
        });
        const drawn = () => {
          shownContext = opened.context.shown();
          return view.draw({});
        };
        const row = () => {
          const found = ofType(drawn(), 'SettingRow').filter(
            (element) => element.props.label === member.label
          );
          assert.equal(
            found.length,
            1,
            `${member.key}: the card drew ${found.length} such switches`
          );
          return found[0].props;
        };

        try {
          await settle(drawn);
          await opened.answerContextReads(server, drawn);
          const before = row().checked;
          const picked = !before;
          // Some switches show the stored value turned over (Tooltips is on while
          // `disableTooltips` is false).
          const turnedOver = before !== STORED[member.key];
          const stored = turnedOver ? !picked : picked;

          const click = row().onChange(picked);
          await settle(drawn);
          assert.ok(opened.saves[0], `${member.key}: the click sent no save`);

          const steps = refusalSteps(opened, server, member, stored);
          for (const step of order) {
            steps[step]();
            await settle(drawn);
          }
          await click;
          await opened.answerContextReads(server, drawn);

          const where = `${member.key}, ${order.join(', then ')}`;
          const shown = row().checked;
          if (shown !== picked)
            wrong.push(
              `${where}: the server holds ${member.key} ${server[member.key]}, so the switch should show ${picked ? 'on' : 'off'}, but it shows ${shown ? 'on' : 'off'}`
            );
          if (member.held(opened.themeService) !== server[member.key])
            wrong.push(
              `${where}: the switch's row on the server holds ${server[member.key]} but the page draws from ${member.held(opened.themeService)}`
            );
        } finally {
          view.unmount();
          opened.context.unmount();
        }
      }
    }
  });
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

test('the page draws what another window saved after the admin own session pane save is refused and read again', async () => {
  assert.ok(KEPT_SWITCHES.length > 0, 'no switch the theme service keeps was found');
  const wrong = [];
  await inWindows(async () => {
    for (const member of KEPT_SWITCHES) {
      for (const order of REFUSAL_ORDERS) {
        const server = { ...STORED };
        const opened = await openWindow();
        const drawn = () => opened.context.shown();
        try {
          await settle(drawn);
          await opened.answerContextReads(server, drawn);
          // The admin flips the switch on the Users page row of their own session.
          const pane = ownPane(() => undefined, opened.themeService);
          const stored = !STORED[member.key];
          pane.savePreference(member.key, stored);
          await settle(drawn);
          assert.ok(opened.saves[0], `${member.key}: the pane sent no save`);

          const steps = refusalSteps(opened, server, member, stored);
          for (const step of order) {
            steps[step]();
            await settle(drawn);
          }
          await opened.answerContextReads(server, drawn);

          const where = `${member.key}, ${order.join(', then ')}`;
          if (drawn().currentPreferences[member.key] !== server[member.key])
            wrong.push(
              `${where}: the server holds ${server[member.key]} but this window's preferences hold ${drawn().currentPreferences[member.key]}`
            );
          if (member.held(opened.themeService) !== server[member.key])
            wrong.push(
              `${where}: the switch's row on the server holds ${server[member.key]} but the page draws from ${member.held(opened.themeService)}`
            );
        } finally {
          opened.context.unmount();
        }
      }
    }
  });
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

/** Every value the theme service keeps: each kept switch and the painted theme. */
const KEPT_VALUES = [
  ...KEPT_SWITCHES.map((member) => ({
    key: member.key,
    changed: !STORED[member.key],
    held: member.held
  })),
  {
    key: 'selectedTheme',
    changed: 'light-default',
    held: (service) => service.getCurrentThemeId()
  }
];

const RECONNECT_STEPS = [
  'another window saves a change',
  'the connection comes back',
  'the read after the reconnect is answered'
];

// The read is sent when the connection comes back.
const RECONNECT_ORDERS = ordersOf(RECONNECT_STEPS).filter(
  (order) => order.indexOf(RECONNECT_STEPS[1]) < order.indexOf(RECONNECT_STEPS[2])
);

test('the page draws what another window saved while the live connection was down', async () => {
  assert.ok(KEPT_VALUES.length > 1, 'no switch the theme service keeps was found');
  const wrong = [];
  await inWindows(async () => {
    for (const member of KEPT_VALUES) {
      for (const order of RECONNECT_ORDERS) {
        const server = { ...STORED };
        const opened = await openWindow({ reconnects: true });
        const drawn = () => opened.context.shown();
        try {
          await settle(drawn);
          await opened.answerContextReads(server, drawn);
          opened.context.socket.isConnected = false;
          await settle(drawn);

          const steps = {
            'another window saves a change': () =>
              opened.anotherWindowSaves(server, { [member.key]: member.changed }),
            'the connection comes back': () => {
              opened.context.socket.isConnected = true;
            },
            'the read after the reconnect is answered': () => {
              assert.ok(
                opened.context.reads.length > 0,
                `${member.key}: the reconnect read nothing`
              );
              return opened.answerContextReads(server, drawn);
            }
          };
          for (const step of order) {
            await steps[step]();
            await settle(drawn);
          }
          await opened.answerContextReads(server, drawn);

          const where = `${member.key}, ${order.join(', then ')}`;
          if (drawn().currentPreferences[member.key] !== server[member.key])
            wrong.push(
              `${where}: the server holds ${server[member.key]} but this window's preferences hold ${drawn().currentPreferences[member.key]}`
            );
          if (member.held(opened.themeService) !== server[member.key])
            wrong.push(
              `${where}: the server holds ${member.key} ${server[member.key]} but the page draws from ${member.held(opened.themeService)}`
            );
        } finally {
          opened.context.unmount();
        }
      }
    }
  });
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
