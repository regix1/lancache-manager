import assert from 'node:assert/strict';
import { existsSync, readFileSync } from 'node:fs';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import { rule } from './clients-page.mjs';
import { answers, detail, openClients, pickRow } from './tab-page.mjs';
import { server, settle, translator } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, goes
// to Management > Clients and opens the Prefill traffic pane. Prefill traffic is one setting for
// every address: Count (no rule stored), Stats only or Hidden (the one any-address prefill rule).
// The tests read that one choice, save each of its three values through the pane's Save bar, keep
// every all-traffic rule's services as stored, show a refused save inside the pane, and measure
// what the user sees. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose
// Chromium is downloaded.

const dist = new URL('../dist/', import.meta.url);
const english = JSON.parse(
  readFileSync(new URL('../src/i18n/locales/en.json', import.meta.url), 'utf8')
);
const clients = english.management.sections.clients;
const translate = translator('en');
const choices = [clients.modeCount, clients.modeExclude, clients.modeHide];

const DESK_IP = '192.168.1.30';
// A client's all-traffic rule limited to one service; no control edits it, so every save sends it
// as it was read.
const steamDeskRule = { ip: DESK_IP, mode: 'exclude', traffic: 'all', services: ['Steam'] };

const exclusions = (rules, unmeasuredPrefillPlatforms = []) => ({
  ips: [],
  rules,
  unmeasuredPrefillPlatforms
});

// The default answers already hold the one any-address prefill rule and uitest-desk at DESK_IP.
const stub = answers();

/** Management > Clients at 1280 wide, in English. */
const CLIENTS_VIEW = {
  width: 1280,
  language: 'en',
  stored: { 'management-active-section': 'clients' }
};

/**
 * A route for `stored` that answers a rule list PUT the way the server does: it stores the list it
 * was sent, so the read the page makes after a save returns it, answers with it, and pushes each
 * sent list to `sent`. `answerPut(rules)` replaces that answer and stores nothing: it returns the
 * `route.fulfill` options, or a promise of them to hold the save open.
 */
const savingRoute = (stored, sent, answerPut) => {
  const live = { ...stored };
  const serve = server(live);
  return async (route) => {
    const request = route.request();
    if (request.method() === 'PUT' && new URL(request.url()).pathname === '/api/stats/exclusions') {
      const { rules } = JSON.parse(request.postData());
      sent.push(rules);
      if (answerPut !== undefined) return route.fulfill(await answerPut(rules));
      live['/api/stats/exclusions'] = exclusions(rules);
      return route.fulfill({ json: exclusions(rules) });
    }
    return serve(route);
  };
};

const openPane = async (browser, options = {}) => {
  const opened = await openClients(browser, { ...CLIENTS_VIEW, route: server(stub), ...options });
  await opened.page.getByText(clients.list.prefillTraffic, { exact: true }).first().click();
  await opened.page.locator('.split-view-detail .clients-exclusion-row').first().waitFor();
  await opened.page.evaluate(settle);
  return opened;
};

/** The visible detail pane's choice: every radio group in its body and the radios of the first. */
const paneChoice = (page) =>
  page.evaluate(() => {
    const visible = (element) => element.getClientRects().length > 0;
    const pane = [...globalThis.document.querySelectorAll('.split-view-detail')].find(visible);
    const groups = [...(pane?.querySelectorAll('.pane-body [role="radiogroup"]') ?? [])].filter(
      visible
    );
    return {
      groups: groups.length,
      radios: [...(groups[0]?.querySelectorAll('[role="radio"]') ?? [])].map((radio) => ({
        name: radio.textContent.trim(),
        checked: radio.getAttribute('aria-checked') === 'true'
      }))
    };
  });

const checkedChoice = async (page) =>
  (await paneChoice(page)).radios.find((radio) => radio.checked)?.name;

const pickAndSave = async (page, choice) => {
  await detail(page).getByRole('radio', { name: choice, exact: true }).click();
  await detail(page).getByRole('button', { name: english.common.save, exact: true }).click();
  await page.evaluate(settle);
};

