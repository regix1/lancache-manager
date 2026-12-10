import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import {
  adminAnswers,
  buildBatch,
  cachedCorruptionScan,
  idleSpeeds
} from './live-refetch-harness.mjs';
import {
  answers,
  assertDragsScrollPage,
  DRAG_PX,
  LIVING_ROOM,
  MIN_SCROLL_PX,
  openClients,
  openEpicLibrary,
  openTab,
  openUsers,
  pickRow,
  scrollTargetIntoRoom,
  showing,
  showTab,
  touchBrowser,
  touchDrag,
  withLivingRoom
} from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Verifies that below 1024 px on a touch screen, every page-flow list and dashboard chart hands
// vertical touch drags to the page in both directions without trapping the user inside an inner
// scroll box, while desktop (1440 px) and overlay dialogs keep their bounded scroll boxes.
// Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is ready.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

const PHONE = 390;
const NARROW_PHONE = 320;
const DESKTOP = 1440;
const GB = 1024 ** 3;
const SCAN_ID = '11111111-1111-4111-8111-111111111111';

const fortyClients = () =>
  Array.from({ length: 40 }, (_, index) => ({
    clientIp: `192.168.1.${100 + index}`,
    totalCacheHitBytes: (10 + index) * GB,
    totalCacheMissBytes: 2 * GB,
    totalBytes: (12 + index) * GB,
    cacheHitPercent: 83,
    totalDownloads: 5 + index,
    lastActivityUtc: '2026-12-07T08:00:00Z'
  }));

const corruptionChunks = (count = 16) =>
  Array.from({ length: count }, (_, index) => {
    const start = index * 1048576;
    const end = start + 1048575;
    const rawUrl = `http://cache.steamcontent.com/depot/730/chunk/chunk_${String(index + 1).padStart(3, '0')}`;
    const rawRange = `bytes=${start}-${end}`;
    return {
      candidateId: `cand-${index + 1}`,
      datasource: 'default',
      service: 'steam',
      exactPaths: [`/cache/00/11/chunk_${String(index + 1).padStart(3, '0')}`],
      evidence: {
        kind: 'repeated_miss',
        rawUrl,
        normalizedUri: rawUrl,
        observedRange: { kind: 'inclusive', start, end },
        cacheSlice: { kind: 'ranged', start, end },
        evidenceCount: 3,
        firstSeen: '2026-12-07T06:00:00Z',
        lastSeen: '2026-12-07T07:00:00Z',
        observations: [
          {
            rawUrl,
            timestamp: '2026-12-07T06:00:00Z',
            clientIp: '192.168.1.20',
            method: 'GET',
            httpStatus: 206,
            cacheStatus: 'MISS',
            rawRange,
            bytesServed: 1048576
          },
          {
            rawUrl,
            timestamp: '2026-12-07T06:30:00Z',
            clientIp: '192.168.1.21',
            method: 'GET',
            httpStatus: 206,
            cacheStatus: 'MISS',
            rawRange,
            bytesServed: 1048576
          },
          {
            rawUrl,
            timestamp: '2026-12-07T07:00:00Z',
            clientIp: '192.168.1.22',
            method: 'GET',
            httpStatus: 206,
            cacheStatus: 'MISS',
            rawRange,
            bytesServed: 1048576
          }
        ]
      }
    };
  });

const corruptionStub = () => {
  const chunks = corruptionChunks(16);
  return {
    ...answers(),
    '/api/cache/corruption/cached': cachedCorruptionScan(chunks.length, SCAN_ID),
    '/api/cache/services/steam/corruption': chunks,
    '/api/cache/corruption/history': {
      scans: [
        {
          scanId: SCAN_ID,
          detectionMethod: 'repeated_miss',
          isCurrent: true,
          completedAtUtc: '2026-12-07T08:00:00Z',
          settings: {
            threshold: 3,
            lookbackDays: 30,
            minStableAgeSeconds: null,
            maxPrefixBytes: null
          },
          contractVersion: 4,
          corruptionCounts: { steam: chunks.length },
          detectionCounts: { repeated_miss: chunks.length },
          coverage: null,
          totalServicesWithCorruption: 1,
          totalCorruptedChunks: chunks.length,
          scanMode: null
        }
      ]
    },
    [`/api/cache/corruption/history/${SCAN_ID}/services/steam`]: chunks
  };
};

