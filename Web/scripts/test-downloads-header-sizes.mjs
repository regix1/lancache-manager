import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import {
  adminAnswers,
  client,
  dashboardBatch,
  downloadsRoute,
  emptyRows,
  game,
  idleSpeeds,
  requestLog,
  snapshot
} from './live-refetch-harness.mjs';
import { heldRoute, under } from './loading-pieces-harness.mjs';
import { openTab } from './tab-page.mjs';
import { builtAppOrigin, server, settle, translator, withBrowser } from './transpile-module.mjs';

// The Downloads page header shows one big number, the current speed. Every label in it (the speed's
// label, Today and Hit rate) reads in one small caps style, Today and Hit rate show their values at
// one size, and the idle status is plain text rather than a bordered chip. Opens the built app (run
// `npm run build` first) with every API answer faked, at 1440 and 390 px, and reads the computed
// styles of the header's labels and values. Runs only with PLAYWRIGHT_PATH set to a playwright-core
// install whose Chromium is downloaded.

const t = translator('en');
const LABEL_KEYS = [
  'downloads.header.transferSpeed',
  'downloads.header.todayLabel',
  'downloads.header.hitRateLabel'
];

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

/** Opens the Downloads page at `width` and returns what the header draws, read in the page. */
const readHeader = async (browser, width) => {
  const log = requestLog(['rows']);
  const answer = server({ ...adminAnswers, '/api/speeds/current': idleSpeeds });
  const route = async (route) => {
    const url = route.request().url();
    if (url.startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
      await route.fulfill({ json: dashboardBatch() });
    } else if (url.startsWith(`${builtAppOrigin}/api/downloads/retro`)) {
      log.arrived('rows', url);
      await route.fulfill({ json: emptyRows(url) });
    } else {
      await answer(route);
    }
  };
  const { context, page } = await openTab(browser, {
    width,
    language: 'en',
    stored: { lancache_time_range: 'live' },
    route,
    tab: 'downloads',
    shown: () => log.askedBeyond('rows', 0, 500)
  });
  try {
    await page.setViewportSize({ width, height: width < 640 ? 844 : 900 });
    await page.locator('.downloads-header').first().waitFor({ state: 'visible' });
    await page.evaluate(settle);
    return await page.evaluate(
      ({ labelTexts, idleText }) => {
        const header = globalThis.document.querySelector('.downloads-header');
        const elements = [...header.querySelectorAll('*')];
        const ownText = (element) => element.textContent.trim();
        const styleOf = (element) => {
          const style = globalThis.getComputedStyle(element);
          return {
            fontSize: style.fontSize,
            fontWeight: style.fontWeight,
            textTransform: style.textTransform,
            letterSpacing: style.letterSpacing
          };
        };
        const labels = labelTexts.map((text) => {
          const element = elements.find((candidate) => ownText(candidate) === text);
          return element ? { text, style: styleOf(element), element } : { text, style: null };
        });
        const valueSize = (label) =>
          label.element?.nextElementSibling
            ? globalThis.getComputedStyle(label.element.nextElementSibling).fontSize
            : null;
        const speed = header.querySelector('.speed-number');
        const textSizes = elements
          .filter((element) =>
            [...element.childNodes].some((node) => node.nodeType === 3 && node.textContent.trim())
          )
          .map((element) => ({
            text: ownText(element),
            size: parseFloat(globalThis.getComputedStyle(element).fontSize)
          }));
        const idle = elements.find((candidate) => ownText(candidate) === idleText);
        const idleStyle = idle ? globalThis.getComputedStyle(idle) : null;
        return {
          viewport: globalThis.innerWidth,
          labels: labels.map(({ text, style }) => ({ text, style })),
          todayValueSize: valueSize(labels[1]),
          hitRateValueSize: valueSize(labels[2]),
          speedSize: speed ? parseFloat(globalThis.getComputedStyle(speed).fontSize) : null,
          textSizes,
          idle: idleStyle
            ? {
                border: idleStyle.borderTopWidth,
                background: idleStyle.backgroundColor
              }
            : null
        };
      },
      { labelTexts: LABEL_KEYS.map((key) => t(key)), idleText: t('downloads.header.noActive') }
    );
  } finally {
    await context.close();
  }
};

