import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import { DISPLAY, DISPLAY_EVENTS, SERVER_ROW } from './display-preferences-card.mjs';
import { english, handlerCalls, shippedUtils } from './lifted-handlers.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { customTheme, themePage, withBrowserGlobals } from './theme-page.mjs';
import {
  bindLifted,
  liftConstArrow,
  loadApi,
  moduleUrl,
  preferencesServiceUrl
} from './transpile-module.mjs';

/**
 * A settings save (a display switch, the theme, a prefill setting, the clock) gets 10 s to answer,
 * and a save nothing answered in that time may still be stored by the server. The page then must
 * not tell the person the save failed, as it does for a save the server refused: the clock picker
 * already says there was no answer. Each shipped handler that saves a setting is run twice, once
 * with the save refused and once with the save unanswered until its deadline, and the notice shown
 * for no answer has to be one, and not the refusal's.
 */

/** The deadline every one of these saves is given. */
const SAVE_DEADLINE_MS = 10000;

const MANAGER = 'src/components/features/management/theme/ThemeManager.tsx';
const PANEL = 'src/components/features/prefill/PrefillPanel.tsx';
const SELECTOR = 'src/components/common/TimezoneSelector.tsx';
const SESSION_PANE = 'src/components/features/user/SessionPreferences.tsx';

/** Every way a settings handler saves, by the receiver it calls. */
const SAVES = {
  preferencesService: ['setPreference', 'setClockPreferences'],
  themeService: [
    'setSharpCorners',
    'setDisableTooltips',
    'setPicsAlwaysVisible',
    'setDisableStickyNotifications'
  ],
  ApiService: ['updatePrefillDefaults']
};

const preferencesUrl = await preferencesServiceUrl({
  './api.service': moduleUrl(
    `export default class ApiService {
       static getJsonFetchOptions(body, options = {}) {
         return { ...options, body: JSON.stringify(body) };
       }
     }`
  )
});
const { default: preferencesService } = await import(preferencesUrl);

/** The display switches as the card holds them before the click: every one off. */
const DISPLAY_STATE = Object.fromEntries(
  [
    'sharpCorners',
    'disableTooltips',
    'disableStickyNotifications',
    'picsAlwaysVisible',
    'showDatasourceLabels'
  ].flatMap((key) => [
    [key, false],
    [`set${key[0].toUpperCase()}${key.slice(1)}`, () => undefined]
  ])
);

/**
 * A display switch's handler, `handler`, clicked on, with the card's shipped `writePreference`.
 * `env` holds the services, the notice recorders and the file's `shippedUtils` resolver.
 */
const displaySwitch = (handler) => async (env) => {
  const { utils } = env;
  const writePreference = bindLifted(
    liftConstArrow(DISPLAY, 'writePreference'),
    {
      confirmedRef: { current: new Map() },
      setOptimisticPreference: () => undefined,
      resyncPreferences: async () => undefined,
      notifyError: env.notifyError,
      t: english
    },
    {},
    utils
  );
  const click = bindLifted(
    liftConstArrow(DISPLAY, handler),
    {
      ...DISPLAY_STATE,
      writePreference,
      themeService: env.themeService,
      preferencesService
    },
    {},
    utils
  );
  await click(true);
};

/** How each settings handler is run, by `<file>#<handler>`. */
const CASES = {
  [`${DISPLAY}#handleSharpCornersChange`]: displaySwitch('handleSharpCornersChange'),
  [`${DISPLAY}#handleTooltipsChange`]: displaySwitch('handleTooltipsChange'),
  [`${DISPLAY}#handleStickyNotificationsChange`]: displaySwitch('handleStickyNotificationsChange'),
  [`${DISPLAY}#handlePicsVisibleChange`]: displaySwitch('handlePicsVisibleChange'),
  [`${DISPLAY}#handleDatasourceLabelsChange`]: displaySwitch('handleDatasourceLabelsChange'),
  [`${MANAGER}#applyThemeChoice`]: async (env) => {
    const applyThemeChoice = bindLifted(
      liftConstArrow(MANAGER, 'applyThemeChoice'),
      {
        authService: { authMode: 'authenticated' },
        isAdmin: true,
        addNotification: env.addNotification,
        notifyError: env.notifyError,
        t: english,
        themeService: {
          getTheme: async (id) => customTheme(id),
          applyTheme: () => undefined,
          clearPreviewTheme: () => undefined,
          clearOriginalThemeBeforePreview: () => undefined
        },
        preferencesService,
        setCurrentTheme: () => undefined,
        setOptimisticPreference: () => undefined
      },
      {},
      env.utils
    );
    await applyThemeChoice('slate-mid');
  },
  [`${PANEL}#savePrefillDefaults`]: async (env) => {
    const savePrefillDefaults = bindLifted(
      liftConstArrow(PANEL, 'savePrefillDefaults'),
      {
        isAdmin: true,
        sessionType: 'admin',
        ApiService: env.api,
        notifyError: env.notifyError,
        t: english
      },
      {},
      env.utils
    );
    await savePrefillDefaults(undefined, '8');
  },
  [`${SELECTOR}#handleTimeSettingChange`]: async (env) => {
    const handleTimeSettingChange = bindLifted(
      liftConstArrow(SELECTOR, 'handleTimeSettingChange'),
      {
        setPendingTimeSetting: () => 1,
        dropPendingTimeSetting: () => undefined,
        notifyError: env.notifyError,
        preferencesService,
        t: english
      },
      {},
      env.utils
    );
    await handleTimeSettingChange('utc');
  },
  // The Users page's preferences of the viewer's own session; the Save that called the write shows
  // what it rejects with.
  [`${SESSION_PANE}#writePreference`]: async (env) => {
    const { utils } = env;
    const writePreference = bindLifted(
      liftConstArrow(SESSION_PANE, 'writePreference'),
      {
        clickCountRef: { current: 0 },
        setPrefs: () => undefined,
        pendingRef: { current: new Map() },
        pendingTotalRef: { current: 0 },
        writeChainRef: { current: Promise.resolve() },
        reloadOwedRef: { current: false },
        reloadPrefs: async () => undefined,
        confirmedRef: { current: { ...SERVER_ROW } },
        session: { id: 'session-under-test', isCurrentSession: true },
        themeService: env.themeService,
        ApiService: env.api,
        t: english
      },
      {},
      utils
    );
    await writePreference('sharpCorners', true).catch((error) =>
      env.notifyError(utils('getErrorMessage')(error))
    );
  }
};

