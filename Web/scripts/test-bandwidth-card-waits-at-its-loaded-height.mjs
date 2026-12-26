import { eventRow } from './live-refetch-harness.mjs';
import { checkLoadingHeights, VIEWS, widget } from './retry-card.mjs';

/**
 * The Bandwidth card on the Dashboard of the built app, on both of its tabs, while the numbers of its
 * chart are still out: the card is as high as with the chart drawn, so the cards below it do not
 * jump down when the answer comes. Needs a build and `PLAYWRIGHT_PATH`.
 */

const GB = 1024 ** 3;
const HOUR = 3600;
const WIDTHS = [1440, 1024, 768, 390, 320];
// The one text that stands on this card alone, whichever tab is picked.
const card = widget('widgets.eventCompare.title');

const hours = Array.from({ length: 24 }, (_, hour) => hour);
const newest = Math.floor(Date.now() / 1000 / HOUR) * HOUR;
const series = (bytesInHour) => ({ data: hours.map(bytesInHour), trend: 'up' });
const analytics = VIEWS['Service Analytics'];
const compare = VIEWS['Event Compare'];

const parties = [
  eventRow(1, 'Harbor LAN', '2026-12-01T10:00:00Z', '2026-12-02T10:00:00Z'),
  eventRow(2, 'Winter LAN', '2026-12-08T10:00:00Z', '2026-12-09T10:00:00Z')
];

checkLoadingHeights(
  {
    'the Bandwidth tab': {
      ...analytics,
      stored: { lancache_time_range: '24h' },
      answer: {
        json: {
          ...analytics.works.json,
          sparklines: {
            bandwidthSaved: series((hour) => (hour + 1) * GB),
            cacheHitRatio: series(() => 50),
            totalServed: series((hour) => (hour + 1) * 2 * GB),
            addedToCache: series((hour) => (hour + 1) * GB),
            period: '24h',
            bucketMinutes: 60,
            bucketStarts: hours.map((hour) => newest - (23 - hour) * HOUR)
          }
        }
      },
      arrived: (page) => card(page).locator('canvas'),
      cards: { BandwidthTrend: card }
    },
    'the Compare Events tab': {
      ...compare,
      stored: { lancache_time_range: '7d' },
      route: { ...compare.route, '/api/events': parties },
      answer: {
        json: {
          bucketMinutes: 60,
          elapsedMinutes: hours.map((hour) => hour * 60),
          series: parties.map(({ id, name, startTimeUtc, endTimeUtc }) => ({
            eventId: id,
            name,
            colorIndex: id,
            startTimeUtc,
            endTimeUtc,
            isActive: false,
            served: hours.map((hour) => hour * id * 3 * GB),
            saved: hours.map((hour) => hour * id * 2 * GB),
            missed: hours.map((hour) => hour * id * GB),
            totalServedBytes: 72 * id * GB,
            totalSavedBytes: 48 * id * GB,
            totalMissedBytes: 24 * id * GB,
            hitRate: 0.67,
            downloads: 40 * id,
            clients: 12
          }))
        }
      },
      arrived: (page) => card(page).locator('canvas'),
      cards: { EventCompareChart: card }
    }
  },
  WIDTHS
);
