import assert from 'node:assert/strict';
import { openDemo } from './downloads-demo.mjs';
import { resize, showCardTab, showing, showTab } from './tab-page.mjs';

// The Service Analytics card on the Dashboard of the built app, filled by the app's own Demo Mode,
// for the browser tests that read it.

export const CARD = '.service-chart-panel';
export const HEADER = `${CARD} .service-analytics-header`;
export const BODY = `${CARD} .service-analytics-body`;

/** Opens the Dashboard in Demo Mode at 1440 px and waits for the Service Analytics card. */
export const openDashboard = async (browser) => {
  const opened = await openDemo(browser, { width: 1440 });
  assert.ok(
    await showTab(opened.page, 'dashboard', showing(opened.page, BODY)),
    'the Dashboard never drew the Service Analytics card'
  );
  return opened;
};

/** Shows the view whose tab label key is `key`, by its tab strip at 1440 px. */
export const showView = async (page, key) => {
  await resize(page, 1440);
  await showCardTab(page, CARD, `dashboard.serviceAnalytics.tabs.${key}`);
};

/**
 * Runs in the page: each legend row's name as a reader sees it, whether it is cut or broken
 * mid-word, its dot fill, and its figures as a reader sees them with whether they are cut or
 * pushed out of the row.
 */
export const legendRows = ({ body }) => {
  const doc = globalThis.document;
  const region = [...doc.querySelectorAll(body)].find(
    (element) => element.getBoundingClientRect().height > 0
  );
  // The fill the theme gives the games past the colored ones.
  const probe = doc.createElement('div');
  probe.style.background = 'var(--theme-game-other)';
  region.append(probe);
  const otherFill = globalThis.getComputedStyle(probe).backgroundColor;
  probe.remove();
  const hasBrokenWord = (element) => {
    const walker = doc.createTreeWalker(element, globalThis.NodeFilter.SHOW_TEXT);
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      const value = node.textContent;
      if (!value || value.trim() === '') continue;
      let offset = 0;
      for (const part of value.split(/(\s+|-)/)) {
        if (part.trim() !== '' && part !== '-') {
          const range = doc.createRange();
          range.setStart(node, offset);
          range.setEnd(node, offset + part.length);
          const rects = [...range.getClientRects()].filter(
            (rect) => rect.width > 0 && rect.height > 0
          );
          if (rects.length > 1) {
            const tops = rects.map((rect) => rect.top);
            if (Math.max(...tops) - Math.min(...tops) > 2) return true;
          }
        }
        offset += part.length;
      }
    }
    return false;
  };
  return {
    otherFill,
    rows: [...(region?.querySelectorAll('.legend-item') ?? [])].map((row) => {
      const name = row.querySelector('.legend-name');
      const figures = row.querySelector('.legend-figures');
      const figuresBox = figures.getBoundingClientRect();
      return {
        name: name.innerText.trim(),
        cut: name.scrollWidth > name.clientWidth + 1 || hasBrokenWord(name),
        fill: globalThis.getComputedStyle(row.querySelector('.legend-dot')).backgroundColor,
        figures: figures.innerText.replace(/\s+/g, ' ').trim(),
        figuresCut:
          figuresBox.width < 1 ||
          figures.scrollWidth > figures.clientWidth + 1 ||
          figuresBox.right > row.getBoundingClientRect().right + 1
      };
    })
  };
};
