import assert from 'node:assert/strict';
import { MIN_CONTRAST, strongestPixel } from './contrast.mjs';
import { makeStub } from './count-dialog-harness.mjs';
import {
  buildBatch,
  openActiveDownloads,
  snapshot,
  themeAnswers
} from './live-refetch-harness.mjs';
import { LIVE, memoryStats } from './loading-pieces-harness.mjs';
import { answers, expandAll, openTab, savedScan } from './tab-page.mjs';
import { browserTest, builtAppOrigin, server, settle, translator } from './transpile-module.mjs';

/**
 * Less important texts of the built app that a person still has to read: explanations, hints, a
 * folder path and a small button. Each stands out from its ground by 4.5 to 1 or more in all three
 * built-in themes. And a removed game says so on the Dashboard's short list. Needs a build and
 * `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const THEMES = ['dark-default', 'light-default', 'graphite'];
/** Screen pixels for each CSS pixel, so that a letter's stroke is wide enough to show its color. */
const SCALE = 3;
/** The band around a text that shows only the ground the text stands on. */
const RING_PX = 1;

const management = (section, stored = {}) => ({
  stored: { 'management-active-section': section, ...stored },
  tab: 'management',
  shown: '.management-nav-container'
});

/** Each place: how it is opened in `theme`, what brings its texts on the screen, and the texts. */
const PLACES = {
  'the GitHub menu': {
    target: { stored: LIVE, tab: 'dashboard', shown: '.rdl-row' },
    stub: { '/api/dashboard/batch': buildBatch() },
    open: (page) =>
      page
        .getByRole('button', { name: t('nav.githubProjects.ariaLabel'), exact: true })
        .filter({ visible: true })
        .first()
        .click(),
    texts: '.github-section-hint, .github-section-label.dependency'
  },
  'the memory page': {
    target: { stored: LIVE, tab: 'dashboard', shown: 'body' },
    stub: { '/api/memory': memoryStats },
    open: (page) => page.goto(`${builtAppOrigin}/memory`),
    texts: '.text-xs.mt-1.text-themed-muted'
  },
  'the database tables': {
    target: management('data'),
    stub: {},
    open: (page) => expandAll(page),
    texts: '.db-table-destinations-label'
  },
  'the path of a closed data source': {
    target: management('storage', { 'management-disk-cache-expanded': 'true' }),
    stub: { ...makeStub(), '/api/cache/size': savedScan },
    texts: 'main code.truncate'
  },
  'the sign-in state in Management settings': {
    target: management('settings'),
    stub: {},
    open: (page) => expandAll(page),
    texts: '.alert p.text-xs.mt-1'
  },
  'the same card while sign-in is switched off': {
    target: management('settings'),
    stub: {
      '/api/auth/status': { ...answers()['/api/auth/status'], authenticationEnabled: false }
    },
    open: (page) => expandAll(page),
    texts: '.alert p.text-xs.mt-1'
  }
};

/** The box of the words of `element`, without the padding around them. */
const wordsOf = (element) => {
  element.scrollIntoView({ block: 'center' });
  const range = globalThis.document.createRange();
  range.selectNodeContents(element);
  const { x, y, width, height } = range.getBoundingClientRect();
  const own = element.getBoundingClientRect();
  return { x, y, width: Math.min(width, own.right - x), height };
};

/** Every text of `texts` on the page that stands out by less than 4.5 to 1, as sentences. */
const weakTexts = async (page, texts, at) => {
  const shown = page.locator(texts).filter({ visible: true });
  await shown.first().waitFor();
  await page.mouse.move(0, 0);
  await page.evaluate(settle);
  const weak = [];
  for (const text of await shown.all()) {
    const { ratio } = await strongestPixel(page, await text.evaluate(wordsOf), RING_PX);
    if (ratio < MIN_CONTRAST)
      weak.push(`${at}: "${await text.innerText()}" reads at ${ratio} to 1`);
  }
  return weak;
};

for (const [place, { target, stub, open, texts }] of Object.entries(PLACES))
  browserTest(`the smaller texts of ${place} read in every theme`, async (browser) => {
    const weak = [];
    for (const theme of THEMES) {
      const { context, page } = await openTab(browser, {
        width: 1440,
        deviceScaleFactor: SCALE,
        language: 'en',
        ...target,
        stored: { lancache_selected_theme: theme, ...target.stored },
        route: server({ ...themeAnswers(theme), ...stub })
      });
      try {
        await open?.(page);
        weak.push(...(await weakTexts(page, texts, theme)));
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(weak, [], weak.join('\n'));
  });

browserTest('the Refresh button of the active downloads reads', async (browser) => {
  const { context, page } = await openActiveDownloads(browser, {
    width: 1440,
    language: 'en',
    speeds: snapshot({}),
    events: []
  });
  try {
    const weak = await weakTexts(page, '.active-downloads-view .refresh-btn', 'dark-default');
    assert.deepEqual(weak, [], weak.join('\n'));
  } finally {
    await context.close();
  }
});

browserTest(
  "a removed game says so in both forms of the Dashboard's Downloads card",
  async (browser) => {
    const batch = buildBatch();
    batch.recentDownloads.groups[0].isEvicted = true;
    const { name } = batch.recentDownloads.groups[0];
    for (const detailed of ['false', 'true']) {
      const { context, page } = await openTab(browser, {
        width: 390,
        language: 'en',
        stored: { ...LIVE, lancache_dashboard_recent_detailed: detailed },
        route: server({
          ...themeAnswers('dark-default', {
            '/api/state/get-evicted-data-mode': { mode: 'show' }
          }),
          '/api/dashboard/batch': batch
        }),
        tab: 'dashboard',
        shown: '.rdl-row'
      });
      try {
        const row = page.locator('.rdl-row', { hasText: name });
        const marks = await row.getByText(t('common.evicted'), { exact: true }).count();
        assert.equal(marks, 1, `with detailed stats ${detailed}, the row of ${name}`);
      } finally {
        await context.close();
      }
    }
  }
);
