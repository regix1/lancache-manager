import assert from 'node:assert/strict';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import { AlertCircle, AlertTriangle, CheckCircle, Info, X } from 'lucide-react';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { answers, openClients, pickRow } from './tab-page.mjs';
import { builtStyles, make, server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, on
// Management > Clients, and checks three things a user sees there: that the Hostname lookup pane
// does not repeat its reason on screen, that the Dismiss button of a message and the phone's Back
// to list button take a pointer or a finger over their whole target, and that the per-address
// controls start on the column's left edge. Runs only with PLAYWRIGHT_PATH set to a
// playwright-core install whose Chromium is downloaded.

const translate = translator('en');

const LIVING_ROOM = 'uitest-living';

/**
 * `answers` plus a two-address client whose addresses hold different modes, two unnamed
 * addresses, one named one, and a hostname lookup that could not name them all.
 */
const clientsAnswers = () => {
  const base = answers();
  const at = (seconds) => new Date(Date.now() + seconds * 1000).toISOString();
  const stat = (clientIp, index) => ({
    clientIp,
    totalCacheHitBytes: (10 - index) * 1024 ** 3,
    totalCacheMissBytes: (index + 1) * 1024 ** 3,
    totalBytes: 11 * 1024 ** 3,
    cacheHitPercent: 80,
    totalDownloads: 10 + index,
    lastActivityUtc: at(-3600 * (index + 1)),
    isGrouped: false
  });
  return {
    ...base,
    '/api/client-groups': [
      ...base['/api/client-groups'],
      {
        id: 2,
        nickname: LIVING_ROOM,
        separateMemberRows: false,
        createdAtUtc: at(-86400 * 5),
        memberIps: ['192.168.1.20', '192.168.1.21']
      }
    ],
    '/api/stats/exclusions': {
      ips: ['192.168.1.20', '192.168.1.21'],
      rules: [
        ...base['/api/stats/exclusions'].rules,
        { ip: '192.168.1.20', mode: 'hide', traffic: 'all', services: [] },
        { ip: '192.168.1.21', mode: 'exclude', traffic: 'all', services: [] }
      ],
      unmeasuredPrefillPlatforms: []
    },
    '/api/stats/clients': [
      '192.168.1.20',
      '192.168.1.21',
      '192.168.1.30',
      '192.168.1.102',
      '192.168.1.118',
      '192.168.1.140'
    ].map(stat),
    '/api/clients/hostnames': {
      enabled: true,
      hostnames: { '192.168.1.102': 'uitest-laptop.lan' },
      reason: 'someUnnamed',
      settings: { resolver: null, guestAccess: false, routerLookup: true, dockerLookup: true }
    }
  };
};

/**
 * Runs in the page. For the element `selector` finds, the points of a `side` by `side` square
 * centered on it that a pointer there does not reach the element through, as offsets from its
 * center; also the element's box and the viewport width.
 */
const missedPoints = ({ selector, side }) => {
  const element = [...globalThis.document.querySelectorAll(selector)].find(
    (candidate) => candidate.getClientRects().length > 0
  );
  if (!element) return { found: false, width: globalThis.innerWidth };
  const box = element.getBoundingClientRect();
  const centerX = box.left + box.width / 2;
  const centerY = box.top + box.height / 2;
  const reach = side / 2 - 1;
  const steps = [-reach, -reach / 2, 0, reach / 2, reach];
  const missed = [];
  for (const dx of steps) {
    for (const dy of steps) {
      const hit = globalThis.document.elementFromPoint(centerX + dx, centerY + dy);
      if (hit !== element && !element.contains(hit)) {
        const name = hit ? `${hit.tagName.toLowerCase()}.${[...hit.classList].join('.')}` : 'none';
        missed.push(`(${Math.round(dx)}, ${Math.round(dy)}) reaches ${name}`);
      }
    }
  }
  return {
    found: true,
    width: globalThis.innerWidth,
    box: `${Math.round(box.width * 10) / 10}x${Math.round(box.height * 10) / 10}`,
    missed
  };
};

test(
  'the Hostname lookup pane keeps the reason for unnamed clients in its help, off the pane',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      // The reason as the pane draws it in its warning today, kept as written so this test
      // still reads the screen when that text leaves the locale files.
      const reason =
        'Some clients could not be named, so they still show as numbers. Their addresses have ' +
        'no reverse record on your DNS server, sometimes called a PTR record.';
      const wrong = [];
      for (const width of [1440, 390]) {
        const { context, page } = await openClients(browser, {
          width,
          language: 'en',
          stored: { 'management-active-section': 'clients' },
          route: server(clientsAnswers())
        });
        try {
          await pickRow(
            page,
            translate,
            translate('management.sections.clients.list.hostnameLookup')
          );
          const status = translate('management.sections.clients.hostnames.status', {
            count: 1,
            total: 3
          });
          await page.locator('.split-view-detail').getByText(status, { exact: true }).waitFor();
          const drawn = await page.evaluate(
            () => globalThis.document.querySelector('.split-view-detail').innerText
          );
          assert.equal(
            await page.evaluate(() => globalThis.innerWidth),
            width,
            `the page opens ${width} wide`
          );
          if (drawn.includes(reason)) {
            wrong.push(`at ${width} the pane draws "${reason}" beside "${status}"`);
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(wrong, [], 'the Hostname lookup pane repeats the reason its help opens');
    })
);

test(
  "a message's Dismiss button and the phone's Back to list button take the pointer over their whole target",
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const Alert = make('src/components/ui/Alert.tsx', 'Alert', {
      React,
      AlertCircle,
      CheckCircle,
      Info,
      AlertTriangle,
      X
    });
    const markup = renderToStaticMarkup(
      React.createElement(
        Alert,
        {
          color: 'warning',
          className: 'max-w-md',
          withCloseButton: true,
          onClose: () => undefined,
          closeButtonLabel: 'Dismiss'
        },
        'A message the user can dismiss, long enough to wrap onto a second line at a phone width.'
      )
    );
    const styles = builtStyles();
    const wrong = [];
    // The pointer floor is 24px on a wide screen and the touch floor 44px on a phone.
    const floors = [
      { width: 1440, height: 900, side: 24 },
      { width: 390, height: 844, side: 44 }
    ];
    const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
    const browser = await chromium.launch({ headless: true });
    try {
      for (const { width, height, side } of floors) {
        const page = await browser.newPage({ viewport: { width, height } });
        try {
          await page.route('**/*', (route) => route.abort());
          await page.setContent(
            `<!doctype html><html lang="en"><head><style>${styles}</style></head>` +
              `<body><div class="p-8">${markup}</div></body></html>`
          );
          const measured = await page.evaluate(missedPoints, { selector: '.alert-close', side });
          assert.equal(measured.width, width, `the page opens ${width} wide`);
          assert.ok(measured.found, `the message draws its Dismiss button at ${width}`);
          if (measured.missed.length > 0) {
            wrong.push(
              `at ${width} the ${measured.box} Dismiss button misses ${measured.missed.length} ` +
                `points of its ${side}px target: ${measured.missed.join('; ')}`
            );
          }
        } finally {
          await page.close();
        }
      }
    } finally {
      await browser.close();
    }
    await withBrowser(async (appBrowser) => {
      const { context, page } = await openClients(appBrowser, {
        width: 390,
        language: 'en',
        stored: { 'management-active-section': 'clients' },
        route: server(clientsAnswers())
      });
      try {
        await pickRow(page, translate, LIVING_ROOM);
        const back = page.getByRole('button', {
          name: translate('user.panes.list.back'),
          exact: true
        });
        await back.waitFor();
        const measured = await page.evaluate(missedPoints, {
          selector: '.split-view-back button',
          side: 44
        });
        assert.equal(measured.width, 390, 'the Clients page opens 390 wide');
        assert.ok(measured.found, 'the picked client pane draws Back to list at 390');
        if (measured.missed.length > 0) {
          wrong.push(
            `at 390 the ${measured.box} Back to list button misses ${measured.missed.length} ` +
              `points of its 44px target: ${measured.missed.join('; ')}`
          );
        }
      } finally {
        await context.close();
      }
    });
    assert.deepEqual(wrong, [], 'these controls are smaller to the pointer than the floor');
  }
);

test(
  'the per-address controls start on the left edge every other control of the Stats section starts on',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const width of [1440, 390]) {
        const { context, page } = await openClients(browser, {
          width,
          language: 'en',
          stored: { 'management-active-section': 'clients' },
          route: server(clientsAnswers())
        });
        try {
          await pickRow(page, translate, LIVING_ROOM);
          await page.locator('.split-view-detail .clients-address-modes').first().waitFor();
          await page.evaluate(settle);
          const measured = await page.evaluate(() => {
            const visible = (element) => element.getClientRects().length > 0;
            const row = [
              ...globalThis.document.querySelectorAll('.split-view-detail .clients-exclusion-row')
            ]
              .filter(visible)
              .find((candidate) => candidate.querySelector('.clients-address-modes') !== null);
            if (!row) return { width: globalThis.innerWidth, found: false };
            const edges = (element) => {
              const box = element.getBoundingClientRect();
              return {
                left: Math.round(box.left * 10) / 10,
                right: Math.round(box.right * 10) / 10
              };
            };
            const rowControl = row.querySelector(':scope > [role="radiogroup"]');
            return {
              width: globalThis.innerWidth,
              found: rowControl !== null,
              row: rowControl ? edges(rowControl) : null,
              addresses: [...row.querySelectorAll('.clients-address-modes [role="radiogroup"]')]
                .filter(visible)
                .map(edges)
            };
          });
          assert.equal(measured.width, width, `the page opens ${width} wide`);
          assert.ok(
            measured.found,
            `the ${LIVING_ROOM} pane draws a row with per-address settings at ${width}`
          );
          assert.ok(
            measured.addresses.length >= 2,
            `the open per-address settings draw a control per address at ${width}`
          );
          for (const [index, address] of measured.addresses.entries()) {
            if (
              Math.abs(address.left - measured.row.left) > 0.5 ||
              Math.abs(address.right - measured.row.right) > 0.5
            ) {
              wrong.push(
                `at ${width} address control ${index + 1} runs ${address.left} to ${address.right}, ` +
                  `the row's control ${measured.row.left} to ${measured.row.right}`
              );
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(wrong, [], 'the per-address controls are set in from the column');
    })
);