const readCsbBox = (selector) => {
  const el = globalThis.document.querySelector(selector);
  if (!el) return null;
  const vp = el.querySelector(':scope > .csb-viewport');
  const outerStyle = globalThis.getComputedStyle(el);
  const vpStyle = vp ? globalThis.getComputedStyle(vp) : null;
  return {
    hasFlowClass: el.classList.contains('csb--flow'),
    outerMaxHeight: outerStyle.maxHeight,
    vpMaxHeight: vpStyle?.maxHeight ?? null,
    vpOverflowY: vpStyle?.overflowY ?? null,
    vpClientHeight: vp?.clientHeight ?? 0,
    vpScrollHeight: vp?.scrollHeight ?? 0
  };
};

const assertFlowStyle = async (page, selector, label, { requireFlowClass = true } = {}) => {
  const box = await page.evaluate(readCsbBox, selector);
  assert.ok(box, `${label}: CustomScrollbar (${selector}) not found`);
  if (requireFlowClass) {
    assert.equal(box.hasFlowClass, true, `${label}: expected csb--flow class on ${selector}`);
    assert.equal(box.outerMaxHeight, 'none', `${label}: outer max-height should be none`);
    assert.equal(box.vpMaxHeight, 'none', `${label}: viewport max-height should be none`);
    assert.equal(box.vpOverflowY, 'visible', `${label}: viewport overflow-y should be visible`);
  }
  assert.ok(
    Math.abs(box.vpScrollHeight - box.vpClientHeight) <= 1,
    `${label}: viewport still scrolls (${box.vpClientHeight}/${box.vpScrollHeight})`
  );
};

const assertDesktopInnerBox = async (page, selector, label) => {
  const box = await page.evaluate(readCsbBox, selector);
  assert.ok(box, `${label} @1440: CustomScrollbar (${selector}) not found`);
  assert.notEqual(box.outerMaxHeight, 'none', `${label} @1440: outer max-height must stay capped`);
  assert.notEqual(box.vpMaxHeight, 'none', `${label} @1440: viewport max-height must stay capped`);
  assert.ok(
    box.vpScrollHeight > box.vpClientHeight + 1,
    `${label} @1440: expected desktop list to scroll internally (${box.vpClientHeight}/${box.vpScrollHeight})`
  );
};

const assertRowsFitAt320 = async (page, rowSelector, label) => {
  const result = await page.evaluate((sel) => {
    const pageOverflow = globalThis.document.documentElement.scrollWidth - globalThis.innerWidth;
    const rows = [...globalThis.document.querySelectorAll(sel)].filter(
      (node) => node.getBoundingClientRect().width > 0
    );
    const overflowing = rows
      .filter((row) => row.scrollWidth > row.clientWidth + 1)
      .map((row) => ({
        text: (row.textContent || '').trim().slice(0, 40),
        scrollWidth: row.scrollWidth,
        clientWidth: row.clientWidth
      }));
    return { pageOverflow, rowCount: rows.length, overflowing };
  }, rowSelector);
  assert.ok(result.rowCount > 0, `${label} @320: no visible rows matched ${rowSelector}`);
  assert.ok(
    result.pageOverflow <= 1,
    `${label} @320: page horizontal overflow ${result.pageOverflow} px`
  );
  assert.deepEqual(
    result.overflowing,
    [],
    `${label} @320: rows overflowed horizontally: ${JSON.stringify(result.overflowing)}`
  );
};

