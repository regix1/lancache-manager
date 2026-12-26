import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, quietConsole, turns } from './component-hooks.mjs';
import { eventNameOf, methodBody, readApi } from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { rereadsAfter, signalRTypes } from './reset-readers.mjs';
import { bareAnswer, reply } from './sign-out-auth-service.mjs';
import {
  customTheme,
  PREVIEW_THEME_ID,
  SELECTED_THEME,
  themePage,
  withBrowserGlobals
} from './theme-page.mjs';
import {
  authModule,
  declaredValue,
  moduleUrl,
  preferencesServiceUrl
} from './transpile-module.mjs';

/**
 * When another admin adds, edits, or deletes a theme, ThemeController broadcasts a theme-list
 * event: open ThemeManager and UserTab pages reload their theme lists, and every page repaints the
 * custom theme it shows, without a manual reload or reconnect. The switches a page was told of keep
 * their value over an older row read after a sign-in.
 */
const IGNORED_THEME_EVENTS = new Set(['UserPreferencesUpdated', 'DefaultGuestThemeChanged']);

const eventsReachedBy = (source, method, seen = new Set()) => {
  if (seen.has(method)) return [];
  seen.add(method);

  let body;
  try {
    body = methodBody(source, method);
  } catch {
    const arrow = new RegExp(
      `(?:public|private|internal|protected)[^;{=()]*\\b${method}\\s*\\([^)]*\\)\\s*=>\\s*([^;]+);`
    ).exec(source);
    if (!arrow) return [];
    body = arrow[1];
  }

  const events = [...body.matchAll(/\b(?:Notify\w*|SendAsync)\s*\(\s*(SignalREvents\.\w+)/g)]
    .map((found) => eventNameOf(found[1]))
    .filter((name) => !IGNORED_THEME_EVENTS.has(name));

  for (const call of body.matchAll(/\b([A-Z]\w+)\s*\(/g)) {
    if (seen.has(call[1])) continue;
    events.push(...eventsReachedBy(source, call[1], seen));
  }
  return [...new Set(events)];
};

test('adding, editing, or deleting a theme announces a list event that refreshes ThemeManager and UserTab', async () => {
  const controller = readApi('Controllers/Preferences/ThemeController.cs');
  const uploadEvents = eventsReachedBy(controller, 'UploadThemeAsync');
  const deleteEvents = eventsReachedBy(controller, 'DeleteTheme');
  const cleanupEvents = eventsReachedBy(controller, 'CleanupThemes');
  const listEvents = [...new Set([...uploadEvents, ...deleteEvents, ...cleanupEvents])];

  assert.ok(
    listEvents.length > 0,
    'ThemeController sends no theme-list SignalR event beyond UserPreferencesUpdated and DefaultGuestThemeChanged'
  );

  for (const [route, events] of [
    ['UploadThemeAsync', uploadEvents],
    ['DeleteTheme', deleteEvents],
    ['CleanupThemes', cleanupEvents]
  ]) {
    assert.ok(
      events.length > 0,
      `${route} sends no theme-list SignalR event (expected one of ${JSON.stringify(listEvents)})`
    );
  }

  const event = listEvents[0];
  assert.ok(signalRTypes.SIGNALR_EVENTS.includes(event), `SIGNALR_EVENTS does not list '${event}'`);

  const themeManagerSeen = await quietConsole(() =>
    rereadsAfter(
      {
        file: 'src/components/features/management/theme/ThemeManager.tsx',
        values: { isConnected: true },
        rereads: ['loadThemes']
      },
      (socket) => socket.deliver(event)
    )
  );
  assert.deepEqual(themeManagerSeen.threw, [], `ThemeManager handler threw on '${event}'`);
  assert.ok(
    themeManagerSeen.asked.includes('loadThemes'),
    `ThemeManager did not call loadThemes when '${event}' arrived`
  );

  const userTabSeen = await quietConsole(() =>
    rereadsAfter(
      {
        file: 'src/components/features/user/UserTab.tsx',
        values: {
          isConnected: true,
          guestDefaultPushesRef: {
            current: { duration: 0, guestLock: 0, theme: 0, refreshRate: 0, refreshRateLock: 0 }
          }
        },
        rereads: ['loadGuestDefaults']
      },
      (socket) => socket.deliver(event)
    )
  );
  assert.deepEqual(userTabSeen.threw, [], `UserTab handler threw on '${event}'`);
  assert.ok(
    userTabSeen.asked.includes('loadGuestDefaults'),
    `UserTab did not call loadGuestDefaults when '${event}' arrived`
  );
});

const APP_EVENTS = declaredValue('src/utils/constants.ts', 'APP_EVENTS');
const CONSTANTS = moduleUrl(
  `export const API_BASE = '/api';
   export const APP_EVENTS = ${JSON.stringify(APP_EVENTS)};
   export const PREVIEW_THEME_ID = '${PREVIEW_THEME_ID}';`
);

/** The custom theme `id` as the server holds it after the edit named `edit`. */
const edited = (id, edit) => {
  const theme = customTheme(id);
  return { ...theme, meta: { ...theme.meta, name: edit } };
};

/**
 * A page other than Themes with `id` on screen: the shipped preferences service on a live
 * connection, and the shipped theme service hearing it. Every theme download is held in `downloads`
 * until the test answers it; `painted` lists the name of each theme drawn, `messages` each toast.
 */
const openDashboard = async (id) => {
  const page = await themePage({ '@utils/constants': CONSTANTS });
  const { default: preferencesService } = await import(
    await preferencesServiceUrl({
      '../utils/constants': CONSTANTS,
      '@utils/constants': CONSTANTS
    })
  );
  const { themeService, store } = page;
  globalThis.window = new EventTarget();
  const messages = [];
  globalThis.window.addEventListener(APP_EVENTS.SHOW_TOAST, ({ detail }) =>
    messages.push(detail.message)
  );
  const downloads = [];
  globalThis.fetch = (url) => {
    const answer = deferred();
    downloads.push({ id: String(url).split('/themes/')[1], answer });
    return answer.promise;
  };
  const painted = [];
  const { applyTheme } = themeService;
  themeService.applyTheme = (theme, options) => {
    applyTheme(theme, options);
    painted.push(theme.meta.name);
  };
  const builtIn = themeService.getBuiltInThemes().find((theme) => theme.meta.id === id);
  themeService.currentTheme = builtIn ?? edited(id, 'before');
  store.setItem(SELECTED_THEME, id);
  const hub = eventHub();
  hub.isConnected = false;
  let remove = null;
  // The effect of `App.tsx`: it runs again whenever the connection state changes.
  const connect = (isConnected) => {
    hub.isConnected = isConnected;
    remove?.();
    remove = preferencesService.setupSignalRListener(hub);
    themeService.setupPreferenceListeners();
  };
  connect(false);
  connect(true);
  const answer = async (index, response) => {
    downloads[index].answer.resolve(response);
    await turns(6);
  };
  // The first connection asks for the theme too, and is answered before the case starts.
  await turns(2);
  for (const index of downloads.keys()) await answer(index, reply(200, edited(id, 'before')));
  downloads.length = 0;
  painted.length = 0;
  return {
    themeService,
    store,
    downloads,
    painted,
    messages,
    connect,
    answer,
    edit: async () => {
      hub.deliver('ThemesChanged');
      await turns(2);
    }
  };
};

/** Runs `run` with nothing of its page left on the globals afterwards. */
const onDashboard = (id, run) =>
  withBrowserGlobals(async () => quietConsole(async () => run(await openDashboard(id))));

test('an edit of the theme in use repaints any page once, and the last of two quick edits shows', async () => {
  await onDashboard('mine', async (page) => {
    await page.edit();
    assert.deepEqual(
      page.downloads.map(({ id }) => id),
      ['mine'],
      'one event must read the theme in use once'
    );
    await page.answer(0, reply(200, edited('mine', 'first')));
    assert.deepEqual(page.painted, ['first']);
    assert.equal(page.store.getItem(SELECTED_THEME), 'mine');
  });

  for (const order of [
    [0, 1],
    [1, 0]
  ]) {
    await onDashboard('mine', async (page) => {
      await page.edit();
      await page.edit();
      const answers = [edited('mine', 'first'), edited('mine', 'second')];
      for (const index of order) await page.answer(index, reply(200, answers[index]));
      assert.equal(page.themeService.currentTheme.meta.name, 'second', `answered ${order}`);
      assert.equal(page.painted.at(-1), 'second', `answered ${order}`);
    });
  }
});

test('an edit of a theme whose file name has a space reaches other pages by its id, and the list names the file', async () => {
  await onDashboard('MyTheme', async (page) => {
    await page.edit();
    assert.deepEqual(
      page.downloads.map(({ id }) => id),
      ['MyTheme']
    );
    await page.answer(0, reply(200, edited('MyTheme', 'first')));
    assert.deepEqual(page.painted, ['first']);
    assert.equal(page.store.getItem(SELECTED_THEME), 'MyTheme');

    const listed = { id: 'MyTheme', name: 'My Theme', fileName: 'My Theme.toml', format: 'toml' };
    globalThis.fetch = async (url) =>
      String(url).endsWith('/themes')
        ? reply(200, [listed])
        : reply(200, edited(String(url).split('/themes/')[1], 'first'));
    const { themes, loadError } = await page.themeService.loadThemes();
    assert.equal(loadError, null);
    const { meta, fileName } = themes.at(-1);
    assert.deepEqual([meta.id, meta.name, fileName], ['MyTheme', 'first', 'My Theme.toml']);
  });
});

test('a repaint that fails is reported once, unless the theme was deleted or a newer one replaced it', async () => {
  for (const [response, messages] of [
    [bareAnswer(503), ['management.themes.notifications.updateFailed']],
    [reply(200, 'not a theme'), ['management.themes.notifications.updateFailed']],
    [bareAnswer(404), []]
  ]) {
    await onDashboard('mine', async (page) => {
      await page.edit();
      await page.answer(0, response);
      assert.deepEqual(page.painted, []);
      assert.deepEqual(page.messages, messages);
    });
    await onDashboard('mine', async (page) => {
      await page.edit();
      await page.edit();
      await page.answer(1, reply(200, edited('mine', 'second')));
      await page.answer(0, response);
      assert.deepEqual(page.painted, ['second']);
      assert.deepEqual(page.messages, []);
    });
  }
});

test('a theme edit paints over no draft, no other choice and no built-in theme', async () => {
  await onDashboard('mine', async (page) => {
    page.themeService.applyTheme(edited(PREVIEW_THEME_ID, 'draft'), { persist: false });
    await page.edit();
    assert.deepEqual(page.downloads, [], 'an open draft has no stored file to read');
    assert.deepEqual(page.painted, ['draft']);
  });
  await onDashboard('mine', async (page) => {
    await page.edit();
    page.themeService.applyTheme(edited(PREVIEW_THEME_ID, 'draft'), { persist: false });
    await page.answer(0, reply(200, edited('mine', 'first')));
    assert.deepEqual(page.painted, ['draft'], 'the edit was painted over a draft opened meanwhile');
  });
  await onDashboard('mine', async (page) => {
    await page.edit();
    page.themeService.applyTheme(edited('other', 'other'));
    await page.answer(0, bareAnswer(503));
    assert.deepEqual(page.painted, ['other'], 'the edit was painted over a newer choice');
    assert.deepEqual(page.messages, []);
  });
  await onDashboard('graphite', async (page) => {
    await page.edit();
    assert.deepEqual([page.downloads, page.painted], [[], []]);
  });
});

test('a theme edit repaints a preview without saving it, and never paints the chosen theme over it', async () => {
  await onDashboard('chosen', async (page) => {
    page.themeService.setOriginalThemeBeforePreview('chosen');
    page.themeService.setPreviewTheme('previewed');
    page.themeService.currentTheme = edited('previewed', 'before');
    await page.edit();
    assert.deepEqual(
      page.downloads.map(({ id }) => id),
      ['previewed']
    );
    await page.answer(0, reply(200, edited('previewed', 'first')));
    assert.deepEqual(page.painted, ['first']);
    assert.equal(page.themeService.getCurrentThemeId(), 'previewed');
    assert.equal(page.store.getItem(SELECTED_THEME), 'chosen', 'the preview became the choice');
  });
});

test('an edit missed while the connection was down shows once it is back', async () => {
  await onDashboard('mine', async (page) => {
    page.connect(false);
    await turns(2);
    assert.deepEqual(page.downloads, [], 'a lost connection reads nothing');
    page.connect(true);
    await turns(2);
    assert.equal(page.downloads.length, 1, 'the connection came back and nothing was read');
    await page.answer(0, reply(200, edited('mine', 'missed')));
    assert.deepEqual(page.painted, ['missed']);
  });
});

test('a theme still being loaded shows although the connection comes up or a theme is edited meanwhile', async () => {
  const loads = {
    'the theme of the account': (page) => void page.themeService.reloadThemeAfterAuth(true),
    'a pushed choice': () =>
      globalThis.window.dispatchEvent(
        new CustomEvent(APP_EVENTS.PREFERENCE_CHANGED, {
          detail: { key: 'selectedTheme', value: 'chosen' }
        })
      )
  };
  for (const [name, load] of Object.entries(loads)) {
    for (const meanwhile of ['connect', 'edit']) {
      for (const order of ['choice first', 'repaint first']) {
        await onDashboard('old', async (page) => {
          const label = `${name}, ${meanwhile}, ${order}`;
          page.store.setItem(SELECTED_THEME, 'chosen');
          load(page);
          await turns(4);
          assert.deepEqual(
            page.downloads.map(({ id }) => id),
            ['chosen'],
            label
          );
          if (meanwhile === 'edit') await page.edit();
          else {
            page.connect(false);
            page.connect(true);
            await turns(2);
          }
          const repaint = page.downloads.findIndex(({ id }) => id === 'old');
          const answers = [
            () => page.answer(0, reply(200, edited('chosen', 'choice'))),
            () => (repaint === -1 ? null : page.answer(repaint, reply(200, edited('old', 'old'))))
          ];
          for (const step of order === 'choice first' ? answers : answers.toReversed())
            await step();
          assert.equal(page.themeService.getCurrentThemeId(), 'chosen', label);
          assert.equal(page.painted.at(-1), 'choice', label);
        });
      }
    }
  }
});

const SWITCH_READS = moduleUrl(
  `export default {
     setPreference: async () => 'saved',
     readPreferences: () => globalThis.__switchReads.next()
   };`
);

/**
 * The theme service of a guest whose row still has square corners off and hints on. Each read of the
 * row is held in `reads`; `announce` tells the page that a switch changed.
 */
const openForGuest = async (sessionId) => {
  const { url, auth } = await authModule(sessionId);
  auth.authMode = 'guest';
  const page = await themePage({
    '@utils/constants': CONSTANTS,
    './preferences.service': SWITCH_READS,
    './auth.service': url
  });
  globalThis.window = new EventTarget();
  globalThis.document = { documentElement: { setAttribute: () => undefined } };
  const reads = [];
  globalThis.__switchReads = {
    next: () => {
      const read = deferred();
      reads.push(read);
      return read.promise;
    }
  };
  page.themeService.setupPreferenceListeners();
  const row = {
    selectedTheme: 'dark-default',
    sharpCorners: false,
    disableFocusOutlines: false,
    disableTooltips: false,
    picsAlwaysVisible: false,
    disableStickyNotifications: false
  };
  return {
    auth,
    reads,
    reload: async () => {
      void page.themeService.reloadThemeAfterAuth(false);
      await turns(2);
    },
    announce: (key, value) =>
      globalThis.window.dispatchEvent(
        new CustomEvent(APP_EVENTS.PREFERENCE_CHANGED, { detail: { key, value } })
      ),
    answer: async (index, changes = {}) => {
      reads[index].resolve(changes === null ? null : { ...row, ...changes });
      await turns(6);
    },
    shown: () => [
      page.themeService.getSharpCornersSync(),
      page.themeService.getDisableTooltipsSync()
    ]
  };
};

const forGuest = (run) =>
  withBrowserGlobals(() =>
    quietConsole(async () => {
      try {
        await run(await openForGuest('guest-1'));
      } finally {
        delete globalThis.__switchReads;
      }
    })
  );

test('a switch announced before or during the read after sign-in keeps its value', async () => {
  await forGuest(async (page) => {
    page.announce('sharpCorners', true);
    await page.reload();
    page.announce('disableTooltips', true);
    await page.answer(0);
    assert.deepEqual(page.shown(), [true, true]);
  });

  // A read that fails did not settle the switch, so the next good one still leaves it.
  await forGuest(async (page) => {
    page.announce('sharpCorners', true);
    await page.reload();
    await page.answer(0, null);
    await page.reload();
    await page.answer(1);
    assert.deepEqual(page.shown(), [true, false]);
  });

  // A read sent before the announcement never saw it, whichever of two reads answers first.
  for (const order of [
    [0, 1],
    [1, 0]
  ]) {
    await forGuest(async (page) => {
      await page.reload();
      page.announce('sharpCorners', true);
      await page.reload();
      for (const index of order) await page.answer(index);
      assert.deepEqual(page.shown(), [true, false], `reads answered in the order ${order}`);
    });
  }
});

test('a settled switch follows the next read again', async () => {
  await forGuest(async (page) => {
    page.announce('sharpCorners', true);
    await page.reload();
    await page.answer(0);
    await page.reload();
    await page.answer(1);
    assert.deepEqual(page.shown(), [false, false]);
  });
});

test('a switch an account set does not reach the guest who signs in after it in the same window', async () => {
  for (const announced of ['before the read', 'during the read']) {
    await forGuest(async (page) => {
      page.auth.sessionId = 'account-1';
      page.auth.authMode = 'authenticated';
      if (announced === 'before the read') page.announce('sharpCorners', true);
      else {
        await page.reload();
        page.announce('sharpCorners', true);
      }
      page.auth.sessionId = 'guest-2';
      page.auth.authMode = 'guest';
      await page.reload();
      for (const index of [...page.reads.keys()].reverse()) await page.answer(index);
      assert.deepEqual(page.shown(), [false, false], announced);
    });
  }
});
