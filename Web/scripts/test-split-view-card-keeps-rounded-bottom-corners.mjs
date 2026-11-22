import assert from 'node:assert/strict';
import test from 'node:test';
import { adminName, answers, openClients, openUsers, showList } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, on the
// Users page and on Management > Clients, at 1440 by 900 and 390 by 844. It picks each pane that
// ends in a Save bar, scrolls the card's foot into view, and checks that every card on the page
// still draws its rounded bottom corners: nothing inside a card may paint over the pixel just inside
// a rounded corner, outside the curve, unless the card or a rounded box between them clips it there.
// Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const translate = translator('en');

/**
 * Runs in the page. Every visible card's rounded bottom corner, and each element inside it that
 * paints over the pixel just inside that corner, outside the card's curve, without the card or a
 * rounded box between them clipping it there.
 */
const squareCorners = () => {
  const document = globalThis.document;
  const px = (value) => parseFloat(value) || 0;
  const seen = (color) => {
    if (color === 'transparent') return false;
    const parts = color.match(/rgba?\(([^)]+)\)/);
    if (!parts) return true;
    const values = parts[1].split(/[\s,/]+/).filter(Boolean);
    return values.length < 4 || Number(values[3]) > 0;
  };
  const describe = (element) =>
    `<${element.tagName.toLowerCase()}${element.className ? ` class="${element.className}"` : ''}>`;
  // Whether the point lies inside the rounded box `rect` whose corner on `side` has radius r.
  const inside = (rect, side, radius, x, y) => {
    if (x <= rect.left || x >= rect.right || y <= rect.top || y >= rect.bottom) return false;
    const cx = side === 'right' ? rect.right - radius : rect.left + radius;
    const cy = rect.bottom - radius;
    const out = side === 'right' ? x > cx : x < cx;
    if (!out || y < cy || radius <= 0) return true;
    return (x - cx) ** 2 + (y - cy) ** 2 <= radius ** 2;
  };
  const found = [];
  const cards = [...document.querySelectorAll('.themed-card, .glass-card')].filter(
    (card) => card.getClientRects().length > 0
  );
  for (const card of cards) {
    const cardStyle = globalThis.getComputedStyle(card);
    const rect = card.getBoundingClientRect();
    for (const side of ['left', 'right']) {
      const corner = side === 'right' ? 'Right' : 'Left';
      const radius = px(cardStyle[`borderBottom${corner}Radius`]);
      const bottomBorder = px(cardStyle.borderBottomWidth);
      const sideBorder = px(cardStyle[`border${corner}Width`]);
      const innerRadius = radius - Math.max(bottomBorder, sideBorder);
      if (innerRadius < 2) continue;
      // The padding box, whose corner the card's inner curve rounds.
      const padding = {
        left: rect.left + px(cardStyle.borderLeftWidth),
        right: rect.right - px(cardStyle.borderRightWidth),
        top: rect.top + px(cardStyle.borderTopWidth),
        bottom: rect.bottom - bottomBorder
      };
      const x = side === 'right' ? padding.right - 0.5 : padding.left + 0.5;
      const y = padding.bottom - 0.5;
      const painters = [];
      for (const element of card.querySelectorAll('*')) {
        if (!element.checkVisibility({ opacityProperty: true, visibilityProperty: true })) continue;
        const style = globalThis.getComputedStyle(element);
        if (style.position === 'fixed') continue;
        const box = element.getBoundingClientRect();
        const ownRadius = px(style[`borderBottom${corner}Radius`]);
        if (!inside(box, side, ownRadius, x, y)) continue;
        const fill = seen(style.backgroundColor) ? style.backgroundColor : null;
        const image = style.backgroundImage !== 'none';
        const edge = ['Bottom', corner].find(
          (part) =>
            px(style[`border${part}Width`]) > 0 &&
            !['none', 'hidden'].includes(style[`border${part}Style`]) &&
            seen(style[`border${part}Color`])
        );
        if (!fill && !image && !edge) continue;
        // A box between the element and the card that clips on both axes with a rounded corner
        // covering the point, or the card itself clipping, keeps the curve.
        let clipped = false;
        for (let parent = element.parentElement; parent; parent = parent.parentElement) {
          const parentStyle = globalThis.getComputedStyle(parent);
          const clipsX = parentStyle.overflowX !== 'visible';
          const clipsY = parentStyle.overflowY !== 'visible';
          if (clipsX || clipsY) {
            const parentBox = parent.getBoundingClientRect();
            const inner = {
              left: parentBox.left + px(parentStyle.borderLeftWidth),
              right: parentBox.right - px(parentStyle.borderRightWidth),
              top: parentBox.top + px(parentStyle.borderTopWidth),
              bottom: parentBox.bottom - px(parentStyle.borderBottomWidth)
            };
            const parentRadius = Math.max(
              0,
              px(parentStyle[`borderBottom${corner}Radius`]) -
                Math.max(px(parentStyle.borderBottomWidth), px(parentStyle[`border${corner}Width`]))
            );
            const pastX = side === 'right' ? x >= inner.right : x <= inner.left;
            if ((clipsX && pastX) || (clipsY && y >= inner.bottom)) clipped = true;
            else if (clipsX && clipsY && !inside(inner, side, parentRadius, x, y)) clipped = true;
          }
          if (clipped || parent === card) break;
        }
        if (clipped) continue;
        painters.push(
          `${describe(element)} paints ` +
            (fill
              ? `its background ${fill}`
              : image
                ? 'its background image'
                : `its ${edge.toLowerCase()} border`) +
            ` there with its own radius ${ownRadius}px`
        );
      }
      if (painters.length > 0) {
        found.push(
          `${describe(card)} has a radius of ${radius}px and overflow ` +
            `${cardStyle.overflowX}/${cardStyle.overflowY}, but its bottom-${side} corner is ` +
            `square: at (${x}, ${y}), just inside the corner, ${painters.join('; ')}`
        );
      }
    }
  }
  return { width: globalThis.innerWidth, cards: cards.length, found };
};