test(
  'Dashboard legend list, Recent Downloads list, and all dashboard charts hand touch drags to the page at 390 and 320 px',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const batch = buildBatch({ servicesCount: 20, downloadsCount: 32, gamesCount: 0 });
      for (const width of [PHONE, NARROW_PHONE]) {
        const { context, page } = await openTab(touchBrowser(browser), {
          width,
          language: 'en',
          stored: { lancache_time_range: 'live' },
          route: server({
            ...adminAnswers,
            '/api/dashboard/batch': batch,
            '/api/speeds/current': idleSpeeds
          }),
          tab: 'dashboard',
          shown: '.service-chart-panel .legend-item',
          fixedClock: true
        });
        try {
          const measured = await page.evaluate(() => globalThis.innerWidth);
          assert.equal(measured, width, `viewport width mismatch for ${width}`);

          await assertFlowStyle(
            page,
            '.service-chart-panel .csb',
            `Service Analytics legend @${width}`
          );
          await assertFlowStyle(page, '.recent-downloads-panel .csb', `Recent Downloads @${width}`);

          await assertDragsScrollPage(
            page,
            '.service-chart-panel .legend-item',
            `Service Analytics legend @${width}`
          );
          await assertDragsScrollPage(
            page,
            '.recent-downloads-panel .rdl-row',
            `Recent Downloads @${width}`
          );

          if (width === NARROW_PHONE) {
            await assertRowsFitAt320(
              page,
              '.service-chart-panel .legend-item',
              'Service Analytics legend'
            );
            await assertRowsFitAt320(page, '.recent-downloads-panel .rdl-row', 'Recent Downloads');
          }
        } finally {
          await context.close();
        }
      }

      // Check every dashboard chart canvas in Demo Mode (populates all four chart cards).
      for (const width of [PHONE, NARROW_PHONE]) {
        const { context, page } = await openDemo(touchBrowser(browser), { width });
        try {
          const showed = await showTab(page, 'dashboard', showing(page, '.line-trend-card canvas'));
          assert.equal(showed, true, `Dashboard demo charts did not render at ${width}`);
          const canvasCount = await page.locator('main canvas').count();
          assert.ok(
            canvasCount >= 3,
            `expected at least 3 dashboard canvases @${width}, got ${canvasCount}`
          );

          for (let idx = 0; idx < canvasCount; idx += 1) {
            const up = await scrollTargetIntoRoom(page, 'main canvas', idx, 'up');
            assert.ok(up, `canvas ${idx} @${width} not positioned`);
            await page.evaluate(settle);
            if (up.roomBelow >= MIN_SCROLL_PX + 50) {
              const before = await page.evaluate(() => Math.round(globalThis.scrollY));
              await touchDrag(page, up.x, up.y, -DRAG_PX);
              const after = await page.evaluate(() => Math.round(globalThis.scrollY));
              assert.ok(
                after - before >= MIN_SCROLL_PX,
                `dashboard canvas #${idx} @${width}: finger-up drag moved page ${after - before} px`
              );
            }
            const down = await scrollTargetIntoRoom(page, 'main canvas', idx, 'down');
            if (down && down.roomAbove >= MIN_SCROLL_PX + 50) {
              await page.evaluate(settle);
              const before = await page.evaluate(() => Math.round(globalThis.scrollY));
              await touchDrag(page, down.x, down.y, DRAG_PX);
              const after = await page.evaluate(() => Math.round(globalThis.scrollY));
              assert.ok(
                before - after >= MIN_SCROLL_PX,
                `dashboard canvas #${idx} @${width}: finger-down drag moved page ${before - after} px`
              );
            }
          }
        } finally {
          await context.close();
        }
      }
    })
);

