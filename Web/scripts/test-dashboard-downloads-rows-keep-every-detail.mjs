import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD, openDemo } from './downloads-demo.mjs';
import { dashboardBatch, game, snapshot, source } from './live-refetch-harness.mjs';
import { answers, openTab, resize, showCardTab, showTab } from './tab-page.mjs';
import { compileTree, declaredValue, server, settle, withBrowser } from './transpile-module.mjs';

// The Dashboard Downloads card of the built app (run `npm run build` first), answered with one WSUS
// group of 248 downloads from 2 clients (27.16 GB, 5.8% served from cache, 23.42 GB on disk) and
// one Counter-Strike 2 download still running, at 1440, 1024 and 390 px, with the detailed view on
// and off. Each row shows every detail it showed on the starting release: the recent row its
// title, total size, service badge, client count, date and time, download count, size on disk and
// hit percent (the simple view its title, size, badge, download count and hit percent); the
// running row its title, the In progress badge, service badge, client, speed and the last window's
// bytes; the Active tab's row its title, badge, bytes, request count, speed and hit percent; and
// the card ends on its stat strip. Then every row the app's own Demo Mode draws, on both tabs,
// shows the same kinds of detail. Runs only with PLAYWRIGHT_PATH set to a playwright-core install
// whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const WIDTHS = [1440, 1024, 390];
const DETAILED_KEY = declaredValue(
  'src/utils/constants.ts',
  'STORAGE_KEYS'
).RECENT_DOWNLOADS_DETAILED;
const GB = 1024 ** 3;

const group = {
  id: 'service-wsus',
  name: 'wsus',
  type: 'content',
  service: 'wsus',
  totalBytes: Math.round(27.16 * GB),
  cacheHitBytes: Math.round(27.16 * GB * 0.058),
  cacheMissBytes: Math.round(27.16 * GB * 0.942),
  count: 248,
  firstSeen: '2026-12-01T10:00:00Z',
  lastSeen: '2026-12-01T19:48:00Z',
  isEvicted: false,
  isPartiallyEvicted: false,
  hasRealGameName: false,
  clientIps: ['10.0.0.5', '10.0.0.6'],
  downloadIds: Array.from({ length: 248 }, (_, index) => index + 1)
};
const detection = {
  hasCachedResults: true,
  games: [],
  services: [
    {
      service_name: 'wsus',
      cache_files_found: 900,
      total_size_bytes: Math.round(23.42 * GB),
      sample_urls: [],
      datasources: ['default']
    }
  ],
  lastDetectionTime: '2026-12-01T18:00:00Z',
  totalGamesDetected: 0,
  totalServicesDetected: 1
};

/** The live speed answer: one Counter-Strike 2 download running now. */
const speeds = () => {
  const now = Date.now();
  const at = (minutes) => new Date(now - minutes * 60000).toISOString();
  const until = new Date(now + 3600000).toISOString();
  const figures = {
    bytesPerSecond: 12_500_000,
    totalBytes: 3 * GB,
    requestCount: 42,
    cacheHitBytes: 2 * GB,
    cacheMissBytes: 1 * GB
  };
  return snapshot({
    streamId: 'stream',
    timestampUtc: at(0),
    totalBytesPerSecond: figures.bytesPerSecond,
    gameSpeeds: [
      game({
        key: 'steam-730-10.0.0.7',
        epicAppId: null,
        battleNetAppId: null,
        riotAppId: null,
        xboxAppId: null,
        gameNameResolved: true,
        clientIp: '10.0.0.7',
        ...figures,
        cacheHitPercent: 66.7,
        firstSeenUtc: at(5),
        lastSeenUtc: at(0),
        activeUntilUtc: until,
        sources: [
          source({
            datasources: ['default'],
            firstSeenUtc: at(5),
            lastSeenUtc: at(0),
            activeUntilUtc: until,
            measuredUntilUtc: at(0),
            ...figures
          })
        ]
      })
    ],
    clientSpeeds: [],
    entriesInWindow: 42
  });
};