/** Opens the app at `width` by 900 (390 by 844 on a phone), on the page `open` goes to. */
const openPage = (browser, width, open) =>
  open(browser, {
    width,
    language: 'en',
    stored: { 'management-active-section': 'clients' },
    route: server(answers())
  });

/** Picks the list row titled `title`, waits for its pane's Save bar and scrolls the card's foot in. */
const pickPane = async (page, title, filter) => {
  await showList(page, translate);
  if (filter) {
    await page
      .locator('.split-view .segmented-control-button', { hasText: filter })
      .first()
      .click();
    await page.evaluate(settle);
  }
  await page
    .locator('.split-view li > button', { has: page.getByText(title, { exact: true }) })
    .first()
    .click();
  await page.locator('.split-view-detail .save-bar').first().waitFor();
  await page.evaluate(() => {
    globalThis.document.querySelector('.split-view-card').scrollIntoView({ block: 'end' });
  });
  await page.evaluate(settle);
};

const pages = [
  {
    name: 'Users',
    open: openUsers,
    panes: [
      { title: translate('activeSessions.access.title') },
      { title: adminName, filter: translate('user.panes.list.filters.signedIn') }
    ]
  },
  {
    name: 'Clients',
    open: openClients,
    panes: [
      { title: translate('management.sections.clients.list.prefillTraffic') },
      { title: translate('management.sections.clients.list.hostnameLookup') },
      { title: 'uitest-desk' }
    ]
  }
];

test(
  'every card on the Users and Clients pages keeps its rounded bottom corners under a pane that ends in a Save bar',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const square = [];
      for (const { name, open, panes } of pages) {
        for (const width of [1440, 390]) {
          const { context, page } = await openPage(browser, width, open);
          try {
            for (const { title, filter } of panes) {
              await pickPane(page, title, filter);
              const measured = await page.evaluate(squareCorners);
              assert.equal(measured.width, width, `the ${name} page opens ${width} wide`);
              assert.ok(
                measured.cards > 0,
                `the ${name} page shows a card at ${width} wide with "${title}" picked`
              );
              square.push(
                ...measured.found.map(
                  (text) => `${name} page at ${width} wide, "${title}" pane: ${text}`
                )
              );
            }
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual(square, [], 'these cards draw a square bottom corner');
    })
);