test(
  'Corruption chunk list, Add-addresses picker, and Game mappings catalog follow the page on touch screens while overlay history modal keeps its box',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      // 1. Corruption chunk list (page flow) + Scan history modal (overlay stays contained)
      for (const width of [PHONE, NARROW_PHONE]) {
        const { context, page } = await openTab(touchBrowser(browser), {
          width,
          language: 'en',
          stored: {
            'management-active-section': 'storage',
            'management-corruption-expanded': 'true'
          },
          route: server(corruptionStub()),
          tab: 'management',
          shown: `button[aria-label="${t('management.corruption.expandDetails', { service: 'Steam' })}"]`,
          fixedClock: true
        });
        try {
          await page
            .locator(
              `button[aria-label="${t('management.corruption.expandDetails', { service: 'Steam' })}"]`
            )
            .first()
            .click();
          await page.locator('.mgmt-evidence').first().waitFor({ state: 'visible', timeout: 5000 });
          const dismissToast = page.locator(`button[aria-label="${t('common.dismiss')}"]`).first();
          if (await dismissToast.isVisible().catch(() => false)) {
            await dismissToast.click();
          }
          await page.evaluate(settle);

          await assertFlowStyle(page, '.mgmt-row-detail .csb', `Corruption chunk list @${width}`);
          await assertDragsScrollPage(
            page,
            '.mgmt-evidence-list .mgmt-evidence',
            `Corruption chunk list @${width}`
          );
          if (width === NARROW_PHONE) {
            await assertRowsFitAt320(
              page,
              '.mgmt-evidence-list .mgmt-evidence',
              'Corruption chunk list'
            );
          }

          // Overlay dialog check at 390: Scan History modal keeps its bounded 24rem box.
          if (width === PHONE) {
            const historyHeader = page
              .locator(`[role="button"]:has-text("${t('management.corruption.history.title')}")`)
              .first();
            const historyChevron = historyHeader.locator('button[aria-expanded]').first();
            await historyChevron.scrollIntoViewIfNeeded();
            await historyChevron.click();
            await page.evaluate(settle);
            await page
              .getByRole('button', { name: t('management.corruption.history.view'), exact: true })
              .first()
              .click();
            await page.evaluate(settle);
            const modalExpand = page
              .locator(
                `[role="dialog"] button[aria-label="${t('management.corruption.expandDetails', { service: 'Steam' })}"]`
              )
              .first();
            await modalExpand.waitFor({ state: 'visible', timeout: 5000 });
            await modalExpand.click();
            await page
              .locator('[role="dialog"] .mgmt-evidence')
              .first()
              .waitFor({ state: 'visible', timeout: 5000 });
            await page.evaluate(settle);

            const modalBox = await page.evaluate(
              readCsbBox,
              '[role="dialog"] .mgmt-row-detail .csb'
            );
            assert.ok(modalBox, 'Scan history modal CorruptionChunkList not found');
            assert.equal(modalBox.hasFlowClass, false, 'overlay modal must not carry csb--flow');
            assert.notEqual(
              modalBox.vpMaxHeight,
              'none',
              'overlay modal list must keep its bounded max-height'
            );
            assert.ok(
              modalBox.vpScrollHeight > modalBox.vpClientHeight + 1,
              `overlay modal list must still scroll inside (${modalBox.vpClientHeight}/${modalBox.vpScrollHeight})`
            );
          }
        } finally {
          await context.close();
        }
      }

      // 2. Add-addresses picker
      for (const width of [PHONE, NARROW_PHONE]) {
        const { context, page } = await openClients(touchBrowser(browser), {
          width,
          language: 'en',
          stored: { 'management-active-section': 'clients' },
          route: server({
            ...withLivingRoom(),
            '/api/stats/clients': fortyClients()
          }),
          fixedClock: true
        });
        try {
          await pickRow(page, t, LIVING_ROOM);
          const addBtn = page
            .getByRole('button', {
              name: t('management.sections.clients.pane.addAddresses'),
              exact: true
            })
            .first();
          await addBtn.waitFor({ state: 'visible', timeout: 5000 });
          await addBtn.scrollIntoViewIfNeeded();
          await addBtn.click();
          await page
            .locator('.clientgroup-ip-rows [role="option"]')
            .first()
            .waitFor({ state: 'visible', timeout: 5000 });
          await page.evaluate(settle);

          const pickerSelector = '.csb:has(> .csb-viewport > .clientgroup-ip-rows)';
          await assertFlowStyle(page, pickerSelector, `Add-addresses picker @${width}`);
          await assertDragsScrollPage(
            page,
            '.clientgroup-ip-rows [role="option"]',
            `Add-addresses picker @${width}`
          );
          if (width === NARROW_PHONE) {
            await assertRowsFitAt320(
              page,
              '.clientgroup-ip-rows [role="option"]',
              'Add-addresses picker'
            );
          }
        } finally {
          await context.close();
        }
      }

      // 3. Game mappings catalog (Epic)
      for (const width of [PHONE, NARROW_PHONE]) {
        const { context, page } = await openEpicLibrary(touchBrowser(browser), width);
        try {
          await assertFlowStyle(page, '.data-table .csb', `Game mappings catalog @${width}`);
          await assertDragsScrollPage(
            page,
            '.data-table .data-table-row',
            `Game mappings catalog @${width}`
          );
          if (width === NARROW_PHONE) {
            await assertRowsFitAt320(
              page,
              '.data-table .data-table-cell',
              'Game mappings catalog cells'
            );
          }
        } finally {
          await context.close();
        }
      }
    })
);

