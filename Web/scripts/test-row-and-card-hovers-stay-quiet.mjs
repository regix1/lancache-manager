import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import { classesOf, escape } from './class-names.mjs';
import { openDemo } from './downloads-demo.mjs';
import { brightnessAt, cardLook } from './hover-look.mjs';
import {
  builtStyles,
  collectNodes,
  parseSource,
  settle,
  withBrowser
} from './transpile-module.mjs';

// A hovered row or card away from the Downloads page holds still and steps its fill no further from
// its ground than the theme's tertiary surface does, and one that opens nothing on click does not
// change at all: a Clients page row, a prefill activity log line and a Management card open
// nothing; a game row of the prefill game picker and an event in a calendar day's popover open
// something. Each is rebuilt from its own classes inside the built app (run `npm run build` first)
// with every built stylesheet loaded, lazy pages' included, so it wears the app's built styles and
// the theme the app applied, in every built-in theme at 1440 px. Runs only with PLAYWRIGHT_PATH set
// to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const THEMES = ['dark-default', 'light-default', 'graphite'];
// A fill that moves less than this many brightness points has not changed.
const UNCHANGED_STEP = 0.5;

/** The class list of the first JSX element in `file` whose classes `matches` accepts. */
const classesIn = (file, matches) => {
  const source = parseSource(file);
  const element = collectNodes(
    source,
    (node) =>
      (ts.isJsxElement(node) || ts.isJsxSelfClosingElement(node)) &&
      matches(classesOf(source, node))
  )[0];
  assert.ok(element, `${file} draws no element the hover check looks for`);
  return classesOf(source, element);
};

// Each item, where it is drawn, its markup rebuilt from its classes, and whether a click on it opens
// something (then its fill may step quietly) or nothing (then hovering changes nothing).
const MEMBERS = [
  {
    name: 'Clients page row (ClientsTab.tsx)',
    opens: false,
    markup: () => {
      const classes = classesIn(
        'src/components/features/clients/ClientsTab.tsx',
        (list) => list.includes('clients-grid') && !list.includes('clients-grid--header')
      );
      return `<div class="${escape(classes.join(' '))}"><span>client</span></div>`;
    }
  },
  {
    name: 'prefill activity log line (ActivityLog.tsx)',
    opens: false,
    markup: () => {
      const classes = classesIn(
        'src/components/features/prefill/ActivityLog.tsx',
        (list) => list.includes('group') && list.includes('items-start')
      );
      return `<div class="${escape(classes.join(' '))}"><span>line</span></div>`;
    }
  },
  {
    name: 'Management card (management.css)',
    opens: false,
    markup: () => '<div class="management-section"><div class="themed-card">card</div></div>',
    target: '.themed-card'
  },
  {
    name: 'prefill game picker row (GameSelectionModal.tsx)',
    opens: true,
    markup: () => {
      // The row as it rests unselected: the selected branch's own classes left out.
      const classes = classesIn('src/components/features/prefill/GameSelectionModal.tsx', (list) =>
        list.includes('game-selection-modal__row')
      ).filter((token) => !token.includes('--theme-selected'));
      return `<div class="${escape(classes.join(' '))}"><span>game</span></div>`;
    }
  },
  {
    name: 'calendar day popover event (EventCalendar.tsx)',
    opens: true,
    markup: () => {
      const classes = classesIn('src/components/features/events/EventCalendar.tsx', (list) =>
        list.includes('calendar-day-popover-event')
      ).filter((token) => token !== 'calendar-day-popover-event--ended');
      return `<div class="${escape(classes.join(' '))}"><span>event</span></div>`;
    }
  }
];

/**
 * Runs in the page: adds the built stylesheets `css` (lazy pages' too) and lays `items` over the app
 * on the card ground, one above another, then a swatch of the theme's tertiary surface.
 */
const layOut = ({ css, items }) => {
  const sheet = globalThis.document.createElement('style');
  sheet.textContent = css;
  globalThis.document.head.append(sheet);
  const holder = globalThis.document.createElement('div');
  holder.className = 'hover-check';
  holder.setAttribute(
    'style',
    'position:fixed;inset:0;z-index:2147483647;padding:24px;display:flex;flex-direction:column;gap:24px;background:var(--theme-bg-secondary)'
  );
  holder.innerHTML = [
    ...items.map(
      (markup, index) => `<div data-member="${index}" style="width:600px">${markup}</div>`
    ),
    '<div class="tertiary-swatch" style="width:600px;height:40px;background:var(--theme-bg-tertiary)"></div>'
  ].join('');
  globalThis.document.body.append(holder);
};

/** The center of the first element `selector` finds on `page`. */
const centerOf = async (page, selector) => {
  const box = await page.locator(selector).first().boundingBox();
  return { x: box.x + box.width / 2, y: box.y + box.height / 2 };
};

test(
  'a hovered row or card holds still, a clickable one steps its fill quietly and any other keeps it',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const loud = [];
      let read = 0;
      const markups = MEMBERS.map(({ markup }) => markup());
      for (const theme of THEMES) {
        const { context, page } = await openDemo(browser, { width: 1440, theme });
        try {
          await page.evaluate(layOut, { css: builtStyles(), items: markups });
          await page.evaluate(settle);
          // How far the theme's tertiary surface stands from the ground: the most a hover may step.
          const ground = await page.evaluate(brightnessAt, { x: 1400, y: 880 });
          const tertiaryStep =
            Math.abs(
              (await page.evaluate(brightnessAt, await centerOf(page, '.tertiary-swatch'))) - ground
            ) + UNCHANGED_STEP;
          for (const [index, { name, opens, target }] of MEMBERS.entries()) {
            const slot = `.hover-check [data-member="${index}"]`;
            const item = page.locator(target ? `${slot} ${target}` : `${slot} > *`).first();
            await page.mouse.move(1400, 880);
            await page.evaluate(settle);
            const point = await centerOf(page, target ? `${slot} ${target}` : `${slot} > *`);
            const before = await item.evaluate(cardLook);
            const restFill = await page.evaluate(brightnessAt, point);
            await page.mouse.move(point.x, point.y);
            await page.evaluate(settle);
            const after = await item.evaluate(cardLook);
            const hoverFill = await page.evaluate(brightnessAt, point);
            read += 1;
            const where = `${theme}, ${name}`;
            for (const key of ['top', 'transform', 'border', 'shadow']) {
              if (before[key] !== after[key]) {
                loud.push(`${where}: ${key} ${before[key]} -> ${after[key]}`);
              }
            }
            const step = Math.abs(hoverFill - restFill);
            if (step > (opens ? tertiaryStep : UNCHANGED_STEP)) {
              loud.push(
                `${where}: fill brightness ${restFill.toFixed(1)} -> ${hoverFill.toFixed(1)} points${opens ? `, past the tertiary surface's ${(tertiaryStep - UNCHANGED_STEP).toFixed(1)}-point step` : ', though a click on it opens nothing'}`
              );
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.equal(read, THEMES.length * MEMBERS.length, 'every theme and item was read');
      assert.deepEqual(
        loud,
        [],
        `a hovered row or card does more than allowed:\n${loud.join('\n')}`
      );
    })
);
