import assert from 'node:assert/strict';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import { AlertCircle, AlertTriangle, CheckCircle, Info, X } from 'lucide-react';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { answers, menuRow, menuRows, openClients, pickRow } from './tab-page.mjs';
import {
  builtStyles,
  compileTree,
  make,
  ordersOf,
  server,
  settle,
  translator,
  withBrowser
} from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, on
// Management > Clients, and checks four things a user sees there: what "Add prefill rule" draws
// and what Save then sends, that the Hostname lookup pane does not repeat its reason on screen,
// that the Dismiss button of a message and the phone's Back to list button take a pointer or a
// finger over their whole target, and that the per-address controls start on the column's left
// edge. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is
// downloaded.

const clientsSave = await import(
  await compileTree('../src/components/features/management/sections/clientsSave.ts')
);
const prefillConstants = await import(
  await compileTree('../src/components/features/prefill/persistentPrefillConstants.ts')
);

const translate = translator('en');

const LIVING_ROOM = 'uitest-living';
const DESK = 'uitest-desk';
const DESK_IP = '192.168.1.30';

/**
 * `answers` plus a two-address client whose addresses hold different modes, two unnamed
 * addresses, one named one, and a hostname lookup that could not name them all. `prefillRules`
 * replaces the Any-address prefill rules `answers` stores, and `deskRules` adds rules for the one
 * address of `DESK`.
 */
const clientsAnswers = ({ prefillRules, deskRules = [] } = {}) => {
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
        ...(prefillRules ?? base['/api/stats/exclusions'].rules),
        ...deskRules,
        { ip: '192.168.1.20', mode: 'hide', traffic: 'all', services: [] },
        { ip: '192.168.1.21', mode: 'exclude', traffic: 'all', services: [] }
      ],
      unmeasuredPrefillPlatforms: [],
      prefillRunAddresses: [DESK_IP]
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
 * A `server` handler for `clientsAnswers(stored)` that also answers a rule list PUT the way the
 * server does, with the list it was sent, and pushes each sent list to `sent`.
 */
