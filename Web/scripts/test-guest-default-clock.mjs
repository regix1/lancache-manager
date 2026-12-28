import assert from 'node:assert/strict';
import test from 'node:test';
import { mountSessionPreferences, quietConsole } from './component-hooks.mjs';
import { guestServer } from './downloads-page.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { openTab, waitFor } from './tab-page.mjs';
import { withBrowser } from './transpile-module.mjs';
import { TIME_SETTING_VALUES } from '../src/contexts/TimezoneContext.types.ts';
import { clockFromTimeSetting, timeSettingFromClock } from '../src/utils/pendingPreferences.ts';
import {
  applyGuestClockChanges,
  shouldApplyGuestClockChange,
  shouldApplyGuestDefaultChange
} from '../src/utils/guestDefaultPreferenceGate.ts';

const defaults = (clock) => ({
  ...clock,
  sharpCorners: false,
  disableTooltips: false,
  showDatasourceLabels: true,
  allowedTimeFormats: [...TIME_SETTING_VALUES]
});

const session = (clock) => ({ selectedTheme: null, ...defaults(clock) });

test('every offered clock survives a trip through the flags and back', () => {
  for (const value of TIME_SETTING_VALUES) {
    assert.equal(timeSettingFromClock(clockFromTimeSetting(value)), value, value);
  }
});

test('choosing UTC also settles the 12/24 question', () => {
  assert.deepEqual(clockFromTimeSetting('utc'), {
    useUtcTimezone: true,
    useLocalTimezone: false,
    use24HourFormat: true
  });
});

test('UTC names the clock even with the local flag left on behind it', () => {
  assert.equal(
    timeSettingFromClock({
      useUtcTimezone: true,
      useLocalTimezone: true,
      use24HourFormat: false
    }),
    'utc'
  );
});

test('a guest still on the old default adopts the new one', () => {
  const previousDefaults = defaults(clockFromTimeSetting('server-12h'));
  const guest = session(clockFromTimeSetting('server-12h'));

  assert.equal(shouldApplyGuestClockChange(guest, previousDefaults), true);
});

// The defect: the shared default cache was advanced to the new clock by whichever listener the hub
// called first, so this same guest was compared against the clock it was being moved TO and was
// judged to have chosen it deliberately. Passing the tuple the change replaced is what fixes it.
test('the old default, not the new one, decides whether a guest inherits', () => {
  const guest = session(clockFromTimeSetting('server-12h'));
  const alreadyAdvanced = defaults(clockFromTimeSetting('utc'));
  const asItWas = defaults(clockFromTimeSetting('server-12h'));

  assert.equal(shouldApplyGuestClockChange(guest, alreadyAdvanced), false);
  assert.equal(shouldApplyGuestClockChange(guest, asItWas), true);
});

// The three flags are one clock, so they are judged as one. A guest reading UTC by its own choice
// happens to share useLocalTimezone with a server-clock default; taking that one field on its own
// left it on UTC with the local flag on, which is a clock no option offers.
test('a guest that picked its own clock keeps every flag of it', () => {
  const guest = session(clockFromTimeSetting('utc'));
  const previousDefaults = defaults(clockFromTimeSetting('server-12h'));

  assert.equal(
    shouldApplyGuestDefaultChange('useLocalTimezone', guest, previousDefaults),
    true,
    'one field on its own still matches'
  );
  assert.equal(shouldApplyGuestClockChange(guest, previousDefaults), false);
});

test('clock changes received during the preference load replay in order', () => {
  const loadedGuest = session(clockFromTimeSetting('server-12h'));
  const changes = [
    {
      previousClock: clockFromTimeSetting('server-12h'),
      clock: clockFromTimeSetting('local-24h')
    },
    {
      previousClock: clockFromTimeSetting('local-24h'),
      clock: clockFromTimeSetting('utc')
    }
  ];

  assert.deepEqual(
    applyGuestClockChanges(loadedGuest, changes),
    session(clockFromTimeSetting('utc'))
  );
});

/** The guest's row, filled when its session began. An admin's change of a default never touches it. */
const GUEST_ROW = {
  selectedTheme: null,
  sharpCorners: false,
  disableFocusOutlines: true,
  disableTooltips: false,
  picsAlwaysVisible: false,
  disableStickyNotifications: false,
  showDatasourceLabels: true,
  ...clockFromTimeSetting('server-12h'),
  refreshRate: null,
  refreshRateLocked: null,
  allowedTimeFormats: null
};

