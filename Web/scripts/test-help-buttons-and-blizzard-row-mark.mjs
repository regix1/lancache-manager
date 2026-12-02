import assert from 'node:assert/strict';
import test from 'node:test';
import { contrastRatio } from './contrast.mjs';
import { NORMAL_ROWS, openDemo } from './downloads-demo.mjs';
import { dashboardServiceIcons, SERVICE_ICON_CLASSES } from './service-icons.mjs';
import { measureTaps, resize, showing, showTab } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// The built app (run `npm run build` first), filled by its own Demo Mode. On a phone every help
// "?" button of the Dashboard and the Downloads page takes taps across 44 px while it keeps the
// size it draws on a desktop; and the Dashboard Downloads card draws the Blizzard row icon as a
// square mark that fills its 20 px box with its strongest pixel at 3:1 or more on the card, in a
// dark and a light theme, and every row icon there at full color, its strongest pixel at 3:1 or
// more on the card. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose
// Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const PHONE = 390;
const DESKTOP = 1440;
const WIDTHS = [DESKTOP, PHONE];
const THEMES = ['dark-default', 'light-default'];
// The phone target floor, the row icon box, the non-text contrast floor, and how far a measure
// may stray.
const PHONE_TARGET_PX = 44;
const ICON_PX = 20;
const GRAPHIC_CONTRAST = 3;
const SAME_PX = 1;
const HELP_BUTTON = '.help-popover-trigger';
// Each page with help buttons, and what shows it has drawn.
const PAGES = [
  { tab: 'dashboard', shown: '.rdl-row' },
  { tab: 'downloads', shown: NORMAL_ROWS }
];
const ROWS = '.rdl-row';
/** The index in `SERVICE_ICON_CLASSES` of the icon `ServiceIcon` tints with `colorVar`. */
const iconOf = (colorVar) =>
  SERVICE_ICON_CLASSES.findIndex((classes) => classes.includes(`text-[var(${colorVar})]`));
// The Blizzard and Xbox icons, found by each service's color key. The Xbox color of the dark
// default theme reaches 2.74:1 at full color, a theme default the report carries, so in that
// theme the Xbox icon is held only to full color.
const BLIZZARD = iconOf('--theme-blizzard');
const XBOX = iconOf('--theme-xbox');
const XBOX_COLOR_THEME = 'dark-default';
// The band of card ground read around the icon, in px.
const RING_PX = 3;
// How many times to open Demo Mode for a card that draws a Blizzard row.
const DEMO_TRIES = 5;

/**
 * Runs in the page: the `index`-th drawn service icon of the rows `rows` match (its class list
 * one of `iconClasses`), scrolled into view, as the index of its class list, the opacity it draws
 * at (its own and every ancestor's up to its row, multiplied) and its viewport box; `null` past
 * the last icon.
 */
const rowIcon = ({ rows, iconClasses, index }) => {
  const icons = [...globalThis.document.querySelectorAll(`${rows} svg`)]
    .map((icon) => ({
      icon,
      service: iconClasses.findIndex((classes) =>
        classes.every((token) => icon.classList.contains(token))
      )
    }))
    .filter(({ icon, service }) => service >= 0 && icon.getBoundingClientRect().height > 0);
  if (index >= icons.length) return null;
  const { icon, service } = icons[index];
  icon.scrollIntoView({ block: 'center', inline: 'nearest' });
  let opacity = 1;
  for (let element = icon; element && !element.matches(rows); element = element.parentElement) {
    opacity *= parseFloat(globalThis.getComputedStyle(element).opacity);
  }
  const box = icon.getBoundingClientRect();
  return {
    service,
    opacity: Math.round(opacity * 100) / 100,
    x: box.left,
    y: box.top,
    width: box.width,
    height: box.height
  };
};

/**
 * Every drawn service icon of the Dashboard Downloads card rows, as `rowIcon` reads it, with the
 * contrast of its strongest pixel on the card around it (`strongestPixel`).
 */
const rowIconsOnCard = async (page) => {
  // The pointer rests off the rows, so no row draws its hover ground behind an icon.
  await page.mouse.move(0, 0);
  const icons = [];
  for (let index = 0; ; index += 1) {
    const icon = await page.evaluate(rowIcon, {
      rows: ROWS,
      iconClasses: SERVICE_ICON_CLASSES,
      index
    });
    if (!icon) return icons;
    await page.evaluate(settle);
    const clip = {
      x: Math.floor(icon.x) - RING_PX,
      y: Math.floor(icon.y) - RING_PX,
      width: Math.ceil(icon.width) + 2 * RING_PX,
      height: Math.ceil(icon.height) + 2 * RING_PX
    };
    const shot = (await page.screenshot({ clip })).toString('base64');
    icons.push({ ...icon, ...(await strongestPixel(page, { shot, ring: RING_PX })) });
  }
};

/**
 * Decodes the PNG `shot` of the icon with a `ring` px band of card around it in the page (Node has
 * no PNG decoder here), takes the band's most common color as the card, and returns the WCAG
 * contrast of the icon pixel that stands out most from it.
 */
