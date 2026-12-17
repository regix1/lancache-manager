import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import {
  bannerStop,
  customTheme,
  EDITORS,
  mountThemeManager,
  openEditorOnDraft,
  SELECTED_THEME,
  themePage,
  withBrowserGlobals
} from './theme-page.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * A theme put back after a preview must not paint over a newer theme choice that landed while it
 * was out. Management > Themes: Apply on one theme while its save is still out, then Preview on a
 * custom theme, then Stop preview, from the theme card or the header banner. The theme editors:
 * close after a draft preview while the theme that was on screen is fetched again, and another
 * window's theme choice lands beside that fetch failing. Every order of the steps ends on the
 * newer choice.
 */

const CHOSEN = 'light-default';

const STOP_PATHS = [
  {
    label: 'the theme card',
    stop: async (page, manager, previewId) => manager.card(previewId).props.onPreview(previewId)
  },
  {
    label: 'the header banner',
    stop: async (page) => {
      const banner = bannerStop(page);
      try {
        await banner.stop();
      } finally {
        banner.unmount();
      }
    }
  }
];

test('Stop preview after a Preview clicked while an Apply was in flight ends on the applied theme, in every order', async () => {
  const PREVIEWED = 'custom-neon';
  const broken = [];
  await withBrowserGlobals(async () => {
    for (const path of STOP_PATHS) {
      const steps = [
        { name: 'the Apply save answers', run: (ctx) => ctx.manager.saves[0].resolve('saved') },
        {
          name: 'the previewed theme loads',
          run: (ctx) => ctx.page.answerFetch(PREVIEWED, 200)
        }
      ];
      for (const order of ordersOf(steps)) {
        globalThis.window = new EventTarget();
        const page = await themePage();
        page.themeService.loadThemes = async () => ({
          themes: [...page.themeService.getBuiltInThemes(), customTheme(PREVIEWED)],
          loadError: null
        });
        const manager = mountThemeManager(page);
        const ctx = { page, manager };
        try {
          manager.slider();
          await turns(4);
          const applying = manager.slider().props.onCommit(CHOSEN);
          await turns(2);
          const previewing = manager.card(PREVIEWED).props.onPreview(PREVIEWED);
          await turns(2);
          for (const step of order) {
            step.run(ctx);
            await turns(4);
          }
          await quietConsole(() => Promise.all([applying, previewing]));
          const preview = page.themeService.getPreviewTheme();
          if (preview) await quietConsole(() => path.stop(page, manager, preview));
          await turns(4);
          const shown = page.painted.at(-1);
          const stored = page.store.getItem(SELECTED_THEME);
          if (shown !== CHOSEN || stored !== CHOSEN) {
            broken.push(
              `stop from ${path.label}, ${order.map((step) => step.name).join(' then ')}: the page shows ${shown} and the browser stores ${stored} while the applied theme is ${CHOSEN}`
            );
          }
        } finally {
          manager.unmount();
        }
      }
    }
  });
  assert.deepEqual(broken, [], broken.join('\n'));
});

/** Another window's theme choice reaching this one (`theme.service.ts:122-123`). */
const otherWindowChooses = () =>
  globalThis.window.dispatchEvent(
    new CustomEvent('preference-changed', { detail: { key: 'selectedTheme', value: CHOSEN } })
  );

test('closing a theme editor whose restore fails beside a newer theme choice ends on the newer choice, in every order', async () => {
  const broken = [];
  await withBrowserGlobals(async () => {
    for (const editor of EDITORS) {
      const steps = [
        { name: "another window's theme choice lands", run: otherWindowChooses },
        {
          name: 'the restore fetch fails',
          run: (page) => page.answerFetch('custom-saved', 503)
        }
      ];
      for (const order of ordersOf(steps)) {
        const { page, close, unmount } = await openEditorOnDraft(editor);
        try {
          await close();
          for (const step of order) {
            await quietConsole(async () => {
              step.run(page);
              await turns(4);
            });
          }
          const shown = page.painted.at(-1);
          if (shown !== CHOSEN) {
            broken.push(
              `${editor.label} closed, ${order.map((step) => step.name).join(' then ')}: the page shows ${shown} while the chosen theme is ${CHOSEN}`
            );
          }
        } finally {
          unmount();
        }
      }
    }
  });
  assert.deepEqual(broken, [], broken.join('\n'));
});

test('a theme chosen in another window while a theme editor is still open stays on screen when the editor closes', async () => {
  const broken = [];
  await withBrowserGlobals(async () => {
    for (const editor of EDITORS) {
      for (const restoreStatus of [200, 503]) {
        const { page, close, unmount } = await openEditorOnDraft(editor);
        try {
          await quietConsole(async () => {
            otherWindowChooses();
            await turns(4);
          });
          assert.equal(page.painted.at(-1), CHOSEN, "the other window's choice must be painted");
          await close();
          await quietConsole(async () => {
            page.answerFetch('custom-saved', restoreStatus);
            await turns(4);
          });
          const shown = page.painted.at(-1);
          if (shown !== CHOSEN) {
            broken.push(
              `${editor.label} closed after another window chose ${CHOSEN}, restore answered ${restoreStatus}: the page shows ${shown}`
            );
          }
        } finally {
          unmount();
        }
      }
    }
  });
  assert.deepEqual(broken, [], broken.join('\n'));
});