// Each detail as the starting release drew it. A detail is found when the row's drawn text holds
// one of its forms; a `piece` detail (a badge) must be one drawn piece of text on its own.
const detail = (name, forms, piece = false) => ({ name, forms, piece });
const TITLE = detail('title', ['Wsus Downloads']);
const SIZE = detail('total size', ['27.16 GB']);
const WSUS_BADGE = detail('service badge', ['wsus', 'Wsus', 'WSUS'], true);
const CLIENTS = detail('client count', ['2 clients']);
const WHEN = detail('date and time', ['Dec 1, 2026, 19:48']);
const COUNT = detail('download count', ['248 downloads']);
const DISK = detail('size on disk', ['23.42 GB on disk']);
const HIT = detail('hit percent', ['5.8% hit']);
const RUNNING = [
  detail('title', ['Counter-Strike 2']),
  detail('Running badge', ['Running'], true),
  detail('service badge', ['steam', 'Steam', 'STEAM'], true),
  detail('client', ['10.0.0.7']),
  detail('speed', ['95.4 Mb/s']),
  detail('last window', ['Last 2s']),
  detail('last window bytes', ['3.00 GB'])
];
const ACTIVE = [
  detail('title', ['Counter-Strike 2']),
  detail('service badge', ['steam', 'Steam', 'STEAM'], true),
  detail('bytes', ['3.00 GB']),
  detail('request count', ['42 req']),
  detail('speed', ['95.4 Mb/s']),
  detail('hit percent', ['67% hit', '66.7% hit'])
];
const ROWS = {
  true: { recent: [TITLE, SIZE, WSUS_BADGE, CLIENTS, WHEN, COUNT, DISK, HIT], running: RUNNING },
  false: { recent: [TITLE, SIZE, WSUS_BADGE, COUNT, HIT], running: RUNNING }
};
// Each detail as any Demo Mode row draws it, by its shape: the figures differ from run to run.
const serviceNames = await import(await compileTree('../src/utils/serviceDisplayName.ts'));
const SERVICE_BADGE = detail(
  'service badge',
  declaredValue('src/utils/constants.ts', 'SERVICES').map(serviceNames.formatServiceLabel),
  true
);
const BYTES_SHAPE = detail('size', [/^\d[\d.,]* (B|KB|MB|GB|TB|PB)$/], true);
const SPEED_SHAPE = detail('speed', [/^\d[\d.,]* (b|Kb|Mb|Gb)\/s$/], true);
const HIT_SHAPE = detail('hit percent', [/^\d+(\.\d+)?% hit$/], true);
const RUNNING_BADGE = RUNNING[1];
const DEMO_COUNT = detail('download count', [/\b\d+ downloads?\b/]);
const DEMO_ROWS = {
  true: {
    recent: [
      SERVICE_BADGE,
      BYTES_SHAPE,
      detail('client count', [/\b\d+ clients?\b/]),
      detail('date and time', [/\b20\d\d\b/]),
      detail('size on disk', [/ on disk\b/]),
      HIT_SHAPE
    ]
  },
  false: { recent: [SERVICE_BADGE, BYTES_SHAPE, HIT_SHAPE] }
};
const DEMO_RUNNING = [
  RUNNING_BADGE,
  SERVICE_BADGE,
  SPEED_SHAPE,
  detail('last window', [/\bLast \d+s\b/]),
  detail('last window bytes', BYTES_SHAPE.forms, true)
];
const DEMO_ACTIVE = [
  SERVICE_BADGE,
  detail('bytes', BYTES_SHAPE.forms, true),
  detail('request count', [/\b\d+ req\b/]),
  SPEED_SHAPE,
  HIT_SHAPE
];

// The stat strip under each tab's list.
const RECENT_STRIP = [detail('hit rate label', ['hit rate', 'Hit rate', 'HIT RATE'], true)];
const ACTIVE_STRIP = [
  detail('speed label', ['Current transfer speed'], true),
  detail('period label', ['Period'], true)
];

