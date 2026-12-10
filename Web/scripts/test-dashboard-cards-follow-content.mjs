import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD as DOWNLOADS_CARD } from './downloads-demo.mjs';
import {
  adminAnswers,
  BELOW_SECTION,
  buildBatch,
  HELD_PROP,
  idleSpeeds,
  openWithBatch,
  readGeometry,
  ROW
} from './live-refetch-harness.mjs';
import { CARD as SERVICE_CARD } from './service-analytics-page.mjs';
import { openTab, resize, showCardTab } from './tab-page.mjs';
import { builtAppOrigin, server, settle, translator, withBrowser } from './transpile-module.mjs';

// Dashboard Service Analytics and Recent Downloads cards in the built app (run `npm run build`
// first) with stubbed batch and speed answers:
// - Cards with rows follow their content height without dead space below the last row (unless
//   scrolling) and never scroll inside on phones; empty and loading placeholder cards keep their
//   full height.
// - On desktop (1024 px and up), switching tabs in either card holds the row height so content
//   below moves 0 px, and a tab taller than the held height scrolls inside the card.
// - The held height clears on time range change, page load, and crossing 1024 or 1180 px, never
//   on a live-range data refresh, and never pushes a card past the 40.75rem (652 px) cap at
//   1180 px and wider.
// - A tab click while the first dashboard batch is still loading sets no held height.
// - Spacing, alignment, rail clearance, icon size, and 320 px horizontal fit hold across widths.
// Runs only with PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

const SAME_PX = 1;
const ROW_GAP_LIMIT_PX = 16;
const WIDE_CAP_PX = 652;

const SERVICE_TAB_KEYS = [
  'dashboard.serviceAnalytics.tabs.service',
  'dashboard.serviceAnalytics.tabs.hitRatio',
  'dashboard.serviceAnalytics.tabs.bandwidth',
  'dashboard.serviceAnalytics.tabs.misses',
  'dashboard.serviceAnalytics.tabs.games'
];

test(
  'Dashboard cards follow their content across service/download counts and widths with equal desktop frames and aligned footers',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const counts = [
        { servicesCount: 1, downloadsCount: 0, gamesCount: 1 },
        { servicesCount: 3, downloadsCount: 2, gamesCount: 3 },
        { servicesCount: 7, downloadsCount: 5, gamesCount: 7 },
        { servicesCount: 20, downloadsCount: 32, gamesCount: 20 }
      ];
      const widths = [1440, 1024, 390, 320];
      const failures = [];

      for (const spec of counts) {
        const batch = buildBatch(spec);
        const { context, page } = await openWithBatch(browser, { width: 1440, batch });
        try {
          for (const width of widths) {
            await resize(page, width);
            const m = await page.evaluate(readGeometry, {
              rowSel: ROW,
              serviceSel: SERVICE_CARD,
              downloadsSel: DOWNLOADS_CARD,
              belowSel: BELOW_SECTION,
              heldProp: HELD_PROP
            });
            assert.equal(m.innerWidth, width, `viewport width mismatch for ${width}`);
            const tag = `${spec.servicesCount}svc/${spec.downloadsCount}dl @ ${width}px`;

            if (m.serviceList.itemCount > 0 && !m.serviceList.scrolls) {
              if (m.serviceList.underLastRow > ROW_GAP_LIMIT_PX) {
                failures.push(
                  `${tag}: Service Analytics leaves ${m.serviceList.underLastRow}px under last row without scrolling`
                );
              }
            }
            if (m.downloadsList.itemCount > 0 && !m.downloadsList.scrolls) {
              if (m.downloadsList.underLastRow > ROW_GAP_LIMIT_PX) {
                failures.push(
                  `${tag}: Recent Downloads leaves ${m.downloadsList.underLastRow}px under last row without scrolling`
                );
              }
            }

            if (width >= 1024) {
              if (Math.abs(m.service.height - m.downloads.height) > SAME_PX) {
                failures.push(
                  `${tag}: desktop frames differ (${Math.round(m.service.height)}px vs ${Math.round(m.downloads.height)}px)`
                );
              }
              if (
                m.serviceFooter !== null &&
                m.downloadsFooter !== null &&
                Math.abs(m.serviceFooter - m.downloadsFooter) > SAME_PX
              ) {
                failures.push(
                  `${tag}: desktop footers misaligned (${m.serviceFooter}px vs ${m.downloadsFooter}px)`
                );
              }
              if (width === 1440 && spec.downloadsCount >= 5 && m.visibleFullRdlRows < 5) {
                failures.push(
                  `${tag}: Recent Downloads shows only ${m.visibleFullRdlRows} full rows (expected >= 5)`
                );
              }
            } else {
              // Phone: no fixed card height (large empty space above footer) and no inner scroll box.
              if (m.serviceGapAboveFooter > 32) {
                failures.push(
                  `${tag}: phone Service Analytics has ${m.serviceGapAboveFooter}px gap above footer (card taller than content)`
                );
              }
              if (m.downloadsGapAboveFooter > 32) {
                failures.push(
                  `${tag}: phone Recent Downloads has ${m.downloadsGapAboveFooter}px gap above footer (card taller than content)`
                );
              }
              for (const box of m.serviceScrollBoxes) {
                if (box.scrolls) {
                  failures.push(
                    `${tag}: phone Service Analytics has inner scroll box (${box.clientHeight}/${box.scrollHeight})`
                  );
                }
              }
              for (const box of m.downloadsScrollBoxes) {
                if (box.scrolls) {
                  failures.push(
                    `${tag}: phone Recent Downloads has inner scroll box (${box.clientHeight}/${box.scrollHeight})`
                  );
                }
              }
            }

            if (width === 320) {
              if (m.pageOverflow) failures.push(`${tag}: horizontal page overflow at 320px`);
              if (m.serviceOverflowX) {
                failures.push(`${tag}: Service Analytics card horizontal overflow at 320px`);
              }
              if (m.downloadsOverflowX) {
                failures.push(`${tag}: Recent Downloads card horizontal overflow at 320px`);
              }
              if (m.rdlOverflowingChildren > 0) {
                failures.push(
                  `${tag}: ${m.rdlOverflowingChildren} Recent Downloads row(s) have children past row right edge`
                );
              }
            }
          }
        } finally {
          await context.close();
        }
      }

      assert.deepEqual(failures, [], `Content-height layout failures:\n${failures.join('\n')}`);
    })
);

