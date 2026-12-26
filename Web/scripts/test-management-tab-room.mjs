import assert from 'node:assert/strict';
import test from 'node:test';
import { SEARCH_ROW } from './downloads-demo.mjs';
import { openCodeStep } from './integration-sign-in-page.mjs';
import { downloadsRoute, eventRow, grafanaAnswers, runningEvent } from './live-refetch-harness.mjs';
import { heldRoute, under } from './loading-pieces-harness.mjs';
import { session, steamHubRoute } from './prefill-page.mjs';
import { VIEWS } from './retry-card.mjs';
import {
  answers as signedIn,
  expandAll,
  managementCard,
  openTab,
  sectionIds
} from './tab-page.mjs';
import { browserTest, server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium at 390 by 844 with every API answer
// faked, on the Management page, in English and in Chinese. Every phone section tab, found by its
// id, must leave at least 12 px between its edges and its icon and label. At 320 px, where a button
// is too narrow for its padding, the icon still keeps its width; so do the icons of other rows
// whose text is wider than the phone. From 320 to 390 px the section tabs and the Downloads buttons
// also hold their icon and label inside their padding. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const minimumRoom = 12;

const answers = {
  '/api/system/config': {
    cachePath: '/cache',
    logsPath: '/logs',
    dataPath: '/data',
    cacheDeleteMode: 'preserve',
    steamAuthMode: 'anonymous',
    timeZone: 'UTC',
    cacheWritable: true,
    logsWritable: true,
    dataSources: [
      {
        name: 'default',
        cachePath: '/cache',
        logsPath: '/logs',
        cacheWritable: true,
        logsWritable: true,
        enabled: true
      }
    ]
  },
  '/api/auth/status': {
    isAuthenticated: true,
    sessionType: 'admin',
    sessionId: 'session',
    authenticationSetupRequired: false,
    guestAccessEnabled: false,
    guestDurationHours: 6,
    authenticationEnabled: false
  },
  '/api/system/setup': {
    isCompleted: true,
    hasProcessedLogs: true,
    needsPostgresCredentials: false,
    accountExists: true,
    mainAdminRecoveryAvailable: false,
    currentSetupStep: null,
    dataSourceChoice: null,
    completedPlatforms: null,
    mode: 'embedded'
  },
  '/api/stats/exclusions': { ips: [], rules: [] }
};

/**
 * Runs in the page. For the phone tab of each id, the room between the button's left edge and its
 * icon and between its label and the button's right edge, in CSS pixels.
 */
const tabRoom = (ids) =>
  ids.map((id) => {
    const button = globalThis.document.querySelector(`#tab-${id}.management-nav-tab--mobile`);
    const box = button.getBoundingClientRect();
    const icon = button.querySelector('svg').getBoundingClientRect();
    const label = button.querySelector('span').getBoundingClientRect();
    return {
      id,
      left: Math.round((icon.left - box.left) * 10) / 10,
      right: Math.round((box.right - label.right) * 10) / 10
    };
  });

test(
  'at 390 px every Management section tab leaves at least 12 px beside its icon and label, in English and Chinese',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const cramped = [];
      for (const language of ['en', 'zh']) {
        const { context, page } = await openTab(browser, {
          width: 390,
          language,
          stored: { 'management-active-section': 'settings' },
          route: server(answers),
          tab: 'management',
          shown: '.management-nav-container'
        });
        try {
          assert.equal(await page.evaluate(() => globalThis.innerWidth), 390);
          for (const room of await page.evaluate(tabRoom, sectionIds)) {
            if (room.left < minimumRoom || room.right < minimumRoom) {
              cramped.push(`${language} ${room.id}: ${room.left} px left, ${room.right} px right`);
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(cramped, [], 'a phone Management tab has under 12 px beside its content');
    })
);

/**
 * Runs in the page: how many of `icons` are drawn, and each one that is narrower than it is high or
 * crosses an edge of the row it stands in. The size is the computed one around the middle of the
 * icon's box, since the box of a turning icon changes with its angle and its middle does not.
 */
const squeezedIcons = (icons) => {
  const drawn = icons.filter((icon) => icon.getBoundingClientRect().height > 0);
  const wrong = drawn.flatMap((icon) => {
    const style = globalThis.getComputedStyle(icon);
    const [width, height] = [parseFloat(style.width), parseFloat(style.height)];
    const row = icon.parentElement;
    const [box, own] = [row.getBoundingClientRect(), icon.getBoundingClientRect()];
    const middle = (own.left + own.right) / 2;
    const inside = middle - width / 2 > box.left - 1 && middle + width / 2 < box.right + 1;
    const name = row.getAttribute('aria-label') ?? row.textContent.trim().slice(0, 40);
    return width > height - 0.1 && inside
      ? []
      : [`${name}: ${width.toFixed(1)} px wide, ${height} px high`];
  });
  return { count: drawn.length, wrong };
};

const events = { '/api/events': [runningEvent], '/api/events/active': [runningEvent] };
const longNamed = { ...runningEvent, name: 'Harbor LAN and the long winter weekend' };
const LISTED = '.event-list-row .lucide-clock';
const TITLE_ICON = '[role="dialog"] .lucide-calendar-days';
const LOGIN_TILE = '.w-10.h-10:has(> .lucide-log-in)';
const PAGE_BUTTONS = '.skeleton-shimmer.h-9.w-9';
const logRemoval = VIEWS['Log Removal'];
const logSpinner = (page) =>
  managementCard(page, 'management.logRemoval.title')
    .locator('.animate-spin')
    .locator('visible=true');

/**
 * Rows whose icon, or the tile around it, stands beside a text that is wider than a phone has room
 * for: how to open them, their `icons` and how many there are.
 */
const ICON_ROWS = {
  'the Management section tabs': {
    tab: 'management',
    stored: { 'management-active-section': 'settings' },
    route: server(answers),
    shown: '.management-nav-tab--mobile',
    icons: (page) => page.locator('.management-nav-tab--mobile > svg'),
    count: sectionIds.length
  },
  // The four views and the two tabs of the page.
  'the Downloads view and tab buttons during an event': {
    tab: 'downloads',
    route: downloadsRoute(events),
    shown: `.event-frame-wrapper ${SEARCH_ROW}`,
    icons: (page) => page.locator('.event-frame-wrapper .segmented-control-button > svg'),
    count: 6
  },
  // Three settings, the picker of each, and three notes. The metrics are secured and refreshed more
  // slowly than they are read, so that every note is drawn.
  'the rows and notes of the Grafana card': {
    widths: [390, 320],
    languages: ['en'],
    tab: 'management',
    stored: { 'management-active-section': 'integrations' },
    route: server({
      ...signedIn(),
      ...grafanaAnswers({ requiresAuthentication: true, source: 'ui' }),
      '/api/metrics/interval': { interval: 60 }
    }),
    shown: 'main div[role="button"][aria-expanded]',
    prepare: expandAll,
    icons: (page) =>
      managementCard(page, 'management.grafana.title').locator(
        '.flex > svg:is(.lucide-refresh-cw, .lucide-clock, .lucide-list-ordered, .lucide-lightbulb)'
      ),
    count: 9
  },
  'the sentence of Log Removal while it counts': {
    widths: [390, 360, 320],
    languages: ['en'],
    tab: 'management',
    stored: logRemoval.stored,
    route: heldRoute(server(logRemoval.route), { hold: under(logRemoval.url) }).route,
    shown: '.management-nav-container',
    prepare: (page) => logSpinner(page).first().waitFor(),
    icons: logSpinner,
    count: 1
  },
  'the date and length of a listed event': {
    tab: 'events',
    // A date whose month, day and hour each have two digits.
    route: server({
      ...signedIn(),
      '/api/events': [eventRow(1, 'Harbor LAN', '2030-12-26T20:00:00Z', '2030-12-28T20:00:00Z')],
      '/api/events/active': []
    }),
    shown: '.calendar-controls',
    prepare: async (page, t) => {
      await page.getByRole('radio', { name: t('events.view.list'), exact: true }).click();
      await page.locator(LISTED).waitFor();
    },
    icons: (page) => page.locator(`${LISTED}, .event-list-row .lucide-calendar`),
    count: 2
  },
  // A user reads an event under its own name; an admin's dialog says "Edit Event".
  'the title of an event with a long name': {
    tab: 'events',
    route: server({
      ...signedIn(),
      '/api/auth/status': {
        ...signedIn()['/api/auth/status'],
        sessionType: 'user',
        isMainAdmin: false
      },
      '/api/events': [longNamed],
      '/api/events/active': [longNamed]
    }),
    shown: '.event-active-chip',
    prepare: async (page) => {
      await page.locator('.event-active-chip').click();
      await page.locator(TITLE_ICON).waitFor();
    },
    icons: (page) => page.locator(TITLE_ICON),
    count: 1
  },
  'the page buttons of the calendar that still loads': {
    tab: 'events',
    route: heldRoute(server(signedIn()), { hold: under('/api/events') }).route,
    shown: PAGE_BUTTONS,
    icons: (page) => page.locator(PAGE_BUTTONS),
    count: 2
  },
  'the sign-in card of the Prefill page': {
    tab: 'prefill',
    stored: { 'lancache-selected-service': 'steam' },
    route: steamHubRoute(undefined, {
      GetMySessions: [{ ...session(), authState: 'NotAuthenticated' }]
    }),
    shown: LOGIN_TILE,
    icons: (page) => page.locator(LOGIN_TILE),
    count: 1
  }
};

for (const [name, row] of Object.entries(ICON_ROWS)) {
  const { widths = [320], languages = ['en', 'zh'], prepare, icons, count, ...view } = row;
  browserTest(`at ${widths.join(' and ')} px ${name} show their whole icons`, async (browser) => {
    const squeezed = [];
    for (const language of languages) {
      for (const width of widths) {
        const { context, page } = await openTab(browser, { ...view, width, language });
        try {
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width);
          await prepare?.(page, translator(language));
          await page.evaluate(settle);
          const drawn = await icons(page).evaluateAll(squeezedIcons);
          assert.equal(drawn.count, count, `${language}, ${width} px: icons drawn`);
          squeezed.push(...drawn.wrong.map((line) => `${language}, ${width} px, ${line}`));
        } finally {
          await context.close();
        }
      }
    }
    assert.deepEqual(squeezed, [], squeezed.join('\n'));
  });
}

/**
 * Runs in the page: how many of `buttons` are drawn, and each one whose content is wider than the
 * room inside its padding. A centered content that is too wide covers the padding on both sides
 * before it passes an edge, so the distance to the edge alone does not show it.
 */
const spillingButtons = (buttons) => {
  const drawn = buttons.filter((button) => button.getBoundingClientRect().height > 0);
  return {
    count: drawn.length,
    wrong: drawn
      .filter((button) => button.scrollWidth > button.clientWidth)
      .map(
        (button) =>
          `${button.getAttribute('aria-label') ?? button.textContent.trim()} ` +
          `(${button.scrollWidth}/${button.clientWidth})`
      )
  };
};

for (const [name, buttons] of Object.entries({
  'the Management section tabs': '.management-nav-tab--mobile',
  'the Downloads view and tab buttons during an event':
    '.event-frame-wrapper .segmented-control-button:has(> svg)'
})) {
  browserTest(`from 320 to 390 px ${name} hold their content`, async (browser) => {
    const { count, tab, stored, route, shown } = ICON_ROWS[name];
    const spilling = [];
    for (const language of ['en', 'zh']) {
      for (const width of [320, 340, 360, 390]) {
        const view = { tab, stored, route, shown, width, language };
        const { context, page } = await openTab(browser, view);
        try {
          await page.evaluate(settle);
          const drawn = await page.locator(buttons).evaluateAll(spillingButtons);
          assert.equal(drawn.count, count, `${language}, ${width} px: buttons drawn`);
          spilling.push(...drawn.wrong.map((line) => `${language}, ${width} px, ${line}`));
        } finally {
          await context.close();
        }
      }
    }
    assert.deepEqual(spilling, [], spilling.join('\n'));
  });
}

browserTest('at 320 px the Xbox step of the wizard shows its whole spinner', async (browser) => {
  const { context, page } = await openCodeStep(browser, 320, { platform: 'Xbox', place: 'wizard' });
  try {
    const drawn = await page.locator('[role="dialog"] .animate-spin').evaluateAll(squeezedIcons);
    assert.deepEqual(drawn, { count: 1, wrong: [] });
  } finally {
    await context.close();
  }
});