test(
  'Clients list and Users list continue handing touch drags to the page at 390 and 320 px',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      for (const width of [PHONE, NARROW_PHONE]) {
        const { context, page } = await openClients(touchBrowser(browser), {
          width,
          language: 'en',
          stored: { 'management-active-section': 'clients' },
          route: server({
            ...withLivingRoom(),
            '/api/stats/clients': fortyClients()
          }),
          fixedClock: true
        });
        try {
          await assertFlowStyle(page, '.split-view-list-scroll', `Clients list @${width}`, {
            requireFlowClass: false
          });
          await assertDragsScrollPage(
            page,
            '.split-view ul.list-rows--items > li > button',
            `Clients list @${width}`
          );
          if (width === NARROW_PHONE) {
            await assertRowsFitAt320(
              page,
              '.split-view ul.list-rows--items > li > button',
              'Clients list'
            );
          }
        } finally {
          await context.close();
        }
      }

      for (const width of [PHONE, NARROW_PHONE]) {
        const base = answers();
        const now = Date.now();
        const at = (seconds) => new Date(now + seconds * 1000).toISOString();
        const guests = Array.from({ length: 29 }, (_, index) => ({
          id: `guest-session-${index + 1}`,
          sessionType: 'guest',
          username: null,
          accountId: null,
          accountDeleted: false,
          ipAddress: `192.168.2.${10 + index}`,
          userAgent: 'Mozilla/5.0',
          createdAt: at(-3600 - index * 60),
          lastSeenAt: at(-120 - index * 10),
          expiresAt: at(3600 * 4),
          isExpired: false,
          isRevoked: false,
          revokedAt: null,
          isCurrentSession: false,
          isSharedSession: false,
          signedOut: false,
          prefillEnabled: false,
          steamPrefillEnabled: false,
          epicPrefillEnabled: false,
          battlenetPrefillEnabled: false,
          riotPrefillEnabled: false,
          xboxPrefillEnabled: false
        }));
        base['/api/sessions'] = {
          sessions: [...base['/api/sessions'].sessions, ...guests],
          pagination: { totalPages: 1, totalCount: 30, page: 1 },
          historySessions: []
        };
        const { context, page } = await openUsers(touchBrowser(browser), {
          width,
          language: 'en',
          route: server(base),
          fixedClock: true
        });
        try {
          await assertFlowStyle(page, '.split-view-list-scroll', `Users list @${width}`, {
            requireFlowClass: false
          });
          await assertDragsScrollPage(
            page,
            '.split-view ul.list-rows--items > li > button',
            `Users list @${width}`
          );
          if (width === NARROW_PHONE) {
            await assertRowsFitAt320(
              page,
              '.split-view ul.list-rows--items > li > button',
              'Users list'
            );
          }
        } finally {
          await context.close();
        }
      }
    })
);

