import assert from 'node:assert/strict';
import { dialogButtonBoxes } from './dialog-button-boxes.mjs';
import { CARD as DOWNLOADS_CARD, GEAR } from './downloads-demo.mjs';
import { runningEvent } from './live-refetch-harness.mjs';
import { LIVE, whileRunning } from './loading-pieces-harness.mjs';
import { BODY as ANALYTICS_BODY, CARD as ANALYTICS_CARD } from './service-analytics-page.mjs';
import { readStatusCheckText } from './status-check-page.mjs';
import {
  detail,
  onPhones,
  openUsers,
  pickOption,
  pickRow,
  POPUP,
  readCutText,
  rectsOverlap,
  withGuest
} from './tab-page.mjs';
import { browserTest, server, settle } from './transpile-module.mjs';

// Six places of the built app (run `npm run build` first) on a phone, at 320 and 390 px, in English
// and Chinese: the buttons of the Edit Event dialog, the "Time formats" menu on Users, the column
// labels of the Clients cards, the event count beside a day's number in the calendar, the service
// names in Service Analytics while an event runs, and a long client name in the settings menu of the
// Dashboard's Downloads card. Each check reads where
// the words and buttons are drawn, not how they are laid out. Runs only with PLAYWRIGHT_PATH set to
// a playwright-core install whose Chromium is downloaded.

// The least room, in px, between two texts on one line: about the width of a space, so the end of
// one label does not read as the start of the next.
const WORD_GAP_PX = 4;
const LONG_CLIENT = 'harbor-gaming-tower-02';

browserTest('every button of the Edit Event dialog lies inside the dialog', (browser) => {
  // The event's bar in the calendar; a running event's name also stands on the frame of every page.
  const bar = '.event-span';
  return onPhones(browser, {
    target: { route: server(whileRunning([runningEvent])), tab: 'events', shown: bar },
    read: async (page, translate) => {
      await page.locator(bar).first().click();
      const boxes = await dialogButtonBoxes(page);
      for (const key of ['delete', 'saveChanges']) {
        const label = translate(`events.modal.actions.${key}`);
        assert.ok(boxes[label], `the dialog draws no "${label}" button`);
      }
      const dialog = await page.locator('[role="dialog"]').evaluate((element) => {
        const { left, right } = element.getBoundingClientRect();
        return { left, right };
      });
      const buttons = Object.entries(boxes).map(([label, [left, top, width, height]]) => ({
        label,
        box: { left, top, right: left + width, bottom: top + height }
      }));
      const outside = buttons
        .filter(({ box }) => box.left < dialog.left - 1 || box.right > dialog.right + 1)
        .map(
          ({ label, box }) =>
            `"${label}" spans ${box.left} to ${box.right} px, the dialog ends at ${Math.round(dialog.right)} px`
        );
      const covered = buttons.flatMap((first, index) =>
        buttons
          .slice(index + 1)
          .filter((second) => rectsOverlap(first.box, second.box))
          .map((second) => `"${first.label}" and "${second.label}" lie over each other`)
      );
      // A button squeezed to fit would leave its label outside or hidden.
      const squeezed = await page
        .locator('[role="dialog"] button')
        .evaluateAll((drawn) =>
          drawn
            .filter((button) => button.scrollWidth > button.clientWidth + 1)
            .map((button) => `the label "${button.textContent.trim()}" is wider than its button`)
        );
      return [...outside, ...covered, ...squeezed];
    }
  });
});

for (const [pane, title] of [
  ['Guest access', 'activeSessions.access.title'],
  ['a guest session', 'activeSessions.filters.guest']
])
  browserTest(`the Time formats menu of ${pane} lies inside the window`, (browser) =>
    onPhones(browser, {
      open: openUsers,
      target: { route: server(withGuest()) },
      read: async (page, translate) => {
        await pickRow(page, translate, translate(title));
        const trigger = detail(page).locator('.msd-trigger');
        assert.equal(await trigger.count(), 1, 'the pane draws one Time formats button');
        const pageWidth = () => page.evaluate(() => globalThis.document.body.scrollWidth);
        const before = await pageWidth();
        await trigger.click();
        const menu = page.locator('.msd-dropdown');
        await menu.waitFor();
        await page.evaluate(settle);
        const { left, right, innerWidth } = await menu.evaluate((element) => {
          const box = element.getBoundingClientRect();
          return { left: box.left, right: box.right, innerWidth: globalThis.innerWidth };
        });
        const after = await pageWidth();
        const { cut, sideways } = await page.evaluate(readCutText, { frame: '.msd-dropdown' });
        return [
          ...(left < 0 || right > innerWidth
            ? [`the menu spans ${Math.round(left)} to ${Math.round(right)} px`]
            : []),
          ...(sideways || after > Math.max(before, innerWidth)
            ? ['the open menu lets the page be pushed sideways']
            : []),
          ...cut
        ];
      }
    })
  );

/**
 * Runs in the page: each cell of the first client card that has a cell beside it on its line, with
 * where its text ends and where that cell starts. A label the style sheet draws has no text of its
 * own to measure, so the end is read from how far the cell's content reaches.
 */
const cellsBeside = (card) => {
  const cells = [...globalThis.document.querySelector(card).children].map((cell) => ({
    label: cell.getAttribute('data-label') ?? cell.textContent.trim(),
    box: cell.getBoundingClientRect(),
    end: cell.getBoundingClientRect().left + cell.scrollWidth
  }));
  return cells.flatMap(({ label, box, end }) => {
    const next = cells.find(
      (other) =>
        other.box.left > box.left &&
        other.box.top < box.bottom - 1 &&
        other.box.bottom > box.top + 1
    );
    return next ? [{ label, end, next: next.label, start: next.box.left }] : [];
  });
};

