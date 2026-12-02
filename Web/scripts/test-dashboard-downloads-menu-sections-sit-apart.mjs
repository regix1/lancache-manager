import assert from 'node:assert/strict';
import test from 'node:test';
import { openSettingsMenu } from './downloads-demo.mjs';
import { POPUP } from './tab-page.mjs';
import { translator, withBrowser } from './transpile-module.mjs';

// The Dashboard Downloads card's settings menu (the gear holding "Detailed stats" and the Service
// and Client choices) in the built app (run `npm run build` first), filled by the app's own Demo
// Mode: at 1440, 1024 and 390 px its Service and Client sections sit apart with open space
// between them, and no line is drawn down that space, through the header bands or the rows. Each
// section's drawn parts (its header band, its rows with their fills and the scroll box whose bar
// they scroll beside) count as the section. In a section whose list overflows, every row fill ends
// at least 8 px before the scroll thumb, and the "Detailed stats" fill above the sections sits at
// least 8 px in from the panel's inner left and right edges. Runs only with PLAYWRIGHT_PATH
// set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const WIDTHS = [1440, 1024, 390];
const SECTION_KEYS = [
  'dashboard.downloadsPanel.serviceLabel',
  'dashboard.downloadsPanel.clientLabel'
];
// The least open space between the two sections, in px: twice the 4 px the menu keeps its rows
// in from its own edge, so the gap reads as space between sections, not as a seam.
const LEAST_GAP_PX = 8;
// How far two edges may stray and still count as one, in px.
const SAME_PX = 1;

/**
 * Runs in the page: the open menu's Service and Client sections (groups named by a header whose
 * text is in `names`), each with the box around its drawn parts (header, rows, the scroll box of
 * its rows), and every line drawn in the strip between the two sections: a border edge, a column
 * rule, a thin filled box, or a ::before or ::after with a fill or a border on an element that
 * reaches into the strip. `samePx` is the edge slack.
 */
