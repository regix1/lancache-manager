import { iso } from './live-refetch-harness.mjs';
import { checkLoadingHeights, VIEWS, widget } from './retry-card.mjs';

/**
 * Peak Usage Hours over a range that has fewer readings: the last hour, where no hour can be the
 * busiest, and days that ended before today, where there is no current hour. The waiting card draws
 * only what such a range will have, so it is as high as the loaded one on a phone. Needs a build
 * and `PLAYWRIGHT_PATH`.
 */

const HOUR_SEC = 3600;
const DAY_SEC = 24 * HOUR_SEC;
const WIDTHS = [390, 320];
/** The number of downloads the loaded card names, which no waiting card can know. */
const DOWNLOADS = 731;

const { tab, shown, url, route, works } = VIEWS['Service Analytics'];
const peakUsage = widget('widgets.peakUsageHours.title');
const minute = Math.floor(Date.now() / 60_000) * 60;

/** The card over the seconds from `periodStart` to `periodEnd`, chosen with what `stored` holds. */
const over = (stored, periodStart, periodEnd) => ({
  tab,
  shown,
  stored,
  url,
  route,
  answer: {
    json: {
      ...works.json,
      hourlyActivity: {
        hours: Array.from({ length: 24 }, (_, hour) => ({
          hour,
          downloads: hour === 5 ? DOWNLOADS : 0,
          avgDownloads: 1,
          bytesServed: 1024 ** 3,
          avgBytesServed: 1024 ** 3,
          cacheHitBytes: 0,
          cacheMissBytes: 1024 ** 3
        })),
        peakHour: 5,
        totalDownloads: DOWNLOADS,
        totalBytesServed: 24 * 1024 ** 3,
        daysInPeriod: Math.max(1, Math.ceil((periodEnd - periodStart) / DAY_SEC)),
        periodStart,
        periodEnd,
        period: 'filtered'
      }
    }
  },
  arrived: (page) => peakUsage(page).getByText(String(DOWNLOADS), { exact: true }),
  cards: { PeakUsageHours: peakUsage }
});

checkLoadingHeights(
  {
    'Peak Usage Hours over the last hour': over(
      { lancache_time_range: '1h' },
      minute - HOUR_SEC,
      minute
    ),
    'Peak Usage Hours over days that ended before today': over(
      {
        lancache_time_range: 'custom',
        lancache_custom_start_date: iso(-10 * DAY_SEC),
        lancache_custom_end_date: iso(-5 * DAY_SEC)
      },
      minute - 10 * DAY_SEC,
      minute - 5 * DAY_SEC
    )
  },
  WIDTHS
);