// Runs in the page. The container is the visible pane box; the row is the setting inside it, and
// its controls are every visible button, field and segmented control in the row.
const measurePane = () => {
  const document = globalThis.document;
  const visible = (element) => element.getClientRects().length > 0;
  const pane = [...document.querySelectorAll('.split-view-detail')].find(visible);
  const row = pane?.querySelector('.clients-exclusion-row');
  if (!pane || !row) return { found: false };
  const box = (element) => {
    const rect = element.getBoundingClientRect();
    return { left: rect.left, right: rect.right, top: rect.top, bottom: rect.bottom };
  };
  return {
    found: true,
    width: globalThis.innerWidth,
    pane: box(pane),
    servicePickers: [...pane.querySelectorAll('.msd-trigger')].filter(visible).length,
    controls: [...row.querySelectorAll('button, input, select, [role="radiogroup"]')]
      .filter(visible)
      .map((element) => ({
        name:
          element.getAttribute('aria-label') ||
          element.textContent.trim() ||
          element.getAttribute('role') ||
          element.tagName,
        ...box(element)
      }))
  };
};

test(
  'the Prefill traffic pane draws one Count / Stats only / Hidden choice inside the pane',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    assert.ok(existsSync(new URL('index.html', dist)), 'run npm run build before this test');
    const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
    const browser = await chromium.launch({ headless: true });
    try {
      for (const deviceScaleFactor of [1, 1.1]) {
        const { context, page } = await openPane(browser, { deviceScaleFactor });
        try {
          for (const viewport of [
            { width: 1280, height: 800 },
            { width: 390, height: 844 }
          ]) {
            await page.setViewportSize(viewport);
            await page.waitForFunction((width) => globalThis.innerWidth === width, viewport.width);
            // A phone shows the list first; picking the pinned row again opens the pane.
            const row = page.locator('.split-view-detail .clients-exclusion-row').first();
            if (!(await row.isVisible())) {
              await page
                .getByText(clients.list.prefillTraffic, { exact: true })
                .locator('visible=true')
                .first()
                .click();
              await row.waitFor();
            }
            await page.evaluate(settle);
            const measured = await page.evaluate(measurePane);
            const where = `${viewport.width}x${viewport.height} at scale ${deviceScaleFactor}`;
            assert.ok(measured.found, `the Prefill traffic pane and its setting show at ${where}`);
            assert.equal(measured.width, viewport.width, `viewport width at ${where}`);
            const choice = await paneChoice(page);
            assert.equal(choice.groups, 1, `the pane draws one choice at ${where}`);
            assert.deepEqual(
              choice.radios.map((radio) => radio.name),
              choices,
              `the choice reads Count, Stats only, Hidden at ${where}`
            );
            assert.equal(
              await checkedChoice(page),
              clients.modeExclude,
              `the stored Stats only rule reads as Stats only at ${where}`
            );
            // Above the Save bar the pane's one button is its help: no button adds a rule.
            assert.deepEqual(
              await detail(page)
                .locator('.pane-body > section')
                .getByRole('button')
                .evaluateAll((found) => found.map((button) => button.getAttribute('aria-label'))),
              [clients.prefill.helpLabel],
              `the pane offers no second prefill rule at ${where}`
            );
            assert.equal(
              measured.servicePickers,
              0,
              `the pane draws no services picker at ${where}`
            );
            for (const control of measured.controls) {
              assert.ok(
                control.left >= measured.pane.left - 0.5 &&
                  control.right <= measured.pane.right + 0.5 &&
                  control.top >= measured.pane.top - 0.5 &&
                  control.bottom <= measured.pane.bottom + 0.5,
                `at ${where} the prefill control "${control.name}" spans ` +
                  `x=${control.left}..${control.right}, y=${control.top}..${control.bottom} ` +
                  `but the pane spans x=${measured.pane.left}..${measured.pane.right}, ` +
                  `y=${measured.pane.top}..${measured.pane.bottom}`
              );
            }
          }
        } finally {
          await context.close();
        }
      }
      // An install that stores no prefill rule counts prefill traffic.
      const { context, page } = await openPane(browser, {
        route: server({ ...stub, '/api/stats/exclusions': exclusions([]) })
      });
      try {
        assert.equal(await checkedChoice(page), clients.modeCount, 'no stored rule reads as Count');
      } finally {
        await context.close();
      }
    } finally {
      await browser.close();
    }
  }
);