test(
  'Desktop tab switches move content below by 0 px and scroll taller tabs; phone tabs follow their own height without inner scroll',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const failures = [];
      const batch = buildBatch({ servicesCount: 20, downloadsCount: 32, gamesCount: 20 });

      // Desktop: long-to-short and short-to-long transitions at 1024, 1100, 1179, 1440.
      for (const width of [1024, 1100, 1179, 1440]) {
        // Long-to-short: start on Recent (32 downloads) + Services (20 services)
        const { context, page } = await openWithBatch(browser, { width, batch });
        try {
          const initial = await page.evaluate(readGeometry, {
            rowSel: ROW,
            serviceSel: SERVICE_CARD,
            downloadsSel: DOWNLOADS_CARD,
            belowSel: BELOW_SECTION,
            heldProp: HELD_PROP
          });
          assert.equal(initial.innerWidth, width);

          // Switch through all 5 Service Analytics tabs
          for (const tabKey of [...SERVICE_TAB_KEYS.slice(1), SERVICE_TAB_KEYS[0]]) {
            await showCardTab(page, SERVICE_CARD, tabKey);
            const after = await page.evaluate(readGeometry, {
              rowSel: ROW,
              serviceSel: SERVICE_CARD,
              downloadsSel: DOWNLOADS_CARD,
              belowSel: BELOW_SECTION,
              heldProp: HELD_PROP
            });
            if (Math.abs(after.belowTop - initial.belowTop) > SAME_PX) {
              failures.push(
                `${width}px long->${tabKey}: content below moved from ${initial.belowTop} to ${after.belowTop}`
              );
            }
            if (Math.abs(after.service.height - after.downloads.height) > SAME_PX) {
              failures.push(
                `${width}px long->${tabKey}: frames unequal (${Math.round(after.service.height)} vs ${Math.round(after.downloads.height)})`
              );
            }
          }

          // Switch Recent -> Active -> Recent
          await showCardTab(page, DOWNLOADS_CARD, 'dashboard.downloadsPanel.active');
          const onActive = await page.evaluate(readGeometry, {
            rowSel: ROW,
            serviceSel: SERVICE_CARD,
            downloadsSel: DOWNLOADS_CARD,
            belowSel: BELOW_SECTION,
            heldProp: HELD_PROP
          });
          if (Math.abs(onActive.belowTop - initial.belowTop) > SAME_PX) {
            failures.push(
              `${width}px Recent->Active: content below moved from ${initial.belowTop} to ${onActive.belowTop}`
            );
          }
          await showCardTab(page, DOWNLOADS_CARD, 'dashboard.downloadsPanel.recent');
          const backRecent = await page.evaluate(readGeometry, {
            rowSel: ROW,
            serviceSel: SERVICE_CARD,
            downloadsSel: DOWNLOADS_CARD,
            belowSel: BELOW_SECTION,
            heldProp: HELD_PROP
          });
          if (Math.abs(backRecent.belowTop - initial.belowTop) > SAME_PX) {
            failures.push(
              `${width}px Active->Recent: content below moved from ${initial.belowTop} to ${backRecent.belowTop}`
            );
          }
        } finally {
          await context.close();
        }

        // Short-to-long: start with 1 service & 0 active downloads, clear hold by opening fresh on
        // short Active tab, wait — open with 1 service & 32 downloads, switch to Active (sets hold
        // from Recent), instead open with 0 services & 32 downloads? Even cleaner: open with
        // 1 service + 32 downloads, resize across 1180/1024 to clear hold while on Active, then
        // click Recent (short -> long!) so held height is Active's short height!
        const shortBatch = buildBatch({ servicesCount: 1, downloadsCount: 32, gamesCount: 1 });
        const { context: ctx2, page: page2 } = await openWithBatch(browser, {
          width: width >= 1180 ? 1100 : 1440,
          batch: shortBatch
        });
        try {
          await showCardTab(page2, DOWNLOADS_CARD, 'dashboard.downloadsPanel.active');
          // Crossing 1180 clears the hold so Active settles to its own short unheld height.
          await resize(page2, width);
          const shortState = await page2.evaluate(readGeometry, {
            rowSel: ROW,
            serviceSel: SERVICE_CARD,
            downloadsSel: DOWNLOADS_CARD,
            belowSel: BELOW_SECTION,
            heldProp: HELD_PROP
          });
          assert.equal(
            shortState.heldValue,
            '',
            `${width}px short-to-long setup: hold should be clear after crossing 1180`
          );
          await showCardTab(page2, DOWNLOADS_CARD, 'dashboard.downloadsPanel.recent');
          const heldLong = await page2.evaluate(readGeometry, {
            rowSel: ROW,
            serviceSel: SERVICE_CARD,
            downloadsSel: DOWNLOADS_CARD,
            belowSel: BELOW_SECTION,
            heldProp: HELD_PROP
          });
          if (Math.abs(heldLong.belowTop - shortState.belowTop) > SAME_PX) {
            failures.push(
              `${width}px short Active->long Recent: content below moved from ${shortState.belowTop} to ${heldLong.belowTop}`
            );
          }
          if (!heldLong.downloadsList.scrolls) {
            failures.push(
              `${width}px short Active->long Recent: taller Recent list did not scroll inside held card (${heldLong.downloadsList.clientHeight}/${heldLong.downloadsList.scrollHeight})`
            );
          }
        } finally {
          await ctx2.close();
        }
      }

      // Short non-empty Services tab -> empty Games tab on desktop: placeholder shrinks inside the
      // shorter held row so content below moves 0 px and the empty message stays inside the card.
      const emptyGamesBatch = buildBatch({ servicesCount: 1, downloadsCount: 0, gamesCount: 0 });
      for (const width of [1440, 1024]) {
        const { context: ctxEmptyTab, page: pageEmptyTab } = await openWithBatch(browser, {
          width,
          batch: emptyGamesBatch
        });
        try {
          const beforeEmpty = await pageEmptyTab.evaluate(readGeometry, {
            rowSel: ROW,
            serviceSel: SERVICE_CARD,
            downloadsSel: DOWNLOADS_CARD,
            belowSel: BELOW_SECTION,
            heldProp: HELD_PROP
          });
          assert.equal(beforeEmpty.innerWidth, width);
          await showCardTab(pageEmptyTab, SERVICE_CARD, 'dashboard.serviceAnalytics.tabs.games');
          await pageEmptyTab
            .locator(`${SERVICE_CARD} .empty-state`)
            .first()
            .waitFor({ state: 'visible' });
          await pageEmptyTab.evaluate(settle);
          const afterEmpty = await pageEmptyTab.evaluate(readGeometry, {
            rowSel: ROW,
            serviceSel: SERVICE_CARD,
            downloadsSel: DOWNLOADS_CARD,
            belowSel: BELOW_SECTION,
            heldProp: HELD_PROP
          });
          const emptyBox = await pageEmptyTab.evaluate((cardSel) => {
            const card = globalThis.document.querySelector(cardSel);
            const empty = card?.querySelector('.empty-state');
            if (!card || !empty) return null;
            const c = card.getBoundingClientRect();
            const e = empty.getBoundingClientRect();
            return {
              cardTop: c.top,
              cardBottom: c.bottom,
              emptyTop: e.top,
              emptyBottom: e.bottom,
              emptyHeight: e.height
            };
          }, SERVICE_CARD);
          if (Math.abs(afterEmpty.belowTop - beforeEmpty.belowTop) > SAME_PX) {
            failures.push(
              `${width}px 1svc Services->empty Games: content below moved from ${beforeEmpty.belowTop} to ${afterEmpty.belowTop}`
            );
          }
          if (Math.abs(afterEmpty.service.height - beforeEmpty.service.height) > SAME_PX) {
            failures.push(
              `${width}px 1svc Services->empty Games: card height changed from ${beforeEmpty.service.height} to ${afterEmpty.service.height}`
            );
          }
          if (
            !emptyBox ||
            emptyBox.emptyHeight <= 0 ||
            emptyBox.emptyTop < emptyBox.cardTop - SAME_PX ||
            emptyBox.emptyBottom > emptyBox.cardBottom + SAME_PX
          ) {
            failures.push(
              `${width}px 1svc Services->empty Games: empty state escaped card box (${JSON.stringify(emptyBox)})`
            );
          }
        } finally {
          await ctxEmptyTab.close();
        }
      }

      // Phone (390, 320): tabs follow their own height and nothing scrolls inside.
      const phoneBatch = buildBatch({ servicesCount: 20, downloadsCount: 32, gamesCount: 1 });
      for (const width of [390, 320]) {
        const { context, page } = await openWithBatch(browser, { width, batch: phoneBatch });
        try {
          const onRecent = await page.evaluate(readGeometry, {
            rowSel: ROW,
            serviceSel: SERVICE_CARD,
            downloadsSel: DOWNLOADS_CARD,
            belowSel: BELOW_SECTION,
            heldProp: HELD_PROP
          });
          assert.equal(onRecent.innerWidth, width);
          await showCardTab(page, DOWNLOADS_CARD, 'dashboard.downloadsPanel.active');
          const onActive = await page.evaluate(readGeometry, {
            rowSel: ROW,
            serviceSel: SERVICE_CARD,
            downloadsSel: DOWNLOADS_CARD,
            belowSel: BELOW_SECTION,
            heldProp: HELD_PROP
          });
          if (onActive.heldValue !== '') {
            failures.push(`${width}px phone: tab click set held height "${onActive.heldValue}"`);
          }
          if (Math.abs(onRecent.downloads.height - onActive.downloads.height) <= 20) {
            failures.push(
              `${width}px phone: Recent (${Math.round(onRecent.downloads.height)}px) and empty Active (${Math.round(onActive.downloads.height)}px) kept the same height instead of following content`
            );
          }
          await showCardTab(page, SERVICE_CARD, 'dashboard.serviceAnalytics.tabs.games');
          const onGames = await page.evaluate(readGeometry, {
            rowSel: ROW,
            serviceSel: SERVICE_CARD,
            downloadsSel: DOWNLOADS_CARD,
            belowSel: BELOW_SECTION,
            heldProp: HELD_PROP
          });
          if (Math.abs(onRecent.service.height - onGames.service.height) <= 20) {
            failures.push(
              `${width}px phone: 20-svc Services (${Math.round(onRecent.service.height)}px) and 1-game Games (${Math.round(onGames.service.height)}px) kept the same height`
            );
          }
          for (const box of [...onRecent.serviceScrollBoxes, ...onRecent.downloadsScrollBoxes]) {
            if (box.scrolls) {
              failures.push(
                `${width}px phone: inner scroll box present (${box.clientHeight}/${box.scrollHeight})`
              );
            }
          }
        } finally {
          await context.close();
        }
      }

      assert.deepEqual(failures, [], `Tab transition failures:\n${failures.join('\n')}`);
    })
);