/** What the server sends while the read is out; the last push of one key counts. */
const PUSHES = [
  ['DefaultGuestThemeChanged', { newThemeId: 'graphite' }],
  ['DefaultGuestThemeChanged', { newThemeId: 'light-default' }],
  ['DefaultGuestPreferencesChanged', { key: 'sharpCorners', value: true, previousValue: false }],
  ['DefaultGuestPreferencesChanged', { key: 'disableTooltips', value: false, previousValue: true }],
  ['DefaultGuestPreferencesChanged', { key: 'disableTooltips', value: true, previousValue: false }],
  [
    'DefaultGuestPreferencesChanged',
    { key: 'showDatasourceLabels', value: false, previousValue: true }
  ],
  [
    'DefaultGuestPreferencesChanged',
    { key: 'showClientNicknames', value: true, previousValue: false }
  ],
  ['AllowedTimeFormatsChanged', { formats: ['utc'] }],
  [
    'DefaultGuestPreferencesChanged',
    {
      key: 'clock',
      previousClock: clockFromTimeSetting('server-12h'),
      clock: clockFromTimeSetting('utc')
    }
  ],
  ['GuestRefreshRateUpdated', { sessionId: 'session-1', refreshRate: 'SLOW' }]
];

/**
 * Opens the provider for a guest or an admin with its first read out, sends `PUSHES` while the read
 * that `moment` names is out, answers every read with `row`, and returns what the provider holds
 * and what it announced after the pushes. `firstFails` fails the read that is out at the pushes.
 */
const pushDuringRead = async ({ moment, firstFails = false, guest = true, row = GUEST_ROW }) => {
  const shippedWindow = globalThis.window;
  globalThis.window = new EventTarget();
  const announced = [];
  const page = await mountSessionPreferences('session-1', { reconnects: true, guest });
  const answerAll = async () => {
    while (page.reads.length > 0) await page.answer([page.reads[0]], reply(200, row));
  };
  const connect = async (isConnected) => {
    page.socket.isConnected = isConnected;
    page.drawOnce();
    await page.settle();
  };
  try {
    page.socket.isConnected = moment === 'the first read';
    page.drawOnce();
    await page.settle();
    if (moment === 'a read after a reconnect') {
      await answerAll();
      await connect(true);
      await answerAll();
      await connect(false);
    }
    await connect(true);
    assert.equal(page.reads.length, 1, `${moment}: one read is out`);
    globalThis.window.addEventListener('preference-changed', (event) =>
      announced.push(event.detail)
    );
    for (const [event, sent] of PUSHES) page.socket.deliver(event, sent);
    if (firstFails) {
      page.reads.shift().reject(new Error('HTTP 503'));
      await page.settle();
    }
    await answerAll();
    return { held: page.shown().currentPreferences, announced };
  } finally {
    page.unmount();
    globalThis.window = shippedWindow;
  }
};

const MOMENTS = [
  { moment: 'the first read' },
  { moment: 'the first read, with the connection coming up during it' },
  { moment: 'the first read, with the connection coming up during it', firstFails: true },
  { moment: 'a read after a reconnect' }
];

for (const { moment, firstFails } of MOMENTS) {
  test(`a guest takes every default changed during ${moment}${firstFails ? ', which fails' : ''}`, async () => {
    const { held, announced } = await quietConsole(() => pushDuringRead({ moment, firstFails }));
    assert.deepEqual(
      {
        selectedTheme: held.selectedTheme,
        sharpCorners: held.sharpCorners,
        disableTooltips: held.disableTooltips,
        showDatasourceLabels: held.showDatasourceLabels,
        refreshRate: held.refreshRate,
        allowedTimeFormats: held.allowedTimeFormats,
        clock: timeSettingFromClock(held)
      },
      {
        selectedTheme: null,
        sharpCorners: true,
        disableTooltips: true,
        showDatasourceLabels: false,
        refreshRate: 'SLOW',
        allowedTimeFormats: null,
        clock: 'utc'
      }
    );
    assert.deepEqual(
      announced
        .filter(({ key }) => !key.startsWith('use'))
        .map(({ key, value }) => `${key}: ${value}`)
        .sort(),
      [
        'disableTooltips: true',
        'selectedTheme: light-default',
        'sharpCorners: true',
        'showDatasourceLabels: false'
      ]
    );
  });
}

test("a guest's own theme and an account holder's own choices stay when a default changes during a read", async () => {
  const [, comesUp] = MOMENTS;
  const own = await quietConsole(() =>
    pushDuringRead({ ...comesUp, row: { ...GUEST_ROW, selectedTheme: 'ocean' } })
  );
  assert.equal(own.held.selectedTheme, 'ocean');
  assert.ok(!own.announced.some(({ key }) => key === 'selectedTheme'));

  const account = await quietConsole(() => pushDuringRead({ ...comesUp, guest: false }));
  assert.deepEqual(account.announced, []);
  assert.equal(account.held.refreshRate, 'SLOW', "the session's own rate still arrives");
  assert.equal(account.held.sharpCorners, false);
  assert.equal(timeSettingFromClock(account.held), 'server-12h');
});

