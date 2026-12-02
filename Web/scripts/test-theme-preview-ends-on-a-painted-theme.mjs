import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import { ownPane } from './session-preferences-pane.mjs';
import {
  bannerStop,
  customTheme,
  EDITORS,
  mountThemeManager,
  openEditorOnDraft,
  PREVIEW_THEME_ID,
  SELECTED_THEME,
  themePage,
  withBrowserGlobals
} from './theme-page.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Ending a theme preview or a theme editor leaves the page on a theme it paints and stores, with the
 * header's Stop preview banner shown only while a preview is on screen. Management > Themes: a
 * second Preview clicked while the first preview runs, with the header's Stop preview clicked while
 * the second theme still downloads, in every order. And every place that puts back or paints a
 * theme by id, when that theme was deleted in another window: Stop preview, closing the Edit and
 * Create theme dialogs, Preview on the theme card, and picking a theme on your own session.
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
