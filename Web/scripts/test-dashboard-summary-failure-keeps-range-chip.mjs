import assert from 'node:assert/strict';
import test from 'node:test';
import { dashboardAnswers } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { builtAppOrigin, server, settle, translator, withBrowser } from './transpile-module.mjs';

// When only the dashboard summary section fails, the four summary stat cards hide their range
// chip while the six sibling panels keep theirs visible. When the whole batch fails, all ten
// chips are hidden while keeping their layout room.

const t = translator('en');
const RANGE_LABEL = t('common.timeFilter.options.7d.rightLabel');
const SUMMARY_CARD_KEYS = ['bandwidthSaved', 'addedToCache', 'totalServed', 'cacheHitRatio'];
const EXPECTED_PANEL_COUNT = 6;

const readChipStates = (page, cardKeys) =>
  page.evaluate(
    ({ keys }) => {
      const readBox = (el) => {
        if (!el) return null;
        const style = globalThis.getComputedStyle(el);
        const rect = el.getBoundingClientRect();
        return {
          text: el.textContent?.trim() ?? '',
          visibility: style.visibility,
          height: rect.height
        };
      };

      const cards = keys.map((key) => {
        const badge = globalThis.document.querySelector(
          `[data-card-key="${key}"] .stat-card-footer > :last-child`
        );
        return { key, chip: readBox(badge) };
      });

      const footers = [...globalThis.document.querySelectorAll('.dash-range-footer')].map(
        (footer, index) => ({
          index,
          chip: readBox(footer.lastElementChild)
        })
      );

      return { cards, footers };
    },
    { keys: cardKeys }
  );

test(
  'summary-only dashboard failure hides the range chip on summary cards only; full failure hides all',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      // Case 1: Only the summary (dashboard) section is null
      {
        const base = dashboardAnswers();
        const summaryFailedRoute = server({
          ...base,
          '/api/dashboard/batch': {
            ...base['/api/dashboard/batch'],
            dashboard: null
          }
        });
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { lancache_time_range: '7d' },
          route: summaryFailedRoute,
          tab: 'dashboard',
          shown: '.dash-range-footer'
        });
        try {
          await page.evaluate(settle);
          const state = await readChipStates(page, SUMMARY_CARD_KEYS);

          for (const { key, chip } of state.cards) {
            assert.ok(chip, `expected chip element on ${key}`);
            assert.equal(chip.text, RANGE_LABEL, `${key} chip text`);
            assert.equal(chip.visibility, 'hidden', `${key} chip should be hidden`);
            assert.ok(chip.height > 0, `${key} chip should keep its height`);
          }

          assert.equal(
            state.footers.length,
            EXPECTED_PANEL_COUNT,
            `expected ${EXPECTED_PANEL_COUNT} panel footers`
          );
          for (const { index, chip } of state.footers) {
            assert.ok(chip, `expected chip element in panel footer ${index}`);
            assert.equal(chip.text, RANGE_LABEL, `panel footer ${index} chip text`);
            assert.equal(
              chip.visibility,
              'visible',
              `panel footer ${index} chip should remain visible when only summary failed`
            );
            assert.ok(chip.height > 0, `panel footer ${index} chip should keep its height`);
          }
        } finally {
          await context.close();
        }
      }

      // Case 2: Whole batch fails (HTTP 500)
      {
        const answer = server(dashboardAnswers());
        const failedBatchRoute = async (request) => {
          if (request.request().url().startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
            await request.fulfill({ status: 500, json: { error: 'boom' } });
            return;
          }
          await answer(request);
        };
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { lancache_time_range: '7d' },
          route: failedBatchRoute,
          tab: 'dashboard',
          shown: '.dash-range-footer'
        });
        try {
          await page.evaluate(settle);
          const state = await readChipStates(page, SUMMARY_CARD_KEYS);

          for (const { key, chip } of state.cards) {
            assert.ok(chip, `expected chip element on ${key} during full failure`);
            assert.equal(chip.visibility, 'hidden', `${key} chip should be hidden on full failure`);
            assert.ok(chip.height > 0, `${key} chip should keep its height on full failure`);
          }

          assert.equal(
            state.footers.length,
            EXPECTED_PANEL_COUNT,
            `expected ${EXPECTED_PANEL_COUNT} panel footers during full failure`
          );
          for (const { index, chip } of state.footers) {
            assert.ok(chip, `expected chip element in panel footer ${index} during full failure`);
            assert.equal(
              chip.visibility,
              'hidden',
              `panel footer ${index} chip should be hidden on full failure`
            );
            assert.ok(
              chip.height > 0,
              `panel footer ${index} chip should keep its height on full failure`
            );
          }
        } finally {
          await context.close();
        }
      }
    })
);
