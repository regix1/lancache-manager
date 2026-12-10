import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { builtStyles, make, settle, translator, withBrowser } from './transpile-module.mjs';

// The shared loading shapes (`LoadingState` in `ManagerCard.tsx`) reserve the page's layout while
// it loads, toolbar buttons, dropdowns and form fields included. Below 640 px the app's standard
// controls grow to 44 px for touch (`buttons.css`, `dropdowns.css`, `forms.css`) while the small
// button stays 32 px, so a placeholder standing in for a control must be the control's height at
// each width, or the card changes size when it loads. Each shape is drawn with the built CSS (run
// `npm run build` first) beside the shipped `Button` in its standard and small sizes, at a phone
// and a desktop width, and each control placeholder is compared with the button it stands for.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const PHONE = 390;
const DESKTOP = 1280;
const WIDTHS = [PHONE, DESKTOP];
const MANAGER_CARD = 'src/components/ui/ManagerCard.tsx';
const en = translator('en');

const LoadingSpinner = make('src/components/common/LoadingSpinner.tsx', 'LoadingSpinner', {
  React,
  Loader2: () => null
});
const LoadingState = make(MANAGER_CARD, 'LoadingState', {
  React,
  LoadingSpinner,
  useTranslation: () => ({ t: en })
});
const Button = make('src/components/ui/Button.tsx', 'Button', {
  React,
  LoadingSpinner,
  useOptionalDirectoryPermissionsContext: () => null
});

/** The shipped button heights a control placeholder must match: the standard and small sizes. */
const CONTROL_HEIGHTS = {
  md: { [PHONE]: 44, [DESKTOP]: 40 },
  sm: { [PHONE]: 32, [DESKTOP]: 32 }
};

/**
 * Each control placeholder of a shape: the control it stands in for, where it sits in the shape's
 * drawn blocks (a selector from the shape's placeholder box), and the widths it shows at.
 */
const MEMBERS = [
  { shape: 'fields', where: 'field (:68)', blocks: ':scope > div > :nth-child(2)', size: 'md' },
  {
    shape: 'form',
    where: 'field (:68)',
    blocks: ':scope > div:nth-child(1) > div > :nth-child(2)',
    size: 'md'
  },
  { shape: 'form', where: 'submit button (:448)', blocks: ':scope > :nth-child(2)', size: 'md' },
  {
    shape: 'dashboard',
    where: 'toolbar, desktop-only control (:89)',
    blocks: ':scope > div:nth-child(1) > :nth-child(1)',
    size: 'md',
    widths: [DESKTOP]
  },
  {
    shape: 'dashboard',
    where: 'toolbar (:90-91)',
    blocks: ':scope > div:nth-child(1) > :nth-child(n+2)',
    size: 'md'
  },
  {
    shape: 'dashboard',
    where: 'service analytics view dropdown (:118)',
    blocks: ':scope > div:nth-child(3) > div:nth-child(1) > div > div:nth-child(1) > :nth-child(2)',
    size: 'md'
  },
  {
    shape: 'dashboard',
    where: 'top clients sort dropdown (:186)',
    blocks: ':scope > div:nth-child(5) > div:nth-child(1) > :nth-child(2)',
    size: 'md'
  },
  {
    shape: 'downloads',
    where: 'toolbar (:204-207)',
    blocks:
      ':scope > div:nth-child(1) > div:nth-child(1) > *, :scope > div:nth-child(1) > :nth-child(2)',
    size: 'md'
  },
  {
    shape: 'calendar',
    where: 'toolbar (:239-240)',
    blocks: ':scope > div:nth-child(1) > *',
    size: 'md'
  },
  {
    shape: 'schedule',
    where: 'toolbar (:271-272)',
    blocks: ':scope > div:nth-child(1) > div:nth-child(2) > *',
    size: 'md'
  },
  {
    shape: 'schedule',
    where: 'row Run button (:295)',
    blocks: ':scope > div:nth-child(2) > div:nth-child(n+2) > :last-child',
    size: 'md'
  },
  {
    shape: 'schedule',
    where: 'Run now button (:305)',
    blocks: ':scope > div:nth-child(3) > div:nth-child(1) > :last-child',
    size: 'md'
  },
  {
    shape: 'settings',
    where: 'field of the second settings card (:328)',
    blocks:
      ':scope > div:nth-child(1) > div:nth-child(2) > div:nth-child(2) > div:nth-child(2) > :nth-child(3)',
    size: 'md'
  },
  {
    shape: 'status',
    where: 'Run check button (:350)',
    blocks: ':scope > div:nth-child(1) > div:nth-child(1) > :nth-child(2)',
    size: 'md'
  },
  {
    shape: 'status',
    where: 'probe card small button (:376)',
    blocks: ':scope > div:nth-child(3) > div > div:nth-child(2) > :nth-child(3)',
    size: 'sm'
  }
];