test(
  "each prefill choice saves through the pane's Save bar, and every all-traffic rule keeps its services",
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    assert.ok(existsSync(new URL('index.html', dist)), 'run npm run build before this test');
    const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
    const browser = await chromium.launch({ headless: true });
    try {
      const sent = [];
      const { context, page } = await openPane(browser, {
        route: savingRoute(
          {
            ...stub,
            '/api/stats/exclusions': exclusions([rule('', 'exclude', 'prefill'), steamDeskRule])
          },
          sent
        )
      });
      try {
        const steps = [
          { choice: clients.modeCount, prefill: [] },
          { choice: clients.modeHide, prefill: [rule('', 'hide', 'prefill')] },
          { choice: clients.modeExclude, prefill: [rule('', 'exclude', 'prefill')] }
        ];
        for (const [index, { choice, prefill }] of steps.entries()) {
          await pickAndSave(page, choice);
          assert.equal(sent.length, index + 1, `picking ${choice} and saving sent one list`);
          const body = sent[index];
          assert.deepEqual(
            body.filter((entry) => entry.traffic === 'prefill'),
            prefill,
            `${choice} saves ${prefill.length === 0 ? 'no prefill rule' : 'the one prefill rule'}`
          );
          assert.deepEqual(
            body.filter((entry) => entry.traffic === 'all'),
            [steamDeskRule],
            `saving ${choice} sent the client's all-traffic rule with its services as stored`
          );
          assert.equal(await checkedChoice(page), choice, `the saved ${choice} stays picked`);
        }
      } finally {
        await context.close();
      }

      // A client pane writes its All traffic rows with the services they were read with.
      const deskSent = [];
      const desk = await openClients(browser, {
        ...CLIENTS_VIEW,
        route: savingRoute(
          { ...stub, '/api/stats/exclusions': exclusions([steamDeskRule]) },
          deskSent
        )
      });
      try {
        await pickRow(desk.page, translate, 'uitest-desk');
        const stats = detail(desk.page)
          .locator('section')
          .filter({
            has: desk.page.getByRole('heading', { name: clients.sections.stats, exact: true })
          });
        const ruled = stats
          .getByRole('radiogroup')
          .filter({
            has: desk.page.getByRole('radio', {
              name: clients.modeExclude,
              exact: true,
              checked: true
            })
          })
          .first();
        await ruled.getByRole('radio', { name: clients.modeHide, exact: true }).click();
        await detail(desk.page)
          .getByRole('button', { name: english.common.save, exact: true })
          .click();
        await desk.page.evaluate(settle);
        assert.equal(deskSent.length, 1, "saving the client's change sent one list");
        assert.deepEqual(
          deskSent[0].filter((entry) => entry.ip === DESK_IP),
          [{ ...steamDeskRule, mode: 'hide' }],
          'the client rule saved its new mode with the services it was read with'
        );
      } finally {
        await desk.context.close();
      }
    } finally {
      await browser.close();
    }
  }
);

test(
  'a save the server refuses shows its translated reason inside the pane and keeps the choice drawn',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    assert.ok(existsSync(new URL('index.html', dist)), 'run npm run build before this test');
    const stageKey = 'errors.stats.prefillRuleRefused';
    const reason = english.errors.stats.prefillRuleRefused;
    const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
    const browser = await chromium.launch({ headless: true });
    try {
      const sent = [];
      const { context, page } = await openPane(browser, {
        route: savingRoute(stub, sent, () => ({
          status: 400,
          json: { error: 'refused', message: 'refused', stageKey }
        }))
      });
      try {
        await pickAndSave(page, clients.modeHide);
        assert.equal(sent.length, 1, 'the save was sent');
        const shown = await detail(page).getByText(reason, { exact: true }).count();
        assert.equal(shown, 1, `the pane shows "${reason}"`);
        const choice = await paneChoice(page);
        assert.equal(choice.groups, 1, 'the choice stays drawn beside the refusal');
        assert.equal(
          await checkedChoice(page),
          clients.modeHide,
          'the refused pick stays picked for a Retry'
        );
      } finally {
        await context.close();
      }
    } finally {
      await browser.close();
    }
  }
);

