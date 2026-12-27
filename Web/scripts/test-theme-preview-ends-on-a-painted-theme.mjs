import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import { openThemeMenu } from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { ownPane } from './session-preferences-pane.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { openThemePage, themeToml } from './stored-theme-files.mjs';
import { addPage, showing, showTab, waitFor } from './tab-page.mjs';
import {
  bannerStop,
  customTheme,
  EDITORS,
  mountManager,
  mountThemeManager,
  openEditorOnDraft,
  PREVIEW_THEME_ID,
  SELECTED_THEME,
  themePage,
  withBrowserGlobals
} from './theme-page.mjs';
import { moduleUrl, ordersOf, settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * Ending a theme preview or a theme editor leaves the page on a theme it paints and stores, with the
 * header's Stop preview banner shown only while a preview is on screen. Management > Themes: a
 * second Preview clicked while the first preview runs, with the header's Stop preview clicked while
 * the second theme still downloads, in every order. And every place that puts back or paints a
 * theme by id, when that theme was deleted in another window: Stop preview, closing the Edit and
 * Create theme dialogs, Preview on the theme card, and picking a theme on your own session. A
 * preview belongs to the window that shows it: a theme picked elsewhere waits for its end, and a
 * window whose preview ended in another one goes to the chosen theme.
 */

const CHOSEN = 'light-default';
const FIRST_PREVIEW = 'custom-neon';
const SECOND_PREVIEW = 'custom-ember';
const DELETED = 'custom-gone';

/** Management > Themes on a page showing `CHOSEN`, listing `listed` as custom themes. */
const themesPage = async (listed) => {
  globalThis.window = new EventTarget();
  const page = await themePage();
  page.themeService.loadThemes = async () => ({
    themes: [...page.themeService.getBuiltInThemes(), ...listed.map(customTheme)],
    loadError: null
  });
  page.themeService.applyTheme(await page.themeService.getTheme(CHOSEN));
  const manager = mountThemeManager(page);
  manager.card(CHOSEN);
  await turns(4);
  return { page, manager };
};

/** Stops whatever preview is still running from the header banner. */
const stopFromBanner = async (page) => {
  const banner = bannerStop(page);
  try {
    await quietConsole(() => banner.stop());
  } finally {
    banner.unmount();
  }
  await turns(4);
};

test("the header's Stop preview clicked while a second preview still downloads ends on the theme chosen before either preview, in every order", async () => {
  const broken = [];
  await withBrowserGlobals(async () => {
    const steps = [
      { name: "the header's Stop preview is clicked", run: (page) => stopFromBanner(page) },
      {
        name: `${SECOND_PREVIEW} finishes downloading`,
        run: async (page) => {
          page.answerFetch(SECOND_PREVIEW, 200);
          await turns(4);
        }
      }
    ];
    for (const order of ordersOf(steps)) {
      const { page, manager } = await themesPage([FIRST_PREVIEW, SECOND_PREVIEW]);
      try {
        page.answerFetch(FIRST_PREVIEW, 200);
        await quietConsole(() => manager.card(FIRST_PREVIEW).props.onPreview(FIRST_PREVIEW));
        await turns(4);
        assert.equal(page.themeService.getPreviewTheme(), FIRST_PREVIEW, 'the first preview runs');
        const switching = manager.card(SECOND_PREVIEW).props.onPreview(SECOND_PREVIEW);
        await turns(2);
        for (const step of order) await step.run(page);
        await quietConsole(() => switching);
        await turns(4);
        // A preview still running after both steps is the one the person stops next.
        if (page.themeService.getPreviewTheme()) await stopFromBanner(page);
        const shown = page.painted.at(-1);
        const stored = page.store.getItem(SELECTED_THEME);
        if (shown !== CHOSEN || stored !== CHOSEN) {
          broken.push(
            `${order.map((step) => step.name).join(' then ')}, then every preview stopped: the page shows ${shown} and the browser stores ${stored} while the theme chosen before the previews is ${CHOSEN}`
          );
        }
      } finally {
        manager.unmount();
      }
    }
  });
  assert.deepEqual(broken, [], broken.join('\n'));
});

/** A preview the header banner names that is not the theme on screen. */
const bannerDisagrees = ({ shown, previewing }) =>
  previewing !== null && previewing !== shown
    ? `the header banner says ${previewing} is previewed while the page shows ${shown}`
    : null;

/**
 * Every place that paints a theme by id, run when that theme was deleted in another window. `run`
 * returns the page and the failure notices raised; `wrong` reads what the person sees after it (the
 * theme painted last, the theme the browser stores, the preview the header banner names, null when
 * hidden) and names what is wrong, or returns null.
 */
const DELETED_THEME_SITES = [
  ...[
    { label: 'the header banner', stop: (page) => stopFromBanner(page) },
    {
      label: 'the theme card',
      stop: async (page, manager) => {
        await quietConsole(() => manager.card(FIRST_PREVIEW).props.onPreview(FIRST_PREVIEW));
        await turns(4);
      }
    }
  ].map((path) => ({
    label: `Stop preview from ${path.label}, the theme to return to deleted`,
    run: async () => {
      const { page, manager } = await themesPage([DELETED, FIRST_PREVIEW]);
      try {
        page.answerFetch(DELETED, 200);
        page.answerFetch(FIRST_PREVIEW, 200);
        page.themeService.applyTheme(await page.themeService.getTheme(DELETED));
        await quietConsole(() => manager.card(FIRST_PREVIEW).props.onPreview(FIRST_PREVIEW));
        await turns(4);
        assert.equal(page.themeService.getPreviewTheme(), FIRST_PREVIEW, 'the preview runs');
        page.answerFetch(DELETED, 404);
        await path.stop(page, manager);
        return { page, notices: [] };
      } finally {
        manager.unmount();
      }
    },
    wrong: (seen) =>
      bannerDisagrees(seen) ??
      (seen.previewing === null && (seen.shown === FIRST_PREVIEW || seen.shown !== seen.stored)
        ? `the preview ended, yet the page shows ${seen.shown} and the browser stores ${seen.stored}`
        : null)
  })),
  ...EDITORS.map((editor) => ({
    label: `${editor.label} closed, the theme it was opened over deleted`,
    run: async () => {
      const { page, close, unmount } = await openEditorOnDraft(editor);
      try {
        await close();
        await quietConsole(async () => {
          page.answerFetch('custom-saved', 404);
          await turns(4);
        });
        return { page, notices: [] };
      } finally {
        unmount();
      }
    },
    wrong: ({ shown }) =>
      shown === PREVIEW_THEME_ID
        ? `the dialog closed, yet the page still shows its unsaved draft (${shown})`
        : null
  })),
  {
    label: 'Preview on a theme card, the theme deleted',
    run: async () => {
      const { page, manager } = await themesPage([DELETED]);
      try {
        page.answerFetch(DELETED, 404);
        await quietConsole(() => manager.card(DELETED).props.onPreview(DELETED));
        await turns(4);
        return { page, notices: [] };
      } finally {
        manager.unmount();
      }
    },
    wrong: bannerDisagrees
  },
  {
    label: 'your own session given a theme, the theme deleted',
    run: async () => {
      const browserWindow = new EventTarget();
      globalThis.window = browserWindow;
      const page = await themePage();
      page.themeService.setupPreferenceListeners();
      page.themeService.applyTheme(await page.themeService.getTheme(CHOSEN));
      page.answerFetch(DELETED, 404);
      const toasts = [];
      browserWindow.addEventListener('show-toast', (event) => {
        if (event.detail.type === 'error') toasts.push({ message: event.detail.message });
      });
      // The pane's theme download is the shipped theme service's, on this page.
      const pane = ownPane((themeId) => page.themeService.setTheme(themeId));
      await quietConsole(async () => {
        pane.savePreference('selectedTheme', DELETED);
        await turns(4);
        // What the provider sends when the server's push names the stored pick.
        browserWindow.dispatchEvent(
          new CustomEvent('preference-changed', {
            detail: { key: 'selectedTheme', value: DELETED }
          })
        );
        await turns(4);
      });
      assert.equal(pane.server.current.selectedTheme, DELETED, 'the server stored the pick');
      return { page, notices: [...pane.notices, ...toasts] };
    },
    // The session row now names the deleted theme: the page moves off the old theme or says why.
    wrong: ({ shown, notices }) =>
      shown === CHOSEN && notices.length === 0
        ? `the session's theme is ${DELETED}, the page still shows ${shown} and nothing says the theme could not be shown`
        : null
  }
];

test('every place that paints a theme by id, given a theme deleted in another window, leaves the page on a theme it paints and stores, or says it could not', async () => {
  const broken = [];
  assert.ok(DELETED_THEME_SITES.length > 0, 'at least one site paints a theme by id');
  await withBrowserGlobals(async () => {
    for (const site of DELETED_THEME_SITES) {
      const { page, notices } = await site.run();
      const wrong = site.wrong({
        shown: page.painted.at(-1),
        stored: page.store.getItem(SELECTED_THEME),
        previewing: page.themeService.getPreviewTheme(),
        notices
      });
      if (wrong !== null) broken.push(`${site.label}: ${wrong}`);
    }
  });
  assert.deepEqual(broken, [], broken.join('\n'));
});

// Two windows of one browser share the storage; every window gets the server's pushes. Node sends no
// `storage` event by itself, and a window that made the change does nothing when it hears one.
const PICKED = 'graphite';
const ROW_SERVICE = moduleUrl(
  `export default {
     setPreference: async () => 'saved',
     loadPreferences: () => globalThis.__preferencesRow(),
     readPreferences: () => globalThis.__preferencesRow()
   };`
);
const GUEST = moduleUrl(`export default { authMode: 'guest' };`);
// The request for the guests' default; an answer that names no theme means the built-in default.
const GUEST_DEFAULT = 'preferences/guest';

/**
 * A window with Management > Themes open on `onScreen`; `store` is the storage of the browser it runs
 * in. A window of a page that loads has nothing painted yet (`onScreen` null).
 */
const openWindow = async ({ store, onScreen = CHOSEN, aliases } = {}) => {
  const page = await themePage({ './preferences.service': ROW_SERVICE, ...aliases }, store);
  page.themeService.loadThemes = async () => ({
    themes: [
      ...page.themeService.getBuiltInThemes(),
      ...[FIRST_PREVIEW, SECOND_PREVIEW].map(customTheme)
    ],
    loadError: null
  });
  if (onScreen) page.themeService.applyTheme(await page.themeService.getTheme(onScreen));
  page.themeService.setupPreferenceListeners();
  const manager = mountThemeManager(page);
  manager.card(CHOSEN);
  await turns(4);
  return {
    page,
    manager,
    // What the person sees: the theme on screen, and the preview the badge names
    seen: () => [page.themeService.getCurrentThemeId(), page.themeService.getPreviewShownHere()],
    preview: async (id) => {
      await quietConsole(() => manager.card(id).props.onPreview(id));
      await turns(4);
      globalThis.window.dispatchEvent(new Event('storage'));
      await turns(4);
    },
    stop: async () => {
      await stopFromBanner(page);
      globalThis.window.dispatchEvent(new Event('storage'));
      await turns(4);
    },
    pick: async (id) => {
      const picked = manager.slider().props.onCommit(id);
      await turns(2);
      manager.saves.at(-1).resolve('saved');
      await picked;
      globalThis.window.dispatchEvent(new Event('storage'));
      await turns(4);
    }
  };
};

/** Two windows of one browser, both on `CHOSEN`, with every custom theme answered. */
const openTwoWindows = async () => {
  globalThis.window = new EventTarget();
  const first = await openWindow();
  const second = await openWindow({ store: first.page.store });
  for (const id of [FIRST_PREVIEW, SECOND_PREVIEW]) second.page.answerFetch(id, 200);
  return { first, second, store: first.page.store };
};

/** What the server's push of a changed preference does in every window that hears it. */
const push = async (key, value) => {
  await quietConsole(async () => {
    globalThis.window.dispatchEvent(
      new CustomEvent('preference-changed', { detail: { key, value } })
    );
    await turns(6);
  });
};

/** Runs `run` with a page's globals and with the preferences row `globalThis.__preferencesRow` reads. */
const inBrowser = (run) =>
  withBrowserGlobals(async () => {
    globalThis.document = {
      documentElement: { setAttribute: () => undefined },
      getElementById: () => null
    };
    try {
      await run();
    } finally {
      delete globalThis.__preferencesRow;
    }
  });

test('a theme picked in another browser leaves a running preview on screen, and Stop preview shows the picked one', async () => {
  await inBrowser(async () => {
    // Null is the guests' default again, which the server names as the built-in default here.
    for (const [picked, shown] of [
      [PICKED, PICKED],
      [null, 'dark-default']
    ]) {
      globalThis.window = new EventTarget();
      const own = await openWindow();
      own.page.answerFetch(FIRST_PREVIEW, 200);
      own.page.answerFetch(GUEST_DEFAULT, 200);
      await own.preview(FIRST_PREVIEW);
      await push('selectedTheme', picked);
      assert.deepEqual(own.seen(), [FIRST_PREVIEW, FIRST_PREVIEW], 'the push ended the preview');
      await own.stop();
      assert.deepEqual(own.seen(), [shown, null]);
      assert.equal(own.page.store.getItem(SELECTED_THEME), shown);
      own.manager.unmount();
    }
  });
});

test('a theme picked elsewhere while Stop preview downloads the older one is the theme it ends on', async () => {
  await inBrowser(async () => {
    globalThis.window = new EventTarget();
    const own = await openWindow({ onScreen: null });
    own.page.answerFetch(FIRST_PREVIEW, 200);
    own.page.themeService.applyTheme(customTheme(DELETED));
    await own.preview(FIRST_PREVIEW);
    const stopping = own.stop();
    await turns(2);
    await push('selectedTheme', PICKED);
    own.page.answerFetch(DELETED, 200);
    await stopping;
    assert.deepEqual(own.seen(), [PICKED, null]);
    assert.equal(own.page.store.getItem(SELECTED_THEME), PICKED);
    own.manager.unmount();
  });
});

test('a preview that another window ends or replaces leaves this window on the chosen theme without a badge', async () => {
  const endings = {
    'Stop in the other window': [(second) => second.stop(), CHOSEN],
    'a pick in the other window': [(second) => second.pick(PICKED), PICKED],
    'another preview there': [(second) => second.preview(SECOND_PREVIEW), CHOSEN],
    'another preview there, then Stop': [
      async (second) => {
        await second.preview(SECOND_PREVIEW);
        await second.stop();
      },
      CHOSEN
    ]
  };
  await inBrowser(async () => {
    for (const [label, [end, expected]] of Object.entries(endings)) {
      const { first, second, store } = await openTwoWindows();
      await first.preview(FIRST_PREVIEW);
      assert.deepEqual(second.seen(), [CHOSEN, null], 'a preview elsewhere shows no badge here');
      // The header's Stop of the second window works on the preview they share.
      if (label === 'Stop in the other window') await second.preview(FIRST_PREVIEW);
      await end(second);
      assert.deepEqual(first.seen(), [expected, null], label);
      assert.notEqual(store.getItem(SELECTED_THEME), FIRST_PREVIEW, label);
      first.manager.unmount();
      second.manager.unmount();
    }
  });
});

test('a theme editor closed after another window changed the preview shows the chosen theme, not the one it opened on', async () => {
  const changes = {
    'Stop in the other window': (second) => second.stop(),
    'another preview there': (second) => second.preview(SECOND_PREVIEW),
    'another preview there, then Stop': async (second) => {
      await second.preview(SECOND_PREVIEW);
      await second.stop();
    },
    'Stop, then the same preview started there again': async (second) => {
      await second.stop();
      await second.preview(FIRST_PREVIEW);
    }
  };
  await inBrowser(async () => {
    for (const editor of EDITORS) {
      for (const [label, change] of Object.entries(changes)) {
        const { first, second, store } = await openTwoWindows();
        await second.preview(FIRST_PREVIEW);
        await first.preview(FIRST_PREVIEW);
        const { close, unmount } = await openEditorOnDraft(editor, first.page);
        await change(second);
        assert.deepEqual(
          first.seen(),
          [PREVIEW_THEME_ID, null],
          `${label}: the open draft was painted over, or the badge stayed`
        );
        const stored = store.getItem(SELECTED_THEME);
        await close();
        await turns(4);
        assert.deepEqual(first.seen(), [CHOSEN, null], `${editor.label}, ${label}`);
        assert.equal(store.getItem(SELECTED_THEME), stored, `${label}: the close stored a theme`);
        unmount();
        first.manager.unmount();
        second.manager.unmount();
      }
      // Nothing changed elsewhere: the editor gives this window its own preview back.
      const { first, second } = await openTwoWindows();
      await first.preview(FIRST_PREVIEW);
      const { close, unmount } = await openEditorOnDraft(editor, first.page);
      await close();
      await turns(4);
      assert.deepEqual(first.seen(), [FIRST_PREVIEW, FIRST_PREVIEW], editor.label);
      unmount();
      first.manager.unmount();
      second.manager.unmount();
    }
  });
});

test('a window without a preview shows a picked theme at once, and the preview elsewhere returns to it', async () => {
  await inBrowser(async () => {
    const { first, second, store } = await openTwoWindows();
    await first.preview(FIRST_PREVIEW);
    await push('selectedTheme', PICKED);
    assert.deepEqual(second.seen(), [PICKED, null]);
    assert.deepEqual(first.seen(), [FIRST_PREVIEW, FIRST_PREVIEW]);
    // Picked again, it is on this window's screen already and still the one to return to.
    await push('selectedTheme', CHOSEN);
    await push('selectedTheme', PICKED);
    await first.stop();
    assert.deepEqual([...first.seen(), ...second.seen()], [PICKED, null, PICKED, null]);
    assert.equal(store.getItem(SELECTED_THEME), PICKED);

    // The previewing window is closed without Stop; the window left open hears the next pick.
    await first.preview(FIRST_PREVIEW);
    globalThis.window = new EventTarget();
    second.page.themeService.preferenceListenersSetup = false;
    second.page.themeService.setupPreferenceListeners();
    await push('selectedTheme', CHOSEN);
    globalThis.__preferencesRow = async () => null;
    const again = await openWindow({ store, onScreen: null });
    again.page.answerFetch(FIRST_PREVIEW, 200);
    await again.page.themeService.reloadThemeAfterAuth(true);
    assert.deepEqual(again.seen(), [FIRST_PREVIEW, FIRST_PREVIEW]);
    await again.stop();
    assert.deepEqual(again.seen(), [CHOSEN, null]);
    for (const { manager } of [first, second, again]) manager.unmount();
  });
});

test('square corners switched elsewhere store neither an open draft nor a stand-in for a theme that did not load', async () => {
  await inBrowser(async () => {
    for (const editor of EDITORS) {
      globalThis.window = new EventTarget();
      const own = await openWindow();
      const { close, unmount } = await openEditorOnDraft(editor, own.page);
      await push('sharpCorners', true);
      assert.equal(own.page.store.getItem(SELECTED_THEME), CHOSEN, 'the draft was stored');
      await close();
      assert.deepEqual(own.seen(), [CHOSEN, null], editor.label);
      assert.equal(own.page.themeService.getSharpCornersSync(), true);
      unmount();
      own.manager.unmount();
    }

    const { first, second, store } = await openTwoWindows();
    // The chosen theme is a custom one, and only the window that stops can download it.
    second.page.answerFetch(DELETED, 200);
    for (const { page } of [first, second]) page.themeService.applyTheme(customTheme(DELETED));
    await second.preview(FIRST_PREVIEW);
    await first.preview(FIRST_PREVIEW);
    await stopFromBanner(second.page);
    second.page.answerFetch(DELETED, 503);
    await quietConsole(async () => {
      globalThis.window.dispatchEvent(new Event('storage'));
      await turns(6);
    });
    assert.deepEqual(first.seen(), ['dark-default', null]);
    assert.equal(store.getItem(SELECTED_THEME), DELETED);
    await push('sharpCorners', true);
    assert.deepEqual(first.seen(), ['dark-default', null]);
    assert.equal(store.getItem(SELECTED_THEME), DELETED, 'the stand-in became the stored choice');
    first.manager.unmount();
    second.manager.unmount();
  });
});

/** The page of `store` loaded again: its first paint, then the read after the sign-in. */
const reopen = async (store, { row, status = 200, unreadable = false, duringRead, aliases }) => {
  globalThis.window = new EventTarget();
  const answer = deferred();
  globalThis.__preferencesRow = () => answer.promise;
  const again = await openWindow({ store, onScreen: null, aliases });
  const atFirstDrawing = again.page.themeService.getPreviewShownHere();
  again.page.answerFetch(GUEST_DEFAULT, 200);
  if (unreadable) {
    const baseFetch = globalThis.fetch;
    globalThis.fetch = (url) =>
      String(url).split('/themes/').at(-1).split('?')[0] === FIRST_PREVIEW
        ? Promise.resolve(reply(200, {}))
        : baseFetch(url);
  } else {
    again.page.answerFetch(FIRST_PREVIEW, status);
  }
  await quietConsole(async () => {
    await again.page.themeService.loadSavedTheme().catch(() => undefined);
    const read = again.page.themeService.reloadThemeAfterAuth(true).catch(() => undefined);
    await turns(2);
    await duringRead?.(again);
    answer.resolve(row);
    await read;
    await turns(4);
  });
  return { ...again, atFirstDrawing };
};

test('a page opened again during a preview returns to the theme its preferences name by then', async () => {
  const cases = [
    { label: 'the choice changed meanwhile', row: { selectedTheme: PICKED }, stop: PICKED },
    {
      label: "a guest follows the guests' default",
      row: { selectedTheme: null },
      aliases: { './auth.service': GUEST },
      stop: 'dark-default'
    },
    { label: 'the read failed', row: null, stop: CHOSEN },
    { label: 'the account has no theme stored', row: { selectedTheme: null }, stop: CHOSEN },
    {
      label: 'a push during the read is newer',
      row: { selectedTheme: 'dark-default' },
      duringRead: () => push('selectedTheme', PICKED),
      stop: PICKED
    }
  ];
  await inBrowser(async () => {
    for (const { label, stop, ...answers } of cases) {
      globalThis.window = new EventTarget();
      const own = await openWindow();
      own.page.answerFetch(FIRST_PREVIEW, 200);
      await own.preview(FIRST_PREVIEW);
      own.manager.unmount();
      const again = await reopen(own.page.store, answers);
      assert.equal(again.atFirstDrawing, FIRST_PREVIEW, `${label}: no badge at the first drawing`);
      assert.deepEqual(again.seen(), [FIRST_PREVIEW, FIRST_PREVIEW], label);
      await again.stop();
      assert.deepEqual(again.seen(), [stop, null], label);
      again.manager.unmount();
    }
  });
});

test('a page opened again on a preview that is gone shows the chosen theme, and one it cannot read keeps the badge', async () => {
  await inBrowser(async () => {
    for (const { status, unreadable, duringRead, expected, keys } of [
      { status: 404, expected: [PICKED, null], keys: [null, null] },
      {
        status: 404,
        duringRead: () => push('selectedTheme', CHOSEN),
        expected: [CHOSEN, null],
        keys: [null, null]
      },
      { status: 503, expected: ['dark-default', FIRST_PREVIEW], keys: [FIRST_PREVIEW, PICKED] },
      {
        status: 200,
        unreadable: true,
        expected: ['dark-default', FIRST_PREVIEW],
        keys: [FIRST_PREVIEW, PICKED]
      }
    ]) {
      globalThis.window = new EventTarget();
      const own = await openWindow();
      own.page.answerFetch(FIRST_PREVIEW, 200);
      await own.preview(FIRST_PREVIEW);
      own.manager.unmount();
      const again = await reopen(own.page.store, {
        row: { selectedTheme: PICKED },
        status,
        unreadable,
        duringRead
      });
      const label = unreadable ? 'an unreadable file' : `status ${status}`;
      assert.deepEqual(again.seen(), expected, `the previewed theme answers ${label}`);
      assert.deepEqual(
        [
          again.page.themeService.getPreviewTheme(),
          again.page.themeService.getOriginalThemeBeforePreview()
        ],
        keys,
        `the preview storage keys after ${label}`
      );
      again.manager.unmount();
    }
  });
});

test('a preferences reset during a preview takes the badge away, and a theme picked elsewhere shows at once', async () => {
  await inBrowser(async () => {
    for (const pushedDuringRead of [false, true]) {
      const ownWindow = new EventTarget();
      globalThis.window = ownWindow;
      const own = await openWindow();
      own.page.answerFetch(FIRST_PREVIEW, 200);
      own.page.answerFetch(GUEST_DEFAULT, 200);
      await own.preview(FIRST_PREVIEW);
      own.page.store.setItem('lancache_theme_css', '/* preview */');
      own.page.store.setItem('lancache_theme_dark', 'true');
      const row = deferred();
      globalThis.__preferencesRow = () => row.promise;
      await quietConsole(async () => {
        globalThis.window.dispatchEvent(new CustomEvent('preferences-reset', { detail: null }));
        await turns(2);
        if (pushedDuringRead) await push('selectedTheme', PICKED);
        row.resolve({ selectedTheme: null });
        await turns(8);
      });
      const expected = pushedDuringRead ? PICKED : 'dark-default';
      assert.deepEqual(own.seen(), [expected, null]);
      assert.equal(own.page.themeService.getPreviewTheme(), null);
      assert.equal(own.page.themeService.getOriginalThemeBeforePreview(), null);
      assert.equal(own.page.store.getItem(SELECTED_THEME), expected);
      assert.equal(own.page.store.getItem('lancache_theme_css'), null);
      assert.equal(own.page.store.getItem('lancache_theme_dark'), null);
      const again = await reopen(own.page.store, { row: { selectedTheme: null } });
      assert.equal(again.atFirstDrawing, null);
      assert.deepEqual(again.seen(), [expected, null]);
      again.manager.unmount();
      globalThis.window = ownWindow;
      await push('selectedTheme', CHOSEN);
      assert.deepEqual(own.seen(), [CHOSEN, null]);
      own.manager.unmount();
    }

    // A failed reset whose read fails too changed nothing.
    globalThis.window = new EventTarget();
    const own = await openWindow();
    own.page.answerFetch(FIRST_PREVIEW, 200);
    await own.preview(FIRST_PREVIEW);
    globalThis.__preferencesRow = async () => null;
    globalThis.window.dispatchEvent(
      new CustomEvent('preferences-reset', { detail: { quiet: true } })
    );
    await turns(6);
    assert.deepEqual(own.seen(), [FIRST_PREVIEW, FIRST_PREVIEW]);
    own.manager.unmount();
  });
});

test('a theme in use deleted in another window whose new choice is refused leaves the default here, not the preview', async () => {
  await inBrowser(async () => {
    const page = await themePage();
    page.store.setItem(SELECTED_THEME, DELETED);
    page.themeService.currentTheme = customTheme(DELETED);
    const manager = mountManager({
      page,
      themes: () => [customTheme(DELETED)],
      selectedTheme: DELETED,
      onSetPreference: async () => 'failed'
    });
    const own = await openWindow({ store: page.store, onScreen: null });
    own.page.themeService.currentTheme = customTheme(DELETED);
    own.page.answerFetch(FIRST_PREVIEW, 200);
    await own.preview(FIRST_PREVIEW);
    assert.deepEqual(own.seen(), [FIRST_PREVIEW, FIRST_PREVIEW]);
    globalThis.fetch = async () => reply(200, { success: true });
    try {
      manager.drawn();
      await turns(4);
      manager.card(DELETED).props.onDelete(DELETED, DELETED);
      const shownAtClear = [];
      const { clearPreviewTheme } = page.themeService;
      page.themeService.clearPreviewTheme = () => {
        shownAtClear.push(page.store.getItem(SELECTED_THEME));
        clearPreviewTheme.call(page.themeService);
      };
      await quietConsole(async () => {
        await manager
          .drawn()
          .find((el) => el.type?.name === 'ConfirmationModal' && el.props.opened)
          .props.onConfirm();
        globalThis.window.dispatchEvent(new Event('storage'));
        await turns(6);
      });
      assert.deepEqual(
        shownAtClear,
        ['dark-default'],
        'the default is stored before the preview ends'
      );
      assert.deepEqual(own.seen(), ['dark-default', null]);
    } finally {
      manager.unmount();
      own.manager.unmount();
    }
  });
});

// The built app in a real browser, which sends the `storage` events itself: run `npm run build`
// first and set PLAYWRIGHT_PATH.
const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');
const STOP_PREVIEW = `button[aria-label="${t('management.themes.actions.stopPreview')}"]`;
const THEMES_MENU = `button[aria-label="${t('management.actions.menuLabel')}"]`;
const THEME_FILES = {
  [FIRST_PREVIEW]: themeToml(FIRST_PREVIEW, 'Neon', { primaryColor: '#11aa22' }),
  [SECOND_PREVIEW]: themeToml(SECOND_PREVIEW, 'Ember', { primaryColor: '#aa2211' })
};

const primaryColor = (page) =>
  page.evaluate(() =>
    globalThis
      .getComputedStyle(globalThis.document.documentElement)
      .getPropertyValue('--theme-primary')
      .trim()
  );

/** Waits until `page` shows `color`, with or without the header's Stop preview. */
const shows = (page, color, previewing) =>
  waitFor(
    async () =>
      (await primaryColor(page)) === color &&
      (await page.locator(STOP_PREVIEW).count()) > 0 === previewing,
    `the page must show ${color} ${previewing ? 'with' : 'without'} the preview badge`
  );

const previewOn = async (page, name) => {
  await openThemeMenu(page, name);
  await page.getByText(t('management.themes.actions.preview'), { exact: true }).last().click();
};

test(
  'two pages of one browser: a preview stays on its page and ends when the other page stops or replaces it',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const v = await openThemePage(browser, THEME_FILES, CHOSEN);
      try {
        const chosen = await primaryColor(v.page);
        const { page: other } = await addPage(v.context, {
          route: v.state.route,
          tab: 'management',
          shown: THEMES_MENU
        });
        await shows(other, chosen, false);

        await previewOn(v.page, 'Neon');
        await shows(v.page, '#11aa22', true);
        await other.evaluate(settle);
        await shows(other, chosen, false);

        await previewOn(other, 'Ember');
        await shows(other, '#aa2211', true);
        await shows(v.page, chosen, false);

        await other.locator(STOP_PREVIEW).first().click();
        await shows(other, chosen, false);
        await shows(v.page, chosen, false);

        await previewOn(v.page, 'Neon');
        await shows(v.page, '#11aa22', true);
        await other.reload();
        await shows(other, '#11aa22', true);
        await other.locator(STOP_PREVIEW).first().click();
        await shows(other, chosen, false);
        await shows(v.page, chosen, false);
      } finally {
        await v.context.close();
      }
    });
  }
);

