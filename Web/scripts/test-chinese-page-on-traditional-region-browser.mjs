import assert from 'node:assert/strict';
import test from 'node:test';
import { onBrowser } from './transpile-module.mjs';

/**
 * The app's Chinese text is Simplified. A Chinese page on a browser set to the Chinese of Hong Kong,
 * Macau or Taiwan, whose own forms write Traditional characters ("9 小時後"), still writes the time
 * until a run in Simplified characters, so one page never mixes the two scripts.
 *
 * The shipped schedule preview runs on a stand-in browser: Intl falls back to the browser's locale
 * when handed none, as it does in the page.
 */

const MOMENT = new Date('2026-11-22T15:04:00Z');
const TRADITIONAL_REGIONS = ['zh-HK', 'zh-MO', 'zh-TW'];

test('a Chinese page on a Traditional-script Chinese browser writes the time until a run in Simplified', async () => {
  const simplified = new Intl.RelativeTimeFormat('zh', { numeric: 'always', style: 'long' }).format(
    9,
    'hour'
  );
  const written = {};
  for (const browser of TRADITIONAL_REGIONS) {
    written[browser] = await onBrowser(
      {
        app: 'zh',
        browser,
        path: '../src/components/features/management/schedules/custom-schedule/customSchedulePreview.ts'
      },
      ({ formatTimeUntil }) => formatTimeUntil(new Date(MOMENT.getTime() + 9 * 3_600_000), MOMENT)
    );
  }
  assert.deepEqual(
    written,
    Object.fromEntries(TRADITIONAL_REGIONS.map((browser) => [browser, simplified])),
    `a Simplified page wrote the browser's Traditional form: ${JSON.stringify(written)}`
  );
});