test(
  'while a prefill save runs its Save button keeps its box, and the choice shows a focus ring from the keyboard',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    assert.ok(existsSync(new URL('index.html', dist)), 'run npm run build before this test');
    const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
    const browser = await chromium.launch({ headless: true });
    const saveBox = (page) =>
      detail(page)
        .locator('.save-bar button')
        .evaluate((button) => {
          const rect = button.getBoundingClientRect();
          return {
            width: rect.width,
            height: rect.height,
            busy: button.querySelector('svg') !== null
          };
        });
    try {
      for (const width of [1440, 390]) {
        let release;
        const held = new Promise((resolve) => {
          release = resolve;
        });
        const { context, page } = await openPane(browser, {
          width,
          route: savingRoute(stub, [], async (rules) => {
            await held;
            return { json: exclusions(rules) };
          })
        });
        try {
          await page
            .getByRole('button', { name: clients.prefill.helpLabel, exact: true })
            .locator('visible=true')
            .first()
            .focus();
          await page.keyboard.press('Tab');
          const ring = await page.evaluate(() => {
            const active = globalThis.document.activeElement;
            const style = globalThis.getComputedStyle(active);
            return {
              inChoice:
                active.getAttribute('role') === 'radio' &&
                active.closest('.split-view-detail .clients-exclusion-row') !== null,
              outline: style.outlineStyle !== 'none' && parseFloat(style.outlineWidth) > 0,
              shadow: style.boxShadow !== 'none'
            };
          });
          assert.ok(ring.inChoice, `at ${width} Tab after the help button reaches the choice`);
          assert.ok(ring.outline || ring.shadow, `at ${width} the focused choice draws a ring`);

          await detail(page).getByRole('radio', { name: clients.modeHide, exact: true }).click();
          await page.evaluate(settle);
          const rest = await saveBox(page);
          await detail(page)
            .getByRole('button', { name: english.common.save, exact: true })
            .click();
          await page.waitForFunction(
            () =>
              [...globalThis.document.querySelectorAll('.split-view-detail .save-bar button')].some(
                (button) => button.getClientRects().length > 0 && button.querySelector('svg')
              ),
            null,
            { timeout: 5000 }
          );
          const busy = await saveBox(page);
          assert.ok(busy.busy, `at ${width} the Save button shows busy while the save runs`);
          for (const side of ['width', 'height']) {
            assert.ok(
              Math.abs(busy[side] - rest[side]) <= 0.5,
              `at ${width} the Save button's ${side} is ${rest[side]} at rest and ${busy[side]} ` +
                'while busy'
            );
          }
          release();
          await page.evaluate(settle);
        } finally {
          release();
          await context.close();
        }
      }
    } finally {
      await browser.close();
    }
  }
);

// Runs in the page. The pane's warnings whose text is `text`, with the box of each and of the
// pane's choice, the field column the warnings share.
const measureWarnings = (text) => {
  const document = globalThis.document;
  const visible = (element) => element.getClientRects().length > 0;
  const pane = [...document.querySelectorAll('.split-view-detail')].find(visible);
  if (!pane) return { found: false };
  const box = (element) => {
    const rect = element.getBoundingClientRect();
    return { left: rect.left, right: rect.right };
  };
  const choice = [...pane.querySelectorAll('.pane-body [role="radiogroup"]')].find(visible);
  return {
    found: true,
    field: choice ? box(choice) : null,
    warnings: [...pane.querySelectorAll('.alert-warning')]
      .filter((alert) => visible(alert) && alert.textContent.trim() === text)
      .map(box)
  };
};

const HISTORY_EVENTS = [
  'EpicPrefillHistoryUpdated',
  'BattleNetPrefillHistoryUpdated',
  'RiotPrefillHistoryUpdated',
  'XboxPrefillHistoryUpdated',
  'PrefillHistoryUpdated'
];

