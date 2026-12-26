import assert from 'node:assert/strict';
import { checkContrast, MIN_CONTRAST, readContrasts } from './contrast.mjs';
import { makeStub } from './count-dialog-harness.mjs';
import {
  buildBatch,
  openActiveDownloads,
  snapshot,
  themeAnswers
} from './live-refetch-harness.mjs';
import { LIVE, memoryStats } from './loading-pieces-harness.mjs';
import { answers, expandAll, openTab, savedScan } from './tab-page.mjs';
import { browserTest, builtAppOrigin, server, translator } from './transpile-module.mjs';

/**
 * Less important texts of the built app that a person still has to read: explanations, hints, a
 * folder path and a small button. Each stands out from its ground by 4.5 to 1 or more in all three
 * built-in themes. And a removed game says so on the Dashboard's short list. Needs a build and
 * `PLAYWRIGHT_PATH`.
 */

const t = translator('en');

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
    stub: {
      '/api/system/config': makeStub()['/api/system/config'],
      '/api/cache/size': savedScan
    },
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

for (const [place, { target, stub, open, texts }] of Object.entries(PLACES))
  browserTest(`the smaller texts of ${place} read in every theme`, (browser) =>
    checkContrast(browser, {
      target: (theme) => ({ ...target, route: server({ ...themeAnswers(theme), ...stub }) }),
      open,
      scope: (page) => page.locator(texts),
      texts: [],
      themes: ['dark-default', 'light-default', 'graphite'],
      widths: [1440]
    })
  );

browserTest('the Refresh button of the active downloads reads', async (browser) => {
  const { context, page } = await openActiveDownloads(browser, {
    width: 1440,
    language: 'en',
    speeds: snapshot({}),
    events: []
  });
  try {
    const button = page.locator('.active-downloads-view .refresh-btn');
    const read = await readContrasts(page, button, { boxless: true });
    assert.deepEqual(
      read.filter(({ ratio }) => ratio < MIN_CONTRAST),
      []
    );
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
