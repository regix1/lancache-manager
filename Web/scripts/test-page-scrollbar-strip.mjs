import assert from 'node:assert/strict';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import { eventRow, themeAnswers } from './live-refetch-harness.mjs';
import { closeMenu, openTab } from './tab-page.mjs';
import { server, settle, translator } from './transpile-module.mjs';

// Checks the page scrollbar gutter with Chromium's scrollbar drawn (`ignoreDefaultArgs:
// ['--hide-scrollbars']`): at 390 px a page that does not scroll uses the full 390 px with and
// without a dialog; at 900 px and 1440 px on a tall page `body` keeps the same width before,
// during and after a dialog so nothing shifts horizontally when the dialog opens or closes.
// Runs only with PLAYWRIGHT_PATH set, after `npm run build`.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

const makeTallEvents = () => {
  const today = new Date();
  const start = Date.UTC(today.getUTCFullYear(), today.getUTCMonth(), today.getUTCDate(), 12, 0, 0);
  return Array.from({ length: 24 }, (_, idx) => ({
    ...eventRow(
      idx + 1,
      `LAN Event ${idx + 1}`,
      new Date(start + idx * 86400000).toISOString(),
      new Date(start + idx * 86400000 + 3600000).toISOString()
    ),
    description: 'Scheduled event for scrollbar measurement',
    colorIndex: (idx % 8) + 1
  }));
};

const measurePage = (page) =>
  page.evaluate(() => ({
    innerWidth: globalThis.innerWidth,
    clientWidth: globalThis.document.documentElement.clientWidth,
    htmlWidth: globalThis.document.documentElement.getBoundingClientRect().width,
    bodyWidth: globalThis.document.body.getBoundingClientRect().width,
    taller: globalThis.document.documentElement.scrollHeight > globalThis.innerHeight,
    modalOpen: globalThis.document.documentElement.classList.contains('modal-open'),
    scrollbarHeld: globalThis.document.documentElement.classList.contains('scrollbar-held')
  }));

test(
  'phone page uses full width and tall desktop/narrow-desktop pages keep one body width across dialogs',
  runsIfPlaywright,
  async (tContext) => {
    const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
    const browser = await chromium.launch({
      headless: true,
      ignoreDefaultArgs: ['--hide-scrollbars']
    });
    try {
      const openEvents = async (width, events) => {
        const opened = await openTab(browser, {
          width,
          language: 'en',
          route: server(
            themeAnswers('dark-default', { '/api/events': events, '/api/events/active': [] })
          ),
          tab: 'events',
          shown: `button:has-text("${t('events.newEventShort')}")`
        });
        await opened.page.evaluate(settle);
        return opened;
      };

      const checkDialogWidth = async (width, { tall, expectFullWidth }) => {
        const events = tall ? makeTallEvents() : [];
        const { context, page } = await openEvents(width, events);
        try {
          if (tall) {
            await page.getByRole('radio', { name: t('events.view.list'), exact: true }).click();
            await page.evaluate(settle);
          }
          const before = await measurePage(page);
          assert.equal(before.innerWidth, width, `${width} px: viewport width mismatch`);
          assert.equal(
            before.taller,
            tall,
            `${width} px: expected page taller=${tall}, got ${before.taller}`
          );

          await page
            .locator(`button:has-text("${t('events.newEventShort')}")`)
            .filter({ visible: true })
            .first()
            .click();
          await page.locator('[role="dialog"]').waitFor();
          await page.evaluate(settle);
          const during = await measurePage(page);

          await closeMenu(page);
          await page.locator('[role="dialog"]').waitFor({ state: 'hidden' });
          await page.evaluate(settle);
          const after = await measurePage(page);

          if (expectFullWidth) {
            assert.equal(before.htmlWidth, width, `${width} px before: html width`);
            assert.equal(before.bodyWidth, width, `${width} px before: body width`);
            assert.equal(during.htmlWidth, width, `${width} px during: html width`);
            assert.equal(during.bodyWidth, width, `${width} px during: body width`);
            assert.equal(after.bodyWidth, width, `${width} px after: body width`);
          } else {
            assert.equal(
              during.bodyWidth,
              before.bodyWidth,
              `${width} px: body width shifted from ${before.bodyWidth} to ${during.bodyWidth} while dialog open`
            );
            assert.equal(
              after.bodyWidth,
              before.bodyWidth,
              `${width} px: body width shifted from ${before.bodyWidth} to ${after.bodyWidth} after dialog closed`
            );
          }
          assert.equal(after.modalOpen, false, `${width} px: modal-open left on html after close`);
          assert.equal(
            after.scrollbarHeld,
            false,
            `${width} px: scrollbar-held left on html after close`
          );
        } finally {
          await context.close();
        }
      };

      await tContext.test('390 px non-scrolling page uses full 390 px width', () =>
        checkDialogWidth(390, { tall: false, expectFullWidth: true })
      );
      await tContext.test('900 px tall page keeps one body width across a dialog', () =>
        checkDialogWidth(900, { tall: true, expectFullWidth: false })
      );
      await tContext.test('1440 px tall page keeps one body width across a dialog', () =>
        checkDialogWidth(1440, { tall: true, expectFullWidth: false })
      );
    } finally {
      await browser.close();
    }
  }
);