const SHAPES = [...new Set(MEMBERS.map(({ shape }) => shape))];

/** Runs in the page: the heights of each member's visible blocks. */
const placeholderHeights = (members) =>
  members.map(({ shape, blocks }) =>
    [
      ...globalThis.document
        .querySelector(`[data-shape="${shape}"] [aria-hidden="true"]`)
        .querySelectorAll(blocks)
    ]
      .filter((block) => block.getClientRects().length > 0)
      .map((block) => block.getBoundingClientRect().height)
  );

/** Runs in the page: the heights of the shipped button in each size. */
const buttonHeights = () =>
  Object.fromEntries(
    [...globalThis.document.querySelectorAll('[data-size] button')].map((button) => [
      button.parentElement.dataset.size,
      button.getBoundingClientRect().height
    ])
  );

test(
  'a loading shape draws each control placeholder as tall as its control at phone and desktop width',
  runsIfPlaywright,
  async () => {
    const markup = renderToStaticMarkup(
      React.createElement(
        'div',
        null,
        ...Object.keys(CONTROL_HEIGHTS).map((size) =>
          React.createElement(
            'div',
            { key: size, 'data-size': size },
            React.createElement(Button, { size }, 'Refresh')
          )
        ),
        ...SHAPES.map((shape) =>
          React.createElement(
            'div',
            { key: shape, 'data-shape': shape },
            React.createElement(LoadingState, { shape })
          )
        )
      )
    );
    const off = [];
    await withBrowser(async (browser) => {
      const context = await browser.newContext({ viewport: { width: PHONE, height: 844 } });
      try {
        const page = await context.newPage();
        await page.setContent(
          `<!doctype html><html><head><style>${builtStyles()}</style></head><body>${markup}</body></html>`
        );
        for (const width of WIDTHS) {
          await page.setViewportSize({ width, height: 844 });
          await page.evaluate(settle);
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width);
          const buttons = await page.evaluate(buttonHeights);
          for (const [size, heights] of Object.entries(CONTROL_HEIGHTS))
            assert.equal(
              Math.round(buttons[size]),
              heights[width],
              `the shipped ${size} Button is ${buttons[size]} px tall at ${width} px`
            );
          const shown = MEMBERS.filter((member) => (member.widths ?? WIDTHS).includes(width));
          const heights = await page.evaluate(placeholderHeights, shown);
          shown.forEach(({ shape, where, size }, index) => {
            assert.ok(heights[index].length > 0, `${shape} shape draws no ${where} at ${width} px`);
            const wrong = heights[index]
              .map(Math.round)
              .filter((height) => height !== CONTROL_HEIGHTS[size][width]);
            if (wrong.length > 0)
              off.push(
                `${width} px, ${shape} shape, ${where}: ${wrong.join(', ')} px, ` +
                  `its ${size} control is ${CONTROL_HEIGHTS[size][width]} px`
              );
          });
        }
      } finally {
        await context.close();
      }
    });
    assert.deepEqual(
      off,
      [],
      `these placeholders are not as tall as the control they stand in for:\n${off.join('\n')}`
    );
  }
);
