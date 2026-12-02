import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import { showing, showTab } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Downloads page toolbar of the built app (run `npm run build` first), filled by the app's own
// Demo Mode, on a 390 px phone: the Service and Client dropdowns read "All Services" and "All
// Clients" whole, in English and in Chinese, with no cache filter and with Hit chosen on the
// toolbar. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is
// downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const zh = translator('zh');
const PHONE = 390;
const SEARCH_ROW = '.downloads-search-row';
// The toolbar card around the search row, and the label each of its drawn dropdowns shows inside
// its trigger.
const TOOLBAR_CARD = `.themed-border-radius:has(${SEARCH_ROW})`;
const DROPDOWN_LABELS = `${TOOLBAR_CARD} .ed-trigger span.block`;
// What the phone's first filter row shows with nothing picked: Service, then Client, the first two
// dropdowns of the card.
const LABEL_KEYS = ['downloads.tab.filters.allServices', 'downloads.tab.filters.allClients'];

/**
 * Runs in the page: for the first drawn dropdown labels of the toolbar card, one per entry of
 * `texts`, the room the trigger's label row gives the label (its content width less any icon
 * beside the label and the gap to it; the label itself only ever spans the text it holds now, so
 * its own box says nothing about a longer text) and the width its English and Chinese text need
 * in the label's own font.
 */
const labelRoom = ({ selector, texts }) => {
  const drawing = globalThis.document.createElement('canvas').getContext('2d');
  return [...globalThis.document.querySelectorAll(selector)]
    .filter((element) => element.getBoundingClientRect().width > 0)
    .slice(0, texts.length)
    .map((element, index) => {
      const style = globalThis.getComputedStyle(element);
      drawing.font = `${style.fontWeight} ${style.fontSize} ${style.fontFamily}`;
      const row = element.closest('.ed-trigger > div');
      const rowStyle = globalThis.getComputedStyle(row);
      const gap = parseFloat(rowStyle.columnGap) || 0;
      const beside = [...row.children].filter((child) => !child.contains(element));
      const room =
        row.clientWidth -
        parseFloat(rowStyle.paddingLeft) -
        parseFloat(rowStyle.paddingRight) -
        beside.reduce((sum, child) => sum + child.getBoundingClientRect().width + gap, 0);
      return {
        label: texts[index].en,
        room: Math.round(room * 10) / 10,
        en: Math.max(element.scrollWidth, drawing.measureText(texts[index].en).width),
        zh: drawing.measureText(texts[index].zh).width
      };
    });
};

test(
  "a phone's Downloads page keeps the Service and Client dropdown labels whole with and without a Hit filter",
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const texts = LABEL_KEYS.map((key) => ({ en: t(key), zh: zh(key) }));
      const { context, page } = await openDemo(browser, { width: PHONE });
      try {
        assert.ok(
          await showTab(page, 'downloads', showing(page, SEARCH_ROW)),
          'the Downloads page never drew its toolbar'
        );
        for (const state of ['no cache filter', 'the Hit filter chosen']) {
          if (state === 'the Hit filter chosen') {
            const hit = page
              .locator(TOOLBAR_CARD)
              .getByRole('radio', { name: t('downloads.tab.filters.hitMissHit'), exact: true });
            assert.equal(await hit.count(), 1, 'the toolbar offers no Hit choice');
            await hit.click();
            await page.evaluate(settle);
            assert.equal(
              await hit.getAttribute('aria-checked'),
              'true',
              'picking Hit did not mark it chosen'
            );
          }
          const labels = await page.evaluate(labelRoom, { selector: DROPDOWN_LABELS, texts });
          assert.equal(
            labels.length,
            texts.length,
            `${state}: the toolbar drew ${labels.length} of the ${texts.length} dropdown labels`
          );
          for (const { label, room, en, zh: chinese } of labels) {
            for (const [language, needs] of [
              ['English', en],
              ['Chinese', chinese]
            ]) {
              if (needs > room + 1) {
                wrong.push(
                  `${state}: "${label}" in ${language} needs ${Math.round(needs * 10) / 10} px and its dropdown gives ${room}`
                );
              }
            }
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(wrong, [], `a phone's filter dropdown label is cut:\n${wrong.join('\n')}`);
    })
);