test(
  'the Downloads header has one label style, one value size for Today and Hit rate, the speed as its one large number, and a plain idle status',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      for (const width of [1440, 390]) {
        const header = await readHeader(browser, width);
        assert.equal(header.viewport, width, `the page did not open at ${width} px`);
        for (const label of header.labels) {
          assert.ok(label.style, `at ${width} px the header draws no label "${label.text}"`);
        }
        const [first, ...rest] = header.labels;
        for (const label of rest) {
          assert.deepEqual(
            label.style,
            first.style,
            `at ${width} px "${label.text}" is not drawn like "${first.text}"`
          );
        }
        assert.ok(header.todayValueSize, `at ${width} px Today has no value beside its label`);
        assert.equal(
          header.hitRateValueSize,
          header.todayValueSize,
          `at ${width} px Today and Hit rate show their values at different sizes`
        );
        assert.ok(header.speedSize, `at ${width} px the header draws no speed number`);
        const asLarge = header.textSizes.filter(({ size }) => size >= header.speedSize);
        assert.equal(
          asLarge.length,
          1,
          `at ${width} px the speed is not the one large number: ${JSON.stringify(asLarge)}`
        );
        assert.ok(header.idle, `at ${width} px the header draws no idle status`);
        assert.deepEqual(
          header.idle,
          { border: '0px', background: 'rgba(0, 0, 0, 0)' },
          `at ${width} px the idle status is drawn as a chip`
        );
      }
    });
  }
);

test('no header label ends in a colon', () => {
  for (const language of ['en', 'zh']) {
    const translate = translator(language);
    for (const key of LABEL_KEYS) {
      assert.doesNotMatch(translate(key), /[:：]\s*$/, `${language} ${key} ends in a colon`);
    }
  }
});

