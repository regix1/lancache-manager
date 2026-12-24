import assert from 'node:assert/strict';
import test from 'node:test';
import { schedulesAnswers } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { server, withBrowser } from './transpile-module.mjs';

/**
 * Management > Schedules > scheduled prefill table: while a container is starting its Container
 * cell shows a spinner where the other rows show a status dot, and its words still start at the
 * same left edge as every other row's words, so the column reads as one line.
 */

const START = '/api/system/prefill/persistent/start';
const PERSISTENT_LIST = '/api/system/prefill/persistent/list';
const BATTLENET_IMAGE = 'ghcr.io/regix1/battlenet-prefill-daemon:latest';
const BATTLENET_HOST = 'ghcr.io';
const answered = schedulesAnswers('dark-default');
const serve = server(answered);
// Omitting Battle.net from the persistent list gives its row a Start button.
const serveWithoutBattleNet = server({
  ...answered,
  [PERSISTENT_LIST]: answered[PERSISTENT_LIST].filter((entry) => entry.service !== 'BattleNet')
});

const measureOtherRows = () =>
  [
    ...globalThis.document.querySelectorAll(
      '.scheduled-prefill-schedule-table--services .scheduled-prefill-schedule-table__row'
    )
  ]
    .filter((row) => !row.classList.contains('scheduled-prefill-platform--battlenet'))
    .map((row) => {
      const rowRect = row.getBoundingClientRect();
      const cells = ['service', 'container', 'account', 'next'].map((name) => {
        const rect = row
          .querySelector(`.scheduled-prefill-schedule-table__cell--${name}`)
          .getBoundingClientRect();
        return {
          name,
          top: rect.top - rowRect.top,
          left: rect.left - rowRect.left,
          width: rect.width,
          height: rect.height
        };
      });
      return {
        service: row.className.split(' ').pop() ?? '',
        height: rowRect.height,
        cells
      };
    });

const assertRowsUnchanged = (before, after) => {
  assert.equal(after.length, before.length, 'the number of rows without an error changed');
  for (let i = 0; i < before.length; i += 1) {
    const prev = before[i];
    const next = after[i];
    assert.equal(next.service, prev.service);
    assert.ok(
      Math.abs(next.height - prev.height) <= 1,
      `${next.service} row height changed from ${prev.height.toFixed(1)} to ${next.height.toFixed(1)}`
    );
    for (let j = 0; j < prev.cells.length; j += 1) {
      const a = prev.cells[j];
      const b = next.cells[j];
      for (const field of ['top', 'left', 'width', 'height']) {
        assert.ok(
          Math.abs(b[field] - a[field]) <= 1,
          `${next.service} ${b.name} ${field} changed from ${a[field].toFixed(1)} to ${b[field].toFixed(1)}`
        );
      }
    }
  }
};

for (const width of [1440, 390, 320]) {
  test(
    `container words start at one left edge while a container is starting at ${width} px`,
    { skip: !process.env.PLAYWRIGHT_PATH },
    async () => {
      await withBrowser(async (browser) => {
        const held = [];
        const { context, page } = await openTab(browser, {
          width,
          language: 'en',
          stored: { 'management-active-section': 'schedules' },
          route: (request) => {
            const url = new URL(request.request().url());
            if (request.request().method() === 'POST' && url.pathname === START) {
              held.push(request);
              return undefined;
            }
            return serve(request);
          },
          tab: 'management',
          shown: '.scheduled-prefill-schedule-table__cell--container'
        });
        try {
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width);
          const start = page.locator(
            '.scheduled-prefill-platform--xbox .scheduled-prefill-schedule-table__cell--next button'
          );
          const sent = page.waitForRequest(
            (request) => request.method() === 'POST' && new URL(request.url()).pathname === START
          );
          await start.click();
          await sent;
          // The row's Start button stays off for as long as its start is in flight.
          await page.waitForFunction(
            (selector) => globalThis.document.querySelector(selector)?.disabled === true,
            '.scheduled-prefill-platform--xbox .scheduled-prefill-schedule-table__cell--next button'
          );
          const rows = await page.$$eval(
            '.scheduled-prefill-schedule-table__cell--container',
            (cells) =>
              cells.map((cell) => {
                const fact = cell.querySelector('.scheduled-prefill-schedule-table__fact');
                const words = [...(fact?.childNodes ?? [])]
                  .filter((node) => node.nodeType === 3 && node.textContent.trim() !== '')
                  .pop();
                const range = globalThis.document.createRange();
                if (words) range.selectNodeContents(words);
                return {
                  service: cell.parentElement?.className.split(' ').pop() ?? '',
                  words: words?.textContent ?? '',
                  left: words
                    ? Math.round(
                        range.getBoundingClientRect().left - cell.getBoundingClientRect().left
                      )
                    : Number.NaN
                };
              })
          );
          assert.equal(held.length, 1, 'the Start click did not reach the server once');
          assert.equal(rows.length, 5, 'the table did not draw one Container cell per service');
          const lefts = new Set(rows.map((row) => row.left));
          assert.equal(
            lefts.size,
            1,
            `container words start at different left edges: ${rows
              .map((row) => `${row.service} "${row.words}"=${row.left}px`)
              .join(', ')}`
          );
        } finally {
          await context.close();
        }
      });
    }
  );
}