const sectionsAndLines = ({ popup, names, samePx }) => {
  const doc = globalThis.document;
  const style = (element, pseudo) => globalThis.getComputedStyle(element, pseudo);
  const drawn = (element) => {
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0;
  };
  const clear = 'rgba(0, 0, 0, 0)';
  const menu = [...doc.querySelectorAll(popup)]
    .filter(drawn)
    .find((element) => !element.parentElement.closest(popup));
  if (!menu) return null;
  const label = (element) =>
    [element.tagName.toLowerCase(), ...(element.getAttribute('class') ?? '').split(/\s+/)]
      .filter(Boolean)
      .slice(0, 3)
      .join('.');
  const scrollBoxOf = (row) => {
    for (let box = row.parentElement; box && menu.contains(box); box = box.parentElement) {
      const overflow = style(box).overflowY;
      if (overflow === 'auto' || overflow === 'scroll') return box;
    }
    return null;
  };
  const sections = [...menu.querySelectorAll('[role="group"]')].filter(drawn).flatMap((group) => {
    const header = doc.getElementById(group.getAttribute('aria-labelledby') ?? '');
    const name = header?.textContent.trim() ?? '';
    if (!names.includes(name)) return [];
    const rows = [...group.querySelectorAll('button')].filter(drawn);
    const scroll = rows.length > 0 ? scrollBoxOf(rows[0]) : null;
    const parts = [header, ...rows, scroll].filter((part) => part !== null && drawn(part));
    const boxes = parts.map((part) => part.getBoundingClientRect());
    return [
      {
        name,
        left: Math.min(...boxes.map((box) => box.left)),
        top: Math.min(...boxes.map((box) => box.top)),
        right: Math.max(...boxes.map((box) => box.right)),
        bottom: Math.max(...boxes.map((box) => box.bottom))
      }
    ];
  });
  if (sections.length !== 2) return { sections, lines: [], across: null };
  const [first, second] = sections;
  const overlapY = Math.min(first.bottom, second.bottom) - Math.max(first.top, second.top);
  const across = overlapY > 0;
  // The strip between the two sections, from the end of one to the start of the other.
  const [before, after] = across
    ? [first, second].sort((a, b) => a.left - b.left)
    : [first, second].sort((a, b) => a.top - b.top);
  const strip = across
    ? {
        left: before.right - samePx,
        right: after.left + samePx,
        top: Math.max(first.top, second.top),
        bottom: Math.min(first.bottom, second.bottom)
      }
    : {
        left: Math.max(first.left, second.left),
        right: Math.min(first.right, second.right),
        top: before.bottom - samePx,
        bottom: after.top + samePx
      };
  const inStrip = (left, top, right, bottom) =>
    right > strip.left && left < strip.right && bottom > strip.top && top < strip.bottom;
  const edge = (look, side) =>
    parseFloat(look[`border${side}Width`]) > 0 &&
    look[`border${side}Style`] !== 'none' &&
    look[`border${side}Color`] !== clear;
  const lines = [];
  for (const element of [menu, ...menu.querySelectorAll('*')]) {
    if (!drawn(element)) continue;
    const box = element.getBoundingClientRect();
    const look = style(element);
    const sides = across ? ['Left', 'Right'] : ['Top', 'Bottom'];
    for (const side of sides) {
      if (!edge(look, side)) continue;
      const width = parseFloat(look[`border${side}Width`]);
      const band = {
        Left: [box.left, box.top, box.left + width, box.bottom],
        Right: [box.right - width, box.top, box.right, box.bottom],
        Top: [box.left, box.top, box.right, box.top + width],
        Bottom: [box.left, box.bottom - width, box.right, box.bottom]
      }[side];
      if (inStrip(...band)) {
        lines.push(`${label(element)} draws a ${width}px ${side.toLowerCase()} border`);
      }
    }
    if (
      parseFloat(look.columnRuleWidth) > 0 &&
      look.columnRuleStyle !== 'none' &&
      inStrip(box.left, box.top, box.right, box.bottom)
    ) {
      lines.push(`${label(element)} draws a column rule`);
    }
    const thin = across ? box.width <= 2 : box.height <= 2;
    if (
      thin &&
      look.backgroundColor !== clear &&
      inStrip(box.left, box.top, box.right, box.bottom)
    ) {
      lines.push(
        `${label(element)} is a ${across ? 'vertical' : 'horizontal'} line filled ${look.backgroundColor}`
      );
    }
    if (inStrip(box.left, box.top, box.right, box.bottom)) {
      for (const pseudo of ['::before', '::after']) {
        const part = style(element, pseudo);
        if (part.content === 'none' || part.content === 'normal') continue;
        const filled = part.backgroundColor !== clear;
        const bordered = ['Top', 'Right', 'Bottom', 'Left'].some((side) => edge(part, side));
        if (filled || bordered) lines.push(`${label(element)}${pseudo} draws a fill or a border`);
      }
    }
  }
  return {
    sections,
    across,
    gap: across ? after.left - before.right : after.top - before.bottom,
    lines
  };
};

/**
 * Runs in the page: in the open menu, for each Service and Client section (named by `names`) the
 * left edge of the scroll thumb its rows scroll beside (`null` when its list does not overflow) and
 * the right edge of its rightmost row fill; and the row above the sections ("Detailed stats") with
 * its fill's distance from the panel's inner left and right edges (inside its border).
 */
