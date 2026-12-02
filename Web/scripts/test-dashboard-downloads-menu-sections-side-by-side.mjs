import assert from 'node:assert/strict';
import test from 'node:test';
import { openSettingsMenu } from './downloads-demo.mjs';
import { POPUP } from './tab-page.mjs';
import { translator, withBrowser } from './transpile-module.mjs';

// The Dashboard Downloads card's settings menu (the gear holding "Detailed stats" and the Service
// and Client choices) in the built app (run `npm run build` first), filled by the app's own Demo
// Mode: at 1440 and 1024 px it opens as one panel with its Service and Client sections side by
// side; at 390 px it stays on screen; at every width a section with more rows than fit scrolls
// inside its own column with its header still in view; and each section header reads as a header,
// in a type style its rows do not share and set apart from its rows by a band or a divider. Runs
// only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const WIDTHS = [1440, 1024, 390];
// Below this width the sections may stack; the panel must still stay on screen.
const SIDE_BY_SIDE_FROM_PX = 1024;
const SECTION_KEYS = [
  'dashboard.downloadsPanel.serviceLabel',
  'dashboard.downloadsPanel.clientLabel'
];
// How far two edges may stray and still count as one, in px.
const SAME_PX = 1;
// Marks each section of the open menu for the reads after a scroll.
const MARK = 'data-menu-section-check';

/**
 * Runs in the page: the open menu's box and fill, and each labeled section (a group named by a
 * header) with its header's box and type style, its rows' boxes and type styles, whether a band or
 * divider sets the header apart from its first row, and the scroll box its last row scrolls in.
 * Each section is marked `mark` with its index; `samePx` is the edge slack.
 */
const menuSections = ({ popup, mark, samePx }) => {
  const doc = globalThis.document;
  const drawn = (element) => {
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0;
  };
  const clear = 'rgba(0, 0, 0, 0)';
  const menu = [...doc.querySelectorAll(popup)]
    .filter(drawn)
    .find((element) => !element.parentElement.closest(popup));
  if (!menu) return null;
  const edges = (element) => {
    const box = element.getBoundingClientRect();
    return { left: box.left, top: box.top, right: box.right, bottom: box.bottom };
  };
  const type = (element) => {
    const look = globalThis.getComputedStyle(element);
    return {
      weight: look.fontWeight,
      transform: look.textTransform,
      spacing: look.letterSpacing,
      family: look.fontFamily,
      variant: look.fontVariantCaps
    };
  };
  // The element that holds a row's words, so a row's type style is that of its text.
  const textHolder = (row) => {
    const walker = doc.createTreeWalker(row, globalThis.NodeFilter.SHOW_TEXT);
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      if (node.textContent.trim() !== '') return node.parentElement;
    }
    return row;
  };
  const menuFill = globalThis.getComputedStyle(menu).backgroundColor;
  const scrollBox = (element, within) => {
    for (let box = element.parentElement; box && within.contains(box); box = box.parentElement) {
      const overflow = globalThis.getComputedStyle(box).overflowY;
      if (
        (overflow === 'auto' || overflow === 'scroll') &&
        box.scrollHeight > box.clientHeight + 1
      ) {
        return box;
      }
    }
    return null;
  };
  const sections = [...menu.querySelectorAll('[role="group"]')].filter(drawn);
  return {
    menu: edges(menu),
    viewport: { width: globalThis.innerWidth, height: globalThis.innerHeight },
    sections: sections.map((section, index) => {
      section.setAttribute(mark, `section-${index}`);
      const header = doc.getElementById(section.getAttribute('aria-labelledby') ?? '');
      const rows = [...section.querySelectorAll('button')].filter(drawn);
      const headerBox = header ? header.getBoundingClientRect() : null;
      const firstRow = rows[0]?.getBoundingClientRect();
      // A band: the header, or a box around it that stops short of its rows, filled apart from
      // the menu. A divider: a drawn line under the header or between it and its first row.
      let banded = false;
      for (
        let box = header;
        box && box !== section.parentElement && !rows.some((row) => box.contains(row));
        box = box.parentElement
      ) {
        const fill = globalThis.getComputedStyle(box).backgroundColor;
        if (fill !== clear && fill !== menuFill) banded = true;
      }
      const lined = (element) => {
        const look = globalThis.getComputedStyle(element);
        return (
          (parseFloat(look.borderBottomWidth) > 0 && look.borderBottomStyle !== 'none') ||
          (parseFloat(look.borderTopWidth) > 0 && look.borderTopStyle !== 'none')
        );
      };
      const divided =
        headerBox !== null &&
        firstRow !== undefined &&
        ((parseFloat(globalThis.getComputedStyle(header).borderBottomWidth) > 0 &&
          globalThis.getComputedStyle(header).borderBottomStyle !== 'none') ||
          [...menu.querySelectorAll('*')].some((element) => {
            if (element === header || rows.some((row) => element.contains(row))) return false;
            const box = element.getBoundingClientRect();
            const between =
              box.top >= headerBox.bottom - samePx &&
              box.bottom <= firstRow.top + samePx &&
              box.width > 0;
            const filledLine =
              box.height > 0 &&
              box.height <= 2 &&
              globalThis.getComputedStyle(element).backgroundColor !== clear;
            return between && (lined(element) || filledLine);
          }));
      const lastScroll = rows.length > 0 ? scrollBox(rows.at(-1), menu.parentElement) : null;
      return {
        name: header?.textContent.trim() ?? '',
        box: edges(section),
        header: header ? { box: edges(header), type: type(header) } : null,
        rows: rows.map((row) => ({
          name: row.textContent.trim(),
          box: edges(row),
          type: type(textHolder(row))
        })),
        banded,
        divided,
        scroll: lastScroll
          ? {
              holdsHeader: header !== null && lastScroll.contains(header),
              insideSection: section.contains(lastScroll),
              holdsOtherSection: sections.some(
                (other) => other !== section && lastScroll.contains(other)
              )
            }
          : null
      };
    })
  };
};

