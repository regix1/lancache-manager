import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD as RECENT_CARD } from './downloads-demo.mjs';
import { BODY, CARD as CHART_CARD, openDashboard } from './service-analytics-page.mjs';
import { resize, showCardTab, showing } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

const DESKTOP_WIDTHS = [1180, 1440];
const TOLERANCE_PX = 2;

const measureAnalyticsRow = ({ recentCard, chartCard, bodySelector }) => {
  const document = globalThis.document;
  const row = document.querySelector('.dashboard-analytics-row');
  const chart = document.querySelector(chartCard);
  const body = document.querySelector(bodySelector);
  const footer = chart?.querySelector('.dash-range-footer');
  const rowRect = row.getBoundingClientRect();
  const chartRect = chart.getBoundingClientRect();
  const bodyRect = body.getBoundingClientRect();
  const footerRect = footer.getBoundingClientRect();
  const chartStyle = globalThis.getComputedStyle(chart);
  const chartContentBottom =
    chartRect.bottom -
    parseFloat(chartStyle.paddingBottom) -
    parseFloat(chartStyle.borderBottomWidth);

  const belowTops = [...document.querySelectorAll('main *')]
    .filter((element) => !row.contains(element) && !element.contains(row))
    .map((element) => element.getBoundingClientRect())
    .filter((rect) => rect.height > 0 && rect.top >= rowRect.bottom - 1)
    .map((rect) => rect.top);

  const recent = document.querySelector(recentCard);
  const recentRect = recent.getBoundingClientRect();
  const recentFooter = recent?.querySelector('.dash-range-footer');
  const recentFooterRect = recentFooter.getBoundingClientRect();

  return {
    rowHeight: rowRect.height,
    chartHeight: chartRect.height,
    recentHeight: recentRect.height,
    bodyBottom: bodyRect.bottom,
    footerTop: footerRect.top,
    footerBottom: footerRect.bottom,
    recentFooterBottom: recentFooterRect.bottom,
    chartContentBottom,
    recentRows: document.querySelectorAll(`${recentCard} .rdl-row`).length,
    nextBelowTop: Math.min(...belowTops)
  };
};

test(
  'Service Analytics fills the desktop row without a blank band and keeps row height steady between Recent and Active',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const { context, page } = await openDashboard(browser);
      try {
        assert.ok(
          await showing(page, `${RECENT_CARD} .rdl-row`)(),
          'Dashboard Recent Downloads did not render any rows'
        );

        for (const width of DESKTOP_WIDTHS) {
          await resize(page, width);
          await showCardTab(page, RECENT_CARD, 'dashboard.downloadsPanel.recent');
          await page.evaluate(settle);
          const recent = await page.evaluate(measureAnalyticsRow, {
            recentCard: RECENT_CARD,
            chartCard: CHART_CARD,
            bodySelector: BODY
          });

          assert.ok(
            recent.recentRows >= 6,
            `${width}px: expected at least 6 Recent rows to fill the row cap, got ${recent.recentRows}`
          );

          await showCardTab(page, RECENT_CARD, 'dashboard.downloadsPanel.active');
          await page.evaluate(settle);
          const active = await page.evaluate(measureAnalyticsRow, {
            recentCard: RECENT_CARD,
            chartCard: CHART_CARD,
            bodySelector: BODY
          });

          assert.ok(
            Math.abs(recent.rowHeight - active.rowHeight) <= TOLERANCE_PX,
            `${width}px: analytics row height changed between Recent (${recent.rowHeight.toFixed(1)}px) and Active (${active.rowHeight.toFixed(1)}px)`
          );
          assert.ok(
            Math.abs(recent.nextBelowTop - active.nextBelowTop) <= TOLERANCE_PX,
            `${width}px: content below analytics row shifted from ${recent.nextBelowTop.toFixed(1)}px on Recent to ${active.nextBelowTop.toFixed(1)}px on Active`
          );

          for (const [tabName, state] of [
            ['Recent', recent],
            ['Active', active]
          ]) {
            assert.ok(
              Math.abs(state.chartHeight - state.recentHeight) <= TOLERANCE_PX,
              `${width}px (${tabName}): card frames differ (${state.chartHeight.toFixed(1)}px vs ${state.recentHeight.toFixed(1)}px)`
            );
            assert.ok(
              Math.abs(state.footerBottom - state.recentFooterBottom) <= TOLERANCE_PX,
              `${width}px (${tabName}): card footers misaligned (${state.footerBottom.toFixed(1)}px vs ${state.recentFooterBottom.toFixed(1)}px)`
            );
            assert.ok(
              state.bodyBottom <= state.footerTop + TOLERANCE_PX,
              `${width}px (${tabName}): Service Analytics body overlaps its footer`
            );
            const gapUnderFooter = state.chartContentBottom - state.footerBottom;
            assert.ok(
              gapUnderFooter <= TOLERANCE_PX,
              `${width}px (${tabName}): Service Analytics footer leaves ${gapUnderFooter.toFixed(1)}px blank below it`
            );
          }
        }
      } finally {
        await context.close();
      }
    });
  }
);