const fillsAndThumbs = ({ popup, names }) => {
  const doc = globalThis.document;
  const drawn = (element) => {
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0;
  };
  const menu = [...doc.querySelectorAll(popup)]
    .filter(drawn)
    .find((element) => !element.parentElement.closest(popup));
  if (!menu) return null;
  const groups = [...menu.querySelectorAll('[role="group"]')].filter(drawn).filter((group) => {
    const header = doc.getElementById(group.getAttribute('aria-labelledby') ?? '');
    return names.includes(header?.textContent.trim() ?? '');
  });
  const sections = groups.map((group) => {
    const header = doc.getElementById(group.getAttribute('aria-labelledby'));
    const rows = [...group.querySelectorAll('button')].filter(drawn);
    const thumb = [...group.querySelectorAll('.csb-thumb')].find(drawn) ?? null;
    return {
      name: header.textContent.trim(),
      thumbLeft: thumb ? thumb.getBoundingClientRect().left : null,
      rowsRight: Math.max(...rows.map((row) => row.getBoundingClientRect().right))
    };
  });
  const top = [...menu.querySelectorAll('button')]
    .filter(drawn)
    .find((button) => !groups.some((group) => group.contains(button)));
  const look = globalThis.getComputedStyle(menu);
  const box = menu.getBoundingClientRect();
  const inner = {
    left: box.left + parseFloat(look.borderLeftWidth),
    right: box.right - parseFloat(look.borderRightWidth)
  };
  const row = top?.getBoundingClientRect();
  return {
    sections,
    detailed: top
      ? {
          name: top.textContent.trim(),
          insets: { left: row.left - inner.left, right: inner.right - row.right }
        }
      : null
  };
};

test(
  'the Dashboard Downloads settings menu sets its Service and Client sections apart with open space and no line between them',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const names = SECTION_KEYS.map((key) => t(key));
      for (const width of WIDTHS) {
        const { context, page } = await openSettingsMenu(browser, width);
        try {
          const read = await page.evaluate(sectionsAndLines, {
            popup: POPUP,
            names,
            samePx: SAME_PX
          });
          assert.ok(read, `${width} px: the card's settings button opened no menu`);
          assert.equal(
            read.sections.length,
            2,
            `${width} px: the menu holds sections ${read.sections.map(({ name }) => name).join(', ')}, not Service and Client`
          );
          const way = read.across ? 'side by side' : 'stacked';
          if (read.gap < LEAST_GAP_PX - SAME_PX) {
            wrong.push(
              `${width} px (${way}): ${Math.round(read.gap * 10) / 10} px of open space between the Service and Client sections, under ${LEAST_GAP_PX} px`
            );
          }
          for (const line of read.lines) {
            wrong.push(`${width} px (${way}): between the sections, ${line}`);
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `the Downloads card's settings menu runs its two sections together:\n${wrong.join('\n')}`
      );
    })
);

test(
  'the Dashboard Downloads settings menu keeps its row fills clear of the scroll thumb and its Detailed stats fill off the panel edge',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const names = SECTION_KEYS.map((key) => t(key));
      for (const width of WIDTHS) {
        const { context, page } = await openSettingsMenu(browser, width);
        try {
          const read = await page.evaluate(fillsAndThumbs, { popup: POPUP, names });
          assert.ok(read, `${width} px: the card's settings button opened no menu`);
          const scrolled = read.sections.filter(({ thumbLeft }) => thumbLeft !== null);
          assert.ok(
            scrolled.length > 0,
            `${width} px: no section's list overflows into a scroll thumb, so this reads nothing`
          );
          for (const { name, thumbLeft, rowsRight } of scrolled) {
            const clear = thumbLeft - rowsRight;
            if (clear < LEAST_GAP_PX - SAME_PX) {
              wrong.push(
                `${width} px, ${name}: the row fills end ${Math.round(clear * 10) / 10} px before the scroll thumb (fills end at ${Math.round(rowsRight * 10) / 10}, thumb starts at ${Math.round(thumbLeft * 10) / 10}), under ${LEAST_GAP_PX} px`
              );
            }
          }
          assert.ok(read.detailed, `${width} px: the menu has no row above its sections`);
          for (const [side, inset] of Object.entries(read.detailed.insets)) {
            if (inset < LEAST_GAP_PX - SAME_PX) {
              wrong.push(
                `${width} px: the "${read.detailed.name}" fill sits ${Math.round(inset * 10) / 10} px from the panel's inner ${side} edge, under ${LEAST_GAP_PX} px`
              );
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `the Downloads card's settings menu runs its fills into its edges:\n${wrong.join('\n')}`
      );
    })
);