const strongestPixel = async (page, { shot, ring }) => {
  const { card, inner } = await page.evaluate(
    async ({ png, band }) => {
      const image = new globalThis.Image();
      image.src = `data:image/png;base64,${png}`;
      await image.decode();
      const canvas = globalThis.document.createElement('canvas');
      canvas.width = image.width;
      canvas.height = image.height;
      const drawing = canvas.getContext('2d');
      drawing.drawImage(image, 0, 0);
      const pixels = drawing.getImageData(0, 0, image.width, image.height).data;
      const counts = new Map();
      const inside = [];
      for (let y = 0; y < image.height; y += 1) {
        for (let x = 0; x < image.width; x += 1) {
          const at = (y * image.width + x) * 4;
          const rgb = [pixels[at], pixels[at + 1], pixels[at + 2]];
          if (x >= band && y >= band && x < image.width - band && y < image.height - band) {
            inside.push(rgb);
          } else {
            const key = rgb.join(',');
            counts.set(key, (counts.get(key) ?? 0) + 1);
          }
        }
      }
      return {
        card: [...counts.entries()]
          .sort((a, b) => b[1] - a[1])[0][0]
          .split(',')
          .map(Number),
        inner: inside
      };
    },
    { png: shot, band: ring }
  );
  const color = ([r, g, b]) => ({ r, g, b });
  // Rounding keeps order, so the highest rounded ratio is the rounded highest ratio.
  const ratio = Math.max(1, ...inner.map((rgb) => contrastRatio(color(rgb), color(card))));
  return { ratio, card: `rgb(${card.join(', ')})` };
};

test(
  'on a phone every Dashboard and Downloads page help button takes taps across 44 px and keeps its drawn size',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const { tab, shown } of PAGES) {
        const { context, page } = await openDemo(browser, { width: DESKTOP });
        try {
          assert.ok(
            await showTab(page, tab, showing(page, shown)),
            `the ${tab} page did not show in Demo Mode`
          );
          const desktop = await measureTaps(page.locator(HELP_BUTTON));
          assert.ok(desktop.length > 0, `${DESKTOP} px: the ${tab} page drew no help button`);
          const desktopHeight = Math.max(...desktop.map(({ drawn }) => drawn));
          await resize(page, PHONE);
          const phone = await measureTaps(page.locator(HELP_BUTTON));
          assert.ok(phone.length > 0, `${PHONE} px: the ${tab} page drew no help button`);
          for (const { name, drawn, taps } of phone) {
            if (taps < PHONE_TARGET_PX - 0.5) {
              wrong.push(
                `${tab}, ${PHONE} px: the help button "${name}" is ${drawn} px tall and takes taps across only ${taps} px`
              );
            }
            if (drawn > desktopHeight + SAME_PX) {
              wrong.push(
                `${tab}, ${PHONE} px: the help button "${name}" draws ${drawn} px tall, not its ${desktopHeight} px desktop size`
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
        `help buttons under the ${PHONE_TARGET_PX} px phone target:\n${wrong.join('\n')}`
      );
    })
);

test(
  'the Dashboard Downloads card draws the Blizzard row icon as a square mark at 3:1 on the card in dark and light themes',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      assert.ok(BLIZZARD >= 0, 'ServiceIcon gives no icon the Blizzard color');
      const wrong = [];
      for (const theme of THEMES) {
        for (const width of WIDTHS) {
          const where = `${theme}, ${width} px`;
          // Demo Mode draws its downloads at random, so a Blizzard row is not on the card every
          // time: open it again, a few times at most, until one is.
          let opened;
          let blizzard = [];
          for (let attempt = 0; attempt < DEMO_TRIES && blizzard.length === 0; attempt += 1) {
            if (opened) await opened.context.close();
            opened = await openDemo(browser, { width, theme });
            const icons = await dashboardServiceIcons(opened.page);
            blizzard = icons.filter(({ service }) => service === BLIZZARD);
          }
          const { context, page } = opened;
          try {
            assert.ok(blizzard.length > 0, `${where}: the card drew no Blizzard row`);
            const near = (a, b) => Math.abs(a - b) <= SAME_PX;
            for (const { markWidth, markHeight } of blizzard) {
              if (!near(markWidth, ICON_PX) || !near(markHeight, ICON_PX)) {
                wrong.push(
                  `${where}: the Blizzard mark draws ${markWidth} x ${markHeight} px, not a ${ICON_PX} px square`
                );
              }
            }
            const [{ ratio, card }] = (await rowIconsOnCard(page)).filter(
              ({ service }) => service === BLIZZARD
            );
            if (ratio < GRAPHIC_CONTRAST) {
              wrong.push(
                `${where}: the Blizzard mark's strongest pixel is ${ratio}:1 on the card (${card}), under ${GRAPHIC_CONTRAST}:1`
              );
            }
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `the Blizzard row icon does not read in its 20 px box:\n${wrong.join('\n')}`
      );
    })
);

test(
  'every Dashboard Downloads row icon draws at full color with its strongest pixel at 3:1 on the card in dark and light themes',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      assert.ok(XBOX >= 0, 'ServiceIcon gives no icon the Xbox color');
      const wrong = [];
      for (const theme of THEMES) {
        for (const width of WIDTHS) {
          const where = `${theme}, ${width} px`;
          const { context, page } = await openDemo(browser, { width, theme });
          try {
            await dashboardServiceIcons(page);
            const icons = await rowIconsOnCard(page);
            assert.ok(icons.length > 0, `${where}: the card drew no row icon`);
            for (const { service, opacity, ratio, card } of icons) {
              const icon = `the icon of class list ${SERVICE_ICON_CLASSES[service].join(' ')}`;
              if (opacity < 1) {
                wrong.push(`${where}: ${icon} draws at opacity ${opacity}, not full color`);
              }
              const colorHeld = !(service === XBOX && theme === XBOX_COLOR_THEME);
              if (colorHeld && ratio < GRAPHIC_CONTRAST) {
                wrong.push(
                  `${where}: ${icon} has its strongest pixel at ${ratio}:1 on the card (${card}), under ${GRAPHIC_CONTRAST}:1`
                );
              }
            }
          } finally {
            await context.close();
          }
        }
      }
      const lines = [...new Set(wrong)];
      assert.deepEqual(
        lines,
        [],
        `Dashboard Downloads row icons not at full color and 3:1:\n${lines.join('\n')}`
      );
    })
);