test(
  'Held height clears on 1180/1024 crossings and time range change, stays capped at 652 px, and survives a live-range refresh',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const batch = buildBatch({ servicesCount: 20, downloadsCount: 32, gamesCount: 20 });
      let batchCalls = 0;
      const { context, page, hub } = await openWithBatch(browser, {
        width: 1100,
        batch,
        routeHook: async (route) => {
          if (route.request().url().startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
            batchCalls += 1;
            await route.fulfill({ json: batch });
            return true;
          }
          return false;
        }
      });
      try {
        await hub.handshakesReach(1);

        // 1. Hold at 1100 px (tall stacked height > 652 px), then resize to 1440 px (crosses 1180).
        const at1100Before = await page.evaluate(readGeometry, {
          rowSel: ROW,
          serviceSel: SERVICE_CARD,
          downloadsSel: DOWNLOADS_CARD,
          belowSel: BELOW_SECTION,
          heldProp: HELD_PROP
        });
        assert.equal(at1100Before.innerWidth, 1100);
        await showCardTab(page, DOWNLOADS_CARD, 'dashboard.downloadsPanel.active');
        const at1100Held = await page.evaluate(readGeometry, {
          rowSel: ROW,
          serviceSel: SERVICE_CARD,
          downloadsSel: DOWNLOADS_CARD,
          belowSel: BELOW_SECTION,
          heldProp: HELD_PROP
        });
        assert.notEqual(at1100Held.heldValue, '', '1100px: Active click should set held height');
        assert.ok(
          Math.abs(at1100Held.row.height - at1100Before.row.height) <= SAME_PX,
          `1100px: row height moved from ${at1100Before.row.height} to ${at1100Held.row.height}`
        );

        await resize(page, 1440);
        const at1440AfterCross = await page.evaluate(readGeometry, {
          rowSel: ROW,
          serviceSel: SERVICE_CARD,
          downloadsSel: DOWNLOADS_CARD,
          belowSel: BELOW_SECTION,
          heldProp: HELD_PROP
        });
        assert.equal(
          at1440AfterCross.heldValue,
          '',
          'Crossing 1180px (1100 -> 1440) must clear held height'
        );
        assert.ok(
          at1440AfterCross.row.height <= WIDE_CAP_PX + SAME_PX,
          `1440px: row height ${at1440AfterCross.row.height}px exceeded 40.75rem (${WIDE_CAP_PX}px) cap`
        );

        // 2. Hold at 1440 px in live range, then fire a SignalR live refresh event -> hold survives.
        await showCardTab(page, DOWNLOADS_CARD, 'dashboard.downloadsPanel.recent');
        await resize(page, 1100);
        await resize(page, 1440);
        await showCardTab(page, DOWNLOADS_CARD, 'dashboard.downloadsPanel.active');
        const beforeRefresh = await page.evaluate(readGeometry, {
          rowSel: ROW,
          serviceSel: SERVICE_CARD,
          downloadsSel: DOWNLOADS_CARD,
          belowSel: BELOW_SECTION,
          heldProp: HELD_PROP
        });
        assert.notEqual(beforeRefresh.heldValue, '', '1440px: Active click must set held height');

        const callsBefore = batchCalls;
        hub.send('DownloadsRefresh', {});
        const deadline = Date.now() + 4000;
        while (batchCalls <= callsBefore && Date.now() < deadline) {
          await page.waitForTimeout(100);
        }
        assert.ok(
          batchCalls > callsBefore,
          'Live refresh event did not trigger a dashboard refetch'
        );
        await page.evaluate(settle);

        const afterRefresh = await page.evaluate(readGeometry, {
          rowSel: ROW,
          serviceSel: SERVICE_CARD,
          downloadsSel: DOWNLOADS_CARD,
          belowSel: BELOW_SECTION,
          heldProp: HELD_PROP
        });
        assert.equal(
          afterRefresh.heldValue,
          beforeRefresh.heldValue,
          'Live-range data refresh must NOT clear held height'
        );
        assert.ok(
          Math.abs(afterRefresh.row.height - beforeRefresh.row.height) <= SAME_PX,
          `Live-range refresh changed held row height from ${beforeRefresh.row.height} to ${afterRefresh.row.height}`
        );

        // 3. Switch time range via header TimeFilter -> hold clears.
        await page
          .locator(`button[aria-label="${t('common.timeFilter.title')}"]`)
          .first()
          .click();
        await page.evaluate(settle);
        await page
          .getByText(t('common.timeFilter.options.24h.label'), { exact: true })
          .first()
          .click();
        await page.evaluate(settle);

        const afterTimeRange = await page.evaluate(readGeometry, {
          rowSel: ROW,
          serviceSel: SERVICE_CARD,
          downloadsSel: DOWNLOADS_CARD,
          belowSel: BELOW_SECTION,
          heldProp: HELD_PROP
        });
        assert.equal(afterTimeRange.heldValue, '', 'Switching time range must clear held height');

        // 4. Hold at 1024 px, then cross 1024 to 390 px -> hold clears.
        await resize(page, 1024);
        await showCardTab(page, DOWNLOADS_CARD, 'dashboard.downloadsPanel.recent');
        const at1024Held = await page.evaluate(readGeometry, {
          rowSel: ROW,
          serviceSel: SERVICE_CARD,
          downloadsSel: DOWNLOADS_CARD,
          belowSel: BELOW_SECTION,
          heldProp: HELD_PROP
        });
        assert.notEqual(at1024Held.heldValue, '', '1024px: tab click should set held height');
        await resize(page, 390);
        const at390AfterCross = await page.evaluate(readGeometry, {
          rowSel: ROW,
          serviceSel: SERVICE_CARD,
          downloadsSel: DOWNLOADS_CARD,
          belowSel: BELOW_SECTION,
          heldProp: HELD_PROP
        });
        assert.equal(
          at390AfterCross.heldValue,
          '',
          'Crossing 1024px (1024 -> 390) must clear held height'
        );
      } finally {
        await context.close();
      }
    })
);