const clientsRoute = (sent, stored) => {
  const serve = server(clientsAnswers(stored));
  return async (route) => {
    const request = route.request();
    if (request.method() === 'PUT' && new URL(request.url()).pathname === '/api/stats/exclusions') {
      const { rules } = JSON.parse(request.postData());
      sent.push(rules);
      return route.fulfill({
        json: { ips: [], rules, unmeasuredPrefillPlatforms: [], prefillRunAddresses: [] }
      });
    }
    return serve(route);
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

/** A stored prefill rule for any address. */
const anyAddressPrefill = (services, mode) => ({ ip: '', mode, traffic: 'prefill', services });

/** How a sent or drawn prefill rule reads on screen: its title and its mode's label. */
const ruleReading = (title, modeLabel) => `${title} / ${modeLabel}`;

// Each step acts on the pane's rule rows that carry a menu (`menuRows`), so the client pane's All
// traffic row, which has none, is never one of them. `row` is an index into those rows, or 'last'.

const addStep = {
  name: 'Add',
  run: (page) =>
    page
      .locator('.split-view-detail')
      .getByRole('button', {
        name: translate('management.sections.clients.addPrefillRule'),
        exact: true
      })
      .click()
};

const removeStep = (row) => ({
  name: `remove row ${row}`,
  run: async (page) => {
    await menuRow(page, row).locator('.btn-icon-square').click();
    await page.getByText(translate('common.remove'), { exact: true }).last().click();
  }
});

const servicesStep = (row, services) => ({
  name: `set row ${row} to ${services.length === 0 ? 'All services' : services.join(', ')}`,
  run: async (page, wrong, label) => {
    const trigger = menuRow(page, row).locator('button.msd-trigger');
    await trigger.click();
    const menu = page.locator('.msd-dropdown');
    await menu.waitFor();
    // The menu fades in. Clicking an option that is still moving makes Playwright retry with a
    // forced scroll that can lift the option under a sticky header, where the click lands on the
    // header and closes the menu, so let it finish opening first.
    await page.evaluate(settle);
    for (const item of prefillConstants.PERSISTENT_PREFILL_SERVICES) {
      const option = menu.locator('.msd-option', {
        has: page.getByText(translate(item.labelKey), { exact: true })
      });
      const selected = (await option.getAttribute('class')).includes('msd-option-selected');
      if (selected === services.includes(item.service)) continue;
      if (await option.isDisabled()) {
        wrong.push(`${label}: the ${item.service} pick of row ${row} is disabled`);
        continue;
      }
      await option.click();
    }
    await trigger.click();
  }
});

const modeStep = (row, mode) => ({
  name: `pick ${mode} on row ${row}`,
  run: (page) =>
    menuRow(page, row)
      .locator(':scope > [role="radiogroup"]')
      .getByRole('radio', { name: translate(clientsSave.MODE_LABEL_KEYS[mode]), exact: true })
      .click()
});

const prefillPane = translate('management.sections.clients.list.prefillTraffic');
const deskPrefill = { ip: DESK_IP, mode: 'exclude', traffic: 'prefill', services: [] };
const addCases = (pane, stored) =>
  [[addStep], ...ordersOf([removeStep(0), addStep])].map((steps) => ({ pane, stored, steps }));

const ruleCases = [
  // The stored rule is All services, Stats only, the rule a new row starts as.
  ...addCases(prefillPane, {}),
  // The user sets the new row to the identity of the row they removed.
  {
    pane: prefillPane,
    stored: {},
    steps: [removeStep(0), addStep, servicesStep('last', []), modeStep('last', 'exclude')]
  },
  // Two rows trade services: Epic moves to Xbox and Steam moves to Epic, in both orders.
  ...ordersOf([servicesStep(1, ['Xbox']), servicesStep(0, ['Epic'])]).map((steps) => ({
    pane: prefillPane,
    stored: {
      prefillRules: [anyAddressPrefill(['Steam'], 'exclude'), anyAddressPrefill(['Epic'], 'hide')]
    },
    steps
  })),
  // The client pane's own Add beside a stored all-services prefill rule of that client.
  ...addCases(DESK, { deskRules: [deskPrefill] })
];

test(
  'Add prefill rule never draws a second row for a drawn rule, and Save sends what the rows show',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const removedOnSave = translate('management.sections.clients.pane.removedOnSave');
      const unsaved = translate('user.panes.unsavedChanges');
      const wrong = [];
      for (const { pane, stored, steps } of ruleCases) {
        const label = `${pane}: ${steps.map((step) => step.name).join(' then ')}`;
        const sent = [];
        const { context, page } = await openClients(browser, {
          width: 1440,
          language: 'en',
          stored: { 'management-active-section': 'clients' },
          route: clientsRoute(sent, stored)
        });
        try {
          await pickRow(page, translate, pane);
          await menuRows(page).first().waitFor();
          const drawnBefore = await menuRows(page).count();
          for (const step of steps) {
            await step.run(page, wrong, label);
            await page.evaluate(settle);
          }
          const shown = await page.evaluate(() => {
            const detail = globalThis.document.querySelector('.split-view-detail');
            const button = detail.querySelector('.save-bar .pane-btn');
            return {
              rows: [...detail.querySelectorAll('.clients-exclusion-row')]
                .filter((row) => row.querySelector('.btn-icon-square') !== null)
                .map((row) => ({
                  title: row.querySelector('.user-settings-field-label').textContent.trim(),
                  line: [...row.querySelectorAll(':scope > p')]
                    .map((line) => line.textContent.trim())
                    .join(' '),
                  mode:
                    row
                      .querySelector(':scope > [role="radiogroup"] [aria-checked="true"]')
                      ?.textContent.trim() ?? null
                })),
              bar: detail.querySelector('.save-bar').textContent,
              saveOff: button.disabled
            };
          });
          const titles = shown.rows.map((row) => row.title);
          const twice = titles.filter((title, index) => titles.indexOf(title) !== index);
          if (twice.length > 0) {
            wrong.push(`${label}: two rows titled "${twice[0]}" are drawn (${titles.join(', ')})`);
          }
          const removing = shown.rows.some((row) => row.line === removedOnSave);
          const barSaysUnsaved = shown.bar.includes(unsaved);
          if (removing && (shown.saveOff || !barSaysUnsaved)) {
            wrong.push(
              `${label}: a row says "${removedOnSave}" but the Save bar shows ` +
                `${barSaysUnsaved ? 'no' : `no "${unsaved}" and`} ${shown.saveOff ? 'a disabled Save' : 'Save'}`
            );
          }
          if (pane === prefillPane && shown.rows.length > drawnBefore && shown.saveOff) {
            wrong.push(
              `${label}: Add drew a new row (${drawnBefore} to ${shown.rows.length}) but Save is disabled, so it sends nothing`
            );
          }
          if (!shown.saveOff) {
            const put = page
              .waitForRequest(
                (request) =>
                  request.method() === 'PUT' && request.url().endsWith('/api/stats/exclusions'),
                { timeout: 5000 }
              )
              .catch(() => null);
            await page.locator('.split-view-detail .save-bar .pane-btn').click();
            await put;
            await page.evaluate(settle);
            const rules = sent.at(-1);
            if (rules === undefined) {
              wrong.push(`${label}: Save is enabled but sent nothing`);
            } else if (pane === prefillPane) {
              const drawn = shown.rows
                .filter((row) => row.line !== removedOnSave)
                .map((row) => ruleReading(row.title, row.mode))
                .sort();
              const saved = rules
                .filter((rule) => rule.ip === '' && rule.traffic === 'prefill')
                .map((rule) =>
                  ruleReading(
                    clientsSave.serviceNames(rule.services, translate),
                    translate(clientsSave.MODE_LABEL_KEYS[rule.mode])
                  )
                )
                .sort();
              if (JSON.stringify(drawn) !== JSON.stringify(saved)) {
                wrong.push(
                  `${label}: the rows show [${drawn.join('; ')}] but Save sent [${saved.join('; ')}]`
                );
              }
            } else if (
              removing &&
              rules.some(
                (rule) =>
                  rule.ip === DESK_IP &&
                  rule.traffic === 'prefill' &&
                  rule.services.length === 0 &&
                  rule.mode === deskPrefill.mode
              )
            ) {
              wrong.push(`${label}: a row said "${removedOnSave}" but Save kept that rule`);
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(wrong, [], 'what the Clients panes show and send after these rule edits');
    })
);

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
          route: clientsRoute([])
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
          color: 'yellow',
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
        route: clientsRoute([])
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
          route: clientsRoute([])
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
