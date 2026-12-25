import assert from 'node:assert/strict';
import test from 'node:test';
import {
  prefillAnswers,
  prefillHubRoute,
  riotAnswers,
  session,
  steamHubRoute
} from './prefill-page.mjs';
import { openTab, resize } from './tab-page.mjs';
import { server, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium on the Prefill page of a signed-in
// Steam session and of a Riot session, in English and Chinese. At 320, 360, 375 and 390 px no setting's label lies under
// its control, End Session lies inside the page and takes the tap at its center, and the page does
// not scroll sideways. At 390 px each control still sits beside its label. Runs only with
// PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const WIDTHS = [320, 360, 375, 390];
const SIDE_BY_SIDE_FROM = 390;

const steamAnswers = () => {
  const base = prefillAnswers();
  return {
    ...base,
    // The saved mode draws the Download mode row, whose label is the longest.
    '/api/system/prefill-defaults': { ...base['/api/system/prefill-defaults'], mode: 'full' }
  };
};

/** Each page with its hub route and the setting rows it draws beside the Games row. */
const PAGES = [
  ['steam', () => steamHubRoute(server(steamAnswers())), 3],
  [
    'riot',
    () =>
      prefillHubRoute('riot-prefill-daemon', server(riotAnswers()), {
        GetMySessions: [{ ...session(), platform: 'riot' }]
      }),
    2
  ]
];

/**
 * Runs in the page. For each setting row: its label, how far the label's text and help button run
 * under the control, and whether the control starts beside the label. Then the page's widths and
 * the End Session button. The page clips what passes its side, so the body's own width is read.
 */
const measurePage = () => {
  const document = globalThis.document;
  const rows = [...document.querySelectorAll('.cmd-center .stat-pair:not(.stat-pair--wrap)')].map(
    (row) => {
      const label = row.querySelector('.stat-pair__label');
      const control = row.querySelector('.stat-pair__value').getBoundingClientRect();
      const range = document.createRange();
      range.selectNodeContents(label);
      const parts = [...range.getClientRects()].filter((part) => part.width > 0 && part.height > 0);
      const covered = parts
        .filter(
          (part) =>
            part.left < control.right &&
            part.right > control.left &&
            part.top < control.bottom &&
            part.bottom > control.top
        )
        .map((part) => part.right - control.left);
      return {
        name: label.textContent.trim(),
        covered: Math.max(0, ...covered),
        beside: control.top < Math.max(...parts.map((part) => part.bottom))
      };
    }
  );
  const button = document.querySelector('.prefill-end-session');
  const box = button.getBoundingClientRect();
  const hit = document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2);
  return {
    rows,
    viewport: globalThis.innerWidth,
    bodyWidth: document.body.scrollWidth,
    endSession: { left: box.left, right: box.right, tappable: button.contains(hit) }
  };
};

test(
  'at 320, 360, 375 and 390 px the Prefill page covers no label and keeps End Session on the page',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const problems = [];
    await withBrowser(async (browser) => {
      for (const [language, [service, hubRoute, rowCount]] of ['en', 'zh'].flatMap((each) =>
        PAGES.map((shownPage) => [each, shownPage])
      )) {
        const { context, page } = await openTab(browser, {
          width: WIDTHS[0],
          language,
          stored: { 'lancache-selected-service': service },
          route: hubRoute(),
          tab: 'prefill',
          shown: '.prefill-end-session'
        });
        try {
          for (const width of WIDTHS) {
            await resize(page, width);
            const at = `${service}, ${language}, ${width}px`;
            const { rows, viewport, bodyWidth, endSession } = await page.evaluate(measurePage);
            assert.equal(viewport, width, `${at}: viewport width`);
            assert.equal(rows.length, rowCount, `${at}: the setting rows`);
            for (const { name, covered, beside } of rows) {
              if (covered > 0.5)
                problems.push(`${at}: "${name}" runs ${covered.toFixed(1)} px under its control`);
              if (beside !== width >= SIDE_BY_SIDE_FROM)
                problems.push(
                  `${at}: the control of "${name}" is ${beside ? 'beside' : 'under'} its label`
                );
            }
            if (bodyWidth > viewport)
              problems.push(`${at}: the page is ${bodyWidth} px wide and scrolls sideways`);
            if (endSession.left < 0 || endSession.right > viewport)
              problems.push(
                `${at}: End Session spans ${endSession.left} to ${endSession.right} px, past the page`
              );
            if (!endSession.tappable)
              problems.push(`${at}: a tap on the center of End Session misses it`);
          }
        } finally {
          await context.close();
        }
      }
    });
    assert.deepEqual(problems, [], problems.join('\n'));
  }
);