for (const [when, events] of [
  ['without an event', []],
  ['while an event runs', [runningEvent]]
])
  browserTest(`no label of a client card runs into the next one ${when}`, (browser) => {
    const card = '.clients-grid:not(.clients-grid--header)';
    return onPhones(browser, {
      target: { stored: LIVE, route: server(whileRunning(events)), tab: 'clients', shown: card },
      read: async (page, translate) => {
        assert.equal(await page.locator('.event-frame-wrapper').count(), events.length, 'frames');
        const text = await page
          .locator(card)
          .first()
          .evaluate((element) => element.innerHTML);
        for (const key of ['totalDownloads', 'totalData']) {
          assert.ok(text.includes(translate(`clients.table.${key}`)), `the card names ${key}`);
        }
        const cells = await page.evaluate(cellsBeside, card);
        return cells
          .filter(({ end, start }) => end > start - WORD_GAP_PX)
          .map(
            ({ label, end, next, start }) =>
              `"${label}" ends at ${Math.round(end)} px, "${next}" starts at ${Math.round(start)} px`
          );
      }
    });
  });

/**
 * Runs in the page: each event count drawn in the calendar, its text and box, with the boxes of its
 * day's number and of every event bar, and how far the count reaches past the sides of the boxes
 * around it that hide what passes them.
 */
const dayCounts = (counts) => {
  const document = globalThis.document;
  const edges = (element) => {
    const { left, top, right, bottom } = element.getBoundingClientRect();
    return { left, top, right, bottom };
  };
  return counts.map((count) => {
    const box = edges(count);
    let hidden = Math.max(0, count.scrollWidth - count.clientWidth);
    for (let around = count.parentElement; around; around = around.parentElement) {
      const { overflowX, overflowY } = globalThis.getComputedStyle(around);
      const side = edges(around);
      if (overflowX !== 'visible')
        hidden = Math.max(hidden, box.right - side.right, side.left - box.left);
      if (overflowY !== 'visible')
        hidden = Math.max(hidden, box.bottom - side.bottom, side.top - box.top);
    }
    const number = count.closest('.calendar-day').querySelector('.calendar-day-number');
    return {
      text: count.textContent.trim(),
      box,
      hidden,
      others: [number, ...document.querySelectorAll('.event-span')].map(edges)
    };
  });
};

for (const [beside, stored] of [
  ['', {}],
  [
    ' beside week numbers',
    { lancache_calendar_settings: JSON.stringify({ showWeekNumbers: true }) }
  ]
])
  // A count of one digit is a badge; past five events it is a button that opens the day's list.
  for (const total of [1, 12])
    browserTest(`on Events today's count of ${total} is drawn whole${beside}`, (browser) => {
      const events = Array.from({ length: total }, (_, index) => ({
        ...runningEvent,
        id: index + 1
      }));
      return onPhones(browser, {
        target: {
          stored,
          route: server(whileRunning(events)),
          tab: 'events',
          shown: '.calendar-day .badge-count'
        },
        read: async (page) => {
          const counts = await page.locator('.calendar-day .badge-count').evaluateAll(dayCounts);
          assert.ok(
            counts.some(({ text }) => text === String(total)),
            `today shows its count of ${total}`
          );
          return counts.flatMap(({ text, box, hidden, others }) => [
            ...(hidden > 1 ? [`${hidden.toFixed(1)} px of the count "${text}" are hidden`] : []),
            ...(others.some((other) => rectsOverlap(box, other))
              ? [`the count "${text}" lies over the day's number or an event`]
              : [])
          ]);
        }
      });
    });

browserTest('while an event runs Service Analytics breaks and cuts no service name', (browser) =>
  onPhones(browser, {
    target: {
      stored: LIVE,
      route: server(whileRunning([runningEvent])),
      tab: 'dashboard',
      shown: `.event-frame-wrapper ${ANALYTICS_BODY} .legend-name`
    },
    read: async (page, translate) => {
      const problems = [];
      // Compare draws the same names beside its bars.
      for (const view of ['service', 'hitRatio']) {
        const name = translate(`dashboard.serviceAnalytics.tabs.${view}`);
        await pickOption(
          page,
          page.locator(`${ANALYTICS_CARD} .ed-trigger`).locator('visible=true').first(),
          name
        );
        const { seen, clipped, broken } = await page.evaluate(readStatusCheckText, ANALYTICS_BODY);
        for (const service of ['Steam', 'Epic Games', 'Blizzard', 'Origin']) {
          assert.ok(seen.includes(service), `${name} names ${service}`);
        }
        problems.push(
          ...broken.map((word) => `${name}: the word ${word} splits across two lines`),
          ...clipped.map((text) => `${name}: "${text}" is cut off`)
        );
      }
      return problems;
    }
  })
);

browserTest(
  "a long client name in the Downloads card's settings menu ends inside its row or in an ellipsis",
  (browser) => {
    const answers = whileRunning([]);
    answers['/api/client-groups'][0].nickname = LONG_CLIENT;
    answers['/api/dashboard/batch'].clientOptions = answers['/api/client-groups'][0].memberIps;
    return onPhones(browser, {
      target: {
        stored: LIVE,
        route: server(answers),
        tab: 'dashboard',
        shown: `${DOWNLOADS_CARD} .rdl-row`
      },
      read: async (page) => {
        await page.locator(GEAR).first().click();
        const menu = page.locator(POPUP).first();
        await menu.getByText(LONG_CLIENT, { exact: true }).waitFor();
        await page.evaluate(settle);
        const { cut } = await page.evaluate(readCutText, {
          frame: POPUP.split(', ')
            .map((popup) => `${popup} button`)
            .join(', ')
        });
        return cut;
      }
    });
  }
);