test("a guest's read that answers after an account signed in changes nothing on the account's page", async () => {
  const shippedWindow = globalThis.window;
  globalThis.window = new EventTarget();
  const announced = [];
  const page = await mountSessionPreferences('session-1', { guest: true });
  try {
    page.drawOnce();
    await page.settle();
    for (const [event, sent] of PUSHES) page.socket.deliver(event, sent);
    // Another tab of this browser signs an account in, and this one follows without a signed-out step.
    Object.assign(page.viewer, { isAdmin: true, sessionId: 'session-2' });
    page.drawOnce();
    await page.settle();
    globalThis.window.addEventListener('preference-changed', (event) =>
      announced.push(event.detail)
    );
    await page.answer([page.reads[0]], reply(200, GUEST_ROW));
    assert.deepEqual(announced, []);
  } finally {
    page.unmount();
    globalThis.window = shippedWindow;
  }
});

test("an unchanged boolean default push leaves a guest's opposite value alone while a real change applies", async () => {
  const shippedWindow = globalThis.window;
  globalThis.window = new EventTarget();
  try {
    for (const [previousValue, expected, announcedCount] of [
      [true, false, 0],
      [false, true, 1]
    ]) {
      const announced = [];
      const page = await mountSessionPreferences('session-1', { guest: true });
      try {
        page.drawOnce();
        await page.settle();
        assert.equal(page.reads.length, 1, 'one preferences read is out');
        globalThis.window.addEventListener('preference-changed', (event) =>
          announced.push(event.detail)
        );
        page.socket.deliver('DefaultGuestPreferencesChanged', {
          key: 'sharpCorners',
          value: true,
          previousValue
        });
        await page.answer([page.reads[0]], reply(200, { ...GUEST_ROW, sharpCorners: false }));
        assert.equal(
          page.shown().currentPreferences.sharpCorners,
          expected,
          `previousValue=${previousValue}`
        );
        const cornerEvents = announced.filter((detail) => detail.key === 'sharpCorners');
        assert.equal(cornerEvents.length, announcedCount, `previousValue=${previousValue}`);
        if (announcedCount === 1) assert.equal(cornerEvents[0].value, true);
      } finally {
        page.unmount();
      }
    }
  } finally {
    globalThis.window = shippedWindow;
  }
});

// The page draws a guest's theme and switches from two reads of the same row, this provider's and
// the theme service's, which the page sends once this provider's has answered. Every read that is
// out is answered oldest or newest first. Needs `npm run build` first.
test(
  'a guest whose page is still loading draws the theme and switches an admin just changed',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const newestFirst of [false, true]) {
        const state = guestServer(true);
        const held = [];
        let defaultTheme = 'dark-default';
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          route: (route) => {
            const request = route.request();
            const { pathname } = new URL(request.url());
            if (request.method() === 'GET' && pathname === '/api/user-preferences') {
              held.push(route);
              return undefined;
            }
            if (pathname === '/api/themes/preferences/guest')
              return route.fulfill({ json: { themeId: defaultTheme } });
            return state.route(route);
          },
          tab: 'dashboard',
          // The app draws no page for a guest until the first read has answered.
          shown: async () => true
        });
        try {
          await hub.handshakesReach(1);
          await waitFor(() => held.length >= 1, 'the page read no preferences');
          defaultTheme = 'light-default';
          hub.send('DefaultGuestThemeChanged', { newThemeId: 'light-default' });
          hub.send('DefaultGuestPreferencesChanged', {
            key: 'sharpCorners',
            value: true,
            previousValue: false
          });
          hub.send('DefaultGuestPreferencesChanged', {
            key: 'disableTooltips',
            value: true,
            previousValue: false
          });
          await page.waitForTimeout(500);
          // SessionPreferencesContext sends its mount read and a reconnect readAgain chained behind
          // it; only after the second answer does RefreshRateContext mount AppContent, which sends
          // the theme hydration read (reloadThemeAfterAuth).
          let answeredCount = 0;
          while (held.length > 0) {
            const route = newestFirst ? held.pop() : held.shift();
            await route.fulfill({ json: GUEST_ROW });
            answeredCount += 1;
            if (answeredCount === 1) {
              await waitFor(() => held.length > 0, 'the reconnect preferences read never came');
            } else if (answeredCount === 2) {
              await waitFor(
                () => held.length > 0,
                'the theme hydration preferences read never came'
              );
            }
            await page.waitForTimeout(500);
          }
          const drawn = await page.evaluate(() => {
            const root = globalThis.document.documentElement;
            return {
              theme: root.getAttribute('data-theme-id'),
              corners: globalThis
                .getComputedStyle(root)
                .getPropertyValue('--theme-border-radius')
                .trim(),
              tooltipsOff: root.getAttribute('data-disable-tooltips')
            };
          });
          const expected = { theme: 'light-default', corners: '0px', tooltipsOff: 'true' };
          if (JSON.stringify(drawn) !== JSON.stringify(expected))
            wrong.push(`${newestFirst ? 'newest' : 'oldest'} first: ${JSON.stringify(drawn)}`);
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(wrong, [], wrong.join('\n'));
    })
);