test(
  'A tab click in either card during the first dashboard load sets no held height',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const batch = buildBatch({ servicesCount: 7, downloadsCount: 32, gamesCount: 7 });

      // Baseline height with no click during load.
      let baselineHeight = 0;
      {
        const { context, page } = await openWithBatch(browser, { width: 1440, batch });
        try {
          const m = await page.evaluate(readGeometry, {
            rowSel: ROW,
            serviceSel: SERVICE_CARD,
            downloadsSel: DOWNLOADS_CARD,
            belowSel: BELOW_SECTION,
            heldProp: HELD_PROP
          });
          baselineHeight = m.row.height;
        } finally {
          await context.close();
        }
      }

      // Hold the first batch, click a tab in each card while loading, then release.
      let releaseBatch;
      const batchHold = new Promise((resolve) => {
        releaseBatch = resolve;
      });
      const answer = server({
        ...adminAnswers,
        '/api/dashboard/batch': batch,
        '/api/speeds/current': idleSpeeds,
        '/api/games/detect/cached': batch.detection
      });
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { lancache_time_range: 'live' },
        route: async (route) => {
          if (route.request().url().startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
            await batchHold;
            await route.fulfill({ json: batch });
            return;
          }
          await answer(route);
        },
        tab: 'dashboard',
        shown: `${SERVICE_CARD} .service-analytics-loading`
      });
      try {
        await showCardTab(page, SERVICE_CARD, 'dashboard.serviceAnalytics.tabs.bandwidth');
        await showCardTab(page, DOWNLOADS_CARD, 'dashboard.downloadsPanel.active');
        await showCardTab(page, DOWNLOADS_CARD, 'dashboard.downloadsPanel.recent');

        const whileLoading = await page.evaluate(readGeometry, {
          rowSel: ROW,
          serviceSel: SERVICE_CARD,
          downloadsSel: DOWNLOADS_CARD,
          belowSel: BELOW_SECTION,
          heldProp: HELD_PROP
        });
        assert.equal(
          whileLoading.heldValue,
          '',
          'Tab clicks during first load must not set held height'
        );

        releaseBatch();
        await page.locator(`${DOWNLOADS_CARD} .rdl-row`).first().waitFor({ state: 'visible' });
        await page.evaluate(settle);

        const afterLoad = await page.evaluate(readGeometry, {
          rowSel: ROW,
          serviceSel: SERVICE_CARD,
          downloadsSel: DOWNLOADS_CARD,
          belowSel: BELOW_SECTION,
          heldProp: HELD_PROP
        });
        assert.equal(
          afterLoad.heldValue,
          '',
          'Held height must remain unset after first load finishes'
        );
        assert.ok(
          Math.abs(afterLoad.row.height - baselineHeight) <= SAME_PX,
          `Row height after loading-click (${afterLoad.row.height}px) differs from no-click baseline (${baselineHeight}px)`
        );
      } finally {
        await context.close();
      }
    })
);