// A group's member count is the server's row count after the page's filters, and the members a
// group lists come from that same filtered set, so a group never has members left out of its count.
// Neither view draws an "excluded" count, which could only ever have read zero.
test('neither the Normal nor the Compact view draws an excluded-sessions count', () => {
  for (const file of ['NormalView.tsx', 'CompactView.tsx']) {
    const source = readFileSync(
      new URL(`../src/components/features/downloads/${file}`, import.meta.url),
      'utf8'
    );
    assert.ok(!/\.excluded['"]/.test(source), `${file} still draws the excluded-sessions count`);
  }
});

// A figure is drawn once the server has said it: a gray block stands in for it until the first
// answer, and a dash when that first read failed.
const NO_BYTES = { cacheHitBytes: 0, cacheMissBytes: 0 };
const zeroAnswers = {
  '/api/dashboard/batch': { ...dashboardBatch(), downloadTotals: NO_BYTES }
};
const figureReads = under('/api/speeds/', '/api/dashboard/batch');
const unavailableIdleSpeeds = snapshot({
  isAvailable: false,
  hasActiveDownloads: false,
  totalBytesPerSecond: 0,
  gameSpeeds: [],
  clientSpeeds: [],
  entriesInWindow: 0
});
const unavailableActiveSpeeds = snapshot({
  isAvailable: false,
  hasActiveDownloads: true,
  totalBytesPerSecond: 100,
  gameSpeeds: [game()],
  clientSpeeds: [client()],
  entriesInWindow: 2
});

/**
 * Runs in the page: the text and the gray blocks of the parts `selector` matches, and where each
 * line of theirs stands below the top of the first one.
 */
const readFigures = (selector) => {
  const parts = [...globalThis.document.querySelectorAll(selector)];
  const start = parts[0].getBoundingClientRect().top;
  return {
    text: parts.map((part) => part.textContent).join(' '),
    grayBlocks: parts.flatMap((part) => [...part.querySelectorAll('.skeleton-shimmer')]).length,
    places: parts.flatMap((part) =>
      [part, ...part.querySelectorAll('.speed-label, .speed-value, .stats-row, .stat-pair')].map(
        (element) => {
          const { top, height } = element.getBoundingClientRect();
          return `${Math.round(top - start)}+${Math.round(height)}`;
        }
      )
    )
  };
};

for (const { tab, name, selector, figures, zeros } of [
  {
    tab: 'downloads',
    name: 'the speed card',
    selector: '.downloads-header',
    figures: 3,
    zeros: /0 b\/s No active downloads[^]*Today 0 B[^]*Hit rate 0\.0%/
  },
  {
    tab: 'dashboard',
    name: 'the Active downloads and Active clients cards',
    selector: '[data-card-key="activeDownloads"], [data-card-key="activeClients"]',
    figures: 2,
    zeros: /text: "0"[^]*text: "0"/
  }
]) {
  test(
    `${name}: gray until the first answer, a dash after a failed read, and 0 only from the server`,
    runsIfPlaywright,
    () =>
      withBrowser(async (browser) => {
        for (const width of [1440, 390]) {
          const answered = downloadsRoute(zeroAnswers);
          const held = heldRoute(answered, { hold: figureReads });
          const { context, page, hub } = await openTab(browser, {
            width,
            language: 'en',
            stored: { lancache_time_range: 'live' },
            route: held.route,
            tab,
            shown: selector
          });
          const read = async () => {
            await page.evaluate(settle);
            return page.evaluate(readFigures, selector);
          };
          try {
            const heldState = await read();
            assert.doesNotMatch(heldState.text, /\d|—/, `${width} px, no answer yet`);
            assert.ok(
              heldState.grayBlocks >= figures,
              `${width} px, no answer yet: ${heldState.grayBlocks} gray blocks`
            );

            const refused = server({});
            await held.release((route) =>
              figureReads(new URL(route.request().url())) ? refused(route) : answered(route)
            );
            await page.waitForFunction(
              ([parts, count]) =>
                [...globalThis.document.querySelectorAll(parts)]
                  .map((part) => part.textContent)
                  .join('')
                  .split('—').length ===
                count + 1,
              [selector, figures],
              { timeout: 5000 }
            );
            const failed = await read();
            assert.doesNotMatch(failed.text, /\d/, `${width} px, first read failed`);
            assert.equal(failed.grayBlocks, 0, `${width} px, first read failed: gray blocks`);

            await held.release(answered);
            hub.send('DownloadsRefresh', {});
            await page.waitForFunction(
              (parts) =>
                [...globalThis.document.querySelectorAll(parts)].every(
                  (part) => !part.textContent.includes('—')
                ),
              selector,
              { timeout: 15000 }
            );
            const zero = await read();
            // The dashboard draws its digits outside the page's text, but not outside what a screen
            // reader reads.
            const parts = await page.locator(selector).all();
            const readOut = await Promise.all(parts.map((part) => part.ariaSnapshot()));
            assert.match(readOut.join('\n'), zeros, `${width} px, answered with 0`);
            assert.deepEqual(heldState.places, zero.places, `${width} px: held, then answered`);
            assert.deepEqual(failed.places, zero.places, `${width} px: failed, then answered`);
          } finally {
            await context.close();
          }
        }
      })
  );
}

test(
  'unavailable live activity shows a dash when idle and keeps figures while downloads are active',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      for (const language of ['en', 'zh']) {
        const translate = translator(language);
        const expectedLine = translate('downloads.activity.waitingTitle');
        const speedRoute = (current) =>
          downloadsRoute({ ...zeroAnswers, '/api/speeds/current': current });
        const { context: idleContext, page: idlePage } = await openTab(browser, {
          width: 320,
          language,
          stored: { lancache_time_range: 'live' },
          route: speedRoute(idleSpeeds),
          tab: 'downloads',
          shown: '.downloads-header'
        });
        let idlePlaces;
        try {
          await idlePage.evaluate(settle);
          idlePlaces = (await idlePage.evaluate(readFigures, '.downloads-header')).places;
        } finally {
          await idleContext.close();
        }

        const { context: unavailIdleContext, page: unavailIdlePage } = await openTab(browser, {
          width: 320,
          language,
          stored: { lancache_time_range: 'live' },
          route: speedRoute(unavailableIdleSpeeds),
          tab: 'downloads',
          shown: '.downloads-header'
        });
        try {
          await unavailIdlePage.evaluate(settle);
          const summary = await unavailIdlePage.evaluate(readFigures, '.downloads-header');
          assert.equal(
            summary.grayBlocks,
            0,
            `${language} 320 px: no gray blocks when unavailable`
          );
          const headerDetail = await unavailIdlePage.evaluate(() => {
            const header = globalThis.document.querySelector('.downloads-header');
            const number = header.querySelector('.speed-number');
            const unit = header.querySelector('.speed-unit');
            const statsRow = header.querySelector('.stats-row');
            const range = globalThis.document.createRange();
            range.selectNodeContents(statsRow.firstElementChild);
            const lines = new Set(
              [...range.getClientRects()]
                .filter((rect) => rect.width > 0)
                .map((r) => Math.round(r.top))
            ).size;
            return {
              speedNumber: number.textContent.trim(),
              speedUnit: unit.textContent.trim(),
              statsText: statsRow.textContent.trim(),
              rowOverflow: statsRow.scrollWidth - statsRow.clientWidth,
              headerOverflow: header.scrollWidth - header.clientWidth,
              lines
            };
          });
          assert.equal(headerDetail.speedNumber, '—', `${language} 320 px: idle unavailable speed`);
          assert.equal(headerDetail.speedUnit, '', `${language} 320 px: idle unavailable unit`);
          assert.equal(
            headerDetail.statsText,
            expectedLine,
            `${language} 320 px: idle unavailable line`
          );
          assert.ok(
            headerDetail.rowOverflow <= 1,
            `${language} 320 px: stats row overflows by ${headerDetail.rowOverflow} px`
          );
          assert.ok(
            headerDetail.headerOverflow <= 1,
            `${language} 320 px: header overflows by ${headerDetail.headerOverflow} px`
          );
          assert.equal(
            headerDetail.lines,
            1,
            `${language} 320 px: "${headerDetail.statsText}" wraps onto ${headerDetail.lines} lines`
          );
          assert.deepEqual(
            summary.places,
            idlePlaces,
            `${language} 320 px: unavailable idle moved header lines`
          );
        } finally {
          await unavailIdleContext.close();
        }
      }

      const activeRoute = downloadsRoute({
        ...zeroAnswers,
        '/api/speeds/current': unavailableActiveSpeeds
      });
      const idleUnavailableRoute = downloadsRoute({
        ...zeroAnswers,
        '/api/speeds/current': unavailableIdleSpeeds
      });

      const { context: dashIdleContext, page: dashIdlePage } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { lancache_time_range: 'live' },
        route: idleUnavailableRoute,
        tab: 'dashboard',
        shown: '[data-card-key="activeDownloads"], [data-card-key="activeClients"]'
      });
      try {
        await dashIdlePage.evaluate(settle);
        const dashIdle = await dashIdlePage.evaluate(
          readFigures,
          '[data-card-key="activeDownloads"], [data-card-key="activeClients"]'
        );
        assert.equal(dashIdle.grayBlocks, 0, 'dashboard idle unavailable: gray blocks');
        assert.equal(
          dashIdle.text.split('—').length - 1,
          2,
          `dashboard idle unavailable: expected two dashes, got "${dashIdle.text}"`
        );
        assert.doesNotMatch(dashIdle.text, /\d/, 'dashboard idle unavailable: unexpected digits');
      } finally {
        await dashIdleContext.close();
      }

      for (const [tab, selector, expected] of [
        ['downloads', '.downloads-header', /800 b\/s 1 download 1 client/],
        [
          'dashboard',
          '[data-card-key="activeDownloads"], [data-card-key="activeClients"]',
          /text: "1"[^]*text: "1"/
        ]
      ]) {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { lancache_time_range: 'live' },
          route: activeRoute,
          tab,
          shown: selector
        });
        try {
          await page.evaluate(settle);
          const summary = await page.evaluate(readFigures, selector);
          assert.equal(summary.grayBlocks, 0, `${tab} active unavailable: gray blocks`);
          assert.ok(!summary.text.includes('—'), `${tab} active unavailable: unexpected dash`);
          const parts = await page.locator(selector).all();
          const readOut = await Promise.all(parts.map((part) => part.ariaSnapshot()));
          assert.match(readOut.join('\n'), expected, `${tab} active unavailable figures`);
        } finally {
          await context.close();
        }
      }
    })
);
