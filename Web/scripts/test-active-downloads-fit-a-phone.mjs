import assert from 'node:assert/strict';
import {
  client,
  game,
  iso,
  openActiveDownloads,
  runningEvent,
  snapshot,
  source
} from './live-refetch-harness.mjs';
import { browserTest, settle } from './transpile-module.mjs';

// Downloads > Active of the built app on a phone. At 320 px, with one download running, with and
// without an event, whose frame leaves the page less room, nothing on it is wider than the window:
// the Refresh button once hung outside, and the whole page scrolled sideways. And its two view
// buttons, each with a count of two digits, stay inside their row. Needs a build and
// `PLAYWRIGHT_PATH`.

const VIEW = '.active-downloads-view';

/**
 * Runs in the page: the drawn parts of `view` that pass a side of the window, and the page's own
 * width when it is wider. The page clips what passes its side, so the body's width is read.
 */
const pastTheWindow = (view) => {
  const { body } = globalThis.document;
  const isPast = ({ left, right, width }) =>
    width > 0 && (left < -0.5 || right > globalThis.innerWidth + 0.5);
  const parts = [...globalThis.document.querySelectorAll(`${view} *`)]
    .map((part) => ({ part, box: part.getBoundingClientRect() }))
    .filter(({ box }) => isPast(box))
    .map(
      ({ part, box }) =>
        `${part.textContent.trim().slice(0, 40)} (${part.tagName.toLowerCase()}) spans ` +
        `${Math.round(box.left)} to ${Math.round(box.right)} px`
    );
  return body.scrollWidth > globalThis.innerWidth
    ? [...parts, `the page is ${body.scrollWidth} px wide`]
    : parts;
};

for (const [when, events] of [
  ['without an event', []],
  ['during an event', [runningEvent]]
])
  browserTest(`at 320 px Downloads > Active fits the window ${when}`, async (browser) => {
    const past = [];
    for (const language of ['en', 'zh']) {
      const speeds = snapshot({ activeUntilUtc: iso(3600) });
      const { context, page } = await openActiveDownloads(browser, {
        width: 320,
        language,
        speeds,
        events
      });
      try {
        await page.locator(`${VIEW} .download-item`).waitFor();
        await page.evaluate(settle);
        assert.equal(await page.evaluate(() => globalThis.innerWidth), 320);
        assert.equal(await page.locator('.event-frame-wrapper').count(), events.length, 'frames');
        const parts = await page.evaluate(pastTheWindow, VIEW);
        past.push(...parts.map((part) => `${language}: ${part}`));
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(past, [], past.join('\n'));
  });

browserTest('during an event the Games and Clients buttons stay in their row', async (browser) => {
  const activeUntilUtc = iso(3600);
  // Twelve downloads, so that both counts have two digits.
  const hosts = Array.from({ length: 12 }, (_, index) => `10.0.0.${index + 1}`);
  const speeds = snapshot({
    gameSpeeds: hosts.map((clientIp) =>
      game({
        key: `steam|${clientIp}|app:730`,
        clientIp,
        activeUntilUtc,
        sources: [source({ activeUntilUtc })]
      })
    ),
    clientSpeeds: hosts.map((clientIp) => client({ clientIp, activeUntilUtc }))
  });
  const past = [];
  for (const width of [320, 340, 360]) {
    const { context, page } = await openActiveDownloads(browser, {
      width,
      language: 'en',
      speeds,
      events: [runningEvent]
    });
    try {
      const row = page.locator('.view-toggle-row');
      await row.getByRole('radio', { name: /12/ }).last().waitFor();
      await page.evaluate(settle);
      const edges = await row.evaluate((element) => ({
        row: element.getBoundingClientRect().right,
        buttons: Math.max(
          ...[...element.querySelectorAll('[role="radio"]')].map(
            (button) => button.getBoundingClientRect().right
          )
        )
      }));
      if (edges.buttons > edges.row + 0.5)
        past.push(
          `${width} px: the buttons end at ${edges.buttons} px, the row at ${edges.row} px`
        );
    } finally {
      await context.close();
    }
  }
  assert.deepEqual(past, [], past.join('\n'));
});
