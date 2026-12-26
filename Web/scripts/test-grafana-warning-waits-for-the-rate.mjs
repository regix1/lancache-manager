import assert from 'node:assert/strict';
import { grafanaAnswers } from './live-refetch-harness.mjs';
import { heldRoute, under } from './loading-pieces-harness.mjs';
import { answers, expandAll, managementCard, openTab, pickOption } from './tab-page.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';

/**
 * The Grafana card warns when Prometheus reads more often than the app updates the metrics. The
 * app's own rate is a saved setting, so the card gives no warning before it has read it. Needs a
 * build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');

browserTest('the Grafana card warns only against a refresh rate it has read', async (browser) => {
  const serve = server({
    ...answers(),
    ...grafanaAnswers(),
    '/api/metrics/interval': { interval: 30 }
  });
  const held = heldRoute(serve, { hold: under('/api/metrics/') });
  const { context, page } = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'integrations' },
    tab: 'management',
    shown: '.management-nav-container',
    route: held.route
  });
  try {
    await expandAll(page);
    const card = managementCard(page, 'management.grafana.title');
    const label = (seconds) => t('management.grafana.scrapeInterval.label', { seconds });
    const warning = card.getByText(t('management.grafana.staleDataWarning'), { exact: true });
    // The scrape interval is the reader's own example, so its field works before the read.
    const field = card.locator('.ed-trigger', { hasText: label(15) }).last();
    await pickOption(page, field, label(10));
    assert.equal(await warning.count(), 0, 'the card warns against a rate it has not read');
    await held.release(serve);
    await warning.waitFor();
    await page.evaluate(settle);
    assert.equal(await card.locator('.skeleton-shimmer').count(), 0, 'a setting still loads');
  } finally {
    await context.close();
  }
});
