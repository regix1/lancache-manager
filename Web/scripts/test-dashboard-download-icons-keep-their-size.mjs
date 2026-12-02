import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import { dashboardServiceIcons } from './service-icons.mjs';
import { withBrowser } from './transpile-module.mjs';

// Each row of the Dashboard Downloads card draws its service icon whole: at 1440 and 390 px, in
// Demo Mode, every icon's mark keeps its own markup's shape and fills the 20 px icon box along its
// long side (20 x 20 px for a square brand mark), never pressed narrower by the name beside it. Opens the built app (run
// `npm run build` first) with every API answer faked. Runs only with PLAYWRIGHT_PATH set to a
// playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const WIDTHS = [1440, 390];
// The size the card asks of a square service icon, in px, and how far a measure may stray.
const ICON_PX = 20;
const SAME_PX = 1;

test(
  'every Dashboard Downloads card row draws its service icon at full size at 1440 and 390 px',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const pressed = [];
      for (const width of WIDTHS) {
        const { context, page } = await openDemo(browser, { width });
        try {
          const icons = await dashboardServiceIcons(page);
          assert.ok(icons.length > 0, `the Dashboard Downloads card drew no icon at ${width} px`);
          // Every mark keeps its own markup's shape and fills the 20 px icon box along its long
          // side: a square mark draws 20 x 20 px, the wide Blizzard wordmark 20 px across. A mark
          // pressed by the name beside it draws shorter on its long side, or off its shape.
          const near = (a, b) => Math.abs(a - b) <= SAME_PX;
          for (const { markWidth, markHeight, squeezed } of icons) {
            if (squeezed || !near(Math.max(markWidth, markHeight), ICON_PX)) {
              pressed.push(
                `${width} px: a service icon mark drawn ${markWidth} x ${markHeight} px`
              );
            }
          }
        } finally {
          await context.close();
        }
      }
      const lines = [...new Set(pressed)];
      assert.deepEqual(
        lines,
        [],
        `Dashboard Downloads card icons not drawn at full size:\n${lines.join('\n')}`
      );
    })
);