test(
  'a page loaded again during a preview has the badge before the theme file arrives, and deleting that theme keeps the choice',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const v = await openThemePage(browser, THEME_FILES, CHOSEN);
      try {
        const { page } = v;
        const chosen = await primaryColor(page);
        const choiceSaves = [];
        page.on('request', (request) => {
          if (request.method() !== 'GET' && request.url().includes('preferences')) {
            choiceSaves.push(request.url());
          }
        });
        await previewOn(page, 'Neon');
        await shows(page, '#11aa22', true);

        const file = deferred();
        await page.route(`**/api/themes/${FIRST_PREVIEW}`, async (route) => {
          if (route.request().method() === 'GET') await file.promise;
          return route.fallback();
        });
        await page.reload();
        await page.locator(STOP_PREVIEW).first().waitFor();
        file.resolve();
        await shows(page, '#11aa22', true);

        assert.ok(await showTab(page, 'management', showing(page, THEMES_MENU)));
        await page.getByText('Neon', { exact: true }).first().waitFor();
        await v.deleteTheme('Neon');
        await shows(page, chosen, false);
        assert.deepEqual([...v.state.files.keys()], [SECOND_PREVIEW]);
        assert.deepEqual(choiceSaves, [], 'deleting a previewed theme changed the stored choice');
        assert.equal(
          await page.evaluate((key) => globalThis.localStorage.getItem(key), SELECTED_THEME),
          CHOSEN
        );
      } finally {
        await v.context.close();
      }
    });
  }
);