/**
 * Runs in the page: for the card and for each of its rows (outermost row elements, in order), the
 * drawn pieces of text, read from the text itself rather than as styled, so a capitalized badge
 * reads as written.
 */
const drawnText = (card) => {
  const element = globalThis.document.querySelector(card);
  const pieces = (root) => {
    const found = [];
    const walker = globalThis.document.createTreeWalker(root, globalThis.NodeFilter.SHOW_TEXT);
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      const text = node.textContent.trim();
      const parent = node.parentElement;
      const box = parent.getBoundingClientRect();
      if (
        text &&
        box.width > 0 &&
        box.height > 0 &&
        globalThis.getComputedStyle(parent).visibility !== 'hidden'
      ) {
        found.push(text);
      }
    }
    return found;
  };
  const rows = [...element.querySelectorAll('[role="button"], .rdl-row')].filter(
    (row) =>
      row.getBoundingClientRect().height > 0 &&
      !row.parentElement.closest('.rdl-row, [role="button"]')
  );
  return { card: pieces(element), rows: rows.map(pieces) };
};

/**
 * The names of the details `pieces` lacks. A form is an exact text or a pattern; a pattern of a
 * `piece` detail must match one drawn piece.
 */
const missing = (pieces, details) => {
  const joined = pieces.join(' ');
  const reads = (form, text) => (form instanceof RegExp ? form.test(text) : text.includes(form));
  return details
    .filter(({ forms, piece }) =>
      piece
        ? !forms.some((form) =>
            form instanceof RegExp ? pieces.some((text) => form.test(text)) : pieces.includes(form)
          )
        : !forms.some((form) => reads(form, joined))
    )
    .map(({ name }) => name);
};

/**
 * Opens the built app at `width` with Demo Mode on and the detailed view stored as `detailed`, and
 * returns what is wrong with any row of the Downloads card's two tabs: a row that lacks a detail
 * of its kind, or no Recent row with its download count.
 */
const demoRowFaults = async (browser, width, detailed, where) => {
  const wrong = [];
  const { context, page } = await openDemo(browser, { width });
  try {
    await page.evaluate(
      ([key, value]) => globalThis.localStorage.setItem(key, value),
      [DETAILED_KEY, String(detailed)]
    );
    assert.ok(
      await showTab(
        page,
        'dashboard',
        async () => (await page.locator(`${CARD} [role="button"]`).count()) > 0
      ),
      `${where}: the Dashboard never drew the Demo Mode rows`
    );
    await resize(page, width);
    await page
      .locator(`${CARD} .rdl-row.rdl-row-clickable`)
      .filter({ hasText: detailed ? / on disk\b/ : /\d+(\.\d+)?% hit\b/ })
      .first()
      .waitFor({ state: 'visible' });
    await page.evaluate(settle);
    const lacking = (rows, details, label) => {
      for (const pieces of rows) {
        const lacks = missing(pieces, details);
        if (lacks.length > 0) {
          wrong.push(
            `${where}, Demo Mode: the ${label} row ${pieces[0]} lacks its ${lacks.join(', ')} (draws: ${pieces.join(' | ')})`
          );
        }
      }
    };
    const recent = (await page.evaluate(drawnText, CARD)).rows;
    const running = recent.filter((pieces) => pieces.includes(RUNNING_BADGE.forms[0]));
    const done = recent.filter((pieces) => !running.includes(pieces));
    assert.ok(done.length > 0, `${where}: Demo Mode drew no recent row`);
    lacking(done, DEMO_ROWS[detailed].recent, 'recent');
    lacking(running, DEMO_RUNNING, 'in-progress');
    if (!done.some((pieces) => missing(pieces, [DEMO_COUNT]).length === 0)) {
      wrong.push(`${where}, Demo Mode: no recent row shows its download count`);
    }
    await showCardTab(page, CARD, 'dashboard.downloadsPanel.active');
    await page
      .locator(`${CARD} .rdl-row:not([aria-hidden="true"]) .rdl-row-counts span`)
      .filter({ hasText: /^\d+ req$/ })
      .first()
      .waitFor({ state: 'visible' });
    const active = (await page.evaluate(drawnText, CARD)).rows;
    assert.ok(active.length > 0, `${where}: Demo Mode drew no Active row`);
    lacking(active, DEMO_ACTIVE, 'Active');
  } finally {
    await context.close();
  }
  return wrong;
};

