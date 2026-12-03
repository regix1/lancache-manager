import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD as RECENT_CARD, openDemo } from './downloads-demo.mjs';
import { dashboardBatch, snapshot } from './live-refetch-harness.mjs';
import { BODY, legendRows, openDashboard, showView } from './service-analytics-page.mjs';
import { answers, openTab, resize, showCardTab, showing, showTab } from './tab-page.mjs';
import { declaredValue, server, settle, withBrowser } from './transpile-module.mjs';

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const DESKTOP_WIDTHS = [1180, 1280, 1366, 1440];
const DONUT_VIEWS = ['service', 'bandwidth', 'misses', 'games'];
const DETAILED_KEY = declaredValue(
  'src/utils/constants.ts',
  'STORAGE_KEYS'
).RECENT_DOWNLOADS_DETAILED;
const MIN_FULL_RECENT_ROWS = 5;
const TOLERANCE_PX = 1;

const measureVisibleRecentRows = ({ cardSelector, tolerancePx }) => {
  const doc = globalThis.document;
  const panel = doc.querySelector(cardSelector);
  const rows = [...doc.querySelectorAll(`${cardSelector} .rdl-row`)];
  if (!panel || rows.length === 0) {
    return { totalRows: rows.length, fullRows: [], partialRows: [], viewportHeight: 0 };
  }
  let clip = rows[0].parentElement;
  while (
    clip &&
    clip !== panel &&
    !['auto', 'scroll', 'hidden'].includes(globalThis.getComputedStyle(clip).overflowY)
  ) {
    clip = clip.parentElement;
  }
  const panelBox = panel.getBoundingClientRect();
  const clipBox = clip ? clip.getBoundingClientRect() : panelBox;
  const visibleTop = Math.max(panelBox.top, clipBox.top);
  const visibleBottom = Math.min(panelBox.bottom, clipBox.bottom);
  const fullRows = [];
  const partialRows = [];
  for (const row of rows) {
    const box = row.getBoundingClientRect();
    const nameElement = row.querySelector('.rdl-row-name');
    const title = nameElement ? nameElement.textContent.trim() : '';
    const entry = `${title} (${Math.round(box.height)}px)`;
    if (box.top >= visibleTop - tolerancePx && box.bottom <= visibleBottom + tolerancePx) {
      fullRows.push(entry);
    } else if (box.top < visibleBottom - tolerancePx && box.bottom > visibleTop + tolerancePx) {
      partialRows.push(entry);
    }
  }
  return {
    totalRows: rows.length,
    fullRows,
    partialRows,
    viewportHeight: Math.round(visibleBottom - visibleTop)
  };
};

test(
  'Service Analytics legend names never break mid-word at desktop widths on any donut view',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const broken = [];
      const { context, page } = await openDashboard(browser);
      try {
        for (const view of DONUT_VIEWS) {
          await showView(page, view);
          for (const width of DESKTOP_WIDTHS) {
            await resize(page, width);
            const { rows } = await page.evaluate(legendRows, { body: BODY });
            assert.ok(
              rows.length > 0,
              `${view}, ${width} px: Service Analytics drew no legend rows`
            );
            for (const row of rows) {
              if (row.cut) {
                broken.push(`${view}, ${width} px: "${row.name}" is cut or broken mid-word`);
              }
            }
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        broken,
        [],
        `Service Analytics legend names broke mid-word or clipped:\n${broken.join('\n')}`
      );
    });
  }
);

