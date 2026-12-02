import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { adminAnswers, dashboardBatch, emptyRows, requestLog } from './live-refetch-harness.mjs';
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
  const answer = server(adminAnswers);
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