/** The row among `rows` whose text holds `title`, or undefined. */
const rowTitled = (rows, title) => rows.find((pieces) => pieces.join(' ').includes(title));

test(
  'each Dashboard Downloads row shows every detail the starting release showed, and the card keeps its stat strip',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const width of WIDTHS) {
        for (const detailed of [true, false]) {
          const where = `${width} px, ${detailed ? 'detailed' : 'simple'} view`;
          const { context, page } = await openTab(browser, {
            width,
            language: 'en',
            stored: { [DETAILED_KEY]: String(detailed) },
            route: server({
              ...answers(),
              '/api/dashboard/batch': { ...dashboardBatch([group]), detection },
              '/api/speeds/current': speeds(),
              '/api/games/detect/cached': detection
            }),
            tab: 'dashboard',
            shown: CARD
          });
          try {
            await resize(page, width);
            await page
              .locator(`${CARD} .rdl-row.rdl-row-clickable`)
              .filter({ hasText: detailed ? DISK.forms[0] : HIT.forms[0] })
              .first()
              .waitFor({ state: 'visible' });
            await page.evaluate(settle);
            const recent = await page.evaluate(drawnText, CARD);
            const expected = ROWS[detailed];
            const wsus = rowTitled(recent.rows, TITLE.forms[0]);
            const running = rowTitled(recent.rows, RUNNING[0].forms[0]);
            if (!wsus) {
              wrong.push(`${where}: no recent row reads ${TITLE.forms[0]}`);
            } else {
              const lacks = missing(wsus, expected.recent);
              if (lacks.length > 0) {
                wrong.push(
                  `${where}: the recent row lacks its ${lacks.join(', ')} (draws: ${wsus.join(' | ')})`
                );
              }
            }
            if (!running) {
              wrong.push(`${where}: no in-progress row reads ${RUNNING[0].forms[0]}`);
            } else {
              const lacks = missing(running, expected.running);
              if (lacks.length > 0) {
                wrong.push(
                  `${where}: the in-progress row lacks its ${lacks.join(', ')} (draws: ${running.join(' | ')})`
                );
              }
            }
            const recentStrip = missing(recent.card, RECENT_STRIP);
            if (recentStrip.length > 0) {
              wrong.push(`${where}: the Recent tab has no stat strip (${recentStrip.join(', ')})`);
            }
            await showCardTab(page, CARD, 'dashboard.downloadsPanel.active');
            await page
              .locator(`${CARD} .rdl-row:not([aria-hidden="true"]) .rdl-row-counts span`)
              .filter({ hasText: /^\d+ req$/ })
              .first()
              .waitFor({ state: 'visible' });
            const active = await page.evaluate(drawnText, CARD);
            const activeRow = rowTitled(active.rows, ACTIVE[0].forms[0]);
            if (!activeRow) {
              wrong.push(`${where}: no Active row reads ${ACTIVE[0].forms[0]}`);
            } else {
              const lacks = missing(activeRow, ACTIVE);
              if (lacks.length > 0) {
                wrong.push(
                  `${where}: the Active row lacks its ${lacks.join(', ')} (draws: ${activeRow.join(' | ')})`
                );
              }
            }
            const activeStrip = missing(active.card, ACTIVE_STRIP);
            if (activeStrip.length > 0) {
              wrong.push(`${where}: the Active tab has no stat strip (${activeStrip.join(', ')})`);
            }
          } finally {
            await context.close();
          }
          wrong.push(...(await demoRowFaults(browser, width, detailed, where)));
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `the Downloads card's rows draw less than they did:\n${wrong.join('\n')}`
      );
    })
);
