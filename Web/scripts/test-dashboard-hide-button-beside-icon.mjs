import assert from 'node:assert/strict';
import test from 'node:test';
import { runningEvent } from './live-refetch-harness.mjs';
import { answers, openTab } from './tab-page.mjs';
import { server, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked. On a
// phone the button that hides a dashboard card is always drawn, so it stands beside the card's
// icon box and never over it, the title or the title's help button, also while the frame of a
// running event makes the cards narrower. Runs only with PLAYWRIGHT_PATH set to a playwright-core
// install whose Chromium is downloaded.

/** Runs in the page: the parts of each stat card that its hide button, labeled `label`, lies over. */
const coveredParts = (label) =>
  [...globalThis.document.querySelectorAll('[data-card-key]')].flatMap((card) => {
    const buttons = [...card.querySelectorAll('button')];
    const hide = buttons.find((button) => button.getAttribute('aria-label') === label);
    const box = hide.getBoundingClientRect();
    return [
      ...card.querySelectorAll('.stat-card-icon, .dash-card-title'),
      ...buttons.filter((button) => button !== hide)
    ]
      .filter((part) => {
        const rect = part.getBoundingClientRect();
        return (
          Math.min(box.right, rect.right) - Math.max(box.left, rect.left) > 0.5 &&
          Math.min(box.bottom, rect.bottom) - Math.max(box.top, rect.top) > 0.5
        );
      })
      .map((part) => `${card.dataset.cardKey}: ${part.className}`);
  });

test(
  'on a phone the button that hides a dashboard card covers no other part of the card',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const covered = [];
      for (const language of ['en', 'zh']) {
        const label = translator(language)('tooltips.hideThisCard');
        for (const width of [320, 390]) {
          for (const [when, events, frame] of [
            ['no event', [], ''],
            ['an event runs', [runningEvent], '.event-frame-wrapper ']
          ]) {
            const { context, page } = await openTab(browser, {
              width,
              language,
              route: server({
                ...answers(),
                '/api/events': events,
                '/api/events/active': events
              }),
              tab: 'dashboard',
              shown: `${frame}[data-card-key] .stat-card-icon`
            });
            try {
              const parts = await page.evaluate(coveredParts, label);
              covered.push(...parts.map((part) => `${language}, ${width} px, ${when}: ${part}`));
            } finally {
              await context.close();
            }
          }
        }
      }
      assert.deepEqual(covered, [], 'the hide button lies over a part of its card');
    })
);