for (const width of [320, 390, 767, 768]) {
  for (const language of ['en', 'zh']) {
    test(
      `refused Battle.net Start error is readable inside its cell at ${width} px (${language})`,
      { skip: !process.env.PLAYWRIGHT_PATH },
      async () => {
        await withBrowser(async (browser) => {
          const sentBodies = [];
          const { context, page } = await openTab(browser, {
            width,
            language,
            stored: { 'management-active-section': 'schedules' },
            route: (request) => {
              const url = new URL(request.request().url());
              if (request.request().method() === 'POST' && url.pathname === START) {
                sentBodies.push(request.request().postDataJSON());
                return request.fulfill({
                  status: 503,
                  contentType: 'application/json',
                  body: JSON.stringify({
                    error: `The prefill image ${BATTLENET_IMAGE} could not be downloaded from ${BATTLENET_HOST}.`,
                    stageKey: 'errors.prefill.imageDownloadFailed',
                    context: { image: BATTLENET_IMAGE, registry: BATTLENET_HOST },
                    statusCode: 503
                  })
                });
              }
              return serveWithoutBattleNet(request);
            },
            tab: 'management',
            shown:
              '.scheduled-prefill-platform--battlenet .scheduled-prefill-schedule-table__cell--next button'
          });
          try {
            assert.equal(await page.evaluate(() => globalThis.innerWidth), width);
            const rowsBefore = await page.evaluate(measureOtherRows);
            assert.equal(
              rowsBefore.length,
              4,
              'expected 4 rows without an error before clicking Start'
            );

            const start = page.locator(
              '.scheduled-prefill-platform--battlenet .scheduled-prefill-schedule-table__cell--next button'
            );
            await start.click();
            const errorLocator = page.locator(
              '.scheduled-prefill-platform--battlenet .scheduled-prefill-services__error'
            );
            await errorLocator.waitFor({ state: 'visible' });

            const measured = await page.evaluate(() => {
              const doc = globalThis.document;
              const row = doc.querySelector('.scheduled-prefill-platform--battlenet');
              const cell = row.querySelector('.scheduled-prefill-schedule-table__cell--container');
              const account = row.querySelector('.scheduled-prefill-schedule-table__cell--account');
              const error = row.querySelector('.scheduled-prefill-services__error');
              error.scrollIntoView({ block: 'center' });

              const cellRect = cell.getBoundingClientRect();
              const accountRect = account.getBoundingClientRect();
              const errorRect = error.getBoundingClientRect();
              const range = doc.createRange();
              range.selectNodeContents(error);
              const lines = [...range.getClientRects()]
                .filter((rect) => rect.width >= 1 && rect.height >= 1)
                .map((rect) => {
                  const y = (rect.top + rect.bottom) / 2;
                  const sampleXs = [
                    Math.min(rect.right - 1, rect.left + 2),
                    (rect.left + rect.right) / 2,
                    Math.max(rect.left + 1, rect.right - 2)
                  ];
                  const hitMisses = sampleXs
                    .map((x) => {
                      const hit = doc.elementFromPoint(x, y);
                      const ok = hit === error || (hit !== null && error.contains(hit));
                      return ok
                        ? null
                        : { x: Math.round(x), y: Math.round(y), tag: hit?.tagName ?? 'null' };
                    })
                    .filter((miss) => miss !== null);
                  return {
                    left: rect.left,
                    right: rect.right,
                    top: rect.top,
                    bottom: rect.bottom,
                    hitMisses
                  };
                });

              return {
                text: error.textContent ?? '',
                docScrollWidth: doc.documentElement.scrollWidth,
                docClientWidth: doc.documentElement.clientWidth,
                errorScrollWidth: error.scrollWidth,
                errorClientWidth: error.clientWidth,
                cellLeft: cellRect.left,
                cellRight: cellRect.right,
                cellBottom: cellRect.bottom,
                accountLeft: accountRect.left,
                accountTop: accountRect.top,
                errorLeft: errorRect.left,
                errorRight: errorRect.right,
                innerWidth: globalThis.innerWidth,
                lines
              };
            });

            assert.deepEqual(sentBodies, [{ service: 'BattleNet' }]);
            assert.ok(
              measured.text.includes(BATTLENET_IMAGE),
              `error text missing image: ${measured.text}`
            );
            assert.ok(
              measured.text.includes(BATTLENET_HOST),
              `error text missing registry: ${measured.text}`
            );
            assert.ok(
              measured.docScrollWidth <= measured.docClientWidth + 1,
              `page scrolls sideways: scrollWidth=${measured.docScrollWidth} clientWidth=${measured.docClientWidth}`
            );
            assert.ok(
              measured.errorScrollWidth <= measured.errorClientWidth + 1,
              `error overflows its box: scrollWidth=${measured.errorScrollWidth} clientWidth=${measured.errorClientWidth}`
            );
            assert.ok(
              measured.errorLeft >= measured.cellLeft - 1 &&
                measured.errorRight <= measured.cellRight + 1,
              `error leaves container cell: error=[${measured.errorLeft.toFixed(1)}, ${measured.errorRight.toFixed(1)}] cell=[${measured.cellLeft.toFixed(1)}, ${measured.cellRight.toFixed(1)}]`
            );
            assert.ok(measured.lines.length > 0, 'error rendered no measurable text lines');
            if (width < 768) {
              assert.ok(
                measured.lines.length > 1,
                `expected error to wrap at ${width} px (${language}), got ${measured.lines.length} line`
              );
            }
            for (let i = 0; i < measured.lines.length; i += 1) {
              const line = measured.lines[i];
              assert.ok(
                line.left >= 0 && line.right <= measured.innerWidth + 1,
                `line ${i + 1} leaves viewport: [${line.left.toFixed(1)}, ${line.right.toFixed(1)}] innerWidth=${measured.innerWidth}`
              );
              assert.ok(
                line.left >= measured.cellLeft - 1 && line.right <= measured.cellRight + 1,
                `line ${i + 1} leaves container cell: [${line.left.toFixed(1)}, ${line.right.toFixed(1)}] cell=[${measured.cellLeft.toFixed(1)}, ${measured.cellRight.toFixed(1)}]`
              );
              assert.equal(
                line.hitMisses.length,
                0,
                `line ${i + 1} is cut off or covered: ${JSON.stringify(line.hitMisses)}`
              );
            }

            if (measured.accountTop >= measured.cellBottom - 1) {
              assert.ok(
                Math.abs(measured.accountLeft - measured.cellLeft) <= 1,
                `account text on its own line starts at ${measured.accountLeft.toFixed(1)} instead of container label edge ${measured.cellLeft.toFixed(1)}`
              );
            }

            const rowsAfter = await page.evaluate(measureOtherRows);
            assertRowsUnchanged(rowsBefore, rowsAfter);
          } finally {
            await context.close();
          }
        });
      }
    );
  }
}