test('Recent Downloads shows five full rows at desktop widths', runsIfPlaywright, async () => {
  await withBrowser(async (browser) => {
    const short = [];
    for (const detailed of [false, true]) {
      const mode = detailed ? 'detailed' : 'simple';
      const { context, page } = await openDemo(browser, { width: 1440 });
      try {
        await page.evaluate(
          ([key, value]) => globalThis.localStorage.setItem(key, value),
          [DETAILED_KEY, String(detailed)]
        );
        assert.ok(
          await showTab(page, 'dashboard', showing(page, `${RECENT_CARD} .rdl-row`)),
          `${mode}: Dashboard Recent Downloads did not render any rows`
        );
        const modeSelector = detailed
          ? `${RECENT_CARD} .rdl-row-detail`
          : `${RECENT_CARD} .rdl-row-summary`;
        assert.ok(
          await showing(page, modeSelector)(),
          `${mode}: Dashboard Recent Downloads did not render in ${mode} view`
        );
        for (const width of DESKTOP_WIDTHS) {
          await resize(page, width);
          await showCardTab(page, RECENT_CARD, 'dashboard.downloadsPanel.recent');
          await page.evaluate(settle);
          const measured = await page.evaluate(measureVisibleRecentRows, {
            cardSelector: RECENT_CARD,
            tolerancePx: TOLERANCE_PX
          });
          assert.ok(
            measured.totalRows >= MIN_FULL_RECENT_ROWS,
            `${mode}, ${width} px: expected at least ${MIN_FULL_RECENT_ROWS} Recent Downloads rows, got ${measured.totalRows}`
          );
          if (measured.fullRows.length < MIN_FULL_RECENT_ROWS) {
            short.push(
              `${mode}, ${width} px: showed ${measured.fullRows.length} full row(s) in ${measured.viewportHeight} px viewport (expected at least ${MIN_FULL_RECENT_ROWS}; full: [${measured.fullRows.join(', ')}]; cut: [${measured.partialRows.join(', ')}])`
            );
          }
        }
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(
      short,
      [],
      `Recent Downloads showed fewer than ${MIN_FULL_RECENT_ROWS} full rows:\n${short.join('\n')}`
    );
  });
});

test(
  'Recent Downloads shows five full rows with only finished downloads at desktop widths',
  runsIfPlaywright,
  async () => {
    const GB = 1024 ** 3;
    const services = ['origin', 'riot', 'epic', 'blizzard', 'wsus', 'xbox', 'steam'];
    const finishedGroups = Array.from({ length: 12 }, (_, index) => {
      const service = services[index % services.length];
      const totalBytes = Math.round((180 - index * 10) * GB);
      const cacheHitBytes = Math.round(totalBytes * 0.42);
      return {
        id: `service-${service}-${index}`,
        name: service,
        type: 'content',
        service,
        totalBytes,
        cacheHitBytes,
        cacheMissBytes: totalBytes - cacheHitBytes,
        count: 68 - index * 3,
        firstSeen: '2026-12-01T10:00:00Z',
        lastSeen: `2026-12-03T08:${String(50 - index * 2).padStart(2, '0')}:00Z`,
        isEvicted: false,
        isPartiallyEvicted: index < 5,
        hasRealGameName: false,
        clientIps: Array.from({ length: 12 }, (_, ip) => `10.0.0.${ip + 1}`),
        downloadIds: Array.from({ length: 12 }, (_, id) => index * 100 + id + 1)
      };
    });
    const detection = {
      hasCachedResults: true,
      games: [],
      services: services.map((service, index) => ({
        service_name: service,
        cache_files_found: 900,
        total_size_bytes: Math.round((140 - index * 10) * GB),
        sample_urls: [],
        datasources: ['default']
      })),
      lastDetectionTime: '2026-12-03T08:00:00Z',
      totalGamesDetected: 0,
      totalServicesDetected: services.length
    };
    const batch = {
      ...dashboardBatch(finishedGroups),
      dashboard: {
        totalBandwidthSaved: 500 * GB,
        totalAddedToCache: 700 * GB,
        totalServed: 1200 * GB,
        cacheHitRatio: 41.7,
        activeDownloads: 0,
        activeClients: 0
      },
      filteredDownloadTotals: {
        totalBytes: 1200 * GB,
        cacheHitBytes: 500 * GB,
        cacheMissBytes: 700 * GB
      },
      detection
    };
    const idleSpeeds = snapshot({
      hasActiveDownloads: false,
      totalBytesPerSecond: 0,
      gameSpeeds: [],
      clientSpeeds: [],
      entriesInWindow: 0
    });

    await withBrowser(async (browser) => {
      const short = [];
      for (const detailed of [false, true]) {
        const mode = detailed ? 'detailed' : 'simple';
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { [DETAILED_KEY]: String(detailed) },
          route: server({
            ...answers(),
            '/api/dashboard/batch': batch,
            '/api/speeds/current': idleSpeeds,
            '/api/games/detect/cached': detection
          }),
          tab: 'dashboard',
          shown: `${RECENT_CARD} .rdl-row`
        });
        try {
          const modeSelector = detailed
            ? `${RECENT_CARD} .rdl-row-detail`
            : `${RECENT_CARD} .rdl-row-summary`;
          assert.ok(
            await showing(page, modeSelector)(),
            `${mode} (finished only): Dashboard Recent Downloads did not render in ${mode} view`
          );
          assert.equal(
            await page.locator(`${RECENT_CARD} .rdl-lines-window`).count(),
            0,
            `${mode} (finished only): expected zero in-progress rows`
          );
          for (const width of DESKTOP_WIDTHS) {
            await resize(page, width);
            await showCardTab(page, RECENT_CARD, 'dashboard.downloadsPanel.recent');
            await page.evaluate(settle);
            const measured = await page.evaluate(measureVisibleRecentRows, {
              cardSelector: RECENT_CARD,
              tolerancePx: TOLERANCE_PX
            });
            assert.ok(
              measured.totalRows >= MIN_FULL_RECENT_ROWS,
              `${mode} (finished only), ${width} px: expected at least ${MIN_FULL_RECENT_ROWS} Recent Downloads rows, got ${measured.totalRows}`
            );
            if (measured.fullRows.length < MIN_FULL_RECENT_ROWS) {
              short.push(
                `${mode} (finished only), ${width} px: showed ${measured.fullRows.length} full row(s) in ${measured.viewportHeight} px viewport (expected at least ${MIN_FULL_RECENT_ROWS}; full: [${measured.fullRows.join(', ')}]; cut: [${measured.partialRows.join(', ')}])`
              );
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(
        short,
        [],
        `Recent Downloads (finished only) showed fewer than ${MIN_FULL_RECENT_ROWS} full rows:\n${short.join('\n')}`
      );
    });
  }
);