/**
 * Runs the handler of `site` once, its save `refused` by the server or left unanswered until its
 * deadline, and returns the last notice the person was shown, or null for none. `t` has the clock
 * and `AbortSignal.timeout` mocked, the latter handing out the signals in `deadlines`.
 */
const noticeAfter = async (t, deadlines, site, refused) => {
  const notices = [];
  deadlines.length = 0;
  return withBrowserGlobals(async () => {
    const page = await themePage({
      '@utils/constants': DISPLAY_EVENTS,
      './preferences.service': preferencesUrl
    });
    globalThis.window = new EventTarget();
    globalThis.document = { documentElement: { setAttribute: () => undefined } };
    page.themeService.initializePreferences(SERVER_ROW);
    page.themeService.currentTheme = customTheme('dark-default');

    globalThis.fetch = (url, options = {}) => {
      if ((options.method ?? 'GET') === 'GET') return Promise.resolve(reply(200, SERVER_ROW));
      if (refused) return Promise.resolve(reply(500, { error: 'The database is unavailable' }));
      return new Promise((_, reject) => {
        options.signal?.addEventListener('abort', () => reject(options.signal.reason));
      });
    };

    // Compiled before the click, so the save is on the wire by the time its deadline passes.
    const env = {
      themeService: page.themeService,
      api: await loadApi(site),
      utils: await shippedUtils(site.split('#')[0]),
      notifyError: (message) => notices.push(message),
      addNotification: ({ message }) => notices.push(message)
    };
    return quietConsole(async () => {
      const saving = CASES[site](env).then(() => 'ended');
      await turns(5);
      if (!refused) {
        t.mock.timers.tick(SAVE_DEADLINE_MS);
        for (const deadline of deadlines)
          deadline.abort(new DOMException('The operation timed out.', 'TimeoutError'));
      }
      const ending = await Promise.race([saving, turns(20).then(() => 'still running')]);
      await turns(5);
      return ending === 'ended' ? (notices.at(-1) ?? null) : ending;
    });
  });
};

test('a settings save with no answer is not reported as refused, at every handler that saves a setting', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const deadlines = [];
  t.mock.method(AbortSignal, 'timeout', () => {
    const deadline = new AbortController();
    deadlines.push(deadline);
    return deadline.signal;
  });
  const sites = [...new Set(handlerCalls(SAVES).map(({ file, handler }) => `${file}#${handler}`))];
  assert.ok(sites.length > 0, 'no handler that saves a setting was found');

  const failures = [];
  for (const site of sites) {
    if (!(site in CASES)) {
      failures.push(`${site}: no case here runs this save`);
      continue;
    }
    const whenRefused = await noticeAfter(t, deadlines, site, true);
    const withoutAnswer = await noticeAfter(t, deadlines, site, false);
    if (whenRefused === null || whenRefused === 'still running')
      failures.push(`${site}: a save the server refused showed no notice (${whenRefused})`);
    else if (withoutAnswer === 'still running')
      failures.push(`${site}: a save nothing answered was still running after its deadline`);
    else if (withoutAnswer === null)
      failures.push(`${site}: a save nothing answered in 10 s showed no notice at all`);
    else if (withoutAnswer === whenRefused)
      failures.push(
        `${site}: a save nothing answered in 10 s says "${withoutAnswer}", the same as a save the server refused, while the server may still store it`
      );
  }
  assert.deepEqual(failures, [], failures.join('\n'));
});
