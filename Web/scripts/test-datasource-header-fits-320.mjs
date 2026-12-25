import assert from 'node:assert/strict';
import test from 'node:test';
import { makeStub } from './count-dialog-harness.mjs';
import { openTab, rectsOverlap, resize } from './tab-page.mjs';
import { server, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium on the three Management cards that
// list the datasources, in English and Chinese. At 320 and 390 px the folder icon keeps its size, a
// short name reads whole, every badge shows and the page does not scroll sideways; at 1440 px the
// badges stand on the line of the name. Runs only with PLAYWRIGHT_PATH set to a playwright-core
// install whose Chromium is downloaded.

const WIDTHS = [320, 390, 1440];
const ICON_PX = 28;
const LONG_NAME = 'games-on-the-second-disk-in-the-basement-rack';

/**
 * Each datasource with its layout, whether its count failed, and its badges in Log Removal. A
 * disabled one draws the badge that says so on every card.
 */
const SOURCES = [
  { name: 'default', layout: 'monolithic', countFailed: false, badges: 1 },
  { name: LONG_NAME, layout: 'monolithic', countFailed: false, badges: 1 },
  { name: 'lan2', layout: 'monolithic', countFailed: true, badges: 1 },
  { name: 'metal', layout: 'bare_metal', countFailed: false, badges: 2 },
  { name: 'metal-failed', layout: 'bare_metal', countFailed: true, badges: 2 },
  { name: 'second-drive', layout: 'bare_metal', countFailed: false, badges: 2, disabled: true }
];

/** The card's stored key, and how many badges it draws beside a source. */
const CARDS = [
  ['Log Removal', 'management-log-removal-expanded', (source) => source.badges],
  ['Datasources', 'management-datasources-expanded-v2', (source) => source.badges - 1],
  ['Cache', 'management-disk-cache-expanded', () => 0]
];

const folder = (path) => ({ path, exists: true, writable: true, readOnly: false, diskFull: false });

const datasourceAnswers = () => {
  const base = makeStub();
  return {
    ...base,
    '/api/system/config': {
      ...base['/api/system/config'],
      dataSources: SOURCES.map(({ name, layout, disabled }) => ({
        name,
        layout,
        cachePath: `/cache/${name}`,
        logsPath: `/logs/${name}`,
        cacheWritable: true,
        cacheDiskFull: false,
        logsWritable: true,
        logsDiskFull: false,
        enabled: !disabled,
        canMapLogicalObjects: true,
        nginxReopenRequirement: 'notRequired'
      }))
    },
    '/api/system/permissions': {
      cache: folder('/cache'),
      logs: folder('/logs'),
      dockerSocket: { available: true }
    },
    '/api/logs/service-counts/by-datasource': SOURCES.map(
      ({ name, layout, countFailed, disabled }) => ({
        datasource: name,
        layout,
        countFailed,
        logsPath: `/logs/${name}`,
        logsWritable: true,
        logsDiskFull: false,
        enabled: !disabled,
        serviceCounts: countFailed ? {} : { steam: 1825043, epicgames: 4210, wsus: 960 },
        unreadableLogs: []
      })
    ),
    '/api/logs/positions': SOURCES.map(({ name }) => ({
      datasource: name,
      position: 100,
      totalLines: 100,
      enabled: true
    }))
  };
};

const HEADER = 'div[aria-expanded].cursor-pointer.p-3:has(code)';

/** Runs in the page: what each datasource header shows, with its boxes in CSS pixels. */
const readHeaders = (selector) =>
  [...globalThis.document.querySelectorAll(selector)].map((header) => {
    const box = (element) => {
      const { left, right, top, bottom, width } = element.getBoundingClientRect();
      return { left, right, top, bottom, width };
    };
    const name = header.querySelector('span.font-semibold.truncate');
    return {
      name: name.textContent,
      isCut: name.scrollWidth > name.clientWidth,
      header: box(header),
      icon: box(header.querySelector('.w-7.h-7')),
      nameBox: box(name),
      badges: [...header.querySelectorAll('.rounded-full, .themed-badge')].map((badge) => ({
        text: badge.textContent,
        ...box(badge)
      })),
      chevron: box(header.querySelector('.btn-icon-square'))
    };
  });

test(
  'at 320 and 390 px a datasource header shows its icon, a short name and every badge whole',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const problems = [];
    await withBrowser(async (browser) => {
      for (const language of ['en', 'zh']) {
        const t = translator(language);
        for (const [card, expandedKey, badgeCount] of CARDS) {
          const { context, page } = await openTab(browser, {
            width: WIDTHS[0],
            language,
            stored: { 'management-active-section': 'storage', [expandedKey]: 'true' },
            route: server(datasourceAnswers()),
            tab: 'management',
            shown: HEADER
          });
          try {
            if (card === 'Log Removal') {
              const failedCount = t('management.logRemoval.labels.countUnavailable');
              await page.locator(HEADER, { hasText: failedCount }).first().waitFor();
            }
            for (const width of WIDTHS) {
              await resize(page, width);
              const headers = await page.evaluate(readHeaders, HEADER);
              assert.deepEqual(
                headers.map((header) => header.name).sort(),
                SOURCES.map((source) => source.name).sort(),
                `${card}, ${language}, ${width}px: the listed datasources`
              );
              for (const header of headers) {
                const at = `${card}, ${language}, ${width}px, ${header.name}`;
                const source = SOURCES.find(({ name }) => name === header.name);
                const { icon, nameBox, badges, chevron } = header;
                if (icon.width < ICON_PX)
                  problems.push(`${at}: the icon is ${icon.width.toFixed(1)} px wide`);
                if (header.isCut && (width === 1440 || header.name !== LONG_NAME))
                  problems.push(`${at}: the name is cut to ${nameBox.width.toFixed(1)} px`);
                const expected = badgeCount(source) + (source.disabled ? 1 : 0);
                if (badges.length !== expected)
                  problems.push(`${at}: ${badges.length} badges instead of ${expected}`);
                const parts = [icon, nameBox, ...badges, chevron];
                parts.forEach((part, index) => {
                  if (parts.slice(index + 1).some((other) => rectsOverlap(part, other)))
                    problems.push(`${at}: part ${index} of the header lies on another one`);
                  if (part.left < header.header.left || part.right > header.header.right)
                    problems.push(`${at}: part ${index} passes the side of the header`);
                });
                if (width === 1440 && badges.some((badge) => badge.top >= nameBox.bottom))
                  problems.push(`${at}: a badge left the line of the name`);
              }
              const bodyWidth = await page.evaluate(() => globalThis.document.body.scrollWidth);
              if (bodyWidth > width)
                problems.push(`${card}, ${language}, ${width}px: the page is ${bodyWidth} px wide`);
            }
          } finally {
            await context.close();
          }
        }
      }
    });
    assert.deepEqual(problems, [], problems.join('\n'));
  }
);
