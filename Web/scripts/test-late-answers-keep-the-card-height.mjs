import assert from 'node:assert/strict';
import { makeStub } from './count-dialog-harness.mjs';
import { SLACK_PX } from './live-refetch-harness.mjs';
import { heldRoute, under } from './loading-pieces-harness.mjs';
import { checkLoadingHeights, VIEWS, widget } from './retry-card.mjs';
import { managementCard, openTab, savedScan } from './tab-page.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';

/**
 * Cards of the built app whose height does not depend on what a person has, while an answer they
 * wait for is still out: the card is as high as after the answer, so nothing below it jumps. Needs
 * a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const GB = 1024 ** 3;
const WIDTHS = [1440, 1024, 768, 390, 320];
const PREFERENCES = '/api/user-preferences';

const { tab, shown, url, route, works } = VIEWS['Service Analytics'];
const peakUsage = widget('widgets.peakUsageHours.title');
const hours = Array.from({ length: 24 }, (_, hour) => ({
  hour,
  downloads: hour * 3,
  avgDownloads: hour,
  bytesServed: hour * GB,
  avgBytesServed: (hour * GB) / 7,
  cacheHitBytes: hour * GB * 0.6,
  cacheMissBytes: hour * GB * 0.4
}));

/** Peak Usage Hours over seven days; its rows of hours are labeled in another way on each clock. */
const peakUsageOn = (use24HourFormat) => ({
  tab,
  shown,
  stored: { lancache_time_range: '7d' },
  url,
  route: { ...route, [PREFERENCES]: { ...route[PREFERENCES], use24HourFormat } },
  answer: {
    json: {
      ...works.json,
      hourlyActivity: {
        hours,
        peakHour: 23,
        totalDownloads: hours.reduce((sum, { downloads }) => sum + downloads, 0),
        totalBytesServed: hours.reduce((sum, { bytesServed }) => sum + bytesServed, 0),
        daysInPeriod: 7,
        period: '7d'
      }
    }
  },
  arrived: (page) =>
    peakUsage(page).getByText(t('widgets.peakUsageHours.mostActive'), { exact: true }),
  cards: { PeakUsageHours: peakUsage }
});

checkLoadingHeights(
  {
    'Peak Usage Hours on a 24-hour clock': peakUsageOn(true),
    'Peak Usage Hours on a 12-hour clock': peakUsageOn(false)
  },
  WIDTHS
);

browserTest(
  'the Disk Cache card keeps its height when the check for rsync answers',
  async (browser) => {
    const wrong = [];
    const RSYNC = '/api/system/rsync/available';
    const serve = server({
      ...makeStub(),
      '/api/cache/size': savedScan,
      [RSYNC]: { available: true }
    });
    for (const width of WIDTHS) {
      const held = heldRoute(serve, { hold: under(RSYNC) });
      const { context, page } = await openTab(browser, {
        width,
        language: 'en',
        stored: {
          'management-active-section': 'storage',
          'management-disk-cache-expanded': 'true'
        },
        tab: 'management',
        shown: '.management-nav-container',
        route: held.route
      });
      try {
        const card = managementCard(page, 'management.cache.title');
        const methods = (name) =>
          card
            .getByRole('button', { name: t(`management.cache.deleteModes.${name}`), exact: true })
            .waitFor();
        const height = async () => {
          await page.evaluate(settle);
          return (await card.boundingBox()).height;
        };
        // The card's other reads are in, so the check for rsync is all that is left.
        await methods('preserve');
        await card.getByText(String(savedScan.totalFiles), { exact: true }).first().waitFor();
        const waiting = await height();
        await held.release(serve);
        await methods('rsync');
        const answered = await height();
        if (Math.abs(answered - waiting) > SLACK_PX)
          wrong.push(`${width} px: ${waiting} px while the check is out, ${answered} px after it`);
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(wrong, [], wrong.join('\n'));
  }
);