test(
  'the prefill traffic pane names a service whose last prefill run recorded no address, and a downloads refresh or a prefill history event reloads it',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    assert.ok(existsSync(new URL('index.html', dist)), 'run npm run build before this test');
    const steamName = english.prefill.persistent.services.steam;
    const warningText = clients.prefill.lastRunUnmeasured.replace('{{service}}', steamName);
    const live = {
      ...stub,
      '/api/stats/exclusions': exclusions([rule('', 'exclude', 'prefill')], [])
    };
    let reads = 0;
    const answer = server(live);
    const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
    const browser = await chromium.launch({ headless: true });
    try {
      const { context, page, hub } = await openClients(browser, {
        ...CLIENTS_VIEW,
        route: (route) => {
          if (new URL(route.request().url()).pathname === '/api/stats/exclusions') reads += 1;
          return answer(route);
        }
      });
      await hub.handshakesReach(1);
      await page.getByText(clients.list.prefillTraffic, { exact: true }).first().click();
      await page.locator('.split-view-detail .clients-exclusion-row').first().waitFor();

      const warnings = async () => {
        await page.evaluate(settle);
        return page.evaluate(measureWarnings, warningText);
      };
      // Waits past the reload debounce, then for the read the event started to be drawn.
      const deliver = async (target, argument) => {
        const before = reads;
        hub.send(target, argument);
        for (let waited = 0; reads === before && waited < 5000; waited += 100) {
          await page.waitForTimeout(100);
        }
        await page.waitForTimeout(1500);
        return reads - before;
      };

      const empty = await warnings();
      assert.ok(empty.found, 'the Prefill traffic pane is open');
      assert.deepEqual(empty.warnings, [], 'an empty list names no service');

      // The ingest has read past the run's end; the next downloads refresh brings the warning.
      live['/api/stats/exclusions'] = exclusions([rule('', 'exclude', 'prefill')], ['Steam']);
      assert.equal(
        await deliver('DownloadsRefresh', { reason: 'logs-processed' }),
        1,
        'a downloads refresh reloads the exclusions once'
      );
      const shown = await warnings();
      assert.equal(shown.warnings.length, 1, `one warning reads "${warningText}"`);
      assert.ok(shown.field, 'the choice marks the field column');
      for (const edge of ['left', 'right']) {
        assert.ok(
          Math.abs(shown.warnings[0][edge] - shown.field[edge]) <= 1,
          `the warning's ${edge} edge ${shown.warnings[0][edge]} sits on the field column's ` +
            `${shown.field[edge]}`
        );
      }

      for (const target of HISTORY_EVENTS) {
        // A newer run of the service that recorded its address ends; its history event clears it.
        if (target === HISTORY_EVENTS.at(-1)) {
          live['/api/stats/exclusions'] = exclusions([rule('', 'exclude', 'prefill')], []);
        }
        assert.equal(
          await deliver(target, { sessionId: 'steam-session' }),
          1,
          `${target} reloads the exclusions once`
        );
      }
      assert.deepEqual(
        (await warnings()).warnings,
        [],
        'the history event of a measured run clears the warning without a reload'
      );

      // With no prefill rule saved (Count) the list names nothing, whatever the server lists.
      live['/api/stats/exclusions'] = exclusions([], ['Steam']);
      await deliver('DownloadsRefresh', { reason: 'logs-processed' });
      assert.deepEqual(
        (await warnings()).warnings,
        [],
        'no warning shows while prefill traffic is counted'
      );
      await context.close();
    } finally {
      await browser.close();
    }
  }
);

test(
  'the prefill traffic help dates the runs recorded before addresses from what this server sends, and leaves them out when it sends none',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    assert.ok(existsSync(new URL('index.html', dist)), 'run npm run build before this test');
    const [before, after] = clients.prefill.unrecognized.beforeDate.split('{{date}}');
    assert.ok(after !== undefined, 'the sentence has a date to fill');
    const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
    const browser = await chromium.launch({ headless: true });
    // Two servers whose last run without addresses started on different days, and one with none.
    const servers = [
      { lastRunBeforeAddressesUtc: '2025-03-14T09:30:00Z', year: '2025' },
      { lastRunBeforeAddressesUtc: '2026-11-15T18:05:00Z', year: '2026' },
      { lastRunBeforeAddressesUtc: undefined }
    ];
    const dates = [];
    try {
      for (const { lastRunBeforeAddressesUtc, year } of servers) {
        const { context, page } = await openPane(browser, {
          route: server({
            ...stub,
            '/api/stats/exclusions': {
              ...stub['/api/stats/exclusions'],
              lastRunBeforeAddressesUtc
            }
          })
        });
        try {
          await page
            .locator('.split-view-detail')
            .getByRole('button', { name: clients.prefill.helpLabel, exact: true })
            .click();
          await page.locator('.help-popover-sections li').first().waitFor();
          await page.evaluate(settle);
          const [sentence] = (
            await page.locator('.help-popover-sections li').allTextContents()
          ).map((text) => text.trim());
          if (lastRunBeforeAddressesUtc === undefined) {
            assert.equal(
              sentence,
              clients.prefill.unrecognized.startFailed,
              'a server with no run from before addresses lists no earlier runs'
            );
            continue;
          }
          assert.ok(
            sentence.startsWith(before) && sentence.endsWith(after),
            `the help reads the sentence with a date filled in: "${sentence}"`
          );
          const date = sentence.slice(before.length, sentence.length - after.length);
          assert.ok(
            date.includes(year),
            `a server whose last run without addresses started ${lastRunBeforeAddressesUtc} reads "${date}"`
          );
          assert.equal(date.includes('2026-11-03'), false, `no fixed day is shown: "${date}"`);
          dates.push(date);
        } finally {
          await context.close();
        }
      }
      assert.notEqual(dates[0], dates[1], 'two servers read different dates');
    } finally {
      await browser.close();
    }
  }
);
