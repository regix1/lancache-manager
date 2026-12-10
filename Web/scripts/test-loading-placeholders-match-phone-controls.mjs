import assert from 'node:assert/strict';
import test from 'node:test';
import { makeStub } from './count-dialog-harness.mjs';
import { downloadsRoute } from './live-refetch-harness.mjs';
import { answers, openStorage, openTab, openUsers, pickRow } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// A loading placeholder stands in for a control at the control's own height, so nothing moves
// when the control arrives. Below 640 px the app's controls grow to 44 px for touch
// (`forms.css`, `dropdowns.css`), so each placeholder must grow with them. Each member opens the
// built app (run `npm run build` first) at 390 px twice: once with its read never answered, so the
// placeholder stays, and once answered, and compares what the person sees grow or not.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');
const PHONE = 390;

/** `answer`, except that a request for one of `paths` is never answered. */
const unanswered = (paths, answer) => (route) =>
  paths.includes(new URL(route.request().url()).pathname) ? undefined : answer(route);

/** Waits for `selector` and lets the page settle, then reads `measure` in the page. */
const measured = async (page, selector, measure) => {
  await page.locator(selector).first().waitFor();
  await page.evaluate(settle);
  return page.evaluate(measure, selector);
};

const heightOf = (selector) =>
  globalThis.document.querySelector(selector).getBoundingClientRect().height;

const storageStub = {
  ...makeStub(),
  '/api/system/cache-slice-size': { sliceSizeBytes: 1048576 },
  '/api/system/cache-removal-mode': { mode: 'thorough' }
};
const metricsStub = {
  ...answers(),
  '/api/metrics/security': {
    requiresAuthentication: true,
    source: 'ui',
    canToggle: true,
    envVarValue: false
  }
};

/** Each placeholder site: the read it waits for, and the height it shows held and answered. */
const MEMBERS = [
  {
    name: 'Management > Storage, Cache Settings card (CacheSettings.tsx)',
    height: async (browser, held) => {
      const answer = server(storageStub);
      const reads = ['/api/system/cache-slice-size', '/api/system/cache-removal-mode'];
      const { context, page } = await openStorage(browser, {
        width: PHONE,
        route: held ? unanswered(reads, answer) : answer,
        shown: '.management-nav-container'
      });
      try {
        const card = page
          .locator('.group.themed-border-radius', {
            has: page.getByText(t('management.cacheSliceSize.cardTitle'), { exact: true })
          })
          .first();
        // Held, the two placeholders stay; answered, the slice-size dropdown replaces its own.
        await (
          held ? card : page.getByLabel(t('management.cacheSliceSize.label')).first()
        ).waitFor();
        await page.evaluate(settle);
        return await card.evaluate((element) => element.getBoundingClientRect().height);
      } finally {
        await context.close();
      }
    }
  },
  {
    name: 'Users > Sign-in pane, Metrics access row (MetricsAccessRow.tsx)',
    height: async (browser, held) => {
      const answer = server(metricsStub);
      const { context, page } = await openUsers(browser, {
        width: PHONE,
        language: 'en',
        route: held ? unanswered(['/api/metrics/security'], answer) : answer
      });
      try {
        await pickRow(page, t, t('user.panes.list.signIn'));
        return await measured(page, '.split-view-detail .metrics-toggle-row', heightOf);
      } finally {
        await context.close();
      }
    }
  },
  {
    name: 'Downloads page, toolbar controls (DownloadsTab.tsx)',
    height: async (browser, held) => {
      const answer = downloadsRoute();
      const bar = 'main [aria-busy="true"] .skeleton-shimmer';
      const search = '.downloads-search-row input';
      const { context, page } = await openTab(browser, {
        width: PHONE,
        language: 'en',
        route: held ? unanswered(['/api/downloads/retro'], answer) : answer,
        tab: 'downloads',
        shown: held ? bar : search
      });
      try {
        return await measured(page, held ? bar : search, heightOf);
      } finally {
        await context.close();
      }
    }
  }
];

test(
  'a loading placeholder is as tall as the control it stands in for at phone width',
  runsIfPlaywright,
  async () => {
    assert.ok(MEMBERS.length > 0, 'no placeholder site to check');
    const moved = [];
    await withBrowser(async (browser) => {
      for (const member of MEMBERS) {
        const loading = Math.round(await member.height(browser, true));
        const loaded = Math.round(await member.height(browser, false));
        if (loading !== loaded) {
          moved.push(`${member.name}: ${loading} px while loading, ${loaded} px loaded`);
        }
      }
    });
    assert.deepEqual(moved, [], `at ${PHONE} px:\n${moved.join('\n')}`);
  }
);
