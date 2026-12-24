import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openTab } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked.
// On a phone in edit mode and on a wide screen under the pointer, each dashboard card's drag
// handle must not lie over the card title's letters. Run with PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const findTitleHandleOverlap = ({ cardKey, mode }) => {
  const card = globalThis.document.querySelector(`[data-card-key="${cardKey}"]`);
  if (!card) return { checked: false, issue: null };
  const title = card.querySelector('.dash-card-title');
  if (!title) return { checked: false, issue: null };

  const handle =
    mode === 'mobile-edit'
      ? card.querySelector('.edit-mode-handle')
      : (() => {
          const icon = card.querySelector('.drag-handle-icon');
          return icon ? (icon.closest('.cursor-grab') ?? icon) : null;
        })();
  if (!handle) return { checked: false, issue: null };

  const handleBox = handle.getBoundingClientRect();
  if (handleBox.width === 0 || handleBox.height === 0) {
    return { checked: false, issue: null };
  }

  let titleBox = title.getBoundingClientRect();
  const walker = globalThis.document.createTreeWalker(title, globalThis.NodeFilter.SHOW_TEXT);
  let node = walker.nextNode();
  while (node) {
    if (node.textContent && node.textContent.trim().length > 0) {
      const range = globalThis.document.createRange();
      range.selectNodeContents(node);
      titleBox = range.getBoundingClientRect();
      break;
    }
    node = walker.nextNode();
  }

  const overlapWidth =
    Math.min(handleBox.right, titleBox.right) - Math.max(handleBox.left, titleBox.left);
  const overlapHeight =
    Math.min(handleBox.bottom, titleBox.bottom) - Math.max(handleBox.top, titleBox.top);
  if (overlapWidth > 0.5 && overlapHeight > 0.5) {
    const roundedW = Math.round(overlapWidth * 10) / 10;
    const roundedH = Math.round(overlapHeight * 10) / 10;
    return {
      checked: true,
      issue: `${mode} ${cardKey}: drag handle overlaps title "${title.textContent?.trim()}" by ${roundedW}x${roundedH} px`
    };
  }
  return { checked: true, issue: null };
};

test(
  'dashboard card drag handles do not cover card title letters in phone edit mode or on desktop hover',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      let totalChecked = 0;

      // Mobile edit mode across phone and tablet-portrait widths below md (768 px).
      for (const language of ['en', 'zh']) {
        const t = translator(language);
        for (const width of [320, 390, 767]) {
          const { context, page } = await openTab(browser, {
            width,
            language,
            route: server(answers()),
            tab: 'dashboard',
            shown: '[data-card-key] .stat-card-icon'
          });
          try {
            await page.evaluate(settle);
            await page.getByRole('button', { name: t('dashboard.edit'), exact: true }).click();
            await page.locator('.edit-mode-handle').first().waitFor({ state: 'visible' });
            await page.evaluate(settle);
            const cardKeys = await page.evaluate(() =>
              [...globalThis.document.querySelectorAll('[data-card-key]')].map(
                (el) => el.dataset.cardKey
              )
            );
            assert.ok(cardKeys.length > 0, `${language} ${width} px: expected dashboard cards`);
            let checkedHere = 0;
            for (const cardKey of cardKeys) {
              const result = await page.evaluate(findTitleHandleOverlap, {
                cardKey,
                mode: 'mobile-edit'
              });
              if (result.checked) checkedHere += 1;
              if (result.issue) issues.push(`${language} ${width} px, ${result.issue}`);
            }
            assert.ok(checkedHere > 0, `${language} ${width} px: expected visible mobile handles`);
            totalChecked += checkedHere;
          } finally {
            await context.close();
          }
        }
      }

      // Desktop hover mode at and above md (768 px).
      for (const language of ['en', 'zh']) {
        for (const width of [768, 1024, 1440]) {
          const { context, page } = await openTab(browser, {
            width,
            language,
            route: server(answers()),
            tab: 'dashboard',
            shown: '[data-card-key] .stat-card-icon'
          });
          try {
            await page.evaluate(settle);
            const cardKeys = await page.evaluate(() =>
              [...globalThis.document.querySelectorAll('[data-card-key]')].map(
                (el) => el.dataset.cardKey
              )
            );
            assert.ok(cardKeys.length > 0, `${language} ${width} px: expected dashboard cards`);
            let checkedHere = 0;
            for (const cardKey of cardKeys) {
              const card = page.locator(`[data-card-key="${cardKey}"]`);
              await card.scrollIntoViewIfNeeded();
              await card.hover();
              await page
                .waitForFunction(
                  (key) => {
                    const el = globalThis.document.querySelector(`[data-card-key="${key}"]`);
                    const icon = el?.querySelector('.drag-handle-icon');
                    const holder = icon?.closest('.cursor-grab')?.parentElement;
                    return holder
                      ? Number(globalThis.getComputedStyle(holder).opacity) > 0.9
                      : false;
                  },
                  cardKey,
                  { timeout: 1000 }
                )
                .catch(() => undefined);
              const result = await page.evaluate(findTitleHandleOverlap, {
                cardKey,
                mode: 'desktop-hover'
              });
              if (result.checked) checkedHere += 1;
              if (result.issue) issues.push(`${language} ${width} px, ${result.issue}`);
            }
            assert.ok(checkedHere > 0, `${language} ${width} px: expected visible desktop handles`);
            totalChecked += checkedHere;
          } finally {
            await context.close();
          }
        }
      }

      assert.ok(totalChecked > 0, 'expected to check at least one dashboard card handle');
      assert.deepEqual(issues, []);
    })
);