test(
  'Both Dashboard cards keep rule 39/52/54/55 spacing, rail clearance, padding, alignment and single settings button at 1440 and 390 px',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const batch = buildBatch({ servicesCount: 20, downloadsCount: 32, gamesCount: 20 });
      const failures = [];
      const { context, page } = await openWithBatch(browser, { width: 1440, batch });
      try {
        for (const width of [1440, 390]) {
          await resize(page, width);
          for (const scrolled of [false, true]) {
            const check = await page.evaluate(
              ({ serviceSel, downloadsSel, shouldScroll, widthPx }) => {
                const doc = globalThis.document;
                const issues = [];
                const sa = doc.querySelector(serviceSel);
                const rdl = doc.querySelector(downloadsSel);

                // Scroll both lists to middle if overflowing and requested.
                for (const vp of [
                  sa?.querySelector('.legend-scroll > .csb-viewport'),
                  rdl?.querySelector('.rdl-scroll > .csb-viewport')
                ]) {
                  if (!vp) continue;
                  vp.scrollTop = shouldScroll
                    ? Math.floor((vp.scrollHeight - vp.clientHeight) / 2)
                    : 0;
                }

                // Rule 54: 16 px under control row (SA) and 24 px within 1 px to scrolling list box (RD).
                const saCtrlBottom = Math.max(
                  ...[
                    ...sa.querySelectorAll(
                      '.service-analytics-header button, .service-analytics-header [role=radio]'
                    )
                  ]
                    .filter(
                      (el) =>
                        el.getBoundingClientRect().height > 0 &&
                        !el.matches('.help-popover-trigger')
                    )
                    .map((el) => el.getBoundingClientRect().bottom)
                );
                const saBodyTop = sa
                  .querySelector('.service-analytics-body')
                  .getBoundingClientRect().top;
                if (saBodyTop - saCtrlBottom < 15.5) {
                  issues.push(
                    `SA control-to-body gap ${Math.round(saBodyTop - saCtrlBottom)}px < 16px`
                  );
                }

                const rdlCtrlBottom = Math.max(
                  ...[...rdl.querySelectorAll('.rdl-header button, .rdl-header [role=radio]')]
                    .filter((el) => el.getBoundingClientRect().height > 0)
                    .map((el) => el.getBoundingClientRect().bottom)
                );
                const rdlScrollTop = rdl.querySelector('.rdl-scroll').getBoundingClientRect().top;
                const rdlGap = Math.round((rdlScrollTop - rdlCtrlBottom) * 10) / 10;
                if (Math.abs(rdlGap - 24) > 1.5) {
                  issues.push(`RD control-to-list gap ${rdlGap}px (expected 24px +/- 1px)`);
                }

                // One header settings button and no control row under the tabs.
                const saGears = sa.querySelectorAll(
                  '.service-analytics-actions button[aria-expanded]'
                ).length;
                const rdlGears = rdl.querySelectorAll(
                  '.rdl-settings-slot button[aria-expanded]'
                ).length;
                if (saGears !== 1) issues.push(`SA settings buttons: ${saGears} (expected 1)`);
                if (rdlGears !== 1) issues.push(`RD settings buttons: ${rdlGears} (expected 1)`);
                const saBodyControls = [
                  ...sa.querySelectorAll(
                    '.service-analytics-body button, .service-analytics-body [role=radio], .service-analytics-body [role=combobox]'
                  )
                ]
                  .filter((el) => {
                    const b = el.getBoundingClientRect();
                    return b.width > 0 && b.height > 0 && !el.matches('.help-popover-trigger');
                  })
                  .filter(
                    (el) =>
                      el.getBoundingClientRect().top <
                      sa
                        .querySelector('.analytics-list-container, .analytics-chart-container')
                        .getBoundingClientRect().top
                  );
                if (saBodyControls.length > 0) {
                  issues.push(
                    `SA drew ${saBodyControls.length} control(s) between tabs and content`
                  );
                }

                // Rule 39: 24 px card padding at 390, and >= 8 px rail-to-content when overflowing.
                if (widthPx === 390) {
                  const saPad = parseFloat(globalThis.getComputedStyle(sa).paddingLeft);
                  const rdlPad = parseFloat(globalThis.getComputedStyle(rdl).paddingLeft);
                  if (Math.abs(saPad - 24) > 1) issues.push(`SA 390px padding ${saPad}px != 24px`);
                  if (Math.abs(rdlPad - 24) > 1) {
                    issues.push(`RD 390px padding ${rdlPad}px != 24px`);
                  }
                }

                for (const [label, rootSel, itemSel, contentRightSel] of [
                  ['SA', '.legend-scroll', '.legend-item', '.legend-value'],
                  ['RD', '.rdl-scroll', '.rdl-row', '.rdl-row-figure']
                ]) {
                  const scroller = doc.querySelector(rootSel);
                  const vp = scroller?.querySelector(':scope > .csb-viewport');
                  if (!vp || vp.scrollHeight <= vp.clientHeight + 1) continue;
                  const track = scroller.querySelector('.csb-track--rail, .csb-track--float');
                  const item = vp.querySelector(itemSel);
                  if (track && item) {
                    const padRight = parseFloat(globalThis.getComputedStyle(item).paddingRight);
                    const rightEl = item.querySelector(contentRightSel);
                    const railGap = rightEl
                      ? track.getBoundingClientRect().left - rightEl.getBoundingClientRect().right
                      : padRight;
                    if (railGap < 7.5) {
                      issues.push(`${label} rail-to-content ${Math.round(railGap)}px < 8px`);
                    }
                  }
                }

                // Rule 52: number columns right edges agree within 1 px.
                for (const [label, sel] of [
                  ['RD figure', `${downloadsSel} .rdl-row-figure`],
                  ['SA legend value', `${serviceSel} .legend-value`]
                ]) {
                  const rights = [...doc.querySelectorAll(sel)]
                    .map((el) => el.getBoundingClientRect())
                    .filter((b) => b.width > 0 && b.height > 0)
                    .map((b) => b.right);
                  if (rights.length > 1 && Math.max(...rights) - Math.min(...rights) > 1.5) {
                    issues.push(
                      `${label} right edges drift ${(Math.max(...rights) - Math.min(...rights)).toFixed(1)}px`
                    );
                  }
                }

                // Rule 55: every RD row child at 390 has width > 0, icon 20x20, nothing past right edge.
                if (widthPx === 390) {
                  for (const row of rdl.querySelectorAll('.rdl-row')) {
                    const rb = row.getBoundingClientRect();
                    const icon = row.querySelector('.rdl-row-line > svg');
                    if (icon) {
                      const ib = icon.getBoundingClientRect();
                      if (Math.abs(ib.width - 20) > 1 || Math.abs(ib.height - 20) > 1) {
                        issues.push(
                          `390px RD icon ${Math.round(ib.width)}x${Math.round(ib.height)} != 20x20`
                        );
                      }
                    }
                    const name = row.querySelector('.rdl-row-name');
                    if (name && name.getBoundingClientRect().width <= 0) {
                      issues.push('390px RD row name width <= 0');
                    }
                    for (const child of row.querySelectorAll('.rdl-row-line > *')) {
                      const cb = child.getBoundingClientRect();
                      if (cb.width <= 0) {
                        issues.push(`390px RD child ${child.className} width <= 0`);
                      }
                      if (cb.right > rb.right + 1) {
                        issues.push(`390px RD child ${child.className} past row right edge`);
                      }
                    }
                  }
                }

                return issues;
              },
              {
                serviceSel: SERVICE_CARD,
                downloadsSel: DOWNLOADS_CARD,
                shouldScroll: scrolled,
                widthPx: width
              }
            );
            for (const issue of check) {
              failures.push(`${width}px (${scrolled ? 'mid-scroll' : 'top'}): ${issue}`);
            }
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(failures, [], `Spacing/alignment failures:\n${failures.join('\n')}`);
    })
);