/**
 * Runs in the page: scrolls the scroll box that holds the last row of the section marked
 * `section-<index>` to its end, and returns whether the header still shows on screen and the last
 * row now shows.
 */
const scrollSectionToEnd = ({ mark, index }) => {
  const doc = globalThis.document;
  const section = doc.querySelector(`[${mark}="section-${index}"]`);
  const header = doc.getElementById(section.getAttribute('aria-labelledby') ?? '');
  const rows = [...section.querySelectorAll('button')];
  for (let box = rows.at(-1).parentElement; box; box = box.parentElement) {
    const overflow = globalThis.getComputedStyle(box).overflowY;
    if ((overflow === 'auto' || overflow === 'scroll') && box.scrollHeight > box.clientHeight + 1) {
      box.scrollTop = box.scrollHeight;
      break;
    }
  }
  const showsAt = (element) => {
    const box = element.getBoundingClientRect();
    const x = box.left + box.width / 2;
    const y = box.top + box.height / 2;
    if (x < 0 || y < 0 || x > globalThis.innerWidth || y > globalThis.innerHeight) return false;
    const hit = doc.elementFromPoint(x, y);
    return Boolean(hit && (element.contains(hit) || hit.contains(element)));
  };
  return { headerShows: showsAt(header), lastRowShows: showsAt(rows.at(-1)) };
};

/** Whether a row's text shares the header's type style: weight, case, spacing, family and caps. */
const sameType = (header, row) =>
  ['weight', 'transform', 'spacing', 'family', 'variant'].every((key) => header[key] === row[key]);

/** Whether every row of a section shows inside both the screen and the menu. */
const allRowsShow = (section, menu, viewport) =>
  section.rows.every(
    ({ box }) =>
      box.top >= Math.max(0, menu.top) - SAME_PX &&
      box.bottom <= Math.min(viewport.height, menu.bottom) + SAME_PX
  );

