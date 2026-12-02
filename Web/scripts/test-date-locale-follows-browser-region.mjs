import assert from 'node:assert/strict';
import test from 'node:test';
import { onBrowser } from './transpile-module.mjs';

/**
 * A reader whose browser speaks another language than the app still lives in the browser's
 * region: an English page on a German browser writes dates the way English is written in Germany
 * (day first), not in US order. A browser locale with no region keeps the bare app language, an
 * en-GB browser keeps its own locale, and Chinese pages keep the Chinese order.
 *
 * The shipped `formatTimestamp` runs on a stand-in browser: Intl and `toLocaleString` fall back to
 * the browser's locale when handed none, as they do in the page.
 */

const RuntimeDateTimeFormat = Intl.DateTimeFormat;
const MOMENT = new Date('2026-11-22T15:04:00Z');

/** The options `formatTimestamp` hands Intl for the `stamp` style on the UTC clock. */
const stampOptions = (use24Hour) => ({
  dateStyle: 'medium',
  timeStyle: 'short',
  timeZone: 'UTC',
  hour12: !use24Hour
});

const RuntimeRelativeTimeFormat = Intl.RelativeTimeFormat;

/** What `formatTimestamp` writes for MOMENT in app language `app` on a `browser` locale. */
const stampOn = ({ app, browser, use24Hour }) =>
  onBrowser({ app, browser, path: '../src/utils/dateTimeFormat.ts' }, ({ formatTimestamp }) =>
    formatTimestamp(MOMENT, {
      useLocalTimezone: false,
      useUtc: true,
      use24Hour,
      forceYear: false,
      style: 'stamp'
    })
  );

/** What the schedule preview writes for a run 9 hours after MOMENT, on a `browser` locale. */
const nineHoursOn = ({ app, browser }) =>
  onBrowser(
    {
      app,
      browser,
      path: '../src/components/features/management/schedules/custom-schedule/customSchedulePreview.ts'
    },
    ({ formatTimeUntil }) => formatTimeUntil(new Date(MOMENT.getTime() + 9 * 3_600_000), MOMENT)
  );

/** MOMENT in `locale`, as Intl writes the `stamp` style. */
const stampIn = (locale, use24Hour) =>
  new RuntimeDateTimeFormat(locale, stampOptions(use24Hour)).format(MOMENT);

const CASES = [
  {
    name: 'an English page on a German browser writes English in German order',
    app: 'en',
    browser: 'de-DE',
    locale: 'en-DE'
  },
  {
    name: 'an English page on an en-GB browser keeps en-GB',
    app: 'en',
    browser: 'en-GB',
    locale: 'en-GB'
  },
  {
    name: 'an English page on a German browser with no region keeps bare English',
    app: 'en',
    browser: 'de',
    locale: 'en'
  },
  {
    name: 'a Chinese page on a German browser keeps Chinese order',
    app: 'zh',
    browser: 'de-DE',
    locale: 'zh'
  },
  {
    name: 'a Chinese page on a US browser keeps Chinese order',
    app: 'zh',
    browser: 'en-US',
    locale: 'zh'
  },
  {
    name: 'a Chinese page on a Hong Kong English browser keeps bare Chinese',
    app: 'zh',
    browser: 'en-HK',
    locale: 'zh'
  },
  {
    name: 'a Chinese page on a Macau English browser keeps bare Chinese',
    app: 'zh',
    browser: 'en-MO',
    locale: 'zh'
  },
  // A Chinese browser's own region keeps its date order, written in the page's Simplified script.
  {
    name: 'a Chinese page on a Hong Kong Chinese browser writes Simplified in Hong Kong order',
    app: 'zh',
    browser: 'zh-HK',
    locale: 'zh-Hans-HK'
  },
  {
    name: 'a Chinese page on a Taiwan Chinese browser writes Simplified in Taiwan order',
    app: 'zh',
    browser: 'zh-TW',
    locale: 'zh-Hans-TW'
  }
];

// The app's Chinese text is Simplified; the Hong Kong and Macau forms of Chinese write
// Traditional characters ("9 小時後"), which no browser setting of these readers asks for.
for (const browser of ['en-HK', 'en-MO']) {
  test(`a Chinese page on an ${browser} browser writes the time until a run in Simplified Chinese`, async () => {
    const expected = new RuntimeRelativeTimeFormat('zh', {
      numeric: 'always',
      style: 'long'
    }).format(9, 'hour');
    assert.equal(await nineHoursOn({ app: 'zh', browser }), expected);
  });
}

for (const { name, app, browser, locale } of CASES) {
  for (const use24Hour of [true, false]) {
    test(`${name}, on the ${use24Hour ? '24' : '12'}-hour clock`, async () => {
      assert.equal(await stampOn({ app, browser, use24Hour }), stampIn(locale, use24Hour));
    });
  }
}

test('English written in German order puts the day first', () => {
  assert.match(stampIn('en-DE', true), /^22 Nov 2026, 15:04$/);
  assert.doesNotMatch(stampIn('en', true), /^22 /);
});

test('Simplified Chinese in Hong Kong order puts the day first, in Taiwan order the year', () => {
  assert.match(stampIn('zh-Hans-HK', true), /^22\/11\/2026 15:04$/);
  assert.match(stampIn('zh-Hans-TW', true), /^2026年11月22日 15:04$/);
});