test(
  'at 1440 px desktop, all five page-flow lists keep their bounded inner scroll box',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      // 1 & 2. Dashboard legend list and Recent Downloads list
      {
        const batch = buildBatch({ servicesCount: 20, downloadsCount: 32, gamesCount: 0 });
        const { context, page } = await openTab(browser, {
          width: DESKTOP,
          language: 'en',
          stored: { lancache_time_range: 'live' },
          route: server({
            ...adminAnswers,
            '/api/dashboard/batch': batch,
            '/api/speeds/current': idleSpeeds
          }),
          tab: 'dashboard',
          shown: '.service-chart-panel .legend-item',
          fixedClock: true
        });
        try {
          await assertDesktopInnerBox(
            page,
            '.service-chart-panel .csb',
            'Service Analytics legend'
          );
          // Desktop Recent Downloads releases CustomScrollbar's inline maxHeight via CSS flex height
          // inside .dashboard-analytics-row, so verify the viewport itself scrolls internally.
          const rdlBox = await page.evaluate(readCsbBox, '.recent-downloads-panel .csb');
          assert.ok(rdlBox, 'Recent Downloads @1440: CustomScrollbar not found');
          assert.ok(
            rdlBox.vpScrollHeight > rdlBox.vpClientHeight + 1,
            `Recent Downloads @1440: expected inner scroll (${rdlBox.vpClientHeight}/${rdlBox.vpScrollHeight})`
          );
        } finally {
          await context.close();
        }
      }

      // 3. Corruption chunk list
      {
        const { context, page } = await openTab(browser, {
          width: DESKTOP,
          language: 'en',
          stored: {
            'management-active-section': 'storage',
            'management-corruption-expanded': 'true'
          },
          route: server(corruptionStub()),
          tab: 'management',
          shown: `button[aria-label="${t('management.corruption.expandDetails', { service: 'Steam' })}"]`,
          fixedClock: true
        });
        try {
          await page
            .locator(
              `button[aria-label="${t('management.corruption.expandDetails', { service: 'Steam' })}"]`
            )
            .first()
            .click();
          await page.locator('.mgmt-evidence').first().waitFor({ state: 'visible', timeout: 5000 });
          const dismissToast = page.locator(`button[aria-label="${t('common.dismiss')}"]`).first();
          if (await dismissToast.isVisible().catch(() => false)) {
            await dismissToast.click();
          }
          await page.evaluate(settle);
          await assertDesktopInnerBox(page, '.mgmt-row-detail .csb', 'Corruption chunk list');
        } finally {
          await context.close();
        }
      }

      // 4. Add-addresses picker
      {
        const { context, page } = await openClients(browser, {
          width: DESKTOP,
          language: 'en',
          stored: { 'management-active-section': 'clients' },
          route: server({
            ...withLivingRoom(),
            '/api/stats/clients': fortyClients()
          }),
          fixedClock: true
        });
        try {
          await pickRow(page, t, LIVING_ROOM);
          const addBtn = page
            .getByRole('button', {
              name: t('management.sections.clients.pane.addAddresses'),
              exact: true
            })
            .first();
          await addBtn.waitFor({ state: 'visible', timeout: 5000 });
          await addBtn.scrollIntoViewIfNeeded();
          await addBtn.click();
          await page
            .locator('.clientgroup-ip-rows [role="option"]')
            .first()
            .waitFor({ state: 'visible', timeout: 5000 });
          await page.evaluate(settle);
          await assertDesktopInnerBox(
            page,
            '.csb:has(> .csb-viewport > .clientgroup-ip-rows)',
            'Add-addresses picker'
          );
        } finally {
          await context.close();
        }
      }

      // 5. Game mappings catalog
      {
        const { context, page } = await openEpicLibrary(browser, DESKTOP);
        try {
          await assertDesktopInnerBox(page, '.data-table .csb', 'Game mappings catalog');
        } finally {
          await context.close();
        }
      }
    })
);