test(
  'the Dashboard Downloads settings menu lays its sections side by side, scrolls each long one in its own column and sets its headers apart',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const width of WIDTHS) {
        const { context, page } = await openSettingsMenu(browser, width);
        try {
          const read = await page.evaluate(menuSections, {
            popup: POPUP,
            mark: MARK,
            samePx: SAME_PX
          });
          assert.ok(read, `${width} px: the card's settings button opened no menu`);
          const named = SECTION_KEYS.map((key) =>
            read.sections.find(({ name }) => name === t(key))
          );
          assert.ok(
            named.every(Boolean),
            `${width} px: the menu holds sections ${read.sections.map(({ name }) => name).join(', ')}, not Service and Client`
          );
          const where = `${width} px`;
          const { menu, viewport } = read;

          if (width >= SIDE_BY_SIDE_FROM_PX) {
            const [service, client] = named;
            const apart =
              service.box.right <= client.box.left + SAME_PX ||
              client.box.right <= service.box.left + SAME_PX;
            const level =
              Math.min(service.box.bottom, client.box.bottom) -
                Math.max(service.box.top, client.box.top) >
              0;
            if (!apart || !level) {
              wrong.push(
                `${where}: the Service section (${Math.round(service.box.left)}..${Math.round(service.box.right)}, ${Math.round(service.box.top)}..${Math.round(service.box.bottom)}) and the Client section (${Math.round(client.box.left)}..${Math.round(client.box.right)}, ${Math.round(client.box.top)}..${Math.round(client.box.bottom)}) are not side by side`
              );
            }
          }
          if (
            menu.left < -SAME_PX ||
            menu.top < -SAME_PX ||
            menu.right > viewport.width + SAME_PX ||
            menu.bottom > viewport.height + SAME_PX
          ) {
            wrong.push(
              `${where}: the menu spans ${Math.round(menu.left)}..${Math.round(menu.right)} x ${Math.round(menu.top)}..${Math.round(menu.bottom)}, off the ${viewport.width}x${viewport.height} screen`
            );
          }

          for (const [index, section] of read.sections.entries()) {
            const name = `${where}, ${section.name || `section ${index}`}`;
            if (!allRowsShow(section, menu, viewport)) {
              if (section.scroll === null) {
                wrong.push(`${name}: its rows run past the menu with no scroll box`);
              } else if (
                !section.scroll.insideSection ||
                section.scroll.holdsHeader ||
                section.scroll.holdsOtherSection
              ) {
                wrong.push(
                  `${name}: its rows scroll in a box that ${section.scroll.holdsOtherSection ? 'also scrolls another section' : 'is not its own column'}${section.scroll.holdsHeader ? ' and scrolls its header away with them' : ''}`
                );
              } else {
                const after = await page.evaluate(scrollSectionToEnd, { mark: MARK, index });
                if (!after.headerShows || !after.lastRowShows) {
                  wrong.push(
                    `${name}: scrolled to its end, ${after.headerShows ? '' : 'its header is out of view '}${after.lastRowShows ? '' : 'its last row is still hidden'}`
                  );
                }
              }
            }
            if (section.header === null) {
              wrong.push(`${name}: the section has no header`);
              continue;
            }
            const alike = section.rows.filter(({ type }) => sameType(section.header.type, type));
            if (alike.length > 0) {
              wrong.push(
                `${name}: the header's type style (weight ${section.header.type.weight}, case ${section.header.type.transform}, spacing ${section.header.type.spacing}) matches the row ${alike[0].name}`
              );
            }
            if (!section.banded && !section.divided) {
              wrong.push(`${name}: no band or divider sets the header apart from its rows`);
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `the Downloads card's settings menu does not lay out its sections apart:\n${wrong.join('\n')}`
      );
    })
);
